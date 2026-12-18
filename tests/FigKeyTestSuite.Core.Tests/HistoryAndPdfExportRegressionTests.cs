using System.Text;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Data;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Reports;
using FigKeyTestSuite.Core.Scripts;
using Xunit;

namespace FigKeyTestSuite.Core.Tests;

public sealed class HistoryAndPdfExportRegressionTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "FigKeyHistoryPdfTests_" + Guid.NewGuid().ToString("N"));
    private readonly List<DeviceHub> _hubs = new();
    private readonly ProductProfile _dvWorkbook = ProfileFactory.CreateDvWorkbook();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var hub in _hubs) await hub.DisposeAsync();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static PowerCyclePlan SimplePlan(double dwellMinutes = 0.05) => new()
    {
        Path = "1P.xlsx",
        Name = "1P.xlsx",
        Sheet = "Sheet1",
        DeclaredLines = BenchConfig.SupplyLines,
        Groups =
        {
            new PowerCycleGroup
            {
                Id = "1",
                Repeat = 1,
                Phases =
                {
                    new PowerCyclePhase
                    {
                        Row = 3,
                        Cycle = "1",
                        Step = "1.1",
                        Voltage = 14.0,
                        Work = true,
                        Dwell = TimeSpan.FromMinutes(dwellMinutes),
                        RunOnce = true,
                        Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["ACC"] = false,
                            ["IG1"] = true,
                            ["VBAT1"] = true,
                            ["VBAT2"] = true,
                            ["VBAT3"] = true,
                            ["VBAT4"] = true,
                        },
                    },
                },
            },
        },
    };

    private static CycleSequences SimpleWaitSequences(double waitSec = 0.05)
    {
        var item = new TestItemDefinition
        {
            Id = "W-01",
            Name = "Wait Step",
            Category = TestCategory.DV,
            Group = "Main",
            Executor = ScriptFormat.WaitExecutor,
            Params = new System.Text.Json.Nodes.JsonObject { ["seconds"] = waitSec },
        };
        return new CycleSequences
        {
            Steps = [new CyclePlanStep(CycleStage.Work, item, Selected: true)],
        };
    }

    private async Task<List<CycleStation>> CreateSimulatedStationsAsync(int count)
    {
        var list = new List<CycleStation>();
        for (var i = 0; i < count; i++)
        {
            var hub = new DeviceHub { Station = new StationConfig { Index = i, Name = $"Station {i + 1}" } };
            await hub.StartSimulationAsync(_dvWorkbook, ownBench: false, unitIndex: i);
            _hubs.Add(hub);
            list.Add(new CycleStation(i, $"DUT{i + 1}", hub));
        }
        return list;
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void Partial_verdict_survives_history_reload(int unavailable, int missing, int incomplete)
    {
        var store = new ResultStore(Path.Combine(_tempDir, "partial.db"));
        var run = new RunRecord
        {
            UnavailableSteps = unavailable, MissingRequiredSteps = missing, IncompletePhases = incomplete,
            Results = [new TestResult { ItemId = "OK", Status = TestStatus.Pass }]
        };
        store.SaveRun(run);
        Assert.Equal("PARTIAL", Assert.Single(store.ListRuns()).Overall);
        var loaded = store.LoadRun(run.RunId)!;
        Assert.Equal((unavailable, missing, incomplete),
            (loaded.UnavailableSteps, loaded.MissingRequiredSteps, loaded.IncompletePhases));
        Assert.Equal("PARTIAL", loaded.Overall);
    }

    [Theory]
    [InlineData(TestStatus.Warn, 0, "WARN")]
    [InlineData(TestStatus.Skipped, 0, "N/A")]
    [InlineData(TestStatus.Skipped, 1, "PARTIAL")]
    public void Power_cycle_without_passing_steps_matches_history(TestStatus status, int incomplete, string expected)
    {
        var summary = new CycleSummary { WarnSteps = status == TestStatus.Warn ? 1 : 0, IncompletePhases = incomplete };
        var store = new ResultStore(Path.Combine(_tempDir, "no-pass.db"));
        var run = new RunRecord { IsPowerCycleRun = true, IncompletePhases = incomplete, Results = [new TestResult { Status = status }] };
        store.SaveRun(run);
        Assert.Equal(expected, summary.Overall);
        Assert.Equal(expected, store.LoadRun(run.RunId)!.Overall);
    }

    [Fact]
    public void Legacy_partial_does_not_turn_into_pass_on_reexport()
    {
        var store = new ResultStore(Path.Combine(_tempDir, "legacy.db"));
        var run = new RunRecord { Results = [new TestResult { Status = TestStatus.Pass }] };
        store.SaveRun(run);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE runs SET overall='PARTIAL'";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal("PARTIAL", store.LoadRun(run.RunId)!.Overall);
    }

    [Fact]
    public void Retention_preserves_failure_and_total_counts_after_reload()
    {
        var buffer = new CycleRunner.StationResultBuffer();
        buffer.Add(new TestResult { ItemId = "first", Status = TestStatus.Fail });
        for (int i = 0; i < CycleRunner.MaxRetainedResultsPerStation; i++)
            buffer.Add(new TestResult { Status = TestStatus.Warn });
        buffer.Add(new TestResult { Status = TestStatus.Pass });
        var (rows, omitted) = buffer.Snapshot();
        Assert.Equal(CycleRunner.MaxRetainedResultsPerStation, rows.Count);
        Assert.Equal("first", rows[0].ItemId);
        var store = new ResultStore(Path.Combine(_tempDir, "long.db"));
        var run = new RunRecord { Results = rows, Omitted = omitted };
        store.SaveRun(run);
        var loaded = store.LoadRun(run.RunId)!;
        Assert.Equal("FAIL", loaded.Overall);
        Assert.Equal(1, loaded.PassCount);
        Assert.Equal(1, loaded.FailCount);
        Assert.Equal(CycleRunner.MaxRetainedResultsPerStation, loaded.WarnCount);
        Assert.Equal(CycleRunner.MaxRetainedResultsPerStation + 2, loaded.TotalCount);
        Assert.Equal(loaded.TotalCount, Assert.Single(store.ListRuns()).Total);
    }

    [Fact]
    public async Task CycleRunner_persists_completed_station_runs_to_ResultStore()
    {
        var dbPath = Path.Combine(_tempDir, "results_complete.db");
        var store = new ResultStore(dbPath);
        var project = new TestProject { Operator = "Tester" };
        project.EnsureStations();
        var stations = await CreateSimulatedStationsAsync(2);
        var runner = new CycleRunner(_dvWorkbook, project, powerSupply: null, relays: new SimulatedRelayBoard(), store: store);
        var options = new CycleOptions
        {
            Rounds = 1,
            StartRound = 1,
            TimeScale = 1,
            LogRoot = Path.Combine(_tempDir, "TestLogComplete"),
            SequencePath = "Demo.xlsx",
            CyclePath = "1P.xlsx",
            SystemVersion = "V1.0.0",
            SaveCanLog = false,
            SaveTdms = false,
        };

        var summary = await runner.RunAsync(SimplePlan(0.1), SimpleWaitSequences(0.05), stations, options);

        Assert.False(summary.Aborted);
        Assert.Equal(2, summary.StationRuns.Count);
        var history = store.ListRuns();
        Assert.Equal(2, history.Count);
        Assert.All(history, h =>
        {
            Assert.False(h.Aborted);
            Assert.Equal("PASS", h.VerdictDisplay);
            Assert.Equal("1 / 1", h.CycleText);
            Assert.True(h.Total >= 1);
            var loaded = store.LoadRun(h.RunId);
            Assert.NotNull(loaded);
            Assert.NotEmpty(loaded!.Results);
        });
    }

    [Fact]
    public async Task CycleRunner_persists_aborted_station_runs_when_operator_stops_manually()
    {
        var dbPath = Path.Combine(_tempDir, "results_abort.db");
        var store = new ResultStore(dbPath);
        var project = new TestProject { Operator = "Tester" };
        project.EnsureStations();
        var stations = await CreateSimulatedStationsAsync(2);
        var runner = new CycleRunner(_dvWorkbook, project, powerSupply: null, relays: new SimulatedRelayBoard(), store: store);
        var options = new CycleOptions
        {
            Rounds = 2,
            StartRound = 1,
            TimeScale = 1,
            LogRoot = Path.Combine(_tempDir, "TestLogAbort"),
            SequencePath = "Demo.xlsx",
            CyclePath = "1P.xlsx",
            SystemVersion = "V1.0.0",
            SaveCanLog = false,
            SaveTdms = false,
        };

        using var cts = new CancellationTokenSource();
        var runTask = runner.RunAsync(SimplePlan(5), SimpleWaitSequences(10), stations, options, cts.Token);
        await Task.Delay(150);
        cts.Cancel();
        var summary = await runTask;

        Assert.True(summary.Aborted);
        Assert.Equal(2, summary.StationRuns.Count);
        var history = store.ListRuns();
        Assert.Equal(2, history.Count);
        Assert.All(history, h =>
        {
            Assert.True(h.Aborted);
            Assert.Equal("ABORT", h.VerdictDisplay);
            Assert.Equal("FAIL", h.Overall); // 兼容既有 RunRecord.Overall 契约
            var loaded = store.LoadRun(h.RunId);
            Assert.NotNull(loaded);
            Assert.True(loaded!.Aborted);
        });
    }

    [Fact]
    public void ReportService_WritePdf_handles_large_result_sets_control_chars_and_cjk()
    {
        var run = new RunRecord
        {
            ProductId = ProfileFactory.DvWorkbook,
            ProductName = "酷翼CCU_14V测试\0\x07产品",
            Mode = RunMode.DvPvAuto,
            TestKind = "DV",
            Station = "Module 1",
            Mis = "SN-001",
            SoftwareVersion = "V1.0.0",
            StartTime = DateTime.Now.AddMinutes(-5),
            EndTime = DateTime.Now,
            Aborted = true,
        };
        for (var i = 0; i < 5500; i++)
        {
            run.Results.Add(new TestResult
            {
                ItemId = $"STEP_{i:D5}_VERYLONGIDENTIFIER_ABCDEFGHIJKLMN",
                Name = i % 500 == 0 ? $"中文失败项_{i}\0\x01\t详情" : $"常规测试项_{i}",
                Category = TestCategory.DV,
                Group = "DV",
                Status = i % 500 == 0 ? TestStatus.Fail : TestStatus.Pass,
                Message = i % 500 == 0 ? "超限\x02失败原因\r\n第二行" : "",
                Measurements =
                [
                    new Measurement { Name = "电压", Value = "14.0", Numeric = 14.0, Min = 13.0, Max = 15.0, Unit = "V", Pass = i % 500 != 0 },
                ],
            });
        }

        var outDir = Path.Combine(_tempDir, "PdfLarge");
        var files = ReportService.Export(run, outDir, pdf: true, excel: false);
        var pdfPath = Assert.Single(files);
        Assert.True(File.Exists(pdfPath));
        var bytes = File.ReadAllBytes(pdfPath);
        Assert.True(bytes.Length > 1024);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
    }

    [Fact]
    public void ReportService_ExportTestLogToPdf_parses_CcuV17_and_Template_log_directories()
    {
        // 1. 生成一份 CcuV17 测试日志目录并导出 PDF
        var logRoot = Path.Combine(_tempDir, "Logs");
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        _hubs.Add(hub);
        var stations = new List<CycleStation> { new(0, "10", hub) };
        string ccuDir;
        using (var session = new NonCycleLogSession(
            logRoot,
            new DateTime(2026, 12, 6, 8, 0, 0),
            stations,
            ["10", "", "", "", "", ""],
            @"D:\Scripts\CEA2.0_CDCU_8676_DV_FCT_14V_261116.xlsx",
            "V1.0.0",
            "CEA2.0_CDCU_8676_DV_FCT_14V_261116",
            totalRounds: 2,
            fallbackTxId: 0x756,
            fallbackRxId: 0x7D6,
            envProvider: () => new EnvironmentReading(34.2, 45.0, double.NaN, double.NaN),
            format: TestDataFormat.CcuV17,
            namePrefix: "CEA2.0_CDCU_8676_DV_FCT_14V_261116"))
        {
            ccuDir = session.Directory;
            session.BeginRound(1, 2, "DV", TimeSpan.Zero);
            var item = new TestItemDefinition { Id = "T1", Name = "WIFI_TEST", Group = "WIFI_TEST", Executor = ScriptFormat.LabViewExecutor };
            var res = new TestResult
            {
                ItemId = "T1",
                Name = "WIFI_TEST",
                Group = "WIFI_TEST",
                Status = TestStatus.Fail,
                Message = "RSSI out of range",
                Measurements = [Measurement.Number("WIFI_RSSI", -92.5, "dBm", -70, -20, judge: true)],
            };
            session.RecordItem(0, item, res, 1, new EnvironmentReading(34.2, 45.0, double.NaN, double.NaN));
            session.Close(() => new EnvironmentReading(34.2, 45.0, double.NaN, double.NaN));
        }

        var loadedRuns = ReportService.LoadRunsFromTestLogDirectory(ccuDir);
        var run = Assert.Single(loadedRuns);
        Assert.Equal("Module1", run.Station);
        Assert.Equal("10", run.Mis);
        Assert.Single(run.Results);
        Assert.Equal(TestStatus.Fail, run.Results[0].Status);

        var pdfs = ReportService.ExportTestLogToPdf(ccuDir);
        var pdfFile = Assert.Single(pdfs);
        Assert.True(File.Exists(pdfFile));
        Assert.Equal(Path.Combine(ccuDir, ReportService.TestLogPdfFolderName), Path.GetDirectoryName(pdfFile));
        var expectedCsv = Assert.Single(Directory.GetFiles(ccuDir, "*_Data.csv"));
        Assert.Equal(Path.GetFileNameWithoutExtension(expectedCsv) + ".pdf", Path.GetFileName(pdfFile));
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(pdfFile), 0, 5));

        // 2. 验证仓库自带的 Template 样例目录同样可以按表格 15 列格式导出 PDF
        var sampleDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "samples", "Testdata", "2026-11-10_152454"));
        if (Directory.Exists(sampleDir))
        {
            var sampleOut = Path.Combine(_tempDir, "SamplePdfOut");
            var samplePdfs = ReportService.ExportTestLogToPdf(sampleDir, sampleOut);
            Assert.NotEmpty(samplePdfs);
            Assert.All(samplePdfs, f =>
            {
                Assert.True(File.Exists(f));
                Assert.Equal(sampleOut, Path.GetDirectoryName(f));
                Assert.EndsWith("_Data.pdf", Path.GetFileName(f), StringComparison.OrdinalIgnoreCase);
                Assert.Equal("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(f), 0, 5));
            });
        }
    }

    private static string WriteLargeCsv(string dir, int rows, Func<int, string> resultOf, bool utf8Bom = false)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Module1_2026-12-06_120000_Data.csv");
        var sb = new StringBuilder();
        sb.AppendLine(FigKeyLog.Header);
        for (var i = 0; i < rows; i++)
            sb.AppendLine($"26/12/06 12:00:00,33.0,NaN,NaN,NaN,Module1,10,1,WIFI_TEST,WIFI_TEST-R{i:D6},{i},0,10,%,{resultOf(i)}");
        File.WriteAllText(path, sb.ToString(), utf8Bom ? new UTF8Encoding(true) : new UTF8Encoding(false));
        return path;
    }

    private static object ParseCsv(string csv) =>
        typeof(ReportService).GetMethod("ParseCsvLogSummary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [csv])!;

    private static T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;

    [Fact]
    public void Late_shutdown_failure_overrides_saved_pass_and_aborted_display_without_fake_results()
    {
        var store = new ResultStore(Path.Combine(_tempDir, "shutdown.db"));
        var run = new RunRecord { Results = [new TestResult { Status = TestStatus.Pass }] };
        store.SaveRun(run);
        run.ShutdownIncomplete = true;
        run.Aborted = true;
        store.SaveRun(run);
        Assert.Equal("ERROR", Assert.Single(store.ListRuns()).VerdictDisplay);
        var saved = store.LoadRun(run.RunId)!;
        Assert.Equal("ERROR", saved.Overall);
        Assert.True(saved.Aborted);
        Assert.Equal(TestStatus.Pass, Assert.Single(saved.Results).Status);
    }

    [Theory]
    [InlineData("ABORT", "PASS", "ABORT")]
    [InlineData("ERROR", "PASS", "ERROR")]
    [InlineData("PARTIAL", "PARTIAL", "PARTIAL")]
    [InlineData("FAIL", "PASS", "PASS")]
    [InlineData("FAIL", "FAIL", "FAIL")]
    public void Automatic_pdf_and_reimport_retain_final_verdict_and_source(string batch, string station, string expected)
    {
        var dir = Path.Combine(_tempDir, "verdict");
        Directory.CreateDirectory(dir);
        var csv = Path.Combine(dir, "Module1_Prefix_Module4_20261218_Data.csv");
        File.WriteAllLines(csv, [FigKeyLog.Header, "26/12/18 08:00:00,33,NaN,NaN,NaN,Module4,10,1,Test,T1,1,0,10,%,PASS"]);
        var outcome = new TestLogOutcome(batch, true, new() { ["Module1"] = "WARN", ["Module4"] = station });
        Assert.Equal(expected, outcome.Resolve("Module4", false));
        Assert.Single(ReportService.ExportTestLogToPdf(dir, outcome: outcome));
        var saved = System.Text.Json.JsonSerializer.Deserialize<TestLogOutcome>(
            File.ReadAllText(Path.Combine(dir, "TestLogOutcome.json")))!;
        Assert.Equal(expected, saved.Stations["Module4"]);
        Assert.Single(ReportService.ExportTestLogToPdf(dir));
        var reloaded = Assert.Single(ReportService.LoadRunsFromTestLogDirectory(dir));
        Assert.True(reloaded.Simulated);
        Assert.Equal("Module4", reloaded.Station);
        Assert.Equal(expected, reloaded.Overall);
    }

    [Fact]
    public void ParseCsvLogSummary_counts_tests_and_failures_per_item_across_rounds()
    {
        // 100 轮 × 3 个测试项：B 项在第 7、42 轮失败。PDF 只按测试项汇总（3 行），统计按整份 CSV
        var dir = Path.Combine(_tempDir, "Rounds");
        Directory.CreateDirectory(dir);
        var csv = Path.Combine(dir, "Module1_2026-12-06_120000_Data.csv");
        var sb = new StringBuilder();
        sb.AppendLine(FigKeyLog.Header);
        for (var round = 1; round <= 100; round++)
        {
            sb.AppendLine($"26/12/06 12:00:00,33.0,NaN,NaN,NaN,Module1,10,{round},WIFI,WIFI-R001 A,1,0,10,%,PASS");
            var failB = round is 7 or 42;
            sb.AppendLine($"26/12/06 12:{round % 60:D2}:00,33.0,NaN,NaN,NaN,Module1,10,{round},WIFI,WIFI-R002 B,{(failB ? 89.29 : 5)},0,10,%,{(failB ? "FAIL" : "PASS")}");
            sb.AppendLine($"26/12/06 12:00:00,33.0,NaN,NaN,NaN,Module1,10,{round},WIFI,WIFI-R003 C,0.3,,,s,RECORD");
        }
        File.WriteAllText(csv, sb.ToString(), new UTF8Encoding(true));

        var parsed = ParseCsv(csv);
        var steps = Prop<System.Collections.IList>(parsed, "Steps");
        Assert.Equal(3, steps.Count);
        Assert.Equal(300, Prop<int>(parsed, "TotalRows"));
        Assert.Equal(2, Prop<int>(parsed, "FailCount"));
        Assert.Equal(100, Prop<int>(parsed, "Rounds"));
        Assert.Equal("Module1", Prop<string>(parsed, "FirstStation"));   // BOM 已跳过，首列正确

        var b = steps[1]!;
        Assert.Equal("WIFI-R002 B", Prop<string>(b, "StepNo"));
        Assert.Equal(100, Prop<int>(b, "Tested"));
        Assert.Equal(98, Prop<int>(b, "Pass"));
        Assert.Equal(2, Prop<int>(b, "Fail"));
        Assert.Equal("7", Prop<string>(b, "FirstFailRound"));
        Assert.Equal("89.29", Prop<string>(b, "LastFailData"));
        Assert.Equal(0, Prop<int>(steps[0]!, "Fail"));

        var pdf = Assert.Single(ReportService.ExportTestLogToPdf(dir));
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(pdf), 0, 5));
    }

    [Fact]
    public void Step_summary_includes_relay_and_can_steps_that_the_ccu_csv_omits()
    {
        var logRoot = Path.Combine(_tempDir, "SummaryLogs");
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        _hubs.Add(hub);
        var env = new EnvironmentReading(34.2, 45.0, double.NaN, double.NaN);
        string dir;
        using (var session = new NonCycleLogSession(
            logRoot, new DateTime(2026, 12, 6, 9, 0, 0), [new CycleStation(0, "10", hub)], ["10", "", "", "", "", ""],
            @"D:\Scripts\CEA2.0.xlsx", "V1.0.0", "CEA2.0", totalRounds: 3, fallbackTxId: 0x756, fallbackRxId: 0x7D6,
            envProvider: () => env, format: TestDataFormat.CcuV17, namePrefix: "CEA2.0"))
        {
            dir = session.Directory;
            var relay = new TestItemDefinition { Id = "Initial-R004", Name = "IGON_C", Group = "Initial", Executor = ScriptFormat.LabViewExecutor };
            var can = new TestItemDefinition { Id = "Initial-R017", Name = "Response", Group = "Initial", Executor = ScriptFormat.LabViewExecutor };
            for (var round = 1; round <= 3; round++)
            {
                session.BeginRound(round, 3, "DV", TimeSpan.Zero);
                // 继电器步骤：只记录、没有上下限，CCU CSV 不写这一行
                session.RecordItem(0, relay, new TestResult
                {
                    ItemId = relay.Id, Name = relay.Name, Group = "Initial", Status = TestStatus.Pass,
                    Measurements = [Measurement.Text("IGON_C", "ON")],
                }, round, env);
                // CAN 报文步骤：第 2 轮响应不符判 FAIL
                var fail = round == 2;
                session.RecordItem(0, can, new TestResult
                {
                    ItemId = can.Id, Name = can.Name, Group = "Initial", Status = fail ? TestStatus.Fail : TestStatus.Pass,
                    Measurements = [Measurement.Text("Response", fail ? "7F 10 31" : "50 03 00 32 00 C8", "50 03 00 32 00 C8", !fail)],
                    Raw = [new RawExchange { Channel = "CAN", Request = "CAN1 CAN 0x7DF:10 03", Response = fail ? "7F 10 31" : "50 03 00 32 00 C8" }],
                }, round, env);
            }
            session.Close(() => env);
        }

        var csv = Assert.Single(Directory.GetFiles(dir, "*_Data.csv"));
        Assert.DoesNotContain("IGON_C", File.ReadAllText(csv, FigKeyLog.Gbk));      // CSV 按 CCU 规范不含继电器记录
        var summary = StepSummaryFile.TryLoad(StepSummaryFile.PathFor(csv));
        Assert.NotNull(summary);
        Assert.Equal(3, summary!.Rounds);
        var relayRow = Assert.Single(summary.Steps, s => s.StepNo == "Initial-R004 · IGON_C");
        Assert.Equal(3, relayRow.Tested);
        Assert.Equal("ON", relayRow.LastData);
        var canRow = Assert.Single(summary.Steps, s => s.StepNo == "Initial-R017 · Response");
        Assert.Equal(3, canRow.Tested);
        Assert.Equal(2, canRow.Pass);
        Assert.Equal(1, canRow.Fail);
        Assert.Equal("2", canRow.FirstFailRound);
        Assert.Equal("0x7DF:10 03", canRow.Command);                              // 去掉 “CAN1 CAN ” 通道前缀
        Assert.Equal("7F 10 31", canRow.LastFailData);

        Assert.True(File.GetAttributes(StepSummaryFile.PathFor(csv)).HasFlag(FileAttributes.Hidden));

        var pdf = Assert.Single(ReportService.ExportTestLogToPdf(dir));
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(pdf), 0, 5));
        // 中间数据在 PDF 生成后删除，PDF_Log 里只剩 PDF
        Assert.False(File.Exists(StepSummaryFile.PathFor(csv)));
        Assert.All(Directory.GetFiles(Path.GetDirectoryName(pdf)!), f => Assert.EndsWith(".pdf", f));
    }

    [Fact]
    public void Non_cycle_ccu_run_archives_lvds_capture_images()
    {
        // 普通多轮测试（非循环表）结束时也要像循环测试一样把 LVDS 采集画面存到 Module{N}\Module{N}_LVDS\
        var hub = new DeviceHub { Station = new StationConfig { Index = 5, Name = "Station 6" } };
        _hubs.Add(hub);
        var env = new EnvironmentReading(34.2, 45.0, double.NaN, double.NaN);
        var imageDir = FigKeyTestSuite.Core.Scripts.LvdsImageStore.ChannelDirectory(5, 1, 2);
        Directory.CreateDirectory(imageDir);
        var imagePath = Path.Combine(imageDir, $"REF_{DateTime.Now.AddMinutes(1):yyyyMMddHHmmss}456.png");
        File.WriteAllBytes(imagePath, [0x89, 0x50, 0x4E, 0x47]);
        try
        {
            string dir;
            int archived;
            using (var session = new NonCycleLogSession(
                Path.Combine(_tempDir, "LvdsLogs"), DateTime.Now, [new CycleStation(5, "DUT6", hub)], ["", "", "", "", "", "DUT6"],
                @"D:\Scripts\CEA2.0.xlsx", "V1.0.0", "CEA2.0", totalRounds: 1, fallbackTxId: 0x756, fallbackRxId: 0x7D6,
                envProvider: () => env, format: TestDataFormat.CcuV17, namePrefix: "CEA2.0"))
            {
                dir = session.Directory;
                session.BeginRound(1, 1, "DV", TimeSpan.Zero);
                var comp = new TestItemDefinition
                {
                    Id = "LVDS_Test-R030", Name = "ABT-LvdsComp", Group = "LVDS_Test", Executor = ScriptFormat.LabViewExecutor,
                    Params = new System.Text.Json.Nodes.JsonObject
                    {
                        ["lv_type"] = "LvdsStartComp",
                        ["lv_command"] = "ABT-LvdsComp[1_1_7000_901_2900_281_1280_FE0000_EB1414_1000]",
                    },
                };
                session.RecordItem(5, comp, new TestResult { ItemId = comp.Id, Name = comp.Name, Group = "LVDS_Test", Status = TestStatus.Pass }, 1, env);
                session.Close(() => env);
                archived = session.LvdsImagesArchived;
            }

            Assert.Equal(1, archived);
            var target = Path.Combine(dir, "Module6", "Module6_LVDS", "Module6_ABT-LvdsComp_J2_CH2");
            Assert.True(File.Exists(Path.Combine(target, Path.GetFileName(imagePath))), "LVDS image was not archived");
        }
        finally
        {
            try { File.Delete(imagePath); } catch { }
        }
    }

    [Fact]
    public void Legacy_product_ids_and_files_are_migrated_to_generic_names()
    {
        // 旧版本的 profiles\{8M_CORE|M57H_5V|L243}.profile.json：改存为新 ID 文件，名称换成通用名，用户改过的测试项保留
        var dir = Path.Combine(_tempDir, "Profiles");
        Directory.CreateDirectory(dir);
        var oldA = ProfileFactory.Create(ProfileFactory.ProductA);
        oldA.Id = "8M_CORE";
        oldA.DisplayName = "8M Core";
        oldA.Description = "8M Core compact controller board: legacy text";
        oldA.Items.RemoveAt(0);                                   // 用户在旧配置里删过一项
        var keptItems = oldA.Items.Count;
        ConfigStore.SaveProfile(oldA, Path.Combine(dir, "8M_CORE.profile.json"));
        var oldDv = ProfileFactory.CreateDvWorkbook();
        oldDv.Id = "L243";
        oldDv.DisplayName = "L243 DV";
        oldDv.Description = "L243 domain controller DV cycling (S32G gateway, SA8775 IDC, SA8650 ADAS).";
        ConfigStore.SaveProfile(oldDv, Path.Combine(dir, "L243.profile.json"));

        ProfileFactory.EnsureDefaultProfiles(dir);
        var loaded = ConfigStore.LoadProfiles(dir);

        Assert.False(File.Exists(Path.Combine(dir, "8M_CORE.profile.json")));
        Assert.False(File.Exists(Path.Combine(dir, "L243.profile.json")));
        Assert.Equal(3, loaded.Count);                            // ProductA / ProductB / DvWorkbook，各一份
        var a = Assert.Single(loaded, p => p.Id == ProfileFactory.ProductA);
        Assert.Equal("Product A", a.DisplayName);
        Assert.Equal(keptItems, a.Items.Count);                   // 旧配置里的修改没有丢
        var dv = Assert.Single(loaded, p => p.Id == ProfileFactory.DvWorkbook);
        Assert.Equal(ProfileFactory.OriginalWorkbookDisplayName, dv.DisplayName);
        Assert.All(loaded, p =>
        {
            Assert.DoesNotContain("L243", p.Id + p.DisplayName + p.Description);
            Assert.DoesNotContain("M57", p.Id + p.DisplayName + p.Description);
            Assert.DoesNotContain("8M", p.Id + p.DisplayName + p.Description);
        });

        // 旧脚本 / 旧工程里的旧 ID 按新 ID 识别
        Assert.Equal(ProfileFactory.ProductB, ProfileFactory.NormalizeProductId("M57H_5V"));
        Assert.Equal(ProfileFactory.DvWorkbook, ProfileFactory.NormalizeProductId("l243"));
        Assert.Equal("Other", ProfileFactory.NormalizeProductId("Other"));
        var projectFile = Path.Combine(dir, "old.fk");
        File.WriteAllText(projectFile, "{\"productId\":\"8M_CORE\"}");
        Assert.Equal(ProfileFactory.ProductA, ConfigStore.LoadProject(projectFile).ProductId);
    }

    [Fact]
    public void Legacy_bench_file_is_renamed_on_first_load()
    {
        var dir = Path.Combine(_tempDir, "BenchMigrate");
        Directory.CreateDirectory(dir);
        var legacy = BenchConfig.CreateTemplate();
        legacy.Note = "confirmed at site";
        File.WriteAllText(Path.Combine(dir, BenchConfig.LegacyFileName), System.Text.Json.JsonSerializer.Serialize(legacy, ConfigStore.JsonOptions));

        var loaded = BenchConfig.LoadOrCreate(Path.Combine(dir, BenchConfig.FileName));

        Assert.Equal("confirmed at site", loaded.Note);           // 现场资料沿用，没有重新生成模板
        Assert.True(File.Exists(Path.Combine(dir, BenchConfig.FileName)));
        Assert.False(File.Exists(Path.Combine(dir, BenchConfig.LegacyFileName)));
    }

    [Fact]
    public void ExportTestLogToPdf_size_does_not_grow_with_round_count()
    {
        // 同样 5 个测试项，1 轮和 2000 轮生成的汇总 PDF 体积应基本一致（PDF 行数只等于测试项数）
        string Pdf(string name, int rounds)
        {
            var csv = WriteLargeCsv(Path.Combine(_tempDir, name), rounds * 5, i => i % 997 == 3 ? "FAIL" : "PASS");
            // 把 Step No. 收敛为 5 个测试项
            var lines = File.ReadAllLines(csv).Select((l, idx) => idx == 0 ? l
                : System.Text.RegularExpressions.Regex.Replace(l, @"WIFI_TEST-R(\d{6})", m => $"WIFI_TEST-S{int.Parse(m.Groups[1].Value) % 5}"));
            File.WriteAllLines(csv, lines);
            return Assert.Single(ReportService.ExportTestLogToPdf(Path.GetDirectoryName(csv)!));
        }

        var small = new FileInfo(Pdf("R1", 1)).Length;
        var large = new FileInfo(Pdf("R2000", 2000)).Length;
        Assert.True(large < small * 2, $"1 round: {small} B, 2000 rounds: {large} B");
    }
}
