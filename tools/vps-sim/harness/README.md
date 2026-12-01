# vps-sim harness (CLI, run isolation, preflight)

First slice of [#472](https://github.com/muniperez/selfrun/issues/472). It runs
with Python 3.9+ and the standard library only, and targets Apple Silicon
macOS with stock Lima 2.3.0 (`vmType: vz`). `up --isolation-only` creates no
VM; full `up` creates a run-owned runner VM and starts test DNS/ACME on it.

```sh
tools/vps-sim/vps-sim doctor                 # host preflight; exit 1 on failure
tools/vps-sim/vps-sim up --isolation-only    # run dir + LIMA_HOME + manifest only
tools/vps-sim/vps-sim list
tools/vps-sim/vps-sim down --run-id ID [--purge]
tools/vps-sim/vps-sim up | run smoke | shell | proxy --run-id ID   # seams, see below
tools/vps-sim/vps-sim run seed-deploy [--until STEP] [--keep]     # see ../scenarios/README.md
```

`--checkout PATH` (or `VPS_SIM_CHECKOUT`) selects the owning git checkout.
Its `.local/artifacts/` must be git-ignored; the harness checks this with
`git check-ignore` before writing.

## doctor

| Check | Requirement |
| --- | --- |
| virtualization | macOS 13+ on arm64 with `kern.hv_support=1` (Lima vz) |
| lima | `limactl` (or `VPS_SIM_LIMACTL`) 2.x; anything except the verified 2.3.0 warns |
| python | an interpreter >= 3.10 with `hashlib.file_digest` for the local-source packager (`VPS_SIM_PYTHON`, `python3`, `python3.14`…`3.10`, Homebrew paths). macOS `/usr/bin/python3` 3.9 does not qualify |
| openssl | OpenSSL 3+. macOS `/usr/bin/openssl` is LibreSSL and breaks installer tests. If an OpenSSL 3 exists elsewhere (for example `/opt/homebrew/opt/openssl@3/bin`) doctor warns and the harness prepends that directory to `PATH` for the processes it spawns. It never changes shell or global configuration |
| docker | daemon reachable; `linux/arm64` expected |
| checkout | owning checkout found and `.local/artifacts/` ignored |
| socket paths | every planned Unix socket path is < 104 **bytes** (see below) |
| disk | free space on the checkout's data volume (`/System/Volumes/Data`, not the sealed system snapshot). Fails below 20 GiB. It warns below the VM plus registry needs, or below the API registry rule free >= max(10 GiB, 15%) |
| ram | fails below 16 GiB total; warns below 6 GiB free+inactive |

`doctor --json` emits the same result as JSON. Threshold flags are listed in
`doctor --help`.

### Socket path budget

Each run uses `LIMA_HOME=<checkout>/.local/artifacts/<c>`, where `<c>` is a
single free character claimed with an atomic `mkdir`. It names the runner
instance `r`, keeps server instances to 5 bytes or less, and uses a `user-v2`
network named `n`. Doctor checks these paths:

- `<home>/<instance>/ha.sock` and `ssh.sock`
- Lima's reserved `<home>/<instance>/ssh.sock.1234567890123456`
- `<home>/_networks/n/n_qemu.sock`, `n_ep.sock` and `n_fd.sock`

The reserved SSH path is the binding constraint, so
`<checkout>/.local/artifacts` must be at most **69 bytes**. The verified main
checkout is exactly 69 bytes, which leaves a 71-byte home and a 103-byte
reserved path. Deeper worktrees fail. Pass `--checkout` for a shorter checkout.
The default network name `user-v2` would need 107 bytes at the same home.

## Run model

- Run IDs are 6 random hex characters. Output goes to
  `.local/artifacts/vps-sim/<run>/` (`0700`), including `manifest.json` and
  `harness.log` (`0600`). The one-character `LIMA_HOME` is `0700`.
- `manifest.json` records every owned resource with its state. Supported kinds
  are `directory` (the run's `LIMA_HOME`, pinned by device and inode),
  `lima-instance`, `lima-network`, `process` (PID plus a start-time/command
  fingerprint), `disk-image` and `guest-endpoint` (a process inside a recorded
  Lima instance, released only after that instance is removed). Components
  record each resource before it is used.
- `down` acts only on recorded resources, in this order: processes, Lima
  instances, guest endpoints, Lima networks, disk images, then `LIMA_HOME`.
  Lima commands run with the run's own `LIMA_HOME`. If the PID belongs to
  another process, it is not signalled. Teardown takes the driver's lock and
  refuses unresolved operations or uncertain prior deletions. Identity
  mismatches, unrecorded instance directories and failed deletions stop teardown
  and leave remaining resources in place. There is no automatic reconciliation
  of an uncertain outcome. Output is kept unless you pass `--purge`. There is
  no prune, name-pattern matching or default Lima home.
- `RunStore.record(snapshot, resource)` is the cross-process resource-add
  transaction. It takes `.manifest.lock`, reloads and validates the current
  private manifest and the snapshot's run/home identities, requires an
  `isolated` run with no removal in progress, rejects duplicate resource
  identities, and writes/fsyncs the updated manifest before returning. A caller
  may retain a snapshot for identity only; it must not write it back. There is
  no public whole-manifest save or resource-state reconciliation interface.
  Driver resource recording may hold Lima's `.lock` before taking the manifest
  lock. Teardown takes the guest lock, then Lima's lock **nonblocking**, then
  the manifest lock, and reloads again before acting; this avoids waiting for
  Lima while holding the guest lock. Never take the guest lock while holding
  only the manifest lock.
- `up --registry-disk-gib N` mounts a run-scoped sparse APFS image at
  `<run>/registry` (`hdiutil`, `-nobrowse`). Use it when the data volume is
  below the registry free-space rule. `down` detaches only the device backed by
  that image file and then deletes it.
- `harness.log` and console messages are redacted. The redaction covers
  private-key blocks, `Authorization`/Bearer values, `*token*`, `*secret*`,
  `*password*` and `user_data` assignments, and cloud-init bodies. Do not pass
  real credentials.

### Guest maintenance guard (incomplete)

The internal `RunStore.record_guest_intent` writes a private, run-bound journal
before a future guarded operation. The journal stores only a generated ID, an
allowlisted operation and allowlisted local observations; it stores no command,
output, keys or credentials. Intent and cleanup use the same persistent,
run-scoped lock. A journal of **any** contents, including a corrupt file or
symlink, prevents `down`, purge, automatic scenario teardown and registered
closers. An untrusted or corrupt lock also prevents cleanup.

This is **not an execution or recovery interface**. Recording an intent does
not authorize starting maintenance. No guarded guest maintenance operation is
available yet, and there is no clear or reconciliation command. Local success
observations, timeouts, disconnects, absent PIDs and a later maintenance
`status` do not establish that the specific operation finished. Never remove
or edit the journal to bypass it. If one exists, retain the exact run for
investigation.

The current emulator is in the scenario process: skipping closers preserves it
only while that process survives, not after a crash. Before enabling guest
maintenance, integrate the independently supervised, verified run-owned
collaborator from #547, then add a protected operation-specific durable guest
completion receipt and a verified maintenance/authority outcome under this
lock. A failed, fenced, interrupted or ambiguous operation must remain
guarded until supported reconciliation proves it safe. #540 remains blocked.
Supervisor **startup** must also be journaled before an independently running
child can initialize Lima: the existing teardown check can see an empty home
before the driver's `.lock` exists. The manifest transaction alone does not
close that startup/crash race or prove the supervisor survived.

## Component seams

When a component is missing, the command exits 3 with
`not yet implemented: … depends on #NNN`. `up` checks the seams **before** it
creates any run state.

| Seam | Owner | Contract |
| --- | --- | --- |
| Hetzner emulator | #482 | `components.start_emulator(driver)` serves `hetzner.LoopbackServer("127.0.0.1", 0, driver)` and returns `.url` (`http://127.0.0.1:PORT/v1/`) and `.close()` |
| VM driver | #487 | `tools/vps-sim/lima_driver.py: create_run_driver(context) -> driver.VmDriver`, as specified in `driver.py` |
| Runner VM | #487 | `lima_driver.start_runner(context, runner_cli, emulator_url)` creates `r`, verifies and uploads the ARM64 CLI, and provides pinned SSH, guest command/upload and scoped loopback forwarding |
| DNS/ACME | #471 | `tools/vps-sim/dns-acme/seam.py: start_for_run(context)` returns a handle with `close()`, `directory_url`, `directory_ca`, `issuer_root`, `set_records()` and `verify_root()`; it needs `context.driver` and `context.runner` (start the runner first); `proxy` and `up` require it |
| Runner CLI | #468 | `--runner-cli PATH`: Linux ARM64 Seed CLI built with `-p:EnableVpsSimulator=true` |
| API/worker routing | #485 | required by `run smoke` |

`context` is `components.RunContext`. It provides `run_id`, `checkout`,
`run_dir`, `lima_home`, `network` (`n`), `env`, `python` (the compatible
interpreter) and `log` (redacting). `env` contains the run's `LIMA_HOME` and an
OpenSSL 3 `PATH`. Components call `record(resource)` with one of the manifest
kinds above **before** they create a resource. They also derive Lima names from
the budget: the runner is `r` and each server is at most 5 bytes.

## Tests

```sh
python3 -B -m unittest discover -s tools/vps-sim/harness/tests -t tools/vps-sim/harness/tests
```

The tests mock subprocesses and use temporary directories under
`.local/artifacts/vps-sim/test-tmp/`. They create no VM, disk image or Lima
state.
