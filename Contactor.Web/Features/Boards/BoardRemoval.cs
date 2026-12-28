using System.Text.Json;
using Contactor.Boards;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Contactor.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Boards;

/// <summary>What removing a board deletes, for the question the board's page asks first.</summary>
/// <param name="BoardId">The board's row.</param>
/// <param name="Name">What people call it.</param>
/// <param name="Relays">Its relays.</param>
/// <param name="Groups">Its groups.</param>
/// <param name="Schedules">The schedules of its relays and groups.</param>
/// <param name="InputActions">The input actions that touch its relays, groups or inputs.</param>
/// <param name="HasContact">Whether the board answers now, so its relays can be turned off first.</param>
public sealed record BoardRemovalPreview(int BoardId, string Name, int Relays, int Groups, int Schedules, int InputActions, bool HasContact);

/// <summary>
/// A relay of a group that removing its board can't turn off: the interlock keeps it on while a relay below it, which the
/// board controls by itself, is on (<see cref="GroupPlanner.HeldOn"/>).
/// </summary>
/// <param name="Channel">The relay kept on, by its channel.</param>
/// <param name="Name">Its name.</param>
/// <param name="ByChannel">The relay the board controls by itself that keeps it on.</param>
/// <param name="ByName">That relay's name.</param>
public sealed record KeptOnRelay(int Channel, string Name, int ByChannel, string ByName);

/// <summary>
/// Takes a board out of the app, on its page in Settings, one removal at a time. From the person's confirm the board is
/// stopped (<see cref="BoardShutdown"/>): closed to every new ON (<see cref="LiveBoard.CloseAsync"/>), so no tap, schedule,
/// input action or group step can turn a relay on. A board that answers then has its relays turned off: "All off" for that
/// board (<see cref="RelayControl.TurnAllOffAsync"/>), its groups stopping in their order with their run-on times. Once the
/// board shows every relay off, within <see cref="OffWait"/>, its live board is stopped and let go
/// (<see cref="BoardRegistry.RemoveAsync"/>) and everything about it is deleted in one transaction, its events included.
/// The same transaction logs who removed it, with no board, so that event stays: its name and model are saved in it.
/// A group still running on stops it: nothing is removed, the board is opened again, and the person is told when the
/// run-on ends. A board without contact is removed as it is: whatever is on stays on. The board itself isn't changed.
/// The last board can be removed too: the app then has none until one is added (<see cref="BoardRegistry.AddBoardAsync(BoardModel, string?, CancellationToken)"/>).
/// </summary>
public sealed partial class BoardRemoval : IDisposable
{
    /// <summary>How long the board has to show every relay off before removing it is given up (<see cref="BoardShutdown.OffWait"/>).</summary>
    public static readonly TimeSpan OffWait = BoardShutdown.OffWait;

    /// <summary>
    /// How much longer it waits when every relay shows off and only the board's report since the last command is missing
    /// (<see cref="BoardShutdown.ReportWait"/>).
    /// </summary>
    public static readonly TimeSpan ReportWait = BoardShutdown.ReportWait;

    /// <summary>How often the board's relays are looked at meanwhile (<see cref="BoardShutdown.OffCheck"/>).</summary>
    public static readonly TimeSpan OffCheck = BoardShutdown.OffCheck;

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly BoardRegistry _registry;
    private readonly BoardShutdown _shutdown;
    private readonly RelayChanges _changes;
    private readonly LocalClock _clock;
    private readonly ILogger<BoardRemoval> _logger;
    private readonly IStringLocalizer<Texts> _texts;

    // One removal or replace at a time (BoardReplacement takes it too): a failed one's restore can't meet another's.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BoardRemoval(
        IDbContextFactory<ContactorDbContext> dbFactory,
        BoardRegistry registry,
        RelayControl control,
        GroupSequencer groups,
        RelayChanges changes,
        LocalClock clock,
        TimeProvider time,
        ILogger<BoardRemoval> logger,
        IStringLocalizer<Texts> texts)
    {
        _texts = texts;
        _dbFactory = dbFactory;
        _registry = registry;
        // Its own, not from DI, on the TimeProvider and LocalClock given here: a test passes its own through
        // ActivatorUtilities, and a registered one would wait on the system time.
        _shutdown = new BoardShutdown(dbFactory, control, groups, clock, time, texts);
        _changes = changes;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="work"/> while no board is being removed or replaced: a replace (<see cref="BoardReplacement"/>)
    /// shares this gate, so a removal and a replace of the same board, or two replaces, never overlap. Never call a
    /// removal from <paramref name="work"/>: it would wait for itself.
    /// </summary>
    internal async Task<T> OneAtATimeAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>What removing says when someone else removed the board first.</summary>
    public string AlreadyRemoved => _texts["Boards.Remove.AlreadyRemoved"];

    public void Dispose()
    {
        _gate.Dispose();
    }

    /// <summary>What removing the board would delete, or null when there is no such board.</summary>
    public async Task<BoardRemovalPreview?> PreviewAsync(int boardId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var name = await db.Boards.Where(b => b.Id == boardId).Select(b => b.Name).SingleOrDefaultAsync(cancellationToken);
        if (name is null)
        {
            return null;
        }

        var of = new Of(db, boardId);
        return new BoardRemovalPreview(
            boardId,
            name,
            await of.Relays.CountAsync(cancellationToken),
            await of.Groups.CountAsync(cancellationToken),
            await of.Schedules.CountAsync(cancellationToken),
            await of.InputActions.CountAsync(cancellationToken),
            _registry.Find(boardId)?.State.IsConnected == true);
    }

    /// <summary>
    /// The relays of the board's groups that its removal can't turn off now (<see cref="KeptOnRelay"/>), in channel
    /// order; none for a board the app doesn't run.
    /// </summary>
    public async Task<IReadOnlyList<KeptOnRelay>> KeptOnAsync(int boardId, CancellationToken cancellationToken)
    {
        if (_registry.Find(boardId) is not { } live)
        {
            return [];
        }

        return await _shutdown.KeptOnAsync(live, cancellationToken);
    }

    /// <summary>
    /// Removes the board. <paramref name="turnOffFirst"/> is what the person was told: true when its relays would be
    /// turned off first, so a board that has lost contact since isn't removed then. A board that answers always has its
    /// relays turned off first. Returns null when removed, otherwise the message to show; nothing is removed then, and
    /// the board works as before.
    /// </summary>
    public Task<string?> RemoveAsync(int boardId, bool turnOffFirst, string userEmail, CancellationToken cancellationToken)
    {
        return RemoveAsync(boardId, turnOffFirst, userEmail, logged: true, cancellationToken);
    }

    /// <summary>
    /// Takes out a board "Add a board" made, on its "Cancel": as <see cref="RemoveAsync(int, bool, string, CancellationToken)"/>
    /// without asking first, and without logging a removal, since the board was never added.
    /// </summary>
    public Task<string?> CancelAddingAsync(int boardId, string userEmail, CancellationToken cancellationToken)
    {
        return RemoveAsync(boardId, turnOffFirst: false, userEmail, logged: false, cancellationToken);
    }

    private async Task<string?> RemoveAsync(int boardId, bool turnOffFirst, string userEmail, bool logged, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string? name;
            await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
            {
                name = await db.Boards.Where(b => b.Id == boardId).Select(b => b.Name).SingleOrDefaultAsync(cancellationToken);
            }

            if (name is null)
            {
                return AlreadyRemoved;
            }

            var live = _registry.Find(boardId);
            var removed = false;
            try
            {
                // Closed to every new ON from here on, its relays off when it answers.
                var error = await _shutdown.StopAsync(live, name, turnOffFirst, userEmail, BoardChange.Remove, cancellationToken);
                if (error is not null)
                {
                    return error;
                }

                // Nothing acts on the board from here on: its watches end, then its connection.
                await _registry.RemoveAsync(boardId, cancellationToken);
                removed = true;
                try
                {
                    await DeleteAsync(_dbFactory, boardId, logged ? new RemovedBy(userEmail, _clock.UtcNow) : null, cancellationToken);
                }
                catch
                {
                    // Nothing was deleted: the board runs again, in its place.
                    try
                    {
                        await _registry.RestoreAsync(boardId, CancellationToken.None);
                    }
#pragma warning disable CA1031 // The failure to delete is the one thrown; this one is logged.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        LogNotRestored(ex, boardId);
                    }

                    throw;
                }

                await _registry.ForgetRemovedAsync(boardId, CancellationToken.None);
            }
            finally
            {
                if (!removed)
                {
                    live?.Reopen();
                }
            }

            LogRemoved(boardId);
            _changes.Notify();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Who removed the board, and when: what its removal event says.
    internal sealed record RemovedBy(string UserEmail, DateTime AtUtc);

    // Everything about the board, in one transaction, children before what they point to: the foreign keys from an
    // input action, a group member and a relay's runtime and schedules to a relay are Restrict, so nothing is left to a
    // cascade. Also what takes a board that couldn't be added all the way back out (BoardRegistry.AddBoardAsync), which
    // logs nothing, as "Cancel" on "Add a board" does. A removal's own event (removedBy) is saved in the same
    // transaction, with the board's name and model as they are then: the deletes and the event go together or not at all.
    internal static async Task DeleteAsync(IDbContextFactory<ContactorDbContext> dbFactory, int boardId, RemovedBy? removedBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var board = removedBy is null
            ? null
            : await db.Boards.AsNoTracking().Where(b => b.Id == boardId).Select(b => new { b.Name, b.Type }).SingleOrDefaultAsync(cancellationToken);
        await DeleteChannelsAsync(db, boardId, cancellationToken);
        await db.BoardOwnRules.Where(r => r.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
        await db.EventLog.Where(e => e.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
        await db.BoardRuntimes.Where(r => r.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
        await KeepNextBoardsAddressAsync(db, boardId, cancellationToken);
        await db.Boards.Where(b => b.Id == boardId).ExecuteDeleteAsync(cancellationToken);
        if (removedBy is not null && board is not null)
        {
            // "John removed relay board Garage (Velleman VM204)": with no board, so it outlives the board's own events.
            var name = board.Name;
            var model = BoardCatalogue.Find(board.Type)?.Model.Name;
            db.EventLog.Add(new EventLogEntry
            {
                TimestampUtc = removedBy.AtUtc,
                Actor = removedBy.UserEmail,
                Action = EventActions.BoardRemoved,
                Details = model is null ? JsonSerializer.Serialize(new { name }) : JsonSerializer.Serialize(new { name, model }),
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // The board's relays, inputs and analog inputs, with everything that points to them, children first: the input
    // actions that touch its relays, groups or inputs (from any board), the schedules of its relays and groups, its groups
    // with their runtimes and members, and its relays' runtimes. Not its own rules, events, runtime or row. On the caller's
    // transaction; also what a board replace deletes of the board it made for the new one (BoardReplacement).
    internal static async Task DeleteChannelsAsync(ContactorDbContext db, int boardId, CancellationToken cancellationToken)
    {
        var of = new Of(db, boardId);
        await of.InputActions.ExecuteDeleteAsync(cancellationToken);
        await of.Schedules.ExecuteDeleteAsync(cancellationToken);
        await db.GroupRuntimes.Where(r => of.GroupIds.Contains(r.GroupId)).ExecuteDeleteAsync(cancellationToken);
        await db.RelayGroupMembers.Where(m => of.GroupIds.Contains(m.GroupId) || of.RelayIds.Contains(m.RelayId)).ExecuteDeleteAsync(cancellationToken);
        await of.Groups.ExecuteDeleteAsync(cancellationToken);
        await db.RelayRuntimes.Where(r => of.RelayIds.Contains(r.RelayId)).ExecuteDeleteAsync(cancellationToken);
        await of.Relays.ExecuteDeleteAsync(cancellationToken);
        await db.Inputs.Where(i => i.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
        await db.AnalogInputs.Where(i => i.BoardId == boardId).ExecuteDeleteAsync(cancellationToken);
    }

    // Only the first board takes the address and login in its model's settings, which are the removed
    // board's. The board that becomes first keeps what it has: with none saved, it is saved as "no address and no
    // login", also without a model, so it never takes the removed board's at the next start.
    private static async Task KeepNextBoardsAddressAsync(ContactorDbContext db, int boardId, CancellationToken cancellationToken)
    {
        if (await db.FirstBoardIdAsync(cancellationToken) != boardId)
        {
            return;
        }

        var next = await db.Boards.Where(b => b.Id != boardId).OrderBy(b => b.SortOrder).ThenBy(b => b.Id).FirstOrDefaultAsync(cancellationToken);
        if (next is null)
        {
            return;
        }

        if (next.Host is null)
        {
            // Its model's default port, as it runs now; a board without a model yet gets the one it would be given at
            // start (BoardChoice: the VM201). Only a placeholder: without an address nothing connects.
            next.Host = "";
            next.Port = (BoardCatalogue.Find(next.Type) ?? BoardCatalogue.Find(BoardCatalogue.EarlierDefaultType))!.Model.DefaultPort;
        }

        if (next.Username is null)
        {
            next.Username = "";
            next.Password = "";
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // What belongs to the board, as queries.
    private sealed class Of
    {
        public Of(ContactorDbContext db, int boardId)
        {
            Relays = db.Relays.Where(r => r.BoardId == boardId);
            Groups = db.RelayGroups.Where(g => g.BoardId == boardId);
            RelayIds = Relays.Select(r => r.Id);
            GroupIds = Groups.Select(g => g.Id);
            var inputIds = db.Inputs.Where(i => i.BoardId == boardId).Select(i => i.Id);
            Schedules = db.Schedules.Where(s =>
                (s.RelayId != null && RelayIds.Contains(s.RelayId.Value)) || (s.GroupId != null && GroupIds.Contains(s.GroupId.Value)));
            InputActions = db.InputActions.Where(a =>
                inputIds.Contains(a.InputId)
                || (a.RelayId != null && RelayIds.Contains(a.RelayId.Value))
                || (a.GroupId != null && GroupIds.Contains(a.GroupId.Value)));
        }

        public IQueryable<Relay> Relays { get; }

        public IQueryable<RelayGroup> Groups { get; }

        public IQueryable<int> RelayIds { get; }

        public IQueryable<int> GroupIds { get; }

        public IQueryable<Schedule> Schedules { get; }

        public IQueryable<InputAction> InputActions { get; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} and everything about it deleted")]
    private partial void LogRemoved(int boardId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Relay board {BoardId} couldn't be deleted and doesn't run again until the app restarts")]
    private partial void LogNotRestored(Exception exception, int boardId);
}
