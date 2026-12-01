# SPDX-License-Identifier: MPL-2.0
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
            alive["value"] = False

        with mock.patch.object(runs.os, "kill", side_effect=kill) as killed:
            result = self.store.teardown(run["run_id"])
        self.assertTrue(result.ok, result.failures)
        self.assertEqual(killed.call_count, 1)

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
