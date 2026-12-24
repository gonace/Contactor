using System.Net;
using System.Net.Sockets;
using Contactor.Boards;
using Contactor.Boards.Advantech;
using Contactor.Boards.Denkovi;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Boards.Waveshare;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Boards;

/// <summary>
/// A connection the app gives up on is aborted, so a command that is stuck in the network can't reach the board and switch
/// a relay later (issue #709; the boards with a connection per request, issue #711). An abort shows as a reset at the other end; a normal close, after which the system goes on
/// sending, shows as the end of the stream.
/// </summary>
public sealed class GivenUpConnectionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("adam")]
    [InlineData("smartden")]
    [InlineData("waveshare")]
    [InlineData("devantech")]
    [InlineData("vm201")]
    [InlineData("shelly")]
    [InlineData("tasmota")]
    [InlineData("vm204")]
    [InlineData("vm208")]
    public async Task Should_AbortTheConnection_WhenTheBoardStopsAnswering(string type)
    {
        var time = new ManualTimeProvider();
        await using var board = Start(type, time);
        await using var line = new Line(board.Port);
        var client = board.Connect(line.Port);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var run = client.Run(stop.Token);
        await Wait.UntilAsync(client.IsConnected);

        line.Stall();
        var command = client.TurnOn();
        await Wait.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return line.Ended;
        });

        Assert.True(line.Reset);
        Assert.Equal(ChannelMask.None, board.Relays());

        // The VM201's command ends when it is sent; the others say that the board didn't answer.
        if (type != "vm201")
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => command);
        }

        await stop.CancelAsync();
        await run;
    }

    // The app stops while the board answers: the VM201 gets what was sent and the goodbye before the connection ends.
    [Fact]
    public async Task Should_LetTheVm201HaveEverythingSent_WhenTheAppStops()
    {
        await using var simulator = new Vm201Simulator();
        simulator.Start();
        await using var line = new Line(simulator.Port);

        // The clock stands still, so the goodbye waits for the board and not for its second to pass.
        var client = Vm201(line.Port, new ManualTimeProvider());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var run = client.RunAsync(stop.Token);
        await Wait.UntilAsync(() => client.State.IsConnected);

        await client.TurnOffAsync(Vm201Channel.All, Cancel);
        await stop.CancelAsync();
        await run;

        await Wait.UntilAsync(() => line.Ended);
        Assert.True(line.BoardClosedFirst);
        Assert.Contains(simulator.ReceivedCommands, c => c.Command == Vm201Command.Off);
    }

    // An ON the board hasn't shown may be stuck in the network. The goodbye would give it a second more to arrive, as the
    // app stops or after the board was removed (issue #706).
    [Fact]
    public async Task Should_AbortTheVm201AtOnce_WhenAnOnMayBeStuck()
    {
        await using var simulator = new Vm201Simulator();
        simulator.Start();
        await using var line = new Line(simulator.Port);
        var client = Vm201(line.Port, TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var run = client.RunAsync(stop.Token);
        await Wait.UntilAsync(() => client.State.IsConnected);

        line.Stall();
        await client.TurnOnAsync(Vm201Channel.All, Cancel);
        await stop.CancelAsync();
        await run;

        await Wait.UntilAsync(() => line.Ended);
        Assert.True(line.Reset);
        Assert.DoesNotContain(Convert.ToHexString(Vm201PacketCodec.Encode(Vm201Command.Closed)), line.Held);
    }

    // From the same port, a board that lost the abort lets the old connection go. When the board closed the connection
    // itself it knows, and it may keep that port closed for a while.
    [Fact]
    public async Task Should_ConnectFromTheSamePort_OnlyAfterTheAppGaveUp()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var line = new TcpBoardLine();

        // Another program can take the port in between, and the line then uses a new one: so it gets some tries.
        var samePort = false;
        for (var i = 0; i < 20 && !samePort; i++)
        {
            var givenUp = await ConnectAsync();
            line.End(givenUp.App);
            var next = await ConnectAsync();
            samePort = next.Port == givenUp.Port;
            line.End(next.App);
            givenUp.Board.Dispose();
            next.Board.Dispose();
        }

        Assert.True(samePort);

        // From the port of the connection given up last, or from a new one.
        var first = await ConnectAsync();
        first.Board.Dispose();
        await Wait.UntilAsync(() => first.App.Client.Poll(0, SelectMode.SelectRead));
        line.End(first.App);
        var second = await ConnectAsync();

        Assert.NotEqual(first.Port, second.Port);
        second.Board.Dispose();
        line.End(second.App);

        async Task<(TcpClient App, TcpClient Board, int Port)> ConnectAsync()
        {
            var app = line.Create();
            await app.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, Cancel);
            return (app, await listener.AcceptTcpClientAsync(Cancel), ((IPEndPoint)app.Client.LocalEndPoint!).Port);
        }
    }

    private static Vm201Client Vm201(int port, TimeProvider time)
    {
        return new Vm201Client(Options.Create(new Vm201Options { Host = "127.0.0.1", Port = port }), time, NullLogger<Vm201Client>.Instance);
    }

    private static TestBoard Start(string type, TimeProvider time)
    {
        const string host = "127.0.0.1";
        switch (type)
        {
            case "adam":
                var adam = new AdamSimulator(AdamModels.Adam6060);
                adam.Start();
                return new TestBoard(adam, adam.Port, port =>
                {
                    var client = new AdamClient(Options.Create(new AdamOptions { Host = host, Port = port }), AdamModels.Adam6060, time, NullLogger<AdamClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "smartden":
                var smartDen = new SmartDenSimulator();
                smartDen.Start();
                return new TestBoard(smartDen, smartDen.Port, port =>
                {
                    var client = new SmartDenClient(Options.Create(new SmartDenOptions { Host = host, Port = port }), SmartDenModels.Ip16RMt, time, NullLogger<SmartDenClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "waveshare":
                var waveshare = new WaveshareSimulator(WaveshareModels.Relay8);
                waveshare.Start();
                return new TestBoard(waveshare, waveshare.Port, port =>
                {
                    var client = new WaveshareClient(Options.Create(new WaveshareOptions { Host = host, Port = port }), WaveshareModels.Relay8, time, NullLogger<WaveshareClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "devantech":
                var devantech = new DevantechSimulator(DevantechModels.Eth008, null, NullLogger.Instance);
                devantech.Start();
                return new TestBoard(devantech, devantech.Port, port =>
                {
                    var client = new DevantechClient(Options.Create(new DevantechOptions { Host = host, Port = port }), DevantechModels.Eth008, time, NullLogger<DevantechClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "shelly":
                var shelly = new ShellySimulator(ShellyModels.TwoRelays);
                shelly.Start();
                return new TestBoard(shelly, shelly.Port, port =>
                {
                    var client = new ShellyClient(Options.Create(new ShellyOptions { Host = host, Port = port }), ShellyModels.TwoRelays, time, NullLogger<ShellyClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "tasmota":
                var tasmota = new TasmotaSimulator(TasmotaModels.TwoRelays);
                tasmota.Start();
                return new TestBoard(tasmota, tasmota.Port, port =>
                {
                    var client = new TasmotaClient(Options.Create(new TasmotaOptions { Host = host, Port = port }), TasmotaModels.TwoRelays, time, NullLogger<TasmotaClient>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "vm204":
                var vm204 = new Vm204Simulator();
                vm204.Start();
                return new TestBoard(vm204, vm204.Port, port =>
                {
                    var client = new Vm204Client(Options.Create(new Vm204Options { Host = host, Port = port }), time, NullLogger<Vm204Client>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            case "vm208":
                var vm208 = new Vm208Simulator();
                vm208.Start();
                return new TestBoard(vm208, vm208.Port, port =>
                {
                    var client = new Vm208Client(Options.Create(new Vm208Options { Host = host, Port = port }), time, NullLogger<Vm208Client>.Instance);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
            default:
                var vm201 = new Vm201Simulator();
                vm201.Start();
                return new TestBoard(vm201, vm201.Port, port =>
                {
                    var client = Vm201(port, time);
                    return new TestClient(client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel));
                });
        }
    }

    private sealed record TestClient(Func<CancellationToken, Task> Run, Func<bool> IsConnected, Func<Task> TurnOn);

    private sealed class TestBoard(ISimulatedBoard simulator, int port, Func<int, TestClient> connect) : IAsyncDisposable
    {
        public int Port => port;

        public TestClient Connect(int linePort)
        {
            return connect(linePort);
        }

        public ChannelMask Relays()
        {
            return simulator.State.Relays;
        }

        public ValueTask DisposeAsync()
        {
            return simulator.DisposeAsync();
        }
    }

    /// <summary>
    /// The network between the app and the board: passes everything on until <see cref="Stall"/>, and then nothing more. It
    /// tells how the app ended the first connection something was stuck in or, without a stall, the last one.
    /// </summary>
    private sealed class Line : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly Lock _lock = new();
        private readonly Task _run;
        private volatile bool _stalled;
        private End? _end;

        public Line(int boardPort)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _run = RunAsync(boardPort);
        }

        public int Port { get; }

        public bool Ended => Volatile.Read(ref _end) is not null;

        public bool Reset => Volatile.Read(ref _end)!.Reset;

        /// <summary>Whether the board had closed the connection when the app ended it.</summary>
        public bool BoardClosedFirst => Volatile.Read(ref _end)!.BoardClosedFirst;

        /// <summary>What came from the app after <see cref="Stall"/> and wasn't passed on, in hexadecimal.</summary>
        public string Held => Volatile.Read(ref _end)!.Held;

        public void Stall()
        {
            lock (_lock)
            {
                _stalled = true;
                _end = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _run;
            _listener.Dispose();
            _stopping.Dispose();
        }

        private async Task RunAsync(int boardPort)
        {
            var connections = new List<Task>();
            try
            {
                while (true)
                {
                    connections.Add(PassOnAsync(await _listener.AcceptTcpClientAsync(_stopping.Token), boardPort));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopped.
            }

            await Task.WhenAll(connections);
        }

        private async Task PassOnAsync(TcpClient accepted, int boardPort)
        {
            using var app = accepted;
            using var board = new TcpClient();
            try
            {
                await board.ConnectAsync(IPAddress.Loopback, boardPort, _stopping.Token);

                // Taken once: a socket that one end has closed gives no stream any more, but the one it gave still reads.
                var appStream = app.GetStream();
                var boardStream = board.GetStream();
                var boardClosed = false;
                var back = PassBackAsync();
                var held = "";
                var reset = false;
                var buffer = new byte[1024];
                try
                {
                    int read;
                    while ((read = await appStream.ReadAsync(buffer, _stopping.Token)) > 0)
                    {
                        if (_stalled)
                        {
                            held += Convert.ToHexString(buffer, 0, read);
                        }
                        else
                        {
                            await boardStream.WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
                        }
                    }
                }
                catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
                {
                    reset = true;
                }

                lock (_lock)
                {
                    if (!_stalled || (_end is null && held.Length > 0))
                    {
                        Volatile.Write(ref _end, new End(reset, Volatile.Read(ref boardClosed), held));
                    }
                }

                board.Client.Shutdown(SocketShutdown.Send);
                await back;

                async Task PassBackAsync()
                {
                    var answer = new byte[1024];
                    int read;
                    while ((read = await boardStream.ReadAsync(answer, _stopping.Token)) > 0)
                    {
                        if (!_stalled)
                        {
                            await appStream.WriteAsync(answer.AsMemory(0, read), _stopping.Token);
                        }
                    }

                    Volatile.Write(ref boardClosed, true);
                    if (!_stalled)
                    {
                        app.Client.Shutdown(SocketShutdown.Send);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidOperationException)
            {
                // Stopped, or an end is gone, also before the connection was looked at.
            }
        }

        private sealed record End(bool Reset, bool BoardClosedFirst, string Held);
    }
}
