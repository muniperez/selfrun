using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Models;
using Selfrun.Worker.Pipeline.Regional;

namespace Selfrun.Worker.Pipeline.Steps;

public sealed partial class ResolveProvisionServerStep
{
    internal async Task CheckFreshRegionalProviderTargetAsync(RegionalRolloutFence fence, DeploymentTarget snapshot, CancellationToken ct)
    {
        var provider = RegionalProvider(snapshot);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var client = await scope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>()
            .CreateAsync(fence.OrganizationId, snapshot.ProviderAccountId, ct, allowDisabled: false);
        if (client.Provider != provider ||
            await client.FindServerAsync(RegionalServerName(fence, snapshot.TargetId), ct) is not null)
            throw RegionalProvisionError("Fresh staging requires an empty provider target; refusing to adopt an existing server.");
    }

    internal async Task ResolveRegionalAsync(PipelineStepContext context, RegionalRolloutFence fence,
        DeploymentTarget snapshot, CancellationToken ct, bool freshOnly = false)
    {
        var provider = RegionalProvider(snapshot);
        context.Provider = provider;
        context.PlanId = snapshot.PlanId;
        context.ProviderAccountId = snapshot.ProviderAccountId;
        context.ProviderImage = snapshot.Image;
        context.ServerInstanceId = snapshot.TargetId;

        var client = await ResolveClientAsync(context, provider, ct);
        var label = RegionalServerName(fence, snapshot.TargetId);
        var stored = await WithRegionalReservationAsync(fence, snapshot, reserve: false, ct, freshOnly);
        var providerId = stored?.ProviderServerId;
        ProviderServerInfo server;
        if (providerId is not null)
        {
            var status = await client.GetServerStatusAsync(providerId, ct);
            if (status.Status == "not_found" || status.Id != providerId)
                throw RegionalProvisionError("The registered target server is missing; refusing replacement allocation.");
            server = new ProviderServerInfo(providerId, label, status.Ipv4Address ?? "", status.Status, status.Ipv6Address);
        }
        else
        {
            var discovered = await client.FindServerAsync(label, ct);
            if (discovered is not null)
            {
                if (stored is null || !MatchesRegionalIdentity(discovered, label))
                    throw RegionalProvisionError("A provider server conflicts with the target reservation; refusing adoption.");
                server = discovered;
            }
            else
            {
                if (stored is not null)
                    throw RegionalProvisionError("A prior target allocation is unresolved; reconcile its provider inventory before creating another server.");
                if (_options.TestAcme is not null && provider != CloudProvider.Hetzner)
                    throw RegionalProvisionError("Test ACME is limited to the Hetzner simulator.");
                if (string.IsNullOrWhiteSpace(_options.SshPublicKey))
                    throw RegionalProvisionError("The worker has no provisioning SSH public key.");
                await EnsureAllocationEnabledAsync(context, ct);
                await WithRegionalReservationAsync(fence, snapshot, reserve: true, ct, freshOnly);
                try
                {
                    server = await client.CreateServerAsync(new CreateServerRequest(label, snapshot.Sku, snapshot.Region,
                        [], BuildCloudInit(context.OrganizationSlug, context.AppSlug, _options.SshPublicKey, _options.TestAcme, label),
                        new Dictionary<string, string>
                        {
                            ["managed-by"] = "selfrun", ["selfrun-target"] = label,
                            ["customer"] = context.OrganizationSlug, ["app"] = context.AppSlug, ["env"] = "production"
                        },
                        [label, $"selfrun-customer-{context.OrganizationSlug}", $"selfrun-app-{context.AppSlug}", "selfrun-env-production"],
                        Image: snapshot.Image), ct);
                }
                catch (ProviderApiException ex) when (DefaultProviderErrorClassifier.IsDefiniteAllocationRejection(ex))
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
                    {
                        await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
                        var target = await RegionalRolloutState.Targets(db, fence).SingleAsync(x => x.Id == snapshot.TargetId, token);
                        var attempt = await db.ServerInstances.SingleAsync(x => x.Id == target.ServerInstanceId &&
                            x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId, token);
                        if (attempt.ProviderServerId is not null)
                            throw RegionalProvisionError("The target allocation has already been registered.");
                        target.ServerInstanceId = null;
                        db.ServerInstances.Remove(attempt);
                    }, cleanup.Token);
                    throw RegionalProvisionError("The provider rejected the target allocation.");
                }
            }

            if (string.IsNullOrWhiteSpace(server.Id) || !MatchesRegionalIdentity(server, label))
                throw RegionalProvisionError("Provider allocation returned no verified target identity.");
            using var registration = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await SaveRegionalServerAsync(fence, snapshot.TargetId, server, ready: false, registration.Token, acknowledgeAllocation: true);
        }

        server = await WaitForServerReadyAsync(client, server, ct);
        if (!IPAddress.TryParse(server.Ipv4Address, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw RegionalProvisionError("The target server has no valid IPv4 address.");
        var deadline = DateTimeOffset.UtcNow + _options.SshReadyTimeout;
        await WaitForSshAsync(server.Ipv4Address, deadline, ct);
        await SaveRegionalServerAsync(fence, snapshot.TargetId, server, ready: false, ct);
        await TrustFirstHostKeyAsync(context, snapshot.TargetId, server.Ipv4Address, deadline, ct, fence);
        await SaveRegionalServerAsync(fence, snapshot.TargetId, server, ready: true, ct);
        context.ServerIp = server.Ipv4Address;
        context.ServerIpv6 = server.Ipv6Address;
    }

    private static CloudProvider RegionalProvider(DeploymentTarget snapshot) =>
        Enum.TryParse<CloudProvider>(snapshot.ProviderType, true, out var provider) && Enum.IsDefined(provider)
            ? provider : throw RegionalProvisionError("The target has an invalid provider snapshot.");

    private async Task<ServerInstance?> WithRegionalReservationAsync(RegionalRolloutFence fence,
        DeploymentTarget snapshot, bool reserve, CancellationToken ct, bool freshOnly)
    {
        ServerInstance? result = null;
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            if (freshOnly && await db.Deployments.AsNoTracking().AnyAsync(x =>
                    x.AppId == fence.AppId && x.Id != fence.DeploymentId, token))
                throw RegionalProvisionError("Fresh staging requires the sole deployment in the environment.");
            var target = await RegionalRolloutState.Targets(db, fence).SingleAsync(x => x.Id == snapshot.TargetId &&
                x.PlacementId == snapshot.PlacementId && x.Desired, token);
            var current = await RegionalRolloutState.Release(db, fence).SingleAsync(x => x.TargetId == target.Id, token);
            if (snapshot.ProviderAccountId != current.ProviderAccountId || snapshot.ProviderType != current.ProviderType ||
                snapshot.PlanId != current.PlanId || snapshot.Region != current.Region || snapshot.Sku != current.Sku ||
                snapshot.Image != current.Image)
                throw RegionalProvisionError("The target provider reservation changed.");
            if (target.ServerInstanceId is not null)
            {
                if (freshOnly || reserve || target.ServerInstanceId != target.Id)
                    throw RegionalProvisionError("The target already has a server reservation; refusing a second allocation.");
                result = await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == target.Id &&
                    x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId, token);
                if (result.Status == ServerInstance.RetiredStatus ||
                    result.ProviderAccountId != snapshot.ProviderAccountId || result.PlanId != snapshot.PlanId ||
                    !result.Provider.Equals(snapshot.ProviderType, StringComparison.OrdinalIgnoreCase) ||
                    result.Region != snapshot.Region || result.Sku != snapshot.Sku || result.Image != snapshot.Image)
                    throw RegionalProvisionError("The target's server belongs to a different provider reservation.");
                return;
            }
            result = null;
            if (!reserve) return;
            var now = _timeProvider.GetUtcNow();
            db.ServerInstances.Add(new ServerInstance
            {
                Id = target.Id, AppId = fence.AppId, OrganizationId = fence.OrganizationId,
                ProviderAccountId = snapshot.ProviderAccountId, PlanId = snapshot.PlanId, Provider = snapshot.ProviderType.ToLowerInvariant(),
                Region = snapshot.Region, Sku = snapshot.Sku, Image = snapshot.Image,
                Status = "provisioning", BootstrapStatus = "pending", CreatedAt = now, UpdatedAt = now
            });
            target.ServerInstanceId = target.Id;
            target.UpdatedAt = now;
        }, ct);
        return result;
    }

    private Task SaveRegionalServerAsync(RegionalRolloutFence fence, string targetId,
        ProviderServerInfo server, bool ready, CancellationToken ct, bool acknowledgeAllocation = false) =>
        PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            await RegionalRolloutState.RequireCurrentAsync(db, fence, token, allowCancellation: acknowledgeAllocation);
            var target = await RegionalRolloutState.Targets(db, fence)
                .SingleAsync(x => x.Id == targetId && x.ServerInstanceId == targetId && x.Desired, token);
            var row = await db.ServerInstances.SingleAsync(x => x.Id == target.ServerInstanceId &&
                x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId, token);
            if ((row.ProviderServerId is not null && row.ProviderServerId != server.Id) ||
                await db.ServerInstances.AnyAsync(x => x.Id != row.Id && x.Status != ServerInstance.RetiredStatus &&
                    x.ProviderAccountId == row.ProviderAccountId && x.Provider == row.Provider && x.ProviderServerId == server.Id, token) ||
                await db.RuntimeServers.AnyAsync(x => x.ProviderAccountId == row.ProviderAccountId &&
                    x.Provider == row.Provider && x.ProviderServerId == server.Id &&
                    (x.AppId != fence.AppId || x.OrganizationId != fence.OrganizationId), token))
                throw RegionalProvisionError("Provider server identity is registered to another target.");
            row.ProviderServerId = server.Id;
            row.IpAddress = server.Ipv4Address;
            row.Status = ready ? "active" : "provisioning";
            row.BootstrapStatus = ready ? "ready" : "pending";
            row.UpdatedAt = _timeProvider.GetUtcNow();
        }, ct);

    internal async Task RetireRegionalAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct)
    {
        ServerInstance? server = null;
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            var target = await RegionalRolloutState.Targets(db, fence)
                .SingleAsync(x => x.Id == targetId && !x.Desired && x.Status == RegionalTargetStatuses.Draining &&
                    x.ServingDeploymentId == null, token);
            if (target.ServerInstanceId is not null)
                server = await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == target.ServerInstanceId &&
                    x.Id == target.Id && x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId, token);
        }, ct);
        if (server is not null)
        {
            if (server.ProviderServerId is null || server.ProviderAccountId is null)
                throw RegionalProvisionError("The removed target has an unresolved provider allocation; reconcile it before retiring.");
            await using var scope = _scopeFactory.CreateAsyncScope();
            var client = await scope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>()
                .CreateAsync(fence.OrganizationId, server.ProviderAccountId, ct);
            if (!client.Provider.ToString().Equals(server.Provider, StringComparison.OrdinalIgnoreCase))
                throw RegionalProvisionError("The removed target's provider account changed.");
            var status = await client.GetServerStatusAsync(server.ProviderServerId, ct);
            if (status.RawStatus != "404")
            {
                var label = RegionalServerName(fence, targetId);
                var found = await client.FindServerAsync(label, ct);
                if (found?.Id != server.ProviderServerId || !MatchesRegionalIdentity(found, label))
                    throw RegionalProvisionError("The removed target failed provider identity verification; refusing deletion.");
                await client.DeleteServerAsync(server.ProviderServerId, ct);
                status = await client.GetServerStatusAsync(server.ProviderServerId, ct);
                if (status.RawStatus != "404")
                    throw RegionalProvisionError("Provider deletion is not confirmed; retry to verify removal.");
            }
        }
        await PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, token) =>
        {
            await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            var target = await RegionalRolloutState.Targets(db, fence).SingleAsync(x =>
                x.Id == targetId && !x.Desired && x.Status == RegionalTargetStatuses.Draining && x.ServingDeploymentId == null, token);
            if (target.ServerInstanceId != server?.Id)
                throw RegionalProvisionError("The target identity changed during deletion.");
            if (server is not null)
            {
                var row = await db.ServerInstances.SingleAsync(x => x.Id == server.Id && x.ProviderServerId == server.ProviderServerId &&
                    x.ProviderAccountId == server.ProviderAccountId && x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId, token);
                var now = _timeProvider.GetUtcNow();
                row.Status = ServerInstance.RetiredStatus;
                row.UpdatedAt = now;
                var runtimeTokens = await db.RuntimeTokens.Where(x => x.RevokedAt == null &&
                    x.RuntimeServer.AppId == fence.AppId && x.RuntimeServer.OrganizationId == fence.OrganizationId &&
                    x.RuntimeServer.ProviderAccountId == server.ProviderAccountId && x.RuntimeServer.Provider == server.Provider &&
                    x.RuntimeServer.ProviderServerId == server.ProviderServerId).ToListAsync(token);
                foreach (var runtimeToken in runtimeTokens)
                {
                    runtimeToken.RevokedAt = now;
                    runtimeToken.UpdatedAt = now;
                }
            }
            target.Status = RegionalTargetStatuses.Retired;
            target.ServingDeploymentId = null;
            target.Health = RegionalTargetHealth.Unknown;
            target.UpdatedAt = _timeProvider.GetUtcNow();
        }, ct);
    }

    internal static string RegionalServerName(RegionalRolloutFence fence, string targetId) =>
        "selfrun-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{fence.OrganizationId}/{fence.AppId}/{targetId}")))[..32];

    private static bool MatchesRegionalIdentity(ProviderServerInfo server, string label) =>
        server.Name == label && (server.Labels?.GetValueOrDefault("selfrun-target") == label ||
            server.Tags?.Contains(label, StringComparer.Ordinal) == true);

    private static PipelineStepException RegionalProvisionError(string message) => new(FailureCode, message);
}
