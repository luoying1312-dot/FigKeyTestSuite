using System.Text.Json;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.App.ViewModels;

public partial class MainViewModel
{
    // 配置窗口直接绑定工程及测试树。保存进入窗口或最近一次“更新应用”时的可恢复状态。
    internal Func<Task> CaptureConfigurationRollback()
    {
        var project = Project.Clone();
        var path = ProjectPath;
        var dirty = IsProjectDirty;
        var selected = CheckedItems().Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var auxiliary = AuxLeaves().Where(node => node.IsChecked == true).Select(node => node.Id).ToHashSet();
        var timeouts = _nodeById.ToDictionary(pair => pair.Key, pair => pair.Value.Definition!.TimeoutMs);
        var profiles = Profiles.ToArray();
        var baseDiags = _baseProfileDiags.ToDictionary(pair => pair.Key, pair => pair.Value.Clone());
        var script = _script;
        var pendingPath = _pendingScriptPath;
        var plan = _cyclePlan;
        var phases = plan?.AllPhases.Select(phase => phase.Enabled).ToArray() ?? [];
        var cycleOptions = (CycleName, CycleToolTip, CyclePrepareSheet, CycleSleepSheet, CycleIntervalText);
        var loops = (LoopCountText, CycleStartText, LoopDurationText, CycleTimeScaleText);
        var tab = SelectedTab;
        var station = SelectedStation?.Index;
        var wasSimulated = IsSimulationActive;
        var originalStations = _runStations;
        var restoreDisplay = CaptureBatchDisplay();

        return async () =>
        {
            // 模拟模式是本次登录的即时开关，取消工程编辑不恢复已经失效的管理员权限。
            project.UseSimulation = IsSimulationActive;
            if (ReferenceEquals(script, _script) && pendingPath == _pendingScriptPath && ReferenceEquals(plan, _cyclePlan) &&
                timeouts.Count == _nodeById.Count && timeouts.All(pair =>
                    _nodeById.TryGetValue(pair.Key, out var node) && node.Definition?.TimeoutMs == pair.Value) &&
                profiles.SequenceEqual(Profiles) && selected.SetEquals(CheckedItems().Select(item => item.Id)) &&
                auxiliary.SetEquals(AuxLeaves().Where(node => node.IsChecked == true).Select(node => node.Id)) &&
                phases.SequenceEqual(_cyclePlan?.AllPhases.Select(phase => phase.Enabled) ?? []) &&
                cycleOptions == (CycleName, CycleToolTip, CyclePrepareSheet, CycleSleepSheet, CycleIntervalText) &&
                JsonSerializer.Serialize(project, ConfigStore.JsonOptions) == JsonSerializer.Serialize(Project, ConfigStore.JsonOptions))
            {
                // 只改计数输入时不重建工位或断开连接。取消勾选再勾回也可能已刷新矩阵。
                (LoopCountText, CycleStartText, LoopDurationText, CycleTimeScaleText) = loops;
                if (wasSimulated == IsSimulationActive && !ReferenceEquals(originalStations, _runStations))
                    restoreDisplay?.Invoke();
                IsProjectDirty = dirty;
                return;
            }

            Profiles.Clear();
            foreach (var profile in profiles) Profiles.Add(profile);
            _baseProfileDiags.Clear();
            foreach (var pair in baseDiags) _baseProfileDiags[pair.Key] = pair.Value;
            ScpiSessions.RegisterNiMaxAliases(project.Uts.NiMaxInstruments);
            await ApplyProjectAsync(project, path, wasSimulated == IsSimulationActive ? script : null);
            _pendingScriptPath = pendingPath;
            _cyclePlan = plan;
            if (plan is not null)
                foreach (var (phase, enabled) in plan.AllPhases.Zip(phases)) phase.Enabled = enabled;
            _cycleRefreshing = true;
            try
            {
                (CycleName, CycleToolTip, CyclePrepareSheet, CycleSleepSheet, CycleIntervalText) = cycleOptions;
                (LoopCountText, CycleStartText, LoopDurationText, CycleTimeScaleText) = loops;
            }
            finally { _cycleRefreshing = false; }
            foreach (var leaf in AllLeaves())
            {
                leaf.SetCheckedSilently(selected.Contains(leaf.Id));
                if (timeouts.TryGetValue(leaf.Id, out var timeout)) leaf.Definition!.TimeoutMs = timeout;
            }
            foreach (var node in Nodes) node.RefreshUpwards();
            RefreshCyclePlan();
            foreach (var leaf in AuxLeaves()) leaf.SetCheckedSilently(auxiliary.Contains(leaf.Id));
            _cyclePrepareGroupNode?.RefreshUpwards();
            _cycleSleepGroupNode?.RefreshUpwards();
            NotifyCycleChanged();
            if (station is int index && index < Stations.Count) SelectedStation = Stations[index];
            SelectedTab = tab;
            if (wasSimulated == IsSimulationActive) restoreDisplay?.Invoke();
            IsProjectDirty = dirty;
            OnPropertyChanged(string.Empty);
        };
    }

    private Action? CaptureBatchDisplay()
    {
        if (IsRunning || (OverallText is "—" or "" && _lastRun is null && Results.Count == 0)) return null;
        var stations = Stations.Select(s => s.CaptureResultDisplay()).ToArray();
        var participants = _runStations.Select(s => s.Index).ToArray();
        var matrix = StationMatrix.ToArray();
        var results = Results.ToArray();
        var traces = SingleTraceRows.ToArray();
        var statuses = AllLeaves().Concat(AuxLeaves()).Select(n => (n.Id, n.Status)).ToArray();
        var lastRuns = _lastBatchRuns.ToList();
        var selection = (_lastRun, SelectedResult, SelectedMatrixCellDetail, _singleTraceRowCounter);
        var counts = (OverallText, PassCount, FailCount, WarnCount, StepWarningCount);
        var progress = (RunInfoText, BatchPercent, BatchPercentText, BatchProgressText, CurrentStepCounterText);
        var times = (TestStartText, EstimatedEndText, StepTotalTimeText, StepRemainingTimeText,
            CurrentStepTotalTimeText, CurrentStepRemainingTimeText, ShowingPowerProgress);
        var readings = (LiveVoltText, LiveCurrText, LiveTempText, LiveMaxTempText, LiveChamberTempText,
            LiveHumidityText, LiveCoolingTempText, LiveCoolingFlowText);
        return () =>
        {
            if (Stations.Count != stations.Length) return;
            for (var i = 0; i < stations.Length; i++) stations[i](Stations[i]);
            _runStations = participants.Select(i => Stations[i]).ToList();
            StationMatrix.Clear();
            foreach (var row in matrix) StationMatrix.Add(row);
            SingleTraceRows.Clear();
            foreach (var row in traces) SingleTraceRows.Add(row);
            if (IsDv) ShowStation(SelectedStation);
            else
            {
                Results.Clear();
                foreach (var row in results) Results.Add(row);
                foreach (var (id, status) in statuses)
                    if (FindSidebarLeafNode(id) is { } leaf) leaf.Status = status;
                foreach (var node in SidebarNodes) node.RefreshGroupStatus();
            }
            _lastBatchRuns = lastRuns;
            (_lastRun, SelectedResult, SelectedMatrixCellDetail, _singleTraceRowCounter) = selection;
            (RunInfoText, BatchPercent, BatchPercentText, BatchProgressText, CurrentStepCounterText) = progress;
            (TestStartText, EstimatedEndText, StepTotalTimeText, StepRemainingTimeText,
                CurrentStepTotalTimeText, CurrentStepRemainingTimeText, ShowingPowerProgress) = times;
            UpdateStationAggregate();
            (OverallText, PassCount, FailCount, WarnCount, StepWarningCount) = counts;
            (LiveVoltText, LiveCurrText, LiveTempText, LiveMaxTempText, LiveChamberTempText,
                LiveHumidityText, LiveCoolingTempText, LiveCoolingFlowText) = readings;
        };
    }
}
