using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Auth;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Power;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Tests.Power;

public sealed class EnvironmentPowerProcessorTests
{
    [Fact]
    public async Task SleepsInSafeOrderAndKeepsOnlyTheNewCurrentSnapshot()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: true);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        var oldSnapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == "old-operation");
        var newSnapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == operation.Id);
        Assert.Equal(EnvironmentPowerStates.Asleep, settings.PowerState);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, operation.Status);
        Assert.Equal(EnvironmentSnapshotStatuses.Deleted, oldSnapshot.Status);
        Assert.Equal(EnvironmentSnapshotStatuses.Current, newSnapshot.Status);
        Assert.Equal(ServerInstance.RetiredStatus, (await fixture.Db.ServerInstances.SingleAsync()).Status);
        Assert.Null((await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId);

        AssertBefore(fixture.Events, "quiesce", "power_off");
        AssertBefore(fixture.Events, "power_off", "create_snapshot");
        AssertBefore(fixture.Events, "create_snapshot", "delete_snapshot:old-image");
        AssertBefore(fixture.Events, "delete_snapshot:old-image", "dns:app.example.apps.example.com");
        AssertBefore(fixture.Events, "dns:app.example.apps.example.com", "delete_server");
    }

    [Fact]
    public async Task DnsFailureLeavesPoweredOffServerForIdempotentRetry()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        fixture.Dns.Fail = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.True(operation.Status == EnvironmentPowerOperationStatuses.Queued,
            $"{operation.ErrorCode}: {operation.ErrorMessage}");
        Assert.Equal("remove_dns", operation.Step);
        Assert.Equal(EnvironmentPowerStates.SleepFailed,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.False(fixture.Provider.ServerRunning);
        Assert.True(fixture.Provider.ServerExists);
        Assert.DoesNotContain("delete_server", fixture.Events);
        Assert.Contains("dns:app.example.apps.example.com", fixture.Events);

        fixture.Dns.Fail = false;
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).Status);
        Assert.Equal(EnvironmentPowerStates.Asleep,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.False(fixture.Provider.ServerExists);
        Assert.Equal(2, fixture.Dns.Deleted.Count);
    }

    [Fact]
    public async Task SnapshotFailureRestoresServicesAndRetainsServerAndPreviousSnapshot()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: true);
        fixture.Provider.FailSnapshotCreation = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.True(fixture.Provider.ServerExists);
        Assert.True(fixture.Provider.ServerRunning);
        Assert.DoesNotContain("delete_server", fixture.Events);
        Assert.DoesNotContain("delete_snapshot:old-image", fixture.Events);
        Assert.Contains("start_services", fixture.Events);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == "old-operation")).Status);
    }

    [Fact]
    public async Task MalformedSshPlacementMetadataRollsBackBeforeDeletingServer()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: false, sshReferences: "[");

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.True(fixture.Provider.ServerExists);
        Assert.True(fixture.Provider.ServerRunning);
        Assert.DoesNotContain("create_snapshot", fixture.Events);
        Assert.DoesNotContain("delete_server", fixture.Events);
        Assert.Contains("start_services", fixture.Events);
    }

    [Fact]
    public async Task ExplicitWakeCancelsQueuedSleepBeforeQuiescingServices()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        settings.KeepAwakeUntil = DateTimeOffset.UtcNow.AddMinutes(45);
        await fixture.Db.SaveChangesAsync();

        Assert.False(await fixture.Processor.ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(EnvironmentPowerOperationStatuses.Cancelled, operation.Status);
        Assert.Equal("completed", operation.Step);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task RetainedAddressIsVerifiedBeforeDeletingTheServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.True(operation.Status == EnvironmentPowerOperationStatuses.Completed,
            $"{operation.ErrorCode}: {operation.ErrorMessage}");
        AssertBefore(fixture.Events, "preserve_address", "delete_server");
        Assert.Empty(fixture.Dns.Deleted);
        Assert.Equal(EnvironmentRetainedAddressStates.Unassigned,
            (await fixture.Db.EnvironmentRetainedAddresses.SingleAsync()).State);
        Assert.False(fixture.Provider.ServerExists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingAddressNeverReachesProviderDuringPowerOperations(bool wake)
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        if (wake)
        {
            Assert.True(await fixture.Processor.ProcessNextAsync(default));
            fixture.Db.ChangeTracker.Clear();
            fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
            {
                Id = "wake-operation", OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
                EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id, Kind = "wake", Trigger = "manual_cli",
                Status = EnvironmentPowerOperationStatuses.Queued,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        var address = await fixture.Db.EnvironmentRetainedAddresses.SingleAsync();
        address.ProviderAddressId = "pending:intent";
        address.Ipv4 = "pending:intent";
        await fixture.Db.SaveChangesAsync();
        var eventCount = fixture.Events.Count;
        if (wake)
            Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        else
            Assert.True(await fixture.Processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == (wake ? "wake" : "sleep"));
        Assert.Equal(wake ? EnvironmentPowerOperationStatuses.Failed : EnvironmentPowerOperationStatuses.Queued, operation.Status);
        var newEvents = fixture.Events.Skip(eventCount);
        Assert.DoesNotContain("preserve_address", newEvents);
        Assert.DoesNotContain("delete_server", newEvents);
        Assert.DoesNotContain("restore_server_start", newEvents);
        Assert.DoesNotContain("assign_address", newEvents);
    }

    [Fact]
    public async Task WakeRestoresServerStartsServicesAndPublishesManagedDnsBeforeCompleting()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "wake-operation",
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        var wake = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        var server = await fixture.Db.ServerInstances.SingleAsync();
        var runtime = await fixture.Db.RuntimeServers.SingleAsync();
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, wake.Status);
        Assert.Equal("restored-server", server.ProviderServerId);
        Assert.Equal("203.0.113.21", server.IpAddress);
        Assert.Equal(server.ProviderServerId, runtime.ProviderServerId);
        AssertBefore(fixture.Events, "restore_server", "start_services");
        AssertBefore(fixture.Events, "start_services", "dns_upsert:app.example.apps.example.com");
        AssertBefore(fixture.Events, "dns_upsert:app.example.apps.example.com", "dns_propagated:app.example.apps.example.com");
    }

    [Fact]
    public async Task WakeReattachesRetainedAddressBeforeStartingServices()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "wake-operation",
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        AssertBefore(fixture.Events, "assign_address", "start_services");
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned,
            (await fixture.Db.EnvironmentRetainedAddresses.SingleAsync()).State);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
    }

    [Fact]
    public async Task WakeRetriesDnsWithoutCreatingADuplicateRestoredServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "wake-operation",
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Dns.Fail = true;
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
        Assert.Equal("publish_dns",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Step);
        fixture.Dns.Fail = false;

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        Assert.Equal(1, fixture.Events.Count(x => x == "restore_server"));
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
    }

    [Fact]
    public async Task WakeAdoptsServerAfterRestoreResponseIsLost()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "wake-operation",
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.FailAfterRestoreCreation = true;
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal("restore_pending",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Step);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        Assert.Equal(1, fixture.Events.Count(x => x == "restore_server"));
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
    }

    [Fact]
    public async Task WakeWaitsForActiveSleepToCommitBeforeRestoring()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "wake-operation",
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.False(await wakeProcessor.ProcessNextAsync(default));
        Assert.DoesNotContain("restore_server", fixture.Events);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        AssertBefore(fixture.Events, "delete_server", "restore_server");
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
    }

    [Fact]
    public async Task StaleOwnerCannotAdvanceAfterSnapshotCreation()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        fixture.Provider.AfterSnapshotCreated = async () =>
        {
            await using var competingDb = fixture.Harness.CreateDbContext();
            var operation = await competingDb.EnvironmentPowerOperations.SingleAsync();
            operation.OwnershipToken = "new-owner";
            operation.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
            await competingDb.SaveChangesAsync();
        };

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operationRow = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal("new-owner", operationRow.OwnershipToken);
        Assert.Equal("snapshot", operationRow.Step);
        Assert.DoesNotContain("delete_server", fixture.Events);
        Assert.Empty(fixture.Dns.Deleted);
        Assert.True(fixture.Provider.ServerExists);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WakeAdmissionAndDeletionShareEnvironmentLock(
        bool wakeFirst, bool deleteLeafOnly)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: true);
        var app = await fixture.Db.Apps.SingleAsync();
        app.ApplicationId = "application";
        app.EnvironmentName = "production";
        var sleep = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        sleep.Status = EnvironmentPowerOperationStatuses.Completed;
        (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState = EnvironmentPowerStates.Asleep;
        (await fixture.Db.ServerInstances.SingleAsync()).Status = ServerInstance.RetiredStatus;
        (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId = null;
        fixture.Db.Applications.Add(new SelfrunApplication
        {
            Id = "application",
            OrganizationId = app.OrganizationId,
            Name = "App",
            Slug = "app",
            NormalizedSlug = "app"
        });
        await fixture.Db.SaveChangesAsync();

        var principal = new ControlPlanePrincipal("api_key", null, "key", app.OrganizationId,
            new HashSet<string> { ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate });
        if (wakeFirst)
        {
            await using var wakeDb = fixture.Harness.CreateDbContext();
            var preparations = CreatePreparations(wakeDb);
            var policy = CreateWakePolicy(wakeDb);
            var actor = new ActorIdentity("api_key", null, "key", app.OrganizationId, new HashSet<string>());
            var wake = await preparations.LockedAsync(app.Id, async () =>
            {
                var current = await wakeDb.Apps.SingleAsync(x => x.Id == app.Id);
                return await policy.RequestWakeAsync(current, actor, null, default);
            }, default);
            Assert.NotNull(wake);

            await using var deletionDb = fixture.Harness.CreateDbContext();
            var deletion = CreateDeletionService(deletionDb);
            var result = deleteLeafOnly
                ? await deletion.RequestEnvironmentDeletionAsync(principal, "application", app.Id, "production", default)
                : await deletion.RequestApplicationDeletionAsync(principal, "application", "app", default);
            Assert.Equal(409, result?.Status);
            Assert.Equal("environment_power_busy", result?.Code);
            Assert.Null((await deletionDb.Apps.SingleAsync()).DeletionStatus);
            Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
                (await deletionDb.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        }
        else
        {
            await using var deletionDb = fixture.Harness.CreateDbContext();
            var deletion = CreateDeletionService(deletionDb);
            var result = deleteLeafOnly
                ? await deletion.RequestEnvironmentDeletionAsync(principal, "application", app.Id, "production", default)
                : await deletion.RequestApplicationDeletionAsync(principal, "application", "app", default);
            Assert.Null(result);
            Assert.Equal("queued", (await deletionDb.Apps.SingleAsync()).DeletionStatus);

            await using var wakeDb = fixture.Harness.CreateDbContext();
            var preparations = CreatePreparations(wakeDb);
            var policy = CreateWakePolicy(wakeDb);
            var actor = new ActorIdentity("api_key", null, "key", app.OrganizationId, new HashSet<string>());
            var error = await Assert.ThrowsAsync<EnvironmentSleepException>(() =>
                preparations.LockedAsync(app.Id, async () =>
                {
                    var current = await wakeDb.Apps.SingleAsync(x => x.Id == app.Id);
                    return await policy.RequestWakeAsync(current, actor, null, default);
                }, default));
            Assert.Equal("app_deleting", error.Code);
            Assert.DoesNotContain(await wakeDb.EnvironmentPowerOperations.ToListAsync(),
                operation => operation.Kind == "wake");
            Assert.Equal("queued", (await wakeDb.Apps.AsNoTracking().SingleAsync()).DeletionStatus);
        }
    }

    [Theory]
    [InlineData("wake", false)]
    [InlineData("wake", true)]
    [InlineData("sleep", false)]
    [InlineData("sleep", true)]
    public async Task DeletionIsBlockedWhileProviderPowerActionIsInFlight(
        string kind, bool deleteLeafOnly)
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: kind == "wake");
        var application = new SelfrunApplication
        {
            Id = "application",
            OrganizationId = (await fixture.Db.Apps.SingleAsync()).OrganizationId,
            Name = "App",
            Slug = "app",
            NormalizedSlug = "app"
        };
        var app = await fixture.Db.Apps.SingleAsync();
        app.ApplicationId = application.Id;
        app.EnvironmentName = "production";
        fixture.Db.Applications.Add(application);

        if (kind == "wake")
        {
            var sleep = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
            sleep.Status = EnvironmentPowerOperationStatuses.Completed;
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).PlacementJson =
                """{"volumeIds":[],"sshKeyReferences":["synthetic-ssh-key"]}""";
            var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
            settings.PowerState = EnvironmentPowerStates.Asleep;
            var server = await fixture.Db.ServerInstances.SingleAsync();
            server.Status = ServerInstance.RetiredStatus;
            (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId = null;
            fixture.Provider.ServerExists = false;
            fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
            {
                Id = "wake-in-flight",
                OrganizationId = application.OrganizationId,
                EnvironmentId = app.Id,
                Kind = "wake",
                Trigger = "manual_dashboard",
                Status = EnvironmentPowerOperationStatuses.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        await fixture.Db.SaveChangesAsync();

        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (kind == "wake")
        {
            fixture.Provider.BeforeRestoreCreation = async () =>
            {
                providerStarted.TrySetResult();
                await releaseProvider.Task;
            };
        }
        else
        {
            fixture.Provider.AfterSnapshotCreated = async () =>
            {
                providerStarted.TrySetResult();
                await releaseProvider.Task;
            };
        }

        var powerProcessor = kind == "wake" ? CreateWakeProcessor(fixture) : null;
        var powerTask = kind == "wake"
            ? powerProcessor!.ProcessNextAsync(default)
            : fixture.Processor.ProcessNextAsync(default);
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var deletionDb = fixture.Harness.CreateDbContext())
        {
            var deletion = CreateDeletionService(deletionDb);
            var principal = new ControlPlanePrincipal("api_key", null, "key",
                application.OrganizationId,
                new HashSet<string> { ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate });
            var result = deleteLeafOnly
                ? await deletion.RequestEnvironmentDeletionAsync(principal, application.Id, app.Id, "production", default)
                : await deletion.RequestApplicationDeletionAsync(principal, application.Id, "app", default);
            Assert.Equal(409, result?.Status);
            Assert.Equal("environment_power_busy", result?.Code);
            Assert.Null((await deletionDb.Apps.SingleAsync()).DeletionStatus);
            Assert.Null((await deletionDb.Applications.SingleAsync()).DeletionStatus);
            Assert.Equal(EnvironmentPowerOperationStatuses.Running,
                (await deletionDb.EnvironmentPowerOperations.SingleAsync(x => x.Kind == kind)).Status);
        }

        releaseProvider.TrySetResult();
        Assert.True(await powerTask);
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == kind)).Status);

        await using var retryDb = fixture.Harness.CreateDbContext();
        var retry = CreateDeletionService(retryDb);
        var retryPrincipal = new ControlPlanePrincipal("api_key", null, "key",
            application.OrganizationId,
            new HashSet<string> { ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate });
        var retryResult = deleteLeafOnly
            ? await retry.RequestEnvironmentDeletionAsync(retryPrincipal, application.Id, app.Id, "production", default)
            : await retry.RequestApplicationDeletionAsync(retryPrincipal, application.Id, "app", default);
        Assert.Null(retryResult);
        Assert.Equal("queued", (await retryDb.Apps.SingleAsync()).DeletionStatus);

        fixture.Db.ChangeTracker.Clear();
        var preparations = new DeploymentPreparationService(fixture.Db,
            new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System), TimeProvider.System);
        var wakePolicy = new EnvironmentSleepPolicyService(
            fixture.Db,
            new IdGenerator(),
            TimeProvider.System,
            null!,
            null!,
            new ManagedDomainDnsOwnershipService(fixture.Db),
            preparations,
            null!,
            null!,
            Options.Create(new ManagedDomainOptions()),
            Options.Create(new CloudflareOptions()));
        var wakeActor = new ActorIdentity("api_key", null, "key", application.OrganizationId, new HashSet<string>());
        var wakeError = await Assert.ThrowsAsync<EnvironmentSleepException>(() =>
            preparations.LockedAsync(app.Id, async () =>
            {
                var latest = await fixture.Db.Apps.SingleAsync(x => x.Id == app.Id);
                return await wakePolicy.RequestWakeAsync(latest, wakeActor, null, default);
            }, default));
        Assert.Equal("app_deleting", wakeError.Code);
    }

    private static AppDeletionService CreateDeletionService(Selfrun.Common.Data.SelfrunDbContext db)
    {
        var ids = new IdGenerator();
        var authorization = new ControlPlaneAuthorization(db);
        var audit = new AuditEventService(db, ids, TimeProvider.System);
        var telemetry = new TelemetryService(db, ids, TimeProvider.System, new TelemetryTokenService(),
            new DeploymentServiceSetService(), authorization, audit, new FakeHosting());
        return new AppDeletionService(db, authorization,
            new AppServiceSecretService(db, new FakeSecretStore(), ids, TimeProvider.System),
            telemetry, audit,
            new DeploymentArtifactStorageService(Options.Create(new DeploymentArtifactStorageOptions()), TimeProvider.System),
            Options.Create(new ProviderCatalogOptions()));
    }

    private static DeploymentPreparationService CreatePreparations(
        Selfrun.Common.Data.SelfrunDbContext db) =>
        new(db, new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System), TimeProvider.System);

    private static EnvironmentSleepPolicyService CreateWakePolicy(
        Selfrun.Common.Data.SelfrunDbContext db) =>
        new(db, new IdGenerator(), TimeProvider.System, null!, null!, new ManagedDomainDnsOwnershipService(db),
            CreatePreparations(db), null!, null!,
            Options.Create(new ManagedDomainOptions()), Options.Create(new CloudflareOptions()));

    private sealed class FakeSecretStore : ISecretStore
    {
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeHosting : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static async Task<Fixture> CreateFixture(
        bool retainedAddress, bool priorSnapshot, string? sshReferences = null)
    {
        var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (organization, app) = await harness.SeedOrgAndAppAsync("sleep");
        var db = harness.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var accountId = "provider-account";
        var serverName = ManagedServerName.ForApp(organization.Slug, app.Slug);
        var provider = new FakeProvider(organization.Slug, app.Slug);
        db.ProviderAccounts.Add(new ProviderAccount
        {
            Id = accountId,
            OrganizationId = organization.Id,
            Name = "Synthetic Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/provider",
            CredentialGeneration = "test"
        });
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "server-instance",
            OrganizationId = organization.Id,
            AppId = app.Id,
            ProviderAccountId = accountId,
            Provider = "hetzner",
            ProviderServerId = "provider-server",
            IpAddress = "203.0.113.20",
            Region = "nbg1",
            Sku = "cx22",
            Status = "active",
            BootstrapStatus = "ready",
            HostKeyFingerprint = "SHA256:synthetic"
        });
        db.RuntimeServers.Add(new RuntimeServer
        {
            Id = "runtime-server",
            OrganizationId = organization.Id,
            AppId = app.Id,
            ProviderAccountId = accountId,
            Provider = "hetzner",
            ProviderServerId = "provider-server",
            CreatedAt = now,
            UpdatedAt = now
        });
        db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
        {
            EnvironmentId = app.Id,
            AddressMode = retainedAddress ? EnvironmentAddressModes.Retained : EnvironmentAddressModes.Dynamic,
            SleepAfterMinutes = 120,
            PowerState = EnvironmentPowerStates.Awake,
            StateChangedAt = now,
            LastActivityAt = now
        });
        if (retainedAddress)
        {
            db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
            {
                Id = "retained-address-row",
                EnvironmentId = app.Id,
                OrganizationId = organization.Id,
                Provider = "hetzner",
                ProviderAccountId = accountId,
                ProviderAddressId = "primary-ip",
                Ipv4 = "203.0.113.20",
                Region = "nbg1",
                Datacenter = "nbg1-dc3",
                State = EnvironmentRetainedAddressStates.Assigned,
                CreatedAt = now
            });
            provider.RetainedAddress = new ProviderRetainedAddress(
                "primary-ip", "203.0.113.20", "nbg1", "nbg1-dc3");
        }
        else
        {
            db.Domains.Add(new Domain
            {
                Id = "managed-domain",
                OrganizationId = organization.Id,
                AppId = app.Id,
                ServiceName = "web",
                Hostname = "app.example.apps.example.com",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                Status = "active",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = "applied",
                SslStatus = "ready",
                TargetIp = "203.0.113.20"
            });
        }
        if (sshReferences is not null)
        {
            db.Deployments.Add(new Deployment
            {
                Id = "successful-deployment",
                OrganizationId = organization.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Succeeded,
                SshProviderReferencesJson = sshReferences,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "sleep-operation",
            OrganizationId = organization.Id,
            EnvironmentId = app.Id,
            Kind = "sleep",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now
        });
        if (priorSnapshot)
        {
            db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
            {
                Id = "old-operation",
                EnvironmentId = app.Id,
                OrganizationId = organization.Id,
                Provider = "hetzner",
                ProviderAccountId = accountId,
                ProviderImageId = "old-image",
                Region = "nbg1",
                Sku = "cx22",
                ServerName = serverName,
                AddressMode = EnvironmentAddressModes.Dynamic,
                Status = EnvironmentSnapshotStatuses.Current,
                CreatedAt = now.AddDays(-1)
            });
            provider.AddSnapshot("old-image", "old-operation", organization.Id, app.Id, now.AddDays(-1));
        }
        await db.SaveChangesAsync();

        var scopes = harness.CreateScopeFactory();
        var dns = new FakeDns(provider.Events);
        var ssh = new FakeSsh(provider.Events);
        var processor = new EnvironmentPowerProcessor(
            db,
            new FakeAccountClientFactory(provider),
            dns,
            ssh,
            Options.Create(new SshDeploymentOptions { PrivateKeyContent = "synthetic-private-key" }),
            Options.Create(new ManagedDomainOptions { Suffix = "apps.example.com", ManageDnsRecords = true }),
            Options.Create(new EnvironmentPowerOptions
            {
                HeartbeatInterval = TimeSpan.FromHours(1),
                SnapshotTimeout = TimeSpan.FromSeconds(1),
                PollInterval = TimeSpan.FromMilliseconds(1),
                SnapshotDeleteAttempts = 1
            }),
            scopes,
            TimeProvider.System,
            NullLogger<EnvironmentPowerProcessor>.Instance,
            MaintenanceParticipant.CreateLocal("worker-test", TimeProvider.System));
        return new Fixture(harness, db, provider, dns, processor);
    }

    private static void AssertBefore(IReadOnlyList<string> events, string before, string after)
    {
        var ordered = events.ToList();
        Assert.True(ordered.IndexOf(before) >= 0 && ordered.IndexOf(before) < ordered.IndexOf(after),
            $"Expected '{before}' before '{after}'. Actual order: {string.Join(", ", events)}");
    }

    private static EnvironmentWakeProcessor CreateWakeProcessor(Fixture fixture) =>
        new(
            fixture.Db,
            new FakeAccountClientFactory(fixture.Provider),
            fixture.Dns,
            new FakeSsh(fixture.Provider.Events),
            Options.Create(new SshDeploymentOptions { PrivateKeyContent = "synthetic-private-key" }),
            Options.Create(new ManagedDomainOptions { Suffix = "apps.example.com", ManageDnsRecords = true }),
            Options.Create(new EnvironmentPowerOptions
            {
                HeartbeatInterval = TimeSpan.FromHours(1),
                SnapshotTimeout = TimeSpan.FromSeconds(1),
                PollInterval = TimeSpan.FromMilliseconds(1),
                SnapshotDeleteAttempts = 1
            }),
            fixture.Harness.CreateScopeFactory(),
            TimeProvider.System,
            NullLogger<EnvironmentWakeProcessor>.Instance,
            MaintenanceParticipant.CreateLocal("worker-test", TimeProvider.System));

    private sealed class Fixture(
        WorkerSqliteTestHarness harness,
        Selfrun.Common.Data.SelfrunDbContext db,
        FakeProvider provider,
        FakeDns dns,
        EnvironmentPowerProcessor processor) : IAsyncDisposable
    {
        public WorkerSqliteTestHarness Harness { get; } = harness;
        public Selfrun.Common.Data.SelfrunDbContext Db { get; } = db;
        public FakeProvider Provider { get; } = provider;
        public FakeDns Dns { get; } = dns;
        public EnvironmentPowerProcessor Processor { get; } = processor;
        public IReadOnlyList<string> Events => Provider.Events;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Harness.DisposeAsync();
        }
    }

    private sealed class FakeAccountClientFactory(FakeProvider provider)
        : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<IVpsProviderClient> CreateAsync(
            string organizationId, string providerAccountId, CancellationToken ct, bool allowDisabled = true) =>
            Task.FromResult<IVpsProviderClient>(provider);
    }

    private sealed class FakeProvider(string organizationSlug, string appSlug)
        : IVpsProviderClient, IVpsProviderSnapshotClient, IVpsProviderAddressClient
    {
        private readonly Dictionary<string, ProviderSnapshot> snapshots = new(StringComparer.Ordinal);
        public CloudProvider Provider => CloudProvider.Hetzner;
        public List<string> Events { get; } = [];
        public bool ServerExists { get; set; } = true;
        public bool ServerRunning { get; set; } = true;
        public string ServerId { get; set; } = "provider-server";
        public string ServerIp { get; set; } = "203.0.113.20";
        public bool FailSnapshotCreation { get; set; }
        public bool FailAfterRestoreCreation { get; set; }
        public ProviderRetainedAddress? RetainedAddress { get; set; }
        public Func<Task>? AfterSnapshotCreated { get; set; }
        public Func<Task>? BeforeRestoreCreation { get; set; }

        public void AddSnapshot(string id, string operationId, string organizationId, string environmentId, DateTimeOffset createdAt)
        {
            snapshots[id] = new ProviderSnapshot(id, "old", true, 8, createdAt, ["nbg1"],
                SnapshotLabels(operationId, organizationId, environmentId));
        }

        public Task<ProviderServerInfo?> FindServerAsync(string name, CancellationToken cancellationToken = default)
        {
            if (!ServerExists)
                return Task.FromResult<ProviderServerInfo?>(null);
            return Task.FromResult<ProviderServerInfo?>(new ProviderServerInfo(
                ServerId, name, ServerIp, ServerRunning ? "running" : "off",
                Labels: new Dictionary<string, string>
                {
                    ["managed-by"] = "selfrun",
                    ["customer"] = organizationSlug,
                    ["app"] = appSlug,
                    ["env"] = "production"
                }));
        }

        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProviderServerStatus> GetServerStatusAsync(string serverId, CancellationToken cancellationToken = default)
        {
            if (!ServerExists)
                throw new ProviderApiException("missing", HttpStatusCode.NotFound, Provider);
            return Task.FromResult(new ProviderServerStatus(serverId, ServerRunning ? "running" : "off",
                ServerIp, IsRunning: ServerRunning));
        }

        public Task DeleteServerAsync(string serverId, CancellationToken cancellationToken = default)
        {
            Events.Add("delete_server");
            ServerExists = false;
            ServerRunning = false;
            return Task.CompletedTask;
        }

        public Task PowerOffAsync(string serverId, CancellationToken ct)
        {
            Events.Add("power_off");
            ServerRunning = false;
            return Task.CompletedTask;
        }

        public Task PowerOnAsync(string serverId, CancellationToken ct)
        {
            Events.Add("power_on");
            ServerRunning = true;
            return Task.CompletedTask;
        }

        public async Task<ProviderSnapshot> CreateSnapshotAsync(
            string serverId, string description, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            Events.Add("create_snapshot");
            if (FailSnapshotCreation)
                throw new InvalidOperationException("Synthetic snapshot failure.");
            var snapshot = new ProviderSnapshot("new-image", description, true, 9,
                DateTimeOffset.UtcNow, ["nbg1"], new Dictionary<string, string>(labels));
            snapshots[snapshot.Id] = snapshot;
            if (AfterSnapshotCreated is not null)
                await AfterSnapshotCreated();
            return snapshot;
        }

        public Task<ProviderSnapshot?> GetSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            snapshots.TryGetValue(snapshotId, out var snapshot);
            return Task.FromResult(snapshot);
        }

        public Task<IReadOnlyList<ProviderSnapshot>> ListSnapshotsAsync(
            IReadOnlyDictionary<string, string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderSnapshot>>(snapshots.Values
                .Where(snapshot => labels.All(label =>
                    snapshot.Labels.TryGetValue(label.Key, out var value) && value == label.Value))
                .ToArray());

        public Task DeleteSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            Events.Add($"delete_snapshot:{snapshotId}");
            snapshots.Remove(snapshotId);
            return Task.CompletedTask;
        }

        public async Task<ProviderServerInfo> CreateServerFromSnapshotAsync(
            CreateServerRequest request, string snapshotId, string? retainedAddressId, CancellationToken ct)
        {
            Events.Add("restore_server_start");
            if (BeforeRestoreCreation is not null)
                await BeforeRestoreCreation();
            Events.Add("restore_server");
            ServerExists = true;
            ServerRunning = true;
            ServerId = "restored-server";
            ServerIp = retainedAddressId is null ? "203.0.113.21" : "203.0.113.20";
            var restored = new ProviderServerInfo(ServerId, request.Name, ServerIp, "running",
                Labels: request.Labels);
            if (FailAfterRestoreCreation)
            {
                FailAfterRestoreCreation = false;
                throw new HttpRequestException("Synthetic lost restore response.");
            }
            return restored;
        }

        public Task<ProviderRetainedAddress> RetainServerAddressAsync(string serverId, CancellationToken cancellationToken = default) =>
            Task.FromResult(RetainedAddress ?? throw new InvalidOperationException("No retained address was configured."));

        public Task<ProviderRetainedAddress?> GetRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.FromResult(RetainedAddress?.Id == addressId ? RetainedAddress : null);

        public Task EnsureSurvivesServerDeletionAsync(string addressId, CancellationToken cancellationToken = default)
        {
            Events.Add("preserve_address");
            return Task.CompletedTask;
        }

        public Task AssignRetainedAddressAsync(string addressId, string serverId, CancellationToken cancellationToken = default)
        {
            Events.Add("assign_address");
            ServerIp = RetainedAddress?.Ipv4Address ?? ServerIp;
            return Task.CompletedTask;
        }

        public Task ReleaseRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        private static IReadOnlyDictionary<string, string> SnapshotLabels(
            string operationId, string organizationId, string environmentId) =>
            new Dictionary<string, string>
            {
                ["managed-by"] = "selfrun",
                ["organization-id"] = organizationId,
                ["environment-id"] = environmentId,
                ["operation-id"] = operationId
            };
    }

    private sealed class FakeDns(List<string> events) : ICloudflareDnsClient
    {
        public List<string> Deleted { get; } = [];
        public bool Fail { get; set; }

        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default)
        {
            events.Add($"dns:{hostname}");
            Deleted.Add(hostname);
            if (Fail)
                throw new HttpRequestException("Synthetic DNS failure.");
            return Task.CompletedTask;
        }

        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new HttpRequestException("Synthetic DNS failure.");
            return AddDnsEvent($"dns_upsert:{hostname}");
        }

        public Task WaitForPropagationAsync(
            string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new InvalidOperationException("Synthetic DNS failure.");
            return AddDnsEvent($"dns_propagated:{hostname}");
        }

        private Task AddDnsEvent(string value)
        {
            events.Add(value);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSsh(List<string> events) : ISshDeploymentClient
    {
        public Task<SshDeploymentResult> ExecuteDeploymentAsync(
            SshDeploymentRequest request, Func<string, string, Task> onLogLine, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> ExecuteCommandAsync(
            SshTarget target, string username, string privateKeyContent, string command,
            Func<string, string, Task> onLogLine, CancellationToken cancellationToken)
        {
            events.Add(command.Contains(" compose ") && command.Contains(" stop", StringComparison.Ordinal)
                ? "quiesce"
                : "start_services");
            return Task.FromResult(0);
        }
    }
}
