using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Power;

namespace Selfrun.Worker.Tests.Power;

public sealed partial class EnvironmentPowerProcessorTests
{
    [Fact]
    public async Task LegacyMinicloudServerIsAdoptedBeforeQuiesceAndSleepsThenWakes()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, operation.Status);
        Assert.Equal(EnvironmentPowerStates.Asleep,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(fixture.Provider.ServerName, fixture.Provider.StoredName);
        Assert.Equal(fixture.Provider.SelfrunLabels, fixture.Provider.StoredLabels);
        Assert.Equal(1, fixture.Events.Count(x => x == "update_identity"));
        AssertBefore(fixture.Events, "update_identity", "quiesce");
        AssertBefore(fixture.Events, "quiesce", "power_off");
        Assert.Equal(ServerProviderIdentityStatuses.Verified,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        var audits = await fixture.Db.AuditEvents.Where(x => x.Action.StartsWith("environment.server_adopt"))
            .Select(x => new { x.Action, x.Details }).ToListAsync();
        Assert.Single(audits, x => x.Action == "environment.server_adoption_requested");
        var adopted = Assert.Single(audits, x => x.Action == "environment.server_adopted");
        Assert.Contains(await LegacyNameAsync(fixture), adopted.Details);
        Assert.Contains("provider-server", adopted.Details);
        Assert.Equal(fixture.Provider.ServerName,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == operation.Id)).ServerName);

        await EnqueueWakeAsync(fixture);
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Events.Count(x => x == "update_identity"));
    }

    [Theory]
    [InlineData("other-name")]
    [InlineData("extra-label")]
    [InlineData("wrong-label")]
    [InlineData("missing-registered-id")]
    [InlineData("selfrun-name-other-id")]
    public async Task MismatchedProviderServerFailsBeforeMutatingAndBlocksSleep(string mismatch)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        switch (mismatch)
        {
            case "other-name":
                fixture.Provider.StoredName = (await LegacyNameAsync(fixture)) + "-other";
                break;
            case "extra-label":
                fixture.Provider.StoredLabels!["owner"] = "someone";
                break;
            case "wrong-label":
                fixture.Provider.StoredLabels!["app"] = "other";
                break;
            case "missing-registered-id":
                fixture.Provider.ServerId = "another-server";
                break;
            case "selfrun-name-other-id":
                fixture.Provider.StoredName = fixture.Provider.ServerName;
                fixture.Provider.StoredLabels = fixture.Provider.SelfrunLabels;
                fixture.Provider.ServerId = "another-server";
                break;
        }

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("provider_server_identity_mismatch", operation.ErrorCode);
        Assert.Null(operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(ServerProviderIdentityStatuses.Mismatch,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.DoesNotContain("update_identity", fixture.Events);
        Assert.DoesNotContain("quiesce", fixture.Events);
        Assert.DoesNotContain("start_services", fixture.Events);
        Assert.DoesNotContain("power_off", fixture.Events);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));
    }

    [Fact]
    public async Task ProviderAccountMismatchFailsWithoutProviderCalls()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        var account = await fixture.Db.ProviderAccounts.SingleAsync();
        fixture.Db.ProviderAccounts.Add(new ProviderAccount
        {
            Id = "another-account",
            OrganizationId = account.OrganizationId,
            Name = "Another Hetzner",
            ProviderType = account.ProviderType,
            CredentialPath = "synthetic/other",
            CredentialGeneration = "test"
        });
        var runtime = await fixture.Db.RuntimeServers.SingleAsync();
        runtime.ProviderAccountId = "another-account";
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_server_registration_invalid", operation.ErrorCode);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(0, fixture.Provider.ProviderCalls);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HalfAppliedIdentityIsAdopted(bool selfrunName)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        if (selfrunName)
            fixture.Provider.StoredName = fixture.Provider.ServerName;
        else
            fixture.Provider.StoredLabels = fixture.Provider.SelfrunLabels;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).Status);
        Assert.Equal(fixture.Provider.ServerName, fixture.Provider.StoredName);
        Assert.Equal(fixture.Provider.SelfrunLabels, fixture.Provider.StoredLabels);
    }

    [Fact]
    public async Task InterruptedAdoptionRetriesWithBackoffAndCompletesOnce()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false, clock: clock);
        await UseLegacyIdentityAsync(fixture);
        fixture.Provider.FailAfterIdentityNameUpdate = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal("preflight", operation.Step);
        Assert.Equal(clock.GetUtcNow() + EnvironmentPowerProcessor.RetryDelay(1), operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.DoesNotContain("quiesce", fixture.Events);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));

        clock.Advance(EnvironmentPowerProcessor.RetryDelay(1));
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).Status);
        Assert.Equal(fixture.Provider.SelfrunLabels, fixture.Provider.StoredLabels);
        var actions = await fixture.Db.AuditEvents.Select(x => x.Action).ToListAsync();
        Assert.Equal(2, actions.Count(x => x == "environment.server_adoption_requested"));
        Assert.Equal(1, actions.Count(x => x == "environment.server_adopted"));
    }

    [Fact]
    public async Task TransientPreflightFailureFailsWithoutMutationAfterMaximumAttempts()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        operation.AttemptCount = 4;
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.FindServerFailure = new HttpRequestException("Synthetic provider outage.");

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Null(operation.NextAttemptAt);
        Assert.Contains("not changed", operation.ErrorMessage);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task ProviderWithoutIdentityUpdatesReportsAdoptionUnsupported()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: false, identityUpdates: false);
        await UseLegacyIdentityAsync(fixture);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("provider_server_adoption_unsupported", operation.ErrorCode);
        Assert.Equal(ServerProviderIdentityStatuses.AdoptionUnsupported,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task StuckRollbackOfUnmutatedServerCompletesWithoutOwnershipThenNextSleepAdopts()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        await MakeStuckRollbackAsync(fixture);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_sleep_failed", operation.ErrorCode);
        Assert.Null(operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(["start_services"], fixture.Events.Distinct());
        Assert.Equal(1, fixture.Provider.ProviderCalls);
        Assert.Null((await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);

        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "next-sleep",
            OrganizationId = operation.OrganizationId,
            EnvironmentId = operation.EnvironmentId,
            Kind = "sleep",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "next-sleep")).Status);
        Assert.Equal(EnvironmentPowerStates.Asleep,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        AssertBefore(fixture.Events, "update_identity", "quiesce");
    }

    [Fact]
    public async Task RollbackOfPoweredOffUnverifiableServerFailsTerminally()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        fixture.Provider.StoredName = "unrelated-server";
        fixture.Provider.ServerRunning = false;
        await MakeStuckRollbackAsync(fixture);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("provider_server_identity_mismatch", operation.ErrorCode);
        Assert.Null(operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.SleepFailed,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.DoesNotContain("power_on", fixture.Events);
        Assert.DoesNotContain("update_identity", fixture.Events);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));
    }

    [Fact]
    public async Task TransientRollbackFailureIsRetriedWithBackoff()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false, clock: clock);
        await MakeStuckRollbackAsync(fixture);
        fixture.Ssh.FailServiceStart = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal("rollback", operation.Step);
        Assert.Equal("environment_sleep_failed", operation.ErrorCode);
        Assert.Equal(clock.GetUtcNow() + EnvironmentPowerProcessor.RetryDelay(operation.AttemptCount),
            operation.NextAttemptAt);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));

        fixture.Ssh.FailServiceStart = false;
        clock.Advance(EnvironmentPowerProcessor.RetryDelay(operation.AttemptCount));
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).Status);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
    }

    [Fact]
    public async Task QuiesceFailureRestartsServicesWithoutProviderCalls()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        fixture.Ssh.FailQuiesce = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(["quiesce", "start_services"], fixture.Events.Distinct());
        // The only provider call is the preflight identity lookup.
        Assert.Equal(1, fixture.Provider.ProviderCalls);
    }

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(6, 480)]
    [InlineData(7, 900)]
    [InlineData(500, 900)]
    public void RetryDelayDoublesAndIsCapped(int attempt, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), EnvironmentPowerProcessor.RetryDelay(attempt));

    [Fact]
    public void LegacyNameMatchesMinicloudFormatAndRejectsOverlongNames()
    {
        Assert.Equal("minicloud-muniperez-production-agencycore",
            ManagedServerName.LegacyMinicloudForApp("muniperez", "agencycore"));
        Assert.Null(ManagedServerName.LegacyMinicloudForApp(new string('a', 30), new string('b', 30)));
    }

    private static async Task<string> LegacyNameAsync(Fixture fixture) =>
        ManagedServerName.LegacyMinicloudForApp(
            (await fixture.Db.Organizations.SingleAsync()).Slug, (await fixture.Db.Apps.SingleAsync()).Slug)!;

    private static async Task UseLegacyIdentityAsync(Fixture fixture)
    {
        fixture.Provider.StoredName = await LegacyNameAsync(fixture);
        fixture.Provider.StoredLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app"] = (await fixture.Db.Apps.SingleAsync()).Slug,
            ["customer"] = (await fixture.Db.Organizations.SingleAsync()).Slug,
            ["env"] = "production",
            ["managed-by"] = "minicloud"
        };
    }

    private static async Task MakeStuckRollbackAsync(Fixture fixture)
    {
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        operation.Step = "rollback";
        operation.AttemptCount = 40;
        operation.ErrorCode = "environment_sleep_failed";
        operation.ErrorMessage = "Sleep failed and the worker is restoring service.";
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        settings.PowerState = EnvironmentPowerStates.SleepFailed;
        await fixture.Db.SaveChangesAsync();
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan by) => current += by;
    }
}
