namespace Contactor.Web.Features.Boards;

/// <summary>
/// Where each of the old board's relays, inputs and analog inputs goes on the new board (Issue #32, step 4): by the old
/// row's id, its new channel, or null to leave it out. One that isn't in the map is left out too.
/// </summary>
/// <param name="Relays">Old relay id → new relay channel, or null.</param>
/// <param name="Inputs">Old input id → new input channel, or null.</param>
/// <param name="AnalogInputs">Old analog input id → new analog input channel, or null.</param>
public sealed record ReplaceMapping(
    IReadOnlyDictionary<int, int?> Relays,
    IReadOnlyDictionary<int, int?> Inputs,
    IReadOnlyDictionary<int, int?> AnalogInputs)
{
    /// <summary>
    /// What step 4 starts with: each on the same channel when the new board has it, otherwise left out. A relay of a group
    /// that is kept with every relay on its own channel is left out too when its channel is one the new board controls by
    /// itself (<see cref="BoardReplacePlan.MayTake"/>), so the default is never refused for one: leaving relays out only
    /// leaves groups out, so no relay that stays on such a channel is then in a kept group.
    /// </summary>
    public static ReplaceMapping Default(ReplaceOldBoard old, ReplaceNewBoard board, ReplaceChoices choices)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(choices);
        var inputs = old.Inputs.ToDictionary(i => i.Id, i => i.Channel >= 1 && i.Channel <= board.InputCount ? i.Channel : (int?)null);
        var analogInputs = old.AnalogInputs.ToDictionary(a => a.Id, a => a.Channel >= 1 && a.Channel <= board.AnalogInputCount ? a.Channel : (int?)null);
        var same = new ReplaceMapping(
            old.Relays.ToDictionary(r => r.Id, r => r.Channel >= 1 && r.Channel <= board.RelayCount ? r.Channel : (int?)null),
            inputs,
            analogInputs);
        return same with
        {
            Relays = same.Relays.ToDictionary(
                p => p.Key,
                p => p.Value is { } channel && BoardReplacePlan.MayTake(old, board, choices, same, p.Key, channel) ? channel : (int?)null),
        };
    }
}
