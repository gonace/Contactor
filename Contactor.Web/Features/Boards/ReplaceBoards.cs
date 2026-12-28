using Contactor.Boards;
using Contactor.Web.Persistence;

namespace Contactor.Web.Features.Boards;

/// <summary>
/// The board being replaced, as saved, for <see cref="BoardReplacePlan.Make"/>. Read from the database by the caller; the
/// plan itself reads nothing.
/// </summary>
/// <param name="Relays">Its relays.</param>
/// <param name="Inputs">Its inputs.</param>
/// <param name="AnalogInputs">Its analog inputs.</param>
/// <param name="Groups">Its groups, each with its steps and their members (<see cref="RelayGroupStep.Members"/>).</param>
/// <param name="Schedules">The schedules of its relays and groups; any other is ignored.</param>
/// <param name="InputActions">The input actions that touch its relays, groups or inputs; any other is ignored.</param>
public sealed record ReplaceOldBoard(
    IReadOnlyList<Relay> Relays,
    IReadOnlyList<Input> Inputs,
    IReadOnlyList<AnalogInput> AnalogInputs,
    IReadOnlyList<RelayGroup> Groups,
    IReadOnlyList<Schedule> Schedules,
    IReadOnlyList<InputAction> InputActions);

/// <summary>The new board, as it answered in the guide.</summary>
/// <param name="RelayCount">How many relays it has, 0 to <see cref="ChannelMask.MaxChannels"/>.</param>
/// <param name="InputCount">How many inputs it has, 0 to <see cref="ChannelMask.MaxChannels"/>; for a Shelly, the count it reports.</param>
/// <param name="AnalogInputCount">How many analog inputs it has, 0 or more.</param>
/// <param name="Unavailable">Its relays it controls by itself (<c>BoardState.Unavailable</c>): none may take a group's relay.</param>
public sealed record ReplaceNewBoard(int RelayCount, int InputCount, int AnalogInputCount, ChannelMask Unavailable);
