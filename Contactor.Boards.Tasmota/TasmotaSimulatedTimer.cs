using System.Globalization;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// One of a simulated device's 16 timers, as the firmware keeps it (<c>Timer</c> in <c>tasmota_types.h</c>, set by
/// <c>CmndTimer</c>): a cleared timer (<c>Timer&lt;x&gt; 0</c>) is all zeros, which shows as output 1.
/// </summary>
/// <param name="Number">Its number, 1 to <see cref="TasmotaApi.MaxTimers"/>.</param>
/// <param name="Enable">Armed (<c>xtimer.arm</c>).</param>
/// <param name="Mode">0 clock time, 1 sunrise, 2 sunset.</param>
/// <param name="Time">Minutes after midnight, 0 to 1439 (<c>xtimer.time</c>); for sunrise and sunset 720 and up is a negative offset.</param>
/// <param name="Window">0 to 15 minutes of random offset.</param>
/// <param name="Days">Bit 0 = Sunday … bit 6 = Saturday.</param>
/// <param name="Repeat">Runs again after it ran; otherwise it disarms itself.</param>
/// <param name="Output">The output it switches, 1 to 16 (<c>xtimer.device</c> + 1).</param>
/// <param name="Action">0 off, 1 on, 2 toggle, 3 rule or blink (<c>xtimer.power</c>).</param>
public sealed record TasmotaSimulatedTimer(int Number, bool Enable = false, int Mode = 0, int Time = 0, int Window = 0, byte Days = 0, bool Repeat = false, int Output = 1, int Action = 0)
{
    /// <summary>Every day of the week.</summary>
    public const byte EveryDay = 0x7F;

    /// <summary>Whether it is as <c>Timer&lt;x&gt; 0</c> leaves it, free for a new one.</summary>
    public bool IsCleared => this == new TasmotaSimulatedTimer(Number);

    /// <summary>
    /// The timer as <c>PrepShowTimer</c> writes it with <c>USE_SUNRISE</c> (on by default, <c>my_user_config.h</c>), on a
    /// device with outputs: <c>"Timer1":{"Enable":1,"Mode":0,"Time":"06:30","Window":0,"Days":"1111111","Repeat":1,"Output":1,"Action":1}</c>.
    /// </summary>
    public string Json
    {
        get
        {
            var hour = Time / 60;
            var sign = "";
            if (Mode is 1 or 2 && hour > 11)
            {
                hour -= 12;
                sign = "-";
            }

            var days = new string([.. Enumerable.Range(0, 7).Select(i => (Days & (1 << i)) != 0 ? '1' : '0')]);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"\"{TasmotaApi.TimerKey}{Number}\":{{\"Enable\":{(Enable ? 1 : 0)},\"Mode\":{Mode},\"Time\":\"{sign}{hour:00}:{Time % 60:00}\",\"Window\":{Window},\"Days\":\"{days}\",\"Repeat\":{(Repeat ? 1 : 0)},\"Output\":{Output},\"Action\":{Action}}}");
        }
    }

    /// <summary>In words for the simulator's page: "relay 2 on at 06:30, every day", "toggle relay 1 at 22:00, Mon, Tue".</summary>
    public string Text
    {
        get
        {
            var what = Action switch
            {
                0 => string.Create(CultureInfo.InvariantCulture, $"relay {Output} off"),
                1 => string.Create(CultureInfo.InvariantCulture, $"relay {Output} on"),
                2 => string.Create(CultureInfo.InvariantCulture, $"toggle relay {Output}"),
                _ => string.Create(CultureInfo.InvariantCulture, $"rule or blink on relay {Output}"),
            };
            var when = Mode switch
            {
                1 => "at sunrise",
                2 => "at sunset",
                _ => string.Create(CultureInfo.InvariantCulture, $"at {Time / 60:00}:{Time % 60:00}"),
            };
            string[] names = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
            var days = Days == EveryDay ? "every day" : Days == 0 ? "no day" : string.Join(", ", names.Where((_, i) => (Days & (1 << i)) != 0));
            return $"{what} {when}, {days}{(Repeat ? "" : ", once")}";
        }
    }
}
