using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace FigKeyTestSuite.Core.Comm;

/// <summary>
/// 本机网卡上的一个单播地址。<see cref="AdapterId"/> 与 <see cref="NetworkInterface.Id"/> 相同；
/// <see cref="Name"/> 是网卡的连接名称（与 <see cref="NetworkInterface.Name"/> 相同，例如 DUT6VLAN16）。
/// </summary>
public sealed record LocalUnicastAddress(IPAddress Address, int InterfaceIndex, string AdapterId, bool IsUp, bool IsLoopback, string Name);

/// <summary>
/// 读取本机网卡的单播地址，用来代替 <see cref="NetworkInterface.GetAllNetworkInterfaces"/>。
/// <para>
/// 2026-12-15 在酷翼 10 号台架（154 个网络接口）实测：GetAllNetworkInterfaces 每调用一次要 276 ms，
/// 并且进程私有内存涨约 800 KB、不再释放。原因是 .NET 构造每个网卡对象时都会调用 Windows 的
/// GetPerAdapterInfo，这个函数在该台架上每轮泄漏约 1.2 MB。程序每 4 秒为每个工位查一次本机地址，
/// 空闲时私有内存每分钟涨 11～15 MB。直接调用 GetAdaptersAddresses 只要约 5 ms，也不泄漏。
/// </para>
/// 在高频路径上不要再调用 GetAllNetworkInterfaces；需要网卡统计时缓存网卡对象，只在出现新网卡时重新枚举。
/// </summary>
public static class LocalNetworkAddresses
{
    private const uint ErrorSuccess = 0;
    private const uint ErrorBufferOverflow = 111;
    private const uint ErrorNoData = 232;
    // GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER
    private const uint Flags = 0x2 | 0x4 | 0x8;
    private const int IfTypeSoftwareLoopback = 24;
    private const int IfOperStatusUp = 1;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetAdaptersAddresses(uint family, uint flags, IntPtr reserved, IntPtr addresses, ref uint size);

    /// <summary>所有网卡（不论是否连通）上的单播地址。<paramref name="family"/> 为 Unspecified 时同时返回 IPv4 和 IPv6。</summary>
    public static IReadOnlyList<LocalUnicastAddress> GetUnicastAddresses(AddressFamily family = AddressFamily.Unspecified)
    {
        if (family is not (AddressFamily.Unspecified or AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentOutOfRangeException(nameof(family));
        return OperatingSystem.IsWindows() && IntPtr.Size == 8
            ? ReadWithGetAdaptersAddresses(family)
            : ReadWithNetworkInterface(family);
    }

    /// <summary>已连通（Up）、非环回网卡上的 IPv4 地址字符串，与原先按 NetworkInterface 过滤的结果一致。</summary>
    public static List<string> GetUpIpv4Addresses() =>
        GetUnicastAddresses(AddressFamily.InterNetwork)
            .Where(a => a.IsUp && !a.IsLoopback)
            .Select(a => a.Address.ToString())
            .ToList();

    private static List<LocalUnicastAddress> ReadWithGetAdaptersAddresses(AddressFamily family)
    {
        var nativeFamily = family switch
        {
            AddressFamily.InterNetwork => 2u,
            AddressFamily.InterNetworkV6 => 23u,
            _ => 0u,
        };
        var size = 16 * 1024u;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var rc = GetAdaptersAddresses(nativeFamily, Flags, IntPtr.Zero, buffer, ref size);
                if (rc == ErrorBufferOverflow) continue;
                if (rc == ErrorNoData) return [];
                if (rc != ErrorSuccess) throw new NetworkInformationException((int)rc);
                return Parse(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        throw new NetworkInformationException((int)ErrorBufferOverflow);
    }

    // IP_ADAPTER_ADDRESSES_LH 和 IP_ADAPTER_UNICAST_ADDRESS_LH 的 x64 布局（iptypes.h）：
    // IfIndex@4、Next@8、AdapterName@16、FirstUnicastAddress@24、FriendlyName@72、IfType@100、OperStatus@104
    private static List<LocalUnicastAddress> Parse(IntPtr adapter)
    {
        var result = new List<LocalUnicastAddress>();
        for (; adapter != IntPtr.Zero; adapter = Marshal.ReadIntPtr(adapter, 8))
        {
            var ifIndex = Marshal.ReadInt32(adapter, 4);
            var adapterId = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(adapter, 16)) ?? "";
            var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(adapter, 72)) ?? "";   // FriendlyName
            var ifType = Marshal.ReadInt32(adapter, 100);
            var operStatus = Marshal.ReadInt32(adapter, 104);
            for (var unicast = Marshal.ReadIntPtr(adapter, 24); unicast != IntPtr.Zero; unicast = Marshal.ReadIntPtr(unicast, 8))
            {
                var sockaddr = Marshal.ReadIntPtr(unicast, 16);
                var length = Marshal.ReadInt32(unicast, 24);
                if (ReadSockaddr(sockaddr, length) is not { } address) continue;
                result.Add(new LocalUnicastAddress(address, ifIndex, adapterId,
                    IsUp: operStatus == IfOperStatusUp, IsLoopback: ifType == IfTypeSoftwareLoopback, Name: name));
            }
        }
        return result;
    }

    private static IPAddress? ReadSockaddr(IntPtr sockaddr, int length)
    {
        if (sockaddr == IntPtr.Zero || length < 16) return null;
        var bytes = new byte[length];
        Marshal.Copy(sockaddr, bytes, 0, length);
        var family = BitConverter.ToUInt16(bytes, 0);
        if (family == 2)                                  // sockaddr_in：地址在第 4～7 字节
            return new IPAddress(bytes.AsSpan(4, 4));
        if (family == 23 && length >= 28)                 // sockaddr_in6：地址在第 8～23 字节，scope id 在第 24 字节
            return new IPAddress(bytes.AsSpan(8, 16), BitConverter.ToUInt32(bytes, 24));
        return null;
    }

    private static List<LocalUnicastAddress> ReadWithNetworkInterface(AddressFamily family)
    {
        var result = new List<LocalUnicastAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch { continue; }
            foreach (var ua in props.UnicastAddresses)
            {
                if (family != AddressFamily.Unspecified && ua.Address.AddressFamily != family) continue;
                var index = 0;
                try
                {
                    index = ua.Address.AddressFamily == AddressFamily.InterNetworkV6
                        ? props.GetIPv6Properties().Index
                        : props.GetIPv4Properties().Index;
                }
                catch { }
                result.Add(new LocalUnicastAddress(ua.Address, index, nic.Id,
                    nic.OperationalStatus == OperationalStatus.Up, nic.NetworkInterfaceType == NetworkInterfaceType.Loopback, nic.Name));
            }
        }
        return result;
    }
}
