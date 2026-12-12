using Contactor.Boards;
using Contactor.Boards.Tasmota;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Tasmota;

/// <summary>The catalogue entries, the login check and the adapters for the app.</summary>
public sealed class TasmotaBoardTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Should_ListOneEntryPerRelayCount()
    {
        Assert.Equal(["tasmota-1", "tasmota-2", "tasmota-3", "tasmota-4"], TasmotaModels.All.Select(m => m.Id));
        Assert.All(TasmotaModels.All, m =>
        {
            Assert.Equal("Tasmota", m.Brand);
            Assert.Equal(0, m.Capabilities.InputCount);
            Assert.False(m.Capabilities.ReportsChanges);

            // The app reads and turns off the timers, rule sets, Interlock, PulseTime and the buttons and switches on
            // pins; buttons a driver adds without a pin, a shutter's buttons and Berry scripts it can't see.
            Assert.Equal(new OwnRulesAbility(Reads: true, TurnsOff: true, MayHaveUnseen: true), m.Capabilities.OwnRules);

            // PowerOnState: one setting for every relay.
            Assert.Equal(new PowerOnAbility([PowerOnState.Off, PowerOnState.AsBefore, PowerOnState.On], perRelay: false), m.Capabilities.PowerOn);
            Assert.Null(m.Capabilities.Pulse);
            Assert.True(m.PasswordOnly);
            Assert.False(m.LoginRequired);
            Assert.Equal(80, m.DefaultPort);
            Assert.Equal(TasmotaApi.PasswordMaxLength, m.LoginMaxLength);
        });
        Assert.Equal([1, 2, 3, 4], TasmotaModels.All.Select(m => m.Capabilities.RelayCount));
        Assert.Equal("Tasmota 1-relay device", TasmotaModels.OneRelay.Name);
        Assert.Same(TasmotaModels.ThreeRelays, TasmotaModels.ModelFor(3));
        Assert.Null(TasmotaModels.ModelFor(0));
        Assert.Null(TasmotaModels.ModelFor(5));
    }

    [Fact]
    public void Should_TakeAPasswordOnly()
    {
        using var client = new TasmotaClient(Options.Create(new TasmotaOptions { Host = "127.0.0.1" }), TasmotaModels.OneRelay, new ManualTimeProvider(), NullLogger<TasmotaClient>.Instance);
        var connection = new TasmotaConnection(client, Options.Create(new TasmotaOptions { Host = "10.0.0.5", Password = "x" }));

        Assert.Equal(new LoginProblem(LoginProblemKind.PasswordOnly, LoginField.UserName, Board: "Tasmota"), connection.CheckLogin(new BoardLogin("admin", "x")));
        Assert.Equal(new LoginProblem(LoginProblemKind.PasswordTooLong, MaxLength: TasmotaApi.PasswordMaxLength), connection.CheckLogin(new BoardLogin("", new string('x', TasmotaApi.PasswordMaxLength + 1))));
        Assert.Null(connection.CheckLogin(new BoardLogin("", "lösen&ord=\"med\" tecken")));
        Assert.Null(connection.CheckLogin(BoardLogin.None));
        Assert.Throws<ArgumentException>(() => connection.SetLogin(new BoardLogin("admin", "x")));

        connection.SetLogin(new BoardLogin("", "new"));
        Assert.Equal(new BoardLogin("", "new"), connection.Login);
        Assert.Equal(new BoardLogin("", "x"), connection.DefaultLogin);
        Assert.Equal(new BoardEndpoint("10.0.0.5", 80), connection.DefaultEndpoint);
    }

    [Fact]
    public async Task Should_SwitchReportSetPowerOnAndTurnOffTimers_ThroughTheBoard()
    {
        await using var simulator = new TasmotaSimulator(TasmotaModels.TwoRelays);
        simulator.SetTimersEnabled(true);
        simulator.SetTimer(new TasmotaSimulatedTimer(7, Enable: true, Output: 2, Action: 1));
        simulator.Start();
        var time = new ManualTimeProvider();
        using var client = new TasmotaClient(Options.Create(new TasmotaOptions { Host = "127.0.0.1", Port = simulator.Port, PollSeconds = 60 }), TasmotaModels.TwoRelays, time, NullLogger<TasmotaClient>.Instance);
        var board = new TasmotaBoard(client, NullLogger<TasmotaBoard>.Instance);
        using var traffic = new TasmotaTraffic(client);
        var traced = 0;
        traffic.Traced += (_, _) => Interlocked.Increment(ref traced);
        List<BoardState> states = [];
        List<BoardState> powerOn = [];
        List<BoardState> ownRules = [];
        board.OwnRulesChanged += (_, state) =>
        {
            lock (ownRules)
            {
                ownRules.Add(state);
            }
        };
        board.StateChanged += (_, _) => throw new InvalidOperationException("A subscriber's bug.");
        board.StateChanged += (_, state) =>
        {
            lock (states)
            {
                states.Add(state);
            }
        };
        board.PowerOnChanged += (_, state) =>
        {
            lock (powerOn)
            {
                powerOn.Add(state);
            }
        };
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        try
        {
            await Wait.UntilAsync(() => board.State.IsConnected);
            Assert.Equal(new PowerOnStates([PowerOnState.AsBefore, PowerOnState.AsBefore]), board.State.PowerOn);

            Assert.Equal(ChannelMask.Of(2), await board.TurnOnAsync(ChannelMask.Of(2), Cancel));
            Assert.Equal(ChannelMask.Of(2), board.State.Relays);
            Assert.Equal(ChannelMask.None, board.State.Inputs);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => board.TurnOnAsync(ChannelMask.Of(3), Cancel));
            await Assert.ThrowsAsync<NotSupportedException>(() => board.PulseAsync(ChannelMask.Of(1), TimeSpan.FromSeconds(1), Cancel));
            await board.RefreshAsync(Cancel);
            lock (states)
            {
                Assert.Contains(states, s => s.Relays == ChannelMask.Of(2));
            }

            // One relay's page sets it for both: the device has one PowerOnState.
            await board.SetPowerOnAsync(2, PowerOnState.Off, Cancel);
            Assert.Equal(new PowerOnStates([PowerOnState.Off, PowerOnState.Off]), board.State.PowerOn);
            Assert.Equal(TasmotaApi.PowerOnOff, simulator.PowerOnState);
            await Wait.UntilAsync(() =>
            {
                lock (powerOn)
                {
                    return powerOn.Count > 0 && powerOn[^1].PowerOn![0] == PowerOnState.Off;
                }
            });
            Assert.True(Volatile.Read(ref traced) > 0);

            // The timer is relay 2's own rule; a press disarms it, and the board reports the rules without it.
            Assert.Equal([new OwnRule(2, OwnRuleKind.Timer)], board.State.OwnRules!.ToList());
            var off = await board.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.Timer)], Cancel);
            Assert.Equal([new OwnRule(2, OwnRuleKind.Timer)], off.Taken);
            Assert.False(simulator.Timers[6].Enable);
            Assert.Equal(OwnRules.Empty, board.State.OwnRules);
            await Wait.UntilAsync(() =>
            {
                lock (ownRules)
                {
                    return ownRules.Count > 0 && ownRules[^1].OwnRules == OwnRules.Empty;
                }
            });
        }
        finally
        {
            await cts.CancelAsync();
            await run;
        }
    }
}
