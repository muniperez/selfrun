# Self-hosting Selfrun

The packaged self-hosting stack is under active development. T40's server
release foundation is merged, but no server images or release bundle have been
published or qualified yet. Do not create a `server-v*` release or expose a
host based on these source assets. Once a versioned release is available, use
its signed installer and release documentation; never build a production host
from a checkout or substitute floating image tags.

The [guided CLI seed](stateless-seed.md#guided-installation) can use explicitly
selected, matching committed source for a **test** installation on a dedicated
Hetzner, DigitalOcean or Vultr VPS. Download a review candidate or publish from a
clean clone. The separate signed option requires an exact compatible published
server release and fails closed if unavailable. Neither path establishes live
provider or host qualification. Domain/public HTTPS access is required; IP-only
access is deferred.

The public control-plane installer, setup flow and coordinated maintenance
now have source implementations. Installation and maintenance have not been
qualified on a real host. The [maintenance guide](server-maintenance.md)
documents `backup`, `upgrade`, `restore`, `restore-confirm` and `transfer`.
These operations fence and drain through the maintenance authority and never
stop accepted work.

`transfer`, and the transfer inside `restore`, revoke an old host only when it
next reaches this database. An old host running on its own restored database
copy, or an unreachable host that still holds live provider credentials, is
**not** stopped. You must shut it down or rotate those credentials yourself.
The independently encrypted recovery-dependency archives (`*-recovery`) are not
full backups. The
[versioned installer/manual guide](server-installer.md) documents exact-release
verification, protected inputs, shared staged Compose operations and resumable
readiness. It is not a claim that a server release exists.
`compose.self-host.yml` is the release-stack
entry point and includes the versioned Compose definition in
`packaging/server/bundle/compose.yml`. It requires an exact release's digest
`images.env`, runtime `server-release.json`, validated host configuration and
root-protected secret files under `SELFRUN_SECRETS_DIR`. The installer will
create and validate this state before starting services. See the [packaged
installation contract](specs/v1.0-self-hosted-installation.md) and [server
release trust/interface](../packaging/server/README.md) for implementation
status and non-negotiable boundaries.

For local development only, start the synthetic PostgreSQL and OpenBao
development services:

```sh
docker compose -f compose.dev.yml up -d postgres openbao openbao-init
```

`compose.dev.yml` uses a disposable OpenBao development root token and must
never be used for a hosted installation. Run the API/dashboard from source using
the commands in the repository [README](../README.md); the production stack's
OpenBao, Kratos and Caddy configuration is separate.

### Local SQLite initialization and upgrades

SQLite is supported for disposable local API development and tests, not the
hosted control plane. Set `Database:Provider` to `Sqlite` and
`ConnectionStrings:Selfrun` to a disposable SQLite connection string. API
startup initializes it when `Database:RunMigrationsOnStartup` is enabled
(enabled by default in Development); the standalone
`dotnet modules/api/bin/Release/net10.0/Selfrun.Api.dll migrate` command
initializes it regardless of that startup switch. Without a configured
connection string, both SQLite paths use `Data Source=selfrun-dev.db`.

Both paths create the current schema and seed rows atomically in an empty
database. Repeating initialization, or opening a database created by
`EnsureCreated` with the same current model, preserves existing rows and does
not rerun seeds. The initializer also installs the SQLite expression indexes
used by runtime status, environment power history, and deployment reads.

Supported populated upgrade prerequisites are the exact SQLite runtime
schemas emitted by the Selfrun API binaries at source revisions
`85f1932619ff0812d342f203a22ceb17830de5e3`, `14bee235cdb6a87965a052e60859d7c1b50608d4`,
`f78e4bcf9b9300ca9570827d85429fe4e221343e`, and the tagged workspace-bearing
release at `7502b06e5f8d378d61245075edbb7d9bc6944e52`, plus the complete
SQLite `EnsureCreated` schema from `feb807325b371d813ffb2613135a16da2426f220`
before T30 identity/session changes. Each runtime schema is recognized by its
full provider-generated `sqlite_schema` fingerprint; generated partial
combinations of columns are not accepted as historical prerequisites. The
`feb8073` regression fixture at
`modules/tests/Selfrun.Tests/Fixtures/Sqlite-feb8073.sql` freezes its complete
provider-generated schema.

The `feb8073` conversion runs explicit transformations in a single writer
transaction. It preserves internal user and organization IDs, memberships,
API/runtime credential hashes, applications, environments, secrets and
deployment children. It adds current tables and seeds only newly introduced
tables, initializes SSH selection as `none`, backfills deployment numbers by
organization and UTC day with timestamp/ID ordering, retires `firebase_uid`,
and leaves new Kratos bindings null. It does not recreate owners or import
passwords. Existing operators require the explicit verified
[`bind-operator`](bootstrap.md) procedure; schema migration alone does not
admit browser login.

The tagged workspace-bearing release uses its own exact runtime fingerprint.
Only fully retired workspaces are accepted; their tables and data are preserved
while the Selfrun identity columns are migrated.

Optional `__EFMigrationsHistory` is retained unchanged when its table schema
matches EF's SQLite history table and its entries form a known contiguous
migration prefix. History is not used as proof of the source schema and
PostgreSQL migration SQL is never replayed on SQLite. Unknown schemas, extra
objects, unknown/incomplete history, invalid relationships or failed
conversions are rejected without committing schema or row changes. Both
entry points support an idempotent retry after successful upgrade.
Other historical schemas need separately verified conversions; do not delete
populated databases or falsify their migration history to bypass rejection.

PostgreSQL remains the hosted database and continues to use its existing
migrations, drift checks and standalone migration state safeguards.
The worker compacts runtime status snapshots at startup and hourly. For each
runtime server it keeps the newest observation and the newest receipt (one row
if they match), including for offline servers. Existing history is pruned in
batches of at most 5,000 rows, not inside the database migration.

Server containers expose only the dashboard/API behind Caddy on TCP 80/443.
PostgreSQL, OpenBao and Kratos administration stay on the private Compose
network. Database credentials, encryption keys, OpenBao AppRole material and
deployment SSH keys are mounted from protected files, not image build
arguments or public dashboard configuration. OpenBao recovery material and
encrypted backups must remain independently recoverable off-host; container
restart is not a substitute for an unseal or recovery procedure.

## Stack reference

This section describes the source bundle consumed by the installer and its
manual staged primitives. It is not yet a qualified installation procedure.

### Operator inputs

The bundle reads these values from the release environment. The image
references (`SELFRUN_*_IMAGE`) come from the generated, digest-pinned
`images.env`.

| Variable | Purpose |
| --- | --- |
| `API_URL` | Public HTTPS API origin, such as `https://api.cloud.example.com`. |
| `CONSOLE_URL` | Public HTTPS dashboard origin. It is also used for CORS, the exact-origin CSRF check and Kratos return URLs. |
| `API_HOSTNAME`, `CONSOLE_HOSTNAME` | The Caddy site hostnames for the API and dashboard. These are also reserved from app routing. |
| `APP_DOMAIN` | The managed application domain suffix. |
| `MANAGE_DNS_RECORDS` | Optional. Defaults to `false`. Explicit installer opt-in requires the [protected Cloudflare configuration](server-installer.md#optional-managed-application-dns). |
| `Registry__*` | Set by the bundle for the [private image registry](#private-image-registry); not operator inputs. `Registry__PublicUrl` is `API_URL`. |
| `Registry__Relay__*` | Set only when `registryRelay.enabled` is explicitly selected. Relay settings are shared by API and worker; access-key and secret-key values are mounted from protected files. |
| `SELFRUN_SOURCE_URL` | Optional. The public source link shown in the dashboard. |
| `SELFRUN_GOOGLE_OIDC_ENABLED` | Defaults to `false`; the installer derives it only from explicit `googleOidc.enabled`. Shared API/Kratos switch, not a qualification assertion. |
| `SELFRUN_EMAIL_RECOVERY_ENABLED` | Unset by default; set to `true` only when the verified installer selects `compose.email-recovery.yml` for an explicit first-install `emailRecovery.enabled` opt-in. Basic password installs need no SMTP configuration. |
| `SELFRUN_PASSKEY_ENABLED` | Defaults to `true`. Shared API/Kratos switch for WebAuthn passkey sign-in and account-settings management. |
| `SELFRUN_PASSKEY_RP_DISPLAY_NAME` | Optional WebAuthn relying-party display name shown by browsers during passkey prompts. Defaults to `Selfrun`. |
| `SELFRUN_PASSKEY_RP_ID` | Optional WebAuthn relying-party ID. Defaults to `CONSOLE_HOSTNAME`; when overridden, must equal `CONSOLE_HOSTNAME` or be a dot-separated parent domain suffix. |
| `SELFRUN_PORTAL_KEEP_SIGNED_IN_ENABLED` | Defaults to `true`. Offers the per-user **Keep me signed in** option; when `false`, existing remembered sessions follow the standard limits. |
| `SELFRUN_PORTAL_STANDARD_IDLE_MINUTES`, `SELFRUN_PORTAL_STANDARD_MAX_MINUTES` | Dashboard inactivity timeout and absolute lifetime for standard sessions. Default `120` (2 hours) and `720` (12 hours). |
| `SELFRUN_PORTAL_REMEMBERED_IDLE_MINUTES`, `SELFRUN_PORTAL_REMEMBERED_MAX_MINUTES` | Same limits for **Keep me signed in** sessions. Default `10080` (7 days) and `43200` (30 days). |
| `SELFRUN_KRATOS_SESSION_LIFESPAN` | Upstream Kratos session lifespan, default `10080m`. Keep it at least the longest enabled idle timeout; the installer derives it. |
| `SELFRUN_SECRETS_DIR` | Root-owned directory (`0700`) holding the files below. |
| `SELFRUN_INSTALLATION_ID` | Persistent non-secret installation identity from host metadata, shared by API and bootstrap inputs. Never regenerate it on restart. |
| `SELFRUN_HOST_ID` | Optional non-secret host-local maintenance identity from `<root>/host-id`, written by the packaged maintenance tooling and never backed up. Leave empty for manual Compose; `transfer` binds the maintenance authority to it. |
| `OPENBAO_ROOT_TOKEN_FILE` | Used only by the `openbao-configure` maintenance service. Unset during normal operation. |

Caddy serves the dashboard SPA from the read-only `dashboard-assets` volume.
The dashboard image publishes assets to that volume and exits successfully; it
does not run a web server. A new build publishes hashed assets before switching
the HTML entry point and retains the previous build's assets for open tabs.
Caddy serves `/runtime-config.json` with `no-store` using only the public,
installer-validated `API_URL`, `APP_DOMAIN` and `SELFRUN_SOURCE_URL`. The same
dashboard image works on any installation without a rebuild.

### Protected files

Create each file under `SELFRUN_SECRETS_DIR` with mode `0600`, using
independent random values:

- `postgres-admin-password`, `app-db-password`, `kratos-db-password`
- `secret-encryption-key`
- `registry-signing.key`, `registry-signing.crt` and `registry-http-secret`:
  the [private image registry](#private-image-registry) token-signing key pair
  and backend HTTP secret. The installer creates them once, or the first
  upgrade to a release that bundles the registry does, and never regenerates
  them. Only the API and worker receive the private key; the registry receives
  the certificate and HTTP secret.
- `registry-relay-access-key-id` and `registry-relay-secret-access-key`: only
  for an explicitly enabled image-upload relay. Imported from the protected
  `registryRelay.accessKeyIdFile` and `registryRelay.secretAccessKeyFile`
  inputs, then mounted read-only into API and worker. Never place either value
  in `images.env`, configuration, command arguments or logs.
- `kratos.env`: credentials only. See `secrets.env.example`. The `DSN`
  password must match `kratos-db-password`, URL-encoded. Explicit Google opt-in
  also imports the single fixed Google provider JSON here, and explicit
  first-install email/code recovery opt-in imports `COURIER_SMTP_*` settings
  from the protected `emailRecovery.smtpFile` input; basic password installs
  require neither. Never dump this file or a rendered Compose environment into
  logs.
- `openbao-server.crt`, `openbao-server.key` and `openbao-ca.crt`: a private CA
  and a server certificate whose SAN includes `openbao`. The API and worker
  trust this CA only for OpenBao, and public HTTPS keeps the system trust store.
- `openbao-approle/role-id`, `openbao-approle/secret-id`: written by
  `openbao-configure`.
- `deploy-ssh-public-key`, plus `ssh/deploy-key` and an optional
  `ssh/host-pins` override file. See [SSH host-key trust](#ssh-host-key-trust).

### Private image registry

Every bundle installation runs a private OCI registry (`registry` service,
pinned as the `registry` dependency in `server-release.json`). It is what
`selfrun deploy --build-mode local` pushes to, and deployed applications pull
their images from it by digest.

- The registry has no published port. It listens on `registry:5000` on the
  private Compose network, and only the API gateway reaches it.
- Clients use the API hostname: the API serves `/v2/` and
  `/api/registry/token`, and Caddy's existing API site already proxies every
  path to the API. `Registry__PublicUrl` is `API_URL`, so image references look
  like `api.cloud.example.com/<repository>@sha256:...`.
- The registry accepts only tokens signed by the API with
  `registry-signing.key` and verifies them with `registry-signing.crt`.
- Data is stored under `registry/` in the existing `artifacts` volume
  (`Registry__StoragePath=/var/lib/selfrun/artifacts/registry`). Coordinated
  backups already capture that volume and pause the registry while copying
  it, so restores bring back the images that deployments reference.

**Disk impact.** The registry image itself is small (under 100 MB). Stored images use the
`artifacts` volume on the Docker data disk. The API refuses image uploads
when free space on that disk would fall below the larger of
`Registry__MinFreeBytes` (default 10 GiB) or 15% of the disk. On a 75 GB disk
that floor is about 11.3 GB, so a small VPS still installs (the installer
needs 10 GiB free) and uploads stop before the disk fills. Registry data also
adds to every coordinated backup's size. The backup destination must hold the
encrypted copy, but backup only checks for 2 GiB free before it starts. The installer does not schedule registry garbage
collection; plan disk for retained image versions.

### Optional image-upload relay

The relay is off by default. When it is on, the CLI uploads local image blobs
to S3-compatible object storage. The control plane downloads and verifies them
before importing them into its private registry. Deployments continue to pull
from that private registry. Image contents therefore pass through the
object-storage provider. Relay objects are not encrypted client-side, so the
provider can process and store the image data. Do not use the relay for images
whose contents must be hidden from that provider. It imports into the bundled
[private image registry](#private-image-registry).

There are two ways to turn it on:

- **Dashboard (Cloudflare R2, recommended):** an owner or admin of the
  installation owner organization saves a Cloudflare API token in
  **Settings** → **Cloudflare** and switches on **Upload images through
  Cloudflare R2**. The optional **Connect Cloudflare** step after setup shows
  the same form. No restart is needed. See
  [Cloudflare connection](#cloudflare-connection).
- **Installer (any S3-compatible store):** the advanced `registryRelay`
  installer settings below. When `registryRelay.enabled` is set, it takes
  precedence and the dashboard shows the relay as **Configured by the server
  installer**, read-only.

#### Cloudflare connection

One stored Cloudflare API token serves the image upload relay and
[managed DNS](#managed-dns-credential). Create a Cloudflare API token with:

- **Account → Workers R2 Storage → Edit** — for the image upload relay
- **Zone → Zone → Read** and **Zone → DNS → Edit** (for your app domain's
  zone) — for managed DNS

Account API tokens (`cfat_…`) and user API tokens (`cfut_…`) both work.
Include only the permissions for the features you want. The settings page links
to Cloudflare's
[token templates](https://developers.cloudflare.com/fundamentals/api/how-to/account-owned-token-template/)
with these permissions pre-selected.

Saving the token checks it with Cloudflare and discovers what it can use:

- Accounts from `GET /accounts`, plus the accounts of readable zones. A token
  that has R2 access in an account makes the relay available. If Cloudflare
  lists no account for an account API token, the page asks for its account ID.
  When Cloudflare refuses R2, the page shows its reason. R2 must be enabled on
  the account (**R2 Object Storage** in the Cloudflare dashboard); otherwise
  Cloudflare returns code 10042 even when the token has the permission.
- Zones from `GET /zones`. A zone that is the app domain or one of its parents,
  with readable DNS records, makes managed DNS available. An empty or refused
  zone list is not an error; managed DNS then shows which permission to add.
- The token ID, from `/user/tokens/verify` for user tokens or
  `/accounts/{account_id}/tokens/verify` for account tokens.

Managed DNS is a switch with a zone selection from the discovered zones. The
image relay is a switch; Selfrun chooses the bucket and lifecycle.

#### Dashboard-managed Cloudflare R2 relay

Switching the relay on:

1. Selects the account with R2 access (or the one chosen in the page when
   several have access) and verifies the token in that account.
2. Uses the bucket if it exists, or creates it. The name is
   `selfrun-relay-<16 hex characters>`, derived from the installation ID.
3. Sets the bucket's object lifecycle with the Cloudflare REST API
   (`PUT /accounts/{account_id}/r2/buckets/{bucket}/lifecycle`). This adds or
   replaces the rule `selfrun-image-relay-expiry` for the relay prefix
   (`selfrun-relay/`). The rule deletes objects and aborts multipart uploads
   after `Registry:Relay:ObjectMaxAge`, rounded up to whole days (at least one
   day). Other rules on the bucket are kept. The sweeper still removes objects
   at the exact configured age.
4. Probes the bucket with S3 credentials derived from the token, following
   [Cloudflare's R2 token guidance](https://developers.cloudflare.com/r2/api/tokens/#get-s3-api-credentials-from-an-api-token).
   The access key ID is the token ID. The secret access key is the lowercase
   hexadecimal SHA-256 of the token. The endpoint is
   `https://<account-id>.r2.cloudflarestorage.com` and the region is `auto`.

The token stays in OpenBao. The database stores only non-secret settings:
enabled state, account ID, bucket, prefix, token ID, validation status, error
code and time, and revision. The derived keys are computed in memory by API and
worker when they are used. They are never stored, logged or returned. Replacing
the token revalidates the relay; a token that would break an enabled relay is
rejected. Switching the relay off stops relay plans and discovery immediately.
In-flight imports and the sweeper keep using the last settings while the token
is still stored. Removing the token switches both features off. Neither action
deletes the bucket. See the [Cloudflare connection API](api.md#cloudflare-connection).

#### Installer-configured relay

For Cloudflare R2:

1. Create a private bucket dedicated to Selfrun relay objects.
2. Create an R2 API token restricted to that bucket with object read and write
   permissions. Do not grant account-wide access or use an account API token.
3. On the host, create a root-owned `0700` directory outside the installation,
   recovery and release-asset directories. Write the access key ID and secret
   access key to separate root-owned `0600` files there, one printable
   single-line value per file. Keep their contents out of shell arguments and
   logs.
4. Add a bucket lifecycle rule matching the configured prefix (default
   `selfrun-relay/`) to delete objects after **one day**. Also configure
   incomplete multipart uploads to be aborted after one day when the provider
   offers that lifecycle action. The relay normally removes data after import,
   failure, cancellation or expiry; the lifecycle rule is the backstop.
5. Add the optional settings below to the protected installer configuration.
   The endpoint, bucket, region and prefix are non-secret. The two file paths
   refer to the protected inputs; credential values are never accepted inline.

```json
"registryRelay": {
  "enabled": true,
  "endpoint": "https://<account-id>.r2.cloudflarestorage.com",
  "region": "auto",
  "bucket": "private-image-relay",
  "prefix": "selfrun-relay/",
  "accessKeyIdFile": "/etc/selfrun-operator/r2-access-key-id",
  "secretAccessKeyFile": "/etc/selfrun-operator/r2-secret-access-key",
  "partSizeBytes": 33554432,
  "urlLifetime": "00:30:00",
  "objectMaxAge": "1.00:00:00"
}
```

`partSizeBytes` defaults to 32 MiB (minimum 5 MiB), `urlLifetime` defaults to
30 minutes (maximum two hours), and `objectMaxAge` defaults to one day. The
dashboard-managed relay uses the same defaults. The
installer imports the two credential files into the root-protected secrets
directory and configures API and worker to read them as files. Do not copy
credential values into installer arguments, `images.env`, environment values,
or logs. Omit the whole object to keep the existing direct upload behavior.

For a health check, `GET /health` confirms that the API is ready, but does not
by itself test R2. Check the authenticated
`GET /api/environments/{appId}/image-build-target` response: the relay is
available only when its `transports` list includes `relay`. The control plane
probes the bucket when it resolves the relay for discovery and planning, and
does not advertise an unavailable relay.

### SSH host-key trust

The worker trusts each server's SSH host key on first use. The first time it
connects to a server record without a pin, it reads the server's Ed25519 host
key and stores its `SHA256:` fingerprint on the record. This covers new,
manually added, rediscovered and older servers, and needs no manual step.
Later connections accept only that key and fail with `ssh_host_key_mismatch`
when it changes. Trust on first use means a network attacker present during
that first connection could be pinned, so provision servers over networks you
trust.

SSH trust is bound to the selected server record. The record must be active,
hold that address and not share it with another active record
(`ssh_host_key_untrusted`). Database operations also check that the provider
server is running at the stored address before SSH.

`ssh/host-pins` is optional. Each line is `<host> SHA256:<fingerprint>`. For
an address without a stored pin, matching entries are used instead of trust
on first use. If a server is rebuilt and presents a new key, add the new
fingerprint printed in the mismatch error to `ssh/host-pins`. The worker
replaces the stored pin only when the server presents that key; you can then
remove the entry.

Servers restored from a sleeping environment's snapshot still rotate their
host key during restore and prove the new key to the worker. This prevents a
restored server from reusing the snapshot's key.

### Dashboard sign-in sessions

Dashboard sessions end after an inactivity timeout or an absolute lifetime,
whichever comes first. While a user is active, the dashboard renews the session
during the last half of its idle window; background polling alone never keeps a
session alive, and neither does a network reconnect. Renewal never extends past
the absolute lifetime. Logout, revocation and upstream Kratos session loss end
the session immediately, including while a renewal is in flight; see
[session renewal](api.md#session-renewal). Open tabs renew one at a time and
re-check the session when another tab signs out. A Kratos outage during renewal
is retried and is not treated as a logout.

Users opt in per device with **Keep me signed in** at sign-in, or change it for
the current device under account settings. Remembered sessions use a persistent
cookie; standard sessions use a browser-session cookie that the browser may drop
when it closes. API keys and CLI credentials are unaffected.

Configure the policy with the optional installer object (all fields optional;
values are whole minutes, idle 1–43200, maximum from idle to 129600, and
remembered durations no shorter than standard):

```json
"portalSessions": {
  "keepSignedInEnabled": true,
  "standardIdleMinutes": 120,
  "standardMaxMinutes": 720,
  "rememberedIdleMinutes": 10080,
  "rememberedMaxMinutes": 43200
}
```

The API rejects invalid values at startup. Shortening a limit applies to
existing sessions immediately, which may sign users out; lengthening it applies
to the idle window at the next renewal but never extends a session's original
absolute lifetime. Disabling `keepSignedInEnabled` makes existing remembered
sessions follow the standard limits.

### Dashboard passkeys (WebAuthn)

The packaged stack enables WebAuthn passkeys alongside password sign-in so
operators can enroll one or more passkeys from **Account settings** and sign in
without typing their password. Password sign-in (and optional email recovery
when enabled) remains intact as a fallback, and public registration stays
disabled.

- **HTTPS and origin requirements.** Browsers require a trusted HTTPS context
  for WebAuthn. Compose passes `SELFSERVICE_METHODS_PASSKEY_CONFIG_RP_ORIGINS`
  explicitly from `CONSOLE_URL` (the public HTTPS dashboard origin), overriding
  Kratos's default of deriving the scheme from its private `http://kratos:4433/`
  base URL. Passkeys will not work over plain HTTP or untrusted certificates.
- **Relying-party ID (`rpId`) and display name.** By default, Compose and the
  installer set `SELFRUN_PASSKEY_RP_ID` to `CONSOLE_HOSTNAME` and
  `SELFRUN_PASSKEY_RP_DISPLAY_NAME` to `Selfrun`. Configure or disable
  passkeys with the optional installer object (all fields optional):

```json
"passkeys": {
  "enabled": true,
  "rpDisplayName": "Selfrun",
  "rpId": "console.example.com"
}
```

  When overridden, `rpId` must equal `consoleHostname` or be a dot-separated
  parent domain suffix (for example, `example.com` for `console.example.com`).
  Bare top-level domains and unrelated hostnames are rejected.
- **Effect of changing the dashboard hostname.** Browsers cryptographically bind
  each passkey to the WebAuthn relying-party ID (`rpId`) active when it was
  enrolled. Changing `consoleHostname` to a different domain—or changing
  `rpId`—prevents existing passkeys from matching the new origin. Users must
  sign in with their password (or configured recovery flow) on the new hostname
  and enroll replacement passkeys. Setting `rpId` to a shared parent domain lets
  existing passkeys continue working if the dashboard later moves to another
  subdomain under that parent domain, at the trade-off of a broader relying-party
  scope.
- **Multiple credentials and re-authentication.** Operators can enroll multiple
  passkeys (for example, a primary device and a backup authenticator) and remove
  individual passkeys from **Account settings**; Kratos disables removal when no
  other first-factor credential remains. Because adding or removing a passkey is
  a privileged settings change (`privileged_session_max_age: 15m`), Kratos
  returns `403 session_refresh_required` after the privilege window expires and
  the dashboard prompts for in-place re-authentication (with a passkey or
  password) before retrying.
- **Kratos v1.3.1 notes.** Kratos v1.3.1 derives each passkey's display name
  from authenticator AAGUID metadata (falling back to `Passkey`) and does not
  accept custom user-entered passkey labels in its settings flow. Enabling
  passkeys in configuration does not claim live hosted browser qualification.

### Optional packaged Google OIDC

Password-only installation remains the default. Omitting `googleOidc`, or
setting it to `{"enabled":false}`, needs no Google input. Do not put Google
credentials in public configuration, dashboard runtime config, release assets,
shell arguments or issue/PR bodies.

For an explicitly opted-in **new installation**, before `preflight`/`prepare`,
add this non-secret object to the protected configuration:

```json
"googleOidc": {
  "enabled": true,
  "credentialsFile": "/etc/selfrun-operator/google-oidc.json"
}
```

The credential input must be a canonical absolute, nonsymlink root-owned
`0600`/`0400` JSON file in a root-owned `0700` directory, with protected
ancestors. Keep it outside installation, recovery and release-asset directories.
Use `google-oidc.credentials.example.json` only as a **synthetic shape example**;
replace its values privately with an operator-provided Google **web** client:

```json
{
  "clientId": "synthetic-client.apps.googleusercontent.com",
  "clientSecret": "synthetic-not-a-google-secret"
}
```

Only these two unique fields are accepted. Client IDs must end in
`.apps.googleusercontent.com`; secrets must contain only ASCII letters, digits,
`-` and `_` (1–256 characters), preventing dotenv interpolation/injection.
The installer imports the credentials into protected `secrets/kratos.env`,
alongside the original DSN/cookie/cipher secrets. It does not put credential
values in host metadata or process arguments. Both Kratos services consume this
protected file; neither API nor dashboard receives the provider secret.

The shared opt-in switch enables API Google navigation and Kratos OIDC
together. Compose derives the callback base from the validated API origin.
The only Google redirect URI is:

```text
<apiUrl>/api/account/oidc/self-service/methods/oidc/callback/google
```

The fixed, read-only `google-oidc.mapper.jsonnet` maps a verified Google email
to `traits.email`; arbitrary providers/mappers/redirect overrides are not
accepted. Keep password login enabled, public registration disabled and
Kratos private. Sign in with a password first and link Google in account
settings; Google login only admits identities already bound to Selfrun.
The reverse proxy must preserve the public API Host for callback validation.

Keep the original configuration **and** credential input available unchanged
for staged commands, resume, upgrade and restore. Completed credentials are
validated, never silently rewritten or regenerated; duplicate/unknown
`kratos.env` keys and provider mismatches fail closed. Back up the input
independently in protected operator custody; encrypted installation backups
also contain the imported provider secret. Restore that external input at its
original path before invoking the helper. Existing password-only configurations
remain valid unchanged. The installer still requires exact original
configuration matching: this option does **not** add an in-place enable/disable
or credential-rotation workflow for an established installation. Never edit
installation metadata to bypass that boundary.

Enabling this operator option does **not** claim live qualification. The current
API contract has `GoogleEnabled`, not a separate `GoogleQualified` setting.
Live Google sign-in/link/422 behavior, separate-origin HTTPS/CORS/CSRF, proxy
Host handling, SMTP recovery and browser/Grafana recovery revocation remain
deferred in [#44](https://github.com/muniperez/selfrun/issues/44).
The prior disposable Kratos v1.3.1 checks are not a live Google qualification.

### Optional packaged email/code recovery

Basic password-only installation remains independent of SMTP: omitting
`emailRecovery`, or setting `{"enabled":false}`, leaves `kratos.env` without
`COURIER_*` keys, keeps `identity.schema.json`, omits
`compose.email-recovery.yml` and keeps recovery disabled in both Kratos and the
API.

For an explicitly opted-in **new installation**, the verified installer accepts
`emailRecovery` with a protected root-owned `0600`/`0400` JSON `smtpFile`
outside installation, recovery and release-asset directories, imports
`COURIER_SMTP_*` into `secrets/kratos.env`, selects the signed
`compose.email-recovery.yml` overlay (which mounts
`identity.recovery.schema.json`, enables Kratos code recovery with
`--watch-courier`, and sets `Kratos__EmailRecoveryEnabled=true` on the API),
and keeps Google OIDC independent. Redeeming a valid recovery code through the
API verifies the upstream Kratos session and revokes prior browser/Kratos/Grafana
sessions while preserving API keys and memberships. See
[optional email/code account recovery](server-installer.md#optional-emailcode-account-recovery)
for schema, TLS/capture-sink rules, preexisting-install preservation, and
backup/restore boundaries.

### Optional operator diagnostics

The API, worker and telemetry service default to
`OperatorDiagnostics__Enabled=false`. To opt in on each process, set it to
`true` and configure a private OTLP collector with the standard
`OTEL_EXPORTER_OTLP_ENDPOINT` and, if needed, `OTEL_EXPORTER_OTLP_PROTOCOL`.
Use an authenticated, encrypted private collector; these are operator-only
signals, not the application-log ingestion endpoint. An unavailable collector
does not block startup or requests. The trace sampler respects an incoming
sampled parent and otherwise samples 10% of new traces. `/health`, OTLP
ingestion paths and exporter requests are excluded from application traces.
Metrics still include health requests. A bounded, source-generated summary
logs working-set bytes and thread-pool queue length once per minute.

The exported metric contract is:

| Instrument | Unit | Allowed attributes |
| --- | --- | --- |
| `http.server.request.duration` | `s` | `http.request.method`, `http.response.status_code`, `http.route`, `network.protocol.version` |
| `http.client.request.duration` | `s` | `http.request.method`, `http.response.status_code`, `network.protocol.version` |
| `dotnet.process.cpu.time` | `s` | `cpu.mode` |
| `dotnet.process.memory.working_set` | `By` | none |
| `dotnet.gc.heap.total_allocated` | `By` | none |
| `dotnet.gc.pause.time` | `s` | none |
| `dotnet.thread_pool.queue.length` | `{work_item}` | none |
| `selfrun.worker.claims` | `{claim}` | `outcome` (`claimed`, `empty`, `refused`) |
| `selfrun.worker.queue.wait` | `s` | none |
| `selfrun.worker.step.duration` | `s` | `operation` (`resolve-provision`, `dns-setup`, `ssh-deploy`, `health-finalize`, `rollback`), `outcome` |
| `selfrun.db.commands` | `{command}` | `operation`, `outcome` |
| `selfrun.db.command.duration` | `s` | `operation`, `outcome` |
| `selfrun.gateway.connections.active` | `{connection}` | `operation` (`http`, `websocket`) |
| `selfrun.gateway.admission.wait` | `s` | `outcome` (`admitted`, `rejected`, `timeout`, `cancelled`) |
| `selfrun.gateway.relay.bytes` | `By` | `operation` (`http`, `websocket`), `direction` (`upstream`, `downstream`) |
| `selfrun.gateway.websocket.closes` | `{connection}` | `outcome` (`client_closed`, `upstream_closed`, `message_limit`, `activity_rejected`, `revoked`, `lifetime`, `aborted`) |

CPU, allocation and pause counters are cumulative; derive rates from their
changes over time. HTTP metrics are the built-in .NET instruments, collected
once. Database operations are fixed names (`ef.command`,
`deployment.number.allocate`, `worker.lease.acquire`, and
`worker.lease.heartbeat`); outcomes are `success`, `error` or `cancelled`.
The shared `Selfrun.Operator` meter and activity source are reserved for
bounded operator signals. New operations must use fixed names, never user data.
The telemetry service emits OTLP ingestion stage spans named `otlp.auth`,
`otlp.read`, `otlp.gzip`, `otlp.decode`, `otlp.normalize`, `otlp.quota`,
`otlp.encode` and `otlp.forward`. See
[OTLP ingestion cost](performance/otlp-ingestion/README.md).
The worker starts a `worker.deployment` span at the durable claim time and a
`worker.step` child span per pipeline step (`operation` is the step name, or
`rollback`); concurrent DNS and SSH steps keep separate intervals. Queue wait is
claim time minus the durable queued timestamp. See
[Worker claim polling](performance/worker-queue/README.md).

Exported spans allow only `http.request.method`, `http.response.status_code`,
`http.route`, `network.protocol.version`, `operation` and `outcome`. SQL,
parameters, URLs, query strings, headers, trace state and exception details are
not exported.
HTTP span names are normalized to `HTTP`; route templates remain available as
an attribute. Configure resource attributes and collector-side processing
without secrets or tenant identifiers. Existing application and proxy logging
policies still apply; in particular, gateway query/body logging must remain
disabled as described in the gateway README.

### Startup order

1. `database-initialize` creates or verifies the `selfrun` and `kratos` roles
   and databases under a session advisory lock. It refuses unexpected database
   owners and elevated/inherited service-role privileges before creating state.
2. `kratos-migrate` and `api-migrate` run once, then exit. `api-migrate` holds a
   PostgreSQL advisory lock, so concurrent runs serialize. It refuses a
   populated database that has no Selfrun migration history or has unknown
   migrations. The only exception is the complete, recognized history of
   [permanently retired workspaces](../packaging/server/bundle/upgrade-prerequisites.md#retire-workspaces-before-upgrading-in-place).
3. `kratos`, `api`, `worker`, `dashboard` and `caddy` start after their
   dependencies are healthy or complete. They start in that order.

Each `docker compose up` re-runs initialization and migrations idempotently,
so upgrades do not depend on first-volume scripts.

First-operator seeding uses the API executable's shared
[`bootstrap` host entry point](bootstrap.md), after migrations. The packaged
installer invokes this producer and the browser setup transport consumes the
same durable state. These implementations do not make the source bundle a
qualified installation.

### Protected host bootstrap interface

The opt-in `api-bootstrap` maintenance service uses the same API image and
application database as the running API. It publishes no port and does not
start the API, worker or OpenBao administration. The installer/manual caller
must preserve one `installationId` and original stable `operationId` in host
metadata. Set `SELFRUN_INSTALLATION_ID` to that same installation identity;
all mutating request files use both IDs. The API reads the operation identity
from the shared durable bootstrap record, not another environment value.

Before invoking it, prepare root-owned `0700` directories
`$SELFRUN_SECRETS_DIR/bootstrap/input` and `bootstrap/output`. Input
`request.json` must be a regular, non-symlink root-owned `0600`/`0400` file;
the input directory is mounted read-only. Output is mounted separately
read-write; the producer creates each new token file exclusively as `0600`.
Never put passwords/tokens in environment variables, arguments or query strings.
Use the fields and replay rules in the [bootstrap contract](bootstrap.md).

Source bundle interface examples (not a qualified installation procedure):

```sh
# Default command: bootstrap status --input-file <protected container path>
docker compose --profile maintenance run --rm -T api-bootstrap

# Override only the API arguments; preserve its dotnet entry point.
docker compose --profile maintenance run --rm -T api-bootstrap \
  bootstrap prepare --input-file /run/selfrun-bootstrap/input/request.json \
  --output-file /run/selfrun-bootstrap/output/setup-token-1

# Equivalent protected redirected stdin; never echo a token to construct it.
docker compose --profile maintenance run --rm -T api-bootstrap \
  bootstrap status --stdin < "$SELFRUN_SECRETS_DIR/bootstrap/input/request.json"
```

`rotate-token` also requires a new `--output-file`. `complete` consumes protected
setup fields; completed host replay accepts the original IDs alone and never
resets credentials. No seed logic is implemented by Compose. The service gates
on successful application migrations but deliberately not healthy Kratos:
ready host replay must remain usable without contacting identity services.
Start/wait for healthy Kratos before operations that require it; otherwise the
shared command returns sanitized nonzero failures. Do not equate service exit
or `/health` alone with onboarding completion: inspect shared bootstrap status
and preserve awaiting-DNS/TLS, awaiting-operator, ready and failed distinctions.

The same entry point exposes `maintenance <status|fence|drain-status|release|transfer>`
for upgrade, restore and host-transfer fencing. See
[server maintenance authority](server-maintenance-authority.md). Operators
normally run these through the installer's `maintenance` operations described
in the [maintenance guide](server-maintenance.md) rather than directly.

### Managed DNS credential

Managed application DNS uses one Cloudflare zone ID and API token. Store them
in the dashboard under **Settings** → **Cloudflare** (save the token, then
switch on managed DNS and select the zone; see
[Cloudflare connection](#cloudflare-connection)), with the
[managed DNS API](api.md#managed-dns-credential) or with the host import command
below. The token is kept in OpenBao and the database records
only its reference, the zone and validation status. API and worker read it
when they change DNS, so a rotation needs no restart.

The same stored token can also serve the
[Cloudflare image relay](#dashboard-managed-cloudflare-r2-relay). Switching
managed DNS off clears the zone and keeps the token for the relay. Rotating the
token also revalidates the relay.

`Cloudflare:ApiToken`, `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ZONE_ID` are
deprecated. They are used only while no credential is stored. In that case
status reports `legacy_configuration` and API and worker each log one startup
warning. A stored credential always wins.

Import a token inside the API container with its normal configuration. The
token file must be a regular owner-only file; `--stdin` reads one line. The command validates with Cloudflare exactly like
`PUT /api/instance/managed-dns`, prints only `{outcome,status}` and is
idempotent: an identical zone and token report `unchanged`.

```sh
dotnet Selfrun.Api.dll managed-dns import --zone-id <zone-id> --token-file <path>
dotnet Selfrun.Api.dll managed-dns import --zone-id <zone-id> --stdin
```

From the host, feed the token on stdin so it never appears in arguments,
environment values or logs:

```sh
docker compose exec -T api dotnet Selfrun.Api.dll managed-dns import \
  --zone-id <zone-id> --stdin < /path/to/protected/token-file
```

`managed-dns status` prints only `{status}` and changes nothing; use it to
check whether a credential is already stored before importing, because an
import replaces a credential rotated through the API.

After a successful import, remove any deprecated token configuration. Errors
are printed to stderr as `{code,message}` without the token; the command exits
`1` on any failure. The
[server installer](server-installer.md#optional-managed-application-dns) runs
this import itself on install.
[Instance upgrades](instance-upgrades.md#legacy-managed-dns-configuration) of
pre-installer Compose stacks do the same.

#### Cloudflare Load Balancing prerequisites

The regional routing provider uses the same **stored** managed DNS credential
and its single Cloudflare zone. In addition to the existing DNS permissions,
scope the token to **Load Balancers Write**, **Zone Read**, and **Zone Settings
Read** on that zone, and **Load Balancing: Monitors and Pools Write** on the
zone's account. Account permissions are needed because Cloudflare shares pools
and monitors across zones. Selfrun checks ownership before touching them; do
not attach Selfrun-owned resources to other load balancers or edit their
ownership descriptions.

Confirm the subscription is already active, approve billable routing, and
verify the actual account limits and token write grants in Cloudflare.
Selfrun checks current usage, read access and monitor settings without creating
test resources. A successful read does not prove write access or entitlement.
Selfrun will not enable a subscription, buy capacity, or replace Dynamic
steering with ordered failover. Dynamic needs the
[All Regions monitor entitlement](https://developers.cloudflare.com/load-balancing/understand-basics/traffic-steering/steering-policies/dynamic-steering/).
Ordered failover must be selected explicitly.

Use Full (strict) or Strict (SSL-Only Origin Pull) on the managed zone.
Verify the public edge certificate covers the service hostname, and prepare
valid origin certificates and a direct HTTPS readiness path before cutover.
Cloudflare's load balancer record can shadow existing DNS; Selfrun requires
explicit identification of any existing address records intended for cutover
and does not modify them through the balancing provider. Qualify cutover for
an existing hostname separately; a successful provider write is not proof
that public traffic switched cleanly. Removing an endpoint
from rotation confirms configuration, not propagation to every edge or closure
of existing connections. If all pools fail, Cloudflare may still send traffic
to the configured fallback pool. Treat missing or conflicting health evidence
as unknown, not as a failed probe or proof of spare capacity.

### OpenBao lifecycle

OpenBao uses persistent file storage and TLS 1.3 on the private network. After
the first start, initialize it once. Store the unseal keys and root token
off-host, never in OpenBao or in its data volume backup.

```sh
bao_cli="bao -address=https://openbao:8200 -ca-cert=/run/secrets/openbao-ca.crt"
docker compose exec openbao sh -c "$bao_cli operator init"
docker compose exec openbao sh -c "$bao_cli operator unseal"  # repeat until unsealed
```

Then run the configuration service, pointing `OPENBAO_ROOT_TOKEN_FILE` at a
temporary protected copy of the root token:

```sh
docker compose --profile maintenance run --rm openbao-configure
```

This service is idempotent. It creates the KV v2 mount, the scoped `selfrun`
policy and the AppRole (with a 24-hour periodic token), and writes the AppRole
credentials. Delete the temporary root-token copy afterwards.

`openbao-agent` exchanges the AppRole credentials for a periodic token and
renews it. It writes the token to a memory-backed volume, which the API and
worker read on each request.
The Agent healthcheck verifies the current sink credential against OpenBao
over TLS; a retained nonempty token file alone cannot advertise readiness.

OpenBao starts sealed after every host or container restart. Until an operator
unseals it, the agent cannot authenticate and secret operations fail as
unavailable (`SecretStoreUnavailableException`). Other data stays intact.

To rotate the AppRole secret ID:

1. Generate a new one with the root or an operator token.
2. Replace `openbao-approle/secret-id`.
3. Restart `openbao-agent`.

The policy does not cover the optional Grafana operator secret path.
