# Test tiers and local end-to-end tests

Selfrun changes are checked in three tiers. The local end-to-end tier
(local-e2e) runs on the [local VPS simulator](specs/local-vps-simulator.md).
It uses an emulated Hetzner API and disposable local Ubuntu VMs, so it needs no
provider account. It is still in development under
[#467](https://github.com/muniperez/selfrun/issues/467). Until its scenarios
are implemented and their reliability and runtime are measured, it is
not a required check. A local-e2e pass is never provider qualification.

## Choose a tier

| Tier | What it runs | When to use it |
| --- | --- | --- |
| Unit and contract | `dotnet test`, dashboard tests and the simulator's Python tests. See [Develop from source](../README.md#develop-from-source) and [simulator tests](#simulator-tests). | Every change. |
| local-e2e | Selfrun's real seed, installer, worker and deploy paths against the emulator and local Lima VMs. Only the scenarios marked available below run today. | Orchestration scenarios listed as available below. Prefer it to a live VPS for those scenarios. |
| Live provider | A real provider account, public DNS, real certificates and a real VPS. This includes the staging deployment in the [independent validation](../AGENTS.md#independent-validation-and-final-merge) step. | Only the cases listed under [Live provider required](#live-provider-required). |

### local-e2e scenarios

| Scenario | Status |
| --- | --- |
| Fresh VM lifecycle: raw cloud-init user data, first boot, reboot, stop/start, authenticated SSH, run isolation and cleanup | Available as an opt-in smoke ([LIMA.md](../tools/vps-sim/LIMA.md#smoke-and-cleanup)). |
| Test DNS and Pebble ACME on the run network | Available as an opt-in check ([dns-acme](../tools/vps-sim/dns-acme/README.md#harness-seam-on-the-lima-network)). Application-proxy certificates are not implemented. |
| Seed an exact local source revision and deploy an ARM64 sample | Pending, [#474](https://github.com/muniperez/selfrun/issues/474). |
| Rollback, migration, upgrade, backup and restore | Pending, [#474](https://github.com/muniperez/selfrun/issues/474). The local-source maintenance path from [#483](https://github.com/muniperez/selfrun/issues/483) has not been run on a VM. |
| Sleep/wake with snapshots and retained IPs | Pending, [#475](https://github.com/muniperez/selfrun/issues/475). The emulator returns 501 for snapshots, power actions and retained IPs. |

The harness's `vps-sim run smoke` scenario runner is not implemented yet. It
exits with code 3 and names the issues it depends on.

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
- **x86-64 behavior.** The Mac simulator runs only ARM64 guests.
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

Full `up`, `run smoke`, `shell` and `proxy` are pending. They exit with code 3
and name the issues they depend on: the runner VM ([#487](https://github.com/muniperez/selfrun/issues/487)),
a simulator-enabled runner CLI ([#468](https://github.com/muniperez/selfrun/issues/468)),
the scenario runner ([#472](https://github.com/muniperez/selfrun/issues/472))
and the scenarios ([#474](https://github.com/muniperez/selfrun/issues/474)).
Until then, run these opt-in VM checks. They create disposable synthetic VMs
and can download the pinned Ubuntu image:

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
create has a known outcome. Teardown cannot yet protect a VM create that timed
out. See [LIMA.md](../tools/vps-sim/LIMA.md#smoke-and-cleanup). Never delete
another run's home, prune Docker or Lima state, or kill processes by name.

The Docker DNS/ACME fixture has its own teardown:
`python3 -B tools/vps-sim/dns-acme/fixture.py down --state .local/artifacts/vps-sim/dns-acme/RUN`.

### Simulator tests

```sh
python3 -B -m unittest discover -s tools/vps-sim/tests -p 'test_*.py'
python3 -B -m unittest discover -s tools/vps-sim/harness/tests -t tools/vps-sim/harness/tests
python3 -B -m unittest discover -s tools/vps-sim/dns-acme -p 'test_*.py'
```

These create no VMs. The .NET emulator contract tests are in the
[simulator README](../tools/vps-sim/README.md#tests).

## Windows, WSL2 and Linux

Windows 11 with WSL2 is **not yet validated**. Its nested-KVM validation is
tracked in [#473](https://github.com/muniperez/selfrun/issues/473), and the
Linux QEMU/KVM driver for WSL2 and CI is tracked in
[#478](https://github.com/muniperez/selfrun/issues/478). Do not infer
Windows, Linux or CI support from macOS results. Use the live provider tier
for those hosts until they are validated.
