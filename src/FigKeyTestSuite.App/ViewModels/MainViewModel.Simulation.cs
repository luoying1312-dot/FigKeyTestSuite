using System.IO;
using System.Windows;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Reports;

namespace FigKeyTestSuite.App.ViewModels;

/// <summary>
/// 模拟测试模式：不连接任何实机硬件，按已加载脚本用内置仿真器（模拟 ECU / CAN / 电源 / 仪器）执行。
/// <list type="bullet">
/// <item>开关只在本次运行有效，不写入工程文件，软件重启后一定恢复为实机模式。</item>
/// <item>打开和关闭都必须先以管理员身份登录；管理员注销后自动关闭。</item>
/// <item>每次点击“启动”前都弹框确认当前是模拟测试。</item>
/// <item>模拟产生的测试数据、日志和报告写到报告目录下单独的 Simulation 子目录，结果库里标记为仿真数据。</item>
/// </list>
/// </summary>
public partial class MainViewModel
{
    /// <summary>模拟数据统一存放的子目录名称。</summary>
    public const string SimulationOutputFolder = "Simulation";

    private bool _simulationModeEnabled;
    private bool _simulationOffPending;

    /// <summary>配置窗口里的模拟测试开关（管理员打开，本次运行有效）。</summary>
    public bool SimulationModeEnabled => _simulationModeEnabled;

    /// <summary>当前是否按仿真方式执行：命令行 --demo 或配置里的模拟测试开关。</summary>
    public bool IsSimulationActive => AllowCliSimulation || _simulationModeEnabled;

    /// <summary>主界面顶部的“模拟测试”醒目标识。</summary>
    public bool ShowSimulationBadge => IsSimulationActive;

    /// <summary>切换模拟测试开关的拒绝原因；null 表示允许。</summary>
    internal string? SimulationToggleDenialReason()
    {
        if (!AdminSession.IsAuthenticated) return Loc.T("Sim.AdminRequired");
        if (IsRunning || IsShuttingDown || _loading) return Loc.T("Sim.BusyRunning");
        return null;
    }

    /// <summary>打开或关闭模拟测试。调用方必须先确认管理员已登录；这里再校验一次。</summary>
    internal async Task<bool> SetSimulationModeAsync(bool enable)
    {
        if (SimulationToggleDenialReason() is { } reason)
        {
            Info("WARN", "Simulation mode was not changed: " + reason);
            return false;
        }
        if (_simulationModeEnabled == enable) return true;
        _simulationModeEnabled = enable;
        _simulationOffPending = false;
        NotifySimulationChanged();
        try
        {
            await ReloadForSimulationChangeAsync();
        }
        catch (Exception error)
        {
            _simulationModeEnabled = !enable && AdminSession.IsAuthenticated;
            NotifySimulationChanged();
            LoadBench();
            RunInfoText = Loc.F("Sim.ReloadFailed", error.Message);
            Info("ERROR", RunInfoText);
            return false;
        }
        Info(enable ? "WARN" : "INFO", enable
            ? $"Simulation mode ON by administrator {CurrentUserId}. No hardware is used; results are simulated and stored under the '{SimulationOutputFolder}' folder."
            : $"Simulation mode OFF by administrator {CurrentUserId}. Tests run on real hardware.");
        return true;
    }

    /// <summary>
    /// 切换模拟测试后重新读取台架和脚本：模拟时补齐仿真路由，原来缺台架资料的诊断步骤也能执行；
    /// 关闭后按真实台架重新读取，缺资料的步骤恢复为不可执行。工程“已修改”标记保持切换前的状态。
    /// </summary>
    private async Task ReloadForSimulationChangeAsync()
    {
        // 同一份序列重新解析台架路由，保留尚未保存的选择（含全不选）和参数。
        if (_script is { } script && SelectedProfile is { } profile)
        {
            var refreshed = TryLoadScript(script.Path) ?? throw new InvalidDataException(LastScriptError);
            if (refreshed.ProductId != script.ProductId || refreshed.TestKind != script.TestKind)
                throw new InvalidDataException("The script product or test kind changed. Reload the script first.");
            var selected = CheckedItems().Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var timeouts = _nodeById.ToDictionary(entry => entry.Key, entry => entry.Value.Definition!.TimeoutMs);
            var aux = AuxLeaves().ToLookup(node => node.Id, StringComparer.OrdinalIgnoreCase);
            _script = refreshed;
            BuildTree(profile, selected);
            foreach (var item in _items)
                if (timeouts.TryGetValue(item.Id, out var timeout)) item.TimeoutMs = timeout;
            // RefreshCyclePlan 会重建准备表和休眠表，因此要在刷新完成后恢复辅助项。
            RefreshCyclePlan();
            foreach (var node in AuxLeaves())
                if (aux[node.Id].FirstOrDefault() is { } old) node.SetCheckedSilently(old.IsChecked == true);
            _cyclePrepareGroupNode?.RefreshUpwards();
            _cycleSleepGroupNode?.RefreshUpwards();
            RefreshStationSteps();
            ClearRunDisplay();
            OnPropertyChanged(nameof(ScriptInfo));
        }
        else LoadBench();
        await ApplyRuntimeAsync(restart: true);
    }

    /// <summary>管理员注销后自动关闭模拟测试；测试进行中则等测试结束再关闭。</summary>
    private void OnAdminSessionChangedForSimulation()
    {
        if (AdminSession.IsAuthenticated || !_simulationModeEnabled) return;
        if (IsRunning)
        {
            _simulationOffPending = true;
            return;
        }
        _ = ForceSimulationOffAsync("administrator signed out");
    }

    /// <summary>测试结束后执行注销时挂起的关闭。</summary>
    private void ApplyPendingSimulationOff()
    {
        if (!_simulationOffPending || IsRunning) return;
        _simulationOffPending = false;
        _ = ForceSimulationOffAsync("administrator signed out during the test");
    }

    private async Task ForceSimulationOffAsync(string why)
    {
        if (!_simulationModeEnabled) return;
        _simulationModeEnabled = false;
        NotifySimulationChanged();
        Info("INFO", $"Simulation mode OFF automatically: {why}.");
        try
        {
            await ReloadForSimulationChangeAsync();
        }
        catch (Exception e)
        {
            // 注销后不能继续使用仿真路由，保留工程文件中的原始设置供重新加载。
            _script = null;
            LoadBench();
            if (SelectedProfile is { } profile) BuildTree(profile);
            RefreshStationSteps();
            OnPropertyChanged(nameof(HasLoadedScript));
            await ApplyRuntimeAsync(restart: true);
            Info("ERROR", "Could not switch back to hardware mode: " + e.Message);
        }
    }

    private void NotifySimulationChanged()
    {
        DisposeManualRelays();
        Project.UseSimulation = IsSimulationActive;
        OnPropertyChanged(nameof(SimulationModeEnabled));
        OnPropertyChanged(nameof(IsSimulationActive));
        OnPropertyChanged(nameof(ShowSimulationBadge));
        OnPropertyChanged(nameof(UseSimulation));
        OnPropertyChanged(nameof(TestLogDir));
    }

    /// <summary>
    /// 启动前确认：模拟测试必须由操作员明确选“是”才执行。命令行 --demo 自动化不弹框。
    /// </summary>
    internal bool ConfirmSimulationStart()
    {
        if (!_simulationModeEnabled || AllowCliSimulation) return true;
        if (SimulationStartConfirmation is { } custom) return custom();
        var answer = MessageBox.Show(
            Loc.F("Sim.StartConfirmBody", _script is null ? "-" : Path.GetFileName(_script.Path), SimulationLogDir),
            Loc.T("Sim.StartConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            Info("WARN", "Operator confirmed a SIMULATION test start. Results are not real measurements.");
            return true;
        }
        Info("INFO", "Simulation test start cancelled by the operator.");
        RunInfoText = Loc.T("Sim.StartCancelled");
        return false;
    }

    /// <summary>测试替身：替换启动确认弹框（单元测试、截图用）。</summary>
    internal Func<bool>? SimulationStartConfirmation { get; set; }

    /// <summary>模拟数据目录：报告目录下的 Simulation 子目录，和实机数据分开。</summary>
    private string SimulationLogDir =>
        Path.Combine(ReportService.GetDirectoryPath(Project.ReportDirectory), SimulationOutputFolder);
}
