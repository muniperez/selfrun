using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using static Selfrun.Common.Data.SqliteDatabaseInitializer;

namespace Selfrun.Common.Data;

internal static class SqliteHistoricalUpgrade
{
    // Based on the SQLite runtime model at feb8073 with Selfrun identifiers.
    private const string SourceFingerprint = "F9550969B6E4E82FF4819CE56F5DC0B5228B7585C29EE444469F7804D31DC76F";
    // Exact sqlite_schema emitted by the previous API binary at coordinator base 85f1932.
    private const string CoordinatorBaseRuntimeFingerprint = "EDEE097C20DE84231749CAE7F9587489F1261B689154345CF5377319EB4DCAF1";
    // Exact sqlite_schema emitted by the #432 API binary at coordinator base 14bee23.
    private const string CoordinatorRetryScheduleRuntimeFingerprint = "D3F01D6AF16D25896AC7C854EEC48C454E747AFE28B6CA6B87351064E7A192F8";
    // Exact sqlite_schema emitted by the #431 API binary at f78e4bc, based on #432.
    private const string CoordinatorRetainedAddressRecoveryRuntimeFingerprint = "1C05A4C56A3F0285B12EA8A7245733D28253CAA3FB9D5B2D06266AED15155DD1";
    // Exact SQLite schemas emitted by the tagged workspace-bearing release and integrated predecessors.
    private const string ReleasedRuntimeFingerprint = "F7400C688D72C482635EFBA98322B66C86557F875B96B789537317F8F89C65DC";
    private const string ReleasedWorkspaceFingerprint = "A4641789575D4026DCE7B3F723AE83934BA2767A06B7D05C8A1C405CFD61C9F2";

    internal static bool IsSupported(IReadOnlyList<SchemaObject> schema) => Fingerprint(schema) == SourceFingerprint;

    internal static bool IsCoordinatorBaseRuntimeSchema(IReadOnlyList<SchemaObject> schema) =>
        Fingerprint(schema) == CoordinatorBaseRuntimeFingerprint;

    internal static bool IsCoordinatorRetryScheduleRuntimeSchema(IReadOnlyList<SchemaObject> schema) =>
        Fingerprint(schema) == CoordinatorRetryScheduleRuntimeFingerprint;

    internal static bool IsCoordinatorRetainedAddressRecoveryRuntimeSchema(IReadOnlyList<SchemaObject> schema) =>
        Fingerprint(schema) == CoordinatorRetainedAddressRecoveryRuntimeFingerprint;

    internal static bool IsPreRestoreRuntimeSchema(IReadOnlyList<SchemaObject> schema) =>
        IsCoordinatorRetryScheduleRuntimeSchema(schema) ||
        IsCoordinatorRetainedAddressRecoveryRuntimeSchema(schema);

    internal static bool IsReleasedRuntimeSchema(IReadOnlyList<SchemaObject> schema) =>
        Fingerprint(schema) == ReleasedRuntimeFingerprint;

    internal static bool IsReleasedWorkspaceSchema(IReadOnlyList<SchemaObject> schema) =>
        Fingerprint(schema) == ReleasedWorkspaceFingerprint;

    internal static bool IsReleasedWorkspaceObject(SchemaObject entry) =>
        entry.TableName.StartsWith("development_workspace", StringComparison.Ordinal);

    private static string Fingerprint(IReadOnlyList<SchemaObject> schema) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            schema.Select(entry => $"{entry.Type}\0{entry.Name}\0{entry.Sql}")))));

    internal static bool IsEnvironmentPowerTable(string table) => table is
        "environment_sleep_settings" or "environment_power_operations" or "environment_snapshots" or "environment_retained_addresses";

    // EF cannot model SQLite expression indexes. Install them on both the
    // reference and the database after recognizing/upgrading its base schema.
    internal static Task AddPerformanceIndexesAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction, $$"""
            CREATE INDEX ix_runtime_status_snapshots_server_observed
                ON runtime_status_snapshots (runtime_server_id, {{RuntimeSnapshotOrdering.SqliteObserved}});
            CREATE INDEX ix_runtime_status_snapshots_server_received
                ON runtime_status_snapshots (runtime_server_id, {{RuntimeSnapshotOrdering.SqliteReceived}});
            CREATE INDEX ix_environment_power_operations_display_history
                ON environment_power_operations (organization_id, environment_id,
                    unixepoch(substr(updated_at, 1, 19) || substr(updated_at, -6)) DESC,
                    CASE WHEN substr(updated_at, 20, 1) = '.' THEN CAST('0.' || substr(updated_at, 21, 7) AS REAL) ELSE 0 END DESC,
                    unixepoch(substr(created_at, 1, 19) || substr(created_at, -6)) DESC,
                    CASE WHEN substr(created_at, 20, 1) = '.' THEN CAST('0.' || substr(created_at, 21, 7) AS REAL) ELSE 0 END DESC,
                    id COLLATE BINARY DESC);
            CREATE INDEX ix_deployments_organization_paging
                ON deployments (organization_id, {{UtcTicks("created_at")}} DESC, id COLLATE BINARY DESC);
            CREATE INDEX ix_deployments_app_paging
                ON deployments (organization_id, app_id, {{UtcTicks("created_at")}} DESC, id COLLATE BINARY DESC);
            CREATE INDEX ix_runtime_log_records_app_observed_ticks
                ON runtime_log_records (app_id, {{UtcTicks("observed_at")}}, id COLLATE BINARY);
            CREATE INDEX ix_deployment_logs_created_ticks
                ON deployment_logs (deployment_id, {{UtcTicks("created_at")}}, id COLLATE BINARY);
            CREATE INDEX ix_deployment_events_created_ticks
                ON deployment_events (deployment_id, {{UtcTicks("created_at")}}, id COLLATE BINARY);
            """, cancellationToken);

    internal static Task DropPerformanceIndexesAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction, """
            DROP INDEX ix_runtime_status_snapshots_server_observed;
            DROP INDEX ix_runtime_status_snapshots_server_received;
            DROP INDEX ix_environment_power_operations_display_history;
            DROP INDEX ix_deployments_organization_paging;
            DROP INDEX ix_deployments_app_paging;
            DROP INDEX ix_runtime_log_records_app_observed_ticks;
            DROP INDEX ix_deployment_logs_created_ticks;
            DROP INDEX ix_deployment_events_created_ticks;
            """, cancellationToken);

    private static string UtcTicks(string column) => $"""
        (unixepoch(substr({column}, 1, 19) || substr({column}, -6)) * 10000000 +
            CASE WHEN substr({column}, 20, 1) = '.' THEN
                CAST(substr(substr({column}, 21, length({column}) - 26) || '0000000', 1, 7) AS INTEGER)
            ELSE 0 END)
        """;

    internal static async Task EnsureWorkspacesRetiredAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM development_workspaces
                WHERE volume_status <> 'deleted' OR provider_volume_id IS NOT NULL OR volume_attached_vm_id IS NOT NULL)
              OR EXISTS (SELECT 1 FROM development_workspace_vms
                WHERE phase <> 'deleted' OR desired_state <> 'stopped' OR compute_reserved <> 0 OR start_after_stop <> 0
                  OR gateway_ready <> 0 OR provider_server_id IS NOT NULL OR provider_ip_id IS NOT NULL
                  OR provider_firewall_id IS NOT NULL OR runtime_credential_ref IS NOT NULL)
              OR EXISTS (SELECT 1 FROM development_workspace_operations WHERE status IN ('pending', 'running'))
              OR EXISTS (SELECT 1 FROM development_workspace_gateway_routes)
              OR EXISTS (SELECT 1 FROM development_workspace_gateway_sessions)
              OR EXISTS (SELECT 1 FROM development_workspace_task_leases)
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0)
            throw new InvalidOperationException(
                "The Selfrun database contains workspaces that have not been retired. Permanently delete all workspaces with the workspace-bearing release before upgrading.");
    }

    internal static async Task UpgradeReleasedAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        await EnsureForeignKeysAsync(connection, transaction, cancellationToken);
        // The server_instances rebuild below adds the provider identity columns with the host-key columns.
        await AddEnvironmentPowerAsync(connection, transaction, reference, target, cancellationToken,
            addServerIdentity: false);
        await RebuildAsync(connection, transaction, reference, target, "server_instances",
            new Dictionary<string, string>
            {
                ["host_key_fingerprint"] = "NULL",
                ["host_key_verified_at"] = "NULL",
                ["host_key_enrollment_secret"] = "NULL",
                ["provider_identity_status"] = "NULL",
                ["provider_identity_checked_at"] = "NULL"
            }, [], cancellationToken);
        await RecreateIndexesAsync(connection, transaction, target, "server_instances", cancellationToken);
        foreach (var table in new[] { "grafana_launch_codes", "grafana_proxy_sessions", "grafana_user_bindings" })
        {
            await RebuildAsync(connection, transaction, reference, target, table,
                new Dictionary<string, string> { ["selfrun_user_id"] = "minicloud_user_id" },
                ["minicloud_user_id"], cancellationToken);
            await RecreateIndexesAsync(connection, transaction, target, table, cancellationToken);
        }
        await AddImagePublicationTransportAsync(connection, transaction, reference, target, cancellationToken);
    }

    internal static async Task AddEnvironmentPowerAsync(SqliteConnection connection, SqliteTransaction transaction,
        SqliteConnection reference, IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken,
        bool addServerIdentity = true)
    {
        foreach (var entry in target.Where(entry => IsEnvironmentPowerTable(entry.TableName)).OrderBy(entry => entry.Type != "table"))
            await ExecuteAsync(connection, transaction, entry.Sql!, cancellationToken);
        await BackfillEnvironmentSleepSettingsAsync(connection, transaction, cancellationToken);
        if (addServerIdentity)
            await AddServerIdentityAsync(connection, transaction, reference, target, cancellationToken);
        if (!(await ColumnsAsync(connection, transaction, "apps", cancellationToken))
            .Contains("deletion_next_attempt_at", StringComparer.Ordinal))
        {
            await RebuildAsync(connection, transaction, reference, target, "apps",
                new Dictionary<string, string> { ["deletion_next_attempt_at"] = "NULL" }, [], cancellationToken);
            await RecreateIndexesAsync(connection, transaction, target, "apps", cancellationToken);
        }
    }

    internal static async Task<bool> AddImagePublicationTransportAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SqliteConnection reference,
        IReadOnlyList<SchemaObject> target,
        CancellationToken cancellationToken,
        bool recreateIndexes = true)
    {
        const string table = "image_publications";
        const string column = "transport";
        var sourceColumns = await ColumnsAsync(connection, transaction, table, cancellationToken);
        var targetColumns = await ColumnsAsync(reference, null, table, cancellationToken);
        var sourceHasTransport = sourceColumns.Contains(column, StringComparer.Ordinal);
        var targetHasTransport = targetColumns.Contains(column, StringComparer.Ordinal);
        if (sourceHasTransport && !targetHasTransport)
            throw new InvalidOperationException(
                "SQLite image publication transport is newer than this API; refusing to downgrade existing data.");
        if (!targetHasTransport || sourceHasTransport)
            return false;
        if (sourceColumns.Count == 0)
            return false;

        await RebuildAsync(
            connection,
            transaction,
            reference,
            target,
            table,
            new Dictionary<string, string> { [column] = "'direct'" },
            [],
            cancellationToken);
        if (recreateIndexes)
            await RecreateIndexesAsync(connection, transaction, target, table, cancellationToken);
        return true;
    }

    internal static async Task AddImagePublicationRelayTablesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<SchemaObject> target,
        CancellationToken cancellationToken)
    {
        var relayTables = new[] { "image_publication_relay_plans", "image_publication_relay_blobs" };
        var actual = await ReadSchemaAsync(connection, transaction, cancellationToken);
        foreach (var tableName in relayTables)
        {
            if (actual.Any(entry => entry.Type == "table" && entry.Name == tableName))
            {
                continue;
            }

            var table = target.SingleOrDefault(entry => entry.Type == "table" && entry.Name == tableName)
                ?? throw new InvalidOperationException(
                    $"SQLite target schema is missing relay table {tableName}.");
            await ExecuteAsync(connection, transaction, table.Sql!, cancellationToken);
            actual.Add(table);
        }

        foreach (var index in target.Where(entry =>
            entry.Type == "index" && relayTables.Contains(entry.TableName, StringComparer.Ordinal)))
        {
            if (actual.Any(entry => entry.Type == "index" && entry.Name == index.Name))
            {
                continue;
            }
            await ExecuteAsync(connection, transaction, index.Sql!, cancellationToken);
            actual.Add(index);
        }
    }

    internal static async Task AddRetryAndRetainedAddressRecoveryAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        await EnsureForeignKeysAsync(connection, transaction, cancellationToken);
        var sourceAddressColumns = await ColumnsAsync(connection, transaction, "environment_retained_addresses", cancellationToken);
        var targetAddressColumns = await ColumnsAsync(reference, null, "environment_retained_addresses", cancellationToken);
        var retainedAddressAdditions = new Dictionary<string, string>();
        foreach (var column in new[] { "allocation_intent_id", "last_error_code", "last_error_message" })
        {
            var sourceHasColumn = sourceAddressColumns.Contains(column, StringComparer.Ordinal);
            var targetHasColumn = targetAddressColumns.Contains(column, StringComparer.Ordinal);
            if (sourceHasColumn && !targetHasColumn)
                throw new InvalidOperationException(
                    $"SQLite schema includes retained-address column {column} newer than this API; refusing to downgrade existing data.");
            if (targetHasColumn && !sourceHasColumn)
                retainedAddressAdditions[column] = "NULL";
        }
        if (retainedAddressAdditions.Count > 0)
        {
            await RebuildAsync(connection, transaction, reference, target, "environment_retained_addresses",
                retainedAddressAdditions, [], cancellationToken);
            await RecreateIndexesAsync(connection, transaction, target, "environment_retained_addresses", cancellationToken);
        }

        var sourceAppColumns = await ColumnsAsync(connection, transaction, "apps", cancellationToken);
        var targetAppColumns = await ColumnsAsync(reference, null, "apps", cancellationToken);
        var hasSourceRetry = sourceAppColumns.Contains("deletion_next_attempt_at", StringComparer.Ordinal);
        var hasTargetRetry = targetAppColumns.Contains("deletion_next_attempt_at", StringComparer.Ordinal);
        if (hasSourceRetry && !hasTargetRetry)
            throw new InvalidOperationException("SQLite schema includes app deletion retry scheduling newer than this API; refusing to downgrade existing data.");
        if (hasTargetRetry && !hasSourceRetry)
        {
            await RebuildAsync(connection, transaction, reference, target, "apps",
                new Dictionary<string, string> { ["deletion_next_attempt_at"] = "NULL" }, [], cancellationToken);
            await RecreateIndexesAsync(connection, transaction, target, "apps", cancellationToken);
        }

        await AddServerIdentityAsync(connection, transaction, reference, target, cancellationToken);
        var sourceOperationColumns = await ColumnsAsync(connection, transaction, "environment_power_operations", cancellationToken);
        var targetOperationColumns = await ColumnsAsync(reference, null, "environment_power_operations", cancellationToken);
        var operationAdditions = new Dictionary<string, string>();
        foreach (var column in new[]
                 {
                     "restore_dispatch_state",
                     "restore_dispatched_at",
                     "restore_provider_server_id",
                     "restore_reconcile_after",
                     "next_attempt_at"
                 })
        {
            var sourceHasColumn = sourceOperationColumns.Contains(column, StringComparer.Ordinal);
            var targetHasColumn = targetOperationColumns.Contains(column, StringComparer.Ordinal);
            if (sourceHasColumn && !targetHasColumn)
                throw new InvalidOperationException(
                    $"SQLite schema includes restore-operation column {column} newer than this API; refusing to downgrade existing data.");
            if (targetHasColumn && !sourceHasColumn)
                operationAdditions[column] = "NULL";
        }
        if (operationAdditions.Count > 0)
        {
            await RebuildAsync(connection, transaction, reference, target, "environment_power_operations",
                operationAdditions, [], cancellationToken);
            await RecreateIndexesAsync(connection, transaction, target, "environment_power_operations", cancellationToken);
        }
    }

    // Adds the provider identity columns introduced for legacy Minicloud server adoption.
    private static async Task AddServerIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        var sourceColumns = await ColumnsAsync(connection, transaction, "server_instances", cancellationToken);
        var targetColumns = await ColumnsAsync(reference, null, "server_instances", cancellationToken);
        var additions = new Dictionary<string, string>();
        foreach (var column in new[] { "provider_identity_status", "provider_identity_checked_at" })
        {
            var sourceHasColumn = sourceColumns.Contains(column, StringComparer.Ordinal);
            var targetHasColumn = targetColumns.Contains(column, StringComparer.Ordinal);
            if (sourceHasColumn && !targetHasColumn)
                throw new InvalidOperationException(
                    $"SQLite schema includes server column {column} newer than this API; refusing to downgrade existing data.");
            if (targetHasColumn && !sourceHasColumn)
                additions[column] = "NULL";
        }
        if (additions.Count == 0)
            return;
        await RebuildAsync(connection, transaction, reference, target, "server_instances", additions, [], cancellationToken);
        await RecreateIndexesAsync(connection, transaction, target, "server_instances", cancellationToken);
    }

    private static async Task RecreateIndexesAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<SchemaObject> target, string table, CancellationToken cancellationToken)
    {
        foreach (var index in target.Where(entry => entry.Type == "index" &&
                     entry.Sql!.Contains($"ON \"{table}\"", StringComparison.Ordinal)))
            await ExecuteAsync(connection, transaction, index.Sql!, cancellationToken);
    }

    internal static async Task AddRetainedAddressRecoveryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SqliteConnection reference,
        IReadOnlyList<SchemaObject> target,
        CancellationToken cancellationToken)
    {
        await EnsureForeignKeysAsync(connection, transaction, cancellationToken);
        const string table = "environment_retained_addresses";
        await RebuildAsync(connection, transaction, reference, target, table,
            new Dictionary<string, string>
            {
                ["allocation_intent_id"] = "NULL",
                ["last_error_code"] = "NULL",
                ["last_error_message"] = "NULL"
            }, [], cancellationToken);
        foreach (var index in target.Where(entry => entry.Type == "index" && entry.TableName == table))
            await ExecuteAsync(connection, transaction, index.Sql!, cancellationToken);
    }

    private static Task BackfillEnvironmentSleepSettingsAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction, """
            INSERT INTO environment_sleep_settings (environment_id, revision, state_changed_at)
            SELECT id, 0, updated_at FROM apps;
            """, cancellationToken);

    internal static async Task<bool> ValidateHistoryAsync(
        SqliteConnection connection, SqliteTransaction transaction, IEnumerable<string> migrations, CancellationToken cancellationToken)
    {
        var known = migrations.ToArray();
        var applied = new List<string>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            applied.Add(reader.GetString(0));
        if (!applied.SequenceEqual(known.Take(applied.Count)))
            throw new InvalidOperationException("SQLite migration history is unknown or incomplete; refusing to change existing data.");
        return applied.Count != 0;
    }

    internal static async Task UpgradeAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> source, IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        await EnsureForeignKeysAsync(connection, transaction, cancellationToken);
        var imagePublicationTransportAdded = await AddImagePublicationTransportAsync(
            connection, transaction, reference, target, cancellationToken, recreateIndexes: false);
        var changed = new[] { "users", "apps", "deployments", "server_instances" };
        foreach (var entry in source.Where(entry => entry.Type == "table" && !changed.Contains(entry.Name)))
            if (!target.Contains(entry) &&
                !(imagePublicationTransportAdded && entry.Name == "image_publications"))
                throw new InvalidOperationException("SQLite upgrade requires an explicit conversion for a changed table; changes rolled back.");

        foreach (var table in target.Where(entry => entry.Type == "table" && !source.Any(old => old.Name == entry.Name)))
        {
            await ExecuteAsync(connection, transaction, table.Sql!, cancellationToken);
            await CopySeedAsync(reference, connection, transaction, table.Name, cancellationToken);
        }

        await BackfillNumbersAsync(connection, transaction, cancellationToken);
        await RebuildAsync(connection, transaction, reference, target, "users",
            new Dictionary<string, string> { ["kratos_identity_id"] = "NULL", ["keep_signed_in"] = "0" },
            ["firebase_uid"], cancellationToken);
        await RebuildAsync(connection, transaction, reference, target, "apps",
            new Dictionary<string, string>
            {
                ["ssh_access_mode"] = "'none'",
                ["ssh_provider_account_id"] = "NULL",
                ["ssh_key_id"] = "NULL",
                ["ssh_key_name"] = "NULL",
                ["ssh_public_key"] = "NULL",
                ["ssh_fingerprint"] = "NULL",
                ["ssh_key_type"] = "NULL",
                ["ssh_registration_state"] = "'not_registered'",
                ["ssh_revision"] = "0",
                ["ssh_selected_by"] = "NULL",
                ["ssh_selected_at"] = "NULL",
                ["deletion_next_attempt_at"] = "NULL"
            }, [], cancellationToken);
        await RebuildAsync(connection, transaction, reference, target, "deployments",
            new Dictionary<string, string>
            {
                ["ssh_selection_revision"] = "NULL",
                ["ssh_selection_mode"] = "NULL",
                ["ssh_key_id"] = "NULL",
                ["ssh_key_name"] = "NULL",
                ["ssh_public_key"] = "NULL",
                ["ssh_fingerprint"] = "NULL",
                ["ssh_key_type"] = "NULL",
                ["ssh_provider_account_id"] = "NULL",
                ["ssh_credential_generation"] = "NULL",
                ["ssh_selecting_actor"] = "NULL",
                ["ssh_provider_references_json"] = "NULL",
                ["ssh_registration_state"] = "NULL",
                ["ssh_snapshot_taken_at"] = "NULL",
                ["last_successful_service_set_json"] = "NULL",
                ["number"] = """(SELECT number FROM "__sqlite_upgrade_numbers" WHERE id = deployments.id)"""
            }, [], cancellationToken);
        await RebuildAsync(connection, transaction, reference, target, "server_instances",
            new Dictionary<string, string>
            {
                ["host_key_fingerprint"] = "NULL",
                ["host_key_verified_at"] = "NULL",
                ["host_key_enrollment_secret"] = "NULL",
                ["provider_identity_status"] = "NULL",
                ["provider_identity_checked_at"] = "NULL"
            }, [], cancellationToken);
        await ExecuteAsync(connection, transaction, """DROP TABLE "__sqlite_upgrade_numbers";""", cancellationToken);
        await BackfillEnvironmentSleepSettingsAsync(connection, transaction, cancellationToken);

        foreach (var index in target.Where(entry => entry.Type == "index"))
        {
            // Rebuilt tables lost their indexes; unchanged tables retain their exact source indexes.
            if (!source.Contains(index) || changed.Any(table => index.Sql!.Contains($"ON \"{table}\"", StringComparison.Ordinal)) ||
                (imagePublicationTransportAdded && index.TableName == "image_publications"))
                await ExecuteAsync(connection, transaction, index.Sql!, cancellationToken);
        }
    }

    internal static async Task AddDeploymentWorkloadAsync(SqliteConnection connection, SqliteTransaction transaction,
        SqliteConnection reference, IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        const string table = "deployment_services";
        await RebuildAsync(connection, transaction, reference, target, table,
            new Dictionary<string, string> { ["workload"] = "NULL" }, [], cancellationToken);
        foreach (var index in target.Where(x => x.Type == "index" && x.TableName == table))
            await ExecuteAsync(connection, transaction, index.Sql!, cancellationToken);
    }

    internal static async Task AddImageRetentionAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> target, CancellationToken cancellationToken)
    {
        const string column = "last_successful_service_set_json";
        if ((await ColumnsAsync(connection, transaction, "deployments", cancellationToken)).Contains(column, StringComparer.Ordinal))
            return;

        await RebuildAsync(connection, transaction, reference, target, "deployments",
            new Dictionary<string, string> { [column] = "NULL" }, [], cancellationToken);
        await RecreateIndexesAsync(connection, transaction, target, "deployments", cancellationToken);
    }

    private static async Task RebuildAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteConnection reference,
        IReadOnlyList<SchemaObject> target, string table, IReadOnlyDictionary<string, string> added,
        string[] removed, CancellationToken cancellationToken)
    {
        var oldColumns = await ColumnsAsync(connection, transaction, table, cancellationToken);
        var columns = await ColumnsAsync(reference, null, table, cancellationToken);
        if (!oldColumns.Except(removed).Concat(added.Keys).ToHashSet(StringComparer.Ordinal).SetEquals(columns) ||
            removed.Any(column => !oldColumns.Contains(column)) || added.Keys.Any(oldColumns.Contains))
            throw new InvalidOperationException("SQLite upgrade column conversion is incomplete; changes rolled back.");

        var temporary = $"__sqlite_upgrade_{table}";
        var create = target.Single(entry => entry.Type == "table" && entry.Name == table).Sql!;
        await ExecuteAsync(connection, transaction,
            create.Replace($"CREATE TABLE \"{table}\"", $"CREATE TABLE \"{temporary}\"", StringComparison.Ordinal), cancellationToken);
        var names = string.Join(", ", columns.Select(Quote));
        var values = string.Join(", ", columns.Select(column => added.TryGetValue(column, out var expression) ? expression : Quote(column)));
        await ExecuteAsync(connection, transaction,
            $"INSERT INTO {Quote(temporary)} ({names}) SELECT {values} FROM {Quote(table)};", cancellationToken);
        await ExecuteAsync(connection, transaction,
            $"DROP TABLE {Quote(table)}; ALTER TABLE {Quote(temporary)} RENAME TO {Quote(table)};", cancellationToken);
    }

    private static async Task<List<string>> ColumnsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({Quote(table)})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static async Task CopySeedAsync(
        SqliteConnection reference, SqliteConnection connection, SqliteTransaction transaction,
        string table, CancellationToken cancellationToken)
    {
        await using var read = reference.CreateCommand();
        read.CommandText = $"SELECT * FROM {Quote(table)}";
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            var names = Enumerable.Range(0, reader.FieldCount).Select(i => Quote(reader.GetName(i)));
            var parameters = Enumerable.Range(0, reader.FieldCount).Select(i => $"$p{i}");
            insert.CommandText = $"INSERT INTO {Quote(table)} ({string.Join(", ", names)}) VALUES ({string.Join(", ", parameters)})";
            for (var i = 0; i < reader.FieldCount; i++)
                insert.Parameters.AddWithValue($"$p{i}", reader.GetValue(i));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task BackfillNumbersAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var deployments = new List<(string Id, string Organization, DateTimeOffset Created)>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id, organization_id, created_at FROM deployments";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var created))
                    throw new InvalidOperationException("SQLite deployment has an invalid creation timestamp; changes rolled back.");
                deployments.Add((reader.GetString(0), reader.GetString(1), created));
            }
        }
        await ExecuteAsync(connection, transaction,
            """CREATE TABLE "__sqlite_upgrade_numbers" (id TEXT PRIMARY KEY, number TEXT NOT NULL);""", cancellationToken);
        foreach (var group in deployments.GroupBy(row => (row.Organization, DateOnly.FromDateTime(row.Created.UtcDateTime))))
        {
            long number = 0;
            // Preserve full timestamp precision and PostgreSQL's UTF-8/C opaque-ID tie ordering.
            foreach (var row in group.OrderBy(row => row.Created.UtcTicks)
                         .ThenBy(row => Convert.ToHexString(Encoding.UTF8.GetBytes(row.Id)), StringComparer.Ordinal))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """INSERT INTO "__sqlite_upgrade_numbers" (id, number) VALUES ($id, $number)""";
                command.Parameters.AddWithValue("$id", row.Id);
                command.Parameters.AddWithValue("$number", group.Key.Item2.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                    + "." + (++number).ToString(CultureInfo.InvariantCulture));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var counter = connection.CreateCommand();
            counter.Transaction = transaction;
            counter.CommandText = "INSERT INTO deployment_number_counters (organization_id, utc_date, last_value) VALUES ($org, $date, $value)";
            counter.Parameters.AddWithValue("$org", group.Key.Organization);
            counter.Parameters.AddWithValue("$date", group.Key.Item2.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            counter.Parameters.AddWithValue("$value", number);
            await counter.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
