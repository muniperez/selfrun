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

## Safety and fidelity

- Simulator provider credentials are synthetic. Test-only provider endpoint
  and ACME settings must not be accepted by ordinary signed release paths.
  Preserve TLS verification and SSH host-key enrollment; never replace them
  with verification bypasses.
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

## Test tiers

Local end-to-end tests cover feasible seed, deploy, rollback, migration,
backup/restore, upgrade, and sleep/wake orchestration scenarios using locally
built candidates. Live-provider tests remain necessary for real API and
cloud-init behavior, provider-specific network, volume, snapshot and IP
semantics, public DNS and certificates, billing, and release qualification.
Local tests become a required default only after their reliability and runtime
have been established.

## Acceptance

On the Mac, a developer can start an isolated harness, seed an exact local
source revision, deploy an ARM64-compatible sample, exercise the supported
recovery flows, and remove all resources owned by the run. Tests report the
source revision, image architecture, scenario results, timing, and any
unsupported or unverified behavior. Windows and CI acceptance are tracked
separately and must not be inferred from macOS results.
