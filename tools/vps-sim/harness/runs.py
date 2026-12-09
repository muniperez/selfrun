# SPDX-License-Identifier: MPL-2.0
"""Per-run isolation: run IDs, protected output, manifest and scoped teardown.

A run owns exactly the resources recorded in its manifest. `down` never looks
up resources by name pattern outside the run's own LIMA_HOME and never removes
anything that the manifest does not list.
"""

import contextlib
import fcntl
import json
import os
import plistlib
import re
import secrets
import shutil
import signal
import stat
import threading
import time
from dataclasses import dataclass
from typing import Callable, Dict, List, Mapping, Optional

from . import sockets
from .checkout import Checkout, require_ignored
from .sanitize import RunLog
from .system import Host

SCHEMA = 1
RUN_ID = re.compile(r"^[0-9a-f]{6}$")
SLOT = re.compile(r"^[a-z0-9]{1,2}$")
LIMA_NAME = re.compile(r"^[a-z0-9][a-z0-9-]{0,15}$")
SLOT_ALPHABET = "abcdefghijklmnopqrstuvwxyz0123456789"
RUNS_RELATIVE = "vps-sim"
MANIFEST = "manifest.json"
LOG = "harness.log"
GUEST_LOCK = ".guest-operation.lock"
MANIFEST_LOCK = ".manifest.lock"
GUEST_JOURNAL = "guest-operation.json"
GUEST_ARCHIVE = "guest-operations"
GUEST_OPERATIONS = frozenset(("backup", "verify-backup", "restore", "restore-confirm", "upgrade", "transfer"))
# Operations that may deliberately end fenced, mapped to the guest operation whose clear receipt
# (produced under the held operation's own ID) reconciles them.
HOLDABLE = {"restore": "restore-confirm", "transfer": "release"}
# A failed upgrade left fenced is recovered by the documented rollback: the previous release's
# `restore` then `restore-confirm`, run under the failed upgrade's own ID. Its clear receipt
# reconciles the upgrade only with an explicit `accept_failed`.
RECOVERS = {"upgrade": "restore-confirm"}
# Operations that may atomically continue a held fenced guard of the listed operations.
CONTINUES = {"restore-confirm": frozenset(("restore",)), "restore": frozenset(("transfer",))}
GUEST_OBSERVATIONS = frozenset(("returned-success", "failed", "fenced", "timeout", "interrupted", "disconnected",
                                "unconfirmed", "receipt-rejected"))
GUEST_RECEIPT_KEYS = frozenset(("schema", "operation_id", "operation", "state", "outcome", "maintenance"))
TOKEN = re.compile(r"^[0-9a-f]{32}$")
RETIREMENT_KEYS = frozenset(("schema", "harness_run_id", "driver_run_id", "generation", "evidence", "receipt",
                             "retired_at"))


class RunError(Exception):
    pass


class GuestOperationUnresolved(RunError):
    """The guarded guest operation has no verified safe outcome; its guard is retained."""


def validate_run_id(run_id: str) -> str:
    if not isinstance(run_id, str) or not RUN_ID.match(run_id):
        raise RunError("invalid run id (expected 6 lowercase hex characters)")
    return run_id


def _identity(path: str) -> Dict[str, int]:
    info = os.lstat(path)
    return {"dev": info.st_dev, "ino": info.st_ino}


def _write_private(path: str, data: str) -> None:
    tmp = "{}.tmp-{}".format(path, secrets.token_hex(4))
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            os.fchmod(handle.fileno(), 0o600)
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp, path)
    except BaseException:
        if os.path.lexists(tmp):
            os.unlink(tmp)
        raise


def child_env(base: Mapping[str, str], manifest: Mapping) -> Dict[str, str]:
    """Environment for processes the harness spawns; host config is untouched."""
    env = dict(base)
    env["LIMA_HOME"] = manifest["lima_home"]["path"]
    openssl_dir = manifest.get("openssl_dir")
    if openssl_dir:
        parts = [p for p in env.get("PATH", "").split(os.pathsep) if p and p != openssl_dir]
        env["PATH"] = os.pathsep.join([openssl_dir] + parts)
    return env


@dataclass
class TeardownResult:
    removed: List[str]
    failures: List[str]

    @property
    def ok(self) -> bool:
        return not self.failures


def _observation_for(error: BaseException) -> str:
    if isinstance(error, (KeyboardInterrupt, SystemExit, GeneratorExit)):
        return "interrupted"
    if isinstance(error, TimeoutError) or "Timeout" in type(error).__name__:
        return "timeout"
    if isinstance(error, (ConnectionError, EOFError)):
        return "disconnected"
    return "failed"


class GuestOperation:
    """Handle yielded by `guest_operation`; the guard is already durable when it exists.

    Pass `operation_id` to the guest-side wrapper. After the remote command returns,
    read that wrapper's completion receipt from the guest and call `confirm(receipt)`.
    Leaving the `with` block normally after a safe `confirm` clears the guard. Any
    exception (timeout, interrupt, lost SSH, failure), a failed or fenced receipt, or
    leaving without `confirm` retains the guard and the run's collaborators.

    A restore deliberately ends fenced (awaiting `restore-confirm`), as does a
    `transfer --keep-fenced` (awaiting a different-release restore). Such a guest receipt
    (`outcome` "succeeded", `maintenance` "fenced") is accepted only by `hold_fenced`,
    which keeps the guard and lets exactly one continuation (see `CONTINUES`) replace it
    via `guest_operation(..., follows=held_operation_id)`; only a clear guest receipt
    resolves the guard."""

    def __init__(self, store: "RunStore", run_id: str, operation: str, operation_id: str):
        self.store = store
        self.run_id = run_id
        self.operation = operation
        self.operation_id = operation_id
        self._receipt: Optional[Dict] = None
        self._held = False

    def confirm(self, receipt: Mapping) -> None:
        """Accept the guest's completion receipt; raises and retains the guard unless it is safe."""
        try:
            verdict = self.store.check_guest_receipt(receipt, self.operation_id, self.operation)
        except RunError:
            with contextlib.suppress(Exception):
                self.store.observe_guest_operation(self.run_id, self.operation_id, "receipt-rejected")
            raise GuestOperationUnresolved("guest {} receipt was rejected; the guard is retained".format(
                self.operation))
        if verdict != "safe":
            with contextlib.suppress(Exception):
                self.store.observe_guest_operation(self.run_id, self.operation_id, verdict)
            raise GuestOperationUnresolved("guest {} reported {}; the guard is retained".format(
                self.operation, verdict))
        self._receipt = dict(receipt)

    def hold_fenced(self, receipt: Mapping) -> None:
        """Accept a holdable operation's succeeded-but-fenced guest receipt and retain the guard
        for its continuation; raises (guard retained) for anything else."""
        if self.operation not in HOLDABLE:
            raise GuestOperationUnresolved("only a restore or transfer may be held fenced; the guard is retained")
        try:
            self.store.hold_guest_fenced(self.run_id, self.operation_id, receipt)
        except GuestOperationUnresolved:
            raise
        except RunError:
            with contextlib.suppress(Exception):
                self.store.observe_guest_operation(self.run_id, self.operation_id, "receipt-rejected")
            raise GuestOperationUnresolved("guest {} receipt was rejected; the guard is retained".format(
                self.operation))
        self._held = True

    def _finish(self) -> None:
        if self._held:
            return
        if self._receipt is None:
            with contextlib.suppress(Exception):
                self.store.observe_guest_operation(self.run_id, self.operation_id, "unconfirmed")
            raise GuestOperationUnresolved("guest {} returned without a verified completion receipt; "
                                           "the guard is retained".format(self.operation))
        self.store.complete_guest_operation(self.run_id, self.operation_id, self._receipt)


class RunRecorder:
    """`RunContext.record`: records resources and exposes the run's store to components."""

    def __init__(self, store: "RunStore", manifest: Dict):
        self.store = store
        self.manifest = manifest

    @property
    def run_id(self) -> str:
        return self.manifest["run_id"]

    def __call__(self, resource: Dict) -> None:
        self.store.record(self.manifest, resource)

    def retire_lima_instance(self, name: str, generation: str) -> bool:
        return self.store.retire_lima_instance(self.manifest, name, generation)

    def guest_operation(self, operation: str, follows: Optional[str] = None):
        return self.store.guest_operation(self.run_id, operation, follows=follows)


def guest_operation(run, operation: str, follows: Optional[str] = None):
    """`with guest_operation(context, "restore") as op:` for a harness `RunContext` (or its recorder).

    Fails if the context was not created by the harness, so no guest maintenance can run
    unguarded."""
    recorder = getattr(run, "record", run)
    if not isinstance(recorder, RunRecorder) or getattr(run, "run_id", recorder.run_id) != recorder.run_id:
        raise RunError("guest maintenance needs a harness-owned run context")
    return recorder.guest_operation(operation, follows=follows)


class RunStore:
    def __init__(self, host: Host, checkout: Checkout, log: Optional[RunLog] = None,
                 clock: Callable[[], float] = time.time, sleep: Callable[[float], None] = time.sleep):
        self.host = host
        self.checkout = checkout
        self.log = log or RunLog()
        self.clock = clock
        self.sleep = sleep
        self._guest_locks = threading.local()

    @property
    def runs_root(self) -> str:
        return os.path.join(self.checkout.artifacts, RUNS_RELATIVE)

    def run_dir(self, run_id: str) -> str:
        return os.path.join(self.runs_root, validate_run_id(run_id))

    def manifest_path(self, run_id: str) -> str:
        return os.path.join(self.run_dir(run_id), MANIFEST)

    # -- creation -------------------------------------------------------

    def create(self, facts: Mapping[str, str]) -> Dict:
        require_ignored(self.host, self.checkout, os.path.relpath(self.runs_root, self.checkout.root))
        os.makedirs(self.runs_root, mode=0o700, exist_ok=True)
        run_id, run_dir = self._allocate_run_dir()
        manifest = {
            "schema": SCHEMA,
            "run_id": run_id,
            "created_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(self.clock())),
            "checkout": self.checkout.root,
            "run_dir": dict(path=run_dir, **_identity(run_dir)),
            "lima_home": None,
            "network": sockets.NETWORK_NAME,
            "python": facts.get("python"),
            "openssl_dir": facts.get("openssl_dir"),
            "limactl": facts.get("limactl"),
            "resources": [],
            "state": "creating",
        }
        _write_private(self.manifest_path(run_id), json.dumps(manifest, indent=2, sort_keys=True) + "\n")
        with self._manifest_lock(run_id):
            try:
                home = self._allocate_lima_home(run_id)
            except Exception:
                manifest["state"] = "failed"
                self._save_locked(manifest)
                raise
            manifest["lima_home"] = dict(path=home, **_identity(home))
            manifest["resources"].append({"kind": "directory", "role": "lima-home", "path": home,
                                          **_identity(home), "state": "present"})
            manifest["state"] = "isolated"
            self._save_locked(manifest)
        return manifest

    def _allocate_run_dir(self):
        for _ in range(32):
            run_id = secrets.token_hex(3)
            path = self.run_dir(run_id)
            try:
                os.mkdir(path, 0o700)
            except FileExistsError:
                continue
            os.chmod(path, 0o700)
            return run_id, path
        raise RunError("could not allocate a unique run id")

    def _allocate_lima_home(self, run_id: str) -> str:
        require_ignored(self.host, self.checkout, os.path.join(".local", "artifacts", "x"))
        _, planned = sockets.planned_socket_paths(self.checkout.artifacts)
        if any(not p.ok for p in planned):
            raise RunError("LIMA_HOME socket paths exceed the socket path limit; run `vps-sim doctor`")
        candidates = list(SLOT_ALPHABET)
        secrets.SystemRandom().shuffle(candidates)
        for slot in candidates:
            path = os.path.join(self.checkout.artifacts, slot)
            try:
                os.mkdir(path, 0o700)
            except FileExistsError:
                continue
            os.chmod(path, 0o700)
            self.log("run {}: LIMA_HOME {}".format(run_id, path), echo=False)
            return path
        raise RunError("no free one-character LIMA_HOME slot under {}".format(self.checkout.artifacts))

    # -- manifest -------------------------------------------------------

    def _save_locked(self, manifest: Mapping) -> None:
        if (manifest["run_id"], MANIFEST_LOCK) not in getattr(self._guest_locks, "held", set()):
            raise RunError("manifest write requires the run's manifest lock")
        _write_private(self.manifest_path(manifest["run_id"]), json.dumps(manifest, indent=2, sort_keys=True) + "\n")
        fd = os.open(self._verify_run_dir(manifest), os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)

    def load(self, run_id: str) -> Dict:
        path = self.manifest_path(run_id)
        try:
            fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
        except FileNotFoundError:
            raise RunError("no manifest for run {}".format(run_id))
        except OSError as error:
            raise RunError("manifest for run {} is unavailable".format(run_id)) from error
        try:
            with os.fdopen(fd, "r", encoding="utf-8") as handle:
                info = os.fstat(handle.fileno())
                if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
                        or info.st_mode & 0o077 or info.st_nlink != 1 or info.st_size > 2 * 1024 * 1024):
                    raise RunError("manifest for run {} is not private and owned".format(run_id))

                def unique(pairs):
                    result = {}
                    for key, value in pairs:
                        if key in result:
                            raise ValueError("duplicate property")
                        result[key] = value
                    return result

                manifest = json.load(handle, object_pairs_hook=unique)
        except (ValueError, UnicodeError) as error:
            raise RunError("manifest for run {} is invalid".format(run_id)) from error
        if not isinstance(manifest, dict):
            raise RunError("manifest for run {} is invalid".format(run_id))
        if manifest.get("schema") != SCHEMA or manifest.get("run_id") != run_id:
            raise RunError("manifest for run {} is invalid".format(run_id))
        if manifest.get("checkout") != self.checkout.root:
            raise RunError("run {} belongs to another checkout".format(run_id))
        if (manifest.get("state") not in ("creating", "isolated", "failed", "teardown-incomplete", "down")
                or not isinstance(manifest.get("run_dir"), dict)
                or not isinstance(manifest.get("resources"), list)
                or any(not isinstance(item, dict) or item.get("state") not in ("present", "removing", "removed")
                       for item in manifest["resources"])):
            raise RunError("manifest for run {} is invalid".format(run_id))
        return manifest

    def list_runs(self) -> List[Dict]:
        if not os.path.isdir(self.runs_root):
            return []
        runs = []
        for name in sorted(os.listdir(self.runs_root)):
            if RUN_ID.match(name):
                try:
                    runs.append(self.load(name))
                except (RunError, ValueError, OSError):
                    continue
        return runs

    def record(self, manifest: Dict, resource: Dict) -> None:
        """Record an owned resource before (or atomically with) creating it."""
        run_id = manifest["run_id"]
        with self._manifest_lock(run_id):
            current = self.load(run_id)
            if (current.get("run_dir") != manifest.get("run_dir")
                    or current.get("lima_home") != manifest.get("lima_home")
                    or not self._available_locked(current)):
                raise RunError("run changed or is not available for recording resources")
            self._record_locked(current, resource)
            self._save_locked(current)
            # Existing in-process callers retain a snapshot for path/identity checks.
            manifest["resources"] = current["resources"]

    def recorder(self, manifest: Dict) -> "RunRecorder":
        """The `RunContext.record` callable, with the driver's retirement and guest-operation entry points."""
        return RunRecorder(self, manifest)

    def _available_locked(self, manifest: Mapping) -> bool:
        """An isolated run whose only non-present resources are receipted mid-run retirements."""
        return manifest.get("state") == "isolated" and all(
            item.get("state") == "present" or self._retired(manifest, item) for item in manifest["resources"])

    def _retired(self, manifest: Mapping, item: Mapping) -> bool:
        receipt = item.get("retirement")
        return (item.get("kind") == "lima-instance" and item.get("state") == "removed"
                and isinstance(receipt, dict) and set(receipt) == RETIREMENT_KEYS and receipt["schema"] == 1
                and receipt["harness_run_id"] == manifest["run_id"]
                and receipt["evidence"] == "lima-instance-verified-absent"
                and isinstance(item.get("generation"), str) and TOKEN.match(item["generation"])
                and receipt["generation"] == item["generation"]
                and isinstance(receipt["driver_run_id"], str) and TOKEN.match(receipt["driver_run_id"])
                and isinstance(receipt["receipt"], str) and TOKEN.match(receipt["receipt"]))

    def _driver_owner(self, manifest: Mapping) -> Dict:
        home = self._verify_lima_home(manifest)
        owner = self._read_private_json(os.path.join(home, ".owner.json"))
        if (owner.get("manager") != "harness" or owner.get("harness_run_id") != manifest["run_id"]
                or owner.get("network") != manifest.get("network")
                or not TOKEN.match(str(owner.get("run_id", "")))):
            raise RunError("Lima driver ownership does not match the manifest")
        return owner

    def _driver_instance_state(self, manifest: Mapping, owner: Mapping, name: str) -> Dict:
        home = self._verify_lima_home(manifest)
        state = os.path.join(home, ".s", name)
        info = os.lstat(state)
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise RunError("Lima instance state is not private and owned")
        metadata = self._read_private_json(os.path.join(state, "instance.json"))
        if metadata.get("run_id") != owner["run_id"] or metadata.get("instance") != name:
            raise RunError("Lima instance ownership does not match the run")
        return metadata

    def _require_driver_lock_held(self, manifest: Mapping) -> None:
        """The driver verifies and mutates instances only under its `.lock`; require that it is held."""
        path = os.path.join(self._verify_lima_home(manifest), ".lock")
        try:
            fd = os.open(path, os.O_RDWR | os.O_NOFOLLOW)
        except OSError as error:
            raise RunError("Cannot safely open the Lima driver lock") from error
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise RunError("Lima driver lock is not private and owned")
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                return
            fcntl.flock(fd, fcntl.LOCK_UN)
            raise RunError("Lima instance retirement requires the driver's lock")
        finally:
            os.close(fd)

    def retire_lima_instance(self, manifest: Dict, name: str, generation: str) -> bool:
        """Atomically retire one Lima instance generation after the driver verified it is gone.

        Called by the driver under its `.lock` after `limactl delete` and after verifying
        that neither the instance directory nor Lima's inventory has the instance. The
        store independently requires the run-bound driver ownership, the driver's
        `deleted` mark for this exact generation, an absent instance directory and no
        unresolved Lima operation. Only then, in one manifest transaction, the record
        becomes `removed` with a retirement receipt that a later same-name reservation
        must present. Returns False when no present record has this generation."""
        if not isinstance(name, str) or not LIMA_NAME.match(name) or not isinstance(generation, str) \
                or not TOKEN.match(generation):
            raise RunError("invalid Lima instance retirement")
        run_id = manifest["run_id"]
        with self._manifest_lock(run_id):
            current = self.load(run_id)
            if (current.get("run_dir") != manifest.get("run_dir")
                    or current.get("lima_home") != manifest.get("lima_home")):
                raise RunError("run changed while retiring resources")
            same = [item for item in current["resources"] if item.get("kind") == "lima-instance"
                    and item.get("name") == name and item.get("state") == "present"]
            targets = [item for item in same if item.get("generation") == generation]
            if not targets:
                return False
            if not self._available_locked(current):
                raise RunError("run is not available for retiring resources")
            if len(same) != 1:
                raise RunError("Lima instance name has more than one active record")
            try:
                home = self._verify_lima_home(current)
                owner = self._driver_owner(current)
                self._require_driver_lock_held(current)
                if os.path.lexists(os.path.join(home, ".operation.json")):
                    raise RunError("A Lima operation has an unresolved outcome; reconcile it first")
                if os.path.lexists(os.path.join(home, name)):
                    raise RunError("Lima instance directory still exists")
                metadata = self._driver_instance_state(current, owner, name)
            except OSError as error:
                raise RunError("Lima instance deletion cannot be verified") from error
            if metadata.get("generation") != generation or metadata.get("deleted") is not True:
                raise RunError("the driver has not verified this instance generation as deleted")
            targets[0]["state"] = "removed"
            targets[0]["retirement"] = {
                "schema": 1, "harness_run_id": run_id, "driver_run_id": owner["run_id"],
                "generation": generation, "evidence": "lima-instance-verified-absent",
                "receipt": secrets.token_hex(16),
                "retired_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(self.clock())),
            }
            self._save_locked(current)
            manifest["resources"] = current["resources"]
            return True

    def _check_instance_reuse(self, manifest: Mapping, resource: Mapping, prior: List[Mapping]) -> None:
        """A same-name reservation needs a receipted retirement of every prior generation."""
        generation = resource.get("generation")
        if not isinstance(generation, str) or not TOKEN.match(generation):
            raise RunError("resource is already recorded")
        if any(not self._retired(manifest, item) for item in prior):
            raise RunError("resource is already recorded")
        if any(item.get("generation") == generation for item in manifest["resources"]
               if item.get("kind") == "lima-instance"):
            raise RunError("Lima instance generation is already recorded")
        owner = self._driver_owner(manifest)
        if any(item["retirement"]["driver_run_id"] != owner["run_id"] for item in prior):
            raise RunError("a prior Lima instance generation was retired by another driver")
        self._require_driver_lock_held(manifest)
        home = self._verify_lima_home(manifest)
        if os.path.lexists(os.path.join(home, resource["name"])):
            raise RunError("an unreserved Lima instance directory has this name")
        metadata = self._driver_instance_state(manifest, owner, resource["name"])
        if metadata.get("generation") != generation or metadata.get("phase") != "allocating" \
                or metadata.get("deleted") is not None:
            raise RunError("the driver did not allocate this Lima instance generation")

    def _record_locked(self, manifest: Dict, resource: Dict) -> None:
        kind = resource.get("kind")
        if kind in ("lima-instance", "lima-network") and not LIMA_NAME.match(resource.get("name", "")):
            raise RunError("unsafe Lima resource name")
        if set(resource) & {"state", "retirement"}:
            raise RunError("resource state is owned by the run store")
        if kind == "lima-instance" and "generation" in resource and not (
                isinstance(resource["generation"], str) and TOKEN.match(resource["generation"])):
            raise RunError("invalid Lima instance generation")
        if kind == "process" and not (isinstance(resource.get("pid"), int) and resource["pid"] > 1
                                      and isinstance(resource.get("fingerprint"), str) and resource["fingerprint"]):
            raise RunError("invalid process resource")
        if kind == "disk-image" and not self._disk_image_paths_ok(manifest, resource):
            raise RunError("disk image paths must be inside the run directory")
        if kind == "guest-endpoint":
            instance, role, url = resource.get("instance"), resource.get("role"), resource.get("url")
            if (not isinstance(instance, str) or not LIMA_NAME.fullmatch(instance)
                    or not isinstance(role, str) or not re.fullmatch(r"[a-z0-9-]{1,32}", role)
                    or not isinstance(url, str) or not url or any(ord(char) < 32 for char in url)):
                raise RunError("guest endpoint needs a safe Lima instance, role and URL")
        if kind not in ("lima-instance", "lima-network", "process", "directory", "disk-image", "guest-endpoint"):
            raise RunError("unknown resource kind")
        identity = {"lima-instance": ("name",), "lima-network": ("name",), "process": ("pid",),
                    "directory": ("path",), "disk-image": ("image",), "guest-endpoint": ("instance", "role")}[kind]
        prior = [item for item in manifest["resources"]
                 if item.get("kind") == kind and all(item.get(key) == resource.get(key) for key in identity)]
        if prior:
            if kind != "lima-instance":
                raise RunError("resource is already recorded")
            try:
                self._check_instance_reuse(manifest, resource, prior)
            except OSError as error:
                raise RunError("Lima instance reuse cannot be verified") from error
        manifest["resources"].append(dict(resource, state="present"))

    # -- teardown -------------------------------------------------------

    def _verify_run_dir(self, manifest: Mapping) -> str:
        record = manifest.get("run_dir") or {}
        path = record.get("path", "")
        if path != self.run_dir(manifest["run_id"]):
            raise RunError("recorded run directory is unexpected")
        try:
            info = os.lstat(path)
        except OSError as error:
            raise RunError("run directory is unavailable") from error
        if (not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077
                or (info.st_dev, info.st_ino) != (record.get("dev"), record.get("ino"))):
            raise RunError("run directory identity or permissions changed")
        return path

    @contextlib.contextmanager
    def _run_lock(self, run_id: str, name: str, *, blocking: bool):
        run_id = validate_run_id(run_id)
        held = getattr(self._guest_locks, "held", None)
        if held is None:
            held = self._guest_locks.held = set()
        key = (run_id, name)
        if key in held:
            yield
            return
        if name == GUEST_LOCK and (run_id, MANIFEST_LOCK) in held:
            raise RunError("guest-operation lock must precede the manifest lock")
        manifest = self.load(run_id)
        directory = self._verify_run_dir(manifest)
        path = os.path.join(directory, name)
        try:
            fd = os.open(path, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
        except OSError as error:
            raise RunError("cannot safely open the run lock") from error
        locked = False
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077 or info.st_nlink != 1:
                raise RunError("run lock is not private and owned")
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | (0 if blocking else fcntl.LOCK_NB))
                locked = True
            except BlockingIOError as error:
                raise RunError("a guest-operation or teardown is in progress") from error
            current = self.load(run_id)
            self._verify_run_dir(current)
            link = os.lstat(path)
            if ((link.st_dev, link.st_ino) != (info.st_dev, info.st_ino)
                    or current.get("run_dir") != manifest.get("run_dir")):
                raise RunError("run lock or run identity changed")
            held.add(key)
            try:
                yield
            finally:
                held.remove(key)
        except OSError as error:
            raise RunError("run lock or run identity is unavailable") from error
        finally:
            if locked:
                fcntl.flock(fd, fcntl.LOCK_UN)
            os.close(fd)

    def _guest_lock(self, run_id: str, *, blocking: bool = False):
        return self._run_lock(run_id, GUEST_LOCK, blocking=blocking)

    def _manifest_lock(self, run_id: str):
        return self._run_lock(run_id, MANIFEST_LOCK, blocking=True)

    def _guest_journal_path(self, run_id: str) -> str:
        return os.path.join(self._verify_run_dir(self.load(run_id)), GUEST_JOURNAL)

    @staticmethod
    def _fsync_directory(path: str) -> None:
        directory_fd = os.open(path, os.O_RDONLY)
        try:
            os.fsync(directory_fd)
        finally:
            os.close(directory_fd)

    def record_guest_intent(self, run_id: str, operation: str, follows: Optional[str] = None) -> str:
        """Durably write the guard for one guest operation before anything runs remotely.

        Returns the operation ID that the guest-side wrapper must echo in its completion
        receipt. Prefer `guest_operation`, which also records the local outcome. With
        `follows`, a continuation (`restore-confirm` after a restore, `restore` after a
        transfer) atomically replaces the held fenced guard of that operation ID (archived as
        "fenced-continued"); the run stays guarded throughout."""
        if operation not in GUEST_OPERATIONS:
            raise RunError("unsupported guarded guest operation")
        if follows is not None and operation not in CONTINUES:
            raise RunError("only restore-confirm or restore may continue a guest operation")
        with self._guest_lock(run_id):
            if not self._available_locked(self.load(run_id)):
                raise RunError("run is not available for a guest operation")
            path = self._guest_journal_path(run_id)
            operation_id = secrets.token_hex(16)
            if follows is not None:
                if not TOKEN.match(str(follows)) or not os.path.lexists(path):
                    raise RunError("no held fenced operation to continue")
                held = self._read_guest_journal(run_id, follows)
                if held["operation"] not in CONTINUES[operation] or "fenced_receipt" not in held:
                    raise RunError("the guarded operation is not a held fenced {}".format(
                        " or ".join(sorted(CONTINUES[operation]))))
                self._archive_guest_locked(run_id, held, held["fenced_receipt"], "fenced-continued")
                payload = json.dumps({"schema": 1, "run_id": run_id, "operation_id": operation_id,
                                      "operation": operation, "observations": [],
                                      "follows": {"operation_id": follows, "operation": held["operation"],
                                                  "receipt": held["fenced_receipt"]}},
                                     sort_keys=True) + "\n"
                try:
                    _write_private(path, payload)
                    self._fsync_directory(os.path.dirname(path))
                except OSError as error:
                    raise RunError("guest-operation intent could not be durably recorded; retain the run") from error
                return operation_id
            payload = json.dumps({"schema": 1, "run_id": run_id, "operation_id": operation_id,
                                  "operation": operation, "observations": []}, sort_keys=True) + "\n"
            try:
                fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
            except OSError as error:
                raise RunError("guest-operation journal already exists or is inaccessible") from error
            try:
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    handle.write(payload)
                    handle.flush()
                    os.fsync(handle.fileno())
                self._fsync_directory(os.path.dirname(path))
            except OSError as error:
                raise RunError("guest-operation intent could not be durably recorded; retain the run") from error
            return operation_id

    def _read_guest_journal(self, run_id: str, operation_id: str) -> Dict:
        path = self._guest_journal_path(run_id)
        record = self._read_private_json(path)
        base = {"schema", "run_id", "operation_id", "operation", "observations"}
        extra = set(record) - base if isinstance(record, dict) else {None}
        if (not base <= set(record) or extra - {"fenced_receipt", "follows"}
                or ("fenced_receipt" in extra and (record.get("operation") not in HOLDABLE
                                                   or not self._held_fenced(record["fenced_receipt"],
                                                                            operation_id, record["operation"])))
                or ("follows" in extra and (record.get("operation") not in CONTINUES
                                            or not isinstance(record["follows"], dict)
                                            or not self._continues_held(record["operation"], record["follows"])))
                or record["schema"] != 1 or record["run_id"] != run_id or record["operation_id"] != operation_id
                or not isinstance(record["operation"], str) or record["operation"] not in GUEST_OPERATIONS
                or not isinstance(record["observations"], list)
                or any(not isinstance(value, str) or value not in GUEST_OBSERVATIONS
                       for value in record["observations"])
                or len(record["observations"]) >= 32):
            raise RunError("invalid or mismatched guest-operation journal")
        return record

    def observe_guest_operation(self, run_id: str, operation_id: str, observation: str) -> None:
        """Record only a non-secret local observation; it is never a guest completion receipt."""
        if not TOKEN.match(str(operation_id)) or observation not in GUEST_OBSERVATIONS:
            raise RunError("invalid guest-operation observation")
        with self._guest_lock(run_id, blocking=True):
            path = self._guest_journal_path(run_id)
            record = self._read_guest_journal(run_id, operation_id)
            record["observations"].append(observation)
            _write_private(path, json.dumps(record, sort_keys=True) + "\n")
            self._fsync_directory(os.path.dirname(path))

    @classmethod
    def _continues_held(cls, operation: str, follows: Mapping) -> bool:
        # Journals written before transfer holds existed name no operation: they follow a restore.
        held = follows.get("operation", "restore")
        return (set(follows) - {"operation"} == {"operation_id", "receipt"} and isinstance(held, str)
                and held in CONTINUES[operation] and cls._held_fenced(follows["receipt"], follows["operation_id"], held))

    @classmethod
    def _held_fenced(cls, receipt: object, operation_id: object, operation: str) -> bool:
        try:
            return (isinstance(operation_id, str) and bool(TOKEN.match(operation_id))
                    and cls.check_guest_receipt(receipt, operation_id, operation) == "fenced"
                    and receipt["outcome"] == "succeeded")
        except RunError:
            return False

    def hold_guest_fenced(self, run_id: str, operation_id: str, receipt: Mapping) -> None:
        """Record a holdable operation's succeeded-and-fenced guest receipt; the guard stays in place."""
        with self._guest_lock(run_id, blocking=True):
            record = self._read_guest_journal(run_id, operation_id)
            operation = record["operation"]
            if operation not in HOLDABLE or "fenced_receipt" in record:
                raise RunError("only an unheld restore or transfer may be held fenced")
            verdict = self.check_guest_receipt(receipt, operation_id, operation)
            if verdict != "fenced" or receipt["outcome"] != "succeeded":
                self._append_observation_locked(run_id, record, verdict)
                raise GuestOperationUnresolved("guest {} reported {}; the guard is retained".format(
                    operation, "failed" if receipt["outcome"] == "failed" else "an unfenced " + operation))
            record["fenced_receipt"] = dict(receipt)
            if len(record["observations"]) < 31:
                record["observations"].append("fenced")
            path = self._guest_journal_path(run_id)
            _write_private(path, json.dumps(record, sort_keys=True) + "\n")
            self._fsync_directory(os.path.dirname(path))

    @staticmethod
    def check_guest_receipt(receipt: object, operation_id: str, operation: str) -> str:
        """Validate a guest completion receipt for exactly this operation.

        Returns "safe" for a quiescent, successful operation with a clear maintenance
        fence, "failed" or "fenced" for a definite but unsafe outcome, and raises for
        anything else (wrong operation ID, unknown values, still running)."""
        if (not isinstance(receipt, dict) or set(receipt) != GUEST_RECEIPT_KEYS or receipt["schema"] != 1
                or receipt["operation_id"] != operation_id or receipt["operation"] != operation):
            raise RunError("guest completion receipt does not belong to this operation")
        if receipt["state"] != "completed":
            raise RunError("guest operation is not reported as completed and quiescent")
        if receipt["outcome"] not in ("succeeded", "failed") or receipt["maintenance"] not in ("clear", "fenced"):
            raise RunError("guest completion receipt has an unknown outcome")
        if receipt["maintenance"] == "fenced":
            return "fenced"
        return "safe" if receipt["outcome"] == "succeeded" else "failed"

    def _resolve_guest_locked(self, run_id: str, record: Mapping, receipt: Mapping, how: str) -> None:
        run_dir = self._archive_guest_locked(run_id, record, receipt, how)
        os.unlink(self._guest_journal_path(run_id))
        self._fsync_directory(run_dir)

    def _archive_guest_locked(self, run_id: str, record: Mapping, receipt: Mapping, how: str) -> str:
        run_dir = self._verify_run_dir(self.load(run_id))
        archive = os.path.join(run_dir, GUEST_ARCHIVE)
        try:
            os.mkdir(archive, 0o700)
        except FileExistsError:
            pass
        info = os.lstat(archive)
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise RunError("guest-operation archive is not private and owned")
        resolved = dict(record, resolution={"how": how, "receipt": dict(receipt), "resolved_at": time.strftime(
            "%Y-%m-%dT%H:%M:%SZ", time.gmtime(self.clock()))})
        _write_private(os.path.join(archive, record["operation_id"] + ".json"),
                       json.dumps(resolved, sort_keys=True) + "\n")
        self._fsync_directory(archive)
        return run_dir

    def complete_guest_operation(self, run_id: str, operation_id: str, receipt: Mapping) -> None:
        """Clear the guard only for a verified safe receipt; otherwise retain it and raise."""
        with self._guest_lock(run_id, blocking=True):
            record = self._read_guest_journal(run_id, operation_id)
            try:
                verdict = self.check_guest_receipt(receipt, operation_id, record["operation"])
            except RunError:
                self._append_observation_locked(run_id, record, "receipt-rejected")
                raise
            if verdict != "safe":
                self._append_observation_locked(run_id, record, verdict)
                raise GuestOperationUnresolved("guest {} reported {}; the guard is retained".format(
                    record["operation"], verdict))
            self._resolve_guest_locked(run_id, record, receipt, "completed")

    def _append_observation_locked(self, run_id: str, record: Dict, observation: str) -> None:
        if len(record["observations"]) >= 31:
            return
        record["observations"].append(observation)
        path = self._guest_journal_path(run_id)
        _write_private(path, json.dumps(record, sort_keys=True) + "\n")
        self._fsync_directory(os.path.dirname(path))

    def read_guest_receipt(self, path: str) -> Dict:
        """Load an operator-supplied receipt file: private, owned, small JSON object."""
        try:
            if os.lstat(path).st_size > 4096:
                raise RunError("guest completion receipt is too large")
        except OSError as error:
            raise RunError("guest completion receipt is unavailable") from error
        try:
            return self._read_private_json(path)
        except RunError as error:
            raise RunError("guest completion receipt must be a private, owned JSON file") from error

    def guest_operation_status(self, run_id: str) -> Optional[Dict]:
        """The unresolved guard (operation, ID and local observations), or None."""
        with self._guest_lock(run_id, blocking=True):
            path = self._guest_journal_path(run_id)
            if not os.path.lexists(path):
                return None
            record = self._read_private_json(path)
            if not TOKEN.match(str(record.get("operation_id", ""))):
                raise RunError("invalid guest-operation journal")
            return self._read_guest_journal(run_id, record["operation_id"])

    def reconcile_guest_operation(self, run_id: str, operation_id: str, receipt: Mapping,
                                  accept_failed: bool = False) -> None:
        """Operator reconciliation of an uncertain operation from its guest completion receipt.

        The receipt must name this exact operation ID, report the operation completed and
        quiescent, and report the maintenance fence clear. A definite failed outcome is
        cleared only with `accept_failed`. A fenced or still-running operation is never
        cleared; local timeouts, lost SSH or absent processes are not accepted as proof.
        A held fenced restore is cleared only by a clear `restore-confirm` receipt, and a held
        fenced transfer only by a clear `release` receipt, that the guest wrapper produced
        under the held operation's own ID. A restore or transfer interrupted before its fenced
        receipt was held accepts the same settling receipt, since a successful restore (or
        `transfer --keep-fenced`) always ends fenced and cannot itself produce a clear receipt.
        A failed upgrade is reconciled by a clear `restore-confirm` receipt of its documented
        rollback under the upgrade's own ID, only with `accept_failed`."""
        with self._guest_lock(run_id, blocking=True):
            record = self._read_guest_journal(run_id, operation_id)
            operation = record["operation"]
            settling = receipt.get("operation") if isinstance(receipt, Mapping) else None
            if "fenced_receipt" in record or (operation in HOLDABLE and settling == HOLDABLE[operation]):
                operation = HOLDABLE[operation]
            elif operation in RECOVERS and settling == RECOVERS[operation]:
                if not accept_failed:
                    raise GuestOperationUnresolved("guest {} failed; reconciling it from its rollback's {} "
                                                   "receipt needs --accept-failed".format(operation, settling))
                operation = settling
            verdict = self.check_guest_receipt(receipt, operation_id, operation)
            if verdict == "fenced" or (verdict == "failed" and not accept_failed):
                raise GuestOperationUnresolved("guest {} reported {}; the guard is retained".format(
                    record["operation"], verdict))
            self._resolve_guest_locked(run_id, record, receipt, "reconciled")

    @contextlib.contextmanager
    def guest_operation(self, run_id: str, operation: str, follows: Optional[str] = None):
        """Guard one remote maintenance operation; see `GuestOperation`."""
        handle = GuestOperation(self, run_id, operation, self.record_guest_intent(run_id, operation, follows))
        try:
            yield handle
        except BaseException as error:
            if not isinstance(error, GuestOperationUnresolved):
                with contextlib.suppress(Exception):
                    self.observe_guest_operation(run_id, handle.operation_id, _observation_for(error))
            raise
        handle._finish()

    @contextlib.contextmanager
    def cleanup_guard(self, run_id: str):
        """Serialize cleanup with guest intents and fail closed on any journal."""
        with self._guest_lock(run_id):
            if os.path.lexists(self._guest_journal_path(run_id)):
                raise RunError("guest maintenance outcome is unresolved; retain the run and its collaborators")
            yield

    def teardown(self, run_id: str, purge: bool = False) -> TeardownResult:
        try:
            with self.cleanup_guard(run_id):
                manifest = self.load(run_id)
                # The supervised emulator may still record resources or drive Lima while it
                # finishes in-flight work, so it is stopped before the Lima and manifest locks.
                for resource in manifest["resources"]:
                    if (resource.get("kind") == "process" and resource.get("role") == "hetzner-emulator"
                            and resource.get("state") != "removed"):
                        self._stop_supervised_emulator(manifest, resource)
                with self._teardown_guard(manifest):
                    with self._manifest_lock(run_id):
                        current = self.load(run_id)
                        if current.get("lima_home") != manifest.get("lima_home"):
                            raise RunError("LIMA_HOME changed while starting teardown")
                        self._check_unresolved(current)
                        return self._teardown_owned(current, purge)
        except RunError as error:
            return TeardownResult([], [str(error)])

    @contextlib.contextmanager
    def _teardown_guard(self, manifest: Mapping):
        path = (manifest.get("lima_home") or {}).get("path", "")
        if not path or not os.path.lexists(path):
            yield
            return
        home = self._verify_lima_home(manifest)
        lock_path = os.path.join(home, ".lock")
        if not os.path.lexists(lock_path):
            if os.path.lexists(os.path.join(home, ".owner.json")) or os.path.lexists(os.path.join(home, ".s")):
                raise RunError("Lima driver lock is missing; reconcile the run")
            yield
            return
        try:
            fd = os.open(lock_path, os.O_RDWR | getattr(os, "O_NOFOLLOW", 0))
        except OSError as error:
            raise RunError("Cannot safely open the Lima driver lock") from error
        locked = False
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise RunError("Lima driver lock is not private and owned")
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                locked = True
            except BlockingIOError as error:
                raise RunError("A Lima operation is in progress; retry after it finishes") from error
            self._verify_lima_home(manifest)
            yield
        finally:
            if locked:
                fcntl.flock(fd, fcntl.LOCK_UN)
            os.close(fd)

    @staticmethod
    def _read_private_json(path: str) -> Dict:
        try:
            fd = os.open(path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
            with os.fdopen(fd, "r", encoding="utf-8") as handle:
                info = os.fstat(handle.fileno())
                if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                    raise ValueError()
                value = json.load(handle)
            if not isinstance(value, dict):
                raise ValueError()
            return value
        except (OSError, ValueError) as error:
            raise RunError("Invalid or unowned Lima operation metadata") from error

    def _check_unresolved(self, manifest: Mapping) -> None:
        if any(resource.get("state") == "removing" for resource in manifest["resources"]):
            raise RunError("A prior teardown operation has an unresolved outcome; reconcile it first")
        home = (manifest.get("lima_home") or {}).get("path", "")
        if not home or not os.path.lexists(home):
            if any(resource.get("kind") in ("lima-instance", "lima-network")
                   and resource.get("state") != "removed" for resource in manifest["resources"]):
                raise RunError("LIMA_HOME is missing; the Lima resource outcomes cannot be verified")
            return
        self._verify_lima_home(manifest)
        if os.path.lexists(os.path.join(home, ".operation.json")):
            raise RunError("A Lima operation has an unresolved outcome; reconcile it first")
        owner_path = os.path.join(home, ".owner.json")
        state_path = os.path.join(home, ".s")
        if not os.path.lexists(owner_path) and not os.path.lexists(state_path):
            return
        owner = self._read_private_json(owner_path)
        if (owner.get("manager") != "harness" or owner.get("harness_run_id") != manifest["run_id"]
                or owner.get("network") != manifest.get("network")
                or not re.fullmatch(r"[0-9a-f]{32}", str(owner.get("run_id", "")))):
            raise RunError("Lima driver ownership does not match the manifest")
        try:
            info = os.lstat(state_path)
            if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise ValueError()
            entries = list(os.scandir(state_path))
        except (OSError, ValueError) as error:
            raise RunError("Invalid Lima instance state directory") from error
        for entry in entries:
            if not entry.is_dir(follow_symlinks=False) or not re.fullmatch(r"(?:r|n[0-9a-f]{4})", entry.name):
                raise RunError("Unrecognized Lima instance state; reconcile the run")
            info = entry.stat(follow_symlinks=False)
            if info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise RunError("Lima instance state is not private and owned")
            metadata = self._read_private_json(os.path.join(entry.path, "instance.json"))
            if metadata.get("run_id") != owner["run_id"] or metadata.get("instance") != entry.name:
                raise RunError("Lima instance ownership does not match the run")
            phase = metadata.get("phase")
            instance_path = os.path.join(home, entry.name)
            if phase == "allocating" and not os.path.lexists(instance_path):
                continue
            records = [r for r in manifest["resources"] if r.get("kind") == "lima-instance"
                       and r.get("name") == entry.name]
            if records and all(r.get("state") == "removed" for r in records):
                if os.path.lexists(instance_path):
                    raise RunError("A removed Lima instance has reappeared; reconcile the run")
                continue
            if not records:
                raise RunError("An owned Lima instance is missing from the manifest")
            if phase != "running" or os.path.islink(instance_path) or not os.path.isdir(instance_path):
                raise RunError("A Lima instance outcome is unresolved; reconcile it first")

    def _teardown_owned(self, manifest: Dict, purge: bool) -> TeardownResult:
        result = TeardownResult([], [])
        env = child_env(self.host.environ(), manifest)
        order = {"process": 0, "lima-instance": 1, "guest-endpoint": 2, "lima-network": 3, "disk-image": 4,
                 "directory": 5}
        pending = [r for r in manifest["resources"] if r.get("state") != "removed"]
        for resource in sorted(pending, key=lambda r: order.get(r.get("kind"), 9)):
            if result.failures:
                break
            label = self._label(resource)
            try:
                if resource.get("kind") in ("process", "lima-instance", "lima-network", "disk-image"):
                    resource["state"] = "removing"
                    self._save_locked(manifest)
                self._remove(manifest, resource, env)
            except RunError as error:
                result.failures.append("{}: {}".format(label, error))
                continue
            resource["state"] = "removed"
            result.removed.append(label)
            self._save_locked(manifest)
        manifest["state"] = "down" if result.ok else "teardown-incomplete"
        self._save_locked(manifest)
        if result.ok and purge:
            self._remove_run_dir(manifest)
            result.removed.append("run directory")
        return result

    @staticmethod
    def _label(resource: Mapping) -> str:
        kind = resource.get("kind")
        if kind == "process":
            return "process {}".format(resource.get("pid"))
        if kind == "directory":
            return "directory {}".format(resource.get("role", ""))
        if kind == "disk-image":
            return "disk image {}".format(os.path.basename(resource.get("image", "")))
        if kind == "guest-endpoint":
            return "guest endpoint {} on {}".format(resource.get("role"), resource.get("instance"))
        return "{} {}".format(kind, resource.get("name"))

    def _remove(self, manifest: Mapping, resource: Mapping, env: Mapping[str, str]) -> None:
        kind = resource.get("kind")
        if kind == "process":
            self._stop_process(resource)
        elif kind == "lima-instance":
            self._delete_lima(manifest, env, resource, ["list", "--quiet"], ["delete", "--force"])
        elif kind == "lima-network":
            self._delete_lima(manifest, env, resource, ["network", "list", "--json"],
                              ["network", "delete", "--force"])
        elif kind == "disk-image":
            self._remove_disk_image(manifest, resource)
        elif kind == "directory":
            self._remove_directory(manifest, resource, env)
        elif kind == "guest-endpoint":
            instances = [r for r in manifest["resources"] if r.get("kind") == "lima-instance"
                         and r.get("name") == resource.get("instance")]
            if not instances or any(r.get("state") != "removed" for r in instances):
                raise RunError("its Lima instance is still present")
        else:
            raise RunError("unknown resource kind")

    def _verify_lima_home(self, manifest: Mapping) -> str:
        home = manifest.get("lima_home") or {}
        path = home.get("path", "")
        if os.path.dirname(path) != self.checkout.artifacts or not SLOT.match(os.path.basename(path)):
            raise RunError("recorded LIMA_HOME is outside this checkout's artifact root")
        try:
            info = os.lstat(path)
        except FileNotFoundError:
            raise RunError("recorded LIMA_HOME is missing")
        if stat.S_ISLNK(info.st_mode) or not stat.S_ISDIR(info.st_mode) or \
                (info.st_dev, info.st_ino) != (home.get("dev"), home.get("ino")):
            raise RunError("LIMA_HOME identity changed; refusing to touch it")
        return path

    def _limactl(self, manifest: Mapping) -> str:
        limactl = manifest.get("limactl") or self.host.which("limactl")
        if not limactl:
            raise RunError("limactl not found")
        return limactl

    def _lima_names(self, limactl: str, env: Mapping[str, str], list_args: List[str]) -> List[str]:
        listed = self.host.run([limactl, "--tty=false"] + list_args, env=env, timeout=60)
        if not listed.ok:
            raise RunError("could not list Lima resources in the run's LIMA_HOME")
        if "--json" in list_args:
            names = []
            for line in listed.stdout.splitlines():
                try:
                    names.append(json.loads(line).get("name"))
                except ValueError:
                    raise RunError("unexpected limactl output")
            return names
        return [line.strip() for line in listed.stdout.splitlines() if line.strip()]

    def _delete_lima(self, manifest, env, resource, list_args, delete_args) -> None:
        name = resource.get("name", "")
        if not LIMA_NAME.match(name):
            raise RunError("unsafe Lima resource name")
        if not os.path.lexists((manifest.get("lima_home") or {}).get("path", "")):
            return
        if env.get("LIMA_HOME") != self._verify_lima_home(manifest):
            raise RunError("LIMA_HOME mismatch")
        limactl = self._limactl(manifest)
        if name not in self._lima_names(limactl, env, list_args):
            return
        deleted = self.host.run([limactl, "--tty=false"] + delete_args + [name], env=env, timeout=300)
        if not deleted.ok or name in self._lima_names(limactl, env, list_args):
            raise RunError("limactl could not delete it")

    def process_fingerprint(self, pid: int) -> Optional[str]:
        """Start time plus command line, used to avoid signalling a reused PID."""
        result = self.host.run(["ps", "-o", "lstart=", "-o", "command=", "-p", str(pid)], timeout=10)
        text = result.stdout.strip()
        return text if result.ok and text else None

    SUPERVISED_STOP_TIMEOUT = 600.0

    def _stop_supervised_emulator(self, manifest: Mapping, resource: Mapping) -> None:
        """Stop the run's supervised emulator (#547) with a verified SIGTERM only.

        It may be finishing provider or Lima work, so it is never SIGKILLed: an unresolved
        guest operation, an unverifiable identity or a stop timeout leaves it running and
        fails teardown closed."""
        from types import SimpleNamespace
        from . import emulator_supervisor as supervisor
        run_id = manifest["run_id"]
        if os.path.lexists(self._guest_journal_path(run_id)):
            raise RunError("guest maintenance outcome is unresolved; the supervised emulator is retained")
        context = SimpleNamespace(run_id=run_id, run_dir=self._verify_run_dir(manifest))
        status = supervisor.inspect(context)
        state = status["status"]
        if state in (supervisor.service.STOPPED, supervisor.service.STOPPED_UNSETTLED):
            return
        try:
            if state == "ready":
                supervisor.attach(context).stop(timeout=self.SUPERVISED_STOP_TIMEOUT)
                return
            # Lost: the service failed closed or its process is gone. Stop a still-running,
            # verified service gracefully; an exited one needs nothing.
            state_dir = resource.get("state_dir")
            if state != "lost" or state_dir != os.path.join(context.run_dir, supervisor.service.DIRECTORY):
                raise RunError("supervised emulator is {}; retain the run".format(state))
            pid = resource.get("pid")
            if not supervisor._lock_held(state_dir):
                if isinstance(pid, int) and supervisor.fingerprint(pid) == resource.get("fingerprint"):
                    raise RunError("supervised emulator released its lock but is still running")
                return
            if not isinstance(pid, int) or supervisor.fingerprint(pid) != resource.get("fingerprint"):
                raise RunError("supervised emulator identity cannot be verified; retain the run")
            os.kill(pid, signal.SIGTERM)
            deadline = self.clock() + self.SUPERVISED_STOP_TIMEOUT
            while supervisor._lock_held(state_dir):
                if self.clock() >= deadline:
                    raise RunError("supervised emulator did not stop; it was left running")
                self.sleep(0.2)
        except supervisor.SupervisorError as error:
            raise RunError("supervised emulator could not be stopped safely: {}".format(error)) from error

    def _stop_process(self, resource: Mapping) -> None:
        if resource.get("role") == "hetzner-emulator":
            run_id = validate_run_id(os.path.basename(os.path.dirname(str(resource.get("state_dir", "")))))
            self._stop_supervised_emulator(self.load(run_id), resource)
            return
        pid, expected = resource.get("pid"), resource.get("fingerprint")
        if not isinstance(pid, int) or pid <= 1 or not expected:
            raise RunError("process record lacks a pid/fingerprint")
        if pid == os.getpid():
            if resource.get("role") != "supervisor":
                raise RunError("refusing to signal the current process")
            return

        def matches():
            current = self.process_fingerprint(pid)
            if current is None:
                try:
                    os.kill(pid, 0)
                except ProcessLookupError:
                    return False
                except PermissionError as error:
                    raise RunError("cannot verify process identity") from error
                raise RunError("cannot verify process identity")
            return current == expected

        if not matches():
            return
        for sig, wait in ((signal.SIGTERM, 10.0), (signal.SIGKILL, 5.0)):
            try:
                os.kill(pid, sig)
            except ProcessLookupError:
                return
            deadline = self.clock() + wait
            while self.clock() < deadline:
                if not matches():
                    return
                self.sleep(0.2)
            if not matches():
                return
        raise RunError("process did not exit")

    def _remove_directory(self, manifest: Mapping, resource: Mapping, env: Mapping[str, str]) -> None:
        if resource.get("role") != "lima-home":
            raise RunError("only the run's LIMA_HOME directory can be removed")
        path = resource.get("path")
        if path != (manifest.get("lima_home") or {}).get("path"):
            raise RunError("directory is not the recorded LIMA_HOME")
        if not os.path.lexists(path):
            return
        self._verify_lima_home(manifest)
        # Lima keeps instances in non-underscore subdirectories; never delete
        # one implicitly, even inside the run's own home.
        if any(not name.startswith(("_", ".")) for name in os.listdir(path)):
            raise RunError("LIMA_HOME still contains instance directories; refusing to remove it")
        shutil.rmtree(path)

    # -- run-scoped sparse disk image -----------------------------------

    def _disk_image_paths_ok(self, manifest: Mapping, resource: Mapping) -> bool:
        run_dir = manifest["run_dir"]["path"]
        image, mount = resource.get("image", ""), resource.get("mountpoint", "")
        return (os.path.dirname(image) == run_dir and image.endswith(".sparseimage")
                and os.path.dirname(mount) == run_dir and image != mount)

    def create_disk_image(self, manifest: Dict, name: str, size_gib: int) -> str:
        """Create and mount a sparse APFS image inside the run directory."""
        if not re.match(r"^[a-z][a-z0-9-]{0,15}$", name) or not (1 <= size_gib <= 512):
            raise RunError("invalid disk image name or size")
        if self.host.system() != "Darwin":
            raise RunError("run-scoped disk images (--registry-disk-gib) are supported only on macOS")
        run_dir = manifest["run_dir"]["path"]
        image = os.path.join(run_dir, name + ".sparseimage")
        mount = os.path.join(run_dir, name)
        self.record(manifest, {"kind": "disk-image", "image": image, "mountpoint": mount})
        created = self.host.run(["hdiutil", "create", "-quiet", "-size", "{}g".format(size_gib), "-type", "SPARSE",
                                 "-fs", "APFS", "-volname", "vpssim-{}-{}".format(manifest["run_id"], name),
                                 image[:-len(".sparseimage")]], timeout=120)
        if not created.ok:
            raise RunError("hdiutil create failed")
        os.chmod(image, 0o600)
        os.mkdir(mount, 0o700)
        attached = self.host.run(["hdiutil", "attach", "-quiet", "-nobrowse", "-noautoopen",
                                  "-mountpoint", mount, image], timeout=120)
        if not attached.ok:
            raise RunError("hdiutil attach failed")
        return mount

    def _attached_devices(self, image: str) -> List[str]:
        info = self.host.run(["hdiutil", "info", "-plist"], timeout=30)
        if not info.ok:
            raise RunError("hdiutil info failed")
        try:
            data = plistlib.loads(info.stdout.encode("utf-8"))
        except Exception:
            raise RunError("unexpected hdiutil info output")
        target = self.host.realpath(image)
        devices = []
        for entry in data.get("images", []):
            if self.host.realpath(entry.get("image-path", "")) != target:
                continue
            entries = sorted(e.get("dev-entry", "") for e in entry.get("system-entities", []) if e.get("dev-entry"))
            if entries:
                devices.append(entries[0])
        return devices

    def _remove_disk_image(self, manifest: Mapping, resource: Mapping) -> None:
        if not self._disk_image_paths_ok(manifest, resource):
            raise RunError("disk image paths are outside the run directory")
        image, mount = resource["image"], resource["mountpoint"]
        for device in self._attached_devices(image):
            if not self.host.run(["hdiutil", "detach", "-quiet", device], timeout=120).ok:
                raise RunError("hdiutil detach failed")
        if self._attached_devices(image):
            raise RunError("image is still attached")
        if os.path.lexists(image):
            info = os.lstat(image)
            if not stat.S_ISREG(info.st_mode):
                raise RunError("disk image is not a regular file")
            os.unlink(image)
        if os.path.isdir(mount) and not os.path.islink(mount):
            try:
                os.rmdir(mount)
            except OSError:
                raise RunError("mountpoint is not empty after detach")

    def _remove_run_dir(self, manifest: Mapping) -> None:
        record = manifest["run_dir"]
        path = record["path"]
        if path != self.run_dir(manifest["run_id"]):
            raise RunError("recorded run directory is unexpected")
        info = os.lstat(path)
        if stat.S_ISLNK(info.st_mode) or (info.st_dev, info.st_ino) != (record["dev"], record["ino"]):
            raise RunError("run directory identity changed; refusing to remove it")
        shutil.rmtree(path)
