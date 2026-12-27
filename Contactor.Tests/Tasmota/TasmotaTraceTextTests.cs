using Contactor.Boards.Tasmota;

namespace Contactor.Tests.Tasmota;

/// <summary>The Tasmota device's requests and answers in plain words, the password never shown.</summary>
public sealed class TasmotaTraceTextTests
{
    [Fact]
    public void Should_ShowTheCommand_WithoutTheLogin()
    {
        var target = TasmotaApi.Target(TasmotaApi.Power(2, on: true), "s3cret&x");

        Assert.Equal("GET /cm?user=…&password=…&cmnd=Power2%20On", TasmotaTraceText.RequestBytes(target));
        Assert.Equal("GET /cm?cmnd=State", TasmotaTraceText.RequestBytes(TasmotaApi.Target(TasmotaApi.State, "")));

        // A name the device would read as the password, written another way, is hidden too.
        Assert.Equal("/cm?%70assword=…&USER=…&cmnd=State", TasmotaTraceText.Redact("/cm?%70assword=s3cret&USER=admin&cmnd=State"));
    }

    [Fact]
    public void Should_NameEachCommand_InPlainWords()
    {
        Assert.Equal("Ask for status", TasmotaTraceText.Request(TasmotaApi.State));
        Assert.Equal("Turn on relay 3", TasmotaTraceText.Request(TasmotaApi.Power(3, on: true)));
        Assert.Equal("Turn off relay 1", TasmotaTraceText.Request(TasmotaApi.Power(1, on: false)));
        Assert.Equal("Ask what the relays do after a power cut", TasmotaTraceText.Request(TasmotaApi.PowerOnStateCommand));
        Assert.Equal("Set after a power cut: every relay as before", TasmotaTraceText.Request("PowerOnState 3"));
        Assert.Equal("Every relay after a power cut: on, with no control (PowerOnState 4)", TasmotaTraceText.PowerOnRead(4));
        Assert.Equal("Ask for the timers", TasmotaTraceText.Request(TasmotaApi.TimersCommand));
        Assert.Equal("Turn off timer 12", TasmotaTraceText.Request(TasmotaApi.TimerOff(12)));
        Assert.Equal("Send Timer12 0", TasmotaTraceText.Request("Timer12 0"));
        Assert.Equal("Timers: timer 1 switches relay 2, timer 4 relay 1", TasmotaTraceText.TimersRead(new TasmotaTimers(true, [new(1, true, 2, 1), new(2, false, 1, 1), new(4, true, 7, 2)]), relayCount: 2));
        Assert.Equal("Timers: all off (Timers 0)", TasmotaTraceText.TimersRead(new TasmotaTimers(false, [new(1, true, 2, 1)]), 2));
        Assert.Equal("Timers: none in this firmware", TasmotaTraceText.TimersRead(TasmotaTimers.None, 2));
        Assert.Equal("Timers: unknown", TasmotaTraceText.TimersRead(null, 2));

        // Rule sets, the interlock and the pulse timers: never a rule's text.
        Assert.Equal("Ask for rule set 2", TasmotaTraceText.Request(TasmotaApi.RuleSet(2)));
        Assert.Equal("Turn off rule set 2", TasmotaTraceText.Request(TasmotaApi.RuleSetOff(2)));
        Assert.Equal("Send Rule2 ON x DO y ENDON", TasmotaTraceText.Request("Rule2 ON x DO y ENDON"));
        Assert.Equal("Rule set 3: on, 42 characters", TasmotaTraceText.RuleSetRead(3, new TasmotaRuleSet(3, true, 42)));
        Assert.Equal("Rule set 1: on, empty", TasmotaTraceText.RuleSetRead(1, new TasmotaRuleSet(1, true, 0)));
        Assert.Equal("Ask for the interlock", TasmotaTraceText.Request(TasmotaApi.InterlockCommand));
        Assert.Equal("Turn off the interlock", TasmotaTraceText.Request(TasmotaApi.InterlockOff));
        Assert.Equal("Interlock: on, groups 1,2 3,4", TasmotaTraceText.InterlockRead(new TasmotaInterlock(true, [[1, 2], [3, 4]])));
        Assert.Equal("Interlock: not asked, fewer than two relays", TasmotaTraceText.InterlockRead(TasmotaInterlock.None));
        Assert.Equal("Ask for the pulse timers", TasmotaTraceText.Request(TasmotaApi.PulseTimeCommand));
        Assert.Equal("Turn off pulse timer 3", TasmotaTraceText.Request(TasmotaApi.PulseTimeOff(3)));
        Assert.Equal("Pulse timers: relay 1 1.5 s, relay 3 60 s", TasmotaTraceText.PulseTimesRead([15, 0, 160, 999], relayCount: 3));
        Assert.Equal("Pulse timers: none set", TasmotaTraceText.PulseTimesRead([0, 0, 0, 7], relayCount: 3));

        // The buttons and switches: SetOption73 0 and any other SetOption are sent as they are.
        Assert.Equal("Ask which pins are buttons and switches", TasmotaTraceText.Request(TasmotaApi.GpioCommand));
        Assert.Equal("Ask whether the buttons are detached", TasmotaTraceText.Request("SetOption73"));
        Assert.Equal("Detach every button", TasmotaTraceText.Request(TasmotaApi.ButtonsOff));
        Assert.Equal("Ask whether the switches are detached", TasmotaTraceText.Request("SetOption114"));
        Assert.Equal("Detach every switch", TasmotaTraceText.Request(TasmotaApi.SwitchesOff));
        Assert.Equal("Ask for the switch modes", TasmotaTraceText.Request(TasmotaApi.SwitchModesCommand));
        Assert.Equal("Ask for the device's topics", TasmotaTraceText.Request(TasmotaApi.StatusCommand));
        Assert.Equal("Ask whether MQTT is on", TasmotaTraceText.Request(TasmotaApi.SetOption(TasmotaApi.MqttOption)));
        Assert.Equal("Ask for the full topic", TasmotaTraceText.Request(TasmotaApi.FullTopicCommand));
        Assert.Equal("Ask for the group topics", TasmotaTraceText.Request(TasmotaApi.GroupTopicCommand));
        Assert.Equal("Clear the button topic", TasmotaTraceText.Request(TasmotaApi.ButtonTopicOff));
        Assert.Equal("Clear the switch topic", TasmotaTraceText.Request(TasmotaApi.SwitchTopicOff));
        Assert.Equal("Send SetOption73 0", TasmotaTraceText.Request("SetOption73 0"));
        Assert.Equal("Ask for the shutters' relays", TasmotaTraceText.Request(TasmotaApi.ShutterRelayCommand));
        Assert.Equal("Ask for shutter 16's buttons", TasmotaTraceText.Request(TasmotaApi.ShutterButton(16)));
        Assert.Equal("Send ShutterButton1 0", TasmotaTraceText.Request("ShutterButton1 0"));
        Assert.Equal("Send ShutterButton17", TasmotaTraceText.Request("ShutterButton17"));
        Assert.Equal("Shutters: none", TasmotaTraceText.ShuttersRead(TasmotaShutters.None));
        Assert.Equal(
            "Shutters: 1 on relays 1 and 2 with buttons 1 and 2 (every shutter), 2 on relays 3 and 4 without buttons",
            TasmotaTraceText.ShuttersRead(new TasmotaShutters([new TasmotaShutter(1, 1, [new TasmotaShutterButton(1, false), new TasmotaShutterButton(2, true)]), new TasmotaShutter(2, 3, [])])));
        Assert.Equal("Buttons and switches: button 1 and 2, switch 3", TasmotaTraceText.InputsRead([new(TasmotaInputKind.Button, 1), new(TasmotaInputKind.Button, 2), new(TasmotaInputKind.Switch, 3)]));
        Assert.Equal("Buttons and switches: none on the pins", TasmotaTraceText.InputsRead([]));
        Assert.Equal("Switch modes: switch 1 SwitchMode 15, switch 3 not named", TasmotaTraceText.SwitchModesRead([15, 0], [1, 3]));
    }

    [Fact]
    public void Should_ShowOnlyTheAnswersItReads_CutAndPrintable()
    {
        // HandleNotFound's page repeats every argument, the password too: never shown.
        Assert.Equal("404", TasmotaTraceText.Answer(404, "File Not Found\n\nURI: /x\nMethod: GET\nArguments: 1\n password: s3cret\n"));

        var text = TasmotaTraceText.Answer(200, "{\"a\":\"\u0001\"}" + new string('x', 500));
        Assert.StartsWith("200 {\"a\":\"·\"}", text, StringComparison.Ordinal);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
        Assert.True(text.Length < 300);
    }
}
