namespace Contactor.Web.Features.Relays;

/// <summary>What "Turn off all boards" couldn't do (<see cref="RelayControl.TurnOffAllBoardsAsync"/>).</summary>
/// <param name="Unreachable">The ids of the boards that couldn't be reached, in the list's order.</param>
/// <param name="LeftOn">The ids of the boards that may have left a relay on: they didn't take every OFF, or were lost partway; in the list's order.</param>
public sealed record AllBoardsOff(IReadOnlyList<int> Unreachable, IReadOnlyList<int> LeftOn);
