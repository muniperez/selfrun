# Opt-in isolation for app-local PostgreSQL

## Problem

When an environment uses `database: postgres`, the runtime deployment script
injects the same app-local PostgreSQL connection into every service without a
standalone database binding. For example, a public frontend can receive the same
credential as the API even when only the API needs PostgreSQL. See
[`service_environment` in the runtime deployment script](../../scripts/github-actions/selfrun-deploy/remote-deploy.sh).

[Standalone PostgreSQL bindings](database-management-and-backups.md) already
select which services receive a standalone database credential. This proposal
covers the PostgreSQL instance deployed alongside application services. SQLite
and standalone bindings keep their existing contracts.

## Proposed behavior

- Make isolation opt-in per environment. Before the first rollout, require an
  explicit database access decision for each active service. Show which active
  services will gain or lose access so operators can update application
  configuration before rollout.
- In an opted-in environment, inject the app-local connection only into
  authorized services. Put PostgreSQL on a private network reachable by those
  services. Keep its port unpublished and verify that a service without access
  cannot connect by DNS or direct IP.
- Use a restricted application role. Schema ownership and migration privileges
  stay with a separate role. Define a maintenance path and document how teams
  replace any application startup migrations before opting in.
- Persist access policy at environment scope. Scope an update to the affected
  service set and resolve omitted values against the current policy when queued
  work is claimed. A partial deploy, older CLI, or image rollback must preserve
  the current policy. Reject stale queued changes before they can overwrite it.
- Preserve existing volumes and data. During adoption, fence concurrent
  deploys, inspect ownership and grants, and stop if the platform cannot safely
  adopt existing objects. Once host changes begin, record enough state to
  reconcile an interrupted rollout without restoring shared access.

## Acceptance criteria

1. An existing environment that has never opted in can deploy with its current
   configuration. Standalone bindings and app-local SQLite behave as before.
2. Adopting isolation on an existing database preserves rows and allows an
   authorized service to read and write. The application role cannot perform
   schema changes or administer PostgreSQL. An unauthorized service receives no
   database credential and cannot connect to the database.
3. Failure or cancellation after the first host change leaves a recoverable
   state. Retrying deployment, including with an older CLI that omits the
   policy, never restores shared access. Cover queued deploys and image rollback.
4. Exercise compatibility and stale-policy handling in automated tests, and
   validate adoption, reachability, and recovery against PostgreSQL and Docker
   in a disposable environment using synthetic data.

Before implementation, settle the opt-in configuration and capability upgrade
path, the authorized migration workflow, and how an operator recovers an
interrupted adoption. Keep those decisions aligned with the current deployment
and maintenance contracts.
