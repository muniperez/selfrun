# SPDX-License-Identifier: MPL-2.0
"""Runner VM `r`: a run-owned Lima guest that executes the Linux CLI.

The scenario creates the runner through the run's own `LimaRun` (the same
owned network, ownership metadata and authenticated SSH pin as provider VMs).
It has no provider server ID, so the emulator never reports or deletes it.
Lima names it `<network><4 hex>`; `r` is its scenario role, not its name.

This intentionally does not yet delegate to the pinned `lima_driver.RunnerVm`
behind `start_runner` (#487). That guest is the reserved Lima instance `r` with
a run-home key; its reverse forward records itself in the manifest, whereas
`step_emulator_forward` records the PID it is given, so delegating would record
the process twice. Its stdin-framed commands raise `DriverError`, not
`StepFailed`. Switch only after seed-deploy has been revalidated live on it.

Commands run as the unprivileged `simops` user through the driver's strict,
host-key-pinned SSH. The emulator is reached from the runner only through an
SSH reverse forward bound to the runner's loopback, which is what the
simulator CLI build requires (#468).
"""

import base64
import hashlib
import os
import shlex
import subprocess
from dataclasses import dataclass
from typing import Callable, Dict, Optional, Sequence, Tuple

from .framework import StepFailed

RC_MARKER = "__vps_sim_rc="
WORKDIR = "/home/simops/sim"


def host_key_fingerprint(public_key: str) -> str:
    """OpenSSH SHA256 fingerprint of an `ssh-ed25519 BASE64` public key."""
    fields = public_key.split()
    if len(fields) < 2 or fields[0] != "ssh-ed25519":
        raise StepFailed("pinned host key is not ed25519")
    blob = base64.b64decode(fields[1], validate=True)
    return "SHA256:" + base64.b64encode(hashlib.sha256(blob).digest()).decode("ascii").rstrip("=")


@dataclass
class CommandResult:
    returncode: int
    output: str


class RunnerVm:
    def __init__(self, run, instance: str, ipv4: str, popen: Callable = subprocess.Popen, root_key=None):
        self.run = run
        self.instance = instance
        self.ipv4 = ipv4
        self.root_key = root_key
        self._popen = popen

    @classmethod
    def create(cls, run, *, key_dir: str, cpus: int = 2, memory_mib: int = 4096, disk_gib: int = 12) -> "RunnerVm":
        """Create runner VM `r` with a run-scoped root key (the #471 seam needs root on `r`)."""
        os.makedirs(key_dir, mode=0o700, exist_ok=True)
        key = os.path.join(key_dir, "runner-root")
        if not os.path.exists(key):
            run.runner.run(["/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-C", "vps-sim-runner-root",
                            "-f", key], env=run._env(), cwd=str(run.home), timeout=30)
        with open(key + ".pub", encoding="ascii") as handle:
            public = handle.read().strip()
        info = run.create("r", ssh_public_keys=[public], cpus=cpus, memory_mib=memory_mib, disk_gib=disk_gib)
        return cls(run, info["id"], info["ipv4"], root_key=key)

    def root(self, command: str, *, input_bytes: Optional[bytes] = None, timeout: float = 180, allowed=(0,)) -> bytes:
        """#487 runner interface used by the DNS/ACME seam: root command over pinned SSH."""
        if not self.root_key:
            raise StepFailed("runner has no root key")
        return self.run._ssh(self.instance, [command], user="root", identity=self.root_key,
                             input_bytes=input_bytes, timeout=timeout, allowed=allowed)

    def sh(self, script: str, *, timeout: float = 300, input_bytes: Optional[bytes] = None) -> CommandResult:
        """Run `script` with bash on the runner; combined output and exit code are returned, never raised."""
        wrapped = "bash -c {} 2>&1; printf '\\n{}%s\\n' \"$?\"".format(shlex.quote(script), RC_MARKER)
        raw = self.run._ssh(self.instance, [wrapped], timeout=timeout, allowed=(0,), input_bytes=input_bytes)
        text = raw.decode("utf-8", "replace") if isinstance(raw, bytes) else str(raw)
        body, marker, tail = text.rpartition(RC_MARKER)
        if not marker:
            raise StepFailed("runner command produced no exit status")
        try:
            code = int(tail.strip().splitlines()[0])
        except (ValueError, IndexError):
            raise StepFailed("runner command produced an invalid exit status")
        return CommandResult(code, body.rstrip("\n"))

    def check(self, script: str, *, timeout: float = 300, what: str = "runner command") -> str:
        result = self.sh(script, timeout=timeout)
        if result.returncode != 0:
            raise StepFailed("{} failed (exit {}): {}".format(what, result.returncode, result.output[-800:]))
        return result.output

    def upload(self, data: bytes, remote: str, *, mode: str = "0600", timeout: float = 600) -> str:
        """Write bytes to a runner path and verify the SHA256 on the guest."""
        expected = hashlib.sha256(data).hexdigest()
        script = ("set -euo pipefail; umask 077; mkdir -p {d}; cat > {p}.part; chmod {m} {p}.part; "
                  "mv -f {p}.part {p}; sha256sum {p}").format(
            d=shlex.quote(remote.rsplit("/", 1)[0]), p=shlex.quote(remote), m=mode)
        result = self.sh(script, timeout=timeout, input_bytes=data)
        if result.returncode != 0 or result.output.split()[:1] != [expected]:
            raise StepFailed("upload to {} failed or hash mismatch".format(remote))
        return expected

    def reverse_forward(self, remote_port: int, local_port: int) -> Tuple[object, Sequence[str]]:
        """Start `ssh -N -R 127.0.0.1:remote:127.0.0.1:local`; caller records and stops the process."""
        argv = self.run.ssh_argv(self.instance, options=(
            "-N", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15",
            "-R", "127.0.0.1:{}:127.0.0.1:{}".format(int(remote_port), int(local_port))))
        process = self._popen(argv, env=self.run._env(), cwd=str(self.run.home), stdin=subprocess.DEVNULL,
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        return process, argv

    def facts(self) -> Dict[str, str]:
        out = self.check("uname -m; . /etc/os-release; echo \"$VERSION_ID\"", what="runner facts").split()
        return {"machine": out[0] if out else "", "ubuntu": out[1] if len(out) > 1 else ""}
