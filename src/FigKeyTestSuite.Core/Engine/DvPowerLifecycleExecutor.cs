using System.Diagnostics;
using System.Net.Sockets;
using FigKeyTestSuite.Core.Comm.DoIp;
using FigKeyTestSuite.Core.Diagnostics;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Simulation;

namespace FigKeyTestSuite.Core.Engine;

/// <summary>FSC 下电和受控重启。当前仅操作单个仿真 DUT 的 KL15 / KL30。</summary>
public sealed class DvPowerLifecycleExecutor : ITestExecutor
{
    private const string ShutdownBaseline = "dv.shutdown.bootcounter";
    public string Key => "dv.power.lifecycle";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "bootcounter";
        if (ctx.Hub.SimEcu is not { } unit)
        {
            result.Status = TestStatus.Skipped;
            result.Message = "Simulation only. Hardware KL15/KL30 mapping and shutdown timing must be commissioned first.";
            return;
        }

        switch (item.Params.GetString("action"))
        {
            case "shutdown":
                await ShutdownAsync(item, result, ctx, unit, ct).ConfigureAwait(false);
                break;
            case "restart":
                await RestartAsync(item, result, ctx, unit, ct).ConfigureAwait(false);
                break;
            default:
                throw new TestSetupException("Expected power lifecycle action 'shutdown' or 'restart'.");
        }
    }

    private static async Task ShutdownAsync(TestItemDefinition item, TestResult result, TestContext ctx, SimulatedEcu unit,
        CancellationToken ct)
    {
        ctx.State.Remove(ShutdownBaseline);
        var delay = item.Params.GetInt("sim_shutdown_wait_ms", 100);
        if (delay < 0 || delay >= item.TimeoutMs)
            throw new TestSetupException("Simulation shutdown wait must be non-negative and shorter than the step timeout.");

        await ctx.EnsureUnlockedAsync(result, ct).ConfigureAwait(false);
        var baseline = await ReadCountersAsync(result, ctx, ct).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Successful boots before shutdown", baseline[ctx.Profile.BootCounters[0]].ToString()));
        await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
        RecordEvent(result, "Stop Tester Present and disconnect diagnostics", "Completed");
        ct.ThrowIfCancellationRequested();

        unit.SetWakeLine(false);
        RecordEvent(result, "KL15 off", "KL30 still on");
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            var inactive = await VerifyDoIpInactiveAsync(result, ctx, ct).ConfigureAwait(false);
            result.Measurements.Add(Measurement.Text("DoIP after KL15 off", inactive ? "Unavailable" : "Still active", "Unavailable", inactive));
        }
        finally
        {
            unit.SetPower(false);
            RecordEvent(result, "KL30 off", "Simulated supply removed");
        }

        var instrument = new SimulatedBench(unit);
        var voltage = await instrument.MeasureOutputVoltageAsync(ct).ConfigureAwait(false) ?? double.NaN;
        var current = await instrument.MeasureCurrentmAAsync(ct).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Number("Simulated DUT terminal voltage", voltage, "V", 0, 0));
        result.Measurements.Add(Measurement.Number("Simulated DUT current", current, "mA", 0, 0));
        result.JudgeFromMeasurements("Simulated normal shutdown verified. Restart baseline saved.");
        if (result.Status == TestStatus.Pass)
            ctx.State[ShutdownBaseline] = baseline;
    }

    private static async Task RestartAsync(TestItemDefinition item, TestResult result, TestContext ctx, SimulatedEcu unit,
        CancellationToken ct)
    {
        if (!ctx.State.Remove(ShutdownBaseline, out var saved) || saved is not Dictionary<string, ulong> baseline || unit.Powered)
        {
            result.Status = TestStatus.Skipped;
            result.Message = "Complete normal shutdown in this run before starting a controlled restart.";
            return;
        }

        var dwell = item.Params.GetInt("sim_off_ms", 100);
        var readySeconds = item.Params.GetInt("timeout_s", ctx.Profile.Diag.BootTimeoutSec);
        if (dwell < 0 || readySeconds <= 0 || dwell + readySeconds * 1000L >= item.TimeoutMs)
            throw new TestSetupException("Simulation off-dwell and DoIP readiness window must fit inside the restart step timeout.");

        await Task.Delay(dwell, ct).ConfigureAwait(false);
        unit.SetPower(true);
        RecordEvent(result, "KL30 on", "Simulated supply restored");
        unit.SetWakeLine(true);
        RecordEvent(result, "KL15 on", "Simulated wake request");
        var validated = false;
        try
        {
            await DvPowerOnExecutor.WaitForDoIpAsync(result, ctx, readySeconds, ct).ConfigureAwait(false);
            if (result.Status != TestStatus.Pass) return;
            await ctx.EnsureUnlockedAsync(result, ct).ConfigureAwait(false);
            var after = await ReadCountersAsync(result, ctx, ct).ConfigureAwait(false);
            UdsBootCounterExecutor.AddDeltas(result, ctx.Profile.BootCounters, baseline, after, expectedBootDelta: 1);
            result.Message = "";
            result.JudgeFromMeasurements("One successful restart and no new failure counters.");
            validated = result.Status == TestStatus.Pass;
        }
        finally
        {
            if (!validated)
            {
                unit.SetWakeLine(false);
                unit.SetPower(false);
                RecordEvent(result, "KL15 and KL30 off", "Simulation reset after an incomplete or failed restart");
                await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<Dictionary<string, ulong>> ReadCountersAsync(TestResult result, TestContext ctx, CancellationToken ct)
    {
        var data = await ctx.RequireUds().ReadDidAsync(ctx.Profile.BootCounterDid, ct, result.Raw).ConfigureAwait(false);
        if (data.Length != 84)
            throw new InvalidDataException($"FSC Boot Counter requires 84 bytes. Received {data.Length}.");
        return DidParsers.ParseBootCounters(data, ctx.Profile.BootCounters);
    }

    private static async Task<bool> VerifyDoIpInactiveAsync(TestResult result, TestContext ctx, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            await ctx.Hub.ConnectEcuAsync(ctx.Profile, ctx.Project, ct).ConfigureAwait(false);
            RecordEvent(result, "Probe DoIP routing after KL15 off", "Activation succeeded", timer.Elapsed.TotalMilliseconds);
            return false;
        }
        catch (Exception error) when (error is DoIpException or SocketException or IOException)
        {
            RecordEvent(result, "Probe DoIP routing after KL15 off", error.Message, timer.Elapsed.TotalMilliseconds);
            return true;
        }
        finally
        {
            await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
        }
    }

    private static void RecordEvent(TestResult result, string action, string response, double elapsedMs = 0) =>
        result.Raw.Add(new RawExchange { Channel = "Simulation", Request = action, Response = response, ElapsedMs = elapsedMs });
}
