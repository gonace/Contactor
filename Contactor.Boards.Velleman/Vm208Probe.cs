using System.Net;
using System.Net.Sockets;

namespace Contactor.Boards.Velleman;

/// <summary>
/// "Find devices on the network": whether a Velleman VM208 answers at one address. One read only, the poll the client
/// sends: <c>GET /status?interface=-1&amp;socket=0</c> (<see cref="Vm208Api.StatusPath"/>, <see cref="Vm208Api.StatusQuery"/>),
/// with exactly those two parameters in that order, as the firmware reads them by position. A 200 whose body
/// <see cref="Vm208Json.ReadStatus"/> reads (four relays with their state, and the input) is a VM208; any other answer,
/// including the board's busy answer (<c>{"Channels":[]}</c>, which another web server could give as well), is not.
/// The board takes no login on <c>/status</c> (<see cref="Vm208Model"/>), so a VM208 is never one that asks for a
/// password, and its status names only its relays, never the board, so it has no name of its own here. Nothing that
/// switches a relay or changes a setting. The answer is read up to <see cref="Vm208Api.MaxResponseBytes"/>, as the
/// client reads it.
/// </summary>
public static class Vm208Probe
{
    /// <summary>
    /// Asks <paramref name="target"/>. The request times out after <paramref name="timeout"/> on
    /// <paramref name="timeProvider"/>. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public static async Task<DeviceProbe> AskAsync(
        HttpClient http,
        BoardEndpoint target,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(timeProvider);

        using var timer = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        HttpStatusCode status;
        byte[]? body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://{target}{Vm208Api.StatusPath}?{Vm208Api.StatusQuery}"))
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.ConnectionClose = true;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            status = response.StatusCode;
            body = await DeviceProbe.ReadCappedAsync(response, Vm208Api.MaxResponseBytes, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DeviceProbe.NoAnswer;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or UriFormatException or InvalidOperationException)
        {
            return DeviceProbe.NoAnswer;
        }

        if (status != HttpStatusCode.OK || body is null)
        {
            return DeviceProbe.NotThisMake;
        }

        try
        {
            Vm208Json.ReadStatus(body);
            return new DeviceProbe(DeviceProbeOutcome.Found, Vm208Model.Model);
        }
        catch (Vm208ProtocolException)
        {
            return DeviceProbe.NotThisMake;
        }
    }
}
