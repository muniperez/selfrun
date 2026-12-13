using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;

namespace Selfrun.Common.Services;

public sealed record DeploymentHistoryPage(IReadOnlyList<DeploymentResponse> Deployments, string? NextCursor);

public sealed record DeploymentHistoryKey(string Id, DateTimeOffset CreatedAt)
{
    public string Encode() =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{CreatedAt.UtcTicks}:{Id}")));

    public static bool TryDecode(string? token, out DeploymentHistoryKey? key)
    {
        key = null;
        if (token is null) return true;
        if (token.Length is 0 or > 512) return false;
        try
        {
            var value = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
            var separator = value.IndexOf(':');
            if (separator <= 0 || !long.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
                ticks > DateTimeOffset.MaxValue.UtcTicks)
                return false;

            var id = value[(separator + 1)..];
            if (id.Length == 0 || id.Any(char.IsControl)) return false;
            key = new(id, new DateTimeOffset(ticks, TimeSpan.Zero));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public sealed class DeploymentHistoryReader(SelfrunDbContext db)
{
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 200;

    // SQLite's date functions round fractional seconds. Apply the offset to the
    // whole second and add the stored fraction as ticks, including pre-epoch values.
    private const string SqliteCreatedTicks = """
        (unixepoch(substr(d.created_at, 1, 19) || substr(d.created_at, -6)) * 10000000 +
            CASE WHEN substr(d.created_at, 20, 1) = '.' THEN
                CAST(substr(substr(d.created_at, 21, length(d.created_at) - 26) || '0000000', 1, 7) AS INTEGER)
            ELSE 0 END)
        """;

    public async Task<DeploymentHistoryPage> ReadAsync(
        string organizationId, string? appId, string? applicationId, int limit, DeploymentHistoryKey? before,
        string consoleBaseUrl, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxPageSize);
        var sqlite = db.Database.IsSqlite();
        var created = sqlite ? SqliteCreatedTicks : "d.created_at";
        var id = sqlite ? "d.id COLLATE BINARY" : "d.id COLLATE \"C\"";
        List<object> parameters = [organizationId, limit + 1];
        var scope = "";
        if (!string.IsNullOrWhiteSpace(appId))
        {
            scope = " AND d.app_id = {2}";
            parameters.Add(appId);
        }
        else if (!string.IsNullOrWhiteSpace(applicationId))
        {
            scope = " AND d.app_id IN (SELECT a.id FROM apps a WHERE a.application_id = {2} AND a.organization_id = d.organization_id)";
            parameters.Add(applicationId);
        }

        var cursor = "";
        if (before is not null)
        {
            cursor = $" AND ({created}, {id}) < ({{{parameters.Count}}}, {{{parameters.Count + 1}}})";
            parameters.Add(sqlite ? (before.CreatedAt - DateTimeOffset.UnixEpoch).Ticks : before.CreatedAt.ToUniversalTime());
            parameters.Add(before.Id);
        }

        // Only SQL fragments owned by this reader are interpolated. The IDs,
        // timestamp and limit are database parameters.
        var sql = $$"""
            SELECT d.id AS "Id", d.created_at AS "CreatedAt" FROM deployments d
            WHERE d.organization_id = {0}{{scope}}{{cursor}}
            ORDER BY {{created}} DESC, {{id}} DESC LIMIT {1}
            """;
        var keys = await db.Database.SqlQueryRaw<DeploymentHistoryKey>(sql, parameters.ToArray()).ToListAsync(ct);
        var next = keys.Count > limit ? keys[limit - 1].Encode() : null;
        var ids = keys.Take(limit).Select(x => x.Id).ToArray();
        if (ids.Length == 0) return new([], null);

        var deployments = await db.Deployments.AsNoTracking().AsSplitQuery()
            .Where(x => x.OrganizationId == organizationId && ids.Contains(x.Id))
            .Include(x => x.App).ThenInclude(x => x.Domains)
            .Include(x => x.Services)
            .Include(x => x.Events.Where(e => e.Message == DeploymentLifecycleService.ManuallyQueuedMessage))
            .ToDictionaryAsync(x => x.Id, ct);

        return new(ids.Where(deployments.ContainsKey).Select(id => deployments[id].ToResponse(consoleBaseUrl)).ToArray(), next);
    }
}
