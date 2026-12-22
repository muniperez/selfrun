# Image upload relay through object storage

Status: implementation in progress; staging qualification is pending.
Date: 2026-12-12 UTC.

## Outcome

Local image builds publish reliably and quickly when the network path between
the operator's machine and the control plane is slow or lossy. The CLI uploads
image blobs to an operator-configured S3-compatible object store, such as
Cloudflare R2, over a nearby edge. The control plane downloads the blobs,
verifies them and imports them into its private registry. Deployments then pull
from the control-plane registry as they do today.

Local builds remain the default and remain fully supported. Server-side source
builds (`--build-mode source`) remain an option. They are not the remedy for slow
uploads because application VPSs are often small and have limited disk.

## Problem and evidence

Local builds currently push with `docker image push` through the registry gateway
(`modules/api/Controllers/RegistryGatewayController.cs`) to the control-plane
registry. Docker uploads each layer as one monolithic `PUT`. A single TCP flow
over a long, lossy path is limited by loss and round-trip time, not by link
capacity.

Observed on 2026-12-12 from an operator workstation to a control plane in
Germany (about 145 ms RTT, 1–2% loss on the inbound path):

| Path | Throughput |
| --- | --- |
| Workstation → control plane, one TCP flow | about 0.15 MB/s |
| Workstation → control plane, four flows | about 0.7 MB/s combined |
| Workstation → Cloudflare edge | about 10 MB/s |
| Control plane ← Cloudflare | about 90 MB/s |

A 172 MB application layer did not finish before Docker's client timeout.
Registry logs showed `client disconnected during blob PUT` with about 30 MB
copied. The CLI reported `local_build_failed`, and several deployments failed
before the operator switched to source builds.

## Requirements

- Keep `local` as the default build mode and `source` as an option. Do not
  change build mode silently.
- Add an image **transport** independent of build mode: `direct` (the current
  registry push) and `relay` (object-storage relay).
- Support any S3-compatible store that provides presigned `PUT`, multipart
  upload and `GET`. Qualify Cloudflare R2 first. Do not hard-code one provider.
- The relay is opt-in per instance. Seed and self-hosted installs without relay
  configuration behave exactly as today.
- Storage credentials stay on the control plane. The CLI receives only
  short-lived presigned URLs for specific objects.
- The control plane verifies every blob digest and size, the manifest and the
  platform before an image becomes `ready`. It never trusts digests, sizes or
  ETags that the CLI reports.
- Deployment, pull credentials, image binding and rollback behavior are
  unchanged once a publication is `ready`.
- Relay objects are temporary. They are deleted after import, failure,
  cancellation or expiry, with a bucket lifecycle rule as a backstop.

## Non-goals

- Pulling images from object storage directly to application VPSs.
- Moving the registry's own storage to object storage.
- CI or remote builders. A separate feature may add them later and can reuse
  this transport.
- Client-side encryption of relay objects in the first release. See
  [Open questions](#open-questions).
- Cross-repository blob deduplication. This would let tenants probe for each
  other's images, and the gateway already declines cross-repository mounts.

## Alternatives considered

| Option | Why it is not the primary fix |
| --- | --- |
| Proxy `api.<instance>` through Cloudflare or a Cloudflare Tunnel | Free and Pro plans reject request bodies over 100 MB, and Docker sends each layer as one `PUT`. It would also put dashboard, auth and registry traffic behind a third party. |
| Registry S3 storage driver | Pushes still cross the slow gateway path. It only helps pulls. |
| Parallel chunked uploads directly to the gateway | Helps roughly in proportion to stream count but stays loss-limited, and still requires a custom uploader. The relay uses the same uploader against a fast edge. |
| Server-side source builds | Consume application VPS CPU, memory and disk, which are often small. |

## Configuration

Operators can enable a Cloudflare R2 relay in the dashboard. It uses the
stored Cloudflare API token: the access key ID is the token ID, and the secret
is the SHA-256 of the token. Selfrun creates or adopts the bucket and applies a
lifecycle rule. API and worker resolve the settings each time they use the
relay, so no restart is needed. See
[self-hosting](../self-hosting.md#dashboard-managed-cloudflare-r2-relay).
Installer settings, described below, take precedence when
`Registry__Relay__Enabled` is set.

Instance operators can also configure the relay in the release environment. Store secrets
as root-protected files under `SELFRUN_SECRETS_DIR`, following existing
self-hosting conventions. Never put them in `images.env`, command-line arguments
or dashboard configuration.

| Setting | Meaning |
| --- | --- |
| `Registry__Relay__Enabled` | Enables the relay. Requires `Registry__Enabled`, which the installer bundle always sets because it ships the private registry. |
| `Registry__Relay__Endpoint` | S3 endpoint, for example `https://<account-id>.r2.cloudflarestorage.com`. HTTPS only, except an explicit loopback test override. |
| `Registry__Relay__Region` | Signing region. R2 uses `auto`. |
| `Registry__Relay__Bucket` | Private bucket used only for the relay. |
| `Registry__Relay__Prefix` | Optional key prefix. Default: `selfrun-relay/`. |
| `Registry__Relay__AccessKeyIdFile`, `Registry__Relay__SecretAccessKeyFile` | Secret files that hold credentials scoped to this bucket. |
| `Registry__Relay__PartSizeBytes` | Multipart part size. Default: 32 MiB. Minimum: 5 MiB. |
| `Registry__Relay__UrlLifetime` | Presigned URL lifetime. Default: 30 minutes. Maximum: 2 hours. |
| `Registry__Relay__ObjectMaxAge` | Age after which the sweeper deletes objects. Default: 24 hours. |

When it resolves the relay for discovery and planning, the control plane probes
it by writing, reading and deleting a canary object under the prefix. If the probe
fails, the API does not advertise the relay.

Every installer bundle ships the private registry (`registry` service on the
private network, data in the `artifacts` volume) and enables it on API and
worker, so `compose.registry-relay.yml` adds only the `Registry__Relay__*`
settings and their two secret files.

Operator documentation must cover the following:

- Creating a private R2 bucket and a token scoped to that bucket with object
  read/write access.
- Adding a lifecycle rule that expires objects under the prefix after one day.
- Explaining that image contents pass through the chosen provider.

## Behavior

### Transport selection

- CLI flag `--image-transport auto|direct|relay` and service setting
  `imageTransport` in `selfrun.yml`. Default: `auto`.
- `GET /api/environments/{appId}/image-build-target` adds
  `transports: ["direct", "relay"]` when the relay is available. Older servers
  omit it, and `auto` treats that as `direct` only.
- `auto` uses `relay` when it is advertised and `direct` otherwise.
- An explicit `relay` fails before building or uploading if the relay is
  unavailable, and the error names `--image-transport direct` as the remedy.
- The transport is fixed when a publication is created. It never switches in
  the middle of a publication.
- The image preparation output and the sanitized build log show the selected
  transport.

### Relay publication flow

1. **Create.** The CLI creates the publication as today and includes
   `transport: "relay"`. Server-side validation, quotas, the maintenance check
   and target resolution are unchanged.
2. **Export.** The CLI builds with buildx for the target platform. It exports an
   OCI image layout containing the distribution manifest, the config and the
   compressed layer blobs exactly as they will exist in the registry. It
   recomputes each blob's SHA-256 locally before uploading. Temporary export data
   lives in a private temporary directory and is removed on every exit path.
3. **Plan.** `POST .../image-publications/{id}/relay` sends the manifest bytes,
   the config bytes (bounded by `MaxConfigBytes`) and the layer descriptors
   (digest, size, media type). The API runs `RegistryImageValidator` on the
   manifest and config before any upload, and checks size limits and the
   storage reserve (`CheckStorage`) against the declared total. It then asks the
   backend registry which layers already exist in this publication's repository
   and skips them. For each missing blob it returns either one presigned `PUT`
   URL or, above the part size, a multipart upload with presigned part URLs.
   The object key is
   `{prefix}{organizationId}/{appId}/{publicationId}/sha256/{hex}`. The
   publication moves to `uploading`.
   Transport advertisement is advisory: each plan request probes the relay
   again before it creates presigned URLs.
4. **Upload.** The CLI uploads parts concurrently. Concurrency defaults to 8 and
   is set with `--upload-concurrency 1-32`. Each part is retried with backoff,
   and expiring URLs are refreshed through
   `POST .../relay/urls`. Every part except the last uses the same size, as R2
   requires. Progress shows bytes, throughput and estimated time remaining.
   Presigned URLs are redacted from all output and logs.
5. **Seal.** `POST .../relay/complete` sends the part ETags for each multipart
   blob. The API completes the multipart uploads with its own credentials. It
   then records the expected manifest digest and moves the publication to the
   new `importing` status.
6. **Import.** A worker job claims the publication with a lease and does the
   following:
   1. Streams each relay object from the bucket, recomputing SHA-256 and size.
   2. Pushes each blob into the backend registry over the private network.
   3. Pushes the manifest by digest.
   4. Runs the existing `VerifyAsync` and lifecycle completion, which marks the
      publication `ready`.

   Charge bytes to the existing accounting before writing them to the registry.
   On a digest or size mismatch, missing object, quota or platform failure, the
   publication moves to `failed` with a specific code, such as
   `image_relay_digest_mismatch` or `image_relay_object_missing`. Imports are
   idempotent per blob and resume after a worker restart.
7. **Wait.** The CLI polls the publication until it is `ready`, `failed` or
   expired, then continues the deployment exactly as today.
8. **Clean up.** The control plane deletes all objects for a publication and
   aborts its incomplete multipart uploads after import, failure, cancellation
   (`DELETE image-publications/{id}`) or expiry. `RegistryMaintenanceService`
   sweeps objects and multipart uploads under the prefix that are older than
   `ObjectMaxAge` or have no active publication. Cancellation is recorded as
   `CancelRequested`; the leased worker owns object and multipart cleanup and
   marks the publication canceled only after cleanup.

### Limits and isolation

- Reuse the publication quotas: 128 unretired publications per app. Limit
  active relay uploads to 8 per instance and 2 per app, matching push sessions.
- Enforce a maximum blob size and total publication size. The declared total
  must pass the storage reserve check before any URL is issued.
- Each presigned URL covers exactly one object or part, allows `PUT` only, and
  signs `Content-Length` where the provider supports it. The CLI never receives
  list, read or delete access.
- Layer existence checks use only the publication's own repository.
- Audit `image_publication.relay_planned`, `.relay_sealed`, `.imported` and
  `.relay_failed` with publication IDs and digests, never URLs.

## Compatibility

- Old CLI with a new server: direct transport, unchanged.
- New CLI with an old server: `auto` resolves to direct. An explicit `relay`
  fails with a clear error before building.
- `--no-publish`, source builds, branch deploys and checksum-based change
  detection behave as before.
- Adding the `importing` status requires a migration and contract update.
  Dashboard and CLI must show unknown statuses safely.

## Acceptance criteria

1. With relay disabled, all existing image-publication tests and local-e2e
   scenarios pass unchanged.
2. With relay enabled against an S3-compatible test store, such as MinIO in the
   local VPS simulator, `selfrun deploy` uses the relay and reaches a successful
   deployment. The deployed image digests match those produced by the direct
   transport for the same build output.
3. Layers that already exist in the repository are not uploaded again on a
   redeploy.
4. If a relay object is tampered with or truncated between seal and import, the
   publication fails with a specific code, nothing becomes `ready`, and the
   objects are removed.
5. Cancelling, expiring or failing a publication leaves no relay objects and no
   incomplete multipart uploads after the sweeper runs.
6. Presigned URLs, bucket credentials and authorization headers do not appear in
   CLI output, the build log, API logs, audit records or error responses.
7. An explicit `relay` against an instance without the relay fails before
   building. `auto` selects `direct` on such instances.
8. Live qualification on the designated staging control plane with Cloudflare
   R2: from a link where direct publication of a layer of at least 170 MB fails
   or exceeds 10 minutes, relay publication of the same image completes, and
   the deployment succeeds. Record throughput, the tested commit and the
   deployment reference on the validation issue.

## Implementation outline

These slices are suggestions for coordinator sub-issues. Dependencies are noted.

1. **Contracts, configuration and storage client** in `modules/contracts` and
   `modules/common`. Add the transport field, relay DTOs, the `importing`
   status, migration and options, and an S3 presign/multipart client with a
   canary probe. Prefer a maintained, MPL-compatible SDK over hand-written
   SigV4 code.
2. **API relay endpoints**, depending on slice 1. Add plan, URL refresh and seal
   endpoints, validation, quotas, layer-existence checks and audit events.
3. **Import worker and sweeper**, depending on slice 1. Add the leased import
   job, digest verification, registry push, cleanup and sweeping.
4. **CLI**, depending on the contracts in slice 1. Add transport selection, OCI
   export, the concurrent part uploader with retry and refresh, progress output,
   redaction and polling.
5. **Installer and documentation.** Add the relay settings and secret files to
   the server installer, and document them in `docs/self-hosting.md` and
   `docs/cli.md`, including the R2 setup and lifecycle rule.
6. **Tests and qualification.** Add unit and contract tests for each slice, a
   local-e2e scenario with an S3-compatible test store, and live R2
   qualification on staging.

## Open questions

- Should relay objects use client-side encryption, with a per-publication key
  held by the control plane, so the storage provider never sees image contents?
  The first release relies on a private bucket and provider encryption at rest.
- Should the dashboard expose the relay configuration status, or should it
  appear only in instance health and CLI output?
