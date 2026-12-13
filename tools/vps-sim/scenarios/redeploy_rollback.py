# SPDX-License-Identifier: MPL-2.0
"""Redeploy a second app version, then redispatch the first deployment through the product API."""

import secrets
import shlex
import time
from types import SimpleNamespace

from . import seed_deploy, sleep_wake
from .framework import Scenario, Step, StepFailed
from .runner_vm import WORKDIR

NAME = "redeploy-rollback"
ACTIVE = {"queued", "dispatching", "provisioning", "deploying", "verifying", "waiting_for_build"}
LOG = WORKDIR + "/app-redeploy.log"
EXIT = WORKDIR + "/app-redeploy.exit"


class State(sleep_wake.SleepWakeState):
    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.lifecycle = {}


def _args(state, number=None):
    result = "--environment {} --organization {}".format(
        shlex.quote(state.lifecycle["environment"]), shlex.quote(state.lifecycle["organization"]))
    if number is not None:
        result += " --deployment " + shlex.quote(str(number))
    return result


def _status(state, number=None):
    return seed_deploy._owner(state, "status", _args(state, number), timeout=120)


def _check_https(state, version):
    ip = ((sleep_wake._app_server(state).get("public_net") or {}).get("ipv4") or {}).get("ip")
    if not ip:
        raise StepFailed("app server has no IPv4")
    app = sleep_wake._app(state)
    for path, expected in (("/", version), (app["data_path"], state.marker)):
        result = sleep_wake._app_https(state, ip, path)
        if result["exit"] != 0 or result["http"] != "200" or result["body"].strip() != expected:
            raise StepFailed("version or durable data mismatch over test-CA HTTPS at {}".format(path))
    return {"https": 200, "ipv4": ip, "data_persisted": True}


def step_baseline(state):
    app = sleep_wake._app(state)
    identity = seed_deploy._owner(state, "identity")
    organization, environment = identity.get("organizationId"), identity.get("environmentId")
    if not organization or not environment:
        raise StepFailed("app identity was not returned")
    state.lifecycle = {"organization": organization, "environment": environment,
                       "first_version": "vps-sim app " + state.seed_id[:12],
                       "second_version": "vps-sim app " + state.seed_id[:12] + " v2"}
    report = _status(state)
    if report.get("status") != "succeeded" or not report.get("number"):
        raise StepFailed("initial deployment is not succeeded with a number")
    state.lifecycle["first_number"] = str(report["number"])
    server = sleep_wake._app_server(state)
    ip = ((server.get("public_net") or {}).get("ipv4") or {}).get("ip")
    if server.get("status") != "running" or not ip:
        raise StepFailed("app server is not running with an IPv4")
    state.marker = secrets.token_hex(16)
    written = sleep_wake._app_https(state, ip, app["data_path"], put=state.marker)
    if written["exit"] != 0 or written["http"] != "204":
        raise StepFailed("could not write durable data over test-CA HTTPS")
    evidence = _check_https(state, state.lifecycle["first_version"])
    evidence["deployment"] = state.lifecycle["first_number"]
    evidence["marker_sha256_prefix"] = sleep_wake._digest(state.marker)
    return evidence


def _wait(state, number, *, new=False, cli=False):
    started = time.monotonic()
    deadline = started + 1800
    selected = None if new else str(number)
    phase = "lifecycle-redeploy" if new else "lifecycle-rollback"

    def progress(label, when):
        logger = SimpleNamespace(log=lambda message: state.log(message.replace("deploy-app", label, 1)))
        return seed_deploy.DeployProgress(logger, when)

    tracker = progress(phase + (" awaiting new deployment" if new else ""), started)
    while time.monotonic() < deadline:
        report = _status(state, selected)
        found = report.get("number")
        if selected is None and found and str(found) != str(number):
            selected = str(found)
            tracker = progress(phase, time.monotonic())
        tracker.observe(report, time.monotonic())
        state.lifecycle[phase + "_progress"] = tracker.evidence()
        status = report.get("status")
        if selected is None and (str(found) != str(number) or status != "succeeded"):
            raise StepFailed("initial deployment disappeared or changed status while awaiting redeploy")
        if selected is not None:
            if str(found) != selected:
                raise StepFailed("deployment number changed during polling")
            if status == "succeeded":
                if cli:
                    _wait_cli(state, deadline)
                return selected
            if status in ("failed", "canceled", "cancelled"):
                raise StepFailed("deployment {} {}: {}; recent events: {}".format(
                    selected, status, report.get("failureCode") or "", tracker.recent()))
            if status not in ACTIVE:
                raise StepFailed("unexpected deployment status {}".format(status))
        if cli:
            exit_code = state.runner.sh("cat {} 2>/dev/null".format(EXIT), timeout=60).output.strip()
            if exit_code and exit_code != "0":
                raise StepFailed("redeploy CLI exited {}".format(exit_code))
            if exit_code == "0" and selected is None:
                raise StepFailed("redeploy CLI exited without a new deployment")
        time.sleep(10)
    raise StepFailed("deployment did not complete within 30 minutes; recent events: {}".format(tracker.recent()))


def _wait_cli(state, deadline):
    started = logged_at = time.monotonic()
    while time.monotonic() < deadline:
        result = state.runner.sh("cat {} 2>/dev/null".format(EXIT), timeout=60).output.strip()
        if result:
            if result != "0":
                raise StepFailed("redeploy CLI exited {}".format(result))
            return
        now = time.monotonic()
        if now - logged_at >= seed_deploy.DEPLOY_PROGRESS_SECONDS:
            elapsed = round(now - started)
            state.log("lifecycle-redeploy: {}waiting for CLI exit for {}s".format(
                "possible stall: " if elapsed >= seed_deploy.DEPLOY_STALL_SECONDS else "", elapsed))
            logged_at = now
        time.sleep(5)
    raise StepFailed("redeploy CLI did not exit")


def step_redeploy(state):
    app = sleep_wake._app(state)
    state.runner.upload((state.lifecycle["second_version"] + "\n").encode(),
                        app["config_dir"] + "/www/index.html", mode="0644")
    command = ("cd {d} && SELFRUN_API_URL={api} SELFRUN_TOKEN=\"$(cat {token})\" NO_COLOR=1 "
               "{w}/bin/selfrun deploy --environment {env} </dev/null >{log} 2>&1; echo $? >{exit}").format(
                   d=shlex.quote(app["config_dir"]), api=shlex.quote("https://api." + seed_deploy.DOMAIN),
                   token=shlex.quote(seed_deploy.OWNER_DIR + "/api-token"), w=WORKDIR,
                   env=shlex.quote(app["environment"]), log=LOG, exit=EXIT)
    git = "git -c user.name=vps-sim -c user.email=vps-sim@example.com"
    launched = state.runner.sh(
        "set -e; umask 077; cd {d}; rm -f {exit}; {git} add www/index.html; "
        "{git} commit -qm 'vps-sim app v2'; nohup setsid bash -c {cmd} >/dev/null 2>&1 </dev/null &".format(
            d=shlex.quote(app["config_dir"]), exit=EXIT, git=git, cmd=shlex.quote(command)), timeout=120)
    if launched.returncode:
        raise StepFailed("could not start redeploy CLI")
    number = _wait(state, state.lifecycle["first_number"], new=True, cli=True)
    state.lifecycle["second_number"] = number
    evidence = _check_https(state, state.lifecycle["second_version"])
    evidence["deployment"] = number
    evidence["progress"] = state.lifecycle["lifecycle-redeploy_progress"]
    return evidence


def step_rollback(state):
    first = state.lifecycle["first_number"]
    response = seed_deploy._owner(state, "dispatch", _args(state, first), timeout=120)
    if str(response.get("number")) != first or response.get("status") != "queued":
        raise StepFailed("redispatch did not queue the first deployment")
    _wait(state, first)
    evidence = _check_https(state, state.lifecycle["first_version"])
    evidence["deployment"] = first
    evidence["progress"] = state.lifecycle["lifecycle-rollback_progress"]
    return evidence


def lifecycle_steps(after="deploy-app"):
    """Reusable after seed-deploy or after sleep-wake's app-after-wake."""
    return [Step("lifecycle-baseline", step_baseline, (after,)),
            Step("lifecycle-redeploy", step_redeploy, ("lifecycle-baseline",)),
            Step("lifecycle-rollback", step_rollback, ("lifecycle-redeploy",))]


STEPS = list(seed_deploy.STEPS) + lifecycle_steps()


def build(**_options):
    return Scenario(NAME, list(STEPS), description=__doc__)
