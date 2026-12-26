namespace Contactor.Boards.Waveshare;

/// <summary>
/// The Waveshare Modbus PoE ETH relays in the board catalogue. They speak the same Modbus RTU over TCP on port 4196,
/// and have no login: Modbus has none, and the password of the board's web page doesn't guard Modbus. The 16CH and
/// 30CH are from Waveshare's wiki only and are not yet checked on a real board; the wiki's 16CH page is unclear about
/// inputs, so the app takes it as having none.
/// </summary>
public static class WaveshareModels
{
    /// <summary>Who makes them: the setup guide lists the models by brand.</summary>
    public const string Brand = "Waveshare";

    /// <summary>
    /// The pulse all five have ("flash on", <see cref="WaveshareApi.FlashOnAddress"/>): 0.1 s to 3276.7 s in steps of
    /// 0.1 s. Before the models, which take it.
    /// </summary>
    public static PulseAbility Pulse { get; } = new(WaveshareApi.FlashUnit, WaveshareApi.FlashUnit * WaveshareApi.MaxFlashTime, WaveshareApi.FlashUnit);

    /// <summary>What <see cref="ArgumentOutOfRangeException"/> says for a pulse length the boards can't do.</summary>
    public const string PulseRange = "A Waveshare board pulses for 0.1 s to 3276.7 s, in steps of 0.1 s.";

    public static BoardModel Relay8 { get; } = Create("waveshare-8", "Modbus PoE ETH Relay", relays: 8, inputs: 0);

    public static BoardModel Relay8B { get; } = Create("waveshare-8b", "Modbus PoE ETH Relay (B)", relays: 8, inputs: 8);

    public static BoardModel Relay8C { get; } = Create("waveshare-8c", "Modbus PoE ETH Relay (C)", relays: 8, inputs: 8);

    public static BoardModel Relay16 { get; } = Create("waveshare-16", "Modbus PoE ETH Relay 16CH", relays: 16, inputs: 0);

    public static BoardModel Relay30 { get; } = Create("waveshare-30", "Modbus PoE ETH Relay 30CH", relays: 30, inputs: 0);

    public static IReadOnlyList<BoardModel> All { get; } = [Relay8, Relay8B, Relay8C, Relay16, Relay30];

    /// <summary>
    /// Whether the model has relay control mode registers (0x1000–0x1007), with which its inputs can switch its
    /// relays without the app: the models with inputs, the (B) and the (C).
    /// </summary>
    public static bool HasRelayModes(BoardModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return HasRelayModes(model.Capabilities.InputCount);
    }

    /// <summary>Whether <paramref name="model"/> is one of these.</summary>
    public static bool IsWaveshare(BoardModel model)
    {
        return All.Contains(model);
    }

    // The (B) and (C), the models with inputs, have relay control modes, their own rules, which the client reads and
    // sets back to normal on a person's press; the others have none.
    private static BoardModel Create(string id, string name, int relays, int inputs)
    {
        var ownRules = HasRelayModes(inputs) ? OwnRulesAbility.ReadsAndTurnsOff : OwnRulesAbility.None;
        return new BoardModel(id, Brand, name, new BoardCapabilities(relays, inputs, ReportsChanges: false, Pulse: Pulse, OwnRules: ownRules), WaveshareApi.DefaultPort, LoginMaxLength: 0);
    }

    // The one place the rule lives: the models with inputs have relay control modes.
    private static bool HasRelayModes(int inputs)
    {
        return inputs > 0;
    }
}
