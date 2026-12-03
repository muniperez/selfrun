# SPDX-License-Identifier: MPL-2.0
"""macOS Unix-socket path budgets for an isolated Lima home.

macOS `sockaddr_un.sun_path` is 104 bytes including the terminating NUL, and
stock Lima 2.3.0 rejects any socket path of 104 bytes or more. Lengths are
measured in encoded bytes, not characters.
"""

import os
from dataclasses import dataclass
from typing import Iterable, List, Tuple

SUN_PATH_LIMIT = 104
# Lima checks this conservative name instead of the live ssh.sock path.
LIMA_RESERVED_SSH_SUFFIX = "ssh.sock.1234567890123456"
INSTANCE_SOCKETS = ("ha.sock", "ssh.sock", LIMA_RESERVED_SSH_SUFFIX)
NETWORK_SOCKET_SUFFIXES = ("_qemu.sock", "_ep.sock", "_fd.sock")

# Planned names for one run. Each run has its own LIMA_HOME, so these only need
# to be unique within that run.
LIMA_HOME_SLOT_BYTES = 1
RUNNER_INSTANCE = "r"
SERVER_INSTANCE_NAME_BYTES = 5
NETWORK_NAME = "n"


def byte_length(path: str) -> int:
    return len(os.fsencode(path))


@dataclass(frozen=True)
class SocketPath:
    label: str
    path: str

    @property
    def length(self) -> int:
        return byte_length(self.path)

    @property
    def ok(self) -> bool:
        return self.length < SUN_PATH_LIMIT


def lima_socket_paths(lima_home: str, instances: Iterable[str], networks: Iterable[str]) -> List[SocketPath]:
    home = lima_home.rstrip("/")
    paths = []
    for instance in instances:
        for name in INSTANCE_SOCKETS:
            label = "reserved ssh" if name == LIMA_RESERVED_SSH_SUFFIX else name
            paths.append(SocketPath("{} {}".format(instance, label), "{}/{}/{}".format(home, instance, name)))
    for network in networks:
        for suffix in NETWORK_SOCKET_SUFFIXES:
            paths.append(SocketPath(
                "network {} {}".format(network, suffix.lstrip("_")),
                "{}/_networks/{}/{}{}".format(home, network, network, suffix)))
    return paths


def max_instance_name_bytes(lima_home: str) -> int:
    return SUN_PATH_LIMIT - 1 - byte_length(lima_home.rstrip("/")) - 2 - len(LIMA_RESERVED_SSH_SUFFIX)


def max_network_name_bytes(lima_home: str) -> int:
    longest = max(len(s) for s in NETWORK_SOCKET_SUFFIXES)
    fixed = byte_length(lima_home.rstrip("/")) + len("/_networks/") + len("/") + longest
    return (SUN_PATH_LIMIT - 1 - fixed) // 2


def max_artifacts_root_bytes(instance_bytes: int = SERVER_INSTANCE_NAME_BYTES,
                             network_bytes: int = len(NETWORK_NAME),
                             slot_bytes: int = LIMA_HOME_SLOT_BYTES) -> int:
    """Longest `<checkout>/.local/artifacts` that fits the planned names."""
    by_instance = SUN_PATH_LIMIT - 1 - 2 - instance_bytes - len(LIMA_RESERVED_SSH_SUFFIX)
    longest = max(len(s) for s in NETWORK_SOCKET_SUFFIXES)
    by_network = SUN_PATH_LIMIT - 1 - len("/_networks/") - 1 - 2 * network_bytes - longest
    return min(by_instance, by_network) - 1 - slot_bytes


def planned_socket_paths(artifacts_root: str,
                         instance_bytes: int = SERVER_INSTANCE_NAME_BYTES) -> Tuple[str, List[SocketPath]]:
    """Socket paths for the longest names a run will use under artifacts_root."""
    home = "{}/{}".format(artifacts_root.rstrip("/"), "x" * LIMA_HOME_SLOT_BYTES)
    instances = [RUNNER_INSTANCE, "s" * instance_bytes]
    return home, lima_socket_paths(home, instances, [NETWORK_NAME])
