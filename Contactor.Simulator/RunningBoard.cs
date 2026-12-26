using System.Globalization;
using Contactor.Boards;
using Contactor.Boards.Denkovi;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;

namespace Contactor.Simulator;

/// <summary>What a line in a board's traffic is.</summary>
public enum TrafficKind
{
    /// <summary>A message from the app to the board.</summary>
    AppToBoard,

    /// <summary>A message from the board to the app.</summary>
    BoardToApp,

    /// <summary>Something done at the board itself, from the page: a relay switched, an input set.</summary>
    AtBoard,

    /// <summary>The app connecting or going away.</summary>
    Connection,
}

/// <summary>One line in a board's traffic on the page.</summary>
/// <param name="Id">Increases by one per line, so the page can tell new ones apart.</param>
/// <param name="Bytes">The message's bytes as text, or null when there is no message.</param>
public sealed record TrafficItem(long Id, DateTimeOffset At, TrafficKind Kind, string Text, string? Bytes, bool IsError);

/// <summary>
/// A simulated board running in the simulator, with its traffic: the latest <see cref="Capacity"/> lines, in memory
/// only. The keep-alive is left out and only counted.
/// </summary>
public sealed class RunningBoard : IAsyncDisposable
{
    public const int Capacity = 100;

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Queue<TrafficItem> _items = new(Capacity);
    private readonly CancellationTokenSource _stopping = new();
    private long _nextId = 1;
    private int _hiddenRoutine;
    private string? _password;

    public RunningBoard(int id, ISimulatedBoard board, string? username, string? password, bool fromSettings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(board);
        Id = id;
        Board = board;
        Username = username;
        _password = username is null ? null : password ?? "";
        FromSettings = fromSettings;
        _time = time;
        Shelly = board is ShellySimulator shelly ? new ShellyControls(shelly, text => Add(TrafficKind.AtBoard, text)) : null;
        SmartDen = board is SmartDenSimulator smartDen ? new SmartDenControls(smartDen, text => Add(TrafficKind.AtBoard, text)) : null;
        Tasmota = board is TasmotaSimulator tasmota ? new TasmotaControls(tasmota, text => Add(TrafficKind.AtBoard, text)) : null;
        Switches = new BoardSwitches(board, text => Add(TrafficKind.AtBoard, text));
        Board.Traced += OnTraced;
        Board.Changed += OnChanged;
    }

    /// <summary>A smartDEN's week schedule controls; null for any other board.</summary>
    public SmartDenControls? SmartDen { get; }

    /// <summary>A Tasmota device's timer controls; null for any other board.</summary>
    public TasmotaControls? Tasmota { get; }

    /// <summary>Raised when the board's state or its traffic changes, from any thread: handlers must be quick.</summary>
    public event EventHandler? Changed;

    /// <summary>Its number in the simulator, for the page.</summary>
    public int Id { get; }

    public ISimulatedBoard Board { get; }

    /// <summary>Its short name on the page, its model's id in capitals, e.g. "VM201" or "SHELLY-2".</summary>
    public string ShortName => Board.Model.Id.ToUpperInvariant();

    /// <summary>The user name it asks for, or null without a login.</summary>
    public string? Username { get; private set; }

    /// <summary>
    /// The login to type in the app, for its card on the page only, e.g. "community private", "password secret" or
    /// "login john / secret"; null without a login. A simulated board's login is no secret, but it is never logged or
    /// put in the traffic.
    /// </summary>
    public string? Login => (Username, _password) switch
    {
        (null, _) or (_, null) => null,
        ("", var password) when Board.Model.LoginHint is { Kind: LoginHintKind.SnmpCommunity } => $"community {password}",
        ("", var password) => $"password {password}",
        (var username, var password) => $"login {username} / {password}",
    };

    /// <summary>The controls for a Shelly's special cases, or null for any other board.</summary>
    public ShellyControls? Shelly { get; }

    /// <summary>The switches for what the board can do wrong: unreachable, hung, a relay refused, and its model's own.</summary>
    public BoardSwitches Switches { get; }

    /// <summary>Started from the settings, so it starts every time; otherwise added on the page.</summary>
    public bool FromSettings { get; }

    /// <summary>The lines, newest first.</summary>
    public IReadOnlyList<TrafficItem> Traffic
    {
        get
        {
            lock (_lock)
            {
                return [.. _items.Reverse()];
            }
        }
    }

    /// <summary>How many keep-alive messages were left out of <see cref="Traffic"/>.</summary>
    public int HiddenRoutine => Volatile.Read(ref _hiddenRoutine);

    public void ClearTraffic()
    {
        lock (_lock)
        {
            _items.Clear();
            _hiddenRoutine = 0;
        }

        RaiseChanged();
    }

    /// <summary>Switches a relay as the board's own button would.</summary>
    public Task SwitchRelayAsync(int relay, bool turnOn)
    {
        // Without power nothing switches, not even the board's own buttons.
        if (Power?.IsPoweredOff == true)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(CultureInfo.InvariantCulture, $"Relay {relay} switched {(turnOn ? "on" : "off")} here"));
        return Board.SwitchRelayAsync(relay, turnOn);
    }

    public Task SetInputAsync(int input, bool closed)
    {
        Add(TrafficKind.AtBoard, string.Create(CultureInfo.InvariantCulture, $"Input {input} {(closed ? "closed" : "opened")} here"));
        return Board.SetInputAsync(input, closed);
    }

    /// <summary>
    /// Sets what an analog input reads, in counts of the board's converter, as a sensor at its terminal would. Nothing
    /// for a count it already reads, or for an input or count the board doesn't have: the page offers only those.
    /// </summary>
    public Task SetAnalogAsync(int input, int counts)
    {
        var analog = Board.State.Analog;
        if (Board.Model.Capabilities.Analog is not { } ability
            || input < 1
            || input > analog.Count
            || counts < 0
            || counts > ability.MaxCounts
            || analog[input - 1] == counts)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(
            CultureInfo.InvariantCulture,
            $"Analog input {input} set to {counts} ({ability.Volts(counts):0.00} V) here"));
        return Board.SetAnalogAsync(input, counts);
    }

    /// <summary>
    /// Turns one relay's own timer on or off, as the board's own web page would; the others stay as they are. Nothing for
    /// a board without timers, or for a relay it doesn't have: the page offers only those.
    /// </summary>
    public Task SetTimerAsync(int relay, bool turnOn)
    {
        if (Power?.IsPoweredOff == true || Board is not ISimulatedBoardTimers timers || relay < 1 || relay > Board.Model.Capabilities.RelayCount)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(
            CultureInfo.InvariantCulture,
            $"The board's own timer for relay {relay} turned {(turnOn ? "on" : "off")} here"));
        return timers.SetTimerAsync(relay, turnOn);
    }

    /// <summary>
    /// Starts a pulse of 5 s or a timer of 1 minute on a VM208's relay, as its own web page would: the relay toggles now
    /// and again when it ends. Nothing for another board, a relay it doesn't have, or while the power is cut.
    /// </summary>
    public Task StartVm208RunAsync(int relay, bool timer)
    {
        if (Power?.IsPoweredOff == true || Board is not Vm208Simulator vm208 || relay < 1 || relay > Vm208Api.RelayCount)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(
            CultureInfo.InvariantCulture,
            $"{(timer ? "A 1-minute timer" : "A 5-second pulse")} started on relay {relay} here"));
        return timer ? vm208.StartTimerAsync(relay, 1) : vm208.StartPulseAsync(relay, 5000);
    }

    /// <summary>
    /// Starts a pulse of 5 s on a VM204's relay, as its own web page's route does (<c>/relay/N/pulse/5</c>): the relay
    /// goes on now and off when it ends, and a pulse already running on it is left as it is. Nothing for another board, a
    /// relay it doesn't have, or while the power is cut.
    /// </summary>
    public Task StartVm204PulseAsync(int relay)
    {
        if (Power?.IsPoweredOff == true || Board is not Vm204Simulator vm204 || relay < 1 || relay > Vm204Api.RelayCount)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(CultureInfo.InvariantCulture, $"A 5-second pulse started on relay {relay} here"));
        return vm204.StartPagePulseAsync(relay, 5);
    }

    /// <summary>
    /// Stores 99:00 in a VM208 relay's schedule, a time the firmware keeps but the app can't read, or with
    /// <paramref name="reset"/> gives the relay the factory schedule back. Nothing for another board, a relay it doesn't
    /// have, or while the power is cut.
    /// </summary>
    public Task SetVm208UnreadableScheduleAsync(int relay, bool reset)
    {
        if (Power?.IsPoweredOff == true || Board is not Vm208Simulator vm208 || relay < 1 || relay > Vm208Api.RelayCount)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(
            CultureInfo.InvariantCulture,
            $"{(reset ? "The factory schedule set" : "99:00 stored")} on relay {relay}'s schedule here"));
        return reset ? vm208.SetAlarmsAsync(relay, Vm208Simulator.FactorySchedule) : vm208.StoreUnrunnableTimeAsync(relay);
    }

    /// <summary>
    /// Sets one relay's control mode, as the board's own tool or web page would; the others stay as they are. Nothing
    /// for a board without modes, or for a relay or mode it doesn't have: the page offers only those.
    /// </summary>
    public Task SetModeAsync(int relay, int mode)
    {
        if (Power?.IsPoweredOff == true || Board is not ISimulatedBoardRelayModes modes || relay < 1 || relay > modes.Modes.Count || mode < 0 || mode >= modes.ModeNames.Count)
        {
            return Task.CompletedTask;
        }

        Add(TrafficKind.AtBoard, string.Create(
            CultureInfo.InvariantCulture,
            $"Relay {relay} set to {modes.ModeNames[mode]} mode here"));
        return modes.SetModeAsync(relay, mode);
    }

    /// <summary>How long the board waits before each answer; null for a board that can't be slow.</summary>
    public TimeSpan? AnswerDelay => (Board as ISimulatedBoardSlowAnswers)?.AnswerDelay;

    /// <summary>Makes the board wait this long before each answer, as a slow board; zero answers at once again.</summary>
    public void SetAnswerDelay(TimeSpan delay)
    {
        if (Board is not ISimulatedBoardSlowAnswers slow || delay < TimeSpan.Zero || slow.AnswerDelay == delay)
        {
            return;
        }

        slow.AnswerDelay = delay;
        Add(TrafficKind.AtBoard, delay == TimeSpan.Zero ? "Answering at once again here" : $"Answering after {Length(delay)} here");
    }

    /// <summary>Whether the board's login can be changed while it runs: a board that has one and can.</summary>
    public bool CanChangeLogin => Board is ISimulatedBoardLogin && Username is not null;

    /// <summary>
    /// Changes the board's login while it runs, as on its own web page: from then on the app's login no longer fits.
    /// Checked as when the board was added; the user name is ignored for a model whose login is a password alone.
    /// Returns null when it is changed, otherwise why not, in words for the page. The password is never logged.
    /// </summary>
    public string? ChangeLogin(string? username, string? password)
    {
        if (Board is not ISimulatedBoardLogin login || Username is null)
        {
            return "The board has no login to change.";
        }

        var passwordOnly = Board.Model.PasswordOnly;
        username = passwordOnly ? "" : username ?? "";
        password ??= "";
        if (password.Length == 0 || (!passwordOnly && username.Length == 0))
        {
            return passwordOnly ? "Write the new password." : "Write the new user name and password.";
        }

        if (SimulatorCatalogue.Find(Board.Model.Id)?.CheckLogin(username, password) is { } error)
        {
            return error;
        }

        try
        {
            login.ChangeLogin(username, password);
        }
        catch (ArgumentException ex)
        {
            // Its words only, without the parameter .NET adds.
            return ex.ParamName is { } name ? ex.Message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal) : ex.Message;
        }

        Username = username;
        _password = password;
        Add(TrafficKind.AtBoard, passwordOnly ? "Password changed here: the app's no longer fits" : $"Login changed here to user {username}: the app's no longer fits");
        return null;
    }

    /// <summary>The board's own rules the page can run now; empty for a board without (or with none on).</summary>
    public IReadOnlyList<SimulatedRule> RunnableRules => (Board as ISimulatedBoardRules)?.RunnableRules ?? [];

    /// <summary>
    /// Runs one of the board's own rules now, as when its time comes: the board switches its relays, and the app sees a
    /// change it didn't ask for. Nothing for a rule that isn't on (any more), or while the power is cut.
    /// </summary>
    public async Task RunRuleAsync(string id)
    {
        if (Board is not ISimulatedBoardRules rules || Power?.IsPoweredOff == true || rules.RunnableRules.All(r => r.Id != id))
        {
            return;
        }

        var rule = rules.RunnableRules.First(r => r.Id == id);
        Add(TrafficKind.AtBoard, $"Run now here: {rule.Name} ({string.Join(", ", rule.Switches.Select(s => string.Create(CultureInfo.InvariantCulture, $"relay {s.Relay} {(s.TurnOn ? "on" : "off")}")))})");
        await rules.RunRuleAsync(id).ConfigureAwait(false);
    }

    /// <summary>The board's power, which the page can cut; null for a board without (none today).</summary>
    public ISimulatedBoardPower? Power => Board as ISimulatedBoardPower;

    /// <summary>
    /// Cuts the board's power for <paramref name="off"/> on the simulator's clock, as a power cut would: the app loses it,
    /// then it comes back with its relays as after a power cut. Ends once the power is back. Nothing while it is cut
    /// already, for a board without power, or for a length that isn't positive.
    /// </summary>
    public Task PowerCutAsync(TimeSpan off)
    {
        return CutAsync(off, string.Create(CultureInfo.InvariantCulture, $"Power cut for {Length(off)} here"));
    }

    /// <summary>Restarts the board: a power cut of <see cref="RestartLength"/>.</summary>
    public Task RestartAsync()
    {
        return CutAsync(RestartLength, "Restarted here");
    }

    /// <summary>How long a restart is without power.</summary>
    public static TimeSpan RestartLength { get; } = TimeSpan.FromSeconds(1);

    private async Task CutAsync(TimeSpan off, string text)
    {
        if (Power is not { } power || power.IsPoweredOff || off <= TimeSpan.Zero || _stopping.IsCancellationRequested)
        {
            return;
        }

        Add(TrafficKind.AtBoard, text);
        await power.CutPowerAsync().ConfigureAwait(false);
        RaiseChanged();
        try
        {
            await Task.Delay(off, _time, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The board was removed or the simulator stops: it stays without power.
            return;
        }

        await power.RestorePowerAsync().ConfigureAwait(false);
        Add(TrafficKind.AtBoard, $"Power back here. {power.AfterPowerCut}");
    }

    // "5 s", "30 s" or "2 min".
    private static string Length(TimeSpan length)
    {
        return length.TotalSeconds % 60 == 0 && length >= TimeSpan.FromMinutes(1)
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)length.TotalMinutes} min")
            : string.Create(CultureInfo.InvariantCulture, $"{length.TotalSeconds:0.###} s");
    }

    public void DropConnections()
    {
        Add(TrafficKind.AtBoard, "Connections dropped here");
        Board.DropConnections();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await Board.DisposeAsync().ConfigureAwait(false);
        Board.Traced -= OnTraced;
        Board.Changed -= OnChanged;
        _stopping.Dispose();
    }

    private void OnTraced(object? sender, BoardTraceEntry entry)
    {
        if (entry.IsRoutine)
        {
            Interlocked.Increment(ref _hiddenRoutine);
            RaiseChanged();
            return;
        }

        var kind = entry.Direction switch
        {
            BoardTraceDirection.Sent => TrafficKind.AppToBoard,
            BoardTraceDirection.Received => TrafficKind.BoardToApp,
            _ => TrafficKind.Connection,
        };
        Add(kind, entry.Text, entry.Bytes, entry.IsError, entry.At);
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        RaiseChanged();
    }

    private void Add(TrafficKind kind, string text, string? bytes = null, bool isError = false, DateTimeOffset? at = null)
    {
        lock (_lock)
        {
            if (_items.Count == Capacity)
            {
                _items.Dequeue();
            }

            _items.Enqueue(new TrafficItem(_nextId++, at ?? _time.GetUtcNow(), kind, text, bytes, isError));
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
