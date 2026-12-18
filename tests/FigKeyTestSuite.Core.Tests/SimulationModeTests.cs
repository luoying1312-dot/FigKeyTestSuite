using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Rsu;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>界面“模拟测试”开关依赖的仿真能力：仿真台架路由、射频 ASCII 字段合成、PWM 关闭回读。</summary>
public sealed class SimulationModeTests
{
    [Fact]
    public void PrepareForSimulation_fills_missing_routes_but_keeps_verified_hardware_values()
    {
        var bench = BenchConfig.CreateTemplate();
        bench.UdsNodes["2"] = new UdsNodeConfig { Confirmed = true, CanChannel = 3, RequestId = 0x7A0, ResponseId = 0x7A8, TxDataLength = 8 };
        bench.UdsNodes["3"] = new UdsNodeConfig { Confirmed = false, CanChannel = 0 };
        Assert.False(bench.HasLegacyDcan);

        bench.PrepareForSimulation();

        Assert.True(bench.HasLegacyDcan);
        Assert.True(bench.Stations.Count >= 6);
        Assert.All(bench.Stations, s => Assert.True(s.LegacyDcan!.IsUsable));
        Assert.Equal(3, bench.UdsNodes["2"].CanChannel);           // 已核验的实机参数不动
        Assert.True(bench.UdsNodes["3"].IsUsable);
    }

    [Theory]
    [InlineData("ASC|1", "ASC|2")]
    [InlineData("CC|1", "CC|2")]
    [InlineData("M|0", "M|1")]
    public void Simulated_rf_ascii_fields_decode_inside_their_limits(string firstTag, string secondTag)
    {
        var judges = new JsonArray
        {
            Judge(firstTag, -70, -50),
            Judge(secondTag, 0, 1),
        };
        var data = SimulatedData.Build(BytePattern.Parse("71 03 C0 CA 04"), judges, 0, violate: false);

        foreach (var node in judges)
        {
            var m = ScriptUdsExecutor.Evaluate((JsonObject)node!, data);
            Assert.True(m.Pass, $"{m.Name}={m.ValueText}");
        }
    }

    [Fact]
    public async Task Simulated_pwm_input_reads_no_signal_after_output_is_set_to_zero()
    {
        var rsu = new LxiRsuClient { Simulated = true };
        await rsu.SetPwmOutputAsync(5, 1, 0, 0);
        var off = await rsu.ReadPwmInputAsync(4, 1);
        Assert.Equal(0, off.FrequencyHz);
        Assert.Equal(0, off.DutyPercent);

        await rsu.SetPwmOutputAsync(5, 1, 200, 50);
        var on = await rsu.ReadPwmInputAsync(4, 1);
        Assert.Equal(200, on.FrequencyHz, 1);
        Assert.Equal(50, on.DutyPercent, 1);
    }

    private static JsonObject Judge(string tag, double min, double max) => new()
    {
        ["kind"] = "F", ["name"] = tag, ["data"] = "Ascii;10,0", ["tag"] = tag, ["min"] = min, ["max"] = max, ["factor"] = 1, ["offset"] = 0,
    };
}
