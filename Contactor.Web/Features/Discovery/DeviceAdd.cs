using System.Diagnostics;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Web.Features.Boards;
using Contactor.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Contactor.Web.Features.Discovery;

/// <summary>How adding one found device went.</summary>
public enum DeviceAddOutcome
{
    /// <summary>Added as a board, with its address and password saved; its connection is starting.</summary>
    Added,

    /// <summary>The device asks for a password and none was typed: nothing was sent or added.</summary>
    PasswordMissing,

    /// <summary>The device refused the password typed: nothing was added.</summary>
    WrongPassword,

    /// <summary>
    /// The password typed is one the app can't send to the device (<see cref="DeviceAddResult.Message"/> says why, as
    /// Settings does): nothing was sent or added.
    /// </summary>
    PasswordUnusable,

    /// <summary>The device didn't answer as it did in the search: nothing was added.</summary>
    NoAnswer,

    /// <summary>Making the board failed (<see cref="DeviceAddResult.Message"/> says why): nothing of it was left.</summary>
    Failed,
}

/// <summary>How adding one found device went, and its board when it was added.</summary>
public sealed record DeviceAddResult(DeviceAddOutcome Outcome, LiveBoard? Board = null, string? Message = null);

/// <summary>
/// Adds a device "Find devices on the network" found, as "Add a board" would with its steps
/// (<see cref="BoardRegistry.AddBoardAsync(BoardModel, string?, CancellationToken)"/>): its model by its number of relays,
/// its own name (made unique with a number, "Tasmota 2"), its password if it asks for one, then its address, and it is
/// finished at once. Nothing is sent to the device before it is added, but the same reads as the search once more, with
/// the password typed, for a device that asks for one: its number of relays can only be read with it. Nothing is
/// switched; once added, the board connects as any board does.
/// </summary>
public sealed partial class DeviceAdd
{
    private readonly BoardRegistry _registry;
    private readonly BoardAddressHandler _address;
    private readonly BoardRemoval _removal;
    private readonly DeviceSearch _search;
    private readonly BoardLoginText _login;
    private readonly IStringLocalizer<Texts> _texts;
    private readonly ILogger<DeviceAdd> _logger;

    public DeviceAdd(
        BoardRegistry registry,
        BoardAddressHandler address,
        BoardRemoval removal,
        DeviceSearch search,
        BoardLoginText login,
        IStringLocalizer<Texts> texts,
        ILogger<DeviceAdd> logger)
    {
        _registry = registry;
        _address = address;
        _removal = removal;
        _search = search;
        _login = login;
        _texts = texts;
        _logger = logger;
    }

    /// <summary>
    /// What the device is, read with <paramref name="password"/> when it asks for one (its model and name); the search's
    /// own reading otherwise. Null with the outcome when it can't be read, and for a password the app can't send, why,
    /// in words (nothing is sent then).
    /// </summary>
    public async Task<(DeviceProbe? Probe, DeviceAddOutcome Outcome, string? Message)> IdentifyAsync(FoundDevice device, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.NeedsPassword)
        {
            return (device.Probe, DeviceAddOutcome.Added, null);
        }

        if (string.IsNullOrEmpty(password))
        {
            return (null, DeviceAddOutcome.PasswordMissing, null);
        }

        if (PasswordProblem(device.Make, password) is { } problem)
        {
            return (null, DeviceAddOutcome.PasswordUnusable, _login.Problem(problem));
        }

        var probe = await _search.AskAgainAsync(device, password, cancellationToken);
        return probe.Outcome switch
        {
            DeviceProbeOutcome.Found when probe.Model is not null => (probe, DeviceAddOutcome.Added, null),
            DeviceProbeOutcome.PasswordRefused => (null, DeviceAddOutcome.WrongPassword, null),
            _ => (null, DeviceAddOutcome.NoAnswer, null),
        };
    }

    /// <summary>
    /// The name the device gets: its own, or its model's when it has none, made unique among <paramref name="taken"/>.
    /// </summary>
    public static string NameFor(DeviceProbe probe, IReadOnlyCollection<string> taken)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(taken);
        var own = probe.Name ?? probe.Model?.Name ?? "";
        return BoardRegistry.UniqueName(own, taken);
    }

    /// <summary>
    /// Adds the device as a board: identified first (<see cref="IdentifyAsync"/>), then made, its password saved before its
    /// address so its first connection has it, and finished. When saving fails, the board made is taken out again.
    /// Never throws for the device; a failure to make the board comes as <see cref="DeviceAddOutcome.Failed"/>.
    /// </summary>
    public async Task<DeviceAddResult> AddAsync(FoundDevice device, string? password, string userEmail, CancellationToken cancellationToken)
    {
        return await AddAsync(device, null, password, userEmail, cancellationToken);
    }

    /// <summary>
    /// As <see cref="AddAsync(FoundDevice, string?, string, CancellationToken)"/>, with what <see cref="IdentifyAsync"/>
    /// read of it already, so the device isn't asked twice; null asks it.
    /// </summary>
    public async Task<DeviceAddResult> AddAsync(FoundDevice device, DeviceProbe? identified, string? password, string userEmail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrWhiteSpace(userEmail);
        // Only a device read as found counts: a Devantech board that needs a password has its model too.
        var (probe, outcome, message) = identified is { Outcome: DeviceProbeOutcome.Found, Model: not null }
            ? (identified, DeviceAddOutcome.Added, null)
            : await IdentifyAsync(device, password, cancellationToken);
        if (probe?.Model is not { } model)
        {
            return new DeviceAddResult(outcome == DeviceAddOutcome.Added ? DeviceAddOutcome.NoAnswer : outcome, Message: message);
        }

        var name = NameFor(probe, [.. _registry.All.Select(b => b.Name)]);
        LiveBoard board;
        try
        {
            board = await _registry.AddBoardAsync(model, name, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAddFailed(ex, model.Id);
            return new DeviceAddResult(DeviceAddOutcome.Failed, Message: _texts["Discovery.AddFailed"]);
        }

        string? error;
        try
        {
            error = device.NeedsPassword
                ? await _address.SaveLoginAsync(board.BoardId, "", password, none: false, userEmail, cancellationToken)
                : null;
            error ??= await _address.SaveAsync(board.BoardId, device.Endpoint.Host, device.Endpoint.Port, userEmail, cancellationToken);
            if (error is null && !await _registry.FinishAddingAsync(board.BoardId, cancellationToken))
            {
                error = _texts["Boards.New.Gone"];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAddFailed(ex, model.Id);
            error = _texts["Discovery.AddFailed"];
        }

        if (error is not null)
        {
            // Nothing of it is left; it was never switched, so it is taken out as it is.
            await _removal.CancelAddingAsync(board.BoardId, userEmail, CancellationToken.None);
            return new DeviceAddResult(DeviceAddOutcome.Failed, Message: error);
        }

        return new DeviceAddResult(DeviceAddOutcome.Added, board);
    }

    // Why the app can't send the password typed to a device of this make, as Settings says it for its board: e.g. a
    // space in a Devantech board's password. Null when it can.
    private static LoginProblem? PasswordProblem(DeviceMake make, string password)
    {
        return make switch
        {
            DeviceMake.Tasmota => TasmotaModels.CheckPassword(password),
            DeviceMake.Shelly => ShellyModels.CheckPassword(password),
            DeviceMake.Devantech => DevantechModels.CheckPassword(password),

            // It never asks for one, so no password reaches this.
            DeviceMake.Vm208 => null,
            _ => throw new UnreachableException($"No password check for {make}."),
        };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Adding a found device, a {Model}, failed")]
    private partial void LogAddFailed(Exception exception, string model);
}
