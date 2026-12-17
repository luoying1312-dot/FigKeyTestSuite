using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Engine;

/// <summary>
/// 步骤重测规则（对应原台架步骤表第 7 列重测次数、第 8 列重测间隔）：
/// 第一次 PASS 就不再重测；FAIL 则按间隔一直重测到设定次数，以最后一次结果为准。
/// UDS、LVDS 步骤在执行器内部已按同样规则重测，这里不再重复。
/// </summary>
internal static class StepRetry
{
    public static int Attempts(TestItemDefinition item)
    {
        var count = item.Params.GetInt("retry_count", 1);
        if (count <= 1 || SharedBenchCoordinator.IsSharedPowerStep(item)) return 1;
        if (item.Executor == ScriptFormat.UdsExecutor || item.Executor == ScriptFormat.UnavailableExecutor) return 1;
        if (item.Executor == ScriptFormat.LabViewExecutor)
        {
            var lvType = item.Params.GetString("lv_type").Trim();
            if (lvType.StartsWith("Lvds", StringComparison.OrdinalIgnoreCase) ||
                lvType.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
                lvType.Equals("SavePicture", StringComparison.OrdinalIgnoreCase))
                return 1;
        }
        return count;
    }

    public static async Task<(TestResult Result, bool Stopped)> RunAsync(TestItemDefinition item,
        Func<CancellationToken, Task<(TestResult Result, bool Stopped)>> once, Action<string> log, CancellationToken ct)
    {
        var attempts = Attempts(item);
        var delayMs = Math.Max(0, item.Params.GetInt("retry_delay_ms", 0));
        var outcome = await once(ct).ConfigureAwait(false);
        var totalMs = outcome.Result.DurationMs;
        var attempt = 1;
        var history = new List<StepAttempt>();
        while (attempt < attempts && outcome.Stopped && outcome.Result.Status == TestStatus.Fail && !ct.IsCancellationRequested)
        {
            log($"{item.Name}: attempt {attempt}/{attempts} failed ({outcome.Result.Message}), retesting");
            history.Add(Snapshot(attempt, attempts, outcome.Result));
            if (delayMs > 0)
            {
                try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                totalMs += delayMs;
            }
            attempt++;
            outcome = await once(ct).ConfigureAwait(false);
            totalMs += outcome.Result.DurationMs;
        }
        if (attempt > 1)
        {
            // 测试数据里的重测记录（Retest.csv）从这里取，必须在改写耗时和消息之前留下最后一次的原始值
            history.Add(Snapshot(attempt, attempts, outcome.Result));
            outcome.Result.Attempts = history;
            outcome.Result.DurationMs = totalMs;
            outcome.Result.Message = $"[Attempt {attempt}/{attempts}] {outcome.Result.Message}".TrimEnd();
        }
        return outcome;
    }

    private static StepAttempt Snapshot(int attempt, int attempts, TestResult result) =>
        new(attempt, attempts, result.StartTime, result.DurationMs, result.Status, result.Message);
}
