using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using Contactor.Boards;
using Contactor.Boards.Velleman;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Velleman;

/// <summary>
/// The client against the simulator, and against fake web servers for answers the simulator never gives. Its clock is
/// a <see cref="ManualTimeProvider"/>: a poll, a wait or a timeout only comes when the test moves the clock.
/// </summary>
public sealed class Vm208ClientTests
{
    private const string StatusRequest = "GET /status?interface=-1&socket=0";

    // The schedules, read at the first poll of each connection, one relay at a time.
    private static readonly string[] ScheduleReads = ["GET /getalarms?channel=1", "GET /getalarms?channel=2", "GET /getalarms?channel=3", "GET /getalarms?channel=4"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_ReportTheStatus_AskedWithTheParametersInTheFirmwaresOrder()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await simulator.SwitchRelayAsync(2, true);
        await simulator.SetInputAsync(1, true);
        await using var run = ClientRun.Start(simulator.Port);

        // Connected, and the first answer reported: the client waits for the next poll.
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(new Vm208Status(0b0010, true, 0, OwnRules.Empty), run.Client.State.Status);
        Assert.True(run.Client.State.IsOn(2));
        Assert.Equal(run.Time.GetUtcNow(), run.Client.State.LastContactUtc);
        Assert.Equal(StatusRequest, simulator.ReceivedRequests[0]);
        Assert.Contains(run.Changes, s => s.IsConnected && s.Relays == 0b0010);
    }

    // "Run now" of a schedule switches the relay at the board: the app sees it on its next poll.
    [Fact]
    public async Task Should_SeeARelayItsScheduleSwitched_OnTheNextPoll()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        var alarms = Vm208Simulator.FactorySchedule.ToArray();
        alarms[Vm208Alarm.IndexOf(3, turnsOn: true)] = alarms[Vm208Alarm.IndexOf(3, turnsOn: true)] with { Hour = 6, Enabled = true };
        await simulator.SetAlarmsAsync(2, alarms);
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(0, run.Client.State.Relays);

        await simulator.RunRuleAsync("alarm-2-on");
        run.Time.Advance(run.PollInterval);

        await Wait.UntilAsync(() => run.Client.State.Relays == 0b0010);
    }

    // A poll the board answers busy is asked again, 250 ms later, and doesn't count toward losing the board.
    [Fact]
    public async Task Should_AskAgain_WhenAPollIsBusy_AndNotCountIt()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        await simulator.SwitchRelayAsync(3, true);

        // Three polls in a row busy twice each: three failures without the retries, so the board would be lost.
        for (var poll = 0; poll < 3; poll++)
        {
            simulator.BusyNext = 2;
            var answered = simulator.RequestCount;
            run.Time.Advance(run.PollInterval);
            for (var retry = 0; retry < Vm208Api.BusyRetries; retry++)
            {
                await Wait.UntilAsync(() => run.Time.Waits(Vm208Api.BusyWait));
                run.Time.Advance(Vm208Api.BusyWait);
            }

            await Wait.UntilAsync(() => simulator.RequestCount == answered + 3 && run.Time.WaitsOnly(run.PollInterval));
        }

        Assert.True(run.Client.State.IsConnected);
        Assert.Equal(0b0100, run.Client.State.Relays);
        Assert.Equal(6, run.Traces.Count(t => t.Text.StartsWith("Busy: asking again (", StringComparison.Ordinal)));

        // A busy answer that is asked again isn't an error yet.
        Assert.DoesNotContain(run.Traces, t => t.Text == "The VM208 was busy and sent no relays." && t.IsError);
    }

    // A poll that stays busy, also when asked again, fails: three in a row lose the board, as before.
    [Fact]
    public async Task Should_LoseABoardThatStaysBusy()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        simulator.BusyNext = int.MaxValue;

        while (run.Client.State.IsConnected)
        {
            if (run.Time.Waits(Vm208Api.BusyWait))
            {
                run.Time.Advance(Vm208Api.BusyWait);
            }
            else if (run.Time.WaitsOnly(run.PollInterval))
            {
                run.Time.Advance(run.PollInterval);
            }
            else
            {
                await Task.Delay(5, Cancel);
            }
        }

        // The first poll with the schedules, then three polls, each asked three times.
        Assert.Equal(1 + Vm208Api.RelayCount + (3 * (1 + Vm208Api.BusyRetries)), simulator.RequestCount);
    }

    // A command the board answers busy is sent again: it sets a state, so a relay that switched already stays so.
    [Fact]
    public async Task Should_SendACommandAgain_WhenTheBoardIsBusy()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        simulator.BusyNext = 1;

        Assert.Equal(0b0010, await PastBusyWaitsAsync(run, run.Client.TurnOnAsync(0b0010, Cancel)));

        Assert.Equal(0b0010, simulator.Relays);
        Assert.Equal(0b0010, run.Client.State.Relays);
        Assert.Equal(2, simulator.ReceivedRequests.Count(r => r.StartsWith("POST /relay index=2&state=1", StringComparison.Ordinal)));
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_SwitchOneRelayPerRequest_AndTakeTheLastAnswerAsTheState()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(0b0101, await run.Client.TurnOnAsync(0b0101, Cancel));

        // Confirmed by the command's own answers: no time had to pass for a poll.
        Assert.Equal(0b0101, simulator.Relays);
        Assert.Equal(0b0101, run.Client.State.Relays);
        Assert.Contains(run.Changes, s => s.Relays == 0b0101);

        await run.Client.TurnOffAsync(0b0001, Cancel);
        Assert.Equal(0b0100, run.Client.State.Relays);
        Assert.Equal(
            [
                StatusRequest,
                .. ScheduleReads,
                "POST /relay index=1&state=1&interface=-1&socket=0",
                "POST /relay index=3&state=1&interface=-1&socket=0",
                "POST /relay index=1&state=0&interface=-1&socket=0",
            ],
            simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Turn on relay 3" && t.Direction == BoardTraceDirection.Sent && !t.IsRoutine);
        Assert.Equal(0, simulator.UnansweredCount);
    }

    [Fact]
    public async Task Should_RefuseRelaysTheBoardHasNot_AndSendNothingForNone()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(0b1_0000, Cancel));
        await run.Client.TurnOffAsync(0, Cancel);

        Assert.Equal([StatusRequest, .. ScheduleReads], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_SeeChangesMadeAtTheBoard_OnTheNextPoll_AndReportOnlyThose()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);

        // Counted once the first answer was reported, when the client waits for the next poll.
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var reported = run.Changes.Count;

        await run.PollAsync(simulator);
        await run.PollAsync(simulator);
        Assert.Equal(reported, run.Changes.Count);
        Assert.Contains(run.Traces, t => t.Text == "Ask for status" && t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Status: all off · input off" && t.IsRoutine);

        await simulator.SwitchRelayAsync(4, true);
        await simulator.SetInputAsync(1, true);
        await run.PollAsync(simulator);

        Assert.Equal((0b1000, true), (run.Client.State.Relays, run.Client.State.Input));
        Assert.Equal(reported + 1, run.Changes.Count);
        Assert.Contains(run.Traces, t => t.Text == "Status: relay 4 on · input on" && !t.IsRoutine);
    }

    [Fact]
    public async Task Should_LoseTheBoard_AfterThreeUnansweredPolls_AndConnectAgain()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        simulator.RejectConnections = true;
        for (var poll = 1; poll <= BoardPoller<Vm208Status>.DefaultFailuresBeforeLost; poll++)
        {
            Assert.True(run.Client.State.IsConnected);
            var failures = poll;
            await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
            run.Time.Advance(run.PollInterval);
            await Wait.UntilAsync(() => run.Traces.Count(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) == failures);
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal) && t.IsError));
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));

        simulator.RejectConnections = false;
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        run.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b0001, Cancel);
        Assert.Equal(0b0001, simulator.Relays);
    }

    // The fake board itself: a connection the client closes before its request is all there, as one that loses the
    // board does, is neither recorded, answered nor an error.
    [Theory]
    [InlineData("")]
    [InlineData("POST /setrelay HTTP/1.1\r\nHost: board\r\n")]
    [InlineData("POST /setrelay HTTP/1.1\r\nContent-Length: 20\r\n\r\nrelay=1")]
    public async Task Should_TakeARequestTheClientGaveUpOn(string written)
    {
        // Stopped before the test looks, also when the wait fails; not with await using, as it can't stop twice.
        var board = ScriptedBoard.Start();
        try
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, board.Port, TestContext.Current.CancellationToken);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(written), TestContext.Current.CancellationToken);
            }

            await Wait.UntilAsync(() => board.Handled == 1);
        }
        finally
        {
            await board.DisposeAsync();
        }

        Assert.Empty(board.Requests);
    }

    [Fact]
    public async Task Should_CarryOn_WhenTheBoardDropsConnections()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        // Every connection is cut off without an answer (HttpClient tries a request again a few times when that
        // happens), until the poll fails: one failed poll doesn't lose the board.
        board.DropNext = int.MaxValue;
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));
        board.DropNext = 0;
        Assert.True(run.Client.State.IsConnected);

        var answers = run.Traces.Count(t => t.Text.StartsWith("Status: ", StringComparison.Ordinal));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Count(t => t.Text.StartsWith("Status: ", StringComparison.Ordinal)) == answers + 1);
        Assert.True(run.Client.State.IsConnected);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("Connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_ThrowNotConnected_ForACommandWhoseAnswerIsCutOff()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        board.DropNext = int.MaxValue;
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));

        Assert.Equal("The VM208 didn't answer; the command may not have been carried out.", error.Message);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_RefuseCommands_BeforeItConnected()
    {
        using var client = CreateClient(1, new ManualTimeProvider());

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.TurnOnAsync(0b0001, Cancel));
        Assert.Throws<BoardNotConnectedException>(client.Refresh);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"Channels\":[]}")]
    [InlineData("{\"Channels\":[{\"state\":true},{\"state\":false}],\"input\":false}")]
    [InlineData("[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]")]
    public async Task Should_NeverConnect_WhenTheStatusIsBroken(string body)
    {
        await using var server = CannedBoard.Start(Encoding.UTF8.GetBytes(body), contentLength: true);
        await using var run = ClientRun.Start(server.Port);

        // A busy answer is asked again first: the clock moves past those waits.
        while (!run.Traces.Any(t => t.Direction == BoardTraceDirection.Received && t.IsError && t.Text.StartsWith("The VM208", StringComparison.Ordinal)))
        {
            if (run.Time.Waits(Vm208Api.BusyWait))
            {
                run.Time.Advance(Vm208Api.BusyWait);
            }
            else
            {
                await Task.Delay(5, Cancel);
            }
        }

        Assert.False(run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Status);
    }

    [Fact]
    public async Task Should_NeverConnect_WhenTheBoardAnswersAnError()
    {
        await using var server = CannedBoard.Start([], contentLength: true, statusCode: 500);
        await using var run = ClientRun.Start(server.Port);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "The board answered 500" && t.IsError));

        Assert.False(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_StopReading_AHugeAnswer(bool contentLength)
    {
        // A megabyte, with or without saying so up front: the client reads at most 8 KiB of it.
        await using var server = CannedBoard.Start(new byte[1024 * 1024], contentLength);
        await using var run = ClientRun.Start(server.Port);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Answer too long: The VM208's answer is longer than 8192 bytes." && t.IsError));

        Assert.False(run.Client.State.IsConnected);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_CountARequestTheBoardNeverAnswers_AsAFailedPoll()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        board.HangStatus = true;
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Hanging == 1 && run.Time.WaitsOnly(Vm208Client.RequestTimeout));
        run.Time.Advance(Vm208Client.RequestTimeout);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "No answer: The VM208 did not answer within 5 s." && t.IsError));
        Assert.True(run.Client.State.IsConnected);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("Connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_SendACommandAtOnce_WhileAPollWaitsForTheBoard()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.HangStatus = true;
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Hanging == 1);

        await run.Client.TurnOnAsync(0b0010, Cancel);

        Assert.Equal(0b0010, run.Client.State.Relays);
        Assert.Contains(run.Changes, s => s.Relays == 0b0010);
        Assert.Equal(2, board.Requests.Count(r => r.StartsWith(StatusRequest, StringComparison.Ordinal)));
        Assert.True(run.Client.State.IsConnected);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No answer", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200, "{\"Channels\":[]}")]
    [InlineData(500, "")]
    [InlineData(200, "not json")]
    public async Task Should_SendTheWholeMask_WhenOneRelaysAnswerCantBeRead(int code, string body)
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.BadAnswerFor = 0b0010;
        board.BadAnswer = (code, body);

        // Relay 2's answer couldn't be read: it may or may not have switched, so it isn't among those taken. A busy one
        // is asked again first, and stays busy.
        Assert.Equal(0b1101, await PastBusyWaitsAsync(run, run.Client.TurnOnAsync(0b1111, Cancel)));

        // Relays 3 and 4 still went, the last good answer is the state, and a poll comes at once, not in a minute.
        Assert.Equal(0b1111, board.Switched);
        Assert.Equal(0b1111, run.Client.State.Relays);
        Assert.True(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("The VM208 didn't take the command for relay 2: ", StringComparison.Ordinal) && t.IsError);
        await Wait.UntilAsync(() => board.Requests.Count(r => r.StartsWith(StatusRequest, StringComparison.Ordinal)) == 2);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No answer", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0b0001, 0b0001)]
    [InlineData(0b1111, 0b1111)]
    public async Task Should_Throw_AndReadTheBoardOnce_WhenNoRelayIsTaken(int mask, int refused)
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.BadAnswerFor = refused;
        board.BadAnswer = (200, "{\"Channels\":[]}");

        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => PastBusyWaitsAsync(run, run.Client.TurnOnAsync((byte)mask, Cancel)));

        // Nothing counts as switched; one read at once, not in a minute, shows that the board did switch them.
        Assert.Equal("The VM208 didn't take the command: The VM208 was busy and sent no relays.", error.Message);
        Assert.Equal(mask, board.Switched);

        // Each busy relay asked three times.
        Assert.Equal(3 * BitOperations.PopCount((uint)mask), board.Requests.Count(r => r.StartsWith("POST /relay", StringComparison.Ordinal)));
        await Wait.UntilAsync(() => run.Client.State.Relays == mask && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(2, board.Requests.Count(r => r.StartsWith(StatusRequest, StringComparison.Ordinal)));
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_LoseABoardThatIsBusyForEveryRelay_AfterThreeCommands()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        // Every relay and every read answers "busy", also when asked again. That is no refusal: each command counts, as
        // would an answer the app can't read.
        board.BadAnswerFor = 0b0011;
        board.BadAnswer = (200, "{\"Channels\":[]}");
        board.BadStatus = true;

        for (var command = 0; command < 3; command++)
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => PastBusyWaitsAsync(run, run.Client.TurnOnAsync(0b0011, Cancel)));
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal) && t.IsError));
    }

    // Issue #407: the board is removed while a command waits for its answer. The HTTP client is disposed only once that
    // command has ended, so it finishes as sent; a command after it is refused.
    [Fact]
    public async Task Should_FinishTheCommandUnderWay_BeforeTheHttpClientIsDisposed()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        board.HoldCommands = hold.Task;
        var sent = run.Client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => board.Held == 1);

        ValueTask disposing;
        try
        {
            disposing = run.Client.DisposeAsync();
            Assert.False(disposing.IsCompleted);
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOffAsync(0b0001, Cancel).WaitAsync(TimeSpan.FromMinutes(1), Cancel));
        }
        finally
        {
            hold.SetResult();
        }

        Assert.Equal(0b0001, await sent.WaitAsync(TimeSpan.FromMinutes(1), Cancel));
        await disposing.AsTask().WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        Assert.Equal(0b0001, run.Client.State.Relays);
        Assert.DoesNotContain(run.Traces, t => t.IsError);
    }

    // Moves the clock past each wait before a busy answer is asked again, until the command ends.
    private static async Task<T> PastBusyWaitsAsync<T>(ClientRun run, Task<T> command)
    {
        while (!command.IsCompleted)
        {
            if (run.Time.Waits(Vm208Api.BusyWait))
            {
                run.Time.Advance(Vm208Api.BusyWait);
            }
            else
            {
                await Task.Delay(5, Cancel);
            }
        }

        return await command;
    }

    [Fact]
    public async Task Should_LoseABoardThatAnswersBrokenJson_CountingCommandsAsPolls()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.BadAnswerFor = 0b0001;
        board.BadAnswer = (200, "not json");
        board.BadStatus = true;

        // A command no answer of which can be read (1), and the read it brings at once, as broken (2).
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));
        await Wait.UntilAsync(() => board.Requests.Count(r => r.StartsWith(StatusRequest, StringComparison.Ordinal)) == 2
            && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsConnected);

        // The next command is the third failure in a row: the board is lost without waiting for a poll.
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));

        Assert.False(run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal) && t.IsError));
    }

    [Fact]
    public async Task Should_StopTheMask_AndReadTheBoardAtOnce_WhenARelayGetsNoAnswer()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.HangRelay = 2;

        var sent = run.Client.TurnOnAsync(0b1111, Cancel);
        await Wait.UntilAsync(() => board.Hanging == 1 && run.Time.PendingTimers == 2);
        run.Time.Advance(Vm208Client.RequestTimeout);
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => sent);

        // Relays 3 and 4 never went; the read at once shows relay 1, which the board took before.
        Assert.Equal("The VM208 didn't answer; the command may not have been carried out.", error.Message);
        Assert.Equal(0b0011, board.Switched);
        await Wait.UntilAsync(() => run.Client.State.Relays == 0b0001 && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_LoseABoardThatNeverAnswers_AfterThreeRequestsInARow()
    {
        await using var board = ScriptedBoard.Start();
        await using var run = ClientRun.Start(board.Port, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        board.HangAll = true;

        // A command without an answer (1), and the read it brings at once, without an answer too (2).
        var first = run.Client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => board.Hanging == 1 && run.Time.PendingTimers == 2);
        run.Time.Advance(Vm208Client.RequestTimeout);
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => first);
        await Wait.UntilAsync(() => board.Hanging == 2 && run.Time.WaitsOnly(Vm208Client.RequestTimeout));
        run.Time.Advance(Vm208Client.RequestTimeout);
        await Wait.UntilAsync(() => run.Traces.Count(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) == 2 && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsConnected);

        // The next command is the third in a row.
        var third = run.Client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => board.Hanging == 3 && run.Time.PendingTimers == 2);
        run.Time.Advance(Vm208Client.RequestTimeout);
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => third);

        Assert.False(run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The VM208 did not answer within 5 s." && t.IsError));
        Assert.Contains(run.Changes, s => !s.IsConnected);
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));
    }

    // The address changes while a command waits to ask a busy board again: nothing goes to the board at the new address,
    // which the person never chose to switch.
    [Fact]
    public async Task Should_SendNothingToANewAddress_WhileACommandWaitsOnABusyBoard()
    {
        await using var first = new Vm208Simulator();
        await using var second = new Vm208Simulator();
        first.Start();
        second.Start();
        await using var run = ClientRun.Start(first.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        first.BusyNext = 1;

        var command = run.Client.TurnOnAsync(0b0110, Cancel);
        await Wait.UntilAsync(() => run.Time.Waits(Vm208Api.BusyWait));
        run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));
        run.Time.Advance(Vm208Api.BusyWait);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => command);
        Assert.DoesNotContain(second.ReceivedRequests, r => r.StartsWith("POST", StringComparison.Ordinal));
        Assert.Equal(1, first.ReceivedRequests.Count(r => r.StartsWith("POST", StringComparison.Ordinal)));
    }

    // A command cancelled while it waits to ask a busy board again sends nothing more, and doesn't count against the
    // board.
    [Fact]
    public async Task Should_SendNothingMore_WhenACommandIsCancelledWhileTheBoardIsBusy()
    {
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        simulator.BusyNext = 1;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var command = run.Client.TurnOnAsync(0b0010, cancel.Token);
        await Wait.UntilAsync(() => run.Time.Waits(Vm208Api.BusyWait));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
        Assert.Equal(1, simulator.ReceivedRequests.Count(r => r.StartsWith("POST", StringComparison.Ordinal)));
        Assert.True(run.Client.State.IsConnected);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("Connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_MoveToAnotherBoard_WhenTheAddressChanges()
    {
        await using var first = new Vm208Simulator();
        await using var second = new Vm208Simulator();
        first.Start();
        second.Start();
        await second.SwitchRelayAsync(3, true);
        await using var run = ClientRun.Start(first.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));

        await Wait.UntilAsync(() => run.Client.State.IsOn(3));
        Assert.Equal(second.Port, run.Client.Endpoint.Port);
    }

    [Fact]
    public async Task Should_NeverSendALogin()
    {
        // The firmware asks for basic authentication on its own pages only, never on /status or /relay.
        await using var simulator = new Vm208Simulator();
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b1111, Cancel);

        Assert.Equal(0, simulator.AuthorizationCount);
        Assert.Equal(1 + Vm208Api.RelayCount + 4, simulator.RequestCount);
        Assert.All(run.Traces, t => Assert.DoesNotContain("Authorization", $"{t.Text} {t.Bytes}", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Should_StartWithoutAnAddress()
    {
        using var client = CreateClient(80, TimeProvider.System, host: "");

        Assert.False(client.Endpoint.HasHost);
    }

    [Fact]
    public void Should_RefuseSettingsItCantUse()
    {
        Assert.Throws<ArgumentException>(() => CreateClient(80, TimeProvider.System, pollSeconds: 0));
    }

    private static Vm208Client CreateClient(int port, TimeProvider time, int pollSeconds = 2, string host = "127.0.0.1")
    {
        var options = new Vm208Options { Host = host, Port = port, PollSeconds = pollSeconds };
        return new Vm208Client(Options.Create(options), time, NullLogger<Vm208Client>.Instance);
    }

    private sealed class ClientRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _task;
        private readonly List<BoardTraceEntry> _traces = [];
        private readonly List<Vm208State> _changes = [];

        private ClientRun(Vm208Client client, ManualTimeProvider time, TimeSpan pollInterval, CancellationTokenSource cts)
        {
            Client = client;
            Time = time;
            PollInterval = pollInterval;
            _cts = cts;
            client.Traced += (_, entry) =>
            {
                lock (_traces)
                {
                    _traces.Add(entry);
                }
            };
            client.StateChanged += (_, state) =>
            {
                lock (_changes)
                {
                    _changes.Add(state);
                }
            };
            _task = client.RunAsync(cts.Token);
        }

        public Vm208Client Client { get; }

        public ManualTimeProvider Time { get; }

        /// <summary>How long the client waits between polls: the one timer a test waits for while the client is idle.</summary>
        public TimeSpan PollInterval { get; }

        public List<BoardTraceEntry> Traces
        {
            get
            {
                lock (_traces)
                {
                    return [.. _traces];
                }
            }
        }

        public List<Vm208State> Changes
        {
            get
            {
                lock (_changes)
                {
                    return [.. _changes];
                }
            }
        }

        public static ClientRun Start(int port, int pollSeconds = 2)
        {
            var time = new ManualTimeProvider();
            return new ClientRun(CreateClient(port, time, pollSeconds), time, TimeSpan.FromSeconds(pollSeconds), new CancellationTokenSource());
        }

        /// <summary>Moves the clock to the next poll, once the client waits for it, and waits until it was answered.</summary>
        public async Task PollAsync(Vm208Simulator simulator)
        {
            await Wait.UntilAsync(() => Time.WaitsOnly(PollInterval));
            var answered = simulator.RequestCount;
            Time.Advance(PollInterval);
            await Wait.UntilAsync(() => simulator.RequestCount == answered + 1 && Time.WaitsOnly(PollInterval));
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            await _task.WaitAsync(TestContext.Current.CancellationToken);
            _cts.Dispose();
            Client.Dispose();
        }
    }

    /// <summary>A web server that answers every request with the same status code and body.</summary>
    private sealed class CannedBoard : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private CannedBoard(TcpListener listener, byte[] body, bool contentLength, int statusCode)
        {
            _listener = listener;
            _loop = ServeAsync(body, contentLength, statusCode);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static CannedBoard Start(byte[] body, bool contentLength, int statusCode = 200)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CannedBoard(listener, body, contentLength, statusCode);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync(byte[] body, bool contentLength, int statusCode)
        {
            try
            {
                while (true)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = tcp.GetStream();
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer, _stop.Token);
                    var header = $"HTTP/1.1 {statusCode} X\r\n{(contentLength ? $"Content-Length: {body.Length}\r\n" : "")}Connection: close\r\n\r\n";
                    try
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                        await stream.WriteAsync(body, _stop.Token);
                    }
                    catch (IOException)
                    {
                        // The client stopped reading a huge answer, as it should.
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped. A loop that was still answering when the listener stopped finds it "not listening".
            }
        }
    }

    /// <summary>
    /// A VM208 the test drives: it switches relays and answers the status, or never answers while
    /// <see cref="HangStatus"/> or <see cref="HangAll"/> is set, or cuts the next request off.
    /// </summary>
    private sealed class ScriptedBoard : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<string> _requests = [];
        private int _relays;
        private int _hanging;
        private int _held;
        private int _handled;
        private int _switched;
        private int _dropNext;

        private ScriptedBoard(TcpListener listener)
        {
            _listener = listener;
            _loop = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public bool HangStatus { get; set; }

        /// <summary>Never answers anything: the board is gone.</summary>
        public bool HangAll { get; set; }

        /// <summary>Never answers a command for this relay.</summary>
        public int HangRelay { get; set; }

        /// <summary>
        /// Switches these relays (bit 0 = relay 1; it only ever turns them on) but answers each with
        /// <see cref="BadAnswer"/>.
        /// </summary>
        public int BadAnswerFor { get; set; }

        public (int Code, string Body)? BadAnswer { get; set; }

        /// <summary>Answers every status request with <see cref="BadAnswer"/> too.</summary>
        public bool BadStatus { get; set; }

        /// <summary>The relays a command came for, whatever the answer; bit 0 = relay 1.</summary>
        public int Switched => Volatile.Read(ref _switched);

        /// <summary>Closes this many of the next connections as soon as their request came, without an answer.</summary>
        public int DropNext
        {
            get => Volatile.Read(ref _dropNext);
            set => Volatile.Write(ref _dropNext, value);
        }

        /// <summary>Connections done with, answered or not.</summary>
        public int Handled => Volatile.Read(ref _handled);

        /// <summary>Requests left without an answer.</summary>
        public int Hanging => Volatile.Read(ref _hanging);

        /// <summary>When set, a command is switched and answered only once this task ends.</summary>
        public Task? HoldCommands { get; set; }

        /// <summary>Commands that waited for <see cref="HoldCommands"/>.</summary>
        public int Held => Volatile.Read(ref _held);

        public List<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public static ScriptedBoard Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new ScriptedBoard(listener);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync()
        {
            List<Task> requests = [];
            try
            {
                while (true)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    requests.Add(AnswerAsync(tcp));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped. A loop that was still answering when the listener stopped finds it "not listening".
            }

            await Task.WhenAll(requests);
        }

        private async Task AnswerAsync(TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    var stream = tcp.GetStream();
                    // A connection the client closed before its request was all there: it gave up, nothing to answer.
                    if (await ReadRequestAsync(stream) is not { } request)
                    {
                        return;
                    }

                    lock (_requests)
                    {
                        _requests.Add(request);
                    }

                    if (TakeDrop())
                    {
                        return;
                    }

                    // The schedules as the board ships them, all alarms off.
                    if (request.StartsWith("GET /getalarms?", StringComparison.Ordinal) && !HangAll)
                    {
                        var alarms = Encoding.ASCII.GetBytes(Vm208Json.WriteAlarms(Vm208Simulator.FactorySchedule));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {alarms.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
                        await stream.WriteAsync(alarms, _stop.Token);
                        return;
                    }

                    var isStatus = request.StartsWith(StatusRequest, StringComparison.Ordinal);
                    var command = isStatus ? null : Vm208TraceText.ReadRelayForm(request[(request.LastIndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
                    if (command is { } asked)
                    {
                        Interlocked.Or(ref _switched, 1 << (asked.Relay - 1));
                    }

                    if ((isStatus && HangStatus) || HangAll || (command is { } hung && hung.Relay == HangRelay))
                    {
                        Interlocked.Increment(ref _hanging);
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        return;
                    }

                    if (command is not null && HoldCommands is { } hold)
                    {
                        Interlocked.Increment(ref _held);
                        await hold.WaitAsync(_stop.Token);
                    }

                    var badForCommand = command is { } refused && (BadAnswerFor & (1 << (refused.Relay - 1))) != 0;
                    if ((badForCommand || (isStatus && BadStatus)) && BadAnswer is { } bad)
                    {
                        if (command is { } taken)
                        {
                            Interlocked.Or(ref _relays, 1 << (taken.Relay - 1));
                        }

                        var badContent = Encoding.ASCII.GetBytes(bad.Body);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {bad.Code} X\r\nContent-Length: {badContent.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
                        await stream.WriteAsync(badContent, _stop.Token);
                        return;
                    }

                    if (command is { } switched)
                    {
                        var mask = 1 << (switched.Relay - 1);
                        if (switched.TurnOn)
                        {
                            Interlocked.Or(ref _relays, mask);
                        }
                        else
                        {
                            Interlocked.And(ref _relays, ~mask);
                        }
                    }

                    var content = Encoding.ASCII.GetBytes(Vm208Json.WriteStatus(new Vm208Status((byte)Volatile.Read(ref _relays), false, 0)));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
                    await stream.WriteAsync(content, _stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    // The client gave up, or the test ended.
                }
                finally
                {
                    Interlocked.Increment(ref _handled);
                }
            }
        }

        private bool TakeDrop()
        {
            while (Volatile.Read(ref _dropNext) is var left and > 0)
            {
                if (Interlocked.CompareExchange(ref _dropNext, left - 1, left) == left)
                {
                    return true;
                }
            }

            return false;
        }

        // The request line, the headers and the form, read until the form is all there; null when the client closes the
        // connection before.
        private async Task<string?> ReadRequestAsync(NetworkStream stream)
        {
            var text = new StringBuilder();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    return null;
                }

                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                var all = text.ToString();
                var end = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }

                var length = all.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } header
                    ? int.Parse(header["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture)
                    : 0;
                if (all.Length - end - 4 >= length)
                {
                    return all;
                }
            }
        }
    }
}
