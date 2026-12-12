using System.Globalization;
using System.Text.Json;
using Contactor.Web.Features.Languages;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Location;

/// <summary>
/// The installation's one location (Issue #652), saved with the installation (<see cref="Installation"/>): read, put in
/// words and changed, each change in the event log.
/// </summary>
public sealed partial class LocationHandler
{
    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly CityIndex _cities;
    private readonly AppLanguage _language;
    private readonly LocalClock _clock;
    private readonly IStringLocalizer<Texts> _texts;
    private readonly ILogger<LocationHandler> _log;
    private readonly RelayChanges? _relayChanges;

    // RelayChanges is optional: the relay screens' status lines read the sun's times again on a change of location.
    public LocationHandler(
        IDbContextFactory<ContactorDbContext> dbFactory,
        CityIndex cities,
        AppLanguage language,
        LocalClock clock,
        IStringLocalizer<Texts> texts,
        ILogger<LocationHandler> log,
        RelayChanges? relayChanges = null)
    {
        _relayChanges = relayChanges;
        _dbFactory = dbFactory;
        _cities = cities;
        _language = language;
        _clock = clock;
        _texts = texts;
        _log = log;
    }

    /// <summary>The location changed: what shows it, and the times that follow the sun, read it again.</summary>
    public event EventHandler? Changed;

    /// <summary>The saved location, or null when none is chosen.</summary>
    public async Task<AppLocation?> GetAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await ReadAsync(db, cancellationToken);
    }

    /// <summary>How many schedules follow sunrise or sunset: a change of location moves their times.</summary>
    public async Task<int> CountSunSchedulesAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Schedules.CountAsync(s => s.OnKind != ScheduleTimeKind.Time || s.OffKind != ScheduleTimeKind.Time, cancellationToken);
    }

    /// <summary>The saved location in <paramref name="db"/>, or null: for the scheduler, in its own read.</summary>
    public static async Task<AppLocation?> ReadAsync(ContactorDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var saved = await db.Installations.AsNoTracking()
            .Select(i => new { i.LocationCityId, i.Latitude, i.Longitude })
            .SingleOrDefaultAsync(cancellationToken);
        return saved is { Latitude: { } latitude, Longitude: { } longitude } ? new AppLocation(saved.LocationCityId, latitude, longitude) : null;
    }

    /// <summary>
    /// Saves the location, for everyone, and logs who changed it. Returns null when saved, otherwise the message to
    /// show. A location that is the same as the saved one saves nothing.
    /// </summary>
    public async Task<string?> SaveAsync(AppLocation location, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        if (!location.IsValid)
        {
            return _texts["Location.Coordinates.OutOfRange"];
        }

        if (location.CityId is { } cityId && _cities.Find(cityId) is null)
        {
            return _texts["Location.CityMissing"];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var installation = await db.Installations.SingleOrDefaultAsync(cancellationToken);
        if (installation is null)
        {
            installation = new Installation();
            db.Installations.Add(installation);
        }

        AppLocation? before = installation is { Latitude: { } latitude, Longitude: { } longitude }
            ? new AppLocation(installation.LocationCityId, latitude, longitude)
            : null;
        if (before == location)
        {
            return null;
        }

        installation.LocationCityId = location.CityId;
        installation.Latitude = location.Latitude;
        installation.Longitude = location.Longitude;
        db.EventLog.Add(new EventLogEntry
        {
            TimestampUtc = _clock.UtcNow,
            Actor = userEmail,
            Action = EventActions.LocationChanged,
            Details = JsonSerializer.Serialize(new LocationDetails(before is null ? null : Label(before), Label(location))),
        });
        await db.SaveChangesAsync(cancellationToken);
        LogChanged(location.CityId is null ? "coordinates" : "a city");
        Changed?.Invoke(this, EventArgs.Empty);
        _relayChanges?.Notify();
        return null;
    }

    /// <summary>
    /// The location in words, in the app's language: "Göteborg, Sverige" for a city, "59.3293° N, 18.0686° E" for
    /// coordinates (and for a city no longer in the list).
    /// </summary>
    public string Label(AppLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return location.CityId is { } id && _cities.Find(id) is { } city
            ? _cities.Label(city, _language.Current.Code)
            : Coordinates(location);
    }

    /// <summary>The city's name alone, "Göteborg", or null for coordinates: for "Sunset in Göteborg today 14:48".</summary>
    public string? CityName(AppLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return location.CityId is { } id && _cities.Find(id) is { } city ? CityIndex.Name(city, _language.Current.Code) : null;
    }

    /// <summary>"59.3293° N, 18.0686° E", in the language's number format.</summary>
    public string Coordinates(AppLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return _texts[
            "Location.Coordinates.Text",
            Math.Abs(location.Latitude).ToString("0.0###", CultureInfo.CurrentCulture),
            _texts[location.Latitude < 0 ? "Location.South" : "Location.North"],
            Math.Abs(location.Longitude).ToString("0.0###", CultureInfo.CurrentCulture),
            _texts[location.Longitude < 0 ? "Location.West" : "Location.East"]];
    }

    /// <summary>
    /// Whether the city keeps another time than the app's <c>TimeZone</c> setting: sunrise and sunset are then shown in
    /// the app's time, which isn't the city's. It compares the time both keep each day of the coming year. False for
    /// coordinates, whose zone the app doesn't know.
    /// </summary>
    public bool IsInOtherTimeZone(AppLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (location.CityId is not { } id || _cities.Find(id) is not { } city)
        {
            return false;
        }

        if (city.TimeZone == _clock.Zone.Id)
        {
            return false;
        }

        try
        {
            // The time the zones keep over the coming year, not HasSameRules: that compares their whole history, so
            // Copenhagen and Stockholm would differ, and it differs between Linux and Windows.
            var zone = TimeZoneInfo.FindSystemTimeZoneById(city.TimeZone);
            var now = _clock.UtcNow;
            for (var day = 0; day <= 366; day++)
            {
                var moment = now.AddDays(day);
                if (zone.GetUtcOffset(moment) != _clock.Zone.GetUtcOffset(moment))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // A zone the machine doesn't know: nothing to compare, so no warning.
            return false;
        }
    }

    /// <summary>
    /// Reads coordinates as typed: a decimal point or comma ("59,33" in Swedish), and a minus for south or west. Null
    /// for text that isn't a number.
    /// </summary>
    public static double? ParseDegrees(string? text)
    {
        var trimmed = (text ?? "").Trim().Replace(',', '.').Replace('−', '-');
        return trimmed.Length is > 0 and <= 16
            && double.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    // Not the place itself: where someone lives stays out of the log.
    [LoggerMessage(Level = LogLevel.Information, Message = "The location changed, to {Kind}")]
    private partial void LogChanged(string kind);
}

/// <summary>The Details of a <see cref="EventActions.LocationChanged"/> event: the locations in words, as they were.</summary>
/// <param name="From">The location before; null when there was none.</param>
/// <param name="To">The new location.</param>
public sealed record LocationDetails(
    [property: System.Text.Json.Serialization.JsonPropertyName("from"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? From,
    [property: System.Text.Json.Serialization.JsonPropertyName("to")] string To);
