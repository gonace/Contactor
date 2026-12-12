using System.Text;
using Contactor.Boards;
using Contactor.Boards.Tasmota;

namespace Contactor.Tests.Tasmota;

/// <summary>
/// The commands the app sends and the answers it reads, byte for byte as Tasmota v16.0.0 builds them
/// (Contactor.Boards.Tasmota/README.md names the function for each).
/// </summary>
public sealed class TasmotaJsonTests
{
    // MqttShowState (support_tasmota.ino) on an ESP8266 with two relays, no light, no battery and no ADC.
    private const string TwoRelayState =
        "{\"Time\":\"2026-11-12T10:00:00\",\"Uptime\":\"0T01:02:03\",\"UptimeSec\":3723,\"Heap\":25,\"SleepMode\":\"Dynamic\",\"Sleep\":50,\"LoadAvg\":19,\"MqttCount\":0,"
        + "\"POWER1\":\"ON\",\"POWER2\":\"OFF\","
        + "\"Wifi\":{\"AP\":1,\"SSId\":\"Workshop\",\"BSSId\":\"30:B5:C2:00:00:01\",\"Channel\":6,\"Mode\":\"11n\",\"RSSI\":100,\"Signal\":-48,\"LinkCount\":1,\"Downtime\":\"0T00:00:03\"},"
        + "\"Hostname\":\"tasmota-5A1B2C-6956\",\"IPAddress\":\"192.168.1.20\"}";

    [Fact]
    public void Should_WriteTheCommands_AsTheDocsShowThem()
    {
        // "Commands", "with Web Requests": /cm?cmnd=Power%20On, and with a password /cm?user=admin&password=joker&cmnd=…
        Assert.Equal("/cm?cmnd=Power1%20On", TasmotaApi.Target(TasmotaApi.Power(1, on: true), ""));
        Assert.Equal("/cm?user=admin&password=joker&cmnd=Power4%20Off", TasmotaApi.Target(TasmotaApi.Power(4, on: false), "joker"));
        Assert.Equal("/cm?cmnd=State", TasmotaApi.Target(TasmotaApi.State, ""));
        Assert.Equal("/cm?cmnd=PowerOnState%203", TasmotaApi.Target(TasmotaApi.SetPowerOn(PowerOnState.AsBefore), ""));

        // A password with characters the query would otherwise split or end on is escaped.
        Assert.Equal("/cm?user=admin&password=a%26b%3Dc%20%C3%B6%23&cmnd=State", TasmotaApi.Target(TasmotaApi.State, "a&b=c ö#"));
    }

    [Fact]
    public void Should_MapPowerOnState_ToTheStatesTheAppSets()
    {
        Assert.Equal(PowerOnState.Off, TasmotaApi.ToPowerOnState(0));
        Assert.Equal(PowerOnState.On, TasmotaApi.ToPowerOnState(1));
        Assert.Equal(PowerOnState.AsBefore, TasmotaApi.ToPowerOnState(3));

        // Toggle, always on and PulseTime: settings the app doesn't offer, so not one it can name.
        Assert.Null(TasmotaApi.ToPowerOnState(2));
        Assert.Null(TasmotaApi.ToPowerOnState(4));
        Assert.Null(TasmotaApi.ToPowerOnState(5));
        Assert.Null(TasmotaApi.ToPowerOnState(-1));

        Assert.Equal((0, 1, 3), (TasmotaApi.ToPowerOnValue(PowerOnState.Off), TasmotaApi.ToPowerOnValue(PowerOnState.On), TasmotaApi.ToPowerOnValue(PowerOnState.AsBefore)));
        Assert.Throws<ArgumentOutOfRangeException>(() => TasmotaApi.ToPowerOnValue(PowerOnState.FollowsInput));
        Assert.False(TasmotaApi.PowerOn.PerRelay);
    }

    [Fact]
    public void Should_ReadTheState_AsMqttShowStateBuildsIt()
    {
        Assert.Equal(new TasmotaPowers(2, 0b01, Indexed: true), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(TwoRelayState)));

        // GetPowerDevice: one relay is "POWER", or "POWER1" with SetOption26 1.
        var one = TwoRelayState.Replace("\"POWER1\":\"ON\",\"POWER2\":\"OFF\"", "\"POWER\":\"ON\"", StringComparison.Ordinal);
        Assert.Equal(new TasmotaPowers(1, 0b1, Indexed: false), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(one)));
        var indexed = TwoRelayState.Replace(",\"POWER2\":\"OFF\"", "", StringComparison.Ordinal);
        Assert.Equal(new TasmotaPowers(1, 0b1, Indexed: true), TasmotaJson.ReadState(Encoding.UTF8.GetBytes(indexed)));

        // A device without relays: none counted, which the client refuses as another model.
        var none = TwoRelayState.Replace("\"POWER1\":\"ON\",\"POWER2\":\"OFF\",", "", StringComparison.Ordinal);
        Assert.Equal(0, TasmotaJson.ReadState(Encoding.UTF8.GetBytes(none)).Count);
    }

    [Theory]
    [InlineData("{\"POWER1\":\"ON\"}")] // Not State's answer: no UptimeSec.
    [InlineData("{\"UptimeSec\":\"1\",\"POWER1\":\"ON\"}")]
    [InlineData("{\"UptimeSec\":1,\"POWER\":\"ON\",\"POWER2\":\"OFF\"}")] // With and without numbers.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"ON\",\"POWER3\":\"OFF\"}")] // Relay 2 left out.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"on\"}")] // StateText2 changed.
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"AN\"}")]
    [InlineData("{\"UptimeSec\":1,\"POWER1\":true}")]
    [InlineData("{\"UptimeSec\":1,\"POWER1\":\"ON\",\"POWER1\":\"OFF\"}")] // Twice, two states.
    [InlineData("{\"UptimeSec\":1,\"POWER65\":\"ON\"}")]
    [InlineData("[{\"UptimeSec\":1}]")]
    [InlineData("<html>")]
    [InlineData("")]
    public void Should_RefuseAStateItCantRead(string body)
    {
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Should_RefuseAnAnswer_LongerThanTheLimit_OrTooDeep()
    {
        var huge = "{\"UptimeSec\":1,\"POWER1\":\"ON\",\"x\":\"" + new string('a', TasmotaApi.MaxResponseBytes) + "\"}";
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(huge)));

        var deep = "{\"UptimeSec\":1,\"a\":" + string.Concat(Enumerable.Repeat("[", 20)) + string.Concat(Enumerable.Repeat("]", 20)) + "}";
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadState(Encoding.UTF8.GetBytes(deep)));
    }

    [Fact]
    public void Should_ReadTheSwitchedRelay_AsMqttPublishPowerStateAnswers()
    {
        Assert.True(TasmotaJson.ReadPower("{\"POWER2\":\"ON\"}"u8, 2));
        Assert.False(TasmotaJson.ReadPower("{\"POWER2\":\"OFF\"}"u8, 2));
        Assert.True(TasmotaJson.ReadPower("{\"POWER\":\"ON\"}"u8, 1));

        // Another relay, or CommandHandler's error: not this one.
        Assert.Null(TasmotaJson.ReadPower("{\"POWER1\":\"ON\"}"u8, 2));
        Assert.Null(TasmotaJson.ReadPower("{\"Command\":\"Error\",\"Input\":\"POWER5 ON\"}"u8, 5));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPower("{\"POWER2\":\"1\"}"u8, 2));
    }

    [Fact]
    public void Should_ReadPowerOnState_AsResponseCmndNumberAnswers()
    {
        Assert.Equal(3, TasmotaJson.ReadPowerOnState("{\"PowerOnState\":3}"u8));
        Assert.Null(TasmotaJson.ReadPowerOnState("{\"Command\":\"Unknown\",\"Input\":\"POWERONSTATE\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPowerOnState("{\"PowerOnState\":\"3\"}"u8));
        Assert.Throws<TasmotaProtocolException>(() => TasmotaJson.ReadPowerOnState("{\"PowerOnState\":3.5}"u8));
    }

    [Fact]
    public void Should_ReadWhatTheDeviceSaid_WhenItRefused()
    {
        // HandleHttpCommand's 401, and CommandHandler's answer to a command it didn't carry out.
        Assert.Equal("Need user=<username>&password=<password>", TasmotaJson.ReadRefusal("{\"WARNING\":\"Need user=<username>&password=<password>\"}"u8));
        Assert.Equal("Error", TasmotaJson.ReadRefusal("{\"Command\":\"Error\",\"Input\":\"POWER5 ON\"}"u8));
        Assert.Null(TasmotaJson.ReadRefusal("{\"POWER1\":\"ON\"}"u8));
        Assert.Null(TasmotaJson.ReadRefusal("not json"u8));
    }
}
