using System.Net.NetworkInformation;
using System.Net.Sockets;
using FigKeyTestSuite.Core.Comm;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>LocalNetworkAddresses 直接读 GetAdaptersAddresses，结果必须和 NetworkInterface 给出的一致。</summary>
public sealed class LocalNetworkAddressesTests
{
    private static HashSet<string> FromNetworkInterface(AddressFamily family) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses
                .Where(u => family == AddressFamily.Unspecified || u.Address.AddressFamily == family)
                .Select(u => $"{u.Address}|{ni.Id}|{ni.OperationalStatus == OperationalStatus.Up}|{ni.NetworkInterfaceType == NetworkInterfaceType.Loopback}|{ni.Name}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> FromHelper(AddressFamily family) =>
        LocalNetworkAddresses.GetUnicastAddresses(family)
            .Select(a => $"{a.Address}|{a.AdapterId}|{a.IsUp}|{a.IsLoopback}|{a.Name}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.Unspecified)]
    public void MatchesNetworkInterface(AddressFamily family)
    {
        var expected = FromNetworkInterface(family);
        var actual = FromHelper(family);
        Assert.NotEmpty(actual);
        Assert.Equal(expected.OrderBy(s => s), actual.OrderBy(s => s));
    }

    [Fact]
    public void UpIpv4AddressesExcludeLoopbackAndDownAdapters()
    {
        var expected = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(u => u.Address.ToString())
            .OrderBy(s => s, StringComparer.Ordinal);
        var actual = LocalNetworkAddresses.GetUpIpv4Addresses();
        Assert.DoesNotContain("127.0.0.1", actual);
        Assert.Equal(expected, actual.OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void InterfaceIndexMatchesIpv4Properties()
    {
        var expected = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.Supports(NetworkInterfaceComponent.IPv4))
            .ToDictionary(ni => ni.Id, ni => ni.GetIPProperties().GetIPv4Properties().Index, StringComparer.OrdinalIgnoreCase);
        foreach (var a in LocalNetworkAddresses.GetUnicastAddresses(AddressFamily.InterNetwork))
            if (expected.TryGetValue(a.AdapterId, out var index))
                Assert.Equal(index, a.InterfaceIndex);
    }
}
