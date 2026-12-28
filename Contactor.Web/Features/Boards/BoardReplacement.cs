using System.Text.Json;
using Contactor.Boards;
using Contactor.Web.Features.Backup;
using Contactor.Web.Features.BoardRules;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Location;
using Contactor.Web.Features.Relays;
using Contactor.Web.Features.Schedules;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Boards;

/// <summary>How a board replace went (<see cref="BoardReplacement.ReplaceAsync"/>).</summary>
public enum BoardReplaceStatus
{
    /// <summary>Replaced. A message, if any, is a warning about what came after (the groups' state after a power cut).</summary>
    Replaced,

    /// <summary>Something changed since the review was made: nothing was replaced; show the review again.</summary>
    SomethingChanged,

    /// <summary>Nothing was replaced, and the message says why; the old board works as before.</summary>
    NotReplaced,
}

/// <summary>How a board replace went, and what to show.</summary>
/// <param name="Status">Replaced, or why not.</param>
/// <param name="Message">What to show; null when replaced with nothing to add.</param>
public sealed record BoardReplaceResult(BoardReplaceStatus Status, string? Message);

/// <summary>
/// "Replace the board" (Issue #32): the board on a row becomes the new board made for it (<see cref="BoardReplacements"/>),
/// keeping its row, id, name, place, events and what the person chose to keep (<see cref="BoardReplacePlan"/>). One board
/// change at a time, with removals (<see cref="BoardRemoval.OneAtATimeAsync"/>), and never while the guide starts, cancels
/// or holds (<see cref="BoardReplacements.OneAtATimeAsync"/>), in this order:
/// <list type="number">
/// <item>The new board must be the one the review showed (its id and model), at an address and answering ("Board
/// online"); the plan is made again from the database and must be the one the review showed (its fingerprint), and
/// allowed. Otherwise nothing happens.</item>
/// <item>A backup, as "Make a copy now" (<see cref="BackupService.RunAsync"/>). If it fails, nothing changes.</item>
/// <item>The old board is stopped as a removal stops it (<see cref="BoardShutdown"/>): closed to every new ON, its relays
/// off and its groups stopped in their order with their run-on. A run-on past the wait, a relay that won't go off, or a
/// board that answered at the press and is lost since: nothing changes, and it is opened again. A board without contact
/// at the press is replaced as it is (decision 1 of 2026-12-28): the review said so.</item>
/// <item>The old board is held (<see cref="LiveBoard.HoldAsync"/>): from here nothing reaches it. The new board is held
/// too, so a board that takes one client is free for the switch.</item>
/// <item>One transaction: the plan is checked once more, what goes is deleted (its relays' and inputs' events keep
/// their names: <see cref="EventLogEntry.RelayName"/>, <see cref="EventLogEntry.InputName"/>), the kept relays, inputs
/// and analog inputs move to their new channels with the kept settings, the kept groups' steps are pruned, every kept
/// relay's and group's run ends, the new board's own rules (with their "Keep") and events move to the row, the row takes
/// the new model, address and login, the new board's other channels are seeded, and "board-replaced" is logged. On any
/// failure it rolls back, and both boards run as before. Once it is saved the new board's live board goes.</item>
/// <item>The board switches to the new model (<see cref="BoardRegistry.SwitchModelAsync(int, BoardModel, CancellationToken)"/>)
/// and opens again, without trying what it refused meanwhile. The schedules running now turn on at its first answer, as
/// at any reconnect (decision 3).</item>
/// <item>The groups kept: once the new board answers, within <see cref="AnswerWait"/>, their relays are set to Off after
/// a power cut as "Create group" sets them (<see cref="RelayPowerOnHandler.MakeGroupSafeAsync"/>); without an answer
/// nothing is sent or queued, and each group's page warns as usual.</item>
/// </list>
/// </summary>
public sealed partial class BoardReplacement
{
    /// <summary>How long the replace waits for the new board's first answer to set its groups' state after a power cut.</summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(10);

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly BoardRegistry _registry;
    private readonly BoardReplacements _replacements;
    private readonly BoardRemoval _removal;
    private readonly BoardShutdown _shutdown;
    private readonly BackupService _backup;
    private readonly RelayPowerOnHandler _powerOn;
    private readonly OwnRulesService _ownRules;
    private readonly RelayChanges _changes;
    private readonly LocalClock _clock;
    private readonly TimeProvider _time;
    private readonly ILogger<BoardReplacement> _logger;
    private readonly IStringLocalizer<Texts> _texts;

    public BoardReplacement(
        IDbContextFactory<ContactorDbContext> dbFactory,
        BoardRegistry registry,
        BoardReplacements replacements,
        BoardRemoval removal,
        BackupService backup,
        RelayControl control,
        GroupSequencer groups,
        RelayPowerOnHandler powerOn,
        OwnRulesService ownRules,
        RelayChanges changes,
        LocalClock clock,
        TimeProvider time,
        ILogger<BoardReplacement> logger,
        IStringLocalizer<Texts> texts)
    {
        _dbFactory = dbFactory;
        _registry = registry;
        _replacements = replacements;
        _removal = removal;

        // Its own, on the TimeProvider and LocalClock given here, as BoardRemoval makes its own.
        _shutdown = new BoardShutdown(dbFactory, control, groups, clock, time, texts);
        _backup = backup;
        _powerOn = powerOn;
        _ownRules = ownRules;
        _changes = changes;
        _clock = clock;
        _time = time;
        _logger = logger;
        _texts = texts;
    }

    /// <summary>The new board as it answers now, for <see cref="BoardReplacePlan.Make"/>.</summary>
    public static ReplaceNewBoard NewBoardOf(LiveBoard board)
    {
        ArgumentNullException.ThrowIfNull(board);
        var capabilities = board.Capabilities;
        var all = ChannelMask.Of(Enumerable.Range(1, capabilities.RelayCount));
        return new ReplaceNewBoard(capabilities.RelayCount, capabilities.InputCount, capabilities.AnalogInputCount, board.State.Unavailable & all);
    }

    /// <summary>
    /// The plan for replacing the board on this row with the new board made for it, as the review shows it and as
    /// <see cref="ReplaceAsync"/> makes it again; null when the board or its new board is gone.
    /// </summary>
    public async Task<BoardReplacePlan?> PlanAsync(int boardId, ReplaceChoices choices, ReplaceMapping mapping, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(mapping);
        if (_replacements.Find(boardId) is not { } candidate || _registry.Find(candidate.Board.BoardId) is null)
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Boards.AnyAsync(b => b.Id == boardId, cancellationToken))
        {
            return null;
        }

        return await MakePlanAsync(db, boardId, NewBoardOf(candidate.Board), choices, mapping, cancellationToken);
    }

    /// <summary>The board on this row as saved, for <see cref="BoardReplacePlan.Make"/>.</summary>
    public static async Task<ReplaceOldBoard> ReadOldAsync(ContactorDbContext db, int boardId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var relays = await db.Relays.AsNoTracking().Where(r => r.BoardId == boardId).ToListAsync(cancellationToken);
        var inputs = await db.Inputs.AsNoTracking().Where(i => i.BoardId == boardId).ToListAsync(cancellationToken);
        var analogInputs = await db.AnalogInputs.AsNoTracking().Where(i => i.BoardId == boardId).ToListAsync(cancellationToken);
        var groups = await db.RelayGroups.AsNoTracking()
            .Where(g => g.BoardId == boardId)
            .Include(g => g.Steps).ThenInclude(s => s.Members)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);
        var relayIds = relays.Select(r => r.Id).ToList();
        var groupIds = groups.Select(g => g.Id).ToList();
        var inputIds = inputs.Select(i => i.Id).ToList();
        var schedules = await db.Schedules.AsNoTracking()
            .Where(s => (s.RelayId != null && relayIds.Contains(s.RelayId.Value)) || (s.GroupId != null && groupIds.Contains(s.GroupId.Value)))
            .ToListAsync(cancellationToken);
        var actions = await db.InputActions.AsNoTracking()
            .Where(a => inputIds.Contains(a.InputId)
                || (a.RelayId != null && relayIds.Contains(a.RelayId.Value))
                || (a.GroupId != null && groupIds.Contains(a.GroupId.Value)))
            .ToListAsync(cancellationToken);
        return new ReplaceOldBoard(relays, inputs, analogInputs, groups, schedules, actions);
    }

    /// <summary>
    /// "Replace the board": replaces the board on this row with the new board made for it, the one the review showed
    /// (<paramref name="newBoardId"/>, a <paramref name="newModelId"/>), keeping what <paramref name="choices"/> keeps
    /// where <paramref name="mapping"/> puts it, as the review showed it (<paramref name="fingerprint"/>,
    /// <see cref="BoardReplacePlan.Fingerprint"/>), as <paramref name="userEmail"/> pressed it. See the class for the order
    /// and what happens on each failure.
    /// </summary>
    public async Task<BoardReplaceResult> ReplaceAsync(
        int boardId,
        int newBoardId,
        string newModelId,
        ReplaceChoices choices,
        ReplaceMapping mapping,
        string fingerprint,
        string userEmail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(newModelId);
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);

        // The guide's gate first, then the removals': the order a start and a cancel take them in, so none waits for the
        // other. A hold for the old address can't land between the replace's steps then.
        var reviewed = new ReviewedBoard(newBoardId, newModelId);
        var (result, keptGroups, name) = await _replacements.OneAtATimeAsync(
            () => _removal.OneAtATimeAsync(
                () => ReplaceUnderGateAsync(boardId, reviewed, choices, mapping, fingerprint, userEmail, cancellationToken),
                cancellationToken),
            cancellationToken);
        if (result.Status != BoardReplaceStatus.Replaced || result.Message is not null)
        {
            return result;
        }

        // Outside the gate: a removal or another replace needn't wait for the new board's first answer.
        return await MakeGroupsSafeAsync(boardId, keptGroups, name, userEmail);
    }

    private async Task<(BoardReplaceResult Result, IReadOnlyList<int> KeptGroups, string Name)> ReplaceUnderGateAsync(
        int boardId,
        ReviewedBoard reviewed,
        ReplaceChoices choices,
        ReplaceMapping mapping,
        string fingerprint,
        string userEmail,
        CancellationToken cancellationToken)
    {
        Board? row;
        BoardReplacePlan plan;
        var candidate = _replacements.Find(boardId);
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            row = await db.Boards.AsNoTracking().SingleOrDefaultAsync(b => b.Id == boardId, cancellationToken);
            if (row is null)
            {
                return (NotReplaced(_removal.AlreadyRemoved), [], "");
            }

            if (candidate is null || _registry.Find(candidate.Board.BoardId) is null)
            {
                return (NotReplaced(_texts["Boards.Replace.NoNewBoard"]), [], row.Name);
            }

            // Another new board than the review showed (the guide was started again meanwhile): its plan may match by
            // its counts alone, so the review isn't this one's.
            if (candidate.Board.BoardId != reviewed.BoardId || candidate.Model.Id != reviewed.ModelId)
            {
                return (Changed(row.Name), [], row.Name);
            }

            // The address step goes on only at "Board online" (decision 4 of 2026-11-15): the app has to see the new
            // board's relays, and it takes the new board's address.
            var host = await db.Boards.Where(b => b.Id == candidate.Board.BoardId).Select(b => b.Host).SingleOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(host) || !candidate.Board.State.IsConnected)
            {
                return (NotReplaced(_texts["Boards.Replace.NewBoardOffline", row.Name]), [], row.Name);
            }

            plan = await MakePlanAsync(db, boardId, NewBoardOf(candidate.Board), choices, mapping, cancellationToken);
        }

        if (!plan.IsAllowed || plan.Fingerprint != fingerprint)
        {
            return (Changed(row.Name), [], row.Name);
        }

        // A board without contact at the press is replaced as it is; one that answers now must be stopped first.
        var live = _registry.Find(boardId);
        var turnOffFirst = live?.State.IsConnected == true;

        try
        {
            await _backup.RunAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogBackupFailed(ex, boardId);
            return (NotReplaced(_texts["Boards.Replace.BackupFailed", row.Name]), [], row.Name);
        }

        // Closed to every new ON from here, its relays off when it answers.
        var error = await _shutdown.StopAsync(live, row.Name, turnOffFirst, userEmail, BoardChange.Replace, cancellationToken);
        if (error is not null)
        {
            return (NotReplaced(error), [], row.Name);
        }

        var candidateId = candidate.Board.BoardId;
        var heldBefore = live?.IsHeld == true;
        var switched = false;
        try
        {
            // As it answers now: the transaction checks the plan with it once more.
            var newBoard = NewBoardOf(candidate.Board);

            // Nothing reaches the old board from here: it stays closed and shows no contact. The new board's connection
            // ends too, so a board that takes one client is free for the switch.
            if (live is not null)
            {
                await live.HoldAsync();
            }

            await candidate.Board.HoldAsync();
            if (!await MoveAsync(row, candidate, newBoard, choices, mapping, fingerprint, userEmail, cancellationToken))
            {
                // The old board's relays were turned off for it already, and stay off: the review says what changed.
                return turnOffFirst
                    ? (new BoardReplaceResult(BoardReplaceStatus.SomethingChanged, _texts["Boards.Replace.ChangedWhileStopping", row.Name]), [], row.Name)
                    : (Changed(row.Name), [], row.Name);
            }

            switched = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Rolled back: nothing changed but what the stop did, the old board's relays off when it turned them off.
            LogFailed(ex, boardId);
            return (NotReplaced(_texts[turnOffFirst ? "Boards.Replace.FailedRelaysOff" : "Boards.Replace.Failed", row.Name]), [], row.Name);
        }
        finally
        {
            if (!switched)
            {
                // Nothing changed: both boards run as before.
                candidate.Board.Release();
                if (!heldBefore)
                {
                    live?.Release();
                }

                live?.Reopen();
            }
        }

        // Committed: the new board's rows are the board's now, and it goes as a board of its own.
        _replacements.Done(boardId);
        await TakeOutAsync(candidateId);
        LogReplaced(boardId, row.Type, candidate.Model.Id);
        string name;
        await using (var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            name = await db.Boards.Where(b => b.Id == boardId).Select(b => b.Name).SingleAsync(CancellationToken.None);
        }

        try
        {
            if (candidate.Build is { } build)
            {
                await _registry.SwitchModelAsync(boardId, build, CancellationToken.None);
            }
            else
            {
                await _registry.SwitchModelAsync(boardId, candidate.Model, CancellationToken.None);
            }
        }
#pragma warning disable CA1031 // The replace is saved; the board stays held, so nothing is sent, until a restart builds it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogNotSwitched(ex, boardId);
            _changes.Notify();
            return (new BoardReplaceResult(BoardReplaceStatus.Replaced, _texts["Boards.Replace.NotStarted", name]), [], name);
        }

        // A new board: nothing refused on the old one goes to it.
        _registry.Find(boardId)?.Reopen(retryRefused: false);
        await _ownRules.ReloadAsync(boardId, CancellationToken.None);
        _changes.Notify();
        return (new BoardReplaceResult(BoardReplaceStatus.Replaced, null), [.. plan.Groups.Select(g => g.GroupId)], name);
    }

    // The groups kept: their relays are set to Off after a power cut once the new board answers, as "Create group" sets
    // them, a person's press. Without an answer within AnswerWait nothing is sent or queued.
    private async Task<BoardReplaceResult> MakeGroupsSafeAsync(int boardId, IReadOnlyList<int> groupIds, string name, string userEmail)
    {
        if (groupIds.Count == 0 || _registry.Find(boardId) is not { } live || live.Capabilities.PowerOn is null)
        {
            return new BoardReplaceResult(BoardReplaceStatus.Replaced, null);
        }

        string? first = null;
        if (await AnswersAsync(live))
        {
            foreach (var groupId in groupIds)
            {
                var message = await _powerOn.MakeGroupSafeAsync(groupId, userEmail, relayIds: null, onSave: true, CancellationToken.None);
                first ??= message;
            }
        }
        else
        {
            first = _texts["Groups.PowerOn.NoContact"];
        }

        if (first is null)
        {
            return new BoardReplaceResult(BoardReplaceStatus.Replaced, null);
        }

        LogPowerOnNotSet(boardId);
        return new BoardReplaceResult(BoardReplaceStatus.Replaced, _texts["Boards.Replace.PowerOn", name]);
    }

    // Whether the board answers within AnswerWait, on the app's clock.
    private async Task<bool> AnswersAsync(LiveBoard live)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, BoardState state)
        {
            if (state.IsConnected)
            {
                answered.TrySetResult();
            }
        }

        live.StateChanged += OnChanged;
        try
        {
            if (live.State.IsConnected)
            {
                return true;
            }

            using var wait = new CancellationTokenSource();
            var delay = Task.Delay(AnswerWait, _time, wait.Token);
            var done = await Task.WhenAny(answered.Task, delay);
            await wait.CancelAsync();
            return done == answered.Task || live.State.IsConnected;
        }
        finally
        {
            live.StateChanged -= OnChanged;
        }
    }

    // The new board's live board goes; its rows are gone already, so its id is forgotten too.
    private async Task TakeOutAsync(int candidateId)
    {
        try
        {
            await _registry.RemoveAsync(candidateId, CancellationToken.None);
            await _registry.ForgetRemovedAsync(candidateId, CancellationToken.None);
        }
#pragma warning disable CA1031 // The replace is saved; the new board stays held, with no rows, until the app restarts.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogNotTakenOut(ex, candidateId);
        }
    }

    private async Task<BoardReplacePlan> MakePlanAsync(
        ContactorDbContext db,
        int boardId,
        ReplaceNewBoard newBoard,
        ReplaceChoices choices,
        ReplaceMapping mapping,
        CancellationToken cancellationToken)
    {
        var old = await ReadOldAsync(db, boardId, cancellationToken);
        var location = old.Schedules.Any(ScheduleCalendar.FollowsTheSun) ? await LocationHandler.ReadAsync(db, cancellationToken) : null;
        return BoardReplacePlan.Make(old, newBoard, choices, mapping, _clock.UtcNow, _clock.Zone, location);
    }

    // The one transaction. False, with nothing changed, when the plan made again isn't the one the review showed.
    private async Task<bool> MoveAsync(
        Board before,
        ReplaceCandidate candidate,
        ReplaceNewBoard newBoard,
        ReplaceChoices choices,
        ReplaceMapping mapping,
        string fingerprint,
        string userEmail,
        CancellationToken cancellationToken)
    {
        var boardId = before.Id;
        var candidateId = candidate.Board.BoardId;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Made again under the transaction, which holds the database: nothing changes it between this and the commit.
        var plan = await MakePlanAsync(db, boardId, newBoard, choices, mapping, cancellationToken);
        var newRow = await db.Boards.AsNoTracking().SingleAsync(b => b.Id == candidateId, cancellationToken);
        if (!plan.IsAllowed || plan.Fingerprint != fingerprint || string.IsNullOrWhiteSpace(newRow.Host))
        {
            return false;
        }

        await KeepNamesInEventsAsync(db, plan, cancellationToken);
        await DeleteWhatGoesAsync(db, plan, cancellationToken);

        // The new board's own rows go; its events follow its relays and inputs by channel (below).
        var candidateRelays = await db.Relays.Where(r => r.BoardId == candidateId).ToDictionaryAsync(r => r.Id, r => r.Channel, cancellationToken);
        var candidateInputs = await db.Inputs.Where(i => i.BoardId == candidateId).ToDictionaryAsync(i => i.Id, i => i.Channel, cancellationToken);
        await BoardRemoval.DeleteChannelsAsync(db, candidateId, cancellationToken);

        await MoveChannelsAsync(db, plan, boardId, candidateId, cancellationToken);
        await PruneGroupsAsync(db, plan, cancellationToken);
        await EndRunsAsync(db, plan, cancellationToken);
        await SeedFreshAsync(db, plan, boardId, cancellationToken);

        // The board's own rules are the new board's now, with what people kept of them; those of a relay now in a group
        // that may not be kept there warn again (as when a relay joins a group).
        await db.BoardOwnRules.Where(r => r.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
        await db.BoardOwnRules.Where(r => r.BoardId == candidateId).ExecuteUpdateAsync(r => r.SetProperty(x => x.BoardId, boardId), cancellationToken);
        await OwnRulesService.ForgetKeepsInGroupsAsync(db, boardId, cancellationToken);

        await MoveCandidateEventsAsync(db, boardId, candidateId, candidateRelays, candidateInputs, cancellationToken);
        await db.BoardRuntimes.Where(r => r.BoardId == candidateId).ExecuteDeleteAsync(cancellationToken);
        await db.Boards.Where(b => b.Id == candidateId).ExecuteDeleteAsync(cancellationToken);

        // The row: the new model, address and login; its name, place and id stay. A name that is still the old model's
        // default says the wrong model from now on: it becomes the new model's, made unique.
        var board = await db.Boards.SingleAsync(b => b.Id == boardId, cancellationToken);
        var oldModel = BoardCatalogue.Find(before.Type)?.Model;
        var name = board.Name;
        if (oldModel is not null && oldModel.Id != candidate.Model.Id && IsDefaultName(board.Name, oldModel.Name))
        {
            var taken = await db.Boards.Where(b => b.Id != boardId).Select(b => b.Name).ToListAsync(cancellationToken);
            board.Name = BoardRegistry.UniqueName(candidate.Model, taken);
        }

        board.Type = candidate.Model.Id;
        board.Host = newRow.Host;
        board.Port = newRow.Port;
        board.Username = newRow.Username;
        board.Password = newRow.Password;
        board.IsUnfinished = false;

        // "Ted replaced relay board Workshop (Velleman VM201 → Velleman VM204)": never an address or a login.
        db.EventLog.Add(new EventLogEntry
        {
            TimestampUtc = _clock.UtcNow,
            BoardId = boardId,
            Actor = userEmail,
            Action = EventActions.BoardReplaced,
            Details = JsonSerializer.Serialize(new { name, from = oldModel?.Name ?? "", to = candidate.Model.Name }),
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // The events of the relays and inputs that go keep their names: what switched them, too, for an input.
    private static async Task KeepNamesInEventsAsync(ContactorDbContext db, BoardReplacePlan plan, CancellationToken cancellationToken)
    {
        var relays = await db.Relays.AsNoTracking().Where(r => plan.LeftOutRelayIds.Contains(r.Id)).Select(r => new { r.Id, r.Name }).ToListAsync(cancellationToken);
        foreach (var relay in relays)
        {
            await db.EventLog.Where(e => e.RelayId == relay.Id).ExecuteUpdateAsync(e => e.SetProperty(x => x.RelayName, relay.Name), cancellationToken);
        }

        var inputs = await db.Inputs.AsNoTracking().Where(i => plan.LeftOutInputIds.Contains(i.Id)).Select(i => new { i.Id, i.Name }).ToListAsync(cancellationToken);
        foreach (var input in inputs)
        {
            var actor = EventActors.ForInput(input.Id);
            await db.EventLog.Where(e => e.InputId == input.Id || e.Actor == actor).ExecuteUpdateAsync(e => e.SetProperty(x => x.InputName, input.Name), cancellationToken);
        }
    }

    // What goes, children before what they point to (the Restrict keys to a relay and an input): input actions,
    // schedules, the groups that go with their runtimes, members and steps, the left-out relays' members, the empty
    // steps, then the relays with their runtimes, the inputs and the analog inputs. Besides the plan's lists, whatever
    // still points to what goes, from any board, as a removal deletes it.
    private static async Task DeleteWhatGoesAsync(ContactorDbContext db, BoardReplacePlan plan, CancellationToken cancellationToken)
    {
        var relays = plan.LeftOutRelayIds.ToList();
        var inputs = plan.LeftOutInputIds.ToList();
        var groups = plan.DeletedGroupIds.ToList();
        var actions = plan.DeletedInputActionIds.ToList();
        var schedules = plan.DeletedScheduleIds.ToList();
        var steps = plan.Groups.SelectMany(g => g.RemovedStepIds).ToList();
        await db.InputActions.Where(a => actions.Contains(a.Id)
                || inputs.Contains(a.InputId)
                || (a.RelayId != null && relays.Contains(a.RelayId.Value))
                || (a.GroupId != null && groups.Contains(a.GroupId.Value)))
            .ExecuteDeleteAsync(cancellationToken);
        await db.Schedules.Where(s => schedules.Contains(s.Id)
                || (s.RelayId != null && relays.Contains(s.RelayId.Value))
                || (s.GroupId != null && groups.Contains(s.GroupId.Value)))
            .ExecuteDeleteAsync(cancellationToken);
        await db.GroupRuntimes.Where(r => groups.Contains(r.GroupId)).ExecuteDeleteAsync(cancellationToken);
        await db.RelayGroupMembers.Where(m => groups.Contains(m.GroupId) || relays.Contains(m.RelayId)).ExecuteDeleteAsync(cancellationToken);
        await db.RelayGroupSteps.Where(s => groups.Contains(s.GroupId) || steps.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
        await db.RelayGroups.Where(g => groups.Contains(g.Id)).ExecuteDeleteAsync(cancellationToken);
        await db.RelayRuntimes.Where(r => relays.Contains(r.RelayId)).ExecuteDeleteAsync(cancellationToken);
        await db.Relays.Where(r => relays.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken);
        await db.Inputs.Where(i => inputs.Contains(i.Id)).ExecuteDeleteAsync(cancellationToken);
        var analogInputs = plan.LeftOutAnalogInputIds.ToList();
        await db.AnalogInputs.Where(i => analogInputs.Contains(i.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    // The kept relays, inputs and analog inputs to their new channels, with the kept settings. A board's channels are
    // unique, and a row is checked as it is written, so two that swap channels would meet: each first moves to the new
    // board's row (whose own rows are gone by now) on its new channel, which no other takes, then all come back.
    private static async Task MoveChannelsAsync(ContactorDbContext db, BoardReplacePlan plan, int boardId, int candidateId, CancellationToken cancellationToken)
    {
        foreach (var relay in plan.Relays)
        {
            await db.Relays.Where(r => r.Id == relay.RelayId).ExecuteUpdateAsync(
                r => r.SetProperty(x => x.BoardId, candidateId)
                    .SetProperty(x => x.Channel, relay.Channel)
                    .SetProperty(x => x.Name, relay.Name)
                    .SetProperty(x => x.IsActive, relay.IsActive)
                    .SetProperty(x => x.SortOrder, relay.SortOrder)
                    .SetProperty(x => x.MaxOnMinutes, relay.MaxOnMinutes),
                cancellationToken);
        }

        foreach (var input in plan.Inputs)
        {
            await db.Inputs.Where(i => i.Id == input.InputId).ExecuteUpdateAsync(
                i => i.SetProperty(x => x.BoardId, candidateId)
                    .SetProperty(x => x.Channel, input.Channel)
                    .SetProperty(x => x.Name, input.Name)
                    .SetProperty(x => x.IsActive, input.IsActive)
                    .SetProperty(x => x.NotifyOnOpen, input.NotifyOnOpen)
                    .SetProperty(x => x.NotifyOnClose, input.NotifyOnClose),
                cancellationToken);
        }

        foreach (var analog in plan.AnalogInputs)
        {
            await db.AnalogInputs.Where(i => i.Id == analog.AnalogInputId).ExecuteUpdateAsync(
                i => i.SetProperty(x => x.BoardId, candidateId)
                    .SetProperty(x => x.Channel, analog.Channel)
                    .SetProperty(x => x.Name, analog.Name)
                    .SetProperty(x => x.IsActive, analog.IsActive)
                    .SetProperty(x => x.Unit, analog.Unit)
                    .SetProperty(x => x.UnitText, analog.UnitText)
                    .SetProperty(x => x.Volts1, analog.Scale == null ? null : analog.Scale.Volts1)
                    .SetProperty(x => x.Value1, analog.Scale == null ? null : analog.Scale.Value1)
                    .SetProperty(x => x.Volts2, analog.Scale == null ? null : analog.Scale.Volts2)
                    .SetProperty(x => x.Value2, analog.Scale == null ? null : analog.Scale.Value2),
                cancellationToken);
        }

        await db.Relays.Where(r => r.BoardId == candidateId).ExecuteUpdateAsync(r => r.SetProperty(x => x.BoardId, boardId), cancellationToken);
        await db.Inputs.Where(i => i.BoardId == candidateId).ExecuteUpdateAsync(i => i.SetProperty(x => x.BoardId, boardId), cancellationToken);
        await db.AnalogInputs.Where(i => i.BoardId == candidateId).ExecuteUpdateAsync(i => i.SetProperty(x => x.BoardId, boardId), cancellationToken);
    }

    // The kept groups' auto-off, and their steps and members renumbered from 1 in their order. Each row is written on its
    // own, in order: a new place is never above the old one, so it is free by then (places are unique per group and step).
    private static async Task PruneGroupsAsync(ContactorDbContext db, BoardReplacePlan plan, CancellationToken cancellationToken)
    {
        foreach (var group in plan.Groups)
        {
            await db.RelayGroups.Where(g => g.Id == group.GroupId).ExecuteUpdateAsync(g => g.SetProperty(x => x.MaxOnMinutes, group.MaxOnMinutes), cancellationToken);
            foreach (var step in group.Steps.OrderBy(s => s.Position))
            {
                await db.RelayGroupSteps.Where(s => s.Id == step.StepId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, step.Position), cancellationToken);
                for (var i = 0; i < step.RelayIds.Count; i++)
                {
                    var relayId = step.RelayIds[i];
                    var order = i + 1;
                    await db.RelayGroupMembers.Where(m => m.RelayId == relayId).ExecuteUpdateAsync(m => m.SetProperty(x => x.Order, order), cancellationToken);
                }
            }
        }
    }

    // Every kept relay's and group's run ends: they were the old board's relays, which are off now or unknown. What the new
    // board shows on at its first answer is outside the app, with its own auto-off, as for any relay.
    private static async Task EndRunsAsync(ContactorDbContext db, BoardReplacePlan plan, CancellationToken cancellationToken)
    {
        foreach (var relay in plan.Relays)
        {
            await RelayRuns.ClearAsync(db, relay.RelayId, cancellationToken);
        }

        await RelayRuns.SaveAsync(db, cancellationToken);
        var groupIds = plan.Groups.Select(g => g.GroupId).ToList();
        foreach (var runtime in await db.GroupRuntimes.Where(r => groupIds.Contains(r.GroupId)).ToListAsync(cancellationToken))
        {
            runtime.Phase = GroupPhases.Idle;
            runtime.TargetLevel = 0;
            runtime.NextStepAtUtc = null;
            runtime.PendingStep = null;
            runtime.PendingRelayId = null;
            runtime.PendingOn = false;
            runtime.PendingSinceUtc = null;
            runtime.StopRelayIds = [];
            runtime.OnSinceUtc = null;
            runtime.AutoOffAtUtc = null;
            runtime.TurnedOnBy = null;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // The new board's channels no kept row took, as seeding makes them (PersistenceServiceCollectionExtensions).
    private static async Task SeedFreshAsync(ContactorDbContext db, BoardReplacePlan plan, int boardId, CancellationToken cancellationToken)
    {
        List<Relay> relays = [];
        foreach (var channel in plan.FreshRelayChannels)
        {
            var relay = new Relay
            {
                BoardId = boardId,
                Channel = channel,
                Name = Relay.DefaultName(channel),
                IsActive = true,
                MaxOnMinutes = Relay.DefaultMaxOnMinutes,
                SortOrder = channel,
            };
            relays.Add(relay);
            db.Relays.Add(relay);
        }

        foreach (var channel in plan.FreshInputChannels)
        {
            db.Inputs.Add(new Input { BoardId = boardId, Channel = channel, Name = Input.DefaultName(channel) });
        }

        foreach (var channel in plan.FreshAnalogInputChannels)
        {
            db.AnalogInputs.Add(new AnalogInput { BoardId = boardId, Channel = channel, Name = AnalogInput.DefaultName(channel) });
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var relay in relays)
        {
            db.RelayRuntimes.Add(new RelayRuntime { RelayId = relay.Id });
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // The new board's events (its address set, its own rules found, turned off or kept) are the board's now, each on the
    // relay or input that is on its channel now.
    private static async Task MoveCandidateEventsAsync(
        ContactorDbContext db,
        int boardId,
        int candidateId,
        Dictionary<int, int> candidateRelays,
        Dictionary<int, int> candidateInputs,
        CancellationToken cancellationToken)
    {
        var relays = await db.Relays.Where(r => r.BoardId == boardId).ToDictionaryAsync(r => r.Channel, r => r.Id, cancellationToken);
        var inputs = await db.Inputs.Where(i => i.BoardId == boardId).ToDictionaryAsync(i => i.Channel, i => i.Id, cancellationToken);
        foreach (var (oldId, channel) in candidateRelays)
        {
            int? now = relays.TryGetValue(channel, out var id) ? id : null;
            await db.EventLog.Where(e => e.BoardId == candidateId && e.RelayId == oldId).ExecuteUpdateAsync(e => e.SetProperty(x => x.RelayId, now), cancellationToken);
        }

        foreach (var (oldId, channel) in candidateInputs)
        {
            int? now = inputs.TryGetValue(channel, out var id) ? id : null;
            var actor = EventActors.ForInput(oldId);
            await db.EventLog.Where(e => e.BoardId == candidateId && e.InputId == oldId).ExecuteUpdateAsync(e => e.SetProperty(x => x.InputId, now), cancellationToken);
            if (now is { } nowId)
            {
                var nowActor = EventActors.ForInput(nowId);
                await db.EventLog.Where(e => e.BoardId == candidateId && e.Actor == actor).ExecuteUpdateAsync(e => e.SetProperty(x => x.Actor, nowActor), cancellationToken);
            }
        }

        await db.EventLog.Where(e => e.BoardId == candidateId).ExecuteUpdateAsync(e => e.SetProperty(x => x.BoardId, boardId), cancellationToken);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is still the name a board of a model named <paramref name="modelName"/> gets
    /// (<see cref="BoardRegistry.UniqueName(string, IReadOnlyCollection{string})"/>): the model's name, or with a number
    /// after it ("Velleman VM201 2"), case aside.
    /// </summary>
    public static bool IsDefaultName(string name, string modelName)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(modelName);
        var stem = Board.DefaultName(modelName);
        if (string.Equals(name, stem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var space = name.LastIndexOf(' ');
        if (space < 0 || !int.TryParse(name.AsSpan(space + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 2)
        {
            return false;
        }

        var suffix = name[space..];
        var expected = (stem.Length + suffix.Length <= Board.NameMaxLength ? stem : stem[..(Board.NameMaxLength - suffix.Length)].TrimEnd()) + suffix;
        return string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
    }

    private BoardReplaceResult Changed(string name)
    {
        return new BoardReplaceResult(BoardReplaceStatus.SomethingChanged, _texts["Boards.Replace.Changed", name]);
    }

    // The new board the review was made with: the guide's board, of the model it chose.
    private sealed record ReviewedBoard(int BoardId, string ModelId);

    private static BoardReplaceResult NotReplaced(string message)
    {
        return new BoardReplaceResult(BoardReplaceStatus.NotReplaced, message);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Relay board {BoardId} wasn't replaced: the backup before it failed")]
    private partial void LogBackupFailed(Exception exception, int boardId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Relay board {BoardId} wasn't replaced: saving the replace failed, and nothing changed")]
    private partial void LogFailed(Exception exception, int boardId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} replaced: a {From} before, a {To} now")]
    private partial void LogReplaced(int boardId, string from, string to);

    [LoggerMessage(Level = LogLevel.Error, Message = "Relay board {BoardId} was replaced, but its new model couldn't be started; it stays without contact until the app restarts")]
    private partial void LogNotSwitched(Exception exception, int boardId);

    [LoggerMessage(Level = LogLevel.Error, Message = "New board {CandidateId} couldn't be taken out after the replace; it stays held until the app restarts")]
    private partial void LogNotTakenOut(Exception exception, int candidateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relay board {BoardId} was replaced, but its groups' state after a power cut couldn't be set")]
    private partial void LogPowerOnNotSet(int boardId);
}
