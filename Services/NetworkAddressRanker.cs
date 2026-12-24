using System.Net.NetworkInformation;

namespace ChurchDisplayApp.Services;

/// <summary>One IPv4 address on one network adapter, as far as choosing the remote's address is concerned.</summary>
public sealed record AdapterAddress(
    string Address,
    string AdapterName,
    string AdapterDescription,
    NetworkInterfaceType Type,
    bool HasGateway);

/// <summary>
/// Orders this PC's addresses by how likely a phone on the church Wi-Fi can reach them. Pure, so it can be
/// tested without network hardware.
/// </summary>
public static class NetworkAddressRanker
{
    // Adapters a phone can almost never reach: hypervisors, containers, VPNs, tunnels.
    private static readonly string[] VirtualHints =
    {
        "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "wsl", "docker", "loopback",
        "vpn", "tap-", "tap ", "tun", "wireguard", "tailscale", "zerotier", "hamachi", "npcap", "bluetooth",
        "teredo", "isatap", "pseudo"
    };

    public static bool LooksVirtual(AdapterAddress a)
    {
        var text = (a.AdapterName + " " + a.AdapterDescription).ToLowerInvariant();
        return VirtualHints.Any(text.Contains)
            || a.Type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback or NetworkInterfaceType.Ppp;
    }

    /// <summary>Higher is better. Physical Ethernet or Wi-Fi with a router (gateway) scores highest.</summary>
    public static int Score(AdapterAddress a)
    {
        var score = 0;
        if (a.HasGateway) score += 100;
        if (a.Type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
            score += 50;
        if (LooksVirtual(a)) score -= 200;
        if (IsPrivateLan(a.Address)) score += 10;
        return score;
    }

    /// <summary>Usable addresses, best first. Link-local and loopback addresses are never offered.</summary>
    public static IReadOnlyList<AdapterAddress> Rank(IEnumerable<AdapterAddress> addresses) =>
        addresses
            .Where(a => !a.Address.StartsWith("169.254.", StringComparison.Ordinal)
                        && !a.Address.StartsWith("127.", StringComparison.Ordinal))
            .OrderByDescending(Score)
            .ThenBy(a => a.AdapterName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Addresses worth offering the operator as alternatives: the best one plus any other that is not
    /// obviously virtual.
    /// </summary>
    public static IReadOnlyList<AdapterAddress> PlausibleChoices(IReadOnlyList<AdapterAddress> ranked) =>
        ranked.Where((a, i) => i == 0 || !LooksVirtual(a)).ToList();

    private static bool IsPrivateLan(string address) =>
        address.StartsWith("192.168.", StringComparison.Ordinal)
        || address.StartsWith("10.", StringComparison.Ordinal)
        || (address.StartsWith("172.", StringComparison.Ordinal)
            && int.TryParse(address.Split('.')[1], out var second) && second is >= 16 and <= 31);
}
