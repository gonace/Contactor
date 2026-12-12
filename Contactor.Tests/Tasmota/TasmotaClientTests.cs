using System.Net;
using System.Net.Sockets;
using System.Text;
using Contactor.Boards;
using Contactor.Boards.Tasmota;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Tasmota;

/// <summary>
/// The client against the simulator, and against a fake web server for answers the simulator never gives. Each runs on
/// a <see cref="ManualTimeProvider"/>: a poll, a wait or a timeout only comes when the test moves the clock.
/// </summary>
public sealed class TasmotaClientTests
{
    private const string Password = "s3cret ö&Pw";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_ConnectAndReportStatus_AfterItsFirstValidAnswer()
    {
        await using var simulator = Start(TasmotaModels.FourRelays);
        await simulator.SwitchRelayAsync(2, true);
        await using var run = ClientRun.Start(simulator, TasmotaModels.FourRelays);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(new TasmotaStatus(0b0010, AllAs(PowerOnState.AsBefore, 4)), run.Client.State.Status);
        Assert.True(run.Client.State.IsOn(2));
        Assert.Null(run.Client.State.Problem);

        // State, then PowerOnState once at connect, then the first poll: never PowerOnState with every poll.
        Assert.Equal([TasmotaApi.State, TasmotaApi.PowerOnStateCommand, TasmotaApi.State], simulator.Received);
        await run.PollAsync();
        Assert.Equal(4, simulator.Received.Count);
        Assert.Contains(run.Traces, t => t.Text == "Status: relay 2 on" && t.Direction == BoardTraceDirection.Received);
        Assert.Contains(run.Traces, t => t.Text == "Every relay after a power cut: as before (PowerOnState 3)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_ReadAOneRelayDevice_WithOrWithoutSetOption26(bool useIndexes)
    {
        await using var simulator = Start(TasmotaModels.OneRelay);
        simulator.UseIndexes = useIndexes;
        await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(1, await run.Client.TurnOnAsync(0b1, Cancel));
        Assert.Equal(0b1, simulator.Relays);
        Assert.True(run.Client.State.IsOn(1));
        Assert.Contains("Power1 On", simulator.Received);
    }

    [Fact]
    public async Task Should_RefuseADevice_WithAnotherNumberOfRelays()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        await using var run = ClientRun.Start(simulator, TasmotaModels.FourRelays);

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        Assert.False(run.Client.State.IsConnected);
        Assert.Equal(
            new ConnectionProblem(ConnectionProblemKind.WrongModel, TasmotaModels.FourRelays, TasmotaModels.TwoRelays, FoundRelayCount: 2),
            run.Client.State.Problem);
        Assert.Contains(run.Traces, t => t.Text == "The Tasmota device at this address has 2 relays, not 4." && t.IsError);
        Assert.All(simulator.Received, r => Assert.Equal(TasmotaApi.State, r));
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));
    }

    [Fact]
    public async Task Should_SwitchOneRelayPerCommand_AndReadAtOnceAfterwards()
    {
        await using var simulator = Start(TasmotaModels.FourRelays);
        await simulator.SwitchRelayAsync(4, true);
        await using var run = ClientRun.Start(simulator, TasmotaModels.FourRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        var before = simulator.Received.Count;

        Assert.Equal(0b0101, await run.Client.TurnOnAsync(0b0101, Cancel));

        // Relay 4, on at the device, isn't touched: one Power<x> per relay of the mask, then State.
        Assert.Equal(["Power1 On", "Power3 On", TasmotaApi.State], simulator.Received.Skip(before));
        Assert.Equal(0b1101, simulator.Relays);
        Assert.Equal(0b1101, run.Client.State.Relays);

        Assert.Equal(0b1001, await run.Client.TurnOffAsync(0b1001, Cancel));
        Assert.Equal(0b0100, simulator.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Turn off relay 4" && t.Direction == BoardTraceDirection.Sent);
        Assert.Contains(run.Traces, t => t.Text == "Relay 4 off" && t.Direction == BoardTraceDirection.Received);

        // An empty mask sends nothing.
        var sent = simulator.Received.Count;
        Assert.Equal(0, await run.Client.TurnOnAsync(0, Cancel));
        Assert.Equal(sent, simulator.Received.Count);
    }

    [Fact]
    public async Task Should_KeepSendingTheOtherRelays_WhenTheDeviceKeepsOneAsItIs()
    {
        await using var simulator = Start(TasmotaModels.ThreeRelays);
        await using var run = ClientRun.Start(simulator, TasmotaModels.ThreeRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        simulator.FailRelays = 0b001;

        // Relay 1 locked: its answer names it still off. 2 and 3 still go, and only they are returned.
        Assert.Equal(0b110, await run.Client.TurnOnAsync(0b111, Cancel));
        Assert.Equal(0b110, simulator.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Relay 1 stayed off" && t.IsError);

        // The same for "All off": every relay is sent, and relay 1, already off, is taken.
        simulator.FailRelays = 0b010;
        Assert.Equal(0b101, await run.Client.TurnOffAsync(0b111, Cancel));
        Assert.Equal(0b010, simulator.Relays);

        // Not one taken: the command fails, but the device answered, so it is still connected.
        var failed = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOffAsync(0b010, Cancel));
        Assert.Contains("relay 2 stayed on", failed.Message, StringComparison.Ordinal);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_RefuseCommands_BeforeItConnected_AndRelaysTheEntryHasNot()
    {
        using var client = CreateClient(1, TasmotaModels.TwoRelays);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.TurnOnAsync(0b0001, Cancel));
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.SetPowerOnAsync(1, PowerOnState.Off, Cancel));
        Assert.Throws<BoardNotConnectedException>(client.Refresh);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TurnOnAsync(0b0100, Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SetPowerOnAsync(1, PowerOnState.FollowsInput, Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SetPowerOnAsync(3, PowerOnState.Off, Cancel));
    }

    [Fact]
    public void Should_RefuseSettingsItCantUse()
    {
        Assert.Throws<ArgumentException>(() => CreateClient(80, TasmotaModels.OneRelay, password: new string('p', TasmotaApi.PasswordMaxLength + 1)));
        Assert.Throws<ArgumentException>(() => CreateClient(80, TasmotaModels.OneRelay, pollSeconds: 0));
        Assert.Throws<ArgumentException>(() => CreateClient(80, Contactor.Boards.Shelly.ShellyModels.OneRelay));
        using var client = CreateClient(80, TasmotaModels.OneRelay, host: "");
        Assert.False(client.Endpoint.HasHost);
        Assert.Throws<ArgumentException>(() => client.SetPassword(new string('p', TasmotaApi.PasswordMaxLength + 1)));
    }

    [Fact]
    public async Task Should_SayAPasswordIsNeeded_WhenTheAppHasNone()
    {
        await using var simulator = Start(TasmotaModels.OneRelay, Password);
        await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.LoginNeeded, TasmotaModels.OneRelay), run.Client.State.Problem);
        Assert.Contains(run.Traces, t => t.Text == "The Tasmota device asks for a password. Enter it on the Settings screen." && t.IsError);
        Assert.Equal(ChannelMask.None, simulator.State.Relays);
    }

    // A refused password isn't tried again by itself, however long the clock runs; a new one connects at once.
    [Fact]
    public async Task Should_StayDisconnected_AndNotTryARefusedPasswordAgain()
    {
        await using var simulator = Start(TasmotaModels.OneRelay, Password);
        await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay, "wrong");

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Not trying again until a new password is saved or a person checks again"));
        Assert.Equal(["State (with password)"], simulator.Received);

        run.Time.Advance(TimeSpan.FromDays(1));
        await Task.Yield();

        Assert.Single(simulator.Received);
        Assert.False(run.Client.State.IsConnected);
        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.LoginRefused, TasmotaModels.OneRelay), run.Client.State.Problem);
        Assert.Contains(run.Traces, t => t.Text == "Wrong password" && t.IsError);

        run.Client.SetPassword(Password);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(1, await run.Client.TurnOnAsync(0b1, Cancel));
    }

    [Fact]
    public async Task Should_NeverTraceOrLogThePassword()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays, Password);
        List<BoardTraceEntry> deviceSide = [];
        simulator.Traced += (_, entry) =>
        {
            lock (deviceSide)
            {
                deviceSide.Add(entry);
            }
        };
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays, Password, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b11, Cancel);
        await run.Client.SetPowerOnAsync(1, PowerOnState.Off, Cancel);

        // A password that is wrong now: the 401 and what follows hold no password either.
        simulator.ChangePassword("other");
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOffAsync(0b11, Cancel));

        List<BoardTraceEntry> all;
        lock (deviceSide)
        {
            all = [.. run.Traces, .. deviceSide];
        }

        var escaped = Uri.EscapeDataString(Password);
        Assert.Contains(all, t => t.Bytes == "GET /cm?user=…&password=…&cmnd=Power1%20On");
        Assert.All(all, t => Assert.DoesNotContain(Password, $"{t.Text} {t.Bytes}", StringComparison.Ordinal));
        Assert.All(all, t => Assert.DoesNotContain(escaped, $"{t.Text} {t.Bytes}", StringComparison.Ordinal));
        Assert.All(run.Logs, l => Assert.DoesNotContain(escaped, l, StringComparison.Ordinal));
        Assert.All(run.Logs, l => Assert.DoesNotContain(Password, l, StringComparison.Ordinal));
        Assert.DoesNotContain(Password, run.Client.State.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_Reconnect_AfterAPowerCut()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b01, Cancel);

        await simulator.CutPowerAsync();
        for (var poll = 1; poll <= BoardPoller<TasmotaStatus>.DefaultFailuresBeforeLost; poll++)
        {
            Assert.True(run.Client.State.IsConnected);
            var failures = poll;
            await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
            run.Time.Advance(run.PollInterval);
            await Wait.UntilAsync(() => run.Traces.Count(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) == failures);
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal) && t.IsError);

        // Nothing is sent or kept for later while it is lost.
        var sent = simulator.Received.Count;
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b10, Cancel));
        Assert.Equal(sent, simulator.Received.Count);

        // Back as PowerOnState 3 says: relay 1 as it was.
        await simulator.RestorePowerAsync();
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        run.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(0b01, run.Client.State.Relays);
        Assert.Equal(0b01, simulator.Relays);
    }

    [Fact]
    public async Task Should_ReadPowerOnState_AgainAfterTheSettingsInterval_AndTellAValueItDoesntSetUnknown()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        simulator.SetPowerOnState(TasmotaApi.PowerOnOn);
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(AllAs(PowerOnState.On, 2), run.Client.State.PowerOn);

        // Toggle, set at the device: read at the first poll a minute or more after the last read, and unknown.
        simulator.SetPowerOnState(TasmotaApi.PowerOnToggle);
        await run.PollAsync();
        Assert.Equal(AllAs(PowerOnState.On, 2), run.Client.State.PowerOn);
        await run.PollAsync();
        Assert.Equal(new PowerOnStates([null, null]), run.Client.State.PowerOn);
        Assert.Single(run.PowerOnChanges);
        Assert.Contains(run.Traces, t => t.Text == "Every relay after a power cut: the opposite of before (PowerOnState 2)");
        Assert.Equal(new PowerOnStates([null, null]), TasmotaBoard.ToBoardState(run.Client.State).PowerOn);
    }

    [Fact]
    public async Task Should_SetPowerOnState_ForEveryRelay_WithOneCommand()
    {
        await using var simulator = Start(TasmotaModels.ThreeRelays);
        await using var run = ClientRun.Start(simulator, TasmotaModels.ThreeRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        var before = simulator.Received.Count;

        await run.Client.SetPowerOnAsync(2, PowerOnState.Off, Cancel);

        Assert.Equal(["PowerOnState 0", TasmotaApi.State], simulator.Received.Skip(before));
        Assert.Equal(TasmotaApi.PowerOnOff, simulator.PowerOnState);
        Assert.Equal(AllAs(PowerOnState.Off, 3), run.Client.State.PowerOn);
        Assert.Contains(run.Traces, t => t.Text == "Set after a power cut: every relay off" && t.Direction == BoardTraceDirection.Sent);

        await run.Client.SetPowerOnAsync(1, PowerOnState.On, Cancel);
        Assert.Equal(TasmotaApi.PowerOnOn, simulator.PowerOnState);
        Assert.Equal(AllAs(PowerOnState.On, 3), run.Client.State.PowerOn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_StopReading_AHugeAnswer(bool contentLength)
    {
        // A megabyte, with or without saying so up front: the client reads at most 8 kB of it.
        await using var server = CannedDevice.Start(HttpStatusCode.OK, new byte[1024 * 1024], contentLength);
        await using var run = ClientRun.Start(server.Port, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.Contains("longer than 8192 bytes", StringComparison.Ordinal)));

        Assert.False(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Tasmota</html>")]
    [InlineData("{\"POWER1\":\"ON\"}")]
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"Aan\"}")]
    public async Task Should_NeverConnect_WhenTheAnswerIsBroken(string body)
    {
        await using var server = CannedDevice.Start(HttpStatusCode.OK, Encoding.UTF8.GetBytes(body), contentLength: true);
        await using var run = ClientRun.Start(server.Port, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: The device", StringComparison.Ordinal)));

        Assert.False(run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Status);
    }

    [Fact]
    public async Task Should_SayItIsNotTasmota_WhenTheDeviceHasNoCommandPage()
    {
        await using var server = CannedDevice.Start(HttpStatusCode.NotFound, "File Not Found\n\n password: x\n"u8.ToArray(), contentLength: true);
        await using var run = ClientRun.Start(server.Port, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.WrongModel, TasmotaModels.OneRelay), run.Client.State.Problem);
        Assert.Contains(run.Traces, t => t.Text == "The device has no /cm" && t.Bytes == "404");
    }

    [Fact]
    public async Task Should_GiveUpOnARequest_TheDeviceNeverAnswers()
    {
        await using var simulator = Start(TasmotaModels.OneRelay);
        await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        // Hung: it reads the request and says nothing.
        simulator.NoAnswer = true;
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Time.WaitsOnly(TasmotaClient.RequestTimeout));
        run.Time.Advance(TasmotaClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "No answer: The Tasmota device did not answer within 5 s." && t.IsError));
    }

    private static PowerOnStates AllAs(PowerOnState state, int relays)
    {
        return new PowerOnStates(Enumerable.Repeat<PowerOnState?>(state, relays));
    }

    private static TasmotaSimulator Start(BoardModel model, string? password = null)
    {
        var simulator = new TasmotaSimulator(model, password, NullLogger.Instance);
        simulator.Start();
        return simulator;
    }

    private static TasmotaClient CreateClient(int port, BoardModel model, string password = "", int pollSeconds = 2, string host = "127.0.0.1", TimeProvider? time = null, Microsoft.Extensions.Logging.ILogger<TasmotaClient>? logger = null)
    {
        var options = new TasmotaOptions { Host = host, Port = port, Password = password, PollSeconds = pollSeconds };
        return new TasmotaClient(Options.Create(options), model, time ?? new ManualTimeProvider(), logger ?? NullLogger<TasmotaClient>.Instance);
    }

    private sealed class ClientRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _task;
        private readonly List<BoardTraceEntry> _traces = [];
        private readonly List<TasmotaState> _powerOnChanges = [];
        private readonly ListLogger _logger;

        private ClientRun(TasmotaClient client, ListLogger logger, ManualTimeProvider time, TimeSpan pollInterval, CancellationTokenSource cts)
        {
            Client = client;
            Time = time;
            PollInterval = pollInterval;
            _logger = logger;
            _cts = cts;
            client.Traced += (_, entry) =>
            {
                lock (_traces)
                {
                    _traces.Add(entry);
                }
            };
            client.PowerOnChanged += (_, state) =>
            {
                lock (_powerOnChanges)
                {
                    _powerOnChanges.Add(state);
                }
            };
            _task = client.RunAsync(cts.Token);
        }

        public TasmotaClient Client { get; }

        public ManualTimeProvider Time { get; }

        public TimeSpan PollInterval { get; }

        public List<BoardTraceEntry> Traces
        {
            get
            {
                lock (_traces)
                {
                    return [.. _traces];
                }
            }
        }

        public List<TasmotaState> PowerOnChanges
        {
            get
            {
                lock (_powerOnChanges)
                {
                    return [.. _powerOnChanges];
                }
            }
        }

        public List<string> Logs => _logger.Lines;

        public static ClientRun Start(TasmotaSimulator simulator, BoardModel model, string password = "", int pollSeconds = 2)
        {
            return Start(simulator.Port, model, password, pollSeconds);
        }

        public static ClientRun Start(int port, BoardModel model, string password = "", int pollSeconds = 2)
        {
            var time = new ManualTimeProvider();
            var logger = new ListLogger();
            return new ClientRun(CreateClient(port, model, password, pollSeconds, time: time, logger: logger), logger, time, TimeSpan.FromSeconds(pollSeconds), new CancellationTokenSource());
        }

        /// <summary>
        /// Moves the clock to the next poll, once the client waits for it, and waits until the device answered it and the
        /// client waits for the one after.
        /// </summary>
        public async Task PollAsync()
        {
            await Wait.UntilAsync(() => Time.WaitsOnly(PollInterval));
            Time.Advance(PollInterval);
            await Wait.UntilAsync(() => Client.State.LastContactUtc == Time.GetUtcNow() && Time.WaitsOnly(PollInterval));
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            await _task.WaitAsync(TestContext.Current.CancellationToken);
            _cts.Dispose();
            Client.Dispose();
        }
    }

    /// <summary>Every log line, its message and its exception, to show the password is in none.</summary>
    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<TasmotaClient>
    {
        private readonly List<string> _lines = [];

        public List<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add($"{formatter(state, exception)} {exception}");
            }
        }
    }

    /// <summary>A web server that answers every request with the same status and body.</summary>
    private sealed class CannedDevice : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private CannedDevice(TcpListener listener, HttpStatusCode status, byte[] body, bool contentLength)
        {
            _listener = listener;
            _loop = ServeAsync(status, body, contentLength);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static CannedDevice Start(HttpStatusCode status, byte[] body, bool contentLength)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CannedDevice(listener, status, body, contentLength);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync(HttpStatusCode status, byte[] body, bool contentLength)
        {
            try
            {
                while (true)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = tcp.GetStream();
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer, _stop.Token);
                    var header = $"HTTP/1.1 {(int)status} X\r\n{(contentLength ? $"Content-Length: {body.Length}\r\n" : "")}Connection: close\r\n\r\n";
                    try
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                        await stream.WriteAsync(body, _stop.Token);
                    }
                    catch (IOException)
                    {
                        // The client stopped reading a huge answer, as it should.
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped.
            }
        }
    }
}
