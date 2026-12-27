using System.Globalization;
using System.Net;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// The Tasmota device's requests and answers in plain words, for the app's Debug screen and the simulator alike, e.g.
/// "Turn on relay 3" with "GET /cm?user=…&amp;password=…&amp;cmnd=Power3%20On" below it. The user name and the password
/// never show: <see cref="Redact"/> hides them in a request, and an answer other than 200 or 401 shows only its code,
/// as Tasmota's "not found" page repeats every argument it got, the password too (<c>HandleNotFound</c>).
/// </summary>
public static class TasmotaTraceText
{
    /// <summary>The query parameters that are never shown.</summary>
    private static readonly string[] Hidden = ["user", "password"];

    // Enough for a State answer's start; nobody reads a whole one on a phone.
    private const int MaxShownLength = 200;

    /// <summary>A request target with the user name and the password replaced by "…".</summary>
    public static string Redact(string pathAndQuery)
    {
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        var question = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        if (question < 0)
        {
            return Shorten(Printable(pathAndQuery));
        }

        // Printable before the "…" goes in, which isn't.
        var parameters = pathAndQuery[(question + 1)..].Split('&').Select(pair =>
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? pair : pair[..equals];
            return Hidden.Contains(Decode(name), StringComparer.OrdinalIgnoreCase) ? $"{Printable(name)}=…" : Printable(pair);
        });
        return Shorten($"{Printable(pathAndQuery[..question])}?{string.Join('&', parameters)}");
    }

    /// <summary>A request as it goes on the wire, the password hidden: "GET /cm?user=…&amp;password=…&amp;cmnd=State".</summary>
    public static string RequestBytes(string pathAndQuery)
    {
        return "GET " + Redact(pathAndQuery);
    }

    /// <summary>
    /// What a command asks for: "Ask for status", "Turn on relay 3", "Ask what the relays do after a power cut", "Set
    /// every relay to off after a power cut", "Ask for the timers", "Turn off timer 3", "Ask for rule set 1", "Turn off
    /// rule set 1", "Ask for the interlock", "Turn off the interlock", "Ask for the pulse timers", "Turn off pulse timer
    /// 2", "Ask which pins are buttons and switches", "Ask whether the buttons are detached", "Detach every button", "Ask
    /// whether the switches are detached", "Detach every switch", "Ask for the switch modes", "Ask for the device's
    /// topics", "Ask whether MQTT is on", "Ask for the full topic", "Ask for the group topics", "Clear the button
    /// topic", "Clear the switch topic"; "Send …" for any other.
    /// </summary>
    public static string Request(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var parts = command.Split(' ', 2);
        var name = parts[0];
        var value = parts.Length > 1 ? parts[1].Trim() : "";
        if (name.Equals(TasmotaApi.State, StringComparison.OrdinalIgnoreCase) && value.Length == 0)
        {
            return "Ask for status";
        }

        if (name.Equals(TasmotaApi.PowerOnStateCommand, StringComparison.OrdinalIgnoreCase))
        {
            return value.Length == 0
                ? "Ask what the relays do after a power cut"
                : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    ? $"Set after a power cut: every relay {PowerOnName(number)}"
                    : $"Send {Shorten(Printable(command))}";
        }

        if (name.Equals(TasmotaApi.TimersCommand, StringComparison.OrdinalIgnoreCase) && value.Length == 0)
        {
            return "Ask for the timers";
        }

        if (name.StartsWith(TasmotaApi.TimerKey, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(TasmotaApi.TimerKey.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var timer)
            && timer is >= 1 and <= TasmotaApi.MaxTimers
            && command == TasmotaApi.TimerOff(timer))
        {
            return string.Create(CultureInfo.InvariantCulture, $"Turn off timer {timer}");
        }

        if (name.StartsWith(TasmotaApi.RuleCommand, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(TasmotaApi.RuleCommand.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var set)
            && set is >= 1 and <= TasmotaApi.MaxRuleSets)
        {
            if (value.Length == 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"Ask for rule set {set}");
            }

            if (command == TasmotaApi.RuleSetOff(set))
            {
                return string.Create(CultureInfo.InvariantCulture, $"Turn off rule set {set}");
            }
        }

        if (name.Equals(TasmotaApi.InterlockCommand, StringComparison.OrdinalIgnoreCase) && value.Length == 0)
        {
            return "Ask for the interlock";
        }

        if (command == TasmotaApi.InterlockOff)
        {
            return "Turn off the interlock";
        }

        if (name.Equals(TasmotaApi.PulseTimeCommand, StringComparison.OrdinalIgnoreCase) && value.Length == 0)
        {
            return "Ask for the pulse timers";
        }

        if (name.StartsWith(TasmotaApi.PulseTimeCommand, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(TasmotaApi.PulseTimeCommand.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var pulse)
            && pulse >= 1
            && command == TasmotaApi.PulseTimeOff(pulse))
        {
            return string.Create(CultureInfo.InvariantCulture, $"Turn off pulse timer {pulse}");
        }

        switch (command)
        {
            case TasmotaApi.GpioCommand:
                return "Ask which pins are buttons and switches";
            case TasmotaApi.ButtonsOff:
                return "Detach every button";
            case TasmotaApi.SwitchesOff:
                return "Detach every switch";
            case TasmotaApi.SwitchModesCommand:
                return "Ask for the switch modes";
            case TasmotaApi.StatusCommand:
                return "Ask for the device's topics";
            case TasmotaApi.FullTopicCommand:
                return "Ask for the full topic";
            case TasmotaApi.GroupTopicCommand:
                return "Ask for the group topics";
            case TasmotaApi.ButtonTopicOff:
                return "Clear the button topic";
            case TasmotaApi.SwitchTopicOff:
                return "Clear the switch topic";
            case TasmotaApi.ShutterRelayCommand:
                return "Ask for the shutters' relays";
            default:
                break;
        }

        if (name.StartsWith("ShutterButton", StringComparison.OrdinalIgnoreCase)
            && value.Length == 0
            && int.TryParse(name.AsSpan("ShutterButton".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var shutter)
            && shutter >= 1 && shutter <= TasmotaApi.MaxShutters)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Ask for shutter {shutter}'s buttons");
        }

        if (command == TasmotaApi.SetOption(TasmotaApi.ButtonsDetachedOption))
        {
            return "Ask whether the buttons are detached";
        }

        if (command == TasmotaApi.SetOption(TasmotaApi.SwitchesDetachedOption))
        {
            return "Ask whether the switches are detached";
        }

        if (command == TasmotaApi.SetOption(TasmotaApi.MqttOption))
        {
            return "Ask whether MQTT is on";
        }

        if (name.StartsWith("Power", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var relay)
            && relay > 0
            && (value.Equals("On", StringComparison.OrdinalIgnoreCase) || value.Equals("Off", StringComparison.OrdinalIgnoreCase)))
        {
            return string.Create(CultureInfo.InvariantCulture, $"Turn {value.ToLowerInvariant()} relay {relay}");
        }

        return $"Send {Shorten(Printable(command))}";
    }

    /// <summary>"Status: relay 1 and 3 on", "Status: all off".</summary>
    public static string Status(TasmotaStatus status, int relayCount)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.Relays == 0 ? "Status: all off" : $"Status: {Channels(status.Relays, relayCount)} on";
    }

    /// <summary>"Relay 3 on", or "Relay 3 stayed off" when the device answered with the other state.</summary>
    public static string Switched(int relay, bool asked, bool now)
    {
        return asked == now
            ? string.Create(CultureInfo.InvariantCulture, $"Relay {relay} {(now ? "on" : "off")}")
            : string.Create(CultureInfo.InvariantCulture, $"Relay {relay} stayed {(now ? "on" : "off")}");
    }

    /// <summary>"Every relay after a power cut: as before (PowerOnState 3)"; "unknown" when it wasn't read.</summary>
    public static string PowerOnRead(int? value)
    {
        return value is { } number
            ? string.Create(CultureInfo.InvariantCulture, $"Every relay after a power cut: {PowerOnName(number)} (PowerOnState {number})")
            : "Every relay after a power cut: unknown";
    }

    /// <summary>
    /// The timers read: "Timers: timer 1 switches relay 1, timer 4 relay 2", "Timers: none armed", "Timers: all off
    /// (Timers 0)", "Timers: none in this firmware"; "Timers: unknown" when they weren't read.
    /// </summary>
    public static string TimersRead(TasmotaTimers? timers, int relayCount)
    {
        if (timers is null)
        {
            return "Timers: unknown";
        }

        if (ReferenceEquals(timers, TasmotaTimers.None))
        {
            return "Timers: none in this firmware";
        }

        if (!timers.Enabled)
        {
            return "Timers: all off (Timers 0)";
        }

        var armed = timers.Timers.Where(t => t.Enabled).ToList();
        if (armed.Count == 0)
        {
            return "Timers: none armed";
        }

        var first = armed[0];
        var rest = armed.Skip(1).Select(t => string.Create(CultureInfo.InvariantCulture, $"timer {t.Number} relay {t.Relay(relayCount)}"));
        return string.Join(", ", rest.Prepend(string.Create(CultureInfo.InvariantCulture, $"Timers: timer {first.Number} switches relay {first.Relay(relayCount)}")));
    }

    /// <summary>"Timer 3 off": the device disarmed it.</summary>
    public static string TimerOff(int timer)
    {
        return string.Create(CultureInfo.InvariantCulture, $"Timer {timer} off");
    }

    /// <summary>"Rules: none in this firmware": <c>Rule1</c> is an unknown command (no <c>USE_RULES</c>).</summary>
    public const string NoRules = "Rules: none in this firmware";

    /// <summary>
    /// A rule set read: "Rule set 1: on, 42 characters", "Rule set 1: on, empty", "Rule set 1: off"; "Rule set 1: unknown"
    /// when it wasn't read. Never its rules' text.
    /// </summary>
    public static string RuleSetRead(int number, TasmotaRuleSet? set)
    {
        return set switch
        {
            null => string.Create(CultureInfo.InvariantCulture, $"Rule set {number}: unknown"),
            { Enabled: false } => string.Create(CultureInfo.InvariantCulture, $"Rule set {number}: off"),
            { Length: 0 } => string.Create(CultureInfo.InvariantCulture, $"Rule set {number}: on, empty"),
            _ => string.Create(CultureInfo.InvariantCulture, $"Rule set {number}: on, {set.Length} characters"),
        };
    }

    /// <summary>"Rule set 1 off": the device turned it off.</summary>
    public static string RuleSetOff(int number)
    {
        return string.Create(CultureInfo.InvariantCulture, $"Rule set {number} off");
    }

    /// <summary>
    /// The interlock read: "Interlock: on, groups 1,2 3,4", "Interlock: off", "Interlock: not asked, fewer than two
    /// relays"; "Interlock: unknown" when it wasn't read.
    /// </summary>
    public static string InterlockRead(TasmotaInterlock? interlock)
    {
        if (interlock is null)
        {
            return "Interlock: unknown";
        }

        if (ReferenceEquals(interlock, TasmotaInterlock.None))
        {
            return "Interlock: not asked, fewer than two relays";
        }

        var groups = string.Join(' ', interlock.Groups.Select(g => string.Join(',', g.Select(r => r.ToString(CultureInfo.InvariantCulture)))));
        return interlock.Enabled ? $"Interlock: on, groups {groups}" : "Interlock: off";
    }

    /// <summary>"Interlock off": the device turned it off.</summary>
    public const string InterlockOff = "Interlock off";

    /// <summary>
    /// The pulse timers read, for the relays: "Pulse timers: relay 1 1.5 s, relay 2 60 s", "Pulse timers: none set";
    /// "Pulse timers: unknown" when they weren't read.
    /// </summary>
    public static string PulseTimesRead(IReadOnlyList<int>? times, int relayCount)
    {
        if (times is null)
        {
            return "Pulse timers: unknown";
        }

        if (times.Count == 0)
        {
            return "Pulse timers: none set";
        }

        List<string> set = [.. Enumerable.Range(1, relayCount)
            .Select(r => (Relay: r, Time: times[TasmotaApi.PulseTimer(r, times.Count) - 1]))
            .Where(p => p.Time > 0)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"relay {p.Relay} {Seconds(p.Time)}"))];
        return set.Count == 0 ? "Pulse timers: none set" : "Pulse timers: " + string.Join(", ", set);
    }

    /// <summary>"Pulse timer 2 off": the device turned it off.</summary>
    public static string PulseTimeOff(int timer)
    {
        return string.Create(CultureInfo.InvariantCulture, $"Pulse timer {timer} off");
    }

    /// <summary>
    /// The buttons and switches on the pins: "Buttons and switches: button 1, switch 1 and 2", "Buttons and switches:
    /// none on the pins"; "Buttons and switches: unknown" when they weren't read.
    /// </summary>
    public static string InputsRead(IReadOnlyList<TasmotaInput>? inputs)
    {
        if (inputs is null)
        {
            return "Buttons and switches: unknown";
        }

        if (inputs.Count == 0)
        {
            return "Buttons and switches: none on the pins";
        }

        var parts = new[] { (TasmotaInputKind.Button, "button"), (TasmotaInputKind.Switch, "switch") }
            .Select(k => (Name: k.Item2, Numbers: inputs.Where(i => i.Kind == k.Item1).Select(i => i.Number.ToString(CultureInfo.InvariantCulture)).ToList()))
            .Where(k => k.Numbers.Count > 0)
            .Select(k => k.Numbers.Count == 1 ? $"{k.Name} {k.Numbers[0]}" : $"{k.Name} {string.Join(", ", k.Numbers[..^1])} and {k.Numbers[^1]}");
        return "Buttons and switches: " + string.Join(", ", parts);
    }

    /// <summary>"Buttons: detached (SetOption73 1)" or "Buttons: switch their relays (SetOption73 0)".</summary>
    public static string ButtonsRead(bool detached)
    {
        return detached ? "Buttons: detached (SetOption73 1)" : "Buttons: switch their relays (SetOption73 0)";
    }

    /// <summary>"Switches: detached (SetOption114 1)" or "Switches: switch their relays (SetOption114 0)".</summary>
    public static string SwitchesRead(bool detached)
    {
        return detached ? "Switches: detached (SetOption114 1)" : "Switches: switch their relays (SetOption114 0)";
    }

    /// <summary>The modes of the switches on the pins: "Switch modes: switch 1 SwitchMode 1, switch 2 SwitchMode 15".</summary>
    public static string SwitchModesRead(IReadOnlyList<int> modes, IReadOnlyList<int> switches)
    {
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(switches);
        return "Switch modes: " + string.Join(", ", switches.Select(n => n - 1 < modes.Count
            ? string.Create(CultureInfo.InvariantCulture, $"switch {n} SwitchMode {modes[n - 1]}")
            : string.Create(CultureInfo.InvariantCulture, $"switch {n} not named")));
    }

    /// <summary>"Buttons detached": the device took <c>SetOption73 1</c>.</summary>
    public const string ButtonsOff = "Buttons detached";

    /// <summary>"Switches detached": the device took <c>SetOption114 1</c>.</summary>
    public const string SwitchesOff = "Switches detached";

    /// <summary>"Button topic cleared": the device took <c>ButtonTopic 0</c>.</summary>
    public const string ButtonTopicOff = "Button topic cleared";

    /// <summary>"Switch topic cleared": the device took <c>SwitchTopic 0</c>.</summary>
    public const string SwitchTopicOff = "Switch topic cleared";

    /// <summary>
    /// The topics as read: "Topics: button topic tasmota_5A1B2C reaches the device, no switch topic", "Topics: button
    /// topic livingroom doesn't reach the device", "Topics: button topic tasmota_5A1B2C, MQTT off", "Topics: none set".
    /// A topic isn't a secret; it shows printable and cut short, as an answer does.
    /// </summary>
    public static string TopicsRead(TasmotaTopics topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        List<string> parts = [];
        foreach (var (name, topic) in new[] { ("button topic", topics.ButtonTopic), ("switch topic", topics.SwitchTopic) })
        {
            if (TasmotaTopics.IsSet(topic))
            {
                var reach = topics.Mqtt != true ? "" : topics.Reaches(topic) ? " reaches the device" : " doesn't reach the device";
                parts.Add($"{name} {Shown(topic)}{reach}");
            }
        }

        if (parts.Count == 0)
        {
            return "Topics: none set";
        }

        return "Topics: " + string.Join(", ", parts) + (topics.Mqtt == false ? ", MQTT off" : "");
    }

    /// <summary>
    /// The shutters as read: "Shutters: none", "Shutters: 1 on relays 3 and 4 with button 1 (every shutter)", "Shutters:
    /// 1 on relays 1 and 2 with buttons 1 and 2, 2 on relays 3 and 4 without buttons".
    /// </summary>
    public static string ShuttersRead(TasmotaShutters shutters)
    {
        ArgumentNullException.ThrowIfNull(shutters);
        if (shutters.Shutters.Count == 0)
        {
            return "Shutters: none";
        }

        return "Shutters: " + string.Join(", ", shutters.Shutters.Select(s =>
        {
            var relays = string.Create(CultureInfo.InvariantCulture, $"{s.Number} on relays {s.StartRelay} and {s.StartRelay + 1}");
            if (s.Buttons.Count == 0)
            {
                return relays + " without buttons";
            }

            var numbers = s.Buttons.Select(b => b.Button.ToString(CultureInfo.InvariantCulture) + (b.AllShutters ? " (every shutter)" : "")).ToList();
            var list = numbers.Count == 1 ? numbers[0] : string.Join(", ", numbers.Take(numbers.Count - 1)) + " and " + numbers[^1];
            return $"{relays} with {(numbers.Count == 1 ? "button" : "buttons")} {list}";
        }));
    }

    // A PulseTime setting as time: 1 to 111 in tenths of a second, from 112 in seconds less 100 (docs, PulseTime).
    private static string Seconds(int time)
    {
        return time <= 111
            ? string.Create(CultureInfo.InvariantCulture, $"{time / 10.0:0.#} s")
            : string.Create(CultureInfo.InvariantCulture, $"{time - 100} s");
    }

    /// <summary>
    /// An answer as text: "200 {…}" or "401 {…}", anything unprintable as "·" and cut after 200 characters; only the code
    /// for any other, whose page may repeat the password.
    /// </summary>
    public static string Answer(int statusCode, string? body)
    {
        var code = statusCode.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(body) || statusCode is not ((int)HttpStatusCode.OK or (int)HttpStatusCode.Unauthorized))
        {
            return code;
        }

        return $"{code} {Shorten(Printable(body))}";
    }

    /// <summary>"all", "relay 3" or "relay 1, 3 and 4".</summary>
    public static string Channels(byte mask, int count)
    {
        if (mask == (1 << count) - 1)
        {
            return "all";
        }

        var relays = Enumerable.Range(1, count)
            .Where(relay => (mask & (1 << (relay - 1))) != 0)
            .Select(relay => relay.ToString(CultureInfo.InvariantCulture))
            .ToList();
        return relays.Count switch
        {
            0 => "no relays",
            1 => $"relay {relays[0]}",
            _ => $"relay {string.Join(", ", relays[..^1])} and {relays[^1]}",
        };
    }

    /// <summary>The text with every character outside printable ASCII as "·".</summary>
    public static string Printable(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new string([.. text.Select(c => c is >= ' ' and <= '~' ? c : '·')]);
    }

    // A PowerOnState value in words: those the app sets as it names them, the others as the docs do.
    private static string PowerOnName(int value)
    {
        return value switch
        {
            TasmotaApi.PowerOnOff => "off",
            TasmotaApi.PowerOnSaved => "as before",
            TasmotaApi.PowerOnOn => "on",
            TasmotaApi.PowerOnToggle => "the opposite of before",
            TasmotaApi.PowerOnAlwaysOn => "on, with no control",
            TasmotaApi.PowerOnPulseTimeOn => "on after PulseTime",
            _ => "unknown",
        };
    }

    // A query parameter's name as the device reads it ("%70assword" is "password"); the name as it is when it can't be.
    private static string Decode(string name)
    {
        try
        {
            return Uri.UnescapeDataString(name);
        }
        catch (UriFormatException)
        {
            return name;
        }
    }

    /// <summary>A value from an answer, for a message: anything unprintable as "·", cut after 200 characters.</summary>
    public static string Shown(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Shorten(Printable(text));
    }

    private static string Shorten(string text)
    {
        return text.Length <= MaxShownLength ? text : text[..MaxShownLength] + "…";
    }
}
