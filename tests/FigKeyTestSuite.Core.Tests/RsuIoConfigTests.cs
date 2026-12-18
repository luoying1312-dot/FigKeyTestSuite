using FigKeyTestSuite.Core.Comm.Rsu;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>负载卡 / DIO / PWM 卡配置（RsuIo.ini）：解析校验、脚本 Relay 命令按配置切换、PWM 回读配对，以及 CAN / LIN 默认通道分配。</summary>
public sealed class RsuIoConfigTests
{
    private const string Sample = """
        ; 酷翼台架 IO
        Slot=1
        BT=L2402-1:CH1=L1NO
        ActiveH=DIO45-1:DO1
        ActiveL=DIO45-1:DO2=LOW
        ICAN=L1606-1:CH3, DIO45-1:DO9   ; 一个信号两个通道
        PWM=PWMO45-1:CH1,PWMI45-1:CH1
        Slot=2
        bt=L2402-1:2=L2NC
        PWM2=PWMO45-1:CH8
        """;

    [Fact]
    public void Parser_reads_load_dio_and_pwm_points()
    {
        var points = RsuIoConfig.Parse(Sample.Split('\n'));

        Assert.Equal(9, points.Count);
        var bt = points.Single(p => p.SlotIndex == 1 && p.SignalName == "BT");
        Assert.Equal((RsuIoKind.Load, (byte)1, LxiLoadMode.Load1OnPwrNo), (bt.Kind, bt.Channel, bt.Mode));
        Assert.True(points.Single(p => p.SignalName == "ActiveL").ActiveLow);
        Assert.False(points.Single(p => p.SignalName == "ActiveH").ActiveLow);
        // 负载卡不写状态时取该卡第一个接通状态
        Assert.Equal(LxiLoadMode.Load1OnPwrNc, points.Single(p => p.SignalName == "ICAN" && p.Kind == RsuIoKind.Load).Mode);
        Assert.Equal([RsuIoKind.PwmOut, RsuIoKind.PwmIn], points.Where(p => p.SignalName == "PWM").Select(p => p.Kind));
        Assert.Equal("L2402-1:CH2=L2NC", points.Single(p => p.SlotIndex == 2 && p.Kind == RsuIoKind.Load).ToString());
        Assert.Equal("DIO45-1:DO2=LOW", points.Single(p => p.SignalName == "ActiveL").ToString());
    }

    [Theory]
    [InlineData("Slot=1\nX=M32X4-1:CH1", "not a load / DIO45")]       // 矩阵点位写在 Configure.ini
    [InlineData("Slot=1\nX=M48X2-1:CH1", "not a load / DIO45")]      // 矩阵卡点位写在 Configure.ini
    [InlineData("Slot=1\nX=L2402-1:CH25=L1NO", "channel 1-24")]
    [InlineData("Slot=1\nX=DIO45-1:DO46", "channel 1-45")]
    [InlineData("Slot=1\nX=L0430-1:CH1=L1NO", "does not support L1NO")]  // L0430 只有 LOAD1 + PWR_NC
    [InlineData("Slot=1\nX=L2402-1:CH1=L3NO", "not a load mode")]
    [InlineData("Slot=1\nX=DIO45-1:DO1=MID", "not a DIO level")]
    [InlineData("Slot=1\nX=L2402-1:CH1,L2402-1:CH1=L2NO", "used twice")]
    [InlineData("Slot=1\nX=L2402-1:CH1\nx=L2402-1:CH2", "Ambiguous")]
    [InlineData("Slot=1\nP=PWMO45-1:CH1,L2402-1:CH1", "cannot be mixed")]
    [InlineData("Slot=1\nP=PWMO45-1:CH1,PWMO45-1:CH2", "exactly one PWMO45")]
    [InlineData("Slot=1\nP=PWMI45-1:CH1", "exactly one PWMO45")]
    [InlineData("Slot=1\nX=L2402-1:CH1,abc", "Invalid RSU IO point")]
    public void Parser_rejects_bad_points(string text, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => RsuIoConfig.Parse(text.Split('\n')));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void Written_config_round_trips_and_bench_config_loads_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-rsuio-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, RsuIoConfig.DefaultFileName);
            var points = RsuIoConfig.Parse(Sample.Split('\n'));
            Assert.Null(RsuIoConfig.Write(path, points, new DateTime(2026, 12, 17, 11, 0, 0)));
            var reread = RsuIoConfig.Parse(File.ReadLines(path));
            Assert.Equal(points.Select(p => p.ToString()).Order(), reread.Select(p => p.ToString()).Order());

            File.WriteAllText(Path.Combine(dir, "5U.ini"), "[Card]\nL2402-1=0\nDIO45-1=3\n");
            var benchFile = Path.Combine(dir, "Bench.json");
            using var rsu = new LxiRsuClient(simulated: false);
            rsu.ApplyBenchConfig(new Bench.RsuBenchConfig { CardMapIniPath = "5U.ini", IoIniPath = RsuIoConfig.DefaultFileName }, benchFile);
            Assert.Equal(2, rsu.FindIoRoutes(1, "ican").Count);
            Assert.Equal(points.Count, rsu.GetIoMapSnapshot().Count);

            var backup = RsuIoConfig.Write(path, points.Take(1), new DateTime(2026, 12, 17, 11, 1, 0));
            Assert.Equal(path + ".bak-20261217110100", backup);
            Assert.Throws<InvalidDataException>(() => RsuIoConfig.Write(path, [new RsuIoPoint("X", 1, "L2402-1", 30, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNo)], DateTime.Now));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Script_relay_command_switches_load_and_dio_points()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.CardPositions["L1606-1"] = 8;
        rsu.ApplyIoPoints(RsuIoConfig.Parse(Sample.Split('\n')));

        var on = await rsu.ExecuteNamedSwitchAsync("BT-T", slotIndex: 0);
        Assert.Contains("L1NO", on);
        Assert.Equal(LxiLoadMode.Load1OnPwrNo, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 1));
        await rsu.ExecuteNamedSwitchAsync("BT-F", slotIndex: 0);
        Assert.Equal(LxiLoadMode.LoadOff, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 1));

        // Module 2 的同名信号用自己的通道和状态
        await rsu.ExecuteNamedSwitchAsync("bt_T", slotIndex: 1);
        Assert.Equal(LxiLoadMode.Load2OnPwrNc, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 2));

        // 低电平有效：-T 输出低电平、-F 输出高电平
        await rsu.ExecuteNamedSwitchAsync("ActiveL-T", slotIndex: 0);
        Assert.False(rsu.GetDioOutputPin(3, 2));
        await rsu.ExecuteNamedSwitchAsync("ActiveL-F", slotIndex: 0);
        Assert.True(rsu.GetDioOutputPin(3, 2));

        // 一个信号同时动负载卡和 DIO
        var both = await rsu.ExecuteNamedSwitchAsync("ICAN-T", slotIndex: 0);
        Assert.Equal(LxiLoadMode.Load1OnPwrNc, rsu.GetLoadChannelMode(LxiCardType.L1606, 8, 3));
        Assert.True(rsu.GetDioOutputPin(3, 9));
        Assert.Contains("; ", both);
    }

    [Fact]
    public async Task Signal_in_both_configure_ini_and_rsuio_ini_switches_matrix_and_load_together()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.ApplyMatrixPoints([new RsuMatrixPoint("SPK", 1, 2, 7)]);
        rsu.ApplyIoPoints([new RsuIoPoint("SPK", 1, "L2402-1", 5, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNc)]);

        await rsu.ExecuteNamedSwitchAsync("SPK-T", slotIndex: 0);
        Assert.Equal((byte)2, rsu.GetMatrixChannelBus(2, 7));
        Assert.Equal(LxiLoadMode.Load1OnPwrNc, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 5));
        await rsu.ExecuteNamedSwitchAsync("SPK-F", slotIndex: 0);
        Assert.Equal((byte)0, rsu.GetMatrixChannelBus(2, 7));
        Assert.Equal(LxiLoadMode.LoadOff, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 5));
    }

    [Fact]
    public async Task Hardware_switch_with_unconfigured_card_sends_nothing()
    {
        using var rsu = new LxiRsuClient(simulated: false);
        rsu.CardPositions["L2402-1"] = 0;
        rsu.ApplyIoPoints([
            new RsuIoPoint("BT", 1, "L2402-1", 1, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNo),
            new RsuIoPoint("BT", 1, "DIO45-1", 4, RsuIoKind.Dio),
        ]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rsu.ExecuteNamedSwitchAsync("BT-T", slotIndex: 0));
        Assert.Contains("DIO45-1", ex.Message);
        Assert.Empty(rsu.SentFrames);
    }

    [Fact]
    public async Task Simulated_pwm_output_loops_back_to_the_configured_readback_channel()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.ApplyIoPoints([
            new RsuIoPoint("PWM", 1, "PWMO45-1", 3, RsuIoKind.PwmOut),
            new RsuIoPoint("PWM", 1, "PWMI45-1", 7, RsuIoKind.PwmIn),
        ]);

        var output = rsu.FindIoRoutes(1, "pwm").Single(p => p.Kind == RsuIoKind.PwmOut);
        Assert.True(rsu.TryResolveIoCard(output, out var type, out var outPos));
        Assert.Equal((LxiCardType.PWMO45, (byte)5), (type, outPos));

        await rsu.SetPwmOutputAsync(outPos, 3, 400, 25);
        var measured = await rsu.ReadPwmInputAsync(4, 7);
        Assert.Equal(400, measured.FrequencyHz, 0);
        Assert.Equal(25, measured.DutyPercent, 0);

        // Relay 步骤不动 PWM 通道；没有其他配置时仿真只记录逻辑状态
        Assert.StartsWith("SIM named switch", await rsu.ExecuteNamedSwitchAsync("PWM-T", slotIndex: 0));
    }

    [Fact]
    public async Task Script_pwm_step_uses_the_configured_output_and_readback_channels()
    {
        await using var hub = new Engine.DeviceHub();
        var profile = ProfileFactory.CreateDvWorkbook();
        await hub.StartSimulationAsync(profile);
        hub.Rsu.ApplyIoPoints([
            new RsuIoPoint("PWM", 1, "PWMO45-1", 3, RsuIoKind.PwmOut),
            new RsuIoPoint("PWM", 1, "PWMI45-1", 7, RsuIoKind.PwmIn),
            new RsuIoPoint("PWM2", 1, "PWMO45-1", 9, RsuIoKind.PwmOut),
        ]);

        async Task<TestResult> RunAsync(string command, string min = "") => await Scripts.ScriptDebugRunner.RunAsync(hub, Engine.ExecutorRegistry.CreateDefault(), profile,
            new TestProject { UseSimulation = true },
            new TestItemDefinition
            {
                Id = "pwm-" + command,
                Group = "Synthetic",
                Name = command,
                Executor = Scripts.ScriptFormat.LabViewExecutor,
                Params = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = "PWM", ["lv_command"] = command, ["lv_min"] = min, ["src_type"] = "PWM" },
            }, _ => { }, CancellationToken.None);

        var res = await RunAsync("400|20");
        Assert.True(res.Status == TestStatus.Pass, $"{res.Status} {res.Message}");
        Assert.Equal(400, Assert.Single(res.Measurements, m => m.Name == "PWM Frequency").Numeric!.Value, 0);
        Assert.Equal((400.0, 20.0, true), hub.Rsu.GetPwmOutputState(5, 3));
        Assert.Null(hub.Rsu.GetPwmOutputState(5, 1));   // 默认的「Module 号」通道没动

        // 只配了输出通道的信号：只输出不回读
        var unverified = await RunAsync("100|50|PWM2", "90");
        Assert.Equal(TestStatus.Skipped, unverified.Status);
        Assert.True(unverified.MissingReadback);
        Assert.Null(hub.Rsu.GetPwmOutputState(5, 9));
        var outputOnly = await RunAsync("100|50|PWM2");
        Assert.True(outputOnly.Status == TestStatus.Pass, $"{outputOnly.Status} {outputOnly.Message}");
        Assert.DoesNotContain(outputOnly.Measurements, m => m.Name == "PWM Frequency");
        Assert.Equal((100.0, 50.0, true), hub.Rsu.GetPwmOutputState(5, 9));

        // 本 Module 配过 PWM，命令指定了没配置的信号：报错
        var missing = await RunAsync("100|50|PWM9");
        Assert.NotEqual(TestStatus.Pass, missing.Status);
        Assert.Contains("PWM9", missing.Message);
    }

    private const string AiSample = """
        Slot=1
        Voltage=AI45-1:CH1
        VBAT=AI45-1:CH7=x2.5+0.1@V
        I_LOAD=AI45-1:CH8=x0.5@A
        SW=L2402-1:CH3=L1NO, AI45-1:CH9=-0.25   ; 先切负载再采集
        """;

    [Fact]
    public void Parser_reads_ai_points_with_gain_offset_and_unit()
    {
        var points = RsuIoConfig.Parse(AiSample.Split('\n'));

        var vbat = points.Single(p => p.SignalName == "VBAT");
        Assert.Equal((RsuIoKind.AiIn, (byte)7, 2.5, 0.1, "V"), (vbat.Kind, vbat.Channel, vbat.Gain, vbat.Offset, vbat.Unit));
        Assert.Equal(11.6, vbat.Scale(4.6), 6);
        Assert.Equal("AI45-1:CH7=x2.5+0.1@V", vbat.ToString());
        var load = points.Single(p => p.SignalName == "I_LOAD");
        Assert.Equal("A", load.DisplayUnit);
        Assert.Equal("AI45-1:CH8=x0.5@A", load.ToString());
        var plain = points.Single(p => p.SignalName == "Voltage");
        Assert.Equal((1.0, 0.0, "V"), (plain.Gain, plain.Offset, plain.DisplayUnit));
        Assert.Equal("AI45-1:CH1", plain.ToString());
        Assert.Equal("AI45-1:CH9=-0.25", points.Single(p => p.SignalName == "SW" && p.Kind == RsuIoKind.AiIn).ToString());
        // 写出再读回不变
        var text = RsuIoConfig.Format(points, new DateTime(2026, 12, 17, 20, 0, 0));
        Assert.Equal(points.Select(p => p.ToString()).Order(), RsuIoConfig.Parse(text.Split('\n')).Select(p => p.ToString()).Order());
    }

    [Theory]
    [InlineData("Slot=1\nX=AI45-1:CH46", "channel 1-45")]
    [InlineData("Slot=1\nX=AI45-1:CH1=x0", "Invalid AI gain")]
    [InlineData("Slot=1\nX=AI45-1:CH1=abc", "not an AI option")]
    [InlineData("Slot=1\nX=AI45-1:CH1=@ABCDEFGHI", "not an AI option")]
    [InlineData("Slot=1\nX=AI45-1:CH1,AI45-1:CH2", "more than one AI45")]
    [InlineData("Slot=1\nP=PWMO45-1:CH1,AI45-1:CH1", "cannot be mixed")]
    public void Parser_rejects_bad_ai_points(string text, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => RsuIoConfig.Parse(text.Split('\n')));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task Voltage_step_ai_lookup_uses_the_command_signal_then_the_module_default()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.ApplyIoPoints(RsuIoConfig.Parse(AiSample.Split('\n')));

        Assert.Equal((byte)7, rsu.FindAiPoint(1, "vbat")!.Value.Channel);
        Assert.Equal((byte)1, rsu.FindAiPoint(1, "KL30")!.Value.Channel);      // 命令没配 AI：用本 Module 的 Voltage
        Assert.Null(rsu.FindAiPoint(2, "VBAT"));                                // Module 2 没有任何 AI 配置
        Assert.True(rsu.HasSwitchRoutes(1, "SW"));
        Assert.False(rsu.HasSwitchRoutes(1, "VBAT"));                           // 只配了 AI：Voltage 步骤不切换

        rsu.SetSimulatedAiVoltage(6, 7, 4.6);                                   // 仿真 AI45-1 在槽位 6
        var (value, detail) = await ScriptLabViewExecutor.ReadConfiguredAiAsync(rsu, rsu.FindAiPoint(1, "VBAT")!.Value, CancellationToken.None);
        Assert.Equal(11.6, value, 3);
        Assert.Contains("raw=4.6", detail);

        // 实机上 AI 卡没在 5U.ini 里：不发帧，直接报错
        using var hw = new LxiRsuClient(simulated: false);
        hw.ApplyIoPoints(RsuIoConfig.Parse(AiSample.Split('\n')));
        await Assert.ThrowsAsync<TestSetupException>(() => ScriptLabViewExecutor.ReadConfiguredAiAsync(hw, hw.FindAiPoint(1, "VBAT")!.Value, CancellationToken.None));
        Assert.Empty(hw.SentFrames);
    }

    private const string AoSample = """
        Slot=1
        VREF=AO15-1:CH2=5
        VSENSE=AO15-1:CH3=2.5/0.5, AI45-1:CH9     ; 同名 AO + AI：AO 步骤可以回读自检
        RAW=AO15-1:CH4
        ICAN=L2402-1:CH5=L1NC, AO15-1:CH5=3.3     ; Relay 一起动负载卡和 AO
        """;

    [Fact]
    public void Parser_reads_ao_points_with_on_and_off_volts()
    {
        var points = RsuIoConfig.Parse(AoSample.Split('\n'));

        var vref = points.Single(p => p.SignalName == "VREF");
        Assert.Equal((RsuIoKind.AoOut, (byte)2, 5.0, 0.0), (vref.Kind, vref.Channel, vref.AoOn, vref.AoOff));
        Assert.Equal("AO15-1:CH2=5", vref.ToString());
        var sense = points.Single(p => p.SignalName == "VSENSE" && p.Kind == RsuIoKind.AoOut);
        Assert.Equal((2.5, 0.5), (sense.AoOn, sense.AoOff));
        Assert.Equal("AO15-1:CH3=2.5/0.5", sense.ToString());
        Assert.Equal("AO15-1:CH4", points.Single(p => p.SignalName == "RAW").ToString());
        var text = RsuIoConfig.Format(points, new DateTime(2026, 12, 17, 21, 0, 0));
        Assert.Equal(points.Select(p => p.ToString()).Order(), RsuIoConfig.Parse(text.Split('\n')).Select(p => p.ToString()).Order());
    }

    [Theory]
    [InlineData("Slot=1\nX=AO15-1:CH16=5", "channel 1-15")]
    [InlineData("Slot=1\nX=AO15-1:CH1=11", "Invalid AO voltage")]
    [InlineData("Slot=1\nX=AO15-1:CH1=5/12", "Invalid AO voltage")]
    [InlineData("Slot=1\nX=AO15-1:CH1=5/x", "not an AO option")]
    [InlineData("Slot=1\nX=AO15-1:CH1=x2", "not an AO option")]
    [InlineData("Slot=1\nP=PWMO45-1:CH1,AO15-1:CH1=5", "cannot be mixed")]
    public void Parser_rejects_bad_ao_points(string text, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => RsuIoConfig.Parse(text.Split('\n')));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task Relay_drives_ao_on_and_off_volts_and_simulation_loops_back_to_ai()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.ApplyIoPoints(RsuIoConfig.Parse(AoSample.Split('\n')));

        Assert.Contains("AO15(slot=7) CH2 -> 5 V", await rsu.ExecuteNamedSwitchAsync("VREF-T", slotIndex: 0));
        Assert.Equal(5.0, rsu.GetAoVoltage(7, 2));
        await rsu.ExecuteNamedSwitchAsync("VREF-F", slotIndex: 0);
        Assert.Equal(0.0, rsu.GetAoVoltage(7, 2));
        await rsu.ExecuteNamedSwitchAsync("VSENSE-F", slotIndex: 0);
        Assert.Equal(0.5, rsu.GetAoVoltage(7, 3));

        // 负载卡和 AO 同名：一起动作
        await rsu.ExecuteNamedSwitchAsync("ICAN-T", slotIndex: 0);
        Assert.Equal(LxiLoadMode.Load1OnPwrNc, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 5));
        Assert.Equal(3.3, rsu.GetAoVoltage(7, 5));

        // 仿真回环：VSENSE 的 AO CH3 输出反映到同名 AI CH9（AI45-1 在槽位 6）
        await rsu.SetAoVoltageAsync(7, 3, 2.5);
        Assert.Equal(2.5, await rsu.ReadAiVoltageAsync(6, 9), 3);
        Assert.True(rsu.HasSwitchRoutes(1, "VREF"));
    }

    [Fact]
    public async Task Script_ao_step_outputs_volts_and_reads_back_on_the_same_signal_ai()
    {
        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateDvWorkbook();
        await hub.StartSimulationAsync(profile);
        hub.Rsu.ApplyIoPoints(RsuIoConfig.Parse(AoSample.Split('\n')));

        async Task<TestResult> RunAsync(string command, string? min = null, string? max = null)
        {
            var p = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = "AO", ["lv_command"] = command, ["src_type"] = "AO" };
            if (min is not null) p["lv_min"] = min;
            if (max is not null) p["lv_max"] = max;
            return await ScriptDebugRunner.RunAsync(hub, ExecutorRegistry.CreateDefault(), profile, new TestProject { UseSimulation = true },
                new TestItemDefinition { Id = "ao-" + command, Group = "Synthetic", Name = command, Executor = ScriptFormat.LabViewExecutor, Params = p },
                _ => { }, CancellationToken.None);
        }

        // 只写信号：输出接通电压
        var on = await RunAsync("VREF");
        Assert.True(on.Status == TestStatus.Pass, $"{on.Status} {on.Message}");
        Assert.Equal(5.0, hub.Rsu.GetAoVoltage(7, 2));

        // 写了电压和上下限、同名信号配了 AI：回读判定
        var check = await RunAsync("VSENSE|3.3", "3.2", "3.4");
        Assert.True(check.Status == TestStatus.Pass, $"{check.Status} {check.Message}");
        Assert.Equal(3.3, Assert.Single(check.Measurements, m => m.Name == "VSENSE").Numeric!.Value, 3);
        Assert.Equal(3.3, hub.Rsu.GetAoVoltage(7, 3));
        var outOfLimit = await RunAsync("VSENSE|1.0", "3.2", "3.4");
        Assert.Equal(TestStatus.Fail, outOfLimit.Status);

        Assert.NotEqual(TestStatus.Pass, (await RunAsync("VREF|12")).Status);       // 超出 0–10 V
        Assert.NotEqual(TestStatus.Pass, (await RunAsync("NOPE|1")).Status);        // 没配置的信号
    }

    [Fact]
    public void Script_loader_accepts_the_ao_step_type()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-ao-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "ao.xlsx");
            using (var workbook = new ClosedXML.Excel.XLWorkbook())
            {
                var groups = workbook.AddWorksheet("TestGroup");
                groups.Cell("A1").Value = "Part Group";
                groups.Cell("B1").Value = "Sequence";
                groups.Cell("C1").Value = "TEST?";
                groups.Cell("A2").Value = "Initial";
                groups.Cell("B2").Value = 1;
                groups.Cell("C2").Value = "√";
                workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
                var steps = workbook.AddWorksheet("Initial");
                steps.Cell("A1").Value = "Function";
                steps.Cell("B1").Value = "Type";
                steps.Cell("C1").Value = "CAN Message";
                steps.Cell("A2").Value = "Initial";
                steps.Cell("B2").Value = "AO";
                steps.Cell("C2").Value = "VREF|3.3";
                workbook.SaveAs(path);
            }
            var script = ExcelScriptLoader.Load(path, [ProfileFactory.CreateDvWorkbook()], Bench.BenchConfig.CreateLabViewDefault());
            var item = Assert.Single(script.Items);
            Assert.Equal(ScriptFormat.LabViewExecutor, item.Executor);
            Assert.Equal("AO", item.Params.GetString("lv_type"));
            Assert.Equal("VREF|3.3", item.Params.GetString("lv_command"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Default_vci_channels_fit_six_can_and_six_lin_per_card()
    {
        var used = new HashSet<string>();
        for (var m = 0; m < TestProject.StationCount; m++)
        {
            foreach (var role in new[] { "CAN1", "CAN2", "LIN" })
            {
                var name = UtsBenchConfig.DefaultVciChannel(m, role);
                var (device, channel, _) = Comm.Fengke.FkVciCanAdapter.ParseChannel(name);
                Assert.Equal(m / 3, device);
                Assert.InRange(channel, 0, (role == "LIN" ? VciChassisLayout.CardLinChannels : VciChassisLayout.CardCanChannels) - 1);
                Assert.True(used.Add((role == "LIN" ? "L" : "C") + name), $"{name} used twice");
            }
        }
        var uts = new UtsBenchConfig();
        uts.ResetDefaultStationBindings();
        Assert.Equal("FKVCI:1:2", uts.StationBindings[4].Can1Channel);
        Assert.Equal("FKVCI:1:3", uts.StationBindings[4].Can2Channel);
        Assert.Equal("FKVCI:1:1", uts.StationBindings[4].LinChannel);
    }
}
