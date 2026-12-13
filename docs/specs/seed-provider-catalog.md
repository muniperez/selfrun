# Seed provider catalog and live connection preview

## Goal

Extend the existing client-only seed generator with published catalog choices
for Hetzner, DigitalOcean and Vultr. Users can choose known provider values or
enter their own values. The valid connection string and caller workflow update
while the user edits, without a Generate step.

This does not add Hostinger or other provisioning adapters, broaden supported
architectures or images, authorize provider spending, or complete live seed
qualification under #464. Preserve the setup instructions from #488.

## Catalog publication

Collect only public catalog metadata: location IDs/names, server sizes,
architecture, resources, indicative prices and supported official Ubuntu
24.04 image identities. Use official provider APIs with pagination, bounded
timeouts and response validation. Never publish account inventory, project
identities, tokens, private keys or raw authenticated responses.

Provider tokens, where required, belong in protected CI secrets, never the
website or a user's connection. Prefer read-only credentials. Document the
exact secret names and permissions required to activate refreshes.

Refresh daily and on manual dispatch through the existing main-only Pages
publication path. Preserve the last successful provider snapshot when an
individual refresh fails; do not silently empty a catalog or advertise a
failed refresh as current. Show provenance and per-provider freshness. Missing
or unusable data must still permit manual input. Never fabricate a current
catalog from fixture data. Source-controlled catalog assets are deliberately
published product data; raw fetch logs and test outputs remain ignored artifacts.

The browser may retrieve one same-origin, non-secret catalog at startup. No
form content, account identity or credentials may accompany that request.
No provider request, persistence, analytics or URL mutation occurs while editing.
Treat catalog strings as untrusted text, not markup.

## Data interface

Publish `provider-catalog.json` with `schemaVersion: 1` and a `providers` object
keyed by `hetzner`, `digitalocean` and `vultr`. Each available provider contains:

- `updatedAt`: successful collection time in ISO UTC.
- `sources`: official public documentation/API URLs.
- `regions`: entries with string `id` and `name`.
- `sizes`: entries with `id`, `name`, `architecture`, `regionIds`,
  optional `vcpus`, `memoryMiB`, `diskGiB` and indicative `priceLabel`.
- `images`: entries with `id`, `name`, `architecture` and `regionIds`.

All arrays and strings are bounded and IDs must match existing field validation.
An empty `regionIds` means availability is unknown, not guaranteed everywhere.
Absent provider data means manual input only. Reject incompatible schema or
malformed entries safely. Do not silently substitute fixture/demo choices.

## Form behavior

Region and size use native labeled dropdowns, filtered by provider, region and
supported architecture where known. Their last selectable option is `Custom`,
which reveals a labeled input for the exact provider ID. When catalog data is
absent, use the same manual-input path with an explanatory message.

Keep the fixed official Ubuntu 24.04 creation policy. Catalog image choices may
assist the existing-target image identity field; they must never turn it into
an arbitrary new-server image selector. Catalog-backed image selection also
ends in Custom. Existing architecture policy remains unchanged.

Switching provider, region or architecture must not silently reuse a different
choice or turn an incompatible selection into a valid connection. Preserve
explicit imported and custom IDs, presenting them as Custom when absent from
the current catalog. Preserve the original seed ID and all trust handoff fields.
Catalog arrival must not overwrite edits made while it loaded.

Recompute on input/change/import, including artifact trust changes. Show a
copyable connection and matching summary/workflow as soon as the configuration
is valid. While incomplete or invalid, clear stale copyable output and show
non-disruptive guidance; do not steal focus or announce every keystroke.
Retain an explicit review/validation control if useful, but it is never
required to update output. Keep strict encoding, secret-field rejection,
mode/version compatibility and stable identity guarantees.

## Acceptance

- Official collection/normalization tests cover all three providers, pagination,
  failure, redaction, unsupported images/architectures and last-good retention.
- Real refresh provenance is distinguished from synthetic test fixtures;
  unavailable CI credentials are an explicit activation blocker, not a pass.
- Browser tests cover known and Custom region/size/image values, missing/stale
  catalogs, filtering, import of unknown IDs, provider/architecture changes,
  asynchronous load races, and live valid/invalid output without submission.
- Root and project-path builds include the catalog. Desktop and narrow layouts
  remain accessible, with safe text rendering and usable copy controls.
- Independently verify the final public page and scheduled publication wiring.
  Preserve normal CI, main-only deployment restrictions and secret custody.
