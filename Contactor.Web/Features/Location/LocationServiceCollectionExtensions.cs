namespace Contactor.Web.Features.Location;

public static class LocationServiceCollectionExtensions
{
    /// <summary>The installation's location for sunrise and sunset, and the list of cities to find it in.</summary>
    public static IServiceCollection AddLocation(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddLocalization();
        services.AddSingleton<CityIndex>();
        services.AddSingleton<LocationHandler>();
        return services;
    }
}
