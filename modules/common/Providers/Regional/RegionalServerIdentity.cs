using System.Security.Cryptography;
using System.Text;

namespace Selfrun.Common.Providers.Regional;

public static class RegionalServerIdentity
{
    public static string NameFor(string organizationId, string appId, string targetId) =>
        "selfrun-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{organizationId}/{appId}/{targetId}")))[..32];
}
