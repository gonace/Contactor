namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device's <c>Interlock</c> as its answer shows it (<c>CmndInterlock</c>, <c>support_command.ino</c>): whether it is
/// on, and its groups, each the relays in it. While it is on, a relay that goes on turns the others of its group off
/// first (<c>ExecuteCommandPower</c>).
/// </summary>
/// <param name="Enabled">Its <c>"Interlock":"ON"</c>.</param>
/// <param name="Groups">Its <c>Groups</c>, each the relays in it, as the answer names them.</param>
public sealed record TasmotaInterlock(bool Enabled, IReadOnlyList<IReadOnlyList<int>> Groups)
{
    /// <summary>
    /// A device the app doesn't ask (<see cref="TasmotaApi.CanAskInterlock"/>): its firmware counts fewer than two relays,
    /// so there is nothing to interlock.
    /// </summary>
    public static TasmotaInterlock None { get; } = new(false, []);

    /// <summary>
    /// The relays it turns off by itself on a device with <paramref name="relayCount"/> relays: while it is on, those in
    /// a group with another of them. None while it is off.
    /// </summary>
    public ChannelMask Relays(int relayCount)
    {
        if (!Enabled)
        {
            return ChannelMask.None;
        }

        return ChannelMask.Of(Groups
            .Select(g => g.Where(r => r >= 1 && r <= relayCount).Distinct().ToList())
            .Where(g => g.Count > 1)
            .SelectMany(g => g));
    }

    public bool Equals(TasmotaInterlock? other)
    {
        return other is not null && Enabled == other.Enabled && Groups.Count == other.Groups.Count
            && Groups.Zip(other.Groups).All(p => p.First.SequenceEqual(p.Second));
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Enabled, Groups.Count);
    }
}
