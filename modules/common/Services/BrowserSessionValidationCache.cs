using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

/// <summary>Short-lived upstream validation results, keyed by the hash of the Selfrun cookie.</summary>
public sealed class BrowserSessionValidationCache(TimeProvider clock)
{
    private const int Capacity = 4096;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _revision;

    public bool TryGet(BrowserSession session, out long revision)
    {
        lock (_gate)
        {
            revision = _revision;
            if (!_entries.TryGetValue(session.TokenHash, out var entry))
                return false;

            if (entry.KratosSessionId == session.KratosSessionId && entry.KratosIdentityId == session.KratosIdentityId &&
                entry.UserId == session.UserId && IsFresh(entry.CheckedAt, entry.UpstreamExpiresAt))
                return true;

            _entries.Remove(session.TokenHash);
            return false;
        }
    }

    public void Store(BrowserSession session, long revision, long checkedAt, DateTimeOffset? upstreamExpiresAt)
    {
        lock (_gate)
        {
            // A revocation may have completed while the upstream check was in flight.
            if (revision != _revision || !IsFresh(checkedAt, upstreamExpiresAt))
                return;

            if (_entries.Count == Capacity && !_entries.ContainsKey(session.TokenHash))
                _entries.Remove(_entries.First().Key);

            _entries[session.TokenHash] = new(session.UserId, session.KratosSessionId, session.KratosIdentityId,
                checkedAt, upstreamExpiresAt);
        }
    }

    public void Evict(string tokenHash)
    {
        lock (_gate)
        {
            _revision++;
            _entries.Remove(tokenHash);
        }
    }

    public void EvictUser(string userId)
    {
        lock (_gate)
        {
            _revision++;
            foreach (var (tokenHash, entry) in _entries)
            {
                if (entry.UserId == userId)
                    _entries.Remove(tokenHash);
            }
        }
    }

    private bool IsFresh(long checkedAt, DateTimeOffset? upstreamExpiresAt) =>
        clock.GetElapsedTime(checkedAt) < Lifetime &&
        (upstreamExpiresAt is null || upstreamExpiresAt > clock.GetUtcNow());

    private sealed record Entry(string UserId, string KratosSessionId, string KratosIdentityId, long CheckedAt,
        DateTimeOffset? UpstreamExpiresAt);
}
