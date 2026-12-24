using Contactor.Demo;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Demo;

/// <summary>
/// Each visitor's copy: a place kept by the page, started by its frames while there is room, kept while the visitor
/// clicks, and stopped and deleted when idle, too old, ended, or at stop.
/// </summary>
public sealed class VisitorCopiesTests : IAsyncDisposable
{
    private static readonly TimeSpan IdleAndWarning = TimeSpan.FromMinutes(17);

    private readonly DemoFolder _folder = new();
    private readonly FakeStarter _starter = new();
    private readonly FakeCopyDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly VisitorCopies _copies;

    public VisitorCopiesTests()
    {
        _copies = Copies(maxVisitors: 3);
    }

    public async ValueTask DisposeAsync()
    {
        await _copies.DisposeAsync();
        _folder.Dispose();
    }

    [Fact]
    public async Task Should_StartAnAppAndASimulator_OnTheirOwnPorts_PointedAtEachOther()
    {
        var copy = Start(_copies);
        await copy.Started;

        var app = Assert.Single(_starter.RunsOf("app")).Start;
        var simulator = Assert.Single(_starter.RunsOf("simulator")).Start;
        Assert.Equal(_folder.AppPath, app.DllPath);
        Assert.Equal(_folder.SimulatorPath, simulator.DllPath);
        Assert.NotEqual(app.Port, simulator.Port);
        Assert.Equal($"http://127.0.0.1:{app.Port}", app.Environment["ASPNETCORE_URLS"]);
        Assert.Equal($"http://127.0.0.1:{simulator.Port}", simulator.Environment["ASPNETCORE_URLS"]);
        Assert.Same(ProgramProbe.App, app.Probe);
        Assert.Same(ProgramProbe.Simulator, simulator.Probe);

        // The app's VM201 is the visitor's simulated one, and the visitor has at most 20 boards.
        Assert.Equal("127.0.0.1", app.Environment["Vm201__Host"]);
        Assert.Equal(simulator.Environment["Simulator__Boards__0__Port"], app.Environment["Vm201__Port"]);
        Assert.NotEqual(app.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), app.Environment["Vm201__Port"]);
        Assert.Equal("20", simulator.Environment["Simulator__MaxBoards"]);

        // Its database is in the copy's own folder, in the data root, and nothing of the visitor's id is in the path.
        Assert.Equal(_folder.DataRoot, Path.GetDirectoryName(copy.DataFolder));
        Assert.DoesNotContain(copy.VisitorId, copy.DataFolder, StringComparison.Ordinal);
        Assert.Equal([copy.DataFolder], _database.Folders);
        Assert.Contains(copy.DataFolder, app.Environment["ConnectionStrings__Default"], StringComparison.Ordinal);
        Assert.Equal("0", app.Environment["DOTNET_gcServer"]);
        Assert.Equal("UTC", app.Environment["TimeZone"]);
        Assert.Equal(copy.Visitor, app.Visitor);
        Assert.Equal(6, copy.Visitor.Length);
    }

    // Issue #606: each copy's simulator opens boards, and its app connects, only in a block of ports no other copy has,
    // nor any copy's app or simulator.
    [Fact]
    public async Task Should_GiveEachCopy_ABlockOfBoardPorts_OfItsOwn()
    {
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Start(_copies).Started));

        List<Contactor.Boards.PortRange> blocks = [];
        foreach (var app in _starter.RunsOf("app").Select(r => r.Start))
        {
            Assert.True(Contactor.Boards.PortRange.TryParse(app.Environment["Boards__OnlyPorts"], out var block));
            Assert.Equal("127.0.0.1", app.Environment["Boards__OnlyHost"]);

            // The copy's own simulator, found by its block: the copies start at the same time, in any order.
            var simulator = Assert.Single(_starter.RunsOf("simulator"), r => r.Start.Environment["Simulator__Ports"] == block.ToString()).Start;
            Assert.Equal(block.First.ToString(System.Globalization.CultureInfo.InvariantCulture), app.Environment["Vm201__Port"]);
            Assert.Equal(block.First.ToString(System.Globalization.CultureInfo.InvariantCulture), simulator.Environment["Simulator__Boards__0__Port"]);
            Assert.Equal(21, block.Count);
            Assert.InRange(block.First, BoardPortBlocks.First, BoardPortBlocks.Last);
            Assert.InRange(block.Last, BoardPortBlocks.First, BoardPortBlocks.Last);
            blocks.Add(block);
        }

        Assert.Equal(3, blocks.Count);
        Assert.All(blocks, a => Assert.Single(blocks, b => b.Overlaps(a)));
        Assert.DoesNotContain(_starter.Runs, r => blocks.Any(b => b.Contains(r.Start.Port)));
    }

    // Issue #681: each visitor's simulator also runs two Tasmota plugs with one relay, on the two ports after its VM201,
    // for the app to find on the network: the Kitchen plug without a password, the Hallway plug with the demo's own. The
    // app is told of neither: the visitor finds and adds them.
    [Fact]
    public async Task Should_StartTwoTasmotaPlugs_ForTheVisitorToFind()
    {
        await Start(_copies).Started;

        var app = Assert.Single(_starter.RunsOf("app")).Start;
        var simulator = Assert.Single(_starter.RunsOf("simulator")).Start;
        Assert.True(Contactor.Boards.PortRange.TryParse(simulator.Environment["Simulator__Ports"], out var block));
        string Port(int offset) => (block.First + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(
            [("tasmota-1", Port(1), "Kitchen plug", null), ("tasmota-1", Port(2), "Hallway plug", "demo")],
            Enumerable.Range(1, 2).Select(i => (
                simulator.Environment[$"Simulator__Boards__{i}__Type"],
                simulator.Environment[$"Simulator__Boards__{i}__Port"],
                simulator.Environment[$"Simulator__Boards__{i}__Name"],
                simulator.Environment.GetValueOrDefault($"Simulator__Boards__{i}__Password"))));
        Assert.True(block.Contains(block.First + 2));
        Assert.DoesNotContain(simulator.Environment.Keys, k => k.StartsWith("Simulator__Boards__3", StringComparison.Ordinal));
        Assert.DoesNotContain(app.Environment.Values, v => v.Contains("plug", StringComparison.OrdinalIgnoreCase) || v == Port(1) || v == Port(2));
    }

    // With room for one block: a copy that stops gives its board ports back only once its programs have exited, and
    // one whose programs didn't stop cleanly keeps them out of use, so no other copy's boards open where one may listen.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_GiveABlockBack_OnlyOnceTheCopysProgramsHaveExited(bool stopFails)
    {
        var options = _folder.Options(maxVisitors: 3);
        options.MaxBoards = BoardPortBlocks.Room - 1;
        await using var copies = new VisitorCopies(
            Options.Create(options), _starter, new FakePorts(), _database, _time, NullLoggerFactory.Instance);
        var first = Start(copies);
        await first.Started;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var run in _starter.Runs)
        {
            (run.HoldStop, run.StopFails) = (hold, stopFails);
        }

        var ending = copies.EndAsync(first.VisitorId);
        Assert.Equal(VisitKind.Busy, copies.Visit(null).Kind);

        hold.SetResult();
        await ending;
        Assert.Equal(0, copies.Taken);
        Assert.Equal(stopFails ? VisitKind.Busy : VisitKind.Kept, copies.Visit(null).Kind);
        foreach (var run in _starter.Runs)
        {
            run.StopFails = false;
        }
    }

    [Fact]
    public async Task Should_RunTheCopy_AndItsTemplate_InTheVisitorsTimeZone_FromItsStartToItsEnd()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var id = _copies.Visit(null).NewId!;
        var copy = _copies.Use(id, newYork).Copy!;
        await copy.Started;

        // The frames' later requests, also from a browser that moved meanwhile, find the copy as it is.
        Assert.Same(copy, _copies.Use(id, TimeZoneInfo.Utc).Copy);
        Assert.Equal(TemplateResult.Applied, await _copies.ApplyTemplateAsync(id));

        Assert.Equal("America/New_York", copy.TimeZone.Id);
        Assert.All(_starter.RunsOf("app"), r => Assert.Equal("America/New_York", r.Start.Environment["TimeZone"]));
        Assert.Equal(["America/New_York"], _database.TemplateTimeZones);
    }

    [Fact]
    public void Should_StartNothing_WhenOnlyThePageIsRead()
    {
        // A bot or a link preview reads the page many times, and never asks for its frames.
        for (var i = 0; i < 50; i++)
        {
            var visit = _copies.Visit(null);
            Assert.Equal(VisitKind.Kept, visit.Kind);
            Assert.True(VisitorCookie.IsWellFormed(visit.NewId));
        }

        Assert.Empty(_starter.Runs);
        Assert.Equal(0, _copies.Taken);
        Assert.Equal(50, _copies.KeptCount);
        Assert.Empty(_folder.CopyFolders());
    }

    [Fact]
    public async Task Should_StartTheCopy_OnTheFramesFirstRequest_Once()
    {
        var id = _copies.Visit(null).NewId!;

        // Both frames ask at once; they get the one copy.
        var app = _copies.Use(id);
        var simulator = _copies.Use(id);

        Assert.Equal(UseKind.Copy, app.Kind);
        Assert.Same(app.Copy, simulator.Copy);
        Assert.Equal(id, app.Copy!.VisitorId);
        await app.Copy.Started;
        Assert.Equal(2, _starter.Runs.Count);
        Assert.Equal(0, _copies.KeptCount);

        // The page again: the copy, and no new id.
        Assert.Equal(new Visit(VisitKind.Copy, OffersTemplate: true), _copies.Visit(id));
    }

    [Fact]
    public async Task Should_KeepThePlace_WhenThePageReportsAClickBeforeItsFrames()
    {
        var id = _copies.Visit(null).NewId!;
        _time.Advance(VisitorCopies.KeptFor - TimeSpan.FromMinutes(1));

        Assert.True(_copies.Active(id));
        _time.Advance(TimeSpan.FromMinutes(2));
        await _copies.StopExpiredAsync();

        Assert.Equal(UseKind.Copy, _copies.Use(id).Kind);
        Assert.False(_copies.Active("0123456789abcdef0123456789abcdef"));
    }

    [Fact]
    public void Should_KeepTheSameId_ForAPageLoadedAgainBeforeItsFrames()
    {
        var id = _copies.Visit(null).NewId!;

        Assert.Equal(new Visit(VisitKind.Kept, OffersTemplate: true), _copies.Visit(id));
        Assert.Equal(1, _copies.KeptCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void Should_StartNoCopy_ForAnIdTheDemoDidntGive(string? given)
    {
        var visit = _copies.Visit(given);

        Assert.NotEqual(given, visit.NewId);
        Assert.Equal(UseKind.None, _copies.Use("0123456789abcdef0123456789abcdef").Kind);
        Assert.Empty(_starter.Runs);
    }

    [Fact]
    public async Task Should_ForgetKeptIds_AfterAWhile_AndTheOldestFirstWhenThereAreTooMany()
    {
        var first = _copies.Visit(null).NewId!;
        for (var i = 1; i < VisitorCopies.MaxKept; i++)
        {
            _copies.Visit(null);
        }

        Assert.Equal(VisitorCopies.MaxKept, _copies.KeptCount);
        var newest = _copies.Visit(null).NewId!;
        Assert.Equal(VisitorCopies.MaxKept, _copies.KeptCount);
        Assert.Equal(UseKind.None, _copies.Use(first).Kind);

        _time.Advance(VisitorCopies.KeptFor);
        Assert.Equal(0, await _copies.StopExpiredAsync());
        Assert.Equal(0, _copies.KeptCount);
        Assert.Equal(UseKind.None, _copies.Use(newest).Kind);
    }

    [Fact]
    public async Task Should_StartNoMoreCopies_ThanTheLimit()
    {
        var copies = Enumerable.Range(0, 3).Select(_ => Start(_copies)).ToList();
        await Task.WhenAll(copies.Select(c => c.Started));

        Assert.Equal(3, copies.Select(c => c.VisitorId).Distinct().Count());
        Assert.Equal(VisitKind.Busy, _copies.Visit(null).Kind);
        Assert.Equal(6, _starter.Runs.Count);

        // Room again once one is gone.
        _time.Advance(IdleAndWarning);
        Assert.Equal(3, await _copies.StopExpiredAsync());
        Assert.Equal(VisitKind.Kept, _copies.Visit(null).Kind);
    }

    [Fact]
    public async Task Should_NotStartAKeptCopy_WhenTheDemoFilledUpSince()
    {
        var kept = _copies.Visit(null).NewId!;
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Start(_copies).Started));

        Assert.Equal(UseKind.Busy, _copies.Use(kept).Kind);
        Assert.Equal(6, _starter.Runs.Count);
    }

    [Fact]
    public async Task Should_CountCopiesStillStopping_AsTaken()
    {
        var database = new GatedCopyDatabase();
        await using var copies = Copies(maxVisitors: 1, database);
        var copy = Start(copies);
        await database.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        // Its stop waits for its start; its processes would still run.
        var end = copies.EndAsync(copy.VisitorId);
        Assert.Equal(0, copies.Count);
        Assert.Equal(1, copies.Taken);
        Assert.Equal(VisitKind.Busy, copies.Visit(null).Kind);

        database.Release.TrySetResult();
        await end;
        Assert.Equal(0, copies.Taken);
        Assert.Equal(VisitKind.Kept, copies.Visit(null).Kind);
    }

    [Fact]
    public async Task Should_KeepACopy_WhileTheVisitorClicks()
    {
        var copy = Start(_copies);
        await copy.Started;

        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(16));
            Assert.True(_copies.Active(copy.VisitorId));
            Assert.Equal(0, await _copies.StopExpiredAsync());
        }

        Assert.All(_starter.Runs, r => Assert.False(r.HasExited));
    }

    [Fact]
    public async Task Should_StopACopy_After15And2MinutesWithoutAClick_AndDeleteItsData()
    {
        var copy = Start(_copies);
        await copy.Started;
        Assert.Single(_folder.CopyFolders());

        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.True(_copies.Active(copy.VisitorId));
        _time.Advance(IdleAndWarning - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await _copies.StopExpiredAsync());
        Assert.All(_starter.Runs, r => Assert.False(r.HasExited));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await _copies.StopExpiredAsync());

        Assert.All(_starter.Runs, r => Assert.True(r.Stopped));
        Assert.Empty(_folder.CopyFolders());
        Assert.Equal(0, _copies.Count);
        Assert.True(copy.Stopped.IsCompleted);
        Assert.False(_copies.Active(copy.VisitorId));
        Assert.Equal(UseKind.None, _copies.Use(copy.VisitorId).Kind);
    }

    [Fact]
    public async Task Should_CountAPageLoad_AsActivity()
    {
        var copy = Start(_copies);
        await copy.Started;

        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(VisitKind.Copy, _copies.Visit(copy.VisitorId).Kind);
        _time.Advance(TimeSpan.FromMinutes(16));

        Assert.Equal(0, await _copies.StopExpiredAsync());
    }

    [Fact]
    public async Task Should_StopACopy_After2Hours_EvenWhileTheVisitorClicks()
    {
        var copy = Start(_copies);
        await copy.Started;

        for (var minute = 10; minute < 120; minute += 10)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            Assert.True(_copies.Active(copy.VisitorId));
            Assert.Equal(0, await _copies.StopExpiredAsync());
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.True(_copies.Active(copy.VisitorId));
        Assert.Equal(1, await _copies.StopExpiredAsync());
        Assert.Empty(_folder.CopyFolders());
    }

    [Fact]
    public async Task Should_EndOnlyTheVisitorsOwnCopy()
    {
        var mine = Start(_copies);
        var theirs = Start(_copies);
        await Task.WhenAll(mine.Started, theirs.Started);

        await _copies.EndAsync(mine.VisitorId);
        await _copies.EndAsync("0123456789abcdef0123456789abcdef");

        Assert.True(mine.Stopped.IsCompleted);
        Assert.Equal(CopyFailure.None, mine.Failure);
        Assert.False(theirs.Stopped.IsCompleted);
        Assert.Equal(1, _copies.Count);
        Assert.Equal(VisitKind.Copy, _copies.Visit(theirs.VisitorId).Kind);
    }

    [Fact]
    public async Task Should_KeepTheCopy_WhenOneTabsCountDownRunsOut_WhileAnotherTabIsUsed()
    {
        var copy = Start(_copies);
        await copy.Started;

        // Tab A is left alone; tab B, with the same cookie, reports a click a minute before A's count down ends.
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.True(_copies.Active(copy.VisitorId));
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False((await _copies.EndIfIdleAsync(copy.VisitorId)).Ended);
        Assert.False(copy.Stopped.IsCompleted);
        Assert.Equal(1, _copies.Count);
    }

    [Fact]
    public async Task Should_KeepTheCopy_ForAClickJustWithinTheIdleTimeout_ReportedAsLateAsAPageMay()
    {
        var copy = Start(_copies);
        await copy.Started;
        var reportEvery = DemoPages.ReportEvery(_folder.Options());
        Assert.Equal(TimeSpan.FromMinutes(1), reportEvery);

        // Tab B reports a click; its next click, a moment later, waits for the report a minute after the first.
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(_copies.Active(copy.VisitorId));
        _time.Advance(reportEvery);
        Assert.True(_copies.Active(copy.VisitorId));

        // Tab A's count down runs out when B's last click is a moment short of the idle timeout: A hears when that was.
        _time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1), _copies.Quiet(copy.VisitorId));
        Assert.Equal(new CountDown(false, TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1)), await _copies.EndIfIdleAsync(copy.VisitorId));

        // Nothing from any tab for the idle timeout: the count down ends it.
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await _copies.EndIfIdleAsync(copy.VisitorId)).Ended);
        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(0, _copies.Taken);
        Assert.Empty(_folder.CopyFolders());
    }

    [Theory]
    [InlineData("00:15:00", "00:02:00")]
    [InlineData("00:00:10", "00:00:05")]
    [InlineData("00:00:10", "01:00:00")]
    [InlineData("00:01:00", "00:00:05")]
    [InlineData("00:03:00", "00:30:00")]
    [InlineData("23:59:00", "00:00:05")]
    [InlineData("23:00:00", "01:00:00")]
    public async Task Should_EndTheCopy_WhenTheOnlyTabsCountDownRunsOut_HeardOfAsLateAsAPageMay(string idleTimeout, string idleWarning)
    {
        var options = _folder.Options();
        options.IdleTimeout = TimeSpan.Parse(idleTimeout, System.Globalization.CultureInfo.InvariantCulture);
        options.IdleWarning = TimeSpan.Parse(idleWarning, System.Globalization.CultureInfo.InvariantCulture);
        options.MaxLifetime = TimeSpan.FromDays(1);
        Assert.Empty(new DemoOptionsValidation().Validate(null, options).Failures ?? []);
        var reportEvery = DemoPages.ReportEvery(options);

        // What this relies on: the page reports at most half the count down, and half the idle timeout, late, and at
        // most a minute late.
        Assert.True(reportEvery > TimeSpan.Zero);
        Assert.True(reportEvery * 2 <= options.IdleWarning);
        Assert.True(reportEvery * 2 <= options.IdleTimeout);
        Assert.True(reportEvery <= TimeSpan.FromMinutes(1));

        await using var copies = new VisitorCopies(
            Options.Create(options), _starter, new FakePorts(), _database, _time, NullLoggerFactory.Instance);
        var copy = Start(copies);
        await copy.Started;

        // The tab's last click was reported as late as it may be: its count down runs out sooner, by the demo's clock.
        _time.Advance(reportEvery);
        Assert.True(copies.Active(copy.VisitorId));
        _time.Advance(options.IdleTimeout + options.IdleWarning - reportEvery);

        Assert.True((await copies.EndIfIdleAsync(copy.VisitorId)).Ended);
        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(0, copies.Count);
    }

    [Fact]
    public async Task Should_SayHowLongACopyWasQuiet_WithoutKeepingIt()
    {
        var copy = Start(_copies);
        await copy.Started;
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(_copies.Active(copy.VisitorId));
        _time.Advance(TimeSpan.FromMinutes(11));

        // Asking is no use of the copy: it still ends idle and warning after the click.
        Assert.Equal(TimeSpan.FromMinutes(11), _copies.Quiet(copy.VisitorId));
        _time.Advance(TimeSpan.FromMinutes(6) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await _copies.StopExpiredAsync());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await _copies.StopExpiredAsync());
        Assert.Null(_copies.Quiet(copy.VisitorId));
    }

    [Fact]
    public async Task Should_EndTheCopy_OnStartAgain_EvenJustAfterAClick()
    {
        var copy = Start(_copies);
        await copy.Started;
        Assert.True(_copies.Active(copy.VisitorId));

        await _copies.EndAsync(copy.VisitorId);

        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(0, _copies.Taken);
    }

    [Fact]
    public async Task Should_AnswerACountDown_ForAVisitorWithoutACopy()
    {
        // A place kept by a page load within the idle timeout stays kept; one older than that goes.
        var visit = _copies.Visit(null);
        var id = visit.NewId!;
        _time.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(TimeSpan.FromMinutes(14), _copies.Quiet(id));
        Assert.Equal(new CountDown(false, TimeSpan.FromMinutes(14)), await _copies.EndIfIdleAsync(id));
        Assert.Equal(1, _copies.KeptCount);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await _copies.EndIfIdleAsync(id)).Ended);
        Assert.Equal(0, _copies.KeptCount);
        Assert.Equal(UseKind.None, _copies.Use(id).Kind);

        // Nothing at all: nothing is left.
        Assert.True((await _copies.EndIfIdleAsync("0123456789abcdef0123456789abcdef")).Ended);
        Assert.Null(_copies.Quiet(id));
        Assert.Null(_copies.Quiet("0123456789abcdef0123456789abcdef"));
    }

    [Fact]
    public async Task Should_LookForIdleCopies_EveryMinute()
    {
        var copy = Start(_copies);
        await copy.Started;
        using var service = new DemoHostedService(_copies, _time);
        await service.StartAsync(TestContext.Current.CancellationToken);

        for (var minute = 1; minute <= 16; minute++)
        {
            await Wait.UntilAsync(() => _time.Waits(DemoHostedService.SweepEvery));
            _time.Advance(DemoHostedService.SweepEvery);
        }

        await Wait.UntilAsync(() => _time.Waits(DemoHostedService.SweepEvery));
        Assert.Equal(1, _copies.Count);
        _time.Advance(DemoHostedService.SweepEvery);

        await Wait.UntilAsync(() => _copies.Count == 0 && _folder.CopyFolders().Count == 0);
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Should_StopEveryCopy_WhenTheDemoStops_AndStartNoMore()
    {
        var copies = new[] { Start(_copies), Start(_copies) };
        await Task.WhenAll(copies.Select(c => c.Started));
        var kept = _copies.Visit(null).NewId!;
        using var service = new DemoHostedService(_copies, _time);
        await service.StartAsync(TestContext.Current.CancellationToken);

        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, _starter.Runs.Count);
        Assert.All(_starter.Runs, r => Assert.True(r.Stopped));
        Assert.Empty(_folder.CopyFolders());
        Assert.Equal(VisitKind.Busy, _copies.Visit(null).Kind);
        Assert.Equal(UseKind.None, _copies.Use(kept).Kind);
    }

    [Fact]
    public async Task Should_StopACopy_StoppedWhileItsDatabaseIsMade_WithoutStartingIt()
    {
        var database = new GatedCopyDatabase();
        await using var copies = Copies(maxVisitors: 3, database);
        var copy = Start(copies);
        await database.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        var stop = copies.StopAllAsync();
        database.Release.TrySetResult();
        await stop;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy.Started);
        Assert.Equal(CopyFailure.None, copy.Failure);
        Assert.Empty(_starter.Runs);
        Assert.Empty(_folder.CopyFolders());
    }

    [Fact]
    public async Task Should_StopACopy_WhoseProgramIsGivenUp()
    {
        _starter.Listens = false;
        var copy = Start(_copies);
        await copy.Started;

        for (var i = 1; i <= SupervisedProgram.MaxFailedStarts; i++)
        {
            await Wait.UntilAsync(() => _starter.RunsOf("app").Count == i);
            _starter.RunsOf("app")[^1].Exit(1);
        }

        await Wait.UntilAsync(() => _copies.Taken == 0 && _folder.CopyFolders().Count == 0);
        Assert.All(_starter.RunsOf("simulator"), r => Assert.True(r.Stopped));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => copy.App.Listening);

        // A request that waited for it hears that it didn't start, not that it ended, though it is stopped too.
        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(CopyFailure.DidntStart, copy.Failure);
    }

    [Fact]
    public async Task Should_SaySomethingWentWrong_NotThatItDidntStart_WhenAProgramIsGivenUpAfterItGotGoing()
    {
        var copy = Start(_copies);
        await copy.Started;
        await copy.Simulator.Listening;

        // The app ran, and then exited too often.
        for (var run = 1; run <= SupervisedProgram.MaxRestarts + 1; run++)
        {
            await Wait.UntilAsync(() => _starter.RunsOf("app").Count == run);
            await copy.App.Listening;
            _starter.RunsOf("app")[^1].Exit(1);
            var wait = SupervisedProgram.RestartWait(run - 1);
            if (run <= SupervisedProgram.MaxRestarts && wait > TimeSpan.Zero)
            {
                await Wait.UntilAsync(() => _time.Waits(wait));
                _time.Advance(wait);
            }
        }

        await Wait.UntilAsync(() => _copies.Taken == 0 && _folder.CopyFolders().Count == 0);
        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(CopyFailure.WentWrong, copy.Failure);
    }

    [Fact]
    public async Task Should_SaySomethingWentWrong_WhenTheAppDoesntComeBack_AfterTheTemplate()
    {
        var copy = Start(_copies);
        await copy.Started;
        await copy.App.Listening;
        await copy.Simulator.Listening;

        // Started again with the template, the app exits before it listens, each time.
        _starter.Listens = false;
        Assert.Equal(TemplateResult.Applied, await _copies.ApplyTemplateAsync(copy.VisitorId));
        var waiting = copy.App.Listening;
        for (var run = 2; run <= SupervisedProgram.MaxFailedStarts + 1; run++)
        {
            await Wait.UntilAsync(() => _starter.RunsOf("app").Count == run);
            _starter.RunsOf("app")[^1].Exit(1);
        }

        // A request that waited for it finds it given up, not merely not listening.
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.Equal(CopyFailure.WentWrong, copy.Failure);
        await Wait.UntilAsync(() => _copies.Taken == 0 && _folder.CopyFolders().Count == 0);
        Assert.True(copy.Stopped.IsCompleted);
    }

    [Fact]
    public async Task Should_DeleteOnlyCopies_LeftInTheDataRoot()
    {
        var left = Path.Combine(_folder.DataRoot, VisitorCookie.NewId());
        var other = Path.Combine(_folder.DataRoot, "keep-me");
        Directory.CreateDirectory(Path.Combine(left, "keys"));
        Directory.CreateDirectory(other);
        await File.WriteAllTextAsync(Path.Combine(_folder.DataRoot, "note.txt"), "", TestContext.Current.CancellationToken);

        _copies.CleanDataRoot();

        Assert.False(Directory.Exists(left));
        Assert.True(Directory.Exists(other));
        Assert.True(File.Exists(Path.Combine(_folder.DataRoot, "note.txt")));
    }

    [Fact]
    public async Task Should_ApplyTheTemplate_WithTheAppStopped_AndStartItAgain()
    {
        var copy = Start(_copies);
        await copy.Started;
        await copy.App.Listening;
        var first = Assert.Single(_starter.RunsOf("app"));
        var simulator = Assert.Single(_starter.RunsOf("simulator"));
        var appRunning = true;
        _database.WhileApplying = _ =>
        {
            appRunning = !first.HasExited || _starter.RunsOf("app").Count > 1;
            return Task.CompletedTask;
        };

        var result = await _copies.ApplyTemplateAsync(copy.VisitorId);

        Assert.Equal(TemplateResult.Applied, result);
        Assert.False(appRunning);
        Assert.Equal([copy.DataFolder], _database.Templates);
        Assert.True(first.Stopped);
        Assert.Equal(2, _starter.RunsOf("app").Count);
        await copy.App.Listening;

        // The visitor's simulated board, its relays and the boards they added, go on as they are.
        Assert.False(simulator.HasExited);
        Assert.Single(_starter.RunsOf("simulator"));
        Assert.False(_copies.Visit(copy.VisitorId).OffersTemplate);
    }

    [Fact]
    public async Task Should_ApplyTheTemplate_OnlyOnce_AndNotAfterTheSetup()
    {
        var applied = Start(_copies);
        await applied.Started;
        Assert.Equal(TemplateResult.Applied, await _copies.ApplyTemplateAsync(applied.VisitorId));

        // Twice, e.g. from two tabs: the second finds it chosen.
        Assert.Equal(TemplateResult.Refused, await _copies.ApplyTemplateAsync(applied.VisitorId));

        var declined = Start(_copies);
        await declined.Started;
        Assert.True(_copies.Visit(declined.VisitorId).OffersTemplate);
        Assert.True(_copies.DeclineTemplate(declined.VisitorId));
        Assert.False(_copies.Visit(declined.VisitorId).OffersTemplate);
        Assert.Equal(TemplateResult.Refused, await _copies.ApplyTemplateAsync(declined.VisitorId));

        Assert.Equal([applied.DataFolder], _database.Templates);
        Assert.Single(_starter.RunsOf("app"), r => r.Start.Environment["ConnectionStrings__Default"].Contains(declined.DataFolder, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_StartTheAppAgainAsItWas_WhenTheVisitorGotFurtherInTheSetup()
    {
        _database.Applies = false;
        var copy = Start(_copies);
        await copy.Started;

        Assert.Equal(TemplateResult.Refused, await _copies.ApplyTemplateAsync(copy.VisitorId));

        Assert.Equal(2, _starter.RunsOf("app").Count);
        await copy.App.Listening;
        Assert.False(_copies.Visit(copy.VisitorId).OffersTemplate);
    }

    [Fact]
    public async Task Should_ApplyNoTemplate_WithoutTheVisitorsOwnCopy()
    {
        var other = Start(_copies);
        await other.Started;
        var kept = _copies.Visit(null).NewId!;

        Assert.Equal(TemplateResult.None, await _copies.ApplyTemplateAsync(kept));
        Assert.Equal(TemplateResult.None, await _copies.ApplyTemplateAsync("0123456789abcdef0123456789abcdef"));
        Assert.False(_copies.DeclineTemplate(kept));

        await _copies.EndAsync(other.VisitorId);
        Assert.Equal(TemplateResult.None, await _copies.ApplyTemplateAsync(other.VisitorId));

        Assert.Empty(_database.Templates);
        Assert.Single(_starter.RunsOf("app"));
    }

    [Fact]
    public async Task Should_StartNothingAgain_WhenTheCopyEndsWhileTheTemplateIsApplied()
    {
        var copy = Start(_copies);
        await copy.Started;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _database.WhileApplying = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        var applying = _copies.ApplyTemplateAsync(copy.VisitorId);
        await entered.Task;
        await _copies.EndAsync(copy.VisitorId);

        Assert.Equal(TemplateResult.None, await applying);
        Assert.Single(_starter.RunsOf("app"));
        Assert.All(_starter.Runs, r => Assert.True(r.HasExited));
        Assert.Empty(_folder.CopyFolders());
        Assert.Empty(_database.Templates);
    }

    [Fact]
    public async Task Should_ApplyNoTemplate_ToACopyThatDidntStart()
    {
        var database = new GatedCopyDatabase { Fails = true };
        await using var copies = Copies(maxVisitors: 3, database);
        var copy = Start(copies);
        await database.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        var applying = copies.ApplyTemplateAsync(copy.VisitorId);
        database.Release.TrySetResult();

        Assert.Equal(TemplateResult.DidntStart, await applying);
        Assert.True(copy.Stopped.IsCompleted);
        Assert.Equal(CopyFailure.DidntStart, copy.Failure);
        Assert.Empty(_starter.Runs);
    }

    // A visitor as a browser is one: the page, then its frames.
    private static VisitorCopy Start(VisitorCopies copies)
    {
        var visit = copies.Visit(null);
        Assert.Equal(VisitKind.Kept, visit.Kind);
        var use = copies.Use(visit.NewId!);
        Assert.Equal(UseKind.Copy, use.Kind);
        return use.Copy!;
    }

    private VisitorCopies Copies(int maxVisitors, ICopyDatabase? database = null)
    {
        return new VisitorCopies(
            Options.Create(_folder.Options(maxVisitors)),
            _starter,
            new FakePorts(),
            database ?? _database,
            _time,
            NullLoggerFactory.Instance);
    }

    private sealed class GatedCopyDatabase : ICopyDatabase
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ConnectionString(string dataFolder)
        {
            return "Data Source=" + Path.Combine(dataFolder, "contactor.db");
        }

        /// <summary>Whether making the database fails once released.</summary>
        public bool Fails { get; init; }

        public async Task PrepareAsync(string dataFolder, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            if (Fails)
            {
                throw new IOException("disk");
            }

            File.WriteAllText(Path.Combine(dataFolder, "contactor.db"), "");
        }

        public Task<bool> ApplyTemplateAsync(string dataFolder, TimeZoneInfo timeZone, CancellationToken cancellationToken)
        {
            return Task.FromResult(true);
        }
    }
}
