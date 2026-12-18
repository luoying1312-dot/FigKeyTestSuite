using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>
/// 启用 IO 但没有加载电源脚本时：一轮 = 测试（先 Initial 唤醒，再重复跑测试分组）+ 休眠（Sleep 表进入一次，再重复测静态电流），
/// 全部由 IO 切换；软件不设电压、不切供电线路。
/// </summary>
public sealed class IoWorkSleepPlanTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "figkey-ioplan-" + Guid.NewGuid().ToString("N"));

    public IoWorkSleepPlanTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private sealed class FakeSignal(bool work) : IWorkSleepSignal
    {
        private volatile bool _work = work;
        private int _reads;
        public string Description => "fake DI1";
        public bool Work { get => _work; set => _work = value; }
        public int Reads => Volatile.Read(ref _reads);
        public Task<bool> ReadWorkAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult(_work);
        }
    }

    private static TestItemDefinition Step(string id, string group, string srcType, int srcRow, string command = "") => new()
    {
        Id = id, Name = id, Group = group, Category = TestCategory.DV, Executor = ScriptFormat.WaitExecutor,
        Params = new JsonObject { ["seconds"] = 0.001, ["src_type"] = srcType, ["src_row"] = srcRow, ["src_command"] = command },
    };

    /// <summary>仿 LOOP 工作簿：Initial（含 Power 14）、Sleep（进入休眠 + Current_Q 起重复），测试分组 2 步。</summary>
    private static (TestScript Script, List<TestItemDefinition> Work) LoopLikeWorkbook()
    {
        var aux = new Dictionary<string, List<TestItemDefinition>>(StringComparer.Ordinal)
        {
            ["Initial"] = [Step("I1", "Initial", "ADO", 4, "IGON_CDCU-T"), Step("I2", "Initial", "Power", 7, "14")],
            ["Sleep"] = [Step("S1", "Sleep", "ADO", 30, "Sleep-T"), Step("S2", "Sleep", "Wait", 36, "Wait_30000"), Step("S3", "Sleep", "Current_Q", 38, "I_CurrentQ")],
        };
        var script = new TestScript { Name = "LOOP", ProductId = "p", TestKind = TestKind.DV, IsOriginalWorkbook = true, AuxSheets = aux };
        return (script, [Step("W1", "IO", "UDS", 2), Step("W2", "CAN", "UDS", 3)]);
    }

    [Fact]
    public void Plan_has_a_test_and_a_sleep_phase_that_leave_the_supply_to_the_script()
    {
        var plan = IoWorkSleepPlan.Create(14);
        var phases = plan.PhasesPerRound();
        Assert.Equal([true, false], phases.Select(p => p.Work));
        Assert.Equal([IoWorkSleepPlan.WorkStep, IoWorkSleepPlan.SleepStep], phases.Select(p => p.Step));
        Assert.All(phases, p => Assert.False(p.ApplySupply));
        Assert.All(phases, p => Assert.Empty(p.Lines));
        Assert.All(phases, p => Assert.Equal(14, p.Voltage));
        Assert.Empty(plan.DeclaredLines);
        Assert.Equal(1, plan.TableRounds);
        Assert.True(plan.EnterSignalStateAtStart);
        Assert.True(plan.CountPassesPerPhase);
        // 测试阶段按界面默认间隔重复；休眠阶段连续采集静态电流（只按休眠表里自己的等待）
        Assert.Null(phases[0].IntervalSec);
        Assert.Equal(0, phases[1].IntervalSec);
    }

    [Fact]
    public void Sheets_default_to_Initial_and_Sleep_of_the_original_workbook()
    {
        var (script, _) = LoopLikeWorkbook();
        Assert.Equal("Initial", IoWorkSleepPlan.ResolveSheet(script, "", "initial"));
        Assert.Equal("Sleep", IoWorkSleepPlan.ResolveSheet(script, "", IoWorkSleepPlan.DefaultSleepSheet));
        Assert.Equal("MySleep", IoWorkSleepPlan.ResolveSheet(script, "MySleep", IoWorkSleepPlan.DefaultSleepSheet));
        Assert.Equal("", IoWorkSleepPlan.ResolveSheet(script, "", "NoSuchSheet"));

        var plain = new TestScript { Name = "seq", ProductId = "p", TestKind = TestKind.DV, AuxSheets = script.AuxSheets };
        Assert.Equal("", IoWorkSleepPlan.ResolveSheet(plain, "", IoWorkSleepPlan.DefaultSleepSheet));
    }

    [Fact]
    public void Nominal_voltage_comes_from_the_first_power_step()
    {
        var (script, _) = LoopLikeWorkbook();
        Assert.Equal(14, IoWorkSleepPlan.NominalVoltage(script.AuxSheets["Initial"]));
        Assert.Equal(0, IoWorkSleepPlan.NominalVoltage([Step("X", "Initial", "ADO", 2, "KL30-T")]));
    }

    [Fact]
    public async Task Unlimited_rounds_need_a_work_sleep_input()
    {
        var (script, work) = LoopLikeWorkbook();
        var sequences = CycleSequences.Build(script, work, "Initial", "Sleep");
        var profile = ProfileFactory.CreateDvWorkbook();
        var runner = new CycleRunner(profile, new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true }, null, null);
        await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        await Assert.ThrowsAsync<TestSetupException>(() => runner.RunAsync(IoWorkSleepPlan.Create(), sequences, [new CycleStation(0, "DUT1", hub)],
            new CycleOptions { Rounds = 0, LogRoot = Path.Combine(_tempDir, "TestLog") }));
    }

    /// <summary>启动一个 IO 模式的循环；阶段键为 "轮次:阶段序号:阶段名"。</summary>
    private sealed class IoRun
    {
        public Task<CycleSummary> Run { get; set; } = Task.FromResult(new CycleSummary());
        public required CancellationTokenSource Stop { get; init; }
        public required RecordingPowerSupply Psu { get; init; }
        public required string LogRoot { get; init; }
        public List<CyclePhaseState> Phases { get; } = new();

        /// <summary>数据文件里某一步每一行的 Seq. No.（第 8 列），按写入顺序。</summary>
        public int[] SeqNos(string step) =>
            Directory.GetFiles(LogRoot, "*_Data.csv", SearchOption.AllDirectories)
                .SelectMany(File.ReadLines)
                .Select(line => line.Split(','))
                .Where(cols => cols.Length > 9 && cols[9] == step)
                .Select(cols => int.Parse(cols[7], System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
        public List<(string Phase, string Id, CycleStage Stage)> Started { get; } = new();
        public List<(string Phase, string Id)> Finished { get; } = new();
        public int CompletedCount(string phase, string id) { lock (Phases) return Finished.Count(s => s.Phase == phase && s.Id == id); }

        public int Count(string phase, string id) { lock (Phases) return Started.Count(s => s.Phase == phase && s.Id == id); }
        public string[] Ids(string phase) { lock (Phases) return Started.Where(s => s.Phase == phase).Select(s => s.Id).ToArray(); }
        public string[] PhaseKeys { get { lock (Phases) return Phases.Select(Key).ToArray(); } }
        public static string Key(CyclePhaseState p) => $"{p.Round}:{p.PhaseIndex}:{p.Phase.Step}";

        public async Task StopAsync()
        {
            Stop.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (OperationCanceledException) { }
        }
    }

    private IoRun StartIoRun(FakeSignal signal, int rounds = 0, double workIntervalSec = 0.02)
    {
        var (script, work) = LoopLikeWorkbook();
        var sequences = CycleSequences.Build(script, work, "Initial", "Sleep");
        var profile = ProfileFactory.CreateDvWorkbook();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var psu = new RecordingPowerSupply();
        var runner = new CycleRunner(profile, project, psu, new SimulatedRelayBoard());
        var stop = new CancellationTokenSource();
        var state = new IoRun { Stop = stop, Psu = psu, LogRoot = Path.Combine(_tempDir, "TestLog", Guid.NewGuid().ToString("N")) };
        runner.PhaseChanged += p => { lock (state.Phases) state.Phases.Add(p); };
        runner.ItemStarted += (_, item, stage) =>
        {
            lock (state.Phases) state.Started.Add((state.Phases.Count == 0 ? "" : IoRun.Key(state.Phases[^1]), item.Id, stage));
        };
        runner.ItemFinished += (_, item, result, _) =>
        {
            lock (state.Phases) state.Finished.Add((IoRun.Key(state.Phases[^1]), item.Id));
        };
        state.Run = Task.Run(async () =>
        {
            await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
            await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
            return await runner.RunAsync(IoWorkSleepPlan.Create(14), sequences, [new CycleStation(0, "DUT1", hub)], new CycleOptions
            {
                Rounds = rounds, DefaultIntervalSec = workIntervalSec, SettleMs = 0, SequencePath = "loop.xlsx",
                LogRoot = state.LogRoot,
                WorkSleepSignal = signal, WorkSleepPollInterval = TimeSpan.FromMilliseconds(10), WorkSleepDebounceReads = 2,
                WorkSleepStartTimeout = TimeSpan.FromSeconds(2),
            }, stop.Token);
        });
        return state;
    }

    [Fact]
    public void Sequences_split_initial_work_sleep_entry_and_quiescent_repeat()
    {
        var (script, work) = LoopLikeWorkbook();
        var sequences = CycleSequences.Build(script, work, "Initial", "Sleep");
        Assert.Equal(["I1", "I2"], sequences.Executable(CycleStage.Prepare).Select(i => i.Id));
        Assert.Equal(["W1", "W2"], sequences.Executable(CycleStage.Work).Select(i => i.Id));
        Assert.Equal(["S1", "S2"], sequences.Executable(CycleStage.SleepEnter).Select(i => i.Id));
        Assert.Equal(["S3"], sequences.Executable(CycleStage.SleepRepeat).Select(i => i.Id));
    }

    [Fact]
    public async Task Sleep_at_start_runs_initial_then_sleeps_then_follows_the_input()
    {
        var signal = new FakeSignal(work: false);
        var run = StartIoRun(signal);
        var lead = $"1:1:{IoWorkSleepPlan.SleepStep}";

        // IO 读到休眠：不空等，先跑 Initial，再执行 Sleep 表进入休眠，之后重复测静态电流
        await WaitUntilAsync(() => run.Count(lead, "S3") >= 2, "quiescent current repeated after the initial sleep");
        Assert.Equal(["I1", "I2", "S1", "S2", "S3"], run.Ids(lead).Take(5).ToArray());
        Assert.Equal(0, run.Count(lead, "W1"));

        // 切到测试：第 1 轮的测试阶段再跑 Initial 唤醒，然后重复跑测试分组
        signal.Work = true;
        var test1 = $"1:2:{IoWorkSleepPlan.WorkStep}";
        await WaitUntilAsync(() => run.Count(test1, "W1") >= 2, "work repeated in round 1");
        Assert.Equal(1, run.Count(test1, "I1"));

        // 切到休眠：只执行 Sleep 表，不再跑 Initial
        signal.Work = false;
        var sleep1 = $"1:3:{IoWorkSleepPlan.SleepStep}";
        await WaitUntilAsync(() => run.Count(sleep1, "S3") >= 1, "round 1 sleep");
        Assert.Equal(0, run.Count(sleep1, "I1"));
        Assert.Equal(1, run.Count(sleep1, "S1"));

        // 切回测试：进入第 2 轮（只有测试 + 休眠两个阶段），轮数 0 不限
        signal.Work = true;
        var test2 = $"2:1:{IoWorkSleepPlan.WorkStep}";
        await WaitUntilAsync(() => run.Count(test2, "W1") >= 1, "round 2 work");
        Assert.Equal(1, run.Count(test2, "I1"));
        lock (run.Phases)
        {
            Assert.All(run.Phases, p => Assert.True(p.InputControlled));
            Assert.Equal(0, run.Phases[^1].TotalRounds);
            Assert.Equal(2, run.Phases[^1].PhaseCount);
        }
        Assert.Equal([lead, test1, sleep1, test2], run.PhaseKeys);

        await run.StopAsync();
        // 软件没有按阶段设电压、开输出
        Assert.DoesNotContain(run.Psu.History, h => h.Action.StartsWith("VOLT", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Psu.History, h => h.Action == "OUTP ON");
    }

    [Fact]
    public async Task Sleep_samples_quiescent_current_continuously_and_seq_no_restarts_each_phase()
    {
        // 默认间隔设成 30 s：测试阶段只会跑 1 遍；休眠阶段不受它影响，连续采集静态电流
        var signal = new FakeSignal(work: false);
        var run = StartIoRun(signal, workIntervalSec: 30);
        var lead = $"1:1:{IoWorkSleepPlan.SleepStep}";
        await WaitUntilAsync(() => run.CompletedCount(lead, "S3") >= 5, "continuous quiescent current sampling");

        signal.Work = true;
        var test1 = $"1:2:{IoWorkSleepPlan.WorkStep}";
        await WaitUntilAsync(() => run.Count(test1, "W2") >= 1, "the first work pass");

        signal.Work = false;
        var sleep1 = $"1:3:{IoWorkSleepPlan.SleepStep}";
        await WaitUntilAsync(() => run.CompletedCount(sleep1, "S3") >= 3, "sampling after the second sleep entry");
        await run.StopAsync();
        Assert.Equal(1, run.Count(test1, "W1"));

        // Seq. No.：每次静态电流测量加 1，休眠 → 测试 → 休眠 每个阶段都从 1 重新计；准备 / 进入步骤记 1
        var s3 = run.SeqNos("S3");
        Assert.True(s3.Length >= 8, $"S3 rows: {string.Join(",", s3)}");
        Assert.Equal(1, s3[0]);
        var restarts = 0;
        for (var i = 1; i < s3.Length; i++)
        {
            if (s3[i] == 1) restarts++;
            else Assert.Equal(s3[i - 1] + 1, s3[i]);
        }
        Assert.Equal(1, restarts);
        Assert.All(run.SeqNos("I1"), seq => Assert.Equal(1, seq));
        Assert.All(run.SeqNos("S1"), seq => Assert.Equal(1, seq));
        Assert.Equal([1], run.SeqNos("W1"));
    }

    [Fact]
    public async Task Test_at_start_runs_initial_then_the_work_groups()
    {
        var signal = new FakeSignal(work: true);
        var run = StartIoRun(signal);
        var test1 = $"1:1:{IoWorkSleepPlan.WorkStep}";
        await WaitUntilAsync(() => run.Count(test1, "W1") >= 2, "work repeated");
        Assert.Equal(["I1", "I2", "W1", "W2"], run.Ids(test1).Take(4).ToArray());
        Assert.Equal(1, run.Count(test1, "I1"));
        lock (run.Phases) Assert.Equal(2, run.Phases[0].PhaseCount);

        signal.Work = false;
        var sleep1 = $"1:2:{IoWorkSleepPlan.SleepStep}";
        await WaitUntilAsync(() => run.Count(sleep1, "S3") >= 1, "sleep");
        Assert.Equal(0, run.Count(sleep1, "I1"));
        await run.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }
}
