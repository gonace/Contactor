using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// A fake device that runs Tasmota, on a local TCP port: a small HTTP/1.1 server with <c>GET /cm?cmnd=…</c> as Tasmota's
/// firmware v16.0.0 answers it (<c>HandleHttpCommand</c>): <c>State</c>, <c>Power&lt;x&gt;</c>, <c>PowerOnState</c>,
/// <c>Timers</c>, <c>Timer&lt;x&gt;</c>, <c>Rule&lt;x&gt;</c>, <c>Interlock</c>, <c>PulseTime&lt;x&gt;</c>, <c>Gpio</c>,
/// <c>SetOption73</c>, <c>SetOption114</c> and <c>SwitchMode&lt;x&gt;</c>, with 1 to 4 relays, one request per
/// connection, each answer chunked as the device sends it. With a password it answers 401 to a request without the
/// right <c>user</c> and <c>password</c>. Its <c>SetOption26</c>, its <c>PowerOnState</c>, its timers, rule sets,
/// interlock and pulse timers, its buttons and switches (on an ESP8266's pins) and relays locked as with
/// <c>PowerLock</c> can be set "at the device", and an armed timer, a pulse timer, a button or a switch can run now
/// (<see cref="ISimulatedBoardRules"/>); the interlock turns the other relays of a group off when one goes on. After a
/// power cut each relay comes back as its <c>PowerOnState</c> says (<c>SetPowerOnState</c>), the last state taken as saved
/// (<c>SetOption0</c> 1, the default). It never tells the app anything by itself. Used by the tests and, in development,
/// by Contactor.Simulator. It listens on the loopback interface only.
/// </summary>
public sealed class TasmotaSimulator : ISimulatedBoard, ISimulatedBoardRejectConnections, ISimulatedBoardNoAnswer, ISimulatedBoardFailRelays, ISimulatedBoardPower, ISimulatedBoardSlowAnswers, ISimulatedBoardLogin, ISimulatedBoardRules
{
    /// <summary>How long a client may take to send its whole request before the connection is closed.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The <c>Server</c> header the device sends (<c>WSHeaderSend</c>): its firmware and hardware.</summary>
    public const string ServerHeader = "Tasmota/16.0.0 (ESP8266EX)";

    // A request head longer than this isn't one the app sends.
    private const int MaxRequestHeadBytes = 8192;

    // Commands kept for the tests; a long-running simulator keeps only the newest.
    private const int ReceivedKept = 1000;

    // The app shows as connected while it asked something this recently: it opens a connection for every request.
    private static readonly TimeSpan ClientWindow = TimeSpan.FromSeconds(10);

    private readonly BoardModel _model;
    private string _password;
    private int _allowAnyReferer;
    private string _appAddress = "";
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _connections = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _received = new();
    private readonly Lock _lock = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private byte _relays;
    private byte _saved;
    private int _powerOnState = TasmotaApi.PowerOnSaved;
    private string _deviceName = "Tasmota";
    private int _poweredOff;
    private long _answerDelayTicks;
    private DateTimeOffset? _bootedUtc;
    private long _failRelays;
    private int _noAnswer;
    private int _requestCount;
    private int _useIndexes;

    // Under _lock: the timers (Settings->timer) and the switch for all of them (flag3.timers_enable, TIMERS_ENABLED
    // false by default, my_user_config.h); whether the firmware has them (USE_TIMERS).
    private readonly TasmotaSimulatedTimer[] _timers = [.. Enumerable.Range(1, TasmotaApi.MaxTimers).Select(n => new TasmotaSimulatedTimer(n))];
    private bool _timersEnabled;
    private int _hasTimers = 1;

    // Under _lock: the rule sets (Settings->rules), and whether the firmware has them (USE_RULES, on by default); the
    // interlock (flag.interlock, APP_INTERLOCK_MODE false) and its groups (Settings->interlock, the first
    // APP_INTERLOCK_GROUP_1, 0xFF, SettingsDefaultSet2); the pulse timers (Settings->pulse_timer, APP_PULSETIME 0).
    private readonly TasmotaSimulatedRuleSet[] _ruleSets = [.. Enumerable.Range(1, TasmotaApi.MaxRuleSets).Select(n => new TasmotaSimulatedRuleSet(n))];
    private int _hasRules = 1;
    private bool _interlockEnabled;
    private readonly uint[] _interlockGroups = [0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private readonly int[] _pulseTimes = new int[MaxPulseTimers];

    // MAX_PULSETIMERS (tasmota.h).
    private const int MaxPulseTimers = 32;

    // MAX_SWITCHES_SET (tasmota.h): SwitchMode0 lists this many.
    private const int MaxSwitches = 32;

    /// <summary>The most buttons, and the most switches, that can be put on the simulated device's pins.</summary>
    public const int MaxInputs = 4;

    // An ESP8266's pins but the flash pins (FlashPin: 6 to 8 and 11), as Gpio 255 lists them; 17 is the ADC.
    private static readonly int[] Pins = [0, 1, 2, 3, 4, 5, 9, 10, 12, 13, 14, 15, 16, 17];

    // The pins of relays 1 to 4, buttons 1 to 4 and switches 1 to 4, as on a Sonoff 4CH (its relays and buttons); the
    // switches on pins left free.
    private static readonly int[] RelayPins = [12, 5, 4, 15];
    private static readonly int[] ButtonPins = [0, 9, 10, 14];
    private static readonly int[] SwitchPins = [1, 2, 3, 16];

    // Under _lock: the buttons and switches on the pins, bit 0 = Button1 or Switch1; SetOption73 and SetOption114, 0 by
    // default; every switch's mode (Settings->switchmode, SWITCH_MODE TOGGLE by default); whether each switch is closed.
    private uint _buttons;
    private uint _switches;
    private bool _buttonsDetached;
    private bool _switchesDetached;
    private readonly int[] _switchModes = new int[MaxSwitches];
    private uint _switchesClosed;

    // Under _lock: the MQTT settings as by default (my_user_config.h): SetOption3 on (MQTT_USE), FullTopic
    // "%prefix%/%topic%/" (MQTT_FULLTOPIC), GroupTopic1 "tasmotas" (MQTT_GRPTOPIC) and the others empty, ButtonTopic and
    // SwitchTopic "0" (MQTT_BUTTON_TOPIC, MQTT_SWITCH_TOPIC). The running topic is fixed, as Status shows it.
    private bool _mqtt = true;
    private string _fullTopic = "%prefix%/%topic%/";
    private readonly string[] _groupTopics = ["tasmotas", "", "", ""];
    private string _buttonTopic = "0";
    private string _switchTopic = "0";

    // Under _lock: the shutter driver (SetOption80, off by default, SHUTTER_SUPPORT), each shutter's start relay
    // (Settings->shutter_startrelay, 0 for none) and each button's shutter (Settings->shutter_button: 0 for none, else
    // the shutter's number) with its mi flag. Buttons 1 to 4 and shutters 1 to 4, as on an ESP8266 (MAX_SHUTTER_KEYS,
    // MAX_SHUTTERS).
    private bool _shuttersOn;
    private readonly int[] _shutterRelays = new int[MaxShutters];
    private readonly int[] _shutterOfButton = new int[MaxInputs];
    private readonly bool[] _shutterButtonEveryShutter = new bool[MaxInputs];

    /// <summary>The most shutters the simulated device has, as an ESP8266 (<c>MAX_SHUTTERS</c>).</summary>
    public const int MaxShutters = 4;

    /// <summary>The device's running topic, <c>Status</c>'s <c>Topic</c>: <c>tasmota_%06X</c> with the MAC's last digits.</summary>
    public const string Topic = "tasmota_5A1B2C";

    /// <summary>A device with this entry's relays and no password.</summary>
    public TasmotaSimulator(BoardModel model)
        : this(model, null, NullLogger.Instance)
    {
    }

    /// <summary>A device with this entry's relays and this password, or none if it is null or empty.</summary>
    public TasmotaSimulator(BoardModel model, string? password, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(logger);
        if (!TasmotaModels.IsTasmota(model))
        {
            throw new ArgumentException($"{model.Name} isn't a Tasmota device.", nameof(model));
        }

        _model = model;
        _password = password ?? "";
        _logger = logger;
    }

    public event EventHandler? Changed;

    public event EventHandler<BoardTraceEntry>? Traced;

    public BoardModel Model => _model;

    /// <summary>The clock for the traffic's times, the uptime and who counts as connected.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public int Port { get; private set; }

    public bool HasLogin => Volatile.Read(ref _password).Length > 0;

    /// <summary>When true, new connections are closed at once, as if the device were unreachable.</summary>
    public bool RejectConnections { get; set; }

    /// <summary>When true, the device reads every request and answers none, keeping the connection open.</summary>
    public bool NoAnswer
    {
        get => Volatile.Read(ref _noAnswer) != 0;
        set => Volatile.Write(ref _noAnswer, value ? 1 : 0);
    }

    /// <summary>
    /// The relays (bit 0 = relay 1) locked as with <c>PowerLock</c>: a <c>Power&lt;x&gt;</c> for one leaves it as it is,
    /// and the answer names its unchanged state (<c>ExecuteCommandPower</c>: "Only show state. Make no change").
    /// </summary>
    public ulong FailRelays
    {
        get => (ulong)Volatile.Read(ref _failRelays);
        set => Volatile.Write(ref _failRelays, (long)(value & _model.Capabilities.AllRelays.Bits));
    }

    /// <summary>
    /// <c>SetOption26</c>: when true, a device with one relay names it <c>POWER1</c> rather than <c>POWER</c>. Devices with
    /// more relays always use numbers.
    /// </summary>
    public bool UseIndexes
    {
        get => Volatile.Read(ref _useIndexes) != 0;
        set => Volatile.Write(ref _useIndexes, value ? 1 : 0);
    }

    /// <summary>The device's own host name, as <c>State</c> reports it.</summary>
    public const string HostName = "tasmota-5A1B2C-6956";

    /// <summary>
    /// <c>DeviceName</c>, "Device name displayed in the webUI" (docs): <c>FriendlyName1</c>'s default, "Tasmota"
    /// (<c>FRIENDLY_NAME</c>, <c>my_user_config.h</c>; <c>SettingsDefaultSet</c>), until it is set "at the device". The
    /// <c>Status</c> answer has it.
    /// </summary>
    public string DeviceName
    {
        get => Volatile.Read(ref _deviceName);
        set => Volatile.Write(ref _deviceName, value ?? "");
    }

    /// <summary>
    /// The name or address the app reaches the simulator by when it isn't 127.0.0.1, e.g. <c>host.docker.internal</c>:
    /// a real device is reached by its own name or address, which its <c>Referer</c> check takes.
    /// </summary>
    public string AppAddress
    {
        get => Volatile.Read(ref _appAddress);
        set => Volatile.Write(ref _appAddress, (value ?? "").Trim());
    }

    /// <summary>
    /// <c>SetOption128</c>: when true, a command is carried out whatever its <c>Referer</c>. False, as by default, a
    /// command whose <c>Referer</c> doesn't start with "http://" and the device's own name or address (here
    /// <see cref="HostName"/>, <c>127.0.0.1</c> or <see cref="AppAddress"/>) is closed without an answer
    /// (<c>HttpCheckPriviledgedAccess</c>).
    /// </summary>
    public bool AllowAnyReferer
    {
        get => Volatile.Read(ref _allowAnyReferer) != 0;
        set => Volatile.Write(ref _allowAnyReferer, value ? 1 : 0);
    }

    /// <summary>
    /// <c>PowerOnState</c>, 0 to 5: 3 (the default, <c>APP_POWERON_STATE</c>) at start. Set "at the device" with
    /// <see cref="SetPowerOnState"/>, or by the app's command.
    /// </summary>
    public int PowerOnState => Volatile.Read(ref _powerOnState);

    /// <summary>The device's 16 timers, by number, as it keeps them.</summary>
    public IReadOnlyList<TasmotaSimulatedTimer> Timers
    {
        get
        {
            lock (_lock)
            {
                return [.. _timers];
            }
        }
    }

    /// <summary>The switch for all timers (<c>Timers 0</c> or <c>1</c>): off by default (<c>TIMERS_ENABLED</c>).</summary>
    public bool TimersEnabled
    {
        get
        {
            lock (_lock)
            {
                return _timersEnabled;
            }
        }
    }

    /// <summary>
    /// Whether the firmware was built with timers (<c>USE_TIMERS</c>, on by default): without them <c>Timers</c> and
    /// <c>Timer&lt;x&gt;</c> are unknown commands.
    /// </summary>
    public bool HasTimers
    {
        get => Volatile.Read(ref _hasTimers) != 0;
        set
        {
            Volatile.Write(ref _hasTimers, value ? 1 : 0);
            RaiseChanged();
        }
    }

    /// <summary>
    /// Whether the firmware was built with rules (<c>USE_RULES</c>, on by default): without them <c>Rule&lt;x&gt;</c> is
    /// an unknown command.
    /// </summary>
    public bool HasRules
    {
        get => Volatile.Read(ref _hasRules) != 0;
        set
        {
            Volatile.Write(ref _hasRules, value ? 1 : 0);
            RaiseChanged();
        }
    }

    /// <summary>The device's three rule sets, by number, as it keeps them.</summary>
    public IReadOnlyList<TasmotaSimulatedRuleSet> RuleSets
    {
        get
        {
            lock (_lock)
            {
                return [.. _ruleSets];
            }
        }
    }

    /// <summary>Whether the interlock is on (<c>Interlock 1</c>): off by default (<c>APP_INTERLOCK_MODE</c>).</summary>
    public bool InterlockEnabled
    {
        get
        {
            lock (_lock)
            {
                return _interlockEnabled;
            }
        }
    }

    /// <summary>
    /// The interlock's groups as <c>Interlock</c> answers them, each its relays: at first one group with every relay
    /// (<c>APP_INTERLOCK_GROUP_1</c>, 0xFF).
    /// </summary>
    public IReadOnlyList<IReadOnlyList<int>> InterlockGroups
    {
        get
        {
            lock (_lock)
            {
                return InterlockGroupsLocked();
            }
        }
    }

    /// <summary>Every pulse timer's setting, by number (<c>PulseTime&lt;x&gt;</c>): 0 for none, the default.</summary>
    public IReadOnlyList<int> PulseTimes
    {
        get
        {
            lock (_lock)
            {
                return [.. _pulseTimes];
            }
        }
    }

    /// <summary>The buttons on the pins, by number.</summary>
    public IReadOnlyList<int> Buttons
    {
        get
        {
            lock (_lock)
            {
                return Numbers(_buttons);
            }
        }
    }

    /// <summary>The switches on the pins, by number.</summary>
    public IReadOnlyList<int> Switches
    {
        get
        {
            lock (_lock)
            {
                return Numbers(_switches);
            }
        }
    }

    /// <summary>Every switch's <c>SwitchMode</c>, by number: 0 (toggle) for each by default (<c>SWITCH_MODE</c>).</summary>
    public IReadOnlyList<int> SwitchModes
    {
        get
        {
            lock (_lock)
            {
                return [.. _switchModes];
            }
        }
    }

    /// <summary><c>SetOption80</c>: the shutter driver runs. Off by default.</summary>
    public bool ShuttersOn
    {
        get
        {
            lock (_lock)
            {
                return _shuttersOn;
            }
        }
    }

    /// <summary>A shutter's start relay, 0 for none (<c>ShutterRelay&lt;x&gt;</c>).</summary>
    public int ShutterRelay(int shutter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shutter, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(shutter, MaxShutters);
        lock (_lock)
        {
            return _shutterRelays[shutter - 1];
        }
    }

    /// <summary>The shutter a button belongs to, 0 for none.</summary>
    public int ShutterOfButton(int button)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(button, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(button, MaxInputs);
        lock (_lock)
        {
            return _shutterOfButton[button - 1];
        }
    }

    /// <summary><c>SetOption73</c>: every button detached from the relays. Off by default.</summary>
    public bool ButtonsDetached
    {
        get
        {
            lock (_lock)
            {
                return _buttonsDetached;
            }
        }
    }

    /// <summary><c>SetOption114</c>: every switch detached from the relays. Off by default.</summary>
    public bool SwitchesDetached
    {
        get
        {
            lock (_lock)
            {
                return _switchesDetached;
            }
        }
    }

    /// <summary>The topics as the device has them now (<see cref="TasmotaTopics"/>), every one read.</summary>
    public TasmotaTopics Topics
    {
        get
        {
            lock (_lock)
            {
                return TopicsLocked();
            }
        }
    }

    /// <summary>
    /// The armed timers that switch a relay, while the switch for all timers is on (<c>TimerEverySecond</c>), and the
    /// pulse timers that would end now (<c>ExecuteCommandPower</c>, <c>SRC_PULSETIMER</c>): a relay that is on with its
    /// pulse timer set turns off, or with <c>PowerOnState</c> 5 one that is off turns on; as rules the page can run now.
    /// A timer whose action is 3 (a rule, or a blink without rules) isn't: neither is simulated, nor are the rule sets'
    /// rules. Also each button on a pin, a single press, and each switch on a pin, one press for a push-button mode or
    /// one change for the others, while they aren't detached (see <see cref="SwitchRuleLocked"/>).
    /// </summary>
    public IReadOnlyList<SimulatedRule> RunnableRules
    {
        get
        {
            lock (_lock)
            {
                var count = _model.Capabilities.RelayCount;
                var pulseOn = _powerOnState == TasmotaApi.PowerOnPulseTimeOn;
                List<SimulatedRule> pulses = [.. Enumerable.Range(1, count)
                    .Where(r => _pulseTimes[(r - 1) % MaxPulseTimers] > 0 && ((_relays & (1 << (r - 1))) != 0) != pulseOn)
                    .Select(r => new SimulatedRule(PulseRuleId(r), string.Create(CultureInfo.InvariantCulture, $"PulseTime {r}: relay {r} {(pulseOn ? "on" : "off")}"), [new SimulatedRuleSwitch(r, pulseOn)]))];
                // A shutter's button moves its shutter (FUNC_BUTTON_PRESSED), detached or not: the press opens it, its
                // start relay on. Its own relay it doesn't switch.
                var shutterButtons = ShutterButtonsLocked();
                pulses.AddRange(shutterButtons.Where(b => (_buttons & (1u << (b.Button - 1))) != 0).Select(b =>
                {
                    var relay = _shutterRelays[b.Shutter - 1];
                    return new SimulatedRule(ShutterRuleId(b.Button), string.Create(CultureInfo.InvariantCulture, $"Button {b.Button}, shutter {b.Shutter}: a press opens it, relay {relay} on"), [new SimulatedRuleSwitch(relay, true)]);
                }));
                if (!_buttonsDetached)
                {
                    pulses.AddRange(Numbers(_buttons).Where(b => !shutterButtons.Any(s => s.Button == b)).Select(b =>
                    {
                        var relay = TasmotaApi.InputRelay(b, count);
                        var on = (_relays & (1 << (relay - 1))) == 0;
                        return new SimulatedRule(ButtonRuleId(b), string.Create(CultureInfo.InvariantCulture, $"Button {b}: a press toggles relay {relay}"), [new SimulatedRuleSwitch(relay, on)]);
                    }));
                }

                if (!_switchesDetached)
                {
                    pulses.AddRange(Numbers(_switches).Select(n => SwitchRuleLocked(n, throughMqtt: false)).OfType<SimulatedRule>());
                }

                // A detached button or switch whose topic reaches the device: its message comes back through the broker
                // (SendKey), as if the broker were connected. Not detached, the same press goes the same way, already
                // above.
                var topics = TopicsLocked();
                if (_buttonsDetached && topics.ButtonTopicReaches)
                {
                    pulses.AddRange(Numbers(_buttons).Select(b =>
                    {
                        var relay = TasmotaApi.InputRelay(b, count);
                        return new SimulatedRule(MqttButtonRuleId(b), string.Create(CultureInfo.InvariantCulture, $"Button {b}, through MQTT: a press turns relay {relay} on"), [new SimulatedRuleSwitch(relay, true)]);
                    }));
                }

                if (_switchesDetached && topics.SwitchTopicReaches)
                {
                    pulses.AddRange(Numbers(_switches).Where(n => n <= count).Select(n => SwitchRuleLocked(n, throughMqtt: true)).OfType<SimulatedRule>());
                }

                if (!HasTimers || !_timersEnabled)
                {
                    return pulses;
                }

                return [.. _timers.Where(t => t.Enable && t.Action <= 2).Select(t =>
                {
                    var relay = t.Output <= count ? t.Output : 1;
                    var on = t.Action switch
                    {
                        0 => false,
                        1 => true,
                        _ => (_relays & (1 << (relay - 1))) == 0,
                    };
                    var name = t.Action == 2
                        ? string.Create(CultureInfo.InvariantCulture, $"Timer {t.Number}: toggle relay {relay}")
                        : string.Create(CultureInfo.InvariantCulture, $"Timer {t.Number}: relay {relay} {(on ? "on" : "off")}");
                    return new SimulatedRule(TimerRuleId(t.Number), name, [new SimulatedRuleSwitch(relay, on)]);
                }), .. pulses];
            }
        }
    }

    /// <summary>Requests answered since start.</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>
    /// The commands of the requests received, as they arrived (decoded), each with " (with password)" when it had a
    /// password: the newest 1,000. "?" for a request that isn't <c>/cm</c>.
    /// </summary>
    public IReadOnlyList<string> Received => [.. _received];

    /// <summary>Its relays; no inputs. The clients are the addresses that asked something within the last 10 s.</summary>
    public SimulatedBoardState State
    {
        get
        {
            var since = TimeProvider.GetUtcNow() - ClientWindow;
            lock (_lock)
            {
                return new SimulatedBoardState(
                    new ChannelMask(_relays),
                    ChannelMask.None,
                    [.. _clients.Where(c => c.Value >= since).Select(c => c.Key).Order(StringComparer.Ordinal)]);
            }
        }
    }

    public byte Relays
    {
        get
        {
            lock (_lock)
            {
                return _relays;
            }
        }
    }

    /// <summary>How long the board waits, on its own clock, before each answer it sends; zero (the default) answers at once.</summary>
    public TimeSpan AnswerDelay
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _answerDelayTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            Volatile.Write(ref _answerDelayTicks, value.Ticks);
        }
    }

    /// <summary>Whether the power is cut: nothing answers, and every relay is off.</summary>
    public bool IsPoweredOff => Volatile.Read(ref _poweredOff) != 0;

    public string AfterPowerCut => PowerOnState switch
    {
        TasmotaApi.PowerOnOff or TasmotaApi.PowerOnPulseTimeOn => "Every relay comes back off (PowerOnState " + PowerOnState.ToString(CultureInfo.InvariantCulture) + ").",
        TasmotaApi.PowerOnOn or TasmotaApi.PowerOnAlwaysOn => "Every relay comes back on (PowerOnState " + PowerOnState.ToString(CultureInfo.InvariantCulture) + ").",
        TasmotaApi.PowerOnToggle => "Each relay comes back the opposite of before (PowerOnState 2).",
        _ => "Each relay comes back as it was (PowerOnState 3).",
    };

    public void Start(int port = 0)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("The simulator is already started.");
        }

        _bootedUtc = TimeProvider.GetUtcNow();
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_listener, _stopping.Token);
        _logger.SimulatorListening(Port);
    }

    /// <summary>
    /// Sets <c>PowerOnState</c> "at the device", e.g. in its own console: 0 to 5. As the command does, 4 turns every
    /// relay on at once (<c>CmndPowerOnState</c>).
    /// </summary>
    public void SetPowerOnState(int value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TasmotaApi.PowerOnOff);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TasmotaApi.PowerOnPulseTimeOn);
        Change(() => SetPowerOnStateLocked(value));
    }

    /// <summary>Turns the switch for all timers on or off "at the device", as <c>Timers 1</c> or <c>Timers 0</c> in its console.</summary>
    public void SetTimersEnabled(bool enabled)
    {
        ChangeSettings(() => _timersEnabled = enabled);
    }

    /// <summary>
    /// Sets one timer "at the device", as on its own Timers page; its <see cref="TasmotaSimulatedTimer.Number"/> says
    /// which. Only values the firmware keeps: an output of 1 to 16 (one above the relays, as from an older template, is
    /// kept), an action of 0 to 3, a mode of 0 to 2, a time within the day and a window of 0 to 15.
    /// </summary>
    public void SetTimer(TasmotaSimulatedTimer timer)
    {
        ArgumentNullException.ThrowIfNull(timer);
        ArgumentOutOfRangeException.ThrowIfLessThan(timer.Number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Number, TasmotaApi.MaxTimers);
        ArgumentOutOfRangeException.ThrowIfLessThan(timer.Output, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Output, TasmotaApi.MaxTimers);
        ArgumentOutOfRangeException.ThrowIfNegative(timer.Action);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Action, TasmotaApi.MaxTimerAction);
        ArgumentOutOfRangeException.ThrowIfNegative(timer.Mode);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Mode, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(timer.Time);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Time, 1439);
        ArgumentOutOfRangeException.ThrowIfNegative(timer.Window);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer.Window, 15);
        ChangeSettings(() => _timers[timer.Number - 1] = timer);
    }

    /// <summary>
    /// Sets one rule set "at the device", as in its console; its <see cref="TasmotaSimulatedRuleSet.Number"/> says which.
    /// Rules of at most <see cref="TasmotaSimulatedRuleSet.MaxLength"/> characters.
    /// </summary>
    public void SetRuleSet(TasmotaSimulatedRuleSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentOutOfRangeException.ThrowIfLessThan(set.Number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(set.Number, TasmotaApi.MaxRuleSets);
        ArgumentNullException.ThrowIfNull(set.Rules);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(set.Rules.Length, TasmotaSimulatedRuleSet.MaxLength);
        ChangeSettings(() => _ruleSets[set.Number - 1] = set);
    }

    /// <summary>
    /// Turns the interlock on or off "at the device", as <c>Interlock 1</c> or <c>0</c> in its console, and with
    /// <paramref name="groups"/> sets its groups as <c>Interlock 1,2 3,4</c> does. Turning it on turns off every group
    /// that has more than one relay on (<c>SetDevicePower</c>).
    /// </summary>
    public void SetInterlock(bool enabled, IEnumerable<IEnumerable<int>>? groups = null)
    {
        var entry = groups is null ? null : string.Join(' ', groups.Select(g => string.Join(',', g.Select(r => r.ToString(CultureInfo.InvariantCulture)))));
        ChangeSettings(() =>
        {
            if (entry is not null)
            {
                SetInterlockGroupsLocked(entry);
            }

            SetInterlockLocked(enabled);
        });
    }

    /// <summary>
    /// Sets a relay's pulse timer "at the device", as <c>PulseTime&lt;x&gt; &lt;value&gt;</c> in its console: 0 (none) to
    /// 65535.
    /// </summary>
    public void SetPulseTime(int relay, int value)
    {
        _model.Capabilities.Relay(relay);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TasmotaApi.MaxPulseTime);
        ChangeSettings(() => _pulseTimes[(relay - 1) % MaxPulseTimers] = value);
    }

    /// <summary>
    /// Puts a button on its pin, or takes it off, "at the device", as on its Configure Module page: button 1 to
    /// <see cref="MaxInputs"/>, each on its own pin (<c>Gpio 255</c> lists it as <c>Button&lt;x&gt;</c>).
    /// </summary>
    public void SetButton(int number, bool onPin)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, MaxInputs);
        ChangeSettings(() => _buttons = onPin ? _buttons | (1u << (number - 1)) : _buttons & ~(1u << (number - 1)));
    }

    /// <summary>
    /// Puts a switch on its pin, or takes it off, "at the device": switch 1 to <see cref="MaxInputs"/>, open at first.
    /// </summary>
    public void SetSwitch(int number, bool onPin)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, MaxInputs);
        ChangeSettings(() =>
        {
            _switches = onPin ? _switches | (1u << (number - 1)) : _switches & ~(1u << (number - 1));
            _switchesClosed &= ~(1u << (number - 1));
        });
    }

    /// <summary>Sets a switch's <c>SwitchMode</c> "at the device", as <c>SwitchMode&lt;x&gt; &lt;mode&gt;</c> in its console: 0 to 16.</summary>
    public void SetSwitchMode(int number, int mode)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, MaxSwitches);
        ArgumentOutOfRangeException.ThrowIfNegative(mode);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mode, TasmotaApi.MaxSwitchMode);
        ChangeSettings(() => _switchModes[number - 1] = mode);
    }

    /// <summary>Sets <c>SetOption73</c> "at the device": every button detached from the relays, or not.</summary>
    public void SetButtonsDetached(bool detached)
    {
        ChangeSettings(() => _buttonsDetached = detached);
    }

    /// <summary>Sets <c>SetOption114</c> "at the device": every switch detached from the relays, or not.</summary>
    public void SetSwitchesDetached(bool detached)
    {
        ChangeSettings(() => _switchesDetached = detached);
    }

    /// <summary>Sets <c>SetOption80</c> "at the device": the shutter driver on or off.</summary>
    public void SetShuttersOn(bool on)
    {
        ChangeSettings(() => _shuttersOn = on);
    }

    /// <summary>
    /// Sets a shutter's start relay "at the device", as <c>ShutterRelay&lt;x&gt; &lt;relay&gt;</c> in its console: 0 for
    /// none, otherwise a relay with another after it.
    /// </summary>
    public void SetShutterRelay(int shutter, int relay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shutter, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(shutter, MaxShutters);
        ArgumentOutOfRangeException.ThrowIfNegative(relay);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(relay, _model.Capabilities.RelayCount);
        ChangeSettings(() => _shutterRelays[shutter - 1] = relay);
    }

    /// <summary>
    /// Makes a button one of a shutter's buttons "at the device", as <c>ShutterButton&lt;x&gt; &lt;button&gt; up</c> in
    /// its console, or none (<paramref name="shutter"/> 0); <paramref name="everyShutter"/> sets its <c>mi</c> flag.
    /// </summary>
    public void SetShutterButton(int button, int shutter, bool everyShutter = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(button, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(button, MaxInputs);
        ArgumentOutOfRangeException.ThrowIfNegative(shutter);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(shutter, MaxShutters);
        ChangeSettings(() =>
        {
            _shutterOfButton[button - 1] = shutter;
            _shutterButtonEveryShutter[button - 1] = shutter > 0 && everyShutter;
        });
    }

    /// <summary>Sets <c>SetOption3</c> "at the device": MQTT on or off (a real device restarts; the simulator doesn't).</summary>
    public void SetMqtt(bool on)
    {
        ChangeSettings(() => _mqtt = on);
    }

    /// <summary>Sets the stored <c>ButtonTopic</c> "at the device", as typed in its console: <c>""</c> or <c>"0"</c> for none.</summary>
    public void SetButtonTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ChangeSettings(() => _buttonTopic = topic);
    }

    /// <summary>Sets the stored <c>SwitchTopic</c> "at the device", as <see cref="SetButtonTopic"/>.</summary>
    public void SetSwitchTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ChangeSettings(() => _switchTopic = topic);
    }

    /// <summary>Sets <c>FullTopic</c> "at the device", e.g. one without <c>%topic%</c>.</summary>
    public void SetFullTopic(string fullTopic)
    {
        ArgumentNullException.ThrowIfNull(fullTopic);
        ChangeSettings(() => _fullTopic = fullTopic);
    }

    /// <summary>Sets <c>GroupTopic&lt;x&gt;</c> "at the device", 1 to 4; <c>""</c> for none.</summary>
    public void SetGroupTopic(int number, string topic)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, TasmotaApi.MaxGroupTopics);
        ArgumentNullException.ThrowIfNull(topic);
        ChangeSettings(() => _groupTopics[number - 1] = topic);
    }

    /// <summary>
    /// Runs a rule now: an armed timer as when its time comes (<c>TimerEverySecond</c>), which disarms itself unless it
    /// repeats, a pulse timer as when it ends, a button's press or a switch's press or change; each switches its relay as
    /// <c>ExecuteCommandPower</c> would, which leaves a relay locked with <c>PowerLock</c> and, with the interlock on,
    /// turns the others of its group off.
    /// </summary>
    public Task<SimulatedRule?> RunRuleAsync(string id)
    {
        var rule = RunnableRules.FirstOrDefault(r => r.Id == id);
        if (rule is null)
        {
            return Task.FromResult<SimulatedRule?>(null);
        }

        var (relay, on) = (rule.Switches[0].Relay, rule.Switches[0].TurnOn);
        Change(() =>
        {
            if (id.StartsWith("timer-", StringComparison.Ordinal))
            {
                var number = int.Parse(id.AsSpan("timer-".Length), NumberStyles.None, CultureInfo.InvariantCulture);
                var timer = _timers[number - 1];
                _timers[number - 1] = timer with { Enable = timer.Repeat };
            }

            if (id.StartsWith("switch-", StringComparison.Ordinal) || id.StartsWith(MqttSwitchPrefix, StringComparison.Ordinal))
            {
                // A change of the switch's input: it stays as it is now, closed or open, until the next.
                var number = int.Parse(id.AsSpan(id.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture);
                if (IsFlip(_switchModes[number - 1]))
                {
                    _switchesClosed ^= 1u << (number - 1);
                }
            }

            SwitchLocked(relay, on ? 1 : 0);
        });
        RaiseChanged();
        return Task.FromResult<SimulatedRule?>(rule);
    }

    /// <summary>
    /// Switches a relay as the device's own button would (<c>ExecuteCommandPower</c>), and tells the app if anything
    /// changed: never off while <c>PowerOnState</c> is 4, which holds every relay on (<c>SetDevicePower</c>); with the
    /// interlock on, turning one on turns the others of its group off first.
    /// </summary>
    public Task SwitchRelayAsync(int relay, bool turnOn)
    {
        var mask = (byte)_model.Capabilities.Relay(relay).Bits;
        Change(() =>
        {
            if (turnOn)
            {
                Interlock(relay);
            }

            SetRelays(turnOn ? (byte)(_relays | mask) : (byte)(_relays & ~mask));
        });
        return Task.CompletedTask;
    }

    /// <summary>The device has no inputs the app reads.</summary>
    public Task SetInputAsync(int input, bool closed)
    {
        throw new ArgumentOutOfRangeException(nameof(input), input, "This device has no inputs to set.");
    }

    /// <summary>
    /// Changes the password, as a person would with <c>WebPassword</c> while the app runs: the old password is wrong from
    /// now on. Not to or from no password.
    /// </summary>
    public void ChangePassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (!HasLogin)
        {
            throw new InvalidOperationException("The device has no password to change.");
        }

        Volatile.Write(ref _password, password);
    }

    /// <summary>The device's login is a password alone: <paramref name="username"/> is ignored (<see cref="ChangePassword"/>).</summary>
    void ISimulatedBoardLogin.ChangeLogin(string username, string password)
    {
        if (TasmotaModels.CheckPassword(password) is { } error)
        {
            throw new ArgumentException(error.ToString(), nameof(password));
        }

        ChangePassword(password);
    }

    /// <summary>Cuts the power: connections drop, new ones are closed at once and every relay goes off.</summary>
    public Task CutPowerAsync()
    {
        if (Interlocked.Exchange(ref _poweredOff, 1) != 0)
        {
            return Task.CompletedTask;
        }

        DropConnections();
        Change(() => _relays = 0, power: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gives the power back: each relay as <c>PowerOnState</c> says, from the last saved state (<see cref="AfterPowerCut"/>),
    /// and it answers again, its uptime from 0.
    /// </summary>
    public Task RestorePowerAsync()
    {
        if (!IsPoweredOff)
        {
            return Task.CompletedTask;
        }

        Change(
            () =>
            {
                var all = (byte)_model.Capabilities.AllRelays.Bits;
                _relays = _powerOnState switch
                {
                    TasmotaApi.PowerOnOn or TasmotaApi.PowerOnAlwaysOn => all,
                    TasmotaApi.PowerOnToggle => (byte)(~_saved & all),
                    TasmotaApi.PowerOnSaved => _saved,
                    _ => 0,
                };
                _saved = _relays;
                _bootedUtc = TimeProvider.GetUtcNow();
                Volatile.Write(ref _poweredOff, 0);
            },
            power: true);
        return Task.CompletedTask;
    }

    public void DropConnections()
    {
        foreach (var connection in _connections.Keys)
        {
            connection.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        DropConnections();
        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        _listener?.Dispose();
        _stopping.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        List<Task> handlers = [];
        try
        {
            while (true)
            {
                var tcp = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                handlers.RemoveAll(h => h.IsCompleted);
                handlers.Add(HandleConnectionAsync(tcp, cancellationToken));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
        catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped before the loop got to accept.
        }

        await Task.WhenAll(handlers).ConfigureAwait(false);
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        _connections.TryAdd(tcp, 0);
        try
        {
            if (RejectConnections || IsPoweredOff)
            {
                return;
            }

            var remote = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            var isNew = !_clients.ContainsKey(remote);
            _clients[remote] = TimeProvider.GetUtcNow();
            if (isNew)
            {
                RaiseChanged();
            }

            var stream = tcp.GetStream();
            HttpRequest? request;

            // A client that connects and says nothing must not hold a handler until the simulator stops.
            using (var timeout = new CancellationTokenSource(RequestTimeout, TimeProvider))
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            {
                request = await ReadRequestAsync(stream, reading.Token).ConfigureAwait(false);
            }

            if (request is null)
            {
                // Too long, cut short or not HTTP: closed without an answer.
                Trace(BoardTraceDirection.None, "A request the device doesn't understand: connection closed", null, isError: true);
                return;
            }

            if (NoAnswer)
            {
                // Read, never answered: held until the simulator stops or the connection drops.
                Trace(BoardTraceDirection.Sent, "A request the device doesn't answer", TasmotaTraceText.RequestBytes(request.Target));
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return;
            }

            var response = Handle(request);
            if (response.Length == 0)
            {
                // Turned away by the Referer check: the firmware sends nothing, and the connection closes.
                return;
            }

            Interlocked.Increment(ref _requestCount);
            await DelayAnswerAsync(cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away or the simulator is stopping.
        }
        finally
        {
            _connections.TryRemove(tcp, out _);
            tcp.Dispose();
        }
    }

    // The request line, up to the end of its headers; null for a request that is too long, cut short or badly formed. A
    // GET has no body; anything after the headers is left unread.
    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestHeadBytes];
        var length = 0;
        var headEnd = -1;
        while (headEnd < 0)
        {
            if (length >= MaxRequestHeadBytes)
            {
                return null;
            }

            var read = await stream.ReadAsync(buffer.AsMemory(length, MaxRequestHeadBytes - length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            length += read;
            headEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
        }

        var lines = Encoding.Latin1.GetString(buffer, 0, headEnd).Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || parts[1].Length == 0)
        {
            return null;
        }

        var referer = "";
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim().Equals("Referer", StringComparison.OrdinalIgnoreCase))
            {
                referer = line[(colon + 1)..].Trim();
            }
        }

        return new HttpRequest(parts[0], parts[1], referer);
    }

    private byte[] Handle(HttpRequest http)
    {
        var question = http.Target.IndexOf('?', StringComparison.Ordinal);
        var path = question < 0 ? http.Target : http.Target[..question];
        var arguments = question < 0 ? [] : Arguments(http.Target[(question + 1)..]);
        var command = arguments.GetValueOrDefault("cmnd") ?? "";
        var withPassword = arguments.ContainsKey("password");
        var isCommand = path == TasmotaApi.CommandPath && http.Method is "GET" or "POST";
        var text = isCommand && command.Length > 0 ? TasmotaTraceText.Request(command) : $"{TasmotaTraceText.Printable(http.Method)} {TasmotaTraceText.Redact(path)}";
        Trace(BoardTraceDirection.Sent, text, TasmotaTraceText.RequestBytes(http.Target), isRoutine: command.Equals(TasmotaApi.State, StringComparison.OrdinalIgnoreCase));
        _received.Enqueue(isCommand ? command + (withPassword ? " (with password)" : "") : "?");
        while (_received.Count > ReceivedKept && _received.TryDequeue(out _))
        {
        }

        if (!isCommand)
        {
            // HandleNotFound: a plain-text page that repeats the arguments, the password too.
            var page = new StringBuilder("File Not Found\n\nURI: ").Append(path).Append("\nMethod: ").Append(http.Method == "GET" ? "GET" : "POST")
                .Append("\nArguments: ").Append(arguments.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var (name, value) in arguments)
            {
                page.Append(' ').Append(name).Append(": ").Append(value).Append('\n');
            }

            return Respond(HttpStatusCode.NotFound, "text/plain", page.ToString(), "Not found", isError: true);
        }

        // HttpCheckPriviledgedAccess, before the password: the Referer must name the device right after "http://".
        if (!AllowAnyReferer && !NamesThisDevice(http.Referer))
        {
            Trace(BoardTraceDirection.None, "Referer turned away (SetOption128 is 0): connection closed", null, isError: true);
            return [];
        }

        // HandleHttpCommand: with a password set, the user must be WEB_USERNAME and the password the one set.
        var password = Volatile.Read(ref _password);
        if (password.Length > 0
            && !(arguments.GetValueOrDefault("user") == TasmotaApi.Username && arguments.GetValueOrDefault("password") == password))
        {
            return Respond(HttpStatusCode.Unauthorized, "application/json", "{\"WARNING\":\"Need user=<username>&password=<password>\"}", "Wrong password, or none", isError: true);
        }

        if (command.Length == 0)
        {
            return Respond(HttpStatusCode.OK, "application/json", "{\"WARNING\":\"Enter command cmnd=\"}", "No command", isError: true);
        }

        var (answer, answerText, isError) = Execute(command);
        return Respond(HttpStatusCode.OK, "application/json", answer, answerText, isError, isRoutine: command.Equals(TasmotaApi.State, StringComparison.OrdinalIgnoreCase));
    }

    // CommandHandler: the command's name, its index from its trailing digits (1 when none), and its data after the
    // spaces; the payload a number or a word of GetStateNumber's. The answer as /cm gives it.
    private (string Answer, string Text, bool IsError) Execute(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        var type = (space < 0 ? line : line[..space]).ToUpperInvariant();
        var data = space < 0 ? "" : line[(space + 1)..].TrimStart(' ');
        var digits = type.Length;
        while (digits > 0 && char.IsAsciiDigit(type[digits - 1]))
        {
            digits--;
        }

        var hasIndex = digits < type.Length;
        var index = 1;
        if (hasIndex && !int.TryParse(type.AsSpan(digits), NumberStyles.None, CultureInfo.InvariantCulture, out index))
        {
            index = int.MaxValue;
        }

        var name = type[..digits];
        var input = name + (index != 1 ? index.ToString(CultureInfo.InvariantCulture) : "") + (data.Length > 0 ? " " + data : "");
        var payload = Payload(data);
        switch (name)
        {
            case "STATE":
                return (StateJson(), StatusText(), false);
            // CommandHandler gives the payload -99 without a value or for "?", whatever the index, and CmndStatus answers
            // that with the Status object alone; only the index 0 is every part.
            case "STATUS" when index != 0 && data is "" or "?":
                return (StatusJson(), "Status: the device's name", false);
            case "STATUS":
                // Status0 and Status with a value (all, or one part) aren't simulated.
                return (CommandAnswer("Error", input), "Command error", true);

            case "POWER" when index >= 1 && index <= _model.Capabilities.RelayCount:
                return Power(index, payload);
            case "POWERONSTATE":
                if (payload is >= TasmotaApi.PowerOnOff and <= TasmotaApi.PowerOnPulseTimeOn)
                {
                    Change(() => SetPowerOnStateLocked(payload.Value));
                }

                var value = PowerOnState;
                return (string.Create(CultureInfo.InvariantCulture, $"{{\"PowerOnState\":{value}}}"), TasmotaTraceText.PowerOnRead(value), false);
            case "TIMERS" when HasTimers:
                return TimersAnswer(payload);
            case "TIMER" when HasTimers && index >= 1 && index <= TasmotaApi.MaxTimers:
                return TimerAnswer(index, data, payload);
            case "TIMER" when HasTimers:
                // CmndTimer answers nothing for another index: so "Error".
                return (CommandAnswer("Error", input), "Command error", true);
            case "RULE" when HasRules && index >= 1 && index <= TasmotaApi.MaxRuleSets:
                return RuleAnswer(index, data, payload);
            case "RULE" when HasRules:
                // CmndRule answers nothing for an index above 3: so "Error". Rule0 (every rule set) isn't simulated.
                return (CommandAnswer("Error", input), "Command error", true);
            case "INTERLOCK":
                return InterlockAnswer(data, payload);
            case "PULSETIME" when index >= 1 && index <= MaxPulseTimers:
                return PulseTimeAnswer(index, hasIndex, data, payload);
            case "PULSETIME":
                // CmndPulsetime answers nothing for another index: so "Error".
                return (CommandAnswer("Error", input), "Command error", true);
            case "POWER":
                // CmndPower leaves an index the device hasn't alone: nothing answered, so "Error" (Power0 isn't simulated).
                return (CommandAnswer("Error", input), "Command error", true);
            case "GPIO":
                return GpioAnswer();
            case "SETOPTION" when hasIndex && index is TasmotaApi.ButtonsDetachedOption or TasmotaApi.SwitchesDetachedOption or TasmotaApi.MqttOption:
                return SetOptionAnswer(index, input, payload);
            case "BUTTONTOPIC" when !hasIndex:
                return KeyTopicAnswer(button: true, data);
            case "SWITCHTOPIC" when !hasIndex:
                return KeyTopicAnswer(button: false, data);
            case "FULLTOPIC" when !hasIndex && data.Length == 0:
                return ($"{{\"{TasmotaApi.FullTopicCommand}\":\"{TasmotaSimulatedRuleSet.Escape(Topics.FullTopic)}\"}}", "Full topic", false);
            case "GROUPTOPIC" when !hasIndex && data.Length == 0:
                return GroupTopicAnswer();
            case "FULLTOPIC" or "GROUPTOPIC":
                // Setting them, and a group topic by its index, aren't simulated.
                return (CommandAnswer("Error", input), "Command error", true);
            case "SHUTTERRELAY" when ShuttersOn && !hasIndex && data.Length == 0:
                return ShutterRelayAnswer();
            case "SHUTTERBUTTON" when ShuttersOn && hasIndex && index >= 1 && index <= MaxShutters && data.Length == 0:
                return ShutterButtonAnswer(index);
            case "SHUTTERRELAY" or "SHUTTERBUTTON" when ShuttersOn:
                // Setting them, and a shutter the device doesn't have, aren't simulated.
                return (CommandAnswer("Error", input), "Command error", true);
            case "SWITCHMODE" when index >= 0 && index <= MaxSwitches:
                return SwitchModeAnswer(index, payload);
            case "SWITCHMODE":
                // CmndSwitchMode answers nothing for an index above MAX_SWITCHES_SET: so "Error".
                return (CommandAnswer("Error", input), "Command error", true);
            default:
                return (CommandAnswer("Unknown", input), "Unknown command", true);
        }
    }

    // ExecuteCommandPower: 0 off, 1 on, 2 toggle; any other payload, a locked relay (FailRelays) or none only shows the
    // state. The answer is MqttPublishPowerState's {"POWER<x>":"ON"}, after the line of each other relay the interlock
    // turned off first: {"POWER2":"OFF","POWER1":"ON"}.
    private (string Answer, string Text, bool IsError) Power(int relay, int? payload)
    {
        var mask = (byte)(1 << (relay - 1));
        var locked = (FailRelays & mask) != 0;
        var relays = (byte)0;
        List<int> before = [];
        Change(() =>
        {
            before = SwitchLocked(relay, payload);
            relays = _relays;
        });

        var on = (relays & mask) != 0;
        var indexed = UseIndexes || _model.Capabilities.RelayCount > 1;
        var lines = before.Append(relay).Select(r => $"\"{TasmotaApi.PowerKey(r, indexed)}\":\"{((relays & (1 << (r - 1))) != 0 ? TasmotaApi.On : TasmotaApi.Off)}\"");
        var text = locked && payload is 0 or 1 or 2
            ? string.Create(CultureInfo.InvariantCulture, $"Relay {relay} is locked: {(on ? "on" : "off")}")
            : string.Create(CultureInfo.InvariantCulture, $"Relay {relay} {(on ? "on" : "off")}");
        if (before.Count > 0)
        {
            text += ", the interlock turned off " + string.Join(", ", before.Select(r => string.Create(CultureInfo.InvariantCulture, $"relay {r}")));
        }

        return ($"{{{string.Join(",", lines)}}}", text, locked && payload is 0 or 1 or 2);
    }

    // Under _lock: ExecuteCommandPower for one relay, payload 0 off, 1 on, 2 toggle, anything else only the state; a
    // locked relay (FailRelays) only shows its state. With the interlock on, an on (or a toggle of a relay that is off)
    // first turns off each other relay of its group that is on. Those other relays, in order: each has a line in the
    // answer.
    private List<int> SwitchLocked(int relay, int? payload)
    {
        var mask = (byte)(1 << (relay - 1));
        if ((FailRelays & mask) != 0 || payload is not (0 or 1 or 2))
        {
            return [];
        }

        List<int> others = payload == 1 || (payload == 2 && (_relays & mask) == 0) ? Interlock(relay) : [];
        SetRelays(payload switch
        {
            0 => (byte)(_relays & ~mask),
            1 => (byte)(_relays | mask),
            _ => (byte)(_relays ^ mask),
        });
        return others;
    }

    // Under _lock: the interlock before a relay goes on (ExecuteCommandPower): while it is on, each other relay of the
    // first group that holds it and is on is turned off, one locked with PowerLock only shown. Those relays, in order.
    private List<int> Interlock(int relay)
    {
        if (!_interlockEnabled)
        {
            return [];
        }

        var mask = 1u << (relay - 1);
        foreach (var group in _interlockGroups)
        {
            if ((group & mask) == 0)
            {
                continue;
            }

            List<int> others = [.. Enumerable.Range(1, _model.Capabilities.RelayCount)
                .Where(r => r != relay && (group & (1u << (r - 1))) != 0 && (_relays & (1 << (r - 1))) != 0)];
            foreach (var other in others.Where(o => (FailRelays & (1UL << (o - 1))) == 0))
            {
                SetRelays((byte)(_relays & ~(1 << (other - 1))));
            }

            return others;
        }

        return [];
    }

    // CmndRule for Rule1 to Rule3: 0 to 10 switch the rule set, its one-shot or its stop-on-error (0 off, 1 on, 2
    // toggle, plus 4 or 8); "+…" appends after a space, '"' clears, any other text sets its rules; then the rule set as
    // kept. Rules that wouldn't fit uncompressed stay as they were (compression isn't simulated).
    private (string Answer, string Text, bool IsError) RuleAnswer(int index, string data, int? payload)
    {
        if (data.Length > 0)
        {
            ChangeSettings(() =>
            {
                var set = _ruleSets[index - 1];
                if (payload is >= 0 and <= 10)
                {
                    _ruleSets[index - 1] = payload switch
                    {
                        0 or 1 => set with { Enabled = payload == 1 },
                        2 => set with { Enabled = !set.Enabled },
                        4 or 5 => set with { Once = payload == 5 },
                        6 => set with { Once = !set.Once },
                        8 or 9 => set with { StopOnError = payload == 9 },
                        10 => set with { StopOnError = !set.StopOnError },
                        _ => set,
                    };
                }
                else
                {
                    var rules = data[0] == '"' ? "" : data[0] == '+' ? set.Rules + " " + data[1..] : data;
                    if (rules.Length <= TasmotaSimulatedRuleSet.MaxLength)
                    {
                        _ruleSets[index - 1] = set with { Rules = rules };
                    }
                }
            });
        }

        TasmotaSimulatedRuleSet kept;
        lock (_lock)
        {
            kept = _ruleSets[index - 1];
        }

        return (kept.Json, TasmotaTraceText.RuleSetRead(index, new TasmotaRuleSet(index, kept.Enabled, kept.Rules.Length)), false);
    }

    // CmndInterlock: on a device with more than one relay, data with a comma sets the groups and anything else turns the
    // interlock on or off by its payload's lowest bit (-99 for no number: on); then {"Interlock":"ON","Groups":"1,2 3,4"}.
    // On a device with one relay any Interlock, also without data, sets it back to APP_INTERLOCK_MODE (off) and answers
    // {"Interlock":"OFF"} (ResponseCmndStateText).
    private (string Answer, string Text, bool IsError) InterlockAnswer(string data, int? payload)
    {
        if (_model.Capabilities.RelayCount <= 1)
        {
            ChangeSettings(() => _interlockEnabled = false);
            return ($"{{\"{TasmotaApi.InterlockCommand}\":\"{TasmotaApi.Off}\"}}", "Interlock: set back to off, one relay", false);
        }

        if (data.Length > 0)
        {
            Change(() =>
            {
                if (data.Contains(',', StringComparison.Ordinal))
                {
                    SetInterlockGroupsLocked(data);
                }
                else
                {
                    SetInterlockLocked(((payload ?? -99) & 1) == 1);
                }
            });
            RaiseChanged();
        }

        bool enabled;
        IReadOnlyList<IReadOnlyList<int>> groups;
        lock (_lock)
        {
            enabled = _interlockEnabled;
            groups = InterlockGroupsLocked();
        }

        var text = string.Join(' ', groups.Select(g => string.Join(',', g.Select(r => r.ToString(CultureInfo.InvariantCulture)))));
        var json = $"{{\"{TasmotaApi.InterlockCommand}\":\"{(enabled ? TasmotaApi.On : TasmotaApi.Off)}\",\"{TasmotaApi.InterlockGroupsKey}\":\"{text}\"}}";
        return (json, TasmotaTraceText.InterlockRead(new TasmotaInterlock(enabled, groups)), false);
    }

    // Under _lock: CmndInterlock's groups: every group cleared, then each group by spaces (at most 16) and its relays by
    // commas, each relay of the device once; a group with fewer than two relays is dropped.
    private void SetInterlockGroupsLocked(string data)
    {
        Array.Clear(_interlockGroups);
        var count = _model.Capabilities.RelayCount;
        uint taken = 0;
        var index = 0;
        foreach (var group in data.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (index >= _interlockGroups.Length)
            {
                break;
            }

            foreach (var relay in group.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Atoi))
            {
                if (relay >= 1 && relay <= count && (taken & (1u << (relay - 1))) == 0)
                {
                    taken |= 1u << (relay - 1);
                    _interlockGroups[index] |= 1u << (relay - 1);
                }
            }

            index++;
        }

        for (var i = 0; i < index; i++)
        {
            if (uint.PopCount(_interlockGroups[i]) < 2)
            {
                _interlockGroups[i] = 0;
            }
        }
    }

    // Under _lock: the interlock on or off; on, a group with more than one relay on is turned off (SetDevicePower).
    private void SetInterlockLocked(bool enabled)
    {
        _interlockEnabled = enabled;
        if (!enabled)
        {
            return;
        }

        foreach (var group in _interlockGroups)
        {
            if (uint.PopCount(group & _relays) > 1)
            {
                SetRelays((byte)(_relays & ~group));
            }
        }
    }

    // Under _lock: each group's relays of the device, as CmndInterlock lists them; every relay when no group has any.
    private List<IReadOnlyList<int>> InterlockGroupsLocked()
    {
        var count = _model.Capabilities.RelayCount;
        List<IReadOnlyList<int>> groups = [.. _interlockGroups
            .Select(g => (IReadOnlyList<int>)[.. Enumerable.Range(1, count).Where(r => (g & (1u << (r - 1))) != 0)])
            .Where(g => g.Count > 0)];
        return groups.Count > 0 ? groups : [[.. Enumerable.Range(1, count)]];
    }

    // CmndPulsetime: PulseTime without an index or data answers every pulse timer; otherwise 0 to 65535 sets the one
    // indexed (1 without an index) and it alone is answered. Remaining is always 0: the countdown isn't simulated, a
    // pulse timer ends with "Run now".
    private (string Answer, string Text, bool IsError) PulseTimeAnswer(int index, bool hasIndex, string data, int? payload)
    {
        if (!hasIndex && data.Length == 0)
        {
            int[] times;
            lock (_lock)
            {
                times = [.. _pulseTimes];
            }

            var json = $"{{\"{TasmotaApi.PulseTimeCommand}\":{{\"Set\":[{string.Join(",", times)}],\"Remaining\":[{string.Join(",", times.Select(_ => 0))}]}}}}";
            return (json, TasmotaTraceText.PulseTimesRead(times, _model.Capabilities.RelayCount), false);
        }

        if (payload is >= 0 and <= TasmotaApi.MaxPulseTime)
        {
            ChangeSettings(() => _pulseTimes[index - 1] = payload.Value);
        }

        int time;
        lock (_lock)
        {
            time = _pulseTimes[index - 1];
        }

        var text = time == 0 ? TasmotaTraceText.PulseTimeOff(index) : string.Create(CultureInfo.InvariantCulture, $"Pulse timer {index}: {time}");
        return (string.Create(CultureInfo.InvariantCulture, $"{{\"{TasmotaApi.PulseTimeCommand}{index}\":{{\"Set\":{time},\"Remaining\":0}}}}"), text, false);
    }

    // CmndGpio as Gpio 255 answers it, whatever its value: every pin but the flash pins, each with its function's name
    // and number, {"GPIO0":{"Button1":32},"GPIO1":{"None":0},…}; relay x is Relay<x> (224 + x - 1), button x Button<x>
    // (32 + x - 1), switch x Switch<x> (160 + x - 1), as AGPIO and kSensorNames give them. Setting a pin isn't simulated.
    // CmndShutterRelay without an index or value: every shutter's start relay up to the first 0 (shutters_present), as
    // numbers: {"ShutterRelay1":3}, {} with none.
    private (string Answer, string Text, bool IsError) ShutterRelayAnswer()
    {
        var json = new StringBuilder("{");
        lock (_lock)
        {
            foreach (var (relay, i) in _shutterRelays.TakeWhile(r => r > 0).Select((r, i) => (r, i)))
            {
                json.Append(i > 0 ? "," : "").Append(CultureInfo.InvariantCulture, $"\"{TasmotaApi.ShutterRelayCommand}{i + 1}\":{relay}");
            }
        }

        return (json.Append('}').ToString(), "Shutters' relays", false);
    }

    // CmndShutterButton without a value: "-" for none, otherwise each button of the shutter as
    // "<button> <p1> <p2> <p3> <ph> <m1> <m2> <m3> <mh> <mi>", joined with "|". Each button here has the docs' "up 1"
    // (100 50 74 100, then mh 1), with mi as set.
    private (string Answer, string Text, bool IsError) ShutterButtonAnswer(int shutter)
    {
        List<string> entries;
        lock (_lock)
        {
            entries = [.. ShutterButtonsLocked().Where(b => b.Shutter == shutter).Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Button} 100 50 74 100 - - - 1 {(b.EveryShutter ? "1" : "-")}"))];
        }

        var text = entries.Count == 0 ? "-" : string.Join('|', entries);
        return (string.Create(CultureInfo.InvariantCulture, $"{{\"{TasmotaApi.ShutterButton(shutter)}\":\"{text}\"}}"), "Shutter's buttons", false);
    }

    // Under _lock: each button that belongs to a shutter the device has (one with a start relay, up to the first without),
    // while the shutter driver runs. None otherwise.
    private List<(int Button, int Shutter, bool EveryShutter)> ShutterButtonsLocked()
    {
        if (!_shuttersOn)
        {
            return [];
        }

        var present = _shutterRelays.TakeWhile(r => r > 0).Count();
        return [.. Enumerable.Range(1, MaxInputs)
            .Where(b => _shutterOfButton[b - 1] >= 1 && _shutterOfButton[b - 1] <= present)
            .Select(b => (b, _shutterOfButton[b - 1], _shutterButtonEveryShutter[b - 1]))];
    }

    private static string ShutterRuleId(int button)
    {
        return string.Create(CultureInfo.InvariantCulture, $"shutter-button-{button}");
    }

    private (string Answer, string Text, bool IsError) GpioAnswer()
    {
        List<TasmotaInput> inputs = [];
        var json = new StringBuilder("{");
        lock (_lock)
        {
            foreach (var pin in Pins)
            {
                var (name, code) = (Array.IndexOf(RelayPins, pin) + 1, Array.IndexOf(ButtonPins, pin) + 1, Array.IndexOf(SwitchPins, pin) + 1) switch
                {
                    ( > 0 and var relay, _, _) when relay <= _model.Capabilities.RelayCount => ($"Relay{relay}", 224 + relay - 1),
                    (_, > 0 and var button, _) when (_buttons & (1u << (button - 1))) != 0 => ($"Button{button}", 32 + button - 1),
                    (_, _, > 0 and var number) when (_switches & (1u << (number - 1))) != 0 => ($"Switch{number}", 160 + number - 1),
                    _ => ("None", 0),
                };
                if (TasmotaApi.GpioInput(code, esp32: false) is { } input)
                {
                    inputs.Add(input);
                }

                json.Append(json.Length > 1 ? "," : "").Append(CultureInfo.InvariantCulture, $"\"{TasmotaApi.GpioKey}{pin}\":{{\"{name}\":{code}}}");
            }
        }

        return (json.Append('}').ToString(), TasmotaTraceText.InputsRead(inputs), false);
    }

    // CmndSetoptionBase for SetOption3, SetOption73 and SetOption114: 0 or 1 sets it, a number above 1 is "Error" (ptype 99), none
    // or a negative one shows it; then {"SetOption73":"ON"} (ResponseCmndIdxChar, GetStateText). The other SetOptions
    // aren't simulated.
    private (string Answer, string Text, bool IsError) SetOptionAnswer(int option, string input, int? payload)
    {
        if (payload is > 1)
        {
            return (CommandAnswer("Error", input), "Command error", true);
        }

        if (payload is (0 or 1) and var value)
        {
            // SetOption3 restarts a real device (CmndSetoptionBase); the simulator only keeps it.
            ChangeSettings(() =>
            {
                switch (option)
                {
                    case TasmotaApi.ButtonsDetachedOption:
                        _buttonsDetached = value == 1;
                        break;
                    case TasmotaApi.SwitchesDetachedOption:
                        _switchesDetached = value == 1;
                        break;
                    default:
                        _mqtt = value == 1;
                        break;
                }
            });
        }

        bool on;
        string text;
        lock (_lock)
        {
            (on, text) = option switch
            {
                TasmotaApi.ButtonsDetachedOption => (_buttonsDetached, TasmotaTraceText.ButtonsRead(_buttonsDetached)),
                TasmotaApi.SwitchesDetachedOption => (_switchesDetached, TasmotaTraceText.SwitchesRead(_switchesDetached)),
                _ => (_mqtt, _mqtt ? "MQTT on (SetOption3 1)" : "MQTT off (SetOption3 0)"),
            };
        }

        return ($"{{\"{TasmotaApi.SetOption(option)}\":\"{(on ? TasmotaApi.On : TasmotaApi.Off)}\"}}", text, false);
    }

    // CmndSwitchMode: SwitchMode0 answers every switch's mode, {"SwitchMode":[0,…]}, a value 0 to 16 setting them all
    // first; SwitchMode<x> answers one, {"SwitchMode1":0}, a value 0 to 16 setting it first.
    private (string Answer, string Text, bool IsError) SwitchModeAnswer(int index, int? payload)
    {
        if (payload is >= 0 and <= TasmotaApi.MaxSwitchMode)
        {
            ChangeSettings(() =>
            {
                if (index == 0)
                {
                    Array.Fill(_switchModes, payload.Value);
                }
                else
                {
                    _switchModes[index - 1] = payload.Value;
                }
            });
        }

        int[] modes;
        IReadOnlyList<int> switches;
        lock (_lock)
        {
            modes = [.. _switchModes];
            switches = Numbers(_switches);
        }

        return index == 0
            ? ($"{{\"{TasmotaApi.SwitchModeKey}\":[{string.Join(",", modes)}]}}", TasmotaTraceText.SwitchModesRead(modes, switches), false)
            : (string.Create(CultureInfo.InvariantCulture, $"{{\"{TasmotaApi.SwitchModeKey}{index}\":{modes[index - 1]}}}"), string.Create(CultureInfo.InvariantCulture, $"Switch {index}: SwitchMode {modes[index - 1]}"), false);
    }

    // Under _lock: what one press (a push-button mode) or one change of the input (the others) of a switch does now
    // (SwitchHandler; docs, SwitchMode): 0, 7 and 8 toggle the relay; 1 and 9 turn it on as the switch closes and off as
    // it opens, 2 and 10 the other way round; 3 to 6, 11 and 12 toggle it at a press; 13 and 14 turn it on. 15 and 16
    // switch nothing. A second change within 0.5 s (8 to 10) and a hold aren't simulated.
    // Through MQTT (SendKey, POWER<x>), a switch switches the relay with its own number, never relay 1 in its place.
    private SimulatedRule? SwitchRuleLocked(int number, bool throughMqtt)
    {
        var mode = _switchModes[number - 1];
        var relay = throughMqtt ? number : TasmotaApi.InputRelay(number, _model.Capabilities.RelayCount);
        var isOn = (_relays & (1 << (relay - 1))) != 0;
        var closing = (_switchesClosed & (1u << (number - 1))) == 0;
        bool? on = mode switch
        {
            0 or 7 or 8 or 3 or 4 or 5 or 6 or 11 or 12 => !isOn,
            1 or 9 => closing,
            2 or 10 => !closing,
            13 or 14 => true,
            _ => null,
        };
        if (on is not { } turnOn)
        {
            return null;
        }

        var what = IsFlip(mode) ? (closing ? "closing" : "opening") : "a press";
        var does = mode is 1 or 2 or 9 or 10 or 13 or 14 ? $"turns relay {relay} {(turnOn ? "on" : "off")}" : $"toggles relay {relay}";
        return throughMqtt
            ? new SimulatedRule(MqttSwitchPrefix + number.ToString(CultureInfo.InvariantCulture), string.Create(CultureInfo.InvariantCulture, $"Switch {number}, through MQTT (SwitchMode {mode}): {what} {does}"), [new SimulatedRuleSwitch(relay, turnOn)])
            : new SimulatedRule(SwitchRuleId(number), string.Create(CultureInfo.InvariantCulture, $"Switch {number} (SwitchMode {mode}): {what} {does}"), [new SimulatedRuleSwitch(relay, turnOn)]);
    }

    // Whether a SwitchMode is one where the switch stays closed or open (a toggle or follow mode), not a push-button.
    private static bool IsFlip(int mode)
    {
        return mode is 0 or 1 or 2 or 7 or 8 or 9 or 10;
    }

    // The numbers of the bits set, bit 0 = 1.
    private static List<int> Numbers(uint bits)
    {
        return [.. Enumerable.Range(1, 32).Where(n => (bits & (1u << (n - 1))) != 0)];
    }

    private static string ButtonRuleId(int number)
    {
        return string.Create(CultureInfo.InvariantCulture, $"button-{number}");
    }

    private static string SwitchRuleId(int number)
    {
        return string.Create(CultureInfo.InvariantCulture, $"switch-{number}");
    }

    private const string MqttSwitchPrefix = "mqtt-switch-";

    private static string MqttButtonRuleId(int number)
    {
        return string.Create(CultureInfo.InvariantCulture, $"mqtt-button-{number}");
    }

    // Under _lock.
    private TasmotaTopics TopicsLocked()
    {
        return new TasmotaTopics(Topic, _buttonTopic, _switchTopic, _mqtt, _fullTopic, [.. _groupTopics]);
    }

    // CmndButtonTopic and CmndSwitchTopic (xdrv_02_9_mqtt.ino): a value sets the stored text first, "0" (or "\"") clearing
    // it, "1" copying the running topic and "2" setting the default "0" (Shortcut, SC_CLEAR, SC_DEFAULT, SC_USER); then
    // {"ButtonTopic":"<text>"} (ResponseCmndChar).
    private (string Answer, string Text, bool IsError) KeyTopicAnswer(bool button, string data)
    {
        if (data.Length > 0)
        {
            var value = data switch
            {
                "0" or "\"" => "",
                "1" => Topic,
                "2" => "0",
                _ => data,
            };
            ChangeSettings(() =>
            {
                if (button)
                {
                    _buttonTopic = value;
                }
                else
                {
                    _switchTopic = value;
                }
            });
        }

        var topics = Topics;
        var key = button ? TasmotaApi.ButtonTopicKey : TasmotaApi.SwitchTopicKey;
        var text = button ? topics.ButtonTopic : topics.SwitchTopic;
        return ($"{{\"{key}\":\"{TasmotaSimulatedRuleSet.Escape(text)}\"}}", $"{(button ? "Button" : "Switch")} topic: {TasmotaTraceText.Shown(text)}", false);
    }

    // CmndGroupTopic without an index: every group topic (ResponseCmndAll); setting one isn't simulated.
    private (string Answer, string Text, bool IsError) GroupTopicAnswer()
    {
        var topics = Topics.GroupTopics;
        var json = string.Join(",", topics.Select((t, i) => string.Create(CultureInfo.InvariantCulture, $"\"{TasmotaApi.GroupTopicCommand}{i + 1}\":\"{TasmotaSimulatedRuleSet.Escape(t)}\"")));
        return ("{" + json + "}", "Group topics", false);
    }

    // CmndTimers: 0 or 1 sets the switch for all timers, 2 toggles it; then the switch and every timer.
    private (string Answer, string Text, bool IsError) TimersAnswer(int? payload)
    {
        if (payload is 0 or 1 or 2)
        {
            ChangeSettings(() => _timersEnabled = payload == 2 ? !_timersEnabled : payload == 1);
        }

        string json;
        TasmotaTimers shown;
        lock (_lock)
        {
            json = $"{{\"Timers\":\"{(_timersEnabled ? TasmotaApi.On : TasmotaApi.Off)}\",{string.Join(",", _timers.Select(t => t.Json))}}}";
            shown = new TasmotaTimers(_timersEnabled, [.. _timers.Select(t => new TasmotaTimer(t.Number, t.Enable, t.Output, t.Action))]);
        }

        return (json, TasmotaTraceText.TimersRead(shown, _model.Capabilities.RelayCount), false);
    }

    // CmndTimer with USE_RULES: 0 clears the timer, 1 to 16 copies that timer into it, JSON sets the names given (an
    // answer of "Invalid JSON" when it can't be parsed); then the timer as kept. Without data, only the timer.
    private (string Answer, string Text, bool IsError) TimerAnswer(int index, string data, int? payload)
    {
        if (data.Length > 0)
        {
            if (payload is >= 0 and <= TasmotaApi.MaxTimers)
            {
                ChangeSettings(() => _timers[index - 1] = payload == 0
                    ? new TasmotaSimulatedTimer(index)
                    : _timers[payload.Value - 1] with { Number = index });
            }
            else if (ParseTimer(index, data) is { } change)
            {
                ChangeSettings(() => _timers[index - 1] = change(_timers[index - 1]));
            }
            else
            {
                return (string.Create(CultureInfo.InvariantCulture, $"{{\"{TasmotaApi.TimerKey}{index}\":\"Invalid JSON\"}}"), "Invalid JSON", true);
            }
        }

        TasmotaSimulatedTimer timer;
        lock (_lock)
        {
            timer = _timers[index - 1];
        }

        var text = timer.Enable
            ? string.Create(CultureInfo.InvariantCulture, $"Timer {index} armed: {timer.Text}")
            : TasmotaTraceText.TimerOff(index);
        return ($"{{{timer.Json}}}", text, false);
    }

    // CmndTimer's JSON: each name given changes its part, as the firmware takes it; null when it isn't a JSON object.
    private Func<TasmotaSimulatedTimer, TasmotaSimulatedTimer>? ParseTimer(int index, string data)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, JsonElement> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                values.TryAdd(property.Name, property.Value.Clone());
            }

            var count = _model.Capabilities.RelayCount;
            return timer =>
            {
                if (values.TryGetValue("Enable", out var enable))
                {
                    timer = timer with { Enable = Whole(enable) != 0 };
                }

                if (values.TryGetValue("Mode", out var mode))
                {
                    timer = timer with { Mode = Whole(mode) & 0x03 };
                }

                if (values.TryGetValue("Time", out var time))
                {
                    timer = timer with { Time = ParseTime(time.ValueKind == JsonValueKind.String ? time.GetString() ?? "" : time.GetRawText()) };
                }

                if (values.TryGetValue("Window", out var window))
                {
                    timer = timer with { Window = Whole(window) & 0x0F };
                }

                if (values.TryGetValue("Days", out var days))
                {
                    var text = days.ValueKind == JsonValueKind.String ? days.GetString() ?? "" : days.GetRawText();
                    byte mask = 0;
                    for (var i = 0; i < Math.Min(7, text.Length); i++)
                    {
                        mask |= text[i] is '0' or '-' ? (byte)0 : (byte)(1 << i);
                    }

                    timer = timer with { Days = mask };
                }

                if (values.TryGetValue("Repeat", out var repeat))
                {
                    timer = timer with { Repeat = Whole(repeat) != 0 };
                }

                if (values.TryGetValue("Output", out var output))
                {
                    var device = (Whole(output) - 1) & 0x0F;
                    timer = timer with { Output = (device < count ? device : 0) + 1 };
                }

                if (values.TryGetValue("Action", out var action))
                {
                    timer = timer with { Action = Whole(action) & 0x03 };
                }

                return timer with { Number = index };
            };
        }
    }

    // A JSON value as a whole number, as the firmware's parser reads a number or a numeric string; 0 otherwise.
    private static int Whole(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
            JsonValueKind.True => 1,
            _ => 0,
        };
    }

    // CmndTimer's "Time": hours, a '-' before them adding 12 (an offset before sunrise or sunset), at most 23; then
    // minutes, 0 to 59.
    private static int ParseTime(string text)
    {
        var parts = text.Split(':', 3);
        var hourText = parts[0];
        var negative = hourText.Contains('-', StringComparison.Ordinal);
        var hour = Atoi(negative ? hourText[1..] : hourText) + (negative ? 12 : 0);
        hour = Math.Min(hour, 23);
        var minute = parts.Length > 1 ? Math.Clamp(Atoi(parts[1]), 0, 59) : 0;
        return (hour * 60) + minute;
    }

    // atoi: leading digits, 0 for none.
    private static int Atoi(string text)
    {
        var digits = new string([.. text.TrimStart().TakeWhile(char.IsAsciiDigit).Take(4)]);
        return digits.Length == 0 ? 0 : int.Parse(digits, CultureInfo.InvariantCulture);
    }

    private static string TimerRuleId(int number)
    {
        return string.Create(CultureInfo.InvariantCulture, $"timer-{number}");
    }

    private static string PulseRuleId(int relay)
    {
        return string.Create(CultureInfo.InvariantCulture, $"pulse-{relay}");
    }

    // MqttShowState at v16.0.0, as an ESP8266 without a light, a battery or an ADC answers it.
    private string StateJson()
    {
        var now = TimeProvider.GetUtcNow();
        var uptime = now - (_bootedUtc ?? now);
        if (uptime < TimeSpan.Zero)
        {
            uptime = TimeSpan.Zero;
        }

        var json = new StringBuilder();
        json.Append(CultureInfo.InvariantCulture, $"{{\"Time\":\"{now:yyyy-MM-dd'T'HH:mm:ss}\",\"Uptime\":\"{(int)uptime.TotalDays}T{uptime.Hours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}\",\"UptimeSec\":{(long)uptime.TotalSeconds}");
        json.Append(",\"Heap\":25,\"SleepMode\":\"Dynamic\",\"Sleep\":50,\"LoadAvg\":19,\"MqttCount\":0");
        byte relays;
        lock (_lock)
        {
            relays = _relays;
        }

        var count = _model.Capabilities.RelayCount;
        for (var relay = 1; relay <= count; relay++)
        {
            var key = TasmotaApi.PowerKey(relay, UseIndexes || count > 1);
            json.Append(CultureInfo.InvariantCulture, $",\"{key}\":\"{((relays & (1 << (relay - 1))) != 0 ? TasmotaApi.On : TasmotaApi.Off)}\"");
        }

        json.Append(",\"Wifi\":{\"AP\":1,\"SSId\":\"Workshop\",\"BSSId\":\"30:B5:C2:00:00:01\",\"Channel\":6,\"Mode\":\"11n\",\"RSSI\":100,\"Signal\":-48,\"LinkCount\":1,\"Downtime\":\"0T00:00:03\"}");
        json.Append(",\"Hostname\":\"" + HostName + "\",\"IPAddress\":\"127.0.0.1\"}");
        return json.ToString();
    }

    // CmndStatus at v16.0.0 without a value (payload -99): only the "Status" object, as a device without a template
    // (Module 0), its FriendlyName list one name per relay (FRIENDLY_NAME, then "Tasmota2" …, SettingsDefaultSet), Power
    // and PowerLock as ToBinary writes them with one digit per relay (relay 1 last), and every setting as by default but
    // PowerOnState, the button and switch topics and the switch modes the simulator has.
    private string StatusJson()
    {
        var count = _model.Capabilities.RelayCount;
        byte relays;
        lock (_lock)
        {
            relays = _relays;
        }

        var names = string.Join(",", Enumerable.Range(1, count).Select(i => i == 1 ? "\"Tasmota\"" : $"\"Tasmota{i.ToString(CultureInfo.InvariantCulture)}\""));
        var topics = Topics;
        var modes = string.Join(",", SwitchModes.Concat(Enumerable.Repeat(0, MaxSwitches)).Take(MaxSwitches).Select(m => m.ToString(CultureInfo.InvariantCulture)));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"Status\":{{\"Module\":0,\"DeviceName\":\"{TasmotaSimulatedRuleSet.Escape(DeviceName)}\",\"FriendlyName\":[{names}],\"Topic\":\"{Topic}\",\"ButtonTopic\":\"{TasmotaSimulatedRuleSet.Escape(topics.ButtonTopic)}\",\"Power\":\"{Binary(relays, count)}\",\"PowerLock\":\"{Binary(FailRelays, count)}\",\"PowerOnState\":{PowerOnState},\"LedState\":1,\"LedMask\":\"FFFF\",\"SaveData\":1,\"SaveState\":1,\"SwitchTopic\":\"{TasmotaSimulatedRuleSet.Escape(topics.SwitchTopic)}\",\"SwitchMode\":[{modes}],\"ButtonRetain\":0,\"SwitchRetain\":0,\"SensorRetain\":0,\"PowerRetain\":0,\"InfoRetain\":0,\"StateRetain\":0,\"StatusRetain\":0}}}}");
    }

    // ToBinary (ext_printf.cpp): at least this many digits, more when a higher bit is set.
    private static string Binary(ulong value, int digits)
    {
        var text = Convert.ToString((long)value, 2);
        return text.PadLeft(digits, '0');
    }

    private string StatusText()
    {
        return TasmotaTraceText.Status(new TasmotaStatus(Relays), _model.Capabilities.RelayCount);
    }

    // The answer to a command the device didn't carry out: {"Command":"Error","Input":"POWER5 ON"}.
    private static string CommandAnswer(string result, string input)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString(TasmotaApi.CommandKey, result);
            writer.WriteString("Input", input);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // GetStateNumber's words, and a number; null for none.
    private static int? Payload(string data)
    {
        if (data.Length == 0)
        {
            return null;
        }

        if (int.TryParse(data, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        return data.ToUpperInvariant() switch
        {
            "OFF" or "FALSE" or "STOP" => 0,
            "ON" or "TRUE" or "START" => 1,
            "TOGGLE" => 2,
            _ => null,
        };
    }

    // The query's arguments, decoded as the device's web server decodes them ('+' a space); the first of a name wins.
    private static Dictionary<string, string> Arguments(string query)
    {
        Dictionary<string, string> arguments = new(StringComparer.Ordinal);
        foreach (var pair in query.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }

            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Decode(equals < 0 ? pair : pair[..equals]);
            var value = equals < 0 ? "" : Decode(pair[(equals + 1)..]);
            arguments.TryAdd(name, value);
        }

        return arguments;
    }

    private static string Decode(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    // Under _lock: SetDevicePower holds every relay on while PowerOnState is 4. Every change is saved (SetOption0).
    private void SetRelays(byte relays)
    {
        _relays = _powerOnState == TasmotaApi.PowerOnAlwaysOn ? (byte)_model.Capabilities.AllRelays.Bits : relays;
        _saved = _relays;
    }

    // Under _lock: CmndPowerOnState, which turns every relay on at once for 4.
    private void SetPowerOnStateLocked(int value)
    {
        _powerOnState = value;
        if (value == TasmotaApi.PowerOnAlwaysOn)
        {
            SetRelays((byte)_model.Capabilities.AllRelays.Bits);
        }
    }

    // A chunked answer, as WSContentBegin starts one with CONTENT_LENGTH_UNKNOWN, with WSHeaderSend's headers.
    private byte[] Respond(HttpStatusCode statusCode, string contentType, string body, string text, bool isError = false, bool isRoutine = false)
    {
        Trace(BoardTraceDirection.Received, text, TasmotaTraceText.Answer((int)statusCode, body), isError, isRoutine);
        var content = Encoding.UTF8.GetBytes(body);
        var reason = statusCode switch
        {
            HttpStatusCode.OK => "OK",
            HttpStatusCode.Unauthorized => "Unauthorized",
            _ => "Not Found",
        };
        var head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {(int)statusCode} {reason}\r\nContent-Type: {contentType}\r\nServer: {ServerHeader}\r\nCache-Control: no-cache, no-store, must-revalidate\r\nPragma: no-cache\r\nExpires: -1\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        var chunk = content.Length == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"{content.Length:X}\r\n");
        return [.. Encoding.ASCII.GetBytes(head), .. Encoding.ASCII.GetBytes(chunk), .. content, .. (content.Length == 0 ? ""u8 : "\r\n"u8), .. "0\r\n\r\n"u8];
    }

    private void Change(Action change, bool power = false)
    {
        bool changed;
        lock (_lock)
        {
            // Without power nothing changes: not a command read before the cut. Only the power itself.
            if (IsPoweredOff && !power)
            {
                return;
            }

            var before = _relays;
            change();
            changed = before != _relays;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    // A change of the settings, saved at once: nothing without power. Tells the page.
    private void ChangeSettings(Action change)
    {
        lock (_lock)
        {
            if (IsPoweredOff)
            {
                return;
            }

            change();
        }

        RaiseChanged();
    }

    // Waits as long as AnswerDelay says before an answer goes out; at once without one.
    private Task DelayAnswerAsync(CancellationToken cancellationToken)
    {
        var delay = AnswerDelay;
        return delay > TimeSpan.Zero ? Task.Delay(delay, TimeProvider, cancellationToken) : Task.CompletedTask;
    }

    private void Trace(BoardTraceDirection direction, string text, string? bytes, bool isError = false, bool isRoutine = false)
    {
        if (Traced is not { } handlers)
        {
            return;
        }

        var entry = new BoardTraceEntry(TimeProvider.GetUtcNow(), direction, text, bytes, isError, isRoutine);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<BoardTraceEntry>>())
        {
            try
            {
                handler(this, entry);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the simulated device.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }

    private void RaiseChanged()
    {
        if (Changed is not { } handlers)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the simulated device.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }

    // As the firmware compares: in capitals, the name or address found first at index 7, right after "http://".
    private bool NamesThisDevice(string referer)
    {
        var upper = referer.ToUpperInvariant();
        var appAddress = AppAddress.ToUpperInvariant();
        return upper.Length > 0
            && (upper.IndexOf(HostName.ToUpperInvariant(), StringComparison.Ordinal) == 7
                || upper.IndexOf("127.0.0.1", StringComparison.Ordinal) == 7
                || (appAddress.Length > 0 && upper.IndexOf(appAddress, StringComparison.Ordinal) == 7));
    }

    private sealed record HttpRequest(string Method, string Target, string Referer);
}
