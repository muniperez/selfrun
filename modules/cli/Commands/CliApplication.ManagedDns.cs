// SPDX-License-Identifier: MPL-2.0
using System.Text.Json;
using Selfrun.Cli.Api;
using Selfrun.Cli.Seed;
using Selfrun.Common.Contracts;

namespace Selfrun.Cli.Commands;

public sealed partial class CliApplication
{
    private const string ManagedDnsUsage =
        "Usage: selfrun instance dns status [--json] | set --zone-id <id> [--token-file <path> | --token-stdin] [--json] | validate [--json] | remove [--yes]";

    private async Task<int> RunInstanceDnsAsync(string[] args, CancellationToken ct)
    {
        var command = args.ElementAtOrDefault(0);
        if (command is not ("status" or "set" or "validate" or "remove"))
        {
            PrintCommandHelp("instance dns");
            return CliExitCodes.ValidationError;
        }
        var options = ParseManagedDnsOptions(command, args[1..]);
        await EnsureInstanceAsync(ct);
        var json = options.ContainsKey("--json");
        switch (command)
        {
            case "status":
                WriteManagedDnsStatus(await _apiClient.GetManagedDnsAsync(ct), json, null);
                return CliExitCodes.Success;
            case "validate":
                WriteManagedDnsStatus(await _apiClient.ValidateManagedDnsAsync(ct), json, "Managed DNS credential is valid.");
                return CliExitCodes.Success;
            case "set":
                return await SetManagedDnsAsync(options, json, ct);
            default:
                if (!options.ContainsKey("--yes"))
                {
                    if (_console.IsInputRedirected)
                        throw new CliCommandException(CliExitCodes.ValidationError, "Pass --yes to remove the managed DNS credential noninteractively.");
                    if (!Confirm("Remove the managed DNS credential? Selfrun stops managing DNS records until a new credential is stored.", defaultValue: false))
                    {
                        _console.WriteLine("Managed DNS credential removal canceled.");
                        return CliExitCodes.Success;
                    }
                }
                await _apiClient.DeleteManagedDnsAsync(ct);
                _console.WriteLine("Managed DNS credential removed.");
                return CliExitCodes.Success;
        }
    }

    private static Dictionary<string, string> ParseManagedDnsOptions(string command, string[] args)
    {
        string[] flags = command switch
        {
            "set" => ["--token-stdin", "--json"],
            "remove" => ["--yes"],
            _ => ["--json"]
        };
        string[] valued = command == "set" ? ["--zone-id", "--token-file"] : [];
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            // Never echo argument values: a mistyped token must not reach the terminal or logs.
            var name = args[i].Split('=', 2)[0];
            var inlineValue = args[i].Length > name.Length ? args[i][(name.Length + 1)..] : null;
            if (name is "--token" or "--api-token" or "--apiToken")
                throw new CliCommandException(CliExitCodes.ValidationError,
                    "The managed DNS token is never accepted as a command-line argument. Use the hidden prompt, --token-file <path> or --token-stdin.");
            if (flags.Contains(name) && inlineValue is null && options.TryAdd(name, ""))
                continue;
            if (valued.Contains(name) && !options.ContainsKey(name))
            {
                var value = inlineValue ?? (i + 1 < args.Length ? args[++i] : null);
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                    throw new CliCommandException(CliExitCodes.ValidationError, $"{name} requires a value. {ManagedDnsUsage}");
                options[name] = value;
                continue;
            }
            throw new CliCommandException(CliExitCodes.ValidationError,
                (name.StartsWith('-') ? $"Unsupported or repeated option '{name}' for 'instance dns {command}'. " : $"Unexpected argument for 'instance dns {command}'. ")
                + ManagedDnsUsage);
        }
        if (command == "set")
        {
            if (!options.ContainsKey("--zone-id"))
                throw new CliCommandException(CliExitCodes.ValidationError, $"Specify the Cloudflare zone with --zone-id <id>. {ManagedDnsUsage}");
            if (options.ContainsKey("--token-file") && options.ContainsKey("--token-stdin"))
                throw new CliCommandException(CliExitCodes.ValidationError, "Use either --token-file or --token-stdin, not both.");
        }
        return options;
    }

    private async Task<int> SetManagedDnsAsync(Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        var token = ReadManagedDnsToken(options);
        var current = await _apiClient.GetManagedDnsAsync(ct);
        ManagedDnsStatusResponse saved;
        try
        {
            saved = await _apiClient.SetManagedDnsAsync(new SetManagedDnsRequest(options["--zone-id"].Trim(), token, current.Revision), ct);
        }
        catch (ApiException ex) when (ex.Message.Contains(token, StringComparison.Ordinal))
        {
            throw new ApiException(ex.StatusCode, ex.Code, ex.Message.Replace(token, "[redacted]", StringComparison.Ordinal), ex.Details);
        }
        WriteManagedDnsStatus(saved, json, current.Source == ManagedDnsSources.Stored ? "Managed DNS credential rotated." : "Managed DNS credential saved.");
        return CliExitCodes.Success;
    }

    private string ReadManagedDnsToken(Dictionary<string, string> options)
    {
        if (options.TryGetValue("--token-file", out var path))
            return SeedFiles.Credential(path, _console);
        if (options.ContainsKey("--token-stdin") || _console.IsInputRedirected)
        {
            var value = _console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > 16384 || value.Any(char.IsWhiteSpace))
                throw new CliCommandException(CliExitCodes.ValidationError, "Standard input must contain one nonempty Cloudflare API token.");
            return value;
        }
        return SeedFiles.Credential(null, _console, "Cloudflare API token (hidden): ",
            "Provide the Cloudflare API token with --token-file <path> or --token-stdin.");
    }

    private void WriteManagedDnsStatus(ManagedDnsStatusResponse status, bool json, string? heading)
    {
        if (json)
        {
            _console.WriteLine(JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return;
        }
        if (heading is not null) _console.WriteLine(heading);
        _console.WriteLine($"Managed DNS: {(status.Configured ? "configured" : "not configured")}");
        if (!status.Configured && status.Source == ManagedDnsSources.None)
        {
            _console.WriteLine("Store a Cloudflare credential with 'selfrun instance dns set --zone-id <id>'.");
            return;
        }
        _console.WriteLine($"Provider: {status.Provider}");
        var zone = status.ZoneName is null ? status.ZoneId : $"{status.ZoneName} ({status.ZoneId})";
        if (zone is not null) _console.WriteLine($"Zone: {zone}");
        _console.WriteLine($"Source: {status.Source}");
        if (status.ValidationStatus is not null)
            _console.WriteLine($"Validation: {status.ValidationStatus}" + (status.LastValidatedAt is { } at ? $" (last validated {at:O})" : ""));
        if (status.Revision is { } revision) _console.WriteLine($"Revision: {revision}");
        if (status.Source == ManagedDnsSources.LegacyConfiguration)
            _console.WriteLine("The credential comes from legacy installation configuration. Store it with 'selfrun instance dns set --zone-id <id>'.");
    }
}
