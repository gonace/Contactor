namespace Contactor.Boards;

/// <summary>What on the board makes a rule of its own (<see cref="OwnRuleSource"/>).</summary>
public enum OwnRuleSourceKind
{
    /// <summary>A button on the board, e.g. a Tasmota device's <c>Button2</c>.</summary>
    Button,

    /// <summary>A switch on the board, e.g. a Tasmota device's <c>Switch1</c>.</summary>
    Switch,

    /// <summary>A shutter on the board, its buttons, e.g. a Tasmota device's <c>ShutterButton1</c>.</summary>
    Shutter,
}

/// <summary>
/// Where one of a board's own rules comes from (<see cref="OwnRules.SourcesOf"/>), so a screen can say it under the rule:
/// "Button 1", "Switch 1, through MQTT". A board that doesn't say gives none.
/// </summary>
/// <param name="Kind">A button, a switch or a shutter.</param>
/// <param name="Number">Its number on the board, 1 being the first.</param>
/// <param name="ThroughMqtt">
/// Whether it switches the relay through an MQTT broker rather than at the board, e.g. a Tasmota button whose
/// <c>ButtonTopic</c> reaches the device itself.
/// </param>
public sealed record OwnRuleSource(OwnRuleSourceKind Kind, int Number, bool ThroughMqtt)
{
    /// <summary>A button, a switch or a shutter.</summary>
    public OwnRuleSourceKind Kind { get; } = Enum.IsDefined(Kind)
        ? Kind
        : throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Not a kind of source.");

    /// <summary>Its number, 1 or more.</summary>
    public int Number { get; } = Number >= 1
        ? Number
        : throw new ArgumentOutOfRangeException(nameof(Number), Number, "A source is numbered from 1.");
}
