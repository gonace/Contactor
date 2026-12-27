namespace Contactor.Boards.Tasmota;

/// <summary>Whether a pin is a button or a switch (<see cref="TasmotaApi.GpioInput"/>).</summary>
public enum TasmotaInputKind
{
    /// <summary>A <c>Button&lt;x&gt;</c>: <c>ButtonHandler</c>, <c>SetOption73</c>.</summary>
    Button,

    /// <summary>A <c>Switch&lt;x&gt;</c>: <c>SwitchHandler</c>, its <c>SwitchMode</c>, <c>SetOption114</c>.</summary>
    Switch,
}

/// <summary>One button or switch on a pin, by its number: <c>Button1</c> is 1.</summary>
/// <param name="Kind">A button or a switch.</param>
/// <param name="Number">Its number, 1 to 32.</param>
public readonly record struct TasmotaInput(TasmotaInputKind Kind, int Number);

/// <summary>
/// The device's buttons and switches as the app read them: which are on its pins (<c>Gpio 255</c>), whether every
/// button is detached from the relays (<c>SetOption73</c>) and every switch (<c>SetOption114</c>), each switch's
/// <c>SwitchMode</c>, and the device's MQTT topics (<see cref="TasmotaTopics"/>). A button or switch that isn't detached
/// switches its relay by itself at the device; one whose button or switch topic reaches the device itself switches it
/// through the broker, detached or not (<c>SendKey</c>).
/// </summary>
/// <param name="Buttons">The buttons' numbers, in order.</param>
/// <param name="ButtonsDetached"><c>SetOption73</c> is 1; false when there are no buttons, as it isn't asked then.</param>
/// <param name="Switches">The switches' numbers, in order.</param>
/// <param name="SwitchesDetached"><c>SetOption114</c> is 1; false when there are no switches, as it isn't asked then.</param>
/// <param name="SwitchModes">
/// Every switch's <c>SwitchMode</c>, by number (<c>SwitchMode0</c>), each 0 to <see cref="TasmotaApi.MaxSwitchMode"/>
/// for the switches in <paramref name="Switches"/>; empty when there are no switches, or they are detached and their
/// topic doesn't reach the device, as they aren't asked then.
/// </param>
/// <param name="Topics">The device's topics; <see cref="TasmotaTopics.None"/> when they weren't read.</param>
public sealed record TasmotaInputs(IReadOnlyList<int> Buttons, bool ButtonsDetached, IReadOnlyList<int> Switches, bool SwitchesDetached, IReadOnlyList<int> SwitchModes, TasmotaTopics Topics)
{
    /// <summary>Buttons and switches whose topics weren't read (<see cref="TasmotaTopics.None"/>).</summary>
    public TasmotaInputs(IReadOnlyList<int> Buttons, bool ButtonsDetached, IReadOnlyList<int> Switches, bool SwitchesDetached, IReadOnlyList<int> SwitchModes)
        : this(Buttons, ButtonsDetached, Switches, SwitchesDetached, SwitchModes, TasmotaTopics.None)
    {
    }

    /// <summary>A device with no button or switch on its pins.</summary>
    public static TasmotaInputs None { get; } = new([], false, [], false, []);

    /// <summary>The device's topics; <see cref="TasmotaTopics.None"/> when they weren't read.</summary>
    public TasmotaTopics Topics { get; init => field = value ?? throw new ArgumentNullException(nameof(Topics)); } = Topics ?? throw new ArgumentNullException(nameof(Topics));

    /// <summary>
    /// The device's shutters and their buttons (<see cref="TasmotaShutters"/>), read only with buttons on the pins;
    /// <see cref="TasmotaShutters.None"/> by default.
    /// </summary>
    public TasmotaShutters Shutters { get; init => field = value ?? throw new ArgumentNullException(nameof(Shutters)); } = TasmotaShutters.None;

    /// <summary>
    /// The <see cref="OwnRuleKind.Shutter"/> rules a shutter's buttons on the pins make on a device with
    /// <paramref name="relayCount"/> relays (<see cref="TasmotaShutters.Rules"/>).
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> ShutterRules(int relayCount)
    {
        return Shutters.Rules(relayCount, [.. Buttons]);
    }

    /// <summary>
    /// The <see cref="OwnRuleKind.InputToggle"/> rules the buttons make by themselves on a device with
    /// <paramref name="relayCount"/> relays: one on each relay a button can switch (<see cref="TasmotaApi.ButtonRelays"/>),
    /// while they aren't detached, each with the buttons that make it. A press switches the relay, as a Shelly's
    /// <c>momentary</c> input does. Not a shutter's button, which moves its shutter instead (<see cref="ShutterRules"/>).
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> ButtonRules(int relayCount)
    {
        if (ButtonsDetached)
        {
            return [];
        }

        // A shutter's button moves its shutter instead (FUNC_BUTTON_PRESSED): ShutterRules.
        var shutterButtons = Shutters.Buttons;
        return Sorted(Buttons.Where(b => !shutterButtons.Contains(b)).SelectMany(b => TasmotaApi.ButtonRelays(b, relayCount).Channels
            .Where(r => r <= relayCount)
            .Select(r => (new OwnRule(r, OwnRuleKind.InputToggle), new OwnRuleSource(OwnRuleSourceKind.Button, b, ThroughMqtt: false)))));
    }

    /// <summary>
    /// The rules the buttons make through the broker on a device with <paramref name="relayCount"/> relays, while the
    /// button topic reaches the device (<see cref="TasmotaTopics.ButtonTopicReaches"/>): detached, every press sends
    /// <c>POWER&lt;x&gt; ON</c> for the button's own relay, relay 1 when there is none with its number
    /// (<c>MqttButtonTopic</c>, <c>SendKey</c>): an <see cref="OwnRuleKind.InputToggle"/>, as a Shelly's <c>activate</c>;
    /// not detached, the press goes through the topic instead of switching the relay at the device, so the same rules as
    /// <see cref="ButtonRules"/>.
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> ButtonTopicRules(int relayCount)
    {
        if (!Topics.ButtonTopicReaches)
        {
            return [];
        }

        return Sorted(Buttons.SelectMany(b => (ButtonsDetached ? ChannelMask.Of([TasmotaApi.InputRelay(b, relayCount)]) : TasmotaApi.ButtonRelays(b, relayCount)).Channels
            .Where(r => r <= relayCount)
            .Select(r => (new OwnRule(r, OwnRuleKind.InputToggle), new OwnRuleSource(OwnRuleSourceKind.Button, b, ThroughMqtt: true)))));
    }

    /// <summary>
    /// The rules the switches make by themselves on a device with <paramref name="relayCount"/> relays, while they aren't
    /// detached: on each switch's relay (<see cref="TasmotaApi.InputRelay"/>) the kind its <c>SwitchMode</c> makes
    /// (<see cref="TasmotaApi.TrySwitchModeRule"/>), each with the switches that make it. A switch whose mode isn't known
    /// makes none; the client never builds such inputs (it treats them as rules it couldn't read).
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> SwitchRules(int relayCount)
    {
        if (SwitchesDetached)
        {
            return [];
        }

        return Sorted(Switches.SelectMany(n => SwitchRule(n, TasmotaApi.InputRelay(n, relayCount), throughMqtt: false)));
    }

    /// <summary>
    /// The rules the switches make through the broker on a device with <paramref name="relayCount"/> relays, while the
    /// switch topic reaches the device (<see cref="TasmotaTopics.SwitchTopicReaches"/>), detached or not: each switch sends
    /// <c>POWER&lt;x&gt;</c> by its <c>SwitchMode</c> for its own number (<c>SwitchHandler</c>, <c>SendKey</c>), so the
    /// kind its mode makes on its relay. A switch past the last relay makes none: for a switch the firmware doesn't fall
    /// back to relay 1, and <c>POWER&lt;x&gt;</c> for a relay the device hasn't is <c>Command</c> <c>Error</c>.
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> SwitchTopicRules(int relayCount)
    {
        if (!Topics.SwitchTopicReaches)
        {
            return [];
        }

        return Sorted(Switches.Where(n => n <= relayCount).SelectMany(n => SwitchRule(n, n, throughMqtt: true)));
    }

    public bool Equals(TasmotaInputs? other)
    {
        return other is not null
            && Buttons.SequenceEqual(other.Buttons)
            && ButtonsDetached == other.ButtonsDetached
            && Switches.SequenceEqual(other.Switches)
            && SwitchesDetached == other.SwitchesDetached
            && SwitchModes.SequenceEqual(other.SwitchModes)
            && Topics.Equals(other.Topics)
            && Shutters.Equals(other.Shutters);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Buttons.Count, ButtonsDetached, Switches.Count, SwitchesDetached, Topics);
    }

    // The rule switch number makes on relay by its SwitchMode, with it as the source; none for a mode that switches
    // nothing or isn't known.
    private IEnumerable<(OwnRule Rule, OwnRuleSource Source)> SwitchRule(int number, int relay, bool throughMqtt)
    {
        if (number - 1 < SwitchModes.Count
            && TasmotaApi.TrySwitchModeRule(SwitchModes[number - 1], out var kind)
            && kind is { } found)
        {
            yield return (new OwnRule(relay, found), new OwnRuleSource(OwnRuleSourceKind.Switch, number, throughMqtt));
        }
    }

    // Each rule and source once, by relay, kind and then source.
    private static List<(OwnRule Rule, OwnRuleSource Source)> Sorted(IEnumerable<(OwnRule Rule, OwnRuleSource Source)> rules)
    {
        return [.. rules.Distinct().OrderBy(r => r.Rule.Relay).ThenBy(r => r.Rule.Kind).ThenBy(r => r.Source.Kind).ThenBy(r => r.Source.Number)];
    }
}
