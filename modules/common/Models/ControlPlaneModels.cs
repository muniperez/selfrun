using System.ComponentModel.DataAnnotations;

namespace Selfrun.Common.Models;

public sealed class User
{
    [Key]
    public string Id { get; set; } = default!;
    public string? KratosIdentityId { get; set; }
    public string Email { get; set; } = default!;
    public string? DisplayName { get; set; }
    /// <summary>Latest explicit "Keep me signed in" choice; the sign-in form's default for this user.</summary>
    public bool KeepSignedIn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<OrganizationMember> Memberships { get; set; } = [];
}

public sealed class BrowserSession
{
    [Key]
    public string Id { get; set; } = default!;
    public string UserId { get; set; } = default!;
    public User User { get; set; } = default!;
    public string KratosIdentityId { get; set; } = default!;
    public string KratosSessionId { get; set; } = default!;
    public string TokenHash { get; set; } = default!;
    public string CsrfTokenHash { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset IdleExpiresAt { get; set; }
    /// <summary>Start of the current idle window: sign-in or the latest accepted renewal.</summary>
    public DateTimeOffset RenewedAt { get; set; }
    /// <summary>Remembered ("Keep me signed in") session: persistent cookie and remembered policy durations.</summary>
    public bool Persistent { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class BootstrapRecord
{
    [Key]
    public string InstallationId { get; set; } = default!;
    public string OperationId { get; set; } = default!;
    public string State { get; set; } = default!;
    public string? SetupTokenHash { get; set; }
    public DateTimeOffset? SetupTokenExpiresAt { get; set; }
    public string? KratosIdentityId { get; set; }
    public string? UserId { get; set; }
    public string? OrganizationId { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class Organization
{
    [Key]
    public string Id { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string Slug { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<OrganizationMember> Members { get; set; } = [];
    public List<SelfrunApplication> Applications { get; set; } = [];
    public List<SelfrunApp> Apps { get; set; } = [];
    public List<ApiKey> ApiKeys { get; set; } = [];
}

public sealed class OrganizationMember
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string UserId { get; set; } = default!;
    public User User { get; set; } = default!;
    public OrganizationRole Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class EnvironmentKinds
{
    public const string Persistent = "persistent";
    public const string Preview = "preview";
    public const string Internal = "internal";
}

public sealed class SelfrunApplication
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string Slug { get; set; } = default!;
    public string NormalizedSlug { get; set; } = default!;
    public string? DefaultEnvironmentId { get; set; }
    public string? LegacyRootAppId { get; set; }
    public string? DeletionStatus { get; set; }
    public string? DeletionError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<SelfrunApp> Environments { get; set; } = [];
}

public sealed class SelfrunApp
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string? ApplicationId { get; set; }
    public SelfrunApplication? Application { get; set; }
    public string Name { get; set; } = default!;
    public string Slug { get; set; } = default!;
    public string? ParentAppId { get; set; }
    public SelfrunApp? ParentApp { get; set; }
    public string? BranchName { get; set; }
    public string? EnvironmentName { get; set; }
    public string? NormalizedEnvironmentName { get; set; }
    public string EnvironmentKind { get; set; } = EnvironmentKinds.Persistent;
    public string? RuntimeParentSlug { get; set; }
    public string? SourceBranch { get; set; }
    public string? SourceEnvironmentId { get; set; }
    public string SshAccessMode { get; set; } = "none";
    public string? SshProviderAccountId { get; set; }
    public string? SshKeyId { get; set; }
    public string? SshKeyName { get; set; }
    public string? SshPublicKey { get; set; }
    public string? SshFingerprint { get; set; }
    public string? SshKeyType { get; set; }
    public string SshRegistrationState { get; set; } = "not_registered";
    public long SshRevision { get; set; }
    public string? SshSelectedBy { get; set; }
    public DateTimeOffset? SshSelectedAt { get; set; }
    // Root app ID + case-folded name enforces uniqueness across root and child environments.
    public string? EnvironmentKey { get; set; }
    public string? DeletionStatus { get; set; }
    public string? DeletionError { get; set; }
    public DateTimeOffset? DeletionNextAttemptAt { get; set; }
    public AppPlan Plan { get; set; }
    public string? PlanId { get; set; }
    public ProviderPlan? SelectedPlan { get; set; }
    public DatabaseMode Database { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<Deployment> Deployments { get; set; } = [];
    public List<Domain> Domains { get; set; } = [];
    public List<AppSecret> Secrets { get; set; } = [];
    public List<AppServiceSecretServiceDefinition> ServiceSecretServices { get; set; } = [];
    public List<AppServiceSecret> ServiceSecrets { get; set; } = [];
    public List<DeploymentArtifact> DeploymentArtifacts { get; set; } = [];
    public List<SelfrunApp> Branches { get; set; } = [];
}

public sealed class AppSecret
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string EncryptedValue { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppServiceSecret
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string ServiceName { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string StoreProvider { get; set; } = default!;
    public string StorePath { get; set; } = default!;
    public string? StoreVersion { get; set; }
    public string Status { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class AppServiceSecretServiceDefinition
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string ServiceName { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ApiKey
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string KeyPrefix { get; set; } = default!;
    public string KeyHash { get; set; } = default!;
    public string ScopesJson { get; set; } = default!;
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class CliLoginSession
{
    [Key]
    public string Id { get; set; } = default!;
    public string? OrganizationId { get; set; }
    public Organization? Organization { get; set; }
    public string? ApprovedByUserId { get; set; }
    public User? ApprovedByUser { get; set; }
    public string Status { get; set; } = default!;
    public string ScopesJson { get; set; } = default!;
    public string? ApiKeyId { get; set; }
    public ApiKey? ApiKey { get; set; }
    public string? RawApiKeyToken { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? ExchangedAt { get; set; }
}

public sealed class Deployment
{
    public string? PlanId { get; set; }
    public long? PlanRevision { get; set; }
    public string? ProviderAccountId { get; set; }
    public string? ProviderType { get; set; }
    public string? ProviderRegion { get; set; }
    public string? ProviderSku { get; set; }
    public string? ProviderImage { get; set; }
    public string? ProviderBuildPlatform { get; set; }
    public bool ProviderCreationAttempted { get; set; }
    public long? SshSelectionRevision { get; set; }
    public string? SshSelectionMode { get; set; }
    public string? SshKeyId { get; set; }
    public string? SshKeyName { get; set; }
    public string? SshPublicKey { get; set; }
    public string? SshFingerprint { get; set; }
    public string? SshKeyType { get; set; }
    public string? SshProviderAccountId { get; set; }
    public string? SshCredentialGeneration { get; set; }
    public string? SshSelectingActor { get; set; }
    public string? SshProviderReferencesJson { get; set; }
    public string? SshRegistrationState { get; set; }
    public DateTimeOffset? SshSnapshotTakenAt { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public string? CancellationRequestedBy { get; set; }
    public string? RequestedServiceNamesJson { get; set; }
    public string? AssetReleaseId { get; set; }
    public AssetRelease? AssetRelease { get; set; }
    [Key]
    public string Id { get; set; } = default!;
    /// <summary>Customer-facing <c>yyyyMMdd.N</c> label, unique per organization and allocated on first insert.</summary>
    public string Number { get; set; } = string.Empty;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public DatabaseMode Database { get; set; }
    public DeploymentStatus Status { get; set; }
    public string? Domain { get; set; }
    public string? WebsiteUrl { get; set; }
    public string? GithubRunId { get; set; }
    public string? GithubRunUrl { get; set; }
    public string? CommitSha { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public string? WorkerId { get; set; }
    public string? OwnershipToken { get; set; }
    public DateTimeOffset? OwnershipAcquiredAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? LastSuccessfulServiceSetJson { get; set; }
    public List<DeploymentService> Services { get; set; } = [];
    public List<DeploymentEvent> Events { get; set; } = [];
    public List<DeploymentLog> Logs { get; set; } = [];
}

/// <summary>Durable per-organization UTC-day counter. Rows survive deployment deletion so numbers are never reused.</summary>
public sealed class DeploymentNumberCounter
{
    public string OrganizationId { get; set; } = default!;
    public DateOnly UtcDate { get; set; }
    public long LastValue { get; set; }
}

public sealed class DeploymentService
{
    public string? Workload { get; set; }
    public string? ImagePublicationId { get; set; }
    public ImagePublication? ImagePublication { get; set; }
    public string? ImageDigest { get; set; }
    public string? ImagePlatform { get; set; }
    public string? AssetMountsJson { get; set; }
    public string? StorageJson { get; set; }
    [Key]
    public string Id { get; set; } = default!;
    public string DeploymentId { get; set; } = default!;
    public Deployment Deployment { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string Image { get; set; } = default!;
    public string? ArtifactId { get; set; }
    public DeploymentArtifact? Artifact { get; set; }
    public int Port { get; set; }
    public bool Public { get; set; }
    public string Path { get; set; } = default!;
    public string HealthPath { get; set; } = default!;
    public string? EnvJson { get; set; }
    public string? SecretEnvJson { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class DeploymentEvent
{
    [Key]
    public string Id { get; set; } = default!;
    public string DeploymentId { get; set; } = default!;
    public Deployment Deployment { get; set; } = default!;
    public EventLevel Level { get; set; }
    public string Message { get; set; } = default!;
    public string? MetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DeploymentLog
{
    [Key]
    public string Id { get; set; } = default!;
    public string DeploymentId { get; set; } = default!;
    public Deployment Deployment { get; set; } = default!;
    public string Source { get; set; } = default!;
    public string Content { get; set; } = default!;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DeploymentArtifact
{
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string ServiceName { get; set; } = default!;
    public string FileName { get; set; } = default!;
    public string ContentType { get; set; } = default!;
    public long? ExpectedSizeBytes { get; set; }
    public string? ExpectedSha256 { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string ManifestJson { get; set; } = default!;
    public string StoragePath { get; set; } = default!;
    public DeploymentArtifactStatus Status { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UploadedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ServerInstance
{
    public const string RetiredStatus = "retired";

    public string? ProviderAccountId { get; set; }
    public string? PlanId { get; set; }
    public string? Sku { get; set; }
    public string? Image { get; set; }
    public string? BuildPlatform { get; set; }
    public DateTimeOffset? BuildPlatformObservedAt { get; set; }
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string Provider { get; set; } = default!;
    public string? ProviderServerId { get; set; }
    public string? IpAddress { get; set; }
    public string Region { get; set; } = default!;
    public string Status { get; set; } = default!;
    public string BootstrapStatus { get; set; } = default!;
    // OpenSSH "SHA256:<base64>" fingerprint verified through first-boot enrollment.
    public string? HostKeyFingerprint { get; set; }
    public DateTimeOffset? HostKeyVerifiedAt { get; set; }
    // Encrypted one-time enrollment secret; kept only until the host key is verified.
    public string? HostKeyEnrollmentSecret { get; set; }
    // Result of the sleep worker's provider identity check; null until the first sleep checks it.
    public string? ProviderIdentityStatus { get; set; }
    public DateTimeOffset? ProviderIdentityCheckedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class ServerProviderIdentityStatuses
{
    public const string Verified = "verified";
    public const string Mismatch = "mismatch";
    public const string AdoptionUnsupported = "adoption_unsupported";
    // The registered server carries Minicloud's provider identity, so Minicloud provisioned it with its
    // runtime layout (SSH user, app directories, Compose projects). Selfrun has no in-place layout
    // migration, so the environment must be reprovisioned; saving a sleep policy does not clear this.
    public const string MinicloudRuntime = "minicloud_runtime";

    public static bool BlocksSleep(string? status) => status is Mismatch or AdoptionUnsupported or MinicloudRuntime;
}

public sealed class Domain
{
    public string? CustomDomainRegistrationId { get; set; }
    [Key]
    public string Id { get; set; } = default!;
    public string OrganizationId { get; set; } = default!;
    public Organization Organization { get; set; } = default!;
    public string AppId { get; set; } = default!;
    public SelfrunApp App { get; set; } = default!;
    public string ServiceName { get; set; } = default!;
    public string Hostname { get; set; } = default!;
    public string Kind { get; set; } = default!;
    public string PathPrefix { get; set; } = "/";
    public string? VerificationToken { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? TargetIp { get; set; }
    public string DnsStatus { get; set; } = default!;
    public string ApplyStatus { get; set; } = default!;
    public string SslStatus { get; set; } = default!;
    public string Status { get; set; } = default!;
    public bool IsPrimary { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset? LastAppliedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum OrganizationRole
{
    Owner,
    Admin,
    Developer,
    Viewer
}

public enum AppPlan
{
    P0,
    P0H0,
    P0V0,
    P0V1,
    P0V2,
    P0D0,
    P0D1,
    P0D2
}

public enum DatabaseMode
{
    Sqlite,
    Postgres,
    None
}

public enum DeploymentStatus
{
    Queued,
    Dispatching,
    Provisioning,
    Deploying,
    Verifying,
    Succeeded,
    Failed,
    Canceled,
    WaitingForBuild
}

public enum DeploymentArtifactStatus
{
    Created,
    Uploading,
    Ready,
    Expired,
    Deleted,
    Failed
}

public enum EventLevel
{
    Info,
    Warning,
    Error
}
