import base64
import copy
import errno
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import types
import unittest
from unittest import mock
import uuid


REPOSITORY = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("instance_upgrade", Path(__file__).with_name("instance_upgrade.py"))
upgrade = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(upgrade)
LOCAL_SPEC = importlib.util.spec_from_file_location("upgrade_test_local", Path(__file__).with_name("local_source.py"))
local = importlib.util.module_from_spec(LOCAL_SPEC)
LOCAL_SPEC.loader.exec_module(local)
STRICT_PROTECTED = upgrade.protected


class UpgradeTests(unittest.TestCase):
    def setUp(self):
        artifacts = REPOSITORY / ".local/artifacts/instance-upgrade-tests"
        artifacts.mkdir(parents=True, exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(dir=artifacts)
        self.addCleanup(self.temporary.cleanup)
        self.base = Path(self.temporary.name)
        self.root = self.base / "state"
        self.root.mkdir()
        self.source = self.base / "source"
        self.source.mkdir()
        self.request = {"protocolVersion": 1, "instanceUrl": "https://console.example.test",
                        "expectedRevision": "a" * 40, "sourceSha256": "b" * 64,
                        "tag": "server-v1.0.0-local.2", "operationId": str(uuid.uuid4())}
        self.metadata = {"sourceRevision": "c" * 40, "serverVersion": "1.0.0-local.2",
                         "cliCompatibility": {"protocolVersion": 1}}
        self.contract = upgrade.read(REPOSITORY / "packaging/server/upgrade.json")
        self.target = upgrade.read(REPOSITORY / "packaging/server/release.json")
        release = self.source / "packaging/server"
        release.mkdir(parents=True)
        (release / "release.json").write_text(json.dumps(self.target))
        self.patches = [
            mock.patch.object(upgrade, "ROOT", self.root),
            mock.patch.object(upgrade, "INSTALLATION", self.base / "installation/installation.json"),
            mock.patch.object(upgrade, "protected", side_effect=lambda path, directory=None: Path(path)),
        ]
        for patch in self.patches:
            patch.start()
            self.addCleanup(patch.stop)
        self.addCleanup(setattr, upgrade, "COMMAND_LOG", None)
        self.local = mock.Mock()
        self.data = self.base / "persistent"
        self.data.mkdir()
        (self.data / "customer.txt").write_text("customer data before upgrade")
        self.configuration = self.base / "compose.json"
        self.configuration.write_text('{"secret":"synthetic-only"}')
        self.manifest = self.base / "server-release.json"
        self.installed = {**self.target, "sourceRevision": "a" * 40, "serverVersion": "1.0.0-local.1"}
        self.manifest.write_text(json.dumps(self.installed))
        images = {"control": "sha256:" + "1" * 64, "jobs": "sha256:" + "2" * 64,
                  "web": "sha256:" + "3" * 64, "storage": "sha256:" + "4" * 64,
                  "vault": "sha256:" + "5" * 64}
        self.discovery = {
            "layout": "compose-v1", "installed": self.installed, "project": "arbitrary",
            "cwd": str(self.base), "apiService": "control", "apiUrl": "https://api.example.test",
            "installationId": str(uuid.uuid4()), "manifest": str(self.manifest),
            "roles": {"control": "api", "jobs": "worker", "web": "dashboard"},
            "dataPaths": [str(self.data)],
            "configFiles": {str(self.configuration): upgrade.sha(self.configuration),
                            str(self.manifest): upgrade.sha(self.manifest)},
            "containers": {name: {"id": name, "image": image, "running": True} for name, image in images.items()},
            "model": {"name": "arbitrary", "services": {
                name: {"image": image, "environment": {"KEEP": "all$literal$bytes"},
                       "volumes": [{"type": "bind", "source": str(self.data), "target": "/data"}],
                       **({"ports": [{"target": 8080, "published": "9021", "host_ip": "127.0.0.1"}]} if name == "web" else {})}
                for name, image in images.items()},
                "volumes": {"existing": {"name": "retained-name"}}, "networks": {"default": {"name": "retained-net"}}},
            "openbaoRecovery": {"service": "vault", "flags": ["-address=http://vault:8200", "-format=json"],
                                "autoUnseal": True}
        }
        policy = upgrade.deployment_ownership(self.base)
        for path in self.discovery["configFiles"]:
            upgrade.compose_input(Path(path), policy, False)
        upgrade.mount_path(self.data, policy)
        self.discovery["externalOwnership"] = policy
        self.bao_processes = {"bao": b"/bin/bao\0server\0", "vault": b"/bin/bao\0server\0"}
        self.bao_children = {}

    def bao_probe(self, command, **kwargs):
        if command[:2] == ["docker", "exec"] and command[3:] == ["cat", "/proc/1/cmdline"]:
            return self.bao_processes.get(command[2], b"/usr/bin/unrelated\0")
        if command[:2] == ["docker", "exec"] and command[-1] == "version":
            return b"OpenBao v2.5.0 (synthetic-build)\n"
        if command[:2] == ["docker", "top"] and command[3:] == ["-eo", "pid,comm,args"]:
            return self.bao_children.get(command[2], b"PID COMMAND COMMAND\n")
        self.fail("Unexpected runtime discovery command: " + repr(command))

    def bao_container(self, identity="bao", reference="openbao/openbao:fixture", image=None, service="vault"):
        return {"Id": identity, "Image": image or "sha256:" + "5" * 64, "State": {"Running": True},
                "Config": {"Image": reference, "Labels": {"com.docker.compose.service": service}}}

    def engine(self, phase="prepared"):
        engine = upgrade.Engine(self.request, self.source, self.metadata, self.contract, self.local)
        engine.record = {"schemaVersion": 1, "phaseVersion": 1, "request": self.request,
                         "discovery": copy.deepcopy(self.discovery), "targetRevision": self.metadata["sourceRevision"],
                         "sourceSha256": self.request["sourceSha256"],
                         "creatorRunnerSha256": upgrade.sha(Path(upgrade.__file__)), "backupSchemaVersion": 1,
                         "backupRoot": str(self.root / "backups"), "backupExclusions": [], "planSha256": {}}
        upgrade.atomic_compose(engine.directory / "previous.json", self.discovery["model"])
        upgrade.atomic_compose(engine.directory / "candidate.json", self.discovery["model"])
        engine.record["planSha256"] = {name: upgrade.sha(engine.directory / name)
                                       for name in ("previous.json", "candidate.json")}
        engine.save(phase)
        return engine

    def encode(self, value=None):
        return base64.b64encode(json.dumps(self.request if value is None else value).encode()).decode()

    def restore_runtime(self, engine, authority=None):
        authority = authority if authority is not None else {
            "installationId": self.discovery["installationId"], "epoch": 1,
            "hostId": "fixture-host", "localHostId": "fixture-host",
            "localHostAuthorized": True, "state": "open", "holderOperationId": self.request["operationId"]}
        events = []

        def compose(model, *arguments, input=None):
            events.append((model, arguments))
            if "maintenance" not in arguments:
                return b""
            action = arguments[-2]
            operation = json.loads(input)["operationId"]
            if action == "fence":
                if authority["state"] == "open" and authority["holderOperationId"] == operation:
                    raise upgrade.Refused("maintenance_operation_completed")
                if authority["state"] == "fenced" and authority["holderOperationId"] != operation:
                    raise upgrade.Refused("maintenance_fence_held")
                authority.update(state="fenced", holderOperationId=operation)
            elif action == "release":
                if authority["holderOperationId"] != operation:
                    raise upgrade.Refused("maintenance_holder_mismatch")
                authority["state"] = "open"
            if action == "drain-status":
                drained = authority["state"] == "fenced" and authority["holderOperationId"] == operation
                result = {"result": "drained" if drained else "not_drained",
                          "status": {"authority": authority}}
            else:
                result = {"result": "ok", "authority": authority}
            return json.dumps({"operation": action, **result}).encode()

        engine.compose = mock.Mock(side_effect=compose)
        engine.verify_restore_scope = mock.Mock()
        engine.verify_live = mock.Mock()
        engine.restart_previous = mock.Mock(side_effect=lambda *args: authority.update(
            state="fenced", holderOperationId=self.request["operationId"]))
        return authority, events

    def test_request_rejects_protocol_unknown_fields_and_noncanonical_identity(self):
        self.assertEqual(self.request, upgrade.request_value(self.encode()))
        for value in ({**self.request, "protocolVersion": True}, {**self.request, "protocolVersion": 2},
                      {**self.request, "unexpected": "field"}, {**self.request, "operationId": "../escape"},
                      {**self.request, "instanceUrl": "https://user:secret@example.test"},
                      {**self.request, "instanceUrl": "https://console.example.test/path"}):
            with self.subTest(value=value), self.assertRaises((ValueError, TypeError)):
                upgrade.request_value(self.encode(value))

    def test_operation_request_is_persistent_and_uuid_cannot_be_rebound(self):
        engine = self.engine()
        self.assertEqual(self.request, upgrade.read(engine.directory / "request.json"))
        with self.assertRaisesRegex(upgrade.Refused, "pinned"):
            upgrade.Engine({**self.request, "sourceSha256": "e" * 64},
                           self.source, self.metadata, self.contract, self.local)

    def test_unknown_transition_rejected_before_discovery_can_persist_plan(self):
        with mock.patch.object(upgrade, "compose_discover", return_value=self.discovery), \
                mock.patch.object(upgrade, "public_revision") as public:
            engine = upgrade.Engine(self.request, self.source, self.metadata, {"transitions": {}}, self.local)
            with self.assertRaisesRegex(upgrade.Refused, "qualified transition"):
                engine.discover()
            self.assertFalse(engine.record_path.exists())
            public.assert_not_called()
        for key in ("configurationSchemaVersion", "identitySchemaVersion", "dependencies"):
            with self.subTest(key=key), self.assertRaises(upgrade.Refused):
                upgrade.compatible(self.contract, "compose-v1", self.installed,
                                   {**self.target, key: 999 if key != "dependencies" else {"new": "image"}})

    def test_prepare_provisions_only_missing_declared_backup_package(self):
        manifest = copy.deepcopy(self.contract)
        manifest["hostPrerequisites"]["ubuntu"]["packages"]["already-present"] = ["existing-helper"]
        engine = self.engine("checked")
        engine.contract = manifest
        engine.discover, engine.recheck, engine.authority = mock.Mock(), mock.Mock(), mock.Mock()
        missing, commands = {"age-keygen"}, []

        def which(name):
            return None if name in missing else "/usr/bin/" + name

        def run(command, **kwargs):
            commands.append(command)
            if "install" in command:
                missing.clear()
            return b""

        with mock.patch.object(upgrade.shutil, "which", side_effect=which), \
                mock.patch.object(upgrade.platform, "freedesktop_os_release",
                                  return_value={"ID": "ubuntu", "VERSION_ID": "24.04"}), \
                mock.patch.object(upgrade, "run", side_effect=run), \
                mock.patch.object(upgrade, "crypto", side_effect=upgrade.Refused("Bootstrap checkpoint reached.")):
            with self.assertRaisesRegex(upgrade.Refused, "Bootstrap checkpoint reached"):
                engine.prepare()
            self.assertEqual(["age"], commands[-1][commands[-1].index("--no-install-recommends") + 1:])
            self.assertIn("APT::Get::AllowUnauthenticated=false", commands[-1])
            self.assertIn("Acquire::AllowInsecureRepositories=false", commands[0])
            upgrade.provision_host_prerequisites(manifest)
            self.assertEqual(2, len(commands))
        engine.local.build_images.assert_not_called()
        engine.authority.assert_not_called()

    def test_missing_package_failure_and_unsupported_host_refuse_before_crypto_build_or_fence(self):
        engine = self.engine("checked")
        engine.discover, engine.recheck, engine.authority = mock.Mock(), mock.Mock(), mock.Mock()
        with mock.patch.object(upgrade.shutil, "which", side_effect=lambda name: "/usr/bin/apt-get" if name == "apt-get" else None), \
                mock.patch.object(upgrade.platform, "freedesktop_os_release",
                                  return_value={"ID": "ubuntu", "VERSION_ID": "24.04"}), \
                mock.patch.object(upgrade, "run", side_effect=upgrade.Refused("Signed package update failed.")), \
                mock.patch.object(upgrade, "crypto") as encryption:
            with self.assertRaisesRegex(upgrade.Refused, "Signed package update failed"):
                engine.prepare()
        encryption.assert_not_called()
        engine.local.build_images.assert_not_called()
        engine.authority.assert_not_called()
        self.assertEqual("checked", engine.record["phase"])
        for release in ({"ID": "debian", "VERSION_ID": "12"}, {"ID": "ubuntu", "VERSION_ID": "22.04"}):
            with self.subTest(release=release), mock.patch.object(upgrade.shutil, "which", return_value=None), \
                    mock.patch.object(upgrade.platform, "freedesktop_os_release", return_value=release), \
                    mock.patch.object(upgrade, "run") as mutation:
                with self.assertRaisesRegex(upgrade.Refused, "supported Ubuntu"):
                    upgrade.provision_host_prerequisites(self.contract)
                mutation.assert_not_called()

    def test_check_and_status_never_provision_packages(self):
        engine = upgrade.Engine(self.request, self.source, self.metadata, self.contract, self.local)
        engine.authority = mock.Mock(return_value={"authority": {"state": "open"}})
        with mock.patch.object(upgrade, "compose_discover", return_value=self.discovery), \
                mock.patch.object(upgrade, "public_revision"), \
                mock.patch.object(upgrade, "provision_host_prerequisites") as packages:
            self.assertEqual("checked", engine.execute("check")["state"])
            engine.execute("status")
        packages.assert_not_called()

    def test_authority_uses_real_nested_drain_status_and_refuses_unauthorized_host(self):
        engine = self.engine()
        result = {"operation": "drain-status", "result": "drained",
                  "status": {"authority": {"localHostAuthorized": True, "state": "fenced"}}}
        engine.compose = mock.Mock(return_value=json.dumps(result).encode())
        self.assertEqual("drained", engine.authority("drain-status")["result"])
        result["status"]["authority"]["localHostAuthorized"] = False
        engine.compose.return_value = json.dumps(result).encode()
        with self.assertRaisesRegex(upgrade.Refused, "hold installation authority"):
            engine.authority("drain-status")
        del result["status"]
        result["authority"] = {"localHostAuthorized": True}
        engine.compose.return_value = json.dumps(result).encode()
        with self.assertRaises(upgrade.Refused):
            engine.authority("drain-status")

    def test_safe_archive_checks_runner_identity_and_traversal_before_importing_helper(self):
        for name, runner_bytes in (("normal", b"another runner"), ("../escape", None)):
            path = self.base / (name.replace("/", "_") + ".tar.gz")
            with tarfile.open(path, "w:gz") as archive:
                for member_name, data in [
                    ("scripts/self-hosting/instance_upgrade.py", runner_bytes or Path(upgrade.__file__).read_bytes()),
                    ("scripts/self-hosting/local_source.py", b"raise AssertionError('must not execute')"),
                    *(([("../escape", b"unsafe")]) if name != "normal" else []),
                ]:
                    member = tarfile.TarInfo(member_name)
                    member.size = len(data)
                    archive.addfile(member, io.BytesIO(data))
            digest = upgrade.sha(path)
            destination = self.root / "releases" / digest
            destination.mkdir(parents=True)
            shutil.copyfile(path, destination / "source.tar.gz")
            with self.subTest(name=name), self.assertRaisesRegex(upgrade.Refused, "Runner|Unsafe"):
                upgrade.selected_source({**self.request, "sourceSha256": digest}, Path(upgrade.__file__))

    def test_archive_full_verification_uses_existing_safe_source_extractor(self):
        archive = self.base / "valid.tar.gz"
        descriptor = {"schemaVersion": 1, "kind": upgrade.TRUST, "sourceRevision": "c" * 40,
                      "serverVersion": "1.0.0-local.2", "cliCompatibility": {"protocolVersion": 1}}
        files = {
            "scripts/self-hosting/instance_upgrade.py": Path(upgrade.__file__).read_bytes(),
            "scripts/self-hosting/local_source.py": Path(local.__file__).read_bytes(),
            "packaging/server/upgrade.json": json.dumps(self.contract).encode(),
            "selfrun-local-source.json": json.dumps(descriptor).encode(),
        }
        with tarfile.open(archive, "w:gz") as target:
            for name, data in files.items():
                member = tarfile.TarInfo(name)
                member.size = len(data)
                target.addfile(member, io.BytesIO(data))
        digest = upgrade.sha(archive)
        release = self.root / "releases" / digest
        release.mkdir(parents=True)
        shutil.copyfile(archive, release / "source.tar.gz")
        source, metadata, contract, helper = upgrade.selected_source({**self.request, "sourceSha256": digest},
                                                                    Path(upgrade.__file__))
        self.assertEqual(descriptor, metadata)
        self.assertEqual(self.contract, contract)
        self.assertTrue((source / "scripts/self-hosting/local_source.py").exists())
        self.assertTrue(callable(helper.extract_source))

    def test_shared_foreign_data_and_system_mounts_are_rejected(self):
        selected = [{"Id": "ours", "Mounts": [{"Type": "bind", "RW": True, "Source": str(self.data)}]}]
        foreign = {"Id": "foreign", "Mounts": [{"RW": True, "Source": str(self.data / "nested")}]}
        with self.assertRaisesRegex(upgrade.Refused, "shared"):
            upgrade.persistent_paths(selected, selected + [foreign])
        for path in ("/", "/var", "/etc/private/credentials", "/dev/sda"):
            with self.subTest(path=path), self.assertRaisesRegex(upgrade.Refused, "Unsafe"):
                upgrade.mount_path(path)

    def test_effective_compose_roundtrip_preserves_literal_dollars(self):
        target = self.base / "frozen.json"
        upgrade.atomic_compose(target, self.discovery["model"])
        saved = upgrade.read(target)
        self.assertEqual("all$$literal$$bytes", saved["services"]["control"]["environment"]["KEEP"])
        self.assertEqual(self.discovery["model"]["volumes"], saved["volumes"])

    def test_apply_publishes_selected_release_identity_only_after_backing_up_previous_manifest(self):
        self.installed.update(releaseTag="server-v1.0.0-local.1", cliCompatibility={
            "protocolVersion": 1, "minimumVersion": None, "maximumExclusiveVersion": None,
            "sourceRevisions": [self.installed["sourceRevision"]]})
        self.discovery["installed"] = copy.deepcopy(self.installed)
        self.manifest.write_text(json.dumps(self.installed))
        previous = self.manifest.read_bytes()
        self.metadata["cliCompatibility"] = {
            "protocolVersion": 1, "minimumVersion": None, "maximumExclusiveVersion": None,
            "sourceRevisions": [self.metadata["sourceRevision"]]}
        engine = self.engine()
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(return_value={"result": "drained"})
        events = []
        backup = self.root / "backups" / self.request["operationId"]

        def capture():
            self.assertEqual("capturing", engine.record["phase"])
            self.assertEqual(previous, self.manifest.read_bytes())
            backup.mkdir(parents=True)
            shutil.copyfile(self.manifest, backup / "previous-manifest.json")
            events.append("backup")
            return str(backup)

        def compose(*args, **kwargs):
            if "migrate" in args:
                self.assertEqual(previous, self.manifest.read_bytes())
                self.assertEqual(["backup"], events)
                events.append("migrate")
            elif args[:2] == ("candidate.json", "up"):
                manifest = upgrade.read(self.manifest)
                self.assertEqual(self.request["tag"], manifest["releaseTag"])
                self.assertEqual("server-v" + manifest["serverVersion"], manifest["releaseTag"])
                self.assertEqual(self.metadata["serverVersion"], manifest["serverVersion"])
                self.assertRegex(manifest["sourceRevision"], r"^[0-9a-f]{40}$")
                self.assertEqual(self.metadata["sourceRevision"], manifest["sourceRevision"])
                self.assertEqual(1, manifest["schemaVersion"])
                self.assertEqual(self.metadata["cliCompatibility"], manifest["cliCompatibility"])
                self.assertEqual(1, manifest["cliCompatibility"]["protocolVersion"])
                self.assertEqual([manifest["sourceRevision"]], manifest["cliCompatibility"]["sourceRevisions"])
                self.assertEqual(["backup", "migrate"], events)
                events.append("start")
            return b""

        engine.capture = mock.Mock(side_effect=capture)
        engine.compose = mock.Mock(side_effect=compose)
        engine.verify_live = mock.Mock(side_effect=lambda *args: events.append("verified"))
        with mock.patch.object(upgrade, "run", return_value=b""):
            result = engine.apply()
        self.assertEqual("upgraded", result["state"])
        self.assertEqual(["backup", "migrate", "start", "verified"], events)
        self.assertEqual(previous, (backup / "previous-manifest.json").read_bytes())
        self.assertEqual(self.installed, engine.record["discovery"]["installed"])
        engine.verify_live.assert_called_once_with(self.metadata["sourceRevision"], "candidate.json")
        engine.authority.assert_called_with("release", "candidate.json")

    def test_backup_failure_resumes_originals_but_never_advances_to_migration(self):
        engine = self.engine()
        events = []
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(side_effect=lambda action, *args: events.append(action) or {"result": "drained"})
        engine.compose = mock.Mock(side_effect=lambda *args, **kwargs: events.append(args) or b"")
        engine.capture = mock.Mock(side_effect=upgrade.Refused("synthetic capture failure"))
        with mock.patch.object(upgrade, "run", side_effect=lambda command, **kwargs: events.append(tuple(command)) or b""):
            with self.assertRaisesRegex(upgrade.Refused, "capture failure"):
                engine.apply()
        self.assertFalse(any(isinstance(event, tuple) and "migrate" in event for event in events))
        self.assertIn(("previous.json", "stop", "control", "jobs", "web"), events)
        self.assertIn(("previous.json", "up", "-d", "--no-deps", "control", "jobs", "web"), events)
        self.assertIn(("docker", "unpause", "storage"), events)
        self.assertIn("release", events)
        self.assertFalse(engine.record["recoveryRequired"])

    def test_migration_failure_stays_fenced_stopped_and_never_blindly_replays(self):
        engine = self.engine()
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(return_value={"result": "drained"})
        engine.capture = mock.Mock(return_value=str(self.root / "backups/complete"))
        events = []

        def compose(*args, **kwargs):
            events.append(args)
            if "migrate" in args:
                raise upgrade.Refused("synthetic migration may have committed")
            return b""

        engine.compose = mock.Mock(side_effect=compose)
        with mock.patch.object(upgrade, "run", return_value=b""):
            with self.assertRaisesRegex(upgrade.Refused, "migration may"):
                engine.apply()
        self.assertTrue(engine.record["migrationMayHaveRun"])
        self.assertTrue(engine.record["recoveryRequired"])
        self.assertNotIn(mock.call("release", "candidate.json"), engine.authority.call_args_list)
        self.assertEqual(("candidate.json", "stop", "control", "jobs", "web"), events[-1])
        engine.compose.reset_mock()
        with self.assertRaisesRegex(upgrade.Refused, "interrupted activation"):
            engine.apply()
        engine.compose.assert_not_called()
        resumed = upgrade.Engine(self.request, self.source, self.metadata, self.contract, self.local)
        self.assertEqual("failed", resumed.record["phase"])
        with self.assertRaisesRegex(upgrade.Refused, "explicit recovery"):
            resumed.prepare()

    def test_snapshot_completes_before_migration_and_success_is_verified_before_release(self):
        engine = self.engine()
        events = []
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(side_effect=lambda action, *args: events.append(action) or {"result": "drained"})
        engine.capture = mock.Mock(side_effect=lambda: events.append("backup-complete") or "backup")
        engine.compose = mock.Mock(side_effect=lambda *args, **kwargs: events.append(args) or b"")
        engine.verify_live = mock.Mock(side_effect=lambda *args: events.append("verified"))
        with mock.patch.object(upgrade, "run", return_value=b""):
            self.assertEqual("upgraded", engine.apply()["state"])
        migration = ("candidate.json", "run", "--rm", "-T", "--no-deps", "control", "migrate")
        self.assertLess(events.index("backup-complete"), events.index(migration))
        self.assertLess(events.index("verified"), events.index("release"))
        self.assertEqual("c" * 40, upgrade.read(self.manifest)["sourceRevision"])

    def test_status_reads_current_authority_not_stale_success_record(self):
        engine = self.engine("upgraded")
        engine.authority = mock.Mock(return_value={"authority": {"state": "fenced", "localHostAuthorized": True}})
        result = engine.status()
        self.assertEqual("failed", result["state"])
        self.assertEqual("fenced", result["maintenance"])
        engine.authority.side_effect = upgrade.Refused("unavailable")
        self.assertEqual("unknown", engine.status()["maintenance"])

    def test_changed_prepared_plan_rejected_before_any_live_command(self):
        engine = self.engine()
        (engine.directory / "candidate.json").write_text("{}")
        engine.recheck = mock.Mock()
        engine.compose = mock.Mock()
        with self.assertRaisesRegex(upgrade.Refused, "immutable plan"):
            engine.apply()
        engine.recheck.assert_not_called()
        engine.compose.assert_not_called()

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_real_encrypted_snapshot_authenticates_all_data_and_excludes_own_destination(self):
        engine = self.engine()
        reserved = self.data / ".selfrun-upgrade-backups"
        reserved.mkdir()
        (reserved / "previous.age").write_bytes(b"not customer data")
        engine.record["backupRoot"] = str(reserved)
        engine.record["backupExclusions"] = [str(reserved)]
        with mock.patch.object(upgrade, "backup_directory",
                               side_effect=lambda path, policy, create=False: upgrade.mkdir(path) if create else Path(path)):
            directory = Path(engine.capture())
        manifest = upgrade.read(directory / "complete.json")
        encrypted = directory / "snapshot.tar.age"
        self.assertEqual(upgrade.sha(encrypted), manifest["sha256"])
        self.assertNotIn("customer data", encrypted.read_bytes().decode(errors="ignore"))
        plaintext = subprocess.check_output(["age", "-d", "-i", str(self.root / "keys/identity.txt"), str(encrypted)])
        with tarfile.open(fileobj=io.BytesIO(plaintext)) as snapshot:
            self.assertNotIn("0/.selfrun-upgrade-backups", snapshot.getnames())
            self.assertEqual(b"customer data before upgrade", snapshot.extractfile("0/customer.txt").read())
        encrypted.write_bytes(encrypted.read_bytes()[:-32] + b"corrupted authentication payload")
        with self.assertRaises((upgrade.Refused, tarfile.TarError, EOFError)):
            engine.authenticated_snapshot(encrypted, engine.snapshot_paths())

    def test_restore_refuses_backup_from_different_source_before_stopping(self):
        engine = self.engine("failed")
        backup = self.root / "backups" / self.request["operationId"]
        backup.mkdir(parents=True)
        upgrade.atomic(backup / "complete.json", {"schemaVersion": 1, "operationId": self.request["operationId"],
                                                "creatorRunnerSha256": "different", "sourceRevision": "a" * 40})
        engine.record["backup"] = str(backup)
        engine.compose = mock.Mock()
        with self.assertRaisesRegex(upgrade.Refused, "creator"):
            engine.restore()
        engine.compose.assert_not_called()

    def test_seed_delegation_keeps_original_config_public_addresses_and_source(self):
        engine = self.engine()
        seed = self.base / "seed"
        seed.mkdir()
        config = seed / "configuration.json"
        config.write_bytes(b'{"consoleUrl":"https://console.example.test"}')
        previous_archive = seed / "source.tar.gz"
        previous_archive.write_bytes(b"synthetic reviewed archive")
        previous_digest = upgrade.sha(previous_archive)
        engine.record["discovery"] = {"layout": "seeded-v1", "config": str(config),
                                      "configSha256": upgrade.sha(config), "archive": str(previous_archive),
                                      "previousSourceSha256": previous_digest, "installed": {"configuration": upgrade.read(config)},
                                      "recoveryDir": str(seed / "recovery"), "publicAddresses": ["192.0.2.41"]}
        engine.local.extract_source.return_value = {"serverVersion": "1.0.0-local.1"}
        with mock.patch.object(upgrade, "crypto", return_value=(self.root / "identity", self.root / "recipients", self.root / "backups")):
            command = engine.seed_command("restore", previous=True)
        self.assertIn(str(config), command)
        self.assertIn("192.0.2.41", command)
        self.assertIn(str(seed / "assets" / previous_digest / "source.tar.gz"), command)
        self.assertEqual(b'{"consoleUrl":"https://console.example.test"}', config.read_bytes())
        self.assertNotIn("--test-acme-directory", command)
        self.assertNotIn("--test-hetzner-api", command)

    def historical_orphan(self):
        return {"Id": "retired-container", "Image": "sha256:" + "8" * 64, "RestartCount": 0,
                "Path": "dotnet", "Args": ["Minicloud.RetiredComponent.dll"],
                "Config": {"Image": "retained-local:history", "Entrypoint": ["dotnet", "Minicloud.RetiredComponent.dll"],
                           "Labels": {"com.docker.compose.project": self.discovery["project"],
                                      "com.docker.compose.service": "removed-component"}},
                "HostConfig": {"RestartPolicy": {"Name": "unless-stopped"}},
                "State": {"Status": "exited", "Running": False, "Restarting": False, "Pid": 0,
                          "Paused": False, "Dead": False, "StartedAt": "earlier", "FinishedAt": "stopped"},
                "Mounts": [{"Type": "bind", "RW": False, "Source": str(self.base / "old-credential"),
                            "Destination": "/run/secrets/retired-credential"}]}

    def test_native_pretty_json_and_final_protocol_json_are_both_parsed_safely(self):
        status = {"initialized": True, "sealed": False, "type": "shamir", "t": 2}
        for output in (json.dumps(status, indent=2), "maintenance diagnostic\n" + json.dumps(status)):
            with self.subTest(output=output), mock.patch.object(upgrade, "run", return_value=output.encode()):
                self.assertEqual(status, upgrade.json_run(["native-status"]))
        with mock.patch.object(upgrade, "run", return_value=b'{"state":"clear","state":"fenced"}'):
            with self.assertRaises(upgrade.Refused):
                upgrade.json_run(["native-status"])

    def test_generic_compose_discovery_preserves_unrelated_services_and_immutable_images(self):
        project = "arbitrary"
        recovery = self.base / "original-recovery.json"
        recovery.write_text(json.dumps({"unseal_keys_b64": ["synthetic-share-1", "synthetic-share-2"]}))
        labels = {"com.docker.compose.project": project,
                  "com.docker.compose.project.working_dir": str(self.base),
                  "com.docker.compose.project.config_files": str(self.configuration),
                  "com.docker.compose.project.environment_file": str(self.configuration)}
        inventory = []
        for service, component in (("control", "Api"), ("jobs", "Worker"), ("web", None),
                                   ("storage", None), ("vault", None), ("logs", "Telemetry")):
            environment = []
            if service == "control":
                environment = ["Console__BaseUrl=" + self.request["instanceUrl"],
                               "ServerRelease__ManifestPath=/etc/selfrun/release.json",
                               "GitHub__ApiUrl=https://api.example.test",
                               "Bootstrap__InstallationId=" + self.discovery["installationId"],
                               "OpenBao__Address=http://vault:8200"]
            image = {"web": "example-dashboard:test", "vault": "openbao/openbao:test"}.get(service, "fixture:test")
            item = {"Id": service, "Image": "sha256:" + hashlib.sha256(service.encode()).hexdigest(),
                    "Config": {"Image": image, "Entrypoint": ["dotnet", "Selfrun." + component + ".dll"] if component else [],
                               "Env": environment, "Labels": {**labels, "com.docker.compose.service": service}},
                    "State": {"Running": True},
                    "Mounts": [{"Type": "bind", "RW": True, "Source": str(self.data), "Destination": "/data"}]}
            if service == "control":
                item["Mounts"].append({"Type": "bind", "RW": False, "Source": str(self.manifest),
                                       "Destination": "/etc/selfrun/release.json"})
            inventory.append(item)
        orphan = self.historical_orphan()
        inventory.append(orphan)
        model = copy.deepcopy(self.discovery["model"])
        model["services"]["logs"] = {"image": "fixture:mutable", "environment": {"KEEP": "yes"}}
        commands = []

        def fake_run(command, **kwargs):
            commands.append(command)
            if "config" in command:
                return json.dumps(model).encode()
            if "status" in command:
                return json.dumps({"initialized": True, "sealed": False, "type": "shamir", "t": 2}).encode()
            return self.bao_probe(command, **kwargs)

        with mock.patch.object(upgrade, "containers", return_value=inventory), \
                mock.patch.object(upgrade, "run", side_effect=fake_run):
            result = upgrade.compose_discover(self.request)
        self.assertEqual("compose-v1", result["layout"])
        self.assertEqual("api", result["roles"]["control"])
        self.assertEqual("telemetry", result["roles"]["logs"])
        self.assertEqual(model["volumes"], result["model"]["volumes"])
        self.assertEqual(model["networks"], result["model"]["networks"])
        self.assertEqual("retained-net", result["model"]["networks"]["default"]["name"])
        self.assertEqual(str(recovery), result["openbaoRecovery"]["recoveryFile"])
        for item in inventory:
            service = item["Config"]["Labels"]["com.docker.compose.service"]
            if service == "removed-component":
                continue
            self.assertEqual(item["Image"], result["model"]["services"][service]["image"])
        self.assertIn(orphan["Id"], result["excludedOrphans"])
        self.assertNotIn("removed-component", result["containers"])
        self.assertNotIn("removed-component", result["roles"])
        self.assertIn("--project-directory", commands[0])
        self.assertIn("--env-file", commands[0])

    def test_historical_orphans_refuse_active_restarting_unsafe_policy_and_writable_storage(self):
        original = self.historical_orphan()
        cases = []
        for key, value in (("Running", True), ("Restarting", True), ("Paused", True), ("Dead", True),
                           ("Pid", 7), ("Status", "restarting")):
            cases.append({**original, "State": {**original["State"], key: value}})
        for policy in ("always", "on-failure", ""):
            cases.append({**original, "HostConfig": {"RestartPolicy": {"Name": policy}}})
        for kind in ("bind", "volume"):
            cases.append({**original, "Mounts": [{"Type": kind, "RW": True, "Source": str(self.data)}]})
        cases.append({**original, "RestartCount": None})
        for index, orphan in enumerate(cases):
            with self.subTest(case=index), self.assertRaises(upgrade.Refused):
                upgrade.compose_participants([orphan], self.discovery["project"], self.discovery["model"]["services"])

    def test_restore_rechecks_exact_historical_orphan_identity_configuration_and_state(self):
        orphan = self.historical_orphan()
        _, excluded = upgrade.compose_participants([orphan], self.discovery["project"], self.discovery["model"]["services"])
        engine = self.engine()
        engine.record["discovery"]["excludedOrphans"] = excluded
        inventory = [{"Id": value["id"], "Image": value["image"],
                      "Config": {"Labels": {"com.docker.compose.project": self.discovery["project"],
                                             "com.docker.compose.service": name}},
                      "Mounts": [{"Type": "bind", "RW": True, "Source": str(self.data)}]}
                     for name, value in self.discovery["containers"].items()]
        with mock.patch.object(upgrade, "containers", return_value=[*inventory, orphan]):
            engine.verify_restore_scope()
        changed = [
            {**orphan, "Id": "replacement"},
            {**orphan, "Image": "sha256:" + "9" * 64},
            {**orphan, "Config": {**orphan["Config"], "Env": ["SYNTHETIC=changed"]}},
            {**orphan, "State": {**orphan["State"], "FinishedAt": "changed"}},
            {**orphan, "RestartCount": 1},
            {**orphan, "Mounts": [{**orphan["Mounts"][0], "Source": str(self.base / "changed-credential")}]},
            {**orphan, "HostConfig": {"RestartPolicy": {"Name": "no"}}},
        ]
        for index, value in enumerate([None, *changed]):
            with self.subTest(case=index), \
                    mock.patch.object(upgrade, "containers", return_value=[*inventory, *([value] if value else [])]), \
                    mock.patch.object(upgrade, "persistent_paths") as paths, \
                    mock.patch.object(upgrade, "run") as mutation:
                with self.assertRaises(upgrade.Refused):
                    engine.verify_restore_scope()
                paths.assert_not_called()
                mutation.assert_not_called()
        engine.record["phase"] = "restored_fenced"
        engine.verify_live = mock.Mock()
        engine.authority = mock.Mock()
        with mock.patch.object(upgrade, "containers", return_value=[*inventory, changed[0]]):
            with self.assertRaises(upgrade.Refused):
                engine.restore(confirm=True)
        engine.authority.assert_not_called()
        engine.verify_live.assert_not_called()

    def test_seeded_interrupted_migration_is_not_replayed(self):
        engine = self.engine("prepared")
        engine.record["discovery"]["layout"] = "seeded-v1"
        engine.recheck = mock.Mock()
        engine.seed_journal = mock.Mock(return_value={"pendingUpgrade": {"phase": "migrating"}})
        engine.seed_command = mock.Mock()
        with self.assertRaisesRegex(upgrade.Refused, "never blindly replayed"):
            engine.apply()
        engine.seed_command.assert_not_called()

    def test_seeded_backup_lookup_never_selects_an_unrelated_previous_backup(self):
        engine = self.engine()
        d = engine.record["discovery"]
        d["previousSourceSha256"] = "f" * 64
        d["installed"]["releaseTag"] = "server-v1.0.0-local.1"
        unrelated = {"lastSuccessfulBackup": {"backupId": "old-backup", "archive": "/retained/old"},
                     "pendingUpgrade": {"toTag": self.request["tag"], "backupId": None}}
        self.assertIsNone(engine.seed_backup(unrelated))
        pending = {"pendingUpgrade": {"toTag": self.request["tag"], "backupId": "current",
                                     "backupArchive": "/retained/current",
                                     "previousRelease": {"sourceArchiveSha256": "f" * 64}}}
        self.assertEqual({"backupId": "current", "archive": "/retained/current"}, engine.seed_backup(pending))

    def test_guided_recovery_bridge_qualifies_only_the_exact_reviewed_previous_revision(self):
        previous = self.base / "previous-local-source.py"
        revision = "d" * 40
        previous.write_text(
            "import json,re,sys\n"
            "LOCAL_VERSION=r'\\d+\\.\\d+\\.\\d+-local\\.\\d+'\n"
            "def module(name,path): raise AssertionError('not needed by this fixture')\n"
            "def main():\n"
            " assert re.fullmatch(LOCAL_VERSION,'1.0.0-local." + revision + "')\n"
            " assert not re.fullmatch(LOCAL_VERSION,'1.0.0-local.'+'e'*40)\n"
            " assert sys.argv[1:] == ['maintenance','status']\n"
            " print(json.dumps({'state':'maintenance_idle'}))\n"
            " return 0\n"
        )
        before = previous.read_bytes()
        command = [sys.executable, "-EsB", "-c", upgrade.GUIDED_RECOVERY, str(previous),
                   revision, "1.0.0-local." + revision, "maintenance", "status"]
        self.assertEqual("maintenance_idle", json.loads(subprocess.check_output(command))["state"])
        self.assertEqual(before, previous.read_bytes())
        wrong = command.copy()
        wrong[-3] = "1.0.0-local." + "e" * 40
        result = subprocess.run(wrong, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.assertNotEqual(0, result.returncode)

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_explicit_restore_replaces_exact_snapshot_but_requires_separate_confirmation(self):
        engine = self.engine()
        directory = Path(engine.capture())
        engine.save("upgraded", backup=str(directory))
        (self.data / "customer.txt").write_text("new post-upgrade write")
        (self.data / "new.txt").write_text("must not survive explicit snapshot restore")
        self.manifest.write_text(json.dumps({**self.installed, "sourceRevision": "c" * 40}))
        authority, events = self.restore_runtime(engine)
        with mock.patch.object(upgrade.os, "chown"):
            result = engine.restore()
        self.assertEqual("restored_fenced", result["state"])
        self.assertEqual("a" * 40, result["sourceRevision"])
        self.assertEqual("customer data before upgrade", (self.data / "customer.txt").read_text())
        self.assertFalse((self.data / "new.txt").exists())
        self.assertEqual("a" * 40, upgrade.read(self.manifest)["sourceRevision"])
        restore_operation = engine.record["restoreFenceOperationId"]
        self.assertNotEqual(self.request["operationId"], restore_operation)
        self.assertEqual(self.request, upgrade.read(engine.directory / "request.json"))
        self.assertEqual(self.request["operationId"], upgrade.read(directory / "complete.json")["operationId"])
        self.assertEqual("fenced", authority["state"])
        self.assertEqual(self.request["operationId"], authority["holderOperationId"])
        self.assertFalse(any("release" in args for _, args in events))
        self.assertEqual("restored", engine.restore(confirm=True)["state"])
        self.assertEqual("open", authority["state"])
        self.assertEqual(self.request["operationId"], authority["holderOperationId"])

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_restore_reuses_durable_fence_after_interrupted_acquisition(self):
        engine = self.engine()
        engine.save("upgraded", backup=engine.capture())
        authority, _ = self.restore_runtime(engine)
        compose = engine.compose.side_effect

        def disconnected(model, *args, **kwargs):
            result = compose(model, *args, **kwargs)
            if "fence" in args:
                self.assertEqual(authority["holderOperationId"],
                                 upgrade.read(engine.record_path)["restoreFenceOperationId"])
                raise upgrade.Refused("synthetic disconnect after fencing")
            return result

        engine.compose.side_effect = disconnected
        with self.assertRaisesRegex(upgrade.Refused, "synthetic disconnect"):
            engine.restore()
        restore_operation = authority["holderOperationId"]
        resumed = upgrade.Engine(self.request, self.source, self.metadata, self.contract, self.local)
        self.restore_runtime(resumed, authority)
        with mock.patch.object(upgrade.os, "chown"):
            self.assertEqual("restored_fenced", resumed.restore()["state"])
        self.assertEqual(restore_operation, resumed.record["restoreFenceOperationId"])

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_restore_retains_original_held_fence_after_failed_activation(self):
        engine = self.engine()
        engine.save("failed", backup=engine.capture(), recoveryRequired=True)
        authority, _ = self.restore_runtime(engine)
        authority["state"] = "fenced"
        with mock.patch.object(upgrade.os, "chown"):
            self.assertEqual("restored_fenced", engine.restore()["state"])
        self.assertEqual(self.request["operationId"], engine.record["restoreFenceOperationId"])
        self.assertEqual("restored", engine.restore(confirm=True)["state"])

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_restore_refuses_foreign_or_invalid_durable_authority_before_stopping(self):
        engine = self.engine()
        engine.save("upgraded", backup=engine.capture())
        authority, events = self.restore_runtime(engine)
        original = dict(authority)
        cases = [
            {"holderOperationId": str(uuid.uuid4()), "state": "fenced"},
            {"holderOperationId": str(uuid.uuid4()), "state": "open"},
            {"localHostAuthorized": False},
            {"installationId": str(uuid.uuid4())},
        ]
        for changes in cases:
            with self.subTest(changes=changes):
                authority.clear()
                authority.update(original, **changes)
                events.clear()
                with self.assertRaises(upgrade.Refused):
                    engine.restore()
                self.assertFalse(any("stop" in args or "fence" in args for _, args in events))
        authority.clear()
        authority.update(original)
        engine.save("failed", restoreFenceOperationId=str(uuid.uuid4()))
        with self.assertRaisesRegex(upgrade.Refused, "restore fence"):
            engine.restore()
        self.assertEqual("customer data before upgrade", (self.data / "customer.txt").read_text())

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_restore_and_confirmation_require_original_snapshot_fence(self):
        engine = self.engine()
        engine.save("upgraded", backup=engine.capture())
        authority, events = self.restore_runtime(engine)
        engine.restart_previous.side_effect = lambda *args: authority.update(state="open")
        with mock.patch.object(upgrade.os, "chown"), self.assertRaises(upgrade.Refused):
            engine.restore()
        self.assertEqual("failed", engine.record["phase"])
        engine.save("restored_fenced")
        authority.update(state="fenced", holderOperationId=engine.record["restoreFenceOperationId"])
        with self.assertRaises(upgrade.Refused):
            engine.restore(confirm=True)
        self.assertFalse(any("release" in args for _, args in events))

    def test_durable_restore_fence_rejects_released_changed_or_foreign_authority(self):
        engine = self.engine("failed")
        authority, events = self.restore_runtime(engine)
        engine.acquire_restore_fence()
        held = dict(authority)
        for changes in ({"state": "open"}, {"epoch": 2}, {"hostId": "foreign"},
                        {"holderOperationId": str(uuid.uuid4())},
                        {"holderOperationId": self.request["operationId"]}):
            with self.subTest(changes=changes):
                authority.clear()
                authority.update(held, **changes)
                events.clear()
                with self.assertRaises(upgrade.Refused):
                    engine.acquire_restore_fence()
                self.assertFalse(any("fence" in args for _, args in events))

    def test_restore_drain_rechecks_the_persisted_fence_before_downtime(self):
        engine = self.engine("failed")
        authority, events = self.restore_runtime(engine)
        compose = engine.compose.side_effect

        def changed_holder(model, *args, **kwargs):
            if "drain-status" in args:
                authority["holderOperationId"] = str(uuid.uuid4())
            return compose(model, *args, **kwargs)

        engine.compose.side_effect = changed_holder
        with self.assertRaisesRegex(upgrade.Refused, "restore fence"):
            engine.acquire_restore_fence()
        self.assertFalse(any("stop" in args for _, args in events))

    @unittest.skipUnless(shutil.which("age") and shutil.which("age-keygen"), "age tools unavailable")
    def test_cross_device_restore_preserves_numeric_owners_and_symbolic_and_hard_links(self):
        engine = self.engine()
        identity, recipients, _ = upgrade.crypto()
        content = io.BytesIO()
        with tarfile.open(fileobj=content, mode="w") as archive:
            for name, kind, uid, gid, mode, link in (
                ("0", tarfile.DIRTYPE, 999, 1000, 0o1777, ""),
                ("0/database", tarfile.DIRTYPE, 1234, 2345, 0o750, ""),
                ("0/database/payload", tarfile.REGTYPE, 1234, 2345, 0o640, ""),
                ("0/database/also-payload", tarfile.LNKTYPE, 1234, 2345, 0o640, "0/database/payload"),
                ("0/key-link", tarfile.SYMTYPE, 3456, 4567, 0o777, "database/payload"),
            ):
                member = tarfile.TarInfo(name)
                member.type, member.uid, member.gid, member.mode = kind, uid, gid, mode
                member.uname = member.gname = "root"
                member.linkname, member.mtime = link, 1234567890
                data = b"synthetic durable payload" if kind == tarfile.REGTYPE else None
                member.size = len(data) if data else 0
                archive.addfile(member, io.BytesIO(data) if data else None)
        encrypted = self.base / "owners.tar.age"
        encrypted.write_bytes(subprocess.check_output(["age", "-R", str(recipients)], input=content.getvalue()))
        staged = self.base / "ownership-stage"
        staged.mkdir()
        destination = self.base / "different-device"
        owners, chown_calls = {}, []
        original_lstat = Path.lstat

        def assigned_owner(path, uid, gid, *, follow_symlinks=True):
            owners[Path(path)] = (uid, gid)
            chown_calls.append((Path(path), uid, gid, follow_symlinks))

        def lstat(path, *args, **kwargs):
            info = original_lstat(path, *args, **kwargs)
            if path in owners:
                values = list(info)
                values[4:6] = owners[path]
                return os.stat_result(values)
            return info

        with mock.patch.object(upgrade.os, "geteuid", return_value=0), \
                mock.patch.object(upgrade.os, "chown", side_effect=assigned_owner), \
                mock.patch.object(upgrade.os, "lchown",
                                  side_effect=lambda path, uid, gid: assigned_owner(path, uid, gid, follow_symlinks=False)), \
                mock.patch.object(Path, "lstat", lstat), \
                mock.patch.object(upgrade.os, "rename", side_effect=OSError(errno.EXDEV, "synthetic cross-device move")), \
                mock.patch.object(upgrade.shutil, "move", side_effect=AssertionError("Restore must not use move fallback.")):
            engine.authenticated_snapshot(encrypted, [str(self.data)])
            engine.authenticated_snapshot(encrypted, [str(self.data)], staged)
            upgrade.restore_copy(staged / "0", destination)
        for relative, expected in (("", (999, 1000)), ("database", (1234, 2345)),
                                   ("database/payload", (1234, 2345)), ("database/also-payload", (1234, 2345)),
                                   ("key-link", (3456, 4567))):
            with self.subTest(relative=relative):
                self.assertEqual(expected, owners[destination / relative])
        self.assertIn((destination / "key-link", 3456, 4567, False), chown_calls)
        self.assertEqual("database/payload", os.readlink(destination / "key-link"))
        self.assertEqual(b"synthetic durable payload", (destination / "key-link").read_bytes())
        self.assertEqual((destination / "database/payload").stat().st_ino,
                         (destination / "database/also-payload").stat().st_ino)
        self.assertEqual(0o750, stat.S_IMODE((destination / "database").stat().st_mode))
        self.assertEqual(0o1777, stat.S_IMODE(destination.stat().st_mode))
        self.assertEqual(0o640, stat.S_IMODE((destination / "database/payload").stat().st_mode))
        self.assertEqual(1234567890, int((destination / "database").stat().st_mtime))

    def test_persistent_host_lock_is_nonblocking_and_never_deleted(self):
        path = self.root / "host.lock"
        metadata = types.SimpleNamespace(st_mode=stat.S_IFREG | 0o600, st_uid=0)
        with mock.patch.object(upgrade.os, "fstat", return_value=metadata):
            with upgrade.locked(path):
                inode = path.stat().st_ino
                with self.assertRaisesRegex(upgrade.Refused, "holds"):
                    with upgrade.locked(path):
                        self.fail("Lock must be nonblocking.")
            self.assertTrue(path.exists())
            with upgrade.locked(path):
                self.assertEqual(inode, path.stat().st_ino)

    def prepare_candidate(self):
        engine = self.engine("checked")
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(return_value={"authority": {"state": "open"}})
        engine.hold_images = mock.Mock()
        engine.choose_backup = mock.Mock(return_value=(str(self.root / "backups"), []))
        engine.local.build_images.return_value = {"api": "sha256:" + "6" * 64, "worker": "sha256:" + "7" * 64,
                                                 "dashboard": "sha256:" + "8" * 64}
        calls = []

        def fake_run(command, **kwargs):
            calls.append(command)
            if command[:2] == ["docker", "inspect"]:
                return json.dumps([{"Config": {"Env": ["ManagedDomains__Suffix=apps.example.test"]}}]).encode()
            if "--iidfile" in command:
                Path(command[command.index("--iidfile") + 1]).write_text("sha256:" + "9" * 64)
            return b""

        def inspect(reference):
            return "sha256:" + ("8" if reference.startswith("selfrun-upgrade-dashboard:") else "9") * 64

        with mock.patch.object(upgrade, "crypto"), mock.patch.object(upgrade, "load_module"), \
                mock.patch.object(upgrade, "run", side_effect=fake_run), \
                mock.patch.object(upgrade.platform, "machine", return_value="x86_64"), \
                mock.patch.object(upgrade, "inspect_image", side_effect=inspect):
            self.assertEqual("prepared", engine.prepare()["state"])
        return engine, calls

    def test_prepare_builds_same_source_and_preserves_nonproduct_model(self):
        engine, calls = self.prepare_candidate()
        self.assertEqual({"previous.json", "candidate.json"}, set(engine.record["planSha256"]))
        candidate = upgrade.read(engine.directory / "candidate.json")
        previous = upgrade.read(engine.directory / "previous.json")
        self.assertEqual(previous["services"]["storage"], candidate["services"]["storage"])
        self.assertEqual(previous["services"]["vault"], candidate["services"]["vault"])
        self.assertEqual(previous["volumes"], candidate["volumes"])
        self.assertEqual(previous["networks"], candidate["networks"])
        self.assertEqual("sha256:" + "6" * 64, candidate["services"]["control"]["image"])
        self.assertEqual("sha256:" + "9" * 64, candidate["services"]["web"]["image"])
        self.assertEqual("8080", candidate["services"]["web"]["environment"]["SELFRUN_DASHBOARD_PORT"])
        self.assertEqual(self.discovery["installationId"],
                         candidate["services"]["control"]["environment"]["Bootstrap__InstallationId"])
        self.assertFalse(any("stop" in command or "migrate" in command for command in calls))

    TOKEN = "synthetic-legacy-cloudflare-token_0123456789"
    ZONE = "0123456789abcdef0123456789ABCDEF"

    def legacy_dns(self):
        """Production-shaped legacy wiring: env plus a Compose file secret (API) and a bind (worker)."""
        token = self.base / "cloudflare-api-token"
        token.write_text(self.TOKEN + "\n")
        token.chmod(0o600)
        target = "/run/secrets/cloudflare-api-token"
        services = self.discovery["model"]["services"]
        for name in ("control", "jobs"):
            services[name]["environment"].update(Cloudflare__ZoneId=self.ZONE, Cloudflare__ApiTokenFile=target)
        services["control"]["secrets"] = [{"source": "cloudflare-api-token", "target": target}]
        services["jobs"]["volumes"].append({"type": "bind", "source": str(token), "target": target,
                                           "read_only": True, "bind": {}})
        self.discovery["model"]["secrets"] = {"cloudflare-api-token": {"name": "arbitrary_cloudflare-api-token",
                                                                       "file": str(token)}}
        return token

    def legacy_engine(self, phase="prepared"):
        engine = self.engine(phase)
        legacy, _ = upgrade.legacy_managed_dns(self.discovery)
        candidate = upgrade.read(engine.directory / "candidate.json")
        upgrade.atomic_compose(engine.directory / upgrade.MANAGED_DNS_MODEL,
                               upgrade.without_legacy_managed_dns(candidate, legacy))
        engine.record["managedDnsLegacy"] = legacy
        engine.record["planSha256"][upgrade.MANAGED_DNS_MODEL] = upgrade.sha(
            engine.directory / upgrade.MANAGED_DNS_MODEL)
        engine.save(phase)
        engine.recheck = mock.Mock()
        engine.authority = mock.Mock(return_value={"result": "drained"})
        engine.capture = mock.Mock(return_value=str(self.root / "backups/complete"))
        engine.verify_live = mock.Mock()
        self.events = []
        engine.compose = mock.Mock(side_effect=lambda *args, **kwargs: self.events.append(args) or b"")
        return engine

    def host_dns(self, status_source="legacy_configuration", import_result=None):
        """Fake `docker compose exec` of the host managed DNS command; records (argv, stdin)."""
        calls = []
        stored = {"configured": True, "provider": "cloudflare", "zoneId": self.ZONE.lower(), "source": "stored",
                  "validationStatus": "valid", "revision": 1}

        def fake(command, **kwargs):
            calls.append((command, kwargs.get("input")))
            self.events.append("managed-dns " + command[command.index("managed-dns") + 1])
            if command[-1] == "status":
                status = {**stored, "source": status_source}
                return subprocess.CompletedProcess(command, 0, json.dumps({"status": status}).encode(), b"")
            if import_result is not None:
                return import_result(command)
            return subprocess.CompletedProcess(command, 0, json.dumps(
                {"outcome": "configured", "status": stored}).encode(), b"")
        return calls, fake

    def assert_token_absent(self, engine, *values):
        for path in engine.directory.rglob("*"):
            if path.is_file() and path.name not in ("previous.json", "candidate.json"):
                self.assertNotIn(self.TOKEN, path.read_text(errors="replace"), path.name)
        for value in values:
            self.assertNotIn(self.TOKEN, json.dumps(value))

    def test_legacy_managed_dns_detection_strips_only_token_wiring(self):
        token = self.legacy_dns()
        legacy, value = upgrade.legacy_managed_dns(self.discovery)
        self.assertEqual(self.TOKEN.encode(), value)
        self.assertEqual({"services": ["control", "jobs"], "zoneId": self.ZONE.lower(), "sources": [
            {"service": "control", "kind": "file", "target": "/run/secrets/cloudflare-api-token",
             "hostPath": str(token), "mountRemoved": True},
            {"service": "jobs", "kind": "file", "target": "/run/secrets/cloudflare-api-token",
             "hostPath": str(token), "mountRemoved": True}]}, legacy)
        self.assertNotIn(self.TOKEN, json.dumps(legacy))
        original = copy.deepcopy(self.discovery["model"])
        stripped = upgrade.without_legacy_managed_dns(self.discovery["model"], legacy)
        self.assertEqual(original, self.discovery["model"])
        self.assertNotIn("secrets", stripped)
        for name in ("control", "jobs"):
            service = stripped["services"][name]
            self.assertEqual({"KEEP": "all$literal$bytes"}, service["environment"])
            self.assertEqual([{"type": "bind", "source": str(self.data), "target": "/data"}], service["volumes"])
            self.assertNotIn("secrets", service)
        self.assertEqual(original["services"]["web"], stripped["services"]["web"])
        self.assertEqual(original["volumes"], stripped["volumes"])

        services = self.discovery["model"]["services"]
        for name in ("control", "jobs"):
            services[name]["environment"] = {"KEEP": "x", "CLOUDFLARE_API_TOKEN": self.TOKEN,
                                             "CLOUDFLARE_ZONE_ID": self.ZONE}
            services[name].pop("secrets", None)
        legacy, value = upgrade.legacy_managed_dns(self.discovery)
        self.assertEqual(self.TOKEN.encode(), value)
        self.assertEqual("environment", legacy["sources"][0]["kind"])
        self.assertNotIn(self.TOKEN, json.dumps(legacy))
        stripped = upgrade.without_legacy_managed_dns(self.discovery["model"], legacy)
        self.assertEqual({"KEEP": "x"}, stripped["services"]["jobs"]["environment"])
        services["jobs"]["environment"]["CLOUDFLARE_API_TOKEN"] = "different-token"
        with self.assertRaisesRegex(upgrade.Refused, "disagree"):
            upgrade.legacy_managed_dns(self.discovery)
        services["jobs"]["environment"] = {"KEEP": "x"}
        del services["control"]["environment"]["CLOUDFLARE_ZONE_ID"]
        with self.assertRaisesRegex(upgrade.Refused, "zone ID"):
            upgrade.legacy_managed_dns(self.discovery)
        services["control"]["environment"] = {"KEEP": "x"}
        self.assertEqual((None, None), upgrade.legacy_managed_dns(self.discovery))

    def test_legacy_token_file_must_be_mapped_and_valid(self):
        token = self.legacy_dns()
        token.write_text("two\nlines\n")
        with self.assertRaisesRegex(upgrade.Refused, "Values are not logged"):
            upgrade.legacy_managed_dns(self.discovery)
        token.write_text(self.TOKEN)
        services = self.discovery["model"]["services"]
        services["control"]["secrets"] = []
        services["jobs"]["volumes"] = services["jobs"]["volumes"][:1]
        with self.assertRaisesRegex(upgrade.Refused, "Cannot map"):
            upgrade.legacy_managed_dns(self.discovery)

    def test_prepare_pins_a_wiring_free_model_but_keeps_legacy_candidate(self):
        self.legacy_dns()
        engine, _ = self.prepare_candidate()
        self.assertEqual({"previous.json", "candidate.json", upgrade.MANAGED_DNS_MODEL},
                         set(engine.record["planSha256"]))
        previous = upgrade.read(engine.directory / "previous.json")
        candidate = upgrade.read(engine.directory / "candidate.json")
        final = upgrade.read(engine.directory / upgrade.MANAGED_DNS_MODEL)
        for model in (previous, candidate):
            self.assertIn("Cloudflare__ApiTokenFile", model["services"]["control"]["environment"])
            self.assertIn("cloudflare-api-token", model["secrets"])
        self.assertNotIn("Cloudflare__ZoneId", final["services"]["jobs"]["environment"])
        self.assertNotIn("secrets", final)
        self.assertEqual(candidate["services"]["control"]["image"], final["services"]["control"]["image"])
        self.assertEqual("false", final["services"]["control"]["environment"]["Database__RunMigrationsOnStartup"])
        self.assert_token_absent(engine, engine.record)

    def test_apply_imports_legacy_token_on_stdin_then_drops_wiring(self):
        self.legacy_dns()
        engine = self.legacy_engine()
        calls, fake = self.host_dns()
        with mock.patch.object(upgrade, "run", return_value=b""), \
                mock.patch.object(upgrade.subprocess, "run", side_effect=fake):
            result = engine.apply()
        self.assertEqual("upgraded", result["state"])
        self.assertEqual({"result": "imported", "legacyWiring": "removed"}, result["managedDns"])
        (status, status_input), (imported, token_input) = calls
        self.assertEqual(["dotnet", "Selfrun.Api.dll", "managed-dns", "status"], status[-4:])
        self.assertEqual(b"", status_input)
        self.assertEqual(["exec", "-T", "control", "dotnet", "Selfrun.Api.dll", "managed-dns", "import",
                          "--zone-id", self.ZONE.lower(), "--stdin"], imported[-10:])
        self.assertIn(str(engine.directory / "candidate.json"), imported)
        self.assertEqual(self.TOKEN.encode() + b"\n", token_input)
        self.assertFalse(any(self.TOKEN in str(argument) for command, _ in calls for argument in command))
        start = ("candidate.json", "up", "-d", "--no-deps", "control", "jobs", "web")
        drop = (upgrade.MANAGED_DNS_MODEL, "up", "-d", "--no-deps", "control", "jobs")
        self.assertLess(self.events.index(start), self.events.index("managed-dns import"))
        self.assertLess(self.events.index("managed-dns import"), self.events.index(drop))
        engine.verify_live.assert_called_with(self.metadata["sourceRevision"], upgrade.MANAGED_DNS_MODEL)
        engine.authority.assert_called_with("release", upgrade.MANAGED_DNS_MODEL)
        self.assertEqual({"result": "imported", "legacyWiring": "removed",
                          "hostTokenFiles": [str(self.base / "cloudflare-api-token")]}, engine.record["managedDns"])
        self.assertTrue((self.base / "cloudflare-api-token").exists())
        self.assertEqual(upgrade.MANAGED_DNS_MODEL, engine.runtime_model())
        self.assert_token_absent(engine, result, engine.record)

    def test_apply_keeps_an_already_stored_credential_and_drops_wiring(self):
        self.legacy_dns()
        engine = self.legacy_engine()
        calls, fake = self.host_dns(status_source="stored")
        with mock.patch.object(upgrade, "run", return_value=b""), \
                mock.patch.object(upgrade.subprocess, "run", side_effect=fake):
            result = engine.apply()
        self.assertEqual("upgraded", result["state"])
        self.assertEqual(["status"], [command[-1] for command, _ in calls])
        self.assertIn((upgrade.MANAGED_DNS_MODEL, "up", "-d", "--no-deps", "control", "jobs"), self.events)
        self.assertEqual("already_stored", engine.record["managedDns"]["result"])
        engine.authority.assert_called_with("release", upgrade.MANAGED_DNS_MODEL)
        self.assert_token_absent(engine, result, engine.record)

    def test_failed_import_keeps_legacy_wiring_and_redacts_the_token(self):
        self.legacy_dns()
        engine = self.legacy_engine()
        failure = json.dumps({"code": "managed_dns_invalid", "message": "rejected " + self.TOKEN}).encode()
        calls, fake = self.host_dns(import_result=lambda command: subprocess.CompletedProcess(
            command, 1, b"", b"noise " + self.TOKEN.encode() + b"\n" + failure + b"\n"))
        with mock.patch.object(upgrade, "run", return_value=b""), \
                mock.patch.object(upgrade.subprocess, "run", side_effect=fake):
            result = engine.apply()
        self.assertEqual("upgraded", result["state"])
        self.assertEqual({"result": "import_failed", "code": "managed_dns_invalid", "legacyWiring": "retained"},
                         result["managedDns"])
        self.assertFalse(any(event[0] == upgrade.MANAGED_DNS_MODEL for event in self.events if isinstance(event, tuple)))
        engine.authority.assert_called_with("release", "candidate.json")
        self.assertEqual("candidate.json", engine.runtime_model())
        self.assertIn(b"[redacted]", (engine.directory / "commands.log").read_bytes())
        self.assert_token_absent(engine, result, engine.record)

    def test_unverified_import_or_changed_token_source_keeps_legacy_wiring(self):
        token = self.legacy_dns()
        engine = self.legacy_engine()
        calls, fake = self.host_dns(import_result=lambda command: subprocess.CompletedProcess(
            command, 0, json.dumps({"outcome": "configured", "status": {
                "configured": True, "source": "stored", "zoneId": "f" * 32}}).encode(), b""))
        with mock.patch.object(upgrade, "run", return_value=b""), \
                mock.patch.object(upgrade.subprocess, "run", side_effect=fake):
            self.assertEqual("upgraded", engine.apply()["state"])
        self.assertEqual("managed_dns_unverified", engine.record["managedDns"]["code"])

        engine = self.legacy_engine()
        token.write_text("")
        calls, fake = self.host_dns()
        with mock.patch.object(upgrade, "run", return_value=b""), \
                mock.patch.object(upgrade.subprocess, "run", side_effect=fake):
            self.assertEqual("upgraded", engine.apply()["state"])
        self.assertEqual(["status"], [command[-1] for command, _ in calls])
        self.assertEqual("managed_dns_legacy_token_unreadable", engine.record["managedDns"]["code"])
        engine.authority.assert_called_with("release", "candidate.json")

    def test_operator_compose_policy_accepts_pinned_owner_without_relaxing_root_guard(self):
        cwd = Path("/opt/deployment/apps/product")
        config, env = cwd / "compose.yml", cwd / ".env"
        metadata = {
            cwd.parent: (1000, 1000, stat.S_IFDIR | 0o755),
            cwd: (1000, 1000, stat.S_IFDIR | 0o755),
            config: (0, 0, stat.S_IFREG | 0o644),
            env: (1000, 1000, stat.S_IFREG | 0o600),
        }

        def info(path):
            uid, gid, mode = metadata.get(path, (0, 0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=gid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info):
            policy = upgrade.deployment_ownership(cwd)
            upgrade.compose_input(config, policy, False)
            upgrade.compose_input(env, policy, False)
            self.assertEqual(1000, policy["operatorUid"])
            self.assertEqual(0o600, policy["paths"][str(env)]["mode"])
            with self.assertRaisesRegex(upgrade.Refused, "root-owned"):
                STRICT_PROTECTED(env, False)
            for value in ((2000, 2000, stat.S_IFREG | 0o600), (1000, 1000, stat.S_IFREG | 0o620),
                          (1000, 1000, stat.S_IFLNK | 0o777)):
                metadata[env] = value
                with self.subTest(value=value), self.assertRaises(upgrade.Refused):
                    upgrade.compose_input(env, policy, False)
            metadata[env] = (1000, 1000, stat.S_IFREG | 0o640)
            with self.assertRaisesRegex(upgrade.Refused, "changed"):
                upgrade.recheck_ownership({"cwd": str(cwd), "externalOwnership": policy})
            metadata[env] = (1000, 1000, stat.S_IFREG | 0o600)
            metadata[cwd.parent] = (2000, 2000, stat.S_IFDIR | 0o755)
            with self.assertRaises(upgrade.Refused):
                upgrade.compose_input(env, policy, False)

    def test_root_private_archive_owners_are_qualified_and_ancestry_is_rechecked(self):
        cwd = Path("/opt/deployment/apps/product")
        barrier = Path("/opt/deployment/private-instance/revision/project")
        hosting, config = barrier / "hosting", barrier / "hosting/candidate.compose.yml"
        metadata = {
            cwd: (1000, stat.S_IFDIR | 0o755),
            barrier: (0, stat.S_IFDIR | 0o700),
            hosting: (501, stat.S_IFDIR | 0o700),
            config: (501, stat.S_IFREG | 0o600),
        }

        def info(path):
            uid, mode = metadata.get(path, (0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=uid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info):
            policy = upgrade.deployment_ownership(cwd)
            upgrade.compose_input(config, policy, False)
            self.assertEqual(1000, policy["operatorUid"])
            for path in (config, *config.parents):
                self.assertIn(str(path), policy["paths"])
            discovery = {"cwd": str(cwd), "externalOwnership": policy}
            upgrade.recheck_ownership(discovery)
            for path, replacement in (
                    (barrier, (0, stat.S_IFDIR | 0o755)),
                    (barrier, (1000, stat.S_IFDIR | 0o700)),
                    (barrier, (0, stat.S_IFREG | 0o600)),
                    (barrier.parent, (0, stat.S_IFDIR | 0o750)),
                    (hosting, (501, stat.S_IFDIR | 0o720)),
                    (config, (501, stat.S_IFLNK | 0o777))):
                original = metadata.get(path)
                metadata[path] = replacement
                with self.subTest(path=path, replacement=replacement), self.assertRaises(upgrade.Refused):
                    upgrade.recheck_ownership(discovery)
                if original is None:
                    del metadata[path]
                else:
                    metadata[path] = original

    def test_foreign_archive_owners_require_a_preceding_root_private_barrier(self):
        cwd = Path("/opt/deployment/apps/product")
        barrier = Path("/opt/deployment/archive/project")
        config = barrier / "hosting/candidate.compose.yml"
        metadata = {cwd: (1000, stat.S_IFDIR | 0o755),
                    config.parent: (501, stat.S_IFDIR | 0o700),
                    config: (501, stat.S_IFREG | 0o600)}

        def info(path):
            uid, mode = metadata.get(path, (0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=uid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info):
            for barrier_owner, barrier_mode in ((0, 0o755), (0, 0o750), (1000, 0o700), (501, 0o700)):
                metadata[barrier] = (barrier_owner, stat.S_IFDIR | barrier_mode)
                policy = upgrade.deployment_ownership(cwd)
                with self.subTest(owner=barrier_owner, mode=barrier_mode), self.assertRaises(upgrade.Refused):
                    upgrade.compose_input(config, policy, False)
            metadata[barrier] = (0, stat.S_IFDIR | 0o700)
            metadata[barrier.parent] = (501, stat.S_IFDIR | 0o755)
            with self.assertRaises(upgrade.Refused):
                upgrade.compose_input(config, upgrade.deployment_ownership(cwd), False)

    def test_opaque_runtime_leaf_preserves_sticky_mode_but_not_unsafe_parents_or_foreign_writers(self):
        self.data.chmod(0o1777)
        policy = upgrade.deployment_ownership(self.base)
        selected = [{"Id": "writer", "Mounts": [{"Type": "bind", "RW": True, "Source": str(self.data)}]}]
        self.assertEqual([str(self.data)], upgrade.persistent_paths(selected, selected, policy))
        self.assertEqual(0o1777, policy["storage"][str(self.data)]["mode"])
        with self.assertRaises(upgrade.Refused):
            upgrade.mount_path(self.data)
        foreign = {"Id": "foreign", "Mounts": [{"RW": True, "Source": str(self.data / "shared")}]}
        with self.assertRaisesRegex(upgrade.Refused, "shared"):
            upgrade.persistent_paths(selected, [*selected, foreign], policy)
        self.data.chmod(0o777)
        with self.assertRaisesRegex(upgrade.Refused, "changed"):
            upgrade.mount_path(self.data, policy, pin=False)
        self.data.chmod(0o1777)
        self.base.chmod(0o777)
        with self.assertRaises(upgrade.Refused):
            upgrade.mount_path(self.data, policy)
        self.base.chmod(0o700)

    def test_group_writable_configs_pin_exclusive_supplementary_and_primary_principals(self):
        cwd = Path("/opt/deployment/product")
        config = cwd / "settings.yml"
        metadata = {cwd: (1000, stat.S_IFDIR | 0o775), config: (1000, stat.S_IFREG | 0o664)}
        root = types.SimpleNamespace(pw_name="root", pw_uid=0, pw_gid=0)
        operator = types.SimpleNamespace(pw_name="operator", pw_uid=1000, pw_gid=1000)
        foreign = types.SimpleNamespace(pw_name="foreign", pw_uid=2000, pw_gid=2000)
        users = [root, operator, foreign]
        group = types.SimpleNamespace(gr_gid=1000, gr_name="deployment", gr_mem=["root"])

        def info(path):
            uid, mode = metadata.get(path, (0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=uid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info), mock.patch.object(upgrade.grp, "getgrgid", return_value=group), \
                mock.patch.object(upgrade.pwd, "getpwall", return_value=users), \
                mock.patch.object(upgrade.pwd, "getpwnam", side_effect=lambda name: next(user for user in users if user.pw_name == name)):
            policy = upgrade.deployment_ownership(cwd)
            upgrade.compose_input(config, policy, False)
            self.assertIn(["operator", 1000, 1000], policy["groups"]["1000"]["principals"])
            discovery = {"cwd": str(cwd), "externalOwnership": policy}
            upgrade.recheck_ownership(discovery)
            group.gr_mem.append("foreign")
            with self.assertRaisesRegex(upgrade.Refused, "principals"):
                upgrade.recheck_ownership(discovery)
            group.gr_mem.remove("foreign")
            foreign.pw_gid = 1000
            with self.assertRaisesRegex(upgrade.Refused, "principals"):
                upgrade.recheck_ownership(discovery)
            foreign.pw_gid = 2000
            group.gr_name = "changed"
            with self.assertRaisesRegex(upgrade.Refused, "membership changed"):
                upgrade.recheck_ownership(discovery)
            group.gr_name = "deployment"
            metadata[config] = (1000, stat.S_IFREG | 0o666)
            with self.assertRaises(upgrade.Refused):
                upgrade.compose_input(config, policy, False)

    def test_openbao_recovery_discovers_verified_server_independent_of_image_reference_and_agent(self):
        image = "sha256:" + "6" * 64
        references = (image, "openbao/openbao:2.5.0", "registry.example.test/openbao@sha256:" + "6" * 64)
        api = {"Config": {"Env": ["OpenBao__Address=http://secret-store:8200"]}}
        policy = upgrade.deployment_ownership(self.base)
        for reference in references:
            for agent in (False, True):
                with self.subTest(reference=reference, agent=agent):
                    server = self.bao_container(reference=reference, image=image, service="secret-store")
                    selected = [server]
                    self.bao_processes["bao"] = b"/usr/bin/dumb-init\0--\0/bin/bao\0server\0-config=/etc/bao/config.hcl\0"
                    if agent:
                        selected.append(self.bao_container("agent", reference, image, "secret-agent"))
                        self.bao_processes["agent"] = b"/usr/bin/tini\0-g\0--\0/bin/bao\0agent\0-config=/etc/bao/agent.hcl\0"
                    with mock.patch.object(upgrade, "run", side_effect=self.bao_probe) as probe, \
                            mock.patch.object(upgrade, "json_run", return_value={
                                "initialized": True, "sealed": False, "type": "transit"}) as status:
                        result = upgrade.recovery_inventory(selected, api, self.base, [], policy)
                    self.assertEqual("secret-store", result["service"])
                    self.assertTrue(result["autoUnseal"])
                    self.assertEqual(["docker", "exec", "bao", "bao", "status",
                                      "-address=http://secret-store:8200", "-format=json"],
                                     status.call_args.args[0])
                    self.assertTrue(all(call.args[0][:2] == ["docker", "exec"] for call in probe.call_args_list))

    def test_official_openbao_shell_wrappers_use_verified_running_server_and_agent_children(self):
        image = "sha256:" + "6" * 64
        server = self.bao_container(reference=image, image=image, service="secret-store")
        agent = self.bao_container("agent", image, image, "secret-agent")
        self.bao_processes["bao"] = b"dumb-init\0sh\0docker-entrypoint.sh\0server\0"
        self.bao_processes["agent"] = b"dumb-init\0sh\0docker-entrypoint.sh\0agent\0"
        self.bao_children["bao"] = (b"PID COMMAND COMMAND\n120 dumb-init dumb-init sh docker-entrypoint.sh server\n"
                                    b"121 sh sh docker-entrypoint.sh server\n122 bao bao server -config=/etc/bao\n")
        self.bao_children["agent"] = b"PID COMMAND COMMAND\n130 bao bao agent -config=/etc/agent\n"
        api = {"Config": {"Env": ["OpenBao__Address=http://secret-store:8200"]}}
        policy = upgrade.deployment_ownership(self.base)
        recovery = self.base / "bootstrap.json"
        recovery.write_text(json.dumps({"unseal_keys_b64": ["synthetic-share-1", "synthetic-share-2"]}))
        with mock.patch.object(upgrade, "run", side_effect=self.bao_probe) as probe, \
                mock.patch.object(upgrade, "json_run", return_value={
                    "initialized": True, "sealed": False, "type": "shamir", "t": 2}):
            result = upgrade.recovery_inventory([agent, server], api, self.base, [], policy)
            self.assertEqual("secret-store", result["service"])
            self.assertEqual(upgrade.sha(recovery), result["recoverySha256"])
            self.assertFalse(result["autoUnseal"])
            for identity in ("bao", "agent"):
                self.assertIn(mock.call(["docker", "exec", identity, "bao", "version"], timeout=20),
                              probe.call_args_list)
            recovery.unlink()
            with self.assertRaisesRegex(upgrade.Refused, "retained OpenBao unseal recovery"):
                upgrade.recovery_inventory([agent, server], api, self.base, [], policy)

    def test_openbao_child_fallback_rejects_shell_claims_and_ambiguous_or_unverified_roles(self):
        self.bao_processes["bao"] = b"dumb-init\0sh\0docker-entrypoint.sh\0server\0"
        server = self.bao_container(reference="sha256:" + "5" * 64)
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        cases = {
            "shell-command": b"PID COMMAND COMMAND\n120 sh sh -c bao server\n",
            "spoofed-command": b"PID COMMAND COMMAND\n120 bao sh -c bao server\n",
            "two-servers": b"PID COMMAND COMMAND\n120 bao bao server\n121 bao /bin/bao server\n",
            "server-and-agent": b"PID COMMAND COMMAND\n120 bao bao server\n121 bao bao agent\n",
            "wrong-product": b"PID COMMAND COMMAND\n120 bao bao server\n",
        }
        for failure, table in cases.items():
            self.bao_children["bao"] = table

            def probe(command, **kwargs):
                if failure == "wrong-product" and command[-1] == "version":
                    return b"Vault v1.2.3\n"
                return self.bao_probe(command, **kwargs)

            with self.subTest(failure=failure), mock.patch.object(upgrade, "run", side_effect=probe), \
                    mock.patch.object(upgrade, "json_run") as status, \
                    mock.patch.object(upgrade, "compose_input") as files:
                with self.assertRaises(upgrade.Refused):
                    upgrade.recovery_inventory([server], api, self.base, [], {})
                status.assert_not_called()
                files.assert_not_called()

    def test_openbao_recovery_refuses_ambiguous_servers_before_status_or_recovery_files(self):
        server = self.bao_container()
        second = self.bao_container("second", "sha256:" + "7" * 64, "sha256:" + "7" * 64, "other")
        self.bao_processes["second"] = b"/bin/bao\0server\0"
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        for image in (server["Image"], second["Image"]):
            with self.subTest(image=image):
                second["Image"] = image
                with mock.patch.object(upgrade, "run", side_effect=self.bao_probe), \
                        mock.patch.object(upgrade, "json_run") as status, \
                        mock.patch.object(upgrade, "compose_input") as files:
                    with self.assertRaisesRegex(upgrade.Refused, "uniquely"):
                        upgrade.recovery_inventory([server, second], api, self.base, [], {})
                status.assert_not_called()
                files.assert_not_called()

    def test_openbao_recovery_refuses_unknown_roles_untrusted_product_or_endpoint_before_downtime(self):
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        for failure in ("unknown-server", "unknown-same-image-agent", "wrong-product", "mutable-identity", "wrong-endpoint"):
            with self.subTest(failure=failure):
                selected = [self.bao_container()]
                self.bao_processes["bao"] = b"/bin/bao\0server\0"
                if failure == "unknown-server":
                    self.bao_processes["bao"] = b"/bin/sh\0-c\0bao server -config=/config\0"
                if failure == "unknown-same-image-agent":
                    selected.append(self.bao_container("agent", "sha256:" + "5" * 64, service="sidecar"))
                    self.bao_processes["agent"] = b"/bin/sh\0-c\0bao agent -config=/config\0"
                if failure == "mutable-identity":
                    selected[0]["Image"] = "openbao/openbao:latest"
                if failure == "wrong-endpoint":
                    selected[0]["Config"]["Labels"]["com.docker.compose.service"] = "another-store"

                def probe(command, **kwargs):
                    if failure == "wrong-product" and command[-1] == "version":
                        return b"Vault v1.2.3\n"
                    return self.bao_probe(command, **kwargs)

                with mock.patch.object(upgrade, "run", side_effect=probe), \
                        mock.patch.object(upgrade, "json_run") as status, \
                        mock.patch.object(upgrade, "compose_input") as files:
                    with self.assertRaises(upgrade.Refused):
                        upgrade.recovery_inventory(selected, api, self.base, [], {})
                status.assert_not_called()
                files.assert_not_called()

    def test_openbao_recovery_maps_custom_alias_only_on_shared_api_network(self):
        server = self.bao_container(service="different-service")
        server["NetworkSettings"] = {"Networks": {"shared": {"Aliases": ["selected-vault"], "IPAddress": "192.0.2.4"}}}
        api = {"Config": {"Env": ["OpenBao__Address=http://selected-vault:8200"]},
               "NetworkSettings": {"Networks": {"shared": {}}}}
        with mock.patch.object(upgrade, "run", side_effect=self.bao_probe):
            self.assertEqual(server, upgrade.bao_server([server], api))
            api["NetworkSettings"]["Networks"] = {"foreign": {}}
            with self.assertRaisesRegex(upgrade.Refused, "topology"):
                upgrade.bao_server([server], api)

    def test_immutable_openbao_server_still_requires_unseal_recovery_before_downtime(self):
        server = self.bao_container(reference="sha256:" + "5" * 64)
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        policy = upgrade.deployment_ownership(self.base)
        with mock.patch.object(upgrade, "run", side_effect=self.bao_probe) as probe, \
                mock.patch.object(upgrade, "json_run", return_value={
                    "initialized": True, "sealed": False, "type": "shamir", "t": 2}):
            with self.assertRaisesRegex(upgrade.Refused, "retained OpenBao unseal recovery"):
                upgrade.recovery_inventory([server], api, self.base, [], policy)
        self.assertTrue(all(call.args[0][:2] == ["docker", "exec"] for call in probe.call_args_list))

    def test_recovery_discovery_uses_referenced_config_and_dependency_bind_parents(self):
        cwd, config_parent, dependency = self.base / "cwd", self.base / "referenced-state", self.base / "dependency"
        for path in (cwd, config_parent, dependency / "config"):
            path.mkdir(parents=True)
        configuration = config_parent / "effective.compose.json"
        configuration.write_text("{}")
        selected = [{**self.bao_container(),
                     "Mounts": [{"Type": "bind", "Source": str(dependency / "config"), "RW": True}]}]
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        policy = upgrade.deployment_ownership(cwd)
        for parent in (config_parent, dependency):
            recovery = parent / "bootstrap.json"
            recovery.write_text(json.dumps({"unseal_keys_b64": ["synthetic-share"]}))
            paths = [configuration]
            with mock.patch.object(upgrade, "run", side_effect=self.bao_probe), \
                    mock.patch.object(upgrade, "json_run", return_value={
                    "initialized": True, "sealed": False, "type": "shamir", "t": 1}):
                result = upgrade.recovery_inventory(selected, api, cwd, paths, policy)
            self.assertEqual(str(recovery), result["recoveryFile"])
            self.assertEqual(upgrade.sha(recovery), result["recoverySha256"])
            self.assertIn(recovery, paths)
            duplicate = parent / "duplicate.json"
            duplicate.write_bytes(recovery.read_bytes())
            with mock.patch.object(upgrade, "run", side_effect=self.bao_probe), \
                    mock.patch.object(upgrade, "json_run", return_value={
                    "initialized": True, "sealed": False, "type": "shamir", "t": 1}):
                with self.assertRaisesRegex(upgrade.Refused, "uniquely"):
                    upgrade.recovery_inventory(selected, api, cwd, [configuration], policy)
            duplicate.unlink()
            with mock.patch.object(upgrade, "run", side_effect=self.bao_probe), \
                    mock.patch.object(upgrade, "json_run", return_value={
                    "initialized": True, "sealed": False, "type": "shamir", "t": 2}):
                with self.assertRaisesRegex(upgrade.Refused, "incomplete"):
                    upgrade.recovery_inventory(selected, api, cwd, [configuration], policy)
            recovery.unlink()

    def test_persistent_parent_policy_does_not_adopt_foreign_configuration_owners(self):
        cwd = Path("/opt/deployment/apps/product")
        data, config = cwd / "database", cwd / "foreign.json"
        metadata = {
            cwd: (1000, stat.S_IFDIR | 0o755),
            data: (999, stat.S_IFDIR | 0o700),
            config: (999, stat.S_IFREG | 0o600),
        }

        def info(path, **kwargs):
            uid, mode = metadata.get(path, (0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=uid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info), mock.patch.object(Path, "stat", info):
            policy = upgrade.deployment_ownership(cwd)
            upgrade.mount_path(data, policy)
            self.assertEqual(999, policy["storage"][str(data)]["uid"])
            with self.assertRaises(upgrade.Refused):
                upgrade.compose_input(config, policy, False)
            metadata[data] = (1001, stat.S_IFDIR | 0o700)
            with self.assertRaisesRegex(upgrade.Refused, "changed"):
                upgrade.mount_path(data, policy, pin=False)

    def test_external_backup_boundary_stays_root_private_under_operator_storage(self):
        cwd = Path("/opt/deployment/apps/product")
        directory, archive = cwd / ".selfrun-upgrade-backups", cwd / ".selfrun-upgrade-backups/snapshot.age"
        metadata = {cwd: (1000, stat.S_IFDIR | 0o755), directory: (0, stat.S_IFDIR | 0o700),
                    archive: (0, stat.S_IFREG | 0o600)}

        def info(path, **kwargs):
            uid, mode = metadata.get(path, (0, stat.S_IFDIR | 0o755))
            return types.SimpleNamespace(st_uid=uid, st_gid=uid, st_mode=mode)

        with mock.patch.object(Path, "lstat", info), mock.patch.object(Path, "stat", info):
            policy = upgrade.deployment_ownership(cwd)
            self.assertEqual(directory, upgrade.backup_directory(directory, policy))
            self.assertEqual(archive, upgrade.backup_file(archive, policy))
            metadata[archive] = (1000, stat.S_IFREG | 0o600)
            with self.assertRaisesRegex(upgrade.Refused, "root-owned"):
                upgrade.backup_file(archive, policy)
            metadata[directory] = (0, stat.S_IFDIR | 0o750)
            with self.assertRaisesRegex(upgrade.Refused, "owner-only"):
                upgrade.backup_directory(directory, policy)

    def test_recovery_glob_never_reads_or_adopts_a_foreign_owner(self):
        recovery, foreign = self.base / "openbao-recovery.json", self.base / "foreign-recovery.json"
        for path in (recovery, foreign):
            path.write_text(json.dumps({"unseal_keys_b64": ["synthetic-share-1", "synthetic-share-2"]}))
        policy = upgrade.deployment_ownership(self.base)
        original_lstat = Path.lstat

        def lstat(path, *args, **kwargs):
            info = original_lstat(path, *args, **kwargs)
            if path == foreign:
                values = list(info)
                values[4] = policy["operatorUid"] + 1
                return os.stat_result(values)
            return info

        selected = [self.bao_container()]
        api = {"Config": {"Env": ["OpenBao__Address=http://vault:8200"]}}
        with mock.patch.object(Path, "lstat", lstat), \
                mock.patch.object(upgrade, "run", side_effect=self.bao_probe), \
                mock.patch.object(upgrade, "json_run", return_value={"initialized": True, "sealed": False, "type": "shamir", "t": 2}), \
                mock.patch.object(upgrade, "read", wraps=upgrade.read) as reads:
            result = upgrade.recovery_inventory(selected, api, self.base, [], policy)
        self.assertEqual(str(recovery), result["recoveryFile"])
        self.assertNotIn(mock.call(foreign), reads.call_args_list)
        self.assertNotIn(str(foreign), policy["paths"])

    def test_manifest_publication_preserves_external_owner_group_and_mode(self):
        self.manifest.chmod(0o600)
        policy = upgrade.deployment_ownership(self.base)
        upgrade.compose_input(self.manifest, policy, False)
        previous = upgrade.ownership_entry(self.manifest.stat())
        with mock.patch.object(upgrade.os, "fchown", wraps=os.fchown) as owner:
            upgrade.publish_compose_manifest(self.manifest, {"sourceRevision": "e" * 40}, policy)
        self.assertEqual(previous, upgrade.ownership_entry(self.manifest.stat()))
        self.assertEqual("e" * 40, upgrade.read(self.manifest)["sourceRevision"])
        self.assertEqual((previous["uid"], previous["gid"]), owner.call_args.args[1:])
        self.assertFalse(list(self.base.glob("*.selfrun-upgrade-*")))

    def test_ownership_change_is_rejected_before_prepared_stack_commands(self):
        engine = self.engine()
        self.configuration.chmod(0o640)
        with mock.patch.object(upgrade, "containers") as inventory:
            with self.assertRaisesRegex(upgrade.Refused, "changed"):
                engine.recheck()
        inventory.assert_not_called()

    def seed_runtime_fixture(self):
        engine = self.engine("upgraded")
        bundle = upgrade.INSTALLATION.parent / "bundle"
        bundle.mkdir(parents=True)
        config, env = bundle / "compose.yml", bundle / "images.env"
        config.write_text("synthetic: fixture")
        env.write_text("SYNTHETIC=true")
        current = {"bundlePath": str(bundle), "installationId": str(uuid.uuid4()),
                   "sourceRevision": self.metadata["sourceRevision"], "dependencies": {}}
        model = {"services": {}}
        hashes, inventory = {}, []
        for index, name in enumerate(("postgres", "openbao", "api", "worker")):
            image = "sha256:" + str(index + 1) * 64
            hashes[name] = hashlib.sha256(name.encode()).hexdigest()
            model["services"][name] = {"image": image}
            labels = {"com.docker.compose.project": "selfrun", "com.docker.compose.service": name,
                      "com.docker.compose.project.working_dir": str(bundle),
                      "com.docker.compose.project.config_files": str(config),
                      "com.docker.compose.project.environment_file": str(env),
                      "com.docker.compose.config-hash": hashes[name]}
            inventory.append({"Id": name, "Config": {"Labels": labels, "Image": image},
                              "Image": image, "State": {"Running": True}})
        result = {"state": "maintenance_idle", "model": model, "hashes": hashes,
                  "configFiles": [str(config)], "envFiles": [str(env)]}
        engine.seed_command = mock.Mock(return_value=["python3", "-EsB", "/verified/local_source.py", "maintenance", "status"])
        return engine, current, result, inventory

    def test_seed_participants_accept_real_compose_labels_and_reject_foreign_bundle_or_bindings(self):
        engine, current, result, inventory = self.seed_runtime_fixture()
        with mock.patch.object(upgrade, "json_run", return_value=result), \
                mock.patch.object(upgrade, "containers", return_value=inventory), \
                mock.patch.object(upgrade, "inspect_image", side_effect=lambda value: value):
            self.assertEqual(4, len(engine.seed_participants(current)))
            for label, value in (("com.docker.compose.project.config_files", "/foreign/compose.yml"),
                                 ("com.docker.compose.project.working_dir", "/foreign/bundle"),
                                 ("com.docker.compose.config-hash", "0" * 64)):
                original = inventory[0]["Config"]["Labels"][label]
                inventory[0]["Config"]["Labels"][label] = value
                with self.subTest(label=label), self.assertRaises(upgrade.Refused):
                    engine.seed_participants(current)
                inventory[0]["Config"]["Labels"][label] = original

    def test_seed_restore_to_release_without_registry_removes_only_its_stopped_container(self):
        engine, _, _, inventory = self.seed_runtime_fixture()
        d = engine.record["discovery"]
        d["previousSourceSha256"] = "f" * 64
        d["installed"].update(installationId=str(uuid.uuid4()),
                              dependencies={"postgres": "postgres@sha256:" + "1" * 64})
        upgrade.INSTALLATION.write_text(json.dumps({
            "sourceRevision": d["installed"]["sourceRevision"], "sourceArchiveSha256": "f" * 64}))
        archive = self.base / "backup"
        archive.mkdir(mode=0o700)
        engine.record["seedBackup"] = {"backupId": "b", "archive": str(archive)}
        engine.seed_journal = mock.Mock(return_value={})
        registry = {"Id": "registry-container", "State": {"Running": False}, "Config": {"Labels": {
            "com.docker.compose.project": "selfrun", "com.docker.compose.service": "registry"}}}
        with mock.patch.object(upgrade, "json_run", return_value={"state": "restored_fenced"}), \
                mock.patch.object(upgrade, "containers", return_value=[*inventory, registry]), \
                mock.patch.object(upgrade, "run") as run:
            self.assertEqual("restored_fenced", engine.seed_restore()["state"])
        run.assert_called_once_with(["docker", "rm", "registry-container"])

    def test_seed_retained_dependencies_require_the_exact_verified_prior_participant(self):
        engine, current, result, inventory = self.seed_runtime_fixture()
        dependency_image = "sha256:" + "6" * 64
        current["dependencies"]["kratos"] = dependency_image
        for service in ("kratos", "kratos-migrate"):
            item = copy.deepcopy(inventory[0])
            item.update(Id=service, Image=dependency_image, Mounts=[{
                "Type": "bind", "Source": "/verified/kratos.yml", "Destination": "/etc/config/kratos.yml", "RW": False}])
            item["Config"]["Image"] = dependency_image
            item["Config"]["Labels"]["com.docker.compose.service"] = service
            inventory.append(item)
            result["model"]["services"][service] = {"image": dependency_image}
            result["hashes"][service] = item["Config"]["Labels"]["com.docker.compose.config-hash"]
        with mock.patch.object(upgrade, "json_run", return_value=result), \
                mock.patch.object(upgrade, "containers", return_value=inventory), \
                mock.patch.object(upgrade, "inspect_image", side_effect=lambda value: value):
            previous = engine.seed_participants(current, previous=True)
            engine.record["seedPreviousParticipants"] = {
                item["Config"]["Labels"]["com.docker.compose.service"]: upgrade.seed_participant_identity(item)
                for item in previous}
            for name in ("kratos", "kratos-migrate"):
                result["hashes"][name] = "9" * 64
            self.assertEqual(6, len(engine.seed_participants(current)))
            original = copy.deepcopy(inventory[-1])
            for field, value in (
                    ("Id", "foreign-container"),
                    ("Image", "sha256:" + "8" * 64),
                    ("Mounts", [{"Type": "bind", "Source": "/foreign", "Destination": "/etc/config/kratos.yml", "RW": False}]),
                    ("HostConfig", {"Privileged": True}),
                    ("Config", {**original["Config"], "Env": ["SYNTHETIC=changed"]}),
                    ("Config", {**original["Config"], "Image": "other-reference"})):
                inventory[-1] = {**original, field: value}
                with self.subTest(field=field), self.assertRaises(upgrade.Refused):
                    engine.seed_participants(current)
            inventory[-1] = original
            result["hashes"]["api"] = "9" * 64
            with self.assertRaises(upgrade.Refused):
                engine.seed_participants(current)
            result["hashes"]["api"] = inventory[2]["Config"]["Labels"]["com.docker.compose.config-hash"]
            del engine.record["seedPreviousParticipants"]["kratos"]
            with self.assertRaises(upgrade.Refused):
                engine.seed_participants(current)

    def test_seed_apply_records_verified_previous_participants_before_upgrade(self):
        engine, current, _, inventory = self.seed_runtime_fixture()
        upgrade.INSTALLATION.write_text(json.dumps({
            "sourceRevision": self.metadata["sourceRevision"], "sourceArchiveSha256": self.request["sourceSha256"]}))
        engine.seed_journal = mock.Mock(return_value={})
        engine.seed_participants = mock.Mock(return_value=inventory)
        engine.seed_backup = mock.Mock(return_value={"archive": "verified-backup"})

        def execute(command):
            self.assertEqual("activating", engine.record["phase"])
            self.assertEqual({item["Id"]: upgrade.seed_participant_identity(item) for item in inventory},
                             engine.record["seedPreviousParticipants"])
            engine.seed_participants.assert_called_once_with(engine.record["discovery"]["installed"], previous=True)
            return {"state": "upgraded"}

        with mock.patch.object(upgrade, "json_run", side_effect=execute):
            self.assertEqual("upgraded", engine.seed_apply()["state"])
        engine.record["phase"] = "prepared"
        engine.seed_participants = mock.Mock(side_effect=upgrade.Refused("Previous runtime changed."))
        with mock.patch.object(upgrade, "json_run") as mutation:
            with self.assertRaisesRegex(upgrade.Refused, "Previous runtime changed"):
                engine.seed_apply()
        mutation.assert_not_called()
        self.assertEqual("prepared", engine.record["phase"])

    def test_seed_previous_guided_source_inspection_uses_its_exact_runner_and_revision(self):
        engine, current, result, inventory = self.seed_runtime_fixture()
        runner, revision = "/verified/previous/local_source.py", current["sourceRevision"]
        engine.seed_command.return_value = ["python3", "-EsB", "-c", upgrade.GUIDED_RECOVERY,
                                            runner, revision, "1.0.0-local." + revision, "maintenance", "status"]
        with mock.patch.object(upgrade, "json_run", return_value=result) as inspect, \
                mock.patch.object(upgrade, "containers", return_value=inventory), \
                mock.patch.object(upgrade, "inspect_image", side_effect=lambda value: value):
            self.assertEqual(4, len(engine.seed_participants(current, previous=True)))
        self.assertEqual([runner, revision, "maintenance", "status"], inspect.call_args.args[0][4:])

    @unittest.skipUnless(shutil.which("docker"), "Docker unavailable")
    def test_real_compose_retained_env_file_dependencies_match_resolved_inspection(self):
        image = "busybox:1.37.0"
        probe = subprocess.run(["docker", "image", "inspect", image], capture_output=True)
        if probe.returncode:
            self.skipTest("Local busybox fixture image or Docker daemon unavailable")
        executable = os.environ.get("SELFRUN_UPGRADE_TEST_COMPOSE")
        prefix = ([executable] if executable else ["docker", "compose"]) + [
            "--project-name", "selfrun-hash-test-" + uuid.uuid4().hex[:12],
            "--project-directory", str(self.base), "--env-file", str(self.base / "images.env")]
        (self.base / "images.env").write_text("SYNTHETIC=true\n")
        (self.base / "dependency.env").write_text("SYNTHETIC_CREDENTIAL='fixture-$literal'\n")
        config = self.base / "runtime.json"
        services = {name: {"image": image, "command": ["sleep", "180"]} for name in ("api", "kratos", "kratos-migrate")}
        for name in ("kratos", "kratos-migrate"):
            services[name]["env_file"] = [str(self.base / "dependency.env")]
        command = [*prefix, "-f", str(config)]

        def docker(*arguments):
            return subprocess.check_output([*command, *arguments], stderr=subprocess.PIPE)

        def inventory():
            return json.loads(subprocess.check_output(["docker", "inspect", *docker("ps", "-q").decode().split()]))

        try:
            config.write_text(json.dumps({"services": services}))
            docker("up", "-d", "--pull", "never")
            before = {item["Config"]["Labels"]["com.docker.compose.service"]: item["Id"] for item in inventory()}
            services["api"]["environment"] = {"SYNTHETIC_RELEASE": "target"}
            config.write_text(json.dumps({"services": services}))
            docker("up", "-d", "--pull", "never", "--no-deps", "api")
            actual = inventory()
            after = {item["Config"]["Labels"]["com.docker.compose.service"]: item["Id"] for item in actual}
            self.assertNotEqual(before["api"], after["api"])
            self.assertEqual(before["kratos"], after["kratos"])
            self.assertEqual(before["kratos-migrate"], after["kratos-migrate"])

            inspected = {}
            shared = types.SimpleNamespace(run=lambda args, env=None, input=None: subprocess.check_output(
                args, env=env, input=input, stderr=subprocess.PIPE))
            installer = types.SimpleNamespace(load_state=lambda: None, compose_invocation=lambda *args: (
                [*command, *args], dict(os.environ)))
            local = types.SimpleNamespace(_local_maintenance_installer=lambda *args, **kwargs: installer)

            def main():
                inspected.update(local._local_maintenance_installer(shared).execute())
                return 0

            local.main = main
            loader = types.SimpleNamespace(loader=types.SimpleNamespace(exec_module=lambda module: None))
            with mock.patch.object(importlib.util, "spec_from_file_location", return_value=loader), \
                    mock.patch.object(importlib.util, "module_from_spec", return_value=local), \
                    mock.patch.object(sys, "argv", ["-c", "/verified/local_source.py", "c" * 40,
                                                   "maintenance", "status", "--tag", "server-v1.0.0-local." + "c" * 40]):
                with self.assertRaises(SystemExit) as result:
                    exec(upgrade.SEED_INSPECTION, {})
                self.assertEqual(0, result.exception.code)
            for item in actual:
                labels = item["Config"]["Labels"]
                self.assertEqual(labels["com.docker.compose.config-hash"],
                                 inspected["hashes"][labels["com.docker.compose.service"]])
            if subprocess.check_output([*prefix, "version", "--short"]).decode().strip() == "2.40.3":
                raw = dict(line.split() for line in docker("config", "--hash", "*").decode().splitlines())
                self.assertNotEqual(inspected["hashes"]["kratos"], raw["kratos"])
                self.assertNotEqual(inspected["hashes"]["kratos-migrate"], raw["kratos-migrate"])
        finally:
            docker("down", "--volumes")

    def test_seed_status_after_retained_transfer_reports_actual_fence_and_operation(self):
        engine = self.engine("upgraded")
        installed = upgrade.INSTALLATION
        installed.parent.mkdir()
        installed.write_text(json.dumps({"sourceArchiveSha256": self.request["sourceSha256"]}))
        engine.record["discovery"].update(layout="seeded-v1", previousSourceSha256="f" * 64)
        engine.seed_command = mock.Mock(return_value=["verified-status"])
        with mock.patch.object(upgrade, "json_run", return_value={
            "state": "fenced", "authority": {"state": "fenced", "localHostAuthorized": True},
        }):
            result = engine.status()
        self.assertEqual("fenced", result["maintenance"])
        self.assertEqual("failed", result["state"])
        self.assertEqual(self.request["operationId"], result["operationId"])
        self.assertEqual("c" * 40, result["sourceRevision"])


if __name__ == "__main__":
    unittest.main()
