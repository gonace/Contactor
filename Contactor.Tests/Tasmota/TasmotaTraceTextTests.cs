using Contactor.Boards.Tasmota;

namespace Contactor.Tests.Tasmota;

/// <summary>The Tasmota device's requests and answers in plain words, the password never shown.</summary>
public sealed class TasmotaTraceTextTests
{
    [Fact]
    public void Should_ShowTheCommand_WithoutTheLogin()
    {
        var target = TasmotaApi.Target(TasmotaApi.Power(2, on: true), "s3cret&x");

        Assert.Equal("GET /cm?user=…&password=…&cmnd=Power2%20On", TasmotaTraceText.RequestBytes(target));
        Assert.Equal("GET /cm?cmnd=State", TasmotaTraceText.RequestBytes(TasmotaApi.Target(TasmotaApi.State, "")));

        // A name the device would read as the password, written another way, is hidden too.
        Assert.Equal("/cm?%70assword=…&USER=…&cmnd=State", TasmotaTraceText.Redact("/cm?%70assword=s3cret&USER=admin&cmnd=State"));
    }

    [Fact]
    public void Should_NameEachCommand_InPlainWords()
    {
        Assert.Equal("Ask for status", TasmotaTraceText.Request(TasmotaApi.State));
        Assert.Equal("Turn on relay 3", TasmotaTraceText.Request(TasmotaApi.Power(3, on: true)));
        Assert.Equal("Turn off relay 1", TasmotaTraceText.Request(TasmotaApi.Power(1, on: false)));
        Assert.Equal("Ask what the relays do after a power cut", TasmotaTraceText.Request(TasmotaApi.PowerOnStateCommand));
        Assert.Equal("Set after a power cut: every relay as before", TasmotaTraceText.Request("PowerOnState 3"));
        Assert.Equal("Every relay after a power cut: on, with no control (PowerOnState 4)", TasmotaTraceText.PowerOnRead(4));
    }

    [Fact]
    public void Should_ShowOnlyTheAnswersItReads_CutAndPrintable()
    {
        // HandleNotFound's page repeats every argument, the password too: never shown.
        Assert.Equal("404", TasmotaTraceText.Answer(404, "File Not Found\n\nURI: /x\nMethod: GET\nArguments: 1\n password: s3cret\n"));

        var text = TasmotaTraceText.Answer(200, "{\"a\":\"\u0001\"}" + new string('x', 500));
        Assert.StartsWith("200 {\"a\":\"·\"}", text, StringComparison.Ordinal);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
        Assert.True(text.Length < 300);
    }
}
