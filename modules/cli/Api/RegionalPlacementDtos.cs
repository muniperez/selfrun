// SPDX-License-Identifier: MPL-2.0
namespace Selfrun.Cli.Api;

internal sealed record PlacementInput(string Name, string PlanId, long PlanRevision, int DesiredCount);
internal sealed record ReplacePlacements(long Revision, IReadOnlyList<PlacementInput> Placements);
internal sealed record PlacementConfiguration(long Revision, IReadOnlyList<PlacementSnapshot> Placements);
internal sealed record PlacementSnapshot(string Name, string PlanId, long PlanRevision, int DesiredCount,
    string ProviderAccountId, string ProviderType, string Region, string Sku, string? Image, string BuildPlatform);
internal sealed record ReleaseTarget(string TargetId, string PlacementId, string PlacementName, int Ordinal,
    string ProviderType, string Region, string Status, string? FailureCode, string? ServerInstanceId,
    string? ServingDeploymentId, string Health);
