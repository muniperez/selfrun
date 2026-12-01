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


class VmDriver(Protocol):
    def create(self, request: VmCreateRequest) -> VmInfo:
        ...

    def inspect(self, server_id: int) -> Optional[VmInfo]:
        ...

    def delete(self, server_id: int) -> None:
        ...


class FakeVmDriver:
    """A deterministic fake; no processes, VMs, network, or disk writes."""

    def __init__(self) -> None:
        self._lock = RLock()
        self._vms: Dict[int, VmInfo] = {}
        self._requests: Dict[int, VmCreateRequest] = {}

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
        with self._lock:
            if request.server_id in self._vms:
                raise DriverError("already_exists")
            info = VmInfo(request.server_id, "running", self._address(request.server_id))
            self._vms[request.server_id] = info
            self._requests[request.server_id] = request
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

    def inspect_request(self, server_id: int) -> Optional[VmCreateRequest]:
        """Test-only access to the in-memory bootstrap request."""
        with self._lock:
            return self._requests.get(server_id)
