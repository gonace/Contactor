using System.Net;
using System.Net.Sockets;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// "Find devices on the network": whether a device that runs Tasmota answers at one address, and what it is. Two reads
/// only, each a <c>GET /cm</c> as the client sends it (with its <c>Referer</c>): <c>Status</c> for the device's name
/// (<c>DeviceName</c>), then <c>State</c> for its number of relays, its <c>POWER</c> keys, as the client counts them at
/// every connect. Nothing that switches a relay or changes a setting. A 401 with Tasmota's own warning is a device that
/// asks for a password. Every answer is read up to <see cref="TasmotaApi.MaxResponseBytes"/>, as the client reads it.
/// </summary>
public static class TasmotaProbe
{
    /// <summary>
    /// Asks <paramref name="target"/>. <paramref name="password"/> empty in the search; the password a person typed for
    /// the device when adding it. Each request times out after <paramref name="timeout"/> on
    /// <paramref name="timeProvider"/>. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public static async Task<DeviceProbe> AskAsync(
        HttpClient http,
        BoardEndpoint target,
        string password,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var status = await GetAsync(http, target, TasmotaApi.Target(TasmotaApi.StatusCommand, password), timeProvider, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (status is null)
        {
            return DeviceProbe.NoAnswer;
        }

        if (status.Value.Status == HttpStatusCode.Unauthorized)
        {
            return status.Value.Body is { } warning && TasmotaJson.IsPasswordWarning(warning)
                ? DeviceProbe.Password(password.Length > 0)
                : DeviceProbe.NotThisMake;
        }

        string name;
        try
        {
            if (status.Value.Status != HttpStatusCode.OK || status.Value.Body is not { } body)
            {
                return DeviceProbe.NotThisMake;
            }

            name = TasmotaJson.ReadDeviceName(body);
        }
        catch (TasmotaProtocolException)
        {
            return DeviceProbe.NotThisMake;
        }

        // It answered Status: from here on, any answer that can't be read is a device the app can't use.
        var state = await GetAsync(http, target, TasmotaApi.Target(TasmotaApi.State, password), timeProvider, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (state is not { Status: HttpStatusCode.OK, Body: { } stateBody })
        {
            return DeviceProbe.NotThisMake;
        }

        try
        {
            var model = TasmotaModels.ModelFor(TasmotaJson.ReadState(stateBody).Count);
            return model is null ? DeviceProbe.NotThisMake : new DeviceProbe(DeviceProbeOutcome.Found, model, DeviceProbe.CleanName(name));
        }
        catch (TasmotaProtocolException)
        {
            return DeviceProbe.NotThisMake;
        }
    }

    // One GET with a timeout: its status and its body, the body null when longer than the client reads. Null when
    // nothing answered in time.
    private static async Task<(HttpStatusCode Status, byte[]? Body)?> GetAsync(
        HttpClient http,
        BoardEndpoint target,
        string pathAndQuery,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://{target}{pathAndQuery}"))
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.ConnectionClose = true;

            // HttpCheckPriviledgedAccess turns away a /cm request whose Referer doesn't name the device right after
            // "http://", as for the client (TasmotaClient). The search asks by IP address, which is the device's.
            request.Headers.Referrer = new Uri($"http://{target}/");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            var body = await DeviceProbe.ReadCappedAsync(response, TasmotaApi.MaxResponseBytes, linked.Token).ConfigureAwait(false);
            return (response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}
