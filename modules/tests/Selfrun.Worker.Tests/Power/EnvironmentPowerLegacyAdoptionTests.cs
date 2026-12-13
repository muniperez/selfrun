using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Power;

namespace Selfrun.Worker.Tests.Power;

public sealed partial class EnvironmentPowerProcessorTests
{
    [Fact]
    public async Task MinicloudServerIsRefusedAtPreflightWithoutChangingServicesOrServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        var legacyName = fixture.Provider.StoredName;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_runtime_layout_unsupported", operation.ErrorCode);
        Assert.Contains("Reprovision", operation.ErrorMessage);
        Assert.Null(operation.NextAttemptAt);
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal("environment_runtime_layout_unsupported", settings.LastErrorCode);
        Assert.Equal(ServerProviderIdentityStatuses.MinicloudRuntime,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.Equal(legacyName, fixture.Provider.StoredName);
        Assert.DoesNotContain("update_identity", fixture.Events);
        Assert.DoesNotContain("quiesce", fixture.Events);
        Assert.Empty(fixture.Ssh.Commands);
        Assert.False(await fixture.Db.AuditEvents.AnyAsync(x => x.Action.StartsWith("environment.server_adopt")));

        // The recorded layout refuses later sleeps before any provider call.
        var calls = fixture.Provider.ProviderCalls;
        await AddSleepOperationAsync(fixture, "next-sleep");
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal("environment_runtime_layout_unsupported",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "next-sleep")).ErrorCode);
        Assert.Equal(calls, fixture.Provider.ProviderCalls);
        Assert.Empty(fixture.Ssh.Commands);
    }

    [Fact]
    public async Task ServerRenamedByEarlierAdoptionIsRefusedWithoutProviderCalls()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var server = await fixture.Db.ServerInstances.SingleAsync();
        server.ProviderIdentityStatus = ServerProviderIdentityStatuses.MinicloudRuntime;
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_runtime_layout_unsupported", operation.ErrorCode);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(ServerProviderIdentityStatuses.MinicloudRuntime,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.Equal(0, fixture.Provider.ProviderCalls);
        Assert.Empty(fixture.Events);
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
    public async Task HalfAppliedIdentityIsRecognizedAsMinicloudRuntime(bool selfrunName)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        if (selfrunName)
            fixture.Provider.StoredName = fixture.Provider.ServerName;
        else
            fixture.Provider.StoredLabels = fixture.Provider.SelfrunLabels;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal("environment_runtime_layout_unsupported",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).ErrorCode);
        Assert.Equal(ServerProviderIdentityStatuses.MinicloudRuntime,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.DoesNotContain("update_identity", fixture.Events);
        Assert.Empty(fixture.Ssh.Commands);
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
    public async Task StuckRollbackOnMinicloudServerCompletesWithoutSshAndBlocksLaterSleep()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await UseLegacyIdentityAsync(fixture);
        await MakeStuckRollbackAsync(fixture);
        var legacyName = fixture.Provider.StoredName;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_runtime_layout_unsupported", operation.ErrorCode);
        Assert.Contains("before the environment services were changed", operation.ErrorMessage);
        Assert.Null(operation.NextAttemptAt);
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal("environment_runtime_layout_unsupported", settings.LastErrorCode);
        Assert.Equal(ServerProviderIdentityStatuses.MinicloudRuntime,
            (await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
        Assert.Equal(legacyName, fixture.Provider.StoredName);
        Assert.DoesNotContain("update_identity", fixture.Events);
        Assert.DoesNotContain("power_on", fixture.Events);
        Assert.Empty(fixture.Ssh.Commands);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));

        await AddSleepOperationAsync(fixture, "next-sleep");
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal("environment_runtime_layout_unsupported",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "next-sleep")).ErrorCode);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Empty(fixture.Ssh.Commands);
    }

    [Theory]
    [InlineData("rollback")]
    [InlineData("rollback_services")]
    public async Task RollbackOnRecordedMinicloudServerLeavesServicesUntouched(string step)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await MakeStuckRollbackAsync(fixture, step);
        var server = await fixture.Db.ServerInstances.SingleAsync();
        server.ProviderIdentityStatus = ServerProviderIdentityStatuses.MinicloudRuntime;
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_runtime_layout_unsupported", operation.ErrorCode);
        Assert.Null(operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Empty(fixture.Ssh.Commands);
        Assert.DoesNotContain("power_on", fixture.Events);
        Assert.DoesNotContain("update_identity", fixture.Events);
    }

    [Fact]
    public async Task RollbackOnPoweredOffMinicloudServerFailsForOperatorAttention()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await MakeStuckRollbackAsync(fixture);
        var server = await fixture.Db.ServerInstances.SingleAsync();
        server.ProviderIdentityStatus = ServerProviderIdentityStatuses.MinicloudRuntime;
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.ServerRunning = false;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_runtime_layout_unsupported", operation.ErrorCode);
        Assert.Null(operation.NextAttemptAt);
        Assert.Equal(EnvironmentPowerStates.SleepFailed,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.DoesNotContain("power_on", fixture.Events);
        Assert.Empty(fixture.Ssh.Commands);
        Assert.False(await fixture.Processor.ProcessNextAsync(default));
    }

    [Fact]
    public async Task StuckRollbackOnSelfrunServerStillRestartsServices()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await MakeStuckRollbackAsync(fixture);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_sleep_failed", operation.ErrorCode);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Contains("start_services", fixture.Events);
        Assert.Null((await fixture.Db.ServerInstances.SingleAsync()).ProviderIdentityStatus);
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

    private static async Task AddSleepOperationAsync(Fixture fixture, string id)
    {
        var operation = await fixture.Db.EnvironmentPowerOperations.FirstAsync();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = id,
            OrganizationId = operation.OrganizationId,
            EnvironmentId = operation.EnvironmentId,
            Kind = "sleep",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
    }

    private static async Task MakeStuckRollbackAsync(Fixture fixture, string step = "rollback")
    {
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        operation.Step = step;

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
