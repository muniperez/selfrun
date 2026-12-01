# SPDX-License-Identifier: MPL-2.0
"""Seams between the harness and components delivered by other issues.

Each seam is a small, explicit entry point. A missing component fails with
`not yet implemented: ... depends on #NNN` instead of silently degrading.

| Seam | Owner | Entry point |
| --- | --- | --- |
| Hetzner emulator | #482 | `hetzner.LoopbackServer(host, port, driver)` (present) |
| Supervised emulator | #547 | `start_supervised_emulator(context)`, `attach_supervised_emulator(context)`, `supervised_emulator_status(context)` (opt-in) |
| Lima VM driver | #487 | `lima_driver.create_run_driver(context) -> driver.VmDriver` |
| Runner VM | #487 | `lima_driver.start_runner(context, runner_cli, emulator_url) -> Runner` |
| DNS/ACME | #471 | `dns-acme/seam.py: start_for_run(context) -> handle with close()` |
| Runner CLI | #468 | `--runner-cli PATH`: Linux ARM64 Seed CLI built with EnableVpsSimulator=true |
| API/worker routing | #485 | packaged emulator routing for the control plane |
"""

import importlib.util
import os
import sys
import threading
from dataclasses import dataclass, field
from typing import Callable, Dict, List, Mapping, Optional, Sequence, Tuple

TOOLS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


class ComponentUnavailable(Exception):
    def __init__(self, what: str, issues: Sequence[str]):
        self.what = what
        self.issues = tuple(issues)
        super().__init__("not yet implemented: {} depends on {}".format(what, ", ".join(self.issues)))


@dataclass
class RunContext:
    """What a component receives. Components must record every resource they
    create with `record` *before* creating it, use `env` (run LIMA_HOME and
    PATH) for subprocesses, and log only through `log` (redacted)."""
    run_id: str
    checkout: str
    run_dir: str
    lima_home: str
    network: str
    env: Mapping[str, str]
    python: Optional[str]
    log: Callable[[str], None]
    record: Callable[[Dict], None]
    extras: Dict[str, str] = field(default_factory=dict)
    # Set by `create_driver` and the #487 runner; the DNS/ACME seam runs on the runner.
    driver: Optional[object] = None
    runner: Optional[object] = None


@dataclass(frozen=True)
class Seam:
    what: str
    relative_path: str
    attribute: str
    issue: str


LIMA_DRIVER = Seam("Lima/VZ VM driver", "lima_driver.py", "create_run_driver", "#487")
RUNNER_VM = Seam("runner VM", "lima_driver.py", "start_runner", "#487")
DNS_ACME = Seam("test DNS/ACME", os.path.join("dns-acme", "seam.py"), "start_for_run", "#471")
RUNNER_CLI = "#468"
CONTROL_PLANE_ROUTING = "#485"


def _load(seam: Seam, tools_dir: Optional[str]):
    path = os.path.join(tools_dir or TOOLS_DIR, seam.relative_path)
    if not os.path.isfile(path):
        raise ComponentUnavailable(seam.what, [seam.issue])
    if (tools_dir is None or os.path.abspath(tools_dir) == TOOLS_DIR) and os.sep not in seam.relative_path:
        # Same module object as a plain `import lima_driver`, so isinstance checks across seams agree.
        name = seam.relative_path[:-len(".py")]
    else:
        name = "vps_sim_seam_" + seam.relative_path.replace(os.sep, "_").replace("-", "_").replace(".py", "")
    module = sys.modules.get(name)
    if module is None:
        spec = importlib.util.spec_from_file_location(name, path)
        module = importlib.util.module_from_spec(spec)
        sys.modules[name] = module
        spec.loader.exec_module(module)
    entry = getattr(module, seam.attribute, None)
    if not callable(entry):
        raise ComponentUnavailable("{} (present but lacks harness seam `{}`)".format(seam.what, seam.attribute),
                                   [seam.issue])
    return entry


def missing(seams: Sequence[Seam], tools_dir: Optional[str] = None, runner_cli: Optional[str] = None,
            needs_cli: bool = False, needs_routing: bool = False) -> List[Tuple[str, str]]:
    """All unavailable prerequisites as (what, issue), without starting anything."""
    gaps = []
    for seam in seams:
        try:
            _load(seam, tools_dir)
        except ComponentUnavailable as error:
            gaps.append((error.what, seam.issue))
    if needs_cli and not (runner_cli and os.path.isfile(runner_cli)):
        gaps.append(("simulator-enabled Linux ARM64 runner CLI (--runner-cli)", RUNNER_CLI))
    if needs_routing:
        # No harness-visible switch exists yet for routing the packaged API and
        # worker to the emulator.
        gaps.append(("control-plane API/worker emulator routing", CONTROL_PLANE_ROUTING))
    return gaps


def require(what: str, seams: Sequence[Seam], **kwargs) -> None:
    gaps = missing(seams, **kwargs)
    if gaps:
        issues = sorted({issue for _, issue in gaps}, key=lambda i: int(i.lstrip("#")))
        raise ComponentUnavailable("{} ({})".format(what, "; ".join(w for w, _ in gaps)), issues)


def create_driver(context: RunContext, tools_dir: Optional[str] = None):
    context.driver = _load(LIMA_DRIVER, tools_dir)(context)
    return context.driver


def start_runner(context: RunContext, runner_cli: str, emulator_url: str, tools_dir: Optional[str] = None):
    context.runner = _load(RUNNER_VM, tools_dir)(context, runner_cli, emulator_url)
    return context.runner


def start_dns_acme(context: RunContext, tools_dir: Optional[str] = None):
    return _load(DNS_ACME, tools_dir)(context)


class EmulatorHandle:
    def __init__(self, server, thread: threading.Thread):
        self._server = server
        self._thread = thread
        host, port = server.server_address[:2]
        self.url = "http://{}:{}/v1/".format("[::1]" if ":" in host else host, port)

    def close(self) -> None:
        self._server.shutdown()
        self._server.server_close()
        self._thread.join()


def start_emulator(driver, host: str = "127.0.0.1", port: int = 0, tools_dir: Optional[str] = None) -> EmulatorHandle:
    """Serve the #482 Hetzner emulator on loopback, delegating VMs to `driver`."""
    tools_dir = tools_dir or TOOLS_DIR
    if tools_dir not in sys.path:
        sys.path.insert(0, tools_dir)
    import hetzner  # noqa: E402  (lives beside the harness package)

    server = hetzner.LoopbackServer(host, port, driver)
    thread = threading.Thread(target=server.serve_forever, name="vps-sim-emulator", daemon=False)
    thread.start()
    return EmulatorHandle(server, thread)


def start_supervised_emulator(context: RunContext, driver: str = "fake", lima_run=None):
    """Opt-in #547 seam: a run-owned emulator process that survives scenario interruption.

    Returns a handle with `url`, `close()` (detach only) and `stop()` (explicit teardown).
    Requires the run manifest and records the process through `context.record`. With
    `driver="lima"`, pass the run's `LimaRun`; it is delegated to the service, which is then
    the only process that mutates the run's VMs."""
    from . import emulator_supervisor
    return emulator_supervisor.start(context, driver=driver, lima_run=lima_run)


def attach_supervised_emulator(context: RunContext):
    """Re-attach (read/write API access) after a scenario restart; raises if unverifiable or lost."""
    from . import emulator_supervisor
    return emulator_supervisor.attach(context)


def supervised_emulator_status(context: RunContext) -> Dict:
    """Read-only status for guards: `absent`, `ready`, `stopped`, `stopped-unsettled`, `lost` or `unverifiable`."""
    from . import emulator_supervisor
    return emulator_supervisor.inspect(context)
