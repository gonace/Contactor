using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// The relays' states in an answer: how many relays it names, which of them are on, and whether its keys have numbers
/// (<c>POWER1</c>) or not (<c>POWER</c>, a device with one relay and <c>SetOption26</c> 0).
/// </summary>
/// <param name="Count">How many relays the answer names: <c>POWER1</c> to <c>POWER&lt;Count&gt;</c>, or 1 for <c>POWER</c>.</param>
/// <param name="On">Bit per relay, bit 0 = relay 1: 1 for <c>"ON"</c>.</param>
/// <param name="Indexed">Whether the keys have numbers.</param>
/// <param name="Light">
/// Whether the answer has a light's state (<c>ResponseLightState</c>, <c>xdrv_04_light.ino</c>): <c>Dimmer</c>,
/// <c>Dimmer1</c> or <c>Channel&lt;x&gt;</c>. A light is one of the <c>POWER</c> keys.
/// </param>
public readonly record struct TasmotaPowers(int Count, ulong On, bool Indexed, bool Light = false);

/// <summary>
/// Reads the device's answers to <c>/cm</c> (<see cref="TasmotaApi"/>). <c>/cm</c> answers with every JSON line the
/// command logged, each without its braces, joined with commas into one object (<c>HandleHttpCommand</c>), so an answer
/// may hold a key twice, e.g. <c>State</c> with <c>SetOption59</c>: a key twice with the same value is taken once, and
/// twice with two values is an answer the app can't read. Only the top level is read.
/// </summary>
public static partial class TasmotaJson
{
    // A State answer is flat but for "Wifi"; nothing the app reads is deeper.
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 8 };

    // More POWER keys than any Tasmota device has (MAX_RELAYS is 32 on an ESP32, tasmota.h): an answer that names more
    // isn't one the app reads.
    private const int MaxPowerKeys = 64;

    // More pins than any chip Tasmota runs on has (MAX_GPIO_PIN is at most 62, tasmota_template.h), and more switch modes
    // than MAX_SWITCHES_SET (32, tasmota.h): an answer with more isn't one the app reads.
    private const int MaxPins = 64;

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
        var light = HasLight(root);
        if (powers.Count == 0)
        {
            return new TasmotaPowers(0, 0, Indexed: true, light);
        }

        if (powers.ContainsKey(0))
        {
            return powers.Count == 1
                ? new TasmotaPowers(1, powers[0] ? 1UL : 0UL, Indexed: false, light)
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

        return new TasmotaPowers(count, on, Indexed: true, light);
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
    /// Rule set <paramref name="number"/> in the answer to <c>Rule&lt;x&gt;</c>, <c>{"Rule1":{"State":"ON","Once":"OFF",
    /// "StopOnError":"OFF","Length":42,"Free":469,"Rules":"…"}}</c> (<c>CmndRule</c>): its <c>State</c> and its
    /// <c>Length</c>; the rules' text isn't read. Null when the answer doesn't name it as a rule set, e.g.
    /// <c>{"Command":"Unknown",…}</c> from a firmware without rules (<see cref="IsUnknownCommand"/>). Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, a <c>State</c> other than
    /// <c>"ON"</c> or <c>"OFF"</c>, or a <c>Length</c> that isn't a whole number from 0.
    /// </summary>
    public static TasmotaRuleSet? ReadRuleSet(ReadOnlySpan<byte> body, int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, TasmotaApi.MaxRuleSets);
        using var document = Parse(body);
        var key = TasmotaApi.RuleSet(number);
        if (Single(document.RootElement, key) is not { ValueKind: JsonValueKind.Object } set)
        {
            return null;
        }

        var what = string.Create(CultureInfo.InvariantCulture, $"rule set {number}");
        var enabled = OnOff(Single(set, TasmotaApi.RuleStateKey), what);
        var length = Single(set, TasmotaApi.RuleLengthKey) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) && result >= 0
            ? result
            : throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's rule set {number} has no Length the app can read."));
        return new TasmotaRuleSet(number, enabled, length);
    }

    /// <summary>
    /// The interlock in the answer to <c>Interlock</c>, <c>{"Interlock":"ON","Groups":"1,2 3,4"}</c>
    /// (<c>CmndInterlock</c>): on or off, and each group's relays, the groups split by spaces and the relays by commas.
    /// Without <c>Groups</c>, none. Null when the answer doesn't name it, e.g. <c>{"Command":"Error",…}</c>. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, a value other than <c>"ON"</c> or
    /// <c>"OFF"</c>, or a group the app can't read.
    /// </summary>
    public static TasmotaInterlock? ReadInterlock(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        var root = document.RootElement;
        if (Single(root, TasmotaApi.InterlockCommand) is not { } state)
        {
            return null;
        }

        var enabled = OnOff(state, "interlock");
        List<IReadOnlyList<int>> groups = [];
        if (Single(root, TasmotaApi.InterlockGroupsKey) is { } text)
        {
            if (text.ValueKind != JsonValueKind.String)
            {
                throw new TasmotaProtocolException("The device's interlock groups aren't text.");
            }

            foreach (var group in (text.GetString() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                List<int> relays = [];
                foreach (var relay in group.Split(','))
                {
                    relays.Add(int.TryParse(relay, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= MaxPowerKeys
                        ? number
                        : throw new TasmotaProtocolException($"The device names an interlock group the app can't read: {TasmotaTraceText.Shown(group)}."));
                }

                groups.Add(relays);
            }
        }

        return new TasmotaInterlock(enabled, groups);
    }

    /// <summary>
    /// Every pulse timer's setting in the answer to <c>PulseTime</c>, <c>{"PulseTime":{"Set":[0,…],"Remaining":[0,…]}}</c>
    /// (<c>CmndPulsetime</c>): its <c>Set</c>, by number. Null when the answer doesn't name them, e.g.
    /// <c>{"Command":"Error",…}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object,
    /// or a <c>Set</c> that isn't a list of 1 to 64 whole numbers from 0 to 65535.
    /// </summary>
    public static IReadOnlyList<int>? ReadPulseTimes(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        if (Single(document.RootElement, TasmotaApi.PulseTimeCommand) is not { ValueKind: JsonValueKind.Object } pulse)
        {
            return null;
        }

        if (Single(pulse, TasmotaApi.PulseTimeSetKey) is not { ValueKind: JsonValueKind.Array } set
            || set.GetArrayLength() is < 1 or > MaxPowerKeys)
        {
            throw new TasmotaProtocolException("The device's answer to PulseTime has no list of settings the app can read.");
        }

        List<int> times = [];
        foreach (var value in set.EnumerateArray())
        {
            times.Add(PulseTime(value));
        }

        return times;
    }

    /// <summary>
    /// Pulse timer <paramref name="number"/>'s setting in the answer to <c>PulseTime&lt;x&gt; 0</c>,
    /// <c>{"PulseTime1":{"Set":0,"Remaining":0}}</c> (<c>CmndPulsetime</c>); null when the answer doesn't name it, e.g.
    /// <c>{"Command":"Error",…}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object,
    /// or a <c>Set</c> that isn't a whole number from 0 to 65535.
    /// </summary>
    public static int? ReadPulseTime(ReadOnlySpan<byte> body, int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        using var document = Parse(body);
        var key = string.Create(CultureInfo.InvariantCulture, $"{TasmotaApi.PulseTimeCommand}{number}");
        if (Single(document.RootElement, key) is not { ValueKind: JsonValueKind.Object } pulse)
        {
            return null;
        }

        return Single(pulse, TasmotaApi.PulseTimeSetKey) is { } value
            ? PulseTime(value)
            : throw new TasmotaProtocolException(string.Create(CultureInfo.InvariantCulture, $"The device's pulse timer {number} has no Set."));
    }

    /// <summary>
    /// The buttons and switches on the pins in the answer to <c>Gpio 255</c>, <c>{"GPIO0":{"Button1":32},"GPIO1":
    /// {"None":0},…}</c> (<c>CmndGpio</c>): each pin's one function, by its number (<see cref="TasmotaApi.GpioInput"/>),
    /// on an ESP32 when a pin from <see cref="TasmotaApi.FirstEsp32Pin"/> up is named. Each button and switch once, in
    /// order. Null when the answer names no pin, e.g. <c>{"Command":"Error",…}</c>. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, a pin whose value isn't an object
    /// with one function and a whole number from 0 to 65535, or more pins than a chip has.
    /// </summary>
    public static IReadOnlyList<TasmotaInput>? ReadGpio(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        List<(int Pin, int Code)> pins = [];
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!property.Name.StartsWith(TasmotaApi.GpioKey, StringComparison.Ordinal)
                || property.Name.Length == TasmotaApi.GpioKey.Length
                || !int.TryParse(property.Name.AsSpan(TasmotaApi.GpioKey.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var pin))
            {
                continue;
            }

            if (pin > MaxPins || pins.Count >= MaxPins)
            {
                throw new TasmotaProtocolException("The device's answer to Gpio names more pins than a chip has.");
            }

            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                throw new TasmotaProtocolException($"The device names a pin's function in a way the app can't read: {TasmotaTraceText.Shown(property.Value.GetRawText())}.");
            }

            int? code = null;
            foreach (var function in property.Value.EnumerateObject())
            {
                code = code is null && function.Value.ValueKind == JsonValueKind.Number && function.Value.TryGetInt32(out var number) && number is >= 0 and <= ushort.MaxValue
                    ? number
                    : throw new TasmotaProtocolException($"The device names a pin's function in a way the app can't read: {TasmotaTraceText.Shown(property.Value.GetRawText())}.");
            }

            pins.Add((pin, code ?? throw new TasmotaProtocolException($"The device names pin {pin.ToString(CultureInfo.InvariantCulture)} without a function.")));
        }

        if (pins.Count == 0)
        {
            return null;
        }

        var esp32 = pins.Exists(p => p.Pin >= TasmotaApi.FirstEsp32Pin);
        return [.. pins
            .Select(p => TasmotaApi.GpioInput(p.Code, esp32))
            .OfType<TasmotaInput>()
            .Distinct()
            .OrderBy(i => i.Kind)
            .ThenBy(i => i.Number)];
    }

    /// <summary>
    /// Whether <c>SetOption&lt;x&gt;</c> <paramref name="option"/> is on in its answer, <c>{"SetOption73":"OFF"}</c>
    /// (<c>CmndSetoptionBase</c>, <c>GetStateText</c>); null when the answer doesn't name it, e.g.
    /// <c>{"Command":"Error",…}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON
    /// object, or a value other than <c>"ON"</c> or <c>"OFF"</c>.
    /// </summary>
    public static bool? ReadOption(ReadOnlySpan<byte> body, int option)
    {
        using var document = Parse(body);
        var key = TasmotaApi.SetOption(option);
        return Single(document.RootElement, key) is { } value ? OnOff(value, key) : null;
    }

    /// <summary>
    /// Every switch's <c>SwitchMode</c> in the answer to <c>SwitchMode0</c>, <c>{"SwitchMode":[0,0,…]}</c>
    /// (<c>CmndSwitchMode</c>), by number. Null when the answer doesn't name them, e.g. <c>{"Command":"Error",…}</c>.
    /// Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, or a list that isn't 1 to
    /// 64 whole numbers from 0 to 255 (<c>Settings-&gt;switchmode</c> is one byte each).
    /// </summary>
    public static IReadOnlyList<int>? ReadSwitchModes(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        if (Single(document.RootElement, TasmotaApi.SwitchModeKey) is not { } modes)
        {
            return null;
        }

        if (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() is < 1 or > MaxPins)
        {
            throw new TasmotaProtocolException("The device's answer to SwitchMode0 has no list of modes the app can read.");
        }

        List<int> list = [];
        foreach (var value in modes.EnumerateArray())
        {
            list.Add(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var mode) && mode is >= 0 and <= byte.MaxValue
                ? mode
                : throw new TasmotaProtocolException("The device names a switch mode the app can't read."));
        }

        return list;
    }

    /// <summary>
    /// The topics in a <c>Status</c> answer (<c>CmndStatus</c> without a value):
    /// <c>{"Status":{…,"Topic":"tasmota_5A1B2C","ButtonTopic":"0",…,"SwitchTopic":"0",…}}</c>, each a string, possibly
    /// empty. Null when the answer has no <c>Status</c> object, e.g. <c>{"Command":"Error",…}</c>. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, or a <c>Status</c> without the three
    /// as strings.
    /// </summary>
    public static (string Topic, string ButtonTopic, string SwitchTopic)? ReadStatusTopics(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        if (Single(document.RootElement, TasmotaApi.StatusKey) is not { ValueKind: JsonValueKind.Object } status)
        {
            return null;
        }

        return (Text(status, TasmotaApi.TopicKey), Text(status, TasmotaApi.ButtonTopicKey), Text(status, TasmotaApi.SwitchTopicKey));

        static string Text(JsonElement status, string key)
        {
            return Single(status, key) is { ValueKind: JsonValueKind.String } value
                ? value.GetString() ?? ""
                : throw new TasmotaProtocolException($"The device's Status has no {key} the app can read.");
        }
    }

    /// <summary>
    /// The text an answer names under <paramref name="key"/> at the top level, e.g. <c>{"FullTopic":"%prefix%/%topic%/"}</c>
    /// or <c>{"ButtonTopic":""}</c> (<c>ResponseCmndChar</c>). Null when the answer doesn't name it, e.g.
    /// <c>{"Command":"Error",…}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object,
    /// or a value that isn't a string.
    /// </summary>
    public static string? ReadText(ReadOnlySpan<byte> body, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        using var document = Parse(body);
        return Single(document.RootElement, key) switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } value => value.GetString() ?? "",
            _ => throw new TasmotaProtocolException($"The device names its {key} in a way the app can't read."),
        };
    }

    /// <summary>
    /// The group topics in the answer to <c>GroupTopic</c>,
    /// <c>{"GroupTopic1":"tasmotas","GroupTopic2":"","GroupTopic3":"","GroupTopic4":""}</c> (<c>ResponseCmndAll</c>):
    /// <c>GroupTopic1</c> to <c>GroupTopic4</c>, one left out being <c>""</c>. Null when the answer has no
    /// <c>GroupTopic1</c>, e.g. <c>{"Command":"Error",…}</c>. Throws <see cref="TasmotaProtocolException"/> for an answer
    /// that isn't a JSON object, or a value that isn't a string.
    /// </summary>
    public static IReadOnlyList<string>? ReadGroupTopics(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        List<string> topics = [];
        for (var number = 1; number <= TasmotaApi.MaxGroupTopics; number++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{TasmotaApi.GroupTopicCommand}{number}");
            switch (Single(document.RootElement, key))
            {
                case null when number == 1:
                    return null;
                case null:
                    topics.Add("");
                    break;
                case { ValueKind: JsonValueKind.String } value:
                    topics.Add(value.GetString() ?? "");
                    break;
                default:
                    throw new TasmotaProtocolException($"The device names its {key} in a way the app can't read.");
            }
        }

        return topics;
    }

    /// <summary>
    /// The shutters' start relays in the answer to <c>ShutterRelay</c>, <c>{"ShutterRelay1":1,"ShutterRelay2":3}</c>
    /// (<c>CmndShutterRelay</c>), by shutter number from 1: up to the first left out or 0, as the driver counts its
    /// shutters, at most <see cref="TasmotaApi.MaxShutters"/>. Empty for <c>{}</c> and for
    /// <c>{"Command":"Unknown",…}</c>, a device whose shutter driver doesn't run. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, or a start relay that isn't a whole
    /// number from 0 to 32, or <c>{"Command":"Error",…}</c>.
    /// </summary>
    public static IReadOnlyList<int> ReadShutterRelays(ReadOnlySpan<byte> body)
    {
        switch (ReadRefusal(body))
        {
            case "Unknown":
                return [];
            case "Error":
                throw new TasmotaProtocolException("The device didn't answer which relays its shutters use.");
        }

        using var document = Parse(body);
        List<int> relays = [];
        for (var number = 1; number <= TasmotaApi.MaxShutters; number++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{TasmotaApi.ShutterRelayCommand}{number}");
            if (Single(document.RootElement, key) is not { } value)
            {
                break;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var relay) || relay < 0 || relay > 32)
            {
                throw new TasmotaProtocolException($"The device names its {key} in a way the app can't read.");
            }

            if (relay == 0)
            {
                break;
            }

            relays.Add(relay);
        }

        return relays;
    }

    /// <summary>
    /// A shutter's buttons in the answer to <c>ShutterButton&lt;x&gt;</c>, <c>{"ShutterButton1":"1 100 50 74 100 - - - 1 1"}</c>
    /// (<c>CmndShutterButton</c>): <c>-</c> for none, otherwise one entry per button joined with <c>|</c>, each
    /// <c>&lt;button&gt; &lt;p1&gt; &lt;p2&gt; &lt;p3&gt; &lt;ph&gt; &lt;m1&gt; &lt;m2&gt; &lt;m3&gt; &lt;mh&gt; &lt;mi&gt;</c>:
    /// the button 1 to 32, four positions (read but not used) and five MQTT flags, <c>1</c> or <c>-</c>; <c>mi</c>, the
    /// last, says a press moves every shutter. Null when the answer doesn't name it, e.g. <c>{"Command":"Error",…}</c>.
    /// Throws <see cref="TasmotaProtocolException"/> for an answer that isn't a JSON object, or a text the app can't read.
    /// </summary>
    public static IReadOnlyList<TasmotaShutterButton>? ReadShutterButtons(ReadOnlySpan<byte> body, int shutter)
    {
        var key = TasmotaApi.ShutterButton(shutter);
        using var document = Parse(body);
        if (Single(document.RootElement, key) is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
        {
            throw new TasmotaProtocolException($"The device names its {key} in a way the app can't read.");
        }

        if (text == "-")
        {
            return [];
        }

        var entries = text.Split('|');
        if (entries.Length > TasmotaApi.MaxShutterButtons)
        {
            throw new TasmotaProtocolException($"The device names more buttons in its {key} than a shutter can have.");
        }

        List<TasmotaShutterButton> buttons = [];
        foreach (var entry in entries)
        {
            var fields = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 10
                || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var button)
                || button < 1 || button > TasmotaApi.MaxShutterButtons
                || !fields.Skip(1).Take(4).All(ShutterPosition().IsMatch)
                || fields.Skip(5).Any(f => f is not ("1" or "-")))
            {
                throw new TasmotaProtocolException($"The device names a button in its {key} in a way the app can't read.");
            }

            buttons.Add(new TasmotaShutterButton(button, AllShutters: fields[9] == "1"));
        }

        return buttons;
    }

    // A shutter button's position as CmndShutterButton writes it: a number, "t" (toggle) or "-" (none); on an ESP32 also
    // a step, "++n" or "--n" (" -%d" with a negative step), and a tilt after "/": "t" (toggle), "++n", "--n" or a number,
    // possibly negative (xdrv_27_esp32_shutter.ino).
    [GeneratedRegex(@"\A(?:-|t|[0-9]{1,3}|\+\+[0-9]{1,3}|--[0-9]{1,3})(?:/(?:t|\+\+[0-9]{1,3}|--[0-9]{1,3}|-?[0-9]{1,3}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ShutterPosition();

    /// <summary>
    /// The device's name in a <c>Status</c> answer (<c>CmndStatus</c> without a value):
    /// <c>{"Status":{"Module":1,"DeviceName":"Tasmota",…}}</c>, its <c>DeviceName</c> as a string, possibly empty. Throws
    /// <see cref="TasmotaProtocolException"/> for an answer that isn't a <c>Status</c> answer: no <c>Status</c> object, or
    /// no <c>DeviceName</c> string in it.
    /// </summary>
    public static string ReadDeviceName(ReadOnlySpan<byte> body)
    {
        using var document = Parse(body);
        if (!document.RootElement.TryGetProperty(TasmotaApi.StatusKey, out var status) || status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty(TasmotaApi.DeviceNameKey, out var name) || name.ValueKind != JsonValueKind.String)
        {
            throw new TasmotaProtocolException("The answer isn't a Tasmota device's Status.");
        }

        return name.GetString() ?? "";
    }

    /// <summary>
    /// Whether the answer is the warning <c>HandleHttpCommand</c> answers a request without the right password with, a
    /// JSON object whose one member is <c>WARNING</c>, a string: <c>{"WARNING":"Need user=&lt;username&gt;&amp;password=&lt;password&gt;"}</c>.
    /// The text is translated with the firmware's language (<c>D_NEED_USER_AND_PASSWORD</c>), the key never
    /// (<c>D_RSLT_WARNING</c>, <c>i18n.h</c>). False for any other answer, also one that isn't JSON.
    /// </summary>
    public static bool IsPasswordWarning(ReadOnlySpan<byte> body)
    {
        try
        {
            using var document = Parse(body);
            var members = document.RootElement.EnumerateObject().ToList();
            return members is [{ Name: TasmotaApi.WarningKey } only] && only.Value.ValueKind == JsonValueKind.String;
        }
        catch (TasmotaProtocolException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the answer is <c>{"Command":"Unknown",…}</c> (<c>CommandHandler</c>): the firmware wasn't built with the
    /// command, e.g. <c>Rule1</c> without <c>USE_RULES</c>. False for any other answer, also one that isn't JSON.
    /// </summary>
    public static bool IsUnknownCommand(ReadOnlySpan<byte> body)
    {
        return ReadRefusal(body) == "Unknown";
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

    // Whether the State answer has a light's state at the top level (ResponseLightState): "Dimmer" or "Dimmer1", or
    // "Channel<x>" with SetOption68 (pwm_multi_channels).
    private static bool HasLight(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "Dimmer" or "Dimmer1")
            {
                return true;
            }

            if (property.Name.StartsWith("Channel", StringComparison.Ordinal)
                && property.Name.Length > "Channel".Length
                && property.Name.AsSpan("Channel".Length).IndexOfAnyExceptInRange('0', '9') < 0)
            {
                return true;
            }
        }

        return false;
    }

    // "ON" or "OFF" (GetStateText's defaults); anything else can't be read.
    private static bool OnOff(JsonElement? value, string what)
    {
        return value is { ValueKind: JsonValueKind.String } text
            ? text.GetString() switch
            {
                TasmotaApi.On => true,
                TasmotaApi.Off => false,
                _ => throw new TasmotaProtocolException($"The device names its {what} on or off in a way the app can't read. Its StateText1 and StateText2 must be OFF and ON."),
            }
            : throw new TasmotaProtocolException($"The device's answer has no state for its {what}.");
    }

    // A pulse timer's setting: a whole number from 0 to 65535 (CmndPulsetime keeps only those).
    private static int PulseTime(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var time) && time is >= 0 and <= TasmotaApi.MaxPulseTime
            ? time
            : throw new TasmotaProtocolException("The device names a pulse time the app can't read.");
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
