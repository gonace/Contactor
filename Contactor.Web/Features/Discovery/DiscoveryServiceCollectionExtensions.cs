namespace Contactor.Web.Features.Discovery;

public static class DiscoveryServiceCollectionExtensions
{
    /// <summary>"Find devices on the network": the search and adding what it found.</summary>
    public static IServiceCollection AddDiscovery(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<DeviceSearch>();
        services.AddSingleton<DeviceAdd>();
        return services;
    }
}
