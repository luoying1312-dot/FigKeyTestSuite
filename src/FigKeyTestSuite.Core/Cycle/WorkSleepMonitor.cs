using FigKeyTestSuite.Core.Comm.Instruments;

namespace FigKeyTestSuite.Core.Cycle;

/// <summary>
/// 后台轮询测试/休眠切换信号（如中盛 IO 的 DI1）。连续 <see cref="DebounceReads"/> 次读到相同的新电平才认定切换；
/// 通讯失败时保持当前状态并告警，不因偶发读失败误切换。
/// </summary>
internal sealed class WorkSleepMonitor : IAsyncDisposable
{
    private readonly IWorkSleepSignal _signal;
    private readonly TimeSpan _interval;
    private readonly Action<string, string> _write;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private TaskCompletionSource _changed = NewSignal();
    private bool _work;
    private Task? _loop;

    public WorkSleepMonitor(IWorkSleepSignal signal, TimeSpan interval, int debounceReads, Action<string, string> write)
    {
        _signal = signal;
        _interval = interval > TimeSpan.Zero ? interval : TimeSpan.FromMilliseconds(500);
        DebounceReads = Math.Max(1, debounceReads);
        _write = write;
    }

    public int DebounceReads { get; }

    /// <summary>当前认定的状态：true = 测试，false = 休眠。</summary>
    public bool Work
    {
        get { lock (_gate) return _work; }
    }

    /// <summary>读到第一个有效电平后开始后台轮询。首次读取失败会在 <paramref name="startTimeout"/> 内重试，仍失败则抛出。</summary>
    public async Task StartAsync(TimeSpan startTimeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + startTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var work = await _signal.ReadWorkAsync(ct).ConfigureAwait(false);
                lock (_gate) _work = work;
                _write("INFO", $"Work/sleep signal {_signal.Description}: {Text(work)} at start");
                break;
            }
            catch (IOException e) when (DateTime.UtcNow < deadline)
            {
                _write("WARN", $"Work/sleep signal not readable yet, retrying: {e.Message}");
                await Task.Delay(_interval, ct).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                throw new IOException($"Could not read the work/sleep signal {_signal.Description}: {e.Message}", e);
            }
        }
        _loop = Task.Run(() => PollAsync(_stop.Token));
    }

    /// <summary>等到信号变为 <paramref name="work"/>；已经是该状态时立即返回。</summary>
    public async Task WaitForAsync(bool work, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_work == work) return;
                changed = _changed.Task;
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task PollAsync(CancellationToken stop)
    {
        bool? candidate = null;
        var candidateCount = 0;
        var failures = 0;
        var lastFailureLog = DateTime.MinValue;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, stop).ConfigureAwait(false);
                var read = await _signal.ReadWorkAsync(stop).ConfigureAwait(false);
                if (failures > 0)
                {
                    _write("INFO", $"Work/sleep signal readable again after {failures} failed read(s)");
                    failures = 0;
                }
                if (read == Work)
                {
                    candidate = null;
                    candidateCount = 0;
                    continue;
                }
                candidateCount = candidate == read ? candidateCount + 1 : 1;
                candidate = read;
                if (candidateCount < DebounceReads) continue;

                TaskCompletionSource previous;
                lock (_gate)
                {
                    _work = read;
                    previous = _changed;
                    _changed = NewSignal();
                }
                candidate = null;
                candidateCount = 0;
                _write("INFO", $"Work/sleep signal {_signal.Description} switched to {Text(read)}");
                previous.TrySetResult();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // 读失败不改变状态；首次失败和之后每分钟各告警一次
                failures++;
                if (failures == 1 || DateTime.UtcNow - lastFailureLog >= TimeSpan.FromMinutes(1))
                {
                    lastFailureLog = DateTime.UtcNow;
                    _write("WARN", $"Work/sleep signal read failed ({failures} in a row), keeping {Text(Work)}: {e.Message}");
                }
            }
        }
    }

    public static string Text(bool work) => work ? "TEST" : "SLEEP";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _stop.Dispose();
    }
}
