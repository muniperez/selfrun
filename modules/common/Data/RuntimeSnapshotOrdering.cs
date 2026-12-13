namespace Selfrun.Common.Data;

internal static class RuntimeSnapshotOrdering
{
    // Normalize whole seconds before comparing fractions: SQLite's datetime()
    // can round across a second boundary if given the fractional part.
    public const string SqliteObserved = """
        datetime(substr(observed_at, 1, 19) || substr(observed_at, -6)) DESC,
        CAST(substr(observed_at, 20, length(observed_at) - 25) AS REAL) DESC, id DESC
        """;

    public const string SqliteReceived = """
        datetime(substr(received_at, 1, 19) || substr(received_at, -6)) DESC,
        CAST(substr(received_at, 20, length(received_at) - 25) AS REAL) DESC, id DESC
        """;

    public const string PostgresObserved = "observed_at DESC, id DESC";
    public const string PostgresReceived = "received_at DESC, id DESC";
}
