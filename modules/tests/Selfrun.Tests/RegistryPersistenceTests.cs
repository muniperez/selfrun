using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Registry;
using Selfrun.Common.Auth;
using Microsoft.Extensions.Options;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Selfrun.Tests;

public sealed class RegistryPersistenceTests : IAsyncLifetime
{
    private SqliteConnection? _sqlite;
    private DbContextOptions<SelfrunDbContext> _options = default!;
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private SelfrunApp _app = default!;

    public async Task InitializeAsync()
    {
        var postgres = Environment.GetEnvironmentVariable("SELFRUN_REGISTRY_TEST_CONNECTION");
        var builder = new DbContextOptionsBuilder<SelfrunDbContext>();
        if (string.IsNullOrWhiteSpace(postgres))
        {
            _sqlite = new SqliteConnection("Data Source=:memory:");
            await _sqlite.OpenAsync();
            builder.UseSqlite(_sqlite);
        }
        else { builder.UseNpgsql(postgres); }
        _options = builder.Options;
        await using var db = CreateContext();
        if (_sqlite is null) { await db.Database.MigrateAsync(); }
        else { await db.Database.EnsureCreatedAsync(); }
        await SeedAppAsync(db);
    }

    private async Task SeedAppAsync(SelfrunDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var org = new Organization { Id = "org_" + _suffix, Slug = "org-" + _suffix, Name = "Registry test", CreatedAt = now, UpdatedAt = now };
        _app = new SelfrunApp { Id = "app_" + _suffix, OrganizationId = org.Id, Slug = "app-" + _suffix, Name = "Registry test", CreatedAt = now, UpdatedAt = now };
        db.Organizations.Add(org);
        db.Apps.Add(_app);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Duplicate_publication_request_cannot_create_two_candidates()
    {
        var key = Guid.NewGuid().ToString("D");
        var first = Publication(key);
        await using (var db = CreateContext())
        {
            db.ImagePublications.Add(first);
            await db.SaveChangesAsync();
        }
        await using var duplicate = CreateContext();
        duplicate.ImagePublications.Add(Publication(key));
        await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
    }

    [Fact]
    public async Task Stale_completion_cannot_overwrite_publication_revision()
    {
        var publication = Publication();
        await using (var seed = CreateContext())
        {
            seed.ImagePublications.Add(publication);
            await seed.SaveChangesAsync();
        }
        await using var first = CreateContext();
        await using var second = CreateContext();
        var a = await first.ImagePublications.SingleAsync(x => x.Id == publication.Id);
        var b = await second.ImagePublications.SingleAsync(x => x.Id == publication.Id);
        a.Status = ImagePublicationStatus.Uploading;
        a.Revision++;
        await first.SaveChangesAsync();
        b.Status = ImagePublicationStatus.Failed;
        b.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await using var check = CreateContext();
        Assert.Equal(ImagePublicationStatus.Uploading, (await check.ImagePublications.FindAsync(publication.Id))!.Status);
    }

    [Fact]
    public async Task Importing_relay_publication_persists_status_and_transport()
    {
        var publication = Publication();
        publication.Status = ImagePublicationStatus.Importing;
        publication.Transport = ImagePublicationTransports.Relay;
        await using (var seed = CreateContext())
        {
            seed.ImagePublications.Add(publication);
            await seed.SaveChangesAsync();
        }

        await using var check = CreateContext();
        var persisted = await check.ImagePublications.SingleAsync(x => x.Id == publication.Id);

        Assert.Equal(ImagePublicationStatus.Importing, persisted.Status);
        Assert.Equal(ImagePublicationTransports.Relay, persisted.Transport);
    }

    [Fact]
    public async Task Sessions_retain_accounting_after_revocation_and_reject_stale_updates()
    {
        var publication = Publication();
        var session = new RegistrySession
        {
            Id = "rs_" + _suffix, OrganizationId = _app.OrganizationId, AppId = _app.Id,
            ImagePublicationId = publication.Id, SubjectId = "api_key_test", CredentialHash = "hash_" + _suffix,
            Kind = RegistrySessionKind.Push, ReservedBytes = 2048, ChargedBytes = 512,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        await using (var seed = CreateContext())
        {
            seed.ImagePublications.Add(publication);
            seed.RegistrySessions.Add(session);
            await seed.SaveChangesAsync();
        }
        await using var first = CreateContext();
        await using var second = CreateContext();
        var a = await first.RegistrySessions.SingleAsync(x => x.Id == session.Id);
        var b = await second.RegistrySessions.SingleAsync(x => x.Id == session.Id);
        a.RevokedAt = DateTimeOffset.UtcNow;
        a.Revision++;
        await first.SaveChangesAsync();
        b.ChargedBytes += 100;
        b.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await using var check = CreateContext();
        var retained = (await check.RegistrySessions.FindAsync(session.Id))!;
        Assert.NotNull(retained.RevokedAt);
        Assert.Equal(2048, retained.ReservedBytes);
        Assert.Equal(512, retained.ChargedBytes);
        Assert.Null(retained.ReclaimedAt);
    }

    [Fact]
    public async Task Bound_publication_cannot_be_deleted_and_survives_service_state_replay()
    {
        var publication = Publication();
        publication.Status = ImagePublicationStatus.Ready;
        var lifecycle = new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System);
        var deployment = lifecycle.CreateQueued(_app, new CreateDeploymentRequest(_app.Id, "none", null,
            [new DeploymentServiceRequest("api", null, 8080, true, "/", "/health", ImagePublicationId: publication.Id)]));
        deployment.Status = DeploymentStatus.Succeeded;
        deployment.Services[0].Image = "registry.example.invalid/" + publication.Repository + "@sha256:" + new string('a', 64);
        await using (var seed = CreateContext())
        {
            seed.ImagePublications.Add(publication);
            seed.Deployments.Add(deployment);
            await seed.SaveChangesAsync();
        }
        await using (var read = CreateContext())
        {
            var active = await new DeploymentServiceSetService().BuildActiveServicesAsync(read, _app.Id, default);
            Assert.Equal(publication.Id, Assert.Single(active).ImagePublicationId);
            Assert.Equal(deployment.Services[0].Image, active[0].Image);
        }
        await using var delete = CreateContext();
        delete.ImagePublications.Remove((await delete.ImagePublications.FindAsync(publication.Id))!);
        await Assert.ThrowsAsync<DbUpdateException>(() => delete.SaveChangesAsync());
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public async Task Retention_counts_distinct_successes_and_protects_active_deployments(int? configured, int previous)
    {
        await using var db = CreateContext();
        var images = Enumerable.Range(0, 9).Select(i => ReadyImage(i == 4 ? 5 : i)).ToArray();
        db.ImagePublications.AddRange(images);
        for (var i = 0; i < images.Length; i++)
        {
            db.Deployments.Add(Release(images[i], i, i switch
            {
                6 => DeploymentStatus.Deploying,
                7 => DeploymentStatus.Failed,
                8 => DeploymentStatus.Canceled,
                _ => DeploymentStatus.Succeeded
            }));
        }
        // A service omitted by the newer releases still has its own current image.
        var worker = ReadyImage(0, serviceName: "worker");
        db.ImagePublications.Add(worker);
        db.Deployments.Add(Release(worker, -1));
        await db.SaveChangesAsync();
        var settings = RegistrySettings();
        if (configured is { } count) { settings.PreviousImagesToKeep = count; }
        var publications = RegistryServices(db, settings).Publications;
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        var keptApi = images.Where(x => x.RetiredAt == null).Select(x => x.Id).ToArray();
        Assert.Equal(images.Take(4).TakeLast(previous).Concat([images[5], images[6]]).Select(x => x.Id), keptApi);
        Assert.Null(worker.RetiredAt);
        Assert.Equal(images.Length - keptApi.Length, await db.AuditEvents.CountAsync(x =>
            x.AppId == _app.Id && x.Action == "image_publication.retired"));
        Assert.Equal(images[4].RetiredAt, ImagePublicationService.Response(images[4]).RetiredAt);
    }

    [Fact]
    public async Task Admission_at_cap_frees_capacity_and_preserves_rollback_bindings()
    {
        await using var db = CreateContext();
        var settings = RegistrySettings();
        var target = await SetVerifiedTargetAsync(db, settings);
        var images = Enumerable.Range(0, 128).Select(i => ReadyImage(i, target)).ToArray();
        var releases = images.Select((image, i) => Release(image, i)).ToArray();
        db.ImagePublications.AddRange(images);
        db.Deployments.AddRange(releases);
        await db.SaveChangesAsync();

        var publications = RegistryServices(db, settings).Publications;
        var created = await publications.CreateAsync(_app, new CreateImagePublicationRequest("api", new string('e', 64), target,
            Guid.NewGuid().ToString("D")), TestActor, default);
        Assert.Equal(5, await db.ImagePublications.CountAsync(x => x.AppId == _app.Id && x.RetiredAt == null));
        var active = Assert.Single(await new DeploymentServiceSetService().BuildActiveServicesAsync(db, _app.Id, default));
        Assert.Equal(images[^1].Id, active.ImagePublicationId);
        foreach (var release in releases.TakeLast(4))
        {
            await publications.FinalizeDeploymentAsync(_app, release, default);
            Assert.EndsWith("@" + release.Services[0].ImageDigest, release.Services[0].Image);
        }
        var retired = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            publications.FinalizeDeploymentAsync(_app, releases[^5], default));
        Assert.Equal(ImagePublicationErrors.Incomplete, retired.Code);

        created.Status = ImagePublicationStatus.Ready;
        created.ManifestDigest = "sha256:" + new string('f', 64);
        created.SizeBytes = 1;
        var deployment = Release(created, 128, DeploymentStatus.Queued);
        await publications.FinalizeDeploymentAsync(_app, deployment, default);
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync();
        Assert.Equal(created.Id, await db.DeploymentServices.Where(x => x.DeploymentId == deployment.Id).Select(x => x.ImagePublicationId).SingleAsync());
    }

    [Fact]
    public async Task Redispatch_failure_preserves_success_and_redispatch_success_changes_current_image()
    {
        await using var db = CreateContext();
        var settings = RegistrySettings();
        settings.PreviousImagesToKeep = 1;
        var target = await SetVerifiedTargetAsync(db, settings);
        var images = Enumerable.Range(0, 3).Select(i => ReadyImage(i, target)).ToArray();
        var releases = images.Select((image, i) => Release(image, i)).ToArray();
        db.ImagePublications.AddRange(images);
        db.Deployments.AddRange(releases);
        await db.SaveChangesAsync();

        var publications = RegistryServices(db, settings).Publications;
        var rollback = releases[1];
        await publications.FinalizeDeploymentAsync(_app, rollback, default);
        await DeploymentServiceSetService.PreserveSuccessfulServiceSetAsync(db, rollback, _app.Slug, default);
        rollback.CompletedAt = DateTimeOffset.UtcNow;
        rollback.Status = DeploymentStatus.Failed;
        await db.SaveChangesAsync();
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        Assert.NotNull(images[0].RetiredAt);
        Assert.Null(images[1].RetiredAt);
        Assert.Null(images[2].RetiredAt);

        await publications.FinalizeDeploymentAsync(_app, rollback, default);
        rollback.CompletedAt = DateTimeOffset.UtcNow;
        rollback.Status = DeploymentStatus.Succeeded;
        await db.SaveChangesAsync();
        settings.PreviousImagesToKeep = 0;
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        Assert.Null(images[1].RetiredAt);
        Assert.NotNull(images[2].RetiredAt);
        Assert.Equal(images[1].Id, Assert.Single(await new DeploymentServiceSetService().BuildActiveServicesAsync(db, _app.Id, default)).ImagePublicationId);

        await DeploymentServiceSetService.PreserveSuccessfulServiceSetAsync(db, rollback, _app.Slug, default);
        rollback.CompletedAt = DateTimeOffset.UtcNow;
        rollback.Status = DeploymentStatus.Failed;
        await db.SaveChangesAsync();
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        Assert.Null(images[1].RetiredAt);
        Assert.Equal(images[1].Id, Assert.Single(await new DeploymentServiceSetService().BuildActiveServicesAsync(db, _app.Id, default)).ImagePublicationId);
    }

    [Fact]
    public Task Concurrent_postgres_rollback_admission_wins_before_retirement() =>
        ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var admission = new SelfrunDbContext(options);
            await admission.Database.MigrateAsync();
            await SeedAppAsync(admission);
            var settings = RegistrySettings();
            settings.PreviousImagesToKeep = 0;
            var target = await SetVerifiedTargetAsync(admission, settings);
            var previous = ReadyImage(0, target);
            var current = ReadyImage(1, target);
            var rollback = Release(previous, 0);
            admission.ImagePublications.AddRange(previous, current);
            admission.Deployments.AddRange(rollback, Release(current, 1));
            await admission.SaveChangesAsync();

            var publications = RegistryServices(admission, settings).Publications;
            await using var cleaner = new SelfrunDbContext(options);
            await using var observer = new SelfrunDbContext(options);
            Task? cleanup = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await publications.LockedAsync(async () =>
            {
                await publications.FinalizeDeploymentAsync(_app, rollback, timeout.Token);
                await DeploymentServiceSetService.PreserveSuccessfulServiceSetAsync(admission, rollback, _app.Slug, timeout.Token);
                new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System).ResetForManualDispatch(rollback);
                cleanup = RegistryServices(cleaner, settings).Publications.RetireAfterSuccessAsync(_app.Id, timeout.Token);
                while (!await observer.Database.SqlQuery<bool>($"""
                    SELECT EXISTS(SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
                        AND objid::bigint = {ImagePublicationService.LockKey} AND NOT granted) AS "Value"
                    """).SingleAsync(timeout.Token))
                { await Task.Delay(20, timeout.Token); }
                return true;
            }, timeout.Token);
            await cleanup!;
            var live = await observer.ImagePublications.AsNoTracking().ToListAsync(timeout.Token);
            Assert.All(live, x => Assert.Null(x.RetiredAt));
            Assert.Equal(DeploymentStatus.Queued, (await observer.Deployments.FindAsync(rollback.Id))!.Status);
        });

    [Fact]
    public async Task Sweep_preserves_shared_manifests_and_retries_reclamation()
    {
        await using var db = CreateContext();
        var directory = ArtifactDirectory();
        using var keys = MakeRegistryKeys(directory);
        var settings = RegistrySettings();
        settings.KeyPath = keys.KeyPath;
        settings.CertificatePath = keys.CertificatePath;
        settings.PreviousImagesToKeep = 0;
        var target = await SetVerifiedTargetAsync(db, settings);
        var images = new[] { ReadyImage(0, target), ReadyImage(1, target), ReadyImage(1, target) };
        var releases = images.Select((image, i) => Release(image, i)).ToArray();
        db.ImagePublications.AddRange(images);
        db.Deployments.AddRange(releases);
        db.RegistryGarbageCandidates.Add(new RegistryGarbageCandidate
        {
            Id = "garbage_" + _suffix, Repository = images[1].Repository, ManifestDigest = images[1].ManifestDigest!,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var handler = new SuccessfulRegistryHandler { Status = HttpStatusCode.ServiceUnavailable };
        var services = RegistryServices(db, settings, handler);
        var maintenance = new RegistryMaintenanceService(db, services.Publications, services.Registry, TimeProvider.System);
        var owner = Assert.IsType<string>(await maintenance.BeginAsync(default));
        await Assert.ThrowsAsync<RegistryImageValidationException>(() => maintenance.SweepAsync(owner, default));
        Assert.NotNull(images[0].RetiredAt);
        Assert.NotNull(images[1].RetiredAt);
        Assert.Null(images[2].RetiredAt);
        handler.Status = HttpStatusCode.NotFound;
        await maintenance.SweepAsync(owner, default);
        Assert.Equal(0, await maintenance.SweepAsync(owner, default));
        Assert.Equal(2, handler.Deletes.Count);
        Assert.All(handler.Deletes, path => Assert.EndsWith("/manifests/" + images[0].ManifestDigest, path));
        handler.Status = HttpStatusCode.OK;
        await maintenance.FinishAsync(owner, default);
        await services.Publications.FinalizeDeploymentAsync(_app, releases[1], default);
        Assert.Equal(images[2].Id, releases[1].Services[0].ImagePublicationId);
    }

    [Fact]
    public async Task Retention_protects_running_digest_after_a_failed_rollout()
    {
        await using var db = CreateContext();
        var settings = RegistrySettings();
        settings.PreviousImagesToKeep = 0;
        var target = await SetVerifiedTargetAsync(db, settings);
        var current = ReadyImage(0, target);
        var attempted = ReadyImage(1, target);
        db.ImagePublications.AddRange(current, attempted);
        var succeeded = Release(current, 0);
        var failed = Release(attempted, 1, DeploymentStatus.Failed);
        db.Deployments.AddRange(succeeded, failed);
        var observed = DateTimeOffset.UtcNow;
        var runtime = new RuntimeServer
        {
            Id = "runtime_" + _suffix, AppId = _app.Id, OrganizationId = _app.OrganizationId,
            Provider = "Hetzner", ProviderServerId = "fixture_" + _suffix, CreatedAt = observed, UpdatedAt = observed
        };
        db.RuntimeServers.Add(runtime);
        var snapshot = new RuntimeStatusSnapshot
        {
            Id = "snapshot_" + _suffix, AppId = _app.Id, OrganizationId = _app.OrganizationId,
            RuntimeServerId = runtime.Id, ObservedAt = observed, ReceivedAt = observed,
            StatusJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                services = new[] { new { name = "api", state = "running", image = failed.Services[0].Image } }
            })
        };
        db.RuntimeStatusSnapshots.Add(snapshot);
        await db.SaveChangesAsync();
        var publications = RegistryServices(db, settings).Publications;
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        Assert.Null(current.RetiredAt);
        Assert.Null(attempted.RetiredAt);

        db.RuntimeStatusSnapshots.Add(new RuntimeStatusSnapshot
        {
            Id = "restored_" + _suffix, AppId = _app.Id, OrganizationId = _app.OrganizationId,
            RuntimeServerId = snapshot.RuntimeServerId, ObservedAt = observed.AddSeconds(1), ReceivedAt = observed.AddSeconds(1),
            StatusJson = """{"services":[]}"""
        });
        await db.SaveChangesAsync();
        await publications.RetireAfterSuccessAsync(_app.Id, default);
        Assert.NotNull(attempted.RetiredAt);
    }

    [Fact]
    public async Task Finish_reclaims_recent_revoked_upload_charges_only_after_gc()
    {
        await using var db = CreateContext();
        var image = Publication();
        db.ImagePublications.Add(image);
        var session = new RegistrySession
        {
            Id = "recent_" + _suffix, OrganizationId = _app.OrganizationId, AppId = _app.Id,
            ImagePublicationId = image.Id, SubjectId = "test", CredentialHash = "recent_" + _suffix,
            Kind = RegistrySessionKind.Push, ChargedBytes = 4096, ReservedBytes = 8192,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        db.RegistrySessions.Add(session);
        await db.SaveChangesAsync();
        using var keys = MakeRegistryKeys(ArtifactDirectory());
        var maintenance = Maintenance(db, new RegistryOptions { CertificatePath = keys.CertificatePath, KeyPath = keys.KeyPath });
        Assert.Null(await maintenance.BeginAsync(default));
        Assert.Null(session.RevokedAt);
        Assert.Null(image.RetiredAt);
        session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        var owner = Assert.IsType<string>(await maintenance.BeginAsync(default));
        await maintenance.FinishAsync(owner, default, collected: false);
        Assert.Null(session.ReclaimedAt);
        owner = Assert.IsType<string>(await maintenance.BeginAsync(default));
        await maintenance.FinishAsync(owner, default);
        Assert.NotNull(session.ReclaimedAt);
    }

    [Fact]
    public async Task Upload_credentials_have_no_fixed_byte_reservation_but_still_require_free_disk()
    {
        await using var db = CreateContext();
        var image = Publication();
        db.ImagePublications.Add(image);
        await db.SaveChangesAsync();
        var settings = new RegistryOptions { Enabled = true, PublicUrl = "https://registry.example.invalid", StoragePath = Path.GetTempPath(), MinFreeBytes = 0 };
        var services = RegistryServices(db, settings);
        var actor = new ActorIdentity("api_key", null, "key", _app.OrganizationId, new HashSet<string>());
        await services.Publications.CredentialsAsync(image, actor, default);
        Assert.Equal(0, (await db.RegistrySessions.SingleAsync(x => x.ImagePublicationId == image.Id)).ReservedBytes);
        settings.MinFreeBytes = long.MaxValue;
        var error = Assert.Throws<RegistryImageValidationException>(() => services.Publications.CheckStorage());
        Assert.Contains("shared-volume reserve", error.Message);
    }

    [Fact]
    public async Task Relay_publication_creation_requires_relay_to_be_enabled()
    {
        await using var db = CreateContext();
        var settings = new RegistryOptions { Enabled = true, PublicUrl = "https://registry.example.invalid", StoragePath = Path.GetTempPath() };
        var services = RegistryServices(db, settings);
        var actor = new ActorIdentity("api_key", null, "key", _app.OrganizationId, new HashSet<string>());
        var request = new CreateImagePublicationRequest("api", new string('b', 64),
            new ImageBuildTarget(new string('a', 64), "linux/amd64"), Guid.NewGuid().ToString("D"),
            ImagePublicationTransports.Relay);

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            services.Publications.CreateAsync(_app, request, actor, default));

        Assert.Contains("relay is not enabled", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await db.ImagePublications.ToListAsync());
    }

    [Fact]
    public async Task Direct_credentials_reject_relay_publications()
    {
        await using var db = CreateContext();
        var image = Publication(transport: ImagePublicationTransports.Relay);
        db.ImagePublications.Add(image);
        await db.SaveChangesAsync();
        image.Transport = ImagePublicationTransports.Direct;
        var settings = new RegistryOptions { Enabled = true, PublicUrl = "https://registry.example.invalid",
            StoragePath = Path.GetTempPath(), MinFreeBytes = 0 };
        var services = RegistryServices(db, settings);
        var actor = new ActorIdentity("api_key", null, "key", _app.OrganizationId, new HashSet<string>());

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            services.Publications.CredentialsAsync(image, actor, default));

        Assert.Contains("relay upload flow", error.Message, StringComparison.Ordinal);
        Assert.Empty(await db.RegistrySessions.ToListAsync());
    }

    [Fact]
    public async Task Direct_completion_rejects_relay_publications_before_registry_verification()
    {
        await using var db = CreateContext();
        var image = Publication(transport: ImagePublicationTransports.Relay);
        image.Status = ImagePublicationStatus.Uploading;
        db.ImagePublications.Add(image);
        await db.SaveChangesAsync();
        image.Transport = ImagePublicationTransports.Direct;
        var services = RegistryServices(db, new RegistryOptions { Enabled = true,
            PublicUrl = "https://registry.example.invalid", StoragePath = Path.GetTempPath() });
        var actor = new ActorIdentity("api_key", null, "key", _app.OrganizationId, new HashSet<string>());

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            services.Publications.CompleteAsync(image, "sha256:" + new string('c', 64), actor, default));

        Assert.Contains("relay upload flow", error.Message, StringComparison.Ordinal);
        Assert.Equal(ImagePublicationStatus.Uploading,
            (await db.ImagePublications.SingleAsync(x => x.Id == image.Id)).Status);
    }

    private static RegistryMaintenanceService Maintenance(SelfrunDbContext db, RegistryOptions settings)
    {
        var services = RegistryServices(db, settings);
        return new RegistryMaintenanceService(db, services.Publications, services.Registry, TimeProvider.System);
    }

    private static (ImagePublicationService Publications, RegistryClient Registry) RegistryServices(SelfrunDbContext db, RegistryOptions settings,
        HttpMessageHandler? handler = null)
    {
        var options = Options.Create(settings);
        var ids = new IdGenerator();
        var clock = TimeProvider.System;
        var registry = new RegistryClient(new HttpClient(handler ?? new SuccessfulRegistryHandler()), options, new RegistryTokens(options, clock), clock);
        var publications = new ImagePublicationService(db, options,
            new ImageBuildTargetService(db, options, Options.Create(new ProviderPlanOptions())),
            new ImagePublicationLifecycleService(ids, clock), registry, new ControlPlaneAuthorization(db), ids, clock,
            new AuditEventService(db, ids, clock));
        return (publications, registry);
    }

    private sealed class SuccessfulRegistryHandler : HttpMessageHandler
    {
        public List<string> Deletes { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete) { Deletes.Add(request.RequestUri!.AbsolutePath); }
            return Task.FromResult(new HttpResponseMessage(Status));
        }
    }

    private static RegistryOptions RegistrySettings() => new() { Enabled = true, PublicUrl = "https://registry.example.invalid" };
    private static ActorIdentity TestActor => new("api_key", null, "key", null, new HashSet<string>());

    private async Task<ImageBuildTarget> SetVerifiedTargetAsync(SelfrunDbContext db, RegistryOptions settings)
    {
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "server_" + _suffix, AppId = _app.Id, OrganizationId = _app.OrganizationId,
            Provider = "Hetzner", ProviderServerId = "fixture_" + _suffix, Region = "nbg1", Status = "running", BootstrapStatus = "ready",
            BuildPlatform = "linux/amd64", BuildPlatformObservedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return await new ImageBuildTargetService(db, Options.Create(settings), Options.Create(new ProviderPlanOptions())).ResolveAsync(_app, default);
    }

    private ImagePublication ReadyImage(int digest, ImageBuildTarget? target = null, string serviceName = "api")
    {
        target ??= new ImageBuildTarget(new string('a', 64), "linux/amd64");
        var image = new ImagePublicationLifecycleService(new IdGenerator(), TimeProvider.System)
            .Create(_app, new CreateImagePublicationRequest(serviceName, new string('b', 64), target, Guid.NewGuid().ToString("D")), target);
        image.Status = ImagePublicationStatus.Ready;
        image.ReadyAt = image.CreatedAt;
        image.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        image.ManifestDigest = $"sha256:{digest:x64}";
        image.SizeBytes = 1;
        return image;
    }

    private Deployment Release(ImagePublication image, int order, DeploymentStatus status = DeploymentStatus.Succeeded)
    {
        var release = new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System).CreateQueued(_app,
            new CreateDeploymentRequest(_app.Id, "none", null, [new DeploymentServiceRequest(image.ServiceName,
                $"registry.example.invalid/{image.Repository}@{image.ManifestDigest}", 8080, true, "/", "/health", ImagePublicationId: image.Id)]));
        release.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(order - 200);
        release.CompletedAt = status == DeploymentStatus.Succeeded ? release.CreatedAt.AddSeconds(1) : null;
        release.Status = status;
        return release;
    }

    private string ArtifactDirectory()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Selfrun.slnx"))) { root = Path.GetDirectoryName(root); }
        return Directory.CreateDirectory(Path.Combine(root!, ".local", "artifacts", "registry-test-keys", _suffix)).FullName;
    }

    private static TestRegistryKeys MakeRegistryKeys(string directory)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=retention-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var keys = new TestRegistryKeys(directory);
        File.WriteAllText(keys.CertificatePath, cert.ExportCertificatePem());
        File.WriteAllText(keys.KeyPath, rsa.ExportPkcs8PrivateKeyPem());
        return keys;
    }

    private sealed record TestRegistryKeys(string DirectoryPath) : IDisposable
    {
        public string CertificatePath => Path.Combine(DirectoryPath, "cert.pem");
        public string KeyPath => Path.Combine(DirectoryPath, "key.pem");
        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }

    private SelfrunDbContext CreateContext() => new(_options);

    private ImagePublication Publication(string? key = null, string transport = ImagePublicationTransports.Direct) => new ImagePublicationLifecycleService(new IdGenerator(), TimeProvider.System)
        .Create(_app, new CreateImagePublicationRequest("api", new string('b', 64), new ImageBuildTarget(new string('a', 64), "linux/amd64"), key ?? Guid.NewGuid().ToString("D"), transport),
            new ImageBuildTarget(new string('a', 64), "linux/amd64"));

    public async Task DisposeAsync()
    {
        if (_sqlite is not null) { await _sqlite.DisposeAsync(); }
    }
}
