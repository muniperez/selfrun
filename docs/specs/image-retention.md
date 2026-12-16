# Managed image retention

## Goal

Prevent environments from reaching the 128 unretired-publication limit simply by deploying regularly, while preserving images for running services and recent rollbacks.

## Scope and behavior

- An instance-wide setting selects how many distinct previous successfully deployed managed images to keep per environment and service. The default is three; zero disables previous-image retention, not protection of images in use.
- Successful application rollouts and scheduled registry maintenance apply the same policy. Admission at the cap also applies it to existing publications. Failed and canceled attempts do not consume rollback slots.
- Retire publication metadata before reclaiming bytes. Physical cleanup stays in fenced registry maintenance and may delete a repository manifest only if no live reference needs it. Keep rollback admission and retirement serialized. Do not interrupt active uploads for scheduled garbage collection.
- Report retirement through publication status details and the existing audit trail.

## Acceptance criteria

Verify default, zero and nondefault counts, independent environment/service histories, repeated and shared digests, in-flight deployments and uploads, redispatch of retained images, and admission for an environment already at 128 publications. Confirm that retrying maintenance is safe and that cleanup does not delete the current or retained rollback manifests.
