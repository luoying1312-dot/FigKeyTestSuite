using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;
using Xunit.Abstractions;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>
/// 用真实客户工作簿在仿真模式下整套执行。设置环境变量 FIGKEY_SIM_WORKBOOK 指向工作簿；
/// 文件不在的机器上直接返回。
/// </summary>
public sealed class SimulationWorkbookProbeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Customer_workbook_runs_end_to_end_in_simulation()
    {
        var path = Environment.GetEnvironmentVariable("FIGKEY_SIM_WORKBOOK");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var profiles = new List<ProductProfile>
        {
            ProfileFactory.Create(ProfileFactory.ProductA), ProfileFactory.Create(ProfileFactory.ProductB), ProfileFactory.CreateDvWorkbook(),
        };
        // 与软件一致：优先用现场台架配置（复制一份再读，避免改动原文件），否则用 LabVIEW 模式的模板
        var benchSource = Environment.GetEnvironmentVariable("FIGKEY_SIM_BENCH");
        BenchConfig bench;
        if (!string.IsNullOrWhiteSpace(benchSource) && File.Exists(benchSource))
        {
            var copy = Path.Combine(Path.GetTempPath(), "figkey-simprobe-bench-" + Guid.NewGuid().ToString("N") + ".json");
            File.Copy(benchSource, copy);
            bench = BenchConfig.LoadOrCreate(copy, labViewDefault: true);
        }
        else
        {
            bench = BenchConfig.CreateTemplate();
            bench.EnableLabViewSteps = true;
        }
        bench.PrepareForSimulation();   // 与软件“模拟测试”开关一致
        var script = ExcelScriptLoader.Load(path, profiles, bench);
        var profile = profiles.First(p => p.Id == script.ProductId);
        var items = script.Items.Where(i => i.DefaultSelected && !ExcelScriptLoader.IsUnavailable(i)).ToList();
        foreach (var g in script.Items.Where(i => !i.DefaultSelected || ExcelScriptLoader.IsUnavailable(i))
                     .GroupBy(i => $"sel={i.DefaultSelected} unavail={ExcelScriptLoader.IsUnavailable(i)} need={i.Params.GetString("need")} reason={i.Params.GetString("reason")}"))
            output.WriteLine($"EXCLUDED x{g.Count()}: {g.Key} e.g. {g.First().Id} {g.First().Params.GetString("src_type")}");
        output.WriteLine($"Product={script.ProductId} Kind={script.TestKind} Original={script.IsOriginalWorkbook} Items={script.Items.Count} Enabled={items.Count}");

        var temp = Path.Combine(Path.GetTempPath(), "figkey-simprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" }, Bench = bench };
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
        var project = new TestProject { ProductId = profile.Id, TestKind = script.TestKind, UseSimulation = true, ReportDirectory = temp };
        var engine = new TestEngine(hub);
        var logPath = Environment.GetEnvironmentVariable("FIGKEY_SIM_PROBE_LOG");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(logPath))
            engine.ItemFinished += (item, r) => File.AppendAllText(logPath,
                $"{sw.Elapsed.TotalSeconds,8:0.0}s {r.DurationMs,9:0}ms {r.Status,-8} {r.ItemId,-18} {item.Params.GetString("src_type"),-16} {item.Executor,-14} {item.Name} | {string.Join(",", r.Measurements.Select(m => m.Name + "=" + m.ValueText))} | {r.Message}{Environment.NewLine}");
        var minutes = double.TryParse(Environment.GetEnvironmentVariable("FIGKEY_SIM_PROBE_MINUTES"), out var m) ? m : 20;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var run = await engine.RunAsync(profile, project, items, script.TestKind == TestKind.DV ? RunMode.DvPvAuto : RunMode.EeBatch, cancellationToken: cts.Token);

        foreach (var r in run.Results.Where(r => r.Status != TestStatus.Pass))
        {
            var item = items.FirstOrDefault(i => i.Id == r.ItemId);
            output.WriteLine($"{r.Status,-8} {r.ItemId,-14} {item?.Params.GetString("src_type"),-16} {item?.Name} | {string.Join(",", r.Measurements.Select(m => m.Name + "=" + m.ValueText))} | {r.Message}");
        }
        output.WriteLine($"Pass={run.Results.Count(r => r.Status == TestStatus.Pass)} NonPass={run.Results.Count(r => r.Status != TestStatus.Pass)} Aborted={run.Aborted}");
        try { Directory.Delete(temp, true); } catch (IOException) { }
        Assert.False(run.Aborted);
        Assert.All(run.Results, r => Assert.Equal(TestStatus.Pass, r.Status));
    }
}
