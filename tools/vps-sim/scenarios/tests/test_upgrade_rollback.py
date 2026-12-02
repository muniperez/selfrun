# SPDX-License-Identifier: MPL-2.0
import json
import os
import unittest
from types import SimpleNamespace
from unittest import mock

from scenarios import backup_restore as br, framework, registry, seed_deploy
from scenarios import upgrade_rollback as ur
from scenarios.framework import Closers, StepFailed
from scenarios.guest import maintenance_op
from scenarios.runner_vm import CommandResult
from scenarios.tests.test_backup_restore import ARCHIVE_SHA, CA_SHA, FakeEmulator, guest, report

from harness import runs  # noqa: E402
from harness.checkout import Checkout  # noqa: E402
from harness.system import Result  # noqa: E402
from support import FakeHost, scratch_dir  # noqa: E402  (path added by test_backup_restore)

CANDIDATE_SHA = "9" * 64
PREVIOUS_REV, CANDIDATE_REV = "1" * 40, "2" * 40


class FakeRunner:
    def __init__(self, app):
        self.app = app
        self.uploads = []

    def upload(self, data, remote, mode="0600"):
        self.uploads.append(remote)
        return CANDIDATE_SHA

    def sh(self, script, timeout=0, input_bytes=None):
        if "-X PUT" in script:
            self.app["value"] = input_bytes.decode()
            return CommandResult(0, "")
        if "/cgi-bin/value" in script:
            return CommandResult(0, self.app["value"] + "\n")
        return CommandResult(0, self.app["page"] + "\n")


class UpgradeRollbackTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)
        os.makedirs(os.path.join(self.root, ".local", "artifacts"))
        host = FakeHost({("git", "-C", self.root, "check-ignore"): Result(0),
                         ("git", "-C"): Result(0, self.root + "\n")})
        patcher = mock.patch.object(runs.sockets, "planned_socket_paths", return_value=("", []))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.store = runs.RunStore(host, Checkout(self.root))
        manifest = self.store.create({})
        self.run_id = manifest["run_id"]
        self.journal = os.path.join(manifest["run_dir"]["path"], runs.GUEST_JOURNAL)
        self.app = {"page": "vps-sim app 0123456789ab", "value": ""}
        self.state = SimpleNamespace(
            context=SimpleNamespace(run_id=self.run_id, run_dir=manifest["run_dir"]["path"],
                                    record=self.store.recorder(manifest)),
            components=SimpleNamespace(supervised_emulator_status=lambda _c: {
                "status": "ready", "instance_id": FakeEmulator.instance_id, "unsettled": {}}),
            emulator=FakeEmulator(), target={"ipv4": "192.168.5.10"}, seed_id="0123456789abcdef" * 2,
            facts={"archive_sha256": ARCHIVE_SHA, "source_revision": PREVIOUS_REV},
            markers={k: "vps-sim-{}-x".format(k) for k in ("keep", "drop", "fence", "open")}, closers=Closers(),
            capabilities=mock.Mock(), source_root="/prev", candidate_root="/cand", previous_root="/prev",
            app={"hostname": "app.apps.vps-sim.example.com", "data_path": "/cgi-bin/value"},
            runner=FakeRunner(self.app), candidate={"revision": CANDIDATE_REV, "archive_sha256": CANDIDATE_SHA})
        previous = "/var/lib/selfrun-seed/x/assets/" + ARCHIVE_SHA
        self.state.maintenance = {
            "operation": "/var/lib/selfrun-seed/x", "assets": previous, "archive_sha256": ARCHIVE_SHA,
            "runner_sha256": "b" * 64, "ca_sha256": CA_SHA, "ipv4": "192.168.5.10",
            "acme_directory": "https://acme.test:14000/dir", "hetzner_api": "http://192.168.5.2:8080/v1/",
            "identity": "/m/run-1/keys/identity", "recipients": "/m/run-1/keys/recipients",
            "backups": "/m/run-1/backups", "installation_id": "inst-1", "wrapper": "/m/run-1/maintenance_op.py",
            "wrapper_sha256": "d" * 64, "operations": "/m/run-1/operations"}
        self.state.candidate_paths = dict(self.state.maintenance, assets="/var/lib/selfrun-seed/x/assets/" + CANDIDATE_SHA,
                                          archive_sha256=CANDIDATE_SHA, runner_sha256="8" * 64,
                                          tag="server-v" + ur.CANDIDATE_VERSION)

    def guarded(self):
        if not os.path.exists(self.journal):
            return None
        with open(self.journal) as source:
            return json.load(source)

    def test_registered_and_candidate_is_packaged_before_any_vm(self):
        self.assertIs(registry()[ur.NAME], ur)
        names = [s.name for s in ur.build().steps]
        self.assertEqual(names[0], "prerequisites")
        self.assertLess(names.index("package-candidate"), names.index("lima-driver"))
        self.assertEqual(names[-len(ur.MAINTENANCE_STEPS):], [
            "maintenance-inputs", "candidate-assets", "state-baseline", "backup", "verify-backup", "upgrade",
            "upgraded-state", "rollback-fence", "rollback-stop", "rollback-restore", "rolled-back-state",
            "restore-confirm", "post-rollback-health"])
        self.assertEqual({s.name: s for s in ur.build().steps}["emulator"].run, br.step_supervised_emulator)

    def test_prerequisites_need_two_distinct_sources_with_maintenance_support(self):
        for previous in (None, "/cand"):
            with self.subTest(previous=previous), self.assertRaises(StepFailed):
                ur.step_prerequisites(SimpleNamespace(**dict(vars(self.state), previous_root=previous)))
        ur.step_prerequisites(self.state)
        self.assertEqual(self.state.capabilities.require.call_args_list, [
            mock.call("/prev", ["local-maintenance"]),
            mock.call("/cand", ["local-maintenance", "local-overlay-upgrade", "maintenance-simulator-pin"])])

    def test_upgrade_then_documented_rollback_keeps_the_run_guarded_from_fence_to_confirm(self):
        plans, snapshot, journals, health = set(), {}, [], []
        archive = "/m/run-1/backups/b1.backup"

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

        def remote(_state, command, **_kwargs):
            if command == ur.STOP_SCRIPT:
                journals.append(("stop", self.guarded()))
                return CommandResult(0, "stopped=worker\nstopped=api\nstopped-all\n")
            op = command.split(" maintenance ", 1)[1].split()[0]
            journals.append((op, self.guarded()))
            previous, candidate = report, lambda s, **e: report(s, sourceArchiveSha256=CANDIDATE_SHA, **e)
            if op == "backup":
                snapshot["plans"] = set(plans)
                return guest(command, previous("backup_saved", backupId="b1", archive=archive,
                                               fullCoordinatedBackup=True), 0)
            if op == "verify-backup":
                return guest(command, previous("backup_verified", backupId="b1"), 0)
            if op == "upgrade":
                self.assertIn("/assets/{}/local-source.py".format(CANDIDATE_SHA), command)
                self.assertIn("--tag server-v0.0.1-local.2", command)
                self.assertIn("--previous-source-sha256 " + ARCHIVE_SHA, command)
                self.assertIn("--vps-simulator-ipv4 192.168.5.10", command)
                return guest(command, candidate("upgraded", fromTag="server-v0.0.1-local.1",
                                                toTag="server-v0.0.1-local.2", backupId="b2"), 0)
            if op == "transfer":
                self.assertIn("--keep-fenced", command)
                return guest(command, candidate("transferred", operationId="t1", released=False), 0,
                             status="fenced")
            if op == "restore":
                self.assertIn("/assets/{}/local-source.py".format(ARCHIVE_SHA), command)
                self.assertIn("--archive {} ".format(archive), command)
                plans.clear()
                plans.update(snapshot["plans"])
                return guest(command, previous("restored_fenced", backupId="b1", operationId="op-1"), 2)
            self.assertFalse(self.store.teardown(self.run_id).ok)
            return guest(command, previous("restore_confirmed", backupId="b1", operationId="op-1"), 0)

        def control_plane(_state, revision=None):
            health.append(revision)
            return {"sourceRevision": revision or PREVIOUS_REV}

        with mock.patch.object(seed_deploy, "_owner", side_effect=owner), \
             mock.patch.object(seed_deploy, "_target_root", side_effect=remote), \
             mock.patch.object(seed_deploy, "step_control_plane_health", side_effect=control_plane), \
             mock.patch.object(seed_deploy, "step_worker_test_ca_trust", return_value={"restarted": True}):
            for step in ur.MAINTENANCE_STEPS[2:]:
                step.run(self.state)
        self.assertEqual(plans, {"vps-sim-keep-x"})
        self.assertEqual(health, [CANDIDATE_REV, None, None])
        self.assertEqual([op for op, _ in journals], ["backup", "verify-backup", "upgrade", "transfer", "stop",
                                                      "restore", "restore-confirm"])
        by_op = dict(journals)
        self.assertEqual(by_op["stop"]["operation_id"], by_op["transfer"]["operation_id"])
        self.assertEqual(by_op["stop"]["fenced_receipt"]["maintenance"], "fenced")
        self.assertEqual((by_op["restore"]["follows"]["operation"], by_op["restore"]["follows"]["operation_id"]),
                         ("transfer", by_op["transfer"]["operation_id"]))
        self.assertEqual(by_op["restore-confirm"]["follows"]["operation_id"], by_op["restore"]["operation_id"])
        self.assertIsNone(self.guarded())
        self.assertTrue(self.store.teardown(self.run_id).ok)

    def test_containers_are_never_stopped_without_a_held_transfer_fence(self):
        with mock.patch.object(seed_deploy, "_target_root") as remote:
            with self.assertRaisesRegex(StepFailed, "held"):
                ur.step_rollback_stop(self.state)
            with runs.guest_operation(self.state.context, "transfer") as op:
                op.confirm(maintenance_op.derive_receipt(op.operation_id, "transfer", 0, {"state": "transferred"},
                                                         {"state": "maintenance_idle"}))
            self.state.maintenance["transfer_guard"] = op.operation_id
            with self.assertRaisesRegex(StepFailed, "held"):
                ur.step_rollback_stop(self.state)
        remote.assert_not_called()

    def test_failed_rollback_restore_keeps_the_fence_guarded(self):
        self.state.maintenance.update(archive="/m/run-1/backups/b1.backup", backup_id="b1")
        candidate = report("transferred", sourceArchiveSha256=CANDIDATE_SHA, operationId="t1", released=False)
        with mock.patch.object(seed_deploy, "_target_root", side_effect=lambda _s, c, **_k: guest(
                c, candidate, 0, status="fenced")):
            ur.step_rollback_fence(self.state)
        transfer = self.guarded()["operation_id"]
        with mock.patch.object(seed_deploy, "_target_root", side_effect=TimeoutError("ssh timed out")), \
                self.assertRaises(TimeoutError):
            ur.step_rollback_restore(self.state)
        journal = self.guarded()
        self.assertEqual((journal["operation"], journal["follows"]["operation_id"]), ("restore", transfer))
        self.assertEqual(journal["observations"], ["timeout"])
        self.assertFalse(self.store.teardown(self.run_id).ok)

    def test_transfer_that_releases_its_fence_is_not_held(self):
        released = report("transferred", sourceArchiveSha256=CANDIDATE_SHA, operationId="t1", released=True)
        with mock.patch.object(seed_deploy, "_target_root", side_effect=lambda _s, c, **_k: guest(c, released, 0)), \
                self.assertRaises(StepFailed):
            ur.step_rollback_fence(self.state)
        self.assertNotIn("fenced_receipt", self.guarded())
        self.assertNotIn("transfer_guard", self.state.maintenance)


class WrapperTests(unittest.TestCase):
    def test_status_drops_upgrade_and_transfer_only_options(self):
        tool = ["python3", "-B", "/a/local-source.py", "maintenance"]
        shared = ["--sha256", "x", "--tag", "server-v1"]
        self.assertEqual(maintenance_op.status_argv(
            tool + ["upgrade"] + shared + ["--previous-source-sha256", "p", "--backup-dir", "/b",
                                           "--vps-simulator-ipv4", "192.168.5.10"], "upgrade"),
            tool + ["status"] + shared)
        self.assertEqual(maintenance_op.status_argv(tool + ["transfer", "--keep-fenced"] + shared, "transfer"),
                         tool + ["status"] + shared)

    def test_kept_transfer_fence_succeeds_only_when_status_is_fenced(self):
        result = {"state": "transferred"}
        cases = ((True, "fenced", ("succeeded", "fenced")), (True, "maintenance_idle", ("failed", "clear")),
                 (False, "maintenance_idle", ("succeeded", "clear")), (False, "fenced", ("failed", "fenced")))
        for keep, status, expected in cases:
            with self.subTest(keep=keep, status=status):
                receipt = maintenance_op.derive_receipt("a" * 32, "transfer", 0, result, {"state": status},
                                                        keep_fenced=keep)
                self.assertEqual((receipt["outcome"], receipt["maintenance"]), expected)


if __name__ == "__main__":
    unittest.main()
