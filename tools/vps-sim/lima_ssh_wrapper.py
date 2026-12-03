#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Gate Lima's SSH on seed preparation and authenticated guest identity."""

import os
from pathlib import Path
import sys

import lima_seed


def main():
    home = Path(os.environ["LIMA_HOME"])
    instance = os.environ["SELFRUN_LIMA_INSTANCE"]
    state = home / ".s" / instance
    if sys.argv[-1:] == ["-V"]:
        lima_seed.prepare_iso(home, instance, state, int(os.environ["SELFRUN_LIMA_PORT"]), os.environ.copy())
        argv = ["/usr/bin/ssh"] + sys.argv[1:]
    else:
        lima_seed.wait_for_authenticated_pin(home, instance, state)
        argv = [
            "/usr/bin/ssh", "-o", "StrictHostKeyChecking=yes",
            "-o", "UserKnownHostsFile=" + str(state / "known_hosts"),
            "-o", "GlobalKnownHostsFile=/dev/null", "-o", "HostKeyAlias=lima-" + instance,
            "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "ForwardAgent=no",
        ] + sys.argv[1:]
    os.execv("/usr/bin/ssh", argv)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        try:
            if isinstance(exc, lima_seed.SeedError):
                message = str(exc)
            else:
                message = type(exc).__name__
            state = Path(os.environ["LIMA_HOME"]) / ".s" / os.environ["SELFRUN_LIMA_INSTANCE"]
            lima_seed.atomic_write(state / "hook-failure", message.encode("ascii", "replace"))
        except Exception:
            pass
        print("Lima seed preparation or authenticated SSH enrollment failed", file=sys.stderr)
        sys.exit(1)
