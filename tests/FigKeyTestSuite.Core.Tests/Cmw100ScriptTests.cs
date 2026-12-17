using System.Net;
using System.Net.Sockets;
using ClosedXML.Excel;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

public sealed class Cmw100ScriptTests
{
    private const string StateQuery = "FETCh:LTE:MEAS1:MEValuation:STATe?";
    private const string ResultQuery = "FETCh:LTE:MEAS1:MEValuation:MODulation:AVERage?";

    [Fact]
    public void Legacy_workbook_loads_Cmw100_steps_and_flags_malformed_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cmw100-{Guid.NewGuid():N}.xlsx");
        try
        {
            using var workbook = new XLWorkbook();
            var groups = workbook.AddWorksheet("TestGroup");
            groups.Cell("A1").Value = "Part Group";
            groups.Cell("B1").Value = "Sequence";
            groups.Cell("C1").Value = "TEST?";
            groups.Cell("A2").Value = "RF_TX";
            groups.Cell("B2").Value = 1;
            groups.Cell("C2").Value = "√";
            workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
            var steps = workbook.AddWorksheet("RF_TX");
            steps.Cell("A1").Value = "Function";
            steps.Cell("B1").Value = "Type";
            steps.Cell("C1").Value = "Step Name";
            steps.Cell("B2").Value = "VS_W";
            steps.Cell("C2").Value = "Start|INITiate:LTE:MEAS1:MEValuation";
            steps.Cell("B3").Value = "VS_D";
            steps.Cell("C3").Value = $"Wait|{StateQuery}";
            steps.Cell("B4").Value = "VS_R";
            steps.Cell("C4").Value = $"Tx power|{ResultQuery}|17";
            steps.Cell("B5").Value = "VS_R";
            steps.Cell("C5").Value = $"Bad field|{ResultQuery}|-1";
            workbook.SaveAs(path);

            var script = ExcelScriptLoader.Load(path, [ProfileFactory.CreateDvWorkbook()], BenchConfig.CreateLabViewDefault());
            Assert.Equal(4, script.Items.Count);
            Assert.All(script.Items.Take(3), item => Assert.Equal(ScriptFormat.LabViewExecutor, item.Executor));
            Assert.True(ExcelScriptLoader.IsUnavailable(script.Items[3]));
            Assert.Equal(17, Cmw100Step.Parse("VS_R", $"Power|{ResultQuery}|17", "", "", "").Field);
            Assert.Equal(1, Cmw100Step.Parse("VS_R", $"Power|{ResultQuery}", "", "", "").Field);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Cmw100_sequence_writes_polls_reads_and_turns_generator_off()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            (StateQuery, "RUN"),
            (StateQuery, "RDY"),
            (ResultQuery, "0,99,23.7"),
            (ResultQuery, "6,INV"),
            (ResultQuery, "16,INV"),
            (ResultQuery, "0,99,NAV"),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateDvWorkbook();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = profile, Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var write = new TestResult();
        await executor.ExecuteAsync(Item("VS_W", "RF on|SOURce:GPRF:GEN1:STATe ON"), write, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, write.Status);
        var wait = new TestResult();
        await executor.ExecuteAsync(Item("VS_D", $"Wait|{StateQuery}"), wait, ctx, deadline.Token);
        Assert.Equal(new[] { "RUN", "RDY" }, wait.Raw.Select(exchange => exchange.Response));
        var read = Item("VS_R", $"TX power|{ResultQuery}|2", "19", "26", "dBm");
        var result = new TestResult();
        await executor.ExecuteAsync(read, result, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal("23.7", Assert.Single(result.Measurements).Value);
        // 触发超时（没检测到射频信号）是产品发射问题：判 FAIL 并写明原因，不当作仪器通讯错误
        var noSignal = new TestResult();
        await executor.ExecuteAsync(read, noSignal, ctx, deadline.Token);
        Assert.Equal(TestStatus.Fail, noSignal.Status);
        Assert.Contains("Trigger Timeout", Assert.Single(noSignal.Measurements).Value);
        Assert.Contains("no RF burst", noSignal.Message);
        // 仪器 / 配置类代码仍按仪器错误处理，并给出代码含义
        Assert.Contains("RF Not Available", (await Assert.ThrowsAsync<IOException>(() =>
            executor.ExecuteAsync(read, new TestResult(), ctx, deadline.Token))).Message);
        Assert.Contains("valid measurement", (await Assert.ThrowsAsync<IOException>(() =>
            executor.ExecuteAsync(read, new TestResult(), ctx, deadline.Token))).Message);
        await hub.CloseCmw100Async();
        await instrument;
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public async Task Cmw100_waveform_load_requires_instrument_completion(string opc, bool completed)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string command = "SOURce:GPRF:GEN:ARB:FILE \"@WAVEFORM/test.wv\"";
        var instrument = ServeAsync(listener, [
            (command, null),
            ("*OPC?", opc),
            ..(completed ? [("SYST:ERR?", "+0,\"No error\"")] : Array.Empty<(string, string?)>()),
        ], deadline.Token);
        var session = new Cmw100Session($"127.0.0.1:{port}");

        if (completed)
            Assert.Equal("+0,\"No error\"", await session.WriteCheckedAsync(command, deadline.Token));
        else
            Assert.Contains("did not confirm completion", (await Assert.ThrowsAsync<IOException>(
                () => session.WriteCheckedAsync(command, deadline.Token))).Message);

        await instrument;
        await session.CloseAsync();
    }

    [Fact]
    public void Native_alias_and_shared_instrument_preflight_use_project_configuration()
    {
        var project = new TestProject();
        Assert.Equal("VISA:CMW100", Cmw100Session.ResolveAddress(project.Uts));
        project.Uts.NiMaxInstruments.Add(new() { Alias = "CMW100", VisaResource = "TCPIP0::127.0.0.1::inst0::INSTR" });
        Assert.Equal("TCPIP0::127.0.0.1::inst0::INSTR", Cmw100Session.ResolveAddress(project.Uts));
        var steps = new[] { Item("VS_D", $"Wait|{StateQuery}") };
        Cmw100Step.ValidateHardwareRun(1, steps, project.Uts);
        Cmw100Step.ValidateHardwareRun(6, steps, project.Uts);
        project.Uts.NiMaxInstruments[0].Enabled = false;
        Assert.Throws<TestSetupException>(() => Cmw100Step.ValidateHardwareRun(1, steps, project.Uts));
    }

    [Fact]
    public void Wifi_rf1_on_generator_compatibility_matches_only_original_row()
    {
        const string originalCommand = "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON";
        var step = Cmw100Step.Parse("VS_W", originalCommand, "", "", "");

        Assert.True(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "RF_TX", srcRow: 8)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 9)));

        var wrongLabel = Cmw100Step.Parse("VS_W", "RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", "", "", "");
        Assert.False(wrongLabel.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));

        var wrongPort = Cmw100Step.Parse("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R12, ON", "", "", "");
        Assert.False(wrongPort.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));

        var queryStep = Cmw100Step.Parse("VS_D", $"Wait|{StateQuery}", "", "", "");
        Assert.False(queryStep.ShouldEnableWifiGenerator(Item("VS_D", $"Wait|{StateQuery}", srcSheet: "WIFI_TEST", srcRow: 8)));
    }

    [Fact]
    public async Task Wifi_test_r008_enables_gprf_gen1_after_port_config_and_cleans_up_on_close()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var result = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            result,
            ctx,
            deadline.Token);

        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal(
            new[] { "CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", "SOURce:GPRF:GEN1:STATe ON" },
            result.Raw.Select(exchange => exchange.Request));

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public async Task Wifi_test_r008_does_not_enable_gprf_gen1_when_port_config_fails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "-200,\"Execution error\""),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var result = new TestResult();
        await Assert.ThrowsAnyAsync<Exception>(() => executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            result,
            ctx,
            deadline.Token));
        Assert.Empty(result.Raw);
        await instrument;
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("NAV", true)]
    [InlineData("OFF", false)]
    public async Task Wifi_test_r018_retunes_with_rf_off_and_checks_arb_playback(string segment, bool playing)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var isSingleWaveform = segment.Equals("NAV", StringComparison.OrdinalIgnoreCase);
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency?", "5.775E+009"),
            ("SOURce:GPRF:GEN1:STATe?", "ON"),
            ("SOURce:GPRF:GEN1:ARB:STATus?", segment),
            ..(isSingleWaveform ? [("SYST:ERR?", "+0,\"No error\"")] : Array.Empty<(string, string?)>()),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var portResult = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            portResult,
            ctx,
            deadline.Token);
        Assert.Equal(TestStatus.Pass, portResult.Status);

        var freqResult = new TestResult();
        var retune = Item("VS_W", "WLAN_RX_Cfg_CH155|SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", srcSheet: "WIFI_TEST", srcRow: 18);
        if (playing)
        {
            await executor.ExecuteAsync(retune, freqResult, ctx, deadline.Token);
            Assert.Equal(TestStatus.Pass, freqResult.Status);
            var expected = isSingleWaveform ? "5775 MHz, GEN1 ON, ARB single-waveform" : "5775 MHz, GEN1 ON, ARB segment 0";
            Assert.Equal(expected, Assert.Single(freqResult.Measurements).Value);
        }
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(retune, freqResult, ctx, deadline.Token));
            Assert.Contains("ARB playback could not be confirmed", error.Message);
        }

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public async Task Wifi_test_r018_does_not_reenable_gprf_gen1_when_frequency_readback_mismatches()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency?", "2.412E+009"),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var portResult = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            portResult,
            ctx,
            deadline.Token);
        Assert.Equal(TestStatus.Pass, portResult.Status);

        var freqResult = new TestResult();
        var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(
            Item("VS_W", "WLAN_RX_Cfg_CH155|SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", srcSheet: "WIFI_TEST", srcRow: 18),
            freqResult,
            ctx,
            deadline.Token));
        Assert.Contains("expected 5775000000 Hz", error.Message);

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public async Task Wlan_ch155_standard_bw_use_opc_and_retries_reliability_71_or_out_of_range()
    {
        Assert.True(Cmw100Session.RequiresOpcSync("CONFigure:WLAN:MEAS1:ISIGnal:STANdard VHTofdm"));
        Assert.True(Cmw100Session.RequiresOpcSync("CONFigure:WLAN:MEAS1:ISIGnal:BWIDth BW80mhz"));
        Assert.Equal("Signal Bandwidth Mismatch", Cmw100Step.ReliabilityText(71));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string wlanFetch = "FETCh:WLAN:MEAS1:MEValuation:MODulation:AVERage?";
        var instrument = ServeAsync(listener, [
            ("CONFigure:WLAN:MEAS1:ISIGnal:STANdard VHTofdm", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            ("CONFigure:WLAN:MEAS1:ISIGnal:BWIDth BW80mhz", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            // Case 1: first read returns reliability 71, retry succeeds with 8.9 dBm
            (wlanFetch, "71,INV"),
            ("ABORt:WLAN:MEAS1:MEValuation", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("INITiate:WLAN:MEAS1:MEValuation", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("FETCh:WLAN:MEAS1:MEValuation:STATe?", "RDY"),
            (wlanFetch, "0,1,2,3,4,5,6,7,8,9,10,11,8.9"),
            // Case 2: persistent reliability 71 is reported as clean test FAIL instead of unknown IOException
            (wlanFetch, "71,INV"),
            ("ABORt:WLAN:MEAS1:MEValuation", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("INITiate:WLAN:MEAS1:MEValuation", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("FETCh:WLAN:MEAS1:MEValuation:STATe?", "RDY"),
            (wlanFetch, "71,INV"),
        ], deadline.Token);

        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var stdRes = new TestResult();
        await executor.ExecuteAsync(Item("VS_W", "WLAN_TX_SD|CONFigure:WLAN:MEAS1:ISIGnal:STANdard VHTofdm"), stdRes, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, stdRes.Status);
        var bwRes = new TestResult();
        await executor.ExecuteAsync(Item("VS_W", "WLAN_TX_BW|CONFigure:WLAN:MEAS1:ISIGnal:BWIDth BW80mhz"), bwRes, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, bwRes.Status);

        var readItem = Item("VS_R", $"WIFI_CH155|{wlanFetch}|12", "6", "11", "dbm");
        var recovered = new TestResult();
        await executor.ExecuteAsync(readItem, recovered, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, recovered.Status);
        Assert.Equal("8.9", Assert.Single(recovered.Measurements).Value);

        var persistent71 = new TestResult();
        await executor.ExecuteAsync(readItem, persistent71, ctx, deadline.Token);
        Assert.Equal(TestStatus.Fail, persistent71.Status);
        Assert.Contains("Signal Bandwidth Mismatch", persistent71.Message);

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public void Button_box_in3_keeps_series_relay_closed_and_lvds_start_comp_uses_extended_timeout()
    {
        var in1 = ScriptLabViewExecutor.ResolveDmcNamedAdoOps("BUTTON_BOX_IN1-T");
        var in2 = ScriptLabViewExecutor.ResolveDmcNamedAdoOps("BUTTON_BOX_IN2-T");
        var in3 = ScriptLabViewExecutor.ResolveDmcNamedAdoOps("BUTTON_BOX_IN3-T");
        Assert.NotNull(in1);
        Assert.NotNull(in2);
        Assert.NotNull(in3);
        Assert.Equal([("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", false)], in1);
        Assert.Equal([("BUTTON_BOX_IN_510R", true), ("BUTTON_BOX_IN_6.92K", false)], in2);
        Assert.Equal([("BUTTON_BOX_IN_510R", true), ("BUTTON_BOX_IN_6.92K", true)], in3);

        var path = Path.Combine(Path.GetTempPath(), $"lvds-timeout-{Guid.NewGuid():N}.xlsx");
        try
        {
            using var workbook = new XLWorkbook();
            var groups = workbook.AddWorksheet("TestGroup");
            groups.Cell("A1").Value = "Part Group";
            groups.Cell("B1").Value = "Sequence";
            groups.Cell("C1").Value = "TEST?";
            groups.Cell("A2").Value = "LVDS_Test";
            groups.Cell("B2").Value = "P";
            groups.Cell("C2").Value = "√";
            workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
            var steps = workbook.AddWorksheet("LVDS_Test");
            steps.Cell("A1").Value = "Function";
            steps.Cell("B1").Value = "Type";
            steps.Cell("C1").Value = "Step Name";
            steps.Cell("B2").Value = "LvdsStartComp";
            steps.Cell("C2").Value = "ABT-LvdsComp[1_0_5000_1400_5000_101_13000_FE0000_0_3000]";
            workbook.SaveAs(path);

            var script = ExcelScriptLoader.Load(path, [ProfileFactory.CreateDvWorkbook()], BenchConfig.CreateLabViewDefault());
            var item = Assert.Single(script.Items);
            Assert.True(item.TimeoutMs >= 45000, $"Expected LVDS step TimeoutMs >= 45000, got {item.TimeoutMs}");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SharedBench_waits_for_voltage_readback_to_settle()
    {
        var readings = new Queue<double>([13.8, 10.2, 8.15]);
        var psu = new SettlingFakePowerSupply(readings);
        var logs = new List<string>();
        var bench = new SharedBenchCoordinator(psu, null);
        bench.Log += logs.Add;
        await bench.WaitForVoltageSettledAsync(8.0, CancellationToken.None, toleranceV: 0.35, maxAttempts: 5, pollIntervalMs: 10);
        Assert.Empty(readings);
        Assert.Contains(logs, l => l.Contains("settled at 8.15 V"));
    }

    private sealed class SettlingFakePowerSupply(Queue<double> readings) : FigKeyTestSuite.Core.Comm.Instruments.IPowerSupply
    {
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOutputAsync(bool on, CancellationToken ct = default) => Task.CompletedTask;
        public Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) =>
            Task.FromResult<double?>(readings.Count > 0 ? readings.Dequeue() : 8.0);
    }

    [Fact]
    public void Abt_lvds_settle_retry_ican_relay_cache_and_zero_alloc_canlog_format_work()
    {
        // 1. ABT camera settle & LvdsResult rgb_cnt_pixel retry trigger
        var abtSpec = ScriptLabViewExecutor.ParseLegacyLvdsStartComp("ABT-LvdsComp[1_0_5000_1400_5000_101_13000_FE0000_0_3000]");
        var fidSpec = ScriptLabViewExecutor.ParseLegacyLvdsStartComp("FID-LvdsComp[0_0_2000_101_1600_101_600_0000FF_0_1000]");
        Assert.True(ScriptLabViewExecutor.ShouldDelayAbtCameraSettle(abtSpec));
        Assert.False(ScriptLabViewExecutor.ShouldDelayAbtCameraSettle(fidSpec));
        Assert.True(ScriptLabViewExecutor.ShouldRestartLvdsCompareOnRetry([
            Measurement.Number("ABT_1_J2_CH1_rgb_cnt_pixel", 0, "pixel", 2580000, 2600000),
            Measurement.Number("ABT_1_J2_CH1_fps", 60, "fps", 55, 65),
        ]));
        Assert.False(ScriptLabViewExecutor.ShouldRestartLvdsCompareOnRetry([
            Measurement.Number("ABT_1_J2_CH1_rgb_cnt_pixel", 2590000, "pixel", 2580000, 2600000),
            Measurement.Number("ABT_1_J2_CH1_fps", 30, "fps", 55, 65),
        ]));

        // 2. DmcManualConfig recent CAN relay cache avoids redundant COM20 readback lock
        var dmc = new DmcManualConfig
        {
            Port = "COM20",
            ModuleId = 1,
            Kl30Channel = 1,
            IgnitionChannel = 17,
            CanRelays = new(StringComparer.OrdinalIgnoreCase)
            {
                ["BLCAN"] = new(1, 3),
                ["ICAN"] = new(1, 4),
            },
        };
        var bits = new char[48];
        Array.Fill(bits, '0');
        string Send(string cmd)
        {
            var ch = int.Parse(cmd.Substring(5, 2));
            bits[ch - 1] = cmd[^1];
            return cmd + ",OK";
        }
        Assert.False(dmc.HasRecentCanRelay("ICAN", 1));
        Assert.True(dmc.OperateCanRelay("ICAN", true, CancellationToken.None, () => new string(bits), Send));
        Assert.True(dmc.HasRecentCanRelay("ICAN", 1));
        Assert.False(dmc.HasRecentCanRelay("BLCAN", 1));
        Assert.True(dmc.OperateCanRelay("BLCAN", true, CancellationToken.None, () => new string(bits), Send));
        Assert.False(dmc.HasRecentCanRelay("ICAN", 1));
        Assert.True(dmc.HasRecentCanRelay("BLCAN", 1));
        _ = dmc.OperateRelays("RESET", false, CancellationToken.None, () => new string(bits), Send);
        Assert.False(dmc.HasRecentCanRelay("BLCAN", 1));

        // 3. Zero-allocation CANLOG formatter matches exact legacy output
        var buf = new char[512];
        var ts = new DateTime(2026, 12, 8, 15, 49, 56, 503);
        var rxFrame = new FigKeyTestSuite.Core.Comm.Can.CanFrame(0x712, [0x02, 0x10, 0x01, 0x55], false, true, true);
        var rxLen = FigKeyTestSuite.Core.Cycle.FigKeyLog.FormatCanLogLine(buf, ts, isTx: false, rxFrame, periodMs: null);
        Assert.Equal("2026-12-08 15:49:56.503   RX: 0x712:02\t10\t01\t55\r\n", new string(buf, 0, rxLen));

        var txFrame = new FigKeyTestSuite.Core.Comm.Can.CanFrame(0x109, [0xAA, 0x00, 0xFF], false, true, true);
        var txLen = FigKeyTestSuite.Core.Cycle.FigKeyLog.FormatCanLogLine(buf, ts, isTx: true, txFrame, periodMs: 20);
        Assert.Equal("2026-12-08 15:49:56.503   TX: 0x109:AA\t00\tFF_CYC_20ms\r\n", new string(buf, 0, txLen));
    }

    [Fact]
    public void EthP8_vlan_source_selection_and_abt_camera_open_settle_helpers_work()
    {
        // 1. new-pc VLAN layout (DUT1VLAN11..DUT6VLAN16 = 172.20.20.191..196) maps each station to its own NIC
        string[] newPcIps = [
            "172.20.20.191", "172.20.20.192", "172.20.20.193", "172.20.20.194", "172.20.20.195", "172.20.20.196",
            "172.20.20.231", "172.20.20.232", "172.20.20.233", "172.20.20.234", "172.20.20.235", "172.20.20.236",
        ];
        Assert.Equal("172.20.20.191", ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP8", "172.20.20.33", 0, newPcIps)[0]);
        Assert.Equal("172.20.20.193", ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP8", "172.20.20.33", 2, newPcIps)[0]);
        Assert.Equal("172.20.20.196", ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP8", "172.20.20.33", 5, newPcIps)[0]);
        Assert.Equal("172.20.20.234", ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP7", "172.20.20.33", 3, newPcIps)[0]);

        // 2. ABT cancel-image and camera-open UDS request matchers
        Assert.True(ScriptUdsExecutor.IsLegacyAbtCancelImageRequest([0x31, 0x01, 0xC0, 0x15, 0x01, 0x07, 0x00]));
        Assert.False(ScriptUdsExecutor.IsLegacyAbtCancelImageRequest([0x31, 0x01, 0xC0, 0x15, 0x01, 0x07, 0x01]));
        Assert.True(ScriptUdsExecutor.IsLegacyCameraOpenRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x06, 0x01])); // DMS
        Assert.True(ScriptUdsExecutor.IsLegacyCameraOpenRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x09, 0x01])); // NGX
        Assert.False(ScriptUdsExecutor.IsLegacyCameraOpenRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x06, 0x00])); // Close

        // 3. TSN active guard exposes idle state cleanly
        Assert.False(ScriptLabViewExecutor.IsAnyTsnJobActive());
    }

    [Fact]
    public void Unprefixed_UDS_defaults_to_LegacyDcanNode_when_in_CanDiag_and_8678CamSetting_loads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"figkey-uds8678-{Guid.NewGuid():N}.xlsx");
        try
        {
            using var workbook = new XLWorkbook();
            var groups = workbook.AddWorksheet("TestGroup");
            groups.Cell("A1").Value = "Part Group";
            groups.Cell("B1").Value = "Sequence";
            groups.Cell("C1").Value = "TEST?";
            groups.Cell("A2").Value = "Diag";
            groups.Cell("B2").Value = "P";
            groups.Cell("C2").Value = "√";

            var diag = workbook.AddWorksheet("CAN-Diag");
            diag.Cell("A1").Value = "CAN Message";
            diag.Cell("B1").Value = "Command";
            diag.Cell("C1").Value = "Respond";
            diag.Cell("A2").Value = "Read_Software_Version";
            diag.Cell("B2").Value = "22 F1 95";
            diag.Cell("C2").Value = "62 F1 95";
            diag.Cell("A3").Value = "Read_Batt_Adc";
            diag.Cell("B3").Value = "22 F1 10";
            diag.Cell("C3").Value = "62 F1 10";

            var judgeF = workbook.AddWorksheet("CAN_Jugde_F");
            judgeF.Cell("A1").InsertData(new[]
            {
                new object[] { "CAN Message", "Data", "Scale", "Offset", "Min", "Max", "Unit" },
                ["Read_Batt_Adc", "Byte;3,1", 1.0, 0.0, 0.0, 255.0, "cnt"],
            });

            var steps = workbook.AddWorksheet("Diag");
            steps.Cell("A1").Value = "Function";
            steps.Cell("B1").Value = "Type";
            steps.Cell("C1").Value = "Step Name";
            steps.Cell("B2").Value = "UDS";
            steps.Cell("C2").Value = "Read_Software_Version";
            steps.Cell("B3").Value = "UDS_Jugde_F";
            steps.Cell("C3").Value = "Read_Batt_Adc";
            steps.Cell("B4").Value = "UDS";
            steps.Cell("C4").Value = "Unknown_Not_In_Dict";
            steps.Cell("B5").Value = "CameraPara";
            steps.Cell("C5").Value = "8678CamSettingJ5_CH1[4_0_1920_1080_60]";
            steps.Cell("B6").Value = "CameraPara";
            steps.Cell("C6").Value = "8678CamSettingJ5_CH2[4_1_1920_2160_30]";
            workbook.SaveAs(path);

            var bench = BenchConfig.CreateLabViewDefault();
            bench.Stations[0].LegacyDcan = new UdsNodeConfig
            {
                Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
            };
            var script = ExcelScriptLoader.Load(path, [ProfileFactory.CreateDvWorkbook()], bench);
            Assert.Equal(5, script.Items.Count);
            Assert.Equal(ScriptFormat.UdsExecutor, script.Items[0].Executor);
            Assert.Equal(BenchConfig.LegacyDcanNode, script.Items[0].Params.GetInt("node", -1));
            Assert.Equal(ScriptFormat.UdsExecutor, script.Items[1].Executor);
            Assert.Equal(BenchConfig.LegacyDcanNode, script.Items[1].Params.GetInt("node", -1));
            Assert.Equal(ScriptFormat.UnavailableExecutor, script.Items[2].Executor);
            Assert.Equal(ScriptFormat.LabViewExecutor, script.Items[3].Executor);
            Assert.Equal(ScriptFormat.LabViewExecutor, script.Items[4].Executor);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LvdsResult_maps_ErrCount_without_underscore_to_error_record_count()
    {
        var judges = new System.Text.Json.Nodes.JsonArray
        {
            new System.Text.Json.Nodes.JsonObject
            {
                ["signal"] = "FID_1_J1_CH1|rgb_cnt_pixel|width|height|fps|ErrCount",
                ["min"] = "730000|1920|720|55|0",
                ["max"] = "770000|1920|720|65|2",
                ["unit"] = "pixel|pixel|pixel|fps|count",
                ["factor"] = 1,
                ["offset"] = 0,
            }
        };
        var status = new FigKeyTestSuite.Core.Comm.Rsu.LvdsNativeClient.LvdsImageStatus
        {
            StatisticsPixelCount = 750000,
            Width = 1920,
            Height = 720,
            Fps = 58,
        };

        var measures = ScriptLabViewExecutor.BuildLvdsResultMeasurements("FID_1", 0, 0, judges, status, errorCount: 0);

        Assert.Equal(5, measures.Count);
        var fps = Assert.Single(measures, m => m.Name == "FID_1_J1_CH1_fps");
        var err = Assert.Single(measures, m => m.Name == "FID_1_J1_CH1_ErrCount");
        Assert.Equal(58, fps.Numeric);
        Assert.Equal(0, err.Numeric);
        Assert.All(measures, m => Assert.True(m.Pass));
    }

    private static TestItemDefinition Item(string type, string command, string min = "", string max = "", string unit = "", string? srcSheet = null, int? srcRow = null)
    {
        var item = new TestItemDefinition
        {
            Executor = ScriptFormat.LabViewExecutor,
            Params = new() { ["lv_type"] = type, ["lv_command"] = command, ["lv_min"] = min, ["lv_max"] = max, ["lv_unit"] = unit },
        };
        if (srcSheet is not null) item.Params["src_sheet"] = srcSheet;
        if (srcRow is not null) item.Params["src_row"] = srcRow.Value;
        return item;
    }

    private static async Task ServeAsync(TcpListener listener, (string Command, string? Reply)[] exchanges, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var reader = new StreamReader(client.GetStream());
        using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
        foreach (var (command, reply) in exchanges)
        {
            Assert.Equal(command, await reader.ReadLineAsync(ct));
            if (reply is not null) await writer.WriteLineAsync(reply.AsMemory(), ct);
        }
    }
}
