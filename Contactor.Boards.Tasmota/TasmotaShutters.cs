using Contactor.Boards;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device's shutters as the app read them (issue #674): each shutter's start relay (<c>ShutterRelay</c>) and its
/// buttons (<c>ShutterButton&lt;x&gt;</c>). The shutter driver runs only with <c>SetOption80</c> 1 and takes a press of a
/// shutter's button whatever <c>SetOption73</c> says (<c>Xdrv27</c>, <c>FUNC_BUTTON_PRESSED</c>): the button moves the
/// shutter, switching its two relays, and no longer switches its own relay. The app can't turn that off: there is no
/// command that does only that (see the README).
/// </summary>
/// <param name="Shutters">The shutters, by number, each with a start relay of 1 or more.</param>
public sealed record TasmotaShutters(IReadOnlyList<TasmotaShutter> Shutters)
{
    /// <summary>A device without a shutter driver running, or without a shutter.</summary>
    public static TasmotaShutters None { get; } = new([]);

    /// <summary>
    /// The buttons that belong to a shutter, each once: the driver takes their press (<c>FUNC_BUTTON_PRESSED</c>), so
    /// they don't switch their own relay (on an ESP32 the driver sets <c>SetOption73</c> 1 at the first press).
    /// </summary>
    public IReadOnlySet<int> Buttons => Shutters.SelectMany(s => s.Buttons).Select(b => b.Button).ToHashSet();

    /// <summary>
    /// The <see cref="OwnRuleKind.Shutter"/> rules on a device with <paramref name="relayCount"/> relays whose buttons on
    /// the pins are <paramref name="buttonsOnPins"/>: for each shutter with a button on a pin, a rule on its two relays
    /// (its start relay and the next, <c>RelayShutterMask</c>), with the shutter as the source. A button with its
    /// <c>mi</c> flag set moves every shutter (<c>ShutterButtonHandler</c>, through the group topic): then a rule on every
    /// shutter's relays too. Each rule and source once, by relay and then shutter.
    /// </summary>
    public IReadOnlyList<(OwnRule Rule, OwnRuleSource Source)> Rules(int relayCount, IReadOnlyCollection<int> buttonsOnPins)
    {
        ArgumentNullException.ThrowIfNull(buttonsOnPins);
        List<(OwnRule Rule, OwnRuleSource Source)> rules = [];
        foreach (var shutter in Shutters)
        {
            var pressed = shutter.Buttons.Where(b => buttonsOnPins.Contains(b.Button)).ToList();
            if (pressed.Count == 0)
            {
                continue;
            }

            var source = new OwnRuleSource(OwnRuleSourceKind.Shutter, shutter.Number, ThroughMqtt: false);
            var moved = pressed.Any(b => b.AllShutters) ? Shutters : [shutter];
            rules.AddRange(moved
                .SelectMany(s => s.Relays)
                .Where(r => r <= relayCount)
                .Select(r => (new OwnRule(r, OwnRuleKind.Shutter), source)));
        }

        return [.. rules.Distinct().OrderBy(r => r.Rule.Relay).ThenBy(r => r.Source.Number)];
    }

    public bool Equals(TasmotaShutters? other)
    {
        return other is not null && Shutters.SequenceEqual(other.Shutters);
    }

    public override int GetHashCode()
    {
        return Shutters.Count;
    }
}

/// <summary>A shutter: its number, its start relay (it owns that relay and the next) and its buttons.</summary>
/// <param name="Number">Its number, 1 to <see cref="TasmotaApi.MaxShutters"/>.</param>
/// <param name="StartRelay">Its start relay, 1 or more (<c>ShutterRelay&lt;x&gt;</c>).</param>
/// <param name="Buttons">Its buttons, as <c>ShutterButton&lt;x&gt;</c> lists them.</param>
public sealed record TasmotaShutter(int Number, int StartRelay, IReadOnlyList<TasmotaShutterButton> Buttons)
{
    /// <summary>The two relays it owns: its start relay and the next (<c>RelayShutterMask |= 3 &lt;&lt; (start - 1)</c>).</summary>
    public IReadOnlyList<int> Relays => [StartRelay, StartRelay + 1];

    public bool Equals(TasmotaShutter? other)
    {
        return other is not null && Number == other.Number && StartRelay == other.StartRelay && Buttons.SequenceEqual(other.Buttons);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Number, StartRelay, Buttons.Count);
    }
}

/// <summary>One of a shutter's buttons.</summary>
/// <param name="Button">The button's number.</param>
/// <param name="AllShutters">Its <c>mi</c> flag: a press moves every shutter of the device, through its group topic.</param>
public sealed record TasmotaShutterButton(int Button, bool AllShutters);
