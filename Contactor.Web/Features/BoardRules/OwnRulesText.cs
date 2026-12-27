using System.Globalization;
using Contactor.Boards;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Languages;
using Contactor.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.BoardRules;

/// <summary>
/// The words about a board's own rules on Relays and the board's page (issue #497). Each text is keyed by
/// the rules' kind: "Timer", "Linkage", "Toggle", "Edge" or "AutoOn" when all are of that kind, "Input" for a mix of
/// input kinds, and "Rule" for any other mix, so a board with other kinds only adds keys. The restart pulse
/// (<see cref="OwnRuleKind.Restart"/>, issue #515), the interlock (<see cref="OwnRuleKind.Interlock"/>) and the auto-off
/// (<see cref="OwnRuleKind.AutoOff"/>, issue #653) have words of their own only on a relay's card and as the board's
/// card's heading ("Restart", "Interlock", "AutoOff"); everywhere else they have the words for any rule ("Rule"), as a
/// board's rule set (<see cref="OwnRuleKind.Rule"/>) has everywhere. A shutter's buttons (<see cref="OwnRuleKind.Shutter"/>,
/// issue #674) are an input rule, with words of their own on a relay's card and as the card's heading ("Shutter").
/// </summary>
public sealed class OwnRulesText
{
    private readonly IStringLocalizer<Texts> _texts;
    private readonly BoardsText _boards;

    public OwnRulesText(IStringLocalizer<Texts> texts, BoardsText boards)
    {
        _texts = texts;
        _boards = boards;
    }

    /// <summary>
    /// The warning's heading: "The board has timers of its own", or with two or more boards "Garage has timers of its
    /// own" (<paramref name="boardName"/>).
    /// </summary>
    public string Heading(IReadOnlyCollection<OwnRule> rules, string? boardName)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return _texts[$"OwnRules.Warning.{Kind(rules.Select(r => r.Kind))}{Plurals.Form(rules.Count)}", boardName ?? _texts["OwnRules.TheBoard"]];
    }

    /// <summary>The warning's text: "They can switch relays 3 and 5 on and off without Contactor."</summary>
    public string CanSwitch(IReadOnlyCollection<OwnRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return _texts["OwnRules.CanSwitch" + Plurals.Form(rules.Count), Relays(rules.Select(r => r.Relay))];
    }

    /// <summary>The warning's button: "Turn them off", or "Turn it off" for one rule.</summary>
    public string TurnOffAll(int count)
    {
        return _texts["OwnRules.TurnOffAll" + Plurals.Form(count)];
    }

    /// <summary>
    /// The warning's button on Relays, there only with two or more relays to turn off (Issue #616): "Turn them all off".
    /// </summary>
    public string TurnOffAllRelays()
    {
        return _texts["OwnRules.TurnOffAllRelays"];
    }

    /// <summary>The button on a relay's card on Relays that turns off only that relay's timers: "Turn off the timer".</summary>
    public string TurnOffTimer()
    {
        return _texts["OwnRules.TurnOffTimer"];
    }

    /// <summary>
    /// The card's button for a screen reader, naming the relay: "Turn off the timer for relay 5 (Fan heater)", or
    /// "… for relay 5" without a name.
    /// </summary>
    public string TurnOffTimerLabel(int channel, string? name)
    {
        var relay = channel.ToString(CultureInfo.CurrentCulture);
        return string.IsNullOrWhiteSpace(name) ? _texts["OwnRules.TurnOffTimer.Label", relay] : _texts["OwnRules.TurnOffTimer.LabelNamed", relay, name];
    }

    /// <summary>The step's heading while the board is being added: "This board has timers of its own".</summary>
    public string StepTitle(IReadOnlyCollection<OwnRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return _texts[$"OwnRules.Step.Title.{Kind(rules.Select(r => r.Kind))}{Plurals.Form(rules.Count)}"];
    }

    /// <summary>The step's text under its heading: "They can turn relays on and off without Contactor."</summary>
    public string StepIntro(int count)
    {
        return _texts["OwnRules.Step.Intro" + Plurals.Form(count)];
    }

    /// <summary>The step's advice: "We recommend turning them off."</summary>
    public string Recommend(int count)
    {
        return _texts["OwnRules.Step.Recommend" + Plurals.Form(count)];
    }

    /// <summary>
    /// The step's advice for an input that switches a relay on the board (<see cref="OwnRuleKind.InputToggle"/>,
    /// <see cref="OwnRuleKind.InputEdge"/>, issue #622): "Keep them if a switch on the wall should still work.", or "Keep
    /// it …" for one rule; null when none of <paramref name="rules"/> is such a rule.
    /// </summary>
    public string? KeepInputs(IReadOnlyCollection<OwnRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules.Any(r => r.Kind is OwnRuleKind.InputToggle or OwnRuleKind.InputEdge)
            ? _texts["OwnRules.Step.KeepInputs" + Plurals.Form(rules.Count)].Value
            : null;
    }

    /// <summary>The step's second button: "Keep them", or "Keep it" for one rule.</summary>
    public string KeepAll(int count)
    {
        return _texts["OwnRules.KeepAll" + Plurals.Form(count)];
    }

    /// <summary>The line on a relay's card: "The relay is also run by a timer on the board".</summary>
    public string CardLine(IEnumerable<OwnRuleKind> kinds)
    {
        return _texts[$"OwnRules.CardLine.{Kind(kinds, ownWords: true)}"];
    }

    /// <summary>
    /// The line on a group's card, naming its relays by their role in the group: "The board's timer can switch Heat",
    /// "… Fan and Heat". Each name once, in the order given.
    /// </summary>
    public string GroupLine(IEnumerable<OwnRuleKind> kinds, IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return _texts[$"OwnRules.GroupLine.{Kind(kinds)}", _boards.And([.. roles.Distinct()])];
    }

    /// <summary>
    /// On a group whose relays' own rules the board couldn't read (issue #554), naming them by their role in the group:
    /// "Contactor couldn't read the own rules of Heat. Check the board's own web page."
    /// </summary>
    public string GroupCouldntRead(IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return _texts["OwnRules.Group.CouldntRead", _boards.And([.. roles.Distinct()])];
    }

    /// <summary>The board's card's heading: "The board's own timers".</summary>
    public string CardTitle(IEnumerable<OwnRuleKind> kinds)
    {
        return _texts[$"OwnRules.Card.Title.{Kind(kinds, ownWords: true)}"];
    }

    /// <summary>
    /// "Found today at 07:12", "Found yesterday at 07:12", "Found 3 Nov at 07:12": the time always 24 hours with ":",
    /// the date with the language's month names, as the relays' status lines write them.
    /// </summary>
    public string Found(DateTime local, DateTime nowLocal)
    {
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return (local.Date - nowLocal.Date).Days switch
        {
            0 => _texts["OwnRules.Found.Today", time],
            -1 => _texts["OwnRules.Found.Yesterday", time],
            _ => _texts["OwnRules.Found.Date", local.ToString(_texts["Relays.When.DateFormat"], CultureInfo.CurrentCulture), time],
        };
    }

    /// <summary>
    /// Where a rule comes from on the board (<see cref="OwnRules.SourcesOf"/>), the muted line under it: "Button 1",
    /// "Switch 1, through MQTT", several joined with " · ": "Button 1 · Button 2, through MQTT". Null for none.
    /// </summary>
    public string? Sources(IReadOnlyCollection<OwnRuleSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return null;
        }

        return string.Join(" · ", sources.Select(s => _texts[
            $"OwnRules.Source.{s.Kind}{(s.ThroughMqtt ? "Mqtt" : "")}",
            s.Number.ToString(CultureInfo.CurrentCulture)].Value));
    }

    /// <summary>
    /// The label of a box of rules the app can't turn off that stay (issue #674), in capitals as a relay's label is:
    /// "SHUTTER 1 · RELAYS 3 AND 4", or "SHUTTER 1" without the relays (<paramref name="withRelays"/> false, the step,
    /// which names them below); "RELAYS 3 AND 4" for rules from no shutter (<paramref name="shutter"/> null).
    /// </summary>
    public string StaysLabel(int? shutter, IEnumerable<int> relays, bool withRelays)
    {
        ArgumentNullException.ThrowIfNull(relays);
        var text = shutter switch
        {
            null => Relays(relays),
            { } number when withRelays => _texts["OwnRules.Stays.ShutterRelays", number.ToString(CultureInfo.CurrentCulture), Relays(relays)].Value,
            { } number => _texts["OwnRules.Stays.Shutter", number.ToString(CultureInfo.CurrentCulture)].Value,
        };
        return text.ToUpper(CultureInfo.CurrentCulture);
    }

    /// <summary>The relays of such a box by their names: "Blind – up and Blind – down", "Relay 3 and Relay 4".</summary>
    public string StaysNames(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return _boards.And(names);
    }

    /// <summary>
    /// What an unavailable relay's card says (<see cref="BoardState.Unavailable"/>): "The board controls this relay
    /// itself: it follows input 3. Reset it to control it from here." Relay n follows input n.
    /// </summary>
    public string Unavailable(int channel)
    {
        return _texts["OwnRules.Unavailable.Relay", channel.ToString(CultureInfo.CurrentCulture)];
    }

    /// <summary>
    /// The heading of a group's warning while its board controls some of its relays by itself: "Heat is unavailable to
    /// Contactor", "Fan and Heat are unavailable to Contactor". Each name once, in the order given.
    /// </summary>
    public string GroupUnavailable(IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        List<string> names = [.. roles.Distinct()];
        return _texts["OwnRules.Unavailable.Group" + Plurals.Form(names.Count), _boards.And(names)];
    }

    /// <summary>
    /// What else a "Turn off" takes with it (<see cref="OwnRulesHandler.AlsoTurnsOff"/>), naming the relays:
    /// "Also turns off the board's timer for Heat." Null for none. A relay is named by <paramref name="names"/> (its
    /// channel on the board to its name), or "Relay 3" without one; each relay once, in relay order, also two with the
    /// same name.
    /// </summary>
    public string? AlsoTurnsOff(IReadOnlyCollection<OwnRule> also, IReadOnlyDictionary<int, string>? names)
    {
        ArgumentNullException.ThrowIfNull(also);
        if (also.Count == 0)
        {
            return null;
        }

        List<string> relays = [.. also.Select(r => r.Relay).Distinct().Order().Select(r => names?.GetValueOrDefault(r) is { Length: > 0 } name ? name : _texts["Relays.DefaultName", r].Value)];
        return _texts[$"OwnRules.Also.{Kind(also.Select(r => r.Kind))}", _boards.And(relays)];
    }

    /// <summary>"relay 3", "relays 3 and 5", "relays 1, 3 and 5": each relay once, in order.</summary>
    public string Relays(IEnumerable<int> relays)
    {
        List<string> numbers = [.. relays.Distinct().Order().Select(r => r.ToString(CultureInfo.CurrentCulture))];
        return _texts[numbers.Count == 1 ? "OwnRules.Relay" : "OwnRules.Relays", _boards.And(numbers)];
    }

    // The key's kind: "Timer", "Linkage", "Toggle", "Edge" or "AutoOn" when every rule is of that kind ("Timer" when
    // none is known), "Input" for a mix of input kinds or a shutter's buttons (issue #674), otherwise "Rule". Restart pulses, interlocks or auto-offs alone
    // are "Restart", "Interlock" or "AutoOff" where that text has words of its own (ownWords), and "Rule" elsewhere; a
    // shutter's buttons alone "Shutter" there.
    private static string Kind(IEnumerable<OwnRuleKind> kinds, bool ownWords = false)
    {
        List<OwnRuleKind> distinct = [.. kinds.Distinct()];
        return distinct switch
        {
            [] or [OwnRuleKind.Timer] => "Timer",
            [OwnRuleKind.InputLinkage] => "Linkage",
            [OwnRuleKind.InputToggle] => "Toggle",
            [OwnRuleKind.InputEdge] => "Edge",
            [OwnRuleKind.AutoOn] => "AutoOn",
            [OwnRuleKind.Restart] => ownWords ? "Restart" : "Rule",
            [OwnRuleKind.Interlock] => ownWords ? "Interlock" : "Rule",
            [OwnRuleKind.AutoOff] => ownWords ? "AutoOff" : "Rule",
            [OwnRuleKind.Shutter] => ownWords ? "Shutter" : "Input",
            _ when distinct.All(k => k is OwnRuleKind.InputLinkage or OwnRuleKind.InputToggle or OwnRuleKind.InputEdge or OwnRuleKind.Shutter) => "Input",
            _ => "Rule",
        };
    }
}
