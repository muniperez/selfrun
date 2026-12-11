# Experimental Mac Lima driver

This synthetic-only foundation for [#487](https://github.com/muniperez/selfrun/issues/487)
is not a provider qualification or a Selfrun seed/deploy test. It implements
the `driver.py` create/inspect/delete contract for fresh Ubuntu 24.04 ARM64
VMs. The standalone Hetzner CLI still uses the fake driver.

## Requirements and bounds

- Apple Silicon macOS 13+ with `kern.hv_support=1`, Python 3.9+, Git,
  unmodified Lima 2.3.0, and the macOS `ssh`, `bsdtar`, `hdiutil`, and
  `sysctl` tools. The smoke also uses `ssh-keygen`.
  The driver checks the Lima version, not the executable's provenance: verify
  the installed executable separately.
- A pinned `ubuntu-24.04-server-cloudimg-arm64.img` from Ubuntu, SHA-256
  `50e24e1fb79e89116e939d90aa7738f7af48c442fa1bc2510131e0b39c50348e`.
  It is downloaded once over normal TLS into the owner's shared, git-ignored
  `.local/artifacts/vps-sim-cache/` and copied into each run's private
  `LIMA_HOME/_images/`. The SHA-256 is checked on download, on every reuse and
  by Lima. Mismatched or partial entries are discarded and fetched again; see
  [Base image cache](#base-image-cache).
- The **main owning checkout**, with an existing git-ignored
  `.local/artifacts/`. A unique one-character `LIMA_HOME` is created directly
  beneath it. The network name is one character and instances are five bytes;
  the expected instance/network sockets and Lima's reserved SSH socket are
  checked against the 104-byte macOS limit. A deep worktree path is normally
  too long.
- At most four VMs per run, each with 1–4 CPUs, 2–8 GiB RAM and an 8–40 GiB
  root disk. Before each creation the driver requires free space of at least
  the requested disk size plus 5 GiB. The emulator's `cax11` fixture requests
  40 GiB, so it needs at least 45 GiB free even if a smaller smoke VM fits.
  No shared Docker state is pruned.

The driver uses `vz` and a run-owned named `user-v2` network, with no host mounts,
host-wide configuration, host sudo, host SSH-key loading, or agent forwarding.
It obtains the actual address from the guest rather than synthesizing one,
and rejects ambiguous or duplicate active addresses. The Mac cannot assume
direct routing to that address.

### Linux x86_64 with KVM (CI)

`host_platform.py` selects the guest from the host. macOS arm64 keeps `vz`,
ARM64 guests and `cax11`. Linux x86_64 uses Lima `qemu` and Ubuntu 24.04
amd64 guests. The pinned `ubuntu-24.04-server-cloudimg-amd64.img` has SHA-256
`04e8f2461a16a44e78a370284471f29616cdd9baf1893df25807b71f985b6c94`.
It uses the catalog's `cx23`, a `linux-x64` CLI and `linux/amd64` app builds.
Other hosts fail with an explicit unsupported-platform error.

- Hardware KVM is required. `/dev/kvm` must be readable and writable by the
  user, with `KVM_GET_API_VERSION` 12. After boot, the driver requires every
  QEMU `-machine` option to include `accel=kvm`. TCG emulation is refused.
- The host needs `/usr/bin` `ssh`, `bsdtar`, `xorriso`, `qemu-img` and
  `qemu-system-x86_64`. The cidata ISO is built with `xorriso`. Snapshots are
  `qemu-img convert -U` qcow2 copies.
- The run uses the same `user-v2` network. The host still has no direct route
  to guests.
- `--registry-disk-gib` and other `hdiutil` disk images remain macOS-only and
  fail explicitly.

Lima derives the user-v2 NIC MAC from the instance name and ignores
`macAddress` there; the network's persisted DHCP leases follow that MAC. A
retained Primary IP is therefore recreated by reusing the original instance
name, and the driver fails the create (`address_unavailable`) if the guest
does not come back on the same address. Power cycles keep the address.

## Bootstrap and trust

Stock Lima has no raw `userData` template field. This version-specific adapter
intercepts Lima's SSH version probe after it generates the NoCloud ISO but
before the VM starts, replaces the ISO's user-data with the exact supplied
bytes, and writes stable instance metadata and the provider public keys. It
supports empty data, raw `#!` scripts, and `#cloud-config`, up to 32 KiB;
other formats fail explicitly. A private vendor-data boothook creates the
reserved `simops` service user, supplies Lima's run-local SSH key, and runs
Lima's boot script. Payloads must not depend on controlling that reserved
user or the `/var/lib/selfrun-vps-sim` path. Cloud-init errors fail creation.

Each VM receives a random secret via its private seed. An early guest helper
uses it to HMAC the actual Ed25519 host public key and the run/instance IDs
to a short-lived host-loopback listener. The host checks the proof and Lima's
tentative pin before any driver SSH. Lima's host-agent SSH is also routed
through a private wrapper that forces the authenticated pin and strict host
verification. This does not rely on an unauthenticated key scan alone.

User-data runs after that early enrollment and may replace the host key, as
Selfrun's wake cloud-init does when it restores a snapshot (#544). On every
boot the guest therefore reports its key again after `cloud-final`, with an
HMAC that also binds this start's listener port. Only that proof, after this
create's authenticated enrollment, can move both pins. Each start keeps the
listener open until the report arrives. A missing report after 10 minutes, or
an unverifiable pin, is an unresolved outcome: the guest may still be running
user-data, so the VM is kept in its `starting` or `powering` phase. Until an
operator verifies the guest has settled, harness teardown, driver `delete`
and `close`, power and snapshot actions, and emulator `DELETE` all refuse any VM in `starting`,
`powering` or `stopping`. Only the driver's own cleanup of a definite create
failure may remove such a VM.

Only trusted synthetic guest data and keys are allowed. A guest with root
access can read its seed secret; same-user host access and malicious guest
root are not defended against. This proves neither Selfrun's separate SSH
enrollment nor trust for real provider data. Lima and cloud-init can record
guest output in serial/cloud-init logs: synthetic payloads must not print keys,
user-data, tokens, or other sensitive material. Private seed material and
disks stay under the private ignored run home until scoped teardown.

## Smoke and cleanup

From this checkout, supply the absolute path of the **main** checkout:

```sh
python3 -B tools/vps-sim/lima_smoke.py --owner /absolute/path/to/minicloud --run --harness
python3 -B tools/vps-sim/lima_smoke.py --owner /absolute/path/to/minicloud --run --harness --scenario isolation
python3 -B tools/vps-sim/lima_smoke.py --owner /absolute/path/to/minicloud --run --harness --scenario peer
# Optional 40-GiB catalog VM through the real loopback emulator API:
python3 -B tools/vps-sim/lima_smoke.py --owner /absolute/path/to/minicloud --run --harness --emulator --scenario cloud-config
# Optional cloud-config root-login override check:
python3 -B tools/vps-sim/lima_smoke.py --owner /absolute/path/to/minicloud --run --harness --scenario root-disabled
```

The first command sequentially checks synthetic script and cloud-config
first-boot behavior, a guest reboot, a graceful Lima stop/start, raw-data
hashes, SSH positive/negative checks, actual addresses and cleanup. The
second holds two runs concurrently, tests the SSH wrapper against the other
guest, then removes the first run and verifies the second survives. These
checks are opt-in, can download images, and print only sanitized results. Omit
`--harness` to use the standalone owner directly. `--scenario script` or
`--scenario cloud-config` selects one case. `--emulator` uses the loopback
HTTP API and its actual `cax11` catalog resources instead of the smaller
direct-contract smoke VM; it requires `--harness`. The `root-disabled` case
checks that user cloud-config can restrict root login while the provider key
still authenticates the default Ubuntu user.
The `peer` case checks bidirectional TCP/SSH banners between two guests on
the same run network; this is reachability, not peer authentication.

`create_run_driver(context)` adopts a fresh #472 manifest-owned Lima home and
records the network and each instance **before** creating them. Each instance
record carries a random `generation` that the driver also keeps in its private
`instance.json`. After a delete, the driver verifies that both the instance
directory and the Lima inventory entry are gone, marks that generation `deleted`
and, still under its `.lock`, asks the harness to retire the record (see
[harness run model](harness/README.md#run-model)). Only a retired generation
lets a snapshot restore reuse the instance name for its retained IPv4. If the
receipt cannot be recorded, the driver keeps the instance state and raises
`CleanupRequired`. The harness
owns teardown; use `vps-sim --checkout OWNER down --run-id ID` (optionally
`--purge`) only after the run is quiescent and its VM outcomes are known.
Standalone callers must call `LimaRun.close()`. If cleanup fails, retain that
exact home and its private ownership metadata; `LimaRun.resume(owner,
home_name, run_id)` can retry scoped cleanup after a definite failure is
resolved. Never remove another home or kill processes by name.

A harness run's `LimaRun` can be delegated once to the run's supervised
emulator process (`LimaRun.delegate`, `LimaRun.attach_delegated`; see
[Lima driver in the supervised process](README.md#lima-driver-in-the-supervised-process)).
The service process then owns every lifecycle mutation under the same `.lock`,
generations and deletion receipts; the delegating process may only read and
SSH.

The smoke retains its runs on any error or interruption. The driver journals
mutating Lima commands, including power stop/start and the snapshot clone. A
power action keeps the instance in a `powering` phase until its outcome is
definite, so a timeout or interruption leaves the journal or phase and the
snapshot's partial clone in place. Harness teardown takes the driver lock and refuses
in-flight or unresolved operations, uncertain instance phases, and an
interrupted/failed teardown. Missing inventory is not proof of absence after a
timeout. There is no automatic reconciliation: retain the exact home and
manifest until the operation and its descendants have been verified and the
outcome is known. A pending journal also blocks `LimaRun.resume` operations.

The #472 `start_runner` seam creates the reserved `r` guest (2 CPUs, 4 GiB RAM,
12 GiB disk) before DNS/ACME. It generates a run-local root key, uses the same
authenticated host-key pin as provider guests, and checks and uploads the
specified Linux ARM64 simulator CLI. Runner commands and upload bytes travel
on SSH stdin, not host command lines; uploads are verified with SHA-256. A
scenario can request a dynamically chosen reverse SSH forward from guest
loopback to host loopback. Its PID and fingerprint are recorded before the
ready handle is returned, and the forward closes on supervisor exit or scoped
teardown.

Test DNS and Pebble for Lima guests run inside `r` through
`dns-acme/seam.py` (see `dns-acme/README.md`), on its private user-v2 address.
`LimaRun.set_test_resolver(address, domain)` makes VMs created afterwards route
only that zone to it through a systemd-resolved drop-in in private vendor-data.
The address must be in the run subnet and the domain must be a valid name.
Host DNS is unchanged. Participants must start after DNS/ACME. The Docker
fixture's internal networks are not used by Lima guests.
`LimaRun.set_test_ca(pem)` likewise adds one validated PEM certificate (the
run's Pebble issuing root) to the system trust of VMs created afterwards
through the same vendor-data, so provider-created app guests (the runtime
agent) can verify the test-CA control API. Host trust, provider user-data and
TLS verification are unchanged. Live runs `13314d` at `e582e66` and `d19b4e`
at `954c5f5` passed the combined product scenario, including app health over
normal TLS with the experimental worker trust fixture; see
[local-e2e status](../../docs/local-e2e.md#local-e2e-scenarios).

Provider lifecycle (#475): `shutdown` runs `limactl stop`, `poweroff` runs
`limactl stop --force`, and `poweron`/`reboot` start the instance through the
same pinned enrollment path. `create_image` APFS-clones (`cp -c`, atomic)
the raw root `disk` to `_snapshots/<id>.raw` in the run home. As on Hetzner, a
running VM's snapshot is only crash-consistent; Selfrun sleep powers off and
confirms `off` before it snapshots; creating from that image uses it as the Lima image location. Each
create gets a new cloud-init instance-id and enrollment marker. Following an
earlier SSH identity mismatch ([#544](https://github.com/muniperez/selfrun/issues/544)),
runs `13314d` and `d19b4e` passed restore and wake with strict SSH.
Snapshots and retained addresses live only in the run home and are removed with it.
The emulator runs these actions in the background and reports
`stopping`/`starting` meanwhile.

Provider volumes and networks are not implemented, and Windows is not
validated. The driver alone does not establish a full Selfrun deployment;
two combined Mac runs passed, without establishing broad reliability.
`restart_for_validation` is only a smoke helper.

## Base image cache

On macOS, the cache holds only the verified base image, named `sha256-<digest>.img`.
It never holds instance disks, snapshots or other run state. Every operation
holds an exclusive `flock` on its `.lock`, so concurrent runs download once.
A download goes to a private partial file and is renamed only after its digest
matches. Each use APFS-clones the entry into the run home and verifies the
copy before Lima sees it. An entry that fails verification is removed and
downloaded again once. Symlinked or foreign-owned cache state is refused.
Run teardown removes the run's copy with its `LIMA_HOME` and never touches the
shared cache. Inspect or empty it explicitly:

```sh
tools/vps-sim/vps-sim --checkout OWNER cache status
tools/vps-sim/vps-sim --checkout OWNER cache prune
```

Each create records `lima_vms` timings in the step evidence: the image source
(`miss`, `hit`, `repaired`, `run`, `snapshot`, or `lima` for Linux's private
Lima cache), image preparation, `limactl
create` and start seconds. `seed-install` also reports best-effort guest
`phases` for the package install and image builds.
