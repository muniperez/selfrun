# SPDX-License-Identifier: MPL-2.0
"""#472 harness seam for #471: test DNS + pinned Pebble on the run's Lima network.

Both services run as systemd units inside the run's runner VM `r` (#487), which
the harness records in the manifest and starts before this seam; no extra VM is
created and `vps-sim down` removes everything with `r`. DNS and the ACME
directory bind to the runner's private user-v2 IPv4; Pebble's management API
listens only on the runner's loopback. The directory CA is generated in the
guest and, like the issuing root, is read only over the runner's pinned root SSH
transport with normal TLS verification inside the guest. VMs created after start receive a
systemd-resolved routing domain for the test zone through private vendor-data.
"""

import gzip
import hashlib
import io
import ipaddress
import json
import os
from pathlib import Path
import re
import shlex
import tarfile
import urllib.request

HERE = Path(__file__).resolve().parent
REGISTRY = "https://ghcr.io"
REPOSITORY = "letsencrypt/pebble"
# The same multi-arch index as fixture.PEBBLE_IMAGE; each guest architecture's manifest
# and binary are pinned too so a registry cannot substitute another platform.
PEBBLE_INDEX_DIGEST = "sha256:0c81f05db371f436c97fb894bd6d2ab8fc9c8e2ce40f8bef8a8e15941bcd75ef"
PEBBLE_ARM64_MANIFEST = "sha256:b6bdbaf5575c879bc962572eaa973a8d38f5bcda2629f9bc7f672fd87c45a258"
PEBBLE_BINARY_SHA256 = "6cc3449cdf56cf4c89f548d011a601beca10d50563afc0be29487d2ccfd7f356"
PEBBLE_AMD64_MANIFEST = "sha256:b436c398c723ca209129218e907a3c3fdcaeab71bc42e5bdef819645ad94ac37"
PEBBLE_AMD64_BINARY_SHA256 = "8578a9b335afb8ead81b2b536116010b65f27fee2fb32dbf5288aa7e91e2d203"
PEBBLE_BINARY_MEMBER = "app"
INDEX_TYPES = "application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json"
MANIFEST_TYPES = "application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json"
MAX_BLOB = 64 * 1024 * 1024

ZONE = "vps-sim.example.com"
ACME_HOSTNAME = "acme." + ZONE
ACME_PORT, MANAGEMENT_PORT = 14000, 15000
GUEST_DIR = "/opt/selfrun-vps-dnsacme"
DNS_UNIT, PEBBLE_UNIT = "selfrun-vps-dns.service", "selfrun-vps-pebble.service"
HOSTNAME = re.compile(r"(?=.{1,253}\Z)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")


class SeamError(RuntimeError):
    pass


def _sha256(data):
    return hashlib.sha256(data).hexdigest()


def _http_get(url, headers):
    request = urllib.request.Request(url, headers=dict(headers))
    with urllib.request.urlopen(request, timeout=60) as response:
        data = response.read(MAX_BLOB + 1)
    if len(data) > MAX_BLOB:
        raise SeamError("Registry response is too large")
    return data


def pebble_pins(arch="arm64"):
    """(manifest digest, binary SHA256) pinned for a guest OCI architecture."""
    pins = {"arm64": (PEBBLE_ARM64_MANIFEST, PEBBLE_BINARY_SHA256),
            "amd64": (PEBBLE_AMD64_MANIFEST, PEBBLE_AMD64_BINARY_SHA256)}
    if arch not in pins:
        raise SeamError("No pinned Pebble binary for linux/" + str(arch))
    return pins[arch]


def fetch_pebble(directory, fetch=_http_get, arch="arm64"):
    """Pinned native linux/<arch> Pebble binary, verified at every content-addressed step."""
    manifest_digest, binary_sha256 = pebble_pins(arch)
    target = Path(directory) / "pebble"
    if target.is_file() and _sha256(target.read_bytes()) == binary_sha256:
        return target
    token = json.loads(fetch("{}/token?scope=repository:{}:pull".format(REGISTRY, REPOSITORY), {}))["token"]
    auth = {"Authorization": "Bearer " + token}

    def content(kind, digest, accept=None):
        headers = dict(auth, **({"Accept": accept} if accept else {}))
        data = fetch("{}/v2/{}/{}/{}".format(REGISTRY, REPOSITORY, kind, digest), headers)
        if "sha256:" + _sha256(data) != digest:
            raise SeamError("Registry content does not match its pinned digest")
        return data

    index = json.loads(content("manifests", PEBBLE_INDEX_DIGEST, INDEX_TYPES))
    native = [item.get("digest") for item in index.get("manifests", [])
              if item.get("platform") == {"architecture": arch, "os": "linux"}]
    if native != [manifest_digest]:
        raise SeamError("Pinned Pebble index lacks the pinned native linux/{} manifest".format(arch))
    manifest = json.loads(content("manifests", manifest_digest, MANIFEST_TYPES))
    binary = None
    for layer in manifest.get("layers", []):
        blob = content("blobs", layer["digest"])
        with tarfile.open(fileobj=io.BytesIO(gzip.decompress(blob)), mode="r:") as archive:
            for member in archive.getmembers():
                if member.name.lstrip("./") == PEBBLE_BINARY_MEMBER and member.isfile():
                    binary = archive.extractfile(member).read()
    if binary is None or _sha256(binary) != binary_sha256:
        raise SeamError("Pinned Pebble binary was not found in the pinned image")
    pending = target.with_name("pebble.pending")
    fd = os.open(str(pending), os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, "O_NOFOLLOW", 0), 0o600)
    with os.fdopen(fd, "wb") as stream:
        stream.write(binary)
    os.replace(str(pending), str(target))
    return target


def _check_records(records, protected):
    clean = {}
    for name, address in dict(records).items():
        name = str(name).lower().rstrip(".")
        if not HOSTNAME.fullmatch(name) or not (name == ZONE or name.endswith("." + ZONE)):
            raise SeamError("Test DNS names must be inside " + ZONE)
        if name in protected:
            raise SeamError("Test DNS records may not replace the ACME directory name")
        if str(ipaddress.IPv4Address(address)) != address:
            raise SeamError("Test DNS records need one canonical IPv4 address")
        clean[name] = address
    return clean


def _setup_script(address):
    pebble_config = json.dumps({"pebble": {
        "listenAddress": "{}:{}".format(address, ACME_PORT),
        # Loopback inside the service guest: no other guest or host can reach it.
        "managementListenAddress": "127.0.0.1:{}".format(MANAGEMENT_PORT),
        "certificate": GUEST_DIR + "/ca/directory.pem", "privateKey": GUEST_DIR + "/ca/directory.key",
        "httpPort": 80, "tlsPort": 443, "ocspResponderURL": "", "externalAccountBindingRequired": False,
        # The pinned control-plane Caddy rejects Pebble's HTTP-date Retry-After; 0 suppresses it.
        "retryAfter": {"authz": 0, "order": 0},
    }}, indent=2, sort_keys=True)
    return """set -eu
umask 022
D={d}
id -u vpsacme >/dev/null 2>&1 || useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin vpsacme
install -d -m 750 -o root -g vpsacme "$D/ca"
cat > "$D/ca/req.cnf" <<'SELFRUN_EOF'
[req]
prompt=no
distinguished_name=dn
x509_extensions=ext
[dn]
CN={host}
[ext]
subjectAltName=DNS:{host}
basicConstraints=critical,CA:TRUE
keyUsage=critical,keyCertSign,digitalSignature
extendedKeyUsage=serverAuth
SELFRUN_EOF
( umask 027; openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -pkeyopt ec_param_enc:named_curve \\
    -nodes -days 2 -config "$D/ca/req.cnf" -keyout "$D/ca/directory.key" -out "$D/ca/directory.pem" 2>/dev/null )
chgrp vpsacme "$D/ca/directory.key" && chmod 640 "$D/ca/directory.key" && chmod 644 "$D/ca/directory.pem"
cat > "$D/pebble.json" <<'SELFRUN_EOF'
{config}
SELFRUN_EOF
cat > /etc/systemd/system/{dns_unit} <<'SELFRUN_EOF'
[Unit]
Description=Selfrun vps-sim test DNS (authoritative, exact A records)
[Service]
User=vpsacme
Environment=DNS_RECORDS_FILE={d}/records.json DNS_BIND_ADDRESS={address} DNS_ZONE={zone}
ExecStart=/usr/bin/python3 -B {d}/dns_server.py
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=yes
Restart=no
SELFRUN_EOF
cat > /etc/systemd/system/{pebble_unit} <<'SELFRUN_EOF'
[Unit]
Description=Selfrun vps-sim Pebble (real challenge validation)
After={dns_unit}
[Service]
User=vpsacme
Environment=PEBBLE_VA_NOSLEEP=1 PEBBLE_WFE_NONCEREJECT=0
ExecStart={d}/pebble -config {d}/pebble.json -dnsserver {address}:53
CapabilityBoundingSet=
NoNewPrivileges=yes
Restart=no
SELFRUN_EOF
systemctl daemon-reload
""".format(d=GUEST_DIR, zone=ZONE, host=ACME_HOSTNAME, config=pebble_config, address=address,
           dns_unit=DNS_UNIT, pebble_unit=PEBBLE_UNIT)


class LimaDnsAcme:
    """Handle returned to the harness. Teardown of the runner VM is manifest-owned."""

    def __init__(self, context, run, runner, state):
        self.context = context
        self.run = run
        self.runner = runner
        self.instance = getattr(runner, "instance", None) or getattr(runner, "name", None) or "r"
        self.arch = guest_arch(run)
        self.address = str(ipaddress.IPv4Address(runner.ipv4))
        if ipaddress.IPv4Address(self.address) not in run.subnet:
            raise SeamError("The runner address is outside the run's Lima subnet")
        address = self.address
        self.state = Path(state)
        self.zone = ZONE
        self.acme_hostname = ACME_HOSTNAME
        self.directory_url = "https://{}:{}/dir".format(ACME_HOSTNAME, ACME_PORT)
        self.records = {ACME_HOSTNAME: address}
        self.directory_ca = None
        self.issuer_root = None
        self.pebble_start = None
        self._closed = False

    def root_shell(self, command, *, input_bytes=None, allowed=(0,), timeout=180):
        if self._closed:
            raise SeamError("DNS/ACME handle is closed")
        return self.runner.root(command, input_bytes=input_bytes, timeout=timeout, allowed=allowed)

    def _upload(self, name, data, mode):
        path = GUEST_DIR + "/" + name
        self.root_shell("install -d -m 755 {d} && cat > {p}.part && echo {sum}'  '{p}.part | sha256sum -c --quiet"
                        " && chmod {m} {p}.part && mv -f {p}.part {p}".format(
                            d=GUEST_DIR, p=shlex.quote(path), sum=_sha256(data), m=mode),
                        input_bytes=data)

    def install(self, binary):
        self._upload("pebble", Path(binary).read_bytes(), "755")
        self._upload("dns_server.py", (HERE / "dns_server.py").read_bytes(), "644")
        self.root_shell("sh -s", input_bytes=_setup_script(self.address).encode("utf-8"))
        self._write_records()
        self.root_shell("systemctl start " + PEBBLE_UNIT)
        directory_ca = self.root_shell("cat {}/ca/directory.pem".format(GUEST_DIR))
        if directory_ca.count(b"-----BEGIN CERTIFICATE-----") != 1 or b"PRIVATE KEY" in directory_ca:
            raise SeamError("Unexpected directory CA from the runner")
        self.directory_ca = self._save("directory-ca.pem", directory_ca)
        self.pebble_start = self._pebble_identity()
        root = self._fetch_root(attempts=60)
        self.issuer_root = self._save("issuer-root.pem", root)
        self._write_summary()
        self.context.log("test DNS/ACME ready on {} ({}); directory {}".format(
            self.instance, self.address, self.directory_url))

    def _save(self, name, data):
        path = self.state / name
        path.write_bytes(data)
        os.chmod(str(path), 0o644)
        return {"path": str(path), "sha256": _sha256(data)}

    def _write_summary(self):
        summary = {"instance": self.instance, "address": self.address, "zone": ZONE,
                   "directory": self.directory_url, "records": self.records,
                   "directoryCa": self.directory_ca, "issuerRoot": self.issuer_root,
                   "pebbleStart": self.pebble_start,
                   "pebble": {"index": PEBBLE_INDEX_DIGEST, "platform": "linux/" + self.arch,
                              "manifest": pebble_pins(self.arch)[0], "binarySha256": pebble_pins(self.arch)[1]}}
        pending = self.state / "dns-acme.json.pending"
        pending.write_text(json.dumps(summary, indent=2, sort_keys=True) + "\n")
        os.replace(str(pending), str(self.state / "dns-acme.json"))

    def _write_records(self):
        data = (json.dumps(self.records, indent=2, sort_keys=True) + "\n").encode("ascii")
        self._upload("records.json", data, "644")
        self.root_shell("systemctl restart " + DNS_UNIT + " && systemctl is-active --quiet " + DNS_UNIT)

    def set_records(self, records):
        """Replace the participant A records (the ACME name is always kept); restarts DNS only."""
        chosen = _check_records(records, {ACME_HOSTNAME})
        chosen[ACME_HOSTNAME] = self.address
        self.records = chosen
        self._write_records()
        self._write_summary()

    def _pebble_identity(self):
        values = self.root_shell("systemctl show -p InvocationID -p ExecMainStartTimestampMonotonic "
                                 "-p NRestarts -p ActiveState " + PEBBLE_UNIT).decode("ascii", "replace")
        identity = dict(line.split("=", 1) for line in values.splitlines() if "=" in line)
        if identity.get("ActiveState") != "active" or not identity.get("InvocationID"):
            raise SeamError("Pebble is not running on the runner")
        return identity

    def _fetch_root(self, attempts=1):
        command = ("for i in $(seq {n}); do curl -fsS --proto =https --cacert {d}/ca/directory.pem "
                   "--resolve {h}:{p}:127.0.0.1 https://{h}:{p}/roots/0 && exit 0; sleep 0.5; done; exit 1").format(
                       n=int(attempts), d=GUEST_DIR, h=ACME_HOSTNAME, p=MANAGEMENT_PORT)
        root = self.root_shell(command, timeout=60)
        if root.count(b"-----BEGIN CERTIFICATE-----") != 1 or b"PRIVATE KEY" in root:
            raise SeamError("Unexpected Pebble issuing root response")
        return root

    def verify_root(self):
        """Fail if Pebble restarted (new issuing root) or its root changed."""
        if self._pebble_identity() != self.pebble_start:
            raise SeamError("Pebble restarted; its issuing root is bound to the original start. Start a new run.")
        if _sha256(self._fetch_root()) != self.issuer_root["sha256"]:
            raise SeamError("Pebble issuing root changed; start a new run.")
        return self.issuer_root

    def close(self):
        """Stop routing new VMs to the test DNS and stop both units on the runner.
        The runner VM itself is removed by `vps-sim down` from the manifest."""
        if self._closed:
            return
        if self.run.test_resolver and self.run.test_resolver.get("address") == self.address:
            self.run.set_test_resolver(None, None)
        try:
            self.root_shell("systemctl stop {} {}".format(PEBBLE_UNIT, DNS_UNIT), allowed=(0, 5), timeout=60)
        except Exception as error:  # the runner may already be gone; manifest teardown still removes it
            self.context.log("could not stop DNS/ACME units on the runner: {}".format(type(error).__name__))
        self._closed = True


def guest_arch(run):
    """The Lima run's guest OCI architecture (arm64 unless the driver selected another)."""
    guest = getattr(run, "guest", None)
    return getattr(guest, "oci_arch", None) or "arm64"


def start_for_run(context, *, fetch=_http_get):
    driver = getattr(context, "driver", None)
    run = getattr(driver, "run", None)
    if run is None or Path(str(getattr(run, "home", ""))) != Path(context.lima_home) or \
            getattr(run, "network", None) != context.network:
        raise SeamError("Start the run's Lima driver before the DNS/ACME seam")
    runner = getattr(context, "runner", None)
    if runner is None or not getattr(runner, "ipv4", None) or not callable(getattr(runner, "root", None)):
        raise SeamError("Start the runner VM before the DNS/ACME seam")
    state = Path(context.run_dir) / "dns-acme"
    if (state / "dns-acme.json").exists():
        raise SeamError("DNS/ACME is already started for this run")
    state.mkdir(mode=0o700, exist_ok=True)
    os.chmod(str(state), 0o700)
    binary = fetch_pebble(state, fetch, arch=guest_arch(run))
    service = LimaDnsAcme(context, run, runner, state)
    context.log("starting test DNS/ACME on the runner ({})".format(service.address))
    service.install(binary)
    run.set_test_resolver(service.address, ZONE)
    return service
