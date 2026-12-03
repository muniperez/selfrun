// SPDX-License-Identifier: MPL-2.0
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Hetzner;

namespace Selfrun.Worker.Tests.Providers;

public sealed class HetznerSimulatorOnlyTests
{
    private const string Endpoint = "http://192.168.5.2:18480/v1/";

    private static IConfiguration Packaged(bool simulatorOnly) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Hetzner:BaseUrl"] = Endpoint,
            ["Hetzner:SimulatorOnly"] = simulatorOnly ? "true" : null
        }).Build();

    private static IVpsProviderClient Account(IConfiguration configuration, string credential, HttpMessageHandler handler)
    {
        var options = Options.Create(configuration.GetSection(HetznerOptions.SectionName).Get<HetznerOptions>()!);
        return new HetznerProviderRegistration(options).CreateClient(new ProviderClientCreationContext(
            new ProviderAccount { Id = "pa_sim", ProviderType = CloudProvider.Hetzner }, credential,
            new HttpClient(handler), NullLoggerFactory.Instance));
    }

    [Theory]
    [InlineData("real-looking-provider-token")]
    [InlineData("")]
    [InlineData("VPS-SIM-TEST-ONLY")]
    public async Task SimulatorRoutedAccountRefusesNonSyntheticCredentialBeforeSending(string credential)
    {
        var handler = new TestHttpMessageHandler();
        var client = Account(Packaged(true), credential, handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.FindServerAsync("sim"));
        Assert.Empty(handler.RecordedRequests);
        if (credential.Length > 0) Assert.DoesNotContain(credential, error.Message);
    }

    [Fact]
    public async Task SimulatorRoutedAccountAndWorkerClientSendOnlySyntheticCredentialToEmulator()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"servers":[]}""");
        Assert.Null(await Account(Packaged(true), HetznerOptions.SimulatorCredential, handler).FindServerAsync("sim"));
        var request = Assert.Single(handler.RecordedRequests);
        Assert.StartsWith(Endpoint + "servers", request.Uri);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSelfrunProviders(Packaged(true));
        using var provider = services.BuildServiceProvider();
        var bound = provider.GetRequiredService<IOptions<HetznerOptions>>().Value;
        Assert.True(bound.SimulatorOnly);
        Assert.Equal(Endpoint, bound.BaseUrl);
    }

    [Fact]
    public async Task UnmarkedConfigurationKeepsExistingCredentialBehavior()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"servers":[]}""");
        Assert.Null(await Account(Packaged(false), "ordinary-token", handler).FindServerAsync("sim"));
        Assert.Single(handler.RecordedRequests);
    }
}
