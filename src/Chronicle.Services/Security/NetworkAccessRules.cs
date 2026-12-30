using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Chronicle.Services.Security;

/// <summary>Which addresses may connect. Entries are written as the admin typed them; see <see cref="NetworkAccessRules"/>.</summary>
public sealed record NetworkAccessConfig(
    IReadOnlyList<string> Allowed,
    IReadOnlyList<string> Blocked,
    IReadOnlyList<string> Proxies)
{
    /// <summary>Chronicle's own network only. A container's own network is not the owner's, so it allows private addresses.</summary>
    public static NetworkAccessConfig Default(bool inContainer) => new([inContainer ? "private" : "local"], [], []);
}

/// <summary>
/// The rules compiled for matching. An entry is one of: <c>local</c>, <c>private</c>, <c>any</c>, one address, a CIDR range,
/// a first-last range, a wildcard (<c>192.168.1.*</c>) or a host name. This computer is always allowed, a block beats an
/// allow, and anything not allowed is refused.
/// </summary>
public sealed partial class NetworkAccessRules
{
    private readonly List<Func<IPAddress, bool>> _allowed;
    private readonly List<Func<IPAddress, bool>> _blocked;
    private readonly List<Func<IPAddress, bool>> _proxies;
    private readonly IReadOnlyList<IPNetwork> _localNetworks;
    private readonly HashSet<IPAddress> _ownAddresses;

    private NetworkAccessRules(IReadOnlyList<IPNetwork> localNetworks, IEnumerable<IPAddress> ownAddresses,
        List<Func<IPAddress, bool>> allowed, List<Func<IPAddress, bool>> blocked, List<Func<IPAddress, bool>> proxies)
    {
        _localNetworks = localNetworks;
        _ownAddresses = ownAddresses.Select(Normalise).ToHashSet();
        (_allowed, _blocked, _proxies) = (allowed, blocked, proxies);
    }

    /// <param name="resolve">Looks up a host name; an empty result means it matches nothing.</param>
    public static NetworkAccessRules Compile(NetworkAccessConfig config, IReadOnlyList<IPNetwork> localNetworks,
        IEnumerable<IPAddress> ownAddresses, Func<string, IReadOnlyList<IPAddress>> resolve)
    {
        List<Func<IPAddress, bool>> Matchers(IEnumerable<string> entries) =>
            entries.Select(e => Parse(e, localNetworks, resolve)).OfType<Func<IPAddress, bool>>().ToList();

        return new NetworkAccessRules(localNetworks, ownAddresses,
            Matchers(config.Allowed), Matchers(config.Blocked), Matchers(config.Proxies));
    }

    public bool IsAllowed(IPAddress address)
    {
        var a = Normalise(address);
        if (IsThisComputer(a)) return true;
        if (_blocked.Any(m => m(a))) return false;
        return _allowed.Any(m => m(a));
    }

    /// <summary>
    /// The address the rules apply to. X-Forwarded-For is believed only from this computer or a listed proxy, read from the
    /// right, so nobody can get in by claiming another address.
    /// </summary>
    public IPAddress ClientAddress(IPAddress peer, string? forwardedFor)
    {
        var client = Normalise(peer);
        if (string.IsNullOrWhiteSpace(forwardedFor)) return client;
        var chain = forwardedFor.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = chain.Length - 1; i >= 0 && IsTrustedForwarder(client); i--)
        {
            if (ForwardedAddress(chain[i]) is not { } next) break;
            client = next;
        }
        return client;
    }

    private bool IsTrustedForwarder(IPAddress a) => IsThisComputer(a) || _proxies.Any(m => m(a));

    private bool IsThisComputer(IPAddress a) => IPAddress.IsLoopback(a) || _ownAddresses.Contains(a);

    private static IPAddress? ForwardedAddress(string text) =>
        // "1.2.3.4", "1.2.3.4:567", "2001:db8::1" or "[2001:db8::1]:567"
        IPAddress.TryParse(text, out var a) ? Normalise(a)
        : IPEndPoint.TryParse(text, out var end) ? Normalise(end.Address)
        : null;

    public static IPAddress Normalise(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) return a.MapToIPv4();
        // The zone ("%12") names an interface on this computer, not the other device.
        return a.AddressFamily == AddressFamily.InterNetworkV6 && a.ScopeId != 0 ? new IPAddress(a.GetAddressBytes()) : a;
    }

    /// <summary>Why an entry cannot be used, or null when it can.</summary>
    public static string? Problem(string entry) =>
        Parse(entry, [], _ => []) is null
            ? $"'{entry}' is not local, private, any, an address, a range, a wildcard or a host name."
            : null;

    private static Func<IPAddress, bool>? Parse(string entry, IReadOnlyList<IPNetwork> localNetworks,
        Func<string, IReadOnlyList<IPAddress>> resolve)
    {
        var text = (entry ?? "").Trim();
        switch (text.ToLowerInvariant())
        {
            case "": return null;
            case "any" or "*": return _ => true;
            case "local": return a => localNetworks.Any(n => Contains(n, a));
            case "private": return IsPrivate;
        }

        if (text.Contains('/')) return ParseCidr(text);
        if (text.Contains('*')) return ParseWildcard(text);
        if (IPAddress.TryParse(text, out var single))
        {
            // TryParse also takes "10" or "10.1" as shorthand, which is never what was meant.
            if (single.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3) return null;
            var wanted = Normalise(single);
            return a => a.Equals(wanted);
        }
        if (text.Contains('-') && ParseRange(text) is { } range) return range;
        if (!HostName().IsMatch(text) || !text.Any(char.IsLetter)) return null;

        var addresses = resolve(text).Select(Normalise).ToHashSet();
        return addresses.Contains;
    }

    private static Func<IPAddress, bool>? ParseCidr(string text)
    {
        var slash = text.IndexOf('/');
        if (!IPAddress.TryParse(text[..slash], out var address) || !int.TryParse(text[(slash + 1)..], out var prefix)) return null;
        address = Normalise(address);
        if (prefix < 0 || prefix > address.GetAddressBytes().Length * 8) return null;
        var network = NetworkOf(address, prefix);
        return a => Contains(network, a);
    }

    private static Func<IPAddress, bool>? ParseWildcard(string text)
    {
        var parts = text.Split('.');
        if (parts.Length != 4) return null;
        var bytes = new byte?[4];
        for (var i = 0; i < 4; i++)
        {
            if (parts[i] == "*") continue;
            if (!byte.TryParse(parts[i], out var b)) return null;
            bytes[i] = b;
        }
        return a => a.AddressFamily == AddressFamily.InterNetwork
                    && a.GetAddressBytes().Select((b, i) => bytes[i] is null || bytes[i] == b).All(x => x);
    }

    private static Func<IPAddress, bool>? ParseRange(string text)
    {
        var parts = text.Split('-', 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out var first)) return null;
        first = Normalise(first);
        var end = parts[1];
        // "192.168.1.10-20": only the last number of the end address.
        if (first.AddressFamily == AddressFamily.InterNetwork && byte.TryParse(end, out _))
            end = $"{string.Join('.', first.GetAddressBytes().Take(3))}.{end}";
        if (!IPAddress.TryParse(end, out var last)) return null;
        last = Normalise(last);
        if (first.AddressFamily != last.AddressFamily) return null;

        byte[] low = first.GetAddressBytes(), high = last.GetAddressBytes();
        if (low.AsSpan().SequenceCompareTo(high) > 0) return null;
        return a => a.AddressFamily == first.AddressFamily
                    && a.GetAddressBytes() is var x
                    && x.AsSpan().SequenceCompareTo(low) >= 0 && x.AsSpan().SequenceCompareTo(high) <= 0;
    }

    private static bool Contains(IPNetwork network, IPAddress a) =>
        network.BaseAddress.AddressFamily == a.AddressFamily && network.Contains(a);

    private static IPNetwork NetworkOf(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xFF << (8 - Math.Clamp(prefix - i * 8, 0, 8)));
        return new IPNetwork(new IPAddress(bytes), prefix);
    }

    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10"),
    ];

    private static bool IsPrivate(IPAddress a) => PrivateNetworks.Any(n => Contains(n, a));

    /// <summary>The networks this computer is on, and its own addresses on them.</summary>
    public static (List<IPNetwork> Networks, List<IPAddress> Own) ThisComputer()
    {
        var networks = new List<IPNetwork>();
        var own = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var address = Normalise(unicast.Address);
                own.Add(address);
                if (unicast.PrefixLength > 0) networks.Add(NetworkOf(address, unicast.PrefixLength));
            }
        }
        return (networks.Distinct().ToList(), own);
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9_-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9_-]*[A-Za-z0-9])?)*\.?$")]
    private static partial Regex HostName();
}
