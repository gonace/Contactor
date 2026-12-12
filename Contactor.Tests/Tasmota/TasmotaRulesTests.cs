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
