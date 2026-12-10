using System.Net;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;

namespace Selfrun.Common.Providers.Dns;

/// <summary>
/// Resolves a hostname by asking its zone's authoritative nameservers directly.
/// Recursive resolvers cache a missing record for the zone's negative TTL
/// (often 30 minutes), so a name polled before its record exists would stay
/// unresolved long after the record is created. Falls back to the system
/// resolver when the authoritative servers cannot answer or the name is an alias.
/// </summary>
public sealed class AuthoritativeDnsResolver : IDnsResolver
{
    private readonly IAuthoritativeDnsLookup _lookup;
    private readonly IDnsResolver _fallback;
    private readonly ILogger<AuthoritativeDnsResolver>? _logger;

    public AuthoritativeDnsResolver(ILogger<AuthoritativeDnsResolver>? logger = null)
        : this(new DnsClientAuthoritativeLookup(), new SystemDnsResolver(), logger)
    {
    }

    internal AuthoritativeDnsResolver(
        IAuthoritativeDnsLookup lookup,
        IDnsResolver fallback,
        ILogger<AuthoritativeDnsResolver>? logger = null)
    {
        _lookup = lookup;
        _fallback = fallback;
        _logger = logger;
    }

    public async Task<IReadOnlyList<string>> ResolveIpAddressesAsync(string hostname, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostname);
        try
        {
            var zone = await _lookup.FindZoneAsync(hostname, cancellationToken);
            if (zone is not null)
            {
                foreach (var server in await _lookup.GetNameServerAddressesAsync(zone, cancellationToken))
                {
                    AuthoritativeAnswer answer;
                    try
                    {
                        answer = await _lookup.QueryAddressesAsync(server, hostname, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogDebug(ex, "Authoritative nameserver {Server} did not answer for {Hostname}", server, hostname);
                        continue;
                    }

                    if (!answer.IsAlias)
                        return answer.Addresses;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "Authoritative lookup for {Hostname} failed; using the system resolver", hostname);
        }

        return await _fallback.ResolveIpAddressesAsync(hostname, cancellationToken);
    }
}

internal sealed record AuthoritativeAnswer(IReadOnlyList<string> Addresses, bool IsAlias);

internal interface IAuthoritativeDnsLookup
{
    Task<string?> FindZoneAsync(string hostname, CancellationToken cancellationToken);
    Task<IReadOnlyList<IPAddress>> GetNameServerAddressesAsync(string zone, CancellationToken cancellationToken);
    Task<AuthoritativeAnswer> QueryAddressesAsync(IPAddress server, string hostname, CancellationToken cancellationToken);
}

internal sealed class DnsClientAuthoritativeLookup : IAuthoritativeDnsLookup
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    private readonly LookupClient _recursive = new(new LookupClientOptions { Timeout = QueryTimeout, Retries = 1 });

    public async Task<string?> FindZoneAsync(string hostname, CancellationToken cancellationToken)
    {
        // The SOA in the answer or authority section names the enclosing zone, even for NXDOMAIN.
        var response = await _recursive.QueryAsync(hostname, QueryType.SOA, cancellationToken: cancellationToken);
        return response.Answers.SoaRecords().Concat(response.Authorities.SoaRecords())
            .Select(soa => soa.DomainName.Value.TrimEnd('.'))
            .FirstOrDefault(zone => zone.Length > 0);
    }

    public async Task<IReadOnlyList<IPAddress>> GetNameServerAddressesAsync(string zone, CancellationToken cancellationToken)
    {
        var response = await _recursive.QueryAsync(zone, QueryType.NS, cancellationToken: cancellationToken);
        var addresses = new List<IPAddress>();
        foreach (var ns in response.Answers.NsRecords())
        {
            try
            {
                addresses.AddRange(await System.Net.Dns.GetHostAddressesAsync(ns.NSDName.Value.TrimEnd('.'), cancellationToken));
            }
            catch (System.Net.Sockets.SocketException)
            {
            }
        }
        // Hosts without IPv6 egress would wait out a timeout on each IPv6 nameserver address.
        return addresses.OrderBy(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).ToList();
    }

    public async Task<AuthoritativeAnswer> QueryAddressesAsync(IPAddress server, string hostname, CancellationToken cancellationToken)
    {
        var client = new LookupClient(new LookupClientOptions(new NameServer(server))
        {
            Recursion = false,
            UseCache = false,
            Timeout = QueryTimeout,
            Retries = 0,
            ThrowDnsErrors = false,
            ContinueOnDnsError = false,
        });
        var addresses = new List<string>();
        var alias = false;
        foreach (var type in new[] { QueryType.A, QueryType.AAAA })
        {
            var response = await client.QueryAsync(hostname, type, cancellationToken: cancellationToken);
            if (response.HasError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain)
                throw new DnsResponseException((DnsResponseCode)response.Header.ResponseCode);
            if (!response.Header.HasAuthorityAnswer)
                throw new InvalidOperationException($"{server} is not authoritative for {hostname}.");
            alias |= response.Answers.OfType<CNameRecord>().Any();
            addresses.AddRange(response.Answers.OfType<AddressRecord>().Select(record => record.Address.ToString()));
        }
        return new AuthoritativeAnswer(addresses, alias);
    }
}
