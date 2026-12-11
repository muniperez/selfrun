# SPDX-License-Identifier: MPL-2.0
import contextlib
import http.client
import io
import os
import stat
import unittest
from unittest import mock

from support import FakeHost, scratch_dir
from harness import cli, components
from harness.sanitize import RunLog, redact
from harness.system import Result

from driver import FakeVmDriver  # noqa: E402
from hetzner import TOKEN  # noqa: E402


class SanitizeTests(unittest.TestCase):
    def test_redacts_credentials_keys_and_cloud_init(self):
        text = ("Authorization: Bearer abc.def\ncurl -H 'bearer zzz' \nHCLOUD_TOKEN=real-secret password: hunter2 "
                "\"user_data\": \"#cloud-config\\nusers: []\"\n-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n"
                "-----END OPENSSH PRIVATE KEY-----\nssh-ed25519 AAAAC3Nza public\n#cloud-config\nruncmd: [x]\n")
        clean = redact(text)
        for secret in ("abc.def", "zzz", "real-secret", "hunter2", "AAAA\n", "users: []", "runcmd"):
            self.assertNotIn(secret, clean)
        self.assertIn("ssh-ed25519 AAAAC3Nza public", clean)
        self.assertIn("[REDACTED PRIVATE KEY]", clean)

    def test_run_log_is_private_and_redacted(self):
        with scratch_dir() as tmp:
            path = os.path.join(tmp, "harness.log")
            log = RunLog(path, stream=io.StringIO())
            log("token=vps-sim-test-only ok")
            self.assertEqual(stat.S_IMODE(os.stat(path).st_mode), 0o600)
            with open(path) as handle:
                content = handle.read()
            self.assertNotIn("vps-sim-test-only", content)
            self.assertIn("ok", content)


class SeamTests(unittest.TestCase):
    def test_missing_components_name_their_issues(self):
        with scratch_dir() as tmp:
            gaps = components.missing([components.LIMA_DRIVER, components.DNS_ACME], tools_dir=tmp,
                                      needs_cli=True, needs_routing=True)
        self.assertEqual([issue for _, issue in gaps], ["#487", "#471", "#468", "#485"])

    def test_present_module_without_seam_is_explicit(self):
        with scratch_dir() as tmp:
            with open(os.path.join(tmp, "lima_driver.py"), "w") as handle:
                handle.write("class LimaDriver: pass\n")
            with self.assertRaises(components.ComponentUnavailable) as raised:
                components.require("up", [components.LIMA_DRIVER], tools_dir=tmp)
        self.assertIn("lacks harness seam `create_run_driver`", str(raised.exception))
        self.assertIn("depends on #487", str(raised.exception))

    def test_emulator_is_wired_to_the_supplied_driver(self):
        driver = FakeVmDriver()
        emulator = components.start_emulator(driver)
        try:
            self.assertTrue(emulator.url.startswith("http://127.0.0.1:"))
            host, port = emulator.url[len("http://"):].split("/")[0].split(":")
            conn = http.client.HTTPConnection(host, int(port), timeout=5)
            conn.request("GET", "/v1/locations", headers={"Authorization": "Bearer " + TOKEN})
            self.assertEqual(conn.getresponse().status, 200)
            conn.close()
        finally:
            emulator.close()


class CliTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.root = os.path.realpath(self._tmp.name)
        self.host = FakeHost({("git", "-C", self.root, "rev-parse"): Result(0, self.root + "\n")})
        self.addCleanup(self._tmp.cleanup)

    def run_cli(self, *argv):
        err = io.StringIO()
        with contextlib.redirect_stderr(err), contextlib.redirect_stdout(io.StringIO()):
            code = cli.main(["--checkout", self.root] + list(argv), host=self.host)
        return code, err.getvalue()

    def test_cache_prune_removes_only_cached_images(self):
        cache = os.path.join(self.root, ".local", "artifacts", "vps-sim-cache")
        os.makedirs(cache, mode=0o700)
        entry = os.path.join(cache, "sha256-" + "a" * 64 + ".img")
        with open(entry, "wb") as handle:
            handle.write(b"image")
        run_home = os.path.join(self.root, ".local", "artifacts", "n")
        os.mkdir(run_home, 0o700)
        self.assertEqual(self.run_cli("cache", "status"), (cli.EXIT_OK, ""))
        self.assertEqual(self.run_cli("cache", "prune"), (cli.EXIT_OK, ""))
        self.assertEqual(os.listdir(cache), [".lock"])
        self.assertTrue(os.path.isdir(run_home))

    def test_unknown_run_is_rejected_before_any_component(self):
        code, err = self.run_cli("shell", "--run-id", "abcdef")
        self.assertEqual(code, cli.EXIT_FAILED)
        self.assertIn("no manifest", err)
        code, err = self.run_cli("down", "--run-id", "../../x")
        self.assertEqual(code, cli.EXIT_FAILED)

    def test_skeleton_subcommands_report_dependencies(self):
        with mock.patch.object(cli, "_require_run", return_value={}), \
                mock.patch.object(components, "TOOLS_DIR", self.root):
            expectations = {("shell",): ["#487"], ("proxy",): ["#471", "#487"],
                            ("run", "smoke"): ["#468", "#471", "#485", "#487"]}
            for args, issues in expectations.items():
                code, err = self.run_cli(*args, "--run-id", "abcdef")
                self.assertEqual(code, cli.EXIT_NOT_IMPLEMENTED, err)
                self.assertIn("not yet implemented", err)
                for issue in issues:
                    self.assertIn(issue, err)

    def test_up_without_components_creates_nothing(self):
        passed = mock.Mock(failed=False, facts={})
        with mock.patch.object(cli.doctor, "run_doctor", return_value=passed), \
                mock.patch.object(components, "TOOLS_DIR", self.root):
            code, err = self.run_cli("up")
        self.assertEqual(code, cli.EXIT_NOT_IMPLEMENTED)
        self.assertIn("#487", err)
        self.assertFalse(os.path.exists(os.path.join(self.root, ".local")))

    def test_up_stops_when_doctor_fails(self):
        failed = mock.Mock(failed=True, render=lambda: "doctor: FAILED")
        with mock.patch.object(cli.doctor, "run_doctor", return_value=failed):
            code, _ = self.run_cli("up", "--isolation-only")
        self.assertEqual(code, cli.EXIT_FAILED)
        self.assertFalse(os.path.exists(os.path.join(self.root, ".local")))

    def test_supervisor_starts_runner_before_dns_and_closes_in_reverse(self):
        events = []
        context = mock.Mock()
        context.runner = None
        store = mock.Mock()
        store.cleanup_guard.return_value = contextlib.nullcontext()
        store.process_fingerprint.return_value = "supervisor fingerprint"
        runner = mock.Mock()
        runner.close.side_effect = lambda: events.append("runner-close")
        dns = mock.Mock()
        dns.close.side_effect = lambda: events.append("dns-close")
        emulator = mock.Mock(url="http://127.0.0.1:1234/v1/")
        emulator.close.side_effect = lambda: events.append("emulator-close")
        stop = mock.Mock()
        stop.wait.side_effect = lambda: events.append("wait")

        def start_runner(*args):
            events.append("runner-start")
            return runner

        def start_dns(given):
            self.assertIs(given.runner, runner)
            events.append("dns-start")
            return dns

        args = mock.Mock(runner_cli="/owned/cli")
        with mock.patch.object(cli, "_context", return_value=context), \
             mock.patch.object(components, "create_driver", return_value=mock.Mock()), \
             mock.patch.object(components, "start_emulator", return_value=emulator), \
             mock.patch.object(components, "start_runner", side_effect=start_runner), \
             mock.patch.object(components, "start_dns_acme", side_effect=start_dns), \
             mock.patch.object(cli.threading, "Event", return_value=stop), \
             mock.patch.object(cli.signal, "signal"):
            self.assertEqual(cli.EXIT_OK, cli._supervise(store, {"run_id": "abcdef"}, lambda _: None, args))
        self.assertEqual(["runner-start", "dns-start", "wait", "dns-close", "runner-close", "emulator-close"], events)

    def test_supervisor_closes_runner_if_dns_start_fails(self):
        context = mock.Mock()
        runner, emulator = mock.Mock(), mock.Mock(url="http://127.0.0.1:1234/v1/")
        store = mock.Mock()
        store.cleanup_guard.return_value = contextlib.nullcontext()
        with mock.patch.object(cli, "_context", return_value=context), \
             mock.patch.object(components, "create_driver", return_value=mock.Mock()), \
             mock.patch.object(components, "start_emulator", return_value=emulator), \
             mock.patch.object(components, "start_runner", return_value=runner), \
             mock.patch.object(components, "start_dns_acme", side_effect=RuntimeError("dns failure")), \
             mock.patch.object(cli.signal, "signal"):
            with self.assertRaises(RuntimeError):
                cli._supervise(store, {"run_id": "abcdef"}, lambda _: None, mock.Mock())
        runner.close.assert_called_once_with()
        emulator.close.assert_called_once_with()


if __name__ == "__main__":
    unittest.main()
