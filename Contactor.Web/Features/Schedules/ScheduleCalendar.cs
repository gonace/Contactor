using Contactor.Web.Features.Location;
using Contactor.Web.Persistence;

namespace Contactor.Web.Features.Schedules;

/// <summary>One run of a schedule: on at <see cref="OnUtc"/>, off at <see cref="OffUtc"/>, for a relay or a group.</summary>
public sealed record ScheduleWindow(int ScheduleId, int? RelayId, int? GroupId, DateTime OnUtc, DateTime OffUtc)
{
    public bool Contains(DateTime utc)
    {
        return OnUtc <= utc && utc < OffUtc;
    }
}

/// <summary>
/// Turns schedules (local days and times) into runs in UTC. A run belongs to the day it starts, also over midnight.
/// Daylight saving: a local time that doesn't exist (02:30 on the spring change) moves to the first valid minute after
/// it, and one that exists twice (02:30 on the autumn change) counts once, at its first occurrence. A side that follows
/// the sun (Issue #652) takes that day's sunrise or sunset at the location, moved by its offset. When both sides are
/// times of day, an off time not after the on time is the next day. When both follow the sun, the schedule's shape
/// alone decides (sunrise counted as 06:00 and sunset as 18:00, with the offsets): sunset to sunrise is the next day,
/// sunrise to sunset the same day, and the day is skipped when the off doesn't come after the on. When one follows the
/// sun: an off after the on the same day is that day; else an off that comes after the on in the shape is the next
/// day, e.g. sunset to 01:00; else the day is skipped, e.g. sunset to 22:00 in June, when the sun sets after 22:00. A
/// day without the sun's time (polar day or night), or without a location, is skipped too.
/// </summary>
public static class ScheduleCalendar
{
    // A clock change is at most an hour here; this bounds the search for the next valid minute.
    private const int MaxGapMinutes = 180;

    /// <summary>Every run of the enabled schedules that overlaps <paramref name="fromUtc"/>..<paramref name="toUtc"/>.</summary>
    public static IReadOnlyList<ScheduleWindow> Windows(
        IEnumerable<Schedule> schedules,
        TimeZoneInfo zone,
        DateTime fromUtc,
        DateTime toUtc,
        AppLocation? location = null)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(zone);

        // One day either side: a run that started yesterday evening can still be running, and local dates differ
        // from UTC dates.
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(fromUtc, zone)).AddDays(-1);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(toUtc, zone)).AddDays(1);
        List<ScheduleWindow> windows = [];
        foreach (var schedule in schedules.Where(s => s.IsEnabled))
        {
            for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
            {
                if (!schedule.Days.HasFlag(DayOf(day)))
                {
                    continue;
                }

                if (Run(schedule, day, zone, location) is not ({ } onUtc, { } offUtc))
                {
                    continue;
                }

                // A clock change can squeeze a short run to nothing (on 02:10, off 02:50 on the spring change).
                if (offUtc > onUtc && offUtc > fromUtc && onUtc <= toUtc)
                {
                    windows.Add(new ScheduleWindow(schedule.Id, schedule.RelayId, schedule.GroupId, onUtc, offUtc));
                }
            }
        }

        return [.. windows.OrderBy(w => w.OnUtc)];
    }

    /// <summary>Whether a side of the schedule follows sunrise or sunset, so its runs need the location.</summary>
    public static bool FollowsTheSun(Schedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return schedule.OnKind != ScheduleTimeKind.Time || schedule.OffKind != ScheduleTimeKind.Time;
    }

    /// <summary>
    /// Whether a schedule that follows the sun has no run on <paramref name="day"/>, one of its days, by the rules above:
    /// for "Schedule: skipped today".
    /// </summary>
    public static bool IsSkipped(Schedule schedule, DateOnly day, TimeZoneInfo zone, AppLocation? location)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return schedule.IsEnabled
            && FollowsTheSun(schedule)
            && schedule.Days.HasFlag(DayOf(day))
            && Run(schedule, day, zone, location).OnUtc is null;
    }

    /// <summary>
    /// The run a schedule has on <paramref name="day"/> by the rules above: on and off in UTC, or nulls when the day is
    /// skipped. It doesn't look at the schedule's days.
    /// </summary>
    public static (DateTime? OnUtc, DateTime? OffUtc) Run(Schedule schedule, DateOnly day, TimeZoneInfo zone, AppLocation? location)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        if (schedule.OnKind == ScheduleTimeKind.Time && schedule.OffKind == ScheduleTimeKind.Time)
        {
            var offDay = schedule.OffTime > schedule.OnTime ? day : day.AddDays(1);
            return (ToUtc(day, schedule.OnTime, zone), ToUtc(offDay, schedule.OffTime, zone));
        }

        if (At(day, schedule.OnKind, schedule.OnTime, schedule.OnOffsetMinutes, zone, location) is not { } onUtc)
        {
            return (null, null);
        }

        var on = ScheduleSide.OnOf(schedule);
        var off = ScheduleSide.OffOf(schedule);
        var overnight = ScheduleSide.OffIsNextDay(on, off);
        var sameDay = At(day, off.Kind, off.Time, off.OffsetMinutes, zone, location);
        var nextDay = overnight ? At(day.AddDays(1), off.Kind, off.Time, off.OffsetMinutes, zone, location) : null;

        // Both sides follow the sun: the shape decides, so "2 h before sunset to 2 h after sunrise" stays a night's
        // run on the shortest days far north, when the off would come after the on the same day.
        if (on.FollowsTheSun && off.FollowsTheSun)
        {
            var end = overnight ? nextDay : sameDay;
            return end > onUtc ? (onUtc, end) : (null, null);
        }

        if (sameDay > onUtc)
        {
            return (onUtc, sameDay);
        }

        return nextDay > onUtc ? (onUtc, nextDay) : (null, null);
    }

    /// <summary>When a side is on <paramref name="day"/>, in UTC: its time of day, or the sun's time moved by the
    /// offset; null without the sun's time that day or without a location.</summary>
    public static DateTime? At(DateOnly day, ScheduleTimeKind kind, TimeOnly time, int offsetMinutes, TimeZoneInfo zone, AppLocation? location)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (kind == ScheduleTimeKind.Time)
        {
            return ToUtc(day, time, zone);
        }

        if (location is null)
        {
            return null;
        }

        var sun = kind == ScheduleTimeKind.Sunrise
            ? SunCalculator.Sunrise(day, location.Latitude, location.Longitude, zone)
            : SunCalculator.Sunset(day, location.Latitude, location.Longitude, zone);
        return sun?.AddMinutes(offsetMinutes);
    }

    /// <summary>A local date and time in UTC, by the daylight saving rules above.</summary>
    public static DateTime ToUtc(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        for (var i = 0; zone.IsInvalidTime(local) && i < MaxGapMinutes; i++)
        {
            local = local.AddMinutes(1);
        }

        if (zone.IsAmbiguousTime(local))
        {
            // The first occurrence has the larger offset (summer time), so the earlier UTC instant.
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static ScheduleDays DayOf(DateOnly day)
    {
        return day.DayOfWeek switch
        {
            DayOfWeek.Monday => ScheduleDays.Monday,
            DayOfWeek.Tuesday => ScheduleDays.Tuesday,
            DayOfWeek.Wednesday => ScheduleDays.Wednesday,
            DayOfWeek.Thursday => ScheduleDays.Thursday,
            DayOfWeek.Friday => ScheduleDays.Friday,
            DayOfWeek.Saturday => ScheduleDays.Saturday,
            _ => ScheduleDays.Sunday,
        };
    }
}
