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

    // The requests that read the own rules of a device with two relays or more and no buttons or switches, in order.
    private static readonly string[] RulesRead = [TasmotaApi.TimersCommand, "Rule1", "Rule2", "Rule3", TasmotaApi.InterlockCommand, TasmotaApi.PulseTimeCommand, TasmotaApi.GpioCommand];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_ConnectAndReportStatus_AfterItsFirstValidAnswer()
    {
        await using var simulator = Start(TasmotaModels.FourRelays);
        await simulator.SwitchRelayAsync(2, true);
        await using var run = ClientRun.Start(simulator, TasmotaModels.FourRelays);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(new TasmotaStatus(0b0010, AllAs(PowerOnState.AsBefore, 4), OwnRules.Empty), run.Client.State.Status);
        Assert.True(run.Client.State.IsOn(2));
        Assert.Null(run.Client.State.Problem);

        // State, then PowerOnState and the own rules once at connect, then the first poll: never with every poll.
        Assert.Equal([TasmotaApi.State, TasmotaApi.PowerOnStateCommand, .. RulesRead, TasmotaApi.State], simulator.Received);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        await run.PollAsync();
        Assert.Equal(11, simulator.Received.Count);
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
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.Timer)], Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TurnOffOwnRulesAsync([new OwnRule(3, OwnRuleKind.Timer)], Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.InputLinkage)], Cancel));
        Assert.Same(OwnRulesTurnOff.None, await client.TurnOffOwnRulesAsync([], Cancel));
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
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal) && t.IsError));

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

    // The timers are read with PowerOnState, at connect and then at most once a minute; each armed timer, while the
    // switch for all of them is on, is a Timer rule on its relay. Nothing is ever sent to them without a press.
    [Fact]
    public async Task Should_ReadTheTimers_AsOwnRules_AtConnectAndThenEveryMinute()
    {
        await using var simulator = Start(TasmotaModels.ThreeRelays);
        simulator.SetTimersEnabled(true);
        simulator.SetTimer(new TasmotaSimulatedTimer(1, Enable: true, Output: 2, Action: 1));
        simulator.SetTimer(new TasmotaSimulatedTimer(2, Enable: false, Output: 3, Action: 1));
        simulator.SetTimer(new TasmotaSimulatedTimer(3, Enable: true, Output: 4, Action: 0));
        await using var run = ClientRun.Start(simulator, TasmotaModels.ThreeRelays, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // Timer 3's output 4 is relay 1 on a 3-relay device (ExecuteCommandPower).
        Assert.Equal([new OwnRule(1, OwnRuleKind.Timer), new OwnRule(2, OwnRuleKind.Timer)], run.Client.State.OwnRules!.ToList());
        Assert.Equal(run.Client.State.OwnRules, TasmotaBoard.ToBoardState(run.Client.State).OwnRules);

        // Armed at the device: seen at the first poll a minute or more after the last read, as OwnRulesChanged alone.
        simulator.SetTimer(new TasmotaSimulatedTimer(2, Enable: true, Output: 3, Action: 2));
        await run.PollAsync();
        Assert.Equal(2, run.Client.State.OwnRules!.Count);
        await run.PollAsync();
        Assert.Equal([1, 2, 3], run.Client.State.OwnRules!.Select(r => r.Relay));
        Assert.Single(run.OwnRulesChanges);

        // Timers 0 at the device: no timer runs, so none is a rule.
        simulator.SetTimersEnabled(false);
        await run.PollAsync();
        await run.PollAsync();
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);

        // A firmware without timers has none: never a failed poll.
        simulator.HasTimers = false;
        await run.PollAsync();
        await run.PollAsync();
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        Assert.True(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text == "Timers: none in this firmware");

        // Read once a minute, never with every poll, and no timer was ever changed by the app.
        Assert.Equal(4, simulator.Received.Count(r => r == TasmotaApi.TimersCommand));
        Assert.DoesNotContain(simulator.Received, r => r.StartsWith("Timer", StringComparison.Ordinal) && r != TasmotaApi.TimersCommand);
    }

    // The timers are unknown, and the device still connected, when the answer to Timers can't be read.
    [Fact]
    public async Task Should_StayConnected_WithTheRulesUnknown_WhenTheTimersCantBeRead()
    {
        await using var server = CannedDevice.Start(request => request.Contains("cmnd=Timers", StringComparison.Ordinal)
            ? "{\"Timers\":\"AN\"}"u8.ToArray()
            : request.Contains("cmnd=PowerOnState", StringComparison.Ordinal) ? "{\"PowerOnState\":3}"u8.ToArray() : "{\"UptimeSec\":1,\"POWER\":\"ON\"}"u8.ToArray());
        await using var run = ClientRun.Start(server.Port, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Null(run.Client.State.OwnRules);
        Assert.Equal(0b1, run.Client.State.Relays);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("Couldn't read the device's own rules: ", StringComparison.Ordinal) && t.IsError);
    }

    // A press turns off the timers behind the relays asked, as the device has them now, each with Timer<x> {"Enable":0},
    // and reads them back; the other timers, and the rest of each timer, stay.
    [Fact]
    public async Task Should_TurnOffTheTimersBehindARelay_OnAPress_AndReadThemBack()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        simulator.SetTimersEnabled(true);
        simulator.SetTimer(new TasmotaSimulatedTimer(1, Enable: true, Time: 390, Days: TasmotaSimulatedTimer.EveryDay, Repeat: true, Output: 1, Action: 1));
        simulator.SetTimer(new TasmotaSimulatedTimer(5, Enable: true, Time: 1320, Days: TasmotaSimulatedTimer.EveryDay, Repeat: true, Output: 1, Action: 0));
        simulator.SetTimer(new TasmotaSimulatedTimer(2, Enable: true, Output: 2, Action: 1));
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        var before = simulator.Received.Count;

        var result = await run.Client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.Timer), new OwnRule(1, OwnRuleKind.Timer)], Cancel);

        Assert.Equal([new OwnRule(1, OwnRuleKind.Timer)], result.Taken);
        Assert.Empty(result.AlsoOff);
        Assert.Empty(result.PartlyOff);
        Assert.Equal([.. RulesRead, "Timer1 {\"Enable\":0}", "Timer5 {\"Enable\":0}", TasmotaApi.State, .. RulesRead], simulator.Received.Skip(before));
        Assert.Equal(new TasmotaSimulatedTimer(1, Enable: false, Time: 390, Days: TasmotaSimulatedTimer.EveryDay, Repeat: true, Output: 1, Action: 1), simulator.Timers[0]);
        Assert.False(simulator.Timers[4].Enable);
        Assert.True(simulator.Timers[1].Enable);
        Assert.Equal([new OwnRule(2, OwnRuleKind.Timer)], run.Client.State.OwnRules!.ToList());
        Assert.Contains(run.Traces, t => t.Text == "Turn off timer 5" && t.Direction == BoardTraceDirection.Sent);
        Assert.Contains(run.Traces, t => t.Text == "Timer 5 off" && t.Direction == BoardTraceDirection.Received);

        // Moved to relay 1 at the device since the person saw it on relay 2: the timer now on relay 1 isn't touched,
        // and relay 2's rule, which no timer makes any more, is taken without a request.
        simulator.SetTimer(simulator.Timers[1] with { Output = 1 });
        before = simulator.Received.Count;
        var moved = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.Timer)], Cancel);

        Assert.Equal([new OwnRule(2, OwnRuleKind.Timer)], moved.Taken);
        Assert.Equal([.. RulesRead, TasmotaApi.State, .. RulesRead], simulator.Received.Skip(before));
        Assert.True(simulator.Timers[1].Enable);
        Assert.Equal([new OwnRule(1, OwnRuleKind.Timer)], run.Client.State.OwnRules!.ToList());
    }

    // The device turned off relay 1's timer and then stopped answering: what went off is returned (issue #644), and
    // nothing more is sent. When it never answered, the command throws.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_ReturnWhatWentOff_AndSendNoMore_WhenTheDeviceStopsAnsweringPartway(bool confirmedOne)
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        simulator.SetTimersEnabled(true);
        simulator.SetTimer(new TasmotaSimulatedTimer(1, Enable: true, Output: 1, Action: 1));
        simulator.SetTimer(new TasmotaSimulatedTimer(2, Enable: true, Output: 2, Action: 1));
        simulator.SetTimer(new TasmotaSimulatedTimer(3, Enable: true, Output: 2, Action: 0));
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        run.Client.Traced += (_, entry) =>
        {
            // The client says so after the answer before it, and before it sends the next.
            if (entry.Direction == BoardTraceDirection.Sent && entry.Text == (confirmedOne ? "Turn off timer 2" : "Turn off timer 1"))
            {
                simulator.NoAnswer = true;
            }
        };

        var turnOff = run.Client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.Timer), new OwnRule(2, OwnRuleKind.Timer)], Cancel);
        await Wait.UntilAsync(() => simulator.NoAnswer && run.Time.Waits(TasmotaClient.RequestTimeout));
        run.Time.Advance(TasmotaClient.RequestTimeout);

        if (confirmedOne)
        {
            var result = await turnOff;
            Assert.Equal([new OwnRule(1, OwnRuleKind.Timer)], result.Taken);
            Assert.Empty(result.PartlyOff);
        }
        else
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => turnOff);
        }

        Assert.Equal((!confirmedOne, true, true), (simulator.Timers[0].Enable, simulator.Timers[1].Enable, simulator.Timers[2].Enable));
        Assert.DoesNotContain(run.Traces, t => t.Text == "Turn off timer 3");
    }

    // The rule sets, the interlock and the pulse timers are read with the timers, and a press turns off what is behind
    // the rules asked, each with its one command, then reads them back; nothing else is sent to them.
    [Fact]
    public async Task Should_ReadRuleSetsInterlockAndPulseTimers_AndTurnThemOff_OnAPress()
    {
        await using var simulator = Start(TasmotaModels.ThreeRelays);
        simulator.SetRuleSet(new TasmotaSimulatedRuleSet(1, Enabled: true));
        simulator.SetRuleSet(new TasmotaSimulatedRuleSet(2, Enabled: true, Rules: "ON Power1#State=1 DO Power2 1 ENDON"));
        simulator.SetRuleSet(new TasmotaSimulatedRuleSet(3, Enabled: true, Rules: "ON Time#Minute=360 DO Power3 1 ENDON"));
        simulator.SetInterlock(true, [[1, 2]]);
        simulator.SetPulseTime(3, 160);
        await using var run = ClientRun.Start(simulator, TasmotaModels.ThreeRelays, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(
            [
                new OwnRule(1, OwnRuleKind.Rule), new OwnRule(1, OwnRuleKind.Interlock),
                new OwnRule(2, OwnRuleKind.Rule), new OwnRule(2, OwnRuleKind.Interlock),
                new OwnRule(3, OwnRuleKind.Rule), new OwnRule(3, OwnRuleKind.AutoOff),
            ],
            run.Client.State.OwnRules!.ToList());
        Assert.Contains(run.Traces, t => t.Text == "Rule set 2: on, 35 characters");
        Assert.Contains(run.Traces, t => t.Text == "Interlock: on, groups 1,2");
        Assert.Contains(run.Traces, t => t.Text == "Pulse timers: relay 3 60 s");

        // Relay 1's rule: both rule sets with rules go off, the empty one isn't sent; the rules stay on the device.
        var before = simulator.Received.Count;
        var rule = await run.Client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.Rule)], Cancel);
        Assert.Equal([new OwnRule(1, OwnRuleKind.Rule)], rule.Taken);
        Assert.Equal([new OwnRule(2, OwnRuleKind.Rule), new OwnRule(3, OwnRuleKind.Rule)], rule.AlsoOff);
        Assert.Equal([.. RulesRead, "Rule2 0", "Rule3 0", TasmotaApi.State, .. RulesRead], simulator.Received.Skip(before));
        Assert.Equal([true, false, false], simulator.RuleSets.Select(r => r.Enabled));
        Assert.Equal("ON Power1#State=1 DO Power2 1 ENDON", simulator.RuleSets[1].Rules);

        // Relay 2's interlock: Interlock 0, which takes relay 1's with it and keeps the groups.
        before = simulator.Received.Count;
        var interlock = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.Interlock)], Cancel);
        Assert.Equal([new OwnRule(1, OwnRuleKind.Interlock)], interlock.AlsoOff);
        Assert.Equal(TasmotaApi.InterlockOff, simulator.Received.Skip(before).Except(RulesRead).Except([TasmotaApi.State]).Single());
        Assert.False(simulator.InterlockEnabled);
        Assert.Equal([[1, 2]], simulator.InterlockGroups);

        // Relay 3's pulse timer: PulseTime3 0. Then the device has none of its own rules left.
        var pulse = await run.Client.TurnOffOwnRulesAsync([new OwnRule(3, OwnRuleKind.AutoOff)], Cancel);
        Assert.Equal([new OwnRule(3, OwnRuleKind.AutoOff)], pulse.Taken);
        Assert.Equal(0, simulator.PulseTimes[2]);
        Assert.Contains(run.Traces, t => t.Text == "Pulse timer 3 off" && t.Direction == BoardTraceDirection.Received);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);

        // A rule set's text is never in a trace or a log: only whether it is on, and its length.
        Assert.All(run.Traces, t => Assert.DoesNotContain("ENDON", $"{t.Text} {t.Bytes}", StringComparison.Ordinal));
        Assert.All(run.Logs, l => Assert.DoesNotContain("ENDON", l, StringComparison.Ordinal));

        // Polls read them again at most once a minute, and send nothing to them without a press.
        before = simulator.Received.Count;
        await run.PollAsync();
        await run.PollAsync();
        Assert.All(simulator.Received.Skip(before), r => Assert.True(r == TasmotaApi.State || r == TasmotaApi.PowerOnStateCommand || RulesRead.Contains(r), r));
        Assert.Equal(["Rule2 0", "Rule3 0", TasmotaApi.InterlockOff, "PulseTime3 0"], simulator.Received.Where(r => r.Contains(' ', StringComparison.Ordinal) && r != TasmotaApi.GpioCommand));
    }

    // The buttons and switches on the pins are read with the other rules, at connect and then at most once a minute:
    // every button is one unit and every switch another, as the device detaches only all at once. A press sends exactly
    // SetOption73 1 or SetOption114 1, after reading them again, then reads them back; nothing else is ever sent to them.
    [Fact]
    public async Task Should_ReadTheButtonsAndSwitches_AndDetachThemAllAtOnce_OnAPress()
    {
        await using var simulator = Start(TasmotaModels.ThreeRelays);
        simulator.SetButton(3, onPin: true);
        simulator.SetSwitch(1, onPin: true);
        simulator.SetSwitchMode(1, 1);
        simulator.SetSwitch(2, onPin: true);
        simulator.SetSwitchMode(2, 3);
        simulator.SetSwitch(4, onPin: true);
        simulator.SetSwitchMode(4, 15);
        await using var run = ClientRun.Start(simulator, TasmotaModels.ThreeRelays, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // Button 3 toggles relay 3, and relay 1 at a double press with SetOption11 (no relay 4); switch 1 follows into
        // relay 1, switch 2 toggles relay 2 at a press; switch 4 (relay 1) in SwitchMode 15 switches nothing.
        string[] inputsRead = [TasmotaApi.GpioCommand, "SetOption73", "SetOption114", TasmotaApi.StatusCommand, TasmotaApi.SwitchModesCommand, TasmotaApi.ShutterRelayCommand];
        Assert.Equal([TasmotaApi.State, TasmotaApi.PowerOnStateCommand, .. RulesRead, .. inputsRead.Skip(1), TasmotaApi.State], simulator.Received);
        Assert.Equal(
            [new OwnRule(1, OwnRuleKind.InputToggle), new OwnRule(1, OwnRuleKind.InputEdge), new OwnRule(2, OwnRuleKind.InputToggle), new OwnRule(3, OwnRuleKind.InputToggle)],
            run.Client.State.OwnRules!.ToList());
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputToggle)], run.Client.State.OwnRules!.GoesWith(new OwnRule(3, OwnRuleKind.InputToggle)));
        Assert.Contains(run.Traces, t => t.Text == "Buttons and switches: button 3, switch 1, 2 and 4");
        Assert.Contains(run.Traces, t => t.Text == "Switch modes: switch 1 SwitchMode 1, switch 2 SwitchMode 3, switch 4 SwitchMode 15");

        // Relay 3's button rule: SetOption73 1 alone; the switches stay.
        var before = simulator.Received.Count;
        var buttons = await run.Client.TurnOffOwnRulesAsync([new OwnRule(3, OwnRuleKind.InputToggle)], Cancel);
        Assert.Equal([new OwnRule(3, OwnRuleKind.InputToggle)], buttons.Taken);
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputToggle)], buttons.AlsoOff);
        Assert.Equal([.. RulesRead, .. inputsRead.Skip(1), TasmotaApi.ButtonsOff, TasmotaApi.State, .. RulesRead, .. inputsRead.Skip(1)], simulator.Received.Skip(before));
        Assert.True(simulator.ButtonsDetached);
        Assert.False(simulator.SwitchesDetached);
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputEdge), new OwnRule(2, OwnRuleKind.InputToggle)], run.Client.State.OwnRules!.ToList());
        Assert.Contains(run.Traces, t => t.Text == "Buttons detached" && t.Direction == BoardTraceDirection.Received);

        // Relay 2's switch rule: SetOption114 1, which takes relay 1's with it. Detached, the modes aren't asked.
        var switches = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.InputToggle)], Cancel);
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputEdge)], switches.AlsoOff);
        Assert.True(simulator.SwitchesDetached);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        Assert.Equal([TasmotaApi.GpioCommand, "SetOption73", "SetOption114", TasmotaApi.StatusCommand, TasmotaApi.ShutterRelayCommand], simulator.Received.TakeLast(5));

        // Put back at the device: seen at the first poll a minute or more after the last read, never with every poll.
        simulator.SetButtonsDetached(false);
        before = simulator.Received.Count;
        await run.PollAsync();
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        await run.PollAsync();
        Assert.Equal([1, 3], run.Client.State.OwnRules!.Select(r => r.Relay));
        Assert.Single(simulator.Received.Skip(before), r => r == TasmotaApi.GpioCommand);
        Assert.Equal([TasmotaApi.ButtonsOff, TasmotaApi.SwitchesOff], simulator.Received.Where(r => r.StartsWith("SetOption", StringComparison.Ordinal) && r.Contains(' ', StringComparison.Ordinal)));
    }

    // A detached button or switch whose topic reaches the device still switches its relay, through the broker (SendKey):
    // the app reads the topics (Status), and while one is set SetOption3, FullTopic and GroupTopic, and asks the switch
    // modes of detached switches. A press sends exactly ButtonTopic 0 or SwitchTopic 0; nothing else is ever sent to the
    // topics. With the buttons not detached, one press sends SetOption73 1 and ButtonTopic 0.
    [Fact]
    public async Task Should_ReadTheTopicsThatReachTheDevice_AndClearThem_OnAPress()
    {
        await using var simulator = Start(TasmotaModels.TwoRelays);
        simulator.SetButton(2, onPin: true);
        simulator.SetSwitch(1, onPin: true);
        simulator.SetSwitchMode(1, 1);
        simulator.SetButtonsDetached(true);
        simulator.SetSwitchesDetached(true);
        simulator.SetButtonTopic("tasmotas");
        simulator.SetSwitchTopic("livingroom");
        await using var run = ClientRun.Start(simulator, TasmotaModels.TwoRelays, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // The button topic is the group topic: button 2 turns relay 2 on. The switch topic is another device's: none.
        string[] inputsRead = [TasmotaApi.GpioCommand, "SetOption73", "SetOption114", TasmotaApi.StatusCommand, "SetOption3", TasmotaApi.FullTopicCommand, TasmotaApi.GroupTopicCommand, TasmotaApi.ShutterRelayCommand];
        Assert.Equal([TasmotaApi.State, TasmotaApi.PowerOnStateCommand, .. RulesRead, .. inputsRead.Skip(1), TasmotaApi.State], simulator.Received);
        Assert.Equal([new OwnRule(2, OwnRuleKind.InputToggle)], run.Client.State.OwnRules!.ToList());
        Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Button, 2, ThroughMqtt: true)], run.Client.State.OwnRules!.SourcesOf(new OwnRule(2, OwnRuleKind.InputToggle)));
        Assert.Contains(run.Traces, t => t.Text == "Topics: button topic tasmotas reaches the device, switch topic livingroom doesn't reach the device");

        // The switch topic set to the device's own: switch 1 follows into relay 1, so its mode is asked too.
        simulator.SetSwitchTopic(TasmotaSimulator.Topic);
        var before = simulator.Received.Count;
        var buttons = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.InputToggle)], Cancel);
        Assert.Equal([new OwnRule(2, OwnRuleKind.InputToggle)], buttons.Taken);
        Assert.Equal([.. RulesRead, .. inputsRead.Skip(1).SkipLast(1), TasmotaApi.SwitchModesCommand, TasmotaApi.ShutterRelayCommand, TasmotaApi.ButtonTopicOff, TasmotaApi.State], simulator.Received.Skip(before).Take(RulesRead.Length + inputsRead.Length + 2));
        Assert.Equal("", simulator.Topics.ButtonTopic);
        Assert.Contains(run.Traces, t => t.Text == "Button topic cleared" && t.Direction == BoardTraceDirection.Received);
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputEdge)], run.Client.State.OwnRules!.ToList());
        Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Switch, 1, ThroughMqtt: true)], run.Client.State.OwnRules!.SourcesOf(new OwnRule(1, OwnRuleKind.InputEdge)));

        var switches = await run.Client.TurnOffOwnRulesAsync([new OwnRule(1, OwnRuleKind.InputEdge)], Cancel);
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputEdge)], switches.Taken);
        Assert.Equal("", simulator.Topics.SwitchTopic);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);

        // Not detached, with the button topic the device's own: the press goes through the broker in place of the device.
        simulator.SetButtonsDetached(false);
        simulator.SetButtonTopic(TasmotaSimulator.Topic);
        await run.PollAsync();
        await run.PollAsync();
        Assert.Equal(
            [new OwnRuleSource(OwnRuleSourceKind.Button, 2, ThroughMqtt: false), new OwnRuleSource(OwnRuleSourceKind.Button, 2, ThroughMqtt: true)],
            run.Client.State.OwnRules!.SourcesOf(new OwnRule(2, OwnRuleKind.InputToggle)));
        var both = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.InputToggle)], Cancel);
        Assert.Equal([new OwnRule(2, OwnRuleKind.InputToggle)], both.Taken);
        Assert.True(simulator.ButtonsDetached);
        Assert.Equal("", simulator.Topics.ButtonTopic);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        Assert.Equal(
            [TasmotaApi.ButtonTopicOff, TasmotaApi.SwitchTopicOff, TasmotaApi.ButtonsOff, TasmotaApi.ButtonTopicOff],
            simulator.Received.Where(r => r.Contains("Topic ", StringComparison.Ordinal) || (r.StartsWith("SetOption", StringComparison.Ordinal) && r.Contains(' ', StringComparison.Ordinal))));
    }

    // A shutter's buttons (issue #674) are read with the buttons: ShutterRelay, then ShutterButton<x> for each shutter
    // there is, only while the shutter driver runs. They make Shutter rules that stay: a turn-off of them is refused
    // before anything is sent, a turn-off of the other buttons sends only SetOption73 1, and no command ever changes a
    // shutter (ShutterButton<x> 0, ShutterRelay<x> 0, SetOption80 0).
    [Fact]
    public async Task Should_ReadAShuttersButtons_AndNeverSendAnythingToThem()
    {
        await using var simulator = Start(TasmotaModels.FourRelays);
        simulator.SetButton(1, onPin: true);
        simulator.SetButton(2, onPin: true);
        simulator.SetShutterRelay(1, 3);
        simulator.SetShutterButton(1, 1);
        await using var run = ClientRun.Start(simulator, TasmotaModels.FourRelays, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // The driver off: "Unknown", and no ShutterButton is asked. Button 1 toggles relay 1 then.
        Assert.Contains(TasmotaApi.ShutterRelayCommand, simulator.Received);
        Assert.DoesNotContain(simulator.Received, r => r.StartsWith("ShutterButton", StringComparison.Ordinal));
        Assert.Contains(run.Traces, t => t.Text == "Shutters: none");
        Assert.Contains(new OwnRule(1, OwnRuleKind.InputToggle), run.Client.State.OwnRules!);

        simulator.SetShuttersOn(true);
        await run.PollAsync();
        await run.PollAsync();
        var own = run.Client.State.OwnRules!;
        Shutter3And4(own);
        Assert.DoesNotContain(new OwnRule(1, OwnRuleKind.InputToggle), own);
        Assert.Contains("ShutterButton1", simulator.Received);
        Assert.Contains(run.Traces, t => t.Text == "Shutters: 1 on relays 3 and 4 with button 1");
        Assert.Contains(run.Traces, t => t.Text == "Ask for shutter 1's buttons");

        var before = simulator.Received.Count;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOffOwnRulesAsync([new OwnRule(3, OwnRuleKind.Shutter)], Cancel));
        Assert.Equal(before, simulator.Received.Count);

        var buttons = await run.Client.TurnOffOwnRulesAsync([new OwnRule(2, OwnRuleKind.InputToggle)], Cancel);
        Assert.Equal([new OwnRule(2, OwnRuleKind.InputToggle)], buttons.Taken);
        Assert.True(simulator.ButtonsDetached);
        Shutter3And4(run.Client.State.OwnRules!);
        Assert.Equal(1, simulator.ShutterOfButton(1));
        Assert.Equal(3, simulator.ShutterRelay(1));
        Assert.True(simulator.ShuttersOn);
        Assert.DoesNotContain(simulator.Received, r => r.StartsWith("Shutter", StringComparison.Ordinal) && r.Contains(' ', StringComparison.Ordinal));
        Assert.DoesNotContain(simulator.Received, r => r.StartsWith("SetOption80", StringComparison.Ordinal));

        static void Shutter3And4(OwnRules rules)
        {
            OwnRule[] shutter = [new(3, OwnRuleKind.Shutter), new(4, OwnRuleKind.Shutter)];
            Assert.Equal(shutter, rules.Stays);
            Assert.All(shutter, r => Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Shutter, 1, ThroughMqtt: false)], rules.SourcesOf(r)));
        }
    }

    // MQTT off (SetOption3 0): no topic reaches the device, and FullTopic and GroupTopic aren't asked. No topic set: not
    // even SetOption3 is.
    [Fact]
    public async Task Should_AskOnlyWhatTellsWhetherATopicReachesTheDevice()
    {
        await using var simulator = Start(TasmotaModels.OneRelay);
        simulator.SetButton(1, onPin: true);
        simulator.SetButtonsDetached(true);
        await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
        Assert.DoesNotContain("SetOption3", simulator.Received);

        simulator.SetButtonTopic(TasmotaSimulator.Topic);
        simulator.SetMqtt(false);
        var before = simulator.Received.Count;
        await run.PollAsync();
        await run.PollAsync();
        Assert.Contains("SetOption3", simulator.Received.Skip(before));
        Assert.DoesNotContain(TasmotaApi.FullTopicCommand, simulator.Received);
        Assert.DoesNotContain(TasmotaApi.GroupTopicCommand, simulator.Received);
        Assert.DoesNotContain(TasmotaApi.ButtonTopicOff, simulator.Received);
        Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
    }

    // The buttons and switches are rules the app can't read, and the device stays connected, when the answer about them
    // can't be read: a pin it can't read, a detach option that isn't ON or OFF, or a switch with a mode the firmware
    // doesn't have.
    [Theory]
    [InlineData("cmnd=Gpio", "{\"GPIO1\":{\"Switch1\":\"x\"}}")]
    [InlineData("cmnd=Gpio", "{\"Command\":\"Error\",\"Input\":\"GPIO 255\"}")]
    [InlineData("cmnd=SetOption114", "{\"SetOption114\":1}")]
    [InlineData("cmnd=SwitchMode0", "{\"SwitchMode\":[17,0]}")]
    [InlineData("cmnd=SwitchMode0", "{\"SwitchMode\":[]}")]
    [InlineData("cmnd=Status", "{\"Status\":{\"Topic\":\"tasmota_5A1B2C\",\"ButtonTopic\":1,\"SwitchTopic\":\"0\"}}")]
    public async Task Should_StayConnected_WithTheRulesUnknown_WhenTheInputsCantBeRead(string command, string answer)
    {
        await using var server = CannedDevice.Start(request => request.Contains(command, StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(answer)
            : request.Contains("cmnd=PowerOnState", StringComparison.Ordinal) ? "{\"PowerOnState\":3}"u8.ToArray()
            : request.Contains("cmnd=Timers", StringComparison.Ordinal) ? "{\"Command\":\"Unknown\",\"Input\":\"TIMERS\"}"u8.ToArray()
            : request.Contains("cmnd=Rule1", StringComparison.Ordinal) ? "{\"Command\":\"Unknown\",\"Input\":\"RULE\"}"u8.ToArray()
            : request.Contains("cmnd=PulseTime", StringComparison.Ordinal) ? "{\"PulseTime\":{\"Set\":[0],\"Remaining\":[0]}}"u8.ToArray()
            : request.Contains("cmnd=Gpio", StringComparison.Ordinal) ? "{\"GPIO1\":{\"Switch1\":160}}"u8.ToArray()
            : request.Contains("cmnd=SetOption114", StringComparison.Ordinal) ? "{\"SetOption114\":\"OFF\"}"u8.ToArray()
            : request.Contains("cmnd=SwitchMode0", StringComparison.Ordinal) ? "{\"SwitchMode\":[1,0]}"u8.ToArray()
            : request.Contains("cmnd=Status", StringComparison.Ordinal) ? "{\"Status\":{\"Topic\":\"tasmota_5A1B2C\",\"ButtonTopic\":\"0\",\"SwitchTopic\":\"0\"}}"u8.ToArray()
            : "{\"UptimeSec\":1,\"POWER\":\"ON\"}"u8.ToArray());
        await using var run = ClientRun.Start(server.Port, TasmotaModels.OneRelay);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Null(run.Client.State.OwnRules);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("Couldn't read the device's own rules: ", StringComparison.Ordinal) && t.IsError);
    }

    // CmndInterlock resets the interlock on a device whose firmware counts fewer than two relays, a read too: the app
    // never sends it there, also when a light is one of two POWER keys (ResponseLightState).
    [Fact]
    public async Task Should_NeverAskForTheInterlock_WhereTheFirmwareCountsOneRelay()
    {
        await using (var simulator = Start(TasmotaModels.OneRelay))
        {
            await using var run = ClientRun.Start(simulator, TasmotaModels.OneRelay);
            await Wait.UntilAsync(() => run.Client.State.IsConnected);
            await run.PollAsync();

            Assert.Equal(OwnRules.Empty, run.Client.State.OwnRules);
            Assert.DoesNotContain(TasmotaApi.InterlockCommand, simulator.Received);
            Assert.Contains(run.Traces, t => t.Text == "Interlock: not asked, fewer than two relays");
        }

        List<string> asked = [];
        await using var server = CannedDevice.Start(request =>
        {
            lock (asked)
            {
                asked.Add(request);
            }

            return request.Contains("cmnd=State", StringComparison.Ordinal) ? "{\"UptimeSec\":1,\"POWER1\":\"ON\",\"POWER2\":\"OFF\",\"Dimmer\":40,\"Fade\":\"OFF\"}"u8.ToArray()
                : request.Contains("cmnd=PowerOnState", StringComparison.Ordinal) ? "{\"PowerOnState\":3}"u8.ToArray()
                : request.Contains("cmnd=Timers", StringComparison.Ordinal) ? "{\"Command\":\"Unknown\",\"Input\":\"TIMERS\"}"u8.ToArray()
                : request.Contains("cmnd=Rule1", StringComparison.Ordinal) ? "{\"Command\":\"Unknown\",\"Input\":\"RULE\"}"u8.ToArray()
                : request.Contains("cmnd=Gpio", StringComparison.Ordinal) ? "{\"GPIO0\":{\"None\":0}}"u8.ToArray()
                : "{\"PulseTime\":{\"Set\":[0,0],\"Remaining\":[0,0]}}"u8.ToArray();
        });
        await using var lit = ClientRun.Start(server.Port, TasmotaModels.TwoRelays);
        await Wait.UntilAsync(() => lit.Client.State.IsConnected);

        Assert.Equal(OwnRules.Empty, lit.Client.State.OwnRules);
        lock (asked)
        {
            Assert.DoesNotContain(asked, r => r.Contains("Interlock", StringComparison.OrdinalIgnoreCase));
        }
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
        private readonly List<TasmotaState> _ownRulesChanges = [];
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
            client.OwnRulesChanged += (_, state) =>
            {
                lock (_ownRulesChanges)
                {
                    _ownRulesChanges.Add(state);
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

        public List<TasmotaState> OwnRulesChanges
        {
            get
            {
                lock (_ownRulesChanges)
                {
                    return [.. _ownRulesChanges];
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

        private CannedDevice(TcpListener listener, HttpStatusCode status, Func<string, byte[]> body, bool contentLength)
        {
            _listener = listener;
            _loop = ServeAsync(status, body, contentLength);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static CannedDevice Start(HttpStatusCode status, byte[] body, bool contentLength)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CannedDevice(listener, status, _ => body, contentLength);
        }

        /// <summary>A device that answers each request with 200 and the body for its request line.</summary>
        public static CannedDevice Start(Func<string, byte[]> body)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CannedDevice(listener, HttpStatusCode.OK, body, contentLength: true);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync(HttpStatusCode status, Func<string, byte[]> answer, bool contentLength)
        {
            try
            {
                while (true)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = tcp.GetStream();
                    var buffer = new byte[4096];
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    var line = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
                    var body = answer(line);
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
