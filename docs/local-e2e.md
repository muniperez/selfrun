# Test tiers and local end-to-end tests

Selfrun changes are checked in three tiers. The local end-to-end tier
(local-e2e) runs on the [local VPS simulator](specs/local-vps-simulator.md).
It uses an emulated Hetzner API and disposable local Ubuntu VMs, so it needs no
provider account. It is still in development under
[#467](https://github.com/muniperez/selfrun/issues/467). Experimental product
scenarios are implemented but their reliability is not established;
local-e2e is not a required check. A local-e2e pass is never provider
qualification.

## Choose a tier

| Tier | What it runs | When to use it |
| --- | --- | --- |
| Unit and contract | `dotnet test`, dashboard tests and the simulator's Python tests. See [Develop from source](../README.md#develop-from-source) and [simulator tests](#simulator-tests). | Every change. |
| local-e2e | Selfrun's real seed, installer, worker and deploy paths against the emulator and local Lima VMs. | Prefer it to a live VPS for verified scenarios below; experimental scenarios are not required checks. |
| Live provider | A real provider account, public DNS, real certificates and a real VPS. This includes the staging deployment in the [independent validation](../AGENTS.md#independent-validation-and-final-merge) step. | Only the cases listed under [Live provider required](#live-provider-required). |

### local-e2e scenarios

| Scenario | Status |
| --- | --- |
| Fresh VM lifecycle: raw cloud-init user data, first boot, reboot, stop/start, authenticated SSH, run isolation and cleanup | Available as an opt-in smoke ([LIMA.md](../tools/vps-sim/LIMA.md#smoke-and-cleanup)). |
| Test DNS and Pebble ACME on the run network | Available as an opt-in check ([dns-acme](../tools/vps-sim/dns-acme/README.md#harness-seam-on-the-lima-network)). Experimental application-proxy test ACME passed in the combined runs below. |
| Seed an exact local source revision and deploy a sample (ARM64 on Mac, x86-64 on Linux KVM) | Experimental `seed-deploy`, [#474](https://github.com/muniperez/selfrun/issues/474); its steps passed in the combined runs below, not yet established as reliable. |
| Relay deploy against MinIO, direct redeploy and image-digest comparison | Experimental `image-relay`; MinIO and its synthetic TLS identity run only inside the disposable simulator target. Requires Docker/Buildx in the runner guest and pulls the architecture-specific digest-pinned MinIO mirror image. This does not qualify R2 or a provider. |
| Redeploy and manual redispatch | Experimental `sleep-wake-lifecycle` passed these steps in the combined runs below ([#536](https://github.com/muniperez/selfrun/issues/536)); this is not automatic rollback. Standalone `redeploy-rollback` has not been live-validated. |
| Migration, upgrade, backup and restore | Backup and restore: experimental `backup-restore` passed one live Mac run (`daef53` at `9837ba3`) with the [#546](https://github.com/muniperez/selfrun/issues/546) guest-operation guard and the [#547](https://github.com/muniperez/selfrun/issues/547) supervised emulator driving Lima. Upgrade and rollback: experimental `upgrade-rollback` passed one live Mac run (`b16493`, 506.9s). It upgraded `7d96888` to candidate `ed0347c` through local-source `maintenance upgrade`. It then rolled back with the previous release's restore of the pre-upgrade backup and `restore-confirm` ([#540](https://github.com/muniperez/selfrun/issues/540), [scenarios](../tools/vps-sim/scenarios/README.md#upgrade-rollback)). |
| Sleep/wake with snapshots and retained IPs | Experimental `sleep-wake`, [#475](https://github.com/muniperez/selfrun/issues/475); its steps passed in the combined runs below. The emulator implements the needed subset of snapshots, power actions and retained IPv4; other operations remain unsupported ([API details](../tools/vps-sim/README.md#supported-api)). |
| CLI instance upgrade and recovery | Experimental `cli-upgrade-rollback` ([#573](https://github.com/muniperez/selfrun/issues/573)); all 32 steps passed in Mac run `192dd6` (458.5s), upgrading `d5deffb` to `1be4f27` through the candidate CLI over pinned SSH with no prior target preparation for the upgrade. Restore, marker records, a refused fenced write, exact revisions, the deployed app's unchanged durable value, reopened writes and teardown passed. Not provider or staging qualification. |

Live Mac `sleep-wake-lifecycle` runs passed at these exact source revisions:

- `13314d`: `e582e6601d515a268e455c90e521461eb39e90ca`, 543.9 seconds.
- `d19b4e`: `954c5f5619d7134cc0e095da3099a80bf1315258`, 488.0 seconds;
  includes the guest mutation guard ([#544](https://github.com/muniperez/selfrun/issues/544))
  and worker recovery ([#545](https://github.com/muniperez/selfrun/issues/545)).

Both used three VMs, normal TLS and strict SSH. Seed/deploy, snapshot sleep,
the same retained IPv4 on wake, persisted data, a second deployment and manual
redispatch of the first version with data passed; manifest-owned resources
were cleaned up. These Mac passes do not establish broad reliability or
qualify a provider. In `d19b4e`, the runner's empty run-private Lima cache
caused a fresh download of the pinned approximately 617 MB image before
conversion. Runs now share a digest-verified image cache; see
[#549](https://github.com/muniperez/selfrun/issues/549) and
[Base image cache](../tools/vps-sim/LIMA.md#base-image-cache). See
[#474](https://github.com/muniperez/selfrun/issues/474) and
[#475](https://github.com/muniperez/selfrun/issues/475) for sanitized evidence.

### Live provider required

Use a real provider and VPS for:

- **Provider qualification.** Promoting a provider, region, server type or
  image follows the [live qualification checklist](provider-expansion.md#3-live-qualification-checklist-merge--promotion-prerequisites).
- **Real provider API and cloud-init behavior.** This includes API
  semantics the emulator does not implement and image defaults.
- **Real networking.** This includes public IPv4 and IPv6, provider default
  networking, firewalls, private networks, primary and retained IPs, volumes
  and snapshots.
- **Real DNS and ACME.** This includes public records, Let's Encrypt
  issuance, custom domains and application-proxy certificates.
- **Billing.** This includes pricing, quotas, quotes and resource cost.
- **Signed releases.** This includes the signed installer, release
  verification and release qualification. Simulator options are refused on
  signed paths.
- **x86-64 behavior on a real provider.** The Mac simulator runs only ARM64 guests. The Linux
  CI tier runs x86-64 guests only against the emulator.
- **Staging validation.** The validator deploys the final revision to staging,
  as described in [AGENTS.md](../AGENTS.md#independent-validation-and-final-merge).
- **Pending local-e2e scenarios.** Use a live VPS for a scenario above only
  while it is pending and the work requires it. State that local-e2e was not
  available.

### Evidence

Record sanitized evidence on the GitHub issue. Never include credentials,
private keys, tokens, cloud-init bodies or request headers. Keep logs and
reports under the git-ignored `.local/artifacts/` directory.

- **Unit and contract.** Record the commit SHA, the commands run and the
  pass/fail counts.
- **local-e2e.** Record the commit SHA and `git status --short`. Record the
  host OS and architecture, the Lima version and the cloud image SHA-256.
  Include the `vps-sim doctor` result and the run ID. Record whether the
  image was fresh or cached, and the guest architecture. Record each
  scenario step's result and timing, and any unsupported or unverified
  behavior. Record the teardown result. Label the result "local-e2e, not
  provider qualification".
- **Live provider.** Record the commit SHA and the provider, region, server
  type and architecture. Record the signed release version or the
  local-source archive SHA-256. Record the image IDs and revision labels and
  the flows exercised with their results. Record that every created resource
  (server, IP, volume, DNS record) was deleted, or which ones were retained
  and why. Record any observed charges and blockers.

## Mac quickstart

The following has been verified on Apple Silicon macOS 27.0.1 with stock
Lima 2.3.0. The harness commands below were checked against the current
source.

### Prerequisites

- An Apple Silicon Mac on macOS 13 or later with `kern.hv_support=1`. Lima
  uses Apple Virtualization (`vz`).
- Stock [Lima](https://lima-vm.io/) 2.x. Doctor warns for any version other
  than 2.3.0. The Lima VM driver requires exactly 2.3.0.
- Python 3.10 or later with `hashlib.file_digest` for the local-source
  packager, for example Homebrew `python3.13`. The harness itself runs on the
  system `python3` (3.9). Doctor finds a qualifying interpreter on its own.
- Homebrew OpenSSL 3 (`brew install openssl@3`). The system `/usr/bin/openssl`
  is LibreSSL and breaks installer tests. The harness prepends
  `/opt/homebrew/opt/openssl@3/bin` to `PATH` only for processes it spawns.
- `age` and `age-keygen` for the maintenance tests in
  `scripts/self-hosting/test_server_maintenance.py`. Doctor does not check
  them.
- Docker with a reachable `linux/arm64` daemon, Git, and the macOS `ssh`,
  `ssh-keygen`, `bsdtar`, `hdiutil` and `sysctl` tools.
- At least 16 GiB of RAM. Doctor warns below 6 GiB free.
- Disk space on the checkout's data volume. Doctor fails below 20 GiB free.
  It warns below 30 GiB, or below the API's registry rule of
  max(10 GiB, 15% of the volume). When the registry rule fails, use
  `up --registry-disk-gib 20` for a run-scoped sparse disk image. Each Lima
  VM creation needs its disk size plus 5 GiB free. The emulator's 40-GiB
  `cax11` fixture therefore needs 45 GiB.

### Short checkout path

macOS limits Unix socket paths to 104 bytes. Lima's reserved SSH socket is the
longest path, so `<checkout>/.local/artifacts` must be at most **69 bytes**.
Check it with:

```sh
printf '%s' "$PWD/.local/artifacts" | wc -c
```

Worktrees under `.local/artifacts/worktrees/` are too long. From a worktree,
pass the short main checkout with `--checkout PATH` (or `VPS_SIM_CHECKOUT`).
The smoke scripts take it as `--owner` or `--checkout`. Its `.local/artifacts/`
must be git-ignored. See the [socket path budget](../tools/vps-sim/harness/README.md#socket-path-budget).

### Run

```sh
tools/vps-sim/vps-sim --checkout "$MAIN" doctor          # exit 1 on a failed check
tools/vps-sim/vps-sim --checkout "$MAIN" up --isolation-only
tools/vps-sim/vps-sim --checkout "$MAIN" list
tools/vps-sim/vps-sim --checkout "$MAIN" down --run-id ID --purge
```

`MAIN` is the absolute path of the short main checkout. `doctor --json` prints
the same result as JSON. `up --isolation-only` creates only the run directory,
its private `LIMA_HOME` and its manifest, and prints the run ID.

Full `up` starts a foreground runner and test DNS/ACME; it requires
`--runner-cli` with a Linux ARM64 simulator-enabled CLI. `run seed-deploy`,
`run image-relay` and `run sleep-wake` create their own runs and build or accept
a runner CLI: see the [scenario instructions](../tools/vps-sim/scenarios/README.md).
`image-relay` enables the existing relay Compose overlay with run-scoped
synthetic credentials, creates a TLS-enabled MinIO store on the simulator
target, and performs local `relay` and `direct` deployments of the same app.
It checks matching image digests and an empty bucket after import. It is an
opt-in, experimental local-e2e scenario and does not qualify Cloudflare R2, a
provider or staging.
These are experimental, resource-intensive VM runs, not established reliable
checks.
`run smoke` (which requires `--run-id`), `shell` and `proxy` remain
unimplemented and exit 3 when their prerequisites are present.

These opt-in VM checks create disposable synthetic VMs and can download the
pinned Ubuntu image:

```sh
python3 -B tools/vps-sim/lima_smoke.py --owner "$MAIN" --run --harness
python3 -B tools/vps-sim/dns-acme/lima_check.py --checkout "$MAIN" --run
```

See [LIMA.md](../tools/vps-sim/LIMA.md#smoke-and-cleanup) for the other smoke
scenarios.

### Clean up

`vps-sim down --run-id ID` removes only resources recorded in that run's
manifest: processes, Lima instances and networks, disk images, then the run's
`LIMA_HOME`. It keeps the run's output unless you pass `--purge`. If a
deletion fails or an identity does not match, it leaves the rest in place and
exits with code 4. Fix the cause and run `down` again.

Before running `down`, make sure the run's processes have exited and every VM
create has a known outcome. The driver journals mutations and teardown refuses
in-flight or unresolved operations and uncertain prior deletions. A timeout
does not prove absence; there is no automatic reconciliation. Retain the exact
home, manifest and ownership metadata until the operation and its descendants
are verified and the outcome is known. See
[LIMA.md](../tools/vps-sim/LIMA.md#smoke-and-cleanup). Never delete another
run's home, prune Docker or Lima state, or kill processes by name.

The pinned base image is cached once per owner checkout in the git-ignored
`.local/artifacts/vps-sim-cache/` and verified by SHA-256 on every use.
`down` never removes it. Use `vps-sim --checkout OWNER cache status` to list it
and `vps-sim --checkout OWNER cache prune` to delete the cached images.

The Docker DNS/ACME fixture has its own teardown:
`python3 -B tools/vps-sim/dns-acme/fixture.py down --state .local/artifacts/vps-sim/dns-acme/RUN`.

### Simulator tests

```sh
python3 -B -m unittest discover -s tools/vps-sim/tests -p 'test_*.py'
python3 -B -m unittest discover -s tools/vps-sim/harness/tests -t tools/vps-sim/harness/tests
python3 -B -m unittest discover -s tools/vps-sim/dns-acme -p 'test_*.py'
python3 -B -m unittest discover -s tools/vps-sim/scenarios/tests -t tools/vps-sim
```

These create no VMs. The .NET emulator contract tests are in the
[simulator README](../tools/vps-sim/README.md#tests).

## Linux and GitHub-hosted KVM runners

[`vps-sim-e2e.yml`](../.github/workflows/vps-sim-e2e.yml) runs a real scenario
on a GitHub-hosted `ubuntu-24.04` x86_64 runner. It runs on pull requests
that change `tools/vps-sim/**` or the workflow, and through `workflow_dispatch`
with a choice of scenario. Pull requests run `sleep-wake-lifecycle`, which
includes every `seed-deploy` step. It is not a required check, uses no
provider secrets and has a 60-minute timeout. The job:

- Enables `/dev/kvm` with a udev rule and fails unless the KVM API answers.
- Installs QEMU, `xorriso` and `bsdtar`, and the pinned, checksum-verified
  Lima 2.3.0.
- Runs `vps-sim doctor` and the scenario with `--min-ram-gib 15`. Hosted
  runners report about 15.6 GiB.
- Records the QEMU `-machine` options, which must show `accel=kvm`.
- Always tears down and fails if Lima or QEMU processes remain.
- Uploads only the scenario JSON reports, harness logs, doctor output and
  accelerator samples.

Each run downloads the digest-pinned image into its own Lima cache; no cache
is shared between runs. See [LIMA.md](../tools/vps-sim/LIMA.md#linux-x86_64-with-kvm-ci)
for the Linux driver. A Linux x86_64 workstation with the same tools and
read/write `/dev/kvm` uses the same commands as the Mac quickstart. Hosted
`ubuntu-24.04-arm` runners expose no `/dev/kvm` and are unsupported. A CI
pass is local-e2e evidence, not provider qualification.

## Windows and WSL2

Windows 11 with WSL2 on Ryzen is **not yet validated**. Its nested-KVM
validation is tracked in [#473](https://github.com/muniperez/selfrun/issues/473),
and the WSL2 part of the Linux QEMU/KVM driver in
[#478](https://github.com/muniperez/selfrun/issues/478). Do not infer WSL2
support from the Linux CI tier.
