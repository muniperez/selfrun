# SPDX-License-Identifier: MPL-2.0
import unittest

import support  # noqa: F401
from harness import sockets

# Verified on the Mac with stock Lima 2.3.0 (#472 evidence).
VERIFIED_HOME = "/Users/muniperez/Code/workspaces/municloud/minicloud/.local/artifacts/d"


class SocketPathTests(unittest.TestCase):
    def test_verified_short_home_and_named_network_fit(self):
        self.assertEqual(sockets.byte_length(VERIFIED_HOME), 71)
        paths = {p.label: p for p in sockets.lima_socket_paths(VERIFIED_HOME, ["ad4d9"], ["u"])}
        self.assertEqual(paths["ad4d9 ha.sock"].length, 85)
        self.assertEqual(paths["ad4d9 ssh.sock"].length, 86)
        self.assertEqual(paths["ad4d9 reserved ssh"].length, 103)
        self.assertEqual(paths["network u qemu.sock"].length, 95)
        self.assertEqual(paths["network u ep.sock"].length, 93)
        self.assertTrue(all(p.ok for p in paths.values()))

    def test_default_network_name_exceeds_limit(self):
        qemu = [p for p in sockets.lima_socket_paths(VERIFIED_HOME, [], ["user-v2"]) if "qemu" in p.label][0]
        self.assertEqual(qemu.length, 107)
        self.assertFalse(qemu.ok)

    def test_budgets_match_the_verified_layout(self):
        self.assertEqual(sockets.max_instance_name_bytes(VERIFIED_HOME), 5)
        self.assertEqual(sockets.max_artifacts_root_bytes(), 69)
        self.assertGreaterEqual(sockets.max_network_name_bytes(VERIFIED_HOME), 1)
        self.assertLess(sockets.max_network_name_bytes(VERIFIED_HOME), len("user-v2"))

    def test_planned_paths_fail_one_byte_past_budget(self):
        fits = "/" + "a" * 68
        _, ok_paths = sockets.planned_socket_paths(fits)
        self.assertEqual(max(p.length for p in ok_paths), 103)
        self.assertTrue(all(p.ok for p in ok_paths))
        _, long_paths = sockets.planned_socket_paths(fits + "a")
        self.assertEqual([p.label for p in long_paths if not p.ok], ["sssss reserved ssh"])

    def test_lengths_are_bytes_not_characters(self):
        home = "/" + "é" * 35  # 36 characters, but 71 bytes
        self.assertEqual(sockets.byte_length(home), 71)
        _, paths = sockets.planned_socket_paths(home)
        self.assertFalse(all(p.ok for p in paths))


if __name__ == "__main__":
    unittest.main()
