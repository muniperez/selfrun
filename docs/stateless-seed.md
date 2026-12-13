# Stateless control-plane seed

Issue #90 supersedes the required laptop journal and hidden bootstrap identity.
This is source functionality, **not publication or live-provider qualification**.
The [seed release/qualification gate](seed.md) still applies: an exact signed,
compatible server release is mandatory in signed mode. Never bypass compatibility, publish
artifacts, or substitute an unqualified release just to make seed proceed.

## Guided installation

Choose a CLI build and run `selfrun seed`. No JSON, Python, or helper
script is needed on the workstation. Use a terminal with OpenSSH client tools
installed; the wizard handles keys and host verification for new installations.
Linux/macOS also use standard `stat`, `id`, and `sync` utilities.
See [provider permissions and host requirements](seed.md#before-starting).

### Download a candidate

The [CLI download page](https://muniperez.github.io/selfrun/downloads.html) has direct
downloads for Windows x64, Apple silicon macOS, and glibc Linux on x64 or ARM64.
Choose the build for the computer where you will run the CLI. Extract the
archive and put `selfrun` (`selfrun.exe` on Windows) on your PATH.

```sh
selfrun seed
```

These are unsigned test builds. Each archive includes a `SOURCE.txt` file
identifying the commit it was built from. Older builds may still prompt for
SSH inputs; build from current source for automatic host key pinning. You can also run the executable
directly in the extracted directory with `./selfrun seed` on macOS or Linux,
or `.\selfrun.exe seed` in Windows PowerShell.

`help seed` reports `Embedded TEST source:` with the exact revision when
`local` is available. The review candidate and future CLI archives built
by the updated CLI release workflow carry it. Existing releases, ordinary
`dotnet publish` without the `Seed` profile, and the ordinary source-mode CLI
installers do not gain it. Even in a signed CLI archive, choosing `local`
does not select a signed **server** release.

### Publish from a clone

Install Git and the .NET 10 SDK. The CLI embeds the server source from the current commit. Commit any local changes you want to include before publishing.

```sh
git clone https://github.com/muniperez/selfrun.git
cd selfrun
dotnet publish modules/cli/Selfrun.Cli.csproj -p:PublishProfile=Seed -o .local/artifacts/seed-cli
cd .local/artifacts/seed-cli
./selfrun seed
```

In Windows PowerShell, use `.\selfrun.exe seed` for the last command.

The profile builds a standalone executable for your SDK's platform and picks
up the checked-out Git revision automatically. It embeds only tracked files
from that commit, not your working files or credentials. The executable
prepares the archive and shows its SHA256 and revision on the plan; no
checkout is required to run it afterward. The VPS builds the selected source
natively using the existing installer (see the
[local-source limitations](#explicit-local-source-alternative) below).

### Review, install, and resume

1. Choose **`local`** to use the executable's matching committed source for a
   **test installation**. Only choose **`signed`** if you have an actual
   compatible published `server-v…` tag and independently installed Cosign
   2.6.5. No compatible signed server release is currently available. Missing
   assets or incompatibility stop that operation; they never fall back to source.
2. Select your provider, exact region and size IDs, architecture, dashboard
   hostname and separate application suffix. Use the hidden provider-credential
   prompt. Verify the provider account,
   selected source, quote, and exclusions. Typing `create` approves the exact
   displayed plan only, and asserts you are the sole authorized creator with
   no unresolved request. Nothing is allocated until then. Billing continues
   through pauses, DNS propagation, and install failures.
3. The wizard verifies the original VPS as it boots. Review the separate
   pinned-host plan and type `install` to approve it. If the provider has not
   assigned the server's public IPv4 yet right after `create`, or if first boot
   takes longer than the wait, the wizard reports that the server is still
   starting and exits so rerunning the same command continues without creating
   another VPS.
4. Set the two printed A records for the dashboard and API and remove conflicting
   records. Do not point the application wildcard at the control-plane VPS.
   When HTTPS is verified, use the protected recovery export and enter the
   one-time token manually at the printed `/setup` URL. Keep an independent
   encrypted copy of the recovery material. Guided `seed` records a completed
   recovery export so rerunning `selfrun seed` does not prompt to export the
   same recovery material again. Then sign in or run the printed
   `selfrun instance add` and `selfrun login` commands.

Rerun `selfrun seed` in the same terminal environment to resume with the same
state and executable. The default protected directory is
`$XDG_CONFIG_HOME/selfrun/seed-guided` (normally `~/.config/selfrun/seed-guided`).
`selfrun seed --state-dir PATH` selects a separate owner-only state directory
for an independent installation; do **not** use it to bypass an unresolved
create. Preserve the seed ID, source archive, key and state. No provider token
is saved. If the server's public IPv4 was not ready yet, resume checks provider
inventory for the recorded server ID; if a prior create was interrupted before a
server ID was recorded, resume checks inventory and directs you to reconcile the
original operation in the provider console. In either case, resume may prompt for
the token for a read-only inventory lookup, and empty inventory is never evidence
that a create failed: never delete the state or try another create. After the
target is known and its SSH host key is pinned, SSH continuation does not
require the token. Keep guided state on a protected local filesystem (with hard
links on Unix). Abandoned staging files do not block resume or authorize
creation; a published dispatch marker always prevents another create.

For a TEST install, the wizard checks the archive against the executable's
embedded source before planning and on resume. Canceling the initial credential
prompt leaves no session or provider request; rerun the wizard to reuse the
verified archive. A mismatched archive is never overwritten or used.

Hetzner has no project-identity API. Guided seed stores only a seed-specific
fingerprint of the original token in protected state, not the token or its
fingerprint in the report. Use that same token when resuming a paused plan
or reconciling an uncertain create. A matching project label does not let a
different token make provider requests for this seed.

### Automatic SSH host key pinning

The wizard generates a dedicated, unencrypted Ed25519 operator identity in the
owner-only state directory. It registers only the public key. Back up the
private identity and state securely; the wizard does not use or forward an SSH
agent for this key.

On the first SSH connection, the wizard pins the server's ed25519 host key in
protected state (trust on first use). No fingerprint or provider console step
is needed. Resumes reuse that pin, and a changed key stops the seed before any
command or secret is sent. A network attacker present during that first scan
could impersonate the host, so seed from a trusted network and protect the
provider account. Sessions already pinned keep their original identity and pin.

## Explicit local source alternative

The [reusable Actions seed workflow](github-actions.md#test-local-source-build-and-seed)
can package an exact canonical-main SHA and build its matching CLI on a fresh
runner with explicit `artifact_source: local-source`. Its primary configuration
is a website-generated, non-secret `SELFRUN_SEED_CONNECTION` Environment variable,
with provider credential and SSH key in separate Environment secrets.
Signed server release trust remains the default; source mode is explicitly TEST.

The following lower-level interface remains available for scripted callers
that already manage their own explicit material inputs.

For operator-controlled TEST deployments without publishing to GitHub or GHCR,
package a **clean, locally committed** source revision:

```sh
umask 077
python3 -B scripts/self-hosting/local_source.py package \
  --version 0.0.1-local.1 \
  --output "$PWD/.local/artifacts/local-seed/source.tar.gz"
```

Build the CLI from that same revision, letting the SDK append its full source
SHA (do not also append it manually to `InformationalVersion`):

```sh
dotnet publish modules/cli/Selfrun.Cli.csproj --configuration Release \
  --artifacts-path .local/artifacts/local-seed/cli-build \
  --output .local/artifacts/local-seed/cli \
  -p:SourceRevisionId="$(git rev-parse HEAD)"
```

Set `serverVersion` in the protected seed config to `server-v0.0.1-local.1`.
Add `--local-source /absolute/path/source.tar.gz --source-sha256 REVIEWED_SHA256`
to **both** `seed plan` and `seed apply`. Review the archive hash, source, native
architecture, SSH identity and quote before approving. These flags are never
inferred from a failed download; omitting either fails. `check` and `export`
require neither artifacts nor provider credentials for an explicit trusted host.

This mode uses **operator-pinned source**, not GitHub/Sigstore release authority.
The SHA256 must come from the operator's reviewed packaging output, not an
untrusted download. The CLI validates and copies the archive before provider
creation, binds its hash and authority into approval, transfers it through
independently pinned SSH, and verifies both archive and runner hashes on-host
before execution. Never use a checksum beside an untrusted archive as approval.

The dedicated Ubuntu VPS builds the three product images natively, records
their immutable Docker content IDs, validates both worker-agent executables,
and pulls dependencies at the existing pinned registry digests anonymously.
There is **no** product-image push, GitHub release, or GitHub credential on the
VPS. Internet access to upstream package/base-image/dependency registries is
still required. Builds need additional CPU, disk, time and memory; existing
runtime refusal floors are not measured build-capacity guarantees.
Local mode accepts nominal 2-GiB hosts with at most 256 MiB reserved by the
kernel/hypervisor, retaining the two-CPU and disk floors. On hosts below 4 GiB
physical RAM it creates one protected 4-GiB swap file in the seed operation
directory and a matching persistent systemd swap unit. It never replaces
existing swap or conflicting units; keep the operation directory on this host.

The shared installer preserves installation identities, protected credentials,
independent recovery output and maintenance locking. Local mode explicitly
allows initialization/startup before DNS, without replacing HTTPS with HTTP or
exposing internal service ports. A running stack awaiting DNS is **not ready**:
public HTTPS and browser setup remain separate handoffs. Preserve the same
source archive/hash, user key and target across retries; build failures never
authorize replacement VPS creation. Protected build logs are under the uploaded
source's `.local/artifacts/local-seed/`. Local assets are not compatible with
the signed-release maintenance entrypoint, which refuses local-source
installations, manifests and backups; migration to a published release needs a
separately designed and qualified transition, not reinstall/adoption.

Coordinated maintenance of a local-source installation uses the explicit,
on-host `local_source.py maintenance <operation>` path as root. It runs the
selected source's own installer and maintenance logic with the same lock,
inventory, identity, fencing/drain, backup-verification and rollback checks.
Run the runner extracted from the reviewed archive. Before running it, verify
the archive with `sha256sum --check` against the hash you reviewed. Pass that
hash as `--sha256`. The archive must be at
`<operation>/assets/<sha256>/source.tar.gz` beside the protected configuration.
Assets are rebuilt from the pinned source and image IDs and must be
byte-identical. Except for `upgrade` and `restore`, the reviewed source must
equal the installed one. `upgrade` also needs `--previous-source-sha256`,
restating the installed reviewed hash. It requires a strictly newer
`X.Y.Z-local.N` from a different archive and verifies the previous source's
retained images before fencing. If an interrupted upgrade already switched the
installed source, resume with the same `--previous-source-sha256` recorded for
that upgrade. `restore` requires the exact source that created the backup.
Scheduled units, `stop` and `remove` are unavailable.
Neither path transitions between local-source and signed authority.

Guided seed versions of the form `X.Y.Z-local.<40-character commit>` are also
valid for maintenance when the suffix equals the recorded source revision.
They are an unordered baseline: an explicitly reviewed upgrade can select a
numeric `X.Y.Z-local.N` of the same or a newer base version, with a different
source archive. A commit-suffixed version is not an ordered upgrade target.
The installed identities, credentials, data volumes and previous source remain
unchanged by version selection.

For a disposable simulator installation created with test overlays, restate
the **original independently reviewed** values on every local-source
maintenance operation, including backup, verification and restore:

```sh
--test-acme-directory "$test_acme_directory" \
--test-acme-directory-ca "$test_acme_directory_ca" \
--test-acme-directory-ca-sha256 "$test_acme_directory_ca_sha256" \
--test-hetzner-api "$test_hetzner_api"
```

Supply only the overlays used at installation; all three ACME options are
required together. The CA must be a canonical, protected root-owned file and
its explicit SHA256 must match its bytes. The endpoint must be the original
canonical private simulator endpoint. Missing, changed or repeated options
are rejected, as are assets differing from the reconstructed inventory.
On a replacement host, supply the independently recorded values, not values
extracted from a backup. Restore still authenticates the backup against the
exact selected source and bundle before changing the installation. These
options do not apply to signed-release maintenance. A local-source `upgrade`
of a test-overlay installation is allowed only when the installed state and
the candidate restate identical overlays; dropping, adding or changing either
overlay is refused before any change. An upgrade's readiness check resolves
the public hostnames, so on a simulator target restate the installed
`--public-address` as `--vps-simulator-ipv4`. Maintenance accepts it only for
an installation that records `testHetzner` and only when it equals the sole
`--public-address`. This interface must exist in the exact
reviewed source used to install and maintain the fixture; it does not retrofit
older source archives.

An explicitly reviewed `--refresh-partial-source` on local `plan`/`apply` can
repair source defects **only while phase is `prepared`, before any OpenBao
initialization**. It binds the previous source hash/revision, requires identical
release/dependency/schema contracts, verifies the original bundle/credentials,
and preserves installation IDs, database volumes and keys. Sources/assets are
content-addressed; the previous bundle and refresh audit are retained. Interrupted
refresh markers block further mutation. This is not a ready-host upgrade,
an automatic retry with changed source, or a signed-release trust transition.

### Simulator-only test ACME authority

For a disposable [local VPS simulator](specs/local-vps-simulator.md) target
only, a root operator on the host can run `local_source.py install` with all of
`--test-acme-directory https://HOST[:PORT]/PATH`,
`--test-acme-directory-ca /root-owned/directory-ca.pem` and
`--test-acme-directory-ca-sha256 REVIEWED_SHA256`, together with
`--test-hetzner-api` for worker simulator routing. The CA file must be exactly one
PEM CA certificate (the ACME directory's transport CA, not the issuing root)
with protected root-owned ancestors. Before the local bundle inventory is
hashed, the installer prepends `acme_ca`/`acme_ca_root` to the control-plane
Caddyfile, adds the CA file and a read-only Caddy mount, and records `testAcme`
in the manifest and installation state. Caddy then has exactly that one issuer
and never falls back to a public CA. Resume or refresh with different or absent
options fails. Signed releases refuse the file, the manifest field and the
flags, and signed maintenance upgrades refuse a `testAcme` installation.
A simulator-enabled CLI can pass these options during seeding. See
[Simulator-only seed options](#simulator-only-seed-options). The installer also
passes the same directory, CA file and CA SHA256 to the worker, with a read-only
CA mount. The worker accepts them only together with the Hetzner emulator's
`SimulatorOnly` routing. It verifies the hash, URL and single CA certificate at
startup and refuses to provision non-Hetzner servers while they are set. New
servers receive the CA and a `global.caddy` file with `acme_ca`/`acme_ca_root`
through cloud-init. Cloud-init checks the CA hash before Caddy starts, and the
deploy script imports that file ahead of the app configs. Servers created
before the options were set keep their original issuer. Signed release payloads
that configure the worker test ACME authority are refused. Use
[`tools/vps-sim/dns-acme`](../tools/vps-sim/dns-acme/README.md) for the test DNS
and Pebble fixture.

### Simulator-only Hetzner emulator routing

For the same disposable simulator target only, `local_source.py install
--test-hetzner-api http://PRIVATE-IPV4:PORT/v1/` routes the packaged API and
worker to the [fake Hetzner emulator](../tools/vps-sim/README.md). The address
must be a canonical RFC 1918 IPv4 literal with an explicit port and exactly
`/v1/`. Loopback, link-local, public and hostname endpoints are refused.
Loopback inside a container is the container itself. Container-to-host access
uses the guest's Docker bridge to a guest or Lima host-side address, which the
harness must prove separately from the CLI's loopback forward. Before the local
bundle inventory is hashed, the installer adds `Hetzner__BaseUrl` and
`Hetzner__SimulatorOnly` to the API and worker shared environment, and records
`testHetzner` in the manifest and installation state. Resume or refresh with a
different or absent endpoint fails, and tampered bundles fail verification.
Signed releases refuse the field, the flag and any packaged `Hetzner__`
environment. Signed maintenance upgrades refuse a `testHetzner` installation.

The emulator is plain HTTP. This trust boundary covers only the synthetic
`vps-sim-test-only` credential on a private disposable network. With
`SimulatorOnly`, the Hetzner client refuses any other credential before
sending a request. It does not relax TLS verification for other endpoints.
Without this option, ambient `Hetzner__*` variables do not reach the services
because the installer filters the Compose environment.

### Simulator-only seed options

Only a CLI built with `-p:EnableVpsSimulator=true` accepts these
`selfrun seed plan|apply` options, and only with `--local-source`. The plan must
also use the simulator Hetzner endpoint and the synthetic credential:

- `--vps-simulator-ipv4 ADDRESS` must exactly equal the canonical RFC 1918
  address that the simulator provider reports for the existing provider-created
  target. It is passed on to `local_source.py install --vps-simulator-ipv4`, so
  the private-address DNS policy applies only to that pinned target.
- `--test-acme-directory URL` and `--test-acme-directory-ca FILE` must be
  supplied together, with `--test-hetzner-api`. The CLI accepts the CA file only
  if it is protected and contains exactly one PEM CA certificate. It hashes and
  copies the file into the reviewed release. During installation, it uploads the
  copy over the pinned SSH session, verifies its SHA256 on the host and passes
  all three `--test-acme-*` options.
- `--test-hetzner-api URL` follows the endpoint rules above and is passed on
  unchanged.

The plan records these values with the simulator authority, so they are part of
the approval. If any value, the emulator endpoint or the credential changes, a
re-run plan needs a new approval. Resume refuses an installation whose recorded
`testAcme` or `testHetzner` differs from the approved values. Default CLI builds
reject all four options before reading inputs. In simulator-enabled builds,
guided local-source seed offers an explicit opt-in. It copies the CA into the
guided state, records its SHA256 and checks it again on every run. When resuming
with simulator options, guided seed may prompt for the original synthetic
credential again for read-only emulator inventory. It passes the created
target's address as `--vps-simulator-ipv4` only after inventory reports that
target. Use the guided recovery export for a simulator installation with test
ACME or Hetzner routing. It verifies those settings against the guided plan over
the pinned SSH session. `selfrun help seed` lists these options only in
simulator-enabled builds.

## Protected configuration and user-owned key

Create a caller-owned `seedId` **once** with `selfrun seed new-id`
(`generate-id` is an alias). Keep its 32 lowercase hex characters across retries,
machines and CI runs. No command silently generates a replacement identity.
Configuration is JSON schema version 1:

```json
{
  "schemaVersion": 1,
  "seedId": "0123456789abcdef0123456789abcdef",
  "provider": "digitalocean",
  "providerAccount": "DigitalOcean team YOUR-TEAM-UUID",
  "region": "nyc3",
  "size": "s-2vcpu-2gb",
  "domain": "cloud.yourdomain.com",
  "appDomain": "apps.yourdomain.com",
  "serverVersion": "server-v1.2.3",
  "architecture": "linux/amd64"
}
```

Replace example account, selection, domains and release with your reviewed
values. `providerAccount` is the stable authorized account scope, never a token
or token hash: DigitalOcean uses `DigitalOcean team <account.team.uuid>` when
the [official Account API](https://docs.digitalocean.com/reference/api/reference/account/)
returns team context. `account.uuid` identifies the individual user, not the team.
Only when `team` is absent does it use `DigitalOcean account <account.uuid>`;
present but missing/invalid team identity blocks credential-backed operations,
without falling back to the user. Team IDs are API strings, not necessarily
hyphenated GUIDs. A different authorized user or rotated credential for the same
team preserves the stateless account binding and approval. Vultr uses
`Vultr account <lowercase SHA256 of account email>`. Hetzner exposes no stable
project-identity endpoint: use `hetzner-project:<your independently verified
project identifier>`. That label is a caller assertion, **not** API proof of
project identity. Independently verify the project in its authenticated console,
especially for initial creation or rotated tokens. Existing resources must also
match API-visible ID/labels/region/size/image and independently pinned SSH identity.
Tags aid lookup; possessing a seed ID or resource ID is never authorization.

### Historical DigitalOcean account bindings

Old configs, approvals and protected host metadata can contain
`DigitalOcean account <user uuid>` even when the original credential selected a
team. A current team response does not prove which team that historical approval
authorized. Credential-backed use of such a config returns
`reconciliation_required` before inventory or mutation; it never silently
converts user scope to team scope.

Before explicitly changing a pre-host config to `DigitalOcean team <team uuid>`,
independently establish the originally approved team, resource/key ownership,
and any unresolved creation through authenticated console/support and retained
records. Preserve seed ID, resource IDs and SSH trust; review a fresh plan and
approval. A same-user match or a matching seed tag alone is insufficient. If the
historical team cannot be established, stop credential-backed continuation.

For an existing host, changing only the config does **not** migrate the original
protected host account binding: it remains an immutable identity conflict and
requires read-only reconciliation. No host metadata migration is implemented.
Keep legitimate host-only check/export/continuation with the original config,
explicit target and independently pinned SSH identity, without supplying a
provider credential. Genuinely individual-only old configs remain valid when
the API omits `team`. Legacy journal commands retain their original credential
requirement and do not silently rewrite historical approvals.

`architecture` defaults to `linux/amd64`; `linux/arm64` is supported when the
selected image/plan actually matches. SSH user is currently `root` only.
Optional `operatorPublicKeys` is an array of canonical OpenSSH public keys,
installed only during partial-host continuation. Region, size, image, account,
domains and preparation identity are not a desired-state rebuild instruction.

Keep config and credential/key files owner-only (0600 or 0400), containing
directories 0700, without symlinks or group/world-writable ancestors. The
separate `--credential-file` overrides optional protected `providerCredential`;
neither is required for SSH continuation/check/export of an explicit target.
Provider credentials are never sent to the VPS.

Always supply the **actual user-owned** private key with `--ssh-key`. Its public
key, not a second hidden automation identity, is registered during new creation.
Its `.pub` sidecar is optional; the key is never copied into CLI configuration,
overwritten or exported in the public report. OpenSSH ed25519 and RSA >=3072-bit
keys are supported.
An existing provider key with the same public bytes is reused without modifying
or deleting it; ambiguous matches require reconciliation. Otherwise only the
supplied user key's public half is registered, never a hidden second key.

For an encrypted key, independently unlock it with your normal OpenSSH agent,
then opt in with `--use-ssh-agent`. Only that option preserves `SSH_AUTH_SOCK`;
the agent must contain the matching identity. Agent forwarding is always off,
and SSH config, password/keyboard-interactive authentication and arbitrary
forwardings are disabled. Selfrun never takes a passphrase in arguments/logs
or asks you to remove one.

Optional explicit key generation during `plan`:

```sh
selfrun seed plan --config seed-config.json --report reports/seed-report.json \
  --generate-ssh-key keys/my-seed-key
```

The existing interactive **“Protect ... with a passphrase? [Y/n]”** question is
preserved (yes by default). `ssh-keygen` handles hidden passphrase entry itself.
Existing private/public paths are never overwritten. Load a newly encrypted key
into your agent and rerun plan with `--ssh-key keys/my-seed-key --use-ssh-agent`;
generation itself grants no creation authority. Noninteractive generation needs
an explicit `--no-ssh-key-passphrase` choice; protected generation needs a terminal.
CI must supply an unencrypted protected key or explicitly arrange unattended
agent unlocking outside Selfrun. The reusable workflow does not provide an agent.

## Initial creation, and the pre-host uncertainty limit

Create a protected `reports/` directory, then review a read-only plan:

```sh
selfrun seed plan --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key --credential-file provider-token --new-seed
selfrun seed apply --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key --credential-file provider-token --new-seed \
  --approve EXACT_REVIEWED_DIGEST
```

For initial creation, config must additionally contain
`"initialCreationIntent": "one-authorized-creator-no-unresolved-create"`.
Together with `--new-seed`, this is your explicit assertion **for this dispatch**
that there is exactly one authorized creator and no unresolved prior request.
Review selection, costs/exclusions, exact signed release, account scope, SSH key,
classification and resolved resource in the plan/report. Approval binds all of
these, including initial intent and the pinned host key, but not credential
bytes or quote retrieval time. Rotated authorized credentials are allowed.

There is **no distributed exactly-once guarantee**. The supported provider create
APIs here have no relied-upon idempotency key. Labels and inventory reads are not
atomic cross-machine locks; zero inventory results do not prove a pending create
failed. Requests are dispatched once, without an automatic retry or rollback.
An existing operation SSH key also blocks initial creation: it may be evidence
of an interrupted request. **After a timeout, lost response, cancellation or
uncertain resource/key creation, do not repeat the initial-create assertion.**
Keep the same seed ID and reconcile authenticated provider console/support,
pending operations and billing, including eventual inventory visibility.
Never “fix” uncertainty by deleting a report/key or changing the seed ID.
Only after independent reconciliation can a human review a new initial attempt.
When reusing a pre-existing user key, no new operation-key object exists to help
detect uncertainty; the same one-creator and explicit reconciliation rules apply.

After an accepted create, copy the returned target/resource ID and IPv4 into
protected config:

```json
"target": {
  "serverId": "PROVIDER-RESOURCE-ID",
  "ipv4": "203.0.113.10"
}
```

The next run pins the server's first ed25519 SSH host key automatically (trust
on first use) and reports it as `verifiedHostFingerprint`. Each scripted run
starts without local state, so copy that value into optional
`target.hostFingerprint` to keep the pin; a changed key then fails closed. If
SSH is not ready yet, the run pauses with `awaiting_ssh`; rerun later. Include target
`image` from the creation report/console before initial host-only preparation
without a provider credential; authenticated inventory can otherwise resolve it.
Optional `primaryIpId` further constrains provider lookup. Never substitute
an IP or domain for resource/seed identity. Remove the initial creation intent,
omit `--new-seed`, replan, and approve **that new continuation plan**. Missing,
stale or edited reports never authorize creation.

## Machine B, continuation and observational check

On a fresh machine/runner, bring only the explicit protected config and your
separate user-held key (plus an explicitly unlocked agent if needed):

```sh
selfrun seed check --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key
selfrun seed plan --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key
selfrun seed apply --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key --approve EXACT_REVIEWED_DIGEST
```

No persistent CLI home, local journal, machine lock, original credential bytes or
backup acknowledgement is required. A provider credential is optional for an
explicit target; if supplied, authenticated read-only inventory must agree.
Zero/one/multiple matching labels resolve respectively to absent/that
resource/reconciliation, never silent replacement. Duplicate matches fail closed.

| Classification | Meaning/action |
| --- | --- |
| `new_seed` | Inventory absence plus explicit initial intent; creation still needs reviewed approval and the one-creator contract. |
| `continue_partial` | Continue this original dedicated host/preparation/installer only. Preserve installer installation/operation IDs and resource IDs. |
| `current` | Requested release already installed. No seed preparation/installer/service action; observe health and pending browser/DNS/recovery handoffs. |
| `upgrade_required` | Installed identity/release discovered first, then a different supported signed release requested. Use existing signed coordinated maintenance, not seed. |
| `reconciliation_required` | Unknown/corrupt/missing identity on an occupied host, conflicting immutable config, unknown schema, uncertain access or incomplete maintenance. Stop. |

`check` does **not** invoke `InstallAsync(statusOnly)`, installer `status`, Compose,
bootstrap, downloads/uploads, service lifecycle, token rotation, repair or unseal.
It reads protected `installation.json`, the original seed operation binding and
preparation checkpoint, and maintenance metadata. It observes Docker container
state with `ps`/`inspect` (never Compose) and verifies ordinary public HTTPS/DNS.
It takes a shared **existing** installer-lock inode where present; it never
creates a host lock or metadata, even on partial/failing hosts. Ordinary SSH/HTTP
access logging is not a forbidden mutation.

### Stock DigitalOcean agent layout

For a DigitalOcean target, seed observation and preparation accept only the
verified vendor-agent layout under `/opt/digitalocean`, not arbitrary provider
software or a populated `/opt`. Installed `do-agent` and `droplet-agent` package
status, `dpkg-query` ownership/checksum coverage and `dpkg --verify` integrity
must establish the ordinary agent files:

| Package | Admitted files under `/opt/digitalocean` |
| --- | --- |
| `do-agent` | `bin/do-agent`, `do-agent/scripts/update.sh` |
| `droplet-agent` | `bin/droplet-agent`, `droplet-agent/scripts/update.sh` |

Only their required directories are admitted, with mode 0755 for directories
and regular files. Each present agent requires its complete layout. The stock
monitoring package and shared directories can have UID 1000, group `nogroup`
(GID 65534), or root:root ownership; console-only entries require root:root.
Requiring every vendor file to be root-owned would reject the observed stock
image. Other providers do not gain this exception.

The observed monitoring package has an unrelated missing legacy Upstart
conffile, `/etc/init/do-agent.conf`. Only that specific `do-agent` missing
conffile diagnostic is allowed; it does not excuse changed or missing agent
payload, other package-verification failures, unsafe modes or unknown entries.

Seed neither runs the vendor update scripts nor changes, removes, or repairs
installed vendor files. Unknown package/layout contents, failed verification,
existing Docker workloads, conflicting operation bindings and interrupted
metadata still require reconciliation. Do not clear `/opt`, remove provider
agents, rewrite package records, or weaken permissions to make seed proceed.
The existing empty `/opt/containerd/bin` and `/opt/containerd/lib` exception
remains separate.

### Stock Vultr helper layout

Vultr's stock Ubuntu 24.04 image ships `/opt/vultr` with two helper scripts
that no package owns. For a Vultr target only, seed observation and preparation
admit that directory when it is a root-owned 0755 directory containing only
`find_candidate_nics.sh` and/or `version.sh`. Each one must be a root-owned
regular file of at most 64 KiB with no setuid/setgid/sticky bit and no group or
world write permission. Links, other entries, or the directory on another
provider still require reconciliation. Seed never runs or changes these files.

Local validation uses synthetic fixtures; #289 records independent read-only
stock DigitalOcean Ubuntu 24.04 evidence, not qualification of corrected signed
CLI/server preparation on a live host. There is no change to exact-source compatibility,
signed-release trust or immutable production/maintenance fences. The standalone
signed installer's preflight checks its installation root, tools, resources,
workloads and ports without requiring unrelated `/opt` siblings to be absent;
it needs no corresponding vendor-layout relaxation.

Host mutations use `/opt/selfrun.installation.lock`, the same persistent inode
as the signed installer/maintenance. Preparation/checkpoints use protected,
crash-safe host writes. Future schemas, occupied hosts without metadata,
interrupted checkpoint writes, active locks and pending upgrade/restore/fence
records fail closed. No second installer history is introduced.
Uploads/key additions revalidate observations while holding that lock. The
updated signed installer rejects incomplete maintenance under its own lock
before normal installation/readiness actions; this safeguard must be present in
the selected compatible release, not retrofitted by executing unsigned host code.

Without `--ssh-key`, `check` performs public HTTPS observation only, without any
provider token when a target is explicit. Protected host identity, preparation,
OpenBao and recovery custody remain unknown, so public HTTPS alone cannot claim
the entire seed is ready. A previously ready metadata phase likewise does not
prove live readiness. Unhealthy OpenBao after a reboot is unavailable, **not**
permission to unseal/reinitialize it automatically.

Different installed/requested releases do not trigger reinstall. An upgrade
needs separate explicit approval and the existing signed maintenance flow,
verified previous assets, backup inputs, compatibility and fencing/drain.
Seed does not implement upgrades, domain migrations, rollback or destructive cleanup.

## Portable report and private handoff

`--report` writes schemaVersion 1, kind `selfrun-seed-report`: a regenerable
non-secret snapshot with seed/resource IDs, target IPv4/root SSH user, pinned
host key fingerprint when SSH was reached, domains/DNS instructions, exact
requested/observed release/source, approval/plan/costs, observed progress and
health, classification/reasons/actions and known retained billable resources.
Unknown, pending, unavailable and failed remain distinct. A lost create response
can leave resource IDs unknown; the report explicitly requires console/support
reconciliation rather than claiming there are no billable resources.

The report is **not state or authority**. Existing output is replaced atomically
only when it is a protected supported seed report, never a key/journal/unrelated
file. No API credentials, private keys, setup token, OpenBao shares or recovery
secrets belong in it. Exceptions and host/provider diagnostics are suppressed.
Private files use a separate sibling directory, not the report artifact tree:

```sh
selfrun seed export --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/my-seed-key --recovery-dir private-recovery --setup-token
```

Export reads the existing protected installer outputs without generating or
rotating anything. Omit `--setup-token` unless needed. It preserves conflicting
existing files instead of overwriting them and requires original installed
identity/release. Independently encrypt/back up and verify recovery shares,
root-token/CA-key material and any backup-encryption key. Enter any setup token
manually at verified HTTPS `/setup`, never in a URL or report. Exports are not
uploaded by the seed workflow. Missing recovery custody cannot be inferred as
successful from a ready server.

Stateless exits match the reusable workflow: **0** successful plan/export or
fully observed ready host; **10** handoff pending; **11** upgrade required;
**12** reconciliation required; **2** malformed invocation before a report can be
established. Check/apply never turn stale success into live ready.
An interrupted export may resume into the same protected directory from a
fresh machine: existing original bytes are compared, never replaced.
The workflow reference accepts the same flat schema and
`--config/--report/--ssh-key/--credential-file/--new-seed/--approve` arguments.
Its config secret must include the explicit `providerAccount` described above
and initialCreationIntent only for a reconciled initial attempt; no wrapper
code change or workflow dependency is required.

## Lost access and independent recovery

- **Hetzner:** use the authenticated Cloud Console console/rescue options,
  verify the project/server ID, and install your replacement authorized public
  key through supported rescue/recovery procedures.
- **DigitalOcean:** use its authenticated Recovery Console/recovery ISO or root
  password reset as appropriate for the droplet.
- **Vultr:** use authenticated View Console/recovery ISO/root-password recovery
  options supported by that instance/OS.

Follow current provider documentation; availability varies by account/image.
Preparation disables password SSH. A provider root-password reset **may not
enable password SSH**: use console/rescue to restore `authorized_keys`, rather
than weakening SSH blindly. Recovering root access does not establish host
identity: reverify resource IDs after a rebuild or change. Never auto-replace a
trust pin or rebuild because access failed.
Root does not recover lost encrypted-backup keys or OpenBao recovery shares.
Rebooted sealed OpenBao may need the operator's independent shares/unseal flow;
missing shares are not solved by reset, reinitialization, escrow or key rotation.

## Legacy transition and validation

The original `seed --provider ...`, `status OP`, `resume OP`, `export OP`,
`cleanup OP` and optional registration interfaces remain for existing callers.
Their user-owned keys/journals are preserved, not silently imported, deleted or
converted. For stateless access, explicitly select a user-held key already
authorized on that host and original seed/resource identity and independent pin.
No automatic secret discovery/copy from legacy CLI directories occurs.
The stateless path has no destructive cleanup command.

Run the [protected-worktree seed tests](seed.md#local-seed-tests); the seed-filtered
.NET suite also runs the Python observational inspector fixture tests on Unix.
These tests use synthetic providers/hosts and do not qualify real provisioning.
