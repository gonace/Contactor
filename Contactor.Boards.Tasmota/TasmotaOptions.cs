using System.ComponentModel.DataAnnotations;

namespace Contactor.Boards.Tasmota;

/// <summary>The <c>Tasmota</c> configuration section, for all the Tasmota entries.</summary>
public sealed class TasmotaOptions
{
    public const string SectionName = "Tasmota";

    public string Host { get; set; } = "";

    [Range(1, 65535)]
    public int Port { get; set; } = TasmotaApi.DefaultPort;

    /// <summary>The device's web password (<c>WebPassword</c>); empty when it has none. A secret: never log it.</summary>
    [MaxLength(TasmotaApi.PasswordMaxLength)]
    public string Password { get; set; } = "";

    /// <summary>How often the device is asked for its state; over HTTP it never reports a change by itself.</summary>
    [Range(1, 60)]
    public int PollSeconds { get; set; } = 2;
}
