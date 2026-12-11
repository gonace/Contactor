using System.Text.Json;
using System.Text.Json.Serialization;
using Contactor.Boards;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Location;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Schedules;

/// <summary>
/// A schedule as the screens show and edit it; <see cref="Id"/> is 0 for a new one. It is a relay's
/// (<see cref="RelayId"/>) or a group's (<see cref="GroupId"/>). A side may follow the sun (Issue #652): its kind and
/// offset; its time is then not used.
/// </summary>
public sealed record ScheduleModel(
    int Id,
    int? RelayId,
    ScheduleDays Days,
    TimeOnly OnTime,
    TimeOnly OffTime,
    bool IsEnabled,
    int? GroupId = null,
    ScheduleTimeKind OnKind = ScheduleTimeKind.Time,
    int OnOffsetMinutes = 0,
    ScheduleTimeKind OffKind = ScheduleTimeKind.Time,
    int OffOffsetMinutes = 0)
{
    public ScheduleSide On => new(OnKind, OnTime, OnOffsetMinutes);

    public ScheduleSide Off => new(OffKind, OffTime, OffOffsetMinutes);
}

/// <summary>
/// Creates, changes, pauses and deletes schedules, and logs each change with who made it.
/// </summary>
public sealed class SchedulesHandler
{
    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly BoardRegistry _registry;
    private readonly LocalClock _clock;
    private readonly RelayChanges _changes;
    private readonly IStringLocalizer<Texts> _texts;

    public SchedulesHandler(IDbContextFactory<ContactorDbContext> dbFactory, BoardRegistry registry, LocalClock clock, RelayChanges changes, IStringLocalizer<Texts> texts)
    {
        _texts = texts;
        _registry = registry;
        _dbFactory = dbFactory;
        _clock = clock;
        _changes = changes;
    }

    /// <summary>A relay's schedules.</summary>
    public async Task<IReadOnlyList<ScheduleModel>> ListAsync(int relayId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return InWeekOrder(await db.Schedules.AsNoTracking().Where(s => s.RelayId == relayId).ToListAsync(cancellationToken));
    }

    /// <summary>A group's schedules.</summary>
    public async Task<IReadOnlyList<ScheduleModel>> ListForGroupAsync(int groupId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return InWeekOrder(await db.Schedules.AsNoTracking().Where(s => s.GroupId == groupId).ToListAsync(cancellationToken));
    }

    private static List<ScheduleModel> InWeekOrder(List<Schedule> schedules)
    {
        // Ordered by the first day and then the time, like a week on a calendar (Monday first).
        return [.. schedules
            .Select(ToModel)
            .OrderBy(s => FirstDayIndex(s.Days))
            .ThenBy(s => s.On.InShape)];
    }

    public async Task<ScheduleModel?> GetAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        return schedule is null ? null : ToModel(schedule);
    }

    /// <summary>Checks a schedule before it is saved; null when it is fine, otherwise the message to show.</summary>
    public string? Validate(ScheduleDays days, TimeOnly onTime, TimeOnly offTime)
    {
        return Validate(days, ScheduleSide.At(onTime), ScheduleSide.At(offTime));
    }

    /// <summary>Checks a schedule whose sides may follow the sun; null when it is fine, otherwise the message to show.</summary>
    public string? Validate(ScheduleDays days, ScheduleSide on, ScheduleSide off)
    {
        if ((days & ScheduleDays.All) == ScheduleDays.None || (days & ~ScheduleDays.All) != ScheduleDays.None)
        {
            return _texts["Schedules.Save.NoDay"];
        }

        if (!on.IsValid || !off.IsValid)
        {
            return _texts["Schedules.Save.BadTime"];
        }

        return on.SameAs(off) ? _texts["Schedules.Save.SameTime"].Value : null;
    }

    /// <summary>Adds a schedule (Id 0) or changes one. Returns null when saved, otherwise the message to show.</summary>
    public async Task<string?> SaveAsync(ScheduleModel model, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        var on = model.On with { Time = WholeMinute(model.OnTime) };
        var off = model.Off with { Time = WholeMinute(model.OffTime) };
        if (Validate(model.Days, on, off) is { } error)
        {
            return error;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        // The sun's times need the location; the screen asks for it first.
        if ((on.FollowsTheSun || off.FollowsTheSun) && await LocationHandler.ReadAsync(db, cancellationToken) is null)
        {
            return _texts["Schedules.Save.NoLocation"];
        }

        Schedule schedule;
        string action;
        if (model.Id == 0)
        {
            if ((model.RelayId is null) == (model.GroupId is null))
            {
                return _texts["Schedules.Save.NoTarget"];
            }

            if (model.GroupId is { } groupId)
            {
                if (!await db.RelayGroups.AnyAsync(g => g.Id == groupId, cancellationToken))
                {
                    return _texts["Schedules.GroupMissing"];
                }
            }
            else
            {
                // By the relay's channel on its own board: one its board doesn't have isn't offered.
                var relay = await db.Relays.AsNoTracking().Where(r => r.Id == model.RelayId).Select(r => new { r.BoardId, r.Channel }).SingleOrDefaultAsync(cancellationToken);
                if (relay is null || !_registry.HasRelay(relay.BoardId, relay.Channel))
                {
                    return _texts["Schedules.RelayMissing"];
                }

                // A relay in a group runs with its group; its own schedule would start it out of order.
                if (await db.RelayGroupMembers.AnyAsync(m => m.RelayId == model.RelayId, cancellationToken))
                {
                    return _texts["Schedules.Save.InGroup"];
                }
            }

            schedule = new Schedule { RelayId = model.RelayId, GroupId = model.GroupId, IsEnabled = true, CreatedBy = userEmail };
            db.Schedules.Add(schedule);
            action = EventActions.ScheduleAdd;
        }
        else
        {
            var existing = await db.Schedules.SingleOrDefaultAsync(s => s.Id == model.Id, cancellationToken);
            if (existing is null)
            {
                return _texts["Schedules.Missing"];
            }

            if (existing.Days == model.Days && ScheduleSide.OnOf(existing) == on && ScheduleSide.OffOf(existing) == off)
            {
                return null;
            }

            schedule = existing;
            action = EventActions.ScheduleEdit;
        }

        schedule.Days = model.Days;
        schedule.OnTime = on.Time;
        schedule.OffTime = off.Time;
        schedule.OnKind = on.Kind;
        schedule.OnOffsetMinutes = on.OffsetMinutes;
        schedule.OffKind = off.Kind;
        schedule.OffOffsetMinutes = off.OffsetMinutes;
        await LogAsync(db, schedule, userEmail, action, enabled: null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        _changes.Notify();
        return null;
    }

    /// <summary>Pauses or resumes a schedule; false when it no longer exists.</summary>
    public async Task<bool> SetEnabledAsync(int id, bool isEnabled, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.Schedules.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (schedule is null)
        {
            return false;
        }

        if (schedule.IsEnabled != isEnabled)
        {
            schedule.IsEnabled = isEnabled;
            await LogAsync(db, schedule, userEmail, EventActions.ScheduleEdit, isEnabled, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            _changes.Notify();
        }

        return true;
    }

    public async Task DeleteAsync(int id, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.Schedules.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (schedule is null)
        {
            return;
        }

        db.Schedules.Remove(schedule);
        await LogAsync(db, schedule, userEmail, EventActions.ScheduleDelete, enabled: null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        _changes.Notify();
    }

    private async Task LogAsync(ContactorDbContext db, Schedule schedule, string userEmail, string action, bool? enabled, CancellationToken cancellationToken)
    {
        // The board of the relay or group it is for: the event is about that board.
        var boardId = schedule.RelayId is { } relayId
            ? await db.Relays.Where(r => r.Id == relayId).Select(r => (int?)r.BoardId).SingleOrDefaultAsync(cancellationToken)
            : await db.RelayGroups.Where(g => g.Id == schedule.GroupId).Select(g => (int?)g.BoardId).SingleOrDefaultAsync(cancellationToken);
        db.EventLog.Add(new EventLogEntry
        {
            TimestampUtc = _clock.UtcNow,
            BoardId = boardId,
            RelayId = schedule.RelayId,
            GroupId = schedule.GroupId,
            Actor = userEmail,
            Action = action,
            Details = JsonSerializer.Serialize(new ScheduleDetails(
                (int)schedule.Days,
                ScheduleSide.OnOf(schedule).Code,
                ScheduleSide.OffOf(schedule).Code,
                enabled)),
        });
    }

    // Times are kept to the minute; seconds from a browser's time field would never match a tick.
    private static TimeOnly WholeMinute(TimeOnly time)
    {
        return new TimeOnly(time.Hour, time.Minute);
    }

    private static int FirstDayIndex(ScheduleDays days)
    {
        for (var i = 0; i < ScheduleText.Days.Count; i++)
        {
            if (days.HasFlag(ScheduleText.Days[i]))
            {
                return i;
            }
        }

        return ScheduleText.Days.Count;
    }

    private static ScheduleModel ToModel(Schedule schedule)
    {
        return new ScheduleModel(
            schedule.Id,
            schedule.RelayId,
            schedule.Days,
            schedule.OnTime,
            schedule.OffTime,
            schedule.IsEnabled,
            schedule.GroupId,
            schedule.OnKind,
            schedule.OnOffsetMinutes,
            schedule.OffKind,
            schedule.OffOffsetMinutes);
    }
}

/// <summary>The Details of a schedule event, so the log can say which schedule it was even after it is deleted.</summary>
/// <param name="Days">The <see cref="ScheduleDays"/> mask.</param>
/// <param name="On">"HH:mm", or the sun's time as <see cref="ScheduleSide.Code"/> ("sunset-30").</param>
/// <param name="Off">The same for the off.</param>
/// <param name="Enabled">Set when the schedule was paused (false) or resumed (true).</param>
public sealed record ScheduleDetails(
    [property: JsonPropertyName("days")] int Days,
    [property: JsonPropertyName("on")] string On,
    [property: JsonPropertyName("off")] string Off,
    [property: JsonPropertyName("enabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled);
