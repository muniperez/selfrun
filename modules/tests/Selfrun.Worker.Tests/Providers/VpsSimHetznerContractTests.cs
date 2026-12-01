// SPDX-License-Identifier: MPL-2.0
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Hetzner;
using Selfrun.Common.Providers.Models;

namespace Selfrun.Worker.Tests.Providers;

public sealed class VpsSimHetznerContractTests
{
    private const string Token = "vps-sim-test-only";
    private const string Operation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task ProductionWorkerClientRunsLifecycleAndPaginatesAgainstSimulator()
    {
        await using var simulator = await SimulatorProcess.StartAsync();
        using var http = NewHttpClient(simulator.BaseUri);
        var client = new HetznerClient(http, new HetznerOptions
        {
            ApiToken = Token,
            BaseUrl = simulator.BaseUri.ToString()
        });
        Assert.Null(await client.FindServerAsync("sim-worker"));

        var registered = new List<ProviderSshKeyInfo>();
        for (var index = 0; index < 52; index++)
            registered.Add(await client.RegisterSshKeyAsync($"synthetic-key-{index}", PublicKey(index)));
        var listed = await client.ListSshKeysAsync();
        Assert.Equal(52, listed.Count);
        Assert.Equal(registered[0].Id, listed[0].Id);
        Assert.Equal(registered[51].Id, listed[51].Id);
        Assert.True(registered[0].PublicKey == listed[0].PublicKey, "First key did not round-trip.");
        Assert.True(registered[51].PublicKey == listed[51].PublicKey, "Last key did not round-trip.");

        var labels = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["customer"] = "synthetic",
            ["selfrun-restore-operation"] = "sim-op"
        };
        var created = await client.CreateServerAsync(new CreateServerRequest(
            "sim-worker", "cx23", "fsn1", [registered[0].Id],
            "#cloud-config\nsynthetic: true\n", labels, Image: "ubuntu-24.04"));
        Assert.Equal("1", created.Id);
        Assert.Equal("198.18.0.1", created.Ipv4Address);
        Assert.Equal("initializing", created.Status);
        using var api = NewAuthenticatedClient(simulator.BaseUri);
        await WaitForRunningAsync(api, created.Id);
        Assert.NotNull(created.Labels);
        Assert.Equal(labels.OrderBy(pair => pair.Key), created.Labels.OrderBy(pair => pair.Key));
        var found = await client.FindServerAsync("sim-worker");
        Assert.NotNull(found);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(created.Ipv4Address, found.Ipv4Address);
        Assert.Equal(labels.OrderBy(pair => pair.Key), found.Labels!.OrderBy(pair => pair.Key));
        var byLabel = await client.FindRestoredServerAsync("ignored", "sim-op", CancellationToken.None);
        Assert.NotNull(byLabel);
        Assert.Equal(created.Id, byLabel.Id);
        Assert.Null(await client.FindRestoredServerAsync("ignored", "other-op", CancellationToken.None));

        var status = await client.GetServerStatusAsync(created.Id);
        Assert.True(status.IsRunning);
        Assert.Equal(created.Ipv4Address, status.Ipv4Address);
        var json = await api.GetFromJsonAsync<JsonElement>("servers/" + created.Id);
        var primaryIpId = json.GetProperty("server").GetProperty("public_net")
            .GetProperty("ipv4").GetProperty("id").GetInt64().ToString();
        var primaryIp = await client.GetRetainedAddressAsync(primaryIpId);
        Assert.NotNull(primaryIp);
        Assert.Equal(created.Ipv4Address, primaryIp.Ipv4Address);
        Assert.Equal("fsn1", primaryIp.Region);
        Assert.Empty(await client.ListSnapshotsAsync(new Dictionary<string, string>(), CancellationToken.None));

        await client.DeleteServerAsync(created.Id);
        Assert.False((await client.GetServerStatusAsync(created.Id)).IsRunning);
        Assert.Equal("not_found", (await client.GetServerStatusAsync(created.Id)).Status);
        Assert.Null(await client.FindServerAsync("sim-worker"));
        Assert.Null(await client.GetRetainedAddressAsync(primaryIpId));
        await client.DeleteServerAsync(created.Id);

        var refused = new HetznerClient(http, new HetznerOptions { ApiToken = "synthetic-wrong-token" });
        var authentication = await Assert.ThrowsAsync<ProviderApiException>(() => refused.FindServerAsync("sim-worker"));
        Assert.Equal(HttpStatusCode.Unauthorized, authentication.StatusCode);
        Assert.False((authentication.ResponseBody ?? "").Contains("synthetic-wrong-token"),
            "Error response exposed a credential.");
    }

    [Fact]
    public async Task ProductionSleepAndWakeFlowRetainsAddressAndRestoresSnapshot()
    {
        await using var simulator = await SimulatorProcess.StartAsync();
        using var http = NewHttpClient(simulator.BaseUri);
        var client = new HetznerClient(http, new HetznerOptions { ApiToken = Token, BaseUrl = simulator.BaseUri.ToString() });
        using var api = NewAuthenticatedClient(simulator.BaseUri);
        var key = await client.RegisterSshKeyAsync("sim-sleep", PublicKey(200));
        var labels = new Dictionary<string, string> { ["managed-by"] = "selfrun", ["selfrun-environment"] = "env-1" };
        var created = await client.CreateServerAsync(new CreateServerRequest(
            "sim-sleeper", "cx23", "fsn1", [key.Id], "#cloud-config\n", labels, Image: "ubuntu-24.04"));
        await WaitForRunningAsync(api, created.Id);

        // Sleep: retain the address, stop, snapshot, then delete the server.
        var address = await client.RetainServerAddressAsync(created.Id);
        Assert.Equal(created.Ipv4Address, address.Ipv4Address);
        await client.PowerOffAsync(created.Id, CancellationToken.None);
        Assert.Equal("off", (await client.GetServerStatusAsync(created.Id)).Status);
        var snapshot = await client.CreateSnapshotAsync(created.Id, "sleep env-1", labels, CancellationToken.None);
        Assert.True(snapshot.IsAvailable);
        Assert.Equal("sleep env-1", snapshot.Description);
        Assert.Equal(snapshot.Id, Assert.Single(await client.ListSnapshotsAsync(labels, CancellationToken.None)).Id);
        await client.DeleteServerAsync(created.Id);
        var retained = await client.GetRetainedAddressAsync(address.Id);
        Assert.NotNull(retained);
        Assert.Equal(address.Ipv4Address, retained.Ipv4Address);
        Assert.True(await client.RequiresOfflineAssignmentAsync(address.Id, address.Ipv4Address, created.Id));

        // Wake: restore the snapshot onto the retained address and verify assignment.
        var restoreLabels = new Dictionary<string, string>(labels) { ["selfrun-restore-operation"] = "wake-1" };
        var restored = await client.CreateServerFromSnapshotAsync(new CreateServerRequest(
            "sim-sleeper-wake", "cx23", "fsn1", [key.Id], "#cloud-config\n", restoreLabels,
            RetainedAddressId: address.Id), snapshot.Id, address.Id, CancellationToken.None);
        Assert.Equal(address.Ipv4Address, restored.Ipv4Address);
        await WaitForRunningAsync(api, restored.Id);
        Assert.Equal(restored.Id, (await client.FindRestoredServerAsync("sim-sleeper-wake", "wake-1", CancellationToken.None))!.Id);
        Assert.False(await client.RequiresOfflineAssignmentAsync(address.Id, address.Ipv4Address, restored.Id));
        await client.AssignRetainedAddressAsync(address.Id, restored.Id);
        await client.PowerOnAsync(restored.Id, CancellationToken.None);
        Assert.True((await client.GetServerStatusAsync(restored.Id)).IsRunning);

        await client.DeleteSnapshotAsync(snapshot.Id, CancellationToken.None);
        Assert.Null(await client.GetSnapshotAsync(snapshot.Id, CancellationToken.None));
        Assert.Empty(await client.ListSnapshotsAsync(labels, CancellationToken.None));
        await client.DeleteServerAsync(restored.Id);
        await client.ReleaseRetainedAddressAsync(address.Id);
        Assert.Null(await client.GetRetainedAddressAsync(address.Id));
    }

    [Fact]
    public async Task InjectedFaultsSurfaceThroughProductionClient()
    {
        await using var simulator = await SimulatorProcess.StartAsync();
        using var retrying = new HttpClient(new ResilientHttpRetryHandler(
            new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }, 2, TimeSpan.FromMilliseconds(10)))
        { BaseAddress = simulator.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
        var client = new HetznerClient(retrying, new HetznerOptions { ApiToken = Token, BaseUrl = simulator.BaseUri.ToString() });
        using var api = NewAuthenticatedClient(simulator.BaseUri);
        var created = await client.CreateServerAsync(new CreateServerRequest(
            "sim-faults", "cx23", "fsn1", [], "#cloud-config\n", Image: "ubuntu-24.04"));
        await WaitForRunningAsync(api, created.Id);

        await AddFaultsAsync(api,
            new { method = "GET", path = "/v1/servers/*", kind = "http", status = 429, times = 2 },
            new { method = "POST", path = "/v1/servers/*/actions/create_image", kind = "action_running", polls = 1 },
            new { method = "POST", path = "/v1/servers/*/actions/poweron", kind = "action_error", code = "server_error" });
        Assert.True((await client.GetServerStatusAsync(created.Id)).IsRunning);

        await client.PowerOffAsync(created.Id, CancellationToken.None);
        var snapshot = await client.CreateSnapshotAsync(created.Id, "slow", new Dictionary<string, string>(), CancellationToken.None);
        Assert.True(snapshot.IsAvailable);
        var failed = await Assert.ThrowsAsync<ProviderApiException>(() => client.PowerOnAsync(created.Id, CancellationToken.None));
        Assert.Equal("server_error", failed.ProviderErrorCode);
        Assert.Equal("off", (await client.GetServerStatusAsync(created.Id)).Status);

        var fired = (await api.GetFromJsonAsync<JsonElement>("/__vps-sim/faults")).GetProperty("fired");
        Assert.Equal(4, fired.GetArrayLength());
        await AddFaultsAsync(api, new { method = "DELETE", path = "/v1/servers/*", kind = "outcome_unknown" });
        // The delete applies, answers 504, and the retried DELETE reconciles through 404.
        await client.DeleteServerAsync(created.Id);
        Assert.Equal("not_found", (await client.GetServerStatusAsync(created.Id)).Status);
        fired = (await api.GetFromJsonAsync<JsonElement>("/__vps-sim/faults")).GetProperty("fired");
        Assert.Equal("outcome_unknown", fired[4].GetProperty("kind").GetString());
    }

    private static async Task AddFaultsAsync(HttpClient api, params object[] faults)
    {
        using var response = await api.PostAsJsonAsync("/__vps-sim/faults", new { faults });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("cx23", "linux/amd64", "1001", false)]
    [InlineData("cax11", "linux/arm64", "1002", true)]
    public async Task ProductionSeedQuoteAndOwnedLifecycleUseSimulator(
        string size, string architecture, string image, bool datacenterFallback)
    {
        await using var simulator = await SimulatorProcess.StartAsync();
        using var forwarder = new SeedLoopbackForwarder(simulator.BaseUri);
        var assembly = Assembly.Load("selfrun");
        var providerType = assembly.GetType("Selfrun.Cli.Seed.SeedProvider", throwOnError: true)!;
        using var provider = (IDisposable)Activator.CreateInstance(providerType, "hetzner", Token, forwarder)!;
        var selectionType = assembly.GetType("Selfrun.Cli.Seed.SeedSelection", throwOnError: true)!;
        var selection = Activator.CreateInstance(selectionType, "hetzner", "fsn1", size,
            "cloud.example.com", "apps.example.com", "server-v1.2.3")!;

        var quote = (await InvokeAsync(provider, "QuoteAsync", selection, Operation, CancellationToken.None))!;
        Assert.Equal(image, Property<string>(quote, "Image"));
        Assert.Equal(architecture, Property<string>(quote, "Architecture"));
        Assert.Equal(2, Property<int>(quote, "Cpus"));
        Assert.Equal(4096, Property<int>(quote, "MemoryMiB"));
        Assert.Equal(40, Property<int>(quote, "DiskGiB"));
        var costs = Property<Array>(quote, "Costs");
        Assert.Equal(2, costs.Length);
        Assert.All(costs.Cast<object>(), cost =>
        {
            Assert.Equal("EUR", Property<string>(cost, "Currency"));
            Assert.True(Property<decimal>(cost, "Monthly") > 0);
        });
        Assert.Equal(datacenterFallback, forwarder.Paths.Contains("/v1/datacenters"));
        Assert.Equal(Property<string>(quote, "Account"),
            await InvokeAsync(provider, "GetAccountIdentityAsync", CancellationToken.None));

        using var api = NewAuthenticatedClient(simulator.BaseUri);
        using (var foreignServer = await api.PostAsJsonAsync("servers", new
        {
            name = "mc-seed-" + Operation,
            location = "fsn1",
            server_type = size,
            image = int.Parse(image),
            labels = new Dictionary<string, string> { ["selfrun-seed"] = "other" }
        }))
        {
            foreignServer.EnsureSuccessStatusCode();
            var response = await foreignServer.Content.ReadFromJsonAsync<JsonElement>();
            var foreignId = response.GetProperty("server").GetProperty("id").GetInt64();
            Assert.Null(await InvokeAsync(provider, "FindServerAsync", Operation, CancellationToken.None));
            await WaitForRunningAsync(api, foreignId.ToString());
            using var deleted = await api.DeleteAsync("servers/" + foreignId);
            deleted.EnsureSuccessStatusCode();
        }

        var publicKey = PublicKey(100);
        using (var foreignKey = await api.PostAsJsonAsync("ssh_keys", new
        {
            name = "mc-seed-" + Operation,
            public_key = publicKey,
            labels = new Dictionary<string, string> { ["selfrun-seed"] = "other" }
        }))
        {
            foreignKey.EnsureSuccessStatusCode();
            var response = await foreignKey.Content.ReadFromJsonAsync<JsonElement>();
            var foreignId = response.GetProperty("ssh_key").GetProperty("id").GetInt64();
            var mismatch = await Assert.ThrowsAnyAsync<Exception>(
                () => InvokeAsync(provider, "FindKeyAsync", Operation, publicKey, CancellationToken.None));
            Assert.Contains("ownership", mismatch.Message);
            using var deleted = await api.DeleteAsync("ssh_keys/" + foreignId);
            deleted.EnsureSuccessStatusCode();
        }

        var keyId = (string)(await InvokeAsync(provider, "CreateKeyAsync", Operation, publicKey, CancellationToken.None))!;
        Assert.Equal(keyId, await InvokeAsync(provider, "FindKeyAsync", Operation, publicKey, CancellationToken.None));
        var planType = assembly.GetType("Selfrun.Cli.Seed.SeedPlan", throwOnError: true)!;
        var plan = Activator.CreateInstance(planType, selection, quote, "synthetic-digest", "synthetic-source")!;
        var stateType = assembly.GetType("Selfrun.Cli.Seed.SeedState", throwOnError: true)!;
        var state = Activator.CreateInstance(stateType)!;
        stateType.GetProperty("Id")!.SetValue(state, Operation);
        stateType.GetProperty("Plan")!.SetValue(state, plan);
        stateType.GetProperty("SshKeyId")!.SetValue(state, keyId);
        var server = (await InvokeAsync(provider, "CreateServerAsync", state, CancellationToken.None,
            "#cloud-config\nsynthetic: \"雪\"\n"))!;
        stateType.GetProperty("Server")!.SetValue(state, server);
        Assert.Equal(image, Property<string>(server, "Image"));
        Assert.Equal("fsn1", Property<string>(server, "Region"));
        Assert.Equal(size, Property<string>(server, "Size"));
        Assert.NotNull(Property<string>(server, "Address"));
        Assert.NotNull(Property<string>(server, "PrimaryIpId"));
        await WaitForRunningAsync(api, Property<string>(server, "Id"));
        var found = (await InvokeAsync(provider, "FindServerAsync", Operation, CancellationToken.None))!;
        Assert.Equal(Property<string>(server, "Id"), Property<string>(found, "Id"));
        Assert.Equal(true, await InvokeAsync(provider, "DeleteServerAsync", state, CancellationToken.None));
        Assert.Null(await InvokeAsync(provider, "FindServerAsync", Operation, CancellationToken.None));
        await InvokeAsync(provider, "DeleteKeyAsync", keyId, Operation, publicKey, CancellationToken.None);
        Assert.Null(await InvokeAsync(provider, "FindKeyAsync", Operation, publicKey, CancellationToken.None));
    }

    // POST /servers answers before the driver finishes, like Hetzner's asynchronous create action.
    private static async Task WaitForRunningAsync(HttpClient api, string serverId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var server = (await api.GetFromJsonAsync<JsonElement>("servers/" + serverId)).GetProperty("server");
            if (server.GetProperty("status").GetString() == "running") return;
            await Task.Delay(50);
        }
        Assert.Fail("Simulator create did not reach running.");
    }

    private static T Property<T>(object instance, string name) =>
        (T)instance.GetType().GetProperty(name)!.GetValue(instance)!;

    private static async Task<object?> InvokeAsync(object instance, string method, params object?[] arguments)
    {
        var task = (Task)instance.GetType().GetMethod(method)!.Invoke(instance, arguments)!;
        await task.WaitAsync(TimeSpan.FromSeconds(15));
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }

    private static string PublicKey(int number)
    {
        var kind = Encoding.ASCII.GetBytes("ssh-ed25519");
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"synthetic-{number}"));
        var blob = new byte[4 + kind.Length + 4 + key.Length];
        BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(0, 4), kind.Length);
        kind.CopyTo(blob, 4);
        BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(4 + kind.Length, 4), key.Length);
        key.CopyTo(blob, 8 + kind.Length);
        return "ssh-ed25519 " + Convert.ToBase64String(blob) + " synthetic";
    }

    private static HttpClient NewHttpClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(10) };

    private static HttpClient NewAuthenticatedClient(Uri baseUri)
    {
        var client = NewHttpClient(baseUri);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private sealed class SeedLoopbackForwarder(Uri baseUri) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker transport = new(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false
        });
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Scheme != "https" || uri.Host != "api.hetzner.cloud" ||
                !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected seed origin; refusing all external requests.");
            Paths.Add(uri.AbsolutePath);
            using var forwarded = new HttpRequestMessage(request.Method, new Uri(baseUri, uri.PathAndQuery[4..]));
            foreach (var header in request.Headers)
                forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (request.Content is not null)
            {
                forwarded.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(ct));
                foreach (var header in request.Content.Headers)
                    forwarded.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return await transport.SendAsync(forwarded, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) transport.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SimulatorProcess(Process process, Uri baseUri) : IAsyncDisposable
    {
        public Uri BaseUri { get; } = baseUri;

        public static async Task<SimulatorProcess> StartAsync()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Selfrun.slnx")))
                root = root.Parent;
            if (root is null) throw new InvalidOperationException("Could not locate the repository root.");

            var start = new ProcessStartInfo("python3")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment.Clear();
            start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
            start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            start.ArgumentList.Add("-B");
            start.ArgumentList.Add(Path.Combine(root.FullName, "tools", "vps-sim", "hetzner.py"));
            start.ArgumentList.Add("--host");
            start.ArgumentList.Add("127.0.0.1");
            start.ArgumentList.Add("--port");
            start.ArgumentList.Add("0");
            var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start simulator.");
            _ = process.StandardError.ReadToEndAsync();
            try
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (!Uri.TryCreate(line, UriKind.Absolute, out var address) ||
                    address.Scheme != "http" || address.Host != "127.0.0.1" || address.AbsolutePath != "/v1/")
                    throw new InvalidOperationException("Simulator did not report a loopback endpoint.");
                using var ready = NewAuthenticatedClient(address);
                using var response = await ready.GetAsync("servers?per_page=1");
                response.EnsureSuccessStatusCode();
                return new SimulatorProcess(process, address);
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                process.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            process.Dispose();
        }
    }
}
