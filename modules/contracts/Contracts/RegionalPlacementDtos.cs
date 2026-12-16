namespace Selfrun.Common.Contracts;

public sealed record SetEnvironmentPlacementsRequest(long? Revision, IReadOnlyList<EnvironmentPlacementRequest> Placements);

public sealed record EnvironmentPlacementRequest(string Name, string PlanId, long PlanRevision, int DesiredCount);

public sealed record EnvironmentPlacementsResponse(long Revision, IReadOnlyList<EnvironmentPlacementResponse> Placements);

public sealed record EnvironmentPlacementResponse(
    string Id, string Name, string PlanId, long PlanRevision, int DesiredCount, string ProviderAccountId,
    string ProviderType, string Region, string Sku, string? Image, string BuildPlatform);

public sealed record DeploymentTargetResponse(
    string TargetId, string PlacementId, string PlacementName, long PlacementRevision, int Ordinal,
    string PlanId, long PlanRevision, string ProviderAccountId, string ProviderType, string Region, string Sku,
    string? Image, string BuildPlatform, string Status, string? FailureCode, DateTimeOffset UpdatedAt,
    string? ServerInstanceId, string? ServingDeploymentId, string Health);
