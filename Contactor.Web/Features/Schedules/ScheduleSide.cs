using System.Globalization;
using Contactor.Web.Persistence;

namespace Contactor.Web.Features.Schedules;

/// <summary>
/// One side of a schedule, its on or its off: a time of day, or sunrise or sunset moved by an offset (Issue #652).
/// <see cref="Time"/> is used only for <see cref="ScheduleTimeKind.Time"/>, and the offset only for the sun.
/// </summary>
public readonly record struct ScheduleSide(ScheduleTimeKind Kind, TimeOnly Time, int OffsetMinutes)
{
    /// <summary>The offsets the screen offers, earliest first: up to 2 hours before or after the sun's time.</summary>
    public static readonly IReadOnlyList<int> Offsets = [-120, -90, -60, -45, -30, -15, 0, 15, 30, 45, 60, 90, 120];

    public bool FollowsTheSun => Kind != ScheduleTimeKind.Time;

    /// <summary>A time of day.</summary>
    public static ScheduleSide At(TimeOnly time) => new(ScheduleTimeKind.Time, time, 0);

    /// <summary>Sunrise or sunset, moved by <paramref name="offsetMinutes"/>.</summary>
    public static ScheduleSide Sun(ScheduleTimeKind kind, int offsetMinutes = 0) => new(kind, TimeOnly.MinValue, offsetMinutes);

    /// <summary>Whether it can be saved: a known kind, and for the sun one of <see cref="Offsets"/>.</summary>
    public bool IsValid => Kind switch
    {
        ScheduleTimeKind.Time => OffsetMinutes == 0,
        ScheduleTimeKind.Sunrise or ScheduleTimeKind.Sunset => Offsets.Contains(OffsetMinutes),
        _ => false,
    };

    /// <summary>Whether two sides are the same moment every day: the same time, or the same sun's time and offset.</summary>
    public bool SameAs(ScheduleSide other)
    {
        return Kind == other.Kind && (Kind == ScheduleTimeKind.Time ? Time == other.Time : OffsetMinutes == other.OffsetMinutes);
    }

    /// <summary>
    /// Where it sits in a schedule's shape, in minutes after midnight: a time of day as it is, sunrise as 06:00 and
    /// sunset as 18:00, with the offset. It tells whether an off is the next day.
    /// </summary>
    public int InShape => Kind switch
    {
        ScheduleTimeKind.Sunrise => (6 * 60) + OffsetMinutes,
        ScheduleTimeKind.Sunset => (18 * 60) + OffsetMinutes,
        _ => (Time.Hour * 60) + Time.Minute,
    };

    /// <summary>Whether a schedule's off is the next day by its shape: after midnight when both are times of day.</summary>
    public static bool OffIsNextDay(ScheduleSide on, ScheduleSide off)
    {
        return !on.FollowsTheSun && !off.FollowsTheSun ? off.Time < on.Time : off.InShape <= on.InShape;
    }

    /// <summary>
    /// How the event log keeps it: "06:30", or "sunset", "sunset-30", "sunrise+60". A time of day keeps the form events
    /// had before Issue #652.
    /// </summary>
    public string Code => Kind switch
    {
        ScheduleTimeKind.Time => Time.ToString("HH:mm", CultureInfo.InvariantCulture),
        _ => (Kind == ScheduleTimeKind.Sunrise ? "sunrise" : "sunset")
            + (OffsetMinutes == 0 ? "" : OffsetMinutes.ToString("+0;-0", CultureInfo.InvariantCulture)),
    };

    /// <summary>Reads <see cref="Code"/>; null for anything else.</summary>
    public static ScheduleSide? Parse(string? code)
    {
        if (code is null or { Length: > 16 })
        {
            return null;
        }

        if (TimeOnly.TryParseExact(code, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return At(time);
        }

        foreach (var (word, kind) in new[] { ("sunrise", ScheduleTimeKind.Sunrise), ("sunset", ScheduleTimeKind.Sunset) })
        {
            if (!code.StartsWith(word, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = code[word.Length..];
            if (rest.Length == 0)
            {
                return Sun(kind);
            }

            if (rest[0] is '+' or '-' && int.TryParse(rest, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset))
            {
                var side = Sun(kind, offset);
                return side.IsValid ? side : null;
            }
        }

        return null;
    }

    /// <summary>The on side of a saved schedule.</summary>
    public static ScheduleSide OnOf(Schedule schedule) => new(schedule.OnKind, schedule.OnTime, schedule.OnOffsetMinutes);

    /// <summary>The off side of a saved schedule.</summary>
    public static ScheduleSide OffOf(Schedule schedule) => new(schedule.OffKind, schedule.OffTime, schedule.OffOffsetMinutes);
}
