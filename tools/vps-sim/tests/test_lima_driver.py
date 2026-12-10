# SPDX-License-Identifier: MPL-2.0
import base64
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import secrets
import shlex
import shutil
import subprocess
import sys
import threading
import time
import unittest
import urllib.error
import urllib.request
from dataclasses import replace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import driver as vm_contract
import lima_driver as driver
import lima_seed
import lima_smoke
import lima_ssh_wrapper
from hetzner import ApiError, HetznerSimulator
from harness.components import RunContext
from harness.runs import RunError

# Synthetic self-signed public certificate (CN "Selfrun VPS simulator synthetic test root");
# its private key was discarded at generation and is not needed.
TEST_CA_PEM = b"""\
-----BEGIN CERTIFICATE-----
MIIBvTCCAWOgAwIBAgIUN20tSvoljsTox3HJglQCTeEAf5QwCgYIKoZIzj0EAwIw
NDEyMDAGA1UEAwwpU2VsZnJ1biBWUFMgc2ltdWxhdG9yIHN5bnRoZXRpYyB0ZXN0
IHJvb3QwHhcNMjYxMjAxMTk0MTQ0WhcNMzYxMTI4MTk0MTQ0WjA0MTIwMAYDVQQD
DClTZWxmcnVuIFZQUyBzaW11bGF0b3Igc3ludGhldGljIHRlc3Qgcm9vdDBZMBMG
ByqGSM49AgEGCCqGSM49AwEHA0IABCF1TOuF2UGsM8kPI63xAAZICuw1FjMV12qv
D8EcdzPqHrTPJXR2oQpcXJwUxrWfFM7xFpgy39TsEDSQU9WltPujUzBRMB0GA1Ud
DgQWBBRcPSvVaNOgEzoX90nncXlo8Whu9TAfBgNVHSMEGDAWgBRcPSvVaNOgEzoX
90nncXlo8Whu9TAPBgNVHRMBAf8EBTADAQH/MAoGCCqGSM49BAMCA0gAMEUCIEqh
JWdPtYK5mm5E/V1cG//B0v1UPuOMsBKPIAX6H6AJAiEAogLioO3gPpIPZidsEzAo
x48jSuVxwbkbQHL1vbBuigg=
-----END CERTIFICATE-----
"""
# Synthetic stand-in for the pinned base image; tests never download the real one.
SYNTHETIC_IMAGE = b"synthetic pinned base image"
SYNTHETIC_IMAGE_SHA256 = hashlib.sha256(SYNTHETIC_IMAGE).hexdigest()
SYNTHETIC_GUEST_PLATFORMS = (
    replace(driver.host_platform.MACOS_VZ_ARM64, image_sha256=SYNTHETIC_IMAGE_SHA256),
    driver.host_platform.LINUX_KVM_AMD64,
)
MALFORMED_CA_PEM = (b"-----BEGIN CERTIFICATE-----\n" + b"\n".join([b"A" * 64] * 4)
                    + b"\n-----END CERTIFICATE-----\n")


def public_key(byte):
    blob = b"\0\0\0\x0bssh-ed25519\0\0\0 " + bytes([byte]) * 32
    return "ssh-ed25519 " + base64.b64encode(blob).decode("ascii")


class FakeRunner:
    def __init__(self):
        self.calls = []
        self.fail = None
        self.foreign = []
        self.bad_ip = False
        self.statuses = {}
        # With leases set, guest IPv4s follow the instance name, which Lima hashes into the MAC.
        self.leases = None

    def run(self, argv, *, env, cwd=None, timeout=60, input_bytes=None, allowed=(0,)):
        args = [str(x) for x in argv]
        self.calls.append((args, dict(env)))
        if args[-1:] == ["--version"]:
            return b"limactl version 2.3.0\n"
        if "check-ignore" in args:
            if self.fail == "ignore":
                raise driver.DriverError("not ignored")
            return b""
        if args[0] == "/usr/sbin/sysctl":
            return b"0\n" if self.fail == "no-hypervisor" else b"1\n"
        if args[0] == "/usr/bin/ssh-keygen":
            key = Path(args[args.index("-f") + 1])
            key.write_text("synthetic private key")
            key.chmod(0o600)
            Path(str(key) + ".pub").write_text(public_key(9))
            return b""
        if args[0] == "/bin/ps":
            return b"Mon Dec  1 10:00:00 2026 synthetic-forward\n"
        home = Path(env["LIMA_HOME"])
        if args[1:3] == ["network", "create"]:
            if self.fail == "network-replaced-home":
                home.rename(home.with_name(home.name + "-old"))
                home.mkdir(mode=0o700)
                (home / "foreign").write_text("do not remove")
                raise driver.DriverError("network failed")
            if self.fail == "network-timeout":
                raise driver.ProcessTimeout("network timed out")
            if self.fail == "network-interrupted":
                raise KeyboardInterrupt()
            if self.fail == "network":
                raise driver.DriverError("network failed")
            return b""
        if args[1:3] == ["network", "delete"]:
            return b""
        if args[1:3] == ["network", "list"]:
            return json.dumps({"name": home.name}).encode() if self.fail == "network-retained" else b""
        if args[1] == "create":
            instance = args[args.index("--name") + 1]
            if self.fail == "create-timeout-absent":
                raise driver.ProcessTimeout("create timed out")
            if self.fail == "create-fail-absent":
                raise driver.DriverError("create failed")
            (home / instance).mkdir()
            config = json.loads(Path(args[-1]).read_text())
            source = config["images"][0]["location"]
            (home / instance / "disk").write_bytes(
                Path(source).read_bytes() if source.startswith("/") else b"fresh root disk")
            (home / "_config").mkdir(exist_ok=True)
            (home / "_config" / "user.pub").write_text(public_key(1))
            if self.fail == "create-timeout":
                raise driver.ProcessTimeout("create timed out")
            if self.fail == "create":
                raise driver.DriverError("create failed")
            return b""
        if args[1] == "start":
            instance = args[-1]
            state = home / ".s" / instance
            if self.fail == "start-timeout":
                raise driver.ProcessTimeout("start timed out")
            if self.fail == "start-interrupt":
                raise KeyboardInterrupt()
            if self.fail in ("start", "start-delete"):
                raise driver.DriverError("start failed")
            (home / instance / "cidata.iso").write_bytes(b"synthetic ISO")
            pin = ("lima-" + instance + " " + public_key(7) + "\n").encode()
            (home / instance / "ssh.known_hosts").write_bytes(pin)
            (state / "known_hosts").write_bytes(pin)
            (state / "verified").write_bytes(b"verified\n")
            if self.fail == "corrupt-final":
                (home / instance / "ssh.known_hosts").write_bytes(
                    ("lima-" + instance + " " + public_key(8) + "\n").encode())
            if self.fail != "no-final":
                (state / "final").write_bytes(b"final\n")
            (state / "iso.sha256").write_text(lima_seed.digest(home / instance / "cidata.iso"))
            self.statuses[instance] = "Running"
            return b""
        if args[1] == "stop":
            if self.fail == "stop-timeout":
                raise driver.ProcessTimeout("stop timed out")
            if self.fail == "stop":
                raise driver.DriverError("stop failed")
            self.statuses[args[-1]] = "Stopped"
            if self.fail == "stop-then-interrupt":
                self.fail = "start-interrupt"
            return b""
        if args[:2] == ["/usr/bin/qemu-img", "convert"]:
            shutil.copyfile(args[-2], args[-1])
            return b""
        if args[:2] == ["/bin/cp", "-c"]:
            shutil.copyfile(args[2], args[3])
            if self.fail == "cp-timeout":
                raise driver.ProcessTimeout("cp timed out")
            if self.fail == "cp-interrupt":
                raise KeyboardInterrupt()
            if self.fail == "cp":
                raise driver.DriverError("cp failed")
            return b""
        if args[1] == "delete":
            if self.fail == "delete-timeout":
                raise driver.ProcessTimeout("delete timed out")
            if self.fail in ("delete", "start-delete"):
                raise driver.DriverError("delete failed")
            shutil.rmtree(home / args[-1])
            return b""
        if args[1] == "list":
            names = [entry.name for entry in home.iterdir()
                     if (driver.INSTANCE.fullmatch(entry.name) or entry.name == "r") and entry.is_dir()]
            names += self.foreign
            return b"\n".join(json.dumps({
                "name": name, "dir": str(home / name), "vmType": driver._guest().vm_type,
                "arch": driver._guest().lima_arch,
                "status": self.statuses.get(name, "Running"), "sshLocalPort": 2222, "sshAddress": "127.0.0.1",
            }).encode() for name in names)
        if args[0] == "/usr/bin/ssh":
            if "cloud-init" in args:
                return b'{"status":"done","errors":[],"recoverable_errors":{}}'
            third = 160 + driver.SLOTS.index(home.name)
            ip = "10.0.0.8" if self.bad_ip else "192.168.{}.8".format(third)
            if self.leases is not None:
                instance = next(arg for arg in args if arg.startswith("HostKeyAlias=lima-"))[18:]
                ip = "192.168.{}.{}".format(third, self.leases.setdefault(instance, 10 + len(self.leases)))
            return json.dumps([{"addr_info": [{"local": ip, "scope": "global"}]}]).encode()
        raise AssertionError("Unexpected fake process")


class FakeEnrollment:
    port = 2345

    def __init__(self, state, instance):
        self.state = state

    def close(self):
        pass


class LimaDriverTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[3] / ".local" / "artifacts"
        root.mkdir(parents=True, exist_ok=True)
        cls.scratch = root / ("lima487-tests-" + secrets.token_hex(6))
        cls.scratch.mkdir(mode=0o700)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.scratch)

    def setUp(self):
        # A short path is unnecessary for these mocked runs; patch only the socket check.
        self.root = self.scratch / secrets.token_hex(6)
        (self.root / ".git").mkdir(parents=True)
        (self.root / ".local" / "artifacts").mkdir(parents=True)
        self.runner = FakeRunner()
        self.stack = context = contextlib_stack()
        context.enter_context(mock.patch.object(driver.platform, "system", return_value="Darwin"))
        context.enter_context(mock.patch.object(driver.platform, "machine", return_value="arm64"))
        context.enter_context(mock.patch.object(driver.platform, "mac_ver", return_value=("13.0", ("", "", ""), "")))
        context.enter_context(mock.patch.object(driver, "_host_tools_available", return_value=True))
        context.enter_context(mock.patch.object(driver.shutil, "disk_usage", return_value=mock.Mock(free=100 * driver.GIB)))
        context.enter_context(mock.patch.object(driver, "check_socket_paths"))
        context.enter_context(mock.patch.object(driver.host_platform, "PLATFORMS", SYNTHETIC_GUEST_PLATFORMS))
        self.fetches = []
        context.enter_context(mock.patch.object(
            driver.image_cache, "_https_fetch", side_effect=lambda url: self.fetches.append(url) or io.BytesIO(SYNTHETIC_IMAGE)))
        self.addCleanup(context.close)

    def new(self):
        return driver.LimaRun.new(self.root, runner=self.runner, limactl="/fake/limactl", enroller_factory=FakeEnrollment)

    def harness_context(self, slot="7"):
        artifacts = self.root / ".local" / "artifacts"
        home = artifacts / slot
        home.mkdir(mode=0o700)
        run_dir = artifacts / "vps-sim" / "abc123"
        run_dir.mkdir(parents=True, mode=0o700)
        info = home.stat()
        home_record = {"path": str(home), "dev": info.st_dev, "ino": info.st_ino}
        manifest = {"schema": 1, "run_id": "abc123", "checkout": str(self.root),
                    "network": "n", "lima_home": home_record, "limactl": "/fake/limactl",
                    "resources": [dict(home_record, kind="directory", role="lima-home", state="present")]}
        (run_dir / "manifest.json").write_text(json.dumps(manifest))
        (run_dir / "manifest.json").chmod(0o600)
        records = []

        def record(resource):
            if resource["kind"] == "lima-network":
                self.assertFalse(any(args[1:3] == ["network", "create"] for args, _ in self.runner.calls))
            elif resource["kind"] == "lima-instance":
                self.assertFalse(any(args[1:2] == ["create"] and resource["name"] in args
                                     for args, _ in self.runner.calls))
            records.append(resource)

        context = RunContext(
            run_id="abc123", checkout=str(self.root), run_dir=str(run_dir), lima_home=str(home), network="n",
            env={"LIMA_HOME": str(home), "PATH": "/opt/openssl/bin:/usr/bin:/bin",
                 "SSH_AUTH_SOCK": "/unwanted-agent"},
            python=sys.executable, log=lambda _: None, record=record,
        )
        return context, records

    def test_create_inspect_delete_and_owned_cleanup(self):
        run = self.new()
        raw = b"#!/bin/sh\nexit 0\n"
        info = run.create("seed-1", user_data=raw, ssh_public_keys=[public_key(9)])
        self.assertEqual(info["name"], "seed-1")
        self.assertTrue(info["ipv4"].startswith("192.168."))
        state = run.home / ".s" / info["id"]
        self.assertTrue((state / "user-data").read_bytes() == raw)
        self.assertEqual(run.inspect(info["id"])["ipv4"], info["ipv4"])
        for args, env in self.runner.calls:
            self.assertFalse(raw.decode() in " ".join(args))
            self.assertFalse(raw.decode() in " ".join(env.values()))
            if "LIMA_HOME" in env:
                if Path(env["LIMA_HOME"]).name.startswith(".lima-version-"):
                    self.assertEqual(Path(env["LIMA_HOME"]).parent, run.home.parent)
                else:
                    self.assertEqual(env["LIMA_HOME"], str(run.home))
                self.assertNotIn("SSH_AUTH_SOCK", env)
        run.delete(info["id"])
        self.assertFalse(state.exists())
        home = run.home
        run.close()
        self.assertFalse(home.exists())

    def test_runs_share_the_verified_image_cache_but_not_instance_state(self):
        self.runner.leases = {}
        first = self.new()
        a = first.create("seed-1")
        b = first.create("seed-2")
        self.assertEqual([t["image"] for t in first.timings], ["miss", "run"])
        config = json.loads((first.home / ".s" / a["id"] / "lima.yaml").read_text())
        local = first.home / "_images" / ("sha256-" + SYNTHETIC_IMAGE_SHA256 + ".img")
        self.assertEqual(config["images"], [{"location": str(local), "arch": "aarch64",
                                             "digest": "sha256:" + SYNTHETIC_IMAGE_SHA256}])
        self.assertEqual(local.read_bytes(), SYNTHETIC_IMAGE)
        self.assertIn(["/bin/cp", "-c"], [args[:2] for args, _ in self.runner.calls])
        second = self.new()
        second.create("seed-1")
        self.assertEqual([t["image"] for t in second.timings], ["hit"])
        self.assertEqual(len(self.fetches), 1)
        cache = self.root / ".local" / "artifacts" / "vps-sim-cache"
        for run, ids in ((first, (a["id"], b["id"])), (second, ())):
            for server in ids:
                run.delete(server)
            home = run.home
            run.close()
            self.assertFalse(home.exists())
            self.assertEqual((cache / ("sha256-" + SYNTHETIC_IMAGE_SHA256 + ".img")).read_bytes(), SYNTHETIC_IMAGE)

    def test_unverifiable_cached_image_fails_create_before_lima(self):
        run = self.new()
        with mock.patch.object(driver.image_cache, "_https_fetch", return_value=io.BytesIO(b"tampered")):
            with self.assertRaisesRegex(driver.DriverError, "pinned base image is unavailable"):
                run.create("seed-1")
        self.assertFalse(any(args[1:2] == ["create"] for args, _ in self.runner.calls))
        self.assertEqual(list((self.root / ".local" / "artifacts" / "vps-sim-cache").glob("sha256-*")), [])
        run.close()

    def test_test_resolver_applies_only_to_later_vms_and_stays_in_run_subnet(self):
        run = self.new()
        first = run.create("before", ssh_public_keys=[public_key(9)])
        self.assertFalse((run.home / ".s" / first["id"] / "resolver.json").exists())
        run.delete(first["id"])
        with self.assertRaises(driver.DriverError):
            run.set_test_resolver("10.0.0.5", "vps-sim.example.com")
        with self.assertRaises(driver.DriverError):
            run.set_test_resolver(str(run.subnet.network_address + 5), "bad domain")
        run.set_test_resolver(str(run.subnet.network_address + 5), "vps-sim.example.com")
        second = run.create("after", ssh_public_keys=[public_key(9)])
        self.assertEqual({"address": str(run.subnet.network_address + 5), "domain": "vps-sim.example.com"},
                         json.loads((run.home / ".s" / second["id"] / "resolver.json").read_text()))
        run.set_test_resolver(None, None)
        self.assertIsNone(run.test_resolver)

    def test_test_ca_applies_only_to_later_vms_and_refuses_non_certificates(self):
        run = self.new()
        first = run.create("before", ssh_public_keys=[public_key(9)])
        self.assertFalse((run.home / ".s" / first["id"] / "test-ca.pem").exists())
        run.delete(first["id"])
        for bad in (b"not a cert", "text", TEST_CA_PEM + TEST_CA_PEM, TEST_CA_PEM.replace(b"MIIB", b"M'I;"),
                    MALFORMED_CA_PEM, TEST_CA_PEM.replace(b"MIIBvTCC", b"MIIBvTCD")):
            with self.subTest(bad=bad[:12]), self.assertRaises(lima_seed.SeedError):
                run.set_test_ca(bad)
        self.assertIsNone(run.test_ca)
        run.set_test_ca(TEST_CA_PEM)
        second = run.create("after", ssh_public_keys=[public_key(9)])
        self.assertEqual(TEST_CA_PEM, (run.home / ".s" / second["id"] / "test-ca.pem").read_bytes())
        run.set_test_ca(None)
        self.assertIsNone(run.test_ca)

    def test_unsafe_names_and_unsupported_features_do_not_mutate(self):
        run = self.new()
        calls = len(self.runner.calls)
        for name in ("../escape", "-x", "default/../a", "UPPER", ""):
            with self.subTest(name=name), self.assertRaises(driver.DriverError):
                run.create(name)
        for feature in ({"snapshot": "123"}, {"volumes": []}, {"retained_ip": "x"}):
            with self.subTest(feature=feature), self.assertRaises(driver.UnsupportedFeature):
                run.create("safe", **feature)
        with self.assertRaises(driver.UnsupportedFeature):
            run.create("safe", user_data="Content-Type: multipart/mixed")
        self.assertEqual(len(self.runner.calls), calls)
        run.close()

    def test_foreign_instance_and_run_ownership_refuse_destructive_operations(self):
        run = self.new()
        info = run.create("safe", ssh_public_keys=[public_key(9)])
        calls = len(self.runner.calls)
        for instance in ("../x", "default", "z0000"):
            with self.subTest(instance=instance), self.assertRaises(driver.OwnershipError):
                run.delete(instance)
        self.assertEqual(len(self.runner.calls), calls)
        self.runner.foreign.append("foreign")
        with self.assertRaises(driver.OwnershipError):
            run.close()
        self.assertTrue((run.home / info["id"]).is_dir())
        self.runner.foreign.clear()
        owner = run.home / ".owner.json"
        original = owner.read_bytes()
        owner.write_text('{"run_id":"foreign"}')
        with self.assertRaises(driver.OwnershipError):
            run.delete(info["id"])
        owner.write_bytes(original)
        run.close()

    def test_symlinked_ownership_metadata_is_not_followed(self):
        run = self.new()
        owner = run.home / ".owner.json"
        backup = run.home / ".owner-backup"
        owner.rename(backup)
        owner.symlink_to(backup)
        with self.assertRaises(driver.OwnershipError):
            run.close()
        self.assertTrue(backup.exists())
        owner.unlink()
        backup.rename(owner)
        run.close()

    def test_failed_create_cleans_only_recorded_instance(self):
        run = self.new()
        self.runner.fail = "create"
        with self.assertRaisesRegex(driver.DriverError, "owned instance was removed"):
            run.create("safe", user_data="#cloud-config\nruncmd: []\n")
        self.assertEqual(list((run.home / ".s").iterdir()), [])
        deletions = [args[-1] for args, _ in self.runner.calls if args[1:3] == ["delete", "--force"]]
        self.assertEqual(len(deletions), 1)
        self.assertRegex(deletions[0], r"^[a-z][0-9a-f]{4}$")
        self.runner.fail = None
        run.close()

    def test_failed_delete_preserves_ownership_for_reconciliation(self):
        run = self.new()
        info = run.create("safe")
        self.runner.fail = "delete"
        with self.assertRaises(driver.DriverError):
            run.delete(info["id"])
        self.assertTrue((run.home / ".s" / info["id"] / "instance.json").exists())
        self.assertTrue((run.home / info["id"]).exists())
        self.runner.fail = None
        run.close()

    def test_wrong_address_is_not_returned_and_owned_vm_is_cleaned(self):
        run = self.new()
        self.runner.bad_ip = True
        with self.assertRaises(driver.DriverError):
            run.create("safe")
        self.assertEqual(list((run.home / ".s").iterdir()), [])
        run.close()

    def test_live_owned_pid_blocks_cleanup_without_killing_it(self):
        run = self.new()
        network = run.home / "_networks" / run.network
        network.mkdir(parents=True)
        pidfile = network / ("usernet_" + run.network + ".pid")
        pidfile.write_text(str(os.getpid()))
        with self.assertRaises(driver.CleanupRequired):
            run.close()
        self.assertTrue(run.home.exists())
        self.assertFalse(any(args[1:3] == ["network", "delete"] for args, _ in self.runner.calls))
        pidfile.unlink()
        run.close()

    def test_network_still_listed_after_delete_preserves_the_run(self):
        run = self.new()
        self.runner.fail = "network-retained"
        with self.assertRaises(driver.CleanupRequired):
            run.close()
        self.assertTrue(run.home.exists())
        self.runner.fail = None
        run.close()

    def test_virtualization_is_checked_before_home_creation(self):
        artifacts = self.root / ".local" / "artifacts"
        with mock.patch.object(driver.platform, "mac_ver", return_value=("12.7", ("", "", ""), "")):
            with self.assertRaises(driver.UnsupportedFeature):
                self.new()
        self.assertEqual(list(artifacts.iterdir()), [])
        self.runner.fail = "no-hypervisor"
        with self.assertRaises(driver.UnsupportedFeature):
            self.new()
        self.assertEqual(list(artifacts.iterdir()), [])

    def test_git_ignore_and_disk_are_checked_before_home_creation(self):
        self.runner.fail = "ignore"
        with self.assertRaises(driver.DriverError):
            self.new()
        self.assertEqual(list((self.root / ".local" / "artifacts").iterdir()), [])
        self.runner.fail = None
        with mock.patch.object(driver.shutil, "disk_usage", return_value=mock.Mock(free=12 * driver.GIB)):
            with self.assertRaises(driver.DriverError):
                self.new()
        self.assertEqual(list((self.root / ".local" / "artifacts").iterdir()), [])

    def test_version_preflight_has_an_isolated_home(self):
        run = self.new()
        version_env = next(env for args, env in self.runner.calls if args[-1:] == ["--version"])
        self.assertEqual(version_env["HOME"], str(self.root / ".local" / "artifacts"))
        self.assertEqual(Path(version_env["LIMA_HOME"]).parent, self.root / ".local" / "artifacts")
        self.assertNotEqual(version_env["LIMA_HOME"], str(Path.home() / ".lima"))
        run.close()

    def test_lima_start_uses_private_wrapper_for_version_and_hostagent_ssh(self):
        run = self.new()
        run.create("safe")
        env = next(env for args, env in self.runner.calls if args[1] == "start")
        self.assertEqual(env["PATH"].split(os.pathsep)[0], str(run.home / "_bin"))
        self.assertEqual(env["SSH"], str(run.home / "_bin" / "ssh"))
        self.assertTrue(os.access(run.home / "_bin" / "ssh", os.X_OK))
        self.assertIn(" -B ", (run.home / "_bin" / "ssh").read_text())
        run.close()

    def test_missing_or_unverifiable_final_report_on_create_keeps_the_vm(self):
        for corrupt in (False, True):
            with self.subTest(corrupt=corrupt):
                run = self.new()
                adapter = driver.LimaVmDriver(run)
                request = vm_contract.VmCreateRequest(
                    8, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
                )
                self.runner.calls.clear()
                self.runner.fail = "corrupt-final" if corrupt else "no-final"
                with mock.patch.object(driver, "FINAL_ENROLLMENT_TIMEOUT", 0.2):
                    with self.assertRaises(vm_contract.DriverError) as error:
                        adapter.create(request)
                self.assertEqual("create_unresolved", error.exception.code)
                self.assertTrue(error.exception.outcome_unknown)
                self.assertFalse(any(args[1:3] == ["delete", "--force"] for args, _ in self.runner.calls))
                state, = (run.home / ".s").iterdir()
                self.assertEqual("starting", json.loads((state / "instance.json").read_text())["phase"])
                self.assertTrue((run.home / state.name).is_dir())
                self.runner.fail = None
                with self.assertRaises(driver.CleanupRequired):
                    run.delete(state.name)
                with self.assertRaises(driver.CleanupRequired):
                    run.close()
                self.reconcile_safely(run, adapter, 8)
                adapter.delete(8)
                run.close()

    def test_validation_restart_uses_graceful_stop(self):
        run = self.new()
        instance = run.create("safe")["id"]
        run.restart_for_validation(instance)
        stop = next(args for args, _ in self.runner.calls if args[1] == "stop")
        self.assertEqual(stop[1:], ["stop", instance])
        run.close()

    def test_harness_factory_records_network_and_instance_before_creation(self):
        context, records = self.harness_context()
        adapter = driver.create_run_driver(
            context, runner=self.runner, enroller_factory=FakeEnrollment,
        )
        request = vm_contract.VmCreateRequest(
            7, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        info = adapter.create(request)
        self.assertEqual(info, adapter.inspect(7))
        self.assertEqual([item["kind"] for item in records], ["lima-network", "lima-instance"])
        self.assertEqual(records[0]["name"], "n")
        self.assertRegex(records[1]["name"], r"^n[0-9a-f]{4}$")
        for args, env in self.runner.calls:
            if env.get("LIMA_HOME") == context.lima_home:
                self.assertNotIn("SSH_AUTH_SOCK", env)
                self.assertIn("/opt/openssl/bin", env["PATH"])
        adapter.delete(7)
        with self.assertRaises(driver.UnsupportedFeature):
            adapter.run.close()
        self.assertTrue(Path(context.lima_home).exists())

    def test_harness_factory_refuses_foreign_home_before_recording(self):
        context, records = self.harness_context()
        (Path(context.lima_home) / "foreign").mkdir()
        with self.assertRaises(RunError):
            driver.create_run_driver(context, runner=self.runner, enroller_factory=FakeEnrollment)
        self.assertEqual(records, [])
        self.assertTrue((Path(context.lima_home) / "foreign").exists())

    def test_harness_factory_checks_virtualization_before_recording(self):
        context, records = self.harness_context()
        self.runner.fail = "no-hypervisor"
        with self.assertRaises(RunError):
            driver.create_run_driver(context, runner=self.runner, enroller_factory=FakeEnrollment)
        self.assertEqual(records, [])
        self.assertEqual(list(Path(context.lima_home).iterdir()), [])

    def test_harness_network_failure_remains_recorded_for_teardown(self):
        context, records = self.harness_context()
        self.runner.fail = "network"
        with self.assertRaises(RunError):
            driver.create_run_driver(context, runner=self.runner, enroller_factory=FakeEnrollment)
        self.assertEqual(records, [{"kind": "lima-network", "name": "n"}])
        self.assertTrue(Path(context.lima_home).exists())

    def test_network_timeout_preserves_the_isolated_home(self):
        self.runner.fail = "network-timeout"
        with self.assertRaises(driver.CleanupRequired):
            self.new()
        home, = (self.root / ".local" / "artifacts").iterdir()
        owner = json.loads((home / ".owner.json").read_text())
        self.runner.fail = None
        recovered = driver.LimaRun.resume(self.root, home.name, owner["run_id"], runner=self.runner,
                                          limactl="/fake/limactl", enroller_factory=FakeEnrollment)
        with self.assertRaises(driver.CleanupRequired):
            recovered.close()
        (home / ".operation.json").unlink()
        recovered.close()

    def test_interrupted_setup_reports_and_preserves_the_isolated_home(self):
        self.runner.fail = "network-interrupted"
        with self.assertRaises(driver.CleanupRequired) as error:
            self.new()
        home, = (self.root / ".local" / "artifacts").iterdir()
        self.assertIn(str(home), str(error.exception))
        owner = json.loads((home / ".owner.json").read_text())
        self.runner.fail = None
        recovered = driver.LimaRun.resume(self.root, home.name, owner["run_id"], runner=self.runner,
                                          limactl="/fake/limactl", enroller_factory=FakeEnrollment)
        with self.assertRaises(driver.CleanupRequired):
            recovered.close()
        (home / ".operation.json").unlink()
        recovered.close()

    def test_setup_failure_does_not_remove_a_replaced_home(self):
        self.runner.fail = "network-replaced-home"
        with self.assertRaises(driver.CleanupRequired):
            self.new()
        artifacts = self.root / ".local" / "artifacts"
        original, = artifacts.glob("*-old")
        replacement = artifacts / original.name[:-4]
        self.assertEqual("do not remove", (replacement / "foreign").read_text())
        (replacement / "foreign").unlink()
        replacement.rmdir()
        original.rename(replacement)
        owner = json.loads((replacement / ".owner.json").read_text())
        self.runner.fail = None
        recovered = driver.LimaRun.resume(self.root, replacement.name, owner["run_id"], runner=self.runner,
                                          limactl="/fake/limactl", enroller_factory=FakeEnrollment)
        (replacement / ".operation.json").unlink()
        recovered.close()

    def test_invalid_key_or_resource_is_rejected(self):
        run = self.new()
        rsa_prefix = b"\0\0\0\x07ssh-rsa"
        truncated_rsa = "ssh-rsa " + base64.b64encode(rsa_prefix + b"\0").decode()
        for key in ("ssh-ed25519 invalid", public_key(1) + "\ncommand", truncated_rsa):
            with self.subTest(key=key[:12]), self.assertRaises(driver.DriverError):
                run.create("safe", ssh_public_keys=[key])
        tabbed_key = public_key(2).replace(" ", "\t", 1)
        self.assertEqual([tabbed_key], driver._public_keys([tabbed_key]))
        for values in ({"cpus": 0}, {"memory_mib": 9000}, {"disk_gib": 41}, {"cpus": True}):
            with self.subTest(values=values), self.assertRaises(driver.DriverError):
                run.create("safe", **values)
        run.close()

    def test_emulator_contract_create_resume_inspect_and_idempotent_delete(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            37, "seed-37", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40,
            (public_key(9),), "#!/bin/sh\nexit 0\n",
        )
        info = adapter.create(request)
        self.assertEqual(info, adapter.inspect(37))
        self.assertEqual("running", info.status)
        resumed = driver.LimaRun.resume(
            self.root, run.home.name, run.run_id, runner=self.runner, limactl="/fake/limactl",
            enroller_factory=FakeEnrollment,
        )
        recovered = driver.LimaVmDriver(resumed)
        self.assertEqual(info, recovered.inspect(37))
        instance = next(iter((run.home / ".s").iterdir())).name
        self.runner.statuses[instance] = "Stopped"
        self.assertEqual(vm_contract.VmInfo(37, "off", None), recovered.inspect(37))
        recovered.delete(37)
        recovered.delete(37)
        self.assertIsNone(recovered.inspect(37))
        resumed.close()

    def test_emulator_integration_uses_actual_driver_contract(self):
        run = self.new()
        simulator = HetznerSimulator(driver.LimaVmDriver(run), create_runner=lambda job: job())
        key = simulator.create_key({"name": "synthetic", "public_key": public_key(9)})["ssh_key"]
        response = simulator.create_server({
            "name": "contract-check", "location": "fsn1", "server_type": "cax11", "image": 1002,
            "ssh_keys": [key["id"]], "user_data": "#cloud-config\nruncmd: []\n",
        })
        self.assertEqual("initializing", response["server"]["status"])
        server = simulator.get_server(response["server"]["id"])["server"]
        self.assertEqual("success", simulator.get_action(response["action"]["id"])["action"]["status"])
        self.assertEqual("running", server["status"])
        self.assertTrue(server["public_net"]["ipv4"]["ip"].startswith("192.168."))
        self.assertEqual(server["id"], simulator.get_server(server["id"])["server"]["id"])
        simulator.delete_server(server["id"])
        self.assertIsNone(simulator.driver.inspect(server["id"]))
        run.close()

    def test_emulator_reads_and_unrelated_servers_stay_responsive_while_a_vm_boots(self):
        run = self.new()
        self.runner.leases = {}
        simulator = HetznerSimulator(driver.LimaVmDriver(run))
        create = {"name": "first", "location": "fsn1", "server_type": "cax11", "image": 1002}
        first = simulator.create_server(dict(create))
        simulator.wait_for_creates(10)
        first_id = first["server"]["id"]
        first_ip = simulator.get_server(first_id)["server"]["public_net"]["ipv4"]["ip"]
        booting, release = threading.Event(), threading.Event()
        real_run = self.runner.run

        def gated(argv, **kwargs):
            if [str(arg) for arg in argv[1:2]] == ["start"]:
                booting.set()
                self.assertTrue(release.wait(10))
            return real_run(argv, **kwargs)

        self.runner.run = gated
        second = simulator.create_server(dict(create, name="second"))
        self.assertTrue(booting.wait(10))
        ssh_before = sum(1 for args, _ in self.runner.calls if args[0] == "/usr/bin/ssh")

        def within(function, seconds=5):
            box = []
            worker = threading.Thread(target=lambda: box.append(function()))
            worker.start()
            worker.join(seconds)
            self.assertFalse(worker.is_alive(), "API read blocked behind the VM boot")
            return box[0]

        # The boot holds the run lock; reads take neither it nor the API lock across driver calls.
        listed = {item["id"]: item for item in within(lambda: simulator.list_servers({}))["servers"]}
        self.assertEqual(("running", first_ip), (listed[first_id]["status"],
                                                 listed[first_id]["public_net"]["ipv4"]["ip"]))
        self.assertEqual("initializing", listed[second["server"]["id"]]["status"])
        self.assertEqual("running", within(lambda: simulator.get_server(first_id))["server"]["status"])
        self.assertEqual("running", within(lambda: simulator.get_action(second["action"]["id"]))["action"]["status"])
        self.assertEqual(vm_contract.VmInfo(second["server"]["id"], "initializing", None),
                         within(lambda: simulator.driver.inspect(second["server"]["id"])))
        self.assertIsNone(within(lambda: simulator.driver.inspect(99)))
        # No SSH into the booting guest: only the running first VM was inspected.
        booting_instance = "HostKeyAlias=lima-" + json.loads(next(
            path for path in (run.home / ".s").glob("*/instance.json")
            if json.loads(path.read_text())["server_id"] == second["server"]["id"]).read_text())["instance"]
        self.assertFalse(any(booting_instance in args for args, _ in self.runner.calls[ssh_before:]))

        # Mutations stay serialized: deleting the first VM waits for the boot, visibly `deleting`.
        deleted = []
        deleter = threading.Thread(target=lambda: deleted.append(simulator.delete_server(first_id)))
        deleter.start()
        for _ in range(100):
            if within(lambda: simulator.get_server(first_id))["server"]["status"] == "deleting":
                break
            time.sleep(0.01)
        self.assertEqual("deleting", simulator.get_server(first_id)["server"]["status"])
        with self.assertRaises(ApiError) as locked:
            simulator.server_action(first_id, "poweroff", None)
        self.assertEqual(423, locked.exception.status)
        self.assertTrue(deleter.is_alive())
        release.set()
        deleter.join(10)
        simulator.wait_for_creates(10)
        self.assertEqual("success", deleted[0]["action"]["status"])
        self.assertEqual("success", simulator.get_action(second["action"]["id"])["action"]["status"])
        self.assertEqual([second["server"]["id"]], [item["id"] for item in simulator.list_servers({})["servers"]])

        # Without an in-process holder, a leftover journal is still an unresolved outcome.
        marker = run.home / ".operation.json"
        marker.write_text("{}")
        marker.chmod(0o600)
        with self.assertRaises(vm_contract.DriverError) as unresolved:
            simulator.driver.inspect(second["server"]["id"])
        self.assertTrue(unresolved.exception.outcome_unknown)
        marker.unlink()
        simulator.delete_server(second["server"]["id"])
        run.close()

    def test_tampered_or_foreign_state_fails_closed_while_another_vm_boots(self):
        run = self.new()
        self.runner.leases = {}
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            1, "first", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (public_key(9),), None)
        adapter.create(request)
        first_meta = next((run.home / ".s").iterdir()) / "instance.json"
        booting, release = threading.Event(), threading.Event()
        real_run = self.runner.run

        def gated(argv, **kwargs):
            if [str(arg) for arg in argv[1:2]] == ["start"]:
                booting.set()
                self.assertTrue(release.wait(10))
            return real_run(argv, **kwargs)

        self.runner.run = gated
        self.addCleanup(release.set)
        creator = threading.Thread(target=lambda: adapter.create(replace(request, server_id=2, name="second")))
        creator.start()
        self.assertTrue(booting.wait(10))
        self.assertEqual(vm_contract.VmInfo(2, "initializing", None), adapter.inspect(2))

        def fails_closed(server_id):
            with self.assertRaises(vm_contract.DriverError) as caught:
                adapter.inspect(server_id)
            self.assertEqual(("inspect_failed", True), (caught.exception.code, caught.exception.outcome_unknown))

        original = first_meta.read_bytes()
        meta = json.loads(original)
        first_meta.write_text(json.dumps(dict(meta, run_id="other-run")))
        fails_closed(1)
        fails_closed(2)
        first_meta.write_bytes(original)
        self.assertEqual("running", adapter.inspect(1).status)
        # A malformed entry nobody in this process is writing is not an in-flight allocation.
        stray = run.home / ".s" / (run.network + "ffff")
        stray.mkdir(mode=0o700)
        (stray / "instance.json").write_text("{")
        fails_closed(1)
        fails_closed(3)
        stray.joinpath("instance.json").unlink()
        stray.rmdir()
        release.set()
        creator.join(10)
        self.assertEqual("running", adapter.inspect(2).status)
        run.close()

    def test_only_this_process_in_flight_allocation_may_be_unreadable(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        name = run.network + "abcd"
        state = run.home / ".s" / name
        state.mkdir(mode=0o700)
        (state / "instance.json").write_text('{"version": 1, "run_')
        run._transient[name] = (5, "initializing")
        self.assertEqual(vm_contract.VmInfo(5, "initializing", None), adapter.inspect(5))
        self.assertIsNone(adapter.inspect(6))
        run._transient[name] = (5, None)  # Being removed after its VM was deleted.
        self.assertIsNone(adapter.inspect(5))
        del run._transient[name]
        with self.assertRaises(vm_contract.DriverError):
            adapter.inspect(5)
        with self.assertRaises(vm_contract.DriverError):
            adapter.inspect(6)

    def test_emulator_sleep_and_wake_stop_snapshot_and_restore_on_the_retained_address(self):
        run = self.new()
        self.runner.leases = {}
        simulator = HetznerSimulator(driver.LimaVmDriver(run), create_runner=lambda job: job())
        create = {"name": "sleeper", "location": "fsn1", "server_type": "cax11", "image": 1002}
        server = simulator.create_server(dict(create))["server"]
        simulator.create_server(dict(create, name="neighbour"))
        address = simulator.get_server(server["id"])["server"]["public_net"]["ipv4"]
        instance = json.loads(next(path for path in (run.home / ".s").glob("*/instance.json")
                                   if json.loads(path.read_text())["server_id"] == server["id"]).read_text())
        (run.home / instance["instance"] / "disk").write_bytes(b"slept root disk")

        def act(command, payload=None):
            action = simulator.server_action(server["id"], command, payload)
            return simulator.get_action(action["action"]["id"])["action"], action

        self.assertEqual("success", act("poweroff")[0]["status"])
        self.assertIn(["/fake/limactl", "stop", "--force", instance["instance"]],
                      [call for call, _ in self.runner.calls])
        self.assertEqual(("off", address["ip"]), (simulator.get_server(server["id"])["server"]["status"],
                                                   simulator.get_primary_ip(address["id"])["primary_ip"]["ip"]))
        settled, created = act("create_image", {"type": "snapshot", "labels": {"env": "e1"}})
        image_id = created["image"]["id"]
        self.assertEqual("success", settled["status"])
        self.assertEqual(b"slept root disk", (run.home / "_snapshots" / "{}.raw".format(image_id)).read_bytes())
        self.assertEqual("available", simulator.get_image(image_id)["image"]["status"])
        self.assertEqual("success", act("poweron")[0]["status"])
        self.assertEqual("running", simulator.get_server(server["id"])["server"]["status"])
        # Hetzner snapshots a running server too (crash-consistent); the clone leaves it running.
        live, live_image = act("create_image", {"type": "snapshot"})
        self.assertEqual("success", live["status"])
        self.assertEqual(b"slept root disk",
                         (run.home / "_snapshots" / "{}.raw".format(live_image["image"]["id"])).read_bytes())
        self.assertEqual("running", simulator.get_server(server["id"])["server"]["status"])
        simulator.delete_image(live_image["image"]["id"])
        self.assertEqual("success", act("reboot")[0]["status"])
        self.assertEqual("success", act("shutdown")[0]["status"])

        simulator.update_primary_ip(address["id"], {"auto_delete": False})
        simulator.delete_server(server["id"])
        self.assertTrue((run.home / "_addresses" / (address["ip"] + ".json")).is_file())
        restored = simulator.create_server(dict(
            create, name="sleeper-wake", image=str(image_id),
            public_net={"enable_ipv4": True, "enable_ipv6": False, "ipv4": address["id"]}))["server"]
        restored = simulator.get_server(restored["id"])["server"]
        self.assertEqual(("running", address["ip"]), (restored["status"], restored["public_net"]["ipv4"]["ip"]))
        wake = json.loads(next(path for path in (run.home / ".s").glob("*/instance.json")
                               if json.loads(path.read_text())["server_id"] == restored["id"]).read_text())
        self.assertEqual(instance["instance"], wake["instance"])
        self.assertEqual(b"slept root disk", (run.home / wake["instance"] / "disk").read_bytes())

        simulator.delete_image(image_id)
        self.assertFalse(any((run.home / "_snapshots").iterdir()))
        simulator.delete_server(restored["id"])
        simulator.delete_primary_ip(address["id"])
        self.assertFalse((run.home / "_addresses" / (address["ip"] + ".json")).exists())
        simulator.delete_server(2)
        run.close()

    def test_lifecycle_refuses_foreign_snapshots_and_unheld_addresses(self):
        run = self.new()
        self.runner.leases = {}
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            5, "five", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (public_key(9),), None)
        self.assertEqual("running", adapter.create(request).status)
        calls = len(self.runner.calls)
        for change, code in (({"snapshot_id": 9}, "snapshot_unavailable"),
                             ({"ipv4": "192.168.1.9"}, "address_unavailable"),
                             ({"ipv4": str(run.subnet.network_address + 77)}, "address_unavailable")):
            with self.subTest(change=change), self.assertRaises(vm_contract.DriverError) as raised:
                adapter.create(replace(request, server_id=6, **change))
            self.assertEqual(code, raised.exception.code)
        held = adapter.inspect(5).ipv4
        with self.assertRaises(vm_contract.DriverError) as raised:
            adapter.create(replace(request, server_id=6, ipv4=held))
        self.assertEqual("address_unavailable", raised.exception.code)
        with self.assertRaises(vm_contract.DriverError) as raised:
            adapter.release_ipv4(held)
        self.assertEqual("address_in_use", raised.exception.code)
        mutations = [call for call, _ in self.runner.calls[calls:]
                     if call[0] != "/usr/bin/ssh" and call[1] not in ("list",)]
        self.assertEqual([], mutations)
        adapter.delete(5)
        run.close()

    def test_contract_reports_definite_and_ambiguous_create_outcomes(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        self.runner.fail = "create"
        with self.assertRaises(vm_contract.DriverError) as definite:
            adapter.create(request)
        self.assertFalse(definite.exception.outcome_unknown)
        self.assertIsNone(adapter.inspect(4))
        self.runner.fail = "start-delete"
        with self.assertRaises(vm_contract.DriverError) as uncertain:
            adapter.create(request)
        self.assertTrue(uncertain.exception.outcome_unknown)
        self.assertEqual(4, json.loads(next((run.home / ".s").iterdir()).joinpath("instance.json").read_text())["server_id"])
        self.runner.fail = None
        adapter.delete(4)
        self.assertIsNone(adapter.inspect(4))
        run.close()

    def test_create_timeout_preserves_uncertain_state_even_without_a_directory(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        self.runner.fail = "create-fail-absent"
        with self.assertRaises(vm_contract.DriverError) as definite:
            adapter.create(request)
        self.assertFalse(definite.exception.outcome_unknown)
        self.assertIsNone(adapter.inspect(4))

        self.runner.fail = "create-timeout-absent"
        with self.assertRaises(vm_contract.DriverError) as uncertain:
            adapter.create(request)
        self.assertTrue(uncertain.exception.outcome_unknown)
        with self.assertRaises(vm_contract.DriverError):
            adapter.inspect(4)
        with self.assertRaises(vm_contract.DriverError):
            adapter.delete(4)
        state, = (run.home / ".s").iterdir()
        self.assertEqual("creating", json.loads((state / "instance.json").read_text())["phase"])
        self.runner.fail = None
        (run.home / ".operation.json").unlink()
        (run.home / state.name).mkdir()
        adapter.delete(4)
        run.close()

    def test_process_timeout_is_distinct_from_a_completed_failure(self):
        with mock.patch.object(driver.subprocess, "run",
                               side_effect=driver.subprocess.TimeoutExpired("limactl", 1)):
            with self.assertRaises(driver.ProcessTimeout):
                driver.ProcessRunner().run(["/fake/limactl", "create"], env={})

    def test_start_timeout_does_not_delete_a_possibly_running_vm(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        self.runner.fail = "start-timeout"
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.create(request)
        self.assertTrue(error.exception.outcome_unknown)
        self.assertFalse(any(args[1:3] == ["delete", "--force"] for args, _ in self.runner.calls))
        self.runner.fail = None
        self.reconcile_safely(run, adapter, 4)
        adapter.delete(4)
        run.close()

    def test_delete_timeout_blocks_followup_mutations_and_preserves_ownership(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        adapter.create(request)
        instance, = (run.home / ".s").iterdir()
        self.runner.fail = "delete-timeout"
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.delete(4)
        self.assertTrue(error.exception.outcome_unknown)
        self.assertTrue((run.home / ".operation.json").is_file())
        self.assertEqual("deleting", json.loads((instance / "instance.json").read_text())["phase"])
        self.runner.fail = None
        with self.assertRaises(vm_contract.DriverError):
            adapter.inspect(4)
        with self.assertRaises(vm_contract.DriverError):
            adapter.delete(4)
        self.assertTrue((run.home / instance.name).exists())
        # Model a completed manual reconciliation of the timed-out command.
        (run.home / ".operation.json").unlink()
        adapter.delete(4)
        run.close()

    def reconcile_safely(self, run, adapter, server_id):
        """Model an operator who verified the guest settled; only then may cleanup proceed."""
        with self.assertRaises(vm_contract.DriverError) as refused:
            adapter.delete(server_id)
        self.assertTrue(refused.exception.outcome_unknown)
        self.assertFalse(any(args[1:3] == ["delete", "--force"] for args, _ in self.runner.calls))
        marker = run.home / ".operation.json"
        if marker.exists():
            marker.unlink()
        for state in (run.home / ".s").iterdir():
            meta = json.loads((state / "instance.json").read_text())
            meta["phase"] = "running"
            (state / "instance.json").write_text(json.dumps(meta))

    def _powered_server(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        adapter.create(vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None))
        state, = (run.home / ".s").iterdir()
        return run, adapter, state

    def _phase(self, state):
        return json.loads((state / "instance.json").read_text())["phase"]

    def test_unresolved_power_actions_keep_their_journal_and_phase(self):
        for fail, operation, error in (("stop-timeout", "shutdown", vm_contract.DriverError),
                                       ("stop-timeout", "poweroff", vm_contract.DriverError),
                                       ("stop-then-interrupt", "reboot", KeyboardInterrupt)):
            with self.subTest(fail=fail, operation=operation):
                run, adapter, state = self._powered_server()
                self.runner.fail = fail
                with self.assertRaises(error) as raised:
                    adapter.power(4, operation)
                if error is vm_contract.DriverError:
                    self.assertTrue(raised.exception.outcome_unknown)
                self.assertTrue((run.home / ".operation.json").is_file())
                self.assertEqual("powering", self._phase(state))
                self.runner.fail = None
                with self.assertRaises(vm_contract.DriverError):
                    adapter.power(4, "poweron")
                self.runner.calls.clear()
                self.reconcile_safely(run, adapter, 4)
                adapter.delete(4)
                run.close()

    def test_missing_final_report_after_power_start_keeps_the_powering_phase(self):
        for operation in ("poweron", "reboot"):
            with self.subTest(operation=operation):
                run, adapter, state = self._powered_server()
                if operation == "poweron":
                    adapter.power(4, "shutdown")
                self.runner.calls.clear()
                self.runner.fail = "no-final"
                with mock.patch.object(driver, "FINAL_ENROLLMENT_TIMEOUT", 0.2):
                    with self.assertRaises(vm_contract.DriverError) as error:
                        adapter.power(4, operation)
                self.assertTrue(error.exception.outcome_unknown)
                self.assertEqual("powering", self._phase(state))
                self.assertFalse((run.home / ".operation.json").exists())
                self.runner.fail = None
                self.reconcile_safely(run, adapter, 4)
                adapter.delete(4)
                run.close()

    def test_unresolved_final_report_blocks_external_delete_power_and_snapshot(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        simulator = HetznerSimulator(adapter, create_runner=lambda job: job())
        create = {"name": "waking", "location": "fsn1", "server_type": "cax11", "image": 1002}
        settled = simulator.create_server(dict(create, name="settled"))["server"]["id"]
        self.runner.fail = "no-final"
        with mock.patch.object(driver, "FINAL_ENROLLMENT_TIMEOUT", 0.2):
            waking = simulator.create_server(dict(create))["server"]["id"]
            action = simulator.server_action(settled, "reboot", None)["action"]
        self.runner.fail = None
        self.assertEqual("error", simulator.get_action(action["id"])["action"]["status"])
        self.runner.calls.clear()
        for server_id in (waking, settled):
            with self.assertRaises(ApiError) as refused:
                simulator.delete_server(server_id)
            self.assertEqual(503, refused.exception.status)
            self.assertIsNotNone(adapter.inspect(server_id))
        self.assertFalse(any(args[1:3] == ["delete", "--force"] for args, _ in self.runner.calls))
        phases = sorted(json.loads((state / "instance.json").read_text())["phase"]
                        for state in (run.home / ".s").iterdir())
        self.assertEqual(["powering", "starting"], phases)
        for server_id in (waking, settled):
            for operation in ("poweroff", "shutdown", "reboot", "poweron"):
                with self.assertRaises(vm_contract.DriverError) as refused:
                    adapter.power(server_id, operation)
                self.assertTrue(refused.exception.outcome_unknown)
            with self.assertRaises(vm_contract.DriverError) as refused:
                adapter.snapshot_create(server_id, 70 + server_id)
            self.assertTrue(refused.exception.outcome_unknown)
            with self.assertRaises(driver.CleanupRequired):
                run.power(next(i for i, _, m in run._states() if m.get("server_id") == server_id), "poweroff")
        self.assertFalse(any(args[1] in ("stop", "start") or args[0] == "/bin/cp" for args, _ in self.runner.calls))
        self.assertFalse((run.home / "_snapshots").exists() and any((run.home / "_snapshots").iterdir()))
        self.assertEqual(["powering", "starting"], sorted(
            json.loads((state / "instance.json").read_text())["phase"] for state in (run.home / ".s").iterdir()))
        self.reconcile_safely(run, adapter, waking)
        for server_id in (waking, settled):
            simulator.delete_server(server_id)
            self.assertIsNone(adapter.inspect(server_id))
        run.close()

    def test_definite_power_outcomes_restore_the_settled_phase(self):
        run, adapter, state = self._powered_server()
        self.runner.fail = "stop"
        with self.assertRaises(vm_contract.DriverError):
            adapter.power(4, "shutdown")
        self.assertFalse(os.path.lexists(run.home / ".operation.json"))
        self.assertEqual("running", self._phase(state))
        self.runner.fail = None
        self.assertEqual("off", adapter.power(4, "poweroff").status)
        self.assertEqual("running", self._phase(state))
        self.assertEqual("running", adapter.power(4, "poweron").status)
        self.assertEqual("running", self._phase(state))
        self.assertFalse(os.path.lexists(run.home / ".operation.json"))
        adapter.delete(4)
        run.close()

    def test_unresolved_snapshot_clone_keeps_its_journal(self):
        for fail, error in (("cp-timeout", vm_contract.DriverError), ("cp-interrupt", KeyboardInterrupt)):
            with self.subTest(fail=fail):
                run, adapter, state = self._powered_server()
                self.runner.fail = fail
                with self.assertRaises(error) as raised:
                    adapter.snapshot_create(4, 7)
                if error is vm_contract.DriverError:
                    self.assertTrue(raised.exception.outcome_unknown)
                self.assertEqual("snapshot", json.loads((run.home / ".operation.json").read_text())["operation"])
                self.assertTrue((run.home / "_snapshots" / "7.partial").is_file())
                self.assertEqual("running", self._phase(state))
                self.runner.fail = None
                with self.assertRaises(vm_contract.DriverError):
                    adapter.delete(4)
                (run.home / ".operation.json").unlink()
                (run.home / "_snapshots" / "7.partial").unlink()
                adapter.delete(4)
                run.close()

    def test_definite_snapshot_failure_clears_its_journal_and_clone(self):
        run, adapter, _ = self._powered_server()
        self.runner.fail = "cp"
        with self.assertRaises(vm_contract.DriverError) as raised:
            adapter.snapshot_create(4, 7)
        self.assertFalse(raised.exception.outcome_unknown)
        self.assertFalse(os.path.lexists(run.home / ".operation.json"))
        self.assertEqual([], list((run.home / "_snapshots").iterdir()))
        self.runner.fail = None
        self.assertEqual(7, adapter.snapshot_create(4, 7).snapshot_id)
        self.assertFalse(os.path.lexists(run.home / ".operation.json"))
        adapter.snapshot_delete(7)
        adapter.delete(4)
        run.close()

    def test_duplicate_server_id_is_ambiguous_and_keeps_original_vm(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            4, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        original = adapter.create(request)
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.create(request)
        self.assertTrue(error.exception.outcome_unknown)
        self.assertEqual(original, adapter.inspect(4))
        adapter.delete(4)
        run.close()

    def test_contract_rejects_non_arm_without_starting_a_vm(self):
        run = self.new()
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            9, "safe", "cx23", "fsn1", "ubuntu-24.04", "x86", 2, 4096, 40, (), None,
        )
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.create(request)
        self.assertFalse(error.exception.outcome_unknown)
        self.assertIsNone(adapter.inspect(9))
        run.close()

    def test_server_ids_are_scoped_to_run_even_when_identical(self):
        first, second = self.new(), self.new()
        a, b = driver.LimaVmDriver(first), driver.LimaVmDriver(second)
        request = vm_contract.VmCreateRequest(
            1, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        a.create(request)
        b.create(request)
        a.delete(1)
        self.assertIsNone(a.inspect(1))
        self.assertEqual("running", b.inspect(1).status)
        first.close()
        second.close()

    def test_duplicate_guest_ipv4_removes_only_new_instance(self):
        run = self.new()
        first = run.create("first")
        with self.assertRaises(driver.DriverError):
            run.create("second")
        self.assertEqual(first["ipv4"], run.inspect(first["id"])["ipv4"])
        self.assertEqual(1, len(list((run.home / ".s").iterdir())))
        run.close()

    def test_unlisted_foreign_directory_blocks_absence_and_cleanup(self):
        run = self.new()
        foreign = run.home / "unlisted"
        foreign.mkdir()
        with self.assertRaises(vm_contract.DriverError):
            driver.LimaVmDriver(run).inspect(9)
        with self.assertRaises(driver.OwnershipError):
            run.close()
        foreign.rmdir()
        run.close()

    def test_enrollment_cleanup_failure_keeps_vm_for_reconciliation(self):
        class UnclosedEnrollment(FakeEnrollment):
            def close(self):
                raise driver.CleanupRequired("listener did not close")

        run = driver.LimaRun.new(self.root, runner=self.runner, limactl="/fake/limactl",
                                 enroller_factory=UnclosedEnrollment)
        adapter = driver.LimaVmDriver(run)
        request = vm_contract.VmCreateRequest(
            8, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None,
        )
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.create(request)
        self.assertTrue(error.exception.outcome_unknown)
        self.assertEqual(1, len(list((run.home / ".s").iterdir())))
        self.reconcile_safely(run, adapter, 8)
        adapter.delete(8)
        run.close()

    def make_runner(self):
        context, records = self.harness_context()
        context.driver = driver.create_run_driver(context, runner=self.runner, enroller_factory=FakeEnrollment)
        cli = self.root / ".local" / "artifacts" / "selfrun-linux-arm64"
        image = bytearray(64)
        image[:7] = b"\x7fELF\x02\x01\x01"
        image[16:18] = (2).to_bytes(2, "little")
        image[18:20] = (183).to_bytes(2, "little")
        cli.write_bytes(image)
        with mock.patch.object(driver.RunnerVm, "upload", return_value="reviewed-sha256") as upload, \
             mock.patch.object(driver.RunnerVm, "check", return_value="selfrun test"):
            runner = driver.start_runner(context, cli, "http://127.0.0.1:2345/v1/")
        upload.assert_called_once_with(bytes(image), driver.RUNNER_DIR + "/bin/selfrun", mode="0700")
        return context, records, runner

    def test_reserved_runner_is_pinned_and_not_a_provider_vm(self):
        context, records, runner = self.make_runner()
        self.assertIs(context.runner, runner)
        self.assertEqual("r", runner.instance)
        self.assertEqual("reviewed-sha256", runner.cli_sha256)
        self.assertEqual(["n", "r"], [item["name"] for item in records])
        self.assertEqual("running", runner.run.inspect("r")["status"])
        self.assertIsNone(context.driver.inspect(9))
        context.driver.delete(9)
        self.assertTrue((runner.run.home / "r").exists())
        argv = runner.run.ssh_argv("r", user="root", identity=runner.root_key)
        self.assertIn("StrictHostKeyChecking=yes", argv)
        self.assertIn("IdentityAgent=none", argv)
        self.assertIn("ForwardAgent=no", argv)
        self.assertIn("root@127.0.0.1", argv)
        for options in (("-o", "StrictHostKeyChecking=no"), ("-R", "0.0.0.0:1:127.0.0.1:2")):
            with self.subTest(options=options), self.assertRaises(driver.DriverError):
                runner.run.ssh_argv("r", options=options)
        with self.assertRaises(RunError):
            driver.start_runner(context, "unused", "http://127.0.0.1:2345/v1/")

    def test_invalid_cli_and_non_loopback_emulator_do_not_start_runner(self):
        context, records = self.harness_context()
        context.driver = driver.create_run_driver(context, runner=self.runner, enroller_factory=FakeEnrollment)
        cli = self.root / ".local" / "artifacts" / "bad-cli"
        cli.write_bytes(b"not an executable")
        for url in ("http://127.0.0.1:4321/v1/", "http://example.com:4321/v1/"):
            with self.subTest(url=url), self.assertRaises(RunError):
                driver.start_runner(context, cli, url)
        self.assertEqual(["lima-network"], [item["kind"] for item in records])
        self.assertFalse(any(args[0] == "/usr/bin/ssh-keygen" for args, _ in self.runner.calls))

    def test_runner_commands_keep_payloads_off_argv_and_report_exit(self):
        class LocalTransport:
            def __init__(self):
                self.calls = []

            def _ssh(self, instance, command, **kwargs):
                self.calls.append((command, kwargs))
                loader = shlex.split(command[-1])[0]
                result = subprocess.run([sys.executable, "-c", loader], input=kwargs["input_bytes"],
                                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10)
                if result.returncode:
                    raise driver.DriverError("local transport failed")
                return result.stdout

        transport = LocalTransport()
        runner = driver.RunnerVm(transport, "r", "192.168.160.2", "/owned/key")
        secret = "synthetic-approval-secret"
        result = runner.sh("printf %s {}; printf error >&2; exit 7".format(shlex.quote(secret)))
        self.assertEqual(driver.CommandResult(7, secret + "error"), result)
        command, kwargs = transport.calls[-1]
        self.assertNotIn(secret, " ".join(command))
        self.assertIn(secret.encode(), kwargs["input_bytes"])
        self.assertEqual(b"payload", runner.root("cat; exit 5", input_bytes=b"payload", allowed=(5,)))
        with self.assertRaises(driver.DriverError):
            runner.root("printf secret >&2; exit 5")

    def test_runner_upload_checks_paths_mode_and_remote_digest(self):
        runner = driver.RunnerVm(mock.Mock(), "r", "192.168.160.2", "/owned/key")
        data = b"synthetic upload payload"
        digest = hashlib.sha256(data).hexdigest()
        with mock.patch.object(runner, "sh", return_value=driver.CommandResult(0, digest + "  file\n")) as command:
            self.assertEqual(digest, runner.upload(data, driver.RUNNER_DIR + "/bin/selfrun", mode="0700"))
        self.assertEqual(data, command.call_args.kwargs["input_bytes"])
        self.assertNotIn(data.decode(), command.call_args.args[0])
        for remote, mode in (("/etc/passwd", "0600"), (driver.RUNNER_DIR + "/../escape", "0600"),
                             (driver.RUNNER_DIR + "/x", "0600;id")):
            with self.subTest(remote=remote, mode=mode), self.assertRaises(driver.DriverError):
                runner.upload(data, remote, mode=mode)
        with mock.patch.object(runner, "sh", return_value=driver.CommandResult(0, "wrong")):
            with self.assertRaises(driver.DriverError):
                runner.upload(data, driver.RUNNER_DIR + "/bin/selfrun")

    def test_reverse_forward_is_recorded_before_return_and_loopback_only(self):
        _, records, runner = self.make_runner()
        real_popen = subprocess.Popen

        def fake_ssh(argv, **kwargs):
            return real_popen([sys.executable, "-c",
                               "import sys; print('SELFRUN_FORWARD_READY', flush=True); sys.stdin.buffer.read()"],
                              **kwargs)

        with mock.patch.object(driver.subprocess, "Popen", side_effect=fake_ssh):
            process, argv = runner.reverse_forward(31234, 31235)
        self.assertIsNone(process.poll())
        self.assertIn("127.0.0.1:31234:127.0.0.1:31235", argv)
        self.assertEqual("process", records[-1]["kind"])
        self.assertEqual(process.pid, records[-1]["pid"])
        runner.close()
        self.assertIsNotNone(process.poll())
        self.assertFalse((runner.run.home / ".operation.json").exists())

    def test_forward_record_failure_stops_process_before_clearing_journal(self):
        _, _, runner = self.make_runner()
        real_popen = subprocess.Popen
        spawned = []

        def fake_ssh(argv, **kwargs):
            process = real_popen([sys.executable, "-c", "import sys; sys.stdin.buffer.read()"], **kwargs)
            spawned.append(process)
            return process

        runner.run.record = mock.Mock(side_effect=RunError("record failed"))
        with mock.patch.object(driver.subprocess, "Popen", side_effect=fake_ssh):
            with self.assertRaises(RunError):
                runner.reverse_forward(31234, 31235)
        self.assertIsNotNone(spawned[0].poll())
        self.assertFalse((runner.run.home / ".operation.json").exists())
        spawned[0].stdin.close()
        spawned[0].stdout.close()

    def test_unstoppable_unrecorded_forward_retains_journal(self):
        _, _, runner = self.make_runner()
        process = mock.Mock(pid=1234)
        process.poll.return_value = None
        process.wait.side_effect = subprocess.TimeoutExpired("ssh", 10)
        runner.run.record = mock.Mock(side_effect=RunError("record failed"))
        with mock.patch.object(driver.subprocess, "Popen", return_value=process):
            with self.assertRaises(driver.CleanupRequired):
                runner.reverse_forward(31234, 31235)
        self.assertTrue((runner.run.home / ".operation.json").exists())
        with self.assertRaises(driver.CleanupRequired):
            runner.run.inspect("r")


class _StoreHost:
    """Minimal harness host for RunStore: git checks pass and no other command runs."""

    def run(self, argv, env=None, timeout=30, cwd=None):
        from harness.system import Result
        return Result(0, "") if list(argv[:2]) == ["git", "-C"] else Result(127, "", "unexpected")

    def environ(self):
        return {"PATH": "/usr/bin:/bin"}

    def which(self, _name):
        return None


class DelegatedLimaTests(unittest.TestCase):
    """Lima ownership handed to the supervised emulator process (#547 with the Lima driver)."""

    setUpClass = classmethod(LimaDriverTests.setUpClass.__func__)
    tearDownClass = classmethod(LimaDriverTests.tearDownClass.__func__)
    setUp = LimaDriverTests.setUp

    def harness(self):
        from harness.checkout import Checkout
        from harness.runs import RunStore
        with mock.patch("harness.runs.sockets.planned_socket_paths", return_value=("", [])):
            self.store = RunStore(_StoreHost(), Checkout(str(self.root)))
            self.manifest = self.store.create({"limactl": "/fake/limactl", "python": sys.executable})
        self.context = RunContext(
            run_id=self.manifest["run_id"], checkout=str(self.root), run_dir=self.manifest["run_dir"]["path"],
            lima_home=self.manifest["lima_home"]["path"], network="n",
            env={"LIMA_HOME": self.manifest["lima_home"]["path"], "PATH": "/usr/bin:/bin"},
            python=sys.executable, log=lambda _: None, record=self.store.recorder(self.manifest))
        self.runner.leases = {}
        return driver.LimaRun.from_context(self.context, runner=self.runner, limactl="/fake/limactl",
                                           enroller_factory=FakeEnrollment)

    def test_delegated_run_refuses_every_lifecycle_mutation_and_forwards_test_config(self):
        run = self.harness()
        runner = run.create("runner", server_id=1)
        sent = []
        run.delegate(sent.append)
        calls = len(self.runner.calls)
        for name, call in (("create", lambda: run.create("x", server_id=2)),
                           ("power", lambda: run.power(runner["id"], "poweroff")),
                           ("snapshot", lambda: run.snapshot_create(runner["id"], 7)),
                           ("delete", lambda: run.delete(runner["id"])),
                           ("close", run.close),
                           ("delegate again", lambda: run.delegate(sent.append))):
            with self.subTest(name), self.assertRaises(driver.OwnershipError):
                call()
        self.assertEqual(len(self.runner.calls), calls)
        self.assertEqual(run.inspect(runner["id"])["id"], runner["id"])  # reads stay available
        run.set_test_ca(TEST_CA_PEM)
        address = str(run.subnet.network_address + 53)
        run.set_test_resolver(address, "vps-sim.example.com")
        self.assertEqual(sent[-1]["test_ca"], TEST_CA_PEM.decode())
        self.assertEqual(sent[-1]["test_resolver"], {"address": address, "domain": "vps-sim.example.com"})
        run.set_test_resolver(None, None)
        self.assertIsNone(sent[-1]["test_resolver"])
        with self.assertRaises(driver.OwnershipError):
            driver.LimaRun.new(self.root, runner=self.runner, limactl="/fake/limactl",
                               enroller_factory=FakeEnrollment).delegate(sent.append)

    def test_service_attaches_to_the_same_home_and_keeps_manifest_transactions(self):
        import emulator_service as service
        run = self.harness()
        run.create("runner", server_id=1)
        run.set_test_ca(TEST_CA_PEM)
        foreign = dict(self.context.__dict__, run_id="ffffff")
        for bad in ("0" * 31, "f" * 32):
            with self.subTest(driver_run_id=bad), self.assertRaises(driver.OwnershipError):
                driver.LimaRun.attach_delegated(self.context, bad, runner=self.runner, limactl="/fake/limactl",
                                                enroller_factory=FakeEnrollment)
        with self.assertRaises(driver.OwnershipError):
            driver.LimaRun.attach_delegated(RunContext(**foreign), run.run_id, runner=self.runner,
                                            limactl="/fake/limactl", enroller_factory=FakeEnrollment)
        state_dir = os.path.join(self.context.run_dir, service.DIRECTORY)
        os.mkdir(state_dir, 0o700)
        from harness import emulator_supervisor
        config = emulator_supervisor._lima_config(self.context, run)
        service.write_private(os.path.join(state_dir, service.LIMA_CONFIG), service.encode(config), exclusive=True)
        run.delegate(lambda _config: None)
        with self.assertRaises(emulator_supervisor.SupervisorError):
            emulator_supervisor._lima_config(self.context, run)  # never delegated twice
        attach = driver.LimaRun.attach_delegated.__func__
        with mock.patch.object(driver.LimaRun, "attach_delegated", classmethod(
                lambda cls, *a, **k: attach(cls, *a, **dict(k, runner=self.runner,
                                                              enroller_factory=FakeEnrollment)))):
            vm_driver = service.DRIVERS["lima"](state_dir, self.context.run_id)
        owned = vm_driver.run
        self.assertEqual((owned.home, owned.run_id, owned.test_ca), (run.home, run.run_id, run.test_ca))
        name, ipv4 = None, None
        created = owned.create("original", server_id=2)
        name, ipv4 = created["id"], created["ipv4"]
        owned.snapshot_create(name, 7)
        owned.delete(name)
        restored = owned.create("restored", server_id=3, snapshot_id=7, ipv4=ipv4)
        self.assertEqual((restored["id"], restored["ipv4"]), (name, ipv4))
        records = [item for item in self.store.load(self.context.run_id)["resources"]
                   if item["kind"] == "lima-instance" and item["name"] == name]
        self.assertEqual(["removed", "present"], [item["state"] for item in records])
        self.assertEqual(run.inspect(name)["id"], name)  # the scenario process still reads
        service.write_private(os.path.join(state_dir, service.LIMA_CONFIG),
                              service.encode(dict(config, run_dir="/elsewhere")))
        with self.assertRaises(service.PrivateFileError):
            service.DRIVERS["lima"](state_dir, self.context.run_id)

    def test_supervised_service_process_owns_lima_and_teardown_waits_for_guest_work(self):
        """A real detached service process drives (fake) Lima; the scenario process only delegates."""
        from harness import emulator_supervisor as supervisor, runs
        from hetzner import TOKEN
        run = self.harness()
        run.create("runner", server_id=99)
        run.set_test_ca(TEST_CA_PEM)
        shim = self.root / "shim"
        shim.mkdir(mode=0o700)
        (shim / "leases.json").write_text(json.dumps(self.runner.leases))
        tests_dir = Path(__file__).resolve().parent
        (shim / "sitecustomize.py").write_text(SERVICE_SITECUSTOMIZE.format(leases=str(shim / "leases.json")))
        (shim / "python").write_text('#!/bin/sh\nPYTHONPATH={}:{}:{} exec {} "$@"\n'.format(
            shim, tests_dir.parent, tests_dir, sys.executable))
        (shim / "python").chmod(0o700)
        handle = supervisor.start(self.context, driver="lima", python=str(shim / "python"), lima_run=run)
        self.addCleanup(lambda: supervisor._lock_held(handle.state_dir) and handle.stop(timeout=30))
        self.assertTrue(run.delegated)
        with self.assertRaises(driver.OwnershipError):
            run.create("x", server_id=5)
        run.set_test_resolver(str(run.subnet.network_address + 53), "vps-sim.example.com")  # signed, forwarded
        run._delegate_sink.sequence -= 1
        with self.assertRaises(supervisor.SupervisorError):  # a replayed sequence is refused
            run.set_test_resolver(None, None)

        def api(method, path, body=None):
            request = urllib.request.Request(handle.url + path, method=method,
                                             data=None if body is None else json.dumps(body).encode(),
                                             headers={"Authorization": "Bearer " + TOKEN,
                                                      "Content-Type": "application/json"})
            try:
                with urllib.request.urlopen(request, timeout=30) as response:
                    raw = response.read()
                    return response.status, json.loads(raw) if raw else None
            except urllib.error.HTTPError as error:
                return error.code, json.loads(error.read() or b"null")

        def until(predicate):
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                value = predicate()
                if value:
                    return value
                time.sleep(0.1)
            raise AssertionError(supervisor.inspect(self.context))

        api("POST", "ssh_keys", {"name": "k", "public_key": public_key(3)})
        status, created = api("POST", "servers", {"name": "s1", "location": "fsn1", "server_type": "cax11",
                                                  "image": "ubuntu-24.04", "ssh_keys": [1]})
        self.assertEqual(status, 201, created)
        server = created["server"]["id"]
        until(lambda: api("GET", "servers/{}".format(server))[1]["server"]["status"] == "running")
        lima = [item for item in self.store.load(self.context.run_id)["resources"]
                if item["kind"] == "lima-instance" and item["state"] == "present"]
        self.assertEqual(len(lima), 2)  # the runner (scenario process) and s1 (service process)
        # Teardown never stops the service while a guest operation is unresolved.
        operation_id = self.store.record_guest_intent(self.context.run_id, "backup")
        outcome = self.store.teardown(self.context.run_id)
        self.assertFalse(outcome.ok)
        self.assertEqual(supervisor.inspect(self.context)["status"], "ready")
        record = [item for item in self.store.load(self.context.run_id)["resources"]
                  if item.get("role") == supervisor.ROLE][0]
        with self.assertRaisesRegex(runs.RunError, "guest maintenance outcome is unresolved"):
            self.store._stop_process(record)
        self.assertEqual(supervisor.inspect(self.context)["status"], "ready")
        self.store.complete_guest_operation(self.context.run_id, operation_id, {
            "schema": 1, "operation_id": operation_id, "operation": "backup", "state": "completed",
            "outcome": "succeeded", "maintenance": "clear"})
        status, _ = api("DELETE", "servers/{}".format(server))
        self.assertIn(status, (200, 201))
        until(lambda: api("GET", "servers/{}".format(server))[0] == 404)
        retired = [item for item in self.store.load(self.context.run_id)["resources"]
                   if item["kind"] == "lima-instance" and item["state"] == "removed"]
        self.assertEqual(len(retired), 1)
        self.assertEqual(retired[0]["retirement"]["driver_run_id"], run.run_id)
        self.store._stop_process(record)
        self.assertFalse(supervisor._lock_held(handle.state_dir))
        self.assertEqual(supervisor.inspect(self.context)["status"], "stopped")


SERVICE_SITECUSTOMIZE = """\
# Generated by test_lima_driver: fake Lima inside the supervised emulator process.
import json
from unittest import mock

import io

import lima_driver as driver
from test_lima_driver import FakeEnrollment, FakeRunner, SYNTHETIC_GUEST_PLATFORMS, SYNTHETIC_IMAGE

runner = FakeRunner()
with open({leases!r}) as source:
    runner.leases = json.load(source)
driver.ProcessRunner = lambda: runner
for target, name, value in ((driver.platform, "system", "Darwin"), (driver.platform, "machine", "arm64"),
                            (driver.platform, "mac_ver", ("13.0", ("", "", ""), ""))):
    mock.patch.object(target, name, return_value=value).start()
mock.patch.object(driver, "_host_tools_available", return_value=True).start()
mock.patch.object(driver, "check_socket_paths").start()
mock.patch.object(driver.host_platform, "PLATFORMS", SYNTHETIC_GUEST_PLATFORMS).start()
mock.patch.object(driver.image_cache, "_https_fetch", side_effect=lambda url: io.BytesIO(SYNTHETIC_IMAGE)).start()
mock.patch.object(driver.shutil, "disk_usage", return_value=mock.Mock(free=100 * driver.GIB)).start()
driver.LimaRun.attach_delegated.__func__.__kwdefaults__["enroller_factory"] = FakeEnrollment
"""


class HarnessDeletionReceiptTests(unittest.TestCase):
    """Same-name snapshot restore against the real RunStore and LimaRun with fake Lima."""

    setUpClass = classmethod(LimaDriverTests.setUpClass.__func__)
    tearDownClass = classmethod(LimaDriverTests.tearDownClass.__func__)
    setUp = LimaDriverTests.setUp

    def harness_run(self, *, receipts=True):
        from harness.checkout import Checkout
        from harness.runs import RunStore
        with mock.patch("harness.runs.sockets.planned_socket_paths", return_value=("", [])):
            self.store = RunStore(_StoreHost(), Checkout(str(self.root)))
            self.manifest = self.store.create({"limactl": "/fake/limactl", "python": sys.executable})
        recorder = self.store.recorder(self.manifest)
        record = recorder if receipts else (lambda resource: self.store.record(self.manifest, resource))
        context = RunContext(
            run_id=self.manifest["run_id"], checkout=str(self.root), run_dir=self.manifest["run_dir"]["path"],
            lima_home=self.manifest["lima_home"]["path"], network="n",
            env={"LIMA_HOME": self.manifest["lima_home"]["path"], "PATH": "/usr/bin:/bin"},
            python=sys.executable, log=lambda _: None, record=record)
        run = driver.LimaRun.from_context(context, runner=self.runner, limactl="/fake/limactl",
                                          enroller_factory=FakeEnrollment)
        self.runner.leases = {}
        return run

    def instances(self, name):
        return [item for item in self.store.load(self.manifest["run_id"])["resources"]
                if item["kind"] == "lima-instance" and item["name"] == name]

    def sleep(self, run):
        original = run.create("original", server_id=1)
        run.snapshot_create(original["id"], 7)
        run.delete(original["id"])
        return original["id"], original["ipv4"]

    def test_receipted_deletion_allows_same_name_snapshot_restore(self):
        run = self.harness_run()
        name, ipv4 = self.sleep(run)
        retired = self.instances(name)
        self.assertEqual(["removed"], [item["state"] for item in retired])
        receipt = retired[0]["retirement"]
        self.assertEqual(self.manifest["run_id"], receipt["harness_run_id"])
        self.assertEqual(run.run_id, receipt["driver_run_id"])
        self.assertEqual(retired[0]["generation"], receipt["generation"])
        restored = run.create("restored", server_id=2, snapshot_id=7, ipv4=ipv4)
        self.assertEqual((name, ipv4), (restored["id"], restored["ipv4"]))
        records = self.instances(name)
        self.assertEqual(["removed", "present"], [item["state"] for item in records])
        self.assertNotEqual(records[0]["generation"], records[1]["generation"])
        self.store._check_unresolved(self.store.load(self.manifest["run_id"]))
        # The restored generation can itself be retired and the name reused again.
        run.delete(name)
        run.create("again", server_id=3, snapshot_id=7, ipv4=ipv4)
        self.assertEqual(["removed", "removed", "present"], [item["state"] for item in self.instances(name)])

    def test_unreceipted_deletion_keeps_rejecting_same_name_reuse(self):
        run = self.harness_run(receipts=False)
        name, ipv4 = self.sleep(run)
        self.assertEqual(["present"], [item["state"] for item in self.instances(name)])
        with self.assertRaises(driver.DriverError) as caught:
            run.create("restored", server_id=2, snapshot_id=7, ipv4=ipv4)
        self.assertIn("already recorded", str(caught.exception.__cause__))
        self.assertFalse(os.path.exists(run.home / name))

    def test_active_or_foreign_same_name_records_are_rejected(self):
        run = self.harness_run()
        info = run.create("original", server_id=1)
        name = info["id"]
        # Active generation: a duplicate with or without a fresh generation is refused.
        for resource in ({"kind": "lima-instance", "name": name},
                         {"kind": "lima-instance", "name": name, "generation": "b" * 32}):
            with self.assertRaisesRegex(RunError, "already recorded"):
                self.store.record(self.manifest, resource)
        run.snapshot_create(name, 7)
        run.delete(name)
        # A writer that is not the driver allocating this name cannot reuse the retired name.
        with self.assertRaises(RunError):
            self.store.record(self.manifest, {"kind": "lima-instance", "name": name, "generation": "c" * 32})
        with run._locked(), self.assertRaisesRegex(RunError, "cannot be verified"):
            self.store.record(self.manifest, {"kind": "lima-instance", "name": name, "generation": "c" * 32})
        with self.assertRaisesRegex(RunError, "owned by the run store"):
            self.store.record(self.manifest, {"kind": "lima-instance", "name": "n9999", "state": "removed"})
        self.assertEqual(["removed"], [item["state"] for item in self.instances(name)])

    def test_forged_or_foreign_retirement_receipt_is_rejected(self):
        run = self.harness_run()
        name, ipv4 = self.sleep(run)
        path = Path(self.store.manifest_path(self.manifest["run_id"]))
        original = path.read_text()
        for change in ("harness_run_id", "driver_run_id", "missing"):
            with self.subTest(change=change):
                data = json.loads(original)
                record = next(item for item in data["resources"] if item.get("name") == name)
                if change == "missing":
                    del record["retirement"]
                elif change == "harness_run_id":
                    record["retirement"]["harness_run_id"] = "ffffff"
                else:
                    record["retirement"]["driver_run_id"] = "d" * 32
                path.write_text(json.dumps(data))
                with self.assertRaises(driver.DriverError):
                    run.create("restored", server_id=2, snapshot_id=7, ipv4=ipv4)
                self.assertFalse(os.path.exists(run.home / name))
                self.assertEqual(1, len(self.instances(name)))
        path.write_text(original)
        run.create("restored", server_id=2, snapshot_id=7, ipv4=ipv4)

    def test_retirement_requires_driver_lock_deleted_mark_and_absent_instance(self):
        run = self.harness_run()
        info = run.create("original", server_id=1)
        name = info["id"]
        generation = self.instances(name)[0]["generation"]
        with self.assertRaisesRegex(RunError, "driver's lock"):
            self.store.retire_lima_instance(self.manifest, name, generation)
        with run._locked():
            with self.assertRaisesRegex(RunError, "still exists"):
                self.store.retire_lima_instance(self.manifest, name, generation)
            self.assertFalse(self.store.retire_lima_instance(self.manifest, name, "e" * 32))
        self.assertEqual(["present"], [item["state"] for item in self.instances(name)])

    def test_unrecorded_receipt_fails_closed_for_reuse_and_teardown(self):
        run = self.harness_run()
        info = run.create("original", server_id=1)
        name, ipv4 = info["id"], info["ipv4"]
        run.snapshot_create(name, 7)
        with mock.patch.object(type(self.store), "retire_lima_instance", side_effect=RunError("disk full")):
            with self.assertRaises(driver.CleanupRequired):
                run.delete(name)
        self.assertFalse(os.path.exists(run.home / name))
        self.assertTrue((run.home / ".s" / name).is_dir())
        self.assertEqual(["present"], [item["state"] for item in self.instances(name)])
        with self.assertRaises(driver.DriverError):
            run.create("restored", server_id=2, snapshot_id=7, ipv4=ipv4)
        with self.assertRaisesRegex(RunError, "unresolved"):
            self.store._check_unresolved(self.store.load(self.manifest["run_id"]))


class LimaSmokeTests(unittest.TestCase):
    def test_harness_setup_failure_reports_and_retains_allocated_home(self):
        manifest = {"run_id": "abc123", "lima_home": {"path": "/owned-home"}, "network": "n"}
        store = mock.Mock()
        store.create.return_value = manifest
        output = io.StringIO()
        argv = ["lima_smoke.py", "--owner", "/checkout", "--run", "--harness", "--scenario", "peer"]
        with mock.patch.object(sys, "argv", argv), \
             mock.patch.object(lima_smoke.subprocess, "check_output", side_effect=["abc\n", ""]), \
             mock.patch.object(lima_smoke.shutil, "which", return_value=None), \
             mock.patch("harness.checkout.resolve_checkout"), \
             mock.patch("harness.runs.RunStore", return_value=store), \
             mock.patch("harness.cli._context"), \
             mock.patch.object(driver, "create_run_driver", side_effect=RunError("setup failed")), \
             mock.patch.dict(os.environ), contextlib.redirect_stdout(output):
            result = lima_smoke.main()
        report = json.loads(output.getvalue())
        self.assertEqual(result, 1)
        self.assertEqual((report["harness_run_id"], report["home"]), ("abc123", "/owned-home"))
        self.assertEqual(report["cleanup"], "retained; reconcile before teardown")
        store.teardown.assert_not_called()

    def test_harness_smoke_retains_the_manifest_on_unresolved_create(self):
        run = mock.Mock(home=Path("/owned-home"), network="n")
        adapter = mock.Mock(run=run)
        adapter.create.side_effect = vm_contract.DriverError("create_unresolved", outcome_unknown=True)
        manifest = {"run_id": "abc123", "lima_home": {"path": str(run.home)}, "network": "n"}
        store = mock.Mock()
        store.create.return_value = manifest
        output = io.StringIO()
        argv = ["lima_smoke.py", "--owner", "/checkout", "--run", "--harness", "--scenario", "peer"]
        with mock.patch.object(sys, "argv", argv), \
             mock.patch.object(lima_smoke.subprocess, "check_output", side_effect=["abc\n", ""]), \
             mock.patch.object(lima_smoke.shutil, "which", return_value=None), \
             mock.patch.object(lima_smoke.shutil, "disk_usage", return_value=mock.Mock(free=100)), \
             mock.patch("harness.checkout.resolve_checkout"), \
             mock.patch("harness.runs.RunStore", return_value=store), \
             mock.patch("harness.cli._context"), \
             mock.patch.object(driver, "create_run_driver", return_value=adapter), \
             mock.patch.dict(os.environ), contextlib.redirect_stdout(output):
            result = lima_smoke.main()
        report = json.loads(output.getvalue())
        self.assertEqual(result, 1)
        self.assertEqual(report["harness_run_id"], "abc123")
        self.assertEqual(report["cleanup"], "retained; reconcile before teardown")
        store.teardown.assert_not_called()
        run.close.assert_not_called()

    def test_interrupted_standalone_smoke_retains_the_run(self):
        run = mock.Mock(home=Path("/owned-home"), network="n")
        run.create.side_effect = KeyboardInterrupt()
        output = io.StringIO()
        argv = ["lima_smoke.py", "--owner", "/checkout", "--run", "--scenario", "peer"]
        with mock.patch.object(sys, "argv", argv), \
             mock.patch.object(lima_smoke.subprocess, "check_output", side_effect=["abc\n", ""]), \
             mock.patch.object(lima_smoke.shutil, "which", return_value=None), \
             mock.patch.object(lima_smoke.shutil, "disk_usage", return_value=mock.Mock(free=100)), \
             mock.patch.object(driver.LimaRun, "new", return_value=run), \
             contextlib.redirect_stdout(output):
            result = lima_smoke.main()
        self.assertEqual(result, 130)
        self.assertEqual(json.loads(output.getvalue())["cleanup"], "retained; reconcile before teardown")
        run.close.assert_not_called()


class LimaSeedTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[3] / ".local" / "artifacts"
        root.mkdir(parents=True, exist_ok=True)
        cls.scratch = root / ("lima487-seed-tests-" + secrets.token_hex(6))
        cls.scratch.mkdir(mode=0o700)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.scratch)

    def setUp(self):
        self.base = self.scratch / secrets.token_hex(6)
        self.state = self.base / "state"
        self.instance = self.base / "instance"
        self.state.mkdir(parents=True)
        self.instance.mkdir()
        self.run_id = "a" * 32
        self.instance_id = "a1234"
        self.secret = bytes(range(32))
        (self.state / "instance.json").write_text(json.dumps({"run_id": self.run_id, "instance": self.instance_id}))
        (self.state / "enrollment").write_bytes(self.secret)
        (self.instance / "ssh.known_hosts").write_text("")

    def test_vendor_data_trusts_only_the_given_test_root_in_system_trust(self):
        plain = lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1)).decode()
        trusted = lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1),
                                        test_ca=TEST_CA_PEM).decode()
        self.assertNotIn("update-ca-certificates", plain)
        hook = base64.b64decode(trusted.split("cloud-boothook")[1].split("\n\n", 1)[1].split("\n--")[0]).decode()
        encoded = hook.split("printf %s '")[-1].split("'")[0]
        self.assertEqual(TEST_CA_PEM, base64.b64decode(encoded))
        self.assertIn("mv {0}.new {0}\nupdate-ca-certificates".format(lima_seed.TEST_CA_PATH), hook)
        self.assertNotIn("insecure", hook.lower())
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1), test_ca=b"x")

    def test_prepare_iso_passes_the_recorded_test_root_into_vendor_data(self):
        home = self.base / "home"
        (home / "_config").mkdir(parents=True)
        (home / "_config" / "user.pub").write_text(public_key(1))
        (home / ".owner.json").write_text(json.dumps({"run_id": self.run_id}))
        (home / self.instance_id).mkdir()
        (home / self.instance_id / "cidata.iso").write_bytes(b"iso")
        (self.state / "user-data").write_bytes(b"#cloud-config\n")
        (self.state / "ssh-keys.json").write_text("[]")
        (self.state / "test-ca.pem").write_bytes(TEST_CA_PEM)
        seen = {}

        def fake_run(argv, env, cwd=None):
            if argv[1] == "-xf":
                for name in ("user-data", "meta-data", "boot.sh", "lima.env"):
                    (Path(argv[-1]) / name).write_bytes(b"")
            elif argv[0] in ("/usr/bin/hdiutil", "/usr/bin/xorriso"):
                seen["vendor"] = (Path(argv[-1]) / "vendor-data").read_text()
                Path(argv[argv.index("-o" if "-o" in argv else "-output") + 1]).write_bytes(b"image")
            else:
                return b"#cloud-config\n"
            return b""

        with mock.patch.object(lima_seed, "_run", side_effect=fake_run):
            lima_seed.prepare_iso(home, self.instance_id, self.state, 1234, {})
        hook = base64.b64decode(seen["vendor"].split("cloud-boothook")[1].split("\n\n", 1)[1].split("\n--")[0]).decode()
        self.assertEqual(TEST_CA_PEM, base64.b64decode(hook.split("printf %s '")[-1].split("'")[0]))

    def test_iso_command_uses_hdiutil_on_macos_and_xorriso_elsewhere(self):
        mac = lima_seed.iso_command("out.iso", "tree", system="Darwin")
        linux = lima_seed.iso_command("out.iso", "tree", system="Linux")
        self.assertEqual(["/usr/bin/hdiutil", "makehybrid"], mac[:2])
        self.assertEqual(["/usr/bin/xorriso", "-as", "mkisofs"], linux[:3])
        self.assertEqual(["-volid", "cidata"], linux[linux.index("-volid"):linux.index("-volid") + 2])
        self.assertEqual(["-output", "out.iso", "tree"], linux[-3:])

    def test_vendor_data_routes_only_the_test_zone_when_a_resolver_is_set(self):
        plain = lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1)).decode()
        routed = lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1),
                                       {"address": "192.168.167.5", "domain": "vps-sim.example.com"}).decode()
        hook = base64.b64decode(routed.split("cloud-boothook")[1].split("\n\n", 1)[1].split("\n--")[0]).decode()
        self.assertNotIn("resolved.conf.d", plain)
        self.assertIn("DNS=192.168.167.5\\nDomains=~vps-sim.example.com\\nDNSStubListenerExtra=169.254.53.53\\n", hook)
        self.assertIn("ip link add selfrun-dns0 type dummy", hook)
        self.assertIn("ip address replace 169.254.53.53/32 dev selfrun-dns0", hook)
        self.assertIn("systemctl enable selfrun-vps-dns0.service", hook)
        merge = hook.split("<<'SELFRUN_DOCKER_EOF'\n")[1].split("SELFRUN_DOCKER_EOF")[0]
        daemon = self.base / "etc-docker"
        daemon.mkdir()
        (daemon / "daemon.json").write_text('{"log-driver": "local", "dns": ["8.8.8.8"]}')
        exec(merge.replace('"/etc/docker/daemon.json"', repr(str(daemon / "daemon.json"))), {})
        self.assertEqual({"log-driver": "local", "dns": ["169.254.53.53"]},
                         json.loads((daemon / "daemon.json").read_text()))
        for bad in ({"address": "192.168.167.5", "domain": "x'; reboot"}, {"address": "::1", "domain": "a.example"}):
            with self.assertRaises((lima_seed.SeedError, ValueError)):
                lima_seed.vendor_data(self.run_id, self.instance_id, 1234, self.secret, public_key(1), bad)

    def test_proof_authenticates_the_actual_key_before_pinning(self):
        key = public_key(1)
        message = {"key": key, "proof": lima_seed.proof(self.secret, self.run_id, self.instance_id, key)}
        wrong = dict(message, proof="0" * 64)
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.accept_proof(self.state, self.instance, wrong)
        self.assertFalse((self.state / "verified").exists())
        lima_seed.accept_proof(self.state, self.instance, message)
        self.assertEqual(lima_seed.known_key(self.instance / "ssh.known_hosts"), key)
        self.assertEqual(lima_seed.known_key(self.state / "known_hosts"), key)
        lima_seed.wait_for_authenticated_pin(self.base, "instance", self.state, timeout=1)

    def test_valid_proof_does_not_override_a_different_tentative_pin(self):
        key = public_key(1)
        message = {"key": key, "proof": lima_seed.proof(self.secret, self.run_id, self.instance_id, key)}
        (self.instance / "ssh.known_hosts").write_text("lima-test " + public_key(2) + "\n")
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.accept_proof(self.state, self.instance, message)
        self.assertFalse((self.state / "verified").exists())

    def final(self, key, port=1234):
        return {"key": key, "phase": "final",
                "proof": lima_seed.final_proof(self.secret, self.run_id, self.instance_id, port, key)}

    def test_final_report_repins_a_rotated_key_only_with_this_starts_proof(self):
        first, rotated = public_key(1), public_key(2)
        lima_seed.accept_proof(self.state, self.instance,
                               {"key": first, "proof": lima_seed.proof(self.secret, self.run_id, self.instance_id, first)})
        rejected = (
            (self.final(rotated, port=4321), 1234),  # another start's port
            (dict(self.final(rotated), proof="0" * 64), 1234),
            ({"key": rotated, "proof": lima_seed.proof(self.secret, self.run_id, self.instance_id, rotated)}, 1234),
            (self.final(rotated), None),
        )
        for message, port in rejected:
            with self.assertRaises(lima_seed.SeedError):
                lima_seed.accept_proof(self.state, self.instance, message, port=port)
            self.assertEqual(lima_seed.known_key(self.state / "known_hosts"), first)
            self.assertEqual(lima_seed.known_key(self.instance / "ssh.known_hosts"), first)
            self.assertFalse((self.state / "final").exists())
        lima_seed.accept_proof(self.state, self.instance, self.final(rotated), port=1234)
        self.assertEqual(lima_seed.known_key(self.state / "known_hosts"), rotated)
        self.assertEqual(lima_seed.known_key(self.instance / "ssh.known_hosts"), rotated)
        lima_seed.wait_for_final_enrollment(self.base, "instance", self.state, timeout=1)

    def test_final_report_requires_a_prior_authenticated_enrollment(self):
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.accept_proof(self.state, self.instance, self.final(public_key(2)), port=1234)
        self.assertFalse((self.state / "final").exists())
        self.assertIsNone(lima_seed.known_key(self.state / "known_hosts"))
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.wait_for_final_enrollment(self.base, "instance", self.state, timeout=0.2)

    def test_guest_script_reports_a_rotated_key_to_the_listener_after_cloud_final(self):
        guest = self.base / "guest"
        guest.mkdir()
        server = driver._EnrollmentServer(self.state, self.instance)
        try:
            vendor = lima_seed.vendor_data(self.run_id, self.instance_id, server.port, self.secret, public_key(1)).decode()
            hook = base64.b64decode(vendor.split("cloud-boothook")[1].split("\n\n", 1)[1].split("\n--")[0]).decode()
            boot = hook.split("<<'SELFRUN_BOOT_EOF'\n")[1].split("SELFRUN_BOOT_EOF")[0]
            self.assertLess(boot.index("enroll.py\n"), boot.index("--property=After=cloud-final.service"))
            self.assertLess(boot.index("enroll.py final"), boot.index("exec /mnt/lima-cidata/boot.sh"))
            script = hook.split("<<'SELFRUN_ENROLL_EOF'\n")[1].split("SELFRUN_ENROLL_EOF")[0]
            script = (script.replace("/etc/ssh/ssh_host_ed25519_key.pub", str(guest / "key.pub"))
                      .replace("/var/lib/selfrun-vps-sim/", str(guest) + "/")
                      .replace("host.lima.internal", "127.0.0.1"))
            (guest / "enroll.py").write_text(script)
            for key, argv in ((public_key(1), []), (public_key(3), ["final"])):
                (guest / "key.pub").write_text(key + " root@guest\n")
                subprocess.run([sys.executable, "-B", str(guest / "enroll.py")] + argv, check=True, timeout=30)
            lima_seed.wait_for_final_enrollment(self.base, "instance", self.state, timeout=5)
        finally:
            server.close()
        self.assertEqual(lima_seed.known_key(self.state / "known_hosts"), public_key(3))
        self.assertEqual(lima_seed.known_key(self.instance / "ssh.known_hosts"), public_key(3))

    def test_malformed_key_is_rejected_without_stopping_enrollment(self):
        with self.assertRaises(lima_seed.SeedError):
            lima_seed.accept_proof(self.state, self.instance, {"key": [], "proof": "0" * 64})
        self.assertFalse((self.state / "verified").exists())

    def test_wrapper_pins_authenticated_key_before_lima_options(self):
        env = {"LIMA_HOME": str(self.base), "SELFRUN_LIMA_INSTANCE": self.instance_id,
               "SELFRUN_LIMA_PORT": "1234"}
        argv = ["wrapper", "-o", "StrictHostKeyChecking=no", "127.0.0.1"]
        with mock.patch.dict(os.environ, env, clear=True), \
             mock.patch.object(sys, "argv", argv), \
             mock.patch.object(lima_seed, "wait_for_authenticated_pin") as wait, \
             mock.patch.object(lima_ssh_wrapper.os, "execv") as execute:
            lima_ssh_wrapper.main()
        wait.assert_called_once()
        executed = execute.call_args.args[1]
        self.assertLess(executed.index("StrictHostKeyChecking=yes"), executed.index("StrictHostKeyChecking=no"))
        self.assertIn("UserKnownHostsFile=" + str(self.base / ".s" / self.instance_id / "known_hosts"), executed)
        self.assertIn("IdentityAgent=none", executed)

    def test_proof_is_bound_to_run_instance_and_key(self):
        first = lima_seed.proof(self.secret, self.run_id, self.instance_id, public_key(1))
        self.assertNotEqual(first, lima_seed.proof(self.secret, "b" * 32, self.instance_id, public_key(1)))
        self.assertNotEqual(first, lima_seed.proof(self.secret, self.run_id, "a5678", public_key(1)))
        self.assertNotEqual(first, lima_seed.proof(self.secret, self.run_id, self.instance_id, public_key(2)))

    def test_macos_socket_limit_is_in_bytes_and_includes_reserved_ssh_suffix(self):
        home = Path("/" + "a" * 71)
        with self.assertRaises(driver.DriverError):
            driver.check_socket_paths(home, "a", "a0000")
        home = Path("/" + "a" * 70)
        driver.check_socket_paths(home, "a", "a0000")
        with self.assertRaises(driver.DriverError):
            driver.check_socket_paths(Path("/" + "é" * 36), "a", "a0000")


def contextlib_stack():
    import contextlib
    return contextlib.ExitStack()


class LinuxKvmDriverTests(unittest.TestCase):
    """The same driver on an x86_64 Linux host: Lima qemu, the amd64 image and hardware KVM only."""

    setUpClass = classmethod(lambda cls: LimaDriverTests.setUpClass.__func__(cls))
    tearDownClass = classmethod(lambda cls: LimaDriverTests.tearDownClass.__func__(cls))

    def setUp(self):
        LimaDriverTests.setUp(self)
        self.stack.enter_context(mock.patch.object(driver.platform, "system", return_value="Linux"))
        self.stack.enter_context(mock.patch.object(driver.platform, "machine", return_value="x86_64"))
        self.kvm = self.stack.enter_context(mock.patch.object(driver, "_check_kvm"))
        self.accelerated = self.stack.enter_context(mock.patch.object(driver, "_check_kvm_accelerated"))

    new = LimaDriverTests.new

    def test_qemu_kvm_create_snapshot_and_restore(self):
        run = self.new()
        self.kvm.assert_called()
        self.assertFalse(any(args[0] == "/usr/sbin/sysctl" for args, _ in self.runner.calls))
        self.runner.leases = {}
        simulator = HetznerSimulator(driver.LimaVmDriver(run), create_runner=lambda job: job())
        server = simulator.create_server({"name": "x86", "location": "fsn1", "server_type": "cx23",
                                          "image": 1001})["server"]
        state = next(path.parent for path in (run.home / ".s").glob("*/instance.json")
                     if json.loads(path.read_text())["server_id"] == server["id"])
        config = json.loads((state / "lima.yaml").read_text())
        self.assertEqual((config["vmType"], config["arch"], config["vmOpts"]), ("qemu", "x86_64", {}))
        self.assertEqual(config["images"], [{
            "location": driver.host_platform.LINUX_KVM_AMD64.image_url, "arch": "x86_64",
            "digest": "sha256:04e8f2461a16a44e78a370284471f29616cdd9baf1893df25807b71f985b6c94"}])
        self.assertEqual(self.fetches, [])
        self.accelerated.assert_called_with(run.home / state.name)
        self.assertTrue(run.path.startswith("/usr/local/bin:"))

        (run.home / state.name / "disk").write_bytes(b"qcow2 root disk")
        action = simulator.server_action(server["id"], "create_image", {"type": "snapshot"})
        image_id = action["image"]["id"]
        self.assertEqual("success", simulator.get_action(action["action"]["id"])["action"]["status"])
        clone = run.home / "_snapshots" / "{}.qcow2".format(image_id)
        self.assertEqual(b"qcow2 root disk", clone.read_bytes())
        self.assertIn(["/usr/bin/qemu-img", "convert", "-U", "-O", "qcow2", str(run.home / state.name / "disk"),
                       str(clone.with_suffix(".partial"))], [args for args, _ in self.runner.calls])
        image, source, _ = run._lifecycle_inputs([], image_id, None, 40)
        self.assertEqual(image, {"location": str(clone), "arch": "x86_64"})
        self.assertEqual(source, "snapshot")

    def test_arm_server_types_are_unsupported_on_an_x86_host(self):
        adapter = driver.LimaVmDriver(self.new())
        request = vm_contract.VmCreateRequest(9, "safe", "cax11", "fsn1", "ubuntu-24.04", "arm", 2, 4096, 40, (), None)
        with self.assertRaises(vm_contract.DriverError) as error:
            adapter.create(request)
        self.assertEqual(str(error.exception), "unsupported")

    def test_kvm_preflight_failure_refuses_tcg_before_home_creation(self):
        self.kvm.side_effect = driver.UnsupportedFeature("TCG emulation is refused")
        with self.assertRaises(driver.UnsupportedFeature):
            self.new()
        self.assertEqual([], [path.name for path in (self.root / ".local" / "artifacts").iterdir()
                              if len(path.name) == 1])


class KvmCheckTests(unittest.TestCase):
    def setUp(self):
        root = Path(__file__).resolve().parents[3] / ".local" / "artifacts"
        self.base = root / ("kvm-tests-" + secrets.token_hex(6))
        (self.base / "proc" / "42").mkdir(parents=True)
        (self.base / "vm").mkdir()
        (self.base / "vm" / "qemu.pid").write_text("42\n")
        self.addCleanup(shutil.rmtree, self.base)

    def accelerated(self, *argv):
        (self.base / "proc" / "42" / "cmdline").write_bytes(b"\0".join(arg.encode() for arg in argv) + b"\0")
        driver._check_kvm_accelerated(self.base / "vm", proc=self.base / "proc")

    def test_running_qemu_must_use_kvm(self):
        self.accelerated("qemu-system-x86_64", "-machine", "q35,accel=kvm", "-cpu", "host")
        for machine in ("q35,accel=tcg", "q35", "q35,accel=kvm:tcg"):
            with self.subTest(machine), self.assertRaisesRegex(driver.UnsupportedFeature, "TCG is refused"):
                self.accelerated("qemu-system-x86_64", "-machine", machine)
        (self.base / "vm" / "qemu.pid").unlink()
        with self.assertRaises(driver.DriverError):
            self.accelerated("qemu-system-x86_64", "-machine", "q35,accel=kvm")

    def test_unusable_kvm_device_is_unsupported(self):
        with self.assertRaisesRegex(driver.UnsupportedFeature, "TCG emulation is refused"):
            driver._check_kvm(str(self.base / "missing-kvm"))


if __name__ == "__main__":
    unittest.main()
