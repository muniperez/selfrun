using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Common.Services;

public sealed class ManagedDomainDnsCleanupService(
    SelfrunDbContext db,
    ICloudflareDnsClient dns,
    ManagedDomainDnsOwnershipService ownership,
    IOptions<ManagedDomainOptions> options,
    IServiceScopeFactory? scopeFactory = null)
{
    private readonly ManagedDomainOptions _options = options.Value;
    private readonly IServiceScopeFactory? _scopeFactory = scopeFactory;

    public async Task<bool> RemoveIfOwnedAsync(Domain binding, CancellationToken cancellationToken)
    {
        if (!_options.ManageDnsRecords)
            return true;

        var currentBinding = await db.Domains.AsNoTracking()
            .Where(x => x.Id == binding.Id && x.AppId == binding.AppId &&
                x.OrganizationId == binding.OrganizationId)
            .Select(x => new { x.Id, x.AppId, x.OrganizationId, x.Kind, x.Hostname })
            .SingleOrDefaultAsync(cancellationToken);
        if (currentBinding is null)
            return false;
        if (await db.RegionalHostnameRoutes.AnyAsync(x => x.Hostname == currentBinding.Hostname, cancellationToken))
            return false;

        if (currentBinding.Kind != DomainBindingService.KindSelfrunSubdomain ||
            !_options.Contains(currentBinding.Hostname))
        {
            return true;
        }

        var ownedBinding = await ownership.FindCurrentOwnedBindingAsync(
            currentBinding.Id, currentBinding.AppId, currentBinding.OrganizationId,
            currentBinding.Hostname, cancellationToken);
        if (ownedBinding is null)
            return false;

        await dns.DeleteDnsRecordsAsync(ownedBinding.Hostname, cancellationToken);
        return true;
    }

    public async Task MarkPendingForReconciliationAsync(
        IReadOnlyCollection<ManagedDomainDnsBindingIdentity> bindings,
        CancellationToken cancellationToken)
    {
        if (bindings.Count == 0)
            return;
        if (_scopeFactory is null)
            throw new InvalidOperationException("A fresh database scope is required to persist DNS recovery after rollback.");

        foreach (var group in bindings.Distinct().GroupBy(binding => binding.AppId))
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var recoveryDb = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var preparations = scope.ServiceProvider.GetRequiredService<DeploymentPreparationService>();
            var recoveryOwnership = scope.ServiceProvider.GetRequiredService<ManagedDomainDnsOwnershipService>();
            await preparations.LockedAsync(group.Key, async () =>
            {
                foreach (var identity in group)
                {
                    var binding = await recoveryDb.Domains.SingleOrDefaultAsync(x =>
                        x.Id == identity.Id &&
                        x.AppId == identity.AppId &&
                        x.OrganizationId == identity.OrganizationId &&
                        x.Hostname == identity.Hostname,
                        cancellationToken);
                    if (binding is null ||
                        await recoveryOwnership.FindCurrentOwnedBindingAsync(
                            identity.Id, identity.AppId, identity.OrganizationId,
                            identity.Hostname, cancellationToken) is null)
                    {
                        continue;
                    }

                    binding.DnsStatus = DomainBindingService.DnsPending;
                    binding.TargetIp = null;
                    binding.UpdatedAt = DateTimeOffset.UtcNow;
                }

                return true;
            }, cancellationToken);
        }
    }
}
