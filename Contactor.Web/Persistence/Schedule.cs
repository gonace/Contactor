namespace Contactor.Web.Persistence;

/// <summary>
/// Turns a relay, or a group of relays, on and off on given days: exactly one of <see cref="RelayId"/> and
/// <see cref="GroupId"/> is set. Times are local (Europe/Stockholm); an <see cref="OffTime"/> before
/// <see cref="OnTime"/> runs over midnight and belongs to the day it started. Each side may follow the sun instead
/// (<see cref="OnKind"/>, <see cref="OffKind"/>, Issue #652): sunrise or sunset at the installation's location, moved by
/// its offset; its time field is then not used.
/// </summary>
public sealed class Schedule
{
    public int Id { get; set; }

    /// <summary>The relay it switches, or null for a group's schedule.</summary>
    public int? RelayId { get; set; }

    public Relay? Relay { get; set; }

    /// <summary>The group it starts and stops, or null for a relay's schedule.</summary>
    public int? GroupId { get; set; }

    public RelayGroup? Group { get; set; }

    public ScheduleDays Days { get; set; }

    public TimeOnly OnTime { get; set; }

    public TimeOnly OffTime { get; set; }

    /// <summary>What turns it on: <see cref="OnTime"/>, or sunrise or sunset moved by <see cref="OnOffsetMinutes"/>.</summary>
    public ScheduleTimeKind OnKind { get; set; }

    /// <summary>Minutes after (or, negative, before) the sun's time; 0 for a time of day.</summary>
    public int OnOffsetMinutes { get; set; }

    /// <summary>What turns it off: <see cref="OffTime"/>, or sunrise or sunset moved by <see cref="OffOffsetMinutes"/>.</summary>
    public ScheduleTimeKind OffKind { get; set; }

    /// <summary>Minutes after (or, negative, before) the sun's time; 0 for a time of day.</summary>
    public int OffOffsetMinutes { get; set; }

    public bool IsEnabled { get; set; }

    /// <summary>The e-mail of the user who created it.</summary>
    public string CreatedBy { get; set; } = "";
}

/// <summary>What a side of a schedule follows: a time of day, sunrise or sunset. Stored as its number.</summary>
public enum ScheduleTimeKind
{
    Time = 0,
    Sunrise = 1,
    Sunset = 2,
}

/// <summary>Days of the week, as stored in <see cref="Schedule.Days"/>.</summary>
[Flags]
public enum ScheduleDays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    All = Weekdays | Saturday | Sunday,
}
