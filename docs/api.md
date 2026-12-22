# Selfrun API

Selfrun uses one unversioned first-party namespace: `/api`.
The prelaunch application/environment cutover deliberately removes old product
API routes and identity aliases. Clients and server must be updated together.

- `/api/apps` lists/creates applications with environment summaries.
- `/api/apps/{applicationId}` reads/updates/deletes an application.
- `/api/apps/{applicationId}/environments` lists/creates its environments.
- `/api/apps/{applicationId}/environments/{environmentId}` reads/updates/deletes
  one environment, with ownership and lifecycle checks.
- `GET /api/apps/{applicationId}/environment-power-summary` returns
  `{ environmentId, state }` entries for the app's visible environments. It
  requires `apps:read` for API keys and does not check sleep readiness or DNS.
  An environment with no saved sleep settings has state `awake`.
- The environment response includes its sleep policy and power state. The same
  route accepts revision-checked `sleep.policy` updates; manual operations use
  `POST /api/apps/{applicationId}/environments/{environmentId}/sleep` and
  `/wake`. Policy changes require `apps:write`; sleep and wake require
  `deployments:create`.
- Sleep status distinguishes `policyEligible` / `policyIneligibleReason` from
  `manualSleepReady` / `manualSleepIneligibleReason`. A retained-address
  environment can be eligible to enable its policy before its address has
  been reserved, while immediate sleep remains unavailable until it is ready.
- An asleep environment's `runtimeObservation` is `unavailable`, with
  `connected: false`, `stale: false` (intentional unavailability, not an aged
  observation), and zero current service counts. Historical `observedAt` and
  `lastSeenAt` timestamps remain available; stored observations are not deleted.
- Deployment admission retains retired server registrations as history, not
  current placement. Deploying an asleep environment queues one deployment-linked
  wake; ambiguous current registrations or mismatched placement still reject
  admission.
- `/api/environments/{environmentId}` returns the runtime descriptor used by
  operational clients. Its telemetry, logs, storage and image actions use the
  same explicit environment identity. Plan and preview actions also target this
  environment resource; they do not resolve application aliases.
- Other product resources use `/api`, including providers, plans, deployments,
  secrets, runtime ingestion, registry credentials and CLI authentication.

Anonymous `GET /api/instance` returns `product`, `protocolVersion` and `appDomain`. The product value is `selfrun`.
Packaged servers additionally report `serverVersion`, `sourceRevision` and
`cliCompatibility` from verified release metadata. Compatibility includes the
protocol, optional half-open version interval and explicit source revisions;
it does not imply that CLI and server versions match. Source builds without
release metadata leave these additional fields null. See the
[server release contract](../packaging/server/README.md).

## Managed DNS credential

The Cloudflare zone and API token used for managed application DNS are one
instance-level credential. Only the installation owner organization (the
organization created by setup) can use these endpoints. Reads require
`OrganizationAction.ReadProviders` and changes `ManageProviders`; API keys need
the matching provider scopes. The token is write-only: it is stored in OpenBao
and never returned, logged or audited.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/instance/managed-dns` | `{ configured, provider, zoneId, zoneName, source, validationStatus, lastValidatedAt, revision, ownerOrganizationId }`. `source` is `stored`, `legacy_configuration` or `none`. `ownerOrganizationId` is the installation owner organization, so clients can tell which of the caller's organizations manages the credential. PUT and validate return the same shape. |
| `PUT /api/instance/managed-dns` | Body `{ zoneId, apiToken, revision? }`. `revision` is required once a credential is stored; a stale value returns `409 revision_conflict`. The token is validated with Cloudflare before storage: the zone ID must be 32 hexadecimal characters, the zone must be readable, its name must equal or be a parent of the managed application domain, and DNS records must be listable. A failure returns `400 managed_dns_invalid` and stores nothing. A new generation replaces the previous one, which is deleted after a short delay. |
| `POST /api/instance/managed-dns/validate` | Revalidates the stored credential and records `validationStatus` and `lastValidatedAt`. An invalid credential is recorded as `invalid`, kept and reported with `400 managed_dns_invalid`. Without a stored credential: `404 managed_dns_not_configured`. |
| `DELETE /api/instance/managed-dns` | Returns `204`. Refused with `409 managed_dns_in_use` while a sleep-enabled or not-awake environment uses `dynamic` addressing. Removes the reference and deletes the secret; an unreachable secret store leaves a durable cleanup intent. |

If Cloudflare cannot be reached during validation the endpoints return
`503 managed_dns_validation_unavailable`. If OpenBao is unavailable they
return `503 managed_dns_credentials_unavailable`. Audit events:
`managed_dns.configured`, `managed_dns.rotated`, `managed_dns.validated` and
`managed_dns.removed`. Host operators can store the same credential with the
[managed DNS import command](self-hosting.md#managed-dns-credential).

Application creation accepts nested `initialEnvironment` configuration. Unknown
flat creation fields are rejected. Configuration `appId` is a canonical
application ID. Deployments require environment selection when multiple active
persistent environments exist. No client retries against an older API, resolves
runtime IDs as application aliases, or implicitly chooses the dashboard default
for CLI deployment.

Every request retains organization authorization and resource ownership checks.
Browser users authenticate through instance-local Kratos and opaque API sessions;
existing users require explicit host-side identity binding, never email adoption.
Summary reads
select only the latest non-asset deployment and active domains; no full history
graph or response cache is needed.

Docker Registry, OTLP, OpenBao, Loki and provider version identifiers belong to
those external protocols and remain unchanged. They are not parallel Selfrun
product APIs. Stored migration metadata preserves existing resources without
publishing identity-resolution aliases.

## Cloudflare connection

The dashboard manages one Cloudflare API token for the image relay and
[managed DNS](#managed-dns-credential) at `/api/instance/cloudflare`. The same
owner organization, permission and scope rules apply. Reads need
`ReadProviders`; changes need `ManageProviders`. Every endpoint returns the
full status:

```json
{
  "ownerOrganizationId": "org_…",
  "token": { "stored": true, "source": "stored", "status": "connected", "checkedAt": "…", "revision": 3 },
  "accounts": [{ "id": "…", "name": "…", "r2Available": true, "r2Reason": "available", "r2ErrorCode": null, "r2ErrorMessage": null }],
  "zones": [{ "id": "…", "name": "example.com", "coversManagedDomain": true, "dnsAvailable": true }],
  "managedDomainSuffix": "apps.example.com",
  "dns": { "enabled": true, "source": "stored", "zoneId": "…", "zoneName": "example.com", "validationStatus": "valid", "lastValidatedAt": "…" },
  "relay": { "source": "cloudflare", "enabled": true, "effective": true, "registryEnabled": true, "accountId": "…", "bucket": "selfrun-relay-…", "validationStatus": "valid", "validationError": null, "lastValidatedAt": "…", "revision": 2, "endpoint": "https://….r2.cloudflarestorage.com" }
}
```

`token.status` is `connected`, `invalid`, `account_required` or `unreachable`.
Accounts and zones come from Cloudflare discovery, cached for ten minutes per
token generation. `r2Reason` is `available`, `r2_not_enabled` (Cloudflare code
10042: the account has no R2 subscription), `permission_missing`,
`account_not_found`, `unavailable` (Cloudflare failed or was unreachable) or
`refused`; `r2ErrorCode` and `r2ErrorMessage` are Cloudflare's, when it sent
them. `relay.source` is `installer`, `cloudflare` or `none`; an
installer relay is read-only. `relay.validationError` is the error code of the
last failed validation.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/instance/cloudflare` | Returns the status. |
| `PUT /api/instance/cloudflare/token` | Body `{ apiToken, accountId?, revision? }`. `revision` is `token.revision` once a token is stored. Verifies and discovers the token, then stores it in OpenBao. `accountId` is needed only when Cloudflare lists no account for an account API token (`400 cloudflare_account_required`). A new token revalidates the relay and managed DNS in effect. |
| `DELETE /api/instance/cloudflare/token?revision=` | Switches the relay off and deletes the token. Refused with `409 managed_dns_in_use` like the managed DNS DELETE. |
| `PUT /api/instance/cloudflare/dns` | Body `{ enabled, zoneId?, revision }` with `token.revision`. On: validates the zone with the stored token (`400 managed_dns_invalid`). Off: clears the zone and keeps the token. |
| `PUT /api/instance/cloudflare/relay` | Body `{ enabled, accountId?, revision? }` with `relay.revision`. On: selects the account with R2 access (`accountId` chooses one when several have access), creates or adopts the bucket, applies the lifecycle rule and probes S3 with the derived keys before saving. Off: stops relay plans and discovery immediately; allowed while the installer relay is configured or the registry is disabled. |
| `POST /api/instance/cloudflare/check` | Repeats discovery and revalidates managed DNS and the relay in effect. |

`/api/instance/managed-dns` stays available for the installer and CLI import
path. While the relay is in effect, its DELETE clears the zone but keeps the
token, and returns `409 cloudflare_token_in_use` for a token without a zone.

Error codes:

- `400`:
  - `cloudflare_token_invalid`
  - `cloudflare_token_inactive`
  - `cloudflare_token_required`
  - `cloudflare_account_required`
  - `cloudflare_account_invalid`
  - `cloudflare_zone_required`
  - `cloudflare_r2_permission_missing`
  - `cloudflare_r2_not_enabled`
  - `cloudflare_r2_bucket_invalid`
  - `cloudflare_r2_bucket_unavailable`
  - `cloudflare_r2_lifecycle_failed`
  - `cloudflare_r2_storage_probe_failed`
  - `managed_dns_invalid`
- `409`:
  - `revision_conflict`
  - `image_relay_externally_managed` (`Registry:Relay:Enabled` is set)
  - `image_relay_registry_disabled`
  - `managed_dns_in_use`
  - `managed_dns_legacy_configuration` (managed DNS uses a token from server
    configuration; store the managed DNS credential through the API first)
- `503`:
  - `managed_dns_validation_unavailable` (Cloudflare is unreachable)
  - `cloudflare_credentials_unavailable` (OpenBao is unavailable)

Audit events:

- `cloudflare.token_stored`, `cloudflare.token_rotated`
- `image_relay.account_selected`
- `image_relay.enabled`
- `image_relay.enabled_bucket_created`
- `image_relay.validated`
- `image_relay.disabled`

Responses, logs and audit details never include the token or the derived S3
keys.

## Regional placement

`GET /api/environments/{environmentId}/placements` (`apps:read`) returns
`{ revision, placements }` in failover order. An untouched environment returns
revision `0` and an empty list. Each placement includes its ID, name, desired
count, plan ID/revision, provider account/type, region, SKU, image and build
platform. `PUT` replaces the list with
`{ revision, placements: [{ name, planId, planRevision, desiredCount }] }`.
It requires both `apps:write` and provider management in the installation owner
organization. Use the returned revision and current plan revisions; stale writes
return `409 revision_conflict`. Names are unique ignoring case, each plan can
occur once, and capacity is limited to eight placements, 1–16 servers per
placement and 32 total. An empty list clears placements only before targets exist.

Saving placement changes only database configuration. It does not provision
servers, validate a load-balancing subscription or alter traffic. Until onward
worker and traffic integration, the deployment, build preparation, redispatch
and asset publish endpoints return `409 regional_deployment_unavailable` for
configured environments. Environments with no configured placements retain
single-host behavior. Regional release admission requires registry-backed
services explicitly declaring `workload: "stateless_http"` (including private
HTTP services); source artifacts, local databases, writable volumes, sleep and
hostnames outside the validated managed zone are unsupported.

`GET /api/deployments/{deploymentNumber}/targets?organizationId={id}` requires
`deployments:read` and returns per-target release status with the immutable
placement/provider mapping and current serving deployment and health (`unknown`,
`healthy` or `unhealthy`). Single-host deployments return an empty list; their
original IDs and numbers are unchanged.

## Resource search

Authenticated `GET /api/search?organizationId={id}&q={name}&limit=20` searches
visible names in one organization. It uses the same `ReadApps` authorization as
the application list: organization membership for browser sessions and
`apps:read` plus a matching organization for API keys. Anonymous requests return
401; insufficient access returns 403. `q` is trimmed and must contain 1–100
characters; `limit` defaults to 20 and must be 1–50. Invalid bounds return 400
(`search_query_invalid`), not silently truncated results.

The response is an array of:

```json
{
  "type": "service",
  "id": "env_123/web",
  "name": "web",
  "applicationId": "app_123",
  "applicationName": "Shop",
  "environmentId": "env_123",
  "environmentName": "production",
  "serviceName": "web"
}
```

`type` is `app`, `environment` or `service`. App IDs and environment IDs are
their persisted resource IDs; a service ID is `{environmentId}/{serviceName}`,
not a deployment-service row ID. Consumers use the separate identity fields
rather than splitting the composite ID. Apps have null environment/service
fields; environments have null `serviceName`. Parent names and identities
distinguish duplicate names. Matching is case-insensitive, with exact matches,
then prefixes, then substrings. Each resource query is bounded before a final
deterministic rank/name/type/parent/identity sort and a combined `limit` cap.
There is no pagination or guaranteed minimum per group.

Applications come from `Applications`; environments come from `Apps` joined
to their application, excluding internal environments. Service identity is the
distinct, case-sensitive `DeploymentServices.Name` per environment across
succeeded, non-asset deployments. This matches the active-name union used by
`DeploymentServiceSetService` and `/api/domains/services`: partial deployments
retain untouched service names. Failed-only, pending-only and asset-only service
names and secrets-management-only definitions are not inventory services.
Search projects only IDs and visible names; it never loads service configuration,
secret JSON, runtime observations, provider responses or deployment-history
graphs.

Dashboard destinations are `/apps/{applicationId}` for apps,
`/apps/{applicationId}/environments/{environmentId}/overview` for environments,
and the same environment's `/services?service={encodedName}` for services.
The latter expands and focuses the matching service disclosure, clearing local
collection filters if they hide it. It does not pick a service in another
environment or invent a deployment destination.

No migration or external search infrastructure is added. Existing organization,
application/environment and deployment-service relationship indexes constrain
joins; lowercase substring matching and distinct service-name selection can
still scan an organization's persisted history. The endpoint makes three bounded
metadata reads and materializes at most `3 * limit` candidates, not a full
history graph. A persisted inventory-name index or PostgreSQL trigram index
should be considered only after measured query plans justify the write/storage
cost; search is not a runtime-status source.

## Deployment detail

`GET /api/deployments/{number}/events` and `/logs` accept an inclusive ISO 8601
`since` timestamp for deployment events and build logs. Incremental deployment
streams return at most 1,000 rows, in timestamp and ID order. To continue a
full page, set `since` and `afterId` to the last row's timestamp and ID; use
that exclusive position only within the current poll. Deduplicate rows by ID
across polls, including rows that share the same timestamp.

Logs also include runtime output observed from five minutes before deployment
creation until two minutes after completion (or two minutes after the current
time for active deployments). A regular read includes the newest 500 runtime
rows in that window. `runtimeSince` reads the newest 2,000 at or after the
given timestamp minus two minutes, still within the deployment window. Replay
can recover delayed samples within that overlap, subject to the row cap.
Incremental log rows carry a `runtime` boolean so clients can track the two
streams separately. A log continuation with `afterId` and no `runtimeSince`
returns only the deployment stream. `limit` can lower each incremental cap.

Without either timestamp the response is an array with the original fields and
the full deployment event or build log history. Logs can opt into the `runtime`
boolean on a full read with `includeRuntimeFlag=true`. The dashboard keeps the
newest 500 runtime rows separately from deployment history, replaces that tail
when the incremental runtime cap is hit, and refreshes it with one full read
after seeing a terminal status.

## Deployment history

`GET /api/deployments` returns an array of the latest 100 deployments. Legacy
`all=true` is capped at 200. For older history, use `GET /api/deployments/page`
with the same organization and optional app, application or environment scope.
It returns `{ deployments, nextCursor }`; `limit` defaults to 100 and is
clamped to 1–200. Pass `nextCursor` as `before` with the same scope to continue,
or stop when it is `null`. Deployments are ordered by creation time, then ID,
both descending.

Pages are not a snapshot. A head refresh discovers newer deployments; records
inserted late behind a previously traversed boundary may require reloading.
The dashboard refreshes only the first page and keeps older loaded rows while
the new page overlaps them. A disjoint head with more results restarts paging
from the new first page.
Dashboard search, filters, counts and sorts apply to the loaded rows.

## Runtime log ingestion

`POST /api/runtime/ingest/logs` scopes records to the runtime server identified by
its bearer token. A log is identified by its source, cursor and observed
timestamp within that server. Replaying a retained log or sending it more than
once in a batch does not write another row. `accepted` counts newly written
rows, `rejected` counts records from sources not allowed for the deployment, and
`lastAcceptedCursorBySource` acknowledges the last eligible cursor in request
order for each source, including duplicates. An invalid request fails validation
as a whole.

## Environment sleep

`GET /api/apps/{applicationId}/environments/{environmentId}` includes `sleep`:
the `policy` (`sleepAfterMinutes`, `httpTrafficIsActivity`, and `revision`),
power `state`, activity timestamps, `sleepsAt`, eligibility, derived
`addressMode`, retained-address and snapshot summaries, the latest power
`operation`, and any `lastError`.

PATCH accepts a nested policy with the current revision:

```json
{
  "sleep": {
    "policy": {
      "enabled": true,
      "sleepAfterMinutes": 120,
      "httpTrafficIsActivity": true,
      "revision": 0
    }
  }
}
```

Omitted policy fields keep their current values. `enabled: false` or
`sleepAfterMinutes: null` disables sleep. Enabling without a timeout defaults to
120 minutes on first enable and keeps the existing timeout on later enables.
Timeouts range from 30 to 43,200 minutes. A stale revision returns
`409 sleep_policy_revision_conflict`; invalid values return
`400 sleep_policy_invalid`. In retained address mode, policy enable reserves the
address before saving the policy, and a failed reservation returns
`address_reservation_failed`.

`POST .../sleep` requests immediate sleep and returns `202` with the queued
operation, or `409 environment_sleep_ineligible` / `environment_power_busy`.
`POST .../wake` accepts an optional `{ "keepAwakeMinutes": 240 }` body (30–1,440
minutes). It returns `202` with the wake operation, or `200` with the sleep
state after recording keep-awake activity when the environment is already
awake. A wake request joining a queued/running wake returns that operation.
Every accepted wake request records the keep-awake deadline from the request
time, extending any later existing deadline; it remains in effect after the
wake completes, so idle sleep waits for it.
A retry after a committed restore requeues the exact acknowledged wake operation
when its current snapshot, registration, runtime and verified SSH pin still
match. The worker revalidates snapshot, provider-operation and volume ownership;
it does not recreate the server or reset SSH trust. A later failed restore-only
attempt does not hide this operation. Conflicting or ambiguous placement is
rejected. A terminal failed/canceled deployment is detached, not revived; a new
deployment may own the resumed wake.
When sleep is already running, wake is durably queued behind it and returns
`202`; when sleep is queued but the environment is still awake, the keep-awake
request prevents that sleep from reaching provider power-off. If that sleep
rolls back and leaves the original server running, the queued wake completes
without a restore and any deployment that requested it stays queued.
Creating or manually dispatching a deployment for an asleep environment queues
or joins a deployment-triggered wake. The deployment remains queued until the
restore, service-health check, and required managed-DNS propagation complete.
Sleep eligibility reasons include `provider_server_identity_mismatch` (the
registered provider server matches neither its Selfrun nor its Minicloud-era
identity), `provider_server_adoption_unsupported` (a server without the Selfrun
identity on a provider that cannot report it) and
`environment_runtime_layout_unsupported` (a Minicloud-era server, which must be
reprovisioned on a Selfrun-managed server to sleep). The worker records these at
the first sleep attempt; saving an enabled or changed policy clears the first two
for a re-check, and enabling a policy on a Minicloud-era server fails with
`environment_runtime_layout_unsupported`. Failed sleep operations report the same codes, and
`environment_server_registration_invalid` when the environment's server
registration is inconsistent.
Permanent restore failures fail the linked deployment with
`environment_wake_failed`; transient provider and DNS failures remain queued for
idempotent retry.
Sleeping or waking environments reject server-dependent operations with
`environment_asleep` or `environment_waking` and a wake hint.

## HTTP activity observations

`POST /api/runtime/ingest/status` accepts optional `httpRequests` entries
containing only a configured `hostname` and its `lastRequestAt` timestamp.
The agent excludes Selfrun health probes and unknown hosts locally; ingestion
also checks the hostname against the runtime's current configured routes and
ignores missing observations, observations older than one minute, and future
observations beyond the five-minute clock-skew allowance. In-skew future times
are clamped to receipt time. This signal is stored in the environment sleep
record regardless of `httpTrafficIsActivity`; it updates idle activity only
when that policy setting is enabled. Request paths, headers, bodies, and client
addresses are not included.

## Browser accounts

The dashboard uses credentialed requests only to its configured API origin.
Session cookies are Secure, HttpOnly and host-only. Session and CSRF secrets are
not stored in browser storage. `/api/me` retains its existing organization
membership response for both browser users and authorized machine credentials.

Browser authentication always checks the local session. The API can reuse a
successful Kratos check for up to 30 seconds, including during an outage. Local
sign-out and revocation are immediate; revocation performed directly in Kratos
may take up to 30 seconds to be reflected. If the local session is valid but
Kratos is unavailable and has no valid cached result, authentication returns
`503 auth_unavailable`.

| Route | Behavior |
| --- | --- |
| `GET /api/account/capabilities` | Password, passkey (`passkey`), Google, and email-recovery availability, whether **Keep me signed in** is offered (`keepSignedIn`), and authoritative `required`, `ready` or `blocked` bootstrap state. |
| `GET /api/account/session` | Browser user ID, absolute/idle expiry, `renewAfter`, `keepSignedIn` (this session) and `keepSignedInPreference` (sign-in default), and the session-bound CSRF token. Reading the session does not extend it. |
| `POST /api/account/session/renew` | Explicit activity renewal. Inside the renewal window (`renewAfter`), extends the idle expiry (and the upstream Kratos session) up to the absolute expiry; earlier calls return the session unchanged. Never rotates the cookie or CSRF token and never restores a revoked session. The extension commits only if the session is still the one this cookie authenticated; see [session renewal](#session-renewal). `401` if it ended meanwhile, `503 auth_unavailable` on a Kratos outage, `409 session_conflict` if it kept changing concurrently (retry). |
| `PUT /api/account/session/preference` | Body `{keepSignedIn}`. Stores the user's preference and applies it to the current session's limits and cookie persistence, under the same commit-time checks as renewal. `409 keep_signed_in_unavailable` when the operator disabled the option; `401` if the session ended meanwhile or the standard limits already end it. |
| `POST /api/account/logout` | Revoke the browser session and Grafana access; clear authentication cookies without revoking API keys. |
| `GET /api/account/flows/{kind}/browser` | Start `login`, `settings`, enabled `recovery`, or session-bound `reauthentication`; `returnTo` must be a same-dashboard relative path. |
| `GET /api/account/flows/{kind}?id={uuid}` | Read an existing matching form. |
| `POST /api/account/flows/{kind}?flow={uuid}[&keepSignedIn=true]` | Submit the form once; return a sanitized form or rotated browser-session metadata, never a session-cookie secret. |
| `POST /api/account/flows/{kind}/oidc?flow={uuid}&returnTo={path}[&keepSignedIn=true]` | Optional Google only (`login` or `settings` link). Body `{csrf_token, provider:"google"}`; returns `{provider, redirectUrl}` for explicit top-level navigation. |
| `GET /api/account/oidc/self-service/methods/oidc/callback/google` | Fixed provider callback. Completes the pending flow and answers `303` to the dashboard's `/sign-in/continue`. |

Settings and other cookie-authenticated mutations require exact dashboard Origin
and `X-Selfrun-CSRF`. Initial login/recovery submissions instead require exact
Origin and the Kratos form's CSRF field/cookie. Browser credentials never replace
machine authentication: explicit bearer credentials take precedence, including
invalid bearers. CLI approval still requires explicit human consent and
organization API-key-write permission.

For password and passkey changes, a successful settings submission rotates the
current browser session and revokes older browser and Grafana sessions. If the
password is rejected (`400 auth_password_rejected`), choose a different password
and retry the form. For `410 auth_flow_expired`, start a new settings form. For
`403 session_refresh_required`, explicitly confirm identity through the
session-bound `reauthentication` flow (or log out and sign in again), then start
a new settings form. This also applies when Kratos rejects its browser cookie
while the independently validated Selfrun session remains active: the remembered
Selfrun cookie can survive a browser restart that discards Kratos's session
cookie. Settings start/read, submission and provider-link requests all return
this actionable error for an upstream `401`; an invalid local session still
returns `401 unauthenticated`. The API does not expose Kratos redirects or
resume the previous submission. Identity confirmation requires the initiating
local session and user, rotates the local cookie and CSRF token, and preserves
the current keep-signed-in choice. Re-enter and explicitly submit any change.

In the dashboard, **Settings** is at the bottom of the main sidebar above the
user information. Its account page links to **GitHub** and **API Keys** for the
selected workspace; existing `/settings/github` and `/settings/api-keys` deep
links and role-based permissions are unchanged.

### Session renewal

A renewal reads the session, extends the upstream Kratos session if needed, and
then commits the new idle deadline with one conditional update. The update
applies only if, at commit time, the row still has the request cookie's token
hash, is not revoked, and still has the persistence flag, absolute expiry, idle
deadline and last renewal time that the request read. Eligibility is
re-evaluated with the commit-time clock: the idle deadline and absolute expiry
have not passed and the session is inside its renewal window. The new deadline
is capped by the absolute expiry and by the upstream session's expiry.

- **Competing renewals** of one session coalesce. One request extends it; the
  others see that the renewal window has moved and return the already-renewed
  session unchanged with `200`. The local session is extended once. Kratos sets
  its expiry from the time of each extension rather than adding to it, so a
  repeated upstream extension does not lengthen the session.
- **Preference changes** use the same conditional update. Whichever commits
  first wins; a renewal that loses re-reads the session and applies the current
  policy.
- **Logout, revocation, rotation and expiry** made while a renewal waits on
  Kratos are never undone. If the session expired, the renewal ends it and
  returns `401`. If this renewal extended the upstream session and the local
  session ended meanwhile (logout, revocation or expiry), the API revokes the
  upstream session again so the late extension cannot keep it alive. This also
  happens when the extension times out or Kratos fails. A new sign-in on the
  same device replaces the token, and an older renewal leaves the new session and
  its upstream session untouched.
- A successful renewal never sets a cookie and keeps the CSRF token.

The dashboard runs one account request at a time per tab and uses a Web Lock so
one tab renews at a time; other tabs adopt its broadcast result. A sign-out
broadcast, a rejected renewal (`401`, or `403` after a rotation elsewhere), or a
network reconnect always triggers a fresh `GET /api/account/session`, queued
behind any request in flight. Only that read signs the tab out. A reconnect
never counts as user activity.

Account responses are not cacheable. Confirmed expiry is 401; authorization denial
remains 403/resource-hiding 404. Identity dependency failures are sanitized 503
`auth_unavailable`, not a logout or a setup transition. Forms have explicit restart
actions and mutations are never automatically replayed.

Public registration is disabled. Email recovery is optional and requires
separate SMTP/integration qualification; password-only use does not depend on
either optional method.

When the dashboard detects an expired sign-in form, it requests a fresh browser
flow. It does not resubmit a password or start a Google redirect automatically;
the user continues sign-in from the new form.

### Optional Google sign-in

Google is off by default (`Kratos:GoogleEnabled=false`). The packaged installer
supports deliberate opt-in through `googleOidc.enabled` and a protected
credential-input file; see [packaged setup](self-hosting.md#optional-packaged-google-oidc).
Configuration enables the option, not a live qualification claim. The current
API has no separate `GoogleQualified` setting. Live Google and separate-origin
HTTPS qualification remain
tracked in [the authentication follow-up](https://github.com/muniperez/selfrun/issues/44).

- **Discovery.** `ui.providers` is present only when Google is enabled and the
  Kratos flow offers it. Each entry is `{id:"google", action, method:"POST"}`;
  `action` is exactly `/api/account/flows/{kind}/oidc?flow={id}`. Upstream OIDC
  nodes are never forwarded, and the ordinary submit route rejects `provider`.
- **Navigation.** The dashboard shows "Continue with Google" or "Link Google
  account" only when both the capability and the provider entry are present.
  A click posts the flow CSRF token to the provider action with the exact
  dashboard Origin (`settings` also needs `X-Selfrun-CSRF`). The API submits
  the Kratos `oidc` method and accepts only Kratos's 422
  `browser_location_change_required` response. Its target must be
  `https://accounts.google.com/o/oauth2/...` on the default port, with no user
  info or fragment. It must have one `client_id`, one `state`,
  `response_type=code`, and a `redirect_uri` equal to this API's fixed callback.
  Anything else returns 503 `auth_unavailable`. The browser, not the API, then
  opens the URL. The API never follows upstream redirects or contacts the
  provider, and it forwards no Selfrun cookie or bearer.
- **Callback.** The provider action sets a 10-minute `__Host-selfrun-oidc`
  cookie. It records the kind, flow ID, a SHA-256 hash of the provider state
  and the validated same-dashboard return path. The callback requires that
  cookie and a matching `state`, then deletes the cookie. It forwards only
  `state` with either `code` or `error` to the Kratos callback, with allowlisted
  flow cookies, including `ory_kratos_continuity`. It then admits only the bound
  identity, as for password login. Settings must match the current browser
  user. The callback redirects to
  `/sign-in/continue?result=success|failed|forbidden|unavailable&kind=...&returnTo=...`.
  On failure, the redirect can include `flow` for the same pending flow. The
  dashboard then re-reads it, or after success returns to the safe path, such
  as explicit CLI consent.

The installer derives `SELFRUN_GOOGLE_OIDC_ENABLED` from the explicit
configuration and Compose passes it to both `Kratos__GoogleEnabled` on the API
and `SELFSERVICE_METHODS_OIDC_ENABLED` on Kratos (both default false).
`SELFSERVICE_METHODS_OIDC_CONFIG_BASE_REDIRECT_URI` is always derived as
`<API_URL>/api/account/oidc`; the resulting Google redirect URI is
`<API_URL>/api/account/oidc/self-service/methods/oidc/callback/google`.
The installer imports only the fixed `google` provider into the protected
`kratos.env` as `SELFSERVICE_METHODS_OIDC_CONFIG_PROVIDERS`, using the bundled
read-only verified-email Jsonnet mapper. Unknown environment/configuration
fields still fail validation; manually adding enable/callback overrides to
`kratos.env` is not supported. Selfrun ships no default client or secret.
Google login admits only identities already bound to a Selfrun user. An
operator first links Google from account settings; public registration stays
disabled. Keep the public API Host intact through the reverse proxy.

### Passkey sign-in and settings

Passkey support is gated by `Kratos:PasskeyEnabled` (default `false` in raw API
options; default `true` in the packaged self-hosting Compose bundle via
`SELFRUN_PASSKEY_ENABLED`) and exposed via `GET /api/account/capabilities` as
`passkey`.

- **Discovery and sanitization.** When `Kratos:PasskeyEnabled` is `true`,
  `login` and `settings` flows include a sanitized `ui.passkey` object rather
  than forwarding raw Kratos `passkey` or `webauthn` nodes (upstream Kratos
  `script` nodes are never forwarded):
  - On `login`: `ui.passkey.loginOptions` contains validated WebAuthn
    `PublicKeyCredentialRequestOptions` JSON derived from Kratos's
    `passkey_challenge`.
  - On `settings`: `ui.passkey.registrationOptions` contains validated WebAuthn
    `PublicKeyCredentialCreationOptions` JSON derived from
    `passkey_create_data`, and `ui.passkey.credentials` lists enrolled passkeys
    (`id`, `displayName`, `addedAt`, `canRemove`).
- **Submission.** The browser executes `navigator.credentials.get` or
  `navigator.credentials.create` directly against the HTTPS dashboard origin and
  submits the serialized JSON response via `POST /api/account/flows/{kind}` with
  exact dashboard Origin, upstream flow CSRF token (`settings` also requires
  `X-Selfrun-CSRF`), `method: "passkey"`, and exactly one of:
  - `passkey_login` (`login` flow only) — verified against Kratos and admitted
    only for an already-bound Selfrun user, respecting `keepSignedIn`.
  - `passkey_settings_register` (`settings` flow only) — enrolls an additional
    passkey and rotates the browser session on success.
  - `passkey_remove` (`settings` flow only) — removes a specific credential ID
    and rotates the browser session on success.
  When passkeys are disabled, or when unexpected/mixed passkey fields are sent,
  the API rejects the request with `400 auth_flow_invalid` without calling
  Kratos.
- **Re-authentication.** When Kratos enforces `privileged_session_max_age` on a
  passkey settings change (`403 session_refresh_required`), the API preserves
  the existing browser session and does not expose Kratos redirects. The
  dashboard offers an explicit in-place re-authentication flow
  (`GET /api/account/flows/reauthentication/browser`, which requests an upstream
  login with `refresh=true`, bound to the active local session) supporting
  either passkey or password confirmation. A successful confirmation opens a
  fresh settings form; it never replays enrollment or removal.
