namespace Contactor.Boards.Tasmota;

/// <summary>
/// The Tasmota device's traffic as an <see cref="IBoardTraffic"/>: each request, answer and connection step
/// <see cref="TasmotaClient.Traced"/> reports, already in plain words (<see cref="TasmotaTraceText"/>). The polls and
/// the answers that change nothing are routine.
/// </summary>
public sealed class TasmotaTraffic : IBoardTraffic, IDisposable
{
    private readonly TasmotaClient _client;

    public TasmotaTraffic(TasmotaClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _client.Traced += OnTraced;
    }

    public event EventHandler<BoardTraceEntry>? Traced;

    public void Dispose()
    {
        _client.Traced -= OnTraced;
    }

    private void OnTraced(object? sender, BoardTraceEntry entry)
    {
        Traced?.Invoke(this, entry);
    }
}
