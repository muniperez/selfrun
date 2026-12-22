// SPDX-License-Identifier: MPL-2.0

namespace Selfrun.Cli.Config;

public static class ImageTransportModes
{
    public const string Auto = "auto";
    public const string Direct = "direct";
    public const string Relay = "relay";

    public static bool IsSupported(string? value) => value is Auto or Direct or Relay;

    public static bool IsRelayAdvertised(IReadOnlyCollection<string>? transports) =>
        transports?.Contains(Relay, StringComparer.Ordinal) == true;

    public static string Resolve(string requested, IReadOnlyCollection<string>? transports) =>
        requested == Auto && IsRelayAdvertised(transports) ? Relay :
        requested == Auto ? Direct : requested;
}

public sealed record SelfrunConfig(
    string App,
    string? Database,
    string? CommitSha,
    IReadOnlyDictionary<string, SelfrunServiceConfig> Services)
{
    public string? AppId { get; init; }
    public string? Plan { get; init; }
    public int? BuildJobs { get; init; }
    public IReadOnlyDictionary<string, SelfrunAssetConfig> Assets { get; init; } = new Dictionary<string, SelfrunAssetConfig>();
}

public sealed record SelfrunServiceConfig(
    string? SourcePath,
    string? Dockerfile,
    string? Image,
    int? Port,
    bool? Public,
    string? Path,
    string? HealthPath,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlyDictionary<string, string>? SecretEnv = null,
    IReadOnlyDictionary<string, string>? BuildEnv = null,
    IReadOnlyDictionary<string, Selfrun.Common.Contracts.AssetMountRequest>? AssetMounts = null,
    string BuildMode = Selfrun.Common.Contracts.ServiceBuildModes.Local,
    string? BuildPlatform = null,
    IReadOnlyDictionary<string, Selfrun.Common.Contracts.StorageMountRequest>? Storage = null,
    string ImageTransport = ImageTransportModes.Auto,
    string? Workload = null);

public sealed record ConfigDiagnostic(string Field, string Message);

public sealed record ConfigLoadResult(SelfrunConfig? Config, IReadOnlyList<ConfigDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.Count == 0 && Config is not null;
}

public sealed record SelfrunAssetConfig(string SourcePath, string Dockerfile, string OutputPath);
