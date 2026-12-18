using FigKeyTestSuite.Core.Scripts;
using Nic = FigKeyTestSuite.Core.Scripts.ScriptLabViewExecutor.LocalIpv4Nic;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>EthP7 / EthP8 ping 只能用本工位的网卡；各工位 DUT 地址相同，借用别的工位的网卡会得到假通过。</summary>
public sealed class PingSourceSelectionTests
{
    private const string Dut = "172.20.20.33";

    // 台架10（2026-12-16 实测）：VLAN 为 .221～.226，TX 为 .231～.236，只有 DUT6TX 连着。
    private static List<Nic> Bench10() =>
    [
        new("192.168.245.99", "以太网", true),
        .. Enumerable.Range(1, 6).Select(n => new Nic($"172.20.20.{220 + n}", $"DUT{n}VLAN1{n}", true)),
        .. Enumerable.Range(1, 6).Select(n => new Nic($"172.20.20.{230 + n}", $"DUT{n}TX", n == 6)),
    ];

    // 台架4（2026-12-16 实测）：VLAN 为 .191～.196，TX 全部断开。
    private static List<Nic> Bench4() =>
    [
        .. Enumerable.Range(1, 6).Select(n => new Nic($"172.20.20.{190 + n}", $"DUT{n}VLAN1{n}", true)),
        .. Enumerable.Range(1, 6).Select(n => new Nic($"172.20.20.{230 + n}", $"DUT{n}TX", false)),
    ];

    private static string[] Sources(string lvType, int station, IReadOnlyList<Nic> nics) =>
        ScriptLabViewExecutor.ResolvePingSources(lvType, Dut, station, nics).Sources.Select(n => n.Address).ToArray();

    [Theory]
    [InlineData(0, "172.20.20.221")]
    [InlineData(5, "172.20.20.226")]
    public void Bench10_EthP8_uses_only_the_station_vlan(int station, string expected) =>
        Assert.Equal([expected], Sources("EthP8", station, Bench10()));

    [Fact]
    public void Bench10_EthP7_uses_the_station_tx_nic() =>
        Assert.Equal(["172.20.20.236"], Sources("EthP7", 5, Bench10()));

    [Fact]
    public void Disconnected_station_nic_fails_instead_of_borrowing_another_station()
    {
        var plan = ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 0, Bench10());
        Assert.Empty(plan.Sources);
        Assert.Contains("DUT1TX", plan.Error);
        Assert.Contains("not connected", plan.Error);
    }

    [Fact]
    public void Bench4_layout_maps_each_station_to_its_vlan()
    {
        for (var st = 0; st < 6; st++)
            Assert.Equal([$"172.20.20.{191 + st}"], Sources("EthP8", st, Bench4()));
        Assert.NotNull(ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 5, Bench4()).Error);
    }

    [Fact]
    public void Never_returns_a_nic_named_for_another_station()
    {
        foreach (var lvType in new[] { "EthP7", "EthP8" })
            for (var st = 0; st < 6; st++)
                foreach (var nic in ScriptLabViewExecutor.ResolvePingSources(lvType, Dut, st, Bench10()).Sources)
                    Assert.StartsWith($"DUT{st + 1}", nic.Name);
    }

    [Fact]
    public void Unnamed_bench10_nics_are_matched_by_address()
    {
        var unnamed = Bench10().Select(n => n with { Name = "" }).ToList();
        Assert.Equal(["172.20.20.226"], Sources("EthP8", 5, unnamed));
        Assert.Equal(["172.20.20.236"], Sources("EthP7", 5, unnamed));
    }

    [Fact]
    public void Name_takes_precedence_over_address_convention()
    {
        // 网卡改名为 DUT6VLAN16 但地址不在约定范围内，仍按名字归到工位6；名字是 DUT1 的 .226 不能给工位6 用。
        List<Nic> nics = [new("172.20.20.100", "DUT6VLAN16", true), new("172.20.20.226", "DUT1VLAN11", true)];
        Assert.Equal(["172.20.20.100"], Sources("EthP8", 5, nics));
        Assert.Equal(["172.20.20.226"], Sources("EthP8", 0, nics));
    }

    [Fact]
    public void Generic_nic_can_be_used_when_no_station_nic_exists() =>
        Assert.Equal(["172.20.20.100"], Sources("EthP8", 0, [new("172.20.20.100", "以太网 2", true)]));

    [Fact]
    public void Only_other_station_nics_on_the_subnet_is_an_error()
    {
        var plan = ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 0, [new("172.20.20.222", "DUT2VLAN12", true)]);
        Assert.Empty(plan.Sources);
        Assert.Contains("station 1", plan.Error);
    }

    [Fact]
    public void No_nic_on_the_subnet_leaves_routing_to_windows()
    {
        var plan = ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 0, [new("192.168.1.10", "以太网", true)]);
        Assert.Empty(plan.Sources);
        Assert.Null(plan.Error);
    }

    [Fact]
    public void Other_ethernet_types_keep_subnet_order_of_connected_nics() =>
        Assert.Equal(["172.20.20.221", "172.20.20.222", "172.20.20.223", "172.20.20.224", "172.20.20.225", "172.20.20.226", "172.20.20.236"],
            Sources("EthP5", 0, Bench10()));

    [Fact]
    public void Configured_tx_ip_end_matches_custom_octet_or_full_ip()
    {
        List<Nic> nics =
        [
            new("172.20.20.151", "以太网 2", true),
            new("172.20.20.152", "以太网 3", true),
            new("172.20.20.161", "以太网 4", true),
        ];
        string[] p7 = ["151", "172.20.20.152", "", "", "", ""];
        string[] p8 = ["161", "", "", "", "", ""];

        Assert.Equal(["172.20.20.151"], ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 0, nics, p7, p8).Sources.Select(n => n.Address));
        Assert.Equal(["172.20.20.152"], ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 1, nics, p7, p8).Sources.Select(n => n.Address));
        Assert.Equal(["172.20.20.161"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 0, nics, p7, p8).Sources.Select(n => n.Address));

        // 已被其他工位通过 TX IP 配置认领的网卡，不能被未配置网卡的工位借用。
        var unconfigured = ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 2, nics, p7, p8);
        Assert.Empty(unconfigured.Sources);
        Assert.Contains("station 3", unconfigured.Error);
    }

    [Fact]
    public void Default_tx_ip_config_does_not_break_bench10_vlan_nics()
    {
        string[] defaultP7 = ["231", "232", "233", "234", "235", "236"];
        string[] defaultP8 = ["241", "242", "243", "244", "245", "246"];

        Assert.Equal(["172.20.20.236"], ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 5, Bench10(), defaultP7, defaultP8).Sources.Select(n => n.Address));
        Assert.Equal(["172.20.20.226"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 5, Bench10(), defaultP7, defaultP8).Sources.Select(n => n.Address));
        var downP7 = ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 0, Bench10(), defaultP7, defaultP8);
        Assert.Empty(downP7.Sources);
        Assert.Contains("DUT1TX", downP7.Error);
    }

    [Fact]
    public void Full_ip_defaults_and_completed_bench10_config_pick_the_station_nics()
    {
        var defaults = new FigKeyTestSuite.Core.Models.UtsBenchConfig();
        Assert.Equal("172.20.20.231", defaults.TxIpEndP7[0]);
        Assert.Equal("172.20.20.246", defaults.TxIpEndP8[5]);
        // 默认完整 IP 在台架10（VLAN 为 .221～.226）上匹配不到，仍按网卡名选本工位
        Assert.Equal(["172.20.20.226"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 5, Bench10(), defaults.TxIpEndP7, defaults.TxIpEndP8).Sources.Select(n => n.Address));

        // 补全后的台架10 配置
        var p7 = Enumerable.Range(231, 6).Select(n => $"172.20.20.{n}").ToArray();
        var p8 = Enumerable.Range(221, 6).Select(n => $"172.20.20.{n}").ToArray();
        Assert.Equal(["172.20.20.226"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 5, Bench10(), p7, p8).Sources.Select(n => n.Address));
        Assert.Equal(["172.20.20.221"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 0, Bench10(), p7, p8).Sources.Select(n => n.Address));
        Assert.Equal(["172.20.20.236"], ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 5, Bench10(), p7, p8).Sources.Select(n => n.Address));
        var downP7 = ScriptLabViewExecutor.ResolvePingSources("EthP7", Dut, 0, Bench10(), p7, p8);
        Assert.Empty(downP7.Sources);
        Assert.Contains("DUT1TX", downP7.Error);
    }

    [Fact]
    public void Configured_octet_does_not_steal_nic_explicitly_named_for_another_station()
    {
        List<Nic> nics =
        [
            new("172.20.20.246", "DUT1VLAN11", true),
            new("172.20.20.100", "DUT6VLAN16", true),
        ];
        string[] defaultP8 = ["241", "242", "243", "244", "245", "246"];

        Assert.Equal(["172.20.20.100"], ScriptLabViewExecutor.ResolvePingSources("EthP8", Dut, 5, nics, null, defaultP8).Sources.Select(n => n.Address));
    }
}
