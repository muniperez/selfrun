# SPDX-License-Identifier: MPL-2.0
"""Injectable host access so preflight and teardown can be unit-tested."""

import os
import platform
import shutil
import subprocess
from dataclasses import dataclass
from typing import Mapping, Optional, Sequence


@dataclass(frozen=True)
class Result:
    returncode: int
    stdout: str = ""
    stderr: str = ""

    @property
    def ok(self) -> bool:
        return self.returncode == 0


class Host:
    def run(self, argv: Sequence[str], env: Optional[Mapping[str, str]] = None,
            timeout: float = 30, cwd: Optional[str] = None) -> Result:
        try:
            done = subprocess.run(list(argv), env=None if env is None else dict(env), cwd=cwd,
                                  stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE, timeout=timeout, check=False)
        except FileNotFoundError:
            return Result(127, "", "not found")
        except subprocess.TimeoutExpired:
            return Result(124, "", "timed out")
        except OSError as error:
            return Result(126, "", type(error).__name__)
        return Result(done.returncode, done.stdout.decode("utf-8", "replace"),
                      done.stderr.decode("utf-8", "replace"))

    def which(self, name: str, path: Optional[str] = None) -> Optional[str]:
        return shutil.which(name, path=path)

    def environ(self) -> Mapping[str, str]:
        return os.environ

    def system(self) -> str:
        return platform.system()

    def machine(self) -> str:
        return platform.machine()

    def mac_version(self) -> str:
        return platform.mac_ver()[0]

    def disk_usage(self, path: str):
        """(total, free) bytes of the volume holding path."""
        usage = shutil.disk_usage(path)
        return usage.total, usage.free

    def read_text(self, path: str) -> Optional[str]:
        try:
            with open(path, encoding="utf-8") as handle:
                return handle.read()
        except (OSError, UnicodeDecodeError):
            return None

    def kvm_api_version(self, device: str = "/dev/kvm"):
        """(KVM API version, None) if `device` opens read/write, else (None, reason)."""
        import fcntl
        try:
            fd = os.open(device, os.O_RDWR | os.O_CLOEXEC)
        except OSError as error:
            return None, "{}: {}".format(device, error.strerror or type(error).__name__)
        try:
            return fcntl.ioctl(fd, 0xAE00), None  # KVM_GET_API_VERSION
        except OSError as error:
            return None, "KVM_GET_API_VERSION: {}".format(error.strerror or type(error).__name__)
        finally:
            os.close(fd)

    def is_executable(self, path: str) -> bool:
        return os.path.isfile(path) and os.access(path, os.X_OK)

    def realpath(self, path: str) -> str:
        return os.path.realpath(path)
