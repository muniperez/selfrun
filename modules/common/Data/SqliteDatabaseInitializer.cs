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
        var expected = await ReadSchemaAsync(reference, null, cancellationToken);
        var recoveryPrerequisite = await ReadRecoveryPrerequisiteAsync(script, cancellationToken);
        var beforeEnvironmentPower = await ReadBeforeEnvironmentPowerSchemaAsync(script, cancellationToken);
        var beforeRetry = await ReadSchemaWithoutColumnsAsync(script,
            [("apps", "deletion_next_attempt_at")], cancellationToken);
        var beforeRetryAndRecovery = await ReadSchemaWithoutColumnsAsync(script,
            [
                ("apps", "deletion_next_attempt_at"),
                ("environment_retained_addresses", "allocation_intent_id"),
                ("environment_retained_addresses", "last_error_code"),
                ("environment_retained_addresses", "last_error_message")
            ], cancellationToken);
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
            if (actual.Count == 0)
            {
                if (hasAppliedMigrations || workspace.Count > 0)
                    throw new InvalidOperationException("SQLite migration history or workspace tables have no matching schema; refusing to change existing data.");
                await ExecuteAsync(connection, transaction, script, cancellationToken);
            }
            else if (!actual.SequenceEqual(expected))
            {
                if (releasedRuntime)
                    await SqliteHistoricalUpgrade.UpgradeReleasedAsync(
                        connection, transaction, reference, expected, cancellationToken);
                else if (actual.SequenceEqual(expected.Where(entry => !SqliteHistoricalUpgrade.IsEnvironmentPowerTable(entry.TableName))) ||
                    actual.SequenceEqual(beforeEnvironmentPower))
                    await SqliteHistoricalUpgrade.AddEnvironmentPowerAsync(
                        connection, transaction, reference, expected, cancellationToken);
                else if (SqliteHistoricalUpgrade.IsCoordinatorBaseRuntimeSchema(actual) ||
                         SqliteHistoricalUpgrade.IsPreRestoreRuntimeSchema(actual) ||
                         actual.SequenceEqual(beforeRetryAndRecovery) || actual.SequenceEqual(beforeRetry) ||
                         actual.SequenceEqual(recoveryPrerequisite))
                    await SqliteHistoricalUpgrade.AddRetryAndRetainedAddressRecoveryAsync(
                        connection, transaction, reference, expected, cancellationToken);
                else if (SqliteHistoricalUpgrade.IsSupported(actual))
                    await SqliteHistoricalUpgrade.UpgradeAsync(connection, transaction, reference, actual, expected, cancellationToken);
                else
                    throw new InvalidOperationException(
                        "SQLite schema is not a recognized upgrade prerequisite or the current EF-created schema; " +
                        "refusing to upgrade or rebuild existing data. Supported prerequisites: the SQLite schema " +
                        "immediately before environment power persistence, the SQLite runtime schema immediately before " +
                        "AppDeletionRetryScheduling (including before retained-address recovery metadata), the exact SQLite " +
                        "runtime schemas from the tagged workspace-bearing release, coordinator base 85f1932 and the " +
                        "integrated deletion/recovery predecessors, and the Selfrun SQLite schema based on source feb8073.");

                var upgraded = await ReadSchemaAsync(connection, transaction, cancellationToken);
                upgraded.RemoveAll(entry => entry.Name == "__EFMigrationsHistory");
                upgraded.RemoveAll(SqliteHistoricalUpgrade.IsReleasedWorkspaceObject);
                if (!upgraded.SequenceEqual(expected))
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
        if (await HasColumnAsync(previous, "apps", "deletion_next_attempt_at", cancellationToken))
            await ExecuteAsync(previous, null, """ALTER TABLE "apps" DROP COLUMN "deletion_next_attempt_at";""", cancellationToken);
        return await ReadSchemaAsync(previous, null, cancellationToken);
    }

    private static async Task<List<SchemaObject>> ReadSchemaWithoutColumnsAsync(
        string currentSchemaScript, IReadOnlyList<(string Table, string Column)> removedColumns,
        CancellationToken cancellationToken)
    {
        await using var previous = new SqliteConnection("Data Source=:memory:");
        await previous.OpenAsync(cancellationToken);
        await ExecuteAsync(previous, null, currentSchemaScript, cancellationToken);
        foreach (var (table, column) in removedColumns)
        {
            if (await HasColumnAsync(previous, table, column, cancellationToken))
                await ExecuteAsync(previous, null,
                    $"ALTER TABLE {QuoteIdentifier(table)} DROP COLUMN {QuoteIdentifier(column)};", cancellationToken);
        }
        return await ReadSchemaAsync(previous, null, cancellationToken);
    }

    private static async Task<bool> HasColumnAsync(
        SqliteConnection connection, string table, string column, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(table)})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (reader.GetString(1) == column)
                return true;
        return false;
    }

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static async Task<List<SchemaObject>> ReadSchemaAsync(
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

    private static async Task<List<SchemaObject>> ReadRecoveryPrerequisiteAsync(
        string currentSchemaScript, CancellationToken cancellationToken)
    {
        await using var previous = new SqliteConnection("Data Source=:memory:");
        await previous.OpenAsync(cancellationToken);
        await ExecuteAsync(previous, null, currentSchemaScript, cancellationToken);
        await ExecuteAsync(previous, null, """
            ALTER TABLE environment_retained_addresses DROP COLUMN allocation_intent_id;
            ALTER TABLE environment_retained_addresses DROP COLUMN last_error_code;
            ALTER TABLE environment_retained_addresses DROP COLUMN last_error_message;
            """, cancellationToken);
        return await ReadSchemaAsync(previous, null, cancellationToken);
    }

    internal sealed record SchemaObject(string Type, string Name, string? Sql, string TableName);
}
