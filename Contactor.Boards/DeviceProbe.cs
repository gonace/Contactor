using System.Net;

namespace Contactor.Boards;

/// <summary>What asking one address whether a device of one make answers there found.</summary>
public enum DeviceProbeOutcome
{
    /// <summary>Nothing answered: no connection, or no answer in time.</summary>
    NoAnswer,

    /// <summary>Something answered, but not a device of this make the app can use, or an answer it can't read.</summary>
    NotThisMake,

    /// <summary>A device of this make, with its model (by its number of relays) and its name when it has one.</summary>
    Found,

    /// <summary>A device of this make that asks for a password, and none was given.</summary>
    PasswordNeeded,

    /// <summary>A device of this make that refused the password given.</summary>
    PasswordRefused,
}

/// <summary>
/// The answer of one make's probe at one address, for "Find devices on the network". A probe only reads: it never
/// switches a relay or changes a setting. In the search it never sends a password; with the password a person typed
/// for a device that asks for one, it reads the same again.
/// </summary>
/// <param name="Outcome">What answered.</param>
/// <param name="Model">
/// The catalogue's model for the device, by its number of relays: when <see cref="DeviceProbeOutcome.Found"/>, and for a
/// device that asks for a password when it names its model without one (a Devantech board).
/// </param>
/// <param name="Name">The device's own name, when it has one the app can read; trimmed, at most <see cref="MaxNameLength"/> characters.</param>
/// <param name="Id">What else tells the device apart, e.g. a Shelly's device id; null when there is nothing.</param>
public sealed record DeviceProbe(DeviceProbeOutcome Outcome, BoardModel? Model = null, string? Name = null, string? Id = null)
{
    /// <summary>The longest name kept: a board's name is at most 40 characters.</summary>
    public const int MaxNameLength = 40;

    /// <summary>The longest response headers read, in kB, as the board clients read.</summary>
    public const int MaxResponseHeadersKilobytes = 8;

    public static DeviceProbe NoAnswer { get; } = new(DeviceProbeOutcome.NoAnswer);

    public static DeviceProbe NotThisMake { get; } = new(DeviceProbeOutcome.NotThisMake);

    /// <summary>
    /// A device that asks for a password: refused when one was given, otherwise needed. With its model when it named it
    /// without the password.
    /// </summary>
    public static DeviceProbe Password(bool given, string? id = null, BoardModel? model = null)
    {
        return new DeviceProbe(given ? DeviceProbeOutcome.PasswordRefused : DeviceProbeOutcome.PasswordNeeded, model, Id: id);
    }

    /// <summary>
    /// A name as the app keeps it: control and format characters (e.g. U+202E, which turns the text around) left out,
    /// trimmed, cut at <see cref="MaxNameLength"/> without splitting a character; null when nothing is left.
    /// </summary>
    public static string? CleanName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var text = new string([.. name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]).Trim();
        if (text.Length > MaxNameLength)
        {
            var length = char.IsHighSurrogate(text[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            text = text[..length].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// The HTTP client a search asks every address with: never through a proxy (the devices are on the local network),
    /// no redirects, no cookies, a new connection for every request (a device's web server serves one client at a time),
    /// and response headers of at most <see cref="MaxResponseHeadersKilobytes"/> kB. The requests time out on the
    /// caller's <see cref="TimeProvider"/>, so the client itself never does.
    /// </summary>
    public static HttpClient NewHttpClient()
    {
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxResponseHeadersLength = MaxResponseHeadersKilobytes,
            PooledConnectionLifetime = TimeSpan.Zero,
            AutomaticDecompression = DecompressionMethods.None,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// A body read up to <paramref name="maxBytes"/>; null when it is longer, so it can't be read. The length the
    /// headers give is checked first.
    /// </summary>
    public static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total > maxBytes ? null : buffer[..total];
        }
    }
}
