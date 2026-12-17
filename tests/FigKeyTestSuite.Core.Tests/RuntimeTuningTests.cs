using System.Text.Json;
using FigKeyTestSuite.Core.Comm;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;
using Nic = FigKeyTestSuite.Core.Scripts.ScriptLabViewExecutor.LocalIpv4Nic;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>「高级参数」：原先写死的运行参数改为随工程保存，默认值与以前的行为一致。</summary>
public sealed class RuntimeTuningTests
{
    [Fact]
    public void Defaults_match_previous_hard_coded_values()
    {
        var t = new RuntimeTuning();
        Assert.Equal(2, t.LvdsStartMinAttempts);
        Assert.Equal(500, t.LvdsStartRetryDelayMs);
        Assert.Equal(3000, t.AbtCameraSettleMs);
        Assert.Equal(1000, t.LvdsRestartSettleMs);
        Assert.Equal(500, t.IoPollIntervalMs);
        Assert.Equal(2, t.IoDebounceReads);
        Assert.Equal(2000, t.MaxCycleResultRows);
        Assert.Equal("172.20.20.33", t.DutIp);
        Assert.Equal("172.20.20.44", t.T1P5TargetIp);
        Assert.Equal("172.20.20.45", t.T1P6TargetIp);
        Assert.Equal(4, t.EthProbeIntervalSec);
        Assert.Equal(1200, t.EthProbeTimeoutMs);
        Assert.Equal(250, t.EthPingTimeoutMs);
        Assert.Equal(231, t.TxNicOctetStart);
        Assert.Equal([241, 191, 221], t.VlanOctetStartList());
        Assert.Equal(2, t.ScreenRefreshSec);
        Assert.True(t.ScreenOnlyCurrentRun);
        Assert.Equal("172.20.20.", t.DutSubnetPrefix);
        Assert.Equal(ScriptLabViewExecutor.LvdsStartMinAttempts, t.LvdsStartMinAttempts);
        Assert.Equal(ScriptLabViewExecutor.LvdsStartRetryDelayMs, t.LvdsStartRetryDelayMs);
    }

    [Fact]
    public void Normalize_clamps_out_of_range_and_invalid_values()
    {
        var t = new RuntimeTuning
        {
            LvdsStartMinAttempts = 0, IoPollIntervalMs = 1, IoDebounceReads = 0, MaxCycleResultRows = 5,
            DutIp = "abc", T1P5TargetIp = "10.1.2", EthProbeIntervalSec = 0, ScreenRefreshSec = 999,
            VlanNicOctetStarts = "x, 0, 300", TxNicOctetStart = 255,
        };
        t.Normalize();
        Assert.Equal(1, t.LvdsStartMinAttempts);
        Assert.Equal(50, t.IoPollIntervalMs);
        Assert.Equal(1, t.IoDebounceReads);
        Assert.Equal(100, t.MaxCycleResultRows);
        Assert.Equal("172.20.20.33", t.DutIp);
        Assert.Equal("172.20.20.44", t.T1P5TargetIp);
        Assert.Equal(1, t.EthProbeIntervalSec);
        Assert.Equal(60, t.ScreenRefreshSec);
        Assert.Equal("241,191,221", t.VlanNicOctetStarts);
        Assert.Equal(249, t.TxNicOctetStart);
    }

    [Fact]
    public void Vlan_octet_list_accepts_chinese_comma_and_spaces()
    {
        var t = new RuntimeTuning { VlanNicOctetStarts = " 221，191 ; 201 " };
        Assert.Equal([221, 191, 201], t.VlanOctetStartList());
    }

    [Fact]
    public void Dut_subnet_follows_dut_ip()
    {
        Assert.Equal("10.0.5.", new RuntimeTuning { DutIp = "10.0.5.33" }.DutSubnetPrefix);
        Assert.Equal("172.20.20.", new RuntimeTuning { DutIp = "bad" }.DutSubnetPrefix);
    }

    [Fact]
    public void Old_project_without_tuning_section_loads_defaults_and_values_round_trip()
    {
        var project = new TestProject();
        var json = JsonSerializer.Serialize(project, ConfigStore.JsonOptions);
        // 模拟旧工程：没有 Tuning 这一节
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        node["Uts"]?.AsObject().Remove("Tuning");
        node["uts"]?.AsObject().Remove("tuning");
        var old = JsonSerializer.Deserialize<TestProject>(node.ToJsonString(), ConfigStore.JsonOptions)!;
        old.Uts.EnsureStationBts();
        Assert.NotNull(old.Uts.Tuning);
        Assert.Equal(2000, old.Uts.Tuning.MaxCycleResultRows);

        project.Uts.Tuning.MaxCycleResultRows = 500;
        project.Uts.Tuning.VlanNicOctetStarts = "201";
        project.Uts.Tuning.ScreenOnlyCurrentRun = false;
        var copy = project.Clone();
        Assert.Equal(500, copy.Uts.Tuning.MaxCycleResultRows);
        Assert.Equal("201", copy.Uts.Tuning.VlanNicOctetStarts);
        Assert.False(copy.Uts.Tuning.ScreenOnlyCurrentRun);
    }

    [Fact]
    public void Custom_vlan_octet_rule_identifies_unnamed_station_nic()
    {
        // 新台架的 T1 VLAN 网卡没按 DUT{n}VLAN 命名、末段为 .201～.206
        List<Nic> nics =
        [
            new("172.20.20.201", "以太网 7", true),
            new("172.20.20.206", "以太网 12", true),
        ];
        var tuning = new RuntimeTuning { VlanNicOctetStarts = "201" };
        var plan = ScriptLabViewExecutor.ResolvePingSources("EthP8", "172.20.20.33", 5, nics, null, null, tuning);
        Assert.Equal(["172.20.20.206"], plan.Sources.Select(n => n.Address));

        // 默认规则不认识 .201～.206：两块都当普通网卡，可以代用
        var byDefault = ScriptLabViewExecutor.ResolvePingSources("EthP8", "172.20.20.33", 5, nics);
        Assert.Equal(2, byDefault.Sources.Count);
    }

    [Fact]
    public async Task Lvds_start_retry_uses_configured_minimum_attempts()
    {
        var calls = 0;
        var (rc, attempts, _) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            () => { calls++; return calls < 3 ? -37 : 0; }, () => { }, scriptRetryCount: 1, scriptRetryDelayMs: 0,
            CancellationToken.None, minAttempts: 3, minRetryDelayMs: 0);
        Assert.Equal(0, rc);
        Assert.Equal(3, attempts);

        calls = 0;
        var (rc1, attempts1, _) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            () => { calls++; return -37; }, () => { }, scriptRetryCount: 1, scriptRetryDelayMs: 0,
            CancellationToken.None, minAttempts: 1, minRetryDelayMs: 0);
        Assert.Equal(-37, rc1);
        Assert.Equal(1, attempts1);
    }

    [Fact]
    public void Ip_completion_uses_configured_subnet()
    {
        Assert.Equal("10.0.5.235", StationNicIps.Complete("235", 4, vlan: false, [], "10.0.5."));
        Assert.Equal("172.20.20.235", StationNicIps.Complete("235", 4, vlan: false, []));
    }
}
