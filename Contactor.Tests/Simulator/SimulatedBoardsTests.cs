using System.Net;
using System.Net.Sockets;
using Contactor.Boards;
using Contactor.Boards.Advantech;
using Contactor.Boards.Denkovi;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Boards.Waveshare;
using Contactor.Simulator;
using Contactor.Tests.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Simulator;

/// <summary>The boards running in the simulator, as the page adds, drives and removes them.</summary>
public sealed class SimulatedBoardsTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);

    // Every port FreePort has handed out in this test run, from any test.
    private static readonly HashSet<int> HandedOut = [];

    private readonly SimulatedBoards _boards = new(NullLoggerFactory.Instance, new FixedTimeProvider(Now), Options.Create(new SimulatorOptions()));

    public async ValueTask DisposeAsync()
    {
        await _boards.DisposeAsync();
    }

    [Fact]
    public void Should_RunSeveralBoards_EachOnItsOwnPort()
    {
        var (first, second) = (FreePort(), FreePort());

        Assert.Null(_boards.Add("vm201", second, null, null));
        Assert.Null(_boards.Add(" VM201 ", first, "john", "secret"));

        Assert.Equal(new[] { first, second }.Order(), _boards.Boards.Select(b => b.Board.Port));
        var withLogin = _boards.Boards.Single(b => b.Board.Port == first);
        Assert.Equal("john", withLogin.Username);
        Assert.True(withLogin.Board.HasLogin);
        Assert.Same(Vm201Model.Model, withLogin.Board.Model);
        Assert.False(withLogin.FromSettings);
    }

    [Fact]
    public void Should_RunAVm204_NextToAVm201()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        Assert.Null(_boards.Add("vm204", FreePort(), "admin", "VM204"));

        var vm204 = _boards.Boards.Single(b => b.Board.Model == Vm204Model.Model);
        Assert.True(vm204.Board.HasLogin);
        Assert.Equal("admin", vm204.Username);

        // Port 80 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8204, 80), (SimulatorCatalogue.Find("vm204")!.Port, Vm204Model.Model.DefaultPort));
        Assert.Equal(9760, SimulatorCatalogue.Find("vm201")!.Port);
    }

    [Fact]
    public void Should_RunAVm208_WithoutALogin()
    {
        Assert.Null(_boards.Add("vm208", FreePort(), "", ""));

        var vm208 = _boards.Boards.Single(b => b.Board.Model == Vm208Model.Model);
        Assert.False(vm208.Board.HasLogin);
        Assert.Null(vm208.Username);

        // Port 80 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8208, 80), (SimulatorCatalogue.Find("vm208")!.Port, Vm208Model.Model.DefaultPort));
    }

    [Theory]
    [InlineData("waveshare-8")]
    [InlineData("waveshare-8b")]
    [InlineData("waveshare-8c")]
    [InlineData("waveshare-16")]
    [InlineData("WAVESHARE-30 ")]
    public void Should_RunEachWaveshareModel_WithoutALogin(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));

        var board = Assert.Single(_boards.Boards).Board;
        Assert.IsType<WaveshareSimulator>(board);
        Assert.Equal(type.Trim().ToLowerInvariant(), board.Model.Id);
        Assert.False(board.HasLogin);
        Assert.Equal(4196, SimulatorCatalogue.Find(type)!.Port);
        Assert.Equal("The Waveshare board takes no login.", _boards.Add(type, FreePort(), "admin", "secret"));
    }

    [Theory]
    [InlineData("denkovi-smartden-ip-16r-mt")]
    [InlineData(" DENKOVI-SMARTDEN-IP-16R-MT ")]
    public void Should_RunTheSmartDen_WithoutALogin(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));

        var board = Assert.Single(_boards.Boards).Board;
        Assert.IsType<SmartDenSimulator>(board);
        Assert.Same(SmartDenModels.Ip16RMt, board.Model);
        Assert.False(board.HasLogin);

        // Port 502 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8502, 502), (SimulatorCatalogue.Find(type)!.Port, SmartDenModels.Ip16RMt.DefaultPort));
        Assert.Equal("The Denkovi board takes no login.", _boards.Add(type, FreePort(), "admin", "secret"));
    }

    [Theory]
    [InlineData("denkovi-daenetip2-v2-16")]
    [InlineData("denkovi-daenetip2-v2-8")]
    [InlineData(" DENKOVI-DAENETIP2-V2-2 ")]
    public void Should_RunEachDaenetIp2Kit_WithTheFactoryOrItsOwnCommunity(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        Assert.Null(_boards.Add(type, FreePort(), "", "apple"));

        var boards = _boards.Boards;
        Assert.All(boards, b => Assert.IsType<DaenetIp2Simulator>(b.Board));
        Assert.All(boards, b => Assert.Equal(type.Trim().ToLowerInvariant(), b.Board.Model.Id));
        Assert.All(boards, b => Assert.True(b.Board.HasLogin));

        // Port 161 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8161, 161), (SimulatorCatalogue.Find(type)!.Port, DaenetIp2Api.DefaultPort));
        Assert.Equal("The DAEnetIP2 v2 takes its read-write community as the password, no user name.", _boards.Add(type, FreePort(), "admin", "apple"));
        Assert.Equal("The password, the board's read-write community, must be 4 to 12 characters.", _boards.Add(type, FreePort(), "", "thirteen-char"));
        Assert.Equal("The password, the board's read-write community, must be 4 to 12 characters.", _boards.Add(type, FreePort(), "", "abc"));
    }

    [Theory]
    [InlineData("devantech-eth002")]
    [InlineData("devantech-eth008")]
    [InlineData("devantech-eth1610")]
    [InlineData("devantech-eth1620")]
    [InlineData("devantech-eth484")]
    [InlineData("DEVANTECH-ETH8020 ")]
    public void Should_RunEachDevantechModel_WithOrWithoutAPassword(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        Assert.Null(_boards.Add(type, FreePort(), "", "apple"));

        var boards = _boards.Boards;
        Assert.All(boards, b => Assert.IsType<DevantechSimulator>(b.Board));
        Assert.All(boards, b => Assert.Equal(type.Trim().ToLowerInvariant(), b.Board.Model.Id));
        Assert.Null(Assert.Single(boards, b => !b.Board.HasLogin).Username);
        Assert.Equal("", Assert.Single(boards, b => b.Board.HasLogin).Username);
        Assert.Equal(17494, SimulatorCatalogue.Find(type)!.Port);
        Assert.Equal("The Devantech board takes a password only, no user name.", _boards.Add(type, FreePort(), "admin", "apple"));
        Assert.Equal("The password can be at most 32 characters.", _boards.Add(type, FreePort(), "", new string('a', 33)));
    }

    [Theory]
    [InlineData("advantech-adam-6060")]
    [InlineData("advantech-adam-6066")]
    [InlineData("advantech-adam-6260")]
    public void Should_RunEachAdamModel_WithoutALogin(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));

        var board = Assert.Single(_boards.Boards).Board;
        Assert.IsType<AdamSimulator>(board);
        Assert.Equal(type, board.Model.Id);
        Assert.False(board.HasLogin);
        Assert.Equal((8502, 502), (SimulatorCatalogue.Find(type)!.Port, SimulatorCatalogue.Find(type)!.Model.DefaultPort));
        Assert.Equal("The ADAM module takes no login.", _boards.Add(type, FreePort(), "admin", "secret"));
    }

    [Theory]
    [InlineData("shelly-1", 1)]
    [InlineData("shelly-2", 2)]
    [InlineData("shelly-3", 3)]
    [InlineData(" SHELLY-4 ", 4)]
    public async Task Should_RunEachShellyEntry_WithOrWithoutAPassword(string type, int relays)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        Assert.Null(_boards.Add(type, FreePort(), "", "apple"));

        var boards = _boards.Boards;
        Assert.All(boards, b => Assert.IsType<ShellySimulator>(b.Board));
        Assert.All(boards, b => Assert.Equal(type.Trim().ToLowerInvariant(), b.Board.Model.Id));
        Assert.All(boards, b => Assert.Equal(relays, b.Board.Model.Capabilities.RelayCount));
        Assert.Null(Assert.Single(boards, b => !b.Board.HasLogin).Username);
        Assert.Equal("", Assert.Single(boards, b => b.Board.HasLogin).Username);

        // Port 80 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8180, 80), (SimulatorCatalogue.Find(type)!.Port, ShellyApi.DefaultPort));
        Assert.Equal("The Shelly takes a password only, no user name.", _boards.Add(type, FreePort(), "admin", "apple"));
        Assert.Equal("The password can be at most 128 characters.", _boards.Add(type, FreePort(), "", new string('a', 129)));

        // Each relay switched at the device, as a person on the simulator's page does.
        var board = boards[0];
        await board.SwitchRelayAsync(relays, turnOn: true);
        Assert.Equal(ChannelMask.Of(relays), board.Board.State.Relays);
    }

    [Theory]
    [InlineData("tasmota-1", 1)]
    [InlineData("tasmota-2", 2)]
    [InlineData("tasmota-3", 3)]
    [InlineData(" TASMOTA-4 ", 4)]
    public async Task Should_RunEachTasmotaEntry_WithOrWithoutAPassword(string type, int relays)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        Assert.Null(_boards.Add(type, FreePort(), "", "apple"));

        var boards = _boards.Boards;
        Assert.All(boards, b => Assert.IsType<TasmotaSimulator>(b.Board));
        Assert.All(boards, b => Assert.Equal(type.Trim().ToLowerInvariant(), b.Board.Model.Id));
        Assert.All(boards, b => Assert.Equal(relays, b.Board.Model.Capabilities.RelayCount));
        Assert.Null(Assert.Single(boards, b => !b.Board.HasLogin).Username);
        Assert.Equal("", Assert.Single(boards, b => b.Board.HasLogin).Username);

        // Port 80 needs rights a developer doesn't have; the page offers a free high port instead.
        Assert.Equal((8190, 80), (SimulatorCatalogue.Find(type)!.Port, TasmotaApi.DefaultPort));
        Assert.Equal("The Tasmota device takes a password only, no user name.", _boards.Add(type, FreePort(), "admin", "apple"));
        Assert.Equal("The password can be at most 32 characters.", _boards.Add(type, FreePort(), "", new string('a', 33)));

        // Each relay switched at the device, as a person on the simulator's page does.
        var board = boards[0];
        await board.SwitchRelayAsync(relays, turnOn: true);
        Assert.Equal(ChannelMask.Of(relays), board.Board.State.Relays);
    }

    [Theory]
    [InlineData("vm209", 9760, null, null, "Choose a model.")]
    [InlineData("vm208", 9760, "admin", "secret", "The VM208 takes no login.")]
    [InlineData("", 9760, null, null, "Choose a model.")]
    [InlineData("vm201", 0, null, null, "The port is a number from 1 to 65535.")]
    [InlineData("vm201", 65536, null, null, "The port is a number from 1 to 65535.")]
    [InlineData("vm201", 9760, "", "secret", "Write the user name too, or leave both empty.")]
    [InlineData("vm201", 9760, "johnathan", "secret", "The user name can be at most 8 characters on the relay board.")]
    [InlineData("vm204", 9760, "admin", "a&b", "The password can only contain letters a–z, digits and - . _ ~ ! $ ' ( ) * + , ; : @ on the relay board.")]
    public void Should_SaySo_ForABoardThatCannotRun(string type, int port, string? username, string? password, string message)
    {
        Assert.Equal(message, _boards.Add(type, port, username, password));
        Assert.Empty(_boards.Boards);
    }

    [Fact]
    public void Should_TakeALogin_WithAColonInTheUserNameAndThePassword()
    {
        // A VM204 user name may hold ':', so the page asks for the user name and the password apart.
        Assert.Null(_boards.Add("vm204", FreePort(), "ad:min", "p:w"));
        Assert.Null(_boards.Add("vm201", FreePort(), "john", ""));

        var vm204 = _boards.Boards.Single(b => b.Board.Model == Vm204Model.Model);
        Assert.Equal("ad:min", vm204.Username);
        Assert.True(vm204.Board.HasLogin);
        Assert.Equal("john", _boards.Boards.Single(b => b.Board.Model == Vm201Model.Model).Username);
    }

    [Fact]
    public void Should_SaySo_WhenThePortIsTaken()
    {
        var port = FreePort();
        Assert.Null(_boards.Add("vm201", port, null, null));
        Assert.Equal($"Port {port} is already used by another board here.", _boards.Add("vm201", port, null, null));

        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var taken = ((IPEndPoint)other.LocalEndpoint).Port;
        Assert.Equal($"Port {taken} is already in use on this computer.", _boards.Add("vm201", taken, null, null));
        Assert.Single(_boards.Boards);
    }

    [Fact]
    public async Task Should_FreeThePort_WhenABoardIsRemoved()
    {
        var port = FreePort();
        Assert.Null(_boards.Add("vm201", port, null, null));
        var changes = 0;
        _boards.Changed += (_, _) => changes++;

        await _boards.RemoveAsync(_boards.Boards.Single().Id);
        await _boards.RemoveAsync(12345);

        Assert.Empty(_boards.Boards);
        Assert.Equal(1, changes);
        Assert.Null(_boards.Add("vm201", port, null, null));
    }

    [Fact]
    public async Task Should_StartNothing_OnceStopped()
    {
        await _boards.DisposeAsync();

        Assert.Equal("The simulator is stopping.", _boards.Add("vm201", FreePort(), null, null));
    }

    [Fact]
    public async Task Should_LogWhatIsDoneAtTheBoard_AndLeaveTheKeepAliveOut()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        var board = _boards.Boards.Single();
        await using var client = await ConnectAsync(board.Board.Port);

        await board.SwitchRelayAsync(3, turnOn: true);
        await board.SetInputAsync(1, closed: true);
        await board.SetTimerAsync(2, turnOn: true);
        await board.SetTimerAsync(7, turnOn: true);
        await WaitUntilAsync(() => board.Traffic.Any(t => t.Text == "Status: relay 3 on · the board's timers on for relay 2 and 7 · input on"));

        // The request and the unchanged status it gets back. The channel names at login are routine too, so only a
        // count above theirs shows both were handled, before the traffic is cleared.
        var routine = board.HiddenRoutine;
        await client.Client.RequestStatusAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => board.HiddenRoutine >= routine + 2);

        var traffic = board.Traffic;
        Assert.Contains(traffic, t => t is { Kind: TrafficKind.AtBoard, Text: "Relay 3 switched on here" });
        Assert.Contains(traffic, t => t is { Kind: TrafficKind.AtBoard, Text: "Input 1 closed here" });
        Assert.Contains(traffic, t => t is { Kind: TrafficKind.AtBoard, Text: "The board's own timer for relay 7 turned on here" });
        Assert.Contains(traffic, t => t.Kind == TrafficKind.Connection && t.Text.StartsWith("The app connected from 127.0.0.1:", StringComparison.Ordinal));
        Assert.Contains(traffic, t => t is { Kind: TrafficKind.BoardToApp, Text: "Logged in" });
        Assert.DoesNotContain(traffic, t => t.Text == "Ask for status");
        Assert.True(traffic.Zip(traffic.Skip(1)).All(p => p.First.Id > p.Second.Id), "Newest first.");
        Assert.Equal(ChannelMask.Of(3), board.Board.State.Relays);
        Assert.Equal(ChannelMask.Of([2, 7]), ((ISimulatedBoardTimers)board.Board).Timers);

        board.ClearTraffic();
        Assert.Empty(board.Traffic);
        Assert.Equal(0, board.HiddenRoutine);
    }

    [Fact]
    public async Task Should_SetTheVm201sTimersOneRelayAtATime()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        var board = _boards.Boards.Single();
        var timers = (ISimulatedBoardTimers)board.Board;

        await board.SetTimerAsync(3, turnOn: true);
        await board.SetTimerAsync(5, turnOn: true);
        await board.SetTimerAsync(8, turnOn: true);
        await board.SetTimerAsync(5, turnOn: false);

        Assert.Equal(ChannelMask.Of([3, 8]), timers.Timers);
        Assert.Equal("The board's own timer for relay 5 turned off here", board.Traffic[0].Text);

        // What the page never offers changes nothing.
        var logged = board.Traffic.Count;
        await board.SetTimerAsync(0, turnOn: true);
        await board.SetTimerAsync(9, turnOn: true);
        Assert.Equal(ChannelMask.Of([3, 8]), timers.Timers);
        Assert.Equal(logged, board.Traffic.Count);
        // The board itself refuses it in the task it returns, not at once.
        var refused = timers.SetTimerAsync(9, turnOn: true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => refused);
    }

    // The Waveshare (B)'s relay modes, one relay at a time, as its own tool would set them; a relay in linkage mode then
    // follows its input.
    [Fact]
    public async Task Should_SetTheWavesharesRelayModesOneRelayAtATime()
    {
        Assert.Null(_boards.Add("waveshare-8b", FreePort(), null, null));
        var board = _boards.Boards.Single();
        var modes = (ISimulatedBoardRelayModes)board.Board;
        Assert.Equal(["normal", "linkage", "toggle", "edge"], modes.ModeNames);

        await board.SetModeAsync(3, 1);
        await board.SetModeAsync(5, 2);

        Assert.Equal([0, 0, 1, 0, 2, 0, 0, 0], modes.Modes);
        Assert.Equal("Relay 5 set to toggle mode here", board.Traffic[0].Text);

        // What the page never offers changes nothing.
        var logged = board.Traffic.Count;
        await board.SetModeAsync(0, 1);
        await board.SetModeAsync(9, 1);
        await board.SetModeAsync(2, 4);
        await board.SetModeAsync(2, -1);
        Assert.Equal([0, 0, 1, 0, 2, 0, 0, 0], modes.Modes);
        Assert.Equal(logged, board.Traffic.Count);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => modes.SetModeAsync(2, 4));

        // Linkage: the input switches the relay.
        await board.SetInputAsync(3, closed: true);
        Assert.True(board.Board.State.Relays.Contains(3));

        // A model without inputs has no modes to set.
        Assert.Null(_boards.Add("waveshare-8", FreePort(), null, null));
        Assert.Empty(((ISimulatedBoardRelayModes)_boards.Boards.Single(b => b.Board.Model.Id == "waveshare-8").Board).Modes);
    }

    [Fact]
    public async Task Should_SetTheVm204sAnalogInput_AndLogIt_OnlyWhenItChanges()
    {
        Assert.Null(_boards.Add("vm204", FreePort(), null, null));
        var board = _boards.Boards.Single();
        Assert.Equal([0], board.Board.State.Analog);

        await board.SetAnalogAsync(1, 512);
        await board.SetAnalogAsync(1, 512);

        Assert.Equal([512], board.Board.State.Analog);
        Assert.Equal("Analog input 1 set to 512 (3.30 V) here", Assert.Single(board.Traffic).Text);

        // What the page never offers changes nothing.
        await board.SetAnalogAsync(2, 100);
        await board.SetAnalogAsync(0, 100);
        await board.SetAnalogAsync(1, 1024);
        await board.SetAnalogAsync(1, -1);
        Assert.Equal([512], board.Board.State.Analog);
        Assert.Single(board.Traffic);

        await board.SetAnalogAsync(1, 1023);
        Assert.Equal("Analog input 1 set to 1023 (6.60 V) here", board.Traffic[0].Text);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => board.Board.SetAnalogAsync(1, 1024));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => board.Board.SetAnalogAsync(2, 0));
    }

    [Theory]
    [InlineData("devantech-eth1610", 16, "Analog input 16 set to 1023 (5.00 V) here")]
    [InlineData("devantech-eth1620", 16, "Analog input 16 set to 1023 (5.00 V) here")]
    [InlineData("devantech-eth484", 4, "Analog input 4 set to 1023 (3.30 V) here")]
    [InlineData("devantech-eth8020", 8, "Analog input 8 set to 1023 (5.00 V) here")]
    public async Task Should_SetTheDevantechAnalogInputs_AndLogIt_OnlyWhenItChanges(string type, int count, string text)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        var board = _boards.Boards.Single();
        Assert.Equal(new int[count], board.Board.State.Analog);

        await board.SetAnalogAsync(count, 1023);
        await board.SetAnalogAsync(count, 1023);
        await board.SetAnalogAsync(count + 1, 1);
        await board.SetAnalogAsync(1, 1024);

        Assert.Equal(1023, board.Board.State.Analog[count - 1]);
        Assert.Equal(text, Assert.Single(board.Traffic).Text);
    }

    [Theory]
    [InlineData("devantech-eth002")]
    [InlineData("devantech-eth008")]
    public async Task Should_HaveNoAnalogInputs_OnADevantechModelWithoutThem(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        var board = _boards.Boards.Single();

        await board.SetAnalogAsync(1, 10);

        Assert.Empty(board.Board.State.Analog);
        Assert.Empty(board.Traffic);
    }

    [Theory]
    [InlineData("denkovi-daenetip2-v2-16")]
    [InlineData("denkovi-daenetip2-v2-8")]
    [InlineData("denkovi-daenetip2-v2-2")]
    public async Task Should_SetTheDaenetIp2AnalogInputs_AndLogIt_OnlyWhenItChanges(string type)
    {
        Assert.Null(_boards.Add(type, FreePort(), null, null));
        var board = _boards.Boards.Single();
        Assert.Equal(new int[8], board.Board.State.Analog);

        await board.SetAnalogAsync(8, 1023);
        await board.SetAnalogAsync(8, 1023);
        await board.SetAnalogAsync(9, 1);
        await board.SetAnalogAsync(1, 1024);

        Assert.Equal(1023, board.Board.State.Analog[7]);
        Assert.Equal("Analog input 8 set to 1023 (3.30 V) here", Assert.Single(board.Traffic).Text);
    }

    [Fact]
    public async Task Should_HaveNoAnalogInputs_OnABoardWithoutThem()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        var board = _boards.Boards.Single();

        await board.SetAnalogAsync(1, 10);

        Assert.Empty(board.Board.State.Analog);
        Assert.Empty(board.Traffic);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => board.Board.SetAnalogAsync(1, 10));
    }

    [Fact]
    public async Task Should_KeepTheLatestHundredLines()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        var board = _boards.Boards.Single();

        for (var i = 0; i < RunningBoard.Capacity + 20; i++)
        {
            await board.SwitchRelayAsync(1, turnOn: i % 2 == 0);
        }

        Assert.Equal(RunningBoard.Capacity, board.Traffic.Count);
        Assert.Equal("Relay 1 switched off here", board.Traffic[0].Text);
    }

    [Fact]
    public async Task Should_IgnoreAButtonPressed_AfterTheBoardStopped()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        var board = _boards.Boards.Single();
        await _boards.RemoveAsync(board.Id);

        await board.SwitchRelayAsync(1, turnOn: true);
        await board.SetInputAsync(1, closed: true);
        await board.SetTimerAsync(1, turnOn: false);
    }

    [Fact]
    public async Task Should_StartTheBoardsFromTheSettings()
    {
        var port = FreePort();
        var options = new SimulatorOptions { Boards = [new SimulatorBoardOptions { Type = "vm201", Port = port, Username = "john", Password = "secret" }] };
        var service = new SimulatorHostedService(_boards, Options.Create(options));

        await service.StartAsync(TestContext.Current.CancellationToken);

        var board = Assert.Single(_boards.Boards);
        Assert.Equal((port, "john", true), (board.Board.Port, board.Username, board.FromSettings));
        await service.StopAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_boards.Boards);
    }

    [Fact]
    public async Task Should_KeepAColonInTheSettingsUserName()
    {
        var options = new SimulatorOptions { Boards = [new SimulatorBoardOptions { Type = "vm201", Port = FreePort(), Username = "ab:c", Password = "x" }] };
        var service = new SimulatorHostedService(_boards, Options.Create(options));

        await service.StartAsync(TestContext.Current.CancellationToken);

        var board = Assert.Single(_boards.Boards);
        Assert.Equal("ab:c", board.Username);
        await using var client = await ConnectAsync(board.Board.Port, "ab:c", "x");
        Assert.True(client.Client.State.IsConnected);
    }

    // Simulator:Boards:N:Name: a Tasmota answers it as its DeviceName, as when set at the device (the demo's plugs, Issue
    // #681); without one, the firmware's default.
    [Fact]
    public async Task Should_GiveATasmotaFromTheSettings_ItsName()
    {
        var (named, plain) = (FreePort(), FreePort());
        var options = new SimulatorOptions
        {
            Boards = [new SimulatorBoardOptions { Type = "tasmota-1", Port = named, Name = " Kitchen plug " }, new SimulatorBoardOptions { Type = "tasmota-1", Port = plain }],
        };
        var service = new SimulatorHostedService(_boards, Options.Create(options));

        await service.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal("Kitchen plug", Assert.IsType<TasmotaSimulator>(_boards.Boards.Single(b => b.Board.Port == named).Board).DeviceName);
        Assert.Equal("Tasmota", Assert.IsType<TasmotaSimulator>(_boards.Boards.Single(b => b.Board.Port == plain).Board).DeviceName);
    }

    [Fact]
    public async Task Should_RefuseABoard_OverTheLimit()
    {
        await using var boards = new SimulatedBoards(
            NullLoggerFactory.Instance, new FixedTimeProvider(Now), Options.Create(new SimulatorOptions { MaxBoards = 2 }));
        Assert.Null(boards.Add("vm201", FreePort(), null, null));
        Assert.Null(boards.Add("vm208", FreePort(), null, null));

        Assert.Equal("You can have at most 2 boards.", boards.Add("vm201", FreePort(), null, null));
        Assert.Equal(2, boards.Boards.Count);

        // Room again once one is removed.
        await boards.RemoveAsync(boards.Boards[0].Id);
        Assert.Null(boards.Add("vm201", FreePort(), null, null));
    }

    [Fact]
    public async Task Should_StartTheSettingsBoards_EvenOverTheLimit()
    {
        await using var boards = new SimulatedBoards(
            NullLoggerFactory.Instance, new FixedTimeProvider(Now), Options.Create(new SimulatorOptions { MaxBoards = 1 }));
        Assert.Null(boards.Add("vm201", FreePort(), null, null, fromSettings: true));
        Assert.Null(boards.Add("vm201", FreePort(), null, null, fromSettings: true));

        Assert.Equal("You can have at most 1 board.", boards.Add("vm201", FreePort(), null, null));
    }

    [Fact]
    public void Should_HaveNoLimit_WhenNoneIsSet()
    {
        for (var i = 0; i < 25; i++)
        {
            Assert.Null(_boards.Add("vm201", FreePort(), null, null));
        }

        Assert.Equal(25, _boards.Boards.Count);
    }

    // Simulator:MaxBoards reaches the boards the page adds: the demo's bound per visitor (Issue #60).
    [Fact]
    public async Task Should_TakeTheBoardLimit_FromTheSettings()
    {
        await using var app = new WebApplicationFactory<Contactor.Simulator.Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.UseSetting("Simulator:Boards:0:Type", "vm201");
            builder.UseSetting("Simulator:Boards:0:Port", FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Simulator:MaxBoards", "2");
        });
        using var http = app.CreateClient();
        var boards = app.Services.GetRequiredService<SimulatedBoards>();

        Assert.Null(boards.Add("vm201", FreePort(), "", ""));
        Assert.Equal("You can have at most 2 boards.", boards.Add("vm201", FreePort(), "", ""));
    }

    // Started through Main itself, with the simulator's name for its static files. Through WebApplicationFactory, Main
    // starts the host on its own thread: when that start fails and disposes the host before the factory starts it too,
    // the factory throws ObjectDisposedException instead. The board in the settings is of no known model, so a check
    // that let the limit through fails at once instead of running.
    [Fact]
    public void Should_RefuseToStart_OnABoardLimitBelowOne()
    {
        string[] args =
        [
            "--applicationName=Contactor.Simulator",
            "--urls=http://127.0.0.1:0",
            "--Logging:LogLevel:Default=None",
            "--Simulator:MaxBoards=0",
            "--Simulator:Boards:0:Type=none",
            "--Simulator:Boards:0:Port=1",
        ];

        var error = Assert.Throws<OptionsValidationException>(() => Contactor.Simulator.Program.Main(args));

        Assert.Contains("Simulator:MaxBoards", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Should_TakeAnEmptyPassword_FromThePage()
    {
        Assert.Null(_boards.Add("vm201", FreePort(), "john", ""));

        Assert.Equal("john", Assert.Single(_boards.Boards).Username);
    }

    [Fact]
    public async Task Should_RefuseToStart_WhenABoardInTheSettingsCannotRun()
    {
        var options = new SimulatorOptions { Boards = [new SimulatorBoardOptions { Type = "vm209", Port = FreePort() }] };
        var service = new SimulatorHostedService(_boards, Options.Create(options));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(TestContext.Current.CancellationToken));

        Assert.EndsWith("Choose a model.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Should_HandOutEachFreePortOnce()
    {
        var ports = Enumerable.Range(0, 200).Select(_ => FreePort()).ToList();

        Assert.Equal(ports.Count, ports.Distinct().Count());
    }

    [Fact]
    public void Should_StartOneVm201OnItsOwnPort_WhenTheSettingsNameNone()
    {
        var board = Assert.Single(SimulatorHostedService.DefaultBoards);

        Assert.Equal(("vm201", Vm201Model.DefaultPort, "", ""), (board.Type, board.Port, board.Username, board.Password));
    }

    // The page's one switch for a hung board is the VM201's own: a half-open socket.
    [Fact]
    public async Task Should_HangTheVm201_ThroughTheCommonSwitch()
    {
        await using var vm201 = new Vm201Simulator();
        var hung = (ISimulatedBoardNoAnswer)vm201;

        hung.NoAnswer = true;
        Assert.True(vm201.Unresponsive);

        vm201.Unresponsive = false;
        Assert.False(hung.NoAnswer);
    }

    /// <summary>
    /// A port nothing listens on, never one handed out before in this test run: the system can give the same free port
    /// twice in a row, and a test that adds two boards would then see its second refused as taken.
    /// </summary>
    internal static int FreePort()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            lock (HandedOut)
            {
                if (HandedOut.Add(port))
                {
                    return port;
                }
            }
        }
    }

    private static async Task<ConnectedClient> ConnectAsync(int port, string username = "", string password = "")
    {
        // No keep-alive while a test runs: it would add routine lines the test doesn't wait for.
        var options = new Vm201Options { Host = "127.0.0.1", Port = port, Username = username, Password = password, KeepAliveSeconds = 3600 };
        var client = new Vm201Client(Options.Create(options), TimeProvider.System, NullLogger<Vm201Client>.Instance);
        var stop = new CancellationTokenSource();
        var run = client.RunAsync(stop.Token);
        await WaitUntilAsync(() => client.State.IsConnected);
        return new ConnectedClient(client, stop, run);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The condition was not met in time.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private sealed record ConnectedClient(Vm201Client Client, CancellationTokenSource Stop, Task Run) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Stop.CancelAsync();
            await Run;
            Stop.Dispose();
        }
    }
}
