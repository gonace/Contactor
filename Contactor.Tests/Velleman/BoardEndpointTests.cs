using Contactor.Boards;
using Contactor.Boards.Velleman;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Velleman;

public sealed class BoardEndpointTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("192.168.1.50", 9760)]
    [InlineData(" 192.168.1.51 ", 9760)]
    [InlineData("vm201.lan", 9760)]
    [InlineData("fe80::1", 1)]
    public void Should_AcceptAddresses(string host, int port)
    {
        var endpoint = BoardEndpoint.TryCreate(host, port, out var error);

        Assert.NotNull(endpoint);
        Assert.Null(error);
        Assert.Equal(host.Trim(), endpoint.Host);
    }

    [Theory]
    [InlineData("", 9760, BoardEndpointError.NoHost)]
    [InlineData("   ", 9760, BoardEndpointError.NoHost)]
    [InlineData(null, 9760, BoardEndpointError.NoHost)]
    [InlineData("192.168.1.50/24", 9760, BoardEndpointError.NotAnAddress)]
    [InlineData("http://192.168.1.50", 9760, BoardEndpointError.NotAnAddress)]
    [InlineData("192.168.1.50", 0, BoardEndpointError.BadPort)]
    [InlineData("192.168.1.50", 70000, BoardEndpointError.BadPort)]
    public void Should_RefuseWhatIsNoAddress(string? host, int port, BoardEndpointError reason)
    {
        Assert.Null(BoardEndpoint.TryCreate(host, port, out var error));
        Assert.Equal(reason, error);
    }

    [Fact]
    public void Should_RefuseAHostTooLongForDns()
    {
        Assert.Null(BoardEndpoint.TryCreate(new string('a', 254), 9760, out var error));
        Assert.Equal(BoardEndpointError.NotAnAddress, error);
    }

    [Fact]
    public async Task Should_MoveToTheNewBoardAtOnce()
    {
        await using var first = new Vm201Simulator();
        first.Start();
        await using var second = new Vm201Simulator();
        second.Start();
        await second.SetOutputsAsync(0x08);

        // The client's clock never moves, so no wait before a new attempt can pass: it moves at once or not at all.
        var client = Client(first.Port, new ManualTimeProvider());
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        await Wait.UntilAsync(() => client.State.IsConnected);

        client.SetEndpoint(new BoardEndpoint("127.0.0.1", second.Port));

        await Wait.UntilAsync(() => second.ConnectionCount == 1 && client.State.IsConnected && client.State.Outputs == 0x08);
        Assert.Equal(second.Port, client.Endpoint.Port);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    // Another board may be at the new address: the old one's state is forgotten at once, and reported so.
    [Fact]
    public async Task Should_ForgetTheOldBoardsState_WhenMovedToAnotherAddress()
    {
        await using var first = new Vm201Simulator();
        first.Start();
        await first.SetOutputsAsync(0x01);
        var client = Client(first.Port);
        var changes = new List<Vm201State>();
        client.StateChanged += (_, state) =>
        {
            lock (changes)
            {
                changes.Add(state);
            }
        };
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        await Wait.UntilAsync(() => client.State.IsConnected && client.State.Outputs == 0x01);

        client.SetEndpoint(new BoardEndpoint("127.0.0.1", 1));

        Assert.Equal(Vm201State.Initial, client.State);
        lock (changes)
        {
            Assert.Equal(Vm201State.Initial, changes[^1]);
        }

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    [Fact]
    public async Task Should_StopWaitingForAWrongAddress_WhenGivenTheRightOne()
    {
        await using var board = new Vm201Simulator();
        board.Start();
        var time = new ManualTimeProvider();
        var client = Client(port: 1, time);
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        // Let it fail twice so the wait grows: 1 s, then 2 s.
        await Wait.UntilAsync(() => time.Waits(TimeSpan.FromSeconds(1)));
        time.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => time.Waits(TimeSpan.FromSeconds(2)));

        // The clock doesn't move again: only a wait that ends at once lets it connect.
        client.SetEndpoint(new BoardEndpoint("127.0.0.1", board.Port));

        await Wait.UntilAsync(() => client.State.IsConnected);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    [Fact]
    public async Task Should_KeepTheConnection_WhenGivenTheSameAddress()
    {
        await using var board = new Vm201Simulator();
        board.Start();
        var client = Client(board.Port, new ManualTimeProvider());
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        await Wait.UntilAsync(() => client.State.IsConnected);

        // A status request after it reaches the board on the same connection: had the client moved, it would have
        // closed that one first. The clock never moves, so there is no keep-alive to stand in for it.
        client.SetEndpoint(new BoardEndpoint("127.0.0.1", board.Port));
        await client.RequestStatusAsync(Cancel);
        await Wait.UntilAsync(() => board.ReceivedCommands.Any(p => p.Command == Vm201Command.StatusRequest));

        Assert.Equal(1, board.ConnectionCount);
        Assert.True(client.State.IsConnected);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    // A client that has no state yet (e.g. the saved address set at start) reports no change when its address moves.
    [Fact]
    public void Should_ReportNoChange_WhenItKnowsNothingYet()
    {
        var client = Client(port: 9760);
        var changes = 0;
        client.StateChanged += (_, _) => changes++;

        client.SetEndpoint(new BoardEndpoint("127.0.0.1", 9761));

        Assert.Equal((0, Vm201State.Initial), (changes, client.State));
    }

    private static Vm201Client Client(int port, TimeProvider? time = null)
    {
        return new Vm201Client(
            Options.Create(new Vm201Options { Host = "127.0.0.1", Port = port }),
            time ?? TimeProvider.System,
            NullLogger<Vm201Client>.Instance);
    }
}
