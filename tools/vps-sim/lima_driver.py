#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Experimental, run-owned Lima fresh-VM driver (macOS vz/arm64, Linux qemu+KVM/x86_64)."""

import base64
import contextlib
from dataclasses import dataclass
import fcntl
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import platform
import re
import secrets
import select
import shlex
import shutil
import socket
import stat
import subprocess
import sys
import threading
import time
from urllib.parse import urlsplit

import driver as vm_contract
import host_platform
import image_cache
import lima_seed


SOCKET_LIMIT = 104
GIB = 1024 ** 3
FINAL_ENROLLMENT_TIMEOUT = 600
NAME = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")
INSTANCE = re.compile(r"[a-z][0-9a-f]{4}\Z")
RUN_ID = re.compile(r"[0-9a-f]{32}\Z")
HARNESS_RUN_ID = re.compile(r"[0-9a-f]{6}\Z")
SLOTS = "abcdefghijklmnopqrstuvwxyz0123456789"
DEFAULT_PATH = "/usr/bin:/bin:/usr/sbin:/sbin:/opt/homebrew/bin"
LINUX_DEFAULT_PATH = "/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
KVM_GET_API_VERSION = 0xAE00
RUNNER_DIR = "/home/" + lima_seed.USER + "/sim"


class DriverError(RuntimeError):
    pass


class ProcessTimeout(DriverError):
    pass


class OwnershipError(DriverError):
    pass


class UnsupportedFeature(DriverError):
    pass


class CleanupRequired(DriverError):
    pass


class AlreadyExists(DriverError):
    pass


class AddressUnavailable(DriverError):
    pass


class SnapshotUnavailable(DriverError):
    pass


class ProcessRunner:
    def run(self, argv, *, env, cwd=None, timeout=60, input_bytes=None, allowed=(0,)):
        operation = Path(str(argv[0])).name
        if operation == "limactl" and len(argv) > 1:
            operation += " " + str(argv[1])
        try:
            result = subprocess.run(
                [str(arg) for arg in argv], env=env, cwd=cwd, input=input_bytes,
                stdin=subprocess.DEVNULL if input_bytes is None else None,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout, check=False,
            )
        except subprocess.TimeoutExpired as exc:
            raise ProcessTimeout("{} timed out".format(operation)) from exc
        except OSError as exc:
            raise DriverError("{} could not be started".format(operation)) from exc
        if result.returncode not in allowed:
            raise DriverError("{} failed (exit {})".format(operation, result.returncode))
        return result.stdout


def _read_json(path):
    try:
        fd = os.open(str(path), os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
        with os.fdopen(fd, "r", encoding="utf-8") as stream:
            info = os.fstat(stream.fileno())
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise OwnershipError("Ownership metadata is not private and owned by this user")
            return json.load(stream)
    except (OSError, ValueError) as exc:
        raise OwnershipError("Missing or invalid ownership metadata") from exc


def _write_new(path, data):
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(str(path), flags, 0o600)
    with os.fdopen(fd, "wb") as stream:
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())


def _write_json(path, value):
    _write_new(path, json.dumps(value, sort_keys=True).encode("utf-8"))


def _private_directory(path):
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise OwnershipError("Run directory is not private and owned by this user")


def _initialize_home(home, owner, python):
    _write_json(home / ".owner.json", owner)
    for name in (".s", "_home", "_tmp", "_cache", "_bin"):
        (home / name).mkdir(mode=0o700)
    wrapper = Path(__file__).with_name("lima_ssh_wrapper.py").resolve()
    launcher = "#!/bin/sh\nexec {} -B {} \"$@\"\n".format(
        shlex.quote(python), shlex.quote(str(wrapper)))
    _write_new(home / "_bin" / "ssh", launcher.encode("utf-8"))
    (home / "_bin" / "ssh").chmod(0o700)
    _write_new(home / ".lock", b"")


def _socket_paths(home, network, instance):
    inst = home / instance
    names = (
        "ssh.sock.1234567890123456", "ssh.sock", "ha.sock", "ga.sock",
        "qmp.sock", "serial.sock", "serialp.sock", "serialv.sock",
        "virtiofsd-0.sock", "vz-block-device.0.sock", "swtpm/swtpm.sock",
    )
    paths = [inst / name for name in names]
    paths.extend(home / "_networks" / network / (network + "_" + suffix + ".sock")
                 for suffix in ("qemu", "ep", "fd"))
    paths.append(home / "_networks" / network / "leases.json")
    return paths


def check_socket_paths(home, network, instance):
    if any(len(os.fsencode(str(path))) >= SOCKET_LIMIT for path in _socket_paths(home, network, instance)):
        raise DriverError("The isolated Lima home or resource names exceed the Unix socket path limit")


def _public_keys(keys):
    if not isinstance(keys, (list, tuple)) or len(keys) > 16:
        raise DriverError("Invalid SSH public-key list")
    result = []
    for key in keys:
        if (not isinstance(key, str) or len(key) > 8192
                or any((ord(c) < 32 and c != "\t") or ord(c) == 127 for c in key)):
            raise DriverError("Invalid SSH public key")
        fields = key.split()
        if len(fields) < 2 or fields[0] not in (
            "ssh-ed25519", "ssh-rsa", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
        ):
            raise DriverError("Unsupported SSH public key")
        try:
            wire = base64.b64decode(fields[1], validate=True)

            def read_field(position):
                if position + 4 > len(wire):
                    raise ValueError()
                length = int.from_bytes(wire[position:position + 4], "big")
                position += 4
                if length > len(wire) - position:
                    raise ValueError()
                return wire[position:position + length], position + length

            algorithm, offset = read_field(0)
            first, offset = read_field(offset)
            if algorithm != fields[0].encode("ascii"):
                raise ValueError()
            if algorithm == b"ssh-ed25519":
                valid = len(first) == 32
            else:
                second, offset = read_field(offset)
                if algorithm == b"ssh-rsa":
                    valid = bool(first and second) and not (first[0] & 128 or second[0] & 128)
                else:
                    curve = fields[0][len("ecdsa-sha2-"):]
                    point_length = {"nistp256": 65, "nistp384": 97, "nistp521": 133}[curve]
                    valid = first == curve.encode("ascii") and len(second) == point_length and second[0] == 4
            if not valid or offset != len(wire):
                raise ValueError()
        except (ValueError, lima_seed.SeedError) as exc:
            raise DriverError("Invalid SSH public key") from exc
        result.append(key)
    return result


def _user_data(value):
    if value is None:
        return b""
    if isinstance(value, str):
        value = value.encode("utf-8")
    if not isinstance(value, bytes) or len(value) > 32 * 1024 or b"\0" in value:
        raise DriverError("Invalid or oversized user-data")
    if value and not (value.startswith(b"#!") or value.startswith(b"#cloud-config")):
        raise UnsupportedFeature("Only raw scripts and #cloud-config user-data are supported")
    return value


def _resources(cpus, memory_mib, disk_gib):
    values = (cpus, memory_mib, disk_gib)
    if any(type(value) is not int for value in values):
        raise DriverError("Resources must use whole numbers")
    if not (1 <= cpus <= 4 and 2048 <= memory_mib <= 8192 and 8 <= disk_gib <= 40):
        raise UnsupportedFeature("Requested resources exceed the fresh-VM bounds")


HOST_TOOLS = {
    "vz": ("/usr/bin/ssh", "/usr/bin/bsdtar", "/usr/bin/hdiutil", "/usr/sbin/sysctl"),
    "qemu": ("/usr/bin/ssh", "/usr/bin/bsdtar", "/usr/bin/xorriso", "/usr/bin/qemu-img",
             "/usr/bin/qemu-system-x86_64"),
}


def _host_tools_available():
    return all(Path(path).is_file() for path in HOST_TOOLS[_guest().vm_type])


def _guest():
    try:
        return host_platform.current()
    except host_platform.UnsupportedPlatform as exc:
        raise UnsupportedFeature(str(exc)) from exc


def _default_path(guest):
    return DEFAULT_PATH if guest.vm_type == "vz" else LINUX_DEFAULT_PATH


def _check_platform():
    guest = _guest()
    if guest.vm_type == "vz":
        major = platform.mac_ver()[0].split(".", 1)[0]
        if not major.isdecimal() or int(major) < 13:
            raise UnsupportedFeature("Lima vz requires macOS 13 or later")
    return guest


def _check_kvm(device="/dev/kvm"):
    """Hardware KVM must be usable by this user; the driver never runs guests under TCG."""
    try:
        fd = os.open(device, os.O_RDWR | os.O_CLOEXEC)
    except OSError as exc:
        raise UnsupportedFeature(
            "Lima qemu requires read/write access to {} for hardware KVM ({}); "
            "TCG emulation is refused".format(device, exc.strerror or exc)) from exc
    try:
        version = fcntl.ioctl(fd, KVM_GET_API_VERSION)
    except OSError as exc:
        raise UnsupportedFeature("KVM_GET_API_VERSION failed on " + device) from exc
    finally:
        os.close(fd)
    if version != 12:
        raise UnsupportedFeature("Unexpected KVM API version {}".format(version))


def _check_hypervisor(runner, env):
    if _guest().vm_type == "qemu":
        _check_kvm()
        return
    support = runner.run(["/usr/sbin/sysctl", "-n", "kern.hv_support"], env=env, timeout=10)
    if support.strip() != b"1":
        raise UnsupportedFeature("Lima vz requires macOS Hypervisor support")


def _check_kvm_accelerated(instance_dir, proc="/proc"):
    """Prove a running qemu guest uses KVM: its live command line must request accel=kvm."""
    try:
        pid = int((Path(instance_dir) / "qemu.pid").read_text().strip())
        argv = (Path(proc) / str(pid) / "cmdline").read_bytes().split(b"\0")
    except (OSError, ValueError) as exc:
        raise DriverError("Cannot verify the qemu accelerator of the running VM") from exc
    machine = [argv[index + 1] for index, arg in enumerate(argv[:-1]) if arg == b"-machine"]
    if not machine or not all(b"accel=kvm" in value.split(b",") for value in machine) \
            or any(b"tcg" in value for value in machine):
        raise UnsupportedFeature("The qemu VM is not using hardware KVM acceleration; TCG is refused")


def _parse_inventory(raw):
    try:
        text = raw.decode("utf-8").strip()
        if not text:
            return []
        if text.startswith("["):
            result = json.loads(text)
        else:
            result = [json.loads(line) for line in text.splitlines()]
        if not isinstance(result, list) or not all(isinstance(item, dict) for item in result):
            raise ValueError()
        return result
    except (UnicodeDecodeError, ValueError) as exc:
        raise DriverError("Invalid Lima inventory") from exc


class _EnrollmentServer:
    def __init__(self, state, instance_dir):
        self.state = state
        self.instance_dir = instance_dir
        self.socket = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.socket.bind(("127.0.0.1", 0))
        self.socket.listen(8)
        self.socket.settimeout(0.5)
        self.port = self.socket.getsockname()[1]
        self.stop_event = threading.Event()
        self.thread = threading.Thread(target=self._serve, daemon=True)
        self.thread.start()

    def _serve(self):
        while not self.stop_event.is_set():
            try:
                connection, _ = self.socket.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            with connection:
                connection.settimeout(2)
                try:
                    data = bytearray()
                    while b"\n" not in data and len(data) <= 8192:
                        chunk = connection.recv(1024)
                        if not chunk:
                            break
                        data.extend(chunk)
                    if len(data) > 8192 or not data.endswith(b"\n"):
                        continue
                    message = json.loads(data.decode("ascii"))
                    lima_seed.accept_proof(self.state, self.instance_dir, message, port=self.port)
                    connection.sendall(b"ok\n")
                except lima_seed.SeedError as exc:
                    if "tentative host key" in str(exc):
                        try:
                            lima_seed.atomic_write(self.state / "enrollment-failed", b"failed\n")
                        except OSError:
                            pass
                except (OSError, ValueError, UnicodeError, TypeError):
                    continue

    def close(self):
        self.stop_event.set()
        self.socket.close()
        self.thread.join(timeout=3)
        if self.thread.is_alive():
            raise CleanupRequired("Enrollment listener did not stop")


class LimaRun:
    """A single exclusive LIMA_HOME. Server names are not filesystem paths."""

    def __init__(self, root, home, run_id, limactl, runner, enroller_factory, *,
                 network=None, owner=None, record=None, path=None):
        self.guest = _guest()
        path = path or _default_path(self.guest)
        self.root = root
        self.home = home
        self.run_id = run_id
        self.network = network or home.name
        self.subnet = ipaddress.ip_network("192.168.{}.0/24".format(160 + SLOTS.index(home.name)))
        self.limactl = limactl
        self.runner = runner
        self.enroller_factory = enroller_factory
        self.owner = owner or {"version": 1, "run_id": run_id, "network": self.network}
        self.record = record
        self.path = path
        info = home.lstat()
        self.identity = (info.st_dev, info.st_ino)
        self._thread_lock = threading.RLock()
        # Depth of this process's hold on the run lock; readers use it to tell an in-flight
        # mutation (expected transitional state) from one left unresolved by a prior process.
        self._lock_depth = 0
        # Instances whose state entry this process is writing or removing under the run lock,
        # mapped to the status an unlocked reader may report while the entry is unreadable.
        self._transient = {}
        self._closed = False
        self.test_resolver = None
        self.test_ca = None
        # Set once VM lifecycle ownership moved to the supervised emulator process (#540/#547).
        self._delegate_sink = None
        # Per-create phase durations (seconds) for scenario evidence (#549).
        self.timings = []

    @property
    def delegated(self):
        return self._delegate_sink is not None

    def delegate(self, sink):
        """Hand VM lifecycle ownership to the supervised emulator process, irreversibly.

        Afterwards this object refuses every Lima mutation (create, power, snapshot, address
        release, delete, restart, close); read-only inspection and SSH stay available. Test
        CA and resolver changes are validated here and forwarded through `sink`, so VMs the
        service creates later use them. Only the service drives Lima from then on."""
        if not callable(sink):
            raise OwnershipError("Delegation needs a configuration sink")
        if self.record is None or self.owner.get("manager") != "harness":
            raise OwnershipError("Only a harness-owned Lima run can be delegated")
        with self._locked():
            if self._delegate_sink is not None:
                raise OwnershipError("Lima run is already delegated")
            self._delegate_sink = sink

    def _require_lifecycle_owner(self):
        if self._delegate_sink is not None:
            raise OwnershipError("Lima lifecycle is owned by the supervised emulator process")

    def _forward_test_config(self):
        if self._delegate_sink is not None:
            self._delegate_sink({"test_ca": None if self.test_ca is None else self.test_ca.decode("ascii"),
                                 "test_resolver": None if self.test_resolver is None else dict(self.test_resolver)})

    def set_test_ca(self, pem):
        """Trust the run's test issuing root in VMs created afterwards, through private vendor-data.

        Host trust and provider user-data are untouched; TLS verification stays on. None clears it."""
        self.test_ca = None if pem is None else lima_seed.test_ca_pem(pem)
        self._forward_test_config()

    def set_test_resolver(self, address, domain):
        """Route `domain` lookups of VMs created afterwards to the run's test DNS.

        Only guest systemd-resolved is configured, through private vendor-data; the
        host's DNS and the provider user-data are untouched. None clears it."""
        if address is None:
            self.test_resolver = None
        else:
            ip = ipaddress.ip_address(address)
            if ip.version != 4 or ip not in self.subnet or not isinstance(domain, str) \
                    or not lima_seed.RESOLVER_DOMAIN.fullmatch(domain):
                raise DriverError("Invalid test resolver")
            self.test_resolver = {"address": str(ip), "domain": domain}
        self._forward_test_config()

    @classmethod
    def new(cls, product_root, *, runner=None, limactl=None, enroller_factory=_EnrollmentServer):
        runner = runner or ProcessRunner()
        root = Path(product_root).absolute()
        if root.resolve() != root or not (root / ".git").is_dir() or (root / ".git").is_symlink():
            raise DriverError("Use the owning main product checkout, not a worktree or symlink")
        guest = _check_platform()
        limactl = limactl or shutil.which("limactl")
        if not limactl or not _host_tools_available():
            raise DriverError("Stock Lima and host SSH/ISO/hypervisor tools are required")
        artifacts = root / ".local" / "artifacts"
        if artifacts.resolve() != artifacts or not artifacts.is_dir():
            raise DriverError("The ignored artifacts directory must exist and must not be a symlink")
        env = {
            "PATH": _default_path(guest),
            "HOME": str(artifacts),
            "TMPDIR": str(artifacts),
            "XDG_CACHE_HOME": str(artifacts),
            "LIMA_HOME": str(artifacts / (".lima-version-" + secrets.token_hex(16))),
        }
        runner.run(["git", "-C", str(root), "check-ignore", "-q", "--", ".local/artifacts/a"], env=env)
        _check_hypervisor(runner, env)
        version = runner.run([limactl, "--version"], env=env).decode("ascii", "replace").strip()
        if version != "limactl version 2.3.0":
            raise UnsupportedFeature("This experimental seed adapter requires stock Lima 2.3.0")
        if shutil.disk_usage(str(artifacts)).free < 13 * GIB:
            raise DriverError("Insufficient free disk for the minimum fresh VM and reserve")
        check_socket_paths(artifacts / "a", "a", "a0000")
        choices = list("abcdefghijklmnopqrstuvwxyz")
        secrets.SystemRandom().shuffle(choices)
        home = None
        for letter in choices:
            candidate = artifacts / letter
            runner.run(["git", "-C", str(root), "check-ignore", "-q", "--",
                        ".local/artifacts/" + letter], env=env)
            try:
                candidate.mkdir(mode=0o700)
                home = candidate
                break
            except FileExistsError:
                continue
        if home is None:
            raise DriverError("No unused short Lima home is available")
        info = home.lstat()
        identity = (info.st_dev, info.st_ino)
        run_id = secrets.token_hex(16)
        try:
            _private_directory(home)
            owner = {"version": 1, "run_id": run_id, "network": home.name}
            _initialize_home(home, owner, sys.executable)
            run = cls(root, home, run_id, str(limactl), runner, enroller_factory)
            with run._locked():
                run._mutating_lima(["network", "create", run.network, "--mode", "user-v2",
                                    "--gateway", str(run.subnet.network_address + 1) + "/24"])
            return run
        except ProcessTimeout as exc:
            raise CleanupRequired("Run setup timed out; reconcile the isolated home " + str(home)) from exc
        except KeyboardInterrupt as exc:
            raise CleanupRequired("Run setup interrupted; reconcile the isolated home " + str(home)) from exc
        except Exception as exc:
            # No VM or network daemon is started by network create.
            try:
                info = home.lstat()
                same_home = stat.S_ISDIR(info.st_mode) and (info.st_dev, info.st_ino) == identity
            except OSError:
                same_home = False
            if same_home and not (home / "_networks").exists() and not (home / ".operation.json").exists():
                shutil.rmtree(home)
            else:
                raise CleanupRequired("Run setup failed; reconcile the isolated home " + str(home)) from exc
            raise

    @staticmethod
    def _owned_context(context):
        """Validate a harness context against its manifest; returns (root, home, manifest)."""
        root = Path(context.checkout).absolute()
        artifacts = root / ".local" / "artifacts"
        home = Path(context.lima_home).absolute()
        run_dir = Path(context.run_dir).absolute()
        if (root.resolve() != root or not (root / ".git").is_dir() or (root / ".git").is_symlink()
                or artifacts.resolve() != artifacts or not artifacts.is_dir()
                or not isinstance(context.run_id, str) or not HARNESS_RUN_ID.fullmatch(context.run_id)
                or run_dir != artifacts / "vps-sim" / context.run_id
                or run_dir.resolve() != run_dir
                or home.parent != artifacts or len(home.name) != 1 or home.name not in SLOTS
                or context.network != "n" or context.env.get("LIMA_HOME") != str(home)
                or not callable(context.record)):
            raise OwnershipError("Invalid harness run context")
        _private_directory(run_dir)
        _private_directory(home)
        info = home.lstat()
        manifest = _read_json(run_dir / "manifest.json")
        if not isinstance(manifest, dict):
            raise OwnershipError("Invalid harness manifest")
        home_record = manifest.get("lima_home") or {}
        resources = manifest.get("resources")
        if (manifest.get("schema") != 1 or manifest.get("run_id") != context.run_id
                or manifest.get("checkout") != str(root) or manifest.get("network") != context.network
                or not isinstance(resources, list) or not isinstance(home_record, dict)
                or home_record != {"path": str(home), "dev": info.st_dev, "ino": info.st_ino}
                or not any(isinstance(item, dict) and item.get("kind") == "directory"
                           and item.get("role") == "lima-home" and item.get("path") == str(home)
                           and item.get("dev") == info.st_dev and item.get("ino") == info.st_ino
                           and item.get("state") == "present" for item in resources)):
            raise OwnershipError("Harness manifest does not own this Lima home")
        return root, home, manifest

    @staticmethod
    def _context_tools(context, root, home, manifest, runner, limactl):
        guest = _check_platform()
        if not _host_tools_available():
            raise DriverError("Host SSH/ISO/hypervisor tools are required")
        path_entries = [part for part in context.env.get("PATH", "").split(os.pathsep) if os.path.isabs(part)]
        path = os.pathsep.join(path_entries + _default_path(guest).split(os.pathsep))
        limactl = limactl or manifest.get("limactl") or shutil.which("limactl", path=path)
        if not limactl or not os.path.isabs(str(limactl)):
            raise DriverError("Stock Lima is required")
        env = {"PATH": path, "HOME": str(home), "TMPDIR": str(home),
               "XDG_CACHE_HOME": str(home), "LIMA_HOME": str(home)}
        runner.run(["git", "-C", str(root), "check-ignore", "-q", "--",
                    str(home.relative_to(root))], env=env)
        _check_hypervisor(runner, env)
        version = runner.run([str(limactl), "--version"], env=env).decode("ascii", "replace").strip()
        if version != "limactl version 2.3.0":
            raise UnsupportedFeature("This experimental seed adapter requires stock Lima 2.3.0")
        if shutil.disk_usage(str(home)).free < 13 * GIB:
            raise DriverError("Insufficient free disk for the minimum fresh VM and reserve")
        check_socket_paths(home, context.network, context.network + "0000")
        return str(limactl), path

    @classmethod
    def from_context(cls, context, *, runner=None, limactl=None, enroller_factory=_EnrollmentServer):
        """Attach only to a newly allocated, manifest-owned harness home."""
        runner = runner or ProcessRunner()
        root, home, manifest = cls._owned_context(context)
        if any(home.iterdir()):
            raise OwnershipError("Harness Lima home must be unused")
        limactl, path = cls._context_tools(context, root, home, manifest, runner, limactl)
        run_id = secrets.token_hex(16)
        owner = {"version": 1, "run_id": run_id, "network": context.network,
                 "manager": "harness", "harness_run_id": context.run_id}
        _initialize_home(home, owner, context.python or sys.executable)
        run = cls(root, home, run_id, limactl, runner, enroller_factory,
                  network=context.network, owner=owner, record=context.record, path=path)
        with run._locked():
            context.record({"kind": "lima-network", "name": run.network})
            run._mutating_lima(["network", "create", run.network, "--mode", "user-v2",
                                "--gateway", str(run.subnet.network_address + 1) + "/24"])
        return run

    @classmethod
    def attach_delegated(cls, context, driver_run_id, *, runner=None, limactl=None,
                         enroller_factory=_EnrollmentServer):
        """Attach the supervised emulator process to the run's existing harness Lima home.

        The home, its network and `.owner.json` (with this exact driver run ID) must already
        be recorded by the harness manifest; nothing is created here."""
        runner = runner or ProcessRunner()
        if not isinstance(driver_run_id, str) or not RUN_ID.fullmatch(driver_run_id):
            raise OwnershipError("Invalid run ownership token")
        root, home, manifest = cls._owned_context(context)
        owner = {"version": 1, "run_id": driver_run_id, "network": context.network,
                 "manager": "harness", "harness_run_id": context.run_id}
        if _read_json(home / ".owner.json") != owner or not any(
                isinstance(item, dict) and item.get("kind") == "lima-network" and item.get("name") == context.network
                and item.get("state") == "present" for item in manifest["resources"]):
            raise OwnershipError("Harness Lima home is not owned by this driver run")
        limactl, path = cls._context_tools(context, root, home, manifest, runner, limactl)
        run = cls(root, home, driver_run_id, limactl, runner, enroller_factory,
                  network=context.network, owner=owner, record=context.record, path=path)
        run._check_owner()
        return run

    @classmethod
    def resume(cls, product_root, home_name, run_id, *, runner=None, limactl=None, enroller_factory=_EnrollmentServer):
        root = Path(product_root).absolute()
        if (root.resolve() != root or not (root / ".git").is_dir() or (root / ".git").is_symlink()
                or not re.fullmatch(r"[a-z]", home_name)):
            raise OwnershipError("Invalid owning checkout or short home")
        if not RUN_ID.fullmatch(run_id):
            raise OwnershipError("Invalid run ownership token")
        artifacts = root / ".local" / "artifacts"
        if artifacts.resolve() != artifacts or not artifacts.is_dir():
            raise OwnershipError("Unsafe artifacts directory")
        home = artifacts / home_name
        _private_directory(home)
        check_socket_paths(home, home_name, home_name + "0000")
        run = cls(root, home, run_id, str(limactl or shutil.which("limactl")), runner or ProcessRunner(), enroller_factory)
        run._check_owner()
        return run

    def _check_owner(self):
        if self._closed:
            raise OwnershipError("Run is closed")
        _private_directory(self.home)
        info = self.home.lstat()
        if (info.st_dev, info.st_ino) != self.identity or self.home.parent != self.root / ".local" / "artifacts":
            raise OwnershipError("Run directory identity changed")
        if _read_json(self.home / ".owner.json") != self.owner:
            raise OwnershipError("Run ownership does not match")
        if any((self.home / name).is_symlink() for name in (".s", "_home", "_tmp", "_cache", "_bin", "_config", "_networks",
                                                       "_images")):
            raise OwnershipError("Run state contains an unsafe symlink")
        _private_directory(self.home / ".s")

    @contextlib.contextmanager
    def _locked(self):
        with self._thread_lock:
            self._check_owner()
            flags = os.O_RDWR | getattr(os, "O_NOFOLLOW", 0)
            fd = os.open(str(self.home / ".lock"), flags)
            try:
                fcntl.flock(fd, fcntl.LOCK_EX)
                self._check_owner()
                if os.path.lexists(self.home / ".operation.json"):
                    raise CleanupRequired("A Lima operation has an unresolved outcome; reconcile it first")
                self._lock_depth += 1
                try:
                    yield
                finally:
                    self._lock_depth -= 1
            finally:
                fcntl.flock(fd, fcntl.LOCK_UN)
                os.close(fd)

    def _env(self, *, wrapper_instance=None, port=None):
        env = {
            "PATH": self.path,
            "HOME": str(self.home / "_home"),
            "TMPDIR": str(self.home / "_tmp"),
            "XDG_CACHE_HOME": str(self.home / "_cache"),
            "LIMA_HOME": str(self.home),
        }
        if wrapper_instance is not None:
            wrapper = self.home / "_bin" / "ssh"
            env["PATH"] = str(wrapper.parent) + os.pathsep + env["PATH"]
            env["SSH"] = shlex.quote(str(wrapper))
            env["SELFRUN_LIMA_INSTANCE"] = wrapper_instance
            env["SELFRUN_LIMA_PORT"] = str(port)
        else:
            env["SSH"] = "/usr/bin/ssh"
        return env

    def _lima(self, args, *, timeout=60, wrapper_instance=None, port=None):
        return self.runner.run([self.limactl] + args, env=self._env(wrapper_instance=wrapper_instance, port=port),
                               cwd=str(self.home), timeout=timeout)

    @contextlib.contextmanager
    def _journal(self, operation):
        """Durably mark an in-flight mutation; only a definite outcome clears it.

        A timeout or interruption (including KeyboardInterrupt) leaves the marker,
        which blocks further driver operations and harness teardown."""
        marker = self.home / ".operation.json"
        _write_json(marker, {"version": 1, "run_id": self.run_id, "operation": operation})
        try:
            yield
        except ProcessTimeout:
            raise
        except Exception:
            marker.unlink()
            raise
        marker.unlink()

    def _mutating_lima(self, args, *, timeout=60, wrapper_instance=None, port=None):
        self._require_lifecycle_owner()
        with self._journal(args[0]):
            return self._lima(args, timeout=timeout, wrapper_instance=wrapper_instance, port=port)

    @staticmethod
    def _write_meta(state, meta):
        lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))

    def _state(self, instance):
        server = isinstance(instance, str) and INSTANCE.fullmatch(instance) and instance[0] == self.network
        runner = instance == "r" and self.owner.get("manager") == "harness" and self.network == "n"
        if not server and not runner:
            raise OwnershipError("Unsafe or foreign instance name")
        state = self.home / ".s" / instance
        try:
            _private_directory(state)
        except OSError as exc:
            raise OwnershipError("Instance is not owned by this run") from exc
        meta = _read_json(state / "instance.json")
        if (meta.get("run_id") != self.run_id or meta.get("instance") != instance
                or (runner and (meta.get("name") != "r" or meta.get("server_id") is not None))):
            raise OwnershipError("Instance ownership does not match")
        instance_dir = self.home / instance
        if instance_dir.is_symlink() or (instance_dir.exists() and not instance_dir.is_dir()):
            raise OwnershipError("Unsafe instance directory")
        return state, meta

    def _inventory(self):
        return _parse_inventory(self._lima(["list", "--json"]))

    def _instance_inventory(self, instance):
        matches = [item for item in self._inventory() if item.get("name") == instance]
        if len(matches) != 1:
            raise DriverError("Instance is missing or ambiguous in Lima inventory")
        item = matches[0]
        if item.get("dir") != str(self.home / instance) or item.get("vmType") != self.guest.vm_type \
                or item.get("arch") != self.guest.lima_arch:
            raise OwnershipError("Lima inventory does not match the owned instance")
        return item

    def _allocate_instance(self, preferred=None, runner=False, server_id=None):
        """Creates the state entry; it stays transient until `instance.json` is written."""
        def claim(instance, state):
            self._transient[instance] = (server_id, "initializing")
            try:
                state.mkdir(mode=0o700)
            except BaseException:
                self._transient.pop(instance, None)
                raise

        if runner:
            instance = "r"
            state = self.home / ".s" / instance
            if os.path.lexists(self.home / instance) or os.path.lexists(state):
                raise AlreadyExists("Runner instance already exists")
            claim(instance, state)
            return instance, state
        if preferred is not None:
            state = self.home / ".s" / preferred
            if os.path.lexists(self.home / preferred):
                raise AddressUnavailable("The retained address's instance name is in use")
            try:
                claim(preferred, state)
            except FileExistsError as exc:
                raise AddressUnavailable("The retained address's instance name is in use") from exc
            return preferred, state
        for _ in range(256):
            instance = self.network + secrets.token_hex(2)
            state = self.home / ".s" / instance
            if os.path.lexists(self.home / instance):
                continue
            try:
                claim(instance, state)
                return instance, state
            except FileExistsError:
                continue
        raise DriverError("Could not allocate a unique instance name")

    def _states(self):
        return [(entry.name, *self._state(entry.name)) for entry in (self.home / ".s").iterdir()]

    def read_view(self):
        """`(states, owned, pending, inventory, directories, mutating)` without the run lock.

        A VM boot holds the run lock for minutes, so reads must not wait for it. Only an entry
        this process is allocating or removing right now may be unreadable; it is returned in
        `pending` as `{name: (server_id, status)}`. Any other unreadable entry fails closed, as
        under the lock. The state listing must be unchanged across the inventory read, so an
        inventory name is never compared with a newer or older state set."""
        self._check_owner()
        root = self.home / ".s"
        for _ in range(5):
            mutating = self._lock_depth > 0
            if not mutating and os.path.lexists(self.home / ".operation.json"):
                raise CleanupRequired("A Lima operation has an unresolved outcome; reconcile it first")
            before = sorted(entry.name for entry in root.iterdir())
            inventory = self._inventory()
            directories = self._instance_entries()
            states, pending, vanished = [], {}, False
            for name in before:
                try:
                    states.append((name, *self._state(name)))
                    continue
                except (OwnershipError, OSError, ValueError):
                    transient = self._transient.get(name)
                    if transient is not None:
                        pending[name] = transient
                        continue
                # The writer may have finished between the read and the lookup; re-read once.
                try:
                    states.append((name, *self._state(name)))
                except (OwnershipError, OSError, ValueError):
                    if name in self._transient:
                        pending[name] = self._transient.get(name, (None, None))
                    elif os.path.lexists(root / name):
                        raise
                    else:
                        vanished = True
            if not vanished and sorted(entry.name for entry in root.iterdir()) == before:
                owned = {name for name, _, _ in states} | set(pending)
                return states, owned, pending, inventory, directories, mutating
        raise DriverError("Run state kept changing during inspection")

    def _instance_entries(self):
        return {entry.name for entry in self.home.iterdir() if not entry.name.startswith(("_", "."))}

    def create(self, name, *, user_data=None, ssh_public_keys=(), cpus=2, memory_mib=2048, disk_gib=8,
               server_id=None, snapshot_id=None, ipv4=None, _runner=False, **features):
        self._require_lifecycle_owner()
        if features:
            raise UnsupportedFeature("Volumes and other lifecycle options are unsupported")
        if not isinstance(name, str) or not NAME.fullmatch(name):
            raise DriverError("Unsafe server name")
        if server_id is not None and (type(server_id) is not int or server_id < 1):
            raise DriverError("Invalid server ID")
        if _runner and (self.owner.get("manager") != "harness" or self.network != "n"
                        or self.record is None or name != "r" or server_id is not None or user_data is not None
                        or snapshot_id is not None or ipv4 is not None):
            raise OwnershipError("Only a harness-owned run can create the reserved runner")
        data, keys = _user_data(user_data), _public_keys(ssh_public_keys)
        _resources(cpus, memory_mib, disk_gib)
        with self._locked():
            states = self._states()
            if server_id is not None and any(meta.get("server_id") == server_id for _, _, meta in states):
                raise AlreadyExists("Server ID is already owned by this run")
            if len(states) >= 4:
                raise UnsupportedFeature("A run is limited to four fresh VMs")
            if shutil.disk_usage(str(self.home)).free < (disk_gib + 5) * GIB:
                raise DriverError("Insufficient free disk for the requested VM and reserve")
            check_socket_paths(self.home, self.network, "r" if _runner else self.network + "0000")
            started = time.monotonic()
            image, source, preferred = self._lifecycle_inputs(states, snapshot_id, ipv4, disk_gib)
            timing = {"name": name, "image": source, "image_seconds": round(time.monotonic() - started, 1)}
            instance, state = self._allocate_instance(preferred, runner=_runner, server_id=server_id)
            timing["instance"] = instance
            meta = {"version": 1, "run_id": self.run_id, "instance": instance, "name": name,
                    "server_id": server_id, "phase": "allocating", "disk_gib": disk_gib,
                    "generation": secrets.token_hex(16)}
            create_finished = False
            try:
                _write_json(state / "instance.json", meta)
                self._transient.pop(instance, None)
                _write_new(state / "user-data", data)
                _write_json(state / "ssh-keys.json", keys)
                if self.test_resolver is not None:
                    _write_json(state / "resolver.json", self.test_resolver)
                if self.test_ca is not None:
                    _write_new(state / "test-ca.pem", self.test_ca)
                _write_new(state / "enrollment", secrets.token_bytes(32))
                config = {
                    "vmType": self.guest.vm_type, "arch": self.guest.lima_arch, "cpus": cpus,
                    "memory": "{}MiB".format(memory_mib), "disk": "{}GiB".format(disk_gib),
                    "vmOpts": json.loads(json.dumps(self.guest.vm_opts)),
                    "images": [image],
                    "plain": True, "mounts": [], "containerd": {"system": False, "user": False},
                    "ssh": {"localPort": 0, "loadDotSSHPubKeys": False, "forwardAgent": False,
                            "forwardX11": False, "forwardX11Trusted": False},
                    "propagateProxyEnv": False,
                    "user": {"name": lima_seed.USER, "comment": "Selfrun simulator",
                             "uid": lima_seed.UID, "home": "/home/" + lima_seed.USER,
                             "shell": "/bin/bash", "passwordlessSudo": False},
                    "networks": [{"lima": self.network}],
                }
                _write_json(state / "lima.yaml", config)
                if self.record is not None:
                    self.record({"kind": "lima-instance", "name": instance, "generation": meta["generation"]})
                meta["phase"] = "creating"
                lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
                try:
                    started = time.monotonic()
                    self._mutating_lima(
                        ["create", "--tty=false", "--name", instance, str(state / "lima.yaml")], timeout=300)
                    timing["create_seconds"] = round(time.monotonic() - started, 1)
                    create_finished = True
                except ProcessTimeout:
                    raise
                except DriverError:
                    create_finished = True
                    raise
                meta["phase"] = "starting"
                lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
                started = time.monotonic()
                self._start(instance, state)
                timing["start_seconds"] = round(time.monotonic() - started, 1)
                self.timings.append(timing)
                info = self._inspect(instance)
                for other, _, _ in states:
                    other_info = self._instance_inventory(other)
                    if other_info.get("status") == "Running" and self._inspect(other)["ipv4"] == info["ipv4"]:
                        raise DriverError("Two active instances have the same guest IPv4")
                    if other_info.get("status") not in ("Running", "Stopped"):
                        raise DriverError("Another instance has an unresolved state")
                if ipv4 is not None and info["ipv4"] != ipv4:
                    raise AddressUnavailable("Lima did not reassign the retained IPv4 to its MAC")
                self._remember_address(info["ipv4"], instance)
                meta["ipv4"] = info["ipv4"]
                meta["phase"] = "running"
                lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
                return info
            except ProcessTimeout as exc:
                raise CleanupRequired("VM creation timed out; preserve its owned state for reconciliation") from exc
            except CleanupRequired:
                raise
            except Exception as exc:
                try:
                    self._delete(instance, allow_missing=True, allow_creating_missing=create_finished)
                except Exception as cleanup:
                    raise CleanupRequired("VM creation failed and owned cleanup requires reconciliation") from cleanup
                if isinstance(exc, AddressUnavailable):
                    raise
                raise DriverError("VM creation failed; the owned instance was removed") from exc
            finally:
                # A partial `instance.json` left behind by a failed cleanup is no longer tolerated.
                self._transient.pop(instance, None)

    def _private_subdirectory(self, name):
        path = self.home / name
        if path.is_symlink():
            raise OwnershipError("Run state contains an unsafe symlink")
        path.mkdir(mode=0o700, exist_ok=True)
        _private_directory(path)
        return path

    def _snapshot_paths(self, snapshot_id):
        if type(snapshot_id) is not int or snapshot_id < 1:
            raise DriverError("Invalid snapshot ID")
        directory = self._private_subdirectory("_snapshots")
        return (directory / "{}{}".format(snapshot_id, self.guest.snapshot_suffix),
                directory / "{}.json".format(snapshot_id))

    def _address_path(self, ipv4):
        try:
            address = ipaddress.IPv4Address(ipv4)
        except (ipaddress.AddressValueError, TypeError, ValueError) as exc:
            raise AddressUnavailable("Invalid IPv4") from exc
        if address not in self.subnet:
            raise AddressUnavailable("IPv4 is outside the run subnet")
        return self._private_subdirectory("_addresses") / (str(address) + ".json")

    def _remember_address(self, ipv4, instance):
        """Record which instance name holds an IPv4 so a retained address can be recreated.

        Lima derives the user-v2 NIC MAC from the instance (it ignores `macAddress` there),
        and the network's persisted DHCP leases follow the MAC. Another holder means
        Lima already re-leased the address, so the old retention is void."""
        path = self._address_path(ipv4)
        if path.exists():
            if _read_json(path).get("instance") == instance:
                return
            path.unlink()
        _write_json(path, {"version": 1, "instance": instance})

    def _lifecycle_inputs(self, states, snapshot_id, ipv4, disk_gib):
        """Resolve the root image, its source and, for a retained IPv4, the instance name that leased it."""
        if snapshot_id is None:
            if self.guest.vm_type == "vz":
                image, source = self._base_image()
            else:
                image, source = self.guest.image, "lima"
        else:
            source = "snapshot"
            disk, record = self._snapshot_paths(snapshot_id)
            if not disk.is_file() or disk.is_symlink() or not record.is_file():
                raise SnapshotUnavailable("Snapshot is not owned by this run")
            size = _read_json(record).get("disk_gib")
            if type(size) is not int or size > disk_gib:
                raise SnapshotUnavailable("Snapshot disk exceeds the requested disk")
            image = {"location": str(disk), "arch": self.guest.lima_arch}
        if ipv4 is None:
            return image, source, None
        path = self._address_path(ipv4)
        if not path.is_file():
            raise AddressUnavailable("IPv4 was not handed out by this run")
        instance = _read_json(path).get("instance")
        if not isinstance(instance, str) or not INSTANCE.fullmatch(instance) or instance[0] != self.network:
            raise AddressUnavailable("Retained IPv4 has no valid instance")
        if any(name == instance for name, _, _ in states):
            raise AddressUnavailable("Retained IPv4 is still in use")
        return image, source, instance

    def _clone(self, source, destination):
        try:
            # APFS clonefile: instant and copy-on-write, so the shared entry is never modified.
            self.runner.run(["/bin/cp", "-c", str(source), str(destination)], env=self._env(),
                            cwd=str(self.home), timeout=600)
        except ProcessTimeout:
            raise
        except DriverError:
            with contextlib.suppress(FileNotFoundError):
                os.unlink(str(destination))
            shutil.copyfile(str(source), str(destination))

    def _base_image(self):
        """The pinned base image as a verified run-private copy from the owner's shared cache (#549).

        Returns the Lima image and its source: `run` (already copied), or the cache's `hit`, `miss`
        or `repaired`. Lima verifies the pinned digest again when it copies the file into the instance."""
        directory = self._private_subdirectory("_images")
        sha256 = self.guest.image_sha256
        local = directory / ("sha256-" + sha256 + ".img")
        source = "run"
        if not os.path.lexists(str(local)):
            self.runner.run(["git", "-C", str(self.root), "check-ignore", "-q", "--",
                             ".local/artifacts/" + image_cache.DIRECTORY + "/x"], env=self._env())
            cache = image_cache.ImageCache(self.root / ".local" / "artifacts", clone=self._clone)
            try:
                source = cache.materialize(self.guest.image_url, sha256, local)
            except (image_cache.ImageCacheError, OSError) as exc:
                raise DriverError("The pinned base image is unavailable: {}".format(exc)) from exc
        elif local.is_symlink() or not local.is_file():
            raise OwnershipError("Run base image is not a regular file")
        return {**self.guest.image, "location": str(local)}, source

    def power(self, instance, operation):
        """Provider power actions; returns guest info when running, else None."""
        self._require_lifecycle_owner()
        with self._locked():
            return self._power(instance, operation)

    def _power(self, instance, operation):
        if operation not in ("shutdown", "poweroff", "poweron", "reboot"):
            raise UnsupportedFeature("Unsupported power operation")
        self._refuse_guest_active(instance)
        state, meta = self._state(instance)
        status = self._instance_inventory(instance).get("status")
        if status not in ("Running", "Stopped"):
            raise DriverError("Lima instance status is unresolved")
        if operation == "reboot" and status != "Running":
            raise DriverError("Only a running VM can be rebooted")
        if (status == "Running") == (operation == "poweron"):
            return None if operation != "poweron" else self._power_info(instance, meta)
        settled = meta.get("phase")
        # The phase stays "powering" unless the outcome is definite, so teardown refuses a
        # stop or start that timed out or was interrupted between steps.
        meta["phase"] = "powering"
        self._write_meta(state, meta)
        try:
            if status == "Running":
                if operation == "poweroff":
                    self._mutating_lima(["stop", "--force", instance], timeout=120)
                else:
                    self._mutating_lima(["stop", instance], timeout=180)
                if self._instance_inventory(instance).get("status") != "Stopped":
                    raise DriverError("Lima instance did not stop")
            info = None
            if operation in ("poweron", "reboot"):
                if self._instance_inventory(instance).get("status") != "Running":
                    self._start(instance, state)
                info = self._power_info(instance, meta)
        except (ProcessTimeout, CleanupRequired):
            raise
        except Exception:
            meta["phase"] = settled
            self._write_meta(state, meta)
            raise
        meta["phase"] = settled
        self._write_meta(state, meta)
        return info

    def _power_info(self, instance, meta):
        info = self._inspect(instance)
        if meta.get("ipv4") not in (None, info["ipv4"]):
            raise DriverError("Lima assigned a different IPv4 after power on")
        return info

    def snapshot_create(self, instance, snapshot_id):
        """Clone the root disk under the run home; returns allocated GiB.

        Like a Hetzner snapshot of a running server, a running VM's clone is only
        crash-consistent; the worker powers off first."""
        self._require_lifecycle_owner()
        with self._locked():
            return self._snapshot_create(instance, snapshot_id)

    def _snapshot_create(self, instance, snapshot_id):
        self._refuse_guest_active(instance)
        _, meta = self._state(instance)
        source = self.home / instance / "disk"
        if source.is_symlink() or not source.is_file():
            raise DriverError("Lima root disk is missing")
        disk, record = self._snapshot_paths(snapshot_id)
        partial = disk.with_suffix(".partial")
        if os.path.lexists(disk) or os.path.lexists(record) or os.path.lexists(partial):
            raise AlreadyExists("Snapshot ID is already used")
        try:
            with self._journal("snapshot"):
                if self.guest.vm_type == "vz":
                    # APFS clonefile: atomic, instant and copy-on-write, so the source VM is unaffected.
                    argv = ["/bin/cp", "-c", str(source), str(partial)]
                else:
                    # A standalone qcow2 with no backing chain into the instance directory; -U reads
                    # a running VM's disk without its lock (crash-consistent, like the APFS clone).
                    argv = ["/usr/bin/qemu-img", "convert", "-U", "-O", "qcow2", str(source), str(partial)]
                self.runner.run(argv, env=self._env(), cwd=str(self.home), timeout=600)
                os.chmod(partial, 0o600)
                os.rename(partial, disk)
                _write_json(record, {"version": 1, "source": instance, "disk_gib": meta.get("disk_gib")})
        except ProcessTimeout:
            # Keep the journal and any partial clone until the copy is verified gone.
            raise CleanupRequired("Snapshot clone timed out; reconcile it before teardown")
        except Exception:
            for path in (partial, disk, record):
                with contextlib.suppress(FileNotFoundError):
                    path.unlink()
            raise
        return disk.stat().st_blocks * 512 / GIB

    def snapshot_delete(self, snapshot_id):
        self._require_lifecycle_owner()
        with self._locked():
            disk, record = self._snapshot_paths(snapshot_id)
            for path in (disk, record):
                with contextlib.suppress(FileNotFoundError):
                    path.unlink()

    def release_ipv4(self, ipv4):
        self._require_lifecycle_owner()
        with self._locked():
            path = self._address_path(ipv4)
            if not path.exists():
                return
            instance = _read_json(path).get("instance")
            if any(name == instance for name, _, _ in self._states()):
                raise DriverError("IPv4 is still assigned to an owned instance")
            path.unlink()

    def _start(self, instance, state):
        final = state / "final"
        if final.exists():
            final.unlink()
        enrollment = self.enroller_factory(state, self.home / instance)
        try:
            try:
                self._mutating_lima(["start", "--tty=false", "--timeout", "180s", instance], timeout=210,
                                    wrapper_instance=instance, port=enrollment.port)
            except ProcessTimeout:
                raise
            except DriverError as exc:
                hook_failure = state / "hook-failure"
                if hook_failure.is_file():
                    # The wrapper writes only its fixed error category, never guest data.
                    raise DriverError("Lima seed hook failed: " + hook_failure.read_text()[:100]) from exc
                raise
            # User-data (e.g. a product wake) may rotate the host key after the early
            # enrollment; keep the authenticated channel open until cloud-final reports.
            # A missing report or an unverifiable pin proves nothing about the guest, which
            # may still be running user-data: keep the VM and its non-settled phase.
            try:
                lima_seed.wait_for_final_enrollment(self.home, instance, state, FINAL_ENROLLMENT_TIMEOUT)
            except (lima_seed.SeedError, OSError, ValueError) as exc:
                raise CleanupRequired("The guest's final host key is unresolved; reconcile the VM") from exc
        finally:
            enrollment.close()
        if self.guest.vm_type == "qemu":
            _check_kvm_accelerated(self.home / instance)
        if not (state / "verified").is_file() or not (state / "iso.sha256").is_file():
            raise DriverError("NoCloud preparation or authenticated host-key enrollment was not verified")
        if lima_seed.digest(self.home / instance / "cidata.iso") != (state / "iso.sha256").read_text().strip():
            raise DriverError("The running NoCloud seed was not prepared by this driver")
        lima_seed.wait_for_authenticated_pin(self.home, instance, state, timeout=1)

    def ssh_argv(self, instance, *, user=lima_seed.USER, identity=None, options=()):
        """Build a strict, authenticated SSH command for this owned instance."""
        if not isinstance(user, str) or not re.fullmatch(r"[a-z_][a-z0-9_-]{0,31}", user):
            raise DriverError("Unsafe SSH user")
        if not isinstance(options, (list, tuple)) or not all(isinstance(value, str) for value in options):
            raise DriverError("Invalid SSH options")
        index = 0
        while index < len(options):
            option = options[index]
            if option in ("-N", "-T"):
                index += 1
                continue
            if option == "-o" and index + 1 < len(options):
                setting = options[index + 1]
                if (setting == "ExitOnForwardFailure=yes"
                        or re.fullmatch(r"ServerAlive(?:Interval|CountMax)=[1-9][0-9]{0,2}", setting)):
                    index += 2
                    continue
            if option == "-R" and index + 1 < len(options):
                forward = re.fullmatch(r"127\.0\.0\.1:([0-9]{1,5}):127\.0\.0\.1:([0-9]{1,5})",
                                       options[index + 1])
                if forward and all(1 <= int(port) <= 65535 for port in forward.groups()):
                    index += 2
                    continue
            raise DriverError("Unsupported or unsafe SSH option")
        state, _ = self._state(instance)
        lima_seed.wait_for_authenticated_pin(self.home, instance, state, timeout=1)
        item = self._instance_inventory(instance)
        port = item.get("sshLocalPort")
        if item.get("status") != "Running" or type(port) is not int or not 1 <= port <= 65535:
            raise DriverError("Instance is not running with a valid SSH forward")
        if item.get("sshAddress", "127.0.0.1") not in ("", "127.0.0.1"):
            raise DriverError("Lima SSH forward is not loopback")
        key = identity or self.home / "_config" / "user"
        return [
            "/usr/bin/ssh", "-F", "/dev/null", "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes", "-o", "UserKnownHostsFile=" + str(state / "known_hosts"),
            "-o", "GlobalKnownHostsFile=/dev/null", "-o", "HostKeyAlias=lima-" + instance,
            "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "ForwardAgent=no",
            "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "ConnectTimeout=10",
            "-i", str(key), "-p", str(port),
        ] + list(options) + [user + "@127.0.0.1"]

    def _ssh(self, instance, command, *, user=lima_seed.USER, identity=None, allowed=(0,), timeout=180,
             input_bytes=None):
        argv = self.ssh_argv(instance, user=user, identity=identity) + list(command)
        return self.runner.run(argv, env=self._env(), cwd=str(self.home), timeout=timeout, allowed=allowed,
                               input_bytes=input_bytes)

    def _inspect(self, instance):
        state, meta = self._state(instance)
        output = self._ssh(instance, ["cloud-init", "status", "--wait", "--format", "json"], allowed=(0, 2))
        try:
            status = json.loads(output)
            if status.get("status") != "done" or status.get("errors") or status.get("recoverable_errors"):
                raise ValueError()
            addresses = json.loads(self._ssh(instance, ["ip", "-j", "-4", "addr", "show"]))
            found = []
            for interface in addresses:
                for address in interface.get("addr_info", []):
                    ip = ipaddress.ip_address(address.get("local", ""))
                    if ip.version == 4 and ip in self.subnet and address.get("scope") == "global":
                        found.append(str(ip))
            if len(found) != 1:
                raise ValueError()
        except (ValueError, TypeError, AttributeError) as exc:
            raise DriverError("Cloud-init did not finish cleanly or guest IPv4 is ambiguous") from exc
        return {"id": instance, "name": meta["name"], "ipv4": found[0], "status": "running",
                "ssh_host_key": lima_seed.known_key(state / "known_hosts")}

    def inspect(self, instance):
        with self._locked():
            return self._inspect(instance)

    def _delete(self, instance, *, allow_missing=False, allow_creating_missing=False):
        state, meta = self._state(instance)
        instance_dir = self.home / instance
        if instance_dir.exists():
            self._instance_inventory(instance)
            meta["phase"] = "deleting"
            lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
            self._mutating_lima(["delete", "--force", instance], timeout=120)
            if instance_dir.exists() or any(item.get("name") == instance for item in self._inventory()):
                raise CleanupRequired("Owned instance remains after deletion")
        else:
            phase = meta.get("phase")
            if not allow_missing or (phase != "allocating" and not (allow_creating_missing and phase == "creating")):
                raise OwnershipError("Owned instance directory is missing; reconcile manually")
            if any(item.get("name") == instance for item in self._inventory()):
                raise CleanupRequired("Lima still reports the missing instance")
        self._retire(instance, state, meta)
        self._transient[instance] = (meta.get("server_id"), None)
        try:
            shutil.rmtree(state)
        finally:
            self._transient.pop(instance, None)

    def _retire(self, instance, state, meta):
        """Durably mark a verified-absent generation and give the harness its deletion receipt.

        A same-name restore may reuse the instance name only after this receipt. If it cannot
        be recorded, the state entry stays and teardown and reuse both fail closed."""
        meta["deleted"] = True
        self._write_meta(state, meta)
        retire = getattr(self.record, "retire_lima_instance", None)
        if retire is None or not meta.get("generation"):
            return
        try:
            retire(instance, meta["generation"])
        except Exception as exc:
            raise CleanupRequired("The deleted instance's harness receipt is unresolved; reconcile it") from exc

    # A VM left in one of these phases may still be running guest work (e.g. user-data after
    # an unreported final host key); external delete, power and snapshot requests are refused
    # and only internal cleanup of a definite failure may remove it.
    GUEST_ACTIVE_PHASES = ("starting", "powering", "stopping")

    def _refuse_guest_active(self, instance):
        if self._state(instance)[1].get("phase") in self.GUEST_ACTIVE_PHASES:
            raise CleanupRequired("The instance has an unresolved boot or power outcome; reconcile it first")

    def delete(self, instance):
        self._require_lifecycle_owner()
        with self._locked():
            self._refuse_guest_active(instance)
            self._delete(instance)

    def restart_for_validation(self, instance):
        """Stop/start only for first-boot validation, not a provider reboot API."""
        self._require_lifecycle_owner()
        with self._locked():
            state, meta = self._state(instance)
            meta["phase"] = "stopping"
            lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
            self._mutating_lima(["stop", instance], timeout=120)
            meta["phase"] = "starting"
            lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
            self._start(instance, state)
            info = self._inspect(instance)
            meta["phase"] = "running"
            lima_seed.atomic_write(state / "instance.json", json.dumps(meta, sort_keys=True).encode("utf-8"))
            return info

    def close(self):
        self._require_lifecycle_owner()
        if self.record is not None:
            raise UnsupportedFeature("A harness-owned run must be removed with vps-sim down")
        with self._locked():
            owned = set()
            for entry in (self.home / ".s").iterdir():
                self._state(entry.name)
                owned.add(entry.name)
            inventory = self._inventory()
            names = {item.get("name") for item in inventory}
            if not names.issubset(owned) or not self._instance_entries().issubset(owned):
                raise OwnershipError("Foreign instances found; refusing run cleanup")
            for instance in sorted(owned):
                self._refuse_guest_active(instance)
            for instance in sorted(owned):
                self._delete(instance, allow_missing=True)
            if self._inventory() or self._instance_entries():
                raise CleanupRequired("Lima inventory is not empty")
            networks = self.home / "_networks"
            if networks.exists() and any(path.name != self.network for path in networks.iterdir()):
                raise OwnershipError("Foreign network state found; refusing run cleanup")
            for pid_file in self.home.rglob("*.pid"):
                try:
                    pid = int(pid_file.read_text().strip())
                    if pid > 0:
                        os.kill(pid, 0)
                        raise CleanupRequired("An owned Lima PID is still live")
                except ProcessLookupError:
                    pass
                except (ValueError, PermissionError) as exc:
                    raise CleanupRequired("Cannot verify Lima process cleanup") from exc
            self._mutating_lima(["network", "delete", "--force", self.network])
            if any(item.get("name") == self.network for item in _parse_inventory(
                    self._lima(["network", "list", "--json"]))):
                raise CleanupRequired("Owned Lima network remains after deletion")
            self._check_owner()
            shutil.rmtree(self.home)
            self._closed = True


class LimaVmDriver:
    """Adapter for the emulator's VmDriver protocol; one instance per owned run."""

    def __init__(self, run):
        self.run = run
        self._lock = threading.RLock()

    @staticmethod
    def _valid_id(server_id):
        return type(server_id) is int and server_id > 0

    def _find(self, server_id):
        states = self.run._states()
        matches = [(name, state, meta) for name, state, meta in states if meta.get("server_id") == server_id]
        if len(matches) > 1:
            raise OwnershipError("Server ID has multiple owned instances")
        inventory = self.run._inventory()
        owned = {name for name, _, _ in states}
        directories = self.run._instance_entries()
        if not {item.get("name") for item in inventory}.issubset(owned) or not directories.issubset(owned):
            raise OwnershipError("An unowned instance prevents absence verification")
        return (matches[0] if matches else None), inventory

    def create(self, request):
        if not isinstance(request, vm_contract.VmCreateRequest) or not self._valid_id(request.server_id):
            raise vm_contract.DriverError("invalid_request")
        if (not all(isinstance(value, str) and value for value in
                    (request.name, request.server_type, request.location, request.image, request.architecture))
                or not isinstance(request.ssh_public_keys, tuple)
                or (request.user_data is not None and not isinstance(request.user_data, str))):
            raise vm_contract.DriverError("invalid_request")
        if request.architecture != self.run.guest.api_arch or request.image != "ubuntu-24.04":
            raise vm_contract.DriverError("unsupported")
        with self._lock:
            try:
                info = self.run.create(
                    request.name, server_id=request.server_id, user_data=request.user_data,
                    ssh_public_keys=request.ssh_public_keys, cpus=request.cpus,
                    memory_mib=request.memory_mib, disk_gib=request.disk_gib,
                    snapshot_id=request.snapshot_id, ipv4=request.ipv4,
                )
            except AddressUnavailable as exc:
                raise vm_contract.DriverError("address_unavailable") from exc
            except SnapshotUnavailable as exc:
                raise vm_contract.DriverError("snapshot_unavailable") from exc
            except AlreadyExists as exc:
                raise vm_contract.DriverError("already_exists", outcome_unknown=True) from exc
            except CleanupRequired as exc:
                raise vm_contract.DriverError("create_unresolved", outcome_unknown=True) from exc
            except OwnershipError as exc:
                raise vm_contract.DriverError("create_unresolved", outcome_unknown=True) from exc
            except UnsupportedFeature as exc:
                raise vm_contract.DriverError("unsupported") from exc
            except (DriverError, UnicodeError) as exc:
                raise vm_contract.DriverError("create_failed") from exc
            except Exception as exc:
                raise vm_contract.DriverError("create_unresolved", outcome_unknown=True) from exc
            expected = vm_contract.VmInfo(request.server_id, "running", info["ipv4"])
            try:
                if self.inspect(request.server_id) != expected:
                    raise DriverError("Created VM is not immediately inspectable")
            except Exception as exc:
                raise vm_contract.DriverError("create_unresolved", outcome_unknown=True) from exc
            return expected

    BOOTING = ("allocating", "creating", "starting")
    SETTLING = ("powering", "stopping")

    def inspect(self, server_id):
        """Read-only; never waits for the run lock, so it stays responsive while a VM boots."""
        if not self._valid_id(server_id):
            raise vm_contract.DriverError("invalid_request")
        try:
            states, owned, pending, inventory, directories, mutating = self.run.read_view()
            matches = [(name, state, meta) for name, state, meta in states if meta.get("server_id") == server_id]
            in_flight = [status for pending_id, status in pending.values() if pending_id == server_id]
            if len(matches) > 1:
                raise OwnershipError("Server ID has multiple owned instances")
            if not {item.get("name") for item in inventory}.issubset(owned) or not directories.issubset(owned):
                raise OwnershipError("An unowned instance prevents absence verification")
            if len(matches) + len(in_flight) > 1:
                raise OwnershipError("Server ID has multiple owned instances")
            if in_flight:
                status = in_flight[0]
                return None if status is None else vm_contract.VmInfo(server_id, status, None)
            if not matches:
                return None
            instance, _, meta = matches[0]
            phase = meta.get("phase")
            items = [item for item in inventory if item.get("name") == instance]
            if mutating and phase in self.BOOTING:
                return vm_contract.VmInfo(server_id, "initializing", None)
            if mutating and phase == "deleting":
                return vm_contract.VmInfo(server_id, "off", None)
            if not items:
                if not (self.run.home / instance).exists() and phase == "allocating":
                    return None
                raise DriverError("Cannot determine whether the VM exists")
            if len(items) != 1:
                raise DriverError("Ambiguous Lima instance")
            item = items[0]
            if item.get("dir") != str(self.run.home / instance) or item.get("vmType") != self.run.guest.vm_type \
                    or item.get("arch") != self.run.guest.lima_arch:
                raise OwnershipError("Lima inventory does not match the owned instance")
            status = item.get("status")
            if mutating and phase in self.SETTLING:
                return vm_contract.VmInfo(server_id, "off" if status == "Stopped" else "initializing", None)
            if status == "Running":
                info = self.run._inspect(instance)
                return vm_contract.VmInfo(server_id, "running", info["ipv4"])
            if status == "Stopped":
                return vm_contract.VmInfo(server_id, "off", None)
            if status in ("Uninitialized", "Installing"):
                return vm_contract.VmInfo(server_id, "initializing", None)
            raise DriverError("Lima instance status is unresolved")
        except Exception as exc:
            raise vm_contract.DriverError("inspect_failed", outcome_unknown=True) from exc

    def delete(self, server_id):
        if not self._valid_id(server_id):
            raise vm_contract.DriverError("invalid_request")
        with self._lock:
            try:
                with self.run._locked():
                    match, _ = self._find(server_id)
                    if match is None:
                        return
                    instance, _, _ = match
                    self.run._refuse_guest_active(instance)
                    self.run._delete(instance, allow_missing=True)
            except Exception as exc:
                raise vm_contract.DriverError("delete_failed", outcome_unknown=True) from exc


    def _owned_instance(self, server_id):
        match, _ = self._find(server_id)
        if match is None:
            raise vm_contract.DriverError("not_found")
        return match[0]

    def power(self, server_id, operation):
        if not self._valid_id(server_id):
            raise vm_contract.DriverError("invalid_request")
        with self._lock:
            try:
                with self.run._locked():
                    instance = self._owned_instance(server_id)
                    info = self.run._power(instance, operation)
            except vm_contract.DriverError:
                raise
            except UnsupportedFeature as exc:
                raise vm_contract.DriverError("unsupported") from exc
            except Exception as exc:
                raise vm_contract.DriverError("power_failed", outcome_unknown=True) from exc
            if info is None:
                return vm_contract.VmInfo(server_id, "off", None)
            return vm_contract.VmInfo(server_id, "running", info["ipv4"])

    def snapshot_create(self, server_id, snapshot_id):
        if not self._valid_id(server_id) or not self._valid_id(snapshot_id):
            raise vm_contract.DriverError("invalid_request")
        with self._lock:
            try:
                with self.run._locked():
                    size = self.run._snapshot_create(self._owned_instance(server_id), snapshot_id)
            except vm_contract.DriverError:
                raise
            except AlreadyExists as exc:
                raise vm_contract.DriverError("invalid_request") from exc
            except CleanupRequired as exc:
                raise vm_contract.DriverError("snapshot_failed", outcome_unknown=True) from exc
            except Exception as exc:
                raise vm_contract.DriverError("snapshot_failed") from exc
            return vm_contract.SnapshotInfo(snapshot_id, size)

    def snapshot_delete(self, snapshot_id):
        if not self._valid_id(snapshot_id):
            raise vm_contract.DriverError("invalid_request")
        with self._lock:
            try:
                self.run.snapshot_delete(snapshot_id)
            except Exception as exc:
                raise vm_contract.DriverError("snapshot_delete_failed", outcome_unknown=True) from exc

    def release_ipv4(self, ipv4):
        with self._lock:
            try:
                self.run.release_ipv4(ipv4)
            except Exception as exc:
                raise vm_contract.DriverError("address_in_use") from exc


@dataclass(frozen=True)
class CommandResult:
    returncode: int
    output: str


_GUEST_EXEC = r"""
import os
import subprocess

header = bytearray()
while len(header) < 10:
    char = os.read(0, 1)
    if not char:
        raise SystemExit(125)
    if char == b'\n':
        break
    header.extend(char)
else:
    raise SystemExit(125)
if not header.isdigit() or int(header) > 262144:
    raise SystemExit(125)
size = int(header)
chunks = []
while size:
    chunk = os.read(0, min(size, 65536))
    if not chunk:
        raise SystemExit(125)
    chunks.append(chunk)
    size -= len(chunk)
read_fd, write_fd = os.pipe()
child = subprocess.Popen([{shell}, '/dev/fd/' + str(read_fd)], stdin=0, stdout=1,
                         stderr={stderr}, pass_fds=(read_fd,))
os.close(read_fd)
try:
    with os.fdopen(write_fd, 'wb') as stream:
        stream.write(b''.join(chunks))
except BrokenPipeError:
    pass
status = child.wait()
if status < 0:
    status = 128 - status
os.write(1, b'\n' + {marker} + str(status).encode('ascii') + b'\n')
"""


class RunnerVm:
    """Run-owned runner with authenticated SSH and stdin-only command payloads."""

    def __init__(self, run, instance, ipv4, root_key):
        self.run = run
        self.instance = instance
        self.ipv4 = ipv4
        self.root_key = Path(root_key)
        self.cli_path = RUNNER_DIR + "/bin/selfrun"
        self.cli_sha256 = None
        self.emulator_url = None
        self._forwards = []

    @classmethod
    def create(cls, run, *, cpus=2, memory_mib=4096, disk_gib=12):
        if run.record is None or run.owner.get("manager") != "harness" or run.network != "n":
            raise OwnershipError("The runner requires a harness-owned Lima run")
        key = run.home / "_home" / "runner-root"
        with run._locked():
            if os.path.lexists(key) or os.path.lexists(str(key) + ".pub"):
                raise AlreadyExists("Runner key already exists")
            run.runner.run(["/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "",
                            "-C", "vps-sim-runner-root", "-f", str(key)],
                           env=run._env(), cwd=str(run.home), timeout=30)
            info = key.lstat()
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise OwnershipError("Runner private key is not private and owned")
            public = Path(str(key) + ".pub").read_text(encoding="ascii").strip()
            _public_keys([public])
        info = run.create("r", ssh_public_keys=[public], cpus=cpus, memory_mib=memory_mib,
                          disk_gib=disk_gib, _runner=True)
        return cls(run, info["id"], info["ipv4"], key)

    def _command(self, script, *, user, identity, timeout, input_bytes, merge_stderr):
        if (not isinstance(script, str) or "\0" in script
                or (input_bytes is not None and not isinstance(input_bytes, bytes))):
            raise DriverError("Invalid runner command or input")
        body = script.encode("utf-8")
        if len(body) > 262144:
            raise DriverError("Runner command is too large")
        marker = ("vps-sim-status-" + secrets.token_hex(16) + ":").encode("ascii")
        loader = _GUEST_EXEC.format(
            shell=repr("/bin/bash" if merge_stderr else "/bin/sh"),
            stderr="subprocess.STDOUT" if merge_stderr else "subprocess.DEVNULL",
            marker=repr(marker),
        )
        framed = str(len(body)).encode("ascii") + b"\n" + body + (input_bytes or b"")
        raw = self.run._ssh(
            self.instance, ["/usr/bin/python3", "-c", shlex.quote(loader)],
            user=user, identity=identity, timeout=timeout, input_bytes=framed,
        )
        output, separator, suffix = raw.rpartition(b"\n" + marker)
        if not separator or not re.fullmatch(rb"(?:0|[1-9][0-9]{0,2})\n", suffix):
            raise DriverError("Runner command did not return a valid status")
        code = int(suffix[:-1])
        if code > 255:
            raise DriverError("Runner command returned an invalid status")
        return code, output

    def root(self, command, *, input_bytes=None, timeout=180, allowed=(0,)):
        code, output = self._command(command, user="root", identity=self.root_key,
                                     timeout=timeout, input_bytes=input_bytes, merge_stderr=False)
        if code not in allowed:
            raise DriverError("Runner root command failed (exit {})".format(code))
        return output

    def sh(self, script, *, timeout=300, input_bytes=None):
        code, output = self._command(script, user=lima_seed.USER, identity=None,
                                     timeout=timeout, input_bytes=input_bytes, merge_stderr=True)
        return CommandResult(code, output.decode("utf-8", "replace"))

    def check(self, script, *, timeout=300, what="runner command"):
        result = self.sh(script, timeout=timeout)
        if result.returncode:
            raise DriverError("{} failed (exit {})".format(what, result.returncode))
        return result.output

    def upload(self, data, remote, *, mode="0600", timeout=600):
        if (not isinstance(data, bytes) or not isinstance(remote, str)
                or not remote.startswith(RUNNER_DIR + "/") or len(remote) > 1024
                or any(not re.fullmatch(r"[A-Za-z0-9_.-]+", part) or part in (".", "..")
                       for part in remote[len(RUNNER_DIR) + 1:].split("/"))
                or not isinstance(mode, str) or not re.fullmatch(r"0[0-7]{3}", mode)):
            raise DriverError("Unsafe runner upload")
        expected = hashlib.sha256(data).hexdigest()
        temporary = remote + ".part-" + secrets.token_hex(8)
        script = ("set -euo pipefail; umask 077; mkdir -p -- {directory}; cat > {temporary}; "
                  "chmod {mode} {temporary}; printf '%s  %s\\n' {digest} {temporary} | "
                  "sha256sum -c --quiet; mv -f -- {temporary} {destination}; sha256sum {destination}").format(
                      directory=shlex.quote(remote.rsplit("/", 1)[0]), temporary=shlex.quote(temporary),
                      mode=mode, digest=shlex.quote(expected), destination=shlex.quote(remote))
        result = self.sh(script, timeout=timeout, input_bytes=data)
        if result.returncode or result.output.split()[:1] != [expected]:
            raise DriverError("Runner upload failed or its SHA256 did not match")
        return expected

    def facts(self):
        output = self.check("uname -m; . /etc/os-release; echo \"$VERSION_ID\"", what="runner facts").split()
        return {"machine": output[0] if output else "", "ubuntu": output[1] if len(output) > 1 else ""}

    def reverse_forward(self, remote_port, local_port):
        """Record a strict SSH reverse forward before returning its ready handle."""
        if any(type(port) is not int or not 1 <= port <= 65535 for port in (remote_port, local_port)):
            raise DriverError("Invalid reverse-forward port")
        if self.run.record is None:
            raise OwnershipError("A reverse forward needs a harness manifest")
        spec = "127.0.0.1:{}:127.0.0.1:{}".format(remote_port, local_port)
        argv = self.run.ssh_argv(self.instance, options=(
            "-T", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3", "-R", spec,
        )) + ["printf 'SELFRUN_FORWARD_READY\\n'; cat >/dev/null"]
        process = None
        with self.run._locked():
            marker = self.run.home / ".operation.json"
            _write_json(marker, {"version": 1, "run_id": self.run.run_id, "operation": "ssh-forward"})
            try:
                process = subprocess.Popen(
                    argv, env=self.run._env(), cwd=str(self.run.home), stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, start_new_session=True,
                )
                fingerprint = self.run.runner.run(
                    ["/bin/ps", "-o", "lstart=", "-o", "command=", "-p", str(process.pid)],
                    env=self.run._env(), cwd=str(self.run.home), timeout=10,
                ).decode("utf-8", "replace").strip()
                if not fingerprint or process.poll() is not None:
                    raise DriverError("SSH reverse forward exited before it could be recorded")
                self.run.record({"kind": "process", "role": "emulator-forward", "pid": process.pid,
                                 "fingerprint": fingerprint})
                marker.unlink()
            except BaseException:
                if process is not None and process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=10)
                    except subprocess.TimeoutExpired as exc:
                        raise CleanupRequired("SSH reverse forward needs reconciliation") from exc
                if marker.exists():
                    marker.unlink()
                raise
        try:
            deadline = time.monotonic() + 30
            ready = bytearray()
            while b"\n" not in ready and time.monotonic() < deadline:
                if process.poll() is not None:
                    raise DriverError("SSH reverse forward exited before becoming ready")
                readable, _, _ = select.select([process.stdout], [], [], max(0, deadline - time.monotonic()))
                if readable:
                    data = os.read(process.stdout.fileno(), 64)
                    if not data:
                        break
                    ready.extend(data)
                    if len(ready) > 64:
                        break
            if bytes(ready) != b"SELFRUN_FORWARD_READY\n" or process.poll() is not None:
                raise DriverError("SSH reverse forward did not become ready")
        except BaseException:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired as exc:
                    raise CleanupRequired("SSH reverse forward needs reconciliation") from exc
            raise
        self._forwards.append(process)
        return process, argv

    def close(self):
        for process in reversed(self._forwards):
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired as exc:
                    raise CleanupRequired("SSH reverse forward needs reconciliation") from exc
            if process.stdin:
                process.stdin.close()
            if process.stdout:
                process.stdout.close()
        self._forwards.clear()


def _runner_cli_bytes(path):
    try:
        fd = os.open(os.fspath(path), os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
        with os.fdopen(fd, "rb") as stream:
            info = os.fstat(stream.fileno())
            if not stat.S_ISREG(info.st_mode) or not 64 <= info.st_size <= 512 * 1024 * 1024:
                raise ValueError()
            data = stream.read()
        if (data[:4] != b"\x7fELF" or data[4:6] != b"\x02\x01"
                or data[6] != 1 or int.from_bytes(data[16:18], "little") not in (2, 3)
                or int.from_bytes(data[18:20], "little") != 183):
            raise ValueError()
        return data
    except (OSError, TypeError, ValueError) as exc:
        raise DriverError("Runner CLI must be a regular Linux ARM64 executable") from exc


def start_runner(context, runner_cli, emulator_url=None):
    """Create the reserved runner, upload the CLI, and expose its pinned SSH."""
    from harness.runs import RunError
    try:
        adapter = getattr(context, "driver", None)
        run = getattr(adapter, "run", None)
        if (not isinstance(run, LimaRun) or str(run.home) != context.lima_home or run.network != context.network
                or getattr(context, "runner", None) is not None):
            raise OwnershipError("Start the run's Lima driver before its runner")
        if emulator_url is not None:
            endpoint = urlsplit(emulator_url)
            if (endpoint.scheme != "http" or endpoint.hostname != "127.0.0.1"
                    or not endpoint.port or endpoint.path != "/v1/" or endpoint.query or endpoint.fragment
                    or endpoint.username is not None or endpoint.password is not None):
                raise DriverError("The emulator must use a literal-loopback HTTP /v1/ URL")
        data = _runner_cli_bytes(runner_cli)
        runner = RunnerVm.create(run)
        context.runner = runner
        runner.emulator_url = emulator_url
        runner.cli_sha256 = runner.upload(data, runner.cli_path, mode="0700")
        runner.check(shlex.quote(runner.cli_path) + " --version", timeout=120, what="runner CLI")
        return runner
    except RunError:
        raise
    except (DriverError, OSError, TypeError, UnicodeError, ValueError) as exc:
        raise RunError("Runner setup failed: {}".format(exc)) from exc


def create_run_driver(context, *, runner=None, limactl=None, enroller_factory=_EnrollmentServer):
    """Create the #472 harness driver; the harness owns run teardown."""
    from harness.runs import RunError
    try:
        run = LimaRun.from_context(context, runner=runner, limactl=limactl, enroller_factory=enroller_factory)
    except DriverError as exc:
        raise RunError("Lima driver setup failed: " + str(exc)) from exc
    except RunError:
        raise
    except Exception as exc:
        raise RunError("Lima driver setup failed; reconcile the recorded run") from exc
    return LimaVmDriver(run)
