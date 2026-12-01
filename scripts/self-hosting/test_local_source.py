import argparse
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import socket
import sys
import tarfile
import tempfile
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("local_source", Path(__file__).with_name("local_source.py"))
local = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(local)


class LocalSourceTests(unittest.TestCase):
    def setUp(self):
        artifacts = ROOT / ".local/artifacts/local-source-tests"
        artifacts.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=artifacts)
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)

    def archive(self, extra=None, version="0.0.1-local.1"):
        path = self.base / "source.tar.gz"
        descriptor = {"schemaVersion": 1, "kind": local.TRUST, "sourceRevision": "a" * 40,
                      "serverVersion": version, "cliCompatibility": {}}
        with tarfile.open(path, "w:gz") as archive:
            data = json.dumps(descriptor).encode()
            member = tarfile.TarInfo("selfrun-local-source.json")
            member.size = len(data)
            archive.addfile(member, io.BytesIO(data))
            if extra:
                archive.addfile(extra, io.BytesIO(b"x") if extra.isfile() else None)
        return path

    def test_pinned_source_is_replayable_but_changed_inputs_are_not_overwritten(self):
        path = self.archive()
        output = self.base / "source"
        expected = local.digest(path)
        result = local.extract_source(path, expected, output)
        self.assertEqual(local.TRUST, result["kind"])
        self.assertEqual(result, local.extract_source(path, expected, output))
        descriptor = output / "selfrun-local-source.json"
        descriptor.write_text("changed")
        with self.assertRaisesRegex(ValueError, "never overwrite"):
            local.extract_source(path, expected, output)
        self.assertEqual("changed", descriptor.read_text())

    def test_wrong_digest_prevents_even_source_directory_creation(self):
        path = self.archive()
        output = self.base / "source"
        with self.assertRaisesRegex(ValueError, "SHA256"):
            local.extract_source(path, "b" * 64, output)
        self.assertFalse(output.exists())

    def test_traversal_links_duplicates_and_oversized_members_are_rejected(self):
        for name, kind, size in (("../outside", tarfile.REGTYPE, 1),
                                 ("linked", tarfile.SYMTYPE, 0),
                                 ("selfrun-local-source.json", tarfile.REGTYPE, 1),
                                 ("large", tarfile.REGTYPE, 65 * 1024**2)):
            with self.subTest(name=name):
                member = tarfile.TarInfo(name)
                member.type, member.size = kind, size
                member.linkname = "/etc/passwd" if kind == tarfile.SYMTYPE else ""
                if size > 1:
                    with self.assertRaisesRegex(ValueError, "bounds"):
                        list(local.source_members([member]))
                    continue
                path = self.archive(member)
                with self.assertRaisesRegex(ValueError, "Unsafe"):
                    local.extract_source(path, local.digest(path), self.base / "source")
        self.assertFalse((self.base / "outside").exists())

    def test_image_checkpoint_requires_exact_native_content_and_revision(self):
        reference = "sha256:" + "a" * 64
        images = {name: reference for name in ("api", "dashboard", "worker")}
        value = {"Id": reference, "Os": "linux", "Architecture": "amd64",
                 "Config": {"Labels": {"org.opencontainers.image.revision": "b" * 40}}}
        with mock.patch.object(local.subprocess, "check_output", return_value=json.dumps([value]).encode()):
            local.verify_images(images, "linux/amd64", "b" * 40)
            with self.assertRaisesRegex(ValueError, "differs"):
                local.verify_images(images, "linux/arm64", "b" * 40)
            with self.assertRaisesRegex(ValueError, "differs"):
                local.verify_images(images, "linux/amd64", "c" * 40)

    def test_nominal_two_gib_reservation_is_explicit_and_does_not_change_default_floor(self):
        installer = local.module("resource_fixture", ROOT / "packaging/server/bundle/server_install.py")
        disk = mock.Mock(free=30 * 1024**3)
        with mock.patch.object(Path, "read_text", return_value="MemTotal: 1965716 kB"), \
                mock.patch.object(installer.os, "cpu_count", return_value=2), \
                mock.patch.object(installer.shutil, "disk_usage", return_value=disk):
            with self.assertRaises(installer.InstallError):
                installer.Host().resources(self.base, self.base, {"bundleBytes": 1})
            installer.Host().resources(self.base, self.base, {"bundleBytes": 1}, reserved_memory_bytes=256 * 1024**2)

    def preflight_fixture(self, simulator_ipv4=None, addresses=None):
        shared = local.module("dns_installer_fixture", ROOT / "packaging/server/bundle/server_install.py")
        host = local._local_host(shared, simulator_ipv4=simulator_ipv4)
        assets, recovery = self.base / "dns-assets", self.base / "dns-recovery"
        assets.mkdir(mode=0o700, exist_ok=True)
        recovery.mkdir(mode=0o700, exist_ok=True)
        config = self.base / "dns-config.json"
        config.write_text(json.dumps({
            "apiUrl": "https://api.console.vps-sim.example.com",
            "consoleUrl": "https://console.vps-sim.example.com",
            "apiHostname": "api.console.vps-sim.example.com",
            "consoleHostname": "console.vps-sim.example.com",
            "appDomain": "apps.vps-sim.example.com",
        }))
        (assets / "bundle.tar.gz").write_bytes(b"fixture")
        (assets / "server-manifest.json").write_text(json.dumps({
            "releaseTag": "server-v0.0.1-local.1", "serverVersion": "0.0.1-local.1",
            "sourceRevision": "a" * 40, "images": {}, "dependencies": {},
            "configurationSchemaVersion": 1, "identitySchemaVersion": 1,
            "applicationMigration": "fixture",
            "bundle": {"name": "bundle.tar.gz", "sha256": "b" * 64}, "files": {},
            "artifactTrust": local.TRUST, "sourceArchiveSha256": "c" * 64,
        }))
        args = argparse.Namespace(tag="server-v0.0.1-local.1", assets_dir=assets, root=self.base / "install",
                                  config=config, recovery_dir=recovery,
                                  public_address=["192.168.64.10"] if addresses is None else addresses,
                                  command="install", token_output_name=None, defer_dns=True, sha256="c" * 64)
        # Host ownership and Docker are fixture-only; the actual installer preflight and DNS policy run.
        with mock.patch.object(shared, "protected"):
            subject = local._local_installer(shared, args, host, "linux/arm64", {"sourceRevision": "a" * 40}, self.base)
        return shared, host, subject

    def run_preflight(self, shared, host, subject, answers):
        def resolve(name, port, *, type):
            value = answers[name]
            if isinstance(value, Exception):
                raise value
            return [(socket.AF_INET6 if ":" in address else socket.AF_INET, type, 0, "",
                     (address, port, 0, 0) if ":" in address else (address, port))
                    for address in value]

        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(shared, "protected"))
            stack.enter_context(mock.patch.object(host, "tools", return_value={"DockerRootDir": str(self.base)}))
            stack.enter_context(mock.patch.object(host, "resources"))
            stack.enter_context(mock.patch.object(host, "conflicts", return_value=set()))
            stack.enter_context(mock.patch.object(host, "ports"))
            resolver = stack.enter_context(mock.patch.object(shared.socket, "getaddrinfo", side_effect=resolve))
            result = subject.preflight()
            return result, resolver.call_count

    @staticmethod
    def dns_answers(api, console):
        return {"api.console.vps-sim.example.com": api, "console.vps-sim.example.com": console}

    def test_explicit_private_pin_reaches_real_local_source_preflight(self):
        for address in ("10.0.2.15", "172.16.0.1", "172.31.255.254", "192.168.64.10"):
            with self.subTest(address=address):
                shared, host, subject = self.preflight_fixture(address, [address])
                result, calls = self.run_preflight(shared, host, subject,
                                                   self.dns_answers([address], [address]))
                self.assertEqual("preflight_passed", result["state"])
                self.assertEqual(2, calls)
                self.assertFalse(subject.root.exists())

    def test_ordinary_local_source_rejects_private_ipv4_even_with_simulator_environment(self):
        with mock.patch.dict(os.environ, {"SELFRUN_VPS_SIM_HETZNER_API": "http://127.0.0.1:12345/v1/",
                                          "SELFRUN_VPS_SIM_PRIVATE_IP": "192.168.64.10",
                                          "SELFRUN_VPS_SIMULATOR": "true"}):
            shared, host, subject = self.preflight_fixture()
            with self.assertRaisesRegex(shared.InstallError, "public"):
                self.run_preflight(shared, host, subject,
                                   self.dns_answers(["192.168.64.10"], ["192.168.64.10"]))
            self.assertFalse(subject.root.exists())

    def test_ordinary_local_source_keeps_public_dns_preflight(self):
        shared, host, subject = self.preflight_fixture(addresses=["8.8.8.8"])
        result, calls = self.run_preflight(shared, host, subject,
                                           self.dns_answers(["8.8.8.8"], ["8.8.8.8"]))
        self.assertEqual("preflight_passed", result["state"])
        self.assertEqual(2, calls)

    def test_simulator_pin_is_only_a_canonical_private_ipv4_and_must_match_the_recorded_target(self):
        shared = local.module("invalid_dns_installer_fixture", ROOT / "packaging/server/bundle/server_install.py")
        for invalid in ("", "127.0.0.1", "0.0.0.0", "169.254.1.1", "192.0.2.1",
                        "100.64.0.1", "8.8.8.8", "::1", "192.168.064.10"):
            with self.subTest(pin=invalid), self.assertRaises(shared.InstallError):
                local._local_host(shared, simulator_ipv4=invalid)
        for addresses in ([], ["192.168.64.11"], ["192.168.64.10", "192.168.64.11"],
                          ["192.168.64.10", "192.168.64.10"], ["::ffff:192.168.64.10"]):
            with self.subTest(addresses=addresses):
                shared, host, subject = self.preflight_fixture("192.168.64.10", addresses)
                with self.assertRaises(shared.InstallError):
                    self.run_preflight(shared, host, subject,
                                       self.dns_answers(["192.168.64.10"], ["192.168.64.10"]))
                self.assertFalse(subject.root.exists())

    def test_simulator_preflight_rejects_unexpected_a_and_aaaa_answers(self):
        for api, console in ((["192.168.64.11"], ["192.168.64.10"]),
                             (["192.168.64.10"], ["192.168.64.10", "192.168.64.11"]),
                             (["192.168.64.10", "::1"], ["192.168.64.10"]),
                             (["192.168.64.10"], ["192.168.64.10", "::ffff:192.168.64.10"]),
                             (socket.gaierror(), ["192.168.64.11"])):
            with self.subTest(api=api, console=console):
                shared, host, subject = self.preflight_fixture("192.168.64.10")
                with self.assertRaises(shared.InstallError):
                    self.run_preflight(shared, host, subject, self.dns_answers(api, console))
                self.assertFalse(subject.root.exists())

    def test_missing_dns_remains_deferred_without_claiming_readiness(self):
        shared, host, subject = self.preflight_fixture("192.168.64.10")
        result, calls = self.run_preflight(shared, host, subject,
                                           self.dns_answers(socket.gaierror(), ["192.168.64.10"]))
        self.assertEqual("awaiting_dns_tls", result["state"])
        self.assertEqual(2, calls)
        self.assertFalse(subject.root.exists())

    def test_preflight_resume_rejects_changed_archive_or_recorded_target(self):
        shared, host, subject = self.preflight_fixture("192.168.64.10")
        with mock.patch.object(shared, "protected"):
            subject.initialize_state()
        state_path = subject.root / "installation.json"
        original = state_path.read_bytes()
        answers = self.dns_answers(["192.168.64.10"], ["192.168.64.10"])
        self.assertEqual("preflight_passed", self.run_preflight(shared, host, subject, answers)[0]["state"])

        subject.args.sha256 = "d" * 64
        with mock.patch.object(shared, "protected"), mock.patch.object(host, "tools") as tools:
            with self.assertRaisesRegex(ValueError, "artifact authority"):
                subject.preflight()
            tools.assert_not_called()
        subject.args.sha256 = "c" * 64
        subject.args.public_address = ["192.168.64.11"]
        with mock.patch.object(shared, "protected"), mock.patch.object(host, "tools") as tools:
            with self.assertRaisesRegex(shared.InstallError, "Resume must use"):
                subject.preflight()
            tools.assert_not_called()
        self.assertEqual(original, state_path.read_bytes())

    def test_simulator_flags_are_not_accepted_by_the_local_source_entrypoint(self):
        arguments = ["local_source.py", "install", "--archive", "/unused/source.tar.gz",
                     "--sha256", "a" * 64, "--tag", "server-v0.0.1-local.1",
                     "--config", "/unused/config.json", "--recovery-dir", "/unused/recovery",
                     "--public-address", "192.168.64.10", "--vps-simulator-ipv4", "192.168.64.10"]
        with mock.patch.object(sys, "argv", arguments), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as error:
                local.main()
        self.assertEqual(2, error.exception.code)

    def reviewed(self, version="0.0.1-local.1", directory=None):
        path = self.archive(version=version)
        expected = local.digest(path)
        target = self.base / "operation/assets" / (directory or expected)
        target.mkdir(parents=True)
        return path.rename(target / "source.tar.gz"), expected

    @contextlib.contextmanager
    def root_owned(self, writable=None):
        # Fixture-only: model the dedicated host's root-owned, non-writable input ancestors.
        original = Path.lstat

        def lstat(path):
            fields = list(original(path))
            fields[4] = 0
            fields[0] = fields[0] & ~0o022 | (0o020 if path == writable else 0)
            return os.stat_result(fields)

        with mock.patch.object(Path, "lstat", lstat):
            yield

    def test_maintenance_source_requires_the_reviewed_content_addressed_local_archive(self):
        archive, expected = self.reviewed()
        operation = self.base / "operation"
        with self.root_owned():
            self.assertEqual("0.0.1-local.1", local._maintenance_source(archive, expected, operation)["serverVersion"])
            self.assertTrue((archive.parent / "source/selfrun-local-source.json").is_file())
            for value, message in (("A" * 64, "explicit source SHA256"), (None, "explicit source SHA256"),
                                   ("b" * 64, "content-addressed")):
                with self.subTest(sha256=value), self.assertRaisesRegex(ValueError, message):
                    local._maintenance_source(archive, value, operation)
        with self.root_owned(writable=archive.parent), self.assertRaisesRegex(ValueError, "root-owned"):
            local._maintenance_source(archive, expected, operation)

    def test_maintenance_source_never_trusts_an_unreviewed_hash_or_release_version(self):
        archive, _ = self.reviewed(directory="b" * 64)
        operation = self.base / "operation"
        with self.root_owned(), self.assertRaisesRegex(ValueError, "SHA256"):
            local._maintenance_source(archive, "b" * 64, operation)
        self.assertFalse((archive.parent / "source").exists())
        archive.unlink()
        archive.parent.rmdir()
        archive, expected = self.reviewed(version="0.0.1")
        with self.root_owned(), self.assertRaisesRegex(ValueError, "X.Y.Z-local.N"):
            local._maintenance_source(archive, expected, operation)

    def test_maintenance_hash_binding_requires_restated_installed_source_for_upgrade(self):
        operation, old, new = self.base / "operation", "a" * 64, "b" * 64
        installed = {"artifactTrust": local.TRUST, "sourceArchiveSha256": old}
        self.assertEqual(operation / "assets" / old / "local-assets",
                         local._maintenance_previous("upgrade", installed, new, old, operation))
        for previous, state in ((None, installed), (new, installed), ("c" * 64, installed),
                                (old, None), (old.upper(), installed)):
            with self.subTest(previous=previous), self.assertRaisesRegex(ValueError, "--previous-source-sha256 equal"):
                local._maintenance_previous("upgrade", state, new, previous, operation)
        with self.assertRaisesRegex(ValueError, "--previous-source-sha256 equal"):
            local._maintenance_previous("upgrade", installed, old, old, operation)
        self.assertIsNone(local._maintenance_previous("backup", installed, old, None, operation))
        self.assertIsNone(local._maintenance_previous("restore", installed, new, None, operation))
        self.assertIsNone(local._maintenance_previous("restore", None, new, None, operation))
        with self.assertRaisesRegex(ValueError, "only for upgrade"):
            local._maintenance_previous("restore", installed, new, old, operation)
        with self.assertRaisesRegex(ValueError, "installed reviewed source"):
            local._maintenance_previous("backup", installed, new, None, operation)
        with self.assertRaisesRegex(ValueError, "Only a local-source installation"):
            local._maintenance_previous("status", {"releaseTag": "server-v0.1.0"}, old, None, operation)

    def test_maintenance_installer_refuses_signed_or_differently_sourced_bundles(self):
        shared, host, subject = self.preflight_fixture()
        with mock.patch.object(shared, "protected"):
            maintained = local._local_maintenance_installer(shared, subject.args, host, "linux/arm64", self.base)
        self.assertEqual(local.TRUST, maintained.artifact_trust)
        maintained.load_state()
        signed = {key: value for key, value in maintained.manifest.items()
                  if key not in ("artifactTrust", "sourceArchiveSha256")}
        for manifest in (signed, dict(signed, artifactTrust=local.TRUST, sourceArchiveSha256="bad")):
            with self.assertRaisesRegex(ValueError, "not an operator-pinned local-source artifact"):
                maintained.load_state(manifest=manifest)

    def test_maintenance_entrypoint_offers_no_schedule_stop_or_remove(self):
        for operation in ("schedule-backup", "schedule-recovery-backup", "stop", "remove"):
            arguments = ["local_source.py", "maintenance", operation, "--source-archive", "/unused/source.tar.gz",
                         "--sha256", "a" * 64, "--tag", "server-v0.0.1-local.1",
                         "--config", "/unused/config.json", "--recovery-dir", "/unused/recovery",
                         "--public-address", "192.0.2.10"]
            with self.subTest(operation=operation), mock.patch.object(sys, "argv", arguments), \
                    contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                local.main()
            self.assertEqual(2, error.exception.code)

    def test_local_package_pins_content_ids_and_refuses_changed_replay(self):
        release = local.module("local_release_fixture", ROOT / "scripts/server-release/release.py")
        metadata = {"serverVersion": "0.0.1-local.1", "sourceRevision": "a" * 40,
                    "cliCompatibility": {"protocolVersion": 1, "minimumVersion": None,
                                         "maximumExclusiveVersion": None, "sourceRevisions": ["a" * 40]}}
        images = {name: "sha256:" + str(index) * 64
                  for index, name in enumerate(("api", "dashboard", "worker"), 1)}
        output = self.base / "assets"
        manifest = local.package_native(ROOT, output, metadata, images, "d" * 64, "linux/amd64", release)
        self.assertEqual(local.TRUST, manifest["artifactTrust"])
        self.assertEqual(["linux/amd64"], manifest["architectures"])
        self.assertEqual("d" * 64, manifest["sourceArchiveSha256"])
        self.assertEqual(images, manifest["images"])
        with tarfile.open(output / manifest["bundle"]["name"]) as archive:
            compose = archive.extractfile("compose.yml").read().decode()
            self.assertNotIn("ghcr.io/muniperez/selfrun-", compose)
            self.assertIn(images["api"], compose)
        self.assertEqual(manifest, local.package_native(ROOT, output, metadata, images, "d" * 64, "linux/amd64", release))
        with self.assertRaisesRegex(ValueError, "Existing local assets differ"):
            local.package_native(ROOT, output, metadata, images, "e" * 64, "linux/amd64", release)
