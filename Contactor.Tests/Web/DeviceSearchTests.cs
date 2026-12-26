using System.Net;
using System.Net.Sockets;
using System.Text;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Demo;
using Contactor.Simulator;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Discovery;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Web;

/// <summary>
/// "Find devices on the network" (<see cref="DeviceSearch"/>) against the Tasmota, Shelly, VM208 and Devantech simulators and
/// against servers of another kind, each at an address of the network searched that the test points at 127.0.0.1. Every request's
/// timeout is on a <see cref="ManualTimeProvider"/>: an address that never answers only times out when the test moves
/// the clock.
/// </summary>
public sealed class DeviceSearchTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // A Tasmota with its own name and two relays, and a Shelly with one: each found with its model and its own name, the
    // Shelly also with its device id; and only the reads were sent: Status and State, Shelly.GetDeviceInfo,
    // Shelly.GetStatus and Sys.GetConfig (the Shelly also got the Tasmota's GET /cm, which it doesn't have), never a
    // password.
    [Fact]
    public async Task Should_FindATasmotaAndAShelly_WithOnlyTheirReads()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.TwoRelays) { DeviceName = "Kitchen plug" };
        tasmota.Start();
        await using var shelly = new ShellySimulator(ShellyModels.OneRelay) { DeviceName = " Garage\u202E heater " };
        shelly.Start();
        using var search = NewSearch(out _);

        var (found, updates) = await SearchAsync(search, [At(10, tasmota.Port), At(11, shelly.Port)]);

        Assert.Equal(2, found.Count);
        var plug = Assert.Single(found, d => d.Make == DeviceMake.Tasmota);
        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, TasmotaModels.TwoRelays, "Kitchen plug"), plug.Probe);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), plug.Where.Address);
        var switchBox = Assert.Single(found, d => d.Make == DeviceMake.Shelly);
        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, ShellyModels.OneRelay, "Garage heater", shelly.DeviceId), switchBox.Probe);
        Assert.False(switchBox.NeedsPassword);
        Assert.Equal([1, 2], updates.Select(u => u.Asked).Order());
        Assert.All(updates, u => Assert.Equal(2, u.Total));

        Assert.Equal([TasmotaApi.StatusCommand, TasmotaApi.State], tasmota.Received);
        Assert.Equal(["?", ShellyApi.GetDeviceInfo, ShellyApi.GetStatus, ShellyApi.SysGetConfig], shelly.Received);
        Assert.Equal(0, shelly.ChallengeCount);
        Assert.Equal((byte)0, tasmota.Relays);
    }

    // A device with a password is listed as needing one: only the read that answers without it went (Shelly), or the
    // first read, which the device refused with its own warning (Tasmota). No password is ever sent.
    [Fact]
    public async Task Should_ListADeviceWithAPassword_AsNeedingOne_WithoutSendingAny()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay, "joker", NullLogger.Instance);
        tasmota.Start();
        await using var shelly = new ShellySimulator(ShellyModels.TwoRelays, "secret", NullLogger.Instance);
        shelly.Start();
        using var search = NewSearch(out _);

        var (found, _) = await SearchAsync(search, [At(10, tasmota.Port), At(11, shelly.Port)]);

        Assert.Equal(
            [(DeviceMake.Tasmota, DeviceProbeOutcome.PasswordNeeded, null), (DeviceMake.Shelly, DeviceProbeOutcome.PasswordNeeded, shelly.DeviceId)],
            found.OrderBy(d => d.Make).Select(d => (d.Make, d.Probe.Outcome, d.Probe.Id)));
        Assert.All(found, d => Assert.True(d.NeedsPassword));
        Assert.All(found, d => Assert.Null(d.Probe.Model));
        Assert.Equal([TasmotaApi.StatusCommand], tasmota.Received);
        Assert.Equal(["?", ShellyApi.GetDeviceInfo], shelly.Received);
        Assert.Equal(0, shelly.ChallengeCount);
    }

    // Tasmota's 401 body names the user and password in the firmware's language (D_NEED_USER_AND_PASSWORD); its key
    // never changes (D_RSLT_WARNING). The body HandleHttpCommand sends at v16.0.0 (en_GB.h), byte for byte, and in
    // another language; another JSON or no JSON isn't it.
    [Fact]
    public void Should_KnowTasmotasPasswordWarning_InAnyLanguage()
    {
        Assert.True(TasmotaJson.IsPasswordWarning("{\"WARNING\":\"Need user=<username>&password=<password>\"}"u8));
        Assert.True(TasmotaJson.IsPasswordWarning("{\"WARNING\":\"Benötige user=<username>&password=<password>\"}"u8));
        Assert.False(TasmotaJson.IsPasswordWarning("{\"WARNING\":\"x\",\"Other\":1}"u8));
        Assert.False(TasmotaJson.IsPasswordWarning("{\"error\":\"unauthorized\"}"u8));
        Assert.False(TasmotaJson.IsPasswordWarning("Unauthorized"u8));
    }

    // The simulator's Status answer as CmndStatus builds it at v16.0.0 without a value (support_command.ino, with the
    // names of i18n.h and the defaults of my_user_config.h and settings.ino), byte for byte, and the name read from it.
    [Fact]
    public async Task Should_AnswerStatus_AsTheFirmwareBuildsIt()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.TwoRelays);
        tasmota.Start();
        await tasmota.SwitchRelayAsync(1, true);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{tasmota.Port}/cm?cmnd=Status");
        request.Headers.Referrer = new Uri("http://127.0.0.1/");
        using var response = await http.SendAsync(request, Cancel);
        var body = await response.Content.ReadAsStringAsync(Cancel);

        const string expected = "{\"Status\":{\"Module\":0,\"DeviceName\":\"Tasmota\",\"FriendlyName\":[\"Tasmota\",\"Tasmota2\"],"
            + "\"Topic\":\"tasmota_5A1B2C\",\"ButtonTopic\":\"0\",\"Power\":\"01\",\"PowerLock\":\"00\",\"PowerOnState\":3,"
            + "\"LedState\":1,\"LedMask\":\"FFFF\",\"SaveData\":1,\"SaveState\":1,\"SwitchTopic\":\"0\","
            + "\"SwitchMode\":[0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],"
            + "\"ButtonRetain\":0,\"SwitchRetain\":0,\"SensorRetain\":0,\"PowerRetain\":0,\"InfoRetain\":0,\"StateRetain\":0,\"StatusRetain\":0}}";
        Assert.Equal(expected, body);
        Assert.Equal("Tasmota", TasmotaJson.ReadDeviceName(Encoding.UTF8.GetBytes(body)));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadDeviceName("{\"Command\":\"Unknown\",\"Input\":\"STATUS\"}"u8));
    }

    // The docs' own Shelly.GetDeviceInfo answer ("Shelly", the /shelly example), byte for byte: a device that asks for a
    // password (auth_en true).
    [Fact]
    public void Should_ReadWhetherAShellyAsksForAPassword_FromTheDocsExample()
    {
        const string docs = """
            {
              "id": "shellypro4pm-f008d1d8b8b8",
              "mac": "F008D1D8B8B8",
              "model": "SPSW-004PE16EU",
              "gen": 2,
              "fw_id": "20210720-153353/0.6.7-gc36674b",
              "ver": "0.6.7",
              "app": "FourPro",
              "auth_en": true,
              "auth_domain": "shellypro4pm-f008d1d8b8b8"
            }
            """;
        using var document = System.Text.Json.JsonDocument.Parse(docs);

        Assert.True(ShellyJson.ReadAuthEnabled(document.RootElement));
        Assert.Equal("shellypro4pm-f008d1d8b8b8", ShellyJson.ReadDeviceInfo(document.RootElement).Id);
        using var none = System.Text.Json.JsonDocument.Parse("{\"id\":\"x\",\"auth_en\":false}");
        Assert.False(ShellyJson.ReadAuthEnabled(none.RootElement));
    }

    // The docs' own Sys.GetConfig answer ("Sys", the Sys.GetConfig example), byte for byte: a device without a name of its
    // own ("name": null), which keeps its model's name. The simulator answers the same members in the same order.
    [Fact]
    public async Task Should_ReadAShellysName_FromSysGetConfig_AsTheDocsShowIt()
    {
        const string docs = """
            {
              "device": {
                "name": null,
                "mac": "A8032AB636EC",
                "fw_id": "20220527-091739/0.10.2-beta4-gecc3a61",
                "eco_mode": false,
                "profile": "cover",
                "discoverable": false,
                "tls_check_cert_validity_time": true,
                "enhanced_security": false
              },
              "location": {
                "tz": "Europe/Sofia",
                "lat": 42.6534,
                "lon": 23.31119
              },
              "debug": {
                "mqtt": {
                  "enable": false
                },
                "websocket": {
                  "enable": false
                },
                "udp": {
                  "addr": null
                }
              },
              "ui_data": {},
              "rpc_udp": {
                "dst_addr": null,
                "listen_port": null
              },
              "sntp": {
                "server": "time.google.com"
              },
              "cfg_rev": 10
            }
            """;
        using var document = System.Text.Json.JsonDocument.Parse(docs);
        Assert.Null(ShellyJson.ReadDeviceName(document.RootElement));
        using var named = System.Text.Json.JsonDocument.Parse(docs.Replace("\"name\": null", "\"name\": \"Workshop fans\"", StringComparison.Ordinal));
        Assert.Equal("Workshop fans", ShellyJson.ReadDeviceName(named.RootElement));
        using var odd = System.Text.Json.JsonDocument.Parse("{\"device\":{\"name\":5}}");
        Assert.Null(ShellyJson.ReadDeviceName(odd.RootElement));

        await using var shelly = new ShellySimulator(ShellyModels.OneRelay) { DeviceName = "Workshop fans" };
        shelly.Start();
        using var http = new HttpClient();
        using var response = await http.PostAsync($"http://127.0.0.1:{shelly.Port}/rpc", new StringContent("{\"id\":1,\"method\":\"Sys.GetConfig\"}"), Cancel);
        using var answer = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        var result = answer.RootElement.GetProperty("result");
        Assert.Equal(["device", "location", "debug", "ui_data", "rpc_udp", "sntp", "cfg_rev"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            ["name", "mac", "fw_id", "eco_mode", "discoverable", "tls_check_cert_validity_time", "enhanced_security"],
            result.GetProperty("device").EnumerateObject().Select(p => p.Name));
        Assert.Equal("Workshop fans", ShellyJson.ReadDeviceName(result));
    }

    // An address where something answers that isn't a Tasmota or a Shelly: a web server with no such page (404), an
    // answer that isn't JSON, one with a 401 of another kind, and one longer than the clients read. None is a device.
    [Fact]
    public async Task Should_FindNothing_WhereAnotherServerOrAnUnreadableAnswerIs()
    {
        await using var notFound = FakeServer.Start(HttpStatusCode.NotFound, "Not found"u8.ToArray());
        await using var notJson = FakeServer.Start(HttpStatusCode.OK, "<html>Router</html>"u8.ToArray());
        await using var otherLogin = FakeServer.Start(HttpStatusCode.Unauthorized, "{\"error\":\"login\"}"u8.ToArray());
        await using var huge = FakeServer.Start(HttpStatusCode.OK, Encoding.ASCII.GetBytes("{\"Status\":{\"DeviceName\":\"" + new string('x', ShellyApi.MaxResponseBytes) + "\"}}"));
        using var search = NewSearch(out _);

        var (found, updates) = await SearchAsync(search, [At(10, notFound.Port), At(11, notJson.Port), At(12, otherLogin.Port), At(13, huge.Port)]);

        Assert.Empty(found);
        Assert.Equal(4, updates.Count);
        Assert.All(updates, u => Assert.Null(u.Found));

        // Each was asked as a Tasmota, then as a Shelly and as a VM208, since something answered.
        Assert.All([notFound, notJson, otherLogin, huge], s => Assert.Equal(3, s.Requests));
    }

    // A VM208 among a Tasmota, a Shelly and a web server with other JSON: found with its model and no name of its own
    // (its status names only its relays), never as needing a password. It got the Tasmota's and the Shelly's requests,
    // which it has no route for, then one status read with exactly the two parameters the firmware reads by position.
    [Fact]
    public async Task Should_FindAVm208_AmongOtherDevices_WithOneStatusRead()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay);
        tasmota.Start();
        await using var shelly = new ShellySimulator(ShellyModels.OneRelay);
        shelly.Start();
        await using var vm208 = new Vm208Simulator();
        vm208.Start();
        await using var other = FakeServer.Start(HttpStatusCode.OK, "{\"Status\":{\"Power\":1}}"u8.ToArray());
        using var search = NewSearch(out _);

        var (found, _) = await SearchAsync(search, [At(10, tasmota.Port), At(11, shelly.Port), At(12, vm208.Port), At(13, other.Port)]);

        Assert.Equal([DeviceMake.Tasmota, DeviceMake.Shelly, DeviceMake.Vm208], found.Select(d => d.Make).Order());
        var board = Assert.Single(found, d => d.Make == DeviceMake.Vm208);
        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, Vm208Model.Model), board.Probe);
        Assert.Equal((IPAddress.Parse("192.168.1.12"), false), (board.Where.Address, board.NeedsPassword));
        Assert.Equal(3, vm208.ReceivedRequests.Count);
        Assert.StartsWith("GET /cm?", vm208.ReceivedRequests[0], StringComparison.Ordinal);
        Assert.StartsWith("POST /rpc", vm208.ReceivedRequests[1], StringComparison.Ordinal);
        Assert.Equal("GET /status?interface=-1&socket=0", vm208.ReceivedRequests[2]);
        Assert.Equal((byte)0, vm208.Relays);
        Assert.Equal(3, other.Requests);

        // Found devices of the other makes aren't asked as a VM208.
        Assert.Equal([TasmotaApi.StatusCommand, TasmotaApi.State], tasmota.Received);
        Assert.Equal(["?", ShellyApi.GetDeviceInfo, ShellyApi.GetStatus, ShellyApi.SysGetConfig], shelly.Received);
    }

    // A Devantech board among a Tasmota and a web server of another kind, one locked with a password: each found on its
    // command port as its model, the locked one too, as needing a password, with only 0x10 and 0x7A sent. The Devantech
    // boards have no web server here (their addresses' port 80 closes at once), and are found all the same.
    [Fact]
    public async Task Should_FindDevantechBoards_OnTheirCommandPort_AmongOtherDevices()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay);
        tasmota.Start();
        await using var board = new DevantechSimulator(DevantechModels.Eth008);
        board.Start();
        await using var locked = new DevantechSimulator(DevantechModels.Eth8020, "apple", NullLogger.Instance);
        locked.Start();
        await using var other = FakeServer.Start(HttpStatusCode.OK, "{\"Status\":{\"Power\":1}}"u8.ToArray());
        using var search = NewSearch(out _);

        var (found, _) = await SearchAsync(search, [At(10, tasmota.Port), At(11, ClosingPort.Port, board.Port), At(12, ClosingPort.Port, locked.Port), At(13, other.Port)]);

        Assert.Equal([DeviceMake.Tasmota, DeviceMake.Devantech, DeviceMake.Devantech], found.Select(d => d.Make).Order());
        var devantech = found.Where(d => d.Make == DeviceMake.Devantech).OrderBy(d => d.Where.Address.GetAddressBytes()[3]).ToList();
        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, DevantechModels.Eth008), devantech[0].Probe);
        Assert.Equal(new BoardEndpoint("127.0.0.1", board.Port), devantech[0].Endpoint);
        Assert.Equal(DeviceProbe.Password(given: false, model: DevantechModels.Eth8020), devantech[1].Probe);
        Assert.True(devantech[1].NeedsPassword);
        Assert.Equal(new BoardEndpoint("127.0.0.1", locked.Port), devantech[1].Endpoint);
        Assert.Equal(["10", "7A"], board.ReceivedRequests);
        Assert.Equal(["10", "7A"], locked.ReceivedRequests);
        Assert.Equal((0UL, 0UL), (board.Relays, locked.Relays));
        Assert.Equal([TasmotaApi.StatusCommand, TasmotaApi.State], tasmota.Received);
        Assert.Equal(new BoardEndpoint("127.0.0.1", tasmota.Port), found.Single(d => d.Make == DeviceMake.Tasmota).Endpoint);
    }

    // The command port is asked at the same time as the web server, and the first to find a device stops the other: a
    // Devantech board is found while its web server still hasn't answered, and a Tasmota while its command port still
    // hasn't, both before any timeout on the clock.
    [Fact]
    public async Task Should_AskTheCommandPort_AtTheSameTimeAsTheWebServer()
    {
        await using var silentWeb = new TasmotaSimulator(TasmotaModels.OneRelay) { NoAnswer = true };
        silentWeb.Start();
        await using var board = new DevantechSimulator(DevantechModels.Eth002);
        board.Start();
        await using var tasmota = new TasmotaSimulator(TasmotaModels.TwoRelays);
        tasmota.Start();
        await using var silentBoard = new DevantechSimulator(DevantechModels.Eth008) { NoAnswer = true };
        silentBoard.Start();
        using var search = NewSearch(out var time);

        var (found, _) = await SearchAsync(search, [At(10, silentWeb.Port, board.Port), At(11, tasmota.Port, silentBoard.Port)]);

        Assert.Equal(
            [(DeviceMake.Devantech, (BoardModel?)DevantechModels.Eth002), (DeviceMake.Tasmota, TasmotaModels.TwoRelays)],
            found.OrderBy(d => d.Where.Address.GetAddressBytes()[3]).Select(d => (d.Make, d.Probe.Model)));
        Assert.Equal(0, time.PendingTimers);
    }

    // The VM208's probe alone sends nothing but its one GET, and doesn't take a Tasmota or a Shelly for a VM208.
    [Fact]
    public async Task Should_AskAVm208_WithItsStatusOnly_AndNotTakeAnotherDeviceForOne()
    {
        await using var vm208 = new Vm208Simulator();
        vm208.Start();
        await vm208.SwitchRelayAsync(2, true);
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay);
        tasmota.Start();
        await using var shelly = new ShellySimulator(ShellyModels.OneRelay);
        shelly.Start();
        using var http = DeviceProbe.NewHttpClient();
        var time = new ManualTimeProvider();

        var found = await Vm208Probe.AskAsync(http, new BoardEndpoint("127.0.0.1", vm208.Port), time, DeviceSearch.RequestTimeout, Cancel);
        var notTasmota = await Vm208Probe.AskAsync(http, new BoardEndpoint("127.0.0.1", tasmota.Port), time, DeviceSearch.RequestTimeout, Cancel);
        var notShelly = await Vm208Probe.AskAsync(http, new BoardEndpoint("127.0.0.1", shelly.Port), time, DeviceSearch.RequestTimeout, Cancel);

        Assert.Equal(new DeviceProbe(DeviceProbeOutcome.Found, Vm208Model.Model), found);
        Assert.Equal(["GET /status?interface=-1&socket=0"], vm208.ReceivedRequests);
        Assert.Equal((byte)0b10, vm208.Relays);
        Assert.Equal(DeviceProbe.NotThisMake, notTasmota);
        Assert.Equal(DeviceProbe.NotThisMake, notShelly);
    }

    // Answers that aren't a VM208's status: other JSON, the busy answer (another server could give it too), three
    // relays, a state that isn't true or false, no input, broken JSON, not JSON, a VM208 status with another HTTP status,
    // and one longer than the client reads. None is a VM208, and none throws.
    [Theory]
    [InlineData(200, "{\"Status\":{}}")]
    [InlineData(200, "{\"Channels\":[]}")]
    [InlineData(200, "{\"Channels\":[{\"state\":true},{\"state\":false},{\"state\":false}],\"input\":false}")]
    [InlineData(200, "{\"Channels\":[{\"state\":1},{\"state\":false},{\"state\":false},{\"state\":false}],\"input\":false}")]
    [InlineData(200, "{\"Channels\":[{\"state\":true},{\"state\":false},{\"state\":false},{\"state\":false}]}")]
    [InlineData(200, "{\"Channels\":[{\"state\":true},{\"state\":false}")]
    [InlineData(200, "<html>Router</html>")]
    [InlineData(404, "{\"Channels\":[{\"state\":true},{\"state\":false},{\"state\":false},{\"state\":false}],\"input\":false}")]
    [InlineData(200, "huge")]
    public async Task Should_NotTakeAnAnswer_ForAVm208_UnlessItIsItsStatus(int status, string body)
    {
        var bytes = body == "huge"
            ? Encoding.UTF8.GetBytes(Vm208Json.WriteStatus(new Vm208Status(0, false, 0), [new string('x', Vm208Api.MaxResponseBytes), "b", "c", "d"]))
            : Encoding.UTF8.GetBytes(body);
        await using var server = FakeServer.Start((HttpStatusCode)status, bytes);
        using var http = DeviceProbe.NewHttpClient();

        var probe = await Vm208Probe.AskAsync(http, new BoardEndpoint("127.0.0.1", server.Port), new ManualTimeProvider(), DeviceSearch.RequestTimeout, Cancel);

        Assert.Equal(DeviceProbe.NotThisMake, probe);
        Assert.Equal(1, server.Requests);
    }

    // An address that takes the request and never answers: the search waits for the request's timeout on its clock, then
    // goes on with nothing found there, and doesn't ask it as a Shelly.
    [Fact]
    public async Task Should_GoOn_WhenAnAddressNeverAnswers()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay) { NoAnswer = true };
        tasmota.Start();
        using var search = NewSearch(out var time);

        var searching = SearchAsync(search, [At(10, tasmota.Port)]);
        await BoardTestRig.WaitUntilAsync(() => time.Waits(DeviceSearch.RequestTimeout));
        Assert.False(searching.IsCompleted);
        time.Advance(DeviceSearch.RequestTimeout);
        var (found, updates) = await searching;

        Assert.Empty(found);
        Assert.Equal(1, Assert.Single(updates).Asked);
        Assert.Equal(0, time.PendingTimers);
    }

    // "Stop", or the page closed: the search ends at once, before any timeout, and reports nothing more.
    [Fact]
    public async Task Should_End_AtOnce_WhenStopped()
    {
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay) { NoAnswer = true };
        tasmota.Start();
        using var search = NewSearch(out var time);
        using var stop = new CancellationTokenSource();
        List<SearchUpdate> updates = [];

        var searching = search.SearchAsync([At(10, tasmota.Port)], updates.Add, stop.Token);
        await BoardTestRig.WaitUntilAsync(() => time.Waits(DeviceSearch.RequestTimeout));
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => searching);
        Assert.Empty(updates);
    }

    // An address whose probe throws something it didn't expect (here an ArgumentNullException, from an address with no
    // web server endpoint) counts as nothing found, and the search goes on: the devices at the other addresses are found
    // and every address is counted (Issue #750).
    [Fact]
    public async Task Should_GoOn_WhenOneAddressThrowsSomethingUnexpected()
    {
        await using var first = new TasmotaSimulator(TasmotaModels.OneRelay);
        first.Start();
        await using var second = new TasmotaSimulator(TasmotaModels.TwoRelays);
        second.Start();
        using var search = NewSearch(out _);
        var broken = new SearchAddress(IPAddress.Parse("192.168.1.11"), null!, new BoardEndpoint("127.0.0.1", ClosingPort.Port));

        var (found, updates) = await SearchAsync(search, [At(10, first.Port), broken, At(12, second.Port)]);

        Assert.Equal([TasmotaModels.OneRelay, TasmotaModels.TwoRelays], found.OrderBy(d => d.Where.Address.GetAddressBytes()[3]).Select(d => d.Probe.Model));
        Assert.Equal([1, 2, 3], updates.Select(u => u.Asked));
        Assert.Equal((0, 0), (search.Asking, search.Waiting));
    }

    // The addresses of one /24, .1 to .254, without the boards saved and the machine's own; and only up to 32 at a time.
    [Fact]
    public void Should_AskEveryAddressOfTheNetwork_ButTheSkippedOnes()
    {
        var addresses = DeviceSearch.Addresses(new SearchNetwork(192, 168, 1), [IPAddress.Parse("192.168.1.50"), IPAddress.Parse("::ffff:192.168.1.7"), IPAddress.Parse("10.0.0.5")]);

        Assert.Equal(252, addresses.Count);
        Assert.Equal("192.168.1.1", addresses[0].Address.ToString());
        Assert.Equal(new BoardEndpoint("192.168.1.254", 80), addresses[^1].Endpoint);
        Assert.Equal(new BoardEndpoint("192.168.1.254", DevantechApi.DefaultPort), addresses[^1].Tcp);
        Assert.DoesNotContain(addresses, a => a.Address.ToString() is "192.168.1.50" or "192.168.1.7" or "192.168.1.0" or "192.168.1.255");
        Assert.Equal(32, DeviceSearch.MaxAtOnce);
    }

    // Where the app may use only one host's ports (Boards:OnlyHost and Boards:OnlyPorts, the public demo), the search asks
    // that host at those ports and nothing else: no network, no other host, no port outside, and not the boards saved
    // there.
    [Fact]
    public void Should_AskOnlyTheAllowedPorts_WhereTheAppMayUseOnlySome()
    {
        var limit = Limit("127.0.0.1", "10000-10020");

        var addresses = DeviceSearch.LimitedAddresses(limit, [new BoardEndpoint("127.0.0.1", 10000), new BoardEndpoint("127.0.0.1", 10005), new BoardEndpoint("localhost", 10006)]);

        Assert.Equal([.. Enumerable.Range(10001, 20).Where(p => p != 10005)], addresses.Select(a => a.Endpoint.Port));
        Assert.All(addresses, a => Assert.Equal(("127.0.0.1", IPAddress.Loopback), (a.Endpoint.Host, a.Address)));
        Assert.All(addresses, a => Assert.True(limit.Allows(a.Endpoint)));
        Assert.All(addresses, a => Assert.Equal(a.Endpoint, a.Tcp));
    }

    [Fact]
    public void Should_AskAtMostMaxPorts_WhereTheAppMayUseMore()
    {
        Assert.Equal(DeviceSearch.MaxPorts, DeviceSearch.LimitedAddresses(Limit("127.0.0.1", "1-65535"), []).Count);
    }

    [Fact]
    public void Should_AskNoPort_WithoutALimit_OrWithAHostItCantRead()
    {
        Assert.Empty(DeviceSearch.LimitedAddresses(BoardAddressLimit.None, []));
        Assert.Empty(DeviceSearch.LimitedAddresses(Limit("not-an-address", "10000-10020"), []));
    }

    // The public demo (Issue #681): a visitor's simulator runs its VM201 and two Tasmota plugs, the Hallway plug with a
    // password, in the visitor's block of ports. The search finds both plugs there, the Hallway plug as needing its
    // password, and asks nothing outside the block: not the Tasmotas just before and after it (another visitor's).
    [Fact]
    public async Task Should_FindTheDemosPlugs_OnlyInTheVisitorsBlock()
    {
        var (first, before, after, simulator) = await DemoBlockAsync();
        await using var boards = simulator;
        await using var otherBefore = before;
        await using var otherAfter = after;
        var limit = Limit(VisitorCopies.Host, $"{first}-{first + 2}");
        using var search = NewSearch(out _);

        var (found, _) = await SearchAsync(search, DeviceSearch.LimitedAddresses(limit, [new BoardEndpoint(VisitorCopies.Host, first)]));

        Assert.Equal(
            [(first + 1, DeviceProbeOutcome.Found, VisitorCopies.KitchenPlugName), (first + 2, DeviceProbeOutcome.PasswordNeeded, null)],
            found.OrderBy(d => d.Where.Endpoint.Port).Select(d => (d.Where.Endpoint.Port, d.Probe.Outcome, d.Probe.Name)));
        Assert.Same(TasmotaModels.OneRelay, found.Single(d => d.Where.Endpoint.Port == first + 1).Probe.Model);
        Assert.True(found.Single(d => d.Where.Endpoint.Port == first + 2).NeedsPassword);
        Assert.Empty(otherBefore.Received);
        Assert.Empty(otherAfter.Received);
        var plugs = boards.Boards.Where(b => b.Board is TasmotaSimulator).Select(b => (TasmotaSimulator)b.Board).OrderBy(b => b.Port).ToList();
        Assert.Equal([TasmotaApi.StatusCommand, TasmotaApi.State], plugs[0].Received);
        Assert.Equal([TasmotaApi.StatusCommand], plugs[1].Received);
    }

    // The network to search: the phone's when it is on a private network that isn't the machine's own (Docker's), else
    // the one most saved boards are on, else 192.168.1 for the person to check. Never a public network, loopback or IPv6.
    [Fact]
    public void Should_GuessTheNetwork_FromThePhone_ThenTheBoards_ThenTheDefault()
    {
        OwnAddress[] docker = [new(IPAddress.Parse("172.17.0.2"), 16, IPAddress.Parse("172.17.0.1"))];
        string[] boards = ["192.168.50.20", "garage.local", "10.1.2.3", "192.168.50.21", "8.8.8.8"];

        Assert.Equal((new SearchNetwork(192, 168, 0), SearchNetworkSource.Phone), SearchNetwork.Guess(IPAddress.Parse("::ffff:192.168.0.34"), boards, docker));
        Assert.Equal((new SearchNetwork(192, 168, 50), SearchNetworkSource.Boards), SearchNetwork.Guess(IPAddress.Parse("172.17.0.1"), boards, docker));
        Assert.Equal((new SearchNetwork(192, 168, 50), SearchNetworkSource.Boards), SearchNetwork.Guess(IPAddress.Loopback, boards, docker));
        Assert.Equal((new SearchNetwork(192, 168, 50), SearchNetworkSource.Boards), SearchNetwork.Guess(IPAddress.Parse("81.2.69.160"), boards, docker));
        Assert.Equal((new SearchNetwork(10, 1, 2), SearchNetworkSource.Boards), SearchNetwork.Guess(null, ["10.1.2.3", "8.8.8.8"], docker));
        Assert.Equal((SearchNetwork.Default, SearchNetworkSource.Default), SearchNetwork.Guess(IPAddress.IPv6Loopback, ["garage.local", "8.8.8.8"], []));
        Assert.Equal("192.168.1", SearchNetwork.Default.Text);

        // What the person types: three numbers, or an address whose network is taken; only a private network.
        Assert.Equal(new SearchNetwork(192, 168, 4), SearchNetwork.Parse(" 192.168.4 "));
        Assert.Equal(new SearchNetwork(10, 0, 0), SearchNetwork.Parse("10.0.0.77"));
        Assert.Equal(new SearchNetwork(172, 20, 1), SearchNetwork.Parse("172.20.1"));
        Assert.All(["8.8.8", "127.0.0", "172.32.0", "192.168", "192.168.1.2.3", "192.168.256", "192.168.-1", "", "abc", "192.168.1.0/24"],
            text => Assert.Null(SearchNetwork.Parse(text)));
    }

    // The phone's network: searched at once from a phone off the machine's own networks (on Docker's bridge network, a
    // phone on the home network); only prefilled, for the person to check, from a phone on one of the machine's own
    // networks (with host networking the home network; behind a proxy container, Docker's); never the machine itself or
    // a gateway of its networks, as a request Docker passed on looks.
    [Fact]
    public void Should_GuessThePhonesNetwork_AtOnce_OrToCheck_OrNotAtAll()
    {
        string[] boards = ["10.1.2.3"];
        var boardsGuess = (new SearchNetwork(10, 1, 2), SearchNetworkSource.Boards);

        // In Docker, on the bridge network.
        OwnAddress[] bridge = [new(IPAddress.Parse("172.18.0.2"), 16, IPAddress.Parse("172.18.0.1"))];
        Assert.Equal((new SearchNetwork(192, 168, 1), SearchNetworkSource.Phone), SearchNetwork.Guess(IPAddress.Parse("192.168.1.34"), boards, bridge));
        Assert.Equal((new SearchNetwork(172, 18, 0), SearchNetworkSource.PhoneOnOwnNetwork), SearchNetwork.Guess(IPAddress.Parse("172.18.0.5"), boards, bridge));
        Assert.Equal(boardsGuess, SearchNetwork.Guess(IPAddress.Parse("172.18.0.1"), boards, bridge));
        Assert.Equal(boardsGuess, SearchNetwork.Guess(IPAddress.Parse("::ffff:172.18.0.2"), boards, bridge));

        // With host networking: the home network with its router, and docker0 (172.17.0.1/16, no gateway).
        OwnAddress[] host = [new(IPAddress.Parse("192.168.1.10"), 24, IPAddress.Parse("192.168.1.1")), new(IPAddress.Parse("172.17.0.1"), 16)];
        Assert.Equal((new SearchNetwork(192, 168, 1), SearchNetworkSource.PhoneOnOwnNetwork), SearchNetwork.Guess(IPAddress.Parse("192.168.1.34"), boards, host));
        Assert.Equal(boardsGuess, SearchNetwork.Guess(IPAddress.Parse("192.168.1.1"), boards, host));
        Assert.Equal(boardsGuess, SearchNetwork.Guess(IPAddress.Parse("192.168.1.10"), boards, host));
        Assert.Equal(boardsGuess, SearchNetwork.Guess(IPAddress.Parse("172.17.0.1"), boards, host));
    }

    // The boards saved by host name are skipped and shown as already added by what their names resolve to: an address
    // as it is, a name as it resolves (IPv4 only), a name that never resolves only until the time is up, then nothing,
    // and one that fails nothing.
    [Fact]
    public async Task Should_ResolveTheBoardsHostNames_WithinTheTime()
    {
        var time = new ManualTimeProvider();
        var never = new TaskCompletionSource<IPAddress[]>();
        using var search = new DeviceSearch(time, NullLogger<DeviceSearch>.Instance, (name, _) => name switch
        {
            "plug-garage.lan" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.23"), IPAddress.Parse("fe80::1") }),
            "never.lan" => never.Task,
            _ => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException()),
        });

        var resolving = search.ResolveAsync(["192.168.1.50", " plug-garage.lan ", "never.lan", "gone.lan", null, ""], Cancel);
        await BoardTestRig.WaitUntilAsync(() => time.Waits(DeviceSearch.ResolveTimeout));
        Assert.False(resolving.IsCompleted);
        time.Advance(DeviceSearch.ResolveTimeout);
        var hosts = await resolving;

        Assert.Equal([IPAddress.Parse("192.168.1.50")], hosts["192.168.1.50"]);
        Assert.Equal([IPAddress.Parse("192.168.1.23")], hosts["plug-garage.lan"]);
        Assert.Empty(hosts["never.lan"]);
        Assert.Empty(hosts["gone.lan"]);
        var addresses = DeviceSearch.Addresses(new SearchNetwork(192, 168, 1), hosts.Values.SelectMany(a => a));
        Assert.DoesNotContain(addresses, a => a.Address.ToString() is "192.168.1.23" or "192.168.1.50");
        Assert.Equal(252, addresses.Count);
    }

    // A lookup that throws at once, instead of failing its task, is a name that didn't resolve: the others keep theirs.
    [Fact]
    public async Task Should_SkipAName_WhoseLookupThrowsAtOnce()
    {
        using var search = new DeviceSearch(new ManualTimeProvider(), NullLogger<DeviceSearch>.Instance, (name, _) => name == "plug.lan"
            ? Task.FromResult(new[] { IPAddress.Parse("192.168.1.23") })
            : throw new ArgumentException("Not a name."));

        var hosts = await search.ResolveAsync(["bad name", "plug.lan"], Cancel);

        Assert.Empty(hosts["bad name"]);
        Assert.Equal([IPAddress.Parse("192.168.1.23")], hosts["plug.lan"]);
    }

    // The limit of 32 addresses at a time is one for every search together: with 32 being asked by one search, another
    // search's address waits for a turn (and one stopped while it waits takes none), and goes once a turn is free.
    [Fact]
    public async Task Should_ShareTheLimit_AmongSearchesAtOnce()
    {
        await using var silent = new TasmotaSimulator(TasmotaModels.OneRelay) { NoAnswer = true };
        silent.Start();
        await using var tasmota = new TasmotaSimulator(TasmotaModels.OneRelay);
        tasmota.Start();
        using var search = NewSearch(out var time);
        List<SearchAddress> many = [.. Enumerable.Range(1, DeviceSearch.MaxAtOnce).Select(host => At(host, silent.Port))];

        var first = SearchAsync(search, many);
        await BoardTestRig.WaitUntilAsync(() => search.Asking == DeviceSearch.MaxAtOnce && time.PendingTimers == DeviceSearch.MaxAtOnce);
        var second = SearchAsync(search, [At(100, tasmota.Port)]);
        using var stop = new CancellationTokenSource();
        var third = search.SearchAsync([At(101, tasmota.Port)], _ => { }, stop.Token);
        await BoardTestRig.WaitUntilAsync(() => search.Waiting == 2);
        Assert.Equal(0, tasmota.RequestCount);
        Assert.Equal(DeviceSearch.MaxAtOnce, time.PendingTimers);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        Assert.Equal(1, search.Waiting);
        time.Advance(DeviceSearch.RequestTimeout);
        var (found, _) = await second;
        await first;

        Assert.Equal(TasmotaModels.OneRelay, Assert.Single(found).Probe.Model);
        Assert.Equal((0, 0), (search.Asking, search.Waiting));
    }

    // A device's name as the app keeps it: no control or format characters (U+202E turns the text around), trimmed,
    // and cut at 40 without splitting a character.
    [Fact]
    public void Should_CleanADevicesName()
    {
        Assert.Equal("Garage plug", DeviceProbe.CleanName(" Gar\u202Eage\u0007 plug\u200B "));
        Assert.Null(DeviceProbe.CleanName("\u202E\t "));
        var name = DeviceProbe.CleanName(new string('x', 39) + "\U0001F600");
        Assert.Equal(new string('x', 39), name);
    }

    private static BoardAddressLimit Limit(string host, string ports)
    {
        return new BoardAddressLimit(Options.Create(new BoardAddressOptions { OnlyHost = host, OnlyPorts = ports }));
    }

    // Five ports in a row on 127.0.0.1: a Tasmota on the first and the last, and in between a visitor's simulator as the
    // demo starts it, with its block's three ports: the VM201 and the two plugs.
    private static async Task<(int First, TasmotaSimulator Before, TasmotaSimulator After, SimulatedBoards Boards)> DemoBlockAsync()
    {
        for (var attempt = 0; ; attempt++)
        {
            // Above the demo's ports (LoopbackPorts), and above the ones Linux hands out. Windows and macOS hand these out
            // too, so one can be taken: then another five are tried.
            var port = Random.Shared.Next(61000, 65000);
            var before = new TasmotaSimulator(TasmotaModels.OneRelay);
            var after = new TasmotaSimulator(TasmotaModels.OneRelay);
            var boards = new SimulatedBoards(
                NullLoggerFactory.Instance, new ManualTimeProvider(), Options.Create(new SimulatorOptions { Ports = $"{port + 1}-{port + 3}" }));
            try
            {
                before.Start(port);
                after.Start(port + 4);
                if (boards.Add("vm201", port + 1, null, null, fromSettings: true) is null
                    && boards.Add(VisitorCopies.PlugType, port + 2, null, null, fromSettings: true, VisitorCopies.KitchenPlugName) is null
                    && boards.Add(VisitorCopies.PlugType, port + 3, null, VisitorCopies.HallwayPlugPassword, fromSettings: true, VisitorCopies.HallwayPlugName) is null)
                {
                    return (port + 1, before, after, boards);
                }
            }
            catch (SocketException)
            {
                // Taken: closed below, and another five are tried.
            }

            await boards.DisposeAsync();
            await before.DisposeAsync();
            await after.DisposeAsync();
            Assert.True(attempt < 50, "No five free ports in a row.");
        }
    }

    private static DeviceSearch NewSearch(out ManualTimeProvider time)
    {
        time = new ManualTimeProvider();
        return new DeviceSearch(time, NullLogger<DeviceSearch>.Instance);
    }

    // A device that takes the connection and closes it at once can make .NET throw a plain SocketException (from
    // Socket.RemoteEndPoint while connecting) instead of an HttpRequestException. Each web probe counts it as no answer,
    // so it can't end the whole search (Issue #747).
    [Theory]
    [InlineData(DeviceMake.Tasmota)]
    [InlineData(DeviceMake.Shelly)]
    [InlineData(DeviceMake.Vm208)]
    public async Task Should_CountASocketError_AsNoAnswer(DeviceMake make)
    {
        using var http = new HttpClient(new SocketErrorHandler());
        var target = new BoardEndpoint("127.0.0.1", 80);
        var time = new ManualTimeProvider();

        var probe = make switch
        {
            DeviceMake.Tasmota => await TasmotaProbe.AskAsync(http, target, "", time, DeviceSearch.RequestTimeout, Cancel),
            DeviceMake.Shelly => await ShellyProbe.AskAsync(http, target, "", time, DeviceSearch.RequestTimeout, Cancel),
            DeviceMake.Vm208 => await Vm208Probe.AskAsync(http, target, time, DeviceSearch.RequestTimeout, Cancel),
            _ => throw new ArgumentOutOfRangeException(nameof(make)),
        };

        Assert.Equal(DeviceProbe.NoAnswer, probe);
    }

    // An address of 192.168.1.0/24 whose device the test runs on 127.0.0.1, with no Devantech board on its command port.
    private static SearchAddress At(int host, int port)
    {
        return At(host, port, ClosingPort.Port);
    }

    // The same, with what answers on its Devantech command port.
    private static SearchAddress At(int host, int port, int tcpPort)
    {
        return new SearchAddress(IPAddress.Parse($"192.168.1.{host}"), new BoardEndpoint("127.0.0.1", port), new BoardEndpoint("127.0.0.1", tcpPort));
    }

    private static async Task<(List<FoundDevice> Found, List<SearchUpdate> Updates)> SearchAsync(DeviceSearch search, IReadOnlyList<SearchAddress> addresses)
    {
        List<SearchUpdate> updates = [];
        await search.SearchAsync(addresses, updates.Add, Cancel);
        return ([.. updates.Select(u => u.Found).OfType<FoundDevice>()], updates);
    }

    /// <summary>An HTTP handler that fails every request with the SocketException a connection closed at once can give.</summary>
    private sealed class SocketErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new SocketException((int)SocketError.NotConnected);
        }
    }

    /// <summary>A web server that answers every request with the same status and body, and counts the requests.</summary>
    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _requests;

        private FakeServer(TcpListener listener, HttpStatusCode status, byte[] body)
        {
            _listener = listener;
            _loop = ServeAsync(status, body);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        public static FakeServer Start(HttpStatusCode status, byte[] body)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new FakeServer(listener, status, body);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync(HttpStatusCode status, byte[] body)
        {
            try
            {
                while (true)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = tcp.GetStream();
                    var buffer = new byte[8192];
                    var read = 0;
                    while (read == 0 || buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        var got = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token);
                        if (got == 0)
                        {
                            break;
                        }

                        read += got;
                    }

                    Interlocked.Increment(ref _requests);
                    var header = $"HTTP/1.1 {(int)status} X\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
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
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException
                || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
                // Stopped.
            }
        }
    }
}
