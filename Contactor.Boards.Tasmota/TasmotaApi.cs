using System.Globalization;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// What the app uses of Tasmota's commands over HTTP, from Tasmota's own docs (https://tasmota.github.io/docs/Commands/,
/// read 2026-12-12) and, where they are silent, its firmware source at the tag v16.0.0
/// (https://github.com/arendst/Tasmota/tree/v16.0.0). Each command is one <c>GET /cm?cmnd=…</c>; the device never sends
/// anything by itself over HTTP, so the app polls it. <c>Contactor.Boards.Tasmota/README.md</c> names the source of
/// every fact.
/// </summary>
public static class TasmotaApi
{
    /// <summary>The route of a command: <c>http://&lt;ip&gt;/cm?cmnd=Power%20On</c> (docs, "with Web Requests").</summary>
    public const string CommandPath = "/cm";

    /// <summary>The web server's port: <c>WEB_PORT</c> 80 (<c>my_user_config.h</c>), as in the docs' examples.</summary>
    public const int DefaultPort = 80;

    /// <summary>
    /// The user name with the password: <c>WEB_USERNAME</c>, "admin" (<c>my_user_config.h</c>; docs, <c>WebPassword</c>:
    /// "Default WEB_USERNAME = admin"). Always this one, so the screens ask for the password only.
    /// </summary>
    public const string Username = "admin";

    /// <summary>The longest password: "set webUI password (32 char limit)" (docs, <c>WebPassword</c>).</summary>
    public const int PasswordMaxLength = 32;

    /// <summary>The most relays an entry has: the catalogue's entries are for 1 to 4.</summary>
    public const int MaxRelayCount = 4;

    /// <summary>
    /// The longest answer the app reads. A <c>State</c> answer is a few hundred bytes; <c>/cm</c> answers with every JSON
    /// line the command logged, joined, so this leaves room for a few (<c>HandleHttpCommand</c>).
    /// </summary>
    public const int MaxResponseBytes = 8192;

    /// <summary>"Display current device state" (docs, "Management"): every relay's <c>POWER</c> key, as a poll reads it.</summary>
    public const string State = "State";

    /// <summary>
    /// "Show abbreviated status information" (docs, "Management"): without a value, only the <c>Status</c> object
    /// (<c>CmndStatus</c>, <c>support_command.ino</c>), with the device's name in <c>DeviceName</c>. Only "Find devices on
    /// the network" asks it.
    /// </summary>
    public const string StatusCommand = "Status";

    /// <summary>The object of <see cref="StatusCommand"/>'s answer, <c>D_CMND_STATUS</c> (<c>i18n.h</c>).</summary>
    public const string StatusKey = "Status";

    /// <summary>The device's name in <see cref="StatusKey"/>, <c>D_CMND_DEVICENAME</c> (<c>i18n.h</c>): "Device name displayed in the webUI" (docs).</summary>
    public const string DeviceNameKey = "DeviceName";

    /// <summary>
    /// "Control power state when the device is powered up" (docs, "Control"); without a value it answers the current one,
    /// <c>{"PowerOnState":3}</c> (<c>CmndPowerOnState</c>, <c>ResponseCmndNumber</c>). One setting for the whole device
    /// (<c>Settings-&gt;poweronstate</c>).
    /// </summary>
    public const string PowerOnStateCommand = "PowerOnState";

    /// <summary>The key of the warning in <c>/cm</c>'s answers: <c>{"WARNING":"…"}</c> (<c>D_RSLT_WARNING</c>, <c>i18n.h</c>).</summary>
    public const string WarningKey = "WARNING";

    /// <summary>
    /// The key of a command the device didn't carry out: <c>{"Command":"Error","Input":"…"}</c> or
    /// <c>{"Command":"Unknown","Input":"…"}</c> (<c>CommandHandler</c>, <c>support_command.ino</c>).
    /// </summary>
    public const string CommandKey = "Command";

    /// <summary>The key a <c>State</c> answer always has, which tells it from another device's JSON (<c>MqttShowState</c>).</summary>
    public const string UptimeSecondsKey = "UptimeSec";

    /// <summary>A relay that is on in an answer: <c>StateText2</c>'s default, <c>MQTT_STATUS_ON</c> (<c>my_user_config.h</c>).</summary>
    public const string On = "ON";

    /// <summary>A relay that is off in an answer: <c>StateText1</c>'s default, <c>MQTT_STATUS_OFF</c> (<c>my_user_config.h</c>).</summary>
    public const string Off = "OFF";

    /// <summary><c>PowerOnState 0</c>: "keep power(s) OFF after power up" (docs, "Control").</summary>
    public const int PowerOnOff = 0;

    /// <summary><c>PowerOnState 1</c>: "turn power(s) ON after power up" (docs, "Control").</summary>
    public const int PowerOnOn = 1;

    /// <summary><c>PowerOnState 2</c>: "toggle power(s) from last saved state" (docs, "Control"). The app never sets it.</summary>
    public const int PowerOnToggle = 2;

    /// <summary><c>PowerOnState 3</c>: "switch power(s) to their last saved state (default)" (docs, "Control").</summary>
    public const int PowerOnSaved = 3;

    /// <summary>
    /// <c>PowerOnState 4</c>: "turn power(s) ON and disable further power control" (docs, "Control"): setting it turns
    /// every relay on at once (<c>CmndPowerOnState</c>), and no command turns one off (<c>SetDevicePower</c>). The app
    /// never sets it.
    /// </summary>
    public const int PowerOnAlwaysOn = 4;

    /// <summary>
    /// <c>PowerOnState 5</c>: "after a PulseTime period turn power(s) ON (acts as inverted PulseTime mode)" (docs,
    /// "Control"). The app never sets it.
    /// </summary>
    public const int PowerOnPulseTimeOn = 5;

    /// <summary>
    /// "Timers control" (docs, <i>Timers</i>); without a value it answers the switch for all timers and every timer,
    /// <c>{"Timers":"ON","Timer1":{…},…,"Timer16":{…}}</c> (<c>CmndTimers</c>, <c>PrepShowTimer</c>,
    /// <c>xdrv_09_timers.ino</c>). A firmware built without timers answers <c>{"Command":"Unknown",…}</c>.
    /// </summary>
    public const string TimersCommand = "Timers";

    /// <summary>How many timers a device has: <c>MAX_TIMERS</c> (<c>tasmota.h</c>); <c>Timer&lt;x&gt;</c>, "x = 1..16" (docs).</summary>
    public const int MaxTimers = 16;

    /// <summary>A timer's key in an answer, with its number: <c>Timer3</c> (<c>D_CMND_TIMER</c>, <c>i18n.h</c>).</summary>
    public const string TimerKey = "Timer";

    /// <summary>Whether a timer is armed: <c>0</c> "disarm or disable timer", <c>1</c> "arm or enable timer" (docs; <c>D_JSON_TIMER_ARM</c>).</summary>
    public const string TimerEnableKey = "Enable";

    /// <summary>The output a timer switches, 1 to 16 (docs; <c>D_JSON_TIMER_OUTPUT</c>). Only in an answer from a device with outputs.</summary>
    public const string TimerOutputKey = "Output";

    /// <summary>What a timer does: 0 off, 1 on, 2 toggle, 3 rule or blink (docs; <c>D_JSON_TIMER_ACTION</c>).</summary>
    public const string TimerActionKey = "Action";

    /// <summary>The highest timer action: <c>3</c> "RULE/BLINK" (docs); <c>CmndTimer</c> keeps two bits.</summary>
    public const int MaxTimerAction = 3;

    /// <summary>
    /// "Rules" (docs, <c>Rule&lt;x&gt;</c>): without a value it answers the rule set, <c>{"Rule1":{"State":"ON","Once":"OFF",
    /// "StopOnError":"OFF","Length":42,"Free":469,"Rules":"…"}}</c> (<c>CmndRule</c>, <c>xdrv_10_rules.ino</c>). A firmware
    /// built without rules answers <c>{"Command":"Unknown",…}</c>.
    /// </summary>
    public const string RuleCommand = "Rule";

    /// <summary>How many rule sets a device has: <c>MAX_RULE_SETS</c> (<c>tasmota.h</c>), <c>Rule1</c> to <c>Rule3</c>.</summary>
    public const int MaxRuleSets = 3;

    /// <summary>Whether a rule set is on, <c>"ON"</c> or <c>"OFF"</c> (<c>CmndRule</c>: <c>Settings-&gt;rule_enabled</c>).</summary>
    public const string RuleStateKey = "State";

    /// <summary>How many characters a rule set's rules have (<c>CmndRule</c>: the rule's length); 0 for none.</summary>
    public const string RuleLengthKey = "Length";

    /// <summary>
    /// "Relay interlock mode and group selection" (docs, <c>Interlock</c>): without a value it answers
    /// <c>{"Interlock":"ON","Groups":"1,2 3,4"}</c> (<c>CmndInterlock</c>, <c>support_command.ino</c>). Never sent to a
    /// device whose firmware counts fewer than two relays (<see cref="CanAskInterlock"/>).
    /// </summary>
    public const string InterlockCommand = "Interlock";

    /// <summary>The interlock's groups in its answer, <c>"1,2 3,4"</c> (<c>D_JSON_GROUPS</c>, <c>i18n.h</c>).</summary>
    public const string InterlockGroupsKey = "Groups";

    /// <summary>
    /// "<c>0</c> = disable relay interlock for all relays" (docs, <c>Interlock</c>): <c>CmndInterlock</c> clears
    /// <c>Settings-&gt;flag.interlock</c> and keeps the groups. The answer is the interlock as kept.
    /// </summary>
    public const string InterlockOff = "Interlock 0";

    /// <summary>
    /// "Display the amount of PulseTime remaining" (docs, <c>PulseTime&lt;x&gt;</c>): without an index or a value it
    /// answers every pulse timer, <c>{"PulseTime":{"Set":[0,…],"Remaining":[0,…]}}</c>, <c>MAX_PULSETIMERS</c> values each
    /// (<c>CmndPulsetime</c>, <c>support_command.ino</c>).
    /// </summary>
    public const string PulseTimeCommand = "PulseTime";

    /// <summary>A pulse timer's setting in an answer (<c>D_JSON_SET</c>, <c>i18n.h</c>): 0 for none.</summary>
    public const string PulseTimeSetKey = "Set";

    /// <summary>The highest <c>PulseTime</c> setting: <c>CmndPulsetime</c> keeps 0 to 65535.</summary>
    public const int MaxPulseTime = 65535;

    /// <summary>
    /// "Show all GPIOs available in template configuration" (<c>CmndGpio</c>, <c>support_command.ino</c>): every pin but
    /// the flash pins, each with the function it has, <c>{"GPIO0":{"Button1":32},"GPIO1":{"None":0},…}</c>; the
    /// template's function for a pin the template fixes, the one set for a pin it leaves to the user (as
    /// <c>GpioInit</c> uses them). Without an index nothing is set (<c>XdrvMailbox.usridx</c>). Plain <c>Gpio</c> would
    /// leave out the pins the template fixes, such as a Sonoff Basic's button.
    /// </summary>
    public const string GpioCommand = "Gpio 255";

    /// <summary>A pin's key in the answer to <see cref="GpioCommand"/>, with its number: <c>GPIO0</c> (<c>D_CMND_GPIO</c>, <c>i18n.h</c>).</summary>
    public const string GpioKey = "GPIO";

    /// <summary>
    /// The first pin only an ESP32 has: an ESP8266 has <c>GPIO0</c> to <c>GPIO17</c> (<c>MAX_GPIO_PIN</c> 18, the ADC
    /// as 17), every ESP32 at least <c>GPIO0</c> to <c>GPIO20</c> (<c>tasmota_template.h</c>), and
    /// <see cref="GpioCommand"/> lists every pin but the flash pins (<c>FlashPin</c>: on every ESP32 one of
    /// <c>GPIO18</c> to <c>GPIO20</c> isn't one). Some pins' functions have other numbers on an ESP32 (the enum
    /// <c>UserSelectablePins</c> has <c>#ifdef ESP32</c> parts), so the app tells the two apart by this.
    /// </summary>
    public const int FirstEsp32Pin = 18;

    // The functions of UserSelectablePins (tasmota_template.h, v16.0.0) that are buttons and switches: a pin's number is
    // its function times 32 (AGPIO) plus its index, 0 for Button1. The same on both chips up to the first #ifdef ESP32;
    // the others only on an ESP32, where GpioInit makes them buttons and switches.
    private const int GpioKey1 = 1;
    private const int GpioKey1InvNp = 4;
    private const int GpioSwt1 = 5;
    private const int GpioSwt1Np = 6;
    private const int GpioAdcButton = 150;
    private const int GpioAdcButtonInv = 151;
    private const int Esp32GpioKey1Tc = 169;
    private const int Esp32GpioKey1Pd = 240;
    private const int Esp32GpioKey1InvPd = 241;
    private const int Esp32GpioSwt1Pd = 242;

    /// <summary>The <c>SetOption</c> that detaches every button from the relays: <c>SetOption73</c> (docs, Commands).</summary>
    public const int ButtonsDetachedOption = 73;

    /// <summary>The <c>SetOption</c> that detaches every switch from the relays: <c>SetOption114</c> (docs, Commands).</summary>
    public const int SwitchesDetachedOption = 114;

    /// <summary>
    /// "Detach buttons from relays and send multi-press and hold MQTT messages instead" (docs, <c>SetOption73</c>): every button
    /// at once (<c>Settings-&gt;flag3.mqtt_buttons</c>, <c>ButtonHandler</c>); a person's press only. The answer is
    /// <c>{"SetOption73":"ON"}</c> (<c>CmndSetoptionBase</c>).
    /// </summary>
    public const string ButtonsOff = "SetOption73 1";

    /// <summary>
    /// "Detach switches from relays and send MQTT messages instead" (docs, <c>SetOption114</c>):
    /// every switch at once (<c>Settings-&gt;flag5.mqtt_switches</c>, <c>SwitchHandler</c>); a person's press only. The
    /// answer is <c>{"SetOption114":"ON"}</c>.
    /// </summary>
    public const string SwitchesOff = "SetOption114 1";

    /// <summary>
    /// The <c>SetOption</c> that turns MQTT on: <c>SetOption3</c>, "Enable MQTT" (docs, Commands), 1 by default
    /// (<c>MQTT_USE</c>, <c>my_user_config.h</c>). Only read: changing it restarts the device (<c>CmndSetoptionBase</c>).
    /// </summary>
    public const int MqttOption = 3;

    /// <summary>
    /// The running topic in <see cref="StatusCommand"/>'s answer, <c>"Topic":"tasmota_5A1B2C"</c>
    /// (<c>CmndStatus</c>: <c>TasmotaGlobal.mqtt_topic</c>, already expanded). The command <c>Topic</c> would answer the
    /// stored text instead, e.g. <c>tasmota_%06X</c>, so the app never asks it.
    /// </summary>
    public const string TopicKey = "Topic";

    /// <summary>
    /// The button topic, in <see cref="StatusCommand"/>'s answer and in the answer to <c>ButtonTopic</c>:
    /// <c>{"ButtonTopic":"0"}</c> (<c>CmndButtonTopic</c>, <c>xdrv_02_9_mqtt.ino</c>; <c>CmndStatus</c>), the stored text.
    /// </summary>
    public const string ButtonTopicKey = "ButtonTopic";

    /// <summary>The switch topic, as <see cref="ButtonTopicKey"/>: <c>{"SwitchTopic":"0"}</c> (<c>CmndSwitchTopic</c>).</summary>
    public const string SwitchTopicKey = "SwitchTopic";

    /// <summary>
    /// "Set MQTT full topic" (docs, <c>FullTopic</c>): without a value it answers <c>{"FullTopic":"%prefix%/%topic%/"}</c>
    /// (<c>CmndFullTopic</c>, <c>xdrv_02_9_mqtt.ino</c>; <c>MQTT_FULLTOPIC</c>, <c>my_user_config.h</c>).
    /// </summary>
    public const string FullTopicCommand = "FullTopic";

    /// <summary>
    /// "Set MQTT group topic" (docs, <c>GroupTopic&lt;x&gt;</c>): without an index or a value it answers every group topic,
    /// <c>{"GroupTopic1":"tasmotas","GroupTopic2":"","GroupTopic3":"","GroupTopic4":""}</c> (<c>CmndGroupTopic</c>,
    /// <c>ResponseCmndAll</c>; <c>MAX_GROUP_TOPICS</c> 4, <c>tasmota.h</c>).
    /// </summary>
    public const string GroupTopicCommand = "GroupTopic";

    /// <summary>How many group topics a device has: <c>MAX_GROUP_TOPICS</c> (<c>tasmota.h</c>).</summary>
    public const int MaxGroupTopics = 4;

    /// <summary>
    /// "<c>0</c> = disable use of MQTT button topic" (docs, <c>ButtonTopic</c>): <c>CmndButtonTopic</c> stores <c>""</c>
    /// and answers <c>{"ButtonTopic":""}</c>; nothing else changes, and the device doesn't restart. A person's press
    /// only. Never <c>ButtonTopic 1</c> or <c>2</c>, which set another topic.
    /// </summary>
    public const string ButtonTopicOff = "ButtonTopic 0";

    /// <summary>"<c>0</c> = disable use of MQTT switch topic" (docs, <c>SwitchTopic</c>), as <see cref="ButtonTopicOff"/>.</summary>
    public const string SwitchTopicOff = "SwitchTopic 0";

    /// <summary>
    /// The relays the shutters use (docs, <c>ShutterRelay&lt;x&gt;</c>): without an index or a value it answers every
    /// shutter's start relay, <c>{"ShutterRelay1":1,"ShutterRelay2":3}</c>, <c>{}</c> with none (<c>CmndShutterRelay</c>,
    /// <c>xdrv_27_shutter.ino</c>, <c>xdrv_27_esp32_shutter.ino</c>). <c>{"Command":"Unknown",…}</c> while the shutter
    /// driver doesn't run (<c>SetOption80</c> 0, or a firmware without <c>USE_SHUTTER</c>). Only read.
    /// </summary>
    public const string ShutterRelayCommand = "ShutterRelay";

    /// <summary>
    /// The most shutters a device has: <c>MAX_SHUTTERS_ESP32</c> 16 (<c>xdrv_27_esp32_shutter.ino</c>); an ESP8266 has
    /// <c>MAX_SHUTTERS</c> 4 (<c>tasmota.h</c>).
    /// </summary>
    public const int MaxShutters = 16;

    /// <summary>
    /// The most buttons a shutter's answer may list: 32, the ESP32's (<c>MAX_SHUTTERS_ESP32</c> * 2 button settings for
    /// buttons 1 to 32); an ESP8266 has 4 (<c>MAX_SHUTTER_KEYS</c>).
    /// </summary>
    public const int MaxShutterButtons = 32;

    /// <summary>
    /// A shutter's buttons (docs, <c>ShutterButton&lt;x&gt;</c>): without a value it answers
    /// <c>{"ShutterButton&lt;x&gt;":"&lt;text&gt;"}</c> (<c>CmndShutterButton</c>, <c>ResponseCmndIdxChar</c>), <c>-</c> for
    /// none. Only read: the app never sends it with a value (see the README).
    /// </summary>
    public static string ShutterButton(int shutter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shutter, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(shutter, MaxShutters);
        return string.Create(CultureInfo.InvariantCulture, $"ShutterButton{shutter}");
    }

    /// <summary>The <c>SetOption</c> command's name, which its answer's key starts with (<c>D_CMND_SETOPTION</c>).</summary>
    public const string SetOptionCommand = "SetOption";

    /// <summary>
    /// "Show all SwitchMode" (<c>CmndSwitchMode</c>, <c>SwitchMode0</c> without a value):
    /// <c>{"SwitchMode":[0,0,…]}</c>, every switch's mode (<c>MAX_SWITCHES_SET</c>, 32).
    /// </summary>
    public const string SwitchModesCommand = "SwitchMode0";

    /// <summary>The key of the answer to <see cref="SwitchModesCommand"/> (<c>XdrvMailbox.command</c>, <c>D_CMND_SWITCHMODE</c>).</summary>
    public const string SwitchModeKey = "SwitchMode";

    /// <summary>The highest <c>SwitchMode</c>: 16, <c>PUSH_IGNORE_INV</c> (<c>SwitchModeOptions</c>, <c>tasmota.h</c>).</summary>
    public const int MaxSwitchMode = 16;

    /// <summary>
    /// The most relays Button1 switches by itself: "Button1 can directly control up to five relays" (docs, Buttons and
    /// Switches; <c>MAX_RELAY_BUTTON1</c>, <c>support_button_v4.ino</c>).
    /// </summary>
    public const int Button1MaxRelays = 5;

    /// <summary>
    /// What the app can know and do about the device's own rules: it reads its timers, its rule sets, its
    /// <c>Interlock</c>, its <c>PulseTime</c> and its buttons and switches on GPIO pins, also through a button or switch
    /// topic that reaches the device itself, and turns each off on a person's press. It reads a shutter's buttons
    /// (<c>ShutterButton</c>) too, but can't turn them off. Buttons and switches a driver adds without a pin, an
    /// automation on the MQTT broker, and any Berry script, it can't see.
    /// </summary>
    public static OwnRulesAbility OwnRules { get; } = new(Reads: true, TurnsOff: true, MayHaveUnseen: true);

    /// <summary>The command that reads one <c>SetOption</c>: <c>SetOption73</c>, answered <c>{"SetOption73":"OFF"}</c>.</summary>
    public static string SetOption(int option)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(option);
        return string.Create(CultureInfo.InvariantCulture, $"{SetOptionCommand}{option}");
    }

    /// <summary>
    /// The button or switch a pin's function number <paramref name="code"/> in the answer to <see cref="GpioCommand"/>
    /// is (<c>GpioInit</c>): a button for <c>Button</c>, <c>Button_n</c>, <c>Button_i</c>, <c>Button_in</c> and the analog <c>ADC Button</c> and
    /// <c>ADC Button_i</c>, on an ESP32 also <c>Button_tc</c>, <c>Button_d</c> and <c>Button_id</c>; a switch for
    /// <c>Switch</c> and <c>Switch_n</c>, on an ESP32 also <c>Switch_d</c> (docs, Buttons and Switches, "Choose GPIO
    /// configuration"). Its number is the function's index plus one. Null for any other function. By the number, not
    /// the name, which the firmware's language translates (<c>D_SENSOR_BUTTON</c>).
    /// </summary>
    public static TasmotaInput? GpioInput(int code, bool esp32)
    {
        if (code < 0)
        {
            return null;
        }

        var number = (code & 31) + 1;
        return (code >> 5) switch
        {
            >= GpioKey1 and <= GpioKey1InvNp or GpioAdcButton or GpioAdcButtonInv => new TasmotaInput(TasmotaInputKind.Button, number),
            GpioSwt1 or GpioSwt1Np => new TasmotaInput(TasmotaInputKind.Switch, number),
            Esp32GpioKey1Tc or Esp32GpioKey1Pd or Esp32GpioKey1InvPd when esp32 => new TasmotaInput(TasmotaInputKind.Button, number),
            Esp32GpioSwt1Pd when esp32 => new TasmotaInput(TasmotaInputKind.Switch, number),
            _ => null,
        };
    }

    /// <summary>
    /// The relay a button or switch with this number switches on a device with <paramref name="relayCount"/> relays:
    /// its own number, and relay 1 when there is no relay with it ("If you define a button with a number higher than
    /// available power outputs it will default to controlling Power1", docs, Buttons and Switches;
    /// <c>ExecuteCommandPower</c>).
    /// </summary>
    public static int InputRelay(int number, int relayCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(relayCount, 1);
        return number <= relayCount ? number : 1;
    }

    /// <summary>
    /// The relays a button can switch by itself on a device with <paramref name="relayCount"/> relays
    /// (<c>ButtonHandler</c>), over rather than under: its own relay (<see cref="InputRelay"/>) at a single press; for
    /// Button1 also relays 2 to 5 at 2 to 5 presses ("Button1 can directly control up to five relays", docs), unless
    /// <c>SetOption13</c> takes single presses only; and with <c>SetOption11</c> and a <c>ButtonTopic</c> that is the
    /// device's own topic, the next relay at a double press (<c>SendKey</c> with <c>button_index + press_counter</c>,
    /// relay 1 when there is none).
    /// </summary>
    public static ChannelMask ButtonRelays(int button, int relayCount)
    {
        var relays = new List<int> { InputRelay(button, relayCount), InputRelay(button + 1, relayCount) };
        if (button == 1)
        {
            relays.AddRange(Enumerable.Range(1, Math.Min(relayCount, Button1MaxRelays)));
        }

        return ChannelMask.Of(relays);
    }

    /// <summary>
    /// The rule a switch in <c>SwitchMode</c> <paramref name="mode"/> makes on its relay (<c>SwitchHandler</c>; docs,
    /// Buttons and Switches, <c>SwitchMode</c>), as the Shelly's inputs do: <see cref="OwnRuleKind.InputEdge"/> for the
    /// modes where each change of the switch switches the relay (0 toggle, 1 and 2 follow, 7 "same as SwitchMode 0", 8
    /// to 10 the same with a second change within 0.5 s sending <c>HOLD</c> instead), as Shelly's <c>flip</c> and
    /// <c>follow</c>; <see cref="OwnRuleKind.InputToggle"/> for the push-button modes, where a press toggles the relay
    /// (3 to 6, 11 and 12) or turns it on (13 and 14), as Shelly's <c>momentary</c> and <c>activate</c>; none for 15 and
    /// 16, which "stop the switch from controlling power outputs". False for any other mode, which the firmware doesn't
    /// have.
    /// </summary>
    public static bool TrySwitchModeRule(int mode, out OwnRuleKind? kind)
    {
        kind = mode switch
        {
            0 or 1 or 2 or 7 or 8 or 9 or 10 => OwnRuleKind.InputEdge,
            3 or 4 or 5 or 6 or 11 or 12 or 13 or 14 => OwnRuleKind.InputToggle,
            _ => null,
        };
        return mode is >= 0 and <= MaxSwitchMode;
    }

    /// <summary>
    /// Whether the app may send <c>Interlock</c>, also without a value, to a device whose <c>State</c> answer named
    /// <paramref name="powers"/>: only when the firmware counts two relays or more. <c>CmndInterlock</c> counts
    /// <c>devices_present</c> less one for a light (<c>light_type</c>), and on a device with fewer than two any
    /// <c>Interlock</c> resets the setting (<c>Settings-&gt;flag.interlock = APP_INTERLOCK_MODE</c>): the app never changes
    /// the device's own rules without a person's press, so it never asks there, and such a device has no interlock.
    /// </summary>
    public static bool CanAskInterlock(TasmotaPowers powers)
    {
        return powers.Count - (powers.Light ? 1 : 0) > 1;
    }

    /// <summary>The command that reads one rule set: <c>Rule&lt;x&gt;</c> without a value.</summary>
    public static string RuleSet(int set)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(set, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(set, MaxRuleSets);
        return string.Create(CultureInfo.InvariantCulture, $"{RuleCommand}{set}");
    }

    /// <summary>
    /// The command that turns one rule set off and keeps its rules: <c>Rule&lt;x&gt; 0</c> ("<c>0</c> = disable
    /// Rule&lt;x&gt;", docs; <c>CmndRule</c> clears its bit of <c>Settings-&gt;rule_enabled</c>). The answer is the rule set as
    /// kept.
    /// </summary>
    public static string RuleSetOff(int set)
    {
        return RuleSet(set) + " 0";
    }

    /// <summary>
    /// The number of the pulse timer a relay uses: <c>(device -1) % MAX_PULSETIMERS</c>, plus one
    /// (<c>ExecuteCommandPower</c>), with <paramref name="timers"/> the number of pulse timers the device answered.
    /// </summary>
    public static int PulseTimer(int relay, int timers)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(relay, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(timers, 1);
        return ((relay - 1) % timers) + 1;
    }

    /// <summary>
    /// The command that turns one pulse timer off: <c>PulseTime&lt;x&gt; 0</c> ("<c>0</c> / <c>OFF</c> = disable use of
    /// PulseTime for Relay&lt;x&gt;", docs). The answer is <c>{"PulseTime1":{"Set":0,"Remaining":0}}</c>
    /// (<c>CmndPulsetime</c>).
    /// </summary>
    public static string PulseTimeOff(int timer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timer, 1);
        return string.Create(CultureInfo.InvariantCulture, $"{PulseTimeCommand}{timer} 0");
    }

    /// <summary>
    /// The command that disarms one timer and leaves the rest of it: <c>Timer&lt;x&gt; {"Enable":0}</c> (docs,
    /// <i>Timers</i>: "set all or individual parameters using JSON payload"; <c>CmndTimer</c> changes only the names
    /// given). Never <c>Timer&lt;x&gt; 0</c>, which clears the timer. The answer is the timer as kept.
    /// </summary>
    public static string TimerOff(int timer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timer, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timer, MaxTimers);
        return string.Create(CultureInfo.InvariantCulture, $"{TimerKey}{timer} {{\"{TimerEnableKey}\":0}}");
    }

    /// <summary>
    /// What the device does after a power cut, for every relay at once: the three of <see cref="PowerOnState"/> that a
    /// <c>PowerOnState</c> value means as it is (0, 3 and 1). The others (2, 4 and 5) are left out: the app shows them as
    /// unknown and never sets them.
    /// </summary>
    public static PowerOnAbility PowerOn { get; } = new([PowerOnState.Off, PowerOnState.AsBefore, PowerOnState.On], perRelay: false);

    /// <summary>A <c>PowerOnState</c> value as a state: 0 off, 1 on, 3 as before; null for 2, 4, 5 and anything else.</summary>
    public static PowerOnState? ToPowerOnState(int value)
    {
        return value switch
        {
            PowerOnOff => PowerOnState.Off,
            PowerOnSaved => PowerOnState.AsBefore,
            PowerOnOn => PowerOnState.On,
            _ => null,
        };
    }

    /// <summary>The <c>PowerOnState</c> value for a state the device has (<see cref="PowerOn"/>); throws for any other.</summary>
    public static int ToPowerOnValue(PowerOnState state)
    {
        return state switch
        {
            PowerOnState.Off => PowerOnOff,
            PowerOnState.AsBefore => PowerOnSaved,
            PowerOnState.On => PowerOnOn,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not a state the app sets on a Tasmota device."),
        };
    }

    /// <summary>
    /// The command that turns one relay on or off and leaves the others: <c>Power&lt;x&gt; On</c> or <c>Power&lt;x&gt; Off</c>
    /// (docs, "Control": "Control the corresponding power state"; <c>CmndPower</c>, <c>ExecuteCommandPower</c>).
    /// </summary>
    public static string Power(int relay, bool on)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(relay, 1);
        return string.Create(CultureInfo.InvariantCulture, $"Power{relay} {(on ? "On" : "Off")}");
    }

    /// <summary>The command that sets what the device does after a power cut: <c>PowerOnState &lt;n&gt;</c>.</summary>
    public static string SetPowerOn(PowerOnState state)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{PowerOnStateCommand} {ToPowerOnValue(state)}");
    }

    /// <summary>
    /// The key of a relay's state in an answer: <c>POWER</c> on a device with one relay, unless <c>SetOption26</c> is 1,
    /// and <c>POWER&lt;x&gt;</c> otherwise (docs, <c>SetOption26</c>; <c>GetPowerDevice</c>, <c>support.ino</c>).
    /// </summary>
    public static string PowerKey(int relay, bool indexed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(relay, 1);
        return indexed ? string.Create(CultureInfo.InvariantCulture, $"POWER{relay}") : "POWER";
    }

    /// <summary>
    /// The request target for a command, with the password when there is one: <c>/cm?user=admin&amp;password=…&amp;cmnd=…</c>
    /// (docs, "with Web Requests"), each value escaped, a space as <c>%20</c>. A secret when it has the password: never log
    /// it, and trace it only through <see cref="TasmotaTraceText.Redact"/>.
    /// </summary>
    public static string Target(string command, string password)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(password);
        var login = password.Length == 0 ? "" : $"user={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(password)}&";
        return $"{CommandPath}?{login}cmnd={Uri.EscapeDataString(command)}";
    }
}
