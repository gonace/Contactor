using Contactor.Web.Features.Location;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contactor.Web.Features.Schedules;

/// <summary>What the schedules say about a relay or a group right now.</summary>
/// <param name="RunningUntilUtc">When the run going on now ends (the latest end when runs overlap), or null.</param>
/// <param name="NextOnUtc">When a schedule next turns it on within the coming 24 h, or null.</param>
/// <param name="SkippedToday">A schedule that follows the sun has no run today (Issue #652), e.g. on at sunset and off at
/// 22:00 in June.</param>
public sealed record RelayOutlook(DateTime? RunningUntilUtc, DateTime? NextOnUtc, bool SkippedToday = false);

/// <summary>
/// Reads the schedules for the status lines: "On since 06:30 · schedule · off 08:00" and "Schedule: on tomorrow 06:30".
/// </summary>
public sealed class ScheduleOutlook
{
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(24);

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly LocalClock _clock;

    public ScheduleOutlook(IDbContextFactory<ContactorDbContext> dbFactory, LocalClock clock)
    {
        _dbFactory = dbFactory;
        _clock = clock;
    }

    /// <summary>By relay id.</summary>
    public async Task<IReadOnlyDictionary<int, RelayOutlook>> GetAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules.AsNoTracking().Where(s => s.IsEnabled && s.RelayId != null).ToListAsync(cancellationToken);
        return For(schedules, _clock.Zone, _clock.UtcNow, await LocationOfAsync(db, schedules, cancellationToken));
    }

    /// <summary>By group id.</summary>
    public async Task<IReadOnlyDictionary<int, RelayOutlook>> GetGroupsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules.AsNoTracking().Where(s => s.IsEnabled && s.GroupId != null).ToListAsync(cancellationToken);
        return For(schedules, _clock.Zone, _clock.UtcNow, await LocationOfAsync(db, schedules, cancellationToken), w => w.GroupId);
    }

    /// <summary>By relay id; a group's schedules are left out.</summary>
    public static IReadOnlyDictionary<int, RelayOutlook> For(IEnumerable<Schedule> schedules, TimeZoneInfo zone, DateTime nowUtc, AppLocation? location = null)
    {
        return For(schedules, zone, nowUtc, location, w => w.RelayId);
    }

    private static async Task<AppLocation?> LocationOfAsync(ContactorDbContext db, List<Schedule> schedules, CancellationToken cancellationToken)
    {
        return schedules.Any(ScheduleCalendar.FollowsTheSun) ? await LocationHandler.ReadAsync(db, cancellationToken) : null;
    }

    private static Dictionary<int, RelayOutlook> For(IEnumerable<Schedule> schedules, TimeZoneInfo zone, DateTime nowUtc, AppLocation? location, Func<ScheduleWindow, int?> keyOf)
    {
        var list = schedules.ToList();
        var windows = ScheduleCalendar.Windows(list, zone, nowUtc, nowUtc + Horizon, location);
        var outlooks = windows
            .Where(w => keyOf(w) is not null)
            .GroupBy(w => keyOf(w)!.Value)
            .ToDictionary(
                g => g.Key,
                g => new RelayOutlook(
                    g.Where(w => w.Contains(nowUtc)).Select(w => (DateTime?)w.OffUtc).Max(),
                    g.Where(w => w.OnUtc > nowUtc && w.OnUtc <= nowUtc + Horizon).Select(w => (DateTime?)w.OnUtc).Min()));

        // A schedule's key is its relay or group, as for its runs.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        foreach (var schedule in list.Where(s => ScheduleCalendar.IsSkipped(s, today, zone, location)))
        {
            if (keyOf(new ScheduleWindow(schedule.Id, schedule.RelayId, schedule.GroupId, nowUtc, nowUtc)) is not { } key)
            {
                continue;
            }

            outlooks[key] = outlooks.TryGetValue(key, out var outlook)
                ? outlook with { SkippedToday = true }
                : new RelayOutlook(null, null, SkippedToday: true);
        }

        return outlooks;
    }
}
