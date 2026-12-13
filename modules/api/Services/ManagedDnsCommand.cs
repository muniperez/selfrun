using System.Text;
using System.Text.Json;
using Selfrun.Api.Extensions;
using Selfrun.Common.Contracts;
using Selfrun.Common.Services;

namespace Selfrun.Api.Services;

/// <summary>
/// Host command: <c>managed-dns import --zone-id ID (--token-file PATH | --stdin)</c>.
/// Validates and stores the managed DNS credential exactly like <c>PUT /api/instance/managed-dns</c>,
/// is idempotent for an identical token, and prints only status JSON.
/// <c>managed-dns status</c> prints the same status without changing anything, so upgrades can avoid
/// overwriting a credential rotated through the API.
/// </summary>
public static class ManagedDnsCommand
{
    public const string Actor = "host:managed-dns-import";
    private const int TokenInputLimit = 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record Arguments(string ZoneId, string? TokenFile);

    public sealed record Result(string Outcome, ManagedDnsStatusResponse Status);

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args is ["status"])
            {
                await using var statusProvider = BuildServices();
                await using var statusScope = statusProvider.CreateAsyncScope();
                var status = await statusScope.ServiceProvider.GetRequiredService<ManagedDnsCredentialService>()
                    .GetStatusAsync(CancellationToken.None);
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { status }, Json));
                return 0;
            }
            var parsed = Parse(args);
            var token = await ReadTokenAsync(parsed.TokenFile, Console.In, CancellationToken.None);
            await using var provider = BuildServices();
            await using var scope = provider.CreateAsyncScope();
            var result = await ImportAsync(scope.ServiceProvider.GetRequiredService<ManagedDnsCredentialService>(),
                parsed.ZoneId, token, CancellationToken.None);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, Json));
            return 0;
        }
        catch (ManagedDnsException ex)
        {
            await Console.Error.WriteLineAsync(JsonSerializer.Serialize(new { code = ex.Code, message = ex.Message }, Json));
            return 1;
        }
        catch (BootstrapException ex)
        {
            await Console.Error.WriteLineAsync(JsonSerializer.Serialize(new { code = ex.Code, message = ex.Message }, Json));
            return 1;
        }
        catch (SecretStoreUnavailableException)
        {
            await Console.Error.WriteLineAsync("""{"code":"managed_dns_credentials_unavailable","message":"Managed DNS credential storage is unavailable. Retry when OpenBao is available."}""");
            return 1;
        }
        catch (Exception)
        {
            // Exception text can include protected input or upstream response bodies.
            await Console.Error.WriteLineAsync("""{"code":"managed_dns_import_failed","message":"Managed DNS import failed; verify the token input and dependency availability."}""");
            return 1;
        }
    }

    private static ServiceProvider BuildServices()
    {
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Services.AddSelfrunApi(builder.Configuration, builder.Environment);
        return builder.Services.BuildServiceProvider();
    }

    public static async Task<Result> ImportAsync(ManagedDnsCredentialService service, string zoneId, string token, CancellationToken ct)
    {
        var current = await service.GetStatusAsync(ct);
        var revision = current.Source == ManagedDnsSources.Stored ? current.Revision : null;
        var change = await service.SetAsync(new SetManagedDnsRequest(zoneId, token, revision), Actor, skipIfUnchanged: true, ct);
        return new Result(change.Outcome, change.Status);
    }

    public static Arguments Parse(string[] args)
    {
        if (args.Length < 1 || args[0] != "import")
            throw Usage();
        string? zoneId = null, tokenFile = null;
        var stdin = false;
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--zone-id" when zoneId is null && index + 1 < args.Length:
                    zoneId = args[++index];
                    break;
                case "--token-file" when !stdin && tokenFile is null && index + 1 < args.Length:
                    tokenFile = args[++index];
                    break;
                case "--stdin" when !stdin && tokenFile is null:
                    stdin = true;
                    break;
                default:
                    throw Usage();
            }
        }
        if (zoneId is null || (!stdin && tokenFile is null))
            throw Usage();
        return new Arguments(zoneId, tokenFile);
    }

    public static async Task<string> ReadTokenAsync(string? file, TextReader stdin, CancellationToken ct)
    {
        if (file is null)
            return Normalize(await ReadBoundedAsync(stdin, ct));
        await using var stream = BootstrapProtectedInput.OpenRead(file);
        if (stream.Length > TokenInputLimit)
            throw InvalidInput();
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return Normalize(await ReadBoundedAsync(reader, ct));
    }

    private static string Normalize(string value)
    {
        var token = value.TrimEnd('\r', '\n');
        if (token.Length == 0 || token.Contains('\n') || token.Contains('\r'))
            throw InvalidInput();
        return token;
    }

    private static async Task<string> ReadBoundedAsync(TextReader reader, CancellationToken ct)
    {
        var buffer = new char[TokenInputLimit + 1];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (text.Length + count > TokenInputLimit) throw InvalidInput();
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static ManagedDnsException Usage() => new("managed_dns_import_usage",
        "Usage: managed-dns import --zone-id <zone-id> (--token-file <path> | --stdin) | managed-dns status", 400);

    private static ManagedDnsException InvalidInput() => new("managed_dns_invalid",
        "The API token input must contain a single line.", 400);
}
