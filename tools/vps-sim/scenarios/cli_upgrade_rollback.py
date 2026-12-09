# SPDX-License-Identifier: MPL-2.0
"""Upgrade and restore a seeded installation through the real SSH CLI protocol."""

import hashlib
import json
import shlex

from harness import runs

from . import backup_restore as br, seed_deploy as sd, upgrade_rollback as ur
from .framework import Scenario, Step, StepFailed

NAME = "cli-upgrade-rollback"
OPTIONS = ("previous_source",)
State = ur.State


def step_candidate_cli(state):
    source, facts, cli, supplied = state.source_root, state.facts, state.cli_bytes, state.runner_cli
    try:
        state.source_root = state.candidate_root
        state.facts = dict(facts, source_revision=state.candidate["revision"])
        state.runner_cli = None
        built = sd.step_build_cli(state)
        state.runner.upload(state.cli_bytes, sd.WORKDIR + "/bin/selfrun-upgrade", mode="0700")
    finally:
        state.source_root, state.facts, state.cli_bytes, state.runner_cli = source, facts, cli, supplied
    with open(state.candidate["archive_path"], "rb") as handle:
        state.runner.upload(handle.read(), sd.WORKDIR + "/cli-upgrade/source.tar.gz")
    with open(br.WRAPPER, "rb") as handle:
        wrapper = handle.read()
    state.runner.upload(wrapper, sd.WORKDIR + "/cli-upgrade/maintenance_op.py")
    state.cli_upgrade = {"wrapper_sha256": hashlib.sha256(wrapper).hexdigest()}
    state.runner.check(
        'set -eu; mkdir -p "$HOME/.ssh"; chmod 0700 "$HOME/.ssh"; '
        'test ! -e "$HOME/.ssh/known_hosts"; '
        'cp {w}/keys/target_known_hosts "$HOME/.ssh/known_hosts"; '
        'chmod 0600 "$HOME/.ssh/known_hosts"'.format(w=sd.WORKDIR),
        what="trust the harness-authenticated target for CLI SSH")
    return built


def step_check(state):
    argv = command(state, "upgrade") + ["--check"]
    result = state.runner.sh(shlex.join(argv), timeout=600)
    try:
        report = json.loads(result.output.strip().splitlines()[-1])
        operation = report["operationId"]
    except (ValueError, KeyError, IndexError):
        raise StepFailed("CLI check did not return an operation ID") from None
    if result.returncode != 0 or report.get("state") != "checked":
        raise StepFailed("CLI compatibility check failed")
    state.cli_upgrade["operation"] = operation
    return report


def command(state, action):
    u = state.cli_upgrade
    args = [sd.WORKDIR + "/bin/selfrun-upgrade", "instance", "upgrade"]
    if action != "upgrade":
        args.append("restore")
    args += ["https://" + sd.DOMAIN, "--ssh", "root@" + state.target["ipv4"],
             "--ssh-key", sd.WORKDIR + "/keys/seed", "--json"]
    if "operation" in u:
        args += ["--operation", u["operation"]]
    if action == "upgrade":
        args += ["--source", sd.WORKDIR + "/cli-upgrade/source.tar.gz",
                 "--sha256", state.candidate["archive_sha256"]]
    else:
        args += ["--confirm-operation", u["operation"]]
        if action == "restore-confirm":
            args.append("--confirm-restored")
    return args


def guarded(state, operation, *, follows=None):
    br._require_supervised(state)
    argv = command(state, operation)
    u = state.cli_upgrade
    try:
        with runs.guest_operation(state.context, operation, follows=follows) as guard:
            wrapper = ["python3", "-B", sd.WORKDIR + "/cli-upgrade/maintenance_op.py", "run",
                       "--state-dir", sd.WORKDIR + "/cli-upgrade/operations",
                       "--operation-id", guard.operation_id, "--operation", operation, "--", *argv]
            check = "printf '%s  %s\\n' {} {} | sha256sum --check --strict --status".format(
                u["wrapper_sha256"], shlex.quote(sd.WORKDIR + "/cli-upgrade/maintenance_op.py"))
            done = state.runner.sh(check + " && " + shlex.join(wrapper), timeout=ur.UPGRADE_TIMEOUT)
            envelope = br._envelope(done, operation, argv)
            if operation == "restore":
                guard.hold_fenced(envelope["receipt"])
            else:
                guard.confirm(envelope["receipt"])
    except runs.GuestOperationUnresolved as error:
        raise StepFailed("CLI {}: {}".format(operation, error))
    result = envelope.get("result") or {}
    expected = {"upgrade": "upgraded", "restore": "restored_fenced", "restore-confirm": "restored"}[operation]
    if envelope.get("exit") != 0 or result.get("state") != expected:
        raise StepFailed("CLI {} failed: {}".format(operation, result.get("state")))
    return result, guard.operation_id


def step_upgrade(state):
    return guarded(state, "upgrade")[0]


def step_restore(state):
    result, guard = guarded(state, "restore")
    state.cli_upgrade["restore_guard"] = guard
    return result


def step_restore_confirm(state):
    return guarded(state, "restore-confirm", follows=state.cli_upgrade["restore_guard"])[0]


def app_value(state):
    url = "https://{}{}".format(state.app["hostname"], state.app["data_path"])
    result = state.runner.sh("curl -fsS --max-time 20 " + shlex.quote(url), timeout=60)
    if result.returncode != 0 or not result.output.strip():
        raise StepFailed("could not read the deployed app's durable value")
    return result.output.strip()


def step_baseline(state):
    evidence = ur.step_state_baseline(state)
    state.cli_upgrade["app_value"] = app_value(state)
    return evidence


def verify_app_value(state):
    if app_value(state) != state.cli_upgrade["app_value"]:
        raise StepFailed("CLI instance maintenance changed the deployed app's durable value")


def step_upgraded(state):
    verify_app_value(state)
    evidence = ur.step_upgraded_state(state)
    state.cli_upgrade["app_value"] = app_value(state)
    return dict(evidence, retained_app_value=True)


def step_restored(state):
    verify_app_value(state)
    return dict(br.step_restored_state(state), retained_app_value=True)


STEPS = [Step("prerequisites", ur.step_prerequisites)] + ur._seed_steps() + [
    Step("maintenance-inputs", br.step_maintenance_inputs, ("deploy-app",)),
    Step("candidate-assets", ur.step_candidate_assets, ("maintenance-inputs", "package-candidate")),
    Step("candidate-cli", step_candidate_cli, ("candidate-assets",)),
    Step("cli-check", step_check, ("candidate-cli",)),
    Step("state-baseline", step_baseline, ("cli-check",)),
    Step("cli-upgrade", step_upgrade, ("state-baseline",)),
    Step("upgraded-state", step_upgraded, ("cli-upgrade",)),
    Step("cli-restore", step_restore, ("upgraded-state",)),
    Step("rolled-back-state", step_restored, ("cli-restore",)),
    Step("cli-restore-confirm", step_restore_confirm, ("rolled-back-state",)),
    Step("post-rollback-health", ur.step_post_rollback_health, ("cli-restore-confirm",)),
]


def build(**_options):
    return Scenario(NAME, STEPS)
