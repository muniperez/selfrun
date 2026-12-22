# Selfrun server 1.0.0 preparation — not a qualified server release

The selected companion CLI is the **new 1.0.0**. Eventual tags `server-v1.0.0`
and `v1.0.0` must select the same eventual canonical `main` SHA. CLI 1.0.0 is an
operator-selected reset from historical 4.x, not a SemVer upgrade, superseding
the interim CLI 1.0.4 selection. The operator separately authorized historical
CLI tag/release/asset cleanup; it must finish before the new tag can be created.
This preparation neither performs nor proves that cleanup. An old `v1.0.0`
tag is not this candidate. Use exact tags, never repository `latest`. The new
CLI is not yet available or published by this preparation; these notes do not
announce signed artifacts.

## Source scope and qualification limits

- The source includes application hosting/deployment, CLI/dashboard management,
  database and durable-storage workflows, and sleeping-environment controls
  integrated by PR #411. Source presence is not live acceptance evidence.
- Server targets are `linux/amd64` and `linux/arm64`; CLI targets are `linux-x64`,
  `linux-arm64`, `osx-arm64` and `win-x64`. Native clean-machine qualification
  remains separate from cross-publishing or synthetic contract checks.
- Protocol 1 and exact-source CLI compatibility remain in force. No tested CLI
  version interval or supported upgrade path is assigned by these notes.
  Dependency digests, schemas and migration are supplied by release metadata,
  not inferred from the version number.
- Hosted candidate (#39) and shared password/session/recovery authentication
  (#44) acceptance are tracked separately; this preparation does not establish
  their completion. Sleeping-feature validation is not all-product release
  qualification or proof of a uniform signed 1.0.0 bundle.
- Sleeping per-step crash-matrix coverage (#458) and Actions live wake (#459)
  are deferred. Managed DNS live qualification is deferred; DigitalOcean and
  Vultr snapshot qualification remains gated.
- Signed publication, exact workflow/source provenance, registry visibility,
  provider/server-architecture lifecycles and live maintenance qualification
  require their own authorized evidence. Local tests do not complete them.

## Private image registry

Every installation now runs a private OCI registry (`registry` dependency,
pinned by digest) so `selfrun deploy --build-mode local` and the optional
image-upload relay work without extra configuration. It has no published port;
clients reach it through the API hostname. Registry data lives in the existing
`artifacts` volume and is included in coordinated backups. Upgrading an earlier
installation adds the service and creates its credentials automatically.
`compose.registry-relay.yml` now sets only the relay settings.

## Maintenance source implementation

The installer dispatches signed, inventory-checked maintenance code under its
persistent installation lock. `upgrade` and `restore` run the selected
release's signed helper. Coordinated operations call the durable maintenance
authority inside the API image, passing input on stdin. Maintenance never kills
accepted work.

- `backup`: fence, wait for drain within a bounded time, capture, verify,
  release. The capture covers both PostgreSQL databases, the OpenBao, artifact
  (registry) and Caddy volumes, installation metadata and credentials, and the
  OpenBao recovery material. Each component is age-encrypted separately.
- `verify-backup`, `remove-backup` and `schedule-backup` (authored units only,
  never installed).
- `upgrade`: pre-upgrade backup, then stop, switch, migrate, start and verify.
  The phases are persisted, so an interrupted upgrade can resume. A failure
  before migration is rolled back automatically. A failure after migration
  stays fenced, with rollback guidance.
- `restore`: verified before it changes anything. Replacing a live installation
  requires explicit confirmation. The restored host takes over the authority by
  transfer and stays fenced until `restore-confirm`.
- `transfer`: increments the epoch and binds the authority to this host's
  `host-id`. It does **not** stop an old host running on its own database copy,
  or an unreachable host that holds live provider credentials.
- `release`: an escape hatch for a recorded fence.
- Independent recovery-dependency archives (`*-recovery`) remain available and
  are not full backups.

Automated service stop and removal remain unavailable. None of these flows has
been qualified on a real host. See [upgrade prerequisites](upgrade-prerequisites.md).
