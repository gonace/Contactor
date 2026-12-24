using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contactor.Boards.Velleman;

/// <summary>
/// Talks to a VM204 over its web API (<see cref="Vm204Api"/>): logs in for the key, polls the status through
/// <see cref="BoardPoller{TReading}"/> and switches relays. One request at a time (the poller sees to it), as the board
/// serves only three connections. Commands are never queued: without a connection they fail at once with
/// <see cref="BoardNotConnectedException"/>, a poll under way gives way to them, and the board's answer to one, its
/// status right after, is reported at once. A pulse running on the board that the app didn't start is one of the board's
/// own rules (<see cref="Vm204Status.OwnRules"/>), which the app can't turn off and never stops.
/// </summary>
public sealed class Vm204Client : IPolledBoard<Vm204Status>, IDisposable, IAsyncDisposable
{
    /// <summary>How long a request may take before it counts as unanswered.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long after the end of its own pulse the app still takes a running <c>pulse</c> flag on that relay for its own:
    /// <see cref="RequestTimeout"/>, since the answer that shows the flag may have left the board that long before the app
    /// reads it, plus 1 ms per second of the pulse, for a board clock up to 0.1 % slower than the app's (a crystal is
    /// within 0.01 %).
    /// </summary>
    public static TimeSpan OwnPulseMargin(int seconds)
    {
        return RequestTimeout + TimeSpan.FromMilliseconds(seconds);
    }

    private const int MaxResponseHeadersKilobytes = 8;

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<Vm204Client> _logger;
    private readonly HttpClient _http;
    private readonly BoardPoller<Vm204Status> _poller;

    private BoardEndpoint _endpoint;
    private Vm204Login _login;
    private string? _key;
    private Vm204Status? _lastTraced;

    // The analog value and the own rules last reported, with a state change or an analog or rules change. Only the
    // poller's callbacks touch them, and it calls them one at a time, under its lock.
    private int? _reportedAnalog;
    private OwnRules? _reportedRules;

    // The app's own pulses, one entry per relay at most (index 0 = relay 1): where each was sent, when its answer came
    // (TimeProvider.GetTimestamp, which no change of the wall clock moves) and how long it counts as the app's: its length
    // plus OwnPulseMargin. Only the poller's reads and commands touch it, one at a time, under its gate.
    private readonly OwnPulse?[] _ownPulses = new OwnPulse?[Vm204Api.RelayCount];

    public Vm204Client(IOptions<Vm204Options> options, TimeProvider timeProvider, ILogger<Vm204Client> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        var settings = options.Value;
        if (settings.PollSeconds < 1)
        {
            throw new ArgumentException("Vm204:PollSeconds must be at least 1.", nameof(options));
        }

        // Fail at start, not on the first connection, if the login can't be sent.
        _login = Vm204Login.TryCreate(settings.Username, settings.Password, out var loginError)
            ?? throw new ArgumentException($"Vm204:Username or Vm204:Password can't be sent to the board: {loginError}", nameof(options));
        _endpoint = new BoardEndpoint(settings.Host, settings.Port);
        _timeProvider = timeProvider;
        _logger = logger;

        // The board is on the local network: never through a proxy. Each answer closes the connection anyway.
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
            // The requests time out with _timeProvider instead, see SendAsync.
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _poller = new BoardPoller<Vm204Status>(this, timeProvider, Vm204Status.SwitchesComparer)
        {
            PollInterval = TimeSpan.FromSeconds(settings.PollSeconds),
        };
    }

    /// <summary>
    /// Raised when the relays or inputs change, and when the connection is lost or comes back; not on a poll that
    /// changed nothing. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<Vm204State>? StateChanged;

    /// <summary>
    /// Raised when a poll or command finds only the analog value changed: the relays, the inputs and the connection
    /// are as before, so <see cref="StateChanged"/> isn't raised. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<Vm204State>? AnalogChanged;

    /// <summary>
    /// Raised when a poll or command finds only the board's own rules changed (<see cref="Vm204Status.OwnRules"/>): a
    /// pulse the app didn't start began or ended on a relay whose state stayed the same, or the <c>pulse</c> flags became
    /// unreadable or readable again. With a change of the relays, the inputs or the connection it comes as
    /// <see cref="StateChanged"/> instead. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<Vm204State>? OwnRulesChanged;

    /// <summary>
    /// Every request and answer and every connection step, in plain words. The key, the user name and the password
    /// never show. On the poller's loop or a command's: handlers must be quick.
    /// </summary>
    public event EventHandler<BoardTraceEntry>? Traced;

    /// <summary>The latest state; refreshed on every poll, so its last contact is always current.</summary>
    public Vm204State State
    {
        get
        {
            var state = _poller.State;
            return new Vm204State(state.IsConnected, state.Reading, state.LastContactUtc, state.Problem);
        }
    }

    /// <summary>Where the client connects: <c>Vm204:Host</c>/<c>Port</c> until <see cref="SetEndpoint"/> moves it.</summary>
    public BoardEndpoint Endpoint => Volatile.Read(ref _endpoint);

    /// <summary>The login it uses: <c>Vm204:Username</c>/<c>Password</c> until <see cref="SetLogin"/> changes it.</summary>
    public Vm204Login Login => Volatile.Read(ref _login);

    /// <summary>Moves to another address at once; nothing happens if it is the same.</summary>
    public void SetEndpoint(BoardEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Endpoint == endpoint)
        {
            return;
        }

        // Another board may be at the new address: nothing is known about it until it answers.
        _poller.Forget(() =>
        {
            Volatile.Write(ref _endpoint, endpoint);
            Volatile.Write(ref _key, null);
        });
        Vm204Log.EndpointChanged(_logger, endpoint.Host, endpoint.Port);
        _poller.Restart();
    }

    /// <summary>Logs in again at once with another login; nothing happens if it is the same.</summary>
    public void SetLogin(Vm204Login login)
    {
        ArgumentNullException.ThrowIfNull(login);
        if (Interlocked.Exchange(ref _login, login).Equals(login))
        {
            return;
        }

        Vm204Log.LoginChanged(_logger, login.IsNone);
        Volatile.Write(ref _key, null);
        _poller.Restart();
    }

    /// <summary>
    /// A person's "Check again": connects again at once while the board isn't connected, also after it refused the
    /// login, which isn't tried again otherwise. Nothing happens while it is connected.
    /// </summary>
    public void TryAgain()
    {
        _poller.TryAgain();
    }

    /// <summary>Connects and polls until cancelled. Never throws because of the board. Call it once.</summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        return _poller.RunAsync(cancellationToken);
    }

    /// <summary>Turns on the relays in <paramref name="mask"/> (bit 0 = relay 1, relays 1–4).</summary>
    public Task TurnOnAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(Vm204Api.RelayOnPath, mask, cancellationToken);
    }

    /// <summary>Turns off the relays in <paramref name="mask"/> (bit 0 = relay 1, relays 1–4).</summary>
    public Task TurnOffAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(Vm204Api.RelayOffPath, mask, cancellationToken);
    }

    /// <summary>
    /// Pulses the relays in <paramref name="mask"/> (bit 0 = relay 1, relays 1–4) for <paramref name="seconds"/>: the board
    /// turns them on, and off again by itself (<see cref="Vm204Api.RelayPulsePath"/>). The firmware ignores a pulse of a
    /// relay whose pulse already runs, and a pulse of a relay that is on would end by turning it off. So the command reads
    /// the status first and pulses, in one request, only the relays that are off with no pulse running; while the
    /// <c>pulse</c> flags can't be read, none. Returns the relays whose pulse the answer shows running. When that is none,
    /// it throws <see cref="BoardNotConnectedException"/>, sending no pulse when none could go. A length outside
    /// <see cref="Vm204Api.PulseShortestSeconds"/>–<see cref="Vm204Api.PulseLongestSeconds"/> throws
    /// <see cref="ArgumentOutOfRangeException"/> before anything is sent. A pulse started on the board's own page in the
    /// moment between the read and the pulse can't be told from the app's. The client remembers the relays it pulsed and
    /// when each pulse ends, so a running pulse of the app's own isn't reported as the board's rule
    /// (<see cref="Vm204Status.OwnRules"/>) until <see cref="OwnPulseMargin"/> after its end.
    /// </summary>
    public async Task<byte> PulseAsync(byte mask, int seconds, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, Vm204Api.PulseShortestSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, Vm204Api.PulseLongestSeconds);
        var time = string.Create(CultureInfo.InvariantCulture, $"&time={seconds}");
        var length = TimeSpan.FromSeconds(seconds) + OwnPulseMargin(seconds);
        byte started = 0;
        await RunOnBoardAsync(
            mask,
            async (target, key, token) =>
            {
                var before = ReadStatusAnswer(await SendAsync(target, $"{Vm204Api.StatusPath}?key={key}", routine: false, token).ConfigureAwait(false), key);
                var free = before.Pulses is { } running ? (byte)(mask & ~before.Relays & ~running) : (byte)0;
                if (free == 0)
                {
                    throw new BoardRefusedException(before.Pulses is null
                        ? "The VM204's status doesn't say which pulses run; no pulse was sent."
                        : $"{Vm204TraceText.Channels("relay", mask, Vm204Api.RelayCount)} {(System.Numerics.BitOperations.PopCount(mask) == 1 ? "is" : "are")} on already or pulsing; no pulse was sent.");
                }

                EnsureSameBoard(target);
                var after = ReadStatusAnswer(
                    await SendAsync(target, $"{Vm204Api.RelayPulsePath}?key={key}&relay={Vm204TraceText.RelayParameter(free)}{time}", routine: false, token).ConfigureAwait(false),
                    key);
                started = after.Pulses is { } now ? (byte)(free & now) : (byte)0;
                RememberOwnPulses(started, target, _timeProvider.GetTimestamp(), length);
                if (started == 0)
                {
                    throw new BoardRefusedException("The VM204's answer shows no pulse running.");
                }

                return WithOwnRules(after, target);
            },
            cancellationToken).ConfigureAwait(false);
        return started;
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
    /// <see cref="BoardPoller{TReading}.DisposeWait"/>): nothing new starts, and no request is still using it. A command
    /// that outlasts the wait throws <see cref="BoardNotConnectedException"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _poller.DisposeAsync().ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        // The poller first, so no poll or command starts on the HTTP client being disposed, and one under way that it
        // cuts off ends as BoardNotConnectedException, uncounted.
        _poller.Dispose();
        _http.Dispose();
    }

    // The poller calls these one at a time, never while a command runs.
    Task IPolledBoard<Vm204Status>.ConnectAsync(CancellationToken cancellationToken)
    {
        return LogInAsync(Endpoint, cancellationToken);
    }

    async Task<Vm204Status> IPolledBoard<Vm204Status>.ReadAsync(CancellationToken cancellationToken)
    {
        // The key is dropped when the board refuses it (someone made a new one on its web page): log in again.
        var target = Endpoint;
        var key = Volatile.Read(ref _key) ?? await LogInAsync(target, cancellationToken).ConfigureAwait(false);
        var answer = await SendAsync(target, $"{Vm204Api.StatusPath}?key={key}", routine: true, cancellationToken).ConfigureAwait(false);
        return WithOwnRules(ReadStatusAnswer(answer, key), target);
    }

    void IPolledBoard<Vm204Status>.OnStateChanged(PolledState<Vm204Status> state)
    {
        _reportedAnalog = state.Reading?.Analog;
        _reportedRules = state.Reading?.OwnRules;
        Raise(StateChanged, state);
    }

    void IPolledBoard<Vm204Status>.OnReadingChanged(PolledState<Vm204Status> state)
    {
        // The comparer leaves out the analog value, the pulse flags and the own rules. A change of the rules comes as a
        // rules change and one of the analog value as an analog change; the flags alone (the app's own pulse) change
        // nothing the screens show.
        var analog = state.Reading?.Analog;
        var rules = state.Reading?.OwnRules;
        var analogChanged = analog != _reportedAnalog;
        var rulesChanged = rules != _reportedRules;
        _reportedAnalog = analog;
        _reportedRules = rules;
        if (rulesChanged)
        {
            Raise(OwnRulesChanged, state);
        }

        if (analogChanged)
        {
            Raise(AnalogChanged, state);
        }
    }

    void IPolledBoard<Vm204Status>.OnStep(BoardPollStep kind, string? detail)
    {
        switch (kind)
        {
            case BoardPollStep.Connecting:
                ForgetLastStatus();
                Trace(BoardTraceDirection.None, $"Connecting to {Endpoint}");
                break;
            case BoardPollStep.Lost:
                ForgetLastStatus();
                Vm204Log.ConnectionLost(_logger, detail);
                Trace(BoardTraceDirection.None, $"Connection lost: {detail}", isError: true);
                break;
            case BoardPollStep.Waiting:
                Vm204Log.Reconnecting(_logger, detail);
                Trace(BoardTraceDirection.None, $"Trying again in {detail} s");
                break;
            case BoardPollStep.Held:
                Vm204Log.Held(_logger);
                Trace(BoardTraceDirection.None, "Not trying again until a new login is saved or a person checks again");
                break;
            case BoardPollStep.Stopped:
                ForgetLastStatus();
                Trace(BoardTraceDirection.None, "The app closed the connection");
                break;
            default:
                break;
        }
    }

    // Each subscriber on its own: one that fails must not keep the state from the others.
    private void Raise(EventHandler<Vm204State>? handlers, PolledState<Vm204Status> state)
    {
        if (handlers is null)
        {
            return;
        }

        var vm204State = new Vm204State(state.IsConnected, state.Reading, state.LastContactUtc, state.Problem);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<Vm204State>>())
        {
            try
            {
                handler(this, vm204State);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the poller or the other subscribers.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Vm204Log.SubscriberFailed(_logger, ex);
            }
        }
    }

    private Task CommandAsync(string path, byte mask, CancellationToken cancellationToken)
    {
        // Every failure is thrown as it is, so the poller counts it as a failed poll, as it would a poll's. A refused key
        // is dropped: the poll the poller asks for at once logs in again.
        return RunOnBoardAsync(
            mask,
            async (target, key, token) =>
            {
                return WithOwnRules(
                    ReadStatusAnswer(
                        await SendAsync(target, $"{path}?key={key}&relay={Vm204TraceText.RelayParameter(mask)}", routine: false, token).ConfigureAwait(false),
                        key),
                    target);
            },
            cancellationToken);
    }

    // Under the poller's gate: the app's pulses of the relays in mask, sent to target and answered at answeredAt (a
    // TimeProvider timestamp), count as the app's for lasts.
    private void RememberOwnPulses(byte mask, BoardEndpoint target, long answeredAt, TimeSpan lasts)
    {
        for (var relay = 0; relay < Vm204Api.RelayCount; relay++)
        {
            if ((mask & (1 << relay)) != 0)
            {
                _ownPulses[relay] = new OwnPulse(target, answeredAt, lasts);
            }
        }
    }

    // Under the poller's gate: the status the board at target answered, with the board's own rules. A Timer rule on each
    // relay whose pulse flag is set, unless the app's own pulse sent to target runs there (until OwnPulseMargin after its
    // end), each relay its own unit and none of them one the app can turn off: the firmware has no way to stop a pulse.
    // Null rules while the flags can't be read. A flag that is clear at target ends the app's own pulse there on that
    // relay, so a later pulse there is the board's. An entry for another address is left to that address.
    private Vm204Status WithOwnRules(Vm204Status status, BoardEndpoint target)
    {
        if (status.Pulses is not { } pulses)
        {
            return status with { OwnRules = null };
        }

        List<OwnRule> rules = [];
        for (var relay = 0; relay < Vm204Api.RelayCount; relay++)
        {
            var running = (pulses & (1 << relay)) != 0;
            if (_ownPulses[relay] is { } own)
            {
                var over = _timeProvider.GetElapsedTime(own.AnsweredAt) >= own.Lasts;
                var here = own.Endpoint == target;
                if (over || (here && !running))
                {
                    _ownPulses[relay] = null;
                }

                if (here && !over && running)
                {
                    continue;
                }
            }

            if (running)
            {
                rules.Add(new OwnRule(relay + 1, OwnRuleKind.Timer));
            }
        }

        return status with
        {
            OwnRules = rules.Count == 0
                ? Contactor.Boards.OwnRules.Empty
                : new OwnRules(rules, rules.Select(r => (IReadOnlyCollection<OwnRule>)[r]), rules),
        };
    }

    // A command for relays 1–4 through the poller: at once or BoardNotConnectedException, never queued; nothing for none.
    // What it returns is the board's status right after it, the confirmation.
    private async Task RunOnBoardAsync(byte mask, Func<BoardEndpoint, string, CancellationToken, Task<Vm204Status>> command, CancellationToken cancellationToken)
    {
        if (mask > (1 << Vm204Api.RelayCount) - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(mask), mask, "The VM204 has relays 1–4 only.");
        }

        // The address the whole command goes to, read before the state (BoardPoller.Forget): one that moves while it runs
        // gets nothing more (EnsureSameBoard), and each request is made for it.
        var target = Endpoint;
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        if (mask == 0)
        {
            return;
        }

        // A poll under way gives way; the board's answer, its status right after the command, is the confirmation.
        try
        {
            await _poller.RunCommandAsync(
                async token =>
                {
                    EnsureSameBoard(target);
                    if (Volatile.Read(ref _key) is not { } key)
                    {
                        // Logged out (a refused key, a new login): the poll the poller asks for at once logs in again.
                        throw new BoardNotConnectedException("The VM204 is logging in again; the command was not sent.");
                    }

                    return await command(target, key, token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNoAnswer(ex) || ex is UriFormatException)
        {
            // The poller counted it as a failed poll and reads the board at once.
            throw new BoardNotConnectedException("The VM204 didn't answer; the command may not have been carried out.", ex);
        }
        catch (Exception ex) when (ex is Vm204AccessDeniedException or Vm204ProtocolException or BoardRefusedException)
        {
            // A refusal (BoardRefusedException) is an answer the poller doesn't count; outside it, it is "didn't take".
            // The board answered, but not with a status: counted and read in the same way.
            throw new BoardNotConnectedException($"The VM204 didn't take the command: {ex.Message}", ex);
        }
    }

    // Another board may be at a new address: once the address moved from target, where the command began, or the board
    // was lost, nothing more of the command is sent (issue #699).
    private void EnsureSameBoard(BoardEndpoint target)
    {
        if (Endpoint != target || !_poller.State.IsConnected)
        {
            throw new BoardNotConnectedException("The VM204's address changed, or it was lost: nothing more was sent.");
        }
    }

    // A request that got no answer at all.
    private static bool IsNoAnswer(Exception exception)
    {
        return exception is TimeoutException or HttpRequestException or IOException;
    }

    // Called one at a time, by the poller. Returns the key.
    private async Task<string> LogInAsync(BoardEndpoint target, CancellationToken cancellationToken)
    {
        var login = Login;
        var answer = await SendAsync(
            target,
            $"{Vm204Api.AuthPath}?user={login.Username}&password={login.Password}",
            routine: false,
            cancellationToken,
            hideAnswer: true).ConfigureAwait(false);
        if (answer.StatusCode == HttpStatusCode.BadRequest)
        {
            // The board asks for a login whenever one is set on it: with none, it needs one; with one, it refused it.
            Vm204Log.AccessDenied(_logger);
            var kind = login.IsNone ? ConnectionProblemKind.LoginNeeded : ConnectionProblemKind.LoginRefused;
            throw new Vm204AccessDeniedException(
                "The VM204 refused the user name or password.",
                new ConnectionProblem(kind, Vm204Model.Model));
        }

        EnsureOk(answer);
        var key = Vm204Json.ReadKey(answer.Body);
        Volatile.Write(ref _key, key);
        Vm204Log.LoggedIn(_logger, target.Host, target.Port);
        return key;
    }

    private Vm204Status ReadStatusAnswer(Answer answer, string key)
    {
        if (answer.StatusCode == HttpStatusCode.BadRequest)
        {
            Interlocked.CompareExchange(ref _key, null, key);
            throw new Vm204AccessDeniedException("The VM204 refused the key; the app logs in again.", problem: null);
        }

        EnsureOk(answer);
        var status = Vm204Json.ReadStatus(answer.Body);
        var routine = status.SameSwitches(Interlocked.Exchange(ref _lastTraced, status));
        Trace(BoardTraceDirection.Received, Vm204TraceText.Status(status), answer.Text, isRoutine: routine);
        return status;
    }

    private static void EnsureOk(Answer answer)
    {
        if (answer.StatusCode != HttpStatusCode.OK)
        {
            throw new Vm204ProtocolException(string.Create(
                CultureInfo.InvariantCulture,
                $"The VM204 answered {(int)answer.StatusCode}."));
        }
    }

    /// <summary>
    /// One GET to the board, with a timeout, and its answer read up to <see cref="Vm204Api.MaxResponseBytes"/>. Traces
    /// the request; a 200 status answer is traced by the caller, which knows what it says.
    /// </summary>
    private async Task<Answer> SendAsync(BoardEndpoint target, string pathAndQuery, bool routine, CancellationToken cancellationToken, bool hideAnswer = false)
    {
        if (!Vm204Api.QueryFits(pathAndQuery))
        {
            // Never sent: the firmware would copy it past the end of a 64-byte buffer (Vm204Api.MaxQueryLength).
            throw new BoardNotConnectedException("The request is too long for the VM204; it was not sent.");
        }

        var shown = $"GET {Vm204TraceText.Redact(pathAndQuery)}";
        Trace(BoardTraceDirection.Sent, Vm204TraceText.Request(pathAndQuery), shown, isRoutine: routine);
        try
        {
            return await SendCoreAsync(target, pathAndQuery, hideAnswer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or Vm204ProtocolException or UriFormatException)
        {
            // One failed poll doesn't lose the connection, so it shows here; the reason never holds the query.
            Trace(BoardTraceDirection.None, $"No answer: {ex.Message}", isError: true);
            throw;
        }
    }

    private async Task<Answer> SendCoreAsync(BoardEndpoint target, string pathAndQuery, bool hideAnswer, CancellationToken cancellationToken)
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
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > Vm204Api.MaxResponseBytes)
            {
                throw new Vm204ProtocolException($"The VM204's answer is longer than {Vm204Api.MaxResponseBytes} bytes.");
            }

            var body = await ReadCappedAsync(response.Content, linked.Token).ConfigureAwait(false);
            // A login's answer never shows: a 200 holds the key, and whatever else came back might repeat the password.
            var text = hideAnswer && response.StatusCode != HttpStatusCode.OK
                ? Vm204TraceText.Answer((int)response.StatusCode, null)
                : Vm204TraceText.Answer((int)response.StatusCode, Encoding.UTF8.GetString(body), hideAnswer);
            var answer = new Answer(response.StatusCode, body, text);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                Trace(BoardTraceDirection.Received, Refusal(pathAndQuery, response.StatusCode), text, isError: true);
            }
            else if (hideAnswer)
            {
                Trace(BoardTraceDirection.Received, "Logged in", text);
            }

            return answer;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The VM204 did not answer within {RequestTimeout.TotalSeconds} s.");
        }
    }

    private static string Refusal(string pathAndQuery, HttpStatusCode statusCode)
    {
        if (statusCode != HttpStatusCode.BadRequest)
        {
            return string.Create(CultureInfo.InvariantCulture, $"The board answered {(int)statusCode}");
        }

        return pathAndQuery.StartsWith(Vm204Api.AuthPath, StringComparison.Ordinal)
            ? "Wrong user name or password"
            : "The board refused the key";
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[Vm204Api.MaxResponseBytes + 1];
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

            if (total > Vm204Api.MaxResponseBytes)
            {
                throw new Vm204ProtocolException($"The VM204's answer is longer than {Vm204Api.MaxResponseBytes} bytes.");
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
                Vm204Log.SubscriberFailed(_logger, ex);
            }
        }
    }

    private sealed record Answer(HttpStatusCode StatusCode, byte[] Body, string Text);

    private sealed record OwnPulse(BoardEndpoint Endpoint, long AnsweredAt, TimeSpan Lasts);
}
