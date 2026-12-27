using System.Text;
using Contactor.Boards;
using Contactor.Boards.Tasmota;

namespace Contactor.Tests.Tasmota;

/// <summary>
/// The commands the app sends and the answers it reads, byte for byte as Tasmota v16.0.0 builds them
/// (Contactor.Boards.Tasmota/README.md names the function for each).
/// </summary>
public sealed class TasmotaJsonTests
{
    // MqttShowState (support_tasmota.ino) on an ESP8266 with two relays, no light, no battery and no ADC.
    private const string TwoRelayState =
        "{\"Time\":\"2026-11-12T10:00:00\",\"Uptime\":\"0T01:02:03\",\"UptimeSec\":3723,\"Heap\":25,\"SleepMode\":\"Dynamic\",\"Sleep\":50,\"LoadAvg\":19,\"MqttCount\":0,"
        + "\"POWER1\":\"ON\",\"POWER2\":\"OFF\","
        + "\"Wifi\":{\"AP\":1,\"SSId\":\"Workshop\",\"BSSId\":\"30:B5:C2:00:00:01\",\"Channel\":6,\"Mode\":\"11n\",\"RSSI\":100,\"Signal\":-48,\"LinkCount\":1,\"Downtime\":\"0T00:00:03\"},"
        + "\"Hostname\":\"tasmota-5A1B2C-6956\",\"IPAddress\":\"192.168.1.20\"}";

    [Fact]
    public void Should_WriteTheCommands_AsTheDocsShowThem()
    {
        // "Commands", "with Web Requests": /cm?cmnd=Power%20On, and with a password /cm?user=admin&password=joker&cmnd=…
        Assert.Equal("/cm?cmnd=Power1%20On", TasmotaApi.Target(TasmotaApi.Power(1, on: true), ""));
        Assert.Equal("/cm?user=admin&password=joker&cmnd=Power4%20Off", TasmotaApi.Target(TasmotaApi.Power(4, on: false), "joker"));
        Assert.Equal("/cm?cmnd=State", TasmotaApi.Target(TasmotaApi.State, ""));
        Assert.Equal("/cm?cmnd=PowerOnState%203", TasmotaApi.Target(TasmotaApi.SetPowerOn(PowerOnState.AsBefore), ""));

        // A password with characters the query would otherwise split or end on is escaped.
        Assert.Equal("/cm?user=admin&password=a%26b%3Dc%20%C3%B6%23&cmnd=State", TasmotaApi.Target(TasmotaApi.State, "a&b=c ö#"));
    }

    [Fact]
    public void Should_MapPowerOnState_ToTheStatesTheAppSets()
    {
        Assert.Equal(PowerOnState.Off, TasmotaApi.ToPowerOnState(0));
        Assert.Equal(PowerOnState.On, TasmotaApi.ToPowerOnState(1));
        Assert.Equal(PowerOnState.AsBefore, TasmotaApi.ToPowerOnState(3));

        // Toggle, always on and PulseTime: settings the app doesn't offer, so not one it can name.
        Assert.Null(TasmotaApi.ToPowerOnState(2));
        Assert.Null(TasmotaApi.ToPowerOnState(4));
        Assert.Null(TasmotaApi.ToPowerOnState(5));
        Assert.Null(TasmotaApi.ToPowerOnState(-1));

        Assert.Equal((0, 1, 3), (TasmotaApi.ToPowerOnValue(PowerOnState.Off), TasmotaApi.ToPowerOnValue(PowerOnState.On), TasmotaApi.ToPowerOnValue(PowerOnState.AsBefore)));
        Assert.Throws<ArgumentOutOfRangeException>(() => TasmotaApi.ToPowerOnValue(PowerOnState.FollowsInput));
        Assert.False(TasmotaApi.PowerOn.PerRelay);
    }

    [Fact]
    public void Should_ReadTheState_AsMqttShowStateBuildsIt()
    {
        Assert.Equal(new TasmotaPowers(2, 0b01, Indexed: true), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(TwoRelayState)));

        // GetPowerDevice: one relay is "POWER", or "POWER1" with SetOption26 1.
        var one = TwoRelayState.Replace("\"POWER1\":\"ON\",\"POWER2\":\"OFF\"", "\"POWER\":\"ON\"", StringComparison.Ordinal);
        Assert.Equal(new TasmotaPowers(1, 0b1, Indexed: false), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(one)));
        var indexed = TwoRelayState.Replace(",\"POWER2\":\"OFF\"", "", StringComparison.Ordinal);
        Assert.Equal(new TasmotaPowers(1, 0b1, Indexed: true), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(indexed)));

        // A device without relays: none counted, which the client refuses as another model.
        var none = TwoRelayState.Replace("\"POWER1\":\"ON\",\"POWER2\":\"OFF\",", "", StringComparison.Ordinal);
        Assert.Equal(0, TasmotaJson.ReadState(Encoding.UTF8.GetBytes(none)).Count);
    }

    [Theory]
    [InlineData("{\"POWER1\":\"ON\"}")] // Not State's answer: no UptimeSec.
    [InlineData("{\"UptimeSec\":\"1\",\"POWER1\":\"ON\"}")]
    [InlineData("{\"UptimeSec\":1,\"POWER\":\"ON\",\"POWER2\":\"OFF\"}")] // With and without numbers.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"ON\",\"POWER3\":\"OFF\"}")] // Relay 2 left out.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"on\"}")] // StateText2 changed.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"AN\"}")]
    [InlineData("{\"UptimeSec\":1,\"POWER1\":true}")]
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"ON\",\"POWER1\":\"OFF\"}")] // Twice, two states.
    [InlineData("{\"UptimeSec\":1,\"POWER65\":\"ON\"}")]
    [InlineData("[{\"UptimeSec\":1}]")]
    [InlineData("<html>")]
    [InlineData("")]
    public void Should_RefuseAStateItCantRead(string body)
    {
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Should_RefuseAnAnswer_LongerThanTheLimit_OrTooDeep()
    {
        var huge = "{\"UptimeSec\":1,\"POWER1\":\"ON\",\"x\":\"" + new string('a', TasmotaApi.MaxResponseBytes) + "\"}";
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(huge)));

        var deep = "{\"UptimeSec\":1,\"a\":" + string.Concat(Enumerable.Repeat("[", 20)) + string.Concat(Enumerable.Repeat("]", 20)) + "}";
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(deep)));
    }

    [Fact]
    public void Should_ReadTheSwitchedRelay_AsMqttPublishPowerStateAnswers()
    {
        Assert.True(TasmotaJson.ReadPower("{\"POWER2\":\"ON\"}"u8, 2));
        Assert.False(TasmotaJson.ReadPower("{\"POWER2\":\"OFF\"}"u8, 2));
        Assert.True(TasmotaJson.ReadPower("{\"POWER\":\"ON\"}"u8, 1));

        // Another relay, or CommandHandler's error: not this one.
        Assert.Null(TasmotaJson.ReadPower("{\"POWER1\":\"ON\"}"u8, 2));
        Assert.Null(TasmotaJson.ReadPower("{\"Command\":\"Error\",\"Input\":\"POWER5 ON\"}"u8, 5));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPower("{\"POWER2\":\"1\"}"u8, 2));
    }

    [Fact]
    public void Should_ReadPowerOnState_AsResponseCmndNumberAnswers()
    {
        Assert.Equal(3, TasmotaJson.ReadPowerOnState("{\"PowerOnState\":3}"u8));
        Assert.Null(TasmotaJson.ReadPowerOnState("{\"Command\":\"Unknown\",\"Input\":\"POWERONSTATE\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPowerOnState("{\"PowerOnState\":\"3\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPowerOnState("{\"PowerOnState\":3.5}"u8));
    }

    [Fact]
    public void Should_WriteTheTimerCommands_AsTheDocsShowThem()
    {
        // Timers: "Timer<x>" with "{ "name":value ; .. }", here only Enable, so the rest of the timer stays.
        Assert.Equal("Timer3 {\"Enable\":0}", TasmotaApi.TimerOff(3));
        Assert.Equal("/cm?cmnd=Timer16%20%7B%22Enable%22%3A0%7D", TasmotaApi.Target(TasmotaApi.TimerOff(16), ""));
        Assert.Equal("/cm?cmnd=Timers", TasmotaApi.Target(TasmotaApi.TimersCommand, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => TasmotaApi.TimerOff(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TasmotaApi.TimerOff(17));
    }

    [Fact]
    public void Should_ReadTheTimers_AsCmndTimersAndPrepShowTimerWriteThem()
    {
        // CmndTimers then PrepShowTimer with USE_SUNRISE, on a device with outputs: timer 1 as the docs' first example
        // (Days written as digits, Sunday first), timer 2 the docs' sunset example, timer 3 an output past the relays.
        var answer = Timers("ON", (1, "{\"Enable\":1,\"Mode\":0,\"Time\":\"02:23\",\"Window\":0,\"Days\":\"0011001\",\"Repeat\":1,\"Output\":1,\"Action\":1}"),
            (2, "{\"Enable\":1,\"Mode\":2,\"Time\":\"-02:23\",\"Window\":0,\"Days\":\"1111111\",\"Repeat\":1,\"Output\":2,\"Action\":3}"),
            (3, "{\"Enable\":1,\"Mode\":0,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"1100110\",\"Repeat\":0,\"Output\":9,\"Action\":2}"));
        var timers = TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(answer));

        Assert.True(timers.Enabled);
        Assert.Equal(TasmotaApi.MaxTimers, timers.Timers.Count);
        Assert.Equal(new TasmotaTimer(1, true, 1, 1), timers.Timers[0]);
        Assert.Equal(new TasmotaTimer(2, true, 2, 3), timers.Timers[1]);
        Assert.Equal(new TasmotaTimer(4, false, 1, 0), timers.Timers[3]);

        // ExecuteCommandPower runs an output the device hasn't as relay 1.
        Assert.Equal(1, timers.Timers[2].Relay(relayCount: 2));
        Assert.Equal(ChannelMask.Of([1, 2]), timers.Relays(relayCount: 2));
        Assert.Equal([1, 3], timers.Switching(1, relayCount: 2).Select(t => t.Number));

        // With the switch for all timers off none runs (TimerEverySecond).
        var off = TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(answer.Replace("\"Timers\":\"ON\"", "\"Timers\":\"OFF\"", StringComparison.Ordinal)));
        Assert.Equal(ChannelMask.None, off.Relays(2));
        Assert.Empty(off.Switching(1, 2));

        // A firmware without timers doesn't know the command (CommandHandler).
        Assert.Same(TasmotaTimers.None, TasmotaJson.ReadTimers("{\"Command\":\"Unknown\",\"Input\":\"TIMERS\"}"u8));
    }

    [Theory]
    [InlineData("{\"Timers\":\"AN\"}")]
    [InlineData("{\"Command\":\"Error\",\"Input\":\"TIMERS\"}")]
    [InlineData("{\"POWER1\":\"ON\"}")]
    public void Should_RefuseTimersItCantRead(string body)
    {
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(body)));
    }

    [Theory]
    [InlineData("\"Output\":0")]
    [InlineData("\"Output\":17")]
    [InlineData("\"Output\":\"1\"")]
    [InlineData("\"Enable\":2")]
    [InlineData("\"Action\":4")]
    public void Should_RefuseATimer_WithAValueTheFirmwareNeverWrites(string replacement)
    {
        var name = replacement[..replacement.IndexOf(':', StringComparison.Ordinal)];
        var good = "{\"Enable\":1,\"Mode\":0,\"Time\":\"02:23\",\"Window\":0,\"Days\":\"0011001\",\"Repeat\":1,\"Output\":1,\"Action\":1}";
        var start = good.IndexOf(name, StringComparison.Ordinal);
        var end = good.IndexOfAny([',', '}'], start);
        var bad = good[..start] + replacement + good[end..];

        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(Timers("ON", (1, bad)))));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadTimer(Encoding.UTF8.GetBytes($"{{\"Timer1\":{bad}}}"), 1));

        // A timer left out can't be read either.
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadTimers(Encoding.UTF8.GetBytes(Timers("ON").Replace(",\"Timer16\":", ",\"TimerX\":", StringComparison.Ordinal))));
    }

    [Fact]
    public void Should_ReadTheTimerKept_AsCmndTimerAnswers()
    {
        // CmndTimer: "{" PrepShowTimer "}" for the timer asked.
        var kept = "{\"Timer3\":{\"Enable\":0,\"Mode\":0,\"Time\":\"16:23\",\"Window\":15,\"Days\":\"1100110\",\"Repeat\":0,\"Output\":2,\"Action\":2}}"u8;
        Assert.Equal(new TasmotaTimer(3, false, 2, 2), TasmotaJson.ReadTimer(kept, 3));
        Assert.Null(TasmotaJson.ReadTimer(kept, 4));
        Assert.Null(TasmotaJson.ReadTimer("{\"Timer3\":\"Invalid JSON\"}"u8, 3));
        Assert.Null(TasmotaJson.ReadTimer("{\"Command\":\"Error\",\"Input\":\"TIMER17\"}"u8, 3));
    }

    [Fact]
    public void Should_WriteTheRuleInterlockAndPulseTimeCommands_AsTheDocsShowThem()
    {
        // Rule<x>: "0 = disable Rule<x>"; Interlock: "0 = disable relay interlock"; PulseTime<x>: "0 / OFF = disable use of
        // PulseTime for Relay<x>". Each keeps the rest: the rules, the groups.
        Assert.Equal("/cm?cmnd=Rule3", TasmotaApi.Target(TasmotaApi.RuleSet(3), ""));
        Assert.Equal("/cm?cmnd=Rule3%200", TasmotaApi.Target(TasmotaApi.RuleSetOff(3), ""));
        Assert.Equal("/cm?cmnd=Interlock%200", TasmotaApi.Target(TasmotaApi.InterlockOff, ""));
        Assert.Equal("/cm?cmnd=PulseTime2%200", TasmotaApi.Target(TasmotaApi.PulseTimeOff(2), ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => TasmotaApi.RuleSet(4));

        // A relay's pulse timer: (device -1) % MAX_PULSETIMERS (ExecuteCommandPower).
        Assert.Equal(2, TasmotaApi.PulseTimer(2, 32));
        Assert.Equal(1, TasmotaApi.PulseTimer(9, 8));
    }

    [Fact]
    public void Should_ReadARuleSet_AsCmndRuleAnswers()
    {
        // CmndRule's Response_P, as the docs' rule writes it; the rules' text isn't read.
        Assert.Equal(
            new TasmotaRuleSet(1, true, 35),
            TasmotaJson.ReadRuleSet("{\"Rule1\":{\"State\":\"ON\",\"Once\":\"OFF\",\"StopOnError\":\"OFF\",\"Length\":35,\"Free\":476,\"Rules\":\"ON Power1#State=1 DO Power2 1 ENDON\"}}"u8, 1));
        Assert.False(TasmotaJson.ReadRuleSet("{\"Rule2\":{\"State\":\"OFF\",\"Once\":\"OFF\",\"StopOnError\":\"OFF\",\"Length\":0,\"Free\":511,\"Rules\":\"\"}}"u8, 2)!.Switches);

        // A firmware without rules (no USE_RULES) doesn't know the command: not a rule set, and it says so.
        var unknown = "{\"Command\":\"Unknown\",\"Input\":\"RULE\"}"u8;
        Assert.Null(TasmotaJson.ReadRuleSet(unknown, 1));
        Assert.True(TasmotaJson.IsUnknownCommand(unknown));
        Assert.False(TasmotaJson.IsUnknownCommand("{\"Command\":\"Error\",\"Input\":\"RULE4\"}"u8));

        // Another StateText, or no length the app can read.
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadRuleSet("{\"Rule1\":{\"State\":\"AN\",\"Length\":3}}"u8, 1));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadRuleSet("{\"Rule1\":{\"State\":\"ON\",\"Length\":-1}}"u8, 1));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadRuleSet("{\"Rule1\":{\"State\":\"ON\"}}"u8, 1));
    }

    [Fact]
    public void Should_ReadTheInterlock_AsCmndInterlockAnswers()
    {
        // The docs' groups, and every relay as one group when none is set.
        var groups = TasmotaJson.ReadInterlock("{\"Interlock\":\"ON\",\"Groups\":\"1,2 3,4\"}"u8)!;
        Assert.True(groups.Enabled);
        Assert.Equal(ChannelMask.Of([1, 2, 3, 4]), groups.Relays(4));
        Assert.Equal(ChannelMask.Of([1, 2]), groups.Relays(3));
        Assert.Equal(ChannelMask.None, TasmotaJson.ReadInterlock("{\"Interlock\":\"OFF\",\"Groups\":\"1,2,3\"}"u8)!.Relays(3));

        // ResponseCmndStateText on a device with one relay: no groups. An answer that isn't one names nothing.
        Assert.Equal(new TasmotaInterlock(false, []), TasmotaJson.ReadInterlock("{\"Interlock\":\"OFF\"}"u8));
        Assert.Null(TasmotaJson.ReadInterlock("{\"Command\":\"Error\",\"Input\":\"INTERLOCK\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadInterlock("{\"Interlock\":\"ON\",\"Groups\":\"1,x\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadInterlock("{\"Interlock\":1}"u8));
    }

    [Fact]
    public void Should_ReadThePulseTimers_AsCmndPulsetimeAnswers()
    {
        // Without an index: MAX_PULSETIMERS settings and as many remaining; 160 is 60 s (docs).
        var set = "0,160," + string.Join(",", Enumerable.Repeat(0, 30));
        var all = $"{{\"PulseTime\":{{\"Set\":[{set}],\"Remaining\":[{string.Join(",", Enumerable.Repeat(0, 32))}]}}}}";
        var times = TasmotaJson.ReadPulseTimes(Encoding.UTF8.GetBytes(all))!;
        Assert.Equal(32, times.Count);
        Assert.Equal([0, 160], times.Take(2));

        // One with an index, as PulseTime<x> 0 answers.
        Assert.Equal(0, TasmotaJson.ReadPulseTime("{\"PulseTime2\":{\"Set\":0,\"Remaining\":0}}"u8, 2));
        Assert.Null(TasmotaJson.ReadPulseTime("{\"Command\":\"Error\",\"Input\":\"PULSETIME33 0\"}"u8, 2));
        Assert.Null(TasmotaJson.ReadPulseTimes("{\"Command\":\"Error\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPulseTimes("{\"PulseTime\":{\"Set\":[65536]}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPulseTimes("{\"PulseTime\":{\"Set\":[]}}"u8));
    }

    [Fact]
    public void Should_WriteTheButtonAndSwitchCommands_AsTheDocsShowThem()
    {
        // Gpio 255: every pin, also the template's (CmndGpio). SetOption73 and SetOption114 without a value show them,
        // with 1 detach every button and every switch (CmndSetoptionBase); SwitchMode0 shows every switch's mode.
        Assert.Equal("/cm?cmnd=Gpio%20255", TasmotaApi.Target(TasmotaApi.GpioCommand, ""));
        Assert.Equal("/cm?cmnd=SetOption73", TasmotaApi.Target(TasmotaApi.SetOption(TasmotaApi.ButtonsDetachedOption), ""));
        Assert.Equal("/cm?cmnd=SetOption114", TasmotaApi.Target(TasmotaApi.SetOption(TasmotaApi.SwitchesDetachedOption), ""));
        Assert.Equal("/cm?cmnd=SetOption73%201", TasmotaApi.Target(TasmotaApi.ButtonsOff, ""));
        Assert.Equal("/cm?cmnd=SetOption114%201", TasmotaApi.Target(TasmotaApi.SwitchesOff, ""));
        Assert.Equal("/cm?cmnd=SwitchMode0", TasmotaApi.Target(TasmotaApi.SwitchModesCommand, ""));
    }

    [Fact]
    public void Should_ReadTheButtonsAndSwitches_AsCmndGpioAnswers()
    {
        // CmndGpio's own example, {"GPIO0":{"None":0},"GPIO1":{"None":0},"GPIO2":{"Relay1":224},…}: no button or switch.
        Assert.Empty(TasmotaJson.ReadGpio("{\"GPIO0\":{\"None\":0},\"GPIO1\":{\"None\":0},\"GPIO2\":{\"Relay1\":224}}"u8)!);

        // An ESP8266: Button1 (32), Button_n2 (KEY1_NP, 65), a translated Button3 (34), ADC Button1 (150 << 5), Switch2
        // (161), Switch_n1 (SWT1_NP, 192); each once. 7680 is another function there, not a button.
        Assert.Equal(
            [
                new TasmotaInput(TasmotaInputKind.Button, 1), new TasmotaInput(TasmotaInputKind.Button, 2), new TasmotaInput(TasmotaInputKind.Button, 3),
                new TasmotaInput(TasmotaInputKind.Switch, 1), new TasmotaInput(TasmotaInputKind.Switch, 2),
            ],
            TasmotaJson.ReadGpio(
                "{\"GPIO0\":{\"Button1\":32},\"GPIO1\":{\"Switch2\":161},\"GPIO2\":{\"Relay1\":224},\"GPIO3\":{\"Button_n2\":65},"u8.ToArray()
                .Concat("\"GPIO4\":{\"Knopf3\":34},\"GPIO5\":{\"Switch_n1\":192},\"GPIO14\":{\"Button1\":32},\"GPIO15\":{\"Other\":7680},\"GPIO17\":{\"ADC Button1\":4800}}"u8.ToArray())
                .ToArray()));

        // An ESP32 names a pin from 18 up: there 7680 is Button_d1 (KEY1_PD), 7744 Switch_d1 (SWT1_PD), 5408 Button_tc1.
        Assert.Equal(
            [new TasmotaInput(TasmotaInputKind.Button, 1), new TasmotaInput(TasmotaInputKind.Button, 2), new TasmotaInput(TasmotaInputKind.Switch, 1)],
            TasmotaJson.ReadGpio("{\"GPIO0\":{\"Button_d1\":7680},\"GPIO4\":{\"Button_tc2\":5409},\"GPIO5\":{\"Switch_d1\":7744},\"GPIO21\":{\"None\":0}}"u8));

        // An answer that names no pin, e.g. a refusal or ResponseCmndChar's "Not supported".
        Assert.Null(TasmotaJson.ReadGpio("{\"Command\":\"Error\",\"Input\":\"GPIO 255\"}"u8));
        Assert.Null(TasmotaJson.ReadGpio("{\"GPIO\":\"Not supported\"}"u8));

        // A pin without exactly one function with a number the app can read, or more pins than a chip has.
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO0\":32}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO0\":{}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO0\":{\"Button1\":32,\"Switch1\":160}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO0\":{\"Button1\":\"32\"}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO0\":{\"Button1\":65536}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio("{\"GPIO65\":{\"None\":0}}"u8));
        var many = "{" + string.Join(",", Enumerable.Range(0, 65).Select(i => $"\"GPIO{i % 10}\":{{\"None\":0}}")) + "}";
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGpio(Encoding.UTF8.GetBytes(many)));
    }

    [Fact]
    public void Should_ReadTheDetachOptionsAndSwitchModes_AsTheFirmwareAnswers()
    {
        // ResponseCmndIdxChar with GetStateText.
        Assert.False(TasmotaJson.ReadOption("{\"SetOption73\":\"OFF\"}"u8, 73));
        Assert.True(TasmotaJson.ReadOption("{\"SetOption114\":\"ON\"}"u8, 114));
        Assert.Null(TasmotaJson.ReadOption("{\"SetOption114\":\"ON\"}"u8, 73));
        Assert.Null(TasmotaJson.ReadOption("{\"Command\":\"Error\",\"Input\":\"SETOPTION73\"}"u8, 73));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadOption("{\"SetOption73\":1}"u8, 73));

        // CmndSwitchMode's own example: one mode for each of MAX_SWITCHES_SET switches.
        Assert.Equal(
            [2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            TasmotaJson.ReadSwitchModes("{\"SwitchMode\":[2,2,2,2,2,2,2,2,2,2,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]}"u8));
        Assert.Null(TasmotaJson.ReadSwitchModes("{\"Command\":\"Error\",\"Input\":\"SWITCHMODE0\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadSwitchModes("{\"SwitchMode\":[]}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadSwitchModes("{\"SwitchMode\":[256]}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadSwitchModes("{\"SwitchMode\":3}"u8));
    }

    // A light is one of the POWER keys (ResponseLightState), so the firmware counts one relay less for the interlock
    // (CmndInterlock): the app never asks a device that counts fewer than two.
    [Fact]
    public void Should_TellALight_AndAskForTheInterlock_OnlyWithTwoRelaysOrMore()
    {
        var plain = TasmotaJson.ReadState(Encoding.UTF8.GetBytes(TwoRelayState));
        Assert.False(plain.Light);
        Assert.True(TasmotaApi.CanAskInterlock(plain));

        var light = TasmotaJson.ReadState(Encoding.UTF8.GetBytes(TwoRelayState.Replace("\"POWER2\":\"OFF\",", "\"POWER2\":\"OFF\",\"Dimmer\":50,\"Fade\":\"OFF\",", StringComparison.Ordinal)));
        Assert.True(light.Light);
        Assert.False(TasmotaApi.CanAskInterlock(light));
        Assert.True(TasmotaJson.ReadState(Encoding.UTF8.GetBytes(TwoRelayState.Replace("\"POWER2\":\"OFF\",", "\"POWER2\":\"OFF\",\"Channel2\":40,", StringComparison.Ordinal))).Light);
        Assert.False(TasmotaApi.CanAskInterlock(new TasmotaPowers(1, 0, Indexed: false)));
    }

    // CmndStatus (Status without a value), CmndFullTopic, CmndGroupTopic (ResponseCmndAll), CmndButtonTopic and
    // CmndSwitchTopic (ResponseCmndChar), as Tasmota v16.0.0 writes them. Status is cut to its start here; the
    // simulator's whole answer is read in its own test.
    [Fact]
    public void Should_ReadTheTopics_AsTheFirmwareAnswers()
    {
        Assert.Equal(
            ("tasmota_5A1B2C", "0", ""),
            TasmotaJson.ReadStatusTopics("{\"Status\":{\"Module\":0,\"DeviceName\":\"Tasmota\",\"FriendlyName\":[\"Tasmota\"],\"Topic\":\"tasmota_5A1B2C\",\"ButtonTopic\":\"0\",\"Power\":\"0\",\"SwitchTopic\":\"\",\"SwitchMode\":[0,0,0,0,0,0,0,0]}}"u8));
        Assert.Equal("%prefix%/%topic%/", TasmotaJson.ReadText("{\"FullTopic\":\"%prefix%/%topic%/\"}"u8, TasmotaApi.FullTopicCommand));
        Assert.Equal(["tasmotas", "", "", ""], TasmotaJson.ReadGroupTopics("{\"GroupTopic1\":\"tasmotas\",\"GroupTopic2\":\"\",\"GroupTopic3\":\"\",\"GroupTopic4\":\"\"}"u8));
        Assert.Equal("", TasmotaJson.ReadText("{\"ButtonTopic\":\"\"}"u8, TasmotaApi.ButtonTopicKey));
        Assert.Equal("", TasmotaJson.ReadText("{\"SwitchTopic\":\"\"}"u8, TasmotaApi.SwitchTopicKey));
        Assert.Equal(true, TasmotaJson.ReadOption("{\"SetOption3\":\"ON\"}"u8, TasmotaApi.MqttOption));

        // Docs, ButtonTopic and SwitchTopic: "0 = disable use of MQTT button topic"; the reads take no value.
        Assert.Equal(["ButtonTopic 0", "SwitchTopic 0", "FullTopic", "GroupTopic", "SetOption3"], [TasmotaApi.ButtonTopicOff, TasmotaApi.SwitchTopicOff, TasmotaApi.FullTopicCommand, TasmotaApi.GroupTopicCommand, TasmotaApi.SetOption(TasmotaApi.MqttOption)]);

        // A command the device didn't carry out names none of them; one that names them in another way can't be read.
        Assert.Null(TasmotaJson.ReadStatusTopics("{\"Command\":\"Error\",\"Input\":\"STATUS\"}"u8));
        Assert.Null(TasmotaJson.ReadText("{\"Command\":\"Unknown\",\"Input\":\"FULLTOPIC\"}"u8, TasmotaApi.FullTopicCommand));
        Assert.Null(TasmotaJson.ReadGroupTopics("{\"Command\":\"Error\",\"Input\":\"GROUPTOPIC\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadStatusTopics("{\"Status\":{\"Topic\":\"t\",\"ButtonTopic\":0,\"SwitchTopic\":\"0\"}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadStatusTopics("{\"Status\":{\"Topic\":\"t\",\"ButtonTopic\":\"0\"}}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadText("{\"FullTopic\":[]}"u8, TasmotaApi.FullTopicCommand));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadGroupTopics("{\"GroupTopic1\":\"tasmotas\",\"GroupTopic2\":2}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadText("[]"u8, TasmotaApi.FullTopicCommand));
    }

    // CmndShutterRelay (no index, no value) and CmndShutterButton (no value), as Tasmota v16.0.0 writes them
    // (xdrv_27_shutter.ino, xdrv_27_esp32_shutter.ino). The button answer is derived from the source, not quoted
    // anywhere: on the README's check list.
    [Fact]
    public void Should_ReadTheShutters_AsTheFirmwareAnswers()
    {
        Assert.Equal([1, 3], TasmotaJson.ReadShutterRelays("{\"ShutterRelay1\":1,\"ShutterRelay2\":3}"u8));
        Assert.Empty(TasmotaJson.ReadShutterRelays("{}"u8));
        Assert.Empty(TasmotaJson.ReadShutterRelays("{\"Command\":\"Unknown\",\"Input\":\"SHUTTERRELAY\"}"u8));

        // The driver counts shutters up to the first start relay 0 (shutters_present).
        Assert.Equal([3], TasmotaJson.ReadShutterRelays("{\"ShutterRelay1\":3,\"ShutterRelay2\":0,\"ShutterRelay3\":1}"u8));

        // The docs' "ShutterButton<x> <button> up 1": 100 50 74 100, then mh and mi set.
        Assert.Equal([new TasmotaShutterButton(1, AllShutters: true)], TasmotaJson.ReadShutterButtons("{\"ShutterButton1\":\"1 100 50 74 100 - - - 1 1\"}"u8, 1));
        Assert.Empty(TasmotaJson.ReadShutterButtons("{\"ShutterButton2\":\"-\"}"u8, 2)!);
        Assert.Equal(
            [new TasmotaShutterButton(1, false), new TasmotaShutterButton(32, false)],
            TasmotaJson.ReadShutterButtons("{\"ShutterButton1\":\"1 0 t - 100 - - - - -|32 ++10 --10 50/20 - 1 - - - -\"}"u8, 1));
        Assert.Null(TasmotaJson.ReadShutterButtons("{\"Command\":\"Error\",\"Input\":\"SHUTTERBUTTON1\"}"u8, 1));

        // Docs: ShutterRelay and ShutterButton<x> without a value only show; the app never sends one.
        Assert.Equal(["ShutterRelay", "ShutterButton1", "ShutterButton16"], [TasmotaApi.ShutterRelayCommand, TasmotaApi.ShutterButton(1), TasmotaApi.ShutterButton(TasmotaApi.MaxShutters)]);

        // Anything else can't be read: the rules are then unknown.
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterRelays("{\"Command\":\"Error\",\"Input\":\"SHUTTERRELAY\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterRelays("{\"ShutterRelay1\":\"1\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterRelays("{\"ShutterRelay1\":33}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterRelays("[]"u8));
        foreach (var text in new[] { "", "1 100 50 74", "33 100 50 74 100 - - - 1 1", "0 100 50 74 100 - - - 1 1", "1 100 50 74 100 - - - 1 2", "1 x 50 74 100 - - - 1 1", "1 100 50 74 100 - - - 1 1|", "1 100 50 74 100 - - - 1 1 -", "1 -10 - - - - - - - -", "1 +10 - - - - - - - -", "1 ++ - - - - - - - -", "1 50/x - - - - - - - -", "1 50/ - - - - - - - -", "1 50/1234 - - - - - - - -", "1 ++1234 - - - - - - - -" })
        {
            Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterButtons(System.Text.Encoding.UTF8.GetBytes($"{{\"ShutterButton1\":\"{text}\"}}"), 1));
        }

        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadShutterButtons(System.Text.Encoding.UTF8.GetBytes($"{{\"ShutterButton1\":\"{string.Join('|', Enumerable.Repeat("1 - - - - - - - - -", 33))}\"}}"), 1));
    }

    // An ESP32's CmndShutterButton (xdrv_27_esp32_shutter.ino, Tasmota v16.0.0) also writes a step as "++n" or, from
    // " -%d" with a negative step, "--n", and a tilt after "/": "t" (toggle), "++n", "--n" or a number.
    [Theory]
    [InlineData("1 --10 ++10 - - - - - - -")]
    [InlineData("1 50/t - - - - - - - -")]
    [InlineData("1 50/++5 - - - - - - - -")]
    [InlineData("1 50/--5 - - - - - - - -")]
    [InlineData("1 t/-90 -/45 ++5/t 101 - - - - -")]
    public void Should_ReadAShuttersButton_AsAnEsp32WritesIt(string text)
    {
        Assert.Equal(
            [new TasmotaShutterButton(1, false)],
            TasmotaJson.ReadShutterButtons(System.Text.Encoding.UTF8.GetBytes($"{{\"ShutterButton1\":\"{text}\"}}"), 1));
    }

    [Fact]
    public void Should_ReadWhatTheDeviceSaid_WhenItRefused()
    {
        // HandleHttpCommand's 401, and CommandHandler's answer to a command it didn't carry out.
        Assert.Equal("Need user=<username>&password=<password>", TasmotaJson.ReadRefusal("{\"WARNING\":\"Need user=<username>&password=<password>\"}"u8));
        Assert.Equal("Error", TasmotaJson.ReadRefusal("{\"Command\":\"Error\",\"Input\":\"POWER5 ON\"}"u8));
        Assert.Null(TasmotaJson.ReadRefusal("{\"POWER1\":\"ON\"}"u8));
        Assert.Null(TasmotaJson.ReadRefusal("not json"u8));
    }

    // An answer to Timers as CmndTimers writes it: the switch, then timers 1 to 16, those not given cleared (Timer<x> 0:
    // every field 0, so output 1), the given ones replacing the first.
    private static string Timers(string state, params (int Number, string Json)[] given)
    {
        var timers = Enumerable.Range(1, TasmotaApi.MaxTimers).Select(n =>
        {
            var json = given.Where(g => g.Number == n).Select(g => g.Json).FirstOrDefault()
                ?? "{\"Enable\":0,\"Mode\":0,\"Time\":\"00:00\",\"Window\":0,\"Days\":\"0000000\",\"Repeat\":0,\"Output\":1,\"Action\":0}";
            return $"\"Timer{n}\":{json}";
        });
        return $"{{\"Timers\":\"{state}\",{string.Join(",", timers)}}}";
    }
}
