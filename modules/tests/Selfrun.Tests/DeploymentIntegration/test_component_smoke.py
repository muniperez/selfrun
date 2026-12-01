#!/usr/bin/env python3
"""Docker-free regressions for packaged smoke readiness and build diagnostics."""
from contextlib import redirect_stdout
import io
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
import component_smoke as component


class BuildDiagnosticsTests(unittest.TestCase):
    def test_build_preserves_early_errors_and_redacts_fixture_secrets(self):
        secret = "synthetic-password-for-diagnostic-test"
        result = subprocess.CompletedProcess(
            [], 100, stdout=f"early stdout failure {secret}\n" + "output\n" * 400,
            stderr=f"E: actual APT error {secret}\n" + "BuildKit summary\n" * 400)
        with patch.dict(component.ENV, {"TEST_POSTGRES_PASSWORD": secret,
                                       "DIAGNOSTIC_MARKER": "environment-must-not-be-dumped"}), \
                patch.object(component.subprocess, "run", return_value=result) as execute:
            with self.assertRaises(RuntimeError) as raised:
                component.compose("build", "api", "--build-arg", "argument-must-not-be-dumped")
        message = str(raised.exception)
        self.assertIn("early stdout failure", message)
        self.assertIn("E: actual APT error [redacted]", message)
        self.assertTrue(message.endswith(result.stderr.split("\n", 1)[1]))
        self.assertNotIn(secret, message)
        self.assertNotIn("docker compose", message)
        self.assertNotIn("environment-must-not-be-dumped", message)
        self.assertNotIn("argument-must-not-be-dumped", message)
        self.assertEqual(execute.call_args.kwargs["env"]["BUILDKIT_PROGRESS"], "plain")
        self.assertEqual(execute.call_args.kwargs["env"]["COMPOSE_PROGRESS"], "plain")

    def test_non_build_keeps_bounded_output(self):
        result = subprocess.CompletedProcess([], 1, stdout="private stdout", stderr="early\n" + "x" * 1300)
        with patch.object(component.subprocess, "run", return_value=result):
            with self.assertRaises(RuntimeError) as raised:
                component.compose("exec", "-T", "api", "false")
        self.assertNotIn("private stdout", str(raised.exception))
        self.assertNotIn("early", str(raised.exception))
        self.assertTrue(str(raised.exception).endswith("x" * 1200))

    def test_unchecked_build_still_returns_failure(self):
        result = subprocess.CompletedProcess([], 100, stdout="", stderr="APT failed")
        with patch.object(component.subprocess, "run", return_value=result):
            self.assertIs(component.compose("build", "api", check=False), result)


class ComponentReadinessTests(unittest.TestCase):
    def test_partial_migration_history_cannot_replace_api_readiness(self):
        for healthy in (False, True):
            with self.subTest(healthy=healthy):
                def result(code=0, output=""):
                    return SimpleNamespace(returncode=code, stdout=output, stderr="")

                def run(*args, **kwargs):
                    if args[:2] == ("docker", "run"):
                        return result(1, "Microsoft.NETCore.App")
                    if args[:3] == ("docker", "image", "inspect"):
                        return result(1)
                    return result(output="synthetic")

                def compose(*args, **kwargs):
                    if args[:3] == ("exec", "-T", "postgres"):
                        return result(output="3")
                    if args[:3] == ("exec", "-T", "api"):
                        return result(0 if healthy else 22)
                    return result()

                def wait(predicate, seconds, description):
                    self.assertEqual(seconds, 120)
                    self.assertEqual(predicate(), healthy)
                    raise TimeoutError("stop after readiness probe")

                with patch.object(component, "run", side_effect=run), \
                        patch.object(component, "compose", side_effect=compose), \
                        patch.object(component, "until", side_effect=wait), \
                        patch.object(component, "sql", side_effect=AssertionError("SQL before API readiness")) as sql, \
                        redirect_stdout(io.StringIO()), \
                        self.assertRaisesRegex(TimeoutError, "stop after readiness probe"):
                    component.main()
                sql.assert_not_called()


if __name__ == "__main__":
    unittest.main()
