# Server release assets (T40)

This is the **server** release channel for Selfrun. Use the same exact source
revision to build the CLI for a server release.

The prepared pair is **server `server-v1.0.0` and new CLI `v1.0.0`**. Both eventual
tags must select the same eventual canonical `main` SHA containing these
changes. CLI 1.0.0 is an intentional reset from historical 4.x, superseding the
interim CLI 1.0.4 selection. Separately authorized historical CLI tag/release
cleanup must complete before creating the new CLI tag; an old `v1.0.0` is not
this candidate. This preparation does not perform or prove that cleanup.
See [exact CLI delivery](../../docs/cli-distribution.md).
Prepared metadata is not evidence of signed publication, a supported upgrade
path, or completed live qualification. See the [release notes](bundle/release-notes.md).

The [maintenance implementation](../../docs/server-maintenance.md) provides
coordinated backup, upgrade, restore and transfer through the durable
maintenance authority, plus independent OpenBao recovery-dependency archives.
These flows have not been qualified on a real host. Asset presence does not
qualify them.

The tag-only publication job in `.github/workflows/server-release.yml` accepts
`server-vMAJOR.MINOR.PATCH[-prerelease]` from canonical `main`. Pull requests run
synthetic contract tests without registry/signing credentials. Publication
requires the maintainer-controlled `server-release` environment, GHCR write
permission and GitHub OIDC; configure environment approvals/tag restrictions
before enabling releases. Neither running tests nor merging T40 authorizes
creating a release tag, publishing images or deploying anything.

## Required handoffs

The workflow deliberately fails **before registry login or image publication**
until all of these are present in the selected source revision:

- Every worker image contains both `runtime-agent/linux-x64/selfrun-agent`
  and `runtime-agent/linux-arm64/selfrun-agent`, published self-contained
  with native runtime libraries included in each single-file executable.
  The existing `SELFRUN_AGENT_RID` build argument remains accepted (`linux-x64` or
  `linux-arm64`); it chooses the first publish, not the available target set.
  Release builds no longer derive an agent RID from the worker image platform.
  Before assembling each worker index, T40 extracts **both** agents from each
  platform image and checks their actual ELF machine types.
- T41's dashboard accepts validated public configuration at startup, with no
  `VITE_*` build arguments. Root build contexts, API/dashboard port 8080 and the
  existing .NET entry points remain the frozen image interface. T40 does not
  edit the existing Dockerfiles or Compose definition.
- T41/T43/T44 supply `packaging/server/bundle/` with `compose.yml`,
  `configuration.schema.json`, `configuration.example.json`, `install-server.sh`,
  `maintenance.sh`, `release-notes.md` and `upgrade-prerequisites.md`, plus any
  supporting scripts/configuration. Only regular files/directories are allowed.
  Keep operator secrets and generated execution output out of these assets.
  The bundle no longer ships a Cloudflare token overlay: the installer imports
  an opted-in managed DNS token into OpenBao over stdin and migrates mounted
  legacy tokens on upgrade (see the
  [server installer](../../docs/server-installer.md#optional-managed-application-dns)).
- `packaging/server/release.json` supplies the server version, schema versions,
  dependency digests and CLI source policy. The prepared release permits the
  Selfrun CLI built from the exact server release source revision. See the
  [public candidate handoff](../../docs/public-candidate-handoff.md) for the
  remaining live qualification steps.

Compose must reference exactly the three product images and the five dependency
images. Each image may be a literal manifest-pinned digest or the corresponding
`${SELFRUN_API_IMAGE:?required}`, `${SELFRUN_DASHBOARD_IMAGE:?required}`,
`${SELFRUN_WORKER_IMAGE:?required}`, `${SELFRUN_POSTGRES_IMAGE:?required}`,
`${SELFRUN_OPENBAO_IMAGE:?required}`, `${SELFRUN_KRATOS_IMAGE:?required}`,
`${SELFRUN_CADDY_IMAGE:?required}` or `${SELFRUN_REGISTRY_IMAGE:?required}` placeholder (plain `${NAME}` also works).
Packaging substitutes only these image values and rejects source builds,
floating/unlisted images or missing manifest images. Other installation inputs
remain uninterpolated; packaging never needs operator credentials.

## Manifest schema 1

`scripts/server-release/release.py` is the executable, strict manifest/input
validator. Unknown fields, duplicate JSON keys, partial CLI intervals,
noncanonical product repositories and unsupported architectures are rejected.

| Field | Required value |
| --- | --- |
| `schemaVersion` | Integer `1` |
| `serverVersion` | Exact semantic version without the `server-v` prefix |
| `architectures` | `["linux/amd64", "linux/arm64"]`, in that order |
| `dependencies` | Object with exactly `postgres`, `openbao`, `kratos`, `caddy`, `registry`; each value is an OCI reference ending in `@sha256:<64 lowercase hex>` |
| `applicationMigration` | Exact latest EF migration ID present in this source revision |
| `identitySchemaVersion`, `configurationSchemaVersion` | Positive integers from the owning task |
| `cliCompatibility` | Exactly `protocolVersion: 1`, `minimumVersion`, `maximumExclusiveVersion`, `sourceRevisions` |

With both version bounds set to `null` and an empty `sourceRevisions` list,
the producer writes the exact server build revision into the signed CLI
allowlist. A release can also declare explicit source SHAs or a half-open
semantic version interval. The CLI must match the declared protocol version
and either an allowed source revision or the version interval. Live
qualification requires exercising the CLI and server together.

The producer adds `releaseTag`, the exact checked-out `sourceRevision`, and
`images: {api, dashboard, worker}` with canonical
`ghcr.io/muniperez/selfrun-release-<component>@sha256:<digest>` values. The workflow
builds both platforms separately, assembles each multi-architecture index,
records the exact source revision in image labels, then signs the immutable
index and attaches source/workflow provenance. Dependency indexes must also
contain both supported platforms.

The verifier requires exact component-to-repository mapping and lowercase
immutable SHA-256 digests. It verifies the signed inventory, source revision
and canonical workflow provenance.

The final detached `server-manifest.json` additionally contains
`bundle: {name, sha256}` and `files: {relativePath: sha256}`. The archive is
`selfrun-server-<VERSION>.tar.gz`. To avoid a circular archive checksum, it
contains `server-release.json` (the identical manifest core without `bundle`
and `files`) rather than the detached archive-binding manifest. The verifier
requires byte-for-byte agreement and validates every archive member without
extracting it; links, traversal, extra/missing and duplicate members fail.
Keep the detached manifest alongside the archive when installing.

The bundle includes generated `images.env` and digest-rendered Compose. The API
must mount `server-release.json` read-only and set
`ServerRelease__ManifestPath` to its container path. This is verified package
metadata, not a configurable compatibility claim. Invalid/missing configured
files fail API startup. A source build with no configured file reports no
packaged version or compatibility claims. Anonymous `GET /api/instance` retains
`product`, `protocolVersion`, `appDomain` and adds `serverVersion`,
`sourceRevision`, `cliCompatibility`; it does not expose image/dependency data.

## Trust and exact-release verification

Install Cosign v2.6.5 independently from its official distribution. Trust is
Sigstore's public production TUF trust root, Fulcio issuer
`https://token.actions.githubusercontent.com`, the **exact** certificate
identity
`https://github.com/muniperez/selfrun/.github/workflows/server-release.yml@refs/tags/<selected-server-tag>`,
and transparency/inclusion verification. Never disable certificate, transparency,
or inclusion checks, use a wildcard workflow identity, or trust a checksum
solely because it was downloaded next to an archive.

For an actual published `$tag`, download these assets from its **exact** release
URL into `$assets` (the repository's ignored `.local/artifacts/` for development):
`server-manifest.json`, `selfrun-server-<VERSION>.tar.gz`, `install-server.sh`,
`verify-server-release.py`, `checksums.txt`, `checksums.txt.sigstore.json`.
Do not execute the downloaded installer or verifier before independent
verification. From the download directory:

```sh
cosign verify-blob --new-bundle-format \
  --bundle checksums.txt.sigstore.json \
  --certificate-identity "https://github.com/muniperez/selfrun/.github/workflows/server-release.yml@refs/tags/$tag" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  checksums.txt
sha256sum --check --strict checksums.txt
python3 verify-server-release.py verify --directory . --tag "$tag" --anonymous-pulls
```

The verifier requires Python 3, Cosign, Docker Engine, Compose/Buildx and network
access to GitHub/GHCR, Sigstore's trust-root/transparency infrastructure and the
pinned dependency registries. It verifies the signed asset inventory before
parsing package metadata, checks each product signature/provenance against the
same source and exact workflow identity, verifies both platform definitions,
and optionally pulls every image/platform with a fresh empty Docker auth
configuration. Release CI makes those anonymous pulls mandatory; it never
changes GHCR visibility to conceal a permission failure. The maintainer must
enable public package visibility before a release can pass that gate.

Only then may T43's installer perform installation/preflight. Its reserved URL is
`https://github.com/muniperez/selfrun/releases/download/server-v<VERSION>/install-server.sh`.
The verifier does not install, extract, start services or mutate customer VPSs.
Image verification/pulls use the local Docker cache but perform no deployments.

### Application VPS agent architecture

The worker probes the deployment target's actual `uname -m` over the existing
SSH connection before choosing an agent or creating runtime credentials.
`x86_64`/`amd64` selects `linux-x64`; `aarch64`/`arm64` selects `linux-arm64`.
This is independent of the control-plane worker's architecture and provider
image defaults. Unsupported targets, failed/missing probes, absent target
executables and mismatched ELF headers fail with `runtime_agent_install_failed`;
the worker does not upload or run a different-architecture agent.

Uploads keep the existing remote `runtime-agent/selfrun-agent` name and
`/opt/selfrun/agent/selfrun-agent` installation path. Both pre-install and
final verification hash the selected executable, including reuse/repair paths.
No provider/model schema or remote installer change is required.

Source/development `Worker:RuntimeAgent:BundlePath` still accepts the original
flat `selfrun-agent` alongside the three shared installer assets. A flat
binary is used only when the target RID path is absent, and its ELF architecture
must match the probed target; there is no control-plane-architecture fallback.
Use the RID subdirectories to support both target types from a source worker.
The deployment overload without a remote probe fails closed rather than
assuming the worker and target have the same architecture.

These are source contracts, not native-host qualification. Both worker
platforms managing both VPS architectures still require authorized native
image/host acceptance; no release or deployment is qualified by this repair.

Server GitHub releases use `make_latest=false` (`gh --latest=false`), with
prereleases marked accordingly. Optional `server-channel/stable.json` discovery
is not published by this workflow; exact release selection needs no channel.
Never use repository-wide latest-release discovery or CLI executable archives.

### GHCR publishing prerequisites

The publish job requires the release-only packages to be publicly accessible
and writable by this repository's GitHub Actions workflow. The `server-release`
environment must permit `server-v*` tags. The job requests `packages: write`,
`contents: write` and `id-token: write`.

## Focused checks and remaining evidence

### Local preparation preflight

From a clean checkout of the reviewed candidate commit, this validates source
metadata and bundle handoffs only; it does not create tags, contact registries,
sign, publish, pull images or deploy:

```sh
python3 -B scripts/server-release/release.py preflight \
  --root . --config packaging/server/release.json \
  --payload packaging/server/bundle --tag server-v1.0.0 \
  --source "$(git rev-parse HEAD)"
```

After integration, record the final canonical `main` SHA and recheck that both
selected tag names are unused before requesting separate publication approval.
Do not substitute the preparation branch's parent SHA. Release-environment
approvals/tag restrictions, real signed inventories/provenance, anonymous image
pulls and live acceptance remain separate gates; a successful local preflight
does not satisfy them. Do not run the real publication verifier as a local-only
preflight: it performs registry verification and can pull images.

### Contract tests

From the repository root:

```sh
python3 -B -m unittest discover -s scripts/server-release -p 'test_*.py' -v
python3 -B -m unittest discover -s scripts/self-hosting -p 'test_*.py' -v
dotnet test modules/tests/Selfrun.Cli.Tests/Selfrun.Cli.Tests.csproj \
  --configuration Release --artifacts-path .local/artifacts/t40-cli-dotnet \
  --results-directory .local/artifacts/t40-cli-results \
  --filter 'FullyQualifiedName~Seed|FullyQualifiedName~Release' -m:1
dotnet test modules/tests/Selfrun.Tests/Selfrun.Tests.csproj \
  --configuration Release --artifacts-path .local/artifacts/t40-dotnet \
  --results-directory .local/artifacts/t40-test-results \
  --filter 'FullyQualifiedName~ServerReleaseMetadataTests|FullyQualifiedName~Instance_discovery' -m:1
```

Synthetic tests cover tampering, mixed releases, provenance/source disagreement,
architecture definitions, both target-agent ELF payloads per worker platform,
compatibility shape, Compose pins, anonymous-pull configuration and missing
handoffs. They do **not** prove
real multi-architecture image builds, OIDC signing, live transparency inclusion,
registry visibility/anonymous pulls, universal dashboard operation, successful
installation, or final compatibility/hosted qualification. Those checks require
the merged handoffs and authorized release/validation stages.
