using System.Net;
using System.Net.Sockets;

namespace Selfrun.Worker.Pipeline.Steps;

public static class HealthProbeTransport
{
    public static SocketsHttpHandler CreateHandler(string serverIp, IEnumerable<Uri> targets, IWebProxy? fallbackProxy = null)
    {
        var address = IPAddress.Parse(serverIp);
        var origins = targets.Select(uri => (Host: uri.IdnHost, uri.Port)).ToArray();
        bool IsDeploymentOrigin(string host, int port) => origins.Any(origin =>
            string.Equals(origin.Host, host, StringComparison.OrdinalIgnoreCase) && origin.Port == port);

        return new SocketsHttpHandler
        {
            // Only the verified origins bypass proxies; other destinations keep normal routing.
            Proxy = new HealthProbeProxy(fallbackProxy ?? HttpClient.DefaultProxy, uri => IsDeploymentOrigin(uri.IdnHost, uri.Port)),
            ConnectCallback = async (connection, cancellationToken) =>
            {
                var endpoint = connection.DnsEndPoint;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    if (IsDeploymentOrigin(endpoint.Host, endpoint.Port))
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
                    }
                    else
                    {
                        // Redirects outside the deployment must not inherit its server IP.
                        await socket.ConnectAsync(endpoint, cancellationToken);
                    }

                    // HttpClient still performs TLS using the original URI's hostname.
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    private sealed class HealthProbeProxy(IWebProxy fallback, Func<Uri, bool> isDeploymentOrigin) : IWebProxy
    {
        public ICredentials? Credentials { get; set; } = fallback.Credentials;

        public Uri? GetProxy(Uri destination) => fallback.GetProxy(destination);

        public bool IsBypassed(Uri destination) => isDeploymentOrigin(destination) || fallback.IsBypassed(destination);
    }
}
