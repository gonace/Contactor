using System.Net;
using System.Net.Sockets;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Velleman;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Devantech;

/// <summary>
/// The client against the simulator, and against a scripted board for answers the simulator never gives. Its clock is a
/// <see cref="ManualTimeProvider"/>: a poll, a wait, a timeout or the board's lock only comes when the test moves it.
/// </summary>
public sealed class DevantechClientTests
{
    private const string Apple = "79 61 70 70 6C 65";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_CheckTheModel_AndReportTheRelaysAndInputs_OfAModelWithInputs()
    {
        await using var simulator = Started(DevantechModels.Eth484);
        await simulator.SwitchRelayAsync(2, true);
        await simulator.SetInputAsync(3, true);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth484);

        // Connected, and the first answer reported: the client waits for the next poll.
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(new DevantechStatus(0b0010, 0b0100, new AnalogReadings([0, 0, 0, 0])), run.Client.State.Status);
        Assert.Equal(run.Time.GetUtcNow(), run.Client.State.LastContactUtc);
        Assert.Equal(["10", "7A", "32 01", "32 02", "32 03", "32 04", "24", "25"], simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Board: ETH484, hardware 2, firmware 28");
        Assert.Contains(run.Traces, t => t.Text == "No password");
        Assert.Contains(run.Changes, s => s.IsConnected && s.Relays == 0b0010 && s.Inputs == 0b0100);
    }

    [Theory]
    [InlineData("devantech-eth002", new[] { "10", "7A", "24" })]
    [InlineData("devantech-eth008", new[] { "10", "7A", "24" })]
    [InlineData("devantech-eth1610", new[] { "10", "7A", "34", "24" })]
    [InlineData("devantech-eth1620", new[] { "10", "7A", "34", "24" })]
    public async Task Should_AskOnlyForTheRelays_OnAModelWithoutInputs(string id, string[] requests)
    {
        // The ETH1610 and ETH1620 answer 0x25, but their manuals don't say which bit is which input: the app reads none.
        // It reads their analog inputs, all at once.
        var model = DevantechModels.All.Single(m => m.Id == id);
        await using var simulator = Started(model);
        await using var run = ClientRun.Start(simulator.Port, model);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(requests, simulator.ReceivedRequests);
        Assert.Equal(0UL, run.Client.State.Inputs);
    }

    [Theory]
    [InlineData("devantech-eth484", new[] { "32 01", "32 02", "32 03", "32 04" })]
    [InlineData("devantech-eth8020", new[] { "32 01", "32 02", "32 03", "32 04", "32 05", "32 06", "32 07", "32 08" })]
    [InlineData("devantech-eth1610", new[] { "34" })]
    [InlineData("devantech-eth1620", new[] { "34" })]
    public async Task Should_ReadTheAnalogInputs_OnEveryPoll_AsEachModelAnswers(string id, string[] analogRequests)
    {
        var model = DevantechModels.All.Single(m => m.Id == id);
        var count = model.Capabilities.AnalogInputCount;
        await using var simulator = Started(model);
        await simulator.SetAnalogAsync(1, 1023);
        await simulator.SetAnalogAsync(count, 512);
        await using var run = ClientRun.Start(simulator.Port, model);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        int?[] expected = [1023, .. Enumerable.Repeat<int?>(0, count - 2), 512];
        Assert.Equal(new AnalogReadings(expected), run.Client.State.Status!.Analog);
        Assert.Equal(analogRequests, simulator.ReceivedRequests.Where(r => r.StartsWith('3')));
        Assert.Contains(run.Traces, t => t.Direction == BoardTraceDirection.Received && t.Text.StartsWith("Analog input", StringComparison.Ordinal) && !t.IsRoutine);

        // Every poll reads them again; the same values are routine.
        await run.PollAsync();
        Assert.Equal(analogRequests.Length * 2, simulator.ReceivedRequests.Count(r => r.StartsWith('3')));
        Assert.Contains(run.Traces, t => t.Direction == BoardTraceDirection.Received && t.Text.StartsWith("Analog input", StringComparison.Ordinal) && t.IsRoutine);
    }

    [Theory]
    [InlineData("devantech-eth002")]
    [InlineData("devantech-eth008")]
    public async Task Should_HaveNoAnalogReadings_OnAModelWithoutAnalogInputs(string id)
    {
        var model = DevantechModels.All.Single(m => m.Id == id);
        await using var simulator = Started(model);
        await using var run = ClientRun.Start(simulator.Port, model);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Null(run.Client.State.Status!.Analog);
        Assert.Null(DevantechBoard.ToBoardState(run.Client.State).Analog);
    }

    [Fact]
    public async Task Should_RaiseAnalogChanged_NeverStateChanged_ForAnAnalogChangeAlone()
    {
        await using var simulator = Started(DevantechModels.Eth8020);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth8020);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var reported = run.Changes.Count;

        // Nothing changed: neither.
        await run.PollAsync();
        Assert.Equal(reported, run.Changes.Count);
        Assert.Empty(run.AnalogChanges);

        // The analog value alone: an analog change, and nothing for the safety services.
        await simulator.SetAnalogAsync(3, 700);
        await run.PollAsync();
        Assert.Equal(reported, run.Changes.Count);
        var change = Assert.Single(run.AnalogChanges);
        Assert.Equal(700, change.Status!.Analog!.Input(3));
        Assert.True(change.IsConnected);

        // With a relay: a state change, which carries the new value too, and no analog change of its own.
        await simulator.SetAnalogAsync(3, 800);
        await simulator.SwitchRelayAsync(1, true);
        await run.PollAsync();
        Assert.Equal(reported + 1, run.Changes.Count);
        Assert.Equal(800, run.Changes[^1].Status!.Analog!.Input(3));
        Assert.Single(run.AnalogChanges);
    }

    [Theory]
    [InlineData("devantech-eth484", "Unreadable answer: The board answered 04 00 to analog input 1.", "32 01")]
    [InlineData("devantech-eth1610", "Unreadable answer: The board answered a value above 1023 to the analog inputs.", "34")]
    public async Task Should_GiveNoAnalogReading_ButKeepTheBoard_OnAValueWithItsUpperBitsSet(string id, string trace, string analogRequest)
    {
        // 04 00 is 1024: the manuals say the upper 6 bits are 0, so the value can't be trusted; the relays can.
        var model = DevantechModels.All.Single(m => m.Id == id);
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [DevantechModels.Layout(model).ModuleId, 1, 1],
            [0x7A] => [0xFF],
            [0x24] => [0b0001, 0],
            [0x25] => [0, 0b0100],
            [0x32, _] => [0x04, 0x00],
            [0x34] => [.. new byte[30], 0x04, 0x00],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, model);

        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(0b0001UL, run.Client.State.Relays);
        Assert.Equal(new AnalogReadings(new int?[model.Capabilities.AnalogInputCount]), run.Client.State.Status!.Analog);
        Assert.Contains(run.Traces, t => t.Text == trace && t.IsError);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal) && t.Text.EndsWith("asked for again in 1 min.", StringComparison.Ordinal));

        // The whole answer was read: the same connection goes on, and leaves the analog inputs alone for a minute.
        await run.PollAsync();
        Assert.Equal(1, board.Connections);
        Assert.Equal(1, board.Received.Count(r => r == analogRequest));
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_KeepTheBoard_WhenItNeverAnswersTheAnalogInputs_AndAskAgainOnlyAfterAMinute()
    {
        // The relays and inputs answer, 0x32 never does: the board is connected, switches and reports its inputs, and
        // costs one time-out per minute.
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [21, 1, 1],
            [0x7A] => [0xFF],
            [0x24] => [0, 0, 0],
            [0x25] => [0, 0, 0, 0b1000_0000],
            [0x20, _, _] => [0],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth8020);
        await Wait.UntilAsync(() => board.Received.Contains("32 01") && run.Time.WaitsOnly(DevantechClient.RequestTimeout));

        run.Time.Advance(DevantechClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(0b1000_0000UL, run.Client.State.Inputs);
        Assert.Equal(new AnalogReadings(new int?[8]), run.Client.State.Status!.Analog);
        Assert.Contains(run.Traces, t => t.Text == "No analog readings: The Devantech board did not answer within 5 s. The relays and inputs are read as usual; the analog inputs are asked for again in 1 min.");

        // A command: what the board took, confirmed by a read with no analog request.
        Assert.Equal(1UL, await run.Client.TurnOnAsync(1, Cancel));
        Assert.Equal(["7A", "20 01 00", "24", "25"], board.Received.TakeLast(4));

        // Polls within the minute leave the analog inputs alone (the late answer closed the connection: one new one).
        for (var i = 0; i < 25; i++)
        {
            await run.PollAsync();
        }

        Assert.Equal(1, board.Received.Count(r => r.StartsWith("32", StringComparison.Ordinal)));
        Assert.Equal(2, board.Connections);
        Assert.True(run.Client.State.IsConnected);

        // After the minute, it asks once more.
        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval * 5);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "32 01") == 2);
    }

    [Fact]
    public async Task Should_NotLeaveTheAnalogInputsAlone_WhenTheRelaysOfTheSamePollFailToo()
    {
        // A board that has just died: 0x32 gets no answer, and neither does 0x24 after it. The poll fails as a whole,
        // the analog inputs aren't blamed, and the next poll asks for them again.
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [21, 1, 1],
            [0x7A] => [0xFF],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth8020);
        await Wait.UntilAsync(() => board.Received.Contains("32 01") && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => board.Received.Contains("24") && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "32 01") == 2);

        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal));
        Assert.False(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_StayConnected_WhenTheAnswerToTheAnalogInputsIsShort()
    {
        // 30 of the 32 bytes: the client waits for the rest, gives up on the analog inputs only, and the relays of the
        // same poll are read on a new connection, so the late bytes can't be taken for their answer.
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [52, 1, 1],
            [0x7A] => [0xFF],
            [0x24] => [0b0010, 0],
            [0x34] => new byte[30],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => board.Received.Contains("34") && run.Time.WaitsOnly(DevantechClient.RequestTimeout));

        run.Time.Advance(DevantechClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Contains(run.Traces, t => t.Text == "No answer: The Devantech board did not answer within 5 s.");
        Assert.Equal(0b0010UL, run.Client.State.Relays);
        Assert.Equal(new AnalogReadings(new int?[16]), run.Client.State.Status!.Analog);

        await run.PollAsync();
        Assert.Equal(["10", "7A", "34", "10", "7A", "24", "24"], board.Received);
        Assert.Equal(2, board.Connections);
        Assert.True(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData("devantech-eth484", new[] { "32 01", "32 02", "32 03", "32 04", "24", "25" })]
    [InlineData("devantech-eth8020", new[] { "32 01", "32 02", "32 03", "32 04", "32 05", "32 06", "32 07", "32 08", "24", "25" })]
    [InlineData("devantech-eth1610", new[] { "34", "24" })]
    [InlineData("devantech-eth1620", new[] { "34", "24" })]
    public async Task Should_ReadTheRelaysAndInputsLast_InEveryPoll(string id, string[] poll)
    {
        // The relays a poll reports, and the interlock checks, are as fresh as they can be, however long the analog
        // inputs took.
        var model = DevantechModels.All.Single(m => m.Id == id);
        await using var simulator = Started(model);
        await using var run = ClientRun.Start(simulator.Port, model);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(["10", "7A", .. poll], simulator.ReceivedRequests);

        await run.PollAsync();
        Assert.Equal(["10", "7A", .. poll, .. poll], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_FailThePoll_NotTheAnalogInputs_WhenTheNewConnectionBeforeThemIsNotAnswered()
    {
        // The second poll's 0x24 gets no answer, which closes the connection. On the third poll's new connection the
        // board doesn't answer the module check: the poll fails once, on that check, before any analog request. It isn't
        // taken for a problem with the analog inputs, and the relays aren't asked for on yet another connection.
        var checks = 0;
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] when Interlocked.Increment(ref checks) == 1 => [52, 1, 1],
            [0x10] => [],
            [0x7A] => [0xFF],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [],
            [0x24] => [0b0001, 0],
            [0x34] => new byte[32],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "10") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => run.Traces.Count(t => t.Text == "No answer: The Devantech board did not answer within 5 s.") == 2 && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(["10", "7A", "34", "24", "34", "24", "10"], board.Received);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal));
        Assert.Equal(0b0001UL, run.Client.State.Relays);
    }

    [Fact]
    public async Task Should_KeepTheLastPollsAnalogReadings_InACommandsRead()
    {
        await using var simulator = Started(DevantechModels.Eth484);
        await simulator.SetAnalogAsync(2, 300);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth484);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        await simulator.SetAnalogAsync(2, 900);
        await run.Client.TurnOnAsync(0b0001, Cancel);

        // The command's read asks for the relays and inputs only; the next poll reads the new value.
        Assert.Equal(["7A", "20 01 00", "24", "25"], simulator.ReceivedRequests.TakeLast(4));
        Assert.Equal(new DevantechStatus(0b0001, 0, new AnalogReadings([0, 300, 0, 0])), run.Client.State.Status);
        await run.PollAsync();
        Assert.Equal(new AnalogReadings([0, 900, 0, 0]), run.Client.State.Status!.Analog);
        Assert.Single(run.AnalogChanges);
    }

    [Fact]
    public async Task Should_LeaveTheAnalogInputsAlone_WhenACommandTakesThePlaceOfAPollWhoseAnalogReadFailed()
    {
        // The second poll's 0x34 gets no answer; a command takes the poll's place while it waits for 0x24. The command's
        // read answers, so the analog inputs are left alone for a minute: the next poll doesn't wait out 0x34 again.
        var analog = 0;
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [52, 1, 1],
            [0x7A] => [0xFF],
            [0x34] when Interlocked.Increment(ref analog) == 1 => new byte[32],
            [0x34] => [],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [],
            [0x24] => [0b0001, 0],
            [0x20, _, _] => [0],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "34") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));

        Assert.Equal(1UL, await run.Client.TurnOnAsync(1, Cancel));
        Assert.Equal(new AnalogReadings(new int?[16]), run.Client.State.Status!.Analog);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal));

        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 4 || board.Received.Count(r => r == "34") == 3);
        Assert.Equal(2, board.Received.Count(r => r == "34"));
    }

    [Fact]
    public async Task Should_KeepTheReadingsFromBefore_InACommandsRead_WhenThePollsRelaysFailedAfterItsAnalogRead()
    {
        // The second poll's 0x34 and then its 0x24 get no answer: the poll fails, and its analog result proves nothing.
        // A command's read after it shows what the first poll read, not "no reading".
        var analog = 0;
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [52, 1, 1],
            [0x7A] => [0xFF],
            [0x34] when Interlocked.Increment(ref analog) == 1 => [0, 0, 0x01, 0x2C, .. new byte[28]],
            [0x34] => [],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [],
            [0x24] => [0b0001, 0],
            [0x20, _, _] => [0],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(300, run.Client.State.Status!.Analog!.Input(2));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "34") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsConnected);

        Assert.Equal(1UL, await run.Client.TurnOnAsync(1, Cancel));
        Assert.Equal(300, run.Client.State.Status!.Analog!.Input(2));
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_DropTheCancelledPollsAnalogResult_WhenTheCommandThatTookItsPlaceFailsBeforeItsRead()
    {
        // The second poll's 0x34 gets no answer; command A takes the poll's place while it waits for 0x24, and is
        // cancelled while its 0x20 waits. A's read never came, so command B's read is not the place to blame the analog
        // inputs: B shows what the first poll read.
        var analog = 0;
        var reads = 0;
        var switches = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [52, 1, 1],
            [0x7A] => [0xFF],
            [0x34] when Interlocked.Increment(ref analog) == 1 => [0, 0, 0x01, 0x2C, .. new byte[28]],
            [0x34] => [],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [],
            [0x24] => [0b0010, 0],
            [0x20, _, _] when Interlocked.Increment(ref switches) == 1 => [],
            [0x20, _, _] => [0],
            _ => [],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(300, run.Client.State.Status!.Analog!.Input(2));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "34") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
        run.Time.Advance(DevantechClient.RequestTimeout);
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 2 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));

        using var cancelA = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var commandA = run.Client.TurnOnAsync(1, cancelA.Token);
        // A holds the lock once its relay went out.
        await Wait.UntilAsync(() => board.Received.Count(r => r == "20 01 00") == 1);
        await cancelA.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commandA);

        Assert.Equal(2UL, await run.Client.TurnOnAsync(2, Cancel));
        Assert.Equal(0b0010UL, run.Client.State.Relays);
        Assert.Equal(300, run.Client.State.Status!.Analog!.Input(2));
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("No analog readings: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_SwitchAndReadAllTwentyRelays()
    {
        await using var simulator = Started(DevantechModels.Eth8020);
        await simulator.SwitchRelayAsync(20, true);
        await simulator.SetInputAsync(8, true);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth8020);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.True(run.Client.State.IsOn(20));
        Assert.Equal(0b1000_0000UL, run.Client.State.Inputs);

        await run.Client.TurnOnAsync(1UL << 16, Cancel);

        Assert.Equal((1UL << 16) | (1UL << 19), simulator.Relays);
        Assert.True(run.Client.State.IsOn(17));
        Assert.Contains("20 11 00", simulator.ReceivedRequests);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(1UL << 20, Cancel));
    }

    [Theory]
    [InlineData("devantech-eth1610", 10, "20 0A 00")]
    [InlineData("devantech-eth1620", 20, "20 14 00")]
    public async Task Should_SwitchAndPulseTheLastRelay_OfTheEth1610AndEth1620(string id, int last, string turnOn)
    {
        var model = DevantechModels.All.Single(m => m.Id == id);
        var lastBit = 1UL << (last - 1);
        var boardTime = new ManualTimeProvider();
        await using var simulator = Started(model, time: boardTime);
        await using var run = ClientRun.Start(simulator.Port, model);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(lastBit, await run.Client.TurnOnAsync(lastBit, Cancel));
        Assert.Equal(lastBit, simulator.Relays);
        Assert.True(run.Client.State.IsOn(last));

        // Their manuals' example (p. 17): output 2 for 5 s.
        Assert.Equal(0b10UL, await run.Client.PulseAsync(0b10, TimeSpan.FromSeconds(5), Cancel));
        Assert.Equal(["10", "7A", "34", "24", "7A", turnOn, "24", "7A", "20 02 32", "24"], simulator.ReceivedRequests);
        Assert.Equal(lastBit | 0b10, run.Client.State.Relays);
        boardTime.Advance(TimeSpan.FromSeconds(5));
        await run.PollAsync();
        Assert.Equal(lastBit, run.Client.State.Relays);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(lastBit << 1, Cancel));
    }

    [Fact]
    public async Task Should_SwitchOneRelayPerCommand_AndReadTheStateAfter()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await run.Client.TurnOnAsync(0b0101, Cancel);

        // Confirmed by the read in the command itself: no time had to pass for a poll.
        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Changes, s => s.Relays == 0b0101);

        await run.Client.TurnOffAsync(0b0001, Cancel);
        Assert.Equal(0b0100UL, run.Client.State.Relays);
        Assert.Equal(["10", "7A", "24", "7A", "20 01 00", "20 03 00", "24", "7A", "21 01 00", "24"], simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Turn on relay 3" && t.Direction == BoardTraceDirection.Sent && !t.IsRoutine);
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on" && t.Direction == BoardTraceDirection.Received);
    }

    [Fact]
    public async Task Should_PulseOneRelayPerCommand_AndTheBoardTurnsThemOffByItself()
    {
        var boardTime = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, time: boardTime);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(0b0101UL, await run.Client.PulseAsync(0b0101, TimeSpan.FromMilliseconds(500), Cancel));

        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Equal(["10", "7A", "24", "7A", "20 01 05", "20 03 05", "24"], simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Turn on relay 3 for 0.5 s" && t.Direction == BoardTraceDirection.Sent);
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on for 0.5 s" && t.Direction == BoardTraceDirection.Received);

        // The board's own clock ends it; the app only polls.
        boardTime.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0UL, simulator.Relays);
        await run.PollAsync();
        Assert.Equal(0UL, run.Client.State.Relays);
        Assert.All(simulator.ReceivedRequests.Skip(7), r => Assert.Equal("24", r));
    }

    [Fact]
    public async Task Should_PulseTheWholeMask_WhenTheBoardRefusesOneRelay()
    {
        var boardTime = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, time: boardTime);
        simulator.FailRelays = 0b0010;
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        Assert.Equal(0b0101UL, await run.Client.PulseAsync(0b0111, TimeSpan.FromSeconds(1), Cancel));

        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(ChannelMask.Of([1, 3]), simulator.Pulsing);
        Assert.Contains(run.Traces, t => t.Text == "Refused: relay 2" && t.IsError);
        Assert.True(run.Client.State.IsConnected);

        simulator.FailRelays = 0b0111;
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.PulseAsync(0b0011, TimeSpan.FromSeconds(1), Cancel));
        Assert.Equal("The Devantech board didn't take the command: The board refused relay 1.", error.Message);
    }

    [Theory]
    [InlineData(0 * TimeSpan.TicksPerMillisecond)]
    [InlineData(-100 * TimeSpan.TicksPerMillisecond)]
    [InlineData(50 * TimeSpan.TicksPerMillisecond)]
    [InlineData(100 * TimeSpan.TicksPerMillisecond + 1)]
    [InlineData(150 * TimeSpan.TicksPerMillisecond)]
    [InlineData(25_600 * TimeSpan.TicksPerMillisecond)]
    [InlineData(int.MaxValue * TimeSpan.TicksPerMillisecond)]
    public async Task Should_RefuseAPulseLength_BeforeAnythingIsSent(long ticks)
    {
        await using var simulator = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        var sent = simulator.ReceivedRequests.Count;

        Assert.False(DevantechModels.Pulse.CanDo(TimeSpan.FromTicks(ticks)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.PulseAsync(0b0001, TimeSpan.FromTicks(ticks), Cancel));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.PulseAsync(1UL << 8, TimeSpan.FromSeconds(1), Cancel));

        Assert.Equal(sent, simulator.ReceivedRequests.Count);
    }

    [Fact]
    public async Task Should_RefuseRelaysTheBoardHasNot_AndSendNothingForNone()
    {
        await using var simulator = Started(DevantechModels.Eth002);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth002);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run.Client.TurnOnAsync(0b100, Cancel));
        await run.Client.TurnOffAsync(0, Cancel);

        Assert.Equal(["10", "7A", "24"], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_SendTheWholeMask_WhenTheBoardRefusesOneRelay()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        simulator.FailRelays = 0b0010;
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        // Only the relays it took.
        Assert.Equal(0b0101UL, await run.Client.TurnOnAsync(0b0111, Cancel));

        Assert.Equal(0b0101UL, simulator.Relays);
        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Refused: relay 2" && t.IsError);
        Assert.Contains(run.Traces, t => t.Text == "The board didn't take the command for relay 2: The board refused relay 2." && t.IsError);
        Assert.True(run.Client.State.IsConnected);

        // OFF, as "All off" sends it: only the relays it took.
        Assert.Equal(0b0101UL, await run.Client.TurnOffAsync(0b0111, Cancel));
        Assert.Equal(0UL, simulator.Relays);
    }

    [Fact]
    public async Task Should_Throw_AndReadTheBoard_WhenNoRelayIsTaken()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        simulator.FailRelays = 0b0011;
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0011, Cancel));

        // A read at once, not in a minute.
        Assert.Equal("The Devantech board didn't take the command: The board refused relay 1.", error.Message);
        await Wait.UntilAsync(() => simulator.ReceivedRequests.Count(r => r == "24") == 2);
        Assert.True(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_KeepABoardThatRefusesEveryRelay_AndLoseOneWhoseAnswersCantBeRead(bool refused)
    {
        // The first read answers; every read after it ends in a closed connection and counts. Each relay is refused
        // (01), or gets a value a relay command can't have (05).
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, _, 0] => refused ? [0x01] : [0x05],
            _ when Interlocked.Increment(ref reads) == 1 => [0],
            _ => null,
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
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
        // Relay 1 is refused, relay 2's answer can't be read, and relay 3 is refused again: the last answer is a
        // refusal, but one answer couldn't be read, so each command counts. Reads as in the test above.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, 2, 0] => [0x05],
            [0x20, _, 0] => [0x01],
            _ when Interlocked.Increment(ref reads) == 1 => [0],
            _ => null,
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        for (var command = 0; command < 3; command++)
        {
            await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0111, Cancel));
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("Connection lost: ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_KeepTheLastState_AndReadAtOnce_WhenTheReadAfterTheSwitchesFails(bool wrongModel)
    {
        // Relay 2's answer can't be read, so the read after the switches opens a new connection. There 10 answers
        // another model, or 7A a value it can't have. The board's relays stay off.
        var checks = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] when wrongModel && Interlocked.Increment(ref checks) == 2 => [DevantechModels.Layout(DevantechModels.Eth484).ModuleId, 2, 28],
            [0x10] => [19, 2, 28],
            [0x7A] when !wrongModel && Interlocked.Increment(ref checks) == 3 => [0x40],
            [0x7A] => [0xFF],
            [0x20, 2, 0] => [0x05],
            [0x20, _, 0] => [0x00],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        await run.Client.TurnOnAsync(0b0011, Cancel);

        // Relay 1 was taken, but only a read shows it on. The read comes at once, not in a minute, on a third connection.
        await Wait.UntilAsync(() => board.Received.Count(r => r == "24") == 2 && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal(3, board.Connections);
        Assert.DoesNotContain(run.Changes, s => s.Relays != 0);
        Assert.Equal(0UL, run.Client.State.Relays);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_SendTheRestOfTheMask_OnANewConnection_AfterAnUnreadableAnswer()
    {
        // Relay 2's answer is a value a relay command can't have: the connection may be out of step, so relay 3 goes
        // on a new one, which is checked first.
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, 2, 0] => [0x05],
            [0x20, _, 0] => [0x00],
            _ => [0b0101],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        await run.Client.TurnOnAsync(0b0111, Cancel);

        Assert.Equal(0b0101UL, run.Client.State.Relays);
        Assert.Contains(run.Traces, t => t.Text == "Unreadable answer: The board answered 05 to a relay command." && t.IsError && t.Bytes == "05");
        Assert.Contains(run.Traces, t => t.Text == "Relay 3 turned on");
        Assert.Equal(2, board.Connections);
    }

    [Fact]
    public async Task Should_SeeChangesMadeAtTheBoard_OnTheNextPoll_AndReportOnlyThose()
    {
        await using var simulator = Started(DevantechModels.Eth484);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth484);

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
    public async Task Should_UnlockWithThePassword_WhenConnecting_AndNeverShowIt()
    {
        var time = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, "apple", time);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, password: "apple", time: time);

        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        await run.Client.TurnOnAsync(0b0001, Cancel);

        Assert.Equal(0b0001UL, simulator.Relays);
        Assert.Equal(["10", "7A", DevantechTraceText.HiddenPassword, "24", "7A", "20 01 00", "24"], simulator.ReceivedRequests);
        Assert.Contains(run.Traces, t => t.Text == "Send the password" && t.Bytes == DevantechTraceText.HiddenPassword);
        Assert.Contains(run.Traces, t => t.Text == "Password accepted");
        Assert.DoesNotContain(run.Traces, t => (t.Text + t.Bytes).Contains("apple", StringComparison.Ordinal) || (t.Bytes ?? "").Contains("61 70", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Should_UnlockAgain_BeforeASwitch_WhenTheLockCameBack()
    {
        var time = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, "apple", time);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, pollSeconds: 60, password: "apple", time: time);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && time.WaitsOnly(run.PollInterval));

        // 31 s without a command: the board is locked again.
        time.Advance(TimeSpan.FromSeconds(31));
        await run.Client.TurnOnAsync(0b0010, Cancel);

        Assert.Equal(0b0010UL, simulator.Relays);
        Assert.Equal(["7A", DevantechTraceText.HiddenPassword, "20 02 00", "24"], simulator.ReceivedRequests.Skip(4));
        Assert.Contains(run.Traces, t => t.Text == "Locked: the board needs the password");
    }

    [Fact]
    public async Task Should_NotConnect_WithAWrongPassword_NorTryItAgainByItself()
    {
        var time = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, "apple", time);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, password: "pear", time: time);

        // Issue #522: a refused password waits for a new one or a person's "Check again", not for the clock.
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Not trying again until a new password is saved or a person checks again"));
        var sent = simulator.ReceivedRequests.Count;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(sent, simulator.ReceivedRequests.Count);

        Assert.False(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text == "Password refused" && t.IsError);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The Devantech board refused the password." && t.IsError));
        Assert.DoesNotContain(simulator.ReceivedRequests, r => r.StartsWith('2'));
        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.LoginRefused, DevantechModels.Eth008), run.Client.State.Problem);
        Assert.DoesNotContain(run.Traces, t => t.Text.StartsWith("Trying again in", StringComparison.Ordinal));

        // "Check again" sends the password once more, and is refused once more.
        var refusals = run.Traces.Count(t => t.Text == "Password refused");
        run.Client.TryAgain();
        await Wait.UntilAsync(() => run.Traces.Count(t => t.Text == "Password refused") == refusals + 1
            && run.Traces.Count(t => t.Text == "Not trying again until a new password is saved or a person checks again") == 2);

        // The right password connects at once.
        run.Client.SetPassword("apple");
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Problem);
    }

    // The password is a secret: the problem, and the state that carries it, never hold it.
    [Fact]
    public async Task Should_NeverPutThePassword_InTheProblemOrTheState()
    {
        const string secret = "Zq7pear";
        var time = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, "apple", time);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, password: secret, time: time);

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        var state = run.Client.State;
        Assert.DoesNotContain(secret, state.Problem!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, state.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, DevantechBoard.ToBoardState(state).ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Should_NotConnect_WhenTheBoardAsksForAPassword_AndItHasNone()
    {
        await using var simulator = Started(DevantechModels.Eth008, "apple", new ManualTimeProvider());
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The Devantech board asks for a password. Enter it on the Settings screen."));

        Assert.False(run.Client.State.IsConnected);
        Assert.Equal(["10", "7A"], simulator.ReceivedRequests);
        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.LoginNeeded, DevantechModels.Eth008), run.Client.State.Problem);
    }

    [Fact]
    public async Task Should_SwitchNothing_OnAnotherModel_AndTryAgainLater()
    {
        await using var simulator = Started(DevantechModels.Eth484);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));
        run.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => run.Traces.Count(t => t.Text == "The board at this address is an ETH484, not an ETH008.") == 2);

        Assert.False(run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The board at this address is an ETH484, not an ETH008." && t.IsError));
        Assert.All(simulator.ReceivedRequests, r => Assert.Equal("10", r));
        await Assert.ThrowsAsync<BoardNotConnectedException>(() => run.Client.TurnOnAsync(0b0001, Cancel));

        // The catalogue's names, and reported once for the two refusals.
        var problem = new ConnectionProblem(ConnectionProblemKind.WrongModel, DevantechModels.Eth008, DevantechModels.Eth484);
        Assert.Equal(problem, run.Client.State.Problem);
        Assert.Single(run.Changes, c => c.Problem is not null);
        Assert.Equal("The board at this address is a different model: ETH484-B, not ETH008-B.", problem.ToString());
    }

    [Fact]
    public async Task Should_SayItIsAnotherModel_ForAModuleIdTheAppDoesntSupport()
    {
        await using var board = ScriptedBoard.Start(packet => packet[0] == 0x10 ? [29, 2, 28] : []);
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        Assert.Equal(new ConnectionProblem(ConnectionProblemKind.WrongModel, DevantechModels.Eth008), run.Client.State.Problem);
        Assert.Contains(run.Traces, t => t.Text == "The board at this address is an ETH044, not an ETH008.");
    }

    [Theory]
    [InlineData(18, "devantech-eth002")]
    [InlineData(19, "devantech-eth008")]
    [InlineData(52, "devantech-eth1610")]
    [InlineData(51, "devantech-eth1620")]
    [InlineData(20, "devantech-eth484")]
    [InlineData(21, "devantech-eth8020")]
    [InlineData(29, null)]
    [InlineData(99, null)]
    public void Should_FindTheCatalogueModel_ForAModuleId(byte moduleId, string? id)
    {
        Assert.Equal(id, DevantechModels.ModelFor(moduleId)?.Id);
    }

    [Fact]
    public async Task Should_LoseTheBoard_AfterThreeUnansweredPolls_AndConnectAgain()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        simulator.NoAnswer = true;
        for (var poll = 1; poll <= BoardPoller<DevantechStatus>.DefaultFailuresBeforeLost; poll++)
        {
            Assert.True(run.Client.State.IsConnected);
            var failures = poll;

            // After the first, each poll opens a new connection: its module check is what goes unanswered.
            await Wait.UntilAsync(() => run.Time.WaitsOnly(run.PollInterval) && simulator.UnansweredCount == failures - 1);
            run.Time.Advance(run.PollInterval);
            await Wait.UntilAsync(() => simulator.UnansweredCount == failures && run.Time.WaitsOnly(DevantechClient.RequestTimeout));
            run.Time.Advance(DevantechClient.RequestTimeout);
            await Wait.UntilAsync(() => run.Traces.Count(t => t.Text == "No answer: The Devantech board did not answer within 5 s.") == failures);
        }

        await Wait.UntilAsync(() => !run.Client.State.IsConnected);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The Devantech board did not answer within 5 s." && t.IsError));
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
            switch (request)
            {
                case [0x10]:
                    return [19, 2, 28];
                case [0x7A]:
                    return [0xFF];
                case [0x20, var relay, 0]:
                    written.Enqueue(relay);
                    return relay == 1 ? [0x00] : [];
                default:
                    return [written.IsEmpty ? (byte)0 : (byte)1];
            }
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var sent = run.Client.TurnOnAsync(0b0111, Cancel);
        await Wait.UntilAsync(() => written.Count == 2 && run.Time.PendingTimers == 2);
        run.Time.Advance(DevantechClient.RequestTimeout);

        Assert.Equal(0b0001UL, await sent);
        await Wait.UntilAsync(() => run.Client.State.IsOn(1) && run.Time.WaitsOnly(run.PollInterval));
        Assert.Equal<byte>([1, 2], written);
        Assert.True(run.Client.State.IsConnected);
        Assert.Contains(run.Traces, t => t.Text.StartsWith("Stopped at relay 2, nothing more sent: ", StringComparison.Ordinal) && t.IsError);
    }

    [Fact]
    public async Task Should_ThrowNotConnected_ForACommandThatGetsNoAnswer()
    {
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, 1, 0] => [],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        var sent = run.Client.TurnOnAsync(0b0011, Cancel);
        await Wait.UntilAsync(() => board.Received.Contains("20 01 00") && run.Time.PendingTimers == 2);
        run.Time.Advance(DevantechClient.RequestTimeout);
        var error = await Assert.ThrowsAsync<BoardNotConnectedException>(() => sent);

        // Relay 2 never went: no answer stops the rest.
        Assert.Equal("The Devantech board didn't answer; the command may not have been carried out.", error.Message);
        Assert.DoesNotContain("20 02 00", board.Received);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_CountAShortAnswer_AsNoAnswer()
    {
        // Two bytes to the module check, which has three: the client waits for the third, and gives up.
        await using var board = ScriptedBoard.Start(_ => [19, 2]);
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => board.Received.Count == 1 && run.Time.WaitsOnly(DevantechClient.RequestTimeout));

        run.Time.Advance(DevantechClient.RequestTimeout);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Connection lost: The Devantech board did not answer within 5 s."));
        Assert.False(run.Client.State.IsConnected);
    }

    [Theory]
    [InlineData(0x40, "Unreadable answer: The board answered 40 to the lock check.")]
    [InlineData(0x1F, "Unreadable answer: The board answered 1F to the lock check.")]
    public async Task Should_NeverConnect_WhenTheLockCheckAnswersAValueItCantHave(byte answer, string trace)
    {
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [answer],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == trace && t.IsError && t.Direction == BoardTraceDirection.Received));

        Assert.False(run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Status);
    }

    [Fact]
    public async Task Should_NeverConnect_WhenThePasswordGetsAnAnswerItCantHave()
    {
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0x00],
            [0x79, ..] => [0x00],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, password: "apple");

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Unreadable answer: The board answered 00 to the password."));

        Assert.False(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_SkipBytesNobodyAskedFor_BeforeTheNextRequest()
    {
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            _ => [0x01, 0xAA, 0xBB],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        await Wait.UntilAsync(() => board.Sent == 3);

        run.Time.Advance(run.PollInterval);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Skipped 2 bytes nobody asked for" && t.Bytes == "AA BB"));
        await Wait.UntilAsync(() => board.Received.Count == 4 && run.Time.WaitsOnly(run.PollInterval));
        Assert.True(run.Client.State.IsOn(1));
    }

    [Fact]
    public async Task Should_CarryOn_OnANewConnection_WhenTheBoardDropsIt()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008);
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

        // The new connection was checked as the first was.
        Assert.Equal(2, simulator.ReceivedRequests.Count(r => r == "10"));
    }

    [Fact]
    public async Task Should_SendEveryOff_OnANewConnection_WhenTheBoardClosedTheOldOne()
    {
        await using var simulator = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, pollSeconds: 60);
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

        // The new connection was checked as the first was, before the lock check goes once more.
        Assert.Equal(["10", "7A", "24", "10", "7A", "7A", "21 01 00", "21 02 00", "21 03 00", "24"], simulator.ReceivedRequests);
    }

    [Fact]
    public async Task Should_SwitchARelay_RightAfterTheBoardClosedAnIdleConnection()
    {
        // The board takes the lock check, then closes the connection at the switch without an answer.
        var switches = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, 1, 0] when Interlocked.Increment(ref switches) == 1 => null,
            [0x20, 1, 0] => [0x00],
            _ => [Volatile.Read(ref switches) > 1 ? (byte)1 : (byte)0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(0b0001UL, await run.Client.TurnOnAsync(0b0001, Cancel).WaitAsync(TimeSpan.FromMinutes(1), Cancel));

        Assert.True(run.Client.State.IsOn(1));
        Assert.True(run.Client.State.IsConnected);
        Assert.Equal(2, board.Connections);
        Assert.Equal(["10", "7A", "24", "7A", "20 01 00", "10", "7A", "20 01 00", "24"], board.Received);
    }

    [Fact]
    public async Task Should_NotTryAnotherConnection_WhenANewOneBreaksAtItsCheck()
    {
        // The board closes the first two connections at the module check: a new connection isn't one from before, so
        // the check doesn't go once more on yet another, and the poller tries again with its backoff.
        var checks = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] when Interlocked.Increment(ref checks) <= 2 => null,
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);

        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Trying again in 1 s") && run.Time.WaitsOnly(TimeSpan.FromSeconds(1)));

        Assert.Equal(1, board.Connections);
        Assert.Equal(["10"], board.Received);
        Assert.False(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_AskAgainOnANewConnection_WhenTooManyBytesNobodyAskedForWait()
    {
        // The second poll's answer comes with more bytes after it than the client skips: the third poll closes that
        // connection and goes on a new one at once, which is checked and unlocked first, so no poll fails.
        var reads = 0;
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [0, .. new byte[5000]],
            _ => [0],
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 2 && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));

        Assert.Contains(run.Traces, t => t.Text == "No answer: The board sent 5000 bytes nobody asked for." && t.IsError);
        Assert.Equal(["10", "7A", "24", "24", "10", "7A", "24"], board.Received);
        Assert.Equal(2, board.Connections);
        Assert.True(run.Client.State.IsConnected);
    }

    [Fact]
    public async Task Should_NotAskAgain_WhenPartOfTheAnswerCameBeforeTheBoardClosedTheConnection()
    {
        // The second poll's answer has one of its two bytes, and the board closes the connection: the poll counts as
        // failed and isn't sent once more.
        var reads = 0;
        await using var board = ScriptedBoard.Start(
            request => request switch
            {
                [0x10] => [52, 1, 1],
                [0x7A] => [0xFF],
                [0x24] when Interlocked.Increment(ref reads) == 2 => [0],
                [0x34] => new byte[32],
                _ => [0, 0],
            },
            closeAfter: request => request is [0x24] && Volatile.Read(ref reads) == 2);
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth1610);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));

        run.Time.Advance(run.PollInterval);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text.StartsWith("No answer: ", StringComparison.Ordinal)) && run.Time.WaitsOnly(run.PollInterval));

        Assert.Equal(["10", "7A", "34", "24", "34", "24"], board.Received);
        Assert.Equal(1, board.Connections);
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

        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, _, 0] => [0x00],
            [0x24] when Interlocked.Increment(ref reads) == 2 => [],
            _ => Held<byte[]>([0b0001]),
        });
        await using var run = ClientRun.Start(board.Port, DevantechModels.Eth008, pollSeconds: 60);
        await Wait.UntilAsync(() => run.Client.State.IsConnected && run.Time.WaitsOnly(run.PollInterval));
        var contact = run.Client.State.LastContactUtc;

        var sent = run.Client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => Volatile.Read(ref reads) == 2 && run.Time.PendingTimers == 2);
        run.Time.Advance(DevantechClient.RequestTimeout);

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
        await using var board = ScriptedBoard.Start(request => request switch
        {
            [0x10] => [19, 2, 28],
            [0x7A] => [0xFF],
            [0x20, _, 0] => [],
            _ => [0],
        });
        var time = new ManualTimeProvider();
        using var cts = new CancellationTokenSource();
        var client = CreateClient(board.Port, time, DevantechModels.Eth008, pollSeconds: 60);
        var running = client.RunAsync(cts.Token);
        await Wait.UntilAsync(() => client.State.IsConnected && time.WaitsOnly(TimeSpan.FromSeconds(60)));

        var sent = client.TurnOnAsync(0b0001, Cancel);
        await Wait.UntilAsync(() => board.Received.Contains("20 01 00") && time.PendingTimers == 2);
        client.Dispose();

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => sent.WaitAsync(TimeSpan.FromMinutes(1), Cancel));
        await cts.CancelAsync();
        await StoppedAsync(running);
        Assert.Equal(1, board.Connections);
        Assert.Equal(["10", "7A", "24", "7A", "20 01 00"], board.Received);
    }

    [Fact]
    public async Task Should_RefuseCommands_BeforeItConnected()
    {
        using var client = CreateClient(1, new ManualTimeProvider(), DevantechModels.Eth008);

        await Assert.ThrowsAsync<BoardNotConnectedException>(() => client.TurnOnAsync(0b0001, Cancel));
        Assert.Throws<BoardNotConnectedException>(client.Refresh);
    }

    // The address moves, and the old board drops the connection, just as a command goes out: the new board gets none of
    // it, neither the request sent once more nor the next relay's (issue #697).
    [Fact]
    public async Task Should_SendNothingToTheNewBoard_WhenTheAddressMovesDuringACommand()
    {
        await using var first = Started(DevantechModels.Eth008);
        await using var second = Started(DevantechModels.Eth008);
        await using var run = ClientRun.Start(first.Port, DevantechModels.Eth008, pollSeconds: 60);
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

    [Fact]
    public async Task Should_MoveToAnotherBoard_WhenTheAddressChanges()
    {
        await using var first = Started(DevantechModels.Eth008);
        await using var second = Started(DevantechModels.Eth008);
        await second.SwitchRelayAsync(3, true);
        await using var run = ClientRun.Start(first.Port, DevantechModels.Eth008);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);

        run.Client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));

        await Wait.UntilAsync(() => run.Client.State.IsOn(3));
        Assert.Equal(second.Port, run.Client.Endpoint.Port);
        await Wait.UntilAsync(() => first.ConnectionCount == 0);
    }

    [Fact]
    public async Task Should_ConnectAgain_WithANewPassword()
    {
        var time = new ManualTimeProvider();
        await using var simulator = Started(DevantechModels.Eth008, "apple", time);
        await using var run = ClientRun.Start(simulator.Port, DevantechModels.Eth008, password: "pear", time: time);
        await Wait.UntilAsync(() => run.Traces.Any(t => t.Text == "Password refused"));

        await Wait.UntilAsync(() => run.Client.State.Problem is not null);

        run.Client.SetPassword("apple");

        // The problem was about the old password.
        Assert.Null(run.Client.State.Problem);
        await Wait.UntilAsync(() => run.Client.State.IsConnected);
        Assert.Null(run.Client.State.Problem);
        Assert.Equal("apple", run.Client.Password);
        Assert.Throws<ArgumentException>(() => run.Client.SetPassword("two words"));
        Assert.Equal("apple", run.Client.Password);
    }

    [Fact]
    public void Should_StartWithoutAnAddress()
    {
        using var client = CreateClient(DevantechApi.DefaultPort, TimeProvider.System, DevantechModels.Eth008, host: "");

        Assert.False(client.Endpoint.HasHost);
        Assert.Equal(17494, client.Endpoint.Port);
    }

    [Fact]
    public void Should_RefuseSettingsAndModelsItCantUse()
    {
        Assert.Throws<ArgumentException>(() => CreateClient(1, TimeProvider.System, DevantechModels.Eth008, pollSeconds: 0));
        Assert.Throws<ArgumentException>(() => CreateClient(1, TimeProvider.System, Vm201Model.Model));
        var error = Assert.Throws<ArgumentException>(() => CreateClient(1, TimeProvider.System, DevantechModels.Eth008, password: "smörgås"));
        Assert.DoesNotContain("smörgås", error.Message, StringComparison.Ordinal);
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

    private static DevantechSimulator Started(BoardModel model, string? password = null, TimeProvider? time = null)
    {
        var simulator = new DevantechSimulator(model, password, NullLogger.Instance) { TimeProvider = time ?? TimeProvider.System };
        simulator.Start();
        return simulator;
    }

    private static DevantechClient CreateClient(int port, TimeProvider time, BoardModel model, int pollSeconds = 2, string host = "127.0.0.1", string password = "")
    {
        var options = new DevantechOptions { Host = host, Port = port, PollSeconds = pollSeconds, Password = password };
        return new DevantechClient(Options.Create(options), model, time, NullLogger<DevantechClient>.Instance);
    }

    private sealed class ClientRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _task;
        private readonly List<BoardTraceEntry> _traces = [];
        private readonly List<DevantechState> _changes = [];
        private readonly List<DevantechState> _analogChanges = [];

        private ClientRun(DevantechClient client, ManualTimeProvider time, TimeSpan pollInterval, CancellationTokenSource cts)
        {
            Client = client;
            Time = time;
            PollInterval = pollInterval;
            _cts = cts;
            client.Traced += (_, entry) => Add(_traces, entry);
            client.StateChanged += (_, state) => Add(_changes, state);
            client.AnalogChanged += (_, state) => Add(_analogChanges, state);
            _task = client.RunAsync(cts.Token);
        }

        public DevantechClient Client { get; }

        public ManualTimeProvider Time { get; }

        /// <summary>How long the client waits between polls: the one timer a test waits for while the client is idle.</summary>
        public TimeSpan PollInterval { get; }

        public List<BoardTraceEntry> Traces => Copy(_traces);

        public List<DevantechState> Changes => Copy(_changes);

        public List<DevantechState> AnalogChanges => Copy(_analogChanges);

        public static ClientRun Start(int port, BoardModel model, int pollSeconds = 2, string password = "", ManualTimeProvider? time = null)
        {
            time ??= new ManualTimeProvider();
            return new ClientRun(CreateClient(port, time, model, pollSeconds, password: password), time, TimeSpan.FromSeconds(pollSeconds), new CancellationTokenSource());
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

    /// <summary>
    /// A board that answers each packet with what the test's function returns for it; nothing for an empty answer.
    /// </summary>
    private sealed class ScriptedBoard : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<byte[], byte[]?> _answer;
        private readonly Func<byte[], bool> _closeAfter;
        private readonly Task _loop;
        private readonly List<string> _received = [];
        private int _sent;
        private int _connections;

        private ScriptedBoard(TcpListener listener, Func<byte[], byte[]?> answer, Func<byte[], bool> closeAfter)
        {
            _listener = listener;
            _answer = answer;
            _closeAfter = closeAfter;
            _loop = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>The packets received, as hex.</summary>
        public List<string> Received
        {
            get
            {
                lock (_received)
                {
                    return [.. _received];
                }
            }
        }

        /// <summary>How many answers it sent.</summary>
        public int Sent => Volatile.Read(ref _sent);

        public int Connections => Volatile.Read(ref _connections);

        /// <param name="answer">The answer to a packet: empty for none, null to close the connection.</param>
        /// <param name="closeAfter">Whether to close the connection after answering a packet.</param>
        public static ScriptedBoard Start(Func<byte[], byte[]?> answer, Func<byte[], bool>? closeAfter = null)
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
                    var buffer = new byte[64];
                    while (true)
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        var request = buffer[..read];
                        var answer = _answer(request);
                        lock (_received)
                        {
                            _received.Add(DevantechProtocol.Hex(request));
                        }

                        if (answer is null)
                        {
                            return;
                        }

                        if (answer.Length > 0)
                        {
                            await stream.WriteAsync(answer, _stop.Token);
                            Interlocked.Increment(ref _sent);
                        }

                        if (_closeAfter(request))
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
                {
                    // The client went away or the test ended.
                }
            }
        }
    }
}
