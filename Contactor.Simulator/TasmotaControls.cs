using System.Globalization;
using Contactor.Boards.Tasmota;

namespace Contactor.Simulator;

/// <summary>
/// The page's controls for a Tasmota device's timers, as on its own Timers page: the switch for all timers, each timer
/// in use armed or not, a timer to add (a relay on, off or toggled, every day at a time, repeating), and a firmware
/// without timers. Each change is a line "at the board" in the traffic. Nothing changes while the power is cut.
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
