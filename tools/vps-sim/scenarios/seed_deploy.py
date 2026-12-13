# SPDX-License-Identifier: MPL-2.0
"""`seed-deploy`: seed a control plane from exact local source, then deploy an app.

Guests match the host architecture (`host_platform`): ARM64 (`cax11`) under macOS vz,
x86-64 (`cx23`) under Linux qemu+KVM.

Steps (requirements in brackets):

1. `source` - exact source revision; the tree must be clean.
2. `build-cli` [source] - Linux single-file CLI for the guest architecture with
   `-p:EnableVpsSimulator=true` (or a supplied `--runner-cli`), checked to be a matching ELF.
3. `package-source` [source] - reviewed `local_source.py package` archive and SHA256.
4. `lima-driver` - the run's #487 Lima driver (creates the run network).
5. `emulator` [lima-driver] - #482 Hetzner emulator on host loopback, backed by the driver.
6. `runner` [lima-driver] - runner VM `r` on the run network.
7. `dns-acme` [runner] - #471 DNS/Pebble seam on the Lima network.
8. `upload` [runner, build-cli, package-source] - CLI and archive, SHA256-verified on the guest.
9. `emulator-forward` [runner, emulator] - SSH reverse forward to the runner's loopback.
10. `seed-plan` [upload, emulator-forward] - `selfrun seed plan --new-seed` against the emulator.
11. `seed-create` [seed-plan] - `selfrun seed apply --approve` creates the provider VM.
12. `host-key-handoff` [seed-create] - the driver's authenticated host-key pin stands in for
    the provider console; the target is pinned in the config.
13. `emulator-private` [emulator-forward] - runner relay exposing the emulator on `r`'s private IPv4.
14. `dns-records` [host-key-handoff, dns-acme] - console/API A records in the test zone.
15. `test-ca-trust` [dns-records] - Pebble issuing root in system trust on `r` and the target,
    and through vendor-data on provider VMs created afterwards, standing in for public ACME roots.
16. `seed-install` [test-ca-trust, emulator-private] - continuation plan/apply; passes when the
    installer reports `awaiting_operator` (owner setup) or `ready`.
17. `control-plane-health` [seed-install] - API `/api/instance` revision and dashboard over test-CA HTTPS.
18. `owner-bootstrap` [control-plane-health] - first operator setup, sign-in and CLI API token.
19. `worker-test-ca-trust` [seed-install] - disposable-container fixture: the same issuing root
    appended to the single `selfrun` worker container's trust bundle (existing trust kept), then
    that container restarted. Container recreation drops it and needs a fresh scenario run.
20. `deploy-app` [owner-bootstrap, worker-test-ca-trust] - app deploy on the guest architecture. Needs #485 routing and #471 app ACME.

Seeding uses two VMs (runner and seed target); `deploy-app` adds a third, the app server. All evidence is sanitized.
"""

import hashlib
import json
import os
import re
import secrets
import shlex
import shutil
import socket
import time
import urllib.parse
import urllib.request
from typing import Any, Dict, List, Optional

import host_platform
from harness import components

from . import capabilities
from .framework import Blocked, Closers, Scenario, Step, StepFailed
from .runner_vm import WORKDIR, RunnerVm, host_key_fingerprint

NAME = "seed-deploy"
LOCAL_VERSION = "0.0.1-local.1"
DOMAIN = "cloud.vps-sim.example.com"
APP_DOMAIN = "apps.vps-sim.example.com"
REGION = "fsn1"
SIM_TOKEN = "vps-sim-test-only"


class SeedDeployState:
    """Everything a step needs. Collaborators are injectable for unit tests."""

    def __init__(self, *, host, context: components.RunContext, source_root: str, runner_cli: Optional[str] = None,
                 dotnet: str = "dotnet", comp=components, runner_factory=None,
                 caps=capabilities, port_picker=None):
        self.host = host
        # The simulator catalog entry, CLI runtime and seed architecture for this host's guests.
        self.guest = host_platform.select(host.system(), host.machine())
        self.context = context
        self.source_root = source_root
        self.runner_cli = runner_cli
        self.dotnet = dotnet
        self.components = comp
        self.runner_factory = runner_factory or (
            lambda run: RunnerVm.create(run, key_dir=os.path.join(context.run_dir, "runner-keys")))
        self.capabilities = caps
        self.port_picker = port_picker or _free_port
        self.closers = Closers()
        self.facts: Dict[str, Any] = {}
        self.driver = None
        self.emulator = None
        self.runner: Optional[RunnerVm] = None
        self.dns = None
        self.cli_bytes: Optional[bytes] = None
        self.archive_path: Optional[str] = None
        self.remote_port: Optional[int] = None
        self.test_hetzner_api: Optional[str] = None
        self.app: Optional[Dict[str, Any]] = None
        self.seed_id = secrets.token_hex(16)
        self.target: Optional[Dict[str, str]] = None
        self.target_host_key: Optional[str] = None

    def driver_timings(self) -> Optional[List[Dict[str, Any]]]:
        """Per-VM Lima phase timings for step evidence; only the in-process driver records them."""
        timings = getattr(getattr(self.driver, "run", None), "timings", None)
        return timings if isinstance(timings, list) else None

    @property
    def log(self):
        return self.context.log


def _free_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def _sha256_file(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _private_dir(path: str) -> str:
    os.makedirs(path, mode=0o700, exist_ok=True)
    os.chmod(path, 0o700)
    return path


def _host_env(state: SeedDeployState, **extra) -> Dict[str, str]:
    env = dict(state.context.env)
    tools = os.path.join(state.context.checkout, ".local", "artifacts", "vps-sim")
    env.update({"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1",
                "DOTNET_CLI_HOME": _private_dir(os.path.join(tools, "dotnet-home")),
                "TMPDIR": _private_dir(os.path.join(state.context.run_dir, "tmp"))})
    env.update(extra)
    return env


# -- host-side steps -----------------------------------------------------------

def clean_revision(state: SeedDeployState, source_root: str) -> str:
    head = state.host.run(["git", "-C", source_root, "rev-parse", "HEAD"], timeout=15)
    status = state.host.run(["git", "-C", source_root, "status", "--porcelain", "--untracked-files=normal"],
                            timeout=60)
    if not head.ok or not re.fullmatch(r"[0-9a-f]{40}", head.stdout.strip()):
        raise StepFailed("cannot resolve the source revision")
    if not status.ok or status.stdout.strip():
        raise StepFailed("source checkout has uncommitted changes; local-source packaging needs a clean commit")
    return head.stdout.strip()


def step_source(state: SeedDeployState) -> Dict[str, Any]:
    state.facts["source_revision"] = clean_revision(state, state.source_root)
    state.facts["capabilities"] = state.capabilities.report(state.source_root)
    return {"revision": state.facts["source_revision"], "clean": True,
            "capabilities": state.facts["capabilities"]}


def _check_elf(data: bytes, guest: host_platform.GuestPlatform) -> None:
    if not host_platform.check_elf(data, guest):
        raise StepFailed("runner CLI is not a 64-bit Linux {} ELF executable".format(guest.lima_arch))


def step_build_cli(state: SeedDeployState) -> Dict[str, Any]:
    if state.runner_cli:
        path, built = os.path.abspath(state.runner_cli), False
    else:
        out = os.path.join(state.context.run_dir, "cli")
        result = state.host.run([state.dotnet, "publish", os.path.join(state.source_root, "modules/cli/Selfrun.Cli.csproj"),
                                 "--configuration", "Release", "--runtime", state.guest.dotnet_rid, "--output", out,
                                 "--artifacts-path", os.path.join(state.context.run_dir, "cli-build"),
                                 "-p:PublishProfile=Seed", "-p:EnableVpsSimulator=true",
                                 "-p:SourceRevisionId=" + state.facts["source_revision"]],
                                env=_host_env(state), timeout=1800, cwd=state.source_root)
        if not result.ok:
            tail = "\n".join((result.stdout + result.stderr).strip().splitlines()[-6:])
            raise StepFailed("dotnet publish failed (exit {}): {}".format(result.returncode, tail))
        path, built = os.path.join(out, "selfrun"), True
    with open(path, "rb") as handle:
        data = handle.read()
    _check_elf(data, state.guest)
    state.cli_bytes = data
    sha = hashlib.sha256(data).hexdigest()
    state.facts["cli_sha256"] = sha
    dotnet = state.host.run([state.dotnet, "--version"], timeout=30)
    return {"built": built, "sha256": sha, "bytes": len(data), "elf": state.guest.lima_arch,
            "simulator_build": built or "supplied", "dotnet_sdk": dotnet.stdout.strip() if dotnet.ok else None}


def step_package_source(state: SeedDeployState) -> Dict[str, Any]:
    output, sha, report = package_source(state, state.source_root, state.facts["source_revision"], LOCAL_VERSION,
                                         "source")
    state.archive_path = output
    state.facts["archive_sha256"] = sha
    return report


def package_source(state: SeedDeployState, source_root: str, source_revision: str, version: str, name: str):
    """Package the clean `source_root` at `version` into the run dir's `<name>/`; returns (path, sha256, report)."""
    python = state.context.python
    if not python:
        raise StepFailed("no Python >= 3.10 with hashlib.file_digest; run `vps-sim doctor`")
    # The packager only writes under the packaged tree's own ignored .local/artifacts/.
    staging = _private_dir(os.path.join(source_root, ".local", "artifacts", "vps-sim-source",
                                        state.context.run_id))
    staged = os.path.join(staging, "source.tar.gz")
    if os.path.exists(staged):
        os.remove(staged)
    out_dir = _private_dir(os.path.join(state.context.run_dir, name))
    output = os.path.join(out_dir, "source.tar.gz")
    result = state.host.run([python, "-B", os.path.join(source_root, "scripts/self-hosting/local_source.py"),
                             "package", "--root", source_root, "--version", version, "--output", staged],
                            env=_host_env(state), timeout=900, cwd=source_root)
    if not result.ok:
        raise StepFailed("local_source.py package failed (exit {}): {}".format(
            result.returncode, (result.stderr or result.stdout).strip()[-600:]))
    try:
        descriptor = json.loads(result.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        raise StepFailed("local_source.py package printed no descriptor")
    shutil.move(staged, output)
    os.rmdir(staging)
    sha = _sha256_file(output)
    if descriptor.get("sha256") != sha:
        raise StepFailed("packaged archive hash differs from the packager descriptor")
    revision = descriptor.get("revision") or descriptor.get("sourceRevision")
    if revision is not None and revision != source_revision:
        raise StepFailed("packaged revision differs from the selected source revision")
    interpreter = state.host.run([python, "--version"], timeout=15)
    return output, sha, {"sha256": sha, "revision": revision, "version": version, "bytes": os.path.getsize(output),
                         "python": (interpreter.stdout or interpreter.stderr).strip()}


# -- simulator components -----------------------------------------------------

def step_lima_driver(state: SeedDeployState) -> Dict[str, Any]:
    state.driver = state.components.create_driver(state.context)
    limactl = state.host.run([state.context.env.get("VPS_SIM_LIMACTL") or "limactl", "--version"],
                             env=state.context.env, timeout=30)
    return {"network": state.context.network, "limactl": limactl.stdout.strip() if limactl.ok else None}


def step_emulator(state: SeedDeployState) -> Dict[str, Any]:
    state.emulator = state.components.start_emulator(state.driver)
    state.closers.add("emulator", state.emulator.close)
    return {"url": state.emulator.url}


def step_runner(state: SeedDeployState) -> Dict[str, Any]:
    state.runner = state.runner_factory(state.driver.run)
    state.context.runner = state.runner
    facts = state.runner.facts()
    if facts.get("machine") != state.guest.lima_arch:
        raise StepFailed("runner is not " + state.guest.lima_arch)
    return {"instance": state.runner.instance, "role": "r", "ipv4": state.runner.ipv4, **facts}


def step_dns_acme(state: SeedDeployState) -> Dict[str, Any]:
    try:
        state.dns = state.components.start_dns_acme(state.context)
    except components.ComponentUnavailable as error:
        raise Blocked(error.issues, error.what)
    state.closers.add("dns-acme", state.dns.close, guest=True)
    # `r` predates the seam's resolver hook (only later VMs get it); route its test zone the same way.
    dropin = "[Resolve]\nDNS={}\nDomains=~{}\n".format(state.dns.address, state.dns.zone)
    state.runner.root("install -d -m 755 /etc/systemd/resolved.conf.d && "
                      "cat > /etc/systemd/resolved.conf.d/50-selfrun-vps-sim.conf && systemctl restart systemd-resolved",
                      input_bytes=dropin.encode("ascii"))
    return {"directory_url": state.dns.directory_url, "dns": state.dns.address,
            "directory_ca_sha256": state.dns.directory_ca["sha256"], "issuer_root_sha256": state.dns.issuer_root["sha256"]}


def step_upload(state: SeedDeployState) -> Dict[str, Any]:
    runner = state.runner
    cli_sha = runner.upload(state.cli_bytes, WORKDIR + "/bin/selfrun", mode="0700")
    with open(state.archive_path, "rb") as handle:
        archive_sha = runner.upload(handle.read(), WORKDIR + "/source/source.tar.gz")
    if cli_sha != state.facts["cli_sha256"] or archive_sha != state.facts["archive_sha256"]:
        raise StepFailed("uploaded artifacts differ from the reviewed hashes")
    version = runner.check(WORKDIR + "/bin/selfrun --version", what="runner CLI --version", timeout=120)
    state.facts["cli_version"] = version.strip().splitlines()[-1] if version.strip() else ""
    if state.facts["source_revision"] not in version:
        raise StepFailed("runner CLI version does not embed the selected source revision")
    return {"cli_sha256": cli_sha, "archive_sha256": archive_sha, "cli_version": state.facts["cli_version"]}


def step_emulator_forward(state: SeedDeployState) -> Dict[str, Any]:
    local_port = int(state.emulator.url.rsplit(":", 1)[1].split("/", 1)[0])
    remote_port = state.port_picker()
    process, _ = state.runner.reverse_forward(remote_port, local_port)
    fingerprint = None
    for _ in range(20):
        fingerprint = state.host.run(["ps", "-o", "lstart=", "-o", "command=", "-p", str(process.pid)],
                                     timeout=10).stdout.strip()
        if fingerprint:
            break
        time.sleep(0.1)
    if not fingerprint:
        process.kill()
        raise StepFailed("SSH reverse forward exited immediately")
    # Recorded right after spawn: a PID does not exist earlier. `down` verifies the fingerprint.
    state.context.record({"kind": "process", "role": "emulator-forward", "pid": process.pid,
                          "fingerprint": fingerprint})
    state.closers.add("emulator-forward", lambda: (process.terminate(), process.wait(timeout=10)))
    state.remote_port = remote_port
    url = "http://127.0.0.1:{}/v1/".format(remote_port)
    probe = None
    for _ in range(30):
        probe = state.runner.sh("curl -fsS -o /dev/null -w '%{{http_code}}' -H 'Authorization: Bearer {}' {}locations"
                                .format(SIM_TOKEN, url), timeout=30)
        if probe.returncode == 0:
            break
        time.sleep(1)
    if probe is None or probe.returncode != 0 or probe.output.strip() != "200":
        raise StepFailed("runner cannot reach the emulator through its loopback forward")
    return {"runner_url": url, "http": 200}


def step_emulator_private(state: SeedDeployState) -> Dict[str, Any]:
    """Expose the emulator at the runner's private user-v2 address for the seeded API/worker (#485)."""
    port = state.port_picker()
    relay = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "relay.py")
    with open(relay, "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/relay.py", mode="0700")
    url = "http://{}:{}/v1/".format(state.runner.ipv4, port)
    # Record before start; the relay lives only inside the runner VM and stops with it.
    state.context.record({"kind": "guest-endpoint", "role": "emulator-relay", "instance": state.runner.instance,
                          "url": url})
    state.runner.check("setsid nohup python3 {w}/relay.py {ip} {p} {t} >{w}/relay.log 2>&1 </dev/null & "
                       "echo $! >{w}/relay.pid".format(w=WORKDIR, ip=state.runner.ipv4, p=port, t=state.remote_port),
                       what="start emulator relay")
    probe = None
    for _ in range(30):
        probe = state.runner.sh("curl -fsS -o /dev/null -w '%{{http_code}}' -H 'Authorization: Bearer {}' {}locations"
                                .format(SIM_TOKEN, url), timeout=30)
        if probe.returncode == 0:
            break
        time.sleep(1)
    if probe is None or probe.returncode != 0 or probe.output.strip() != "200":
        raise StepFailed("emulator is not reachable at the runner's private address")
    state.test_hetzner_api = url
    return {"test_hetzner_api": url, "http": 200}


# -- seed --------------------------------------------------------------------

def _config(state: SeedDeployState, *, initial: bool) -> Dict[str, Any]:
    config = {"schemaVersion": 1, "seedId": state.seed_id, "provider": "hetzner",
              "providerAccount": "hetzner-project:vps-sim-{}".format(state.context.run_id),
              "region": REGION, "size": state.guest.server_type, "domain": DOMAIN, "appDomain": APP_DOMAIN,
              "serverVersion": "server-v" + LOCAL_VERSION, "architecture": state.guest.container_platform}
    if initial:
        config["initialCreationIntent"] = "one-authorized-creator-no-unresolved-create"
    if state.target:
        config["target"] = dict(state.target)
    return config


def _seed(state: SeedDeployState, action: str, extra: List[str], *, timeout: float = 900) -> Dict[str, Any]:
    """Run `selfrun seed <action>` on the runner and return selected report fields."""
    runner = state.runner
    runner.upload((json.dumps(_config(state, initial="--new-seed" in extra), indent=2) + "\n").encode(),
                  WORKDIR + "/seed/config.json")
    args = ["seed", action, "--config", WORKDIR + "/seed/config.json", "--report", WORKDIR + "/reports/seed-report.json",
            "--ssh-key", WORKDIR + "/keys/seed", "--credential-file", WORKDIR + "/seed/credential",
            "--local-source", WORKDIR + "/source/source.tar.gz", "--source-sha256", state.facts["archive_sha256"]] + extra
    script = "set -o pipefail; umask 077; mkdir -p {w}/reports; chmod 700 {w}/reports; cd {w}; " \
             "SELFRUN_VPS_SIM_HETZNER_API={u} {w}/bin/selfrun {a} </dev/null".format(
                 w=WORKDIR, u=shlex.quote("http://127.0.0.1:{}/v1/".format(state.remote_port)),
                 a=" ".join(shlex.quote(a) for a in args))
    result = runner.sh(script, timeout=timeout)
    raw = runner.sh("cat {}/reports/seed-report.json".format(WORKDIR), timeout=60)
    try:
        report = json.loads(raw.output) if raw.returncode == 0 else {}
    except ValueError:
        report = {}
    approval = report.get("approval")
    target = report.get("target") or {}
    return {"exit": result.returncode, "output_tail": result.output[-1200:], "classification": report.get("classification"),
            "result": report.get("result"), "approval": approval, "reasons": report.get("reasons"),
            "next_actions": report.get("nextActions"), "observation": report.get("observation"),
            "target": {k: target.get(k) for k in ("id", "operation", "address", "image", "region", "size", "primaryIpId")
                       if k in target},
            "verified_host_fingerprint": report.get("verifiedHostFingerprint")}


def step_seed_plan(state: SeedDeployState) -> Dict[str, Any]:
    state.runner.check("set -e; umask 077; mkdir -p {w}/keys {w}/seed; chmod 700 {w} {w}/keys {w}/seed; "
                       "test -f {w}/keys/seed || ssh-keygen -q -t ed25519 -N '' -C vps-sim-seed -f {w}/keys/seed; "
                       "printf %s {t} > {w}/seed/credential; chmod 600 {w}/seed/credential".format(
                           w=WORKDIR, t=SIM_TOKEN), what="seed inputs")
    evidence = _seed(state, "plan", ["--new-seed"])
    if evidence["exit"] != 0 or not evidence.get("approval"):
        raise StepFailed("seed plan did not produce an approvable plan (exit {}, result {}): {}".format(
            evidence["exit"], evidence.get("result"), evidence.get("reasons") or evidence["output_tail"][-400:]))
    state.facts["approval"] = evidence["approval"]
    return evidence


def _emulator_servers(state: SeedDeployState, timeout: float = 15) -> List[Dict[str, Any]]:
    request = urllib.request.Request(state.emulator.url + "servers",
                                     headers={"Authorization": "Bearer " + SIM_TOKEN})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read()).get("servers") or []


def _await_running(state: SeedDeployState, server_id: Optional[str], timeout: float) -> Dict[str, Any]:
    """Wait for the emulator's (asynchronous, like Hetzner) server create to reach `running` with an IPv4."""
    deadline = time.monotonic() + timeout
    while True:
        servers = _emulator_servers(state)
        if server_id is None and len(servers) == 1:
            server_id = str(servers[0]["id"])
        server = next((s for s in servers if str(s["id"]) == str(server_id)), None)
        if server_id is not None and server is None:
            raise StepFailed("emulator has no server {}".format(server_id))
        ipv4 = (((server or {}).get("public_net") or {}).get("ipv4") or {}).get("ip")
        if server and server.get("status") == "running" and ipv4:
            return {"id": server_id, "ipv4": ipv4}
        if server and server.get("status") not in ("initializing", "starting", "running"):
            raise StepFailed("emulator server {} is {}".format(server_id, server.get("status")))
        if time.monotonic() >= deadline:
            raise StepFailed("emulator server {} did not reach running".format(server_id))
        time.sleep(5)


def step_seed_create(state: SeedDeployState) -> Dict[str, Any]:
    evidence = _seed(state, "apply", ["--new-seed", "--approve", state.facts["approval"]], timeout=1200)
    target = evidence.get("target") or {}
    # Create stops (exit 10, result pending) for the out-of-band host-key handoff; the provider
    # create answers while the server is still initializing, so the boot is awaited here.
    if evidence["exit"] not in (0, 10) or evidence.get("result") not in ("pending", "succeeded", "ready", None):
        raise StepFailed("seed apply did not create a target (exit {}, result {}): {}".format(
            evidence["exit"], evidence.get("result"), evidence.get("reasons") or evidence["output_tail"][-400:]))
    started = time.monotonic()
    server = _await_running(state, str(target["id"]) if target.get("id") else None, timeout=900)
    if target.get("address") and target["address"] != server["ipv4"]:
        raise StepFailed("seed report address differs from the emulator server")
    evidence["boot_wait_seconds"] = round(time.monotonic() - started, 1)
    state.target = {"serverId": str(server["id"]), "ipv4": server["ipv4"]}
    for source, key in (("image", "image"), ("primaryIpId", "primaryIpId")):
        if target.get(source):
            state.target[key] = target[source]
    return evidence


def _pinned_key(state: SeedDeployState, server_id: int) -> str:
    run = state.driver.run
    import lima_seed  # beside the harness; loaded by the driver
    for name, path, meta in run._states():
        if meta.get("server_id") == server_id:
            key = lima_seed.known_key(path / "known_hosts")
            if not key:
                raise StepFailed("provider VM has no authenticated host-key pin")
            return key
    raise StepFailed("provider VM {} is not owned by this run".format(server_id))


def step_host_key_handoff(state: SeedDeployState) -> Dict[str, Any]:
    server_id = int(state.target["serverId"])
    info = state.driver.inspect(server_id)
    if info is None or info.status != "running" or info.ipv4 != state.target["ipv4"]:
        raise StepFailed("emulator target does not match the running provider VM")
    state.target_host_key = _pinned_key(state, server_id)
    state.target["hostFingerprint"] = host_key_fingerprint(state.target_host_key)
    return {"server_id": server_id, "ipv4": info.ipv4, "host_fingerprint": state.target["hostFingerprint"],
            "source": "lima enrollment HMAC pin (simulated provider console)"}


def step_dns_records(state: SeedDeployState) -> Dict[str, Any]:
    """Publish the seed report's A records in the test zone and check them from `r`."""
    ip = state.target["ipv4"]
    names = [DOMAIN, "api." + DOMAIN]
    state.dns.set_records({name: ip for name in names})
    for name in names:
        answer = state.runner.check("getent ahostsv4 {} | awk 'NR==1{{print $1}}'".format(name), what="resolve " + name)
        if answer.strip() != ip:
            raise StepFailed("{} does not resolve to the target through the test DNS".format(name))
    return {"records": names, "ipv4": ip}


TRUST_PATH = "/usr/local/share/ca-certificates/selfrun-vps-sim-test-root.crt"
TRUST_SCRIPT = "set -e; umask 022; cat > {p}.new; mv {p}.new {p}; update-ca-certificates >/dev/null".format(p=TRUST_PATH)


def _target_ssh(state: SeedDeployState, command: str) -> str:
    """Runner shell text running `command` as root on the target, over the seed key and the authenticated pin."""
    known = WORKDIR + "/keys/target_known_hosts"
    state.runner.upload("{} {}\n".format(state.target["ipv4"], state.target_host_key).encode(), known)
    return ("ssh -F /dev/null -o BatchMode=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile={k} "
            "-o GlobalKnownHostsFile=/dev/null -o IdentitiesOnly=yes -o IdentityAgent=none -o ConnectTimeout=10 "
            "-i {w}/keys/seed root@{ip} {c}").format(k=known, w=WORKDIR, ip=state.target["ipv4"], c=shlex.quote(command))


def _target_root(state: SeedDeployState, command: str, *, input_bytes: Optional[bytes] = None,
                 timeout: float = 120):
    return state.runner.sh(_target_ssh(state, command), timeout=timeout, input_bytes=input_bytes)


def step_test_ca_trust(state: SeedDeployState) -> Dict[str, Any]:
    """Trust the run's Pebble issuing root on `r` and the target, as public ACME roots are on a real VPS.

    The installer's HTTPS readiness and the seed CLI's HTTPS verification use the system trust store."""
    root = state.dns.verify_root()
    with open(root["path"], "rb") as handle:
        pem = handle.read()
    if hashlib.sha256(pem).hexdigest() != root["sha256"]:
        raise StepFailed("issuing root file differs from the seam's recorded SHA256")
    state.runner.root(TRUST_SCRIPT, input_bytes=pem, timeout=120)
    result = _target_root(state, TRUST_SCRIPT, input_bytes=pem)
    if result.returncode != 0:
        raise StepFailed("could not trust the test issuing root on the target (exit {})".format(result.returncode))
    # App VMs the worker creates later run the runtime agent, which calls the test-CA control API.
    state.driver.run.set_test_ca(pem)
    return {"issuer_root_sha256": root["sha256"], "hosts": ["r", "target", "later-vms"]}


WORKER_BUNDLE = "/etc/ssl/certs/ca-certificates.crt"
WORKER_TRUST_DIR = "/etc/ssl/selfrun-vps-sim"
# Runs as root inside the worker container: args mode (install|verify), root SHA256, bundle, state dir.
# The bundle is rebuilt as the image's original bytes, a newline and the root, so existing trust is kept.
WORKER_TRUST_INNER = r"""set -eu
mode=$1 sha=$2 bundle=$3 dir=$4
orig=$dir/original-ca-certificates.crt root=$dir/test-root.pem
fail() { echo "$1" >&2; exit "$2"; }
digest() { sha256sum | cut -d' ' -f1; }
if [ ! -f "$bundle" ] || [ -L "$bundle" ] || [ ! -s "$bundle" ]; then fail "worker trust bundle missing" 20; fi
expected() { cat "$orig"; printf '\n'; cat "$root"; }
check() {
  if [ ! -f "$orig" ] || [ ! -f "$root" ]; then fail "worker trust fixture state missing" 22; fi
  [ "$(digest < "$root")" = "$sha" ] || fail "issuing root hash mismatch in worker" 21
  expected | cmp -s - "$bundle" || fail "worker trust bundle is not the original plus the pinned root" 23
}
if [ "$mode" = install ]; then
  if [ -e "$dir" ]; then
    # Existing fixture: only an exact match is accepted; nothing is rewritten.
    [ "$(digest)" = "$sha" ] || fail "issuing root hash mismatch in worker" 21
    check
    exit 0
  fi
  umask 022
  mkdir "$dir"
  cat > "$root.new"
  if [ "$(digest < "$root.new")" != "$sha" ]; then rm -f "$root.new"; rmdir "$dir"; fail "issuing root hash mismatch in worker" 21; fi
  mv "$root.new" "$root"
  cp -p "$bundle" "$orig"
  expected > "$bundle.new"
  mv "$bundle.new" "$bundle"
fi
check
"""
# Runs as root on the target with the root PEM on stdin and its SHA256 as $1.
WORKER_TRUST_SCRIPT = r"""set -eu
sha=$1
ids=$(docker ps -a --no-trunc --filter label=com.docker.compose.project=selfrun \
  --filter label=com.docker.compose.service=worker --format '{{.ID}}')
count=$(printf '%s\n' "$ids" | grep -c . || true)
if [ "$count" != 1 ]; then echo "expected exactly one selfrun worker container, found $count" >&2; exit 30; fi
id=$ids
case "$id" in *[!0-9a-f]*) echo "unexpected worker container id" >&2; exit 31;; esac
if [ "${#id}" -ne 64 ]; then echo "unexpected worker container id" >&2; exit 31; fi
if [ "$(docker inspect -f '{{.State.Status}}' "$id")" != running ]; then
  echo "worker container is not running" >&2; exit 32
fi
docker exec -i -u 0 "$id" sh -c __INNER__ sh install "$sha" __BUNDLE__ __DIR__
docker restart -t 30 "$id" >/dev/null
i=0
until [ "$(docker inspect -f '{{.State.Status}}' "$id")" = running ]; do
  i=$((i + 1)); if [ "$i" -ge 30 ]; then echo "worker container did not restart" >&2; exit 33; fi; sleep 1
done
docker exec -u 0 "$id" sh -c __INNER__ sh verify "$sha" __BUNDLE__ __DIR__ </dev/null
echo "worker=$(printf '%.12s' "$id")"
""".replace("__INNER__", shlex.quote(WORKER_TRUST_INNER)).replace(
    "__BUNDLE__", WORKER_BUNDLE).replace("__DIR__", WORKER_TRUST_DIR)


def step_worker_test_ca_trust(state: SeedDeployState) -> Dict[str, Any]:
    """Disposable-container fixture: trust the run's Pebble issuing root in the seed's worker container.

    The worker's pipeline health check uses the container's system trust, which a real VPS gets from
    public ACME roots. Only the single `selfrun` compose worker on the pinned run-owned target is
    changed, then restarted so .NET reloads trust. Recreating the container drops the fixture;
    there is no step resume, so that needs a fresh scenario run."""
    root = state.dns.verify_root()
    with open(root["path"], "rb") as handle:
        pem = handle.read()
    if hashlib.sha256(pem).hexdigest() != root["sha256"]:
        raise StepFailed("issuing root file differs from the seam's recorded SHA256")
    command = "sh -c {} sh {}".format(shlex.quote(WORKER_TRUST_SCRIPT), shlex.quote(root["sha256"]))
    result = _target_root(state, command, input_bytes=pem, timeout=240)
    lines = (result.output or "").strip().splitlines()
    if result.returncode != 0:
        raise StepFailed("could not trust the test issuing root in the worker container (exit {}): {}".format(
            result.returncode, lines[-1] if lines else ""))
    match = re.fullmatch(r"worker=([0-9a-f]{12})", lines[-1] if lines else "")
    if not match:
        raise StepFailed("worker trust step did not report the container it changed")
    return {"issuer_root_sha256": root["sha256"], "worker_container": match.group(1), "restarted": True}


SEED_INSTALLED = ("ready", "awaiting_operator")


def step_seed_install(state: SeedDeployState) -> Dict[str, Any]:
    state.capabilities.require(state.source_root, ["seed-private-ip", "seed-test-acme", "seed-test-hetzner"])
    with open(state.dns.directory_ca["path"], "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/seed/acme-directory-ca.pem")
    extra = ["--test-acme-directory", state.dns.directory_url,
             "--test-acme-directory-ca", WORKDIR + "/seed/acme-directory-ca.pem",
             "--test-hetzner-api", state.test_hetzner_api, "--vps-simulator-ipv4", state.target["ipv4"]]
    plan = _seed(state, "plan", extra)
    if plan["exit"] != 0 or not plan.get("approval"):
        raise StepFailed("continuation plan failed (exit {}): {}".format(plan["exit"], plan.get("reasons")))
    applied = _seed(state, "apply", extra + ["--approve", plan["approval"]], timeout=5400)
    # A fresh install stops (exit 10) at owner setup; a claimed one is ready (exit 0).
    progress = (applied.get("observation") or {}).get("progress")
    if applied["exit"] not in (0, 10) or progress not in SEED_INSTALLED:
        raise StepFailed("seed apply install failed (exit {}, result {}, progress {}): {} | {}".format(
            applied["exit"], applied.get("result"), progress, applied.get("reasons"),
            applied["output_tail"].strip().splitlines()[-3:] if applied.get("output_tail") else ""))
    return {"plan": plan, "apply": applied, "phases": _install_phases(state)}


# Read-only: guest file times bracket the installer's package install, image builds and the rest.
INSTALL_PHASES_PROBE = r"""
import glob, json, os, re, subprocess, time
from datetime import datetime, timezone
def birth(path):
    value = subprocess.run(["stat", "-c", "%W", path], capture_output=True, text=True).stdout.strip()
    return float(value) if value.isdigit() and value != "0" else None
out, marks, now = {}, {}, time.time()
for block in open("/var/log/apt/history.log").read().split("\n\n"):
    found = dict(re.findall(r"^(Start-Date|End-Date|Commandline): (.*)$", block, re.M))
    if "docker.io" in found.get("Commandline", "") and "End-Date" in found:
        start, end = (datetime.strptime(found[k], "%Y-%m-%d  %H:%M:%S").astimezone(timezone.utc).timestamp()
                      for k in ("Start-Date", "End-Date"))
        out["packages"], marks["packages"] = (start, end), end
seeds = glob.glob("/var/lib/selfrun-seed/*/**/.local/artifacts/local-seed", recursive=True)
if len(seeds) == 1:
    base = seeds[0]
    previous = birth(base + "/build.log") if os.path.exists(base + "/build.log") else None
    if previous is not None and "packages" in marks:
        out["before_build"] = (marks["packages"], previous)
    for name in ("api", "dashboard", "worker"):
        path = "{}/{}.iid".format(base, name)
        if previous is not None and os.path.exists(path):
            out["build_" + name] = (previous, os.stat(path).st_mtime)
            previous = os.stat(path).st_mtime
    if os.path.exists(base + "/images.json"):
        out["after_build"] = (os.stat(base + "/images.json").st_mtime, now)
print(json.dumps({k: round(v[1] - v[0], 1) for k, v in out.items()}))
"""


def _install_phases(state: SeedDeployState) -> Dict[str, Any]:
    """Best-effort seed-install phase durations from the target (#549); never fails the step."""
    try:
        result = _target_root(state, "python3 -B -c " + shlex.quote(INSTALL_PHASES_PROBE), timeout=60)
        phases = json.loads(result.output.strip().splitlines()[-1]) if result.returncode == 0 else None
        if isinstance(phases, dict) and all(isinstance(v, (int, float)) for v in phases.values()):
            return phases
        return {"unavailable": "probe exit {}".format(result.returncode)}
    except Exception as error:  # noqa: BLE001 - evidence only
        return {"unavailable": type(error).__name__}


def _https(state: SeedDeployState, host: str, path: str) -> Dict[str, Any]:
    result = state.runner.sh("curl -sS --max-time 20 --cacert {w}/seed/issuing-root.pem --resolve {h}:443:{ip} "
                             "-w '\\n%{{http_code}}' https://{h}{p}".format(
                                 w=WORKDIR, h=host, ip=state.target["ipv4"], p=path), timeout=60)
    body, _, code = result.output.rpartition("\n")
    return {"exit": result.returncode, "http": code.strip(), "body": body}


def step_control_plane_health(state: SeedDeployState, revision: Optional[str] = None) -> Dict[str, Any]:
    """API and dashboard over test-CA HTTPS; the API must report `revision` (default: the seeded source)."""
    root = state.dns.verify_root()
    with open(root["path"], "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/seed/issuing-root.pem")
    api = _https(state, "api." + DOMAIN, "/api/instance")
    if api["exit"] != 0 or api["http"] != "200":
        raise StepFailed("API /api/instance over test-CA HTTPS failed (curl {}, HTTP {})".format(api["exit"], api["http"]))
    try:
        instance = json.loads(api["body"])
    except ValueError:
        raise StepFailed("API /api/instance did not return JSON")
    if instance.get("sourceRevision") != (revision or state.facts["source_revision"]):
        raise StepFailed("API sourceRevision does not match the selected source revision")
    dashboard = _https(state, DOMAIN, "/")
    if dashboard["exit"] != 0 or dashboard["http"] != "200":
        raise StepFailed("dashboard over test-CA HTTPS failed (curl {}, HTTP {})".format(
            dashboard["exit"], dashboard["http"]))
    return {"api": {k: instance.get(k) for k in ("product", "serverVersion", "sourceRevision")},
            "dashboard_http": 200}


OWNER_EMAIL = "owner@vps-sim.example.com"
OWNER_DIR = WORKDIR + "/owner"
# Prints the protected setup token on the target; it only ever flows target -> runner pipe -> owner.py stdin.
READ_SETUP_TOKEN = ("python3 -c 'import json,pathlib;s=json.load(open(\"/opt/selfrun/installation.json\"));"
                    "print(pathlib.Path(\"/opt/selfrun/secrets/bootstrap/output\",s[\"setupTokenFile\"]).read_text().strip())'")


def step_owner_bootstrap(state: SeedDeployState) -> Dict[str, Any]:
    """First operator setup, password sign-in and a CLI-scoped API token, all from `r` over test-CA HTTPS."""
    with open(os.path.join(os.path.dirname(__file__), "guest", "owner.py"), "rb") as handle:
        state.runner.upload(handle.read(), WORKDIR + "/guest/owner.py")
    script = "set -o pipefail; umask 077; {ssh} | python3 -B {w}/guest/owner.py bootstrap --api {api} " \
             "--console {console} --email {email} --secret-dir {d}".format(
                 ssh=_target_ssh(state, READ_SETUP_TOKEN), w=WORKDIR, api="https://api." + DOMAIN,
                 console="https://" + DOMAIN, email=OWNER_EMAIL, d=OWNER_DIR)
    result = state.runner.sh(script, timeout=300)
    lines = result.output.strip().splitlines()
    if result.returncode != 0 or not lines:
        raise StepFailed("owner bootstrap failed (exit {}): {}".format(result.returncode, lines[-1:] or ""))
    try:
        summary = json.loads(lines[-1])
    except ValueError:
        raise StepFailed("owner bootstrap did not report its result")
    if "deployments:create" not in (summary.get("scopes") or []):
        raise StepFailed("CLI token lacks deployments:create")
    return {"organization_id": summary.get("organizationId"), "scopes": summary.get("scopes"),
            "setup_before": summary.get("setup"), "token_file": OWNER_DIR + "/api-token"}


def _owner(state: SeedDeployState, command: str, extra: str = "", timeout: float = 300) -> Dict[str, Any]:
    script = "set -o pipefail; umask 077; python3 -B {w}/guest/owner.py {c} --api {api} --console {console} " \
             "--email {email} --secret-dir {d} --sku {s} --build-platform {p} {x} </dev/null".format(
                 w=WORKDIR, c=command, api="https://api." + DOMAIN, console="https://" + DOMAIN,
                 email=OWNER_EMAIL, d=OWNER_DIR, s=state.guest.server_type, p=state.guest.container_platform,
                 x=extra)
    result = state.runner.sh(script, timeout=timeout)
    lines = result.output.strip().splitlines()
    try:
        if result.returncode == 0 and lines:
            return json.loads(lines[-1])
    except ValueError:
        pass
    raise StepFailed("owner.py {} failed (exit {}): {}".format(command, result.returncode, lines[-1:] or ""))


APP_DIR = WORKDIR + "/app"
APP_DEPLOY_LOG, APP_DEPLOY_EXIT = WORKDIR + "/app-deploy.log", WORKDIR + "/app-deploy.exit"
APP_DATA_PATH = "/cgi-bin/value"
APP_DOCKERFILE = """FROM busybox:1.37
COPY www /www
RUN chmod 0755 /www/cgi-bin/value
EXPOSE 8080
CMD ["httpd", "-f", "-p", "8080", "-h", "/www"]
"""
# BusyBox httpd hands PUT to CGI with the body on stdin. /data/sqlite is the app's SQLite bind mount on the server disk.
# BusyBox httpd passes the PUT body length as HTTP_CONTENT_LENGTH rather than CONTENT_LENGTH.
APP_VALUE_CGI = r"""#!/bin/sh
f=/data/sqlite/vps-sim-value
case "$REQUEST_METHOD" in
PUT) n=${CONTENT_LENGTH:-$HTTP_CONTENT_LENGTH}
     case "$n" in ''|*[!0-9]*) printf 'Status: 411 Length Required\r\n\r\n'; exit 0 ;; esac
     if head -c "$n" >"$f.tmp" && mv "$f.tmp" "$f" && sync; then
       printf 'Status: 204 No Content\r\n\r\n'
     else
       printf 'Status: 500 Internal Server Error\r\n\r\n'
     fi ;;
GET) if [ -f "$f" ]; then printf 'Content-Type: text/plain\r\n\r\n'; cat "$f"; else printf 'Status: 404 Not Found\r\n\r\n'; fi ;;
*) printf 'Status: 405 Method Not Allowed\r\n\r\n' ;;
esac
"""


def app_source(marker: str, application_id: str, slug: str, *, build_mode: str = "source",
               image_transport: Optional[str] = None) -> Dict[str, bytes]:
    """The test app: BusyBox httpd serving `marker` at `/` and the value CGI."""
    config = ("app: {}\nappId: {}\ndatabase: sqlite\nservices:\n  web:\n    sourcePath: .\n    buildMode: {}\n"
              "    port: 8080\n    public: true\n    path: /\n    healthPath: /\n").format(
                  slug, application_id, build_mode)
    if image_transport is not None:
        config += "    imageTransport: {}\n".format(image_transport)
    return {"selfrun.yml": config.encode(), "Dockerfile": APP_DOCKERFILE.encode(),
            "www/index.html": (marker + "\n").encode(), "www" + APP_DATA_PATH: APP_VALUE_CGI.encode()}


DEPLOY_TERMINAL = ("succeeded", "failed", "canceled", "cancelled")
DEPLOY_PROGRESS_SECONDS, DEPLOY_STALL_SECONDS, STATUS_POLL_RETRIES = 60, 300, 3


def _event_line(event: Dict[str, Any]) -> str:
    return "{} {} {}".format(event.get("createdAt"), event.get("level"), event.get("message"))


class DeployProgress:
    """Logs deployment status changes and new (owner.py-redacted) events as they appear, a heartbeat every
    DEPLOY_PROGRESS_SECONDS, and a possible-stall note once nothing changed for DEPLOY_STALL_SECONDS. It only
    reports: terminal state comes from the deployment status alone, so a canceled phase event is not terminal."""

    def __init__(self, state: SeedDeployState, started: float):
        self.log, self.started = state.log, started
        self.status: Optional[str] = None
        self.event_count = 0
        self.changed_at = self.logged_at = started
        self.timeline: List[Dict[str, Any]] = []
        self.stall_notes = 0
        self.events: List[Dict[str, Any]] = []

    def observe(self, report: Dict[str, Any], now: float) -> None:
        status, count = report.get("status"), int(report.get("eventCount") or 0)
        self.events = list(report.get("events") or [])
        elapsed = round(now - self.started)
        if status != self.status or count != self.event_count:
            if status != self.status and len(self.timeline) < 50:
                self.timeline.append({"status": status, "after_seconds": elapsed})
            self.log("deploy-app +{}s: deployment {} {}".format(elapsed, report.get("number"), status))
            fresh = min(count - self.event_count, len(self.events))
            for event in self.events[len(self.events) - fresh:] if fresh > 0 else []:
                self.log("deploy-app   event " + _event_line(event))
            self.status, self.event_count, self.changed_at, self.logged_at = status, count, now, now
        elif now - self.logged_at >= DEPLOY_PROGRESS_SECONDS:
            quiet = round(now - self.changed_at)
            stalled = quiet >= DEPLOY_STALL_SECONDS
            self.stall_notes += stalled
            self.log("deploy-app +{}s: {}deployment {} still {}; no status change or new event for {}s; last event: {}".format(
                elapsed, "possible stall: " if stalled else "", report.get("number"), status, quiet,
                _event_line(self.events[-1]) if self.events else "none"))
            self.logged_at = now

    def recent(self) -> str:
        return " | ".join(_event_line(e) for e in self.events) or "no events"

    def evidence(self) -> Dict[str, Any]:
        return {"timeline": self.timeline, "stall_notes": self.stall_notes, "recent_events": self.events}


def step_deploy_app(state: SeedDeployState) -> Dict[str, Any]:
    """Provider, guest-architecture plan and app through the API, then `selfrun deploy` from `r`.

    The default seed-deploy scenario uses a source build. Image-publication scenarios may set
    `state.facts["app_build_mode"]` and `state.facts["app_image_transport"]` to exercise local builds.
    The worker creates the app server through the emulator; the page and durable data path are then
    checked over HTTPS trusting the test root.
    """
    state.capabilities.require(state.source_root, ["control-plane-routing", "app-acme"])
    marker = "vps-sim app " + state.seed_id[:12]
    started = time.monotonic()
    prepared = _owner(state, "prepare", "--credential-file {w}/seed/credential --region {r}".format(
        w=WORKDIR, r=REGION))
    evidence: Dict[str, Any] = {k: prepared.get(k) for k in ("applicationId", "environmentId", "planName")}
    build_mode = state.facts.get("app_build_mode", "source")
    image_transport = state.facts.get("app_image_transport")
    for name, data in app_source(marker, prepared["applicationId"], prepared["applicationSlug"],
                                 build_mode=build_mode, image_transport=image_transport).items():
        state.runner.upload(data, APP_DIR + "/" + name, mode="0755" if name.startswith("www/cgi-bin/") else "0644")
    state.runner.check(
        "touch -m -d '2020-01-01T00:00:00Z' {}/www/index.html {}/www/cgi-bin/value".format(
            shlex.quote(APP_DIR), shlex.quote(APP_DIR)),
        what="normalize simulator image build inputs")
    git = "git -c user.name=vps-sim -c user.email=vps-sim@example.com"
    deploy = ("cd {d} && mkdir -p {tmp} && TMPDIR={tmp} SELFRUN_API_URL={api} "
              "SELFRUN_TOKEN=\"$(cat {t})\" NO_COLOR=1 {w}/bin/selfrun deploy "
              "--environment {e} </dev/null >{log} 2>&1; echo $? >{x}").format(
                  d=APP_DIR, api=shlex.quote("https://api." + DOMAIN), t=shlex.quote(OWNER_DIR + "/api-token"),
                  tmp=shlex.quote(WORKDIR + "/tmp"), w=WORKDIR,
                  e=shlex.quote(prepared["environmentName"]), log=APP_DEPLOY_LOG, x=APP_DEPLOY_EXIT)
    launched = state.runner.sh("set -e; umask 077; cd {d}; rm -f {x}; [ -d .git ] || git init -q -b main .; {g} add -A; "
                               "{g} commit -qm 'vps-sim app' || true; nohup setsid bash -c {c} >/dev/null 2>&1 </dev/null &"
                               .format(d=APP_DIR, x=APP_DEPLOY_EXIT, g=git, c=shlex.quote(deploy)), timeout=120)
    if launched.returncode != 0:
        raise StepFailed("could not start selfrun deploy on r (exit {})".format(launched.returncode))
    status_args = "--environment {} --organization {}".format(
        shlex.quote(prepared["environmentId"]), shlex.quote(prepared["organizationId"]))
    published: Dict[str, str] = {}
    deadline = time.monotonic() + 1800
    report: Dict[str, Any] = {}
    cli_exit: Optional[str] = None
    progress = DeployProgress(state, started)
    poll_failures = 0
    while True:
        try:
            report = _owner(state, "status", status_args, timeout=120)
            poll_failures = 0
        except StepFailed as exc:
            poll_failures += 1
            if poll_failures >= STATUS_POLL_RETRIES:
                raise
            state.log("deploy-app: status poll failed ({}/{}), retrying: {}".format(poll_failures, STATUS_POLL_RETRIES, exc))
            time.sleep(10)
            continue
        progress.observe(report, time.monotonic())
        evidence["progress"] = progress.evidence()
        if cli_exit is None:
            cli_exit = state.runner.sh("cat {} 2>/dev/null".format(APP_DEPLOY_EXIT), timeout=60).output.strip() or None
        # Manual DNS mode records the binding's targetIp only after propagation, so the target is the app server
        # the worker created through the emulator.
        hostnames = [d["hostname"] for d in report.get("domains") or [] if d.get("hostname")]
        try:
            # The Lima driver holds its lock while booting the app server, so listing can stall; retry next poll.
            servers = _emulator_servers(state, timeout=60) if hostnames else []
        except OSError:
            servers = []
        app_ips = [((s.get("public_net") or {}).get("ipv4") or {}).get("ip") for s in servers
                   if str(s["id"]) != state.target["serverId"]]
        app_ips = [ip for ip in app_ips if ip]
        wanted = {h: app_ips[0] for h in hostnames} if len(app_ips) == 1 else {}
        if wanted and wanted != published:
            records = {DOMAIN: state.target["ipv4"], "api." + DOMAIN: state.target["ipv4"]}
            records.update(wanted)
            state.dns.set_records(records)
            published = wanted
            evidence["dns_published_after_seconds"] = round(time.monotonic() - started, 1)
        if report.get("status") in DEPLOY_TERMINAL:
            break
        if report.get("status") is None and cli_exit is not None:
            raise StepFailed("selfrun deploy exited {} before creating a deployment: {}".format(cli_exit, _deploy_log_tail(state)))
        if time.monotonic() >= deadline:
            raise StepFailed("deployment {} still {} after 30 minutes; recent events: {}".format(
                report.get("number"), report.get("status"), progress.recent()))
        time.sleep(10)
    evidence.update(deploymentNumber=report.get("number"), deploy_seconds=round(time.monotonic() - started, 1),
                    status=report.get("status"), website_url=report.get("websiteUrl"), domains=report.get("domains"))
    if report.get("status") != "succeeded":
        raise StepFailed("deployment {} {}: {} {}; recent events: {}".format(
            report.get("number"), report.get("status"), report.get("failureCode"), report.get("failureMessage"),
            progress.recent()))
    wait_until = time.monotonic() + 120
    while cli_exit is None and time.monotonic() < wait_until:
        time.sleep(5)
        cli_exit = state.runner.sh("cat {} 2>/dev/null".format(APP_DEPLOY_EXIT), timeout=60).output.strip() or None
    evidence["cli_exit"] = cli_exit
    if cli_exit != "0":
        raise StepFailed("selfrun deploy exited {} after deployment succeeded: {}".format(cli_exit, _deploy_log_tail(state)))
    app_servers = [s for s in _emulator_servers(state) if str(s["id"]) != state.target["serverId"]]
    evidence["app_servers"] = [{"id": s["id"], "status": s.get("status"),
                                "ipv4": ((s.get("public_net") or {}).get("ipv4") or {}).get("ip")} for s in app_servers]
    url = report.get("websiteUrl") or ""
    if not url.startswith("https://"):
        raise StepFailed("deployment reported no HTTPS website URL")
    body = state.runner.sh("curl -fsS --max-time 20 {}".format(shlex.quote(url)), timeout=60)
    if body.returncode != 0 or body.output.strip() != marker:
        raise StepFailed("app page over test-CA HTTPS did not match (exit {})".format(body.returncode))
    evidence["https_check"] = "ok"
    hostname = urllib.parse.urlsplit(url).hostname or ""
    state.app = {"config_dir": APP_DIR, "environment": prepared["environmentName"], "hostname": hostname,
                 "data_path": APP_DATA_PATH}
    probe = secrets.token_hex(8)
    data_url = shlex.quote("https://{}{}".format(hostname, APP_DATA_PATH))
    stored = state.runner.sh("curl -fsS --max-time 20 -X PUT --data-binary @- {}".format(data_url), timeout=60,
                             input_bytes=probe.encode())
    read = state.runner.sh("curl -fsS --max-time 20 {}".format(data_url), timeout=60)
    if stored.returncode != 0 or read.returncode != 0 or read.output.strip() != probe:
        got = read.output.strip()
        raise StepFailed("app data path did not return the stored value (put exit {}, get exit {}, put output {!r}, "
                         "got {} bytes {!r}, prefix match {})".format(
                             stored.returncode, read.returncode, stored.output.strip()[:120], len(got), got[:120],
                             bool(got) and probe.startswith(got)))
    evidence["app"] = dict(state.app)
    evidence["data_roundtrip"] = "ok"
    return evidence


def _deploy_log_tail(state: SeedDeployState):
    return state.runner.sh("tail -n 8 {} 2>/dev/null".format(APP_DEPLOY_LOG), timeout=60).output.strip().splitlines()


STEPS = [
    Step("source", step_source),
    Step("build-cli", step_build_cli, ("source",)),
    Step("package-source", step_package_source, ("source",)),
    Step("lima-driver", step_lima_driver),
    Step("emulator", step_emulator, ("lima-driver",)),
    Step("runner", step_runner, ("lima-driver",)),
    Step("dns-acme", step_dns_acme, ("runner",)),
    Step("upload", step_upload, ("runner", "build-cli", "package-source")),
    Step("emulator-forward", step_emulator_forward, ("runner", "emulator")),
    Step("seed-plan", step_seed_plan, ("upload", "emulator-forward")),
    Step("seed-create", step_seed_create, ("seed-plan",)),
    Step("host-key-handoff", step_host_key_handoff, ("seed-create",)),
    Step("emulator-private", step_emulator_private, ("emulator-forward",)),
    Step("dns-records", step_dns_records, ("host-key-handoff", "dns-acme")),
    Step("test-ca-trust", step_test_ca_trust, ("dns-records",)),
    Step("seed-install", step_seed_install, ("test-ca-trust", "emulator-private")),
    Step("control-plane-health", step_control_plane_health, ("seed-install",)),
    Step("owner-bootstrap", step_owner_bootstrap, ("control-plane-health",)),
    Step("worker-test-ca-trust", step_worker_test_ca_trust, ("seed-install",)),
    Step("deploy-app", step_deploy_app, ("owner-bootstrap", "worker-test-ca-trust")),
]


def build(**_options) -> Scenario:
    return Scenario(NAME, list(STEPS), description=__doc__.strip().splitlines()[0])
State = SeedDeployState
