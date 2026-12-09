#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Private NoCloud seed preparation for the experimental Lima driver."""

import base64
import hashlib
import hmac
import ipaddress
import json
import os
from pathlib import Path
import platform
import re
import shutil
import ssl
import subprocess
import time
from email.mime.multipart import MIMEMultipart
from email.mime.text import MIMEText


PROTOCOL = "selfrun-lima-enroll-v1"
USER = "simops"
UID = 52161
# Guest-local address on a dummy link where systemd-resolved also serves its
# stub, so Docker containers (which cannot use 127.0.0.53) get the same
# zone-scoped routing. Link-local, outside Lima and Docker address pools.
CONTAINER_RESOLVER = "169.254.53.53"
RESOLVER_DOMAIN = re.compile(r"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}")
# Same path the scenario's test-ca-trust step uses on `r` and the seed target.
TEST_CA_PATH = "/usr/local/share/ca-certificates/selfrun-vps-sim-test-root.crt"
_TEST_CA_PEM = re.compile(rb"-----BEGIN CERTIFICATE-----\n[A-Za-z0-9+/=\n]{64,12000}-----END CERTIFICATE-----\n?")


def test_ca_pem(value):
    """Validate one PEM certificate for the run's test issuing root; anything else is refused."""
    if not isinstance(value, bytes) or not _TEST_CA_PEM.fullmatch(value):
        raise SeedError("Invalid test CA certificate")
    # update-ca-certificates silently skips unparseable files; refuse them here instead.
    # A fresh client context loads no system roots, so only this certificate is parsed.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    try:
        context.load_verify_locations(cadata=value.decode("ascii"))
    except (ssl.SSLError, ValueError) as exc:
        raise SeedError("Invalid test CA certificate") from exc
    if context.cert_store_stats()["x509"] != 1:
        raise SeedError("Invalid test CA certificate")
    return value if value.endswith(b"\n") else value + b"\n"


class SeedError(RuntimeError):
    pass


def atomic_write(path, data):
    path = Path(path)
    temporary = path.with_name(path.name + ".new")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    flags |= getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(str(temporary), flags, 0o600)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(str(temporary), str(path))
    finally:
        if temporary.exists():
            temporary.unlink()


def digest(path):
    result = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(block)
    return result.hexdigest()


def ed25519_key(text):
    if not isinstance(text, str):
        raise SeedError("Invalid host public key")
    fields = text.strip().split()
    if len(fields) < 2 or fields[0] != "ssh-ed25519":
        raise SeedError("An Ed25519 host public key is required")
    try:
        blob = base64.b64decode(fields[1], validate=True)
    except (ValueError, TypeError) as exc:
        raise SeedError("Invalid host public key") from exc
    if len(blob) != 4 + 11 + 4 + 32 or blob[:15] != b"\0\0\0\x0bssh-ed25519" or blob[15:19] != b"\0\0\0 ":
        raise SeedError("Invalid host public key")
    return "ssh-ed25519 " + base64.b64encode(blob).decode("ascii")


def proof(secret, run_id, instance, public_key):
    message = "\n".join((PROTOCOL, run_id, instance, ed25519_key(public_key))).encode("ascii")
    return hmac.new(secret, message, hashlib.sha256).hexdigest()


def final_proof(secret, run_id, instance, port, public_key):
    """Binds the post-cloud-final key report to this start's enrollment port."""
    message = "\n".join((PROTOCOL + "-final", run_id, instance, str(port), ed25519_key(public_key))).encode("ascii")
    return hmac.new(secret, message, hashlib.sha256).hexdigest()


def known_key(path):
    try:
        lines = Path(path).read_text(encoding="ascii").splitlines()
    except FileNotFoundError:
        return None
    keys = []
    for line in lines:
        fields = line.split()
        if fields and not fields[0].startswith("#"):
            if len(fields) < 3:
                raise SeedError("Invalid Lima host-key pin")
            keys.append(ed25519_key(" ".join(fields[1:3])))
    if len(keys) > 1:
        raise SeedError("Ambiguous Lima host-key pin")
    return keys[0] if keys else None


def accept_proof(state, instance_dir, message, port=None):
    state = Path(state)
    instance_dir = Path(instance_dir)
    metadata = json.loads((state / "instance.json").read_text(encoding="utf-8"))
    secret = (state / "enrollment").read_bytes()
    if len(secret) != 32 or not isinstance(message, dict):
        raise SeedError("Invalid enrollment proof")
    if set(message) == {"key", "proof", "phase"} and message["phase"] == "final" and port is not None:
        return _accept_final(state, instance_dir, metadata, secret, port, message)
    if set(message) != {"key", "proof"}:
        raise SeedError("Invalid enrollment proof")
    candidate = ed25519_key(message["key"])
    supplied = message["proof"]
    expected = proof(secret, metadata["run_id"], metadata["instance"], candidate)
    if not isinstance(supplied, str) or not hmac.compare_digest(supplied, expected):
        raise SeedError("Invalid enrollment proof")

    lima_hosts = instance_dir / "ssh.known_hosts"
    existing = known_key(lima_hosts)
    if existing is not None and existing != candidate:
        raise SeedError("Lima's tentative host key does not match authenticated enrollment")
    line = ("lima-" + metadata["instance"] + " " + candidate + "\n").encode("ascii")
    if existing is None:
        atomic_write(lima_hosts, line)
    atomic_write(state / "known_hosts", line)
    atomic_write(state / "verified", b"verified\n")


def _accept_final(state, instance_dir, metadata, secret, port, message):
    """Repin to the key the guest serves after cloud-final, like a product wake rotation.

    Only an HMAC proof bound to this start's port can move the pin, and only after
    this create's authenticated enrollment; the key is never learned from the network."""
    candidate = ed25519_key(message["key"])
    supplied = message["proof"]
    expected = final_proof(secret, metadata["run_id"], metadata["instance"], port, candidate)
    if not isinstance(supplied, str) or not hmac.compare_digest(supplied, expected):
        raise SeedError("Invalid enrollment proof")
    authenticated = known_key(state / "known_hosts")
    lima_hosts = instance_dir / "ssh.known_hosts"
    if not (state / "verified").is_file() or authenticated is None or known_key(lima_hosts) != authenticated:
        raise SeedError("Final host-key report without an authenticated enrollment")
    if candidate != authenticated:
        line = ("lima-" + metadata["instance"] + " " + candidate + "\n").encode("ascii")
        atomic_write(state / "known_hosts", line)
        atomic_write(lima_hosts, line)
    atomic_write(state / "final", b"final\n")


def wait_for_final_enrollment(home, instance, state, timeout):
    """Wait until the guest reports its post-cloud-final host key for this start."""
    state = Path(state)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if (state / "final").is_file():
            wait_for_authenticated_pin(home, instance, state, timeout=1)
            return
        time.sleep(0.5)
    raise SeedError("The guest did not report its final host key")


def create_tag(secret):
    """Non-secret identifier of one create's enrollment secret."""
    return hashlib.sha256(b"selfrun-vps-sim-create\n" + secret).hexdigest()[:16]


def vendor_data(run_id, instance, port, secret, lima_public_key, resolver=None, test_ca=None):
    if len(secret) != 32 or not 1 <= port <= 65535:
        raise SeedError("Invalid private enrollment setup")
    public_key = base64.b64encode(lima_public_key.encode("ascii")).decode("ascii")
    enrollment = """\
import hashlib, hmac, json, pathlib, socket, sys, time

final = sys.argv[1:] == ["final"]
# Scoped to this create so a disk restored from a snapshot enrolls its new host key.
done = pathlib.Path("/var/lib/selfrun-vps-sim/enrolled-" + {tag!r})
if final or not done.exists():
    key = " ".join(pathlib.Path("/etc/ssh/ssh_host_ed25519_key.pub").read_text().split()[:2])
    if final:
        # Sent every boot after cloud-final: user-data (a product wake) may rotate the key.
        message = "\\n".join(({protocol!r} + "-final", {run_id!r}, {instance!r}, str({port}), key))
    else:
        message = "\\n".join(({protocol!r}, {run_id!r}, {instance!r}, key))
    mac = hmac.new(bytes.fromhex({secret!r}), message.encode("ascii"), hashlib.sha256).hexdigest()
    body = {{"key": key, "proof": mac}}
    if final:
        body["phase"] = "final"
    payload = (json.dumps(body) + "\\n").encode("ascii")
    for attempt in range(600 if final else 90):
        try:
            with socket.create_connection(("host.lima.internal", {port}), timeout=2) as connection:
                connection.sendall(payload)
                if connection.recv(8) == b"ok\\n":
                    if not final:
                        done.touch(mode=0o600)
                    break
        except OSError:
            time.sleep(1)
    else:
        raise SystemExit(1)
""".format(protocol=PROTOCOL, run_id=run_id, instance=instance, secret=secret.hex(), port=port,
           tag=create_tag(secret))
    boot_script = """\
#!/bin/sh
set -eu
/usr/bin/python3 /var/lib/selfrun-vps-sim/enroll.py
# Queued behind cloud-final, which runs user-data after this per-boot script.
systemd-run --quiet --no-block --collect --unit=selfrun-vps-sim-final-enroll \\
    --property=After=cloud-final.service /usr/bin/python3 /var/lib/selfrun-vps-sim/enroll.py final
mkdir -p -m 700 /mnt/lima-cidata
mount -o ro,mode=0700,dmode=0700,overriderockperm,exec,uid=0 /dev/disk/by-label/cidata /mnt/lima-cidata
export LIMA_CIDATA_MNT=/mnt/lima-cidata
exec /mnt/lima-cidata/boot.sh
"""
    hook = """\
#cloud-boothook
#!/bin/sh
set -eu
umask 077
if ! id -u {user} >/dev/null 2>&1; then
    useradd --uid {uid} --user-group --home-dir /home/{user} --create-home --shell /bin/bash {user}
fi
install -d -m 700 -o {user} -g {user} /home/{user}/.ssh
printf %s '{public_key}' | base64 -d > /home/{user}/.ssh/authorized_keys
chown {user}:{user} /home/{user}/.ssh/authorized_keys
chmod 600 /home/{user}/.ssh/authorized_keys
install -d -m 700 /var/lib/selfrun-vps-sim
cat > /var/lib/selfrun-vps-sim/enroll.py <<'SELFRUN_ENROLL_EOF'
{enrollment}SELFRUN_ENROLL_EOF
chmod 600 /var/lib/selfrun-vps-sim/enroll.py
install -d -m 755 /var/lib/cloud/scripts/per-boot
cat > /var/lib/cloud/scripts/per-boot/00-selfrun-lima <<'SELFRUN_BOOT_EOF'
{boot_script}SELFRUN_BOOT_EOF
chmod 700 /var/lib/cloud/scripts/per-boot/00-selfrun-lima
""".format(user=USER, uid=UID, public_key=public_key, enrollment=enrollment, boot_script=boot_script)
    if resolver is not None:
        address = str(ipaddress.IPv4Address(resolver["address"]))
        domain = resolver["domain"]
        if not RESOLVER_DOMAIN.fullmatch(domain):
            raise SeedError("Invalid test resolver domain")
        # Route only the test zone to the run's test DNS; public names keep the
        # network's resolver, so package installs still work. Docker skips the
        # loopback stub and would copy every upstream server, so containers
        # get the same stub on a guest-only dummy link address via daemon.json.
        hook += """\
install -d -m 755 /etc/systemd/resolved.conf.d /etc/docker
printf '[Resolve]\\nDNS={address}\\nDomains=~{domain}\\nDNSStubListenerExtra={stub}\\n' \\
    > /etc/systemd/resolved.conf.d/50-selfrun-vps-sim.conf
cat > /etc/systemd/system/selfrun-vps-dns0.service <<'SELFRUN_DNS0_EOF'
[Unit]
Description=Selfrun VPS simulator container resolver address
DefaultDependencies=no
Before=docker.service
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/sh -c 'ip link show selfrun-dns0 >/dev/null 2>&1 || ip link add selfrun-dns0 type dummy; ip address replace {stub}/32 dev selfrun-dns0; ip link set selfrun-dns0 up'
[Install]
WantedBy=multi-user.target
SELFRUN_DNS0_EOF
chmod 644 /etc/systemd/resolved.conf.d/50-selfrun-vps-sim.conf /etc/systemd/system/selfrun-vps-dns0.service
systemctl daemon-reload
systemctl enable selfrun-vps-dns0.service >/dev/null 2>&1
ip link show selfrun-dns0 >/dev/null 2>&1 || ip link add selfrun-dns0 type dummy
ip address replace {stub}/32 dev selfrun-dns0
ip link set selfrun-dns0 up
/usr/bin/python3 - <<'SELFRUN_DOCKER_EOF'
import json, os, pathlib
path = pathlib.Path("/etc/docker/daemon.json")
config = json.loads(path.read_text()) if path.exists() and path.read_text().strip() else {{}}
config["dns"] = ["{stub}"]
temporary = path.with_name("daemon.json.selfrun-vps-sim")
temporary.write_text(json.dumps(config, indent=2, sort_keys=True) + "\\n")
os.chmod(temporary, 0o644)
os.replace(temporary, path)
SELFRUN_DOCKER_EOF
systemctl --no-block try-reload-or-restart systemd-resolved.service || true
systemctl --no-block try-restart docker.service || true
""".format(address=address, domain=domain, stub=CONTAINER_RESOLVER)
    if test_ca is not None:
        # Adds only the run's test issuing root to the guest's system trust, like a public ACME
        # root on a real VPS, so later guests (the runtime agent) verify the test-CA control API.
        hook += """\
install -d -m 755 /usr/local/share/ca-certificates
printf %s '{pem}' | base64 -d > {path}.new
chmod 644 {path}.new
mv {path}.new {path}
update-ca-certificates >/dev/null
""".format(pem=base64.b64encode(test_ca_pem(test_ca)).decode("ascii"), path=TEST_CA_PATH)
    message = MIMEMultipart()
    message.attach(MIMEText("#cloud-config\ndisable_root: false\n", "cloud-config", "utf-8"))
    message.attach(MIMEText(hook, "cloud-boothook", "utf-8"))
    return message.as_bytes()


def _run(argv, env, cwd=None):
    operation = Path(argv[0]).name
    try:
        result = subprocess.run(
            argv, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120, check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise SeedError("NoCloud {} operation failed".format(operation)) from exc
    if result.returncode:
        raise SeedError("NoCloud {} operation failed".format(operation))
    return result.stdout


def iso_command(image, tree, system=None):
    """Volume `cidata` ISO from `tree`: hdiutil on macOS, xorriso on Linux."""
    if (system or platform.system()) == "Darwin":
        return ["/usr/bin/hdiutil", "makehybrid", "-quiet", "-iso", "-joliet",
                "-iso-volume-name", "cidata", "-joliet-volume-name", "cidata",
                "-o", str(image), str(tree)]
    return ["/usr/bin/xorriso", "-as", "mkisofs", "-quiet", "-volid", "cidata", "-joliet", "-rock",
            "-output", str(image), str(tree)]


def prepare_iso(home, instance, state, port, env):
    """Replace only this instance's generated seed before its Lima driver (vz or qemu) starts."""
    home, state = Path(home), Path(state)
    instance_dir = home / instance
    iso = instance_dir / "cidata.iso"
    stamp = state / "iso.sha256"
    if not iso.is_file():
        return False
    before = digest(iso)
    if stamp.exists() and stamp.read_text(encoding="ascii").strip() == before:
        return True

    metadata = json.loads((state / "instance.json").read_text(encoding="utf-8"))
    if metadata["instance"] != instance or metadata["run_id"] != json.loads((home / ".owner.json").read_text())["run_id"]:
        raise SeedError("Unowned Lima seed")
    user_data = (state / "user-data").read_bytes()
    public_keys = json.loads((state / "ssh-keys.json").read_text(encoding="utf-8"))
    lima_key = (home / "_config" / "user.pub").read_text(encoding="ascii").strip()
    secret = (state / "enrollment").read_bytes()
    resolver_path = state / "resolver.json"
    resolver = json.loads(resolver_path.read_text(encoding="utf-8")) if resolver_path.is_file() else None
    test_ca_path = state / "test-ca.pem"
    test_ca = test_ca_path.read_bytes() if test_ca_path.is_file() else None
    image = state / "patched.iso"
    extracted = state / "iso-tree"
    if image.exists() or extracted.exists():
        raise SeedError("Incomplete prior NoCloud image preparation")
    extracted.mkdir(mode=0o700)
    try:
        _run(["/usr/bin/bsdtar", "-xf", str(iso), "-C", str(extracted)], env)
        if any(path.is_symlink() for path in extracted.rglob("*")):
            raise SeedError("Unexpected link in Lima seed")
        for required in ("user-data", "meta-data", "boot.sh", "lima.env"):
            if not (extracted / required).is_file():
                raise SeedError("Unexpected Lima seed layout")
        (extracted / "user-data").write_bytes(user_data)
        nocloud = {
            # A per-create suffix: a server restored under a reused instance name is a new
            # cloud-init instance, like a new Hetzner server created from a snapshot.
            "instance-id": "selfrun-" + metadata["run_id"] + "-" + instance + "-" + create_tag(secret),
            "local-hostname": "lima-" + instance,
            "public-keys": public_keys,
        }
        (extracted / "meta-data").write_bytes(json.dumps(nocloud).encode("ascii"))
        (extracted / "vendor-data").write_bytes(
            vendor_data(metadata["run_id"], instance, port, secret, lima_key, resolver, test_ca)
        )
        _run(iso_command(image, extracted), env)
        if _run(["/usr/bin/bsdtar", "-xOf", str(image), "user-data"], env) != user_data:
            raise SeedError("NoCloud user-data verification failed")
        os.replace(str(image), str(iso))
        atomic_write(stamp, (digest(iso) + "\n").encode("ascii"))
    finally:
        if image.exists():
            image.unlink()
        if extracted.exists():
            shutil.rmtree(extracted)
    return True


def wait_for_authenticated_pin(home, instance, state, timeout=180):
    state, home = Path(state), Path(home)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if (state / "enrollment-failed").exists():
            raise SeedError("Authenticated host-key enrollment failed")
        if (state / "verified").is_file():
            authenticated = known_key(state / "known_hosts")
            if authenticated and known_key(home / instance / "ssh.known_hosts") == authenticated:
                return
            raise SeedError("Lima host-key pin does not match authenticated enrollment")
        time.sleep(0.1)
    raise SeedError("Authenticated host-key enrollment timed out")
