using System.Security.Cryptography;
using System.Text;

namespace Selfrun.Common.Services;

// For generated 256-bit secrets only; never use this for passwords.
public static class RandomTokenHash
{
    private const string FastPrefix = "sha256v1$";
    private const int DigestBytes = 32;

    public static string Hash(string token) =>
        FastPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool Verify(string token, string storedHash)
    {
        if (storedHash.StartsWith(FastPrefix, StringComparison.Ordinal))
        {
            Span<byte> expected = stackalloc byte[DigestBytes];
            var hex = storedHash.AsSpan(FastPrefix.Length);
            return hex.Length == DigestBytes * 2 &&
                Convert.FromHexString(hex, expected, out _, out _) == System.Buffers.OperationStatus.Done &&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)), expected);
        }

        var parts = storedHash.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2_sha256" ||
            !int.TryParse(parts[1], out var iterations) || iterations is < 1 or > 1_000_000)
        {
            return false;
        }

        Span<byte> legacyDigest = stackalloc byte[DigestBytes];
        if (!Convert.TryFromBase64String(parts[3], legacyDigest, out var length) || length != DigestBytes)
        {
            return false;
        }

        Span<byte> salt = stackalloc byte[16];
        if (!Convert.TryFromBase64String(parts[2], salt, out length) || length != salt.Length)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(token), salt, iterations, HashAlgorithmName.SHA256, DigestBytes);
        return CryptographicOperations.FixedTimeEquals(actual, legacyDigest);
    }
}
