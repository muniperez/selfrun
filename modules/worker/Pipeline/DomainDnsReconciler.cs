using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Pipeline;

public sealed class DomainDnsReconciler(
    SelfrunDbContext db, ICloudflareDnsClient dns, TimeProvider timeProvider, ILogger<DomainDnsReconciler> logger,
    DeploymentPreparationService preparations,
    ManagedDomainDnsOwnershipService dnsOwnership,
    IOptions<ManagedDomainOptions>? managedDomains = null)
{
    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var candidates = await db.Domains
            .Where(d => d.Kind == DomainBindingService.KindSelfrunSubdomain &&
                d.Status != DomainBindingService.StatusDisabled && d.App.DeletionStatus == null &&
                !db.RegionalHostnameRoutes.Any(route => route.Hostname == d.Hostname) &&
                !db.EnvironmentTargets.Any(target => target.AppId == d.AppId) &&
                (!db.EnvironmentSleepSettings.Any(settings => settings.EnvironmentId == d.AppId) ||
                 db.EnvironmentSleepSettings.Any(settings => settings.EnvironmentId == d.AppId &&
                     settings.PowerState == EnvironmentPowerStates.Awake)) &&
                (d.TargetIp == null || d.DnsStatus != DomainBindingService.DnsVerified))
            .OrderBy(d => d.Id).Take(100).ToListAsync(cancellationToken);
        foreach (var domain in candidates)
        {
            await ReconcileCandidateAsync(domain, cancellationToken);
        }
    }

    public async Task ReconcileCandidateAsync(Domain domain, CancellationToken cancellationToken)
    {
        var options = managedDomains?.Value ?? new();
        var bindingId = domain.Id;
        var appId = domain.AppId;
        var organizationId = domain.OrganizationId;
        var hostname = domain.Hostname;
        var serviceName = domain.ServiceName;
        var kind = domain.Kind;
        if (!options.Contains(hostname))
            return;

        try
        {
            await preparations.LockedAsync(appId, async () =>
            {
                await db.Entry(domain).ReloadAsync(cancellationToken);
                if (db.Entry(domain).State == EntityState.Detached ||
                    domain.Id != bindingId ||
                    domain.AppId != appId ||
                    domain.OrganizationId != organizationId ||
                    domain.Hostname != hostname ||
                    domain.ServiceName != serviceName ||
                    domain.Kind != kind ||
                    domain.Kind != DomainBindingService.KindSelfrunSubdomain ||
                    domain.Status == DomainBindingService.StatusDisabled ||
                    await db.RegionalHostnameRoutes.AnyAsync(route => route.Hostname == hostname, cancellationToken) ||
                    await db.EnvironmentTargets.AnyAsync(target => target.AppId == appId, cancellationToken) ||
                    await db.Apps.AnyAsync(app => app.Id == appId && app.DeletionStatus != null, cancellationToken) ||
                    await db.EnvironmentSleepSettings.AnyAsync(settings =>
                        settings.EnvironmentId == appId && settings.PowerState != EnvironmentPowerStates.Awake,
                        cancellationToken) ||
                    await db.Deployments.AnyAsync(d => d.AppId == appId && d.OwnershipToken != null, cancellationToken))
                {
                    return true;
                }

                var servers = await db.ServerInstances.AsNoTracking()
                    .Where(s => s.AppId == appId && s.OrganizationId == organizationId &&
                        s.Status != ServerInstance.RetiredStatus)
                    .ToListAsync(cancellationToken);
                if (servers.Count != 1 || string.IsNullOrWhiteSpace(servers[0].ProviderServerId) ||
                    !IPAddress.TryParse(servers[0].IpAddress, out _))
                {
                    return true;
                }
                var server = servers[0];
                if (await db.ServerInstances.AnyAsync(s => s.ProviderAccountId == server.ProviderAccountId &&
                        s.Provider.ToLower() == server.Provider.ToLower() && s.ProviderServerId == server.ProviderServerId &&
                        (s.AppId != appId || s.OrganizationId != organizationId), cancellationToken) ||
                    await db.RuntimeServers.AnyAsync(s => s.ProviderAccountId == server.ProviderAccountId &&
                        s.Provider.ToLower() == server.Provider.ToLower() && s.ProviderServerId == server.ProviderServerId &&
                        (s.AppId != appId || s.OrganizationId != organizationId), cancellationToken))
                {
                    return true;
                }
                var services = await new DeploymentServiceSetService().BuildActiveServicesAsync(db, appId, cancellationToken);
                if (!services.Any(s => s.Name == serviceName && s.Public))
                    return true;

                var currentBinding = await dnsOwnership.FindCurrentOwnedBindingAsync(
                    bindingId, appId, organizationId, hostname, cancellationToken);
                if (currentBinding is null || currentBinding.Status == DomainBindingService.StatusDisabled)
                    return true;

                if (options.ManageDnsRecords)
                    await dns.UpsertDnsRecordAsync(hostname, server.IpAddress!, cancellationToken);
                await dns.WaitForPropagationAsync(hostname, server.IpAddress!, TimeSpan.FromSeconds(30), cancellationToken);
                await db.Entry(domain).ReloadAsync(cancellationToken);
                if (db.Entry(domain).State == EntityState.Detached ||
                    domain.AppId != appId || domain.OrganizationId != organizationId ||
                    domain.Hostname != hostname || domain.ServiceName != serviceName ||
                    domain.Status == DomainBindingService.StatusDisabled ||
                    await db.Deployments.AnyAsync(d => d.AppId == appId && d.OwnershipToken != null, cancellationToken) ||
                    !await db.ServerInstances.AnyAsync(s => s.Id == server.Id && s.AppId == appId &&
                        s.OrganizationId == organizationId && s.ProviderAccountId == server.ProviderAccountId &&
                        s.ProviderServerId == server.ProviderServerId && s.IpAddress == server.IpAddress, cancellationToken))
                {
                    return true;
                }

                domain.TargetIp = server.IpAddress;
                domain.DnsStatus = DomainBindingService.DnsVerified;
                domain.UpdatedAt = timeProvider.GetUtcNow();
                return true;
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("DNS reconciliation failed for binding {BindingId}; retrying on the next pass. Failure type: {FailureType}",
                domain.Id, ex.GetType().Name);
        }
    }
}

public sealed class DomainDnsWorker(IServiceScopeFactory scopes, ILogger<DomainDnsWorker> logger, MaintenanceParticipant? maintenance = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Managed DNS changes originate external writes, so they pause while maintenance holds the fence.
                Func<CancellationToken, Task> pass = async ct =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<DomainDnsReconciler>().ReconcileAsync(ct);
                };
                if (maintenance is null) await pass(stoppingToken);
                else await maintenance.RunActivityAsync("managed_dns_reconcile", requireOpen: true, pass, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Domain DNS pass failed; retrying. Failure type: {FailureType}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
