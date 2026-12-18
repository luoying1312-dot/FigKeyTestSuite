using System.Diagnostics;
using System.Globalization;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Scripts;

internal sealed record Cmw100Step(string Kind, string Label, string Command, int Field, double? Min, double? Max, string Unit)
{
    private const string WifiRf1OnSheet = "WIFI_TEST";
    private const int WifiRf1OnRow = 8;
    private const string WifiRf1OnLabel = "SOUCE_RF1_ON";
    private const string WifiRf1OnCommand = "CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON";
    private const string WifiGeneratorOnCommand = "SOURce:GPRF:GEN1:STATe ON";

    internal static bool IsType(string type) =>
        type.Equals("VS_W", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("VS_D", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("VS_R", StringComparison.OrdinalIgnoreCase);

    internal static bool IsItem(TestItemDefinition item) =>
        item.Executor == ScriptFormat.LabViewExecutor && IsType(item.Params.GetString("lv_type"));

    internal static void ValidateHardwareRun(int stationCount, IEnumerable<TestItemDefinition> items, UtsBenchConfig config)
    {
        if (stationCount <= 0 || !items.Any(IsItem)) return;
        _ = Cmw100Session.ResolveAddress(config);
    }

    internal static Cmw100Step Parse(string type, string command, string min, string max, string unit)
    {
        var kind = type.ToUpperInvariant();
        var parts = command.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Length > (kind == "VS_R" ? 3 : 2) ||
            parts[0].Length == 0 || parts[1].Length == 0)
            throw new FormatException($"{kind} expects a label, a SCPI command and an optional VS_R result index separated by '|'.");

        var scpi = parts[1];
        if (scpi.Any(c => !char.IsAscii(c) || char.IsControl(c)) || scpi.Contains(';') ||
            scpi.Count(c => c == '"') % 2 != 0 || scpi.Count(c => c == '\'') % 2 != 0)
            throw new FormatException($"{kind} requires one ASCII SCPI command with balanced quotes.");

        var queryCount = scpi.Count(c => c == '?');
        if (queryCount != (kind == "VS_W" ? 0 : 1))
            throw new FormatException($"{kind} expects {(kind == "VS_W" ? "a SCPI write" : "one SCPI query")}.");

        // CMW replies begin with reliability at index 0. The legacy result index is zero-based.
        var field = 1;
        if (parts.Length == 3 &&
            (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out field) || field < 0))
            throw new FormatException("VS_R result index must be a nonnegative zero-based integer.");

        var low = kind == "VS_R" ? ParseLimit(min, "lower") : null;
        var high = kind == "VS_R" ? ParseLimit(max, "upper") : null;
        if (low > high)
            throw new FormatException("VS_R lower limit exceeds the upper limit.");
        return new(kind, parts[0], scpi, field, low, high, unit);
    }

    internal async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.Simulated)
        {
            var value = Min is { } min && Max is { } max ? min / 2 + max / 2 : Min ?? Max ?? 0;
            if (ctx.Hub.SimulateFailure?.Invoke(item) == true)
            {
                result.Measurements.Add(Measurement.Text(Label, "Simulated instrument failure", null, false));
                result.JudgeFromMeasurements();
                return;
            }
            if (Kind == "VS_R") result.Measurements.Add(Measurement.Number(Label, value, Unit, Min, Max));
            else result.Measurements.Add(Measurement.Text(Label, Kind == "VS_D" ? "RDY (simulated)" : "Write accepted (simulated)", null, true));
            result.JudgeFromMeasurements("CMW100 simulation");
            return;
        }

        var instrument = ctx.Hub.RequireCmw100(ctx.Project.Uts);
        var clock = Stopwatch.StartNew();
        if (Kind == "VS_W")
        {
            if (IsWifiCh155Frequency(item))
            {
                var (reply, readback) = await instrument.RetuneWifiCh155Async(ct).ConfigureAwait(false);
                AddExchange(result, Command, reply, clock);
                result.Measurements.Add(Measurement.Text(Label, readback, null, true));
            }
            else
            {
                var response = await instrument.WriteCheckedAsync(Command, ct).ConfigureAwait(false);
                AddExchange(result, Command, response, clock);
                if (ShouldEnableWifiGenerator(item))
                {
                    var genOnResponse = await instrument.WriteCheckedAsync(WifiGeneratorOnCommand, ct).ConfigureAwait(false);
                    AddExchange(result, WifiGeneratorOnCommand, genOnResponse, clock);
                }
                result.Measurements.Add(Measurement.Text(Label, "SCPI write accepted", null, true));
            }
        }
        else if (Kind == "VS_D")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                while (true)
                {
                    var response = await instrument.QueryAsync(Command, deadline.Token).ConfigureAwait(false);
                    AddExchange(result, Command, response, clock);
                    var state = response.Split(',', 2, StringSplitOptions.TrimEntries)[0].Trim('"', '\'');
                    if (state.Equals("RDY", StringComparison.OrdinalIgnoreCase)) break;
                    if (!state.Equals("RUN", StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"CMW100 did not have a running or ready measurement. State: '{response}'.");
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("CMW100 did not reach RDY within 12 seconds.");
            }
            result.Measurements.Add(Measurement.Text(Label, "RDY", "RDY", true));
        }
        else
        {
            var response = await instrument.QueryAsync(Command, ct).ConfigureAwait(false);
            AddExchange(result, Command, response, clock);
            var fields = response.Split(',', StringSplitOptions.TrimEntries);
            if (!int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var reliability))
                throw new IOException($"CMW100 returned an invalid measurement reliability value '{fields[0]}'.");

            // WLAN 80 MHz (11ac VHTofdm) 切频/切带宽后首次抓帧可能返回可靠性码 71/8 或偏低读数；
            // 仅对 WLAN MEValuation 异常或首次超限时执行一次 ABORt + INITiate 重捕获，正常项零额外开销。
            if (ShouldRetryWlanMeasurement(Command, reliability, fields))
            {
                var abortCmd = "ABORt:WLAN:MEAS1:MEValuation";
                var initCmd = "INITiate:WLAN:MEAS1:MEValuation";
                var stateCmd = "FETCh:WLAN:MEAS1:MEValuation:STATe?";
                AddExchange(result, abortCmd, await instrument.WriteCheckedAsync(abortCmd, ct).ConfigureAwait(false), clock);
                await Task.Delay(250, ct).ConfigureAwait(false);
                AddExchange(result, initCmd, await instrument.WriteCheckedAsync(initCmd, ct).ConfigureAwait(false), clock);
                await WaitForReadyAsync(instrument, stateCmd, result, clock, ct).ConfigureAwait(false);
                response = await instrument.QueryAsync(Command, ct).ConfigureAwait(false);
                AddExchange(result, Command, response, clock);
                fields = response.Split(',', StringSplitOptions.TrimEntries);
                if (!int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out reliability))
                    throw new IOException($"CMW100 returned an invalid measurement reliability value '{fields[0]}'.");
            }

            if (reliability != 0 && reliability != 8)
            {
                // 仪器已正常应答，只是本次测量不可信。过载 / 欠载 / 触发超时 / 带宽不匹配说明产品发射信号或同步异常，
                // 判为测试项 FAIL 并写明原因；其余代码属于仪器或配置问题，仍按仪器错误处理。
                var reason = ReliabilityText(reliability);
                if (reliability is 3 or 4 or 6 or 71)
                {
                    result.Measurements.Add(Measurement.Text(Label,
                        $"No valid RF measurement: CMW reliability {reliability} = {reason}", "Reliability 0 (OK)", false));
                    result.JudgeFromMeasurements();
                    result.Message = $"CMW100 reliability {reliability} ({reason}): " + reliability switch
                    {
                        6 => "no RF burst was detected - check that the DUT is transmitting, the RF path / antenna switch and the trigger level.",
                        4 => "the RF signal is too weak - check the DUT output, RF path loss and expected power setting.",
                        71 => "the captured signal bandwidth/format did not match CMW100 settings - check WLAN standard/bandwidth configuration and DUT TX settling.",
                        _ => "the RF signal is too strong - check the expected power setting and attenuation.",
                    };
                    return;
                }
                throw new IOException($"CMW100 measurement reliability {reliability} ({reason}).");
            }
            if (Field >= fields.Length || !double.TryParse(fields[Field], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value) || Math.Abs(value) >= 9.9e37)
                throw new IOException($"CMW100 result field {Field} is missing or does not contain a valid measurement.");
            result.Measurements.Add(Measurement.Number(Label, value, Unit, Min, Max));
        }
        result.JudgeFromMeasurements();
    }

    internal bool ShouldRetryWlanMeasurement(string command, int reliability, string[] fields)
    {
        if (!command.StartsWith("FETCh:WLAN:MEAS1:MEValuation:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (reliability is 8 or 71)
            return true;
        if (reliability == 0 && (Min is not null || Max is not null) &&
            Field < fields.Length &&
            double.TryParse(fields[Field], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) && Math.Abs(value) < 9.9e37)
        {
            if ((Min is { } lo && value < lo) || (Max is { } hi && value > hi))
                return true;
        }
        return false;
    }

    private static async Task WaitForReadyAsync(Cmw100Session instrument, string stateCommand, TestResult result, Stopwatch clock, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                var response = await instrument.QueryAsync(stateCommand, deadline.Token).ConfigureAwait(false);
                AddExchange(result, stateCommand, response, clock);
                var state = response.Split(',', 2, StringSplitOptions.TrimEntries)[0].Trim('"', '\'');
                if (state.Equals("RDY", StringComparison.OrdinalIgnoreCase)) break;
                if (!state.Equals("RUN", StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"CMW100 did not have a running or ready measurement. State: '{response}'.");
                await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("CMW100 did not reach RDY within 12 seconds.");
        }
    }

    internal bool ShouldEnableWifiGenerator(TestItemDefinition item) =>
        Kind == "VS_W" &&
        Label.Equals(WifiRf1OnLabel, StringComparison.OrdinalIgnoreCase) &&
        Command.Equals(WifiRf1OnCommand, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetString("src_sheet").Equals(WifiRf1OnSheet, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetInt("src_row", 0) == WifiRf1OnRow;

    private bool IsWifiCh155Frequency(TestItemDefinition item) =>
        Label.Equals("WLAN_RX_Cfg_CH155", StringComparison.OrdinalIgnoreCase) &&
        Command.Equals(Cmw100Session.WifiCh155FrequencyCommand, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetString("src_sheet").Equals(WifiRf1OnSheet, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetInt("src_row", 0) == 18;

    /// <summary>R&amp;S CMW 测量结果首字段“可靠性指示”的含义（0 = OK）。</summary>
    internal static string ReliabilityText(int code) => code switch
    {
        0 => "OK",
        1 => "Measurement Timeout",
        2 => "Capture Buffer Overflow",
        3 => "Overdriven",
        4 => "Underdriven",
        5 => "Measurement Error",
        6 => "Trigger Timeout",
        7 => "Acquisition Error",
        8 => "Sync Error",
        9 => "Uncalibrated",
        15 => "Reference Frequency Error",
        16 => "RF Not Available",
        17 => "RF Level not Settled",
        18 => "RF Frequency not Settled",
        19 => "Call not Established",
        20 => "Call Type not Usable",
        21 => "Call Lost",
        23 => "Missing Option",
        24 => "Invalid RF Setting",
        26 => "Resource Conflict",
        27 => "No Sensor Connected",
        30 => "File not Found",
        50 => "Startup Error",
        51 => "No Reply",
        52 => "Connection Error",
        53 => "Configuration Error",
        54 => "Filesystem Error",
        70 => "Wrong Standard",
        71 => "Signal Bandwidth Mismatch",
        72 => "Wrong Modulation",
        101 => "Firmware Error",
        _ => "unknown reliability code",
    };

    private static double? ParseLimit(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "/") return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            return value;
        throw new FormatException($"VS_R {name} limit must be a finite number. Found '{text}'.");
    }

    private static void AddExchange(TestResult result, string command, string response, Stopwatch clock)
    {
        result.Raw.Add(new RawExchange { Channel = "CMW100", Request = command, Response = response, ElapsedMs = clock.Elapsed.TotalMilliseconds });
        clock.Restart();
    }
}
