using System.Text.Json;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Engine;

/// <summary>记录尚未确认完成的硬件断电/继电器复位要求。</summary>
public sealed record PendingHardwareShutdown(
    bool PowerOff,
    bool RelaysOff,
    string Reason,
    IReadOnlyList<string>? CommandRelayLines = null,
    HardwareShutdownTargets? Targets = null);

/// <summary>关断失败时保留原设备和接线。重试不能使用后来加载的工程或仿真台架。</summary>
public sealed record HardwareShutdownTargets(
    string Project,
    IReadOnlyList<SupplyShutdownTarget> Supplies,
    IReadOnlyDictionary<int, DmcManualConfig> RelayBoards,
    PowerBenchConfig? CommandBoard)
{
    public async Task<bool> RetryAsync(PendingHardwareShutdown pending, Action<string, string> log)
    {
        var success = true;
        if (pending.PowerOff)
        {
            foreach (var supply in Supplies)
            {
                try
                {
                    var session = ScpiSessions.CreateResolved(supply.Address);
                    using var bench = new ScpiBench(new InstrumentConfig
                    {
                        PowerSupplyOffCommand = supply.OffCommand,
                        PowerSupplyCompletionQuery = supply.CompletionQuery,
                        PowerSupplyErrorQuery = supply.ErrorQuery
                    }, session, session);
                    success &= await InstrumentCommands.SwitchOffAsync([bench], log);
                }
                catch (Exception e)
                {
                    log("ERROR", $"Power-off retry failed on {supply.Address}: {e.Message}");
                    success = false;
                }
            }
        }
        if (pending.RelaysOff)
        {
            success &= await InstrumentCommands.ResetRelaysAsync(RelayBoards.Select(entry =>
                ($"Module {entry.Key + 1}", (Action)(() => entry.Value.OperateRelays("RESET", false, CancellationToken.None)))), log);
            if (pending.CommandRelayLines is { Count: > 0 } lines)
            {
                if (CommandBoard is null || string.IsNullOrWhiteSpace(CommandBoard.RelayAddress)) return false;
                using var board = new CommandRelayBoard(CommandBoard, useResolvedAddress: true);
                foreach (var line in lines)
                {
                    try { await board.SetAsync(line, false); }
                    catch (Exception e)
                    {
                        log("ERROR", $"Relay shutdown retry failed on {line}: {e.Message}");
                        success = false;
                    }
                }
            }
        }
        return success && (pending.PowerOff && Supplies.Count > 0 ||
            pending.RelaysOff && (RelayBoards.Count > 0 || pending.CommandRelayLines is { Count: > 0 }));
    }
}

/// <summary>
/// 跟踪测试结束后的硬件关断状态，确保电源或继电器关断失败时阻断应用正常退出，
/// 并在用户选择重试退出时重新执行硬件关断确认。
/// </summary>
public sealed class SafeShutdownTracker
{
    private readonly object _sync = new();
    private PendingHardwareShutdown? _pending;
    private long _attemptVersion;
    private readonly string? _stateFile;
    private readonly Action<string>? _reportError;

    public SafeShutdownTracker(string? stateFile = null, Action<string>? reportError = null)
    {
        _stateFile = stateFile;
        _reportError = reportError;
        if (stateFile is null || !File.Exists(stateFile)) return;
        try
        {
            _pending = JsonSerializer.Deserialize<PendingHardwareShutdown>(File.ReadAllText(stateFile), ConfigStore.JsonOptions)
                ?? throw new InvalidDataException("Empty hardware shutdown record.");
        }
        catch (Exception error)
        {
            _pending = new(true, true, $"Cannot read pending hardware shutdown record {stateFile}: {error.Message}");
            _reportError?.Invoke(_pending.Reason);
        }
    }

    public PendingHardwareShutdown? Pending
    {
        get { lock (_sync) return _pending; }
    }

    public bool HasPendingFailure => Pending is not null;

    /// <summary>记录一次硬件关断尝试的结果：成功则清除待处理状态，失败则保留以便退出流程阻断并重试。</summary>
    public void RecordAttempt(bool succeeded, bool powerOff, bool relaysOff, string failureReason,
        IReadOnlyList<string>? commandRelayLines = null, HardwareShutdownTargets? targets = null, bool simulated = false)
    {
        if (simulated) return;
        lock (_sync)
        {
            if (succeeded && _pending is not null &&
                (_pending.PowerOff != powerOff || _pending.RelaysOff != relaysOff ||
                 !ReferenceEquals(_pending.Targets, targets) ||
                 !(_pending.CommandRelayLines ?? []).SequenceEqual(commandRelayLines ?? []))) return;
            _attemptVersion++;
            if (succeeded && _pending is null) return;
            if (!succeeded)
                _pending = new PendingHardwareShutdown(powerOff, relaysOff, failureReason, commandRelayLines?.ToArray(), targets);
            try
            {
                if (_stateFile is not null)
                {
                    if (succeeded) File.Delete(_stateFile);
                    else ConfigStore.WriteAllTextAtomic(_stateFile, JsonSerializer.Serialize(_pending, ConfigStore.JsonOptions));
                }
                if (succeeded) _pending = null;
            }
            catch (Exception e)
            {
                _reportError?.Invoke($"Could not update hardware shutdown record: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 在应用退出释放设备前调用：先等待在途测试完成安全中止与断电；
    /// 若存在未确认完成的硬件关断（且本次退出尚未对其发起过重试），立即重试一次；
    /// 若仍未确认关断成功，抛出异常以阻断退出并触发窗口重试提示。
    /// </summary>
    public async Task EnsureHardwareShutdownBeforeExitAsync(
        Task? activeRunCompletion,
        Action requestStop,
        Func<PendingHardwareShutdown, Task<bool>> retryShutdown,
        Action<string>? reportStatus = null)
    {
        long versionBefore;
        lock (_sync) versionBefore = _attemptVersion;

        if (activeRunCompletion is not null)
        {
            reportStatus?.Invoke("Exiting: waiting for test abort and safe power-off...");
            requestStop();
            await activeRunCompletion;
        }

        PendingHardwareShutdown? pending;
        bool attemptedDuringWait;
        lock (_sync)
        {
            pending = _pending;
            attemptedDuringWait = _attemptVersion != versionBefore;
        }

        if (pending is null)
            return;

        if (!attemptedDuringWait)
        {
            reportStatus?.Invoke("Exiting: retrying hardware power-off and relay reset...");
            bool retriedOk;
            try
            {
                retriedOk = await retryShutdown(pending);
            }
            catch (Exception ex)
            {
                reportStatus?.Invoke("Hardware shutdown incomplete");
                throw new InvalidOperationException($"{pending.Reason} Retry error: {ex.Message}", ex);
            }

            lock (_sync)
            {
                if (retriedOk && ReferenceEquals(_pending, pending))
                    RecordAttempt(true, pending.PowerOff, pending.RelaysOff, pending.Reason, pending.CommandRelayLines, pending.Targets);
            }
            if (retriedOk && !HasPendingFailure)
                return;
        }

        var stillPending = Pending;
        if (stillPending is not null)
        {
            reportStatus?.Invoke("Hardware shutdown incomplete");
            throw new InvalidOperationException(stillPending.Reason);
        }
    }
}
