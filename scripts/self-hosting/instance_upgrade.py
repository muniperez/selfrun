#!/usr/bin/env python3
"""Release-owned dedicated-host upgrade protocol; stdout contains safe JSON only."""

import argparse
import base64
import contextlib
import fcntl
import grp
import hashlib
import importlib.util
import ipaddress
import json
import os
from pathlib import Path, PurePosixPath
import platform
import pwd
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import time
import urllib.parse
import urllib.request
import uuid


ROOT = Path("/var/lib/selfrun-upgrade")
INSTALLATION = Path("/opt/selfrun/installation.json")
SEEDS = Path("/var/lib/selfrun-seed")
TRUST = "operator-pinned-local-source"
ACTIONS = ("discover", "check", "prepare", "apply", "status", "restore", "restore-confirm")
HEX64 = re.compile(r"[0-9a-f]{64}")
HEX40 = re.compile(r"[0-9a-f]{40}")
IMAGE = re.compile(r"sha256:[0-9a-f]{64}")
COMMAND_LOG = None

# Guided installers predate the numeric maintenance-version parser fix. Qualify
# that *syntax only* at execution time, leaving previous source/bundles untouched.
# All restore code, backup authentication and image checks remain release-owned.
GUIDED_RECOVERY = r'''
import importlib.util, re, sys, tarfile, hashlib
spec = importlib.util.spec_from_file_location("retained_local_source", sys.argv[1])
local = importlib.util.module_from_spec(spec)
spec.loader.exec_module(local)
revision, version = sys.argv[2:4]
assert re.fullmatch(r"[0-9a-f]{40}", revision)
assert version.endswith("-local." + revision)
local.LOCAL_VERSION = re.escape(version)
original_module = local.module
def selected_module(name, path):
    shared = original_module(name, path)
    if name != "local_server_install":
        return shared
    base = shared.Installer
    class GuidedRecoveryInstaller(base):
        def execute(self):
            operation = self.args.maintenance_operation
            shared.require(operation in ("restore", "restore-confirm", "status"), "Recovery-only bridge.")
            if operation == "restore":
                with tarfile.open(self.args.assets_dir / self.manifest["bundle"]["name"], "r:gz") as archive:
                    code = archive.extractfile("server_maintenance.py").read()
            else:
                self.load_state()
                shared.require(self.state is not None and self.state["credentialsComplete"], "Complete original state required.")
                self.verify_installed_bundle()
                code = (self.root / "bundle/server_maintenance.py").read_bytes()
            shared.require(hashlib.sha256(code).hexdigest() == self.manifest["files"]["server_maintenance.py"],
                           "Retained maintenance bytes differ.")
            namespace = {"__name__": "selfrun_verified_maintenance"}
            exec(compile(code, "verified-previous-source/server_maintenance.py", "exec"), namespace)
            namespace["LOCAL_SOURCE_VERSION"] = r"(\d+)\.(\d+)\.(\d+)-local\.(?:\d+|" + revision + ")"
            return namespace["execute"](self, vars(shared))
    shared.Installer = GuidedRecoveryInstaller
    return shared
local.module = selected_module
sys.argv = [sys.argv[1], *sys.argv[4:]]
sys.exit(local.main())
'''

SEED_INSPECTION = r'''
import importlib.util, json, re, sys
spec = importlib.util.spec_from_file_location("verified_seed_inspection", sys.argv[1])
local = importlib.util.module_from_spec(spec)
spec.loader.exec_module(local)
revision = sys.argv[2]
assert re.fullmatch(r"[0-9a-f]{40}", revision)
version = sys.argv[sys.argv.index("--tag") + 1].removeprefix("server-v")
if re.fullmatch(r"\d+\.\d+\.\d+-local\.[0-9a-f]{40}", version):
    assert version.endswith("-local." + revision)
    local.LOCAL_VERSION = re.escape(version)
original = local._local_maintenance_installer
def inspection(*args, **kwargs):
    installer = original(*args, **kwargs)
    shared = args[0]
    def execute():
        installer.load_state()
        command, environment = installer.compose_invocation("config", "--format", "json")
        model = json.loads(shared.run(command, env=environment))
        # Older Compose hashes omit service env_file values unless already resolved.
        prefix, index = command[:command.index("config")], 0
        hashes_command = []
        while index < len(prefix):
            if prefix[index] == "-f":
                index += 2
            else:
                hashes_command.append(prefix[index])
                index += 1
        hashes_command += ["-f", "-", "config", "--hash", "*"]
        hashes = dict(line.split() for line in shared.run(
            hashes_command, env=environment, input=json.dumps(model).encode()).decode().splitlines() if line.strip())
        return {"state": "maintenance_idle", "model": model, "hashes": hashes,
                "configFiles": [command[i + 1] for i, value in enumerate(command[:-1]) if value == "-f"],
                "envFiles": [command[i + 1] for i, value in enumerate(command[:-1]) if value == "--env-file"]}
    installer.execute = execute
    return installer
local._local_maintenance_installer = inspection
sys.argv = [sys.argv[1], *sys.argv[3:]]
sys.exit(local.main())
'''


class Refused(ValueError):
    pass


def need(condition, message):
    if not condition:
        raise Refused(message)


def unique(pairs):
    value = {}
    for key, item in pairs:
        need(key not in value, "Duplicate JSON property.")
        value[key] = item
    return value


def read(path):
    return json.loads(path.read_text(), object_pairs_hook=unique)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def protected(path, directory=None):
    path = Path(path)
    need(path.is_absolute() and ".." not in path.parts, "Use canonical absolute protected paths.")
    for current in (path, *path.parents):
        info = current.lstat()
        need(not stat.S_ISLNK(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o022,
             "Paths and ancestors must be root-owned, non-symlink and not writable by others.")
    info = path.stat()
    need(directory is None or (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)),
         "Protected path has an unsupported type.")
    return path


def ownership_entry(info):
    return {"uid": info.st_uid, "gid": info.st_gid, "mode": stat.S_IMODE(info.st_mode),
            "kind": "directory" if stat.S_ISDIR(info.st_mode) else "file"}


def pin_ownership(policy, section, path, info, pin):
    entries = policy[section]
    key, current = str(path), ownership_entry(info)
    if key in entries:
        need(entries[key] == current, "Original Compose input ownership or permissions changed.")
    elif pin:
        entries[key] = current


def qualify_group(gid, policy, *, pin):
    try:
        group = grp.getgrgid(gid)
        explicit = [pwd.getpwnam(name) for name in group.gr_mem]
        primary = [user for user in pwd.getpwall() if user.pw_gid == gid]
    except KeyError:
        raise Refused("Cannot verify the writable Compose group.") from None
    principals = explicit + primary
    need(all(user.pw_uid in (0, policy["operatorUid"]) for user in principals),
         "Writable Compose groups cannot include principals other than root and the deployment operator.")
    entry = {"gid": group.gr_gid, "name": group.gr_name, "explicitMembers": sorted(group.gr_mem),
             "principals": [list(user) for user in sorted({
                 (user.pw_name, user.pw_uid, user.pw_gid) for user in principals})]}
    groups, key = policy.setdefault("groups", {}), str(gid)
    if key in groups:
        need(groups[key] == entry, "Original Compose group identity or membership changed.")
    elif pin:
        groups[key] = entry


def compose_input(path, policy, directory=None, *, pin=True):
    """Qualify external Compose inputs without relaxing private upgrade-state guards."""
    path = Path(path)
    need(policy.get("schemaVersion") == 1 and type(policy.get("operatorUid")) is int
         and policy["operatorUid"] >= 0, "Unknown Compose ownership policy.")
    need(path.is_absolute() and ".." not in path.parts and path == path.resolve(),
         "Compose inputs must use canonical non-symlink absolute paths.")
    root_private = False
    for current in reversed((path, *path.parents)):
        info = current.lstat()
        need((stat.S_ISDIR(info.st_mode) or current == path and stat.S_ISREG(info.st_mode))
             and (info.st_uid in (0, policy["operatorUid"]) or root_private)
             and not info.st_mode & 0o002,
             "Compose inputs require root/operator ownership or root-private containment, without other writes.")
        if info.st_mode & 0o020:
            qualify_group(info.st_gid, policy, pin=pin)
        if current == path:
            need(directory is None or (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)),
                 "Compose input has an unsupported type.")
        pin_ownership(policy, "paths", current, info, pin)
        if stat.S_ISDIR(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o011:
            root_private = True
    return path


def deployment_ownership(cwd):
    cwd = Path(cwd)
    policy = {"schemaVersion": 1, "operatorUid": cwd.lstat().st_uid, "paths": {}, "storage": {}, "groups": {}}
    compose_input(cwd, policy, True)
    return policy


def recheck_ownership(discovery):
    policy = discovery["externalOwnership"]
    need(str(Path(discovery["cwd"])) in policy["paths"], "Original Compose ownership inventory is incomplete.")
    for gid in tuple(policy.get("groups", {})):
        qualify_group(int(gid), policy, pin=False)
    for path in tuple(policy["paths"]):
        compose_input(Path(path), policy, pin=False)
    for path in tuple(policy["storage"]):
        mount_path(Path(path), policy, pin=False)


def backup_directory(path, policy, *, create=False):
    path = Path(path)
    if path.is_relative_to(ROOT):
        return mkdir(path) if create else protected(path, True)
    if create and not path.exists():
        compose_input(path.parent, policy, True, pin=False)
        path.mkdir(mode=0o700)
    compose_input(path, policy, True, pin=False)
    info = path.stat()
    need(info.st_uid == 0 and stat.S_IMODE(info.st_mode) == 0o700,
         "External backup directories must remain root-owned and owner-only.")
    return path


def backup_file(path, policy):
    path = Path(path)
    if path.is_relative_to(ROOT):
        return protected(path, False)
    backup_directory(path.parent, policy)
    compose_input(path, policy, False, pin=False)
    info = path.stat()
    need(info.st_uid == 0 and stat.S_IMODE(info.st_mode) == 0o600,
         "External backup files must remain root-owned and owner-only.")
    return path


def mkdir(path):
    path = Path(path)
    if not path.exists():
        mkdir(path.parent)
        path.mkdir(mode=0o700)
    protected(path, True)
    return path


def atomic(path, value, *, backup_policy=None):
    data = (json.dumps(value, sort_keys=True, indent=2) + "\n").encode()
    pending = path.with_name(path.name + ".pending")
    if backup_policy is None:
        protected(path.parent, True)
    else:
        backup_directory(path.parent, backup_policy)
    fd = os.open(pending, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "wb") as stream:
        os.fchmod(stream.fileno(), 0o600)
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(pending, path)
    fd = os.open(path.parent, os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def atomic_compose(path, model):
    # Compose interpolates even resolved JSON a second time; preserve literal dollars.
    def literal(value):
        if isinstance(value, str):
            return value.replace("$", "$$")
        if isinstance(value, list):
            return [literal(item) for item in value]
        if isinstance(value, dict):
            return {key: literal(item) for key, item in value.items()}
        return value
    atomic(path, literal(model))


def publish_compose_manifest(path, value, policy):
    """Replace release metadata while retaining the external input's original ownership."""
    path = compose_input(path, policy, False, pin=False)
    original = policy["paths"][str(path)]
    pending = path.with_name("." + path.name + ".selfrun-upgrade-" + uuid.uuid4().hex)
    fd = os.open(pending, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write((json.dumps(value, sort_keys=True, indent=2) + "\n").encode())
            stream.flush()
            os.fchown(stream.fileno(), original["uid"], original["gid"])
            os.fchmod(stream.fileno(), original["mode"])
            os.fsync(stream.fileno())
        compose_input(path, policy, False, pin=False)
        os.replace(pending, path)
        directory = os.open(path.parent, os.O_RDONLY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        pending.unlink(missing_ok=True)


@contextlib.contextmanager
def locked(path):
    protected(path.parent, True)
    fd = os.open(path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        info = os.fstat(fd)
        need(stat.S_ISREG(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o077,
             "Unsafe persistent lock.")
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Refused("Another operation holds the persistent host lock.") from None
        yield
    finally:
        os.close(fd)


def run(command, *, input=None, timeout=3600, allowed=(0,)):
    result = subprocess.run([str(x) for x in command], input=input, stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE, timeout=timeout)
    if COMMAND_LOG is not None:
        with COMMAND_LOG.open("ab") as log:
            log.write(json.dumps([str(x) for x in command]).encode() + b"\n")
            log.write(result.stdout)
            log.write(result.stderr)
        COMMAND_LOG.chmod(0o600)
    need(result.returncode in allowed, "A host command failed; inspect the protected operation diagnostics.")
    return result.stdout


def json_run(command, **kwargs):
    output = run(command, **kwargs).decode().strip()
    need(output, "Host command returned no structured result.")
    try:
        return json.loads(output, object_pairs_hook=unique)
    except json.JSONDecodeError:
        return json.loads(output.splitlines()[-1], object_pairs_hook=unique)


def origin(value):
    parsed = urllib.parse.urlsplit(value)
    need(parsed.scheme == "https" and parsed.hostname and not parsed.username and not parsed.password
         and parsed.path in ("", "/") and not parsed.query and not parsed.fragment,
         "Instance URL must be a main HTTPS origin.")
    return "https://" + parsed.netloc.lower()


def request_value(encoded):
    need(len(encoded) <= 16384, "Protocol request exceeds safety bounds.")
    value = json.loads(base64.b64decode(encoded, validate=True), object_pairs_hook=unique)
    required = {"protocolVersion", "instanceUrl", "expectedRevision", "sourceSha256", "tag", "operationId"}
    need(isinstance(value, dict) and required <= set(value) <= required | {"project"},
         "Unknown or missing protocol request fields.")
    need(type(value["protocolVersion"]) is int and value["protocolVersion"] == 1, "Unsupported protocol version.")
    need(isinstance(value["expectedRevision"], str) and HEX40.fullmatch(value["expectedRevision"])
         and isinstance(value["sourceSha256"], str) and HEX64.fullmatch(value["sourceSha256"]),
         "Full source revision and archive SHA256 are required.")
    need(str(uuid.UUID(value["operationId"])) == value["operationId"], "Use a canonical operation UUID.")
    need(isinstance(value["tag"], str) and re.fullmatch(r"server-v[0-9][A-Za-z0-9.+-]{0,100}", value["tag"]),
         "Invalid source release tag.")
    need(origin(value["instanceUrl"]) == value["instanceUrl"], "Normalize the main instance HTTPS URL.")
    need("project" not in value or isinstance(value["project"], str)
         and re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,62}", value["project"]), "Invalid Compose project selection.")
    return value


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    value = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(value)
    return value


def selected_source(request, runner=None):
    release = protected(ROOT / "releases" / request["sourceSha256"], True)
    archive = protected(release / "source.tar.gz", False)
    runner = protected(runner or Path(__file__).absolute(), False)
    need(0 < archive.stat().st_size <= 256 * 1024**2 and sha(archive) == request["sourceSha256"],
         "Uploaded archive differs from the selected SHA256.")
    helper = None
    seen, expanded = set(), 0
    with tarfile.open(archive, "r:gz") as source:
        for member in source:
            parts = member.name.rstrip("/").split("/")
            name = member.name.rstrip("/")
            need(not name.startswith("/") and all(x not in ("", ".", "..", ".git", ".local") for x in parts)
                 and re.fullmatch(r"[A-Za-z0-9._/-]+", name)
                 and name not in seen and (member.isfile() or member.isdir()),
                 "Unsafe source archive member.")
            expanded += member.size
            seen.add(name)
            need(len(seen) <= 20000 and 0 <= member.size <= 64 * 1024**2 and expanded <= 1024**3,
                 "Source archive exceeds safety bounds.")
            if name == "scripts/self-hosting/instance_upgrade.py":
                need(member.isfile() and source.extractfile(member).read() == runner.read_bytes(),
                     "Runner must be exact bytes from the selected archive.")
            if name == "scripts/self-hosting/local_source.py":
                need(member.isfile(), "Invalid source helper.")
                helper = source.extractfile(member).read()
    need("scripts/self-hosting/instance_upgrade.py" in seen and helper is not None,
         "Selected source lacks its release-owned upgrade engine.")
    helper_path = release / "local-source.py"
    if helper_path.exists():
        protected(helper_path, False)
        need(helper_path.read_bytes() == helper, "Retained source helper differs.")
    else:
        with helper_path.open("xb") as stream:
            stream.write(helper)
        helper_path.chmod(0o600)
    local = load_module("upgrade_local_source", helper_path)
    metadata = local.extract_source(archive, request["sourceSha256"], release / "source")
    need(request["tag"] == "server-v" + metadata["serverVersion"], "Tag differs from selected source descriptor.")
    need(metadata.get("cliCompatibility", {}).get("protocolVersion") == 1,
         "Selected source descriptor has an unsupported CLI protocol.")
    source = release / "source"
    contract = read(source / "packaging/server/upgrade.json")
    need(contract.get("schemaVersion") == 1 and 1 in contract.get("protocolVersions", [])
         and contract.get("operationSchemaVersion") == 1 and contract.get("backupSchemaVersion") == 1,
         "Unsupported target upgrade contract.")
    return source, metadata, contract, local


def environments(container):
    return dict(item.split("=", 1) for item in container["Config"].get("Env", []) if "=" in item)


def role(container):
    entry = container["Config"].get("Entrypoint") or []
    entry = entry if isinstance(entry, list) else entry.split()
    if len(entry) == 2 and entry[0] == "dotnet":
        match = re.fullmatch(r"(?:Selfrun|Minicloud)\.(Api|Worker|Telemetry)\.dll", entry[1])
        if match:
            return match[1].lower()
        raise Refused("Unrecognized product runtime; a qualified transition is required.")
    return None


def containers():
    identities = run(["docker", "ps", "-aq"]).decode().split()
    if not identities:
        return []
    return json.loads(run(["docker", "inspect", *identities]), object_pairs_hook=unique)


def inspect_image(reference):
    image = json.loads(run(["docker", "image", "inspect", reference]))[0]
    need(IMAGE.fullmatch(image["Id"]), "Docker image lacks an immutable content identity.")
    return image["Id"]


def seed_participant_identity(item):
    configuration = {key: item.get(key) for key in ("Config", "HostConfig", "Mounts", "Path", "Args")}
    if isinstance(configuration["Mounts"], list):
        configuration["Mounts"] = sorted(configuration["Mounts"], key=lambda mount: json.dumps(mount, sort_keys=True))
    return {"containerId": item["Id"], "imageId": item["Image"],
            "configurationSha256": hashlib.sha256(json.dumps(
                configuration, sort_keys=True, separators=(",", ":")).encode()).hexdigest()}


def compose_participants(inventory, project, services):
    selected, excluded = [], {}
    for item in inventory:
        labels = item["Config"].get("Labels") or {}
        if labels.get("com.docker.compose.project") != project:
            continue
        service = labels.get("com.docker.compose.service")
        need(isinstance(service, str) and service, "Compose participant lacks a service identity.")
        if service in services:
            selected.append(item)
            continue
        state = item.get("State", {})
        need(state.get("Status") in ("created", "exited") and state.get("Running") is False
             and state.get("Restarting") is False and not state.get("Paused") and not state.get("Dead")
             and state.get("Pid") == 0
             and type(item.get("RestartCount")) is int and item["RestartCount"] >= 0
             and item.get("HostConfig", {}).get("RestartPolicy", {}).get("Name") in ("no", "unless-stopped"),
             "Historical Compose orphans must be quiescent, stopped and unable to restart automatically.")
        need(all((mount.get("Type") in ("bind", "volume") and mount.get("RW") is False)
                 or mount.get("Type") == "tmpfs" for mount in item.get("Mounts", [])),
             "Historical Compose orphans cannot retain writable persistent storage.")
        need(IMAGE.fullmatch(item.get("Image", "")), "Historical Compose orphan image identity is not immutable.")
        excluded[item["Id"]] = {
            "service": service, **seed_participant_identity(item),
            "stateSha256": hashlib.sha256(json.dumps(
                {"state": state, "restartCount": item["RestartCount"]},
                sort_keys=True, separators=(",", ":")).encode()).hexdigest()}
    return selected, excluded


def recheck_compose_orphans(discovery, inventory=None):
    inventory = containers() if inventory is None else inventory
    selected, excluded = compose_participants(inventory, discovery["project"], discovery["model"]["services"])
    need(excluded == discovery.get("excludedOrphans", {}),
         "Historical Compose orphan identity, configuration or state changed; nothing was stopped.")
    return selected


def bao_command(container, api):
    env = environments(api)
    address = env.get("OpenBao__Address")
    need(isinstance(address, str) and urllib.parse.urlsplit(address).scheme in ("http", "https"),
         "Cannot derive the existing OpenBao address.")
    # The CLI accepts TLS options after its subcommand, not before it.
    flags = ["-address=" + address, "-format=json"]
    ca = env.get("OpenBao__CaCertificateFile")
    if ca:
        api_ca = [x["Source"] for x in api.get("Mounts", []) if x.get("Destination") == ca]
        bao_ca = [x["Destination"] for x in container.get("Mounts", []) if x.get("Source") in api_ca]
        need(len(bao_ca) == 1, "Cannot map the existing OpenBao trust certificate.")
        flags.append("-ca-cert=" + bao_ca[0])
    return flags


def bao_process(command):
    if not command:
        return None
    if PurePosixPath(command[0]).name in ("dumb-init", "tini", "docker-init"):
        command = command[1:]
        while command and command[0] in ("--single-child", "-g", "-s"):
            command = command[1:]
        if command and command[0] == "--":
            command = command[1:]
    if len(command) >= 2 and PurePosixPath(command[0]).name == "bao" and command[1] in ("server", "agent"):
        return command[0], command[1]
    return None


def bao_child_process(identity):
    output = run(["docker", "top", identity, "-eo", "pid,comm,args"], timeout=20, allowed=(0, 1))
    need(len(output) <= 65536, "Container process table exceeds discovery bounds.")
    rows = output.decode("utf-8").splitlines()
    need(len(rows) <= 257, "Container process count exceeds discovery bounds.")
    processes = []
    for row in rows[1:]:
        if not row.strip():
            continue
        fields = row.split(None, 2)
        need(len(fields) == 3 and fields[0].isdecimal(), "Unrecognized container process table.")
        if fields[1] != "bao":
            continue
        command = fields[2].split(None, 2)
        if command and PurePosixPath(command[0]).name == "bao":
            process = bao_process(command)
            if process:
                processes.append(process)
    need(len(processes) <= 1, "Cannot uniquely verify the container's OpenBao runtime role.")
    return processes[0] if processes else None


def bao_server(selected, api):
    need(len(selected) <= 200, "OpenBao runtime discovery exceeds bounds.")
    address = urllib.parse.urlsplit(environments(api).get("OpenBao__Address", ""))
    need(address.scheme in ("http", "https") and address.hostname, "Cannot derive the existing OpenBao address.")
    processes, unknown = [], []
    for item in selected:
        need(IMAGE.fullmatch(item.get("Image", "")), "OpenBao runtime discovery requires immutable image identities.")
        command = run(["docker", "exec", item["Id"], "cat", "/proc/1/cmdline"],
                      timeout=20, allowed=(0, 1, 126, 127))
        need(len(command) <= 65536, "Container runtime command exceeds discovery bounds.")
        arguments = command.rstrip(b"\0").decode("utf-8").split("\0") if command.endswith(b"\0") else []
        process = bao_process(arguments) or bao_child_process(item["Id"])
        if process:
            need(item.get("State", {}).get("Running") is True, "OpenBao runtime must already be running.")
            processes.append((item, process))
        else:
            unknown.append(item)
    dependencies = [(item, process) for item, process in processes if process[1] == "server"]
    need(len(dependencies) == 1, "Cannot uniquely identify the OpenBao recovery dependency.")
    bao, process = dependencies[0]
    for item in unknown:
        labels = item["Config"].get("Labels") or {}
        need(item["Image"] != bao["Image"]
             and not re.search(r"(?:^|/)openbao(?:[:/@]|$)", item["Config"].get("Image", ""))
             and labels.get("com.docker.compose.service") != address.hostname,
             "Cannot verify an OpenBao dependency runtime role before downtime.")
    for item, runtime in processes:
        version = run(["docker", "exec", item["Id"], runtime[0], "version"], timeout=20)
        need(len(version) <= 4096 and re.match(rb"\AOpenBao v[0-9]+\.[0-9]+\.[0-9]+(?:[ .+\r\n-]|$)", version),
             "Container runtime does not identify as OpenBao.")
    labels = bao["Config"].get("Labels") or {}
    names = {labels.get("com.docker.compose.service"), bao.get("Name", "").lstrip("/")}
    networks = bao.get("NetworkSettings", {}).get("Networks", {})
    api_networks = api.get("NetworkSettings", {}).get("Networks", {})
    for name in set(networks) & set(api_networks):
        network = networks[name]
        names.update(network.get("Aliases") or [])
        names.update(network.get(key) for key in ("IPAddress", "GlobalIPv6Address"))
    need(address.hostname in names and (not networks and not api_networks or set(networks) & set(api_networks)),
         "OpenBao server runtime does not match the API dependency topology.")
    return bao


def recovery_inventory(selected, api, cwd, config_paths, policy, *, referenced_roots=()):
    bao = bao_server(selected, api)
    flags = bao_command(bao, api)
    status = json_run(["docker", "exec", bao["Id"], "bao", "status", *flags], allowed=(0, 2))
    need(status.get("initialized") is True and status.get("sealed") is False,
         "OpenBao must already be initialized and unsealed before upgrade.")
    service = bao["Config"]["Labels"]["com.docker.compose.service"]
    inventory = {"service": service, "flags": flags, "sealType": status.get("type"), "threshold": status.get("t")}
    if status.get("type") != "shamir":
        need(isinstance(status.get("type"), str) and status["type"], "Unknown OpenBao seal type.")
        inventory["autoUnseal"] = True
        return inventory
    candidates = {Path(path) for path in config_paths}
    need(len(candidates) <= 2000, "OpenBao recovery discovery exceeds bounds.")
    roots = {cwd, *(Path(path).parent for path in config_paths)}
    roots.update(Path(path) for path in referenced_roots)
    roots.update(Path(mount["Source"]).parent for mount in bao.get("Mounts", [])
                 if mount.get("Type") == "bind")
    need(len(roots) <= 200, "OpenBao recovery config-parent discovery exceeds bounds.")
    for root in sorted(roots):
        compose_input(root, policy, True)
        for pattern in (("*.json", "*/*.json") if root == cwd else ("*.json",)):
            for path in root.glob(pattern):
                candidates.add(path)
                need(len(candidates) <= 2000, "OpenBao recovery discovery exceeds bounds.")
    matches = []
    for path in sorted(candidates):
        if not path.is_file() or path.suffix != ".json" or path.stat().st_size > 1024**2:
            continue
        try:
            compose_input(path, policy, False, pin=False)
        except Refused:
            # A bounded glob is not authority to adopt another user's recovery material.
            continue
        try:
            value = read(path)
        except (ValueError, UnicodeDecodeError):
            continue
        if not isinstance(value, dict) or not isinstance(value.get("unseal_keys_b64"), list):
            continue
        shares = value["unseal_keys_b64"]
        threshold = status.get("t")
        need(type(threshold) is int and threshold > 0 and len(shares) >= threshold
             and all(isinstance(item, str) and item for item in shares),
             "Retained OpenBao recovery inventory is incomplete.")
        matches.append(path)
    need(len(matches) == 1, "Cannot uniquely identify retained OpenBao unseal recovery JSON before downtime.")
    recovery = compose_input(matches[0], policy, False)
    inventory.update(recoveryFile=str(recovery), recoverySha256=sha(recovery), autoUnseal=False)
    config_paths.append(recovery)
    return inventory


def compatible(contract, layout, installed, target):
    transition = contract.get("transitions", {}).get(layout)
    engines = {"seeded-v1": "local-source-maintenance-v1", "compose-v1": "compose-snapshot-v1"}
    need(isinstance(transition, dict) and transition.get("engine") == engines.get(layout),
         "Target release has no qualified transition for this installation layout.")
    for name in ("configuration", "identity"):
        key = name + "SchemaVersion"
        need(installed.get(key) in transition.get(name + "SchemaVersions", [])
             and target.get(key) == installed.get(key), "Unsupported configuration or identity schema transition.")
    if layout == "compose-v1":
        need(transition.get("dependencyChanges") is False
             and installed.get("dependencies") == target.get("dependencies"),
             "Dependency changes require a qualified transition before build or downtime.")
        need(transition.get("externalInputOwnership") == "root-operator-group-or-root-private-v1",
             "Target release has not qualified external Compose input ownership.")
        need(transition.get("runtimeDataOwnership") == "opaque-leaf-pinned-v1"
             and transition.get("recoveryDiscovery") == "verified-config-and-dependency-bind-parents-v1",
             "Target release has not qualified runtime data ownership and bounded recovery discovery.")
        need(transition.get("historicalOrphans") == "quiescent-readonly-pinned-v1",
             "Target release has not qualified historical Compose orphan retention.")
    else:
        need(transition.get("composeParticipantIdentity") == "verified-prior-and-target-v1"
             and transition.get("composeConfigurationHash") == "resolved-env-files-v1",
             "Target release has not qualified seeded prior/target Compose participant identities.")
    need(target.get("applicationMigration", "") >= installed.get("applicationMigration", ""),
         "Application migration downgrade requires an explicit backup restore.")


def seed_discover(request):
    installed = read(protected(INSTALLATION, False))
    need(installed.get("schemaVersion") == 1 and installed.get("artifactTrust") == TRUST,
         "Unknown installation metadata or artifact authority.")
    need(installed.get("sourceRevision") == request["expectedRevision"], "Installed revision differs from public revision.")
    need(installed.get("configuration", {}).get("consoleUrl") == request["instanceUrl"],
         "Installed identity differs from the selected instance.")
    digest = installed.get("sourceArchiveSha256")
    need(isinstance(digest, str) and HEX64.fullmatch(digest), "Installation lacks retained source identity.")
    protected(SEEDS, True)
    candidates = []
    operations = list(SEEDS.iterdir())
    need(len(operations) <= 1000, "Retained seed inventory exceeds discovery bounds.")
    for operation in operations:
        if not operation.is_dir() or operation.is_symlink():
            continue
        for archive in (operation / "assets" / digest / "source.tar.gz", operation / "source.tar.gz"):
            if not archive.exists():
                continue
            protected(archive, False)
            if sha(archive) != digest:
                continue
            for name in ("configuration.json", "config.json"):
                config = operation / name
                if config.exists() and read(protected(config, False)) == installed.get("configuration"):
                    candidates.append((archive, config))
    need(len(candidates) == 1, "Cannot uniquely resolve the original retained source and configuration.")
    archive, config = candidates[0]
    recovery = protected(Path(installed["recoveryDir"]), True)
    protected(recovery / installed["installationId"] / "openbao-recovery.json", False)
    previous_assets = config.parent / "assets" / digest / "local-assets"
    protected(previous_assets, True)
    addresses = installed.get("publicAddresses")
    need(isinstance(addresses, list) and addresses and all(isinstance(x, str) for x in addresses),
         "Original public addresses are missing.")
    return {"layout": "seeded-v1", "installed": installed, "archive": str(archive), "config": str(config),
            "configSha256": sha(config), "recoveryDir": str(recovery), "publicAddresses": addresses,
            "previousSourceSha256": digest}


def mount_path(path, policy=None, *, pin=True):
    path = Path(path)
    need(path.is_absolute() and path == path.resolve() and len(path.parts) >= 4
         and path.parts[1] not in ("proc", "sys", "dev", "bin", "sbin", "usr", "etc", "run"),
         "Unsafe persistent data path; use a dedicated non-system storage directory.")
    need(not ROOT.is_relative_to(path) and not path.is_relative_to(ROOT),
         "Upgrade state and backup destination must not overlap stack storage.")
    if policy is None:
        protected(path.parent, True)
    else:
        compose_input(path.parent, policy, True, pin=pin)
    info = path.lstat()
    need((stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode))
         and (policy is not None or not info.st_mode & 0o022),
         "Persistent storage must be a non-symlink protected file or directory.")
    if policy is not None:
        # Container-managed data may retain a database UID; only an inspected
        # persistent mount can pin this leaf, never an arbitrary configuration glob.
        pin_ownership(policy, "storage", path, info, pin)
    return path


def overlaps(left, right):
    return left.is_relative_to(right) or right.is_relative_to(left)


def persistent_paths(selected, all_containers, policy=None, *, pin=True):
    paths = []
    selected_ids = {item["Id"] for item in selected}
    for container in selected:
        for mount in container.get("Mounts", []):
            if mount.get("Type") not in ("bind", "volume"):
                need(mount.get("Type") == "tmpfs", "Unsupported persistent mount type.")
                continue
            if not mount.get("RW", False):
                continue
            source = Path(mount["Source"])
            if source == Path("/var/run/docker.sock"):
                continue
            path = mount_path(source, policy, pin=pin)
            for foreign in all_containers:
                if foreign["Id"] in selected_ids:
                    continue
                for other in foreign.get("Mounts", []):
                    if other.get("RW") and other.get("Source"):
                        need(not overlaps(path, Path(other["Source"])),
                             "Persistent storage is shared with another stack; nothing was stopped.")
            paths.append(path)
    roots = sorted(set(paths), key=lambda x: (len(x.parts), str(x)))
    return [str(path) for index, path in enumerate(roots) if not any(path.is_relative_to(p) for p in roots[:index])]


def compose_discover(request):
    inventory = containers()
    matches = []
    for container in inventory:
        entry = container["Config"].get("Entrypoint") or []
        if entry not in (["dotnet", "Selfrun.Api.dll"], ["dotnet", "Minicloud.Api.dll"]):
            continue
        if not container.get("State", {}).get("Running"):
            continue
        labels = container["Config"].get("Labels") or {}
        project = labels.get("com.docker.compose.project")
        env = environments(container)
        if not project or request.get("project", project) != project:
            continue
        if request["instanceUrl"] not in (env.get("Console__BaseUrl"), env.get("Cors__AllowedOrigins__0")):
            continue
        manifest_mounts = [x for x in container.get("Mounts", []) if x.get("Type") == "bind"
                           and x.get("Destination") == env.get("ServerRelease__ManifestPath") and not x.get("RW")]
        need(len(manifest_mounts) == 1, "API release manifest must have one read-only file binding.")
        cwd = Path(labels["com.docker.compose.project.working_dir"])
        policy = deployment_ownership(cwd)
        manifest = compose_input(Path(manifest_mounts[0]["Source"]), policy, False)
        release = read(manifest)
        need(release.get("sourceRevision") == request["expectedRevision"],
             "Installed release manifest differs from public revision.")
        matches.append((container, labels, manifest, release, cwd, policy))
    need(len(matches) == 1, "Cannot uniquely identify a matching Compose API; select a project or reconcile identity.")
    api, labels, manifest, installed, cwd, policy = matches[0]
    project = labels["com.docker.compose.project"]
    configs = [compose_input(Path(x), policy, False) for x in labels["com.docker.compose.project.config_files"].split(",")]
    env_files = [compose_input(Path(x), policy, False) for x in labels.get("com.docker.compose.project.environment_file", "").split(",") if x]
    if not env_files and (cwd / ".env").exists():
        env_files = [compose_input(cwd / ".env", policy, False)]
    command = ["docker", "compose", "--project-name", project, "--project-directory", str(cwd)]
    for path in env_files:
        command += ["--env-file", str(path)]
    for path in configs:
        command += ["-f", str(path)]
    model = json.loads(run([*command, "config", "--format", "json"]), object_pairs_hook=unique)
    services = model.get("services", {})
    selected, excluded = compose_participants(inventory, project, services)
    by_service, roles = {}, {}
    for container in selected:
        service = container["Config"]["Labels"]["com.docker.compose.service"]
        need(service in services and service not in by_service, "Scaled or missing Compose services are unsupported.")
        by_service[service] = container
        current_role = role(container)
        if current_role:
            roles[service] = current_role
    api_service = api["Config"]["Labels"]["com.docker.compose.service"]
    need(roles.get(api_service) == "api", "API role identity changed.")
    for name, service in services.items():
        need("image" in service, "All Compose services require retained image identities.")
        service["image"] = by_service[name]["Image"] if name in by_service else inspect_image(service["image"])
        need(IMAGE.fullmatch(service["image"]), "Compose image identity is not immutable.")
        service.pop("build", None)
        service.pop("pull_policy", None)
        for mount in service.get("volumes", []):
            need(isinstance(mount, dict), "Compose mounts must be normalized.")
            if mount.get("type") == "bind":
                need(Path(mount["source"]).is_absolute(), "Compose binding was not resolved to an absolute path.")
    frontend = [name for name, item in by_service.items() if name not in roles
                and re.search(r"(?:dashboard|frontend)", name + " " + item["Config"].get("Image", ""), re.I)]
    need(len(frontend) == 1, "Cannot uniquely identify the resident dashboard service.")
    roles[frontend[0]] = "dashboard"
    env = environments(api)
    frontend_env = environments(by_service[frontend[0]])
    api_origins = {value.rstrip("/") for value in (env.get("GitHub__ApiUrl"),
                   frontend_env.get("SELFRUN_API_URL")) if value}
    need(len(api_origins) == 1, "Public API origins in the existing stack are missing or disagree.")
    api_url = api_origins.pop()
    need(api_url and origin(api_url) == api_url, "Cannot derive the public API origin from the existing configuration.")
    identity = env.get("Bootstrap__InstallationId")
    if not identity:
        connection = env.get("ConnectionStrings__Selfrun", env.get("ConnectionStrings__DefaultConnection", ""))
        fields = dict(part.split("=", 1) for part in connection.split(";") if "=" in part)
        database = fields.get("Database", "")
        need(re.fullmatch(r"[A-Za-z0-9_-]+", database), "Cannot derive the existing application database identity.")
        databases = [x for x in selected if "POSTGRES_DB" in environments(x)]
        need(len(databases) == 1, "Cannot uniquely identify the application database.")
        db = databases[0]
        user = environments(db).get("POSTGRES_USER", "postgres")
        identities = run(["docker", "exec", db["Id"], "psql", "-U", user, "-d", database, "-At",
                          "-c", 'SELECT "InstallationId" FROM "BootstrapRecords" LIMIT 2']).decode().splitlines()
        need(len(identities) == 1 and identities[0], "Cannot uniquely identify the installation authority.")
        identity = identities[0]
    need(isinstance(identity, str) and 0 < len(identity) <= 128 and not any(ord(c) < 32 for c in identity),
         "Invalid installation authority identity.")
    data = persistent_paths(selected, inventory, policy)
    need(data, "Selected stack has no discoverable persistent storage.")
    config_paths = [*configs, *env_files, manifest]
    recovery_roots = set()
    for container in selected:
        for mount in container.get("Mounts", []):
            if mount.get("Type") == "bind" and not mount.get("RW"):
                path = Path(mount["Source"])
                if path == Path("/var/run/docker.sock"):
                    continue
                if any(path.is_relative_to(Path(root)) for root in data):
                    continue
                compose_input(path.parent, policy, True)
                recovery_roots.add(path.parent)
                compose_input(path, policy)
                if path.is_file():
                    config_paths.append(compose_input(path, policy, False))
                elif path.is_dir():
                    config_paths.extend(compose_input(p, policy, False) for p in path.rglob("*") if p.is_file())
    recovery = recovery_inventory(selected, api, cwd, config_paths, policy, referenced_roots=recovery_roots)
    return {"layout": "compose-v1", "installed": installed, "model": model, "roles": roles,
            "apiService": api_service, "apiUrl": api_url, "installationId": identity, "project": project,
            "cwd": str(cwd), "manifest": str(manifest), "dataPaths": data,
            "externalOwnership": policy,
            "excludedOrphans": excluded,
            "openbaoRecovery": recovery,
            "configFiles": {str(x): sha(x) for x in sorted(set(config_paths))},
            "containers": {name: {"id": item["Id"], "image": item["Image"],
                                     "running": item.get("State", {}).get("Running", False)}
                           for name, item in by_service.items()}}


# Deprecated Cloudflare token wiring, keyed like .NET configuration (case-insensitive, "__" == ":").
LEGACY_DNS_KEYS = {"cloudflare:apitoken": "token", "cloudflare:apitokenfile": "file", "cloudflare:zoneid": "zone",
                   "cloudflare_api_token": "fallbackToken", "cloudflare_zone_id": "fallbackZone"}
CLOUDFLARE_TOKEN = re.compile(rb"[A-Za-z0-9_-]{1,256}")
CLOUDFLARE_ZONE = re.compile(r"[0-9a-fA-F]{32}")
MANAGED_DNS_MODEL = "managed-dns.json"
MANAGED_DNS_ERRORS = {
    "managed_dns_invalid": "Cloudflare rejected the token or zone, or the zone does not cover the managed domain",
    "managed_dns_validation_unavailable": "Cloudflare validation was unavailable",
    "managed_dns_credentials_unavailable": "OpenBao credential storage was unavailable",
    "revision_conflict": "the stored credential changed concurrently",
    "managed_dns_import_failed": "the API container could not run the import",
    "managed_dns_unverified": "the import did not report a stored credential for the configured zone",
    "managed_dns_legacy_token_unreadable": "the legacy token source could not be read",
}


class ManagedDnsFailure(Exception):
    def __init__(self, code):
        super().__init__(code)
        self.code = code if code in MANAGED_DNS_ERRORS or re.fullmatch(r"[a-z_]{1,64}", code or "") \
            else "managed_dns_import_failed"


def legacy_dns_key(key):
    return LEGACY_DNS_KEYS.get(str(key).replace("__", ":").lower())


def secret_target(entry):
    target = entry.get("target") or entry.get("source")
    return target if str(target).startswith("/") else "/run/secrets/" + str(target)


def legacy_token_file(service, model, target):
    """Host source of the container token file: an exact bind or Compose file secret, else a parent bind."""
    exact = [mount["source"] for mount in service.get("volumes", [])
             if mount.get("type") == "bind" and mount.get("target") == target]
    for entry in service.get("secrets", []) or []:
        if isinstance(entry, dict) and secret_target(entry) == target:
            definition = (model.get("secrets") or {}).get(entry.get("source")) or {}
            need(isinstance(definition.get("file"), str),
                 "Legacy Cloudflare token secret is not a host file; reconcile before upgrading.")
            exact.append(definition["file"])
    if exact:
        need(len(set(exact)) == 1, "Legacy Cloudflare token file has conflicting host sources; reconcile before upgrading.")
        return exact[0], True
    parents = [(mount["source"], PurePosixPath(target).relative_to(mount["target"]))
               for mount in service.get("volumes", [])
               if mount.get("type") == "bind" and isinstance(mount.get("target"), str)
               and PurePosixPath(target).is_relative_to(mount["target"])]
    need(len(parents) == 1, "Cannot map the legacy Cloudflare token file to a host source; reconcile before upgrading.")
    return str(Path(parents[0][0]) / parents[0][1]), False


def read_legacy_token(path, policy):
    try:
        path = compose_input(Path(path), policy, False, pin=False)
        need(path.stat().st_size <= 258, "oversized")
        token = path.read_bytes().rstrip(b"\r\n")
        need(CLOUDFLARE_TOKEN.fullmatch(token), "invalid")
        return token
    except (OSError, Refused):
        raise Refused("Legacy Cloudflare token file is unreadable or invalid; expected one protected token line. "
                      "Values are not logged.") from None


def legacy_managed_dns(discovery):
    """Return non-secret facts about legacy API/worker Cloudflare token wiring, and the token itself.

    Mirrors the product's precedence: ApiTokenFile, then ApiToken, then CLOUDFLARE_API_TOKEN; ZoneId, then
    CLOUDFLARE_ZONE_ID. Every configured service must resolve to the same zone and token.
    """
    model, policy = discovery["model"], discovery["externalOwnership"]
    services, sources, zones, tokens = [], [], set(), set()
    for name, component in sorted(discovery["roles"].items()):
        if component not in ("api", "worker"):
            continue
        service = model["services"][name]
        environment = service.get("environment") or {}
        need(isinstance(environment, dict), "Compose environment must be normalized.")
        found = {}
        for key, value in environment.items():
            kind = legacy_dns_key(key)
            if kind:
                need(kind not in found, "Duplicate legacy Cloudflare configuration keys; reconcile before upgrading.")
                found[kind] = (key, "" if value is None else str(value).strip())
        if not found:
            continue
        services.append(name)
        token = None
        if found.get("file", (None, ""))[1]:
            target = found["file"][1]
            need(target.startswith("/"), "Legacy Cloudflare token file must be an absolute container path.")
            host, exact = legacy_token_file(service, model, target)
            token = read_legacy_token(host, policy)
            sources.append({"service": name, "kind": "file", "target": target, "hostPath": host,
                            "mountRemoved": exact})
        else:
            for kind in ("token", "fallbackToken"):
                if found.get(kind, (None, ""))[1]:
                    token = found[kind][1].encode()
                    need(CLOUDFLARE_TOKEN.fullmatch(token),
                         "Legacy Cloudflare token configuration is invalid; reconcile before upgrading.")
                    sources.append({"service": name, "kind": "environment", "key": found[kind][0]})
                    break
        zone = found.get("zone", (None, ""))[1] or found.get("fallbackZone", (None, ""))[1]
        if token is not None:
            tokens.add(token)
            need(CLOUDFLARE_ZONE.fullmatch(zone), "Legacy Cloudflare token configuration lacks a valid zone ID; "
                                                  "reconcile before upgrading.")
        if zone:
            zones.add(zone.lower())
    if not tokens:
        return None, None
    need(len(tokens) == 1 and len(zones) == 1,
         "API and worker legacy Cloudflare configuration disagree; reconcile before upgrading.")
    return {"services": services, "zoneId": zones.pop(), "sources": sources}, tokens.pop()


def without_legacy_managed_dns(model, legacy):
    """Copy of a Compose model without the legacy Cloudflare token environment, file bindings and secrets."""
    model = json.loads(json.dumps(model))
    targets = {source["target"] for source in legacy["sources"] if source["kind"] == "file"}
    for name in legacy["services"]:
        service = model["services"][name]
        service["environment"] = {key: value for key, value in (service.get("environment") or {}).items()
                                  if not legacy_dns_key(key)}
        if "volumes" in service:
            service["volumes"] = [mount for mount in service["volumes"]
                                  if not (mount.get("type") == "bind" and mount.get("target") in targets)]
        if "secrets" in service:
            service["secrets"] = [entry for entry in service["secrets"]
                                  if not (isinstance(entry, dict) and secret_target(entry) in targets)]
            if not service["secrets"]:
                del service["secrets"]
    if model.get("secrets"):
        referenced = {entry.get("source") for service in model["services"].values()
                      for entry in service.get("secrets", []) or [] if isinstance(entry, dict)}
        model["secrets"] = {name: value for name, value in model["secrets"].items() if name in referenced}
        if not model["secrets"]:
            del model["secrets"]
    return model


def public_json(url):
    request = urllib.request.Request(url, headers={"Accept": "application/json"})
    with urllib.request.urlopen(request, timeout=20) as response:
        need(response.status == 200 and response.url == url, "Public identity endpoint redirected or failed.")
        return json.loads(response.read(1024 * 1024), object_pairs_hook=unique)


def public_revision(api_url, revision):
    value = public_json(api_url + "/api/instance")
    need(value.get("product") == "selfrun" and value.get("sourceRevision") == revision,
         "Public instance source identity differs from the selected revision.")


def tree_size(paths, exclusions=()):
    total = 0
    for value in paths:
        root = Path(value)
        for path in [root, *root.rglob("*")] if root.is_dir() else [root]:
            if any(path.is_relative_to(Path(excluded)) for excluded in exclusions):
                continue
            info = path.lstat()
            need(stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode),
                 "Persistent data contains sockets or devices; qualify its backup strategy first.")
            if path.is_symlink():
                need(not os.path.isabs(os.readlink(path)) and path.resolve().is_relative_to(root),
                     "Persistent data links outside its captured storage root.")
            elif path.is_file():
                total += info.st_size
    return total


def restore_copy(source, destination, hardlinks=None):
    """Copy authenticated staging data without filesystem-dependent ownership loss."""
    hardlinks = {} if hardlinks is None else hardlinks
    info = source.lstat()
    need(not destination.is_symlink(), "Refusing to restore through an existing symbolic link.")
    if stat.S_ISLNK(info.st_mode):
        os.symlink(os.readlink(source), destination)
    elif stat.S_ISDIR(info.st_mode):
        destination.mkdir(mode=0o700, exist_ok=True)
        need(destination.is_dir(), "Restore directory conflicts with an existing file.")
        for child in source.iterdir():
            restore_copy(child, destination / child.name, hardlinks)
    elif stat.S_ISREG(info.st_mode):
        if destination.exists():
            need(destination.is_file(), "Restore file conflicts with an existing directory.")
            destination.unlink()
        identity = (info.st_dev, info.st_ino)
        if info.st_nlink > 1 and identity in hardlinks:
            os.link(hardlinks[identity], destination, follow_symlinks=False)
        else:
            shutil.copyfile(source, destination, follow_symlinks=False)
            if info.st_nlink > 1:
                hardlinks[identity] = destination
    else:
        raise Refused("Unsupported authenticated restore item.")
    os.chown(destination, info.st_uid, info.st_gid, follow_symlinks=False)
    # chown can clear mode bits, so ownership must precede mode/timestamp/xattr restoration.
    shutil.copystat(source, destination, follow_symlinks=False)


def provision_host_prerequisites(contract):
    prerequisites = contract.get("hostPrerequisites", {})
    ubuntu = prerequisites.get("ubuntu", {})
    packages = ubuntu.get("packages", {})
    need(prerequisites.get("schemaVersion") == 1 and isinstance(packages, dict)
         and packages.get("age") == ["age", "age-keygen"]
         and all(re.fullmatch(r"[a-z0-9][a-z0-9+.-]*", name) and isinstance(commands, list) and commands
                 and all(isinstance(command, str) and re.fullmatch(r"[a-z0-9][a-z0-9+.-]*", command)
                         for command in commands) for name, commands in packages.items()),
         "Target release has not declared qualified host backup prerequisites.")
    missing = [name for name, commands in packages.items() if not all(shutil.which(command) for command in commands)]
    if not missing:
        return
    release = platform.freedesktop_os_release()
    need(release.get("ID") == "ubuntu" and release.get("VERSION_ID") in ubuntu.get("versions", [])
         and shutil.which("apt-get"), "Missing backup prerequisites require a declared supported Ubuntu apt host.")
    apt = ["env", "DEBIAN_FRONTEND=noninteractive", "apt-get",
           "-o", "Acquire::AllowInsecureRepositories=false",
           "-o", "Acquire::AllowWeakRepositories=false",
           "-o", "Acquire::AllowDowngradeToInsecureRepositories=false",
           "-o", "APT::Get::AllowUnauthenticated=false", "-o", "DPkg::Lock::Timeout=120"]
    run([*apt, "update"], timeout=600)
    run([*apt, "install", "--yes", "--no-install-recommends", *missing], timeout=600)
    need(all(shutil.which(command) for commands in packages.values() for command in commands),
         "Declared signed Ubuntu packages did not provide the required backup executables.")


def crypto():
    need(shutil.which("age") and shutil.which("age-keygen"), "Backup executables are unavailable; prepare the operation first.")
    directory = mkdir(ROOT / "keys")
    identity, recipients = directory / "identity.txt", directory / "recipients.txt"
    if not identity.exists():
        data = run(["age-keygen"])
        with identity.open("xb") as stream:
            stream.write(data)
        identity.chmod(0o600)
    protected(identity, False)
    need(not identity.stat().st_mode & 0o077, "Backup identity must be owner-only.")
    recipient = run(["age-keygen", "-y", identity])
    if recipients.exists():
        protected(recipients, False)
        need(recipients.read_bytes() == recipient, "Backup recipients differ from the escrowed identity.")
    else:
        with recipients.open("xb") as stream:
            stream.write(recipient)
        recipients.chmod(0o600)
    backup = mkdir(ROOT / "backups")
    return identity, recipients, backup


class Engine:
    def __init__(self, request, source, metadata, contract, local):
        global COMMAND_LOG
        self.request, self.source, self.metadata, self.contract, self.local = request, source, metadata, contract, local
        self.directory = mkdir(ROOT / "operations" / request["operationId"])
        COMMAND_LOG = self.directory / "commands.log"
        request_path = self.directory / "request.json"
        if request_path.exists():
            need(read(protected(request_path, False)) == request, "Operation UUID is already pinned to another request.")
        else:
            atomic(request_path, request)
        self.record_path = self.directory / "operation.json"
        self.record = read(protected(self.record_path, False)) if self.record_path.exists() else None
        if self.record:
            need(self.record.get("schemaVersion") == 1 and self.record.get("phaseVersion") == 1
                 and self.record.get("request") == request, "Unknown or mismatched operation record.")

    def save(self, phase, **updates):
        need(self.record is not None, "Operation has not been discovered.")
        self.record.update(updates, phase=phase)
        atomic(self.record_path, self.record)

    def response(self, state=None, **extra):
        record = self.record or {}
        phase = record.get("phase", "idle")
        default = {"checked": "checked", "prepared": "prepared", "upgraded": "upgraded",
                   "restored_fenced": "restored_fenced", "restored": "restored", "failed": "failed"}.get(phase, "running")
        return {"protocolVersion": 1, "state": state or default, "operationId": self.request["operationId"],
                "sourceRevision": (record.get("restoredRevision") if phase in ("restored", "restored_fenced") else
                                   self.metadata["sourceRevision"] if phase == "upgraded" else
                                   record.get("discovery", {}).get("installed", {}).get("sourceRevision",
                                                                                     self.request["expectedRevision"])),
                "phase": phase, "maintenance": "unknown",
                **({"managedDns": {key: record["managedDns"][key] for key in ("result", "code", "legacyWiring")
                                   if key in record["managedDns"]}} if record.get("managedDns") else {}),
                **extra}

    def discover(self):
        if self.record:
            if self.record["phase"] in ("checked", "prepared", "building"):
                self.recheck()
            elif self.record["phase"] == "upgraded":
                self.verify_completed()
            return self.response("checked", layout=self.record["discovery"]["layout"])
        discovery = seed_discover(self.request) if INSTALLATION.exists() else compose_discover(self.request)
        target = read(self.source / "packaging/server/release.json")
        compatible(self.contract, discovery["layout"], discovery["installed"], target)
        if discovery["layout"] == "compose-v1":
            public_revision(discovery["apiUrl"], self.request["expectedRevision"])
        self.record = {"schemaVersion": 1, "phaseVersion": 1, "request": self.request,
                       "discovery": discovery, "targetRevision": self.metadata["sourceRevision"],
                       "sourceSha256": self.request["sourceSha256"], "creatorRunnerSha256": sha(Path(__file__)),
                       "backupSchemaVersion": 1}
        self.save("checked")
        return self.response(layout=discovery["layout"])

    def compose(self, model="previous.json", *arguments, input=None):
        d = self.record["discovery"]
        return run(["docker", "compose", "--project-name", d["project"], "--project-directory", d["cwd"],
                    "-f", self.directory / model, *arguments], input=input)

    def authority(self, action, model="previous.json", operation_id=None):
        d = self.record["discovery"]
        payload = {"installationId": d["installationId"],
                   "operationId": self.request["operationId"] if operation_id is None else operation_id}
        value = json.loads(self.compose(model, "run", "--rm", "-T", "--no-deps", d["apiService"],
                                        "maintenance", action, "--stdin", input=json.dumps(payload).encode())
                           .decode().strip().splitlines()[-1], object_pairs_hook=unique)
        need(value.get("operation") == action and value.get("result") in ("ok", "drained", "not_drained"),
             "Maintenance authority refused this operation; nothing further was changed.")
        if action in ("status", "fence", "drain-status"):
            authority = (value.get("status", {}).get("authority", {}) if action == "drain-status"
                         else value.get("authority", {}))
            need(authority.get("localHostAuthorized") is True, "This host does not hold installation authority.")
        return value

    def seed_inputs(self):
        d = self.record["discovery"]
        config = protected(Path(d["config"]), False)
        need(sha(config) == d["configSha256"] and read(config) == d["installed"]["configuration"],
             "Original installation configuration changed.")
        archive = config.parent / "assets" / self.request["sourceSha256"] / "source.tar.gz"
        mkdir(archive.parent)
        original = ROOT / "releases" / self.request["sourceSha256"] / "source.tar.gz"
        if not archive.exists():
            shutil.copyfile(original, archive)
            archive.chmod(0o600)
        protected(archive, False)
        need(sha(archive) == self.request["sourceSha256"], "Canonical operation source archive differs.")
        self.local.extract_source(archive, self.request["sourceSha256"], archive.parent / "source")
        return archive

    def seed_command(self, action, *, previous=False):
        d = self.record["discovery"]
        archive = Path(d["archive"]) if previous else self.seed_inputs()
        digest = d["previousSourceSha256"] if previous else self.request["sourceSha256"]
        canonical = Path(d["config"]).parent / "assets" / digest / "source.tar.gz"
        if archive != canonical:
            mkdir(canonical.parent)
            if not canonical.exists():
                shutil.copyfile(archive, canonical)
                canonical.chmod(0o600)
            archive = canonical
        need(sha(protected(archive, False)) == digest, "Retained maintenance source hash differs.")
        metadata = self.local.extract_source(archive, digest, archive.parent / "source")
        runner = archive.parent / "source/scripts/self-hosting/local_source.py"
        protected(runner, False)
        identity, recipients, default_backups = crypto()
        backups = Path(self.record.get("backupRoot", str(default_backups)))
        executable = ["python3", "-EsB", str(runner)]
        if previous and re.fullmatch(r"\d+\.\d+\.\d+-local\.[0-9a-f]{40}", metadata["serverVersion"]):
            need(metadata["serverVersion"].endswith("-local." + metadata["sourceRevision"])
                 and self.contract["transitions"]["seeded-v1"].get("guidedSourceRecovery") == "exact-source-revision-v1",
                 "Previous guided source recovery is not qualified by this target.")
            executable = ["python3", "-EsB", "-c", GUIDED_RECOVERY, str(runner),
                          metadata["sourceRevision"], metadata["serverVersion"]]
        command = [*executable, "maintenance", action, "--source-archive", str(archive),
                   "--sha256", digest, "--tag", "server-v" + metadata["serverVersion"], "--config", d["config"],
                   "--recovery-dir", d["recoveryDir"], "--backup-dir", str(backups),
                   "--identity-file", str(identity), "--recipients-file", str(recipients)]
        for address in d["publicAddresses"]:
            command += ["--public-address", address]
        state = d["installed"]
        if state.get("testAcme"):
            overlay = state["testAcme"]
            archive_dir = Path(d["archive"]).parent
            possible = [archive_dir / name for name in ("test-acme-directory-ca.pem", "test-acme-ca.pem")]
            cas = [path for path in possible if path.exists() and sha(protected(path, False)) == overlay["directoryCaSha256"]]
            need(len(cas) == 1, "Cannot identify the stored test ACME certificate.")
            command += ["--test-acme-directory", overlay["directory"], "--test-acme-directory-ca", str(cas[0]),
                        "--test-acme-directory-ca-sha256", overlay["directoryCaSha256"]]
        if state.get("testHetzner"):
            command += ["--test-hetzner-api", state["testHetzner"]["baseUrl"]]
            addresses = d["publicAddresses"]
            if len(addresses) == 1:
                address = ipaddress.ip_address(addresses[0])
                private = ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")
                if address.version == 4 and any(address in ipaddress.ip_network(network) for network in private):
                    command += ["--vps-simulator-ipv4", str(address)]
        if action == "upgrade":
            command += ["--previous-source-sha256", d["previousSourceSha256"]]
        return command

    def recheck(self):
        d = self.record["discovery"]
        if d["layout"] == "seeded-v1":
            current = read(protected(INSTALLATION, False))
            need(current == d["installed"], "Installation changed after discovery; create a new operation.")
            need(sha(Path(d["config"])) == d["configSha256"], "Original configuration changed after discovery.")
        else:
            recheck_ownership(d)
            for path, digest in d["configFiles"].items():
                need(sha(compose_input(Path(path), d["externalOwnership"], False, pin=False)) == digest,
                     "Compose configuration changed after preparation.")
            current = compose_discover(self.request)
            need(current == d, "Compose stack or storage changed after preparation; create a new operation.")

    def choose_backup(self):
        d = self.record["discovery"]
        _, _, default = crypto()
        exclusions = []
        for path in d["dataPaths"]:
            reserved = Path(path) / ".selfrun-upgrade-backups"
            if reserved.exists():
                backup_directory(reserved, d["externalOwnership"])
                exclusions.append(str(reserved))
        size = tree_size(d["dataPaths"] + list(d["configFiles"]), exclusions)
        # Retain the encrypted original and enough space to stage an authenticated restore.
        required = size * 2 + size // 5 + 1024**3
        destination = default
        if shutil.disk_usage(default).free <= required:
            options = []
            for path in d["dataPaths"]:
                if not Path(path).is_dir():
                    continue
                try:
                    compose_input(Path(path), d["externalOwnership"], True, pin=False)
                except Refused:
                    continue
                options.append(Path(path))
            options.sort(key=lambda path: shutil.disk_usage(path).free, reverse=True)
            need(options and shutil.disk_usage(options[0]).free > required,
                 "Insufficient backup disk space; provision capacity on the stack filesystem before upgrading.")
            reserved = backup_directory(options[0] / ".selfrun-upgrade-backups", d["externalOwnership"], create=True)
            destination = backup_directory(reserved / hashlib.sha256(d["installationId"].encode()).hexdigest(),
                                           d["externalOwnership"], create=True)
            if str(reserved) not in exclusions:
                exclusions.append(str(reserved))
        return str(destination), exclusions

    def hold_images(self, images):
        holds = self.record.get("imageHolds", {})
        for image in sorted(set(images)):
            need(IMAGE.fullmatch(image), "Cannot retain a mutable image reference.")
            name = "selfrun-upgrade-" + self.request["operationId"] + "-" + image[7:23]
            exists = run(["docker", "container", "ls", "-aq", "--filter", "name=^/" + name + "$"]).decode().strip()
            if exists:
                container = json.loads(run(["docker", "inspect", exists]))[0]
                need(container["Image"] == image and not container["State"]["Running"],
                     "Conflicting image-retention container.")
            else:
                run(["docker", "create", "--name", name, "--label", "com.selfrun.upgrade.image-hold=true",
                     "--entrypoint", "/selfrun-image-hold-never-start", image])
            holds[image] = name
        self.save(self.record["phase"], imageHolds=holds)

    def prepare(self):
        self.discover()
        if self.record["phase"] in ("prepared", "upgraded"):
            self.verify_plan()
            if self.record["phase"] == "upgraded":
                self.verify_completed()
            return self.response()
        need(self.record["phase"] in ("checked", "building"), "Interrupted activation requires explicit recovery.")
        self.recheck()
        provision_host_prerequisites(self.contract)
        crypto()
        d = self.record["discovery"]
        if d["layout"] == "compose-v1":
            backup_root, exclusions = self.choose_backup()
            self.save(self.record["phase"], backupRoot=backup_root, backupExclusions=exclusions)
            atomic_compose(self.directory / "previous.json", d["model"])
            self.authority("status")
            self.hold_images(service["image"] for service in d["model"]["services"].values())
        else:
            status = json_run(self.seed_command("status", previous=True), allowed=(0, 2))
            need(status.get("state") == "maintenance_idle"
                 and (status.get("authority") or {}).get("state") == "open",
                 "Original source cannot verify idle maintenance authority before build.")
            self.hold_images(d["installed"]["images"].values())
        self.save("building")
        archive = self.seed_inputs() if d["layout"] == "seeded-v1" else None
        source = archive.parent / "source" if archive else self.source
        output = mkdir(source / ".local/artifacts/local-seed")
        native = {"x86_64": "linux/amd64", "aarch64": "linux/arm64"}.get(platform.machine())
        need(native, "Unsupported native build architecture.")
        release = load_module("upgrade_release", source / "scripts/server-release/release.py")
        images = self.local.build_images(source, output, self.metadata, native, release)
        self.hold_images(images.values())
        if d["layout"] == "compose-v1":
            candidate = json.loads(json.dumps(d["model"]))
            for service, component in d["roles"].items():
                if component == "telemetry":
                    iid = output / "telemetry.iid"
                    run(["docker", "build", "--platform", native, "--file", source / "modules/telemetry/Dockerfile",
                         "--label", "org.opencontainers.image.revision=" + self.metadata["sourceRevision"],
                         "--iidfile", iid, source])
                    images[component] = inspect_image(iid.read_text().strip())
                candidate["services"][service]["image"] = images.get(component, "")
            dashboard = next(name for name, value in d["roles"].items() if value == "dashboard")
            service = candidate["services"][dashboard]
            old = d["model"]["services"][dashboard]
            ports = [int(x["target"]) for x in old.get("ports", [])]
            if not ports:
                ports = [int(str(x).split("/")[0]) for x in old.get("expose", [])]
            if not ports:
                item = json.loads(run(["docker", "inspect", d["containers"][dashboard]["id"]]))[0]
                ports = [int(x.split("/")[0]) for x in item["Config"].get("ExposedPorts", {})]
            need(len(set(ports)) == 1, "Cannot uniquely derive the resident dashboard port.")
            standalone = output / "dashboard-standalone.iid"
            dependencies = read(source / "packaging/server/release.json")["dependencies"]
            dashboard_tag = "selfrun-upgrade-dashboard:" + images["dashboard"].removeprefix("sha256:")
            run(["docker", "image", "tag", images["dashboard"], dashboard_tag])
            need(inspect_image(dashboard_tag) == images["dashboard"], "Standalone dashboard source image differs.")
            run(["docker", "build", "--platform", native, "--file",
                 source / "scripts/self-hosting/dashboard-standalone.Dockerfile",
                 "--build-arg", "DASHBOARD_IMAGE=" + dashboard_tag,
                 "--build-arg", "CADDY_IMAGE=" + dependencies["caddy"],
                 "--label", "org.opencontainers.image.revision=" + self.metadata["sourceRevision"],
                 "--iidfile", standalone, source])
            need(inspect_image(dashboard_tag) == images["dashboard"], "Standalone dashboard source image changed during build.")
            service["image"] = inspect_image(standalone.read_text().strip())
            service.pop("entrypoint", None)
            service.pop("command", None)
            service.pop("healthcheck", None)
            service["environment"] = {**service.get("environment", {}), "SELFRUN_DASHBOARD_PORT": str(ports[0])}
            runtime = {"apiBaseUrl": d["apiUrl"], "appDomain": environments(
                json.loads(run(["docker", "inspect", d["containers"][d["apiService"]]["id"]]))[0]
            ).get("ManagedDomains__Suffix"), "sourceUrl": "https://github.com/muniperez/selfrun/tree/" + self.metadata["sourceRevision"],
                       "auth": {"origin": d["apiUrl"], "capabilitiesUrl": d["apiUrl"] + "/api/account/capabilities"}}
            need(runtime["appDomain"], "Cannot derive public dashboard application domain.")
            runtime_dir = mkdir(self.directory / "dashboard")
            atomic(runtime_dir / "runtime-config.json", runtime)
            service.setdefault("volumes", []).append({"type": "bind", "source": str(runtime_dir),
                                                      "target": "/etc/selfrun-dashboard", "read_only": True})
            api_env = candidate["services"][d["apiService"]].setdefault("environment", {})
            api_env["Database__RunMigrationsOnStartup"] = "false"
            api_env["Bootstrap__InstallationId"] = d["installationId"]
            atomic_compose(self.directory / "candidate.json", candidate)
            self.hold_images(service["image"] for service in candidate["services"].values())
            # The candidate keeps legacy Cloudflare wiring until activation verifies the stored credential.
            legacy, _ = legacy_managed_dns(d)
            if legacy:
                atomic_compose(self.directory / MANAGED_DNS_MODEL, without_legacy_managed_dns(candidate, legacy))
            self.save(self.record["phase"], managedDnsLegacy=legacy)
        plan = {name: sha(self.directory / name) for name in self.plan_files()} if d["layout"] == "compose-v1" else {}
        self.save("prepared", images=images, planSha256=plan)
        return self.response()

    def plan_files(self):
        return ("previous.json", "candidate.json", *((MANAGED_DNS_MODEL,) if self.record.get("managedDnsLegacy") else ()))

    def runtime_model(self):
        """Compose model of the running candidate: without legacy DNS wiring once its removal started."""
        wiring = (self.record.get("managedDns") or {}).get("legacyWiring")
        return MANAGED_DNS_MODEL if wiring in ("removing", "removed") else "candidate.json"

    def verify_plan(self):
        if self.record["discovery"]["layout"] == "compose-v1":
            need(set(self.record.get("planSha256", {})) == set(self.plan_files()),
                 "Prepared immutable plan inventory is incomplete.")
        for name, digest in self.record.get("planSha256", {}).items():
            need(sha(protected(self.directory / name, False)) == digest,
                 "Prepared immutable plan changed; nothing was stopped.")

    def verify_completed(self):
        d = self.record["discovery"]
        if d["layout"] == "seeded-v1":
            installed = read(protected(INSTALLATION, False))
            need(installed.get("sourceRevision") == self.metadata["sourceRevision"]
                 and installed.get("sourceArchiveSha256") == self.request["sourceSha256"],
                 "Completed operation no longer matches the installed source.")
        else:
            recheck_compose_orphans(d)
            public_revision(d["apiUrl"], self.metadata["sourceRevision"])
            authority = self.authority("status", self.runtime_model()).get("authority", {})
            need(authority.get("state") == "open", "Completed operation is no longer clear of maintenance fencing.")

    @staticmethod
    def verify_tar(archive, paths):
        seen = set()
        for item in archive:
            parts = PurePosixPath(item.name).parts
            need(parts and parts[0].isdigit() and int(parts[0]) < len(paths)
                 and not item.name.startswith("/") and ".." not in parts and item.name not in seen
                 and (item.isdir() or item.isfile() or item.issym() or item.islnk()),
                 "Unsafe backup archive member.")
            seen.add(item.name)
            if item.issym():
                target = PurePosixPath(item.name).parent / item.linkname
                need(not item.linkname.startswith("/") and ".." not in target.parts,
                     "Unsafe snapshot symbolic link.")
            if item.islnk():
                need(not item.linkname.startswith("/") and ".." not in PurePosixPath(item.linkname).parts
                     and PurePosixPath(item.linkname).parts[0] == parts[0], "Unsafe snapshot hard link.")
        need(all(str(index) in seen for index in range(len(paths))), "Snapshot is incomplete.")

    def snapshot_paths(self):
        d = self.record["discovery"]
        return d["dataPaths"] + [path for path in d["configFiles"]
                                if not any(Path(path).is_relative_to(Path(p)) for p in d["dataPaths"])]

    def authenticated_snapshot(self, archive, paths, destination=None):
        identity, _, _ = crypto()
        process = subprocess.Popen(["age", "-d", "-i", str(identity), str(archive)],
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            with tarfile.open(fileobj=process.stdout, mode="r|") as snapshot:
                if destination is None:
                    self.verify_tar(snapshot, paths)
                else:
                    # The complete stream was authenticated and checked in a separate pass.
                    snapshot.extractall(destination, numeric_owner=True, filter="fully_trusted")
            while process.stdout.read(1024 * 1024):
                pass
            need(process.wait(timeout=60) == 0, "Backup authentication failed; no migration is permitted.")
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()
            process.stdout.close()
            process.stderr.close()

    def capture(self):
        _, recipients, _ = crypto()
        policy = self.record["discovery"]["externalOwnership"]
        destination = backup_directory(Path(self.record["backupRoot"]) / self.request["operationId"], policy, create=True)
        encrypted = destination / "snapshot.tar.age"
        need(not encrypted.exists(), "Incomplete snapshot exists; preserve it and create a new operation.")
        paths = self.snapshot_paths()
        exclusions = [Path(path) for path in self.record["backupExclusions"]]
        tree_size(paths, exclusions)
        with encrypted.open("xb") as target:
            encrypted.chmod(0o600)
            process = subprocess.Popen(["age", "-R", str(recipients)], stdin=subprocess.PIPE, stdout=target,
                                       stderr=subprocess.PIPE)
            try:
                with tarfile.open(fileobj=process.stdin, mode="w|", format=tarfile.PAX_FORMAT) as snapshot:
                    for index, value in enumerate(paths):
                        root = Path(value)

                        def include(member):
                            relative = PurePosixPath(member.name).parts[1:]
                            path = root.joinpath(*relative)
                            return None if any(path.is_relative_to(excluded) for excluded in exclusions) else member

                        snapshot.add(root, arcname=str(index), recursive=True, filter=include)
                process.stdin.close()
                need(process.wait(timeout=60) == 0, "Encrypted snapshot capture failed; no migration was started.")
                target.flush()
                os.fsync(target.fileno())
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
                if not process.stdin.closed:
                    process.stdin.close()
                process.stderr.close()
        self.authenticated_snapshot(encrypted, paths)
        manifest = {"schemaVersion": 1, "operationId": self.request["operationId"], "paths": paths,
                    "exclusions": self.record["backupExclusions"], "sha256": sha(encrypted),
                    "sourceRevision": self.request["expectedRevision"],
                    "creatorRunnerSha256": self.record["creatorRunnerSha256"],
                    "previousModelSha256": sha(self.directory / "previous.json"),
                    "consistency": "writers-stopped-data-services-paused-crash-consistent"}
        atomic(destination / "complete.json", manifest, backup_policy=policy)
        return str(destination)

    def seed_journal(self):
        path = INSTALLATION.parent / "maintenance.json"
        return read(protected(path, False)) if path.exists() else {}

    def seed_participants(self, current, *, previous=False):
        bundle = protected(Path(current["bundlePath"]), True)
        need(bundle == INSTALLATION.parent / "bundle", "Seeded installation bundle identity differs.")
        command = self.seed_command("status", previous=previous)
        need(command[:2] == ["python3", "-EsB"], "Inspect the exact installed source.")
        if command[2] == "-c":
            need(previous and command[3] == GUIDED_RECOVERY and command[5] == current["sourceRevision"],
                 "Unknown previous-source inspection bridge.")
            runner, arguments = command[4], command[7:]
        else:
            runner, arguments = command[2], command[3:]
        inspected = json_run(["python3", "-EsB", "-c", SEED_INSPECTION, runner,
                              current["sourceRevision"], *arguments])
        need(inspected.get("state") == "maintenance_idle", "Cannot inspect installed seeded Compose configuration.")
        configs, envs = inspected["configFiles"], inspected["envFiles"]
        need(configs and envs and all(protected(Path(path), False).parent == bundle for path in configs + envs),
             "Seeded Compose configuration escaped its verified installed bundle.")
        model, hashes = inspected["model"], inspected["hashes"]
        image_ids, seen, selected = {}, set(), []
        for item in containers():
            labels = item["Config"].get("Labels") or {}
            if labels.get("com.docker.compose.project") != "selfrun":
                continue
            service = labels.get("com.docker.compose.service")
            need(labels.get("com.docker.compose.project.working_dir") == str(bundle)
                 and labels.get("com.docker.compose.project.config_files", "").split(",") == configs
                 and labels.get("com.docker.compose.project.environment_file", "").split(",") == envs
                 and service in model["services"] and service not in seen,
                 "Seeded project contains foreign Compose configuration or participants.")
            need(labels.get("com.selfrun.installation-id", current["installationId"]) == current["installationId"],
                 "Seeded participant explicitly belongs to a different installation.")
            image = model["services"][service]["image"]
            if image not in image_ids:
                image_ids[image] = inspect_image(image)
            need(item["Image"] == image_ids[image], "Seeded service image differs from the installed immutable inventory.")
            retained = (not previous and image in current.get("dependencies", {}).values()
                        and item["Config"].get("Image") == image
                        and self.record.get("seedPreviousParticipants", {}).get(service) == seed_participant_identity(item))
            need(service in hashes and HEX64.fullmatch(hashes[service])
                 and (labels.get("com.docker.compose.config-hash") == hashes[service] or retained),
                 "Seeded service configuration or bindings differ from its verified installed source and prior inventory.")
            seen.add(service)
            selected.append(item)
        need({"postgres", "openbao", "api", "worker"} <= seen, "Seeded runtime participants are incomplete.")
        atomic(self.directory / ("seed-previous-runtime.json" if previous else "seed-runtime.json"), inspected)
        return selected

    def seed_apply(self):
        need(self.seed_journal().get("pendingUpgrade") is None,
             "Existing or interrupted maintenance requires explicit recovery; migrations are never blindly replayed.")
        previous = self.seed_participants(self.record["discovery"]["installed"], previous=True)
        self.save("prepared", seedPreviousParticipants={
            item["Config"]["Labels"]["com.docker.compose.service"]: seed_participant_identity(item)
            for item in previous})
        self.save("activating")
        try:
            result = json_run(self.seed_command("upgrade"))
            need(result.get("state") == "upgraded", "Maintenance did not report a completed upgrade.")
            current = read(protected(INSTALLATION, False))
            need(current.get("sourceRevision") == self.metadata["sourceRevision"]
                 and current.get("sourceArchiveSha256") == self.request["sourceSha256"],
                 "Installed source identity differs after maintenance.")
            backup = self.seed_backup(self.seed_journal(), result)
            self.save("upgraded", maintenanceResult=result, seedBackup=backup)
        except BaseException:
            journal = self.seed_journal()
            self.save("failed", recoveryRequired=True, maintenanceJournal=journal,
                      seedBackup=self.seed_backup(journal))
            raise
        return self.response()

    def seed_backup(self, journal, result=None):
        d = self.record["discovery"]
        pending = journal.get("pendingUpgrade") or {}
        if (pending.get("toTag") == self.request["tag"]
                and pending.get("previousRelease", {}).get("sourceArchiveSha256") == d["previousSourceSha256"]
                and pending.get("backupArchive") and pending.get("backupId")):
            return {"archive": pending["backupArchive"], "backupId": pending["backupId"]}
        successful = result or journal.get("lastSuccessfulUpgrade") or {}
        last = journal.get("lastSuccessfulBackup") or {}
        if (successful.get("toTag") == self.request["tag"]
                and successful.get("fromTag") == d["installed"]["releaseTag"]
                and successful.get("backupId") and successful.get("backupId") == last.get("backupId")):
            return {"archive": last.get("archive"), "backupId": last["backupId"]}
        return None

    def drain(self, model, operation_id=None):
        deadline = time.monotonic() + 1800
        while True:
            result = (self.authority("drain-status", model) if operation_id is None
                      else self.authority("drain-status", model, operation_id))
            if operation_id is not None:
                self.require_restore_fence(result.get("status", {}).get("authority", {}), operation_id)
            if result["result"] == "drained":
                return
            need(time.monotonic() < deadline, "Accepted work did not drain; no migration or restore was attempted.")
            time.sleep(2)

    def apply(self):
        need(self.record and self.record["phase"] in ("prepared", "upgraded"),
             "Apply requires this exact prepared operation; interrupted activation requires explicit restore.")
        if self.record["phase"] == "upgraded":
            self.verify_completed()
            return self.response()
        self.verify_plan()
        self.recheck()
        if self.record["discovery"]["layout"] == "seeded-v1":
            return self.seed_apply()
        d = self.record["discovery"]
        writers = [name for name in d["roles"] if d["containers"][name]["running"]]
        dependencies = [value["id"] for name, value in d["containers"].items()
                        if name not in writers and value["running"]]
        paused, fenced, stopped = [], False, False
        self.save("fencing")
        try:
            self.authority("fence")
            fenced = True
            self.save("draining")
            self.drain("previous.json")
            self.save("stopping")
            stopped = True
            self.compose("previous.json", "stop", *writers)
            self.save("capturing")
            for identity in dependencies:
                run(["docker", "pause", identity])
                paused.append(identity)
            backup = self.capture()
            self.save("backed_up", backup=backup)
        except BaseException:
            self.save("failed", recoveryRequired=stopped)
            raise
        finally:
            unpause_failed = False
            for identity in reversed(paused):
                try:
                    run(["docker", "unpause", identity])
                except BaseException:
                    unpause_failed = True
            if self.record["phase"] == "failed" and fenced and not unpause_failed:
                try:
                    if stopped:
                        self.compose("previous.json", "up", "-d", "--no-deps", *writers)
                    self.authority("release")
                    self.save("failed", recoveryRequired=False)
                except BaseException:
                    pass
            need(not unpause_failed, "Dependency unpause failed; services remain fenced and require recovery.")
        try:
            self.save("migrating")
            self.compose("candidate.json", "run", "--rm", "-T", "--no-deps", d["apiService"], "migrate")
            self.save("migrated")
            manifest = {**d["installed"], **read(self.source / "packaging/server/release.json"),
                        "sourceRevision": self.metadata["sourceRevision"],
                        "serverVersion": self.metadata["serverVersion"],
                        "releaseTag": self.request["tag"],
                        "cliCompatibility": self.metadata["cliCompatibility"]}
            publish_compose_manifest(Path(d["manifest"]), manifest, d["externalOwnership"])
            self.save("starting")
            self.compose("candidate.json", "up", "-d", "--no-deps", *writers)
            self.verify_live(self.metadata["sourceRevision"], "candidate.json")
            self.save("verified")
            model = self.transition_managed_dns(writers)
            self.authority("release", model)
            self.save("upgraded")
        except BaseException:
            self.save("failed", recoveryRequired=True, migrationMayHaveRun=True)
            try:
                self.compose("candidate.json", "stop", *writers)
            except BaseException:
                pass
            raise
        return self.response()

    def managed_dns(self, *arguments, token=None):
        """Run the host managed DNS command in the running candidate API; the token is passed only on stdin."""
        d = self.record["discovery"]
        command = ["docker", "compose", "--project-name", d["project"], "--project-directory", d["cwd"],
                   "-f", str(self.directory / "candidate.json"), "exec", "-T", d["apiService"],
                   "dotnet", "Selfrun.Api.dll", "managed-dns", *arguments]

        def redact(value):
            return value.replace(token, b"[redacted]") if token else value
        try:
            result = subprocess.run(command, input=token + b"\n" if token else b"", stdout=subprocess.PIPE,
                                    stderr=subprocess.PIPE, timeout=600)
        except (OSError, subprocess.SubprocessError):
            raise ManagedDnsFailure("managed_dns_import_failed") from None
        stdout, stderr = redact(result.stdout), redact(result.stderr)
        if COMMAND_LOG is not None:
            with COMMAND_LOG.open("ab") as log:
                log.write(json.dumps(command).encode() + b"\n" + stdout + stderr)
            COMMAND_LOG.chmod(0o600)
        if result.returncode != 0:
            try:
                code = json.loads(stderr.decode().strip().splitlines()[-1])["code"]
            except (ValueError, KeyError, TypeError, IndexError):
                code = "managed_dns_import_failed"
            raise ManagedDnsFailure(code if isinstance(code, str) else "managed_dns_import_failed")
        try:
            value = json.loads(stdout.decode().strip().splitlines()[-1], object_pairs_hook=unique)
            need(isinstance(value, dict) and isinstance(value.get("status"), dict), "status")
            return value
        except (ValueError, IndexError, Refused):
            raise ManagedDnsFailure("managed_dns_unverified") from None

    def transition_managed_dns(self, writers):
        """Store the legacy Cloudflare token once, then recreate API/worker without its wiring.

        Fails closed: unless the stored credential is verified, the candidate keeps its legacy wiring and the
        operation records a non-secret error code. A credential already stored (possibly rotated) is never
        overwritten. The operator's host token file is left in place.
        """
        legacy = self.record.get("managedDnsLegacy")
        if not legacy:
            return "candidate.json"
        d = self.record["discovery"]
        files = sorted({source["hostPath"] for source in legacy["sources"] if source["kind"] == "file"})
        try:
            status = self.managed_dns("status")["status"]
            if status.get("source") == "stored":
                result = "already_stored"
            else:
                try:
                    current, token = legacy_managed_dns(d)
                except Refused:
                    raise ManagedDnsFailure("managed_dns_legacy_token_unreadable") from None
                if current != legacy:
                    raise ManagedDnsFailure("managed_dns_legacy_token_unreadable")
                output = self.managed_dns("import", "--zone-id", legacy["zoneId"], "--stdin", token=token)
                status = output["status"]
                if not (output.get("outcome") in ("configured", "rotated", "unchanged")
                        and status.get("configured") is True and status.get("source") == "stored"
                        and str(status.get("zoneId", "")).lower() == legacy["zoneId"]):
                    raise ManagedDnsFailure("managed_dns_unverified")
                result = "imported"
        except ManagedDnsFailure as error:
            self.save(self.record["phase"], managedDns={
                "result": "import_failed", "code": error.code, "legacyWiring": "retained", "hostTokenFiles": files})
            return "candidate.json"
        services = [name for name in legacy["services"] if name in writers]
        self.save(self.record["phase"], managedDns={"result": result, "legacyWiring": "removing",
                                                     "hostTokenFiles": files})
        if services:
            self.compose(MANAGED_DNS_MODEL, "up", "-d", "--no-deps", *services)
            self.verify_live(self.metadata["sourceRevision"], MANAGED_DNS_MODEL)
        self.save(self.record["phase"], managedDns={"result": result, "legacyWiring": "removed",
                                                     "hostTokenFiles": files})
        return MANAGED_DNS_MODEL

    def verify_live(self, revision, model):
        d = self.record["discovery"]
        deadline = time.monotonic() + 180
        while True:
            try:
                public_revision(d["apiUrl"], revision)
                runtime = public_json(self.request["instanceUrl"] + "/runtime-config.json")
                need(runtime.get("apiBaseUrl") == d["apiUrl"], "Dashboard API origin differs from the selected instance.")
                with urllib.request.urlopen(self.request["instanceUrl"] + "/", timeout=20) as response:
                    need(response.status == 200 and response.url == self.request["instanceUrl"] + "/",
                         "Dashboard is not ready.")
                payload = json.dumps({"installationId": d["installationId"]}).encode()
                bootstrap = json.loads(self.compose(model, "run", "--rm", "-T", "--no-deps", d["apiService"],
                                                    "bootstrap", "status", "--stdin", input=payload)
                                       .decode().strip().splitlines()[-1])
                need(bootstrap.get("state") == "ready", "Bootstrap is not ready.")
                return
            except (OSError, ValueError, KeyError):
                if time.monotonic() >= deadline:
                    raise Refused("Public revision, dashboard or bootstrap readiness did not verify.") from None
                time.sleep(3)

    def seed_restore(self, confirm=False):
        journal = self.seed_journal()
        if confirm:
            pending = journal.get("pendingRestore")
            need(self.record["phase"] == "restored_fenced" and isinstance(pending, dict),
                 "No verified restore awaits explicit confirmation.")
            result = json_run(self.seed_command("restore-confirm", previous=True)
                              + ["--confirm-operation-id", pending["operationId"]])
            need(result.get("state") == "restore_confirmed", "Restore confirmation failed.")
            self.save("restored")
            return self.response()
        if self.record["phase"] in ("restored_fenced", "restored"):
            return self.response()
        need(self.record["phase"] in ("failed", "activating", "upgraded"), "No activation backup is available to restore.")
        backup = self.record.get("seedBackup") or self.seed_backup(journal)
        need(isinstance(backup, dict), "Cannot identify a retained pre-upgrade backup.")
        archive = backup.get("archive")
        need(isinstance(archive, str), "Pre-upgrade backup archive is missing.")
        previous = self.record["discovery"]["installed"]
        # A previous release cannot authenticate a different currently installed
        # bundle. Establish/drain authority with the current source, then stop
        # only this installation's participants before its offline restore.
        current = read(protected(INSTALLATION, False))
        if current.get("sourceArchiveSha256") != self.record["discovery"]["previousSourceSha256"]:
            if not journal.get("pendingUpgrade") and self.record["phase"] == "upgraded":
                transfer = json_run(self.seed_command("transfer") + ["--keep-fenced"])
                need(transfer.get("state") == "transferred" and transfer.get("released") is False,
                     "Current source did not establish a retained restore fence.")
            status = json_run(self.seed_command("status"), allowed=(0, 2))
            authority = status.get("authority") or {}
            need(authority.get("state") == "fenced" and authority.get("localHostAuthorized") is True,
                 "Previous-source restore requires the current source's authorized fence.")
            held = self.seed_journal().get("heldFence", {}).get("operationId")
            pending = self.seed_journal().get("pendingUpgrade", {})
            need(authority.get("holderOperationId") in (held, pending.get("operationId"))
                 and authority.get("holderOperationId") is not None,
                 "Restore fence belongs to an unknown operation.")
            stop = []
            for container in self.seed_participants(current):
                service = container["Config"]["Labels"]["com.docker.compose.service"]
                if service not in ("postgres", "openbao", "openbao-agent", "caddy") and container["State"].get("Running"):
                    stop.append(container["Id"])
            if stop:
                run(["docker", "stop", *stop])
        result = json_run(self.seed_command("restore", previous=True)
                          + ["--archive", str(protected(Path(archive), True)),
                             "--confirm-replace-live", previous["installationId"]], allowed=(0, 2))
        need(result.get("state") == "restored_fenced", "Restore did not verify; keep the installation fenced.")
        current = read(protected(INSTALLATION, False))
        need(current.get("sourceRevision") == previous["sourceRevision"]
             and current.get("sourceArchiveSha256") == self.record["discovery"]["previousSourceSha256"],
             "Restored installation source identity differs.")
        if "registry" not in previous.get("dependencies", {}):
            # The restored release predates the bundled registry. Remove its stopped container (not
            # its data, which stays in the artifacts volume) so a later upgrade sees no foreign participant.
            orphans = [item["Id"] for item in containers()
                       if (item["Config"].get("Labels") or {}).get("com.docker.compose.project") == "selfrun"
                       and item["Config"]["Labels"].get("com.docker.compose.service") == "registry"
                       and not item["State"].get("Running")]
            if orphans:
                run(["docker", "rm", *orphans])
        self.save("restored_fenced", restoredRevision=previous["sourceRevision"], restoreResult=result)
        return self.response()

    def restore_authority_identity(self, authority):
        need(authority.get("installationId") == self.record["discovery"]["installationId"]
             and authority.get("localHostAuthorized") is True
             and type(authority.get("epoch")) is int and authority["epoch"] >= 0,
             "Restore installation authority differs; operator reconciliation is required.")
        identity = {key: authority.get(key) for key in ("installationId", "epoch", "hostId", "localHostId")}
        expected = self.record.get("restoreAuthorityIdentity")
        need(expected is None or expected == identity,
             "Restore authority identity changed; operator reconciliation is required.")
        return identity

    def require_restore_fence(self, authority, operation_id):
        self.restore_authority_identity(authority)
        need(isinstance(self.record.get("restoreAuthorityIdentity"), dict)
             and authority.get("state") == "fenced" and authority.get("holderOperationId") == operation_id,
             "Expected restore fence is not held; operator reconciliation is required.")

    def acquire_restore_fence(self):
        model = self.runtime_model()
        authority = self.authority("status", model).get("authority", {})
        identity = self.restore_authority_identity(authority)
        original = self.request["operationId"]
        # A released upgrade UUID is terminal. Pin a separate candidate fence
        # before acquisition; restoring the database reinstates the original UUID.
        derived = str(uuid.uuid5(uuid.UUID(original), "selfrun:compose-v1:restore-fence:v1"))
        operation = self.record.get("restoreFenceOperationId")
        need((operation is None) == (self.record.get("restoreAuthorityIdentity") is None),
             "Incomplete durable restore fence identity; operator reconciliation is required.")
        if operation is None:
            need(authority.get("holderOperationId") == original
                 and authority.get("state") in ("open", "fenced"),
                 "Another operation holds installation authority; nothing was stopped.")
            operation = original if authority["state"] == "fenced" else derived
        need(operation in (original, derived), "Invalid durable restore fence identity.")
        need((authority.get("state") == "fenced" and authority.get("holderOperationId") == operation)
             or (operation == derived and authority.get("state") == "open"
                 and authority.get("holderOperationId") == original),
             "Durable restore fence no longer matches authority; operator reconciliation is required.")
        self.save(self.record["phase"], restoreFenceOperationId=operation, restoreAuthorityIdentity=identity)
        fenced = self.authority("fence", model, operation)
        self.require_restore_fence(fenced.get("authority", {}), operation)
        self.drain(model, operation)

    def restore(self, confirm=False):
        need(self.record is not None, "Unknown operation.")
        need(self.record["creatorRunnerSha256"] == sha(Path(__file__)), "Restore requires the retained backup-creator runner.")
        if self.record["discovery"]["layout"] == "seeded-v1":
            return self.seed_restore(confirm)
        d = self.record["discovery"]
        if confirm:
            need(self.record["phase"] == "restored_fenced", "No restore awaits confirmation.")
            self.verify_restore_scope()
            self.verify_live(self.request["expectedRevision"], "previous.json")
            self.require_restore_fence(self.authority("status").get("authority", {}), self.request["operationId"])
            released = self.authority("release").get("authority", {})
            self.restore_authority_identity(released)
            need(released.get("state") == "open" and released.get("holderOperationId") == self.request["operationId"],
                 "Restored snapshot authority release did not verify.")
            self.save("restored")
            return self.response()
        if self.record["phase"] in ("restored_fenced", "restored"):
            return self.response()
        need(self.record["phase"] in ("failed", "migrating", "migrated", "starting", "verified", "upgraded",
                                     "backed_up", "restoring"), "No complete activation backup is available.")
        policy = d["externalOwnership"]
        recheck_ownership(d)
        destination = backup_directory(Path(self.record["backup"]), policy)
        manifest = read(backup_file(destination / "complete.json", policy))
        need(manifest.get("schemaVersion") == 1 and manifest.get("operationId") == self.request["operationId"]
             and manifest.get("creatorRunnerSha256") == self.record["creatorRunnerSha256"]
             and manifest.get("sourceRevision") == self.request["expectedRevision"]
             and manifest.get("previousModelSha256") == sha(self.directory / "previous.json"),
             "Backup creator, source identity or previous model mismatch.")
        archive = backup_file(destination / "snapshot.tar.age", policy)
        need(sha(archive) == manifest["sha256"], "Backup checksum mismatch; nothing was stopped.")
        expected_paths = self.snapshot_paths()
        need(manifest["paths"] == expected_paths and manifest.get("exclusions") == self.record["backupExclusions"],
             "Backup storage inventory differs.")
        for path in d["dataPaths"]:
            mount_path(path, policy, pin=False)
        self.verify_restore_scope()
        self.authenticated_snapshot(archive, expected_paths)
        stage = destination / "restore-stage"
        need(not stage.exists(), "Interrupted restore staging requires operator reconciliation.")
        backup_directory(stage, policy, create=True)
        self.authenticated_snapshot(archive, expected_paths, stage)
        try:
            self.acquire_restore_fence()
            self.save("restoring")
            running = [name for name, value in d["containers"].items() if value["running"]]
            self.compose(self.runtime_model(), "stop", *running)
            for index, path in enumerate(expected_paths):
                target, staged = Path(path), stage / str(index)
                need(not target.is_symlink(), "Restore root changed to a symbolic link; keep services stopped.")
                if target.is_dir():
                    for child in target.iterdir():
                        if any(child == Path(exclusion) for exclusion in self.record["backupExclusions"]):
                            continue
                        shutil.rmtree(child) if child.is_dir() and not child.is_symlink() else child.unlink()
                restore_copy(staged, target)
            self.restart_previous(running)
            self.verify_live(self.request["expectedRevision"], "previous.json")
            self.require_restore_fence(self.authority("status").get("authority", {}), self.request["operationId"])
            self.save("restored_fenced", restoredRevision=self.request["expectedRevision"])
        except BaseException:
            self.save("failed", recoveryRequired=True)
            raise
        finally:
            shutil.rmtree(stage)
        return self.response()

    def verify_restore_scope(self):
        d = self.record["discovery"]
        recheck_ownership(d)
        inventory = containers()
        selected = recheck_compose_orphans(d, inventory)
        services = [item["Config"]["Labels"]["com.docker.compose.service"] for item in selected]
        need(len(services) == len(set(services)) and set(services) == set(d["containers"]),
             "Compose participants changed; restore requires operator reconciliation before stopping.")
        need(persistent_paths(selected, inventory, d["externalOwnership"], pin=False) == d["dataPaths"],
             "Persistent bindings or foreign writers changed; nothing was stopped.")

    def restart_previous(self, running):
        recovery = self.record["discovery"]["openbaoRecovery"]
        service = recovery["service"]
        others = [name for name in running if name != service]
        self.compose("previous.json", "up", "-d", "--no-deps", service)
        identity = self.compose("previous.json", "ps", "-q", service).decode().strip()
        need(re.fullmatch(r"[0-9a-f]{12,64}", identity), "Restored OpenBao container identity is missing.")
        deadline = time.monotonic() + 180
        while True:
            try:
                status = json_run(["docker", "exec", identity, "bao", "status", *recovery["flags"]], allowed=(0, 2))
                need(status.get("initialized") is True, "Restored OpenBao must never be reinitialized.")
                if status.get("sealed") and not recovery["autoUnseal"]:
                    path = compose_input(Path(recovery["recoveryFile"]), self.record["discovery"]["externalOwnership"],
                                         False, pin=False)
                    need(sha(path) == recovery["recoverySha256"], "Restored OpenBao recovery material differs.")
                    shares = read(path)["unseal_keys_b64"]
                    for share in shares[:recovery["threshold"]]:
                        run(["docker", "exec", "-i", identity, "bao", "write", *recovery["flags"], "sys/unseal", "-"],
                            input=json.dumps({"key": share}).encode())
                    status = json_run(["docker", "exec", identity, "bao", "status", *recovery["flags"]], allowed=(0, 2))
                need(status.get("sealed") is False, "Restored OpenBao did not unseal.")
                break
            except (OSError, ValueError):
                if time.monotonic() >= deadline:
                    raise Refused("Restored OpenBao could not be verified; application services remain stopped.") from None
                time.sleep(2)
        if others:
            self.compose("previous.json", "up", "-d", "--no-deps", *others)

    def execute(self, action):
        if action == "status":
            return self.status()
        if action in ("discover", "check"):
            return self.discover()
        if action == "prepare":
            return self.prepare()
        if action == "apply":
            return self.apply()
        return self.restore(action == "restore-confirm")

    def status(self):
        if self.record is None:
            return self.response("idle", maintenance="unknown")
        maintenance = "unknown"
        try:
            if self.record["discovery"]["layout"] == "seeded-v1":
                current = read(protected(INSTALLATION, False))
                previous = current.get("sourceArchiveSha256") == self.record["discovery"]["previousSourceSha256"]
                result = json_run(self.seed_command("status", previous=previous), allowed=(0, 2))
                authority = result.get("authority") or {}
            else:
                model = "previous.json" if self.record["phase"] in ("checked", "prepared", "building", "restored",
                                                                    "restored_fenced") else self.runtime_model()
                authority = self.authority("status", model).get("authority", {})
            maintenance = {"open": "clear", "fenced": "fenced"}.get(authority.get("state"), "unknown")
        except Exception:
            pass
        state = None
        if self.record["phase"] in ("upgraded", "restored") and maintenance != "clear":
            state = "failed"
        return self.response(state, maintenance=maintenance)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=ACTIONS)
    parser.add_argument("--request", required=True)
    args = parser.parse_args(argv)
    request = None
    try:
        need(os.geteuid() == 0, "Host upgrades require root.")
        os.umask(0o077)
        request = request_value(args.request)
        mkdir(ROOT)
        mkdir(ROOT / "operations")
        source, metadata, contract, local = selected_source(request)
        if args.action == "status":
            result = Engine(request, source, metadata, contract, local).execute(args.action)
        else:
            with locked(ROOT / "host.lock"):
                engine = Engine(request, source, metadata, contract, local)
                result = engine.execute(args.action)
                expected = {"upgraded": "clear", "restored_fenced": "fenced", "restored": "clear"}
                if result["state"] in expected:
                    verified = engine.status()
                    need(verified["state"] == result["state"]
                         and verified["maintenance"] == expected[result["state"]],
                         "Final maintenance authority did not verify; preserve the operation for recovery.")
                    result = verified
        print(json.dumps(result, sort_keys=True))
        return 2 if result["state"] in ("failed", "running") else 0
    except Exception as error:
        result = {"protocolVersion": 1, "state": "failed", "sourceRevision": request["expectedRevision"] if request else None,
                  "operationId": request["operationId"] if request else None, "maintenance": "unknown",
                  "error": str(error) if isinstance(error, Refused) else
                           "Host upgrade failed; protected inputs and operation state were retained."}
        print(json.dumps(result, sort_keys=True))
        return 1


if __name__ == "__main__":
    sys.exit(main())
