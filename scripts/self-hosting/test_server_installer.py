import argparse
import contextlib
import errno
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import unittest
from unittest import mock
import urllib.error


ROOT = Path(__file__).resolve().parents[2]
BUNDLE = ROOT / "packaging/server/bundle"
ARTIFACTS = ROOT / ".local/artifacts/t43/tests"
SPEC = importlib.util.spec_from_file_location("server_install", BUNDLE / "server_install.py")
installer = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(installer)


class FixtureHost:
    def __init__(self):
        self.dns_ready = True
        self.conflict = False

    def tools(self):
        return {"DockerRootDir": str(ARTIFACTS)}

    def resources(self, *args):
        pass

    def conflicts(self, state):
        installer.require(not self.conflict, "Existing populated volume.")
        return set()

    def ports(self, owned):
        pass

    def dns(self, config, addresses):
        return self.dns_ready


class FixtureInstaller(installer.Installer):
    """Simulated command adapter: never starts, pulls or mutates a real container."""

    def __init__(self, args, host):
        super().__init__(args, host)
        self.events = []
        self.fail_migration = False
        self.bootstrap_state = "required"

    def pull_verified_images(self):
        self.events.append("verify-and-pull")

    def openbao(self):
        self.events.append("openbao")

    def compose(self, *arguments, **kwargs):
        self.events.append(arguments)
        if "api-migrate" in arguments and self.fail_migration:
            raise installer.InstallError("Synthetic incomplete migration.")
        if "api-bootstrap" in arguments and "maintenance" in arguments:
            operation = arguments[arguments.index("maintenance") + 1]
            self.maintenance_input = json.loads(kwargs["input"])
            return json.dumps({"operation": operation, "result": "ok", "authority": {
                "state": "open", "epoch": 1, "localHostAuthorized": True}}).encode()
        if "api-bootstrap" in arguments:
            operation = arguments[arguments.index("bootstrap") + 1]
            if operation in ("prepare", "rotate-token"):
                name = arguments[-1].split("/")[-1]
                output = self.root / "secrets/bootstrap/output" / name
                if operation == "rotate-token" or not output.exists():
                    installer.exclusive(output, b"synthetic-token-never-logged")
            return json.dumps({"state": self.bootstrap_state}).encode()
        return b""

    def readiness(self):
        return {"state": "ready" if self.bootstrap_state == "ready" else "awaiting_operator"}


class InstallerTests(unittest.TestCase):
    def setUp(self):
        ARTIFACTS.mkdir(parents=True, exist_ok=True)
        ignored = subprocess.run(["git", "check-ignore", str(ARTIFACTS)], cwd=ROOT, capture_output=True)
        self.assertEqual(0, ignored.returncode, "Generated fixtures must be ignored.")
        self.temp = tempfile.TemporaryDirectory(prefix="installer-", dir=ARTIFACTS)
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        os.chmod(self.base, 0o700)
        # The shared workspace itself is group-writable. Simulate a dedicated host's
        # protected ancestor boundary without changing shared filesystem permissions.
        patcher = mock.patch.object(installer, "path_chain", side_effect=self.fixture_chain)
        patcher.start()
        self.addCleanup(patcher.stop)
        original_stat = Path.stat

        def fixture_stat(path, *args, **kwargs):
            info = original_stat(path, *args, **kwargs)
            if path.is_relative_to(self.base):
                fields = list(info)
                fields[4] = 0
                return os.stat_result(fields)
            return info

        owner = mock.patch.object(Path, "stat", fixture_stat)
        owner.start()
        self.addCleanup(owner.stop)
        self.assets = self.base / "assets"
        self.recovery = self.base / "recovery"
        self.assets.mkdir(mode=0o700)
        self.recovery.mkdir(mode=0o700)
        self.config = self.base / "input.json"
        self.write(self.config, json.dumps({
            "apiUrl": "https://api.cloud.example.com", "consoleUrl": "https://cloud.example.com",
            "apiHostname": "api.cloud.example.com", "consoleHostname": "cloud.example.com",
            "appDomain": "apps.example.com",
        }).encode())
        self.payload = {
            "images.env": b"synthetic\n", "compose.yml": b"services: {}\n",
            "server_install.py": b"class InstallError(Exception): pass\ndef main(args): return 0\n",
        }
        archive = self.assets / "selfrun-server-0.1.0.tar.gz"
        with tarfile.open(archive, "w:gz") as target:
            for name, data in self.payload.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        os.chmod(archive, 0o600)
        self.manifest = {
            "releaseTag": "server-v0.1.0", "serverVersion": "0.1.0", "sourceRevision": "a" * 40,
            "images": {"api": "example.test/api@sha256:" + "a" * 64},
            "dependencies": {"postgres": "example.test/postgres@sha256:" + "b" * 64},
            "configurationSchemaVersion": 1, "identitySchemaVersion": 1, "applicationMigration": "synthetic",
            "bundle": {"name": archive.name, "sha256": hashlib.sha256(archive.read_bytes()).hexdigest()},
            "files": {name: hashlib.sha256(data).hexdigest() for name, data in self.payload.items()},
        }
        self.write(self.assets / "server-manifest.json", json.dumps(self.manifest).encode())
        self.args = argparse.Namespace(
            tag="server-v0.1.0", assets_dir=self.assets, root=self.base / "installation",
            config=self.config, recovery_dir=self.recovery, public_address=["8.8.8.8"],
            command="install", token_output_name=None,
        )
        self.host = FixtureHost()

    @staticmethod
    def write(path, data):
        installer.exclusive(path, data)

    def fixture_chain(self, path):
        return tuple(parent for parent in (path, *path.parents) if parent.is_relative_to(self.base))

    def subject(self):
        return FixtureInstaller(self.args, self.host)

    def test_explicit_partial_source_refresh_preserves_identity_and_credential_bytes(self):
        spec = importlib.util.spec_from_file_location("partial_local_source", ROOT / "scripts/self-hosting/local_source.py")
        local = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(local)
        self.manifest.update(artifactTrust=local.TRUST, sourceArchiveSha256="a" * 64)
        (self.assets / "server-manifest.json").write_text(json.dumps(self.manifest))
        self.args.command = "prepare"
        subject = self.subject()
        subject.execute()
        original_state = dict(subject.state)
        credentials = {path: path.read_bytes() for path in (self.args.root / "secrets").rglob("*") if path.is_file()}
        selected = dict(self.manifest, sourceRevision="b" * 40, sourceArchiveSha256="b" * 64)
        # The fixture bundle need not change to test the controlled authority transition.
        local.refresh_partial(subject, selected, "a" * 64, installer)
        self.assertEqual(original_state["installationId"], subject.state["installationId"])
        self.assertEqual(original_state["operationId"], subject.state["operationId"])
        self.assertEqual(credentials, {path: path.read_bytes() for path in credentials})
        self.assertTrue((self.args.root / ("bundle.previous-" + "a" * 64)).is_dir())
        self.assertFalse((self.args.root / "local-source-refresh.pending").exists())
        self.assertEqual("b" * 64, subject.state["sourceArchiveSha256"])
        subject.state["baoInitStarted"] = True
        with self.assertRaisesRegex(ValueError, "before OpenBao"):
            local.refresh_partial(subject, dict(selected, sourceRevision="c" * 40), "b" * 64, installer)

    def test_persisted_artifact_authority_binds_selected_manifest(self):
        local = dict(self.manifest, artifactTrust="operator-pinned-local-source", sourceArchiveSha256="a" * 64)
        (self.assets / "server-manifest.json").write_text(json.dumps(local))
        self.args.command = "prepare"
        self.subject().execute()
        self.subject().load_state()
        # A signed release or another reviewed source never adopts the installation.
        for selected in (self.manifest, dict(local, sourceArchiveSha256="b" * 64)):
            with self.subTest(selected=selected.get("sourceArchiveSha256")):
                with self.assertRaisesRegex(installer.InstallError, "Persisted artifact authority mismatch"):
                    self.subject().load_state(manifest=selected)

    def test_explicit_deferred_dns_initializes_but_does_not_claim_https_ready(self):
        self.host.dns_ready = False
        subject = self.subject()
        self.assertEqual("awaiting_dns_tls", subject.execute()["state"])
        self.assertEqual([], subject.events)
        self.assertFalse(self.args.root.exists())
        self.args.defer_dns = True
        subject = self.subject()
        with mock.patch.object(subject, "readiness", return_value={"state": "awaiting_dns_tls"}):
            self.assertEqual("awaiting_dns_tls", subject.execute()["state"])
        self.assertTrue(subject.state["credentialsComplete"])
        self.assertIn("verify-and-pull", subject.events)
        self.assertIn(("up", "-d", "--wait", "--wait-timeout", "180", "caddy"), subject.events)
        self.assertEqual("awaiting_dns_tls", subject.state["phase"])

    def test_pending_or_unknown_maintenance_blocks_install_before_any_host_operation(self):
        self.args.root.mkdir(mode=0o700)
        for record in ({"state": "started"}, {"state": "upgraded", "pendingUpgrade": {}},
                       {"state": "upgraded", "pendingRestore": {}}, {"state": "upgraded", "restoreInProgress": {}},
                       {"state": "upgraded", "heldFence": {}}, {"state": "future"},
                       {"state": "upgraded", "lastFailure": {"fenceReleased": False}}):
            with self.subTest(record=record):
                installer.atomic_json(self.args.root / "maintenance.json", record)
                subject = self.subject()
                with mock.patch.object(subject, "preflight", side_effect=AssertionError("No host action")):
                    with self.assertRaises(installer.InstallError):
                        subject.execute()
                self.assertEqual([], subject.events)
                self.assertEqual(record, installer.read_json(self.args.root / "maintenance.json"))

    def test_interrupted_maintenance_write_blocks_install_and_completed_maintenance_allows_preflight(self):
        self.args.root.mkdir(mode=0o700)
        pending = self.args.root / "maintenance.json.pending"
        self.write(pending, b"{")
        with self.assertRaises(installer.InstallError):
            self.subject().execute()
        self.assertEqual(b"{", pending.read_bytes())
        pending.unlink()
        installer.atomic_json(self.args.root / "maintenance.json", {"state": "upgraded", "lastSuccessfulUpgrade": {}})
        subject = self.subject()
        self.args.command = "preflight"
        with mock.patch.object(subject, "preflight", return_value={"state": "preflight_passed"}) as preflight:
            self.assertEqual({"state": "preflight_passed"}, subject.execute())
            preflight.assert_called_once()

    def test_maintenance_dispatch_requires_and_verifies_signed_helper_before_execution(self):
        helper = BUNDLE / "server_maintenance.py"
        self.payload[helper.name] = helper.read_bytes()
        archive = self.assets / self.manifest["bundle"]["name"]
        with tarfile.open(archive, "w:gz") as target:
            for name, data in self.payload.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        self.manifest["files"][helper.name] = hashlib.sha256(helper.read_bytes()).hexdigest()
        self.manifest["bundle"]["sha256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
        (self.assets / "server-manifest.json").write_text(json.dumps(self.manifest))
        self.subject().execute()
        self.args.command = "maintenance"
        self.args.maintenance_operation = "status"
        subject = self.subject()
        with mock.patch.object(self.host, "tools", side_effect=AssertionError("No Docker call")):
            result = subject.execute()
        self.assertEqual(("maintenance_idle", "open"), (result["state"], result["authority"]["state"]))
        self.assertEqual([("run", "--rm", "-T", "--no-deps", "api-bootstrap", "maintenance", "status", "--stdin")],
                         subject.events)
        self.assertEqual({"installationId": subject.state["installationId"]}, subject.maintenance_input)
        installed_helper = self.args.root / "bundle/server_maintenance.py"
        installed_helper.write_text("raise AssertionError('untrusted helper executed')")
        with self.assertRaisesRegex(installer.InstallError, "differs from the signed release"):
            self.subject().execute()
        # Upgrade/restore run the selected release's signed helper, never the installed copy.
        self.args.maintenance_operation = "upgrade"
        with self.assertRaisesRegex(installer.InstallError, "already installed"):
            self.subject().execute()
        self.assertFalse(any(path.name == "__pycache__"
                             for path in (self.args.root / "bundle").rglob("*")))

    def test_old_release_without_signed_maintenance_helper_is_not_silently_adopted(self):
        self.subject().execute()
        self.args.command = "maintenance"
        self.args.maintenance_operation = "status"
        with self.assertRaisesRegex(installer.InstallError, "signed maintenance tooling"):
            self.subject().execute()

    def test_maintenance_main_refuses_non_root_before_lock_or_commands(self):
        with mock.patch.object(installer.os, "geteuid", return_value=1000):
            with self.assertRaisesRegex(installer.InstallError, "Run as root"):
                installer.main([
                    "maintenance", "status", "--tag", self.args.tag,
                    "--assets-dir", str(self.assets), "--root", str(self.args.root),
                    "--config", str(self.config), "--recovery-dir", str(self.recovery),
                    "--public-address", "192.0.2.1",
                ])
        self.assertFalse(self.args.root.exists())
        self.assertFalse(self.args.root.with_name(self.args.root.name + ".installation.lock").exists())

    def test_preflight_refuses_foreign_state_and_conflicts_before_creation_or_download(self):
        subject = self.subject()
        self.host.conflict = True
        with self.assertRaisesRegex(installer.InstallError, "populated volume"):
            subject.execute()
        self.assertFalse(self.args.root.exists())
        self.assertEqual([], subject.events)
        self.host.conflict = False
        self.args.root.mkdir(mode=0o700)
        self.write(self.args.root / "foreign-data", b"do not adopt")
        with self.assertRaisesRegex(installer.InstallError, "Unknown installation"):
            self.subject().execute()
        self.assertEqual(b"do not adopt", (self.args.root / "foreign-data").read_bytes())

    def test_dns_failure_preserves_fresh_state_and_does_not_pull_images(self):
        self.host.dns_ready = False
        subject = self.subject()
        self.assertEqual("awaiting_dns_tls", subject.execute()["state"])
        self.assertFalse(self.args.root.exists())
        self.assertEqual([], subject.events)

    def test_unknown_metadata_is_not_adopted_or_rewritten_by_failure_reporting(self):
        self.args.root.mkdir(mode=0o700)
        path = self.args.root / "installation.json"
        original = b'{"schemaVersion":999,"product":"foreign","preserve":"original"}\n'
        self.write(path, original)
        subject = self.subject()
        argv = ["install", "--tag", self.args.tag, "--assets-dir", str(self.assets),
                "--root", str(self.args.root), "--config", str(self.config),
                "--recovery-dir", str(self.recovery), "--public-address", "8.8.8.8"]
        with mock.patch.object(installer, "Installer", return_value=subject), \
             mock.patch.object(os, "geteuid", return_value=0):
            with self.assertRaisesRegex(installer.InstallError, "Unknown installation metadata"):
                installer.main(argv)
        self.assertEqual(original, path.read_bytes())
        self.assertIsNone(subject.state)

    def test_configuration_protects_exact_origins_permissions_and_distinct_paths(self):
        value = json.loads(self.config.read_text())
        value["apiUrl"] += "/"
        self.config.write_text(json.dumps(value))
        with self.assertRaisesRegex(installer.InstallError, "exact HTTPS"):
            self.subject()
        value["apiUrl"] = "https://api.cloud.example.com"
        self.config.write_text(json.dumps(value | {"appDomain": "apps.123"}))
        with self.assertRaisesRegex(installer.InstallError, "DNS hostnames"):
            self.subject()
        self.config.write_text(json.dumps(value))
        os.chmod(self.config, 0o644)
        with self.assertRaisesRegex(installer.InstallError, "0600/0400"):
            self.subject()
        os.chmod(self.config, 0o600)
        self.args.recovery_dir = self.assets
        with self.assertRaisesRegex(installer.InstallError, "must not overlap"):
            self.subject()

    def test_dashboard_source_url_rejects_non_public_settings_and_normalizes_the_link(self):
        config = json.loads(self.config.read_text())
        for invalid in ("http://example.test/source", "https://user@example.test/source",
                        "https://example.test/source?token=synthetic", "https://example.test/source#fragment",
                        "https://example.test:bad/source", "https://[broken/source", "https://example.123/source"):
            with self.subTest(source=invalid):
                self.config.write_text(json.dumps(config | {"sourceUrl": invalid}))
                with self.assertRaisesRegex(installer.InstallError, "Invalid HTTPS source URL"):
                    self.subject()
        self.config.write_text(json.dumps(config | {"sourceUrl": "https://SRC.example.test:443"}))
        subject = self.subject()
        subject.initialize_state()
        self.assertEqual("https://src.example.test/", subject.environment()["SELFRUN_SOURCE_URL"])

    def test_portal_session_policy_is_validated_and_drives_api_and_kratos_lifespan(self):
        value = json.loads(self.config.read_text())
        self.assertEqual(installer.PORTAL_SESSION_DEFAULTS, installer.portal_sessions(value))
        for invalid in ({"standardIdleMinutes": 0}, {"standardIdleMinutes": 800}, {"rememberedIdleMinutes": 60},
                        {"rememberedMaxMinutes": 200000}, {"keepSignedInEnabled": "yes"},
                        {"standardIdleMinutes": 1.5}, {"unknown": 1}):
            value["portalSessions"] = invalid
            self.config.write_text(json.dumps(value))
            with self.subTest(invalid=invalid), self.assertRaisesRegex(installer.InstallError, "portalSessions"):
                self.subject()
        value["portalSessions"] = {"keepSignedInEnabled": False, "standardIdleMinutes": 30, "standardMaxMinutes": 480}
        self.config.write_text(json.dumps(value))
        subject = self.subject()
        subject.state = {"installationId": "inst_test"}
        subject.installed = {"images": {}, "dependencies": {}}
        env = subject.environment()
        self.assertEqual("false", env["SELFRUN_PORTAL_KEEP_SIGNED_IN_ENABLED"])
        self.assertEqual("30", env["SELFRUN_PORTAL_STANDARD_IDLE_MINUTES"])
        self.assertEqual("480", env["SELFRUN_PORTAL_STANDARD_MAX_MINUTES"])
        self.assertEqual("10080", env["SELFRUN_PORTAL_REMEMBERED_IDLE_MINUTES"])
        # With remembered sessions disabled, the upstream lifespan only needs to cover the standard idle window.
        self.assertEqual("30m", env["SELFRUN_KRATOS_SESSION_LIFESPAN"])

    def test_symlink_input_and_duplicate_configuration_fail_closed(self):
        link = self.base / "link.json"
        link.symlink_to(self.config)
        self.args.config = link
        with self.assertRaisesRegex(installer.InstallError, "Symlink"):
            self.subject()
        self.args.config = self.config
        self.config.write_text('{"apiUrl":"one","apiUrl":"two"}')
        with self.assertRaisesRegex(installer.InstallError, "Duplicate"):
            self.subject()

    def test_capacity_guard_checks_installation_and_engine_filesystems(self):
        host = installer.Host()
        manifest = {"bundleBytes": 1024}
        with mock.patch.object(installer.Path, "read_text", return_value="MemTotal: 4194304 kB\n"), \
             mock.patch.object(installer.os, "cpu_count", return_value=2), \
             mock.patch.object(installer.shutil, "disk_usage", return_value=argparse.Namespace(free=3 * 1024**3)):
            with self.assertRaisesRegex(installer.InstallError, "10 GiB"):
                host.resources(self.args.root, self.base, manifest)

    def test_existing_volume_requires_original_installation_label_not_only_compose_project(self):
        state = {"installationId": "original-installation", "bundlePath": str(self.base / "bundle")}
        outputs = [
            b"selfrun_postgres\n", b"", b"",
            json.dumps([{"Labels": {"com.docker.compose.project": "selfrun",
                                    "com.selfrun.installation-id": "foreign-installation"}}]).encode(),
        ]
        with mock.patch.object(installer, "run", side_effect=outputs):
            with self.assertRaisesRegex(installer.InstallError, "Unrecognized populated volume"):
                installer.Host().conflicts(state)

    def test_own_caddy_tcp_listener_does_not_hide_conflicting_udp_listener(self):
        with mock.patch.object(installer.socket, "socket") as connection:
            connection.return_value.__enter__.return_value.bind.side_effect = OSError("occupied")
            with self.assertRaisesRegex(installer.InstallError, "Port 443"):
                installer.Host().ports({(80, "tcp"), (443, "tcp")})

    def test_ipv4_only_preflight_accepts_only_confirmed_unsupported_or_disabled_ipv6(self):
        for unsupported in (errno.EAFNOSUPPORT, errno.EPROTONOSUPPORT, None):
            with self.subTest(unsupported=unsupported):
                ipv4 = mock.MagicMock()
                ipv6 = mock.MagicMock()
                ipv6.__enter__.return_value.bind.side_effect = OSError(errno.EADDRNOTAVAIL, "disabled")

                def socket(family, kind):
                    if family == installer.socket.AF_INET6:
                        if unsupported is not None:
                            raise OSError(unsupported, "IPv6 unavailable")
                        return ipv6
                    return ipv4

                with mock.patch.object(installer.socket, "socket", side_effect=socket), \
                     mock.patch.object(installer.Path, "exists", return_value=True), \
                     mock.patch.object(installer.Path, "read_text", return_value="1\n"):
                    installer.Host().ports(set())
                self.assertEqual(3, ipv4.__enter__.return_value.bind.call_count)

    def test_ipv6_listener_conflicts_and_unconfirmed_address_errors_are_never_skipped(self):
        for kind in (installer.socket.SOCK_STREAM, installer.socket.SOCK_DGRAM):
            for error_number, disabled in ((errno.EADDRINUSE, "1\n"), (errno.EACCES, "1\n"),
                                           (errno.EADDRNOTAVAIL, "0\n")):
                with self.subTest(kind=kind, error_number=error_number):
                    ipv4 = mock.MagicMock()
                    ipv6 = mock.MagicMock()
                    ipv6.__enter__.return_value.bind.side_effect = OSError(error_number, "refuse")

                    def socket(family, actual_kind):
                        return ipv6 if family == installer.socket.AF_INET6 else ipv4

                    owned = {(80, "tcp"), (443, "udp" if kind == installer.socket.SOCK_STREAM else "tcp")}
                    with mock.patch.object(installer.socket, "socket", side_effect=socket), \
                         mock.patch.object(installer.Path, "exists", return_value=True), \
                         mock.patch.object(installer.Path, "read_text", return_value=disabled):
                        with self.assertRaisesRegex(installer.InstallError, "Port 443"):
                            installer.Host().ports(owned)

    def test_manual_operations_reject_modified_missing_or_extra_installed_bundle_files(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        subject.credentials()
        subject.save(phase="initialized")
        for command in ("initialize", "activate", "status", "rotate-token"):
            self.args.command = command
            self.args.token_output_name = "new-token"
            for name in ("compose.yml", "server_install.py"):
                with self.subTest(command=command, name=name):
                    path = self.args.root / "bundle" / name
                    path.write_bytes(b"modified but protected")
                    resumed = self.subject()
                    with self.assertRaisesRegex(installer.InstallError, "Installed bundle"):
                        resumed.execute()
                    self.assertEqual([], resumed.events)
                    self.assertEqual(b"modified but protected", path.read_bytes())
                    path.write_bytes(self.payload[name])
        self.args.command = "initialize"
        for missing in (True, False):
            with self.subTest(missing=missing):
                path = self.args.root / "bundle/compose.yml" if missing else self.args.root / "bundle/extra.sh"
                if missing:
                    path.unlink()
                else:
                    self.write(path, b"unlisted")
                resumed = self.subject()
                with self.assertRaisesRegex(installer.InstallError, "Installed bundle"):
                    resumed.execute()
                self.assertEqual([], resumed.events)
                if missing:
                    self.write(path, self.payload["compose.yml"])
                else:
                    path.unlink()
        for phase in ("initializing", "prepared"):
            subject.save(phase=phase)
            for command in ("install", "prepare"):
                with self.subTest(phase=phase, command=command):
                    self.args.command = command
                    path = self.args.root / "bundle/server_install.py"
                    path.write_bytes(b"modified during extraction")
                    resumed = self.subject()
                    with self.assertRaisesRegex(installer.InstallError, "Installed bundle content"):
                        resumed.execute()
                    self.assertEqual([], resumed.events)
                    self.assertEqual(b"modified during extraction", path.read_bytes())
                    path.write_bytes(self.payload["server_install.py"])

    def test_bundle_path_cannot_redirect_ownership_or_runtime_checks(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        subject.save(bundlePath=str(self.assets))
        with self.assertRaisesRegex(installer.InstallError, "bundle path"):
            self.subject().load_state()

    def test_interrupted_initial_extraction_resumes_only_through_install_or_prepare(self):
        subject = self.subject()
        subject.initialize_state()
        bundle = self.args.root / "bundle"
        bundle.mkdir(mode=0o700)
        self.write(bundle / "images.env", self.payload["images.env"])
        for command in ("initialize", "activate", "status", "rotate-token"):
            with self.subTest(command=command):
                self.args.command = command
                with self.assertRaisesRegex(installer.InstallError, "Installed bundle"):
                    self.subject().execute()
        self.args.command = "prepare"
        resumed = self.subject()
        self.assertEqual("prepared", resumed.execute()["state"])
        self.assertEqual(subject.state["installationId"], resumed.state["installationId"])
        self.assertEqual(subject.state["operationId"], resumed.state["operationId"])
        for name, data in self.payload.items():
            self.assertEqual(data, (bundle / name).read_bytes())
        self.args.command = "install"
        self.assertEqual("awaiting_operator", self.subject().execute()["state"])
        self.args.root = self.base / "second-installation"
        interrupted = self.subject()
        interrupted.initialize_state()
        self.assertEqual("awaiting_operator", self.subject().execute()["state"])
        self.assertEqual(interrupted.state["operationId"], installer.read_json(interrupted.state_path)["operationId"])

    def test_incomplete_migration_replays_original_operation_without_regenerating_credentials(self):
        subject = self.subject()
        subject.fail_migration = True
        with self.assertRaisesRegex(installer.InstallError, "incomplete migration"):
            subject.execute()
        original = installer.read_json(subject.state_path)
        credentials = {path.relative_to(self.args.root): path.read_bytes()
                       for path in (self.args.root / "secrets").rglob("*") if path.is_file()}
        recovery = {path.relative_to(self.recovery): path.read_bytes() for path in self.recovery.rglob("*") if path.is_file()}
        resumed = self.subject()
        self.assertEqual("awaiting_operator", resumed.execute()["state"])
        self.assertEqual(original["installationId"], resumed.state["installationId"])
        self.assertEqual(original["operationId"], resumed.state["operationId"])
        for path, data in credentials.items():
            self.assertEqual(data, (self.args.root / path).read_bytes())
        for path, data in recovery.items():
            self.assertEqual(data, (self.recovery / path).read_bytes())
        self.assertEqual(0o600, (self.args.root / "secrets/bootstrap/output/setup-token-initial").stat().st_mode & 0o777)
        ready = self.subject()
        ready.bootstrap_state = "ready"
        self.assertEqual("ready", ready.execute()["state"])
        finished = self.subject()
        with self.assertRaisesRegex(installer.InstallError, "explicit upgrade"):
            finished.execute()
        self.assertEqual([], finished.events)

    def test_missing_established_credentials_never_regenerate(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        subject.credentials()
        missing = self.args.root / "secrets/app-db-password"
        missing.unlink()
        with self.assertRaisesRegex(installer.InstallError, "never regenerate"):
            subject.credentials()
        self.assertFalse(missing.exists())

    def test_registry_credentials_are_created_once_and_never_regenerated(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        subject.credentials()
        directory = self.args.root / "secrets"
        original = {name: (directory / name).read_bytes() for name in installer.REGISTRY_CREDENTIALS}
        self.assertTrue(subject.state["registryCredentialsComplete"])
        subject.registry_credentials()
        self.assertEqual(original, {name: (directory / name).read_bytes() for name in installer.REGISTRY_CREDENTIALS})
        (directory / "registry-signing.key").unlink()
        with self.assertRaisesRegex(installer.InstallError, "never regenerate"):
            subject.registry_credentials()
        self.assertFalse((directory / "registry-signing.key").exists())

    def test_upgrade_adds_registry_credentials_to_an_installation_without_them(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        subject.credentials()
        directory = self.args.root / "secrets"
        for name in installer.REGISTRY_CREDENTIALS:
            (directory / name).unlink()
        subject.save(registryCredentialsComplete=None)
        subject.registry_credentials()
        self.assertTrue(all((directory / name).stat().st_size for name in installer.REGISTRY_CREDENTIALS))
        (directory / "registry-signing.key").unlink()
        subject.save(registryCredentialsComplete=None)
        with self.assertRaisesRegex(installer.InstallError, "without its private key"):
            subject.registry_credentials()

    def test_installer_and_manual_steps_use_identical_initialization_and_bootstrap(self):
        self.args.command = "prepare"
        subject = self.subject()
        self.assertEqual("prepared", subject.execute()["state"])
        self.assertEqual(["verify-and-pull"], subject.events)
        self.args.command = "activate"
        with self.assertRaisesRegex(installer.InstallError, "incomplete"):
            self.subject().execute()
        self.args.command = "initialize"
        subject = self.subject()
        self.assertEqual("initialized", subject.execute()["state"])
        commands = [event for event in subject.events if isinstance(event, tuple)]
        for service in ("database-initialize", "api-migrate", "kratos-migrate"):
            self.assertTrue(any(service in event for event in commands))
        bootstrap = [event for event in commands if "api-bootstrap" in event]
        self.assertEqual(["status", "prepare"], [event[event.index("bootstrap") + 1] for event in bootstrap])
        self.assertTrue(all("/run/selfrun-bootstrap/input/request.json" in event for event in bootstrap))
        self.args.command = "activate"
        self.assertEqual("awaiting_operator", self.subject().execute()["state"])

    def test_persistent_lock_serializes_operations_without_replacing_inode(self):
        lock = self.args.root.with_name(self.args.root.name + ".installation.lock")
        with installer.installation_lock(self.args.root):
            inode = lock.stat().st_ino
            with self.assertRaisesRegex(installer.InstallError, "holds the installation lock"):
                with installer.installation_lock(self.args.root):
                    self.fail("Concurrent lock was acquired.")
        with installer.installation_lock(self.args.root):
            self.assertEqual(inode, lock.stat().st_ino)

    def test_compose_uses_pinned_existing_images_and_excludes_ambient_secret_overrides(self):
        subject = self.subject()
        subject.initialize_state()
        subject.extract()
        with mock.patch.dict(os.environ, {"COMPOSE_FILE": "foreign.yml", "DOCKER_HOST": "ssh://foreign",
                                          "DOCKER_AUTH_CONFIG": "synthetic-credential", "BAO_TOKEN": "synthetic-root"}), \
             mock.patch.object(installer, "run", return_value=b"") as command:
            installer.Installer.compose(subject, "up", "-d", "api")
            arguments = command.call_args.args[0]
            env = command.call_args.kwargs["env"]
            self.assertEqual(["up", "--pull", "never", "-d", "api"], arguments[-5:])
            self.assertEqual("unix:///var/run/docker.sock", env["DOCKER_HOST"])
            for key in ("COMPOSE_FILE", "DOCKER_AUTH_CONFIG", "BAO_TOKEN", "OPENBAO_ROOT_TOKEN_FILE"):
                self.assertNotIn(key, env)
            self.assertEqual(subject.state["installationId"], env["SELFRUN_INSTALLATION_ID"])
            self.assertEqual(str(self.args.root / "secrets"), env["SELFRUN_SECRETS_DIR"])
            command.reset_mock()
            (self.args.root / "bundle/compose.yml").write_bytes(b"modified after preflight")
            with self.assertRaisesRegex(installer.InstallError, "Installed bundle content"):
                installer.Installer.compose(subject, "up", "-d", "api")
            command.assert_not_called()

    def test_uncertain_initialized_openbao_never_reinitializes_or_loses_recovery(self):
        subject = self.subject()
        subject.initialize_state()
        subject.credentials()
        subject.openbao = installer.Installer.openbao.__get__(subject)
        subject.bao_status = mock.Mock(return_value={"initialized": True, "sealed": True})
        subject.bao = mock.Mock()
        with self.assertRaisesRegex(installer.InstallError, "no independent recovery"):
            subject.openbao()
        subject.bao.assert_not_called()
        self.assertTrue(subject.state_path.exists())

    def test_openbao_initialization_keeps_original_recovery_and_stdin_unseal_across_resume(self):
        subject = self.subject()
        subject.initialize_state()
        subject.credentials()
        subject.openbao = installer.Installer.openbao.__get__(subject)
        original_compose = subject.compose
        response = {"unseal_keys_b64": ["synthetic-share-1", "synthetic-share-2", "synthetic-share-3"],
                    "root_token": "synthetic-root-token-never-logged"}

        def compose(*arguments, **kwargs):
            if "openbao-configure" in arguments:
                for name in ("role-id", "secret-id"):
                    path = self.args.root / "secrets/openbao-approle" / name
                    if not path.exists():
                        self.write(path, ("synthetic-" + name).encode())
                self.assertEqual(response["root_token"], kwargs["root_token"].read_text())
            return original_compose(*arguments, **kwargs)

        subject.compose = compose
        subject.bao_status = mock.Mock(side_effect=[
            {"initialized": False, "sealed": True}, {"initialized": True, "sealed": False},
            {"initialized": True, "sealed": False}, {"initialized": True, "sealed": False},
        ])
        subject.bao = mock.Mock(return_value=json.dumps(response).encode())
        subject.openbao()
        material = self.recovery / subject.state["installationId"] / "openbao-recovery.json"
        self.assertEqual(response, installer.read_json(material))
        self.assertTrue(subject.state["baoConfigured"])
        unseal = [call for call in subject.bao.call_args_list if call.args[:1] == ("write",)]
        self.assertEqual(2, len(unseal))
        for call, share in zip(unseal, response["unseal_keys_b64"]):
            self.assertNotIn(share, str(call.args))
            self.assertEqual({"key": share}, json.loads(call.kwargs["input"]))
        count = subject.bao.call_count
        before = material.read_bytes()
        subject.openbao()
        self.assertEqual(count, subject.bao.call_count, "Resume must neither initialize nor unseal an already unsealed server.")
        self.assertEqual(before, material.read_bytes())
        (self.args.root / "secrets/openbao-approle/secret-id").unlink()
        subject.bao_status = mock.Mock(return_value={"initialized": True, "sealed": False})
        with self.assertRaisesRegex(installer.InstallError, "never regenerate"):
            subject.openbao()

    def test_readiness_distinguishes_tls_waiting_http_failure_and_real_ready(self):
        subject = self.subject()
        subject.initialize_state()
        subject.readiness = installer.Installer.readiness.__get__(subject)
        subject.service_readiness = mock.Mock()
        with mock.patch.object(installer, "https_json", side_effect=AssertionError("not reached")), \
             mock.patch.object(installer.urllib.request, "build_opener") as opener:
            opener.return_value.open.side_effect = urllib.error.URLError("certificate pending")
            self.assertEqual("awaiting_dns_tls", subject.readiness()["state"])
            opener.return_value.open.side_effect = urllib.error.HTTPError("https://example", 503, "failed", {}, None)
            with self.assertRaisesRegex(installer.InstallError, "HTTP 503"):
                subject.readiness()
        response = mock.MagicMock()
        response.__enter__.return_value = response
        response.status = 200
        response.read.return_value = b"Healthy"
        response.headers.get_content_type.return_value = "text/html"
        with mock.patch.object(installer.urllib.request, "build_opener") as opener, \
             mock.patch.object(installer, "https_json", side_effect=[
                 {"serverVersion": "0.1.0", "sourceRevision": "a" * 40}, {"state": "ready"},
                 {"apiBaseUrl": "https://api.cloud.example.com", "appDomain": "apps.example.com",
                  "sourceUrl": "https://github.com/muniperez/selfrun",
                  "auth": {"origin": "https://api.cloud.example.com",
                           "capabilitiesUrl": "https://api.cloud.example.com/api/account/capabilities"}}]):
            opener.return_value.open.return_value = response
            subject.bootstrap_state = "ready"
            self.assertEqual("ready", subject.readiness()["state"])

    def test_https_success_cannot_hide_a_failed_worker_or_unhealthy_secret_agent(self):
        subject = self.subject()
        services = [{"Service": name, "State": "running", "Health": "healthy"}
                    for name in ("postgres", "openbao", "openbao-agent", "kratos", "api", "dashboard", "worker", "caddy")]
        services[5] = {"Service": "dashboard", "State": "exited", "ExitCode": 0}
        services[-2]["State"] = "exited"
        subject.compose = mock.Mock(return_value="\n".join(json.dumps(value) for value in services).encode())
        with self.assertRaisesRegex(installer.InstallError, "worker is not running"):
            subject.service_readiness()
        services[-2]["State"] = "running"
        services[2]["Health"] = "unhealthy"
        subject.compose.return_value = json.dumps(services).encode()
        with self.assertRaisesRegex(installer.InstallError, "openbao-agent is not healthy"):
            subject.service_readiness()

    def test_readiness_requires_the_bundled_registry_only_when_the_release_pins_it(self):
        subject = self.subject()
        services = [{"Service": name, "State": "running", "Health": "healthy"}
                    for name in ("postgres", "openbao", "openbao-agent", "kratos", "api", "worker", "caddy")]
        services.append({"Service": "dashboard", "State": "exited", "ExitCode": 0})
        subject.compose = mock.Mock(side_effect=lambda *args: json.dumps(services).encode())
        subject.service_readiness()
        subject.installed = {**subject.installed, "dependencies": {
            **subject.installed["dependencies"], "registry": "example.test/registry@sha256:" + "b" * 64}}
        with self.assertRaisesRegex(installer.InstallError, "registry is not running"):
            subject.service_readiness()
        services.append({"Service": "registry", "State": "running", "Health": "starting"})
        with self.assertRaisesRegex(installer.InstallError, "registry is not healthy"):
            subject.service_readiness()
        services[-1]["Health"] = "healthy"
        subject.service_readiness()

    def test_readiness_requires_a_completed_dashboard_publisher(self):
        subject = self.subject()
        services = [{"Service": name, "State": "running", "Health": "healthy"}
                    for name in ("postgres", "openbao", "openbao-agent", "kratos", "api", "worker", "caddy")]
        dashboard = {"Service": "dashboard", "State": "exited", "ExitCode": 0}
        subject.compose = mock.Mock(side_effect=lambda *args: json.dumps([*services, dashboard]).encode())
        subject.service_readiness()
        dashboard["ExitCode"] = 1
        with self.assertRaisesRegex(installer.InstallError, "publisher did not exit successfully"):
            subject.service_readiness()
        dashboard.update(State="running", Health="healthy")
        with self.assertRaisesRegex(installer.InstallError, "publisher did not exit successfully"):
            subject.service_readiness()
        subject.service_readiness(allow_legacy_dashboard=True)

    def bootstrap_namespace(self):
        code = (BUNDLE / "install-server.sh").read_text().split("<<'PY'\n", 1)[1]
        code = code.rsplit("\nPY", 1)[0].split("\ntry:\n    sys.exit(main())", 1)[0]
        namespace = {"__name__": "installer_bootstrap_test"}
        exec(compile(code, "signed-installer-fixture", "exec"), namespace)
        namespace["path_chain"] = self.fixture_chain
        root = mock.patch.object(os, "geteuid", return_value=0)
        root.start()
        self.addCleanup(root.stop)
        return namespace

    def test_unprivileged_installer_refuses_before_verification_or_host_commands(self):
        argv = self.signed_fixture()
        bootstrap = self.bootstrap_namespace()
        with mock.patch("sys.argv", argv), mock.patch.object(os, "geteuid", return_value=1000), \
             mock.patch.object(subprocess, "run") as command:
            with self.assertRaisesRegex(ValueError, "Run as root"):
                bootstrap["main"]()
            command.assert_not_called()

    def test_signed_installer_refuses_simulator_flag_after_signed_inventory_verification(self):
        helper = (BUNDLE / "server_install.py").read_bytes()
        self.payload["server_install.py"] = helper
        archive = self.assets / self.manifest["bundle"]["name"]
        with tarfile.open(archive, "w:gz") as target:
            for name, data in self.payload.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        self.manifest["files"]["server_install.py"] = hashlib.sha256(helper).hexdigest()
        self.manifest["bundle"]["sha256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
        (self.assets / "server-manifest.json").write_text(json.dumps(self.manifest))
        argv = self.signed_fixture() + [
            "--root", str(self.args.root), "--recovery-dir", str(self.recovery),
            "--public-address", "192.168.64.10", "--vps-simulator-ipv4=192.168.64.10",
        ]
        bootstrap = self.bootstrap_namespace()
        errors = io.StringIO()
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command, \
             mock.patch("sys.stderr", errors):
            with self.assertRaises(SystemExit) as result:
                bootstrap["main"]()
        self.assertEqual(2, result.exception.code)
        self.assertIn("unrecognized arguments: --vps-simulator-ipv4", errors.getvalue())
        calls = [call.args[0] for call in command.call_args_list]
        self.assertEqual("cosign", calls[0][0])
        self.assertEqual(["docker", "info"], calls[1][:2])
        self.assertIn(str(self.assets / "verify-server-release.py"), calls[2])
        self.assertFalse(self.args.root.exists())

    def test_signed_preflight_rejects_private_ipv4_despite_simulator_environment(self):
        self.args.public_address = ["192.168.64.10"]
        host = installer.Host()
        subject = installer.Installer(self.args, host)
        with mock.patch.dict(os.environ, {"SELFRUN_VPS_SIM_HETZNER_API": "http://127.0.0.1:12345/v1/",
                                          "SELFRUN_VPS_SIM_PRIVATE_IP": "192.168.64.10"}), \
             mock.patch.object(host, "tools", return_value={"DockerRootDir": str(ARTIFACTS)}), \
             mock.patch.object(host, "resources"), mock.patch.object(host, "ports"), \
             mock.patch.object(host, "conflicts", return_value=set()), \
             mock.patch.object(installer.socket, "getaddrinfo") as resolve:
            with self.assertRaisesRegex(installer.InstallError, "public"):
                subject.preflight()
            resolve.assert_not_called()
        self.assertFalse(self.args.root.exists())

    def signed_fixture(self):
        for name in ("install-server.sh", "verify-server-release.py", "checksums.txt.sigstore.json"):
            self.write(self.assets / name, b"synthetic fixture only")
        names = ("install-server.sh", "verify-server-release.py", "server-manifest.json",
                 "selfrun-server-0.1.0.tar.gz")
        inventory = "".join(hashlib.sha256((self.assets / name).read_bytes()).hexdigest() + "  " + name + "\n"
                            for name in names)
        self.write(self.assets / "checksums.txt", inventory.encode())
        return ["install-server.sh", "--tag", self.args.tag, "--assets-dir", str(self.assets),
                "preflight", "--config", str(self.config)]

    def test_untrusted_or_tampered_downloaded_verifier_is_never_executed(self):
        argv = self.signed_fixture()
        bootstrap = self.bootstrap_namespace()
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command:
            command.side_effect = subprocess.CalledProcessError(1, ["cosign"])
            with self.assertRaises(subprocess.CalledProcessError):
                bootstrap["main"]()
            self.assertEqual(["cosign"], [call.args[0][0] for call in command.call_args_list])
        (self.assets / "verify-server-release.py").write_bytes(b"tampered code")
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command:
            with self.assertRaisesRegex(ValueError, "checksum mismatch"):
                bootstrap["main"]()
            self.assertEqual(["cosign"], [call.args[0][0] for call in command.call_args_list])

    def test_verified_bootstrap_uses_exact_workflow_and_no_latest_or_signature_bypass(self):
        argv = self.signed_fixture()
        bootstrap = self.bootstrap_namespace()
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command:
            self.assertEqual(0, bootstrap["main"]())
            calls = [call.args[0] for call in command.call_args_list]
            self.assertIn("https://github.com/muniperez/selfrun/.github/workflows/server-release.yml@refs/tags/server-v0.1.0",
                          calls[0])
            self.assertEqual("cosign", calls[0][0])
            self.assertEqual(["docker", "info"], calls[1][:2])
            self.assertIn(str(self.assets / "verify-server-release.py"), calls[2])
            self.assertNotIn("--anonymous-pulls", calls[2], "No image pulls before host preflight.")
            self.assertNotIn("latest", str(calls))
            self.assertNotIn("--insecure-ignore", str(calls))

    def test_failed_download_retains_only_partial_asset_and_executes_nothing(self):
        bootstrap = self.bootstrap_namespace()
        argv = ["install-server.sh", "--tag", self.args.tag, "--assets-dir", str(self.assets), "--download", "install"]
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command, \
             mock.patch.object(installer.urllib.request, "build_opener") as opener:
            opener.return_value.open.side_effect = urllib.error.URLError("release absent")
            with self.assertRaises(urllib.error.URLError):
                bootstrap["main"]()
            command.assert_not_called()
        self.assertTrue((self.assets / "checksums.txt.partial").exists())
        self.assertFalse((self.assets / "checksums.txt").exists())

    def test_download_promotion_never_overwrites_an_asset_created_concurrently(self):
        bootstrap = self.bootstrap_namespace()
        argv = self.signed_fixture() + ["--download"]
        path = self.assets / "checksums.txt"
        path.unlink()
        response = mock.MagicMock()
        response.__enter__.return_value = response
        reads = iter((b"downloaded-by-this-invocation", b""))

        def read(size):
            if not path.exists():
                self.write(path, b"concurrent-owner-asset")
            return next(reads)

        response.read.side_effect = read
        with mock.patch("sys.argv", argv), mock.patch.object(subprocess, "run") as command, \
             mock.patch.object(installer.urllib.request, "build_opener") as opener:
            opener.return_value.open.return_value = response
            with self.assertRaises(FileExistsError):
                bootstrap["main"]()
            command.assert_not_called()
        self.assertEqual(b"concurrent-owner-asset", path.read_bytes())
        self.assertEqual(b"downloaded-by-this-invocation", (self.assets / "checksums.txt.partial").read_bytes())


class ManagedDnsImport:
    """Simulates the API container's host import command; every other command runs normally."""

    def __init__(self, zone="a" * 32, *, returncode=0, stdout=None, stderr=b""):
        self.calls = []
        self.returncode, self.stderr = returncode, stderr
        self.stdout = stdout if stdout is not None else json.dumps({"outcome": "configured", "status": {
            "configured": True, "provider": "cloudflare", "zoneId": zone, "zoneName": "example.com",
            "source": "stored", "validationStatus": "valid", "revision": 1}}).encode()
        self.original = subprocess.run

    def __call__(self, command, *args, **kwargs):
        if "managed-dns" not in command:
            return self.original(command, *args, **kwargs)
        self.calls.append((command, kwargs["input"], kwargs["env"]))
        return subprocess.CompletedProcess(command, self.returncode, self.stdout, self.stderr)

    def patch(self):
        return mock.patch.object(installer.subprocess, "run", self)


class ManagedDnsTests(unittest.TestCase):
    setUp = InstallerTests.setUp
    write = staticmethod(InstallerTests.write)
    fixture_chain = InstallerTests.fixture_chain
    subject = InstallerTests.subject

    def configure(self, **options):
        config = json.loads(self.config.read_text())
        config.pop("cloudflare", None)
        config.update(options)
        self.config.write_text(json.dumps(config))

    def package(self):
        archive = self.assets / self.manifest["bundle"]["name"]
        with tarfile.open(archive, "w:gz") as target:
            for name, data in self.payload.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        self.manifest["bundle"]["sha256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
        self.manifest["files"] = {name: hashlib.sha256(data).hexdigest() for name, data in self.payload.items()}
        (self.assets / "server-manifest.json").write_text(json.dumps(self.manifest))

    def enable(self, zone="a" * 32):
        path = self.base / "cloudflare-token"
        token = b"synthetic-cloudflare-token"
        if not path.exists():
            self.write(path, token + b"\r\n")
        self.configure(manageDnsRecords=True, cloudflare={"zoneId": zone, "apiTokenFile": str(path)})
        return path, token

    def install(self, importer=None):
        importer = importer or ManagedDnsImport()
        subject = self.subject()
        with importer.patch():
            result = subject.execute()
        return subject, result, importer

    def assert_no_token(self, token, *values):
        self.assertNotIn(token.decode(), json.dumps(values, default=str))

    def test_default_and_explicit_false_need_no_credentials_overlay_or_import(self):
        for option in ({}, {"manageDnsRecords": False}):
            with self.subTest(option=option):
                self.args.root = self.base / ("default" if not option else "disabled")
                self.configure(**option)
                subject, _, importer = self.install()
                command, env = subject.compose_invocation("config")
                self.assertEqual([], importer.calls)
                self.assertIsNone(subject.cloudflare_token)
                self.assertNotIn("managedDnsCredential", subject.state)
                self.assertFalse((subject.root / "secrets/cloudflare-api-token").exists())
                self.assertNotIn("SELFRUN_CLOUDFLARE_ZONE_ID", env)
                self.assertNotIn(str(subject.root / "bundle" / installer.CLOUDFLARE_FILE), command)
                self.subject().load_state()

    def test_install_imports_token_on_stdin_after_api_starts_and_never_mounts_it(self):
        path, token = self.enable(zone="A" * 32)
        subject, result, importer = self.install(ManagedDnsImport(zone="a" * 32))
        self.assertEqual(1, len(importer.calls))
        command, stdin, env = importer.calls[0]
        self.assertEqual(["exec", "-T", "api", "dotnet", "Selfrun.Api.dll", "managed-dns", "import",
                          "--zone-id", "a" * 32, "--stdin"], command[command.index("exec"):])
        self.assertEqual(token + b"\n", stdin)
        self.assertEqual(("up", "-d", "--wait", "--wait-timeout", "180", "caddy"), subject.events[-1],
                         "Import runs only after API, worker and Caddy start.")
        self.assertEqual("stored", subject.state["managedDnsCredential"])
        self.assertFalse((subject.root / "secrets/cloudflare-api-token").exists())
        rendered, rendered_env = subject.compose_invocation("up", "-d", "api", "worker")
        self.assertNotIn(str(subject.root / "bundle" / installer.CLOUDFLARE_FILE), rendered)
        self.assertNotIn("SELFRUN_CLOUDFLARE_ZONE_ID", rendered_env)
        installation = [item.read_bytes() for item in subject.root.rglob("*") if item.is_file()]
        self.assertFalse(any(token in data for data in installation))
        self.assert_no_token(token, command, env, rendered, rendered_env, subject.state, result, subject.events)
        self.assertEqual(token + b"\r\n", path.read_bytes())
        # Resume never re-imports: that could overwrite a token rotated later through the API.
        resumed, _, again = self.install()
        self.assertEqual([], again.calls)
        self.assertEqual("stored", resumed.state["managedDnsCredential"])

    def test_import_failures_fail_install_clearly_without_disclosure_then_resume(self):
        _, token = self.enable()
        failures = (
            (ManagedDnsImport(returncode=1, stderr=json.dumps({
                "code": "managed_dns_invalid",
                "message": "Cloudflare rejected " + token.decode() + "."}).encode() + b"\n"),
             r"managed_dns_invalid\).*does not cover appDomain"),
            (ManagedDnsImport(returncode=1, stderr=b'{"code":"managed_dns_credentials_unavailable","message":"x"}'),
             "OpenBao credential storage was unavailable"),
            (ManagedDnsImport(returncode=126, stderr=b"OCI runtime exec failed"), r"could not run .*exit 126"),
            (ManagedDnsImport(stdout=json.dumps({"outcome": "unchanged", "status": {
                "configured": True, "zoneId": "a" * 32, "source": "legacy_configuration"}}).encode()),
             "did not report a stored credential"),
        )
        for importer, message in failures:
            with self.subTest(message=message):
                with self.assertRaisesRegex(installer.InstallError, message) as raised:
                    self.install(importer)
                self.assertNotIn(token.decode(), str(raised.exception))
                state = json.loads((self.args.root / "installation.json").read_text())
                self.assertNotIn("managedDnsCredential", state)
                self.assertNotEqual("awaiting_dns_tls", state["phase"])
        subject, _, importer = self.install()
        self.assertEqual(1, len(importer.calls))
        self.assertEqual("stored", subject.state["managedDnsCredential"])

    def test_invalid_or_inactive_configuration_fails_before_host_mutation(self):
        valid = {"zoneId": "a" * 32, "apiTokenFile": str(self.base / "missing-token")}
        for options in (
            {"manageDnsRecords": True},
            {"manageDnsRecords": True, "cloudflare": {}},
            {"manageDnsRecords": False, "cloudflare": valid},
            {"cloudflare": valid},
            *({"manageDnsRecords": True, "cloudflare": valid | change} for change in (
                {"zoneId": ""}, {"zoneId": "not-a-zone"}, {"zoneId": 123},
                {"apiTokenFile": "relative"}, {"apiTokenFile": None},
                {"apiToken": "synthetic-token-must-not-be-accepted"},
            )),
            {"manageDnsRecords": True, "cloudflare": valid},
        ):
            with self.subTest(options=options), \
                 mock.patch.object(self.host, "tools", side_effect=AssertionError("No host calls")):
                # Reset manageDnsRecords too, so omitted means default-off on every case.
                self.configure(manageDnsRecords=False)
                self.configure(**options)
                with self.assertRaises(installer.InstallError):
                    self.subject().execute()
                self.assertFalse(self.args.root.exists())

    def test_invalid_token_permissions_and_paths_are_rejected_without_disclosure(self):
        path, token = self.enable()
        for content in (b"", b"\r\n", token + b"\nINJECTED=true", token + b"$EXPANSION",
                        b"a" * 259, b"\xff"):
            with self.subTest(content=content):
                path.write_bytes(content)
                with self.assertRaises(installer.InstallError) as raised:
                    self.subject()
                self.assertNotIn(token.decode(), str(raised.exception))
                self.assertIsNone(raised.exception.__cause__)
        path.write_bytes(token)
        path.chmod(0o644)
        with self.assertRaises(installer.InstallError):
            self.subject()
        path.chmod(0o600)
        link = self.base / "token-link"
        link.symlink_to(path)
        for target in (link, self.args.root / "token", self.recovery / "token", self.assets / "token"):
            with self.subTest(target=target):
                self.configure(manageDnsRecords=True, cloudflare={"zoneId": "a" * 32, "apiTokenFile": str(target)})
                with self.assertRaises(installer.InstallError):
                    self.subject()
        self.assertFalse(self.args.root.exists())

    def test_resume_requires_original_configuration(self):
        _, token = self.enable()
        self.install()
        other = self.base / "moved-token"
        self.write(other, token)
        self.configure(manageDnsRecords=True, cloudflare={"zoneId": "a" * 32, "apiTokenFile": str(other)})
        with self.assertRaisesRegex(installer.InstallError, "original configuration"):
            self.subject().execute()

    def legacy_installation(self):
        """A pre-secret-store installation: its bundle ships the overlay and mounts an installer-owned copy."""
        path, token = self.enable()
        self.payload[installer.CLOUDFLARE_FILE] = b"# synthetic legacy overlay\n"
        self.package()
        subject, _, _ = self.install()
        del subject.state["managedDnsCredential"]
        installer.atomic_json(subject.state_path, subject.state)
        self.write(subject.root / "secrets/cloudflare-api-token", token)
        self.args.command = "maintenance"
        subject = self.subject()
        subject.load_state()
        return subject, path, token

    def test_upgrade_imports_legacy_mounted_token_once_then_drops_overlay(self):
        subject, path, token = self.legacy_installation()
        legacy = subject.root / "secrets/cloudflare-api-token"
        # The previous release keeps its mount until the bundle switches (stop and rollback paths).
        command, env = subject.compose_invocation("stop", "api", "worker")
        self.assertIn(str(subject.root / "bundle" / installer.CLOUDFLARE_FILE), command)
        self.assertEqual("a" * 32, env["SELFRUN_CLOUDFLARE_ZONE_ID"])
        del self.payload[installer.CLOUDFLARE_FILE]
        self.package()
        os.rename(subject.root / "bundle", subject.root / "bundle-previous")
        subject.manifest = subject.installed = self.manifest
        subject.extract()
        failed = ManagedDnsImport(returncode=1, stderr=b'{"code":"managed_dns_validation_unavailable","message":"x"}')
        with failed.patch(), self.assertRaisesRegex(installer.InstallError, "validation was unavailable"):
            subject.import_managed_dns()
        self.assertEqual(token, legacy.read_bytes())
        self.assertNotIn("managedDnsCredential", subject.state)
        importer = ManagedDnsImport()
        with importer.patch():
            subject.import_managed_dns()
            subject.import_managed_dns()
        self.assertEqual(1, len(importer.calls))
        imported, stdin, imported_env = importer.calls[0]
        self.assertEqual(token + b"\n", stdin)
        self.assert_no_token(token, imported, imported_env, subject.state)
        self.assertNotIn(str(subject.root / "bundle" / installer.CLOUDFLARE_FILE), imported)
        self.assertFalse(legacy.exists())
        self.assertEqual("stored", json.loads(subject.state_path.read_text())["managedDnsCredential"])
        self.assertEqual(token + b"\r\n", path.read_bytes(), "The operator's input file is never removed.")
        command, env = subject.compose_invocation("up", "-d", "api", "worker")
        self.assertNotIn(str(subject.root / "bundle" / installer.CLOUDFLARE_FILE), command)
        self.assertNotIn("SELFRUN_CLOUDFLARE_ZONE_ID", env)

    def test_legacy_copy_is_kept_while_the_installed_bundle_still_mounts_it(self):
        subject, _, token = self.legacy_installation()
        legacy = subject.root / "secrets/cloudflare-api-token"
        with ManagedDnsImport().patch():
            subject.import_managed_dns()
        self.assertEqual(token, legacy.read_bytes())
        legacy.write_bytes(b"bad token\n")
        with self.assertRaisesRegex(installer.InstallError, "Legacy Cloudflare credential is incomplete"):
            subject.compose_invocation("config")

    def test_compose_renders_no_cloudflare_token_secret_or_environment(self):
        if shutil.which("docker") is None or subprocess.run(
                ["docker", "compose", "version"], capture_output=True).returncode:
            self.skipTest("docker compose CLI unavailable")
        self.payload["compose.yml"] = (BUNDLE / "compose.yml").read_bytes()
        self.payload["images.env"] = b""
        self.manifest["images"] = {name: f"example.test/{name}@sha256:" + "a" * 64
                                   for name in ("api", "dashboard", "worker")}
        self.manifest["dependencies"] = {name: f"example.test/{name}@sha256:" + "b" * 64
                                         for name in ("postgres", "openbao", "kratos", "caddy", "registry")}
        self.package()
        _, token = self.enable()
        managed, _, _ = self.install()
        command, env = managed.compose_invocation("config", "--format", "json")
        output = subprocess.run(command, env=env, capture_output=True, check=True).stdout
        self.assertNotIn(token, output)
        self.assertNotIn(b"cloudflare", output.lower())
        rendered = json.loads(output)
        for name in ("api", "worker"):
            self.assertEqual("true", rendered["services"][name]["environment"]["ManagedDomains__ManageDnsRecords"])


class RegistryRelayTests(unittest.TestCase):
    setUp = InstallerTests.setUp
    write = staticmethod(InstallerTests.write)
    fixture_chain = InstallerTests.fixture_chain
    subject = InstallerTests.subject

    def configure(self, **options):
        config = json.loads(self.config.read_text())
        config.pop("registryRelay", None)
        config.update(options)
        self.config.write_text(json.dumps(config))

    def package(self):
        archive = self.assets / self.manifest["bundle"]["name"]
        with tarfile.open(archive, "w:gz") as target:
            for name, data in self.payload.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        self.manifest["bundle"]["sha256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
        self.manifest["files"] = {name: hashlib.sha256(data).hexdigest() for name, data in self.payload.items()}
        (self.assets / "server-manifest.json").write_text(json.dumps(self.manifest))

    def enable(self, **overrides):
        access_key = self.base / "relay-access-key-id"
        secret_key = self.base / "relay-secret-access-key"
        access_value = b"synthetic-relay-access-key"
        secret_value = b"synthetic-relay-secret+/="
        self.write(access_key, access_value + b"\n")
        self.write(secret_key, secret_value + b"\r\n")
        settings = {
            "enabled": True,
            "endpoint": "https://account-id.r2.cloudflarestorage.com",
            "region": "auto",
            "bucket": "private-image-relay",
            "accessKeyIdFile": str(access_key),
            "secretAccessKeyFile": str(secret_key),
        }
        settings.update(overrides)
        self.configure(registryRelay=settings)
        self.payload[installer.REGISTRY_RELAY_FILE] = (BUNDLE / installer.REGISTRY_RELAY_FILE).read_bytes()
        self.package()
        return access_value, secret_value

    def test_omitted_relay_preserves_existing_install_and_adds_no_secrets_or_compose_settings(self):
        subject = self.subject()
        subject.execute()
        secrets_before = {
            path.relative_to(subject.root / "secrets"): path.read_bytes()
            for path in (subject.root / "secrets").rglob("*") if path.is_file()
        }
        command, env = subject.compose_invocation("config")
        self.assertIsNone(subject.registry_relay)
        self.assertIsNone(subject.registry_relay_credentials)
        self.assertNotIn(str(subject.root / "bundle" / installer.REGISTRY_RELAY_FILE), command)
        self.assertFalse(any(key.startswith("SELFRUN_REGISTRY_RELAY_") for key in env))
        self.assertFalse(any("registry-relay-" in path.as_posix() for path in secrets_before))

        resumed = self.subject()
        resumed.execute()
        resumed.load_state(manifest=self.manifest)
        self.assertEqual(secrets_before, {
            path.relative_to(resumed.root / "secrets"): path.read_bytes()
            for path in (resumed.root / "secrets").rglob("*") if path.is_file()
        })

    def test_enabled_relay_imports_root_protected_credentials_without_leaking_them(self):
        access_value, secret_value = self.enable()
        subject = self.subject()
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            result = subject.execute()
        command, env = subject.compose_invocation("up", "-d", "api", "worker")
        output = stdout.getvalue() + stderr.getvalue()
        values = (access_value.decode(), secret_value.decode())
        for value in values:
            self.assertNotIn(value, output)
            self.assertNotIn(value, json.dumps([command, env, subject.state, result]))
            self.assertNotIn(value.encode(), (subject.root / "bundle/images.env").read_bytes())

        secrets_dir = subject.root / "secrets"
        for name, value in (("registry-relay-access-key-id", access_value),
                        ("registry-relay-secret-access-key", secret_value)):
            path = secrets_dir / name
            self.assertEqual(value, path.read_bytes())
            self.assertEqual(0o600, path.stat().st_mode & 0o777)
        self.assertIn(str(subject.root / "bundle" / installer.REGISTRY_RELAY_FILE), command)
        self.assertEqual("https://account-id.r2.cloudflarestorage.com", env["SELFRUN_REGISTRY_RELAY_ENDPOINT"])
        self.assertEqual("33554432", env["SELFRUN_REGISTRY_RELAY_PART_SIZE_BYTES"])
        self.assertNotIn("Registry__Relay__AccessKeyId", env)
        self.assertNotIn("Registry__Relay__SecretAccessKey", env)
        state_bytes = subject.state_path.read_bytes()
        resumed = self.subject()
        resumed.execute()
        resumed.load_state(manifest=self.manifest)
        self.assertEqual(state_bytes, resumed.state_path.read_bytes())
        self.assertEqual(access_value, (secrets_dir / "registry-relay-access-key-id").read_bytes())
        self.assertEqual(secret_value, (secrets_dir / "registry-relay-secret-access-key").read_bytes())
        external_secret = Path(json.loads(self.config.read_text())["registryRelay"]["secretAccessKeyFile"])
        external_secret.write_bytes(b"synthetic-changed-relay-secret")
        with self.assertRaisesRegex(installer.InstallError, "Registry relay credential differs"):
            self.subject().load_state(manifest=self.manifest)
        self.assertEqual(secret_value, (secrets_dir / "registry-relay-secret-access-key").read_bytes())

    def test_relay_settings_are_validated_before_host_mutation_and_input_errors_are_redacted(self):
        access_value, secret_value = self.enable()
        valid = json.loads(self.config.read_text())["registryRelay"]
        invalid = (
            {"endpoint": "http://objects.example.test"},
            {"endpoint": "https://user:password@objects.example.test"},
            {"endpoint": "https://objects.example.test/path"},
            {"endpoint": "http://127.0.0.1:9000", "allowInsecureLoopback": False},
            {"bucket": "../unsafe"},
            {"prefix": "../unsafe/"},
            {"partSizeBytes": 1024},
            {"urlLifetime": "03:00:00"},
            {"accessKeyId": access_value.decode()},
        )
        for change in invalid:
            with self.subTest(change=change):
                self.configure(registryRelay=valid | change)
                with mock.patch.object(self.host, "tools", side_effect=AssertionError("No host calls")):
                    with self.assertRaises(installer.InstallError) as raised:
                        self.subject().execute()
                self.assertNotIn(access_value.decode(), str(raised.exception))
                self.assertNotIn(secret_value.decode(), str(raised.exception))
                self.assertFalse(self.args.root.exists())

        self.configure(registryRelay=None)
        with self.assertRaises(installer.InstallError):
            self.subject()
        self.assertFalse(self.args.root.exists())

        secret_path = Path(valid["secretAccessKeyFile"])
        secret_path.write_bytes(secret_value + b"\nleaked-line\n")
        with self.assertRaises(installer.InstallError) as raised:
            self.subject()
        self.assertNotIn(secret_value.decode(), str(raised.exception))
        self.assertFalse(self.args.root.exists())

    def test_loopback_http_is_only_enabled_by_explicit_test_override(self):
        self.enable(endpoint="http://127.0.0.1:9000", allowInsecureLoopback=True)
        self.assertIsNotNone(self.subject().registry_relay)

    def test_compose_mounts_relay_credentials_only_into_api_and_worker(self):
        if shutil.which("docker") is None or subprocess.run(
                ["docker", "compose", "version"], capture_output=True).returncode:
            self.skipTest("docker compose CLI unavailable")
        self.payload["compose.yml"] = (BUNDLE / "compose.yml").read_bytes()
        self.payload["images.env"] = b""
        self.manifest["images"] = {
            name: f"example.test/{name}@sha256:" + "a" * 64
            for name in ("api", "dashboard", "worker")
        }
        self.manifest["dependencies"] = {
            name: f"example.test/{name}@sha256:" + "b" * 64
            for name in ("postgres", "openbao", "kratos", "caddy", "registry")
        }
        access_value, secret_value = self.enable()
        subject = self.subject()
        subject.execute()
        command, env = subject.compose_invocation("config", "--format", "json")
        output = subprocess.run(command, env=env, capture_output=True, check=True).stdout
        self.assertNotIn(access_value, output)
        self.assertNotIn(secret_value, output)
        rendered = json.loads(output)
        for service_name in ("api", "worker"):
            service = rendered["services"][service_name]
            self.assertEqual("true", service["environment"]["Registry__Enabled"])
            self.assertEqual("true", service["environment"]["Registry__Relay__Enabled"])
            self.assertEqual("/run/secrets/registry-relay-access-key-id",
                             service["environment"]["Registry__Relay__AccessKeyIdFile"])
            self.assertEqual("/run/secrets/registry-relay-secret-access-key",
                             service["environment"]["Registry__Relay__SecretAccessKeyFile"])
            self.assertEqual("http://registry:5000", service["environment"]["Registry__BackendUrl"])
            sources = [entry["source"] for entry in service["secrets"]]
            self.assertIn("registry-relay-access-key-id", sources)
            self.assertIn("registry-relay-secret-access-key", sources)
            self.assertIn("registry-signing.key", sources)
        registry = rendered["services"]["registry"]
        self.assertNotIn("ports", registry)
        self.assertNotIn("registry-signing.key", [entry["source"] for entry in registry["secrets"]])
        for service_name, service in rendered["services"].items():
            if service_name not in ("api", "worker"):
                self.assertNotIn("registry-relay-access-key-id",
                                 [entry["source"] for entry in service.get("secrets", [])])
                self.assertNotIn("registry-relay-secret-access-key",
                                 [entry["source"] for entry in service.get("secrets", [])])


if __name__ == "__main__":
    unittest.main()
