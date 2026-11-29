using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Common.Services;

public sealed class ManagedDomainDnsCleanupService(
    SelfrunDbContext db,
    ICloudflareDnsClient dns,
    IOptions<ManagedDomainOptions> options)
{
    private readonly ManagedDomainOptions _options = options.Value;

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

        if (currentBinding.Kind != DomainBindingService.KindSelfrunSubdomain ||
            !_options.Contains(currentBinding.Hostname))
        {
            return true;
        }

        var owner = await db.Domains.AsNoTracking()
            .Where(x => x.Hostname == currentBinding.Hostname)
            .Select(x => new { x.Id, x.AppId, x.OrganizationId, x.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is null ||
            owner.Id != currentBinding.Id ||
            owner.AppId != currentBinding.AppId ||
            owner.OrganizationId != currentBinding.OrganizationId ||
            owner.Kind != DomainBindingService.KindSelfrunSubdomain)
        {
            return false;
        }

        await dns.DeleteDnsRecordsAsync(currentBinding.Hostname, cancellationToken);
        return true;
    }
}
