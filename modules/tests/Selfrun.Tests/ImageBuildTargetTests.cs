using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Tests;

public sealed class ImageBuildTargetTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private SelfrunDbContext _db = default!;
    private readonly SelfrunApp _app = new() { Id = "app_target", OrganizationId = "org_target", Slug = "target", Name = "Target" };
    private ImageBuildTargetService Targets(RegistryOptions? registry = null) => new(_db, Options.Create(registry ?? new RegistryOptions()), Options.Create(new ProviderPlanOptions()));

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.Organizations.Add(new Organization { Id = _app.OrganizationId, Slug = "target", Name = "Target" });
        _db.Apps.Add(_app);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task New_app_requires_explicit_provider_sku_platform_and_does_not_provision()
    {
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
        var target = await Targets(new RegistryOptions { PlannedPlatforms = { ["Hetzner_cx23"] = "linux/amd64" } }).ResolveAsync(_app, default);
        Assert.Equal("linux/amd64", target.Platform);
        Assert.Equal(64, target.Version.Length);
        Assert.Empty(await _db.ServerInstances.ToListAsync());
    }

    [Fact]
    public async Task Existing_server_requires_observation_and_target_changes_with_provider_identity()
    {
        var server = Server();
        _db.ServerInstances.Add(server);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
        server.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        server.BuildPlatform = "linux/arm64";
        await _db.SaveChangesAsync();
        var first = await Targets().ResolveAsync(_app, default);
        Assert.Equal("linux/arm64", first.Platform);
        server.ProviderServerId = "replacement";
        await _db.SaveChangesAsync();
        var changed = await Targets().ResolveAsync(_app, default);
        Assert.NotEqual(first.Version, changed.Version);
        var request = new CreateImagePublicationRequest(
            "web", new string('b', 64), first, Guid.NewGuid().ToString("D"));
        var error = Assert.Throws<RegistryImageValidationException>(() =>
            new ImagePublicationLifecycleService(new IdGenerator(), TimeProvider.System).Create(_app, request, changed));
        Assert.Equal(ImagePublicationErrors.PlatformChanged, error.Code);
    }

    [Fact]
    public async Task Verified_sleep_and_wake_of_same_placement_preserves_build_target()
    {
        var account = new ProviderAccount
        {
            Id = "target-account",
            OrganizationId = _app.OrganizationId,
            Name = "Target",
            ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
            CredentialPath = "synthetic/path",
            CredentialGeneration = "test"
        };
        var server = Server();
        server.ProviderAccountId = account.Id;
        server.Sku = "cx23";
        server.BuildPlatform = "linux/amd64";
        server.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        var runtime = new RuntimeServer
        {
            Id = "runtime_target",
            OrganizationId = _app.OrganizationId,
            AppId = _app.Id,
            Provider = server.Provider,
            ProviderAccountId = account.Id,
            ProviderServerId = server.ProviderServerId
        };
        _db.ProviderAccounts.Add(account);
        _db.ServerInstances.Add(server);
        _db.RuntimeServers.Add(runtime);
        await _db.SaveChangesAsync();

        var awakeTarget = await Targets().ResolveAsync(_app, default);
        var observedAt = server.BuildPlatformObservedAt.Value;
        var lineage = new ImageBuildTargetSnapshotLineage(
            1, server.Id, server.ProviderServerId!, server.Id, server.ProviderServerId!,
            account.Id, server.Provider,
            server.Region, server.Sku, server.BuildPlatform!, observedAt);
        server.Status = ServerInstance.RetiredStatus;
        runtime.ProviderServerId = null;
        var sleepOperation = new EnvironmentPowerOperation
        {
            Id = "snapshot_target",
            EnvironmentId = _app.Id,
            OrganizationId = _app.OrganizationId,
            Kind = "sleep",
            Trigger = "manual_cli",
            Status = EnvironmentPowerOperationStatuses.Completed,
            Step = "completed",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var placement = JsonSerializer.Serialize(new
        {
            volumeIds = Array.Empty<string>(),
            sshKeyReferences = Array.Empty<string>(),
            buildTarget = lineage
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        _db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
        {
            EnvironmentId = _app.Id,
            PowerState = EnvironmentPowerStates.Asleep,
            StateChangedAt = DateTimeOffset.UtcNow
        });
        _db.EnvironmentPowerOperations.Add(sleepOperation);
        _db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = sleepOperation.Id,
            EnvironmentId = _app.Id,
            OrganizationId = _app.OrganizationId,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "snapshot-image",
            Region = server.Region,
            Sku = server.Sku,
            ServerName = "target",
            AddressMode = EnvironmentAddressModes.Dynamic,
            Status = EnvironmentSnapshotStatuses.Current,
            PlacementJson = placement,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync();

        var asleepTarget = await Targets().ResolveAsync(_app, default);
        Assert.Equal(awakeTarget, asleepTarget);
        Assert.Equal("linux/amd64", asleepTarget.Platform);
        var snapshot = await _db.EnvironmentSnapshots.SingleAsync(x => x.Id == sleepOperation.Id);
        var pendingServer = Server();
        pendingServer.Id = "server-pending";
        pendingServer.ProviderAccountId = account.Id;
        pendingServer.Sku = server.Sku;
        pendingServer.Image = snapshot.ProviderImageId;
        pendingServer.Status = "provisioning";
        pendingServer.BootstrapStatus = "pending";
        pendingServer.ProviderServerId = null;
        pendingServer.BuildPlatform = null;
        pendingServer.BuildPlatformObservedAt = null;
        var wakeOperation = new EnvironmentPowerOperation
        {
            Id = "wake_target",
            EnvironmentId = _app.Id,
            OrganizationId = _app.OrganizationId,
            Kind = "wake",
            Trigger = "deployment",
            Status = EnvironmentPowerOperationStatuses.Running,
            Step = "restore_pending",
            OwnershipToken = "wake-owner",
            LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.ServerInstances.Add(pendingServer);
        _db.EnvironmentPowerOperations.Add(wakeOperation);
        _db.EnvironmentSleepSettings.Single().PowerState = EnvironmentPowerStates.Waking;
        snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetPendingRestore(
            snapshot.PlacementJson, wakeOperation.Id, snapshot.Id, pendingServer.Id);
        await _db.SaveChangesAsync();

        var pendingTarget = await Targets().ResolveAsync(_app, default);
        Assert.Equal(awakeTarget, pendingTarget);
        var pendingPlacement = snapshot.PlacementJson;
        foreach (var invalidMarker in new[]
        {
            (WakeOperationId: "other-wake", SnapshotId: snapshot.Id, ServerInstanceId: pendingServer.Id),
            (WakeOperationId: wakeOperation.Id, SnapshotId: "other-snapshot", ServerInstanceId: pendingServer.Id),
            (WakeOperationId: wakeOperation.Id, SnapshotId: snapshot.Id, ServerInstanceId: "other-server")
        })
        {
            snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetPendingRestore(
                pendingPlacement, invalidMarker.WakeOperationId, invalidMarker.SnapshotId, invalidMarker.ServerInstanceId);
            await _db.SaveChangesAsync();
            await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
        }
        snapshot.PlacementJson = pendingPlacement;
        await _db.SaveChangesAsync();

        var registryOptions = Options.Create(new RegistryOptions
        {
            Enabled = true,
            PublicUrl = "https://registry.example.invalid"
        });
        var ids = new IdGenerator();
        var clock = TimeProvider.System;
        var publications = new ImagePublicationService(_db, registryOptions, Targets(registryOptions.Value),
            new ImagePublicationLifecycleService(ids, clock),
            new RegistryClient(new HttpClient(), registryOptions, new RegistryTokens(registryOptions, clock), clock),
            new ControlPlaneAuthorization(_db), ids, clock, new AuditEventService(_db, ids, clock));
        var actor = new ActorIdentity("api_key", null, "key", _app.OrganizationId, new HashSet<string>());
        var publication = await publications.CreateAsync(_app,
            new CreateImagePublicationRequest("web", new string('b', 64), pendingTarget, Guid.NewGuid().ToString("D")),
            actor, default);
        Assert.Equal(awakeTarget.Version, publication.TargetVersion);

        wakeOperation.Status = EnvironmentPowerOperationStatuses.Failed;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
        wakeOperation.Status = EnvironmentPowerOperationStatuses.Running;
        pendingServer.Status = "active";
        pendingServer.BootstrapStatus = "ready";
        pendingServer.ProviderServerId = "restored-provider-id";
        pendingServer.BuildPlatform = server.BuildPlatform;
        pendingServer.BuildPlatformObservedAt = observedAt;
        runtime.ProviderServerId = pendingServer.ProviderServerId;
        snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetRestoredServer(
            snapshot.PlacementJson, pendingServer.Id, pendingServer.ProviderServerId);
        await _db.SaveChangesAsync();
        var restoredTarget = await Targets(registryOptions.Value).ResolveAsync(_app, default);
        Assert.Equal(awakeTarget, restoredTarget);
        Assert.Equal(publication.TargetVersion, restoredTarget.Version);
        pendingServer.BuildPlatformObservedAt = observedAt.AddMinutes(1);
        await _db.SaveChangesAsync();
        Assert.Equal(awakeTarget, await Targets(registryOptions.Value).ResolveAsync(_app, default));
        pendingServer.BuildPlatformObservedAt = observedAt.AddTicks(-1);
        await _db.SaveChangesAsync();
        Assert.NotEqual(awakeTarget, await Targets(registryOptions.Value).ResolveAsync(_app, default));
        pendingServer.BuildPlatformObservedAt = observedAt.AddMinutes(1);
        pendingServer.BuildPlatform = "linux/arm64";
        await _db.SaveChangesAsync();
        var changedPlatformTarget = await Targets(registryOptions.Value).ResolveAsync(_app, default);
        Assert.Equal("linux/arm64", changedPlatformTarget.Platform);
        Assert.NotEqual(awakeTarget, changedPlatformTarget);
        pendingServer.BuildPlatform = "linux/amd64";
        pendingServer.ProviderServerId = "unrelated-replacement";
        runtime.ProviderServerId = pendingServer.ProviderServerId;
        await _db.SaveChangesAsync();
        Assert.NotEqual(awakeTarget, await Targets().ResolveAsync(_app, default));
    }

    [Fact]
    public async Task Retired_server_cannot_supply_a_build_target_or_block_its_replacement()
    {
        var retired = Server();
        retired.Status = ServerInstance.RetiredStatus;
        retired.BuildPlatform = "linux/amd64";
        retired.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        _db.ServerInstances.Add(retired);
        await _db.SaveChangesAsync();
        var targets = Targets(new RegistryOptions { PlannedPlatforms = { ["Hetzner_cx23"] = "linux/amd64" } });
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => targets.ResolveAsync(_app, default));

        var replacement = Server();
        replacement.Id = "server-replacement";
        replacement.ProviderServerId = "replacement";
        replacement.BuildPlatform = "linux/arm64";
        replacement.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        _db.ServerInstances.Add(replacement);
        await _db.SaveChangesAsync();

        Assert.Equal("linux/arm64", (await targets.ResolveAsync(_app, default)).Platform);
    }

    [Theory]
    [InlineData(AppPlan.P0D0, "DigitalOcean_s_1vcpu_512mb_10gb", "linux/amd64")]
    [InlineData(AppPlan.P0D1, "DigitalOcean_s_1vcpu_1gb", "linux/amd64")]
    [InlineData(AppPlan.P0D2, "DigitalOcean_s_1vcpu_2gb", "linux/amd64")]
    [InlineData(AppPlan.P0D0, "DigitalOcean_s_1vcpu_512mb_10gb", "linux/arm64")]
    public async Task New_DigitalOcean_app_uses_environment_safe_sku_key_and_configured_platform(
        AppPlan plan, string platformKey, string platform)
    {
        _app.Plan = plan;
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));

        var options = new RegistryOptions();
        options.PlannedPlatforms[platformKey] = platform;
        var target = await Targets(options).ResolveAsync(_app, default);

        Assert.Equal(platform, target.Platform);
        Assert.Empty(await _db.ServerInstances.ToListAsync());
    }

    [Fact]
    public async Task Foreign_server_registration_cannot_supply_a_build_platform()
    {
        _db.Organizations.Add(new Organization { Id = "org_foreign", Slug = "foreign", Name = "Foreign" });
        var server = Server();
        server.OrganizationId = "org_foreign";
        server.BuildPlatform = "linux/amd64";
        server.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        _db.ServerInstances.Add(server);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
    }

    [Fact]
    public async Task Named_plan_build_target_uses_account_scope_and_platform_without_global_mapping()
    {
        var account = new ProviderAccount { Id = "account-a", OrganizationId = _app.OrganizationId,
            Name = "Hetzner secondary", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
            CredentialPath = "synthetic/path", CredentialGeneration = "test" };
        var plan = new ProviderPlan { Id = "named-plan", OrganizationId = _app.OrganizationId,
            ProviderAccount = account, ProviderAccountId = account.Id, Name = "Meu plano", NormalizedName = "MEU PLANO",
            Region = "nbg1", Sku = "cax11", BuildPlatform = "linux/arm64" };
        _db.ProviderPlans.Add(plan);
        _app.PlanId = plan.Id;
        await _db.SaveChangesAsync();
        var first = await Targets().ResolveAsync(_app, default);
        Assert.Equal("linux/arm64", first.Platform);
        var deployment = new Deployment { Id = "target-reservation", AppId = _app.Id, OrganizationId = _app.OrganizationId };
        var catalog = new ProviderCatalogService(_db, new IdGenerator(), TimeProvider.System);
        await catalog.ReserveAsync(_app, deployment, default);
        plan.Name = "Renamed plan";
        plan.NormalizedName = "RENAMED PLAN";
        plan.Revision++;
        await _db.SaveChangesAsync();
        Assert.Equal(first.Version, (await Targets().ResolveAsync(_app, default)).Version);
        var secondAccount = new ProviderAccount { Id = "account-b", OrganizationId = _app.OrganizationId,
            Name = "Hetzner third", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
            CredentialPath = "synthetic/other", CredentialGeneration = "test" };
        _db.ProviderAccounts.Add(secondAccount);
        plan.ProviderAccount = secondAccount;
        plan.ProviderAccountId = secondAccount.Id;
        await _db.SaveChangesAsync();
        Assert.NotEqual(first.Version, (await Targets().ResolveAsync(_app, default)).Version);
        Assert.Empty(await _db.ServerInstances.ToListAsync());
    }

    [Fact]
    public async Task Same_external_id_in_a_different_runtime_account_cannot_supply_build_identity()
    {
        var account = new ProviderAccount { Id = "target-account-a", OrganizationId = _app.OrganizationId,
            Name = "A", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
            CredentialPath = "synthetic/path", CredentialGeneration = "test" };
        var other = new ProviderAccount { Id = "target-account-b", OrganizationId = _app.OrganizationId,
            Name = "B", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
            CredentialPath = "synthetic/other", CredentialGeneration = "test" };
        _db.ProviderAccounts.AddRange(account, other);
        var server = Server();
        server.ProviderAccountId = account.Id;
        server.BuildPlatform = "linux/amd64";
        server.BuildPlatformObservedAt = DateTimeOffset.UtcNow;
        _db.ServerInstances.Add(server);
        _db.RuntimeServers.Add(new RuntimeServer { Id = "runtime-account-mismatch", OrganizationId = _app.OrganizationId,
            AppId = _app.Id, Provider = server.Provider, ProviderAccountId = other.Id, ProviderServerId = server.ProviderServerId });
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => Targets().ResolveAsync(_app, default));
    }

    private ServerInstance Server() => new()
    {
        Id = "server_target",
        AppId = _app.Id,
        OrganizationId = _app.OrganizationId,
        Provider = "Hetzner",
        ProviderServerId = "original",
        Region = "nbg1",
        Status = "running",
        BootstrapStatus = "ready"
    };

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
