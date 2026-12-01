# Exact CLI delivery

The dedicated `cli-release.yml` source implementation restores future CLI
binary publication. **No new binaries were published or qualified by this
change.** Historical artifacts are not retroactively authenticated by the new
workflow, which refuses to replace existing release assets. CLI `v*` and server
`server-v*` are distinct; neither installer uses repository-wide `latest`.

## Prepared server 1.0.0 and CLI 1.0.0

The selected pair is **server `server-v1.0.0` and new CLI `v1.0.0`**, pending
historical CLI cleanup, publication approval and release qualification. Both
eventual tags must select the **same eventual canonical `main` commit**,
including the reviewed release preparation changes, not merely two
compatible-looking version numbers.
Protocol 1 and exact-source compatibility remain unchanged; no CLI version
interval is introduced.

CLI 1.0.0 is an **intentional version reset from historical CLI 4.x**, not a
SemVer upgrade. This confirmed operator decision supersedes the interim CLI
1.0.4 selection. The operator separately authorized removal of historical CLI
tags, releases and assets before creating the new `v1.0.0`; this preparation
neither performs nor establishes completion of that cleanup. While an old
`v1.0.0` tag remains, it is not this candidate and must not be used as such.
The new CLI is not yet available or published by this preparation.
Select the exact newly signed CLI tag only after publication; neither `latest`
nor choosing the largest version number identifies this candidate. No automatic
downgrade is added.

The CLI release workflow takes its version from `RELEASE_TAG` and passes
`-p:Version="${RELEASE_TAG#v}"` with the exact source SHA to `dotnet publish`.
The project file's local-build default is not the release selector. Exact
source installation still accepts only canonical-main full SHAs or exact CLI
tags; selecting a stable tag does not bypass its canonical-main/source checks.
See the [server preparation preflight](../packaging/server/README.md#local-preparation-preflight)
and [release scope and limitations](../packaging/server/bundle/release-notes.md).

For guided server setup from a **review candidate**, or to publish your own
CLI with matching committed server source, see the [two seed paths](stateless-seed.md#guided-installation).
Future versioned CLI archives built by the updated release workflow also carry
matching TEST source. `selfrun help seed` reports whether a particular build
contains it. Selecting `local` is explicit and does not verify or install a
signed server release, even when the CLI archive itself is signed.

## Binary installation

Select an actual newly published signed **CLI** tag:

```sh
SELFRUN_INSTALL_MODE=binary SELFRUN_VERSION=v<exact-version> sh install.sh
```

```powershell
$env:SELFRUN_INSTALL_MODE = "binary"
$env:SELFRUN_VERSION = "v<exact-version>"
.\install.ps1
```

Acquire/review these canonical installer scripts over HTTPS or from a reviewed
source checkout before execution. Binary mode is the default, but an exact tag
is mandatory: there is deliberately no fabricated current version, automatic
downgrade, source fallback, SDK installation or server-channel selection.
Unsigned historical tags/missing new assets fail without replacing an installed
CLI. `SELFRUN_REPO` is accepted only as `muniperez/selfrun`.

Supported targets are `linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`.
There is no Intel macOS target. Outputs are self-contained, **untrimmed**
single files with native runtime components included, plus license/notices and
exact source metadata. No separate .NET runtime/SDK is needed. Native OS
dependencies still apply: use supported glibc Linux (Ubuntu 24.04 is the
initial host baseline), system ICU/OpenSSL/zlib/libstdc++, Apple Silicon macOS
15+ and Windows 11 x64. Alpine/musl, Rosetta and cross-OS execution are not
qualified targets. Native four-platform clean-machine qualification remains
outstanding; cross-publishing is not evidence that these ran.

Unix installation needs Python 3 and trusted system CA roots; Windows uses
PowerShell/.NET HTTP/ZIP APIs. Installers acquire Cosign **2.6.5** from the exact
official GitHub release and authenticate it using architecture-specific SHA-256
pins embedded in the reviewed installer. These pins were read from the official
`cosign_checksums.txt`; changing them requires independent upstream review.
This bootstrap copy is isolated in an owner-only staging directory, not
installed as a system tool. No unverified helper/CLI executes.

Before extraction, the installer verifies:

1. Sigstore production issuer `https://token.actions.githubusercontent.com`,
   public production trust root/transparency inclusion and the exact identity
   `https://github.com/muniperez/selfrun/.github/workflows/cli-release.yml@refs/tags/<selected-tag>`.
   No wildcard identity or bypass flags are permitted.
2. The complete signed `checksums.txt` inventory: exactly the four versioned
   archives and `cli-provenance.json`. Selected archive and provenance hashes
   must match; adjacent unsigned checksums alone are never authentication.
3. Signed provenance schema/tag/canonical workflow/full source SHA, selected RID
   and per-file inventory; archive entries must be regular, listed, unique,
   path-safe and bounded. No link/traversal/type bypass is extracted.
4. Embedded `cli-release.json`, native executable `--version` with exact source,
   and `--help`, before replacing `selfrun` or `selfrun.exe`.

Replacement is atomic on the installation filesystem. Windows retains the
previous executable as a uniquely named `.selfrun-previous-*.exe`;
replacement failure (including a locked executable) leaves it working.
Versioned notices live under `.selfrun/<tag>-<source>/`. Existing instance,
authentication and application configuration are not touched.
`SELFRUN_INSTALL_DIR` defaults to `/usr/local/bin` on Unix
(sudo when required) or `%LOCALAPPDATA%\Selfrun\bin` on Windows. The directory
and ancestors must be trusted, not shared writable paths/reparse links.
Unix users may select `$HOME/.local/bin` and add it to PATH; Windows preserves
the existing user-PATH integration.

## Explicit exact source mode

Git and the .NET **10 SDK** remain supported; no binary verification failure
silently builds source:

```sh
SELFRUN_INSTALL_MODE=source \
SELFRUN_VERSION=<full-lowercase-canonical-main-commit-sha> sh install.sh
```

Use the same environment variables with `install.ps1`. Exact CLI `v*` source
tags are also accepted, pinned before/after acquisition against canonical
`main`. Branches, `latest`, private repositories and server tags are rejected.
Source builds are self-contained/untrimmed single files with version/SHA
metadata and version/help checks before atomic executable replacement.
No SDK is installed for the user. This installer does not embed TEST server
source; use the [Seed publish profile](stateless-seed.md#publish-from-a-clone)
to build a CLI that does.

## Maintainer release boundary

Only canonical `main` commits selected by a new exact `vMAJOR.MINOR.PATCH`
with optional prerelease can enter publication. Actions are SHA-pinned, SDK
**10.0.404** and Cosign **2.6.5** are pinned. The workflow cross-publishes all
four RIDs with matching committed TEST source, packages MPL/.NET/YamlDotNet notices and source links, signs the
inventory with GitHub OIDC, verifies it, and publishes **new** assets only,
with `make_latest=false`. The `cli-release` environment must have maintainer
approvals/tag restrictions configured before authorized use; no protections
are configured or changed by this source implementation.

Run native clean-machine installer/security regressions on each target and
separately qualify every provider/server-architecture lifecycle before claiming
seed support. Current candidate server metadata/publication is a genuine gate,
not a completed prerequisite. Merging this feature is not permission to tag,
publish, provision, purchase, deploy or claim those checks passed.
