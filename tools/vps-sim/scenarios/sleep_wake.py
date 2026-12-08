# SPDX-License-Identifier: MPL-2.0
"""`sleep-wake`: after `seed-deploy`, sleep and wake the deployed app through the product (#475).

Runs every `seed-deploy` step, then (requirements in brackets):

1. `app-data` [deploy-app] - stores a random value through the app over test-CA HTTPS and
   finds the app server and its Primary IP in the emulator.
2. `sleep-policy` [app-data] - `selfrun environments update --sleep-after`; the API reserves the
   server's Primary IP (`auto_delete: false`).
3. `sleep` [sleep-policy] - `selfrun environments sleep`; the worker powers off, snapshots and
   deletes the server. The emulator must show the snapshot, no server and the unassigned,
   retained Primary IP.
4. `wake` [sleep] - `selfrun environments wake`; the worker restores from the snapshot onto the
   same Primary IP.
5. `app-after-wake` [wake] - the app answers over test-CA HTTPS at the retained IPv4 and returns
   the value stored before sleep.

`deploy-app` hands over `state.app`: `config_dir` (directory on `r` holding the app's
`selfrun.yml`), `environment` (environment name), `hostname` (app HTTPS host) and
`data_path` (an app path where `PUT` stores the request body on durable storage and `GET`
returns it). `server_id` is optional; otherwise the one emulator server besides the control
plane is the app server. Sleep and wake use the CLI token from `owner-bootstrap`.
"""

import hashlib
import json
import secrets
import shlex
import time
import urllib.error
import urllib.request
from typing import Any, Callable, Dict, Optional

from . import seed_deploy
from .framework import Blocked, Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "sleep-wake"
SLEEP_AFTER = "1h"
APP_KEYS = ("config_dir", "environment", "hostname", "data_path")


class SleepWakeState(seed_deploy.SeedDeployState):
    def __init__(self, *, emulator_api: Optional[Callable[[str], Dict[str, Any]]] = None, **kwargs):
        super().__init__(**kwargs)
        self.app: Optional[Dict[str, Any]] = None
        self.emulator_api = emulator_api or self._emulator_get
        self.marker: Optional[str] = None
        self.app_server_id: Optional[int] = None
        self.primary_ip: Optional[Dict[str, Any]] = None
        self.snapshot_id: Optional[int] = None

    def _emulator_get(self, path: str) -> Dict[str, Any]:
        request = urllib.request.Request(self.emulator.url + path,
                                         headers={"Authorization": "Bearer " + seed_deploy.SIM_TOKEN})
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                return {"status": response.status, "body": json.loads(response.read() or b"{}")}
        except urllib.error.HTTPError as error:
            return {"status": error.code, "body": {}}


def _get(state: SleepWakeState, path: str) -> Dict[str, Any]:
    result = state.emulator_api(path)
    if result["status"] != 200:
        raise StepFailed("emulator GET {} returned HTTP {}".format(path.split("?")[0], result["status"]))
    return result["body"]


def _app(state: SleepWakeState) -> Dict[str, Any]:
    app = state.app or {}
    missing = [key for key in APP_KEYS if not app.get(key)]
    if missing:
        raise Blocked(["#475"], "deploy-app did not hand over the app ({})".format(", ".join(missing)))
    return app


def _app_https(state: SleepWakeState, ipv4: str, path: str, *, put: Optional[str] = None) -> Dict[str, Any]:
    app = _app(state)
    method = "-X PUT --data-binary @- " if put is not None else ""
    result = state.runner.sh("curl -sS --max-time 20 --cacert {w}/seed/issuing-root.pem --resolve {h}:443:{ip} {m}"
                             "-w '\\n%{{http_code}}' {u}".format(
                                 w=WORKDIR, h=app["hostname"], ip=ipv4, m=method,
                                 u=shlex.quote("https://{}{}".format(app["hostname"], path))),
                             timeout=60, input_bytes=put.encode() if put is not None else None)
    body, _, code = result.output.rpartition("\n")
    return {"exit": result.returncode, "http": code.strip(), "body": body}


def _cli(state: SleepWakeState, args: str, *, timeout: float = 1800):
    """Run the selected CLI on `r` against the seeded API with the owner's CLI token (never printed)."""
    app = _app(state)
    script = ("set -o pipefail; umask 077; cd {d}; SELFRUN_API_URL={api} SELFRUN_TOKEN=\"$(cat {t})\" "
              "{w}/bin/selfrun environments {a} </dev/null").format(
                  d=shlex.quote(app["config_dir"]), api=shlex.quote("https://api." + seed_deploy.DOMAIN),
                  t=shlex.quote(seed_deploy.OWNER_DIR + "/api-token"), w=WORKDIR, a=args)
    result = state.runner.sh(script, timeout=timeout)
    return {"exit": result.returncode, "output_tail": result.output.strip().splitlines()[-6:]}


def _servers(state: SleepWakeState):
    return _get(state, "servers").get("servers") or []


def _app_server(state: SleepWakeState) -> Dict[str, Any]:
    wanted = (state.app or {}).get("server_id")
    candidates = [server for server in _servers(state)
                  if (server["id"] == int(wanted) if wanted else str(server["id"]) != state.target["serverId"])]
    if len(candidates) != 1:
        raise StepFailed("expected one app server in the emulator, found {}".format(len(candidates)))
    return candidates[0]


def _primary_ip(state: SleepWakeState) -> Dict[str, Any]:
    return _get(state, "primary_ips/{}".format(state.primary_ip["id"]))["primary_ip"]


def step_app_data(state: SleepWakeState) -> Dict[str, Any]:
    app = _app(state)
    server = _app_server(state)
    ipv4 = (server.get("public_net") or {}).get("ipv4") or {}
    if server.get("status") != "running" or not ipv4.get("id") or not ipv4.get("ip"):
        raise StepFailed("app server is not running with a Primary IPv4")
    state.app_server_id = server["id"]
    state.primary_ip = {"id": ipv4["id"], "ip": ipv4["ip"]}
    state.marker = secrets.token_hex(16)
    written = _app_https(state, ipv4["ip"], app["data_path"], put=state.marker)
    if written["exit"] != 0 or not written["http"].startswith("2"):
        raise StepFailed("app did not store the value (curl {}, HTTP {})".format(written["exit"], written["http"]))
    read = _app_https(state, ipv4["ip"], app["data_path"])
    if read["exit"] != 0 or read["http"] != "200" or read["body"] != state.marker:
        raise StepFailed("app did not return the stored value before sleep")
    return {"server_id": server["id"], "primary_ip_id": ipv4["id"], "ipv4": ipv4["ip"],
            "marker_sha256_prefix": _digest(state.marker)}


def _digest(value: str) -> str:
    return hashlib.sha256(value.encode()).hexdigest()[:12]


def step_sleep_policy(state: SleepWakeState) -> Dict[str, Any]:
    result = _cli(state, "update {} --sleep-after {}".format(shlex.quote(_app(state)["environment"]), SLEEP_AFTER),
                  timeout=300)
    if result["exit"] != 0:
        raise StepFailed("enabling sleep failed (exit {}): {}".format(result["exit"], result["output_tail"]))
    primary = _primary_ip(state)
    if primary.get("auto_delete") is not False or primary.get("assignee_id") != state.app_server_id:
        raise StepFailed("the API did not retain the app server's Primary IP (auto_delete false)")
    return {"cli": result, "primary_ip": {"id": primary["id"], "ip": primary["ip"], "auto_delete": False}}


def step_sleep(state: SleepWakeState) -> Dict[str, Any]:
    result = _cli(state, "sleep " + shlex.quote(_app(state)["environment"]))
    if result["exit"] != 0:
        raise StepFailed("environment sleep failed (exit {}): {}".format(result["exit"], result["output_tail"]))
    server = state.emulator_api("servers/{}".format(state.app_server_id))
    if server["status"] != 404:
        raise StepFailed("the slept app server still exists (HTTP {})".format(server["status"]))
    snapshots = [image for image in _get(state, "images?type=snapshot").get("images") or []
                 if image.get("created_from", {}).get("id") == state.app_server_id]
    if len(snapshots) != 1 or snapshots[0].get("status") != "available":
        raise StepFailed("expected one available snapshot of the app server, found {}".format(
            [image.get("status") for image in snapshots]))
    state.snapshot_id = snapshots[0]["id"]
    primary = _primary_ip(state)
    if primary.get("ip") != state.primary_ip["ip"] or primary.get("assignee_id") is not None or \
            primary.get("auto_delete") is not False:
        raise StepFailed("the Primary IP was not retained unassigned while asleep")
    return {"cli": result, "server_deleted": True,
            "snapshot": {"id": state.snapshot_id, "image_size": snapshots[0].get("image_size")},
            "primary_ip": {"id": primary["id"], "ip": primary["ip"], "assignee_id": None, "auto_delete": False}}


def step_wake(state: SleepWakeState) -> Dict[str, Any]:
    result = _cli(state, "wake " + shlex.quote(_app(state)["environment"]))
    if result["exit"] != 0:
        raise StepFailed("environment wake failed (exit {}): {}".format(result["exit"], result["output_tail"]))
    primary = _primary_ip(state)
    if primary.get("ip") != state.primary_ip["ip"] or not primary.get("assignee_id"):
        raise StepFailed("the retained Primary IP is not assigned after wake")
    server = _get(state, "servers/{}".format(primary["assignee_id"]))["server"]
    ipv4 = (server.get("public_net") or {}).get("ipv4") or {}
    if server.get("status") != "running" or ipv4.get("ip") != state.primary_ip["ip"]:
        raise StepFailed("the woken server is not running on the retained IPv4")
    image = server.get("image") or {}
    if image.get("id") != state.snapshot_id:
        raise StepFailed("the woken server was not created from the sleep snapshot")
    return {"cli": result, "server_id": server["id"], "ipv4": ipv4["ip"], "image_id": image.get("id"),
            "same_ipv4": True}


def step_app_after_wake(state: SleepWakeState) -> Dict[str, Any]:
    app = _app(state)
    ip = state.primary_ip["ip"]
    home = read = None
    for _ in range(30):
        home = _app_https(state, ip, "/")
        if home["exit"] == 0 and home["http"] == "200":
            break
        time.sleep(5)
    if home is None or home["exit"] != 0 or home["http"] != "200":
        raise StepFailed("woken app is not reachable over test-CA HTTPS (curl {}, HTTP {})".format(
            home and home["exit"], home and home["http"]))
    read = _app_https(state, ip, app["data_path"])
    if read["exit"] != 0 or read["http"] != "200" or read["body"] != state.marker:
        raise StepFailed("the value stored before sleep did not persist")
    return {"https": 200, "ipv4": ip, "data_persisted": True, "marker_sha256_prefix": _digest(state.marker)}


STEPS = list(seed_deploy.STEPS) + [
    Step("app-data", step_app_data, ("deploy-app",)),
    Step("sleep-policy", step_sleep_policy, ("app-data",)),
    Step("sleep", step_sleep, ("sleep-policy",)),
    Step("wake", step_wake, ("sleep",)),
    Step("app-after-wake", step_app_after_wake, ("wake",)),
]

State = SleepWakeState


def build(**_options) -> Scenario:
    return Scenario(NAME, list(STEPS), description=__doc__.strip().splitlines()[0])
