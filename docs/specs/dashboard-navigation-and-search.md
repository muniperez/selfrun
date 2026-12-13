# Dashboard navigation and resource search

## Goal and scope

Improve authenticated Selfrun screens with universal resource search, consistent
back navigation and breadcrumbs, and readable app settings. This is an
incremental workstream; additional requests can join the coordinator issue before
the final PR. Do not push or open a PR until the user requests it.

## Ownership

- Search owns AppShell, shadcn Command dialog/results, dashboard search client,
  search API and focused backend tests.
- Navigation owns PageScaffold, shared navigation components and other screen
  integration, excluding AppShell and AppSettingsModule.
- Settings owns AppSettingsModule and its focused components/tests.

Integrate isolated implementation branches on one coordinator branch.

## Search behavior and necessary backend plan

Search apps, environments and services by visible names. Include parent context
to distinguish duplicates. Navigate to app landing, environment overview, and a
service-specific destination within its environment. Service selection must
select or focus the actual service, not merely open a generic environment screen.

Add an authenticated GET endpoint in the existing /api namespace. Scope every
query to the current organization and existing apps-read authorization. Query
persisted resource metadata, never runtime/provider calls or secrets. Bound input
and result counts; rank exact/prefix matches first and substring matches after
them, deterministically. Document response identity, parent context, limits and
service resolution from the authoritative persisted service representation.
No new search infrastructure or deployment-history graph loading is needed.

Debounce non-empty queries and cancel or ignore stale requests. Clear results
when the organization changes. Use shadcn Command primitives for the search input
and grouped results. Provide loading, empty and retryable error states, keyboard
selection, Escape and a platform-appropriate shortcut. Do not intercept typing
in editable fields. Keep the mobile sidebar trigger.

## Consistent navigation

Authenticated product pages use the same back-button and breadcrumb row. Back
targets a known parent inside Selfrun, including on direct deep links; it must
not unexpectedly leave the dashboard. Link only existing destinations. Mark
the current breadcrumb with aria-current and preserve mobile wrapping.
App settings links its application ancestor to that app's landing route.

`PageScaffold` renders the shared navigation row even when breadcrumbs are
omitted (the title becomes the current crumb). It keeps its existing interface;
optional `backTo: { to, label }` overrides the closest linked ancestor and
`backTo: null` disables back. Root pages show a disabled back control to keep
the row consistent. Settings is a grouping label, not a `/settings` landing
link; account, team, GitHub and API key screens therefore have no parent link.
Custom headers and page actions remain independent of this row.

## App settings cleanup

Keep application naming, environment creation/rename/delete, placement, SSH
selection/registration and sleep controls functional with existing permissions
and locked states. Replace long SSH prose in a narrow table column with compact
status and an accessible full-width disclosure or equivalent detail surface.
Sleep controls also need sufficient width (existing issue #444). Preserve action
confirmations and clearly separate destructive operations.

Environment summaries show SSH mode, registration status and selection locks.
**SSH details** expands the saved key, account, revision, verified login and
selection controls below the environment, across the entire table width.
**Sleep settings** uses its own full-width detail surface. Both disclosures can
be opened independently with Enter or Space; mobile detail rows must not inherit
the summary's two-column grid. Selected SSH keys also have a wrapping readout so
long option labels remain available when a native select truncates them.

## Acceptance and verification

- All three search result types navigate to the selected resource. Duplicate
  names are distinguishable; no cross-organization resource leakage.
- Search is available across authenticated desktop/mobile screens and usable
  entirely by keyboard.
- Navigation is consistent across apps, databases, deployments, plans and
  workspace settings. App settings' application breadcrumb is clickable.
- Settings summaries stay compact with long values. Expanded SSH/sleep controls
  are readable at 1440px, 390px and 320px without page overflow.
- Add focused dashboard tests for result selection, stale/error states,
  breadcrumbs/back links and settings disclosures. Add API tests for resource
  types, authorization, organization isolation and query bounds.
- Run affected dashboard tests/build, affected .NET tests and browser checks.
  Put generated evidence under ignored .local/artifacts.
- Record assignments/results on GitHub issues. This batch authorizes no
  deployment, installation-state replacement, push or PR creation.
