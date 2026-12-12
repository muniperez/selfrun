using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class HealthProbeTransportTests(WorkerSqliteTestHarness harness) : IClassFixture<WorkerSqliteTestHarness>
{
    [Fact]
    public async Task ProbesAllServiceHostnamesWithoutRecursiveDnsPreservingHostAndSni()
    {
        await using var server = new TlsEndpoint(IPAddress.Loopback, ["api.invalid", "web.invalid"]);
        var api = new Uri($"https://api.invalid:{server.Port}/ready");
        var web = new Uri($"https://web.invalid:{server.Port}/health");
        using (var ordinaryClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }))
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ordinaryClient.GetAsync(api));
            Assert.Equal(HttpRequestError.NameResolutionError, failure.HttpRequestError);
        }
        Assert.Empty(server.SniNames);
        var context = await SeedAsync(api, web);
        using var handler = TrustedHandler(server, api, web);
        using var client = new HttpClient(handler);
        var step = Step(client);

        await step.ExecuteAsync(context, default);

        Assert.Contains((api.Authority, api.AbsolutePath), server.Requests);
        Assert.Contains((web.Authority, web.AbsolutePath), server.Requests);
        Assert.Contains(api.Host, server.SniNames);
        Assert.Contains(web.Host, server.SniNames);
        await using var db = harness.CreateDbContext();
        Assert.Equal(DeploymentStatus.Succeeded, (await db.Deployments.FindAsync(context.DeploymentId))!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsWrongHostnameOrUntrustedCertificate(bool wrongHostname)
    {
        await using var server = new TlsEndpoint(IPAddress.Loopback,
            [wrongHostname ? "other.invalid" : "health.invalid"]);
        var target = new Uri($"https://health.invalid:{server.Port}/health");
        var context = await SeedAsync(target);
        using var handler = wrongHostname
            ? TrustedHandler(server, target)
            : HealthProbeTransport.CreateHandler(context.ServerIp!, [target]);
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<PipelineStepException>(
            () => Step(client).ExecuteAsync(context, default));

        Assert.Equal(HealthCheckFinalizeStep.FailureCode, exception.FailureCode);
        Assert.Contains(target.Host, server.SniNames);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProductionStepPinsOnlyManagedOriginsWithoutBypassingCertificateValidation(bool managed)
    {
        var hostname = managed ? "production.apps.invalid" : "localhost";
        await using var server = new TlsEndpoint(IPAddress.Loopback, [hostname]);
        var target = new Uri($"https://{hostname}:{server.Port}/health");
        var context = await SeedAsync(target);
        if (!managed)
        {
            context.ServerIp = IPAddress.IPv6Loopback.ToString();
        }
        var step = new HealthCheckFinalizeStep(harness.CreateScopeFactory(), Options(), TimeProvider.System,
            managedDomains: Microsoft.Extensions.Options.Options.Create(new ManagedDomainOptions { Suffix = "apps.invalid" }));

        await Assert.ThrowsAsync<PipelineStepException>(() => step.ExecuteAsync(context, default));

        // Managed .invalid bypasses DNS; custom localhost must use DNS, not the deliberately wrong server IP.
        Assert.Contains(target.Host, server.SniNames);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task RedirectToAnotherOriginDoesNotInheritDeploymentIp()
    {
        await using var server = new TlsEndpoint(IPAddress.Loopback, ["health.invalid", "redirect.invalid"]);
        var target = new Uri($"https://health.invalid:{server.Port}/health");
        server.Redirect = $"https://redirect.invalid:{server.Port}/elsewhere";
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var handler = TrustedHandler(server, new WebProxy($"http://127.0.0.1:{proxyPort}"), target);
        using var client = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var request = client.GetAsync(target, cancellation.Token);
        using var proxiedConnection = await proxy.AcceptTcpClientAsync(cancellation.Token);
        await using var stream = proxiedConnection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal($"CONNECT redirect.invalid:{server.Port} HTTP/1.1",
            await reader.ReadLineAsync(cancellation.Token));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellation.Token);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => request);
        Assert.Equal(HttpRequestError.ProxyTunnelError, failure.HttpRequestError);

        Assert.Single(server.Requests);
        Assert.Equal((target.Authority, target.AbsolutePath), server.Requests.Single());
        Assert.DoesNotContain("redirect.invalid", server.SniNames);
    }

    [Fact]
    public async Task ConcurrentDeploymentClientsKeepSameHostnameAndPortOnTheirOwnServer()
    {
        await using var first = new TlsEndpoint(IPAddress.Loopback, ["shared.invalid"]);
        await using var second = new TlsEndpoint(IPAddress.IPv6Loopback, ["shared.invalid"], first.Port);
        var target = new Uri($"https://shared.invalid:{first.Port}/health");
        using var firstHandler = TrustedHandler(first, target);
        using var secondHandler = TrustedHandler(second, target);
        using var firstClient = new HttpClient(firstHandler);
        using var secondClient = new HttpClient(secondHandler);

        var responses = await Task.WhenAll(firstClient.GetStringAsync(target), secondClient.GetStringAsync(target));

        Assert.Equal([first.Body, second.Body], responses);
        Assert.Single(first.Requests);
        Assert.Single(second.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesCallerCancellationAndHealthTimeout(bool cancelCaller)
    {
        await using var server = new TlsEndpoint(IPAddress.Loopback, ["waiting.invalid"]) { Stall = true };
        var target = new Uri($"https://waiting.invalid:{server.Port}/health");
        var context = await SeedAsync(target);
        using var handler = TrustedHandler(server, target);
        using var client = new HttpClient(handler);
        var options = Options();
        if (cancelCaller)
        {
            options.HealthCheckTimeout = TimeSpan.FromSeconds(10);
        }
        var step = new HealthCheckFinalizeStep(harness.CreateScopeFactory(), client, options, TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        var timer = Stopwatch.StartNew();
        var execution = step.ExecuteAsync(context, cancellation.Token);
        await server.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cancelCaller)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<PipelineStepException>(() => execution);
            Assert.Contains("last status timeout", exception.Message);
        }
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), $"Probe took {timer.Elapsed}.");
        await using var db = harness.CreateDbContext();
        Assert.Equal(DeploymentStatus.Verifying, (await db.Deployments.FindAsync(context.DeploymentId))!.Status);
    }

    private HealthCheckFinalizeStep Step(HttpClient client) =>
        new(harness.CreateScopeFactory(), client, Options(), TimeProvider.System);

    private static DeploymentPipelineOptions Options() => new()
    {
        HealthCheckTimeout = TimeSpan.FromMilliseconds(500),
        HealthCheckInterval = TimeSpan.FromMilliseconds(20)
    };

    private async Task<PipelineStepContext> SeedAsync(params Uri[] targets)
    {
        var id = Guid.NewGuid().ToString("N");
        var (org, app) = await harness.SeedOrgAndAppAsync(id);
        var context = new PipelineStepContext
        {
            DeploymentId = $"dep-{id}",
            OrganizationId = org.Id,
            AppId = app.Id,
            OwnershipToken = $"owner-{id}",
            ServerIp = IPAddress.Loopback.ToString(),
            DnsHostnamesResolved = true,
            Hostnames = targets.Select(t => t.Authority).ToList()
        };
        await using var db = harness.CreateDbContext();
        db.Deployments.Add(new Deployment
        {
            Id = context.DeploymentId,
            OrganizationId = org.Id,
            AppId = app.Id,
            OwnershipToken = context.OwnershipToken,
            Status = DeploymentStatus.Verifying
        });
        for (var index = 0; index < targets.Length; index++)
        {
            var name = $"service-{index}";
            context.ServiceHostnames[name] = [targets[index].Authority];
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = $"svc-{id}-{index}",
                DeploymentId = context.DeploymentId,
                Name = name,
                Image = "synthetic",
                Path = "/",
                Public = true,
                HealthPath = targets[index].AbsolutePath,
                Port = 8080
            });
        }
        await db.SaveChangesAsync();
        return context;
    }

    private static SocketsHttpHandler TrustedHandler(TlsEndpoint server, params Uri[] targets) =>
        TrustedHandler(server, null, targets);

    private static SocketsHttpHandler TrustedHandler(TlsEndpoint server, IWebProxy? proxy, params Uri[] targets)
    {
        var handler = HealthProbeTransport.CreateHandler(server.Address.ToString(), targets, proxy);
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(server.Root);
        return handler;
    }

    private sealed class TlsEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;
        private readonly List<Task> _connections = [];

        public IPAddress Address { get; }
        public X509Certificate2 Root { get; }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string Body { get; } = Guid.NewGuid().ToString("N");
        public string? Redirect { get; set; }
        public bool Stall { get; init; }
        public ConcurrentQueue<(string Host, string Path)> Requests { get; } = new();
        public ConcurrentQueue<string> SniNames { get; } = new();
        public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TlsEndpoint(IPAddress address, string[] hostnames, int port = 0)
        {
            Address = address;
            using var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest("CN=Selfrun synthetic test root", rootKey,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            Root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={hostnames[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            foreach (var hostname in hostnames)
            {
                names.AddDnsName(hostname);
            }
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var certificate = request.Create(Root, DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
            _certificate = certificate.CopyWithPrivateKey(key);
            _listener = new TcpListener(address, port);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                _listener.Server.DualMode = false;
            }
            _listener.Start();
            _accept = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _connections.Add(ServeAsync(client));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, name) =>
                        {
                            SniNames.Enqueue(name ?? string.Empty);
                            return _certificate;
                        }
                    }, _stop.Token);
                    using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                    var line = await reader.ReadLineAsync(_stop.Token);
                    if (line is null)
                    {
                        return;
                    }
                    var path = line.Split(' ')[1];
                    var host = string.Empty;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_stop.Token)))
                    {
                        if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                        {
                            host = line[5..].Trim();
                        }
                    }
                    Requests.Enqueue((host, path));
                    RequestReceived.TrySetResult();
                    if (Stall)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    }
                    var response = Redirect is null
                        ? $"HTTP/1.1 200 OK\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n{Body}"
                        : $"HTTP/1.1 302 Found\r\nLocation: {Redirect}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await tls.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                }
                catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accept;
            _listener.Stop();
            await Task.WhenAll(_connections);
            _certificate.Dispose();
            Root.Dispose();
            _stop.Dispose();
        }
    }
}
