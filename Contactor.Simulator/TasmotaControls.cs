using System.Globalization;
using Contactor.Boards.Tasmota;

namespace Contactor.Simulator;

/// <summary>
/// The page's controls for a Tasmota device's own rules, as on its own Timers page and console: the switch for all
/// timers, each timer in use armed or not, a timer to add (a relay on, off or toggled, every day at a time, repeating),
/// each rule set on or off (one turned on with no rules gets an example that turns relay 1 on at 06:00), the interlock
/// on or off (only with two relays or more), each relay's pulse timer set to 60 s or none, buttons and switches 1 to 4
/// on their pins, each switch's SwitchMode, every button or every switch detached (SetOption73, SetOption114), and a
/// firmware without timers or without rules, and a shutter on the last two relays with button 1. Each change is a line "at the board" in the traffic. Nothing changes while the power is cut.
/// </summary>
public sealed class TasmotaControls
{
    public const string On = "on";
    public const string Off = "off";
    public const string Toggle = "toggle";

    private readonly TasmotaSimulator _board;
    private readonly Action<string> _log;

    public TasmotaControls(TasmotaSimulator board, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(log);
        _board = board;
        _log = log;
    }

    /// <summary>The timers in use: not as <c>Timer&lt;x&gt; 0</c> leaves them.</summary>
    public IReadOnlyList<TasmotaSimulatedTimer> Timers => [.. _board.Timers.Where(t => !t.IsCleared)];

    /// <summary>The switch for all timers.</summary>
    public bool TimersEnabled => _board.TimersEnabled;

    /// <summary>Whether the firmware has timers.</summary>
    public bool HasTimers => _board.HasTimers;

    /// <summary>The new timer's relay.</summary>
    public int Relay { get; private set; } = 1;

    /// <summary>"on", "off" or "toggle".</summary>
    public string Action { get; private set; } = On;

    public string? Time { get; set; } = "08:00";

    public string? Error { get; private set; }

    /// <summary>Whether a timer is free for a new one.</summary>
    public bool CanAdd => _board.Timers.Any(t => t.IsCleared);

    public void SetRelay(string? value)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var relay) && relay >= 1 && relay <= _board.Model.Capabilities.RelayCount)
        {
            Relay = relay;
        }
    }

    public void SetAction(string? value)
    {
        if (value is On or Off or Toggle)
        {
            Action = value;
        }
    }

    public void SetTimersEnabled(bool enabled)
    {
        if (_board.IsPoweredOff || _board.TimersEnabled == enabled)
        {
            return;
        }

        _board.SetTimersEnabled(enabled);
        _log(enabled ? "Timers 1 here: every armed timer runs" : "Timers 0 here: no timer runs");
    }

    public void SetEnabled(int number, bool enabled)
    {
        if (_board.IsPoweredOff || _board.Timers.FirstOrDefault(t => t.Number == number) is not { } timer || timer.Enable == enabled)
        {
            return;
        }

        _board.SetTimer(timer with { Enable = enabled });
        _log(string.Create(CultureInfo.InvariantCulture, $"Timer {number} {(enabled ? "armed" : "disarmed")} here"));
    }

    public void SetHasTimers(bool has)
    {
        if (_board.HasTimers == has)
        {
            return;
        }

        _board.HasTimers = has;
        _log(has ? "A firmware with timers here" : "A firmware without timers here: Timers is an unknown command");
    }

    /// <summary>The example rules a rule set turned on here gets when it has none.</summary>
    public const string ExampleRules = "ON Time#Minute=360 DO Power1 ON ENDON";

    /// <summary>The pulse time a relay's pulse timer set here gets: 60 seconds (PulseTime 160).</summary>
    public const int ExamplePulseTime = 160;

    /// <summary>The three rule sets.</summary>
    public IReadOnlyList<TasmotaSimulatedRuleSet> RuleSets => _board.RuleSets;

    /// <summary>Whether the firmware has rules.</summary>
    public bool HasRules => _board.HasRules;

    /// <summary>Whether the interlock is on.</summary>
    public bool InterlockEnabled => _board.InterlockEnabled;

    /// <summary>Whether the device has an interlock to turn on: two relays or more.</summary>
    public bool HasInterlock => _board.Model.Capabilities.RelayCount > 1;

    /// <summary>A relay's pulse timer setting: 0 for none.</summary>
    public int PulseTime(int relay)
    {
        return _board.PulseTimes[(relay - 1) % _board.PulseTimes.Count];
    }

    public void SetRuleSetEnabled(int number, bool enabled)
    {
        if (_board.IsPoweredOff || !_board.HasRules || _board.RuleSets.FirstOrDefault(r => r.Number == number) is not { } set || set.Enabled == enabled)
        {
            return;
        }

        _board.SetRuleSet(set with { Enabled = enabled, Rules = enabled && set.Rules.Length == 0 ? ExampleRules : set.Rules });
        _log(string.Create(CultureInfo.InvariantCulture, $"Rule{number} {(enabled ? 1 : 0)} here: rule set {number} {(enabled ? "on" : "off")}"));
    }

    public void SetHasRules(bool has)
    {
        if (_board.HasRules == has)
        {
            return;
        }

        _board.HasRules = has;
        _log(has ? "A firmware with rules here" : "A firmware without rules here: Rule<x> is an unknown command");
    }

    public void SetInterlockEnabled(bool enabled)
    {
        if (_board.IsPoweredOff || !HasInterlock || _board.InterlockEnabled == enabled)
        {
            return;
        }

        _board.SetInterlock(enabled);
        _log(enabled ? "Interlock 1 here: one relay of a group on at a time" : "Interlock 0 here");
    }

    public void SetPulseTimeOn(int relay, bool on)
    {
        if (_board.IsPoweredOff || relay < 1 || relay > _board.Model.Capabilities.RelayCount || (PulseTime(relay) > 0) == on)
        {
            return;
        }

        var value = on ? ExamplePulseTime : 0;
        _board.SetPulseTime(relay, value);
        _log(string.Create(CultureInfo.InvariantCulture, $"PulseTime{relay} {value} here"));
    }

    /// <summary>The buttons and switches the page can put on a pin: 1 to <see cref="TasmotaSimulator.MaxInputs"/>.</summary>
    public static IReadOnlyList<int> InputNumbers { get; } = [.. Enumerable.Range(1, TasmotaSimulator.MaxInputs)];

    /// <summary>The SwitchModes the firmware has: 0 to 16.</summary>
    public static IReadOnlyList<int> SwitchModes { get; } = [.. Enumerable.Range(0, TasmotaApi.MaxSwitchMode + 1)];

    /// <summary>Whether a button is on its pin.</summary>
    public bool HasButton(int number)
    {
        return _board.Buttons.Contains(number);
    }

    /// <summary>Whether a switch is on its pin.</summary>
    public bool HasSwitch(int number)
    {
        return _board.Switches.Contains(number);
    }

    /// <summary>A switch's SwitchMode.</summary>
    public int SwitchMode(int number)
    {
        return _board.SwitchModes[number - 1];
    }

    /// <summary>SetOption73: every button detached.</summary>
    public bool ButtonsDetached => _board.ButtonsDetached;

    /// <summary>SetOption114: every switch detached.</summary>
    public bool SwitchesDetached => _board.SwitchesDetached;

    public void SetButton(int number, bool onPin)
    {
        if (_board.IsPoweredOff || number < 1 || number > TasmotaSimulator.MaxInputs || HasButton(number) == onPin)
        {
            return;
        }

        _board.SetButton(number, onPin);
        _log(string.Create(CultureInfo.InvariantCulture, $"Button {number} {(onPin ? "put on" : "taken off")} its pin here"));
    }

    public void SetSwitch(int number, bool onPin)
    {
        if (_board.IsPoweredOff || number < 1 || number > TasmotaSimulator.MaxInputs || HasSwitch(number) == onPin)
        {
            return;
        }

        _board.SetSwitch(number, onPin);
        _log(string.Create(CultureInfo.InvariantCulture, $"Switch {number} {(onPin ? "put on" : "taken off")} its pin here"));
    }

    public void SetSwitchMode(int number, string? value)
    {
        if (_board.IsPoweredOff
            || number < 1 || number > TasmotaSimulator.MaxInputs
            || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var mode)
            || mode > TasmotaApi.MaxSwitchMode
            || SwitchMode(number) == mode)
        {
            return;
        }

        _board.SetSwitchMode(number, mode);
        _log(string.Create(CultureInfo.InvariantCulture, $"SwitchMode{number} {mode} here"));
    }

    /// <summary>
    /// Whether the device has the page's example shutter: the shutter driver on (SetOption80 1), shutter 1 on the last two
    /// relays, with button 1. Only with two relays or more.
    /// </summary>
    public bool HasShutter => _board.ShuttersOn && _board.ShutterRelay(1) > 0 && _board.ShutterOfButton(1) == 1;

    /// <summary>The example shutter's start relay: the last but one.</summary>
    public int ShutterStart => _board.Model.Capabilities.RelayCount - 1;

    /// <summary>Gives the device the example shutter, or takes it away (the driver off, no shutter, button 1 its own).</summary>
    public void SetShutter(bool on)
    {
        if (_board.IsPoweredOff || ShutterStart < 1 || HasShutter == on)
        {
            return;
        }

        _board.SetShuttersOn(on);
        _board.SetShutterRelay(1, on ? ShutterStart : 0);
        _board.SetShutterButton(1, on ? 1 : 0);
        _log(on
            ? string.Create(CultureInfo.InvariantCulture, $"SetOption80 1, ShutterRelay1 {ShutterStart} and ShutterButton1 1 up here: button 1 moves shutter 1")
            : "SetOption80 0, ShutterRelay1 0 and ShutterButton1 0 here: no shutter");
    }

    public void SetButtonsDetached(bool detached)
    {
        if (_board.IsPoweredOff || _board.ButtonsDetached == detached)
        {
            return;
        }

        _board.SetButtonsDetached(detached);
        _log(detached ? "SetOption73 1 here: the buttons switch no relay" : "SetOption73 0 here: the buttons switch their relays");
    }

    public void SetSwitchesDetached(bool detached)
    {
        if (_board.IsPoweredOff || _board.SwitchesDetached == detached)
        {
            return;
        }

        _board.SetSwitchesDetached(detached);
        _log(detached ? "SetOption114 1 here: the switches switch no relay" : "SetOption114 0 here: the switches switch their relays");
    }

    /// <summary>Adds the timer typed, armed, every day, repeating, in the first free timer; says why not in <see cref="Error"/>.</summary>
    public void Add()
    {
        Error = null;
        if (_board.IsPoweredOff)
        {
            return;
        }

        if (!TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            Error = "Give a time as HH:mm.";
            return;
        }

        if (_board.Timers.FirstOrDefault(t => t.IsCleared) is not { } free)
        {
            Error = "All 16 timers are in use.";
            return;
        }

        var action = Action switch
        {
            Off => 0,
            Toggle => 2,
            _ => 1,
        };
        var added = free with { Enable = true, Time = (time.Hour * 60) + time.Minute, Days = TasmotaSimulatedTimer.EveryDay, Repeat = true, Output = Relay, Action = action };
        _board.SetTimer(added);
        _log(string.Create(CultureInfo.InvariantCulture, $"Timer {added.Number} added here: {added.Text}"));
    }
}
