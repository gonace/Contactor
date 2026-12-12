using System.Globalization;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// Devices that run Tasmota, in the board catalogue: one entry per relay count, 1 to 4, as Tasmota runs on many devices
/// and none of its answers names a model the app could list. Each relay is one of the device's <c>Power</c> outputs
/// (<c>Power1</c> is relay 1). The login is the password of Tasmota's web server (<c>WebPassword</c>); the user is
/// always "admin", so the screens ask for the password only. The app reads the device's timers, rule sets,
/// <c>Interlock</c>, <c>PulseTime</c> and the buttons and switches on its pins as its own rules and turns them off on a
/// person's press (<see cref="TasmotaApi.OwnRules"/>); it can't see buttons and switches a driver adds without a pin, or
/// Berry scripts, so the person checks the device's own page for those. What the relays do after a power cut is one
/// setting for the whole device, <c>PowerOnState</c>, which the app reads and sets (<see cref="TasmotaApi.PowerOn"/>).
/// No inputs and no pulse.
/// </summary>
public static class TasmotaModels
{
    /// <summary>The firmware's name, as the setup guide lists it among the brands.</summary>
    public const string Brand = "Tasmota";

    public static BoardModel OneRelay { get; } = Create(1);

    public static BoardModel TwoRelays { get; } = Create(2);

    public static BoardModel ThreeRelays { get; } = Create(3);

    public static BoardModel FourRelays { get; } = Create(4);

    public static IReadOnlyList<BoardModel> All { get; } = [OneRelay, TwoRelays, ThreeRelays, FourRelays];

    /// <summary>Whether <paramref name="model"/> is one of these.</summary>
    public static bool IsTasmota(BoardModel model)
    {
        return All.Contains(model);
    }

    /// <summary>The entry for a device with this many relays, or null for a count the app has no entry for.</summary>
    public static BoardModel? ModelFor(int relayCount)
    {
        return relayCount is >= 1 and <= TasmotaApi.MaxRelayCount ? All[relayCount - 1] : null;
    }

    /// <summary>Why the device can't take this password, or null when it can; its English is its ToString.</summary>
    public static LoginProblem? CheckPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return password.Length > TasmotaApi.PasswordMaxLength
            ? new LoginProblem(LoginProblemKind.PasswordTooLong, MaxLength: TasmotaApi.PasswordMaxLength)
            : null;
    }

    private static BoardModel Create(int relays)
    {
        // "Tasmota 1-relay device" in full (BoardModel.Name), as the Denkovi kits are named by their relays.
        var name = string.Create(CultureInfo.InvariantCulture, $"{relays}-relay device");
        return new BoardModel(
            $"tasmota-{relays}",
            Brand,
            name,
            new BoardCapabilities(relays, InputCount: 0, ReportsChanges: false, OwnRules: TasmotaApi.OwnRules, PowerOn: TasmotaApi.PowerOn),
            TasmotaApi.DefaultPort,
            LoginMaxLength: TasmotaApi.PasswordMaxLength,
            PasswordOnly: true);
    }
}
