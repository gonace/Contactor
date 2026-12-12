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
            [0, 160, 0]);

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
        var pulse = new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 5]);

        Assert.Equal([new OwnRule(2, OwnRuleKind.AutoOn)], pulse.ToOwnRules(2, TasmotaApi.PowerOnPulseTimeOn)!.ToList());
        Assert.Equal([new OwnRule(2, OwnRuleKind.AutoOff)], pulse.ToOwnRules(2, TasmotaApi.PowerOnOff)!.ToList());
        Assert.Null(pulse.ToOwnRules(2, powerOnState: null));
        Assert.Equal(OwnRules.Empty, new TasmotaRules(NoTimers, [], TasmotaInterlock.None, [0, 0]).ToOwnRules(2, powerOnState: null));
    }
}
