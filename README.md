# Selfrun

Selfrun is a self-hosted platform for **application hosting and deployment**. Give your coding agent a CLI to provision infrastructure, deploy an app, and inspect the running services on your own servers.

![Selfrun console showing an application environment, its runtime status, and global navigation](docs/assets/screenshots/console.png)

## How Selfrun works

1. **Run your own instance.** Your Selfrun dashboard and API run on a dedicated VPS. You and your agents connect the CLI to that instance to manage projects.
2. **Bring your VPS provider.** Connect a Hetzner, DigitalOcean, or Vultr account. Choose a region and server size, save them as a named plan, and Selfrun provisions machines in that account. Your provider bills you directly.
3. **Use your own domains.** For example, host the dashboard at `cloud.example.com`, the API at `api.cloud.example.com`, and give public services addresses under `apps.example.com`. You can also attach a custom domain to an individual service.
![Selfrun connects the browser and CLI to a self-hosted control plane, which deploys application services](docs/assets/selfrun-architecture.svg)

[Self-host Selfrun](#self-host-selfrun) · [Deploy your first app](#deploy-your-first-app)

### Open-source components

| [PostgreSQL](https://www.postgresql.org/) | [OpenBao](https://openbao.org/) | [OpenTelemetry](https://opentelemetry.io/) |
| :---: | :---: | :---: |
| <img src="docs/assets/projects/postgresql.svg" alt="PostgreSQL logo" height="40"> | <img src="docs/assets/projects/openbao.svg" alt="OpenBao logo" height="40"> | <img src="docs/assets/projects/opentelemetry.svg" alt="OpenTelemetry logo" height="40"> |
| Platform state and deployment jobs | Secrets storage | Optional telemetry collection |

<!-- Artwork: https://wiki.postgresql.org/wiki/Logo
     https://github.com/openbao/artwork
     https://github.com/cncf/artwork/blob/main/examples/graduated.md#opentelemetry-logos -->

The control plane also uses [Ory Kratos](https://github.com/ory/kratos) for identity and [Caddy](https://caddyserver.com/) for HTTPS. Application services run in Docker containers.

## Using the CLI with a coding agent

> “Deploy this change to the environment I selected and test the sign-in flow. If it fails, check the logs, fix the problem, and redeploy. Give me the working URL and tell me what you verified.”

With the project configured, your agent can run `selfrun deploy --environment <name>`. The CLI deploys changed services, waits for the result, and prints public service URLs on success. The agent can exercise a URL with your project’s tests or its browser tools. It can look up a failed build by deployment number, or read runtime logs for a particular service when a running app behaves unexpectedly. You choose the target and what counts as a successful result. [Worked CLI example](docs/agent-workflows.md)

## Application hosting

| Capability | What you can do |
| --- | --- |
| Services and builds | Run public web apps, private APIs, and workers together or update one service at a time. Build supported Node.js, .NET, and Spring Boot projects from source or deploy existing Docker images. [Deployment guide](docs/cli.md#deploy) |
| Environments and domains | Give each named environment its own services, secrets, databases, and domains. Create a preview from a Git branch. Public services get HTTPS on generated or verified custom domains, with optional Cloudflare DNS management. [Environments](docs/cli.md#named-application-environments) · [Branch previews](docs/cli.md#branch-deployments) · [Domains](docs/cli.md#service-subdomains) |
| Databases and recovery | Use SQLite or PostgreSQL with an app, or connect to shared or dedicated PostgreSQL servers. Schedule encrypted database backups, set retention, and restore a backup when needed. [Database modes](docs/cli.md#database-modes) · [Backup and restore](docs/specs/database-management-and-backups.md#backup-policy) |
| Files and assets | Keep uploaded files on expandable Hetzner volumes across deployments. Publish versioned assets separately and pin a release when a service needs a specific version. [Durable storage](docs/durable-storage.md#customer-configuration) · [Asset publishing](docs/cli.md#publish-versioned-assets) |
| Secrets and automation | Set environment variables per service, store secrets in OpenBao, and give automation scoped API keys. Deploy from the CLI or a reusable GitHub Actions workflow. [Secrets](docs/cli.md#runtime-environment-variables-and-secrets) · [GitHub Actions](docs/github-actions.md) · [API](docs/api.md) |
| Logs and operations | Follow a deployment, cancel it, or filter runtime logs by service and time. Enable OpenTelemetry log ingestion and explore application logs in Grafana. [Status and logs](docs/cli.md#status-logs-and-apps) · [Observability](observability/README.md) |

### From app to deployment

**Browse your apps and environments.** The Apps view shows each environment and its latest deployment status.

![Apps table with production and staging environments and deployment status](docs/assets/screenshots/apps.png)

**Run multiple services in one app.** See which services have a public address, which stay internal, and whether they are running.

![Services table with public and private services and running status](docs/assets/screenshots/services.png)

**Add a custom domain.** Start in the Domains tab, then verify ownership by DNS before attaching the domain to a public service.

![Add your domain dialog with a domain field and a DNS verification step](docs/assets/screenshots/domains.png)

**Monitor deployments.** Review deployment status and timestamps for each environment.

![Deployment history with status and timestamps](docs/assets/screenshots/deployments.png)

## Get started

### Self-host Selfrun

For a beta install from the latest `main` source, follow the
[beta testing guide](docs/beta-testing.md).
For an existing instance, follow the [instance upgrade guide](docs/instance-upgrades.md).

Server **1.0.0** and CLI **1.0.0** are being prepared from the same source
revision; this is not a signed release announcement or live qualification.
CLI 1.0.0 is an intentional version reset from historical 4.x releases, not a
SemVer upgrade. Separately authorized historical CLI cleanup must finish before
the new tag can be created; an old `v1.0.0` tag is not this candidate. See the
[release scope and limitations](packaging/server/bundle/release-notes.md) and
[exact CLI selection policy](docs/cli-distribution.md#prepared-server-100-and-cli-100).

Run **`selfrun seed`** to set up a dedicated Ubuntu VPS. Use a [CLI test build for your computer](docs/stateless-seed.md#download-a-candidate) or [publish the CLI from a clean clone](docs/stateless-seed.md#publish-from-a-clone), including from your own local commit. The candidate runs without Python, Git, or .NET installed on your workstation. These are **test installations**: a signed server release is pending. Do not treat a historical CLI release as this candidate.

Have OpenSSH, a funded provider account, and DNS access. In the wizard, choose **`local`** to explicitly trust the executable's matching source for a test install. Review the provider quote before creating anything. The wizard creates a local SSH identity, verifies the VPS automatically, and guides you through installation, DNS, and `/setup`. Rerun the same command after a pause or interruption. [Guided setup and resume](docs/stateless-seed.md#guided-installation) · [Browser setup](docs/operator-setup.md)

### Deploy your first app

Use the matching CLI you downloaded or built for your test instance. For an existing compatible instance, you can install the CLI from its pinned source revision with Git and the .NET 10 SDK. Replace `example-commit-sha` with the full SHA of the reviewed Selfrun source commit. [Installation and Windows instructions](docs/cli-distribution.md)

```sh
curl -fsSL https://raw.githubusercontent.com/muniperez/selfrun/main/install.sh |
  SELFRUN_INSTALL_MODE=source SELFRUN_VERSION='example-commit-sha' sh
```

In your app’s repository, replace the hostname below with your dashboard host. Sign in through the browser, then use `init` to select or create the app and write its `selfrun.yml`.

```sh
selfrun instance add personal cloud.example.com
selfrun login
selfrun init
selfrun deploy
```

The default local build uses Docker with Buildx and requires managed image publication. Seed installs do not enable it by default: use `selfrun deploy --build-mode source` to build on the server, or save `buildMode: source` on each source service in `selfrun.yml`. This mode also works without local Docker. If the app has multiple environments, add `--environment <name>`. Open the service URL printed by the CLI to try the deployment. [App configuration](docs/cli.md#create-a-deployment-config) · [Build and deploy options](docs/cli.md#deploy)

## Develop from source

Use .NET 10, Node.js 22 and Docker with Compose. From the repository root:

```sh
dotnet test Selfrun.slnx --configuration Release -m:1
npm --prefix modules/dashboard ci
npm --prefix modules/dashboard test
npm --prefix modules/dashboard run build
dotnet run --project modules/cli -- --help
```

Some integration tests require Docker. Start local PostgreSQL and OpenBao with `docker compose -f compose.dev.yml up -d postgres openbao openbao-init`. This Compose file is for development only.

To choose between local end-to-end tests on disposable local VMs and a live VPS, see [test tiers](docs/local-e2e.md).

[Licensing](docs/licensing.md) · [Report a vulnerability](SECURITY.md)
