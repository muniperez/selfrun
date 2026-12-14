# Managed DNS credentials in the secret store

Status: specification; implementation tracked by the coordinator issue.
Date: 2026-12-12.

## Outcome

The Cloudflare API token that Selfrun uses for managed application DNS is
stored and used like every other infrastructure credential: written once
through the API, CLI or dashboard into the OpenBao secret store, referenced by
store/path/version from the control-plane database, rotated by generation, and
never present in Compose files, environment variables, mounted files, logs or
API responses. The API and worker read it from the secret store at use time.
Operators no longer restart or reconfigure containers to set or rotate it.

## Verified starting point

| Area | Current behavior | Source |
| --- | --- | --- |
| Secret store | `ISecretStore` writes app/service secrets, provider-account credentials (`ProviderAccountId`) and integration credentials (`IntegrationId`) to OpenBao and returns a `StoredSecretReference`. | `modules/common/Services/ISecretStore.cs`, `OpenBaoSecretStore.cs` |
| Provider credentials | Provider accounts store `CredentialStoreProvider/Path/Version/Generation`, validate on save, rotate to a new generation, and delete old generations through `ProviderCredentialCleanup`. Clients are created per use from the stored credential. | `modules/common/Models/ProviderAccount.cs`, `Services/ProviderAccountService.cs`, `Providers/ProviderAccountClientFactory.cs` |
| Integration credentials | The GitHub App connection stores its credential at `OpenBaoSecretStore.IntegrationPathFor(...)` and keeps only the reference in the database. | `modules/api/Services/GitHubAppService.cs` |
| Cloudflare token | `CloudflareOptions.ApiToken`/`ApiTokenFile`/`ZoneId` are bound from configuration. The worker also reads `CLOUDFLARE_API_TOKEN`/`CLOUDFLARE_ZONE_ID`. `CloudflareTokenFile` reads a mounted file. `CloudflareDnsClient` captures the token once at construction. | `modules/common/Providers/Dns/*`, `modules/worker/Program.cs` |
| Consumers | Deploy DNS setup, domain reconciliation, managed DNS cleanup, app deletion, sleep/wake power processors, and sleep-policy address reservation. The API checks `_cloudflare.ApiToken`/`ZoneId` directly to decide whether managed DNS is configured. | `modules/worker/Pipeline/Steps/DnsSetupStep.cs`, `Pipeline/DomainDnsReconciler.cs`, `Deletion/AppDeletionProcessor.cs`, `Power/*`, `modules/common/Services/ManagedDomainDnsCleanupService.cs`, `modules/api/Services/EnvironmentSleepPolicyService.cs` |
| Installer | Seeded installs mount a `cloudflare-api-token` file into API and worker through `compose.cloudflare.yml`. | `packaging/server/bundle/compose.cloudflare.yml`, `server_install.py` |
| Instance ownership | There is no instance-admin role. The bootstrap record stores the installation owner organization (`BootstrapRecord.OrganizationId`). | `modules/common/Models/ControlPlaneModels.cs`, `Services/BootstrapService.cs` |

Consequence: an installation that gave the token only to the worker could not
enable sleep in the API (`address_reservation_failed`) until the token was
also mounted into the API container. This specification replaces token
configuration through containers with the secret store.

## Scope

Included:

- One instance-level managed DNS credential (Cloudflare zone ID + API token).
- Token stored in OpenBao under the installation owner organization's
  integration namespace; only the reference, zone ID and validation metadata in
  the database.
- Validate on save, rotate by generation, remove, and clean up superseded
  generations, following the provider-account pattern.
- API, worker and sleep-policy consumers resolve the credential from the store
  at use time.
- API endpoints, CLI commands, dashboard settings, and a host-side import
  command for installers and existing installations.
- Installer stores the operator token through the host import command instead
  of mounting a file into containers.
- Documentation and migration guidance for existing installations.

Excluded:

- Per-organization or per-customer DNS accounts and custom-domain DNS writes.
- DNS providers other than Cloudflare.
- Changing the managed suffix, TTL or proxied settings (they stay
  configuration).

## Behavior

### Data model

`managed_dns_credentials`, at most one live row per installation:
`id`, `provider` (`cloudflare`), `zone_id`, `zone_name`,
`credential_store_provider`, `credential_path`, `credential_version`,
`credential_generation`, `validation_status` (`valid`, `invalid`,
`unchecked`), `last_validated_at`, `revision`, `created_at`, `updated_at`,
`updated_by`. Superseded generations are recorded for durable cleanup like
`ProviderCredentialCleanup` (reuse or generalize it; never leave orphaned
OpenBao entries).

The secret path uses `OpenBaoSecretStore.IntegrationPathFor` with the
installation owner organization, the fixed integration ID
`managed-dns-cloudflare`, and the generation. Verify the OpenBao AppRole
policies of both API and worker permit reading that path; extend the policy
templates if they do not, keeping write/delete limited to the API.

### Validation

Saving requires a 32-hex `zoneId` and a token. Before committing, Selfrun
calls Cloudflare with the candidate token: the token is active, can read the
zone and list its DNS records, and the zone name equals or is a parent of the
configured managed suffix (`ManagedDomains:Suffix`). Failures return
`managed_dns_invalid` with a sanitized reason and store nothing. The token is
never echoed, logged or returned; provider error bodies are redacted with
`TokenRedactor`.

### Runtime resolution

Add `IManagedDnsCredentialProvider` in `modules/common`, returning
`(ZoneId, Token, Source)` or "not configured". It reads the database reference
and fetches the token from `ISecretStore`, caching per `(path, version)` for at
most 60 seconds so rotation takes effect within a minute without restarts.
`CloudflareDnsClient` obtains zone and token from the provider per operation
instead of capturing `CloudflareOptions` at construction. Every "is managed
DNS configured" check, including `EnvironmentSleepPolicyService`, uses the
provider. Secret-store outages surface through existing
`SecretStoreUnavailableException` handling, not as "not configured".

### Legacy configuration

`Cloudflare:ApiToken`, `Cloudflare:ApiTokenFile`, `CLOUDFLARE_API_TOKEN` and
`CLOUDFLARE_ZONE_ID` remain readable only as a migration fallback when no
stored credential exists. Status reports `source: legacy_configuration`, and
API and worker each log one startup warning naming the import command. A
stored credential always wins. The fallback is documented as deprecated.

### API

Instance-level endpoints, authorized for the installation owner organization
(`BootstrapRecord.OrganizationId`): read with `OrganizationAction.ReadProviders`,
change with `OrganizationAction.ManageProviders`. API keys need the matching
provider scopes.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/instance/managed-dns` | `{ configured, provider, zoneId, zoneName, source, validationStatus, lastValidatedAt, revision }`. Never the token. |
| `PUT /api/instance/managed-dns` | Body `{ zoneId, apiToken, revision? }`. Validates, writes a new generation, swaps the reference, schedules cleanup of the previous generation. Revision-checked when a row exists. |
| `POST /api/instance/managed-dns/validate` | Revalidates the stored credential and updates status. |
| `DELETE /api/instance/managed-dns` | Refused with `managed_dns_in_use` while sleep-enabled `dynamic` environments depend on it; otherwise removes the row and deletes the secret. |

Audit events: `managed_dns.configured`, `managed_dns.rotated`,
`managed_dns.validated`, `managed_dns.removed`.

### Host import command

`dotnet Selfrun.Api.dll managed-dns import --zone-id <id> (--token-file <path> | --stdin)`
(and read-only `managed-dns status`),
following `BootstrapCommand` conventions: runs inside the API container with
its configuration, validates and stores exactly like the PUT endpoint, prints
only status, and is idempotent for an identical token. Installers and
operators of existing installations use it to move a mounted token into the
store.

### CLI

```sh
selfrun instance dns status
selfrun instance dns set --zone-id <id>            # hidden prompt for the token
selfrun instance dns set --zone-id <id> --token-file <path>
selfrun instance dns validate
selfrun instance dns remove
```

The token comes from a hidden prompt, a protected file, or stdin; never a
command-line argument. Update `docs/cli.md` and command help.

### Dashboard

**Settings** → **Cloudflare** (`/settings/cloudflare`), shown only to the
installation owner organization, has a **Managed DNS** section: provider, zone, validation state and last check, with
**Set token** / **Rotate token** (write-only password field), **Validate** and
**Remove**. Follow `DESIGN.md` and the existing provider-account credential UI.

### Installer and existing installations

- `server_install.py` keeps accepting `cloudflare.zoneId` and
  `cloudflare.apiTokenFile`, but after the API is healthy it runs the host
  import command and no longer mounts the token into API or worker.
  `compose.cloudflare.yml` and the `cloudflare-api-token` runtime secret are
  removed; recovery relies on OpenBao recovery.
- Upgrades of installations that used the mounted file import it once, then
  drop the overlay. Document the manual equivalent for other operators.
- `selfrun instance upgrade` of a pre-installer Compose stack does the same
  for legacy token environment, file bindings and Compose secrets on the API
  and worker: after the candidate is healthy it keeps an already stored
  credential or imports the token on stdin, then recreates API and worker
  without the wiring. If the import fails, the wiring stays.

## Acceptance

| ID | Result |
| --- | --- |
| D1 | `PUT` with a valid zone/token stores the token only in OpenBao; the database holds a reference; responses, logs and audit events never contain it. |
| D2 | An invalid token, wrong zone, or a zone not covering the managed suffix is rejected with `managed_dns_invalid`, and nothing is stored. |
| D3 | With only a stored credential (no Cloudflare config, env or mounted file), deploy DNS setup, domain reconciliation, deletion cleanup, sleep, wake and sleep-policy address reservation all use it. |
| D4 | Rotation takes effect in API and worker within 60 seconds without restarts; the previous generation is deleted from OpenBao. |
| D5 | Legacy configuration works only when nothing is stored, reports `legacy_configuration`, and logs a deprecation warning; a stored credential overrides it. |
| D6 | Only the installation owner organization's owners/admins (or API keys with its provider scopes) can read status or change the credential. |
| D7 | CLI and dashboard set, rotate, validate and remove the credential; the token never appears on a command line, in output, or in browser-visible state after save. |
| D8 | A fresh seeded install with managed DNS has no Cloudflare token in Compose files, container environment, or mounted secrets, and managed DNS works. |
| D9 | An existing installation that used the mounted file is migrated by the import command, then runs without the overlay; enabling sleep on a retained-address environment succeeds. |

Verification: focused common/API/worker tests with fake OpenBao and fake
Cloudflare HTTP; PostgreSQL migration test; CLI tests; dashboard tests and
build; installer tests; local-e2e where the test-tier policy marks it
available; live check on the designated staging installation.
