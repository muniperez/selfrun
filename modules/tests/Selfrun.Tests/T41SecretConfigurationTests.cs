using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Selfrun.Api.Extensions;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class T41SecretConfigurationTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" \r\n")]
    public void Api_registration_does_not_replace_empty_configured_keys(string key)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production"
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Secrets:EncryptionKey"] = key,
            ["Secrets:EncryptionKeyFile"] = null
        });
        builder.Services.AddSelfrunApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<SecretEncryptionService>());
    }

    [Fact]
    public void Api_registration_binds_explicit_fixture_key_without_substitution()
    {
        const string key = "synthetic-explicit-t41-fixture-key";
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Secrets:EncryptionKey"] = key,
            ["Secrets:EncryptionKeyFile"] = null
        });
        builder.Services.AddSelfrunApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        var encryption = provider.GetRequiredService<SecretEncryptionService>();
        var independent = new SecretEncryptionService(Options.Create(new SecretEncryptionOptions
        {
            EncryptionKey = key
        }));

        Assert.Equal("synthetic-value", independent.Decrypt(encryption.Encrypt("synthetic-value")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Api_and_shared_worker_registration_load_cloudflare_token_only_from_file(bool api)
    {
        var directory = Path.Combine(RuntimeAgentProfilingTests.FindRepositoryRoot(),
            ".local", "artifacts", "cloudflare-options", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "token");
            File.WriteAllText(path, "synthetic-cloudflare-token\r\n");
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cloudflare:ApiTokenFile"] = path,
                ["Cloudflare:ApiToken"] = "must-not-override-file",
                ["Cloudflare:ZoneId"] = new string('a', 32)
            });
            if (api)
                builder.Services.AddSelfrunApi(builder.Configuration, builder.Environment);
            else
                builder.Services.AddSelfrunProviders(builder.Configuration);
            using var provider = builder.Services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<CloudflareOptions>>().Value;

            Assert.Equal("synthetic-cloudflare-token", options.ApiToken);
            Assert.Equal(new string('a', 32), options.ZoneId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("multiline")]
    [InlineData("oversized")]
    [InlineData("encoding")]
    [InlineData("zone")]
    public void Invalid_cloudflare_file_configuration_fails_without_fallback_or_secret_disclosure(string kind)
    {
        var directory = Path.Combine(RuntimeAgentProfilingTests.FindRepositoryRoot(),
            ".local", "artifacts", "cloudflare-options", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            const string synthetic = "synthetic-cloudflare-secret";
            var path = Path.Combine(directory, "token");
            if (kind != "missing")
                File.WriteAllBytes(path, kind switch
                {
                    "empty" => [],
                    "multiline" => System.Text.Encoding.UTF8.GetBytes(synthetic + "\nINJECTED=true"),
                    "oversized" => System.Text.Encoding.UTF8.GetBytes(new string('a', 259)),
                    "encoding" => [0xff],
                    _ => System.Text.Encoding.UTF8.GetBytes(synthetic)
                });
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cloudflare:ApiTokenFile"] = path,
                ["Cloudflare:ApiToken"] = synthetic,
                ["Cloudflare:ZoneId"] = kind == "zone" ? "" : new string('a', 32)
            }).Build();
            var services = new ServiceCollection().AddSelfrunProviders(configuration);
            using var provider = services.BuildServiceProvider();
            var error = Assert.Throws<InvalidOperationException>(() =>
                provider.GetRequiredService<IOptions<CloudflareOptions>>().Value);

            Assert.DoesNotContain(synthetic, error.ToString());
            Assert.DoesNotContain(path, error.ToString());
            Assert.Null(error.InnerException);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Unconfigured_cloudflare_file_preserves_existing_direct_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cloudflare:ApiToken"] = "synthetic-existing-token",
            ["Cloudflare:ZoneId"] = "existing-zone"
        }).Build();
        using var provider = new ServiceCollection().AddSelfrunProviders(configuration).BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CloudflareOptions>>().Value;

        Assert.Equal("synthetic-existing-token", options.ApiToken);
        Assert.Equal("existing-zone", options.ZoneId);
    }
}
