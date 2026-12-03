# SPDX-License-Identifier: MPL-2.0
"""Provider-independent VM driver contract and in-memory fake."""

from dataclasses import dataclass, field
from ipaddress import IPv4Address
from threading import RLock
from typing import Dict, Literal, Optional, Protocol, Tuple


@dataclass(frozen=True)
class VmCreateRequest:
    server_id: int
    name: str
    server_type: str
    location: str
    image: str
    architecture: str
    cpus: int
    memory_mib: int
    disk_gib: int
    ssh_public_keys: Tuple[str, ...] = field(repr=False)
    user_data: Optional[str] = field(repr=False)
    # Optional lifecycle inputs: the API-owned snapshot to restore the root disk
    # from, and a retained IPv4 previously reported by this driver.
    snapshot_id: Optional[int] = None
    ipv4: Optional[str] = None


@dataclass(frozen=True)
class VmInfo:
    server_id: int
    status: Literal["initializing", "running", "off"]
    ipv4: Optional[str]


class DriverError(Exception):
    def __init__(self, code: str, *, outcome_unknown: bool = False):
        super().__init__(code)
        self.code = code
        self.outcome_unknown = outcome_unknown


PowerOperation = Literal["shutdown", "poweroff", "poweron", "reboot"]


@dataclass(frozen=True)
class SnapshotInfo:
    snapshot_id: int
    size_gib: float


class VmDriver(Protocol):
    def create(self, request: VmCreateRequest) -> VmInfo:
        ...

    def inspect(self, server_id: int) -> Optional[VmInfo]:
        ...

    def delete(self, server_id: int) -> None:
        ...


class VmLifecycleDriver(VmDriver, Protocol):
    """Optional power, root-snapshot and retained-address capabilities.

    The API checks for each method and fails unsupported calls explicitly."""

    def power(self, server_id: int, operation: PowerOperation) -> VmInfo:
        ...

    def snapshot_create(self, server_id: int, snapshot_id: int) -> SnapshotInfo:
        ...

    def snapshot_delete(self, snapshot_id: int) -> None:
        ...

    def release_ipv4(self, ipv4: str) -> None:
        ...


class FakeVmDriver:
    """A deterministic fake; no processes, VMs, network, or disk writes."""

    def __init__(self) -> None:
        self._lock = RLock()
        self._vms: Dict[int, VmInfo] = {}
        self._requests: Dict[int, VmCreateRequest] = {}
        self._snapshots: Dict[int, int] = {}
        self._retained: set = set()

    def create(self, request: VmCreateRequest) -> VmInfo:
        if (
            type(request.server_id) is not int
            or request.server_id < 1
            or any(type(value) is not int or value <= 0 for value in
                   (request.cpus, request.memory_mib, request.disk_gib))
            or any(not isinstance(value, str) or not value for value in
                   (request.name, request.server_type, request.location,
                    request.image, request.architecture))
            or not isinstance(request.ssh_public_keys, tuple)
            or any(not isinstance(key, str) or not key for key in request.ssh_public_keys)
            or (request.user_data is not None and not isinstance(request.user_data, str))
        ):
            raise DriverError("invalid_request")
        if request.server_id > 131070:
            raise DriverError("capacity")
        if request.snapshot_id is not None and (type(request.snapshot_id) is not int or request.snapshot_id < 1):
            raise DriverError("invalid_request")
        with self._lock:
            if request.server_id in self._vms:
                raise DriverError("already_exists")
            if request.snapshot_id is not None:
                source = self._snapshots.get(request.snapshot_id)
                if source is None or request.disk_gib < source:
                    raise DriverError("snapshot_unavailable")
            if request.ipv4 is not None:
                if request.ipv4 not in self._retained or any(
                        vm.ipv4 == request.ipv4 for vm in self._vms.values()):
                    raise DriverError("address_unavailable")
                ip = request.ipv4
            else:
                ip = self._address(request.server_id)
            info = VmInfo(request.server_id, "running", ip)
            self._vms[request.server_id] = info
            self._requests[request.server_id] = request
            self._retained.add(ip)
            return info

    def planned_ipv4(self, server_id: int) -> Optional[str]:
        """Optional hook: an address known before create completes, as Hetzner reports at create."""
        return self._address(server_id) if 0 < server_id <= 131070 else None

    @staticmethod
    def _address(server_id: int) -> str:
        return str(IPv4Address(int(IPv4Address("198.18.0.0")) + server_id))

    def inspect(self, server_id: int) -> Optional[VmInfo]:
        with self._lock:
            return self._vms.get(server_id)

    def delete(self, server_id: int) -> None:
        with self._lock:
            self._vms.pop(server_id, None)
            self._requests.pop(server_id, None)

    def power(self, server_id: int, operation: str) -> VmInfo:
        with self._lock:
            vm = self._vms.get(server_id)
            if vm is None:
                raise DriverError("not_found")
            if operation in ("shutdown", "poweroff"):
                info = VmInfo(server_id, "off", None)
            elif operation == "poweron":
                info = VmInfo(server_id, "running", self._requests[server_id].ipv4 or self._address(server_id))
            elif operation == "reboot":
                if vm.status != "running":
                    raise DriverError("not_running")
                info = vm
            else:
                raise DriverError("unsupported")
            self._vms[server_id] = info
            return info

    def snapshot_create(self, server_id: int, snapshot_id: int) -> SnapshotInfo:
        with self._lock:
            if server_id not in self._vms:
                raise DriverError("not_found")
            if type(snapshot_id) is not int or snapshot_id < 1 or snapshot_id in self._snapshots:
                raise DriverError("invalid_request")
            disk = self._requests[server_id].disk_gib
            self._snapshots[snapshot_id] = disk
            return SnapshotInfo(snapshot_id, float(disk) / 4)

    def snapshot_delete(self, snapshot_id: int) -> None:
        with self._lock:
            self._snapshots.pop(snapshot_id, None)

    def release_ipv4(self, ipv4: str) -> None:
        with self._lock:
            if any(vm.ipv4 == ipv4 for vm in self._vms.values()):
                raise DriverError("address_in_use")
            self._retained.discard(ipv4)

    def inspect_request(self, server_id: int) -> Optional[VmCreateRequest]:
        """Test-only access to the in-memory bootstrap request."""
        with self._lock:
            return self._requests.get(server_id)
