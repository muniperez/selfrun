# SPDX-License-Identifier: MPL-2.0
import contextlib
import io
import hashlib
import json
import os
import shutil
import stat
import subprocess
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harness" / "tests"))
from support import FakeHost, Result, scratch_dir  # noqa: E402

from harness import cli, components  # noqa: E402
from scenarios import capabilities, framework, registry, seed_deploy, sleep_wake  # noqa: E402
from scenarios.framework import Blocked, Scenario, Step, StepFailed  # noqa: E402
from scenarios.runner_vm import CommandResult, RunnerVm  # noqa: E402


def ok(_state):
    return {"value": 1}


class FrameworkTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.evidence = os.path.join(self._tmp.name, "evidence.json")
        self.messages = []

    def run_steps(self, steps, **kwargs):
        return framework.run_scenario(Scenario("t", steps), None, log=self.messages.append,
                                      evidence_path=self.evidence, **kwargs)

    def test_block_propagates_issue_and_independent_steps_continue(self):
        def blocked(_):
            raise Blocked(["#485", "#471"], "routing")

        def failed(_):
            raise StepFailed("boom")

        result = self.run_steps([Step("a", ok), Step("b", blocked, ("a",)), Step("c", ok, ("b",)),
                                 Step("d", failed), Step("e", ok, ("d",)), Step("f", ok)])
        status = {r.name: r.status for r in result.records}
        self.assertEqual(status, {"a": "passed", "b": "blocked", "c": "blocked", "d": "failed",
                                  "e": "skipped", "f": "passed"})
        self.assertEqual(result.records[1].detail, "blocked: depends on #471, #485 (routing)")
        self.assertIn("blocked: depends on #471, #485 (via b)", result.records[2].detail)
        self.assertEqual(result.first_blocker.name, "b")
        self.assertEqual(result.status, framework.FAILED)

    def test_only_blocked_means_blocked_and_until_means_partial(self):
        def blocked(_):
            raise Blocked(["#484"])

        self.assertEqual(self.run_steps([Step("a", ok), Step("b", blocked)]).status, framework.BLOCKED)
        partial = self.run_steps([Step("a", ok), Step("b", blocked)], until="a")
        self.assertEqual([r.status for r in partial.records], ["passed", "not-run"])
        self.assertEqual(partial.status, "partial")

    def test_vms_created_by_a_step_add_their_driver_timings(self):
        class State:
            timings = []

            def driver_timings(self):
                return self.timings

        def create(state):
            state.timings.append({"name": "r", "image": "hit", "create_seconds": 1.5})
            return {"value": 1}

        state = State()
        state.timings.append({"name": "earlier"})
        result = framework.run_scenario(Scenario("t", [Step("a", ok), Step("b", create)]), state,
                                        log=self.messages.append)
        self.assertEqual(result.records[0].evidence, {"value": 1})
        self.assertEqual(result.records[1].evidence["lima_vms"], [{"name": "r", "image": "hit", "create_seconds": 1.5}])

    def test_evidence_is_private_and_redacted(self):
        def leaky(_):
            raise StepFailed("Authorization: Bearer abc123 token=hunter2")

        self.run_steps([Step("a", lambda _: {"password": "s3cret", "object": object()}), Step("b", leaky)])
        self.assertEqual(stat.S_IMODE(os.stat(self.evidence).st_mode), 0o600)
        text = Path(self.evidence).read_text()
        for secret in ("abc123", "hunter2", "s3cret"):
            self.assertNotIn(secret, text)
        data = json.loads(text)
        self.assertEqual([s["status"] for s in data["steps"]], ["passed", "failed"])
        self.assertIn("seconds", data["steps"][0])

    def test_closers_run_in_reverse_and_survive_errors(self):
        order = []
        closers = framework.Closers()
        closers.add("one", lambda: order.append(1))
        closers.add("two", lambda: (_ for _ in ()).throw(RuntimeError("x")))
        closers.add("three", lambda: order.append(3))
        failures = closers.close_all(self.messages.append)
        self.assertEqual(order, [3, 1])
        self.assertEqual(len(failures), 1)

    def test_keep_skips_guest_closers_only(self):
        order = []
        closers = framework.Closers()
        closers.add("host", lambda: order.append("host"))
        closers.add("guest", lambda: order.append("guest"), guest=True)
        self.assertEqual(closers.close_all(self.messages.append, keep=True), [])
        self.assertEqual(order, ["host"])

    def test_requirements_must_precede(self):
        with self.assertRaises(ValueError):
            Scenario("t", [Step("a", ok, ("b",)), Step("b", ok)])


class FakeRunner:
    """Records runner scripts; `responses` maps a substring to CommandResult."""

    def __init__(self, responses=None):
        self.scripts, self.uploads = [], {}
        self.responses = responses or {}
        self.instance, self.ipv4 = "nab12", "192.168.170.3"

    def sh(self, script, timeout=300, input_bytes=None):
        self.scripts.append(script)
        for needle, response in self.responses.items():
            if needle in script:
                return response
        return CommandResult(0, "")

    def upload(self, data, remote, mode="0600", timeout=600):
        self.uploads[remote] = data
        return "sha"

    def check(self, script, timeout=300, what=""):
        return self.sh(script).output


def make_state(root, **kwargs):
    context = components.RunContext(run_id="abcdef", checkout=root, run_dir=root, lima_home=root + "/a", network="n",
                                    env={"PATH": "/usr/bin"}, python=None, log=lambda *_a, **_k: None,
                                    record=mock.Mock())
    return seed_deploy.SeedDeployState(host=kwargs.pop("host", FakeHost()), context=context, source_root=root, **kwargs)


class SeedDeployTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)

    def test_missing_dns_seam_is_blocked_on_471(self):
        comp = mock.Mock(start_dns_acme=mock.Mock(side_effect=components.ComponentUnavailable("test DNS/ACME", ["#471"])))
        with self.assertRaises(Blocked) as caught:
            seed_deploy.step_dns_acme(make_state(self.root, comp=comp))
        self.assertIn("blocked: depends on #471", str(caught.exception))

    def test_seed_install_reports_unfinished_seed_wiring(self):
        state = make_state(self.root)
        with self.assertRaises(Blocked) as caught:
            seed_deploy.step_seed_install(state)
        self.assertEqual(caught.exception.issues, ("#471", "#484", "#485"))
        seed = Path(self.root, "modules/cli/Seed")
        seed.mkdir(parents=True)
        (seed / "SeedSim.cs").write_text('"--vps-simulator-ipv4" "--test-acme-directory" "--test-hetzner-api"')
        ca = Path(self.root, "directory-ca.pem")
        ca.write_bytes(b"CA")
        state.dns = SimpleNamespace(directory_url="https://acme.vps-sim.example.com:14000/dir",
                                    directory_ca={"path": str(ca)})
        state.target = {"serverId": "7", "ipv4": "192.168.170.9"}
        state.test_hetzner_api = "http://192.168.170.3:41000/v1/"
        state.remote_port = 1
        state.facts.update(archive_sha256="f" * 64)
        report = {"approval": "e" * 64, "result": "pending", "observation": {"progress": "awaiting_operator"}}
        state.runner = FakeRunner({"cat ": CommandResult(0, json.dumps(report)),
                                   "seed apply": CommandResult(10, "")})
        seed_deploy.step_seed_install(state)
        apply = next(s for s in state.runner.scripts if "bin/selfrun seed apply" in s)
        for flag in ("--vps-simulator-ipv4 192.168.170.9", "--test-acme-directory https://acme.vps-sim.example.com",
                     "--test-acme-directory-ca", "--test-hetzner-api http://192.168.170.3:41000/v1/",
                     "--approve " + "e" * 64):
            self.assertIn(flag, apply)
        self.assertEqual(state.runner.uploads[seed_deploy.WORKDIR + "/seed/acme-directory-ca.pem"], b"CA")

        report["observation"]["progress"] = "awaiting_dns_tls"
        state.runner.responses["cat "] = CommandResult(0, json.dumps(report))
        with self.assertRaisesRegex(StepFailed, "progress awaiting_dns_tls"):
            seed_deploy.step_seed_install(state)

    def test_test_ca_trust_installs_verified_root_on_runner_and_pinned_target(self):
        state = make_state(self.root)
        pem = b"-----BEGIN CERTIFICATE-----\nroot\n"
        root = Path(self.root, "issuer-root.pem")
        root.write_bytes(pem)
        state.dns = mock.Mock(verify_root=mock.Mock(return_value={"path": str(root),
                                                                  "sha256": hashlib.sha256(pem).hexdigest()}))
        state.target = {"ipv4": "192.168.170.9"}
        state.target_host_key = "ssh-ed25519 AAAAkey"
        state.runner = FakeRunner()
        state.runner.root = mock.Mock(return_value=b"")
        state.driver = mock.Mock()
        result = seed_deploy.step_test_ca_trust(state)
        state.runner.root.assert_called_once_with(seed_deploy.TRUST_SCRIPT, input_bytes=pem, timeout=120)
        # Later app VMs run the runtime agent, which must verify the test-CA control API.
        state.driver.run.set_test_ca.assert_called_once_with(pem)
        self.assertIn("later-vms", result["hosts"])
        self.assertEqual(state.runner.uploads[seed_deploy.WORKDIR + "/keys/target_known_hosts"],
                         b"192.168.170.9 ssh-ed25519 AAAAkey\n")
        hop = state.runner.scripts[-1]
        self.assertIn("StrictHostKeyChecking=yes", hop)
        self.assertIn("root@192.168.170.9", hop)
        state.runner.responses["root@"] = CommandResult(1, "")
        with self.assertRaisesRegex(StepFailed, "target"):
            seed_deploy.step_test_ca_trust(state)
        root.write_bytes(b"other")
        with self.assertRaisesRegex(StepFailed, "SHA256"):
            seed_deploy.step_test_ca_trust(state)

    def run_worker_trust(self, pem, sha, ids=("a" * 64,), status="running", bundle=b"PUBLIC-A\nPUBLIC-B\n",
                         fail=""):
        """Runs WORKER_TRUST_SCRIPT with real sh against a fake `docker` whose exec runs locally."""
        fake = Path(self.root, "fakebin")
        fake.mkdir(exist_ok=True)
        container = Path(self.root, "container")
        certs = container / "etc" / "ssl" / "certs"
        if not certs.exists():
            certs.mkdir(parents=True)
            (certs / "ca-certificates.crt").write_bytes(bundle)
        log = Path(self.root, "docker.log")
        (fake / "docker").write_text("""#!{py}
import os, subprocess, sys
a = sys.argv[1:]
open({log!r}, "a").write(" ".join(a[:2]) + "\\n")
if a[0] in os.environ.get("FAKE_FAIL", "").split(","):
    sys.exit(7)
if a[0] == "ps":
    print(os.environ["FAKE_IDS"].replace(",", "\\n"))
elif a[0] == "inspect":
    print(os.environ["FAKE_STATUS"])
elif a[0] == "exec":
    i = a.index("sh")
    args = [{root!r} + x if x.startswith("/etc/ssl/") else x for x in a[i:]]
    sys.exit(subprocess.run(args).returncode)
""".format(py=sys.executable, log=str(log), root=str(container)))
        (fake / "docker").chmod(0o700)
        env = dict(os.environ, PATH="{}:{}".format(fake, os.environ["PATH"]), FAKE_IDS=",".join(ids),
                   FAKE_STATUS=status, FAKE_FAIL=fail)
        run = subprocess.run(["sh", "-c", seed_deploy.WORKER_TRUST_SCRIPT, "sh", sha], input=pem, env=env,
                             capture_output=True, timeout=60)
        return run, certs / "ca-certificates.crt", log

    def test_worker_trust_script_appends_root_preserves_trust_and_restarts_only_owned_worker(self):
        pem = b"-----BEGIN CERTIFICATE-----\nroot\n-----END CERTIFICATE-----\n"
        sha = hashlib.sha256(pem).hexdigest()
        run, bundle, log = self.run_worker_trust(pem, sha)
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(run.stdout.decode().strip(), "worker=" + "a" * 12)
        self.assertEqual(bundle.read_bytes(), b"PUBLIC-A\nPUBLIC-B\n\n" + pem)
        self.assertEqual(log.read_text().splitlines(),
                         ["ps -a", "inspect -f", "exec -i", "restart -t", "inspect -f", "exec -u"])
        # Rerunning rebuilds from the image's original bundle instead of appending twice.
        run, bundle, _ = self.run_worker_trust(pem, sha)
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(bundle.read_bytes(), b"PUBLIC-A\nPUBLIC-B\n\n" + pem)

    def test_worker_trust_script_fails_closed_without_unique_running_worker_or_matching_root(self):
        pem = b"-----BEGIN CERTIFICATE-----\nroot\n-----END CERTIFICATE-----\n"
        sha = hashlib.sha256(pem).hexdigest()
        cases = [({"ids": ()}, 30, "found 0"), ({"ids": ("a" * 64, "b" * 64)}, 30, "found 2"),
                 ({"ids": ("selfrun-worker-1",)}, 31, "id"), ({"ids": ("a" * 12,)}, 31, "id"), ({"status": "exited"}, 32, "not running"),
                 ({"sha": "0" * 64}, 21, "hash mismatch"), ({"fail": "restart"}, 7, ""),
                 ({"fail": "exec"}, 7, "")]
        for options, code, message in cases:
            with self.subTest(options=options):
                Path(self.root, "docker.log").unlink(missing_ok=True)
                shutil.rmtree(Path(self.root, "container"), ignore_errors=True)
                run, bundle, log = self.run_worker_trust(pem, options.pop("sha", sha), **options)
                self.assertEqual(run.returncode, code, run.stderr)
                self.assertIn(message, run.stderr.decode())
                self.assertNotIn("worker=", run.stdout.decode())
                if code != 7:
                    self.assertEqual(bundle.read_bytes(), b"PUBLIC-A\nPUBLIC-B\n")
                    # A fresh hash mismatch removes only what it created.
                    self.assertFalse(Path(self.root, "container", seed_deploy.WORKER_TRUST_DIR.lstrip("/")).exists())
                    self.assertNotIn("restart", log.read_text())

    def test_worker_trust_script_refuses_missing_or_tampered_bundle(self):
        pem = b"-----BEGIN CERTIFICATE-----\nroot\n-----END CERTIFICATE-----\n"
        sha = hashlib.sha256(pem).hexdigest()
        run, _, log = self.run_worker_trust(pem, sha, bundle=b"")
        self.assertEqual(run.returncode, 20)
        self.assertNotIn("restart", log.read_text())
        shutil.rmtree(Path(self.root, "container"))
        self.run_worker_trust(pem, sha)
        bundle = Path(self.root, "container", "etc", "ssl", "certs", "ca-certificates.crt")
        installed = bundle.read_bytes()
        # Rerunning install over a tampered or extended bundle must neither rewrite it nor restart.
        for changed in (b"PUBLIC-A\n\n" + pem, installed + b"-----BEGIN CERTIFICATE-----\nextra\n"):
            with self.subTest(changed=changed[-12:]):
                bundle.write_bytes(changed)
                Path(self.root, "docker.log").unlink()
                run, _, log = self.run_worker_trust(pem, sha)
                self.assertEqual(run.returncode, 23, run.stderr)
                self.assertEqual(bundle.read_bytes(), changed)
                self.assertNotIn("restart", log.read_text())
        bundle.write_bytes(installed)
        state = Path(self.root, "container") / seed_deploy.WORKER_TRUST_DIR.lstrip("/")
        (state / "test-root.pem").write_bytes(b"swapped")
        run, _, log = self.run_worker_trust(pem, sha)
        self.assertEqual(run.returncode, 21, run.stderr)
        self.assertEqual(bundle.read_bytes(), installed)
        self.assertNotIn("restart", log.read_text())

    def test_worker_test_ca_trust_step_verifies_root_and_reports_container(self):
        state = make_state(self.root)
        pem = b"-----BEGIN CERTIFICATE-----\nroot\n"
        root = Path(self.root, "issuer-root.pem")
        root.write_bytes(pem)
        sha = hashlib.sha256(pem).hexdigest()
        state.dns = mock.Mock(verify_root=mock.Mock(return_value={"path": str(root), "sha256": sha}))
        state.target = {"ipv4": "192.168.170.9"}
        state.target_host_key = "ssh-ed25519 AAAAkey"
        state.runner = FakeRunner({"root@": CommandResult(0, "worker=" + "c" * 12)})
        result = seed_deploy.step_worker_test_ca_trust(state)
        self.assertEqual(result["worker_container"], "c" * 12)
        hop = state.runner.scripts[-1]
        self.assertIn("StrictHostKeyChecking=yes", hop)
        self.assertIn(sha, hop)
        self.assertIn("com.docker.compose.service=worker", hop)
        state.runner.responses["root@"] = CommandResult(30, "expected exactly one selfrun worker container, found 2")
        with self.assertRaisesRegex(StepFailed, "exit 30.*found 2"):
            seed_deploy.step_worker_test_ca_trust(state)
        state.runner.responses["root@"] = CommandResult(0, "")
        with self.assertRaisesRegex(StepFailed, "did not report"):
            seed_deploy.step_worker_test_ca_trust(state)
        root.write_bytes(b"other")
        with self.assertRaisesRegex(StepFailed, "SHA256"):
            seed_deploy.step_worker_test_ca_trust(state)

    def test_dns_records_publish_report_names_and_check_resolution(self):
        state = make_state(self.root)
        state.dns = mock.Mock()
        state.target = {"ipv4": "192.168.170.9"}
        state.runner = FakeRunner({"getent": CommandResult(0, "192.168.170.9")})
        seed_deploy.step_dns_records(state)
        state.dns.set_records.assert_called_once_with({seed_deploy.DOMAIN: "192.168.170.9",
                                                       "api." + seed_deploy.DOMAIN: "192.168.170.9"})
        state.runner.responses["getent"] = CommandResult(0, "10.0.0.1")
        with self.assertRaisesRegex(StepFailed, "does not resolve"):
            seed_deploy.step_dns_records(state)

    def test_owner_bootstrap_pipes_setup_token_over_pinned_ssh_and_reports_scopes(self):
        state = make_state(self.root)
        state.target = {"ipv4": "192.168.170.9"}
        state.target_host_key = "ssh-ed25519 AAAAkey"
        summary = {"organizationId": "org_1", "scopes": ["deployments:create"], "setup": "pending"}
        state.runner = FakeRunner({"owner.py bootstrap": CommandResult(0, "noise\n" + json.dumps(summary))})
        evidence = seed_deploy.step_owner_bootstrap(state)
        self.assertEqual(evidence["organization_id"], "org_1")
        self.assertIn(seed_deploy.WORKDIR + "/guest/owner.py", state.runner.uploads)
        script = state.runner.scripts[-1]
        self.assertIn("StrictHostKeyChecking=yes", script)
        self.assertIn("setupTokenFile", script)
        self.assertLess(script.index("root@192.168.170.9"), script.index("| python3 -B"))
        state.runner.responses["owner.py bootstrap"] = CommandResult(0, json.dumps({"scopes": ["apps:read"]}))
        with self.assertRaisesRegex(StepFailed, "deployments:create"):
            seed_deploy.step_owner_bootstrap(state)
        state.runner.responses["owner.py bootstrap"] = CommandResult(1, "HTTP 403 csrf_invalid")
        with self.assertRaisesRegex(StepFailed, "csrf_invalid"):
            seed_deploy.step_owner_bootstrap(state)

    def test_owner_client_sets_up_signs_in_and_keeps_secrets_private(self):
        from scenarios.guest import owner
        calls = []
        replies = {
            ("GET", "/api/account/setup"): {"state": "required"},
            ("POST", "/api/account/setup"): {},
            ("GET", "/api/account/flows/login/browser"): {"flow": {"id": "f1", "ui": {"nodes": [
                {"name": "csrf_token", "value": "c1"}]}}},
            ("POST", "/api/account/flows/login"): {"session": {"csrfToken": "x1"}},
            ("GET", "/api/me"): {"organizations": [{"id": "org_9", "role": "owner"}], "email": "api-key"},
            ("POST", "/api/cli-login-sessions"): {"sessionId": "s1"},
            ("POST", "/api/cli-login-sessions/s1/approve"): {},
            ("POST", "/api/cli-login-sessions/s1/exchange"): {"token": "tok-secret", "scopes": ["deployments:create"]},
        }

        def call(client, method, path, body=None, **kwargs):
            calls.append((method, path, body, kwargs, client.csrf))
            return replies[(method, path.split("?")[0])]

        secret_dir = Path(self.root, "owner")
        out = io.StringIO()
        with mock.patch.object(owner.Client, "call", call), mock.patch("sys.stdin", io.StringIO("setup-secret\n")), \
                mock.patch("sys.stdout", out):
            owner.main(["bootstrap", "--api", "https://api.x", "--console", "https://x", "--email", "o@x",
                        "--secret-dir", str(secret_dir)])
        setup = next(c for c in calls if c[:2] == ("POST", "/api/account/setup"))
        self.assertEqual(setup[2]["setupToken"], "setup-secret")
        approve = next(c for c in calls if c[1].endswith("/approve"))
        self.assertEqual((approve[2], approve[4]), ({"organizationId": "org_9"}, "x1"))
        self.assertEqual(calls[-1][3].get("token"), "tok-secret")
        self.assertEqual((secret_dir / "api-token").read_text(), "tok-secret")
        self.assertEqual((secret_dir / "api-token").stat().st_mode & 0o777, 0o600)
        self.assertNotIn("secret", out.getvalue())
        self.assertNotIn(setup[2]["password"], out.getvalue())
        self.assertEqual(json.loads(out.getvalue())["organizationId"], "org_9")

    def test_deploy_requires_routing_and_app_acme(self):
        with self.assertRaises(Blocked) as caught:
            seed_deploy.step_deploy_app(make_state(self.root))
        self.assertEqual(caught.exception.issues, ("#471", "#485"))

    def test_deploy_app_runs_cli_publishes_app_dns_and_hands_over_app(self):
        state = make_state(self.root)
        state.capabilities = mock.Mock()
        state.target = {"ipv4": "192.168.170.9", "serverId": "1"}
        state.dns = mock.Mock()
        marker = "vps-sim app " + state.seed_id[:12]
        prepared = {"organizationId": "org_1", "environmentId": "app_1", "applicationId": "appl_1",
                    "applicationSlug": "hello", "environmentName": "production", "planName": "VPS-SIM-ARM64"}
        none = {"status": None, "domains": []}
        pending = {"number": "1", "status": "deploying", "domains": [{"hostname": "hello.apps.x", "targetIp": None}]}
        done = dict(pending, status="succeeded", websiteUrl="https://hello.apps.x")
        state.runner = FakeRunner({"owner.py prepare": CommandResult(0, json.dumps(prepared)),
                                   "cat " + seed_deploy.APP_DEPLOY_EXIT: CommandResult(0, "1\n"),
                                   "curl": CommandResult(0, marker)})
        replies = iter([none])
        original = state.runner.sh
        stored = {}

        def sh(script, **kwargs):
            if "owner.py status" in script:
                stored["last"] = next(replies)
                return CommandResult(0, json.dumps(stored["last"]))
            if "cat " + seed_deploy.APP_DEPLOY_EXIT in script and stored.get("cli_exit"):
                return CommandResult(0, stored["cli_exit"] if stored["last"]["status"] == "succeeded" else "")
            if seed_deploy.APP_DATA_PATH in script:
                if "-X PUT" in script:
                    stored["value"] = kwargs["input_bytes"].decode()
                return CommandResult(0, stored.get("value", ""))
            return original(script, **kwargs)
        state.runner.sh = sh
        app = {"id": 2, "status": "running", "public_net": {"ipv4": {"ip": "192.168.170.10"}}}
        busy = [TimeoutError()]

        def busy_once(*args, **kwargs):
            if busy:
                raise busy.pop()
            return [{"id": 1}, app]
        with mock.patch.object(seed_deploy.time, "sleep"), \
                mock.patch.object(seed_deploy, "_emulator_servers", side_effect=busy_once):
            with self.assertRaisesRegex(StepFailed, "exited 1 before creating"):
                seed_deploy.step_deploy_app(state)
            stored["cli_exit"] = "0\n"
            replies = iter([none, pending, pending, pending, done])
            evidence = seed_deploy.step_deploy_app(state)
        launch = next(x for x in state.runner.scripts if "selfrun deploy" in x)
        self.assertIn("--environment production", launch)
        self.assertNotIn("tok", launch.replace("api-token", ""))
        config = state.runner.uploads[seed_deploy.APP_DIR + "/selfrun.yml"]
        self.assertIn(b"appId: appl_1\n", config)
        self.assertIn(b"buildMode: source", config)
        self.assertEqual(state.runner.uploads[seed_deploy.APP_DIR + "/www/index.html"], (marker + "\n").encode())
        state.dns.set_records.assert_called_with({seed_deploy.DOMAIN: "192.168.170.9",
                                                  "api." + seed_deploy.DOMAIN: "192.168.170.9",
                                                  "hello.apps.x": "192.168.170.10"})
        self.assertEqual((evidence["https_check"], evidence["app_servers"][0]["ipv4"]), ("ok", "192.168.170.10"))
        self.assertEqual(state.app, {"config_dir": seed_deploy.APP_DIR, "environment": "production",
                                     "hostname": "hello.apps.x", "data_path": seed_deploy.APP_DATA_PATH})
        self.assertEqual((evidence["data_roundtrip"], evidence["cli_exit"]), ("ok", "0"))
        state.runner.responses["curl"] = CommandResult(0, "other")
        replies = iter([done])
        with mock.patch.object(seed_deploy, "_emulator_servers", return_value=[app]):
            with self.assertRaisesRegex(StepFailed, "did not match"):
                seed_deploy.step_deploy_app(state)
        replies = iter([dict(done, status="failed", failureCode="health")])
        with mock.patch.object(seed_deploy, "_emulator_servers", return_value=[app]):
            with self.assertRaisesRegex(StepFailed, "failed: health"):
                seed_deploy.step_deploy_app(state)

    def test_deploy_app_reports_progress_stalls_and_failure_events(self):
        state = make_state(self.root)
        logs = []
        state.context.log = logs.append
        state.capabilities = mock.Mock()
        state.target = {"ipv4": "192.168.170.9", "serverId": "1"}
        state.dns = mock.Mock()
        prepared = {"organizationId": "org_1", "environmentId": "app_1", "applicationId": "appl_1",
                    "applicationSlug": "hello", "environmentName": "production", "planName": "VPS-SIM-ARM64"}
        queued = {"number": "1", "status": "provisioning", "eventCount": 1, "domains": [],
                  "events": [{"createdAt": "t1", "level": "info", "message": "Provisioning new Hetzner server"}]}
        canceled = dict(queued, eventCount=2, events=queued["events"] + [
            {"createdAt": "t2", "level": "info", "message": "Deployment phase 'resolve-provision' canceled in 40150 ms."}])
        failed = dict(canceled, status="failed", failureCode="worker_timeout", failureMessage="timed out")
        # None is a transient owner.py failure; the canceled phase event and a 6-minute silence are not terminal.
        replies = iter([queued, None, canceled] + [canceled] * 40 + [failed])
        clock = [0.0]
        state.runner = FakeRunner({"owner.py prepare": CommandResult(0, json.dumps(prepared))})
        original = state.runner.sh

        def sh(script, **kwargs):
            if "owner.py status" in script:
                reply = next(replies)
                return CommandResult(1, "status 503") if reply is None else CommandResult(0, json.dumps(reply))
            return original(script, **kwargs)

        def sleep(seconds):
            clock[0] += seconds
        state.runner.sh = sh
        with mock.patch.object(seed_deploy.time, "sleep", sleep), \
                mock.patch.object(seed_deploy.time, "monotonic", lambda: clock[0]):
            with self.assertRaises(StepFailed) as caught:
                seed_deploy.step_deploy_app(state)
        message = str(caught.exception)
        self.assertIn("failed: worker_timeout timed out", message)
        self.assertIn("'resolve-provision' canceled", message)
        self.assertTrue(any("status poll failed (1/3)" in line for line in logs))
        self.assertTrue(any(line.endswith("canceled in 40150 ms.") and "event t2" in line for line in logs))
        heartbeats = [line for line in logs if "no status change or new event" in line]
        self.assertTrue(heartbeats and "possible stall" not in heartbeats[0])
        self.assertTrue(any("possible stall: deployment 1 still provisioning" in line for line in heartbeats))
        self.assertLessEqual(len(heartbeats), 9)

    def test_value_cgi_stores_put_body_with_busybox_http_content_length(self):
        store = os.path.join(self.root, "value")
        script = seed_deploy.APP_VALUE_CGI.replace("/data/sqlite/vps-sim-value", store)
        self.assertNotEqual(script, seed_deploy.APP_VALUE_CGI)

        def cgi(method, body=b"", **env):
            return subprocess.run(["/bin/sh", "-c", script], input=body, capture_output=True, timeout=10,
                                  env=dict({"PATH": "/usr/bin:/bin", "REQUEST_METHOD": method}, **env)).stdout

        # BusyBox httpd sets HTTP_CONTENT_LENGTH (not CONTENT_LENGTH) for PUT; trailing stdin is not stored.
        self.assertEqual(cgi("PUT", b"abcXYZ", HTTP_CONTENT_LENGTH="3"), b"Status: 204 No Content\r\n\r\n")
        self.assertEqual(cgi("GET"), b"Content-Type: text/plain\r\n\r\nabc")
        self.assertEqual(cgi("PUT", b"de", CONTENT_LENGTH="2"), b"Status: 204 No Content\r\n\r\n")
        self.assertEqual(cgi("PUT", b"zz"), b"Status: 411 Length Required\r\n\r\n")
        self.assertEqual(cgi("PUT", b"zz", HTTP_CONTENT_LENGTH="2; x"), b"Status: 411 Length Required\r\n\r\n")
        self.assertEqual(cgi("GET"), b"Content-Type: text/plain\r\n\r\nde")

    def test_owner_status_reports_bounded_redacted_events(self):
        from scenarios.guest import owner
        Path(self.root, "api-token").write_text("tok\n")
        secret = "A" * 48
        events = [{"createdAt": str(i), "level": "info", "message": "step {}".format(i)} for i in range(8)]
        events[-1]["message"] = ("Bearer abc.def token=xyz owner@example.com key " + secret + " " + "x " * 400)
        quoted = {'{"password":"short-secret"}': "short-secret", '{"token": "two word-token"}': "word-token",
                  "{'client_secret': 'a b'}": "a b", 'ctx {\\"api_key\\": \\"esc val\\"} end': "esc val",
                  '{"credential":"x \\" y"}': "y\""}
        for event, message in zip(events[3:7], quoted):
            event["message"] = message
        replies = {"/api/me": {"organizations": [{"id": "org_1"}]}, "/api/deployments": [{"number": "1", "createdAt": "a"}],
                   "/api/deployments/1": {"number": "1", "status": "failed", "failureMessage": "password: hunter2"},
                   "/api/domains": [], "/api/deployments/1/events": events}
        out = io.StringIO()
        with mock.patch.object(owner.Client, "call", lambda c, m, path, *a, **k: replies[path.split("?")[0]]), \
                mock.patch("sys.stdout", out):
            owner.main(["status", "--api", "https://api.x", "--console", "https://x", "--email", "o@x",
                        "--secret-dir", self.root, "--environment", "app_1"])
        report = json.loads(out.getvalue())
        self.assertEqual((report["eventCount"], [e["createdAt"] for e in report["events"]]), (8, ["3", "4", "5", "6", "7"]))
        last = report["events"][-1]["message"]
        for leaked in ("abc.def", "xyz", "owner@example.com", secret, "hunter2"):
            self.assertNotIn(leaked, last + report["failureMessage"])
        for event, leaked in zip(report["events"][:4], quoted.values()):
            self.assertNotIn(leaked, event["message"])
            self.assertIn("<redacted>", event["message"])
        self.assertTrue(report["events"][3]["message"].endswith("} end"))
        self.assertLessEqual(len(last), owner.EVENT_CHARS)

    def test_owner_prepare_names_plan_and_uses_sqlite(self):
        from scenarios.guest import owner
        calls = []
        replies = {
            ("GET", "/api/providers"): [{"id": "pa_1", "providerType": "hetzner"}],
            ("GET", "/api/plans"): [],
            ("POST", "/api/plans"): {"id": "plan_1", "name": "VPS-SIM-ARM64"},
            ("GET", "/api/apps"): [],
            ("POST", "/api/apps"): {"id": "a1", "slug": "hello", "defaultEnvironmentId": "env_1"},
        }

        def call(client, method, path, body=None, **kwargs):
            calls.append((method, path.split("?")[0], body))
            return replies[(method, path.split("?")[0])]

        out = io.StringIO()
        with mock.patch.object(owner.Client, "call", call), mock.patch.object(owner, "login"), \
                mock.patch.object(owner, "secret_file", return_value="pw"), \
                mock.patch.object(owner, "owned_organization", return_value="org_1"), mock.patch("sys.stdout", out):
            owner.main(["prepare", "--api", "https://api.x", "--console", "https://x", "--email", "o@x",
                        "--secret-dir", self.root])
        app = next(body for method, path, body in calls if (method, path) == ("POST", "/api/apps"))
        self.assertEqual(app["initialEnvironment"], {"name": "production", "plan": "VPS-SIM-ARM64", "database": "sqlite"})
        summary = json.loads(out.getvalue())
        self.assertEqual((summary["applicationSlug"], summary["environmentId"], summary["environmentName"]),
                         ("hello", "env_1", "production"))

    def test_dirty_source_and_non_arm_cli_fail(self):
        host = FakeHost({("git", "-C", self.root, "rev-parse"): Result(0, "a" * 40 + "\n"),
                         ("git", "-C", self.root, "status"): Result(0, " M file\n")})
        with self.assertRaisesRegex(StepFailed, "uncommitted"):
            seed_deploy.step_source(make_state(self.root, host=host))
        cli_path = os.path.join(self.root, "selfrun")
        header = bytearray(64)
        header[:5] = b"\x7fELF\x02"
        header[18:20] = (0x3E).to_bytes(2, "little")  # x86-64
        Path(cli_path).write_bytes(bytes(header))
        state = make_state(self.root, runner_cli=cli_path)
        with self.assertRaisesRegex(StepFailed, "aarch64"):
            seed_deploy.step_build_cli(state)
        header[18:20] = (0xB7).to_bytes(2, "little")
        Path(cli_path).write_bytes(bytes(header))
        self.assertEqual(seed_deploy.step_build_cli(state)["elf"], "aarch64")

    def test_linux_kvm_host_selects_x86_catalog_runtime_and_elf(self):
        cli_path = os.path.join(self.root, "selfrun")
        header = bytearray(64)
        header[:5] = b"\x7fELF\x02"
        header[18:20] = (0xB7).to_bytes(2, "little")
        Path(cli_path).write_bytes(bytes(header))
        state = make_state(self.root, runner_cli=cli_path, host=FakeHost(system="Linux", machine="x86_64"))
        with self.assertRaisesRegex(StepFailed, "x86_64"):
            seed_deploy.step_build_cli(state)
        header[18:20] = (0x3E).to_bytes(2, "little")
        Path(cli_path).write_bytes(bytes(header))
        self.assertEqual(seed_deploy.step_build_cli(state)["elf"], "x86_64")
        config = seed_deploy._config(state, initial=True)
        self.assertEqual((config["architecture"], config["size"]), ("linux/amd64", "cx23"))
        runner = FakeRunner({"owner.py": CommandResult(0, "{}")})
        state.runner = runner
        seed_deploy._owner(state, "identity")
        self.assertIn("--sku cx23 --build-platform linux/amd64", runner.scripts[-1])

    def test_unsupported_host_has_no_guest_platform(self):
        with self.assertRaisesRegex(Exception, "unsupported"):
            make_state(self.root, host=FakeHost(system="Linux", machine="aarch64"))

    def test_seed_plan_uses_simulator_endpoint_and_records_approval(self):
        report = {"approval": "d" * 64, "result": "planned", "classification": "absent", "target": None}
        runner = FakeRunner({"cat ": CommandResult(0, json.dumps(report))})
        state = make_state(self.root)
        state.runner, state.remote_port = runner, 40123
        state.facts.update(archive_sha256="f" * 64, source_revision="a" * 40)
        evidence = seed_deploy.step_seed_plan(state)
        self.assertEqual(state.facts["approval"], "d" * 64)
        seed_cmd = next(s for s in runner.scripts if "bin/selfrun seed plan" in s)
        self.assertIn("SELFRUN_VPS_SIM_HETZNER_API=http://127.0.0.1:40123/v1/", seed_cmd)
        for flag in ("--new-seed", "--local-source", "--source-sha256 " + "f" * 64, "--credential-file"):
            self.assertIn(flag, seed_cmd)
        config = json.loads(runner.uploads[seed_deploy.WORKDIR + "/seed/config.json"])
        self.assertEqual((config["provider"], config["architecture"], config["size"]), ("hetzner", "linux/arm64", "cax11"))
        self.assertIn("initialCreationIntent", config)
        self.assertNotIn("providerCredential", config)
        self.assertEqual(evidence["exit"], 0)

    def test_seed_create_accepts_handoff_pause_and_binds_target(self):
        report = {"result": "pending", "target": {"id": "7", "address": "192.168.170.9", "image": "ubuntu-24.04"}}
        runner = FakeRunner({"bin/selfrun": CommandResult(10, ""), "cat ": CommandResult(0, json.dumps(report))})
        state = make_state(self.root)
        state.runner, state.remote_port = runner, 1
        state.facts.update(archive_sha256="f" * 64, approval="d" * 64)
        booting = {"id": 7, "status": "initializing", "public_net": {"ipv4": {"ip": None}}}
        running = {"id": 7, "status": "running", "public_net": {"ipv4": {"ip": "192.168.170.9"}}}
        with mock.patch.object(seed_deploy, "_emulator_servers", side_effect=[[booting], [running]]), \
                mock.patch.object(seed_deploy.time, "sleep") as sleep:
            evidence = seed_deploy.step_seed_create(state)
        sleep.assert_called_once()
        self.assertIn("boot_wait_seconds", evidence)
        self.assertEqual(state.target, {"serverId": "7", "ipv4": "192.168.170.9", "image": "ubuntu-24.04"})
        report["target"] = {}
        runner.responses["cat "] = CommandResult(0, json.dumps(report))
        with mock.patch.object(seed_deploy, "_emulator_servers", return_value=[running]):
            seed_deploy.step_seed_create(state)
        self.assertEqual(state.target["serverId"], "7")
        with mock.patch.object(seed_deploy, "_emulator_servers", return_value=[dict(running, status="off")]):
            with self.assertRaisesRegex(StepFailed, "is off"):
                seed_deploy.step_seed_create(state)

    def test_seed_plan_failure_carries_reasons(self):
        runner = FakeRunner({"bin/selfrun": CommandResult(2, "Invalid domain"),
                             "cat ": CommandResult(0, json.dumps({"reasons": ["bad"], "result": "blocked"}))})
        state = make_state(self.root)
        state.runner, state.remote_port = runner, 1
        state.facts.update(archive_sha256="f" * 64)
        with self.assertRaisesRegex(StepFailed, "bad"):
            seed_deploy.step_seed_plan(state)


    def test_emulator_private_relay_is_recorded_and_feeds_install(self):
        runner = FakeRunner({"curl": CommandResult(0, "200")})
        state = make_state(self.root, port_picker=lambda: 41000)
        state.runner, state.remote_port = runner, 40123
        evidence = seed_deploy.step_emulator_private(state)
        self.assertEqual(evidence["test_hetzner_api"], "http://192.168.170.3:41000/v1/")
        state.context.record.assert_called_once_with({"kind": "guest-endpoint", "role": "emulator-relay",
                                                     "instance": "nab12", "url": evidence["test_hetzner_api"]})
        self.assertIn("relay.py 192.168.170.3 41000 40123", "\n".join(runner.scripts))
        self.assertIn(seed_deploy.WORKDIR + "/relay.py", runner.uploads)
        self.assertEqual([c.key for c in capabilities.missing(self.root, ["seed-test-hetzner"])],
                         ["seed-test-hetzner"])


class FakeEmulator:
    """`path -> body`; a missing path answers 404 like the emulator."""

    def __init__(self, routes):
        self.routes = routes

    def __call__(self, path):
        body = self.routes.get(path)
        return {"status": 404, "body": {}} if body is None else {"status": 200, "body": body}


def server(server_id, ip, image_id=1, status="running"):
    return {"id": server_id, "status": status, "image": {"id": image_id},
            "public_net": {"ipv4": {"id": 7, "ip": ip}}}


def primary(assignee, auto_delete=False):
    return {"primary_ip": {"id": 7, "ip": "192.168.170.20", "assignee_id": assignee, "auto_delete": auto_delete}}


class SleepWakeTests(unittest.TestCase):
    APP = {"config_dir": "/home/simops/sim/app", "environment": "production", "hostname": "web.apps.test",
           "data_path": "/data"}

    def setUp(self):
        self._tmp = scratch_dir()
        self.addCleanup(self._tmp.cleanup)
        self.root = os.path.realpath(self._tmp.name)
        self.emulator = FakeEmulator({})
        self.runner = FakeRunner({"-X PUT": CommandResult(0, "\n204"),
                                  "https://web.apps.test/data": CommandResult(0, "m" * 32 + "\n200"),
                                  "https://web.apps.test/": CommandResult(0, "<html>\n200"),
                                  "bin/selfrun environments": CommandResult(0, "done")})
        context = components.RunContext(run_id="abcdef", checkout=self.root, run_dir=self.root,
                                        lima_home=self.root + "/a", network="n", env={}, python=None,
                                        log=lambda *_a, **_k: None, record=mock.Mock())
        self.state = sleep_wake.SleepWakeState(host=FakeHost(), context=context, source_root=self.root,
                                               emulator_api=self.emulator)
        self.state.runner = self.runner
        self.state.target = {"serverId": "1", "ipv4": "192.168.170.9"}
        self.state.app = dict(self.APP)

    def test_registered_after_seed_deploy_and_blocked_without_app_handoff(self):
        self.assertIs(sleep_wake, registry()["sleep-wake"])
        names = [step.name for step in sleep_wake.build().steps]
        self.assertEqual([step.name for step in seed_deploy.STEPS], names[:len(seed_deploy.STEPS)])
        self.assertEqual(("deploy-app",), sleep_wake.STEPS[len(seed_deploy.STEPS)].requires)
        self.state.app = {"environment": "production"}
        with self.assertRaises(Blocked) as blocked:
            sleep_wake.step_app_data(self.state)
        self.assertEqual(("#475",), tuple(blocked.exception.issues))

    def test_sleep_and_wake_assert_snapshot_retained_ip_https_and_data(self):
        routes = self.emulator.routes
        routes["servers"] = {"servers": [server(1, "192.168.170.9"), server(2, "192.168.170.20")]}
        routes["primary_ips/7"] = primary(2)
        with mock.patch.object(sleep_wake.secrets, "token_hex", return_value="m" * 32):
            data = sleep_wake.step_app_data(self.state)
        self.assertEqual((2, "192.168.170.20"), (data["server_id"], data["ipv4"]))
        self.assertNotIn("m" * 32, json.dumps(data))
        put = next(script for script in self.runner.scripts if "-X PUT" in script)
        self.assertIn("--resolve web.apps.test:443:192.168.170.20", put)
        self.assertIn("--cacert", put)

        self.assertFalse(sleep_wake.step_sleep_policy(self.state)["primary_ip"]["auto_delete"])
        update = self.runner.scripts[-1]
        self.assertIn("environments update production --sleep-after 1h", update)
        self.assertIn('SELFRUN_TOKEN="$(cat /home/simops/sim/owner/api-token)"', update)
        self.assertIn("SELFRUN_API_URL=https://api." + seed_deploy.DOMAIN, update)

        routes["primary_ips/7"] = primary(None)
        routes["images?type=snapshot"] = {"images": [
            {"id": 40, "status": "available", "created_from": {"id": 2}, "image_size": 1.9},
            {"id": 41, "status": "available", "created_from": {"id": 99}}]}
        slept = sleep_wake.step_sleep(self.state)
        self.assertEqual((40, True), (slept["snapshot"]["id"], slept["server_deleted"]))

        routes["primary_ips/7"] = primary(3)
        routes["servers/3"] = {"server": server(3, "192.168.170.20", image_id=40)}
        self.assertTrue(sleep_wake.step_wake(self.state)["same_ipv4"])
        woken = sleep_wake.step_app_after_wake(self.state)
        self.assertEqual((200, True), (woken["https"], woken["data_persisted"]))

    def test_data_reads_require_successful_curl_and_exact_response(self):
        self.emulator.routes["servers"] = {"servers": [server(1, "192.168.170.9"),
                                                        server(2, "192.168.170.20")]}
        self.state.primary_ip = {"id": 7, "ip": "192.168.170.20"}
        self.state.marker = "m" * 32
        good = {"exit": 0, "http": "200", "body": self.state.marker}
        for step in (sleep_wake.step_app_data, sleep_wake.step_app_after_wake):
            for read in (dict(good, exit=7), dict(good, http="500"), dict(good, body=good["body"] + " ")):
                with self.subTest(step=step.__name__, read=read), \
                     mock.patch.object(sleep_wake.secrets, "token_hex", return_value=self.state.marker), \
                     mock.patch.object(sleep_wake, "_app_https", side_effect=[good, read]):
                    with self.assertRaises(StepFailed):
                        step(self.state)

    def test_sleep_and_wake_fail_on_provider_mismatches(self):
        routes = self.emulator.routes
        self.state.app_server_id, self.state.primary_ip, self.state.snapshot_id = 2, {"id": 7, "ip": "192.168.170.20"}, 40
        routes["servers/2"] = {"server": server(2, "192.168.170.20")}
        with self.assertRaisesRegex(StepFailed, "still exists"):
            sleep_wake.step_sleep(self.state)
        del routes["servers/2"]
        routes["images?type=snapshot"] = {"images": [{"id": 40, "status": "available", "created_from": {"id": 2}}]}
        routes["primary_ips/7"] = primary(None, auto_delete=True)
        with self.assertRaisesRegex(StepFailed, "not retained"):
            sleep_wake.step_sleep(self.state)
        routes["primary_ips/7"] = primary(3)
        routes["servers/3"] = {"server": server(3, "192.168.170.20", image_id=1)}
        with self.assertRaisesRegex(StepFailed, "sleep snapshot"):
            sleep_wake.step_wake(self.state)
        self.runner.responses = {"bin/selfrun environments": CommandResult(5, "Environment wake failed")}
        with self.assertRaisesRegex(StepFailed, "wake failed"):
            sleep_wake.step_wake(self.state)


class RunnerVmTests(unittest.TestCase):
    def test_sh_parses_exit_marker_and_upload_verifies_hash(self):
        run = mock.Mock()
        run._ssh.return_value = b"hello\n\n__vps_sim_rc=7\n"
        runner = RunnerVm(run, "nab12", "192.168.170.3")
        self.assertEqual(runner.sh("false"), CommandResult(7, "hello"))
        run._ssh.return_value = b"0000 /x\n__vps_sim_rc=0\n"
        with self.assertRaisesRegex(StepFailed, "hash mismatch"):
            runner.upload(b"data", "/home/simops/sim/x")


class FakeModule:
    """A scenario module whose single step is blocked."""

    @staticmethod
    def build():
        return Scenario("fake", [Step("needs-dns", lambda _: (_ for _ in ()).throw(Blocked(["#471"])))])

    class State:
        def __init__(self, **_kwargs):
            self.closers = framework.Closers()


class CliScenarioTests(unittest.TestCase):
    def test_run_creates_run_tears_down_and_exits_blocked(self):
        with scratch_dir() as tmp:
            run_dir = os.path.join(tmp, "run")
            os.mkdir(run_dir)
            manifest = {"run_id": "abcdef", "checkout": tmp, "run_dir": {"path": run_dir},
                        "lima_home": {"path": tmp + "/a"}, "network": "n"}
            store = mock.Mock(host=FakeHost())
            store.cleanup_guard.return_value = contextlib.nullcontext()
            store.create.return_value = manifest
            store.teardown.return_value = mock.Mock(ok=True, removed=["directory lima-home"], failures=[])
            passed = mock.Mock(failed=False, facts={})
            host = FakeHost({("git", "-C"): Result(0, tmp + "\n")})
            out = io.StringIO()
            with mock.patch.object(cli, "_scenarios", return_value={"fake": FakeModule}), \
                    mock.patch.object(cli.doctor, "run_doctor", return_value=passed), \
                    mock.patch.object(cli, "_store", return_value=store), \
                    contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
                code = cli.main(["--checkout", tmp, "run", "fake"], host=host)
            self.assertEqual(code, cli.EXIT_NOT_IMPLEMENTED)
            store.teardown.assert_called_once_with("abcdef")
            evidence = json.loads(Path(run_dir, "scenario-fake.json").read_text())
            self.assertEqual(evidence["status"], "blocked")
            self.assertEqual(evidence["blocked_on"], ["#471"])
            self.assertTrue(evidence["teardown"]["ok"])
            self.assertIn("first blocker: needs-dns", out.getvalue())


if __name__ == "__main__":
    unittest.main()
