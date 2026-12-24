using Contactor.Boards;
using Contactor.Boards.Advantech;
using Contactor.Boards.Denkovi;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Boards.Waveshare;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Boards;

/// <summary>
/// A command that starts just as the address changes (issue #699): the client knows nothing about the board at the new
/// address yet, so the command is refused and that board gets nothing. The client logs the new address in the middle of
/// the change, which is where the command starts here. The VM204 isn't in the list: a board at a new address refuses the
/// old one's login key anyway.
/// </summary>
public sealed class MovedAddressTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // breaks: these keep one connection open, so a command goes to the new address only when that breaks as well.
    [Theory]
    [InlineData("adam", true)]
    [InlineData("smartden", true)]
    [InlineData("waveshare", true)]
    [InlineData("devantech", true)]
    [InlineData("daenetip2", false)]
    [InlineData("shelly", false)]
    [InlineData("tasmota", false)]
    [InlineData("vm208", false)]
    public async Task Should_RefuseACommand_ThatStartsAsTheAddressChanges(string type, bool breaks)
    {
        var time = new ManualTimeProvider();
        TestClient? client = null;
        Task? command = null;
        TestBoard? first = null;
        await using var second = Start(type);
        await using (first = Start(type))
        {
            client = first.Connect(first.Port, time, () =>
            {
                if (breaks)
                {
                    _ = first.CutPowerAsync();
                }

                // Refused at once; the wait is for a client that sends it, so the change can't overtake the command.
                command = Task.Run(() => client!.TurnOn(), Cancel);
                SpinWait.SpinUntil(() => command.IsCompleted, TimeSpan.FromSeconds(10));
            });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            var run = client.Run(stop.Token);
            await Wait.UntilAsync(client.IsConnected);

            await Task.Run(() => client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port)), Cancel);

            await Assert.ThrowsAsync<BoardNotConnectedException>(() => command!);
            Assert.True(second.AllOff());
            await stop.CancelAsync();
            await run;
            await client.Client.DisposeAsync();
        }
    }

    private static TestBoard Start(string type)
    {
        const string host = "127.0.0.1";
        switch (type)
        {
            case "adam":
                var adam = new AdamSimulator(AdamModels.Adam6060);
                adam.Start();
                return new TestBoard(adam, adam.Port, () => adam.State.Relays.IsEmpty, adam.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new AdamClient(Options.Create(new AdamOptions { Host = host, Port = port }), AdamModels.Adam6060, time, new MoveLogger<AdamClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "smartden":
                var smartDen = new SmartDenSimulator();
                smartDen.Start();
                return new TestBoard(smartDen, smartDen.Port, () => smartDen.State.Relays.IsEmpty, smartDen.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new SmartDenClient(Options.Create(new SmartDenOptions { Host = host, Port = port }), SmartDenModels.Ip16RMt, time, new MoveLogger<SmartDenClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "waveshare":
                var waveshare = new WaveshareSimulator(WaveshareModels.Relay8);
                waveshare.Start();
                return new TestBoard(waveshare, waveshare.Port, () => waveshare.State.Relays.IsEmpty, waveshare.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new WaveshareClient(Options.Create(new WaveshareOptions { Host = host, Port = port }), WaveshareModels.Relay8, time, new MoveLogger<WaveshareClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "devantech":
                var devantech = new DevantechSimulator(DevantechModels.Eth008);
                devantech.Start();
                return new TestBoard(devantech, devantech.Port, () => devantech.State.Relays.IsEmpty, devantech.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new DevantechClient(Options.Create(new DevantechOptions { Host = host, Port = port }), DevantechModels.Eth008, time, new MoveLogger<DevantechClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "daenetip2":
                var model = DaenetIp2Models.All[0];
                var daenet = new DaenetIp2Simulator(model);
                daenet.Start();
                return new TestBoard(daenet, daenet.Port, () => daenet.State.Relays.IsEmpty, daenet.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new DaenetIp2Client(Options.Create(new DaenetIp2Options { Host = host, Port = port, Community = DaenetIp2Api.FactoryReadWriteCommunity }), model, time, new MoveLogger<DaenetIp2Client>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "shelly":
                var shelly = new ShellySimulator(ShellyModels.TwoRelays);
                shelly.Start();
                return new TestBoard(shelly, shelly.Port, () => shelly.State.Relays.IsEmpty, shelly.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new ShellyClient(Options.Create(new ShellyOptions { Host = host, Port = port }), ShellyModels.TwoRelays, time, new MoveLogger<ShellyClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            case "tasmota":
                var tasmota = new TasmotaSimulator(TasmotaModels.TwoRelays);
                tasmota.Start();
                return new TestBoard(tasmota, tasmota.Port, () => tasmota.State.Relays.IsEmpty, tasmota.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new TasmotaClient(Options.Create(new TasmotaOptions { Host = host, Port = port }), TasmotaModels.TwoRelays, time, new MoveLogger<TasmotaClient>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
            default:
                var vm208 = new Vm208Simulator();
                vm208.Start();
                return new TestBoard(vm208, vm208.Port, () => vm208.State.Relays.IsEmpty, vm208.CutPowerAsync, (port, time, moved) =>
                {
                    var client = new Vm208Client(Options.Create(new Vm208Options { Host = host, Port = port }), time, new MoveLogger<Vm208Client>(moved));
                    return new TestClient(client, client.RunAsync, () => client.State.IsConnected, () => client.TurnOnAsync(1, Cancel), client.SetEndpoint);
                });
        }
    }

    private sealed record TestClient(IAsyncDisposable Client, Func<CancellationToken, Task> Run, Func<bool> IsConnected, Func<Task> TurnOn, Action<BoardEndpoint> SetEndpoint);

    private sealed record TestBoard(IAsyncDisposable Simulator, int Port, Func<bool> AllOff, Func<Task> CutPowerAsync, Func<int, TimeProvider, Action, TestClient> Connect) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            return Simulator.DisposeAsync();
        }
    }

    /// <summary>Calls back when the client logs its new address.</summary>
    private sealed class MoveLogger<T> : ILogger<T>
    {
        private readonly Action _moved;

        public MoveLogger(Action moved)
        {
            _moved = moved;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "EndpointChanged")
            {
                _moved();
            }
        }
    }
}
