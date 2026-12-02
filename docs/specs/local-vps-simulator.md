# Local VPS simulator

Tracking issue: [#467](https://github.com/muniperez/selfrun/issues/467).

## Outcome

Run Selfrun end-to-end scenarios on disposable local Ubuntu VMs without a
provider account. The first target is Apple Silicon macOS; Windows 11 on AMD
Ryzen through WSL2 and Linux/KVM CI are subsequent targets. The first emulated
provider is Hetzner.

The simulator exercises Selfrun's real seed, provider client, SSH enrollment,
installer, worker, and application deployment paths. It does not qualify a
provider or prove that a real provider implements the simulated behavior.

## Design

- A local Hetzner API emulator provides only the API behavior needed by the
  selected scenarios and delegates VM operations to a replaceable driver.
  Unsupported operations fail explicitly.
- The macOS driver uses Lima with Apple Virtualization and an Ubuntu 24.04
  ARM64 cloud image. Each run owns its VMs, network state, disks, processes,
  configuration, and artifacts. Teardown must not touch resources belonging to
  another run or user.
- A runner VM shares the VM network and runs the Linux CLI and test driver.
  Local DNS and a private ACME authority provide test hostnames and HTTPS.
  Components must be placed or forwarded according to verified network
  reachability, including the ACME server's connection to each challenge.
- Normal runs may use a cached, preconfigured image; a fresh-image mode must
  remain available to exercise bootstrap. Record which mode was used.
- Simulator resources, test logs, and reports live under the ignored
  `.local/artifacts/` directory. Credentials and cloud-init enrollment
  material must not appear in reports or logs.

### macOS implementation constraints

- Stock Lima 2.3.0 checks macOS Unix-socket path lengths, including a
  reserved SSH path. At the tested checkout location, a short isolated
  `LIMA_HOME` and a short named `user-v2` network worked; the default network
  name still exceeded the limit. Preflight all relevant paths in bytes.
- The host cannot assume it can route directly to `user-v2` guest addresses.
  A runner on the guest network and explicit forwards can bridge the required
  paths. A host service bound to loopback is still reachable from `user-v2`
  guests, so loopback binding alone is not an authentication boundary.
- A provider's raw cloud-init data and first-boot behavior must be exercised
  directly; Lima boot provisioning is not evidence that arbitrary provider
  user data works. SSH host-key verification needs a trusted enrollment path,
  not an unauthenticated key scan. Cloned disks can retain SSH host keys.
- Lima's VZ disk attachment did not expose a stable serial in the Mac spike,
  and its native snapshot operation was unimplemented. Do not identify disks
  by attachment order or claim snapshot support without a verified strategy.
  Root snapshots and persistent volumes have separate lifecycles.
- The shared installer rejects private addresses and the packaged API and
  worker do not automatically receive an emulator endpoint. Any simulator
  paths must be explicit, local-test-only and bound to the reviewed target.
  Preserve the public-address rules and integrity checks for signed installs.
- Test DNS must provide exact answers in each participating resolver
  namespace. The issuing CA may differ from the ACME directory's transport CA.
  Supply the required trust only to disposable clients and guests, preserve
  public and OpenBao trust, and handle issuance for both the control plane and
  separately generated application proxies.

## Safety and fidelity

- Simulator provider credentials are synthetic. Test-only provider endpoint
  and ACME settings must not be accepted by ordinary signed release paths.
  Preserve TLS verification and SSH host-key enrollment; never replace them
  with verification bypasses.
- The packaged API and worker reach the emulator only through the explicit
  local-source `--test-hetzner-api` option. It accepts plain HTTP solely to a
  hash-bound private IPv4 endpoint with the synthetic credential. See
  [simulator-only Hetzner emulator routing](../stateless-seed.md#simulator-only-hetzner-emulator-routing).
- A local CA is trusted only by disposable test clients and VMs, not the
  host's global trust store. Test DNS must not change host-wide DNS settings
  or public records.
- Cloud-init data, SSH keys, server identities, actions, snapshots, retained
  addresses, and storage must behave sufficiently like the real provider for
  each scenario being asserted. Record and fail on unsupported semantics
  rather than silently reporting success.
- ARM64 support is specific to the images under test; arbitrary user-supplied
  images may require a different architecture. Do not silently use emulation
  or claim that all applications run on ARM64.
- The private-IPv4 local-source DNS policy is reachable only through
  `local_source.py install --vps-simulator-ipv4`. A simulator-enabled
  `selfrun seed --local-source` passes that flag only when the address equals
  the one the simulator provider reports for the provider-created target. The
  address is bound into the approval with the reviewed source. See
  [simulator-only seed options](../stateless-seed.md#simulator-only-seed-options).
  Ordinary local-source runs without the flag and signed installers still
  reject private addresses. `local_source.py maintenance` may restate the
  flag only for an installed simulator target (`testHetzner`) and only as its
  sole `--public-address`. Upgrade readiness needs it.

### Local-source maintenance

Issue [#483](https://github.com/muniperez/selfrun/issues/483) adds an explicit
`local_source.py maintenance` path. It lets locally built candidates exercise
the real coordinated backup, verify, restore, upgrade and rollback logic in
`server_maintenance.py`. Its trust boundary is:

- Signed and local-source artifacts carry distinct authority.
  `artifactTrust` and `sourceArchiveSha256` appear only on local-source
  manifests, bundles and installations. The stock installer, reached through
  `install-server.sh`, refuses any installation, selected release or backup
  that carries them. It cannot select local-source mode.
- The installer binds persisted authority to the selected manifest. Upgrades
  refuse cross-authority transitions and keep the previous authority for
  rollback. Restores require the backup's exact source authority.
- Every hash is operator-stated and is never read from an archive and trusted.
  The candidate is extracted only after its SHA256 matches, from a root-owned
  content-addressed path. An upgrade restates the installed hash, which must
  match persisted state and the previous bundle. Assets are re-derived from
  pinned source and image IDs.
- Local-source versions use `X.Y.Z-local.N`. An upgrade requires a strictly
  newer version from a different archive.

Remaining gaps:

- Signed releases published before this change lack the refusal.
- Backup/restore and upgrade/rollback have run on Lima VMs (`vps-sim run
  backup-restore` and `upgrade-rollback`). Other operations have unit and
  fake-runtime coverage only.
- CLI orchestration is not implemented.
- Rollback guidance after a migration failure still describes a signed previous
  release. The local-source equivalent is a restore with the previous reviewed
  source.

## Test tiers

Local end-to-end tests cover feasible seed, deploy, rollback, migration,
backup/restore, upgrade, and sleep/wake orchestration scenarios using locally
built candidates. Live-provider tests remain necessary for real API and
cloud-init behavior, provider-specific network, volume, snapshot and IP
semantics, public DNS and certificates, billing, and release qualification.
Local tests become a required default only after their reliability and runtime
have been established.
The current policy, scenario status, required evidence and Mac quickstart are
in [Test tiers and local end-to-end tests](../local-e2e.md).

## Acceptance

On the Mac, a developer can start an isolated harness, seed an exact local
source revision, deploy an ARM64-compatible sample, exercise the supported
recovery flows, and remove all resources owned by the run. Tests report the
source revision, image architecture, scenario results, timing, and any
unsupported or unverified behavior. Windows and CI acceptance are tracked
separately and must not be inferred from macOS results.
