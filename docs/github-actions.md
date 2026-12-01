# GitHub Actions Workflow

Use the reusable Selfrun workflow when you want GitHub Actions to deploy source artifacts through the Selfrun API.
To create or check your own control-plane VPS from Actions, see
[Seed a control plane](#seed-a-control-plane).

For self-hosting, pass your HTTPS API origin as `selfrun_api_url`. When the
instance has no managed registry, use `buildMode: source` for source-backed
services. Pin the reusable workflow to a reviewed commit and set
`selfrun_version` to a full CLI source commit SHA for repeatable builds.

## Prerequisites

Create a Selfrun API key in the console with these scopes:

- `deployments:create`
- `deployments:read`

Add these secrets to your app repository. Repository or organization secrets work.

| Secret | Required | Description |
| --- | --- | --- |
| `SELFRUN_API_KEY` | Yes | Selfrun API key from the console. |
| `SELFRUN_POSTGRES_PASSWORD` | Only for `database: postgres` | Postgres password used by the deployment. |

Add this repository or organization variable:

| Variable | Required | Description |
| --- | --- | --- |
| `SELFRUN_APP_ID` | Yes | App id from the Selfrun console URL, for example `app_52kqllu8k1nq4kg352kqllu8`. |

## Managed VPS Plans

The workflow deploys to the app selected by `app_id`. The app's managed VPS plan is selected in the Selfrun control plane, not in the customer workflow.

Current plan codes:

| Plan | Provider | Region | Provider SKU | Provider cost basis |
| --- | --- | --- | --- | --- |
| `P0-H-0` | Hetzner | `nbg1` | `cx23` | Original Hetzner plan |
| `P0-V-0` | Vultr | `ewr` | `vc2-1c-0.5gb-v6` | $2.50/month, IPv6-only |
| `P0-V-1` | Vultr | `ewr` | `vc2-1c-0.5gb` | $3.50/month |
| `P0-V-2` | Vultr | `ewr` | `vc2-1c-1gb` | $5.00/month |
| `P0-D-0` | DigitalOcean | `nyc3` | `s-1vcpu-512mb-10gb` | $4.00/month |
| `P0-D-1` | DigitalOcean | `nyc3` | `s-1vcpu-1gb` | $6.00/month |
| `P0-D-2` | DigitalOcean | `nyc3` | `s-1vcpu-2gb` | $12.00/month |

Set workflow permissions:

```yaml
permissions:
  contents: read
```

## Backend App

Create `.github/workflows/selfrun-deploy.yml`:

```yaml
name: Deploy With Selfrun

on:
  push:
    branches:
      - main
  workflow_dispatch:

permissions:
  contents: read

jobs:
  selfrun:
    uses: muniperez/selfrun/.github/workflows/customer-deploy.yml@<reviewed-commit-sha>
    with:
      selfrun_version: <reviewed-cli-source-commit-sha>
      app_id: ${{ vars.SELFRUN_APP_ID }}
      database: postgres
      services: |
        - name: backend
          sourcePath: .
          dockerfile: Dockerfile
          port: 8080
          public: true
          path: /
          healthPath: /health
    secrets:
      selfrun_api_key: ${{ secrets.SELFRUN_API_KEY }}
      postgres_password: ${{ secrets.SELFRUN_POSTGRES_PASSWORD }}
```

## Frontend And Backend App

```yaml
name: Deploy With Selfrun

on:
  push:
    branches:
      - main
  workflow_dispatch:

permissions:
  contents: read

jobs:
  selfrun:
    uses: muniperez/selfrun/.github/workflows/customer-deploy.yml@<reviewed-commit-sha>
    with:
      selfrun_version: <reviewed-cli-source-commit-sha>
      app_id: ${{ vars.SELFRUN_APP_ID }}
      database: postgres
      services: |
        - name: frontend
          sourcePath: ./modules/ui/dashboard
          port: 3000
          public: true
          path: /
          healthPath: /
        - name: backend
          sourcePath: .
          dockerfile: modules/api/Dockerfile
          port: 8080
          public: true
          path: /
          healthPath: /health
          env:
            ASPNETCORE_ENVIRONMENT: Staging
          secretEnv:
            MAPBOX_ACCESS_TOKEN: MAPBOX_ACCESS_TOKEN
    secrets:
      selfrun_api_key: ${{ secrets.SELFRUN_API_KEY }}
      postgres_password: ${{ secrets.SELFRUN_POSTGRES_PASSWORD }}
```

## Inputs

| Input | Required | Default | Description |
| --- | --- | --- | --- |
| `app_id` | Yes | | App id from the Selfrun console URL. Pass `${{ vars.SELFRUN_APP_ID }}` from the caller workflow. |
| `database` | No | `sqlite` | `sqlite` or `postgres`. |
| `selfrun_environment` | No | `prod` | `prod` or `staging`. `prod` uses the production API; `staging` uses `https://api.cloud-dev.muni.dev`. |
| `services` | Yes | | YAML service array. Uses the same service fields as `selfrun.yml`, with `name` added because a workflow input cannot receive the keyed `services` map directly. |
| `selfrun_version` | Yes | | Full lowercase CLI source commit SHA or exact CLI version tag (for example `v3.1.0`). Branches, `latest`, and `server-v*` tags are rejected. The workflow builds this source using Git and the .NET 10 SDK. |
| `selfrun_api_url` | No | | HTTPS API origin for a self-hosted instance. |
| `selfrun_app_domain` | No | | Application domain (`APP_DOMAIN`) for a self-hosted instance. |

## Services

`services` accepts a YAML array with one mapping per service:

```yaml
services: |
  - name: backend
    sourcePath: .
    dockerfile: Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
```

| Field | Required | Description |
| --- | --- | --- |
| `name` | Yes | Service name. Must use lowercase letters, numbers, dashes, and underscores. |
| `sourcePath` | Required for artifact-backed services | Directory bundled into the deployment artifact and used as the internal workflow Docker build context. |
| `dockerfile` | No | Dockerfile path. Defaults to Docker's normal lookup in `sourcePath`. |
| `image` | Required for prebuilt image services; optional when `sourcePath` is set | Full image reference for prebuilt-image deployments. Source-backed services should normally omit this. |
| `port` | Yes | Internal container port, `1` to `65535`. |
| `public` | Yes | Whether the service receives public HTTP traffic. At least one service must be public. |
| `path` | Yes | Public route path. Must start with `/`. |
| `healthPath` | Yes | HTTP health check path. Must start with `/`. |
| `env` | No | String key/value environment variables for the service. |
| `secretEnv` | No | String key/value references to Selfrun app secrets. Values must be created through the CLI or portal before deployment. |

## Runtime Secrets

Do not put `${{ secrets.MY_SECRET }}` inside the `services` input. GitHub does not expose the `secrets` context inside reusable workflow `with` inputs, and secret values could be copied into publish-job outputs.

Runtime secret values are not passed through this GitHub workflow. Add them through the Selfrun CLI or the app portal before deploying:

```bash
selfrun secrets set --app my-api MAPBOX_ACCESS_TOKEN
```

In the portal, open the app, go to **Secrets**, and create the app secret there.

Use `secretEnv` only for non-sensitive references from container environment variable names to stored Selfrun secret names:

```yaml
services: |
  - name: backend
    sourcePath: .
    dockerfile: Dockerfile
    port: 8080
    public: true
    path: /
    healthPath: /health
    secretEnv:
      MAPBOX_ACCESS_TOKEN: MAPBOX_ACCESS_TOKEN
```

The workflow sends `secretEnv` references to the Selfrun API. Selfrun resolves the values server-side from its OpenBao-backed secret store during deployment. Any service can reference an app secret by name. If a referenced secret does not exist, deployment validation fails.

## What The Workflow Does

The workflow runs one deploy job:

- checks out the repository
- clones and verifies the selected CLI source revision, then builds the CLI with the .NET 10 SDK in a separate runner-temporary directory
- converts the `services` YAML input into a temporary `selfrun.yml`
- runs `selfrun deploy --all --config selfrun.yml`

The CLI uploads zip source artifacts to the Selfrun API. The internal
Selfrun deploy workflow downloads, verifies, builds, and publishes those
artifacts before running the same image-based runtime deploy.

The deploy job summary includes:

- App ID
- Customer workflow execution ID and link

When a Selfrun API request fails, the CLI prints the API error message. Validation failures include field-level details where available.

## Postgres

When `database: postgres`, pass:

```yaml
secrets:
  postgres_password: ${{ secrets.SELFRUN_POSTGRES_PASSWORD }}
```

For SQLite, omit `postgres_password`.

## Self-hosted domains

Set `selfrun_api_url` to your HTTPS API origin and `selfrun_app_domain` to
that installation's APP_DOMAIN. The latter sets `SELFRUN_APP_DOMAIN` for
framework host validation. Both are required when selecting a self-hosted instance.
Select a CLI source revision containing these options with `selfrun_version`.

## Seed a control plane

`seed.yml` is a separate reusable workflow that wraps the stateless
`selfrun seed check|plan|apply` CLI so a fresh GitHub-hosted runner can
create or continue your **own** first control-plane VPS. It needs no fork,
existing Selfrun instance, persistent runner, Docker image or external state
service. Progress lives with the provider and on the VPS; every run starts
from your Environment settings/secrets and the live provider/host state.
Start at the [website connection generator](https://muniperez.github.io/selfrun/seed.html),
then follow the steps below in **your own repository**.

This is source functionality, not a release or live-provider qualification.
Select an exact signed Selfrun CLI tag or the full SHA of a Selfrun commit
on canonical `main`. Signed server installation is the default, including
when the CLI is built from a SHA. A compatible signed server release is required
unless you explicitly select [TEST local source](#test-local-source-build-and-seed).
No example version or SHA placeholder is an available release or approval to use it.

**Current pre-release route:** signed V1 is unavailable. For an explicitly
authorized TEST installation, select **Explicit local-source TEST build** in
the generator and enter **`server-v1.0.0-local.seed1`**. The caller below pins
both workflow and CLI/server source to reviewed canonical-main ancestor
`5d3d09dab9951457b7f91fe36a71ef171f652433`. That pin is a reviewed source
example, not a signed release, provider availability promise or spending
authorization. Live acceptance [#464](https://github.com/muniperez/selfrun/issues/464)
remains open; publishing this page does not qualify the flow.

### Before opening the generator

- Have a GitHub repository where Actions is enabled, permission to commit a
  workflow on its default branch, and permission to manage Environments,
  variables, secrets and deployment protections. Verify which protection rules
  your GitHub plan supports; do not assume required reviewers are enforced.
- Have a funded provider account with explicit authority to create a billable,
  dedicated Ubuntu 24.04 VPS, an independently checked region/size/architecture,
  quota and capacity. The conservative floor is 2 CPUs, 2 GiB RAM and 20 GiB
  disk, not qualified production sizing. Review the
  [provider permissions](seed.md#before-starting): Hetzner needs a project
  read/write token; DigitalOcean needs account/VPC/catalog/SSH-key/Droplet
  access and an existing default VPC in the region; Vultr needs provisioning
  access and an API IP allowlist compatible with the runner.
- Obtain **account scope independently**, not from a token string. Hetzner:
  `hetzner-project:YOUR_PROJECT_ID` from the authenticated project console
  (a caller assertion, not API proof). DigitalOcean: `DigitalOcean team <team.uuid>`
  from the Account API, or `DigitalOcean account <account.uuid>` only when no
  team is present. Vultr: `Vultr account <lowercase SHA256 of account email>`.
  See [exact account-binding rules](stateless-seed.md#protected-configuration-and-user-owned-key).
  Never invent a scope to bypass a mismatch.
- Control the dashboard hostname, its `api.` hostname, and a separate application
  suffix. Have provider **browser console** access for host verification.
  Permit root key-based TCP 22 from Actions and your workstation, public TCP
  80/443, and outbound HTTPS for installation. Seed does not configure firewalls.
- Keep a trusted workstation with OpenSSH, a secure editor and the matching
  CLI for the private recovery handoff below. For this TEST example,
  [build/install from the exact source SHA](cli-distribution.md#explicit-exact-source-mode)
  above using Git and .NET 10; do not substitute a historical `v1.0.0` CLI.
  No local Docker is required for the Actions/recovery route.

### Set up

1. Create a GitHub Environment in your repository, for example
   `selfrun-seed`. Add **required reviewers** (strongly recommended for
   `apply`, which can create a billable VPS) and restrict deployment branches
   to your default branch.
2. Use the website seed generator to create a **non-secret connection string**.
   Save it as **Environment variable** `SELFRUN_SEED_CONNECTION`. Keep the same
   generated `seedId` across edits and reruns. Settings include `provider`,
   **`providerAccount`** (stable account scope, never a credential), placement,
   domains and exact `serverVersion`. Credentials never belong in the generator
   or connection string. Actions accepts this string directly; the later
   workstation recovery export needs a protected JSON copy as shown below.

   Region and size offer published provider choices, with **Custom** last for
   exact IDs. Custom reveals a labeled manual input; absent or unusable provider
   data falls back to manual entry without blocking the generator. Check the
   displayed collection time and official sources: snapshots, resource counts
   and indicative prices do not promise availability. Choices filter by
   architecture and known region availability; an empty availability list is
   unknown. Changing provider requires explicitly confirming placement/image
   IDs, not accepting a silently substituted choice. Imported IDs and the
   original seed identity are preserved, including unknown Custom IDs.

   The connection, settings summary and caller YAML update while you edit or
   load a saved connection; **Review settings** is optional. Incomplete or invalid
   settings clear stale copyable output. Creation still uses official Ubuntu
   24.04 only; optional image choices record an **existing target's** identity,
   never select arbitrary creation images. The page makes at most one
   credential-free, same-origin GET for `provider-catalog.json` at startup.
   No entered settings are sent, persisted or written to the URL.

   Add these **Environment** secrets. Repository-secret duplicates are not needed.

   | Secret | Required | Contents |
   | --- | --- | --- |
   | `SELFRUN_SEED_SSH_KEY` | For `plan`/`apply` | **Unencrypted** OpenSSH private key used as the seed root identity. |
   | `SELFRUN_SEED_PROVIDER_CREDENTIAL` | For initial creation | Provider API credential. Optional for an explicit existing target. |

   Legacy callers may instead retain secret `SELFRUN_SEED_CONFIG` containing
   [schema-1 seed JSON](stateless-seed.md#protected-configuration-and-user-owned-key).
   It is now optional at the workflow interface, not removed. Supplying legacy
   JSON together with either connection-string source fails as ambiguous; remove
   the legacy secret when migrating. Legacy embedded credentials remain supported,
   with the separate credential secret taking precedence.

   Generate a dedicated key in a private, non-shared directory, never in the
   repository's tracked files. For example, from your clean Selfrun checkout
   after confirming `.local/artifacts/` is ignored:

   ```sh
   umask 077
   mkdir -p .local/artifacts/seed-private/keys .local/artifacts/seed-private/reports
   chmod 700 .local/artifacts/seed-private .local/artifacts/seed-private/keys .local/artifacts/seed-private/reports
   ssh-keygen -t ed25519 -N '' -f .local/artifacts/seed-private/keys/selfrun-seed
   ```

   Do not overwrite an existing identity. Put the **private** file into the
   Environment secret through GitHub's secret UI/secure secret tooling, not
   logs or workflow YAML. Keep the same protected workstation key for export
   and an encrypted offline backup; only its public half goes to the provider.
   GitHub Actions has no interactive passphrase and the
   workflow does not use an SSH agent, so encrypted keys are rejected. Anyone
   who can run jobs in this Environment can use the key: protect it with
   reviewers and branch rules, and rotate it if exposed.
3. Commit a caller workflow such as `.github/workflows/selfrun-seed.yml`:

```yaml
name: Selfrun control plane

on:
  workflow_dispatch:
    inputs:
      operation:
        type: choice
        options: [check, plan, apply]
        default: check
      approve:
        description: Approval digest from a reviewed plan (apply only)
        type: string
        default: ""
      new_seed:
        description: Allow creating a new VPS (use the same value for plan and apply)
        type: boolean
        default: false

permissions:
  contents: read

jobs:
  seed:
    uses: muniperez/selfrun/.github/workflows/seed.yml@5d3d09dab9951457b7f91fe36a71ef171f652433
    with:
      operation: ${{ inputs.operation }}
      approve: ${{ inputs.approve }}
      new_seed: ${{ inputs.new_seed }}
      environment: selfrun-seed
      selfrun_version: 5d3d09dab9951457b7f91fe36a71ef171f652433
      artifact_source: local-source # Explicit TEST trust; not a signed release
```

The website's generated YAML deliberately leaves both pins unresolved. Replace
them with the reviewed SHA above for this TEST example, select the same
`artifact_source: local-source`, and select your Environment when dispatching
that caller. The example here instead fixes `environment: selfrun-seed`.
Commit the caller to the default branch so it appears in
**Actions → Run workflow** under **Selfrun control plane** (this example) or
**Seed Selfrun** (generated YAML). For a future signed install,
independently verify available compatible assets before changing the artifact
source, CLI selector and server version; there is no fallback.

No caller-side `secrets` mapping or `connection_string` input is needed:
the executing job reads its selected Environment directly. Legacy callers
can retain their explicit same-named `SELFRUN_SEED_CONFIG` secret mapping
instead of defining the connection variable.

The caller job cannot set `environment`; the reusable workflow binds the
`environment` input on its own executing job, so Environment protection rules
run before the job can use its Environment secrets. Keep the **same names**
in Environment storage and the reusable workflow (and any legacy caller mapping);
do not rename them to lowercase aliases. An Environment-only secret is not
available to the caller job: the executing job resolves it by its original
name from the selected Environment, overriding any caller-supplied value of
that name. No repository-secret duplicates or `secrets: inherit` are needed.
The executing job also resolves `vars.SELFRUN_SEED_CONNECTION` **after**
binding that Environment. Do not pass `${{ vars.SELFRUN_SEED_CONNECTION }}`
from the caller: Environment variables are not available there. Optional
`connection_string` overrides the executing job's variable, not legacy JSON.
The workflow explicitly fails at runtime if required settings or secrets are empty.

The connection uses `selfrun://seed?` and UTF-8 form URL encoding (spaces may
use `+` or `%20`; a literal plus is `%2B`). Keys are case-sensitive. Duplicate,
unknown or credential fields, malformed escapes/UTF-8, controls, empty values,
userinfo, ports, fragments and nonempty paths other than `/` fail closed.
Required fields are `seedId`, `provider`, `providerAccount`, `region`, `size`,
`domain`, `appDomain`, `serverVersion`; optional fields are `architecture`
(default `linux/amd64`), `initialCreationIntent`, `serverId`, `ipv4`,
`hostFingerprint`, `image`, `primaryIpId`. Target details require `serverId`;
the wrapper maps these flat fields into the existing protected `target` object
and injects `schemaVersion: 1`. Existing CLI validation remains authoritative.

Local synthetic tests check these names and protected-input handling; they
do not prove GitHub-hosted Environment-only resolution. Verify that separately
with no repository-secret duplicates as part of live acceptance, separately
from source integration and publication.

### Inputs and outputs

| Input | Required | Description |
| --- | --- | --- |
| `operation` | Yes | `check` (read-only), `plan` (read-only) or `apply`. |
| `environment` | Yes | GitHub Environment holding the seed secrets and protection rules. |
| `selfrun_version` | Yes | Exact signed CLI tag `vX.Y.Z[-prerelease]` (verified binary install) or full lowercase canonical-`main` commit SHA (explicit source build with the .NET 10 SDK). Branches, `latest` and `server-v*` tags are rejected. There is no fallback between the two modes. |
| `connection_string` | No | Explicit non-secret connection string overriding the executing Environment's `SELFRUN_SEED_CONNECTION` variable. Mutually exclusive with legacy JSON. Normally omit this input. |
| `artifact_source` | No | `signed` (default) or explicit TEST `local-source`. Local source requires a full canonical-main SHA in `selfrun_version` and `serverVersion: server-vX.Y.Z-local.NAME` in the generated settings. |
| `approve` | For `apply` | 64-character approval digest printed by a reviewed `plan`. Rejected for other operations. |
| `new_seed` | No | Default `false`. For initial `plan`/`apply`, also requires explicit `initialCreationIntent` in the protected config. Rejected for `check`. |
| `report_artifact_name` | No | Default `selfrun-seed-report`. Use distinct names when one run calls the workflow more than once. |

Outputs: `result` (`success`, `handoff_pending`, `upgrade_required`,
`reconciliation_required` or `error`), `classification` and `approval_digest`.

`apply` runs only from `workflow_dispatch`; `check` may also run on
`schedule`. Other events, including `push` and pull requests, are refused.

### TEST local-source build and seed

For an unpublished TEST candidate, set `artifact_source: local-source` in
the caller, select a reviewed **full canonical-main source SHA** as
`selfrun_version`, and generate settings with a distinct version such as
`server-v1.0.0-local.seed1` for the reviewed example above. Unmerged branch SHAs
are not accepted. The workflow uses the existing source installer to build the matching CLI and verifies its
reported source SHA. It checks out that same revision separately and invokes
`python3 -B scripts/self-hosting/local_source.py package --version 1.0.0-local.seed1`
with output under the clean checkout's ignored `.local/artifacts/`.
Build outputs and protected configuration are kept outside the packaging checkout.

The existing packager derives bytes only from committed source plus the reviewed
version. Fresh plan/apply runners use the same archive basename and produce the
same archive SHA256. Both CLI operations receive that archive and digest through
`--local-source` and `--source-sha256`; archive identity, version and source are
bound into approval. Review the conspicuous **TEST — NOT signed release trust**
summary, archive digest and exact plan before approving. `check` remains read-only
and requires no source archive.

This is explicit **operator-pinned-local-source** authority, not signed-release
verification. There is no download/signature failure fallback or publication.
Product images build on the VPS using the existing local-source installer.
It cannot upgrade a ready local-source installation: preserve it and follow the
existing maintenance/authorization boundaries rather than replacing it.
See the [local-source interface](stateless-seed.md#explicit-local-source-alternative).
Hosted Environment resolution, independent fresh-runner plan/apply execution,
and live installation/browser/recovery qualification remain separate gates;
local tests are not those gates.

### Create, trust and continue on the same VPS

1. In your repository's **Actions → Selfrun control plane → Run workflow**
   (or **Seed Selfrun** for the generated caller, selecting your Environment),
   select `check`, leave `approve` empty and `new_seed` **false**.
   `check` inspects an explicit existing target without changing anything.
   Before first creation, no explicit target normally returns
   `reconciliation_required`; this read-only result does not authorize creation.
   Missing target or inventory is not evidence that an earlier create failed.
2. Dispatch `plan`, with `approve` empty and **`new_seed: true`** for a first
   creation: review placement,
   prices, release and target in the job summary with its **approval digest**.
   For initial creation, include the separate provider credential secret and
   select explicit creation intent in the generator (`initialCreationIntent` =
   `one-authorized-creator-no-unresolved-create`) with no existing server.
   Legacy JSON uses
   `"initialCreationIntent": "one-authorized-creator-no-unresolved-create"`
   in `SELFRUN_SEED_CONFIG` with no `target`. This, together with `new_seed: true`,
   asserts that there is exactly one authorized creator and no unresolved prior
   request. Never repeat the assertion after an uncertain create; reconcile first.
3. Dispatch `apply` with `approve: <digest>` and **`new_seed: true` again**.
   Use exactly the connection, key, credential, source and version you planned.
   Complete any Environment reviewer approval separately. The fresh
   runner re-plans; the CLI refuses the digest if the configuration, prices,
   SSH key, release or target changed. A changed plan cannot approve itself:
   plan and review again.
4. Handoff: after creation the run ends with `handoff_pending`. Read the server
   details from the job summary or validated report and verify them in the provider's
   authenticated console. Resume the same seed in the generator: copy report
   `target.id` to `serverId`, `target.address` to `ipv4`, `target.image` to `image`
   and `target.primaryIpId` to `primaryIpId` if reported. Obtain `hostFingerprint`
   independently: open that server's **authenticated provider browser console**
   (not SSH to the untrusted address), confirm its resource ID and run:

   ```sh
   ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub -E sha256
   ```

   Copy only the `SHA256:...` fingerprint into the generator's existing-target
   field. A public `ssh-keyscan` result alone is not independent verification.
   Replace the Environment connection variable with the new
   generated string, preserving `seedId`. For legacy `SELFRUN_SEED_CONFIG`,
   map report `target.id` to
   config `target.serverId`, `target.address` to `target.ipv4`, `target.image` to
   `target.image`, and `target.primaryIpId` to `target.primaryIpId` if reported.
   If the report has no address yet, obtain it from the authenticated inventory.
   `target.image` is required for initial host-only preparation without provider
   inventory access. Never use an unverified scan for `target.hostFingerprint`.
5. **Uncheck the generator's initial-creation assertion**, generate/save the
   updated connection, set `new_seed: false`, and dispatch a new
   `plan` and `apply` with the **new** reviewed digest to continue on that VPS. DNS,
   TLS and browser setup waits are also reported as `handoff_pending`.
   Keep the same server and identity throughout. After any changed plan,
   review a new digest before applying; do not reuse the creation digest.
6. In your DNS provider, create **A records** for your dashboard hostname
   (`cloud.example.com`) and API hostname (`api.cloud.example.com`) to the
   confirmed VPS IPv4. Remove conflicting records and allow propagation;
   use the report's exact names/address. Do **not** point `*.apps.example.com`
   at this control plane: application-node routing is separate. Continue
   plan/apply with `new_seed: false` as required until HTTPS/setup is available.
7. Complete the private export and browser setup below, then dispatch `check`
   with `new_seed: false` and empty `approve`. Inspect live health and browser
   progress, not just a green job or `current` classification. `handoff_pending`
   is a successful workflow with work still outstanding, not a ready install.

After a timeout, cancellation or uncertain create, **stop and reconcile**
resources, pending requests and billing in the authenticated provider console
(or support). Never retry creation, check the assertion again, generate a new
seed ID or delete keys/reports to make a run look fresh. Ready local-source
installations have **no seed upgrade path**; preserve them, never reinstall to
work around an upgrade result.

### Private recovery export and browser setup

Actions intentionally exports **neither** setup tokens **nor** OpenBao recovery
material. Its downloadable report is non-secret observation, **not** a seed
config or backup. A copy left only on the VPS is not independent custody.

On the trusted workstation holding the same private key, install/build the
matching pinned CLI (see prerequisites). The CLI does **not** accept the
`selfrun://seed?` URI as `--config`, and the website has **no JSON-download
button**. Use a secure local editor to create
`.local/artifacts/seed-private/seed-config.json` from this template, copying
the **exact decoded settings from your saved continuation connection** and
the verified existing target. Do not copy example values literally:

```json
{
  "schemaVersion": 1,
  "seedId": "YOUR_SAVED_32_LOWERCASE_HEX_SEED_ID",
  "provider": "hetzner",
  "providerAccount": "hetzner-project:YOUR_PROJECT_ID",
  "region": "YOUR_REGION",
  "size": "YOUR_SIZE",
  "architecture": "linux/amd64",
  "domain": "cloud.example.com",
  "appDomain": "apps.example.com",
  "serverVersion": "server-v1.0.0-local.seed1",
  "target": {
    "serverId": "YOUR_VERIFIED_SERVER_ID",
    "ipv4": "203.0.113.10",
    "hostFingerprint": "SHA256:YOUR_INDEPENDENTLY_VERIFIED_FINGERPRINT",
    "image": "YOUR_REPORTED_IMAGE_ID"
  }
}
```

`serverId`, `ipv4`, `hostFingerprint`, `image` and optional `primaryIpId`
move from the URI's flat fields into `target`; add `schemaVersion: 1`,
keep all other settings unchanged and omit `initialCreationIntent`.
Decode URL encoding (`+` is a space, `%2B` a literal plus); the generator's
review summary displays decoded settings. Include the reported image for
host-only preparation. Do not include a provider credential: explicit pinned
target check/export does not require one. This config is local recovery input,
not an additional Actions secret; keep the Environment connection variable.

Keep all containing directories owner-only (0700), the config/key 0600 or
0400, with no symlinks or group/world-writable ancestors. On Windows use
equivalent protected ACLs. The following Unix commands assume the ignored,
private directories created above and run from the same clean checkout:

```sh
chmod 600 .local/artifacts/seed-private/seed-config.json
cd .local/artifacts/seed-private
selfrun seed check --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/selfrun-seed
selfrun seed export --config seed-config.json --report reports/seed-report.json \
  --ssh-key keys/selfrun-seed --recovery-dir private-recovery --setup-token
```

No URI flag, source archive or provider token is required for this export.
If installation has not produced recovery outputs yet, finish the reported
Actions continuation first; do not reset or reinitialize OpenBao.
In the exported `private-recovery/installation.json`, `setupTokenFile` names
the token file beside it. Read that file in a **private local editor**, never `cat` it into
terminal logs, tickets or Actions. At the verified HTTPS
`https://cloud.example.com/setup`, enter the token manually (never in a URL)
and complete owner-account setup; verify sign-in at `/sign-in`.
Omit `--setup-token` for later recovery-only exports.

Independently encrypt, back up and verify the exported original recovery
shares, root-token/CA-key material and any backup-encryption key, plus your
connection/config and private SSH key. Keep recovery files outside the public
report directory and out of Git, Actions artifacts and chat. Export does not
rotate secrets or overwrite conflicting files; interrupted export can resume
into the same protected destination. See
[portable report and private handoff](stateless-seed.md#portable-report-and-private-handoff)
and [lost-access recovery](stateless-seed.md#lost-access-and-independent-recovery).
A final live `check`, successful browser sign-in and verified independent
backup are separate completion checks; none proves the others.

### Results

| Exit code | Result | Job | Meaning |
| --- | --- | --- | --- |
| `0` | `success` | Succeeds | Completed (plan computed, apply step done, or check current). |
| `10` | `handoff_pending` | Succeeds with a warning | A user action is required (host fingerprint, DNS, TLS or browser setup). Complete it, then rerun. |
| `11` | `upgrade_required` | Fails | The installed release differs from `serverVersion`. Use the existing coordinated [server maintenance](server-maintenance.md) upgrade. The workflow never upgrades. |
| `12` | `reconciliation_required` | Fails | Provider or host state is ambiguous or conflicting, including an uncertain create. Reconcile in the provider console; do not retry blindly or create another VPS. |
| Other | `error` | Fails | CLI or input error. No automatic retry. |

The job summary shows the operation, result, classification, successful plan
and approval digest, SSH key fingerprint, target details, reasons and next
actions, read from the CLI's `selfrun-seed-report` (`schemaVersion` 1).
Raw CLI output is not published. Invalid reports and reports containing
supplied secrets fail the job, set `result` to `error`, and publish neither an
approval digest nor an artifact. Short credentials can conservatively cause
rejection if they collide with otherwise public report text. The non-secret JSON
report is uploaded as an artifact for 30 days, readable by anyone with read access to
the repository's Actions runs. It is a convenience snapshot, never the source
of truth; losing it does not affect the installation. Artifact transport failure
emits a warning in the log and job summary without changing the seed outcome
or masking CLI/report validation failures. Do not retry `apply` merely to
recover an artifact.

### Security and limits

- Workflow permissions are `contents: read`; actions are pinned by commit
  SHA. The caller repository is not checked out.
- Secrets are written to a fresh owner-only (`0700`/`0600`) runner directory
  without links or group/world-writable ancestors, passed to the CLI as files,
  and deleted in an always-run cleanup step. The configuration is never
  printed; extracted credentials are additionally masked. Raw CLI output
  cannot issue workflow commands. A report containing supplied secret material is
  not uploaded.
- The installer is pinned to a reviewed Git blob and verified by SHA-256, independent of the selected CLI ref.
  Binary installs verify the Sigstore-signed release inventory and compare
  its installed source revision to the resolved tag. Source builds use only
  the exact supported canonical commit. Cosign 2.6.5 is installed from its
  official release with a pinned SHA-256 for server release verification.
- `apply` runs one at a time across **all** Environments within the calling repository
  (`cancel-in-progress: false`; a newer queued apply replaces an older queued
  one). This is not a lock across repositories, workstations or other CLI
  users: keep a single creator per `seedId`. If a create may have happened
  but cannot be confirmed, the CLI stops for reconciliation rather than
  creating again.
- No automatic upgrade, rollback, replacement, DNS change, firewall change or
  retry is performed.
- GitHub-hosted runners use changing public IP addresses. The provider API and
  the VPS (TCP 22) must be reachable from them. Vultr API access-control lists
  must allow the runner, so either adjust them deliberately or use a runner
  with a stable egress address. The workflow never changes access controls.
