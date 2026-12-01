# SPDX-License-Identifier: MPL-2.0
import fcntl
import json
import os
import plistlib
import stat
import unittest
from unittest import mock

from support import FakeHost, scratch_dir
from harness import runs
from harness.checkout import Checkout
from harness.system import Result

LIMACTL = "/opt/homebrew/bin/limactl"
FACTS = {"limactl": LIMACTL, "openssl_dir": "/opt/homebrew/opt/openssl@3/bin", "python": "/py"}


class FakeLima:
    """Per-LIMA_HOME instance/network state so cross-run deletion is observable."""

    def __init__(self):
        self.instances = {}
        self.networks = {}

    def handle(self, argv, env):
        home = env["LIMA_HOME"]
        args = list(argv[2:])
        instances = self.instances.setdefault(home, set())
        networks = self.networks.setdefault(home, set())
        if args == ["list", "--quiet"]:
            return Result(0, "".join(n + "\n" for n in sorted(instances)))
        if args == ["network", "list", "--json"]:
            return Result(0, "".join(json.dumps({"name": n}) + "\n" for n in sorted(networks | {"user-v2"})))
        if args[:2] == ["delete", "--force"]:
            instances.discard(args[2])
            return Result(0)
        if args[:3] == ["network", "delete", "--force"]:
            networks.discard(args[3])
            return Result(0)
        return Result(1)


class RunStoreTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.root = os.path.realpath(self._tmp.name)
        os.makedirs(os.path.join(self.root, ".local", "artifacts"))
        self.lima = FakeLima()
        self.host = FakeHost({("git", "-C", self.root, "check-ignore"): Result(0),
                              (LIMACTL, "--tty=false"): self.lima.handle})
        patcher = mock.patch.object(runs.sockets, "planned_socket_paths", return_value=("", []))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.store = runs.RunStore(self.host, Checkout(self.root))

    def tearDown(self):
        self._tmp.cleanup()

    def driver_state(self, run, instance="n1234", phase="running", exists=True):
        home = run["lima_home"]["path"]
        owner_id = "1" * 32
        os.mkdir(os.path.join(home, ".s"), 0o700)
        path = os.path.join(home, ".owner.json")
        with open(path, "w") as handle:
            json.dump({"version": 1, "run_id": owner_id, "network": "n", "manager": "harness",
                       "harness_run_id": run["run_id"]}, handle)
        os.chmod(path, 0o600)
        lock = os.path.join(home, ".lock")
        open(lock, "w").close()
        os.chmod(lock, 0o600)
        state = os.path.join(home, ".s", instance)
        os.mkdir(state, 0o700)
        path = os.path.join(state, "instance.json")
        with open(path, "w") as handle:
            json.dump({"run_id": owner_id, "instance": instance, "phase": phase}, handle)
        os.chmod(path, 0o600)
        if exists:
            os.mkdir(os.path.join(home, instance), 0o700)
        return lock

    def test_create_isolates_run_with_protected_manifest(self):
        first, second = self.store.create(FACTS), self.store.create(FACTS)
        self.assertNotEqual(first["run_id"], second["run_id"])
        self.assertNotEqual(first["lima_home"]["path"], second["lima_home"]["path"])
        run_dir = first["run_dir"]["path"]
        self.assertEqual(run_dir, os.path.join(self.root, ".local/artifacts/vps-sim", first["run_id"]))
        self.assertEqual(stat.S_IMODE(os.stat(run_dir).st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(os.stat(os.path.join(run_dir, "manifest.json")).st_mode), 0o600)
        home = first["lima_home"]["path"]
        self.assertEqual(os.path.dirname(home), os.path.join(self.root, ".local/artifacts"))
        self.assertEqual(len(os.path.basename(home)), 1)
        self.assertEqual(stat.S_IMODE(os.stat(home).st_mode), 0o700)
        self.assertEqual(self.store.load(first["run_id"])["state"], "isolated")

    def test_refuses_unignored_artifact_root(self):
        self.host.handlers[("git", "-C", self.root, "check-ignore")] = Result(1)
        with self.assertRaises(Exception):
            self.store.create(FACTS)
        self.assertFalse(os.path.exists(os.path.join(self.root, ".local/artifacts/vps-sim")))

    def test_rejects_path_traversal_run_ids(self):
        for bad in ("../x", "abc", "ABCDEF", "abcdef/"):
            with self.assertRaises(runs.RunError):
                self.store.load(bad)

    def test_down_removes_only_recorded_resources_of_its_run(self):
        mine, other = self.store.create(FACTS), self.store.create(FACTS)
        my_home, other_home = mine["lima_home"]["path"], other["lima_home"]["path"]
        for home in (my_home, other_home):
            self.lima.instances[home] = {"r", "s1"}
            self.lima.networks[home] = {"n"}
        self.store.record(mine, {"kind": "lima-instance", "name": "r"})
        self.store.record(mine, {"kind": "lima-instance", "name": "s1"})
        self.store.record(mine, {"kind": "lima-network", "name": "n"})

        result = self.store.teardown(mine["run_id"])

        self.assertTrue(result.ok, result.failures)
        self.assertEqual(self.lima.instances[my_home], set())
        self.assertEqual(self.lima.networks[my_home], set())
        self.assertEqual(self.lima.instances[other_home], {"r", "s1"})
        self.assertEqual(self.lima.networks[other_home], {"n"})
        self.assertFalse(os.path.exists(my_home))
        self.assertTrue(os.path.isdir(other_home))
        for argv, env in self.host.calls:
            if argv[0] == LIMACTL:
                self.assertEqual(env["LIMA_HOME"], my_home)
                self.assertEqual(env["PATH"].split(os.pathsep)[0], FACTS["openssl_dir"])
        deletes = [a for a, _ in self.host.calls if a[0] == LIMACTL and "delete" in a]
        self.assertEqual(sorted(a[-1] for a in deletes), ["n", "r", "s1"])
        self.assertEqual(self.store.load(mine["run_id"])["state"], "down")
        self.assertTrue(os.path.isdir(mine["run_dir"]["path"]))

    def test_guest_endpoint_is_released_only_after_its_instance(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        self.lima.instances[home] = {"r"}
        self.store.record(run, {"kind": "guest-endpoint", "role": "emulator-relay", "instance": "r",
                                "url": "http://192.168.5.3:4000/v1/"})
        self.store.record(run, {"kind": "lima-instance", "name": "r"})
        with self.assertRaises(runs.RunError):
            self.store.record(run, {"kind": "guest-endpoint", "instance": "../r"})
        result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        self.assertEqual(result.removed[:2], ["lima-instance r", "guest endpoint emulator-relay on r"])

    def test_unrecorded_instance_blocks_home_removal(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        os.mkdir(os.path.join(home, "zz"))
        result = self.store.teardown(run["run_id"])
        self.assertFalse(result.ok)
        self.assertTrue(os.path.isdir(os.path.join(home, "zz")))
        self.assertEqual(self.store.load(run["run_id"])["state"], "teardown-incomplete")

    def test_replaced_lima_home_is_not_removed(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        os.rmdir(home)
        os.mkdir(home)
        open(os.path.join(home, "_keep"), "w").close()
        result = self.store.teardown(run["run_id"])
        self.assertFalse(result.ok)
        self.assertIn("identity changed", result.failures[0])
        self.assertTrue(os.path.exists(os.path.join(home, "_keep")))

    def test_failed_instance_delete_stops_before_directory_removal(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        self.lima.instances[home] = {"r"}
        self.store.record(run, {"kind": "lima-instance", "name": "r"})
        original = self.lima.handle
        self.host.handlers[(LIMACTL, "--tty=false")] = \
            lambda argv, env: Result(1) if "delete" in argv else original(argv, env)
        result = self.store.teardown(run["run_id"])
        self.assertFalse(result.ok)
        self.assertTrue(os.path.isdir(home))
        self.assertEqual(self.lima.instances[home], {"r"})

    def test_driver_lock_blocks_teardown_while_operation_is_active(self):
        run = self.store.create(FACTS)
        lock = self.driver_state(run)
        self.store.record(run, {"kind": "lima-instance", "name": "n1234"})
        with open(lock, "r+") as handle:
            fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = self.store.teardown(run["run_id"])
        self.assertFalse(result.ok)
        self.assertIn("operation is in progress", result.failures[0])
        self.assertTrue(os.path.isdir(os.path.join(run["lima_home"]["path"], "n1234")))
        self.assertFalse(any("delete" in argv for argv, _ in self.host.calls))

    def test_ambiguous_creation_or_journal_keeps_owned_and_other_runs(self):
        # "starting"/"powering": e.g. a VM whose final host-key report never arrived.
        for marker, phase in ((False, "creating"), (True, "running"), (False, "starting"), (False, "powering")):
            with self.subTest(marker=marker, phase=phase):
                mine, other = self.store.create(FACTS), self.store.create(FACTS)
                home = mine["lima_home"]["path"]
                self.driver_state(mine, phase=phase, exists=marker or phase != "creating")
                self.store.record(mine, {"kind": "lima-instance", "name": "n1234"})
                if marker:
                    path = os.path.join(home, ".operation.json")
                    with open(path, "w") as handle:
                        handle.write("{}")
                    os.chmod(path, 0o600)
                result = self.store.teardown(mine["run_id"], purge=True)
                self.assertFalse(result.ok)
                self.assertIn("unresolved", result.failures[0])
                self.assertTrue(os.path.isdir(home))
                self.assertTrue(os.path.isdir(other["lima_home"]["path"]))
                self.assertTrue(os.path.exists(self.store.manifest_path(mine["run_id"])))

    def test_timed_out_delete_is_not_retried_from_missing_inventory(self):
        run, other = self.store.create(FACTS), self.store.create(FACTS)
        home = run["lima_home"]["path"]
        self.lima.instances[home] = {"r"}
        self.store.record(run, {"kind": "lima-instance", "name": "r"})
        original = self.lima.handle
        self.host.handlers[(LIMACTL, "--tty=false")] = \
            lambda argv, env: Result(124) if "delete" in argv else original(argv, env)

        first = self.store.teardown(run["run_id"])
        self.assertFalse(first.ok)
        self.assertEqual("removing", self.store.load(run["run_id"])["resources"][-1]["state"])
        self.lima.instances[home].clear()
        deletes = sum("delete" in argv for argv, _ in self.host.calls)
        second = self.store.teardown(run["run_id"], purge=True)
        self.assertFalse(second.ok)
        self.assertIn("unresolved outcome", second.failures[0])
        self.assertEqual(deletes, sum("delete" in argv for argv, _ in self.host.calls))
        self.assertTrue(os.path.isdir(home))
        self.assertTrue(os.path.isdir(other["lima_home"]["path"]))

    def test_confirmed_removed_instance_allows_partial_teardown_retry(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        self.driver_state(run)
        self.store.record(run, {"kind": "lima-instance", "name": "n1234"})
        self.store.record(run, {"kind": "lima-network", "name": "n"})
        self.lima.instances[home] = {"n1234"}
        self.lima.networks[home] = {"n"}

        original = self.lima.handle

        def delete_instance(argv, env):
            result = original(argv, env)
            if list(argv[2:]) == ["delete", "--force", "n1234"] and result.ok:
                os.rmdir(os.path.join(home, "n1234"))
            return result

        self.host.handlers[(LIMACTL, "--tty=false")] = delete_instance
        blocker = os.path.join(home, "unexpected")
        os.mkdir(blocker)
        first = self.store.teardown(run["run_id"])
        self.assertFalse(first.ok)
        self.assertIn("still contains instance directories", first.failures[0])
        durable = self.store.load(run["run_id"])
        self.assertEqual("teardown-incomplete", durable["state"])
        self.assertEqual("removed", next(r["state"] for r in durable["resources"]
                                         if r["kind"] == "lima-instance"))
        self.assertEqual("removed", next(r["state"] for r in durable["resources"]
                                         if r["kind"] == "lima-network"))
        deletes = sum("delete" in argv for argv, _ in self.host.calls)
        os.rmdir(blocker)
        result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        self.assertFalse(os.path.exists(home))
        self.assertEqual(deletes, sum("delete" in argv for argv, _ in self.host.calls))

    def test_missing_lima_home_does_not_prove_a_recorded_vm_is_absent(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        self.store.record(run, {"kind": "lima-instance", "name": "r"})
        os.rmdir(home)
        result = self.store.teardown(run["run_id"], purge=True)
        self.assertFalse(result.ok)
        self.assertIn("cannot be verified", result.failures[0])
        self.assertTrue(os.path.exists(self.store.manifest_path(run["run_id"])))

    def test_guest_endpoint_is_recorded_and_removed_after_its_instance(self):
        run = self.store.create(FACTS)
        home = run["lima_home"]["path"]
        endpoint = {"kind": "guest-endpoint", "role": "emulator-relay", "instance": "r",
                    "url": "http://192.168.160.2:1234/v1/"}
        self.store.record(run, endpoint)
        with self.assertRaises(runs.RunError):
            self.store._remove(run, run["resources"][-1], runs.child_env(self.host.environ(), run))
        self.store.record(run, {"kind": "lima-instance", "name": "r"})
        self.store.record(run, {"kind": "lima-network", "name": "n"})
        self.lima.instances[home], self.lima.networks[home] = {"r"}, {"n"}
        with self.assertRaises(runs.RunError):
            self.store._remove(run, run["resources"][-3], runs.child_env(self.host.environ(), run))
        result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        self.assertLess(result.removed.index("lima-instance r"),
                        result.removed.index("guest endpoint emulator-relay on r"))
        self.assertLess(result.removed.index("guest endpoint emulator-relay on r"),
                        result.removed.index("lima-network n"))

    def test_rejects_unsafe_resource_records(self):
        run = self.store.create(FACTS)
        bad = [{"kind": "lima-instance", "name": "../x"}, {"kind": "lima-network", "name": "a b"},
               {"kind": "process", "pid": 1, "fingerprint": "x"}, {"kind": "process", "pid": 42},
               {"kind": "disk-image", "image": "/elsewhere/x.sparseimage",
                "mountpoint": run["run_dir"]["path"] + "/m"},
               {"kind": "docker-volume", "name": "x"}]
        for resource in bad:
            with self.assertRaises(runs.RunError, msg=resource):
                self.store.record(run, resource)

    def test_reused_pid_is_not_signalled(self):
        run = self.store.create(FACTS)
        self.store.record(run, {"kind": "process", "pid": 4242, "fingerprint": "Mon Dec  1 10:00:00 2026 emu"})
        self.host.handlers[("ps",)] = Result(0, "Tue Dec  2 09:00:00 2026 unrelated\n")
        with mock.patch.object(runs.os, "kill") as kill:
            result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        kill.assert_not_called()

    def test_matching_process_is_terminated(self):
        run = self.store.create(FACTS)
        fingerprint = "Mon Dec  1 10:00:00 2026 emu"
        self.store.record(run, {"kind": "process", "pid": 4242, "fingerprint": fingerprint})
        alive = {"value": True}
        self.host.handlers[("ps",)] = lambda argv, env: Result(0, fingerprint) if alive["value"] else Result(1)

        def kill(pid, sig):
            self.assertEqual(pid, 4242)
            if sig == 0:
                raise ProcessLookupError()
            alive["value"] = False

        with mock.patch.object(runs.os, "kill", side_effect=kill) as killed:
            result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        self.assertEqual(killed.call_args_list[0], mock.call(4242, runs.signal.SIGTERM))

    def test_unavailable_process_fingerprint_does_not_abandon_live_process(self):
        run = self.store.create(FACTS)
        self.store.record(run, {"kind": "process", "pid": 4242, "fingerprint": "expected"})
        self.host.handlers[("ps",)] = Result(124)
        with mock.patch.object(runs.os, "kill") as kill:
            result = self.store.teardown(run["run_id"])
        self.assertFalse(result.ok)
        self.assertIn("cannot verify process identity", result.failures[0])
        kill.assert_called_once_with(4242, 0)
        self.assertTrue(os.path.isdir(run["lima_home"]["path"]))

    def test_disk_image_teardown_detaches_only_its_image(self):
        run = self.store.create(FACTS)
        run_dir = run["run_dir"]["path"]
        image = os.path.join(run_dir, "registry.sparseimage")
        mount = os.path.join(run_dir, "registry")
        self.store.record(run, {"kind": "disk-image", "image": image, "mountpoint": mount})
        open(image, "w").close()
        os.mkdir(mount)
        attached = {"value": True}

        def info(argv, env):
            images = [{"image-path": "/Users/other/foreign.sparseimage",
                       "system-entities": [{"dev-entry": "/dev/disk9"}]}]
            if attached["value"]:
                images.append({"image-path": image, "system-entities": [
                    {"dev-entry": "/dev/disk7s1"}, {"dev-entry": "/dev/disk7"}]})
            return Result(0, plistlib.dumps({"images": images}).decode())

        def detach(argv, env):
            attached["value"] = False
            return Result(0)

        self.host.handlers[("hdiutil", "info")] = info
        self.host.handlers[("hdiutil", "detach")] = detach
        result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        detaches = [a for a, _ in self.host.calls if a[:2] == ("hdiutil", "detach")]
        self.assertEqual(detaches, [("hdiutil", "detach", "-quiet", "/dev/disk7")])
        self.assertFalse(os.path.exists(image))
        self.assertFalse(os.path.exists(mount))

    def test_purge_removes_run_directory_after_clean_teardown(self):
        run = self.store.create(FACTS)
        result = self.store.teardown(run["run_id"], purge=True)
        self.assertTrue(result.ok)
        self.assertFalse(os.path.exists(run["run_dir"]["path"]))

    def test_child_env_prepends_openssl_without_touching_host_env(self):
        base = {"PATH": "/usr/bin:/opt/homebrew/opt/openssl@3/bin:/bin"}
        env = runs.child_env(base, {"lima_home": {"path": "/x/.local/artifacts/a"},
                                    "openssl_dir": "/opt/homebrew/opt/openssl@3/bin"})
        self.assertEqual(env["PATH"], "/opt/homebrew/opt/openssl@3/bin:/usr/bin:/bin")
        self.assertEqual(env["LIMA_HOME"], "/x/.local/artifacts/a")
        self.assertEqual(base["PATH"], "/usr/bin:/opt/homebrew/opt/openssl@3/bin:/bin")


if __name__ == "__main__":
    unittest.main()
