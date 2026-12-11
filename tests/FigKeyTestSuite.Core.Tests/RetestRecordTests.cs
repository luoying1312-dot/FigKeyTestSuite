using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Diagnostics;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>
/// 2026-12-10 酷翼台架问题的本地修复：
/// 重测过程只写在软件日志里（Data.csv 只有最终 PASS）；PSU_Current_Diag 实际是共享电源的总电流；
/// WPF 硬件渲染在 Intel UHD 770 上泄漏 D3D9 表面。
/// </summary>
public sealed class RetestRecordTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fk-retest-" + Guid.NewGuid().ToString("N"));

    public RetestRecordTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static TestItemDefinition RetryItem() => new()
    {
        Id = "DAB-R020", Name = "SPK_DAB", Group = "DAB", Executor = ScriptFormat.LabViewExecutor,
        Params = new JsonObject { ["retry_count"] = 3, ["lv_type"] = "ADC" },
    };

    private static async Task<TestResult> RunWithOutcomes(params bool[] passes)
    {
        var item = RetryItem();
        var calls = 0;
        var (result, _) = await StepRetry.RunAsync(item, _ =>
        {
            var pass = passes[Math.Min(calls, passes.Length - 1)];
            calls++;
            var r = new TestResult
            {
                ItemId = item.Id, Name = item.Name, Status = pass ? TestStatus.Pass : TestStatus.Fail,
                Message = pass ? "All checks passed" : $"Out of range: RMS=0.001, call {calls}",
                StartTime = new DateTime(2026, 12, 10, 11, 42, calls), DurationMs = 100 * calls,
            };
            r.Measurements.Add(Measurement.Number("SPK_DAB_RMS", pass ? 2.0 : 0.001, "Vrms", 1.6, 2.4));
            return Task.FromResult((r, true));
        }, _ => { }, CancellationToken.None);
        return result;
    }

    [Fact]
    public async Task Retry_keeps_every_attempt_with_its_own_message_and_duration()
    {
        var result = await RunWithOutcomes(false, false, true);

        Assert.NotNull(result.Attempts);
        Assert.Equal([1, 2, 3], result.Attempts!.Select(a => a.Attempt));
        Assert.All(result.Attempts, a => Assert.Equal(3, a.MaxAttempts));
        Assert.Equal([TestStatus.Fail, TestStatus.Fail, TestStatus.Pass], result.Attempts.Select(a => a.Status));
        Assert.Equal("Out of range: RMS=0.001, call 1", result.Attempts[0].Message);
        // 最后一次留的是原始消息和单次耗时，不是加了 [Attempt] 前缀和累计后的值
        Assert.Equal("All checks passed", result.Attempts[2].Message);
        Assert.Equal(300, result.Attempts[2].DurationMs);
        Assert.Equal(600, result.DurationMs);
        Assert.StartsWith("[Attempt 3/3]", result.Message);
    }

    [Fact]
    public async Task First_pass_leaves_no_attempt_history()
    {
        var result = await RunWithOutcomes(true);
        Assert.Null(result.Attempts);
    }

    [Fact]
    public async Task Retest_csv_lists_each_attempt_while_data_csv_keeps_only_the_final_result()
    {
        var item = RetryItem();
        var retested = await RunWithOutcomes(false, true);
        var once = await RunWithOutcomes(true);
        var stations = new[] { new CycleStation(0, "DUT1", new DeviceHub()), new CycleStation(1, "DUT2", new DeviceHub()) };

        string dir, dataPath1, dataPath2, retestPath;
        using (var log = new FigKeyLog(Path.Combine(_root, "TestLog"), DateTime.Now, stations, TestDataFormat.Template,
                   enableCanLog: false, enableTdms: false))
        {
            log.WriteStepResult(DateTime.Now, EnvironmentReading.Missing, stations[0], 1, "DAB", item, retested);
            log.WriteStepResult(DateTime.Now, EnvironmentReading.Missing, stations[1], 1, "DAB", item, once);
            Assert.Equal(1, log.RetestedSteps);
            dir = log.Directory;
            dataPath1 = log.DataPath(stations[0]);
            dataPath2 = log.DataPath(stations[1]);
            retestPath = log.RetestPath;
        }

        var retest = File.ReadAllLines(retestPath, FigKeyLog.Gbk);
        Assert.Equal(FigKeyLog.RetestHeader, retest[0]);
        Assert.Equal(3, retest.Length);
        var first = retest[1].Split(',');
        Assert.Equal(["Module1", "DUT1", "1", "DAB", "SPK_DAB", "1/3", "Fail", "100"], first[1..9]);
        // 消息里的逗号换成分号，不能把列打乱
        Assert.Equal(10, first.Length);
        Assert.Equal("Out of range: RMS=0.001; call 1", first[9]);
        Assert.Equal(["2/3", "Pass"], retest[2].Split(',')[6..8]);

        // Data.csv 仍只有表头加最终结果一行，和重测前的格式一样
        var data1 = File.ReadAllLines(dataPath1, FigKeyLog.Gbk);
        Assert.Equal(FigKeyLog.Header, data1[0]);
        Assert.Equal(2, data1.Length);
        Assert.EndsWith(",SPK_DAB_RMS,2,1.6,2.4,Vrms,Pass", data1[1]);
        Assert.Equal(2, File.ReadAllLines(dataPath2, FigKeyLog.Gbk).Length);
        Assert.True(File.Exists(Path.Combine(dir, Path.GetFileName(retestPath))));
    }

    [Fact]
    public void Without_retests_no_retest_file_is_created()
    {
        var stations = new[] { new CycleStation(0, "DUT1", new DeviceHub()) };
        using var log = new FigKeyLog(Path.Combine(_root, "TestLog"), DateTime.Now, stations, TestDataFormat.Template,
            enableCanLog: false, enableTdms: false);
        var result = new TestResult { Status = TestStatus.Pass, Message = "ok" };
        log.WriteStepResult(DateTime.Now, EnvironmentReading.Missing, stations[0], 1, "DAB", RetryItem(), result);

        Assert.False(File.Exists(log.RetestPath));
        Assert.Equal(0, log.RetestedSteps);
    }

    [Fact]
    public void Psu_current_on_a_shared_supply_is_named_as_the_total()
    {
        DmcManualConfig Dmc(string address) => new() { PowerAddress = address };
        var shared = Dmc("USB0::0x2EC7::0x9200::A1::INSTR");
        var bench = new BenchConfig();
        bench.Stations.Add(new StationBenchConfig { DmcManual = shared });
        bench.Stations.Add(new StationBenchConfig { DmcManual = Dmc(" usb0::0x2ec7::0x9200::a1::instr ") });
        bench.Stations.Add(new StationBenchConfig { DmcManual = Dmc("USB0::0x2EC7::0x9200::B2::INSTR") });
        bench.Stations.Add(new StationBenchConfig());

        Assert.Equal(2, ScriptLabViewExecutor.SupplySharingCount(bench, shared));
        Assert.Equal(1, ScriptLabViewExecutor.SupplySharingCount(bench, bench.Stations[2].DmcManual!));
        Assert.Equal(1, ScriptLabViewExecutor.SupplySharingCount(null, shared));
        Assert.Equal("PSU_Total_Current_Diag", ScriptLabViewExecutor.PsuCurrentDiagName(2));
        Assert.Equal("PSU_Current_Diag", ScriptLabViewExecutor.PsuCurrentDiagName(1));
    }

    [Theory]
    [InlineData(null, null, true, "default")]
    [InlineData(null, "hardware", false, "FIGKEY_RENDER_MODE=hardware")]
    [InlineData("software", "hardware", true, "--render software")]
    [InlineData("GPU", null, false, "--render GPU")]
    [InlineData("fast", "hw", false, "FIGKEY_RENDER_MODE=hw")]
    [InlineData("fast", null, true, "ignored unrecognised --render fast")]
    public void Render_mode_defaults_to_software_and_can_be_switched_back(string? cli, string? env, bool softwareOnly, string source)
    {
        var choice = RenderModeSelection.Resolve(cli, env);
        Assert.Equal(softwareOnly, choice.SoftwareOnly);
        Assert.Contains(source, choice.Description);
        Assert.StartsWith(softwareOnly ? "UI rendering: software" : "UI rendering: hardware", choice.Description);
    }
}
