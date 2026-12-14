using System.Net;

namespace Contactor.Web.Features.Discovery;

/// <summary>
/// The address of the phone or computer that opened the page, as the request that opened it came: the live connection
/// has no request to read it from. Only the connection's own address, never a forwarded header. Null without one.
/// </summary>
public sealed record PageOpener(string? Address)
{
    /// <summary>The address, or null when there is none or it can't be read.</summary>
    public IPAddress? IP => IPAddress.TryParse(Address, out var address) ? address : null;
}
