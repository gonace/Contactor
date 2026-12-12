using System.Globalization;
using System.Text.Json;
using Contactor.Boards;
using Contactor.Boards.Shelly;

namespace Contactor.Simulator;

/// <summary>
/// The page's controls for a simulated Shelly's special cases: asking the app to wait (429), its firmware and profile,
/// a refused <c>Switch.Set</c>, each switch's <c>auto_on</c>, <c>auto_off</c>, <c>in_mode</c> and <c>initial_state</c>, and its schedule
/// jobs. Each changes the device at once, as on its own web page, and says so in the traffic. What the page never
/// offers changes nothing.
/// </summary>
public sealed class ShellyControls
{
    /// <summary>The longest firmware version the page takes.</summary>
    public const int MaxFirmwareLength = 32;

    private readonly ShellySimulator _device;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();

    public ShellyControls(ShellySimulator device, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(log);
        _device = device;
        _log = log;
    }

    /// <summary>The profiles the page offers: none (a device with one profile), "switch" and "cover".</summary>
    public static IReadOnlyList<string> Profiles { get; } = ["", "switch", "cover"];

    /// <summary>The <c>in_mode</c> values the docs list: what the switch's input does to its relay.</summary>
    public static IReadOnlyList<string> InputModes { get; } = ["detached", "flip", "follow", "momentary", "activate", "cycle"];

    /// <summary>The <c>initial_state</c> values the docs list.</summary>
    public static IReadOnlyList<string> InitialStates { get; } = [.. ShellyApi.PowerOn.States.Select(ShellyApi.ToInitialState)];

    public int RelayCount => _device.Model.Capabilities.RelayCount;

    /// <summary>
    /// Whether the device has a password. Only then does it ask for the digest, so only then can it ask the app to wait
    /// (429), and only then does the firmware choose the digest's way.
    /// </summary>
    public bool HasPassword => _device.HasLogin;

    /// <summary>Whether every request that needs the password gets 429.</summary>
    public bool Throttle => _device.Throttle;

    public string Firmware => _device.Firmware;

    /// <summary>The profile, or "" for none.</summary>
    public string Profile => _device.Profile ?? "";

    /// <summary>The relays whose <c>Switch.Set</c> the device refuses.</summary>
    public ChannelMask Refused => new(_device.FailRelays);

    /// <summary>The relays with <c>auto_on</c>.</summary>
    public ChannelMask AutoOn => ChannelMask.Of(Enumerable.Range(1, RelayCount).Where(_device.AutoOn));

    /// <summary>The relays with <c>auto_off</c>.</summary>
    public ChannelMask AutoOff => ChannelMask.Of(Enumerable.Range(1, RelayCount).Where(_device.AutoOff));

    public IReadOnlyList<ShellySimulatedSchedule> Schedules => _device.Schedules;

    public string InitialState(int relay)
    {
        return _device.InitialState(relay);
    }

    /// <summary>Makes every request that needs the password get 429; nothing for a device without a password.</summary>
    public void SetThrottle(bool throttle)
    {
        if (!HasPassword)
        {
            return;
        }

        lock (_lock)
        {
            if (_device.Throttle == throttle)
            {
                return;
            }

            _device.Throttle = throttle;
        }

        _log(throttle ? "Asking the app to wait (429) turned on here" : "Asking the app to wait (429) turned off here");
    }

    /// <summary>
    /// Sets the firmware version: 1 to <see cref="MaxFirmwareLength"/> letters, digits, '.', '-', '_' or '+', also one
    /// the app can't read. Returns null when it is set, otherwise why not, in words for the page.
    /// </summary>
    public string? SetFirmware(string? firmware)
    {
        var text = firmware?.Trim() ?? "";
        if (text.Length is 0 or > MaxFirmwareLength || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
        {
            return string.Create(CultureInfo.InvariantCulture, $"The firmware is 1 to {MaxFirmwareLength} letters, digits, '.', '-', '_' or '+'.");
        }

        lock (_lock)
        {
            if (_device.Firmware == text)
            {
                return null;
            }

            _device.Firmware = text;
        }

        _log($"Firmware set to {text} here");
        return null;
    }

    /// <summary>Sets the profile: one of <see cref="Profiles"/>, "" for none.</summary>
    public void SetProfile(string? profile)
    {
        if (profile is null || !Profiles.Contains(profile))
        {
            return;
        }

        lock (_lock)
        {
            if ((_device.Profile ?? "") == profile)
            {
                return;
            }

            _device.Profile = profile.Length == 0 ? null : profile;
        }

        _log(profile.Length == 0 ? "Profile set to none here" : $"Profile set to {profile} here");
    }

    /// <summary>Makes the device refuse, or carry out again, <c>Switch.Set</c> for one relay; the others stay as they are.</summary>
    public void SetRefused(int relay, bool refuse)
    {
        if (relay < 1 || relay > RelayCount)
        {
            return;
        }

        var bit = (byte)(1 << (relay - 1));
        lock (_lock)
        {
            var before = _device.FailRelays;
            var after = refuse ? (byte)(before | bit) : (byte)(before & ~bit);
            if (after == before)
            {
                return;
            }

            _device.FailRelays = after;
        }

        _log(string.Create(
            CultureInfo.InvariantCulture,
            $"Switch.Set for relay {relay} {(refuse ? "refused from now on" : "carried out again")} here"));
    }

    public void SetAutoOn(int relay, bool autoOn)
    {
        // Without power the device takes no change.
        if (_device.IsPoweredOff)
        {
            return;
        }

        if (relay < 1 || relay > RelayCount)
        {
            return;
        }

        lock (_lock)
        {
            if (_device.AutoOn(relay) == autoOn)
            {
                return;
            }

            _device.SetAutoOn(relay, autoOn);
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Auto-on for relay {relay} turned {(autoOn ? "on" : "off")} here"));
    }

    public void SetAutoOff(int relay, bool autoOff)
    {
        // Without power the device takes no change.
        if (_device.IsPoweredOff)
        {
            return;
        }

        if (relay < 1 || relay > RelayCount)
        {
            return;
        }

        lock (_lock)
        {
            if (_device.AutoOff(relay) == autoOff)
            {
                return;
            }

            _device.SetAutoOff(relay, autoOff);
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Auto-off for relay {relay} turned {(autoOff ? "on" : "off")} here"));
    }

    /// <summary>A relay's <c>in_mode</c>.</summary>
    public string InputMode(int relay)
    {
        return _device.InputMode(relay);
    }

    /// <summary>Sets a relay's <c>in_mode</c>, one of <see cref="InputModes"/>, unlocked, as on the device's own page.</summary>
    public void SetInputMode(int relay, string mode)
    {
        // Without power the device takes no change.
        if (_device.IsPoweredOff || relay < 1 || relay > RelayCount || !InputModes.Contains(mode))
        {
            return;
        }

        lock (_lock)
        {
            if (_device.InputMode(relay) == mode && !_device.InputLocked(relay))
            {
                return;
            }

            _device.SetInputMode(relay, mode);
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Input mode for relay {relay} set to {mode} here"));
    }

    /// <summary>Sets a relay's state after a power cut: one of <see cref="InitialStates"/>.</summary>
    public void SetInitialState(int relay, string? initialState)
    {
        // Without power the device takes no change.
        if (_device.IsPoweredOff)
        {
            return;
        }

        if (relay < 1 || relay > RelayCount || initialState is null || !InitialStates.Contains(initialState))
        {
            return;
        }

        lock (_lock)
        {
            if (_device.InitialState(relay) == initialState)
            {
                return;
            }

            _device.SetInitialState(relay, initialState);
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Relay {relay} set to {initialState} after a power cut here"));
    }

    /// <summary>
    /// Adds a job that switches one relay on or off every day at <paramref name="time"/> ("HH:mm"), as the device's own
    /// web page would. At most <see cref="ShellyApi.MaxScheduleJobs"/>, as the device holds. Returns null when it is
    /// added, otherwise why not, in words for the page.
    /// </summary>
    public string? AddSchedule(int relay, bool turnOn, string? time)
    {
        if (_device.IsPoweredOff)
        {
            return "The device has no power.";
        }

        if (relay < 1 || relay > RelayCount)
        {
            return "Choose a relay.";
        }

        if (time is null || time.Length > 5 || !TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return "The time is HH:mm, e.g. 08:00.";
        }

        long id;
        lock (_lock)
        {
            if (_device.Schedules.Count >= ShellyApi.MaxScheduleJobs)
            {
                return string.Create(CultureInfo.InvariantCulture, $"The device holds at most {ShellyApi.MaxScheduleJobs} schedules.");
            }

            var calls = string.Create(
                CultureInfo.InvariantCulture,
                $$$"""[{"method":"Switch.Set","params":{"id":{{{relay - 1}}},"on":{{{(turnOn ? "true" : "false")}}}}}]""");
            id = _device.AddSchedule(calls, enable: true, string.Create(CultureInfo.InvariantCulture, $"0 {at.Minute} {at.Hour} * * *"));
        }

        var added = _device.Schedules.First(s => s.Id == id);
        _log(string.Create(CultureInfo.InvariantCulture, $"Schedule {id} added here: {Describe(added)}"));
        return null;
    }

    /// <summary>How the device answers <c>Switch.GetConfig</c> and <c>Switch.SetConfig</c> for a relay, as the page offers it.</summary>
    public static IReadOnlyList<string> ConfigAnswers { get; } = [ConfigAnswered, ConfigRefused, ConfigUnreadable, ConfigSilent];

    public const string ConfigAnswered = "answered";
    public const string ConfigRefused = "refused";
    public const string ConfigUnreadable = "cut short";
    public const string ConfigSilent = "never answered";

    /// <summary>Whether the device answers as a Gen1 device, which has no <c>/rpc</c>: the app sees the wrong model.</summary>
    public bool IsGen1 => _device.Generation is null;

    /// <summary>Whether <c>Schedule.List</c> is refused.</summary>
    public bool FailSchedules => _device.FailSchedules;

    /// <summary>
    /// Whether the device has schedules. Without them, <c>Shelly.ListMethods</c> lists no Schedule method and the
    /// status has no <c>schedule_rev</c>.
    /// </summary>
    public bool HasSchedules => _device.HasSchedules;

    /// <summary>How a schedule's <c>Schedule.Update</c> can be answered, as the page offers it.</summary>
    public static IReadOnlyList<string> UpdateAnswers { get; } = [ConfigAnswered, ConfigRefused, ConfigSilent];

    /// <summary>How one schedule's <c>Schedule.Update</c> is answered: one of <see cref="UpdateAnswers"/>.</summary>
    public string UpdateAnswer(long id)
    {
        return _device.SilentScheduleUpdates.Contains(id) ? ConfigSilent
            : _device.FailScheduleUpdates.Contains(id) ? ConfigRefused
            : ConfigAnswered;
    }

    /// <summary>How a relay's <c>Switch.GetConfig</c> and <c>Switch.SetConfig</c> are answered: one of <see cref="ConfigAnswers"/>.</summary>
    public string ConfigAnswer(int relay)
    {
        if (relay < 1 || relay > RelayCount)
        {
            return ConfigAnswered;
        }

        var bit = 1 << (relay - 1);
        return (_device.SilentConfigRelays & bit) != 0 ? ConfigSilent
            : (_device.UnreadableConfigRelays & bit) != 0 ? ConfigUnreadable
            : (_device.FailConfigRelays & bit) != 0 ? ConfigRefused
            : ConfigAnswered;
    }

    /// <summary>Answers as a Gen1 device, the wrong model, or as the Gen2+ device it is again.</summary>
    public void SetGen1(bool gen1)
    {
        lock (_lock)
        {
            if (IsGen1 == gen1)
            {
                return;
            }

            _device.Generation = gen1 ? null : 2;
        }

        _log(gen1 ? "Answering as a Gen1 device here (the wrong model)" : "Answering as a Gen2+ device again here");
    }

    /// <summary>Lets every nonce expire, as an hour later: the app's next request gets a 401 with stale=true.</summary>
    public void ExpireNonces()
    {
        _device.ExpireNonces();
        _log("Nonces expired here");
    }

    /// <summary>Forgets every nonce, as after a reboot: the app's next request gets a plain 401.</summary>
    public void ForgetNonces()
    {
        _device.ForgetNonces();
        _log("Nonces forgotten here, as after a reboot");
    }

    /// <summary>Gives the device schedules, or takes them away; the jobs it holds stay for when they come back.</summary>
    public void SetHasSchedules(bool has)
    {
        lock (_lock)
        {
            if (_device.HasSchedules == has)
            {
                return;
            }

            _device.HasSchedules = has;
        }

        _log(has ? "Schedules available here" : "No schedules here: Shelly.ListMethods lists none");
    }

    /// <summary>Makes <c>Schedule.List</c> refused, or answered again.</summary>
    public void SetFailSchedules(bool fail)
    {
        lock (_lock)
        {
            if (_device.FailSchedules == fail)
            {
                return;
            }

            _device.FailSchedules = fail;
        }

        _log(fail ? "Schedule.List refused here" : "Schedule.List answered again here");
    }

    /// <summary>
    /// Sets how one schedule's <c>Schedule.Update</c> is answered: one of <see cref="UpdateAnswers"/>; nothing for a job
    /// the device doesn't hold.
    /// </summary>
    public void SetUpdateAnswer(long id, string? answer)
    {
        if (answer is null || !UpdateAnswers.Contains(answer))
        {
            return;
        }

        lock (_lock)
        {
            if (_device.Schedules.All(s => s.Id != id) || UpdateAnswer(id) == answer)
            {
                return;
            }

            var failing = new HashSet<long>(_device.FailScheduleUpdates);
            var silent = new HashSet<long>(_device.SilentScheduleUpdates);
            _ = answer == ConfigRefused ? failing.Add(id) : failing.Remove(id);
            _ = answer == ConfigSilent ? silent.Add(id) : silent.Remove(id);
            _device.FailScheduleUpdates = failing;
            _device.SilentScheduleUpdates = silent;
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Schedule.Update of schedule {id} {answer} here"));
    }

    /// <summary>Sets how a relay's <c>Switch.GetConfig</c> and <c>Switch.SetConfig</c> are answered: one of <see cref="ConfigAnswers"/>.</summary>
    public void SetConfigAnswer(int relay, string? answer)
    {
        if (relay < 1 || relay > RelayCount || answer is null || !ConfigAnswers.Contains(answer))
        {
            return;
        }

        var bit = (byte)(1 << (relay - 1));
        lock (_lock)
        {
            if (ConfigAnswer(relay) == answer)
            {
                return;
            }

            byte Set(byte mask, bool on) => on ? (byte)(mask | bit) : (byte)(mask & ~bit);
            _device.FailConfigRelays = Set(_device.FailConfigRelays, answer == ConfigRefused);
            _device.UnreadableConfigRelays = Set(_device.UnreadableConfigRelays, answer == ConfigUnreadable);
            _device.SilentConfigRelays = Set(_device.SilentConfigRelays, answer == ConfigSilent);
        }

        _log(string.Create(CultureInfo.InvariantCulture, $"Relay {relay}'s Switch.GetConfig and SetConfig {answer} here"));
    }

    /// <summary>Turns a job on or off; nothing for a job the device doesn't hold, or one already so.</summary>
    public void SetScheduleEnabled(long id, bool enable)
    {
        if (_device.TrySetScheduleEnabled(id, enable))
        {
            _log(string.Create(CultureInfo.InvariantCulture, $"Schedule {id} turned {(enable ? "on" : "off")} here"));
        }
    }

    /// <summary>
    /// A job in words, e.g. "08:00 every day · relay 1 on": a time of the page's own form, otherwise the timespec as it
    /// is; each <c>Switch.Set</c> call as its relay, and any other call by its method.
    /// </summary>
    public static string Describe(ShellySimulatedSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return $"{DescribeTime(schedule.Timespec)} · {DescribeCalls(schedule.Calls)}";
    }

    private static string DescribeTime(string timespec)
    {
        var parts = timespec.Split(' ');
        return parts is ["0", var minute, var hour, "*", "*", "*"]
            && int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m is >= 0 and < 60
            && int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h is >= 0 and < 24
            ? string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00} every day")
            : timespec;
    }

    private static string DescribeCalls(string calls)
    {
        try
        {
            using var document = JsonDocument.Parse(calls);
            var words = document.RootElement.EnumerateArray().Select(DescribeCall).ToList();
            return words.Count == 0 ? "no calls" : string.Join(", ", words);
        }
        catch (JsonException)
        {
            return "calls the page can't read";
        }
    }

    private static string DescribeCall(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
        {
            return "a call";
        }

        if (method.GetString() == "Switch.Set"
            && call.TryGetProperty("params", out var parameters)
            && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt32(out var switchId)
            && switchId is >= 0 and < 64
            && parameters.TryGetProperty("on", out var on)
            && on.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return string.Create(CultureInfo.InvariantCulture, $"relay {switchId + 1} {(on.GetBoolean() ? "on" : "off")}");
        }

        // A method of any length a test gave: only its start, so the page stays readable.
        var name = method.GetString() ?? "";
        return name.Length == 0 ? "a call" : name.Length > 40 ? $"{name[..40]}…" : name;
    }
}
