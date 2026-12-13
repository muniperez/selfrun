using System.Security.Cryptography;
using System.Text;

namespace Selfrun.Common.Services;

public static class ManagedServerName
{
    public static string ForApp(string organizationSlug, string appSlug) =>
        Bound($"selfrun-{organizationSlug}-production-{appSlug}".ToLowerInvariant());

    // Minicloud-era servers used this unbounded name and refused names over 63 characters.
    public static string? LegacyMinicloudForApp(string organizationSlug, string appSlug)
    {
        var name = $"minicloud-{organizationSlug}-production-{appSlug}".ToLowerInvariant();
        return name.Length <= 63 ? name : null;
    }

    public static string ForHostname(string organizationSlug, string appSlug) =>
        Bound($"selfrun-{organizationSlug}-{appSlug}");

    private static string Bound(string canonicalName)
    {
        if (canonicalName.Length <= 63)
        {
            return canonicalName;
        }

        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalName)))[..20];
        return canonicalName[..42].TrimEnd('-') + "-" + suffix;
    }
}
