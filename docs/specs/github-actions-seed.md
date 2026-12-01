# GitHub Actions build and seed

## Goal and release gate

Before V1 publication, a user can generate a seed connection string on the
Selfrun website, save it in their GitHub Environment, and run a small workflow
in their own repository that calls the existing reusable seed workflow.
Users do not author JSON or put credentials into the website.

This extends `.github/workflows/seed.yml`, not the app deployment workflow.
Source integration, hosted Actions qualification, and live installation are
separate acceptance gates. Existing source-only completion of #91 is not live
acceptance. Related work: #80, #365, #459, and release preparation #460.

## User experience

The website provides a client-only form for supported provider, account scope,
region, size, architecture, dashboard/app domains, and server version. It
generates a stable seed ID once, preserves it while editing, and permits
resuming an existing target. Required account scope must remain explicit; the
generator cannot discover it without credentials. The SSH host key is pinned on
first use; an optional pin from a prior report keeps it across runs.
Ubuntu 24.04 is the supported image, not an arbitrary-image selector.

Output consists of a connection string, readable settings summary, and a
copyable caller workflow. The primary setup is one Environment variable
`SELFRUN_SEED_CONNECTION` plus two separate Environment secrets:
`SELFRUN_SEED_PROVIDER_CREDENTIAL` and `SELFRUN_SEED_SSH_KEY`.
No token/private-key input, analytics submission, remote validation, URL
sharing, browser persistence, or network request carries form contents.

The generated workflow pins the reusable workflow to a reviewed commit and
selects an exact CLI revision/version. Unresolved version/SHA placeholders must
be conspicuous and must never masquerade as an available signed V1 release.
Environment protection, plan review, billable creation, host identity, DNS,
browser setup, and independent recovery custody remain clear user handoffs.

## Shared connection-string contract

Use `selfrun://seed?` followed by UTF-8 URL-encoded name/value query pairs.
This is non-secret configuration, not an authentication URL. No userinfo,
password, port, fragment, or path other than empty or `/` is allowed.
Keys are case-sensitive and use the existing CLI configuration names.
Repeated keys, unknown keys, malformed escapes, control characters, empty
required values, and credential/key material fields are rejected, not ignored.

Required keys: `seedId`, `provider`, `providerAccount`, `region`, `size`,
`domain`, `appDomain`, `serverVersion`. Optional keys: `architecture`
(default `linux/amd64`), `initialCreationIntent`, and the flat existing-target
fields `serverId`, `ipv4`, `hostFingerprint`, `image`, `primaryIpId`.
Target detail fields require `serverId`; map them to the CLI's `target` object.
Map the other fields to the existing protected schema-1 configuration.
No new CLI configuration schema or connection-string parser is required in
the public CLI: JSON remains internal to the reusable wrapper.

Both generator and workflow must agree on encoding of spaces, plus signs,
Unicode and reserved characters, and on stable seed identity across edits and
reruns. Do not silently regenerate IDs, infer creation authority from absence,
or weaken the existing CLI validation.

Retain the legacy `SELFRUN_SEED_CONFIG` secret interface for existing callers.
New callers use the executing job's selected Environment variable by name,
not caller-side Environment variable resolution. An optional explicit
`connection_string` input may override that variable. If both connection and
legacy JSON configuration are supplied, fail with an actionable ambiguity error.

## Build and seed behavior

Keep signed server release installation as the default. Add an explicit
`artifact_source: local-source` opt-in for unpublished TEST source; never
fallback from failed signature/download checks.

Local-source mode requires an exact supported canonical-main CLI source SHA.
Package the same clean, committed revision using the existing
`scripts/self-hosting/local_source.py` interface and build the matching CLI.
Derive the package version from the reviewed `serverVersion`. Pass the same
source archive and its digest through existing `--local-source` and
`--source-sha256` options on both plan and apply. Independent fresh-runner
packaging of identical source/version must produce identical approval inputs.
Product images build on the VPS through the existing installer; this work
does not publish images, tags, binaries or releases.

Preserve exact-plan approval, read-only check, manual dispatch for mutation,
protected files, secret-free allowlisted reports, verified SSH, one-creator
rules, uncertain-create reconciliation, same-target continuation, and
fail-closed incompatible installation/upgrade behavior.

## Acceptance

- Website generator works at root and project-path hosting, desktop and narrow
  widths, with keyboard labels, readable validation and usable copy controls.
- Generated configuration and caller YAML are consumed by the actual workflow;
  test the boundary rather than only testing each component in isolation.
- Focused tests cover supported providers, encoding, malformed/unknown/duplicate
  fields, stable identity, legacy compatibility, secret exclusion, explicit
  source trust, deterministic packaging and unchanged approval protections.
- Independently exercise a real GitHub-hosted caller using Environment-only
  configuration/secrets with no repository-secret duplicates; retain sanitized
  run URLs and prove settings do not leak through logs or artifacts.
- Independently qualify approved plan/apply, same-target continuation,
  final health/browser/recovery handoffs and a safe rerun without another VPS.
  Record exact source, trust mode, resource identity and retained billing.
- A new VPS or host modification requires separate explicit target, resource
  and spending authorization. Existing Cloud2 must not be reseeded, replaced,
  or used as an empty install target. Blocked live gates remain open.

## Scope boundaries

No automatic DNS management, recovery-secret export into Actions, provider
capability changes, arbitrary images, upgrade/replacement automation, broad
provider matrix, app deployment/wake qualification, or automatic publication.
Use existing tools and tests; do not introduce a frontend framework for this
small static tool. Issues are the execution ledger, not this specification.
