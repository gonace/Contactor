using Contactor.Boards;
using Contactor.Web.Features.Events;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contactor.Web.Features.Boards;

/// <summary>
/// One board's row while the app runs: the <see cref="IRelayBoard"/>, <see cref="IBoardConnection"/> and
/// <see cref="IBoardTraffic"/> of that board, passing everything to its model (<see cref="Active"/>), with its own
/// connection loop (<see cref="RunAsync"/>) and its own Debug trace (<see cref="Trace"/>). The same object for the
/// board's whole life, so a listener stays with it when its model is replaced (<see cref="ReplaceAsync"/>).
/// Before it has a model it has no relays and never answers: commands throw <see cref="BoardNotConnectedException"/>,
/// and nothing connects. A new model's state, unknown until it answers, is reported at once, as for a new address.
/// <see cref="BoardRegistry"/> makes one per board's row and owns it, with what the app runs for the board beside its
/// connection (<see cref="IBoardWatcher"/>), which it disposes first. The changes the app itself just asked this board
/// for are its own (<see cref="Expected"/>).
/// </summary>
public sealed partial class LiveBoard : IRelayBoard, IBoardConnection, IBoardTraffic, IAsyncDisposable
{
    /// <summary>What a board has before its model is chosen: nothing.</summary>
    public static BoardCapabilities NoBoard { get; } = new(RelayCount: 0, InputCount: 0, ReportsChanges: false);

    /// <summary>How often a board without an address looks for one saved since.</summary>
    public static readonly TimeSpan AddressCheck = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What a board says before its model is chosen or when there is no such board, in the exceptions and the logs; the
    /// screens say it in the app's language (Boards.NotChosen).
    /// </summary>
    public const string NotChosen = "No relay board has been chosen yet.";

    /// <summary>
    /// What a command to turn a relay on says while the board is being removed (<see cref="CloseAsync"/>), in the
    /// exception; the screens say it in the app's language (Boards.BeingRemoved).
    /// </summary>
    public const string BeingRemoved = "The relay board is being removed.";

    /// <summary>
    /// What every command says while the board is held (<see cref="HoldAsync"/>), in the exception; the screens say the
    /// board has no contact.
    /// </summary>
    public const string HeldText = "The relay board is held while it is being replaced.";

    private static readonly BoardEndpoint NoEndpoint = new("", 0);

    private readonly IDbContextFactory<ContactorDbContext> _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<LiveBoard> _logger;
    private readonly Lock _lock = new();

    // Held while a model's state is checked and passed on, and while the new model's state is raised at a replacement:
    // a state the old model was in the middle of passing on can't come after the new one's.
    private readonly Lock _stateLock = new();
    private TaskCompletionSource _replaced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Slot? _current;
    private string _name;
    private bool _disposed;

    // Closed to new ONs while the board is being removed, and the ONs under way: both under _onLock, so Close can wait
    // for every ON that got past the check before it.
    private readonly Lock _onLock = new();
    private bool _closed;
    private int _onsUnderWay;
    private TaskCompletionSource? _onsDone;

    // The board's last contact as the last ON, pulse or OFF ended, taken or not; null before the first command
    // (ReadReported). Written under _commandLock.
    private ContactMark? _atLastCommand;
    private readonly Lock _commandLock = new();

    // What watches this board (its safety services' parts), ended first when it is disposed.
    private readonly List<IAsyncDisposable> _watches = [];

    // Held (HoldAsync) until Release or a new model: no connection runs and nothing is sent. _held and _released under
    // _lock (read without it too); the run's own hold under _lock, never disposed (it has no timer), so a late cancel is
    // safe.
    private bool _held;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _runHold;
    private TaskCompletionSource? _runEnded;

    public LiveBoard(int boardId, string name, IDbContextFactory<ContactorDbContext> dbFactory, TimeProvider time, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        BoardId = boardId;
        _name = name;
        _dbFactory = dbFactory;
        _time = time;
        _logger = loggerFactory.CreateLogger<LiveBoard>();

        // Listening from now on, before the first connection.
        Trace = new BoardTrace(this, time, loggerFactory.CreateLogger<BoardTrace>());
        Expected = new ExpectedChanges(time);
        Pulses = new AppPulses(time, () => State);
    }

    /// <inheritdoc/>
    public event EventHandler<BoardState>? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardState>? AnalogChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardState>? OwnRulesChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardState>? PowerOnChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardTraceEntry>? Traced;

    /// <summary>The board's row (<see cref="Board.Id"/>).</summary>
    public int BoardId { get; }

    /// <summary>What people call it (<see cref="Board.Name"/>), as of when it was loaded or its model last replaced.</summary>
    public string Name
    {
        get => Volatile.Read(ref _name);
        internal set => Volatile.Write(ref _name, value);
    }

    /// <summary>Where it is in the list (<see cref="Board.SortOrder"/>), as of when it was loaded.</summary>
    public int SortOrder { get; init; }

    /// <summary>
    /// Whether "Add a board" hasn't finished it yet (<see cref="Board.IsUnfinished"/>): it runs as any board, but isn't
    /// shown on Relays (<see cref="BoardRegistry.Shown"/>).
    /// </summary>
    public bool IsUnfinished
    {
        get => Volatile.Read(ref _unfinished);
        internal set => Volatile.Write(ref _unfinished, value);
    }

    private bool _unfinished;

    /// <summary>The board's model as it runs now, or null before one is chosen.</summary>
    public ActiveBoard? Active => Volatile.Read(ref _current)?.Board;

    /// <summary>The board's model, or null before one is chosen.</summary>
    public BoardModel? Model => Active?.Model;

    /// <summary>
    /// The changes the app itself just asked this board for, by channel: what its status then shows of them isn't a
    /// change outside the app. Only this board's: a channel means a relay on this board.
    /// </summary>
    public ExpectedChanges Expected { get; }

    /// <summary>
    /// The pulses the app started on this board, by channel: while one runs, the relay's ON and OFF are locked
    /// (<see cref="IsPulsing"/>). Only this board's.
    /// </summary>
    public AppPulses Pulses { get; }

    /// <summary>Whether the app's pulse on <paramref name="channel"/> still runs, as the board's latest state shows it.</summary>
    public bool IsPulsing(int channel)
    {
        return Pulses.IsPulsing(channel);
    }

    /// <summary>
    /// The latest steps on this board's connection, for the Debug screen: kept when its model is replaced, and in
    /// memory only.
    /// </summary>
    public BoardTrace Trace { get; }

    public BoardCapabilities Capabilities => Active?.Board.Capabilities ?? NoBoard;

    /// <summary>The model's state; while the board is held (<see cref="IsHeld"/>), without contact.</summary>
    public BoardState State
    {
        get
        {
            var state = Active?.Board.State ?? BoardState.Initial;
            return IsHeld && state.IsConnected ? state with { IsConnected = false } : state;
        }
    }

    /// <summary>
    /// Whether the board is held (<see cref="HoldAsync"/>): its connection doesn't run, it shows no contact, and every
    /// command throws <see cref="BoardNotConnectedException"/>.
    /// </summary>
    public bool IsHeld => Volatile.Read(ref _held);

    public BoardEndpoint DefaultEndpoint => Active?.Connection.DefaultEndpoint ?? NoEndpoint;

    public BoardLogin DefaultLogin => Active?.Connection.DefaultLogin ?? BoardLogin.None;

    public BoardEndpoint Endpoint => Active?.Connection.Endpoint ?? NoEndpoint;

    public BoardLogin Login => Active?.Connection.Login ?? BoardLogin.None;

    /// <summary>
    /// Raised when the board is opened again (<see cref="Reopen"/>): what it refused meanwhile may go now, unless
    /// <see cref="BoardReopenedEventArgs.RetryRefused"/> is false (another board took its place).
    /// </summary>
    public event EventHandler<BoardReopenedEventArgs>? Reopened;

    /// <summary>
    /// Whether the board is closed to every new ON while it is being removed (<see cref="CloseAsync"/>): a person's tap,
    /// a schedule, an input's action and a group's start all go through here.
    /// </summary>
    public bool IsClosed
    {
        get
        {
            lock (_onLock)
            {
                return _closed;
            }
        }
    }

    /// <summary>Throws <see cref="BoardClosedException"/> while the board is closed (<see cref="CloseAsync"/>).</summary>
    public Task<ChannelMask> TurnOnAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        return OnAsync(closedToo: false, () => Chosen().Board.TurnOnAsync(relays, cancellationToken));
    }

    /// <summary>
    /// An ON a group's stop needs for its run-on (after a trip, the relay above the gap), which goes even while the
    /// board is closed: an ON above a gap never breaks the interlock, and the run-on is what keeps the board from being
    /// removed with a heater still hot. Only the group sequencer sends it.
    /// </summary>
    internal Task<ChannelMask> TurnOnForRunOnAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        return OnAsync(closedToo: true, () => Chosen().Board.TurnOnAsync(relays, cancellationToken));
    }

    /// <summary>Throws <see cref="BoardClosedException"/> while the board is closed (<see cref="CloseAsync"/>).</summary>
    public Task<ChannelMask> PulseAsync(ChannelMask relays, TimeSpan length, CancellationToken cancellationToken = default)
    {
        return OnAsync(closedToo: false, () => Chosen().Board.PulseAsync(relays, length, cancellationToken));
    }

    /// <summary>
    /// Closes the board to every new ON, from now until it is disposed or opened again (<see cref="Reopen"/>), while it
    /// is being removed: its relays are turned off and nothing may turn one on again. OFFs still go through, and a
    /// group's run-on (<see cref="TurnOnForRunOnAsync"/>). Completes once every ON already under way has finished, so
    /// none lands after the board was seen all off.
    /// </summary>
    public Task CloseAsync()
    {
        lock (_onLock)
        {
            _closed = true;
            if (_onsUnderWay == 0)
            {
                return Task.CompletedTask;
            }

            _onsDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _onsDone.Task;
        }
    }

    /// <summary>
    /// Opens the board again after a removal or replace that didn't go ahead: it works as usual, and what it refused
    /// meanwhile may go now. After a replace that went ahead (<paramref name="retryRefused"/> false) nothing refused goes:
    /// it was refused on the board that was replaced.
    /// </summary>
    public void Reopen(bool retryRefused = true)
    {
        lock (_onLock)
        {
            if (!_closed)
            {
                return;
            }

            _closed = false;
        }

        Reopened?.Invoke(this, retryRefused ? BoardReopenedEventArgs.Again : BoardReopenedEventArgs.Forget);
    }

    /// <summary>
    /// Holds the board while it is being replaced, e.g. when the new board is at its address: its connection's run ends,
    /// it shows no contact, and every command throws <see cref="BoardNotConnectedException"/>, so nothing is sent or
    /// queued, until <see cref="Release"/> or a new model (<see cref="ReplaceAsync"/>). Completes once the connection's
    /// run has ended. Nothing happens once disposed.
    /// </summary>
    public async Task HoldAsync()
    {
        CancellationTokenSource? hold;
        Task ended;
        bool newly;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            newly = !_held;
            if (newly)
            {
                _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _held, true);
            }

            hold = _runHold;
            ended = _runEnded?.Task ?? Task.CompletedTask;
        }

        if (newly)
        {
            LogHeld(BoardId);

            // No contact from now on, as the listeners see it: as a lost board, nothing acts on it.
            lock (_stateLock)
            {
                Raise(StateChanged, State);
            }
        }

        if (hold is not null)
        {
            await hold.CancelAsync();
        }

        await ended;
    }

    /// <summary>
    /// Ends a hold (<see cref="HoldAsync"/>): the board's connection runs again, as at start. Nothing happens when it
    /// isn't held.
    /// </summary>
    public void Release()
    {
        TaskCompletionSource released;
        lock (_lock)
        {
            if (!_held)
            {
                return;
            }

            Volatile.Write(ref _held, false);
            released = _released;
        }

        LogReleased(BoardId);
        lock (_stateLock)
        {
            Raise(StateChanged, State);
        }

        released.TrySetResult();
    }

    // Counted while under way; refused, with nothing sent, while closed.
    private async Task<ChannelMask> OnAsync(bool closedToo, Func<Task<ChannelMask>> send)
    {
        lock (_onLock)
        {
            if (_closed && !closedToo)
            {
                throw new BoardClosedException();
            }

            _onsUnderWay++;
        }

        try
        {
            return await send();
        }
        finally
        {
            CommandEnded();
            TaskCompletionSource? done = null;
            lock (_onLock)
            {
                if (--_onsUnderWay == 0)
                {
                    done = _onsDone;
                    _onsDone = null;
                }
            }

            done?.TrySetResult();
        }
    }

    public async Task<ChannelMask> TurnOffAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Chosen().Board.TurnOffAsync(relays, cancellationToken);
        }
        finally
        {
            CommandEnded();
        }
    }

    /// <summary>
    /// The board's state, and whether the board reported it after the last command that switches relays ended: its contact
    /// isn't the one from then (only compared for being another, so a clock that is set back doesn't matter). A state from
    /// before can show a relay off that is on, because the board stopped answering partway (issue #696) or answers
    /// commands but not reads (issue #703). A VM201's command ends when it is sent, so a status the board sent before it
    /// got the command can still count; an ON still stuck in the network then is thrown away as the board goes (issue #706).
    /// </summary>
    public (BoardState State, bool SinceLastCommand) ReadReported()
    {
        // The contact first: with the state first, a command that ends in between would make that older state look new.
        var mark = Volatile.Read(ref _atLastCommand);
        var state = State;
        return (state, mark is null || state.LastContactUtc != mark.LastContactUtc);
    }

    private void CommandEnded()
    {
        // Together, so of two commands that end at once the older contact isn't kept.
        lock (_commandLock)
        {
            Volatile.Write(ref _atLastCommand, new ContactMark(State.LastContactUtc));
        }
    }

    private sealed record ContactMark(DateTimeOffset? LastContactUtc);

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        return Chosen().Board.RefreshAsync(cancellationToken);
    }

    /// <summary>Throws <see cref="BoardNotConnectedException"/> before a model is chosen, as every command does.</summary>
    public Task<OwnRulesTurnOff> TurnOffOwnRulesAsync(IReadOnlyCollection<OwnRule> rules, CancellationToken cancellationToken = default)
    {
        return Chosen().Board.TurnOffOwnRulesAsync(rules, cancellationToken);
    }

    /// <summary>Throws <see cref="BoardNotConnectedException"/> before a model is chosen, as every command does.</summary>
    public Task SetPowerOnAsync(int relay, PowerOnState state, CancellationToken cancellationToken = default)
    {
        return Chosen().Board.SetPowerOnAsync(relay, state, cancellationToken);
    }

    /// <summary>
    /// Moves the board to <paramref name="endpoint"/>. At a new address the changes the app just asked the old one for
    /// are no longer expected (<see cref="Expected"/>), and its pulses are forgotten (<see cref="Pulses"/>): another board may be there, and its changes are its own.
    /// </summary>
    /// <exception cref="InvalidOperationException">Before a model is chosen: it has no address to change.</exception>
    public void SetEndpoint(BoardEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var active = Active ?? throw new InvalidOperationException(NotChosen);
        var before = active.Connection.Endpoint;
        active.SaveEndpoint(endpoint);
        var moved = active.Connection.Endpoint != before;
        if (moved)
        {
            Expected.Clear();
            Pulses.Clear();
        }
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> before a model is chosen: it has no login to change.</summary>
    public void SetLogin(BoardLogin login)
    {
        (Active ?? throw new InvalidOperationException(NotChosen)).SaveLogin(login);
    }

    /// <summary>A person's "Check again". Nothing happens before a model is chosen, or while the board is connected.</summary>
    public void TryAgain()
    {
        Active?.Connection.TryAgain();
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> before a model is chosen; see <see cref="TryCheckLogin"/>.</summary>
    public LoginProblem? CheckLogin(BoardLogin login)
    {
        return (Active ?? throw new InvalidOperationException(NotChosen)).Connection.CheckLogin(login);
    }

    /// <summary>
    /// Checks the login against the model in use, read once: false when there is none, e.g. a board removed meanwhile,
    /// so a page never meets an exception for it.
    /// </summary>
    public bool TryCheckLogin(BoardLogin login, out LoginProblem? problem)
    {
        if (Active is not { } active)
        {
            problem = null;
            return false;
        }

        problem = active.Connection.CheckLogin(login);
        return true;
    }

    /// <summary>
    /// Points the model's connection at the address and login saved on the board's row, or the settings' where none
    /// is saved. Done before each model's connection starts; nothing to do before a model is chosen.
    /// </summary>
    public Task ApplySavedAsync(CancellationToken cancellationToken)
    {
        return Active is { } active ? ApplySavedAsync(active, cancellationToken) : Task.CompletedTask;
    }

    private async Task ApplySavedAsync(ActiveBoard active, CancellationToken cancellationToken)
    {
        // A person's save while the row is read (e.g. a device found on the network, saved right after it was added)
        // is newer than what was read, so the row is read again: a save is in the database before it is counted, so the
        // next read holds it, and whatever else changed on the row (e.g. through the model replaced) comes with it. Saves
        // come only from a person's presses; the reads are bounded all the same.
        for (var read = 0; read < MaxSavedReads; read++)
        {
            var saves = active.Saves;
            Board? row;
            await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
            {
                row = await db.Boards.AsNoTracking().SingleOrDefaultAsync(b => b.Id == BoardId, cancellationToken);
            }

            if (active.UseSavedUnlessChanged(saves, BoardSetup.SavedEndpoint(row), BoardSetup.SavedLogin(row)))
            {
                return;
            }
        }

        // Saved again on every read: the connection keeps what those saves set.
        LogSavedReadsGaveUp(BoardId, MaxSavedReads);
    }

    /// <summary>How many times the saved address and login are read while a person's saves keep coming in between.</summary>
    internal const int MaxSavedReads = 10;

    /// <summary>
    /// Takes a watch of this board (<see cref="IBoardWatcher.Watch"/>), ended when the board is disposed, before its
    /// model; in the reverse order they were taken. Once disposed, ends it at once.
    /// </summary>
    internal async Task OwnAsync(IAsyncDisposable watch)
    {
        ArgumentNullException.ThrowIfNull(watch);
        lock (_lock)
        {
            if (!_disposed)
            {
                _watches.Add(watch);
                return;
            }
        }

        await watch.DisposeAsync();
    }

    /// <summary>
    /// Runs the board until cancelled: for each model, first the address and login saved on its row
    /// (<see cref="ApplySavedAsync"/>), then, once it has an address, what only that model has
    /// (<see cref="ActiveBoard.Extras"/>), then its connection. A board without an address yet (the setup guide asks
    /// for it) waits until one is saved, and tries nothing before. A new model ends the run and starts the new one's;
    /// the old one is disposed once its run has ended. Waits while no model is chosen.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Slot? slot;
            Task replaced;
            CancellationTokenSource? hold = null;
            TaskCompletionSource? ended = null;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                slot = _current;
                replaced = _replaced.Task;
                if (slot is not null && _held)
                {
                    // Held: nothing runs until it is released or gets a new model.
                    slot = null;
                    replaced = _released.Task;
                }
                else if (slot is not null)
                {
                    slot.Running = true;
                    hold = _runHold = new CancellationTokenSource();
                    ended = _runEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (slot is null)
            {
                try
                {
                    await replaced.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            try
            {
                await RunOneAsync(slot, hold!.Token, cancellationToken);
            }
            finally
            {
                bool dispose;
                lock (_lock)
                {
                    slot.Running = false;
                    dispose = slot.Retired;
                    _runHold = null;
                    _runEnded = null;
                }

                if (dispose)
                {
                    await slot.DisposeAsync();
                }

                ended!.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="board"/> this board's model, which the live board owns from now on. The model before it
    /// stops: at once if it isn't running, otherwise its run ends and disposes it. Throws for a model built for another
    /// board's row, and the caller still owns <paramref name="board"/> then. Throws once disposed too, and disposes
    /// <paramref name="board"/> then.
    /// </summary>
    public async Task ReplaceAsync(ActiveBoard board)
    {
        ArgumentNullException.ThrowIfNull(board);
        if (board.BoardId != BoardId)
        {
            throw new ArgumentException($"The model was built for board {board.BoardId}, not board {BoardId}.", nameof(board));
        }

        var next = new Slot(board);
        Slot? old = null;
        TaskCompletionSource? replaced = null;
        TaskCompletionSource? released = null;
        var disposeOld = false;
        bool refused;
        lock (_lock)
        {
            refused = _disposed;
            if (!refused)
            {
                // A held board is another board now: the new model runs.
                if (_held)
                {
                    Volatile.Write(ref _held, false);
                    released = _released;
                }

                old = _current;
                board.Board.StateChanged += OnStateChanged;
                board.Board.AnalogChanged += OnAnalogChanged;
                board.Board.OwnRulesChanged += OnOwnRulesChanged;
                board.Board.PowerOnChanged += OnPowerOnChanged;
                board.Traffic.Traced += OnTraced;
                Volatile.Write(ref _current, next);
                if (old is not null)
                {
                    old.Board.Board.StateChanged -= OnStateChanged;
                    old.Board.Board.AnalogChanged -= OnAnalogChanged;
                    old.Board.Board.OwnRulesChanged -= OnOwnRulesChanged;
                    old.Board.Board.PowerOnChanged -= OnPowerOnChanged;
                    old.Board.Traffic.Traced -= OnTraced;
                    old.Retired = true;
                }

                disposeOld = old is { Running: false };
                replaced = _replaced;
                _replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        if (refused)
        {
            await next.DisposeAsync();
            throw new ObjectDisposedException(nameof(LiveBoard));
        }

        LogReplaced(BoardId, board.Model.Name, old?.Board.Model.Name ?? "none");

        // Outside the lock: cancelling runs the old connection's callbacks.
        old?.Retire();
        replaced!.TrySetResult();
        released?.TrySetResult();
        lock (_stateLock)
        {
            // Another model is another board: what the app just asked the old one for, and its pulses, are its own.
            if (old is not null)
            {
                Expected.Clear();
                Pulses.Clear();
            }

            var state = board.Board.State;
            Expected.Observe(state);
            Pulses.Observe(state);
            Raise(StateChanged, state);
        }

        if (disposeOld)
        {
            await old!.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Slot? slot;
        bool dispose;
        IAsyncDisposable[] watches;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watches = [.. Enumerable.Reverse(_watches)];
            _watches.Clear();
            slot = _current;
            Volatile.Write(ref _current, null);

            // A run waiting for a model, or for its hold to end, ends.
            _replaced.TrySetResult();
            _released.TrySetResult();
            if (slot is null)
            {
                dispose = false;
            }
            else
            {
                slot.Board.Board.StateChanged -= OnStateChanged;
                slot.Board.Board.AnalogChanged -= OnAnalogChanged;
                slot.Board.Board.OwnRulesChanged -= OnOwnRulesChanged;
                slot.Board.Board.PowerOnChanged -= OnPowerOnChanged;
                slot.Board.Traffic.Traced -= OnTraced;
                slot.Retired = true;
                dispose = !slot.Running;
            }
        }

        // What watches the board first: nothing acts on it once its connection ends.
        foreach (var watch in watches)
        {
            try
            {
                await watch.DisposeAsync();
            }
#pragma warning disable CA1031 // One watch that fails to end must not keep the others or the connection going.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogWatchNotEnded(ex, BoardId);
            }
        }

        Trace.Dispose();
        Pulses.Dispose();
        if (slot is null)
        {
            return;
        }

        slot.Retire();
        if (dispose)
        {
            await slot.DisposeAsync();
        }
    }

    private ActiveBoard Chosen()
    {
        if (IsHeld)
        {
            throw new BoardNotConnectedException(HeldText);
        }

        return Active ?? throw new BoardNotConnectedException(NotChosen);
    }


    private async Task RunOneAsync(Slot slot, CancellationToken hold, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, slot.Token, hold);
        var token = linked.Token;
        var started = new List<IHostedService>();
        try
        {
            await ApplySavedAsync(slot.Board, token);
            while (!slot.Board.Connection.Endpoint.HasHost)
            {
                await Task.Delay(AddressCheck, _time, token);
            }

            foreach (var extra in slot.Board.Extras)
            {
                await extra.StartAsync(token);
                started.Add(extra);
            }

            await slot.Board.Connection.RunAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopping, the model was replaced, or the board is held.
        }
        finally
        {
            started.Reverse();
            foreach (var extra in started)
            {
                try
                {
                    await extra.StopAsync(CancellationToken.None);
                }
#pragma warning disable CA1031 // One that fails to stop must not keep the others running.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogExtraNotStopped(ex, extra.GetType().Name, BoardId);
                }
            }
        }
    }

    // Only the current model's: one replaced may still be in the middle of telling. The expectations see the status
    // first, so no subscriber counts a change the board shows as still on its way.
    private void OnStateChanged(object? sender, BoardState state)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(sender, Active?.Board) && !IsHeld)
            {
                Expected.Observe(state);
                Pulses.Observe(state);
                Raise(StateChanged, state);
            }
        }
    }

    // As OnStateChanged, under the same lock, so a replaced model's reading can't come after the new model's state.
    private void OnAnalogChanged(object? sender, BoardState state)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(sender, Active?.Board) && !IsHeld)
            {
                Raise(AnalogChanged, state);
            }
        }
    }

    // As OnAnalogChanged, under the same lock.
    private void OnOwnRulesChanged(object? sender, BoardState state)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(sender, Active?.Board) && !IsHeld)
            {
                Raise(OwnRulesChanged, state);
            }
        }
    }

    // As OnAnalogChanged, under the same lock.
    private void OnPowerOnChanged(object? sender, BoardState state)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(sender, Active?.Board) && !IsHeld)
            {
                Raise(PowerOnChanged, state);
            }
        }
    }

    // A step the old model was already passing on may still come just after a replacement: it did happen, and the
    // Debug screen only lists it.
    private void OnTraced(object? sender, BoardTraceEntry entry)
    {
        if (ReferenceEquals(sender, Active?.Traffic))
        {
            Traced?.Invoke(this, entry);
        }
    }

    // Each subscriber on its own, as the boards do: one that fails must not keep the state from the others.
    private void Raise(EventHandler<BoardState>? handlers, BoardState state)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<BoardState>>())
        {
            try
            {
                handler(this, state);
            }
#pragma warning disable CA1031 // A subscriber's failure is logged; the others still get the state.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSubscriberFailed(ex, BoardId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Relay board {BoardId}'s saved address and login changed during each of {Reads} reads; it keeps the ones saved last")]
    private partial void LogSavedReadsGaveUp(int boardId, int reads);

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} is held while it is being replaced: no connection, nothing sent")]
    private partial void LogHeld(int boardId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} is no longer held: its connection runs again")]
    private partial void LogReleased(int boardId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Relay board {BoardId} is now the {Chosen} (before: {Before})")]
    private partial void LogReplaced(int boardId, string chosen, string before);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Service} of relay board {BoardId} didn't stop cleanly")]
    private partial void LogExtraNotStopped(Exception exception, string service, int boardId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A watch of relay board {BoardId} didn't end cleanly")]
    private partial void LogWatchNotEnded(Exception exception, int boardId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A listener to relay board {BoardId}'s state failed")]
    private partial void LogSubscriberFailed(Exception exception, int boardId);

    // A model while it is the board's, or until its run has ended after it was replaced.
    private sealed class Slot : IAsyncDisposable
    {
        private readonly CancellationTokenSource _retired = new();

        public Slot(ActiveBoard board)
        {
            Board = board;
            Token = _retired.Token;
        }

        public ActiveBoard Board { get; }

        public CancellationToken Token { get; }

        // Both only under the live board's lock.
        public bool Running { get; set; }

        public bool Retired { get; set; }

        public void Retire()
        {
            _retired.Cancel();
        }

        // The token source is never disposed: Retire may come after the run already disposed the board, and a
        // source without a timer holds nothing that needs it.
        public ValueTask DisposeAsync()
        {
            return Board.DisposeAsync();
        }
    }
}

/// <summary>A board opened again (<see cref="LiveBoard.Reopened"/>).</summary>
public sealed class BoardReopenedEventArgs : EventArgs
{
    private BoardReopenedEventArgs(bool retryRefused)
    {
        RetryRefused = retryRefused;
    }

    /// <summary>What it refused meanwhile may go now.</summary>
    public static BoardReopenedEventArgs Again { get; } = new(retryRefused: true);

    /// <summary>Another board took its place: nothing refused goes.</summary>
    public static BoardReopenedEventArgs Forget { get; } = new(retryRefused: false);

    /// <summary>Whether what it refused while closed may go now.</summary>
    public bool RetryRefused { get; }
}
