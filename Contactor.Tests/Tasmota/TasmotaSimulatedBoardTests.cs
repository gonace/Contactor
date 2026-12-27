using System.Net.Sockets;
using System.Text;
using Contactor.Boards;
using Contactor.Boards.Tasmota;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Contactor.Tests.Tasmota;

/// <summary>The simulated Tasmota device as its firmware v16.0.0 answers, spoken to with raw HTTP.</summary>
public sealed class TasmotaSimulatedBoardTests
{
    private const string Password = "joker";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // CommandHandler gives Status without a value the payload -99 whatever its index, so CmndStatus answers with the Status
    // object alone; Status0 and a value aren't simulated and answer Command Error.
    [Fact]
    public async Task Should_AnswerStatusWithAnIndex_AsStatus()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.OneRelay) { DeviceName = "Shed" };
        device.Start();

        var status = Body(await GetAsync(device.Port, "/cm?cmnd=Status"));
        Assert.StartsWith("{\"Status\":{\"Module\":0,\"DeviceName\":\"Shed\",", status, StringComparison.Ordinal);
        Assert.Equal(status, Body(await GetAsync(device.Port, "/cm?cmnd=Status1")));
        Assert.Equal(status, Body(await GetAsync(device.Port, "/cm?cmnd=status2")));
        Assert.Equal(status, Body(await GetAsync(device.Port, "/cm?cmnd=Status%20%3F")));
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"STATUS0\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Status0")));
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"STATUS 1\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Status%201")));
    }

    [Fact]
    public async Task Should_AnswerAsTheFirmwareDoes()
    {
        var time = new ManualTimeProvider();
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays) { TimeProvider = time };
        device.Start();
        time.Advance(TimeSpan.FromSeconds(3723));
        await device.SwitchRelayAsync(1, true);

        // MqttShowState, byte for byte, chunked as WSContentBegin sends it, with WSHeaderSend's headers.
        var state = await GetAsync(device.Port, "/cm?cmnd=State");
        Assert.StartsWith("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nServer: Tasmota/16.0.0 (ESP8266EX)\r\n", state, StringComparison.Ordinal);
        Assert.Equal("chunked", Header(state, "Transfer-Encoding"));
        Assert.Equal(
            "{\"Time\":\"2026-11-12T11:02:03\",\"Uptime\":\"0T01:02:03\",\"UptimeSec\":3723,\"Heap\":25,\"SleepMode\":\"Dynamic\",\"Sleep\":50,\"LoadAvg\":19,\"MqttCount\":0,"
            + "\"POWER1\":\"ON\",\"POWER2\":\"OFF\","
            + "\"Wifi\":{\"AP\":1,\"SSId\":\"Workshop\",\"BSSId\":\"30:B5:C2:00:00:01\",\"Channel\":6,\"Mode\":\"11n\",\"RSSI\":100,\"Signal\":-48,\"LinkCount\":1,\"Downtime\":\"0T00:00:03\"},"
            + "\"Hostname\":\"tasmota-5A1B2C-6956\",\"IPAddress\":\"127.0.0.1\"}",
            Body(state));

        // ExecuteCommandPower and MqttPublishPowerState: one relay, the others as they were; the words of GetStateNumber.
        Assert.Equal("{\"POWER2\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power2%20On")));
        Assert.Equal("{\"POWER1\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=power1+off")));
        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power1%20toggle")));
        Assert.Equal("{\"POWER2\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power2")));
        Assert.Equal(ChannelMask.Of(1) | ChannelMask.Of(2), device.State.Relays);

        // CmndPowerOnState and ResponseCmndNumber.
        Assert.Equal("{\"PowerOnState\":3}", Body(await GetAsync(device.Port, "/cm?cmnd=PowerOnState")));
        Assert.Equal("{\"PowerOnState\":0}", Body(await GetAsync(device.Port, "/cm?cmnd=PowerOnState%200")));
        Assert.Equal("{\"PowerOnState\":0}", Body(await GetAsync(device.Port, "/cm?cmnd=PowerOnState%209")));
        Assert.Equal(0, device.PowerOnState);

        // A relay the device hasn't, a command it doesn't know, no command (CommandHandler, HandleHttpCommand).
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"POWER3 On\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power3%20On")));
        Assert.Equal("{\"Command\":\"Unknown\",\"Input\":\"FOO\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Foo")));
        Assert.Equal("{\"WARNING\":\"Enter command cmnd=\"}", Body(await GetAsync(device.Port, "/cm")));
        Assert.Equal(ChannelMask.Of(1) | ChannelMask.Of(2), device.State.Relays);
    }

    [Fact]
    public async Task Should_KeepTheTimers_AsCmndTimerAndCmndTimersDo()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.Start();
        const string Cleared = "{\"Enable\":0,\"Mode\":0,\"Time\":\"00:00\",\"Window\":0,\"Days\":\"0000000\",\"Repeat\":0,\"Output\":1,\"Action\":0}";

        // CmndTimers: TIMERS_ENABLED is false by default, and every timer is cleared until set.
        var all = Body(await GetAsync(device.Port, "/cm?cmnd=Timers"));
        Assert.Equal("{\"Timers\":\"OFF\"," + string.Join(",", Enumerable.Range(1, 16).Select(n => $"\"Timer{n}\":{Cleared}")) + "}", all);
        Assert.Equal(ChannelMask.None, TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(all)).Relays(2));

        // The docs' examples, as CmndTimer keeps them and PrepShowTimer shows them: Days as digits from Sunday, a
        // negative offset from sunset as 12 hours added and shown with its sign again.
        Assert.Equal(
            "{\"Timer4\":{\"Enable\":1,\"Mode\":0,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"1100110\",\"Repeat\":0,\"Output\":2,\"Action\":2}}",
            Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Timer4 {\"Enable\":1,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"SM00TF0\",\"Repeat\":0,\"Output\":2,\"Action\":2}"))));
        Assert.Equal(
            "{\"Timer1\":{\"Enable\":1,\"Mode\":2,\"Time\":\"-02:23\",\"Window\":0,\"Days\":\"1111111\",\"Repeat\":1,\"Output\":1,\"Action\":1}}",
            Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Timer1 {\"Enable\":1,\"Mode\":2,\"Time\":\"-2:23\",\"Window\":0,\"Days\":\"11TW11S\",\"Repeat\":1,\"Output\":1,\"Action\":1}"))));

        // Only the names given change: the app's turn-off keeps the rest of the timer. An output the device hasn't is 1.
        Assert.Equal(
            "{\"Timer4\":{\"Enable\":0,\"Mode\":0,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"1100110\",\"Repeat\":0,\"Output\":2,\"Action\":2}}",
            Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.TimerOff(4), ""))));
        Assert.Contains("\"Output\":1,", Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Timer5 {\"Output\":9}"))), StringComparison.Ordinal);

        // A number copies a timer, 0 clears it; a timer the device hasn't is an error, JSON it can't parse says so.
        Assert.Equal("{\"Timer6\":{\"Enable\":0,\"Mode\":0,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"1100110\",\"Repeat\":0,\"Output\":2,\"Action\":2}}", Body(await GetAsync(device.Port, "/cm?cmnd=Timer6%204")));
        Assert.Equal($"{{\"Timer6\":{Cleared}}}", Body(await GetAsync(device.Port, "/cm?cmnd=Timer6%200")));
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"TIMER17\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Timer17")));
        Assert.Equal("{\"Timer2\":\"Invalid JSON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Timer2%20%7Bbad")));

        // Timers 1 turns them all on; the answer is the switch and every timer again.
        var on = TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(Body(await GetAsync(device.Port, "/cm?cmnd=Timers%201"))));
        Assert.True(on.Enabled);
        Assert.Equal([1], on.Timers.Where(t => t.Enabled).Select(t => t.Number));
        Assert.True(device.TimersEnabled);

        // A firmware built without timers doesn't know the commands.
        device.HasTimers = false;
        Assert.Equal("{\"Command\":\"Unknown\",\"Input\":\"TIMERS\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Timers")));
        Assert.Equal("{\"Command\":\"Unknown\",\"Input\":\"TIMER3 0\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Timer3%200")));
    }

    [Fact]
    public async Task Should_KeepTheRuleSets_AsCmndRuleDoes()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.Start();

        // CmndRule's answer, byte for byte: off, no rules, MAX_RULE_SIZE free less the NUL.
        Assert.Equal(
            "{\"Rule1\":{\"State\":\"OFF\",\"Once\":\"OFF\",\"StopOnError\":\"OFF\",\"Length\":0,\"Free\":511,\"Rules\":\"\"}}",
            Body(await GetAsync(device.Port, "/cm?cmnd=Rule1")));

        // Text sets the rules and leaves the rule set off (docs: "you have to enable it"); "+" appends after a space;
        // EscapeJSONString escapes a quote.
        Assert.Equal(
            "{\"Rule2\":{\"State\":\"OFF\",\"Once\":\"OFF\",\"StopOnError\":\"OFF\",\"Length\":35,\"Free\":476,\"Rules\":\"ON Power1#State=1 DO Power2 1 ENDON\"}}",
            Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Rule2 ON Power1#State=1 DO Power2 1 ENDON"))));
        Assert.Contains(
            "\"Rules\":\"ON Power1#State=1 DO Power2 1 ENDON ON x DO Publish a \\\"b\\\" ENDON\"",
            Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Rule2 +ON x DO Publish a \"b\" ENDON"))),
            StringComparison.Ordinal);

        // 1 turns it on, 5 its one-shot, 0 off again; its rules stay. '"' clears them.
        Assert.Contains("\"State\":\"ON\"", Body(await GetAsync(device.Port, "/cm?cmnd=Rule2%201")), StringComparison.Ordinal);
        Assert.Contains("\"Once\":\"ON\"", Body(await GetAsync(device.Port, "/cm?cmnd=Rule2%205")), StringComparison.Ordinal);
        var off = Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.RuleSetOff(2), "")));
        Assert.Equal(new TasmotaRuleSet(2, false, 63), TasmotaJson.ReadRuleSet(Encoding.UTF8.GetBytes(off), 2));
        Assert.Contains("\"Length\":0,", Body(await GetAsync(device.Port, "/cm?cmnd=Rule2%20%22")), StringComparison.Ordinal);

        // A rule set the device hasn't is an error; a firmware without rules doesn't know the command.
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"RULE4\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Rule4")));
        device.HasRules = false;
        Assert.Equal("{\"Command\":\"Unknown\",\"Input\":\"RULE\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Rule1")));
    }

    [Fact]
    public async Task Should_InterlockTheRelays_AsCmndInterlockAndExecuteCommandPowerDo()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.FourRelays);
        device.Start();

        // Off by default (APP_INTERLOCK_MODE), one group of every relay (APP_INTERLOCK_GROUP_1).
        Assert.Equal("{\"Interlock\":\"OFF\",\"Groups\":\"1,2,3,4\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Interlock")));

        // The docs' groups; a relay named twice counts once, a group of one is dropped.
        Assert.Equal("{\"Interlock\":\"OFF\",\"Groups\":\"1,2 3,4\"}", Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Interlock 1,2 3,4"))));
        Assert.Equal("{\"Interlock\":\"OFF\",\"Groups\":\"1,2\"}", Body(await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Interlock 1,2 2,3"))));
        await GetAsync(device.Port, "/cm?cmnd=" + Uri.EscapeDataString("Interlock 1,2 3,4"));

        // Turned on, a group with two relays on goes off (SetDevicePower); then an on turns the other of its group off
        // first, and the answer has a line for each (MqttPublishPowerState).
        await device.SwitchRelayAsync(3, true);
        await device.SwitchRelayAsync(4, true);
        Assert.Equal("{\"Interlock\":\"ON\",\"Groups\":\"1,2 3,4\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Interlock%201")));
        Assert.Equal(ChannelMask.None, device.State.Relays);
        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power1%20On")));
        Assert.Equal("{\"POWER1\":\"OFF\",\"POWER2\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power2%20On")));
        Assert.Equal("{\"POWER3\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power3%20On")));
        Assert.Equal(ChannelMask.Of([2, 3]), device.State.Relays);
        Assert.Equal(false, TasmotaJson.ReadPower("{\"POWER1\":\"OFF\",\"POWER2\":\"ON\"}"u8, 1));
        Assert.Equal(true, TasmotaJson.ReadPower("{\"POWER1\":\"OFF\",\"POWER2\":\"ON\"}"u8, 2));

        // Interlock 0 turns it off and keeps the groups; the relays then switch on their own.
        Assert.Equal("{\"Interlock\":\"OFF\",\"Groups\":\"1,2 3,4\"}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.InterlockOff, ""))));
        Assert.Equal("{\"POWER4\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power4%20On")));
        Assert.Equal(ChannelMask.Of([2, 3, 4]), device.State.Relays);

        // On a device with one relay any Interlock, a read too, sets it back to APP_INTERLOCK_MODE (CmndInterlock).
        await using var one = new TasmotaSimulator(TasmotaModels.OneRelay);
        one.Start();
        Assert.Equal("{\"Interlock\":\"OFF\"}", Body(await GetAsync(one.Port, "/cm?cmnd=Interlock%201")));
        Assert.False(one.InterlockEnabled);
    }

    [Fact]
    public async Task Should_KeepThePulseTimers_AsCmndPulsetimeDoes_AndEndOneWhenRun()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.Start();

        // Every pulse timer without an index: MAX_PULSETIMERS of each, all 0 (APP_PULSETIME).
        var zeros = string.Join(",", Enumerable.Repeat(0, 32));
        Assert.Equal($"{{\"PulseTime\":{{\"Set\":[{zeros}],\"Remaining\":[{zeros}]}}}}", Body(await GetAsync(device.Port, "/cm?cmnd=PulseTime")));

        // One with an index, set; one with a value and no index is pulse timer 1; one the device hasn't is an error.
        Assert.Equal("{\"PulseTime2\":{\"Set\":160,\"Remaining\":0}}", Body(await GetAsync(device.Port, "/cm?cmnd=PulseTime2%20160")));
        Assert.Equal("{\"PulseTime1\":{\"Set\":5,\"Remaining\":0}}", Body(await GetAsync(device.Port, "/cm?cmnd=PulseTime%205")));
        Assert.Equal("{\"Command\":\"Error\",\"Input\":\"PULSETIME33\"}", Body(await GetAsync(device.Port, "/cm?cmnd=PulseTime33")));
        Assert.Equal([5, 160], TasmotaJson.ReadPulseTimes(Encoding.UTF8.GetBytes(Body(await GetAsync(device.Port, "/cm?cmnd=PulseTime"))))!.Take(2));

        // A relay that is on with its pulse timer set turns off when it ends; with PowerOnState 5 one that is off turns on.
        Assert.Empty(device.RunnableRules);
        await device.SwitchRelayAsync(2, true);
        Assert.Equal(["PulseTime 2: relay 2 off"], device.RunnableRules.Select(r => r.Name));
        await device.RunRuleAsync("pulse-2");
        Assert.Equal(ChannelMask.None, device.State.Relays);
        device.SetPowerOnState(TasmotaApi.PowerOnPulseTimeOn);
        Assert.Equal(["PulseTime 1: relay 1 on", "PulseTime 2: relay 2 on"], device.RunnableRules.Select(r => r.Name));

        // PulseTime<x> 0 turns it off.
        Assert.Equal("{\"PulseTime2\":{\"Set\":0,\"Remaining\":0}}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.PulseTimeOff(2), ""))));
        Assert.Equal(["PulseTime 1: relay 1 on"], device.RunnableRules.Select(r => r.Name));
    }

    [Fact]
    public async Task Should_RunAnArmedTimer_AsTimerEverySecondDoes()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.SetTimer(new TasmotaSimulatedTimer(1, Enable: true, Time: 390, Days: TasmotaSimulatedTimer.EveryDay, Repeat: false, Output: 2, Action: 1));
        device.SetTimer(new TasmotaSimulatedTimer(2, Enable: true, Days: TasmotaSimulatedTimer.EveryDay, Repeat: true, Output: 1, Action: 2));
        device.SetTimer(new TasmotaSimulatedTimer(3, Enable: true, Output: 1, Action: 3));

        // Nothing runs while the switch for all timers is off; a rule or blink (action 3) isn't simulated.
        Assert.Empty(device.RunnableRules);
        device.SetTimersEnabled(true);
        Assert.Equal(["Timer 1: relay 2 on", "Timer 2: toggle relay 1"], device.RunnableRules.Select(r => r.Name));

        // A timer that doesn't repeat disarms itself as it runs.
        Assert.NotNull(await device.RunRuleAsync("timer-1"));
        Assert.Equal(ChannelMask.Of(2), device.State.Relays);
        Assert.False(device.Timers[0].Enable);
        Assert.Null(await device.RunRuleAsync("timer-1"));

        // Toggle, twice; a locked relay (PowerLock) stays as it is.
        await device.RunRuleAsync("timer-2");
        Assert.Equal(ChannelMask.Of([1, 2]), device.State.Relays);
        device.FailRelays = 0b01;
        await device.RunRuleAsync("timer-2");
        Assert.Equal(ChannelMask.Of([1, 2]), device.State.Relays);
        Assert.True(device.Timers[1].Enable);

        // Without power the device takes no setting, and keeps its timers after.
        await device.CutPowerAsync();
        device.SetTimer(new TasmotaSimulatedTimer(2));
        device.SetTimersEnabled(false);
        await device.RestorePowerAsync();
        Assert.True(device.TimersEnabled);
        Assert.True(device.Timers[1].Enable);
        Assert.Equal("toggle relay 1 at 00:00, every day", device.Timers[1].Text);
        Assert.Equal("relay 2 on at 06:30, every day, once", device.Timers[0].Text);
    }

    [Fact]
    public async Task Should_NameItsOnlyRelay_AsSetOption26Says()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.OneRelay);
        device.Start();

        Assert.Equal("{\"POWER\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power1%20On")));
        Assert.Contains(",\"POWER\":\"ON\",", Body(await GetAsync(device.Port, "/cm?cmnd=State")), StringComparison.Ordinal);

        device.UseIndexes = true;
        Assert.Equal("{\"POWER1\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power%20Off")));
        Assert.Contains(",\"POWER1\":\"OFF\",", Body(await GetAsync(device.Port, "/cm?cmnd=State")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_CloseACommand_WhoseRefererIsntTheDevice_UnlessSetOption128IsOn()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays, Password, NullLogger.Instance);
        device.Start();
        const string target = "/cm?user=admin&password=joker&cmnd=Power1%20On";

        // HttpCheckPriviledgedAccess: no Referer, another name, or the name not right after "http://": nothing sent.
        Assert.Equal("", await GetAsync(device.Port, target, null));
        Assert.Equal("", await GetAsync(device.Port, target, "http://plug.example/"));
        Assert.Equal("", await GetAsync(device.Port, target, "https://127.0.0.1/"));
        Assert.Equal(ChannelMask.None, device.State.Relays);

        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, target, "HTTP://TASMOTA-5A1B2C-6956:8190/")));

        // Reached by another name, as host.docker.internal from the app's container.
        device.AppAddress = "host.docker.internal";
        Assert.Equal("{\"POWER1\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?user=admin&password=joker&cmnd=Power1%20Off", "http://host.docker.internal:8190/")));
        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, target, $"http://127.0.0.1:{device.Port}/")));

        device.AllowAnyReferer = true;
        Assert.Equal("{\"POWER1\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?user=admin&password=joker&cmnd=Power1%20Off", null)));
    }

    [Fact]
    public async Task Should_AskForThePassword_AsHandleHttpCommandDoes()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays, Password, NullLogger.Instance);
        device.Start();

        const string warning = "{\"WARNING\":\"Need user=<username>&password=<password>\"}";
        var none = await GetAsync(device.Port, "/cm?cmnd=Power1%20On");
        Assert.StartsWith("HTTP/1.1 401 Unauthorized\r\n", none, StringComparison.Ordinal);
        Assert.Equal(warning, Body(none));
        Assert.Equal(warning, Body(await GetAsync(device.Port, "/cm?user=admin&password=wrong&cmnd=Power1%20On")));
        Assert.Equal(warning, Body(await GetAsync(device.Port, "/cm?user=root&password=joker&cmnd=Power1%20On")));
        Assert.Equal(ChannelMask.None, device.State.Relays);

        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?user=admin&password=joker&cmnd=Power1%20On")));

        // What the tests read never holds the password.
        Assert.Equal(["Power1 On", "Power1 On (with password)", "Power1 On (with password)", "Power1 On (with password)"], device.Received);

        // WebPassword while the app runs: the old one is wrong from now on.
        device.ChangePassword("other");
        Assert.Equal(warning, Body(await GetAsync(device.Port, "/cm?user=admin&password=joker&cmnd=State")));
    }

    [Fact]
    public async Task Should_AnswerAnotherPath_WithHandleNotFoundsPage_AndKeepThePasswordOutOfItsTraffic()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.OneRelay, Password, NullLogger.Instance);
        List<BoardTraceEntry> traces = [];
        device.Traced += (_, entry) =>
        {
            lock (traces)
            {
                traces.Add(entry);
            }
        };
        device.Start();

        var page = await GetAsync(device.Port, "/rpc?user=admin&password=joker");
        Assert.StartsWith("HTTP/1.1 404 Not Found\r\nContent-Type: text/plain\r\n", page, StringComparison.Ordinal);
        Assert.Equal("File Not Found\n\nURI: /rpc\nMethod: GET\nArguments: 2\n user: admin\n password: joker\n", Body(page));
        _ = await GetAsync(device.Port, "/cm?user=admin&password=joker&cmnd=State");

        lock (traces)
        {
            Assert.NotEmpty(traces);
            Assert.DoesNotContain(traces, t => t.Text.Contains(Password, StringComparison.Ordinal) || (t.Bytes?.Contains(Password, StringComparison.Ordinal) ?? false));
        }
    }

    [Fact]
    public async Task Should_KeepALockedRelay_AsItIs()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays) { FailRelays = 0b10 };
        device.Start();

        // PowerLock: "Only show state. Make no change." The answer names the relay as it still is.
        Assert.Equal("{\"POWER2\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power2%20On")));
        Assert.Equal("{\"POWER1\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power1%20On")));
        Assert.Equal(ChannelMask.Of(1), device.State.Relays);
    }

    [Fact]
    public async Task Should_HoldEveryRelayOn_WithPowerOnState4()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.ThreeRelays);
        device.Start();

        // CmndPowerOnState turns every relay on at once, and SetDevicePower keeps them on.
        Assert.Equal("{\"PowerOnState\":4}", Body(await GetAsync(device.Port, "/cm?cmnd=PowerOnState%204")));
        Assert.Equal(new ChannelMask(0b111), device.State.Relays);
        Assert.Equal("{\"POWER2\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power2%20Off")));
        Assert.Equal(new ChannelMask(0b111), device.State.Relays);
    }

    [Theory]
    [InlineData(0, 0b0000)]
    [InlineData(1, 0b1111)]
    [InlineData(2, 0b1010)]
    [InlineData(3, 0b0101)]
    [InlineData(4, 0b1111)]
    [InlineData(5, 0b0000)]
    public async Task Should_BringTheRelaysBack_AsPowerOnStateSays(int powerOnState, int after)
    {
        await using var device = new TasmotaSimulator(TasmotaModels.FourRelays);
        device.Start();
        await device.SwitchRelayAsync(1, true);
        await device.SwitchRelayAsync(3, true);
        device.SetPowerOnState(powerOnState);

        await device.CutPowerAsync();
        Assert.Equal(ChannelMask.None, device.State.Relays);

        // Nothing answers, and nothing reaches the relays, while it is off.
        Assert.Equal("", await GetAsync(device.Port, "/cm?cmnd=Power2%20On"));

        await device.RestorePowerAsync();
        Assert.Equal(new ChannelMask((ulong)after), device.State.Relays);
        Assert.Contains("\"UptimeSec\":0,", Body(await GetAsync(device.Port, "/cm?cmnd=State")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_HaveButtonsAndSwitches_AsCmndGpioSetoptionAndSwitchModeAnswer()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.SetButton(1, onPin: true);
        device.SetSwitch(2, onPin: true);
        device.Start();

        // Gpio 255: every ESP8266 pin but the flash pins (FlashPin), each with its function's name and number.
        Assert.Equal(
            "{\"GPIO0\":{\"Button1\":32},\"GPIO1\":{\"None\":0},\"GPIO2\":{\"Switch2\":161},\"GPIO3\":{\"None\":0},\"GPIO4\":{\"None\":0},"
            + "\"GPIO5\":{\"Relay2\":225},\"GPIO9\":{\"None\":0},\"GPIO10\":{\"None\":0},\"GPIO12\":{\"Relay1\":224},\"GPIO13\":{\"None\":0},"
            + "\"GPIO14\":{\"None\":0},\"GPIO15\":{\"None\":0},\"GPIO16\":{\"None\":0},\"GPIO17\":{\"None\":0}}",
            Body(await GetAsync(device.Port, "/cm?cmnd=Gpio%20255")));

        // SetOption73 and SetOption114: shown without a value, set with 0 or 1, any other value an error (CmndSetoptionBase).
        Assert.Equal("{\"SetOption73\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=SetOption73")));
        Assert.Contains("\"Command\":\"Error\"", Body(await GetAsync(device.Port, "/cm?cmnd=SetOption114%202")), StringComparison.Ordinal);
        Assert.Equal("{\"SetOption114\":\"ON\"}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.SwitchesOff, ""))));
        Assert.True(device.SwitchesDetached);
        Assert.False(device.ButtonsDetached);

        // SwitchMode0 shows every switch's mode (MAX_SWITCHES_SET), SwitchMode<x> one, each set with 0 to 16 (CmndSwitchMode).
        Assert.Equal($"{{\"SwitchMode\":[{string.Join(",", Enumerable.Repeat(0, 32))}]}}", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchMode0")));
        Assert.Equal("{\"SwitchMode2\":1}", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchMode2%201")));
        Assert.Equal("{\"SwitchMode2\":1}", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchMode2%2017")));
        Assert.Contains("\"Command\":\"Error\"", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchMode33")), StringComparison.Ordinal);

        // A button press toggles its relay; a switch detached switches nothing, attached in SwitchMode 1 it follows.
        Assert.Equal(["Button 1: a press toggles relay 1"], device.RunnableRules.Select(r => r.Name));
        await device.RunRuleAsync("button-1");
        Assert.Equal(ChannelMask.Of(1), device.State.Relays);
        device.SetSwitchesDetached(false);
        Assert.Equal("Switch 2 (SwitchMode 1): closing turns relay 2 on", device.RunnableRules.Single(r => r.Id == "switch-2").Name);
        await device.RunRuleAsync("switch-2");
        Assert.Equal("Switch 2 (SwitchMode 1): opening turns relay 2 off", device.RunnableRules.Single(r => r.Id == "switch-2").Name);
        Assert.Equal(ChannelMask.Of([1, 2]), device.State.Relays);

        // Detached, the buttons switch nothing.
        Assert.Equal("{\"SetOption73\":\"ON\"}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.ButtonsOff, ""))));
        Assert.Null(await device.RunRuleAsync("button-1"));
        Assert.Equal(ChannelMask.Of([1, 2]), device.State.Relays);
    }

    [Fact]
    public async Task Should_KeepTheTopics_AsCmndButtonTopicSwitchTopicFullTopicAndGroupTopicDo()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        device.SetButton(1, onPin: true);
        device.SetSwitch(2, onPin: true);
        device.SetSwitchMode(2, 1);
        device.SetButtonsDetached(true);
        device.SetSwitchesDetached(true);
        device.Start();

        // As my_user_config.h has them: MQTT on, FullTopic "%prefix%/%topic%/", GroupTopic1 "tasmotas", ButtonTopic and
        // SwitchTopic "0"; GroupTopic without an index answers all four (ResponseCmndAll).
        Assert.Equal("{\"SetOption3\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=SetOption3")));
        Assert.Equal("{\"FullTopic\":\"%prefix%/%topic%/\"}", Body(await GetAsync(device.Port, "/cm?cmnd=FullTopic")));
        Assert.Equal("{\"GroupTopic1\":\"tasmotas\",\"GroupTopic2\":\"\",\"GroupTopic3\":\"\",\"GroupTopic4\":\"\"}", Body(await GetAsync(device.Port, "/cm?cmnd=GroupTopic")));
        Assert.Equal("{\"ButtonTopic\":\"0\"}", Body(await GetAsync(device.Port, "/cm?cmnd=ButtonTopic")));
        Assert.Contains("\"Topic\":\"tasmota_5A1B2C\",\"ButtonTopic\":\"0\",", Body(await GetAsync(device.Port, "/cm?cmnd=Status")), StringComparison.Ordinal);
        Assert.Empty(device.RunnableRules);

        // ButtonTopic 1 copies the running topic (SC_USER): a detached button's press then comes back through the broker
        // and turns its relay on. ButtonTopic 0 clears it (SC_CLEAR): "".
        Assert.Equal("{\"ButtonTopic\":\"tasmota_5A1B2C\"}", Body(await GetAsync(device.Port, "/cm?cmnd=ButtonTopic%201")));
        Assert.Equal(["Button 1, through MQTT: a press turns relay 1 on"], device.RunnableRules.Select(r => r.Name));
        await device.RunRuleAsync("mqtt-button-1");
        await device.RunRuleAsync("mqtt-button-1");
        Assert.Equal(ChannelMask.Of(1), device.State.Relays);
        Assert.Equal("{\"ButtonTopic\":\"\"}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.ButtonTopicOff, ""))));
        Assert.Empty(device.RunnableRules);

        // A switch topic a group topic names: the detached switch follows into its relay by its SwitchMode.
        Assert.Equal("{\"SwitchTopic\":\"tasmotas\"}", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchTopic%20tasmotas")));
        await device.RunRuleAsync("mqtt-switch-2");
        Assert.Equal(ChannelMask.Of([1, 2]), device.State.Relays);
        Assert.Equal("{\"SwitchTopic\":\"\"}", Body(await GetAsync(device.Port, TasmotaApi.Target(TasmotaApi.SwitchTopicOff, ""))));

        // MQTT off: no topic reaches the device.
        device.SetSwitchTopic(TasmotaSimulator.Topic);
        Assert.NotEmpty(device.RunnableRules);
        Assert.Equal("{\"SetOption3\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=SetOption3%200")));
        Assert.Empty(device.RunnableRules);
    }

    // The shutter driver (issue #674): "Unknown" while SetOption80 is 0, as CommandHandler answers a command no driver
    // decodes; then ShutterRelay names each shutter's start relay up to the first 0, and ShutterButton<x> its buttons as
    // CmndShutterButton writes them. A shutter's button moves it, detached or not, and never toggles its own relay.
    [Fact]
    public async Task Should_AnswerTheShutters_AsCmndShutterRelayAndCmndShutterButtonDo()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.FourRelays);
        device.SetButton(1, onPin: true);
        device.SetButton(2, onPin: true);
        device.SetShutterRelay(1, 3);
        device.SetShutterButton(1, 1, everyShutter: true);
        device.Start();

        Assert.Equal("{\"Command\":\"Unknown\",\"Input\":\"SHUTTERRELAY\"}", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterRelay")));
        Assert.Equal(["Button 1: a press toggles relay 1", "Button 2: a press toggles relay 2"], device.RunnableRules.Select(r => r.Name));

        device.SetShuttersOn(true);
        Assert.Equal("{\"ShutterRelay1\":3}", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterRelay")));
        Assert.Equal("{\"ShutterButton1\":\"1 100 50 74 100 - - - 1 1\"}", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterButton1")));
        Assert.Equal("{\"ShutterButton2\":\"-\"}", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterButton2")));
        Assert.Equal(["Button 1, shutter 1: a press opens it, relay 3 on", "Button 2: a press toggles relay 2"], device.RunnableRules.Select(r => r.Name));
        await device.RunRuleAsync("shutter-button-1");
        Assert.Equal(ChannelMask.Of(3), device.State.Relays);

        // Setting them isn't simulated: nothing changes.
        Assert.Contains("\"Command\":\"Error\"", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterButton1%200")), StringComparison.Ordinal);
        Assert.Equal(1, device.ShutterOfButton(1));

        // No shutter: {}.
        device.SetShutterRelay(1, 0);
        Assert.Equal("{}", Body(await GetAsync(device.Port, "/cm?cmnd=ShutterRelay")));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetShutterRelay(1, 4));
    }

    [Fact]
    public async Task Should_SurviveMalformedRequests_AndAnswerAfterwards()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.OneRelay);
        device.Start();

        Assert.Equal("", await RawAsync(device.Port, "NOT HTTP\r\n\r\n"));
        Assert.Equal("", await RawAsync(device.Port, "GET / HTTP/1.1\r\nX: " + new string('a', 9000) + "\r\n\r\n"));
        Assert.Equal("", await RawAsync(device.Port, "GET /cm?cmnd=State HTTP/1.1\r\nHost: x"));
        Assert.StartsWith("HTTP/1.1 404", await GetAsync(device.Port, "/cm%ZZ?cmnd=%ZZ&password=%"), StringComparison.Ordinal);
        Assert.Contains("\"Command\":\"Error\"", Body(await GetAsync(device.Port, "/cm?cmnd=Power99999999999%20On")), StringComparison.Ordinal);
        Assert.Contains("\"Command\":\"Error\"", Body(await GetAsync(device.Port, "/cm?cmnd=SwitchMode99999999999%201")), StringComparison.Ordinal);
        Assert.Equal("{\"SetOption73\":\"OFF\"}", Body(await GetAsync(device.Port, "/cm?cmnd=SetOption73%20-5")));
        Assert.StartsWith("{\"GPIO0\":", Body(await GetAsync(device.Port, "/cm?cmnd=Gpio%20%7B%22GPIO%22")), StringComparison.Ordinal);

        Assert.Equal("{\"POWER\":\"ON\"}", Body(await GetAsync(device.Port, "/cm?cmnd=Power1%20On")));
    }

    [Fact]
    public async Task Should_ShowWhatTheDeviceDoes_OnItsPage()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.TwoRelays);
        Assert.Equal("Each relay comes back as it was (PowerOnState 3).", device.AfterPowerCut);
        device.SetPowerOnState(2);
        Assert.Equal("Each relay comes back the opposite of before (PowerOnState 2).", device.AfterPowerCut);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetPowerOnState(6));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.SetInputAsync(1, true));
        Assert.Throws<ArgumentException>(() => new TasmotaSimulator(Contactor.Boards.Shelly.ShellyModels.OneRelay));
        Assert.Throws<InvalidOperationException>(() => device.ChangePassword("x"));
    }

    private static Task<string> GetAsync(int port, string target)
    {
        return GetAsync(port, target, $"http://127.0.0.1:{port}/");
    }

    private static Task<string> GetAsync(int port, string target, string? referer)
    {
        var header = referer is null ? "" : $"Referer: {referer}\r\n";
        return RawAsync(port, $"GET {target} HTTP/1.1\r\nHost: 127.0.0.1\r\n{header}Connection: close\r\n\r\n");
    }

    private static async Task<string> RawAsync(int port, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port, Cancel);
        var stream = tcp.GetStream();
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request), Cancel);
        }
        catch (IOException)
        {
            // Closed by the device before the whole request went: no answer.
            return "";
        }

        return await ReadAllAsync(stream);
    }

    private static async Task<string> ReadAllAsync(NetworkStream stream)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, Cancel)) > 0)
            {
                memory.Write(buffer, 0, read);
            }
        }
        catch (IOException)
        {
            // Reset by the simulator: what came before counts.
        }

        return Encoding.UTF8.GetString(memory.ToArray());
    }

    // The body of a chunked answer, its chunks put together.
    private static string Body(string response)
    {
        var rest = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        var body = new StringBuilder();
        while (true)
        {
            var end = rest.IndexOf("\r\n", StringComparison.Ordinal);
            var size = Convert.ToInt32(rest[..end], 16);
            if (size == 0)
            {
                return body.ToString();
            }

            body.Append(rest.AsSpan(end + 2, size));
            rest = rest[(end + 2 + size + 2)..];
        }
    }

    private static string? Header(string response, string name)
    {
        return response.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.OrdinalIgnoreCase))?[(name.Length + 2)..];
    }
}
