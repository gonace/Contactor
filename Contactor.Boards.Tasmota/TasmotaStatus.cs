namespace Contactor.Boards.Tasmota;

/// <summary>
/// One answer to <c>State</c>: which relays are on, with what they do after a power cut and the device's own rules as
/// last read.
/// </summary>
/// <param name="Relays">Bit per relay, bit 0 = relay 1 (<c>POWER1</c>, or <c>POWER</c>); 1 = <c>"ON"</c>.</param>
/// <param name="PowerOn">
/// Every relay's state after a power cut, the same for all, from the device's <c>PowerOnState</c> as last read (at
/// connect, every <see cref="TasmotaClient.SettingsInterval"/> and after the app set it): null before it was read, and
/// unknown for each relay when the read failed or gave a value the app doesn't set (2, 4 or 5).
/// </param>
/// <param name="OwnRules">
/// The device's own rules as last read (at connect, every <see cref="TasmotaClient.SettingsInterval"/> and after the app
/// turned some off): a <see cref="OwnRuleKind.Timer"/> rule on each relay an armed timer switches while the switch for
/// all timers is on. Null before they were read and while they can't be.
/// </param>
public sealed record TasmotaStatus(byte Relays, PowerOnStates? PowerOn = null, OwnRules? OwnRules = null)
{
    /// <summary>
    /// Compares the relays only, for the poller: a change in <see cref="PowerOn"/> or <see cref="OwnRules"/> alone isn't a
    /// state change, and comes as <see cref="TasmotaClient.PowerOnChanged"/> or <see cref="TasmotaClient.OwnRulesChanged"/>.
    /// </summary>
    public static IEqualityComparer<TasmotaStatus> StateComparer { get; } = new RelaysOnly();

    private sealed class RelaysOnly : IEqualityComparer<TasmotaStatus>
    {
        public bool Equals(TasmotaStatus? x, TasmotaStatus? y)
        {
            return x is null ? y is null : y is not null && x.Relays == y.Relays;
        }

        public int GetHashCode(TasmotaStatus obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            return obj.Relays.GetHashCode();
        }
    }
}

/// <summary>
/// The device's last known state. While disconnected the last values are kept with <see cref="IsConnected"/> false.
/// </summary>
/// <param name="IsConnected">The device answered <c>State</c> on the current connection.</param>
/// <param name="Status">The last answer, or null before the first.</param>
/// <param name="LastContactUtc">When the device last answered a poll, or null if it never has.</param>
/// <param name="Problem">
/// Why the device refused the last connection: not Tasmota, another number of relays, or a password needed or refused.
/// </param>
public sealed record TasmotaState(bool IsConnected, TasmotaStatus? Status, DateTimeOffset? LastContactUtc, ConnectionProblem? Problem = null)
{
    public static TasmotaState Initial { get; } = new(false, null, null);

    public byte Relays => Status?.Relays ?? 0;

    /// <summary>Every relay's state after a power cut as last read, kept while disconnected; null before it was read.</summary>
    public PowerOnStates? PowerOn => Status?.PowerOn;

    /// <summary>The device's own rules as last read, kept while disconnected; null before they were read and while they can't be.</summary>
    public OwnRules? OwnRules => Status?.OwnRules;

    public bool IsOn(int relay)
    {
        return relay is >= 1 and <= TasmotaApi.MaxRelayCount && (Relays & (1 << (relay - 1))) != 0;
    }
}
