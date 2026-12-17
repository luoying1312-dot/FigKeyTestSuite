using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace FigKeyTestSuite.Core.Comm;

/// <summary>
/// Module IP 表里各工位 EthP7（100M TX 直连）/ EthP8（T1 交换机 VLAN）源网卡 IP 的补全。
/// 旧工程只填末段（如 231 / 241），这里补成完整 IP：优先用本机按约定命名的本工位网卡
/// （DUT{n}TX / DUT{n}VLAN1{n}）的实际地址，其次用末段相同的本机网卡，最后按 DUT 网段 172.20.20.x 拼接。
/// </summary>
public static partial class StationNicIps
{
    /// <summary>DUT 以太网网段（DUT 固定为 172.20.20.33，各工位网卡在同一网段）。</summary>
    public const string DutSubnetPrefix = "172.20.20.";

    [GeneratedRegex(@"^DUT(\d+)(TX|VLAN\d*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StationNicNameRegex();

    /// <summary>本机 IPv4 网卡地址（含未连通网卡，名称为连接名，如 DUT6VLAN16）。</summary>
    public static IReadOnlyList<(string Address, string Name)> LocalIpv4Nics()
    {
        try
        {
            return LocalNetworkAddresses.GetUnicastAddresses(AddressFamily.InterNetwork)
                .Where(a => !a.IsLoopback)
                .Select(a => (a.Address.ToString(), a.Name ?? ""))
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>是否为完整 IPv4 地址（a.b.c.d）。</summary>
    public static bool IsFullIpv4(string? text)
    {
        var s = (text ?? "").Trim();
        return s.Count(c => c == '.') == 3 && IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;
    }

    /// <summary>
    /// 补全一个工位的源网卡 IP。<paramref name="vlan"/> 为 true 表示 EthP8（T1 VLAN），否则 EthP7（TX）。
    /// 已是完整 IP 的原样返回；空值且本机没有本工位命名网卡时返回空。
    /// </summary>
    public static string Complete(string? spec, int stationIndex, bool vlan, IReadOnlyList<(string Address, string Name)> nics, string? subnetPrefix = null)
    {
        var s = (spec ?? "").Trim();
        if (IsFullIpv4(s)) return s;

        var prefix = string.IsNullOrWhiteSpace(subnetPrefix) ? DutSubnetPrefix : subnetPrefix;
        var subnet = nics.Where(n => n.Address.StartsWith(prefix, StringComparison.Ordinal)).ToList();

        // 末段与本机某块同网段网卡相同，且该网卡没有被命名为别的工位或别的角色
        if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var octet) && octet is >= 1 and <= 254)
        {
            var byOctet = subnet.FirstOrDefault(n =>
                n.Address.EndsWith("." + octet.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
                (NamedRole(n.Name) is not { } r || (r.Station == stationIndex && r.Vlan == vlan)));
            if (byOctet.Address is not null) return byOctet.Address;
        }

        // 本工位按约定命名的网卡（台架上实际地址，如台架10 DUT6VLAN16 = 172.20.20.226）
        var named = subnet.FirstOrDefault(n => NamedRole(n.Name) is { } r && r.Station == stationIndex && r.Vlan == vlan);
        if (named.Address is not null) return named.Address;

        if (octet is >= 1 and <= 254) return prefix + octet.ToString(CultureInfo.InvariantCulture);
        return s;
    }

    /// <summary>补全整列（6 个工位），返回是否有改动。</summary>
    public static bool CompleteAll(IList<string> specs, bool vlan, IReadOnlyList<(string Address, string Name)> nics, string? subnetPrefix = null)
    {
        var changed = false;
        for (var i = 0; i < specs.Count; i++)
        {
            var next = Complete(specs[i], i, vlan, nics, subnetPrefix);
            if (string.Equals(next, specs[i], StringComparison.Ordinal)) continue;
            specs[i] = next;
            changed = true;
        }
        return changed;
    }

    private static (int Station, bool Vlan)? NamedRole(string? name)
    {
        var m = StationNicNameRegex().Match(name ?? "");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1) return null;
        return (n - 1, !m.Groups[2].Value.Equals("TX", StringComparison.OrdinalIgnoreCase));
    }
}
