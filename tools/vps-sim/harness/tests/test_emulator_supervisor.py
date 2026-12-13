# SPDX-License-Identifier: MPL-2.0
"""No-VM tests for the opt-in supervised emulator (#547). They start real
detached service processes with the fake driver and always stop them."""

import base64
import http.client
import json
import os
import secrets
import signal
import stat
import subprocess
import sys
import time
import unittest
from unittest import mock

from support import TOOLS_DIR, scratch_dir
from harness import components, emulator_supervisor as supervisor, runs
from harness.checkout import Checkout
from harness.system import Host

import emulator_service as service  # noqa: E402
from hetzner import TOKEN  # noqa: E402

_WIRE = b"".join(len(part).to_bytes(4, "big") + part for part in (b"ssh-ed25519", bytes(range(32))))
KEY = "ssh-ed25519 " + base64.b64encode(_WIRE).decode() + " synthetic"
SERVER = {"name": "s1", "location": "fsn1", "server_type": "cax11", "image": "ubuntu-24.04",
          "user_data": "#cloud-config\n# synthetic-user-data-marker\n"}


def read(path):
    with open(path, encoding="utf-8") as handle:
        return handle.read()


def make_run(root, run_id=None):
    store = runs.RunStore(Host(), Checkout(root))
    os.makedirs(store.runs_root, 0o700, exist_ok=True)
    run_id = run_id or secrets.token_hex(3)
    run_dir = store.run_dir(run_id)
    os.mkdir(run_dir, 0o700)
    manifest = {"schema": runs.SCHEMA, "run_id": run_id, "checkout": root, "run_dir": dict(path=run_dir, **runs._identity(run_dir)),
                "lima_home": None, "resources": [], "state": "isolated"}
    runs._write_private(store.manifest_path(run_id), json.dumps(manifest))
    return store, context_for(store, run_id)


def save(store, manifest):
    """Rewrite a manifest under its lock (#546 manifest transactions)."""
    with store._manifest_lock(manifest["run_id"]):
        store._save_locked(manifest)


def context_for(store, run_id):
    """A fresh context per (simulated) scenario process, reloading the manifest like `_context`."""
    manifest = store.load(run_id)
    return components.RunContext(run_id=run_id, checkout=store.checkout.root, run_dir=store.run_dir(run_id),
                                 lima_home="", network="", env={}, python=sys.executable, log=lambda _: None,
                                 record=lambda resource: store.record(manifest, resource))


def call(url, method, path, body=None, token=TOKEN):
    port = int(url.rsplit(":", 1)[1].split("/", 1)[0])
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
    headers = {"Authorization": "Bearer " + token}
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    try:
        connection.request(method, "/v1/" + path if not path.startswith("/") else path, body=data, headers=headers)
        response = connection.getresponse()
        raw = response.read()
        return response.status, json.loads(raw) if raw else None
    finally:
        connection.close()


def wait_for(predicate, timeout=10.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.05)
    raise AssertionError("condition not reached")


def parent_main(root, run_id):
    """Scenario-process stand-in: start, mutate, then block in a slow request until killed."""
    store = runs.RunStore(Host(), Checkout(root))
    handle = components.start_supervised_emulator(context_for(store, run_id))
    call(handle.url, "POST", "ssh_keys", {"name": "k", "public_key": KEY})
    status, created = call(handle.url, "POST", "servers", dict(SERVER, ssh_keys=[1]))
    assert status == 201
    call(handle.url, "POST", "/__vps-sim/faults",
         {"faults": [{"method": "POST", "path": "/v1/servers", "kind": "delay", "seconds": 1.5}]})
    print(json.dumps({"url": handle.url, "pid": handle.pid}), flush=True)
    call(handle.url, "POST", "servers", dict(SERVER, name="s2"))
    time.sleep(60)


class SupervisedEmulatorTests(unittest.TestCase):
    def setUp(self):
        self._tmp = scratch_dir()
        self.root = os.path.realpath(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(self._kill_leftovers)

    def _kill_leftovers(self):
        runs_root = os.path.join(self.root, ".local", "artifacts", "vps-sim")
        for run_id in os.listdir(runs_root) if os.path.isdir(runs_root) else ():
            state_dir = os.path.join(runs_root, run_id, service.DIRECTORY)
            try:
                identity = service.read_private_json(os.path.join(state_dir, service.IDENTITY))
            except service.PrivateFileError:
                continue
            pid = identity.get("pid")
            if isinstance(pid, int) and supervisor._lock_held(state_dir):
                current = supervisor.fingerprint(pid) or ""
                if identity["instance_id"] in current:
                    os.kill(pid, signal.SIGKILL)
                    wait_for(lambda: not supervisor._lock_held(state_dir))

    def start(self, run_id=None):
        store, context = make_run(self.root, run_id)
        return store, context, components.start_supervised_emulator(context)

    def test_start_binds_identity_manifest_and_private_artifacts(self):
        store, context, handle = self.start()
        self.assertRegex(handle.url, r"^http://127\.0\.0\.1:[0-9]+/v1/$")
        self.assertNotEqual(handle.pid, os.getpid())
        [record] = [r for r in store.load(context.run_id)["resources"] if r.get("role") == supervisor.ROLE]
        self.assertEqual((record["kind"], record["pid"], record["instance_id"], record["url"]),
                         ("process", handle.pid, handle.instance_id, handle.url))
        self.assertIn(handle.instance_id, record["fingerprint"])
        self.assertEqual(record["fingerprint"], store.process_fingerprint(handle.pid))
        self.assertEqual(stat.S_IMODE(os.stat(handle.state_dir).st_mode), 0o700)
        for name in (service.SECRET, service.IDENTITY, service.STATE, service.LOCK, service.LOG):
            self.assertEqual(stat.S_IMODE(os.stat(os.path.join(handle.state_dir, name)).st_mode), 0o600, name)
        self.assertEqual(handle.readiness()["status"], "ready")
        self.assertEqual(call(handle.url, "GET", "locations")[0], 200)
        self.assertEqual(call(handle.url, "GET", "locations", token="wrong")[0], 401)
        self.assertEqual(call(handle.url, "GET", service.CONTROL + "?challenge=" + "0" * 32, token="x")[0], 401)
        call(handle.url, "POST", "ssh_keys", {"name": "k", "public_key": KEY})
        call(handle.url, "POST", "servers", dict(SERVER, ssh_keys=[1]))
        secret = service.read_private(os.path.join(handle.state_dir, service.SECRET)).decode().strip()
        for name in (service.IDENTITY, service.STATE, service.LOG):
            text = read(os.path.join(handle.state_dir, name))
            for forbidden in (secret, KEY.split()[1], "synthetic-user-data-marker"):
                self.assertNotIn(forbidden, text, name)
        self.assertNotIn(secret, read(store.manifest_path(context.run_id)))
        self.assertEqual(handle.stop(), "stopped")

    def test_state_and_operations_survive_parent_interruption_and_reattach_is_writable(self):
        store, context = make_run(self.root)
        code = ("import sys; sys.path[:0] = [{!r}, {!r}]; import test_emulator_supervisor as t; "
                "t.parent_main({!r}, {!r})").format(os.path.dirname(os.path.abspath(__file__)), str(TOOLS_DIR),
                                                     self.root, context.run_id)
        parent = subprocess.Popen([sys.executable, "-B", "-c", code], stdout=subprocess.PIPE,
                                  start_new_session=True)
        try:
            started = json.loads(parent.stdout.readline())
            # The delay fault is consumed when the s2 create arrives: it is now in flight.
            wait_for(lambda: not call(started["url"], "GET", "/__vps-sim/faults")[1]["faults"])
        finally:
            os.killpg(parent.pid, signal.SIGKILL)  # the whole scenario process group, like a crash
            parent.wait()
            parent.stdout.close()
        handle = supervisor.attach(context_for(store, context.run_id))
        self.assertEqual((handle.url, handle.pid), (started["url"], started["pid"]))

        def servers():
            _, body = call(handle.url, "GET", "servers")
            return sorted(s["name"] for s in body["servers"]) == ["s1", "s2"] and body["servers"]
        listed = wait_for(servers)
        self.assertTrue(all(s["status"] == "running" for s in listed))
        status, action = call(handle.url, "POST", "servers/1/actions/poweroff")
        self.assertEqual(status, 201)
        wait_for(lambda: call(handle.url, "GET", "actions/{}".format(action["action"]["id"]))[1]["action"]
                 ["status"] == "success")
        document = handle.state()
        state = document["state"]
        self.assertEqual([s["name"] for s in state["servers"]], ["s1", "s2"])
        self.assertEqual([k["name"] for k in state["ssh_keys"]], ["k"])
        self.assertTrue(all(a["status"] == "success" for a in state["actions"]))
        self.assertEqual(len(state["primary_ips"]), 2)
        self.assertFalse(any(state["unsettled"].values()))
        self.assertEqual(supervisor.inspect(context)["status"], "ready")
        self.assertEqual(handle.stop(), "stopped")
        self.assertEqual(supervisor.inspect(context)["status"], "stopped")

    def test_emulator_loss_fails_closed_and_is_never_restarted_empty(self):
        store, context, handle = self.start()
        call(handle.url, "POST", "servers", SERVER)
        os.kill(handle.pid, signal.SIGKILL)
        wait_for(lambda: not supervisor._lock_held(handle.state_dir))
        with self.assertRaises(supervisor.EmulatorLost):
            supervisor.attach(context_for(store, context.run_id))
        self.assertTrue(os.path.exists(os.path.join(handle.state_dir, service.LOST)))
        self.assertEqual(supervisor.inspect(context)["status"], "lost")
        with self.assertRaises(supervisor.SupervisorError):
            components.start_supervised_emulator(context_for(store, context.run_id))
        self.assertFalse(supervisor._lock_held(handle.state_dir))
        state = json.loads(read(os.path.join(handle.state_dir, service.STATE)))["state"]
        self.assertEqual([s["name"] for s in state["servers"]], ["s1"])  # evidence kept, nothing deleted
        with self.assertRaises(supervisor.EmulatorLost):
            handle.stop()
        # A service started by hand over the existing state refuses instead of serving empty state.
        refused = subprocess.run([sys.executable, "-B", supervisor.SERVICE_PATH, "--state-dir", handle.state_dir,
                                  "--run-id", context.run_id, "--instance-id", secrets.token_hex(16),
                                  "--driver", "fake"], capture_output=True, timeout=30)
        self.assertEqual(refused.returncode, 4)

    def test_replaced_process_identity_is_lost(self):
        store, context, handle = self.start()
        manifest = store.load(context.run_id)
        [record] = [r for r in manifest["resources"] if r.get("role") == supervisor.ROLE]
        record["fingerprint"] = "Mon Jan  1 00:00:00 2024 /usr/bin/other"
        save(store, manifest)
        with self.assertRaises(supervisor.EmulatorLost):
            supervisor.attach(context_for(store, context.run_id))
        self.assertEqual(supervisor.inspect(context)["status"], "lost")

    def test_stale_identity_and_foreign_listener_are_refused(self):
        store, context, handle = self.start()
        _, other_context, other = self.start()
        identity_path = os.path.join(handle.state_dir, service.IDENTITY)
        original = service.read_private(identity_path)
        identity = json.loads(original)
        service.write_private(identity_path, service.encode(dict(identity, instance_id="f" * 32)))
        with self.assertRaisesRegex(supervisor.SupervisorError, "does not match the run manifest"):
            supervisor.attach(context_for(store, context.run_id))
        # Point identity and manifest at another run's listener: its proof does not verify.
        service.write_private(identity_path, service.encode(dict(identity, url=other.url)))
        manifest = store.load(context.run_id)
        [record] = [r for r in manifest["resources"] if r.get("role") == supervisor.ROLE]
        record["url"] = other.url
        save(store, manifest)
        with self.assertRaisesRegex(supervisor.SupervisorError, "did not prove"):
            supervisor.attach(context_for(store, context.run_id))
        self.assertFalse(os.path.exists(os.path.join(handle.state_dir, service.LOST)))
        self.assertEqual(supervisor.attach(other_context).instance_id, other.instance_id)

    def test_replaced_state_fails_the_service_closed(self):
        store, context, handle = self.start()
        _, _, other = self.start()
        call(handle.url, "POST", "servers", SERVER)
        # Let the background create persist first so it cannot overwrite the replacement below.
        wait_for(lambda: not any(handle.state()["state"]["unsettled"].values()))
        foreign = service.read_private(os.path.join(other.state_dir, service.STATE))
        service.write_private(os.path.join(handle.state_dir, service.STATE), foreign)
        with self.assertRaises(supervisor.EmulatorLost):
            supervisor.attach(context_for(store, context.run_id))
        # The service itself refuses further API work rather than overwriting the evidence.
        os.unlink(os.path.join(handle.state_dir, service.LOST))
        status, _ = call(handle.url, "POST", "servers", dict(SERVER, name="s2"))
        self.assertEqual(status, 503)
        self.assertEqual(call(handle.url, "GET", "locations")[0], 503)
        with self.assertRaises(supervisor.EmulatorLost):
            supervisor.attach(context_for(store, context.run_id))
        self.assertEqual(service.read_private(os.path.join(handle.state_dir, service.STATE)), foreign)

    def test_state_verifies_a_generation_persisted_after_readiness(self):
        _, context, handle = self.start()
        generation = handle.readiness()["generation"]
        state_path = os.path.join(handle.state_dir, service.STATE)
        read_private = service.read_private
        updated = False

        def read_with_update(path):
            nonlocal updated
            if path == state_path and not updated:
                updated = True
                self.assertEqual(call(handle.url, "POST", "ssh_keys", {"name": "k", "public_key": KEY})[0], 201)
            return read_private(path)

        with mock.patch.object(service, "read_private", side_effect=read_with_update):
            document = handle.state()

        self.assertEqual(document["generation"], generation + 1)
        self.assertEqual([key["name"] for key in document["state"]["ssh_keys"]], ["k"])
        self.assertFalse(os.path.exists(os.path.join(handle.state_dir, service.LOST)))
        self.assertEqual(supervisor.inspect(context)["status"], "ready")
        self.assertEqual(handle.stop(), "stopped")

    def test_ahead_of_service_generation_without_proof_is_lost(self):
        _, _, handle = self.start()
        document = handle.state()
        document["generation"] += 1
        service.write_private(os.path.join(handle.state_dir, service.STATE), service.encode(document))

        with self.assertRaisesRegex(supervisor.EmulatorLost, "durable state was replaced"):
            handle.state()
        self.assertTrue(os.path.exists(os.path.join(handle.state_dir, service.LOST)))

    def test_runs_are_isolated(self):
        store_a, context_a, a = self.start()
        store_b, context_b, b = self.start()
        self.assertNotEqual(a.url, b.url)
        call(a.url, "POST", "servers", SERVER)
        self.assertEqual(call(b.url, "GET", "servers")[1]["servers"], [])
        self.assertNotEqual(service.read_private(os.path.join(a.state_dir, service.SECRET)),
                            service.read_private(os.path.join(b.state_dir, service.SECRET)))
        self.assertEqual(a.stop(), "stopped")
        self.assertEqual(supervisor.attach(context_for(store_b, context_b.run_id)).instance_id, b.instance_id)
        self.assertEqual([s["name"] for s in b.state()["state"]["servers"]], [])

    def test_manifest_teardown_stops_it_and_reports_unsettled_work(self):
        store, context, handle = self.start()
        call(handle.url, "POST", "servers", SERVER)
        call(handle.url, "POST", "/__vps-sim/faults", {"faults": [
            {"method": "POST", "path": "/v1/servers/*/actions/poweroff", "kind": "action_running", "polls": 5}]})
        self.assertEqual(call(handle.url, "POST", "servers/1/actions/poweroff")[0], 201)
        self.assertEqual(supervisor.inspect(context)["unsettled"]["running_actions"], [2])
        [record] = [r for r in store.load(context.run_id)["resources"] if r.get("role") == supervisor.ROLE]
        store._stop_process(record)  # the existing `vps-sim down` path for process records
        self.assertFalse(supervisor._lock_held(handle.state_dir))
        self.assertEqual(supervisor.inspect(context)["status"], "stopped-unsettled")
        self.assertEqual(handle.stop(), "stopped-unsettled")
        # Gone, or an unreaped zombie under an init that does not reap orphans: never the live identity.
        self.assertNotEqual(supervisor.fingerprint(handle.pid), record["fingerprint"])

    def test_unregistered_service_abandons_without_state(self):
        _, context = make_run(self.root)
        state_dir = os.path.join(context.run_dir, service.DIRECTORY)
        os.mkdir(state_dir, 0o700)
        service.write_private(os.path.join(state_dir, service.SECRET), secrets.token_hex(32).encode(), exclusive=True)
        done = subprocess.run([sys.executable, "-B", supervisor.SERVICE_PATH, "--state-dir", state_dir,
                               "--run-id", context.run_id, "--instance-id", secrets.token_hex(16),
                               "--driver", "fake", "--registration-timeout", "0.5"], capture_output=True, timeout=30)
        self.assertEqual(done.returncode, 0)
        self.assertEqual(service.read_private_json(os.path.join(state_dir, service.IDENTITY))["status"], "abandoned")
        self.assertFalse(os.path.exists(os.path.join(state_dir, service.STATE)))
        self.assertEqual(supervisor.inspect(context)["status"], "unverifiable")

    def test_drivers_without_cross_process_ownership_are_refused(self):
        _, context = make_run(self.root)
        with self.assertRaisesRegex(supervisor.SupervisorError, "cannot be owned"):
            components.start_supervised_emulator(context, driver="other")
        with self.assertRaisesRegex(supervisor.SupervisorError, "needs the run's LimaRun"):
            components.start_supervised_emulator(context, driver="lima")
        with self.assertRaisesRegex(supervisor.SupervisorError, "only the Lima driver"):
            components.start_supervised_emulator(context, driver="fake", lima_run=object())
        with self.assertRaisesRegex(supervisor.SupervisorError, "not this run's harness-owned"):
            components.start_supervised_emulator(context, driver="lima", lima_run=object())
        self.assertFalse(os.path.exists(os.path.join(context.run_dir, service.DIRECTORY)))
        self.assertEqual(supervisor.inspect(context), {"status": "absent"})

    def test_teardown_never_stops_it_while_a_guest_operation_is_unresolved(self):
        store, context, handle = self.start()
        [record] = [r for r in store.load(context.run_id)["resources"] if r.get("role") == supervisor.ROLE]
        for held in (False, True):
            with self.subTest(held=held):
                operation_id = store.record_guest_intent(context.run_id, "restore")
                if held:
                    store.hold_guest_fenced(context.run_id, operation_id, {
                        "schema": 1, "operation_id": operation_id, "operation": "restore", "state": "completed",
                        "outcome": "succeeded", "maintenance": "fenced"})
                with self.assertRaisesRegex(runs.RunError, "unresolved"):
                    store._stop_process(record)
                self.assertEqual(supervisor.inspect(context)["status"], "ready")
                os.unlink(os.path.join(context.run_dir, runs.GUEST_JOURNAL))
        with mock.patch.object(supervisor, "inspect", return_value={"status": "unverifiable"}), \
                self.assertRaisesRegex(runs.RunError, "unverifiable"):
            store._stop_process(record)
        with mock.patch.object(supervisor, "inspect", return_value={"status": "lost", "pid": handle.pid}), \
                mock.patch.object(supervisor, "_lock_held", return_value=False), \
                mock.patch.object(supervisor, "fingerprint", return_value=record["fingerprint"]), \
                self.assertRaises(runs.RunError):
            store._stop_process(record)  # lock released but the same process is still alive: never killed
        with mock.patch.object(runs.os, "kill", wraps=os.kill) as kill:
            store._stop_process(record)
        self.assertNotIn(signal.SIGKILL, [c.args[1] for c in kill.call_args_list])
        self.assertEqual(supervisor.inspect(context)["status"], "stopped")


class SeamModuleIdentityTests(unittest.TestCase):
    def test_lima_seam_shares_canonical_module(self):
        import lima_driver
        entry = components._load(components.LIMA_DRIVER, None)
        self.assertIs(sys.modules[entry.__module__], lima_driver)
        self.assertIs(entry, lima_driver.create_run_driver)


if __name__ == "__main__":
    unittest.main()
