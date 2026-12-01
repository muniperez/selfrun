using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public sealed class ManagedDomainDnsOwnershipService(SelfrunDbContext db)
{
    /// <summary>Re-reads the exact binding and owner; callers must hold the app row mutation lock.</summary>
    public async Task<Domain?> FindCurrentOwnedBindingAsync(
        string bindingId,
        string appId,
        string organizationId,
        string hostname,
        CancellationToken cancellationToken)
    {
        var binding = await db.Domains.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == bindingId &&
                x.AppId == appId &&
                x.OrganizationId == organizationId, cancellationToken);
        if (binding is null ||
            binding.Kind != DomainBindingService.KindSelfrunSubdomain ||
            !string.Equals(binding.Hostname, hostname, StringComparison.Ordinal))
        {
            return null;
        }

        var owner = await db.Domains.AsNoTracking()
            .Where(x => x.Hostname == hostname)
            .Select(x => new { x.Id, x.AppId, x.OrganizationId, x.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is null ||
            owner.Id != binding.Id ||
            owner.AppId != appId ||
            owner.OrganizationId != organizationId ||
            owner.Kind != DomainBindingService.KindSelfrunSubdomain)
        {
            return null;
        }

        return binding;
    }
}
