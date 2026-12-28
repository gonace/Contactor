using System.Net;
using Contactor.Boards;

namespace Contactor.Web.Features.Boards;

/// <summary>
/// The new boards of the board replaces under way (Issue #32), one per board being replaced, in memory only. Each is a
/// board of its own, made as "Add a board" makes its board (<see cref="BoardRegistry.AddBoardAsync(BoardModel, string?, CancellationToken)"/>):
/// unfinished, so it isn't shown on Relays, in Events or in "New group", watched by every safety service, and removed at
/// the next start if it is left behind. The guide's steps reach it as "Add a board"'s steps reach theirs; the replace
/// (<see cref="BoardReplacement"/>) takes it. "Cancel" takes it out, logging nothing
/// (<see cref="BoardRemoval.CancelAddingAsync"/>); a new start takes out the one before, so two never hold a board
/// that takes one client (the VM201).
/// <para>
/// When the new board is at the old board's own address (<see cref="HoldIfOldAddressAsync"/>), the old board is held
/// (<see cref="LiveBoard.HoldAsync"/>: no contact, nothing sent or queued) until "Cancel" or the replace, so it never
/// competes with the new board for the address, nor switches the new board's relays as its own (decision 2 of
/// 2026-12-28). Another address typed for the new board ends the hold only while no new board has answered at the old
/// board's host since the hold began, so a typo doesn't leave a working board held; once one has, the device there is
/// a new board, and the old board let go would connect to it. That answer is kept with the hold, not with the new board
/// that gave it: a guide started again with another model keeps it, until "Cancel" or the replace ends the hold. A board
/// on this computer (<see cref="IsLoopback"/>) is never held: those are the simulator's and the demo's, each on its own
/// port.
/// </para>
/// </summary>
public sealed partial class BoardReplacements : IDisposable
{
    private readonly BoardRegistry _registry;
    private readonly BoardRemoval _removal;
    private readonly ILogger<BoardReplacements> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, ReplaceCandidate> _candidates = [];

    // The boards being replaced that are held for their address, by the old board's id. Under _lock.
    private readonly HashSet<int> _held = [];

    // The boards being replaced where a new board has answered at the old board's host, by the old board's id. Kept with
    // the hold, not the new board: a new start keeps it, and only the hold's end (ReleaseHeld, Done) forgets it. Under
    // _lock.
    private readonly HashSet<int> _answeredAtOld = [];

    // Each new board's watch for its answers (AnsweredAtOldHost), by the old board's id. Under _lock.
    private readonly Dictionary<int, (LiveBoard Board, EventHandler<BoardState> Watch)> _watches = [];

    // One start, cancel, hold or replace at a time. Always taken before BoardRemoval's gate, never after it: a start and a
    // cancel take that one inside this one (CancelAddingAsync), and so does a replace (OneAtATimeAsync).
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BoardReplacements(BoardRegistry registry, BoardRemoval removal, ILogger<BoardReplacements> logger)
    {
        _registry = registry;
        _removal = removal;
        _logger = logger;
    }

    public void Dispose()
    {
        _gate.Dispose();
    }

    /// <summary>The new board made for replacing the board on this row, or null when there is none (any more).</summary>
    public LiveBoard? CandidateFor(int boardId)
    {
        return Find(boardId)?.Board;
    }

    /// <summary>Whether the board on this row is held for its address while it is being replaced.</summary>
    public bool IsHeld(int boardId)
    {
        lock (_lock)
        {
            return _held.Contains(boardId);
        }
    }

    /// <summary>
    /// Step 1's "Next": a new board of <paramref name="model"/> for replacing the board on this row, at the model's default
    /// port with no address and no login, as "Add a board" makes it. The one made before for this board, if any, is taken
    /// out first. Throws <see cref="InvalidOperationException"/> when the app runs no such board, or it is unfinished
    /// itself.
    /// </summary>
    public Task<LiveBoard> StartAsync(int boardId, BoardModel model, string userEmail, CancellationToken cancellationToken)
    {
        return StartAsync(boardId, model, build: null, userEmail, cancellationToken);
    }

    /// <summary>
    /// As <see cref="StartAsync(int, BoardModel, string, CancellationToken)"/>, with the new board built by
    /// <paramref name="build"/>, e.g. in a test; the replace builds the board's new model with it too. Null builds it from
    /// the catalogue.
    /// </summary>
    public async Task<LiveBoard> StartAsync(int boardId, BoardModel model, Func<BoardSetup, ActiveBoard>? build, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_registry.Find(boardId) is not { IsUnfinished: false })
            {
                throw new InvalidOperationException($"The app runs no relay board {boardId} to replace.");
            }

            await TakeOutAsync(boardId, userEmail, cancellationToken);
            var live = build is null
                ? await _registry.AddBoardAsync(model, name: null, cancellationToken)
                : await _registry.AddBoardAsync(model, name: null, build, cancellationToken);
            void Watch(object? sender, BoardState state)
            {
                if (state.IsConnected)
                {
                    NoteIfAtOldHost(boardId, live);
                }
            }

            lock (_lock)
            {
                _candidates[boardId] = new ReplaceCandidate(boardId, live, model, build);
                _watches[boardId] = (live, Watch);
            }

            live.StateChanged += Watch;

            LogStarted(boardId, live.BoardId, model.Id);
            return live;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The address step checks <paramref name="endpoint"/> for the new board: when it is the old board's own address
    /// (<see cref="IsSameHost"/>: the same host, whatever the port), the old board is held from now on; when it is
    /// another host, a hold made before ends, so a typo doesn't leave a working board held, but only while no new board
    /// has answered at the old board's host since the hold began (also one made before a new start): once one has, the
    /// hold stays until "Cancel" or the replace. Call it before the new board is pointed at the address. Returns whether
    /// the old board is held.
    /// </summary>
    public async Task<bool> HoldIfOldAddressAsync(int boardId, BoardEndpoint endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Find(boardId) is not { } candidate || _registry.Find(boardId) is not { } old)
            {
                return false;
            }

            if (!IsSameHost(old.Endpoint, endpoint))
            {
                // An answer the watch may have missed (e.g. made before the hold): the new board is still at the old host.
                NoteIfAtOldHost(boardId, candidate.Board);
                if (!AnsweredAtOldHost(boardId))
                {
                    ReleaseHeld(boardId);
                }

                return IsHeld(boardId);
            }

            if (IsHeld(boardId))
            {
                return true;
            }

            lock (_lock)
            {
                _held.Add(boardId);
            }

            await old.HoldAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// "Cancel" (or leaving the guide): the new board <paramref name="candidateId"/> is taken out, logging nothing, and the
    /// old board, if held, runs again as before. Only while that new board is still the one made for this board, so a
    /// guide only cancels its own: when another guide has started again meanwhile, nothing changes. Returns whether it
    /// was cancelled.
    /// </summary>
    public async Task<bool> CancelAsync(int boardId, int candidateId, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Find(boardId)?.Board.BoardId != candidateId)
            {
                return false;
            }

            await TakeOutAsync(boardId, userEmail, cancellationToken);
            ReleaseHeld(boardId);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/>, the replace (<see cref="BoardReplacement"/>), while no start, cancel or hold runs, so
    /// a hold never lands in the middle of a replace: one before it is seen by it, one after it finds no new board. Never
    /// call this class's other methods from <paramref name="work"/>, except <see cref="Find"/>, <see cref="Done"/>,
    /// <see cref="IsHeld"/> and <see cref="CandidateFor"/>: the others would wait for it.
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

    /// <summary>
    /// Whether two addresses are the same device's: the same host, compared without case or spaces. A host on this
    /// computer (<see cref="IsLoopback"/>) never is: every board there is the simulator's or the demo's, each its own
    /// device on its own port.
    /// </summary>
    public static bool IsSameHost(BoardEndpoint old, BoardEndpoint typed)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(typed);
        return old.HasHost
            && typed.HasHost
            && !IsLoopback(old.Host)
            && string.Equals(old.Host.Trim(), typed.Host.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a host is this computer: "localhost" (any case), 127.0.0.0/8 or ::1, also written in brackets or as an IPv4-mapped address.</summary>
    public static bool IsLoopback(string? host)
    {
        var trimmed = host?.Trim().TrimEnd('.') ?? "";
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(trimmed, out var address))
        {
            return false;
        }

        return IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }

    /// <summary>The new board made for replacing the board on this row, with how to build its model.</summary>
    internal ReplaceCandidate? Find(int boardId)
    {
        lock (_lock)
        {
            return _candidates.GetValueOrDefault(boardId);
        }
    }

    /// <summary>The replace took the new board (its rows are the board's now): forgotten, and so is the hold.</summary>
    internal void Done(int boardId)
    {
        lock (_lock)
        {
            _candidates.Remove(boardId);
            _held.Remove(boardId);
            _answeredAtOld.Remove(boardId);
        }

        StopWatching(boardId);
    }

    // Whether a new board has answered at the old board's host since the hold began.
    private bool AnsweredAtOldHost(int boardId)
    {
        lock (_lock)
        {
            return _answeredAtOld.Contains(boardId);
        }
    }

    // The new board answers: noted with the hold when its address is the old board's host (decision of 2026-12-28 on the
    // hold), only while the old board is held and it is still the new board made for this board.
    private void NoteIfAtOldHost(int boardId, LiveBoard candidate)
    {
        if (!candidate.State.IsConnected || _registry.Find(boardId) is not { } old || !IsSameHost(old.Endpoint, candidate.Endpoint))
        {
            return;
        }

        lock (_lock)
        {
            if (_held.Contains(boardId) && _candidates.TryGetValue(boardId, out var current) && ReferenceEquals(current.Board, candidate))
            {
                _answeredAtOld.Add(boardId);
            }
        }
    }

    // The new board's watch ends. What it noted stays with the hold (ReleaseHeld, Done).
    private void StopWatching(int boardId)
    {
        (LiveBoard Board, EventHandler<BoardState> Watch) watch;
        bool found;
        lock (_lock)
        {
            found = _watches.Remove(boardId, out watch);
        }

        if (found)
        {
            watch.Board.StateChanged -= watch.Watch;
        }
    }

    // Only under the gate. A hold for the old board's address ends: the old board runs again as before.
    private void ReleaseHeld(int boardId)
    {
        bool held;
        lock (_lock)
        {
            held = _held.Remove(boardId);
            _answeredAtOld.Remove(boardId);
        }

        if (held)
        {
            _registry.Find(boardId)?.Release();
        }
    }

    // Only under the gate. The new board made before for this board, if any, goes, as "Cancel" on "Add a board" takes its
    // board out; one already gone (e.g. removed at a restart's cleanup) is only forgotten.
    private async Task TakeOutAsync(int boardId, string userEmail, CancellationToken cancellationToken)
    {
        // An answer at the old board's host the watch may have missed stays with the hold after the new board goes.
        if (Find(boardId) is { } current)
        {
            NoteIfAtOldHost(boardId, current.Board);
        }

        ReplaceCandidate? candidate;
        lock (_lock)
        {
            _candidates.Remove(boardId, out candidate);
        }

        StopWatching(boardId);
        if (candidate is null)
        {
            return;
        }

        var error = await _removal.CancelAddingAsync(candidate.Board.BoardId, userEmail, cancellationToken);
        if (error is not null && error != _removal.AlreadyRemoved)
        {
            LogNotTakenOut(candidate.Board.BoardId, boardId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} is being replaced: new board {CandidateId}, a {Model}")]
    private partial void LogStarted(int boardId, int candidateId, string model);

    [LoggerMessage(Level = LogLevel.Warning, Message = "New board {CandidateId} for replacing relay board {BoardId} couldn't be taken out; the next start removes it")]
    private partial void LogNotTakenOut(int candidateId, int boardId);
}

/// <summary>The new board made for a board replace (<see cref="BoardReplacements"/>).</summary>
/// <param name="BoardId">The board being replaced.</param>
/// <param name="Board">The new board, a board of its own until the replace takes it.</param>
/// <param name="Model">Its model.</param>
/// <param name="Build">How its model is built, or null from the catalogue.</param>
public sealed record ReplaceCandidate(int BoardId, LiveBoard Board, BoardModel Model, Func<BoardSetup, ActiveBoard>? Build);
