# SPDX-License-Identifier: MPL-2.0
"""`backup-restore`: coordinated backup, verification and restore of a seeded local-source control plane (#540).

Runs after `seed-deploy`. Every maintenance call is the real, documented on-host
`local_source.py maintenance <operation>` path, run as root on the seeded target
from the reviewed archive's runner after `sha256sum --check` of the archive,
runner and test ACME CA, restating the original test overlays (docs/stateless-seed.md).

1. `maintenance-inputs`: install `age` independently, create a run-scoped age key pair
   under `/var/lib/selfrun-vps-sim-maintenance/<run>/` (0700/0600, outside the installation,
   recovery and assets namespaces) and escrow the identity in the run directory (0700/0600).
2. `state-baseline`: create the `keep` marker plan through the API.
3. `backup` then `verify-backup` of the backup it produced.
4. `state-change`: delete `keep`, create `drop`.
5. `restore` (`--confirm-replace-live <installationId>`) must end `restored_fenced` (exit 2).
6. `restored-state`: while fenced, `keep` is back, `drop` is gone, a governed write is refused
   (503 `maintenance_in_progress`) and the API/dashboard are healthy over test-CA TLS.
7. `restore-confirm` reopens writes; `post-restore-health` rechecks health, re-applies the
   disposable worker CA fixture, the markers, and a write/delete round trip.

Guest-operation guard (#546): every maintenance command runs inside
`harness.runs.guest_operation`, which durably records the guard before the remote
command starts. On the target, `scenarios/guest/maintenance_op.py` runs the exact
command for that operation ID in a detached supervisor (an SSH drop does not stop it),
then derives the completion receipt from the tool's own JSON result and the following
`maintenance status`. Only that guest receipt resolves the guard: backup, verify-backup
and restore-confirm need `succeeded`/`clear`; restore must report `succeeded`/`fenced`
and is *held* (the run stays guarded) until restore-confirm continues the same guard
and its guest receipt reports the fence clear. Timeouts, lost SSH, failures or a
missing receipt leave the guard unresolved, which blocks `vps-sim down`.

Supervised emulator (#547): after the runner and DNS/ACME exist, the run's Lima
driver is delegated to an out-of-process emulator, which is then the only process
that creates, powers, snapshots, restores or deletes VMs. It is re-verified (ready,
same instance, no unsettled provider work) before every guarded command.
"""

import base64
import dataclasses
import hashlib
import json
import os
import posixpath
import re
import shlex
import tarfile
from typing import Any, Dict, List, Optional

from harness import runs

from . import seed_deploy
from .framework import Scenario, Step, StepFailed

NAME = "backup-restore"
WRAPPER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guest", "maintenance_op.py")
WRAPPER_MARKER = "SELFRUN_GUEST_OPERATION "
MAINTENANCE_ROOT = "/var/lib/selfrun-vps-sim-maintenance"
RUNNER_MEMBER = "scripts/self-hosting/local_source.py"
CA_FILE = "test-acme-directory-ca.pem"
BACKUP_TIMEOUT, RESTORE_TIMEOUT, SHORT_TIMEOUT = 3600, 5400, 1800
REPORT_FIELDS = ("state", "backupId", "operationId", "epoch", "createdAt", "releaseTag", "fullCoordinatedBackup",
                 "artifactTrust", "sourceArchiveSha256", "archive", "fromTag", "toTag", "backupArchive", "released")
SAFE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,127}")
SHA256 = re.compile(r"[0-9a-f]{64}")
LOCAL_TRUST = "operator-pinned-local-source"


class State(seed_deploy.SeedDeployState):
    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.maintenance: Dict[str, Any] = {}
        self.markers: Dict[str, str] = {}


# -- guarded execution (#546, #547) -------------------------------------------

def _require_supervised(state: State) -> Dict[str, Any]:
    emulator = state.emulator
    instance = getattr(emulator, "instance_id", None)
    if emulator is None or not instance:
        raise StepFailed("the Hetzner emulator is not the supervised emulator; refusing maintenance")
    status = state.components.supervised_emulator_status(state.context)
    if status.get("status") != "ready" or status.get("instance_id") != instance:
        raise StepFailed("supervised emulator is {}; refusing maintenance".format(status.get("status")))
    if any(status.get("unsettled", {}).values()):
        raise StepFailed("supervised emulator has unsettled provider work; refusing maintenance")
    return status


def step_prerequisites(state: State) -> Dict[str, Any]:
    if not isinstance(getattr(state.context, "record", None), runs.RunRecorder):
        raise StepFailed("guest maintenance needs a harness-owned run context; it never runs unguarded")
    state.capabilities.require(state.source_root, ["local-maintenance"])
    return {"guest_operation_guard": True, "supervised_emulator": True}


def step_supervised_emulator(state: State) -> Dict[str, Any]:
    handle = state.components.start_supervised_emulator(state.context, driver="lima", lima_run=state.driver.run)
    state.emulator = handle
    state.closers.add("emulator", handle.close)
    status = _require_supervised(state)
    return {"url": handle.url, "supervised": True, "driver": "lima", "instance_id": status["instance_id"]}


def command_sha256(argv: List[str]) -> str:
    """Same digest as the guest wrapper's, binding its receipt to the exact command."""
    return hashlib.sha256(json.dumps(argv, separators=(",", ":")).encode("utf-8")).hexdigest()


def _envelope(result, operation: str, argv: List[str]) -> Dict[str, Any]:
    lines = [line for line in (result.output or "").splitlines() if line.startswith(WRAPPER_MARKER)]
    try:
        envelope = json.loads(lines[-1][len(WRAPPER_MARKER):]) if lines else None
    except ValueError:
        envelope = None
    if not isinstance(envelope, dict) or envelope.get("command_sha256") != command_sha256(argv):
        raise StepFailed("maintenance {} returned no guest operation record for this command (exit {})".format(
            operation, result.returncode))
    if envelope.get("receipt") is None:
        raise StepFailed("maintenance {} has no guest completion receipt; the guard is retained".format(operation))
    return envelope


def _guarded(state: State, operation: str, extra: List[str], *, timeout: float, expect_exit: int,
             expect_state: str, follows: Optional[str] = None, paths: Optional[Dict[str, Any]] = None,
             hold: Optional[bool] = None):
    """Run one maintenance command inside its guard; returns (report, guard operation ID).

    `paths` selects the reviewed source (default: the seeded one). The guard resolves (or,
    for a restore or `hold`, is held fenced) only from the guest-produced receipt for this
    guard's operation ID and exact command."""
    _require_supervised(state)
    m = state.maintenance if paths is None else paths
    hold = operation == "restore" if hold is None else hold
    argv = maintenance_argv(m, operation, extra)
    try:
        with runs.guest_operation(state.context, operation, follows=follows) as guard:
            command = wrapper_command(m, guard.operation_id, operation, argv)
            result = seed_deploy._target_root(state, command, timeout=timeout)
            envelope = _envelope(result, operation, argv)
            if hold:
                guard.hold_fenced(envelope["receipt"])
            else:
                guard.confirm(envelope["receipt"])
    except runs.GuestOperationUnresolved as exc:
        raise StepFailed("maintenance {}: {}".format(operation, exc))
    return _report(state, operation, envelope, expect_exit, expect_state, m["archive_sha256"]), guard.operation_id


def _report(state: State, operation: str, envelope: Dict[str, Any], expect_exit: int,
            expect_state: str, archive_sha256: Optional[str] = None) -> Dict[str, Any]:
    data = envelope.get("result")
    if not isinstance(data, dict):
        raise StepFailed("maintenance {} did not report a result (exit {})".format(operation, envelope.get("exit")))
    report = {k: data[k] for k in REPORT_FIELDS if k in data}
    if envelope.get("exit") != expect_exit or data.get("state") != expect_state:
        raise StepFailed("maintenance {} ended {} (exit {}), expected {} (exit {})".format(
            operation, data.get("state"), envelope.get("exit"), expect_state, expect_exit))
    if data.get("artifactTrust") != LOCAL_TRUST or \
            data.get("sourceArchiveSha256") != (archive_sha256 or state.facts["archive_sha256"]):
        raise StepFailed("maintenance {} ran against a different artifact authority".format(operation))
    return report


# -- maintenance command -------------------------------------------------------

def verify_assets_command(paths: Dict[str, str]) -> str:
    return "cd {a} && printf '%s  %s\\n' {s} source.tar.gz {r} local-source.py {c} {f} | " \
           "sha256sum --check --strict --status".format(
               a=shlex.quote(paths["assets"]), s=paths["archive_sha256"], r=paths["runner_sha256"],
               c=paths["ca_sha256"], f=CA_FILE)


def maintenance_argv(paths: Dict[str, str], operation: str, extra: List[str]) -> List[str]:
    """The documented local-source maintenance invocation (docs/stateless-seed.md)."""
    assets = paths["assets"]
    return ["python3", "-B", assets + "/local-source.py", "maintenance", operation,
            "--source-archive", assets + "/source.tar.gz", "--sha256", paths["archive_sha256"],
            "--tag", paths.get("tag", "server-v" + seed_deploy.LOCAL_VERSION),
            "--config", paths["operation"] + "/configuration.json",
            "--recovery-dir", paths["operation"] + "/recovery",
            "--public-address", paths["ipv4"],
            "--test-acme-directory", paths["acme_directory"],
            "--test-acme-directory-ca", assets + "/" + CA_FILE,
            "--test-acme-directory-ca-sha256", paths["ca_sha256"],
            "--test-hetzner-api", paths["hetzner_api"]] + extra


def maintenance_command(paths: Dict[str, str], operation: str, extra: List[str]) -> str:
    """The maintenance invocation, verified against the reviewed hashes first."""
    return verify_assets_command(paths) + " && " + shlex.join(maintenance_argv(paths, operation, extra))


def wrapper_command(paths: Dict[str, str], operation_id: str, operation: str, argv: List[str]) -> str:
    """Verify the reviewed assets and the guest wrapper, then run `argv` under the wrapper for this guard."""
    check = "printf '%s  %s\\n' {} {} | sha256sum --check --strict --status".format(
        paths["wrapper_sha256"], shlex.quote(paths["wrapper"]))
    wrapper = ["python3", "-B", paths["wrapper"], "run", "--state-dir", paths["operations"],
               "--operation-id", operation_id, "--operation", operation, "--"] + argv
    return verify_assets_command(paths) + " && " + check + " && " + shlex.join(wrapper)


def _runner_sha256(archive_path: str) -> str:
    with tarfile.open(archive_path, "r:gz") as archive:
        for member in archive.getmembers():
            if member.name.removeprefix("./") == RUNNER_MEMBER and member.isfile():
                return hashlib.sha256(archive.extractfile(member).read()).hexdigest()
    raise StepFailed("reviewed archive has no {}".format(RUNNER_MEMBER))


def _escrow_dir(state: State) -> str:
    path = os.path.join(state.context.run_dir, "maintenance")
    os.makedirs(path, mode=0o700, exist_ok=True)
    os.chmod(path, 0o700)
    return path


WRAPPER_SCRIPT = ("install -d -m 0700 {run} && umask 077 && cat > {wrapper}.new && chmod 0700 {wrapper}.new && "
                  "mv -f {wrapper}.new {wrapper} && sha256sum {wrapper}")

KEYS_SCRIPT = r"""set -eu
umask 077
if ! command -v age >/dev/null || ! command -v age-keygen >/dev/null; then
  DEBIAN_FRONTEND=noninteractive apt-get update -q >/dev/null
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends age >/dev/null
fi
install -d -m 0700 -o root -g root {base} {run} {run}/keys {run}/backups
test ! -e {run}/keys/identity
age-keygen -o {run}/keys/identity 2>/dev/null
age-keygen -y {run}/keys/identity >{run}/keys/recipients
chmod 0600 {run}/keys/identity {run}/keys/recipients
printf 'identity=%s\n' "$(sha256sum {run}/keys/identity | cut -d' ' -f1)"
"""


def step_maintenance_inputs(state: State) -> Dict[str, Any]:
    run_id = state.context.run_id
    if not SAFE.fullmatch(run_id or ""):
        raise StepFailed("run id is not usable as a maintenance path component")
    ca_sha = state.dns.directory_ca["sha256"]
    archive_sha = state.facts["archive_sha256"]
    if not (SHA256.fullmatch(ca_sha or "") and SHA256.fullmatch(archive_sha or "")):
        raise StepFailed("reviewed archive/CA hashes are not SHA256 values")
    operation = "/var/lib/selfrun-seed/" + state.seed_id
    run = MAINTENANCE_ROOT + "/" + run_id
    paths = {"operation": operation, "assets": operation + "/assets/" + archive_sha, "archive_sha256": archive_sha,
             "runner_sha256": _runner_sha256(state.archive_path), "ca_sha256": ca_sha, "ipv4": state.target["ipv4"],
             "acme_directory": state.dns.directory_url, "hetzner_api": state.test_hetzner_api,
             "identity": run + "/keys/identity", "recipients": run + "/keys/recipients", "backups": run + "/backups"}
    installation = seed_deploy._target_root(state, "python3 -c 'import json;print(json.load(open("
                                                   "\"/opt/selfrun/installation.json\"))[\"installationId\"])'")
    installation_id = installation.output.strip().splitlines()[-1:] if installation.returncode == 0 else []
    if not installation_id or not SAFE.fullmatch(installation_id[0]):
        raise StepFailed("could not read the installation id (exit {})".format(installation.returncode))
    keys = seed_deploy._target_root(state, KEYS_SCRIPT.format(base=MAINTENANCE_ROOT, run=shlex.quote(run)), timeout=600)
    match = re.search(r"^identity=([0-9a-f]{64})$", keys.output or "", re.M)
    if keys.returncode != 0 or not match:
        raise StepFailed("could not create run-scoped age keys on the target (exit {})".format(keys.returncode))
    # The identity flows target -> runner pipe -> this process -> a 0600 file; it is never logged.
    escrow = seed_deploy._target_root(state, "base64 -w0 " + shlex.quote(paths["identity"]))
    try:
        identity = base64.b64decode((escrow.output or "").strip().splitlines()[-1], validate=True)
    except (ValueError, IndexError):
        identity = b""
    if escrow.returncode != 0 or hashlib.sha256(identity).hexdigest() != match.group(1):
        raise StepFailed("could not escrow the age identity off the target")
    escrow_path = os.path.join(_escrow_dir(state), "age-identity")
    fd = os.open(escrow_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "wb") as handle:
        handle.write(identity)
    check = seed_deploy._target_root(state, verify_assets_command(paths))
    if check.returncode != 0:
        raise StepFailed("reviewed archive, runner or test CA differ on the target")
    with open(WRAPPER, "rb") as handle:
        wrapper = handle.read()
    paths["wrapper"] = run + "/maintenance_op.py"
    paths["wrapper_sha256"] = hashlib.sha256(wrapper).hexdigest()
    paths["operations"] = run + "/operations"
    upload = seed_deploy._target_root(state, WRAPPER_SCRIPT.format(
        run=shlex.quote(run), wrapper=shlex.quote(paths["wrapper"])), input_bytes=wrapper)
    if upload.returncode != 0 or paths["wrapper_sha256"] not in (upload.output or "").split():
        raise StepFailed("could not install the guest maintenance wrapper (exit {})".format(upload.returncode))
    paths["installation_id"] = installation_id[0]
    state.maintenance = paths
    state.markers = {kind: "vps-sim-{}-{}".format(kind, state.seed_id[:10]) for kind in ("keep", "drop", "fence", "open")}
    return {"maintenance_dir": run, "identity_sha256": match.group(1), "escrow": escrow_path,
            "installation_id": installation_id[0], "runner_sha256": paths["runner_sha256"],
            "wrapper_sha256": paths["wrapper_sha256"]}


# -- control-plane state -------------------------------------------------------

def _plans(state: State) -> List[str]:
    names = seed_deploy._owner(state, "plan-list", timeout=120).get("names")
    if not isinstance(names, list):
        raise StepFailed("plan list did not return names")
    return names


def _marker(state: State, command: str, kind: str) -> Dict[str, Any]:
    return seed_deploy._owner(state, command, "--name " + shlex.quote(state.markers[kind]), timeout=120)


def _expect_markers(state: State, present: List[str], absent: List[str]) -> Dict[str, Any]:
    names = _plans(state)
    missing = [k for k in present if state.markers[k] not in names]
    leftover = [k for k in absent if state.markers[k] in names]
    if missing or leftover:
        raise StepFailed("control-plane state differs: missing {} present {}".format(missing, leftover))
    return {"present": present, "absent": absent}


def step_state_baseline(state: State) -> Dict[str, Any]:
    _marker(state, "plan-create", "keep")
    return _expect_markers(state, ["keep"], ["drop"])


def step_state_change(state: State) -> Dict[str, Any]:
    _marker(state, "plan-delete", "keep")
    _marker(state, "plan-create", "drop")
    return _expect_markers(state, ["drop"], ["keep"])


# -- maintenance ---------------------------------------------------------------

def step_backup(state: State) -> Dict[str, Any]:
    m = state.maintenance
    report, _ = _guarded(state, "backup", [
        "--backup-dir", m["backups"], "--recipients-file", m["recipients"], "--identity-file", m["identity"]],
        timeout=BACKUP_TIMEOUT, expect_exit=0, expect_state="backup_saved")
    archive = report.get("archive")
    if report.get("fullCoordinatedBackup") is not True or not SAFE.fullmatch(str(report.get("backupId") or "")) or \
            not isinstance(archive, str) or posixpath.dirname(posixpath.normpath(archive)) != m["backups"] or \
            posixpath.normpath(archive) != archive:
        raise StepFailed("backup did not report a full coordinated archive in the run's backup directory")
    m["backup_id"], m["archive"] = report["backupId"], archive
    return report


def step_verify_backup(state: State) -> Dict[str, Any]:
    m = state.maintenance
    report, _ = _guarded(state, "verify-backup", ["--archive", m["archive"], "--identity-file", m["identity"]],
                         timeout=SHORT_TIMEOUT, expect_exit=0, expect_state="backup_verified")
    if report.get("backupId") != m["backup_id"]:
        raise StepFailed("verified backup differs from the one just taken")
    return report


def step_restore(state: State) -> Dict[str, Any]:
    m = state.maintenance
    # The guest receipt is `succeeded`/`fenced`: the guard is held, not cleared, until restore-confirm.
    report, guard = _guarded(state, "restore", [
        "--archive", m["archive"], "--identity-file", m["identity"], "--confirm-replace-live", m["installation_id"]],
        timeout=RESTORE_TIMEOUT, expect_exit=2, expect_state="restored_fenced")
    m["restore_guard"] = guard
    if report.get("backupId") != m["backup_id"] or not SAFE.fullmatch(str(report.get("operationId") or "")):
        raise StepFailed("restore did not report the selected backup and an operation id")
    m["restore_operation"] = report["operationId"]
    return report


def step_restored_state(state: State) -> Dict[str, Any]:
    health = seed_deploy.step_control_plane_health(state)
    markers = _expect_markers(state, ["keep"], ["drop"])
    probe = _marker(state, "plan-fenced-probe", "fence")
    if probe.get("http") != 503 or probe.get("code") != "maintenance_in_progress":
        raise StepFailed("a governed write was not refused while the restore is fenced")
    _expect_markers(state, [], ["fence"])
    return {"health": health, "markers": markers, "fenced_write": probe}


def step_restore_confirm(state: State) -> Dict[str, Any]:
    m = state.maintenance
    report, _ = _guarded(state, "restore-confirm", ["--confirm-operation-id", m["restore_operation"]],
                         timeout=SHORT_TIMEOUT, expect_exit=0, expect_state="restore_confirmed",
                         follows=m["restore_guard"])
    if report.get("operationId") != m["restore_operation"] or report.get("backupId") != m["backup_id"]:
        raise StepFailed("restore confirmation differs from the pending restore")
    return report


def step_post_restore_health(state: State) -> Dict[str, Any]:
    health = seed_deploy.step_control_plane_health(state)
    worker = seed_deploy.step_worker_test_ca_trust(state)
    markers = _expect_markers(state, ["keep"], ["drop", "fence"])
    _marker(state, "plan-create", "open")
    _marker(state, "plan-delete", "open")
    _expect_markers(state, ["keep"], ["open"])
    return {"health": health, "worker_test_ca_trust": worker, "markers": markers, "writes_reopened": True}


MAINTENANCE_STEPS = [
    Step("maintenance-inputs", step_maintenance_inputs, ("deploy-app",)),
    Step("state-baseline", step_state_baseline, ("maintenance-inputs",)),
    Step("backup", step_backup, ("state-baseline",)),
    Step("verify-backup", step_verify_backup, ("backup",)),
    Step("state-change", step_state_change, ("verify-backup",)),
    Step("restore", step_restore, ("state-change",)),
    Step("restored-state", step_restored_state, ("restore",)),
    Step("restore-confirm", step_restore_confirm, ("restored-state",)),
    Step("post-restore-health", step_post_restore_health, ("restore-confirm",)),
]


def _seed_steps() -> List[Step]:
    """`seed-deploy`'s steps with the supervised emulator in place of the in-process one.

    The runner VM and the DNS/ACME resolver are created by this process first; only then is
    the Lima driver handed to the supervised emulator, which owns every later VM mutation."""
    steps, supervised = [], None
    for step in seed_deploy.STEPS:
        if step.name == "emulator":
            supervised = dataclasses.replace(step, run=step_supervised_emulator, requires=("runner", "dns-acme"))
            continue
        if not step.requires:
            step = dataclasses.replace(step, requires=("prerequisites",))
        steps.append(step)
        if step.name == "dns-acme":
            steps.append(supervised)
    if supervised is None or supervised not in steps:
        raise RuntimeError("seed-deploy step layout changed; place the supervised emulator explicitly")
    return steps


STEPS = [Step("prerequisites", step_prerequisites)] + _seed_steps() + MAINTENANCE_STEPS


def build(**_options) -> Scenario:
    return Scenario(NAME, STEPS)
