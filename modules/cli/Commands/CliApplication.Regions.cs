// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Text.RegularExpressions;
using Selfrun.Cli.Api;
using Selfrun.Cli.Config;
using Selfrun.Common.Contracts;

namespace Selfrun.Cli.Commands;

public sealed partial class CliApplication
{
    private const string RegionsUsage = "selfrun environments regions <name> [--placement 'name=plan=count' ... | --clear] [--apply --confirm-cost [--confirm-removal]] [--config path]";

    private async Task<int> RunEnvironmentRegionsAsync(string[] args, CancellationToken ct)
    {
        var name = args.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('-'))
            throw InvalidRegions(RegionsUsage);

        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<(string Name, string Plan, int Count)>();
        var flags = new HashSet<string>(StringComparer.Ordinal);
        string? configPath = null;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--clear" or "--apply" or "--confirm-cost" or "--confirm-removal")
            {
                if (!flags.Add(arg)) throw InvalidRegions($"Duplicate option: {arg}.");
                continue;
            }
            if (arg is not ("--config" or "--placement") || ++i >= args.Length || args[i].StartsWith("--"))
                throw InvalidRegions(RegionsUsage);
            if (arg == "--config")
            {
                if (configPath is not null) throw InvalidRegions("Duplicate option: --config.");
                configPath = args[i];
                continue;
            }
            var parts = args[i].Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 3 || !Regex.IsMatch(parts[0], @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z") ||
                parts[1].Length == 0 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 16)
                throw InvalidRegions("Use --placement 'name=plan=count' with a placement name of 1–63 letters, digits or internal hyphens and a count of 1–16.");
            if (!labels.Add(parts[0])) throw InvalidRegions("Placement names must be unique, ignoring case.");
            rows.Add((parts[0], parts[1], count));
        }

        var apply = flags.Contains("--apply");
        var clear = flags.Contains("--clear");
        var editing = clear || rows.Count != 0;
        if ((clear && rows.Count != 0) || (apply && !editing) || (!apply && flags.Any(x => x.StartsWith("--confirm-", StringComparison.Ordinal))))
            throw InvalidRegions(RegionsUsage);
        if (rows.Count > 8 || rows.Sum(x => x.Count) > 32)
            throw InvalidRegions("Use at most 8 placements and 32 servers in total.");

        var config = SelfrunConfigLoader.Load(configPath ?? SelfrunConfigLoader.DefaultFileName);
        if (!config.IsValid || config.Config is null) { PrintDiagnostics(config.Diagnostics); return CliExitCodes.ValidationError; }
        var app = await GetApplicationContextAsync(config.Config.AppId!, ct);
        var environment = FindEnvironment(app, name);
        var saved = await _apiClient.GetPlacementsAsync(environment.Id, ct);
        _console.WriteLine($"Environment: {environment.Name} · Placement revision {saved.Revision}");
        if (!editing)
        {
            if (saved.Placements.Count == 0) _console.WriteLine("Single-server mode; no regional placements are configured.");
            foreach (var row in saved.Placements)
                WritePlacement(row.Name, row.DesiredCount, row.PlanId, row.PlanRevision, row.ProviderType, row.ProviderAccountId, row.Region, row.Sku, row.Image, row.BuildPlatform);
            if (saved.Placements.Count > 0) WriteRegionalLimits();
            return CliExitCodes.Success;
        }

        IReadOnlyList<ProviderPlanResponse> plans = clear ? [] : await _apiClient.GetPlansAsync(app.OrganizationId, ct);
        var proposed = rows.Select(row =>
        {
            var plan = plans.SingleOrDefault(p => p.Name.Equals(row.Plan, StringComparison.OrdinalIgnoreCase) && p.Enabled && p.AccountEnabled)
                ?? throw InvalidRegions($"No enabled plan named '{row.Plan}' in this organization.");
            return (Input: new PlacementInput(row.Name, plan.Id, plan.Revision, row.Count), Plan: plan);
        }).ToArray();
        if (proposed.Select(x => x.Input.PlanId).Distinct().Count() != rows.Count)
            throw InvalidRegions("Use each provider plan at most once.");
        _console.WriteLine($"Desired regional servers: {saved.Placements.Sum(x => x.DesiredCount)} → {rows.Sum(x => x.Count)}");
        foreach (var (input, plan) in proposed)
            WritePlacement(input.Name, input.DesiredCount, plan.Name, plan.Revision, plan.ProviderName, plan.ProviderAccountId, plan.Region, plan.Sku, plan.Image, plan.BuildPlatform);

        var requiresRemoval = false;
        foreach (var current in saved.Placements)
        {
            var next = proposed.SingleOrDefault(x => x.Input.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase));
            var retained = next.Input?.PlanId == current.PlanId &&
                next.Plan.ProviderAccountId == current.ProviderAccountId && next.Plan.Region == current.Region &&
                next.Plan.Sku == current.Sku && next.Plan.Image == current.Image && next.Plan.BuildPlatform == current.BuildPlatform
                ? next.Input.DesiredCount : 0;
            if (retained >= current.DesiredCount) continue;
            requiresRemoval = true;
            _console.WriteLine($"Requested removal: {current.Name}, {current.DesiredCount - retained} server(s) from the previous configuration.");
        }

        WriteRegionalLimits();
        if (!apply)
        {
            _console.WriteLine("Preview only. Add --apply --confirm-cost to save desired placements" +
                (requiresRemoval ? " and --confirm-removal to acknowledge removals." : "."));
            return CliExitCodes.Success;
        }
        if (!flags.Contains("--confirm-cost") || (requiresRemoval && !flags.Contains("--confirm-removal")))
            throw InvalidRegions("Saving requires --confirm-cost; reducing, replacing or removing capacity also requires --confirm-removal.");

        var updated = await _apiClient.ReplacePlacementsAsync(environment.Id, new(saved.Revision, proposed.Select(x => x.Input).ToArray()), ct);
        _console.WriteLine($"Desired placements saved (revision {updated.Revision}). No servers or traffic were changed.");
        return CliExitCodes.Success;
    }

    private void WritePlacement(string name, int count, string plan, long revision, string provider, string account,
        string region, string sku, string? image, string platform) =>
        _console.WriteLine($"{name}: {count} server(s) · {plan} (rev {revision}) · {provider} ({account}) · {region} · {sku} · {image ?? "provider default image"} · {platform}");

    private void WriteRegionalLimits()
    {
        _console.WriteLine("Placement editing only. Regional deployment and traffic setup are not available yet.");
        _console.WriteLine("Leave placements empty if this environment needs to keep deploying to one server.");
        _console.WriteLine("VPS and Cloudflare charges are separate. Requires an already-enabled Load Balancing subscription on the instance-managed Cloudflare zone and explicit operator spending approval; no automatic surge.");
        _console.WriteLine("Steering availability and readiness paths aren’t configured here. Confirming costs saves desired state only; it does not approve charges.");
    }

    private static CliCommandException InvalidRegions(string message) => new(CliExitCodes.ValidationError, message);

    private async Task PrintReleaseTargetsAsync(string organizationId, DeploymentResponse release, CancellationToken ct)
    {
        IReadOnlyList<ReleaseTarget> targets;
        try
        {
            targets = await _apiClient.GetReleaseTargetsAsync(organizationId, release.Number, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            _console.WriteLine("Regional target details are unavailable.");
            return;
        }
        if (targets.Count == 0) return;
        if (targets.Where(x => x.ServingDeploymentId is not null).Select(x => x.ServingDeploymentId).Distinct().Skip(1).Any())
            _console.WriteLine("Partial rollout: targets are serving different deployments.");
        foreach (var group in targets.GroupBy(x => x.PlacementId))
        {
            var placement = group.First();
            _console.WriteLine($"{placement.PlacementName} · {placement.ProviderType} · {placement.Region}: {group.Count(x => x.Health == "healthy" && x.ServingDeploymentId is not null)}/{group.Count()} healthy serving (release targets)");
            foreach (var target in group)
            {
                var health = target.Health is "healthy" or "unhealthy" ? target.Health : "unknown";
                _console.WriteLine($"  #{target.Ordinal} {target.TargetId} · VPS {target.ServerInstanceId ?? "not assigned"} · {target.Status} · health {health} · serving {target.ServingDeploymentId ?? "not reported"}{(target.FailureCode is { Length: > 0 } code ? $" · failure {code}" : "")}");
            }
        }
    }
}
