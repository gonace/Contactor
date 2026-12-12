namespace Contactor.Web.Features.Location;

/// <summary>
/// Where the installation is, for sunrise and sunset (Issue #652): a city from the app's list, or coordinates typed in.
/// </summary>
/// <param name="CityId">The city's GeoNames id; null for coordinates typed in.</param>
/// <param name="Latitude">Degrees, north positive, −90 to 90.</param>
/// <param name="Longitude">Degrees, east positive, −180 to 180.</param>
public sealed record AppLocation(int? CityId, double Latitude, double Longitude)
{
    public const double MaxLatitude = 90;
    public const double MaxLongitude = 180;

    /// <summary>Whether both coordinates are numbers in their range.</summary>
    public bool IsValid => double.IsFinite(Latitude) && double.IsFinite(Longitude)
        && Math.Abs(Latitude) <= MaxLatitude && Math.Abs(Longitude) <= MaxLongitude;

    /// <summary>A city's location.</summary>
    public static AppLocation Of(City city)
    {
        ArgumentNullException.ThrowIfNull(city);
        return new AppLocation(city.Id, city.Latitude, city.Longitude);
    }
}
