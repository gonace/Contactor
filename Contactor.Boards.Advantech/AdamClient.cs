using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contactor.Boards.Advantech;

/// <summary>
/// Talks to an Advantech ADAM module over Modbus TCP (<see cref="AdamApi"/>): polls its relays (FC 01) and digital inputs
/// (FC 02) through <see cref="BoardPoller{TReading}"/>, and switches relays one at a time (FC 05). One TCP connection and
/// one request at a time (the poller sees to it), each waiting for its answer, which must come within
/// <see cref="RequestTimeout"/>. A request without an answer or with an unreadable one closes the connection, since
/// what comes next can't be trusted to be in step, and the next request opens a new one. A poll that a command cancels
/// keeps the connection: its late answer is skipped by its transaction id.
/// Commands are never queued: without a connection they fail at once with <see cref="BoardNotConnectedException"/>, a
/// poll under way gives way to them, and the module's state right after them is reported at once. Modbus has no login.
/// </summary>
public sealed class AdamClient : IPolledBoard<AdamStatus>, IDisposable, IAsyncDisposable
{
    /// <summary>How long a request may take before it counts as unanswered; also the limit to connect.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    // Bytes waiting before a request were sent unasked; more than this and the connection is opened afresh.
    private const int MaxSkippedBytes = 4096;

    // Requests given up on whose answer may still come; more than this and the connection is opened afresh.
    private const int MaxLateAnswers = 8;

    private readonly BoardModel _model;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AdamClient> _logger;
    private readonly BoardPoller<AdamStatus> _poller;

    // The transaction ids of requests on this connection that a command cancelled: their answers may still come. Only
    // used under the poller's lock, as the connection.
    private readonly HashSet<ushort> _late = [];

    private BoardEndpoint _endpoint;

    // The connection; only used under the poller's lock (a connect, a poll or a command), and by Dispose.
    private readonly TcpBoardLine _line = new();
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private AdamStatus? _lastTraced;
    private int _wasConnected;
    private int _disposed;
    private int _transaction;

    public AdamClient(IOptions<AdamOptions> options, BoardModel model, TimeProvider timeProvider, ILogger<AdamClient> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        if (!AdamModels.IsAdam(model))
        {
            throw new ArgumentException($"{model.Name} isn't an ADAM module.", nameof(model));
        }

        var settings = options.Value;
        if (settings.PollSeconds < 1)
        {
            throw new ArgumentException("Advantech:PollSeconds must be at least 1.", nameof(options));
        }

        _model = model;
        _endpoint = new BoardEndpoint(settings.Host, settings.Port);
        _timeProvider = timeProvider;
        _logger = logger;
        _poller = new BoardPoller<AdamStatus>(this, timeProvider)
        {
            PollInterval = TimeSpan.FromSeconds(settings.PollSeconds),
        };
    }

    /// <summary>
    /// Raised when the relays or inputs change, and when the connection is lost or comes back; not on a poll that changed
    /// nothing. On the poller's loop: handlers must be quick.
    /// </summary>
    public event EventHandler<AdamState>? StateChanged;

    /// <summary>Every request and answer and every connection step, in plain words. Handlers must be quick.</summary>
    public event EventHandler<BoardTraceEntry>? Traced;

    /// <summary>The model it talks to: how many relays and inputs to read.</summary>
    public BoardModel Model => _model;

    /// <summary>The latest state; refreshed on every poll, so its last contact is always current.</summary>
    public AdamState State
    {
        get
        {
            var state = _poller.State;
            return new AdamState(state.IsConnected, state.Reading, state.LastContactUtc);
        }
    }

    /// <summary>Where the client connects: <c>Advantech:Host</c>/<c>Port</c> until <see cref="SetEndpoint"/> moves it.</summary>
    public BoardEndpoint Endpoint => Volatile.Read(ref _endpoint);

    /// <summary>Moves to another address at once; nothing happens if it is the same.</summary>
    public void SetEndpoint(BoardEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Endpoint == endpoint)
        {
            return;
        }

        // Another module may be at the new address: nothing is known about it until it answers.
        _poller.Forget(() => Volatile.Write(ref _endpoint, endpoint));
        _logger.EndpointChanged(endpoint.Host, endpoint.Port);
        _poller.Restart();
    }

    /// <summary>Polls until cancelled. Never throws because of the module. Call it once.</summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        return _poller.RunAsync(cancellationToken);
    }

    /// <summary>Turns on the relays in <paramref name="mask"/> (bit 0 = relay 1), one request each.</summary>
    public Task<ulong> TurnOnAsync(ulong mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(mask, relay => AdamModbus.WriteSingleCoil(NextTransaction(), relay, on: true), cancellationToken);
    }

    /// <summary>Turns off the relays in <paramref name="mask"/> (bit 0 = relay 1), one request each.</summary>
    public Task<ulong> TurnOffAsync(ulong mask, CancellationToken cancellationToken = default)
    {
        return CommandAsync(mask, relay => AdamModbus.WriteSingleCoil(NextTransaction(), relay, on: false), cancellationToken);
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
    /// Ends the connection once the poll or command under way has ended (at most the poller's
    /// <see cref="BoardPoller{TReading}.DisposeWait"/>): nothing new starts, and nothing is left using the connection
    /// when it closes. A command that outlasts the wait throws <see cref="BoardNotConnectedException"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _poller.DisposeAsync().ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        // The poller first, so no new poll or command starts; then nothing opens a new connection. A request already
        // under way goes on until Close breaks its connection under it, and then fails as unanswered.
        _poller.Dispose();
        Interlocked.Exchange(ref _disposed, 1);
        Close();
    }

    Task IPolledBoard<AdamStatus>.ConnectAsync(CancellationToken cancellationToken)
    {
        return OpenAsync(cancellationToken);
    }

    Task<AdamStatus> IPolledBoard<AdamStatus>.ReadAsync(CancellationToken cancellationToken)
    {
        return ReadStatusAsync(cancellationToken);
    }

    void IPolledBoard<AdamStatus>.OnStateChanged(PolledState<AdamStatus> state)
    {
        var wasConnected = Interlocked.Exchange(ref _wasConnected, state.IsConnected ? 1 : 0) == 1;
        if (state.IsConnected && !wasConnected)
        {
            var endpoint = Endpoint;
            _logger.Connected(endpoint.Host, endpoint.Port);
        }

        Raise(StateChanged, new AdamState(state.IsConnected, state.Reading, state.LastContactUtc));
    }

    void IPolledBoard<AdamStatus>.OnStep(BoardPollStep kind, string? detail)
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
            case BoardPollStep.Stopped:
                ForgetLastStatus();
                Trace(BoardTraceDirection.None, "The app closed the connection");
                break;
            default:
                break;
        }
    }

    // A request that got no answer at all: it counts as a failed poll, whether a poll or a command sent it.
    private static bool IsNoAnswer(Exception exception)
    {
        return exception is TimeoutException or IOException or SocketException;
    }

    // The seconds of RequestTimeout as a message says them: "5".
    private static string TimeoutSeconds => RequestTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);

    // The next transaction id; it wraps after 65535.
    private ushort NextTransaction()
    {
        return unchecked((ushort)Interlocked.Increment(ref _transaction));
    }

    // Sends request(relay) for every relay in the mask: an ON or an OFF.
    private async Task<ulong> CommandAsync(ulong mask, Func<int, AdamRequest> request, CancellationToken cancellationToken)
    {
        if (!_model.Capabilities.AllRelays.ContainsAll(new ChannelMask(mask)))
        {
            throw new ArgumentOutOfRangeException(nameof(mask), mask, $"The {_model.Name} has relays 1–{_model.Capabilities.RelayCount} only.");
        }

        // The address the whole command goes to, read before the state (BoardPoller.Forget): one that moves while it runs
        // gets nothing more (EnsureSameBoard).
        var target = Endpoint;
        if (!State.IsConnected)
        {
            throw new BoardNotConnectedException();
        }

        if (mask == 0)
        {
            return 0;
        }

        // A poll under way gives way. The module switches one relay per request, and the whole mask goes out, as one
        // command on a board that takes a mask would: a group's interlock and "All off" rely on every OFF being sent.
        // Only a request that gets no answer at all, also on a new connection (the module is gone), stops it.
        try
        {
            var taken = new StrongBox<ulong>();
            await _poller.RunSwitchesAsync(token => SwitchEachAsync(target, mask, request, taken, token), cancellationToken).ConfigureAwait(false);
            return taken.Value;
        }
        catch (Exception ex) when (IsNoAnswer(ex))
        {
            // The poller counted it as a failed poll and reads the module at once, which shows what it did.
            throw new BoardNotConnectedException("The ADAM module didn't answer; the command may not have been carried out.", ex);
        }
        catch (Exception ex) when (ex is AdamProtocolException or BoardRefusedException)
        {
            // No relay was taken. The poller read the module at once, and counted it as a failed poll unless the
            // module refused every relay (BoardRefusedException): that is an answer. Outside the poller a refusal is
            // "didn't take the command", as on every board.
            throw new BoardNotConnectedException($"The ADAM module didn't take the command: {ex.Message}", ex);
        }
    }

    // Under the poller's lock. Returns the module's state read after the switches, which the poller takes as a poll's,
    // or none when that read failed, and puts the relays the module took in <paramref name="taken"/>.
    private async Task<CommandReading<AdamStatus>> SwitchEachAsync(BoardEndpoint target, ulong mask, Func<int, AdamRequest> requestFor, StrongBox<ulong> taken, CancellationToken cancellationToken)
    {
        string? refusal = null;
        var unreadable = false;
        foreach (var relay in new ChannelMask(mask).Channels)
        {
            // No answer (IsNoAnswer), also on the new connection ExchangeAsync tries after a broken one, stops the rest.
            // Before any relay was taken it is thrown as it is, and the poller counts it as a failed poll.
            try
            {
                var answer = await ExchangeAsync(requestFor(relay), routine: false, cancellationToken, target: target).ConfigureAwait(false);
                Trace(BoardTraceDirection.Received, AdamTraceText.Confirmed(answer), AdamModbus.Hex(answer));
                taken.Value |= 1UL << (relay - 1);
            }
            catch (Exception ex) when (ex is AdamRefusedException or AdamProtocolException)
            {
                // Refused, or an answer that can't be read: the relay may or may not have switched. The others still
                // go, the next on a new connection after an unreadable answer; the read after them shows the truth.
                refusal ??= ex.Message;
                unreadable |= ex is AdamProtocolException;
                Trace(
                    BoardTraceDirection.None,
                    string.Create(CultureInfo.InvariantCulture, $"The module didn't take the command for relay {relay}: {ex.Message}"),
                    isError: true);
            }
            catch (Exception ex) when (taken.Value != 0 && IsNoAnswer(ex))
            {
                // The relays taken are returned (issue #696). The read would meet the same: the poller reads at once
                // instead.
                Trace(
                    BoardTraceDirection.None,
                    string.Create(CultureInfo.InvariantCulture, $"Stopped at relay {relay}, nothing more sent: {ex.Message}"),
                    isError: true);
                return default;
            }
        }

        // Not one relay was taken: the command failed, as on a board that takes the mask at once, and nothing is
        // counted as switched. The poller reads the module at once, which shows what really happened. When the module
        // refused every relay with an exception answer, it answered: that doesn't count toward losing it. When an
        // answer couldn't be read, it counts as a failed poll, as a poll whose answer it can't read would.
        if (taken.Value == 0)
        {
            throw unreadable ? new AdamProtocolException(refusal!) : new BoardRefusedException(refusal!);
        }

        if (Endpoint != target)
        {
            // Moved after the last request: the board at the new address says nothing about this command.
            return default;
        }

        try
        {
            return new CommandReading<AdamStatus>(await ReadStatusAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is AdamRefusedException or AdamProtocolException || IsNoAnswer(ex))
        {
            // Never a state the module didn't read: an echo doesn't show that the relay switched. The command doesn't
            // fail (what was taken was sent), and it isn't an answered poll: the poller keeps the last state read and
            // reads the board at once, which counts as a poll of its own if it fails too.
            return default;
        }
    }

    // The relays (FC 01), then the inputs (FC 02) on a module that has them.
    private async Task<AdamStatus> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var last = Volatile.Read(ref _lastTraced);
        var relayCount = _model.Capabilities.RelayCount;
        var answer = await ExchangeAsync(AdamModbus.ReadRelays(NextTransaction(), relayCount), routine: true, cancellationToken).ConfigureAwait(false);
        var relays = AdamModbus.Bits(answer, relayCount);
        Trace(BoardTraceDirection.Received, AdamTraceText.Relays(relays, relayCount), AdamModbus.Hex(answer), isRoutine: last?.Relays == relays);

        ulong inputs = 0;
        var inputCount = _model.Capabilities.InputCount;
        if (inputCount > 0)
        {
            answer = await ExchangeAsync(AdamModbus.ReadInputs(NextTransaction(), inputCount), routine: true, cancellationToken).ConfigureAwait(false);
            inputs = AdamModbus.Bits(answer, inputCount);
            Trace(BoardTraceDirection.Received, AdamTraceText.Inputs(inputs, inputCount), AdamModbus.Hex(answer), isRoutine: last?.Inputs == inputs);
        }

        var status = new AdamStatus(relays, inputs);
        Volatile.Write(ref _lastTraced, status);
        return status;
    }

    // Another board may be at a new address: once the address moved from target, where the command began, or the board
    // was lost, nothing more of the command is sent (issue #697).
    private void EnsureSameBoard(BoardEndpoint target)
    {
        if (Endpoint != target || !_poller.State.IsConnected)
        {
            throw new BoardNotConnectedException("The ADAM module's address changed, or it was lost: nothing more was sent.");
        }
    }

    /// <summary>
    /// Sends one request and reads its answer, within <see cref="RequestTimeout"/>, on the open connection or a new one.
    /// Traces the request and anything but a good answer, which the caller traces as it knows what it says. Closes
    /// the connection when the answer doesn't come or can't be read. When the connection was open from before and turns
    /// out broken (the module may close one it found idle), the request goes once more on a new
    /// connection: reading the relays or inputs, or switching one relay, does the same when done twice.
    /// A command gives its <paramref name="target"/>: nothing is sent, also not once more, when the address moved from it.
    /// </summary>
    private async Task<byte[]> ExchangeAsync(AdamRequest request, bool routine, CancellationToken cancellationToken, bool again = true, BoardEndpoint? target = null)
    {
        if (target is not null)
        {
            EnsureSameBoard(target);
        }

        var reused = _stream is not null;
        try
        {
            // None after an earlier request closed it (no answer, or an unreadable one).
            if (!reused)
            {
                await OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            if (target is not null)
            {
                EnsureSameBoard(target);
            }

            SkipUnasked();
        }
        catch (Exception ex) when (IsNoAnswer(ex))
        {
            Close();
            Trace(BoardTraceDirection.None, $"No answer: {ex.Message}", isError: true);
            if (reused && again)
            {
                return await ExchangeAsync(request, routine, cancellationToken, again: false, target).ConfigureAwait(false);
            }

            throw;
        }

        var stream = _stream!;
        var reader = new CountingStream(stream);
        Trace(BoardTraceDirection.Sent, AdamTraceText.Request(request.Frame), AdamModbus.Hex(request.Frame), isRoutine: routine);
        using var timeout = new CancellationTokenSource(RequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            // The frame goes whole or not at all: only the timeout stops it, never a command taking the poll's place.
            await stream.WriteAsync(request.Frame, timeout.Token).ConfigureAwait(false);
            return await AdamModbus.ReadAnswerAsync(reader, request, linked.Token, _late, SkippedLate).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Close();
            var message = $"The ADAM module did not answer within {TimeoutSeconds} s.";
            Trace(BoardTraceDirection.None, $"No answer: {message}", isError: true);
            throw new TimeoutException(message);
        }
        catch (OperationCanceledException)
        {
            // A command took the poll's place, or the app stops. The connection stays: the manual doesn't say how many
            // the module takes at a time. The answer may still come; the next request skips it by its transaction id.
            // Only when part of it was read already, or too many are given up on, is the connection out of step and
            // opened afresh.
            if (reader.BytesRead > 0 || _late.Count >= MaxLateAnswers)
            {
                Close();
            }
            else
            {
                _late.Add(request.TransactionId);
            }

            throw;
        }
        catch (AdamRefusedException ex)
        {
            // A whole answer: the connection is still in step.
            Trace(BoardTraceDirection.Received, AdamTraceText.Refused(ex.Code), AdamModbus.Hex([.. ex.Frame]), isError: true);
            throw;
        }
        catch (AdamProtocolException ex)
        {
            Close();
            Trace(BoardTraceDirection.Received, $"Unreadable answer: {ex.Message}", AdamModbus.Hex([.. ex.Received]), isError: true);
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            // One failed poll doesn't lose the connection, so it shows here.
            Close();
            Trace(BoardTraceDirection.None, $"No answer: {ex.Message}", isError: true);
            if (reused && again && reader.BytesRead == 0)
            {
                return await ExchangeAsync(request, routine, cancellationToken, again: false, target).ConfigureAwait(false);
            }

            throw;
        }
    }

    // The answer to a request given up on, which came after all: dropped.
    private void SkippedLate(byte[] frame)
    {
        Trace(BoardTraceDirection.Received, "Skipped a late answer nobody waited for", AdamModbus.Hex(frame), isRoutine: true);
    }

    // Opens a new connection to the module, closing any before. Throws TimeoutException, SocketException or IOException.
    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        Close();
        ThrowIfDisposed();
        var endpoint = Endpoint;
        var tcp = _line.Create();
        using var timeout = new CancellationTokenSource(RequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException($"The ADAM module did not take a connection within {TimeoutSeconds} s.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        // Kept with a full fence before the check below, against Dispose's flag before its Close: either that Close
        // finds this connection, or the check finds the flag.
        _stream = tcp.GetStream();
        Interlocked.Exchange(ref _tcp, tcp);

        // Disposed while connecting: Dispose's Close may have come before the connection was kept.
        if (Volatile.Read(ref _disposed) == 1)
        {
            Close();
            ThrowIfDisposed();
        }
    }

    // Once disposed, a request still under way gets no answer: it fails as one, and opens no new connection.
    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            throw new IOException("The app closed the connection to the board.");
        }
    }

    // Nothing comes unasked from the module; bytes waiting now are left from an answer that came too late or were sent
    // by something else. They are dropped. With too many of them the connection is closed: a request on a connection
    // from before goes once more on a new one at once, and one on a new connection fails.
    private void SkipUnasked()
    {
        int available;
        try
        {
            available = _tcp?.Available ?? 0;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            Close();
            throw new IOException("The connection to the module broke.", ex);
        }

        // A late answer waits to be skipped by its transaction id (ExchangeAsync), not dropped half read.
        if (available <= 0 || _late.Count > 0)
        {
            return;
        }

        if (available > MaxSkippedBytes)
        {
            Close();
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"The module sent {available} bytes nobody asked for."));
        }

        var skipped = new byte[available];
        var read = _stream?.Read(skipped) ?? 0;
        Trace(
            BoardTraceDirection.Received,
            string.Create(CultureInfo.InvariantCulture, $"Skipped {read} bytes nobody asked for"),
            AdamModbus.Hex(skipped.AsSpan(0, read)),
            isError: true);
    }

    // Nothing the board hasn't got is sent later: a command the app gave up on never switches a relay afterwards.
    private void Close()
    {
        var tcp = Interlocked.Exchange(ref _tcp, null);
        _stream = null;
        _late.Clear();
        if (tcp is not null)
        {
            _line.End(tcp);
        }
    }

    // The first status after a new connection always gets a toast.
    private void ForgetLastStatus()
    {
        Volatile.Write(ref _lastTraced, null);
    }

    private void Trace(BoardTraceDirection direction, string text, string? bytes = null, bool isError = false, bool isRoutine = false)
    {
        Raise(Traced, new BoardTraceEntry(_timeProvider.GetUtcNow(), direction, text, bytes, isError, isRoutine));
    }

    // Each subscriber on its own: one that fails must not take down the poller or keep the news from the others.
    private void Raise<T>(EventHandler<T>? handlers, T value)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<T>>())
        {
            try
            {
                handler(this, value);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the poller or the other subscribers.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }
}
