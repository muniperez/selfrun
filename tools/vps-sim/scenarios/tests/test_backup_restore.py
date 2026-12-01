# SPDX-License-Identifier: MPL-2.0
import base64
import contextlib
import hashlib
import io
import json
import os
import stat
import sys
import tarfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from scenarios import backup_restore as br, framework, registry, seed_deploy
from scenarios.framework import Blocked, Closers, StepFailed
from scenarios.guest import owner
from scenarios.runner_vm import CommandResult

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import scratch_dir  # noqa: E402

ARCHIVE_SHA = "a" * 64
CA_SHA = "c" * 64
IDENTITY = b"AGE-SECRET-KEY-1TESTONLYNOTAREALKEY\n"


class FakeGuard:
    """Stands in for the #546 guard: records order, and resolution only through `completed`."""

    def __init__(self, events):
        self.events = events
        self.resolved = []

    def __call__(self, operation, detail):
        @contextlib.contextmanager
        def guard():
            self.events.append(("guard", operation))
            handle = SimpleNamespace(completed=lambda evidence: self.resolved.append((operation, evidence)))
            yield handle
        return guard()


class FakeEmulator:
    supervised = True
    url = "http://127.0.0.1:9/v1/"

    def __init__(self, events):
        self.events = events

    def verify(self):
        self.events.append(("verify",))

    def close(self):
        pass


def report(state, **extra):
    return json.dumps(dict({"state": state, "artifactTrust": br.LOCAL_TRUST, "sourceArchiveSha256": ARCHIVE_SHA},
                           **extra))


class BackupRestoreTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.events = []
        self.guard = FakeGuard(self.events)
        self.state = SimpleNamespace(
            context=SimpleNamespace(run_id="run-1", run_dir=self._tmp.name, guest_operation=self.guard),
            components=SimpleNamespace(start_supervised_emulator=lambda driver, context: FakeEmulator(self.events)),
            emulator=FakeEmulator(self.events), target={"ipv4": "192.168.5.10"}, seed_id="0123456789abcdef" * 2,
            facts={"archive_sha256": ARCHIVE_SHA}, maintenance={}, markers={}, closers=Closers(),
            capabilities=mock.Mock(), source_root="/src", driver=object())
        self.paths = {"operation": "/var/lib/selfrun-seed/x", "assets": "/var/lib/selfrun-seed/x/assets/" + ARCHIVE_SHA,
                      "archive_sha256": ARCHIVE_SHA, "runner_sha256": "b" * 64, "ca_sha256": CA_SHA,
                      "ipv4": "192.168.5.10", "acme_directory": "https://acme.test:14000/dir",
                      "hetzner_api": "http://192.168.5.2:8080/v1/", "identity": "/m/run-1/keys/identity",
                      "recipients": "/m/run-1/keys/recipients", "backups": "/m/run-1/backups",
                      "installation_id": "inst-1"}

    def remote(self, *outputs):
        replies = iter(outputs)

        def run(_state, command, **_kwargs):
            self.events.append(("remote", command))
            reply = next(replies)
            if isinstance(reply, BaseException):
                raise reply
            return reply
        return mock.patch.object(seed_deploy, "_target_root", side_effect=run)

    def test_registered_and_every_root_waits_for_prerequisites(self):
        self.assertIs(registry()[br.NAME], br)
        steps = br.build().steps
        self.assertEqual(steps[0].name, "prerequisites")
        self.assertTrue(all(s.requires for s in steps[1:]))
        self.assertIs({s.name: s for s in steps}["emulator"].run, br.step_supervised_emulator)
        self.assertEqual([s.name for s in steps[-len(br.MAINTENANCE_STEPS):]],
                         ["maintenance-inputs", "state-baseline", "backup", "verify-backup", "state-change", "restore",
                          "restored-state", "restore-confirm", "post-restore-health"])

    def test_missing_prerequisites_block_everything_before_any_vm(self):
        state = SimpleNamespace(context=SimpleNamespace(), components=SimpleNamespace(),
                                capabilities=mock.Mock(), source_root="/src")
        result = framework.run_scenario(br.build(), state, log=lambda _m: None)
        self.assertEqual(result.status, framework.BLOCKED)
        self.assertEqual(result.records[0].issues, ("#546", "#547"))
        self.assertTrue(all(r.status == framework.BLOCKED for r in result.records))
        state.capabilities.require.assert_not_called()
        for missing in ("guest_operation", "start_supervised_emulator"):
            with self.subTest(missing=missing):
                if missing == "guest_operation":
                    del self.state.context.guest_operation
                else:
                    self.state.components = SimpleNamespace()
                with self.assertRaises(Blocked):
                    br.step_prerequisites(self.state)

    def test_guard_is_written_before_command_and_resolved_only_on_expected_result(self):
        command = br.maintenance_command(self.paths, "backup", [])
        with self.remote(CommandResult(0, "build noise\n" + report("backup_saved", backupId="b1"))):
            result = br._guarded(self.state, "backup", command, timeout=5, expect_exit=0, expect_state="backup_saved")
        self.assertEqual(self.events[:3], [("verify",), ("guard", "maintenance-backup"), ("remote", command)])
        self.assertEqual(self.guard.resolved, [("maintenance-backup", result)])
        self.assertEqual(result["backupId"], "b1")
        failures = [CommandResult(0, "not json"), CommandResult(1, report("backup_saved")),
                    CommandResult(0, report("rolled_back")), CommandResult(0, json.dumps({"state": "backup_saved"})),
                    TimeoutError("ssh timed out"), KeyboardInterrupt()]
        for reply in failures:
            with self.subTest(reply=reply):
                self.guard.resolved.clear()
                expected = type(reply) if isinstance(reply, BaseException) else StepFailed
                with self.remote(reply), self.assertRaises(expected):
                    br._guarded(self.state, "backup", command, timeout=5, expect_exit=0, expect_state="backup_saved")
                self.assertEqual(self.guard.resolved, [])

    def test_never_runs_unguarded_or_against_an_unsupervised_emulator(self):
        del self.state.context.guest_operation
        with self.remote() as remote, self.assertRaises(Blocked) as blocked:
            br._guarded(self.state, "backup", "x", timeout=5, expect_exit=0, expect_state="backup_saved")
        self.assertEqual(blocked.exception.issues, ("#546",))
        remote.assert_not_called()
        self.state.context.guest_operation = self.guard
        for emulator in (None, SimpleNamespace(supervised=False, verify=lambda: None),
                         SimpleNamespace(supervised=True, verify=mock.Mock(side_effect=OSError("gone")))):
            with self.subTest(emulator=emulator):
                self.state.emulator = emulator
                with self.remote() as remote, self.assertRaises(StepFailed):
                    br._guarded(self.state, "backup", "x", timeout=5, expect_exit=0, expect_state="backup_saved")
                remote.assert_not_called()
                self.assertNotIn(("guard", "maintenance-backup"), self.events)
        self.state.emulator = SimpleNamespace(supervised="yes", url="u", verify=lambda: None, close=lambda: None)
        self.state.components.start_supervised_emulator = lambda driver, context: self.state.emulator
        with self.assertRaises(StepFailed):
            br.step_supervised_emulator(self.state)

    def test_exact_real_maintenance_invocation(self):
        command = br.maintenance_command(self.paths, "restore", ["--archive", "/m/run-1/backups/b1.backup",
                                                                 "--identity-file", "/m/run-1/keys/identity",
                                                                 "--confirm-replace-live", "inst-1"])
        assets = self.paths["assets"]
        self.assertEqual(command, (
            "cd {a} && printf '%s  %s\\n' {s} source.tar.gz {r} local-source.py {c} test-acme-directory-ca.pem | "
            "sha256sum --check --strict --status && python3 -B {a}/local-source.py maintenance restore "
            "--source-archive {a}/source.tar.gz --sha256 {s} --tag server-v0.0.1-local.1 "
            "--config /var/lib/selfrun-seed/x/configuration.json --recovery-dir /var/lib/selfrun-seed/x/recovery "
            "--public-address 192.168.5.10 --test-acme-directory https://acme.test:14000/dir "
            "--test-acme-directory-ca {a}/test-acme-directory-ca.pem --test-acme-directory-ca-sha256 {c} "
            "--test-hetzner-api http://192.168.5.2:8080/v1/ --archive /m/run-1/backups/b1.backup "
            "--identity-file /m/run-1/keys/identity --confirm-replace-live inst-1").format(
                a=assets, s=ARCHIVE_SHA, r="b" * 64, c=CA_SHA))

    def test_full_maintenance_sequence_restores_state(self):
        self.state.maintenance = dict(self.paths)
        self.state.markers = {k: "vps-sim-{}-x".format(k) for k in ("keep", "drop", "fence", "open")}
        plans = set()

        def owner(_state, command, extra="", timeout=0):
            name = extra.split()[-1] if extra else None
            if command == "plan-list":
                return {"names": sorted(plans)}
            if command == "plan-create":
                plans.add(name)
            elif command == "plan-delete":
                plans.discard(name)
            elif command == "plan-fenced-probe":
                return {"http": 503, "code": "maintenance_in_progress"}
            return {}

        archive = "/m/run-1/backups/b1.backup"
        snapshot = {}

        def remote(_state, command, **_kwargs):
            op = command.split(" maintenance ", 1)[1].split()[0]
            self.events.append(("remote", op))
            if op == "backup":
                snapshot["plans"] = set(plans)
                return CommandResult(0, report("backup_saved", backupId="b1", archive=archive,
                                               fullCoordinatedBackup=True))
            if op == "verify-backup":
                return CommandResult(0, report("backup_verified", backupId="b1"))
            if op == "restore":
                plans.clear()
                plans.update(snapshot["plans"])
                return CommandResult(2, report("restored_fenced", backupId="b1", operationId="op-1"))
            return CommandResult(0, report("restore_confirmed", backupId="b1", operationId="op-1"))

        with mock.patch.object(seed_deploy, "_owner", side_effect=owner), \
             mock.patch.object(seed_deploy, "_target_root", side_effect=remote), \
             mock.patch.object(seed_deploy, "step_control_plane_health", return_value={"api": "ok"}), \
             mock.patch.object(seed_deploy, "step_worker_test_ca_trust", return_value={"restarted": True}) as worker:
            for step in br.MAINTENANCE_STEPS[1:]:
                step.run(self.state)
        self.assertEqual(plans, {"vps-sim-keep-x"})
        self.assertEqual([e[1] for e in self.events if e[0] == "guard"],
                         ["maintenance-backup", "maintenance-verify-backup", "maintenance-restore",
                          "maintenance-restore-confirm"])
        self.assertEqual(len(self.guard.resolved), 4)
        worker.assert_called_once()

    def test_restored_state_fails_when_change_survives_or_writes_open(self):
        self.state.markers = {k: "vps-sim-{}-x".format(k) for k in ("keep", "drop", "fence", "open")}
        cases = [({"vps-sim-keep-x", "vps-sim-drop-x"}, 503), (set(), 503), ({"vps-sim-keep-x"}, 201)]
        for names, probe in cases:
            with self.subTest(names=names, probe=probe), \
                 mock.patch.object(seed_deploy, "step_control_plane_health", return_value={}), \
                 mock.patch.object(seed_deploy, "_owner", side_effect=lambda _s, c, *_a, **_k: (
                     {"names": sorted(names)} if c == "plan-list" else {"http": probe, "code": None})):
                with self.assertRaises(StepFailed):
                    br.step_restored_state(self.state)

    def test_backup_must_land_in_the_run_backup_directory(self):
        self.state.maintenance = dict(self.paths)
        for archive in ("/elsewhere/b1.backup", "/m/run-1/backups/../keys/b1.backup", None):
            with self.subTest(archive=archive), self.remote(CommandResult(0, report(
                    "backup_saved", backupId="b1", archive=archive, fullCoordinatedBackup=True))):
                with self.assertRaises(StepFailed):
                    br.step_backup(self.state)

    def test_inputs_escrow_identity_privately_and_keep_it_out_of_evidence(self):
        archive = os.path.join(self._tmp.name, "source.tar.gz")
        runner = b"print('runner')\n"
        with tarfile.open(archive, "w:gz") as tar:
            info = tarfile.TarInfo(br.RUNNER_MEMBER)
            info.size = len(runner)
            tar.addfile(info, io.BytesIO(runner))
        self.state.archive_path = archive
        self.state.dns = SimpleNamespace(directory_ca={"sha256": CA_SHA}, directory_url="https://acme.test:14000/dir")
        self.state.test_hetzner_api = "http://192.168.5.2:8080/v1/"
        digest = hashlib.sha256(IDENTITY).hexdigest()
        outputs = [CommandResult(0, "inst-1\n"), CommandResult(0, "identity=" + digest + "\n"),
                   CommandResult(0, base64.b64encode(IDENTITY).decode() + "\n"), CommandResult(0, "")]
        with self.remote(*outputs) as remote:
            evidence = br.step_maintenance_inputs(self.state)
        escrow = os.path.join(self._tmp.name, "maintenance", "age-identity")
        self.assertEqual(stat.S_IMODE(os.stat(os.path.dirname(escrow)).st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(os.stat(escrow).st_mode), 0o600)
        self.assertEqual(Path(escrow).read_bytes(), IDENTITY)
        self.assertNotIn("AGE-SECRET-KEY", json.dumps(framework.sanitize(evidence)))
        self.assertEqual(self.state.maintenance["runner_sha256"], hashlib.sha256(runner).hexdigest())
        self.assertEqual(self.state.maintenance["installation_id"], "inst-1")
        self.assertIn("sha256sum --check --strict", remote.call_args_list[-1].args[1])
        self.assertNotIn(" maintenance ", " ".join(c.args[1] for c in remote.call_args_list))
        os.remove(escrow)
        outputs[2] = CommandResult(0, base64.b64encode(b"tampered").decode())
        with self.remote(*outputs), self.assertRaises(StepFailed):
            br.step_maintenance_inputs(self.state)
        self.assertFalse(os.path.exists(escrow))


class PlanMarkerTests(unittest.TestCase):
    def run_owner(self, command, plans, *, name="vps-sim-keep-x", reply=None):
        client = mock.Mock()
        calls = {("GET", "/api/plans?organizationId=org"): plans,
                 ("GET", "/api/providers?organizationId=org"): [{"id": "prov", "providerType": "hetzner"}]}
        client.call.side_effect = lambda method, path, body=None, **kw: calls.get((method, path), reply)
        args = SimpleNamespace(command=command, name=name, api="a", console="c", email="e", secret_dir="d",
                               region="fsn1", sku="cax11", image="ubuntu-24.04")
        out = io.StringIO()
        with mock.patch.object(owner, "_owner_session", return_value=(client, "org")), \
             contextlib.redirect_stdout(out):
            owner.plan_marker(args)
        return client, json.loads(out.getvalue())

    def test_markers_and_fenced_probe(self):
        _, listed = self.run_owner("plan-list", [{"name": "b"}, {"name": "a"}], name=None)
        self.assertEqual(listed, {"names": ["a", "b"]})
        client, probe = self.run_owner("plan-fenced-probe", [], reply={"error": {"code": "maintenance_in_progress"}})
        self.assertEqual(probe, {"http": 503, "code": "maintenance_in_progress"})
        self.assertEqual(client.call.call_args.kwargs["expect"], (503,))
        client, deleted = self.run_owner("plan-delete", [{"name": "vps-sim-keep-x", "id": "p1"}])
        client.call.assert_called_with("DELETE", "/api/plans/p1", expect=(204,))
        for command, plans, name in (("plan-delete", [], "vps-sim-keep-x"),
                                     ("plan-create", [{"name": "vps-sim-keep-x", "id": "p1"}], "vps-sim-keep-x"),
                                     ("plan-create", [], "Keep; rm")):
            with self.subTest(command=command, name=name), self.assertRaises(SystemExit):
                self.run_owner(command, plans, name=name)


if __name__ == "__main__":
    unittest.main()
