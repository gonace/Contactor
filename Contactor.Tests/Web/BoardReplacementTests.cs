using Contactor.Boards;
using Contactor.Boards.Velleman;
using Contactor.Tests.Boards;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Events;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Inputs;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Contactor.Tests.Web;

/// <summary>
/// Replacing a board (Issue #32, <see cref="BoardReplacements"/> and <see cref="BoardReplacement"/>): the new board made
/// for it, held apart and taken out on Cancel; the replace keeping what was chosen, after a backup and with the old
/// board's relays off first; and every way it changes nothing.
/// </summary>
public sealed class BoardReplacementTests
{
    private const string John = TwoBoards.John;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // The done-when: a VM201 replaced by a VM204, both simulated. Relays 1 and 2 swap places and keep their names, the
    // group (3 → 5 → 4) keeps its steps but relay 5's, the schedules of what stays are kept, relays 5 to 8 and what was theirs go, the VM201's relays are
    // turned off first, the board's default name becomes the VM204's, and the board then runs as the VM204.
    [Fact]
    public async Task Should_ReplaceAVm201ByAVm204_KeepingWhatWasChosen()
    {
        await using var vm201 = new Vm201Simulator();
        vm201.Start();
        await using var vm204 = new Vm204Simulator();
        vm204.Start();
        await using var app = new TestWebApp(
            "Development",
            new Dictionary<string, string?>
            {
                [TestWebApp.SignedInAs] = John,
                ["Vm201:Host"] = "127.0.0.1",
                ["Vm201:Port"] = vm201.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        var factory = app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>();
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var board = registry.Find(1)!;
        await Wait.UntilAsync(() => board.State.IsConnected);

        Dictionary<int, int> relays;
        int groupId;
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            await db.Boards.Where(b => b.Id == 1).ExecuteUpdateAsync(b => b.SetProperty(x => x.Name, "Velleman VM201"), Cancel);
            relays = await db.Relays.Where(r => r.BoardId == 1).ToDictionaryAsync(r => r.Channel, r => r.Id, Cancel);
            await db.Relays.Where(r => r.Id == relays[1]).ExecuteUpdateAsync(r => r.SetProperty(x => x.Name, "Lamp"), Cancel);
            await db.Relays.Where(r => r.Id == relays[2]).ExecuteUpdateAsync(r => r.SetProperty(x => x.Name, "Pump"), Cancel);
            await db.Relays.Where(r => r.Id == relays[6]).ExecuteUpdateAsync(r => r.SetProperty(x => x.Name, "Compressor"), Cancel);
            var group = new RelayGroup { BoardId = 1, Name = "Heater", SortOrder = 1 };
            group.AddStep("Fan", relays[3], startDelaySec: 1, runOnSec: 0);
            group.AddStep("Damper", relays[5], startDelaySec: 1, runOnSec: 0);
            group.AddStep("Heat", relays[4], startDelaySec: 1);
            db.RelayGroups.Add(group);
            await db.SaveChangesAsync(Cancel);
            groupId = group.Id;
            db.Schedules.Add(new Schedule { RelayId = relays[2], Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
            db.Schedules.Add(new Schedule { GroupId = groupId, Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
            db.Schedules.Add(new Schedule { RelayId = relays[6], Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
            db.EventLog.Add(new EventLogEntry { TimestampUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc), BoardId = 1, RelayId = relays[6], Actor = John, Action = EventActions.On });
            await db.SaveChangesAsync(Cancel);
        }

        var control = app.Services.GetRequiredService<RelayControl>();
        await control.TurnOnAsync(relays[2], John, Cancel);
        await control.TurnOnAsync(relays[6], John, Cancel);
        await Wait.UntilAsync(() => vm201.Outputs == 0b0010_0010);

        // The guide's steps: the VM204 as the new board, at its address.
        var candidate = await app.Services.GetRequiredService<BoardReplacements>().StartAsync(1, Vm204Model.Model, John, Cancel);
        Assert.Null(await app.Services.GetRequiredService<BoardAddressHandler>().SaveAsync(candidate.BoardId, "127.0.0.1", vm204.Port, John, Cancel));
        await Wait.UntilAsync(() => candidate.State.IsConnected);

        var replacement = app.Services.GetRequiredService<BoardReplacement>();
        var plan = await PlanAsync(app, replacement, 1, candidate, ReplaceChoices.All, map => map[relays[1]] = 2, map => map[relays[2]] = 1);
        Assert.True(plan.Plan.IsAllowed);

        var result = await replacement.ReplaceAsync(1, candidate.BoardId, Vm204Model.Model.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        Assert.Equal(0, vm201.Outputs);
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            var row = await db.Boards.SingleAsync(b => b.Id == 1, Cancel);
            Assert.Equal(("vm204", "127.0.0.1", vm204.Port, "Velleman VM204", false), (row.Type, row.Host, row.Port, row.Name, row.IsUnfinished));
            Assert.Equal(1, await db.Boards.CountAsync(Cancel));
            var now = await db.Relays.Where(r => r.BoardId == 1).OrderBy(r => r.Channel).Select(r => new { r.Id, r.Channel, r.Name }).ToListAsync(Cancel);
            Assert.Equal([(relays[2], 1, "Pump"), (relays[1], 2, "Lamp"), (relays[3], 3, "Relay 3"), (relays[4], 4, "Relay 4")], now.Select(r => (r.Id, r.Channel, r.Name)));
            var members = await db.RelayGroupMembers.Where(m => m.GroupId == groupId).OrderBy(m => m.Step!.Position).Select(m => new { m.RelayId, m.Step!.Position, m.Order }).ToListAsync(Cancel);
            Assert.Equal([(relays[3], 1, 1), (relays[4], 2, 1)], members.Select(m => (m.RelayId, m.Position, m.Order)));
            Assert.Equal(2, await db.RelayGroupSteps.CountAsync(s => s.GroupId == groupId, Cancel));
            Assert.Equal(2, await db.Schedules.CountAsync(s => s.RelayId == relays[2] || s.GroupId == groupId, Cancel));
            Assert.Equal(2, await db.Schedules.CountAsync(Cancel));
            Assert.Equal(4, await db.RelayRuntimes.CountAsync(Cancel));
            Assert.Equal(Vm204Api.InputCount, await db.Inputs.CountAsync(i => i.BoardId == 1, Cancel));
            var replaced = await db.EventLog.SingleAsync(e => e.Action == EventActions.BoardReplaced, Cancel);
            Assert.Equal((1, John, """{"name":"Velleman VM201","from":"Velleman VM201","to":"Velleman VM204"}"""), (replaced.BoardId, replaced.Actor, replaced.Details));
            Assert.Equal(0L, await db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM pragma_foreign_key_check").SingleAsync(Cancel));
        }

        // The same live board, as the VM204 now: it switches the VM204's relays, the swapped ones on their new channels.
        Assert.Same(board, registry.Find(1));
        Assert.Null(registry.Find(candidate.BoardId));
        Assert.Equal("vm204", board.Model!.Id);
        await Wait.UntilAsync(() => board.State.IsConnected);
        await control.TurnOnAsync(relays[1], John, Cancel);
        await Wait.UntilAsync(() => vm204.Relays == 0b0010);

        // The left-out relay's events keep its name; the replace names both models.
        var views = (await app.Services.GetRequiredService<EventsHandler>().GetAsync(EventFilter.All, null, 50, Cancel)).Select(r => r.View).ToList();
        Assert.Contains(views, v => v.What == "turned on" && v.Target == "Compressor");
        Assert.Contains(views, v => v.What == "replaced relay board Velleman VM201 (Velleman VM201 → Velleman VM204)");
    }

    // The review was made before something changed (here a schedule was added to a relay that stays): nothing happens,
    // and the board isn't stopped.
    [Fact]
    public async Task Should_ChangeNothing_WhenTheReviewIsOutOfDate()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        await using (var db = await boards.Factory.CreateDbContextAsync(Cancel))
        {
            var relayId = await db.Relays.Where(r => r.BoardId == boards.BarnId && r.Channel == 2).Select(r => r.Id).SingleAsync(Cancel);
            db.Schedules.Add(new Schedule { RelayId = relayId, Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
            await db.SaveChangesAsync(Cancel);
        }

        var before = await SnapshotAsync(boards);
        await boards.Barn.TurnOnAsync(ChannelMask.Of(1), Cancel);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.SomethingChanged, "Something changed on Barn since you started. Check the review again."), result);
        AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, candidate);
        Assert.True(boards.Barn.State.IsOn(1));
    }

    // A backup that fails stops the replace before the board is touched.
    [Fact]
    public async Task Should_ChangeNothing_WhenTheBackupFails()
    {
        // A file where the backups' folder should be.
        var file = Path.GetTempFileName();
        try
        {
            await using var boards = await TwoBoards.StartAsync(settings: new Dictionary<string, string?> { ["Backup:Folder"] = file });
            var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
            var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
            await boards.Barn.TurnOnAsync(ChannelMask.Of(1), Cancel);
            var before = await SnapshotAsync(boards);

            var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

            Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.NotReplaced, "The backup couldn't be made, so Barn wasn't replaced. Nothing changed."), result);
            AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, candidate);
            Assert.True(boards.Barn.State.IsOn(1));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // A group's run-on that outlasts the wait: nothing changes, and the board is open again for every command.
    [Fact]
    public async Task Should_ChangeNothing_AndReopenTheBoard_WhileAGroupRunsOn()
    {
        await using var boards = await TwoBoards.StartAsync();
        var groupId = await AddGroupAsync(boards, runOnSec: 600);
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        await boards.App.Services.GetRequiredService<GroupSequencer>().StartGroupAsync(groupId, John, Cancel);
        await Wait.UntilAsync(() => boards.Barn.State.IsOn(3) && boards.Barn.State.IsOn(4));
        var before = await SnapshotAsync(boards);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(BoardReplaceStatus.NotReplaced, result.Status);
        Assert.StartsWith("Heater runs on until ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(". Replace Barn when it's done.", result.Message, StringComparison.Ordinal);
        Assert.True(boards.Barn.State.IsOn(3));
        Assert.False(boards.Barn.State.IsOn(4));
        AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, candidate);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        Assert.False(barn.IsClosed);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(boards.Barn.State.IsOn(1));
    }

    // An old board without contact at the press is replaced as it is: nothing is sent to it. A name of the person's own
    // stays.
    [Fact]
    public async Task Should_ReplaceAnOldBoardWithoutContact_AsItIs()
    {
        var lost = FakeRelayBoard.LostContact(relayCount: 4, inputCount: 2);
        await using var boards = await TwoBoards.StartAsync(lost);
        var (_, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        Assert.Empty(lost.Sent);
        await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
        var row = await db.Boards.SingleAsync(b => b.Id == boards.BarnId, Cancel);
        Assert.Equal(("Barn", "fake"), (row.Name, row.Type));
        Assert.Equal("Barn light", await db.Relays.Where(r => r.BoardId == boards.BarnId && r.Channel == 1).Select(r => r.Name).SingleAsync(Cancel));
    }

    // A failure in the transaction (here the board's row can't be written) rolls everything back: both boards run as
    // before, and the old one takes commands again. The message says its relays are off when the stop turned them off.
    [Fact]
    public async Task Should_RollBack_AndRunBothBoardsAsBefore_WhenSavingFails()
    {
        await using var boards = await TwoBoards.StartAsync();
        await AddGroupAsync(boards, runOnSec: 0);
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        await using (var db = await boards.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER keep_board BEFORE UPDATE OF \"Type\" ON \"Board\" BEGIN SELECT RAISE(ABORT, 'kept'); END;", Cancel);
        }

        var before = await SnapshotAsync(boards);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.NotReplaced, "Barn couldn't be replaced. Its relays are off; nothing else changed."), result);
        AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, candidate);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        Assert.False(barn.IsClosed);
        Assert.False(barn.IsHeld);
        await Wait.UntilAsync(() => barn.State.IsConnected && candidate.State.IsConnected);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(boards.Barn.State.IsOn(1));
    }

    // A kept group's relays are set to stay off after a power cut on the new board, once it answers, as "Create group"
    // sets them; other relays are left as they are.
    [Fact]
    public async Task Should_SetTheKeptGroupsRelaysOff_AfterAPowerCut_OnTheNewBoard()
    {
        await using var boards = await TwoBoards.StartAsync();
        await AddGroupAsync(boards, runOnSec: 0);
        var ability = new PowerOnAbility([PowerOnState.Off, PowerOnState.On], perRelay: true);
        var states = new PowerOnStates([PowerOnState.On, PowerOnState.On, PowerOnState.On, PowerOnState.Off]);
        var first = new FakeRelayBoard(relayCount: 4, inputCount: 2, powerOn: ability);
        first.SetPowerOn(states);
        var switched = new FakeRelayBoard(relayCount: 4, inputCount: 2, powerOn: ability);
        switched.SetPowerOn(states);
        var (_, replacement, candidate) = await StartAsync(boards, first, switched);
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        Assert.Equal([(3, PowerOnState.Off)], switched.PowerOnWrites);
        Assert.Empty(first.PowerOnWrites);
    }

    // The new board at the old board's own address: the old board is held, showing no contact and sending nothing, until
    // Cancel, which lets it run again and takes the new board out. Another address isn't held.
    [Fact]
    public async Task Should_HoldTheOldBoard_WhileTheNewOneIsAtItsAddress()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        var connection = (FakeConnection)barn.Active!.Connection;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.False(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));
        Assert.False(barn.IsHeld);

        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint(" 192.168.1.50", 80), Cancel));

        Assert.True(barn.IsHeld);
        Assert.False(barn.State.IsConnected);
        Assert.False(connection.Running);
        var relayId = await RelayIdAsync(boards, boards.BarnId, 1);
        await Assert.ThrowsAnyAsync<BoardNotConnectedException>(() => boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(relayId, John, Cancel));
        Assert.Empty(boards.Barn.Sent);

        Assert.True(await replacements.CancelAsync(boards.BarnId, candidate.BoardId, John, Cancel));

        Assert.False(barn.IsHeld);
        await Wait.UntilAsync(() => connection.Running && barn.State.IsConnected);
        Assert.Null(replacements.CandidateFor(boards.BarnId));
        Assert.Null(boards.App.Services.GetRequiredService<BoardRegistry>().Find(candidate.BoardId));
    }

    // Another host typed after the old board's own (a typo put right): the hold ends and the old board runs again; its
    // own address typed once more holds it again.
    [Fact]
    public async Task Should_ReleaseTheHold_WhenAnotherHostIsTyped()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, _) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        var connection = (FakeConnection)barn.Active!.Connection;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        Assert.False(connection.Running);

        Assert.False(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));

        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
        await Wait.UntilAsync(() => connection.Running && barn.State.IsConnected);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(boards.Barn.State.IsOn(1));

        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        Assert.True(barn.IsHeld);
        Assert.False(barn.State.IsConnected);
    }

    // An old board without contact at the press had nothing turned off: a failure in the transaction changes nothing.
    [Fact]
    public async Task Should_SayNothingChanged_WhenSavingFailsForAnOldBoardWithoutContact()
    {
        var lost = FakeRelayBoard.LostContact(relayCount: 4, inputCount: 2);
        await using var boards = await TwoBoards.StartAsync(lost);
        var (_, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        await using (var db = await boards.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER keep_board BEFORE UPDATE OF \"Type\" ON \"Board\" BEGIN SELECT RAISE(ABORT, 'kept'); END;", Cancel);
        }

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.NotReplaced, "Barn couldn't be replaced. Nothing changed."), result);
        Assert.Empty(lost.Sent);
    }

    // Another host typed before the new board has answered at the old board's: a typo, so the hold ends.
    [Fact]
    public async Task Should_ReleaseTheHold_WhenAnotherHostIsTyped_BeforeTheNewBoardAnsweredAtTheOldHost()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, candidate) = await StartAsync(boards, FakeRelayBoard.LostContact(relayCount: 4, inputCount: 2), waitForContact: false);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        candidate.SetEndpoint(new BoardEndpoint("192.168.1.50", 80));
        Assert.False(candidate.State.IsConnected);

        Assert.False(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));

        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
    }

    // Once the new board has answered at the old board's host, the device there is the new board: another host typed
    // later keeps the hold, even when the new board has lost contact since, until Cancel.
    [Fact]
    public async Task Should_KeepTheHold_WhenAnotherHostIsTyped_AfterTheNewBoardAnsweredAtTheOldHost()
    {
        await using var boards = await TwoBoards.StartAsync();
        var newBoard = new FakeRelayBoard(relayCount: 4, inputCount: 2);
        var (replacements, _, candidate) = await StartAsync(boards, newBoard);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        candidate.SetEndpoint(new BoardEndpoint("192.168.1.50", 80));
        newBoard.SetConnected(false);
        await Wait.UntilAsync(() => !candidate.State.IsConnected);
        newBoard.SetConnected(true);
        await Wait.UntilAsync(() => candidate.State.IsConnected);
        newBoard.SetConnected(false);
        await Wait.UntilAsync(() => !candidate.State.IsConnected);

        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));

        Assert.True(barn.IsHeld);
        Assert.True(replacements.IsHeld(boards.BarnId));
        Assert.True(await replacements.CancelAsync(boards.BarnId, candidate.BoardId, John, Cancel));
        Assert.False(barn.IsHeld);
    }

    // The answer at the old board's host is kept with the hold, not with the new board that gave it: the guide started
    // again with another model, whose new board never went to the old host, still keeps the hold for another host (the
    // device there is a new board, which the old board let go would connect to).
    [Fact]
    public async Task Should_KeepTheHold_WhenAnotherHostIsTyped_AfterAStartAgainWithAnotherModel()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var registry = boards.App.Services.GetRequiredService<BoardRegistry>();
        var barn = registry.Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        candidate.SetEndpoint(new BoardEndpoint("192.168.1.50", 80));
        await Wait.UntilAsync(() => candidate.State.IsConnected && candidate.Endpoint.Host == "192.168.1.50");

        var parts = new FakeBoardParts(new FakeRelayBoard(relayCount: 4, inputCount: 2) { Time = TimeProvider.System });
        parts.Connection.DefaultEndpoint = new BoardEndpoint("192.168.1.60", 9760);
        parts.Connection.SetEndpoint(parts.Connection.DefaultEndpoint);
        var other = parts.FakeModel with { Id = "fake-other", ModelName = "Other" };
        var again = await replacements.StartAsync(boards.BarnId, other, setup => parts.Build(setup.BoardId, other), John, Cancel);
        Assert.Null(registry.Find(candidate.BoardId));
        await Wait.UntilAsync(() => again.State.IsConnected);
        Assert.NotEqual("192.168.1.50", again.Endpoint.Host);
        Assert.True(barn.IsHeld);

        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));

        Assert.True(barn.IsHeld);
        Assert.True(replacements.IsHeld(boards.BarnId));
        Assert.True(await replacements.CancelAsync(boards.BarnId, again.BoardId, John, Cancel));
        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
    }

    // A guide cancels only its own new board: with another guide's new board's id, nothing changes, its hold included.
    [Fact]
    public async Task Should_ChangeNothing_WhenCancellingAnotherNewBoard()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));

        Assert.False(await replacements.CancelAsync(boards.BarnId, candidate.BoardId + 100, John, Cancel));

        Assert.Same(candidate, replacements.CandidateFor(boards.BarnId));
        Assert.Same(candidate, boards.App.Services.GetRequiredService<BoardRegistry>().Find(candidate.BoardId));
        Assert.True(barn.IsHeld);
        Assert.True(replacements.IsHeld(boards.BarnId));
    }

    // A board on this computer is the simulator's or the demo's, each on its own port: never held, whatever is typed.
    [Theory]
    [InlineData("localhost")]
    [InlineData("LocalHost")]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.0.3")]
    [InlineData("::1")]
    public async Task Should_NeverHoldABoardOnThisComputer(string host)
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, _, _) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint(host, 9760));

        Assert.False(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint(host, 9761), Cancel));

        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
        await Wait.UntilAsync(() => barn.State.IsConnected);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData(" LOCALHOST. ", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.255.255.254", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("128.0.0.1", false)]
    [InlineData("192.168.1.50", false)]
    [InlineData("::2", false)]
    [InlineData("localhost.example.com", false)]
    [InlineData("mylocalhost", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Should_TellAHostOnThisComputer(string? host, bool isLoopback)
    {
        Assert.Equal(isLoopback, BoardReplacements.IsLoopback(host));
    }

    // Another host typed after a hold: the old board answers again, and the replace turns its relays off before it
    // switches, as for any old board that answers at the press.
    [Fact]
    public async Task Should_TurnTheOldBoardsRelaysOffFirst_WhenAnotherHostEndedTheHoldBeforeTheReplace()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 2), John, Cancel);
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        Assert.False(barn.State.IsConnected);

        Assert.False(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.51", 80), Cancel));

        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
        Assert.Same(candidate, replacements.CandidateFor(boards.BarnId));
        await Wait.UntilAsync(() => barn.State.IsConnected);
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        Assert.False(boards.Barn.State.IsOn(2));
        Assert.Contains(boards.Barn.Sent, c => !c.On && c.Relays.Contains(2));
    }

    // Cancel takes the new board out, logging nothing; starting again takes out the one made before.
    [Fact]
    public async Task Should_TakeOutTheNewBoard_OnCancel_AndOnANewStart()
    {
        await using var boards = await TwoBoards.StartAsync();
        var replacements = boards.App.Services.GetRequiredService<BoardReplacements>();
        var registry = boards.App.Services.GetRequiredService<BoardRegistry>();
        var parts = new FakeBoardParts(new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var first = await replacements.StartAsync(boards.BarnId, parts.FakeModel, setup => new FakeBoardParts(new FakeRelayBoard(relayCount: 4, inputCount: 2) { Time = TimeProvider.System }).Build(setup.BoardId), John, Cancel);
        var second = await replacements.StartAsync(boards.BarnId, parts.FakeModel, setup => new FakeBoardParts(new FakeRelayBoard(relayCount: 4, inputCount: 2) { Time = TimeProvider.System }).Build(setup.BoardId), John, Cancel);

        Assert.DoesNotContain(first, registry.All);
        Assert.Same(second, replacements.CandidateFor(boards.BarnId));
        Assert.True(second.IsUnfinished);

        Assert.True(await replacements.CancelAsync(boards.BarnId, second.BoardId, John, Cancel));

        Assert.Null(replacements.CandidateFor(boards.BarnId));
        Assert.Null(registry.Find(second.BoardId));
        await using var check = await boards.Factory.CreateDbContextAsync(Cancel);
        int[] left = [1, boards.BarnId];
        Assert.Equal(left, await check.Boards.OrderBy(b => b.Id).Select(b => b.Id).ToListAsync(Cancel));
        Assert.False(await check.Relays.AnyAsync(r => r.BoardId == first.BoardId || r.BoardId == second.BoardId, Cancel));
    }

    // The guide was started again after the review (another new board of the same kind, so the same plan): the press
    // still names the reviewed one, and nothing happens.
    [Fact]
    public async Task Should_ChangeNothing_WhenTheNewBoardIsNotTheReviewedOne()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, replacement, first) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, first, ReplaceChoices.All);
        var (firstId, modelId) = (first.BoardId, first.Model!.Id);
        var (_, _, second) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        Assert.Equal(plan.Plan.Fingerprint, (await PlanAsync(boards.App, replacement, boards.BarnId, second, ReplaceChoices.All)).Plan.Fingerprint);
        var before = await SnapshotAsync(boards);
        await boards.Barn.TurnOnAsync(ChannelMask.Of(1), Cancel);

        var result = await replacement.ReplaceAsync(boards.BarnId, firstId, modelId, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.SomethingChanged, "Something changed on Barn since you started. Check the review again."), result);
        AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, second);
        Assert.True(boards.Barn.State.IsOn(1));
    }

    // "Board online" is needed to go on: a new board that never answered, or one without an address, replaces nothing
    // and leaves the old board as it is.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Should_ChangeNothing_WhenTheNewBoardIsNotOnline(bool answers, bool hasAddress)
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, connected: answers, inputCount: 2), waitForContact: answers);
        if (!hasAddress)
        {
            await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
            await db.Boards.Where(b => b.Id == candidate.BoardId).ExecuteUpdateAsync(b => b.SetProperty(x => x.Host, (string?)null).SetProperty(x => x.Port, (int?)null), Cancel);
        }

        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        await boards.Barn.TurnOnAsync(ChannelMask.Of(1), Cancel);
        var before = await SnapshotAsync(boards);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.NotReplaced, "The new board for Barn doesn't answer, so nothing was replaced. Go back to its address and check that it says Board online."), result);
        AssertUnchanged(boards, before, await SnapshotAsync(boards), replacements, candidate);
        Assert.True(boards.Barn.State.IsOn(1));
        Assert.DoesNotContain(boards.Barn.Sent, c => !c.On);
    }

    // The plan's last check fails after the old board was stopped (here a schedule is added as its relays go off): nothing
    // is replaced, its relays stay off and it runs again, and the message says they are off.
    [Fact]
    public async Task Should_SayTheRelaysAreOff_WhenSomethingChangesWhileTheOldBoardStops()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);
        var relayId = await RelayIdAsync(boards, boards.BarnId, 2);
        await boards.Barn.TurnOnAsync(ChannelMask.Of(1), Cancel);
        var changed = 0;
        boards.Barn.AfterOff = async () =>
        {
            if (Interlocked.Exchange(ref changed, 1) == 0)
            {
                await using var db = await boards.Factory.CreateDbContextAsync(CancellationToken.None);
                db.Schedules.Add(new Schedule { RelayId = relayId, Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
                await db.SaveChangesAsync(CancellationToken.None);
            }
        };

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.SomethingChanged, "Something changed while Barn was being stopped. Its relays are off. Check the review again."), result);
        Assert.Equal(1, changed);
        Assert.False(boards.Barn.State.IsOn(1));
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        Assert.False(barn.IsClosed);
        Assert.False(barn.IsHeld);
        Assert.Same(candidate, replacements.CandidateFor(boards.BarnId));
        Assert.False(candidate.IsHeld);
        await using var check = await boards.Factory.CreateDbContextAsync(Cancel);
        Assert.True(await check.Boards.AnyAsync(b => b.Id == candidate.BoardId, Cancel));
        Assert.Equal(0, await check.EventLog.CountAsync(e => e.Action == EventActions.BoardReplaced, Cancel));
    }

    // The main case: the new board at the old board's own address, so the old one is held when the replace is pressed. It
    // is replaced as it is, sending it nothing; the hold ends with the new model, which then takes commands.
    [Fact]
    public async Task Should_ReplaceTheHeldOldBoard_AndRunTheNewModel()
    {
        await using var boards = await TwoBoards.StartAsync();
        var switched = new FakeRelayBoard(relayCount: 4, inputCount: 2);
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2), switched);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        Assert.True(await replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        Assert.Empty(boards.Barn.Sent);
        Assert.False(barn.IsHeld);
        Assert.False(barn.IsClosed);
        Assert.False(replacements.IsHeld(boards.BarnId));
        Assert.Null(replacements.CandidateFor(boards.BarnId));
        await Wait.UntilAsync(() => barn.State.IsConnected);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(switched.State.IsOn(1));
        Assert.Empty(boards.Barn.Sent);
    }

    // A hold and a Cancel pressed while the replace runs (here while it starts the new model, after the commit) wait for
    // it: the hold finds no new board any more and holds nothing, and Cancel takes out nothing of the replaced board.
    [Fact]
    public async Task Should_LetAHoldAndACancel_WaitForTheReplace()
    {
        await using var boards = await TwoBoards.StartAsync();
        var switched = new FakeRelayBoard(relayCount: 4, inputCount: 2);
        using var switching = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var (replacements, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2), switched, onSwitch: () =>
        {
            switching.Set();
            goOn.Wait(Cancel);
        });
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        barn.SetEndpoint(new BoardEndpoint("192.168.1.50", 9760));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var replacing = Task.Run(() => replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel), Cancel);
        await Wait.UntilAsync(() => switching.IsSet);
        var holding = replacements.HoldIfOldAddressAsync(boards.BarnId, new BoardEndpoint("192.168.1.50", 80), Cancel);
        var cancelling = replacements.CancelAsync(boards.BarnId, candidate.BoardId, John, Cancel);
        Assert.False(holding.IsCompleted);
        Assert.False(cancelling.IsCompleted);
        goOn.Set();

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), await replacing);
        Assert.False(await holding);
        Assert.False(await cancelling);
        Assert.False(barn.IsHeld);
        Assert.False(replacements.IsHeld(boards.BarnId));
        await Wait.UntilAsync(() => barn.State.IsConnected);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(switched.State.IsOn(1));
        await using var check = await boards.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(4, await check.Relays.CountAsync(r => r.BoardId == boards.BarnId, Cancel));
    }

    // The new model can't be started after the commit: replaced, with the message to restart, and the board stays held
    // and closed, so nothing is sent to it or queued.
    [Fact]
    public async Task Should_SayReplacedButNotStarted_AndSendNothing_WhenTheNewModelFails()
    {
        await using var boards = await TwoBoards.StartAsync();
        var (_, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2), onSwitch: () => throw new InvalidOperationException("broken"));
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, "Barn was replaced, but the new board couldn't be started. Restart Contactor to use it."), result);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        Assert.True(barn.IsHeld);
        Assert.True(barn.IsClosed);
        Assert.False(barn.State.IsConnected);
        var relayId = await RelayIdAsync(boards, boards.BarnId, 1);
        var sent = boards.Barn.Sent.Count;
        await Assert.ThrowsAnyAsync<BoardNotConnectedException>(() => boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(relayId, John, Cancel));
        Assert.Equal(sent, boards.Barn.Sent.Count);
        await using var check = await boards.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(1, await check.EventLog.CountAsync(e => e.Action == EventActions.BoardReplaced, Cancel));
    }

    // The new board doesn't answer within the wait: replaced, with the warning to check the groups, and no power-on
    // state is written, now or once it answers. (The old board has no contact, so the wait is the replace's only one.)
    [Fact]
    public async Task Should_WarnAboutTheGroups_AndWriteNothing_WhenTheNewBoardDoesNotAnswer()
    {
        await using var boards = await TwoBoards.StartAsync(FakeRelayBoard.LostContact(relayCount: 4, inputCount: 2));
        await AddGroupAsync(boards, runOnSec: 0);
        var ability = new PowerOnAbility([PowerOnState.Off, PowerOnState.On], perRelay: true);
        var states = new PowerOnStates([PowerOnState.On, PowerOnState.On, PowerOnState.On, PowerOnState.Off]);
        var first = new FakeRelayBoard(relayCount: 4, inputCount: 2, powerOn: ability);
        first.SetPowerOn(states);
        var switched = new FakeRelayBoard(relayCount: 4, connected: false, inputCount: 2, powerOn: ability);
        switched.SetPowerOn(states);
        var (_, _, candidate) = await StartAsync(boards, first, switched);
        var time = new ManualTimeProvider();
        var replacement = ActivatorUtilities.CreateInstance<BoardReplacement>(boards.App.Services, time);
        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        var replacing = replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);
        await Wait.UntilAsync(() => time.Waits(BoardReplacement.AnswerWait));
        Assert.False(replacing.IsCompleted);
        time.Advance(BoardReplacement.AnswerWait);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, "Barn was replaced, but Contactor couldn't make sure that the new board keeps the groups' relays off after a power cut. Open each group to see what to do."), await replacing);
        Assert.Empty(switched.PowerOnWrites);

        // Once it answers, it takes commands, and still nothing was written.
        switched.SetConnected(true);
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        await Wait.UntilAsync(() => barn.State.IsConnected);
        await boards.App.Services.GetRequiredService<RelayControl>().TurnOnAsync(await RelayIdAsync(boards, boards.BarnId, 1), John, Cancel);
        Assert.True(switched.State.IsOn(1));
        Assert.Empty(switched.PowerOnWrites);
        Assert.Empty(first.PowerOnWrites);
    }

    // An input's ON refused while the old board was closed is the old board's: after the replace it is never sent to the
    // new board, though its input is still as it was there. A later change of an input acts as usual.
    [Fact]
    public async Task Should_NeverSendARefusedInputAction_ToTheNewBoard()
    {
        await using var boards = await TwoBoards.StartAsync();
        var switched = new FakeRelayBoard(relayCount: 4, inputCount: 2);
        var (_, replacement, candidate) = await StartAsync(boards, new FakeRelayBoard(relayCount: 4, inputCount: 2), switched);
        int input1;
        int input2;
        await using (var db = await boards.Factory.CreateDbContextAsync(Cancel))
        {
            var inputs = await db.Inputs.Where(i => i.BoardId == boards.BarnId).ToDictionaryAsync(i => i.Channel, i => i.Id, Cancel);
            (input1, input2) = (inputs[1], inputs[2]);
            db.InputActions.Add(new InputAction { InputId = input1, RelayId = await RelayIdAsync(boards, boards.BarnId, 2), WhenOpened = true });
            db.InputActions.Add(new InputAction { InputId = input2, RelayId = await RelayIdAsync(boards, boards.BarnId, 3), WhenClosed = true });
            await db.SaveChangesAsync(Cancel);
        }

        var plan = await PlanAsync(boards.App, replacement, boards.BarnId, candidate, ReplaceChoices.All);

        // Input 1 opens while the board is closed for the replace: its ON is refused.
        var barn = boards.App.Services.GetRequiredService<BoardRegistry>().Find(boards.BarnId)!;
        await barn.CloseAsync();
        var service = boards.App.Services.GetServices<IHostedService>().OfType<InputActionService>().Single();
        await service.RunAsync(new InputChanged(input1, Closed: false), Cancel);
        Assert.DoesNotContain(boards.Barn.Sent, c => c.On);

        var result = await replacement.ReplaceAsync(boards.BarnId, candidate.BoardId, candidate.Model!.Id, ReplaceChoices.All, plan.Mapping, plan.Plan.Fingerprint, John, Cancel);

        Assert.Equal(new BoardReplaceResult(BoardReplaceStatus.Replaced, null), result);
        await Wait.UntilAsync(() => barn.State.IsConnected);

        // A change queued after the retry would have been: once it is done, the retry would be too.
        boards.App.Services.GetRequiredService<InputChangeFeed>().Enqueue(input2, closed: true);
        await Wait.UntilAsync(() => switched.State.IsOn(3));
        Assert.False(switched.State.IsOn(2));
        Assert.DoesNotContain(switched.Sent, c => c.Relays.Contains(2));
        Assert.DoesNotContain(boards.Barn.Sent, c => c.On);
    }

    [Theory]
    [InlineData("Velleman VM201", true)]
    [InlineData("velleman vm201 2", true)]
    [InlineData("Velleman VM201 1", false)]
    [InlineData("Velleman VM201 x", false)]
    [InlineData("Workshop", false)]
    public void Should_TellADefaultName(string name, bool isDefault)
    {
        Assert.Equal(isDefault, BoardReplacement.IsDefaultName(name, "Velleman VM201"));
    }

    // The new board for Barn: candidate answers the guide; switched is the board the replace builds for its new model
    // (as the catalogue builds a fresh one for the same device), the candidate's twin when not given.
    // onSwitch runs as the replace builds the board's new model, e.g. to pause or fail it there. Without waitForContact
    // the new board needn't have answered.
    private static async Task<(BoardReplacements Replacements, BoardReplacement Replacement, LiveBoard Candidate)> StartAsync(
        TwoBoards boards,
        FakeRelayBoard candidate,
        FakeRelayBoard? switched = null,
        Action? onSwitch = null,
        bool waitForContact = true)
    {
        switched ??= new FakeRelayBoard(candidate.Capabilities.RelayCount, inputCount: candidate.Capabilities.InputCount);
        candidate.Time ??= TimeProvider.System;
        switched.Time ??= TimeProvider.System;
        var queue = new Queue<FakeRelayBoard>([candidate, switched]);
        var model = new FakeBoardParts(candidate).FakeModel;
        var replacements = boards.App.Services.GetRequiredService<BoardReplacements>();
        var live = await replacements.StartAsync(
            boards.BarnId,
            model,
            setup =>
            {
                if (queue.Count == 1)
                {
                    onSwitch?.Invoke();
                }

                // Not at the old board's host (a fake connection starts at 192.168.1.50, as Barn's), as a new board
                // starts with no address: only a test that points it there makes it answer there.
                var parts = new FakeBoardParts(queue.Dequeue());
                parts.Connection.DefaultEndpoint = new BoardEndpoint("192.168.1.60", 9760);
                parts.Connection.SetEndpoint(parts.Connection.DefaultEndpoint);
                return parts.Build(setup.BoardId, model);
            },
            John,
            Cancel);
        if (waitForContact)
        {
            await Wait.UntilAsync(() => live.State.IsConnected);
        }

        await GiveAnAddressAsync(boards, live);
        return (replacements, boards.App.Services.GetRequiredService<BoardReplacement>(), live);
    }

    // The address step saved: the new board's row has an address (a fake board answers without one).
    private static async Task GiveAnAddressAsync(TwoBoards boards, LiveBoard candidate)
    {
        await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
        await db.Boards.Where(b => b.Id == candidate.BoardId).ExecuteUpdateAsync(b => b.SetProperty(x => x.Host, "192.168.1.60"), Cancel);
    }

    private static async Task<(BoardReplacePlan Plan, ReplaceMapping Mapping)> PlanAsync(
        TestWebApp app,
        BoardReplacement replacement,
        int boardId,
        LiveBoard candidate,
        ReplaceChoices choices,
        params Action<Dictionary<int, int?>>[] changeRelays)
    {
        ReplaceOldBoard old;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel))
        {
            old = await BoardReplacement.ReadOldAsync(db, boardId, Cancel);
        }

        var mapping = ReplaceMapping.Default(old, BoardReplacement.NewBoardOf(candidate), choices);
        var relays = new Dictionary<int, int?>(mapping.Relays);
        foreach (var change in changeRelays)
        {
            change(relays);
        }

        mapping = mapping with { Relays = relays };
        var plan = await replacement.PlanAsync(boardId, choices, mapping, Cancel);
        return (plan!, mapping);
    }

    // A group of Barn's relays 3 → 4 (Fan → Heat), the fan running on for runOnSec, with a schedule.
    private static async Task<int> AddGroupAsync(TwoBoards boards, int runOnSec)
    {
        await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
        var relays = await db.Relays.Where(r => r.BoardId == boards.BarnId).ToDictionaryAsync(r => r.Channel, r => r.Id, Cancel);
        var group = new RelayGroup { BoardId = boards.BarnId, Name = "Heater", SortOrder = 1 };
        group.AddStep("Fan", relays[3], startDelaySec: 1, runOnSec: runOnSec);
        group.AddStep("Heat", relays[4], startDelaySec: 1);
        db.RelayGroups.Add(group);
        await db.SaveChangesAsync(Cancel);
        db.Schedules.Add(new Schedule { GroupId = group.Id, Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
        await db.SaveChangesAsync(Cancel);
        return group.Id;
    }

    // Every row of the boards, as text, without events (the boards log their own meanwhile) and runtimes (the sequencer
    // writes its own).
    private static async Task<string> SnapshotAsync(TwoBoards boards)
    {
        await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
        var parts = new List<string>
        {
            string.Join(";", await db.Boards.OrderBy(b => b.Id).Select(b => $"{b.Id}:{b.Name}:{b.Type}:{b.Host}:{b.Port}:{b.IsUnfinished}").ToListAsync(Cancel)),
            string.Join(";", await db.Relays.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.BoardId}:{r.Channel}:{r.Name}:{r.IsActive}:{r.MaxOnMinutes}").ToListAsync(Cancel)),
            string.Join(";", await db.Inputs.OrderBy(i => i.Id).Select(i => $"{i.Id}:{i.BoardId}:{i.Channel}:{i.Name}").ToListAsync(Cancel)),
            string.Join(";", await db.RelayGroupMembers.OrderBy(m => m.RelayId).Select(m => $"{m.GroupId}:{m.RelayId}:{m.StepId}:{m.Order}").ToListAsync(Cancel)),
            string.Join(";", await db.RelayGroupSteps.OrderBy(s => s.Id).Select(s => $"{s.Id}:{s.GroupId}:{s.Position}").ToListAsync(Cancel)),
            string.Join(";", await db.Schedules.OrderBy(s => s.Id).Select(s => $"{s.Id}:{s.RelayId}:{s.GroupId}").ToListAsync(Cancel)),
            string.Join(";", await db.BoardOwnRules.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.BoardId}:{r.Channel}").ToListAsync(Cancel)),
            (await db.EventLog.CountAsync(e => e.Action == EventActions.BoardReplaced, Cancel)).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return string.Join("\n", parts);
    }

    private static void AssertUnchanged(TwoBoards boards, string before, string after, BoardReplacements replacements, LiveBoard candidate)
    {
        Assert.Equal(before, after);
        var registry = boards.App.Services.GetRequiredService<BoardRegistry>();
        Assert.Same(candidate, replacements.CandidateFor(boards.BarnId));
        Assert.Same(candidate, registry.Find(candidate.BoardId));
        Assert.False(candidate.IsHeld);
        Assert.False(registry.Find(boards.BarnId)!.IsHeld);
    }

    private static async Task<int> RelayIdAsync(TwoBoards boards, int boardId, int channel)
    {
        await using var db = await boards.Factory.CreateDbContextAsync(Cancel);
        return await db.Relays.Where(r => r.BoardId == boardId && r.Channel == channel).Select(r => r.Id).SingleAsync(Cancel);
    }
}
