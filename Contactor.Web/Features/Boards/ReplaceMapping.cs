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
    /// What step 4 starts with: each on the same channel when the new board has it and may take it
    /// (<see cref="BoardReplacePlan.MayTake"/>), otherwise left out.
    /// </summary>
    public static ReplaceMapping Default(ReplaceOldBoard old, ReplaceNewBoard board, ReplaceChoices choices)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(choices);
        return new ReplaceMapping(
            old.Relays.ToDictionary(r => r.Id, r => BoardReplacePlan.MayTake(old, board, choices, r.Id, r.Channel) ? r.Channel : (int?)null),
            old.Inputs.ToDictionary(i => i.Id, i => i.Channel >= 1 && i.Channel <= board.InputCount ? i.Channel : (int?)null),
            old.AnalogInputs.ToDictionary(a => a.Id, a => a.Channel >= 1 && a.Channel <= board.AnalogInputCount ? a.Channel : (int?)null));
    }
}
