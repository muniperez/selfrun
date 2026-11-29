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
    string? RestoredProviderServerId = null,
    ImageBuildTargetPendingRestore? PendingRestore = null);

public sealed record ImageBuildTargetPendingRestore(
    string WakeOperationId,
    string SnapshotId,
    string ServerInstanceId);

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
            lineage.Remove("pendingRestore");
            lineage["restoredServerInstanceId"] = serverInstanceId;
            lineage["restoredProviderServerId"] = providerServerId;
        }
        return placement.ToJsonString(Options);
    }

    public static string SetPendingRestore(
        string placementJson, string wakeOperationId, string snapshotId, string serverInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wakeOperationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverInstanceId);
        var placement = JsonNode.Parse(placementJson)?.AsObject()
            ?? throw new InvalidDataException("Snapshot placement metadata is empty.");
        var lineage = placement["buildTarget"] as JsonObject
            ?? throw new InvalidDataException("Snapshot build-target lineage is missing.");
        if (lineage["restoredServerInstanceId"] is not null ||
            lineage["restoredProviderServerId"] is not null)
            throw new InvalidDataException("A restored snapshot cannot be marked as a pending restore.");
        lineage["pendingRestore"] = JsonSerializer.SerializeToNode(
            new ImageBuildTargetPendingRestore(wakeOperationId, snapshotId, serverInstanceId), Options);
        return placement.ToJsonString(Options);
    }
}
