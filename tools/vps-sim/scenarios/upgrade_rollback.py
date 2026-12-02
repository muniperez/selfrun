# SPDX-License-Identifier: MPL-2.0
"""`upgrade-rollback`: local-source upgrade of a seeded control plane and the documented rollback (#540).

Two exact, clean source revisions are packaged: the *previous* one (`--previous-source`,
which seeds and installs the target) and the *candidate* (`--source`, packaged as a newer
`X.Y.Z-local.N`). Every maintenance call is the real on-host `local_source.py maintenance`
path of the selected reviewed source, run under the #546 guest-operation guard exactly as
in `backup-restore` (see that module for the guard and supervised-emulator contract).

1. `candidate-source`/`package-candidate`: the candidate must be clean, differ from the
   previous revision and package to a different archive.
2. Seed and deploy the previous revision (supervised emulator), then `maintenance-inputs`.
3. `candidate-assets`: upload the candidate archive, its runner and the test ACME CA to
   the canonical `<operation>/assets/<sha256>/` and `sha256sum --check` them.
4. `state-baseline`, guarded `backup` and `verify-backup`: the pre-upgrade recovery point.
5. Guarded candidate `upgrade --previous-source-sha256 <installed>`; `upgraded-state`
   checks the candidate `sourceRevision`, dashboard, markers, app over test-CA HTTPS and
   writes (creating the post-upgrade-only `drop` marker).
6. Rollback (docs/server-maintenance.md "Upgrade" and "Restore"): run the **previous**
   release's `maintenance restore` on the pre-upgrade backup. Its tooling cannot read the
   candidate installation's authority, so restore takes the offline path, which requires
   management containers to be stopped. As documented, the installed (candidate) tooling
   first fences and drains (`transfer --keep-fenced`, held), the drained management
   containers are stopped, then the previous restore continues that held guard and is
   itself held until `restore-confirm`.
7. `rolled-back-state` (fenced) and `post-rollback-health`: the previous `sourceRevision`,
   pre-upgrade markers present, post-upgrade-only changes gone, writes reopened.
"""

import hashlib
import os
import secrets
import shlex
import tarfile
from typing import Any, Dict, List

from . import backup_restore as br
from . import seed_deploy
from .framework import Scenario, Step, StepFailed

NAME = "upgrade-rollback"
OPTIONS = ("previous_source",)
CANDIDATE_VERSION = "0.0.1-local.2"
UPGRADE_TIMEOUT = 5400
# Restore's offline path tolerates only these running (docs/server-maintenance.md "Restore").
RESTORE_KEEPS_RUNNING = ("postgres", "openbao", "openbao-agent", "caddy")
CANDIDATE_UPLOAD = seed_deploy.WORKDIR + "/candidate/source.tar.gz"


class State(br.State):
    def __init__(self, *, previous_source: str = None, **kwargs):
        super().__init__(**kwargs)
        # The seed installs the previous revision; `--source` is the upgrade candidate.
        self.candidate_root = self.source_root
        self.previous_root = previous_source
        if previous_source:
            self.source_root = previous_source
        self.candidate: Dict[str, Any] = {}
        self.candidate_paths: Dict[str, Any] = {}


def step_prerequisites(state: State) -> Dict[str, Any]:
    if not state.previous_root:
        raise StepFailed("upgrade-rollback needs --previous-source: a clean checkout of the installed revision")
    if os.path.realpath(state.previous_root) == os.path.realpath(state.candidate_root):
        raise StepFailed("--previous-source and --source must be different checkouts")
    evidence = br.step_prerequisites(state)
    state.capabilities.require(state.candidate_root, ["local-maintenance", "local-overlay-upgrade",
                                                       "maintenance-simulator-pin"])
    return dict(evidence, previous_source=state.previous_root, candidate_source=state.candidate_root)


def step_candidate_source(state: State) -> Dict[str, Any]:
    revision = seed_deploy.clean_revision(state, state.candidate_root)
    if revision == state.facts["source_revision"]:
        raise StepFailed("the candidate revision equals the previous (installed) revision")
    state.candidate["revision"] = revision
    return {"previous_revision": state.facts["source_revision"], "candidate_revision": revision}


def step_package_candidate(state: State) -> Dict[str, Any]:
    path, sha, report = seed_deploy.package_source(state, state.candidate_root, state.candidate["revision"],
                                                   CANDIDATE_VERSION, "candidate-source")
    if sha == state.facts["archive_sha256"]:
        raise StepFailed("candidate and previous archives are identical")
    state.candidate.update(archive_path=path, archive_sha256=sha)
    return dict(report, previous_sha256=state.facts["archive_sha256"])


def _runner_member(archive_path: str) -> bytes:
    with tarfile.open(archive_path, "r:gz") as archive:
        for member in archive.getmembers():
            if member.name.removeprefix("./") == br.RUNNER_MEMBER and member.isfile():
                return archive.extractfile(member).read()
    raise StepFailed("reviewed candidate archive has no {}".format(br.RUNNER_MEMBER))


CANDIDATE_ASSETS_SCRIPT = ("set -eu; umask 077; test ! -e {a}; install -d -m 0700 -o root -g root {a}; "
                           "cat > {a}/local-source.py; cp {p}/{ca} {a}/{ca}")


def step_candidate_assets(state: State) -> Dict[str, Any]:
    m, c = state.maintenance, state.candidate
    sha = c["archive_sha256"]
    if not br.SHA256.fullmatch(sha or ""):
        raise StepFailed("candidate archive hash is not a SHA256 value")
    runner_bytes = _runner_member(c["archive_path"])
    paths = dict(m, assets=m["operation"] + "/assets/" + sha, archive_sha256=sha,
                 runner_sha256=hashlib.sha256(runner_bytes).hexdigest(), tag="server-v" + CANDIDATE_VERSION)
    with open(c["archive_path"], "rb") as handle:
        uploaded = state.runner.upload(handle.read(), CANDIDATE_UPLOAD)
    if uploaded != sha:
        raise StepFailed("uploaded candidate archive differs from the reviewed hash")
    created = seed_deploy._target_root(state, CANDIDATE_ASSETS_SCRIPT.format(
        a=shlex.quote(paths["assets"]), p=shlex.quote(m["assets"]), ca=br.CA_FILE), input_bytes=runner_bytes)
    if created.returncode != 0:
        raise StepFailed("could not create the candidate assets directory (exit {})".format(created.returncode))
    copy = state.runner.sh("set -o pipefail; {} < {}".format(
        seed_deploy._target_ssh(state, "umask 077; cat > {}/source.tar.gz".format(shlex.quote(paths["assets"]))),
        CANDIDATE_UPLOAD), timeout=600)
    if copy.returncode != 0:
        raise StepFailed("could not copy the candidate archive to the target (exit {})".format(copy.returncode))
    check = seed_deploy._target_root(state, br.verify_assets_command(paths))
    if check.returncode != 0:
        raise StepFailed("candidate archive, runner or test CA differ on the target")
    state.candidate_paths = paths
    return {"assets": paths["assets"], "archive_sha256": sha, "runner_sha256": paths["runner_sha256"],
            "tag": paths["tag"]}


# -- application checks --------------------------------------------------------

def _app_serving(state: State) -> Dict[str, Any]:
    url = "https://{}/".format(state.app["hostname"])
    body = state.runner.sh("curl -fsS --max-time 20 {}".format(shlex.quote(url)), timeout=60)
    if body.returncode != 0 or body.output.strip() != "vps-sim app " + state.seed_id[:12]:
        raise StepFailed("app page over test-CA HTTPS did not match (exit {})".format(body.returncode))
    return {"url": url, "https": "ok"}


def _app_roundtrip(state: State) -> str:
    probe = secrets.token_hex(8)
    url = shlex.quote("https://{}{}".format(state.app["hostname"], state.app["data_path"]))
    stored = state.runner.sh("curl -fsS --max-time 20 -X PUT --data-binary @- {}".format(url), timeout=60,
                             input_bytes=probe.encode())
    read = state.runner.sh("curl -fsS --max-time 20 {}".format(url), timeout=60)
    if stored.returncode != 0 or read.returncode != 0 or read.output.strip() != probe:
        raise StepFailed("app data path did not return the stored value (put exit {}, get exit {})".format(
            stored.returncode, read.returncode))
    return "ok"


# -- upgrade -------------------------------------------------------------------

def step_state_baseline(state: State) -> Dict[str, Any]:
    markers = br.step_state_baseline(state)
    return {"markers": markers, "app": _app_serving(state), "app_data": _app_roundtrip(state)}


def step_upgrade(state: State) -> Dict[str, Any]:
    m, c = state.maintenance, state.candidate_paths
    report, _ = br._guarded(state, "upgrade", [
        "--previous-source-sha256", m["archive_sha256"], "--backup-dir", m["backups"],
        "--recipients-file", m["recipients"], "--identity-file", m["identity"],
        # Readiness resolves the public hostnames to the simulator's private address.
        "--vps-simulator-ipv4", m["ipv4"]],
        timeout=UPGRADE_TIMEOUT, expect_exit=0, expect_state="upgraded", paths=c)
    if report.get("fromTag") != m.get("tag", "server-v" + seed_deploy.LOCAL_VERSION) or report.get("toTag") != c["tag"]:
        raise StepFailed("upgrade reported {} -> {}, expected the previous and candidate tags".format(
            report.get("fromTag"), report.get("toTag")))
    return report


def step_upgraded_state(state: State) -> Dict[str, Any]:
    health = seed_deploy.step_control_plane_health(state, revision=state.candidate["revision"])
    # The upgrade recreated the worker container, which drops the disposable trust fixture.
    worker = seed_deploy.step_worker_test_ca_trust(state)
    markers = br._expect_markers(state, ["keep"], ["drop"])
    app = _app_serving(state)
    br._marker(state, "plan-create", "drop")
    br._expect_markers(state, ["keep", "drop"], [])
    return {"health": health, "worker_test_ca_trust": worker, "markers": markers, "app": app,
            "app_data": _app_roundtrip(state), "post_upgrade_write": state.markers["drop"]}


# -- rollback ------------------------------------------------------------------

def step_rollback_fence(state: State) -> Dict[str, Any]:
    """The installed (candidate) tooling fences and drains; the guard is held for the previous restore."""
    m = state.maintenance
    report, guard = br._guarded(state, "transfer", ["--keep-fenced"], timeout=br.SHORT_TIMEOUT, expect_exit=0,
                                expect_state="transferred", paths=state.candidate_paths, hold=True)
    m["transfer_guard"] = guard
    if report.get("released") is not False or not br.SAFE.fullmatch(str(report.get("operationId") or "")):
        raise StepFailed("transfer did not keep its fence held")
    return report


STOP_SCRIPT = r"""set -eu
keep=" {keep} "
project=label=com.docker.compose.project=selfrun
service() {{ docker inspect -f '{{{{index .Config.Labels "com.docker.compose.service"}}}}' "$1"; }}
for id in $(docker ps -q --no-trunc --filter "$project"); do
  name=$(service "$id")
  case "$keep" in *" $name "*) continue;; esac
  docker stop -t 120 "$id" >/dev/null
  echo "stopped=$name"
done
for id in $(docker ps -aq --no-trunc --filter "$project"); do
  name=$(service "$id")
  case "$keep" in *" $name "*) continue;; esac
  case "$(docker inspect -f '{{{{.State.Status}}}}' "$id")" in
    exited|created) ;;
    *) echo "running=$name" >&2; exit 40;;
  esac
done
echo "stopped-all"
""".format(keep=" ".join(RESTORE_KEEPS_RUNNING))


def step_rollback_stop(state: State) -> Dict[str, Any]:
    """Stop the drained management containers while the transfer fence is held (restore never stops them)."""
    m = state.maintenance
    held = state.context.record.store.guest_operation_status(state.context.run_id)
    if not held or held["operation"] != "transfer" or held["operation_id"] != m.get("transfer_guard") \
            or "fenced_receipt" not in held:
        raise StepFailed("no held, guest-proven transfer fence; refusing to stop management containers")
    br._require_supervised(state)
    result = seed_deploy._target_root(state, STOP_SCRIPT, timeout=600)
    lines = (result.output or "").strip().splitlines()
    if result.returncode != 0 or lines[-1:] != ["stopped-all"]:
        raise StepFailed("could not positively stop the management containers (exit {}): {}".format(
            result.returncode, lines[-1:] or ""))
    return {"stopped": sorted(line.split("=", 1)[1] for line in lines if line.startswith("stopped=")),
            "kept_running": list(RESTORE_KEEPS_RUNNING)}


def step_rollback_restore(state: State) -> Dict[str, Any]:
    """The previous release's restore of the pre-upgrade backup, continuing the held transfer guard."""
    m = state.maintenance
    report, guard = br._guarded(state, "restore", [
        "--archive", m["archive"], "--identity-file", m["identity"], "--confirm-replace-live", m["installation_id"]],
        timeout=br.RESTORE_TIMEOUT, expect_exit=2, expect_state="restored_fenced", follows=m["transfer_guard"])
    m["restore_guard"] = guard
    if report.get("backupId") != m["backup_id"] or not br.SAFE.fullmatch(str(report.get("operationId") or "")):
        raise StepFailed("restore did not report the pre-upgrade backup and an operation id")
    m["restore_operation"] = report["operationId"]
    return report


def step_post_rollback_health(state: State) -> Dict[str, Any]:
    evidence = br.step_post_restore_health(state)
    return dict(evidence, app=_app_serving(state), app_data=_app_roundtrip(state))


MAINTENANCE_STEPS = [
    Step("maintenance-inputs", br.step_maintenance_inputs, ("deploy-app",)),
    Step("candidate-assets", step_candidate_assets, ("maintenance-inputs", "package-candidate")),
    Step("state-baseline", step_state_baseline, ("candidate-assets",)),
    Step("backup", br.step_backup, ("state-baseline",)),
    Step("verify-backup", br.step_verify_backup, ("backup",)),
    Step("upgrade", step_upgrade, ("verify-backup",)),
    Step("upgraded-state", step_upgraded_state, ("upgrade",)),
    Step("rollback-fence", step_rollback_fence, ("upgraded-state",)),
    Step("rollback-stop", step_rollback_stop, ("rollback-fence",)),
    Step("rollback-restore", step_rollback_restore, ("rollback-stop",)),
    Step("rolled-back-state", br.step_restored_state, ("rollback-restore",)),
    Step("restore-confirm", br.step_restore_confirm, ("rolled-back-state",)),
    Step("post-rollback-health", step_post_rollback_health, ("restore-confirm",)),
]


def _seed_steps() -> List[Step]:
    steps = []
    for step in br._seed_steps():
        steps.append(step)
        if step.name == "package-source":
            steps += [Step("candidate-source", step_candidate_source, ("source",)),
                      Step("package-candidate", step_package_candidate, ("candidate-source", "package-source"))]
    return steps


STEPS = [Step("prerequisites", step_prerequisites)] + _seed_steps() + MAINTENANCE_STEPS


def build(**_options) -> Scenario:
    return Scenario(NAME, STEPS)
