# SPDX-License-Identifier: MPL-2.0
import unittest
from types import SimpleNamespace
from unittest import mock

from scenarios import redeploy_rollback as lifecycle, registry, seed_deploy, sleep_wake, sleep_wake_lifecycle
from scenarios.framework import Scenario, Step, StepFailed
from scenarios.guest import owner
from scenarios.runner_vm import CommandResult


class LifecycleTests(unittest.TestCase):
    def setUp(self):
        self.state = SimpleNamespace(
            app={"config_dir": "/app", "environment": "production", "hostname": "web.test", "data_path": "/data"},
            runner=mock.Mock(), seed_id="a" * 32, marker=None, lifecycle={}, log=mock.Mock())
        self.state.runner.sh.return_value = CommandResult(0, "0")
        self.server = {"status": "running", "public_net": {"ipv4": {"ip": "192.168.1.2"}}}
        self.version = "vps-sim app " + "a" * 12

    def https(self, state, ip, path, *, put=None):
        self.assertEqual(ip, "192.168.1.2")
        if put is not None:
            return {"exit": 0, "http": "204", "body": ""}
        return {"exit": 0, "http": "200",
                "body": self.current_version if path == "/" else state.marker}

    def test_registered_composable_successful_sequence(self):
        self.assertIs(registry()[lifecycle.NAME], lifecycle)
        self.assertEqual([s.name for s in lifecycle.build().steps[:len(seed_deploy.STEPS)]],
                         [s.name for s in seed_deploy.STEPS])
        Scenario("combined", [Step("app-after-wake", lambda _: None)] +
                 lifecycle.lifecycle_steps("app-after-wake"))
        self.current_version = self.version
        self.state.runner.sh.side_effect = [CommandResult(0, ""), CommandResult(0, ""),
                                            CommandResult(0, ""), CommandResult(0, "0")]
        responses = iter([
            {"organizationId": "org", "environmentId": "env"},
            {"number": "1", "status": "succeeded"},
            {"number": "1", "status": "succeeded"},
            {"number": "2", "status": "waiting_for_build"},
            {"number": "2", "status": "succeeded"},
            {"number": "1", "status": "queued"},
            {"number": "1", "status": "queued"},
            {"number": "1", "status": "succeeded"},
        ])
        with mock.patch.object(seed_deploy, "_owner", side_effect=lambda *a, **k: next(responses)) as api, \
             mock.patch.object(sleep_wake, "_app_server", return_value=self.server), \
             mock.patch.object(sleep_wake, "_app_https", side_effect=self.https), \
             mock.patch.object(lifecycle.time, "sleep"), \
             mock.patch.object(lifecycle.secrets, "token_hex", return_value="stored"):
            baseline = lifecycle.step_baseline(self.state)
            self.current_version = self.version + " v2"
            deployed = lifecycle.step_redeploy(self.state)
            self.current_version = self.version
            restored = lifecycle.step_rollback(self.state)
        self.assertEqual([baseline["deployment"], deployed["deployment"], restored["deployment"]], ["1", "2", "1"])
        self.assertTrue(restored["data_persisted"])
        self.assertNotIn("stored", str(baseline))
        self.state.runner.upload.assert_called_once_with((self.version + " v2\n").encode(), "/app/www/index.html",
                                                         mode="0644")
        dispatch = [c for c in api.call_args_list if c.args[1] == "dispatch"][0]
        self.assertIn("--deployment 1", dispatch.args[2])

    def test_tls_version_and_data_fail_closed(self):
        self.state.marker = "stored"
        self.state.lifecycle = {"first_version": self.version}
        for result in ({"exit": 60, "http": "200", "body": self.version},
                       {"exit": 0, "http": "503", "body": self.version},
                       {"exit": 0, "http": "200", "body": "wrong"}):
            with self.subTest(result=result), mock.patch.object(sleep_wake, "_app_server", return_value=self.server), \
                 mock.patch.object(sleep_wake, "_app_https", return_value=result):
                with self.assertRaises(StepFailed):
                    lifecycle._check_https(self.state, self.version)
        with mock.patch.object(sleep_wake, "_app_server", return_value=self.server), \
             mock.patch.object(sleep_wake, "_app_https", side_effect=[
                 {"exit": 0, "http": "200", "body": self.version},
                 {"exit": 0, "http": "200", "body": "lost"}]):
            with self.assertRaises(StepFailed):
                lifecycle._check_https(self.state, self.version)

    def test_combined_scenario_uses_same_sleep_steps_and_lifecycle_state(self):
        module = registry()["sleep-wake-lifecycle"]
        self.assertIs(module, sleep_wake_lifecycle)
        self.assertIs(module.State, lifecycle.State)
        steps = module.build().steps
        self.assertEqual(steps[:len(sleep_wake.STEPS)], sleep_wake.STEPS)
        self.assertEqual([step.name for step in steps[len(sleep_wake.STEPS):]],
                             ["lifecycle-baseline", "lifecycle-redeploy", "lifecycle-rollback"])
        self.assertEqual(steps[len(sleep_wake.STEPS)].requires, ("app-after-wake",))
        self.assertEqual(lifecycle.STEPS, seed_deploy.STEPS + lifecycle.lifecycle_steps())

    def test_both_waits_report_changes_heartbeats_and_stalls(self):
        for new in (True, False):
            with self.subTest(new=new):
                clock = [0]
                self.state.log.reset_mock()
                self.state.lifecycle = {"environment": "env", "organization": "org"}

                def status(_state, _number):
                    now = clock[0]
                    return {"number": "2" if new else "1",
                            "status": "succeeded" if now >= 440 else ("deploying" if now >= 100 else "queued"),
                            "eventCount": 2 if now >= 40 else 1,
                            "events": [{"createdAt": "t", "level": "info",
                                        "message": "phase canceled" if now >= 40 else "starting"}]}

                self.state.runner.sh.side_effect = lambda *a, **k: CommandResult(
                    0, "0" if clock[0] >= 440 else "")
                with mock.patch.object(lifecycle, "_status", side_effect=status), \
                     mock.patch.object(lifecycle.time, "monotonic", side_effect=lambda: clock[0]), \
                     mock.patch.object(lifecycle.time, "sleep",
                                       side_effect=lambda seconds: clock.__setitem__(0, clock[0] + seconds)):
                    self.assertEqual(lifecycle._wait(self.state, "1", new=new, cli=new), "2" if new else "1")
                messages = [call.args[0] for call in self.state.log.call_args_list]
                phase = "lifecycle-redeploy" if new else "lifecycle-rollback"
                self.assertTrue(any(phase in message and "event t info phase canceled" in message for message in messages))
                self.assertTrue(any(phase in message and "still deploying" in message and
                                    "possible stall" not in message for message in messages))
                self.assertTrue(any(phase in message and "possible stall" in message and
                                    "300s" in message for message in messages))
                progress = self.state.lifecycle[phase + "_progress"]
                self.assertGreaterEqual(progress["stall_notes"], 1)
                self.assertEqual([entry["status"] for entry in progress["timeline"]],
                                 ["queued", "deploying", "succeeded"])

    def test_waiting_for_new_deployment_has_separate_stall_clock(self):
        clock = [0]
        self.state.lifecycle = {"environment": "env", "organization": "org"}

        def status(_state, _number):
            if clock[0] < 360:
                return {"number": "1", "status": "succeeded"}
            return {"number": "2", "status": "succeeded" if clock[0] >= 700 else "queued"}

        self.state.runner.sh.side_effect = lambda *a, **k: CommandResult(
            0, "0" if clock[0] >= 700 else "")
        with mock.patch.object(lifecycle, "_status", side_effect=status), \
             mock.patch.object(lifecycle.time, "monotonic", side_effect=lambda: clock[0]), \
             mock.patch.object(lifecycle.time, "sleep",
                               side_effect=lambda seconds: clock.__setitem__(0, clock[0] + seconds)):
            self.assertEqual(lifecycle._wait(self.state, "1", new=True, cli=True), "2")
        messages = [call.args[0] for call in self.state.log.call_args_list]
        self.assertTrue(any("awaiting new deployment" in message and "possible stall" in message
                            for message in messages))
        self.assertTrue(any("lifecycle-redeploy +" in message and "possible stall" in message and
                            "still queued" in message for message in messages))

    def test_cli_exit_wait_reports_stall(self):
        clock = [0]
        self.state.runner.sh.side_effect = lambda *a, **k: CommandResult(0, "0" if clock[0] >= 310 else "")
        with mock.patch.object(lifecycle.time, "monotonic", side_effect=lambda: clock[0]), \
             mock.patch.object(lifecycle.time, "sleep", side_effect=lambda seconds: clock.__setitem__(0, clock[0] + seconds)):
            lifecycle._wait_cli(self.state, 500)
        messages = [call.args[0] for call in self.state.log.call_args_list]
        self.assertTrue(any("possible stall: waiting for CLI exit for 300s" in message for message in messages))

    def test_bad_dispatch_and_terminal_status_fail(self):
        self.state.lifecycle = {"first_number": "1", "environment": "env", "organization": "org"}
        with mock.patch.object(seed_deploy, "_owner", return_value={"number": "1", "status": "succeeded"}):
            with self.assertRaisesRegex(StepFailed, "did not queue"):
                lifecycle.step_rollback(self.state)
        with mock.patch.object(lifecycle, "_status", return_value={"number": "1", "status": "failed",
                                                                    "failureCode": "artifact_unavailable"}):
            with self.assertRaisesRegex(StepFailed, "artifact_unavailable"):
                lifecycle._wait(self.state, "1")
        with mock.patch.object(lifecycle, "_status", return_value={"number": "2", "status": "succeeded"}):
            with self.assertRaisesRegex(StepFailed, "number changed"):
                lifecycle._wait(self.state, "1")
        with mock.patch.object(lifecycle, "_status", return_value={"number": "1", "status": "mystery"}):
            with self.assertRaisesRegex(StepFailed, "unexpected deployment status"):
                lifecycle._wait(self.state, "1")
        with mock.patch.object(lifecycle.time, "monotonic", side_effect=[0, 1801]):
            with self.assertRaisesRegex(StepFailed, "30 minutes"):
                lifecycle._wait(self.state, "1")

    def test_new_deployment_and_cli_are_required(self):
        self.state.lifecycle = {"environment": "env", "organization": "org"}
        with mock.patch.object(lifecycle, "_status", return_value={"number": "1", "status": "succeeded"}):
            with self.assertRaisesRegex(StepFailed, "without a new deployment"):
                lifecycle._wait(self.state, "1", new=True, cli=True)
        self.state.runner.sh.return_value = CommandResult(0, "2")
        with mock.patch.object(lifecycle, "_status", return_value={"number": "2", "status": "succeeded"}):
            with self.assertRaisesRegex(StepFailed, "CLI exited 2"):
                lifecycle._wait(self.state, "1", new=True, cli=True)


class GuestTests(unittest.TestCase):
    def test_identity_requires_one_matching_application(self):
        client = mock.Mock()
        client.call.side_effect = [
            {"organizations": [{"id": "org"}]},
            [{"slug": "hello", "defaultEnvironmentId": "env"}],
        ]
        args = SimpleNamespace(secret_dir="/owner", api="https://api.test", console="https://test", app="hello")
        with mock.patch("builtins.open", mock.mock_open(read_data="test-token")), \
             mock.patch.object(owner, "Client", return_value=client), mock.patch("builtins.print") as output:
            owner.identity(args)
        self.assertIn('"environmentId": "env"', output.call_args.args[0])

    def test_dispatch_uses_authenticated_product_route(self):
        client = mock.Mock()
        client.call.return_value = {"number": "20261130.1", "status": "queued", "other": "ignored"}
        args = SimpleNamespace(secret_dir="/owner", api="https://api.test", console="https://test",
                               organization="org", deployment="20261130.1")
        with mock.patch("builtins.open", mock.mock_open(read_data="test-token")), \
             mock.patch.object(owner, "Client", return_value=client), mock.patch("builtins.print"):
            owner.dispatch(args)
        client.call.assert_called_once_with("POST", "/api/deployments/20261130.1/dispatch?organizationId=org",
                                            origin=False, token="test-token")


if __name__ == "__main__":
    unittest.main()
