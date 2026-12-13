# Beta test Selfrun

This guide is for testers who want to install Selfrun from the latest public
`main` branch and deploy an application to their own provider account. This is
a beta source install, not a signed product release. The control plane and
application servers are created in your provider account and may incur charges.

## What you need

- Git and the .NET 10 SDK on the computer where you build the CLI.
- OpenSSH client tools (`ssh`, `ssh-keygen`, and `ssh-keyscan`).
- An account and API token with a supported VPS provider: Hetzner,
  DigitalOcean, or Vultr.
- A domain you control and access to its DNS settings. Choose a dashboard host
  such as `selfrun.example.com` and a separate application suffix such as
  `apps.example.com`.

## Build the seed CLI from current `main`

Clone the public repository. The commands use the latest `main`; no commit or
release tag needs to be selected.

```sh
git clone https://github.com/muniperez/selfrun.git
cd selfrun
dotnet publish modules/cli/Selfrun.Cli.csproj \
  --configuration Release \
  -p:PublishProfile=Seed \
  --artifacts-path .local/artifacts/seed-build \
  --output .local/artifacts/seed-cli
cd .local/artifacts/seed-cli
./selfrun seed
```

On Windows PowerShell, run `.\selfrun.exe seed` instead of `./selfrun seed`.
The publish profile creates a standalone CLI for the build computer; the .NET
SDK is not needed on the VPS.

## Install your control plane

1. In the wizard, choose **`local`** for this test installation. Select your
   provider, region and server size, then enter your dashboard hostname and
   application suffix. Provider credentials are entered at the hidden prompt.
2. Review the provider quote, selected source and plan. Type **`create`** only
   when you approve creating the control-plane VPS. Review the SSH host key
   plan and type **`install`** to continue. The first SSH host key is pinned
   automatically; no fingerprint or provider-console step is required.
3. Add the printed A records for the dashboard hostname and its `api.` hostname
   at your DNS provider, pointing both to the control-plane server IP. Do not
   point the application suffix at this server. Wait for DNS and HTTPS, then
   open the printed `/setup` URL and create the initial owner.
4. Keep the recovery export in a safe, separate place. Rerun the same `selfrun
   seed` command to resume a paused installation; do not start a second
   installation for the same server.

The wizard may exit with code 10 at a planned pause or wait state. Read its
next-action message: for example, it may be waiting for the server to become
reachable or for the setup handoff. This code alone does not mean installation
failed. Rerun the same command after completing the stated step. Avoid looking
up the dashboard and API names before their DNS records exist; a resolver may
cache an earlier “not found” response and delay setup.

For the full installation behavior and resume details, see
[Guided installation](stateless-seed.md#guided-installation) and
[Browser setup](operator-setup.md).

## Deploy an application

Keep the CLI build directory on your `PATH` or invoke `selfrun` by its full
path. Connect it to your instance and sign in:

```sh
selfrun instance add personal selfrun.example.com
selfrun login
```

In the dashboard, add a provider account and a named plan. The provider account
is used for application servers; the control-plane server is separate. Then,
from the repository for the application you want to test, run:

```sh
selfrun init
selfrun deploy --build-mode source
```

The source build mode builds the application on its server. The default local
Docker build mode requires managed image publication, which a fresh seed
installation does not enable by default. See the [CLI guide](cli.md) for
configuration and deployment options.

With manual DNS management, create the application A record(s) using the
hostname and application-server IP reported by Selfrun if deployment waits for
DNS. Do not point application records at the control-plane server. After DNS
resolves, rerun the deployment for the same app; Selfrun reuses its registered
server. Managed DNS is not currently wired for this flow.

To try a change, run `selfrun deploy --build-mode source` again. The dashboard
shows application and deployment status. Remove the test app using the
dashboard's app deletion flow when finished, and verify any associated
billable servers are removed. Delete application DNS records that you no longer
need. The control-plane VPS remains billable for as long as it exists; there
is no CLI app-delete command.

## Known beta limitations

- The seed can be quiet for several minutes while the control-plane source
  builds and installs.
- The application DNS records may need to be created manually after the first
  deployment reports its hostname and server IP.
- A provider API timeout can leave a deployment unresolved; check the dashboard
  and provider account before retrying. Track this under [issue #515](https://github.com/muniperez/selfrun/issues/515).
- These instructions describe the tested source-install path. They do not
  represent a signed release or guarantee that every provider configuration
  and application type has been qualified.
