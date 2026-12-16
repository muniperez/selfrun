using PlanMapping = Selfrun.Common.Services.ProviderPlanMapping;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Regional;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Providers.Common;
using System.Net;
using Selfrun.Worker.Ssh;
using static Selfrun.Common.Providers.ProviderServiceCollectionExtensions;

namespace Selfrun.Worker.Pipeline.Steps;

/// <summary>
/// Step 1: resolve the existing <c>ServerInstance</c> for the app or provision
/// a new VPS via <see cref="IVpsProviderClient"/>. Polls until an IP is
/// allocated and SSH is reachable, then persists the server record.
/// The first Ed25519 SSH host key the server presents is pinned on its record (trust on first use).
/// Failure codes: <c>provider_provision_failed</c>, <c>ssh_host_key_mismatch</c>.
/// </summary>
public sealed partial class ResolveProvisionServerStep : IPipelineStep
{
    public const string FailureCode = "provider_provision_failed";
    private static readonly TimeSpan HostKeyProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HostKeyRetryDelay = TimeSpan.FromSeconds(5);

    public string Name => "resolve-provision";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly VpsProviderClientResolver _providerResolver;
    private readonly DeploymentPipelineOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ResolveProvisionServerStep>? _logger;
    private readonly Func<string, int, CancellationToken, Task<bool>>? _sshProbe;
    private readonly IServerHostKeyProbe _hostKeyProbe;
    private readonly SshDeploymentOptions _sshOptions;

    public ResolveProvisionServerStep(
        IServiceScopeFactory scopeFactory,
        VpsProviderClientResolver providerResolver,
        IOptions<DeploymentPipelineOptions> options,
        TimeProvider timeProvider,
        ILogger<ResolveProvisionServerStep>? logger = null,
        Func<string, int, CancellationToken, Task<bool>>? sshProbe = null,
        IServerHostKeyProbe? hostKeyProbe = null,
        IOptions<SshDeploymentOptions>? sshOptions = null)
        : this(scopeFactory, providerResolver, options.Value, timeProvider, logger, sshProbe, hostKeyProbe, sshOptions?.Value)
    {
    }

    public ResolveProvisionServerStep(
        IServiceScopeFactory scopeFactory,
        VpsProviderClientResolver providerResolver,
        DeploymentPipelineOptions options,
        TimeProvider timeProvider,
        ILogger<ResolveProvisionServerStep>? logger = null,
        Func<string, int, CancellationToken, Task<bool>>? sshProbe = null,
        IServerHostKeyProbe? hostKeyProbe = null,
        SshDeploymentOptions? sshOptions = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(providerResolver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _scopeFactory = scopeFactory;
        _providerResolver = providerResolver;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _sshProbe = sshProbe;
        _hostKeyProbe = hostKeyProbe ?? new SshNetServerHostKeyProbe();
        _sshOptions = sshOptions ?? new SshDeploymentOptions();
    }

    public async Task ExecuteAsync(PipelineStepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var (orgSlug, appSlug, mapping) = await LoadAppScopeAsync(context, cancellationToken);
        context.OrganizationSlug = orgSlug;
        context.AppSlug = appSlug;

        context.Provider = mapping.Provider;

        var existing = await FindExistingServerAsync(context, cancellationToken);
        if (existing is not null)
        {
            if (!Enum.TryParse<CloudProvider>(existing.Provider, true, out var registeredProvider))
            {
                throw new PipelineStepException(FailureCode, "Registered server has an unknown provider; refusing replacement provisioning.");
            }

            mapping = mapping with { Provider = registeredProvider, Region = existing.Region };
            context.Provider = registeredProvider;
            if (context.ProviderAccountId != existing.ProviderAccountId)
            {
                throw new PipelineStepException(FailureCode, "Registered server account differs from the reserved placement; refusing migration.");
            }
            if (string.IsNullOrWhiteSpace(existing.ProviderServerId))
            {
                throw new PipelineStepException(FailureCode, "Registered server has no provider ID; refusing replacement provisioning.");
            }

            var registeredClient = await ResolveClientAsync(context, registeredProvider, cancellationToken);
            var status = await registeredClient
                .GetServerStatusAsync(existing.ProviderServerId, cancellationToken);
            if (!status.IsRunning || string.IsNullOrWhiteSpace(status.Ipv4Address))
            {
                throw new PipelineStepException(FailureCode, "Registered server is not ready; refusing replacement provisioning.");
            }

            context.ServerInstanceId = await SaveServerInstanceAsync(context, mapping,
                new ProviderServerInfo(existing.ProviderServerId, "", status.Ipv4Address, status.Status), cancellationToken);
            if (existing.HostKeyFingerprint is null && existing.HostKeyEnrollmentSecret is not null)
            {
                // A prior deployment created this server before first-use pinning; pin it now. Other unpinned
                // servers are pinned by the SSH client on their first connection.
                var deadline = DateTimeOffset.UtcNow + _options.SshReadyTimeout;
                await WaitForSshAsync(status.Ipv4Address, deadline, cancellationToken);
                await TrustFirstHostKeyAsync(context, context.ServerInstanceId, status.Ipv4Address, deadline, cancellationToken);
            }
            context.ServerIp = status.Ipv4Address;
            context.ServerIpv6 = status.Ipv6Address;
            await RecordEventAsync(context.DeploymentId, EventLevel.Info,
                $"Resolved registered server {existing.ProviderServerId} ({status.Ipv4Address}).", cancellationToken);
            return;
        }

        var client = await ResolveClientAsync(context, mapping.Provider, cancellationToken);
        var serverName = BuildServerName(orgSlug, appSlug);

        ProviderServerInfo server;
        string? createdInstanceId = null;
        DateTimeOffset sshDeadline;
        try
        {
            var found = await client.FindServerAsync(serverName, cancellationToken);
            if (found is not null)
            {
                var descriptor = BuiltInProviderDescriptors.ForBuiltIn(mapping.Provider);
                var ownership = new ProviderOwnershipEvidence(orgSlug, appSlug, "production", context.OrganizationId, context.ProviderAccountId, context.AppId);
                if (!ProviderOwnershipVerifier.VerifyDiscoveredServer(descriptor, found, serverName, ownership))
                {
                    throw new PipelineStepException(FailureCode, "Discovered server identity does not match this app; refusing deployment.");
                }
                if (context.ProviderAccountId is not null)
                {
                    // A discovered resource is real even if readiness/SSH later
                    // fails or the caller is canceled. Preserve its original scope.
                    using var registration = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await MarkDiscoveredServerAsync(context, registration.Token);
                    await SaveServerInstanceAsync(context, mapping, found, registration.Token, ready: false);
                }
                server = found;
                _logger?.LogInformation("Found provider server {Name} ({Id})", serverName, found.Id);
            }
            else
            {
                if (_options.TestAcme is not null && mapping.Provider != CloudProvider.Hetzner)
                {
                    // The simulator only emulates Hetzner; a real provider's server must never trust the test issuer.
                    throw new PipelineStepException(FailureCode,
                        "Test ACME app-proxy configuration is limited to the Hetzner VPS simulator; refusing provisioning.");
                }
                await EnsureNewAppAsync(context, cancellationToken);
                await EnsureAllocationEnabledAsync(context, cancellationToken);
                IReadOnlyList<string> sshKeyReferences;
                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var sshKeys = scope.ServiceProvider.GetRequiredService<ProviderSshKeyService>();
                    sshKeyReferences = await sshKeys.ResolveForAllocationAsync(
                        context.DeploymentId, context.OrganizationId, context.AppId, cancellationToken);
                }
                _logger?.LogInformation(
                    "Provisioning new {Provider} server {Name} (plan {Plan}, region {Region})",
                    mapping.Provider, serverName, mapping.Sku, mapping.Region);
                await RecordEventAsync(context.DeploymentId, EventLevel.Info,
                    $"Provisioning new {mapping.Provider} server {serverName} (plan {mapping.Sku}, region {mapping.Region}).",
                    cancellationToken);

                await MarkCreationAttemptAsync(context, cancellationToken);
                try
                {
                    server = await client.CreateServerAsync(new CreateServerRequest(
                    serverName,
                    mapping.Sku,
                    mapping.Region,
                    // The public key is installed for selfrun by cloud-init, not a provider key ID.
                    sshKeyReferences,
                    BuildCloudInit(orgSlug, appSlug, _options.SshPublicKey, _options.TestAcme),
                    new Dictionary<string, string>
                    {
                        ["managed-by"] = "selfrun",
                        ["customer"] = orgSlug,
                        ["app"] = appSlug,
                        ["env"] = "production",
                    },
                    [$"selfrun-customer-{orgSlug}", $"selfrun-app-{appSlug}", "selfrun-env-production"],
                    Image: context.ProviderImage),
                        cancellationToken);
                }
                catch (ProviderApiException ex) when (DefaultProviderErrorClassifier.IsDefiniteAllocationRejection(ex))
                {
                    // A definite rejection did not allocate a server. Transport/5xx and partial-allocation outcomes remain unresolved.
                    await ClearRejectedCreationAsync(context);
                    throw;
                }
                // Preserve the provider identity even when the deployment is canceled while waiting for readiness.
                using (var registration = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    createdInstanceId = await SaveServerInstanceAsync(context, mapping, server, registration.Token, ready: false,
                        creating: true);
                }
            }

            server = await WaitForServerReadyAsync(client, server, cancellationToken);
            sshDeadline = DateTimeOffset.UtcNow + _options.SshReadyTimeout;
            await WaitForSshAsync(server.Ipv4Address, sshDeadline, cancellationToken);
        }
        catch (PipelineStepException)
        {
            throw;
        }
        catch (ProviderSshKeyException ex)
        {
            throw new PipelineStepException(ex.Code, ex.Message);
        }
        // An internal deadline such as HttpClient.Timeout is a provider transport failure, not deployment cancellation.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new PipelineStepException(FailureCode,
                $"VPS provisioning failed for server {serverName}. Check the selected provider account and quota.");
        }

        var instanceId = await SaveServerInstanceAsync(context, mapping, server, cancellationToken);
        context.ServerInstanceId = instanceId;
        context.ServerIp = server.Ipv4Address;
        context.ServerIpv6 = server.Ipv6Address;
        await RecordEventAsync(context.DeploymentId, EventLevel.Info,
            $"Server ready: {server.Id} ({server.Ipv4Address}).", cancellationToken);
        if (createdInstanceId is not null)
        {
            await TrustFirstHostKeyAsync(context, instanceId, server.Ipv4Address, sshDeadline, cancellationToken);
        }
    }

    /// <summary>
    /// Pins the first Ed25519 host key an unpinned server presents. An operator host-pins entry for the
    /// address takes precedence and is enforced by the SSH client instead.
    /// </summary>
    private async Task TrustFirstHostKeyAsync(
        PipelineStepContext context, string serverInstanceId, string ipAddress, DateTimeOffset deadline,
        CancellationToken cancellationToken, RegionalRolloutFence? fence = null)
    {
        if (_options.SshReadyTimeout <= TimeSpan.Zero ||
            SshHostPins.Read(_sshOptions.HostKeyPinsFile, ipAddress).Count > 0)
        {
            return;
        }

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            if (await db.ServerInstances.AsNoTracking()
                    .AnyAsync(s => s.Id == serverInstanceId && s.HostKeyFingerprint != null, cancellationToken))
            {
                return;
            }
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            var observation = await _hostKeyProbe.ObserveAsync(ipAddress, 22,
                remaining > TimeSpan.Zero && remaining < HostKeyProbeTimeout ? remaining : HostKeyProbeTimeout,
                cancellationToken);
            if (observation is not null)
            {
                await PersistHostKeyAsync(context, serverInstanceId,
                    ServerHostKeyEnrollment.Fingerprint(observation.KeyBlob), cancellationToken, fence);
                return;
            }

            // sshd can accept TCP connections before it completes key exchange during first boot.
            remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }
            await Task.Delay(remaining < HostKeyRetryDelay ? remaining : HostKeyRetryDelay, cancellationToken);
        }

        throw new PipelineStepException(FailureCode,
            $"Server {ipAddress} did not present an Ed25519 SSH host key within {_options.SshReadyTimeout.TotalMinutes:F0} minutes.");
    }

    private async Task PersistHostKeyAsync(
        PipelineStepContext context, string serverInstanceId, string fingerprint, CancellationToken cancellationToken,
        RegionalRolloutFence? fence)
    {
        var now = _timeProvider.GetUtcNow();
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, ct) =>
        {
            if (fence is not null)
                await RegionalRolloutState.RequireCurrentAsync(db, fence, ct);
            var record = await db.ServerInstances.SingleAsync(s => s.Id == serverInstanceId &&
                s.AppId == context.AppId && s.OrganizationId == context.OrganizationId, ct);
            if (record.HostKeyFingerprint is not null && record.HostKeyFingerprint != fingerprint)
            {
                throw new PipelineStepException(SshHostKeyTrustException.MismatchFailureCode,
                    "Server already has a different trusted SSH host key; refusing to replace its pin.");
            }
            record.HostKeyFingerprint = fingerprint;
            record.HostKeyVerifiedAt = now;
            record.HostKeyEnrollmentSecret = null;
            record.UpdatedAt = now;
            PipelineDb.AddEvent(db, context.DeploymentId, EventLevel.Info,
                $"Trusted SSH host key {fingerprint} for server {record.IpAddress} on first use.", now);
        }, cancellationToken);
        _logger?.LogInformation("Pinned first SSH host key {Fingerprint} for server instance {ServerInstanceId}", fingerprint, serverInstanceId);
    }

    private async Task<(string OrgSlug, string AppSlug, PlanMapping Mapping)> LoadAppScopeAsync(
        PipelineStepContext context, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app = await db.Apps
            .AsNoTracking()
            .Include(a => a.Organization)
            .FirstOrDefaultAsync(a => a.Id == context.AppId, cancellationToken);
        if (app is null)
        {
            throw new PipelineStepException(FailureCode, $"App {context.AppId} not found.");
        }

        if (!string.Equals(app.OrganizationId, context.OrganizationId, StringComparison.Ordinal))
        {
            throw new PipelineStepException(FailureCode,
                $"App {context.AppId} does not belong to organization {context.OrganizationId}.");
        }

        context.PlanId = app.PlanId;
        if (app.PlanId is null)
        {
            return (app.Organization.Slug, app.Slug, PlanMapping.FromAppPlan(app.Plan, _options));
        }
        var deployment = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == context.DeploymentId &&
            d.AppId == app.Id && d.OrganizationId == app.OrganizationId, cancellationToken);
        if (deployment?.PlanId != app.PlanId || string.IsNullOrWhiteSpace(deployment.ProviderAccountId) ||
            !Enum.TryParse<CloudProvider>(deployment.ProviderType, true, out var provider) || !Enum.IsDefined(provider) ||
            string.IsNullOrWhiteSpace(deployment.ProviderRegion) || string.IsNullOrWhiteSpace(deployment.ProviderSku))
        {
            throw new PipelineStepException(FailureCode, "Deployment has no complete provider-account reservation; refusing default-account provisioning.");
        }
        context.ProviderAccountId = deployment.ProviderAccountId;
        context.ProviderImage = deployment.ProviderImage;
        return (app.Organization.Slug, app.Slug, new PlanMapping(provider, deployment.ProviderRegion, deployment.ProviderSku));
    }

    private async Task<IVpsProviderClient> ResolveClientAsync(PipelineStepContext context, CloudProvider provider, CancellationToken ct)
    {
        if (context.ProviderAccountId is null) { return _providerResolver(provider); }
        await using var scope = _scopeFactory.CreateAsyncScope();
        var client = await scope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>()
            .CreateAsync(context.OrganizationId, context.ProviderAccountId, ct);
        if (client.Provider != provider) { throw new PipelineStepException(FailureCode, "Reserved provider type does not match its account."); }
        return client;
    }

    private async Task EnsureAllocationEnabledAsync(PipelineStepContext context, CancellationToken ct)
    {
        ProviderQualificationGate.EnsureQualified(context.Provider);
        if (context.ProviderAccountId is null) { return; }
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        if (!await db.ProviderAccounts.AnyAsync(x => x.Id == context.ProviderAccountId && x.OrganizationId == context.OrganizationId && x.Enabled, ct) ||
            !await db.ProviderPlans.AnyAsync(x => x.Id == context.PlanId && x.OrganizationId == context.OrganizationId && x.ProviderAccountId == context.ProviderAccountId && x.Enabled, ct))
        { throw new PipelineStepException(FailureCode, "The selected provider account or plan is disabled for allocation."); }
    }

    private async Task MarkCreationAttemptAsync(PipelineStepContext context, CancellationToken ct)
    {
        if (context.ProviderAccountId is null) { return; }
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            if (db.Database.IsNpgsql())
            { await db.Apps.FromSqlInterpolated($"SELECT * FROM apps WHERE id = {context.AppId} FOR UPDATE").AsNoTracking().SingleAsync(token); }
            if (await db.Deployments.AnyAsync(x => x.AppId == context.AppId && x.ProviderCreationAttempted, token))
            { throw new PipelineStepException(FailureCode, "A prior server allocation is unresolved; reconcile the original provider account before retrying creation."); }
            var deployment = await db.Deployments.SingleAsync(x => x.Id == context.DeploymentId && x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId && x.ProviderAccountId == context.ProviderAccountId, token);
            if (deployment.CancellationRequestedAt is not null ||
                (!string.IsNullOrEmpty(context.OwnershipToken) && deployment.OwnershipToken != context.OwnershipToken))
            { throw new PipelineStepException(FailureCode, "Deployment no longer owns server provisioning."); }
            deployment.ProviderCreationAttempted = true;
        }, ct);
    }

    private async Task ClearRejectedCreationAsync(PipelineStepContext context)
    {
        if (context.ProviderAccountId is null) { return; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, ct) =>
        {
            var deployment = await db.Deployments.SingleAsync(x => x.Id == context.DeploymentId && x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId && x.ProviderAccountId == context.ProviderAccountId, ct);
            deployment.ProviderCreationAttempted = false;
        }, timeout.Token);
    }

    private Task MarkDiscoveredServerAsync(PipelineStepContext context, CancellationToken ct) =>
        PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            var deployment = await db.Deployments.SingleAsync(x => x.Id == context.DeploymentId && x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId && x.ProviderAccountId == context.ProviderAccountId, token);
            deployment.ProviderCreationAttempted = true;
        }, ct);

    private async Task<ServerInstance?> FindExistingServerAsync(
        PipelineStepContext context, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var servers = await db.ServerInstances
            .AsNoTracking()
            .Where(s => s.OrganizationId == context.OrganizationId && s.AppId == context.AppId && s.Status != ServerInstance.RetiredStatus)
            .ToListAsync(cancellationToken);

        if (servers.Count == 0 && await db.ServerInstances.AnyAsync(s => s.AppId == context.AppId &&
                s.Status == ServerInstance.RetiredStatus, cancellationToken))
        {
            throw new PipelineStepException(FailureCode, "The app's server has been retired; refusing replacement provisioning.");
        }

        var runtimes = await db.RuntimeServers.AsNoTracking()
            .Where(s => s.OrganizationId == context.OrganizationId && s.AppId == context.AppId)
            .ToListAsync(cancellationToken);
        if (context.PlanId is not null && servers.Count == 0 && runtimes.Count > 0)
        { throw new PipelineStepException(FailureCode, "Registered server placement is missing; reconcile the provider account and region before deploying."); }
        var identities = servers.Select(s => (s.ProviderAccountId, s.Provider.ToLowerInvariant(), s.ProviderServerId))
            .Concat(runtimes.Select(s => (s.ProviderAccountId, s.Provider.ToLowerInvariant(), s.ProviderServerId)))
            .Distinct().ToList();
        if (identities.Count > 1 || identities.Any(x => string.IsNullOrWhiteSpace(x.Item3)))
        {
            throw new PipelineStepException(FailureCode,
                "Server registrations conflict or lack a provider ID; reconcile the app's server association before deploying.");
        }

        if (servers.Count > 1)
        {
            throw new PipelineStepException(FailureCode, "Multiple server records exist for this app; reconcile them before deploying.");
        }

        var identity = identities.FirstOrDefault();
        if (identities.Count == 1 && (await db.ServerInstances.AnyAsync(s =>
                s.Status != ServerInstance.RetiredStatus &&
                s.ProviderAccountId == identity.Item1 && s.Provider.ToLower() == identity.Item2 && s.ProviderServerId == identity.Item3 &&
                (s.OrganizationId != context.OrganizationId || s.AppId != context.AppId), cancellationToken) ||
            await db.RuntimeServers.AnyAsync(s =>
                s.ProviderAccountId == identity.Item1 && s.Provider.ToLower() == identity.Item2 && s.ProviderServerId == identity.Item3 &&
                (s.OrganizationId != context.OrganizationId || s.AppId != context.AppId), cancellationToken)))
        {
            throw new PipelineStepException(FailureCode, "Registered provider server belongs to another app; refusing deployment.");
        }

        return servers.SingleOrDefault() ?? runtimes.Select(s => new ServerInstance
        {
            ProviderAccountId = s.ProviderAccountId,
            Provider = s.Provider,
            ProviderServerId = s.ProviderServerId,
            Region = ""
        }).FirstOrDefault();
    }

    private async Task EnsureNewAppAsync(PipelineStepContext context, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        if (await db.Deployments.AnyAsync(d => d.AppId == context.AppId &&
                d.Status == DeploymentStatus.Succeeded, cancellationToken) ||
            await db.ServerInstances.AnyAsync(s => s.AppId == context.AppId, cancellationToken) ||
            await db.RuntimeServers.AnyAsync(s => s.AppId == context.AppId, cancellationToken))
        {
            throw new PipelineStepException(FailureCode,
                "Existing app infrastructure could not be resolved; refusing to create a replacement server. Reconcile its server registration first.");
        }
    }

    private async Task<ProviderServerInfo> WaitForServerReadyAsync(
        IVpsProviderClient client, ProviderServerInfo server, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(server.Ipv4Address) &&
            (string.Equals(server.Status, "running", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(server.Status, "active", StringComparison.OrdinalIgnoreCase)))
        {
            return server;
        }

        var deadline = DateTimeOffset.UtcNow + _options.ProvisionTimeout;
        var current = server;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            var status = await client.GetServerStatusAsync(current.Id, cancellationToken);
            if (!string.IsNullOrWhiteSpace(status.Ipv4Address) && status.IsRunning)
            {
                return new ProviderServerInfo(
                    current.Id, current.Name, status.Ipv4Address!, status.Status,
                    status.Ipv6Address, current.Labels);
            }

            if (!string.IsNullOrWhiteSpace(status.Ipv4Address))
            {
                current = new ProviderServerInfo(
                    current.Id, current.Name, status.Ipv4Address!, status.Status,
                    status.Ipv6Address, current.Labels);
            }
        }

        throw new PipelineStepException(FailureCode,
            $"Server {current.Id} did not become ready within {_options.ProvisionTimeout.TotalMinutes:F0} minutes.");
    }

    private async Task WaitForSshAsync(string ipAddress, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        if (_options.SshReadyTimeout <= TimeSpan.Zero)
        {
            return;
        }

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_sshProbe is not null)
                {
                    if (await _sshProbe(ipAddress, 22, cancellationToken))
                    {
                        return;
                    }
                }
                else
                {
                    using var tcp = new TcpClient();
                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
                    await tcp.ConnectAsync(ipAddress, 22, linked.Token);
                    if (tcp.Connected)
                    {
                        return;
                    }
                }
            }
            catch
            {
                // Retry until timeout; cloud-init/SSH may still be booting.
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var wait = remaining < TimeSpan.FromSeconds(10) ? remaining : TimeSpan.FromSeconds(10);
            await Task.Delay(wait, cancellationToken);
        }

        throw new PipelineStepException(FailureCode,
            $"SSH on {ipAddress}:22 did not become reachable within {_options.SshReadyTimeout.TotalMinutes:F0} minutes.");
    }

    private async Task<string> SaveServerInstanceAsync(
        PipelineStepContext context, PlanMapping mapping, ProviderServerInfo server,
        CancellationToken cancellationToken, bool ready = true, bool creating = false)
    {
        var now = _timeProvider.GetUtcNow();
        var instanceId = string.Empty;
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, ct) =>
        {
            if (await db.ServerInstances.AnyAsync(s => s.Status != ServerInstance.RetiredStatus &&
                    s.ProviderAccountId == context.ProviderAccountId && s.Provider.ToLower() == mapping.Provider.ToString().ToLowerInvariant() &&
                    s.ProviderServerId == server.Id && (s.AppId != context.AppId || s.OrganizationId != context.OrganizationId), ct) ||
                await db.RuntimeServers.AnyAsync(s => s.ProviderAccountId == context.ProviderAccountId && s.Provider.ToLower() == mapping.Provider.ToString().ToLowerInvariant() &&
                    s.ProviderServerId == server.Id && (s.AppId != context.AppId || s.OrganizationId != context.OrganizationId), ct))
            {
                throw new PipelineStepException(FailureCode, "Provider server belongs to another app; refusing deployment.");
            }
            var servers = await db.ServerInstances
                .Where(s => s.OrganizationId == context.OrganizationId && s.AppId == context.AppId && s.Status != ServerInstance.RetiredStatus)
                .ToListAsync(ct);
            var existing = servers
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefault();
            if (existing is not null)
            {
                if (existing.ProviderAccountId != context.ProviderAccountId || existing.ProviderServerId != server.Id)
                { throw new PipelineStepException(FailureCode, "Server identity changed during provisioning; refusing replacement."); }
                existing.ProviderAccountId = context.ProviderAccountId;
                existing.PlanId = context.PlanId;
                existing.Sku ??= mapping.Sku;
                existing.Image ??= context.ProviderImage;
                existing.Provider = mapping.Provider.ToString().ToLowerInvariant();
                existing.ProviderServerId = server.Id;
                existing.IpAddress = server.Ipv4Address;
                existing.Region = mapping.Region;
                existing.Status = ready ? "active" : "provisioning";
                existing.BootstrapStatus = ready ? "ready" : "pending";
                existing.UpdatedAt = now;
                if (creating)
                { throw new PipelineStepException(FailureCode, "Server identity changed during provisioning; refusing replacement."); }
                instanceId = existing.Id;
            }
            else
            {
                if (await db.ServerInstances.AnyAsync(s => s.AppId == context.AppId && s.Status == ServerInstance.RetiredStatus, ct))
                { throw new PipelineStepException(FailureCode, "The app's server has been retired; refusing replacement provisioning."); }

                var created = new ServerInstance
                {
                    Id = Guid.NewGuid().ToString("N"),
                    OrganizationId = context.OrganizationId,
                    AppId = context.AppId,
                    ProviderAccountId = context.ProviderAccountId,
                    PlanId = context.PlanId,
                    Sku = mapping.Sku,
                    Image = context.ProviderImage,
                    Provider = mapping.Provider.ToString().ToLowerInvariant(),
                    ProviderServerId = server.Id,
                    IpAddress = server.Ipv4Address,
                    Region = mapping.Region,
                    Status = ready ? "active" : "provisioning",
                    BootstrapStatus = ready ? "ready" : "pending",
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.ServerInstances.Add(created);
                instanceId = created.Id;
            }

            var deployment = await db.Deployments
                .FirstOrDefaultAsync(d => d.Id == context.DeploymentId, ct);
            if (deployment is not null)
            {
                PipelineDb.Touch(deployment, now);
            }

            await Task.CompletedTask;
        }, cancellationToken);
        return instanceId;
    }

    private Task RecordEventAsync(
        string deploymentId, EventLevel level, string message, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        return PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, ct) =>
        {
            PipelineDb.AddEvent(db, deploymentId, level, message, now);
            var deployment = await db.Deployments
                .FirstOrDefaultAsync(d => d.Id == deploymentId, ct);
            if (deployment is not null)
            {
                PipelineDb.Touch(deployment, now);
            }

            await Task.CompletedTask;
        }, cancellationToken);
    }

    internal static string BuildServerName(string orgSlug, string appSlug)
    {
        return ManagedServerName.ForApp(orgSlug, appSlug);
    }

    internal static string BuildCloudInit(string orgSlug, string appSlug, string? sshPublicKey = null,
        TestAcmeAuthority? testAcme = null, string? targetHostname = null)
    {
        var lines = new List<string>
        {
            "#cloud-config",
            "package_update: true",
            "package_upgrade: false",
            $"hostname: {targetHostname ?? ManagedServerName.ForHostname(orgSlug, appSlug)}",
            "users:",
            "  - default",
            "  - name: selfrun",
            "    groups: sudo",
            "    shell: /bin/bash",
            "    sudo: ALL=(ALL) NOPASSWD:ALL",
            "    lock_passwd: true"
        };

        if (!string.IsNullOrWhiteSpace(sshPublicKey))
        {
            lines.Add("    ssh_authorized_keys:");
            lines.Add($"      - {sshPublicKey.Trim()}");
        }

        if (testAcme is not null)
        {
            lines.Add("write_files:");
            foreach (var (path, content) in new[]
                     { (TestAcmeAuthority.HostCaPath, testAcme.DirectoryCaPem), (TestAcmeAuthority.HostGlobalPath, testAcme.GlobalOptions) })
            {
                lines.Add($"  - path: {path}");
                lines.Add("    owner: root:root");
                lines.Add("    permissions: '0644'");
                lines.Add("    encoding: b64");
                lines.Add($"    content: {Convert.ToBase64String(Encoding.UTF8.GetBytes(content))}");
            }
        }

        lines.Add("runcmd:");

        if (testAcme is not null)
        {
            // cloud-init writes one script for runcmd. Exit before package installation or
            // any Caddy configuration if the installed CA does not match the verified bytes.
            lines.Add($"  - printf '%s  %s\\n' {testAcme.DirectoryCaSha256} {TestAcmeAuthority.HostCaPath} | sha256sum --check --strict || exit 1");
        }

        lines.AddRange(new[]
        {
            "  - |",
            "    if [ ! -f /swapfile ]; then",
            "      fallocate -l 2G /swapfile || dd if=/dev/zero of=/swapfile bs=1M count=2048",
            "      chmod 600 /swapfile",
            "      mkswap /swapfile",
            "      swapon /swapfile",
            "      echo '/swapfile none swap sw 0 0' >> /etc/fstab",
            "      sysctl vm.swappiness=10",
            "      echo 'vm.swappiness=10' >> /etc/sysctl.d/99-selfrun-swap.conf",
            "    fi",
            "  - apt-get update",
            "  - |",
            "    set -eu",
            "    . /etc/os-release",
            "    if [ \"$ID\" = debian ]; then",
            "      apt-get install -y python3 ca-certificates curl gnupg jq ufw caddy e2fsprogs util-linux",
            "      install -d -m 0755 /etc/apt/keyrings",
            "      curl --fail --silent --show-error --location --retry 5 https://download.docker.com/linux/debian/gpg --output /etc/apt/keyrings/docker.asc",
            "      chmod 0644 /etc/apt/keyrings/docker.asc",
            "      printf '%s\\n' 'Types: deb' 'URIs: https://download.docker.com/linux/debian' \"Suites: $VERSION_CODENAME\" 'Components: stable' \"Architectures: $(dpkg --print-architecture)\" 'Signed-By: /etc/apt/keyrings/docker.asc' > /etc/apt/sources.list.d/docker.sources",
            "      apt-get update",
            "      apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin",
            "    else",
            "      apt-get install -y python3 ca-certificates curl gnupg jq ufw caddy docker.io docker-compose-v2 docker-buildx e2fsprogs util-linux",
            "    fi",
            "  - usermod -aG docker selfrun",
            "  - mkdir -p /opt/selfrun/bin /opt/selfrun/caddy/apps /opt/selfrun/apps /opt/selfrun/logs",
        });
        if (testAcme is not null)
        {
            // The test issuer must be the first Caddyfile block.
            lines.Add($"  - printf 'import {TestAcmeAuthority.HostGlobalPath}\\nimport /opt/selfrun/caddy/apps/*.caddy\\n' > /etc/caddy/Caddyfile");
        }
        else
        {
            lines.Add("  - printf 'import /opt/selfrun/caddy/apps/*.caddy\\n' > /etc/caddy/Caddyfile");
        }
        lines.AddRange(new[]
        {
            "  - chown -R selfrun:selfrun /opt/selfrun/apps /opt/selfrun/logs",
            "  - ufw allow OpenSSH",
            "  - ufw allow 80/tcp",
            "  - ufw allow 443/tcp",
            "  - ufw --force enable",
            "  - systemctl enable --now docker",
            "  - systemctl enable --now caddy",
            "  - caddy validate --config /etc/caddy/Caddyfile",
            "  - systemctl reload caddy"
        });

        return string.Join("\n", lines);
    }

    internal static string BuildWakeCloudInit(string sshPublicKey, string hostEnrollmentScript)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sshPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostEnrollmentScript);
        if (sshPublicKey.Any(char.IsControl))
            throw new ArgumentException("The SSH public key must be a single line.", nameof(sshPublicKey));

        var lines = new List<string>
        {
            "#cloud-config",
            "package_update: false",
            // The SSH module runs before runcmd; enrollment must authenticate the snapshot key before rotating it.
            "ssh_deletekeys: false",
            "users:",
            "  - default",
            "  - name: selfrun",
            "    groups: sudo",
            "    shell: /bin/bash",
            "    sudo: ALL=(ALL) NOPASSWD:ALL",
            "    lock_passwd: true",
            "    ssh_authorized_keys:",
            $"      - '{sshPublicKey.Trim().Replace("'", "''", StringComparison.Ordinal)}'",
            "write_files:",
            $"  - path: {ServerHostKeyEnrollment.ScriptPath}",
            "    owner: root:root",
            "    permissions: '0700'",
            "    content: |"
        };
        lines.AddRange(hostEnrollmentScript.Split('\n')
            .Select(line => line.Length == 0 ? string.Empty : "      " + line));
        lines.Add("runcmd:");
        lines.Add(
            $"  - python3 {ServerHostKeyEnrollment.ScriptPath}; status=$?; rm -f {ServerHostKeyEnrollment.ScriptPath}; cleanup=$?; [ \"$status\" -eq 0 ] || exit \"$status\"; exit \"$cleanup\"");
        return string.Join("\n", lines);
    }

}
