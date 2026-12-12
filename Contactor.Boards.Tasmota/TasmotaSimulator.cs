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
/// firmware v16.0.0 answers it (<c>HandleHttpCommand</c>): <c>State</c>, <c>Power&lt;x&gt;</c> and <c>PowerOnState</c>,
/// with 1 to 4 relays, one request per connection, each answer chunked as the device sends it. With a password it
/// answers 401 to a request without the right <c>user</c> and <c>password</c>. Its <c>SetOption26</c>, its
/// <c>PowerOnState</c> and relays locked as with <c>PowerLock</c> can be set "at the device". After a power cut each relay
/// comes back as its <c>PowerOnState</c> says (<c>SetPowerOnState</c>), the last state taken as saved
/// (<c>SetOption0</c> 1, the default). It never tells the app anything by itself. Used by the tests and, in development,
/// by Contactor.Simulator. It listens on the loopback interface only.
/// </summary>
public sealed class TasmotaSimulator : ISimulatedBoard, ISimulatedBoardRejectConnections, ISimulatedBoardNoAnswer, ISimulatedBoardFailRelays, ISimulatedBoardPower, ISimulatedBoardSlowAnswers, ISimulatedBoardLogin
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
    private int _poweredOff;
    private long _answerDelayTicks;
    private DateTimeOffset? _bootedUtc;
    private long _failRelays;
    private int _noAnswer;
    private int _requestCount;
    private int _useIndexes;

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

    /// <summary>
    /// Switches a relay as the device's own button would, and tells the app if anything changed: never off while
    /// <c>PowerOnState</c> is 4, which holds every relay on (<c>SetDevicePower</c>).
    /// </summary>
    public Task SwitchRelayAsync(int relay, bool turnOn)
    {
        var mask = (byte)_model.Capabilities.Relay(relay).Bits;
        Change(() => SetRelays(turnOn ? (byte)(_relays | mask) : (byte)(_relays & ~mask)));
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
            case "POWER" when index >= 1 && index <= _model.Capabilities.RelayCount:
                return Power(index, payload);
            case "POWERONSTATE":
                if (payload is >= TasmotaApi.PowerOnOff and <= TasmotaApi.PowerOnPulseTimeOn)
                {
                    Change(() => SetPowerOnStateLocked(payload.Value));
                }

                var value = PowerOnState;
                return (string.Create(CultureInfo.InvariantCulture, $"{{\"PowerOnState\":{value}}}"), TasmotaTraceText.PowerOnRead(value), false);
            case "POWER":
                // CmndPower leaves an index the device hasn't alone: nothing answered, so "Error" (Power0 isn't simulated).
                return (CommandAnswer("Error", input), "Command error", true);
            default:
                return (CommandAnswer("Unknown", input), "Unknown command", true);
        }
    }

    // ExecuteCommandPower: 0 off, 1 on, 2 toggle; any other payload, a locked relay (FailRelays) or none only shows the
    // state. The answer is MqttPublishPowerState's {"POWER<x>":"ON"}.
    private (string Answer, string Text, bool IsError) Power(int relay, int? payload)
    {
        var mask = (byte)(1 << (relay - 1));
        var locked = (FailRelays & mask) != 0;
        var on = false;
        Change(() =>
        {
            if (!locked && payload is 0 or 1 or 2)
            {
                SetRelays(payload switch
                {
                    0 => (byte)(_relays & ~mask),
                    1 => (byte)(_relays | mask),
                    _ => (byte)(_relays ^ mask),
                });
            }

            on = (_relays & mask) != 0;
        });

        var key = TasmotaApi.PowerKey(relay, UseIndexes || _model.Capabilities.RelayCount > 1);
        var text = locked && payload is 0 or 1 or 2
            ? string.Create(CultureInfo.InvariantCulture, $"Relay {relay} is locked: {(on ? "on" : "off")}")
            : string.Create(CultureInfo.InvariantCulture, $"Relay {relay} {(on ? "on" : "off")}");
        return ($"{{\"{key}\":\"{(on ? TasmotaApi.On : TasmotaApi.Off)}\"}}", text, locked && payload is 0 or 1 or 2);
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
