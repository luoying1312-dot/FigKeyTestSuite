using System.Text.Json.Nodes;
using ClosedXML.Excel;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>中盛 IO 模块 FC02 帧格式，以及循环测试由 DI 输入切换测试/休眠阶段。</summary>
public sealed class WorkSleepIoTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "figkey-worksleep-" + Guid.NewGuid().ToString("N"));

    public WorkSleepIoTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    /// <summary>可由测试改变电平、也可模拟读失败的切换信号。</summary>
    private sealed class FakeSignal : IWorkSleepSignal
    {
        private volatile bool _work;
        private volatile bool _fail;
        private int _reads;

        public FakeSignal(bool work) => _work = work;
        public string Description => "fake DI1";
        public bool Work { get => _work; set => _work = value; }
        public bool Fail { get => _fail; set => _fail = value; }
        public int Reads => Volatile.Read(ref _reads);

        public Task<bool> ReadWorkAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            if (_fail) throw new IOException("no reply");
            return Task.FromResult(_work);
        }
    }

    [Fact]
    public void Read_discrete_input_frame_matches_modbus_reference()
    {
        Assert.Equal("010200000001B9CA", Convert.ToHexString(ZhongshengIoModule.BuildReadDiscreteInputsFrame(1, 0)));
    }

    [Fact]
    public void Response_parser_reads_the_input_bit_and_rejects_bad_replies()
    {
        var request = ZhongshengIoModule.BuildReadDiscreteInputsFrame(1, 0);

        // 台架10 实测应答（DI 全为 0）
        Assert.True(ZhongshengIoModule.TryParseReadDiscreteInputsResponse(Convert.FromHexString("01020100A188"), request, out var low, out _));
        Assert.False(low);

        var on = new byte[] { 0x01, 0x02, 0x01, 0x01, 0, 0 };
        var crc = ModbusTempSensor.ComputeCrc16(on.AsSpan(0, 4));
        on[4] = (byte)(crc & 0xFF);
        on[5] = (byte)(crc >> 8);
        Assert.True(ZhongshengIoModule.TryParseReadDiscreteInputsResponse(on, request, out var high, out _));
        Assert.True(high);

        Assert.False(ZhongshengIoModule.TryParseReadDiscreteInputsResponse([], request, out _, out var none));
        Assert.Equal("no reply", none);

        var exception = new byte[] { 0x01, 0x82, 0x02, 0, 0 };
        crc = ModbusTempSensor.ComputeCrc16(exception.AsSpan(0, 3));
        exception[3] = (byte)(crc & 0xFF);
        exception[4] = (byte)(crc >> 8);
        Assert.False(ZhongshengIoModule.TryParseReadDiscreteInputsResponse(exception, request, out _, out var exError));
        Assert.Contains("0x02", exError);

        var badCrc = (byte[])on.Clone();
        badCrc[5] ^= 0xFF;
        Assert.False(ZhongshengIoModule.TryParseReadDiscreteInputsResponse(badCrc, request, out _, out var crcError));
        Assert.Contains("CRC", crcError);
    }

    [Fact]
    public void Module_rejects_invalid_settings_and_describes_the_input()
    {
        Assert.Throws<ArgumentException>(() => new ZhongshengIoModule(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZhongshengIoModule("COM30", slaveId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZhongshengIoModule("COM30", inputAddress: -1));
        Assert.Contains("DI1 (high = test)", new ZhongshengIoModule("COM30").Description);
        Assert.Contains("DI2 (low = test)", new ZhongshengIoModule("COM30", inputAddress: 1, workWhenHigh: false).Description);
    }

    /// <summary>三个阶段：Work ON → ON → OFF，每阶段驻留约 18 ms。</summary>
    private string CreateWorkSleepWorkbook()
    {
        var path = Path.Combine(_tempDir, "worksleep.xlsx");
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("PowerCycle");
        string[] headers = ["Cycle", "Cycle No.", "Step", "Voltage", "Work", "Time", "", "ACC", "IG1", "VBAT1", "VBAT2"];
        for (var c = 0; c < headers.Length; c++)
            if (headers[c].Length > 0) ws.Cell(1, c + 1).Value = headers[c];
        ws.Cell(2, 6).Value = "Hour";
        ws.Cell(2, 7).Value = "Minute";
        string[] works = ["ON", "ON", "OFF"];
        for (var i = 0; i < works.Length; i++)
        {
            var row = 3 + i;
            if (i == 0)
            {
                ws.Cell(row, 1).Value = "1";
                ws.Cell(row, 2).Value = 1;
            }
            ws.Cell(row, 3).Value = $"1.{i + 1}";
            ws.Cell(row, 4).Value = 12.0;
            ws.Cell(row, 5).Value = works[i];
            ws.Cell(row, 6).Value = 0;
            ws.Cell(row, 7).Value = 0.0003;
            for (var c = 8; c <= 11; c++) ws.Cell(row, c).Value = "ON";
        }
        wb.SaveAs(path);
        return path;
    }

    private sealed class CycleHarness
    {
        public required Task<CycleSummary> Run { get; init; }
        public required List<CyclePhaseState> Phases { get; init; }

        public string? CurrentStep
        {
            get { lock (Phases) return Phases.Count == 0 ? null : Phases[^1].Phase.Step; }
        }

        public string[] Steps
        {
            get { lock (Phases) return Phases.Select(p => p.Phase.Step).ToArray(); }
        }
    }

    private CycleHarness StartCycle(IWorkSleepSignal? signal, int rounds, TimeSpan? startTimeout = null)
    {
        var cyclePath = CreateWorkSleepWorkbook();
        var plan = PowerCycleLoader.Load(cyclePath);
        Assert.Equal([true, true, false], plan.PhasesPerRound().Select(p => p.Work));
        var profile = ProfileFactory.CreateDvWorkbook();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var script = new TestScript { Name = "Seq", ProductId = profile.Id, TestKind = TestKind.DV };
        var wait = new TestItemDefinition
        {
            Id = "W1", Name = "W1", Group = "Main", Category = TestCategory.DV,
            Executor = ScriptFormat.WaitExecutor, Params = new JsonObject { ["seconds"] = 0.001 },
        };
        var sequences = CycleSequences.Build(script, [wait], "", "");
        var runner = new CycleRunner(profile, project, new RecordingPowerSupply(), new SimulatedRelayBoard());
        var phases = new List<CyclePhaseState>();
        runner.PhaseChanged += state => { lock (phases) phases.Add(state); };
        var run = Task.Run(async () =>
        {
            await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
            await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
            return await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub)], new CycleOptions
            {
                Rounds = rounds, DefaultIntervalSec = 0, SettleMs = 0, CyclePath = cyclePath,
                SequencePath = "seq.xlsx", LogRoot = Path.Combine(_tempDir, "TestLog", Guid.NewGuid().ToString("N")),
                WorkSleepSignal = signal,
                WorkSleepPollInterval = TimeSpan.FromMilliseconds(10),
                WorkSleepDebounceReads = 2,
                WorkSleepStartTimeout = startTimeout ?? TimeSpan.FromSeconds(2),
            });
        });
        return new CycleHarness { Run = run, Phases = phases };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Phases_wait_for_the_input_and_end_when_it_switches()
    {
        var signal = new FakeSignal(work: false);
        var cycle = StartCycle(signal, rounds: 1);

        // 输入为休眠时第一个 Work=ON 阶段不开始
        await WaitUntilAsync(() => signal.Reads >= 1, "the first read");
        await Task.Delay(200);
        Assert.Null(cycle.CurrentStep);
        Assert.False(cycle.Run.IsCompleted);

        // 切到测试：1.1 下一阶段同为 ON，按驻留时间结束；1.2 是最后一个 ON 阶段，一直跑到输入切走
        signal.Work = true;
        await WaitUntilAsync(() => cycle.CurrentStep == "1.2", "phase 1.2");
        await Task.Delay(300);
        Assert.Equal("1.2", cycle.CurrentStep);
        lock (cycle.Phases) Assert.True(cycle.Phases[^1].InputControlled);

        // 切到休眠：进入 1.3（OFF），一直休眠到输入回到测试
        signal.Work = false;
        await WaitUntilAsync(() => cycle.CurrentStep == "1.3", "phase 1.3");
        await Task.Delay(300);
        Assert.False(cycle.Run.IsCompleted);

        signal.Work = true;
        var summary = await cycle.Run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("", summary.Error);
        Assert.Equal(1, summary.RoundsCompleted);
        Assert.Equal(["1.1", "1.2", "1.3"], cycle.Steps);
        Assert.True(summary.PassSteps > 0);
    }

    [Fact]
    public async Task Read_failures_keep_the_current_phase()
    {
        var signal = new FakeSignal(work: true);
        var cycle = StartCycle(signal, rounds: 1);
        await WaitUntilAsync(() => cycle.CurrentStep == "1.2", "phase 1.2");

        // 读失败期间即使电平变了也不切换
        signal.Fail = true;
        signal.Work = false;
        await Task.Delay(300);
        Assert.Equal("1.2", cycle.CurrentStep);

        signal.Fail = false;
        await WaitUntilAsync(() => cycle.CurrentStep == "1.3", "phase 1.3 after reads recover");
        signal.Work = true;
        var summary = await cycle.Run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("", summary.Error);
        Assert.Equal(1, summary.RoundsCompleted);
    }

    [Fact]
    public async Task Cycle_does_not_start_when_the_input_cannot_be_read()
    {
        var signal = new FakeSignal(work: true) { Fail = true };
        var cycle = StartCycle(signal, rounds: 1, startTimeout: TimeSpan.FromMilliseconds(100));
        var summary = await cycle.Run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("work/sleep signal", summary.Error);
        Assert.Equal(0, summary.RoundsCompleted);
        Assert.Empty(cycle.Steps);
    }

    [Fact]
    public async Task Without_an_input_phases_still_follow_the_cycle_table_timing()
    {
        var cycle = StartCycle(null, rounds: 2);
        var summary = await cycle.Run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("", summary.Error);
        Assert.Equal(2, summary.RoundsCompleted);
        Assert.Equal(["1.1", "1.2", "1.3", "1.1", "1.2", "1.3"], cycle.Steps);
        lock (cycle.Phases) Assert.All(cycle.Phases, p => Assert.False(p.InputControlled));
    }
}
