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
        if (!_options.ManageDnsRecords ||
            binding.Kind != DomainBindingService.KindSelfrunSubdomain ||
            !_options.Contains(binding.Hostname))
        {
            return true;
        }

        var owner = await db.Domains.AsNoTracking()
            .Where(x => x.Hostname == binding.Hostname)
            .Select(x => new { x.Id, x.AppId, x.OrganizationId, x.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is null ||
            owner.Id != binding.Id ||
            owner.AppId != binding.AppId ||
            owner.OrganizationId != binding.OrganizationId ||
            owner.Kind != DomainBindingService.KindSelfrunSubdomain)
        {
            return false;
        }

        await dns.DeleteDnsRecordsAsync(binding.Hostname, cancellationToken);
        return true;
    }
}
