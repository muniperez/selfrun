namespace Selfrun.Common.Models;

public sealed class EnvironmentPlacementConfiguration
{
    public string AppId { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public long Revision { get; set; }
}

public sealed class EnvironmentPlacement
{
    public string Id { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string NormalizedName { get; set; } = default!;
    public int Position { get; set; }
    public int DesiredCount { get; set; }
    public bool Active { get; set; }
    public string PlanId { get; set; } = default!;
    public long PlanRevision { get; set; }
    public string ProviderAccountId { get; set; } = default!;
    public string ProviderType { get; set; } = default!;
    public string Region { get; set; } = default!;
    public string Sku { get; set; } = default!;
    public string? Image { get; set; }
    public string BuildPlatform { get; set; } = default!;
}

public sealed class EnvironmentTarget
{
    public string Id { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public string PlacementId { get; set; } = default!;
    public int Ordinal { get; set; }
    public bool Desired { get; set; }
    public string? ServerInstanceId { get; set; }
    public string? ServingDeploymentId { get; set; }
    public string Status { get; set; } = RegionalTargetStatuses.Pending;
    public string Health { get; set; } = RegionalTargetHealth.Unknown;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DeploymentTarget
{
    public string DeploymentId { get; set; } = default!;
    public string TargetId { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public string PlacementId { get; set; } = default!;
    public long PlacementRevision { get; set; }
    public string PlacementName { get; set; } = default!;
    public int PlacementPosition { get; set; }
    public int DesiredCount { get; set; }
    public int TargetOrdinal { get; set; }
    public string PlanId { get; set; } = default!;
    public long PlanRevision { get; set; }
    public string ProviderAccountId { get; set; } = default!;
    public string ProviderType { get; set; } = default!;
    public string Region { get; set; } = default!;
    public string Sku { get; set; } = default!;
    public string? Image { get; set; }
    public string BuildPlatform { get; set; } = default!;
    public string Status { get; set; } = RegionalTargetStatuses.Pending;
    public string? FailureCode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class RegionalTargetStatuses
{
    public const string Pending = "pending";
    public const string Provisioning = "provisioning";
    public const string Deploying = "deploying";
    public const string Verifying = "verifying";
    public const string Ready = "ready";
    public const string Draining = "draining";
    public const string Failed = "failed";
    public const string Retired = "retired";
}

public static class RegionalTargetHealth
{
    public const string Unknown = "unknown";
    public const string Healthy = "healthy";
    public const string Unhealthy = "unhealthy";
}
