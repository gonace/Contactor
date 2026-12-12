using System.Globalization;
using System.Text.Json;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// The relays' states in an answer: how many relays it names, which of them are on, and whether its keys have numbers
/// (<c>POWER1</c>) or not (<c>POWER</c>, a device with one relay and <c>SetOption26</c> 0).
/// </summary>
/// <param name="Count">How many relays the answer names: <c>POWER1</c> to <c>POWER&lt;Count&gt;</c>, or 1 for <c>POWER</c>.</param>
/// <param name="On">Bit per relay, bit 0 = relay 1: 1 for <c>"ON"</c>.</param>
/// <param name="Indexed">Whether the keys have numbers.</param>
public readonly record struct TasmotaPowers(int Count, ulong On, bool Indexed);

/// <summary>
/// Reads the device's answers to <c>/cm</c> (<see cref="TasmotaApi"/>). <c>/cm</c> answers with every JSON line the
/// command logged, each without its braces, joined with commas into one object (<c>HandleHttpCommand</c>), so an answer
/// may hold a key twice, e.g. <c>State</c> with <c>SetOption59</c>: a key twice with the same value is taken once, and
/// twice with two values is an answer the app can't read. Only the top level is read.
/// </summary>
public static class TasmotaJson
{
    // A State answer is flat but for "Wifi"; nothing the app reads is deeper.
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 8 };

    // More POWER keys than any Tasmota device has (MAX_RELAYS is 32 on an ESP32, tasmota.h): an answer that names more
    // isn't one the app reads.
    private const int MaxPowerKeys = 64;

    /// <summary>
    /// The relays in a <c>State</c> answer (<c>MqttShowState</c>): its <c>POWER</c> keys, at the top level. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a <c>State</c> answer (no
    /// <c>UptimeSec</c>), whose keys mix <c>POWER</c> and <c>POWER&lt;x&gt;</c> or leave a number out, or with a value
    /// other than <c>"ON"</c> or <c>"OFF"</c>. A device without relays gives a count of 0.
    /// </summary>
    public static TasmotaPowers ReadState(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty(TasmotaApi.UptimeSecondsKey, out var uptime) || uptime.ValueKind != JsonValueKind.Number)
        {
            throw new TasmotaProtocolException("The device's answer to State isn't what Tasmota sends: it has no UptimeSec.");
        }

        var powers = ReadPowers(root);
        if (powers.Count == 0)
        {
            return new TasmotaPowers(0, 0, Indexed: true);
        }

        if (powers.ContainsKey(0))
        {
            return powers.Count == 1
                ? new TasmotaPowers(1, powers[0] ? 1UL : 0UL, Indexed: false)
                : throw new TasmotaProtocolException("The device's answer to State names its relays both with and without numbers.");
        }

        var count = powers.Keys.Max();
        if (count != powers.Count)
        {
            throw new TasmotaProtocolException("The device's answer to State leaves a relay out.");
        }

        var on = 0UL;
        foreach (var (relay, isOn) in powers)
        {
            if (isOn && relay <= 64)
            {
                on |= 1UL << (relay - 1);
            }
        }

        return new TasmotaPowers(count, on, Indexed: true);
    }

    /// <summary>
    /// The state of <paramref name="relay"/> in the answer to a <c>Power&lt;x&gt;</c> command: <c>{"POWER1":"ON"}</c>, or
    /// <c>{"POWER":"ON"}</c> for relay 1 of a device that names it so (<c>MqttPublishPowerState</c>,
    /// <c>S_JSON_COMMAND_SVALUE</c>). Other relays the answer names (another relay its <c>Interlock</c> turned off) are
    /// left out. Null when the answer doesn't name it, e.g. <c>{"Command":"Error",…}</c>. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, or a value other than
    /// <c>"ON"</c> or <c>"OFF"</c>.
    /// </summary>
    public static bool? ReadPower(ReadOnlySpan<byte> body, int relay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(relay, 1);
        using var document = Parse(body);
        var powers = ReadPowers(document.RootElement);
        if (powers.TryGetValue(relay, out var on))
        {
            return on;
        }

        return relay == 1 && powers.TryGetValue(0, out var only) ? only : null;
    }

    /// <summary>
    /// The value of a <c>PowerOnState</c> answer, <c>{"PowerOnState":3}</c> (<c>ResponseCmndNumber</c>,
    /// <c>S_JSON_COMMAND_NVALUE</c>); null when the answer has none, e.g. <c>{"Command":"Error",…}</c>. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, a value that isn't a whole number,
    /// or the key twice with two values.
    /// </summary>
    public static int? ReadPowerOnState(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        int? value = null;
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Name != TasmotaApi.PowerOnStateCommand)
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number))
            {
                throw new TasmotaProtocolException("The device's PowerOnState isn't a whole number.");
            }

            if (value is { } before && before != number)
            {
                throw new TasmotaProtocolException("The device's answer names two values of PowerOnState.");
            }

            value = number;
        }

        return value;
    }

    /// <summary>
    /// The timers in the answer to <c>Timers</c> (<c>CmndTimers</c>): <c>"Timers":"ON"</c> or <c>"OFF"</c>
    /// (<c>GetStateText</c>), and <c>Timer1</c> to <c>Timer16</c>, each <c>PrepShowTimer</c>'s object. <see cref="TasmotaTimers.None"/>
    /// for <c>{"Command":"Unknown",…}</c>, a firmware built without timers. Throws <see cref="TasmotaProtocolException"/>
    /// for any other answer, a timer left out, or a value the app can't read (<see cref="ReadTimer"/>), e.g. a switch
    /// named with another <c>StateText</c>.
    /// </summary>
    public static TasmotaTimers ReadTimers(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        var root = document.RootElement;
        if (Single(root, TasmotaApi.CommandKey) is { ValueKind: JsonValueKind.String } command && command.GetString() == "Unknown")
        {
            return TasmotaTimers.None;
        }

        var enabled = Single(root, TasmotaApi.TimersCommand) is { ValueKind: JsonValueKind.String } state
            ? state.GetString() switch
            {
                TasmotaApi.On => true,
                TasmotaApi.Off => false,
                _ => throw new TasmotaProtocolException("The device names the switch for its timers in a way the app can't read. Its StateText1 and StateText2 must be OFF and ON."),
            }
            : throw new TasmotaProtocolException("The device's answer to Timers has no Timers switch.");

        List<TasmotaTimer> timers = [];
        for (var number = 1; number <= TasmotaApi.MaxTimers; number++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{TasmotaApi.TimerKey}{number}");
            timers.Add(Single(root, key) is { } timer
                ? ReadTimer(timer, number)
                : throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's answer to Timers leaves timer {number} out.")));
        }

        return new TasmotaTimers(enabled, timers);
    }

    /// <summary>
    /// Timer <paramref name="number"/> in the answer to <c>Timer&lt;x&gt; {…}</c>, <c>{"Timer3":{…}}</c> (<c>CmndTimer</c>,
    /// <c>PrepShowTimer</c>); null when the answer doesn't name it as a timer, e.g. <c>{"Command":"Error",…}</c> or
    /// <c>{"Timer3":"Invalid JSON"}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON
    /// object, or a timer whose <c>Enable</c> isn't 0 or 1, whose <c>Output</c> isn't 1 to 16 or whose <c>Action</c> isn't
    /// 0 to 3.
    /// </summary>
    public static TasmotaTimer? ReadTimer(ReadOnlySpan<byte> body, int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, TasmotaApi.MaxTimers);
        using var document = Parse(body);
        var key = string.Create(CultureInfo.InvariantCulture, $"{TasmotaApi.TimerKey}{number}");
        return Single(document.RootElement, key) is { ValueKind: JsonValueKind.Object } timer ? ReadTimer(timer, number) : null;
    }

    /// <summary>
    /// What the device said instead of carrying out a command: <c>"Error"</c> or <c>"Unknown"</c> from
    /// <c>{"Command":"Error","Input":"POWER5 ON"}</c> (<c>CommandHandler</c>), or the text of a
    /// <c>{"WARNING":"…"}</c>; null for neither, or an answer the app can't read. Only printable characters, for a trace.
    /// </summary>
    public static string? ReadRefusal(ReadOnlySpan<byte> body)
    {
        try
        {
            using var document = Parse(body);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name is TasmotaApi.CommandKey or TasmotaApi.WarningKey && property.Value.ValueKind == JsonValueKind.String)
                {
                    return TasmotaTraceText.Printable(property.Value.GetString() ?? "");
                }
            }
        }
        catch (TasmotaProtocolException)
        {
            // Not JSON: no refusal to read.
        }

        return null;
    }

    // Every POWER key at the top level, by relay: 0 for "POWER" without a number. A key twice with two values, a number
    // the app can't read, or a value other than "ON" or "OFF" can't be read.
    private static Dictionary<int, bool> ReadPowers(JsonElement root)
    {
        Dictionary<int, bool> powers = [];
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.StartsWith("POWER", StringComparison.Ordinal))
            {
                continue;
            }

            var number = property.Name.AsSpan(5);
            int relay;
            if (number.IsEmpty)
            {
                relay = 0;
            }
            else if (number[0] == '0' || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out relay))
            {
                // Another key that starts so, e.g. "POWERX": not a relay's state.
                continue;
            }

            if (relay > MaxPowerKeys)
            {
                throw new TasmotaProtocolException("The device's answer names more relays than a Tasmota device has.");
            }

            var on = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            var isOn = on switch
            {
                TasmotaApi.On => true,
                TasmotaApi.Off => false,
                _ => throw new TasmotaProtocolException($"The device names a relay's state in a way the app can't read: {TasmotaTraceText.Shown(property.Value.GetRawText())}. Its StateText1 and StateText2 must be OFF and ON."),
            };
            if (powers.TryGetValue(relay, out var before) && before != isOn)
            {
                throw new TasmotaProtocolException("The device's answer names two states for one relay.");
            }

            powers[relay] = isOn;
        }

        return powers;
    }

    // A timer's object (PrepShowTimer): Enable (xtimer.arm, one bit), Output (xtimer.device + 1, four bits) and Action
    // (xtimer.power, two bits), each a whole number. The other names (Mode, Time, Window, Days, Repeat) aren't read.
    private static TasmotaTimer ReadTimer(JsonElement timer, int number)
    {
        if (timer.ValueKind != JsonValueKind.Object)
        {
            throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's timer {number} isn't one the app can read."));
        }

        var enable = Number(timer, TasmotaApi.TimerEnableKey, 0, 1, number);
        var output = Number(timer, TasmotaApi.TimerOutputKey, 1, TasmotaApi.MaxTimers, number);
        var action = Number(timer, TasmotaApi.TimerActionKey, 0, TasmotaApi.MaxTimerAction, number);
        return new TasmotaTimer(number, enable == 1, output, action);
    }

    private static int Number(JsonElement timer, string name, int min, int max, int number)
    {
        return Single(timer, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) && result >= min && result <= max
            ? result
            : throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's timer {number} has no {name} from {min} to {max}."));
    }

    // The value of a name in an object, or null without it. /cm joins every JSON line a command logged, so a name may
    // come twice: the same value twice is taken once, two values can't be read.
    private static JsonElement? Single(JsonElement element, string name)
    {
        JsonElement? found = null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != name)
            {
                continue;
            }

            if (found is { } before && before.GetRawText() != property.Value.GetRawText())
            {
                throw new TasmotaProtocolException($"The device's answer names two values of {name}.");
            }

            found = property.Value;
        }

        return found;
    }

    private static JsonDocument Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length > TasmotaApi.MaxResponseBytes)
        {
            throw new TasmotaProtocolException($"The device's answer is longer than {TasmotaApi.MaxResponseBytes} bytes.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body.ToArray(), Options);
        }
        catch (JsonException ex)
        {
            throw new TasmotaProtocolException("The device's answer isn't JSON.", ex);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new TasmotaProtocolException("The device's answer isn't a JSON object.");
        }

        return document;
    }
}
