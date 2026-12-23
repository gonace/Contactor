namespace Contactor.Web.Features.Relays;

/// <summary>What "Turn off all boards" couldn't do (<see cref="RelayControl.TurnOffAllBoardsAsync"/>).</summary>
/// <param name="Unreachable">The ids of the boards that couldn't be reached, in the list's order.</param>
/// <param name="LeftOn">The ids of the boards that answered but left a relay on, in the list's order.</param>
public sealed record AllBoardsOff(IReadOnlyList<int> Unreachable, IReadOnlyList<int> LeftOn);
