using System.Globalization;
using Contactor.Boards;
using Contactor.Boards.Velleman;
using Contactor.Boards.Waveshare;
using Contactor.Web.Components;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Relays;
using Contactor.Web.Persistence;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contactor.Tests.Web;

/// <summary>
/// The "Replace board" guide (<c>/board/{id}/replace</c>, Issue #32): what it sends to the replace, and that it leaves no
/// new board behind and no old board held. Its layout is in screenshots.
/// </summary>
public sealed class BoardReplacePageTests
{
    private const string John = "john@example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Through the guide, VM201 → VM204: relays 1 and 2 swap places on the selects, and the replace puts them there.
    [Fact]
    public async Task Should_Replace_WithTheMappingTheSelectsShow()
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204, relays) = (boards.App, boards.Vm204, boards.Relays);
        using var page = await GuideToReviewAsync(app, vm204, page => SwapAsync(page, relays));

        var text = await page.TextAsync();
        Assert.Contains("Pump → relay 1", text, StringComparison.Ordinal);
        Assert.Contains("Lamp → relay 2", text, StringComparison.Ordinal);
        await page.ClickAsync(Button("Replace the board"));

        var navigation = Assert.IsType<NavigationException>(Assert.Single(Errors(page)));
        Assert.Equal("http://localhost/board/1", navigation.Location);
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Equal("vm204", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
        var now = await db.Relays.Where(r => r.BoardId == 1).OrderBy(r => r.Channel).Select(r => new { r.Id, r.Channel }).ToListAsync(Cancel);
        Assert.Equal([(relays[2], 1), (relays[1], 2), (relays[3], 3), (relays[4], 4)], now.Select(r => (r.Id, r.Channel)));
    }

    // A schedule added after the review: the replace refuses on the fingerprint the review showed, nothing is replaced, and
    // the review is made again with it.
    [Fact]
    public async Task Should_ReplaceNothing_AndShowTheReviewAgain_WhenSomethingChangedSinceTheReview()
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204, relays) = (boards.App, boards.Vm204, boards.Relays);
        using var page = await GuideToReviewAsync(app, vm204, _ => Task.CompletedTask);
        Assert.DoesNotContain("SCHEDULES", await page.TextAsync(), StringComparison.Ordinal);
        var factory = app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            db.Schedules.Add(new Schedule { RelayId = relays[1], Days = ScheduleDays.All, OnTime = new(6, 0), OffTime = new(7, 0), CreatedBy = John });
            await db.SaveChangesAsync(Cancel);
        }

        await page.ClickAsync(Button("Replace the board"));

        var text = await page.TextAsync();
        Assert.Contains("Something changed on Workshop since you started. Check the review again.", text, StringComparison.Ordinal);
        Assert.Contains("1 schedule: Lamp's", text, StringComparison.Ordinal);
        Assert.Empty(Errors(page));
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal("vm201", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
        }

        // Pressed again, the review now shown is the one replaced.
        await page.ClickAsync(Button("Replace the board"));
        Assert.IsType<NavigationException>(Assert.Single(Errors(page)));
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal("vm204", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
            Assert.True(await db.Schedules.AnyAsync(s => s.RelayId == relays[1], Cancel));
        }
    }

    // A board on this computer (here the simulators) is never held, so the address note doesn't show. Held for the new
    // board at its address, "Cancel", or leaving the guide any other way (the page closes when its circuit ends), takes
    // the new board out and lets the old board connect again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_TakeTheNewBoardOut_AndLetTheOldBoardGo_OnCancelOrOnLeaving(bool cancel)
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204) = (boards.App, boards.Vm204);
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var replacements = app.Services.GetRequiredService<BoardReplacements>();
        var page = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        try
        {
            await ChooseAsync(page, "Velleman", "vm204");
            await page.ClickAsync(Button("Next"));
            await page.TypeAsync(PageRenderer.With("id", "host"), "127.0.0.1");
            await page.TypeAsync(PageRenderer.With("id", "port"), vm204.Port.ToString(CultureInfo.InvariantCulture));
            await page.ClickAsync(Button("Next"));
            Assert.Contains("What to keep", await page.TextAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain("is paused, because", await page.TextAsync(), StringComparison.Ordinal);
            var candidate = replacements.CandidateFor(1)!;
            Assert.False(replacements.IsHeld(1));
            Assert.True(registry.Find(1)!.State.IsConnected);

            await HoldAsync(boards);
            Assert.False(registry.Find(1)!.State.IsConnected);

            if (cancel)
            {
                await page.ClickAsync(Button("Cancel"));
                var navigation = Assert.IsType<NavigationException>(Assert.Single(Errors(page)));
                Assert.Equal("http://localhost/board/1", navigation.Location);
            }
            else
            {
                page.Close();
            }

            await Wait.UntilAsync(() => registry.Find(candidate.BoardId) is null && !replacements.IsHeld(1));
            Assert.Null(replacements.CandidateFor(1));
            Assert.False(registry.Find(1)!.IsHeld);
            await Wait.UntilAsync(() => registry.Find(1)!.State.IsConnected);
            await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
            Assert.Equal([1], await db.Boards.Select(b => b.Id).ToListAsync(Cancel));
        }
        finally
        {
            page.Close();
        }
    }

    // Held for the new board at its address, the address step says so; another host typed (a typo put right) lets the
    // old board go at "Next", and it connects again.
    [Fact]
    public async Task Should_LetTheOldBoardGo_WhenAnotherHostIsTyped()
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204) = (boards.App, boards.Vm204);
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var replacements = app.Services.GetRequiredService<BoardReplacements>();
        using var page = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        await ChooseAsync(page, "Velleman", "vm204");
        await page.ClickAsync(Button("Next"));
        await page.TypeAsync(PageRenderer.With("id", "host"), OldHost);
        Assert.DoesNotContain("is paused, because", await page.TextAsync(), StringComparison.Ordinal);

        await HoldAsync(boards, keepAddress: true);

        const string paused = "Workshop is paused, because the new board uses its address";
        await Wait.UntilAsync(async () => (await page.TextAsync()).Contains(paused, StringComparison.Ordinal));

        // Still held until "Next" saves the other host, and the note says so meanwhile.
        await page.TypeAsync(PageRenderer.With("id", "host"), "localhost");
        Assert.Contains(paused, await page.TextAsync(), StringComparison.Ordinal);
        Assert.True(replacements.IsHeld(1));
        await page.TypeAsync(PageRenderer.With("id", "port"), vm204.Port.ToString(CultureInfo.InvariantCulture));
        await page.ClickAsync(Button("Next"));

        Assert.Contains("What to keep", await page.TextAsync(), StringComparison.Ordinal);
        Assert.False(replacements.IsHeld(1));
        Assert.False(registry.Find(1)!.IsHeld);

        // Back at its simulator's address, it answers: its connection runs again.
        registry.Find(1)!.SetEndpoint(new BoardEndpoint("127.0.0.1", boards.Vm201.Port));
        await Wait.UntilAsync(() => registry.Find(1)!.State.IsConnected);
        Assert.Empty(Errors(page));
    }

    // The old board paused for the new board at its address: the review says so and how to turn it off at the board,
    // in a neutral note, with no red warning and no button that lets it go (it would connect to the new device). The
    // replace leaves it paused and sends it nothing.
    [Fact]
    public async Task Should_SayTheOldBoardIsPaused_AndHowToTurnItOff_WithNoButton()
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204, relays) = (boards.App, boards.Vm204, boards.Relays);
        var replacements = app.Services.GetRequiredService<BoardReplacements>();
        await app.Services.GetRequiredService<RelayControl>().TurnOnAsync(relays[3], John, Cancel);
        await Wait.UntilAsync(() => (boards.Vm201.Outputs & 0b100) != 0);
        using var page = await GuideToReviewAsync(app, vm204, _ => Task.CompletedTask);
        Assert.Contains("Workshop's relays are turned off first.", await page.TextAsync(), StringComparison.Ordinal);
        Assert.False(await page.HasAsync(PageRenderer.With("class", "paused")));

        await HoldAsync(boards);

        await Wait.UntilAsync(() => page.HasAsync(PageRenderer.With("class", "paused")));
        var text = await page.TextAsync();
        Assert.Contains("Workshop is paused because the new board has its address. If the old board is still connected, turn it off at the board or cut its power.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("doesn't answer", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Workshop's relays are turned off first.", text, StringComparison.Ordinal);
        Assert.False(await page.HasAsync(PageRenderer.With("class", "warn-box")));
        Assert.False(await page.HasAsync(Button("Turn off Workshop's relays first")));
        Assert.True(replacements.IsHeld(1));

        await page.ClickAsync(Button("Replace the board"));

        Assert.IsType<NavigationException>(Assert.Single(Errors(page)));
        Assert.NotEqual(0, boards.Vm201.Outputs & 0b100);
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Equal("vm204", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
    }

    // "Where each goes" offers a relay only when no other row takes it and the plan allows it: never one the new board
    // controls by itself to a relay of a group that is kept. Asked again at every change: once the group is left out
    // (too few relays left), that relay may take it.
    [Fact]
    public async Task Should_OfferOnlyWhatThePlanAllows_AskedAgainAfterEachChange()
    {
        await using var app = new TestWebApp();
        var group = new RelayGroup { Id = 7, BoardId = 1, Name = "Fan heater", SortOrder = 1 };
        group.AddStep("Fan", 11);
        group.AddStep("Heat", 12);
        var old = new ReplaceOldBoard(
            [Relay(11, 1, "Fan"), Relay(12, 2, "Heat"), Relay(13, 3, "Lamp")],
            [],
            [],
            [group],
            [],
            []);
        var newBoard = new ReplaceNewBoard(3, 0, 0, ChannelMask.Of(3));
        Dictionary<int, int?> relays = new() { [11] = 1, [12] = 2, [13] = null };
        using var page = await PageRenderer.StartAsync<ReplaceWhereStep>(app.Services, John, "John", new Dictionary<string, object?>
        {
            ["BoardName"] = "Workshop",
            ["Old"] = old,
            ["NewBoard"] = newBoard,
            ["Choices"] = ReplaceChoices.All,
            ["Relays"] = relays,
            ["Inputs"] = new Dictionary<int, int?>(),
            ["AnalogInputs"] = new Dictionary<int, int?>(),
        });

        Assert.Equal("Leave out|Relay 1", await OffersAsync(page, 11));
        Assert.Equal("Leave out|Relay 2", await OffersAsync(page, 12));
        Assert.Equal("Leave out|Relay 3", await OffersAsync(page, 13));

        // Heat left out: the group has one relay left and is left out, so Fan may take relay 3 now.
        await page.TypeAsync(PageRenderer.With("id", "relay-12"), "");
        Assert.Null(relays[12]);
        Assert.Equal("Leave out|Relay 1|Relay 2|Relay 3", await OffersAsync(page, 11));

        // Fan on relay 3, then Heat back on relay 1: what each offers follows. Fan keeps showing where it is (the plan then
        // refuses it, and the page doesn't go on), and relay 3 is no longer offered to Lamp.
        await page.TypeAsync(PageRenderer.With("id", "relay-11"), "3");
        await page.TypeAsync(PageRenderer.With("id", "relay-12"), "1");
        Assert.Equal((3, 1), (relays[11], relays[12]));
        Assert.Equal("Leave out|Relay 2|Relay 3", await OffersAsync(page, 11));
        Assert.Equal("Leave out|Relay 1|Relay 2", await OffersAsync(page, 12));
        Assert.Equal("Leave out|Relay 2", await OffersAsync(page, 13));
    }

    // Two guides for the same board: the second one's start took the first one's new board out. "Cancel" on the first
    // leaves the second one's new board and its hold alone, and goes back to the board's page.
    [Fact]
    public async Task Should_CancelOnlyItsOwnNewBoard()
    {
        await using var boards = await SimulatedAsync();
        var app = boards.App;
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var replacements = app.Services.GetRequiredService<BoardReplacements>();
        using var first = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        await ChooseAsync(first, "Velleman", "vm204");
        await first.ClickAsync(Button("Next"));
        var firstBoard = replacements.CandidateFor(1)!;
        var second = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        try
        {
            await ChooseAsync(second, "Velleman", "vm204");
            await second.ClickAsync(Button("Next"));
            var secondBoard = replacements.CandidateFor(1)!;
            Assert.NotEqual(firstBoard.BoardId, secondBoard.BoardId);
            Assert.Null(registry.Find(firstBoard.BoardId));
            await HoldAsync(boards);

            await first.ClickAsync(Button("Cancel"));

            var navigation = Assert.IsType<NavigationException>(Assert.Single(Errors(first)));
            Assert.Equal("http://localhost/board/1", navigation.Location);
            Assert.Same(secondBoard, replacements.CandidateFor(1));
            Assert.Same(secondBoard, registry.Find(secondBoard.BoardId));
            Assert.True(replacements.IsHeld(1));
            Assert.True(registry.Find(1)!.IsHeld);
        }
        finally
        {
            second.Close();
        }

        await Wait.UntilAsync(() => replacements.CandidateFor(1) is null && !replacements.IsHeld(1));
    }

    // Replaced, but the new model can't be started (here its settings are refused for the first board): the page stays on
    // the review with the warning and a link to the board, not "The new board isn't there any more" (the replace took it).
    [Fact]
    public async Task Should_ShowTheWarningAndTheLink_AfterAReplaceWithAWarning()
    {
        await using var boards = await SimulatedAsync(new Dictionary<string, string?> { ["Vm204:Port"] = "0" });
        using var page = await GuideToReviewAsync(boards.App, boards.Vm204, _ => Task.CompletedTask);

        await page.ClickAsync(Button("Replace the board"));

        var text = await page.TextAsync();
        Assert.Contains("Workshop was replaced, but the new board couldn't be started. Restart Contactor to use it.", text, StringComparison.Ordinal);
        Assert.True(await page.HasAsync(attributes => attributes.GetValueOrDefault("href")?.ToString() == "board/1" && PageRenderer.WithText("Open Workshop")(attributes)));
        Assert.DoesNotContain("isn't there any more", text, StringComparison.Ordinal);
        Assert.Contains("Review and replace", text, StringComparison.Ordinal);
        Assert.Empty(Errors(page));
    }

    // A relay the review put somewhere is gone at the press: the review as it is now isn't allowed and would only be
    // refused again, so the page goes back to "Where each goes", made again without it, and the replace then goes through.
    [Fact]
    public async Task Should_GoBackToWhereEachGoes_WhenTheReviewIsNoLongerAllowed()
    {
        await using var boards = await SimulatedAsync();
        var (app, vm204, relays) = (boards.App, boards.Vm204, boards.Relays);
        using var page = await GuideToReviewAsync(app, vm204, _ => Task.CompletedTask);
        var factory = app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            await db.EventLog.Where(e => e.RelayId == relays[4]).ExecuteDeleteAsync(Cancel);
            await db.RelayRuntimes.Where(r => r.RelayId == relays[4]).ExecuteDeleteAsync(Cancel);
            await db.Relays.Where(r => r.Id == relays[4]).ExecuteDeleteAsync(Cancel);
        }

        await page.ClickAsync(Button("Replace the board"));

        var text = await page.TextAsync();
        Assert.Contains("Where each goes", text, StringComparison.Ordinal);
        Assert.Contains("Something changed on Workshop since you started. Check where each goes again.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Check the review again.", text, StringComparison.Ordinal);
        Assert.False(await page.HasAsync(PageRenderer.With("id", $"relay-{relays[4]}")));
        Assert.Empty(Errors(page));
        await page.ClickAsync(Button("Next"));
        Assert.Contains("Review and replace", await page.TextAsync(), StringComparison.Ordinal);
        await page.ClickAsync(Button("Replace the board"));
        Assert.IsType<NavigationException>(Assert.Single(Errors(page)));
        await using (var db = await factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal("vm204", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
        }
    }

    // A group made after the review, on two relays the new board's same channels take, one of which it controls by
    // itself (a Waveshare (B) relay in linkage mode): the plan made again isn't allowed even on "Where each goes", so
    // the page says both what the replace said and to choose again, the replace's own words first.
    [Fact]
    public async Task Should_SayWhatChanged_AndToChooseAgain_WhenWhereEachGoesIsStillNotAllowed()
    {
        await using var boards = await SimulatedAsync();
        await using var waveshare = new WaveshareSimulator(WaveshareModels.Relay8B);
        waveshare.Start();
        await waveshare.SetRelayModeAsync(2, WaveshareApi.ModeLinkage);
        var (app, relays) = (boards.App, boards.Relays);
        using var page = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        await ChooseAsync(page, WaveshareModels.Brand, WaveshareModels.Relay8B.Id);
        await page.ClickAsync(Button("Next"));
        await page.TypeAsync(PageRenderer.With("id", "host"), "localhost");
        await page.TypeAsync(PageRenderer.With("id", "port"), waveshare.Port.ToString(CultureInfo.InvariantCulture));
        await page.ClickAsync(Button("Next"));
        var candidate = app.Services.GetRequiredService<BoardReplacements>().CandidateFor(1)!;
        await Wait.UntilAsync(() => candidate.State.Unavailable.Contains(2));

        // Its own step about the relay it controls by itself: left as it is, so the relay stays unavailable.
        await page.ClickAsync(Button("Not now"));
        Assert.Contains("What to keep", await page.TextAsync(), StringComparison.Ordinal);
        await page.ClickAsync(Button("Next"));
        await page.ClickAsync(Button("Next"));
        Assert.Contains("Review and replace", await page.TextAsync(), StringComparison.Ordinal);
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel))
        {
            var group = new RelayGroup { BoardId = 1, Name = "Heater", SortOrder = 1 };
            group.AddStep("Fan", relays[1], startDelaySec: 1, runOnSec: 0);
            group.AddStep("Heat", relays[2], startDelaySec: 1);
            db.RelayGroups.Add(group);
            await db.SaveChangesAsync(Cancel);
        }

        await page.ClickAsync(Button("Replace the board"));

        var text = await page.TextAsync();
        Assert.Contains("Where each goes", text, StringComparison.Ordinal);
        Assert.Contains("Something changed on Workshop since you started. Some of them can't go where they are. Check the red notes and choose again.", text, StringComparison.Ordinal);
        Assert.Empty(Errors(page));
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel))
        {
            Assert.Equal("vm201", await db.Boards.Where(b => b.Id == 1).Select(b => b.Type).SingleAsync(Cancel));
        }
    }

    // The page closed while step 1's "Next" makes the new board (held up here by the registry, busy switching a board):
    // the new board made after it closed is taken out, so nothing is left behind.
    [Fact]
    public async Task Should_TakeTheNewBoardOut_WhenThePageClosedWhileItWasMade()
    {
        await using var boards = await SimulatedAsync();
        var app = boards.App;
        var registry = app.Services.GetRequiredService<BoardRegistry>();
        var replacements = app.Services.GetRequiredService<BoardReplacements>();
        using var switching = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var holding = Task.Run(() => registry.SwitchModelAsync(1, _ =>
        {
            switching.Set();
            goOn.Wait(Cancel);
            throw new InvalidOperationException("Not switched: it only holds the registry.");
        }, Cancel), Cancel);
        var page = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        try
        {
            await ChooseAsync(page, "Velleman", "vm204");
            await Wait.UntilAsync(() => switching.IsSet);
            var clicking = page.ClickAsync(Button("Next"));
            await Wait.UntilAsync(() => page.HasAsync(attributes => Button("Next")(attributes) && attributes.ContainsKey("disabled") && attributes["disabled"] is true));
            Assert.Null(replacements.CandidateFor(1));

            page.Close();
            goOn.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(() => holding);
            await Record.ExceptionAsync(() => clicking);
        }
        finally
        {
            goOn.Set();
            page.Close();
        }

        await Wait.UntilAsync(() => replacements.CandidateFor(1) is null && registry.All.All(b => !b.IsUnfinished));
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Equal([1], await db.Boards.Select(b => b.Id).ToListAsync(Cancel));
    }

    // Every way the plan refuses a row has a red note on that row, so "Check the red notes" always points at one: a relay
    // the new board doesn't have, a relay another one already takes, and the same for inputs.
    [Fact]
    public async Task Should_DrawARedNote_ForEveryRefusal()
    {
        await using var app = new TestWebApp();
        var old = new ReplaceOldBoard(
            [Relay(11, 1, "Fan"), Relay(12, 2, "Heat"), Relay(13, 3, "Lamp")],
            [new Input { Id = 21, BoardId = 1, Channel = 1, Name = "Door" }, new Input { Id = 22, BoardId = 1, Channel = 2, Name = "Gate" }],
            [],
            [],
            [],
            []);
        var newBoard = new ReplaceNewBoard(2, 1, 0, ChannelMask.None);
        Dictionary<int, int?> relays = new() { [11] = 1, [12] = 1, [13] = 3 };
        Dictionary<int, int?> inputs = new() { [21] = 1, [22] = 1 };
        var plan = BoardReplacePlan.Make(old, newBoard, ReplaceChoices.All, new ReplaceMapping(relays, inputs, new Dictionary<int, int?>()), new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc), TimeZoneInfo.Utc);
        Assert.False(plan.IsAllowed);
        using var page = await PageRenderer.StartAsync<ReplaceWhereStep>(app.Services, John, "John", new Dictionary<string, object?>
        {
            ["BoardName"] = "Workshop",
            ["Old"] = old,
            ["NewBoard"] = newBoard,
            ["Choices"] = ReplaceChoices.All,
            ["Relays"] = relays,
            ["Inputs"] = inputs,
            ["AnalogInputs"] = new Dictionary<int, int?>(),
            ["Plan"] = plan,
        });

        var text = await page.TextAsync();
        Assert.Contains("Another one already goes to Relay 1. Choose another.", text, StringComparison.Ordinal);
        Assert.Contains("Relay 3 isn't on the new board. Choose another.", text, StringComparison.Ordinal);
        Assert.Contains("Another one already goes to Input 1. Choose another.", text, StringComparison.Ordinal);
    }

    // An address that isn't on this computer, so the old board at it can be held: the simulators answer only on
    // 127.0.0.1, and a board there is never held.
    private const string OldHost = "192.0.2.10";

    // The new board at the old board's own address, as the address step's "Next" holds it: the old board moves to
    // OldHost and is held there, then (unless keepAddress) goes back to its simulator's address while held, so it can
    // answer once let go.
    private static async Task HoldAsync(Simulated boards, bool keepAddress = false)
    {
        var old = boards.App.Services.GetRequiredService<BoardRegistry>().Find(1)!;
        old.SetEndpoint(new BoardEndpoint(OldHost, boards.Vm201.Port));
        Assert.True(await boards.App.Services.GetRequiredService<BoardReplacements>().HoldIfOldAddressAsync(1, new BoardEndpoint(OldHost, 80), Cancel));
        if (!keepAddress)
        {
            old.SetEndpoint(new BoardEndpoint("127.0.0.1", boards.Vm201.Port));
        }
    }

    private static Relay Relay(int id, int channel, string name) => new() { Id = id, BoardId = 1, Channel = channel, Name = name, IsActive = true, SortOrder = channel };

    // The options a relay's select offers, by their words.
    private static async Task<string> OffersAsync(PageRenderer page, int relayId)
    {
        string? found = null;
        await page.HasAsync(attributes =>
        {
            if (attributes.GetValueOrDefault("id")?.ToString() != $"relay-{relayId}")
            {
                return false;
            }

            found = attributes[" text"]?.ToString();
            return true;
        });
        var text = Assert.IsType<string>(found);
        return string.Join('|', System.Text.RegularExpressions.Regex.Matches(text, @"Leave out|Relay \d+").Select(m => m.Value));
    }

    // Relay 1 to relay 2 and relay 2 to relay 1, as a person must: one left out first, since a relay another takes isn't offered.
    private static async Task SwapAsync(PageRenderer page, Dictionary<int, int> relays)
    {
        Assert.DoesNotContain("Relay 2", await OffersAsync(page, relays[1]), StringComparison.Ordinal);
        await page.TypeAsync(PageRenderer.With("id", $"relay-{relays[2]}"), "");
        await page.TypeAsync(PageRenderer.With("id", $"relay-{relays[1]}"), "2");
        await page.TypeAsync(PageRenderer.With("id", $"relay-{relays[2]}"), "1");
    }

    // The guide up to its review: the VM204 at its own address, everything kept, and the selects set by `where`.
    private static async Task<PageRenderer> GuideToReviewAsync(TestWebApp app, Vm204Simulator vm204, Func<PageRenderer, Task> where)
    {
        var page = await PageRenderer.StartAsync<BoardReplace>(app.Services, John, "John", new Dictionary<string, object?> { ["Id"] = 1 });
        Assert.Contains("STEP 1 OF 5", await page.TextAsync(), StringComparison.Ordinal);
        await ChooseAsync(page, "Velleman", "vm204");
        await page.ClickAsync(Button("Next"));
        await page.TypeAsync(PageRenderer.With("id", "host"), "localhost");
        await page.TypeAsync(PageRenderer.With("id", "port"), vm204.Port.ToString(CultureInfo.InvariantCulture));
        await page.ClickAsync(Button("Next"));
        Assert.Contains("What to keep", await page.TextAsync(), StringComparison.Ordinal);
        await page.ClickAsync(Button("Next"));
        Assert.Contains("Where each goes", await page.TextAsync(), StringComparison.Ordinal);
        await where(page);
        await page.ClickAsync(Button("Next"));
        Assert.Contains("Review and replace", await page.TextAsync(), StringComparison.Ordinal);
        Assert.Empty(Errors(page));
        return page;
    }

    // The app on a simulated VM201 (board 1, "Workshop"), with a simulated VM204 for the new board. settings adds to the
    // app's settings.
    private static async Task<Simulated> SimulatedAsync(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var vm201 = new Vm201Simulator();
        vm201.Start();
        var vm204 = new Vm204Simulator();
        vm204.Start();
        var all = new Dictionary<string, string?>
        {
            [TestWebApp.SignedInAs] = John,
            ["Vm201:Host"] = "127.0.0.1",
            ["Vm201:Port"] = vm201.Port.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            all[key] = value;
        }

        var app = new TestWebApp("Development", all);
        var board = app.Services.GetRequiredService<BoardRegistry>().Find(1)!;
        await Wait.UntilAsync(() => board.State.IsConnected);
        Dictionary<int, int> relays;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ContactorDbContext>>().CreateDbContextAsync(Cancel))
        {
            relays = await db.Relays.Where(r => r.BoardId == 1).ToDictionaryAsync(r => r.Channel, r => r.Id, Cancel);
            await db.Relays.Where(r => r.Id == relays[1]).ExecuteUpdateAsync(r => r.SetProperty(x => x.Name, "Lamp"), Cancel);
            await db.Relays.Where(r => r.Id == relays[2]).ExecuteUpdateAsync(r => r.SetProperty(x => x.Name, "Pump"), Cancel);
        }

        Assert.Null(await app.Services.GetRequiredService<BoardAddressHandler>().RenameAsync(1, "Workshop", John, Cancel));
        return new Simulated(app, vm201, vm204, relays);
    }

    private static List<Exception> Errors(PageRenderer page)
    {
        return [.. page.Errors.Where(e => !e.ToString().Contains("ElementReference has not been configured correctly", StringComparison.Ordinal))];
    }

    // A button by its words: only buttons have a type.
    private static Func<IReadOnlyDictionary<string, object?>, bool> Button(string text)
    {
        return attributes => attributes.ContainsKey("type") && PageRenderer.WithText(text)(attributes);
    }

    // "Brand", then "Model", as a person picks them.
    private static async Task ChooseAsync(PageRenderer page, string brand, string model)
    {
        await page.ClickAsync(PageRenderer.With("aria-labelledby", "brand-label brand-value"));
        await page.ClickAsync(PageRenderer.With("value", brand));
        await page.ClickAsync(PageRenderer.With("value", model));
    }

    private sealed record Simulated(TestWebApp App, Vm201Simulator Vm201, Vm204Simulator Vm204, Dictionary<int, int> Relays) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            await Vm204.DisposeAsync();
            await Vm201.DisposeAsync();
        }
    }
}
