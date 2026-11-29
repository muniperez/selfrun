using System.Text.Json;
using System.Text.Json.Nodes;

namespace Selfrun.Common.Registry;

public sealed record ImageBuildTargetSnapshotLineage(
    int Version,
    string ServerInstanceId,
    string ProviderServerId,
    string SnapshotSourceServerInstanceId,
    string SnapshotSourceProviderServerId,
    string ProviderAccountId,
    string Provider,
    string Region,
    string? Sku,
    string Platform,
    DateTimeOffset PlatformObservedAt,
    string? RestoredServerInstanceId = null,
    string? RestoredProviderServerId = null);

public static class ImageBuildTargetSnapshotLineageJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static ImageBuildTargetSnapshotLineage? Read(string placementJson)
    {
        using var document = JsonDocument.Parse(placementJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("buildTarget", out var lineage) ||
            lineage.ValueKind != JsonValueKind.Object)
            return null;
        return JsonSerializer.Deserialize<ImageBuildTargetSnapshotLineage>(lineage.GetRawText(), Options);
    }

    public static string SetRestoredServer(string placementJson, string serverInstanceId, string providerServerId)
    {
        var placement = JsonNode.Parse(placementJson)?.AsObject()
            ?? throw new InvalidDataException("Snapshot placement metadata is empty.");
        if (placement["buildTarget"] is JsonObject lineage)
        {
            lineage["restoredServerInstanceId"] = serverInstanceId;
            lineage["restoredProviderServerId"] = providerServerId;
        }
        return placement.ToJsonString(Options);
    }
}
