using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Auth;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Power;

namespace Selfrun.Worker.Tests.Power;

public sealed partial class EnvironmentPowerProcessorTests
{
    [Fact]
    public async Task DeploymentWakeQueuedDuringRolledBackSleepCompletesWithoutFailingDeployment()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        fixture.Provider.AfterSnapshotCreated = async () =>
        {
            await using var admission = fixture.Harness.CreateDbContext();
            var app = await admission.Apps.SingleAsync();
            var actor = new ActorIdentity("api_key", null, "key", app.OrganizationId, new HashSet<string>());
            await CreatePreparations(admission).LockedAsync(app.Id, async () =>
            {
                Assert.Equal(EnvironmentPowerStates.Sleeping,
                    (await admission.EnvironmentSleepSettings.SingleAsync()).PowerState);
                var now = DateTimeOffset.UtcNow;
                admission.Deployments.Add(new Deployment
                {
                    Id = "deployment-during-sleep",
                    AppId = app.Id,
                    OrganizationId = app.OrganizationId,
                    Database = DatabaseMode.None,
                    Status = DeploymentStatus.Queued,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                await CreateWakePolicy(admission).EnsureWakeForDeploymentAsync(
                    app, actor, "deployment-during-sleep", default);
                return true;
            }, default);
            throw new InvalidOperationException("Synthetic failure after deployment wake admission");
        };

        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.True(fixture.Provider.ServerRunning);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);

        Assert.False(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var wake = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        var deployment = await fixture.Db.Deployments.SingleAsync(x => x.Id == "deployment-during-sleep");
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, wake.Status);
        Assert.Null(wake.ErrorCode);
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal(DeploymentStatus.Queued, deployment.Status);
        Assert.Null(deployment.FailureCode);
        Assert.DoesNotContain("restore_server", fixture.Events);
        Assert.DoesNotContain("delete_server", fixture.Events);
        Assert.True(fixture.Provider.ServerRunning);
        Assert.Contains(await fixture.Db.AuditEvents.ToListAsync(),
            x => x.Action == "environment.wake_skipped" && x.Details == wake.Id);
    }

    [Fact]
    public async Task RequestedKeepAwakeSurvivesWakeFromSleep()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        DateTimeOffset requestedAt;
        await using (var admission = fixture.Harness.CreateDbContext())
        {
            var app = await admission.Apps.SingleAsync();
            var actor = new ActorIdentity("api_key", null, "key", app.OrganizationId, new HashSet<string>());
            requestedAt = DateTimeOffset.UtcNow;
            var wake = await CreatePreparations(admission).LockedAsync(app.Id,
                () => CreateWakePolicy(admission).RequestWakeAsync(app, actor, 1_440, default), default);
            Assert.NotNull(wake);
            await admission.SaveChangesAsync();
        }

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal(120, settings.SleepAfterMinutes);
        Assert.NotNull(settings.KeepAwakeUntil);
        Assert.True(settings.KeepAwakeUntil >= requestedAt.AddMinutes(1_440));

        var idleClock = new FixedTimeProvider(settings.LastActivityAt!.Value.AddMinutes(121));
        Assert.Equal(0, await new EnvironmentIdleSweepProcessor(fixture.Db, new IdGenerator(), idleClock)
            .SweepDueAsync(default));
        var expiredClock = new FixedTimeProvider(settings.KeepAwakeUntil!.Value.AddMinutes(1));
        Assert.Equal(1, await new EnvironmentIdleSweepProcessor(fixture.Db, new IdGenerator(), expiredClock)
            .SweepDueAsync(default));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
