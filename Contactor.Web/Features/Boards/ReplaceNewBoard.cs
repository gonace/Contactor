using Contactor.Boards;

namespace Contactor.Web.Features.Boards;

/// <summary>The new board, as it answered in the guide.</summary>
/// <param name="RelayCount">How many relays it has, 0 to <see cref="ChannelMask.MaxChannels"/>.</param>
/// <param name="InputCount">How many inputs it has, 0 to <see cref="ChannelMask.MaxChannels"/>; for a Shelly, the count it reports.</param>
/// <param name="AnalogInputCount">How many analog inputs it has, 0 to <see cref="ChannelMask.MaxChannels"/>.</param>
/// <param name="Unavailable">Its relays it controls by itself (<c>BoardState.Unavailable</c>): none may take a relay of a group that is kept.</param>
public sealed record ReplaceNewBoard(int RelayCount, int InputCount, int AnalogInputCount, ChannelMask Unavailable);
