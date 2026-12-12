using Microsoft.Extensions.Logging;

namespace Contactor.Boards.Tasmota;

/// <summary>Log messages of the Tasmota library. None has the password or a request target that holds it.</summary>
internal static partial class TasmotaLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "The Tasmota device at {Host}:{Port} answers")]
    public static partial void Connected(this ILogger logger, string host, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "The Tasmota device refused the password, or asks for one")]
    public static partial void AccessDenied(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the connection to the Tasmota device: {Reason}")]
    public static partial void ConnectionLost(this ILogger logger, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnecting to the Tasmota device in {DelaySeconds} s")]
    public static partial void Reconnecting(this ILogger logger, string? delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Tasmota device refused the password: not trying again until a new one is saved or a person checks again")]
    public static partial void Held(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "A Tasmota subscriber failed")]
    public static partial void SubscriberFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tasmota address set to {Host}:{Port}")]
    public static partial void EndpointChanged(this ILogger logger, string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tasmota password changed; it is now {State}")]
    public static partial void PasswordChanged(this ILogger logger, string state);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tasmota simulator listening on 127.0.0.1:{Port}")]
    public static partial void SimulatorListening(this ILogger logger, int port);
}
