namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device's own rules as the app read them: its timers (<c>Timers</c>), its rule sets (<c>Rule1</c> to
/// <c>Rule3</c>), its <c>Interlock</c>, its pulse timers (<c>PulseTime</c>) and its buttons and switches. Each thing on
/// the device that switches relays by itself is a unit (<see cref="Units"/>) with the one command that turns it off.
/// </summary>
/// <param name="Timers">The timers; <see cref="TasmotaTimers.None"/> for a firmware without them.</param>
/// <param name="RuleSets">The rule sets, by number; none for a firmware without rules.</param>
/// <param name="Interlock">The interlock; <see cref="TasmotaInterlock.None"/> on a device the app doesn't ask.</param>
/// <param name="PulseTimes">Every pulse timer's <c>Set</c>, by number: 0 for none.</param>
/// <param name="Inputs">The buttons and switches on its pins; <see cref="TasmotaInputs.None"/> for none.</param>
public sealed record TasmotaRules(TasmotaTimers Timers, IReadOnlyList<TasmotaRuleSet> RuleSets, TasmotaInterlock Interlock, IReadOnlyList<int> PulseTimes, TasmotaInputs Inputs)
{
    /// <summary>
    /// The units on a device with <paramref name="relayCount"/> relays, each with the rules it makes and the command that
    /// turns it off, in this order: each armed timer while the switch for all timers is on (a <see cref="OwnRuleKind.Timer"/>
    /// rule on its relay); each rule set that is on and has rules (a <see cref="OwnRuleKind.Rule"/> rule on every relay:
    /// the app can't tell which its rules switch); the interlock while it is on (an <see cref="OwnRuleKind.Interlock"/>
    /// rule on each relay in a group); each pulse timer that is set (a rule of <paramref name="pulseKind"/> on each
    /// relay that uses it); every button at once while they aren't detached (<see cref="TasmotaInputs.ButtonRules"/>),
    /// the button topic while it reaches the device (<see cref="TasmotaInputs.ButtonTopicRules"/>), every switch at once
    /// while they aren't detached (<see cref="TasmotaInputs.SwitchRules"/>) and the switch topic while it reaches the
    /// device (<see cref="TasmotaInputs.SwitchTopicRules"/>): the device detaches only all buttons or all switches
    /// together, and has one button topic and one switch topic, so each is one unit over every relay they switch. With
    /// the buttons not detached and their topic reaching the device, a button's rule is in both units: "Turn off" sends
    /// <c>SetOption73 1</c> and <c>ButtonTopic 0</c>.
    /// </summary>
    public IReadOnlyList<TasmotaRuleUnit> Units(int relayCount, OwnRuleKind pulseKind)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(relayCount, 1);
        List<TasmotaRuleUnit> units = [];
        if (Timers.Enabled)
        {
            units.AddRange(Timers.Timers.Where(t => t.Enabled).Select(t =>
                new TasmotaRuleUnit(TasmotaRuleUnitKind.Timer, t.Number, TasmotaApi.TimerOff(t.Number), [new OwnRule(t.Relay(relayCount), OwnRuleKind.Timer)])));
        }

        List<OwnRule> everyRelay = [.. Enumerable.Range(1, relayCount).Select(r => new OwnRule(r, OwnRuleKind.Rule))];
        units.AddRange(RuleSets.Where(s => s.Switches).Select(s =>
            new TasmotaRuleUnit(TasmotaRuleUnitKind.RuleSet, s.Number, TasmotaApi.RuleSetOff(s.Number), everyRelay)));

        var interlocked = Interlock.Relays(relayCount);
        if (!interlocked.IsEmpty)
        {
            units.Add(new TasmotaRuleUnit(TasmotaRuleUnitKind.Interlock, 0, TasmotaApi.InterlockOff, [.. interlocked.Channels.Select(r => new OwnRule(r, OwnRuleKind.Interlock))]));
        }

        if (PulseTimes.Count > 0)
        {
            units.AddRange(Enumerable.Range(1, relayCount)
                .GroupBy(r => TasmotaApi.PulseTimer(r, PulseTimes.Count))
                .Where(g => PulseTimes[g.Key - 1] > 0)
                .Select(g => new TasmotaRuleUnit(TasmotaRuleUnitKind.PulseTime, g.Key, TasmotaApi.PulseTimeOff(g.Key), [.. g.Select(r => new OwnRule(r, pulseKind))])));
        }

        AddInputUnit(units, TasmotaRuleUnitKind.Buttons, TasmotaApi.ButtonsOff, Inputs.ButtonRules(relayCount));
        AddInputUnit(units, TasmotaRuleUnitKind.ButtonTopic, TasmotaApi.ButtonTopicOff, Inputs.ButtonTopicRules(relayCount));
        AddInputUnit(units, TasmotaRuleUnitKind.Switches, TasmotaApi.SwitchesOff, Inputs.SwitchRules(relayCount));
        AddInputUnit(units, TasmotaRuleUnitKind.SwitchTopic, TasmotaApi.SwitchTopicOff, Inputs.SwitchTopicRules(relayCount));
        return units;
    }

    /// <summary>
    /// The own rules on a device with <paramref name="relayCount"/> relays whose <c>PowerOnState</c> is
    /// <paramref name="powerOnState"/>: every rule of <see cref="Units"/>, each once, by relay and then kind, with the
    /// units behind them. A pulse timer turns its relays off some time after they go on, or with <c>PowerOnState</c> 5
    /// on some time after they go off (<c>ExecuteCommandPower</c>, <c>SRC_PULSETIMER</c>): an
    /// <see cref="OwnRuleKind.AutoOff"/> or <see cref="OwnRuleKind.AutoOn"/> rule. A shutter's buttons make a
    /// <see cref="OwnRuleKind.Shutter"/> rule in no unit, among the rules the app can't turn off that stay
    /// (<see cref="OwnRules.Stays"/>). Null when a pulse timer is set and
    /// <c>PowerOnState</c> is unknown: which of the two it is can't be told.
    /// </summary>
    public OwnRules? ToOwnRules(int relayCount, int? powerOnState)
    {
        if (PulseKind(powerOnState) is not { } pulseKind)
        {
            if (PulseTimes.Any(p => p > 0))
            {
                return null;
            }

            pulseKind = OwnRuleKind.AutoOff;
        }

        var units = Units(relayCount, pulseKind);
        var shutters = Inputs.ShutterRules(relayCount);
        if (units.Count == 0 && shutters.Count == 0)
        {
            return Contactor.Boards.OwnRules.Empty;
        }

        // A shutter's buttons are in no unit: no command turns them off (the README), so they stay.
        List<OwnRule> rules = [.. units.SelectMany(u => u.Rules).Concat(shutters.Select(s => s.Rule)).Distinct().OrderBy(r => r.Relay).ThenBy(r => r.Kind)];
        var sources = units.SelectMany(u => u.Sources).Concat(shutters)
            .OrderBy(s => s.Rule.Relay).ThenBy(s => s.Rule.Kind).ThenBy(s => s.Source.ThroughMqtt).ThenBy(s => s.Source.Kind).ThenBy(s => s.Source.Number)
            .Select(s => KeyValuePair.Create(s.Rule, s.Source));
        return new OwnRules(rules, units.Select(u => u.Rules), sources: sources, stays: shutters.Select(s => s.Rule));
    }

    // One unit for every button or every switch, or for the button or switch topic, with each rule's sources; none when
    // it makes no rule.
    private static void AddInputUnit(List<TasmotaRuleUnit> units, TasmotaRuleUnitKind kind, string command, IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> rules)
    {
        if (rules.Count > 0)
        {
            units.Add(new TasmotaRuleUnit(kind, 0, command, [.. rules.Select(r => r.Rule).Distinct()], rules));
        }
    }

    /// <summary>
    /// The kind of rule a pulse timer makes with <c>PowerOnState</c> <paramref name="powerOnState"/>:
    /// <see cref="OwnRuleKind.AutoOn"/> for 5 (<c>POWER_ALL_OFF_PULSETIME_ON</c>), <see cref="OwnRuleKind.AutoOff"/> for
    /// any other; null while it is unknown.
    /// </summary>
    public static OwnRuleKind? PulseKind(int? powerOnState)
    {
        return powerOnState switch
        {
            null => null,
            TasmotaApi.PowerOnPulseTimeOn => OwnRuleKind.AutoOn,
            _ => OwnRuleKind.AutoOff,
        };
    }

    public bool Equals(TasmotaRules? other)
    {
        return other is not null
            && Timers.Equals(other.Timers)
            && RuleSets.SequenceEqual(other.RuleSets)
            && Interlock.Equals(other.Interlock)
            && PulseTimes.SequenceEqual(other.PulseTimes)
            && Inputs.Equals(other.Inputs);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Timers, RuleSets.Count, Interlock, PulseTimes.Count);
    }
}

/// <summary>What on a Tasmota device makes some of its own rules (<see cref="TasmotaRuleUnit"/>).</summary>
public enum TasmotaRuleUnitKind
{
    /// <summary>One of its timers, <c>Timer&lt;x&gt;</c>.</summary>
    Timer,

    /// <summary>One of its rule sets, <c>Rule&lt;x&gt;</c>.</summary>
    RuleSet,

    /// <summary>Its <c>Interlock</c>.</summary>
    Interlock,

    /// <summary>One of its pulse timers, <c>PulseTime&lt;x&gt;</c>.</summary>
    PulseTime,

    /// <summary>Every button on its pins, detached together with <c>SetOption73 1</c>.</summary>
    Buttons,

    /// <summary>Every switch on its pins, detached together with <c>SetOption114 1</c>.</summary>
    Switches,

    /// <summary>Its button topic, which reaches the device itself, cleared with <c>ButtonTopic 0</c>.</summary>
    ButtonTopic,

    /// <summary>Its switch topic, which reaches the device itself, cleared with <c>SwitchTopic 0</c>.</summary>
    SwitchTopic,
}

/// <summary>
/// One thing on a Tasmota device that switches relays by itself (<see cref="TasmotaRules.Units"/>): the rules it makes,
/// and the one command that turns it off and keeps the rest of it.
/// </summary>
/// <param name="Kind">What it is.</param>
/// <param name="Number">Its number: the timer's, the rule set's or the pulse timer's; 0 for the interlock, the buttons, the switches and the topics.</param>
/// <param name="Command">The command that turns it off.</param>
/// <param name="Rules">The rules it makes, in relay order.</param>
/// <param name="Sources">Where each of its rules comes from, for the buttons, the switches and their topics; none for the others.</param>
public sealed record TasmotaRuleUnit(TasmotaRuleUnitKind Kind, int Number, string Command, IReadOnlyList<OwnRule> Rules, IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> Sources)
{
    /// <summary>A unit whose rules say nothing of where they come from.</summary>
    public TasmotaRuleUnit(TasmotaRuleUnitKind kind, int number, string command, IReadOnlyList<OwnRule> rules)
        : this(kind, number, command, rules, [])
    {
    }
}
