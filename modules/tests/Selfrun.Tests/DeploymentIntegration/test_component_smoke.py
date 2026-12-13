#!/usr/bin/env python3
"""Docker-free regressions for packaged smoke readiness and build diagnostics."""
from contextlib import redirect_stdout
import io
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
import component_smoke as component
import registry_smoke


class RegistryPlatformSelectionTests(unittest.TestCase):
    def test_native_docker_architectures_map_to_one_platform(self):
        for architecture, expected in (("amd64", ("linux/amd64", "x86_64")), ("x86_64", ("linux/amd64", "x86_64")),
                                       ("arm64", ("linux/arm64", "aarch64")), ("aarch64", ("linux/arm64", "aarch64"))):
            with self.subTest(architecture=architecture):
                self.assertEqual(registry_smoke.select_platform(architecture), expected)

    def test_explicit_override_wins_and_unsupported_values_fail(self):
        self.assertEqual(registry_smoke.select_platform("arm64", "linux/amd64"), ("linux/amd64", "x86_64"))
        for architecture, override in (("s390x", None), ("", None), ("amd64", "linux/arm/v7"), ("amd64", "arm64")):
            with self.subTest(architecture=architecture, override=override), \
                    self.assertRaisesRegex(ValueError, registry_smoke.PLATFORM_OVERRIDE_ENV):
                registry_smoke.select_platform(architecture, override)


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


class RuntimeArchiveTests(unittest.TestCase):
    def run_runtime_layer(self, architecture, update_exit=0):
        source = (
            "Types: deb\nURIs: http://archive.ubuntu.com/ubuntu\n"
            "Suites: noble noble-updates noble-backports\nComponents: main universe\n"
            "Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg\n\n"
            "Types: deb\nURIs: http://security.ubuntu.com/ubuntu\n"
            "Suites: noble-security\nComponents: main universe\n"
            "Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg\n")
        if architecture == "arm64":
            source = source.replace("archive.ubuntu.com/ubuntu", "ports.ubuntu.com/ubuntu-ports")
            source = source.replace("security.ubuntu.com/ubuntu", "ports.ubuntu.com/ubuntu-ports")
        dockerfile = (component.ROOT / "modules/api/Dockerfile").read_text()
        command = dockerfile.split(" AS runtime\n", 1)[1].split("RUN ", 1)[1].split("\n\n", 1)[0]
        command = command.replace("\\\n", " ")
        with tempfile.TemporaryDirectory(dir=component.ARTIFACTS) as directory:
            root = Path(directory)
            sources = root / "ubuntu.sources"
            sources.write_text(source)
            log = root / "apt.log"
            for name, body in {
                "dpkg": 'printf "%s\\n" "$TEST_ARCH"\n',
                "apt-get": ('printf "%s\\n" "$*" >> "$TEST_APT_LOG"\n'
                            'case "$*" in *update) exit "$TEST_UPDATE_EXIT";; esac\n'),
                "rm": "exit 0\n",
            }.items():
                tool = root / name
                tool.write_text("#!/bin/sh\n" + body)
                tool.chmod(0o755)
            command = command.replace("/etc/apt/sources.list.d/ubuntu.sources", shlex.quote(str(sources)))
            if sys.platform == "darwin":
                command = command.replace("sed -i ", "sed -i '' ")
            result = subprocess.run(
                ["/bin/sh", "-c", command], text=True, capture_output=True,
                env={"PATH": str(root) + os.pathsep + os.defpath, "TEST_ARCH": architecture,
                     "TEST_APT_LOG": str(log), "TEST_UPDATE_EXIT": str(update_exit)})
            return result, source, sources.read_text(), log.read_text() if log.exists() else ""

    def test_amd64_uses_signed_ubuntu_mirror_without_changing_suites(self):
        result, original, sources, apt = self.run_runtime_layer("amd64")
        self.assertEqual(result.returncode, 0, result.stderr)
        expected = original.replace("http://archive.ubuntu.com/ubuntu", "https://azure.archive.ubuntu.com/ubuntu")
        expected = expected.replace("http://security.ubuntu.com/ubuntu", "https://azure.archive.ubuntu.com/ubuntu")
        self.assertEqual(sources, expected)
        self.assertIn("install -y --no-install-recommends libgssapi-krb5-2 curl", apt)

    def test_arm64_retains_official_ports_sources(self):
        result, original, sources, _ = self.run_runtime_layer("arm64")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(sources, original)

    def test_failed_strict_update_prevents_package_installation(self):
        result, _, _, apt = self.run_runtime_layer("amd64", update_exit=100)
        self.assertEqual(result.returncode, 100)
        self.assertIn("APT::Update::Error-Mode=any", apt)
        self.assertNotIn("install", apt)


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
