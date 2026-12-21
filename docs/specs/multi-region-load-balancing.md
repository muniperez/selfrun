# Multi-region application hosting with Cloudflare Load Balancing

Status: approved v1 scope, 2026-12-16. Implementation tracked by [#645](https://github.com/muniperez/selfrun/issues/645).
No infrastructure purchases authorized.

## Goal

Deploy one application environment to multiple VPSs in one or more regions.
Give each public HTTP service a stable hostname that keeps serving new requests
when a VPS or region fails, provided another healthy pool has capacity and the
application's dependencies remain available. Neither Selfrun nor a central
proxy VPS should carry application traffic.

## User experience

Today an environment selects one plan, a deployment snapshots one provider
region, and `DnsSetupStep` publishes a server IP. Keep that path unchanged by
default. Add an opt-in **Regions and traffic** configuration per environment.

For example, production could select a Hetzner Europe plan with two VPSs and
a DigitalOcean US East plan with two VPSs. Staging could keep its single VPS.
Each named placement has a plan and positive desired server count. The plan
determines the actual provider account, location, size and architecture.
Show those resolved values, capacity changes, removals and separate Cloudflare
charges before confirmation. Never enable a paid subscription automatically.

`selfrun deploy --environment production` still creates one release. Domains,
service configuration and secrets belong to the environment, not the region.
Show desired vs. ready servers, serving revision, rollout progress and failures
by region, VPS and service in the dashboard and CLI. Distinguish unknown
provider health from a failed probe. Support adding, resizing and removing
placements without changing the public URL.

## Routing and ownership

- Start with proxied HTTPS [Cloudflare Load Balancing](https://developers.cloudflare.com/load-balancing/understand-basics/proxy-modes/)
  on hostnames in an authorized Cloudflare zone. Ordinary proxied DNS is not
  enough. Use the existing managed DNS integration and secret store conventions
  (#600); do not assume DNS permissions include load balancing.
- For each public service hostname, reconcile one load balancer, one pool per
  placement and one endpoint per ready VPS serving that service. Cloudflare
  selects both pool and endpoint. Keep Caddy on each VPS; no regional proxy
  tier. Use equal endpoint weights initially.
- Prefer [Dynamic steering](https://developers.cloudflare.com/load-balancing/understand-basics/traffic-steering/steering-policies/dynamic-steering/)
  using measured probe latency, not a geographic guarantee. Configure explicit
  failover order and fallback pool. Offer ordered failover when Dynamic is
  unavailable; require explicit selection, never silently change policy.
  Do not promise healthy routing when all pools fail, including fallback.
- Preflight zone ownership, permissions, subscription capabilities, limits and
  monitor settings before provisioning. Probe each endpoint directly over
  HTTPS with the correct hostname, TLS verification and service readiness path.
  Establish valid origin certificates before cutover, support renewal behind
  the proxy and restrict direct access while allowing authorized health probes.
- Persist scoped resource IDs and desired generations. Retry without duplicate
  resources; stale jobs cannot republish removed endpoints. Never adopt or
  delete unrelated records or pools. Coordinate DNS publishing, reconciliation
  and deletion so no per-VPS job overwrites the shared hostname. Preserve the
  working route on failed cutover; verify a replacement before disabling
  balancing. Report incomplete cleanup and retry it.

## Deployment and failure behavior

1. Snapshot placements and create durable per-VPS deployment targets. Build
   each service once per supported architecture and pin its image digest.
   Reject unsupported build modes before making changes.
2. Prepare new targets outside rotation. Verify readiness directly, then
   admit traffic. During updates drain at most one VPS per region at a time,
   wait for withdrawal and allow bounded connection draining. Never deliberately
   drain the last healthy target for a service; block if capacity is insufficient.
3. On failure stop the rollout, keep healthy targets serving and record partial
   versions. Support retry or rollback to the prior release. Do not mark a
   partial release successful. Drain before scale-in or deprovisioning.
4. Cloudflare monitors continuously and routes around unhealthy endpoints and
   pools without waiting for Selfrun. A single healthy endpoint keeps a pool
   eligible. Existing connections may break. On recovery, reconcile actual
   membership against desired state without undoing an intentional drain.

## V1 boundaries

The initial direct API admission is disabled by default. Only after regional-aware
workers are deployed throughout the installation and regional traffic preflight is
qualified, an installation operator may explicitly set
`RegionalDeploymentAdmission__Enabled=true` on the API. Never enable this alongside
legacy workers, which do not understand regional queue entries. This setting does
not enable provider or Cloudflare capabilities and does not bypass worker preflight.

The operator submits `POST /api/deployments` with the environment's current
`placementRevision` (from `GET /api/environments/{appId}/placements`). The first
release creates the environment's targets and hostnames. Each later release
reuses them and rolls out one VPS at a time (see [Releases, redispatch and
rolling updates](#releases-redispatch-and-rolling-updates)). Admission rejects an
environment that already has single-server releases
(`regional_legacy_cutover_required`), a second release while another is still
queued or running (`deployment_active`), and a release that drops a
load-balanced public service (`regional_hostname_change_unsupported`). Every
service declares `workload: "stateless_http"` and supplies an
immutable registry image digest compatible with each selected platform. Mixed
architectures need a compatible OCI index. The API does not inspect the registry.
Local build preparation and managed image publication references remain
unsupported in this admission slice.

Start with stateless HTTP services and externally reachable shared dependencies.
Reject incompatible configurations before provisioning: local SQLite, colocated
databases, writable local volumes, singleton workers, scheduled sleep and
unsupported hostnames. Do not duplicate background jobs. Shared PostgreSQL,
sessions and uploads remain application responsibilities. Database failover,
data replication, autoscaling, arbitrary TCP, sticky sessions and alternative
balancer providers are not part of this release.

## Acceptance and evidence

1. Existing single-server deploys, DNS, sleep and deletion work without a load
   balancing subscription. Invalid or unauthorized changes leave live traffic
   and billable resources unchanged.
2. With two VPSs in one region, demonstrate both serving, one failing and
   recovering, a rolling update, failed readiness, retry and safe scale-in.
   Verify individual target revisions, not just the public URL.
3. With two regions, remove one entire region from service while the Selfrun
   control plane is offline. Observe new requests reaching the surviving pool
   on the same hostname after monitor convergence. Record timings and recovery.
4. Exercise retries, stale jobs, conflicting DNS, failed cutover, disable and
   deletion. Verify only owned resources change and no paid orphans remain.
5. Run affected unit, contract and dashboard checks with synthetic provider
   responses and applicable [local scenarios](../local-e2e.md). Separately
   qualify real Cloudflare routing, TLS and failover on explicitly authorized
   infrastructure. Record revisions, probe settings, outcomes and cleanup.

## V1 decisions

- Support the instance-managed Cloudflare zone only. The installation owner
  must already have enabled Load Balancing and approves billable configuration.
- Require registry-backed images and resolve immutable digests before rollout.
- Do not buy temporary surge servers automatically. Block an update that would
  deliberately exhaust healthy capacity; the operator can add capacity first.

## Worker rollout contract

The regional worker consumes a placement-revision snapshot and the full release
service set. Images must already have immutable registry references. A managed
publication covers one build platform; a mixed-architecture release needs an
externally pinned image index compatible with all target platforms. The worker
checks the actual guest architecture before admitting its origin.

A scoped server reservation is recorded before sending a create request. If the
outcome is ambiguous, retry can recover the exact tagged server but cannot issue
another create until the outcome is resolved. Scale-in withdraws and drains the
origin, then removes it from Cloudflare (deleting the pool if it was the last
origin) before deleting the VPS. Confirmed provider deletion is required before
retirement. Readiness or withdrawal failure stops the rollout. Already admitted
targets keep serving; a retry resumes unfinished targets. A rollback rolls the
prior pinned release forward through the same capacity checks, not by publishing
an old address or using the single-host rollback path.

The traffic implementation preflights capability and trusted origin ingress,
reports per-host serving membership, and acknowledges direct readiness,
admission and drain. The regional worker resolves ingress names but does not
publish legacy DNS records, and the legacy DNS reconciler and runtime agent
skip environments with regional targets.

### Releases, redispatch and rolling updates

A later release keeps the environment's existing targets, VPSs and Cloudflare
resources. The worker takes over the saved routes for the new release and
updates one target at a time:

1. Pick a target whose withdrawal leaves another healthy origin serving every
   hostname. If no target qualifies, stop with `regional_insufficient_capacity`
   and leave the serving targets and their reported health unchanged.
2. Disable its Cloudflare endpoint. If it is the only endpoint in a published
   pool, first republish the balancer without that pool, choosing a verified
   healthy fallback.
3. Drain the origin (see [Edge drain](#edge-drain)).
4. Deploy the new release to the same VPS, verify it directly over TLS, wait
   for Cloudflare to report it healthy, then re-enable and publish it.

Placement changes add new targets before withdrawing others, and removed
targets are drained before their VPSs are deleted.

`POST /api/deployments/{number}/dispatch` retries a regional release in place.
It is accepted when the deployment is queued, failed, canceled or succeeded,
no other deployment of the environment is active, and placements have not
changed since the release (`revision_conflict` otherwise). The worker resumes
an interrupted target first, skips targets already serving the release, and
continues with the rest. Redispatching an earlier succeeded release rolls it
forward through the same checks, which is how a regional rollback works.
A release after **Remove load balancing** re-enables the disabled hostnames and
creates new Cloudflare routes for the existing VPSs.

## Routing qualification gates

The worker can prepare routing only with an explicitly selected steering policy,
operator-approved Cloudflare entitlements and quotas, and qualified origin ingress.
A valid edge-drain window is also required. A healthy public response is not an origin probe: the
worker connects to each registered VPS over port 443 with the service hostname
in both HTTP and TLS, rejects redirects, and verifies the certificate chain.
Caddy must already have a trusted certificate before admission; the legacy
HTTP challenge does not establish certificates for a fresh, unpublished host.
Operator rotation and restricted origin access must be qualified independently.

The bounded worker ingress uses `Worker:RegionalOriginIngress:Certificates`
keyed by exact managed hostname, each with a `Generation` and positive OpenBao
KV `Version`. The store path is derived from the installation owner's
organization: `env/<environment>/orgs/<installation-owner-org>/integrations/regional-origin-tls/credentials/<generation>`.
The operator sets its string `value` to JSON with `certificatePem` (leaf and
intermediates in order) and `privateKeyPem` (matching unencrypted PEM). Never put
this material into worker configuration. Before purchase and again before SSH,
the worker verifies the validity dates, DNS SAN, key match, and OS trust chain;
it uploads the pair only via authenticated SFTP. Caddy validates and activates
a new version without altering the old bundle first. Rotate before expiry by
pinning a new version and rolling out; automatic issuance and pruning old
bundles are not provided. Future automatic issuance can use public ACME DNS-01
on the control plane without sending the managed DNS credential to a VPS.

Set `CloudflareEdgeCidrs`, `CloudflareMonitorCidrs`, and
`RolloutProbeAddresses` to the operator-verified source sets; probe addresses
must be specific worker egress IPs. The regional Caddy site uses the TCP peer
IP, not a forwarded header. Edge sources can reach the app; monitor and worker
probe sources can reach only the configured readiness path. Other peers receive
403. Legacy sites keep their ordinary Caddy configuration. Restriction is at
the Caddy site and does not replace a firewall, origin authentication, or an
independently qualified edge drain.

### First activation

Initial activation requires a new managed hostname with no incumbent direct
A, AAAA, or CNAME record, no foreign load balancer, and no unmanaged incumbent
server. Read-only provider preflight precedes provisioning. The worker rejects
conflicts again at publication and leaves the existing route untouched. A
trusted, authorized direct Caddy readiness probe and provider-confirmed pool
and endpoint health must pass before the worker enables a proxied route.
Creation of a disabled balancer is not a migration strategy. A return to
direct DNS requires a separately verified replacement.

### Remove load balancing

An environment editor can choose **Remove load balancing** in **Regions and
traffic**, or call `DELETE /api/environments/{id}/load-balancers`. This
explicitly takes all of the environment's Selfrun-managed regional hostnames
offline. It does not switch them to direct DNS, remove unrelated routes, or
delete the app, its deployments, servers, or desired placements. Selfrun
disables the affected domain bindings after Cloudflare confirms removal.

Removal waits for deployment work to finish, checks the exact saved provider
scope and ownership, and deletes the balancer before its pools and monitor.
It can be retried after a partial provider failure. The last-healthy-origin
rule applies to rolling withdrawals, not to deliberately taking the whole
regional endpoint offline.

Deleting the environment is a separate operation. It verifies the saved
regional target registrations and provider ownership before deleting the
remaining VPSs. Already retired targets are not deleted again. If cleanup
partially succeeds, a retry confirms which VPSs are already absent and resumes
cleanup before removing the environment.

### Edge drain

After disabling an endpoint, the worker reads the pool back from Cloudflare
until the endpoint shows as disabled, for up to 60 seconds. Cloudflare then
stops sending new requests to it. The worker keeps the origin running for
`Worker:RegionalRouting:EdgeDrainSeconds` (default 30, allowed 5–600) so
in-flight requests can finish, and only then updates or retires it. On a
timeout, a lost healthy replacement or a lost rollout fence, the worker stops
without re-enabling the endpoint or touching the origin. A retry keeps the
intentional withdrawal and repeats the confirmation and wait.

Set the drain window above the application's longest expected request. The
Cloud3 validation runs a continuous public probe through each rolling update
and records any failed request together with the origin that served it.
