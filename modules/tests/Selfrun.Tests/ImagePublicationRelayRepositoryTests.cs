using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ImagePublicationRelayRepositoryTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private SelfrunDbContext _db = default!;
    private readonly SelfrunApp _app = new()
    {
        Id = "app_relay_repository",
        OrganizationId = "org_relay_repository",
        Slug = "relay-repository",
        Name = "Relay repository"
    };

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(_connection).Options
        );
        await _db.Database.EnsureCreatedAsync();
        _db.Organizations.Add(new Organization
        {
            Id = _app.OrganizationId,
            Slug = "relay-repository",
            Name = "Relay repository"
        });
        _db.Apps.Add(_app);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task Cancellation_during_a_live_claim_blocks_completion_until_worker_cleanup()
    {
        var publication = NewPublication();
        var plan = NewPlan(publication, ImagePublicationRelayPlanState.Sealed);
        _db.ImagePublications.Add(publication);
        _db.ImagePublicationRelayPlans.Add(plan);
        await _db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var repository = Repository();
        var claim = await repository.ClaimNextAsync("relay-worker", now, TimeSpan.FromMinutes(2), default);

        Assert.NotNull(claim);
        var snapshot = await repository.LoadClaimedSnapshotAsync(publication.Id, claim!.LeaseToken, default);
        Assert.Equal(plan.ManifestBytes, snapshot!.ManifestBytes);
        Assert.Equal(plan.ManifestSizeBytes, snapshot.ManifestSizeBytes);

        Assert.Equal(
            ImagePublicationRelayCancelResult.Requested,
            await repository.RequestCancelAsync(publication.Id, default)
        );
        Assert.Equal(
            ImagePublicationRelayLeaseResult.CancellationRequested,
            await repository.RenewLeaseAsync(
                publication.Id,
                claim.LeaseToken,
                now.AddSeconds(1),
                TimeSpan.FromMinutes(2),
                default
            )
        );
        Assert.Equal(
            ImagePublicationRelayFinishResult.CancellationRequested,
            await repository.CompleteAsync(publication.Id, claim.LeaseToken, plan.ExpectedManifestDigest, default)
        );

        Assert.True(await repository.CompleteCancelAsync(publication.Id, claim.LeaseToken, default));
        Assert.False(await repository.CompleteCancelAsync(publication.Id, claim.LeaseToken, default));
        Assert.Equal(
            ImagePublicationStatus.Canceled,
            (await _db.ImagePublications.SingleAsync(x => x.Id == publication.Id)).Status
        );
    }

    [Fact]
    public async Task Reserve_rejection_leaves_import_claim_live_and_unmodified()
    {
        var publication = NewPublication();
        var plan = NewPlan(publication, ImagePublicationRelayPlanState.Importing);
        plan.LeaseToken = "lease-token";
        plan.LeaseOwner = "relay-worker";
        plan.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        plan.ReservedBytes = 10;
        plan.ConfigDigest = "sha256:" + new string('c', 64);
        plan.ConfigSizeBytes = 10;
        plan.ConfigBytes = new byte[10];
        plan.ConfigImportState = ImagePublicationRelayBlobState.Pending;
        _db.ImagePublications.Add(publication);
        _db.ImagePublicationRelayPlans.Add(plan);
        await _db.SaveChangesAsync();

        var repository = Repository("/no/such/registry-storage");

        Assert.Equal(
            ImagePublicationRelayChargeResult.ReserveExceeded,
            await repository.ChargeImportBytesAsync(
                publication.Id,
                "lease-token",
                plan.ConfigDigest,
                10,
                default
            )
        );

        var persisted = await _db.ImagePublicationRelayPlans.SingleAsync(x => x.PublicationId == publication.Id);
        Assert.Equal(10, persisted.ReservedBytes);
        Assert.Equal(0, persisted.ChargedBytes);
        Assert.Equal(ImagePublicationRelayBlobState.Pending, persisted.ConfigImportState);
        Assert.Equal(
            ImagePublicationRelayLeaseResult.Renewed,
            await repository.RenewLeaseAsync(
                publication.Id,
                "lease-token",
                DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(2),
                default
            )
        );
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private ImagePublicationRelayRepository Repository(string? storagePath = null)
    {
        var ids = new IdGenerator();
        var options = new RegistryOptions { StoragePath = storagePath ?? AppContext.BaseDirectory };
        var clock = TimeProvider.System;
        return new ImagePublicationRelayRepository(
            _db,
            Options.Create(options),
            new ImagePublicationLifecycleService(ids, clock),
            new AuditEventService(_db, ids, clock),
            clock
        );
    }

    private ImagePublication NewPublication()
    {
        var target = new ImageBuildTarget(new string('a', 64), "linux/amd64");
        var lifecycle = new ImagePublicationLifecycleService(new IdGenerator(), TimeProvider.System);
        var publication = lifecycle.Create(
            _app,
            new CreateImagePublicationRequest(
                "api",
                new string('b', 64),
                target,
                Guid.NewGuid().ToString("D"),
                ImagePublicationTransports.Relay
            ),
            target
        );
        publication.Status = ImagePublicationStatus.Importing;
        return publication;
    }

    private static ImagePublicationRelayPlan NewPlan(
        ImagePublication publication,
        ImagePublicationRelayPlanState state
    ) => new()
    {
        PublicationId = publication.Id,
        ManifestBytes = [1, 2, 3],
        ExpectedManifestDigest = "sha256:" + new string('d', 64),
        ManifestSizeBytes = 3,
        ManifestImportState = ImagePublicationRelayBlobState.Pending,
        ConfigBytes = [4],
        ConfigDigest = "sha256:" + new string('c', 64),
        ConfigSizeBytes = 1,
        ConfigMediaType = "application/vnd.oci.image.config.v1+json",
        ConfigImportState = ImagePublicationRelayBlobState.AlreadyPresent,
        TotalSizeBytes = 4,
        ReservedBytes = 3,
        ObjectPrefix = "relay/org/app/publication",
        State = state,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Revision = 1
    };
}
