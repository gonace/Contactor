using System.Globalization;
using Contactor.Boards;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Boards;

/// <summary>What stopping a board is for: what its messages say was not done.</summary>
public enum BoardChange
{
    /// <summary>The board is being removed (<see cref="BoardRemoval"/>): "Nothing was removed."</summary>
    Remove,

    /// <summary>The board is being replaced by another (<see cref="BoardReplacement"/>): "Nothing was replaced."</summary>
    Replace,
}

/// <summary>
/// Stops a board before it is taken out of the app (<see cref="BoardRemoval"/>) or replaced (<see cref="BoardReplacement"/>). The board is closed to every new ON
/// (<see cref="LiveBoard.CloseAsync"/>): no tap, schedule, input action or group step can turn a relay on. A board that
/// answers then has its relays turned off: "All off" for that board (<see cref="RelayControl.TurnAllOffAsync"/>), its
/// groups stopping in their order with their run-on times, until the board shows every relay off, within
/// <see cref="OffWait"/>. A group still running on then means the board isn't stopped, and it is opened again. The
/// caller holds its own gate, so one board change runs at a time. Not registered in DI: each caller makes its own on the
/// <see cref="TimeProvider"/> and <see cref="LocalClock"/> it was given, so a test's clock reaches the waits.
/// </summary>
public sealed class BoardShutdown
{
    /// <summary>How long the board has to show every relay off before stopping it is given up.</summary>
    public static readonly TimeSpan OffWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How much longer it waits when every relay shows off and only the board's report since the last command is missing.
    /// </summary>
    public static readonly TimeSpan ReportWait = TimeSpan.FromSeconds(3);

    /// <summary>How often the board's relays are looked at meanwhile.</summary>
    public static readonly TimeSpan OffCheck = TimeSpan.FromMilliseconds(500);

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly RelayControl _control;
    private readonly GroupSequencer _groups;
    private readonly LocalClock _clock;
    private readonly TimeProvider _time;
    private readonly IStringLocalizer<Texts> _texts;

    public BoardShutdown(
        IDbContextFactory<ContactorDbContext> dbFactory,
        RelayControl control,
        GroupSequencer groups,
        LocalClock clock,
        TimeProvider time,
        IStringLocalizer<Texts> texts)
    {
        _dbFactory = dbFactory;
        _control = control;
        _groups = groups;
        _clock = clock;
        _time = time;
        _texts = texts;
    }

    /// <summary>
    /// The relays of the board's groups that stopping it can't turn off now (<see cref="KeptOnRelay"/>), in channel order.
    /// </summary>
    public async Task<IReadOnlyList<KeptOnRelay>> KeptOnAsync(LiveBoard live, CancellationToken cancellationToken)
    {
        var (_, kept) = await StoppingAsync(live, cancellationToken);
        return kept;
    }

    /// <summary>
    /// Closes the board <paramref name="name"/> to every new ON and, when it answers, turns its relays off.
    /// <paramref name="turnOffFirst"/> is what the person was told: true when its relays would be turned off first, so a
    /// board that has lost contact since isn't stopped then. A board without contact, when the person was told so, is
    /// left as it is: whatever is on stays on. Returns null when the board is stopped, and stays closed: the caller opens
    /// it again (<see cref="LiveBoard.Reopen"/>) if what it does next fails. Otherwise returns the message to show, in the
    /// words of <paramref name="change"/>, and the board is open again, as it is when this throws.
    /// </summary>
    public async Task<string?> StopAsync(LiveBoard? live, string name, bool turnOffFirst, string userEmail, BoardChange change, CancellationToken cancellationToken)
    {
        var stopped = false;
        try
        {
            // Closed to every new ON, and every ON already under way has landed: none comes after the last look.
            if (live is not null)
            {
                await live.CloseAsync();
            }

            if (live is not null && live.State.IsConnected)
            {
                var (error, lost) = await TurnOffAsync(live, name, userEmail, change, cancellationToken);
                if (error is not null && (turnOffFirst || !lost))
                {
                    return error;
                }
            }
            else if (turnOffFirst)
            {
                return LostText(name, change);
            }

            stopped = true;
            return null;
        }
        finally
        {
            if (!stopped)
            {
                live?.Reopen();
            }
        }
    }

    private string LostText(string name, BoardChange change)
    {
        return change == BoardChange.Replace ? _texts["Boards.Replace.Lost", name] : _texts["Boards.Remove.Lost", name];
    }

    // "All off" for the board, its groups stopping in their order with their run-on times, until the board shows every
    // relay off and no group is stopping. The board is closed meanwhile, so nothing but a stop's run-on turns one on
    // again; a relay that is on again all the same gets "All off" once more, which logs no "Off": only the first does.
    // A relay the board controls by itself (BoardState.Unavailable) is left as it is: no OFF reaches it.
    // A group still running on when the wait ends, or whose run-on ends after it, means the board isn't stopped.
    // Returns why not, and whether that was a lost contact.
    private async Task<(string? Error, bool Lost)> TurnOffAsync(LiveBoard live, string name, string userEmail, BoardChange change, CancellationToken cancellationToken)
    {
        var boardId = live.BoardId;
        try
        {
            var all = live.Capabilities.AllRelays;
            await _control.TurnAllOffAsync(boardId, userEmail, cancellationToken);
            var deadline = _clock.UtcNow + OffWait;
            var kept = ChannelMask.None;
            while (true)
            {
                // Under the board's group lock: no group step is half done (a trip's OFF sent, its run-on's ON not yet).
                var ((state, reported), (stopping, keptOn)) = await _groups.ExclusiveAsync(
                    boardId,
                    async () => (live.ReadReported(), await StoppingAsync(live, cancellationToken)),
                    cancellationToken);

                // What it can't turn off: a relay the board controls by itself, and what the interlock keeps on above one
                // that is on (the fan while the heater is). Both stay as they are, as the confirmation said.
                kept = state.Unavailable | ChannelMask.Of(keptOn.Select(k => k.Channel));
                var now = _clock.UtcNow;
                if (!state.IsConnected)
                {
                    return (LostText(name, change), true);
                }

                var runOn = stopping.OrderByDescending(g => g.Off).FirstOrDefault();
                if (runOn is not null && runOn.Off > now && (runOn.Off > deadline || now >= deadline))
                {
                    var until = _clock.ToLocal(runOn.Off).ToString("HH:mm", CultureInfo.InvariantCulture);
                    return (change == BoardChange.Replace
                        ? _texts["Boards.Replace.RunsOn", runOn.Name, until, name]
                        : _texts["Boards.Remove.RunsOn", runOn.Name, until, name], false);
                }

                // A state from before the last command proves nothing: a relay may be on unseen.
                var off = stopping.Count == 0 && (state.Relays & all).Except(kept).IsEmpty;
                if (off && reported)
                {
                    return (null, false);
                }

                // The last OFF can go out just before the wait ends: the board then gets the time to report it.
                if (now >= (off ? deadline + ReportWait : deadline))
                {
                    return (change == BoardChange.Replace ? _texts["Boards.Replace.NotOff", name] : _texts["Boards.Remove.NotOff", name], false);
                }

                if (!reported)
                {
                    // Asked for: a board that reports only changes may have nothing to say by itself.
                    await live.RefreshAsync(cancellationToken);
                }

                await Task.Delay(OffCheck, _time, cancellationToken);
                if (!(live.State.Relays & all).Except(live.State.Unavailable | kept).IsEmpty)
                {
                    // Once more for what is still on, without logging it again: a group that is already stopping
                    // carries on as it was.
                    await _control.TurnAllOffAgainAsync(boardId, userEmail, cancellationToken);
                }
            }
        }
        catch (BoardNotConnectedException)
        {
            return (LostText(name, change), true);
        }
    }

    // The board's groups that are stopping, each with when its last relay goes off: the run-on under way (or about to
    // start, a step the board hasn't confirmed yet) and every run-on above it, each counted from the one below.
    // A group whose stop waits for a relay the board controls by itself (GroupPlanner.HeldOn) isn't counted: it can't
    // finish while that relay is on, and its relays that stay on are returned as kept on.
    private async Task<(List<Stopping> Stopping, List<KeptOnRelay> KeptOn)> StoppingAsync(LiveBoard live, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var groups = await db.RelayGroups.AsNoTracking()
            .Where(g => g.BoardId == live.BoardId)
            .Include(g => g.Steps).ThenInclude(s => s.Members).ThenInclude(m => m.Relay)
            .ToListAsync(cancellationToken);
        var ids = groups.Select(g => g.Id).ToList();
        var runtimes = await db.GroupRuntimes.AsNoTracking()
            .Where(r => ids.Contains(r.GroupId) && r.Phase == GroupPhases.Stopping)
            .ToDictionaryAsync(r => r.GroupId, cancellationToken);
        var now = _clock.UtcNow;
        var state = live.State;
        List<Stopping> stopping = [];
        List<KeptOnRelay> keptOn = [];
        foreach (var group in groups)
        {
            var steps = GroupSteps.Of(group);
            var held = GroupPlanner.HeldOn(steps, state);
            var by = held.IsEmpty ? default : held.By[0].Relay;
            keptOn.AddRange(held.Kept.Select(k => new KeptOnRelay(k.Relay.Channel, k.Relay.Name, by!.Channel, by.Name)));
            if (!runtimes.TryGetValue(group.Id, out var runtime) || !held.IsEmpty)
            {
                continue;
            }

            // The lowest step that is, or is about to be, on (a step partly on, below the steps all on, counts): it runs
            // on next, then each one above it.
            var level = GroupPlanner.Level(steps, state);
            if (GroupPlanner.Reach(steps, state) == level + 1)
            {
                level++;
            }

            var low = Math.Max(level, runtime.PendingOn ? runtime.PendingStep ?? 0 : 0);
            low = Math.Min(low, steps.Count);
            var above = steps.Take(Math.Max(low - 1, 0)).Sum(s => s.RunOnSec);
            var off = runtime.NextStepAtUtc is { } next
                ? Max(next, now).AddSeconds(above)
                : now.AddSeconds(above + (low > 0 ? steps[low - 1].RunOnSec : 0));
            stopping.Add(new Stopping(group.Name, off));
        }

        return (stopping, [.. keptOn.OrderBy(k => k.Channel)]);
    }

    private static DateTime Max(DateTime a, DateTime b)
    {
        return a > b ? a : b;
    }

    // A group that is stopping, and when its last relay goes off.
    private sealed record Stopping(string Name, DateTime Off);
}
