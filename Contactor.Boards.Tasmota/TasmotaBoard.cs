using Microsoft.Extensions.Logging;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// A device that runs Tasmota as an <see cref="IRelayBoard"/>: its entry's 1 to 4 relays, which it never reports by
/// itself over HTTP, so <see cref="TasmotaClient"/> polls it, what every relay does after a power cut (its one
/// <c>PowerOnState</c>), which the app sets only when a person saves it, and its own rules (timers, rule sets,
/// <c>Interlock</c>, <c>PulseTime</c>), which the app turns off only on a person's press. This only translates the client's state and commands.
/// </summary>
public sealed class TasmotaBoard : IRelayBoard
{
    private readonly TasmotaClient _client;
    private readonly ILogger<TasmotaBoard> _logger;

    public TasmotaBoard(TasmotaClient client, ILogger<TasmotaBoard> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _logger = logger;
        _client.StateChanged += OnStateChanged;
        _client.PowerOnChanged += OnPowerOnChanged;
        _client.OwnRulesChanged += OnOwnRulesChanged;
    }

    public event EventHandler<BoardState>? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardState>? PowerOnChanged;

    /// <inheritdoc/>
    public event EventHandler<BoardState>? OwnRulesChanged;

    public BoardCapabilities Capabilities => _client.Model.Capabilities;

    public BoardState State => ToBoardState(_client.State);

    // One Power<x> per relay: only the relays the device took.
    public async Task<ChannelMask> TurnOnAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        return new ChannelMask(await _client.TurnOnAsync(ToMask(relays), cancellationToken).ConfigureAwait(false));
    }

    public async Task<ChannelMask> TurnOffAsync(ChannelMask relays, CancellationToken cancellationToken = default)
    {
        return new ChannelMask(await _client.TurnOffAsync(ToMask(relays), cancellationToken).ConfigureAwait(false));
    }

    // PulseTime is a setting stored on the device, one of its own rules, not a pulse the app starts.
    public Task<ChannelMask> PulseAsync(ChannelMask relays, TimeSpan length, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("This board can't pulse a relay.");
    }

    /// <summary>One <c>PowerOnState</c> for the whole device (<see cref="TasmotaClient.SetPowerOnAsync"/>).</summary>
    public Task SetPowerOnAsync(int relay, PowerOnState state, CancellationToken cancellationToken = default)
    {
        return _client.SetPowerOnAsync(relay, state, cancellationToken);
    }

    /// <summary>
    /// Turns off the timers, rule sets, interlock, pulse timers, buttons and switches behind the rules, one command each
    /// (<see cref="TasmotaClient.TurnOffOwnRulesAsync"/>), and reads them back.
    /// </summary>
    public Task<OwnRulesTurnOff> TurnOffOwnRulesAsync(IReadOnlyCollection<OwnRule> rules, CancellationToken cancellationToken = default)
    {
        return _client.TurnOffOwnRulesAsync(rules, cancellationToken);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        _client.Refresh();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The device's state as a <see cref="BoardState"/>: its relays, their states after a power cut and its own rules (each
    /// null while unknown); no inputs and no analog readings.
    /// </summary>
    public static BoardState ToBoardState(TasmotaState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new BoardState(state.IsConnected, new ChannelMask(state.Relays), ChannelMask.None, state.LastContactUtc, state.Problem, OwnRules: state.OwnRules, PowerOn: state.PowerOn);
    }

    // Only relays the entry has; throws before anything is sent.
    private byte ToMask(ChannelMask relays)
    {
        if (!Capabilities.AllRelays.ContainsAll(relays))
        {
            throw new ArgumentOutOfRangeException(nameof(relays), relays, $"The {_client.Model.Name} has relays 1–{Capabilities.RelayCount} only.");
        }

        return (byte)relays.Bits;
    }

    private void OnStateChanged(object? sender, TasmotaState state)
    {
        Raise(StateChanged, state);
    }

    // Only the power-on states changed: not a change the safety services, which listen to StateChanged, must see.
    private void OnPowerOnChanged(object? sender, TasmotaState state)
    {
        Raise(PowerOnChanged, state);
    }

    // Only the own rules changed: as the power-on states, not a change for the safety services.
    private void OnOwnRulesChanged(object? sender, TasmotaState state)
    {
        Raise(OwnRulesChanged, state);
    }

    // Each subscriber on its own, as for the other boards: one that fails must not keep the state from the others.
    private void Raise(EventHandler<BoardState>? handlers, TasmotaState state)
    {
        if (handlers is null)
        {
            return;
        }

        var boardState = ToBoardState(state);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<BoardState>>())
        {
            try
            {
                handler(this, boardState);
            }
#pragma warning disable CA1031 // A subscriber's bug must not take down the poller or the other subscribers.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.SubscriberFailed(ex);
            }
        }
    }
}
