# Tasmota

How the app talks to devices that run Tasmota, the open-source firmware for ESP8266 and ESP32 devices, with 1 to 4
relays. What every board shares (`IRelayBoard`, `IBoardConnection`, the board catalogue) is in `docs/ARCHITECTURE.md`.

This project has the client, the adapters for the app and a simulator. It has no web or database code.

Nobody has tested the app on a real Tasmota device yet. The list in "To check on a real device" shows what is not
known.

This is part A of Issue #653: the relays, the password and the state after a power cut. The device's own rules
(Timers, Rules, `Interlock`, `PulseTime`, its buttons) come in part B. Until then the app says it can't tell whether the
device has any.

## Sources

Tasmota's own documentation, the page *Commands* (https://tasmota.github.io/docs/Commands/, its source
`docs/Commands.md` in https://github.com/tasmota/docs, branch `master`, read 2026-12-12):

| Section | What the app takes |
|---|---|
| How to use commands → *with Web Requests* | `GET /cm?cmnd=<command>`, with spaces and special characters as `%` hex codes, e.g. `/cm?cmnd=Power%20On`. With a password: `/cm?user=<username>&password=<password>&cmnd=…`, e.g. `user=admin&password=joker` |
| Commands List → *Control* | `Power<x>`: "Control the corresponding power state (also restarts PulseTime)", `0`/`off`, `1`/`on`, `2`/`toggle`. `PowerOnState`: "Control power state when the device is powered up", `0` off, `1` on, `2` toggle, `3` "switch relay(s) to their last saved state (default)", `4` "turn relay(s) on and disable further relay control", `5` with `PulseTime`. `PowerLock<x>` and `Interlock`, only for the list in "To check on a real device" |
| Commands List → *Management* | `State`: "Display current device state" |
| Commands List → *Wi-Fi* | `WebPassword`: "set webUI password (32 char limit) for user `WEB_USERNAME` (Default WEB_USERNAME = `admin`)" |
| Commands List → *MQTT* | `StateText<x>`: 1 is the `OFF` state text, 2 the `ON` state text |
| Commands List → *SetOptions* | `SetOption0` "Save power state and use after restart", 1 by default. `SetOption26` "Use indexes even when only one relay is present": `0` "messages use POWER (default)", `1` "messages use POWER1". `SetOption128` "Allow HTTP API access without Web referer check", 0 by default |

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
| `tasmota_support/support_tasmota.ino`, `ExecuteCommandPower` | Only relay `x`'s bit changes, then `MqttPublishPowerState(x)`. A relay locked with `PowerLock` "Only show state. Make no change". `Interlock` may turn other relays of its group off first (part B) |
| `support_tasmota.ino`, `MqttShowState` | `State`'s answer: `{"Time":…,"Uptime":…,"UptimeSec":<n>,"Heap":…,"SleepMode":…,"Sleep":…,"LoadAvg":…,"MqttCount":…` then `,"POWER<x>":"<state>"` for each device, then `"Wifi":{…}`, `"Hostname"` and `"IPAddress"` |
| `support_tasmota.ino`, `SetDevicePower`, `SetPowerOnState` | With `PowerOnState` 4 every relay is held on. At start, by `PowerOnState`: 0 and 5 off, 1 on, 2 the saved state toggled, 3 the saved state (with `SetOption0`), 4 on |
| `support_tasmota.ino`, `GetStateText`; `tasmota_support/settings.ino`; `my_user_config.h` | A relay's state is `StateText1` (`OFF`) or `StateText2` (`ON`) by default (`MQTT_STATUS_OFF`, `MQTT_STATUS_ON`). Also `WEB_USERNAME` `admin`, port 80 (`WEB_PORT`), and `APP_POWERON_STATE` 3 |
| `tasmota_support/support.ino`, `GetPowerDevice`, `GetStateNumber` | The key `POWER` with the relay's number added only when the device has more than one relay or `SetOption26` is 1. The words `off`, `on`, `toggle` and the others a command takes |
| `tasmota_xdrv_driver/xdrv_02_9_mqtt.ino`, `MqttPublishPowerState` | `Power<x>`'s answer: `{"POWER<x>":"ON"}`, logged at level INFO even without MQTT, so in the `/cm` answer |
| `include/tasmota.h` | `PowerOnStateOptions`, the names of the values 0 to 5 |

No community source is used.

## Models

One catalogue entry per relay count, 1 to 4: `tasmota-1` to `tasmota-4`, "Tasmota 1-relay device" to "Tasmota 4-relay
device". Tasmota runs on many devices (a Sonoff Basic, a Shelly flashed with Tasmota, a 4-channel board …), so the
entry is chosen by the number of relays. The device's `State` names one `POWER` key per relay; a device with another
number than the entry's is refused, with the number it has.

| | |
|---|---|
| Inputs | None the app reads |
| Changes | Polled, every 2 s (`Tasmota:PollSeconds`) |
| Pulse | None. `PulseTime` is a setting kept on the device, one of its own rules (part B) |
| After a power cut | One `PowerOnState` for every relay: off, as before or on |
| Own rules | The app can't tell yet (part B) |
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

The client reads an answer as follows:

- `State`: an object with a numeric `UptimeSec`, so not just any JSON. Either one `POWER` or `POWER1` to `POWER<n>`
  with none left out; each `"ON"` or `"OFF"`. Anything else is an answer it can't read: a device whose `StateText1`
  and `StateText2` aren't `OFF` and `ON` is refused in plain words. The number of keys is the device's relay count.
- `Power<x>`: the relay is taken when the answer names it in the state asked. Named in the other state (locked with
  `PowerLock`, or held on by `PowerOnState` 4), or not named (`{"Command":"Error",…}`), it is refused; the others of
  the command still go.
- `PowerOnState`: 0 is off, 1 on, 3 as before. 2 (toggle), 4 (on, with no control) and 5 (off, then on after
  `PulseTime`) are settings the app doesn't offer: every relay's state after a power cut shows as unknown, and the
  person can still choose off, as before or on. Choosing it on one relay's page sets it for every relay, and the page
  says so.
- 401 is a password needed (the app has none) or refused (the app has one). 404 is a device that has no `/cm`, so
  isn't Tasmota. Any other status, or an answer longer than 8,192 bytes, can't be read.

### Password

Tasmota checks `WebPassword` with the `user` and `password` arguments, the user always `admin` (`WEB_USERNAME`). The
password is never logged, traced or put in a message: a request's trace shows `user=…&password=…` and the command.
The 404 page repeats every argument, the password too, so the trace of a 404 shows only its status.

The firmware also takes HTTP Basic (`WebAuthenticate`). The app uses the arguments, as the documentation shows.

## The app's client

`TasmotaClient` polls through `BoardPoller`:

- Connect: `State`, the relay count checked, then `PowerOnState`. Connected only once the first poll after that
  answered.
- Each poll: `State`. `PowerOnState` again at most once a minute (`SettingsInterval`): nothing tells the app it
  changed. A `PowerOnState` that can't be read never fails the connect or the poll: the state after a power cut is
  unknown until the next read.
- A command: one `Power<x>` per relay of the mask, then `State` at once. Nothing is queued: without a connection it
  fails at once.
- Every request times out after 5 s (`RequestTimeout`), on the injected `TimeProvider`.
- After 3 failed polls the device counts as lost, and the client connects again with a growing wait. A refused password
  isn't tried again until a new one is saved or a person checks again.

## Settings

`Tasmota` in `appsettings.json`: `Host`, `Port` (80), `Password` (empty for none) and `PollSeconds` (2). The setup guide
and the Settings screen set the address and the password.

## The simulator

`TasmotaSimulator` is a small HTTP/1.1 server on the loopback interface that answers as the firmware's source above
does: `State` (`MqttShowState`'s object, byte for byte), `Power<x>`, `PowerOnState`, the 401, the 404 page, `Command`
`Error` and `Unknown`, each chunked with the device's headers. The tests and `Contactor.Simulator` use it.

- `UseIndexes` is `SetOption26`: a one-relay device names its relay `POWER1`.
- `SetPowerOnState` sets `PowerOnState` 0 to 5 "at the device"; 3 at start. 4 turns every relay on and holds it on.
- `FailRelays` locks relays as `PowerLock` does: `Power<x>` leaves one as it is, and the answer names its state.
- A power cut (`ISimulatedBoardPower`): every relay off and no answer; back, each relay as `PowerOnState` says, from
  the state last saved (every change is saved, as with `SetOption0` 1), and the uptime from 0.
- `ChangePassword` changes the password while the app runs.
- The `Referer` check: a command whose `Referer` doesn't name `tasmota-5A1B2C-6956`, `127.0.0.1` or `AppAddress` (the
  address the app reaches the simulator by, e.g. `host.docker.internal`) right after `http://` is closed without an
  answer, unless `AllowAnyReferer` (`SetOption128`) is set. By hand (curl, a browser), send `Referer: http://127.0.0.1/`.
- `Power0` (every relay), `PowerLock`, `Interlock`, `PulseTime`, blinking and `Backlog` aren't simulated.
- The simulator's page offers port 8190, because port 80 needs rights a developer doesn't have. It has controls for
  `PowerOnState` and, on a one-relay device, `SetOption26`.

## To check on a real device

> **Warning: check the first two points first, before anything is connected to the relays.**

- That `POWER1` is the relay marked 1 (or the only one) on the device, and so on.
- The relays after a power cut with `PowerOnState` 0, 1 and 3 (once with a relay on and once off), and that 3 needs
  `SetOption0` 1.
- That a device with lights, shutters or other "devices" (`devices_present`) counts them as `POWER` keys too, and that
  the app then refuses it for the wrong number of relays.
- That `State` on a real device has `UptimeSec` and the shape `MqttShowState` builds, also on an older firmware.
- The answer to `Power<x> On` on a real device, including with `Interlock` on, `PowerLock` set and `PulseTime` set
  (part B).
- That a device with `WebServer 1` (user level) answers its HTML page to `/cm`, which the app can't read.
- The 401 and its body with a wrong password, with a language other than English (`D_NEED_USER_AND_PASSWORD`, `language/en_GB.h`,
  is translated), and with no password set.
- That a `PowerOnState` changed on the device's own console shows in the app within a minute.
- That the device takes the app's requests with `SetOption128` 0, when the app has its IP address and when it has its host name, and what an IPv6 address gives (the source compares only `WiFi.localIP()`, with "TODO rework if IPv6").
- What the app gets from a device that turns its `Referer` away, e.g. when the app has a DNS name other than the device's host name: the source sends nothing.
