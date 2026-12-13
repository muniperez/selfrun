# Upgrade an existing instance from reviewed source

The CLI must perform a complete instance upgrade, not call an operator-authored
script. Published/signed releases are not a prerequisite for the unreleased
product. Existing data, encryption material, SSH credentials, installation
identity and provider bindings must survive. No reinstall, VPS creation or
data-volume replacement is implicit.

## CLI and release contract

`selfrun instance upgrade <url> --ssh <target> --source <archive> --sha256 <hash>`
selects an explicitly trusted local-source archive. The CLI verifies its
descriptor and extracts its upgrade runner, uploads both over strictly checked
SSH, then prepares and applies that exact release. `--check` discovers and
checks compatibility without building or stopping services. `--prepare-only`
builds the candidate before downtime. `--operation <uuid>` resumes a prior
operation; `instance upgrade status` and `instance upgrade restore` inspect
and recover it. The CLI never changes the active instance or authentication.
Source packaging remains available through the existing local-source packager.

Every release carries `scripts/self-hosting/instance_upgrade.py` and
`packaging/server/upgrade.json`. The release-owned runner, not an old installed
executable, performs the transition. A small versioned JSON protocol decouples
CLI and runner. A release explicitly declares accepted installation layouts,
configuration and identity schemas. Future fundamental layout changes add a
qualified transition in the target release; unsupported transitions fail
before fencing. Never invent compatibility or overwrite unknown metadata.

The CLI stages archives under `/var/lib/selfrun-upgrade/releases/<sha256>/`
and runners under `/var/lib/selfrun-upgrade/runners/<sha256>.py`, protected as
root-only. The runner receives one base64-encoded JSON request argument:
`protocolVersion`, `instanceUrl`, `expectedRevision`, `sourceSha256`, `tag`,
and `operationId` (a UUID). Its actions are `discover`, `check`, `prepare`,
`apply`, `status`, and `restore`. Each prints a final JSON object containing
`protocolVersion`, `state`, `operationId` when applicable, and `sourceRevision`.
Nonzero exits are never success. Preparation/activation run in an operation-
named systemd unit with a protected log, so loss of SSH does not kill them.
Status can be read with the same CLI after disconnection. Requests and artifacts
are pinned into an atomically written operation record.

## Supported installation layouts

- **seeded-v1:** use the existing unsigned local-source maintenance engine,
  retaining original assets, recovery, locking, fence/drain and verified
  encrypted backups. Discover the original operation from its retained source
  assets; do not fabricate installer state.
- **compose-v1:** for pre-installer instances, discover one matching Selfrun API
  using its entrypoint, manifest mount, Compose labels and public identity.
  Adopt the existing resolved Compose model into protected upgrade state,
  preserving service names, environment, paths, networks and volumes. No cloud
  hostname, installation path, app name or commit is hardcoded. Snapshot
  persistent mounts and configuration with all stack writers stopped before
  migrations. A failed post-migration upgrade stays stopped/fenced and requires
  explicit restore; an image-only failure may roll back images automatically.
  Backup failure must never advance to migration. The existing external
  reverse proxy remains in place. A standalone dashboard image from the same
  reviewed source bridges the legacy resident dashboard runtime.

Only the selected stack is modified. Foreign/shared writable storage, ambiguous
API discovery, unrecognized recovery layouts and unsupported schema/dependency
changes fail closed. Backups and prior source/runners/images are retained.
Persistent operation records and backup format versions are independent of
release versions. Backup restore uses the release that created the backup.

## Acceptance criteria

- Upgrade a seeded installation from source through the CLI, including
  migrations, and restore its pre-upgrade data using the CLI.
- Discover and prepare a synthetic pre-installer Compose installation without
  installation-specific scripts; preserve all persistent bindings.
- Reject mismatched archive/runner/revision, unsupported protocol/layout/schema
  transitions, unsafe paths and foreign locks before changing live state.
- Preserve operation state across SSH loss and rerun/status/restore.
- Fault injection demonstrates backup-before-migration and no automatic
  downgrade of a migrated database.
- Verify public revision/readiness after activation, without leaking secrets.
