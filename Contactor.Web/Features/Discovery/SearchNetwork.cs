using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Contactor.Web.Features.Access;

namespace Contactor.Web.Features.Discovery;

/// <summary>Where the network to search was taken from.</summary>
public enum SearchNetworkSource
{
    /// <summary>The address of the phone or computer that opened the page: searched at once.</summary>
    Phone,

    /// <summary>
    /// The same, but on one of the machine's own networks: with host networking that is the home network, behind a
    /// proxy container it is Docker's. Not searched at once: the person checks the field, prefilled with it.
    /// </summary>
    PhoneOnOwnNetwork,

    /// <summary>The addresses of the boards already saved.</summary>
    Boards,

    /// <summary>Nothing to go by: the person checks the field, prefilled with <see cref="SearchNetwork.Default"/>.</summary>
    Default,
}

/// <summary>
/// A network address of the machine the app runs on, with its prefix length and its network's gateway, when it has one
/// (e.g. Docker's 172.17.0.2/16, gateway 172.17.0.1).
/// </summary>
public sealed record OwnAddress(IPAddress Address, int PrefixLength, IPAddress? Gateway = null)
{
    /// <summary>
    /// Whether <paramref name="address"/> is this address itself or its network's gateway: what a request looks like that
    /// the machine itself, or Docker for it, passed on (through the host's port, Docker's proxy sends it from the
    /// gateway).
    /// </summary>
    public bool IsSelfOrGateway(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return SearchNetwork.ToIPv4(address) is { } ipv4
            && (ipv4.Equals(Address) || (Gateway is not null && ipv4.Equals(SearchNetwork.ToIPv4(Gateway))));
    }

    /// <summary>Whether <paramref name="address"/> is on this address's network.</summary>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var own = Address.GetAddressBytes();
        var other = SearchNetwork.ToIPv4(address)?.GetAddressBytes();
        if (other is null || own.Length != 4 || PrefixLength is < 0 or > 32)
        {
            return false;
        }

        var mask = PrefixLength == 0 ? 0u : uint.MaxValue << (32 - PrefixLength);
        return (BitConverter.ToUInt32([.. own.Reverse()]) & mask) == (BitConverter.ToUInt32([.. other.Reverse()]) & mask);
    }

    /// <summary>
    /// The IPv4 addresses of this machine's network interfaces that are up, loopback left out, each with its interface's
    /// IPv4 gateway on its network, if any. In the image, the app runs in Docker on the bridge network: these are
    /// Docker's (e.g. 172.17.0.2/16, gateway 172.17.0.1) and say nothing about the home network. Empty when they can't be
    /// read.
    /// </summary>
    public static IReadOnlyList<OwnAddress> Read()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n =>
                {
                    var properties = n.GetIPProperties();
                    var gateways = properties.GatewayAddresses
                        .Select(g => g.Address)
                        .Where(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any))
                        .ToList();
                    return properties.UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                        .Select(a =>
                        {
                            var own = new OwnAddress(a.Address, a.PrefixLength);
                            return own with { Gateway = gateways.FirstOrDefault(own.Contains) };
                        });
                })];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }
}

/// <summary>
/// One network of 254 addresses to search for devices, by its first three numbers ("192.168.1": 192.168.1.1 to
/// 192.168.1.254). Only a private IPv4 network (<see cref="IsSearchable"/>), at most one /24 per search.
/// </summary>
public sealed record SearchNetwork(byte First, byte Second, byte Third)
{
    /// <summary>The field's text when there is nothing to go by: the most common home network.</summary>
    public static SearchNetwork Default { get; } = new(192, 168, 1);

    /// <summary>The first and last address searched, after the network's three numbers.</summary>
    public const int FirstHost = 1;

    public const int LastHost = 254;

    /// <summary>"192.168.1", as the field shows it.</summary>
    public string Text => string.Create(CultureInfo.InvariantCulture, $"{First}.{Second}.{Third}");

    /// <summary>The address with this last number, e.g. 192.168.1.23.</summary>
    public IPAddress Address(int host)
    {
        return new IPAddress([First, Second, Third, (byte)host]);
    }

    /// <summary>Whether <paramref name="address"/> is one of this network's.</summary>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return ToIPv4(address)?.GetAddressBytes() is [var a, var b, var c, _] && a == First && b == Second && c == Third;
    }

    /// <summary>
    /// What someone typed in "Network to search": three numbers ("192.168.1"), or a whole address ("192.168.1.23"), whose
    /// network is taken. Null when it isn't one, or isn't a network that may be searched.
    /// </summary>
    public static SearchNetwork? Parse(string? text)
    {
        var parts = (text ?? "").Trim().Split('.');
        if (parts.Length is < 3 or > 4)
        {
            return null;
        }

        var numbers = new byte[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length is 0 or > 3 || !byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return Of(new IPAddress(numbers));
    }

    /// <summary>The network of <paramref name="address"/>, or null when it isn't one that may be searched.</summary>
    public static SearchNetwork? Of(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return IsSearchable(address) && ToIPv4(address)!.GetAddressBytes() is [var a, var b, var c, _] ? new SearchNetwork(a, b, c) : null;
    }

    /// <summary>
    /// Whether the address is on a network that may be searched: IPv4 (also given as IPv6, ::ffff:a.b.c.d), on a local
    /// network as <see cref="ThisNetwork.Contains"/> counts it, and not loopback (that is the app's own machine). So never
    /// a public address.
    /// </summary>
    public static bool IsSearchable(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return ToIPv4(address) is { } ipv4 && !IPAddress.IsLoopback(ipv4) && ThisNetwork.Contains(ipv4);
    }

    /// <summary>The address as IPv4, or null when it is an IPv6 address.</summary>
    public static IPAddress? ToIPv4(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetwork ? address : null;
    }

    /// <summary>
    /// The network to search, in this order: (1) the phone's: the address the page was opened from, when it may be
    /// searched and isn't one of the machine's own addresses or the gateway of one of its networks (in Docker, a request
    /// through the host's port comes from Docker's gateway, and through a tunnel from loopback). When that address is on
    /// one of the machine's own networks, it is <see cref="SearchNetworkSource.PhoneOnOwnNetwork"/>, for the person to
    /// check first: with host networking, or in development, that is the phone's network, but behind a proxy container
    /// (nginx on the same compose network) it is Docker's. (2) The one most of the saved boards are on, by their IP
    /// addresses (the first board's on a tie). (3) None: the person checks the field, prefilled with
    /// <see cref="Default"/>.
    /// </summary>
    public static (SearchNetwork Network, SearchNetworkSource Source) Guess(IPAddress? phone, IEnumerable<string?> boardHosts, IReadOnlyList<OwnAddress> own)
    {
        ArgumentNullException.ThrowIfNull(boardHosts);
        ArgumentNullException.ThrowIfNull(own);
        if (phone is not null && Of(phone) is { } fromPhone && !own.Any(a => a.IsSelfOrGateway(phone)))
        {
            return (fromPhone, own.Any(a => a.Contains(phone)) ? SearchNetworkSource.PhoneOnOwnNetwork : SearchNetworkSource.Phone);
        }

        var fromBoards = boardHosts
            .Select(h => IPAddress.TryParse(h?.Trim(), out var address) ? Of(address) : null)
            .OfType<SearchNetwork>()
            .Select((network, order) => (network, order))
            .GroupBy(n => n.network)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(n => n.order))
            .Select(g => g.Key)
            .FirstOrDefault();
        return fromBoards is not null ? (fromBoards, SearchNetworkSource.Boards) : (Default, SearchNetworkSource.Default);
    }
}
