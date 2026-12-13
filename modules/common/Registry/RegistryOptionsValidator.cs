using Microsoft.Extensions.Options;

namespace Selfrun.Common.Registry;

public sealed class RegistryOptionsValidator : IValidateOptions<RegistryOptions>
{
    private const long MinimumMultipartPartSize = 5L * 1024 * 1024;
    private const long MaximumMultipartPartSize = 5L * 1024 * 1024 * 1024;
    private static readonly TimeSpan MaximumUrlLifetime = TimeSpan.FromHours(2);

    public ValidateOptionsResult Validate(string? name, RegistryOptions options)
    {
        var relay = options.Relay;
        if (relay is null || !relay.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        if (!options.Enabled)
        {
            failures.Add("Registry:Relay:Enabled requires Registry:Enabled.");
        }
        if (
            !Uri.TryCreate(relay.Endpoint, UriKind.Absolute, out var endpoint)
            || (
                endpoint.Scheme != Uri.UriSchemeHttps
                && !(
                    relay.AllowInsecureLoopback
                    && endpoint.Scheme == Uri.UriSchemeHttp
                    && endpoint.IsLoopback
                )
            )
            || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Query)
            || !string.IsNullOrEmpty(endpoint.Fragment)
        )
        {
            failures.Add(
                "Registry:Relay:Endpoint must be an HTTPS URL (HTTP is allowed only for an explicitly enabled loopback test endpoint)."
            );
        }
        if (string.IsNullOrWhiteSpace(relay.Region))
        {
            failures.Add("Registry:Relay:Region is required.");
        }
        if (string.IsNullOrWhiteSpace(relay.Bucket))
        {
            failures.Add("Registry:Relay:Bucket is required.");
        }
        if (
            string.IsNullOrWhiteSpace(relay.Prefix)
            || relay.Prefix.StartsWith('/')
            || relay.Prefix.Split('/').Any(segment => segment == "..")
            || relay.Prefix.Any(char.IsControl)
        )
        {
            failures.Add("Registry:Relay:Prefix must be a safe bucket-relative prefix.");
        }
        if (
            string.IsNullOrWhiteSpace(relay.AccessKeyIdFile)
            || !File.Exists(relay.AccessKeyIdFile)
            || string.IsNullOrWhiteSpace(relay.SecretAccessKeyFile)
            || !File.Exists(relay.SecretAccessKeyFile)
        )
        {
            failures.Add(
                "Registry:Relay credentials must be provided through existing secret files."
            );
        }
        if (relay.PartSizeBytes is < MinimumMultipartPartSize or > MaximumMultipartPartSize)
        {
            failures.Add("Registry:Relay:PartSizeBytes must be between 5 MiB and 5 GiB.");
        }
        if (relay.UrlLifetime <= TimeSpan.Zero || relay.UrlLifetime > MaximumUrlLifetime)
        {
            failures.Add("Registry:Relay:UrlLifetime must be positive and no longer than 2 hours.");
        }
        if (relay.ObjectMaxAge <= TimeSpan.Zero)
        {
            failures.Add("Registry:Relay:ObjectMaxAge must be positive.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
