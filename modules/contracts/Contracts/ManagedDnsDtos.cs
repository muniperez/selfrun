namespace Selfrun.Common.Contracts;

public sealed record ManagedDnsStatusResponse(
    bool Configured,
    string Provider,
    string? ZoneId,
    string? ZoneName,
    string Source,
    string? ValidationStatus,
    DateTimeOffset? LastValidatedAt,
    long? Revision,
    string? OwnerOrganizationId = null);

public sealed record SetManagedDnsRequest(string ZoneId, string ApiToken, long? Revision);

public static class ManagedDnsSources
{
    public const string Stored = "stored";
    public const string LegacyConfiguration = "legacy_configuration";
    public const string None = "none";
}
