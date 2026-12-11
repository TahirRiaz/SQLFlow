using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using SqlFlow.Core;

namespace SqlFlow.Acquire.Runtime;

/// <summary>
/// The addresses an outbound HTTP request of a flow may connect to. Public addresses are reachable. Loopback is reachable
/// only when the process allows it (<see cref="AllowLoopbackVariable"/>: a local stub, a test). Private ranges (10/8,
/// 172.16/12, 192.168/16, 100.64/10, fc00::/7, fec0::/10) are reachable only when the deployment lists them
/// (<see cref="PrivateNetworksVariable"/>): an API behind a private endpoint, or any target of a host integrated into a
/// private network, resolves to one. Link-local addresses (the cloud metadata services answer on 169.254.169.254),
/// unspecified, multicast and reserved addresses, the Azure wireserver and the other cloud metadata addresses are never
/// reachable, whatever a deployment lists. An IPv6 address that carries an IPv4 one (mapped, compatible, NAT64, 6to4) is
/// judged as that IPv4 address, which is where a connection to it ends up. The policy applies to an address written in a
/// URL (<see cref="UrlGuard"/>) and to every address a host name resolves to when the connection opens
/// (<see cref="HttpClientBuilder"/>), so a name cannot reach what the address written out could not.
/// </summary>
public sealed record NetworkPolicy
{
    /// <summary>The deployment setting that lists the private ranges a flow may reach: CIDR ranges or single addresses.</summary>
    public const string PrivateNetworksVariable = "SQLFLOW_ACQUIRE_PRIVATE_NETWORKS";

    /// <summary>The process switch that lets a flow reach a loopback address (<c>true</c>).</summary>
    public const string AllowLoopbackVariable = "SQLFLOW_ACQUIRE_ALLOW_LOOPBACK";

    private static readonly IPNetwork[] PrivateRanges =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fec0::/10"),
    ];

    /// <summary>Addresses no deployment reaches: the Azure wireserver, and the cloud metadata services outside link-local.</summary>
    private static readonly IPAddress[] PlatformAddresses =
    [
        IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("fd00:ec2::254"),
    ];

    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork Ipv4Compatible = IPNetwork.Parse("::/96");
    private static readonly ConcurrentDictionary<string, IReadOnlyList<IPNetwork>> Parsed = new(StringComparer.Ordinal);

    /// <summary>Whether loopback addresses are reachable.</summary>
    public bool AllowLoopback { get; init; }

    /// <summary>The private ranges the deployment reaches.</summary>
    public IReadOnlyList<IPNetwork> PrivateNetworks { get; init; } = [];

    /// <summary>
    /// The policy this process's environment sets: loopback when <see cref="AllowLoopbackVariable"/> is <c>true</c>, and the
    /// ranges <see cref="PrivateNetworksVariable"/> lists. With neither set, public addresses only.
    /// </summary>
    public static NetworkPolicy FromEnvironment() => new()
    {
        AllowLoopback = Environment.GetEnvironmentVariable(AllowLoopbackVariable) is { } loopback
            && loopback.Trim().Equals("true", StringComparison.OrdinalIgnoreCase),
        PrivateNetworks = ParseNetworks(Environment.GetEnvironmentVariable(PrivateNetworksVariable), PrivateNetworksVariable),
    };

    /// <summary>
    /// The ranges a setting lists: CIDR ranges (<c>10.20.0.0/16</c>, <c>fd12:3456::/48</c>) or single addresses, separated by
    /// commas, semicolons or white space. An entry that is neither is refused, naming the setting and the entry.
    /// </summary>
    public static IReadOnlyList<IPNetwork> ParseNetworks(string? text, string setting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        // A refused entry is not cached (GetOrAdd keeps nothing when the factory throws), so each read names it again.
        return Parsed.GetOrAdd(text.Trim(), value =>
        {
            var networks = new List<IPNetwork>();
            foreach (var entry in value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (IPNetwork.TryParse(entry, out var network))
                {
                    networks.Add(network);
                }
                else if (IPAddress.TryParse(entry, out var single))
                {
                    networks.Add(new IPNetwork(single, single.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
                }
                else
                {
                    throw new SqlFlowException(
                        $"{setting} lists '{entry}', which is not a CIDR range such as 10.20.0.0/16 or fd12:3456::/48, nor an address.");
                }
            }

            return networks;
        });
    }

    /// <summary>Why a flow may not connect to <paramref name="address"/>, or null when it may.</summary>
    public string? Refusal(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var ip = Embedded(address);
        if (IPAddress.IsLoopback(ip))
        {
            return AllowLoopback ? null : $"a loopback address, which only a process with {AllowLoopbackVariable}=true reaches";
        }

        if (PlatformAddresses.Any(p => p.Equals(ip)))
        {
            return "an address of the cloud platform itself (its wireserver or metadata service), which no deployment reaches";
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            switch (b[0])
            {
                case 0:
                    return "an unspecified address";
                case 169 when b[1] == 254:
                    return "a link-local address, where the cloud metadata services answer, which no deployment reaches";
                case >= 224:
                    return "a multicast or reserved address";
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None))
            {
                return "an unspecified address";
            }

            if (ip.IsIPv6LinkLocal)
            {
                return "a link-local address, which no deployment reaches";
            }

            if (ip.IsIPv6Multicast)
            {
                return "a multicast address";
            }
        }
        else
        {
            return $"an address of the {ip.AddressFamily} family";
        }

        if (PrivateRanges.Any(r => r.Contains(ip)) && !PrivateNetworks.Any(n => n.Contains(ip)))
        {
            return $"a private address, which a flow reaches only when the deployment lists its range under {PrivateNetworksVariable}";
        }

        return null;
    }

    /// <summary>Two policies are equal when they reach the same addresses: the same loopback switch and the same ranges, in order.</summary>
    public bool Equals(NetworkPolicy? other)
        => other is not null && AllowLoopback == other.AllowLoopback && PrivateNetworks.SequenceEqual(other.PrivateNetworks);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AllowLoopback);
        foreach (var network in PrivateNetworks)
        {
            hash.Add(network);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// The IPv4 address an IPv6 address carries (mapped, IPv4-compatible, NAT64, 6to4), which is where a connection to it
    /// ends up; the address itself otherwise. The unspecified and loopback IPv6 addresses carry none.
    /// </summary>
    private static IPAddress Embedded(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        if (Nat64.Contains(address) || Ipv4Compatible.Contains(address))
        {
            return new IPAddress(bytes[12..16]);
        }

        return SixToFour.Contains(address) ? new IPAddress(bytes[2..6]) : address;
    }
}
