using Contactor.Boards;
using Contactor.Boards.Tasmota;

namespace Contactor.Tests.Tasmota;

/// <summary>A Tasmota device's own rules as the app builds them from what it read, and the units behind them.</summary>
public sealed class TasmotaRulesTests
{
    private static readonly TasmotaTimers NoTimers = new(true, [new TasmotaTimer(1, false, 1, 1)]);

    [Fact]
    public void Should_BuildTheOwnRules_FromTheTimersRuleSetsInterlockAndPulseTimers()
    {
        // Timer 2 on relay 3; rule set 2 on with rules (rule set 1 on but empty switches nothing); the interlock on with
        // relays 1 and 2 in a group (4 is the device's fourth relay, not this one's); relay 2's pulse timer set.
        var rules = new TasmotaRules(
            new TasmotaTimers(true, [new TasmotaTimer(2, true, 3, 1)]),
            [new TasmotaRuleSet(1, true, 0), new TasmotaRuleSet(2, true, 35), new TasmotaRuleSet(3, false, 20)],
            new TasmotaInterlock(true, [[1, 2], [4]]),
            [0, 160, 0],
            TasmotaInputs.None);

        var own = rules.ToOwnRules(relayCount: 3, powerOnState: TasmotaApi.PowerOnSaved)!;

        Assert.Equal(
            [
                new OwnRule(1, OwnRuleKind.Rule), new OwnRule(1, OwnRuleKind.Interlock),
                new OwnRule(2, OwnRuleKind.Rule), new OwnRule(2, OwnRuleKind.Interlock), new OwnRule(2, OwnRuleKind.AutoOff),
                new OwnRule(3, OwnRuleKind.Timer), new OwnRule(3, OwnRuleKind.Rule),
            ],
            own.ToList());
        Assert.Equal(
            ["Timer2 {\"Enable\":0}", "Rule2 0", "Interlock 0", "PulseTime2 0"],
            rules.Units(3, OwnRuleKind.AutoOff).Select(u => u.Command));

        // A rule set and the interlock are behind several relays' rules: turning one off takes the others with it.
        Assert.Equal([new OwnRule(2, OwnRuleKind.Rule), new OwnRule(3, OwnRuleKind.Rule)], own.GoesWith(new OwnRule(1, OwnRuleKind.Rule)));
        Assert.Equal([new OwnRule(1, OwnRuleKind.Interlock)], own.GoesWith(new OwnRule(2, OwnRuleKind.Interlock)));
        Assert.Empty(own.GoesWith(new OwnRule(2, OwnRuleKind.AutoOff)));
    }

    // With PowerOnState 5 a pulse timer turns its relay on again (ExecuteCommandPower, SRC_PULSETIMER): an auto-on. While
    // PowerOnState is unknown, which it is can't be told: the rules are unknown, unless no pulse timer is set.
    [Fact]
    public void Should_TellAPulseTimer_ByPowerOnState()
    {
        var pulse = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 5], TasmotaInputs.None);

        Assert.Equal([new OwnRule(2, OwnRuleKind.AutoOn)], pulse.ToOwnRules(2, TasmotaApi.PowerOnPulseTimeOn)!.ToList());
        Assert.Equal([new OwnRule(2, OwnRuleKind.AutoOff)], pulse.ToOwnRules(2, TasmotaApi.PowerOnOff)!.ToList());
        Assert.Null(pulse.ToOwnRules(2, powerOnState: null));
        Assert.Equal(OwnRules.Empty, new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0], TasmotaInputs.None).ToOwnRules(2, powerOnState: null));
    }
    // Every button goes with every other and every switch with every other: Tasmota detaches them all at once
    // (SetOption73, SetOption114), so each is one unit over all the relays they switch, as a Shelly schedule that switches
    // several relays. Button 1 also switches relays 2 to 5 at 2 to 5 presses; a switch past the last relay switches
    // relay 1; SwitchMode 15 switches nothing.
    [Fact]
    public void Should_MakeAllButtonsOneUnit_AndAllSwitchesAnother()
    {
        var inputs = new TasmotaInputs([1], false, [1, 2, 4], false, [1, 3, 15, 0]);
        var rules = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], inputs);

        var own = rules.ToOwnRules(relayCount: 3, powerOnState: TasmotaApi.PowerOnSaved)!;

        Assert.Equal(
            [
                new OwnRule(1, OwnRuleKind.InputToggle), new OwnRule(1, OwnRuleKind.InputEdge),
                new OwnRule(2, OwnRuleKind.InputToggle), new OwnRule(3, OwnRuleKind.InputToggle),
            ],
            own.ToList());
        var units = rules.Units(3, OwnRuleKind.AutoOff);
        Assert.Equal([TasmotaApi.ButtonsOff, TasmotaApi.SwitchesOff], units.Select(u => u.Command));
        Assert.Equal([1, 2, 3], units[0].Rules.Select(r => r.Relay));

        // Relay 3's button rule takes the other buttons' with it, but not relay 2's toggle, which a switch also makes;
        // relay 2's toggle is behind both, so both go and every rule with them.
        Assert.Equal([new OwnRule(1, OwnRuleKind.InputToggle)], own.GoesWith(new OwnRule(3, OwnRuleKind.InputToggle)));
        Assert.Equal(
            [new OwnRule(1, OwnRuleKind.InputToggle), new OwnRule(1, OwnRuleKind.InputEdge), new OwnRule(3, OwnRuleKind.InputToggle)],
            own.GoesWith(new OwnRule(2, OwnRuleKind.InputToggle)));

        // Detached (SetOption73 1, SetOption114 1): no rule, nothing to send.
        var detached = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], inputs with { ButtonsDetached = true, SwitchesDetached = true, SwitchModes = [] });
        Assert.Equal(OwnRules.Empty, detached.ToOwnRules(3, TasmotaApi.PowerOnSaved));
        Assert.Empty(detached.Units(3, OwnRuleKind.AutoOff));
    }

    // A button or switch topic that reaches the device is one unit more, cleared with ButtonTopic 0 or SwitchTopic 0
    // (SendKey). Detached, a button's press turns its own relay on (relay 1 past the last relay); not detached, it goes
    // through the topic in place of the device, so its rule is behind both units. A switch switches the relay with its
    // own number by its SwitchMode, none past the last relay. Each rule says where it comes from.
    [Fact]
    public void Should_MakeEachTopicThatReachesTheDevice_OneUnitMore()
    {
        var reaches = new TasmotaTopics("tasmota_5A1B2C", "tasmota_5A1B2C", "tasmota_5A1B2C", true, "%prefix%/%topic%/", ["tasmotas", "", "", ""]);
        var detached = new TasmotaInputs([2, 4], true, [1, 4], true, [3, 0, 0, 1], reaches);
        var rules = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], detached);

        var own = rules.ToOwnRules(relayCount: 3, powerOnState: TasmotaApi.PowerOnSaved)!;

        Assert.Equal([new OwnRule(1, OwnRuleKind.InputToggle), new OwnRule(2, OwnRuleKind.InputToggle)], own.ToList());
        Assert.Equal([TasmotaApi.ButtonTopicOff, TasmotaApi.SwitchTopicOff], rules.Units(3, OwnRuleKind.AutoOff).Select(u => u.Command));
        Assert.Equal(
            [new OwnRuleSource(OwnRuleSourceKind.Button, 4, true), new OwnRuleSource(OwnRuleSourceKind.Switch, 1, true)],
            own.SourcesOf(new OwnRule(1, OwnRuleKind.InputToggle)));
        Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Button, 2, true)], own.SourcesOf(new OwnRule(2, OwnRuleKind.InputToggle)));

        // Not detached: button 2's relays (its own, and the next at a double press) are behind the buttons and the button
        // topic, so "Turn off" sends both.
        var attached = new TasmotaInputs([2], false, [], false, [], reaches);
        var both = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], attached);
        var bothOwn = both.ToOwnRules(3, TasmotaApi.PowerOnSaved)!;
        Assert.Equal([TasmotaApi.ButtonsOff, TasmotaApi.ButtonTopicOff], both.Units(3, OwnRuleKind.AutoOff).Select(u => u.Command));
        Assert.Equal([new OwnRule(2, OwnRuleKind.InputToggle), new OwnRule(3, OwnRuleKind.InputToggle)], bothOwn.ToList());
        Assert.Equal(
            [new OwnRuleSource(OwnRuleSourceKind.Button, 2, false), new OwnRuleSource(OwnRuleSourceKind.Button, 2, true)],
            bothOwn.SourcesOf(new OwnRule(2, OwnRuleKind.InputToggle)));

        // A topic that doesn't reach the device makes no rule: the buttons and switches stay detached.
        var elsewhere = detached with { Topics = reaches with { ButtonTopic = "livingroom", SwitchTopic = "0" } };
        Assert.Equal(OwnRules.Empty, new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], elsewhere).ToOwnRules(3, TasmotaApi.PowerOnSaved));

        // A group topic with a % that the app can't expand doesn't make another device's topic count.
        var grouped = detached with { Topics = reaches with { ButtonTopic = "kitchen_light", SwitchTopic = "0", GroupTopics = ["tasmotas", "grp_%06X", "", ""] } };
        Assert.Equal(OwnRules.Empty, new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], grouped).ToOwnRules(3, TasmotaApi.PowerOnSaved));
    }

    // A shutter's buttons on the pins (issue #674) make a Shutter rule on its two relays, those within the relay count,
    // with the shutter as the source: in no unit, among the rules the app can't turn off that stay. A button with mi set
    // moves every shutter. A shutter's button doesn't toggle its own relay, so the buttons' unit leaves it out.
    [Fact]
    public void Should_MakeAShuttersButtons_ARuleThatStays()
    {
        var shutters = new TasmotaShutters([
            new TasmotaShutter(1, 3, [new TasmotaShutterButton(1, AllShutters: false)]),
            new TasmotaShutter(2, 1, [new TasmotaShutterButton(4, AllShutters: false)]),
        ]);
        var inputs = new TasmotaInputs([1, 2], false, [], false, []) { Shutters = shutters };
        var rules = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0, 0], inputs);

        var own = rules.ToOwnRules(relayCount: 4, powerOnState: TasmotaApi.PowerOnSaved)!;

        // Button 4 isn't on a pin: shutter 2 makes no rule. Button 2 toggles relay 2 (and relay 3 at a double press).
        OwnRule[] expected = [new(3, OwnRuleKind.Shutter), new(4, OwnRuleKind.Shutter)];
        Assert.Equal(
            [new OwnRule(2, OwnRuleKind.InputToggle), new OwnRule(3, OwnRuleKind.InputToggle), new OwnRule(3, OwnRuleKind.Shutter), new OwnRule(4, OwnRuleKind.Shutter)],
            own.ToList());
        Assert.Equal(expected, own.Stays);
        Assert.Equal(expected, own.CantTurnOff);
        Assert.All(expected, e => Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Shutter, 1, false)], own.SourcesOf(e)));
        Assert.Equal([TasmotaApi.ButtonsOff], rules.Units(4, OwnRuleKind.AutoOff).Select(u => u.Command));
        Assert.DoesNotContain(rules.Units(4, OwnRuleKind.AutoOff).SelectMany(u => u.Rules), r => r.Kind == OwnRuleKind.Shutter);

        // With mi set, button 1 moves shutter 2 too: relays 1 and 2 as well. With 3 relays, shutter 1 has only relay 3.
        var every = inputs with { Shutters = new TasmotaShutters([shutters.Shutters[0] with { Buttons = [new TasmotaShutterButton(1, AllShutters: true)] }, shutters.Shutters[1]]) };
        var everyOwn = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0], every).ToOwnRules(3, TasmotaApi.PowerOnSaved)!;
        Assert.Equal([1, 2, 3], everyOwn.Stays.Select(r => r.Relay));
        Assert.Equal([new OwnRuleSource(OwnRuleSourceKind.Shutter, 1, false)], everyOwn.SourcesOf(new OwnRule(1, OwnRuleKind.Shutter)));

        // Only shutter buttons on the pins: rules that stay, no unit at all.
        var only = new TasmotaInputs([1], false, [], false, []) { Shutters = shutters };
        var onlyRules = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0, 0, 0], only);
        Assert.Empty(onlyRules.Units(4, OwnRuleKind.AutoOff));
        Assert.Equal([3, 4], onlyRules.ToOwnRules(4, TasmotaApi.PowerOnSaved)!.Stays.Select(r => r.Relay));
    }

    // A topic reaches the device only while MQTT is on and the topic is set (SendKey), and then only when the device
    // listens on it (MqttConnected): its own topic, a group topic or its fallback topic while FullTopic holds %topic%,
    // any topic while it doesn't. A button or switch topic the firmware expands counts, as the app can't expand it; a
    // group topic with a % doesn't make every topic count.
    [Theory]
    [InlineData("tasmota_5A1B2C", true, "%prefix%/%topic%/", "tasmotas", true)]
    [InlineData("tasmotas", true, "%prefix%/%topic%/", "tasmotas", true)]
    [InlineData("DVES_5A1B2C_fb", true, "%prefix%/%topic%/", "tasmotas", true)]
    [InlineData("livingroom", true, "%prefix%/%topic%/", "tasmotas", false)]
    [InlineData("Tasmota_5A1B2C", true, "%prefix%/%topic%/", "tasmotas", false)]
    [InlineData("livingroom", true, "tasmota/%prefix%/", "tasmotas", true)]
    [InlineData("livingroom", true, "%prefix%/%topic%/", "group_%06X", false)]
    [InlineData("group_%06X", true, "%prefix%/%topic%/", "group_%06X", true)]
    [InlineData("hall_%06X", true, "%prefix%/%topic%/", "", true)]
    [InlineData("tasmota_5A1B2C", false, "%prefix%/%topic%/", "tasmotas", false)]
    [InlineData("0", true, "tasmota/%prefix%/", "tasmotas", false)]
    [InlineData("", true, "tasmota/%prefix%/", "tasmotas", false)]
    public void Should_TellWhetherATopic_ReachesTheDevice(string topic, bool mqtt, string fullTopic, string groupTopic, bool reaches)
    {
        var topics = new TasmotaTopics("tasmota_5A1B2C", topic, "0", mqtt, fullTopic, [groupTopic, "", "", ""]);

        Assert.Equal(reaches, topics.Reaches(topic));
        Assert.Equal(reaches, topics.ButtonTopicReaches);
        Assert.False(topics.SwitchTopicReaches);
        Assert.False(topics with { Mqtt = null } is { ButtonTopicReaches: true });
    }

    // SwitchMode 0 to 16 (SwitchHandler; docs, Buttons and Switches): each change switches the relay (0 to 2, 7 to 10),
    // a press does (3 to 6, 11 to 14), or nothing does (15, 16). Any other mode the firmware doesn't have.
    [Theory]
    [InlineData(0, OwnRuleKind.InputEdge)]
    [InlineData(1, OwnRuleKind.InputEdge)]
    [InlineData(2, OwnRuleKind.InputEdge)]
    [InlineData(3, OwnRuleKind.InputToggle)]
    [InlineData(4, OwnRuleKind.InputToggle)]
    [InlineData(5, OwnRuleKind.InputToggle)]
    [InlineData(6, OwnRuleKind.InputToggle)]
    [InlineData(7, OwnRuleKind.InputEdge)]
    [InlineData(8, OwnRuleKind.InputEdge)]
    [InlineData(9, OwnRuleKind.InputEdge)]
    [InlineData(10, OwnRuleKind.InputEdge)]
    [InlineData(11, OwnRuleKind.InputToggle)]
    [InlineData(12, OwnRuleKind.InputToggle)]
    [InlineData(13, OwnRuleKind.InputToggle)]
    [InlineData(14, OwnRuleKind.InputToggle)]
    [InlineData(15, null)]
    [InlineData(16, null)]
    public void Should_TellASwitchsRule_ByItsSwitchMode(int mode, OwnRuleKind? kind)
    {
        Assert.True(TasmotaApi.TrySwitchModeRule(mode, out var found));
        Assert.Equal(kind, found);
        Assert.False(TasmotaApi.TrySwitchModeRule(TasmotaApi.MaxSwitchMode + 1, out _));
    }
}
