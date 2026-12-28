using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Events;

/// <summary>Which events the Events screen shows.</summary>
public enum EventFilter
{
    All,
    People,
    Automatic,
}

/// <summary>One row on the Events screen.</summary>
/// <param name="Board">
/// With two or more boards, the board's name, before the row's target ("PAINT SHOP Spray booth fan"); null with one
/// board, for an event about no board, and when the board is the event's subject.
/// </param>
public sealed record EventRow(int Id, DateTime TimestampLocal, EventView View, string? Board = null);

/// <summary>A day's events under its heading, e.g. "TODAY".</summary>
public sealed record EventDay(string Heading, IReadOnlyList<EventRow> Rows);

/// <summary>
/// Reads the event log for the Events screen, newest first, a page at a time.
/// </summary>
public sealed class EventsHandler
{
    public const int PageSize = 50;

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly LocalClock _clock;
    private readonly EventText _text;
    private readonly IStringLocalizer<Texts> _texts;

    public EventsHandler(IDbContextFactory<ContactorDbContext> dbFactory, LocalClock clock, EventText text, IStringLocalizer<Texts> texts)
    {
        _text = text;
        _texts = texts;
        _dbFactory = dbFactory;
        _clock = clock;
    }

    /// <summary>
    /// Up to <paramref name="count"/> events that come after the event <paramref name="beforeId"/> in the list (or
    /// the newest when null). The list is ordered by time, newest first, with the id breaking ties: some events are
    /// written after the time they record (a lost connection is logged 30 s later). Paging from the last row shown,
    /// rather than by offset, keeps a page from repeating rows when new events arrive meanwhile.
    /// </summary>
    /// <param name="relayId">Only this relay's events, or every event when null.</param>
    /// <param name="groupId">Only this group's events, or every event when null.</param>
    /// <param name="boards">
    /// Only these boards' events, and the events about no board; every event when null (the board filter shows every
    /// board).
    /// </param>
    public async Task<IReadOnlyList<EventRow>> GetAsync(
        EventFilter filter,
        int? beforeId,
        int count,
        CancellationToken cancellationToken,
        int? relayId = null,
        int? groupId = null,
        int? inputId = null,
        IReadOnlyCollection<int>? boards = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.EventLog.AsNoTracking();
        if (beforeId is { } before)
        {
            var last = await db.EventLog.AsNoTracking().Where(e => e.Id == before).Select(e => (DateTime?)e.TimestampUtc).SingleOrDefaultAsync(cancellationToken);
            if (last is not { } lastTime)
            {
                return [];
            }

            query = query.Where(e => e.TimestampUtc < lastTime || (e.TimestampUtc == lastTime && e.Id < before));
        }

        if (relayId is { } onlyRelay)
        {
            query = query.Where(e => e.RelayId == onlyRelay);
        }

        if (groupId is { } onlyGroup)
        {
            query = query.Where(e => e.GroupId == onlyGroup);
        }

        if (inputId is { } onlyInput)
        {
            query = query.Where(e => e.InputId == onlyInput);
        }

        if (boards is not null)
        {
            var ids = boards.ToList();
            query = query.Where(e => e.BoardId == null || ids.Contains(e.BoardId.Value));
        }

        // People are the actors with an e-mail address; everything else is automatic.
        query = filter switch
        {
            EventFilter.People => query.Where(e => e.Actor.Contains('@')),
            EventFilter.Automatic => query.Where(e => !e.Actor.Contains('@')),
            _ => query,
        };

        var entries = await query.OrderByDescending(e => e.TimestampUtc).ThenByDescending(e => e.Id).Take(count).ToListAsync(cancellationToken);
        var relayNames = await db.Relays.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken);
        var personNames = await ActorNames.LoadAsync(db, cancellationToken);
        var groupNames = await db.RelayGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken);

        // With one board every event is about it, and the rows read as they always did.
        var boardNames = await db.Boards.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Name, cancellationToken);
        var several = boardNames.Count > 1;

        return [.. entries.Select(e =>
        {
            var boardName = several && e.BoardId is { } boardId && boardNames.GetValueOrDefault(boardId) is { Length: > 0 } name ? name : null;
            // A relay or input a board replace left out has no row any more: its event shows the name saved then.
            var view = _text.For(
                e,
                e.RelayId is { } relayId ? relayNames.GetValueOrDefault(relayId) ?? e.RelayName : null,
                personNames.GetValueOrDefault(e.Actor) ?? (EventActors.TryInput(e.Actor, out _) ? e.InputName : null),
                e.GroupId is { } eventGroupId ? groupNames.GetValueOrDefault(eventGroupId) : null,
                e.Action == EventActions.InputChanged ? personNames.GetValueOrDefault(EventActors.ForInput(e.InputId ?? 1)) ?? e.InputName : null,
                boardName);
            return new EventRow(e.Id, _clock.ToLocal(e.TimestampUtc), view, EventText.NamesBoard(e) ? null : boardName);
        })];
    }

    /// <summary>Groups rows (newest first) under one heading per local day.</summary>
    public IReadOnlyList<EventDay> GroupByDay(IEnumerable<EventRow> rows)
    {
        var today = _clock.Now.Date;
        return [.. rows
            .GroupBy(r => r.TimestampLocal.Date)
            .Select(g => new EventDay(Heading(g.Key, today), [.. g]))];
    }

    /// <summary>The day under an event on the Relay screen: "Today", "Yesterday", otherwise e.g. "Monday 2 Nov".</summary>
    public string DayLabel(DateTime local)
    {
        return Day(local, _clock.Now);
    }

    /// <summary>
    /// "TODAY", "YESTERDAY", otherwise e.g. "MONDAY 2 NOV" (with the year when it isn't this year), with the language's
    /// day and month names.
    /// </summary>
    public string Heading(DateTime day, DateTime today)
    {
        return Day(day, today).ToUpper(CultureInfo.CurrentCulture);
    }

    private string Day(DateTime day, DateTime today)
    {
        var days = (today.Date - day.Date).Days;
        if (days == 0)
        {
            return _texts["Events.Day.Today"];
        }

        if (days == 1)
        {
            return _texts["Events.Day.Yesterday"];
        }

        return day.ToString(_texts[day.Year == today.Year ? "Events.Day.Format" : "Events.Day.YearFormat"], CultureInfo.CurrentCulture);
    }
}
