# Upgrade an instance

Instance upgrades replace the platform, not the applications deployed on it.
Keep the original data volumes, installation identity, provider credentials,
SSH keys and encryption material. Never seed over an existing installation or
delete volumes to resolve an upgrade error.

The unreleased local-source flow uses an explicitly reviewed source archive
and its SHA-256. It does not need a published or signed server release. It is
separate from [signed-release maintenance](server-maintenance.md); neither
flow silently changes the installation's artifact trust.

## Select and check a release

Use the [local-source packager](stateless-seed.md#explicit-local-source-alternative)
on a clean committed checkout. Select a numeric version such as
`1.0.0-local.2`, newer than the installed numeric local version. Review the
commit and archive hash before granting root SSH access to its code.

With Git available locally, the CLI can package that checkout
itself; no local Python or published release is needed:

```sh
selfrun instance upgrade cloud.example.com \
  --ssh root@server.example.com --ssh-key "$HOME/.ssh/selfrun" \
  --source-dir /path/to/clean/selfrun --version 1.0.0-local.2 --check
```

Alternatively, transfer an already reviewed archive:

```sh
selfrun instance upgrade cloud.example.com \
  --ssh root@server.example.com --ssh-key "$HOME/.ssh/selfrun" \
  --source /protected/source.tar.gz --sha256 "$source_sha256" --check
```

The SSH host key must already be trusted. The CLI verifies and transfers the
source and the matching release-owned upgrade runner. Check inspects the
installation and compatibility; it does not build images, stop containers,
install packages, or migrate data.

Remove `--check` to prepare and activate. Use `--prepare-only` to build the
candidate first, without starting downtime. On supported Ubuntu 24.04 hosts,
preparation installs the declared `age` backup tools from verified Ubuntu
repositories if they are missing. A package failure stops preparation before
downtime. Retain the operation ID printed by the CLI. Reusing an operation ID
requires identical source and installation inputs.

## What is preserved

For a seeded installation, upgrades use the existing local-source maintenance
engine, including its original retained assets and independent recovery
material. For a recognized pre-installer Compose installation, the runner
discovers and records the existing stack rather than creating a second one.
Service names, data bindings and external routing are not inferred from a
particular hosted instance name.

Upgrading a seeded installation to a release that bundles the private image
registry adds it automatically: maintenance creates the registry credentials
once and starts the `registry` service with its data in the existing
`artifacts` volume. No manual step or new volume is needed. A recognized
pre-installer Compose installation cannot take that dependency change; its
upgrade refuses before build or downtime until a transition is qualified.

Preparation happens before live services are stopped. Activation refuses to
migrate until its pre-upgrade backup has completed. After activation, the CLI
checks the public API's exact source revision. Backups and previous artifacts
are retained; a successful image build alone is not a successful upgrade.

Host-side work runs independently of the SSH connection. If the connection is
lost or the CLI is interrupted, inspect the operation before retrying. Do not
delete lock files, substitute a different archive for the same operation, or
manually start previous images against a migrated database.

## Legacy managed DNS configuration

Older Compose stacks may give the API and worker the Cloudflare token
through `Cloudflare__ApiTokenFile` with a bound token file or Compose secret,
or inline as `Cloudflare__ApiToken` or `CLOUDFLARE_API_TOKEN`, with
`Cloudflare__ZoneId` or `CLOUDFLARE_ZONE_ID`. These settings are
[deprecated](self-hosting.md#managed-dns-credential). Preparation refuses
before downtime if they are inconsistent between API and worker, lack a valid
zone ID, or point to a token file it cannot map to one protected host file.

Preparation keeps that wiring in the candidate and also pins a second model
without it. After migration and the candidate's public checks pass, while
writes are still fenced, activation runs the API host command
`managed-dns status`:

- If a credential is already stored, it is kept, including one rotated
  through the API, and the token is not imported again.
- Otherwise the runner reads the token from the host file or the discovered
  environment value. It passes the token only on standard input to
  `managed-dns import --zone-id <zone> --stdin` in the candidate API.
  Activation continues only if the import reports a stored credential for
  that zone.

Once stored, the API and worker are recreated from the model without token
environment, bindings or secrets, and checked again. The operation record and
output report only `imported` or `already_stored` and that the wiring was
removed. The runner adds the token to no arguments, environment, records or
logs. An inline value was already part of the discovered Compose model, which
the operation keeps root-only, as before. Later upgrades discover the stack
from the model without the wiring.

If the status check or import fails, the upgrade still completes on the
legacy wiring. Its result reports `import_failed` with a code such as
`managed_dns_invalid` or `managed_dns_credentials_unavailable`. Fix the cause
and store the token with `selfrun instance dns set`. The next upgrade
then finds the stored credential and removes the wiring.

The runner never deletes the host token file. After you verify managed DNS,
remove it yourself. The previous model and pre-upgrade backup keep the
original wiring, so a restore to the previous release still works while
that file exists.

## Recovery

Use the upgrade command's `status` and `restore` operations with the recorded
operation ID; see `selfrun help instance upgrade`. Restore is explicit because
restoring the pre-upgrade backup discards writes accepted after that backup.
The retained source that produced the backup owns its restore format.

A failed migration or post-migration check must not automatically downgrade
images. The instance remains stopped or fenced until recovery is resolved.
Where restore ends fenced, verify the restored data and explicitly confirm
reopening writes. A local backup is not disaster recovery: escrow recovery
keys separately and keep a verified off-host backup.

## Upgrading the CLI and future platform layouts

The CLI and server need not be updated in lockstep for every commit. Their
upgrade protocol has an explicit version. The selected source supplies the
host upgrader, so an installed old script does not prevent a newer release
from upgrading the machine.

If the CLI cannot understand the selected protocol, update the CLI first
using the [pinned-source or verified release installer](cli-distribution.md).
An unknown protocol is a refusal, not permission to bypass validation.

A release that fundamentally changes storage, services, configuration or
installation layout must include and test an explicit transition from the old
contract. The target release declares which old layouts and schema versions
it supports. Unsupported transitions fail before downtime; operators should
not edit installation metadata to pretend a transition has happened.
