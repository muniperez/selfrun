# SPDX-License-Identifier: MPL-2.0
import json
import os
import shlex
import unittest
from unittest import mock

from scenarios import cli_upgrade_rollback as cur, registry, seed_deploy as sd
from scenarios.framework import StepFailed
from scenarios.guest import maintenance_op
from scenarios.runner_vm import CommandResult
from scenarios.tests.test_upgrade_rollback import UpgradeRollbackTests


class CliUpgradeRollbackTests(UpgradeRollbackTests):
    def setUp(self):
        super().setUp()
        self.state.cli_upgrade = {"operation": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                                  "wrapper_sha256": "d" * 64}

    def reply(self, script, *, state=None, maintenance=None, missing_receipt=False):
        wrapped = shlex.split(script.split(" && ")[-1])
        argv = wrapped[wrapped.index("--") + 1:]
        operation = wrapped[wrapped.index("--operation") + 1]
        guard = wrapped[wrapped.index("--operation-id") + 1]
        state = state or {"upgrade": "upgraded", "restore": "restored_fenced",
                          "restore-confirm": "restored"}[operation]
        result = {"protocolVersion": 1, "state": state,
                  "operationId": self.state.cli_upgrade["operation"],
                  "maintenance": maintenance or ("fenced" if operation == "restore" else "clear")}
        receipt = maintenance_op.derive_receipt(guard, operation, 0, result, result)
        return CommandResult(0, maintenance_op.MARKER + json.dumps({
            "receipt": None if missing_receipt else receipt, "result": result, "exit": 0,
            "status": state, "command_sha256": maintenance_op.command_sha256(argv)}) + "\n")

    def test_registered_sequence_uses_real_cli_and_existing_data_probes(self):
        self.assertIs(registry()[cur.NAME], cur)
        steps = {s.name: s for s in cur.build().steps}
        self.assertEqual(steps["candidate-cli"].requires, ("deploy-app", "package-candidate"))
        self.assertFalse(any(step.run is cur.br.step_maintenance_inputs or step.run is cur.ur.step_candidate_assets
                             for step in steps.values()))
        self.assertEqual(steps["cli-upgrade"].requires, ("state-baseline",))
        self.assertEqual(steps["cli-restore"].requires, ("upgraded-state",))
        self.assertEqual(steps["cli-restore-confirm"].requires, ("rolled-back-state",))
        argv = cur.command(self.state, "upgrade")
        self.assertEqual(argv[1:3], ["instance", "upgrade"])
        self.assertIn(sd.WORKDIR + "/keys/seed", argv)
        self.assertIn("--sha256", argv)
        self.assertNotIn("--source", cur.command(self.state, "restore"))
        self.assertIn("--confirm-restored", cur.command(self.state, "restore-confirm"))

    def test_cli_operations_remain_guarded_through_fenced_restore(self):
        guards = []

        def remote(script, **_kwargs):
            guards.append(self.guarded())
            return self.reply(script)

        with mock.patch.object(self.state.runner, "sh", side_effect=remote):
            cur.step_upgrade(self.state)
            self.assertIsNone(self.guarded())
            cur.step_restore(self.state)
            self.assertEqual(self.guarded()["fenced_receipt"]["maintenance"], "fenced")
            self.assertFalse(self.store.teardown(self.run_id).ok)
            cur.step_restore_confirm(self.state)
        self.assertEqual([g["operation"] for g in guards], ["upgrade", "restore", "restore-confirm"])
        self.assertEqual(guards[2]["follows"]["operation_id"], guards[1]["operation_id"])
        self.assertIsNone(self.guarded())

    def test_application_data_is_checked_before_post_upgrade_writes(self):
        self.state.cli_upgrade["app_value"] = "retained"
        self.app["value"] = "retained"
        with mock.patch.object(cur.ur, "step_upgraded_state", return_value={"checked": True}) as check:
            self.assertTrue(cur.step_upgraded(self.state)["retained_app_value"])
            check.assert_called_once()
            check.reset_mock()
            self.app["value"] = "lost"
            with self.assertRaisesRegex(StepFailed, "durable value"):
                cur.step_upgraded(self.state)
            check.assert_not_called()
        with mock.patch.object(cur.br, "step_restored_state") as check:
            with self.assertRaisesRegex(StepFailed, "durable value"):
                cur.step_restored(self.state)
            check.assert_not_called()

    def test_unknown_failed_or_lost_result_never_clears_guard(self):
        for kwargs in ({"state": "failed"}, {"maintenance": "unknown"}, {"missing_receipt": True}):
            with self.subTest(kwargs=kwargs):
                with mock.patch.object(self.state.runner, "sh", side_effect=lambda s, **_: self.reply(s, **kwargs)):
                    with self.assertRaises(StepFailed):
                        cur.step_upgrade(self.state)
                self.assertIsNotNone(self.guarded())
                self.assertFalse(self.store.teardown(self.run_id).ok)
                os.unlink(self.journal)


class CliWrapperTests(unittest.TestCase):
    def test_status_uses_only_retained_operation_and_transport(self):
        shared = ["--ssh", "root@192.168.5.10", "--ssh-key", "/keys/seed", "--operation", "op"]
        for operation, action, extra in (
                ("upgrade", [], ["--source", "/archive", "--sha256", "abc"]),
                ("restore", ["restore"], ["--confirm-operation", "op"]),
                ("restore-confirm", ["restore"], ["--confirm-operation", "op", "--confirm-restored"])):
            with self.subTest(operation=operation):
                argv = ["selfrun", "instance", "upgrade"] + action + ["https://cloud.example"] + shared + extra + ["--json"]
                self.assertEqual(maintenance_op.status_argv(argv, operation),
                                 ["selfrun", "instance", "upgrade", "status", "https://cloud.example", "--json"] + shared)

    def test_invalid_cli_command_is_rejected_before_launch(self):
        prefix = ["selfrun", "instance", "upgrade"]
        for tail, operation in (([], "upgrade"), (["restore"], "restore"),
                                (["url", "--ssh", "root@host", "--json"], "upgrade"),
                                (["restore", "url", "--operation", "op", "--ssh"], "restore"),
                                (["url", "--operation", "op", "--ssh", "host", "--json"], "restore")):
            with self.subTest(tail=tail), self.assertRaises(SystemExit):
                maintenance_op.status_argv(prefix + tail, operation)

    def test_cli_receipt_requires_known_fence_matching_operation_and_success(self):
        good = {"protocolVersion": 1, "state": "upgraded", "operationId": "op", "maintenance": "clear"}
        for delta, exit_code, outcome in (({}, 0, "succeeded"), ({}, 1, "failed"),
                                           ({"operationId": "other"}, 0, "failed"),
                                           ({"operationId": None}, 0, "failed"),
                                           ({"state": "failed"}, 0, "failed"),
                                           ({"maintenance": "fenced"}, 0, "failed")):
            receipt = maintenance_op.derive_receipt("a" * 32, "upgrade", exit_code, good, dict(good, **delta))
            self.assertEqual(receipt["outcome"], outcome)
        for status in (None, {}, dict(good, maintenance="unknown"), dict(good, maintenance=None)):
            self.assertIsNone(maintenance_op.derive_receipt("a" * 32, "upgrade", 0, good, status))


if __name__ == "__main__":
    unittest.main()
