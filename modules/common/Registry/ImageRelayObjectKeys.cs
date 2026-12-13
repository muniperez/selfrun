using System.Text.RegularExpressions;

namespace Selfrun.Common.Registry;

public static partial class ImageRelayObjectKeys
{
    public static string PublicationPrefix(
        string prefix,
        string organizationId,
        string appId,
        string publicationId
    )
    {
        if (
            prefix.StartsWith('/')
            || prefix.Contains('\\')
            || prefix.Any(char.IsControl)
            || prefix.Split('/').Any(segment => segment == "..")
        )
        {
            throw new ArgumentException("Relay prefix must be bucket-relative.", nameof(prefix));
        }

        var root = prefix.TrimEnd('/');
        if (root.Length != 0)
        {
            root += "/";
        }
        return $"{root}{Segment(organizationId)}/{Segment(appId)}/{Segment(publicationId)}/";
    }

    public static string BlobKey(
        string prefix,
        string organizationId,
        string appId,
        string publicationId,
        string digest
    )
    {
        if (!DigestPattern().IsMatch(digest))
        {
            throw new ArgumentException("Relay blob digest must be SHA-256.", nameof(digest));
        }

        return PublicationPrefix(prefix, organizationId, appId, publicationId)
            + "sha256/"
            + digest["sha256:".Length..];
    }

    private static string Segment(string value)
    {
        if (
            string.IsNullOrWhiteSpace(value)
            || value is "." or ".."
            || !SegmentPattern().IsMatch(value)
        )
        {
            throw new ArgumentException("Relay object identity contains an invalid path segment.");
        }

        return value;
    }

    [GeneratedRegex("\\A[a-zA-Z0-9._-]+\\z", RegexOptions.NonBacktracking)]
    private static partial Regex SegmentPattern();

    [GeneratedRegex("\\Asha256:[a-f0-9]{64}\\z", RegexOptions.NonBacktracking)]
    private static partial Regex DigestPattern();
}
