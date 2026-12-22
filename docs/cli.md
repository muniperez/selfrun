# Selfrun CLI Documentation

For owner-controlled GitHub App setup, run `selfrun github setup --no-browser`,
then inspect `selfrun github status` and `selfrun github repositories`.
See [GitHub App setup, installation and recovery](github-app.md).

CLI source builds remain supported. A new exact signed binary distribution
workflow is implemented, but no new binaries have been published/qualified.
See [verified binary/source installation](cli-distribution.md).
To build and install from source, use Git and the .NET 10 SDK. Replace
`example-commit-sha` with the full commit SHA of the Selfrun source you reviewed.

```sh
curl -fsSL https://raw.githubusercontent.com/muniperez/selfrun/main/install.sh |
  SELFRUN_INSTALL_MODE=source SELFRUN_VERSION='example-commit-sha' sh
```

You can also select an exact CLI tag such as `v3.1.0`. Set
`SELFRUN_INSTALL_DIR` to select a writable install directory. For PowerShell
and platform requirements, see [exact CLI delivery](cli-distribution.md).

## Seed the first control plane

`selfrun seed` plans independently of instance discovery/login for Hetzner,
DigitalOcean and Vultr. Explicit region/size/current-price approval, independently
verified SSH identity, manual dashboard/API DNS, signed installer, public HTTPS,
protected independent recovery export and normal browser onboarding are required.
Use [stateless plan/apply/check and portable reports](stateless-seed.md).
Existing journal-based callers retain [legacy resume/export/owned cleanup](seed.md).
The present server
candidate is unpublished/unqualified: missing/unverified assets fail before
creation. IP-only access is explicitly deferred.

On the packaged host, `docker compose ps -a` should show `dashboard` exited
with status 0. It publishes the static build once; Caddy serves the console.

## Instances

The CLI has no default hosted instance. The first command needing a connection
asks for the main service URL, such as `cloud.example.com` (HTTPS is assumed).
It derives `https://api.cloud.example.com` and validates `GET /api/instance`
without credentials before saving the instance and its application domain.
Configure DNS and TLS for the derived API hostname on your installation.

```sh
selfrun instance add personal cloud.example.com
selfrun instance add work https://cloud.company.com
selfrun instance list
selfrun instance use personal
selfrun login
```

Adding an instance validates it and makes it active. Listing marks the active
instance with `*`. Switching revalidates the instance. Each instance keeps its
own authentication token; log in once per instance. Saved instances and the active
selection live under `~/.config/selfrun/` (or `$XDG_CONFIG_HOME/selfrun/`). Help and version commands work
without configuring an instance. HTTP is supported only for local development,
e.g. `http://localhost:3210` with the API reachable at
`http://api.localhost:3210`.

### Upgrade an instance from reviewed source

Upgrade directly from a reviewed, clean local Git checkout, without external
packaging tools or workstation Python:

```sh
selfrun instance upgrade cloud.example.com --ssh root@cloud.example.com \
  --source-dir ./selfrun --version 1.2.3-local.1 --check
```

`--source-dir` explicitly approves that checkout's exact committed HEAD. The CLI
requires Git, refuses tracked/untracked changes and unsafe archive members, and
packages the reviewed commit using .NET into the checkout's ignored
`.local/artifacts/instance-upgrade/<operation>/` directory. Add
`--revision <full-lowercase-commit-sha>` to guard against selecting another HEAD.
The commit must not change during packaging. Archives are deterministic and
retained for resume; a conflicting existing archive is never overwritten.
Use the same checkout commit, version and `--operation` UUID to resume.

Alternatively, select an explicitly trusted local-source archive produced by
this CLI or the [local-source packager](stateless-seed.md). It must include its descriptor,
`scripts/self-hosting/instance_upgrade.py`, and `packaging/server/upgrade.json`.
No operator-installed wrapper, source checkout, Python or .NET SDK is required
on your workstation in archive mode (OpenSSH is required in both modes).
`--source-dir`/`--version` and `--source`/`--sha256` are mutually exclusive.
The target host needs Python and systemd. Both modes are explicit source trust,
**not** signature verification.

For example, the normal source-packaging path from a clean, committed checkout
is below (Python is needed only on the packaging machine, not the CLI machine):

```sh
umask 077
python3 -B scripts/self-hosting/local_source.py package \
  --version 1.2.3-local.1 \
  --output "$PWD/.local/artifacts/instance-upgrade/source.tar.gz"
```

Transfer that archive and its independently approved SHA256 to the CLI machine,
then run:

```sh
selfrun instance upgrade cloud.example.com --ssh root@cloud.example.com \
  --source ./source.tar.gz --sha256 "$approved_sha256" --check
```

In archive mode, review the archive and approve its lowercase SHA256 separately. Keep the
archive protected (`chmod 600 source.tar.gz` on Unix), under non-writable,
non-symlink ancestors. The CLI verifies the entire bounded archive before
uploading anything. Version and target revision come from its descriptor.
Use a root SSH target (or root SSH alias) whose host key is already in your
trusted `known_hosts`; unknown/changed keys fail closed. Add `--ssh-key <path>`
if needed. No host-key bypass is provided.

`--check` stages the verified bytes and checks compatibility, without building
or changing live services. Use `--prepare-only` to build the candidate without
activation. Omit both flags to prepare, back up and apply. The selected
release's runner validates the installation and preserves persistent data;
unsupported or ambiguous layouts fail closed. For an ambiguous Compose host,
explicitly select `--project <name>` rather than adapting the host.
The CLI never changes the saved instance, active profile or tokens.

Every invocation records a protected local receipt under the CLI configuration
directory's `upgrades/receipts/` and prints its UUID and a recovery command
(unless `--json` is selected). Preparation,
activation and restore run in systemd units independent of SSH; losing the
connection or cancelling is **not** success and does not imply host work stopped.
Protected archives, runners, operation records and logs remain under
`/var/lib/selfrun-upgrade/`. Never remove them while recovery might be needed.

```sh
selfrun instance upgrade status cloud.example.com --ssh root@cloud.example.com \
  --operation "$operation"
selfrun instance upgrade cloud.example.com --ssh root@cloud.example.com \
  --source ./source.tar.gz --sha256 "$approved_sha256" --operation "$operation"
selfrun instance upgrade restore cloud.example.com --ssh root@cloud.example.com \
  --operation "$operation" --confirm-operation "$operation"
```

Status and restore use the retained request and original runner, without a
local archive, rebuild, API availability or downloading secrets. Resume uses
the same archive and UUID; a UUID cannot be rebound to a different source or
project. Resume resolves the retained request over SSH without requiring the
public API until final apply verification. Add `--json` to upgrade, status or restore for a single final JSON
object with `protocolVersion`, `state`, `operationId`, and `sourceRevision`;
status also preserves an optional `maintenance` value (`clear`, `fenced`, or
`unknown`) reported by the host;
progress prose is suppressed. Inspect both JSON and the exit code: pending,
running and failed status return nonzero. After application, the CLI verifies
the public API reports the target revision and
`/api/account/capabilities` reports `bootstrapState: "ready"`. A
mismatch fails, even if the host reports `upgraded`.
Restores may remain `restored_fenced`: verify the recovered installation before
explicitly releasing the recovery fence by repeating the restore command with
`--confirm-restored`. Never confirm recovery merely to silence an error.

A protocol-compatible CLI can load a reviewed target runner from another source
revision; the local-source descriptor's seed-only CLI source pin does not block
this upgrade path. An unsupported protocol fails before staging. Update the CLI
itself using the [matching release or pinned-source installer](cli-distribution.md),
then retry with the same operation UUID and archive. Instance upgrade updates
the host's installed machinery, not your workstation's executable.

### Managed DNS credential

Owners and admins of the installation owner organization can store the
Cloudflare credential that Selfrun uses for managed DNS on the active instance.
Members can read its status. API keys need `providers:read` for `status` and
`providers:write` for the other commands. The commands call the
[managed DNS API](api.md#managed-dns-credential).

```sh
selfrun instance dns status [--json]
selfrun instance dns set --zone-id <id>                      # hidden prompt
selfrun instance dns set --zone-id <id> --token-file <path>  # owner-only file (0600 or 0400)
printf '%s\n' "$token" | selfrun instance dns set --zone-id <id> --token-stdin
selfrun instance dns validate [--json]
selfrun instance dns remove [--yes]
```

`set` reads the API token from a hidden prompt, an owner-only file or one line
of standard input. When standard input is redirected, the token is read from
standard input. The token is never accepted as an argument and the CLI never
prints it. Before it saves the new token, `set` reads the current
revision. If another change saved first, the API returns `revision_conflict`.
Run the command again to load the new revision. The API validates the token
with Cloudflare before storing it. `validate` revalidates the stored credential.
`remove` asks for confirmation. Noninteractive callers must pass `--yes`.
`--json` prints the status object, which never contains the token.

API errors print their code, for example `API error (managed_dns_invalid)`.
`managed_dns_invalid`, `managed_dns_not_configured`, `managed_dns_in_use` and
`revision_conflict` exit with `2`. `managed_dns_validation_unavailable`
(Cloudflare unreachable) and `managed_dns_credentials_unavailable` (secret store
unavailable) exit with `4`; retry later. Host operators can also use the
[import command](self-hosting.md#managed-dns-credential).

## Authenticate

Create an API key in the Selfrun console with these scopes:

- `apps:read`
- `apps:write`
- `deployments:create`
- `deployments:read`
- `plans:read`

Existing API keys retain their original scopes. Named-plan listing and the
new-app wizard require `plans:read`; log in again with `selfrun login` or use
an appropriately scoped key when upgrading from an older CLI login.

Then log in:

```bash
selfrun login --token <SELFRUN_API_KEY>
```

Or store the token directly:

```bash
selfrun token set <SELFRUN_API_KEY>
```

For CI or temporary shell use:

```bash
export SELFRUN_TOKEN=<SELFRUN_API_KEY>
```

## Create A Deployment Config

From your app repository:

```bash
selfrun init
```

The wizard first lists existing apps in your organization and includes `Create new app`. The generated config (`selfrun.yml`) always includes the selected or newly created `appId`.

Next, `selfrun init` scans up to five folder levels for web services, excluding generated dependency/build folders such as `node_modules`, `.git`, `.next`, `bin`, `obj`, `target`, `dist`, `build`, and `out`. It detects common Node web frameworks, .NET web projects, Spring Boot web projects, and Dockerfile-backed service folders. Non-web .NET projects and Android projects are ignored. Detected services are shown in a multi-select list; use Space to select one or more services and Enter to save. The final `Custom` row is selected with Enter and lets you provide a service name, path, and Dockerfile path manually.

If a selected service folder does not contain `Dockerfile` and no custom Dockerfile path is configured, init still creates the config. On deploy, the CLI generates a Dockerfile for recognized app types such as Vite, Next.js, Node API, .NET web, and Spring Boot services before validation and artifact upload. Unsupported project types still need a checked-in Dockerfile or `services.<name>.dockerfile`.

Public Vite services must allow the generated Selfrun host or `.app.muni.dev` in `preview.allowedHosts`. Public Next.js services must run a production server such as `next start`, not `next dev`, from Dockerfile CMD/ENTRYPOINT.

To add another service to an existing app:

```bash
selfrun add-service
```

Pass the app slug or ID to skip the app picker:

```bash
selfrun add-service teamcore-dev
selfrun add-service --app teamcore-dev --config selfrun.api.yml
```

`add-service` uses the same service detection and custom-service flow, writes a config for the selected services, and uses the selected app's existing `appId`.

For more prompts:

```bash
selfrun init --advanced
selfrun add-service --advanced
```

Use another config path:

```bash
selfrun init --config path/to/selfrun.yml
selfrun deploy --config path/to/selfrun.yml
```

## Managed VPS Plans

The CLI deploys to an environment of the logical application identified by `appId` in `selfrun.yml`. Configure provider accounts and their plan mappings in the portal's **Providers** section. An organization can have multiple accounts of the same provider. Each plan selects one account, region and provider SKU; the CLI only needs the plan's name.

New plans start with a UUID name and can be renamed. Names are unique within the organization, including across provider accounts. Discover the current names with:

```sh
selfrun plans list
selfrun plans list --organization org_example
```

Select a plan with optional top-level YAML `plan` or `--plan`:

```yaml
app: my-api
appId: app_example
plan: "Hetzner secondary small"
services:
  api:
    image: example/api:1
    port: 8080
    public: true
    path: /
    healthPath: /health
```

```sh
selfrun deploy --plan "Hetzner secondary small"
selfrun deploy --environment staging --plan "Hetzner secondary small"
selfrun environments create staging --plan "Hetzner secondary small"
```

The command flag overrides YAML; YAML overrides the selected environment's saved plan. Omitting both keeps that saved plan. The environment is selected before resolving its plan name. Do not put cloud API credentials or provider selectors in the YAML.

Selecting a different plan is supported before an environment has resources or a provisioning reservation. A regular deploy does not move or resize an existing server. There is no automatic account fallback on quota failure. Renaming a plan preserves existing app bindings, but commands and YAML must use the current name; retired names cannot select another plan.

Operators can add an account using an existing environment token, then import explicitly listed legacy resource bindings:

```sh
selfrun providers add --organization org_example --name "Hetzner primary" --provider hetzner
selfrun providers import-legacy --manifest legacy-bindings.json
```

Use an organization API key with `providers:write` for these operator commands; ordinary login/deployment keys do not grant credential management. `providers add` reads `HCLOUD_TOKEN`/`HETZNER_API_TOKEN`, `DIGITALOCEAN_ACCESS_TOKEN`/`DIGITALOCEAN_TOKEN`, or `VULTR_API_KEY`/`VULTR_KEY` according to the selected type. Credentials are sent directly to the authenticated API for storage in OpenBao. Do not pass them as command arguments or put them in the import manifest. DigitalOcean supports `--project-id` (or `DIGITALOCEAN_PROJECT_ID`); Vultr supports `--os-id`.

The import manifest is non-secret JSON. Both resource lists must be supplied explicitly, including empty arrays:

```json
{
  "organizationId": "org_example",
  "providerAccountId": "provider_example",
  "appBindings": [{ "appId": "app_example", "planName": "Legacy small", "buildPlatform": "linux/amd64" }],
  "retainedVolumeIds": []
}
```

Use the account and organization that actually own those resources. Set each binding's `buildPlatform` to its verified `linux/amd64` or `linux/arm64` architecture when the server has no recorded platform observation. The API verifies the selected provider scope and refuses unresolved ownership; it does not create replacement resources or select another account. Run imports after pausing legacy admissions and draining active work.

For an environment stuck in terminal failed deletion, pause deletion retries and add
`"allowFailedDeletion": true` to its `appBindings` entry. Active deployments and
queued/preparing deletion still block import. Verification binds existing resources
without clearing the failed-deletion fence or deleting servers/volumes. Inspect the
bindings before explicitly retrying normal deletion. See [provider recovery](providers.md).

Legacy installations may retain these imported plan names during migration. They are no longer the catalog of all available plans; imported mappings preserve each installation's effective configuration:

| Plan | Provider | Region | Provider SKU | Provider cost basis |
| --- | --- | --- | --- | --- |
| `P0-H-0` | Hetzner | `nbg1` | `cx23` | Original Hetzner plan |
| `P0-V-0` | Vultr | `ewr` | `vc2-1c-0.5gb-v6` | $2.50/month, IPv6-only |
| `P0-V-1` | Vultr | `ewr` | `vc2-1c-0.5gb` | $3.50/month |
| `P0-V-2` | Vultr | `ewr` | `vc2-1c-1gb` | $5.00/month |
| `P0-D-0` | DigitalOcean | `nyc3` | `s-1vcpu-512mb-10gb` | $4.00/month |
| `P0-D-1` | DigitalOcean | `nyc3` | `s-1vcpu-1gb` | $6.00/month |
| `P0-D-2` | DigitalOcean | `nyc3` | `s-1vcpu-2gb` | $12.00/month |

## Branch Deployments

Deploy every configured service from the currently checked-out Git branch:

```bash
selfrun deploy branch
```

Selfrun creates or reuses a child environment under the configured main app.
Each new branch inherits its parent's plan unless `--plan` or YAML `plan` selects another one. Each branch environment has its own VPS, runtime, database,
deployments, and domains. The main app's secrets are copied when the branch is
first created. A branch such as `feature/cart` is normalized to `feature-cart`;
its public service hostname ends in `-feature-cart.app.muni.dev`.

Destroy a branch environment:

```bash
selfrun branch destroy
```

When several branches exist, the CLI shows a selection list. Destruction always
requires confirmation. You can select directly with
`selfrun branch destroy feature-cart`.

## `selfrun.yml` Reference

Default config resolution checks `selfrun.yml`, then falls back to `selfrun.yml` and `selfrunconfig.yml`.

Minimal backend app:

```yaml
app: my-api
appId: app_123
database: postgres
services:
  backend:
    sourcePath: .
    dockerfile: Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
```

Independent frontend and backend configs can point at the same app:

```yaml
# selfrun.frontend.yml
app: teamcore
appId: app_123
database: postgres
services:
  frontend:
    sourcePath: modules/ui/dashboard
    port: 3000
    public: true
    path: /
    healthPath: /
```

```yaml
# selfrun.backend.yml
app: teamcore
appId: app_123
database: postgres
services:
  backend:
    sourcePath: modules/api
    dockerfile: modules/api/Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
    env:
      ASPNETCORE_ENVIRONMENT: Staging
```

Deploy each service independently:

```bash
selfrun deploy backend --config selfrun.yml
selfrun deploy --config selfrun.backend.yml
selfrun deploy --config selfrun.frontend.yml
```

Custom multi-service deployment file:

```yaml
app: my-platform
database: postgres
services:
  dashboard:
    sourcePath: dashboard
    port: 3000
    public: true
    path: /
    healthPath: /
  api:
    sourcePath: api
    dockerfile: api/Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
  worker:
    sourcePath: worker
    port: 8080
    public: false
    path: /
    healthPath: /health
```

Prebuilt image deployment:

```yaml
app: my-api
database: sqlite
services:
  backend:
    image: ghcr.io/acme/my-api/backend:abc123
    port: 8080
    public: true
    path: /
    healthPath: /health
```

Deploy prebuilt images with:

```bash
selfrun deploy --no-publish
```

## Root Fields

| Field | Required | Description |
| --- | --- | --- |
| `app` | Yes | Stable app slug. Use lowercase letters, numbers, dashes, or underscores. |
| `appId` | Yes | Canonical logical application ID. Runtime environment IDs are not accepted as application IDs; deployment selects a concrete environment before any build or upload. |
| `database` | No | `sqlite` or `postgres`. |
| `commitSha` | No | Optional source revision to attach to the deployment. |
| `services` | Yes | Map of service definitions. One to ten services. |

One config file targets one app. Multiple config files can share the same `appId`.

## Database Modes

`sqlite` stores data on the managed runtime disk. Use it for simple apps and low operational overhead.

`postgres` adds a managed Postgres service next to your app. Pass a password on first deploy:

```bash
selfrun deploy --pgpassword '<strong-password>'
```

## Service Fields

| Field | Required | Description |
| --- | --- | --- |
| `sourcePath` | Required for normal CLI deploys | Directory frozen as the local Docker build context. Explicit source mode uploads it as an artifact instead. |
| `buildMode` | No | `local` (default for sourcePath services) builds and pushes an image locally; `source` uploads source for a server build. |
| `dockerfile` | No | Dockerfile path. Defaults to Docker's normal lookup in `sourcePath`. |
| `image` | Required with `--no-publish`; optional otherwise | Full image reference for prebuilt-image deploys. Normal sourcePath deploys omit this and build/push a managed image instead. |
| `port` | Yes | Internal container port, `1` to `65535`. |
| `public` | Yes | Whether the service receives public HTTP traffic. The merged active app must have at least one public service. |
| `path` | Yes | Public route path. First-pass service subdomains require `/`. For private services, still set `/`. |
| `healthPath` | Yes | HTTP health check path. Must start with `/`. |
| `workload` | No | `stateless_http` declares an HTTP service with no local state or singleton jobs. Required on every service, including private HTTP services, for regional deployment when enabled. Omit it for workloads that do not meet those requirements. |
| `env` | No | String key/value environment variables for the service. |

Service names must use lowercase letters, numbers, dashes, or underscores.

Environment variable names must match:

```text
^[A-Za-z_][A-Za-z0-9_]*$
```

## Runtime Environment Variables And Secrets

Use `services.<name>.env` in `selfrun.yml` to set runtime environment variables for one service. `env` is a YAML mapping whose keys are environment variable names and whose values are strings:

```yaml
services:
  backend:
    sourcePath: .
    dockerfile: Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
    env:
      ASPNETCORE_ENVIRONMENT: Production
      FEATURE_FLAG_X: enabled
      API_BASE_URL: https://api.example.com
```

For multi-service apps, each service gets only its own `env` values:

```yaml
services:
  api:
    sourcePath: api
    port: 8080
    public: true
    path: /
    healthPath: /health
    env:
      ASPNETCORE_ENVIRONMENT: Production
      WORKER_QUEUE: default
  worker:
    sourcePath: worker
    port: 8080
    public: false
    path: /
    healthPath: /health
    env:
      WORKER_QUEUE: default
      JOB_CONCURRENCY: "4"
```

Environment variable names must match `^[A-Za-z_][A-Za-z0-9_]*$`. Values must be strings. Quote values such as numbers, booleans, empty strings, or values with special YAML characters when you need them to stay strings:

```yaml
env:
  JOB_CONCURRENCY: "4"
  FEATURE_ENABLED: "true"
  EMPTY_VALUE: ""
  CALLBACK_URL: "https://example.com/callback?source=selfrun"
```

During `selfrun deploy`, the CLI sends `services.<name>.env` to the Selfrun API with the deployment request. Selfrun stores those values with the deployment service record and forwards them to the deployment workflow as `services_json`. The runtime writes them into the generated Docker Compose `environment:` block for that service.

Do not commit sensitive values in `selfrun.yml`. Use `env` for non-sensitive runtime configuration only.

Use `secretEnv` when a service needs sensitive runtime environment variables. `secretEnv` maps the environment variable name that the container receives to a stored Selfrun secret name:

```yaml
services:
  backend:
    sourcePath: .
    dockerfile: Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
    secretEnv:
      MAPBOX_ACCESS_TOKEN: MAPBOX_ACCESS_TOKEN
      STRIPE_SECRET_KEY: STRIPE_SECRET_KEY
```

Set those stored secrets before deploying. Without `--service`, the CLI creates an app-scoped secret that any service can reference by name:

```bash
selfrun secrets set --app my-api MAPBOX_ACCESS_TOKEN
selfrun secrets list --app my-api
```

Use `--service` to create a service-scoped secret. Service-scoped secrets are only available to the matching service:

```bash
selfrun secrets set --app my-api --service backend STRIPE_SECRET_KEY --value "$STRIPE_SECRET_KEY"
selfrun secrets list --app my-api --service backend
selfrun secrets remove --app my-api --service backend STRIPE_SECRET_KEY
```

If you keep local secret values in `selfrun.secrets.env`, use dotenv-style `NAME=value` lines. Do not commit this file:

```dotenv
# selfrun.secrets.env
MAPBOX_ACCESS_TOKEN=pk_live_example
STRIPE_SECRET_KEY=sk_live_example
OPENAI_API_KEY=sk-proj-example
```

Then load it in your shell and write the values to Selfrun:

```bash
set -a
. ./selfrun.secrets.env
set +a

selfrun secrets set --app my-api MAPBOX_ACCESS_TOKEN --value "$MAPBOX_ACCESS_TOKEN"
selfrun secrets set --app my-api --service backend STRIPE_SECRET_KEY --value "$STRIPE_SECRET_KEY"
selfrun secrets set --app my-api --service worker OPENAI_API_KEY --value "$OPENAI_API_KEY"
```

`selfrun.secrets.env` (or `selfrun.secrets.env`) is a local helper file. During `selfrun deploy`, if the selected service's `sourcePath` contains this file, the CLI reads it and saves each `NAME=value` pair as a service-scoped Selfrun secret before creating the deployment. Both filenames are automatically excluded from source upload bundles. You can also store values manually with `selfrun secrets set`.

Prefer the interactive prompt. `--value` is intended for controlled CI scripts; values passed on a command line can be captured by shell history or process listings.

The left side of each `secretEnv` entry is the environment variable that the container receives. The right side is the stored secret name to read. Both must match `^[A-Za-z_][A-Za-z0-9_]*$`. `env` and `secretEnv` cannot define the same runtime environment variable.

Secret values do not belong in a deploy config. Keep `secretEnv` references in the selected deploy config, normally `selfrun.yml`, then write the actual values with `selfrun secrets set`.

Selfrun stores secret values in its OpenBao-backed secret store and stores only secret metadata in the control-plane database. During deployment:

- App-scoped secrets can be used by any service that references them in `secretEnv`.
- Service-scoped secrets can be used only by the matching service.
- If an app-scoped secret and a service-scoped secret have the same name, an explicit `secretEnv` reference uses the app-scoped secret.
- If a service has no `secretEnv` mapping, Selfrun injects all service-scoped secrets whose service name matches the deployed service, using each stored secret name as the container environment variable name.

App-scoped secrets are never injected automatically. Secret values are not returned by `selfrun secrets list`.

The reusable GitHub Actions workflow can pass `secretEnv` references, but it never accepts runtime secret values. Create or update secrets through the CLI or portal before deployment. See [GitHub Actions workflow documentation](github-actions.md#runtime-secrets).

Postgres passwords are handled separately. For Postgres deployments, pass the password with:

```bash
selfrun deploy --pgpassword '<strong-password>'
```

Selfrun stores that app-level Postgres password encrypted and reuses it on later deploys.

## Deploy

Build, publish, create deployment, and wait:

```bash
selfrun deploy
```

On deploy, the CLI requires `appId` in the selected config. App selection or app creation happens in `selfrun init`, not during deploy.

By default, Docker/buildx builds selected services on this machine for the target
Linux platform, pushes images to Selfrun's private registry, and deploys verified
immutable digests. Docker must be running. Use `--build-mode source` or service-level
`buildMode: source` to select source-upload/server-build mode.

Seed installs do not enable managed image publication by default. `init` still
writes source services with the default local build mode. On these instances,
run `selfrun deploy --build-mode source` for the first deploy and subsequent
deploys, or set `buildMode: source` under each `sourcePath` service in
`selfrun.yml`. A default deploy fails with `local_build_unavailable` and this
remedy before building or uploading anything; it does not silently change modes.

For managed images, Selfrun keeps the current image and the three most recent
distinct previous successfully deployed images for each service in each
environment. Failed and canceled deployments do not use rollback slots.
See [managed image retention](server-maintenance.md#managed-image-retention)
for configuration and how to inspect retired images.

Run deploy from the app's own repository or a directory that Git includes.
An app under a Git-ignored parent (for example `.local/`), or an ignored
Dockerfile, fails before upload and names the ignore rule to change. Move the
app, initialize its own repository, or include its build context in Git's ignore
rules before retrying. Normal ignored files such as `node_modules` remain
excluded without warnings.

CLI 2.0.0 shows image preparation in a colored panel with a ready/total service count,
current activity, elapsed time, and a fixed-height recent-output box. Warnings are
summarized; the complete sanitized log file path is printed after image preparation,
including on failure. Set `NO_COLOR=1` to disable colors. Redirected output and CI
use plain logs without cursor controls.

Deploy is service-scoped. The CLI publishes and sends only the selected services. Existing services for the same app that are omitted from the selected deployment remain active. Omission does not delete a service.

For a config with multiple services:

```bash
selfrun deploy backend
selfrun deploy frontend backend
selfrun deploy all
selfrun deploy --all
```

Running `selfrun deploy` without arguments automatically checks the SHA-256 checksum of each service against active services in the Selfrun API and deploys only changed or newly added services without prompting. If no services have changed, it informs you and exits cleanly. To deploy every service unconditionally, run `selfrun deploy all` (or `selfrun deploy --all`). To deploy a branch environment, `selfrun deploy branch` always deploys all services.

Common overrides:

```bash
selfrun deploy --database postgres
```

Deploy already-published images:

```bash
selfrun deploy --no-publish
```

## Status, Logs, And Apps

```bash
selfrun status
selfrun status <deployment-number>
selfrun status [deployment-number] --watch
selfrun logs [app-or-deployment-number]
selfrun deploy cancel <deployment-number>
selfrun apps list
selfrun apps inspect <app>
```

Deployments are identified by a number such as `20261110.1`: the UTC creation date and a counter for that organization and day. `deploy` prints the number it created, and `status`, `logs`, `deploy cancel` and `apps inspect` accept or display the same number. Numbers are validated locally; opaque internal IDs such as `dep_...` are not accepted.

A deployment number is only unique within its organization, so the CLI always sends the organization with it. The organization is `--organization <id>` when given; otherwise the token's only organization; otherwise the organization of the app in `selfrun.yml` (or `--config`). With several organizations and no config, pass `--organization`. Without a number, `status` and `logs` use the latest deployment in that organization.

`logs` treats a deployment number as a deployment and any other value as an app name or ID; app logs are runtime logs for that app.

`status` checks the current status of a deployment. Use `--watch` (or `-w`) to follow an ongoing deployment until completion. Deployment tracking automatically tolerates transient network disconnections and sleep/wake cycles, reconnecting when the network becomes available. Add `--diagnostics` to also print the internal deployment ID when correlating with support or server logs; ordinary output shows only the number.

`apps inspect <app> --environment <name>` prints the selected environment's sleep
policy (idle timeout and HTTP traffic activity), power state, address mode,
retained address, and snapshot time in UTC, along with the latest deployment and
active service inventory (public/private state, port, runtime state, and assigned
domains). Disabled policies and absent addresses or snapshots are explicit;
older servers that do not report sleep settings show them as unavailable.
`apps list` also shows application and environment deletion status and any stored
safe deletion error. When deletion blocks `apps inspect`, its error includes the
stored recovery guidance (when available). Follow that guidance to import or
reconcile the affected environment before retrying deletion in the dashboard;
the CLI does not provide a delete command.

## Service Subdomains

Public services get Selfrun subdomains under `app.muni.dev` (or your instance's `APP_DOMAIN`).

```bash
selfrun domains list --app <app>
selfrun domains add-subdomain --app <app> --service <service> --label <label>
selfrun domains disable --app <app> --hostname <host>
selfrun domains delete --app <app> --hostname <host>
```

`domains list` includes each hostname's service, status, runtime apply state,
TLS state, last applied timestamp, and last updated timestamp.

## Version And Help

Check the installed CLI version:

```bash
selfrun --version
selfrun -v
```

View CLI help, available commands, and options:

```bash
selfrun help
selfrun --help
```

Get detailed help for a specific command:

```bash
selfrun help deploy
selfrun deploy --help
```

## Environment Defaults

Show the active instance and resolved API URL:

```bash
selfrun --env
```

Supported environment variables:

| Variable | Description |
| --- | --- |
| `SELFRUN_TOKEN` | API key used by CLI commands. |
| `SELFRUN_APP_DOMAIN` | Application domain for an explicit API URL override; otherwise discovered from the instance. |
| `SELFRUN_API_URL` | Explicit API base URL override for CI/development. Takes precedence over the saved active instance; has no default. |
| `XDG_CONFIG_HOME` | Base directory for CLI configuration (defaults to `~/.config`). |
| `SELFRUN_CLI_TIMING_TRACE_OUTPUT` | Optional file to append deployment phase timings. |

### Dockerfile port detection

`init` and `add-service` read each service's Dockerfile independently and use its final stage's literal TCP `EXPOSE` ports instead of framework defaults. Named local base-stage exposures are inherited; unrelated build-stage ports are ignored. Multiple Node services retain their individual Dockerfile ports; the CLI does not renumber container ports. When multiple TCP ports are exposed, the wizard asks which port to route. Advanced and custom service flows also use these values. Without an exposed TCP port, existing framework defaults remain; add a matching `EXPOSE` before deployment. Variable-based or invalid port declarations require an explicit literal port. Deployment validation uses the same final-stage TCP port reader.

- Artifact Dockerfile paths are recorded relative to the archive root, including external Dockerfiles copied into `selfrun-artifact/Dockerfile`. This fixes builds whose Dockerfile lives outside the service source context.

Deploy completion and status output list every assigned service URL with its service name. App inspection and branch output also list all assigned URLs; no URL is treated as the main website.

- Private services: init/add-service explicitly ask whether each service should receive a public URL. Set `public: false` for internal APIs and workers; private containers have no host-port mapping and remain accessible to peer containers by service name. Making a service private disables its existing domain bindings and requests routing reconciliation; deployment responses omit private-service URLs. Workers may retain internal health listeners without public URLs. Portless worker processes remain a separate capability.

## Deployment failures

The CLI checks required `secretEnv` names before image builds and uploads. Secrets
from each service's `selfrun.secrets.env` (or `selfrun.secrets.env`) are synchronized during deployment;
other references must already exist for that service or at app scope. A missing
reference reports `missing_service_secret`, including the service, secret name and
environment variable, and exits with validation code 2. Configure the real secret
or remove its deployment reference until that integration is configured.

`selfrun status <deployment-number>` and `selfrun logs <deployment-number>` include
the deployment failure code and message. Secret-store outages report
`secret_store_unavailable`; preparation failures do not wait for an unrelated SSH
readiness timeout. CLI 2.0.1 requires the updated control API's
`POST /api/deployments/validate-secrets` endpoint for remote secret checks.

If an app revision fails its health check on the server, the deployment stays
failed with `health_check_failed`. The failure message leads with the rollback
outcome and the failed local health check; full container and proxy diagnostics
remain in `selfrun logs <deployment-number>`. Selfrun stops the candidate and
restores the previous running revision when available. The public URL never reaches
a candidate before it passes its health check. While an existing app's services are
replaced, its hostnames return `503 Deployment in progress` with `Retry-After: 30`.
The previous revision stops before the candidate starts, so one writable volume never
has two writers. For a healthy candidate, that maintenance window ends as soon as
container replacement and local health verification pass (typically seconds to tens
of seconds). For a failing candidate, the window remains open across container
replacement, up to the 60-second local health-check timeout (30 probes at 2-second
intervals), and rollback recovery while the previous revision and route are restored.
Named volumes are reused, not reverted: writes made by the candidate before the
failure remain. If there was no previous running revision, the failed candidate is
stopped and no new route is activated. If recovery does not complete, check the
deployment logs and resolve the reported problem on the target host before
redeploying. A later deployment attempts recovery once before starting another rollout.

## Local build visibility

CLI 2.0.2 creates a **Waiting for build** deployment before building local images.
The dashboard discovers it automatically, and that same record moves into the
deployment queue after image preparation succeeds. Build failures and cancellation
close the waiting record; an abandoned client expires after five minutes without
a heartbeat. Total elapsed time includes local preparation; queue time starts at
admission. Unchanged-service deployments do not create a waiting record.

Upgrade Selfrun's API, worker and dashboard before installing CLI 2.0.2. Local
builds require the new deployment preparation endpoints.

## Parallel local builds

Set `buildJobs` at the top level of `selfrun.yml` in CLI 2.1.1:

```yaml
buildJobs: 5
```

The default is 2 and the supported range is 1 to 10. Use
`selfrun deploy --build-jobs 3` to override the setting for one invocation.
All selected local builds finish before any uploads start. Direct-transport
images are staged in the local Docker image store; relay images are exported to
private OCI workspaces. The CLI uploads at most two images at a time, while
relay parts share the configured `--upload-concurrency` limit.

## Local image upload transport

Local builds remain the default. Choose how each locally built image is
published with `imageTransport` on a service in `selfrun.yml`:

```yaml
services:
  web:
    sourcePath: .
    imageTransport: auto
```

The default `auto` uses the object-storage relay when the selected Selfrun
instance advertises it; otherwise it uses the existing direct registry push.
Use `direct` to keep using the registry gateway or `relay` to require the
relay. An explicit relay selection fails before Docker preflight or build if
the instance does not advertise relay support. An operator can enable the
relay in the dashboard, under **Settings** → **Cloudflare**,
or with the server installer. Discovery picks it up without CLI changes. On older instances that omit
transport discovery, `auto` resolves to `direct`.

Override the setting for a deployment with
`selfrun deploy --image-transport auto|direct|relay`. Relay multipart uploads
use eight concurrent parts by default; set
`--upload-concurrency 1` through `32` to tune that per invocation. The CLI
exports a target-platform OCI image layout, verifies its blob digests, uploads
only missing layers to the instance's presigned object-store URLs, then waits
for the control plane to import and verify the image before deployment.
Presigned URLs and object-store credentials are not displayed or written to
the build log. Server-side source builds remain an option through
`buildMode: source` or `--build-mode source`; relay does not make VPS builds
necessary.

## Publish versioned assets

Define a build under `assets.<name>` in `selfrun.yml` with its `sourcePath`, `dockerfile`, and `outputPath`. Run `selfrun assets publish <name>` from the project. The CLI uploads the source for a server build, follows the deployment, and prints the release ID. With multiple environments, pass `--environment <name>`.

A service can consume the asset through `assetMounts.<name>`. Unpinned mounts pick up a published release without restarting the service. Set the mount's `releaseId` to keep using a specific version.

## Durable app storage

Hetzner apps can declare named writable volumes under each service’s `storage` mapping. See [configuration, retention and growth](durable-storage.md). Storage changes participate in deployment change detection.

## Named application environments

Available in CLI 3.1.0. Upgrade the API, worker and dashboard and apply the
`ApplicationEnvironments` database migration before creating named environments.

Each application has one or more environments with user-chosen names. Each
has its own managed VPS plan and provider, database, secrets, services, storage,
deployments and domains. New applications default to `production`; choose another
name in the dashboard when creating the app, or rename it later. Existing apps
retain their runtime and URLs as their `production` environment.

### Regional placement preview

Single-server hosting remains the default. For example, leave staging on its
existing plan and review regional placements for production separately. In
**Application settings**, open **Regions and traffic** for the environment, or
use the CLI from the application directory:

```sh
selfrun environments regions staging
selfrun environments regions production \
  --placement 'europe=Hetzner Europe=2' \
  --placement 'us-east=DigitalOcean US East=2'
```

The second command previews the complete ordered list and resolved provider
account, region, server size, image, architecture and desired count. Up to eight
placements can use one enabled plan each, with 1–16 servers per placement and 32
total. Add `--apply --confirm-cost` to save the same list, and add
`--confirm-removal` when reducing or replacing existing capacity. `--clear`
previews removing all placements; clearing is allowed only before regional
targets exist. If a revision conflict occurs, reload and review the plans and
placements again. Saving requires an instance operator with provider management
access, an eligible managed Cloudflare zone and a persistent environment without
custom provider SSH selection.

**Placement editing is not regional hosting activation.** Saving changes desired
state only. It does not provision or remove VPSs, switch DNS, authorize charges
or verify Cloudflare entitlements. Regional deployment is gated: do not save
placements on an environment that must continue deploying on a single server.
The ordinary `selfrun deploy --environment staging` flow stays unchanged for
environments without placements. `selfrun status <deployment-number> --targets`
and a deployment’s dashboard **Progress** view report the release targets when
available: healthy serving count, rollout state, reported deployment IDs, and
individual failures. These counts refer to the release snapshot, not current
desired capacity. Unknown health is not a failed probe, and serving deployment
IDs are reported per VPS, not per service.

The planned v1 routing path requires registry-backed images for explicitly
stateless HTTP services. Set `workload: stateless_http` on every service,
including private HTTP services; the declaration does not enable regional
dispatch or make source artifacts eligible. For a fresh regional environment,
review `selfrun environments regions production` and explicitly pin the
placement revision shown there when submitting the first release:

```sh
selfrun deploy --environment production --placement-revision 7
```

Replace `7` with the revision you reviewed. The CLI will not select or update
it for you. The flag submits the full service set with no build, artifact
upload, build preparation, or managed image publication. Configure
`database: none`, omit the single-server `plan`, and give each service a
registry image pinned by digest (`registry.example/web@sha256:…`). A target
set with different architectures needs a compatible multi-platform image.
The environment must have no prior releases, servers, targets, or domain
bindings. This command is not a dry run and does not enable the server’s
default-off admission gate. When admission is enabled, it can queue a release
subject to worker checks; an accepted request does not mean traffic is ready.
If the revision changed, review the placements again before choosing a new
revision. If the submission outcome is unclear, inspect deployment history
before doing anything else. The CLI does not automatically retry or fall back
to single-server mode. Redeploying or redispatching an admitted regional
release and migrating an existing single-server environment are not supported.

Routing also requires a previously enabled Load Balancing subscription on
the instance-managed Cloudflare zone, separate VPS and Cloudflare spending
approval, and no automatic temporary VPSs for rolling updates. Steering,
capability checks and readiness path configuration are not available in the
placement editor. Dynamic steering uses measured latency and is not a location
guarantee. If Dynamic is unavailable, ordered failover must be chosen
explicitly; it is never selected silently.

Use externally reachable shared dependencies and share session state and
uploads across regions. Local SQLite, colocated databases, writable local
volumes, singleton workers and scheduled sleep are not supported for this
mode. Traffic failover cannot protect existing connections, recover data or
keep a service running when every eligible pool or a shared dependency fails.

### Create and manage environments

```sh
selfrun environments list
selfrun environments rename production prod
selfrun environments create staging --plan p0-v-0
selfrun environments update staging --sleep-after on --traffic-activity off
selfrun environments update staging --sleep-after 4h
selfrun environments sleep staging
selfrun environments wake staging --keep-awake 4h --no-wait
selfrun deploy --environment staging
selfrun deploy all --environment prod
selfrun deploy api --environment staging
```

The plan determines the provider: for example, `p0-v-0` selects Vultr and
`p0-h-0` selects Hetzner. Plans are selected independently when environments are
created. Use `--database sqlite|postgres` on `environments create` to override the
application's database mode. All commands accept `--config path/to/selfrun.yml`.
The dashboard's app header switches environments; application settings manage the environment collection.

New configs store the logical application's `appId`; existing root and child runtime IDs remain supported through explicit server identity mappings. One config can target any persistent environment in that application. With one active environment,
`selfrun deploy` selects it automatically. With multiple active environments,
`--environment <name>` is required, including when the config points at an
environment's runtime ID. The dashboard default does not select a CLI target. Unknown names, zero-environment apps, and deleting/deletion-failed targets fail before building or uploading. `logs`, secrets, domains, and `assets publish` accept the same `--environment` selection when targeting an application. Deployment IDs remain direct targets.
Names use 1–63 letters, digits, dashes or underscores, starting with a letter or
digit; uniqueness and CLI selection ignore case. Public services receive separate subdomains per environment; for example, the
`web` service in `staging` uses `<org>-<app>-staging-web.<app-domain>`.
Existing production service subdomains stay unchanged. Names can be renamed without
changing runtime IDs or existing URLs. New environments start with empty secrets;
configure secrets and domains using the environment's runtime ID shown by
`environments list`. Branch previews remain a separate lifecycle and cannot be
combined with `deploy --environment`.

Sleep is opt-in. `environments list` includes the power state and next scheduled
sleep time. Set the idle timeout and whether HTTP requests count as activity with
`environments update`:

```sh
selfrun environments update staging --sleep-after on
selfrun environments update staging --sleep-after 4h --traffic-activity off
selfrun environments update staging --sleep-after off
```

`--sleep-after` accepts `on`, `off`, or a duration using `m`, `h`, or `d`
(30 minutes to 30 days). Enabling without a duration uses the API's default of
120 minutes on first enable and keeps the saved timeout on later enables.
`--traffic-activity on|off` controls whether HTTP traffic to the environment's
hostnames resets its idle timer. Sleep options can be used without SSH options,
or combined with the existing SSH selection update.

Run `environments sleep <name>` or `environments wake <name>` to request a
manual operation. Both commands wait for completion and print operation-step
progress by default; `--no-wait` returns the queued operation ID. Wake accepts
`--keep-awake <duration>` from 30 minutes to 24 hours. An operation failure
prints its API error code and exits non-zero. Deploying to a sleeping environment
requests a wake automatically; the CLI says when it is asleep or already waking.
Wake retries may resume the original acknowledged operation. Polling follows the
requested operation, ignoring stale terminal state from an earlier attempt.
If an acknowledged restore server stays missing or its status cannot be
retrieved for 30 consecutive seconds by default, wake reports a reconciliation
error and exits while background discovery continues. Brief provider errors or
missing observations remain retryable and do not end the wait. The grace period
resets when the exact server is observed again or a worker claim restarts.
Repeated failures in other restore steps also report a reconciliation warning;
the warning does not mean the acknowledged server is missing.
Check provider account access, inspect the reported server ID and retain the snapshot; Selfrun will
not submit a second restore create while its outcome is uncertain. Operators can
adjust the grace period with `Worker:EnvironmentPower:RestoreMissingServerTimeout`.

Sleep-enabled environments derive their address mode from their hostnames:
`dynamic` means Selfrun-managed hostnames follow the server's address after
wake, while `retained` keeps a public IPv4 address across sleep. Enabling sleep
can reserve an address. If that changes the address (including on DigitalOcean),
the CLI prints the old and new addresses and warns that custom domains must be
manually repointed to the new address. DNS records managed by Selfrun follow the
server automatically in either mode.

Deleting the main application deletes all its environments and branch previews.
Deleting a child environment through its app detail affects only that environment.
An application without a registered server can be deleted regardless of deployment
history or provisioning attempts. Deletion removes its system records without requiring
provider credentials or server discovery. Registered servers are deleted through their
registered provider account before the application records are removed.

### Personal SSH keys

Environments can install one personal SSH key on the VPS Selfrun provisions
for them, in addition to Selfrun's own deployment access. Select a key when
creating an environment, or when `selfrun init` creates a new app:

```sh
selfrun providers ssh-keys --plan small
selfrun environments create staging --plan small --ssh-key <key-id>
selfrun environments create staging --plan small --ssh-public-key-file ~/.ssh/id_ed25519.pub --ssh-key-name "Work laptop"
selfrun environments update staging --ssh-key <key-id>
```

- `--ssh-key` selects an existing key by the Selfrun key ID listed by
  `providers ssh-keys` for the plan's provider account (`--organization <id>`
  selects among multiple organizations; a provider account ID can be given
  instead of `--plan`). It requires an API key with `providers:read`.
- `--ssh-public-key-file` reads one Ed25519 or RSA (at least 3072-bit) OpenSSH
  public key line, at most 16 KiB. Private keys, multiple keys and
  `authorized_keys` options are rejected before any request; only the key type
  and data are sent. `--ssh-key-name` names the key (default: the key comment,
  then the file name) and is only valid with a file. Adding a new key requires
  `providers:write` (organization owner or admin).
- The two options are mutually exclusive. Omitting them creates an environment
  with Selfrun-only access. SSH-only `environments update` requires one of these
  options; sleep-policy-only updates do not. `rename` never changes the saved
  selection. Updates send the current selection revision and fail if it changed
  concurrently.
- Nothing is registered with the provider when you save. The key is registered
  and installed when Selfrun first provisions the environment's VPS. The
  selection is immutable once server allocation starts and never changes keys
  on a running server. `apps inspect` shows the selection, its registration
  state and, once known, the verified `ssh <user>@<address>` target.

Keep SSH selection out of `selfrun.yml`; it is environment provisioning
configuration. The CLI does not generate keys or open SSH sessions.
