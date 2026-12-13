#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Explicit operator-pinned source seeding; never a fallback for signed releases."""

import argparse
import gzip
import hashlib
import importlib.util
import io
import ipaddress
import json
import os
from pathlib import Path
import platform
import re
import ssl
import subprocess
import sys
import tarfile


TRUST = "operator-pinned-local-source"
MAX_ARCHIVE = 256 * 1024**2
MAX_EXPANDED = 512 * 1024**2
CADDY_MOUNT = "      - ./Caddyfile:/etc/caddy/Caddyfile:ro\n"
WORKER_ENVIRONMENT = "      Worker__Pipeline__SshPublicKeyFile: /run/secrets/deploy-ssh-public-key\n"
WORKER_MOUNT = "      - artifacts:/var/lib/selfrun/artifacts\n      - type: bind\n        source: ${SELFRUN_SECRETS_DIR:?set SELFRUN_SECRETS_DIR}/ssh\n"
WORKER_TEST_ACME = "/run/selfrun-test-acme/directory-ca.pem"
TEST_ACME_DIRECTORY = re.compile(
    r"https://[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+(:[1-9][0-9]{0,4})?(/[A-Za-z0-9._~-]+)+")
SHARED_ENVIRONMENT = "x-shared-environment: &shared-environment\n"
TEST_HETZNER_API = re.compile(r"http://(?P<host>[0-9.]+):(?P<port>[1-9][0-9]{0,4})/v1/")
# Private bridge/guest addresses only; loopback is the container itself and link-local includes metadata services.
TEST_HETZNER_NETWORKS = tuple(ipaddress.ip_network(n) for n in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))


class LocalSourceError(ValueError):
    pass


def require(value, message):
    if not value:
        raise LocalSourceError(message)


def digest(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def read_json(path):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate JSON property.")
            result[key] = value
        return result
    return json.loads(path.read_text(), object_pairs_hook=unique)


def encoded(value):
    return (json.dumps(value, sort_keys=True, indent=2) + "\n").encode()


def source_members(archive):
    seen, expanded = set(), 0
    for member in archive:
        name = member.name.rstrip("/")
        parts = name.split("/")
        require(re.fullmatch(r"[A-Za-z0-9._/-]+", name)
                and all(part not in ("", ".", "..", ".git", ".local") for part in parts)
                and not name.startswith("/") and name not in seen
                and (member.isfile() or member.isdir()), "Unsafe/duplicate source archive member.")
        expanded += member.size
        seen.add(name)
        require(len(seen) <= 20000 and 0 <= member.size <= 64 * 1024**2
                and expanded <= MAX_EXPANDED, "Source archive exceeds safety bounds.")
        yield member


def package_source(root, output, version):
    require(re.fullmatch(r"\d+\.\d+\.\d+-local\.[A-Za-z0-9.-]+", version),
            "Use a distinct prerelease version such as 0.0.1-local.1.")
    require(output.is_relative_to(root / ".local/artifacts") and not output.exists(),
            "Choose a new output under the repository's ignored .local/artifacts/.")
    subprocess.run(["git", "check-ignore", str(output)], cwd=root, check=True, stdout=subprocess.DEVNULL)
    require(not subprocess.check_output(["git", "status", "--porcelain"], cwd=root).strip(),
            "Commit the reviewed implementation locally before packaging a fixed source revision.")
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    descriptor = {
        "schemaVersion": 1, "kind": TRUST, "sourceRevision": revision, "serverVersion": version,
        "cliCompatibility": {"protocolVersion": 1, "minimumVersion": None,
                             "maximumExclusiveVersion": None, "sourceRevisions": [revision]},
    }
    original = subprocess.check_output(["git", "archive", "--format=tar", revision], cwd=root)
    output.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    with output.open("xb") as target, gzip.GzipFile(fileobj=target, mode="wb", mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode="w") as archive:
            with tarfile.open(fileobj=io.BytesIO(original)) as source:
                for member in source_members(source):
                    archive.addfile(member, source.extractfile(member) if member.isfile() else None)
            data = encoded(descriptor)
            member = tarfile.TarInfo("selfrun-local-source.json")
            member.size, member.mode = len(data), 0o600
            archive.addfile(member, io.BytesIO(data))
        target.flush()
    require(output.stat().st_size <= MAX_ARCHIVE, "Source archive exceeds safety bounds.")
    print(json.dumps({"archive": str(output), "sha256": digest(output), **descriptor}, sort_keys=True))


def module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    value = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(value)
    return value


def extract_source(archive, expected, destination):
    require(re.fullmatch(r"[0-9a-f]{64}", expected)
            and 0 < archive.stat().st_size <= MAX_ARCHIVE
            and digest(archive) == expected, "Source archive differs from the explicit SHA256.")
    destination.mkdir(mode=0o700, exist_ok=True)
    require(not destination.is_symlink(), "Source destination cannot be a symlink.")
    expected_paths = set()
    with tarfile.open(archive, "r:gz") as source:
        for member in source_members(source):
            path = destination / member.name
            expected_paths.add(path)
            for parent in path.parents:
                if parent == destination:
                    break
                expected_paths.add(parent)
            if member.isdir():
                path.mkdir(mode=0o700, parents=True, exist_ok=True)
                require(path.is_dir() and not path.is_symlink(), "Source directory conflict.")
                continue
            path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
            data = source.extractfile(member).read()
            require(not path.is_symlink(), "Source file cannot be a symlink.")
            if path.exists():
                require(path.is_file() and path.read_bytes() == data,
                        "Existing source differs; never overwrite an interrupted build.")
            else:
                with path.open("xb") as target:
                    target.write(data)
                path.chmod(0o700 if member.mode & 0o111 else 0o600)
    for path in destination.rglob("*"):
        if not path.is_relative_to(destination / ".local"):
            require(path in expected_paths and not path.is_symlink(), "Unlisted source file.")
    metadata = read_json(destination / "selfrun-local-source.json")
    require(set(metadata) == {"schemaVersion", "kind", "sourceRevision", "serverVersion", "cliCompatibility"}
            and metadata["schemaVersion"] == 1 and metadata["kind"] == TRUST
            and re.fullmatch(r"[0-9a-f]{40}", metadata["sourceRevision"]),
            "Invalid local source descriptor.")
    return metadata


def verify_images(images, native, revision, *, complete=True):
    require(set(images) == {"api", "dashboard", "worker"} if complete else len(images) == 1,
            "Incomplete native image inventory.")
    for reference in images.values():
        require(re.fullmatch(r"sha256:[0-9a-f]{64}", reference), "Pin native image content IDs.")
        value = json.loads(subprocess.check_output(["docker", "image", "inspect", reference]))[0]
        require(value["Id"] == reference and value["Os"] + "/" + value["Architecture"] == native
                and value["Config"]["Labels"]["org.opencontainers.image.revision"] == revision,
                "Local image content/platform/source differs; do not rebuild or adopt silently.")


def build_swap(operation_root, shared):
    memory = int(re.search(r"MemTotal:\s+(\d+)", Path("/proc/meminfo").read_text())[1]) * 1024
    if memory >= 4 * 1024**3:
        return
    path = operation_root / "build.swap"
    if not path.exists():
        require(not path.is_symlink(), "Swap file cannot be a symlink.")
        shared.exclusive(path, b"")
        shared.run(["fallocate", "-l", str(4 * 1024**3), str(path)])
        shared.run(["mkswap", str(path)])
    shared.protected(path)
    require(path.stat().st_size == 4 * 1024**3, "Partial build swap requires reconciliation.")
    name = shared.run(["systemd-escape", "--path", "--suffix=swap", str(path)]).decode().strip()
    require(re.fullmatch(r"[A-Za-z0-9._\\-]+\.swap", name), "Invalid swap unit name.")
    unit = Path("/etc/systemd/system") / name
    data = ("[Unit]\nDescription=Selfrun local-source build swap\n[Swap]\nWhat=" + str(path)
            + "\n[Install]\nWantedBy=swap.target\n").encode()
    if unit.exists():
        require(not unit.is_symlink() and unit.read_bytes() == data, "Conflicting swap unit.")
    else:
        shared.exclusive(unit, data)
        shared.run(["systemctl", "daemon-reload"])
    shared.run(["systemctl", "enable", "--now", name])


def build_images(root, output, metadata, native, release):
    checkpoint = output / "images.json"
    revision = metadata["sourceRevision"]
    if checkpoint.exists():
        images = read_json(checkpoint)
        verify_images(images, native, revision)
        return images
    images = {}
    with (output / "build.log").open("ab") as log:
        for component in ("api", "dashboard", "worker"):
            iid = output / (component + ".iid")
            # An interrupted build can be retried on this same target and source, never a new VPS.
            if iid.exists():
                reference = iid.read_text().strip()
                verify_images({component: reference}, native, revision, complete=False)
            else:
                subprocess.run([
                    "docker", "build", "--platform", native, "--file", str(root / f"modules/{component}/Dockerfile"),
                    "--label", f"org.opencontainers.image.revision={revision}",
                    "--label", f"com.selfrun.artifact-trust={TRUST}",
                    "--iidfile", str(iid), str(root),
                ], check=True, stdout=log, stderr=subprocess.STDOUT, timeout=3600)
                reference = iid.read_text().strip()
            images[component] = reference
            if component == "worker":
                release.verify_agent(reference, native.split("/")[1], output / "agent")
    verify_images(images, native, revision)
    checkpoint.write_bytes(encoded(images))
    return images


def protected_input(path, message):
    for item in (path, *path.parents):
        info = item.lstat()
        require(not item.is_symlink() and info.st_uid == 0 and not info.st_mode & 0o022, message)


def test_acme_input(args):
    """Explicit simulator-only ACME directory; absent options keep Caddy's default public issuers."""
    values = (args.test_acme_directory, args.test_acme_directory_ca, args.test_acme_directory_ca_sha256)
    if all(value is None for value in values):
        return None
    require(None not in values, "Supply the test ACME directory, its directory CA file and that file's SHA256 together.")
    directory, path, expected = values
    require(TEST_ACME_DIRECTORY.fullmatch(directory), "Use a canonical HTTPS test ACME directory URL.")
    require(re.fullmatch(r"[0-9a-f]{64}", expected), "Pin the test ACME directory CA with a SHA256.")
    require(path.is_absolute() and path == path.resolve() and path.is_file()
            and 0 < path.stat().st_size <= 64 * 1024, "Use a canonical test ACME directory CA file.")
    data = path.read_bytes()
    require(hashlib.sha256(data).hexdigest() == expected, "Test ACME directory CA differs from the explicit SHA256.")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    try:
        context.load_verify_locations(cadata=data.decode("ascii"))
    except (ssl.SSLError, UnicodeDecodeError, ValueError) as error:
        raise ValueError("Test ACME directory CA must be one PEM CA certificate.") from error
    require(data.count(b"-----BEGIN ") == 1 and data.count(b"-----BEGIN CERTIFICATE-----") == 1
            and len(context.get_ca_certs()) == 1, "Test ACME directory CA must be one PEM CA certificate.")
    return {"directory": directory, "directoryCaSha256": expected}, data


def apply_test_acme(files, value, test_acme, release):
    # Added before the inventory is hashed, so the installer verifies these exact bytes.
    identity, data = test_acme
    name = release.TEST_ACME_FILE
    compose = files["compose.yml"].decode()
    require(name not in files and compose.count(CADDY_MOUNT) == 1
            and compose.count(WORKER_ENVIRONMENT) == 1 and compose.count(WORKER_MOUNT) == 1 and "TestAcme" not in compose
            and not re.match(rb"\s*\{\s*\n", files["Caddyfile"]),
            "Packaged Caddy configuration changed; review the test ACME overlay.")
    # The worker hands the same pinned issuer to app proxies on the servers it provisions.
    compose = compose.replace(WORKER_ENVIRONMENT, WORKER_ENVIRONMENT
                              + f"      Worker__Pipeline__TestAcmeDirectory: {identity['directory']}\n"
                              + f"      Worker__Pipeline__TestAcmeDirectoryCaFile: {WORKER_TEST_ACME}\n"
                              + f"      Worker__Pipeline__TestAcmeDirectoryCaSha256: {identity['directoryCaSha256']}\n")
    compose = compose.replace(WORKER_MOUNT, f"      - ./{name}:{WORKER_TEST_ACME}:ro\n" + WORKER_MOUNT)
    files["compose.yml"] = compose.replace(
        CADDY_MOUNT, CADDY_MOUNT + f"      - ./{name}:/etc/caddy/{name}:ro\n").encode()
    files["Caddyfile"] = (f"{{\n\tacme_ca {identity['directory']}\n\tacme_ca_root /etc/caddy/{name}\n}}\n\n"
                          .encode() + files["Caddyfile"])
    files[name] = data
    value["testAcme"] = identity


def test_hetzner_input(args):
    """Explicit simulator-only Hetzner emulator endpoint; absent keeps the public Hetzner API."""
    endpoint = args.test_hetzner_api
    if endpoint is None:
        return None
    match = TEST_HETZNER_API.fullmatch(endpoint)
    require(match, "Use http://PRIVATE-IPV4:PORT/v1/ for the test Hetzner emulator.")
    try:
        address = ipaddress.IPv4Address(match["host"])
    except ValueError as error:
        raise ValueError("Use http://PRIVATE-IPV4:PORT/v1/ for the test Hetzner emulator.") from error
    require(str(address) == match["host"] and any(address in network for network in TEST_HETZNER_NETWORKS)
            and int(match["port"]) <= 65535,
            "The test Hetzner emulator must be on a canonical RFC 1918 address with an explicit port.")
    return {"baseUrl": endpoint}


def _test_overlays(args):
    test_acme = test_acme_input(args)
    test_hetzner = test_hetzner_input(args)
    if test_acme is not None:
        require(test_hetzner is not None, "Test ACME requires --test-hetzner-api for the VPS simulator.")
        protected_input(args.test_acme_directory_ca, "Test ACME inputs must have protected root-owned ancestors.")
    return test_acme, test_hetzner


def apply_test_hetzner(files, value, identity):
    # Added before the inventory is hashed; the API and worker share this environment anchor.
    compose = files["compose.yml"].decode()
    require(compose.count(SHARED_ENVIRONMENT) == 1 and "Hetzner__" not in compose,
            "Packaged service environment changed; review the test Hetzner overlay.")
    files["compose.yml"] = compose.replace(SHARED_ENVIRONMENT, SHARED_ENVIRONMENT
                                           + f"  Hetzner__BaseUrl: {identity['baseUrl']}\n"
                                           + '  Hetzner__SimulatorOnly: "true"\n').encode()
    value["testHetzner"] = identity


def package_native(root, output, metadata, images, archive_digest, native, release, test_acme=None,
                   test_hetzner=None):
    value = read_json(root / "packaging/server/release.json")
    value.update(serverVersion=metadata["serverVersion"], releaseTag="server-v" + metadata["serverVersion"],
                 sourceRevision=metadata["sourceRevision"], cliCompatibility=metadata["cliCompatibility"],
                 architectures=[native], images=images, artifactTrust=TRUST, sourceArchiveSha256=archive_digest)
    release.validate_compatibility(value["cliCompatibility"])
    require(all(re.fullmatch(release.IMAGE, ref) for ref in value["dependencies"].values()),
            "Dependencies must retain immutable registry digests.")
    files = release.payload_files(root / "packaging/server/bundle")
    compose = files["compose.yml"].decode()
    for key, reference in release.image_environment(value).items():
        compose = re.sub(r"\$\{" + key + r"(?::\?[^}]*)?\}", lambda _: reference, compose)
    files["compose.yml"] = compose.encode()
    if test_acme is not None:
        apply_test_acme(files, value, test_acme, release)
    if test_hetzner is not None:
        apply_test_hetzner(files, value, test_hetzner)
    files["images.env"] = release.environment_bytes(value)
    files["server-release.json"] = encoded(value)
    name = f"selfrun-server-{value['serverVersion']}.tar.gz"
    memory = io.BytesIO()
    with gzip.GzipFile(fileobj=memory, mode="wb", mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode="w") as archive:
            for filename, data in sorted(files.items()):
                member = tarfile.TarInfo(filename)
                member.size, member.mode = len(data), 0o600
                archive.addfile(member, io.BytesIO(data))
    bundle = memory.getvalue()
    value["bundle"] = {"name": name, "sha256": hashlib.sha256(bundle).hexdigest()}
    value["files"] = {name: hashlib.sha256(data).hexdigest() for name, data in files.items()}
    output.mkdir(mode=0o700, exist_ok=True)
    for name, data in {name: bundle, "server-manifest.json": encoded(value)}.items():
        path = output / name
        if path.exists():
            require(not path.is_symlink() and path.read_bytes() == data,
                    "Existing local assets differ; preserve the original installation.")
        else:
            with path.open("xb") as target:
                target.write(data)
    return value


def refresh_partial(installer, manifest, expected_previous, shared):
    state = installer.state
    require(state is not None and state["phase"] == "prepared"
            and state["artifactTrust"] == TRUST and state["sourceArchiveSha256"] == expected_previous
            and not state["baoInitStarted"] and not state["baoConfigureStarted"] and not state["baoConfigured"],
            "Source refresh is limited to the original prepared local installation before OpenBao initialization.")
    for field in ("releaseTag", "serverVersion", "dependencies", "applicationMigration",
                  "configurationSchemaVersion", "identitySchemaVersion"):
        require(state[field] == manifest[field], "Partial refresh cannot change release/dependencies/schema contracts.")
    require(state["sourceRevision"] != manifest["sourceRevision"], "Source refresh requires a new reviewed source.")
    require(state.get("testAcme") == manifest.get("testAcme"), "Partial refresh cannot change the test ACME authority.")
    require(state.get("testHetzner") == manifest.get("testHetzner"),
            "Partial refresh cannot change the test Hetzner emulator.")
    for name in ("maintenance.json", "maintenance.json.pending", "local-source-refresh.pending"):
        require(not (installer.root / name).exists() and not (installer.root / name).is_symlink(),
                "Maintenance/interrupted refresh requires reconciliation.")
    previous = installer.root / ("bundle.previous-" + expected_previous)
    require(not previous.exists() and not previous.is_symlink(), "Previous bundle checkpoint already exists.")
    pending = installer.root / "local-source-refresh.pending"
    audit = {"previousSource": state["sourceRevision"], "previousSourceSha256": expected_previous,
             "sourceRevision": manifest["sourceRevision"], "sourceSha256": manifest["sourceArchiveSha256"],
             "installationId": state["installationId"], "operationId": state["operationId"]}
    shared.exclusive(pending, encoded(audit))
    (installer.root / "bundle").rename(previous)
    shared.sync_directory(installer.root)
    state.update(sourceRevision=manifest["sourceRevision"], images=manifest["images"],
                 sourceArchiveSha256=manifest["sourceArchiveSha256"], bundleSha256=manifest["bundle"]["sha256"])
    shared.atomic_json(installer.state_path, state)
    installer.installed = manifest
    installer.manifest = manifest
    installer.extract()
    pending.rename(installer.root / ("local-source-refresh-" + manifest["sourceArchiveSha256"] + ".json"))
    shared.sync_directory(installer.root)


def _local_host(shared, *, simulator_ipv4=None):
    # Only `install --vps-simulator-ipv4` reaches this policy; the simulator-only CLI binds
    # the provider-reported address, source, approval and resume identity before passing it.
    # Maintenance may restate it only for an installed simulator target (`testHetzner`).
    pinned = None
    if simulator_ipv4 is not None:
        try:
            pinned = shared.ipaddress.IPv4Address(simulator_ipv4)
        except (ValueError, TypeError) as error:
            raise shared.InstallError("Pin a canonical RFC 1918 simulator IPv4 address.") from error
        shared.require(str(pinned) == simulator_ipv4 and any(
            pinned in shared.ipaddress.IPv4Network(network)
            for network in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")),
            "Pin a canonical RFC 1918 simulator IPv4 address.")

    class LocalHost(shared.Host):
        def tools(self):
            return super().tools(require_cosign=False)

        def resources(self, root, docker_root, manifest):
            # Nominal 2-GiB VPSes reserve some RAM for the kernel/hypervisor.
            return super().resources(root, docker_root, manifest, reserved_memory_bytes=256 * 1024**2)

        def dns(self, config, addresses):
            if pinned is None:
                return super().dns(config, addresses)
            shared.require(addresses == [str(pinned)], "Simulator target differs from the pinned IPv4.")
            ready = True
            for hostname in (config["apiHostname"], config["consoleHostname"]):
                try:
                    records = shared.socket.getaddrinfo(hostname, 443, type=shared.socket.SOCK_STREAM)
                except shared.socket.gaierror:
                    ready = False
                    continue
                try:
                    resolved = {shared.ipaddress.ip_address(record[4][0]) for record in records}
                except (ValueError, IndexError, TypeError) as error:
                    raise shared.InstallError("Invalid simulator DNS answer.") from error
                shared.require(not resolved or resolved == {pinned},
                               "Simulator DNS contains an address other than the pinned IPv4.")
                ready = ready and bool(resolved)
            return ready

    return LocalHost()


def _local_installer(shared, args, host, native, metadata, output):
    class LocalInstaller(shared.Installer):
        def load_state(self, manifest=None):
            super().load_state(manifest)
            if self.state:
                require(self.state.get("artifactTrust") == TRUST
                        and self.state.get("sourceArchiveSha256") == args.sha256,
                        "Installed artifact authority differs from this approved local source.")

        def pull_verified_images(self):
            verify_images(self.manifest["images"], native, metadata["sourceRevision"])
            for reference in self.manifest["dependencies"].values():
                # No operator registry credentials or floating product images.
                shared.run(["docker", "--config", str(output / "anonymous"), "pull", "--platform", native, reference])

    return LocalInstaller(args, host)


def install(args):
    require(os.geteuid() == 0, "Dedicated-host installation requires root.")
    require(args.archive.is_absolute() and args.archive == args.archive.resolve(), "Use a canonical source archive.")
    protected_input(args.archive, "Source inputs must have protected root-owned ancestors.")
    test_acme, test_hetzner = _test_overlays(args)
    source = args.archive.parent / "source"
    metadata = extract_source(args.archive, args.sha256, source)
    require(args.tag == "server-v" + metadata["serverVersion"], "Selected version differs from local source.")
    shared = module("local_server_install", source / "packaging/server/bundle/server_install.py")
    release = module("local_release", source / "scripts/server-release/release.py")
    native = {"x86_64": "linux/amd64", "aarch64": "linux/arm64"}.get(platform.machine())
    require(native is not None, "Unsupported build host.")
    output = source / ".local/artifacts/local-seed"
    output.mkdir(mode=0o700, parents=True, exist_ok=True)
    operation_root = args.config.parent
    local_assets = args.archive.parent / "local-assets"

    args.root = Path("/opt/selfrun")
    args.assets_dir = local_assets
    args.command, args.defer_dns = "install", True
    args.token_output_name = None
    host = _local_host(shared, simulator_ipv4=args.vps_simulator_ipv4)
    with shared.installation_lock(args.root):
        info = host.tools()
        host.resources(args.root, info["DockerRootDir"], {"bundleBytes": args.archive.stat().st_size})
        previous_installer = None
        if not args.root.exists():
            require(args.previous_source_sha256 is None, "A fresh host cannot refresh source.")
            host.conflicts(None)
        else:
            require(not (args.root / "local-source-refresh.pending").exists(), "Interrupted source refresh requires reconciliation.")
            stored = read_json(args.root / "installation.json")
            stored_digest = stored.get("sourceArchiveSha256", "")
            require(stored.get("artifactTrust") == TRUST and re.fullmatch(r"[0-9a-f]{64}", stored_digest),
                    "Only an established local-source installation can continue.")
            previous_assets = operation_root / "assets" / stored_digest / "local-assets"
            if not previous_assets.exists():
                previous_assets = operation_root / "local-assets"
            require((previous_assets / "server-manifest.json").exists(), "Original local assets are missing.")
            previous_args = argparse.Namespace(**vars(args))
            previous_args.assets_dir = previous_assets
            previous_installer = shared.Installer(previous_args, host)
            previous_installer.load_state()
            host.conflicts(previous_installer.state)
            if stored_digest != args.sha256:
                require(args.previous_source_sha256 == stored_digest, "Review an explicit previous source hash before refreshing.")
            else:
                require(args.previous_source_sha256 is None, "Source refresh is already applied; replan without the refresh flag.")
        anonymous = output / "anonymous"
        anonymous.mkdir(mode=0o700, exist_ok=True)
        require(not any(anonymous.iterdir()), "Anonymous Docker configuration must remain empty.")
        build_swap(operation_root, shared)
        images = build_images(source, output, metadata, native, release)
        manifest = package_native(source, local_assets, metadata, images, args.sha256, native, release, test_acme,
                                  test_hetzner)
        if args.previous_source_sha256 is not None:
            previous_installer.args.assets_dir = local_assets
            refresh_partial(previous_installer, manifest, args.previous_source_sha256, shared)
        installer = _local_installer(shared, args, host, native, metadata, output)
        result = installer.execute()
    print(json.dumps({**result, "artifactTrust": TRUST, "sourceArchiveSha256": args.sha256}, sort_keys=True))
    return 0 if result["state"] in shared.SUCCESS_STATES else 2


# ------------------------------------------------------------------ local-source maintenance
# Runs the reviewed source's own server_install/server_maintenance logic under the
# operator-pinned local-source authority. It never reads or emits signed-release assets.

LOCAL_MAINTENANCE = (
    "status", "backup", "verify-backup", "remove-backup", "upgrade", "restore", "restore-confirm",
    "transfer", "release", "backup-recovery", "verify-recovery", "rehearse-recovery",
    "retention-plan", "remove-recovery")
LOCAL_VERSION = r"\d+\.\d+\.\d+-local\.(?:\d+|[0-9a-f]{40})"


def _maintenance_source(archive, expected, operation_root):
    require(re.fullmatch(r"[0-9a-f]{64}", expected or ""), "Review an explicit source SHA256.")
    require(archive.is_absolute() and archive == archive.resolve()
            and archive.parent == operation_root / "assets" / expected,
            "Use the canonical content-addressed <operation>/assets/<sha256>/ reviewed source archive.")
    for path in (archive, *archive.parents):
        info = path.lstat()
        require(not path.is_symlink() and info.st_uid == 0 and not info.st_mode & 0o022,
                "Source inputs must have protected root-owned ancestors.")
    metadata = extract_source(archive, expected, archive.parent / "source")
    require(re.fullmatch(LOCAL_VERSION, metadata["serverVersion"]),
            "Local-source maintenance requires an X.Y.Z-local.N or guided X.Y.Z-local.<commit> source version.")
    suffix = metadata["serverVersion"].split("-local.", 1)[1]
    require(len(suffix) != 40 or suffix == metadata["sourceRevision"],
            "Guided local-source version must match its source revision.")
    return metadata


def _maintenance_previous(operation, installed, selected, previous, operation_root, *, target_tag=None, pending=None):
    """Bind the installed and selected reviewed hashes; return upgrade's previous local assets."""
    require(installed is None or installed.get("artifactTrust") == TRUST,
            "Only a local-source installation uses this path.")
    if operation != "upgrade":
        require(previous is None, "--previous-source-sha256 is only for upgrade.")
        require(operation == "restore" or installed is None or installed.get("sourceArchiveSha256") == selected,
                "Run maintenance with the installed reviewed source; change it only through upgrade or restore.")
        return None
    reviewed_previous = installed.get("sourceArchiveSha256") if installed is not None else None
    previous_error = "Upgrade requires --previous-source-sha256 equal to the installed reviewed source."
    if reviewed_previous == selected and isinstance(pending, dict):
        previous_release = pending.get("previousRelease")
        from_tag = pending.get("fromTag")
        # The installer has already switched to the selected source. Only its protected
        # maintenance journal can identify the previous release for this exact transition.
        require(pending.get("phase") in ("switched", "dependencies", "migrating", "migrated", "started_services",
                                         "verified")
                and target_tag is not None and pending.get("toTag") == installed.get("releaseTag") == target_tag
                and isinstance(from_tag, str) and from_tag != target_tag
                and isinstance(previous_release, dict) and previous_release.get("releaseTag") == from_tag
                and previous_release.get("artifactTrust") == TRUST,
                "Resume requires a matching local-source upgrade record after the release switch.")
        reviewed_previous = previous_release.get("sourceArchiveSha256")
        previous_error = "Resume requires --previous-source-sha256 equal to the recorded previous reviewed source."
    # The operator restates the previous reviewed hash, before or after the switch.
    require(installed is not None and previous is not None
            and re.fullmatch(r"[0-9a-f]{64}", previous)
            and previous == reviewed_previous and previous != selected,
            previous_error)
    return operation_root / "assets" / previous / "local-assets"


def _maintenance_overlays(args, installed):
    test_acme, test_hetzner = _test_overlays(args)
    if installed is not None:
        require(("testAcme" in installed) == (test_acme is not None)
                and installed.get("testAcme") == (test_acme[0] if test_acme else None),
                "Restate the installed test-only ACME identity exactly.")
        require(("testHetzner" in installed) == (test_hetzner is not None)
                and installed.get("testHetzner") == test_hetzner,
                "Restate the installed test-only Hetzner identity exactly.")
    return test_acme, test_hetzner


def _maintenance_simulator(args, installed):
    """Pin the private-address DNS policy only to an installed simulator target's sole address."""
    address = getattr(args, "vps_simulator_ipv4", None)
    if address is None:
        return None
    require(installed is not None and "testHetzner" in installed,
            "--vps-simulator-ipv4 applies only to an installed VPS simulator target.")
    require(args.public_address == [address], "--vps-simulator-ipv4 must equal the sole --public-address.")
    return address


def _local_maintenance_installer(shared, args, host, native, output):
    class LocalMaintenanceInstaller(shared.Installer):
        artifact_trust = TRUST

        def load_state(self, manifest=None):
            selected = self.manifest if manifest is None else manifest
            require(selected.get("artifactTrust") == TRUST
                    and re.fullmatch(r"[0-9a-f]{64}", selected.get("sourceArchiveSha256", "")),
                    "Selected bundle is not an operator-pinned local-source artifact.")
            super().load_state(manifest)
            if self.state is not None:
                require(self.state.get("artifactTrust") == TRUST
                        and self.state.get("sourceArchiveSha256") == selected["sourceArchiveSha256"],
                        "Installed artifact authority differs from the reviewed local source.")
                # Rollback must find the installed source's exact images before anything is fenced.
                verify_images(selected["images"], native, selected["sourceRevision"])

        def pull_verified_images(self):
            verify_images(self.manifest["images"], native, self.manifest["sourceRevision"])
            for reference in self.manifest["dependencies"].values():
                shared.run(["docker", "--config", str(output / "anonymous"), "pull", "--platform", native, reference])

    return LocalMaintenanceInstaller(args, host)


def maintain(args):
    require(os.geteuid() == 0, "Dedicated-host maintenance requires root.")
    require(args.maintenance_operation in LOCAL_MAINTENANCE,
            "Not available for local-source maintenance.")
    require(all(path.is_absolute() and path == path.resolve() for path in (args.config, args.recovery_dir)),
            "Use canonical absolute configuration and recovery paths.")
    operation_root = args.config.parent
    metadata = _maintenance_source(args.source_archive, args.sha256, operation_root)
    require(args.tag == "server-v" + metadata["serverVersion"], "Selected version differs from local source.")
    source = args.source_archive.parent / "source"
    shared = module("local_server_install", source / "packaging/server/bundle/server_install.py")
    release = module("local_release", source / "scripts/server-release/release.py")
    native = {"x86_64": "linux/amd64", "aarch64": "linux/arm64"}.get(platform.machine())
    require(native is not None, "Unsupported build host.")
    output = source / ".local/artifacts/local-seed"
    output.mkdir(mode=0o700, parents=True, exist_ok=True)
    root = Path("/opt/selfrun")
    operation = args.maintenance_operation
    forwarded = {key: getattr(args, key) for key in (
        "config", "recovery_dir", "public_address", "backup_dir", "archive", "recipients_file", "identity_file",
        "output_dir", "keep", "confirm_backup_id", "at", "drain_timeout", "confirm_replace_live",
        "confirm_operation_id", "keep_fenced")}
    shared_args = argparse.Namespace(
        command="maintenance", maintenance_operation=operation, tag=args.tag, root=root,
        assets_dir=args.source_archive.parent / "local-assets", previous_assets_dir=None,
        token_output_name=None, **forwarded)
    with shared.installation_lock(root):
        installed = None
        pending_upgrade = None
        if root.exists():
            shared.protected(root / "installation.json")
            installed = read_json(root / "installation.json")
            if (operation == "upgrade" and installed.get("artifactTrust") == TRUST
                    and installed.get("sourceArchiveSha256") == args.sha256):
                journal = root / "maintenance.json"
                if journal.exists() or journal.is_symlink():
                    shared.protected(journal)
                    record = read_json(journal)
                    require(isinstance(record, dict), "Unknown maintenance status; reconcile without overwriting.")
                    pending_upgrade = record.get("pendingUpgrade")
        shared_args.previous_assets_dir = _maintenance_previous(
            operation, installed, args.sha256, args.previous_source_sha256, operation_root,
            target_tag=args.tag, pending=pending_upgrade)
        test_acme, test_hetzner = _maintenance_overlays(args, installed)
        host = _local_host(shared, simulator_ipv4=_maintenance_simulator(args, installed))
        anonymous = output / "anonymous"
        anonymous.mkdir(mode=0o700, exist_ok=True)
        require(not any(anonymous.iterdir()), "Anonymous Docker configuration must remain empty.")
        if operation in shared.RELEASE_SCOPED_MAINTENANCE:
            build_swap(operation_root, shared)
            images = build_images(source, output, metadata, native, release)
        else:
            require((output / "images.json").exists(), "Installed source images are missing; never rebuild them here.")
            images = read_json(output / "images.json")
            verify_images(images, native, metadata["sourceRevision"])
        # Re-derived from the pinned source and image IDs; existing assets must be byte-identical.
        manifest = package_native(source, shared_args.assets_dir, metadata, images, args.sha256, native, release,
                                  test_acme, test_hetzner)
        installer = _local_maintenance_installer(shared, shared_args, host, native, output)
        require(installer.manifest["bundle"] == manifest["bundle"]
                and installer.manifest["sourceArchiveSha256"] == args.sha256,
                "Local assets differ from the reviewed source.")
        try:
            result = installer.execute()
        except (shared.InstallError, OSError, ValueError, KeyError, TypeError, tarfile.TarError,
                subprocess.TimeoutExpired) as error:
            if installer.state:
                installer.save(lastFailure="Maintenance failed; preserve state and inspect protected diagnostics.")
            detail = str(error) if isinstance(error, (shared.InstallError, ValueError)) else "Invalid protected input."
            raise shared.InstallError(f"Failed: {detail} Original operation, volumes and credentials retained.") from error
    print(json.dumps({**result, "artifactTrust": TRUST, "sourceArchiveSha256": args.sha256}, sort_keys=True))
    return 0 if result["state"] in shared.SUCCESS_STATES else 2


class SingleOccurrence(argparse.Action):
    def __call__(self, parser, namespace, values, option_string=None):
        if getattr(namespace, self.dest) is not None:
            parser.error("{} may only be specified once".format(option_string))
        setattr(namespace, self.dest, values)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    package = commands.add_parser("package")
    package.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[2])
    package.add_argument("--output", type=Path, required=True)
    package.add_argument("--version", required=True)
    deploy = commands.add_parser("install")
    deploy.add_argument("--archive", type=Path, required=True)
    deploy.add_argument("--sha256", required=True)
    deploy.add_argument("--tag", required=True)
    deploy.add_argument("--config", type=Path, required=True)
    deploy.add_argument("--recovery-dir", type=Path, required=True)
    deploy.add_argument("--public-address", action="append", required=True)
    deploy.add_argument("--previous-source-sha256")
    # Test-only: a disposable simulator's private ACME directory, never a signed-release option.
    deploy.add_argument("--test-acme-directory")
    deploy.add_argument("--test-acme-directory-ca", type=Path)
    deploy.add_argument("--test-acme-directory-ca-sha256")
    # Test-only: route the API and worker to a disposable simulator's plain-HTTP Hetzner emulator.
    deploy.add_argument("--test-hetzner-api")
    # Test-only: a disposable simulator target's exact private IPv4, also required as its --public-address.
    deploy.add_argument("--vps-simulator-ipv4")
    maintenance = commands.add_parser("maintenance", description="Coordinated maintenance of a local-source installation.")
    maintenance.add_argument("maintenance_operation", choices=LOCAL_MAINTENANCE)
    maintenance.add_argument("--source-archive", type=Path, required=True)
    maintenance.add_argument("--sha256", required=True)
    maintenance.add_argument("--tag", required=True)
    maintenance.add_argument("--config", type=Path, required=True)
    maintenance.add_argument("--recovery-dir", type=Path, required=True)
    maintenance.add_argument("--public-address", action="append", required=True)
    maintenance.add_argument("--previous-source-sha256")
    maintenance.add_argument("--test-acme-directory", action=SingleOccurrence)
    maintenance.add_argument("--test-acme-directory-ca", type=Path, action=SingleOccurrence)
    maintenance.add_argument("--test-acme-directory-ca-sha256", action=SingleOccurrence)
    maintenance.add_argument("--test-hetzner-api", action=SingleOccurrence)
    for name in ("--backup-dir", "--archive", "--recipients-file", "--identity-file", "--output-dir"):
        maintenance.add_argument(name, type=Path)
    maintenance.add_argument("--keep", type=int)
    maintenance.add_argument("--confirm-backup-id")
    maintenance.add_argument("--at")
    maintenance.add_argument("--drain-timeout", type=int, default=1800)
    maintenance.add_argument("--confirm-replace-live")
    maintenance.add_argument("--confirm-operation-id")
    maintenance.add_argument("--keep-fenced", action="store_true")
    maintenance.add_argument("--vps-simulator-ipv4", action=SingleOccurrence)
    args = parser.parse_args()
    os.umask(0o077)
    if args.command == "package":
        package_source(args.root.resolve(), args.output.absolute(), args.version)
        return 0
    if args.command == "maintenance":
        return maintain(args)
    return install(args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except LocalSourceError as error:
        print(f"Local source deployment refused: {error}", file=sys.stderr)
        sys.exit(1)
    except Exception:
        print("Local source deployment failed; retain target, source hash, protected build logs and recovery material.", file=sys.stderr)
        sys.exit(1)
