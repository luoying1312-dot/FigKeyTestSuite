using System.Diagnostics;
using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Comm.Uds;
using FigKeyTestSuite.Core.Diagnostics;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Engine;

/// <summary>测试执行器：负责填充 <see cref="TestResult"/>（状态、测量值、原始数据）。</summary>
public interface ITestExecutor
{
    string Key { get; }
    bool RequiresAgent(TestItemDefinition item) => false;
    Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct);
}

/// <summary>uds.session：0x10 诊断会话控制，验证肯定响应（DV-BOOT-02）。</summary>
public sealed class UdsSessionExecutor : ITestExecutor
{
    public string Key => "uds.session";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var session = (byte)item.Params.GetInt("session", 0x03);
        var resp = await ctx.RequireUds().SessionControlAsync(session, ct, result.Raw).ConfigureAwait(false);
        var ok = resp.Length >= 2 && resp[0] == 0x50 && resp[1] == session;
        result.Measurements.Add(Measurement.Text("Session Control Response", UdsClient.Hex(resp), $"50 {session:X2} ...", ok));
        result.JudgeFromMeasurements($"Entered session 0x{session:X2}");
    }
}

/// <summary>uds.unlock：扩展会话 + Security Access Level 1 + TesterPresent（DV Step 3）。</summary>
public sealed class UdsUnlockExecutor : ITestExecutor
{
    public string Key => "uds.unlock";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        await uds.SessionControlAsync(0x03, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Extended Session (10 03)", "Positive response", "50 03", true));
        await uds.SecurityAccessAsync((byte)ctx.Profile.Diag.SecuritySeedSubFunction, SeedKey.Level1, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Security Access Level 1 (27 01/02)", "Unlocked", "67 02", true));
        uds.StartTesterPresent();
        result.Measurements.Add(Measurement.Text("Tester Present (3E 80)", $"Sent every {uds.TesterPresentIntervalMs} ms", null, null));
        result.JudgeFromMeasurements("Extended session established and Security Access Level 1 unlocked");
    }
}

/// <summary>uds.floats：读取电压（0x0367）或温度（0x0366）DID 并逐路判定。</summary>
public sealed class UdsFloatsExecutor : ITestExecutor
{
    public string Key => "uds.floats";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var source = item.Params.GetString("source", "voltages");
        var names = (item.Params["names"] as JsonArray)?.Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recordOnly = (item.Params["record_only_names"] as JsonArray)?
            .Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uds = ctx.RequireUds();
        var big = ctx.Profile.Diag.FloatBigEndian;
        var temperature = source == "temperatures";
        result.Section = temperature ? "temperature" : "voltage";
        var data = await uds.ReadDidAsync(temperature ? ctx.Profile.TemperatureDid : ctx.Profile.VoltageDid, ct, result.Raw).ConfigureAwait(false);
        var expectedBytes = item.Params.GetInt("expected_bytes", 0);
        var legacyLayout = expectedBytes > 0 && data.Length != expectedBytes &&
            data.Length == item.Params.GetInt("legacy_bytes", -1);
        if (expectedBytes > 0 && data.Length != expectedBytes && !legacyLayout)
        {
            result.Measurements.Add(Measurement.Text("Data Length", $"{data.Length} bytes", $"{expectedBytes} bytes", false));
            result.JudgeFromMeasurements();
            return;
        }

        if (temperature)
        {
            var specs = ctx.Profile.Temperatures.Where(t => names is null || names.Contains(t.Name));
            if (recordOnly is not null)
                specs = specs.Select(t => recordOnly.Contains(t.Name) ? new TempSpec { Name = t.Name, Offset = t.Offset, Judge = false } : t);
            result.Measurements.AddRange(DidParsers.ParseTemperatures(data, specs, big));
        }
        else
        {
            var specs = ctx.Profile.Voltages.Where(r => names is null || names.Contains(r.Name));
            if (recordOnly is not null)
                specs = specs.Select(r => recordOnly.Contains(r.Name) ? new RailSpec { Name = r.Name, Offset = r.Offset, Judge = false } : r);
            result.Measurements.AddRange(DidParsers.ParseVoltages(data, specs, big));
        }
        if (result.Measurements.Count == 0) throw new TestSetupException("The names parameter did not match any measurement");
        result.JudgeFromMeasurements("All measurements are within specification");
        if (legacyLayout && result.Status == TestStatus.Pass)
        {
            result.Status = TestStatus.Warn;
            result.Message = $"Legacy {data.Length}-byte layout: available channels checked. {expectedBytes - data.Length} bytes of newer fields are missing.";
        }
    }
}

/// <summary>uds.versions：读取 SW/HW 版本并与 Master File 核对（DV Step 4）。</summary>
public sealed class UdsVersionsExecutor : ITestExecutor
{
    public string Key => "uds.versions";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "version";
        var uds = ctx.RequireUds();
        var dids = item.Params["dids"] as JsonArray ?? throw new TestSetupException("The dids parameter is unconfigured");
        var unconfigured = 0;
        var missingReference = 0;
        foreach (var node in dids.OfType<JsonObject>())
        {
            var did = node.GetInt("did", 0);
            if (did == 0xF189) ctx.Run.SoftwareVersion = "";
            var key = did.ToString("X4");
            var name = $"{node.GetString("name", "DID")} ({key})";
            var judge = node.GetBool("judge", false);
            string value;
            try
            {
                var data = await uds.ReadDidAsync(did, ct, result.Raw).ConfigureAwait(false);
                var expectedBytes = node.GetInt("bytes", 0);
                if (expectedBytes > 0 && data.Length != expectedBytes)
                {
                    result.Measurements.Add(Measurement.Text(name, $"{data.Length} bytes", $"{expectedBytes} bytes", false));
                    continue;
                }
                value = node.GetString("type", "ascii") switch
                {
                    "bootloader" => DidParsers.ParseBootloaderVersion(data),
                    "internalVersion" => DidParsers.InternalVersionSummary(data),
                    "mis" => FormatMis(data, ctx),
                    "hex" => UdsClient.Hex(data),
                    _ => DidParsers.Ascii(data),
                };
            }
            catch (UdsNegativeResponseException e)
            {
                // 部分 DID 在当前软件版本尚未实现（接口表备注：计划 PI 26.12 开发）
                result.Measurements.Add(Measurement.Text(name, $"<NRC 0x{e.Nrc:X2}>", judge ? "Positive response" : "Record only", judge ? false : null));
                continue;
            }

            if (did == 0xF189) ctx.Run.SoftwareVersion = value;
            var matchF189 = node.GetBool("match_f189", false);
            if (matchF189)
            {
                var f189 = ctx.Run.SoftwareVersion;
                if (string.IsNullOrWhiteSpace(f189)) missingReference++;
                result.Measurements.Add(Measurement.Text($"{name} vs F189", value,
                    string.IsNullOrWhiteSpace(f189) ? "Read F189 first" : f189,
                    string.IsNullOrWhiteSpace(f189) ? null : string.Equals(f189, value, StringComparison.OrdinalIgnoreCase)));
            }
            if (!judge)
            {
                result.Measurements.Add(Measurement.Text(name, value, "Record only", null));
                continue;
            }
            ctx.Project.MasterFile.TryGetValue(key, out var expected);
            if (matchF189 && string.IsNullOrWhiteSpace(expected))
                ctx.Project.MasterFile.TryGetValue("F189", out expected);
            if (string.IsNullOrWhiteSpace(expected))
            {
                unconfigured++;
                result.Measurements.Add(Measurement.Text(name, value, "Master File is unconfigured", null));
            }
            else
            {
                var same = string.Equals(expected.Trim(), value, StringComparison.OrdinalIgnoreCase);
                result.Measurements.Add(Measurement.Text(name, value, expected.Trim(), same));
            }
        }
        result.JudgeFromMeasurements(result.Measurements.Any(m => m.Pass.HasValue)
            ? "Version checks passed"
            : "Version and traceability data recorded");
        if (result.Status == TestStatus.Pass && (unconfigured > 0 || missingReference > 0))
        {
            result.Status = TestStatus.Warn;
            result.Message = string.Join(". ", new[]
            {
                unconfigured > 0 ? $"Missing Master File values: {unconfigured}" : null,
                missingReference > 0 ? $"Missing successful F189 reading: {missingReference}" : null
            }.Where(s => s is not null));
        }
    }

    private static string FormatMis(byte[] data, TestContext ctx)
    {
        var (panel, serial) = DidParsers.ParseMis(data);
        ctx.Run.Mis = string.IsNullOrEmpty(serial) ? panel : $"{panel}-{serial}";
        return ctx.Run.Mis;
    }
}

/// <summary>uds.bootcounter：读取 Boot Counter 初始值 / 结束值并计算差值（DV Step 5 / 11）。</summary>
public sealed class UdsBootCounterExecutor : ITestExecutor
{
    public const string StateKey = "bootcounter.start";
    public string Key => "uds.bootcounter";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "bootcounter";
        var mode = item.Params.GetString("mode", "start");
        if (mode != "end") ctx.State.Remove(StateKey);
        var names = ctx.Profile.BootCounters;
        var data = await ctx.RequireUds().ReadDidAsync(ctx.Profile.BootCounterDid, ct, result.Raw).ConfigureAwait(false);
        var expectedBytes = item.Params.GetInt("expected_bytes", 0);
        if (expectedBytes > 0 && data.Length != expectedBytes)
        {
            result.Measurements.Add(Measurement.Text("Data Length", $"{data.Length} bytes", $"{expectedBytes} bytes", false));
            result.JudgeFromMeasurements();
            return;
        }
        var values = DidParsers.ParseBootCounters(data, names);
        result.Measurements.Add(Measurement.Text("Data Length", $"{data.Length} bytes", null, null));

        if (mode != "end")
        {
            ctx.State[StateKey] = values;
            foreach (var n in names)
                result.Measurements.Add(new Measurement { Name = n, Value = values[n].ToString(), Numeric = values[n], Expected = "Record only" });
            result.Status = TestStatus.Pass;
            result.Message = $"Recorded initial Boot Counters (boot_okay_cnt = {values[names[0]]})";
            return;
        }

        if (!ctx.State.TryGetValue(StateKey, out var startObj) || startObj is not Dictionary<string, ulong> start)
        {
            foreach (var n in names)
                result.Measurements.Add(new Measurement { Name = n, Value = values[n].ToString(), Numeric = values[n], Expected = "Record only" });
            result.Status = TestStatus.Warn;
            result.Message = "Read the initial Boot Counters before calculating deltas";
            return;
        }

        long? expectedBootDelta = item.Params["expected_boot_delta"] is null ? null : item.Params.GetInt("expected_boot_delta", 0);
        AddDeltas(result, names, start, values, expectedBootDelta);
        result.JudgeFromMeasurements("All fail_cnt_xxx deltas are zero. No unexpected resets occurred.");
    }

    internal static void AddDeltas(TestResult result, IReadOnlyList<string> names,
        IReadOnlyDictionary<string, ulong> start, IReadOnlyDictionary<string, ulong> values, long? expectedBootDelta)
    {
        for (var i = 0; i < names.Count; i++)
        {
            var n = names[i];
            var delta = (decimal)values[n] - start[n];
            long? expected = i == 0 ? expectedBootDelta : 0;
            var m = new Measurement
            {
                Name = "Δ " + n,
                Value = $"{start[n]} → {values[n]} (Δ={delta})",
                Numeric = (double)delta,
                Expected = expected.HasValue ? $"Δ = {expected}" : "Record only",
                Pass = expected.HasValue ? delta == expected.Value : null,
            };
            result.Measurements.Add(m);
        }
    }
}

/// <summary>DTC 读取与比对的公共逻辑。</summary>
internal static class DtcHelper
{
    public static async Task ReadAndCompareAsync(TestResult result, TestContext ctx, CancellationToken ct,
        bool recordOnly = false, HashSet<int>? allowedOverride = null)
    {
        var mask = (byte)ctx.Profile.Diag.DtcStatusMask;
        var dtcs = await ctx.RequireUds().ReadDtcByStatusMaskAsync(mask, ct, result.Raw).ConfigureAwait(false);
        var allowed = allowedOverride ?? ctx.AllowedDtcs();
        result.Measurements.Add(Measurement.Text("DTC Count", dtcs.Count.ToString(), null, null));
        foreach (var d in dtcs)
        {
            var isAllowed = allowed.Contains(d.Code);
            result.Measurements.Add(new Measurement
            {
                Name = "DTC " + d.Hex,
                Value = $"{DtcCatalog.Describe(d.Code)} [status 0x{d.Status:X2}]",
                Expected = recordOnly ? "Record only" : isAllowed ? "Allowed DTC" : "Unexpected DTC",
                Pass = recordOnly ? null : isAllowed,
            });
        }
        if (recordOnly)
        {
            result.JudgeFromMeasurements($"Recorded {dtcs.Count} DTCs before clearing");
            return;
        }
        var bad = dtcs.Count(d => !allowed.Contains(d.Code));
        result.JudgeFromMeasurements(dtcs.Count == 0 ? "No DTCs" : $"All {dtcs.Count} DTCs are on the allowed list");
        if (bad > 0) result.Message = $"Found {bad} unexpected DTCs: " +
            string.Join(", ", dtcs.Where(d => !allowed.Contains(d.Code)).Select(d => DtcCatalog.Describe(d.Code)));
    }
}

/// <summary>uds.dtc.read：0x19 0x02 读取 DTC 并与 Allowed DTC 列表比对（DV-DTC-01/02）。</summary>
public sealed class UdsDtcReadExecutor : ITestExecutor
{
    public string Key => "uds.dtc.read";

    public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "dtc";
        return DtcHelper.ReadAndCompareAsync(result, ctx, ct, item.Params.GetBool("record_only", false));
    }
}

/// <summary>uds.dtc.clear：0x14 清除全部 DTC 后再次读取验证（DV Step 8）。</summary>
public sealed class UdsDtcClearExecutor : ITestExecutor
{
    public string Key => "uds.dtc.clear";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "dtc";
        var waitMs = item.Params.GetInt("settle_ms", 500);
        HashSet<int>? allowedOverride = null;
        var uds = ctx.RequireUds();
        if (item.Params.GetBool("require_approved_conditions", false))
        {
            waitMs = item.Params.GetInt("settle_ms", -1);
            if (!item.Params.GetBool("approved_conditions", false) || waitMs <= 0 ||
                item.Params["allowed_dtcs"] is not JsonArray approved)
            {
                result.Status = TestStatus.Skipped;
                result.Message = "Confirm the DTC clear conditions and configure the approved wait and DTC list before clearing.";
                return;
            }
            if (waitMs >= item.TimeoutMs)
                throw new TestSetupException("DTC recheck wait must be shorter than the test step timeout.");
            allowedOverride = approved.Select(entry => DtcCatalog.ParseCode(entry?.ToString() ?? "")).ToHashSet();
            var prior = await uds.ReadDtcByStatusMaskAsync((byte)ctx.Profile.Diag.DtcStatusMask, ct, result.Raw).ConfigureAwait(false);
            result.Measurements.Add(Measurement.Text("DTCs before clear",
                prior.Count == 0 ? "None" : string.Join(", ", prior.Select(d => $"{d.Hex} (0x{d.Status:X2})"))));
        }
        var resp = await uds.ClearAllDtcAsync(ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Clear DTCs (14 FF FF FF)", UdsClient.Hex(resp), "54", resp.Length >= 1 && resp[0] == 0x54));
        await Task.Delay(waitMs, ct).ConfigureAwait(false);
        await DtcHelper.ReadAndCompareAsync(result, ctx, ct, allowedOverride: allowedOverride).ConfigureAwait(false);
    }
}

/// <summary>uds.faults：例程 0x31 读取主动故障 / Fault Storage（DV Step 9）。</summary>
public sealed class UdsFaultsExecutor : ITestExecutor
{
    public string Key => "uds.faults";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "fault";
        var diag = ctx.Profile.Diag;
        var rid = item.Params.GetInt("rid", diag.FaultRoutineId);
        var recordSize = item.Params.GetInt("record_size", diag.FaultRecordSize);
        var allowed = (item.Params["allowed_faults"] as JsonArray)?
            .Select(n => n?.ToString().Replace(" ", "").ToUpperInvariant() ?? "").ToHashSet() ?? new HashSet<string>();
        var uds = ctx.RequireUds();
        await ctx.EnsureUnlockedAsync(result, ct).ConfigureAwait(false);

        var start = await uds.RoutineControlAsync(0x01, rid, null, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text($"StartRoutine 0x{rid:X4}", UdsClient.Hex(start), "RoutineInfo = 10", start.Length >= 1 && start[0] == 0x10));
        var data = await uds.RoutineControlAsync(0x03, rid, null, ct, result.Raw).ConfigureAwait(false);
        var parsed = DidParsers.ParseFaultRoutine(data, recordSize);
        if (item.Params.GetBool("record_only", false))
        {
            var count = parsed.Faults.Count;
            var hasRecords = parsed.Indication is 0x00 or 0x01 && count > 0;
            var noRecords = parsed.Indication == 0x02 && count == 0;
            var validLayout = data.Length >= 2 && parsed.RoutineInfo == 0x10 &&
                (data.Length - 2) % recordSize == 0 && count <= diag.FaultMaxCount && (hasRecords || noRecords);
            result.Measurements.Add(Measurement.Text("Result Layout", $"{data.Length} bytes, {parsed.IndicationText}, {count} records",
                $"RoutineInfo 10, known indication, up to {diag.FaultMaxCount} records of {recordSize} bytes", validLayout));
            for (var i = 0; i < count; i++)
                result.Measurements.Add(Measurement.Text($"Fault #{i + 1}", parsed.Faults[i], "Record only"));
            result.JudgeFromMeasurements("Routine response layout verified");
            if (result.Status == TestStatus.Pass && hasRecords)
            {
                result.Status = TestStatus.Warn;
                result.Message = parsed.Indication == 0x00
                    ? "First batch recorded. Pagination and fault content require review."
                    : "Fault records require review against the approved fault map.";
            }
            return;
        }
        result.Measurements.Add(Measurement.Text("Indication", parsed.IndicationText, "no data (no active faults)",
            parsed.Indication == 0x02 ? true : parsed.Indication == 0x00 ? false : null));
        result.Measurements.Add(Measurement.Text("Fault Count", parsed.Faults.Count.ToString(), null, null));
        for (var i = 0; i < parsed.Faults.Count; i++)
        {
            var known = allowed.Contains(parsed.Faults[i]);
            result.Measurements.Add(Measurement.Text($"Fault #{i + 1}", parsed.Faults[i], known ? "Known Fault" : "Unexpected Fault", known));
        }
        result.JudgeFromMeasurements(parsed.Faults.Count == 0 ? "No active faults" : "All active faults are known");
    }
}

/// <summary>uds.load：读取 A 核（0x0326）/ R 核（0x0327）处理器负载。</summary>
public sealed class UdsLoadExecutor : ITestExecutor
{
    public string Key => "uds.load";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        var max = item.Params.GetDouble("max_avg_percent", double.NaN);
        var list = DidParsers.ParseACoreLoad(await uds.ReadDidAsync(0x0326, ct, result.Raw).ConfigureAwait(false));
        list.AddRange(DidParsers.ParseRCoreLoad(await uds.ReadDidAsync(0x0327, ct, result.Raw).ConfigureAwait(false)));
        if (!double.IsNaN(max))
        {
            foreach (var m in list.Where(m => m.Name.Contains("Average")))
            {
                m.Max = max;
                m.Pass = m.Numeric <= max;
            }
        }
        result.Measurements.AddRange(list);
        result.JudgeFromMeasurements("Processor load recorded");
    }
}

/// <summary>uds.rtt：UDS 请求-响应往返时延统计（PT-ETH-06）。</summary>
public sealed class UdsRttExecutor : ITestExecutor
{
    public string Key => "uds.rtt";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        var samples = Math.Max(1, item.Params.GetInt("samples", 100));
        var maxAvg = item.Params.GetDouble("max_avg_ms", 50);
        var did = item.Params.GetInt("did", 0xF186);
        var times = new List<double>(samples);
        var trace = new List<RawExchange>();
        for (var i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            await uds.ReadDidAsync(did, ct, i == 0 ? result.Raw : trace).ConfigureAwait(false);
            times.Add(sw.Elapsed.TotalMilliseconds);
            trace.Clear();
        }
        result.Measurements.Add(Measurement.Number("Average RTT", times.Average(), "ms", null, maxAvg, true, "0.00"));
        result.Measurements.Add(Measurement.Number("Maximum RTT", times.Max(), "ms", null, null, false, "0.00"));
        result.Measurements.Add(Measurement.Number("Minimum RTT", times.Min(), "ms", null, null, false, "0.00"));
        result.Measurements.Add(Measurement.Number("Sample Count", samples, null, null, null, false, "0"));
        result.JudgeFromMeasurements($"Average RTT across {samples} samples: {times.Average():0.00} ms");
    }
}

/// <summary>uds.tempmonitor：以 1 Hz 持续读取温度，验证刷新无中断（EE-TEMP-05）。</summary>
public sealed class UdsTempMonitorExecutor : ITestExecutor
{
    public string Key => "uds.tempmonitor";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "temperature";
        var uds = ctx.RequireUds();
        var seconds = Math.Max(2, item.Params.GetInt("duration_s", 10));
        var failures = 0;
        var maxGap = 0.0;
        var last = Stopwatch.StartNew();
        List<Measurement>? latest = null;
        for (var i = 0; i < seconds; i++)
        {
            var tick = Stopwatch.StartNew();
            try
            {
                var data = await uds.ReadDidAsync(ctx.Profile.TemperatureDid, ct, i == 0 ? result.Raw : null).ConfigureAwait(false);
                latest = DidParsers.ParseTemperatures(data, ctx.Profile.Temperatures, ctx.Profile.Diag.FloatBigEndian);
                if (i > 0) maxGap = Math.Max(maxGap, last.Elapsed.TotalMilliseconds);
                last.Restart();
            }
            catch (Exception e) when (e is TimeoutException or UdsNegativeResponseException) { failures++; }
            var remain = 1000 - (int)tick.ElapsedMilliseconds;
            if (remain > 0 && i < seconds - 1) await Task.Delay(remain, ct).ConfigureAwait(false);
        }
        result.Measurements.Add(Measurement.Number("Read Failures", failures, "times", null, 0, true, "0"));
        result.Measurements.Add(Measurement.Number("Maximum Refresh Interval", maxGap, "ms", null, 1500, true, "0"));
        if (latest is not null) result.Measurements.AddRange(latest);
        result.JudgeFromMeasurements($"Refreshed at 1 Hz for {seconds} s without interruption");
    }
}
