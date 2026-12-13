using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Selfrun.Common.Data;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Maintenance;

public sealed class RuntimeSnapshotRetentionWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<RuntimeSnapshotRetentionWorker> logger,
    MaintenanceParticipant? maintenance = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            try
            {
                if (maintenance is null) await PruneAsync(stoppingToken);
                else await maintenance.RunActivityAsync("runtime_snapshot_retention", requireOpen: true, PruneAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Runtime snapshot retention failed; the next maintenance pass will retry.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await RuntimeSnapshotRetention.PruneAsync(db, cancellationToken);
    }
}
