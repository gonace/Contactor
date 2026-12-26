using System.Diagnostics;
using System.Net;
using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Tasmota;
using Contactor.Boards.Velleman;
using Contactor.Web.Features.Boards;

namespace Contactor.Web.Features.Discovery;

/// <summary>The makes a search finds.</summary>
public enum DeviceMake
{
    Tasmota,
    Shelly,

    /// <summary>The Velleman VM208, which takes no login.</summary>
    Vm208,

    /// <summary>A Devantech ETH relay board, asked on its binary command port rather than its web server.</summary>
    Devantech,
}

/// <summary>
/// One address a search asks: where its device's web server is (<see cref="Endpoint"/>, the address on port 80), and
/// where a Devantech board takes its binary commands (<see cref="Tcp"/>, the address on port 17494).
/// </summary>
public sealed record SearchAddress(IPAddress Address, BoardEndpoint Endpoint, BoardEndpoint Tcp)
{
    /// <summary>
    /// The device's web server, port 80 for every make asked there (<c>WEB_PORT</c>; Shelly's "RPC Channels"; the
    /// VM208's <c>AsyncWebServer server(80)</c>).
    /// </summary>
    public const int Port = 80;

    /// <summary>
    /// One place for both: where the app may only use some ports of one host (the public demo), each port is asked as
    /// a web server and as a Devantech board.
    /// </summary>
    public SearchAddress(IPAddress address, BoardEndpoint endpoint)
        : this(address, endpoint, endpoint)
    {
    }

    public static SearchAddress At(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var host = address.ToString();
        return new SearchAddress(address, new BoardEndpoint(host, Port), new BoardEndpoint(host, DevantechApi.DefaultPort));
    }
}

/// <summary>A device a search found: where, which make, and what its probe read.</summary>
public sealed record FoundDevice(SearchAddress Where, DeviceMake Make, DeviceProbe Probe)
{
    /// <summary>Where the device is saved and asked again: a Devantech board's command port, any other's web server.</summary>
    public BoardEndpoint Endpoint => Make == DeviceMake.Devantech ? Where.Tcp : Where.Endpoint;

    /// <summary>Whether the device asks for a password, which the person types when adding it.</summary>
    public bool NeedsPassword => Probe.Outcome is DeviceProbeOutcome.PasswordNeeded or DeviceProbeOutcome.PasswordRefused;
}

/// <summary>Where a search is: how many addresses are asked so far, of how many, and the device just found, if any.</summary>
public sealed record SearchUpdate(int Asked, int Total, FoundDevice? Found);

/// <summary>
/// "Find devices on the network": asks each address of one /24 whether a Tasmota, a Shelly Gen2+ device, a Velleman
/// VM208 or a Devantech board answers (<see cref="TasmotaProbe"/>, <see cref="ShellyProbe"/>, <see cref="Vm208Probe"/>,
/// <see cref="DevantechProbe"/>), at most <see cref="MaxAtOnce"/> addresses at a time for every search together (it is
/// one for the app), each request timing out after <see cref="RequestTimeout"/> on the app's
/// <see cref="TimeProvider"/>. Only reads, never a password, never anything that switches a relay or changes a setting.
/// On the web server, asks Tasmota first; Shelly, then the VM208, only when something answered that isn't Tasmota, as
/// an address where nothing answers has no web server at all. At the same time it asks the address as a Devantech board
/// on its command port, which may answer where no web server does, so an address takes no longer than before.
/// </summary>
public sealed partial class DeviceSearch : IDisposable
{
    /// <summary>How many addresses are asked at the same time, by every search together.</summary>
    public const int MaxAtOnce = 32;

    /// <summary>How long one request may take: a device on the local network answers well within it.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long the host names of the boards saved may take to resolve, all of them together.</summary>
    public static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How many host names are resolved before a search; the app has far fewer boards.</summary>
    public const int MaxHostsResolved = 64;

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeviceSearch> _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    // The one limit for every search at once: two phones searching together still ask MaxAtOnce addresses at a time.
    private readonly SemaphoreSlim _slots = new(MaxAtOnce, MaxAtOnce);
    private int _waiting;

    public DeviceSearch(TimeProvider timeProvider, ILogger<DeviceSearch> logger)
        : this(timeProvider, logger, (host, token) => Dns.GetHostAddressesAsync(host, System.Net.Sockets.AddressFamily.InterNetwork, token))
    {
    }

    /// <summary>With its own way to resolve a host name, for the tests.</summary>
    public DeviceSearch(TimeProvider timeProvider, ILogger<DeviceSearch> logger, Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        _timeProvider = timeProvider;
        _logger = logger;
        _resolve = resolve;
    }

    /// <summary>How many addresses are being asked now, by every search together; at most <see cref="MaxAtOnce"/>.</summary>
    public int Asking => MaxAtOnce - _slots.CurrentCount;

    /// <summary>How many addresses wait for their turn, while <see cref="MaxAtOnce"/> others are being asked.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// The IPv4 addresses of each of <paramref name="hosts"/> (the boards' saved hosts): an address as it is, a host name
    /// as it resolves, all of them within <see cref="ResolveTimeout"/>, at most <see cref="MaxHostsResolved"/> names. A
    /// name that doesn't resolve in time, or at all, has none, so it is simply not matched. A board saved by its name is
    /// then skipped in the search and shown as already in the app, as one saved by its address is.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>> ResolveAsync(IEnumerable<string?> hosts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        var result = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        List<string> names = [];
        foreach (var host in hosts.OfType<string>().Select(h => h.Trim()).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(host, out var address))
            {
                result[host] = SearchNetwork.ToIPv4(address) is { } v4 ? [v4] : [];
            }
            else if (names.Count < MaxHostsResolved)
            {
                names.Add(host);
            }
            else
            {
                result[host] = [];
            }
        }

        using var timer = new CancellationTokenSource(ResolveTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var lookups = names.Select(name => (Name: name, Task: Lookup(name, linked.Token))).ToList();
        try
        {
            await Task.WhenAll(lookups.Select(l => l.Task)).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A name that failed or took too long has no address; the others keep theirs.
        }

        foreach (var (name, task) in lookups)
        {
            result[name] = task.IsCompletedSuccessfully
                ? [.. task.Result.Select(SearchNetwork.ToIPv4).OfType<IPAddress>().Distinct()]
                : [];
            if (!task.IsCompleted)
            {
                // Observed when it ends, so a late failure is never unobserved.
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            else if (task.IsFaulted)
            {
                _ = task.Exception;
            }
        }

        return result;
    }

    /// <summary>
    /// The addresses to ask on <paramref name="network"/>: .1 to .254, without <paramref name="skip"/> (the boards
    /// already saved, and the machine's own addresses).
    /// </summary>
    public static IReadOnlyList<SearchAddress> Addresses(SearchNetwork network, IEnumerable<IPAddress> skip)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(skip);
        var skipped = skip.Select(SearchNetwork.ToIPv4).OfType<IPAddress>().ToHashSet();
        return [.. Enumerable.Range(SearchNetwork.FirstHost, SearchNetwork.LastHost)
            .Select(network.Address)
            .Where(a => !skipped.Contains(a))
            .Select(SearchAddress.At)];
    }

    public void Dispose()
    {
        _slots.Dispose();
    }

    // A turn given back; when the app stops, the limit may be gone before a search's last request ends.
    private void ReleaseSlot()
    {
        try
        {
            _slots.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // One name's lookup; one that throws at once, instead of failing its task, is a name that didn't resolve.
    private Task<IPAddress[]> Lookup(string name, CancellationToken cancellationToken)
    {
        try
        {
            return _resolve(name, cancellationToken);
        }
        catch (Exception ex)
        {
            return Task.FromException<IPAddress[]>(ex);
        }
    }

    /// <summary>The most ports a search asks where the app may only use one host's ports (the public demo's ~21).</summary>
    public const int MaxPorts = SearchNetwork.LastHost;

    /// <summary>
    /// Where the app may only use some board addresses (<see cref="BoardAddressLimit"/>, the public demo: 127.0.0.1 at a
    /// visitor's own ports), the search asks no network but that host at each of those ports, at most
    /// <see cref="MaxPorts"/>, without the ones <paramref name="skip"/> names (the boards already saved). Exactly the
    /// addresses the app may save, so a visitor's search never reaches another visitor's ports or anything else. Empty
    /// without the limit, or with a limit that allows nothing.
    /// </summary>
    public static IReadOnlyList<SearchAddress> LimitedAddresses(BoardAddressLimit limit, IEnumerable<BoardEndpoint> skip)
    {
        ArgumentNullException.ThrowIfNull(limit);
        ArgumentNullException.ThrowIfNull(skip);
        if (limit.Host is not { Length: > 0 } host || limit.Ports is not { Count: > 0 } ports || !IPAddress.TryParse(host, out var address))
        {
            return [];
        }

        var skipped = skip.ToHashSet();
        return [.. Enumerable.Range(ports.First, Math.Min(ports.Count, MaxPorts))
            .Select(port => new BoardEndpoint(host, port))
            .Where(endpoint => limit.Allows(endpoint) && !skipped.Contains(endpoint))
            .Select(endpoint => new SearchAddress(address, endpoint))];
    }

    /// <summary>
    /// Asks every address, at most <see cref="MaxAtOnce"/> at a time together with every other search running, and
    /// reports each address asked and each device found to <paramref name="report"/>, one report at a time. Ends when
    /// every address is asked, or at once when <paramref name="cancellationToken"/> is cancelled ("Stop", or the page
    /// closed): then throws <see cref="OperationCanceledException"/>, and nothing more is reported.
    /// </summary>
    public async Task SearchAsync(IReadOnlyList<SearchAddress> addresses, Action<SearchUpdate> report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(report);
        LogStarted(addresses.Count);
        using var http = DeviceProbe.NewHttpClient();
        var asked = 0;
        var found = 0;
        var reporting = new Lock();
        await Parallel.ForEachAsync(
            addresses,
            new ParallelOptions { MaxDegreeOfParallelism = MaxAtOnce, CancellationToken = cancellationToken },
            async (address, token) =>
            {
                // A turn among every search's addresses; a search cancelled while it waits takes none.
                Interlocked.Increment(ref _waiting);
                try
                {
                    await _slots.WaitAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _waiting);
                }

                FoundDevice? device;
                try
                {
                    device = await AskAsync(http, address, "", token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    // Anything a probe didn't expect is that address's alone: it counts as nothing found, so the search
                    // goes on with the others. Only the search's own cancellation ends it. The search sends no password.
                    LogAskFailed(ex);
                    device = null;
                }
                finally
                {
                    ReleaseSlot();
                }

                lock (reporting)
                {
                    token.ThrowIfCancellationRequested();
                    asked++;
                    if (device is not null)
                    {
                        found++;
                    }

                    report(new SearchUpdate(asked, addresses.Count, device));
                }
            }).ConfigureAwait(false);
        LogEnded(addresses.Count, found);
    }

    /// <summary>
    /// Asks one address for a device of any make: on its web server in the order of <see cref="DeviceMake"/>, and at the
    /// same time as a Devantech board on its command port. The first that finds a device stops the other, which could
    /// only find nothing there (in the public demo both go to the same port). Null when there is none. With a
    /// <paramref name="password"/>, a device that asks for one is read with it (when a person adds it).
    /// </summary>
    public async Task<FoundDevice?> AskAsync(HttpClient http, SearchAddress address, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        using var other = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var web = FirstAsync(token => AskWebAsync(http, address, password, token), other, cancellationToken);
        var devantech = FirstAsync(
            async token => Device(address, DeviceMake.Devantech, await DevantechProbe.AskAsync(address.Tcp, password, _timeProvider, RequestTimeout, token).ConfigureAwait(false)),
            other,
            cancellationToken);
        await Task.WhenAll(web, devantech).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return web.Result ?? devantech.Result;
    }

    // One of the two ways an address is asked: when it finds a device, the other is stopped; stopped by the other, it
    // found nothing. Throws OperationCanceledException only when the search is.
    private static async Task<FoundDevice?> FirstAsync(Func<CancellationToken, Task<FoundDevice?>> ask, CancellationTokenSource other, CancellationToken cancellationToken)
    {
        try
        {
            if (await ask(other.Token).ConfigureAwait(false) is not { } found)
            {
                return null;
            }

            await other.CancelAsync().ConfigureAwait(false);
            return found;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && other.IsCancellationRequested)
        {
            return null;
        }
    }

    // The web server: Tasmota, then Shelly and the VM208 only when something answered.
    private async Task<FoundDevice?> AskWebAsync(HttpClient http, SearchAddress address, string password, CancellationToken cancellationToken)
    {
        var tasmota = await TasmotaProbe.AskAsync(http, address.Endpoint, password, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (Device(address, DeviceMake.Tasmota, tasmota) is { } device)
        {
            return device;
        }

        if (tasmota.Outcome == DeviceProbeOutcome.NoAnswer)
        {
            return null;
        }

        var shelly = await ShellyProbe.AskAsync(http, address.Endpoint, password, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (Device(address, DeviceMake.Shelly, shelly) is { } switchBox)
        {
            return switchBox;
        }

        var vm208 = await Vm208Probe.AskAsync(http, address.Endpoint, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false);
        return Device(address, DeviceMake.Vm208, vm208);
    }

    /// <summary>Asks one make again at a device's address, with the password a person typed for it.</summary>
    public async Task<DeviceProbe> AskAgainAsync(FoundDevice device, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        using var http = DeviceProbe.NewHttpClient();
        var endpoint = device.Endpoint;
        return device.Make switch
        {
            DeviceMake.Tasmota => await TasmotaProbe.AskAsync(http, endpoint, password, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false),
            DeviceMake.Shelly => await ShellyProbe.AskAsync(http, endpoint, password, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false),

            // It takes no login: the password is never sent.
            DeviceMake.Vm208 => await Vm208Probe.AskAsync(http, endpoint, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false),
            DeviceMake.Devantech => await DevantechProbe.AskAsync(endpoint, password, _timeProvider, RequestTimeout, cancellationToken).ConfigureAwait(false),
            _ => throw new UnreachableException($"No probe for {device.Make}."),
        };
    }

    private static FoundDevice? Device(SearchAddress address, DeviceMake make, DeviceProbe probe)
    {
        return probe.Outcome is DeviceProbeOutcome.Found or DeviceProbeOutcome.PasswordNeeded or DeviceProbeOutcome.PasswordRefused
            ? new FoundDevice(address, make, probe)
            : null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Searching {Count} addresses for devices")]
    private partial void LogStarted(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Searched {Count} addresses for devices and found {Found}")]
    private partial void LogEnded(int count, int found);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Asking an address for devices failed; counted as nothing found")]
    private partial void LogAskFailed(Exception exception);
}
