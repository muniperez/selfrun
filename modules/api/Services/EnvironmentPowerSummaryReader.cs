using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Api.Services;

public sealed record EnvironmentPowerSummary(string EnvironmentId, string State);

public sealed class EnvironmentPowerSummaryReader(SelfrunDbContext db)
{
    public Task<List<EnvironmentPowerSummary>> ReadAsync(string applicationId, string organizationId, CancellationToken ct) =>
        (from env in db.Apps.AsNoTracking()
         where env.ApplicationId == applicationId && env.OrganizationId == organizationId &&
               env.EnvironmentKind != EnvironmentKinds.Internal
         join settings in db.EnvironmentSleepSettings.AsNoTracking()
             on env.Id equals settings.EnvironmentId into sleep
         from settings in sleep.DefaultIfEmpty()
         select new EnvironmentPowerSummary(env.Id, settings.PowerState ?? EnvironmentPowerStates.Awake))
        .ToListAsync(ct);
}
