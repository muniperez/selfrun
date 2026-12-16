using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Worker.Pipeline.Steps;

/// <summary>
/// Step 2: compute public hostnames and upsert Cloudflare DNS records
/// pointing at the provisioned server IP, then wait for propagation.
/// Manual propagation timeouts surface as <c>dns_pending</c>; managed DNS
/// failures retain <c>provider_provision_failed</c>.
/// </summary>
public sealed class DnsSetupStep : IPipelineStep
{
    public const string PendingFailureCode = "dns_pending";

    public string Name => "dns-setup";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICloudflareDnsClient _dnsClient;
    private readonly DeploymentPipelineOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DnsSetupStep>? _logger;
    private readonly ManagedDomainOptions _managedDomains;

    public DnsSetupStep(
        IServiceScopeFactory scopeFactory,
        ICloudflareDnsClient dnsClient,
        IOptions<DeploymentPipelineOptions> options,
        TimeProvider timeProvider,
        ILogger<DnsSetupStep>? logger = null,
        IOptions<ManagedDomainOptions>? managedDomains = null)
        : this(scopeFactory, dnsClient, options.Value, timeProvider, logger, managedDomains?.Value)
    {
    }

    public DnsSetupStep(
        IServiceScopeFactory scopeFactory,
        ICloudflareDnsClient dnsClient,
        DeploymentPipelineOptions options,
        TimeProvider timeProvider,
        ILogger<DnsSetupStep>? logger = null,
        ManagedDomainOptions? managedDomains = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(dnsClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _scopeFactory = scopeFactory;
        _dnsClient = dnsClient;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _managedDomains = managedDomains ?? new();
    }

    public async Task ExecuteAsync(PipelineStepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(context.ServerIp))
        {
            throw new PipelineStepException(
                ResolveProvisionServerStep.FailureCode,
                "DNS setup requires a provisioned server IP, but none was resolved.");
        }

        var hostnames = context.DnsHostnamesResolved
            ? context.Hostnames.ToList()
            : await ResolveAndAssignHostnamesAsync(context, cancellationToken);
        if (hostnames.Count == 0)
        {
            _logger?.LogInformation("Deployment {DeploymentId} has no public services; skipping DNS setup", context.DeploymentId);
            await RecordEventAsync(context.DeploymentId, context.OwnershipToken, EventLevel.Info,
                "No public services; DNS setup skipped.", cancellationToken);
            return;
        }

        var readyHostnames = new System.Collections.Concurrent.ConcurrentBag<string>();
        var managedHostnames = hostnames.Where(host => _managedDomains.Contains(host)).ToArray();
        try
        {
            await Parallel.ForEachAsync(
                managedHostnames,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Min(_options.MaxParallelNetworkOperations, hostnames.Count),
                },
                async (hostname, ct) =>
                {
                    var ready = await PublishIfCurrentAsync(context, hostname, managedHostnames, ct);
                    if (ready)
                    {
                        readyHostnames.Add(hostname);
                        if (!_managedDomains.ManageDnsRecords)
                        {
                            await RecordEventAsync(context.DeploymentId, context.OwnershipToken, EventLevel.Info,
                                $"Manual DNS: {await ManualDnsInstructionsAsync(context, [hostname], ct)} Waiting for propagation.", ct);
                        }
                    }
                });
        }
        catch (PipelineStepException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PipelineStepException(
                ResolveProvisionServerStep.FailureCode,
                $"DNS setup failed: {ex.Message}", ex);
        }
        await RecordEventAsync(context.DeploymentId, context.OwnershipToken, EventLevel.Info,
            $"DNS ready: {string.Join(", ", readyHostnames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))} -> {context.ServerIp}.",
            cancellationToken);
    }

    private async Task<bool> PublishIfCurrentAsync(
        PipelineStepContext context,
        string hostname,
        IReadOnlyList<string> managedHostnames,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var preparations = scope.ServiceProvider.GetRequiredService<DeploymentPreparationService>();
        var bindingId = await preparations.LockedAsync<string?>(context.AppId, async () =>
        {
            var deployment = await db.Deployments
                .Include(x => x.Services)
                .SingleOrDefaultAsync(x => x.Id == context.DeploymentId &&
                    x.OwnershipToken == context.OwnershipToken &&
                    x.OrganizationId == context.OrganizationId &&
                    x.AppId == context.AppId, cancellationToken);
            if (deployment is null)
                return null;

            var binding = await db.Domains.SingleOrDefaultAsync(x =>
                x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId &&
                x.Hostname == hostname &&
                x.Kind == DomainBindingService.KindSelfrunSubdomain &&
                x.Status != DomainBindingService.StatusDisabled,
                cancellationToken);
            if (binding is null ||
                !deployment.Services.Any(x => x.Public && x.Name == binding.ServiceName))
                return null;
            if (await db.RegionalHostnameRoutes.AnyAsync(x => x.Hostname == hostname, cancellationToken))
                return null;

            if (!string.IsNullOrWhiteSpace(context.ServerInstanceId) &&
                !await db.ServerInstances.AnyAsync(x => x.Id == context.ServerInstanceId &&
                    x.AppId == context.AppId && x.OrganizationId == context.OrganizationId &&
                    x.IpAddress == context.ServerIp && x.Status != ServerInstance.RetiredStatus,
                    cancellationToken))
            {
                return null;
            }

            var ownership = scope.ServiceProvider.GetRequiredService<ManagedDomainDnsOwnershipService>();
            var currentBinding = await ownership.FindCurrentOwnedBindingAsync(
                binding.Id, context.AppId, context.OrganizationId, hostname, cancellationToken);
            if (currentBinding is null)
                return null;

            if (_managedDomains.ManageDnsRecords)
            {
                _logger?.LogInformation("Upserting DNS record {Hostname} -> {Ip}", hostname, context.ServerIp);
                await _dnsClient.UpsertDnsRecordAsync(hostname, context.ServerIp, cancellationToken);
            }
            return binding.Id;
        }, cancellationToken);
        if (bindingId is null)
            return false;

        var managed = _managedDomains.ManageDnsRecords;
        try
        {
            await _dnsClient.WaitForPropagationAsync(hostname, context.ServerIp, _options.DnsPropagationTimeout, cancellationToken);
        }
        catch (TimeoutException ex) when (!managed)
        {
            throw new PipelineStepException(PendingFailureCode,
                $"DNS pending for {hostname}. {await ManualDnsInstructionsAsync(context, managedHostnames, cancellationToken)} " +
                "Wait for DNS propagation, then retry the deployment on the existing server; do not provision a replacement.", ex);
        }

        return await preparations.LockedAsync(context.AppId, async () =>
        {
            var deployment = await db.Deployments
                .Include(x => x.Services)
                .SingleOrDefaultAsync(x => x.Id == context.DeploymentId &&
                    x.OwnershipToken == context.OwnershipToken &&
                    x.OrganizationId == context.OrganizationId &&
                    x.AppId == context.AppId, cancellationToken);
            var binding = await db.Domains.SingleOrDefaultAsync(x =>
                x.Id == bindingId &&
                x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId &&
                x.Hostname == hostname &&
                x.Kind == DomainBindingService.KindSelfrunSubdomain &&
                x.Status != DomainBindingService.StatusDisabled,
                cancellationToken);
            if (deployment is null || binding is null ||
                !deployment.Services.Any(x => x.Public && x.Name == binding.ServiceName))
                return false;
            if (await db.RegionalHostnameRoutes.AnyAsync(x => x.Hostname == hostname, cancellationToken))
                return false;

            if (!string.IsNullOrWhiteSpace(context.ServerInstanceId) &&
                !await db.ServerInstances.AnyAsync(x => x.Id == context.ServerInstanceId &&
                    x.AppId == context.AppId && x.OrganizationId == context.OrganizationId &&
                    x.IpAddress == context.ServerIp && x.Status != ServerInstance.RetiredStatus,
                    cancellationToken))
            {
                return false;
            }

            var ownership = scope.ServiceProvider.GetRequiredService<ManagedDomainDnsOwnershipService>();
            var currentBinding = await ownership.FindCurrentOwnedBindingAsync(
                binding.Id, context.AppId, context.OrganizationId, hostname, cancellationToken);
            if (currentBinding is null)
                return false;

            binding.TargetIp = context.ServerIp;
            binding.DnsStatus = DomainBindingService.DnsVerified;
            binding.UpdatedAt = _timeProvider.GetUtcNow();
            if (string.IsNullOrWhiteSpace(deployment.Domain))
                deployment.Domain = hostname;
            PipelineDb.Touch(deployment, _timeProvider.GetUtcNow());
            return true;
        }, cancellationToken);
    }

    private async Task<string> ManualDnsInstructionsAsync(
        PipelineStepContext context, IEnumerable<string> hostnames, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var sleepEnabled = await db.EnvironmentSleepSettings.AnyAsync(settings =>
            settings.EnvironmentId == context.AppId && settings.SleepAfterMinutes != null &&
            db.Apps.Any(app => app.Id == settings.EnvironmentId && app.OrganizationId == context.OrganizationId),
            cancellationToken);
        var records = hostnames.Select(host =>
            $"A {host} -> {context.ServerIp}; " +
            (sleepEnabled
                ? $"remove any AAAA record for {host} (sleep-enabled environments are IPv4-only; IPv6 is not retained)"
                : string.IsNullOrWhiteSpace(context.ServerIpv6)
                ? $"remove any AAAA record for {host} (no public IPv6 address was reported)"
                : $"if using IPv6, AAAA {host} -> {context.ServerIpv6}, otherwise remove its AAAA record"));
        return $"Set these records at your DNS provider: {string.Join("; ", records)}. Use the application server IP, not the control-plane IP.";
    }

    public async Task<List<string>> ResolveAndAssignHostnamesAsync(
        PipelineStepContext context, CancellationToken cancellationToken)
    {
        var serviceHostnames = await ResolveHostnamesAsync(context, cancellationToken);
        context.ServiceHostnames.Clear();
        foreach (var (serviceName, hostname) in serviceHostnames)
        {
            context.ServiceHostnames[serviceName] = hostname;
        }

        var hostnames = serviceHostnames.Values.SelectMany(hosts => hosts)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        context.Hostnames.Clear();
        context.Hostnames.AddRange(hostnames);
        context.DnsHostnamesResolved = true;
        return hostnames;
    }

    private async Task<Dictionary<string, string[]>> ResolveHostnamesAsync(
        PipelineStepContext context, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();

        var deployment = await db.Deployments
            .AsNoTracking()
            .Include(d => d.Services)
            .FirstOrDefaultAsync(d => d.Id == context.DeploymentId &&
                d.OwnershipToken == context.OwnershipToken, cancellationToken);
        if (deployment is null)
        {
            throw new PipelineStepException(
                ResolveProvisionServerStep.FailureCode,
                $"Deployment {context.DeploymentId} not found.");
        }

        if (!string.Equals(deployment.OrganizationId, context.OrganizationId, StringComparison.Ordinal) ||
            !string.Equals(deployment.AppId, context.AppId, StringComparison.Ordinal))
        {
            throw new PipelineStepException(
                ResolveProvisionServerStep.FailureCode,
                "Deployment organization/app scope mismatch.");
        }

        var publicServices = deployment.Services
            .Where(s => s.Public)
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToList();

        if (publicServices.Count == 0)
        {
            return new Dictionary<string, string[]>(StringComparer.Ordinal);
        }

        var serviceNames = publicServices.Select(s => s.Name).ToList();
        var bindings = await db.Domains
            .AsNoTracking()
            .Where(x => x.AppId == context.AppId &&
                x.OrganizationId == context.OrganizationId &&
                serviceNames.Contains(x.ServiceName))
            .ToListAsync(cancellationToken);

        var hostnames = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var service in publicServices)
        {
            var serviceBindings = bindings.Where(binding =>
                string.Equals(binding.ServiceName, service.Name, StringComparison.Ordinal)).ToArray();
            var enabledHosts = serviceBindings
                .Where(binding => binding.Status != DomainBindingService.StatusDisabled &&
                    (binding.Kind == DomainBindingService.KindSelfrunSubdomain ||
                     (binding.Kind == DomainBindingService.KindCustomDomain && binding.DnsStatus == DomainBindingService.DnsVerified && binding.TargetIp == context.ServerIp)) &&
                    !string.IsNullOrWhiteSpace(binding.Hostname))
                .Select(binding => binding.Hostname)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(host => host, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (enabledHosts.Length > 0)
            {
                hostnames[service.Name] = enabledHosts;
            }
            else if (serviceBindings.Length == 0)
            {
                throw new PipelineStepException(
                    ResolveProvisionServerStep.FailureCode,
                    $"Public service '{service.Name}' has no current domain binding.");
            }
        }

        return hostnames;
    }

    private Task RecordEventAsync(
        string deploymentId, string ownershipToken, EventLevel level, string message, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        return PipelineDb.ExecuteInTransactionAsync(_scopeFactory, async (db, ct) =>
        {
            var deployment = await db.Deployments
                .FirstOrDefaultAsync(d => d.Id == deploymentId &&
                    d.OwnershipToken == ownershipToken, ct);
            if (deployment is not null)
            {
                PipelineDb.AddEvent(db, deploymentId, level, message, now);
                PipelineDb.Touch(deployment, now);
            }

            await Task.CompletedTask;
        }, cancellationToken);
    }
}
