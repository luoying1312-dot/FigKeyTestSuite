using FigKeyTestSuite.Core.Comm;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>Module IP 表 TX（P7）/ T1 VLAN（P8）源网卡 IP 补全成完整 IP。</summary>
public sealed class StationNicIpsTests
{
    // 台架10（2026-12-16 实测）：DUT{n}TX = .231～.236（含 169.254 自动地址），DUT{n}VLAN1{n} = .221～.226
    private static List<(string Address, string Name)> Bench10() =>
    [
        ("192.168.245.99", "LVDS"),
        ("169.254.3.143", "DUT2TX"),
        .. Enumerable.Range(1, 6).Select(n => ($"172.20.20.{230 + n}", $"DUT{n}TX")),
        .. Enumerable.Range(1, 6).Select(n => ($"172.20.20.{220 + n}", $"DUT{n}VLAN1{n}")),
    ];

    [Fact]
    public void Bench10_old_octets_are_completed_from_the_station_nics()
    {
        var p7 = new List<string> { "231", "232", "233", "234", "235", "236" };
        var p8 = new List<string> { "241", "242", "243", "244", "245", "246" };

        Assert.True(StationNicIps.CompleteAll(p7, vlan: false, Bench10()));
        Assert.True(StationNicIps.CompleteAll(p8, vlan: true, Bench10()));

        Assert.Equal(Enumerable.Range(231, 6).Select(n => $"172.20.20.{n}"), p7);
        // 241～246 在台架10 上没有对应网卡，按本工位 VLAN 网卡名补成实际的 .221～.226
        Assert.Equal(Enumerable.Range(221, 6).Select(n => $"172.20.20.{n}"), p8);
    }

    [Fact]
    public void Full_ip_is_kept_and_second_pass_changes_nothing()
    {
        var p8 = new List<string> { "172.20.20.221", "10.1.2.3", "", "", "", "" };
        StationNicIps.CompleteAll(p8, vlan: true, Bench10());
        Assert.Equal("172.20.20.221", p8[0]);
        Assert.Equal("10.1.2.3", p8[1]);
        Assert.Equal("172.20.20.223", p8[2]);   // 空值用本工位命名网卡
        Assert.False(StationNicIps.CompleteAll(p8, vlan: true, Bench10()));
    }

    [Fact]
    public void Octet_matching_a_local_nic_wins_unless_named_for_another_station()
    {
        List<(string, string)> nics =
        [
            ("172.20.20.191", "以太网 3"),
            ("172.20.20.246", "DUT1VLAN11"),
            ("172.20.20.100", "DUT6VLAN16"),
        ];
        Assert.Equal("172.20.20.191", StationNicIps.Complete("191", 0, vlan: true, nics));
        // .246 明确命名为工位1，不分给工位6；工位6 用自己的命名网卡
        Assert.Equal("172.20.20.100", StationNicIps.Complete("246", 5, vlan: true, nics));
    }

    [Fact]
    public void Without_local_nics_octet_is_prefixed_with_dut_subnet()
    {
        Assert.Equal("172.20.20.235", StationNicIps.Complete("235", 4, vlan: false, []));
        Assert.Equal("", StationNicIps.Complete("", 4, vlan: false, []));
        Assert.Equal("abc", StationNicIps.Complete("abc", 4, vlan: false, []));
    }

    [Fact]
    public void Tx_role_does_not_take_vlan_nic_and_vice_versa()
    {
        List<(string, string)> nics = [("172.20.20.226", "DUT6VLAN16")];
        Assert.Equal("", StationNicIps.Complete("", 5, vlan: false, nics));
        Assert.Equal("172.20.20.226", StationNicIps.Complete("", 5, vlan: true, nics));
    }

    [Theory]
    [InlineData("172.20.20.231", true)]
    [InlineData("231", false)]
    [InlineData("172.20.20", false)]
    [InlineData("", false)]
    public void IsFullIpv4(string text, bool expected) => Assert.Equal(expected, StationNicIps.IsFullIpv4(text));
}
