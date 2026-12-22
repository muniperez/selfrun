#!/usr/bin/env python3
"""Rehearse production SQLite upgrades using two actual API binaries."""

import argparse
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[2]
RENAMED = {
    ("grafana_launch_codes", "minicloud_user_id"): "selfrun_user_id",
    ("grafana_proxy_sessions", "minicloud_user_id"): "selfrun_user_id",
    ("grafana_user_bindings", "minicloud_user_id"): "selfrun_user_id",
}
NOW = "2026-01-01 00:00:00+00:00"


def migrate(api, database, key, *, error=None):
    env = {name: os.environ[name] for name in ("PATH", "DOTNET_ROOT", "LD_LIBRARY_PATH") if name in os.environ}
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Production",
        "Database__Provider": "Sqlite",
        key: f"Data Source={database}",
    })
    result = subprocess.run(
        ["dotnet", api, "migrate"], cwd=database.parent, env=env, capture_output=True, text=True, timeout=120
    )
    if error is None:
        assert result.returncode == 0, result.stdout + result.stderr
    else:
        assert result.returncode != 0 and error in result.stderr, result.stdout + result.stderr
    return result.returncode


def columns(db, table):
    return [row[1] for row in db.execute(f'PRAGMA table_info("{table}")')]


def insert(db, table, values):
    available = set(columns(db, table))
    values = {name: value for name, value in values.items() if name in available}
    names = ", ".join(f'"{name}"' for name in values)
    placeholders = ", ".join("?" for _ in values)
    db.execute(f'INSERT INTO "{table}" ({names}) VALUES ({placeholders})', tuple(values.values()))


def tables(db):
    return [row[0] for row in db.execute(
        "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"
    )]


def seed(db):
    available = set(tables(db))
    insert(db, "organizations", {
        "id": "synthetic-org", "name": "Synthetic", "slug": "synthetic", "created_at": NOW, "updated_at": NOW,
    })
    insert(db, "apps", {
        "id": "synthetic-app", "organization_id": "synthetic-org", "name": "Synthetic", "slug": "synthetic",
        "plan": "P0V0", "database": "None", "ssh_revision": 0, "deletion_status": "queued",
        "deletion_next_attempt_at": NOW, "created_at": NOW, "updated_at": NOW,
    })
    if "image_publications" in available:
        insert(db, "image_publications", {
            "id": "synthetic-image-publication", "organization_id": "synthetic-org", "app_id": "synthetic-app",
            "service_name": "api", "idempotency_key": "synthetic-image-publication",
            "repository": "synthetic-org/synthetic-app/api", "candidate_tag": "synthetic-image-publication",
            "target_version": "a" * 64, "platform": "linux/amd64", "input_sha256": "b" * 64,
            "status": "Pending", "revision": 0, "created_at": NOW, "updated_at": NOW, "expires_at": NOW,
        })
    insert(db, "provider_accounts", {
        "id": "synthetic-provider", "organization_id": "synthetic-org", "name": "Synthetic provider",
        "provider_type": "Hetzner", "enabled": 1, "credential_store_provider": "fixture",
        "credential_path": "/synthetic", "credential_generation": "1", "validation_status": "unknown",
        "revision": 1, "created_at": NOW, "updated_at": NOW,
    })
    insert(db, "grafana_user_bindings", {
        "id": "synthetic-binding", "organization_id": "synthetic-org", "minicloud_user_id": "synthetic-user",
        "selfrun_user_id": "synthetic-user", "grafana_user_id": 1, "expected_role": "Viewer",
        "reconciliation_status": "ready", "created_at": NOW, "updated_at": NOW,
    })
    insert(db, "grafana_launch_codes", {
        "id": "synthetic-code", "organization_id": "synthetic-org", "app_id": "synthetic-app",
        "minicloud_user_id": "synthetic-user", "selfrun_user_id": "synthetic-user", "code_hash": "synthetic-hash",
        "destination": "/", "expires_at": NOW, "created_at": NOW,
    })
    insert(db, "grafana_proxy_sessions", {
        "id": "synthetic-session", "organization_id": "synthetic-org", "app_id": "synthetic-app",
        "minicloud_user_id": "synthetic-user", "selfrun_user_id": "synthetic-user", "session_hash": "synthetic-hash",
        "expires_at": NOW, "last_seen_at": NOW, "created_at": NOW,
    })
    insert(db, "server_instances", {
        "id": "synthetic-server", "organization_id": "synthetic-org", "app_id": "synthetic-app",
        "provider": "hetzner", "region": "nbg1", "status": "active", "bootstrap_status": "ready",
        "created_at": NOW, "updated_at": NOW,
    })
    if "environment_retained_addresses" in available:
        insert(db, "environment_retained_addresses", {
            "id": "synthetic-address", "environment_id": "synthetic-app", "organization_id": "synthetic-org",
            "provider": "Hetzner", "provider_account_id": "synthetic-provider",
            "provider_address_id": "synthetic-address-id", "ipv4": "192.0.2.20", "region": "nbg1",
            "state": "assigned", "allocation_intent_id": "synthetic-intent", "last_error_code": "synthetic-error",
            "last_error_message": "synthetic message", "created_at": NOW,
        })
        insert(db, "environment_power_operations", {
            "id": "synthetic-operation", "organization_id": "synthetic-org", "environment_id": "synthetic-app",
            "kind": "wake", "trigger": "manual", "actor_json": "{}", "status": "running",
            "step": "restore_pending", "ownership_token": "synthetic-lease", "lease_expires_at": NOW,
            "attempt_count": 1, "created_at": NOW, "updated_at": NOW,
        })
    if "development_workspaces" in available:
        insert(db, "development_workspaces", {
            "id": "synthetic-workspace", "organization_id": "synthetic-org", "created_by": "synthetic-user",
            "name": "Retired", "keep_running": 0, "primary_vm_id": "synthetic-vm",
            "provider_account_id": "synthetic-provider", "region": "nbg1", "volume_size_gb": 10,
            "volume_status": "deleted", "volume_filesystem": "ext4", "storage_monthly_rate": "0",
            "currency": "USD", "idempotency_key": "synthetic-key", "request_digest": "synthetic-digest",
            "revision": 1, "created_at": NOW, "updated_at": NOW,
        })
    db.commit()


def snapshot(db):
    return {
        table: (columns(db, table), sorted(db.execute(f'SELECT * FROM "{table}"').fetchall(), key=repr))
        for table in tables(db)
    }


def assert_preserved(db, before, require_restore):
    after = snapshot(db)
    current_tables = set(tables(db))
    assert {
        "image_publication_relay_plans",
        "image_publication_relay_blobs",
    } <= current_tables, "Current SQLite schema is missing image relay persistence tables"
    for table, (old_columns, old_rows) in before.items():
        assert table in after, f"Missing table {table}"
        new_columns, new_rows = after[table]
        indexes = [new_columns.index(RENAMED.get((table, column), column)) for column in old_columns]
        rows = sorted([tuple(row[index] for index in indexes) for row in new_rows], key=repr)
        assert rows == old_rows, f"Rows changed in {table}"
    if "image_publications" in before and any(
        row[before["image_publications"][0].index("id")] == "synthetic-image-publication"
        for row in before["image_publications"][1]
    ):
        assert "transport" in columns(db, "image_publications")
        assert db.execute(
            'SELECT transport FROM image_publications WHERE id = ?',
            ("synthetic-image-publication",),
        ).fetchone() == ("direct",), "Existing image publication did not default to direct transport"
    assert not db.execute("PRAGMA foreign_key_check").fetchall()
    if require_restore:
        assert {
            "restore_dispatch_state", "restore_dispatched_at",
            "restore_provider_server_id", "restore_reconcile_after",
        } <= set(columns(db, "environment_power_operations"))
        old_columns, old_rows = before.get("environment_power_operations", ([], []))
        if old_rows and "restore_dispatch_state" not in old_columns:
            assert db.execute("""
                SELECT restore_dispatch_state, restore_dispatched_at, restore_provider_server_id, restore_reconcile_after
                FROM environment_power_operations WHERE id = 'synthetic-operation'
                """).fetchone() == (None, None, None, None)
    assert {
        "allocation_intent_id", "last_error_code", "last_error_message",
    } <= set(columns(db, "environment_retained_addresses"))
    assert "deletion_next_attempt_at" in columns(db, "apps")
    return after


def clone(source, destination):
    with sqlite3.connect(source) as source_db, sqlite3.connect(destination) as target_db:
        source_db.backup(target_db)


def rehearse(old_api, new_api, directory, old_key="ConnectionStrings__Selfrun", require_restore=False, *,
             expected_empty_tables=()):
    old_api, new_api = Path(old_api).resolve(strict=True), Path(new_api).resolve(strict=True)
    database = directory / "upgrade.db"
    migrate(old_api, database, old_key)
    with sqlite3.connect(database) as db:
        db.execute("PRAGMA foreign_keys = ON")
        seed(db)
        before = snapshot(db)
    unknown = directory / "unknown.db"
    clone(database, unknown)
    with sqlite3.connect(unknown) as db:
        db.execute("CREATE TABLE unknown_sentinel (id TEXT PRIMARY KEY)")
        db.execute("INSERT INTO unknown_sentinel VALUES ('preserve')")
        db.commit()
        unknown_before = snapshot(db)
    code = migrate(new_api, unknown, "ConnectionStrings__Selfrun", error="recognized")
    with sqlite3.connect(unknown) as db:
        assert snapshot(db) == unknown_before
        assert not db.execute("PRAGMA foreign_key_check").fetchall()
    print(f"PASS: unknown SQLite schema rejected without mutation (exit {code})", flush=True)

    if "development_workspaces" in before:
        unknown_workspace = directory / "unknown-workspace.db"
        clone(database, unknown_workspace)
        with sqlite3.connect(unknown_workspace) as db:
            db.execute("CREATE TABLE development_workspace_unknown (id TEXT PRIMARY KEY)")
            db.commit()
            workspace_before = snapshot(db)
        code = migrate(new_api, unknown_workspace, "ConnectionStrings__Selfrun", error="workspace schema is unrecognized")
        with sqlite3.connect(unknown_workspace) as db:
            assert snapshot(db) == workspace_before
        print(f"PASS: unknown workspace schema rejected without mutation (exit {code})", flush=True)

        workspace_only = directory / "workspace-only.db"
        clone(database, workspace_only)
        with sqlite3.connect(workspace_only) as db:
            db.execute("PRAGMA foreign_keys = OFF")
            for table in tables(db):
                if not table.startswith("development_workspace"):
                    db.execute(f'DROP TABLE "{table}"')
            db.commit()
            workspace_only_before = snapshot(db)
        code = migrate(new_api, workspace_only, "ConnectionStrings__Selfrun", error="no matching schema")
        with sqlite3.connect(workspace_only) as db:
            assert snapshot(db) == workspace_only_before
        print(f"PASS: workspace-only schema rejected without mutation (exit {code})", flush=True)

        active = directory / "active.db"
        clone(database, active)
        with sqlite3.connect(active) as db:
            db.execute("UPDATE development_workspaces SET volume_status = 'ready'")
            db.commit()
            active_before = snapshot(db)
        code = migrate(new_api, active, "ConnectionStrings__Selfrun", error="workspaces that have not been retired")
        with sqlite3.connect(active) as db:
            assert snapshot(db) == active_before
        print(f"PASS: active workspace rejected without mutation (exit {code})", flush=True)

    after_upgrade = None
    for attempt in (1, 2):
        code = migrate(new_api, database, "ConnectionStrings__Selfrun")
        with sqlite3.connect(database) as db:
            after = assert_preserved(db, before, require_restore)
            for table in expected_empty_tables:
                assert table in after and not after[table][1], f"Expected an empty SQLite table: {table}"
            upgraded_state = (after, db.execute("SELECT * FROM sqlite_schema ORDER BY type, name").fetchall())
            if after_upgrade is not None:
                assert upgraded_state == after_upgrade, "SQLite replay mutated the upgraded schema or rows"
            after_upgrade = upgraded_state
        print(f"PASS: SQLite production upgrade attempt {attempt} (exit {code}), data and foreign keys preserved",
              flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--old-api", type=Path, required=True)
    parser.add_argument("--new-api", type=Path, required=True)
    parser.add_argument("--old-connection-key", default="ConnectionStrings__Selfrun")
    parser.add_argument("--require-restore", action="store_true")
    args = parser.parse_args()
    artifacts = ROOT / ".local" / "artifacts"
    artifacts.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="sqlite-upgrade-", dir=artifacts) as directory:
        rehearse(args.old_api, args.new_api, Path(directory), args.old_connection_key, args.require_restore)


if __name__ == "__main__":
    main()
