using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Selfrun.Common.Services;

namespace Selfrun.Common.Registry;

public static class RegistryServiceCollectionExtensions
{
    public static IServiceCollection AddSelfrunRegistry(this IServiceCollection services, Action<RegistryOptions> configure, Action<ProviderPlanOptions> configurePlans)
    {
        services.AddSingleton<IValidateOptions<RegistryOptions>, RegistryOptionsValidator>();
        services.AddOptions<RegistryOptions>().Configure(configure)
            .Validate(x => x.PreviousImagesToKeep >= 0, "Registry:PreviousImagesToKeep must be nonnegative.")
            .ValidateOnStart();
        services.Configure(configurePlans);
        services.AddSingleton<RegistryTokens>();
        services.AddSingleton<IImageRelayStorageFactory, S3ImageRelayStorageFactory>();
        services.AddSingleton<IImageRelayStorageSettingsProvider, ImageRelayStorageSettingsProvider>();
        services.AddSingleton<IImageRelayResolver, ImageRelayResolver>();
        services.AddScoped<ImageBuildTargetService>();
        services.AddScoped<ImagePublicationLifecycleService>();
        services.AddScoped<IImagePublicationRelayRepository, ImagePublicationRelayRepository>();
        services.AddScoped<ImagePublicationService>();
        services.AddScoped<RegistryMaintenanceService>();
        services.AddHttpClient<RegistryClient>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        return services;
    }
}
