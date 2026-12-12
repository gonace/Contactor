namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device answered something Tasmota doesn't: another status code, too big, not JSON, or JSON without what the
/// command gives.
/// </summary>
public sealed class TasmotaProtocolException : Exception
{
    public TasmotaProtocolException()
        : base("The device's answer wasn't what Tasmota sends.")
    {
    }

    public TasmotaProtocolException(string message)
        : base(message)
    {
    }

    public TasmotaProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The device asks for a password and the app has none, or it refused the password (a 401).</summary>
public sealed class TasmotaAccessDeniedException : Exception, IConnectionProblemSource
{
    public TasmotaAccessDeniedException()
        : base("The Tasmota device refused the password.")
    {
    }

    public TasmotaAccessDeniedException(string message)
        : base(message)
    {
    }

    public TasmotaAccessDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <param name="message">What is wrong, in English, without the password.</param>
    /// <param name="problem">Which of the two it is, for the screens.</param>
    public TasmotaAccessDeniedException(string message, ConnectionProblem problem)
        : base(message)
    {
        Problem = problem;
    }

    /// <summary>A password needed or refused; null when not given.</summary>
    public ConnectionProblem? Problem { get; }
}

/// <summary>
/// The device at the address isn't one the app can use as the chosen entry: not Tasmota (no <c>/cm</c>), or another
/// number of relays. The app switches nothing on it.
/// </summary>
public sealed class TasmotaWrongDeviceException : Exception, IConnectionProblemSource
{
    public TasmotaWrongDeviceException()
        : base("The device at this address isn't a Tasmota device the app can use.")
    {
    }

    public TasmotaWrongDeviceException(string message)
        : base(message)
    {
    }

    public TasmotaWrongDeviceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <param name="message">What is wrong, in plain English.</param>
    /// <param name="problem">For the screens: another model, or another number of relays.</param>
    public TasmotaWrongDeviceException(string message, ConnectionProblem? problem)
        : base(message)
    {
        Problem = problem;
    }

    /// <summary>Another model or number of relays; null when not given.</summary>
    public ConnectionProblem? Problem { get; }
}
