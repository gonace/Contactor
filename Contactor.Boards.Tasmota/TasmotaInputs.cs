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
/// button is detached from the relays (<c>SetOption73</c>) and every switch (<c>SetOption114</c>), and each switch's
/// <c>SwitchMode</c>. A button or switch that isn't detached switches its relay by itself at the device.
/// </summary>
/// <param name="Buttons">The buttons' numbers, in order.</param>
/// <param name="ButtonsDetached"><c>SetOption73</c> is 1; false when there are no buttons, as it isn't asked then.</param>
/// <param name="Switches">The switches' numbers, in order.</param>
/// <param name="SwitchesDetached"><c>SetOption114</c> is 1; false when there are no switches, as it isn't asked then.</param>
/// <param name="SwitchModes">
/// Every switch's <c>SwitchMode</c>, by number (<c>SwitchMode0</c>), each 0 to <see cref="TasmotaApi.MaxSwitchMode"/>
/// for the switches in <paramref name="Switches"/>; empty when the switches are detached or there are none, as they
/// aren't asked then.
/// </param>
public sealed record TasmotaInputs(IReadOnlyList<int> Buttons, bool ButtonsDetached, IReadOnlyList<int> Switches, bool SwitchesDetached, IReadOnlyList<int> SwitchModes)
{
    /// <summary>A device with no button or switch on its pins.</summary>
    public static TasmotaInputs None { get; } = new([], false, [], false, []);

    /// <summary>
    /// The <see cref="OwnRuleKind.InputToggle"/> rules the buttons make on a device with <paramref name="relayCount"/>
    /// relays: one on each relay a button can switch (<see cref="TasmotaApi.ButtonRelays"/>), while they aren't
    /// detached. A press switches the relay, as a Shelly's <c>momentary</c> input does.
    /// </summary>
    public IReadOnlyList<OwnRule> ButtonRules(int relayCount)
    {
        if (ButtonsDetached || Buttons.Count == 0)
        {
            return [];
        }

        var relays = ChannelMask.None;
        foreach (var button in Buttons)
        {
            relays |= TasmotaApi.ButtonRelays(button, relayCount);
        }

        return [.. relays.Channels.Where(r => r <= relayCount).Select(r => new OwnRule(r, OwnRuleKind.InputToggle))];
    }

    /// <summary>
    /// The rules the switches make on a device with <paramref name="relayCount"/> relays, while they aren't detached:
    /// on each switch's relay (<see cref="TasmotaApi.InputRelay"/>) the kind its <c>SwitchMode</c> makes
    /// (<see cref="TasmotaApi.TrySwitchModeRule"/>), each once, in relay order. A switch whose mode isn't known makes
    /// none; the client never builds such inputs (it treats them as rules it couldn't read).
    /// </summary>
    public IReadOnlyList<OwnRule> SwitchRules(int relayCount)
    {
        if (SwitchesDetached)
        {
            return [];
        }

        List<OwnRule> rules = [];
        foreach (var number in Switches)
        {
            if (number - 1 < SwitchModes.Count
                && TasmotaApi.TrySwitchModeRule(SwitchModes[number - 1], out var kind)
                && kind is { } found)
            {
                rules.Add(new OwnRule(TasmotaApi.InputRelay(number, relayCount), found));
            }
        }

        return [.. rules.Distinct().OrderBy(r => r.Relay).ThenBy(r => r.Kind)];
    }

    public bool Equals(TasmotaInputs? other)
    {
        return other is not null
            && Buttons.SequenceEqual(other.Buttons)
            && ButtonsDetached == other.ButtonsDetached
            && Switches.SequenceEqual(other.Switches)
            && SwitchesDetached == other.SwitchesDetached
            && SwitchModes.SequenceEqual(other.SwitchModes);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Buttons.Count, ButtonsDetached, Switches.Count, SwitchesDetached);
    }
}
