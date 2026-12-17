using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>LVDS 比对启动失败时至少自动重试一次，重试前先停掉该通道。</summary>
public sealed class LvdsStartRetryTests
{
    private static Func<int> Sequence(params int[] codes)
    {
        var i = 0;
        return () => codes[Math.Min(i++, codes.Length - 1)];
    }

    [Fact]
    public async Task Transient_failure_is_retried_once_even_when_script_allows_one_attempt()
    {
        var stops = 0;
        var (rc, attempts, firstRc) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            Sequence(-37, 0), () => stops++, scriptRetryCount: 1, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.Equal(0, rc);
        Assert.Equal(2, attempts);
        Assert.Equal(-37, firstRc);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task Success_on_first_attempt_does_not_stop_or_wait()
    {
        var stops = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (rc, attempts, _) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            Sequence(0), () => stops++, scriptRetryCount: 1, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.Equal((0, 1), (rc, attempts));
        Assert.Equal(0, stops);
        Assert.True(sw.ElapsedMilliseconds < ScriptLabViewExecutor.LvdsStartRetryDelayMs);
    }

    [Fact]
    public async Task Persistent_failure_reports_last_and_first_codes()
    {
        var calls = 0;
        var (rc, attempts, firstRc) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            () => ++calls == 1 ? -37 : -5, () => { }, scriptRetryCount: 1, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.Equal(ScriptLabViewExecutor.LvdsStartMinAttempts, calls);
        Assert.Equal((-5, ScriptLabViewExecutor.LvdsStartMinAttempts, -37), (rc, attempts, firstRc));
    }

    [Fact]
    public async Task Script_retry_count_above_minimum_is_honoured()
    {
        var stops = 0;
        var (rc, attempts, _) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            Sequence(-37, -37, 0), () => stops++, scriptRetryCount: 3, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.Equal((0, 3), (rc, attempts));
        Assert.Equal(2, stops);
    }

    [Fact]
    public async Task Failing_stop_does_not_prevent_the_retry()
    {
        var (rc, attempts, _) = await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            Sequence(-37, 0), () => throw new IOException("stop failed"), scriptRetryCount: 1, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.Equal((0, 2), (rc, attempts));
    }

    [Fact]
    public async Task Retry_waits_at_least_the_minimum_delay()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ScriptLabViewExecutor.StartLvdsCompareWithRetryAsync(
            Sequence(-37, 0), () => { }, scriptRetryCount: 1, scriptRetryDelayMs: 0, CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= ScriptLabViewExecutor.LvdsStartRetryDelayMs - 20);
    }
}
