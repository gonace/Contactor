namespace Contactor.Web.Features.Boards;

/// <summary>
/// The names "Replace board"'s steps show for what the old board's input actions touch, by row id: the old board's
/// relays, inputs and groups, and those of other boards an action reaches.
/// </summary>
/// <param name="Relays">Relay id → name.</param>
/// <param name="Inputs">Input id → name.</param>
/// <param name="Groups">Group id → name.</param>
public sealed record ReplaceNames(
    IReadOnlyDictionary<int, string> Relays,
    IReadOnlyDictionary<int, string> Inputs,
    IReadOnlyDictionary<int, string> Groups)
{
    /// <summary>No names yet.</summary>
    public static ReplaceNames Empty { get; } = new(new Dictionary<int, string>(), new Dictionary<int, string>(), new Dictionary<int, string>());

    /// <summary>The relay's or the group's name an input action switches; "" when it isn't known.</summary>
    public string TargetOf(Persistence.InputAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.RelayId is { } relayId ? Relays.GetValueOrDefault(relayId, "")
            : action.GroupId is { } groupId ? Groups.GetValueOrDefault(groupId, "")
            : "";
    }
}
