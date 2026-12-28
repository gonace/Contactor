namespace Contactor.Web.Features.Boards;

/// <summary>
/// What a board replace keeps (Issue #32, step 3): each tick on its own, all ticked by default. Events, people and backups
/// are always kept.
/// </summary>
/// <param name="Names">
/// Names and what's in use: the relays', inputs' and analog inputs' names, whether they are in use, their order, and an
/// analog input's unit and scale. Unticked, each takes its new channel's default, as a new board is seeded.
/// </param>
/// <param name="Groups">The groups, with their steps; unticked, every group goes, with its schedules and input actions.</param>
/// <param name="Schedules">The relays' and groups' schedules; unticked, every schedule goes.</param>
/// <param name="InputActions">What the inputs do to relays and groups; unticked, every input action goes.</param>
/// <param name="AutoOff">"Turn off automatically after", the groups' too; unticked, each goes back to its default.</param>
public sealed record ReplaceChoices(bool Names, bool Groups, bool Schedules, bool InputActions, bool AutoOff)
{
    /// <summary>Everything ticked: what step 3 starts with.</summary>
    public static ReplaceChoices All { get; } = new(true, true, true, true, true);
}
