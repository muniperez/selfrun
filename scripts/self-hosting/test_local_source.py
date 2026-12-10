import argparse
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import socket
import subprocess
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

    def test_simulator_ipv4_is_explicit_and_maintenance_may_only_restate_it(self):
        common = ["--sha256", "a" * 64, "--tag", "server-v0.0.1-local.1",
                  "--config", "/unused/config.json", "--recovery-dir", "/unused/recovery",
                  "--public-address", "192.168.64.10"]
        install = ["local_source.py", "install", "--archive", "/unused/source.tar.gz", *common]
        for extra, expected in (([], None), (["--vps-simulator-ipv4", "192.168.64.10"], "192.168.64.10")):
            with self.subTest(extra=extra), mock.patch.object(sys, "argv", install + extra), \
                    mock.patch.object(local, "install", return_value=0) as run, mock.patch.object(local.os, "umask"):
                self.assertEqual(0, local.main())
                self.assertEqual(expected, run.call_args.args[0].vps_simulator_ipv4)
        # Maintenance parses it (bound to an installed simulator target in `_maintenance_simulator`) once only.
        maintenance = ["local_source.py", "maintenance", "status", "--source-archive", "/unused/source.tar.gz",
                       *common, "--vps-simulator-ipv4", "192.168.64.10"]
        with mock.patch.object(sys, "argv", maintenance), mock.patch.object(local, "maintain", return_value=0) as run, \
                mock.patch.object(local.os, "umask"):
            self.assertEqual(0, local.main())
        self.assertEqual("192.168.64.10", run.call_args.args[0].vps_simulator_ipv4)
        with mock.patch.object(sys, "argv", maintenance + ["--vps-simulator-ipv4", "192.168.64.10"]), \
                contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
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

    def test_guided_source_version_is_accepted_only_for_its_exact_commit(self):
        archive, expected = self.reviewed(version="0.0.1-local." + "a" * 40)
        with self.root_owned():
            result = local._maintenance_source(archive, expected, self.base / "operation")
        self.assertEqual("a" * 40, result["sourceRevision"])
        archive, expected = self.reviewed(version="0.0.1-local." + "b" * 40)
        with self.root_owned(), self.assertRaisesRegex(ValueError, "must match its source revision"):
            local._maintenance_source(archive, expected, self.base / "operation")

    def test_validation_refusal_reaches_the_operator_without_a_traceback(self):
        result = subprocess.run(
            [sys.executable, "-B", str(Path(local.__file__)), "package", "--root", str(self.base),
             "--output", str(self.base / "unused.tar.gz"), "--version", "1.0.0"],
            capture_output=True, text=True)
        self.assertEqual(1, result.returncode)
        self.assertIn("Use a distinct prerelease version", result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        self.assertFalse((self.base / "unused.tar.gz").exists())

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


class TestAcmeTests(unittest.TestCase):
    DIRECTORY = "https://pebble.vps-sim.example.com:14000/dir"

    def setUp(self):
        artifacts = ROOT / ".local/artifacts/local-source-tests"
        artifacts.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=artifacts)
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.release = local.module("acme_release_fixture", ROOT / "scripts/server-release/release.py")
        self.ca = self.certificate("directory-ca", True)

    def certificate(self, name, authority):
        config = self.base / (name + ".cnf")
        config.write_text("[req]\nprompt=no\ndistinguished_name=dn\nx509_extensions=ext\n[dn]\nCN=" + name
                          + "\n[ext]\nbasicConstraints=critical,CA:" + ("TRUE" if authority else "FALSE") + "\n")
        subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1",
                        "-nodes", "-days", "1", "-config", str(config), "-keyout", str(self.base / (name + ".key")),
                        "-out", str(self.base / (name + ".pem"))], check=True, capture_output=True)
        return self.base / (name + ".pem")

    def options(self, directory=DIRECTORY, ca=None, sha256=None):
        ca = self.ca if ca is None else ca
        return argparse.Namespace(test_acme_directory=directory, test_acme_directory_ca=ca,
                                  test_acme_directory_ca_sha256=local.digest(ca) if sha256 is None else sha256)

    def package(self, output, test_acme=None):
        metadata = {"serverVersion": "0.0.1-local.1", "sourceRevision": "a" * 40,
                    "cliCompatibility": {"protocolVersion": 1, "minimumVersion": None,
                                         "maximumExclusiveVersion": None, "sourceRevisions": ["a" * 40]}}
        images = {name: "sha256:" + str(index) * 64 for index, name in enumerate(("api", "dashboard", "worker"), 1)}
        return local.package_native(ROOT, self.base / output, metadata, images, "d" * 64,
                                    "linux/arm64", self.release, test_acme)

    @staticmethod
    def bundle(output, manifest):
        with tarfile.open(output / manifest["bundle"]["name"]) as archive:
            return {member.name: archive.extractfile(member).read() for member in archive}

    def test_default_local_source_keeps_default_issuers_and_ignores_unrelated_environment(self):
        none = argparse.Namespace(test_acme_directory=None, test_acme_directory_ca=None,
                                  test_acme_directory_ca_sha256=None)
        with mock.patch.dict(os.environ, {"SELFRUN_TEST_ACME_DIRECTORY": self.DIRECTORY,
                                          "ACME_CA": self.DIRECTORY, "SELFRUN_VPS_SIMULATOR": "true"}):
            self.assertIsNone(local.test_acme_input(none))
            manifest = self.package("default")
        files = self.bundle(self.base / "default", manifest)
        self.assertNotIn("testAcme", manifest)
        self.assertNotIn(self.release.TEST_ACME_FILE, files)
        self.assertEqual((ROOT / "packaging/server/bundle/Caddyfile").read_bytes(), files["Caddyfile"])
        self.assertNotIn(b"acme", files["Caddyfile"] + files["compose.yml"])

    def test_options_are_explicit_complete_hash_pinned_and_a_single_ca_certificate(self):
        identity, data = local.test_acme_input(self.options())
        self.assertEqual({"directory": self.DIRECTORY, "directoryCaSha256": local.digest(self.ca)}, identity)
        self.assertEqual(self.ca.read_bytes(), data)
        leaf = self.certificate("leaf", False)
        bundle = self.base / "with-key.pem"
        bundle.write_bytes(self.ca.read_bytes() + (self.base / "directory-ca.key").read_bytes())
        two = self.base / "two.pem"
        two.write_bytes(self.ca.read_bytes() + self.certificate("other-ca", True).read_bytes())
        relative = Path(os.path.relpath(self.ca))
        for name, options in (
                ("partial", argparse.Namespace(test_acme_directory=self.DIRECTORY, test_acme_directory_ca=None,
                                               test_acme_directory_ca_sha256=None)),
                ("wrong hash", self.options(sha256="e" * 64)),
                ("http", self.options("http://pebble.vps-sim.example.com:14000/dir")),
                ("userinfo", self.options("https://user@pebble.vps-sim.example.com/dir")),
                ("query", self.options(self.DIRECTORY + "?x=1")),
                ("injection", self.options(self.DIRECTORY + "\n}\nhttp://x {")),
                ("no path", self.options("https://pebble.vps-sim.example.com:14000")),
                ("relative", self.options(ca=relative, sha256=local.digest(self.ca))),
                ("leaf", self.options(ca=leaf)),
                ("private key", self.options(ca=bundle)),
                ("two certificates", self.options(ca=two))):
            with self.subTest(name), self.assertRaises(ValueError):
                local.test_acme_input(options)

    def test_test_ca_is_hash_bound_into_the_local_bundle_before_inventory(self):
        test_acme = local.test_acme_input(self.options())
        manifest = self.package("acme", test_acme)
        files = self.bundle(self.base / "acme", manifest)
        name = self.release.TEST_ACME_FILE
        self.assertEqual(test_acme[0], manifest["testAcme"])
        self.assertEqual(test_acme[0], json.loads(files["server-release.json"])["testAcme"])
        self.assertEqual(self.ca.read_bytes(), files[name])
        self.assertEqual({key: hashlib.sha256(value).hexdigest() for key, value in files.items()}, manifest["files"])
        self.assertTrue(files["Caddyfile"].startswith(
            f"{{\n\tacme_ca {self.DIRECTORY}\n\tacme_ca_root /etc/caddy/{name}\n}}\n\n".encode()))
        self.assertTrue(files["Caddyfile"].endswith((ROOT / "packaging/server/bundle/Caddyfile").read_bytes()))
        self.assertEqual(1, files["compose.yml"].count(f"- ./{name}:/etc/caddy/{name}:ro\n".encode()))
        worker = files["compose.yml"].decode().split("\n  worker:\n", 1)[1].split("\n  caddy:\n", 1)[0]
        self.assertIn(f"      Worker__Pipeline__TestAcmeDirectory: {self.DIRECTORY}\n", worker)
        self.assertIn(f"      Worker__Pipeline__TestAcmeDirectoryCaFile: {local.WORKER_TEST_ACME}\n", worker)
        self.assertIn(f"      Worker__Pipeline__TestAcmeDirectoryCaSha256: {test_acme[0]['directoryCaSha256']}\n", worker)
        self.assertIn(f"      - ./{name}:{local.WORKER_TEST_ACME}:ro\n", worker)
        self.assertEqual(3, files["compose.yml"].count(b"TestAcme"))
        # A resumed package with different or absent test ACME inputs never replaces the reviewed assets.
        self.assertEqual(manifest, self.package("acme", test_acme))
        other = local.test_acme_input(self.options(self.DIRECTORY.replace("14000", "14001")))
        for replay in (None, other):
            with self.subTest(replay=replay), self.assertRaisesRegex(ValueError, "Existing local assets differ"):
                self.package("acme", replay)

    def installer(self, output, manifest):
        shared = local.module("acme_installer_fixture", ROOT / "packaging/server/bundle/server_install.py")
        recovery = self.base / "recovery"
        recovery.mkdir(mode=0o700, exist_ok=True)
        config = self.base / "config.json"
        config.write_text(json.dumps({
            "apiUrl": "https://api.console.vps-sim.example.com", "consoleUrl": "https://console.vps-sim.example.com",
            "apiHostname": "api.console.vps-sim.example.com", "consoleHostname": "console.vps-sim.example.com",
            "appDomain": "apps.vps-sim.example.com"}))
        args = argparse.Namespace(tag=manifest["releaseTag"], assets_dir=self.base / output,
                                  root=self.base / "install", config=config, recovery_dir=recovery,
                                  public_address=["192.168.64.10"], command="install", token_output_name=None,
                                  defer_dns=True, sha256="d" * 64)
        with mock.patch.object(shared, "protected"):
            subject = local._local_installer(shared, args, local._local_host(shared), "linux/arm64",
                                             {"sourceRevision": "a" * 40}, self.base)
        return shared, subject

    def test_tampered_test_acme_bundle_fails_installed_inventory(self):
        manifest = self.package("acme", local.test_acme_input(self.options()))
        shared, subject = self.installer("acme", manifest)
        with mock.patch.object(shared, "protected"):
            subject.initialize_state()
            subject.extract()
            self.assertEqual(manifest["testAcme"], subject.state["testAcme"])
            bundle = subject.root / "bundle"
            for name in ("Caddyfile", self.release.TEST_ACME_FILE, "compose.yml"):
                original = (bundle / name).read_bytes()
                with self.subTest(name=name):
                    (bundle / name).write_bytes(original.replace(b"acme", b"acmx").replace(b"MI", b"MJ", 1))
                    with self.assertRaisesRegex(shared.InstallError, "differs from the signed release"):
                        subject.verify_installed_bundle()
                    (bundle / name).write_bytes(original)
            subject.verify_installed_bundle()
            (bundle / self.release.TEST_ACME_FILE).unlink()
            with self.assertRaisesRegex(shared.InstallError, "incomplete"):
                subject.verify_installed_bundle()

    def test_resume_cannot_add_remove_or_switch_the_test_authority(self):
        manifest = self.package("acme", local.test_acme_input(self.options()))
        default = self.package("default")
        shared, subject = self.installer("acme", manifest)
        with mock.patch.object(shared, "protected"):
            subject.initialize_state()
            subject.state = None
            subject.load_state()
            for changed in (default | {"bundle": manifest["bundle"]},
                            manifest | {"testAcme": manifest["testAcme"] | {"directoryCaSha256": "e" * 64}}):
                with self.subTest(changed=changed.get("testAcme")), \
                        self.assertRaisesRegex(shared.InstallError, "never switch certificate authority"):
                    subject.load_state(changed)

    def test_signed_installer_refuses_test_acme_manifests_and_flags(self):
        manifest = self.package("acme", local.test_acme_input(self.options()))
        signed = {key: value for key, value in manifest.items() if key not in ("artifactTrust", "sourceArchiveSha256")}
        (self.base / "acme/server-manifest.json").write_text(json.dumps(signed))
        shared, _ = self.installer("default", self.package("default"))
        args = argparse.Namespace(**vars(_.args))
        args.assets_dir = self.base / "acme"
        with mock.patch.object(shared, "protected"), \
                self.assertRaisesRegex(shared.InstallError, "limited to operator-pinned local-source"):
            shared.Installer(args)
        for flag in ("--test-acme-directory", "--test-acme-directory-ca", "--test-acme-directory-ca-sha256"):
            with self.subTest(flag=flag), contextlib.redirect_stderr(io.StringIO()), \
                    self.assertRaises(SystemExit) as error:
                shared.main(["install", "--tag", "server-v1.0.0", "--assets-dir", "/unused", "--config", "/unused",
                             "--recovery-dir", "/unused", "--public-address", "203.0.113.1", flag, "x"])
            self.assertEqual(2, error.exception.code)


class TestHetznerTests(unittest.TestCase):
    ENDPOINT = "http://192.168.5.2:18480/v1/"

    def setUp(self):
        artifacts = ROOT / ".local/artifacts/local-source-tests"
        artifacts.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=artifacts)
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.release = local.module("hetzner_release_fixture", ROOT / "scripts/server-release/release.py")

    @staticmethod
    def options(endpoint=ENDPOINT):
        return argparse.Namespace(test_hetzner_api=endpoint)

    def package(self, output, test_hetzner=None):
        return TestAcmeTests.package(self, output) if test_hetzner is None else local.package_native(
            ROOT, self.base / output,
            {"serverVersion": "0.0.1-local.1", "sourceRevision": "a" * 40,
             "cliCompatibility": {"protocolVersion": 1, "minimumVersion": None,
                                  "maximumExclusiveVersion": None, "sourceRevisions": ["a" * 40]}},
            {name: "sha256:" + str(index) * 64 for index, name in enumerate(("api", "dashboard", "worker"), 1)},
            "d" * 64, "linux/arm64", self.release, None, test_hetzner)

    installer = TestAcmeTests.installer

    def test_absent_option_and_ambient_environment_never_route_providers(self):
        with mock.patch.dict(os.environ, {"Hetzner__BaseUrl": self.ENDPOINT, "SELFRUN_VPS_SIM_HETZNER_API":
                                          "http://127.0.0.1:18480/v1/", "Hetzner__SimulatorOnly": "true"}):
            self.assertIsNone(local.test_hetzner_input(self.options(None)))
            manifest = self.package("default")
        files = TestAcmeTests.bundle(self.base / "default", manifest)
        self.assertNotIn("testHetzner", manifest)
        self.assertNotIn(b"Hetzner", files["compose.yml"])

    def test_endpoint_must_be_canonical_private_plain_http_v1(self):
        self.assertEqual({"baseUrl": "http://10.0.2.2:1/v1/"}, local.test_hetzner_input(self.options("http://10.0.2.2:1/v1/")))
        for endpoint in ("", "https://192.168.5.2:18480/v1/", "http://192.168.5.2/v1/", "http://192.168.5.2:18480/v1",
                         "http://192.168.5.2:18480/v2/", "http://192.168.5.2:0/v1/", "http://192.168.5.2:65536/v1/",
                         "http://127.0.0.1:18480/v1/", "http://169.254.169.254:80/v1/", "http://0.0.0.0:80/v1/",
                         "http://8.8.8.8:80/v1/", "http://198.18.0.1:80/v1/", "http://192.168.005.2:80/v1/",
                         "http://api.hetzner.cloud:80/v1/", "http://user@192.168.5.2:80/v1/",
                         "http://192.168.5.2:80/v1/?x=1", "http://192.168.5.2:80/v1/\n  Extra: x", "HTTP://10.0.0.1:80/v1/"):
            with self.subTest(endpoint=endpoint), self.assertRaises(ValueError):
                local.test_hetzner_input(self.options(endpoint))

    def test_endpoint_is_hash_bound_into_api_and_worker_environment(self):
        identity = local.test_hetzner_input(self.options())
        manifest = self.package("sim", identity)
        files = TestAcmeTests.bundle(self.base / "sim", manifest)
        self.assertEqual(identity, manifest["testHetzner"])
        self.assertEqual(identity, json.loads(files["server-release.json"])["testHetzner"])
        self.assertEqual({key: hashlib.sha256(value).hexdigest() for key, value in files.items()}, manifest["files"])
        compose = files["compose.yml"].decode()
        self.assertEqual(1, compose.count(f"  Hetzner__BaseUrl: {self.ENDPOINT}\n"))
        self.assertEqual(1, compose.count('  Hetzner__SimulatorOnly: "true"\n'))
        self.assertEqual(manifest, self.package("sim", identity))
        for replay in (None, local.test_hetzner_input(self.options("http://192.168.5.2:18481/v1/"))):
            with self.subTest(replay=replay), self.assertRaisesRegex(ValueError, "Existing local assets differ"):
                self.package("sim", replay)
        rendered = subprocess.run(["python3", "-c", "import sys,json,yaml;print(json.dumps(yaml.safe_load(sys.stdin)))"],
                                  input=compose, capture_output=True, text=True)
        if rendered.returncode != 0:
            self.skipTest("PyYAML is unavailable to render service environments.")
        services = json.loads(rendered.stdout)["services"]
        for name in ("api", "worker"):
            self.assertEqual(self.ENDPOINT, services[name]["environment"]["Hetzner__BaseUrl"])
            self.assertEqual("true", services[name]["environment"]["Hetzner__SimulatorOnly"])
        for name in ("api-migrate", "api-bootstrap", "dashboard", "caddy"):
            self.assertNotIn("Hetzner__BaseUrl", json.dumps(services[name]))

    def test_tampered_bundle_and_changed_resume_fail(self):
        manifest = self.package("sim", local.test_hetzner_input(self.options()))
        shared, subject = self.installer("sim", manifest)
        with mock.patch.object(shared, "protected"):
            subject.initialize_state()
            subject.extract()
            self.assertEqual(manifest["testHetzner"], subject.state["testHetzner"])
            compose = subject.root / "bundle/compose.yml"
            original = compose.read_bytes()
            compose.write_bytes(original.replace(b"192.168.5.2", b"192.168.5.3"))
            with self.assertRaisesRegex(shared.InstallError, "differs from the signed release"):
                subject.verify_installed_bundle()
            compose.write_bytes(original)
            subject.verify_installed_bundle()
            subject.state = None
            subject.load_state()
            default = self.package("default")
            for changed in (default | {"bundle": manifest["bundle"]},
                            manifest | {"testHetzner": {"baseUrl": "http://192.168.5.2:18481/v1/"}}):
                with self.subTest(changed=changed.get("testHetzner")), \
                        self.assertRaisesRegex(shared.InstallError, "never switch provider endpoint"):
                    subject.load_state(changed)

    def test_signed_installer_refuses_manifest_field_and_flag(self):
        manifest = self.package("sim", local.test_hetzner_input(self.options()))
        signed = {key: value for key, value in manifest.items() if key not in ("artifactTrust", "sourceArchiveSha256")}
        (self.base / "sim/server-manifest.json").write_text(json.dumps(signed))
        shared, default = self.installer("default", self.package("default"))
        args = argparse.Namespace(**vars(default.args))
        args.assets_dir = self.base / "sim"
        with mock.patch.object(shared, "protected"), \
                self.assertRaisesRegex(shared.InstallError, "Hetzner emulator routing is limited to operator-pinned"):
            shared.Installer(args)
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
            shared.main(["install", "--tag", "server-v1.0.0", "--assets-dir", "/unused", "--config", "/unused",
                         "--recovery-dir", "/unused", "--public-address", "203.0.113.1",
                         "--test-hetzner-api", self.ENDPOINT])
        self.assertEqual(2, error.exception.code)


class MaintenanceOverlayTests(unittest.TestCase):
    DIRECTORY = TestAcmeTests.DIRECTORY
    ENDPOINT = TestHetznerTests.ENDPOINT
    setUp = TestAcmeTests.setUp
    certificate = TestAcmeTests.certificate
    options = TestAcmeTests.options

    def fixture(self, with_overlays=True):
        sha = "d" * 64
        self.fixture_number = getattr(self, "fixture_number", 0) + 1
        operation = self.base / ("operation-" + str(self.fixture_number))
        assets = operation / "assets" / sha
        assets.mkdir(parents=True, exist_ok=True)
        metadata = {"serverVersion": "0.0.1-local.1", "sourceRevision": "a" * 40,
                    "cliCompatibility": {"protocolVersion": 1, "minimumVersion": None,
                                         "maximumExclusiveVersion": None, "sourceRevisions": ["a" * 40]}}
        images = {name: "sha256:" + str(index) * 64
                  for index, name in enumerate(("api", "dashboard", "worker"), 1)}
        acme_enabled, hetzner_enabled = (with_overlays if isinstance(with_overlays, tuple)
                                         else (with_overlays, with_overlays))
        acme = local.test_acme_input(self.options()) if acme_enabled else None
        hetzner = {"baseUrl": self.ENDPOINT} if hetzner_enabled else None
        manifest = local.package_native(ROOT, assets / "local-assets", metadata, images, sha, "linux/arm64",
                                        self.release, acme, hetzner)
        installed = {"artifactTrust": local.TRUST, "sourceArchiveSha256": sha}
        installed.update({key: manifest[key] for key in ("testAcme", "testHetzner") if key in manifest})
        output = assets / "source/.local/artifacts/local-seed"
        output.mkdir(parents=True)
        (output / "images.json").write_text(json.dumps(images))
        args = argparse.Namespace(
            maintenance_operation="backup", source_archive=assets / "source.tar.gz", sha256=sha,
            tag="server-v0.0.1-local.1", config=operation / "config.json",
            recovery_dir=self.base / "recovery", public_address=["192.168.64.10"], previous_source_sha256=None,
            test_acme_directory=self.DIRECTORY if acme_enabled else None,
            test_acme_directory_ca=self.ca if acme_enabled else None,
            test_acme_directory_ca_sha256=local.digest(self.ca) if acme_enabled else None,
            test_hetzner_api=self.ENDPOINT if hetzner_enabled else None,
            backup_dir=None, archive=None, recipients_file=None, identity_file=None, output_dir=None,
            keep=None, confirm_backup_id=None, at=None, drain_timeout=1800, confirm_replace_live=None,
            confirm_operation_id=None, keep_fenced=False)
        return args, installed, metadata, images, manifest

    @contextlib.contextmanager
    def maintenance(self, installed, metadata, images, manifest, record=None):
        shared = local.module("overlay_maintenance_installer", ROOT / "packaging/server/bundle/server_install.py")
        installer = mock.Mock(manifest=manifest, state=None)
        installer.execute.return_value = {"state": "backup_saved"}
        original_exists, original_read, original_package = Path.exists, local.read_json, local.package_native
        root = Path("/opt/selfrun")

        def exists(path):
            if path == root:
                return installed is not None
            if path == root / "maintenance.json":
                return record is not None
            return original_exists(path)

        def read(path):
            if path == root / "installation.json":
                return installed
            if path == root / "maintenance.json":
                return record
            return original_read(path)

        def package(_source, *args):
            return original_package(ROOT, *args)

        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(local.os, "geteuid", return_value=0))
            stack.enter_context(mock.patch.object(local, "_maintenance_source", return_value=metadata))
            stack.enter_context(mock.patch.object(local, "module", side_effect=[shared, self.release]))
            stack.enter_context(mock.patch.object(local.platform, "machine", return_value="aarch64"))
            stack.enter_context(mock.patch.object(local, "_local_host"))
            stack.enter_context(mock.patch.object(shared, "installation_lock", return_value=contextlib.nullcontext()))
            stack.enter_context(mock.patch.object(shared, "protected"))
            stack.enter_context(mock.patch.object(local, "protected_input"))
            stack.enter_context(mock.patch.object(Path, "exists", exists))
            stack.enter_context(mock.patch.object(local, "read_json", side_effect=read))
            stack.enter_context(mock.patch.object(local, "package_native", side_effect=package))
            verify = stack.enter_context(mock.patch.object(local, "verify_images"))
            build = stack.enter_context(mock.patch.object(local, "build_images", return_value=images))
            swap = stack.enter_context(mock.patch.object(local, "build_swap"))
            stack.enter_context(mock.patch.object(local, "_local_maintenance_installer", return_value=installer))
            stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
            yield installer, verify, build, swap

    def test_exact_overlay_and_default_assets_are_reproduced_for_each_operation(self):
        for overlays in ((True, True), (False, False), (False, True)):
            for operation in ("backup", "verify-backup", "restore"):
                with self.subTest(overlays=overlays, operation=operation):
                    args, installed, metadata, images, manifest = self.fixture(overlays)
                    args.maintenance_operation = operation
                    with self.maintenance(installed, metadata, images, manifest) as (installer, _, _, _):
                        self.assertEqual(0, local.maintain(args))
                        installer.execute.assert_called_once_with()

    def test_acme_without_hetzner_fails_before_install_or_maintenance_build(self):
        args, installed, metadata, images, manifest = self.fixture((True, False))
        install_args = argparse.Namespace(**(vars(args) | {"archive": args.source_archive}))
        with mock.patch.object(local.os, "geteuid", return_value=0), \
                mock.patch.object(local, "protected_input"), mock.patch.object(local, "extract_source") as extract:
            with self.assertRaisesRegex(ValueError, "Test ACME requires --test-hetzner-api"):
                local.install(install_args)
            extract.assert_not_called()

        with self.maintenance(installed, metadata, images, manifest) as (installer, verify, build, swap):
            with self.assertRaisesRegex(ValueError, "Test ACME requires --test-hetzner-api"):
                local.maintain(args)
            installer.execute.assert_not_called()
            verify.assert_not_called()
            build.assert_not_called()
            swap.assert_not_called()

    def test_upgrade_resumes_with_recorded_previous_assets_after_switching(self):
        args, installed, metadata, images, manifest = self.fixture()
        args.maintenance_operation, args.previous_source_sha256 = "upgrade", "a" * 64
        previous = {"releaseTag": "server-v0.0.1-local.0", "artifactTrust": local.TRUST,
                    "sourceArchiveSha256": args.previous_source_sha256}
        installed["releaseTag"] = args.tag
        pending = {"fromTag": previous["releaseTag"], "toTag": args.tag, "phase": "switched",
                   "previousRelease": previous}
        for phase in ("switched", "migrating", "verified"):
            with self.subTest(phase=phase):
                record = {"pendingUpgrade": pending | {"phase": phase}}
                with self.maintenance(installed, metadata, images, manifest, record) as (installer, _, build, _):
                    with mock.patch.object(local, "_local_maintenance_installer", return_value=installer) as create:
                        self.assertEqual(0, local.maintain(args))
                    self.assertEqual(args.config.parent / "assets" / args.previous_source_sha256 / "local-assets",
                                     create.call_args.args[1].previous_assets_dir)
                    build.assert_called_once()
                    installer.execute.assert_called_once_with()

        for checkpoint in (None, pending | {"phase": "stopped"}, pending | {"phase": "unknown"},
                           pending | {"toTag": "server-v0.0.1-local.2"}, pending | {"fromTag": args.tag},
                           pending | {"previousRelease": previous | {"artifactTrust": "signed"}},
                           pending | {"previousRelease": previous | {"sourceArchiveSha256": "c" * 64}}):
            with self.subTest(checkpoint=checkpoint):
                record = {"pendingUpgrade": checkpoint}
                with self.maintenance(installed, metadata, images, manifest, record) as (installer, _, build, swap):
                    with self.assertRaisesRegex(ValueError, "requires .*previous-source-sha256|requires a matching"):
                        local.maintain(args)
                    build.assert_not_called()
                    swap.assert_not_called()
                    installer.execute.assert_not_called()

    def test_changed_missing_or_ambiguous_installed_overlays_fail_before_docker_and_fencing(self):
        args, installed, metadata, images, manifest = self.fixture()
        cases = [
            {"test_acme_directory": None, "test_acme_directory_ca": None, "test_acme_directory_ca_sha256": None},
            {"test_acme_directory_ca": None},
            {"test_acme_directory": self.DIRECTORY.replace("14000", "14001")},
            {"test_acme_directory_ca_sha256": "e" * 64},
            {"test_hetzner_api": None},
            {"test_hetzner_api": self.ENDPOINT.replace("18480", "18481")},
        ]
        other_ca = self.certificate("other-directory-ca", True)
        cases.append({"test_acme_directory_ca": other_ca, "test_acme_directory_ca_sha256": local.digest(other_ca)})
        for operation in ("backup", "verify-backup", "restore"):
            for changed in cases:
                with self.subTest(operation=operation, changed=changed):
                    candidate = argparse.Namespace(**(vars(args) | changed | {"maintenance_operation": operation}))
                    with self.maintenance(installed, metadata, images, manifest) as (installer, verify, build, swap):
                        with self.assertRaises(ValueError):
                            local.maintain(candidate)
                        installer.execute.assert_not_called()
                        verify.assert_not_called()
                        build.assert_not_called()
                        swap.assert_not_called()
        for changed in ({"testAcme": None}, {"testHetzner": None}, {"artifactTrust": "signed"}):
            with self.subTest(installed=changed):
                with self.maintenance(installed | changed, metadata, images, manifest) as (installer, _, build, _):
                    with self.assertRaises(ValueError):
                        local.maintain(args)
                    installer.execute.assert_not_called()
                    build.assert_not_called()

    def test_matching_inputs_do_not_override_altered_inventory(self):
        args, installed, metadata, images, manifest = self.fixture()
        bundle = args.source_archive.parent / "local-assets" / manifest["bundle"]["name"]
        bundle.write_bytes(b"tampered")
        for operation in ("backup", "verify-backup", "restore"):
            args.maintenance_operation = operation
            with self.subTest(operation=operation):
                with self.maintenance(installed, metadata, images, manifest) as (installer, _, _, _):
                    with self.assertRaisesRegex(ValueError, "Existing local assets differ"):
                        local.maintain(args)
                    installer.execute.assert_not_called()
        self.assertEqual(b"tampered", bundle.read_bytes())

    def test_unexpected_overlays_on_default_installation_fail_before_mutation(self):
        args, installed, metadata, images, manifest = self.fixture(False)
        for operation in ("backup", "verify-backup", "restore"):
            for changed in ({"test_acme_directory": self.DIRECTORY, "test_acme_directory_ca": self.ca,
                             "test_acme_directory_ca_sha256": local.digest(self.ca), "test_hetzner_api": self.ENDPOINT},
                            {"test_hetzner_api": self.ENDPOINT}):
                candidate = argparse.Namespace(**(vars(args) | changed | {"maintenance_operation": operation}))
                with self.subTest(operation=operation, changed=changed):
                    with self.maintenance(installed, metadata, images, manifest) as (installer, verify, build, swap):
                        with self.assertRaisesRegex(ValueError, "Restate the installed"):
                            local.maintain(candidate)
                        installer.execute.assert_not_called()
                        verify.assert_not_called()
                        build.assert_not_called()
                        swap.assert_not_called()

    def test_fresh_restore_accepts_explicit_overlays_for_authenticated_backup_checks(self):
        args, _, metadata, images, manifest = self.fixture()
        args.maintenance_operation = "restore"
        with self.maintenance(None, metadata, images, manifest) as (installer, _, _, _):
            installer.execute.return_value = {"state": "restored_fenced"}
            self.assertEqual(2, local.maintain(args))
            installer.execute.assert_called_once_with()

    def test_simulator_pin_is_restated_only_for_an_installed_simulator_target(self):
        args, installed, metadata, images, manifest = self.fixture()
        args.maintenance_operation, args.vps_simulator_ipv4 = "upgrade", "192.168.64.10"
        self.assertEqual("192.168.64.10", local._maintenance_simulator(args, installed))
        args.vps_simulator_ipv4 = None
        self.assertIsNone(local._maintenance_simulator(args, installed))
        for changed_args, changed_installed in (({}, {"testHetzner": None}), ({}, None),
                                                ({"public_address": ["192.168.64.11"]}, {}),
                                                ({"public_address": ["192.168.64.10", "192.168.64.11"]}, {})):
            candidate = argparse.Namespace(**(vars(args) | changed_args | {"vps_simulator_ipv4": "192.168.64.10"}))
            target = None if changed_installed is None else {
                key: value for key, value in (installed | changed_installed).items() if value is not None}
            with self.subTest(args=changed_args, installed=changed_installed), self.assertRaises(ValueError):
                local._maintenance_simulator(candidate, target)
        args.vps_simulator_ipv4 = "192.168.64.10"
        args.maintenance_operation = "backup"
        with self.maintenance(installed, metadata, images, manifest) as (installer, _, _, _):
            with mock.patch.object(local, "_local_host") as host:
                self.assertEqual(0, local.maintain(args))
            self.assertEqual("192.168.64.10", host.call_args.kwargs["simulator_ipv4"])
        default_args, default_installed, metadata, images, manifest = self.fixture(False)
        default_args.vps_simulator_ipv4 = "192.168.64.10"
        with self.maintenance(default_installed, metadata, images, manifest) as (installer, _, build, _):
            with self.assertRaisesRegex(ValueError, "VPS simulator target"):
                local.maintain(default_args)
            installer.execute.assert_not_called()
            build.assert_not_called()

    def test_ca_path_requires_protected_root_owned_ancestors(self):
        args, installed, _, _, _ = self.fixture()
        with LocalSourceTests.root_owned(self, writable=self.ca.parent):
            with self.assertRaisesRegex(ValueError, "root-owned"):
                local._maintenance_overlays(args, installed)

    def test_maintenance_rejects_repeated_overlay_flags(self):
        command = ["local_source.py", "maintenance", "backup", "--source-archive", "/unused/source.tar.gz",
                   "--sha256", "a" * 64, "--tag", "server-v0.0.1-local.1",
                   "--config", "/unused/config.json", "--recovery-dir", "/unused/recovery",
                   "--public-address", "192.168.64.10"]
        for flag, value in (("--test-acme-directory", self.DIRECTORY),
                            ("--test-acme-directory-ca", str(self.ca)),
                            ("--test-acme-directory-ca-sha256", local.digest(self.ca)),
                            ("--test-hetzner-api", self.ENDPOINT)):
            with self.subTest(flag=flag), mock.patch.object(sys, "argv", command + [flag, value, flag, value]), \
                    contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                local.main()
            self.assertEqual(2, error.exception.code)

    def test_maintenance_parses_explicit_overlay_options(self):
        command = ["local_source.py", "maintenance", "verify-backup", "--source-archive", "/unused/source.tar.gz",
                   "--sha256", "a" * 64, "--tag", "server-v0.0.1-local.1",
                   "--config", "/unused/config.json", "--recovery-dir", "/unused/recovery",
                   "--public-address", "192.168.64.10", "--test-acme-directory", self.DIRECTORY,
                   "--test-acme-directory-ca", str(self.ca), "--test-acme-directory-ca-sha256", local.digest(self.ca),
                   "--test-hetzner-api", self.ENDPOINT]
        with mock.patch.object(sys, "argv", command), mock.patch.object(local, "maintain", return_value=0) as run, \
                mock.patch.object(local.os, "umask"):
            self.assertEqual(0, local.main())
        args = run.call_args.args[0]
        self.assertEqual((self.DIRECTORY, self.ca, local.digest(self.ca), self.ENDPOINT),
                         (args.test_acme_directory, args.test_acme_directory_ca,
                          args.test_acme_directory_ca_sha256, args.test_hetzner_api))
