// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Text.RegularExpressions;
using Selfrun.Cli.Api;
using Selfrun.Cli.Config;

namespace Selfrun.Cli.Commands;

public sealed partial class CliApplication
{
    private const string PlacementRevisionOption = "--placement-revision";

    private static long? ParsePlacementRevision(string[] args)
    {
        var count = args.Count(arg => arg == PlacementRevisionOption || arg.StartsWith(PlacementRevisionOption + "=", StringComparison.Ordinal));
        if (count == 0) return null;

        if (count != 1 || !long.TryParse(GetOption(args, PlacementRevisionOption), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision <= 0)
            throw InvalidRegionalDeploy("Specify --placement-revision once with a positive integer.");

        return revision;
    }

    private static void ValidateRegionalDeployConfig(SelfrunConfig config, string? databaseOverride)
    {
        if (config.Plan is not null || ResolveDeploymentDatabase(databaseOverride, config) != "none")
            throw InvalidRegionalDeploy("A regional deployment requires database: none and no single-server plan in selfrun.yml.");
        if (!config.Services.Values.Any(service => service.Public == true))
            throw InvalidRegionalDeploy("A regional deployment needs at least one public HTTP service.");

        foreach (var (name, service) in config.Services)
        {
            var field = $"services.{name}";
            if (service.Workload != "stateless_http")
                throw InvalidRegionalDeploy($"{field}.workload: declare stateless_http on every regional service.");
            if (service.SourcePath is not null || service.Dockerfile is not null || service.BuildEnv is { Count: > 0 } ||
                service.AssetMounts is { Count: > 0 } || service.Storage is { Count: > 0 })
                throw InvalidRegionalDeploy($"{field}: regional deployment does not support source builds, local artifacts, asset mounts, or writable storage.");
            if (service.Image is null || !RegionalPinnedImage().IsMatch(service.Image))
                throw InvalidRegionalDeploy($"{field}.image: use a registry image reference pinned with @sha256:<64 lowercase hex digits>.");
        }
    }

    private async Task VerifyRegionalPlacementRevisionAsync(string environmentId, long expected, CancellationToken ct)
    {
        PlacementConfiguration placements;
        try
        {
            placements = await _apiClient.GetPlacementsAsync(environmentId, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            throw InvalidRegionalDeploy("The API does not support regional placement lookup. No deployment was submitted.");
        }

        if (placements.Placements.Count == 0 || placements.Revision != expected)
            throw InvalidRegionalDeploy("The pinned revision does not match configured placements. Review `selfrun environments regions <name>` and explicitly pin a revision before retrying. No deployment was submitted.");

        _console.WriteLine($"Regional placement revision: {expected}. The server must allow admission; this does not enable regional deployment or traffic routing.");
    }

    private static CliCommandException InvalidRegionalDeploy(string message) => new(CliExitCodes.ValidationError, message);

    [GeneratedRegex(@"\A(?:(?:[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?@sha256:[0-9a-f]{64}\z", RegexOptions.NonBacktracking)]
    private static partial Regex RegionalPinnedImage();
}
