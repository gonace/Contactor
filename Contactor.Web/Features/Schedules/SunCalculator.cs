namespace Contactor.Web.Features.Schedules;

/// <summary>
/// Sunrise and sunset for a place and a local day (Issue #652), worked out in the app, so nothing is sent out. The
/// formulas are those of NOAA's Solar Calculator spreadsheet (NOAA Global Monitoring Laboratory,
/// https://gml.noaa.gov/grad/solcalc/calcdetails.html, read 2026-12-11), after Meeus' "Astronomical Algorithms": the
/// sun's apparent longitude, its declination and the equation of time for the Julian century, and the hour angle for a
/// zenith of 90.833° (the sun's upper edge at the horizon, with refraction). They are taken once at the place's solar
/// noon and once more at the time found. NOAA gives them as good to about a minute up to 72° from the equator; the
/// times are rounded to the minute.
/// </summary>
public static class SunCalculator
{
    private const double Zenith = 90.833;

    /// <summary>When the sun rises on <paramref name="day"/> in <paramref name="zone"/>, in UTC; null when it doesn't
    /// (polar night or midnight sun).</summary>
    public static DateTime? Sunrise(DateOnly day, double latitude, double longitude, TimeZoneInfo zone)
    {
        return OnLocalDay(day, latitude, longitude, zone, rise: true);
    }

    /// <summary>When the sun sets on <paramref name="day"/> in <paramref name="zone"/>, in UTC; null when it doesn't.</summary>
    public static DateTime? Sunset(DateOnly day, double latitude, double longitude, TimeZoneInfo zone)
    {
        return OnLocalDay(day, latitude, longitude, zone, rise: false);
    }

    // The formulas give the time for a UTC date. Far east or west, the sunrise of a local day can fall on the UTC day
    // before or after it, so the days either side are tried too and the one on the asked local day is taken.
    private static DateTime? OnLocalDay(DateOnly day, double latitude, double longitude, TimeZoneInfo zone, bool rise)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime? found = null;
        for (var offset = -1; offset <= 1; offset++)
        {
            if (OnUtcDay(day.AddDays(offset), latitude, longitude, rise) is not { } utc)
            {
                continue;
            }

            if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone)) == day)
            {
                found = utc;
            }
        }

        return found;
    }

    private static DateTime? OnUtcDay(DateOnly utcDay, double latitude, double longitude, bool rise)
    {
        var noon = 720 - (4 * longitude);
        if (MinutesOfDay(utcDay, latitude, longitude, rise, noon) is not { } first
            || MinutesOfDay(utcDay, latitude, longitude, rise, first) is not { } minutes)
        {
            return null;
        }

        var start = utcDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return start.AddMinutes(Math.Round(minutes, MidpointRounding.AwayFromZero));
    }

    // Minutes after 00:00 UTC of the day, with the sun's position taken at minute "at" of it; null when the sun doesn't
    // cross the horizon: above 1 it stays below it all day, below -1 above it.
    private static double? MinutesOfDay(DateOnly utcDay, double latitude, double longitude, bool rise, double at)
    {
        var julianDay = utcDay.DayNumber + 1721425.5 + (at / 1440);
        var t = (julianDay - 2451545) / 36525;
        var meanLongitude = (280.46646 + (t * (36000.76983 + (t * 0.0003032)))) % 360;
        var meanAnomaly = 357.52911 + (t * (35999.05029 - (0.0001537 * t)));
        var eccentricity = 0.016708634 - (t * (0.000042037 + (0.0000001267 * t)));
        var center = (Sin(meanAnomaly) * (1.914602 - (t * (0.004817 + (0.000014 * t)))))
            + (Sin(2 * meanAnomaly) * (0.019993 - (0.000101 * t)))
            + (Sin(3 * meanAnomaly) * 0.000289);
        var omega = 125.04 - (1934.136 * t);
        var apparentLongitude = meanLongitude + center - 0.00569 - (0.00478 * Sin(omega));
        var meanObliquity = 23 + ((26 + ((21.448 - (t * (46.815 + (t * (0.00059 - (t * 0.001813)))))) / 60)) / 60);
        var obliquity = meanObliquity + (0.00256 * Cos(omega));
        var declination = Math.Asin(Sin(obliquity) * Sin(apparentLongitude));
        var y = Math.Pow(Math.Tan(Radians(obliquity / 2)), 2);
        var equationOfTime = 4 * Degrees((y * Sin(2 * meanLongitude))
            - (2 * eccentricity * Sin(meanAnomaly))
            + (4 * eccentricity * y * Sin(meanAnomaly) * Cos(2 * meanLongitude))
            - (0.5 * y * y * Sin(4 * meanLongitude))
            - (1.25 * eccentricity * eccentricity * Sin(2 * meanAnomaly)));

        var phi = Radians(latitude);
        var cosHourAngle = (Cos(Zenith) / (Math.Cos(phi) * Math.Cos(declination))) - (Math.Tan(phi) * Math.Tan(declination));
        if (double.IsNaN(cosHourAngle) || cosHourAngle is < -1 or > 1)
        {
            return null;
        }

        var hourAngle = Degrees(Math.Acos(cosHourAngle));
        return 720 - (4 * longitude) - equationOfTime + (rise ? -4 * hourAngle : 4 * hourAngle);
    }

    private static double Sin(double degrees) => Math.Sin(Radians(degrees));

    private static double Cos(double degrees) => Math.Cos(Radians(degrees));

    private static double Degrees(double radians) => radians * 180 / Math.PI;

    private static double Radians(double degrees) => degrees * Math.PI / 180;
}
