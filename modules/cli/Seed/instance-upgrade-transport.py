# SPDX-License-Identifier: MPL-2.0
"""Release-independent, bounded SSH staging and observation (never host adaptation)."""
import base64
import hashlib
import json
import os
import re
import stat
import subprocess
import sys
import tarfile
import uuid

BASE = "/var/lib/selfrun-upgrade"
LIMIT = 256 * 1024 * 1024


def require(value):
    if not value:
        raise ValueError("unsafe upgrade transport state")


def digest(value):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value))
    return value


def operation(value):
    require(isinstance(value, str) and str(uuid.UUID(value)) == value)
    return value


def protected(path, directory=False):
    info = os.lstat(path)
    require(info.st_uid == 0 and not info.st_mode & 0o022)
    require(stat.S_ISDIR(info.st_mode) if directory else
            stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and not info.st_mode & 0o077)
    if directory and (path == BASE or path.startswith(BASE + "/")):
        require(not info.st_mode & 0o077)
    return info


def ancestry(path, create=False):
    current = "/"
    protected(current, True)
    for part in path.strip("/").split("/"):
        current = os.path.join(current, part)
        if create:
            try:
                os.mkdir(current, 0o700)
            except FileExistsError:
                pass
        protected(current, True)


def read(path, limit):
    protected(path)
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd, "rb") as stream:
        require(os.fstat(stream.fileno()).st_size <= limit)
        data = stream.read(limit + 1)
    require(len(data) <= limit)
    return data


def upload(kind, sha, expected):
    digest(sha)
    digest(expected)
    require(kind in ("source", "runner"))
    directory = BASE + ("/releases/" + sha if kind == "source" else "/runners")
    ancestry(directory, True)
    path = directory + ("/source.tar.gz" if kind == "source" else "/" + sha + ".py")
    limit = LIMIT if kind == "source" else 1048576
    data = sys.stdin.buffer.read(limit + 1)
    require(0 < len(data) <= limit and hashlib.sha256(data).hexdigest() == expected)
    if os.path.lexists(path):
        require(hashlib.sha256(read(path, limit)).hexdigest() == expected)
        return
    pending = directory + "/.upload-" + str(uuid.uuid4())
    fd = os.open(pending, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        try:
            os.link(pending, path, follow_symlinks=False)
        except FileExistsError:
            require(hashlib.sha256(read(path, limit)).hexdigest() == expected)
    finally:
        os.unlink(pending)
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def verified_release(sha):
    digest(sha)
    ancestry(BASE + "/releases/" + sha)
    ancestry(BASE + "/runners")
    path = BASE + "/releases/" + sha + "/source.tar.gz"
    require(hashlib.sha256(read(path, LIMIT)).hexdigest() == sha)
    runner = read(BASE + "/runners/" + sha + ".py", 1048576)
    with tarfile.open(path, "r:gz") as archive:
        members = archive.getmembers()
        require(len(members) <= 20000)
        selected = {}
        for member in members:
            if member.name in ("scripts/self-hosting/instance_upgrade.py", "selfrun-local-source.json"):
                require(member.name not in selected and member.isfile() and member.size <= 1048576)
                selected[member.name] = archive.extractfile(member).read(1048577)
        require(selected.get("scripts/self-hosting/instance_upgrade.py") == runner)
        metadata = json.loads(selected["selfrun-local-source.json"])
        revision = metadata["sourceRevision"]
        require(re.fullmatch("[0-9a-f]{40}", revision))
    return revision, "server-v" + metadata["serverVersion"]


def request_valid(request, url, op):
    require(isinstance(request, dict) and request.get("protocolVersion") == 1)
    fields = {"protocolVersion", "instanceUrl", "expectedRevision", "sourceSha256", "tag", "operationId"}
    require(set(request) in (fields, fields | {"project"}))
    require("project" not in request or isinstance(request["project"], str)
            and re.fullmatch("[a-z0-9][a-z0-9_-]{0,62}", request["project"]))
    require(request.get("instanceUrl") == url and request.get("operationId") == operation(op))
    require(re.fullmatch("[0-9a-f]{40}", request.get("expectedRevision", "")))
    revision, tag = verified_release(request.get("sourceSha256"))
    require(request.get("tag") == tag)
    return revision


def resolve(url, op):
    directory = BASE + "/operations/" + operation(op)
    ancestry(directory)
    request = json.loads(read(directory + "/request.json", 16384))
    revision = request_valid(request, url, op)
    print(json.dumps({"protocolVersion": 1, "request": request, "sourceRevision": revision}))


def run(action, encoded, url, op):
    require(action in ("discover", "check", "prepare", "apply", "status", "restore", "restore-confirm"))
    require(len(encoded) <= 24000)
    request = json.loads(base64.b64decode(encoded, validate=True))
    request_valid(request, url, op)
    command = ["/usr/bin/python3", "-EsB", BASE + "/runners/" + request["sourceSha256"] + ".py",
               action, "--request", encoded]
    if action not in ("prepare", "apply", "restore", "restore-confirm"):
        result = subprocess.run(command, check=False)
        sys.exit(result.returncode)
    directory = BASE + "/operations/" + operation(op)
    ancestry(directory, True)
    log = directory + "/" + action + "-" + str(uuid.uuid4()) + ".log"
    fd = os.open(log, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    os.close(fd)
    result = subprocess.run(
        ["systemd-run", "--quiet", "--wait", "--collect",
         "--unit=selfrun-upgrade-" + op + "-" + action, "--property=Type=exec",
         "--property=UMask=0077", "--property=StandardOutput=append:" + log,
         "--property=StandardError=append:" + log, "--"] + command,
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
    # Only the final protocol object is returned; protected diagnostic output stays on the host.
    data = read(log, 8 * 1024 * 1024).decode("utf-8")
    last = next((line for line in reversed(data.splitlines()) if line.strip()), "")
    response = json.loads(last)
    require(isinstance(response, dict) and response.get("protocolVersion") == 1)
    print(json.dumps(response))
    sys.exit(result.returncode)


try:
    os.umask(0o077)
    require(os.geteuid() == 0)
    if sys.argv[1] == "upload":
        upload(*sys.argv[2:])
    elif sys.argv[1] == "resolve":
        resolve(*sys.argv[2:])
    elif sys.argv[1] == "run":
        run(*sys.argv[2:])
    else:
        require(False)
except Exception:
    print("Selfrun upgrade transport rejected unsafe or unavailable host state.", file=sys.stderr)
    sys.exit(1)
