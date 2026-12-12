namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device's timers as the answer to <c>Timers</c> shows them (<c>CmndTimers</c>, <c>xdrv_09_timers.ino</c>): the
/// switch for all of them and each timer. A timer runs only while both it and the switch are on
/// (<c>TimerEverySecond</c>: <c>Settings-&gt;flag3.timers_enable</c> and <c>xtimer.arm</c>).
/// </summary>
/// <param name="Enabled">The switch for all timers, <c>"Timers":"ON"</c>.</param>
/// <param name="Timers">Every timer, by number.</param>
public sealed record TasmotaTimers(bool Enabled, IReadOnlyList<TasmotaTimer> Timers)
{
    /// <summary>A firmware built without timers: <c>Timers</c> is an unknown command there.</summary>
    public static TasmotaTimers None { get; } = new(false, []);

    /// <summary>
    /// The timers that switch <paramref name="relay"/> by themselves on a device with <paramref name="relayCount"/>
    /// relays: armed, while the switch for all timers is on, in their order. None while the switch is off.
    /// </summary>
    public IReadOnlyList<TasmotaTimer> Switching(int relay, int relayCount)
    {
        return Enabled ? [.. Timers.Where(t => t.Enabled && t.Relay(relayCount) == relay)] : [];
    }

    /// <summary>The relays any timer switches by itself, as <see cref="Switching"/> says; bit 0 = relay 1.</summary>
    public ChannelMask Relays(int relayCount)
    {
        return Enabled ? ChannelMask.Of(Timers.Where(t => t.Enabled).Select(t => t.Relay(relayCount))) : ChannelMask.None;
    }

    public bool Equals(TasmotaTimers? other)
    {
        return other is not null && Enabled == other.Enabled && Timers.SequenceEqual(other.Timers);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Enabled, Timers.Count);
    }
}
