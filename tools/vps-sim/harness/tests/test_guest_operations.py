# SPDX-License-Identifier: MPL-2.0
import contextlib
import io
import json
import os
import stat
import subprocess
import sys
import threading
import unittest
from unittest import mock

from support import FakeHost, scratch_dir
from harness import cli, runs
from harness.checkout import Checkout
from harness.system import Result
from scenarios.framework import Closers, Scenario, Step


def receipt(operation_id, operation="restore", **changes):
    value = {"schema": 1, "operation_id": operation_id, "operation": operation, "state": "completed",
             "outcome": "succeeded", "maintenance": "clear"}
    value.update(changes)
    return value


class GuestOperationTests(unittest.TestCase):
    def setUp(self):
        self.tmp = scratch_dir()
        self.addCleanup(self.tmp.cleanup)
        self.root = os.path.realpath(self.tmp.name)
        os.makedirs(os.path.join(self.root, ".local", "artifacts"))
        self.host = FakeHost({("git", "-C", self.root, "check-ignore"): Result(0),
                              ("git", "-C"): Result(0, self.root + "\n")})
        patcher = mock.patch.object(runs.sockets, "planned_socket_paths", return_value=("", []))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.store = runs.RunStore(self.host, Checkout(self.root))
        self.run = self.store.create({})
        self.id = self.run["run_id"]
        self.path = os.path.join(self.run["run_dir"]["path"], runs.GUEST_JOURNAL)

    def test_intent_precedes_operation_and_every_observation_retains_guard(self):
        operation_id = self.store.record_guest_intent(self.id, "restore")
        self.assertEqual(stat.S_IMODE(os.stat(self.path).st_mode), 0o600)
        for observation in ("returned-success", "failed", "fenced", "timeout", "interrupted", "disconnected"):
            self.store.observe_guest_operation(self.id, operation_id, observation)
            outcome = self.store.teardown(self.id, purge=True)
            self.assertFalse(outcome.ok)
            self.assertIn("unresolved", outcome.failures[0])
            self.assertEqual([], outcome.removed)
        with open(self.path) as source:
            record = json.load(source)
        self.assertEqual(["returned-success", "failed", "fenced", "timeout", "interrupted", "disconnected"],
                         record["observations"])
        self.assertEqual("restore", record["operation"])
        self.assertTrue(os.path.isdir(self.run["lima_home"]["path"]))

    def test_observations_are_allowlisted_and_never_clear_the_guard(self):
        operation_id = self.store.record_guest_intent(self.id, "backup")
        for value in ("arbitrary secret input", "completed", "maintenance_idle"):
            with self.subTest(value=value), self.assertRaises(runs.RunError):
                self.store.observe_guest_operation(self.id, operation_id, value)
        self.store.observe_guest_operation(self.id, operation_id, "returned-success")
        self.assertFalse(hasattr(self.store, "clear_guest_operation"))
        self.assertFalse(self.store.teardown(self.id).ok)

    def test_interrupted_write_leaves_guard_even_when_intent_creation_raises(self):
        with mock.patch.object(runs.os, "fsync", side_effect=OSError("interrupted")):
            with self.assertRaisesRegex(runs.RunError, "retain the run"):
                self.store.record_guest_intent(self.id, "restore")
        self.assertTrue(os.path.lexists(self.path))
        self.assertFalse(self.store.teardown(self.id).ok)

    def test_corrupt_unowned_or_symlink_journal_never_allows_cleanup(self):
        for kind in ("corrupt", "unprotected", "symlink"):
            with self.subTest(kind=kind):
                if os.path.lexists(self.path):
                    os.unlink(self.path)
                if kind == "symlink":
                    os.symlink(self.store.manifest_path(self.id), self.path)
                else:
                    with open(self.path, "w") as target:
                        target.write("{")
                    os.chmod(self.path, 0o644 if kind == "unprotected" else 0o600)
                self.assertFalse(self.store.teardown(self.id, purge=True).ok)
                with self.assertRaises(runs.RunError):
                    self.store.observe_guest_operation(self.id, "a" * 32, "returned-success")
                self.assertTrue(os.path.lexists(self.path))

    def test_unowned_journal_and_unprotected_lock_fail_closed(self):
        operation_id = self.store.record_guest_intent(self.id, "backup")
        journal_stat = os.stat(self.path)
        original_fstat = os.fstat

        def fake_fstat(fd):
            info = original_fstat(fd)
            if (info.st_dev, info.st_ino) == (journal_stat.st_dev, journal_stat.st_ino):
                values = list(info)
                values[4] = os.getuid() + 1
                return os.stat_result(values)
            return info

        with mock.patch.object(runs.os, "fstat", side_effect=fake_fstat), self.assertRaises(runs.RunError):
            self.store.observe_guest_operation(self.id, operation_id, "returned-success")
        lock = os.path.join(self.run["run_dir"]["path"], runs.GUEST_LOCK)
        os.chmod(lock, 0o644)
        self.assertFalse(self.store.teardown(self.id).ok)

    def test_mismatched_run_or_operation_never_replaces_intent(self):
        operation_id = self.store.record_guest_intent(self.id, "backup")
        with open(self.path, "rb") as source:
            before = source.read()
        with self.assertRaises(runs.RunError):
            self.store.observe_guest_operation(self.id, "f" * 32, "returned-success")
        with self.assertRaises(runs.RunError):
            self.store.record_guest_intent(self.id, "restore")
        with open(self.path, "rb") as source:
            self.assertEqual(before, source.read())
        self.assertNotEqual(operation_id, "f" * 32)

    def test_malformed_observation_is_rejected_without_clearing_guard(self):
        operation_id = self.store.record_guest_intent(self.id, "backup")
        with open(self.path, "w") as target:
            json.dump({"schema": 1, "run_id": self.id, "operation_id": operation_id,
                       "operation": "backup", "observations": [{}]}, target)
        with self.assertRaises(runs.RunError):
            self.store.observe_guest_operation(self.id, operation_id, "returned-success")
        self.assertFalse(self.store.teardown(self.id).ok)

    def test_concurrent_intents_and_cleanup_are_serialized(self):
        other = runs.RunStore(self.host, Checkout(self.root))
        with self.store.cleanup_guard(self.id):
            with self.assertRaisesRegex(runs.RunError, "in progress"):
                other.record_guest_intent(self.id, "backup")
        barrier = threading.Barrier(2)
        results = []

        def reserve(store):
            barrier.wait()
            try:
                results.append(store.record_guest_intent(self.id, "backup"))
            except runs.RunError:
                results.append(None)

        threads = [threading.Thread(target=reserve, args=(store,)) for store in (self.store, other)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        self.assertEqual(1, sum(result is not None for result in results))
        self.assertFalse(other.teardown(self.id).ok)

    def test_manifest_updates_from_independent_processes_never_drop_records(self):
        source = """
import sys
sys.path.insert(0, sys.argv[1])
from harness.runs import RunStore
from harness.checkout import Checkout
from harness.system import Host
store = RunStore(Host(), Checkout(sys.argv[2]))
snapshot = store.load(sys.argv[3])
for i in range(20):
    store.record(snapshot, {"kind": "guest-endpoint", "instance": "r",
                            "role": sys.argv[4] + str(i), "url": "http://192.168.1.1:1234/"})
"""
        tools = os.path.abspath(os.path.join(os.path.dirname(__file__), "../.."))
        children = [subprocess.Popen([sys.executable, "-B", "-c", source, tools, self.root, self.id, prefix],
                                     stdout=subprocess.PIPE, stderr=subprocess.PIPE)
                    for prefix in ("a", "b")]
        for child in children:
            output, error = child.communicate(timeout=30)
            self.assertEqual(0, child.returncode, (output, error))
        current = self.store.load(self.id)
        endpoints = [entry for entry in current["resources"] if entry["kind"] == "guest-endpoint"]
        self.assertEqual(40, len(endpoints))
        self.assertEqual({prefix + str(i) for prefix in ("a", "b") for i in range(20)},
                         {entry["role"] for entry in endpoints})

    def test_record_reloads_stale_snapshot_and_rejects_duplicate_or_down_run(self):
        stale = self.store.load(self.id)
        another = self.store.load(self.id)
        one = {"kind": "guest-endpoint", "instance": "r", "role": "first", "url": "http://192.168.1.1:1234/"}
        two = one | {"role": "second"}
        self.store.record(stale, one)
        self.store.record(another, two)
        self.assertEqual(["first", "second"], [item["role"] for item in self.store.load(self.id)["resources"]
                                                if item["kind"] == "guest-endpoint"])
        with self.assertRaisesRegex(runs.RunError, "already recorded"):
            self.store.record(stale, one)
        self.assertFalse(hasattr(self.store, "save"))
        # An empty separate run can be torn down; a stale writer cannot resurrect it.
        empty = self.store.create({})
        snapshot = self.store.load(empty["run_id"])
        self.assertTrue(self.store.teardown(empty["run_id"]).ok)
        with self.assertRaises(runs.RunError):
            self.store.record(snapshot, one)

    def test_record_does_not_persist_stale_resource_state_mutations(self):
        self.store.record(self.run, {"kind": "lima-instance", "name": "r"})
        stale = self.store.load(self.id)
        stale["resources"][-1]["state"] = "removed"
        self.store.record(stale, {"kind": "lima-network", "name": "n"})
        current = self.store.load(self.id)
        self.assertEqual("present", next(resource["state"] for resource in current["resources"]
                                          if resource["kind"] == "lima-instance"))
        self.assertEqual("present", next(resource["state"] for resource in current["resources"]
                                          if resource["kind"] == "lima-network"))

    def test_guest_lock_cannot_be_taken_under_manifest_lock(self):
        with self.store._manifest_lock(self.id):
            with self.assertRaisesRegex(runs.RunError, "must precede"):
                with self.store._guest_lock(self.id):
                    self.fail("inverted lock ordering was accepted")

    def test_record_waits_for_teardown_and_cannot_resurrect_run(self):
        other = runs.RunStore(self.host, Checkout(self.root))
        entered, release, finished = threading.Event(), threading.Event(), threading.Event()
        outcomes = []
        original_remove = self.store._remove

        def delayed_remove(*args):
            entered.set()
            if not release.wait(5):
                raise runs.RunError("test timed out")
            return original_remove(*args)

        def tear_down():
            outcomes.append(self.store.teardown(self.id))

        def record():
            try:
                other.record(self.run, {"kind": "guest-endpoint", "instance": "r", "role": "relay",
                                        "url": "http://192.168.1.1:1234/"})
            except runs.RunError as error:
                outcomes.append(error)
            finally:
                finished.set()

        with mock.patch.object(self.store, "_remove", side_effect=delayed_remove):
            teardown = threading.Thread(target=tear_down)
            teardown.start()
            self.assertTrue(entered.wait(5))
            writer = threading.Thread(target=record)
            writer.start()
            try:
                self.assertFalse(finished.wait(0.1))
            finally:
                release.set()
                teardown.join(5)
                writer.join(5)
        self.assertFalse(teardown.is_alive())
        self.assertFalse(writer.is_alive())
        self.assertTrue(any(isinstance(value, runs.TeardownResult) and value.ok for value in outcomes))
        self.assertTrue(any(isinstance(value, runs.RunError) for value in outcomes))
        self.assertEqual("down", self.store.load(self.id)["state"])

    def test_cleanup_can_complete_when_no_guest_intent_exists(self):
        result = self.store.teardown(self.id, purge=True)
        self.assertTrue(result.ok, result.failures)
        self.assertFalse(os.path.exists(self.run["run_dir"]["path"]))

    def test_scenario_interrupt_keeps_all_closers_and_blocks_automatic_teardown(self):
        store, events = self.store, []

        class Module:
            @staticmethod
            def build():
                def start(state):
                    store.record_guest_intent(state.context.run_id, "restore")
                    raise KeyboardInterrupt()
                return Scenario("guard-test", [Step("guarded", start)])

            class State:
                def __init__(self, *, context, **_kwargs):
                    self.context = context
                    self.closers = Closers()
                    self.closers.add("emulator", lambda: events.append("emulator"))
                    self.closers.add("forward", lambda: events.append("forward"))
                    self.closers.add("dns", lambda: events.append("dns"), guest=True)

        args = mock.Mock(checkout=self.root, source=self.root, runner_cli=None, until=None,
                         scenario="guard-test", keep=False)
        report = mock.Mock(failed=False, facts={})
        with mock.patch.object(cli.doctor, "run_doctor", return_value=report), \
                mock.patch.object(cli, "_store", return_value=store), \
                mock.patch.object(store, "create", return_value=self.run), \
                contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaises(KeyboardInterrupt):
                cli._run_scenario(self.host, args, Module)
        self.assertEqual([], events)
        self.assertTrue(os.path.lexists(self.path))
        self.assertTrue(os.path.isdir(self.run["lima_home"]["path"]))
        self.assertFalse(store.teardown(self.id).ok)

    def test_up_supervisor_preserves_collaborators_when_guard_is_present(self):
        self.store.record_guest_intent(self.id, "restore")
        context = mock.Mock()
        runner, dns, emulator = mock.Mock(), mock.Mock(), mock.Mock(url="http://127.0.0.1:1234/v1/")
        stop = mock.Mock()
        with mock.patch.object(cli, "_context", return_value=context), \
                mock.patch.object(components := cli.components, "create_driver", return_value=mock.Mock()), \
                mock.patch.object(components, "start_emulator", return_value=emulator), \
                mock.patch.object(components, "start_runner", return_value=runner), \
                mock.patch.object(components, "start_dns_acme", return_value=dns), \
                mock.patch.object(cli.threading, "Event", return_value=stop), \
                mock.patch.object(cli.signal, "signal"), \
                mock.patch.object(self.store, "process_fingerprint", return_value="fixture"):
            with self.assertRaisesRegex(runs.RunError, "unresolved"):
                cli._supervise(self.store, self.run, lambda _: None, mock.Mock(runner_cli="/fixture"))
        dns.close.assert_not_called()
        runner.close.assert_not_called()
        emulator.close.assert_not_called()


class GuardedGuestOperationTests(unittest.TestCase):
    setUp = GuestOperationTests.setUp

    def context(self):
        return cli._context(self.store, self.run, lambda _: None)

    def journal(self):
        with open(self.path) as source:
            return json.load(source)

    def assert_retained(self, observation):
        self.assertTrue(os.path.lexists(self.path))
        self.assertEqual(observation, self.journal()["observations"][-1])
        outcome = self.store.teardown(self.id, purge=True)
        self.assertFalse(outcome.ok)
        self.assertIn("unresolved", outcome.failures[0])
        self.assertTrue(os.path.isdir(self.run["lima_home"]["path"]))

    def test_guard_is_durable_before_remote_execution_starts(self):
        seen = []
        with runs.guest_operation(self.context(), "restore") as op:
            seen.append(self.journal())
            self.assertFalse(self.store.teardown(self.id).ok)
            op.confirm(receipt(op.operation_id))
        self.assertEqual([op.operation_id], [record["operation_id"] for record in seen])
        self.assertEqual("restore", seen[0]["operation"])

    def test_definite_safe_completion_clears_guard_and_archives_receipt(self):
        with runs.guest_operation(self.context(), "backup") as op:
            op.confirm(receipt(op.operation_id, "backup"))
        self.assertFalse(os.path.lexists(self.path))
        archived = os.path.join(self.run["run_dir"]["path"], runs.GUEST_ARCHIVE, op.operation_id + ".json")
        with open(archived) as source:
            self.assertEqual("completed", json.load(source)["resolution"]["how"])
        self.assertEqual(0o600, stat.S_IMODE(os.stat(archived).st_mode))
        self.assertTrue(self.store.teardown(self.id, purge=True).ok)

    def test_timeout_interrupt_disconnect_and_failure_retain_the_guard(self):
        cases = ((TimeoutError(), "timeout"), (subprocess.TimeoutExpired("ssh", 5), "timeout"),
                 (KeyboardInterrupt(), "interrupted"), (ConnectionResetError(), "disconnected"),
                 (EOFError(), "disconnected"), (RuntimeError("exit 1"), "failed"))
        for error, observation in cases:
            with self.subTest(error=type(error).__name__):
                if os.path.lexists(self.path):
                    os.unlink(self.path)
                with self.assertRaises(type(error)):
                    with runs.guest_operation(self.context(), "restore"):
                        raise error
                self.assert_retained(observation)

    def test_safe_receipt_followed_by_an_error_still_retains_the_guard(self):
        with self.assertRaises(ConnectionError):
            with runs.guest_operation(self.context(), "restore") as op:
                op.confirm(receipt(op.operation_id))
                raise ConnectionError()
        self.assert_retained("disconnected")

    def test_ambiguous_return_without_receipt_retains_the_guard(self):
        with self.assertRaisesRegex(runs.GuestOperationUnresolved, "without a verified"):
            with runs.guest_operation(self.context(), "restore"):
                pass
        self.assert_retained("unconfirmed")

    def test_failed_fenced_running_or_foreign_receipts_retain_the_guard(self):
        cases = (({"outcome": "failed"}, "failed"), ({"maintenance": "fenced"}, "fenced"),
                 ({"outcome": "failed", "maintenance": "fenced"}, "fenced"),
                 ({"state": "running"}, "receipt-rejected"), ({"operation_id": "f" * 32}, "receipt-rejected"),
                 ({"operation": "backup"}, "receipt-rejected"), ({"extra": "x"}, "receipt-rejected"))
        for changes, observation in cases:
            with self.subTest(changes=changes):
                if os.path.lexists(self.path):
                    os.unlink(self.path)
                with self.assertRaises(runs.GuestOperationUnresolved):
                    with runs.guest_operation(self.context(), "restore") as op:
                        op.confirm(dict(receipt(op.operation_id), **changes))
                self.assert_retained(observation)

    def test_guarded_operation_requires_a_harness_run_context(self):
        for context in (mock.Mock(), cli._context(self.store, self.run, lambda _: None).record.manifest):
            with self.assertRaisesRegex(runs.RunError, "harness-owned"):
                runs.guest_operation(context, "restore")
        with self.assertRaisesRegex(runs.RunError, "unsupported"):
            with runs.guest_operation(self.context(), "rm -rf /"):
                self.fail("unsupported operation ran")
        self.assertFalse(os.path.lexists(self.path))

    def test_concurrent_operation_and_teardown_are_refused_while_one_is_active(self):
        other = runs.RunStore(self.host, Checkout(self.root))
        with self.assertRaises(KeyboardInterrupt):
            with runs.guest_operation(self.context(), "restore") as op:
                with self.assertRaisesRegex(runs.RunError, "already exists"):
                    with other.guest_operation(self.id, "backup"):
                        self.fail("second guarded operation started")
                self.assertFalse(other.teardown(self.id).ok)
                raise KeyboardInterrupt()
        self.assertEqual(op.operation_id, self.journal()["operation_id"])
        self.assert_retained("interrupted")

    def test_reconciliation_requires_a_safe_receipt_for_the_exact_operation(self):
        with self.assertRaises(TimeoutError):
            with runs.guest_operation(self.context(), "restore") as op:
                raise TimeoutError()
        for bad in (receipt("f" * 32), receipt(op.operation_id, state="running"),
                    receipt(op.operation_id, maintenance="fenced"), receipt(op.operation_id, outcome="failed")):
            with self.subTest(receipt=bad), self.assertRaises(runs.RunError):
                self.store.reconcile_guest_operation(self.id, op.operation_id, bad)
            self.assertTrue(os.path.lexists(self.path))
        with self.assertRaises(runs.RunError):
            self.store.reconcile_guest_operation(self.id, "f" * 32, receipt("f" * 32))
        with self.assertRaises(runs.RunError):
            self.store.reconcile_guest_operation(self.id, op.operation_id,
                                                 receipt(op.operation_id, maintenance="fenced"), accept_failed=True)
        self.assertFalse(self.store.teardown(self.id).ok)
        self.store.reconcile_guest_operation(self.id, op.operation_id, receipt(op.operation_id, outcome="failed"),
                                             accept_failed=True)
        self.assertFalse(os.path.lexists(self.path))
        self.assertTrue(self.store.teardown(self.id, purge=True).ok)

    def held_restore(self):
        with runs.guest_operation(self.context(), "restore") as op:
            op.hold_fenced(receipt(op.operation_id, maintenance="fenced"))
        return op.operation_id

    def test_fenced_restore_is_held_until_its_restore_confirm_receipt_is_clear(self):
        restore = self.held_restore()
        self.assertEqual(self.journal()["fenced_receipt"], receipt(restore, maintenance="fenced"))
        self.assertFalse(self.store.teardown(self.id).ok)
        code, output = self.run_cli("guest-status", "--run-id", self.id)
        self.assertEqual(cli.EXIT_TEARDOWN, code)
        self.assertIn("fenced restore awaiting restore-confirm", output)
        for operation, follows in (("backup", None), ("restore-confirm", None), ("restore", restore),
                                   ("restore-confirm", "f" * 32)):
            with self.subTest(operation=operation, follows=follows), self.assertRaises(runs.RunError):
                with runs.guest_operation(self.context(), operation, follows=follows):
                    self.fail("ran without continuing the held restore")
        self.assertEqual(restore, self.journal()["operation_id"])
        with runs.guest_operation(self.context(), "restore-confirm", follows=restore) as op:
            journal = self.journal()
            self.assertEqual(("restore-confirm", restore), (journal["operation"], journal["follows"]["operation_id"]))
            self.assertFalse(self.store.teardown(self.id).ok)
            op.confirm(receipt(op.operation_id, "restore-confirm"))
        self.assertFalse(os.path.lexists(self.path))
        archive = os.path.join(self.run["run_dir"]["path"], runs.GUEST_ARCHIVE)
        with open(os.path.join(archive, restore + ".json")) as source:
            self.assertEqual("fenced-continued", json.load(source)["resolution"]["how"])
        self.assertTrue(self.store.teardown(self.id, purge=True).ok)

    def test_only_a_successful_fenced_restore_receipt_can_be_held(self):
        cases = (("restore", {}), ("restore", {"outcome": "failed", "maintenance": "fenced"}),
                 ("restore", {"operation_id": "f" * 32, "maintenance": "fenced"}), ("backup", {"maintenance": "fenced"}))
        for operation, changes in cases:
            with self.subTest(operation=operation, changes=changes):
                if os.path.lexists(self.path):
                    os.unlink(self.path)
                with self.assertRaises(runs.GuestOperationUnresolved):
                    with runs.guest_operation(self.context(), operation) as op:
                        op.hold_fenced(dict(receipt(op.operation_id, operation), **changes))
                self.assertNotIn("fenced_receipt", self.journal())
                self.assertFalse(self.store.teardown(self.id).ok)

    def test_failed_restore_confirm_and_tampered_hold_keep_the_guard(self):
        restore = self.held_restore()
        with self.assertRaises(runs.GuestOperationUnresolved):
            with runs.guest_operation(self.context(), "restore-confirm", follows=restore) as op:
                op.confirm(receipt(op.operation_id, "restore-confirm", outcome="failed", maintenance="fenced"))
        self.assert_retained("fenced")
        with self.assertRaises(runs.RunError):  # continued exactly once
            self.store.record_guest_intent(self.id, "restore-confirm", follows=restore)
        os.unlink(self.path)
        restore = self.held_restore()
        record = self.journal()
        record["fenced_receipt"]["maintenance"] = "clear"
        runs._write_private(self.path, json.dumps(record))
        with self.assertRaisesRegex(runs.RunError, "invalid"):
            self.store.record_guest_intent(self.id, "restore-confirm", follows=restore)
        self.assertFalse(self.store.teardown(self.id).ok)

    def test_held_restore_reconciles_only_with_a_clear_restore_confirm_receipt(self):
        restore = self.held_restore()
        for bad in (receipt(restore), receipt(restore, "restore-confirm", maintenance="fenced"),
                    receipt("f" * 32, "restore-confirm")):
            with self.subTest(receipt=bad), self.assertRaises(runs.RunError):
                self.store.reconcile_guest_operation(self.id, restore, bad)
        self.assertTrue(os.path.lexists(self.path))
        self.store.reconcile_guest_operation(self.id, restore, receipt(restore, "restore-confirm"))
        self.assertFalse(os.path.lexists(self.path))

    def test_interrupted_restore_reconciles_with_a_clear_restore_confirm_receipt(self):
        with self.assertRaises(KeyboardInterrupt):
            with runs.guest_operation(self.context(), "restore") as op:
                raise KeyboardInterrupt()
        restore = op.operation_id
        for bad in (receipt(restore, maintenance="fenced"),
                    receipt(restore, "restore-confirm", maintenance="fenced"),
                    receipt("f" * 32, "restore-confirm")):
            with self.subTest(receipt=bad), self.assertRaises(runs.RunError):
                self.store.reconcile_guest_operation(self.id, restore, bad)
        self.assertTrue(os.path.lexists(self.path))
        self.store.reconcile_guest_operation(self.id, restore, receipt(restore, "restore-confirm"))
        self.assertFalse(os.path.lexists(self.path))

    def held_transfer(self):
        with runs.guest_operation(self.context(), "transfer") as op:
            op.hold_fenced(receipt(op.operation_id, "transfer", maintenance="fenced"))
        return op.operation_id

    def test_held_transfer_continues_only_into_a_restore_then_its_restore_confirm(self):
        transfer = self.held_transfer()
        code, output = self.run_cli("guest-status", "--run-id", self.id)
        self.assertIn("fenced transfer awaiting release", output)
        for operation, follows in (("restore-confirm", transfer), ("restore", None), ("upgrade", None)):
            with self.subTest(operation=operation, follows=follows), self.assertRaises(runs.RunError):
                with runs.guest_operation(self.context(), operation, follows=follows):
                    self.fail("ran without continuing the held transfer")
        with runs.guest_operation(self.context(), "restore", follows=transfer) as op:
            op.hold_fenced(receipt(op.operation_id, maintenance="fenced"))
        restore = op.operation_id
        self.assertEqual(("transfer", transfer), (self.journal()["follows"]["operation"],
                                                  self.journal()["follows"]["operation_id"]))
        code, output = self.run_cli("guest-status", "--run-id", self.id)
        self.assertIn("continues held transfer " + transfer, output)
        self.assertIn("fenced restore awaiting restore-confirm", output)
        self.assertFalse(self.store.teardown(self.id).ok)
        with runs.guest_operation(self.context(), "restore-confirm", follows=restore) as op:
            op.confirm(receipt(op.operation_id, "restore-confirm"))
        self.assertFalse(os.path.lexists(self.path))

    def test_held_transfer_reconciles_only_with_a_clear_release_receipt(self):
        transfer = self.held_transfer()
        for bad in (receipt(transfer, "transfer"), receipt(transfer, "release", maintenance="fenced"),
                    receipt(transfer, "restore-confirm")):
            with self.subTest(receipt=bad), self.assertRaises(runs.RunError):
                self.store.reconcile_guest_operation(self.id, transfer, bad)
        self.store.reconcile_guest_operation(self.id, transfer, receipt(transfer, "release"))
        self.assertFalse(os.path.lexists(self.path))

    def test_upgrade_clears_only_with_a_clear_receipt_and_cannot_be_held(self):
        with self.assertRaises(runs.GuestOperationUnresolved):
            with runs.guest_operation(self.context(), "upgrade") as op:
                op.hold_fenced(receipt(op.operation_id, "upgrade", maintenance="fenced"))
        self.assertNotIn("fenced_receipt", self.journal())
        self.assertFalse(self.store.teardown(self.id).ok)
        os.unlink(self.path)
        with runs.guest_operation(self.context(), "upgrade") as op:
            op.confirm(receipt(op.operation_id, "upgrade"))
        self.assertFalse(os.path.lexists(self.path))

    def test_failed_fenced_upgrade_reconciles_from_its_rollback_only_with_accept_failed(self):
        with self.assertRaises(runs.GuestOperationUnresolved):
            with runs.guest_operation(self.context(), "upgrade") as op:
                op.confirm(receipt(op.operation_id, "upgrade", outcome="failed", maintenance="fenced"))
        upgrade = op.operation_id
        for bad, accept in ((receipt(upgrade, "restore-confirm"), False),
                            (receipt(upgrade, "restore-confirm", maintenance="fenced"), True),
                            (receipt(upgrade, "restore", maintenance="fenced"), True),
                            (receipt(upgrade, "release"), True), (receipt("f" * 32, "restore-confirm"), True)):
            with self.subTest(receipt=bad, accept=accept), self.assertRaises(runs.RunError):
                self.store.reconcile_guest_operation(self.id, upgrade, bad, accept_failed=accept)
        self.assertFalse(self.store.teardown(self.id).ok)
        self.store.reconcile_guest_operation(self.id, upgrade, receipt(upgrade, "restore-confirm"), accept_failed=True)
        self.assertFalse(os.path.lexists(self.path))

    def run_cli(self, *argv):
        out, err = io.StringIO(), io.StringIO()
        with mock.patch.object(cli, "_store", return_value=self.store), \
                contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = cli.main(list(argv), host=self.host)
        return code, out.getvalue() + err.getvalue()

    def test_manual_status_down_and_reconcile_commands_fail_closed(self):
        with self.assertRaises(ConnectionResetError):
            with runs.guest_operation(self.context(), "restore") as op:
                raise ConnectionResetError()
        code, output = self.run_cli("guest-status", "--run-id", self.id)
        self.assertEqual(cli.EXIT_TEARDOWN, code)
        self.assertIn(op.operation_id, output)
        self.assertIn("disconnected", output)
        code, output = self.run_cli("down", "--run-id", self.id, "--purge")
        self.assertEqual(cli.EXIT_TEARDOWN, code)
        self.assertIn("unresolved", output)
        path = os.path.join(self.run["run_dir"]["path"], "receipt.json")
        with open(path, "w") as target:
            json.dump(receipt(op.operation_id), target)
        os.chmod(path, 0o644)
        code, output = self.run_cli("guest-reconcile", "--run-id", self.id, "--operation-id", op.operation_id,
                                    "--receipt", path)
        self.assertEqual(cli.EXIT_FAILED, code)
        self.assertIn("private", output)
        self.assertTrue(os.path.lexists(self.path))
        os.chmod(path, 0o600)
        code, output = self.run_cli("guest-reconcile", "--run-id", self.id, "--operation-id", op.operation_id,
                                    "--receipt", path)
        self.assertEqual(cli.EXIT_OK, code, output)
        self.assertFalse(os.path.lexists(self.path))
        self.assertEqual((cli.EXIT_OK, "run {}: no unresolved guest operation\n".format(self.id)),
                         self.run_cli("guest-status", "--run-id", self.id))
        self.assertEqual(cli.EXIT_OK, self.run_cli("down", "--run-id", self.id)[0])

    def test_scenario_timeout_keeps_collaborators_and_skips_automatic_teardown(self):
        store, events = self.store, []

        class Module:
            @staticmethod
            def build():
                def restore(state):
                    with runs.guest_operation(state.context, "restore"):
                        events.append("remote-start")
                        raise TimeoutError("ssh timed out")
                return Scenario("guard-test", [Step("restore", restore)])

            class State:
                def __init__(self, *, context, **_kwargs):
                    self.context = context
                    self.closers = Closers()
                    for name in ("emulator", "forward", "relay"):
                        self.closers.add(name, lambda name=name: events.append(name))

        args = mock.Mock(checkout=self.root, source=self.root, runner_cli=None, until=None,
                         scenario="guard-test", keep=False)
        report = mock.Mock(failed=False, facts={})
        with mock.patch.object(cli.doctor, "run_doctor", return_value=report), \
                mock.patch.object(cli, "_store", return_value=store), \
                mock.patch.object(store, "create", return_value=self.run), \
                contextlib.redirect_stdout(io.StringIO()):
            code = cli._run_scenario(self.host, args, Module)
        self.assertEqual(cli.EXIT_TEARDOWN, code)
        self.assertEqual(["remote-start"], events)
        self.assert_retained("timeout")
