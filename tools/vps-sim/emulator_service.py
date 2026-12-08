#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Run-owned Hetzner emulator in an independent process (#547).

Launched only by `harness/emulator_supervisor.py`. The process detaches into its
own session so interrupting the scenario process does not stop it. It holds an
exclusive lock on `<run>/emulator/lock` for its whole life, binds 127.0.0.1 on an
ephemeral port, and persists the API state to `state.json` (0600, atomic) before
answering each request and after each background action. It never starts over
existing emulator state, so a lost process cannot be replaced by an empty one.

With `--driver lima` the service attaches to the run's existing harness Lima home
(described by the private `lima.json` the supervisor wrote) and is then the only
process that creates, powers, snapshots, restores or deletes the run's VMs. The
scenario's own `LimaRun` was delegated before launch and refuses those mutations.
"""

import argparse
import fcntl
import hashlib
import hmac
import json
import os
import re
import secrets
import signal
import stat
import sys
import threading
import time
from urllib.parse import parse_qsl, urlsplit

sys.dont_write_bytecode = True
import hetzner  # noqa: E402
from driver import FakeVmDriver  # noqa: E402

SCHEMA = 1
DIRECTORY = "emulator"
SECRET, IDENTITY, STATE, LOCK, LOST, LOG, LIMA_CONFIG = (
    "secret", "identity.json", "state.json", "lock", "lost.json", "service.log", "lima.json")
LIMA_KEYS = frozenset(("schema", "checkout", "run_id", "run_dir", "lima_home", "network", "path", "limactl",
                       "driver_run_id", "test_ca", "test_resolver"))
CONTROL = "/__vps-sim/supervisor"
RUN_ID = re.compile(r"[0-9a-f]{6}\Z")
INSTANCE_ID = re.compile(r"[0-9a-f]{32}\Z")
CHALLENGE = re.compile(r"[0-9a-f]{32,128}\Z")
MAX_FILE = 16 * 1024 * 1024
REGISTRATION_TIMEOUT = 30.0


def _fake_driver(directory: str, run_id: str):
    return FakeVmDriver()


def _lima_driver(directory: str, run_id: str):
    """Attach to the run's delegated harness Lima home; manifest writes go through the
    harness `RunStore` (flock transactions, generations and deletion receipts, #546)."""
    from harness.checkout import Checkout
    from harness.components import RunContext
    from harness.runs import RunStore
    from harness.system import Host
    import lima_driver

    config = read_private_json(os.path.join(directory, LIMA_CONFIG))
    if (set(config) != LIMA_KEYS or config["schema"] != SCHEMA or config["run_id"] != run_id
            or config["network"] != "n"
            or not all(isinstance(config[key], str) and os.path.isabs(config[key])
                       for key in ("checkout", "run_dir", "lima_home", "limactl"))
            or os.path.dirname(directory) != config["run_dir"]):
        raise PrivateFileError("Lima configuration does not belong to this run")
    store = RunStore(Host(), Checkout(config["checkout"]))
    if store.run_dir(run_id) != config["run_dir"]:
        raise PrivateFileError("Lima configuration does not belong to this run")
    recorder = store.recorder(store.load(run_id))
    context = RunContext(run_id=run_id, checkout=config["checkout"], run_dir=config["run_dir"],
                         lima_home=config["lima_home"], network=config["network"],
                         env={"LIMA_HOME": config["lima_home"], "PATH": config["path"]},
                         python=sys.executable, log=log, record=recorder)
    run = lima_driver.LimaRun.attach_delegated(context, config["driver_run_id"], limactl=config["limactl"])
    _apply_lima_config(run, config)
    return lima_driver.LimaVmDriver(run)


def _apply_lima_config(run, config: dict) -> None:
    resolver = config["test_resolver"]
    if resolver is not None and (not isinstance(resolver, dict) or set(resolver) != {"address", "domain"}):
        raise ValueError("invalid test resolver")
    if config["test_ca"] is not None and not isinstance(config["test_ca"], str):
        raise ValueError("invalid test CA")
    with run._thread_lock:
        run.set_test_ca(None if config["test_ca"] is None else config["test_ca"].encode("ascii"))
        if resolver is None:
            run.set_test_resolver(None, None)
        else:
            run.set_test_resolver(resolver["address"], resolver["domain"])


def lima_config_digest(config: dict) -> str:
    body = json.dumps({"test_ca": config["test_ca"], "test_resolver": config["test_resolver"]}, sort_keys=True)
    return hashlib.sha256(body.encode("utf-8")).hexdigest()


# Drivers the supervised process may own. Each instance is created inside the service and
# belongs only to it. The Lima driver attaches to a harness home delegated to this process.
DRIVERS = {"fake": _fake_driver, "lima": _lima_driver}
READY, AWAITING = "ready", "awaiting-registration"
STOPPED, STOPPED_UNSETTLED = "stopped", "stopped-unsettled"


class PrivateFileError(Exception):
    pass


def proof(secret: bytes, purpose: str, *parts: str) -> str:
    message = "\0".join(("vps-sim-emulator", purpose) + tuple(str(part) for part in parts))
    return hmac.new(secret, message.encode("utf-8"), hashlib.sha256).hexdigest()


def readiness_proof(secret: bytes, challenge: str, report: dict) -> str:
    return proof(secret, "ready", challenge, report["run_id"], report["instance_id"], report["pid"],
                 report["status"], report["generation"], report["state_sha256"] or "")


def check_private_dir(path: str) -> None:
    try:
        info = os.lstat(path)
    except OSError as error:
        raise PrivateFileError("missing directory") from error
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise PrivateFileError("directory is not private (0700) and owned")


def read_private(path: str) -> bytes:
    try:
        fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    except OSError as error:
        raise PrivateFileError("cannot open private file") from error
    try:
        info = os.fstat(fd)
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077
                or info.st_size > MAX_FILE):
            raise PrivateFileError("file is not private (0600) and owned")
        chunks = []
        while True:
            chunk = os.read(fd, 1 << 20)
            if not chunk:
                return b"".join(chunks)
            chunks.append(chunk)
    finally:
        os.close(fd)


def read_private_json(path: str) -> dict:
    try:
        value = json.loads(read_private(path).decode("utf-8"))
    except (UnicodeError, ValueError) as error:
        raise PrivateFileError("invalid JSON") from error
    if not isinstance(value, dict):
        raise PrivateFileError("invalid JSON")
    return value


def write_private(path: str, data: bytes, exclusive: bool = False) -> None:
    """Atomically replace (or exclusively create) a 0600 file and sync its directory."""
    directory = os.path.dirname(path)
    target = path if exclusive else "{}.tmp-{}".format(path, secrets.token_hex(4))
    fd = os.open(target, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    try:
        os.fchmod(fd, 0o600)
        view = memoryview(data)
        while view:
            view = view[os.write(fd, view):]
        os.fsync(fd)
    except BaseException:
        os.close(fd)
        os.unlink(target)
        raise
    os.close(fd)
    if not exclusive:
        os.replace(target, path)
    dir_fd = os.open(directory, os.O_RDONLY)
    try:
        os.fsync(dir_fd)
    finally:
        os.close(dir_fd)


def encode(value: dict) -> bytes:
    return (json.dumps(value, indent=2, sort_keys=True) + "\n").encode("utf-8")


class Service:
    def __init__(self, directory: str, run_id: str, instance_id: str, secret: bytes, driver_name: str):
        self.directory = directory
        self.run_id = run_id
        self.instance_id = instance_id
        self.secret = secret
        self.driver_name = driver_name
        self.status = "starting"
        self.failure = None
        self.generation = 0
        self.state_sha = None
        self.registered = threading.Event()
        self.stop = threading.Event()
        self._persist_lock = threading.Lock()
        self._last_bytes = None
        self.server = None
        self.url = None
        self.config_sequence = 0

    def path(self, name: str) -> str:
        return os.path.join(self.directory, name)

    def serving(self) -> bool:
        return self.status == READY and self.failure is None

    def report(self) -> dict:
        with self._persist_lock:
            return {"run_id": self.run_id, "instance_id": self.instance_id, "pid": os.getpid(),
                    "status": self.status if self.failure is None else "failed",
                    "generation": self.generation, "state_sha256": self.state_sha}

    def write_identity(self) -> None:
        host, port = self.server.server_address[:2]
        write_private(self.path(IDENTITY), encode({
            "schema": SCHEMA, "run_id": self.run_id, "instance_id": self.instance_id, "pid": os.getpid(),
            "host": host, "port": port, "url": self.url, "driver": self.driver_name,
            "status": self.status if self.failure is None else "failed", "failure": self.failure,
            "generation": self.generation, "updated_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        }))

    def set_status(self, status: str) -> None:
        self.status = status
        self.write_identity()
        log("status {}".format(status if self.failure is None else "failed ({})".format(self.failure)))

    def fail(self, reason: str) -> None:
        if self.failure is None:
            self.failure = reason
            try:
                self.write_identity()
            except OSError:
                pass
            log("failed: {}".format(reason))

    def persist(self) -> None:
        """Write the current API state if it changed. Any doubt fails the service closed."""
        if self.status not in (READY, "stopping") or self.failure is not None:
            return
        with self._persist_lock:
            if self.failure is not None:
                return
            state = self.server.simulator.export_state()
            body = json.dumps(state, sort_keys=True).encode("utf-8")
            if body == self._last_bytes:
                return
            try:
                current = read_private(self.path(STATE)) if self.generation else None
            except PrivateFileError:
                current = None
            if self.generation and (current is None or hashlib.sha256(current).hexdigest() != self.state_sha):
                reason = "state file was removed or replaced"
            else:
                generation = self.generation + 1
                data = encode({"schema": SCHEMA, "run_id": self.run_id, "instance_id": self.instance_id,
                               "generation": generation, "driver": self.driver_name, "state": state})
                try:
                    write_private(self.path(STATE), data)
                except OSError:
                    reason = "state write failed"
                else:
                    self.generation, self.state_sha, self._last_bytes = (
                        generation, hashlib.sha256(data).hexdigest(), body)
                    return
        self.fail(reason)
        raise hetzner.ApiError(503, "unavailable", "Supervised emulator state is not durable; reconcile the run.")

    def unsettled(self) -> bool:
        return any(self.server.simulator.export_state()["unsettled"].values())

    def control(self, handler, method: str, path: str, query: dict):
        if path == CONTROL and method == "GET":
            handler._no_body()
            if set(query) != {"challenge"} or not CHALLENGE.fullmatch(query["challenge"]):
                raise hetzner.invalid()
            report = self.report()
            report["proof"] = readiness_proof(self.secret, query["challenge"], report)
            return 200, report
        if path == CONTROL + "/register" and method == "POST" and not query:
            body = handler._body()
            expected = proof(self.secret, "register", self.run_id, self.instance_id)
            if (set(body) != {"proof"} or not isinstance(body["proof"], str)
                    or not hmac.compare_digest(body["proof"].encode("ascii", "replace"), expected.encode("ascii"))):
                raise hetzner.ApiError(403, "forbidden", "Registration proof is invalid.")
            with self._persist_lock:
                if self.status != AWAITING or self.failure is not None:
                    raise hetzner.ApiError(409, "conflict", "The emulator is not awaiting registration.")
                self.status = READY
            self.persist()
            self.set_status(READY)
            self.registered.set()
            return 200, self.report()
        if path == CONTROL + "/lima-config" and method == "POST" and not query:
            return self.lima_config(handler._body())
        raise hetzner.unsupported()

    def lima_config(self, body):
        """Apply the scenario's forwarded test CA/resolver to VMs this service creates later."""
        run = getattr(self.server.simulator.driver, "run", None) if self.driver_name == "lima" else None
        if (run is None or not isinstance(body, dict) or set(body) != {"proof", "sequence", "test_ca", "test_resolver"}
                or type(body["sequence"]) is not int or not isinstance(body["proof"], str)):
            raise hetzner.invalid()
        expected = proof(self.secret, "lima-config", self.run_id, self.instance_id, body["sequence"],
                         lima_config_digest(body))
        if not hmac.compare_digest(body["proof"].encode("ascii", "replace"), expected.encode("ascii")):
            raise hetzner.ApiError(403, "forbidden", "Configuration proof is invalid.")
        with self._persist_lock:
            if not self.serving() or body["sequence"] <= self.config_sequence:
                raise hetzner.ApiError(409, "conflict", "Configuration is stale or the emulator is not ready.")
            self.config_sequence = body["sequence"]
        try:
            _apply_lima_config(run, body)
        except Exception:
            raise hetzner.invalid()
        log("applied lima configuration {}".format(body["sequence"]))
        return 200, {"sequence": body["sequence"]}


class SupervisedHandler(hetzner.Handler):
    def _dispatch(self):
        service = self.server.service
        if not self._authorized():
            raise hetzner.ApiError(401, "unauthorized", "Synthetic bearer required.")
        parsed = urlsplit(self.path)
        if parsed.path == CONTROL or parsed.path.startswith(CONTROL + "/"):
            try:
                query = dict(parse_qsl(parsed.query, keep_blank_values=True, strict_parsing=bool(parsed.query),
                                       max_num_fields=4))
            except ValueError:
                raise hetzner.invalid()
            return service.control(self, self.command, parsed.path, query)
        if not service.serving():
            raise hetzner.ApiError(503, "unavailable", "Supervised emulator is not ready.")
        try:
            result = super()._dispatch()
        finally:
            service.persist()
        return result


class SupervisedServer(hetzner.LoopbackServer):
    def __init__(self, service: Service, driver):
        self.service = service

        def runner(job):
            def wrapped():
                try:
                    job()
                finally:
                    try:
                        service.persist()
                    except hetzner.ApiError:
                        pass
            return hetzner._start_thread(wrapped)

        super().__init__("127.0.0.1", 0, driver, handler=SupervisedHandler, create_runner=runner)


def log(message: str) -> None:
    sys.stderr.write("{} {}\n".format(time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), message))
    sys.stderr.flush()


def run(args) -> int:
    directory = os.path.abspath(args.state_dir)
    check_private_dir(directory)
    lock_fd = os.open(os.path.join(directory, LOCK), os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    info = os.fstat(lock_fd)
    if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
        log("lock file is not private")
        return 3
    try:
        fcntl.flock(lock_fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        log("another emulator holds this run's lock")
        return 3
    if any(os.path.lexists(os.path.join(directory, name)) for name in (IDENTITY, STATE, LOST)):
        # Never start over existing state: that would present an empty simulator.
        log("emulator state already exists; refusing to start")
        return 4
    try:
        secret = bytes.fromhex(read_private(os.path.join(directory, SECRET)).decode("ascii").strip())
    except (PrivateFileError, ValueError):
        log("secret is missing or not private")
        return 3
    if len(secret) < 32:
        log("secret is too short")
        return 3

    service = Service(directory, args.run_id, args.instance_id, secret, args.driver)
    for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(sig, lambda *_: service.stop.set())
    try:
        driver = DRIVERS[args.driver](directory, args.run_id)
    except Exception as error:
        log("driver attach failed: {}".format(type(error).__name__))
        return 5
    server = SupervisedServer(service, driver)
    service.server = server
    service.url = "http://127.0.0.1:{}/v1/".format(server.server_address[1])
    thread = threading.Thread(target=server.serve_forever, name="vps-sim-supervised-emulator", daemon=False)
    thread.start()
    service.set_status(AWAITING)
    deadline = time.monotonic() + args.registration_timeout
    while not service.stop.is_set():
        if service.registered.is_set():
            service.stop.wait(1.0)
        elif time.monotonic() >= deadline:
            break
        else:
            service.registered.wait(0.2)
    registered = service.registered.is_set()
    if registered and service.status == READY:
        service.status = "stopping"
    server.shutdown()
    server.server_close()  # waits for in-flight driver work
    thread.join()
    if not registered:
        service.set_status("abandoned")
        return 0
    try:
        service.persist()
    except hetzner.ApiError:
        pass
    service.set_status(STOPPED_UNSETTLED if service.unsettled() else STOPPED)
    return 0


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Supervised run-owned Hetzner emulator (internal).")
    parser.add_argument("--state-dir", required=True)
    parser.add_argument("--run-id", required=True)
    parser.add_argument("--instance-id", required=True)
    parser.add_argument("--driver", choices=sorted(DRIVERS), required=True)
    parser.add_argument("--registration-timeout", type=float, default=REGISTRATION_TIMEOUT)
    parser.add_argument("--detach", action="store_true")
    args = parser.parse_args(argv)
    if (not RUN_ID.fullmatch(args.run_id) or not INSTANCE_ID.fullmatch(args.instance_id)
            or not 0 < args.registration_timeout <= 300):
        parser.error("invalid run id, instance id or registration timeout")
    if args.detach:
        if os.fork():
            os._exit(0)
        os.setsid()
    os.umask(0o077)
    try:
        return run(args)
    except PrivateFileError as error:
        log("refusing to start: {}".format(error))
        return 3


if __name__ == "__main__":
    raise SystemExit(main())
