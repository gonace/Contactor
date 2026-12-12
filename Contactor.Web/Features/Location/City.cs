namespace Contactor.Web.Features.Location;

/// <summary>
/// A city in the app's list (<see cref="CityIndex"/>), from GeoNames: its names in English and Swedish, its region and
/// country, where it is and its time zone.
/// </summary>
/// <param name="Id">Its GeoNames id, as <c>Installation.LocationCityId</c> keeps it.</param>
/// <param name="EnglishName">Its name in English.</param>
/// <param name="SwedishName">Its name in Swedish; null where it is the English one.</param>
/// <param name="OtherNames">Other names it is found by, e.g. "Goteborg".</param>
/// <param name="Region">The region it is in, e.g. "Västra Götaland"; empty where GeoNames has none.</param>
/// <param name="CountryCode">The ISO 3166 code of its country, e.g. "SE".</param>
/// <param name="Latitude">Degrees, north positive.</param>
/// <param name="Longitude">Degrees, east positive.</param>
/// <param name="TimeZone">Its IANA time zone, e.g. "Europe/Stockholm".</param>
/// <param name="Population">How many people live there, for the order of the suggestions.</param>
public sealed record City(
    int Id,
    string EnglishName,
    string? SwedishName,
    IReadOnlyList<string> OtherNames,
    string Region,
    string CountryCode,
    double Latitude,
    double Longitude,
    string TimeZone,
    long Population);
