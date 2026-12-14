using System.Globalization;
using System.Text;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// One of a simulated device's three rule sets, as the firmware keeps it (<c>Settings-&gt;rules</c>,
/// <c>rule_enabled</c>, <c>rule_once</c> and <c>rule_stop</c>, set by <c>CmndRule</c>). Its rules are kept as text,
/// never compressed: at most <see cref="MaxLength"/> characters, as fits uncompressed (<c>SetRule</c>).
/// </summary>
/// <param name="Number">Its number, 1 to <see cref="TasmotaApi.MaxRuleSets"/>.</param>
/// <param name="Enabled">On (<c>Rule&lt;x&gt; 1</c>).</param>
/// <param name="Once">One-shot (<c>Rule&lt;x&gt; 5</c>).</param>
/// <param name="StopOnError">Stop on error (<c>Rule&lt;x&gt; 9</c>).</param>
/// <param name="Rules">Its rules' text; empty for none.</param>
public sealed record TasmotaSimulatedRuleSet(int Number, bool Enabled = false, bool Once = false, bool StopOnError = false, string Rules = "")
{
    /// <summary>The longest rules kept uncompressed: <c>MAX_RULE_SIZE</c> (512, <c>tasmota.h</c>) less the closing NUL.</summary>
    public const int MaxLength = 511;

    /// <summary>
    /// The rule set as <c>CmndRule</c> answers it, its rules escaped as <c>EscapeJSONString</c> does (<c>"</c>, <c>\</c>,
    /// and the control characters \n, \t, \r, \f and \b): <c>{"Rule1":{"State":"ON","Once":"OFF","StopOnError":"OFF",
    /// "Length":42,"Free":469,"Rules":"…"}}</c>. <c>Free</c> is <c>MAX_RULE_SIZE</c> less the stored length and its NUL
    /// (<c>GetRuleLenStorage</c>).
    /// </summary>
    public string Json => string.Create(
        CultureInfo.InvariantCulture,
        $"{{\"{TasmotaApi.RuleSet(Number)}\":{{\"State\":\"{OnOff(Enabled)}\",\"Once\":\"{OnOff(Once)}\",\"StopOnError\":\"{OnOff(StopOnError)}\",\"Length\":{Rules.Length},\"Free\":{MaxLength - Rules.Length},\"Rules\":\"{Escape(Rules)}\"}}}}");

    private static string OnOff(bool on)
    {
        return on ? TasmotaApi.On : TasmotaApi.Off;
    }

    // EscapeJSONString (jsmn-shadinger, JsonGenerator.cpp): only these are escaped; any other character goes as it is.
    internal static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            escaped.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\t' => "\\t",
                '\r' => "\\r",
                '\f' => "\\f",
                '\b' => "\\b",
                _ => c.ToString(),
            });
        }

        return escaped.ToString();
    }
}
