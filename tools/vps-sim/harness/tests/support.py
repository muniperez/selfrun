# SPDX-License-Identifier: MPL-2.0
import os
import sys
import tempfile
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parents[2]
REPO_ROOT = TOOLS_DIR.parents[1]
sys.path.insert(0, str(TOOLS_DIR))

from harness.system import Result  # noqa: E402


def scratch_dir():
    """Temporary directory inside the repository's ignored artifact root."""
    parent = REPO_ROOT / ".local" / "artifacts" / "vps-sim" / "test-tmp"
    parent.mkdir(parents=True, exist_ok=True)
    return tempfile.TemporaryDirectory(dir=str(parent))


class FakeHost:
    """Scripted host: `handlers` maps an argv prefix tuple to a Result or callable."""

    def __init__(self, handlers=None, which=None, executables=(), env=None, system="Darwin",
                 machine="arm64", mac="27.0.1", disk=(926 * 1024 ** 3, 500 * 1024 ** 3), files=None,
                 kvm=(None, "/dev/kvm: No such file or directory")):
        self.handlers = dict(handlers or {})
        self._which = dict(which or {})
        self.executables = set(executables)
        self.env = dict(env or {"PATH": "/usr/bin:/bin"})
        self._system, self._machine, self._mac, self._disk = system, machine, mac, disk
        self.files, self.kvm = dict(files or {}), kvm
        self.calls = []

    def run(self, argv, env=None, timeout=30, cwd=None):
        argv = tuple(argv)
        self.calls.append((argv, dict(env) if env else None))
        for size in range(len(argv), 0, -1):
            handler = self.handlers.get(argv[:size])
            if handler is not None:
                return handler(argv, env) if callable(handler) else handler
        return Result(127, "", "not found")

    def which(self, name, path=None):
        return self._which.get(name)

    def environ(self):
        return self.env

    def system(self):
        return self._system

    def machine(self):
        return self._machine

    def mac_version(self):
        return self._mac

    def disk_usage(self, path):
        return self._disk

    def read_text(self, path):
        return self.files.get(path)

    def kvm_api_version(self, device="/dev/kvm"):
        return self.kvm

    def is_executable(self, path):
        return path in self.executables

    def realpath(self, path):
        return os.path.realpath(path)
