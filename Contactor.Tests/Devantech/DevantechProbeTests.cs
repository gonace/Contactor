using System.Net;
using System.Net.Sockets;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Tests.Web;
using Contactor.Web.Features.Discovery;
using Microsoft.Extensions.Logging.Abstractions;

namespace Contactor.Tests.Devantech;

/// <summary>
/// "Find devices on the network" asks a Devantech board on its command port (<see cref="DevantechProbe"/>): against the
/// simulator, and against TCP servers of another kind. Its timeout is on a <see cref="ManualTimeProvider"/>: a server
/// that never answers only times out when the test moves the clock.
/// </summary>
public sealed class DevantechProbeTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Each model by its module id (0x10), with no password (0x7A answers FF): found as that model, with only those two
    // reads sent, and no relay switched.
    [Theory]
    [InlineData("devantech-eth002")]
    [InlineData("devantech-eth008")]
    [InlineData("devantech-eth1610")]
    [InlineData("devantech-eth1620")]
    [InlineData("devantech-eth484")]
    [InlineData("devantech-eth8020")]
    public async Task Should_FindEachModel_ByItsModuleId_WithOnlyTheReads(string id)
    {
        var model = DevantechModels.All.Single(m => m.Id == id);
        await using var board = Started(model);

        var probe = await AskAsync(board.Port, "");

        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, model), probe);
        Assert.Equal(["10", "7A"], board.ReceivedRequests);
        Assert.Equal(0UL, board.Relays);
    }

    // A board with a TCP password: locked (0x7A answers 00), so it needs one, and the search sends none, but has its
    // model from 0x10. With the right password it is found as its model, with a wrong one refused. A password the board
    // can't take (a space) is never sent. Nothing is switched.
    [Fact]
    public async Task Should_AskForThePassword_AndSendOnlyOneTyped()
    {
        await using var board = Started(DevantechModels.Eth484, "apple");

        var search = await AskAsync(board.Port, "");
        Assert.Equal(DeviceProbe.Password(given: false, model: DevantechModels.Eth484), search);
        Assert.Equal(["10", "7A"], board.ReceivedRequests);

        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, DevantechModels.Eth484), await AskAsync(board.Port, "apple"));
        Assert.Equal(DeviceProbe.Password(given: true, model: DevantechModels.Eth484), await AskAsync(board.Port, "pear"));
        Assert.Equal(DeviceProbe.Password(given: true, model: DevantechModels.Eth484), await AskAsync(board.Port, "app le"));

        Assert.Equal(["10", "7A", "10", "7A", DevantechTraceText.HiddenPassword, "10", "7A", DevantechTraceText.HiddenPassword, "10", "7A"], board.ReceivedRequests);
        Assert.Equal(0UL, board.Relays);
    }

    // Something else on the port: it closes at once, gives a module id of a board the app doesn't support (16, the
    // ETH-RLY16) or doesn't know, a short answer, more than the answer's length, a lock answer 7A can't have, or a
    // password answer that is neither 01 nor 02. None is a Devantech board the app can add, and none throws.
    [Theory]
    [InlineData("", "", "")]
    [InlineData("10 02 1C", "FF", "")]
    [InlineData("C8 02 1C", "FF", "")]
    [InlineData("13 !", "", "")]
    [InlineData("13 02 1C 00 00", "FF", "")]
    [InlineData("13 02 1C", "FF 00", "")]
    [InlineData("13 02 1C", "40", "")]
    [InlineData("13 02 1C", "00", "05")]
    public async Task Should_NotTakeAnotherDevice_ForADevantechBoard(string module, string unlock, string password)
    {
        await using var other = new ScriptedServer(command => command[0] switch
        {
            DevantechApi.GetModuleInfo => module,
            DevantechApi.GetUnlockTime => unlock,
            _ => password,
        });

        var probe = await AskAsync(other.Port, "apple");

        Assert.Equal(DeviceProbe.NotThisMake, probe);
    }

    // A server that takes the connection and never answers: no answer once the timeout passed on the clock, and nothing
    // more than 0x10 was sent. Nothing listening at all is no answer either.
    [Fact]
    public async Task Should_GiveNoAnswer_WhenNothingAnswersInTime()
    {
        await using var board = Started(DevantechModels.Eth008);
        board.NoAnswer = true;
        var time = new ManualTimeProvider();

        var asking = DevantechProbe.AskAsync(new BoardEndpoint("127.0.0.1", board.Port), "", time, DeviceSearch.RequestTimeout, Cancel);
        await BoardTestRig.WaitUntilAsync(() => board.ReceivedRequests.Count == 1 && time.Waits(DeviceSearch.RequestTimeout));
        Assert.False(asking.IsCompleted);
        time.Advance(DeviceSearch.RequestTimeout);

        Assert.Equal(DeviceProbe.NoAnswer, await asking);
        Assert.Equal(["10"], board.ReceivedRequests);
        Assert.Equal(0, time.PendingTimers);
    }

    private static Task<DeviceProbe> AskAsync(int port, string password)
    {
        return DevantechProbe.AskAsync(new BoardEndpoint("127.0.0.1", port), password, new ManualTimeProvider(), DeviceSearch.RequestTimeout, Cancel);
    }

    private static DevantechSimulator Started(BoardModel model, string? password = null)
    {
        var simulator = new DevantechSimulator(model, password, NullLogger.Instance);
        simulator.Start();
        return simulator;
    }

    /// <summary>
    /// A TCP server that answers each packet it gets with the hex bytes its script gives for it, and closes the
    /// connection when the script gives none, or after an answer that ends with "!".
    /// </summary>
    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ScriptedServer(Func<byte[], string> script)
        {
            _listener.Start();
            _loop = ServeAsync(script);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync(Func<byte[], string> script)
        {
            try
            {
                while (true)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = tcp.GetStream();
                    var buffer = new byte[256];
                    while (true)
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0 || script(buffer[..read]) is not { Length: > 0 } answer)
                        {
                            break;
                        }

                        await stream.WriteAsync(Convert.FromHexString(answer.Replace(" ", "", StringComparison.Ordinal).TrimEnd('!')), _stop.Token);
                        if (answer.EndsWith('!'))
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped.
            }
        }
    }
}
