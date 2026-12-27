using Contactor.Boards;

namespace Contactor.Tests.Boards;

/// <summary>
/// A relay board in memory, with any number of relays: commands switch its relays at once and report the new state,
/// as a board that reports its changes does. For tests that need no real board, or a board with other than 8 relays.
/// </summary>
internal sealed class FakeRelayBoard : IRelayBoard
{
    private readonly Lock _lock = new();
    private BoardState _state;
    private Action? _afterStateRead;

    // Set in the flow of the test that sets AfterStateRead, and so in what it calls; the app's background services don't
    // have it.
    private readonly AsyncLocal<bool> _ownRead = new();

    public FakeRelayBoard(int relayCount = 8, bool connected = true, int inputCount = 1, PulseAbility? pulse = null, AnalogAbility? analog = null, OwnRulesAbility? ownRules = null, PowerOnAbility? powerOn = null)
    {
        Capabilities = new BoardCapabilities(relayCount, inputCount, ReportsChanges: true, analog, pulse, ownRules, powerOn);
        _state = new BoardState(connected, ChannelMask.None, ChannelMask.None, connected ? DateTimeOffset.UnixEpoch : null);
    }

    /// <summary>
    /// A board that answered once and then lost contact: its last known state is shown with a warning, unlike a board
    /// that never answered, whose states are unknown.
    /// </summary>
    public static FakeRelayBoard LostContact(int relayCount = 8, int inputCount = 1)
    {
        var board = new FakeRelayBoard(relayCount, connected: true, inputCount);
        board.SetConnected(false);
        return board;
    }

    public event EventHandler<BoardState>? StateChanged;

    public event EventHandler<BoardState>? AnalogChanged;

    public event EventHandler<BoardState>? OwnRulesChanged;

    public event EventHandler<BoardState>? PowerOnChanged;

    /// <summary>
    /// Whether anything listens to its state, readings, rules or states after a power cut, e.g. to tell a subscription
    /// that was let go.
    /// </summary>
    public bool HasListeners => StateChanged is not null || AnalogChanged is not null || OwnRulesChanged is not null || PowerOnChanged is not null;

    /// <summary>
    /// When set, every status the board reports while connected carries this clock's time as its contact time, as a
    /// real board's does; otherwise it keeps the time it started with.
    /// </summary>
    public TimeProvider? Time { get; set; }

    /// <summary>What it has; <see cref="SetInputCount"/> changes its inputs, as a board that says its count does.</summary>
    public BoardCapabilities Capabilities { get; private set; }

    /// <summary>
    /// How many inputs it says it has now, as a Shelly does at each connection
    /// (<see cref="BoardCapabilities.InputCountFromBoard"/>). Reports nothing by itself: the next state comes with it.
    /// </summary>
    public void SetInputCount(int count)
    {
        Capabilities = Capabilities with { InputCount = count, InputCountFromBoard = true };
    }

    /// <summary>
    /// The board can't tell these inputs any more, e.g. their setting was changed on a Shelly
    /// (<see cref="BoardState.UnknownInputs"/>), or can tell them all again with none; it reports it.
    /// </summary>
    public void SetUnknownInputs(ChannelMask inputs)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { UnknownInputs = inputs, Inputs = _state.Inputs.Except(inputs) });
        }

        StateChanged?.Invoke(this, state);
    }

    public BoardState State
    {
        get
        {
            BoardState state;
            lock (_lock)
            {
                state = _state;
            }

            if (_ownRead.Value && Interlocked.Exchange(ref _afterStateRead, null) is { } after)
            {
                after();
            }

            return state;
        }
    }

    /// <summary>
    /// Runs once, after the next read of <see cref="State"/> by the test, or by what it calls, took the state and before
    /// it returns it: a status that comes just after the state was read, e.g. <see cref="SetRelay"/>. A background
    /// service's read doesn't count.
    /// </summary>
    public Action? AfterStateRead
    {
        get => Volatile.Read(ref _afterStateRead);
        set
        {
            _ownRead.Value = true;
            Volatile.Write(ref _afterStateRead, value);
        }
    }

    public Task<ChannelMask> TurnOnAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        ThrowIfCancelled(cancellationToken);
        return SwitchAsync(relays, on: true);
    }

    /// <summary>
    /// When set, a command whose token is already cancelled throws <see cref="OperationCanceledException"/> and doesn't
    /// reach the board, as a real board's client does. Otherwise commands don't look at their token.
    /// </summary>
    public bool ThrowWhenCancelled { get; set; }

    private void ThrowIfCancelled(CancellationToken cancellationToken)
    {
        if (ThrowWhenCancelled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Relays the board refuses, as one that switches a relay per request can: they stay as they are and aren't among
    /// the relays a command returns. A command that has only these fails, as on a real board.
    /// </summary>
    public ChannelMask Refuse { get; set; }

    /// <summary>
    /// Relays the board switches and reports, but leaves out of the relays a command returns, as one whose answer for
    /// them couldn't be read although they did switch. A command that has only these switches them, reports them and
    /// then fails, as a real board's client does: the read after it shows what switched.
    /// </summary>
    public ChannelMask Unconfirmed { get; set; }

    /// <summary>
    /// When set, the next command switches the relays but reports nothing and throws
    /// <see cref="BoardNotConnectedException"/>, as a board whose answer was lost or unreadable after it switched. The
    /// change shows on the next <see cref="RefreshAsync"/>.
    /// </summary>
    public bool SwitchSilentlyThenFail { get; set; }

    /// <summary>
    /// When set, commands switch the relays but the board reports nothing until <see cref="ReleaseStatus"/>, like a
    /// board whose status is still on its way: <see cref="State"/> keeps showing the relays as they were.
    /// </summary>
    public bool HoldStatus { get; set; }

    private ChannelMask? _heldRelays;

    /// <summary>Reports the relays the held commands switched, and stops holding.</summary>
    public void ReleaseStatus()
    {
        BoardState state;
        lock (_lock)
        {
            HoldStatus = false;
            state = _state = Stamp(_state with { Relays = _heldRelays ?? _state.Relays });
            _heldRelays = null;
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>
    /// Runs after a command switched the relays and the board reported it, before the command returns: something else
    /// the app does while the caller hasn't saved what it did yet.
    /// </summary>
    public Func<Task>? AfterSwitch { get; set; }

    /// <summary>As <see cref="AfterSwitch"/>, but after an OFF only, so it knows the command that ran it.</summary>
    public Func<Task>? AfterOff { get; set; }

    /// <summary>
    /// Runs before an ON reaches the board, e.g. to hold it on its way (a slow request) while something else happens.
    /// </summary>
    public Func<Task>? BeforeOn { get; set; }

    /// <summary>As <see cref="BeforeOn"/>, before an OFF reaches the board.</summary>
    public Func<Task>? BeforeOff { get; set; }

    /// <summary>
    /// When set, OFF commands are accepted but change nothing, like a relay that won't drop. They return the relays as
    /// any command does: without <see cref="Refuse"/> and <see cref="Unconfirmed"/>.
    /// </summary>
    public bool IgnoreOff { get; set; }

    /// <summary>When set, the next OFF throws <see cref="BoardNotConnectedException"/>, as if the connection had just dropped.</summary>
    public bool FailNextOff { get; set; }

    public Task<ChannelMask> TurnOffAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        if (FailNextOff)
        {
            FailNextOff = false;
            throw new BoardNotConnectedException();
        }

        ThrowIfCancelled(cancellationToken);
        return SwitchAsync(relays, on: false);
    }

    /// <summary>The pulses sent: the relays and how long, in order.</summary>
    public IReadOnlyList<(ChannelMask Relays, TimeSpan Length)> Pulses
    {
        get
        {
            lock (_lock)
            {
                return [.. _pulses];
            }
        }
    }

    private readonly List<(ChannelMask Relays, TimeSpan Length)> _pulses = [];

    /// <summary>
    /// Turns the relays on, as a board's pulse does; <see cref="EndPulsesAsync"/> turns them off again, as the board does
    /// by itself once the time is up. Only on a board made with a pulse.
    /// </summary>
    public async Task<ChannelMask> PulseAsync(ChannelMask relays, TimeSpan length, CancellationToken cancellationToken = default)
    {
        if (Capabilities.Pulse is not { } pulse)
        {
            throw new NotSupportedException("This board can't pulse a relay.");
        }

        if (!pulse.CanDo(length))
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The board can't pulse for that long.");
        }

        ThrowIfCancelled(cancellationToken);
        var taken = await SwitchAsync(relays, on: true);
        lock (_lock)
        {
            _pulses.Add((taken, length));
        }

        return taken;
    }

    /// <summary>The board's own end of every pulse sent: their relays go off, and the board reports it.</summary>
    public async Task EndPulsesAsync()
    {
        ChannelMask relays;
        lock (_lock)
        {
            relays = _pulses.Aggregate(ChannelMask.None, (all, p) => all | p.Relays);
        }

        await SwitchAsync(relays, on: false);
    }

    /// <summary>When set, status requests go out but the board never answers them.</summary>
    public bool IgnoreRefresh { get; set; }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        if (IgnoreRefresh)
        {
            return Task.CompletedTask;
        }

        lock (_lock)
        {
            // While a status is held, what it reports is still from before.
            _state = HoldStatus ? _state : Stamp(_state);
        }

        StateChanged?.Invoke(this, State);
        return Task.CompletedTask;
    }

    /// <summary>A relay and an input change together, and the board reports both in one status.</summary>
    public void SetRelayAndInput(int relay, int input, bool on)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with
            {
                Relays = on ? _state.Relays | ChannelMask.Of(relay) : _state.Relays.Except(ChannelMask.Of(relay)),
                Inputs = on ? _state.Inputs | ChannelMask.Of(input) : _state.Inputs.Except(ChannelMask.Of(input)),
            });
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>A relay switches at the board, e.g. by its own button or a command that arrived late, and the board reports it.</summary>
    public void SetRelay(int relay, bool on)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { Relays = on ? _state.Relays | ChannelMask.Of(relay) : _state.Relays.Except(ChannelMask.Of(relay)) });
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>An input changes at the board, and the board reports it.</summary>
    public void SetInput(int input, bool on)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { Inputs = on ? _state.Inputs | ChannelMask.Of(input) : _state.Inputs.Except(ChannelMask.Of(input)) });
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>Only the analog readings change, and the board reports them as a reading, not as a state.</summary>
    public void SetAnalog(AnalogReadings readings)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { Analog = readings });
        }

        AnalogChanged?.Invoke(this, state);
    }

    /// <summary>
    /// When set, the board refuses to turn its own rules off, and they stay as they are. As outside
    /// <c>RunCommandAsync</c> on a real board, the refusal is a <see cref="BoardNotConnectedException"/>.
    /// </summary>
    public bool RefuseOwnRules { get; set; }

    /// <summary>
    /// When set, the board takes the rules it is asked to turn off but its state keeps showing them, like a board whose
    /// command didn't change them.
    /// </summary>
    public bool HoldOwnRules { get; set; }

    /// <summary>
    /// When set, a turn-off of its own rules answers this and changes nothing, like a board that took only some of the
    /// units behind them (issue #604); the next state shows what is left.
    /// </summary>
    public OwnRulesTurnOff? OwnRulesAnswer { get; set; }

    /// <summary>How many times the board was asked to turn its own rules off.</summary>
    public int OwnRulesTurnOffs => Volatile.Read(ref _ownRulesTurnOffs);

    private int _ownRulesTurnOffs;

    /// <summary>
    /// Only the board's own rules change, and the board reports them as rules, not as a state. With the rules unknown
    /// (null), <paramref name="keptUnavailable"/> are the relays it last showed it controls by itself
    /// (<see cref="BoardState.KeptUnavailable"/>).
    /// </summary>
    public void SetOwnRules(OwnRules? rules, ChannelMask keptUnavailable = default)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { OwnRules = rules, KeptUnavailable = keptUnavailable });
        }

        OwnRulesChanged?.Invoke(this, state);
    }

    /// <summary>
    /// Turns off the rules it has of those asked (never one it can't turn off), and with them the rules that go with them (<see cref="OwnRules.GoesWith(IEnumerable{OwnRule})"/>),
    /// and reports what is left, as a board that reads its rules does. Returns only the rules asked. Only on a board made
    /// with an ability that turns them off.
    /// </summary>
    public Task<OwnRulesTurnOff> TurnOffOwnRulesAsync(IReadOnlyCollection<OwnRule> rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (Capabilities.OwnRules is not { TurnsOff: true })
        {
            throw new NotSupportedException("This board can't turn its own rules off.");
        }

        if (rules.FirstOrDefault(r => r.Relay > Capabilities.RelayCount) is { } outside)
        {
            throw new ArgumentOutOfRangeException(nameof(rules), outside, $"The board has relays 1–{Capabilities.RelayCount}.");
        }

        ThrowIfCancelled(cancellationToken);
        EnsureConnected();
        Interlocked.Increment(ref _ownRulesTurnOffs);
        if (rules.Count == 0)
        {
            return Task.FromResult(OwnRulesTurnOff.None);
        }

        if (RefuseOwnRules)
        {
            throw new BoardNotConnectedException("The board refused to turn its own rules off.");
        }

        if (OwnRulesAnswer is { } answer)
        {
            return Task.FromResult(answer);
        }

        BoardState state;
        OwnRulesTurnOff result;
        lock (_lock)
        {
            var had = _state.OwnRules ?? OwnRules.Empty;
            // Never a rule it can't turn off (OwnRules.CantTurnOff), as the IRelayBoard contract says.
            List<OwnRule> taken = [.. rules.Where(r => had.Contains(r) && had.CanTurnOff(r)).Distinct()];
            if (taken.Count == 0)
            {
                throw new BoardNotConnectedException("The board has none of those rules.");
            }

            // Every unit behind a rule taken goes off, and the rules only those units made go too (OwnRules.GoesWith).
            result = new OwnRulesTurnOff(taken, had.GoesWith(taken), []);
            if (HoldOwnRules)
            {
                return Task.FromResult(result);
            }

            HashSet<OwnRule> gone = [.. taken, .. result.AlsoOff];
            List<OwnRule> left = [.. had.Where(r => !gone.Contains(r))];
            var units = had.Units.Where(u => !u.Any(taken.Contains)).Select(IReadOnlyCollection<OwnRule> (u) => [.. u.Where(left.Contains)]);
            state = _state = Stamp(_state with
            {
                OwnRules = new OwnRules(
                    left,
                    units,
                    had.CantTurnOff.Where(left.Contains),
                    sources: left.SelectMany(r => had.SourcesOf(r).Select(s => KeyValuePair.Create(r, s))),
                    stays: had.Stays.Where(left.Contains)),
            });
        }

        OwnRulesChanged?.Invoke(this, state);
        return Task.FromResult(result);
    }

    /// <summary>Only the relays' states after a power cut change, and the board reports them alone, not as a state.</summary>
    public void SetPowerOn(PowerOnStates? states)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { PowerOn = states });
        }

        PowerOnChanged?.Invoke(this, state);
    }

    private readonly List<(int Relay, PowerOnState State)> _powerOnWrites = [];
    private int _powerOnWritesHeld;

    /// <summary>
    /// When set, the board doesn't take a state after a power cut, and the write throws
    /// <see cref="BoardNotConnectedException"/>, as a board that didn't take it or didn't answer does.
    /// </summary>
    public bool RefusePowerOn { get; set; }

    /// <summary>
    /// When set, the board takes a state after a power cut and reports it, but the write throws
    /// <see cref="BoardNotConnectedException"/> all the same, as a board whose answer was lost does.
    /// </summary>
    public bool LoseAnswerToPowerOn { get; set; }

    /// <summary>
    /// When set, a write of a state after a power cut waits for this task before the board takes it;
    /// <see cref="PowerOnWritesHeld"/> counts the writes that got there.
    /// </summary>
    public Task? HoldPowerOn { get; set; }

    /// <summary>How many writes of a state after a power cut waited for <see cref="HoldPowerOn"/>.</summary>
    public int PowerOnWritesHeld => Volatile.Read(ref _powerOnWritesHeld);

    /// <summary>Each state after a power cut the board took, in order.</summary>
    public IReadOnlyList<(int Relay, PowerOnState State)> PowerOnWrites
    {
        get
        {
            lock (_lock)
            {
                return [.. _powerOnWrites];
            }
        }
    }

    /// <summary>
    /// Sets one relay's state after a power cut and reports it, as a board that reads it back does. Only on a board made
    /// with the ability.
    /// </summary>
    public Task SetPowerOnAsync(int relay, PowerOnState state, CancellationToken cancellationToken = default)
    {
        if (Capabilities.PowerOn is not { } ability)
        {
            throw new NotSupportedException("This board can't set its relays' state after a power cut.");
        }

        Capabilities.Relay(relay);
        if (!ability.Has(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "The board hasn't that state.");
        }

        ThrowIfCancelled(cancellationToken);
        EnsureConnected();
        if (HoldPowerOn is { } hold)
        {
            return HeldAsync(hold);
        }

        TakePowerOn(relay, state, ability);
        return Task.CompletedTask;

        async Task HeldAsync(Task held)
        {
            Interlocked.Increment(ref _powerOnWritesHeld);
            await held.WaitAsync(cancellationToken);
            TakePowerOn(relay, state, ability);
        }
    }

    // The board takes the state, or refuses it, and reports it.
    private void TakePowerOn(int relay, PowerOnState state, PowerOnAbility ability)
    {
        if (RefusePowerOn)
        {
            throw new BoardNotConnectedException("The board didn't take the state after a power cut.");
        }

        PowerOnStates states;
        lock (_lock)
        {
            _powerOnWrites.Add((relay, state));
            PowerOnState?[] now = _state.PowerOn is { } known ? [.. known] : new PowerOnState?[Capabilities.RelayCount];
            if (ability.PerRelay)
            {
                now[relay - 1] = state;
            }
            else
            {
                Array.Fill(now, state);
            }

            states = new PowerOnStates(now);
        }

        SetPowerOn(states);
        if (LoseAnswerToPowerOn)
        {
            throw new BoardNotConnectedException("The board's answer was lost.");
        }
    }

    /// <summary>The board's state is forgotten, as a client does when its address changes: nothing is known.</summary>
    public void Forget()
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = new BoardState(false, ChannelMask.None, ChannelMask.None, null);
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>The board refuses the connection on purpose, or no longer says why, and its client reports it.</summary>
    public void SetProblem(ConnectionProblem? problem)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = _state with { Problem = problem };
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>The connection opens or ends, and the board reports it, as a real board's client does.</summary>
    public void SetConnected(bool connected)
    {
        BoardState state;
        lock (_lock)
        {
            state = _state = Stamp(_state with { IsConnected = connected });
        }

        StateChanged?.Invoke(this, state);
    }

    /// <summary>
    /// Every ON or OFF command that reached the board while it was connected, refused ones included: its relays and
    /// whether ON, in order. Pulses are in <see cref="Pulses"/>.
    /// </summary>
    public IReadOnlyList<(ChannelMask Relays, bool On)> Sent
    {
        get
        {
            lock (_lock)
            {
                return [.. _sent];
            }
        }
    }

    private readonly List<(ChannelMask Relays, bool On)> _sent = [];

    private async Task<ChannelMask> SwitchAsync(ChannelMask relays, bool on)
    {
        if (on && BeforeOn is { } before)
        {
            await before();
        }

        if (!on && BeforeOff is { } beforeOff)
        {
            await beforeOff();
        }

        EnsureConnected();
        if (!Capabilities.AllRelays.ContainsAll(relays))
        {
            throw new ArgumentOutOfRangeException(nameof(relays), relays, $"The board has relays 1–{Capabilities.RelayCount}.");
        }

        lock (_lock)
        {
            _sent.Add((relays, on));
        }

        // Refused relays stay as they are: a command with only these fails before it switches anything.
        var taken = relays.Except(Refuse);
        if (!relays.IsEmpty && taken.IsEmpty)
        {
            throw new BoardNotConnectedException("The board refused the command.");
        }

        if (!on && IgnoreOff)
        {
            return Confirmed(relays, taken);
        }

        BoardState state;
        lock (_lock)
        {
            if (HoldStatus)
            {
                var held = _heldRelays ?? _state.Relays;
                _heldRelays = on ? held | taken : held.Except(taken);
                return Confirmed(relays, taken);
            }

            state = _state = Stamp(_state with { Relays = on ? _state.Relays | taken : _state.Relays.Except(taken) });
        }

        if (SwitchSilentlyThenFail)
        {
            SwitchSilentlyThenFail = false;
            throw new BoardNotConnectedException("The board's answer couldn't be read.");
        }

        StateChanged?.Invoke(this, state);
        if (AfterSwitch is { } after)
        {
            await after();
        }

        if (!on && AfterOff is { } afterOff)
        {
            await afterOff();
        }

        return Confirmed(relays, taken);
    }

    // The relays a command returns: those it took, less the unconfirmed. A command that switched only unconfirmed
    // relays fails, as on a real board, whose client can't tell that anything switched.
    private ChannelMask Confirmed(ChannelMask relays, ChannelMask taken)
    {
        var confirmed = taken.Except(Unconfirmed);
        if (!relays.IsEmpty && confirmed.IsEmpty)
        {
            throw new BoardNotConnectedException("The board's answers couldn't be read.");
        }

        return confirmed;
    }

    private void EnsureConnected()
    {
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }
    }

    private BoardState Stamp(BoardState state)
    {
        return Time is { } time && state.IsConnected ? state with { LastContactUtc = time.GetUtcNow() } : state;
    }
}
