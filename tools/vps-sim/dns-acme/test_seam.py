# SPDX-License-Identifier: MPL-2.0
import gzip
import hashlib
import importlib.util
import io
import ipaddress
import json
from pathlib import Path
import secrets
import shutil
import tarfile
import types
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
SCRATCH_ROOT = HERE.parents[2] / ".local" / "artifacts" / "vps-sim" / "test-tmp"


def load(name):
    spec = importlib.util.spec_from_file_location(name, HERE / f"{name}.py")
    value = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(value)
    return value


seam = load("seam")
fixture = load("fixture")


def digest(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def layer(files):
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode="w") as archive:
        for name, data in files.items():
            info = tarfile.TarInfo(name)
            info.size = len(data)
            archive.addfile(info, io.BytesIO(data))
    return gzip.compress(raw.getvalue())


class Registry:
    """Synthetic registry; pins are patched to its content-addressed digests."""

    def __init__(self, binary=b"\x7fELF synthetic pebble", tamper=False, platform="arm64"):
        self.binary_layer = layer({"app": binary, "test/README.md": b"x"})
        self.manifest = json.dumps({"layers": [{"digest": digest(self.binary_layer)}]}).encode()
        self.index = json.dumps({"manifests": [
            {"digest": digest(self.manifest), "platform": {"architecture": platform, "os": "linux"}},
            {"digest": "sha256:" + "0" * 64, "platform": {"architecture": "amd64", "os": "linux"}}]}).encode()
        self.tamper = tamper
        self.urls = []

    def pins(self):
        return mock.patch.multiple(seam, PEBBLE_INDEX_DIGEST=digest(self.index),
                                   PEBBLE_ARM64_MANIFEST=digest(self.manifest),
                                   PEBBLE_BINARY_SHA256=hashlib.sha256(b"\x7fELF synthetic pebble").hexdigest())

    def __call__(self, url, headers):
        self.urls.append((url, dict(headers)))
        if "/token?" in url:
            return b'{"token": "synthetic"}'
        content = {digest(self.index): self.index, digest(self.manifest): self.manifest,
                   digest(self.binary_layer): self.binary_layer}[url.rsplit("/", 1)[1]]
        if self.tamper and content is self.binary_layer:
            return content + b"tampered"
        return content


class FakeRun:
    def __init__(self, home):
        self.home = Path(home)
        self.network = "n"
        self.subnet = ipaddress.ip_network("192.168.167.0/24")
        self.test_resolver = None
        self.created = []

    def create(self, name, **kwargs):
        self.created.append(name)

    def set_test_resolver(self, address, domain):
        self.test_resolver = None if address is None else {"address": address, "domain": domain}


class FakeRunnerVM:
    """The #487 runner interface: ipv4 and root(command, input_bytes, timeout, allowed)."""
    ROOT = b"-----BEGIN CERTIFICATE-----\nissuer\n-----END CERTIFICATE-----\n"
    CA = b"-----BEGIN CERTIFICATE-----\ndirectory\n-----END CERTIFICATE-----\n"

    def __init__(self, ipv4="192.168.167.4"):
        self.ipv4 = ipv4
        self.commands = []
        self.invocation = "first"

    def root(self, command, *, input_bytes=None, timeout=180, allowed=(0,)):
        self.commands.append((command, input_bytes))
        if command.startswith("cat ") and "directory.pem" in command:
            return self.CA
        if "systemctl show" in command:
            return "InvocationID={}\nActiveState=active\nNRestarts=0\n".format(self.invocation).encode()
        if "/roots/0" in command:
            return self.ROOT
        return b""


class SeamTests(unittest.TestCase):
    def setUp(self):
        SCRATCH_ROOT.mkdir(parents=True, exist_ok=True)
        self.base = SCRATCH_ROOT / ("dns-seam-" + secrets.token_hex(4))
        (self.base / "run").mkdir(parents=True, mode=0o700)
        (self.base / "n").mkdir(mode=0o700)
        self.addCleanup(shutil.rmtree, self.base)
        self.run = FakeRun(self.base / "n")
        self.runner = FakeRunnerVM()
        self.logs = []
        self.context = types.SimpleNamespace(
            lima_home=str(self.base / "n"), network="n", run_dir=str(self.base / "run"), log=self.logs.append,
            driver=types.SimpleNamespace(run=self.run), runner=self.runner)
        self.registry = Registry()

    def start(self):
        with self.registry.pins():
            return seam.start_for_run(self.context, fetch=self.registry)

    def test_index_pin_matches_the_docker_fixture_image(self):
        self.assertEqual(fixture.PEBBLE_IMAGE.split("@", 1)[1], seam.PEBBLE_INDEX_DIGEST)

    def test_pinned_binary_is_fetched_and_verified_at_every_step(self):
        with self.registry.pins():
            path = seam.fetch_pebble(self.base / "run", fetch=self.registry)
        self.assertEqual(b"\x7fELF synthetic pebble", path.read_bytes())
        for bad in (Registry(tamper=True), Registry(platform="amd64")):
            with self.subTest(), bad.pins(), self.assertRaises(seam.SeamError):
                seam.fetch_pebble(self.base / "n", fetch=bad)
        self.assertFalse((self.base / "n" / "pebble").exists())

    def test_amd64_guest_uses_its_own_pins(self):
        self.assertEqual(seam.pebble_pins("amd64")[0][:15], "sha256:b436c398")
        with self.assertRaises(seam.SeamError):
            seam.pebble_pins("riscv64")
        registry = Registry(platform="arm64")
        with registry.pins(), mock.patch.multiple(seam, PEBBLE_AMD64_MANIFEST=digest(registry.manifest),
                                                  PEBBLE_AMD64_BINARY_SHA256=seam.PEBBLE_BINARY_SHA256):
            # The synthetic index lists this manifest only as arm64, so an amd64 guest refuses it.
            with self.assertRaisesRegex(seam.SeamError, "linux/amd64"):
                seam.fetch_pebble(self.base / "run", fetch=registry, arch="amd64")
        self.run.guest = types.SimpleNamespace(oci_arch="amd64")
        self.assertEqual(seam.guest_arch(self.run), "amd64")

    def test_requires_the_runs_driver_and_runner_in_its_subnet(self):
        self.context.driver = None
        with self.assertRaises(seam.SeamError):
            seam.start_for_run(self.context, fetch=self.registry)
        self.context.driver = types.SimpleNamespace(run=FakeRun(self.base / "other"))
        with self.assertRaises(seam.SeamError):
            seam.start_for_run(self.context, fetch=self.registry)
        self.context.driver = types.SimpleNamespace(run=self.run)
        self.context.runner = None
        with self.assertRaisesRegex(seam.SeamError, "runner"):
            seam.start_for_run(self.context, fetch=self.registry)
        self.assertEqual([], self.registry.urls)
        self.context.runner = FakeRunnerVM("192.168.168.4")
        with self.assertRaisesRegex(seam.SeamError, "subnet"):
            self.start()
        self.assertEqual([], self.context.runner.commands)

    def test_runner_setup_trust_and_resolver(self):
        handle = self.start()
        self.assertEqual([], self.run.created)
        self.assertEqual({"address": "192.168.167.4", "domain": "vps-sim.example.com"}, self.run.test_resolver)
        script = next(data for command, data in self.runner.commands if command == "sh -s").decode()
        config = json.loads(script.split("pebble.json\" <<'SELFRUN_EOF'\n")[1].split("\nSELFRUN_EOF")[0])["pebble"]
        self.assertEqual("127.0.0.1:15000", config["managementListenAddress"])
        self.assertEqual("192.168.167.4:14000", config["listenAddress"])
        self.assertNotIn("ALWAYS_VALID", script)
        self.assertIn("DNS_BIND_ADDRESS=192.168.167.4 DNS_ZONE=vps-sim.example.com", script)
        self.assertIn("-dnsserver 192.168.167.4:53", script)
        fetch = next(command for command, _ in self.runner.commands if "/roots/0" in command)
        self.assertIn("--cacert /opt/selfrun-vps-dnsacme/ca/directory.pem", fetch)
        self.assertIn("--resolve acme.vps-sim.example.com:15000:127.0.0.1", fetch)
        self.assertNotIn("-k ", fetch)
        records = [data for command, data in self.runner.commands if "records.json.part" in command]
        self.assertEqual({"acme.vps-sim.example.com": "192.168.167.4"}, json.loads(records[-1]))
        self.assertEqual(FakeRunnerVM.ROOT, (self.base / "run" / "dns-acme" / "issuer-root.pem").read_bytes())
        summary = json.loads((self.base / "run" / "dns-acme" / "dns-acme.json").read_text())
        self.assertEqual(hashlib.sha256(FakeRunnerVM.ROOT).hexdigest(), summary["issuerRoot"]["sha256"])
        self.assertEqual("https://acme.vps-sim.example.com:14000/dir", handle.directory_url)

        handle.set_records({"Web.VPS-sim.example.com.": "192.168.167.9"})
        self.assertEqual({"acme.vps-sim.example.com": "192.168.167.4", "web.vps-sim.example.com": "192.168.167.9"},
                         handle.records)
        for bad in ({"web.example.org": "192.168.167.9"}, {"acme.vps-sim.example.com": "192.168.167.9"},
                    {"web.vps-sim.example.com": "192.168.167.09"}, {"web.vps-sim.example.com": "::1"}):
            with self.subTest(bad=bad), self.assertRaises((seam.SeamError, ValueError)):
                handle.set_records(bad)

        self.assertEqual(handle.issuer_root, handle.verify_root())
        self.runner.invocation = "restarted"
        with self.assertRaisesRegex(seam.SeamError, "(?i)start a new run"):
            handle.verify_root()

        handle.close()
        self.assertIsNone(self.run.test_resolver)
        self.assertIn("systemctl stop selfrun-vps-pebble.service selfrun-vps-dns.service", self.runner.commands[-1][0])
        with self.assertRaises(seam.SeamError):
            handle.root_shell("true")
        handle.close()

    def test_second_start_for_the_same_run_is_refused(self):
        self.start()
        with self.assertRaises(seam.SeamError):
            self.start()
        self.assertEqual(1, sum("sh -s" == command for command, _ in self.runner.commands))


if __name__ == "__main__":
    unittest.main()
