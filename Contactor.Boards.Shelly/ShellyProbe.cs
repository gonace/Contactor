using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Contactor.Boards.Shelly;

/// <summary>
/// "Find devices on the network": whether a Shelly Gen2+ device answers at one address, and what it is. Three reads
/// only, each a <c>POST /rpc</c> frame as the client sends it: <c>Shelly.GetDeviceInfo</c>, which answers without a
/// password ("Authentication"), for the device's id, generation, firmware, profile and whether it asks for a password
/// (<c>auth_en</c>); then <c>Shelly.GetStatus</c> for its number of relays, its <c>switch:N</c> components, as the
/// client counts them at every connect; then <c>Sys.GetConfig</c> for its own name (<c>device.name</c>). When a person
/// adds a device that asks for a password, <c>Shelly.GetStatus</c> and <c>Sys.GetConfig</c> are each sent once more,
/// signed with the password typed, after the device's 401: at most five requests then. Nothing that switches a relay or
/// changes a setting. The same checks as the client's connect: a Gen1 device, one set up to drive a cover, or one with
/// firmware older than <see cref="ShellyApi.MinFirmware"/> isn't one the app can use. Every answer is read up to
/// <see cref="ShellyApi.MaxResponseBytes"/>, as the client reads it.
/// </summary>
public static class ShellyProbe
{
    private const int DeviceInfoId = 1;
    private const int StatusId = 2;
    private const int ConfigId = 3;

    /// <summary>
    /// Asks <paramref name="target"/>. <paramref name="password"/> empty in the search, which then never sends a
    /// password; the password a person typed for the device when adding it, answered with the device's digest
    /// ("Authentication"). Each request times out after <paramref name="timeout"/> on <paramref name="timeProvider"/>.
    /// Throws <see cref="OperationCanceledException"/> only when <paramref name="cancellationToken"/> is cancelled.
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

        var infoFrame = ShellyJson.WriteRequest(DeviceInfoId, ShellyApi.GetDeviceInfo);
        var answer = await PostAsync(http, target, infoFrame, null, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            return DeviceProbe.NoAnswer;
        }

        ShellyDeviceInfo info;
        bool asksPassword;
        try
        {
            if (answer.Status != HttpStatusCode.OK || answer.Body is null || ShellyJson.ReadFrame(answer.Body, DeviceInfoId).Result is not { } result)
            {
                return DeviceProbe.NotThisMake;
            }

            info = ShellyJson.ReadDeviceInfo(result);
            asksPassword = ShellyJson.ReadAuthEnabled(result) == true;
        }
        catch (ShellyProtocolException)
        {
            return DeviceProbe.NotThisMake;
        }

        if (info.Generation is not >= 2
            || string.Equals(info.Profile, "cover", StringComparison.OrdinalIgnoreCase)
            || ShellyApi.ParseFirmware(info.Firmware) is not { } firmware || firmware < ShellyApi.MinFirmware)
        {
            return DeviceProbe.NotThisMake;
        }

        if (asksPassword && password.Length == 0)
        {
            return DeviceProbe.Password(given: false, info.Id);
        }

        var statusFrame = ShellyJson.WriteRequest(StatusId, ShellyApi.GetStatus);
        var status = await PostAsync(http, target, statusFrame, null, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
        if (status is { Status: HttpStatusCode.Unauthorized })
        {
            if (password.Length == 0)
            {
                return DeviceProbe.Password(given: false, info.Id);
            }

            if (ShellyDigest.ParseChallenge(status.Challenges) is not { } challenge)
            {
                return DeviceProbe.NotThisMake;
            }

            var authorization = ShellyDigest.Authorization(challenge, password, 1, ShellyDigest.NewClientNonce());
            status = await PostAsync(http, target, statusFrame, authorization, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
            if (status is { Status: HttpStatusCode.Unauthorized })
            {
                return DeviceProbe.Password(given: true, info.Id);
            }
        }

        if (status is not { Status: HttpStatusCode.OK, Body: { } body })
        {
            return DeviceProbe.NotThisMake;
        }

        try
        {
            if (ShellyJson.ReadFrame(body, StatusId).Result is not { } result
                || ShellyModels.ModelFor(ShellyJson.ReadSwitches(result).Count) is not { } model)
            {
                return DeviceProbe.NotThisMake;
            }

            var name = await ReadNameAsync(http, target, password, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
            return new DeviceProbe(DeviceProbeOutcome.Found, model, DeviceProbe.CleanName(name), info.Id);
        }
        catch (ShellyProtocolException)
        {
            return DeviceProbe.NotThisMake;
        }
    }

    // The device's own name, Sys.GetConfig's device.name; null when it has none or it can't be read, and the board then
    // gets its model's name. Sent without a password first; when the device asks for one and a person typed it, again
    // with the digest of the device's own new challenge.
    private static async Task<string?> ReadNameAsync(
        HttpClient http,
        BoardEndpoint target,
        string password,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var frame = ShellyJson.WriteRequest(ConfigId, ShellyApi.SysGetConfig);
        var answer = await PostAsync(http, target, frame, null, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
        if (answer is { Status: HttpStatusCode.Unauthorized } && password.Length > 0 && ShellyDigest.ParseChallenge(answer.Challenges) is { } challenge)
        {
            var authorization = ShellyDigest.Authorization(challenge, password, 1, ShellyDigest.NewClientNonce());
            answer = await PostAsync(http, target, frame, authorization, timeProvider, timeout, cancellationToken).ConfigureAwait(false);
        }

        if (answer is not { Status: HttpStatusCode.OK, Body: { } body })
        {
            return null;
        }

        try
        {
            return ShellyJson.ReadFrame(body, ConfigId).Result is { } result ? ShellyJson.ReadDeviceName(result) : null;
        }
        catch (ShellyProtocolException)
        {
            return null;
        }
    }

    // One POST with a timeout; null when nothing answered in time. The authorization header holds the password's
    // digest: never logged.
    private static async Task<Answer?> PostAsync(
        HttpClient http,
        BoardEndpoint target,
        byte[] frame,
        string? authorization,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"http://{target}{ShellyApi.RpcPath}"))
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(frame),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.ConnectionClose = true;
            if (authorization is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            var body = await DeviceProbe.ReadCappedAsync(response, ShellyApi.MaxResponseBytes, linked.Token).ConfigureAwait(false);
            IReadOnlyList<string> challenges = response.StatusCode == HttpStatusCode.Unauthorized && response.Headers.TryGetValues("WWW-Authenticate", out var values)
                ? [.. values]
                : [];
            return new Answer(response.StatusCode, body, challenges);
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

    private sealed record Answer(HttpStatusCode Status, byte[]? Body, IReadOnlyList<string> Challenges);
}
