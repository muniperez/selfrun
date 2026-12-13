using System.Net;
using Selfrun.Common.Providers.Dns;
using Xunit;

namespace Selfrun.Worker.Tests.Providers;

public class AuthoritativeDnsResolverTests
{
    private const string Host = "web.apps.example.test";
    private static readonly IPAddress Ns1 = IPAddress.Parse("192.0.2.53");
    private static readonly IPAddress Ns2 = IPAddress.Parse("198.51.100.53");

    [Fact]
    public async Task Uses_the_authoritative_answer_instead_of_a_cached_miss()
    {
        var lookup = new FakeLookup { Answers = { [Ns1] = new(["203.0.113.7"], false) } };
        var fallback = new FakeFallback();

        var result = await new AuthoritativeDnsResolver(lookup, fallback).ResolveIpAddressesAsync(Host);

        Assert.Equal(["203.0.113.7"], result);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Reports_an_authoritative_miss_without_asking_the_system_resolver()
    {
        var lookup = new FakeLookup { Answers = { [Ns1] = new([], false) } };
        var fallback = new FakeFallback("203.0.113.99");

        var result = await new AuthoritativeDnsResolver(lookup, fallback).ResolveIpAddressesAsync(Host);

        Assert.Empty(result);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Tries_the_next_nameserver_when_one_does_not_answer()
    {
        var lookup = new FakeLookup { Answers = { [Ns2] = new(["203.0.113.7"], false) } };

        var result = await new AuthoritativeDnsResolver(lookup, new FakeFallback()).ResolveIpAddressesAsync(Host);

        Assert.Equal(["203.0.113.7"], result);
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("alias")]
    [InlineData("no-zone")]
    public async Task Falls_back_to_the_system_resolver(string scenario)
    {
        var lookup = new FakeLookup();
        if (scenario == "alias")
            lookup.Answers[Ns1] = new([], true);
        if (scenario == "no-zone")
            lookup.Zone = null;
        var fallback = new FakeFallback("203.0.113.8");

        var result = await new AuthoritativeDnsResolver(lookup, fallback).ResolveIpAddressesAsync(Host);

        Assert.Equal(["203.0.113.8"], result);
        Assert.Equal(1, fallback.Calls);
    }

    private sealed class FakeLookup : IAuthoritativeDnsLookup
    {
        public string? Zone { get; set; } = "example.test";
        public Dictionary<IPAddress, AuthoritativeAnswer> Answers { get; } = new();

        public Task<string?> FindZoneAsync(string hostname, CancellationToken cancellationToken) => Task.FromResult(Zone);

        public Task<IReadOnlyList<IPAddress>> GetNameServerAddressesAsync(string zone, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([Ns1, Ns2]);

        public Task<AuthoritativeAnswer> QueryAddressesAsync(IPAddress server, string hostname, CancellationToken cancellationToken) =>
            Answers.TryGetValue(server, out var answer)
                ? Task.FromResult(answer)
                : throw new TimeoutException($"{server} timed out");
    }

    private sealed class FakeFallback(params string[] addresses) : IDnsResolver
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<string>> ResolveIpAddressesAsync(string hostname, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<string>>(addresses);
        }
    }
}
