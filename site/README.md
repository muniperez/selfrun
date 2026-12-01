# Selfrun landing page

The published seed generator is <https://muniperez.github.io/selfrun/seed.html>.
The custom domain `selfrun.dev` is not configured. The site uses plain HTML and
CSS. The build script stages the public files and an explicit list of shared
README assets.
Asset links stay relative (`./`) so they work both at the custom domain root
and under the GitHub Pages project path
(`/selfrun/`).

## Preview locally

From the repository root, build to a new directory and serve it.

```sh
site/build.sh .local/artifacts/pages-preview/selfrun
python3 -m http.server 8248 --bind 127.0.0.1 --directory .local/artifacts/pages-preview/selfrun
```

Open <http://127.0.0.1:8248/>. Use a fresh output directory for each build.

## Seed connection generator

Open `./seed.html` (also linked from the home page). This is a working,
client-only connection-string generator with an optional published provider
catalog and manual fallback. It generates
one browser-crypto seed ID per page load; save the connection and load it to
resume without changing that identity. Settings never enter storage, a URL or
a network request. Tokens and SSH private keys belong only in the customer's
GitHub Environment, not this page.

The form follows [the shared wire contract](../docs/specs/github-actions-seed.md).
New creation requires an explicit one-creator/no-unresolved-create assertion;
existing target identity and SSH trust must be obtained independently.
Only Ubuntu 24.04 is supported. Provider selections and exact release/source
availability require independent review.

The caller YAML intentionally contains two unresolved exact workflow/CLI pins.
Replace them with reviewed references that include the integrated connection
interface. Signed releases are the default; source builds are an explicit TEST
choice, never a fallback. The selected executing job reads its own Environment
variable and secrets. Generating a caller does not qualify hosted Actions,
authorize spending, or publish a release.

Run the dependency-free contract tests:

```sh
node --test site/tests/seed-connection.test.mjs
```

For browser checks, use an existing Playwright package directory. Build beneath
an ignored `.local/artifacts/` directory, serve its parent so `/` and `/selfrun/`
can be checked (stage the same files at both paths), then run:

```sh
node site/tests/seed-browser.mjs PATH_TO_PLAYWRIGHT_PACKAGE http://127.0.0.1:8248 .local/artifacts/seed-browser
```

This checks desktop and 320/360/390px layouts, copy/fallback, keyboard labels,
import/continuation, stable identity, encoding, and absence of settings requests
or browser storage. Stop the local helper server after testing.

## Publish

Set **Settings → Pages → Source** to **GitHub Actions**, then run
**Publish landing page** on `main` from the Actions tab. The workflow builds
and smoke-tests the CLI on each supported platform and stages its archive under
`downloads/`. The local HTML preview omits these archives.

Once DNS for `selfrun.dev` is pointed at GitHub Pages, configure the custom
domain in **Settings → Pages**.

The same main-only publication also runs daily at 06:23 UTC and refreshes the
public provider catalog while preserving each provider's last successful
snapshot. Hetzner and DigitalOcean need dedicated read-only CI secrets; Vultr's
catalog is public and does not use a credential. See
[catalog activation, provenance and retention](../docs/provider-catalog.md).
Missing credentials are an activation blocker for that provider, not a
successful collection or permission to publish fixture data.
