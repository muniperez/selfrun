# SPDX-License-Identifier: MPL-2.0
"""Host platform selection for the Lima VM backend.

Guests always match the host architecture: hardware virtualization only, never
emulation. Each supported host maps to one Lima `vmType`, one pinned Ubuntu
24.04 cloud image and the matching simulator catalog entries. Anything else
fails with `UnsupportedPlatform`.
"""

from dataclasses import dataclass, field
import platform as _platform
from typing import Mapping, Optional, Tuple

UBUNTU_RELEASE = "https://cloud-images.ubuntu.com/releases/noble/release-20261017/"


class UnsupportedPlatform(RuntimeError):
    pass


@dataclass(frozen=True)
class GuestPlatform:
    key: str
    host_system: str
    host_machines: Tuple[str, ...]
    vm_type: str
    lima_arch: str          # Lima `arch` and guest `uname -m`
    api_arch: str           # Hetzner API `architecture`
    container_platform: str  # Docker/OCI and seed `architecture`
    oci_arch: str
    dotnet_rid: str
    elf_machine: int
    server_type: str        # simulator catalog server type for this architecture
    image_url: str
    image_sha256: str
    vm_opts: Mapping = field(default_factory=dict)
    # Snapshot file name suffix; the Lima disk format differs per vmType.
    snapshot_suffix: str = ".raw"

    @property
    def image(self):
        return {"location": self.image_url, "arch": self.lima_arch, "digest": "sha256:" + self.image_sha256}


MACOS_VZ_ARM64 = GuestPlatform(
    key="macos-vz-arm64", host_system="Darwin", host_machines=("arm64",), vm_type="vz",
    lima_arch="aarch64", api_arch="arm", container_platform="linux/arm64", oci_arch="arm64",
    dotnet_rid="linux-arm64", elf_machine=0xB7, server_type="cax11",
    image_url=UBUNTU_RELEASE + "ubuntu-24.04-server-cloudimg-arm64.img",
    image_sha256="50e24e1fb79e89116e939d90aa7738f7af48c442fa1bc2510131e0b39c50348e",
    vm_opts={"vz": {"diskImageFormat": "raw"}}, snapshot_suffix=".raw",
)

LINUX_KVM_AMD64 = GuestPlatform(
    key="linux-kvm-amd64", host_system="Linux", host_machines=("x86_64", "amd64"), vm_type="qemu",
    lima_arch="x86_64", api_arch="x86", container_platform="linux/amd64", oci_arch="amd64",
    dotnet_rid="linux-x64", elf_machine=0x3E, server_type="cx23",
    image_url=UBUNTU_RELEASE + "ubuntu-24.04-server-cloudimg-amd64.img",
    image_sha256="04e8f2461a16a44e78a370284471f29616cdd9baf1893df25807b71f985b6c94",
    snapshot_suffix=".qcow2",
)

PLATFORMS = (MACOS_VZ_ARM64, LINUX_KVM_AMD64)


def select(system: str, machine: str) -> GuestPlatform:
    for candidate in PLATFORMS:
        if system == candidate.host_system and machine in candidate.host_machines:
            return candidate
    raise UnsupportedPlatform(
        "{} {} is unsupported; supported hosts are Apple Silicon macOS (Lima vz) and "
        "x86_64 Linux with KVM (Lima qemu)".format(system, machine))


def current(system: Optional[str] = None, machine: Optional[str] = None) -> GuestPlatform:
    return select(system or _platform.system(), machine or _platform.machine())


def check_elf(data: bytes, guest: GuestPlatform) -> bool:
    """A 64-bit ELF for the guest architecture."""
    return (len(data) >= 20 and data[:4] == b"\x7fELF" and data[4] == 2
            and int.from_bytes(data[18:20], "little") == guest.elf_machine)
