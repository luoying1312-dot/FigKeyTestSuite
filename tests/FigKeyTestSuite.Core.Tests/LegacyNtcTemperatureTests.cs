using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>判定表 "T@" 前缀：按 LabVIEW Subvi\ADC_To_Temp.vi 把 NTC 原始 ADC 值换算成温度。</summary>
public sealed class LegacyNtcTemperatureTests
{
    [Theory]
    // 台架10 2026-12-15 两个工位实测原始值（软件把它们直接当温度报成 1779 / 1733 ℃）
    [InlineData(1779, 24.153)]
    [InlineData(1733, 24.991)]
    public void Ntc_formula_matches_the_labview_formula_node(double raw, double celsius)
    {
        Assert.Equal(celsius, ScriptUdsExecutor.LegacyNtcTemperature(raw), 3);
    }

    [Fact]
    public void Ntc_formula_is_not_a_number_when_the_divider_saturates()
    {
        // 电压不低于 3.3 V（原始值约 2703 以上）时分母为零或为负，LabVIEW 同样得不到有效温度
        Assert.True(double.IsNaN(ScriptUdsExecutor.LegacyNtcTemperature(3000)));
    }

    [Fact]
    public void T_tagged_judge_reports_temperature_instead_of_raw_adc()
    {
        // BUB_CELL_NTC_DET_ReS：Byte;9,2（工作簿从 0 数，内部 +1 → Byte;10,2），系数 1，-45 ~ 90 ℃
        var response = ScriptFormat.ParseHex("71 03 C1 09 04 02 01 00 0C 06 F3");
        var judge = new JsonObject
        {
            ["kind"] = "F", ["name"] = "DCAN(U)::BUB_CELL_NTC_DET_ReS", ["data"] = "Byte;10,2", ["tag"] = "T",
            ["factor"] = 1, ["offset"] = 0, ["min"] = -45, ["max"] = 90, ["unit"] = "℃",
        };
        var measure = ScriptUdsExecutor.Evaluate(judge, response);
        Assert.True(measure.Pass);
        Assert.Equal(24.153, measure.Numeric!.Value, 3);

        // 不带 T 标签时仍按原始值判定
        judge.Remove("tag");
        var raw = ScriptUdsExecutor.Evaluate(judge, response);
        Assert.Equal(1779, raw.Numeric!.Value);
        Assert.False(raw.Pass);
    }
}
