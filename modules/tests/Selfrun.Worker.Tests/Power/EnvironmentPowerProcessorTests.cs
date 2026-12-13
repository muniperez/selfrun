using System.Net;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using Selfrun.Worker.Power;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Tests.Power;

public sealed partial class EnvironmentPowerProcessorTests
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
    public async Task SleepRemovesDnsForPreexistingDisabledManagedBindings()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var app = await fixture.Db.Apps.SingleAsync();
        fixture.Db.Domains.Add(new Domain
        {
            Id = "disabled-managed-domain",
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            ServiceName = "legacy",
            Hostname = "legacy.example.apps.example.com",
            Kind = DomainBindingService.KindSelfrunSubdomain,
            Status = DomainBindingService.StatusDisabled,
            DnsStatus = DomainBindingService.DnsPending,
            ApplyStatus = DomainBindingService.ApplyPending,
            SslStatus = DomainBindingService.SslPending,
            TargetIp = "203.0.113.20"
        });
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        Assert.Contains("app.example.apps.example.com", fixture.Dns.Deleted);
        Assert.Contains("legacy.example.apps.example.com", fixture.Dns.Deleted);
        AssertBefore(fixture.Events, "dns:legacy.example.apps.example.com", "delete_server");
    }

    [Fact]
    public async Task SleepDoesNotRemoveDnsForDisabledBindingReassignedBeforeCleanup()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var app = await fixture.Db.Apps.SingleAsync();
        var (newOrganization, newApp) = await fixture.Harness.SeedOrgAndAppAsync("new-dns-owner");
        fixture.Db.Domains.Add(new Domain
        {
            Id = "disabled-reassigned-domain",
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            ServiceName = "legacy",
            Hostname = "legacy.example.apps.example.com",
            Kind = DomainBindingService.KindSelfrunSubdomain,
            Status = DomainBindingService.StatusDisabled,
            DnsStatus = DomainBindingService.DnsPending,
            ApplyStatus = DomainBindingService.ApplyPending,
            SslStatus = DomainBindingService.SslPending,
            TargetIp = "203.0.113.20"
        });
        await fixture.Db.SaveChangesAsync();

        var scopeFactory = new CallbackScopeFactory(
            fixture.Harness.CreateScopeFactory(),
            () => fixture.Provider.Events.Contains("create_snapshot"),
            () =>
            {
                using var reassignDb = fixture.Harness.CreateDbContext();
                var binding = reassignDb.Domains.Single(x => x.Id == "disabled-reassigned-domain");
                binding.OrganizationId = newOrganization.Id;
                binding.AppId = newApp.Id;
                reassignDb.SaveChanges();
            });

        Assert.True(await CreateSleepProcessor(fixture, scopeFactory).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var bindingAfterSleep = await fixture.Db.Domains.SingleAsync(x => x.Id == "disabled-reassigned-domain");
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        Assert.Equal(newOrganization.Id, bindingAfterSleep.OrganizationId);
        Assert.Equal(newApp.Id, bindingAfterSleep.AppId);
        Assert.DoesNotContain("legacy.example.apps.example.com", fixture.Dns.Deleted);
        Assert.Contains("app.example.apps.example.com", fixture.Dns.Deleted);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal("remove_dns", operation.Step);
        Assert.True(fixture.Provider.ServerExists);
        Assert.DoesNotContain("delete_server", fixture.Events);
    }

    [Fact]
    public async Task WakeDoesNotPublishDnsForBindingReassignedAfterCandidateRead()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var (newOrganization, newApp) = await fixture.Harness.SeedOrgAndAppAsync("new-wake-dns-owner");
        var allowReassignment = false;
        var reassigned = false;
        fixture.Ssh.AfterCommand = command =>
        {
            if (command.Contains("compose up", StringComparison.Ordinal))
                allowReassignment = true;
        };

        var scopeFactory = new CallbackScopeFactory(
            fixture.Harness.CreateScopeFactory(),
            () => allowReassignment && !reassigned,
            () =>
            {
                using var reassignDb = fixture.Harness.CreateDbContext();
                var binding = reassignDb.Domains.Single(x => x.Hostname == "app.example.apps.example.com");
                binding.OrganizationId = newOrganization.Id;
                binding.AppId = newApp.Id;
                reassignDb.SaveChanges();
                reassigned = true;
            });

        Assert.True(await CreateWakeProcessor(fixture, scopeFactory).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var bindingAfterWake = await fixture.Db.Domains.SingleAsync(x =>
            x.Hostname == "app.example.apps.example.com");
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.True(reassigned);
        Assert.Equal(newOrganization.Id, bindingAfterWake.OrganizationId);
        Assert.Equal(newApp.Id, bindingAfterWake.AppId);
        Assert.DoesNotContain("dns_upsert:app.example.apps.example.com", fixture.Events);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, operation.Status);
    }

    [Fact]
    public async Task WakeExplicitlyVerifiesCustomDomainAgainstRestoredServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        var app = await fixture.Db.Apps.SingleAsync();
        var now = DateTimeOffset.UtcNow;
        const string token = "selfrun-domain-verification=synthetic-token";
        fixture.Db.CustomDomainRegistrations.Add(new CustomDomainRegistration
        {
            Id = "custom-domain-registration",
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            Hostname = "example.com",
            VerificationToken = token,
            Status = "verified",
            CreatedAt = now,
            UpdatedAt = now
        });
        fixture.Db.Domains.Add(new Domain
        {
            Id = "custom-domain-binding",
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            CustomDomainRegistrationId = "custom-domain-registration",
            ServiceName = "web",
            Hostname = "app.example.com",
            Kind = DomainBindingService.KindCustomDomain,
            VerificationToken = token,
            TargetIp = "203.0.113.20",
            DnsStatus = DomainBindingService.DnsVerified,
            ApplyStatus = DomainBindingService.ApplyApplied,
            SslStatus = DomainBindingService.SslReady,
            Status = DomainBindingService.StatusActive,
            CreatedAt = now,
            UpdatedAt = now
        });
        await fixture.Db.SaveChangesAsync();
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var resolver = new FakeCustomDomainDnsResolver(token, "203.0.113.20");
        var verifier = new CustomDomainVerificationService(fixture.Db, resolver, TimeProvider.System);

        Assert.True(await CreateWakeProcessor(
            fixture, customDomainVerification: verifier).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var binding = await fixture.Db.Domains.SingleAsync(x => x.Id == "custom-domain-binding");
        Assert.Contains(("_selfrun-verification.example.com", 16), resolver.Queries);
        Assert.Contains(("app.example.com", 1), resolver.Queries);
        Assert.Contains(("app.example.com", 28), resolver.Queries);
        Assert.Equal(DomainBindingService.DnsVerified, binding.DnsStatus);
        Assert.Equal("203.0.113.20", binding.TargetIp);
        Assert.NotNull(binding.LastCheckedAt);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
    }

    [Fact]
    public async Task DnsFailureLeavesPoweredOffServerForIdempotentRetry()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false, clock: clock);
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
        Assert.Equal(clock.GetUtcNow() + EnvironmentPowerProcessor.RetryDelay(1), operation.NextAttemptAt);

        fixture.Dns.Fail = false;
        Assert.False(await fixture.Processor.ProcessNextAsync(default));
        clock.Advance(EnvironmentPowerProcessor.RetryDelay(1));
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
        var sourceServer = await fixture.Db.ServerInstances.SingleAsync();
        sourceServer.BuildPlatform = "linux/amd64";
        sourceServer.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        await fixture.Db.SaveChangesAsync();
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
        var servers = await fixture.Db.ServerInstances.ToListAsync();
        var server = servers.Single(x => x.Status != ServerInstance.RetiredStatus);
        var retired = servers.Single(x => x.Status == ServerInstance.RetiredStatus);
        var runtime = await fixture.Db.RuntimeServers.SingleAsync();
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x =>
            x.Status == EnvironmentSnapshotStatuses.Current);
        var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        Assert.Equal(EnvironmentPowerStates.Awake, settings.PowerState);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, wake.Status);
        Assert.Equal("restored-server", server.ProviderServerId);
        Assert.Equal("203.0.113.21", server.IpAddress);
        Assert.NotEqual(retired.Id, server.Id);
        Assert.Equal("server-instance", retired.Id);
        Assert.Equal(ServerHostKeyEnrollment.Fingerprint(fixture.Provider.Guest.PriorHostKeyBlob),
            retired.HostKeyFingerprint);
        Assert.NotEqual(retired.HostKeyFingerprint, server.HostKeyFingerprint);
        Assert.Equal("ready", server.BootstrapStatus);
        Assert.Null(server.HostKeyEnrollmentSecret);
        var guestObservation = fixture.Provider.Guest.ReadObservation()!;
        Assert.False(fixture.Provider.Guest.PriorHostKeyBlob.SequenceEqual(guestObservation.KeyBlob));
        Assert.Equal(ServerHostKeyEnrollment.Fingerprint(guestObservation.KeyBlob), server.HostKeyFingerprint);
        Assert.Equal(server.ProviderServerId, runtime.ProviderServerId);
        Assert.Contains("ssh_authorized_keys:", fixture.Provider.LastRestoreRequest!.UserDataCloudInit);
        Assert.Contains($"SERVER_ID = \"{server.Id}\"", fixture.Provider.LastRestoreRequest.UserDataCloudInit);
        Assert.Contains("RESTORE_OPERATION_ID = \"wake-operation\"",
            fixture.Provider.LastRestoreRequest.UserDataCloudInit);
        Assert.Contains("selfrun-server-host-v1", fixture.Provider.LastRestoreRequest.UserDataCloudInit);
        Assert.DoesNotContain("apt-get", fixture.Provider.LastRestoreRequest.UserDataCloudInit);
        Assert.DoesNotContain("package_upgrade: true", fixture.Provider.LastRestoreRequest.UserDataCloudInit);
        Assert.Equal(retired.Id, lineage?.ServerInstanceId);
        Assert.Equal(retired.Id, lineage?.SnapshotSourceServerInstanceId);
        Assert.Equal(server.Id, lineage?.RestoredServerInstanceId);
        Assert.Equal("provider-server", lineage?.ProviderServerId);
        Assert.Equal("provider-server", lineage?.SnapshotSourceProviderServerId);
        Assert.Equal(server.ProviderServerId, lineage?.RestoredProviderServerId);
        AssertBefore(fixture.Events, "restore_server", "start_services");
        AssertBefore(fixture.Events, "start_services", "dns_upsert:app.example.apps.example.com");
        AssertBefore(fixture.Events, "dns_upsert:app.example.apps.example.com", "dns_propagated:app.example.apps.example.com");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WakeResumesCommittedRestoredPlacementWithoutRedispatch(bool pinPersisted)
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: true, durableStorage: true);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await InterruptWakeAfterRestoredPlacementAsync(fixture, pinPersisted);
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Acknowledged);
        var savedPin = await fixture.Db.ServerInstances.AsNoTracking()
            .Where(x => x.Status != ServerInstance.RetiredStatus)
            .Select(x => new { x.HostKeyFingerprint, x.HostKeyVerifiedAt }).SingleAsync();
        var pinnedBootstrapStates = new List<string?>();
        fixture.Db.SavedChanges += (_, _) =>
        {
            pinnedBootstrapStates.AddRange(fixture.Db.ChangeTracker.Entries<ServerInstance>()
                .Where(x => x.Entity.Status == "active" && x.Entity.HostKeyFingerprint is not null)
                .Select(x => x.Entity.BootstrapStatus));
        };

        fixture.Provider.BeforeGetVolume = () =>
        {
            var server = fixture.Db.ServerInstances.AsNoTracking().Single(x =>
                x.Status != ServerInstance.RetiredStatus);
            Assert.Equal("ready", server.BootstrapStatus);
            Assert.NotNull(server.HostKeyFingerprint);
            Assert.Null(server.HostKeyEnrollmentSecret);
        };
        var probe = new FakeHostKeyProbe(fixture.Provider, () => Assert.False(pinPersisted));
        Assert.True(await CreateWakeProcessor(fixture, hostKeyProbe: probe).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.True(operation.Status == EnvironmentPowerOperationStatuses.Completed,
            $"{operation.Step}: {operation.ErrorCode}: {operation.ErrorMessage}");
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal("restored-server", operation.RestoreProviderServerId);
        var registration = await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus);
        if (pinPersisted)
        {
            Assert.Equal(savedPin.HostKeyFingerprint, registration.HostKeyFingerprint);
            Assert.Equal(savedPin.HostKeyVerifiedAt, registration.HostKeyVerifiedAt);
        }
        Assert.NotEmpty(pinnedBootstrapStates);
        Assert.All(pinnedBootstrapStates, state => Assert.Equal("ready", state));
        Assert.Equal("restored-server", (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId);
        Assert.Equal("restored-server", (await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
        Assert.Single(await fixture.Db.ServerInstances.Where(x => x.Status != ServerInstance.RetiredStatus).ToListAsync());
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Status == EnvironmentSnapshotStatuses.Current);
        Assert.Equal(fixture.Provider.NewSnapshotId, snapshot.ProviderImageId);
        Assert.NotNull(await fixture.Provider.GetSnapshotAsync(snapshot.ProviderImageId!, default));
    }

    [Theory]
    [InlineData("registration")]
    [InlineData("placement")]
    [InlineData("provider")]
    [InlineData("source")]
    [InlineData("source-platform")]
    [InlineData("runtime")]
    [InlineData("acknowledgement")]
    [InlineData("operation")]
    [InlineData("pending-operation")]
    public async Task WakeRejectsConflictingCommittedRestoredPlacement(string conflict)
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: true, durableStorage: true);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await InterruptWakeAfterRestoredPlacementAsync(fixture, pinPersisted: false);
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Acknowledged);

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Status == EnvironmentSnapshotStatuses.Current);
        var placement = JsonNode.Parse(snapshot.PlacementJson)!.AsObject();
        var lineage = placement["buildTarget"]!.AsObject();
        switch (conflict)
        {
            case "registration":
                lineage["restoredServerInstanceId"] = "another-registration";
                break;
            case "placement":
                (await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus)).Region = "another-region";
                break;
            case "provider":
                lineage["restoredProviderServerId"] = "another-provider-server";
                break;
            case "source":
                lineage["snapshotSourceProviderServerId"] = "another-source-server";
                break;
            case "source-platform":
                var source = await fixture.Db.ServerInstances.SingleAsync(x => x.Status == ServerInstance.RetiredStatus);
                source.BuildPlatformObservedAt = source.BuildPlatformObservedAt!.Value.AddMinutes(1);
                break;
            case "runtime":
                (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId = "another-provider-server";
                break;
            case "acknowledgement":
                operation.RestoreProviderServerId = "another-provider-server";
                break;
            case "operation":
                operation.Status = EnvironmentPowerOperationStatuses.Cancelled;
                await fixture.Db.SaveChangesAsync();
                await EnqueueWakeAsync(fixture, "different-wake-operation");
                operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "different-wake-operation");
                operation.Step = "restore_pending";
                operation.RestoreDispatchState = EnvironmentRestoreDispatchStates.Acknowledged;
                operation.RestoreProviderServerId = "restored-server";
                (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState = EnvironmentPowerStates.WakeFailed;
                break;
            case "pending-operation":
                lineage["pendingRestore"] = new JsonObject
                {
                    ["wakeOperationId"] = "different-wake-operation",
                    ["snapshotId"] = snapshot.Id,
                    ["serverInstanceId"] = lineage["restoredServerInstanceId"]!.GetValue<string>()
                };
                break;
        }
        snapshot.PlacementJson = placement.ToJsonString();
        await fixture.Db.SaveChangesAsync();
        var eventsBeforeRetry = fixture.Events.Count;
        var keyObserved = false;
        var probe = new FakeHostKeyProbe(fixture.Provider, () => keyObserved = true);

        Assert.True(await CreateWakeProcessor(fixture, hostKeyProbe: probe).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id)).Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.False(keyObserved);
        Assert.DoesNotContain("attach_volume", fixture.Events.Skip(eventsBeforeRetry));
        Assert.DoesNotContain("start_services", fixture.Events.Skip(eventsBeforeRetry));
        Assert.Null((await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == snapshot.Id)).Status);
        Assert.Null((await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus)).HostKeyFingerprint);
    }

    [Fact]
    public async Task WakeResumeDoesNotPersistEnrollmentAfterOwnershipChanges()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: true, durableStorage: true);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await InterruptWakeAfterRestoredPlacementAsync(fixture, pinPersisted: false);
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Acknowledged);
        var probe = new FakeHostKeyProbe(fixture.Provider, () =>
        {
            using var successorDb = fixture.Harness.CreateDbContext();
            var operation = successorDb.EnvironmentPowerOperations.Single(x => x.Kind == "wake");
            operation.OwnershipToken = "successor-owner";
            operation.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
            successorDb.SaveChanges();
        });

        Assert.True(await CreateWakeProcessor(fixture, hostKeyProbe: probe).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal("successor-owner", operation.OwnershipToken);
        Assert.Equal(EnvironmentPowerOperationStatuses.Running, operation.Status);
        Assert.Null((await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus)).HostKeyFingerprint);
        Assert.Null((await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task WakeResumeStillRequiresOperationBoundEnrollmentProof()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: true, durableStorage: true);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await InterruptWakeAfterRestoredPlacementAsync(fixture, pinPersisted: false);
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Acknowledged);
        File.WriteAllText(fixture.Provider.Guest.CurrentBannerPath, fixture.Provider.Guest.PriorBanner);
        var snapshotReadsBefore = fixture.Provider.SnapshotReadCount;

        Assert.True(await CreateWakeProcessor(fixture, readyTimeout: TimeSpan.FromMilliseconds(30)).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var registration = await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus);
        Assert.Null(registration.HostKeyFingerprint);
        Assert.NotNull(registration.HostKeyEnrollmentSecret);
        Assert.Equal("pending", registration.BootstrapStatus);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal("provider_restore_processing_failed",
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).ErrorCode);
        Assert.Equal(1, fixture.Provider.SnapshotReadCount - snapshotReadsBefore);
        Assert.Null((await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    private static async Task InterruptWakeAfterRestoredPlacementAsync(Fixture fixture, bool pinPersisted)
    {
        using var cancellation = new CancellationTokenSource();
        void Interrupt()
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }
        fixture.Provider.BeforeGetVolume = pinPersisted ? Interrupt : null;
        var probe = new FakeHostKeyProbe(fixture.Provider, pinPersisted ? null : Interrupt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateWakeProcessor(fixture, hostKeyProbe: probe).ProcessNextAsync(cancellation.Token));
        fixture.Provider.BeforeGetVolume = null;
        fixture.Db.ChangeTracker.Clear();

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal("restore_pending", operation.Step);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal("restored-server", operation.RestoreProviderServerId);
        var registration = await fixture.Db.ServerInstances.SingleAsync(x => x.Status != ServerInstance.RetiredStatus);
        Assert.Equal("active", registration.Status);
        Assert.Equal("restored-server", registration.ProviderServerId);
        Assert.Equal(fixture.Provider.ServerIp, registration.IpAddress);
        Assert.Equal(pinPersisted, registration.HostKeyFingerprint is not null);
        Assert.Equal(pinPersisted, registration.HostKeyEnrollmentSecret is null);
        Assert.Equal(pinPersisted ? "ready" : "pending", registration.BootstrapStatus);
        Assert.Equal("restored-server", (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId);
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Status == EnvironmentSnapshotStatuses.Current);
        var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        Assert.Equal(registration.Id, lineage?.RestoredServerInstanceId);
        Assert.Equal(registration.ProviderServerId, lineage?.RestoredProviderServerId);
        Assert.Null(lineage?.PendingRestore);
        Assert.Null((await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
    }

    [Fact]
    public async Task WakeRecoversCrashBeforeDurableRestoreDispatchIntent()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await PersistExpiredWakeClaimAsync(fixture, "restore_server");

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(1, fixture.Events.Count(x => x == "restore_server"));
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(2, operation.AttemptCount);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, operation.Status);
    }

    [Fact]
    public async Task WakeClaimsLinkedWaitingForBuildDeploymentBeforeCliSubmission()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var deploymentId = await AddWaitingForBuildDeploymentAsync(fixture);
        await EnqueueWakeAsync(fixture, deploymentId: deploymentId);

        var preparation = await fixture.Db.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(DeploymentStatus.WaitingForBuild, preparation.Status);
        Assert.Null(preparation.OwnershipToken);
        Assert.Null(preparation.StartedAt);
        Assert.Null(preparation.CompletedAt);

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        preparation = await fixture.Db.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
        Assert.Equal(DeploymentStatus.WaitingForBuild, preparation.Status);
        Assert.Null(preparation.OwnershipToken);
        Assert.Null(preparation.StartedAt);
        Assert.Null(preparation.CompletedAt);
    }

    [Fact]
    public async Task WakeDoesNotClaimUnlinkedOperationWhileLocalBuildIsWaiting()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var deploymentId = await AddWaitingForBuildDeploymentAsync(fixture);
        await EnqueueWakeAsync(fixture);

        Assert.False(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        var preparation = await fixture.Db.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal(DeploymentStatus.WaitingForBuild, preparation.Status);
        Assert.DoesNotContain("restore_server", fixture.Events);
    }

    [Fact]
    public async Task WakeFailureFailsLinkedWaitingForBuildDeploymentBeforeCliSubmission()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var deploymentId = await AddWaitingForBuildDeploymentAsync(fixture);
        await EnqueueWakeAsync(fixture, deploymentId: deploymentId);
        var preparation = await fixture.Db.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(DeploymentStatus.WaitingForBuild, preparation.Status);
        Assert.Null(preparation.OwnershipToken);
        Assert.Null(preparation.StartedAt);
        fixture.Provider.RestoreFailure = new ProviderApiException(
            "Synthetic definitive restore rejection.", HttpStatusCode.BadRequest, fixture.Provider.Provider,
            isAmbiguousOutcome: false);

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        preparation = await fixture.Db.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal(DeploymentStatus.Failed, preparation.Status);
        Assert.Equal("environment_wake_failed", preparation.FailureCode);
        Assert.NotNull(preparation.CompletedAt);
        Assert.Null(preparation.OwnershipToken);
        var failureEvents = await fixture.Db.DeploymentEvents
            .Where(x => x.DeploymentId == deploymentId && x.Level == EventLevel.Error)
            .Select(x => x.Message)
            .ToListAsync();
        Assert.Contains(failureEvents, x =>
            x.StartsWith("Deployment failed because its environment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestoreLineageIsAtomicAndAllowsActualPublicationWhileProviderCreateIsPaused()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var source = await fixture.Db.ServerInstances.SingleAsync();
        source.BuildPlatform = "linux/amd64";
        source.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        await fixture.Db.SaveChangesAsync();
        var target = await CreateBuildTargets(fixture.Db).ResolveAsync(
            await fixture.Db.Apps.SingleAsync(), default);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);

        var providerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProvider = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.BeforeRestoreCreate = async () =>
        {
            providerEntered.TrySetResult(true);
            await releaseProvider.Task;
        };
        var processing = CreateWakeProcessor(fixture).ProcessNextAsync(default);
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            await using var publicationDb = fixture.Harness.CreateDbContext();
            var app = await publicationDb.Apps.SingleAsync();
            var registration = await publicationDb.ServerInstances.SingleAsync(x =>
                x.Status != ServerInstance.RetiredStatus);
            var snapshot = await publicationDb.EnvironmentSnapshots.SingleAsync(x =>
                x.Status == EnvironmentSnapshotStatuses.Current);
            var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
            var operation = await publicationDb.EnvironmentPowerOperations.SingleAsync(x =>
                x.Id == "wake-operation");
            Assert.Equal("provisioning", registration.Status);
            Assert.Null(registration.ProviderServerId);
            Assert.Equal(operation.Id, lineage?.PendingRestore?.WakeOperationId);
            Assert.Equal(snapshot.Id, lineage?.PendingRestore?.SnapshotId);
            Assert.Equal(registration.Id, lineage?.PendingRestore?.ServerInstanceId);
            Assert.Equal(EnvironmentRestoreDispatchStates.Dispatching, operation.RestoreDispatchState);

            var options = Options.Create(new RegistryOptions
            {
                Enabled = true,
                PublicUrl = "https://registry.example.invalid"
            });
            var ids = new IdGenerator();
            var clock = TimeProvider.System;
            var targets = new ImageBuildTargetService(
                publicationDb, options, Options.Create(new ProviderPlanOptions()));
            var publications = new ImagePublicationService(
                publicationDb, options, targets,
                new ImagePublicationLifecycleService(ids, clock),
                new RegistryClient(new HttpClient(), options, new RegistryTokens(options, clock), clock),
                new ControlPlaneAuthorization(publicationDb), ids, clock,
                new AuditEventService(publicationDb, ids, clock));
            var actor = new ActorIdentity("api_key", null, "synthetic-key", app.OrganizationId, new HashSet<string>());
            var publication = await publications.CreateAsync(app,
                new CreateImagePublicationRequest("web", new string('b', 64), target,
                    Guid.NewGuid().ToString("D")), actor, default);
            Assert.Equal(target.Version, publication.TargetVersion);
        }
        finally
        {
            releaseProvider.TrySetResult(true);
        }
        Assert.True(await processing);
        fixture.Db.ChangeTracker.Clear();
        var restoredTarget = await CreateBuildTargets(fixture.Db).ResolveAsync(
            await fixture.Db.Apps.SingleAsync(), default);
        Assert.Equal(target, restoredTarget);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task WakeHoldsLegacyRestorePendingWithoutDispatchEvidenceForManualReconciliation()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        operation.Step = "restore_pending";
        await fixture.Db.SaveChangesAsync();

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal(EnvironmentRestoreDispatchStates.Ambiguous, operation.RestoreDispatchState);
        Assert.Equal("provider_restore_legacy_ambiguous", operation.ErrorCode);
        Assert.Contains("will not create or adopt a name-only server", operation.ErrorMessage);
        Assert.Equal(0, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).Status);
    }

    [Fact]
    public async Task WakeDoesNotRedispatchAfterPersistedIntentWithoutProviderAcknowledgement()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Dispatching);

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal(EnvironmentRestoreDispatchStates.Ambiguous, operation.RestoreDispatchState);
        Assert.Equal("provider_restore_reconciliation_required", operation.ErrorCode);
        Assert.Contains("No second create will be sent", operation.ErrorMessage);
        Assert.Equal(0, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).Status);
    }

    [Fact]
    public async Task WakeMountsDurableStorageAndUsesPostgresComposeTopologyBeforeHealthChecks()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: false, priorSnapshot: false, durableStorage: true);
        await AddSuccessfulPostgresDeploymentAsync(fixture);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        var command = Assert.Single(fixture.Ssh.Commands, x => x.Contains("compose up", StringComparison.Ordinal));
        var appSlug = (await fixture.Db.Apps.SingleAsync()).Slug;
        var infra = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/infra.compose.json'", StringComparison.Ordinal);
        var app = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/app.compose.json'", StringComparison.Ordinal);
        var overlay = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/compose.database-access.json'", StringComparison.Ordinal);
        Assert.True(infra >= 0 && infra < app && app < overlay, command);
        Assert.Contains($"-p 'selfrun-{appSlug}'", command);
        Assert.Contains("docker compose \"${args[@]}\" \"$@\"", command);
        Assert.Contains("sudo mount -a", command);
        Assert.Contains("/var/lib/selfrun/customer-storage/123456", command);
        Assert.Contains("curl -fsS --max-time 5 'http://127.0.0.1:18080/ready'", command);
        AssertBefore(fixture.Events, "attach_volume", "start_services");
    }

    [Fact]
    public async Task ManualWakeRetryResumesOriginalCommittedOperationBehindFailedRestoreOnlyRetry()
    {
        await using var fixture = await CreateFailedCommittedWakeAsync();
        await EnqueueWakeAsync(fixture, "later-restore-only");
        var later = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "later-restore-only");
        later.Status = EnvironmentPowerOperationStatuses.Failed;
        later.Step = "restore_server";
        later.ErrorCode = "environment_restore_failed";
        (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation"))
            .LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await fixture.Db.SaveChangesAsync();

        var serverBefore = await fixture.Db.ServerInstances.AsNoTracking()
            .SingleAsync(x => x.Status == "active");
        var operation = await RequestWakeRetryAsync(fixture);
        Assert.Equal("wake-operation", operation!.Id);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Null(operation.ErrorCode);
        Assert.Null(operation.ErrorMessage);
        Assert.Null(operation.CompletedAt);
        Assert.Null(operation.OwnershipToken);
        Assert.Null(operation.LeaseExpiresAt);
        var response = await CreateWakePolicy(fixture.Db).BuildResponseAsync(operation.EnvironmentId, default);
        Assert.Equal(operation.Id, response.Operation!.Id);
        Assert.Null(response.LastError);

        fixture.Ssh.FailServiceStart = false;
        var eventsBeforeRetry = fixture.Events.Count;
        var probe = new FakeHostKeyProbe(fixture.Provider, () => Assert.Fail("Retry must not reenroll SSH trust."));
        Assert.True(await CreateWakeProcessor(fixture, hostKeyProbe: probe).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var completed = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, completed.Status);
        Assert.Equal(2, completed.AttemptCount);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.DoesNotContain("attach_volume", fixture.Events.Skip(eventsBeforeRetry));
        Assert.Equal("restored-server", (await fixture.Provider.GetVolumeAsync("123456", default))?.ServerId);
        var serverAfter = await fixture.Db.ServerInstances.SingleAsync(x => x.Status == "active");
        Assert.Equal(serverBefore.Id, serverAfter.Id);
        Assert.Equal(serverBefore.HostKeyFingerprint, serverAfter.HostKeyFingerprint);
        Assert.Equal(serverBefore.HostKeyVerifiedAt, serverAfter.HostKeyVerifiedAt);
        Assert.Null(serverAfter.HostKeyEnrollmentSecret);
        Assert.Equal("wake-operation",
            (await CreateWakePolicy(fixture.Db).BuildResponseAsync(operation.EnvironmentId, default)).Operation!.Id);
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == later.Id)).Status);
        Assert.Single(await fixture.Db.AuditEvents.Where(x => x.Action == "environment.wake_retried").ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedWakeRetryDetachesFailedDeploymentWithoutRevivingIt(bool newDeployment)
    {
        await using var fixture = await CreateFailedCommittedWakeAsync();
        var app = await fixture.Db.Apps.SingleAsync();
        var old = new Deployment
        {
            Id = "failed-deployment", AppId = app.Id, OrganizationId = app.OrganizationId,
            Status = DeploymentStatus.Failed, CompletedAt = DateTimeOffset.UtcNow
        };
        fixture.Db.Deployments.Add(old);
        var original = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        original.DeploymentId = old.Id;
        original.Trigger = "deployment";
        if (newDeployment)
            fixture.Db.Deployments.Add(new Deployment
            {
                Id = "new-deployment", AppId = app.Id, OrganizationId = app.OrganizationId,
                Status = DeploymentStatus.WaitingForBuild
            });
        await fixture.Db.SaveChangesAsync();

        var retry = await RequestWakeRetryAsync(fixture, newDeployment ? "new-deployment" : null);
        Assert.Equal(original.Id, retry!.Id);
        Assert.Equal(newDeployment ? "new-deployment" : null, retry.DeploymentId);
        fixture.Ssh.FailServiceStart = false;
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == original.Id)).Status);
        Assert.Equal(DeploymentStatus.Failed, (await fixture.Db.Deployments.SingleAsync(x => x.Id == old.Id)).Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData("registration")]
    [InlineData("runtime")]
    [InlineData("pin")]
    [InlineData("provider-account")]
    [InlineData("pending-operation")]
    [InlineData("acknowledgement")]
    [InlineData("ambiguous-operation")]
    [InlineData("duplicate-acknowledgement")]
    [InlineData("snapshot")]
    [InlineData("missing-lineage")]
    [InlineData("owned-deployment")]
    public async Task CommittedWakeRetryRejectsContradictoryAdmissionLineage(string conflict)
    {
        await using var fixture = await CreateFailedCommittedWakeAsync();
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Status == EnvironmentSnapshotStatuses.Current);
        var placement = JsonNode.Parse(snapshot.PlacementJson)!.AsObject();
        var lineage = placement["buildTarget"]!.AsObject();
        var original = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        switch (conflict)
        {
            case "registration":
                lineage["restoredServerInstanceId"] = "other-registration";
                break;
            case "runtime":
                (await fixture.Db.RuntimeServers.SingleAsync()).ProviderServerId = "other-server";
                break;
            case "pin":
                (await fixture.Db.ServerInstances.SingleAsync(x => x.Status == "active")).HostKeyFingerprint = null;
                break;
            case "provider-account":
                (await fixture.Db.ServerInstances.SingleAsync(x => x.Status == "active")).ProviderAccountId = null;
                break;
            case "pending-operation":
                lineage["pendingRestore"] = new JsonObject
                {
                    ["wakeOperationId"] = original.Id, ["snapshotId"] = snapshot.Id,
                    ["serverInstanceId"] = lineage["restoredServerInstanceId"]!.GetValue<string>()
                };
                break;
            case "acknowledgement":
                original.RestoreProviderServerId = "other-server";
                break;
            case "ambiguous-operation":
            case "duplicate-acknowledgement":
                await EnqueueWakeAsync(fixture, "contradictory-operation");
                var other = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "contradictory-operation");
                other.Status = EnvironmentPowerOperationStatuses.Failed;
                other.Step = "start_services";
                other.RestoreDispatchState = conflict == "ambiguous-operation"
                    ? EnvironmentRestoreDispatchStates.Ambiguous : EnvironmentRestoreDispatchStates.Acknowledged;
                other.RestoreProviderServerId = "restored-server";
                break;
            case "snapshot":
                snapshot.CreatedAt = original.CreatedAt.AddMinutes(1);
                break;
            case "missing-lineage":
                placement.Remove("buildTarget");
                break;
            case "owned-deployment":
                fixture.Db.Deployments.Add(new Deployment
                {
                    Id = "owned-deployment", AppId = original.EnvironmentId, OrganizationId = original.OrganizationId,
                    Status = DeploymentStatus.Failed, OwnershipToken = "still-owned"
                });
                original.DeploymentId = "owned-deployment";
                break;
        }
        snapshot.PlacementJson = placement.ToJsonString();
        await fixture.Db.SaveChangesAsync();
        var count = await fixture.Db.EnvironmentPowerOperations.CountAsync();

        await Assert.ThrowsAsync<EnvironmentSleepException>(() => RequestWakeRetryAsync(fixture));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(count, await fixture.Db.EnvironmentPowerOperations.CountAsync());
        Assert.All(await fixture.Db.EnvironmentPowerOperations.Where(x => x.Kind == "wake").ToListAsync(),
            x => Assert.Equal(EnvironmentPowerOperationStatuses.Failed, x.Status));
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    private static async Task<Fixture> CreateFailedCommittedWakeAsync()
    {
        var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: true, durableStorage: true);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Ssh.FailServiceStart = true;
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("start_services", operation.Step);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal("restored-server", operation.RestoreProviderServerId);
        return fixture;
    }

    [Theory]
    [InlineData("provider-identity")]
    [InlineData("source")]
    [InlineData("source-platform")]
    [InlineData("snapshot-image")]
    public async Task CommittedWakeRetryRevalidatesOwnershipBeforeServices(string conflict)
    {
        await using var fixture = await CreateFailedCommittedWakeAsync();
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Status == EnvironmentSnapshotStatuses.Current);
        var placement = JsonNode.Parse(snapshot.PlacementJson)!.AsObject();
        switch (conflict)
        {
            case "provider-identity":
                fixture.Provider.RestoreLabels = new Dictionary<string, string>
                {
                    ["selfrun-restore-operation"] = "another-operation"
                };
                break;
            case "source":
                placement["buildTarget"]!["snapshotSourceProviderServerId"] = "another-source";
                break;
            case "source-platform":
                var source = await fixture.Db.ServerInstances.SingleAsync(x => x.Status == ServerInstance.RetiredStatus);
                source.BuildPlatformObservedAt = source.BuildPlatformObservedAt!.Value.AddMinutes(1);
                break;
            case "snapshot-image":
                snapshot.ProviderImageId = "another-image";
                break;
        }
        snapshot.PlacementJson = placement.ToJsonString();
        await fixture.Db.SaveChangesAsync();
        var retry = await RequestWakeRetryAsync(fixture);
        Assert.Equal("wake-operation", retry!.Id);
        var eventsBefore = fixture.Events.Count;
        var pinBefore = (await fixture.Db.ServerInstances.AsNoTracking().SingleAsync(x => x.Status == "active"))
            .HostKeyFingerprint;
        fixture.Ssh.FailServiceStart = false;
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.NotEqual(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == retry.Id)).Status);
        Assert.DoesNotContain("start_services", fixture.Events.Skip(eventsBefore));
        Assert.DoesNotContain("attach_volume", fixture.Events.Skip(eventsBefore));
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(pinBefore, (await fixture.Db.ServerInstances.SingleAsync(x => x.Status == "active")).HostKeyFingerprint);
    }

    private static async Task<EnvironmentPowerOperation?> RequestWakeRetryAsync(Fixture fixture, string? deploymentId = null)
    {
        var app = await fixture.Db.Apps.SingleAsync();
        var actor = new ActorIdentity("api_key", null, "retry-key", app.OrganizationId, new HashSet<string>());
        return await CreatePreparations(fixture.Db).LockedAsync(app.Id, async () =>
        {
            var policy = CreateWakePolicy(fixture.Db);
            if (deploymentId is null)
                return await policy.RequestWakeAsync(app, actor, null, default);
            await policy.EnsureWakeForDeploymentAsync(app, actor, deploymentId, default);
            return fixture.Db.EnvironmentPowerOperations.Local.Single(x =>
                x.Kind == "wake" && x.Status == EnvironmentPowerOperationStatuses.Queued);
        }, default);
    }

    [Fact]
    public async Task WakeDoesNotPublishDnsWhenCurrentServiceHealthCheckFails()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await AddSuccessfulPostgresDeploymentAsync(fixture);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Ssh.FailServiceStart = true;

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, operation.Status);
        Assert.Equal("environment_health_check_failed", operation.ErrorCode);
        Assert.DoesNotContain(fixture.Events, x => x.StartsWith("dns_upsert:", StringComparison.Ordinal));
        Assert.Contains(fixture.Ssh.Commands, x => x.Contains("curl -fsS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SleepRollbackUsesDeployedComposeTopology()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        await AddSuccessfulPostgresDeploymentAsync(fixture);
        fixture.Provider.FailSnapshotCreation = true;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var quiesce = Assert.Single(fixture.Ssh.Commands, x => x.Contains("compose stop", StringComparison.Ordinal));
        var rollback = Assert.Single(fixture.Ssh.Commands, x => x.Contains("compose up", StringComparison.Ordinal));
        var appSlug = (await fixture.Db.Apps.SingleAsync()).Slug;
        foreach (var command in new[] { quiesce, rollback })
        {
            var infra = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/infra.compose.json'", StringComparison.Ordinal);
            var app = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/app.compose.json'", StringComparison.Ordinal);
            var overlay = command.IndexOf($"-f '/opt/selfrun/apps/{appSlug}/compose.database-access.json'", StringComparison.Ordinal);
            Assert.True(infra >= 0 && infra < app && app < overlay, command);
            Assert.Contains($"-p 'selfrun-{appSlug}'", command);
        }
        Assert.Contains("curl -fsS --max-time 5 'http://127.0.0.1:18080/ready'", rollback);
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
    public async Task WakeUsesVerifiedRetainedIpv4InsteadOfDigitalOceanPrimaryIp()
    {
        await using var fixture = await CreateFixture(
            retainedAddress: true, priorSnapshot: false, providerType: CloudProvider.DigitalOcean);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Provider.ServerStatusIpOverride = "198.51.100.10";
        var handler = new Selfrun.Worker.Tests.Providers.TestHttpMessageHandler();
        var digitalOcean = new Selfrun.Common.Providers.DigitalOcean.DigitalOceanClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new Selfrun.Common.Providers.DigitalOcean.DigitalOceanOptions { ApiToken = "synthetic" });
        fixture.Provider.SnapshotAdapter = digitalOcean;
        fixture.Provider.AddressAdapter = digitalOcean;
        handler.QueueJsonResponse(System.Text.Json.JsonSerializer.Serialize(new
        {
            droplet = new
            {
                id = 601,
                name = fixture.Provider.ServerName,
                status = "new",
                networks = new { v4 = new[] { new { type = "public", ip_address = "198.51.100.10" } } }
            }
        }), HttpStatusCode.Created);
        handler.QueueJsonResponse(
            """{"reserved_ip":{"ip":"203.0.113.20","region":{"slug":"nyc1"},"droplet":null}}""");
        handler.QueueJsonResponse(
            """{"action":{"id":11,"status":"completed","resource_id":601}}""",
            HttpStatusCode.Accepted);
        for (var index = 0; index < 4; index++)
            handler.QueueJsonResponse(
                """{"reserved_ip":{"ip":"203.0.113.20","region":{"slug":"nyc1"},"droplet":{"id":601}}}""");

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var restored = await fixture.Db.ServerInstances.SingleAsync(x =>
            x.Status != ServerInstance.RetiredStatus);
        Assert.Equal("203.0.113.20", restored.IpAddress);
        Assert.Equal("203.0.113.20", fixture.Provider.LastRestoreRequest!.RetainedAddressId);
        Assert.Contains(fixture.Ssh.Targets, target => target.Host == "203.0.113.20");
        AssertBefore(fixture.Events, "assign_address", "start_services");
        Assert.Equal(
            [
                ("POST", "/v2/droplets"),
                ("GET", "/v2/reserved_ips/203.0.113.20"),
                ("POST", "/v2/reserved_ips/203.0.113.20/actions"),
                ("GET", "/v2/reserved_ips/203.0.113.20"),
                ("GET", "/v2/reserved_ips/203.0.113.20"),
                ("GET", "/v2/reserved_ips/203.0.113.20"),
                ("GET", "/v2/reserved_ips/203.0.113.20")
            ],
            handler.RecordedRequests.Select(request =>
                (request.Method.Method, new Uri(request.Uri).PathAndQuery)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WakeRestoresHetznerPrimaryIpThroughRealAdapter(bool detached, bool initiallyOff)
    {
        await using var fixture = await CreateFixture(
            retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);

        var retainedAddress = await fixture.Db.EnvironmentRetainedAddresses.SingleAsync();
        retainedAddress.ProviderAddressId = "21";
        retainedAddress.Region = "nbg1";
        retainedAddress.Datacenter = null;
        await fixture.Db.SaveChangesAsync();

        var handler = new HetznerWakeHttpHandler(detached) { StartOff = initiallyOff };
        var hetzner = new Selfrun.Common.Providers.Hetzner.HetznerClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") },
            new Selfrun.Common.Providers.Hetzner.HetznerOptions { ApiToken = "synthetic" });
        fixture.Provider.SnapshotAdapter = hetzner;
        fixture.Provider.AddressAdapter = hetzner;
        fixture.Provider.OfflineAddressAdapter = hetzner;
        fixture.Provider.StatusAdapter = hetzner;
        fixture.Provider.UseSnapshotAdapterForWakePowerAndDiscovery = true;

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var wakeOperation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x =>
            x.Id == "wake-operation");
        Assert.True(wakeOperation.Status == EnvironmentPowerOperationStatuses.Completed,
            $"Wake did not complete: step={wakeOperation.Step}, error={wakeOperation.ErrorCode}: {wakeOperation.ErrorMessage}");

        var restored = await fixture.Db.ServerInstances.SingleAsync(x =>
            x.Status != ServerInstance.RetiredStatus);
        Assert.Equal("203.0.113.20", restored.IpAddress);
        Assert.Equal("21", fixture.Provider.LastRestoreRequest!.RetainedAddressId);
        AssertBefore(fixture.Events, "assign_address", "start_services");
        Assert.Equal(1, handler.Requests.Count(x => x == "POST /v1/servers"));
        Assert.Equal("running", handler.ServerStatus);
        Assert.True(handler.Assigned);
        Assert.Equal(0, handler.RunningAssignmentRefusals);
        using var create = System.Text.Json.JsonDocument.Parse(handler.CreateBody!);
        Assert.Equal("nbg1", create.RootElement.GetProperty("location").GetString());
        Assert.False(create.RootElement.TryGetProperty("datacenter", out _));
        Assert.Equal(21, create.RootElement.GetProperty("public_net").GetProperty("ipv4").GetInt64());
        if (detached)
        {
            if (initiallyOff)
                Assert.DoesNotContain("POST /v1/servers/601/actions/shutdown", handler.Requests);
            else
                AssertBefore(handler.Requests, "POST /v1/servers/601/actions/shutdown", "POST /v1/primary_ips/21/actions/assign");
            AssertBefore(handler.Requests, "POST /v1/primary_ips/21/actions/assign", "POST /v1/servers/601/actions/poweron");
            using var assignment = System.Text.Json.JsonDocument.Parse(handler.AssignmentBody!);
            Assert.Equal(601, assignment.RootElement.GetProperty("assignee_id").GetInt64());
            Assert.Equal("server", assignment.RootElement.GetProperty("assignee_type").GetString());
        }
        else
        {
            Assert.DoesNotContain("POST /v1/primary_ips/21/actions/assign", handler.Requests);
            Assert.DoesNotContain("POST /v1/servers/601/actions/shutdown", handler.Requests);
            Assert.DoesNotContain("POST /v1/servers/601/actions/poweron", handler.Requests);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task WakeDoesNotMutateUnverifiedHetznerRestore(
        bool wrongStatusId, bool wrongOperationLabel, bool wrongAddress)
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var address = await fixture.Db.EnvironmentRetainedAddresses.SingleAsync();
        address.ProviderAddressId = "21";
        await fixture.Db.SaveChangesAsync();

        var handler = new HetznerWakeHttpHandler(detached: true)
        {
            WrongStatusId = wrongStatusId,
            WrongOperationLabel = wrongOperationLabel,
            WrongAddressAfterCreate = wrongAddress
        };
        var hetzner = new Selfrun.Common.Providers.Hetzner.HetznerClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") },
            new Selfrun.Common.Providers.Hetzner.HetznerOptions { ApiToken = "synthetic" });
        fixture.Provider.SnapshotAdapter = hetzner;
        fixture.Provider.AddressAdapter = hetzner;
        fixture.Provider.OfflineAddressAdapter = hetzner;
        fixture.Provider.StatusAdapter = hetzner;
        fixture.Provider.UseSnapshotAdapterForWakePowerAndDiscovery = true;

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        Assert.DoesNotContain("POST /v1/servers/601/actions/shutdown", handler.Requests);
        Assert.DoesNotContain("POST /v1/primary_ips/21/actions/assign", handler.Requests);
        Assert.DoesNotContain("POST /v1/servers/601/actions/poweron", handler.Requests);
        Assert.DoesNotContain("start_services", fixture.Events);
    }

    [Fact]
    public async Task WakeRetriesPowerOnAfterDetachedHetznerAssignmentWithoutCreatingAnotherServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var address = await fixture.Db.EnvironmentRetainedAddresses.SingleAsync();
        address.ProviderAddressId = "21";
        await fixture.Db.SaveChangesAsync();

        var handler = new HetznerWakeHttpHandler(detached: true) { FailPowerOnOnce = true };
        var hetzner = new Selfrun.Common.Providers.Hetzner.HetznerClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") },
            new Selfrun.Common.Providers.Hetzner.HetznerOptions { ApiToken = "synthetic" });
        fixture.Provider.SnapshotAdapter = hetzner;
        fixture.Provider.AddressAdapter = hetzner;
        fixture.Provider.OfflineAddressAdapter = hetzner;
        fixture.Provider.StatusAdapter = hetzner;
        fixture.Provider.UseSnapshotAdapterForWakePowerAndDiscovery = true;
        var processor = CreateWakeProcessor(fixture);

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.True(handler.Assigned);
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
        Assert.Equal("running", handler.ServerStatus);
        Assert.Equal(1, handler.Requests.Count(x => x == "POST /v1/servers"));
        Assert.Equal(1, handler.Requests.Count(x => x == "POST /v1/primary_ips/21/actions/assign"));
        Assert.Equal(2, handler.Requests.Count(x => x == "POST /v1/servers/601/actions/poweron"));
    }

    [Fact]
    public async Task HetznerFixtureRefusesAssigningAnIpToARunningServer()
    {
        var handler = new HetznerWakeHttpHandler(detached: true);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") };
        using var response = await client.PostAsync("primary_ips/21/actions/assign",
            System.Net.Http.Json.JsonContent.Create(new { assignee_type = "server", assignee_id = 601 }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, handler.RunningAssignmentRefusals);
        Assert.False(handler.Assigned);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WakeReconcilesPersistentlyMissingAcknowledgedServerWithoutRedispatch(
        bool retainedAddress, bool throwsNotFound)
    {
        await using var fixture = await CreateFixture(retainedAddress: retainedAddress, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            if (++polls == 1)
                return Task.FromResult(new ProviderServerStatus(id, "starting", null, IsRunning: false));
            if (throwsNotFound)
                throw new ProviderApiException("missing", HttpStatusCode.NotFound, fixture.Provider.Provider);
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };
        var processor = CreateWakeProcessor(fixture);

        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal(fixture.Provider.ServerId, operation.RestoreProviderServerId);
        Assert.Equal("provider_restore_server_unavailable", operation.ErrorCode);
        Assert.Contains(fixture.Provider.ServerId, operation.ErrorMessage);
        Assert.Equal(EnvironmentPowerStates.WakeFailed,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).Status);
        Assert.DoesNotContain("start_services", fixture.Events);
        // A stale tag listing can still return the server while its ID lookup is missing.
        fixture.Provider.RestoreVisible = true;
        var stateDuringReconciliation = string.Empty;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            using var observer = fixture.Harness.CreateDbContext();
            stateDuringReconciliation = observer.EnvironmentSleepSettings.Single().PowerState;
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };
        operation.RestoreReconcileAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await fixture.Db.SaveChangesAsync();

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(EnvironmentPowerStates.WakeFailed, stateDuringReconciliation);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        fixture.Db.ChangeTracker.Clear();
        operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        operation.RestoreReconcileAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.RestoreVisible = true;
        fixture.Provider.RestoreStatus = null;
        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WakeContinuesAfterBriefMissingOrProviderError(bool retainedAddress, bool providerError)
    {
        await using var fixture = await CreateFixture(retainedAddress: retainedAddress, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            if (++polls == 1)
            {
                if (providerError)
                    throw new ProviderApiException("temporary", HttpStatusCode.ServiceUnavailable, fixture.Provider.Provider);
                return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
            }
            return Task.FromResult(new ProviderServerStatus(id, "running", fixture.Provider.ServerIp, IsRunning: true));
        };
        var processor = CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30));
        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var completed = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, completed.Status);
        Assert.True(polls >= 2);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task WakeRetriesTransientAddressErrorAfterAcknowledgementWithoutFailingEarly()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var attempts = 0;
        fixture.Provider.BeforeAssignAddress = () =>
        {
            if (++attempts == 1)
                throw new ProviderApiException("temporary", HttpStatusCode.ServiceUnavailable, fixture.Provider.Provider);
            using var observer = fixture.Harness.CreateDbContext();
            var settings = observer.EnvironmentSleepSettings.Single();
            Assert.Equal(EnvironmentPowerStates.Waking, settings.PowerState);
            Assert.Null(settings.LastErrorCode);
            return Task.CompletedTask;
        };
        var processor = CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30));
        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReclaimedAcknowledgedWakeWaitsForBriefMissingServer(bool retainedAddress, bool providerError)
    {
        await using var fixture = await CreateFixture(retainedAddress: retainedAddress, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };
        var processor = CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(cancellation.Token));
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending", EnvironmentRestoreDispatchStates.Acknowledged);
        fixture.Provider.RestoreVisible = false;
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            if (++polls == 1)
                return providerError
                    ? throw new ProviderApiException("temporary", HttpStatusCode.ServiceUnavailable, fixture.Provider.Provider)
                    : Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
            using var observer = fixture.Harness.CreateDbContext();
            Assert.Equal(EnvironmentPowerStates.Waking, observer.EnvironmentSleepSettings.Single().PowerState);
            return Task.FromResult(new ProviderServerStatus(id, "running", fixture.Provider.ServerIp, IsRunning: true));
        };
        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var row = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, row.Status);
        Assert.True(polls >= 2);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Unauthorized)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task AcknowledgedWakeReportsPersistentStatusAccessFailureAfterGrace(bool reclaimed, HttpStatusCode status)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var processor = CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromMilliseconds(100));
        if (reclaimed)
        {
            using var cancellation = new CancellationTokenSource();
            fixture.Provider.RestoreStatus = (id, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(cancellation.Token));
            await PersistExpiredWakeClaimAsync(fixture, "restore_pending", EnvironmentRestoreDispatchStates.Acknowledged);
        }
        var polls = 0;
        fixture.Provider.RestoreStatus = (_, _) =>
        {
            polls++;
            throw new ProviderApiException("synthetic access failure", status, fixture.Provider.Provider);
        };
        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.True(polls >= 2);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal(fixture.Provider.ServerId, operation.RestoreProviderServerId);
        Assert.Equal("provider_restore_processing_failed", operation.ErrorCode);
        Assert.Equal(EnvironmentPowerStates.WakeFailed, (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task AcknowledgedWakeRetriesBriefStatusAccessFailure()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) => ++polls == 1
            ? throw new ProviderApiException("synthetic access failure", HttpStatusCode.Forbidden, fixture.Provider.Provider)
            : Task.FromResult(new ProviderServerStatus(id, "running", fixture.Provider.ServerIp, IsRunning: true));

        Assert.True(await CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30)).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task AcknowledgedNonRunningServerReportsReadinessFailureWithoutRedispatch()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Provider.RestoreStatus = (id, _) =>
            Task.FromResult(new ProviderServerStatus(id, "starting", null, IsRunning: false));
        var snapshotReadsBefore = fixture.Provider.SnapshotReadCount;
        Assert.True(await CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromMilliseconds(10),
            readyTimeout: TimeSpan.FromMilliseconds(20)).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal("provider_restore_processing_failed", operation.ErrorCode);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal(fixture.Provider.ServerId, operation.RestoreProviderServerId);
        Assert.Equal(EnvironmentPowerStates.WakeFailed, (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(1, fixture.Provider.SnapshotReadCount - snapshotReadsBefore);
    }

    [Fact]
    public async Task AcknowledgedWakeBoundsAnInFlightObservationAfterSeeingANonRunningServer()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var polls = 0;
        var cancelledObservation = false;
        fixture.Provider.RestoreStatus = async (id, cancellationToken) =>
        {
            if (++polls == 1)
                return new ProviderServerStatus(id, "starting", null, IsRunning: false);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelledObservation = true;
                throw;
            }
            throw new InvalidOperationException("The provider observation should have been cancelled.");
        };

        var snapshotReadsBefore = fixture.Provider.SnapshotReadCount;
        Assert.True(await CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(2),
            readyTimeout: TimeSpan.FromMilliseconds(100)).ProcessNextAsync(testTimeout.Token));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.True(cancelledObservation);
        Assert.Equal("provider_restore_processing_failed", operation.ErrorCode);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(1, fixture.Provider.SnapshotReadCount - snapshotReadsBefore);
    }

    [Fact]
    public async Task TransientAddressTimeoutStillRetriesWithoutEarlyWarning()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var attempts = 0;
        fixture.Provider.BeforeAssignAddress = () =>
        {
            if (++attempts == 1)
                throw new TimeoutException("synthetic address timeout");
            return Task.CompletedTask;
        };
        Assert.True(await CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30)).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal(2, attempts);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task RepeatedRetainedAddressFailureReportsWarningWithoutRedispatch()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var attempts = 0;
        fixture.Provider.BeforeAssignAddress = () =>
        {
            attempts++;
            throw new ProviderApiException("synthetic address failure", HttpStatusCode.Forbidden, fixture.Provider.Provider);
        };
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.True(attempts >= 2);
        Assert.Equal("provider_restore_processing_failed", operation.ErrorCode);
        Assert.Equal(EnvironmentRestoreDispatchStates.Acknowledged, operation.RestoreDispatchState);
        Assert.Equal(fixture.Provider.ServerId, operation.RestoreProviderServerId);
        Assert.Equal(EnvironmentPowerStates.WakeFailed, (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        operation.RestoreReconcileAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.BeforeAssignAddress = () =>
        {
            using var observer = fixture.Harness.CreateDbContext();
            Assert.Equal(EnvironmentPowerStates.WakeFailed, observer.EnvironmentSleepSettings.Single().PowerState);
            return Task.CompletedTask;
        };
        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake")).Status);
        Assert.Equal(EnvironmentPowerStates.Awake, (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreProcessingRetryHonorsCancellationAndOwnershipLoss(bool cancel)
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        fixture.Provider.BeforeAssignAddress = () =>
        {
            attempts++;
            if (cancel)
                cancellation.Cancel();
            else
            {
                using var successor = fixture.Harness.CreateDbContext();
                var row = successor.EnvironmentPowerOperations.Single(x => x.Kind == "wake");
                row.OwnershipToken = "successor";
                row.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
                successor.SaveChanges();
            }
            throw new ProviderApiException("synthetic", HttpStatusCode.ServiceUnavailable, fixture.Provider.Provider);
        };
        var processor = CreateWakeProcessor(fixture);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(cancellation.Token));
        else
            Assert.True(await processor.ProcessNextAsync(cancellation.Token));
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Running, operation.Status);
        Assert.Null(operation.ErrorCode);
        if (!cancel)
            Assert.Equal("successor", operation.OwnershipToken);
        Assert.Equal(1, attempts);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task ReclaimedMissingServerUsesNewGraceDespiteOldDispatch()
    {
        await using var fixture = await CreateFixture(retainedAddress: true, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };
        var processor = CreateWakeProcessor(fixture);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(cancellation.Token));
        await PersistExpiredWakeClaimAsync(fixture, "restore_pending", EnvironmentRestoreDispatchStates.Acknowledged);
        fixture.Provider.RestoreVisible = false;
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            polls++;
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };

        Assert.True(await processor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var row = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.True(polls >= 2);
        Assert.Equal("provider_restore_server_unavailable", row.ErrorCode);
        Assert.Contains(fixture.Provider.ServerId, row.ErrorMessage);
        Assert.Equal(EnvironmentPowerStates.WakeFailed, (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Fact]
    public async Task WakeResetsMissingGraceWhenExactServerReappears()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, _) =>
        {
            polls++;
            return Task.FromResult(polls switch
            {
                1 or 3 => new ProviderServerStatus(id, "not_found", null, IsRunning: false),
                2 => new ProviderServerStatus(id, "starting", null, IsRunning: false),
                _ => new ProviderServerStatus(id, "running", fixture.Provider.ServerIp, IsRunning: true)
            });
        };
        Assert.True(await CreateWakeProcessor(fixture, missingTimeout: TimeSpan.FromSeconds(30)).ProcessNextAsync(default));
        Assert.Equal(4, polls);
        fixture.Db.ChangeTracker.Clear();
        var row = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, row.Status);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WakeMissingServerDoesNotReconcileAfterCancellationOrOwnershipLoss(bool cancel)
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        var polls = 0;
        fixture.Provider.RestoreStatus = (id, ct) =>
        {
            if (++polls == 1)
            {
                if (cancel)
                    cancellation.Cancel();
                else
                {
                    using var successorDb = fixture.Harness.CreateDbContext();
                    var row = successorDb.EnvironmentPowerOperations.Single(x => x.Kind == "wake");
                    row.OwnershipToken = "successor-owner";
                    row.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
                    successorDb.SaveChanges();
                }
            }
            return Task.FromResult(new ProviderServerStatus(id, "not_found", null, IsRunning: false));
        };
        var processor = CreateWakeProcessor(fixture);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(cancellation.Token));
        else
            Assert.True(await processor.ProcessNextAsync(cancellation.Token));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Kind == "wake");
        Assert.Equal(EnvironmentPowerOperationStatuses.Running, operation.Status);
        if (!cancel)
            Assert.Equal("successor-owner", operation.OwnershipToken);
        Assert.Null(operation.ErrorCode);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.DoesNotContain("start_services", fixture.Events);
    }

    [Fact]
    public async Task WakeReconcilesLateTaggedRestoreWithoutCreatingADuplicateAfterDiscoveryInterval()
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
        fixture.Provider.RestoreVisible = false;
        var wakeProcessor = CreateWakeProcessor(fixture);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        var pending = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, pending.Status);
        Assert.Equal(EnvironmentRestoreDispatchStates.Ambiguous, pending.RestoreDispatchState);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);

        await Task.Delay(TimeSpan.FromMilliseconds(10));
        Assert.True(await wakeProcessor.ProcessNextAsync(default));
        fixture.Db.ChangeTracker.Clear();
        pending = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal("provider_restore_reconciliation_required", pending.ErrorCode);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).Status);
        fixture.Provider.RestoreVisible = true;
        await Task.Delay(TimeSpan.FromMilliseconds(5));

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        Assert.Equal(1, fixture.Events.Count(x => x == "restore_server"));
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
    }

    [Fact]
    public async Task WakeReclaimsExpiredRunningWakingOperationAndReconcilesItsOriginalAllocation()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        await EnqueueWakeAsync(fixture);
        fixture.Provider.FailAfterRestoreCreation = true;
        var wakeProcessor = CreateWakeProcessor(fixture);
        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        await PersistExpiredWakeClaimAsync(fixture, "restore_pending",
            EnvironmentRestoreDispatchStates.Dispatching);

        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed, operation.Status);
        Assert.Equal(2, operation.AttemptCount);
        Assert.Equal(1, fixture.Provider.RestoreCreateCount);
        Assert.Equal("restored-server", operation.RestoreProviderServerId);
        Assert.Equal(EnvironmentPowerStates.Awake,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
    }

    [Fact]
    public async Task WakeSelectsExactRetiredSnapshotSourceAfterTwoSleepWakeCycles()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        var app = await fixture.Db.Apps.SingleAsync();
        var originalTarget = await CreateBuildTargets(fixture.Db).ResolveAsync(app, default);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var wakeProcessor = CreateWakeProcessor(fixture);
        await EnqueueWakeAsync(fixture);
        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation")).Status);
        var firstRestored = await fixture.Db.ServerInstances.SingleAsync(x =>
            x.Status != ServerInstance.RetiredStatus);
        var laterObservation = firstRestored.BuildPlatformObservedAt!.Value.AddMinutes(1);
        firstRestored.BuildPlatformObservedAt = laterObservation;
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(originalTarget,
            await CreateBuildTargets(fixture.Db).ResolveAsync(app, default));
        var firstSnapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync();
        using (var firstPlacement = System.Text.Json.JsonDocument.Parse(firstSnapshot.PlacementJson))
        {
            var lineage = firstPlacement.RootElement.GetProperty("buildTarget");
            Assert.Equal(firstRestored.Id, lineage.GetProperty("restoredServerInstanceId").GetString());
            Assert.Equal(firstRestored.ProviderServerId,
                lineage.GetProperty("restoredProviderServerId").GetString());
        }

        var organizationId = (await fixture.Db.Organizations.SingleAsync()).Id;
        var environmentId = (await fixture.Db.Apps.SingleAsync()).Id;
        var now = DateTimeOffset.UtcNow;
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "sleep-operation-second",
            OrganizationId = organizationId,
            EnvironmentId = environmentId,
            Kind = "sleep",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now
        });
        await fixture.Db.SaveChangesAsync();
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x =>
                x.Id == "sleep-operation-second")).Status);
        var secondSnapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(x =>
            x.Status == EnvironmentSnapshotStatuses.Current);
        using (var secondPlacement = System.Text.Json.JsonDocument.Parse(secondSnapshot.PlacementJson))
        {
            var source = secondPlacement.RootElement.GetProperty("snapshotSource");
            Assert.Equal(firstRestored.Id, source.GetProperty("serverInstanceId").GetString());
            Assert.Equal(firstRestored.ProviderServerId, source.GetProperty("providerServerId").GetString());
            var lineage = secondPlacement.RootElement.GetProperty("buildTarget");
            Assert.Equal("server-instance", lineage.GetProperty("serverInstanceId").GetString());
            Assert.Equal("provider-server", lineage.GetProperty("providerServerId").GetString());
            Assert.Equal(firstRestored.Id,
                lineage.GetProperty("snapshotSourceServerInstanceId").GetString());
            Assert.Equal(firstRestored.ProviderServerId,
                lineage.GetProperty("snapshotSourceProviderServerId").GetString());
            Assert.Equal(laterObservation,
                lineage.GetProperty("platformObservedAt").GetDateTimeOffset());
        }

        await EnqueueWakeAsync(fixture, "wake-operation-second");
        Assert.True(await wakeProcessor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(2, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync(x =>
                x.Id == "wake-operation-second")).Status);
        Assert.Equal(2, await fixture.Db.ServerInstances.CountAsync(x =>
            x.Status == ServerInstance.RetiredStatus));
        var currentRegistration = await fixture.Db.ServerInstances.SingleAsync(x =>
            x.Status != ServerInstance.RetiredStatus);
        Assert.Equal("restored-server-2", currentRegistration.ProviderServerId);
        Assert.Equal(originalTarget,
            await CreateBuildTargets(fixture.Db).ResolveAsync(app, default));
        Assert.Contains(await fixture.Db.ServerInstances.AsNoTracking().ToListAsync(),
            server => server.Id == firstRestored.Id && server.Status == ServerInstance.RetiredStatus);
        Assert.Contains(await fixture.Db.ServerInstances.AsNoTracking().ToListAsync(),
            server => server.Id == "server-instance" && server.Status == ServerInstance.RetiredStatus);
    }

    [Fact]
    public async Task WakeDoesNotGuessRetiredServerWhenCurrentSnapshotLacksSourceLineage()
    {
        await using var fixture = await CreateFixture(retainedAddress: false, priorSnapshot: false);
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(
            x => x.Status == EnvironmentSnapshotStatuses.Current);
        var placement = System.Text.Json.Nodes.JsonNode.Parse(snapshot.PlacementJson)!.AsObject();
        placement.Remove("snapshotSource");
        placement.Remove("buildTarget");
        snapshot.PlacementJson = placement.ToJsonString();
        await fixture.Db.SaveChangesAsync();
        await EnqueueWakeAsync(fixture);

        Assert.True(await CreateWakeProcessor(fixture).ProcessNextAsync(default));

        fixture.Db.ChangeTracker.Clear();
        var wake = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        Assert.Equal(EnvironmentPowerOperationStatuses.Failed, wake.Status);
        Assert.Equal(0, fixture.Provider.RestoreCreateCount);
        Assert.Equal(EnvironmentSnapshotStatuses.Current,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync()).Status);
        Assert.Single(await fixture.Db.ServerInstances.AsNoTracking().Where(x =>
            x.Status == ServerInstance.RetiredStatus).ToListAsync());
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
        await fixture.Db.SaveChangesAsync();

        if (kind == "wake")
        {
            Assert.True(await fixture.Processor.ProcessNextAsync(default));
            fixture.Db.ChangeTracker.Clear();
            var snapshot = await fixture.Db.EnvironmentSnapshots.SingleAsync(
                x => x.Status == EnvironmentSnapshotStatuses.Current);
            Assert.NotNull(ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson));
            Assert.Equal(EnvironmentPowerStates.Asleep,
                (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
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
            new NotConfiguredManagedDns());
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
            Options.Create(new ManagedDomainOptions()), new NotConfiguredManagedDns());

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
        bool retainedAddress, bool priorSnapshot, string? sshReferences = null, bool durableStorage = false,
        CloudProvider providerType = CloudProvider.Hetzner,
        DbContextOptions<Selfrun.Common.Data.SelfrunDbContext>? postgresOptions = null,
        string operationId = "sleep-operation", string priorSnapshotId = "old-operation",
        TimeProvider? clock = null, bool identityUpdates = true)
    {
        clock ??= TimeProvider.System;
        var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (organization, app) = await harness.SeedOrgAndAppAsync("sleep");
        var db = postgresOptions is null
            ? harness.CreateDbContext()
            : new Selfrun.Common.Data.SelfrunDbContext(postgresOptions);
        if (postgresOptions is not null)
        {
            db.Organizations.Add(organization);
            db.Apps.Add(app);
        }
        var now = DateTimeOffset.UtcNow;
        var accountId = "provider-account";
        var serverName = ManagedServerName.ForApp(organization.Slug, app.Slug);
        var providerName = providerType.ToString().ToLowerInvariant();
        var region = providerType switch
        {
            CloudProvider.DigitalOcean => "nyc1",
            CloudProvider.Vultr => "ewr",
            _ => "nbg1"
        };
        FakeProvider provider = identityUpdates
            ? new IdentityFakeProvider(organization.Slug, app.Slug, providerType)
            : new FakeProvider(organization.Slug, app.Slug, providerType);
        if (durableStorage)
            provider.AddVolume("123456", app.Id, "uploads", "provider-server");
        db.ProviderAccounts.Add(new ProviderAccount
        {
            Id = accountId,
            OrganizationId = organization.Id,
            Name = $"Synthetic {providerType}",
            ProviderType = providerType,
            CredentialPath = "synthetic/provider",
            CredentialGeneration = "test"
        });
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "server-instance",
            OrganizationId = organization.Id,
            AppId = app.Id,
            ProviderAccountId = accountId,
            Provider = providerName,
            ProviderServerId = "provider-server",
            IpAddress = "203.0.113.20",
            Region = region,
            Sku = "cx22",
            Status = "active",
            BootstrapStatus = "ready",
            BuildPlatform = "linux/amd64",
            BuildPlatformObservedAt = now,
            HostKeyFingerprint = ServerHostKeyEnrollment.Fingerprint(provider.Guest.PriorHostKeyBlob)
        });
        db.RuntimeServers.Add(new RuntimeServer
        {
            Id = "runtime-server",
            OrganizationId = organization.Id,
            AppId = app.Id,
            ProviderAccountId = accountId,
            Provider = providerName,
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
        if (durableStorage)
        {
            db.AppStorageVolumes.Add(new AppStorageVolume
            {
                Id = AppStorageService.VolumeName(app.Id, "uploads"),
                AppId = app.Id,
                OrganizationId = organization.Id,
                ProviderAccountId = accountId,
                Provider = providerName,
                Name = "uploads",
                Region = region,
                ProviderVolumeId = "123456",
                SizeGb = 10,
                Uid = 1000,
                Gid = 1000
            });
        }
        if (retainedAddress)
        {
            var addressId = providerType switch
            {
                CloudProvider.DigitalOcean => "203.0.113.20",
                CloudProvider.Vultr => "reserved-14",
                _ => "primary-ip"
            };
            db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
            {
                Id = "retained-address-row",
                EnvironmentId = app.Id,
                OrganizationId = organization.Id,
                Provider = providerName,
                ProviderAccountId = accountId,
                ProviderAddressId = addressId,
                Ipv4 = "203.0.113.20",
                Region = region,
                Datacenter = null,
                State = EnvironmentRetainedAddressStates.Assigned,
                CreatedAt = now
            });
            provider.RetainedAddress = new ProviderRetainedAddress(
                addressId, "203.0.113.20", region);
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
            Id = operationId,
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
                Id = priorSnapshotId,
                EnvironmentId = app.Id,
                OrganizationId = organization.Id,
                Provider = providerName,
                ProviderAccountId = accountId,
                ProviderImageId = "old-image",
                Region = region,
                Sku = "cx22",
                ServerName = serverName,
                AddressMode = EnvironmentAddressModes.Dynamic,
                Status = EnvironmentSnapshotStatuses.Current,
                CreatedAt = now.AddDays(-1)
            });
            provider.AddSnapshot("old-image", priorSnapshotId, organization.Id, app.Id, now.AddDays(-1));
        }
        await db.SaveChangesAsync();

        var scopes = harness.CreateScopeFactory(services =>
        {
            if (postgresOptions is not null)
                services.AddScoped(_ => new Selfrun.Common.Data.SelfrunDbContext(postgresOptions));
        });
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
            clock,
            NullLogger<EnvironmentPowerProcessor>.Instance,
            MaintenanceParticipant.CreateLocal("worker-test", clock));
        return new Fixture(harness, db, provider, dns, ssh, processor);
    }

    private static async Task EnqueueWakeAsync(
        Fixture fixture, string operationId = "wake-operation", string? deploymentId = null)
    {
        fixture.Db.ChangeTracker.Clear();
        fixture.Db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = operationId,
            OrganizationId = (await fixture.Db.Organizations.SingleAsync()).Id,
            EnvironmentId = (await fixture.Db.Apps.SingleAsync()).Id,
            Kind = "wake",
            Trigger = deploymentId is null ? "manual_cli" : "deployment",
            Status = EnvironmentPowerOperationStatuses.Queued,
            DeploymentId = deploymentId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
    }

    private static async Task<string> AddWaitingForBuildDeploymentAsync(Fixture fixture)
    {
        var app = await fixture.Db.Apps.SingleAsync();
        var lifecycle = new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System);
        var preparation = new DeploymentPreparationService(fixture.Db, lifecycle, TimeProvider.System);
        var deployment = preparation.Start(app, "waiting-build-deployment", ["web"]);
        fixture.Db.Deployments.Add(deployment);
        await fixture.Db.SaveChangesAsync();
        return deployment.Id;
    }

    private static ImageBuildTargetService CreateBuildTargets(Selfrun.Common.Data.SelfrunDbContext db) =>
        new(db, Options.Create(new RegistryOptions()), Options.Create(new ProviderPlanOptions()));

    private static async Task PersistExpiredWakeClaimAsync(
        Fixture fixture, string step, string? dispatchState = null)
    {
        fixture.Db.ChangeTracker.Clear();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync(x => x.Id == "wake-operation");
        var now = DateTimeOffset.UtcNow;
        operation.Status = EnvironmentPowerOperationStatuses.Running;
        operation.Step = step;
        operation.OwnershipToken = "expired-wake-owner";
        operation.LeaseExpiresAt = now - TimeSpan.FromSeconds(1);
        operation.AttemptCount = 1;
        operation.RestoreDispatchState = dispatchState;
        operation.RestoreDispatchedAt = dispatchState is null ? null : now - TimeSpan.FromMinutes(20);
        operation.RestoreReconcileAfter = dispatchState is null ? null : now - TimeSpan.FromSeconds(1);
        var settings = await fixture.Db.EnvironmentSleepSettings.SingleAsync();
        settings.PowerState = EnvironmentPowerStates.Waking;
        settings.StateChangedAt = now - TimeSpan.FromSeconds(1);
        await fixture.Db.SaveChangesAsync();
    }

    private static async Task AddSuccessfulPostgresDeploymentAsync(Fixture fixture)
    {
        var app = await fixture.Db.Apps.SingleAsync();
        var organization = await fixture.Db.Organizations.SingleAsync();
        var now = DateTimeOffset.UtcNow;
        fixture.Db.Deployments.Add(new Deployment
        {
            Id = "postgres-deployment",
            OrganizationId = organization.Id,
            AppId = app.Id,
            Database = DatabaseMode.Postgres,
            Status = DeploymentStatus.Succeeded,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            Services =
            [
                new DeploymentService
                {
                    Id = "postgres-api",
                    Name = "api",
                    Image = "example/api:1",
                    Port = 8080,
                    Public = true,
                    Path = "/",
                    HealthPath = "/ready"
                },
                new DeploymentService
                {
                    Id = "postgres-worker",
                    Name = "worker",
                    Image = "example/worker:1",
                    Port = 9000,
                    Public = false,
                    Path = "/",
                    HealthPath = "/health"
                }
            ]
        });
        await fixture.Db.SaveChangesAsync();
    }

    private static void AssertBefore(IReadOnlyList<string> events, string before, string after)
    {
        var ordered = events.ToList();
        Assert.True(ordered.IndexOf(before) >= 0 && ordered.IndexOf(before) < ordered.IndexOf(after),
            $"Expected '{before}' before '{after}'. Actual order: {string.Join(", ", events)}");
    }

    private static EnvironmentPowerProcessor CreateSleepProcessor(
        Fixture fixture, IServiceScopeFactory scopes) =>
        new(
            fixture.Db,
            new FakeAccountClientFactory(fixture.Provider),
            fixture.Dns,
            fixture.Ssh,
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

    private static EnvironmentWakeProcessor CreateWakeProcessor(
        Fixture fixture, IServiceScopeFactory? scopeFactory = null,
        CustomDomainVerificationService? customDomainVerification = null,
        IServerHostKeyProbe? hostKeyProbe = null, TimeSpan? missingTimeout = null,
        TimeSpan? readyTimeout = null) =>
        new(
            fixture.Db,
            new FakeAccountClientFactory(fixture.Provider),
            fixture.Dns,
            fixture.Ssh,
            Options.Create(new SshDeploymentOptions { PrivateKeyContent = "synthetic-private-key" }),
            Options.Create(new ManagedDomainOptions { Suffix = "apps.example.com", ManageDnsRecords = true }),
            Options.Create(new EnvironmentPowerOptions
            {
                HeartbeatInterval = TimeSpan.FromHours(1),
                SnapshotTimeout = TimeSpan.FromSeconds(1),
                PollInterval = TimeSpan.FromMilliseconds(1),
                RestoreDiscoveryTimeout = TimeSpan.FromMilliseconds(2),
                RestoreMissingServerTimeout = missingTimeout ?? TimeSpan.FromMilliseconds(10),
                SshReadyTimeout = readyTimeout ?? TimeSpan.FromSeconds(1),
                SnapshotDeleteAttempts = 1
            }),
            scopeFactory ?? fixture.Harness.CreateScopeFactory(),
            TimeProvider.System,
            NullLogger<EnvironmentWakeProcessor>.Instance,
            MaintenanceParticipant.CreateLocal("worker-test", TimeProvider.System),
            customDomainVerification: customDomainVerification,
            deploymentOptions: Options.Create(new DeploymentPipelineOptions
            {
                SshPublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHsynthetic selfrun@test"
            }),
            hostKeyProbe: hostKeyProbe ?? new FakeHostKeyProbe(fixture.Provider));

    private sealed class Fixture(
        WorkerSqliteTestHarness harness,
        Selfrun.Common.Data.SelfrunDbContext db,
        FakeProvider provider,
        FakeDns dns,
        FakeSsh ssh,
        EnvironmentPowerProcessor processor) : IAsyncDisposable
    {
        public WorkerSqliteTestHarness Harness { get; } = harness;
        public Selfrun.Common.Data.SelfrunDbContext Db { get; } = db;
        public FakeProvider Provider { get; } = provider;
        public FakeDns Dns { get; } = dns;
        public FakeSsh Ssh { get; } = ssh;
        public EnvironmentPowerProcessor Processor { get; } = processor;
        public IReadOnlyList<string> Events => Provider.Events;

        public async ValueTask DisposeAsync()
        {
            Provider.Guest.Dispose();
            await Db.DisposeAsync();
            await Harness.DisposeAsync();
        }
    }

    private sealed class CallbackScopeFactory(
        IServiceScopeFactory inner,
        Func<bool> shouldInvoke,
        Action callback) : IServiceScopeFactory
    {
        private int invoked;

        public IServiceScope CreateScope()
        {
            if (shouldInvoke() && Interlocked.Exchange(ref invoked, 1) == 0)
                callback();
            return inner.CreateScope();
        }
    }

    private sealed class FakeAccountClientFactory(FakeProvider provider)
        : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<IVpsProviderClient> CreateAsync(
            string organizationId, string providerAccountId, CancellationToken ct, bool allowDisabled = true) =>
            Task.FromResult<IVpsProviderClient>(provider);
    }

    private sealed class HetznerWakeHttpHandler(bool detached) : HttpMessageHandler
    {
        private string serverName = string.Empty;
        private Dictionary<string, string> labels = [];
        public List<string> Requests { get; } = [];
        public string? CreateBody { get; private set; }
        public string? AssignmentBody { get; private set; }
        public string ServerStatus { get; private set; } = "running";
        public bool Assigned { get; private set; }
        public bool WrongStatusId { get; init; }
        public bool WrongOperationLabel { get; init; }
        public bool WrongAddressAfterCreate { get; init; }
        public bool StartOff { get; init; }
        public bool FailPowerOnOnce { get; set; }
        public int RunningAssignmentRefusals { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method.Method} {path}");
            if (request.Method == HttpMethod.Get && path == "/v1/primary_ips/21")
                return Json(new
                {
                    primary_ip = new
                    {
                        id = 21, ip = WrongAddressAfterCreate && CreateBody is not null
                            ? "203.0.113.99" : "203.0.113.20", location = new { name = "nbg1" },
                        assignee_type = Assigned ? "server" : "unassigned",
                        assignee_id = Assigned ? (long?)601 : null,
                        auto_delete = false
                    }
                });
            if (request.Method == HttpMethod.Post && path == "/v1/servers")
            {
                CreateBody = await request.Content!.ReadAsStringAsync(ct);
                using var body = System.Text.Json.JsonDocument.Parse(CreateBody);
                serverName = body.RootElement.GetProperty("name").GetString()!;
                labels = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                    body.RootElement.GetProperty("labels").GetRawText())!;
                Assigned = !detached;
                if (StartOff)
                    ServerStatus = "off";
                return Json(new { server = Server() }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Get && path == "/v1/servers")
            {
                var server = Server();
                return Json(new { servers = new[] { server } });
            }
            if (request.Method == HttpMethod.Get && path == "/v1/servers/601")
                return Json(new { server = Server(WrongStatusId ? 99 : 601) });
            if (request.Method == HttpMethod.Post && path == "/v1/servers/601/actions/shutdown")
            {
                ServerStatus = "off";
                return Json(new { action = new { id = 10, status = "success" } });
            }
            if (request.Method == HttpMethod.Post && path == "/v1/servers/601/actions/poweron")
            {
                if (FailPowerOnOnce)
                {
                    FailPowerOnOnce = false;
                    return Json(new { error = new { code = "temporary_error" } }, HttpStatusCode.ServiceUnavailable);
                }
                ServerStatus = "running";
                return Json(new { action = new { id = 11, status = "success" } });
            }
            if (request.Method == HttpMethod.Post && path == "/v1/primary_ips/21/actions/assign")
            {
                AssignmentBody = await request.Content!.ReadAsStringAsync(ct);
                if (ServerStatus != "off")
                {
                    RunningAssignmentRefusals++;
                    return Json(new { error = new { code = "server_not_stopped" } }, HttpStatusCode.Conflict);
                }
                Assigned = true;
                return Json(new { action = new { id = 12, status = "success" } }, HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private object Server(int id = 601)
        {
            var observedLabels = new Dictionary<string, string>(labels);
            if (WrongOperationLabel)
                observedLabels["selfrun-restore-operation"] = "other-operation";
            return new
            {
                id, name = serverName, status = ServerStatus, labels = observedLabels,
                public_net = new { ipv4 = Assigned ? new { ip = "203.0.113.20" } : null }
            };
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = System.Net.Http.Json.JsonContent.Create(body) };
    }

    private sealed class IdentityFakeProvider(string organizationSlug, string appSlug, CloudProvider providerType)
        : FakeProvider(organizationSlug, appSlug, providerType), IVpsProviderServerIdentityClient;

    private class FakeProvider(string organizationSlug, string appSlug, CloudProvider providerType)
        : IVpsProviderClient, IVpsProviderSnapshotClient, IVpsProviderAddressClient,
            IVpsProviderOfflineAddressClient, IStorageVolumeProvider
    {
        private readonly Dictionary<string, ProviderSnapshot> snapshots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ProviderStorageVolume> volumes = new(StringComparer.Ordinal);
        public CloudProvider Provider => providerType;
        public SyntheticRestoreGuest Guest { get; } = new();
        public IVpsProviderSnapshotClient? SnapshotAdapter { get; set; }
        public IVpsProviderAddressClient? AddressAdapter { get; set; }
        public IVpsProviderOfflineAddressClient? OfflineAddressAdapter { get; set; }
        public IVpsProviderClient? StatusAdapter { get; set; }
        public bool UseSnapshotAdapterForWakePowerAndDiscovery { get; set; }
        public string ServerName => ManagedServerName.ForApp(organizationSlug, appSlug);
        public string NewSnapshotId => providerType == CloudProvider.DigitalOcean ? "21" : "new-image";
        public List<string> Events { get; } = [];
        public bool ServerExists { get; set; } = true;
        public bool ServerRunning { get; set; } = true;
        public bool RestoreVisible { get; set; } = true;
        public string ServerId { get; set; } = "provider-server";
        public string? RestoreOperationId { get; private set; }
        public int RestoreCreateCount { get; private set; }
        public int SnapshotReadCount { get; private set; }
        public IReadOnlyDictionary<string, string>? RestoreLabels { get; set; }
        private IReadOnlyList<string>? RestoreTags { get; set; }
        public string ServerIp { get; set; } = "203.0.113.20";
        public string? ServerStatusIpOverride { get; set; }
        public bool FailSnapshotCreation { get; set; }
        public bool FailAfterRestoreCreation { get; set; }
        public Exception? RestoreFailure { get; set; }
        public Func<Task>? BeforeRestoreCreate { get; set; }
        public ProviderRetainedAddress? RetainedAddress { get; set; }
        public Func<Task>? AfterSnapshotCreated { get; set; }
        public Func<Task>? BeforeSnapshotDeleted { get; set; }
        public Func<Task>? BeforeRestoreCreation { get; set; }
        public Func<Task>? BeforeAssignAddress { get; set; }
        public Func<string, CancellationToken, Task<ProviderServerStatus>>? RestoreStatus { get; set; }
        public Action? BeforeGetVolume { get; set; }
        public CreateServerRequest? LastRestoreRequest { get; private set; }

        public void AddVolume(string id, string appId, string name, string serverId)
        {
            volumes[id] = new ProviderStorageVolume(id, AppStorageService.VolumeName(appId, name), 10,
                "nbg1", serverId, new Dictionary<string, string>
                {
                    ["managed-by"] = "selfrun",
                    ["app-id"] = appId,
                    ["storage-name"] = name,
                    ["purpose"] = "customer-storage"
                });
        }

        public void AddSnapshot(string id, string operationId, string organizationId, string environmentId, DateTimeOffset createdAt)
        {
            snapshots[id] = new ProviderSnapshot(id, "old", true, 8, createdAt, ["nbg1"],
                SnapshotLabels(operationId, organizationId, environmentId));
        }

        // When set, the provider stores this exact identity instead of answering for any requested name.
        public string? StoredName { get; set; }
        public Dictionary<string, string>? StoredLabels { get; set; }
        public bool FailAfterIdentityNameUpdate { get; set; }
        public int ProviderCalls { get; private set; }
        public Exception? FindServerFailure { get; set; }

        public Dictionary<string, string> SelfrunLabels => new(StringComparer.Ordinal)
        {
            ["managed-by"] = "selfrun",
            ["customer"] = organizationSlug,
            ["app"] = appSlug,
            ["env"] = "production"
        };

        public Task<ProviderServerInfo?> GetServerAsync(string serverId, CancellationToken ct)
        {
            ProviderCalls++;
            Events.Add("get_server");
            if (!ServerExists || serverId != ServerId)
                return Task.FromResult<ProviderServerInfo?>(null);
            return Task.FromResult<ProviderServerInfo?>(new ProviderServerInfo(
                ServerId, StoredName ?? ServerName, ServerIp, ServerRunning ? "running" : "off",
                Labels: new Dictionary<string, string>(StoredLabels ?? SelfrunLabels)));
        }

        public Task<ProviderServerInfo> UpdateServerIdentityAsync(
            string serverId, string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            ProviderCalls++;
            Events.Add("update_identity");
            if (!ServerExists || serverId != ServerId)
                throw new ProviderApiException("missing", HttpStatusCode.NotFound, Provider);
            StoredName = name;
            if (FailAfterIdentityNameUpdate)
            {
                FailAfterIdentityNameUpdate = false;
                throw new HttpRequestException("Synthetic interrupted identity update.");
            }
            StoredLabels = new Dictionary<string, string>(labels);
            return Task.FromResult(new ProviderServerInfo(
                ServerId, name, ServerIp, ServerRunning ? "running" : "off",
                Labels: new Dictionary<string, string>(labels)));
        }

        public Task<ProviderServerInfo?> FindServerAsync(string name, CancellationToken cancellationToken = default)
        {
            ProviderCalls++;
            if (FindServerFailure is not null)
                throw FindServerFailure;
            if (!ServerExists)
                return Task.FromResult<ProviderServerInfo?>(null);
            if (StoredName is not null)
                return Task.FromResult<ProviderServerInfo?>(StoredName == name
                    ? new ProviderServerInfo(ServerId, name, ServerIp, ServerRunning ? "running" : "off",
                        Labels: new Dictionary<string, string>(StoredLabels ?? SelfrunLabels), Tags: RestoreTags)
                    : null);
            return Task.FromResult<ProviderServerInfo?>(new ProviderServerInfo(
                ServerId, name, ServerIp, ServerRunning ? "running" : "off",
                Labels: new Dictionary<string, string>
                {
                    ["managed-by"] = "selfrun",
                    ["customer"] = organizationSlug,
                    ["app"] = appSlug,
                    ["env"] = "production"
                }, Tags: RestoreTags));
        }

        public Task<ProviderServerInfo?> FindRestoredServerAsync(
            string serverName, string restoreOperationId, CancellationToken cancellationToken)
        {
            if (UseSnapshotAdapterForWakePowerAndDiscovery && SnapshotAdapter is not null)
                return SnapshotAdapter.FindRestoredServerAsync(serverName, restoreOperationId, cancellationToken);
            if (!ServerExists || !RestoreVisible || RestoreOperationId != restoreOperationId)
                return Task.FromResult<ProviderServerInfo?>(null);
            return Task.FromResult<ProviderServerInfo?>(new ProviderServerInfo(
                ServerId, serverName, ServerIp, ServerRunning ? "running" : "off",
                Labels: RestoreLabels, Tags: RestoreTags));
        }

        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProviderServerStatus> GetServerStatusAsync(string serverId, CancellationToken cancellationToken = default)
        {
            ProviderCalls++;
            if (RestoreStatus is not null)
                return RestoreStatus(serverId, cancellationToken);
            if (StatusAdapter is not null)
                return StatusAdapter.GetServerStatusAsync(serverId, cancellationToken);
            if (!ServerExists)
                throw new ProviderApiException("missing", HttpStatusCode.NotFound, Provider);
            return Task.FromResult(new ProviderServerStatus(serverId, ServerRunning ? "running" : "off",
                ServerStatusIpOverride ?? ServerIp, IsRunning: ServerRunning));
        }

        public Task DeleteServerAsync(string serverId, CancellationToken cancellationToken = default)
        {
            Events.Add("delete_server");
            ServerExists = false;
            ServerRunning = false;
            foreach (var volume in volumes.Where(x => x.Value.ServerId == serverId).ToArray())
                volumes[volume.Key] = volume.Value with { ServerId = null };
            return Task.CompletedTask;
        }

        public Task PowerOffAsync(string serverId, CancellationToken ct)
        {
            Events.Add("power_off");
            if (UseSnapshotAdapterForWakePowerAndDiscovery && SnapshotAdapter is not null)
                return SnapshotAdapter.PowerOffAsync(serverId, ct);
            ServerRunning = false;
            return Task.CompletedTask;
        }

        public Task PowerOnAsync(string serverId, CancellationToken ct)
        {
            Events.Add("power_on");
            if (UseSnapshotAdapterForWakePowerAndDiscovery && SnapshotAdapter is not null)
                return SnapshotAdapter.PowerOnAsync(serverId, ct);
            ServerRunning = true;
            return Task.CompletedTask;
        }

        public async Task<ProviderSnapshot> CreateSnapshotAsync(
            string serverId, string description, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            Events.Add("create_snapshot");
            if (FailSnapshotCreation)
                throw new InvalidOperationException("Synthetic snapshot failure.");
            var snapshot = new ProviderSnapshot(NewSnapshotId, description, true, 9,
                DateTimeOffset.UtcNow, ["nbg1"], new Dictionary<string, string>(labels));
            snapshots[snapshot.Id] = snapshot;
            if (AfterSnapshotCreated is not null)
                await AfterSnapshotCreated();
            return snapshot;
        }

        public Task<ProviderSnapshot?> GetSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            SnapshotReadCount++;
            snapshots.TryGetValue(snapshotId, out var snapshot);
            return Task.FromResult(snapshot);
        }

        public Task<IReadOnlyList<ProviderSnapshot>> ListSnapshotsAsync(
            IReadOnlyDictionary<string, string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderSnapshot>>(snapshots.Values
                .Where(snapshot => labels.All(label =>
                    snapshot.Labels.TryGetValue(label.Key, out var value) && value == label.Value))
                .ToArray());

        public async Task DeleteSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            if (BeforeSnapshotDeleted is not null)
                await BeforeSnapshotDeleted();
            Events.Add($"delete_snapshot:{snapshotId}");
            snapshots.Remove(snapshotId);
        }

        public async Task<ProviderServerInfo> CreateServerFromSnapshotAsync(
            CreateServerRequest request, string snapshotId, string? retainedAddressId, CancellationToken ct)
        {
            Events.Add("restore_server_start");
            if (BeforeRestoreCreation is not null)
                await BeforeRestoreCreation();
            Events.Add("restore_server");
            LastRestoreRequest = request;
            RestoreCreateCount++;
            if (BeforeRestoreCreate is not null)
                await BeforeRestoreCreate();
            if (RestoreFailure is { } restoreFailure)
            {
                RestoreFailure = null;
                throw restoreFailure;
            }
            RestoreOperationId = request.Labels?.GetValueOrDefault("selfrun-restore-operation");
            RestoreLabels = request.Labels;
            RestoreTags = request.Tags;
            if (SnapshotAdapter is not null)
            {
                var created = await SnapshotAdapter.CreateServerFromSnapshotAsync(
                    request, snapshotId, retainedAddressId, ct);
                ServerExists = true;
                ServerRunning = true;
                ServerId = created.Id;
                ServerIp = created.Ipv4Address;
                await Guest.BootFromCloudInitAsync(request.UserDataCloudInit);
                return created with { Tags = request.Tags };
            }

            ServerExists = true;
            ServerRunning = true;
            ServerId = RestoreCreateCount == 1 ? "restored-server" : $"restored-server-{RestoreCreateCount}";
            ServerIp = retainedAddressId is null ? "203.0.113.21" : "203.0.113.20";
            var restored = new ProviderServerInfo(ServerId, request.Name, ServerIp, "running",
                Labels: request.Labels, Tags: request.Tags);
            await Guest.BootFromCloudInitAsync(request.UserDataCloudInit);
            if (FailAfterRestoreCreation)
            {
                FailAfterRestoreCreation = false;
                throw new HttpRequestException("Synthetic lost restore response.");
            }
            return restored;
        }

        public Task<ProviderRetainedAddress> RetainServerAddressAsync(string serverId, CancellationToken cancellationToken = default) =>
            AddressAdapter?.RetainServerAddressAsync(serverId, cancellationToken)
                ?? Task.FromResult(RetainedAddress ?? throw new InvalidOperationException("No retained address was configured."));

        public Task<ProviderRetainedAddress?> GetRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            AddressAdapter?.GetRetainedAddressAsync(addressId, cancellationToken)
                ?? Task.FromResult(RetainedAddress?.Id == addressId ? RetainedAddress : null);

        public Task EnsureSurvivesServerDeletionAsync(string addressId, CancellationToken cancellationToken = default)
        {
            Events.Add("preserve_address");
            return Task.CompletedTask;
        }

        public async Task AssignRetainedAddressAsync(string addressId, string serverId, CancellationToken cancellationToken = default)
        {
            Events.Add("assign_address");
            if (BeforeAssignAddress is not null)
                await BeforeAssignAddress();
            if (AddressAdapter is not null)
            {
                await AddressAdapter.AssignRetainedAddressAsync(addressId, serverId, cancellationToken);
                return;
            }
            ServerIp = RetainedAddress?.Ipv4Address ?? ServerIp;
        }

        public Task<bool> RequiresOfflineAssignmentAsync(
            string addressId, string expectedIpv4, string serverId, CancellationToken cancellationToken = default) =>
            OfflineAddressAdapter?.RequiresOfflineAssignmentAsync(addressId, expectedIpv4, serverId, cancellationToken)
                ?? Task.FromResult(false);

        public Task ReleaseRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            AddressAdapter?.ReleaseRetainedAddressAsync(addressId, cancellationToken) ?? Task.CompletedTask;

        public Task<ProviderStorageVolume?> FindVolumeAsync(string name, CancellationToken ct) =>
            Task.FromResult(volumes.Values.FirstOrDefault(x => x.Name == name));

        public Task<ProviderStorageVolume?> GetVolumeAsync(string id, CancellationToken ct)
        {
            BeforeGetVolume?.Invoke();
            volumes.TryGetValue(id, out var volume);
            return Task.FromResult(volume);
        }

        public Task<ProviderStorageVolume> CreateVolumeAsync(
            string name, int sizeGb, string region, IReadOnlyDictionary<string, string> labels, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AttachVolumeAsync(string id, string serverId, CancellationToken ct)
        {
            Events.Add("attach_volume");
            volumes[id] = volumes[id] with { ServerId = serverId };
            return Task.CompletedTask;
        }

        public Task ResizeVolumeAsync(string id, int sizeGb, CancellationToken ct) =>
            throw new NotSupportedException();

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

    private sealed class FakeCustomDomainDnsResolver(string token, string ipv4Address)
        : ICustomDomainDnsResolver
    {
        public List<(string Hostname, int Type)> Queries { get; } = [];

        public Task<IReadOnlyList<string>> QueryAsync(
            string hostname, int type, CancellationToken cancellationToken)
        {
            Queries.Add((hostname, type));
            IReadOnlyList<string> answers = type switch
            {
                16 => [$"\"{token}\""],
                1 => [ipv4Address],
                _ => []
            };
            return Task.FromResult(answers);
        }
    }

    private sealed class FakeSsh(List<string> events) : ISshDeploymentClient
    {
        public List<string> Commands { get; } = [];
        public List<SshTarget> Targets { get; } = [];
        public bool FailServiceStart { get; set; }
        public bool FailQuiesce { get; set; }
        public Action<string>? AfterCommand { get; set; }

        public Task<SshDeploymentResult> ExecuteDeploymentAsync(
            SshDeploymentRequest request, Func<string, string, Task> onLogLine, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> ExecuteCommandAsync(
            SshTarget target, string username, string privateKeyContent, string command,
            Func<string, string, Task> onLogLine, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            Targets.Add(target);
            events.Add(command.Contains(" compose ") && command.Contains(" stop", StringComparison.Ordinal)
                ? "quiesce"
                : "start_services");
            AfterCommand?.Invoke(command);
            if (FailQuiesce && events[^1] == "quiesce")
                return Task.FromResult(1);
            return Task.FromResult(FailServiceStart && command.Contains("compose up", StringComparison.Ordinal)
                ? 1
                : 0);
        }
    }

    private sealed class FakeHostKeyProbe(FakeProvider provider, Action? beforeObservation = null) : IServerHostKeyProbe
    {
        public Task<SshHostKeyObservation?> ObserveAsync(
            string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
        {
            beforeObservation?.Invoke();
            return Task.FromResult(provider.Guest.ReadObservation());
        }
    }
}

file sealed class NotConfiguredManagedDns : Selfrun.Common.Providers.Dns.IManagedDnsCredentialProvider
{
    public Task<Selfrun.Common.Providers.Dns.ManagedDnsCredentialResolution?> ResolveAsync(CancellationToken ct) =>
        Task.FromResult<Selfrun.Common.Providers.Dns.ManagedDnsCredentialResolution?>(null);

    public Task<string> GetSourceAsync(CancellationToken ct) => Task.FromResult(Selfrun.Common.Contracts.ManagedDnsSources.None);
}
