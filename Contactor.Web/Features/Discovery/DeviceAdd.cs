using Contactor.Boards;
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
    private readonly IStringLocalizer<Texts> _texts;
    private readonly ILogger<DeviceAdd> _logger;

    public DeviceAdd(
        BoardRegistry registry,
        BoardAddressHandler address,
        BoardRemoval removal,
        DeviceSearch search,
        IStringLocalizer<Texts> texts,
        ILogger<DeviceAdd> logger)
    {
        _registry = registry;
        _address = address;
        _removal = removal;
        _search = search;
        _texts = texts;
        _logger = logger;
    }

    /// <summary>
    /// What the device is, read with <paramref name="password"/> when it asks for one (its model and name); the search's
    /// own reading otherwise. Null with the outcome when it can't be read.
    /// </summary>
    public async Task<(DeviceProbe? Probe, DeviceAddOutcome Outcome)> IdentifyAsync(FoundDevice device, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.NeedsPassword)
        {
            return (device.Probe, DeviceAddOutcome.Added);
        }

        if (string.IsNullOrEmpty(password))
        {
            return (null, DeviceAddOutcome.PasswordMissing);
        }

        var probe = await _search.AskAgainAsync(device, password, cancellationToken);
        return probe.Outcome switch
        {
            DeviceProbeOutcome.Found when probe.Model is not null => (probe, DeviceAddOutcome.Added),
            DeviceProbeOutcome.PasswordRefused => (null, DeviceAddOutcome.WrongPassword),
            _ => (null, DeviceAddOutcome.NoAnswer),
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
        var (probe, outcome) = identified is { Model: not null } ? (identified, DeviceAddOutcome.Added) : await IdentifyAsync(device, password, cancellationToken);
        if (probe?.Model is not { } model)
        {
            return new DeviceAddResult(outcome == DeviceAddOutcome.Added ? DeviceAddOutcome.NoAnswer : outcome);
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
            error ??= await _address.SaveAsync(board.BoardId, device.Where.Endpoint.Host, device.Where.Endpoint.Port, userEmail, cancellationToken);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Adding a found device, a {Model}, failed")]
    private partial void LogAddFailed(Exception exception, string model);
}
