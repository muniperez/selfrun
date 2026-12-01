# SPDX-License-Identifier: MPL-2.0
import threading
import unittest
from unittest import mock

from scenarios import framework


class HeartbeatTests(unittest.TestCase):
    def setUp(self):
        self.messages = []
        self.heartbeat_seen = threading.Event()
        self.workers = []
        original = framework._StepHeartbeat
        workers = self.workers

        class TrackingHeartbeat(original):
            def __init__(self, *args):
                super().__init__(*args)
                workers.append(self._thread)

        self.interval = mock.patch.object(framework, "_HEARTBEAT_INTERVAL", 0.01)
        self.heartbeat = mock.patch.object(framework, "_StepHeartbeat", TrackingHeartbeat)
        self.interval.start()
        self.heartbeat.start()
        self.addCleanup(self.interval.stop)
        self.addCleanup(self.heartbeat.stop)

    def log(self, message):
        self.messages.append(message)
        if ": still running after " in message:
            self.heartbeat_seen.set()

    def run_step(self, action, name="example"):
        return framework.run_scenario(framework.Scenario("test", [framework.Step(name, action)]),
                                      None, log=self.log)

    def assert_stopped(self):
        self.assertTrue(self.workers)
        self.assertTrue(all(not worker.is_alive() for worker in self.workers))
        messages = list(self.messages)
        self.heartbeat_seen.clear()
        self.assertFalse(self.heartbeat_seen.wait(0.03))
        self.assertEqual(self.messages, messages)

    def wait_for_heartbeat(self, _state):
        if not self.heartbeat_seen.wait(2):
            raise AssertionError("heartbeat was not emitted")

    def test_short_step_has_no_heartbeat(self):
        result = self.run_step(lambda _: {"ok": True})
        self.assertEqual(result.status, framework.PASSED)
        self.assertEqual(len(self.messages), 2)
        self.assert_stopped()

    def test_long_step_reports_sanitized_progress_and_stops_before_result(self):
        result = self.run_step(self.wait_for_heartbeat, "token=secret\nexample")
        self.assertEqual(result.status, framework.PASSED)
        progress = [message for message in self.messages if ": still running after " in message]
        self.assertTrue(progress)
        for message in progress:
            self.assertRegex(message, r"^step token=\[REDACTED\] example: still running after \d+s$")
        self.assertIn(": passed in ", self.messages[-1])
        self.assert_stopped()

    def test_failure_and_interruption_stop_worker(self):
        for error in (RuntimeError("failure"), framework.Blocked(["#541"]), KeyboardInterrupt()):
            with self.subTest(error=type(error).__name__):
                self.heartbeat_seen.clear()
                self.messages.clear()

                def action(state):
                    self.wait_for_heartbeat(state)
                    raise error

                if isinstance(error, KeyboardInterrupt):
                    with self.assertRaises(KeyboardInterrupt):
                        self.run_step(action)
                else:
                    expected = framework.BLOCKED if isinstance(error, framework.Blocked) else framework.FAILED
                    self.assertEqual(self.run_step(action).status, expected)
                self.assert_stopped()

    def test_interruption_after_thread_start_stops_worker(self):
        ran_step = threading.Event()
        original_start = threading.Thread.start

        def interrupted_start(thread):
            original_start(thread)
            raise KeyboardInterrupt()

        with mock.patch.object(threading.Thread, "start", interrupted_start):
            with self.assertRaises(KeyboardInterrupt):
                self.run_step(lambda _: ran_step.set())
        self.assertFalse(ran_step.is_set())
        self.assert_stopped()

    def test_start_failure_preserves_original_exception(self):
        with mock.patch.object(threading.Thread, "start", side_effect=RuntimeError("cannot start")):
            result = self.run_step(lambda _: self.fail("step should not run"))
        self.assertEqual(result.status, framework.FAILED)
        self.assertEqual(result.records[0].detail, "cannot start")
        self.assert_stopped()

    def test_completion_waits_for_in_flight_log(self):
        logging = threading.Event()
        release_log = threading.Event()
        step_returned = threading.Event()
        completed = threading.Event()

        def log(message):
            if ": still running after " in message:
                logging.set()
                release_log.wait(2)
            self.messages.append(message)

        def action(_):
            self.assertTrue(logging.wait(2))
            step_returned.set()

        def run():
            try:
                framework.run_scenario(framework.Scenario("test", [framework.Step("example", action)]),
                                       None, log=log)
            finally:
                completed.set()

        runner = threading.Thread(target=run)
        runner.start()
        try:
            self.assertTrue(step_returned.wait(2))
            self.assertFalse(completed.wait(0.03))
        finally:
            release_log.set()
            runner.join(2)
        self.assertFalse(runner.is_alive())
        self.assertTrue(completed.is_set())
        self.assertIn(": passed in ", self.messages[-1])
        self.assert_stopped()

    def test_long_step_repeats_heartbeats(self):
        twice = threading.Event()
        progress = []

        def log(message):
            if ": still running after " in message:
                progress.append(message)
                if len(progress) >= 2:
                    twice.set()
            self.messages.append(message)

        def action(_):
            self.assertTrue(twice.wait(2))

        result = framework.run_scenario(framework.Scenario("test", [framework.Step("example", action)]),
                                        None, log=log)
        self.assertEqual(result.status, framework.PASSED)
        self.assertGreaterEqual(len(progress), 2)
        self.assert_stopped()

    def test_heartbeat_logging_failure_does_not_fail_step(self):
        seen = threading.Event()

        def log(message):
            if ": still running after " in message:
                seen.set()
                raise OSError("log unavailable")
            self.messages.append(message)

        def action(_):
            self.assertTrue(seen.wait(2))

        result = framework.run_scenario(framework.Scenario("test", [framework.Step("example", action)]),
                                        None, log=log)
        self.assertEqual(result.status, framework.PASSED)
        self.assert_stopped()


if __name__ == "__main__":
    unittest.main()
