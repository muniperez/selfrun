using Microsoft.Extensions.Options;
using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Worker.Pipeline.Regional;

// Confirms at the provider that the endpoint no longer receives new requests, then keeps the
// origin running for the configured drain window so in-flight requests can finish.
internal interface IRegionalEdgeDrain
{
    Task EnsureAvailableAsync(CancellationToken ct);
    Task WaitAsync(LoadBalancingScope scope, string poolId, string targetId, CancellationToken ct);
}

internal sealed class RegionalEdgeDrain(ILoadBalancingProvider provider, IOptions<RegionalRoutingOptions> options,
    TimeProvider clock) : IRegionalEdgeDrain
{
    internal const int MinimumDrainSeconds = 5;
    internal const int MaximumDrainSeconds = 600;
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(60);

    public Task EnsureAvailableAsync(CancellationToken ct) =>
        options.Value.EdgeDrainSeconds is >= MinimumDrainSeconds and <= MaximumDrainSeconds
            ? Task.CompletedTask
            : Task.FromException(new LoadBalancingException(LoadBalancingError.Configuration,
                $"Worker:RegionalRouting:EdgeDrainSeconds must be between {MinimumDrainSeconds} and {MaximumDrainSeconds}."));

    public async Task WaitAsync(LoadBalancingScope scope, string poolId, string targetId, CancellationToken ct)
    {
        await EnsureAvailableAsync(ct);
        var started = clock.GetTimestamp();
        while (true)
        {
            var pool = await provider.GetPoolAsync(scope, poolId, ct);
            if (!pool.Spec.Endpoints.Any(x => x.Name == targetId && x.Enabled))
                break;
            if (clock.GetElapsedTime(started) >= ConfirmationTimeout)
                throw new TimeoutException("Cloudflare did not confirm that the withdrawn origin is disabled.");
            await Task.Delay(TimeSpan.FromSeconds(2), clock, ct);
        }
        await Task.Delay(TimeSpan.FromSeconds(options.Value.EdgeDrainSeconds), clock, ct);
    }
}
