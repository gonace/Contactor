using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// Talks to a device that runs Tasmota over HTTP (<see cref="TasmotaApi"/>): one <c>GET /cm?cmnd=…</c> per command,
/// with the password in the query when there is one. Polls <c>State</c> through <see cref="BoardPoller{TReading}"/> and
/// switches one relay per <c>Power&lt;x&gt; On</c> or <c>Off</c>. One request at a time (the poller sees to it).
/// Commands are never queued: without a connection they fail at once with <see cref="BoardNotConnectedException"/>, a
/// poll under way gives way to them, and the device's state right after them is reported at once.
/// <para>
/// Every new connection asks <c>State</c> and refuses, in plain words, a device that has no <c>/cm</c> (not Tasmota) or
/// another number of relays than the chosen entry; a 401 is a password needed or refused. The device counts as
/// connected only once a poll after that answered.
/// </para>
/// <para>
/// What the relays do after a power cut is the device's <c>PowerOnState</c>, one setting for all of them, read at connect
/// and then every <see cref="SettingsInterval"/>: never on every poll, and never in the read that confirms a switch. A
/// read that fails never fails the connect or the poll: it is unknown until the next. <see cref="SetPowerOnAsync"/> sets
/// it with <c>PowerOnState &lt;n&gt;</c>, whose answer is the setting the device kept. The password is never logged or
/// traced.
/// </para>
/// <para>
/// The device's own rules are its timers (<c>Timers</c>), its rule sets (<c>Rule1</c> to <c>Rule3</c>), its
/// <c>Interlock</c> (only asked of a device whose firmware counts two relays or more,
/// <see cref="TasmotaApi.CanAskInterlock"/>), its pulse timers (<c>PulseTime</c>) and its buttons and switches
/// (<c>Gpio 255</c>, then <c>SetOption73</c> with buttons, <c>SetOption114</c> with switches, the topics with either,
/// and <c>SwitchMode0</c> with switches while they aren't detached or their topic reaches the device), read with <c>PowerOnState</c> and in the same way: a read that fails makes them
/// unknown until the next, never fails the connect or the poll.
/// <see cref="TurnOffOwnRulesAsync"/> turns them off, only on a person's press.
/// </para>
/// </summary>
public sealed class TasmotaClient : IPolledBoard<TasmotaStatus>, IDisposable, IAsyncDisposable
{
    /// <summary>How long a request may take before it counts as unanswered.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often a poll reads <c>PowerOnState</c> and the own rules again: Tasmota gives nothing that tells they changed.
    /// </summary>
    public static readonly TimeSpan SettingsInterval = TimeSpan.FromSeconds(60);

    private const int MaxResponseHeadersKilobytes = 8;

    private readonly BoardModel _model;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TasmotaClient> _logger;
    private readonly HttpClient _http;
    private readonly BoardPoller<TasmotaStatus> _poller;

    private BoardEndpoint _endpoint;
    private string _password;
    private TasmotaStatus? _lastTraced;
    private int _wasConnected;

    // Only used under the poller's lock: PowerOnState as last read for the current connection (null for unknown),
    // whether it was read, and when. ConnectAsync and a SetPowerOn start them afresh.
    private PowerOnStates? _powerOn;
    private int? _powerOnValue;
    private bool _powerOnRead;
    private DateTimeOffset _powerOnReadUtc;

    // Only used under the poller's lock: the own rules as last read for the current connection (null for unknown),
    // whether they were read, and when. ConnectAsync and a turn-off start them afresh. Whether the last State allows
    // asking for the interlock (TasmotaApi.CanAskInterlock).
    private TasmotaRules? _rules;
    private bool _rulesRead;
    private DateTimeOffset _rulesReadUtc;
    private bool _canAskInterlock;

    // The reading last reported, to tell whether PowerOn changed when the poller's comparer sees no change.
    private TasmotaStatus? _lastReported;

    public TasmotaClient(IOptions<TasmotaOptions> options, BoardModel model, TimeProvider timeProvider, ILogger<TasmotaClient> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        if (!TasmotaModels.IsTasmota(model))
        {
            throw new ArgumentException($"{model.Name} isn't a Tasmota device.", nameof(model));
        }

        var settings = options.Value;
        if (settings.PollSeconds < 1)
        {
            throw new ArgumentException("Tasmota:PollSeconds must be at least 1.", nameof(options));
        }

        // Fail at start, not on the first connection, if the password can't be taken.
        var password = settings.Password ?? "";
        if (TasmotaModels.CheckPassword(password) is { } error)
        {
            throw new ArgumentException($"Tasmota:Password can't be used: {error}", nameof(options));
        }

        _model = model;
        _password = password;
        _endpoint = new BoardEndpoint(settings.Host, settings.Port);
        _timeProvider = timeProvider;
        _logger = logger;

        // The device is on the local network: never through a proxy. One request per connection: the device's web server
        // serves one client at a time.
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 1,
            MaxResponseHeadersLength = MaxResponseHeadersKilobytes,
            PooledConnectionLifetime = TimeSpan.Zero,

            // A command the app gave up on isn't delivered later.
            ConnectCallback = new TcpBoardLine().ConnectAsync,
        })
        {
            // The requests time out with _timeProvider instead, see GetCoreAsync.
            Timeout = Timeout.InfiniteTimeSpan,
        };

        // A change of the power-on states alone is no state change: it comes as PowerOnChanged.
        _poller = new BoardPoller<TasmotaStatus>(this, timeProvider, TasmotaStatus.StateComparer)
        {
            PollInterval = TimeSpan.FromSeconds(settings.PollSeconds),
        };
    }

    /// <summary>
    /// Raised when the relays change, and when the connection is lost or comes back; not on a poll that changed nothing.
    /// On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<TasmotaState>? StateChanged;

    /// <summary>
    /// Raised when only the relays' states after a power cut changed (<see cref="TasmotaState.PowerOn"/>), not the relays
    /// or the connection, which come as <see cref="StateChanged"/>. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<TasmotaState>? PowerOnChanged;

    /// <summary>
    /// Raised when only the device's own rules changed (<see cref="TasmotaState.OwnRules"/>), not the relays or the
    /// connection, which come as <see cref="StateChanged"/>. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<TasmotaState>? OwnRulesChanged;

    /// <summary>
    /// Every request and answer and every connection step, in plain words. The password never shows. On the poller's
    /// loop or a command's: handlers must be quick.
    /// </summary>
    public event EventHandler<BoardTraceEntry>? Traced;

    /// <summary>The entry it talks to: how many relays the device must have.</summary>
    public BoardModel Model => _model;

    /// <summary>The latest state; refreshed on every poll, so its last contact is always current.</summary>
    public TasmotaState State
    {
        get
        {
            var state = _poller.State;
            return new TasmotaState(state.IsConnected, state.Reading, state.LastContactUtc, state.Problem);
        }
    }

    /// <summary>Where the client connects: <c>Tasmota:Host</c>/<c>Port</c> until <see cref="SetEndpoint"/> moves it.</summary>
    public BoardEndpoint Endpoint => Volatile.Read(ref _endpoint);

    /// <summary>The device's password; empty for none. A secret: never log it.</summary>
    public string Password => Volatile.Read(ref _password);

    /// <summary>Moves to another address at once; nothing happens if it is the same.</summary>
    public void SetEndpoint(BoardEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Endpoint == endpoint)
        {
            return;
        }

        // Another device may be at the new address: nothing is known about it until it answers.
        _poller.Forget(() => Volatile.Write(ref _endpoint, endpoint));
        _logger.EndpointChanged(endpoint.Host, endpoint.Port);
        _poller.Restart();
    }

    /// <summary>
    /// Connects again at once with another password, empty for none; nothing happens if it is the same. Throws
    /// <see cref="ArgumentException"/> for one the app can't take (<see cref="TasmotaModels.CheckPassword"/>).
    /// </summary>
    public void SetPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (TasmotaModels.CheckPassword(password) is { } error)
        {
            throw new ArgumentException(error.ToString(), nameof(password));
        }

        if (Interlocked.Exchange(ref _password, password) == password)
        {
            return;
        }

        _logger.PasswordChanged(password.Length == 0 ? "none" : "set");
        _poller.Restart();
    }

    /// <summary>
    /// A person's "Check again": connects again at once while the device isn't connected, also after it refused the
    /// password, which isn't tried again otherwise. Nothing happens while it is connected.
    /// </summary>
    public void TryAgain()
    {
        _poller.TryAgain();
    }

    /// <summary>Connects and polls until cancelled. Never throws because of the device. Call it once.</summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        return _poller.RunAsync(cancellationToken);
    }

    /// <summary>Turns on the relays in <paramref name="mask"/> (bit 0 = relay 1), one <c>Power&lt;x&gt; On</c> each.</summary>
    public Task<byte> TurnOnAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(mask, on: true, cancellationToken);
    }

    /// <summary>Turns off the relays in <paramref name="mask"/> (bit 0 = relay 1), one <c>Power&lt;x&gt; Off</c> each.</summary>
    public Task<byte> TurnOffAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(mask, on: false, cancellationToken);
    }

    /// <summary>
    /// Sets what every relay does at power on to <paramref name="state"/> with one <c>PowerOnState &lt;n&gt;</c>, as
    /// <paramref name="relay"/>'s page asked: the device has one setting for all of them. Its answer is the setting the
    /// device kept, which the next state shows. Throws <see cref="ArgumentOutOfRangeException"/> for a relay the entry
    /// hasn't or a state the app doesn't set, and <see cref="BoardNotConnectedException"/> without a connection, both
    /// before anything is sent; and <see cref="BoardNotConnectedException"/> when the device didn't take it or didn't
    /// answer.
    /// </summary>
    public async Task SetPowerOnAsync(int relay, PowerOnState state, CancellationToken cancellationToken = default)
    {
        _model.Capabilities.Relay(relay);
        if (_model.Capabilities.PowerOn?.Has(state) != true)
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "Not a state the app sets on a Tasmota device after a power cut.");
        }

        var target = Endpoint;
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        try
        {
            await _poller.RunSwitchesAsync(token => SetPowerOnAndReadAsync(target, state, token), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNoAnswer(ex) || ex is UriFormatException)
        {
            // The poller counted it as a failed poll and reads the device at once.
            throw new BoardNotConnectedException("The Tasmota device didn't answer; the setting may not have been saved.", ex);
        }
        catch (Exception ex) when (IsNotTaken(ex) || ex is BoardRefusedException)
        {
            throw new BoardNotConnectedException($"The Tasmota device didn't take the setting: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Turns off the device's own <paramref name="rules"/>, as a person asked, each unit behind them with its one command
    /// (<see cref="TasmotaRules.Units"/>), which keeps the rest of it: a <see cref="OwnRuleKind.Timer"/> rule is every
    /// armed timer that switches its relay, each disarmed with <c>Timer&lt;x&gt; {"Enable":0}</c>; a
    /// <see cref="OwnRuleKind.Rule"/> rule every rule set that is on, each with <c>Rule&lt;x&gt; 0</c>; an
    /// <see cref="OwnRuleKind.Interlock"/> rule the interlock, with <c>Interlock 0</c>; and an
    /// <see cref="OwnRuleKind.AutoOff"/> or <see cref="OwnRuleKind.AutoOn"/> rule the pulse timer its relay uses, with
    /// <c>PulseTime&lt;x&gt; 0</c>; an <see cref="OwnRuleKind.InputToggle"/> or <see cref="OwnRuleKind.InputEdge"/> rule
    /// every button, with <c>SetOption73 1</c>, and every switch, with <c>SetOption114 1</c>, that makes it: the device
    /// detaches them only all together. The rules are read again first, in the same command, so a timer moved to another
    /// relay since the person saw it isn't touched; a rule nothing makes any more is taken without a request. The rules
    /// are read back after. A rule given twice is taken once. Returns as taken the rules whose every unit the device
    /// turned off, in relay order, with the other rules those units made (<see cref="OwnRulesTurnOff.From"/>): a rule set or the
    /// interlock is behind several relays' rules. Throws <see cref="ArgumentOutOfRangeException"/> for a relay the entry
    /// hasn't or another kind of rule, and <see cref="BoardNotConnectedException"/> without a connection, both before
    /// anything is sent; and <see cref="BoardNotConnectedException"/> when nothing went off. When the device stops
    /// answering partway, nothing more is sent and what it confirmed before that is returned (issue #644).
    /// </summary>
    public async Task<OwnRulesTurnOff> TurnOffOwnRulesAsync(IReadOnlyCollection<OwnRule> rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        List<OwnRule> asked = [];
        foreach (var rule in rules)
        {
            if (rule is null)
            {
                throw new ArgumentException("A rule can't be null.", nameof(rules));
            }

            if (rule.Kind is not (OwnRuleKind.Timer or OwnRuleKind.Rule or OwnRuleKind.Interlock or OwnRuleKind.AutoOff or OwnRuleKind.AutoOn or OwnRuleKind.InputToggle or OwnRuleKind.InputEdge))
            {
                throw new ArgumentOutOfRangeException(nameof(rules), rule.Kind, "A Tasmota device's own rules the app turns off are its timers, rule sets, interlock, pulse timers, buttons and switches, never a shutter's buttons.");
            }

            if (rule.Relay > _model.Capabilities.RelayCount)
            {
                throw new ArgumentOutOfRangeException(nameof(rules), rule.Relay, $"The {_model.Name} has relays 1–{_model.Capabilities.RelayCount} only.");
            }

            if (!asked.Contains(rule))
            {
                asked.Add(rule);
            }
        }

        if (asked.Count == 0)
        {
            return OwnRulesTurnOff.None;
        }

        var target = Endpoint;
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        try
        {
            var taken = new StrongBox<OwnRulesTurnOff>(OwnRulesTurnOff.None);
            await _poller.RunSwitchesAsync(token => TurnOffRulesAndReadAsync(target, asked, taken, token), cancellationToken).ConfigureAwait(false);
            return taken.Value ?? OwnRulesTurnOff.None;
        }
        catch (Exception ex) when (IsNoAnswer(ex) || ex is UriFormatException)
        {
            // The poller counted it as a failed poll and reads the device at once, rules included.
            throw new BoardNotConnectedException("The Tasmota device didn't answer; its own rules may not have been turned off.", ex);
        }
        catch (Exception ex) when (IsNotTaken(ex) || ex is BoardRefusedException)
        {
            throw new BoardNotConnectedException($"The Tasmota device didn't turn its own rules off: {ex.Message}", ex);
        }
    }

    /// <summary>Polls at once; the answer comes as <see cref="StateChanged"/> if anything changed.</summary>
    public void Refresh()
    {
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        _poller.PollNow();
    }

    /// <summary>
    /// Disposes the HTTP client once the poll or command under way has ended (at most the poller's
    /// <see cref="BoardPoller{TReading}.DisposeWait"/>). A command that outlasts the wait throws
    /// <see cref="BoardNotConnectedException"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _poller.DisposeAsync().ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        // The poller first, so no poll or command starts on the HTTP client being disposed.
        _poller.Dispose();
        _http.Dispose();
    }

    async Task IPolledBoard<TasmotaStatus>.ConnectAsync(CancellationToken cancellationToken)
    {
        _powerOn = null;
        _powerOnValue = null;
        _powerOnRead = false;
        _rules = null;
        _rulesRead = false;

        var target = Endpoint;
        var powers = await GetStateAsync(target, routine: false, cancellationToken).ConfigureAwait(false);
        CheckCount(powers);
        _canAskInterlock = TasmotaApi.CanAskInterlock(powers);
        await ReadPowerOnAsync(target, cancellationToken).ConfigureAwait(false);
        await ReadRulesAsync(target, cancellationToken).ConfigureAwait(false);
    }

    async Task<TasmotaStatus> IPolledBoard<TasmotaStatus>.ReadAsync(CancellationToken cancellationToken)
    {
        return await ReadStatusAsync(Endpoint, readSettings: true, cancellationToken).ConfigureAwait(false);
    }

    void IPolledBoard<TasmotaStatus>.OnStateChanged(PolledState<TasmotaStatus> state)
    {
        Volatile.Write(ref _lastReported, state.Reading);
        var wasConnected = Interlocked.Exchange(ref _wasConnected, state.IsConnected ? 1 : 0) == 1;
        if (state.IsConnected && !wasConnected)
        {
            var endpoint = Endpoint;
            _logger.Connected(endpoint.Host, endpoint.Port);
        }

        Raise(StateChanged, state);
    }

    // The comparer leaves out the power-on states and the own rules: one of them changed, or both.
    void IPolledBoard<TasmotaStatus>.OnReadingChanged(PolledState<TasmotaStatus> state)
    {
        var before = Interlocked.Exchange(ref _lastReported, state.Reading);
        if (before is null || before.PowerOn != state.Reading?.PowerOn)
        {
            Raise(PowerOnChanged, state);
        }

        if (before is null || before.OwnRules != state.Reading?.OwnRules)
        {
            Raise(OwnRulesChanged, state);
        }
    }

    void IPolledBoard<TasmotaStatus>.OnStep(BoardPollStep kind, string? detail)
    {
        switch (kind)
        {
            case BoardPollStep.Connecting:
                ForgetLastStatus();
                Trace(BoardTraceDirection.None, $"Connecting to {Endpoint}");
                break;
            case BoardPollStep.Lost:
                ForgetLastStatus();
                _logger.ConnectionLost(detail);
                Trace(BoardTraceDirection.None, $"Connection lost: {detail}", isError: true);
                break;
            case BoardPollStep.Waiting:
                _logger.Reconnecting(detail);
                Trace(BoardTraceDirection.None, $"Trying again in {detail} s");
                break;
            case BoardPollStep.Held:
                _logger.Held();
                Trace(BoardTraceDirection.None, "Not trying again until a new password is saved or a person checks again");
                break;
            case BoardPollStep.Stopped:
                ForgetLastStatus();
                Trace(BoardTraceDirection.None, "The app closed the connection");
                break;
            default:
                break;
        }
    }

    private void Raise(EventHandler<TasmotaState>? handlers, PolledState<TasmotaStatus> state)
    {
        if (handlers is null)
        {
            return;
        }

        var tasmotaState = new TasmotaState(state.IsConnected, state.Reading, state.LastContactUtc, state.Problem);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<TasmotaState>>())
        {
            try
            {
                handler(this, tasmotaState);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the poller or the other subscribers.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }

    // Under the poller's lock: one State.
    private async Task<TasmotaPowers> GetStateAsync(BoardEndpoint target, bool routine, CancellationToken cancellationToken)
    {
        var body = await CallAsync(TasmotaApi.State, routine, target, cancellationToken).ConfigureAwait(false);
        return TasmotaJson.ReadState(body);
    }

    // Refuses, in plain words, a device with another number of relays: nothing is switched on it.
    private void CheckCount(TasmotaPowers powers)
    {
        if (powers.Count != _model.Capabilities.RelayCount)
        {
            throw Refuse(
                string.Create(CultureInfo.InvariantCulture, $"The Tasmota device at this address has {powers.Count} relay{(powers.Count == 1 ? "" : "s")}, not {_model.Capabilities.RelayCount}."),
                new ConnectionProblem(ConnectionProblemKind.WrongModel, _model, TasmotaModels.ModelFor(powers.Count), FoundRelayCount: powers.Count));
        }
    }

    private TasmotaWrongDeviceException Refuse(string message, ConnectionProblem problem)
    {
        Trace(BoardTraceDirection.None, message, isError: true);
        return new TasmotaWrongDeviceException(message, problem);
    }

    // Under the poller's lock: a poll (readSettings), or the read that confirms a switch or a setting, which never reads
    // PowerOnState or the own rules: it carries the last ones, so a group's next step isn't held up.
    private async Task<TasmotaStatus> ReadStatusAsync(BoardEndpoint target, bool readSettings, CancellationToken cancellationToken)
    {
        var powers = await GetStateAsync(target, routine: true, cancellationToken).ConfigureAwait(false);

        // A device whose relays changed while the app runs (another template) is lost, and the connect after it says why.
        CheckCount(powers);
        _canAskInterlock = TasmotaApi.CanAskInterlock(powers);

        if (readSettings && (!_powerOnRead || _timeProvider.GetUtcNow() - _powerOnReadUtc >= SettingsInterval))
        {
            await ReadPowerOnAsync(target, cancellationToken).ConfigureAwait(false);
        }

        if (readSettings && (!_rulesRead || _timeProvider.GetUtcNow() - _rulesReadUtc >= SettingsInterval))
        {
            await ReadRulesAsync(target, cancellationToken).ConfigureAwait(false);
        }

        var status = new TasmotaStatus((byte)powers.On, _powerOn, CurrentOwnRules());
        var routine = Interlocked.Exchange(ref _lastTraced, status) == status;
        Trace(BoardTraceDirection.Received, TasmotaTraceText.Status(status, _model.Capabilities.RelayCount), isRoutine: routine);
        return status;
    }

    // Under the poller's lock: one PowerOnState without a value. Never fails the connect or the poll: only State decides
    // whether the device is there, so a broken settings read can never keep the app from turning a relay off. A read
    // that fails or gives a value the app doesn't set (2, 4, 5) makes every relay's state unknown, until the next read
    // after SettingsInterval. Only a cancelled poll (a command takes its place, or the app stops) ends it without a
    // result.
    private async Task ReadPowerOnAsync(BoardEndpoint target, CancellationToken cancellationToken)
    {
        int? value = null;
        try
        {
            var body = await CallAsync(TasmotaApi.PowerOnStateCommand, routine: true, target, cancellationToken).ConfigureAwait(false);
            value = TasmotaJson.ReadPowerOnState(body);
        }
        catch (Exception ex) when (IsNoAnswer(ex) || IsNotTaken(ex) || ex is UriFormatException)
        {
            Trace(BoardTraceDirection.None, $"Couldn't read what the relays do after a power cut: {ex.Message}", isError: true);
        }

        _powerOn = PowerOnFor(value);
        _powerOnValue = value;
        _powerOnRead = true;
        _powerOnReadUtc = _timeProvider.GetUtcNow();
        Trace(BoardTraceDirection.Received, TasmotaTraceText.PowerOnRead(value), isRoutine: true);
    }

    // Under the poller's lock: the own rules (GetRulesAsync). Never fails the connect or the poll, as PowerOnState: a
    // read that fails makes them unknown until the next read after SettingsInterval. Only a cancelled poll (a command
    // takes its place, or the app stops) ends it without a result.
    private async Task ReadRulesAsync(BoardEndpoint target, CancellationToken cancellationToken)
    {
        try
        {
            _rules = await GetRulesAsync(target, routine: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNoAnswer(ex) || IsNotTaken(ex) || ex is UriFormatException)
        {
            _rules = null;
            Trace(BoardTraceDirection.None, $"Couldn't read the device's own rules: {ex.Message}", isError: true);
        }

        _rulesRead = true;
        _rulesReadUtc = _timeProvider.GetUtcNow();
    }

    // Under the poller's lock: Timers, Rule1 to Rule3 (only Rule1 on a firmware without rules), Interlock (only where
    // TasmotaApi.CanAskInterlock), PulseTime and the buttons and switches (GetInputsAsync), each answer traced. Throws as
    // CallAsync does, and TasmotaProtocolException for an answer that doesn't name what was asked, e.g.
    // {"Command":"Error",…}.
    private async Task<TasmotaRules> GetRulesAsync(BoardEndpoint target, bool routine, CancellationToken cancellationToken)
    {
        var relayCount = _model.Capabilities.RelayCount;
        var timers = TasmotaJson.ReadTimers(await CallAsync(TasmotaApi.TimersCommand, routine, target, cancellationToken).ConfigureAwait(false));
        Trace(BoardTraceDirection.Received, TasmotaTraceText.TimersRead(timers, relayCount), isRoutine: routine);

        List<TasmotaRuleSet> sets = [];
        for (var number = 1; number <= TasmotaApi.MaxRuleSets; number++)
        {
            var body = await CallAsync(TasmotaApi.RuleSet(number), routine, target, cancellationToken).ConfigureAwait(false);
            if (number == 1 && TasmotaJson.IsUnknownCommand(body))
            {
                Trace(BoardTraceDirection.Received, TasmotaTraceText.NoRules, isRoutine: routine);
                break;
            }

            var set = TasmotaJson.ReadRuleSet(body, number) ?? throw NotNamed(TasmotaApi.RuleSet(number), body);
            Trace(BoardTraceDirection.Received, TasmotaTraceText.RuleSetRead(number, set), isRoutine: routine);
            sets.Add(set);
        }

        var interlock = TasmotaInterlock.None;
        if (_canAskInterlock)
        {
            var body = await CallAsync(TasmotaApi.InterlockCommand, routine, target, cancellationToken).ConfigureAwait(false);
            interlock = TasmotaJson.ReadInterlock(body) ?? throw NotNamed(TasmotaApi.InterlockCommand, body);
        }

        Trace(BoardTraceDirection.Received, TasmotaTraceText.InterlockRead(interlock), isRoutine: routine);
        var pulseBody = await CallAsync(TasmotaApi.PulseTimeCommand, routine, target, cancellationToken).ConfigureAwait(false);
        var pulseTimes = TasmotaJson.ReadPulseTimes(pulseBody) ?? throw NotNamed(TasmotaApi.PulseTimeCommand, pulseBody);
        Trace(BoardTraceDirection.Received, TasmotaTraceText.PulseTimesRead(pulseTimes, relayCount), isRoutine: routine);
        var inputs = await GetInputsAsync(target, routine, cancellationToken).ConfigureAwait(false);
        return new TasmotaRules(timers, sets, interlock, pulseTimes, inputs);
    }

    // Under the poller's lock: the buttons and switches on the pins (Gpio 255); with buttons, whether they are detached
    // (SetOption73); with switches, whether they are (SetOption114); with either, the topics (GetTopicsAsync); and with
    // switches, while they aren't detached or their topic reaches the device, their modes (SwitchMode0); and with buttons,
    // the shutters (GetShuttersAsync).
    // Only what is needed is asked. A switch whose mode the firmware doesn't have (above 16) or that the answer leaves
    // out is an answer the app can't read: the rules are unknown, as the Shelly's with an in_mode the docs don't name.
    private async Task<TasmotaInputs> GetInputsAsync(BoardEndpoint target, bool routine, CancellationToken cancellationToken)
    {
        var gpioBody = await CallAsync(TasmotaApi.GpioCommand, routine, target, cancellationToken).ConfigureAwait(false);
        var pins = TasmotaJson.ReadGpio(gpioBody) ?? throw NotNamed(TasmotaApi.GpioCommand, gpioBody);
        Trace(BoardTraceDirection.Received, TasmotaTraceText.InputsRead(pins), isRoutine: routine);
        List<int> buttons = [.. pins.Where(p => p.Kind == TasmotaInputKind.Button).Select(p => p.Number)];
        List<int> switches = [.. pins.Where(p => p.Kind == TasmotaInputKind.Switch).Select(p => p.Number)];

        var buttonsDetached = false;
        if (buttons.Count > 0)
        {
            buttonsDetached = await ReadOptionAsync(TasmotaApi.ButtonsDetachedOption, target, routine, cancellationToken).ConfigureAwait(false);
            Trace(BoardTraceDirection.Received, TasmotaTraceText.ButtonsRead(buttonsDetached), isRoutine: routine);
        }

        var switchesDetached = false;
        IReadOnlyList<int> modes = [];
        if (switches.Count > 0)
        {
            switchesDetached = await ReadOptionAsync(TasmotaApi.SwitchesDetachedOption, target, routine, cancellationToken).ConfigureAwait(false);
            Trace(BoardTraceDirection.Received, TasmotaTraceText.SwitchesRead(switchesDetached), isRoutine: routine);
        }

        var topics = buttons.Count > 0 || switches.Count > 0
            ? await GetTopicsAsync(target, routine, buttons.Count > 0, switches.Count > 0, cancellationToken).ConfigureAwait(false)
            : TasmotaTopics.None;
        if (switches.Count > 0 && (!switchesDetached || topics.SwitchTopicReaches))
        {
            var body = await CallAsync(TasmotaApi.SwitchModesCommand, routine, target, cancellationToken).ConfigureAwait(false);
            modes = TasmotaJson.ReadSwitchModes(body) ?? throw NotNamed(TasmotaApi.SwitchModesCommand, body);
            Trace(BoardTraceDirection.Received, TasmotaTraceText.SwitchModesRead(modes, switches), isRoutine: routine);
            foreach (var number in switches)
            {
                if (number - 1 >= modes.Count || !TasmotaApi.TrySwitchModeRule(modes[number - 1], out _))
                {
                    throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's switch {number} has a SwitchMode the app doesn't know."));
                }
            }
        }

        var shutters = buttons.Count > 0 ? await GetShuttersAsync(target, routine, cancellationToken).ConfigureAwait(false) : TasmotaShutters.None;
        return new TasmotaInputs(buttons, buttonsDetached, switches, switchesDetached, modes, topics) { Shutters = shutters };
    }

    // Under the poller's lock, only with buttons on the pins: the shutters' start relays (ShutterRelay), and for each
    // shutter its buttons (ShutterButton<x>). None while the shutter driver doesn't run ("Unknown"). Only read: the app
    // never sends either with a value. Throws as CallAsync does, and TasmotaProtocolException for an answer it can't read.
    private async Task<TasmotaShutters> GetShuttersAsync(BoardEndpoint target, bool routine, CancellationToken cancellationToken)
    {
        var relayBody = await CallAsync(TasmotaApi.ShutterRelayCommand, routine, target, cancellationToken).ConfigureAwait(false);
        var starts = TasmotaJson.ReadShutterRelays(relayBody);
        List<TasmotaShutter> shutters = [];
        for (var index = 0; index < starts.Count; index++)
        {
            var number = index + 1;
            var command = TasmotaApi.ShutterButton(number);
            var body = await CallAsync(command, routine, target, cancellationToken).ConfigureAwait(false);
            var buttons = TasmotaJson.ReadShutterButtons(body, number) ?? throw NotNamed(command, body);
            shutters.Add(new TasmotaShutter(number, starts[index], buttons));
        }

        var read = new TasmotaShutters(shutters);
        Trace(BoardTraceDirection.Received, TasmotaTraceText.ShuttersRead(read), isRoutine: routine);
        return read;
    }

    // Under the poller's lock: the device's topics (Status); only while a button topic is set and there are buttons, or a
    // switch topic and switches, whether MQTT is on (SetOption3), and only while it is, FullTopic and GroupTopic: what
    // TasmotaTopics.Reaches needs. Throws as CallAsync does, and TasmotaProtocolException for an answer that doesn't name
    // what was asked.
    private async Task<TasmotaTopics> GetTopicsAsync(BoardEndpoint target, bool routine, bool buttons, bool switches, CancellationToken cancellationToken)
    {
        var statusBody = await CallAsync(TasmotaApi.StatusCommand, routine, target, cancellationToken).ConfigureAwait(false);
        var (topic, buttonTopic, switchTopic) = TasmotaJson.ReadStatusTopics(statusBody) ?? throw NotNamed(TasmotaApi.StatusCommand, statusBody);
        bool? mqtt = null;
        var fullTopic = "";
        IReadOnlyList<string> groupTopics = [];
        if ((buttons && TasmotaTopics.IsSet(buttonTopic)) || (switches && TasmotaTopics.IsSet(switchTopic)))
        {
            mqtt = await ReadOptionAsync(TasmotaApi.MqttOption, target, routine, cancellationToken).ConfigureAwait(false);
            if (mqtt == true)
            {
                var fullBody = await CallAsync(TasmotaApi.FullTopicCommand, routine, target, cancellationToken).ConfigureAwait(false);
                fullTopic = TasmotaJson.ReadText(fullBody, TasmotaApi.FullTopicCommand) ?? throw NotNamed(TasmotaApi.FullTopicCommand, fullBody);
                var groupBody = await CallAsync(TasmotaApi.GroupTopicCommand, routine, target, cancellationToken).ConfigureAwait(false);
                groupTopics = TasmotaJson.ReadGroupTopics(groupBody) ?? throw NotNamed(TasmotaApi.GroupTopicCommand, groupBody);
            }
        }

        // Only what the inputs on the pins use: a switch topic on a device without switches makes no rule.
        var topics = new TasmotaTopics(topic, buttons ? buttonTopic : "", switches ? switchTopic : "", mqtt, fullTopic, groupTopics);
        Trace(BoardTraceDirection.Received, TasmotaTraceText.TopicsRead(topics), isRoutine: routine);
        return topics;
    }

    // Under the poller's lock: one SetOption<x> without a value, which changes nothing (CmndSetoptionBase).
    private async Task<bool> ReadOptionAsync(int option, BoardEndpoint target, bool routine, CancellationToken cancellationToken)
    {
        var command = TasmotaApi.SetOption(option);
        var body = await CallAsync(command, routine, target, cancellationToken).ConfigureAwait(false);
        return TasmotaJson.ReadOption(body, option) ?? throw NotNamed(command, body);
    }

    // An answer that doesn't name what the command asked: what the device said instead, when it said something.
    private static TasmotaProtocolException NotNamed(string command, byte[] body)
    {
        var said = TasmotaJson.ReadRefusal(body);
        return new TasmotaProtocolException(said is null
            ? $"The device's answer to {command} isn't one the app can read."
            : $"The device answered {command} with \"{said}\".");
    }

    // Under the poller's lock: the own rules as last read, or null while they are unknown (TasmotaRules.ToOwnRules).
    private OwnRules? CurrentOwnRules()
    {
        return _rules?.ToOwnRules(_model.Capabilities.RelayCount, _powerOnValue);
    }

    // Whether a unit's rule is the rule a person asked to turn off: the same relay and kind. A pulse timer's rule is
    // AutoOff or AutoOn by PowerOnState, which may have changed since: either is the pulse timer.
    private static bool IsAsked(OwnRule asked, OwnRule rule)
    {
        static bool IsPulse(OwnRuleKind kind)
        {
            return kind is OwnRuleKind.AutoOff or OwnRuleKind.AutoOn;
        }

        return asked.Relay == rule.Relay && (asked.Kind == rule.Kind || (IsPulse(asked.Kind) && IsPulse(rule.Kind)));
    }

    // Under the poller's lock: the own rules again, then one command for each unit behind a rule asked, then the status
    // and the rules read back. Puts what went off in taken.
    private async Task<CommandReading<TasmotaStatus>> TurnOffRulesAndReadAsync(BoardEndpoint target, IReadOnlyList<OwnRule> asked, StrongBox<OwnRulesTurnOff> taken, CancellationToken cancellationToken)
    {
        // Another device may be at a new address, unchecked: nothing goes once the address moved or the device was lost.
        EnsureSameDevice(target);

        // Whatever comes of it, the next read reads the rules again.
        _rulesRead = false;
        var relayCount = _model.Capabilities.RelayCount;

        // The rules now: a timer moved to another relay since the person saw them isn't touched. A read that fails ends
        // the command before anything is sent.
        var rules = await GetRulesAsync(target, routine: false, cancellationToken).ConfigureAwait(false);
        _rules = rules;
        var units = rules.Units(relayCount, TasmotaRules.PulseKind(_powerOnValue) ?? OwnRuleKind.AutoOff);
        HashSet<TasmotaRuleUnit> off = [];
        string? refusal = null;
        ExceptionDispatchInfo? unreadable = null;
        var stopped = false;
        foreach (var unit in units.Where(u => u.Rules.Any(r => asked.Any(a => IsAsked(a, r)))))
        {
            var name = UnitName(unit);
            try
            {
                EnsureSameDevice(target);
                var body = await CallAsync(unit.Command, routine: false, target, cancellationToken).ConfigureAwait(false);
                if (IsOff(unit, body))
                {
                    Trace(BoardTraceDirection.Received, OffText(unit));
                    off.Add(unit);
                }
                else
                {
                    var said = TasmotaJson.ReadRefusal(body);
                    var message = $"{name}: {(said is null ? "it is still on" : $"it answered \"{said}\"")}";
                    refusal ??= message;
                    Trace(BoardTraceDirection.None, $"The Tasmota device didn't take the change for {message}", isError: true);
                }
            }
            catch (TasmotaProtocolException ex)
            {
                // An answer that can't be read: the unit may or may not be off. The others still go; the read after them
                // shows the truth.
                var message = $"{name}: {ex.Message}";
                refusal ??= message;
                unreadable ??= ExceptionDispatchInfo.Capture(ex);
                Trace(BoardTraceDirection.None, $"The Tasmota device didn't take the change for {message}", isError: true);
            }
            catch (Exception ex) when (off.Count > 0 && (IsStop(ex) || ex is BoardNotConnectedException))
            {
                // What stops the rest is thrown as it is until something went off. After that, nothing more goes, and
                // what went off is returned (issue #644).
                Trace(BoardTraceDirection.None, $"Stopped at {name}, nothing more sent: {ex.Message}", isError: true);
                stopped = true;
                break;
            }
        }

        // A rule is taken once every unit behind it went off, also when none is behind it any more. A unit that went off
        // may be one of several behind its rule: that rule is partly off.
        List<OwnRule> done = [.. asked
            .Where(a => units.Where(u => u.Rules.Any(r => IsAsked(a, r))).All(off.Contains))
            .OrderBy(r => r.Relay).ThenBy(r => r.Kind)];
        var result = OwnRulesTurnOff.From(done, units.Select(u => ((IReadOnlyCollection<OwnRule>)u.Rules, off.Contains(u))), cantTurnOff: []);
        if (!result.AnyOff)
        {
            unreadable?.Throw();
            throw new BoardRefusedException(refusal!);
        }

        taken.Value = result;
        if (stopped || Endpoint != target)
        {
            // Stopped partway, the read would meet the same. The poller reads at once instead, the rules included.
            return default;
        }

        try
        {
            return new CommandReading<TasmotaStatus>(await ReadStatusAsync(target, readSettings: true, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsNotTaken(ex) || IsNoAnswer(ex))
        {
            // The changes went out; the poller keeps the last state and reads again at once, the rules included.
            return default;
        }
    }

    // A unit in a message: "timer 3", "rule set 1", "the interlock", "pulse timer 2", "the buttons", "the switches".
    private static string UnitName(TasmotaRuleUnit unit)
    {
        return unit.Kind switch
        {
            TasmotaRuleUnitKind.Timer => string.Create(CultureInfo.InvariantCulture, $"timer {unit.Number}"),
            TasmotaRuleUnitKind.RuleSet => string.Create(CultureInfo.InvariantCulture, $"rule set {unit.Number}"),
            TasmotaRuleUnitKind.Interlock => "the interlock",
            TasmotaRuleUnitKind.Buttons => "the buttons",
            TasmotaRuleUnitKind.Switches => "the switches",
            TasmotaRuleUnitKind.ButtonTopic => "the button topic",
            TasmotaRuleUnitKind.SwitchTopic => "the switch topic",
            _ => string.Create(CultureInfo.InvariantCulture, $"pulse timer {unit.Number}"),
        };
    }

    // Whether the answer to a unit's command shows it off: the timer disarmed, the rule set or the interlock off, the
    // pulse timer 0, the buttons or the switches detached. Throws TasmotaProtocolException for an answer that can't be
    // read.
    private static bool IsOff(TasmotaRuleUnit unit, byte[] body)
    {
        return unit.Kind switch
        {
            TasmotaRuleUnitKind.Timer => TasmotaJson.ReadTimer(body, unit.Number) is { Enabled: false },
            TasmotaRuleUnitKind.RuleSet => TasmotaJson.ReadRuleSet(body, unit.Number) is { Enabled: false },
            TasmotaRuleUnitKind.Interlock => TasmotaJson.ReadInterlock(body) is { Enabled: false },
            TasmotaRuleUnitKind.Buttons => TasmotaJson.ReadOption(body, TasmotaApi.ButtonsDetachedOption) == true,
            TasmotaRuleUnitKind.Switches => TasmotaJson.ReadOption(body, TasmotaApi.SwitchesDetachedOption) == true,
            TasmotaRuleUnitKind.ButtonTopic => TasmotaJson.ReadText(body, TasmotaApi.ButtonTopicKey) is { } button && !TasmotaTopics.IsSet(button),
            TasmotaRuleUnitKind.SwitchTopic => TasmotaJson.ReadText(body, TasmotaApi.SwitchTopicKey) is { } switchTopic && !TasmotaTopics.IsSet(switchTopic),
            _ => TasmotaJson.ReadPulseTime(body, unit.Number) == 0,
        };
    }

    // "Timer 3 off", "Rule set 1 off", "Interlock off", "Pulse timer 2 off", "Buttons detached", "Switches detached".
    private static string OffText(TasmotaRuleUnit unit)
    {
        return unit.Kind switch
        {
            TasmotaRuleUnitKind.Timer => TasmotaTraceText.TimerOff(unit.Number),
            TasmotaRuleUnitKind.RuleSet => TasmotaTraceText.RuleSetOff(unit.Number),
            TasmotaRuleUnitKind.Interlock => TasmotaTraceText.InterlockOff,
            TasmotaRuleUnitKind.Buttons => TasmotaTraceText.ButtonsOff,
            TasmotaRuleUnitKind.Switches => TasmotaTraceText.SwitchesOff,
            TasmotaRuleUnitKind.ButtonTopic => TasmotaTraceText.ButtonTopicOff,
            TasmotaRuleUnitKind.SwitchTopic => TasmotaTraceText.SwitchTopicOff,
            _ => TasmotaTraceText.PulseTimeOff(unit.Number),
        };
    }

    // Every relay's state after a power cut, all the same: unknown for a value the app doesn't set.
    private PowerOnStates PowerOnFor(int? value)
    {
        var state = value is { } number ? TasmotaApi.ToPowerOnState(number) : null;
        return new PowerOnStates(Enumerable.Repeat(state, _model.Capabilities.RelayCount));
    }

    // Under the poller's lock: one PowerOnState <n>, whose answer is the setting the device kept, then the relays.
    private async Task<CommandReading<TasmotaStatus>> SetPowerOnAndReadAsync(BoardEndpoint target, PowerOnState state, CancellationToken cancellationToken)
    {
        // Another device may be at a new address, unchecked: nothing goes once the address moved or the device was lost.
        EnsureSameDevice(target);

        // Whatever comes of it, the next poll reads it again.
        _powerOnRead = false;
        var asked = TasmotaApi.ToPowerOnValue(state);
        var body = await CallAsync(TasmotaApi.SetPowerOn(state), routine: false, target, cancellationToken).ConfigureAwait(false);
        var kept = TasmotaJson.ReadPowerOnState(body);
        Trace(BoardTraceDirection.Received, TasmotaTraceText.PowerOnRead(kept));
        if (kept != asked)
        {
            // An answer, which doesn't count toward losing it.
            throw new BoardRefusedException(TasmotaJson.ReadRefusal(body) is { } refusal
                ? $"it answered \"{refusal}\""
                : string.Create(CultureInfo.InvariantCulture, $"it kept PowerOnState {(kept is { } value ? value.ToString(CultureInfo.InvariantCulture) : "unknown")}"));
        }

        _powerOn = PowerOnFor(kept);
        _powerOnValue = kept;
        _powerOnRead = true;
        _powerOnReadUtc = _timeProvider.GetUtcNow();
        if (Endpoint != target)
        {
            return default;
        }

        try
        {
            return new CommandReading<TasmotaStatus>(await ReadStatusAsync(target, readSettings: false, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsNotTaken(ex) || IsNoAnswer(ex))
        {
            // The setting went out; the poller keeps the last state and reads again at once.
            return default;
        }
    }

    private async Task<byte> CommandAsync(byte mask, bool on, CancellationToken cancellationToken)
    {
        if (!_model.Capabilities.AllRelays.ContainsAll(new ChannelMask(mask)))
        {
            throw new ArgumentOutOfRangeException(nameof(mask), mask, $"The {_model.Name} has relays 1–{_model.Capabilities.RelayCount} only.");
        }

        // The address the whole command goes to, read before the state (BoardPoller.Forget): one that moves while it runs
        // gets nothing more (EnsureSameDevice).
        var target = Endpoint;
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        if (mask == 0)
        {
            return 0;
        }

        // A poll under way gives way. The device switches one relay per Power<x>, and the whole mask goes out, as one
        // command on a board that takes a mask would: a group's interlock and "All off" rely on every OFF being sent.
        try
        {
            var taken = new StrongBox<byte>();
            await _poller.RunSwitchesAsync(token => SwitchEachAsync(target, mask, on, taken, token), cancellationToken).ConfigureAwait(false);
            return taken.Value;
        }
        catch (Exception ex) when (IsNoAnswer(ex) || ex is UriFormatException)
        {
            // The poller counted it as a failed poll and reads the device at once, which shows what it did.
            throw new BoardNotConnectedException("The Tasmota device didn't answer; the command may not have been carried out.", ex);
        }
        catch (Exception ex) when (IsNotTaken(ex) || ex is BoardRefusedException)
        {
            // No relay was taken. The poller read the device at once, and counted it as a failed poll unless the device
            // answered for every relay that it didn't switch it (BoardRefusedException): that is an answer.
            throw new BoardNotConnectedException($"The Tasmota device didn't take the command: {ex.Message}", ex);
        }
    }

    // Under the poller's lock. Returns the device's state read after the switches, or none when that read failed, and
    // puts the relays the device took in <paramref name="taken"/>.
    private async Task<CommandReading<TasmotaStatus>> SwitchEachAsync(BoardEndpoint target, byte mask, bool on, StrongBox<byte> taken, CancellationToken cancellationToken)
    {
        if (!await SwitchAsync(target, mask, on, taken, cancellationToken).ConfigureAwait(false))
        {
            // Stopped after some relays were taken: the read would meet the same. The poller reads at once instead.
            return default;
        }

        if (Endpoint != target)
        {
            // Moved after the last switch: the device at the new address says nothing about this command.
            return default;
        }

        try
        {
            return new CommandReading<TasmotaStatus>(await ReadStatusAsync(target, readSettings: false, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsNotTaken(ex) || IsNoAnswer(ex))
        {
            // Never a state the device didn't give: a group would take a made-up "on" as confirmation. The command
            // doesn't fail (what was taken was sent); the poller keeps the last state and reads again at once.
            return default;
        }
    }

    // Under the poller's lock: one Power<x> per relay of the mask. A relay is taken when the answer names it in the state
    // asked; one in the other state (locked with PowerLock, or every relay held on by PowerOnState 4) or not named
    // (Command Error) is refused. Throws when not one was taken. Returns false when it stopped part-way after some were
    // taken (see below), true when every relay of the mask got its request.
    private async Task<bool> SwitchAsync(BoardEndpoint target, byte mask, bool on, StrongBox<byte> taken, CancellationToken cancellationToken)
    {
        string? refusal = null;
        ExceptionDispatchInfo? unreadable = null;
        foreach (var relay in new ChannelMask(mask).Channels)
        {
            // Another device may be at a new address, unchecked: nothing more goes once the address moved or the
            // device was lost, and the command throws, as what the old address took says nothing about the new one.
            EnsureSameDevice(target);

            // No answer stops the rest: the device is gone. A password the device refuses stops the rest too: every
            // other relay would get the same. Before any relay was taken, that is thrown as it is, and the poller counts
            // it. After, the command returns the relays taken (the IRelayBoard contract), and the poller reads the
            // device at once, which counts on its own if it fails too.
            try
            {
                var body = await CallAsync(TasmotaApi.Power(relay, on), routine: false, target, cancellationToken).ConfigureAwait(false);
                if (TasmotaJson.ReadPower(body, relay) is not { } now)
                {
                    var said = TasmotaJson.ReadRefusal(body);
                    var message = string.Create(CultureInfo.InvariantCulture, $"relay {relay}: {(said is null ? "its answer doesn't name the relay" : $"it answered \"{said}\"")}");
                    refusal ??= message;
                    Trace(BoardTraceDirection.None, $"The Tasmota device didn't take the command for {message}", isError: true);
                    continue;
                }

                Trace(BoardTraceDirection.Received, TasmotaTraceText.Switched(relay, on, now), isError: now != on);
                if (now == on)
                {
                    taken.Value |= (byte)(1 << (relay - 1));
                }
                else
                {
                    refusal ??= string.Create(CultureInfo.InvariantCulture, $"relay {relay} stayed {(now ? "on" : "off")}");
                }
            }
            catch (TasmotaProtocolException ex)
            {
                // An answer that can't be read: the relay may or may not have switched. The others still go; the read
                // after them shows the truth.
                var message = string.Create(CultureInfo.InvariantCulture, $"relay {relay}: {ex.Message}");
                refusal ??= message;
                unreadable ??= ExceptionDispatchInfo.Capture(ex);
                Trace(BoardTraceDirection.None, $"The Tasmota device didn't take the command for {message}", isError: true);
            }
            catch (Exception ex) when (taken.Value != 0 && IsStop(ex))
            {
                Trace(BoardTraceDirection.None, string.Create(CultureInfo.InvariantCulture, $"Stopped at relay {relay}, nothing more sent: {ex.Message}"), isError: true);
                return false;
            }
        }

        // Not one relay was taken: the command failed. When the device answered for every relay that it didn't switch
        // it, it answered: that doesn't count toward losing it. An answer that can't be read does.
        if (taken.Value == 0)
        {
            unreadable?.Throw();
            throw new BoardRefusedException(refusal!);
        }

        return true;
    }

    // What stops the rest of a command's mask at the same address: no answer, a password needed or refused, or not the
    // device it was.
    private static bool IsStop(Exception exception)
    {
        return IsNoAnswer(exception) || exception is UriFormatException or TasmotaAccessDeniedException or TasmotaWrongDeviceException;
    }

    /// <summary>
    /// Throws <see cref="BoardNotConnectedException"/> when the address moved from <paramref name="target"/> (another
    /// device may be there now), or when the device counts as lost: nothing more is sent then.
    /// </summary>
    private void EnsureSameDevice(BoardEndpoint target)
    {
        if (Endpoint != target || !_poller.State.IsConnected)
        {
            throw new BoardNotConnectedException("The Tasmota device's address changed, or it was lost: nothing more was sent.");
        }
    }

    // A request that got no answer at all.
    private static bool IsNoAnswer(Exception exception)
    {
        return exception is TimeoutException or HttpRequestException or IOException;
    }

    // The device answered, but couldn't be read, refused the password or isn't the one.
    private static bool IsNotTaken(Exception exception)
    {
        return exception is TasmotaProtocolException or TasmotaAccessDeniedException or TasmotaWrongDeviceException;
    }

    /// <summary>
    /// One command and its answer's body. Throws <see cref="TasmotaAccessDeniedException"/> for a 401 (a password needed
    /// or refused), <see cref="TasmotaWrongDeviceException"/> for a 404 (no <c>/cm</c>: not Tasmota) and
    /// <see cref="TasmotaProtocolException"/> for any other status or an answer too long.
    /// </summary>
    private async Task<byte[]> CallAsync(string command, bool routine, BoardEndpoint target, CancellationToken cancellationToken)
    {
        var password = Password;
        var answer = await GetAsync(TasmotaApi.Target(command, password), TasmotaTraceText.Request(command), routine, target, cancellationToken).ConfigureAwait(false);
        switch (answer.StatusCode)
        {
            case HttpStatusCode.OK:
                return answer.Body;
            case HttpStatusCode.Unauthorized:
                _logger.AccessDenied();
                if (password.Length == 0)
                {
                    const string needed = "The Tasmota device asks for a password. Enter it on the Settings screen.";
                    Trace(BoardTraceDirection.Received, needed, answer.Text, isError: true);
                    throw new TasmotaAccessDeniedException(needed, new ConnectionProblem(ConnectionProblemKind.LoginNeeded, _model));
                }

                const string refused = "The Tasmota device refused the password.";
                Trace(BoardTraceDirection.Received, "Wrong password", answer.Text, isError: true);
                throw new TasmotaAccessDeniedException(refused, new ConnectionProblem(ConnectionProblemKind.LoginRefused, _model));
            case HttpStatusCode.NotFound:
                Trace(BoardTraceDirection.Received, "The device has no /cm", answer.Text, isError: true);
                throw Refuse(
                    "The device at this address doesn't answer Tasmota's commands. Check the address, and that it runs Tasmota.",
                    new ConnectionProblem(ConnectionProblemKind.WrongModel, _model));
            default:
                var message = string.Create(CultureInfo.InvariantCulture, $"The Tasmota device answered {(int)answer.StatusCode}.");
                Trace(BoardTraceDirection.Received, message, answer.Text, isError: true);
                throw new TasmotaProtocolException(message);
        }
    }

    /// <summary>
    /// One GET to the device, with a timeout, and its answer read up to <see cref="TasmotaApi.MaxResponseBytes"/>. Traces
    /// the request, the password hidden; the caller traces the answer, which it knows the meaning of.
    /// </summary>
    private async Task<Answer> GetAsync(string pathAndQuery, string text, bool routine, BoardEndpoint target, CancellationToken cancellationToken)
    {
        Trace(BoardTraceDirection.Sent, text, TasmotaTraceText.RequestBytes(pathAndQuery), isRoutine: routine);
        try
        {
            return await GetCoreAsync(pathAndQuery, target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TasmotaProtocolException or UriFormatException)
        {
            // One failed poll doesn't lose the connection, so it shows here. The message never holds the request target.
            Trace(BoardTraceDirection.None, $"No answer: {ex.Message}", isError: true);
            throw;
        }
    }

    private async Task<Answer> GetCoreAsync(string pathAndQuery, BoardEndpoint target, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://{target}{pathAndQuery}"))
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.ConnectionClose = true;

            // HttpCheckPriviledgedAccess turns away a /cm request whose Referer doesn't start with the device's own
            // name or address, one without a Referer too, unless SetOption128 is 1 (0 by default).
            // The address the app was given is that name or address, so the request names it.
            request.Headers.Referrer = new Uri($"http://{target}/");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > TasmotaApi.MaxResponseBytes)
            {
                throw new TasmotaProtocolException($"The Tasmota device's answer is longer than {TasmotaApi.MaxResponseBytes} bytes.");
            }

            var body = await ReadCappedAsync(response.Content, linked.Token).ConfigureAwait(false);
            return new Answer(response.StatusCode, body, TasmotaTraceText.Answer((int)response.StatusCode, Encoding.UTF8.GetString(body)));
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Tasmota device did not answer within {RequestTimeout.TotalSeconds} s.");
        }
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[TasmotaApi.MaxResponseBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > TasmotaApi.MaxResponseBytes)
            {
                throw new TasmotaProtocolException($"The Tasmota device's answer is longer than {TasmotaApi.MaxResponseBytes} bytes.");
            }

            return buffer[..total];
        }
    }

    // The first status after a new connection always gets a toast.
    private void ForgetLastStatus()
    {
        Volatile.Write(ref _lastTraced, null);
    }

    private void Trace(BoardTraceDirection direction, string text, string? bytes = null, bool isError = false, bool isRoutine = false)
    {
        if (Traced is not { } handlers)
        {
            return;
        }

        var entry = new BoardTraceEntry(_timeProvider.GetUtcNow(), direction, text, bytes, isError, isRoutine);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<BoardTraceEntry>>())
        {
            try
            {
                handler(this, entry);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the poller.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }

    private sealed record Answer(HttpStatusCode StatusCode, byte[] Body, string Text);
}
