#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Guest-side wrapper for one guarded local-source maintenance operation (#540, #546).

Runs as root on the seeded target. `run` creates a one-shot directory for the
harness operation ID, starts a detached `supervise` process (so a lost SSH session
does not stop the maintenance), waits for it and prints one marker line:

    SELFRUN_GUEST_OPERATION {"receipt": {...} | null, "exit": N, "result": {...} | null,
                             "status": "...", "command_sha256": "..."}

`supervise` runs the exact maintenance argv, parses the tool's own JSON result
(its last stdout line), then runs `maintenance status` with the same reviewed
inputs and derives the #546 completion receipt from both:

* `outcome` is "succeeded" only when the operation reached its documented state
  and exit code (restore: `restored_fenced`, exit 2) *and* the status agrees
  (restore: `restore_pending_confirmation`; `transfer --keep-fenced`: `fenced`;
  every other operation: `maintenance_idle`).
* `maintenance` is "clear" only for status `maintenance_idle`; anything else is "fenced".

If the status cannot be read, no receipt is written: the harness guard then stays
unresolved. `show` reprints the marker line of a finished operation for manual
reconciliation; it never creates a receipt.
"""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import time

MARKER = "SELFRUN_GUEST_OPERATION "
TOKEN = re.compile(r"[0-9a-f]{32}\Z")
EXPECTED = {"backup": ("backup_saved", 0, "maintenance_idle"),
            "verify-backup": ("backup_verified", 0, "maintenance_idle"),
            "restore": ("restored_fenced", 2, "restore_pending_confirmation"),
            "restore-confirm": ("restore_confirmed", 0, "maintenance_idle"),
            "upgrade": ("upgraded", 0, "maintenance_idle"),
            "transfer": ("transferred", 0, "maintenance_idle"),
            "release": ("fence_released", 0, "maintenance_idle")}
# Options that select one operation's inputs; `status` takes only the shared reviewed inputs.
OPERATION_OPTIONS = ("--backup-dir", "--recipients-file", "--identity-file", "--archive",
                     "--confirm-replace-live", "--confirm-operation-id", "--previous-source-sha256",
                     "--vps-simulator-ipv4")
OPERATION_FLAGS = ("--keep-fenced",)


def command_sha256(argv):
    return hashlib.sha256(json.dumps(argv, separators=(",", ":")).encode("utf-8")).hexdigest()


def status_argv(argv, operation):
    """The same maintenance invocation with `status` and without operation-specific options."""
    if "instance" in argv and argv[argv.index("instance") + 1:argv.index("instance") + 2] == ["upgrade"]:
        index = argv.index("instance") + 2
        command = argv[index:]
        restore = command[:1] == ["restore"]
        if not command or (restore and len(command) < 2):
            raise SystemExit("missing CLI instance URL")
        expected = "restore-confirm" if "--confirm-restored" in command else "restore" if restore else "upgrade"
        if expected != operation or ("--confirm-restored" in command and not restore):
            raise SystemExit("CLI operation differs from the guarded operation")
        url = command[1] if restore else command[0]
        selected = {}
        for option in ("--ssh", "--ssh-key", "--operation"):
            if option in command:
                pos = command.index(option)
                if pos + 1 == len(command):
                    raise SystemExit("missing CLI option value")
                selected[option] = command[pos + 1]
        if not {"--ssh", "--operation"} <= selected.keys() or "--json" not in command:
            raise SystemExit("CLI operation needs SSH, operation ID and JSON")
        return argv[:index] + ["status", url, "--json"] + [
            item for pair in selected.items() for item in pair]
    try:
        index = argv.index("maintenance")
    except ValueError:
        raise SystemExit("not a maintenance command")
    if argv[index + 1:index + 2] != [operation]:
        raise SystemExit("maintenance operation differs from the guarded operation")
    result, skip = argv[:index + 1] + ["status"], False
    for arg in argv[index + 2:]:
        if skip:
            skip = False
        elif arg in OPERATION_OPTIONS:
            skip = True
        elif arg in OPERATION_FLAGS or arg.split("=", 1)[0] in OPERATION_OPTIONS:
            continue
        else:
            result.append(arg)
    return result


def last_json(data):
    for line in reversed(data.decode("utf-8", "replace").splitlines()):
        line = line.strip()
        if line:
            try:
                value = json.loads(line)
            except ValueError:
                return None
            return value if isinstance(value, dict) else None
    return None


def derive_receipt(operation_id, operation, exit_code, result, status, keep_fenced=False):
    """The #546 receipt from the tool's result and the following status, or None if unknown."""
    if not isinstance(status, dict) or not isinstance(status.get("state"), str):
        return None
    if status.get("protocolVersion") == 1:
        expected = {"upgrade": ("upgraded", "clear"), "restore": ("restored_fenced", "fenced"),
                    "restore-confirm": ("restored", "clear")}
        if operation not in expected or status.get("maintenance") not in ("clear", "fenced"):
            return None
        state, fence = expected[operation]
        succeeded = (isinstance(result, dict) and result.get("protocolVersion") == 1 and exit_code == 0
                     and result.get("state") == status["state"] == state
                     and isinstance(status.get("operationId"), str) and bool(status["operationId"])
                     and result.get("operationId") == status.get("operationId")
                     and status.get("maintenance") == fence)
        return {"schema": 1, "operation_id": operation_id, "operation": operation, "state": "completed",
                "outcome": "succeeded" if succeeded else "failed", "maintenance": status["maintenance"]}
    state, code, settled = EXPECTED[operation]
    if operation == "transfer" and keep_fenced:
        settled = "fenced"
    succeeded = (isinstance(result, dict) and result.get("state") == state and exit_code == code
                 and status["state"] == settled)
    return {"schema": 1, "operation_id": operation_id, "operation": operation, "state": "completed",
            "outcome": "succeeded" if succeeded else "failed",
            "maintenance": "clear" if status["state"] == "maintenance_idle" else "fenced"}


def write_private(path, data):
    temporary = "{}.tmp-{}".format(path, os.getpid())
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "wb") as handle:
        handle.write(data)
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(temporary, path)
    directory = os.open(os.path.dirname(path), os.O_RDONLY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)


def operation_dir(args):
    if not TOKEN.fullmatch(args.operation_id) or args.operation not in EXPECTED:
        raise SystemExit("invalid operation")
    return os.path.join(args.state_dir, "{}.{}".format(args.operation_id, args.operation))


def read_json(path):
    with open(path, "rb") as handle:
        return json.loads(handle.read().decode("utf-8"))


def envelope(directory):
    done = read_json(os.path.join(directory, "done.json"))
    receipt_path = os.path.join(directory, "receipt.json")
    done["receipt"] = read_json(receipt_path) if os.path.exists(receipt_path) else None
    return done


def supervise(args):
    directory = operation_dir(args)
    argv = read_json(os.path.join(directory, "command.json"))
    with open(os.path.join(directory, "stdout"), "wb") as out, open(os.path.join(directory, "stderr"), "wb") as err:
        exit_code = subprocess.run(argv, stdin=subprocess.DEVNULL, stdout=out, stderr=err).returncode
    with open(os.path.join(directory, "stdout"), "rb") as handle:
        result = last_json(handle.read())
    status = None
    with open(os.path.join(directory, "status.stderr"), "wb") as err:
        done = subprocess.run(status_argv(argv, args.operation), stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=err)
    if done.returncode in (0, 2):
        status = last_json(done.stdout)
    receipt = derive_receipt(args.operation_id, args.operation, exit_code, result, status,
                             keep_fenced="--keep-fenced" in argv)
    if receipt is not None:
        write_private(os.path.join(directory, "receipt.json"), (json.dumps(receipt, sort_keys=True) + "\n").encode())
    summary = {"exit": exit_code, "result": result, "status": status.get("state") if status else None,
               "command_sha256": command_sha256(argv)}
    write_private(os.path.join(directory, "done.json"), (json.dumps(summary, sort_keys=True) + "\n").encode())
    return 0


def run(args):
    argv = args.argv
    if not argv:
        raise SystemExit("usage: run ... -- MAINTENANCE-ARGV")
    status_argv(argv, args.operation)  # validate before anything starts
    os.makedirs(args.state_dir, mode=0o700, exist_ok=True)
    os.chmod(args.state_dir, 0o700)
    directory = operation_dir(args)
    os.mkdir(directory, 0o700)  # one-shot: an operation ID never runs twice
    write_private(os.path.join(directory, "command.json"), json.dumps(argv).encode())
    child = subprocess.Popen(
        [sys.executable, "-B", os.path.abspath(__file__), "supervise", "--state-dir", args.state_dir,
         "--operation-id", args.operation_id, "--operation", args.operation],
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        close_fds=True, start_new_session=True)
    while not os.path.exists(os.path.join(directory, "done.json")):
        if child.poll() is not None and not os.path.exists(os.path.join(directory, "done.json")):
            print(MARKER + json.dumps({"receipt": None, "exit": None, "result": None, "status": None,
                                       "command_sha256": command_sha256(argv)}, sort_keys=True), flush=True)
            return 1
        time.sleep(1)
    print(MARKER + json.dumps(envelope(directory), sort_keys=True), flush=True)
    return 0


def show(args):
    directory = operation_dir(args)
    if not os.path.exists(os.path.join(directory, "done.json")):
        print("operation has not finished", file=sys.stderr)
        return 3
    print(MARKER + json.dumps(envelope(directory), sort_keys=True), flush=True)
    return 0


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    command = argv[argv.index("--") + 1:] if "--" in argv else []
    options = argv[:argv.index("--")] if "--" in argv else argv
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("command", choices=("run", "supervise", "show"))
    parser.add_argument("--state-dir", required=True)
    parser.add_argument("--operation-id", required=True)
    parser.add_argument("--operation", required=True)
    args = parser.parse_args(options)
    args.argv = command
    os.umask(0o077)
    return {"run": run, "supervise": supervise, "show": show}[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
