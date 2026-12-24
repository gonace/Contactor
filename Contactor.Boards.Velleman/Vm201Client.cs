using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contactor.Boards.Velleman;

/// <summary>
/// Holds exactly one connection to the VM201 board, logs in, tracks the status the board pushes and reconnects with
/// exponential backoff. A refused login isn't tried again in that loop, as on the polled boards (Issue #537): see
/// <see cref="RunAsync"/>. Commands go through one channel per connection, so only one writer touches the socket.
/// Commands are never queued while disconnected: they fail at once with <see cref="BoardNotConnectedException"/>. A
/// command cancelled before the writer takes it is not sent.
/// </summary>
public sealed class Vm201Client
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long it waits before it tries a refused login that logged in before once more: the polled boards' time
    /// (<see cref="BoardPoller{TReading}.AskedToWaitPause"/>, Issue #522).
    /// </summary>
    public static readonly TimeSpan RefusedLoginPause = BoardPoller<Vm201State>.AskedToWaitPause;

    /// <summary>
    /// How long a refused login that logged in before is still tried, from the first refusal: the polled boards' time
    /// (<see cref="BoardPoller{TReading}.RefusedLoginRetries"/>). After that it is held as a login that never worked.
    /// </summary>
    public static readonly TimeSpan RefusedLoginRetries = BoardPoller<Vm201State>.RefusedLoginRetries;

    /// <summary>The <see cref="Vm201TraceKind.ConnectionLost"/> detail when the app itself ended the connection.</summary>
    public const string StoppedByApp = "Closed by the app.";

    // A command waits here only while the writer is busy with the one before it.
    private const int CommandQueueCapacity = 32;

    private readonly Vm201Options _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<Vm201Client> _logger;
    private readonly TimeSpan _keepAlive;
    private readonly TimeSpan _idleTimeout;
    private Vm201State _state = Vm201State.Initial;

    // The state is written, and its change reported, under this lock, so a status from the old address can't overtake
    // SetEndpoint's reset.
    private readonly Lock _stateLock = new();
    private BoardEndpoint _endpoint;
    private Vm201Login _login;

    // Which address and login a connection is for: SetEndpoint and SetLogin move on to the next, so a refused login
    // from the connection before is dropped. Under _stateLock.
    private int _logins;

    // Whether the login in use logged in since the last new address or login, and when the board first refused it after
    // that. Under _stateLock. "Check again" (TryAgain) keeps them: it is the same login.
    private readonly RefusedLogin _refusedLogin = new();

    // The current connection attempt (connect, session and the wait after it); SetEndpoint cancels it to move at once.
    private CancellationTokenSource? _attempt;
    private readonly TcpBoardLine _line = new();
    private Session? _session;
    private int _running;

    public Vm201Client(IOptions<Vm201Options> options, TimeProvider timeProvider, ILogger<Vm201Client> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;

        if (_options.KeepAliveSeconds < 1)
        {
            throw new ArgumentException("Vm201:KeepAliveSeconds must be at least 1.", nameof(options));
        }

        // Fail at start, not on the first connection, if the credentials cannot be sent.
        _login = Vm201Login.TryCreate(_options.Username, _options.Password, out var loginError)
            ?? throw new ArgumentException($"Vm201:Username or Vm201:Password can't be sent to the board: {loginError}", nameof(options));

        _endpoint = new BoardEndpoint(_options.Host, _options.Port);
        _keepAlive = TimeSpan.FromSeconds(_options.KeepAliveSeconds);
        _idleTimeout = _keepAlive * 2;
    }

    /// <summary>The board's last reported status.</summary>
    public Vm201State State => Volatile.Read(ref _state);

    /// <summary>Where the client connects: <c>Vm201:Host</c>/<c>Port</c> until <see cref="SetEndpoint"/> moves it.</summary>
    public BoardEndpoint Endpoint => Volatile.Read(ref _endpoint);

    /// <summary>The login it sends: <c>Vm201:Username</c>/<c>Password</c> until <see cref="SetLogin"/> changes it.</summary>
    public Vm201Login Login => Volatile.Read(ref _login);

    /// <summary>
    /// Uses another login from the next connection, and reconnects at once so it is tried straight away. Nothing
    /// happens if the login is the same.
    /// </summary>
    public void SetLogin(Vm201Login login)
    {
        ArgumentNullException.ThrowIfNull(login);
        if (Interlocked.Exchange(ref _login, login).Equals(login))
        {
            return;
        }

        Vm201Log.LoginChanged(_logger, login.IsNone);

        // The problem was about the old login.
        lock (_stateLock)
        {
            _logins++;
            _refusedLogin.Forget();
            ClearProblem();
        }

        Reconnect();
    }

    /// <summary>
    /// Moves the client to another board address: the board's state is forgotten (another board may be there), the
    /// current connection (or attempt, or wait before the next one) ends at once and the client connects to the new
    /// address. Nothing happens if the address is the same.
    /// </summary>
    public void SetEndpoint(BoardEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Interlocked.Exchange(ref _endpoint, endpoint) == endpoint)
        {
            return;
        }

        Vm201Log.EndpointChanged(_logger, endpoint.Host, endpoint.Port);

        // Another board may be at the new address: nothing is known about it until it answers, and a status from the
        // old one still on its way is dropped (ApplyStatus). A state that already says so isn't raised again, e.g.
        // when the saved address is set at start. A problem was about the old address: Initial has none.
        lock (_stateLock)
        {
            _logins++;
            _refusedLogin.Forget();
            if (!Equals(State, Vm201State.Initial))
            {
                SetState(Vm201State.Initial);
            }
        }

        Reconnect();
    }

    /// <summary>
    /// A person's "Check again" while the board isn't connected: ends the wait (also the one after a refused login,
    /// which only this or a new address or login ends) and connects again at once, with the problem cleared until the
    /// board answers again. The login is the same: whether it worked before, and since when the board refuses it, are
    /// kept. Nothing happens while the board is connected.
    /// </summary>
    public void TryAgain()
    {
        lock (_stateLock)
        {
            if (State.IsConnected)
            {
                return;
            }

            // A problem from the attempt before still on its way is dropped.
            _logins++;
            ClearProblem();
        }

        Reconnect();
    }

    // Ends the current connection, attempt or wait, so the next one starts at once with what was just set.
    private void Reconnect()
    {
        try
        {
            Volatile.Read(ref _attempt)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // That attempt had just ended; the next one reads the new setting.
        }
    }

    /// <summary>
    /// Raised whenever <see cref="State"/> changes: on the connection's read loop for every status from the board
    /// (including the keep-alive) and when the connection is lost, and on the caller's thread when
    /// <see cref="SetEndpoint"/> forgets the state. Raised while a lock is held: handlers must be quick and must not
    /// block.
    /// </summary>
    public event EventHandler<Vm201State>? StateChanged;

    /// <summary>
    /// Raised for every packet to and from the board and every step of the connection (connecting, lost, the wait
    /// before the next attempt, skipped bytes), so a debugging view can show what the board does. A user name or
    /// password packet comes without its content. Raised on the connection's loops: handlers must be quick and must
    /// not block.
    /// </summary>
    public event EventHandler<Vm201TraceEntry>? Traced;

    public Task TurnOnAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return SendAsync(Vm201PacketCodec.Encode(Vm201Command.On, mask), cancellationToken);
    }

    public Task TurnOffAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return SendAsync(Vm201PacketCodec.Encode(Vm201Command.Off, mask), cancellationToken);
    }

    /// <summary>
    /// Pulses the relays in <paramref name="mask"/>: the board turns them on, and off again by itself after
    /// <paramref name="length"/>. Throws <see cref="ArgumentOutOfRangeException"/>, before anything is sent, for a length
    /// the board can't take exactly (<see cref="Vm201Pulse.TryEncode"/>).
    /// </summary>
    public Task PulseAsync(byte mask, TimeSpan length, CancellationToken cancellationToken = default)
    {
        if (!Vm201Pulse.TryEncode(length, out var time, out var unit))
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                length,
                "The VM201 pulses for whole seconds up to 99 s, whole minutes up to 99 min or whole hours up to 99 h.");
        }

        return SendAsync(Vm201PacketCodec.Encode(Vm201Command.Pulse, [mask, time, unit]), cancellationToken);
    }

    public Task RequestStatusAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync(Vm201PacketCodec.Encode(Vm201Command.StatusRequest), cancellationToken);
    }

    /// <summary>
    /// Turns off the board's own timer programs for the channels in <paramref name="mask"/> (CMD_TMR_DIS); the others
    /// are left as they are.
    /// </summary>
    public Task TurnOffTimersAsync(byte mask, CancellationToken cancellationToken = default)
    {
        return SendAsync(Vm201PacketCodec.Encode(Vm201Command.TimerDisable, mask), cancellationToken);
    }

    /// <summary>
    /// Connects and keeps the connection open until <paramref name="cancellationToken"/> is cancelled. Never throws
    /// because of the board; it logs and reconnects. Call it once, e.g. from a hosted service. A login the board refused
    /// (<see cref="ConnectionProblemKind.LoginRefused"/>) isn't tried again in the backoff loop, as on the polled boards
    /// (Issue #537): one that never logged in since the last new address or login is held, with no timer, until
    /// <see cref="SetLogin"/>, <see cref="SetEndpoint"/> or <see cref="TryAgain"/>; one that logged in before is tried
    /// every <see cref="RefusedLoginPause"/> for <see cref="RefusedLoginRetries"/> from the first refusal, and then held.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            throw new InvalidOperationException("The VM201 client is already running.");
        }

        try
        {
            var backoff = MinBackoff;
            while (!cancellationToken.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Volatile.Write(ref _attempt, attempt);
                var (loggedIn, refused) = await RunSessionAsync(attempt.Token).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (loggedIn || attempt.IsCancellationRequested)
                {
                    backoff = MinBackoff;
                }

                // A new address: straight there, no wait.
                if (attempt.IsCancellationRequested)
                {
                    continue;
                }

                // Never a refused login in a loop (Issue #537): the same login gets the same answer. Only SetLogin,
                // SetEndpoint or TryAgain end a hold, by cancelling the attempt.
                var wait = refused ? RefusedLoginWait() : backoff;
                if (wait == Timeout.InfiniteTimeSpan)
                {
                    Vm201Log.Held(_logger);
                    Trace(Vm201TraceKind.Held);
                }
                else
                {
                    Vm201Log.Reconnecting(_logger, wait.TotalSeconds);
                    Trace(Vm201TraceKind.Reconnecting, detail: ((int)wait.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                try
                {
                    // No timer for the hold: only a cancel ends it.
                    await (wait == Timeout.InfiniteTimeSpan
                        ? Task.Delay(Timeout.InfiniteTimeSpan, attempt.Token)
                        : Task.Delay(wait, _timeProvider, attempt.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A new address during the wait.
                    backoff = MinBackoff;
                    continue;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                finally
                {
                    Volatile.Write(ref _attempt, null);
                }

                if (!refused)
                {
                    backoff = backoff * 2 > MaxBackoff ? MaxBackoff : backoff * 2;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task SendAsync(byte[] packet, CancellationToken cancellationToken)
    {
        // A cancelled command is never queued, so it can't reach the board after the caller gave up on it.
        cancellationToken.ThrowIfCancellationRequested();

        var session = Volatile.Read(ref _session);
        if (session is null || !State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        var write = new PendingWrite(packet, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!session.Commands.Writer.TryWrite(write))
        {
            throw new BoardNotConnectedException("The VM201 connection is closing or busy; the command was not sent.");
        }

        // A cancel while the command waits in the queue drops it: the writer skips it and the caller sees the cancel.
        // Once the writer has taken it, the cancel comes too late: the caller waits for the write's own outcome, so it
        // is never told "cancelled" for a command the board gets. That wait ends with the write or with the connection.
        using var registration = cancellationToken.UnsafeRegister(
            static (state, token) => ((PendingWrite)state!).TryCancel(token),
            write);
        await write.Completion!.Task.ConfigureAwait(false);
    }

    // After a refused login: held (infinite) for a login that never logged in since the last new address or login, or
    // once its RefusedLoginRetries from the first refusal are over. Otherwise the next try after RefusedLoginPause.
    private TimeSpan RefusedLoginWait()
    {
        lock (_stateLock)
        {
            return _refusedLogin.WaitAfterRefusal(_timeProvider.GetUtcNow());
        }
    }

    /// <summary>
    /// One connection, from connect to close. Returns whether the login succeeded, which resets the backoff, and whether
    /// the board refused the login, which isn't tried again in the backoff loop.
    /// </summary>
    private async Task<(bool LoggedIn, bool Refused)> RunSessionAsync(CancellationToken cancellationToken)
    {
        var loggedIn = false;
        var refused = false;
        Session? session = null;
        using var tcp = _line.Create();

        // Before the address: a SetEndpoint in between moves on from both, so nothing from this connection is kept.
        int logins;
        lock (_stateLock)
        {
            logins = _logins;
        }

        var endpoint = Endpoint;
        var askedWithoutLogin = new StrongBox<bool>();

        try
        {
            Vm201Log.Connecting(_logger, endpoint.Host, endpoint.Port);
            Trace(Vm201TraceKind.Connecting, detail: $"{endpoint.Host}:{endpoint.Port}");
            await WithTimeoutAsync(
                token => tcp.ConnectAsync(endpoint.Host, endpoint.Port, token).AsTask(),
                ConnectTimeout,
                "connect",
                cancellationToken).ConfigureAwait(false);

            var stream = tcp.GetStream();
            var decoder = new Vm201PacketDecoder(_logger);
            decoder.Discarded += (_, count) => Trace(
                Vm201TraceKind.DiscardedBytes,
                detail: count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var reader = new Vm201PacketReader(stream, decoder);
            await WithTimeoutAsync(
                token => LoginAsync(stream, reader, askedWithoutLogin, token),
                LoginTimeout,
                "log in",
                cancellationToken).ConfigureAwait(false);
            loggedIn = true;
            Vm201Log.LoggedIn(_logger, endpoint.Host, endpoint.Port);
            lock (_stateLock)
            {
                ClearProblem();

                // The login works, and the time of its refusals starts over. Not for the login before a new one.
                if (logins == _logins)
                {
                    _refusedLogin.Worked();
                }
            }

            session = new Session();
            Volatile.Write(ref _session, session);
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var readLoop = ReadLoopAsync(reader, session, endpoint, sessionCts.Token);
            var writeLoop = WriteLoopAsync(stream, session, sessionCts.Token);
            var keepAliveLoop = KeepAliveLoopAsync(session, sessionCts.Token);

            // Whichever loop ends first ends the connection: the board closed it, a read or write failed, or the
            // board went silent.
            var first = await Task.WhenAny(readLoop, writeLoop).ConfigureAwait(false);
            await sessionCts.CancelAsync().ConfigureAwait(false);
            session.Close();
            await IgnoreFailureAsync(readLoop).ConfigureAwait(false);
            await IgnoreFailureAsync(writeLoop).ConfigureAwait(false);
            await IgnoreFailureAsync(keepAliveLoop).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                // Not while an ON may be stuck in the network: the goodbye's wait could let it through as the app stops, or
                // after the board was removed (issue #706). An OFF stuck behind it is thrown away too: the board takes them in
                // order, so it can't get the OFF without the ON.
                if (!session.HasUnshownOn)
                {
                    await SayGoodbyeAsync(tcp).ConfigureAwait(false);
                }

                Trace(Vm201TraceKind.ConnectionLost, detail: StoppedByApp);
            }
            else
            {
                // Rethrows the loop's failure for the log below; a clean close by the board just returns.
                await first.ConfigureAwait(false);
                Vm201Log.ClosedByBoard(_logger);
                Trace(Vm201TraceKind.ConnectionLost, detail: "The board closed the connection.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down, or SetEndpoint or SetLogin moving the connection.
            Trace(Vm201TraceKind.ConnectionLost, detail: StoppedByApp);
        }
        catch (Vm201AccessDeniedException)
        {
            // Not once the app moved the connection: the refusal may be for the login or address before. A move that
            // comes after this check, also from a trace's subscriber, is caught by SetProblem.
            var current = !cancellationToken.IsCancellationRequested;
            Vm201Log.AccessDenied(_logger);
            Trace(Vm201TraceKind.ConnectionLost, detail: "The board rejected the user name or password.");
            if (current)
            {
                var kind = askedWithoutLogin.Value ? ConnectionProblemKind.LoginNeeded : ConnectionProblemKind.LoginRefused;
                SetProblem(new ConnectionProblem(kind, Vm201Model.Model), logins);

                // A login is needed: the usual backoff, as on the polled boards.
                refused = kind == ConnectionProblemKind.LoginRefused;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException)
        {
            Vm201Log.ConnectionLost(_logger, ex.Message);
            Trace(Vm201TraceKind.ConnectionLost, detail: ex.Message);

            // No answer: the board no longer says why, so the screens say "no contact" again.
            ClearProblem(logins);
        }
#pragma warning disable CA1031 // The reconnect loop must survive anything a connection throws.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Vm201Log.UnexpectedError(_logger, ex);
            Trace(Vm201TraceKind.ConnectionLost, detail: ex.Message);
            ClearProblem(logins);
        }
        finally
        {
            session?.Close();
            Volatile.Write(ref _session, null);

            // Nothing the board hasn't got is sent later: a command stuck in the network never switches a relay once the
            // app has given up on the connection, or let the board go.
            _line.End(tcp);
            SetDisconnected();
        }

        return (loggedIn, refused);
    }

    // Sets askedWithoutLogin when the board asks for a login and the app has none: its refusal then means one is needed.
    private async Task LoginAsync(Stream stream, Vm201PacketReader reader, StrongBox<bool> askedWithoutLogin, CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            Received(packet);
            switch (packet.Command)
            {
                case Vm201Command.LoggedIn:
                    return;
                case Vm201Command.Auth:
                    Vm201Log.LoginRequired(_logger);
                    var login = Login;
                    askedWithoutLogin.Value = login.IsNone;
                    await SendAsync(
                        stream,
                        Vm201PacketCodec.Encode(Vm201Command.Username, Vm201PacketCodec.EncodeCredential(login.Username)),
                        cancellationToken).ConfigureAwait(false);
                    await SendAsync(
                        stream,
                        Vm201PacketCodec.Encode(Vm201Command.Password, Vm201PacketCodec.EncodeCredential(login.Password)),
                        cancellationToken).ConfigureAwait(false);
                    break;
                case Vm201Command.AccessDenied:
                    throw new Vm201AccessDeniedException();
                case Vm201Command.Closed:
                    throw new IOException("The VM201 closed the connection during login.");
                default:
                    Vm201Log.IgnoredPacket(_logger, (char)packet.Command);
                    break;
            }
        }
    }

    /// <summary>
    /// Reads until the board closes the session. Fails if nothing arrives within the idle timeout, which also catches
    /// a half-open connection where the socket never reports an error.
    /// </summary>
    private async Task ReadLoopAsync(Vm201PacketReader reader, Session session, BoardEndpoint endpoint, CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await WithTimeoutAsync(
                token => reader.ReadAsync(token).AsTask(),
                _idleTimeout,
                "receive anything",
                cancellationToken).ConfigureAwait(false);
            Received(packet);

            switch (packet.Command)
            {
                case Vm201Command.Status:
                    ApplyStatus(packet, endpoint);
                    if (packet.Data.Length == Vm201Command.StatusDataLength)
                    {
                        session.Shown(packet.Data.Span[0]);
                    }

                    break;
                case Vm201Command.Name:
                    // The board's channel names may contain firmware garbage; the app keeps its own names.
                    break;
                case Vm201Command.Closed:
                    return;
                default:
                    Vm201Log.IgnoredPacket(_logger, (char)packet.Command);
                    break;
            }
        }
    }

    private async Task WriteLoopAsync(Stream stream, Session session, CancellationToken cancellationToken)
    {
        await foreach (var write in session.Commands.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!write.TryTake())
            {
                // Its caller cancelled it while it waited; it is not sent.
                continue;
            }

            try
            {
                session.Sending(write.Packet);

                // The Sent trace's handlers run inside this call, so before the caller's task completes.
                await SendAsync(stream, write.Packet, cancellationToken).ConfigureAwait(false);
                write.Completion?.TrySetResult();
            }
            catch (Exception ex)
            {
                write.Completion?.TrySetException(
                    new BoardNotConnectedException("The VM201 connection failed; the command was not sent.", ex));
                throw;
            }
        }
    }

    private async Task KeepAliveLoopAsync(Session session, CancellationToken cancellationToken)
    {
        var request = Vm201PacketCodec.Encode(Vm201Command.StatusRequest);
        while (true)
        {
            await Task.Delay(_keepAlive, _timeProvider, cancellationToken).ConfigureAwait(false);

            // Nobody waits for a keep-alive; if the queue is full or closed the idle timeout decides.
            session.Commands.Writer.TryWrite(new PendingWrite(request, null));
        }
    }

    // Every packet to the board goes through here, so Vm201:LogPackets sees all of them.
    private async Task SendAsync(Stream stream, byte[] packet, CancellationToken cancellationToken)
    {
        if (_options.LogPackets && _logger.IsEnabled(LogLevel.Information))
        {
            var described = Vm201PacketTrace.Describe(packet);
            Vm201Log.PacketSent(_logger, described);
        }

        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        if (Traced is not null)
        {
            Trace(Vm201TraceKind.Sent, Vm201TraceEntry.Redact(packet));
        }
    }

    private void Received(Vm201Packet packet)
    {
        if (_options.LogPackets && _logger.IsEnabled(LogLevel.Information))
        {
            var described = Vm201PacketTrace.Describe(Vm201PacketCodec.Encode(packet.Command, packet.Data.Span));
            Vm201Log.PacketReceived(_logger, described);
        }

        if (Traced is not null)
        {
            var frame = Vm201PacketCodec.Encode(packet.Command, packet.Data.Span);
            Trace(Vm201TraceKind.Received, Vm201TraceEntry.Redact(frame));
        }
    }

    private void Trace(Vm201TraceKind kind, ReadOnlyMemory<byte> frame = default, string? detail = null)
    {
        var handlers = Traced;
        if (handlers is null)
        {
            return;
        }

        var entry = new Vm201TraceEntry(_timeProvider.GetUtcNow(), kind, frame, detail);

        // As for StateChanged: one failing subscriber can't break the others or the connection.
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<Vm201TraceEntry>>())
        {
            try
            {
                handler(this, entry);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the connection.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Vm201Log.SubscriberFailed(_logger, ex);
            }
        }
    }

    // A status from an address SetEndpoint has moved away from is dropped.
    private void ApplyStatus(Vm201Packet packet, BoardEndpoint from)
    {
        if (packet.Data.Length != Vm201Command.StatusDataLength)
        {
            Vm201Log.InvalidStatus(_logger, packet.Data.Length);
            return;
        }

        var data = packet.Data.Span;
        SetState(new Vm201State(true, data[0], data[1], (data[2] & 1) != 0, _timeProvider.GetUtcNow()), from);
    }

    // Only for the address and login the connection was for; the same problem again is no change.
    private void SetProblem(ConnectionProblem problem, int logins)
    {
        lock (_stateLock)
        {
            var state = State;
            if (logins != _logins || Equals(state.Problem, problem))
            {
                return;
            }

            SetState(state with { Problem = problem });
        }
    }

    // Only for the address and login the connection was for: a problem a newer one reported stays.
    private void ClearProblem(int logins)
    {
        lock (_stateLock)
        {
            if (logins == _logins)
            {
                ClearProblem();
            }
        }
    }

    // Callers hold _stateLock.
    private void ClearProblem()
    {
        var state = State;
        if (state.Problem is not null)
        {
            SetState(state with { Problem = null });
        }
    }

    private void SetDisconnected()
    {
        lock (_stateLock)
        {
            var state = State;
            if (state.IsConnected)
            {
                SetState(state with { IsConnected = false });
            }
        }
    }

    // With from set, only while the client is still at that address.
    private void SetState(Vm201State state, BoardEndpoint? from = null)
    {
        lock (_stateLock)
        {
            if (from is not null && !Equals(from, Endpoint))
            {
                return;
            }

            Volatile.Write(ref _state, state);
            RaiseStateChanged(state);
        }
    }

    private void RaiseStateChanged(Vm201State state)
    {
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        // Call each handler on its own so one failing subscriber cannot break the others or the connection.
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<Vm201State>>())
        {
            try
            {
                handler(this, state);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the connection.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Vm201Log.SubscriberFailed(_logger, ex);
            }
        }
    }

    private async Task<T> WithTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout,
        string what,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await operation(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The VM201 did not {what} within {timeout.TotalSeconds} s.");
        }
    }

    private async Task WithTimeoutAsync(
        Func<CancellationToken, Task> operation,
        TimeSpan timeout,
        string what,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await operation(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The VM201 did not {what} within {timeout.TotalSeconds} s.");
        }
    }

    // Sends CMD_CLOSED and waits, for at most a second, until the board has closed its side: it has then got everything
    // sent before, which the abort after this would throw away.
    private async Task SayGoodbyeAsync(TcpClient tcp)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1), _timeProvider);
            var stream = tcp.GetStream();
            await SendAsync(stream, Vm201PacketCodec.Encode(Vm201Command.Closed), cts.Token).ConfigureAwait(false);
            var rest = new byte[256];
            while (await stream.ReadAsync(rest, cts.Token).ConfigureAwait(false) > 0)
            {
                // What the board still had to say.
            }
        }
#pragma warning disable CA1031 // Best effort on shutdown; the socket is closed right after.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static async Task IgnoreFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The first failure is reported by the caller; the others are consequences of it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// A command in the queue. Exactly one side claims it: the writer (<see cref="TryTake"/>), which then sends it, or
    /// the caller's cancel (<see cref="TryCancel"/>), which drops it.
    /// </summary>
    private sealed class PendingWrite
    {
        private const int Queued = 0;
        private const int Taken = 1;
        private const int Cancelled = 2;
        private int _state = Queued;

        public PendingWrite(byte[] packet, TaskCompletionSource? completion)
        {
            Packet = packet;
            Completion = completion;
        }

        public byte[] Packet { get; }

        /// <summary>Null for a keep-alive, which nobody waits for.</summary>
        public TaskCompletionSource? Completion { get; }

        /// <summary>The writer takes it to send it; false if its caller cancelled it first.</summary>
        public bool TryTake()
        {
            return Interlocked.CompareExchange(ref _state, Taken, Queued) == Queued;
        }

        /// <summary>Drops it while it still waits in the queue; does nothing once the writer has taken it.</summary>
        public void TryCancel(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Queued) == Queued)
            {
                Completion?.TrySetCanceled(cancellationToken);
            }
        }
    }

    private sealed class Session
    {
        // The relays sent an ON or a pulse that no status has shown on since.
        private int _unshownOn;

        public Channel<PendingWrite> Commands { get; } = Channel.CreateBounded<PendingWrite>(
            new BoundedChannelOptions(CommandQueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public bool HasUnshownOn => Volatile.Read(ref _unshownOn) != 0;

        /// <summary>Notes a command as it is sent. A packet's third byte is its command, and the fourth its relays.</summary>
        public void Sending(byte[] packet)
        {
            switch (packet[2])
            {
                case Vm201Command.On or Vm201Command.Pulse:
                    Interlocked.Or(ref _unshownOn, packet[3]);
                    break;
                case Vm201Command.Off:
                    Interlocked.And(ref _unshownOn, ~packet[3]);
                    break;
                default:
                    break;
            }
        }

        /// <summary>A status shows these relays on.</summary>
        public void Shown(byte relaysOn)
        {
            Interlocked.And(ref _unshownOn, ~relaysOn);
        }

        /// <summary>Stops new commands and fails every command that was not written.</summary>
        public void Close()
        {
            Commands.Writer.TryComplete();
            while (Commands.Reader.TryRead(out var write))
            {
                write.Completion?.TrySetException(
                    new BoardNotConnectedException("The VM201 connection was lost; the command was not sent."));
            }
        }
    }
}
