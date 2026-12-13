# SPDX-License-Identifier: MPL-2.0
import base64
import contextlib
import hashlib
import io
import json
import os
import shlex
import stat
import subprocess
import sys
import tarfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from scenarios import backup_restore as br, framework, registry, seed_deploy
from scenarios.framework import Closers, StepFailed
from scenarios.guest import maintenance_op, owner
from scenarios.runner_vm import CommandResult

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, scratch_dir  # noqa: E402
from harness import runs  # noqa: E402
from harness.checkout import Checkout  # noqa: E402
from harness.system import Result  # noqa: E402

ARCHIVE_SHA = "a" * 64
CA_SHA = "c" * 64
IDENTITY = b"AGE-SECRET-KEY-1TESTONLYNOTAREALKEY\n"


class FakeEmulator:
    url = "http://127.0.0.1:9/v1/"
    instance_id = "e" * 32

    def close(self):
        pass


def report(state, **extra):
    return dict({"state": state, "artifactTrust": br.LOCAL_TRUST, "sourceArchiveSha256": ARCHIVE_SHA}, **extra)


SETTLED = {op: settled for op, (_s, _c, settled) in maintenance_op.EXPECTED.items()}


def guest(command, result, exit_code, status=None, *, receipt=True, tamper=None):
    """What the guest wrapper prints for `command`: the receipt is derived by the real wrapper code."""
    argv = shlex.split(command.split(" && ")[-1])
    split = argv.index("--")
    options, maintenance = argv[:split], argv[split + 1:]
    operation_id = options[options.index("--operation-id") + 1]
    operation = options[options.index("--operation") + 1]
    status = SETTLED[operation] if status is None else status
    derived = maintenance_op.derive_receipt(operation_id, operation, exit_code, result, {"state": status},
                                            keep_fenced="--keep-fenced" in maintenance)
    envelope = {"receipt": derived if receipt else None, "exit": exit_code, "result": result, "status": status,
                "command_sha256": maintenance_op.command_sha256(maintenance)}
    if tamper:
        tamper(envelope)
    return CommandResult(0, "build noise\n" + maintenance_op.MARKER + json.dumps(envelope) + "\n")


class BackupRestoreTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)
        os.makedirs(os.path.join(self.root, ".local", "artifacts"))
        host = FakeHost({("git", "-C", self.root, "check-ignore"): Result(0),
                         ("git", "-C"): Result(0, self.root + "\n")})
        patcher = mock.patch.object(runs.sockets, "planned_socket_paths", return_value=("", []))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.store = runs.RunStore(host, Checkout(self.root))
        manifest = self.store.create({})
        self.run_id = manifest["run_id"]
        self.journal = os.path.join(manifest["run_dir"]["path"], runs.GUEST_JOURNAL)
        self.events = []
        self.status = {"status": "ready", "instance_id": FakeEmulator.instance_id, "unsettled": {}}
        self.state = SimpleNamespace(
            context=SimpleNamespace(run_id=self.run_id, run_dir=manifest["run_dir"]["path"],
                                    record=self.store.recorder(manifest)),
            components=SimpleNamespace(supervised_emulator_status=self.supervised_status),
            emulator=FakeEmulator(), target={"ipv4": "192.168.5.10"}, seed_id="0123456789abcdef" * 2,
            facts={"archive_sha256": ARCHIVE_SHA}, maintenance={}, markers={}, closers=Closers(),
            capabilities=mock.Mock(), source_root="/src", driver=SimpleNamespace(run=object()))
        self.paths = {"operation": "/var/lib/selfrun-seed/x", "assets": "/var/lib/selfrun-seed/x/assets/" + ARCHIVE_SHA,
                      "archive_sha256": ARCHIVE_SHA, "runner_sha256": "b" * 64, "ca_sha256": CA_SHA,
                      "ipv4": "192.168.5.10", "acme_directory": "https://acme.test:14000/dir",
                      "hetzner_api": "http://192.168.5.2:8080/v1/", "identity": "/m/run-1/keys/identity",
                      "recipients": "/m/run-1/keys/recipients", "backups": "/m/run-1/backups",
                      "installation_id": "inst-1", "wrapper": "/m/run-1/maintenance_op.py", "wrapper_sha256": "d" * 64,
                      "operations": "/m/run-1/operations"}
        self.state.maintenance = dict(self.paths)

    def supervised_status(self, context):
        self.events.append(("status", context.run_id))
        return dict(self.status)

    def guarded(self):
        if not os.path.exists(self.journal):
            return None
        with open(self.journal) as source:
            return json.load(source)

    def remote(self, *replies):
        replies = iter(replies)

        def run(_state, command, **_kwargs):
            journal = self.guarded()
            self.events.append(("remote", journal and journal["operation_id"], command))
            reply = next(replies)
            if isinstance(reply, BaseException):
                raise reply
            return reply(command) if callable(reply) else reply
        return mock.patch.object(seed_deploy, "_target_root", side_effect=run)

    def backup(self, **kwargs):
        return br._guarded(self.state, "backup", ["--backup-dir", "/m/run-1/backups"], timeout=5, expect_exit=0,
                           expect_state="backup_saved", **kwargs)

    def test_registered_and_supervised_emulator_takes_over_after_runner_and_dns(self):
        self.assertIs(registry()[br.NAME], br)
        steps = br.build().steps
        names = [s.name for s in steps]
        self.assertEqual(steps[0].name, "prerequisites")
        self.assertTrue(all(s.requires for s in steps[1:]))
        emulator = {s.name: s for s in steps}["emulator"]
        self.assertIs(emulator.run, br.step_supervised_emulator)
        self.assertEqual(emulator.requires, ("runner", "dns-acme"))
        self.assertLess(names.index("runner"), names.index("emulator"))
        self.assertEqual(names.index("dns-acme") + 1, names.index("emulator"))
        self.assertLess(names.index("emulator"), names.index("emulator-forward"))
        self.assertEqual(names[-len(br.MAINTENANCE_STEPS):],
                         ["maintenance-inputs", "state-baseline", "backup", "verify-backup", "state-change", "restore",
                          "restored-state", "restore-confirm", "post-restore-health"])
        self.assertIs({s.name: s for s in seed_deploy.STEPS}["emulator"].run, seed_deploy.step_emulator)

    def test_prerequisites_need_a_harness_run_before_any_vm(self):
        state = SimpleNamespace(context=SimpleNamespace(run_id="x"), capabilities=mock.Mock(), source_root="/src")
        result = framework.run_scenario(br.build(), state, log=lambda _m: None)
        self.assertEqual(result.status, framework.FAILED)
        self.assertEqual(result.records[0].name, "prerequisites")
        self.assertTrue(all(r.status != framework.PASSED for r in result.records))
        state.capabilities.require.assert_not_called()
        br.step_prerequisites(self.state)
        self.state.capabilities.require.assert_called_once_with("/src", ["local-maintenance"])

    def test_supervised_emulator_step_delegates_the_lima_run(self):
        handle = FakeEmulator()
        start = mock.Mock(return_value=handle)
        self.state.components.start_supervised_emulator = start
        self.state.emulator = None
        evidence = br.step_supervised_emulator(self.state)
        start.assert_called_once_with(self.state.context, driver="lima", lima_run=self.state.driver.run)
        self.assertIs(self.state.emulator, handle)
        self.assertEqual(evidence["instance_id"], handle.instance_id)
        self.status["status"] = "lost"
        with self.assertRaises(StepFailed):
            br.step_supervised_emulator(self.state)

    def test_guard_is_durable_before_the_command_and_resolved_only_by_its_guest_receipt(self):
        with self.remote(lambda c: guest(c, report("backup_saved", backupId="b1"), 0)):
            result, operation_id = self.backup()
        status, remote = self.events
        self.assertEqual(status[0], "status")
        self.assertEqual(remote[1], operation_id)
        self.assertIn("--operation-id {} --operation backup -- python3 -B".format(operation_id), remote[2])
        self.assertIn("sha256sum --check --strict --status && python3 -B /m/run-1/maintenance_op.py run", remote[2])
        self.assertEqual(result["backupId"], "b1")
        self.assertIsNone(self.guarded())
        self.assertTrue(self.store.teardown(self.run_id).ok)

    def test_every_unproven_outcome_retains_the_guard(self):
        def other_id(envelope):
            envelope["receipt"]["operation_id"] = "f" * 32

        def other_command(envelope):
            envelope["command_sha256"] = "0" * 64
        cases = {
            "no marker": CommandResult(0, "not json"),
            "no receipt": lambda c: guest(c, report("backup_saved"), 0, receipt=False),
            "failed": lambda c: guest(c, report("rolled_back"), 2),
            "fenced": lambda c: guest(c, report("backup_saved"), 0, status="fenced"),
            "other operation id": lambda c: guest(c, report("backup_saved"), 0, tamper=other_id),
            "other command": lambda c: guest(c, report("backup_saved"), 0, tamper=other_command),
            "timeout": TimeoutError("ssh timed out"),
            "interrupt": KeyboardInterrupt(),
        }
        for name, reply in cases.items():
            with self.subTest(name):
                expected = type(reply) if isinstance(reply, BaseException) else StepFailed
                with self.remote(reply), self.assertRaises(expected):
                    self.backup()
                self.assertEqual(self.guarded()["operation"], "backup")
                self.assertFalse(self.store.teardown(self.run_id).ok)
                os.unlink(self.journal)

    def test_receipt_success_still_checks_the_reported_authority(self):
        with self.remote(lambda c: guest(c, dict(report("backup_saved"), artifactTrust="published"), 0)):
            with self.assertRaisesRegex(StepFailed, "artifact authority"):
                self.backup()
        self.assertIsNone(self.guarded())  # the guest proved the maintenance clear; only the evidence is wrong

    def test_never_runs_unguarded_or_against_an_unsupervised_emulator(self):
        self.state.context.record = lambda _resource: None
        with self.remote() as remote, self.assertRaises(runs.RunError):
            self.backup()
        remote.assert_not_called()
        self.state.context.record = self.store.recorder(self.store.load(self.run_id))
        for status in ({"status": "lost"}, {"status": "ready", "instance_id": "other", "unsettled": {}},
                       {"status": "ready", "instance_id": FakeEmulator.instance_id, "unsettled": {"create": ["1"]}}):
            with self.subTest(status=status):
                self.status = status
                with self.remote() as remote, self.assertRaises(StepFailed):
                    self.backup()
                remote.assert_not_called()
                self.assertIsNone(self.guarded())
        self.state.emulator = None
        with self.remote() as remote, self.assertRaises(StepFailed):
            self.backup()
        remote.assert_not_called()

    def test_exact_real_maintenance_invocation(self):
        command = br.maintenance_command(self.paths, "restore", ["--archive", "/m/run-1/backups/b1.backup",
                                                                 "--identity-file", "/m/run-1/keys/identity",
                                                                 "--confirm-replace-live", "inst-1"])
        assets = self.paths["assets"]
        self.assertEqual(command, (
            "cd {a} && printf '%s  %s\\n' {s} source.tar.gz {r} local-source.py {c} test-acme-directory-ca.pem | "
            "sha256sum --check --strict --status && python3 -B {a}/local-source.py maintenance restore "
            "--source-archive {a}/source.tar.gz --sha256 {s} --tag server-v0.0.1-local.1 "
            "--config /var/lib/selfrun-seed/x/configuration.json --recovery-dir /var/lib/selfrun-seed/x/recovery "
            "--public-address 192.168.5.10 --test-acme-directory https://acme.test:14000/dir "
            "--test-acme-directory-ca {a}/test-acme-directory-ca.pem --test-acme-directory-ca-sha256 {c} "
            "--test-hetzner-api http://192.168.5.2:8080/v1/ --archive /m/run-1/backups/b1.backup "
            "--identity-file /m/run-1/keys/identity --confirm-replace-live inst-1").format(
                a=assets, s=ARCHIVE_SHA, r="b" * 64, c=CA_SHA))
        argv = br.maintenance_argv(self.paths, "restore", ["--archive", "x"])
        self.assertEqual(br.command_sha256(argv), maintenance_op.command_sha256(argv))
        wrapped = br.wrapper_command(self.paths, "a" * 32, "restore", argv)
        self.assertTrue(wrapped.endswith(" -- " + shlex.join(argv)))

    def test_full_maintenance_sequence_restores_state_and_holds_the_restore_fence(self):
        self.state.markers = {k: "vps-sim-{}-x".format(k) for k in ("keep", "drop", "fence", "open")}
        plans = set()
        journals = []

        def owner(_state, command, extra="", timeout=0):
            name = extra.split()[-1] if extra else None
            if command == "plan-list":
                return {"names": sorted(plans)}
            if command == "plan-create":
                plans.add(name)
            elif command == "plan-delete":
                plans.discard(name)
            elif command == "plan-fenced-probe":
                return {"http": 503, "code": "maintenance_in_progress"}
            return {}

        archive = "/m/run-1/backups/b1.backup"
        snapshot = {}

        def remote(_state, command, **_kwargs):
            op = command.split(" maintenance ", 1)[1].split()[0]
            journals.append((op, self.guarded()))
            if op == "backup":
                snapshot["plans"] = set(plans)
                return guest(command, report("backup_saved", backupId="b1", archive=archive,
                                             fullCoordinatedBackup=True), 0)
            if op == "verify-backup":
                return guest(command, report("backup_verified", backupId="b1"), 0)
            if op == "restore":
                plans.clear()
                plans.update(snapshot["plans"])
                return guest(command, report("restored_fenced", backupId="b1", operationId="op-1"), 2)
            self.assertNotIn("teardown", [e[0] for e in self.events])
            self.assertFalse(self.store.teardown(self.run_id).ok)  # still fenced between restore and confirm
            return guest(command, report("restore_confirmed", backupId="b1", operationId="op-1"), 0)

        with mock.patch.object(seed_deploy, "_owner", side_effect=owner), \
             mock.patch.object(seed_deploy, "_target_root", side_effect=remote), \
             mock.patch.object(seed_deploy, "step_control_plane_health", return_value={"api": "ok"}), \
             mock.patch.object(seed_deploy, "step_worker_test_ca_trust", return_value={"restarted": True}) as worker:
            for step in br.MAINTENANCE_STEPS[1:]:
                step.run(self.state)
        self.assertEqual(plans, {"vps-sim-keep-x"})
        self.assertEqual([op for op, _ in journals], ["backup", "verify-backup", "restore", "restore-confirm"])
        self.assertTrue(all(journal and journal["operation"] == op for op, journal in journals))
        restore, confirm = journals[2][1], journals[3][1]
        self.assertEqual(confirm["follows"]["operation_id"], restore["operation_id"])
        self.assertEqual(confirm["follows"]["receipt"]["maintenance"], "fenced")
        self.assertIsNone(self.guarded())
        self.assertTrue(self.store.teardown(self.run_id).ok)
        worker.assert_called_once()

    def test_failed_restore_confirm_keeps_the_fence_guarded(self):
        self.state.maintenance.update(archive="/m/run-1/backups/b1.backup", backup_id="b1")
        failures = (lambda c: guest(c, report("restore_failed"), 2, status="fenced"),
                    lambda c: guest(c, report("restore_confirmed", operationId="op-1"), 0, receipt=False),
                    TimeoutError("ssh timed out"))
        for reply in failures:
            with self.subTest(reply=reply):
                with self.remote(lambda c: guest(c, report("restored_fenced", backupId="b1", operationId="op-1"), 2)):
                    br.step_restore(self.state)
                held = self.guarded()
                self.assertEqual(held["fenced_receipt"]["maintenance"], "fenced")
                self.assertFalse(self.store.teardown(self.run_id).ok)
                expected = type(reply) if isinstance(reply, BaseException) else StepFailed
                with self.remote(reply), self.assertRaises(expected):
                    br.step_restore_confirm(self.state)
                self.assertEqual(self.guarded()["operation"], "restore-confirm")
                self.assertEqual(self.guarded()["follows"]["operation_id"], held["operation_id"])
                self.assertFalse(self.store.teardown(self.run_id).ok)
                with self.assertRaises(runs.RunError):  # the held restore was continued exactly once
                    self.store.record_guest_intent(self.run_id, "restore-confirm", follows=held["operation_id"])
                os.unlink(self.journal)

    def test_restore_that_ends_clear_or_failed_is_not_held(self):
        self.state.maintenance.update(archive="/m/run-1/backups/b1.backup", backup_id="b1")
        for status, result, code in (("maintenance_idle", "restored_fenced", 2), ("fenced", "rolled_back", 2)):
            with self.subTest(status=status), self.assertRaises(StepFailed), \
                 self.remote(lambda c: guest(c, report(result, backupId="b1", operationId="op-1"), code,
                                             status=status)):
                br.step_restore(self.state)
            self.assertNotIn("fenced_receipt", self.guarded())
            self.assertNotIn("restore_guard", self.state.maintenance)
            os.unlink(self.journal)

    def test_restored_state_fails_when_change_survives_or_writes_open(self):
        self.state.markers = {k: "vps-sim-{}-x".format(k) for k in ("keep", "drop", "fence", "open")}
        cases = [({"vps-sim-keep-x", "vps-sim-drop-x"}, 503), (set(), 503), ({"vps-sim-keep-x"}, 201)]
        for names, probe in cases:
            with self.subTest(names=names, probe=probe), \
                 mock.patch.object(seed_deploy, "step_control_plane_health", return_value={}), \
                 mock.patch.object(seed_deploy, "_owner", side_effect=lambda _s, c, *_a, **_k: (
                     {"names": sorted(names)} if c == "plan-list" else {"http": probe, "code": None})):
                with self.assertRaises(StepFailed):
                    br.step_restored_state(self.state)

    def test_backup_must_land_in_the_run_backup_directory(self):
        self.state.maintenance = dict(self.paths)
        for archive in ("/elsewhere/b1.backup", "/m/run-1/backups/../keys/b1.backup", None):
            with self.subTest(archive=archive), self.remote(lambda c: guest(c, report(
                    "backup_saved", backupId="b1", archive=archive, fullCoordinatedBackup=True), 0)):
                with self.assertRaises(StepFailed):
                    br.step_backup(self.state)
            self.assertIsNone(self.guarded())

    def test_inputs_escrow_identity_privately_and_keep_it_out_of_evidence(self):
        archive = os.path.join(self._tmp.name, "source.tar.gz")
        runner = b"print('runner')\n"
        with tarfile.open(archive, "w:gz") as tar:
            info = tarfile.TarInfo(br.RUNNER_MEMBER)
            info.size = len(runner)
            tar.addfile(info, io.BytesIO(runner))
        self.state.archive_path = archive
        self.state.dns = SimpleNamespace(directory_ca={"sha256": CA_SHA}, directory_url="https://acme.test:14000/dir")
        self.state.test_hetzner_api = "http://192.168.5.2:8080/v1/"
        digest = hashlib.sha256(IDENTITY).hexdigest()
        wrapper = hashlib.sha256(Path(br.WRAPPER).read_bytes()).hexdigest()
        outputs = [CommandResult(0, "inst-1\n"), CommandResult(0, "identity=" + digest + "\n"),
                   CommandResult(0, base64.b64encode(IDENTITY).decode() + "\n"), CommandResult(0, ""),
                   CommandResult(0, wrapper + "  /var/lib/selfrun-vps-sim-maintenance/x/maintenance_op.py\n")]
        with self.remote(*outputs) as remote:
            evidence = br.step_maintenance_inputs(self.state)
        escrow = os.path.join(self.state.context.run_dir, "maintenance", "age-identity")
        self.assertEqual(stat.S_IMODE(os.stat(os.path.dirname(escrow)).st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(os.stat(escrow).st_mode), 0o600)
        self.assertEqual(Path(escrow).read_bytes(), IDENTITY)
        self.assertNotIn("AGE-SECRET-KEY", json.dumps(framework.sanitize(evidence)))
        self.assertEqual(self.state.maintenance["runner_sha256"], hashlib.sha256(runner).hexdigest())
        self.assertEqual(self.state.maintenance["installation_id"], "inst-1")
        self.assertIn("sha256sum --check --strict", remote.call_args_list[-2].args[1])
        self.assertEqual(remote.call_args_list[-1].kwargs["input_bytes"], Path(br.WRAPPER).read_bytes())
        self.assertEqual(self.state.maintenance["wrapper_sha256"], wrapper)
        self.assertNotIn(" maintenance ", " ".join(c.args[1] for c in remote.call_args_list))
        os.remove(escrow)
        outputs[2] = CommandResult(0, base64.b64encode(b"tampered").decode())
        with self.remote(*outputs), self.assertRaises(StepFailed):
            br.step_maintenance_inputs(self.state)
        self.assertFalse(os.path.exists(escrow))


class GuestWrapperTests(unittest.TestCase):
    """Runs the real guest wrapper against a stand-in maintenance tool (no VM)."""

    FAKE = (
        "import json, os, sys\n"
        "plan = json.load(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'plan.json')))\n"
        "op = sys.argv[sys.argv.index('maintenance') + 1]\n"
        "with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'calls'), 'a') as calls:\n"
        "    calls.write(json.dumps(sys.argv[1:]) + '\\n')\n"
        "reply = plan[op]\n"
        "if reply.get('stdout') is not None:\n"
        "    print('progress noise')\n"
        "    print(reply['stdout'])\n"
        "sys.exit(reply['exit'])\n")

    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.dir = os.path.realpath(self._tmp.name)
        self.tool = os.path.join(self.dir, "local-source.py")
        Path(self.tool).write_text(self.FAKE)
        self.state = os.path.join(self.dir, "operations")

    def run_wrapper(self, operation, plan, operation_id="a" * 32, extra=()):
        Path(self.dir, "plan.json").write_text(json.dumps(plan))
        argv = [sys.executable, "-B", self.tool, "maintenance", operation, "--sha256", ARCHIVE_SHA] + list(extra)
        done = subprocess.run([sys.executable, "-B", br.WRAPPER, "run", "--state-dir", self.state,
                               "--operation-id", operation_id, "--operation", operation, "--"] + argv,
                              capture_output=True, text=True, timeout=60)
        lines = [line for line in done.stdout.splitlines() if line.startswith(maintenance_op.MARKER)]
        self.assertEqual(len(lines), 1, done.stdout + done.stderr)
        envelope = json.loads(lines[0][len(maintenance_op.MARKER):])
        self.assertEqual(envelope["command_sha256"], maintenance_op.command_sha256(argv))
        return envelope, done.returncode

    def test_restore_receipt_is_derived_from_the_tool_result_and_status(self):
        plan = {"restore": {"stdout": json.dumps(report("restored_fenced", operationId="op-1")), "exit": 2},
                "status": {"stdout": json.dumps({"state": "restore_pending_confirmation"}), "exit": 2}}
        envelope, code = self.run_wrapper("restore", plan, extra=["--archive", "/b/1.backup", "--identity-file", "/k",
                                                                  "--confirm-replace-live", "inst-1"])
        self.assertEqual(code, 0)
        self.assertEqual(envelope["receipt"], {"schema": 1, "operation_id": "a" * 32, "operation": "restore",
                                               "state": "completed", "outcome": "succeeded", "maintenance": "fenced"})
        self.assertEqual(envelope["exit"], 2)
        self.assertEqual(envelope["result"]["state"], "restored_fenced")
        calls = [json.loads(line) for line in Path(self.dir, "calls").read_text().splitlines()]
        self.assertEqual(calls[1], ["maintenance", "status", "--sha256", ARCHIVE_SHA])
        operation = os.path.join(self.state, "a" * 32 + ".restore")
        self.assertEqual(stat.S_IMODE(os.stat(operation).st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(os.stat(os.path.join(operation, "receipt.json")).st_mode), 0o600)
        self.assertEqual(runs.RunStore._held_fenced(envelope["receipt"], "a" * 32, "restore"), True)

    def test_failures_never_produce_a_safe_receipt(self):
        crash = {"backup": {"stdout": None, "exit": 1},
                 "status": {"stdout": json.dumps({"state": "maintenance_idle"}), "exit": 0}}
        envelope, _ = self.run_wrapper("backup", crash, operation_id="b" * 32)
        self.assertEqual((envelope["receipt"]["outcome"], envelope["receipt"]["maintenance"]), ("failed", "clear"))
        self.assertIsNone(envelope["result"])
        fenced = {"backup": {"stdout": json.dumps(report("backup_saved")), "exit": 0},
                  "status": {"stdout": json.dumps({"state": "maintenance_incomplete"}), "exit": 2}}
        envelope, _ = self.run_wrapper("backup", fenced, operation_id="c" * 32)
        self.assertEqual((envelope["receipt"]["outcome"], envelope["receipt"]["maintenance"]), ("failed", "fenced"))
        unknown = {"backup": {"stdout": json.dumps(report("backup_saved")), "exit": 0},
                   "status": {"stdout": None, "exit": 1}}
        envelope, _ = self.run_wrapper("backup", unknown, operation_id="d" * 32)
        self.assertIsNone(envelope["receipt"])
        self.assertEqual(envelope["exit"], 0)

    def test_operation_id_runs_once_and_command_must_match_the_operation(self):
        plan = {"verify-backup": {"stdout": json.dumps(report("backup_verified")), "exit": 0},
                "status": {"stdout": json.dumps({"state": "maintenance_idle"}), "exit": 0}}
        envelope, _ = self.run_wrapper("verify-backup", plan)
        self.assertEqual(envelope["receipt"]["outcome"], "succeeded")
        again = subprocess.run([sys.executable, "-B", br.WRAPPER, "run", "--state-dir", self.state,
                                "--operation-id", "a" * 32, "--operation", "verify-backup", "--", self.tool,
                                "maintenance", "verify-backup"], capture_output=True, text=True, timeout=60)
        self.assertNotEqual(again.returncode, 0)
        self.assertNotIn(maintenance_op.MARKER, again.stdout)
        for argv in (["maintenance", "restore"], ["status"]):
            with self.subTest(argv=argv), self.assertRaises(SystemExit):
                maintenance_op.status_argv(argv, "backup")
        shown = subprocess.run([sys.executable, "-B", br.WRAPPER, "show", "--state-dir", self.state,
                                "--operation-id", "a" * 32, "--operation", "verify-backup"],
                               capture_output=True, text=True, timeout=60)
        self.assertEqual(json.loads(shown.stdout[len(maintenance_op.MARKER):]), envelope)


class PlanMarkerTests(unittest.TestCase):
    def run_owner(self, command, plans, *, name="vps-sim-keep-x", reply=None):
        client = mock.Mock()
        calls = {("GET", "/api/plans?organizationId=org"): plans,
                 ("GET", "/api/providers?organizationId=org"): [{"id": "prov", "providerType": "hetzner"}]}
        client.call.side_effect = lambda method, path, body=None, **kw: calls.get((method, path), reply)
        args = SimpleNamespace(command=command, name=name, api="a", console="c", email="e", secret_dir="d",
                               region="fsn1", sku="cax11", image="ubuntu-24.04",
                               build_platform="linux/arm64")
        out = io.StringIO()
        with mock.patch.object(owner, "_owner_session", return_value=(client, "org")), \
             contextlib.redirect_stdout(out):
            owner.plan_marker(args)
        return client, json.loads(out.getvalue())

    def test_markers_and_fenced_probe(self):
        _, listed = self.run_owner("plan-list", [{"name": "b"}, {"name": "a"}], name=None)
        self.assertEqual(listed, {"names": ["a", "b"]})
        client, probe = self.run_owner("plan-fenced-probe", [], reply={"error": {"code": "maintenance_in_progress"}})
        self.assertEqual(probe, {"http": 503, "code": "maintenance_in_progress"})
        self.assertEqual(client.call.call_args.kwargs["expect"], (503,))
        client, deleted = self.run_owner("plan-delete", [{"name": "vps-sim-keep-x", "id": "p1"}])
        client.call.assert_called_with("DELETE", "/api/plans/p1", expect=(204,))
        for command, plans, name in (("plan-delete", [], "vps-sim-keep-x"),
                                     ("plan-create", [{"name": "vps-sim-keep-x", "id": "p1"}], "vps-sim-keep-x"),
                                     ("plan-create", [], "Keep; rm")):
            with self.subTest(command=command, name=name), self.assertRaises(SystemExit):
                self.run_owner(command, plans, name=name)


if __name__ == "__main__":
    unittest.main()
