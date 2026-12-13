# vps-sim scenarios

Scenario layer for [#474](https://github.com/muniperez/selfrun/issues/474).
A scenario is an ordered list of steps. Each step names the earlier steps it
requires. `vps-sim run NAME` creates a fresh isolated run (doctor, run dir,
`LIMA_HOME`, manifest), executes the steps, then closes the step resources in
reverse and tears the run down through its manifest, also on failure or
interrupt. `--keep` leaves the run for inspection (`vps-sim down --run-id ID`).
It also leaves in-guest services such as the DNS/ACME units running, because
manifest teardown removes them with their VM.

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run seed-deploy [--source CLEAN_CHECKOUT] [--runner-cli PATH] [--until STEP] [--keep]
```

Use the main checkout for `--checkout`, because worktree paths exceed the
macOS socket path limit. `--source` selects the clean, committed tree to build
and package. It defaults to this tool's checkout.

## Step results

| Status | Meaning |
| --- | --- |
| `passed` | Step ran and its assertions held. |
| `failed` | Step ran and an assertion or command failed. |
| `blocked` | An unfinished component is missing. The detail reads `blocked: depends on #NNN (what)` and propagates to dependent steps. |
| `skipped` | A required step failed or was skipped. |
| `not-run` | After `--until`. The overall status is then `partial`. |

The overall status is `failed` if any step failed or teardown did not finish,
then `blocked`, `partial` or `passed`. Exit codes are 0 passed or partial,
1 failed, 3 blocked and 4 teardown incomplete.

Evidence goes to `.local/artifacts/vps-sim/<run>/scenario-<name>.json`
(`0600`) and is rewritten after every step. It holds per-step timings,
versions, SHAs and sanitized details. Strings are redacted, and keys that look
like secrets are dropped.

## `seed-deploy`

| Step | Does |
| --- | --- |
| `source` | Requires a clean tree. Records the revision and [capability probes](capabilities.py). |
| `build-cli` | Runs `dotnet publish` for linux-arm64 with `-p:EnableVpsSimulator=true`, or uses `--runner-cli`. Checks the ELF is aarch64. |
| `package-source` | Runs `local_source.py package` and checks the archive SHA256 and revision. |
| `lima-driver`, `emulator`, `runner` | Runs the Lima driver, the host-loopback emulator and the runner VM `r` (`2 CPU / 4 GiB / 12 GiB`, with a run-scoped root key). Sets `context.driver` and `context.runner`. |
| `dns-acme` | Starts the #471 seam (DNS and Pebble on `r`). Also routes `r`'s own test zone to it, because `r` predates the resolver hook. |
| `upload` | Uploads the CLI, archive and descriptor, with hashes verified on the guest. |
| `emulator-forward` | Opens an SSH `-R` reverse forward to runner loopback for the seed CLI, which requires literal loopback. The forward is recorded as a `process`. |
| `seed-plan`, `seed-create` | Runs `selfrun seed plan/apply --new-seed` against the emulator. |
| `host-key-handoff` | Pins the target fingerprint from the driver's `known_hosts`. |
| `dns-records` | Publishes the report's `DOMAIN` and `api.DOMAIN` A records through `set_records`, and checks them from `r`. |
| `emulator-private` | Runs [`guest/relay.py`](guest/relay.py) unprivileged on `runner.ipv4:PORT`. It accepts only the run's `/24` and forwards to the loopback forward. It is recorded as a `guest-endpoint` and passed as `--test-hetzner-api` (#485). |
| `test-ca-trust` | Adds the run's Pebble issuing root to the system trust store on `r` and on the target (root over the seed key and the pinned host key). It stands in for public ACME roots: the installer's HTTPS readiness and the seed CLI's HTTPS check use system trust. |
| `seed-install` | Runs a continuation plan/apply with the test ACME directory and emulator routing. Passes when the installer reports `awaiting_operator` (exit 10, owner setup pending) or `ready`. |
| `control-plane-health` | Checks `/api/instance` `sourceRevision` and dashboard HTTP 200 over HTTPS, trusting only the test CA. |
| `worker-test-ca-trust` | A disposable-container fixture with no product or installer change. The worker's pipeline health check uses the container's system trust, which a real VPS gets from public roots. The step rechecks the issuing root's SHA256, then, over the pinned target SSH, requires exactly one running container labelled compose project `selfrun` and service `worker`. As root in that container it saves the image's original `/etc/ssl/certs/ca-certificates.crt` under `/etc/ssl/selfrun-vps-sim/`, replaces it with that original, a newline and the root, verifies the exact result, and restarts only that container so .NET reloads trust. Hostname and chain verification are unchanged, and OpenBao keeps its own pinned CA. The container ID must be a full 64-character lowercase hex ID. If fixture state already exists, the bundle must already be exactly that result; a tampered or extended bundle or root fails without being rewritten or restarted. Any ambiguity, missing bundle, hash mismatch or failed exec/restart fails the step. Recreating the worker container (for example by `docker compose up` or an upgrade) drops the fixture. The scenario runner always starts a fresh run and cannot resume single steps, so that needs a fresh scenario run (or a future, explicitly supported reapply mechanism). |
| `owner-bootstrap` | From `r`: pipes the protected setup token from the target into `guest/owner.py`, which completes first operator setup, signs in with the password flow and exchanges an approved CLI login session for an API token. The password and token stay 0600 under `/home/simops/sim/owner`; evidence holds only the organization ID and scopes. |
| `deploy-app` | Needs a third VM because the worker provisions the app server through the emulator. `guest/owner.py prepare` registers the emulator as a Hetzner provider, adds an arm64 plan and creates the app with SQLite storage. Seed installs do not enable managed image publication. `r` therefore writes a BusyBox httpd app with `selfrun.yml` (`buildMode: source`) to `/home/simops/sim/app` and runs `selfrun deploy` in the background. The worker builds the image on the app server. When the API reports the app domains, they are published in the test zone at the app server's emulator IP. While it waits, the step logs each status change and new deployment event, a heartbeat every 60 s, and a `possible stall` note after 5 minutes without change. Event text is bounded and redacted by `owner.py status`. Only the deployment status ends the wait; a failure includes the recent events. The step then checks the page over test-CA HTTPS and does a `PUT`/`GET` round trip on `data_path` (`/cgi-bin/value`). That value is stored in the app's `/data/sqlite` host directory. |

The assumed interfaces of unfinished components are listed in
[capabilities.py](capabilities.py). Steps never emulate or bypass a missing
component.

## `image-relay`

`vps-sim run image-relay` runs the seed lifecycle without the source-build
`deploy-app` step, then:

1. Starts the digest-pinned MinIO server and client image from the
   `ghcr.io/disaster37/minio` release mirror on the
   simulator target, using a run-scoped synthetic access key and a short-lived
   TLS identity for the target's simulator IP.
2. Adds only that test CA to the disposable API, worker and runner trust
   stores, then selects the already-packaged `compose.registry-relay.yml`
   overlay. It does not modify Selfrun product configuration or use R2.
3. Installs Docker/Buildx in the disposable runner, deploys the sample app
   with `buildMode: local` and `imageTransport: relay`, checks the deployed
   page and data path, and verifies that the relay bucket is empty after
   import.
4. Deploys the unchanged app with `imageTransport: direct` and verifies that
   both transports produced the same image digest and the bucket remains
   empty.

The scenario needs the same three simulator VMs as `seed-deploy`, plus network
access to pull the MinIO images. Normal manifest teardown removes the target
and runner VMs, including MinIO and synthetic credentials. It is an opt-in
experimental scenario, not a required check or provider/R2/staging
qualification. Its offline companion coverage includes tampered and missing
objects, cancel cleanup, expiry cleanup and relay-disabled behavior:

```sh
dotnet test modules/tests/Selfrun.Worker.Tests --configuration Release \
  --filter "FullyQualifiedName~ImageRelayImportProcessorTests|FullyQualifiedName~RegistryMaintenanceRelaySweepTests"
dotnet test modules/tests/Selfrun.Tests --configuration Release \
  --filter FullyQualifiedName~ImageRelayFoundationTests
dotnet test modules/tests/Selfrun.Cli.Tests --configuration Release \
  --filter FullyQualifiedName~LocalBuildConfigTests
```

Run the simulator scenario from a clean committed source checkout:

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run image-relay --source /path/to/clean/committed/source
```

## `sleep-wake`

`vps-sim run sleep-wake` runs every `seed-deploy` step, then sleeps and wakes the
deployed app through the product's CLI, API and worker against the emulator
(#475). The CLI uses `SELFRUN_API_URL` and the owner's token file on `r`; the
token is read inside the guest shell and never printed.

`deploy-app` must hand over `state.app` with `config_dir` (the app's
`selfrun.yml` directory on `r`), `environment`, `hostname` and `data_path`.
`PUT data_path` stores the body on durable storage and `GET` returns it.
`server_id` is optional. Without this handoff, the steps are `blocked`.

| Step | What it checks |
| --- | --- |
| `app-data` | Finds the app server and its Primary IP in the emulator, stores a random value through the app over test-CA HTTPS, and reads it back. |
| `sleep-policy` | `selfrun environments update ENV --sleep-after 1h`. The Primary IP must then be `auto_delete: false` and still assigned. |
| `sleep` | `selfrun environments sleep ENV`. The app server must answer 404, one `available` snapshot `created_from` it must exist, and the Primary IP must keep its address, unassigned with `auto_delete: false`. |
| `wake` | `selfrun environments wake ENV`. The Primary IP must be assigned to a `running` server with the same IPv4 and the snapshot as its `image`. |
| `app-after-wake` | App HTTP 200 over test-CA HTTPS at the retained IPv4, and the value stored before sleep is returned. |

Evidence records the snapshot ID, the Primary IP and a short hash of the value.

## Redeploy and rollback scenarios

`vps-sim run redeploy-rollback` runs `seed-deploy` followed by the lifecycle
steps. `vps-sim run sleep-wake-lifecycle` runs `sleep-wake` first, then those
same steps after `app-after-wake`. Both are opt-in and experimental. The
combined scenario passed on a Mac at `e582e66` and `954c5f5`; the standalone
`redeploy-rollback` scenario has not been live-validated. They need the
runner, control plane and app server: three VMs. Two passes do not establish
broad reliability or provider qualification; see
[local-e2e status](../../../docs/local-e2e.md#local-e2e-scenarios).

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run sleep-wake-lifecycle --source /path/to/clean/committed/source
```

| Step | What it checks |
| --- | --- |
| `lifecycle-baseline` | Requires the initial deployment to have succeeded; writes and reads a new random durable value and checks the initial version over test-CA HTTPS. In the combined scenario, the sleep/wake value was already verified before this new value is written. |
| `lifecycle-redeploy` | Changes the version marker, deploys through `selfrun deploy`, waits for a new successful deployment and CLI exit, then checks the second version and stored value over test-CA HTTPS. |
| `lifecycle-rollback` | Redispatches the first numbered deployment through the product API, requires it to succeed, then checks the restored version and value over test-CA HTTPS. |

This is a manual replay of the first deployment, **not** automatic rollback
after a failed health check. Replay needs its original source artifact to
remain available; the product's default artifact retention is one day.
Missing or expired artifacts fail the scenario. Neither a successful status
alone nor a mock is proof of a live rollback.

Both deployment waits report status changes and bounded, redacted events,
heartbeat approximately every 60 seconds and indicate a possible stall after
five minutes without a status change or new event. A stall is diagnostic, not
success or an automatic failure; the deployment wait times out after 30
minutes. The CLI exit wait also reports heartbeats and possible stalls.

Each `run` starts a fresh scenario. `--until` stops after a step, and `--keep`
retains resources for inspection; neither resumes the in-memory state or
continues the remaining steps. Run the combined scenario from the beginning
for one continuous sleep/wake and redeploy/rollback validation.

## `cli-upgrade-rollback`

`cli-upgrade-rollback` is an experimental, opt-in counterpart to
`upgrade-rollback`. It seeds `--previous-source`, builds the candidate CLI from
`--source`, and uses `selfrun instance upgrade` over pinned SSH to upgrade,
restore the retained checkpoint, and explicitly confirm recovery. It checks
the control-plane marker records and the deployed application's durable value
before and after recovery. All 32 steps passed in Mac local-e2e run `192dd6`
(458.5s, candidate `1be4f27`, previous `d5deffb`), including explicit recovery
confirmation and manifest-owned teardown. This is not provider or staging
qualification.

The CLI scenario does not run the direct-maintenance fixture's package/key
provisioning or pre-stage candidate assets on the target. The CLI must prepare
its own host prerequisites, source assets and recovery material.

The CLI operations use the supervised emulator and durable guest-operation
guard described below. A receipt requires the CLI's operation result and
subsequent status to agree, including an explicit known maintenance fence
state. Failed or unknown status blocks teardown instead of guessing that
maintenance ended.

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run cli-upgrade-rollback --source /path/to/clean/candidate \
  --previous-source /path/to/clean/previous
```

## `backup-restore`

`vps-sim run backup-restore` runs `seed-deploy`, then backs up, verifies and
restores the control plane through the real on-host
`local_source.py maintenance <operation>` path
([#540](https://github.com/muniperez/selfrun/issues/540)). It passed one
live Mac run (`daef53`, 328.8s, source `9837ba3`), including the fenced
restore, `restore-confirm` and verified teardown. It is opt-in and
experimental. The `prerequisites` step requires a harness run context and the
`local-maintenance` source capability before any VM starts.

- [#546](https://github.com/muniperez/selfrun/issues/546) guest-operation
  guard. Every maintenance command runs inside
  `harness.runs.guest_operation(context, operation)`. On the target,
  [`guest/maintenance_op.py`](guest/maintenance_op.py) (uploaded and
  hash-checked by `maintenance-inputs`) runs the exact command for the guard's
  operation ID in a detached supervisor, so a lost SSH session does not stop
  it. It derives the receipt from the tool's own JSON result and exit code and
  the following `maintenance status`, and prints it with the result and the
  command's SHA-256. The scenario resolves the guard only with that receipt
  for this operation ID and command. Restore must yield `succeeded`/`fenced`
  (`restored_fenced`, status `restore_pending_confirmation`) and is held;
  `restore-confirm` continues the same guard and must yield
  `succeeded`/`clear`. A timeout, lost SSH, failure or missing receipt leaves
  the guard unresolved, which blocks `vps-sim down`. To reconcile, read the
  receipt with `maintenance_op.py show --state-dir
  /var/lib/selfrun-vps-sim-maintenance/RUN/operations --operation-id ID
  --operation OP` and pass it to `vps-sim guest-reconcile`.
- [#547](https://github.com/muniperez/selfrun/issues/547) supervised emulator.
  The `emulator` step moves after `runner` and `dns-acme` and calls
  `components.start_supervised_emulator(context, driver="lima",
  lima_run=driver.run)`. From then on only the emulator process creates,
  powers, snapshots, restores or deletes VMs. It must be `ready`, the same
  instance and have no unsettled work before every guarded command.

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run backup-restore --source /path/to/clean/committed/source
```

Each maintenance command first checks the reviewed archive, runner and test
ACME CA with `sha256sum --check --strict`. It then restates the original test
overlays, as described in
[local-source maintenance](../../../docs/stateless-seed.md#explicit-local-source-alternative).

| Step | What it checks |
| --- | --- |
| `maintenance-inputs` | Installs `age` on the target, creates a run-scoped age key pair under `/var/lib/selfrun-vps-sim-maintenance/RUN/` (0700/0600, outside the installation, recovery and assets paths) and escrows the identity to `RUN_DIR/maintenance/age-identity` (0700/0600). The identity is never logged. |
| `state-baseline` | Creates the `vps-sim-keep-*` marker plan through the API. |
| `backup` | Guarded `maintenance backup` must report `backup_saved` with a full coordinated archive in the run's backup directory. |
| `verify-backup` | Guarded `maintenance verify-backup` must report `backup_verified` for that backup. |
| `state-change` | Deletes the keep marker and creates the `vps-sim-drop-*` marker. |
| `restore` | Guarded `maintenance restore --confirm-replace-live INSTALLATION_ID` must exit 2 with `restored_fenced` for that backup. |
| `restored-state` | While fenced, the API and dashboard are healthy over test-CA HTTPS, the keep marker is back, the drop marker is gone and a governed write gets 503 `maintenance_in_progress`. |
| `restore-confirm` | Guarded `maintenance restore-confirm --confirm-operation-id ID` must report `restore_confirmed`. |
| `post-restore-health` | Rechecks API `sourceRevision` and dashboard over TLS, re-applies the disposable worker test-CA fixture, rechecks the markers and creates then deletes a marker to prove writes reopened. |

## `upgrade-rollback`

`vps-sim run upgrade-rollback` seeds an older reviewed revision, upgrades it
to a candidate with the real on-host `local_source.py maintenance upgrade`, and
then rolls back as documented in
[server maintenance](../../../docs/server-maintenance.md#upgrade)
([#540](https://github.com/muniperez/selfrun/issues/540)). The rollback uses the
**previous** release's `maintenance restore` on the pre-upgrade backup. It passed
one live Mac run (`b16493`, 506.9s): previous `7d96888`, archive
`cc4a8350…`; candidate `ed0347c` (`0.0.1-local.2`), archive `974cbf65…`. Teardown
was verified. It is opt-in and experimental, and it uses the same guard,
wrapper and supervised emulator as `backup-restore`.

```sh
PATH="/opt/homebrew/opt/openssl@3/bin:$PATH" \
  tools/vps-sim/vps-sim --checkout /path/to/main/checkout \
  run upgrade-rollback --source /clean/candidate --previous-source /clean/previous
```

Both checkouts must be clean and must be different revisions. The previous
revision must have the `local-maintenance` capability. The candidate also needs
`local-overlay-upgrade` and `maintenance-simulator-pin`.
`candidate-source` and `package-candidate` package the candidate as
`0.0.1-local.2` before any VM starts. The seed installs the previous revision as
`0.0.1-local.1`.

| Step | What it checks |
| --- | --- |
| `candidate-assets` | Uploads the candidate archive, its runner and the test CA to `<operation>/assets/<sha256>/`, then checks them with `sha256sum --check`. |
| `state-baseline` | Creates the keep marker. The deployed app serves its page over test-CA HTTPS, and a PUT/GET round trip works. |
| `backup`, `verify-backup` | Creates and verifies the pre-upgrade recovery point. |
| `upgrade` | Guarded candidate `maintenance upgrade --previous-source-sha256 INSTALLED --vps-simulator-ipv4 IP` must report `upgraded` from `server-v0.0.1-local.1` to `server-v0.0.1-local.2`. |
| `upgraded-state` | API `sourceRevision` is the candidate and the dashboard returns 200. Re-applies the worker CA fixture. The keep marker and app are intact, and the app round trip works. Then it creates the post-upgrade-only `drop` marker. |
| `rollback-fence` | Guarded candidate `transfer --keep-fenced` must report `transferred` with `released: false`. Its guard is held. |
| `rollback-stop` | Requires the held transfer guard. Stops every `selfrun` container except postgres, openbao, openbao-agent and caddy, and confirms each is `exited` or `created`. Restore's offline path requires this and never stops containers itself. |
| `rollback-restore` | Guarded previous-release `restore --confirm-replace-live` of the pre-upgrade backup continues the transfer guard and must yield `restored_fenced`. |
| `rolled-back-state`, `restore-confirm`, `post-rollback-health` | As in `backup-restore`. Also checks that API `sourceRevision` is the previous revision, `drop` is gone and the app serves and round-trips. |

A failed upgrade that leaves writes fenced keeps its guard. To recover, follow
the documented rollback under the upgrade's guard ID: stop the containers, run
the previous `restore`, then `restore-confirm`. Then run
`guest-reconcile --accept-failed` with the clear `restore-confirm` receipt. See
the [harness guard](../harness/README.md). Run `261b56` exercised this live when
the upgrade failed readiness before the simulator-pin fix.

## Tests

```sh
python3.13 -B -m unittest discover -s tools/vps-sim/scenarios/tests -t tools/vps-sim
```
