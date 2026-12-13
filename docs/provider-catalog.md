# Seed provider catalog maintenance

The public [seed generator](https://muniperez.github.io/selfrun/seed.html)
loads the same-origin `provider-catalog.json`. It contains only the public
metadata described in [the catalog specification](specs/seed-provider-catalog.md).
It is not a quote, a capacity reservation, or authorization to create a server.
The custom domain `selfrun.dev` is not configured for this publication.

## Initial data and activation blockers

The source-controlled snapshot was collected from the **official, unauthenticated
Vultr API** on **2026-12-01 at 15:54:53 UTC**: 33 regions, 87 supported CPU plans,
and Ubuntu 24.04 LTS x64 image ID `2284`. All plans pages were collected; only
the normalized public allowlist was saved in the product asset. This is real
metadata, not test fixtures. Each snapshot carries its own collection timestamp
and official source URLs.

Unauthenticated catalog GETs to Hetzner `/v1/locations` and DigitalOcean
`/v2/regions` returned HTTP 401 on that date. These providers are **absent** from
the initial asset and use manual entry until their dedicated read-only CI
credentials are provisioned and a refresh succeeds. No existing seed credentials,
local secret files, account inventory, or provider creation operations were used.
The synthetic data in the unit tests is never a runtime fallback.

After merging to `main`, activate **Publish landing page** (`pages.yml`):

1. Keep Settings → Pages → Source set to **GitHub Actions**, and retain the
   existing `github-pages` Environment's **main-only** deployment policy.
   The package and deployment jobs both use that Environment. Do not authorize
   a feature branch to deploy to test this work.
2. Provision these **new, dedicated Environment secrets** in `github-pages`;
   never reuse a customer's seeding token:

   | Secret | Minimum credential |
   | --- | --- |
   | `SELFRUN_CATALOG_HETZNER_TOKEN` | A Hetzner Cloud **Read** (not Read & Write) API token in a dedicated project. The collector requests only locations, server types, pricing currency, and system Ubuntu images. See [Hetzner authentication](https://docs.hetzner.cloud/reference/cloud#description/authentication). |
   | `SELFRUN_CATALOG_DIGITALOCEAN_TOKEN` | A custom-scoped DigitalOcean personal access token with **`regions:read`, `sizes:read`, `image:read` only**. No create/update/delete scope. See the [official API reference](https://docs.digitalocean.com/reference/api/reference/). |
   | `SELFRUN_CATALOG_VULTR_TOKEN` | **Not required or consumed.** `/v2/regions`, `/v2/plans` and `/v2/os` returned 200 without authentication. This name is reserved only; do not provision or pass a Vultr credential for the current collector. |

   Keep tokens out of variables, JSON, PR comments and browser input. If
   Environment approvals are enabled, a scheduled run waits for approval;
   do not remove protections to make it unattended.
3. Manually run **Publish landing page** on **main**, then inspect collection
   statuses and per-provider `updatedAt` in the published catalog. A green Pages
   deployment alone does **not** mean all providers refreshed: missing credentials
   and individual failures deliberately retain older data or stay manual-only.
   No run/deployment or secret provisioning is implied by this implementation.
4. Confirm the page above loads its catalog and all four unsigned CLI downloads
   remain available. The daily trigger is **06:23 UTC**, subject to GitHub's
   scheduling delays/default-branch and scheduled-workflow inactivity rules.
   Ensure `main` remains the default branch and Actions schedules stay enabled.
   This workflow does not publish tags, sign releases, or bypass the CLI review
   workflow. The `Provider catalog checks` PR workflow needs no provider secrets.

## Collection and retention

`scripts/provider-catalog/refresh.py` uses only Python's standard library. All
provider requests are GETs to a fixed endpoint allowlist, with a 15-second
timeout, a 2 MiB response limit, at most 20 pages per collection endpoint,
and at most 5,000 raw entries per collection. Redirects are rejected, including
for authenticated requests. Pagination cannot change the endpoint, origin or
public-image filters. Logs contain static failure categories, never HTTP bodies,
tokens or raw provider exception messages. Authenticated payloads are not written.
Only explicitly selected public fields enter the normalized asset.

Hetzner uses current available, non-deprecated per-location server types and
system Ubuntu 24.04 images on x86/ARM. Its pricing currency is read from the
official pricing API; labels use minimum listed monthly net prices for the
listed locations. DigitalOcean uses available CPU sizes/regions and public base
Ubuntu 24.04 x64 distribution images; its documented Intel/AMD CPU Droplets map
to `linux/amd64`. Vultr uses Intel/AMD, on-demand `vc2`, `vhf`, `vhp`, and `voc`
plans, excluding IPv6-only/free offers and GPU/bare-metal/specialized families,
and the official Ubuntu 24.04 x64 OS. Prices are indicative base monthly prices
(minimum across listed regional costs where available), not all-in billing.
Tax, IPv4, storage, backups, traffic, account eligibility and changing availability
require independent provider review. Only Hetzner ARM is supported by this seed
flow. Empty image `regionIds` means availability is **unknown**, never global.

Every Pages run first retrieves the last deployed catalog from the fixed
`https://muniperez.github.io/selfrun/provider-catalog.json` URL and validates it.
It merges the newest successful timestamp per provider with the deliberate
source snapshot. A 404 permits first publication from that source snapshot;
network failures, redirects, incompatible schemas and malformed deployed data
**block publication**, rather than silently reverting to an older checkout.
Individual provider failures preserve the previous provider object and its
original `updatedAt` byte-for-byte; other providers may refresh independently.
An empty or invalid newly collected provider is a failure, not a replacement.
The final asset is replaced atomically only after validation, using staging
files beneath ignored `.local/artifacts/provider-catalog/`. The browser
displays per-provider freshness; publication time is not collection time.

The deployed JSON, not an expiring Actions cache, carries last-good data across
runs. Workflow concurrency serializes publication. If the public Pages origin
changes, review the collector's fixed URL and update this document together;
do not disable TLS/redirect checks. If the old catalog cannot be recovered, stop
publication and recover a reviewed Pages artifact or deliberately commit a
reviewed snapshot; do not substitute test fixtures. No automatic source commits
or content-write permission are needed.

## Local checks and deliberate snapshot updates

No dependency installation is required:

```sh
python3 -B -m unittest discover -s scripts/provider-catalog -p 'test_*.py'
bash -n site/build.sh
```

For a public-only refresh, explicitly remove all catalog-token variables:

```sh
git check-ignore .local/artifacts/catalog-refresh/probe
env -u SELFRUN_CATALOG_HETZNER_TOKEN \
    -u SELFRUN_CATALOG_DIGITALOCEAN_TOKEN \
    -u SELFRUN_CATALOG_VULTR_TOKEN \
    python3 -B scripts/provider-catalog/refresh.py \
      --output .local/artifacts/catalog-refresh/provider-catalog.json
```

This leaves the checked-in product data unchanged. Review sources, timestamps,
counts and normalized fields before deliberately replacing the source asset.
For publication-equivalent retention add `--published`; this requires the fixed
public Pages URL to be reachable. Never use provider inventory or a fixture as
an initial catalog. Raw research output, logs, test reports and staged builds
belong only beneath ignored `.local/artifacts/`.
