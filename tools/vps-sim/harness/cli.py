# SPDX-License-Identifier: MPL-2.0
"""`vps-sim` command line."""

import argparse
import os
import signal
import sys
import threading
from typing import List, Optional

from . import components, doctor
from .checkout import CheckoutError, resolve_checkout
from .runs import HOLDABLE, RunError, RunStore, child_env, validate_run_id, LOG
from .sanitize import RunLog
from .system import Host

EXIT_OK, EXIT_FAILED, EXIT_USAGE, EXIT_NOT_IMPLEMENTED, EXIT_TEARDOWN = 0, 1, 2, 3, 4
SCENARIOS = ("smoke",)


def _scenarios():
    from scenarios import registry  # beside the harness package (#474)
    return registry()


def _default_checkout(host: Host) -> str:
    return host.environ().get("VPS_SIM_CHECKOUT") or components.TOOLS_DIR


def _store(host: Host, args, log: Optional[RunLog] = None) -> RunStore:
    return RunStore(host, resolve_checkout(host, args.checkout or _default_checkout(host)), log)


def _thresholds(args) -> doctor.Thresholds:
    return doctor.Thresholds(min_disk_gib=args.min_disk_gib, min_total_ram_gib=args.min_ram_gib,
                             min_available_ram_gib=args.min_available_ram_gib)


def cmd_doctor(host: Host, args) -> int:
    report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    print(report.to_json() if args.json else report.render())
    return EXIT_FAILED if report.failed else EXIT_OK


def _context(store: RunStore, manifest, log: RunLog) -> components.RunContext:
    return components.RunContext(
        run_id=manifest["run_id"], checkout=manifest["checkout"], run_dir=manifest["run_dir"]["path"],
        lima_home=manifest["lima_home"]["path"], network=manifest["network"],
        env=child_env(store.host.environ(), manifest), python=manifest.get("python"), log=log,
        record=store.recorder(manifest))


def cmd_up(host: Host, args) -> int:
    report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    if report.failed:
        print(report.render(), file=sys.stderr)
        return EXIT_FAILED
    if not args.isolation_only:
        components.require("up", [components.LIMA_DRIVER, components.RUNNER_VM, components.DNS_ACME],
                           runner_cli=args.runner_cli, needs_cli=True)
    store = _store(host, args)
    manifest = store.create(report.facts)
    log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    store.log = log
    log("run {} created; LIMA_HOME {}".format(manifest["run_id"], manifest["lima_home"]["path"]))
    try:
        if args.registry_disk_gib:
            mount = store.create_disk_image(manifest, "registry", args.registry_disk_gib)
            log("registry storage: {} GiB sparse image mounted at {}".format(args.registry_disk_gib, mount))
        if args.isolation_only:
            print("run id: {}\nrun dir: {}\nLIMA_HOME: {}\nremove with: vps-sim down --run-id {}".format(
                manifest["run_id"], manifest["run_dir"]["path"], manifest["lima_home"]["path"],
                manifest["run_id"]))
            return EXIT_OK
        return _supervise(store, manifest, log, args)
    except BaseException as error:
        if not isinstance(error, (KeyboardInterrupt, SystemExit)):
            log("up failed: {}".format(error))
        if args.keep_on_failure:
            log("keeping run {} for inspection; remove with `vps-sim down --run-id {}`".format(
                manifest["run_id"], manifest["run_id"]))
        else:
            result = store.teardown(manifest["run_id"])
            if not result.ok:
                log("teardown incomplete: {}".format("; ".join(result.failures)))
        raise


def _supervise(store: RunStore, manifest, log: RunLog, args) -> int:
    """Foreground supervisor: owns the emulator until interrupted or `down`."""
    context = _context(store, manifest, log)
    pid = os.getpid()
    store.record(manifest, {"kind": "process", "role": "supervisor", "pid": pid,
                            "fingerprint": store.process_fingerprint(pid)})
    driver = components.create_driver(context)
    emulator = components.start_emulator(driver)
    stop = threading.Event()
    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, lambda *_: stop.set())
    runner = dns = None
    try:
        runner = components.start_runner(context, args.runner_cli, emulator.url)
        context.runner = runner
        dns = components.start_dns_acme(context)
        log("run {} is up".format(manifest["run_id"]))
        stop.wait()
    finally:
        with store.cleanup_guard(manifest["run_id"]):
            try:
                if dns is not None:
                    dns.close()
            finally:
                try:
                    if runner is not None:
                        runner.close()
                finally:
                    emulator.close()
                    log("supervisor stopped; remove recorded resources with `vps-sim down --run-id {}`".format(
                        manifest["run_id"]))
    return EXIT_OK


def _require_run(host: Host, args):
    validate_run_id(args.run_id)
    return _store(host, args).load(args.run_id)


def cmd_run(host: Host, args) -> int:
    scenarios = _scenarios()
    if args.scenario in scenarios:
        return _run_scenario(host, args, scenarios[args.scenario])
    if not args.run_id:
        print("vps-sim: scenario {} needs --run-id".format(args.scenario), file=sys.stderr)
        return EXIT_USAGE
    _require_run(host, args)
    components.require("scenario {}".format(args.scenario),
                       [components.LIMA_DRIVER, components.RUNNER_VM, components.DNS_ACME],
                       runner_cli=args.runner_cli, needs_cli=True, needs_routing=True)
    raise components.ComponentUnavailable("scenario runner", ["#472 (later slice)"])


def _run_scenario(host: Host, args, module) -> int:
    """Create a fresh isolated run, execute the scenario, then tear down through the manifest."""
    from scenarios import framework

    report = doctor.run_doctor(host, args.checkout or _default_checkout(host), _thresholds(args))
    if report.failed:
        print(report.render(), file=sys.stderr)
        return EXIT_FAILED
    scenario = module.build()
    if args.until and args.until not in [step.name for step in scenario.steps]:
        print("vps-sim: unknown step {} for {}".format(args.until, args.scenario), file=sys.stderr)
        return EXIT_USAGE
    source = resolve_checkout(host, args.source or components.TOOLS_DIR).root
    options = {}
    previous = getattr(args, "previous_source", None)
    if isinstance(previous, str) and previous:
        if "previous_source" not in getattr(module, "OPTIONS", ()):
            print("vps-sim: {} does not take --previous-source".format(args.scenario), file=sys.stderr)
            return EXIT_USAGE
        options["previous_source"] = resolve_checkout(host, previous).root
    store = _store(host, args)
    manifest = store.create(report.facts)
    run_dir = manifest["run_dir"]["path"]
    log = RunLog(os.path.join(run_dir, LOG))
    store.log = log
    log("run {} scenario {} (source {})".format(manifest["run_id"], args.scenario, source))
    if options:
        log("previous source {}".format(options["previous_source"]))
    state = module.State(host=host, context=_context(store, manifest, log), source_root=source,
                         runner_cli=args.runner_cli, **options)
    evidence = os.path.join(run_dir, "scenario-{}.json".format(args.scenario))
    meta = {"run_id": manifest["run_id"], "scenario": args.scenario, "host": host.machine(),
            "system": host.system(), "macos": host.mac_version(),
            "doctor": {k: report.facts.get(k) for k in ("python", "openssl_dir", "limactl", "accelerator")},
            "until": args.until, "kept": bool(args.keep)}
    result = None
    try:
        result = framework.run_scenario(scenario, state, log=log, evidence_path=evidence, meta=meta, until=args.until)
    finally:
        try:
            with store.cleanup_guard(manifest["run_id"]):
                failures = state.closers.close_all(log, keep=bool(args.keep))
                if args.keep:
                    log("keeping run {}; remove with `vps-sim down --run-id {}`".format(
                        manifest["run_id"], manifest["run_id"]))
                    teardown = {"ok": not failures, "kept": True, "failures": failures}
                else:
                    outcome = store.teardown(manifest["run_id"])
                    teardown = {"ok": outcome.ok and not failures, "removed": outcome.removed,
                                "failures": failures + outcome.failures}
        except RunError as error:
            log("cleanup blocked: {}".format(error))
            teardown = {"ok": False, "kept": True, "failures": [str(error)]}
        if result is not None:
            result.teardown = teardown
            framework.final_evidence(evidence, result, meta)
    print(framework.render(result))
    print("evidence: {}".format(evidence))
    if result.status == framework.FAILED:
        return EXIT_TEARDOWN if not teardown["ok"] else EXIT_FAILED
    return EXIT_NOT_IMPLEMENTED if result.status == framework.BLOCKED else EXIT_OK


def cmd_shell(host: Host, args) -> int:
    _require_run(host, args)
    components.require("shell", [components.RUNNER_VM])
    raise components.ComponentUnavailable("runner shell", ["#472 (later slice)"])


def cmd_proxy(host: Host, args) -> int:
    _require_run(host, args)
    components.require("browser proxy", [components.RUNNER_VM, components.DNS_ACME])
    raise components.ComponentUnavailable("browser proxy", ["#472 (later slice)"])


def cmd_down(host: Host, args) -> int:
    validate_run_id(args.run_id)
    store = _store(host, args)
    manifest = store.load(args.run_id)
    store.log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    result = store.teardown(args.run_id, purge=args.purge)
    for item in result.removed:
        print("removed: {}".format(item))
    for item in result.failures:
        print("FAILED: {}".format(item), file=sys.stderr)
    if not result.ok:
        print("teardown incomplete; resources above were left in place", file=sys.stderr)
        return EXIT_TEARDOWN
    print("run {} is down{}".format(args.run_id, "" if args.purge else
                                     "; output kept in {}".format(store.run_dir(args.run_id))))
    return EXIT_OK


def cmd_guest_status(host: Host, args) -> int:
    validate_run_id(args.run_id)
    record = _store(host, args).guest_operation_status(args.run_id)
    if record is None:
        print("run {}: no unresolved guest operation".format(args.run_id))
        return EXIT_OK
    print("run {}: unresolved guest {} operation {}; local observations: {}".format(
        args.run_id, record["operation"], record["operation_id"], ", ".join(record["observations"]) or "none"))
    if "follows" in record:
        print("run {}: continues held {} {}".format(args.run_id, record["follows"].get("operation", "restore"),
                                                    record["follows"]["operation_id"]))
    if "fenced_receipt" in record:
        settle = HOLDABLE[record["operation"]]
        print("run {}: fenced {} awaiting {}; reconcile only with the guest's clear {} receipt for operation {}".format(
            args.run_id, record["operation"], settle, settle, record["operation_id"]))
    return EXIT_TEARDOWN


def cmd_guest_reconcile(host: Host, args) -> int:
    validate_run_id(args.run_id)
    store = _store(host, args)
    manifest = store.load(args.run_id)
    store.log = RunLog(os.path.join(manifest["run_dir"]["path"], LOG))
    receipt = store.read_guest_receipt(args.receipt)
    store.reconcile_guest_operation(args.run_id, args.operation_id, receipt, accept_failed=args.accept_failed)
    store.log("run {}: guest operation {} reconciled from its completion receipt".format(
        args.run_id, args.operation_id))
    print("run {}: guest operation {} reconciled; `vps-sim down --run-id {}` may proceed".format(
        args.run_id, args.operation_id, args.run_id))
    return EXIT_OK


def cmd_list(host: Host, args) -> int:
    for manifest in _store(host, args).list_runs():
        live = sum(1 for r in manifest["resources"] if r.get("state") != "removed")
        print("{}  {:<20} {} live resource(s)  {}".format(
            manifest["run_id"], manifest.get("state"), live, manifest.get("created_at")))
    return EXIT_OK


def _image_cache():
    if components.TOOLS_DIR not in sys.path:
        sys.path.insert(0, components.TOOLS_DIR)
    import image_cache  # beside the harness package (#549)
    return image_cache


def cmd_cache(host: Host, args) -> int:
    checkout = resolve_checkout(host, args.checkout or _default_checkout(host))
    module = _image_cache()
    cache = module.ImageCache(checkout.artifacts)
    try:
        if args.action == "prune":
            removed = cache.prune()
            print("removed {} cached image(s) from {}".format(len(removed), cache.root))
        else:
            entries = cache.entries()
            print("{}: {} cached image(s)".format(cache.root, len(entries)))
            for name, size in entries:
                print("  {}  {} bytes".format(name, size))
    except (module.ImageCacheError, OSError) as error:
        print("vps-sim: image cache: {}".format(error), file=sys.stderr)
        return EXIT_FAILED
    return EXIT_OK


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="vps-sim", description="Local VPS simulator harness (macOS Lima/VZ or Linux Lima/QEMU+KVM).")
    parser.add_argument("--checkout", help="owning git checkout (default: VPS_SIM_CHECKOUT or this checkout)")
    sub = parser.add_subparsers(dest="command", required=True)

    def thresholds(p):
        p.add_argument("--min-disk-gib", type=float, default=doctor.Thresholds.min_disk_gib)
        p.add_argument("--min-ram-gib", type=float, default=doctor.Thresholds.min_total_ram_gib)
        p.add_argument("--min-available-ram-gib", type=float, default=doctor.Thresholds.min_available_ram_gib)

    p = sub.add_parser("doctor", help="check host prerequisites")
    p.add_argument("--json", action="store_true")
    thresholds(p)
    p.set_defaults(func=cmd_doctor)

    p = sub.add_parser("up", help="create an isolated run and start the simulator")
    p.add_argument("--isolation-only", action="store_true",
                   help="only create the run directory, LIMA_HOME and manifest (no VMs)")
    p.add_argument("--runner-cli", help="Linux Seed CLI for the guest architecture built with EnableVpsSimulator=true (#468)")
    p.add_argument("--registry-disk-gib", type=int, default=0,
                   help="mount a run-scoped sparse APFS image of this size for registry storage (macOS only)")
    p.add_argument("--keep-on-failure", action="store_true")
    thresholds(p)
    p.set_defaults(func=cmd_up)

    p = sub.add_parser("run", help="run a scenario (registered scenarios create and remove their own run)")
    p.add_argument("scenario", choices=SCENARIOS + tuple(sorted(_scenarios())))
    p.add_argument("--run-id", help="existing run (only for `smoke`)")
    p.add_argument("--runner-cli", help="prebuilt Linux simulator CLI for the guest architecture instead of building it")
    p.add_argument("--source", help="clean git checkout to build and package (default: this tool's checkout)")
    p.add_argument("--previous-source",
                   help="upgrade-rollback: clean git checkout of the previous (installed) revision; "
                        "--source is the upgrade candidate")
    p.add_argument("--until", help="stop after this step; later steps are recorded as not-run")
    p.add_argument("--keep", action="store_true", help="keep VMs and run state for inspection")
    thresholds(p)
    p.set_defaults(func=cmd_run)

    for name, func, text in (("shell", cmd_shell, "open a shell on the runner VM"),
                             ("proxy", cmd_proxy, "start the isolated browser proxy")):
        p = sub.add_parser(name, help=text)
        p.add_argument("--run-id", required=True)
        p.set_defaults(func=func)

    p = sub.add_parser("down", help="remove only the resources recorded in a run's manifest")
    p.add_argument("--run-id", required=True)
    p.add_argument("--purge", action="store_true", help="also remove the run's output directory")
    p.set_defaults(func=cmd_down)

    p = sub.add_parser("guest-status", help="show a run's unresolved guest maintenance operation")
    p.add_argument("--run-id", required=True)
    p.set_defaults(func=cmd_guest_status)

    p = sub.add_parser("guest-reconcile",
                       help="clear an uncertain guest operation from its guest completion receipt")
    p.add_argument("--run-id", required=True)
    p.add_argument("--operation-id", required=True)
    p.add_argument("--receipt", required=True,
                   help="private (0600) JSON completion receipt copied from the guest for this operation")
    p.add_argument("--accept-failed", action="store_true",
                   help="also clear a completed, quiescent operation that failed with a clear fence")
    p.set_defaults(func=cmd_guest_reconcile)

    p = sub.add_parser("list", help="list runs in this checkout")
    p.set_defaults(func=cmd_list)

    p = sub.add_parser("cache", help="show or prune the shared, digest-verified base image cache")
    p.add_argument("action", choices=("status", "prune"))
    p.set_defaults(func=cmd_cache)
    return parser


def main(argv: Optional[List[str]] = None, host: Optional[Host] = None) -> int:
    args = build_parser().parse_args(argv)
    host = host or Host()
    try:
        return args.func(host, args)
    except components.ComponentUnavailable as error:
        print("vps-sim: {}".format(error), file=sys.stderr)
        return EXIT_NOT_IMPLEMENTED
    except (RunError, CheckoutError) as error:
        print("vps-sim: {}".format(error), file=sys.stderr)
        return EXIT_FAILED
