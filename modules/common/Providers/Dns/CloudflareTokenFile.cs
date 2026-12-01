using System.Text;
using System.Text.RegularExpressions;

namespace Selfrun.Common.Providers.Dns;

internal static class CloudflareTokenFile
{
    public static void Configure(CloudflareOptions options)
    {
        if (string.IsNullOrEmpty(options.ApiTokenFile))
            return;

        try
        {
            if (!Regex.IsMatch(options.ZoneId, @"\A[a-fA-F0-9]{32}\z")
                || !Path.IsPathFullyQualified(options.ApiTokenFile))
                throw new InvalidOperationException();

            using var stream = File.OpenRead(options.ApiTokenFile);
            if (stream.Length > 258)
                throw new InvalidOperationException();

            using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false);
            var token = reader.ReadToEnd().TrimEnd('\r', '\n');
            if (!Regex.IsMatch(token, @"\A[A-Za-z0-9_-]{1,256}\z"))
                throw new InvalidOperationException();

            options.ApiToken = token;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                     or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "Invalid Cloudflare token file configuration; check zone, file access and single-line token.");
        }
    }
}
