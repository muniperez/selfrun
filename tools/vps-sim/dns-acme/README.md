# Test DNS and Pebble ACME fixture

Test-only tooling for [#471](https://github.com/muniperez/selfrun/issues/471)
and the [local VPS simulator](../../../docs/specs/local-vps-simulator.md). It
needs Docker and an `openssl` CLI. Each run uses Python 3.9+ standard library
code and these pinned images:

- Pebble: `ghcr.io/letsencrypt/pebble@sha256:0c81f05d…` (image version label `2`)
- Python: `docker.io/library/python@sha256:1e1f6334…` (3.13-alpine)
- Control-plane Caddy: the `caddy` digest in `packaging/server/release.json`

```sh
# Start authoritative DNS + Pebble, then fetch the issuing root.
python3 -B tools/vps-sim/dns-acme/fixture.py up \
  --record console.vps-sim.example.com=IPV4 --record api.console.vps-sim.example.com=IPV4
# Check that the recorded root still belongs to the same Pebble start.
python3 -B tools/vps-sim/dns-acme/fixture.py root --state .local/artifacts/vps-sim/dns-acme/RUN
# Remove only this run's labelled containers and networks.
python3 -B tools/vps-sim/dns-acme/fixture.py down --state .local/artifacts/vps-sim/dns-acme/RUN
# Run the end-to-end check with the product Caddy overlay and pinned Caddy.
python3 -B tools/vps-sim/dns-acme/fixture.py selftest
```

## Isolation and trust

- Every run has a random `vpsdnsacme-…` ID. Its containers and networks carry
  the `com.selfrun.vps-sim.dns-acme.run=<id>` label. Teardown removes only the
  recorded names that have that label. It never prunes and never matches
  resources by name pattern.
- Both networks are Docker `--internal`. No ports are published. Host DNS,
  the Mac trust store and browser profiles are untouched.
- DNS answers authoritatively. It returns only the exact A records given and
  `NXDOMAIN` for other names. It sends no AAAA records and does no recursion.
  Point application records at the application host, not the control plane.
- Pebble validates real challenges (`PEBBLE_VA_ALWAYS_VALID` is never set).
  `retryAfter` is 0 because the pinned Caddy v2.6.2 rejects Pebble's HTTP-date
  `Retry-After`.
- Pebble's management API exposes CA private keys. It listens only on the
  run's separate management network. A run-generated directory CA verifies its
  HTTPS endpoint, and the fixture reads only `/roots/0`. The management API
  has no client authentication, so network isolation is its only access
  control. Keep participants off the management network.
- The directory CA (`directory-ca.pem`) is distinct from the issuing root
  (`issuer-root.pem`). Caddy trusts the directory CA through the test ACME
  option. HTTPS clients trust the issuing root only through an explicit
  `cafile`/`SSL_CERT_FILE`, in addition to public roots.
- Pebble creates a new issuing root on every start. `run.json` binds the root's
  SHA256 to the container ID and start time. After a restart, `root` fails and
  the run must be replaced. Teardown deletes the directory CA key and Caddy's
  private state. Public certificates, logs and `commands.log` remain under the
  ignored state directory.

## Control-plane Caddy

`local_source.py install --test-acme-directory … --test-acme-directory-ca …
--test-acme-directory-ca-sha256 …` adds the CA and overlay to the
operator-pinned local-source bundle before its inventory is hashed. See
[stateless seed](../../../docs/stateless-seed.md#simulator-only-test-acme-authority).
`selftest` applies that product function to the real
`packaging/server/bundle`. It checks with `caddy adapt` that the only issuer is
the test ACME directory. Pinned Caddy then obtains certificates for the API and
console through real HTTP-01 validation.

## Application proxies: not implemented

Application servers do not use the control-plane bundle. In
`ResolveProvisionServerStep.BuildCloudInit`, cloud-init installs the
distribution's unpinned `caddy` package. It writes
`/etc/caddy/Caddyfile` as only `import /opt/selfrun/caddy/apps/*.caddy`.
`scripts/github-actions/selfrun-deploy/remote-deploy.sh` overwrites the same
file on each deploy and validates candidates with a generated import-only
Caddyfile. A scoped test path therefore needs all of the following:

- an explicit worker option that signed builds reject
- packaged compose or environment wiring that the installer currently filters
- an authenticated way to distribute the directory CA to each application host
- matching global options in both cloud-init and `remote-deploy.sh`, including
  its validation copy
- confirmation that sleep/wake (`BuildWakeCloudInit`) keeps it

That work overlaps the API/worker emulator routing in #485. It needs its own
signed-path negative tests, so this fixture does not provide it.

## Harness seam: deliberately absent

The #472 harness (`tools/vps-sim/harness`) loads
`tools/vps-sim/dns-acme/seam.py: start_for_run(context)`. This directory has
no `seam.py`, so `vps-sim up`/`proxy` still fail early with
`not yet implemented … #471`. An implementation would conflict with two
harness contracts:

- `RunStore.record` accepts only `lima-instance`, `lima-network`, `process`,
  `directory` and `disk-image`. This fixture creates Docker containers and
  networks, which `vps-sim down` could not tear down from the manifest.
- Docker `--internal` networks have no external route, so Lima `vz` guests on
  the user-v2 network `n` cannot reach them. This follows from the network
  type and has not been tested. Pebble must reach guests' ports 80 and 443,
  and guests must resolve through this DNS.

A working seam needs a Lima-side placement, such as `dns_server.py` and pinned
Pebble running in the runner VM `r` or in a ≤5-byte service instance. It also
needs either a recorded `lima-instance`/`process` resource or a new
manifest kind. That design must be agreed with #472 and #487. `dns_server.py`,
the Pebble configuration and the root binding in `fixture.py` do not depend on
Docker. A seam can reuse them.

## Not verified here

The fixture runs on one Docker host. It does not prove the following:

- Lima guest routing or Pebble reaching guest challenge ports
- DNS in guest or `systemd-resolved` and guest-container resolver namespaces
- an actual seeded Selfrun stack or browser flow
- application certificates
- custom-domain DoH
