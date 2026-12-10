# Hetzner API simulator: fake-driver foundation

For the test-tier policy, the Mac quickstart and the Linux KVM CI tier, see
[Test tiers and local end-to-end tests](../../docs/local-e2e.md).

This is a local, synthetic test double, not Hetzner or a provider qualification.
It uses Python 3.9+ and the standard library only. The standalone entry point's
fake driver creates no VM, process, network connection, or disk. Returned
`198.18.0.0/15` addresses are synthetic benchmarking addresses: the fake does not
allocate or verify them, so do not connect to them. Catalog prices,
availability, and sizes are fixtures, not real quotations.

```sh
python3 -B tools/vps-sim/hetzner.py --host 127.0.0.1 --port 0
```

The only startup output is the chosen `http://127.0.0.1:PORT/v1/` URL. Specify
a port from 1–65535 instead of `0` to choose it explicitly. `::1` is the only
other accepted host; hostnames, wildcard addresses, and non-loopback literals
are refused. Every API request requires exactly
`Authorization: Bearer vps-sim-test-only`; missing, duplicate, or any other
credentials are refused.
The fixed token is public and is **not** a security boundary: do not expose this
HTTP service to an untrusted machine. The listener never contacts a provider.

Request/access logs and driver exception text are suppressed. Credentials are
not retained as simulator state. With the fake driver, SSH public keys and
cloud-init user data are held in memory only, never written to files or logs.
Each in-memory copy is discarded with its associated fake VM or key, or when
the process exits. The Lima driver materializes private bootstrap data as
described in [LIMA.md](LIMA.md). SSH-key API responses include the registered
public key because seed needs to compare it.
Use synthetic test material only; do not send real credentials or keys.
Do not capture request headers or bodies in external proxies or test reports.

Seed's endpoint override from #468 is compiled out by default. To use it,
build with `-p:EnableVpsSimulator=true` and set
`SELFRUN_VPS_SIM_HETZNER_API` to the runner's literal-loopback `/v1/` URL. A
runner on another machine needs its own local port forward; a direct remote
HTTP URL is refused. Signed/default CLI builds do not accept that override.

## Supported API

All paths start with `/v1/`. IDs are positive, deterministic counters scoped
to one simulator process; state is in memory and resets on restart (the
[supervised emulator](#supervised-emulator-opt-in) also records it but never
restarts). The fake
can assign at most 131,070 server IDs per process, including IDs consumed by
deleted or failed creates; it fails explicitly after that limit.

| Operation | Supported behavior |
| --- | --- |
| `GET locations`, `server_types`, `datacenters` | Synthetic paged catalog; optional exact `name` filter. `cx23` and `cx22` are x86 in `fsn1`/`nbg1`; `cax11` is ARM in `fsn1`. The latter uses seed's datacenter availability fallback. |
| `GET images` with optional `type=system` or `snapshot`, `architecture`, `name`, `label_selector` | One available synthetic Ubuntu 24.04 system image per architecture, plus this process's snapshots. `GET images/{id}` reads either kind. `DELETE images/{id}` deletes a snapshot (403 for system images, 409 while a snapshot is still `creating`). |
| `GET pricing` | Synthetic EUR server and auto-assigned IPv4 prices with the fields consumed by seed. |
| `GET/POST ssh_keys`, `GET/DELETE ssh_keys/{id}` | Numeric IDs, public key and labels; duplicate names or key material conflict. OpenSSH Ed25519, RSA, and NIST P-256/P-384/P-521 key encodings are checked structurally, not cryptographically. |
| `GET/POST servers`, `GET/DELETE servers/{id}` | Name and labels are preserved; registered numeric key IDs, Ubuntu image ID or `ubuntu-24.04` or an available snapshot ID (number or string), requested size, location, optional `public_net.ipv4` (an unassigned Primary IP in the same location), and optional `user_data` go to the driver. Name conflicts are refused. `POST servers` answers at once with status `initializing` and a `running` `create_server` action; the driver create continues in the background. `DELETE` during that create returns 423 `locked`. |
| `GET/PUT/DELETE primary_ips/{id}` | IPv4, location, `assignee_type` (`server` or `unassigned`), `assignee_id` and `auto_delete` (default `true`). `PUT` changes only `auto_delete`. Deleting a server deletes an auto-delete address and otherwise leaves it `unassigned`; `DELETE` of an assigned address is 501. The address is stable across power cycles. |
| `POST primary_ips/{id}/actions/assign` | Succeeds when the address is already assigned to that server (the wake path creates the server on the address). Moving an address onto another existing VM is 501. |
| `POST servers/{id}/actions/{shutdown,poweroff,poweron,reboot}` | Power actions through the driver's optional `power`; an already-reached state succeeds without a driver call. Power and `create_image` answer a `running` action and run in the background; the server reports `stopping`/`starting` (or its current status for snapshots) and other actions and delete get 423 `locked` until it settles, as during the create action. |
| `POST servers/{id}/actions/create_image` | `{type: "snapshot", description, labels}` returns `image` (status `creating` until the action succeeds) and `action`. The driver's `snapshot_create` copies the disk; like Hetzner, the Lima driver also snapshots a running server (crash-consistent). |
| `GET actions/{id}`, `GET servers/actions/{id}` | Poll actions. A create action moves from `running` (progress 0) to `success` (100) after the driver create and inspection succeed, or to `error` with code `action_failed`. Delete actions are synchronous. Success does not assert that the guest has finished booting. |

List responses use `meta.pagination` with `page`, `per_page`, `previous_page`,
`next_page`, `last_page`, and `total_entries`. The default page size is 25;
`per_page` must be 1–100. Keys and servers support exact `name` and
`label_selector` filters before pagination. Selectors support equality
(`=`, `==`), inequality (`!=`), existence (`key`, `!key`), and set membership
(`in`, `notin`), with comma-separated AND terms. Unknown filters, operations,
and requested features return explicit errors; malformed JSON, duplicate
fields, invalid IDs, and invalid pagination are rejected. Labels are preserved,
not inferred from names: the client must verify ownership before deletion.
JSON requests are limited to 8 MiB and accept a content length or chunked
transfer without chunk extensions or trailers.

The simulated create default is IPv4-only, including when `public_net` is
omitted by the worker; this differs from a real provider's networking defaults.
Explicit IPv6, disabling IPv4, creating standalone Primary IPs, unassigning or
moving a Primary IP, creating a stopped VM, volumes, networks (including
`attach_to_network`), backups, rebuild/rescue/resize and other server actions
are **unsupported** (501),
not simulated successes. The standalone fake CLI has no DNS, TLS, or real
guest boot and SSH. An opt-in [experimental Mac Lima driver](LIMA.md) provides
fresh guests and a runner; an experimental [combined product scenario](scenarios/README.md)
passed twice on a Mac, not as provider qualification or broad reliability proof.

## Supervised emulator (opt-in)

By default a harness scenario serves the emulator from a thread of its own
process (`components.start_emulator`), so interrupting the scenario loses the
emulator and its in-memory state. For a guest operation that must outlive the
scenario process (#540, #546), a scenario can opt in to a run-owned emulator
process (#547):

```python
from harness import components

emulator = components.start_supervised_emulator(context)   # driver="fake"
emulator.url                       # http://127.0.0.1:PORT/v1/, same bearer and API
# ... after a scenario restart, in a new process with the same run:
emulator = components.attach_supervised_emulator(context)   # verified, writable API access
components.supervised_emulator_status(context)["status"]    # for guards; never raises
emulator.stop()                    # explicit teardown: "stopped" or "stopped-unsettled"
```

[`emulator_service.py`](emulator_service.py) detaches into its own session, so
a crash, `SIGKILL` or Ctrl-C of the scenario process group does not stop it.
Its run binding and checks:

- Files live in `<run_dir>/emulator/` (`0700`, each file `0600`, atomic writes
  with `fsync`): `secret` (per-instance HMAC key), `identity.json`,
  `state.json`, `lock`, `service.log` and, after proven loss, `lost.json`.
- The process holds an exclusive `flock` on `lock` for its whole life. Before
  it answers any API request, `start` records it in the run manifest as a
  `process` resource with role `hetzner-emulator`, its pid, `ps` start-time
  and command fingerprint (the command embeds a random instance ID), the
  instance ID, URL and state directory. An unregistered process exits after
  its registration timeout.
- Readiness is `GET /__vps-sim/supervisor?challenge=HEX` behind the usual
  bearer. The response is an HMAC over the challenge, run, instance, pid,
  status and state generation/hash with the instance secret. `attach` checks
  the manifest record, identity, lock, fingerprint, this proof and that
  `state.json` is the generation the process last wrote.
- `state.json` holds the API state: keys (fingerprints only, no key material),
  servers, Primary IPs, snapshots, actions, pending actions and an
  `unsettled` summary (`creating`, `unresolved`, `busy`, `running_actions`).
  User data and SSH public keys are never written. The process writes it
  before answering each request and after each background action. If the file
  is removed or replaced, the process fails closed: it answers `503` to
  every API request and reports `failed`.

Failure handling never restarts, guesses or deletes. A released lock, a gone
or reused pid, foreign or missing state, or a `failed` service writes
`lost.json` and raises `EmulatorLost`. A run whose emulator directory or
manifest record exists can never start another emulator, and the service
refuses to start over existing state. `stopped-unsettled` means the process
exited cleanly with work whose outcome is not final. An unverifiable listener,
identity or `ps` result raises `SupervisorError` without marking loss. `close()`
on the handle only detaches. `vps-sim down` stops it through the existing
`process` record (`SIGTERM`; the service finishes in-flight driver work first).

Integration seam for #540 and #546: require
`supervised_emulator_status(context)["status"] == "ready"` with empty
`unsettled` before starting or tearing down a guarded guest operation, and
treat `lost`, `unverifiable` and `stopped-unsettled` as unresolved. The status
function only reads; it never writes the manifest.

Teardown (`vps-sim down`) checks the guest-operation guard first: while a
guarded guest operation is unresolved (including a held fenced restore) the
supervised emulator is left running and teardown fails closed. Otherwise it
stops the service with a verified `SIGTERM` and waits up to 10 minutes for the
lock, never `SIGKILL`; a `lost` service is signalled only if its fingerprint
still matches, and an `unverifiable` one is retained.

### Lima driver in the supervised process

`start_supervised_emulator(context, driver="lima", lima_run=run)` hands the
run's harness-owned `LimaRun` (from `components.create_driver`) to the service:

- Before launch, `start` writes a private `lima.json` (checkout, run, run
  directory, `LIMA_HOME`, network, `PATH`, `limactl`, driver run ID, current
  test CA and resolver) and calls `run.delegate(sink)`. Delegation is
  irreversible: the scenario's `LimaRun` then refuses `create`, `power`,
  snapshots, address release, `delete`, `restart_for_validation` and `close`
  (`OwnershipError`). Reads (`inspect`, `read_view`) and SSH forwards stay
  available. If the start fails, the run stays delegated (fail closed).
- The service attaches with `LimaRun.attach_delegated`, which requires the
  same home, `.owner.json` (`manager: "harness"`, this harness run and driver
  run ID) and the run's recorded `lima-network`. It records through the
  harness `RunStore` in its own process, so instance generations, deletion
  receipts and the Lima `flock` are shared with `vps-sim down` (#546).
- `set_test_ca` and `set_test_resolver` on the delegated run validate locally
  and forward the change to `POST /__vps-sim/supervisor/lima-config`, signed
  with the instance secret and a strictly increasing sequence.
- Strict SSH host-key pinning, the isolated `LIMA_HOME` and normal TLS are
  unchanged. Default scenarios keep the in-process emulator.

## Test-only fault injection

`/__vps-sim/faults` (outside `/v1/`, same bearer token) injects deterministic
faults. `POST` appends rules, `GET` lists remaining rules and the `fired` log,
and `DELETE` clears both. Rules match in insertion order by exact method and a
`/v1/...` path where `*` matches one segment; each fires `times` times
(default 1, at most 1000) and is then removed.

```json
{"faults": [
  {"method": "GET", "path": "/v1/servers/*", "kind": "http", "status": 429, "times": 2},
  {"method": "GET", "path": "/v1/servers", "kind": "delay", "seconds": 2},
  {"method": "DELETE", "path": "/v1/servers/*", "kind": "outcome_unknown", "close": false},
  {"method": "POST", "path": "/v1/servers/*/actions/create_image", "kind": "action_running", "polls": 3},
  {"method": "POST", "path": "/v1/servers/*/actions/poweron", "kind": "action_error", "code": "server_error"}
]}
```

| Kind | Effect |
| --- | --- |
| `http` | Returns 429, 500, 502, 503 or 504 without mutation. 429 includes `RateLimit-Limit`, `RateLimit-Remaining: 0` and `RateLimit-Reset`. |
| `delay` | Sleeps up to 30 seconds, then handles the request normally. |
| `outcome_unknown` | Performs the request, then returns 504 `timeout` or, with `close: true`, drops the connection. |
| `action_running` | Server actions only. The action stays `running` for `polls` reads of `GET actions/{id}`, then applies. |
| `action_error` | Server actions only. The action ends in `error` with `code` and nothing is applied. |

The asynchronous create action is driven by the VM driver, not by these rules.

## VM driver boundary

The HTTP layer owns API IDs, labels, catalog lookup, pagination and actions.
`driver.py` contains a separate `VmDriver` protocol:

```python
create(request: VmCreateRequest) -> VmInfo
inspect(server_id: int) -> Optional[VmInfo]
delete(server_id: int) -> None
```

Drivers may also implement the optional `VmLifecycleDriver` methods
`power(server_id, op) -> VmInfo` (`shutdown`, `poweroff`, `poweron`, `reboot`),
`snapshot_create(server_id, snapshot_id) -> SnapshotInfo`,
`snapshot_delete(snapshot_id)` and `release_ipv4(ipv4)`. A missing method makes
the corresponding API call return 501. `VmCreateRequest` carries optional
`snapshot_id` (restore that disk) and `ipv4` (reuse a retained address the
driver handed out before). Driver codes `unsupported`, `requires_off`,
`address_unavailable` and `snapshot_unavailable` map to 501; other definite
failures map to 422 `action_failed` or a failed action.

An embedding harness can pass a dedicated driver instance to
`LoopbackServer("127.0.0.1", port, driver)` in `hetzner.py` and run its
`serve_forever()` method. The command-line entry point always uses the fake.

`VmCreateRequest` contains `server_id`, `name`, `server_type`, `location`,
`image`, `architecture` (`x86` or `arm` here), `cpus`, `memory_mib`, `disk_gib`,
`ssh_public_keys: tuple[str, ...]`, and `user_data: Optional[str]`. The API
passes the selected keys and user data unchanged; missing user data is `None`.
The sensitive fields are excluded from the dataclass representation. The
driver must not log them. If a future driver must materialize bootstrap data,
it must protect and remove that material and never expose it in reports.

`VmInfo` contains the same `server_id`, a status of `initializing`, `running`,
or `off`, and an optional IPv4 string. A running VM must have a valid,
non-loopback, non-multicast IPv4; initializing/off may have no address.
The driver must not assign the same IPv4 to two active VMs. `create` returns
`initializing` or `running` only after allocation is known to have succeeded;
an `off` create result fails closed. The new VM must be immediately
inspectable: the API verifies it before reporting create success. `inspect`
returns `None` only for confirmed absence and otherwise reports actual state.
`delete` is idempotent, touches only VMs owned by this driver/run, and returns
only after absence is confirmed. `create` runs on a background thread without
the API lock, so other requests are answered while a VM boots; drivers must
protect their own state, as the fake and Lima drivers do. `server_close()`
waits for in-flight creates. A driver may implement optional
`planned_ipv4(server_id) -> Optional[str]` to report the address at create
time, as Hetzner does; the fake does, while the Lima driver's DHCP address
appears only once the create action succeeds. A different final address marks
the create unresolved. The fake's test-only `inspect_request`
exposes the in-memory request for assertions and is not an HTTP endpoint.

Drivers raise `DriverError(code, outcome_unknown=False)` for a definite failure
only when no VM was created. Set `outcome_unknown=True` for an ambiguous create;
unexpected exceptions are also treated as ambiguous. Either way the create
action ends in a sanitized `error`. A definite failure removes the server; an
ambiguous one reserves the server ID/name rather than allowing a duplicate and
reports the inspected state, or `off` if inspection cannot prove the VM exists,
so it can be found by name/ownership label and explicitly deleted.
A failed delete keeps the API record, and successful deletion is verified by
inspection. Exception text and `code` are never sent to clients or logged.
No automatic mutation retry is performed.

Each simulator run must use its own driver instance. Numeric IDs are
not globally unique: a future real driver must use a distinct run namespace,
persist protected ownership/recovery metadata, and never adopt or delete a VM
from another run. Derive host-resource names and paths from safe, run-scoped
identifiers, not from untrusted API names or shell interpolation. This
in-memory API does not provide that persistence; do not attach a real VM
driver without a separate lifecycle/recovery harness. The experimental Lima
driver uses the manifest-owned #472 context, as described in [LIMA.md](LIMA.md).
Mac Lima runs share only a digest-verified base image cache under the owner's
`.local/artifacts/vps-sim-cache/`; `vps-sim --checkout OWNER cache prune`
empties it ([LIMA.md](LIMA.md#base-image-cache)).
Stopping the standalone
fake process closes its listener and discards its state; closing an embedded
listener does not delete VMs or clear a retained driver instance. After starting
its `serve_forever()` thread, an embedding test calls `shutdown()`,
`server_close()`, and joins that thread. Closing waits for in-flight handlers;
driver calls must not be abandoned while mutating a VM.

## Tests

```sh
python3 -B -m unittest discover -s tools/vps-sim/tests -p 'test_*.py'
mkdir -p .local/artifacts/vps-sim/tmp
export TMPDIR="$PWD/.local/artifacts/vps-sim/tmp"
export DOTNET_CLI_HOME="$PWD/.local/artifacts/vps-sim/dotnet-home"
dotnet build modules/tests/Selfrun.Worker.Tests/Selfrun.Worker.Tests.csproj \
  --configuration Release --artifacts-path "$PWD/.local/artifacts/vps-sim/dotnet" --no-restore -m:1 &&
dotnet test modules/tests/Selfrun.Worker.Tests/Selfrun.Worker.Tests.csproj \
  --configuration Release --artifacts-path "$PWD/.local/artifacts/vps-sim/dotnet" \
  --no-build --filter FullyQualifiedName~VpsSimHetznerContractTests \
  --results-directory "$PWD/.local/artifacts/vps-sim/test-results"
```

If the build reports missing `project.assets.json`, run the restore below and
then rerun the build and tests above:

```sh
dotnet restore modules/tests/Selfrun.Worker.Tests/Selfrun.Worker.Tests.csproj \
  --artifacts-path "$PWD/.local/artifacts/vps-sim/dotnet"
```

The .NET tests invoke the real worker client and the real seed provider against
the loopback server. A test-only message handler forwards seed requests to
loopback after checking their original HTTPS origin; it never performs an
external provider request. Both seed catalog availability branches and owned
resource cleanup are exercised.
