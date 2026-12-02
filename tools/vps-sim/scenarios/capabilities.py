# SPDX-License-Identifier: MPL-2.0
"""Capability probes for components delivered by parallel issues.

Each probe inspects the source revision under test (not the host) and
returns whether the documented interface exists. A missing capability makes
the dependent step fail with `blocked: depends on #NNN`; the scenario never
emulates or bypasses the missing component.

Assumed interfaces (update here when the owning issue lands):

| Key | Issue | Probe | Interface the scenario will use |
| --- | --- | --- | --- |
| `seed-private-ip` | #484 | `modules/cli` (non-test `.cs`) contains `--vps-simulator-ipv4` | Continuation `selfrun seed plan/apply --vps-simulator-ipv4 TARGET_IPV4` (must equal the emulator-reported address; integrated in 94a8d3d). |
| `seed-test-acme` | #471 | `modules/cli` (non-test `.cs`) contains `--test-acme-directory` | `selfrun seed plan/apply` accept `--test-acme-directory URL` and `--test-acme-directory-ca PATH` (integrated in 94a8d3d; the CA file must be protected). |
| `control-plane-routing` | #485 | `scripts/self-hosting/local_source.py` accepts `--test-hetzner-api` | `local_source.py install --test-hetzner-api http://PRIVATE-IPV4:PORT/v1/` routes the packaged API/worker to the emulator (integrated in 595347c). |
| `seed-test-hetzner` | #485 | `modules/cli` (non-test `.cs`) contains `--test-hetzner-api` | Simulator-enabled `selfrun seed plan/apply` accept `--test-hetzner-api URL` and pass it to the on-host install, bound like the other test options. The scenario supplies the runner relay URL. |
| `lima-dns` | #471 | `tools/vps-sim/dns-acme/seam.py` defines `start_for_run` | Integrated in c496a81: `start_for_run(context)` needs `context.driver` and `context.runner` (`ipv4`, `root()`); handle has `address`, `zone`, `directory_url`, `directory_ca`/`issuer_root` (`{path, sha256}`), `set_records()`, `verify_root()`, `close()`. |
| `local-maintenance` | #540 | `scripts/self-hosting/local_source.py` defines `_maintenance_overlays` | `local_source.py maintenance <operation>` restates the installed test ACME/Hetzner overlays (integrated in 7d3643b/3e22ea7). |
| `local-overlay-upgrade` | #540 | `packaging/server/bundle/server_maintenance.py` allows `only local-source maintenance with the identical` restated test overlays | Local-source `maintenance upgrade` of a simulator installation whose candidate restates identical test overlays (signed upgrades still refuse). |
| `maintenance-simulator-pin` | #540 | `scripts/self-hosting/local_source.py` defines `_maintenance_simulator` | Local-source maintenance restates `--vps-simulator-ipv4` for an installed simulator target, so upgrade readiness resolves its private address. |
| `app-acme` | #471 | `modules/worker` mentions `acme_ca` | Worker-generated application Caddy trusts the test ACME directory. |
"""

import os
import re
from dataclasses import dataclass
from typing import Callable, Dict, Iterable, List, Tuple

from .framework import Blocked


@dataclass(frozen=True)
class Capability:
    key: str
    issue: str
    what: str
    probe: Callable[[str], bool]


def _grep(root: str, relative_dir: str, pattern: str, suffixes: Tuple[str, ...]) -> bool:
    regex = re.compile(pattern)
    base = os.path.join(root, relative_dir)
    for directory, _, files in os.walk(base):
        if "/tests" in directory[len(base):] or "/bin" in directory or "/obj" in directory:
            continue
        for name in files:
            if name.endswith(suffixes):
                try:
                    with open(os.path.join(directory, name), encoding="utf-8", errors="replace") as handle:
                        if regex.search(handle.read()):
                            return True
                except OSError:
                    continue
    return False


def _file_contains(root: str, relative: str, pattern: str) -> bool:
    try:
        with open(os.path.join(root, relative), encoding="utf-8", errors="replace") as handle:
            return re.search(pattern, handle.read()) is not None
    except OSError:
        return False


CAPABILITIES: Dict[str, Capability] = {c.key: c for c in (
    Capability("seed-private-ip", "#484", "seed wiring of the simulator private-IPv4 policy",
               lambda root: _grep(root, "modules/cli", r"--vps-simulator-ipv4", (".cs",))),
    Capability("seed-test-acme", "#471", "seed wiring of the test ACME directory",
               lambda root: _grep(root, "modules/cli", r"--test-acme-directory", (".cs",))),
    Capability("control-plane-routing", "#485", "packaged API/worker routing to the emulator",
               lambda root: _file_contains(root, "scripts/self-hosting/local_source.py", r"--test-hetzner-api")),
    Capability("seed-test-hetzner", "#485", "seed wiring of --test-hetzner-api",
               lambda root: _grep(root, "modules/cli", r"--test-hetzner-api", (".cs",))),
    Capability("lima-dns", "#471", "DNS/Pebble seam on the Lima network",
               lambda root: _file_contains(root, "tools/vps-sim/dns-acme/seam.py", r"def start_for_run\b")),
    Capability("local-maintenance", "#540", "local-source maintenance restating the simulator overlays",
               lambda root: _file_contains(root, "scripts/self-hosting/local_source.py", r"def _maintenance_overlays\b")),
    Capability("local-overlay-upgrade", "#540", "local-source upgrade of an identical test-overlay installation",
               lambda root: _file_contains(root, "packaging/server/bundle/server_maintenance.py",
                                           r"only local-source maintenance with the identical")),
    Capability("maintenance-simulator-pin", "#540", "local-source maintenance restates the simulator IPv4 pin",
               lambda root: _file_contains(root, "scripts/self-hosting/local_source.py",
                                           r"def _maintenance_simulator\(")),
    Capability("app-acme", "#471", "test ACME for worker-generated application proxies",
               lambda root: _grep(root, "modules/worker", r"acme_ca", (".cs", ".sh", ".py"))),
)}


def missing(root: str, keys: Iterable[str]) -> List[Capability]:
    return [CAPABILITIES[k] for k in keys if not CAPABILITIES[k].probe(root)]


def require(root: str, keys: Iterable[str]) -> None:
    gaps = missing(root, keys)
    if gaps:
        raise Blocked([c.issue for c in gaps], "; ".join(c.what for c in gaps))


def report(root: str) -> Dict[str, bool]:
    return {key: cap.probe(root) for key, cap in CAPABILITIES.items()}
