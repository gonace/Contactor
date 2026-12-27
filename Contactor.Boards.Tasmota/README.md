# Tasmota

How the app talks to devices that run Tasmota, the open-source firmware for ESP8266 and ESP32 devices, with 1 to 4
relays. What every board shares (`IRelayBoard`, `IBoardConnection`, the board catalogue) is in `docs/ARCHITECTURE.md`.

This project has the client, the adapters for the app and a simulator. It has no web or database code.

Nobody has tested the app on a real Tasmota device yet. The list in "To check on a real device" shows what is not
known.

Issue #653 brings it in two parts. Part A: the relays, the password and the state after a power cut. Part B: the
device's own rules: the app reads the device's timers, rule sets, `Interlock` and `PulseTime`, and turns each off on a
person's press. Issue #667 adds the buttons and switches on its pins. Issue #674 adds the buttons' and switches' MQTT
topics, and a shutter's buttons, which the app reads but can't turn off. Buttons and switches a driver adds without a
pin, and Berry scripts, it can't see, so it says the device may have rules it can't see.

## Sources

Tasmota's own documentation, the page *Commands* (https://tasmota.github.io/docs/Commands/, its source
`docs/Commands.md` in https://github.com/tasmota/docs, branch `master`, read 2026-12-12):

| Section | What the app takes |
|---|---|
| How to use commands → *with Web Requests* | `GET /cm?cmnd=<command>`, with spaces and special characters as `%` hex codes, e.g. `/cm?cmnd=Power%20On`. With a password: `/cm?user=<username>&password=<password>&cmnd=…`, e.g. `user=admin&password=joker` |
| Commands List → *Control* | `Power<x>`: "Control the corresponding power state (also restarts PulseTime)", `0`/`off`, `1`/`on`, `2`/`toggle`. `PowerOnState`: "Control power state when the device is powered up", `0` off, `1` on, `2` toggle, `3` "switch relay(s) to their last saved state (default)", `4` "turn relay(s) on and disable further relay control", `5` with `PulseTime`. `PowerLock<x>`, only for the list in "To check on a real device" |
| Commands List → *Control* | `Interlock`: "Relay interlock mode and group selection", `0` "disable relay interlock for all relays (i.e., each relay is self-locking) *(default)*", `1` "set interlock mode for selected relays", groups "each separated by a space", e.g. `1,2 3,4` |
| Commands List → *Control* | `PulseTime<x>`, x = `1..32`: "Display the amount of `PulseTime` remaining on the corresponding Relay<x>". A value is "the duration to keep Relay<x> `ON` when `Power<x> ON` command is issued. After this amount of time, the power will be turned `OFF`". `0` / `OFF` "disable use of PulseTime for Relay<x>", `1..111` in 0.1 second steps, `112..64900` in seconds offset by 100 |
| Commands List → *Rules* | `Rule<x>`: `0` "disable Rule<x>", `1` "enable Rule<x>", `2` toggle, `4` to `10` one-shot and stop-on-error, `<value>` "define Rule<x>", `+<value>` "append to Rule<x>", `"` "clear Rule<x>". `Rule0`: "Same functionality as Rule<x> but affects all rulesets at once" (the app never sends it) |
| Commands List → *Management* | `State`: "Display current device state" |
| Commands List → *Management* | `Status`: "` ` = show abbreviated status information" (to find a device on the network, and its topics) |
| Commands List → *Management* | `DeviceName`: "Device name displayed in the webUI and used for HA autodiscovery", "(default = `FriendlyName1` value)" |
| Commands List → *Wi-Fi* | `WebPassword`: "set webUI password (32 char limit) for user `WEB_USERNAME` (Default WEB_USERNAME = `admin`)" |
| Commands List → *MQTT* | `StateText<x>`: 1 is the `OFF` state text, 2 the `ON` state text |
| Commands List → *Management* | `GPIO`: "Show current component assignments of the Module's configurable GPIO", `255` / `All` "Show component assignments for all the devices available GPIO" |
| Commands List → *Control* | `SwitchMode<x>`: "Index `0` applies to **all** switches", `0` toggle (default), `1` follow, `2` inverted follow, `3` pushbutton, `4` inverted pushbutton, `5` and `6` the same with hold, `7` "pushbutton toggle (0 = toggle, 1 = toggle)", `8` to `10` "multi change" toggle, follow and inverted follow, `11` and `12` "pushbutton with dimmer mode", `13` and `14` "pushon mode (1 = on, switch off must come from something else …)", `15` and `16` "send only an MQTT message on switch change" |
| Commands List → *MQTT* | `ButtonTopic`, `SwitchTopic`: `0` "disable use of MQTT button topic" (switch topic) *(default)*, `1` the device's own `%topic%`, `<value>` another topic. `FullTopic`: "Set MQTT full topic", by default `%prefix%/%topic%/`. `GroupTopic<x>`: "Set MQTT group topic", 1 to 4. `SetOption3`: "Enable MQTT", 1 by default (read 2026-12-27) |
| Commands List → *SetOptions* | `SetOption73` "Detach buttons from relays and send multi-press and hold MQTT messages instead", `SetOption114` "Detach switches from relays and send MQTT messages instead": `0` *(default)*, `1` enable. `SetOption1` "restrict to single to penta press and hold actions", `SetOption11` "Swap button single and double press", `SetOption13` "only single press action for immediate response" |
| Commands List → *SetOptions* | `SetOption0` "Save power state and use after restart", 1 by default. `SetOption26` "Use indexes even when only one relay is present": `0` "messages use POWER (default)", `1` "messages use POWER1". `SetOption128` "Allow HTTP API access without Web referer check", 0 by default |

The page *Blinds, Shutters and Roller Shades* (https://tasmota.github.io/docs/Blinds-and-Shutters/, its source
`docs/Blinds-and-Shutters.md`, same repository, read 2026-12-27):

| Section | What the app takes |
|---|---|
| *Button Control* | `ShutterButton<x> <button> <p1> <p2> <p3> <ph> <m1> <m2> <m3> <mh> <mi>`: a button of shutter x, a position for a single, double and triple press and a hold, MQTT flags for each, and `<mi>` "1 = send MQTT command to all shutters". `ShutterButton<x> <button> up 1` is `100 50 74 100 0 0 0 1 1` |
| *Commands* | `SetOption80` "Blinds and shutters support". `ShutterRelay<x>`: "the relay that controls the shutter's "up" movement … the relay for the "down" movement is the next one". "At least for Shutter mode 1 an interlock is mandatory" |

The page *Rules* (https://tasmota.github.io/docs/Rules/, its source `docs/Rules.md`, same repository and date): "After
defining a rule set, you have to enable it (turn it on) using `Rule<x> 1`. Similarly you can disable the rule set using
`Rule<x> 0`." A rule can run any command, `Power<x>` and `Rule<x>` included, so an enabled rule set may switch any relay.

The page *Timers* (https://tasmota.github.io/docs/Timers/, its source `docs/Timers.md`, same repository and date):

| Section | What the app takes |
|---|---|
| The introduction | "16 timers are programmable", set with `Timer<x>` "followed by a JSON payload with optional parameters", e.g. `Timer1 {"Enable":1,"Time":"02:23","Window":0,"Days":"--TW--S","Repeat":1,"Output":1,"Action":1}` |
| *Commands* | `Timers`: `0` "disable all timers", `1` "enable all timers", `2` "toggle all timers". `Timer<x>`, x = `1..16`: `0` "clear parameters", `1..16` "copy Timer<y> parameters", or a JSON payload "to set all or individual parameters" |
| *JSON Payload Anatomy* | `Enable`: `0` "disarm or disable timer", `1` "arm or enable timer". `Output`: `1..16`. `Action`: `0` off, `1` on, `2` toggle, `3` "RULE/BLINK": with rules (in all pre-compiled binaries) it triggers a rule `Clock#Timer=<timer>`, without them it blinks the output |

The page *Buttons and Switches* (https://tasmota.github.io/docs/Buttons-and-Switches/, its source
`docs/Buttons-and-Switches.md`, same repository and date):

| Section | What the app takes |
|---|---|
| *Switch* | "If you define a switch with a number higher than available power outputs it will default to controlling `Power1`." |
| *Button* → *Multi-Press Functions* | "`Button1` can directly control up to five relays. The number of the activated relay corresponds to the number of button presses and this feature is not present in the other buttons." A single press "Toggles the power state". "If you define a button with a number higher than available power outputs it will default to controlling `Power1`" |
| *Button* → *Changing Default Functionality*; *Detach Switches with…* → *SetOption114* | `SetOption73 1` detaches the buttons; `SetOption11` swaps a single and a double press; a `ButtonTopic` sends MQTT instead. *SetOption114*: "When `SetOption114 1` all switches are detached from their respective relays and will send MQTT messages instead" |

Where the documentation doesn't say what a command answers, the firmware's own source code says it. All of it is
from the tag `v16.0.0` of https://github.com/arendst/Tasmota (files under `tasmota/`):

| File, function | What the app takes |
|---|---|
| `tasmota_xdrv_driver/xdrv_01_9_webserver.ino`, the `WebServerDispatch` table and `HandleHttpCommand` | The route `cm`, for any method. A password check by `WebAuthenticate` (HTTP Basic, user `WEB_USERNAME`), else the `user` and `password` arguments; when they don't match, 401 with the JSON body `{"WARNING":"Need user=<username>&password=<password>"}`. A `cmnd` shorter than `MQTT_MAX_PACKET_SIZE` is run, and the answer, 200 and `application/json`, is every JSON message the command logged at level INFO or more important, their outer braces taken off, joined with "," and put in one pair of braces. Without `cmnd`: `{"WARNING":"Enter command cmnd="}` |
| `xdrv_01_9_webserver.ino`, `HttpCheckPriviledgedAccess` | Unless `SetOption128` is 1 (0 by default: `DISABLE_REFERER_CHK` is commented out in `my_user_config.h`), a request is turned away when its `Referer`, in capitals, doesn't have the device's own host name or IP address at index 7, right after `http://`; a request without a `Referer` too. Turned away, nothing is sent. So the app sends `Referer: http://<the address it was given>/`, which passes when that address is the device's IPv4 address or its own host name. With `WebServer 1` (user level) the device answers its main page instead |
| `xdrv_01_9_webserver.ino`, `WSContentBegin`, `WSHeaderSend` | Every answer without a length (`CONTENT_LENGTH_UNKNOWN`, so chunked), with the `Server` header `Tasmota/<version> (<hardware>)` |
| `xdrv_01_9_webserver.ino`, `HandleNotFound` | Any other path: 404, `text/plain`, a page that repeats the path, the method and every argument, the password too |
| `tasmota_support/support_command.ino`, `CommandHandler` | The command name in capitals, its index from its last digits (1 without), the data after the spaces. A command not carried out answers `{"Command":"Error","Input":"<command>"}`, an unknown one `{"Command":"Unknown","Input":"<command>"}` |
| `support_command.ino`, `CmndPower` | `Power<x>` for `x` from 1 to the number of devices runs `ExecuteCommandPower` for relay `x` alone. Another index answers nothing, so `Command` `Error` |
| `support_command.ino`, `CmndState` | `State` answers `MqttShowState` |
| `support_command.ino`, `CmndPowerOnState` | One setting, `Settings->poweronstate`, for every relay. A value from 0 to 5 is kept; 4 turns every relay on at once. The answer is the setting kept, `{"PowerOnState":<n>}` (`ResponseCmndNumber`) |
| `tasmota_support/support_tasmota.ino`, `ExecuteCommandPower` | Only relay `x`'s bit changes, then `MqttPublishPowerState(x)`. A relay locked with `PowerLock` "Only show state. Make no change". With `Interlock` on, turning a relay on first turns off every other relay of the first group it is in, each with its own `MqttPublishPowerState`. A relay turned on (off with `PowerOnState` 5) starts its pulse timer, number `(x - 1) % MAX_PULSETIMERS`, when its `PulseTime` isn't 0 |
| `support_tasmota.ino`, `Every100mSeconds` | A pulse timer that ends runs `ExecuteCommandPower` for its relays: on with `PowerOnState` 5 (`POWER_ALL_OFF_PULSETIME_ON`), otherwise off |
| `support_command.ino`, `CmndInterlock` | The relays it counts are `devices_present`, one less with a light (`light_type`). With 1 or fewer, any `Interlock`, even without a value, sets the switch back to `APP_INTERLOCK_MODE` and answers `{"Interlock":"OFF"}`: the app never sends `Interlock` to such a device and takes it as having no interlock. Otherwise a value with a comma sets the groups (a group of fewer than 2 relays is dropped), `0` and `1` set the switch, and the answer is `{"Interlock":"ON"` or `"OFF"`, then `,"Groups":"1,2 3,4"`, each group's relays with commas and the groups with spaces, every relay in one group when none is set |
| `support_command.ino`, `CmndPulsetime` | Without an index and a value: `{"PulseTime":{"Set":[…],"Remaining":[…]}}`, both with `MAX_PULSETIMERS` numbers. With one: `{"PulseTime<x>":{"Set":<n>,"Remaining":<n>}}`, x from 1 to `MAX_PULSETIMERS` (another answers nothing, so `Command` `Error`), a value from 0 to 65535 kept |
| `tasmota_xdrv_driver/xdrv_10_rules.ino`, `CmndRule` | `Rule<x>` for x from 1 to `MAX_RULE_SETS` (another: `Command` `Error`). A value from 0 to 10 switches the set (0 off, keeping its rules), `+` appends, `"` clears, any other text replaces the rules. The answer: `{"Rule<x>":{"State":"ON"` or `"OFF"`, `"Once"`, `"StopOnError"`, `"Length":<n>,"Free":<n>,"Rules":"<the rules>"}}`, the rules escaped by `EscapeJSONString` |
| `lib/default/jsmn-shadinger-1.0/src/JsonGenerator.cpp`, `EscapeJSONString` | Only `"`, `\`, new line, tab, carriage return, form feed and backspace are escaped |
| `tasmota_xdrv_driver/xdrv_04_light.ino`, `ResponseLightState` | A light adds `Dimmer`, `Dimmer1` or `Channel<n>` to `State`'s answer: how the app tells a light, so the relay count the firmware's `Interlock` uses |
| `support_tasmota.ino`, `MqttShowState` | `State`'s answer: `{"Time":…,"Uptime":…,"UptimeSec":<n>,"Heap":…,"SleepMode":…,"Sleep":…,"LoadAvg":…,"MqttCount":…` then `,"POWER<x>":"<state>"` for each device, then `"Wifi":{…}`, `"Hostname"` and `"IPAddress"` |
| `support_tasmota.ino`, `SetDevicePower`, `SetPowerOnState` | With `PowerOnState` 4 every relay is held on. At start, by `PowerOnState`: 0 and 5 off, 1 on, 2 the saved state toggled, 3 the saved state (with `SetOption0`), 4 on |
| `support_tasmota.ino`, `GetStateText`; `tasmota_support/settings.ino`; `my_user_config.h` | A relay's state is `StateText1` (`OFF`) or `StateText2` (`ON`) by default (`MQTT_STATUS_OFF`, `MQTT_STATUS_ON`). Also `WEB_USERNAME` `admin`, port 80 (`WEB_PORT`), and `APP_POWERON_STATE` 3 |
| `tasmota_support/support.ino`, `GetPowerDevice`, `GetStateNumber` | The key `POWER` with the relay's number added only when the device has more than one relay or `SetOption26` is 1. The words `off`, `on`, `toggle` and the others a command takes |
| `tasmota_xdrv_driver/xdrv_02_9_mqtt.ino`, `MqttPublishPowerState` | `Power<x>`'s answer: `{"POWER<x>":"ON"}`, logged at level INFO even without MQTT, so in the `/cm` answer |
| `include/tasmota.h` | `PowerOnStateOptions`, the names of the values 0 to 5. `MAX_TIMERS` 16, `MAX_RULE_SETS` 3, `MAX_RULE_SIZE` 512, `MAX_PULSETIMERS` 32, `MAX_INTERLOCKS` 16 |
| `tasmota_xdrv_driver/xdrv_09_timers.ino`, `CmndTimers` | `Timers` without a value answers `{"Timers":"ON"` (or `"OFF"`, `GetStateText`), then `,` and each timer's `PrepShowTimer`, then `}`. `0` and `1` set the switch for all timers, `2` toggles it |
| `xdrv_09_timers.ino`, `PrepShowTimer` | A timer as `"Timer<x>":{"Enable":<0/1>,"Mode":<n>,"Time":"<hh:mm>","Window":<n>,"Days":"<7 digits, Sunday first>","Repeat":<0/1>,"Output":<n>,"Action":<n>}` with `USE_SUNRISE` (`Mode` left out without it); `Output` only on a device with outputs (`devices_present`). For sunrise and sunset a time of 12:00 or more is a negative offset, shown with a `-` |
| `xdrv_09_timers.ino`, `CmndTimer` | `Timer<x>` for x from 1 to 16 only (another index answers nothing, so `Command` `Error`). A value of 0 clears the timer, 1 to 16 copies that timer; otherwise JSON, each name given changing only its part (`Enable` to `arm`, `Output` to `device`, kept only when below `devices_present`, otherwise 0), and `{"Timer<x>":"Invalid JSON"}` when it can't be parsed. The answer is `{` + `PrepShowTimer` + `}` |
| `xdrv_09_timers.ino`, `TimerEverySecond` | A timer runs only while `Timers` is on (`flag3.timers_enable`) and the timer is armed (`arm`), on its days at its time; then `arm` becomes its `Repeat`. Action 3 triggers a rule with rules or a script built in, otherwise every action goes to `ExecuteCommandPower(device + 1, action)` |
| `tasmota_support/support_tasmota.ino`, `ExecuteCommandPower` | A device number below 1 or above `devices_present` runs relay 1 |
| `include/i18n.h` | The names `Timer`, `Timers`, `Enable`, `Mode`, `Time`, `Window`, `Days`, `Repeat`, `Output`, `Action` and the text `Invalid JSON` |
| `my_user_config.h` | `USE_TIMERS` and `USE_SUNRISE` on, `TIMERS_ENABLED` false: `Timers` is off until a person turns it on. `USE_RULES` on. `APP_INTERLOCK_MODE` false, `APP_INTERLOCK_GROUP_1` `0xFF` (every relay), `APP_PULSETIME` 0; `settings.ino` puts them in the settings |
| `tasmota_support/support_command.ino`, `CmndGpio` | `Gpio 255` lists every pin that isn't a flash pin (`FlashPin` in `support.ino`), template pins too, as `{"GPIO<n>":{"<name><index>":<code>},…}`, its own example `{"GPIO0":{"None":0},"GPIO1":{"None":0},"GPIO2":{"Relay1":224},…}`. With `255` it only shows. The name is translated with the firmware's language (`kSensorNames`, `D_SENSOR_BUTTON` in `language/*.h`), so the app reads the code: function `code >> 5`, number `(code & 31) + 1` (`AGPIO`, `BGPIO`). On a device that can't show its pins: `{"GPIO":"Not supported"}` |
| `include/tasmota_template.h`, the `GPIO_…` list, `MAX_GPIO_PIN` | The functions that are buttons: `GPIO_KEY1`, `GPIO_KEY1_NP`, `GPIO_KEY1_INV`, `GPIO_KEY1_INV_NP` (1 to 4), `GPIO_ADC_BUTTON`, `GPIO_ADC_BUTTON_INV` (150, 151), and on an ESP32 only `GPIO_KEY1_TC` (169), `GPIO_KEY1_PD`, `GPIO_KEY1_INV_PD` (240, 241); switches: `GPIO_SWT1`, `GPIO_SWT1_NP` (5, 6), and on an ESP32 only `GPIO_SWT1_PD` (242). On an ESP8266 the numbers from 169 up are other functions. An ESP8266 has 18 pins (`MAX_GPIO_PIN`, 0 to 17), every ESP32 more: a pin from 18 up names an ESP32 |
| `support_command.ino`, `CmndSetoption`, `CmndSetoptionBase`, `SetoptionDecode` | `SetOption73` and `SetOption114` without a value (or a negative one) show the bit, `{"SetOption73":"OFF"}` (`ResponseCmndIdxChar`, `GetStateText`); `0` or `1` set it; a value above 1 is `Command` `Error`. `SetOption73` is `flag3.mqtt_buttons`, `SetOption114` `flag5.mqtt_switches`. |
| `support_command.ino`, `CmndSwitchMode` | `SwitchMode0` answers `{"SwitchMode":[…]}`, one mode for each of `MAX_SWITCHES_SET` (32) switches, its own example `{"SwitchMode":[2,2,2,2,2,2,2,2,2,2,0,0,…]}`; `SwitchMode<x>` `{"SwitchMode<x>":<n>}`. A value from 0 to `MAX_SWITCH_OPTION` - 1 (16) sets it |
| `tasmota_support/support_button_v4.ino`, `ButtonHandler` | Drivers that take a press first (`XdrvCall(FUNC_BUTTON_PRESSED)`, before `SetOption73` is looked at) can still switch relays: the shutter driver's `ShutterButton` does (`xdrv_27_shutter.ino`; on an ESP32 `xdrv_27_esp32_shutter.ino`, which also sets `SetOption73` 1 itself). Apart from them, with `SetOption73` 1 no button switches a relay itself. Otherwise a single press toggles relay `button`; `Button1`'s 2 to 5 presses toggle relays 2 to 5 (`MAX_RELAY_BUTTON1`), unless `SetOption13` (single press only); with `SetOption11` and a `ButtonTopic`, a double press sends `SendKey` for the next button number. A hold, with `SetOption1` 0, can reset the device or start `WifiConfig`, never a relay |
| `tasmota_support/support_switch_v4.ino`, `SwitchHandler` | With `SetOption114` 1 no switch switches a relay. Otherwise switch `x` sends `ExecuteCommandPower(x, …)` by its `SwitchMode`: 0, 7 and 8 toggle at each change; 1 and 9 follow, 2 and 10 follow inverted; 3 to 6, 11 and 12 toggle at a press; 13 and 14 turn on at a press; 15 and 16 send only a message |
| `support_tasmota.ino`, `SendKey` | With a `ButtonTopic` or `SwitchTopic` set and MQTT connected, a press is sent over MQTT instead of switching the relay (unless `SetOption61`); a rule that catches `Button<x>#State` or `Switch<x>#State` takes it instead too. With `SetOption73` 1 and a `ButtonTopic`, a button still sends `POWER<x>` `ON` over MQTT (`MqttButtonTopic`, `SendKey` with a state of 10 to 15, which `GetStateText` makes `ON`); with `SetOption114` 1 and a `SwitchTopic`, a switch still sends `POWER<x>`. `SendKey` takes the device's group topic as its own, and the device listens on its own topic, on every group topic set (`GroupTopic1` to `GroupTopic4`) and on its fallback topic (`xdrv_02_9_mqtt.ino`, `MqttConnected`, when `FullTopic` holds `%topic%`) |
| `xdrv_02_9_mqtt.ino`, `CmndButtonTopic`, `CmndSwitchTopic` (read 2026-12-27) | `ButtonTopic` and `SwitchTopic` without a value answer the stored text, `{"ButtonTopic":"0"}` (`ResponseCmndChar`). `0` (or `"`) stores `""` and answers `{"ButtonTopic":""}`; `1` copies the running topic; `2` stores `"0"`, the default (`MQTT_BUTTON_TOPIC`, `MQTT_SWITCH_TOPIC`). No restart. `SendKey` takes `""` and `"0"` as no topic, and expands a `%` in it (`Format`) |
| `xdrv_02_9_mqtt.ino`, `CmndFullTopic`, `CmndGroupTopic`; `support_command.ino`, `ResponseCmndAll` (read 2026-12-27) | `FullTopic` without a value answers `{"FullTopic":"%prefix%/%topic%/"}`. `GroupTopic` without an index or a value answers every group topic, `{"GroupTopic1":"tasmotas","GroupTopic2":"","GroupTopic3":"","GroupTopic4":""}` (`MAX_GROUP_TOPICS` 4, `tasmota.h`; `MQTT_GRPTOPIC` `tasmotas`) |
| `xdrv_02_9_mqtt.ino`, `MqttConnected`; `support_tasmota.ino`, `GetTopic_P`, `GetFallbackTopic_P` (read 2026-12-27) | The device listens on its own topic; while `FullTopic` holds `%topic%`, also on each group topic that is set and on its fallback topic `<MqttClient>_fb`. Without `%topic%` in `FullTopic`, every topic gives the same full topic as its own |
| `support_command.ino`, `CmndSetoptionBase` (read 2026-12-27) | `SetOption3` answers `{"SetOption3":"ON"}` as `SetOption73` does; setting it restarts the device, so the app only reads it |
| `support_tasmota.ino`, `GpioInit`; `support_button_v4.ino`, `ButtonInit`; `support_switch_v4.ino`, `SwitchInit` | Buttons and switches come from the pins, and also from drivers (`FUNC_ADD_BUTTON`, `FUNC_ADD_SWITCH`: an I/O expander, a Shelly Pro, Berry) and from some modules (the Sonoff Dual and CH4's button), which aren't on a pin |
| `include/tasmota.h` | `SwitchModeOptions`, the names of the modes 0 to 16, and `MAX_SWITCHES_SET` 32 |
| `tasmota_xdrv_driver/xdrv_27_shutter.ino` (ESP8266) and `xdrv_27_esp32_shutter.ino` (ESP32), `Xdrv27` (read 2026-12-27) | The whole shutter driver runs only with `SetOption80` 1; otherwise no driver decodes a `Shutter…` command, and `CommandHandler` answers `{"Command":"Unknown","Input":"…"}`, as a firmware without `USE_SHUTTER` does |
| The same files, `CmndShutterRelay` | `ShutterRelay` without an index or a value answers every shutter's start relay as a number, `{"ShutterRelay1":1,"ShutterRelay2":3}`, and `{}` with no shutter. The driver counts its shutters from 1 up to the first with start relay 0 (`shutters_present`). Each shutter owns its start relay and the next (`RelayShutterMask \|= 3 << (start - 1)`). `ShutterRelay<x> 0` removes the shutter, and "there must be a reboot" |
| The same files, `CmndShutterButton`; `support_command.ino`, `ResponseCmndIdxChar` | `ShutterButton<x>` without a value answers `{"ShutterButton<x>":"<text>"}`: `-` for none, otherwise each button as `<button> <p1> <p2> <p3> <ph> <m1> <m2> <m3> <mh> <mi>`, joined with `\|`. A position is a number, `t` (toggle) or `-`; on an ESP32 also a step, `++n` or `--n` (`" -%d"` with a negative step), and a tilt after `/`: `t` (toggle), `++n`, `--n` or a number, possibly negative. A step of 100 doesn't fit its `snprintf` (6 bytes) and cuts the answer short there; a tilt step is at most 90. Each MQTT flag is `1` or `-`. x is 1 to `MAX_SHUTTERS` 4 on an ESP8266, 1 to `MAX_SHUTTERS_ESP32` 16 on an ESP32. Buttons 1 to `MAX_SHUTTER_KEYS` 4 on an ESP8266, 1 to 32 on an ESP32. `ShutterButton<x> 0` clears shutter x's buttons on an ESP8266, but on an ESP32 also changes button 1 (`ShutterSettings.shutter_button[0]`) |
| The same files, `FUNC_BUTTON_PRESSED`, `ShutterButtonHandler` | A shutter's button press goes to the driver before `SetOption73` is looked at: it moves the shutter, switching its two relays, and doesn't toggle the button's own relay. The ESP32's driver sets `SetOption73` 1 at the first such press, for every button. With `<mi>` 1 the press is sent to every shutter through the group topic, so one button can move every shutter of the device |
| The same files, `ShutterRelayChanged`, `ShutterPowerOff`, `ShutterInit` | A shutter's relay switched by `Power<x>` starts a move, and the driver turns both relays off by itself when the travel time ends. In `ShutterMode` 1 the relays must be in an `Interlock` group: without one, the driver disables every shutter at the next start ("Relays are not in INTERLOCK … Shutter DISABLE") |
| `support_command.ino`, `CmndStatus` | `Status` without a value (index 1, payload -99; `CommandHandler` gives `Status1` the same) answers only `{"Status":{"Module":<n>,"DeviceName":"<name>","FriendlyName":[…],"Topic":…,"ButtonTopic":…,"Power":"<binary>","PowerLock":"<binary>","PowerOnState":<n>,"LedState":<n>,"LedMask":"<hex>","SaveData":<n>,"SaveState":<n>,"SwitchTopic":…,"SwitchMode":[32 numbers],"ButtonRetain":…,"SwitchRetain":…,"SensorRetain":…,"PowerRetain":…,"InfoRetain":…,"StateRetain":…,"StatusRetain":…}}`. `FriendlyName` has one name per device (`devices_present`, at most `MAX_FRIENDLYNAMES` 8), and `Power` counts lights too, so the relays are counted from `State`, as the client does; only `DeviceName` (to find a device) and `Topic`, `ButtonTopic` and `SwitchTopic` (its own rules) are taken from it. `Topic` is the running topic (`TasmotaGlobal.mqtt_topic`, already expanded), the other two the stored texts |
| `tasmota_support/settings.ino`, `SettingsDefaultSet`; `my_user_config.h` | `DeviceName` empty at first, so `FriendlyName1`, `FRIENDLY_NAME` `Tasmota` |
| `lib/default/Ext-printf/src/ext_printf.cpp`, `ToBinary` (`%*_b`) | `Power` and `PowerLock` in `Status`: the bits as `0` and `1`, highest first, at least one digit per device |
| `xdrv_01_9_webserver.ino`, `HandleHttpCommand`; `include/i18n.h`; `language/en_GB.h` | The 401 body: `{"` `D_RSLT_WARNING` `":"` `D_NEED_USER_AND_PASSWORD` `"}`, that is `{"WARNING":"Need user=<username>&password=<password>"}` in English. `WARNING` is the same in every language (`i18n.h`); the text is translated, so a device is known by the one key alone |
| `tasmota_support/support_command.ino`, `CommandHandler` | A firmware without `USE_TIMERS` doesn't know `Timers` or `Timer<x>`, one without `USE_RULES` `Rule<x>`: `{"Command":"Unknown","Input":"TIMERS"}`, `"Input":"RULE"` (the index 1 left out) |

No community source is used.

## Models

One catalogue entry per relay count, 1 to 4: `tasmota-1` to `tasmota-4`, "Tasmota 1-relay device" to "Tasmota 4-relay
device". Tasmota runs on many devices (a Sonoff Basic, a Shelly flashed with Tasmota, a 4-channel board …), so the
entry is chosen by the number of relays. The device's `State` names one `POWER` key per relay; a device with another
number than the entry's is refused, with the number it has.

| | |
|---|---|
| Inputs | None the app reads as inputs; its buttons and switches are own rules |
| Changes | Polled, every 2 s (`Tasmota:PollSeconds`) |
| Pulse | None. `PulseTime` is a setting kept on the device, one of its own rules |
| After a power cut | One `PowerOnState` for every relay: off, as before or on |
| Own rules | Its 16 timers, 3 rule sets, `Interlock`, `PulseTime`, the buttons and switches on its pins and their MQTT topics: read, and turned off on a person's press. A shutter's buttons: read, never changed. Buttons and switches a driver adds without a pin, and Berry scripts, it can't see |
| Login | A password only, at most 32 characters; none by default |
| Port | 80 |

## Protocol

Every command is one `GET /cm?cmnd=<command>` on its own connection (`Connection: close`), the command escaped (a
space is `%20`). With a password, `user=admin&password=<password>&` comes before `cmnd`, the password escaped.

| What | Command | Answer |
|---|---|---|
| Read the relays | `State` | `MqttShowState`'s object: `UptimeSec` and one `POWER` or `POWER<x>` per relay, `"ON"` or `"OFF"` |
| Turn a relay on or off | `Power<x> On`, `Power<x> Off` | `{"POWER<x>":"ON"}` (or `POWER` on a one-relay device), its state now |
| Read what the relays do after a power cut | `PowerOnState` | `{"PowerOnState":<n>}` |
| Set it | `PowerOnState 0`, `1` or `3` | `{"PowerOnState":<n>}`, the setting kept |
| Read the timers | `Timers` | `{"Timers":"ON","Timer1":{…},…,"Timer16":{…}}` |
| Turn off a timer | `Timer<x> {"Enable":0}` | `{"Timer<x>":{…}}`, the timer as kept |
| Read a rule set | `Rule1`, `Rule2`, `Rule3` | `{"Rule<x>":{"State":"ON",…,"Length":<n>,…}}` |
| Turn off a rule set | `Rule<x> 0` | the same, `"State":"OFF"`, its rules kept |
| Read the interlock | `Interlock` (2 relays or more only) | `{"Interlock":"ON","Groups":"1,2 3,4"}` |
| Turn it off | `Interlock 0` | `{"Interlock":"OFF","Groups":…}` |
| Read the pulse timers | `PulseTime` | `{"PulseTime":{"Set":[…],"Remaining":[…]}}` |
| Turn off a pulse timer | `PulseTime<x> 0` | `{"PulseTime<x>":{"Set":0,"Remaining":<n>}}` |
| Read the buttons and switches on the pins | `Gpio 255` | `{"GPIO0":{"Button1":32},"GPIO1":{"None":0},…}` |
| Read whether the buttons are detached | `SetOption73` (with buttons only) | `{"SetOption73":"OFF"}` |
| Read whether the switches are detached | `SetOption114` (with switches only) | `{"SetOption114":"OFF"}` |
| Read the topics | `Status` (with buttons or switches only) | `{"Status":{…,"Topic":"tasmota_5A1B2C","ButtonTopic":"0",…,"SwitchTopic":"0",…}}` |
| Read whether MQTT is on | `SetOption3` (with a button or switch topic set only) | `{"SetOption3":"ON"}` |
| Read the full topic | `FullTopic` (with MQTT on only) | `{"FullTopic":"%prefix%/%topic%/"}` |
| Read the group topics | `GroupTopic` (with MQTT on only) | `{"GroupTopic1":"tasmotas","GroupTopic2":"",…}` |
| Read the switch modes | `SwitchMode0` (with switches not detached, or a switch topic that reaches the device, only) | `{"SwitchMode":[0,0,…]}` |
| Read the shutters' relays | `ShutterRelay` (with buttons only) | `{"ShutterRelay1":3}`, `{}`, or `{"Command":"Unknown",…}` while the shutter driver doesn't run |
| Read a shutter's buttons | `ShutterButton<x>` (for each shutter there is) | `{"ShutterButton1":"1 100 50 74 100 - - - 1 1"}` or `{"ShutterButton1":"-"}` |
| Detach every button | `SetOption73 1` | `{"SetOption73":"ON"}` |
| Detach every switch | `SetOption114 1` | `{"SetOption114":"ON"}` |
| Clear the button topic | `ButtonTopic 0` | `{"ButtonTopic":""}` |
| Clear the switch topic | `SwitchTopic 0` | `{"SwitchTopic":""}` |

The client reads an answer as follows:

- `State`: an object with a numeric `UptimeSec`, so not just any JSON. Either one `POWER` or `POWER1` to `POWER<n>`
  with none left out; each `"ON"` or `"OFF"`. Anything else is an answer it can't read: a device whose `StateText1`
  and `StateText2` aren't `OFF` and `ON` is refused in plain words. The number of keys is the device's relay count.
- `Power<x>`: the relay is taken when the answer names it in the state asked. Named in the other state (locked with
  `PowerLock`, or held on by `PowerOnState` 4), or not named (`{"Command":"Error",…}`), it is refused; the others of
  the command still go.
- `Timers`: `"Timers"` `"ON"` or `"OFF"`, and `Timer1` to `Timer16`, each with a whole `Enable` of 0 or 1, `Output` of 1
  to 16 and `Action` of 0 to 3; the other names aren't read. A timer left out or a value outside those can't be read,
  and the rules are unknown until the next read. `{"Command":"Unknown",…}` is a firmware without timers: no timer
  rules. While `Timers` is on, each armed timer is a `Timer` rule on its relay, an output above the relay count being
  relay 1, whatever its action: action 3 may blink the relay (without rules) or start a rule (with them), and turning
  the timer off stops either.
- `Timer<x> {"Enable":0}`: the timer is off when the answer names it with `Enable` 0. Named otherwise, or not named
  (`Command` `Error`, `Invalid JSON`), it is refused; the other timers of the command still go.
- `Rule<x>`: `State` `"ON"` or `"OFF"` and a whole `Length` of 0 or more; the rules themselves are never read, traced or
  shown. `{"Command":"Unknown",…}` to `Rule1` is a firmware without rules: no rule sets. A set that is on and not empty
  is a `Rule` rule on every relay, as a rule can switch any relay or turn on another set. `Rule<x> 0` is off when the
  answer has `State` `"OFF"`.
- `Interlock`: `"ON"` or `"OFF"`, and `Groups` of relay numbers. While it is on, every relay in a group of two or more is
  an `Interlock` rule. `Interlock 0` is off when the answer says `"OFF"`. Never sent where the firmware counts one
  relay or fewer (see `CmndInterlock`): a one-relay device, or a two-relay one whose `State` shows a light.
- `PulseTime`: `Set` with 1 to 64 whole numbers from 0 to 65535. A relay whose pulse timer, `(x - 1) % 32 + 1`, is set
  above 0 has an `AutoOff` rule, or an `AutoOn` rule with `PowerOnState` 5, which turns it on at the end instead; while
  `PowerOnState` is unknown and a pulse timer is set, the own rules are unknown. `PulseTime<x> 0` is off when the
  answer's `Set` is 0.
- `Gpio 255`: each `GPIO<n>` key an object with one name and a whole code from 0 to 65535, at most 64 pins; the code
  says which pins are buttons and switches, and their numbers (see `tasmota_template.h`), never the name. An answer
  that names no pin can't be read. A button or switch named twice counts once.
- `SetOption73`, `SetOption114`: `"ON"` or `"OFF"`. `SetOption73 1` and `SetOption114 1` are taken when the answer says
  `"ON"`.
- `Status`: an object `Status` with `Topic`, `ButtonTopic` and `SwitchTopic` as strings; anything else can't be read.
  `FullTopic`: a string. `GroupTopic`: `GroupTopic1` to `GroupTopic4` as strings, one left out being empty.
  `SetOption3`: `"ON"` or `"OFF"`. `ButtonTopic 0` and `SwitchTopic 0` are taken when the answer names the topic as
  `""` or `"0"`.
- `ShutterRelay`: `ShutterRelay1` onward as whole numbers from 0 to 32, up to the first left out or 0, at most 16.
  `{"Command":"Unknown",…}` is no shutter; `Command` `Error`, or anything else, can't be read.
- `ShutterButton<x>`: a string, `-` or at most 32 entries joined with `|`, each 10 fields: a button from 1 to 32, four
  positions as the firmware writes them, and five flags `1` or `-`. Anything else can't be read, also a list the ESP32's
  120-character buffer cut short.
- `SwitchMode0`: 1 to 64 whole numbers from 0 to 255. A switch on a pin with no mode in the list, or a mode above 16,
  can't be read.
- The buttons, while `SetOption73` is 0: one unit, with an `InputToggle` rule (a press switches the relay, as a
  Shelly's `momentary` input) on every relay any button can switch: its own (relay 1 when there is none with its
  number), the next (a double press with `SetOption11` and a `ButtonTopic`), and for `Button1` relays 1 to 5. More
  rather than fewer: the app doesn't read `SetOption1`, `SetOption11`, `SetOption13` or the rules that catch a button,
  and a `ButtonTopic` that doesn't reach the device (the press goes to another device in its place) is left as it is:
  each can only take some of that away.
- The switches, while `SetOption114` is 0: one unit, with each switch's rule on its relay (relay 1 when there is none
  with its number), by its `SwitchMode`. Like the buttons, a `SwitchTopic` that doesn't reach the device and the rules
  that catch a switch are left as they are:

  | `SwitchMode` | Name (`SwitchModeOptions`) | What a change or press does (`SwitchHandler`; docs) | Rule |
  |---|---|---|---|
  | 0 | `TOGGLE` | each change toggles the relay | `InputEdge` |
  | 1 | `FOLLOW` | closed is on, open is off | `InputEdge` |
  | 2 | `FOLLOW_INV` | closed is off, open is on | `InputEdge` |
  | 3 | `PUSHBUTTON` | a press toggles it | `InputToggle` |
  | 4 | `PUSHBUTTON_INV` | an inverted press toggles it | `InputToggle` |
  | 5 | `PUSHBUTTONHOLD` | a press toggles it, a hold sends `HOLD` | `InputToggle` |
  | 6 | `PUSHBUTTONHOLD_INV` | the same, inverted | `InputToggle` |
  | 7 | `PUSHBUTTON_TOGGLE` | each change toggles it ("0 = toggle, 1 = toggle") | `InputEdge` |
  | 8 | `TOGGLEMULTI` | each change toggles it, a second within 0.5 s sends `HOLD` | `InputEdge` |
  | 9 | `FOLLOWMULTI` | follows, a second change within 0.5 s sends `HOLD` | `InputEdge` |
  | 10 | `FOLLOWMULTI_INV` | the same, inverted | `InputEdge` |
  | 11 | `PUSHHOLDMULTI` | a press toggles it, a hold dims | `InputToggle` |
  | 12 | `PUSHHOLDMULTI_INV` | the same, inverted | `InputToggle` |
  | 13 | `PUSHON` | a press turns it on, never off (as a Shelly's `activate`) | `InputToggle` |
  | 14 | `PUSHON_INV` | the same, inverted | `InputToggle` |
  | 15 | `PUSH_IGNORE` | only a message | none |
  | 16 | `PUSH_IGNORE_INV` | the same, inverted | none |

  `InputEdge` is as a Shelly's `flip` and `follow` inputs, `InputToggle` as its `momentary` and `activate`.
- A shutter's buttons (issue #674), for each shutter with a button on a pin: a `Shutter` rule on the shutter's two
  relays (those within the relay count), and on every shutter's relays when a button has `<mi>` 1, each naming the
  shutter: "Shutter 1". The app can't turn them off: no command does only that (`ShutterButton<x> 0` changes another
  shutter's button on an ESP32, `SetOption80 0` stops every shutter and the driver that turns a moving shutter's relays
  off, `ShutterRelay<x> 0` removes the shutter). So these rules are in no unit, and stay (`OwnRules.Stays`): the screens
  show them in a box of their own, "Contactor can't turn this off", and a person may keep them. Such a button isn't in
  the buttons' unit, as the driver takes its press. It is in the button topic's unit: the topic still sends its press.
  On an ESP8266 such a button is also listed "through MQTT" while its topic reaches the device, although the driver
  takes the press: more rather than fewer, and right on an ESP32.
- The button topic, while it reaches the device itself (issue #674): one unit, cleared with `ButtonTopic 0`. A press
  then switches the relay through the broker (`SendKey`). With `SetOption73` 1, every press sends `POWER<x> ON` for
  the button's own relay (relay 1 when there is none with its number): an `InputToggle` rule there, as a Shelly's
  `activate`. With `SetOption73` 0, the press goes through the topic in place of the device: the same rules as the
  buttons, behind both units, so "Turn off" sends `SetOption73 1` and `ButtonTopic 0`.
- The switch topic, while it reaches the device itself: one unit, cleared with `SwitchTopic 0`. Each switch sends
  `POWER<x>` by its `SwitchMode`, detached or not, for the relay with its own number (none past the last relay: there
  `POWER<x>` is `Command` `Error`), so the rule its mode makes there. The app doesn't read `SetOption19`, which stops a
  detached switch from sending: more rather than fewer.
- A topic reaches the device while `SetOption3` is on and the topic is set (not `""` or `"0"`), and then when it is the
  running `Topic` (from `Status`, already expanded), or `FullTopic` has no `%topic%`, or it is a group topic that is set,
  or it ends in `_fb` (the fallback topic `<MqttClient>_fb`; the app doesn't read `MqttClient`). A button or switch
  topic with a `%` in it counts too: `SendKey` expands it with the device's own MAC digits, which the app can't. A group
  topic with a `%` counts only when the topic is the same text: the app doesn't guess that it expands to the button's
  or switch's topic. The app can't see whether the broker is connected: MQTT on counts as "can switch". Each button and
  switch rule names where it comes from: "Button 1", "Switch 2, through MQTT".
- Not seen: buttons and switches a driver or module adds without a pin (an I/O expander, a Shelly Pro, the Sonoff
  Dual's button, Berry), and Berry scripts. An automation on the MQTT broker, or another device, that switches a relay.
  The shutter driver's own turn-off of its relays at the end of the travel time: an "on" from the app on a shutter's
  relay starts a move and doesn't last, an auto-off the app doesn't show.

> **Warning:** on a device with a shutter in `ShutterMode` 1, "Turn off" on the interlock (`Interlock 0`) leaves the
> shutter running until the next start. Then the shutter driver disables every shutter ("Relays are not in INTERLOCK").
> Keep the interlock on such a device.
- `PowerOnState`: 0 is off, 1 on, 3 as before. 2 (toggle), 4 (on, with no control) and 5 (off, then on after
  `PulseTime`) are settings the app doesn't offer: every relay's state after a power cut shows as unknown, and the
  person can still choose off, as before or on. Choosing it on one relay's page sets it for every relay, and the page
  says so.
- 401 is a password needed (the app has none) or refused (the app has one). 404 is a device that has no `/cm`, so
  isn't Tasmota. Any other status, or an answer longer than 8,192 bytes, can't be read.
- When the device refuses the connection, the client says why (a `ConnectionProblem`): `LoginNeeded` for a 401 when
  the app has no password, `LoginRefused` for a 401 when it has one, and `WrongModel` for a 404 or for a device with
  another number of relays (with that number and the model that has it).

### Password

Tasmota checks `WebPassword` with the `user` and `password` arguments, the user always `admin` (`WEB_USERNAME`). The
password is never logged, traced or put in a message: a request's trace shows `user=…&password=…` and the command.
The 404 page repeats every argument, the password too, so the trace of a 404 shows only its status.

The firmware also takes HTTP Basic (`WebAuthenticate`). The app uses the arguments, as the documentation shows.

## Finding devices on the network

"Find devices on the network" (`TasmotaProbe`, used by the app's `DeviceSearch`) asks an address `Status` with the
`Referer` the client sends, then `State`: a `{"Status":{…,"DeviceName":"…",…}}` answer is a Tasmota with that name, and
`State`'s `POWER` keys (as the client counts them) its relays. A 401 whose body is an object with the one key `WARNING`
(`HandleHttpCommand`) is a Tasmota with a password: no password is sent in the search; on "Add" the same two reads go
with the password typed (`user=admin&password=…`), and a 401 then is a wrong password. Anything else (a 404, another
JSON, no JSON, more than 8,192 bytes, no answer in 3 s) is no Tasmota. Nothing else is ever sent: no command that
switches a relay or changes a setting.

## The app's client

`TasmotaClient` polls through `BoardPoller`:

- Connect: `State`, the relay count checked, then `PowerOnState` and the own rules: `Timers`, `Rule1` to `Rule3`,
  `Interlock`, `PulseTime`, `Gpio 255`, and only as needed `SetOption73`, `SetOption114`, `Status`, `SetOption3`,
  `FullTopic`, `GroupTopic`, `SwitchMode0`, `ShutterRelay` and `ShutterButton<x>`. Connected only once the first poll after that answered.
- Each poll: `State`. `PowerOnState` and the own rules again at most once a minute (`SettingsInterval`): nothing tells the
  app they changed. One that can't be read never fails the connect or the poll: the state after a power cut, or the
  own rules, are unknown until the next read. A change of the rules alone comes as `OwnRulesChanged`.
- Turning off a relay's own rule, only on a person's press: the own rules read again, then one command for each
  timer, rule set, interlock, pulse timer, the buttons or the switches that make that rule now: `Timer<x> {"Enable":0}`,
  `Rule<x> 0`, `Interlock 0`, `PulseTime<x> 0`, `SetOption73 1` (every button), `SetOption114 1` (every switch),
  `ButtonTopic 0` or `SwitchTopic 0` (one moved to another relay since the person saw it is left alone; a rule nothing
  makes any more is taken without a request), then `State` and the own rules read back. Never `Timer<x> 0`, which would
  clear the timer, and never `Rule<x> "`, which would clear the rules. Turning off a rule set, the interlock, the
  buttons or the switches takes its rule on every relay: the device detaches only every button or every switch at
  once, so `GoesWith` names the others before the press. Never `Gpio`, `SwitchMode`, another `SetOption` with a
  value, `ButtonTopic 1` or `2`, `Topic`, `FullTopic` or `GroupTopic` with a value, and nothing to a shutter:
  never `ShutterButton<x>` or `ShutterRelay<x>` with a value, and never `SetOption80`. A turn-off of a `Shutter` rule
  is refused before anything is sent. The rule is taken once everything behind it is off; when some is and some isn't, it is
  partly off. No answer, a refused password, a moved address or a lost device stops the rest: what the device confirmed
  before that is returned, and the client reads it again at once (issue #644). When it confirmed nothing, the command
  throws. When the own rules can't be read again, nothing is sent. Nothing is sent to the own rules at a connect,
  a poll or a reconnect.
- A command: one `Power<x>` per relay of the mask, then `State` at once. Nothing is queued: without a connection it
  fails at once.
- A request without any answer has its connection aborted (`TcpRequestStream`), so a command stuck in the network isn't
  sent on after the app gave up on it (issue #711).
- Every request times out after 5 s (`RequestTimeout`), on the injected `TimeProvider`.
- After 3 failed polls the device counts as lost, and the client connects again with a growing wait. A refused password
  isn't tried again until a new one is saved or a person checks again.

## Settings

`Tasmota` in `appsettings.json`: `Host`, `Port` (80), `Password` (empty for none) and `PollSeconds` (2). The setup guide
and the Settings screen set the address and the password.

## The simulator

`TasmotaSimulator` is a small HTTP/1.1 server on the loopback interface that answers as the firmware's source above
does: `State` (`MqttShowState`'s object, byte for byte), `Power<x>`, `PowerOnState`, `Timers` and `Timer<x>` (with
`USE_SUNRISE`: clear, copy and JSON, `Invalid JSON`), `Rule<x>`, `Interlock` and `PulseTime<x>`, `Status` without a
value, with any index but 0 (`CmndStatus`'s object, byte for byte, with `DeviceName`, which a test may set; `Status0`
and `Status` with a value answer `Command` `Error`, as they aren't simulated), the 401, the 404 page, `Command` `Error`
and `Unknown`, each chunked with the device's headers. The tests and `Contactor.Simulator` use it.

- `UseIndexes` is `SetOption26`: a one-relay device names its relay `POWER1`.
- `SetPowerOnState` sets `PowerOnState` 0 to 5 "at the device"; 3 at start. 4 turns every relay on and holds it on.
- `FailRelays` locks relays as `PowerLock` does: `Power<x>` leaves one as it is, and the answer names its state.
- A power cut (`ISimulatedBoardPower`): every relay off and no answer; back, each relay as `PowerOnState` says, from
  the state last saved (every change is saved, as with `SetOption0` 1), and the uptime from 0.
- `ChangePassword` changes the password while the app runs.
- The `Referer` check: a command whose `Referer` doesn't name `tasmota-5A1B2C-6956`, `127.0.0.1` or `AppAddress` (the
  address the app reaches the simulator by, e.g. `host.docker.internal`) right after `http://` is closed without an
  answer, unless `AllowAnyReferer` (`SetOption128`) is set. By hand (curl, a browser), send `Referer: http://127.0.0.1/`.
- Its 16 timers, all cleared and `Timers` off at start, as by default. `SetTimer` and `SetTimersEnabled` set them "at
  the device", and `HasTimers` false is a firmware without timers. An armed timer with action 0, 1 or 2 runs now
  (`RunRuleAsync`, as `TimerEverySecond` would at its time, a timer that doesn't repeat disarming itself); action 3
  isn't run, as running rules and blinking aren't simulated. Timers are kept through a power cut.
- Its 3 rule sets, off and empty at start. `Rule<x>` sets, appends, clears and switches them, and answers as `CmndRule`
  (`Free` from 511, without the compression of `USE_UNISHOX_COMPRESSION`); `SetRuleSet` sets one "at the device", and
  `HasRules` false is a firmware without rules. The rules are kept, never run.
- `Interlock`, off at start with every relay in group 1, as by default: `Interlock` reads and sets it as `CmndInterlock`
  does, on a one-relay device setting it back to off, and `SetInterlock` sets it "at the device". While it is on,
  `Power<x> On` first turns off the other relays of the first group with `x`, each named in the answer.
- `PulseTime<x>`, 32 pulse timers, all 0 at start: `PulseTime` and `PulseTime<x>` read and set them as `CmndPulsetime`
  does, `Remaining` always 0, and `SetPulseTime` sets one "at the device". A pulse only ends by "Run now" on its
  relay's pulse timer: off, or on with `PowerOnState` 5, as `Every100mSeconds` does at its end.
- Buttons and switches 1 to 4, none at start, on an ESP8266's pins (buttons on GPIO0, 9, 10 and 14, switches on GPIO1,
  2, 3 and 16, the relays on GPIO12, 5, 4 and 15): `SetButton` and `SetSwitch` put one on its pin "at the device",
  `SetSwitchMode` sets its mode, `SetButtonsDetached` and `SetSwitchesDetached` set `SetOption73` and `SetOption114`.
  `Gpio` answers every pin as `Gpio 255` does, whatever its value (setting a pin isn't simulated); `SetOption73`,
  `SetOption114` and `SwitchMode<x>` read and set as the firmware does (the other `SetOption`s are unknown). While not
  detached, a button's single press and a switch's press or change (by its mode) are rules to "Run now".
- MQTT as by default: `SetOption3` on, `FullTopic` `%prefix%/%topic%/`, `GroupTopic1` `tasmotas`, `ButtonTopic` and
  `SwitchTopic` `0`, the running topic `tasmota_5A1B2C` in `Status`. `ButtonTopic` and `SwitchTopic` read and set as
  `CmndButtonTopic` does (`0`, `1`, `2` and a text), `SetOption3` reads and sets (without the restart), `FullTopic` and
  `GroupTopic` only read. `SetMqtt`, `SetButtonTopic`, `SetSwitchTopic`, `SetFullTopic` and `SetGroupTopic` set them "at
  the device". While a detached button's or switch's topic reaches the device, its press comes back as if through a
  connected broker: a rule to "Run now".
- Shutters 1 to 4, as on an ESP8266, the driver off at start: `SetShuttersOn` sets `SetOption80`, `SetShutterRelay` a
  shutter's start relay and `SetShutterButton` a button's shutter (with `<mi>` or not). `ShutterRelay` and
  `ShutterButton<x>` answer as `CmndShutterRelay` and `CmndShutterButton` do, each button as the docs' `up 1`
  (`1 100 50 74 100 - - - 1 1`); `Unknown` while the driver is off. Setting them isn't simulated. A shutter's button,
  detached or not, opens its shutter (its start relay on) under "Run now", and never toggles its own relay. The
  shutter's travel and its own turn-off aren't simulated.
- `Power0` (every relay), `PowerLock`, `Rule0`, running rules, a button's multi-press and hold, a broker (no message
  goes anywhere), a topic's press to another device, blinking and `Backlog` aren't simulated.
- The simulator's page offers port 8190, because port 80 needs rights a developer doesn't have. It has controls for
  `PowerOnState`, on a one-relay device `SetOption26`, and the timers: `Timers` on or off, each timer in use armed or
  not, one to add (a relay on, off or toggled every day at a time), a firmware without timers, and "Run now". Also the
  rule sets (each on or off, an example rule in it), a firmware without rules, `Interlock` on or off (with two relays
  or more), each relay's `PulseTime` set to 60 s (160) or 0, buttons and switches 1 to 4 on their pins, each switch's
  `SwitchMode`, `SetOption73` and `SetOption114`, and a shutter on the last two relays moved by button 1.

## To check on a real device

> **Warning: check the first two points first, before anything is connected to the relays.**

- That `POWER1` is the relay marked 1 (or the only one) on the device, and so on.
- The relays after a power cut with `PowerOnState` 0, 1 and 3 (once with a relay on and once off), and that 3 needs
  `SetOption0` 1.
- That a device with lights, shutters or other "devices" (`devices_present`) counts them as `POWER` keys too, and that
  the app then refuses it for the wrong number of relays.
- That `State` on a real device has `UptimeSec` and the shape `MqttShowState` builds, also on an older firmware.
- The answer to `Power<x> On` on a real device, including with `Interlock` on, `PowerLock` set and `PulseTime` set.
- That a device with `WebServer 1` (user level) answers its HTML page to `/cm`, which the app can't read.
- The 401 and its body with a wrong password, with a language other than English (`D_NEED_USER_AND_PASSWORD`, `language/en_GB.h`,
  is translated), and with no password set.
- That `Status` on a real device answers `CmndStatus`'s object with `DeviceName` (also on an older firmware, and with a
  name set in the web page), and that "Find devices on the network" finds it with that name and its relays.
- That the 401 body is `{"WARNING":"…"}` in another language too, so a device with a password is listed as needing one.
- That a `PowerOnState` changed on the device's own console shows in the app within a minute.
- That the device takes the app's requests with `SetOption128` 0, when the app has its IP address and when it has its host name, and what an IPv6 address gives (the source compares only `WiFi.localIP()`, with "TODO rework if IPv6").
- That `Timers` on a real device answers one object with the switch and all 16 timers (`Mode` in it, as with
  `USE_SUNRISE`), also on an ESP32 and an older firmware, and that the `/cm` answer isn't cut short at its length.
- That `Timer<x> {"Enable":0}` disarms only that timer, keeps its time, days, output and action, and shows on the
  device's own Timers page, also after a restart.
- That a timer armed or `Timers` turned on in the device's web page or console shows in the app within a minute.
- That a timer whose output is above the relay count switches relay 1, and what a timer with action 3 does with and
  without a rule that uses `Clock#Timer`.
- What a firmware built without timers answers to `Timers`.
- That `Rule1` to `Rule3` answer as `CmndRule` builds it, also with long rules (512 characters, compressed) and on an
  older firmware, and that the `/cm` answer isn't cut short; that `Rule<x> 0` keeps the rules and shows on the
  device's console, also after a restart; what a firmware without rules answers to `Rule1`.
- That a rule that turns on another rule set, after the app turned that set off, shows in the app within a minute.
- That `Interlock` answers `Groups` with every relay when no group was set, and that the app then shows every relay
  with an interlock rule; that `Interlock 0` on a device with a shutter in `ShutterMode` 1 disables the shutters at the
  next start, as the source says, and what the device shows then.
- That a device with a light counts one relay less for `Interlock`, and that its `State` names `Dimmer` or `Channel`.
- That `PulseTime` answers 32 numbers in `Set`, that `PulseTime<x> 0` stops only that relay's pulse, and what a relay
  does at the end of a pulse with `PowerOnState` 5.
- What the app gets from a device that turns its `Referer` away, e.g. when the app has a DNS name other than the device's host name: the source sends nothing.
- That `Gpio 255` answers every pin as `CmndGpio` builds it, also with a template, on an ESP32 and an older firmware, and
  with the names in another language; that the codes are as in `tasmota_template.h` v16.0.0 on older firmware too.
- That a button's press toggles its relay, `Button1`'s double press relay 2, and a button or switch past the last relay
  relay 1; what each `SwitchMode` does to the relay.
- That `SetOption73 1` and `SetOption114 1` stop every button and every switch on a pin, apart from those below, from switching a relay, and show in the
  device's console, also after a restart; that a button with `SetOption73` 1 and a `ButtonTopic`, and a switch with
  `SetOption114` 1 and a `SwitchTopic`, still switch their relay through MQTT; that a shutter's buttons move it with
  `SetOption73` 0 and 1 and never toggle their own relay, on an ESP8266 and on an ESP32.
- That `ShutterRelay` answers `{"ShutterRelay1":3}` with numbers (the source's comment shows strings), `{}` with
  `SetOption80` 1 and no shutter, and `Command` `Unknown` with `SetOption80` 0, also on an ESP32.
- That `ShutterButton<x>` answers `{"ShutterButton1":"1 100 50 74 100 - - - 1 1"}` for the docs' `up 1` (derived from
  the source, not quoted anywhere), `-` for a shutter without buttons, and what an ESP32 answers for a list longer than
  its 120-character buffer: a shutter with many buttons may overrun it, and the app then shows the rules as unknown.
- That a shutter's button with `<mi>` 1 moves the device's other shutters too, and that a shutter's relays switched by
  the app turn off by themselves at the end of the travel time.
- That a button or switch put on a pin, a `SwitchMode` changed, or `SetOption73` or `SetOption114` set at the device
  shows in the app within a minute.
- That `Status` answers `Topic` as the running topic, and `ButtonTopic` and `SwitchTopic` as the stored text; that
  `GroupTopic` answers all four, and `FullTopic` its text, also on an ESP32 and an older firmware.
- That a detached button whose `ButtonTopic` is the device's own topic, a group topic, the fallback topic, or any topic
  with a `FullTopic` without `%topic%`, turns its relay on at every press, and a detached switch whose `SwitchTopic` is
  follows its `SwitchMode`; that a topic of another device switches nothing here; that `ButtonTopic 0` and
  `SwitchTopic 0` stop it, without a restart, and stay after a restart. With `SetOption73` 0 and the device's own
  `ButtonTopic`: that one press toggles the relay once.
- That a group topic with a `%` (e.g. `GroupTopic2 grp_%06X`) which expands to the button's or switch's topic, which the
  app doesn't count, does switch the relay at a press.
- That a long rule set (more than `MAX_RULE_SIZE` - 3 characters) with a `{` in it, which `CmndRule` logs in parts at INFO
  (`xdrv_10_rules.ino`) and `HandleHttpCommand` copies into the `/cm` answer, makes the answer to `Rule<x>` one the app
  can't read, so every own rule shows as unknown.
- What a Shelly flashed with Tasmota, or a device with an I/O expander, answers to `Gpio 255` for its buttons and
  switches, which the app can't see.
