using System.Net;
using System.Net.Sockets;

namespace Selfrun.Worker.Pipeline.Regional;

internal interface IRegionalOriginProbe
{
    Task VerifyAsync(string hostname, string path, IPAddress address, CancellationToken ct);
}

internal sealed class RegionalOriginProbe : IRegionalOriginProbe
{
    public async Task VerifyAsync(string hostname, string path, IPAddress address, CancellationToken ct)
    {
        var uri = ReadinessUri(hostname, path);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, 443, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }) { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
    }

    internal static Uri ReadinessUri(string hostname, string path)
    {
        if (hostname != hostname.ToLowerInvariant() || hostname.EndsWith('.') ||
            Uri.CheckHostName(hostname) != UriHostNameType.Dns ||
            !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#') ||
            !Uri.TryCreate($"https://{hostname}{path}", UriKind.Absolute, out var uri) || uri.Host != hostname)
            throw new InvalidOperationException("Regional routing requires a canonical HTTPS hostname and a local readiness path.");
        return uri;
    }
}
