# SPDX-License-Identifier: MPL-2.0
"""Opt-in supervised Hetzner emulator: start, attach, inspect and stop (#547).

`start` launches `emulator_service.py` as an independent, detached process that
survives interruption of the scenario process. The process is bound to the run:

* `<run_dir>/emulator/` (0700) holds the per-instance secret, identity, durable
  state and lifetime lock, all 0600.
* The run manifest records it as a `process` resource with role
  `hetzner-emulator`, its pid, `ps` start-time/command fingerprint (which embeds
  the instance nonce) and the instance ID, before it accepts API requests.
* Readiness is an HMAC challenge over loopback with the instance secret, behind
  the existing simulator bearer.

`attach` verifies all of the above again from another process. Proven loss
(lock released, process gone or replaced, state removed or from another
instance) writes `lost.json` and raises `EmulatorLost`; nothing restarts an
emulator over existing state, guesses outcomes or deletes VMs.
"""

import fcntl
import hashlib
import hmac
import http.client
import json
import os
import re
import secrets
import signal
import stat
import subprocess
import sys
import time
from dataclasses import dataclass
from typing import Dict, Optional

TOOLS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if TOOLS_DIR not in sys.path:
    sys.path.insert(0, TOOLS_DIR)
import emulator_service as service  # noqa: E402
from hetzner import TOKEN  # noqa: E402

ROLE = "hetzner-emulator"
SERVICE_PATH = os.path.join(TOOLS_DIR, "emulator_service.py")
URL = re.compile(r"http://127\.0\.0\.1:([0-9]{1,5})/v1/\Z")


class SupervisorError(Exception):
    """The supervised emulator cannot be verified; fail closed without changing it."""


class EmulatorLost(SupervisorError):
    """The emulator process or its durable state is proven lost or replaced."""


@dataclass(frozen=True)
class SupervisedEmulator:
    run_id: str
    instance_id: str
    pid: int
    fingerprint: str
    url: str
    state_dir: str

    def close(self) -> None:
        """Detach only. The process keeps serving; use `stop` or manifest teardown."""

    def readiness(self) -> Dict:
        return _ready(self.state_dir, self.url, self.run_id, self.instance_id, self.pid, service.READY)

    def state(self) -> Dict:
        """The verified durable state document (no keys or user data)."""
        return _verified_state(self.state_dir, self.url, self.run_id, self.instance_id, self.pid)

    def stop(self, timeout: float = 60.0) -> str:
        """Explicit teardown: verified SIGTERM, wait for the lock, return the final status.

        The service finishes in-flight driver work and writes its final state first. The
        result is `stopped`, or `stopped-unsettled` if a create, action or busy server had
        no final outcome. It never escalates to SIGKILL."""
        return _stop(self, timeout)


def _manifest(run_dir: str, run_id: str) -> Dict:
    try:
        manifest = service.read_private_json(os.path.join(run_dir, "manifest.json"))
    except service.PrivateFileError as error:
        raise SupervisorError("run manifest is missing or not private") from error
    if manifest.get("run_id") != run_id or not isinstance(manifest.get("resources"), list):
        raise SupervisorError("run manifest does not belong to this run")
    return manifest


def _records(manifest: Dict):
    return [r for r in manifest["resources"] if isinstance(r, dict) and r.get("kind") == "process"
            and r.get("role") == ROLE]


def _run_paths(context):
    if not isinstance(context.run_id, str) or not service.RUN_ID.fullmatch(context.run_id):
        raise SupervisorError("invalid run id")
    run_dir = os.path.abspath(context.run_dir)
    try:
        service.check_private_dir(run_dir)
    except service.PrivateFileError as error:
        raise SupervisorError("run directory is not private and owned") from error
    return run_dir, os.path.join(run_dir, service.DIRECTORY)


def fingerprint(pid: int) -> Optional[str]:
    """Same `ps` start-time plus command fingerprint as `RunStore.process_fingerprint`."""
    try:
        done = subprocess.run(["ps", "-o", "lstart=", "-o", "command=", "-p", str(pid)],
                              stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                              timeout=10, check=False)
    except (OSError, subprocess.TimeoutExpired):
        raise SupervisorError("cannot read process identity")
    text = done.stdout.decode("utf-8", "replace").strip()
    return text if done.returncode == 0 and text else None


def _alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        raise SupervisorError("cannot verify process identity")
    return True


def _lock_held(state_dir: str) -> bool:
    """True while the service holds its lifetime lock; a missing lock file reads as released."""
    try:
        fd = os.open(os.path.join(state_dir, service.LOCK), os.O_RDONLY | os.O_NOFOLLOW)
    except FileNotFoundError:
        return False
    except OSError as error:
        raise SupervisorError("cannot open the emulator lock") from error
    try:
        info = os.fstat(fd)
        if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise SupervisorError("emulator lock is not private and owned")
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
        except BlockingIOError:
            return True
        fcntl.flock(fd, fcntl.LOCK_UN)
        return False
    finally:
        os.close(fd)


def _secret(state_dir: str) -> bytes:
    try:
        return bytes.fromhex(service.read_private(os.path.join(state_dir, service.SECRET)).decode("ascii").strip())
    except (service.PrivateFileError, ValueError, UnicodeError) as error:
        raise SupervisorError("emulator secret is missing or not private") from error


def _request(url: str, method: str, path: str, body: Optional[Dict] = None, timeout: float = 10.0):
    match = URL.fullmatch(url or "")
    if not match:
        raise SupervisorError("emulator URL is not a literal loopback URL")
    connection = http.client.HTTPConnection("127.0.0.1", int(match.group(1)), timeout=timeout)
    headers = {"Authorization": "Bearer " + TOKEN}
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    try:
        connection.request(method, path, body=data, headers=headers)
        response = connection.getresponse()
        raw = response.read(1 << 20)
        return response.status, (json.loads(raw.decode("utf-8")) if raw else None)
    except (OSError, ValueError, http.client.HTTPException) as error:
        raise SupervisorError("emulator readiness endpoint is unreachable") from error
    finally:
        connection.close()


def _ready(state_dir, url, run_id, instance_id, pid, expected_status) -> Dict:
    secret = _secret(state_dir)
    challenge = secrets.token_hex(16)
    status, report = _request(url, "GET", "{}?challenge={}".format(service.CONTROL, challenge))
    if status != 200 or not isinstance(report, dict):
        raise SupervisorError("emulator readiness failed")
    claimed = report.pop("proof", "")
    if (not isinstance(claimed, str) or set(report) != {"run_id", "instance_id", "pid", "status", "generation",
                                                         "state_sha256"}
            or not hmac.compare_digest(claimed.encode("ascii", "replace"),
                                       service.readiness_proof(secret, challenge, report).encode("ascii"))):
        raise SupervisorError("the loopback listener did not prove this emulator instance")
    if (report["run_id"], report["instance_id"], report["pid"]) != (run_id, instance_id, pid):
        raise SupervisorError("the loopback listener belongs to another emulator instance")
    if report["status"] != expected_status:
        raise SupervisorError("emulator is {}, not {}".format(report["status"], expected_status))
    return report


def _mark_lost(state_dir: str, reason: str) -> None:
    try:
        service.write_private(os.path.join(state_dir, service.LOST), service.encode(
            {"schema": service.SCHEMA, "reason": reason,
             "at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}), exclusive=True)
    except FileExistsError:
        pass
    except OSError:
        pass  # still raised below; the lost process cannot be resurrected either way


def _lost(state_dir: str, reason: str):
    _mark_lost(state_dir, reason)
    return EmulatorLost("supervised emulator lost: {}; it is never restarted empty, reconcile the run".format(reason))


def _verified_state(state_dir, url, run_id, instance_id, pid) -> Dict:
    for _ in range(10):
        report = _ready(state_dir, url, run_id, instance_id, pid, service.READY)
        try:
            data = service.read_private(os.path.join(state_dir, service.STATE))
        except service.PrivateFileError:
            raise _lost(state_dir, "durable state is missing")
        try:
            document = json.loads(data.decode("utf-8"))
        except (UnicodeError, ValueError):
            raise _lost(state_dir, "durable state is corrupt")
        if (not isinstance(document, dict) or document.get("run_id") != run_id
                or document.get("instance_id") != instance_id):
            raise _lost(state_dir, "durable state belongs to another emulator instance")
        generation = document.get("generation")
        if not isinstance(generation, int):
            raise _lost(state_dir, "durable state was replaced")
        if generation > report["generation"]:
            # Persistence can advance after the first challenge. A report taken
            # after reading the file cannot lag a legitimate write.
            report = _ready(state_dir, url, run_id, instance_id, pid, service.READY)
            if generation > report["generation"]:
                raise _lost(state_dir, "durable state was replaced")
        if (generation == report["generation"]
                and hashlib.sha256(data).hexdigest() == report["state_sha256"]):
            return document
        time.sleep(0.05)
    raise SupervisorError("durable state does not match the running emulator")


def _bound(context):
    """The single manifest record, identity and directory of this run's emulator."""
    run_dir, state_dir = _run_paths(context)
    manifest = _manifest(run_dir, context.run_id)
    records = [r for r in _records(manifest) if r.get("state") != "removed"]
    if not os.path.lexists(state_dir):
        if records:
            raise SupervisorError("manifest records an emulator but its state directory is missing")
        return None
    try:
        service.check_private_dir(state_dir)
    except service.PrivateFileError as error:
        raise SupervisorError("emulator directory is not private and owned") from error
    if len(records) != 1:
        raise SupervisorError("expected one recorded supervised emulator, found {}".format(len(records)))
    record = records[0]
    if os.path.lexists(os.path.join(state_dir, service.LOST)):
        raise EmulatorLost("supervised emulator was marked lost; reconcile the run")
    try:
        identity = service.read_private_json(os.path.join(state_dir, service.IDENTITY))
    except service.PrivateFileError as error:
        raise SupervisorError("emulator identity is missing or not private") from error
    keys = ("instance_id", "pid", "url")
    if (identity.get("run_id") != context.run_id or record.get("state_dir") != state_dir
            or any(identity.get(key) != record.get(key) for key in keys)
            or not service.INSTANCE_ID.fullmatch(str(record.get("instance_id")))):
        raise SupervisorError("emulator identity does not match the run manifest")
    return record, identity, state_dir


def _verify_process(record, state_dir) -> None:
    pid = record["pid"]
    if not _lock_held(state_dir):
        raise _lost(state_dir, "process released its lifetime lock")
    current = fingerprint(pid)
    if current is None:
        if not _alive(pid):
            raise _lost(state_dir, "process is gone")
        raise SupervisorError("cannot verify process identity")
    if current != record["fingerprint"]:
        raise _lost(state_dir, "pid now belongs to another process")


def attach(context) -> SupervisedEmulator:
    """Re-attach to this run's emulator after a scenario restart; fail closed on any doubt."""
    bound = _bound(context)
    if bound is None:
        raise SupervisorError("run has no supervised emulator")
    record, identity, state_dir = bound
    if identity.get("status") == "failed":
        raise _lost(state_dir, "service failed closed ({})".format(identity.get("failure")))
    if identity.get("status") != service.READY:
        raise SupervisorError("emulator is {}, not ready".format(identity.get("status")))
    _verify_process(record, state_dir)
    handle = SupervisedEmulator(context.run_id, record["instance_id"], record["pid"], record["fingerprint"],
                                record["url"], state_dir)
    handle.state()
    return handle


def inspect(context) -> Dict:
    """Read-only status for guards; never raises for an unverifiable emulator.

    `status` is `absent`, `ready`, `stopped`, `stopped-unsettled`, `lost` or
    `unverifiable`. `ready` includes the verified `unsettled` work."""
    try:
        bound = _bound(context)
        if bound is None:
            return {"status": "absent"}
        record, identity, state_dir = bound
        if identity.get("status") in (service.STOPPED, service.STOPPED_UNSETTLED) and not _lock_held(state_dir):
            return {"status": identity["status"], "instance_id": record["instance_id"]}
        handle = attach(context)
        document = handle.state()
        return {"status": "ready", "instance_id": handle.instance_id, "url": handle.url,
                "generation": document["generation"], "unsettled": document["state"]["unsettled"]}
    except EmulatorLost as error:
        return {"status": "lost", "reason": str(error)}
    except SupervisorError as error:
        return {"status": "unverifiable", "reason": str(error)}


def _terminate_unregistered(pid: int, expected: str, state_dir: str) -> None:
    try:
        if expected and fingerprint(pid) == expected and _lock_held(state_dir):
            os.kill(pid, signal.SIGTERM)
    except (SupervisorError, OSError):
        pass  # an unregistered service exits by itself after its registration timeout


class _ConfigSink:
    """Forwards the delegated `LimaRun`'s test CA/resolver changes to the service, signed."""

    def __init__(self, run_id: str, secret: bytes):
        self.run_id, self.secret = run_id, secret
        self.instance_id = self.url = None
        self.sequence = 0

    def __call__(self, config: Dict) -> None:
        if self.url is None:
            raise SupervisorError("the supervised emulator is not ready for Lima configuration")
        self.sequence += 1
        body = {"sequence": self.sequence, "test_ca": config["test_ca"], "test_resolver": config["test_resolver"]}
        body["proof"] = service.proof(self.secret, "lima-config", self.run_id, self.instance_id, self.sequence,
                                      service.lima_config_digest(body))
        status, _ = _request(self.url, "POST", service.CONTROL + "/lima-config", body)
        if status != 200:
            raise SupervisorError("the supervised emulator refused the Lima configuration")


def _lima_config(context, lima_run) -> Dict:
    import lima_driver
    from .runs import RunRecorder
    owner = getattr(lima_run, "owner", None) or {}
    if not isinstance(lima_run, lima_driver.LimaRun):
        failed = ["type"]
    else:
        checks = {
            "delegated": not lima_run.delegated,
            "home": str(lima_run.home) == context.lima_home,
            "checkout": str(lima_run.root) == context.checkout,
            "recorder": isinstance(lima_run.record, RunRecorder) and lima_run.record.run_id == context.run_id,
            "owner": owner.get("manager") == "harness" and owner.get("harness_run_id") == context.run_id,
            "network": lima_run.network == context.network,
        }
        failed = [name for name, ok in checks.items() if not ok]
    if failed:
        raise SupervisorError("the Lima driver is not this run's harness-owned, undelegated Lima run "
                              "(failed: {})".format(", ".join(failed)))
    return {"schema": service.SCHEMA, "checkout": context.checkout, "run_id": context.run_id,
            "run_dir": os.path.abspath(context.run_dir), "lima_home": context.lima_home,
            "network": context.network, "path": lima_run.path, "limactl": lima_run.limactl,
            "driver_run_id": lima_run.run_id,
            "test_ca": None if lima_run.test_ca is None else lima_run.test_ca.decode("ascii"),
            "test_resolver": None if lima_run.test_resolver is None else dict(lima_run.test_resolver)}


def start(context, driver: str = "fake", python: Optional[str] = None, timeout: float = 30.0,
          lima_run=None) -> SupervisedEmulator:
    """Start this run's supervised emulator. Refuses if the run ever had one.

    With `driver="lima"`, `lima_run` must be the run's harness-owned `LimaRun`. It is
    delegated before the service starts (and stays delegated if start fails, failing
    closed): only the service then creates, powers, snapshots, restores or deletes VMs."""
    if driver not in service.DRIVERS:
        raise SupervisorError("driver {!r} cannot be owned by a supervised emulator".format(driver))
    if (driver == "lima") != (lima_run is not None):
        raise SupervisorError("the Lima driver needs the run's LimaRun, and only the Lima driver takes one")
    run_dir, state_dir = _run_paths(context)
    manifest = _manifest(run_dir, context.run_id)
    if _records(manifest):
        raise SupervisorError("run already recorded a supervised emulator; attach or reconcile it")
    lima_config = _lima_config(context, lima_run) if lima_run is not None else None
    try:
        os.mkdir(state_dir, 0o700)
    except FileExistsError:
        raise SupervisorError("emulator state already exists; it is never restarted, attach or reconcile it")
    os.chmod(state_dir, 0o700)
    instance_id = secrets.token_hex(16)
    secret = secrets.token_bytes(32)
    service.write_private(os.path.join(state_dir, service.SECRET), secret.hex().encode("ascii"), exclusive=True)
    sink = None
    if lima_config is not None:
        service.write_private(os.path.join(state_dir, service.LIMA_CONFIG), service.encode(lima_config),
                              exclusive=True)
        sink = _ConfigSink(context.run_id, secret)
        sink.instance_id = instance_id
        lima_run.delegate(sink)
    log_fd = os.open(os.path.join(state_dir, service.LOG), os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW,
                     0o600)
    argv = [python or context.python or sys.executable, "-B", SERVICE_PATH, "--detach",
            "--state-dir", state_dir, "--run-id", context.run_id, "--instance-id", instance_id,
            "--driver", driver, "--registration-timeout", str(timeout)]
    path = (context.env or {}).get("PATH") if lima_config is not None else None
    env = {"PATH": path or os.environ.get("PATH", os.defpath), "PYTHONDONTWRITEBYTECODE": "1", "LC_ALL": "C"}
    try:
        launcher = subprocess.Popen(argv, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=log_fd,
                                    cwd=state_dir, env=env, close_fds=True, start_new_session=True)
    finally:
        os.close(log_fd)
    if launcher.wait(timeout=30) != 0:
        raise SupervisorError("emulator launcher failed")
    identity, deadline = None, time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            identity = service.read_private_json(os.path.join(state_dir, service.IDENTITY))
        except service.PrivateFileError:
            identity = None
        if identity is not None and identity.get("status") != "starting":
            break
        time.sleep(0.05)
    if (identity is None or identity.get("status") != service.AWAITING
            or identity.get("instance_id") != instance_id or identity.get("run_id") != context.run_id
            or type(identity.get("pid")) is not int or identity["pid"] <= 1):
        raise SupervisorError("emulator did not become ready for registration")
    pid, url = identity["pid"], identity["url"]
    expected = fingerprint(pid) or ""
    try:
        if instance_id not in expected or SERVICE_PATH not in expected or not _lock_held(state_dir):
            raise SupervisorError("emulator process identity is not verifiable")
        _ready(state_dir, url, context.run_id, instance_id, pid, service.AWAITING)
        # Recorded before the service accepts any API request; unregistered it exits by itself.
        context.record({"kind": "process", "role": ROLE, "pid": pid, "fingerprint": expected,
                        "instance_id": instance_id, "url": url, "state_dir": state_dir})
    except BaseException:
        _terminate_unregistered(pid, expected, state_dir)
        raise
    status, _ = _request(url, "POST", service.CONTROL + "/register",
                         {"proof": service.proof(secret, "register", context.run_id, instance_id)})
    if status != 200:
        raise SupervisorError("emulator registration failed")
    handle = attach(context)
    if sink is not None:
        sink.url = handle.url
    return handle


def _stop(handle: SupervisedEmulator, timeout: float) -> str:
    state_dir = handle.state_dir
    try:
        identity = service.read_private_json(os.path.join(state_dir, service.IDENTITY))
    except service.PrivateFileError as error:
        raise SupervisorError("emulator identity is missing or not private") from error
    if identity.get("instance_id") != handle.instance_id:
        raise SupervisorError("emulator identity does not match the handle")
    if not _lock_held(state_dir):
        if identity.get("status") in (service.STOPPED, service.STOPPED_UNSETTLED):
            return identity["status"]
        raise _lost(state_dir, "process released its lifetime lock")
    record = {"pid": handle.pid, "fingerprint": handle.fingerprint}
    _verify_process(record, state_dir)
    os.kill(handle.pid, signal.SIGTERM)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not _lock_held(state_dir):
            break
        time.sleep(0.05)
    else:
        raise SupervisorError("emulator did not stop within {}s; it was left running".format(timeout))
    identity = service.read_private_json(os.path.join(state_dir, service.IDENTITY))
    if identity.get("status") not in (service.STOPPED, service.STOPPED_UNSETTLED):
        raise _lost(state_dir, "process exited without recording a final state")
    return identity["status"]
