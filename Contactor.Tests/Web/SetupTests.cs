using System.Net;
using Contactor.Boards;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Tests.Boards;
using Contactor.Web;
using Contactor.Web.Features.Access;
using Contactor.Web.Features.BoardRules;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Discovery;
using Contactor.Web.Features.Events;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Languages;
using Contactor.Web.Features.Relays;
using Contactor.Web.Features.Setup;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Contactor.Tests.Web;

/// <summary>The setup guide a new installation opens on, and choosing the model of board there.</summary>
public sealed class SetupTests
{
    private static readonly DateTime Now = new(2026, 11, 12, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> John = new() { [TestWebApp.SignedInAs] = "john@example.com" };

    // A new installation, even locally, starts with the setup code: nothing is chosen, nobody is signed in.
    [Fact]
    public async Task Should_OpenOnTheSetupCode_OnANewInstallation()
    {
        await using var app = new TestWebApp("Development", John, setUp: false);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/", Cancel));

        Assert.Contains("Setup code", html, StringComparison.Ordinal);
        Assert.Contains("STEP 1 OF 5", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_OpenOnTheGuide_OnceTheSignInIsChosen()
    {
        await using var app = SignedInNotSetUp();
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/", Cancel));

        // John signed in through the sign-in chosen in Part 1: the guide goes on at "About you".
        Assert.Contains("About you", html, StringComparison.Ordinal);
        Assert.Contains("STEP 5 OF 5", html, StringComparison.Ordinal);
        Assert.Contains("PART 1 OF 2", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip for now", html, StringComparison.Ordinal);
        Assert.Contains("value=\"John\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_OpenOnTheRelays_OnceSetUp()
    {
        await using var app = new TestWebApp("Development", John);
        using var http = app.CreateClient();

        var list = WebUtility.HtmlDecode(await http.GetStringAsync("/", Cancel));
        var guide = WebUtility.HtmlDecode(await http.GetStringAsync("/setup", Cancel));

        Assert.Contains("Hi John", list, StringComparison.Ordinal);
        Assert.DoesNotContain("About you", guide, StringComparison.Ordinal);
        Assert.Contains("Hi John", guide, StringComparison.Ordinal);
    }

    // Before the guide is done there may be no board at all: every page opens on the guide.
    [Theory]
    [InlineData("/settings")]
    [InlineData("/events")]
    [InlineData("/debug")]
    [InlineData("/relay/1")]
    [InlineData("/group/new")]
    public async Task Should_OpenEveryPageOnTheGuide_UntilItIsDone(string page)
    {
        await using var app = SignedInNotSetUp();
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync(page, Cancel));

        Assert.Contains("About you", html, StringComparison.Ordinal);
        Assert.Contains("STEP 5 OF 5", html, StringComparison.Ordinal);
    }

    // The guide always starts where it stands: the board is chosen before anything after it.
    [Fact]
    public async Task Should_OpenWhereTheGuideStands_WhateverTheAddress()
    {
        await using var app = SignedInNotSetUp();
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/setup?step=3", Cancel));

        Assert.Contains("STEP 5 OF 5", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_StartWithNoBoard_OnANewInstallation()
    {
        await using var app = new TestWebApp("Development", John, setUp: false);
        using var http = app.CreateClient();
        await http.GetStringAsync("/", Cancel);

        var boards = app.Services.GetRequiredService<BoardRegistry>();
        Assert.Empty(boards.All);
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.False(await db.Relays.AnyAsync(Cancel));
    }

    [Fact]
    public async Task Should_Start_WithoutABoardAddress()
    {
        var settings = new Dictionary<string, string?>(John) { ["Vm201:Host"] = "" };
        await using var app = new TestWebApp("Development", settings);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/1", Cancel));

        Assert.Contains("The relay board has no address yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_Start_WithoutAVm208Address()
    {
        var settings = new Dictionary<string, string?>(John) { ["Board:Type"] = "vm208", ["Vm208:Host"] = "" };
        await using var app = new TestWebApp("Development", settings);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/1", Cancel));

        Assert.Contains("Velleman VM208", html, StringComparison.Ordinal);
        Assert.Contains("The relay board has no address yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_Start_WithoutAWaveshareAddress()
    {
        var settings = new Dictionary<string, string?>(John) { ["Board:Type"] = "waveshare-8b", ["Waveshare:Host"] = "" };
        await using var app = new TestWebApp("Development", settings);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/1", Cancel));

        Assert.Contains("Waveshare Modbus PoE ETH Relay (B)", html, StringComparison.Ordinal);
        Assert.Contains("The relay board has no address yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_Start_WithoutADaenetIp2Address()
    {
        var settings = new Dictionary<string, string?>(John) { ["Board:Type"] = "denkovi-daenetip2-v2-8", ["DaenetIp2:Host"] = "" };
        await using var app = new TestWebApp("Development", settings);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/1", Cancel));

        Assert.Contains("Denkovi DAEnetIP2 v2 8-relay kit", html, StringComparison.Ordinal);
        Assert.Contains("The relay board has no address yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_Start_WithoutADevantechAddress()
    {
        var settings = new Dictionary<string, string?>(John) { ["Board:Type"] = "devantech-eth008", ["Devantech:Host"] = "" };
        await using var app = new TestWebApp("Development", settings);
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/1", Cancel));

        Assert.Contains("Devantech ETH008-B", html, StringComparison.Ordinal);
        Assert.Contains("The relay board has no address yet", html, StringComparison.Ordinal);
    }

    // The board waits for an address on its clock: once it waits, nothing went out without one.
    [Fact]
    public async Task Should_NotConnect_UntilTheBoardHasAnAddress()
    {
        await using var simulator = new Vm201Simulator();
        simulator.Start();
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var database = TestDatabase.Create(
            (services, configuration) =>
            {
                services.AddLocalClock(configuration);
                services.AddSingleton<TimeProvider>(time);
                services.AddBoards(configuration);
                services.AddRelays(configuration);
                services.AddGroups(configuration);
                services.AddOwnRules(configuration);
                services.AddEvents(configuration);
            });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await database.Services.UseBoardAsync("vm201");
        var connection = database.Services.Live();
        var client = database.Services.BoardService<Vm201Client>();
        var traced = 0;
        client.Traced += (_, _) => Interlocked.Increment(ref traced);
        var service = database.Services.GetServices<IHostedService>().OfType<BoardHostedService>().Single();

        await service.StartAsync(Cancel);
        try
        {
            await Wait.UntilAsync(() => time.Waits(LiveBoard.AddressCheck) || Volatile.Read(ref traced) > 0);
            Assert.Equal(0, Volatile.Read(ref traced));
            Assert.Equal(0, simulator.ConnectionCount);

            connection.SetEndpoint(new BoardEndpoint("127.0.0.1", simulator.Port));
            time.Advance(LiveBoard.AddressCheck);

            await Wait.UntilAsync(() => client.State.IsConnected);
        }
        finally
        {
            await service.StopAsync(Cancel);
        }
    }

    [Fact]
    public async Task Should_NotLogALostConnection_BeforeTheBoardHasAnAddress()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var database = TestDatabase.Create(
            (services, configuration) =>
            {
                services.AddLocalClock(configuration);
                services.AddSingleton<TimeProvider>(time);
                services.AddBoards(configuration);
                services.AddRelays(configuration);
                services.AddGroups(configuration);
                services.AddOwnRules(configuration);
                services.AddEvents(configuration);
            });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await database.Services.UseBoardAsync("vm201");
        var recorder = database.Services.GetServices<IHostedService>().OfType<BoardEventRecorder>().Single();
        await recorder.StartAsync(Cancel);
        var board = recorder.For(database.Services.Live().BoardId)!;
        await Wait.UntilAsync(() => board.Passes > 0);

        // The recorder's checks at the new time: the move fires the wait of the pass under way, set when it started.
        async Task AdvanceAsync(TimeSpan by)
        {
            var passes = board.Passes;
            time.Advance(by);
            await Wait.UntilAsync(() => board.Passes > passes);
        }

        try
        {
            await AdvanceAsync(BoardEventRecorder.ConnectionLostAfter * 2);
            Assert.Empty(await EventsAsync(database));

            // Nothing listens there: from now on the board doesn't answer, and that counts.
            database.Services.Live().SetEndpoint(new BoardEndpoint("127.0.0.1", 1));
            await AdvanceAsync(BoardEventRecorder.ConnectionLostAfter);

            Assert.Equal(EventActions.ConnectionLost, Assert.Single(await EventsAsync(database)).Action);
        }
        finally
        {
            await recorder.StopAsync(Cancel);
        }
    }

    [Fact]
    public void Should_SayTheFirstAddressWasSet_NotChanged()
    {
        var first = new EventLogEntry { Actor = "john@example.com", Action = EventActions.BoardAddressChanged, Details = """{"to":"192.168.1.50:9760"}""" };
        var next = new EventLogEntry { Actor = "john@example.com", Action = EventActions.BoardAddressChanged, Details = """{"from":"192.168.1.50:9760","to":"192.168.1.51:9760"}""" };

        Assert.Equal("set the relay board's address to 192.168.1.50:9760", TestTexts.Events.For(first, null, "John").What);
        Assert.Equal("changed the relay board's address from 192.168.1.50:9760 to 192.168.1.51:9760", TestTexts.Events.For(next, null, "John").What);
    }

    [Fact]
    public async Task Should_MarkAnInstallationInUse_AsSetUp_WhenUpgraded()
    {
        await using var used = TestDatabase.Create();
        await using var empty = TestDatabase.Create();
        foreach (var database in new[] { used, empty })
        {
            await using var db = await database.Factory.CreateDbContextAsync(Cancel);
            Directory.CreateDirectory(Path.GetDirectoryName(database.FilePath)!);
            await db.GetService<IMigrator>().MigrateAsync("20261111174651_BoardLoginMaxLength", cancellationToken: Cancel);
            if (database == used)
            {
                db.Users.Add(new User { Email = "john@example.com", DisplayName = "John" });
                await db.SaveChangesAsync(Cancel);
            }

            await db.Database.MigrateAsync(Cancel);
        }

        await using (var db = await used.Factory.CreateDbContextAsync(Cancel))
        {
            var installation = await db.Installations.SingleAsync(Cancel);
            Assert.NotNull(installation.SetupDoneUtc);
            Assert.False(await db.Boards.AnyAsync(Cancel));
        }

        await using (var db = await empty.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.False(await db.Installations.AnyAsync(Cancel));
        }
    }

    [Fact]
    public async Task Should_RunNoBoard_UntilOneIsChosen()
    {
        await using var database = CreateChoiceDatabase(new() { ["Board:Type"] = "vm204" });
        await database.Services.InitializeDatabaseAsync(Cancel);
        var boards = database.Services.GetRequiredService<BoardRegistry>();

        // A new installation, and one part of the way through the guide: Board:Type doesn't choose for it.
        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);
        Assert.Empty(boards.All);
        await AddInstallationAsync(database, new Installation());
        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        Assert.Empty(boards.All);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await db.Relays.AnyAsync(Cancel));
        Assert.False(await db.Inputs.AnyAsync(Cancel));
    }

    [Fact]
    public async Task Should_RunTheSavedModel_AndSeedItsRows_AtStart()
    {
        await using var database = CreateChoiceDatabase(new() { ["Board:Type"] = "vm201" });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await AddInstallationAsync(database, new Installation { SetupDoneUtc = Now }, boardType: "waveshare-16");

        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        Assert.Equal("waveshare-16", database.Services.Live().Model?.Id);
        Assert.Equal(16, database.Services.Live().Capabilities.RelayCount);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(16, await db.Relays.CountAsync(Cancel));
        Assert.Equal(16, await db.RelayRuntimes.CountAsync(Cancel));
        Assert.Equal("Waveshare Modbus PoE ETH Relay 16CH", (await db.Boards.SingleAsync(Cancel)).Name);
    }

    // An installation in use from before the guide chose the model keeps the board it ran: Board:Type's, or the VM201.
    [Theory]
    [InlineData(null, "vm201")]
    [InlineData("vm208", "vm208")]
    public async Task Should_KeepTheEarlierBoard_OfAnInstallationInUse(string? type, string expected)
    {
        await using var database = CreateChoiceDatabase(new() { ["Board:Type"] = type });
        await database.Services.InitializeDatabaseAsync(Cancel);

        // As the migration MoveToBoards left it: the board's row, without a model.
        await AddInstallationAsync(database, new Installation { SetupDoneUtc = Now }, boardType: "");

        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        Assert.Equal(expected, database.Services.Live().Model?.Id);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal(expected, board.Type);
        Assert.Equal(BoardCatalogue.Find(expected)!.Model.Name, board.Name);
    }

    // An installation in use whose last board was removed has no board, as a new one: Board:Type doesn't bring one back.
    [Fact]
    public async Task Should_RunNoBoard_AfterTheLastBoardWasRemoved()
    {
        await using var database = CreateChoiceDatabase(new() { ["Board:Type"] = "vm204" });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await AddInstallationAsync(database, new Installation { SetupDoneUtc = Now });

        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        Assert.Empty(database.Services.GetRequiredService<BoardRegistry>().All);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await db.Boards.AnyAsync(Cancel));
        Assert.False(await db.Relays.AnyAsync(Cancel));
    }

    // A new installation has no board until the guide chooses one: then it gets its row, named after the model.
    [Fact]
    public async Task Should_AddTheBoard_WhenTheGuideChoosesIt()
    {
        await using var database = CreateChoiceDatabase();
        await database.Services.InitializeDatabaseAsync(Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.False(await db.Boards.AnyAsync(Cancel));
        }

        await database.Services.GetRequiredService<BoardChoice>().ChooseAsync(BoardCatalogue.Find("vm204")!.Model, Cancel);

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await check.Boards.SingleAsync(Cancel);
        Assert.Equal(("vm204", "Velleman VM204", (string?)null, (int?)null), (board.Type, board.Name, board.Host, board.Port));
        Assert.Equal(board.Id, (await check.BoardRuntimes.SingleAsync(Cancel)).BoardId);
        var relays = await check.Relays.OrderBy(r => r.Id).ToListAsync(Cancel);
        Assert.Equal(4, relays.Count);
        Assert.All(relays, r => Assert.Equal((board.Id, r.Id), (r.BoardId, r.Channel)));
        Assert.All(await check.Inputs.ToListAsync(Cancel), i => Assert.Equal((board.Id, i.Id), (i.BoardId, i.Channel)));
    }

    // An installation upgraded from before the board had a row of its own, whose model was never saved: its board keeps
    // its rows and gets the model it ran (Board:Type, or the VM201) and that model's name.
    [Fact]
    public async Task Should_GiveTheBoardTheEarlierModel_WhenItHasRowsButNoModel()
    {
        await using var database = CreateChoiceDatabase();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await AddInstallationAsync(database, new Installation { SetupDoneUtc = Now });

        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        Assert.Equal("vm201", database.Services.Live().Model?.Id);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal(("vm201", "Velleman VM201"), (board.Type, board.Name));
        Assert.Equal(8, await db.Relays.CountAsync(r => r.BoardId == board.Id, Cancel));
    }

    [Fact]
    public async Task Should_KeepTheBoardsOwnName_AtStart()
    {
        await using var database = CreateChoiceDatabase();
        await database.Services.InitializeDatabaseAsync(Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.Boards.Add(new Board { Name = "Garage", Type = "vm201", SortOrder = 1 });
            await db.SaveChangesAsync(Cancel);
        }

        await database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel);

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal("Garage", (await check.Boards.SingleAsync(Cancel)).Name);
    }

    [Fact]
    public async Task Should_RefuseToStart_OnASavedModelItDoesNotKnow()
    {
        await using var database = CreateChoiceDatabase();
        await database.Services.InitializeDatabaseAsync(Cancel);
        await AddInstallationAsync(database, new Installation(), boardType: "vm999");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel));
        Assert.Contains("vm999", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_RefuseToStart_OnABoardTypeItDoesNotKnow_ForAnInstallationInUse()
    {
        await using var database = CreateChoiceDatabase(new() { ["Board:Type"] = "vm209" });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await AddInstallationAsync(database, new Installation { SetupDoneUtc = Now }, boardType: "");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.Services.GetRequiredService<BoardChoice>().ApplySavedAsync(Cancel));
        Assert.Equal("Board:Type is \"vm209\", which isn't a board the app knows. Use one of: vm201, vm204, vm208, waveshare-8, waveshare-8b, waveshare-8c, waveshare-16, waveshare-30, denkovi-smartden-ip-16r-mt, denkovi-daenetip2-v2-16, denkovi-daenetip2-v2-8, denkovi-daenetip2-v2-2, devantech-eth002, devantech-eth008, devantech-eth1610, devantech-eth1620, devantech-eth484, devantech-eth8020, advantech-adam-6060, advantech-adam-6066, advantech-adam-6260, shelly-1, shelly-2, shelly-3, shelly-4, tasmota-1, tasmota-2, tasmota-3, tasmota-4.", error.Message);
    }

    [Fact]
    public async Task Should_SwitchToTheChosenModel_WhileTheAppRuns()
    {
        await using var rig = await Rig.StartAsync();
        var live = rig.Database.Services.Live();

        await rig.Setup.ChooseBoardAsync("vm201", Cancel);
        var vm201 = live.Active;
        await rig.Setup.ChooseBoardAsync(" VM204 ", Cancel);
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Setup.ChooseBoardAsync("vm999", Cancel));

        Assert.Equal("vm204", live.Model?.Id);
        Assert.Same(live, rig.Database.Services.Live());
        Assert.NotSame(vm201, live.Active);
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal(("vm204", "Velleman VM204"), (board.Type, board.Name));
    }

    [Fact]
    public async Task Should_AddTheRowsOfABiggerBoard_WhenChosen()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Setup.ChooseBoardAsync("waveshare-30", Cancel);

        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(Enumerable.Range(1, 30), await db.Relays.OrderBy(r => r.Id).Select(r => r.Id).ToListAsync(Cancel));
        Assert.Equal(30, await db.RelayRuntimes.CountAsync(Cancel));
    }

    [Fact]
    public async Task Should_NotChangeTheModel_OnceDone()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Setup.MarkDoneAsync(Cancel);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Setup.ChooseBoardAsync("vm204", Cancel));

        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal("", (await db.Boards.SingleAsync(Cancel)).Type);
    }

    [Fact]
    public async Task Should_GiveATriedRelayAnAutoOff_AtTheEndOfTheTry()
    {
        // The try's turn-off waits on this clock, so it can't come before the auto-off is saved.
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(time: time);

        await rig.Setup.TryAsync(3, "john@example.com", Cancel);

        // The app could stop before the turn-off in memory runs: auto-off ends it then.
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            var runtime = await db.RelayRuntimes.SingleAsync(r => r.RelayId == 3, Cancel);
            Assert.Equal(Now + SetupHandler.TryAutoOffAfter, runtime.AutoOffAtUtc);
        }

        Assert.True(rig.Board.State.IsOn(3));
        time.Advance(SetupHandler.TryLength);
        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3));
    }

    // A board's pulse as the Devantech boards have it.
    private static readonly PulseAbility TenthsUpTo25s = new(TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(25.5), TimeSpan.FromSeconds(0.1));

    // On a board with a pulse, "Try" uses it: the board turns the relay off by itself, also when the app has stopped
    // meanwhile, and the try is one event, the person's. The board's own OFF isn't taken for a change outside the app.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task Should_TryWithTheBoardsPulse_WhenItHasOne(int secondsUntilTheOffShows)
    {
        await using var rig = await Rig.StartAsync(startRecorder: true, pulse: TenthsUpTo25s);
        var time = (FixedTimeProvider)rig.Database.Services.GetRequiredService<TimeProvider>();
        rig.Board.Time = time;

        await rig.Setup.TryAsync(3, JohnEmail, Cancel);

        Assert.Equal([(ChannelMask.Of(3), SetupHandler.TryLength)], rig.Board.Pulses);
        Assert.True(rig.Board.State.IsOn(3));
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            var runtime = await db.RelayRuntimes.SingleAsync(r => r.RelayId == 3, Cancel);
            Assert.Equal((JohnEmail, Now + SetupHandler.TryLength + RelayControl.PulseBackstop), (runtime.TurnedOnBy, runtime.AutoOffAtUtc));
        }

        // The board's own end of the pulse, with nothing from the app: at once, or on a polled board after a slow poll,
        // well past the 5 s an ordinary expectation lasts.
        var expected = rig.Database.Services.Live().Expected;
        await Wait.UntilAsync(() => !expected.IsPending(3, on: true));
        time.Now += TimeSpan.FromSeconds(secondsUntilTheOffShows);
        await rig.Board.EndPulsesAsync();
        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3) && !expected.IsPending(3, on: false));

        await using var check = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        var events = await check.EventLog.Where(e => e.RelayId == 3).ToListAsync(Cancel);
        var entry = Assert.Single(events);
        Assert.Equal((JohnEmail, EventActions.Pulse, """{"milliseconds":2000}"""), (entry.Actor, entry.Action, entry.Details));
    }

    // While the app's pulse runs, nobody switches the relay by hand: on the VM204 an ON would be undone by the pulse's
    // end. A person's ON and OFF and another pulse are refused, sending and logging nothing; "All off" and an input's
    // OFF still go. Once the pulse has ended and the board shows the relay off, it switches as usual.
    [Fact]
    public async Task Should_LockTheRelay_WhileTheAppsPulseRuns()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(pulse: TenthsUpTo25s, time: time);
        var control = rig.Database.Services.GetRequiredService<RelayControl>();
        var live = rig.Database.Services.Live();

        await control.PulseAsync(3, TimeSpan.FromSeconds(2), JohnEmail, Cancel);

        Assert.True(live.IsPulsing(3));
        Assert.False(live.IsPulsing(4));
        await Assert.ThrowsAsync<RelayPulsingException>(() => control.TurnOnAsync(3, JohnEmail, Cancel));
        await Assert.ThrowsAsync<RelayPulsingException>(() => control.TurnOffAsync(3, JohnEmail, Cancel));
        await Assert.ThrowsAsync<RelayPulsingException>(() => control.PulseAsync(3, TimeSpan.FromSeconds(2), JohnEmail, Cancel));
        await Assert.ThrowsAsync<RelayPulsingException>(() => control.TurnOnAsync(3, EventActors.ForInput(1), Cancel));
        // The fake board's pulse switches the relay on through its ON: that is all that went out.
        Assert.Equal([(ChannelMask.Of(3), true)], rig.Board.Sent);
        Assert.Single(rig.Board.Pulses);
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal([EventActions.Pulse], await db.EventLog.Select(e => e.Action).ToListAsync(Cancel));
        }

        // "All off" and an input's OFF aren't locked: the relay ends off anyway.
        await control.TurnOffAsync(3, EventActors.ForInput(1), Cancel);
        await control.TurnAllOffAsync(live.BoardId, JohnEmail, Cancel);
        Assert.Equal([(ChannelMask.Of(3), true), (ChannelMask.Of(3), false), (rig.Board.Capabilities.AllRelays, false)], rig.Board.Sent);
        Assert.False(rig.Board.State.IsOn(3));
        Assert.True(live.IsPulsing(3));

        // Over for good once the board has shown it off after the pulse's length: a person's ON and then OFF both go.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(live.IsPulsing(3));
        await control.TurnOnAsync(3, JohnEmail, Cancel);
        Assert.True(rig.Board.State.IsOn(3));
        Assert.False(live.IsPulsing(3));
        await control.TurnOffAsync(3, JohnEmail, Cancel);
        Assert.False(rig.Board.State.IsOn(3));
    }

    // Two pulses of the same relay at once: one goes and locks the relay, the other is refused without touching its
    // lock or its expectations. A pulse always checked and locked in one step, with no wait in between, so this guards
    // the lock's keeping; the test below catches a press that doesn't hold the relay.
    [Fact]
    public async Task Should_RefuseTheSecondOfTwoPulsesAtOnce_AndKeepTheFirstsLock()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(pulse: TenthsUpTo25s, time: time);
        var control = rig.Database.Services.GetRequiredService<RelayControl>();
        var live = rig.Database.Services.Live();

        var results = await Task.WhenAll(
            Attempt(() => control.PulseAsync(3, TimeSpan.FromSeconds(2), JohnEmail, Cancel)),
            Attempt(() => control.PulseAsync(3, TimeSpan.FromSeconds(2), JohnEmail, Cancel)));

        Assert.Single(results, r => r is null);
        Assert.IsType<RelayPulsingException>(Assert.Single(results, r => r is not null));
        Assert.Single(rig.Board.Pulses);
        Assert.True(live.IsPulsing(3));
        Assert.True(live.Expected.IsPending(3, on: false));
        await Assert.ThrowsAsync<RelayPulsingException>(() => control.TurnOnAsync(3, JohnEmail, Cancel));

        static async Task<Exception?> Attempt(Func<Task> pulse)
        {
            try
            {
                await pulse();
                return null;
            }
            catch (RelayPulsingException ex)
            {
                return ex;
            }
        }
    }

    // A person's ON or OFF on its way to the board holds the relay: a pulse of it started meanwhile is refused, so the
    // press can't undo the pulse or end it early (Issue #620).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_RefuseAPulse_WhileAPressOfTheRelayIsOnItsWay(bool on)
    {
        await using var rig = await Rig.StartAsync(pulse: TenthsUpTo25s);
        var control = rig.Database.Services.GetRequiredService<RelayControl>();
        var live = rig.Database.Services.Live();
        Exception? refused = null;

        // The press waits at the board until the pulse is decided.
        Func<Task> startPulse = async () =>
        {
            (rig.Board.BeforeOn, rig.Board.BeforeOff) = (null, null);
            refused = await Record.ExceptionAsync(() => control.PulseAsync(3, TimeSpan.FromSeconds(2), JohnEmail, Cancel));
        };
        if (on)
        {
            rig.Board.BeforeOn = startPulse;
            await control.TurnOnAsync(3, JohnEmail, Cancel);
        }
        else
        {
            rig.Board.SetRelay(3, true);
            rig.Board.BeforeOff = startPulse;
            await control.TurnOffAsync(3, JohnEmail, Cancel);
        }

        Assert.IsType<RelayPulsingException>(refused);
        Assert.Empty(rig.Board.Pulses);
        Assert.False(live.IsPulsing(3));
        Assert.Equal(on, rig.Board.State.IsOn(3));
    }

    // A board whose pulse can't do 2 s: "Try" turns the relay on and off itself, as on a board without one.
    [Fact]
    public async Task Should_TryWithOnAndOff_WhenThePulseCantDoTheTry()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(pulse: new PulseAbility(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1)), time: time);

        await rig.Setup.TryAsync(3, JohnEmail, Cancel);

        Assert.Empty(rig.Board.Pulses);
        time.Advance(SetupHandler.TryLength);
        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3) && OffLogged(rig, JohnEmail));
    }

    // Without the board, a try with a pulse records nothing and expects nothing.
    [Fact]
    public async Task Should_NotTryWithAPulse_WithoutTheBoard()
    {
        await using var rig = await Rig.StartAsync(pulse: TenthsUpTo25s);
        rig.Board.SetConnected(false);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => rig.Setup.TryAsync(3, JohnEmail, Cancel));

        var expected = rig.Database.Services.Live().Expected;
        Assert.False(expected.IsPending(3, on: true) || expected.IsPending(3, on: false));
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await db.EventLog.AnyAsync(Cancel));
        Assert.Null((await db.RelayRuntimes.SingleAsync(r => r.RelayId == 3, Cancel)).OnSinceUtc);
    }

    // Only lengths the board can do, and only short ones, for "Try", until longer pulses are designed.
    [Theory]
    [InlineData(0.05)]
    [InlineData(2.05)]
    [InlineData(25.6)]
    public async Task Should_RefuseAPulse_ThatTheBoardCantDo(double seconds)
    {
        await using var rig = await Rig.StartAsync(pulse: TenthsUpTo25s);
        var control = rig.Database.Services.GetRequiredService<RelayControl>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => control.PulseAsync(3, TimeSpan.FromSeconds(seconds), JohnEmail, Cancel));
        Assert.Empty(rig.Board.Pulses);
    }

    [Fact]
    public async Task Should_RefuseAPulse_LongerThanATry()
    {
        await using var rig = await Rig.StartAsync(pulse: new PulseAbility(TimeSpan.FromSeconds(1), TimeSpan.FromHours(99), TimeSpan.FromSeconds(1)));
        var control = rig.Database.Services.GetRequiredService<RelayControl>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => control.PulseAsync(3, RelayControl.MaxPulse + TimeSpan.FromSeconds(1), JohnEmail, Cancel));
        await control.PulseAsync(3, RelayControl.MaxPulse, JohnEmail, Cancel);
        Assert.Equal([(ChannelMask.Of(3), RelayControl.MaxPulse)], rig.Board.Pulses);
    }

    [Fact]
    public async Task Should_RefuseToPulseARelayInAGroup_OrOnABoardWithoutAPulse()
    {
        await using (var rig = await Rig.StartAsync(pulse: TenthsUpTo25s))
        {
            await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
            {
                var group = new RelayGroup { BoardId = 1, Name = "Fan heater" };
                group.AddStep("Fan", 1, startDelaySec: 3);
                group.AddStep("Heat", 2, startDelaySec: 3);
                db.RelayGroups.Add(group);
                await db.SaveChangesAsync(Cancel);
            }

            await Assert.ThrowsAsync<RelayInGroupException>(() => rig.Setup.TryAsync(2, JohnEmail, Cancel));
            Assert.Empty(rig.Board.Pulses);
        }

        await using var plain = await Rig.StartAsync();
        var control = plain.Database.Services.GetRequiredService<RelayControl>();
        await Assert.ThrowsAsync<NotSupportedException>(() => control.PulseAsync(3, SetupHandler.TryLength, JohnEmail, Cancel));
        Assert.False(plain.Board.State.IsOn(3));
    }

    // A pulse that failed after the board switched: nothing is logged for the person, and what the board did shows as
    // a change outside the app.
    [Fact]
    public async Task Should_LogExternal_WhenAPulseSwitchedButFailed()
    {
        await using var rig = await Rig.StartAsync(startRecorder: true, pulse: TenthsUpTo25s);
        rig.Board.SwitchSilentlyThenFail = true;

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => rig.Setup.TryAsync(3, JohnEmail, Cancel));
        await rig.Board.RefreshAsync(Cancel);

        await Wait.UntilAsync(() =>
        {
            using var db = rig.Database.Factory.CreateDbContext();
            return db.EventLog.Any(e => e.RelayId == 3 && e.Actor == EventActors.External && e.Action == EventActions.On);
        });
        await using var check = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await check.EventLog.AnyAsync(e => e.Actor == JohnEmail, Cancel));
    }

    [Fact]
    public async Task Should_BeDone_OnceMarked()
    {
        await using var rig = await Rig.StartAsync();

        Assert.False(await rig.Setup.IsDoneAsync(Cancel));
        await rig.Setup.ChooseBoardAsync("vm201", Cancel);
        Assert.False(await rig.Setup.IsDoneAsync(Cancel));
        await rig.Setup.MarkDoneAsync(Cancel);

        Assert.True(await rig.Setup.IsDoneAsync(Cancel));
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        var installation = await db.Installations.SingleAsync(Cancel);
        Assert.Equal(Now, installation.SetupDoneUtc);
        Assert.Equal("vm201", (await db.Boards.SingleAsync(Cancel)).Type);
    }

    [Fact]
    public async Task Should_SaveNamesAndInUse_KeepingTheDefaultForAnEmptyName()
    {
        await using var rig = await Rig.StartAsync();
        var relays = await rig.Setup.RelaysAsync(await rig.Database.Services.FirstBoardIdAsync(), Cancel);
        Assert.Equal(8, relays.Count);
        Assert.All(relays, r => Assert.True(r.HasDefaultName));

        var error = await rig.Setup.SaveRelaysAsync(
            [new(1, " Fan – Lathe ", true), new(2, "", true), new(7, "  ", false)],
            "john@example.com",
            Cancel);

        Assert.Null(error);
        relays = await rig.Setup.RelaysAsync(await rig.Database.Services.FirstBoardIdAsync(), Cancel);
        Assert.Equal(("Fan – Lathe", true), (relays[0].Name, relays[0].IsActive));
        Assert.Equal(("Relay 2", true), (relays[1].Name, relays[1].IsActive));
        Assert.Equal(("Relay 7", false), (relays[6].Name, relays[6].IsActive));
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        var events = await db.EventLog.OrderBy(e => e.Id).Select(e => new { e.RelayId, e.Action }).ToListAsync(Cancel);
        Assert.Equal([new { RelayId = (int?)1, Action = EventActions.Rename }, new { RelayId = (int?)7, Action = EventActions.Deactivate }], events);
    }

    [Fact]
    public async Task Should_TurnARelayOnForAMoment_WhenTried()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(time: time);

        await rig.Setup.TryAsync(3, "john@example.com", Cancel);

        Assert.True(rig.Board.State.IsOn(3));
        time.Advance(SetupHandler.TryLength);
        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3));
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        await Wait.UntilAsync(() => db.EventLog.Count() == 2);
        var actions = await db.EventLog.OrderBy(e => e.Id).Select(e => e.Action).ToListAsync(Cancel);
        Assert.Equal([EventActions.On, EventActions.Off], actions);
    }

    [Fact]
    public async Task Should_StillTurnATriedRelayOff_WhenItsAutoOffCannotBeSaved()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(time: time);
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            // Refuses an update that only sets the auto-off: the one "Try" makes after ON has gone out.
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fail_auto_off BEFORE UPDATE OF \"AutoOffAtUtc\" ON \"RelayRuntime\" " +
                "WHEN NEW.\"OnSinceUtc\" IS OLD.\"OnSinceUtc\" AND NEW.\"AutoOffAtUtc\" IS NOT NULL " +
                "BEGIN SELECT RAISE(ABORT, 'disk full'); END;",
                Cancel);
        }

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Setup.TryAsync(3, "john@example.com", Cancel));

        Assert.True(rig.Board.State.IsOn(3));
        time.Advance(SetupHandler.TryLength);
        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3));

        // Until the turn-off has saved its event too, so the test's database isn't deleted under it.
        await Wait.UntilAsync(() =>
        {
            using var db = rig.Database.Factory.CreateDbContext();
            return db.EventLog.Any(e => e.RelayId == 3 && e.Action == EventActions.Off);
        });
    }

    [Fact]
    public async Task Should_RefuseToTryARelayInAGroup()
    {
        await using var rig = await Rig.StartAsync();
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            var group = new RelayGroup { BoardId = 1, Name = "Fan heater" };
            group.AddStep("Fan", 1, startDelaySec: 3);
            group.AddStep("Heat", 2, startDelaySec: 3);
            db.RelayGroups.Add(group);
            await db.SaveChangesAsync(Cancel);
        }

        await Assert.ThrowsAsync<RelayInGroupException>(() => rig.Setup.TryAsync(2, "john@example.com", Cancel));

        Assert.False(rig.Board.State.IsOn(2));
        Assert.Equal("Fan heater", (await rig.Setup.RelaysAsync(await rig.Database.Services.FirstBoardIdAsync(), Cancel))[1].GroupName);
    }

    // The board switched the relay on although "Try"'s ON was reported as failed: it is turned off after the try, not
    // left on for its full auto-off.
    [Fact]
    public async Task Should_TurnATriedRelayOff_WhenItsOnFailedButCameOn()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(startRecorder: true, time: time);
        rig.Board.SwitchSilentlyThenFail = true;

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => rig.Setup.TryAsync(3, JohnEmail, Cancel));
        await rig.Board.RefreshAsync(Cancel);
        time.Advance(SetupHandler.TryLength);

        await Wait.UntilAsync(() => !rig.Board.State.IsOn(3) && OffLogged(rig, JohnEmail));
    }

    private const string JohnEmail = "john@example.com";

    private static bool OffLogged(Rig rig, string actor)
    {
        using var db = rig.Database.Factory.CreateDbContext();
        return db.EventLog.Any(e => e.RelayId == 3 && e.Action == EventActions.Off && e.Actor == actor);
    }

    // An ON that never reached the board leaves nothing to turn off: no OFF goes out and nothing is logged.
    [Fact]
    public async Task Should_SendNoOff_WhenATriedOnFailedAndNothingCameOn()
    {
        var logs = new LogCollector();
        var time = new ManualTimeProvider(new DateTimeOffset(Now));
        await using var rig = await Rig.StartAsync(logs, startRecorder: true, time: time);
        rig.Board.SetConnected(false);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => rig.Setup.TryAsync(3, JohnEmail, Cancel));
        rig.Board.SetConnected(true);
        time.Advance(SetupHandler.TryLength);

        await Wait.UntilAsync(() => logs.Contains("\"Try\" of relay 3 failed and the relay didn't come on"));
        Assert.False(rig.Board.State.IsOn(3));
        await using var db = await rig.Database.Factory.CreateDbContextAsync(Cancel);
        Assert.DoesNotContain(await db.EventLog.ToListAsync(Cancel), e => e.RelayId == 3);
    }

    [Fact]
    public async Task Should_NotTry_WithoutTheBoard()
    {
        await using var rig = await Rig.StartAsync();
        rig.Board.SetConnected(false);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => rig.Setup.TryAsync(3, "john@example.com", Cancel));
    }

    [Fact]
    public async Task Should_NotCountASaveOfTheSameAddressAndLogin_AsAMove()
    {
        await using var database = TestDatabase.Create(
            (services, configuration) => services.AddBoards(configuration),
            new Dictionary<string, string?> { ["Vm201:Host"] = "127.0.0.1" });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await database.Services.UseBoardAsync("vm201");
        var connection = database.Services.Live();
        var (endpoint, login) = (connection.Endpoint, connection.Login);

        connection.SetEndpoint(new BoardEndpoint("127.0.0.1", 9760));
        connection.SetLogin(BoardLogin.None);
        Assert.False(BoardContact.HasMoved(connection, endpoint, login));

        connection.SetEndpoint(new BoardEndpoint("127.0.0.2", 9760));
        Assert.True(BoardContact.HasMoved(connection, endpoint, login));
    }

    [Fact]
    public async Task Should_AskTheBoard_OnCheckAgain()
    {
        var board = new FakeRelayBoard();

        Assert.True(await Wait.ForAsync(BoardContact.AskAsync(board, WaitTimeout, new ManualTimeProvider(), Cancel)));
    }

    [Fact]
    public async Task Should_SayNotFound_WhenTheBoardDoesNotAnswerTheCheck()
    {
        var silent = new FakeRelayBoard { IgnoreRefresh = true };
        var gone = new FakeRelayBoard(connected: false);
        var time = new ManualTimeProvider();

        var asking = BoardContact.AskAsync(silent, WaitTimeout, time, Cancel);
        await Wait.UntilAsync(() => time.PendingTimers > 0);
        Assert.False(asking.IsCompleted);
        time.Advance(WaitTimeout);

        Assert.False(await Wait.ForAsync(asking));
        Assert.False(await Wait.ForAsync(BoardContact.AskAsync(gone, WaitTimeout, time, Cancel)));
    }

    [Fact]
    public async Task Should_FindTheBoard_WhenAlreadyConnected()
    {
        var board = new FakeRelayBoard();
        using var contact = BoardContact.Watch(board);

        Assert.Equal(BoardContactResult.Connected, await Wait.ForAsync(contact.WaitAsync(moved: false, WaitTimeout, new ManualTimeProvider(), Cancel)));
    }

    // The old connection reports again before the wait: had it counted, the wait would end at once. The clock never
    // moves, so nothing else can end it.
    [Fact]
    public async Task Should_NotCountTheOldConnection_AfterAMove()
    {
        var board = new FakeRelayBoard();
        using var contact = BoardContact.Watch(board);
        board.SetConnected(true);
        var wait = contact.WaitAsync(moved: true, WaitTimeout, new ManualTimeProvider(), Cancel);
        Assert.False(wait.IsCompleted);

        board.SetConnected(false);
        board.SetConnected(true);

        Assert.Equal(BoardContactResult.Connected, await Wait.ForAsync(wait));
    }

    // The client reconnects at once: the board can be back at its new address before the save even returns.
    [Fact]
    public async Task Should_FindTheBoard_WhenItReconnectedBeforeTheWait()
    {
        var board = new FakeRelayBoard();
        using var contact = BoardContact.Watch(board);
        board.SetConnected(false);
        board.SetConnected(true);

        Assert.Equal(BoardContactResult.Connected, await Wait.ForAsync(contact.WaitAsync(moved: true, WaitTimeout, new ManualTimeProvider(), Cancel)));
    }

    [Fact]
    public async Task Should_FindTheBoard_WhenItConnectsInTime()
    {
        var board = new FakeRelayBoard(connected: false);
        using var contact = BoardContact.Watch(board);
        var wait = contact.WaitAsync(moved: true, WaitTimeout, new ManualTimeProvider(), Cancel);

        board.SetConnected(true);

        Assert.Equal(BoardContactResult.Connected, await Wait.ForAsync(wait));
    }

    [Fact]
    public async Task Should_GiveUp_WhenTheBoardDoesNotAnswer()
    {
        var board = new FakeRelayBoard(connected: false);
        using var contact = BoardContact.Watch(board);
        var time = new ManualTimeProvider();

        var wait = contact.WaitAsync(moved: false, WaitTimeout, time, Cancel);
        Assert.False(wait.IsCompleted);
        time.Advance(WaitTimeout);

        Assert.Equal(BoardContactResult.NoAnswer, await Wait.ForAsync(wait));
    }

    // A board that refuses the connection says why at once: the wait ends then, not after its 10 s.
    [Fact]
    public async Task Should_EndTheWait_WhenTheBoardRefusesTheConnection()
    {
        var board = new FakeRelayBoard(connected: false);
        var problem = new ConnectionProblem(ConnectionProblemKind.LoginRefused, Vm201Model.Model);
        using var contact = BoardContact.Watch(board);
        var wait = contact.WaitAsync(moved: true, TimeSpan.FromMinutes(5), new ManualTimeProvider(), Cancel);
        Assert.False(wait.IsCompleted);

        board.SetProblem(problem);

        Assert.Equal(new BoardContactResult(false, problem), await Wait.ForAsync(wait));
    }

    // A problem the board reported already, with nothing moved since, is the answer.
    [Fact]
    public async Task Should_GiveTheProblem_TheBoardReportedAlready()
    {
        var board = new FakeRelayBoard(connected: false);
        var problem = new ConnectionProblem(ConnectionProblemKind.WrongModel, Contactor.Boards.Devantech.DevantechModels.Eth008);
        board.SetProblem(problem);
        using var contact = BoardContact.Watch(board);

        Assert.Equal(new BoardContactResult(false, problem), await Wait.ForAsync(contact.WaitAsync(moved: false, TimeSpan.FromMinutes(5), new ManualTimeProvider(), Cancel)));
    }

    // A problem cleared (a new login) and no answer after it: no answer, not the problem from before.
    [Fact]
    public async Task Should_SayNoAnswer_WhenTheProblemIsClearedAndNothingComes()
    {
        var board = new FakeRelayBoard(connected: false);
        board.SetProblem(new ConnectionProblem(ConnectionProblemKind.LoginRefused, Vm201Model.Model));
        using var contact = BoardContact.Watch(board);
        board.SetProblem(null);
        var time = new ManualTimeProvider();

        var wait = contact.WaitAsync(moved: true, WaitTimeout, time, Cancel);
        Assert.False(wait.IsCompleted);
        time.Advance(WaitTimeout);

        Assert.Equal(BoardContactResult.NoAnswer, await Wait.ForAsync(wait));
    }

    // Issue #522: "Check again" asks the connection to try once more only while it waits after a refusal, never during
    // a connect under way or its usual short wait, so one press never sends the password twice.
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, ConnectionProblemKind.LoginRefused, true)]
    [InlineData(false, ConnectionProblemKind.AskedToWait, true)]
    [InlineData(false, ConnectionProblemKind.LoginNeeded, false)]
    [InlineData(false, ConnectionProblemKind.WrongModel, false)]
    [InlineData(false, ConnectionProblemKind.CoverProfile, false)]
    [InlineData(true, null, false)]
    public void Should_TryAgain_OnlyWhileTheConnectionWaitsAfterARefusal(bool connected, ConnectionProblemKind? kind, bool expected)
    {
        var problem = kind is { } k ? new ConnectionProblem(k, Vm201Model.Model) : null;
        var state = new BoardState(connected, ChannelMask.None, ChannelMask.None, null, problem);

        Assert.Equal(expected, BoardContact.ShouldTryAgain(state));
    }

    [Theory]
    [InlineData(8, 1, 0, "8 relays · 1 input")]
    [InlineData(4, 4, 1, "4 relays · 4 inputs · 1 analog input")]
    [InlineData(1, 0, 2, "1 relay · 2 analog inputs")]
    public void Should_DescribeWhatAModelHas(int relays, int inputs, int analog, string text)
    {
        Assert.Equal(text, TestTexts.Setup.Capabilities(new BoardCapabilities(relays, inputs, ReportsChanges: true, analog == 0 ? null : new AnalogAbility(analog, 1023, 5m))));
    }

    [Fact]
    public void Should_SayTheInputsComeFromTheDevice_ForAShelly()
    {
        // Its catalogue entry's 4 inputs are only the most a device may have: not a number to show.
        Assert.Equal("1 relay · inputs read from the device", TestTexts.Setup.Capabilities(Contactor.Boards.Shelly.ShellyModels.OneRelay.Capabilities));
    }

    [Theory]
    [InlineData(6, 2, "6 in use, 2 hidden")]
    [InlineData(8, 0, "8 in use")]
    [InlineData(0, 4, "None in use, 4 hidden")]
    public void Should_SummariseTheRelaysInUse(int inUse, int hidden, string text)
    {
        Assert.Equal(text, TestTexts.Setup.RelaysInUse(inUse, hidden));
    }

    [Theory]
    [InlineData(AccessGroup.LocalNetwork, "en", "Local network")]
    [InlineData(AccessGroup.PrivateAccess, "en", "Private access")]
    [InlineData(AccessGroup.PublicAddress, "en", "Public address")]
    [InlineData(AccessGroup.LocalNetwork, "sv", "Lokalt nätverk")]
    [InlineData(AccessGroup.PrivateAccess, "sv", "Privat åtkomst")]
    [InlineData(AccessGroup.PublicAddress, "sv", "Publik adress")]
    public void Should_NameEachGroupOfWaysIn(AccessGroup group, string language, string text)
    {
        using var culture = TestCulture.Language(language);

        Assert.Equal(text, TestTexts.Setup.Name(group));
    }

    [Fact]
    public void Should_RefuseToName_AGroupOfWaysInItDoesNotKnow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TestTexts.Setup.Name((AccessGroup)99));
    }

    // "How do people reach the app?": the ways in under their groups' headings, in order, each group a group of choices
    // named by its heading (not a landmark of its own), and every choice still one radio of the same set.
    [Fact]
    public async Task Should_GroupTheWaysIn_UnderTheirHeadings()
    {
        await using var app = new TestWebApp(configureServices: services => services.AddSingleton(new LanguageCatalogue([LanguageCatalogue.English])), setUp: false);
        using (var http = app.CreateClient())
        {
            await http.GetAsync("/setup", Cancel);
        }

        using var page = await PageRenderer.StartAsync<Contactor.Web.Components.SetupGuide>(app.Services, "john@example.com", "John");

        await AssertWaysInGroupedAsync(page, ["Local network", "Private access", "Public address"], "SIMPLEST");
    }

    /// <summary>
    /// That the guide's way-in step shows <paramref name="headings"/> in order, each a heading that names a group of
    /// choices, with every way in a radio of one set and the simplest one tagged <paramref name="simplest"/>.
    /// </summary>
    internal static async Task AssertWaysInGroupedAsync(PageRenderer page, string[] headings, string simplest)
    {
        var text = await page.TextAsync();
        var at = headings.Select(h => text.IndexOf(h, StringComparison.Ordinal)).ToArray();
        Assert.All(at, i => Assert.True(i >= 0, text));
        Assert.Equal(at.Order(), at);
        Assert.Contains(simplest, text, StringComparison.Ordinal);

        foreach (var (group, heading) in Enum.GetValues<AccessGroup>().Zip(headings))
        {
            var id = Contactor.Web.Components.SetupGuide.GroupHeadingId(group);
            Assert.True(await page.HasAsync(a => PageRenderer.With("id", id)(a) && PageRenderer.WithText(heading)(a)), heading);
            Assert.True(await page.HasAsync(a => PageRenderer.With("role", "group")(a) && PageRenderer.With("aria-labelledby", id)(a)), heading);
        }

        // No group is a landmark, nor named a second time.
        Assert.False(await page.HasAsync(a => a.ContainsKey("aria-label") && headings.Contains(a["aria-label"]?.ToString())));
        Assert.True(await page.HasAsync(PageRenderer.With("role", "radiogroup")));

        var radios = new List<string?>();
        await page.HasAsync(a =>
        {
            if (PageRenderer.With("type", "radio")(a))
            {
                radios.Add(a.GetValueOrDefault("name")?.ToString());
            }

            return false;
        });
        Assert.Equal(AccessCatalogue.All.Count, radios.Count);
        Assert.All(radios, name => Assert.Equal("way-in", name));
    }

    private static async Task<List<EventLogEntry>> EventsAsync(TestDatabase database)
    {
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        return await db.EventLog.OrderBy(e => e.Id).ToListAsync(Cancel);
    }

    private static TestDatabase CreateChoiceDatabase(Dictionary<string, string?>? settings = null)
    {
        return TestDatabase.Create((services, configuration) => services.AddBoards(configuration), settings);
    }

    private static async Task AddInstallationAsync(TestDatabase database, Installation installation, string? boardType = null)
    {
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        db.Installations.Add(installation);
        if (boardType is not null)
        {
            db.Boards.Add(new Board { Type = boardType, SortOrder = 1 });
        }

        await db.SaveChangesAsync(Cancel);
    }

    // No sign-in: everyone is let in as Someone, and the guide goes on with the board, with nothing about you and no
    // way back to the sign-in.
    [Fact]
    public async Task Should_GoOnWithTheBoard_WithNoSignIn()
    {
        await using var app = new TestWebApp("Development", setUp: false);
        app.SaveBeforeStart(new Installation { AccessType = "local", SignInType = "none" });
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/setup", Cancel));

        Assert.Contains("Which relay board?", html, StringComparison.Ordinal);
        Assert.Contains("PART 2 OF 2", html, StringComparison.Ordinal);
        Assert.Contains("STEP 1 OF 4", html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"back\"", html, StringComparison.Ordinal);
    }

    // The guide's board steps with a board that answers with its own timers on for relays 3 and 5 ("This board has
    // timers of its own" after "Where is the board?", 5 steps in Part 2), and with one that has none (no such step, 4
    // steps). "Keep them" keeps them as the person's choice, "Turn them off" turns them off at the board, and timers
    // turned off at the board meanwhile leave nothing to ask; each goes on to the relays, then "All set".
    [Theory]
    [InlineData("keep")]
    [InlineData("turn off")]
    [InlineData("gone at the board")]
    [InlineData("none")]
    public async Task Should_AskAboutTheBoardsOwnTimers_InTheGuide_AndCountItsSteps(string what)
    {
        var timers = what != "none";
        await using var app = SignedInNotSetUp();
        using (var http = app.CreateClient())
        {
            // Signed in once, as anyone who opens the guide is.
            await http.GetAsync("/setup", Cancel);
        }

        using var page = await PageRenderer.StartAsync<Contactor.Web.Components.SetupGuide>(app.Services, "john@example.com", "John");
        Assert.Contains("About you", await page.TextAsync(), StringComparison.Ordinal);
        await page.ClickAsync(Button("Next"));
        Assert.Contains("STEP 1 OF 4", await page.TextAsync(), StringComparison.Ordinal);
        await page.ClickAsync(PageRenderer.With("aria-labelledby", "brand-label brand-value"));
        await page.ClickAsync(PageRenderer.With("value", "Velleman"));
        await page.ClickAsync(PageRenderer.With("value", "vm201"));
        await page.ClickAsync(Button("Next"));

        // The board chosen, run as a board in memory that answers.
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var first = Assert.Single(registry.All);
        var board = new FakeRelayBoard(ownRules: OwnRulesAbility.ReadsAndTurnsOff);
        await BoardOwnRulesStepTests.AtTheBoardsAddressAsync(app, first.BoardId);
        await registry.ReplaceAsync(new FakeBoardParts(board).Build(first.BoardId, Vm201Model.Model), Cancel);
        board.SetOwnRules(timers ? new OwnRules([new OwnRule(3, OwnRuleKind.Timer), new OwnRule(5, OwnRuleKind.Timer)]) : OwnRules.Empty);
        await page.TypeAsync(PageRenderer.With("id", "host"), "192.168.1.50");
        await page.TypeAsync(PageRenderer.With("id", "port"), "");
        var steps = timers ? 5 : 4;
        Assert.Contains($"STEP 2 OF {steps}", await page.TextAsync(), StringComparison.Ordinal);

        await page.ClickAsync(Button("Next"));
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);

        if (timers)
        {
            var text = await page.TextAsync();
            Assert.Contains("This board has timers of its own", text, StringComparison.Ordinal);
            Assert.Contains("Relay 3", text, StringComparison.Ordinal);
            Assert.Contains("STEP 3 OF 5", text, StringComparison.Ordinal);
            if (what == "keep")
            {
                await page.ClickAsync(Button("Keep them"));
            }
            else if (what == "turn off")
            {
                await page.ClickAsync(Button("Turn them off"));
                Assert.Equal(OwnRules.Empty, board.State.OwnRules);
                var logged = Assert.Single(await db.EventLog.Where(e => e.BoardId == first.BoardId && e.Action == EventActions.BoardOwnRulesTurnedOff).ToListAsync(Cancel));
                Assert.Equal("john@example.com", logged.Actor);
            }
            else
            {
                board.SetOwnRules(OwnRules.Empty);
                await Wait.UntilAsync(() => page.TextAsync().GetAwaiter().GetResult().Contains("Name your relays", StringComparison.Ordinal));
            }
        }

        var relays = await page.TextAsync();
        Assert.Contains("Name your relays", relays, StringComparison.Ordinal);
        Assert.Contains($"STEP {steps - 1} OF {steps}", relays, StringComparison.Ordinal);
        await page.ClickAsync(Button("Next"));

        var done = await page.TextAsync();
        Assert.Contains("All set", done, StringComparison.Ordinal);
        Assert.Contains($"STEP {steps} OF {steps}", done, StringComparison.Ordinal);
        if (what != "keep")
        {
            await Wait.UntilAsync(() => !db.BoardOwnRules.Any(r => r.BoardId == first.BoardId));
        }

        var rows = await db.BoardOwnRules.Where(r => r.BoardId == first.BoardId).OrderBy(r => r.Channel).ToListAsync(Cancel);
        int[] found = what == "keep" ? [3, 5] : [];
        Assert.Equal(found, rows.Select(r => r.Channel));
        Assert.All(rows, r => Assert.Equal("john@example.com", r.KeptBy));
        Assert.Equal(what == "turn off" ? 1 : 0, board.OwnRulesTurnOffs);
    }

    // Issue #721: "Back" from the device search (here once it has ended) leaves it, so "Next" shows the whole
    // step again. The search asks one port on this machine where nothing answers, as the demo's limit does.
    [Fact]
    public async Task Should_ShowTheWholeBoardStep_AfterBackFromTheDeviceSearch()
    {
        await using var app = SignedInNotSetUp(("Boards:OnlyHost", "127.0.0.1"), ("Boards:OnlyPorts", "1-1"));
        using (var http = app.CreateClient())
        {
            await http.GetAsync("/setup", Cancel);
        }

        using var page = await PageRenderer.StartAsync<Contactor.Web.Components.SetupGuide>(app.Services, "john@example.com", "John");
        await page.ClickAsync(Button("Next"));
        Assert.True(await page.HasAsync(PageRenderer.With("aria-labelledby", "brand-label brand-value")));
        await page.ClickAsync(Button("Find devices on the network"));
        Assert.False(await page.HasAsync(PageRenderer.With("aria-labelledby", "brand-label brand-value")));

        await page.ClickAsync(PageRenderer.With("class", "back"));
        Assert.Contains("About you", await page.TextAsync(), StringComparison.Ordinal);
        Assert.False(await page.HasAsync(PageRenderer.With("class", "next hidden")));
        await page.ClickAsync(Button("Next"));

        Assert.Contains("Which relay board?", await page.TextAsync(), StringComparison.Ordinal);
        Assert.True(await page.HasAsync(PageRenderer.With("aria-labelledby", "brand-label brand-value")));
        Assert.False(await page.HasAsync(PageRenderer.With("class", "next hidden")));
        Assert.Empty(page.Errors);
    }

    // While a found device is read and set up, "Back" does nothing: the set-up would go on, and take the place of a board
    // chosen by hand after it. When the device doesn't answer, "Back" works again.
    [Fact]
    public async Task Should_StayOnTheBoardStep_WhileAFoundDeviceIsSetUp()
    {
        await using var device = new TasmotaSimulator(TasmotaModels.OneRelay, "joker", NullLogger.Instance);
        device.Start();
        var time = new ManualTimeProvider();
        await using var app = SignedInNotSetUp(
            services => services.AddSingleton(new DeviceSearch(time, NullLogger<DeviceSearch>.Instance)),
            ("Boards:OnlyHost", "127.0.0.1"),
            ("Boards:OnlyPorts", $"{device.Port}-{device.Port}"));
        using (var http = app.CreateClient())
        {
            await http.GetAsync("/setup", Cancel);
        }

        using var page = await PageRenderer.StartAsync<Contactor.Web.Components.SetupGuide>(app.Services, "john@example.com", "John");
        await page.ClickAsync(Button("Next"));
        await Wait.ForAsync(page.ClickAsync(Button("Find devices on the network")));
        await page.TypeAsync(PageRenderer.With("type", "password"), "joker");

        // The device takes the request and never answers, and the search's clock stands still: held until its power is cut.
        device.AnswerDelay = TimeSpan.FromDays(1);
        var setUp = page.ClickAsync(PageRenderer.With("class", "finish"));
        await page.ClickAsync(PageRenderer.With("class", "back"));
        Assert.DoesNotContain("About you", await page.TextAsync(), StringComparison.Ordinal);
        Assert.False(setUp.IsCompleted);

        await device.CutPowerAsync();
        await Wait.ForAsync(setUp);
        await page.ClickAsync(PageRenderer.With("class", "back"));
        Assert.Contains("About you", await page.TextAsync(), StringComparison.Ordinal);
        Assert.Empty(page.Errors);
    }

    // A button by its words: only buttons have a type.
    private static Func<IReadOnlyDictionary<string, object?>, bool> Button(string text)
    {
        return attributes => attributes.ContainsKey("type") && PageRenderer.WithText(text)(attributes);
    }

    // Part 1 done (Cloudflare and Cloudflare Access, which the test app answers for as John), the guide not yet.
    private static TestWebApp SignedInNotSetUp(params (string Key, string Value)[] more)
    {
        return SignedInNotSetUp(null, more);
    }

    private static TestWebApp SignedInNotSetUp(Action<IServiceCollection>? configureServices, params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>(AccessTokens.Settings);
        foreach (var (key, value) in John)
        {
            settings[key] = value;
        }

        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        var app = new TestWebApp("Development", settings, configureServices: configureServices, setUp: false);
        app.SaveBeforeStart(new Installation { AccessType = "cloudflare", SignInType = "cloudflare-access" });
        return app;
    }

    /// <summary>
    /// The setup guide's handler on a database of its own, with a board in memory with 8 relays in place of the app's
    /// board; the guide's choice of model still builds the real one behind it.
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private Rig(TestDatabase database, FakeRelayBoard board)
        {
            Database = database;
            Board = board;
        }

        public TestDatabase Database { get; }

        public FakeRelayBoard Board { get; }

        public SetupHandler Setup => Database.Services.GetRequiredService<SetupHandler>();

        // The clock is fixed at Now, with real timers, unless the test brings its own.
        public static async Task<Rig> StartAsync(ILoggerProvider? logs = null, bool startRecorder = false, PulseAbility? pulse = null, TimeProvider? time = null)
        {
            var board = new FakeRelayBoard(pulse: pulse);
            var database = TestDatabase.Create((services, configuration) =>
            {
                if (logs is not null)
                {
                    services.AddSingleton(logs);
                }

                services.AddLocalClock(configuration);
                services.AddSingleton<TimeProvider>(time ?? new FixedTimeProvider(new DateTimeOffset(Now)));
                services.AddBoards(configuration);
                services.AddEvents(configuration);
                services.AddRelays(configuration);
                services.AddGroups(configuration);
                services.AddOwnRules(configuration);
                services.AddSetup(configuration);
            });
            await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
            await database.Services.UseFakeBoardAsync(board);
            var rig = new Rig(database, board);
            if (startRecorder)
            {
                // Credits a failed ON to the person when the relay comes on all the same.
                rig._recorder = database.Services.GetServices<IHostedService>().OfType<BoardEventRecorder>().Single();
                await rig._recorder.StartAsync(Cancel);
            }

            return rig;
        }

        private BoardEventRecorder? _recorder;

        public async ValueTask DisposeAsync()
        {
            if (_recorder is not null)
            {
                await _recorder.StopAsync(CancellationToken.None);
            }

            await Database.DisposeAsync();
        }
    }

    /// <summary>Keeps every log message, so a test can wait for one.</summary>
    private sealed class LogCollector : ILoggerProvider, ILogger
    {
        private readonly Lock _lock = new();
        private readonly List<string> _messages = [];

        public bool Contains(string text)
        {
            lock (_lock)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            lock (_lock)
            {
                _messages.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
