using System.Data.Common;
using System.Net;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Discovery;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Contactor.Tests.Web;

/// <summary>
/// Adding the devices "Find devices on the network" found (<see cref="DeviceAdd"/>): several at once, each with its own
/// name made unique, its model by its relays, its address, and the password typed for the one that asks for it.
/// </summary>
public sealed class DeviceAddTests
{
    private const string John = TwoBoards.John;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Three Tasmota devices all called "Tasmota", the last with a password: each becomes a finished board, "Tasmota",
    // "Tasmota 2" and "Tasmota 3", with its model, address and password. A missing or wrong password adds nothing, and
    // a wrong one is only sent once a person pressed "Add". Nothing is switched on any of them.
    [Fact]
    public async Task Should_AddSeveralDevices_WithUniqueNames_AndThePasswordTyped()
    {
        await using var first = new TasmotaSimulator(TasmotaModels.TwoRelays);
        first.Start();
        await using var second = new TasmotaSimulator(TasmotaModels.OneRelay);
        second.Start();
        await using var locked = new TasmotaSimulator(TasmotaModels.FourRelays, "joker", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        locked.Start();
        await using var app = new TestWebApp();
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var search = app.Services.GetRequiredService<DeviceSearch>();
        var add = app.Services.GetRequiredService<DeviceAdd>();
        List<FoundDevice> found = [];
        await search.SearchAsync([At(10, first.Port), At(11, second.Port), At(12, locked.Port)], u => { if (u.Found is { } d) { found.Add(d); } }, Cancel);
        found = [.. found.OrderBy(d => d.Where.Address.GetAddressBytes()[3])];
        Assert.Equal(3, found.Count);
        Assert.True(found[2].NeedsPassword);

        Assert.Equal(DeviceAddOutcome.PasswordMissing, (await add.AddAsync(found[2], "", John, Cancel)).Outcome);
        Assert.Equal(DeviceAddOutcome.WrongPassword, (await add.AddAsync(found[2], "wrong", John, Cancel)).Outcome);
        Assert.Single(registry.All);

        var added = new List<LiveBoard>();
        foreach (var (device, password) in found.Zip([null, null, "joker"]))
        {
            var result = await add.AddAsync(device, password, John, Cancel);
            Assert.Equal(DeviceAddOutcome.Added, result.Outcome);
            added.Add(result.Board!);
        }

        Assert.Equal(["Tasmota", "Tasmota 2", "Tasmota 3"], added.Select(b => b.Name));
        Assert.Equal([TasmotaModels.TwoRelays.Id, TasmotaModels.OneRelay.Id, TasmotaModels.FourRelays.Id], added.Select(b => b.Model!.Id));
        Assert.Equal([first.Port, second.Port, locked.Port], added.Select(b => b.Endpoint.Port));
        Assert.All(added, b => Assert.Equal("127.0.0.1", b.Endpoint.Host));
        Assert.All(added, b => Assert.False(b.IsUnfinished));
        Assert.Equal(new BoardLogin("", "joker"), added[2].Login);
        Assert.True(added[0].Login.IsNone);

        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Equal(4, await db.Boards.CountAsync(Cancel));
        Assert.Equal(4, await db.Relays.CountAsync(r => r.BoardId == added[2].BoardId, Cancel));

        // The device with the password was asked without it in the search, then with the wrong one, then the right one.
        Assert.Equal(
            [TasmotaApi.StatusCommand, TasmotaApi.StatusCommand + " (with password)", TasmotaApi.StatusCommand + " (with password)", TasmotaApi.State + " (with password)"],
            locked.Received.Take(4));
        Assert.All([first, second, locked], s => Assert.Equal((byte)0, s.Relays));
    }

    // Two Shelly devices: one with a password and a name of its own, which is read only on "Add", signed with the password
    // typed (the search sent none), and one without a name, which keeps its model's name.
    [Fact]
    public async Task Should_NameAShelly_ByItsOwnName_ReadWithThePasswordTyped_OrByItsModel()
    {
        await using var locked = new ShellySimulator(ShellyModels.TwoRelays, "secret", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { DeviceName = "Pump house" };
        locked.Start();
        await using var plain = new ShellySimulator(ShellyModels.OneRelay);
        plain.Start();
        await using var app = new TestWebApp();
        var search = app.Services.GetRequiredService<DeviceSearch>();
        var add = app.Services.GetRequiredService<DeviceAdd>();
        List<FoundDevice> found = [];
        await search.SearchAsync([At(10, locked.Port), At(11, plain.Port)], u => { if (u.Found is { } d) { found.Add(d); } }, Cancel);
        found = [.. found.OrderBy(d => d.Where.Address.GetAddressBytes()[3])];
        Assert.Equal([true, false], found.Select(d => d.NeedsPassword));
        Assert.Null(found[0].Probe.Name);
        Assert.DoesNotContain(locked.Received, r => r.EndsWith("(signed)", StringComparison.Ordinal));
        Assert.DoesNotContain(ShellyApi.SysGetConfig, locked.Received);

        var first = await add.AddAsync(found[0], "secret", John, Cancel);
        var second = await add.AddAsync(found[1], null, John, Cancel);

        Assert.Equal(DeviceAddOutcome.Added, first.Outcome);
        Assert.Equal(("Pump house", ShellyModels.TwoRelays.Id), (first.Board!.Name, first.Board.Model!.Id));
        Assert.Contains(ShellyApi.SysGetConfig + " (signed)", locked.Received);
        Assert.Equal(DeviceAddOutcome.Added, second.Outcome);
        Assert.Equal(ShellyModels.OneRelay.Name, second.Board!.Name);
        Assert.Contains(ShellyApi.SysGetConfig, plain.Received);
        Assert.All([locked, plain], s => Assert.Equal((byte)0, s.Relays));
    }

    // A VM208 found on the network becomes a finished board: the VM208 model, its model's name (its status names no
    // board), its address and port, and no login; nothing is sent to it before it is added, and nothing switches it.
    [Fact]
    public async Task Should_AddAVm208_AsItsModel_WithItsAddress_AndNoLogin()
    {
        await using var vm208 = new Vm208Simulator();
        vm208.Start();
        await using var app = new TestWebApp();
        var search = app.Services.GetRequiredService<DeviceSearch>();
        var add = app.Services.GetRequiredService<DeviceAdd>();
        List<FoundDevice> found = [];
        await search.SearchAsync([At(10, vm208.Port)], u => { if (u.Found is { } d) { found.Add(d); } }, Cancel);
        var device = Assert.Single(found);
        var asked = vm208.ReceivedRequests.Count;

        var result = await add.AddAsync(device, null, John, Cancel);

        Assert.Equal(DeviceAddOutcome.Added, result.Outcome);
        var board = result.Board!;
        Assert.Equal((Vm208Model.Model.Name, Vm208Model.Model.Id), (board.Name, board.Model!.Id));
        Assert.Equal(new BoardEndpoint("127.0.0.1", vm208.Port), board.Endpoint);
        Assert.True(board.Login.IsNone);
        Assert.False(board.IsUnfinished);
        Assert.Equal(3, asked);
        Assert.DoesNotContain(vm208.ReceivedRequests, r => !r.StartsWith("GET ", StringComparison.Ordinal) && !r.StartsWith("POST /rpc", StringComparison.Ordinal));
        Assert.Equal((byte)0, vm208.Relays);
    }

    // A Devantech board with a TCP password, found on its command port: a wrong password adds nothing, one the app can't
    // send (a space) is never sent and says why as Settings does, and the right one makes it a finished board of its
    // model, at its command port, with the password as its login (no user name). The search sent no password, and
    // nothing switched a relay.
    [Fact]
    public async Task Should_AddADevantechBoard_WithThePasswordTyped()
    {
        await using var locked = new DevantechSimulator(DevantechModels.Eth008, "apple", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        locked.Start();
        await using var app = new TestWebApp();
        var search = app.Services.GetRequiredService<DeviceSearch>();
        var add = app.Services.GetRequiredService<DeviceAdd>();
        List<FoundDevice> found = [];
        await search.SearchAsync([At(10, ClosingPort.Port, locked.Port)], u => { if (u.Found is { } d) { found.Add(d); } }, Cancel);
        var device = Assert.Single(found);
        Assert.True(device.NeedsPassword);
        Assert.DoesNotContain(DevantechTraceText.HiddenPassword, locked.ReceivedRequests);

        Assert.Equal(DeviceAddOutcome.WrongPassword, (await add.AddAsync(device, "pear", John, Cancel)).Outcome);
        var sent = locked.ReceivedRequests.Count;
        var unusable = await add.AddAsync(device, "app le", John, Cancel);
        var why = app.Services.GetRequiredService<BoardLoginText>().Problem(new LoginProblem(LoginProblemKind.PasswordCharacters));
        Assert.Equal(new DeviceAddResult(DeviceAddOutcome.PasswordUnusable, Message: why), unusable);
        Assert.Equal(sent, locked.ReceivedRequests.Count);
        var result = await add.AddAsync(device, "apple", John, Cancel);

        Assert.Equal(DeviceAddOutcome.Added, result.Outcome);
        var board = result.Board!;
        Assert.Equal((DevantechModels.Eth008.Name, DevantechModels.Eth008.Id), (board.Name, board.Model!.Id));
        Assert.Equal(new BoardEndpoint("127.0.0.1", locked.Port), board.Endpoint);
        Assert.Equal(new BoardLogin("", "apple"), board.Login);
        Assert.False(board.IsUnfinished);
        Assert.Equal(0UL, locked.Relays);
    }

    // A board reads its saved address and login from its row as its connection starts (LiveBoard.ApplySavedAsync). A
    // row read before a person's save, and applied after it, must not put back what the save replaced: a device found
    // on the network is saved right after it is added, while that first read may still be under way. Here the read is
    // held after it read the row, the login and address are saved, and the old row comes too late to undo them.
    [Fact]
    public async Task Should_KeepASavedLoginAndAddress_WhenARowReadBeforeTheSaveComesLater()
    {
        using var reads = new RowReadHeld();
        await using var app = new TestWebApp(configureServices: services => services.ConfigureDbContext<ContactorDbContext>(o => o.AddInterceptors(reads)));
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var address = app.Services.GetRequiredService<BoardAddressHandler>();
        var board = Assert.Single(registry.All);
        Assert.True(board.Login.IsNone);

        reads.HoldNext(sql => sql.Contains("FROM \"Board\" AS", StringComparison.Ordinal));
        var applying = board.ApplySavedAsync(Cancel);
        await BoardTestRig.WaitUntilAsync(() => reads.Held);
        Assert.False(applying.IsCompleted);
        Assert.Null(await address.SaveLoginAsync(board.BoardId, "john", "secret", none: false, John, Cancel));
        Assert.Null(await address.SaveAsync(board.BoardId, "127.0.0.1", 9761, John, Cancel));
        reads.Release();
        await applying;

        Assert.Equal(new BoardLogin("john", "secret"), board.Login);
        Assert.Equal(new BoardEndpoint("127.0.0.1", 9761), board.Endpoint);

        // With nothing saved meanwhile, the row is used as ever.
        await board.ApplySavedAsync(Cancel);
        Assert.Equal(new BoardLogin("john", "secret"), board.Login);
    }

    // A save during the read makes the row be read again, not dropped: what else changed on the row meanwhile (here its
    // address, as saved through the model the board had before) comes with the login saved, and both are used.
    [Fact]
    public async Task Should_ReadTheRowAgain_WhenASaveCameDuringTheRead()
    {
        using var reads = new RowReadHeld();
        await using var app = new TestWebApp(configureServices: services => services.ConfigureDbContext<ContactorDbContext>(o => o.AddInterceptors(reads)));
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var address = app.Services.GetRequiredService<BoardAddressHandler>();
        var board = Assert.Single(registry.All);

        reads.HoldNext(sql => sql.Contains("FROM \"Board\" AS", StringComparison.Ordinal));
        var applying = board.ApplySavedAsync(Cancel);
        await BoardTestRig.WaitUntilAsync(() => reads.Held);
        Assert.False(applying.IsCompleted);
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel))
        {
            var row = await db.Boards.SingleAsync(b => b.Id == board.BoardId, Cancel);
            (row.Host, row.Port) = ("127.0.0.1", 9762);
            await db.SaveChangesAsync(Cancel);
        }

        Assert.Null(await address.SaveLoginAsync(board.BoardId, "john", "secret", none: false, John, Cancel));
        reads.Release();
        await applying;

        Assert.Equal(new BoardLogin("john", "secret"), board.Login);
        Assert.Equal(new BoardEndpoint("127.0.0.1", 9762), board.Endpoint);
    }

    // A device whose board can't be saved all the way (here its address is refused) leaves nothing: no row, no relays,
    // no live board, and its name is free again.
    [Fact]
    public async Task Should_LeaveNothing_WhenTheBoardCantBeSaved()
    {
        await using var app = new TestWebApp();
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var add = app.Services.GetRequiredService<DeviceAdd>();
        var before = registry.All.Select(b => b.BoardId).ToList();
        var device = new FoundDevice(
            new SearchAddress(IPAddress.Parse("192.168.1.10"), new BoardEndpoint("not a host", 80)),
            DeviceMake.Tasmota,
            new DeviceProbe(DeviceProbeOutcome.Found, TasmotaModels.OneRelay, "Plug"));

        var result = await add.AddAsync(device, null, John, Cancel);

        Assert.Equal(DeviceAddOutcome.Failed, result.Outcome);
        Assert.NotNull(result.Message);
        Assert.Null(result.Board);
        Assert.Equal(before, registry.All.Select(b => b.BoardId));
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Equal(before, await db.Boards.Select(b => b.Id).ToListAsync(Cancel));
        Assert.False(await db.Relays.AnyAsync(r => !before.Contains(r.BoardId), Cancel));
    }

    // An address of 192.168.1.0/24 whose device the test runs on 127.0.0.1, with no Devantech board on its command port.
    private static SearchAddress At(int host, int port)
    {
        return At(host, port, ClosingPort.Port);
    }

    // The same, with what answers on its Devantech command port.
    private static SearchAddress At(int host, int port, int tcpPort)
    {
        return new SearchAddress(IPAddress.Parse($"192.168.1.{host}"), new BoardEndpoint("127.0.0.1", port), new BoardEndpoint("127.0.0.1", tcpPort));
    }

    /// <summary>
    /// Holds the test's own next query whose SQL matches once it has read its rows, until <see cref="Release"/>: what it
    /// read is from before anything saved meanwhile. The app reads the same rows itself as it starts, at its own pace:
    /// those reads are never held (issue #700). Disposing it releases it.
    /// </summary>
    private sealed class RowReadHeld : DbCommandInterceptor, IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Set in the test's own flow, and so in what it calls; the app's background services don't have it.
        private readonly AsyncLocal<bool> _own = new();
        private Func<string, bool>? _match;
        private int _held;

        public bool Held => Volatile.Read(ref _held) == 1;

        public void HoldNext(Func<string, bool> match)
        {
            _own.Value = true;
            Volatile.Write(ref _match, match);
        }

        public void Release()
        {
            _released.TrySetResult();
        }

        public void Dispose()
        {
            Release();
        }

        // Once the query has read its rows (and the board's row is made from them), before its reader closes.
        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command,
            DataReaderClosingEventData eventData,
            InterceptionResult result)
        {
            if (_own.Value && Volatile.Read(ref _match) is { } match && match(command.CommandText) && Interlocked.CompareExchange(ref _match, null, match) == match)
            {
                Volatile.Write(ref _held, 1);
                await _released.Task;
            }

            return result;
        }
    }
}
