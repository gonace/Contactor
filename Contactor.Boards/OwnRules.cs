using System.Collections;

namespace Contactor.Boards;

/// <summary>
/// The rules of its own a board reported (<see cref="BoardState.OwnRules"/>), in the order the board gave them, and
/// what lies behind them on the board (<see cref="Units"/>), so the app can tell which rules a turn-off takes with it
/// (<see cref="GoesWith(IEnumerable{OwnRule})"/>), which of them the app can't turn off (<see cref="CantTurnOff"/>), and
/// the relays whose rules the board couldn't read (<see cref="Unknown"/>). Immutable; two are equal when they hold the
/// same rules in the same order, the same units, the same rules the app can't turn off, the same rules that stay, the same
/// unknown relays and the same sources.
/// </summary>
public sealed class OwnRules : IReadOnlyList<OwnRule>, IEquatable<OwnRules>
{
    private readonly OwnRule[] _rules;

    // Each unit's rules, each once, in the order of _rules; no empty unit and no unit twice.
    private readonly OwnRule[][] _units;

    // The rules the app can't turn off, each once, in the order of _rules.
    private readonly OwnRule[] _cantTurnOff;

    // The rules of _cantTurnOff that stay as they are rather than end by themselves, each once, in the order of _rules.
    private readonly OwnRule[] _stays;

    // Where each rule comes from, each source once per rule, in the order given; a rule without one isn't in it.
    private readonly Dictionary<OwnRule, OwnRuleSource[]> _sources = [];

    /// <summary>The board's rules, each on its own: a turn-off takes no other rule with it.</summary>
    public OwnRules(IEnumerable<OwnRule> rules)
        : this(rules, null)
    {
    }

    /// <summary>
    /// The board's rules, and the units behind them (<paramref name="units"/>): each unit is one thing on the board that
    /// makes the rules it holds, e.g. a schedule on the board that switches relays 1 and 2 makes relay 1's and relay 2's
    /// timers. Turning off a rule turns off every unit that holds it, and a rule goes too once every unit that holds it
    /// is off (<see cref="GoesWith(IEnumerable{OwnRule})"/>). A rule in no unit stands alone. Every rule a unit names must
    /// be one of <paramref name="rules"/>; an empty unit is left out, and a unit given twice counts once.
    /// <paramref name="cantTurnOff"/> are the rules the app can't turn off (<see cref="CantTurnOff"/>), each one of
    /// <paramref name="rules"/>; none by default. <paramref name="unknown"/> are the relays whose rules the board couldn't
    /// read (<see cref="Unknown"/>); none by default. <paramref name="sources"/> say where rules come from
    /// (<see cref="SourcesOf"/>), each rule one of <paramref name="rules"/>; none by default. <paramref name="stays"/> are
    /// rules the app can't turn off that stay as they are (<see cref="Stays"/>), each one of <paramref name="rules"/>, and
    /// also among <see cref="CantTurnOff"/>; none by default.
    /// </summary>
    public OwnRules(
        IEnumerable<OwnRule> rules,
        IEnumerable<IReadOnlyCollection<OwnRule>>? units,
        IEnumerable<OwnRule>? cantTurnOff = null,
        ChannelMask unknown = default,
        IEnumerable<KeyValuePair<OwnRule, OwnRuleSource>>? sources = null,
        IEnumerable<OwnRule>? stays = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = [.. rules];
        if (Array.Exists(_rules, r => r is null))
        {
            throw new ArgumentException("A rule can't be null.", nameof(rules));
        }

        List<OwnRule[]> kept = [];
        foreach (var unit in units ?? [])
        {
            if (unit is null || unit.Any(r => r is null || !_rules.Contains(r)))
            {
                throw new ArgumentException("A unit holds only the board's own rules.", nameof(units));
            }

            OwnRule[] ordered = [.. _rules.Distinct().Where(unit.Contains)];
            if (ordered.Length > 0 && !kept.Exists(k => k.AsSpan().SequenceEqual(ordered)))
            {
                kept.Add(ordered);
            }
        }

        _units = [.. kept];
        HashSet<OwnRule> fixedRules = [];
        foreach (var rule in cantTurnOff ?? [])
        {
            if (rule is null || !_rules.Contains(rule))
            {
                throw new ArgumentException("Rules the app can't turn off must be among the board's rules.", nameof(cantTurnOff));
            }

            fixedRules.Add(rule);
        }

        HashSet<OwnRule> staying = [];
        foreach (var rule in stays ?? [])
        {
            if (rule is null || !_rules.Contains(rule))
            {
                throw new ArgumentException("Rules that stay must be among the board's rules.", nameof(stays));
            }

            staying.Add(rule);
            fixedRules.Add(rule);
        }

        _cantTurnOff = [.. _rules.Distinct().Where(fixedRules.Contains)];
        _stays = [.. _rules.Distinct().Where(staying.Contains)];
        foreach (var (rule, source) in sources ?? [])
        {
            if (rule is null || source is null || !_rules.Contains(rule))
            {
                throw new ArgumentException("A source belongs to one of the board's rules.", nameof(sources));
            }

            var known = _sources.GetValueOrDefault(rule) ?? [];
            if (!known.Contains(source))
            {
                _sources[rule] = [.. known, source];
            }
        }

        Relays = ChannelMask.Of(_rules.Select(r => r.Relay));
        Unavailable = ChannelMask.Of(_rules.Where(r => r.Kind == OwnRuleKind.InputLinkage).Select(r => r.Relay));
        Unknown = unknown;
    }

    /// <summary>A board that has none.</summary>
    public static OwnRules Empty { get; } = new([]);

    public int Count => _rules.Length;

    public OwnRule this[int index] => _rules[index];

    /// <summary>The relays any of the rules switches.</summary>
    public ChannelMask Relays { get; }

    /// <summary>
    /// The relays the board controls by itself and ignores the app's commands for (<see cref="OwnRuleKind.InputLinkage"/>):
    /// the app doesn't switch them until a person resets them.
    /// </summary>
    public ChannelMask Unavailable { get; }

    /// <summary>
    /// The relays whose rules the board couldn't read this time, e.g. a VM208 schedule with a time such as 99:00: they may
    /// have rules that aren't in the list, so the screens say so for each of them and never show them as having none. The
    /// other relays' rules are known as usual. A rule in the list may still be on such a relay (e.g. a VM208 timer that
    /// runs now). None by default; a board that couldn't read any of its rules reports null rules instead
    /// (<see cref="BoardState.OwnRules"/>).
    /// </summary>
    public ChannelMask Unknown { get; }

    /// <summary>The rules that switch <paramref name="relay"/>, 1 being the first; none for a relay it doesn't have.</summary>
    public IReadOnlyList<OwnRule> For(int relay)
    {
        return [.. _rules.Where(r => r.Relay == relay)];
    }

    /// <summary>
    /// The units behind the rules, each its rules in the board's order (see the constructor); none for a board whose rules
    /// stand alone, the default.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<OwnRule>> Units => _units;

    /// <summary>
    /// The rules the app can't turn off, each once, in the board's order: a turn-off doesn't remove them
    /// (<see cref="IRelayBoard.TurnOffOwnRulesAsync"/> doesn't take them), e.g. a timer started on the VM208's own web
    /// page, which ends by itself. None by default. A screen offers no "Turn off" for them.
    /// </summary>
    public IReadOnlyList<OwnRule> CantTurnOff => _cantTurnOff;

    /// <summary>
    /// The rules of <see cref="CantTurnOff"/> that stay as they are rather than end by themselves, each once, in the
    /// board's order, e.g. a Tasmota device's shutter buttons (issue #674), which only its own console changes. None by
    /// default. A screen shows them in a group of their own, "Contactor can't turn this off", and a person may keep them.
    /// </summary>
    public IReadOnlyList<OwnRule> Stays => _stays;

    /// <summary>
    /// Where <paramref name="rule"/> comes from on the board, e.g. "Button 1" and "Button 2, through MQTT": each once, in
    /// the order the board gave them. None for a rule the board doesn't say it for, or one it doesn't have.
    /// </summary>
    public IReadOnlyList<OwnRuleSource> SourcesOf(OwnRule rule)
    {
        return rule is not null && _sources.TryGetValue(rule, out var found) ? found : [];
    }

    /// <summary>Whether a turn-off can remove <paramref name="rule"/>: false for one of <see cref="CantTurnOff"/>.</summary>
    public bool CanTurnOff(OwnRule rule)
    {
        return rule is not null && Array.IndexOf(_cantTurnOff, rule) < 0;
    }

    /// <summary>The other rules that turning off <paramref name="rule"/> also removes: <see cref="GoesWith(IEnumerable{OwnRule})"/> for it alone.</summary>
    public IReadOnlyList<OwnRule> GoesWith(OwnRule rule)
    {
        return rule is null ? [] : GoesWith([rule]);
    }

    /// <summary>
    /// The other rules that turning off <paramref name="rules"/> together also removes on the board
    /// (<see cref="IRelayBoard.TurnOffOwnRulesAsync"/>): every unit that holds one of them goes off, and a rule not asked
    /// goes too when every unit that holds it went off. Each once, in the board's order. None when the rules stand alone,
    /// the default, or for rules the board doesn't have; never a rule the app can't turn off (<see cref="CantTurnOff"/>),
    /// which stays.
    /// </summary>
    public IReadOnlyList<OwnRule> GoesWith(IEnumerable<OwnRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        HashSet<OwnRule> asked = [.. rules.Where(r => r is not null)];
        var off = _units.Where(u => u.Any(asked.Contains)).ToList();
        if (off.Count == 0)
        {
            return [];
        }

        return [.. _rules.Distinct().Where(r => !asked.Contains(r)
            && CanTurnOff(r)
            && off.Exists(u => u.Contains(r))
            && _units.All(u => !u.Contains(r) || off.Contains(u)))];
    }

    public IEnumerator<OwnRule> GetEnumerator()
    {
        return ((IEnumerable<OwnRule>)_rules).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public bool Equals(OwnRules? other)
    {
        return other is not null
            && _rules.AsSpan().SequenceEqual(other._rules)
            && _units.Length == other._units.Length
            && _units.All(u => Array.Exists(other._units, o => o.AsSpan().SequenceEqual(u)))
            && _cantTurnOff.AsSpan().SequenceEqual(other._cantTurnOff)
            && _stays.AsSpan().SequenceEqual(other._stays)
            && Unknown == other.Unknown
            && _sources.Count == other._sources.Count
            && _sources.All(s => other._sources.TryGetValue(s.Key, out var o) && o.AsSpan().SequenceEqual(s.Value));
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as OwnRules);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var rule in _rules)
        {
            hash.Add(rule);
        }

        hash.Add(_units.Length);
        hash.Add(_cantTurnOff.Length);
        hash.Add(_stays.Length);
        hash.Add(Unknown);
        hash.Add(_sources.Count);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        static string Name(OwnRule r)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r.Kind} {r.Relay}");
        }

        static string Source(OwnRuleSource s)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{s.Kind} {s.Number}{(s.ThroughMqtt ? " MQTT" : "")}");
        }

        var units = _units.Select(u => $"; ({string.Join(", ", u.Select(Name))})");
        var fixedRules = _cantTurnOff.Length == 0 ? "" : $"; can't turn off: {string.Join(", ", _cantTurnOff.Select(Name))}";
        var staying = _stays.Length == 0 ? "" : $"; stays: {string.Join(", ", _stays.Select(Name))}";
        var unknown = Unknown.IsEmpty ? "" : $"; unknown: {Unknown}";
        var sources = _sources.Count == 0 ? "" : $"; from: {string.Join(", ", _rules.Distinct().Where(_sources.ContainsKey).Select(r => $"{Name(r)} ({string.Join(", ", _sources[r].Select(Source))})"))}";
        return $"[{string.Join(", ", _rules.Select(Name))}{string.Concat(units)}{fixedRules}{staying}{unknown}{sources}]";
    }

    public static bool operator ==(OwnRules? left, OwnRules? right)
    {
        return left is null ? right is null : left.Equals(right);
    }

    public static bool operator !=(OwnRules? left, OwnRules? right)
    {
        return !(left == right);
    }
}
