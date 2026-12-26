using System.Net;
using System.Net.Sockets;
using Contactor.Boards;
using Contactor.Boards.Waveshare;
using Contactor.Boards.Velleman;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Waveshare;

/// <summary>
/// The client against the simulator, and against a scripted board for answers the simulator never gives. Its clock is a
/// <see cref="ManualTimeProvider"/>: a poll, a wait or a timeout only comes when the test moves the clock.
/// </summary>
public sealed class WaveshareClientTests
{
    private const string ReadEightRelays = "01 01 00 00 00 08 3D CC";
    private const string ReadEightInputs = "01 02 00 00 00 08 79 CC";
    private const string ReadModes = "01 03 10 00 00 08 40 CC";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_ReportTheRelaysAndInputs_OfAModelWithInputs()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await simulator.SwitchRelayAsync(2, true);
        await simulator.SetInputAsync(3, true);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B);

        // Connected, and the first answer reported: the client waits for the next poll.
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(new WaveshareStatus(0b0010, 0b0100, new ushort[8]), run.Client.State.Status);
        Assert.Equal(run.Time.GetUtcNow(), run.Client.State.LastContactUtc);
        Assert.Equal([ReadModes, ReadEightRelays, ReadEightInputs], simulator.ReceivedRequests);
        Assert.Contains(run.Changes, s => s.IsConnected && s.Relays == 0b0010 && s.Inputs == 0b0100);
    }

    [Fact]
    public async Task Should_AskOnlyForTheRelays_OnAModelWithoutInputs()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal([ReadEightRelays], simulator.ReceivedRequests);
        Assert.Equal(0UL, run.Client.State.Inputs);
    }

    [Fact]
    public async Task Should_SwitchAndReadAllThirtyRelays()
    {
        await using var simulator = Started(WaveshareModels.Relay30);
        await simulator.SwitchRelayAsync(30, true);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.True(run.Client.State.IsOn(30));

        await run.Client.TurnOnAsync(1UL << 28, Cancel);

        Assert.Equal((1UL << 28) | (1UL << 29), simulator.Relays);
        Assert.True(run.Client.State.IsOn(29));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(1UL << 30, Cancel));
    }

    [Fact]
    public async Task Should_SwitchOneRelayPerRequest_AndReadTheStateAfter()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await run.Client.TurnOnAsync(0b0101, Cancel);

        // Confirmed by the read in the command itself: no time had to pass for a poll.
        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Changes, s => s.Relays == 0b0101);

        await run.Client.TurnOffAsync(0b0001, Cancel);
        Assert.Equal(0b0100UL, run.Client.State.Relays);
        Assert.Equal(
            [
                ReadEightRelays,
                "01 05 00 00 FF 00 8C 3A",
                "01 05 00 02 FF 00 2D FA",
                ReadEightRelays,
                "01 05 00 00 00 00 CD CA",
                ReadEightRelays,
            ],
            simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Turn on relay 3" && t.Direction == BoardTraceDirection.Sent && !t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on" && t.Direction == BoardTraceDirection.Received);
    }

    [Fact]
    public async Task Should_PulseOneRelayPerRequest_AndTheBoardTurnsThemOffByItself()
    {
        var boardTime = new ManualTimeProvider();
        await using var simulator = new WaveshareSimulator(WaveshareModels.Relay8) { TimeProvider = boardTime };
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(0b0101UL, await run.Client.PulseAsync(0b0101, TimeSpan.FromMilliseconds(500), Cancel));

        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Equal([ReadEightRelays, "01 05 02 00 00 05 0C 71", "01 05 02 02 00 05 AD B1", ReadEightRelays], simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Pulse relay 3 for 0.5 s" && t.Direction == BoardTraceDirection.Sent);
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on for 0.5 s" && t.Direction == BoardTraceDirection.Received);

        // The board's own clock ends it; the app only polls.
        boardTime.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0UL, simulator.Relays);
        await run.PollAsync();
        Assert.Equal(0UL, run.Client.State.Relays);
        Assert.All(simulator.ReceivedRequests.Skip(4), r => Assert.Equal(ReadEightRelays, r));
    }

    [Fact]
    public async Task Should_PulseTheWholeMask_WhenTheBoardRefusesOneRelay()
    {
        var boardTime = new ManualTimeProvider();
        await using var simulator = new WaveshareSimulator(WaveshareModels.Relay8) { TimeProvider = boardTime, FailRelays = 0b0010 };
        simulator.Start();
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(0b0101UL, await run.Client.PulseAsync(0b0111, TimeSpan.FromSeconds(1), Cancel));

        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(ChannelMask.Of([1, 3]), simulator.Pulsing);
        Assert.Contains(run.Traces, t => t.Text == "Refused: it failed (code 4)" && t.IsError);
        Assert.True(run.Client.State.IsConnected);

        simulator.FailRelays = 0b0111;
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.PulseAsync(0b0011, TimeSpan.FromSeconds(1), Cancel));
        Assert.StartsWith("The Waveshare board didn't take the command: ", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0 * TimeSpan.TicksPerMillisecond)]
    [InlineData(-100 * TimeSpan.TicksPerMillisecond)]
    [InlineData(50 * TimeSpan.TicksPerMillisecond)]
    [InlineData(100 * TimeSpan.TicksPerMillisecond + 1)]
    [InlineData(150 * TimeSpan.TicksPerMillisecond)]
    [InlineData(3_276_800 * TimeSpan.TicksPerMillisecond)]
    [InlineData(int.MaxValue * TimeSpan.TicksPerMillisecond)]
    public async Task Should_RefuseAPulseLength_BeforeAnythingIsSent(long ticks)
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.False(WaveshareModels.Pulse.CanDo(TimeSpan.FromTicks(ticks)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.PulseAsync(0b0001, TimeSpan.FromTicks(ticks), Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.PulseAsync(1UL << 8, TimeSpan.FromSeconds(1), Cancel));

        Assert.Equal([ReadEightRelays], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_RefuseRelaysTheBoardHasNot_AndSendNothingForNone()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(1UL << 8, Cancel));
        await run.Client.TurnOffAsync(0, Cancel);

        Assert.Equal([ReadEightRelays], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_SendTheWholeMask_WhenTheBoardRefusesOneRelay()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        simulator.FailRelays = 0b0010;
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // Only the relays it took.
        Assert.Equal(0b0101UL, await run.Client.TurnOnAsync(0b0111, Cancel));

        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Refused: it failed (code 4)" && t.IsError);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("The board didn't take the command for relay 2: ", StringComparison.Ordinal) && t.IsError);
        Assert.True(run.Client.State.IsConnected);

        // OFF, as "All off" sends it: only the relays it took.
        Assert.Equal(0b0101UL, await run.Client.TurnOffAsync(0b0111, Cancel));
        Assert.Equal(0UL, simulator.Relays);
    }

    [Fact]
    public async Task Should_SendTheRestOfTheMask_OnANewConnection_AfterAnUnreadableAnswer()
    {
        // Relay 2's echo has a broken CRC: the connection may be out of step, so relay 3 goes on a new one.
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.WriteSingleCoil when request[3] == 1 => [.. request[..6], 0, 0],
            WaveshareApi.WriteSingleCoil => request,
            _ => WaveshareModbus.WithCrc([1, 1, 1, 0b0101]),
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await run.Client.TurnOnAsync(0b0111, Cancel);

        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Unreadable answer: The answer's CRC is wrong." && t.IsError);
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on");
        Assert.Equal(2, board.Connections);
    }

    [Fact]
    public async Task Should_NeverReportARelayOn_ThatOnlyItsEchoShowed()
    {
        // The board echoes the ON but doesn't switch (as in linkage mode), and the read after it is unreadable.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request =>
        {
            if (request[1] == WaveshareApi.WriteSingleCoil)
            {
                return request;
            }

            return Interlocked.Increment(ref reads) == 2
                ? WaveshareModbusTests.Bytes("01 01 01 01 90 49")
                : WaveshareModbusTests.Bytes("01 01 01 00 51 88");
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        await run.Client.TurnOnAsync(0b0001, Cancel);

        // The read at once, not in a minute, shows the truth: still off.
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 3 && run.Time.WaitsOnly(run.PollInterval));
        Assert.DoesNotContain(run.Changes, s => s.IsOn(1));
        Assert.False(run.Client.State.IsOn(1));
        Assert.True(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text == "Unreadable answer: The answer's CRC is wrong." && t.IsError);
    }

    [Fact]
    public async Task Should_Throw_AndReadTheBoard_WhenNoRelayIsTaken()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        simulator.FailRelays = 0b0011;
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0011, Cancel));

        // A read at once, not in a minute.
        Assert.Equal("The Waveshare board didn't take the command: The board refused it: it failed (code 4).", error.Message);
        await Wait.UntilAsync(() => simulator.ReceivedRequests.Count(r => r == ReadEightRelays) == 2);
        Assert.True(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_KeepABoardThatRefusesEveryRelay_AndLoseOneWhoseAnswersCantBeRead(bool refused)
    {
        // The first read answers; every read after it can't be read and counts. Each relay is refused with an exception
        // answer, or echoed with a broken CRC.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.WriteSingleCoil when refused => WaveshareModbus.WithCrc([1, WaveshareApi.WriteSingleCoil | 0x80, 4]),
            WaveshareApi.WriteSingleCoil => [.. request[..6], 0, 0],
            _ when Interlocked.Increment(ref reads) == 1 => WaveshareModbus.WithCrc([1, 1, 1, 0]),
            _ => [1, 1, 1, 0, 0, 0],
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        for (var command = 0; command < 3; command++)
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0011, Cancel));
        }

        // Refused: each refusal starts the count over, so the failed reads between them never reach 3.
        await Wait.UntilAsync(() => (refused ? Volatile.Read(ref reads) >= 2 : !run.Client.State.IsConnected)
            && run.Time.WaitsOnly(refused ? run.PollInterval : TimeSpan.FromSeconds(1)));
        Assert.Equal(refused, run.Client.State.IsConnected);
        Assert.Equal(!refused, run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Should_LoseTheBoard_WhenOneRelayIsRefusedAndAnothersAnswerCantBeRead()
    {
        // Relay 1 is refused, relay 2's echo has a broken CRC, and relay 3 is refused again: the last answer is a
        // refusal, but one answer couldn't be read, so each command counts. Reads as in the test above.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.WriteSingleCoil when request[3] == 1 => [.. request[..6], 0, 0],
            WaveshareApi.WriteSingleCoil => WaveshareModbus.WithCrc([1, WaveshareApi.WriteSingleCoil | 0x80, 4]),
            _ when Interlocked.Increment(ref reads) == 1 => WaveshareModbus.WithCrc([1, 1, 1, 0]),
            _ => [1, 1, 1, 0, 0, 0],
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        for (var command = 0; command < 3; command++)
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0111, Cancel));
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Should_SeeChangesMadeAtTheBoard_OnTheNextPoll_AndReportOnlyThose()
    {
        await using var simulator = Started(WaveshareModels.Relay8C);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8C);

        // Counted once the first answer was reported, when the client waits for the next poll.
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var reported = run.Changes.Count;

        await run.PollAsync();
        await run.PollAsync();
        Assert.Equal(reported, run.Changes.Count);
        Assert.Contains(run.Traces, t => t.Text == "Ask for the relays" && t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Relays: all off" && t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Inputs: all off" && t.IsRoutine);

        await simulator.SwitchRelayAsync(4, true);
        await simulator.SetInputAsync(8, true);
        await run.PollAsync();

        Assert.Equal((0b1000UL, 0b1000_0000UL), (run.Client.State.Relays, run.Client.State.Inputs));
        Assert.Equal(reported + 1, run.Changes.Count);
        Assert.Contains(run.Traces, t => t.Text == "Relays: 4 on" && !t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Inputs: 8 on" && !t.IsRoutine);
    }

    [Fact]
    public async Task Should_CarryOn_OnANewConnection_WhenTheBoardDropsIt()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        await Wait.UntilAsync(() => simulator.ConnectionCount == 1);

        simulator.DropConnections();
        await Wait.UntilAsync(() => simulator.ConnectionCount == 0);
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsConnected);

        await simulator.SwitchRelayAsync(1, true);
        await run.PollAsync();

        Assert.True(run.Client.State.IsOn(1));
        Assert.Equal(1, simulator.ConnectionCount);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("Connection lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_LoseTheBoard_AfterThreeUnansweredPolls_AndConnectAgain()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        simulator.NoAnswer = true;
        for (var poll = 1; poll <= BoardPoller<WaveshareStatus>.DefaultFailuresBeforeLost; poll++)
        {
            Assert.True(run.Client.State.IsConnected);
            var failures = poll;
            await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval) && simulator.UnansweredCount == failures - 1);
            run.Time.Advance(run.PollInterval);
            await Wait.UntilAsync(() => simulator.UnansweredCount == failures && run.Time.WaitsOnly(WaveshareClient.RequestTimeout));
            run.Time.Advance(WaveshareClient.RequestTimeout);
            await Wait.UntilAsync(() => run.Traces.Count(t => t.Text == "No answer: The Waveshare board did not answer within 5 s.") == failures);
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The Waveshare board did not answer within 5 s." && t.IsError));
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));

        simulator.NoAnswer = false;
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        run.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b0001, Cancel);
        Assert.Equal(0b0001UL, simulator.Relays);
    }

    // The board confirmed relay 1, then gave no answer for relay 2: relay 1 is returned (issue #696), relay 3 is never
    // sent, and the board is read at once.
    [Fact]
    public async Task Should_ReturnTheRelaysTaken_AndSendNoMore_WhenTheBoardStopsAnsweringPartway()
    {
        var written = new System.Collections.Concurrent.ConcurrentQueue<byte>();
        await using var board = ScriptedBoard.Start(request =>
        {
            if (request[1] != WaveshareApi.WriteSingleCoil)
            {
                return request[1] == WaveshareApi.ReadCoils && !written.IsEmpty ? WaveshareModbus.WithCrc([1, WaveshareApi.ReadCoils, 1, 1]) : AllOff(request);
            }

            written.Enqueue(request[3]);
            return request[3] == 0 ? request : []; // No answer.
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var sent = run.Client.TurnOnAsync(0b0111, Cancel);
        await Wait.UntilAsync(() => written.Count == 2 && run.Time.PendingTimers == 2);
        run.Time.Advance(WaveshareClient.RequestTimeout);

        Assert.Equal(0b0001UL, await sent);
        await Wait.UntilAsync(() => run.Client.State.IsOn(1) && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal<byte>([0, 1], written);
        Assert.True(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("Stopped at relay 2, nothing more sent: ", StringComparison.Ordinal) && t.IsError);
    }

    [Fact]
    public async Task Should_ThrowNotConnected_ForACommandThatGetsNoAnswer()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        simulator.NoAnswer = true;

        var sent = run.Client.TurnOnAsync(0b0011, Cancel);
        await Wait.UntilAsync(() => simulator.UnansweredCount == 1 && run.Time.PendingTimers == 2);
        run.Time.Advance(WaveshareClient.RequestTimeout);
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => sent);

        // Relay 2 never went: no answer stops the rest.
        Assert.Equal("The Waveshare board didn't answer; the command may not have been carried out.", error.Message);
        Assert.DoesNotContain(simulator.ReceivedRequests, r => r == "01 05 00 01 FF 00 DD FA");
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_SendEveryOff_OnANewConnection_WhenTheBoardClosedTheOldOne()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        await simulator.SwitchRelayAsync(1, true);
        await simulator.SwitchRelayAsync(2, true);
        await simulator.SwitchRelayAsync(3, true);

        // The board closes the connection, e.g. as idle; "All off" comes before the next poll.
        simulator.DropConnections();
        await Wait.UntilAsync(() => simulator.ConnectionCount == 0);
        Assert.Equal(0b0111UL, await run.Client.TurnOffAsync(0b0111, Cancel).WaitAsync(TimeSpan.FromMinutes(1), Cancel));

        Assert.Equal(0UL, simulator.Relays);
        Assert.Equal(0UL, run.Client.State.Relays);
        Assert.True(run.Client.State.IsConnected);
        Assert.Equal(1, simulator.ConnectionCount);
    }

    [Fact]
    public async Task Should_SwitchARelay_RightAfterTheBoardClosedAnIdleConnection()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        simulator.DropConnections();
        await Wait.UntilAsync(() => simulator.ConnectionCount == 0);
        Assert.Equal(0b0001UL, await run.Client.TurnOnAsync(0b0001, Cancel).WaitAsync(TimeSpan.FromMinutes(1), Cancel));

        Assert.Equal(0b0001UL, simulator.Relays);
        Assert.True(run.Client.State.IsOn(1));
        Assert.Equal(1, simulator.ReceivedRequests.Count(r => r == "01 05 00 00 FF 00 8C 3A"));
        Assert.Contains(run.Traces, t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_NotAskAgain_WhenPartOfTheAnswerCameBeforeTheBoardClosedTheConnection()
    {
        // The second poll's answer stops after two bytes, and the board closes the connection: what came may be the
        // start of an answer, so the poll counts as failed and isn't sent once more.
        var reads = 0;
        await using var board = ScriptedBoard.Start(
            request => Interlocked.Increment(ref reads) == 2 ? [1, 1] : WaveshareModbus.WithCrc([1, 1, 1, 0]),
            closeAfter: _ => Volatile.Read(ref reads) == 2);
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(2, board.Requests);
        Assert.Equal(1, board.Connections);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_AskAgainOnANewConnection_WhenTooManyBytesNobodyAskedForWait()
    {
        // The second poll's answer comes with more bytes after it than the client skips: the third poll closes that
        // connection and goes on a new one at once, so no poll fails.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request =>
            Interlocked.Increment(ref reads) == 2 ? [.. WaveshareModbus.WithCrc([1, 1, 1, 0]), .. new byte[5000]] : WaveshareModbus.WithCrc([1, 1, 1, 0]));
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 2 && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));

        Assert.Contains(run.Traces, t => t.Text == "No answer: The board sent 5000 bytes nobody asked for." && t.IsError);
        Assert.Equal(3, board.Requests);
        Assert.Equal(2, board.Connections);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_ReturnWhatWasTaken_AndPollAtOnce_WhenTheReadAfterTheSwitchesGetsNoAnswer()
    {
        // The switch is answered; the read after it gets no answer.
        // The poll at once waits until the test has looked at the state the command left.
        var reads = 0;
        using var hold = new ManualResetEventSlim();
        T Held<T>(T answer)
        {
            if (Volatile.Read(ref reads) == 3)
            {
                hold.Wait(Cancel);
            }

            return answer;
        }

        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.WriteSingleCoil => request,
            _ when Interlocked.Increment(ref reads) == 2 => [],
            _ => Held(WaveshareModbus.WithCrc([1, 1, 1, 1])),
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var contact = run.Client.State.LastContactUtc;

        var sent = run.Client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 2 && run.Time.PendingTimers == 2);
        run.Time.Advance(WaveshareClient.RequestTimeout);

        Assert.Equal(0b0001UL, await sent.WaitAsync(TimeSpan.FromMinutes(1), Cancel));

        // Issue #379: the read after the switches failed, so the command wasn't contact with the board.
        try
        {
            await Wait.UntilAsync(() => Volatile.Read(ref reads) == 3);
            Assert.Equal(contact, run.Client.State.LastContactUtc);
        }
        finally
        {
            hold.Set();
        }

        // The read at once, not in a minute, on a new connection.
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 3 && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsOn(1));
        Assert.True(run.Client.State.IsConnected);
        Assert.Equal(2, board.Connections);
    }

    [Fact]
    public async Task Should_OpenNoConnection_AfterItIsDisposed_WhileACommandWaits()
    {
        // The switch gets no answer; the client is disposed meanwhile, before its run has ended (LiveBoard doesn't wait
        // for it), which closes the connection under the command.
        await using var board = ScriptedBoard.Start(request => request[1] == WaveshareApi.WriteSingleCoil ? [] : WaveshareModbus.WithCrc([1, 1, 1, 0]));
        var time = new ManualTimeProvider();
        using var cts = new CancellationTokenSource();
        var client = CreateClient(board.Port, time, WaveshareModels.Relay8, pollSeconds: 60);
        var running = client.RunAsync(cts.Token);
        await Wait.UntilAsync(() => client.State.IsConnected && time.WaitsOnly(TimeSpan.FromSeconds(60)));

        var sent = client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => board.Requests == 2 && time.PendingTimers == 2);
        client.Dispose();

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => sent.WaitAsync(TimeSpan.FromMinutes(1), Cancel));
        await cts.CancelAsync();
        await StoppedAsync(running);
        Assert.Equal(1, board.Connections);
        Assert.Equal(2, board.Requests);
    }

    [Fact]
    public async Task Should_RefuseCommands_BeforeItConnected()
    {
        using var client = CreateClient(1, new ManualTimeProvider(), WaveshareModels.Relay8);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.TurnOnAsync(0b0001, Cancel));
        Assert.Throws<BoardNotConnectedException>(client.Refresh);
    }

    [Theory]
    [InlineData("01 01 01 00 51 89", "Unreadable answer: The answer's CRC is wrong.")]
    [InlineData("02 01 01 00 51 88", "Unreadable answer: The answer came from unit 2, not 1.")]
    [InlineData("01 01 08 00 00 00 00 00 00 00 00 00 00", "Unreadable answer: The answer has 8 bytes of data, not 1.")]
    [InlineData("01 81 02 C1 91", "Refused: no such address (code 2)")]
    public async Task Should_NeverConnect_WhenThePollsAnswerIsntOne(string answer, string trace)
    {
        await using var board = ScriptedBoard.Start(_ => WaveshareModbusTests.Bytes(answer));
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == trace && t.IsError && t.Direction == BoardTraceDirection.Received));

        Assert.False(run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Status);
    }

    [Fact]
    public async Task Should_SkipBytesNobodyAskedFor_BeforeTheNextRequest()
    {
        await using var board = ScriptedBoard.Start(_ => WaveshareModbusTests.Bytes("01 01 01 01 90 48 AA BB"));
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Skipped 2 bytes nobody asked for" && t.Bytes == "AA BB"));
        await Wait.UntilAsync(() => board.Requests == 2 && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsOn(1));
    }

    // The address moves, and the old board drops the connection, just as a command goes out: the new board gets none of
    // it, neither the request sent once more nor the next relay's (issue #697).
    [Fact]
    public async Task Should_SendNothingToTheNewBoard_WhenTheAddressMovesDuringACommand()
    {
        await using var first = Started(WaveshareModels.Relay8);
        await using var second = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(first.Port, WaveshareModels.Relay8, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var moved = 0;
        run.Client.Traced += (_, entry) =>
        {
            if (entry.Direction == BoardTraceDirection.Sent && entry.Text.Contains("relay 1", StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref moved, 1) == 0)
            {
                run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));
                _ = first.CutPowerAsync();
            }
        };

        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0011, Cancel));

        Assert.EndsWith("address changed, or it was lost: nothing more was sent.", error.Message, StringComparison.Ordinal);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.True(second.State.Relays.IsEmpty);
    }

    // The address moves once the board confirmed relay 1's mode: relay 1 is returned, and no board gets relay 2's write.
    [Fact]
    public async Task Should_ReturnTheRelaysSetBack_AndSendNothingToTheNewBoard_WhenTheAddressMovesPartway()
    {
        await using var first = Started(WaveshareModels.Relay8B);
        await using var second = Started(WaveshareModels.Relay8B);
        foreach (var board in new[] { first, second })
        {
            await board.SetRelayModeAsync(1, WaveshareApi.ModeLinkage);
            await board.SetRelayModeAsync(2, WaveshareApi.ModeLinkage);
        }

        await using var run = ClientRun.Start(first.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        run.Client.Traced += (_, entry) =>
        {
            if (entry.Text == "Relay 1 set to normal mode")
            {
                run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));
            }
        };

        Assert.Equal(0b0001UL, await run.Client.TurnOffModesAsync(0b0011, Cancel));

        Assert.Equal(new ushort[] { 0, 1, 0, 0, 0, 0, 0, 0 }, first.RelayModes);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(new ushort[] { 1, 1, 0, 0, 0, 0, 0, 0 }, second.RelayModes);
    }

    [Fact]
    public async Task Should_MoveToAnotherBoard_WhenTheAddressChanges()
    {
        await using var first = Started(WaveshareModels.Relay8);
        await using var second = Started(WaveshareModels.Relay8);
        await second.SwitchRelayAsync(3, true);
        await using var run = ClientRun.Start(first.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));

        await Wait.UntilAsync(() => run.Client.State.IsOn(3));
        Assert.Equal(second.Port, run.Client.Endpoint.Port);
        await Wait.UntilAsync(() => first.ConnectionCount == 0);
    }

    [Theory]
    [InlineData("waveshare-8b")]
    [InlineData("waveshare-8c")]
    public async Task Should_ReadTheModesWhenConnecting_AndNeverWriteThem(string id)
    {
        var model = WaveshareModels.All.Single(m => m.Id == id);
        await using var simulator = Started(model);
        await simulator.SetRelayModeAsync(3, WaveshareApi.ModeLinkage);
        await simulator.SetRelayModeAsync(5, WaveshareApi.ModeToggle);
        await using var run = ClientRun.Start(simulator.Port, model);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(new ushort[] { 0, 0, 1, 0, 2, 0, 0, 0 }, run.Client.State.Modes);
        Assert.Equal(ReadModes, simulator.ReceivedRequests[0]);
        Assert.Contains(run.Traces, t => t.Text == "Relay modes: 3 linkage, 5 toggle");

        // Again on a new connection, with the next reading after it: read, never written.
        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval) && simulator.ConnectionCount == 1);
        simulator.DropConnections();
        await Wait.UntilAsync(() => simulator.ConnectionCount == 0);
        await run.PollAsync();
        await run.PollAsync();
        Assert.Equal(2, simulator.ReceivedRequests.Count(r => r == ReadModes));
        Assert.True(run.Client.State.IsConnected);

        Assert.Equal(new ushort[] { 0, 0, 1, 0, 2, 0, 0, 0 }, simulator.RelayModes);
        Assert.DoesNotContain(simulator.ReceivedRequests, IsModeWrite);

        // The input still switches the relay in linkage mode: the app left it as it was.
        await simulator.SetInputAsync(3, true);
        Assert.Equal(0b0100UL, simulator.Relays);
    }

    [Fact]
    public async Task Should_ReadTheModesAgain_OnlyAfterAMinute()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(1, simulator.ReceivedRequests.Count(r => r == ReadModes));

        // 30 s: a poll of the relays and inputs only.
        await run.PollAsync();
        Assert.Equal(1, simulator.ReceivedRequests.Count(r => r == ReadModes));

        // 60 s: the modes too.
        await run.PollAsync();
        Assert.Equal(2, simulator.ReceivedRequests.Count(r => r == ReadModes));
        Assert.Equal(WaveshareClient.ModesInterval, TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Should_RaiseOwnRulesChanged_NotStateChanged_WhenOnlyTheModesChange()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B, pollSeconds: 30);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var changes = run.Changes.Count;

        await simulator.SetRelayModeAsync(2, WaveshareApi.ModeEdge);
        await run.PollAsync();
        await run.PollAsync();

        var change = Assert.Single(run.OwnRulesChanges);
        Assert.Equal(new ushort[] { 0, 3, 0, 0, 0, 0, 0, 0 }, change.Modes);
        Assert.True(change.IsConnected);
        Assert.Equal(changes, run.Changes.Count);
        Assert.Equal(new ushort[] { 0, 3, 0, 0, 0, 0, 0, 0 }, run.Client.State.Modes);
    }

    [Fact]
    public async Task Should_SetOnlyTheRelayAsked_BackToNormal_WithOneSingleRegisterWrite()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await simulator.SetRelayModeAsync(2, WaveshareApi.ModeLinkage);
        await simulator.SetRelayModeAsync(3, WaveshareApi.ModeToggle);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var before = simulator.ReceivedRequests.Count;

        var taken = await run.Client.TurnOffModesAsync(0b0010, Cancel);

        Assert.Equal(0b0010UL, taken);
        var sent = simulator.ReceivedRequests.Skip(before).ToList();
        Assert.Equal(WaveshareModbus.Hex(WaveshareModbus.WriteSingleRegister(1, 0x1001, 0).Frame), sent[0]);
        Assert.Equal("01 06 10 01 00 00 DC CA", sent[0]);
        Assert.Single(sent, IsModeWrite);
        Assert.Equal(new ushort[] { 0, 0, 2, 0, 0, 0, 0, 0 }, simulator.RelayModes);

        // Read back in the same command: the state shows it at once.
        Assert.Contains(ReadModes, sent);
        Assert.Equal(new ushort[] { 0, 0, 2, 0, 0, 0, 0, 0 }, run.Client.State.Modes);
        Assert.Contains(run.Traces, t => t.Text == "Relay 2 set to normal mode");
    }

    [Fact]
    public async Task Should_KeepGoing_AndNotCountARefusedWrite_AsTaken()
    {
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.ReadHoldingRegisters => WaveshareModbus.WithCrc([1, 3, 16, 0, 1, 0, 1, 0, 1, .. new byte[10]]),
            WaveshareApi.WriteSingleRegister when request[3] == 0x00 => WaveshareModbus.WithCrc([1, 0x86, 4]),
            WaveshareApi.WriteSingleRegister => WaveshareModbus.WithCrc(request.AsSpan(0, 6)),
            _ => AllOff(request),
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        // Relay 1's write is refused; relays 2 and 3 still go.
        Assert.Equal(0b0110UL, await run.Client.TurnOffModesAsync(0b0111, Cancel));
        Assert.Contains(run.Traces, t => t.Text.StartsWith("The board didn't take the command for relay 1: ", StringComparison.Ordinal) && t.IsError);
    }

    // The board confirmed relay 1's write, then gave no answer for relay 2's: relay 1 is returned (issue #644), and
    // relay 3's is never sent.
    [Fact]
    public async Task Should_ReturnTheRelaysSetBack_AndSendNoMore_WhenTheBoardStopsAnsweringPartway()
    {
        byte[] modes = [0, 1, 0, 1, 0, 1, .. new byte[10]];
        var written = new System.Collections.Concurrent.ConcurrentQueue<byte>();
        await using var board = ScriptedBoard.Start(request =>
        {
            switch (request[1])
            {
                case WaveshareApi.ReadHoldingRegisters:
                    return WaveshareModbus.WithCrc([1, 3, 16, .. modes]);
                case WaveshareApi.WriteSingleRegister:
                    written.Enqueue(request[3]);
                    if (request[3] == 1)
                    {
                        return []; // No answer.
                    }

                    modes[(2 * request[3]) + 1] = 0;
                    return WaveshareModbus.WithCrc(request.AsSpan(0, 6));
                default:
                    return AllOff(request);
            }
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var turnOff = run.Client.TurnOffModesAsync(0b0111, Cancel);
        await Wait.UntilAsync(() => written.Count == 2 && run.Time.PendingTimers == 2);
        run.Time.Advance(WaveshareClient.RequestTimeout);

        Assert.Equal(0b0001UL, await turnOff);
        Assert.Equal<byte>([0, 1], written);

        // The poller reads the board at once, the modes included.
        await Wait.UntilAsync(() => run.Client.State.Modes?[0] == 0);
        Assert.Equal(new ushort[] { 0, 1, 1, 0, 0, 0, 0, 0 }, run.Client.State.Modes);
    }

    [Fact]
    public async Task Should_Throw_WhenTheBoardTakesNoModeWrite()
    {
        await using var simulator = Started(WaveshareModels.Relay8C);
        await simulator.SetRelayModeAsync(4, WaveshareApi.ModeToggle);
        simulator.RefuseModeWrites = true;
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8C, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOffModesAsync(0b1000, Cancel));

        Assert.Equal(WaveshareApi.ModeToggle, simulator.RelayModes[3]);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_RefuseToTurnOffModes_ItCantWrite_BeforeAnythingIsSent()
    {
        await using var simulator = Started(WaveshareModels.Relay8);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        var before = simulator.ReceivedRequests.Count;

        await Assert.ThrowsAsync<NotSupportedException>(() => run.Client.TurnOffModesAsync(0b0001, Cancel));
        Assert.Equal(before, simulator.ReceivedRequests.Count);
    }

    [Theory]
    [InlineData("waveshare-8")]
    [InlineData("waveshare-16")]
    [InlineData("waveshare-30")]
    public async Task Should_NeverAskForModes_OnAModelWithoutInputs(string id)
    {
        var model = WaveshareModels.All.Single(m => m.Id == id);
        await using var simulator = Started(model);
        await using var run = ClientRun.Start(simulator.Port, model);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.All(simulator.ReceivedRequests, r => Assert.StartsWith("01 01", r, StringComparison.Ordinal));
        Assert.Null(run.Client.State.Modes);
    }

    // The modes are read before the board's first connected state, so unknown modes while it answers mean they couldn't
    // be read, which the screens say (issue #551); a refused read is in Should_GiveNoModes_WhenTheirReadFails.
    [Fact]
    public async Task Should_ReadTheModes_BeforeTheFirstConnectedState()
    {
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.ReadHoldingRegisters => WaveshareModbus.WithCrc([1, 3, 16, .. new byte[16]]),
            _ => AllOff(request),
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8B);

        await Wait.UntilAsync(() => run.Changes.Any(s => s.IsConnected));

        Assert.Equal<ushort>(new ushort[WaveshareApi.RelayModeCount], run.Changes.First(s => s.IsConnected).Modes!);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unreadable")]
    [InlineData("unknown mode")]
    public async Task Should_GiveNoModes_WhenTheirReadFails(string how)
    {
        // Unknown: never a guess, and never a write.
        await using var board = ScriptedBoard.Start(request => request[1] switch
        {
            WaveshareApi.ReadHoldingRegisters when how == "refused" => WaveshareModbus.WithCrc([1, 0x83, 4]),
            WaveshareApi.ReadHoldingRegisters when how == "unknown mode" => WaveshareModbus.WithCrc([1, 3, 16, 0, 4, .. new byte[14]]),
            WaveshareApi.ReadHoldingRegisters => BadCrc(WaveshareModbus.WithCrc([1, 3, 16, .. new byte[16]])),
            _ => AllOff(request),
        });
        await using var run = ClientRun.Start(board.Port, WaveshareModels.Relay8B);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Null(run.Client.State.Modes);
        Assert.Contains(run.Traces, t => t.IsError && (t.Text.StartsWith("Couldn't read the relay modes: ", StringComparison.Ordinal) || t.Text.StartsWith("Relay modes the app doesn't know", StringComparison.Ordinal)));
    }

    // Issue #567: a read of the modes that fails says nothing about them, so the relays the last good read showed in
    // linkage mode stay unavailable, also while the board is lost and on the connection after it, and never more than
    // that read showed. Only a read that works changes them.
    [Fact]
    public async Task Should_KeepTheLinkageRelaysUnavailable_WhileTheModesCantBeRead()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await simulator.SetRelayModeAsync(3, WaveshareApi.ModeLinkage);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(ChannelMask.Of(3), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);

        simulator.RefuseModeReads = true;
        await simulator.SetRelayModeAsync(5, WaveshareApi.ModeLinkage);
        await run.PollAsync();

        var state = WaveshareBoard.ToBoardState(run.Client.State);
        Assert.Null(state.OwnRules);
        Assert.Equal(ChannelMask.Of(3), state.Unavailable);

        // The board is lost, and the read on the new connection fails too.
        simulator.NoAnswer = true;
        for (var poll = 1; poll <= BoardPoller<WaveshareStatus>.DefaultFailuresBeforeLost; poll++)
        {
            var failures = poll;
            await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval) && simulator.UnansweredCount == failures - 1);
            run.Time.Advance(run.PollInterval);
            await Wait.UntilAsync(() => simulator.UnansweredCount == failures && run.Time.WaitsOnly(WaveshareClient.RequestTimeout));
            run.Time.Advance(WaveshareClient.RequestTimeout);
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected);
        Assert.Equal(ChannelMask.Of(3), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);
        var connects = run.Traces.Count(t => t.Text.StartsWith("Connecting to ", StringComparison.Ordinal));
        simulator.NoAnswer = false;
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        run.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.True(run.Traces.Count(t => t.Text.StartsWith("Connecting to ", StringComparison.Ordinal)) > connects);
        Assert.Null(run.Client.State.Modes);
        Assert.Equal(ChannelMask.Of(3), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);

        // A read that works: relay 3 is back to normal, and relay 5 is now known.
        simulator.RefuseModeReads = false;
        await simulator.SetRelayModeAsync(3, WaveshareApi.ModeNormal);
        await run.PollAsync();
        Assert.Equal(ChannelMask.Of(5), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);
    }

    // A person resets relay 3 while the modes can't be read: the board echoes the write, which confirms the relay left
    // linkage mode, so it is available again although the read after it fails too (issue #567). Relay 5, which wasn't
    // reset, stays unavailable.
    [Fact]
    public async Task Should_MakeARelayAvailable_WhenTheBoardConfirmsItsReset_ThoughTheModesCantBeRead()
    {
        await using var simulator = Started(WaveshareModels.Relay8B);
        await simulator.SetRelayModeAsync(3, WaveshareApi.ModeLinkage);
        await simulator.SetRelayModeAsync(5, WaveshareApi.ModeLinkage);
        await using var run = ClientRun.Start(simulator.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        simulator.RefuseModeReads = true;
        await run.PollAsync();

        Assert.Equal(0b0100UL, await run.Client.TurnOffModesAsync(0b0100, Cancel));

        Assert.Null(run.Client.State.Modes);
        Assert.Equal(ChannelMask.Of(5), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);
        await run.PollAsync();
        Assert.Equal(ChannelMask.Of(5), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);
    }

    // A new address: the board there says nothing it hasn't read itself.
    [Fact]
    public async Task Should_ForgetTheLinkageRelays_OnAnotherBoard()
    {
        await using var first = Started(WaveshareModels.Relay8B);
        await first.SetRelayModeAsync(3, WaveshareApi.ModeLinkage);
        await using var second = Started(WaveshareModels.Relay8B);
        second.RefuseModeReads = true;
        await second.SwitchRelayAsync(2, true);
        await using var run = ClientRun.Start(first.Port, WaveshareModels.Relay8B, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Equal(ChannelMask.Of(3), WaveshareBoard.ToBoardState(run.Client.State).Unavailable);

        run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));

        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Client.State.IsOn(2));
        Assert.Null(run.Client.State.Modes);
        Assert.Equal(ChannelMask.None, WaveshareBoard.ToBoardState(run.Client.State).Unavailable);
    }

    [Fact]
    public void Should_StartWithoutAnAddress()
    {
        using var client = CreateClient(WaveshareApi.DefaultPort, TimeProvider.System, WaveshareModels.Relay8, host: "");

        Assert.False(client.Endpoint.HasHost);
    }

    [Fact]
    public void Should_RefuseSettingsAndModelsItCantUse()
    {
        Assert.Throws<ArgumentException>(() => CreateClient(1, TimeProvider.System, WaveshareModels.Relay8, pollSeconds: 0));
        Assert.Throws<ArgumentException>(() => CreateClient(1, TimeProvider.System, Vm201Model.Model));
    }

    // The run of a client disposed while it ran: it may end on the poller's lock being gone.
    private static async Task StoppedAsync(Task running)
    {
        try
        {
            await running.WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static byte[] BadCrc(byte[] frame)
    {
        frame[^1] ^= 0xFF;
        return frame;
    }

    // An answer to a poll on a board whose relays and inputs are all off.
    private static byte[] AllOff(byte[] request)
    {
        return WaveshareModbus.WithCrc([1, request[1], 1, 0]);
    }

    private static WaveshareSimulator Started(BoardModel model)
    {
        var simulator = new WaveshareSimulator(model);
        simulator.Start();
        return simulator;
    }

    // A write of the relay modes: FC 06 or FC 10 at 0x1000–0x1007.
    private static bool IsModeWrite(string request)
    {
        return request.StartsWith("01 06 10 0", StringComparison.Ordinal) || request.StartsWith("01 10 10 0", StringComparison.Ordinal);
    }

    private static WaveshareClient CreateClient(int port, TimeProvider time, BoardModel model, int pollSeconds = 2, string host = "127.0.0.1")
    {
        var options = new WaveshareOptions { Host = host, Port = port, PollSeconds = pollSeconds };
        return new WaveshareClient(Options.Create(options), model, time, NullLogger<WaveshareClient>.Instance);
    }

    private sealed class ClientRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _task;
        private readonly List<BoardTraceEntry> _traces = [];
        private readonly List<WaveshareState> _changes = [];
        private readonly List<WaveshareState> _ownRulesChanges = [];

        private ClientRun(WaveshareClient client, ManualTimeProvider time, TimeSpan pollInterval, CancellationTokenSource cts)
        {
            Client = client;
            Time = time;
            PollInterval = pollInterval;
            _cts = cts;
            client.Traced += (_, entry) => Add(_traces, entry);
            client.StateChanged += (_, state) => Add(_changes, state);
            client.OwnRulesChanged += (_, state) => Add(_ownRulesChanges, state);
            _task = client.RunAsync(cts.Token);
        }

        public WaveshareClient Client { get; }

        public ManualTimeProvider Time { get; }

        /// <summary>How long the client waits between polls: the one timer a test waits for while the client is idle.</summary>
        public TimeSpan PollInterval { get; }

        public List<BoardTraceEntry> Traces => Copy(_traces);

        public List<WaveshareState> Changes => Copy(_changes);

        public List<WaveshareState> OwnRulesChanges => Copy(_ownRulesChanges);

        public static ClientRun Start(int port, BoardModel model, int pollSeconds = 2)
        {
            var time = new ManualTimeProvider();
            return new ClientRun(CreateClient(port, time, model, pollSeconds), time, TimeSpan.FromSeconds(pollSeconds), new CancellationTokenSource());
        }

        /// <summary>Moves the clock to the next poll, once the client waits for it, and waits until it was answered.</summary>
        public async Task PollAsync()
        {
            var last = Client.Model.Capabilities.InputCount > 0 ? "Inputs: " : "Relays: ";
            int Answers() => Traces.Count(t => t.Direction == BoardTraceDirection.Received && t.Text.StartsWith(last, StringComparison.Ordinal));
            await Wait.UntilAsync(() => Time.WaitsOnly(PollInterval));
            var answered = Answers();
            Time.Advance(PollInterval);
            await Wait.UntilAsync(() => Answers() == answered + 1 && Time.WaitsOnly(PollInterval));
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            await _task.WaitAsync(TestContext.Current.CancellationToken);
            _cts.Dispose();
            Client.Dispose();
        }

        private static void Add<T>(List<T> list, T item)
        {
            lock (list)
            {
                list.Add(item);
            }
        }

        private static List<T> Copy<T>(List<T> list)
        {
            lock (list)
            {
                return [.. list];
            }
        }
    }

    /// <summary>A board that answers each request (8 bytes, or a FC 10 with its data) with what the test's function returns.</summary>
    private sealed class ScriptedBoard : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<byte[], byte[]> _answer;
        private readonly Func<byte[], bool> _closeAfter;
        private readonly Task _loop;
        private int _requests;
        private int _connections;

        private ScriptedBoard(TcpListener listener, Func<byte[], byte[]> answer, Func<byte[], bool> closeAfter)
        {
            _listener = listener;
            _answer = answer;
            _closeAfter = closeAfter;
            _loop = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        public int Connections => Volatile.Read(ref _connections);

        /// <param name="answer">The answer to a request: empty for none.</param>
        /// <param name="closeAfter">Whether to close the connection after answering a request.</param>
        public static ScriptedBoard Start(Func<byte[], byte[]> answer, Func<byte[], bool>? closeAfter = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new ScriptedBoard(listener, answer, closeAfter ?? (_ => false));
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
            List<Task> connections = [];
            try
            {
                while (true)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    connections.Add(ServeConnectionAsync(tcp));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped. A loop that was still answering when the listener stopped finds it "not listening".
            }

            await Task.WhenAll(connections);
        }

        private async Task ServeConnectionAsync(TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    var stream = tcp.GetStream();
                    var head = new byte[8];
                    while (true)
                    {
                        await stream.ReadExactlyAsync(head, _stop.Token);
                        var request = head;
                        if (head[1] == WaveshareApi.WriteMultipleRegisters)
                        {
                            request = new byte[9 + head[6]];
                            head.CopyTo(request, 0);
                            await stream.ReadExactlyAsync(request.AsMemory(8), _stop.Token);
                        }

                        Interlocked.Increment(ref _requests);
                        await stream.WriteAsync(_answer(request), _stop.Token);
                        if (_closeAfter(request))
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or EndOfStreamException or ObjectDisposedException)
                {
                    // The client went away or the test ended.
                }
            }
        }
    }
}
