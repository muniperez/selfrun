using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Common.Data;

namespace Selfrun.Worker.Ssh;

/// <summary>Supplies the host-key pins stored on server registrations.</summary>
public interface ISshHostKeyPinSource
{
    /// <summary>Validates the selected registration and returns its pinned fingerprint, if any.</summary>
    Task<string?> GetPinnedFingerprintAsync(SshTarget target, CancellationToken cancellationToken);

    /// <summary>
    /// Pins <paramref name="fingerprint"/> on the registration when its current pin is still
    /// <paramref name="replacing"/> (<c>null</c> for trust on first use) and returns the resulting pin.
    /// A concurrent change to a different key fails closed.
    /// </summary>
    Task<string> PinAsync(SshTarget target, string fingerprint, string? replacing, CancellationToken cancellationToken);
}

public sealed class ServerHostKeyPinSource(IServiceScopeFactory scopeFactory) : ISshHostKeyPinSource
{
    public async Task<string?> GetPinnedFingerprintAsync(SshTarget target, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        return (await LoadRegistrationAsync(db, target, cancellationToken)).HostKeyFingerprint;
    }

    public async Task<string> PinAsync(SshTarget target, string fingerprint, string? replacing, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var record = await LoadRegistrationAsync(db, target with { ExpectedFingerprint = replacing }, cancellationToken);
        if (record.HostKeyFingerprint is null && record.HostKeyEnrollmentSecret is not null && record.BootstrapStatus != "ready")
        {
            // A snapshot restore proves and rotates its key before the server is used.
            throw new SshHostKeyTrustException(SshHostKeyTrustException.UntrustedFailureCode,
                $"Selected server {target.ServerInstanceId} is still restoring its SSH host key; refusing SSH.");
        }

        var now = DateTimeOffset.UtcNow;
        var updated = await db.ServerInstances
            .Where(s => s.Id == record.Id && s.HostKeyFingerprint == replacing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.HostKeyFingerprint, fingerprint)
                .SetProperty(s => s.HostKeyVerifiedAt, now)
                .SetProperty(s => s.HostKeyEnrollmentSecret, (string?)null)
                .SetProperty(s => s.UpdatedAt, now), cancellationToken);
        if (updated == 1)
        {
            return fingerprint;
        }

        var current = await db.ServerInstances.AsNoTracking()
            .Where(s => s.Id == record.Id).Select(s => s.HostKeyFingerprint).SingleAsync(cancellationToken);
        if (current == fingerprint)
        {
            return fingerprint;
        }
        throw new SshHostKeyTrustException(SshHostKeyTrustException.MismatchFailureCode,
            $"Selected server {target.ServerInstanceId}'s SSH host-key pin changed while it was being trusted; refusing SSH.");
    }

    private static async Task<Selfrun.Common.Models.ServerInstance> LoadRegistrationAsync(
        SelfrunDbContext db, SshTarget target, CancellationToken cancellationToken)
    {
        var record = await db.ServerInstances.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == target.ServerInstanceId, cancellationToken);
        if (record is null || string.IsNullOrWhiteSpace(target.Host) ||
            record.IpAddress != target.Host || record.Status != "active" ||
            await db.ServerInstances.AsNoTracking().AnyAsync(s =>
                s.Id != record.Id && s.Status == "active" && s.IpAddress == target.Host, cancellationToken))
        {
            throw new SshHostKeyTrustException(SshHostKeyTrustException.UntrustedFailureCode,
                $"Selected server {target.ServerInstanceId} is missing, inactive, no longer holds {target.Host}, or shares it with another active server; refusing SSH.");
        }

        if (target.ExpectedFingerprint is not null && target.ExpectedFingerprint != record.HostKeyFingerprint)
        {
            throw new SshHostKeyTrustException(SshHostKeyTrustException.UntrustedFailureCode,
                $"Selected server {target.ServerInstanceId}'s pinned SSH host key changed during the operation; refusing SSH.");
        }
        return record;
    }
}

public static class SshHostPins
{
    public static IReadOnlySet<string> Read(string path, string host)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return File.ReadLines(path)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length == 2 && fields[0].Equals(host, StringComparison.OrdinalIgnoreCase) &&
                fields[1].StartsWith("SHA256:", StringComparison.Ordinal) && fields[1].Length > "SHA256:".Length)
            .Select(fields => fields[1])
            .ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>An SSH connection was refused because the server's host key is not trusted.</summary>
public sealed class SshHostKeyTrustException(string failureCode, string message) : InvalidOperationException(message)
{
    public const string UntrustedFailureCode = "ssh_host_key_untrusted";
    public const string MismatchFailureCode = "ssh_host_key_mismatch";

    public string FailureCode { get; } = failureCode;
}
