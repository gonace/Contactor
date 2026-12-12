namespace Contactor.Boards.Tasmota;

/// <summary>
/// One of the device's three rule sets as the answer to <c>Rule&lt;x&gt;</c> shows it (<c>CmndRule</c>,
/// <c>xdrv_10_rules.ino</c>): only what the app reads of it, never its rules' text.
/// </summary>
/// <param name="Number">Its number, 1 to <see cref="TasmotaApi.MaxRuleSets"/>.</param>
/// <param name="Enabled">Its <c>State</c>: on.</param>
/// <param name="Length">Its <c>Length</c>: how many characters its rules have.</param>
public sealed record TasmotaRuleSet(int Number, bool Enabled, int Length)
{
    /// <summary>
    /// Whether it can switch relays by itself: on, with rules in it. The app can't tell which relays its rules switch, so
    /// it counts for every relay.
    /// </summary>
    public bool Switches => Enabled && Length > 0;
}
