using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Selfrun.Common.Data;

public static class SqliteDatabaseInitializer
{
    public static async Task InitializeAsync(SelfrunDbContext db, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlite() || db.Database.GetDbConnection() is not SqliteConnection connection)
            throw new InvalidOperationException("SQLite initialization requires a SQLite database.");

        // PostgreSQL migrations cannot be replayed on SQLite. Recognized SQLite source
        // schemas instead have a bounded, transactional forward conversion.
        var script = db.Database.GenerateCreateScript();
        await using var reference = new SqliteConnection("Data Source=:memory:");
        await reference.OpenAsync(cancellationToken);
        await ExecuteAsync(reference, null, script, cancellationToken);
        var baseSchema = await ReadSchemaAsync(reference, null, cancellationToken);
        await SqliteHistoricalUpgrade.AddPerformanceIndexesAsync(reference, null, cancellationToken);
        var expected = await ReadSchemaAsync(reference, null, cancellationToken);
        var deploymentsBeforeImageRetention = await ReadDeploymentsBeforeImageRetentionAsync(
            baseSchema.Single(entry => entry.Type == "table" && entry.Name == "deployments").Sql!, cancellationToken);
        var beforeEnvironmentPower = await ReadBeforeEnvironmentPowerSchemaAsync(script, cancellationToken);
        var beforeServerIdentity = await ReadBeforeServerIdentitySchemaAsync(script, cancellationToken);
        await ExecuteAsync(reference, null, db.GetService<IHistoryRepository>().GetCreateScript(), cancellationToken);
        var historySchema = (await ReadSchemaAsync(reference, null, cancellationToken))
            .Single(entry => entry.Name == "__EFMigrationsHistory");

        await db.Database.OpenConnectionAsync(cancellationToken);
        bool? foreignKeys = null;
        try
        {
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys";
            foreignKeys = Convert.ToInt64(await pragma.ExecuteScalarAsync(cancellationToken)) != 0;
            // Rebuilding the changed tables must not cascade-delete their children.
            await ExecuteAsync(connection, null, "PRAGMA foreign_keys = OFF;", cancellationToken);
            // Reserve the writer before inspecting state so concurrent initializers cannot
            // both observe an empty database. DDL and seed inserts commit together.
            await using var transaction = connection.BeginTransaction(deferred: false);
            var actual = await ReadSchemaAsync(connection, transaction, cancellationToken);
            var history = actual.SingleOrDefault(entry => entry.Name == "__EFMigrationsHistory");
            var hasAppliedMigrations = false;
            if (history is not null)
            {
                if (history != historySchema)
                    throw new InvalidOperationException("SQLite migration history schema is unrecognized; refusing to change existing data.");
                hasAppliedMigrations = await SqliteHistoricalUpgrade.ValidateHistoryAsync(
                    connection, transaction, db.Database.GetMigrations(), cancellationToken);
                actual.Remove(history);
            }
            var releasedRuntime = SqliteHistoricalUpgrade.IsReleasedRuntimeSchema(actual);
            var workspace = actual.Where(SqliteHistoricalUpgrade.IsReleasedWorkspaceObject).ToList();
            if (workspace.Count > 0)
            {
                if (!SqliteHistoricalUpgrade.IsReleasedWorkspaceSchema(workspace))
                    throw new InvalidOperationException("SQLite workspace schema is unrecognized; refusing to change existing data.");
                await SqliteHistoricalUpgrade.EnsureWorkspacesRetiredAsync(connection, transaction, cancellationToken);
                actual.RemoveAll(SqliteHistoricalUpgrade.IsReleasedWorkspaceObject);
            }
            var fullExpected = expected;
            var addWorkload = actual.Any(IsDeploymentServiceTable) &&
                !await HasColumnAsync(connection, "deployment_services", "workload", cancellationToken, transaction);
            if (addWorkload)
            {
                await using var previous = new SqliteConnection("Data Source=:memory:");
                await previous.OpenAsync(cancellationToken);
                await ExecuteAsync(previous, null, fullExpected.Single(IsDeploymentServiceTable).Sql!, cancellationToken);
                await ExecuteAsync(previous, null, """ALTER TABLE "deployment_services" DROP COLUMN "workload";""", cancellationToken);
                var previousServiceTable = (await ReadSchemaAsync(previous, null, cancellationToken)).Single(IsDeploymentServiceTable);
                List<SchemaObject> BeforeWorkload(List<SchemaObject> schema) =>
                    schema.Select(entry => IsDeploymentServiceTable(entry) ? previousServiceTable : entry).ToList();
                expected = BeforeWorkload(expected);
                baseSchema = BeforeWorkload(baseSchema);
                beforeEnvironmentPower = BeforeWorkload(beforeEnvironmentPower);
                beforeServerIdentity = BeforeWorkload(beforeServerIdentity);
            }
            // Additive tables are created after recognizing the schema they were added to.
            var addManagedDns = actual.Count > 0 && !actual.Any(IsManagedDnsObject);
            var addRegionalPlacement = actual.Count > 0 && !actual.Any(IsRegionalPlacementObject);
            var addRegionalRouting = actual.Count > 0 && !actual.Any(IsRegionalRoutingObject);
            var addImageRelaySettings = actual.Count > 0 && !actual.Any(IsImageRelaySettingsObject);
            bool IsMissingAdditiveObject(SchemaObject entry) =>
                (addManagedDns && IsManagedDnsObject(entry)) ||
                (addRegionalPlacement && IsRegionalPlacementObject(entry)) ||
                (addRegionalRouting && IsRegionalRoutingObject(entry)) ||
                (addImageRelaySettings && IsImageRelaySettingsObject(entry));
            if (addManagedDns || addRegionalPlacement || addRegionalRouting || addImageRelaySettings)
            {
                expected = expected.Where(entry => !IsMissingAdditiveObject(entry)).ToList();
                baseSchema = baseSchema.Where(entry => !IsMissingAdditiveObject(entry)).ToList();
                beforeEnvironmentPower = beforeEnvironmentPower.Where(entry => !IsMissingAdditiveObject(entry)).ToList();
                beforeServerIdentity = beforeServerIdentity.Where(entry => !IsMissingAdditiveObject(entry)).ToList();
            }
            // Schemas predating the image upload relay lack its tables and the publication transport column.
            // They are recognized without them; the shared finalization below adds both.
            var recognizedExpected = expected;
            var recognizedBase = baseSchema;
            var recognizedBeforeEnvironmentPower = beforeEnvironmentPower;
            var recognizedBeforeServerIdentity = beforeServerIdentity;
            if (IsBeforeImageRelay(actual))
            {
                var publications = beforeEnvironmentPower.Single(entry => entry.Type == "table" && entry.Name == ImagePublicationsTable);
                List<SchemaObject> WithoutImageRelay(IEnumerable<SchemaObject> schema) => schema
                    .Where(entry => !IsImageRelayObject(entry))
                    .Select(entry => entry.Type == "table" && entry.Name == ImagePublicationsTable ? publications : entry)
                    .ToList();
                recognizedExpected = WithoutImageRelay(expected);
                recognizedBase = WithoutImageRelay(baseSchema);
                recognizedBeforeEnvironmentPower = WithoutImageRelay(beforeEnvironmentPower);
                recognizedBeforeServerIdentity = WithoutImageRelay(beforeServerIdentity);
            }
            if (actual.Count == 0)
            {
                if (hasAppliedMigrations || workspace.Count > 0)
                    throw new InvalidOperationException("SQLite migration history or workspace tables have no matching schema; refusing to change existing data.");
                await ExecuteAsync(connection, transaction, script, cancellationToken);
            }
            else if (!actual.SequenceEqual(recognizedExpected) && !actual.SequenceEqual(recognizedBase))
            {
                bool MatchesBeforeImageRetention(IEnumerable<SchemaObject> schema) =>
                    actual.SequenceEqual(schema.Select(entry => entry.Type == "table" && entry.Name == "deployments"
                        ? deploymentsBeforeImageRetention : entry));

                if (releasedRuntime)
                    await SqliteHistoricalUpgrade.UpgradeReleasedAsync(
                        connection, transaction, reference, baseSchema, cancellationToken);
                else if (MatchesBeforeImageRetention(recognizedBase.Where(entry => !SqliteHistoricalUpgrade.IsEnvironmentPowerTable(entry.TableName))) ||
                    actual.SequenceEqual(recognizedBase.Where(entry => !SqliteHistoricalUpgrade.IsEnvironmentPowerTable(entry.TableName))) ||
                    actual.SequenceEqual(recognizedBeforeEnvironmentPower) || MatchesBeforeImageRetention(recognizedBeforeEnvironmentPower))
                    await SqliteHistoricalUpgrade.AddEnvironmentPowerAsync(
                        connection, transaction, reference, baseSchema, cancellationToken);
                else if (SqliteHistoricalUpgrade.IsCoordinatorBaseRuntimeSchema(actual) ||
                         SqliteHistoricalUpgrade.IsPreRestoreRuntimeSchema(actual))
                    await SqliteHistoricalUpgrade.AddRetryAndRetainedAddressRecoveryAsync(
                        connection, transaction, reference, baseSchema, cancellationToken);
                else if (actual.SequenceEqual(recognizedBeforeServerIdentity) || MatchesBeforeImageRetention(recognizedBeforeServerIdentity))
                {
                    // Indexes are recreated after the rebuild together with the other upgrade paths.
                    await SqliteHistoricalUpgrade.DropPerformanceIndexesAsync(connection, transaction, cancellationToken);
                    await SqliteHistoricalUpgrade.AddRetryAndRetainedAddressRecoveryAsync(
                        connection, transaction, reference, baseSchema, cancellationToken);
                }
                else if (SqliteHistoricalUpgrade.IsSupported(actual))
                    await SqliteHistoricalUpgrade.UpgradeAsync(connection, transaction, reference, actual, baseSchema, cancellationToken);
                else if (MatchesBeforeImageRetention(recognizedExpected))
                    await SqliteHistoricalUpgrade.DropPerformanceIndexesAsync(connection, transaction, cancellationToken);
                else if (!MatchesBeforeImageRetention(recognizedBase))
                    throw new InvalidOperationException(
                        "SQLite schema is not a recognized upgrade prerequisite or the current EF-created schema; " +
                        "refusing to upgrade or rebuild existing data. Supported prerequisites: the SQLite schema " +
                        "immediately before environment power persistence; exact runtime schemas from coordinator bases " +
                        "85f1932, 14bee235, and f78e4bc and the tagged workspace-bearing release; and the Selfrun SQLite " +
                        "schema based on source feb8073; and the schemas immediately before legacy server adoption and managed image retention.");

                await SqliteHistoricalUpgrade.AddImageRetentionAsync(connection, transaction, reference, baseSchema, cancellationToken);
            }

            if (!actual.SequenceEqual(expected))
            {
                await SqliteHistoricalUpgrade.AddImagePublicationTransportAsync(
                    connection, transaction, reference, baseSchema, cancellationToken);
                await SqliteHistoricalUpgrade.AddImagePublicationRelayTablesAsync(
                    connection, transaction, baseSchema, cancellationToken);
                // A schema recognized as current apart from the relay already has its performance indexes.
                var current = await ReadSchemaAsync(connection, transaction, cancellationToken);
                if (!expected.Except(baseSchema).All(current.Contains))
                    await SqliteHistoricalUpgrade.AddPerformanceIndexesAsync(connection, transaction, cancellationToken);
                var upgraded = await ReadSchemaAsync(connection, transaction, cancellationToken);
                upgraded.RemoveAll(entry => entry.Name == "__EFMigrationsHistory");
                upgraded.RemoveAll(SqliteHistoricalUpgrade.IsReleasedWorkspaceObject);
                if (!upgraded.SequenceEqual(expected))
                    throw new InvalidOperationException("SQLite upgrade did not produce the current schema; changes rolled back.");
            }

            if (addWorkload)
                await SqliteHistoricalUpgrade.AddDeploymentWorkloadAsync(connection, transaction, reference, fullExpected, cancellationToken);

            if (addManagedDns || addRegionalPlacement || addRegionalRouting || addImageRelaySettings || addWorkload)
            {
                foreach (var entry in fullExpected.Where(IsMissingAdditiveObject).OrderBy(entry => entry.Type != "table"))
                    await ExecuteAsync(connection, transaction, entry.Sql!, cancellationToken);
                var upgraded = await ReadSchemaAsync(connection, transaction, cancellationToken);
                upgraded.RemoveAll(entry => entry.Name == "__EFMigrationsHistory");
                upgraded.RemoveAll(SqliteHistoricalUpgrade.IsReleasedWorkspaceObject);
                if (!upgraded.SequenceEqual(fullExpected))
                    throw new InvalidOperationException("SQLite upgrade did not produce the current schema; changes rolled back.");
            }

            await EnsureForeignKeysAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            try
            {
                if (foreignKeys.HasValue)
                    await ExecuteAsync(connection, null, foreignKeys.Value ? "PRAGMA foreign_keys = ON;" : "PRAGMA foreign_keys = OFF;",
                        CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    internal static async Task ExecuteAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task EnsureForeignKeysAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("SQLite database contains invalid foreign keys; changes rolled back.");
    }

    private static async Task<List<SchemaObject>> ReadBeforeEnvironmentPowerSchemaAsync(
        string currentSchemaScript, CancellationToken cancellationToken)
    {
        await using var previous = new SqliteConnection("Data Source=:memory:");
        await previous.OpenAsync(cancellationToken);
        await ExecuteAsync(previous, null, currentSchemaScript, cancellationToken);
        await ExecuteAsync(previous, null, """
            DROP TABLE environment_power_operations;
            DROP TABLE environment_retained_addresses;
            DROP TABLE environment_sleep_settings;
            DROP TABLE environment_snapshots;
            """, cancellationToken);
        if (await HasColumnAsync(previous, "image_publications", "transport", cancellationToken))
            await ExecuteAsync(previous, null, """ALTER TABLE "image_publications" DROP COLUMN "transport";""", cancellationToken);
        if (await HasColumnAsync(previous, "apps", "deletion_next_attempt_at", cancellationToken))
            await ExecuteAsync(previous, null, """ALTER TABLE "apps" DROP COLUMN "deletion_next_attempt_at";""", cancellationToken);
        await DropServerIdentityColumnsAsync(previous, cancellationToken);
        return await ReadSchemaAsync(previous, null, cancellationToken);
    }

    private static async Task<SchemaObject> ReadDeploymentsBeforeImageRetentionAsync(
        string currentDeploymentsSql, CancellationToken cancellationToken)
    {
        await using var previous = new SqliteConnection("Data Source=:memory:");
        await previous.OpenAsync(cancellationToken);
        await ExecuteAsync(previous, null, currentDeploymentsSql, cancellationToken);
        await ExecuteAsync(previous, null, """ALTER TABLE "deployments" DROP COLUMN "last_successful_service_set_json";""", cancellationToken);
        return (await ReadSchemaAsync(previous, null, cancellationToken))
            .Single(entry => entry.Type == "table" && entry.Name == "deployments");
    }

    // The schema immediately before legacy server adoption and power-operation backoff.
    private static async Task<List<SchemaObject>> ReadBeforeServerIdentitySchemaAsync(
        string currentSchemaScript, CancellationToken cancellationToken)
    {
        await using var previous = new SqliteConnection("Data Source=:memory:");
        await previous.OpenAsync(cancellationToken);
        await ExecuteAsync(previous, null, currentSchemaScript, cancellationToken);
        await SqliteHistoricalUpgrade.AddPerformanceIndexesAsync(previous, null, cancellationToken);
        await DropServerIdentityColumnsAsync(previous, cancellationToken);
        if (await HasColumnAsync(previous, "environment_power_operations", "next_attempt_at", cancellationToken))
            await ExecuteAsync(previous, null,
                """ALTER TABLE "environment_power_operations" DROP COLUMN "next_attempt_at";""", cancellationToken);
        return await ReadSchemaAsync(previous, null, cancellationToken);
    }

    private static async Task DropServerIdentityColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        foreach (var column in new[] { "provider_identity_status", "provider_identity_checked_at" })
            if (await HasColumnAsync(connection, "server_instances", column, cancellationToken))
                await ExecuteAsync(connection, null,
                    $"""ALTER TABLE "server_instances" DROP COLUMN "{column}";""", cancellationToken);
    }

    private static async Task<bool> HasColumnAsync(
        SqliteConnection connection, string table, string column, CancellationToken cancellationToken, SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(table)})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (reader.GetString(1) == column)
                return true;
        return false;
    }

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    internal static async Task<List<SchemaObject>> ReadSchemaAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT type, name, sql, tbl_name FROM sqlite_schema
            WHERE name NOT GLOB 'sqlite_*'
            ORDER BY type, name
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var schema = new List<SchemaObject>();
        while (await reader.ReadAsync(cancellationToken))
            schema.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
        return schema;
    }

    private static bool IsManagedDnsObject(SchemaObject entry) => entry.TableName == "managed_dns_credentials";

    private static bool IsImageRelaySettingsObject(SchemaObject entry) => entry.TableName == "image_relay_settings";

    private const string ImagePublicationsTable = "image_publications";

    private static bool IsImageRelayObject(SchemaObject entry) =>
        entry.TableName is "image_publication_relay_plans" or "image_publication_relay_blobs";

    private static bool IsBeforeImageRelay(IReadOnlyList<SchemaObject> schema) =>
        !schema.Any(IsImageRelayObject) &&
        schema.SingleOrDefault(entry => entry.Type == "table" && entry.Name == ImagePublicationsTable) is { Sql: { } sql } &&
        !sql.Contains("\"transport\"", StringComparison.Ordinal);
    private static bool IsDeploymentServiceTable(SchemaObject entry) =>
        entry.Type == "table" && entry.Name == "deployment_services";

    private static bool IsRegionalPlacementObject(SchemaObject entry) => entry.TableName is
        "environment_placement_configurations" or "environment_placements" or "environment_targets" or "deployment_targets";

    private static bool IsRegionalRoutingObject(SchemaObject entry) => entry.TableName == "regional_hostname_routes";

    internal sealed record SchemaObject(string Type, string Name, string? Sql, string TableName);
}
