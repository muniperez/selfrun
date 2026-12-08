# SPDX-License-Identifier: MPL-2.0
"""`vps-sim doctor`: host preflight for the macOS Lima/VZ simulator."""

import json
import os
import re
from dataclasses import asdict, dataclass, field
from typing import Dict, List, Optional, Tuple

from . import sockets
from .checkout import ARTIFACTS_RELATIVE, Checkout, CheckoutError, is_ignored, resolve_checkout
from .system import Host

OK, WARN, FAIL = "ok", "warn", "fail"
GIB = 1024 ** 3
VERIFIED_LIMA = (2, 3, 0)
MIN_MACOS_FOR_VZ = (13, 0)
OPENSSL_HINT_DIRS = ("/opt/homebrew/opt/openssl@3/bin", "/usr/local/opt/openssl@3/bin")
PYTHON_HINT_DIRS = ("/opt/homebrew/bin", "/usr/local/bin")
PYTHON_PROBE = ("import hashlib,sys;print('%d.%d.%d'%sys.version_info[:3]);"
                "print(int(sys.version_info>=(3,10) and hasattr(hashlib,'file_digest')))")


@dataclass
class Check:
    name: str
    status: str
    detail: str
    hint: str = ""


@dataclass
class Thresholds:
    min_disk_gib: float = 20.0
    # The API refuses registry writes unless free >= max(10 GiB, 15%).
    registry_min_free_gib: float = 10.0
    registry_min_free_ratio: float = 0.15
    min_total_ram_gib: float = 16.0
    min_available_ram_gib: float = 6.0


@dataclass
class Report:
    checks: List[Check] = field(default_factory=list)
    # Facts the harness reuses for spawned processes; paths only, no secrets.
    facts: Dict[str, str] = field(default_factory=dict)

    @property
    def failed(self) -> bool:
        return any(c.status == FAIL for c in self.checks)

    def add(self, name: str, status: str, detail: str, hint: str = "") -> Check:
        check = Check(name, status, detail, hint)
        self.checks.append(check)
        return check

    def render(self) -> str:
        lines = []
        for c in self.checks:
            lines.append("[{:<4}] {}: {}".format(c.status, c.name, c.detail))
            if c.hint:
                lines.extend("       hint: " + h for h in c.hint.splitlines())
        lines.append("doctor: {}".format("FAILED" if self.failed else "passed"))
        return "\n".join(lines)

    def to_json(self) -> str:
        return json.dumps({"passed": not self.failed, "checks": [asdict(c) for c in self.checks],
                           "facts": self.facts}, indent=2)


def _version_tuple(text: str) -> Optional[Tuple[int, ...]]:
    match = re.search(r"(\d+)\.(\d+)(?:\.(\d+))?", text)
    if not match:
        return None
    return tuple(int(g or 0) for g in match.groups())


def _path_dirs(host: Host) -> List[str]:
    return [d for d in host.environ().get("PATH", "").split(os.pathsep) if d]


def _unique(items):
    seen, out = set(), []
    for item in items:
        if item and item not in seen:
            seen.add(item)
            out.append(item)
    return out


def check_python(host: Host, report: Report) -> None:
    env = host.environ()
    candidates = [env.get("VPS_SIM_PYTHON", "")]
    candidates += [host.which(n) or "" for n in ["python3"] + ["python3.{}".format(m) for m in range(14, 9, -1)]]
    candidates += ["{}/python3.{}".format(d, m) for d in PYTHON_HINT_DIRS for m in range(14, 9, -1)]
    default = host.which("python3")
    default_note = ""
    for candidate in _unique(candidates):
        if not host.is_executable(candidate):
            continue
        probe = host.run([candidate, "-c", PYTHON_PROBE], timeout=15)
        lines = probe.stdout.split()
        if not probe.ok or len(lines) != 2:
            continue
        version, compatible = lines
        if candidate == default and compatible != "1":
            default_note = "; default python3 is {} without hashlib.file_digest".format(version)
        if compatible == "1":
            report.facts["python"] = candidate
            report.add("python", OK, "{} ({}){}".format(candidate, version, default_note))
            return
    report.add("python", FAIL, "no Python >= 3.10 with hashlib.file_digest found" + default_note,
               "install one (for example `brew install python@3.13`) or set VPS_SIM_PYTHON")


def check_openssl(host: Host, report: Report) -> None:
    def probe(binary: str) -> Tuple[str, Optional[Tuple[int, ...]]]:
        result = host.run([binary, "version"], timeout=15)
        text = result.stdout.strip().splitlines()[0] if result.ok and result.stdout.strip() else ""
        is_openssl = text.startswith("OpenSSL ")
        return text, _version_tuple(text) if is_openssl else None

    first = host.which("openssl")
    first_text = "none"
    if first:
        first_text, version = probe(first)
        if version and version >= (3,):
            report.facts["openssl_dir"] = os.path.dirname(first)
            report.add("openssl", OK, "{} first on PATH ({})".format(first, first_text))
            return
    dirs = _unique([d for d in OPENSSL_HINT_DIRS] + _path_dirs(host))
    for directory in dirs:
        binary = os.path.join(directory, "openssl")
        if not host.is_executable(binary):
            continue
        text, version = probe(binary)
        if version and version >= (3,):
            report.facts["openssl_dir"] = directory
            report.add("openssl", WARN,
                       "first on PATH is {} ({}); harness will prepend {} ({}) to PATH for spawned processes"
                       .format(first or "none", first_text, directory, text),
                       "for manual installer tests: PATH={}:$PATH".format(directory))
            return
    report.add("openssl", FAIL, "no OpenSSL 3+ found; first on PATH is {} ({})".format(first or "none", first_text),
               "`brew install openssl@3`, then PATH={}:$PATH".format(OPENSSL_HINT_DIRS[0]))


def check_virtualization(host: Host, report: Report) -> None:
    system, machine = host.system(), host.machine()
    if system != "Darwin" or machine != "arm64":
        report.add("virtualization", FAIL, "{} {} is unsupported; this slice targets macOS arm64 with Lima vz"
                   .format(system, machine), "Windows/WSL2 and Linux/KVM CI are separate follow-ups")
        return
    mac = host.mac_version()
    version = _version_tuple(mac) or (0,)
    hv = host.run(["sysctl", "-n", "kern.hv_support"], timeout=10)
    hv_ok = hv.ok and hv.stdout.strip() == "1"
    if version < MIN_MACOS_FOR_VZ or not hv_ok:
        report.add("virtualization", FAIL, "macOS {} arm64, kern.hv_support={}".format(
            mac, hv.stdout.strip() or "unavailable"), "Lima vz requires macOS 13+ with Hypervisor support")
        return
    report.add("virtualization", OK, "macOS {} arm64, kern.hv_support=1 (vz available)".format(mac))


def check_lima(host: Host, report: Report) -> None:
    limactl = host.environ().get("VPS_SIM_LIMACTL") or host.which("limactl")
    if not limactl:
        report.add("lima", FAIL, "limactl not found", "`brew install lima` (stock 2.3.0 verified)")
        return
    result = host.run([limactl, "--version"], timeout=15)
    version = _version_tuple(result.stdout) if result.ok else None
    if version is None:
        report.add("lima", FAIL, "{} --version failed".format(limactl))
        return
    report.facts["limactl"] = limactl
    text = ".".join(map(str, version))
    if version[:2] < (2, 0):
        report.add("lima", FAIL, "{} {} is older than 2.0".format(limactl, text), "upgrade to Lima 2.3.0")
    elif version != VERIFIED_LIMA:
        report.add("lima", WARN, "{} {} (only 2.3.0 has been verified)".format(limactl, text))
    else:
        report.add("lima", OK, "{} {}".format(limactl, text))


def check_docker(host: Host, report: Report) -> None:
    docker = host.which("docker")
    if not docker:
        report.add("docker", FAIL, "docker not found")
        return
    result = host.run([docker, "version", "--format", "{{.Server.Os}}/{{.Server.Arch}} {{.Server.Version}}"],
                      timeout=20)
    if not result.ok or not result.stdout.strip():
        report.add("docker", FAIL, "docker daemon unreachable", "start Docker Desktop or the configured daemon")
        return
    platform_text = result.stdout.strip()
    if platform_text.startswith("linux/arm64"):
        report.add("docker", OK, "reachable, server {}".format(platform_text))
    else:
        report.add("docker", WARN, "reachable, server {} (expected linux/arm64)".format(platform_text))


def _available_ram(host: Host) -> Optional[int]:
    result = host.run(["vm_stat"], timeout=10)
    if not result.ok:
        return None
    page = re.search(r"page size of (\d+) bytes", result.stdout)
    if not page:
        return None
    pages = 0
    for key in ("Pages free", "Pages inactive", "Pages speculative"):
        match = re.search(re.escape(key) + r":\s+(\d+)", result.stdout)
        pages += int(match.group(1)) if match else 0
    return pages * int(page.group(1))


def _mount_point(host: Host, path: str) -> str:
    result = host.run(["df", "-P", path], timeout=10)
    lines = result.stdout.strip().splitlines() if result.ok else []
    return lines[-1].split()[-1] if len(lines) >= 2 else "?"


def check_disk(host: Host, report: Report, path: str, limits: Thresholds) -> None:
    # Measured at the checkout, i.e. the writable data volume (on macOS
    # /System/Volumes/Data), not the sealed read-only system snapshot.
    total, free = host.disk_usage(path)
    registry_floor = max(limits.registry_min_free_gib * GIB, limits.registry_min_free_ratio * total)
    detail = "{:.1f} GiB free of {:.1f} GiB ({:.0f}% used) on {} for {}".format(
        free / GIB, total / GIB, 100.0 * (total - free) / total if total else 0, _mount_point(host, path), path)
    if free < limits.min_disk_gib * GIB:
        report.add("disk", FAIL, detail + "; VMs need {:g} GiB".format(limits.min_disk_gib))
    elif free < (limits.min_disk_gib + limits.registry_min_free_gib) * GIB or free < registry_floor:
        report.add("disk", WARN, detail + "; below VM + registry needs ({:g} GiB VMs; registry requires "
                   "free >= max({:g} GiB, {:.0f}%) = {:.1f} GiB)".format(
                       limits.min_disk_gib, limits.registry_min_free_gib, limits.registry_min_free_ratio * 100,
                       registry_floor / GIB),
                   "a registry stored on this volume is refused (429 image_quota_exceeded);\n"
                   "use `vps-sim up --registry-disk-gib 20` for a run-scoped sparse disk image")
    else:
        report.add("disk", OK, detail)


def check_ram(host: Host, report: Report, limits: Thresholds) -> None:
    total = host.run(["sysctl", "-n", "hw.memsize"], timeout=10)
    try:
        total_bytes = int(total.stdout.strip())
    except ValueError:
        report.add("ram", FAIL, "could not read hw.memsize")
        return
    available = _available_ram(host)
    detail = "{:.1f} GiB total".format(total_bytes / GIB)
    if available is not None:
        detail += ", ~{:.1f} GiB free+inactive".format(available / GIB)
    if total_bytes < limits.min_total_ram_gib * GIB:
        report.add("ram", FAIL, detail + " (need {:g} GiB total)".format(limits.min_total_ram_gib))
    elif available is None or available < limits.min_available_ram_gib * GIB:
        report.add("ram", WARN, detail + " (want {:g} GiB available)".format(limits.min_available_ram_gib),
                   "close other VMs/containers before `up`")
    else:
        report.add("ram", OK, detail)


def check_checkout(host: Host, report: Report, path: str) -> Optional[Checkout]:
    try:
        checkout = resolve_checkout(host, path)
    except CheckoutError as error:
        report.add("checkout", FAIL, str(error), "pass --checkout or set VPS_SIM_CHECKOUT")
        return None
    if not is_ignored(host, checkout, ARTIFACTS_RELATIVE + "/vps-sim"):
        report.add("checkout", FAIL, "{}/{} is not git-ignored".format(checkout.root, ARTIFACTS_RELATIVE))
        return None
    report.facts["checkout"] = checkout.root
    report.add("checkout", OK, "{} ({}/ ignored)".format(checkout.root, ARTIFACTS_RELATIVE))
    return checkout


def check_socket_paths(report: Report, checkout: Optional[Checkout]) -> None:
    if checkout is None:
        report.add("socket paths", FAIL, "skipped: no usable checkout")
        return
    home, paths = sockets.planned_socket_paths(checkout.artifacts)
    longest = max(paths, key=lambda p: p.length)
    bad = [p for p in paths if not p.ok]
    budget = sockets.max_artifacts_root_bytes()
    root_len = sockets.byte_length(checkout.artifacts)
    summary = "LIMA_HOME {} bytes; longest {} = {} bytes (limit < {})".format(
        sockets.byte_length(home), longest.label, longest.length, sockets.SUN_PATH_LIMIT)
    details = "\n".join("{:>3}  {}  {}".format(p.length, p.label, p.path) for p in paths)
    if bad:
        report.add("socket paths", FAIL, summary,
                   "{} socket path(s) too long; .local/artifacts is {} bytes, max {}.\n"
                   "Use a checkout whose .local/artifacts path is <= {} bytes (--checkout).\n{}"
                   .format(len(bad), root_len, budget, budget, details))
    else:
        report.facts["socket_budget"] = "{}/{}".format(root_len, budget)
        report.add("socket paths", OK, summary + "; artifacts root {} of max {} bytes".format(root_len, budget))


def run_doctor(host: Host, checkout_path: str, limits: Optional[Thresholds] = None) -> Report:
    report = Report()
    check_virtualization(host, report)
    check_lima(host, report)
    check_python(host, report)
    check_openssl(host, report)
    check_docker(host, report)
    checkout = check_checkout(host, report, checkout_path)
    check_socket_paths(report, checkout)
    limits = limits or Thresholds()
    check_disk(host, report, checkout.root if checkout else os.getcwd(), limits)
    check_ram(host, report, limits)
    return report
