using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Power;

public sealed class EnvironmentPowerWorker(
    IServiceScopeFactory scopes,
    MaintenanceParticipant maintenance,
    TimeProvider clock,
    ILogger<EnvironmentPowerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastSnapshotReconciliation = null;
        var preferWake = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await maintenance.RunActivityAsync("environment_power_worker", requireOpen: false, async ct =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sleepProcessor = scope.ServiceProvider.GetRequiredService<EnvironmentPowerProcessor>();
                    var wakeProcessor = scope.ServiceProvider.GetRequiredService<EnvironmentWakeProcessor>();
                    if (preferWake)
                    {
                        if (!await wakeProcessor.ProcessNextAsync(ct))
                            await sleepProcessor.ProcessNextAsync(ct);
                    }
                    else if (!await sleepProcessor.ProcessNextAsync(ct))
                    {
                        await wakeProcessor.ProcessNextAsync(ct);
                    }
                    preferWake = !preferWake;
                    if (lastSnapshotReconciliation is null ||
                        clock.GetUtcNow() - lastSnapshotReconciliation >= TimeSpan.FromHours(1))
                    {
                        await sleepProcessor.ReconcileSnapshotsAsync(ct);
                        lastSnapshotReconciliation = clock.GetUtcNow();
                    }
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogWarning("Environment power worker pass failed ({FailureType}).", error.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
