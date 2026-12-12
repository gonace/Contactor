namespace Contactor.Boards.Tasmota;

/// <summary>
/// One of the device's 16 timers as an answer shows it (<c>PrepShowTimer</c>, <c>xdrv_09_timers.ino</c>): only what the
/// app reads of it.
/// </summary>
/// <param name="Number">Its number, 1 to <see cref="TasmotaApi.MaxTimers"/>.</param>
/// <param name="Enabled">Its <c>Enable</c>: armed.</param>
/// <param name="Output">Its <c>Output</c>, 1 to 16: the relay it switches.</param>
/// <param name="Action">Its <c>Action</c>: 0 off, 1 on, 2 toggle, 3 rule or blink.</param>
public sealed record TasmotaTimer(int Number, bool Enabled, int Output, int Action)
{
    /// <summary>
    /// The relay it switches on a device with <paramref name="relayCount"/> relays: its output, or relay 1 for an output
    /// the device hasn't, as <c>ExecuteCommandPower</c> does with a device number above <c>devices_present</c>.
    /// </summary>
    public int Relay(int relayCount)
    {
        return Output <= relayCount ? Output : 1;
    }
}
