using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Reports;
using FigKeyTestSuite.Core.Scripts;
using Microsoft.Win32;

namespace FigKeyTestSuite.App.ViewModels;

/// <summary>循环计划页里的一个供电阶段。</summary>
public sealed record CyclePhaseRow(int Row, string Cycle, string Step, string Voltage, string Work, string Acc, string Ig1, string Vbat1, string Vbat2, string Vbat3,
    string Vbat4, string Dwell, string Interval, string Wait);

/// <summary>Config.vi Test Script -> Power Step 表格预览与勾选行（Step | Voltage | CAN | Hour | Minute | TEST?）。</summary>
public partial class PowerStepRow : ObservableObject
{
    private readonly Action? _onToggled;
    public PowerCyclePhase Phase { get; }
    public string Step => Phase.Step;
    public string Voltage { get; }
    public string Can { get; }
    public string Hour { get; }
    public string Minute { get; }
    [ObservableProperty] private bool _isChecked;

    public PowerStepRow(PowerCyclePhase phase, string voltage, string can, string hour, string minute, Action? onToggled = null)
    {
        Phase = phase;
        Voltage = voltage;
        Can = can;
        Hour = hour;
        Minute = minute;
        _isChecked = phase.Enabled;
        _onToggled = onToggled;
    }

    partial void OnIsCheckedChanged(bool value)
    {
        if (Phase.Enabled == value) return;
        Phase.Enabled = value;
        _onToggled?.Invoke();
    }
}

/// <summary>循环计划页里的一步：用途、来源、能否执行以及缺什么资料。</summary>
public sealed record CycleStepRow(string Stage, string Sheet, int Row, string Function, string Type, string Command, string Min, string Max, string Unit,
    string Status, string Need, string Reason);

/// <summary>
/// 循环测试：加载循环脚本（如 5P-8397.xlsx），按阶段设置电压和供电线路，在驻留期间执行序列；
/// 日志按 FigKey TestLog 的格式存放。原有台架工作簿里没有启用的表（Initial、Sleep）在这里显式指定用途，
/// 启动前在“循环计划”页列出实际要执行的准备、工作和休眠步骤，以及缺资料不执行的步骤。
/// </summary>
public partial class MainViewModel
{
    public const int CycleTabIndex = 11;
    private const string NoSheet = "(None)";
    /// <summary>循环 / IO 模式下界面结果表最多保留的行数（「高级参数」可改，默认 2000）。</summary>
    private int MaxCycleResultRows => (Project.Uts?.Tuning ?? new RuntimeTuning()).MaxCycleResultRows;
    /// <summary>当前循环按阶段计次（IO 切换模式）：界面序号每个阶段从 1 开始，休眠静态电流逐次往后追加不清屏。</summary>
    private bool _cycleCountsPerPhase;

    private PowerCyclePlan? _cyclePlan;
    private BenchConfig _bench = BenchConfig.CreateTemplate();
    private string _benchLoadError = "";
    private CyclePhaseState? _cycleState;
    private DispatcherTimer? _cycleTimer;
    private bool _cycleRefreshing;

    private sealed class StationCycleUiState
    {
        public CycleStage? Stage;
        public int SleepPass;
        public int WorkPass;
        public int SequenceNo;
        public int StepIndex;
        public int StepTotal;
        public string ActiveItemId = "";
        public string ActiveGroupTitle = "";
        public bool ActiveItemRunning;
        public bool IsSleepingPhase;
        public string Badge = "";
        public string StepCounterText = "0 / 0";
        public Dictionary<string, TestStatus> AuxItemStatus { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, TestNodeViewModel> _auxNodeById = new(StringComparer.OrdinalIgnoreCase);
    private TestNodeViewModel? _cyclePrepareGroupNode;
    private TestNodeViewModel? _cycleSleepGroupNode;
    private readonly Dictionary<CycleStage, int> _cycleStageTotals = new();
    private readonly Dictionary<CycleStage, string> _cycleFirstItemIds = new();
    private readonly Dictionary<int, StationCycleUiState> _stationCycleUi = new();
    private string _lastActivatedSidebarTitle = "";
    private int _lastDisplayedRound;

    public ObservableCollection<CyclePhaseRow> CyclePhases { get; } = new();
    public ObservableCollection<PowerStepRow> PowerSteps { get; } = new();
    public ObservableCollection<CycleStepRow> CycleSteps { get; } = new();
    public ObservableCollection<string> CycleSheetOptions { get; } = new();

    [ObservableProperty] private string _cycleName = Loc.T("Cycle.NotLoaded");
    [ObservableProperty] private string _cycleToolTip = Loc.T("Cycle.LoadTip");
    [ObservableProperty] private string _cyclePrepareSheet = NoSheet;
    [ObservableProperty] private string _cycleSleepSheet = NoSheet;
    [ObservableProperty] private string _cycleIntervalText = "60";
    [ObservableProperty] private string _cycleTimeScaleText = "1";
    [ObservableProperty] private string _cycleStartText = "1";
    [ObservableProperty] private string _cycleRoundText = "—";
    [ObservableProperty] private string _cyclePhaseText = "—";
    [ObservableProperty] private string _cycleVoltageText = "—";
    [ObservableProperty] private string _cycleWorkText = "—";
    [ObservableProperty] private string _cycleLinesText = "—";
    [ObservableProperty] private string _cycleRemainingText = "—";
    [ObservableProperty] private string _cycleItemText = "—";
    [ObservableProperty] private string _cycleSummaryText = "";
    [ObservableProperty] private string _cycleBenchText = "";
    [ObservableProperty] private string _cycleLogDirText = "";

    private volatile bool _isCycleRunning;

    public string LastCycleError { get; private set; } = "";
    internal TimeSpan? CliCycleDurationLimit { get; set; }
    internal CycleSummary? LastCycleSummary { get; private set; }
    public bool HasCycle => _cyclePlan is not null;
    public bool IsCycleRunning => _isCycleRunning;
    public bool IsOriginalScript => _script?.IsOriginalWorkbook == true;
    public bool ShowCycleTab => HasCycle || IsOriginalScript || _script?.IsFigKeySequence == true;
    internal BenchConfig CurrentBench => _bench;
    public string BenchPath => Path.Combine(_profilesDir, BenchConfig.FileName);
    public string ProfilesDir => _profilesDir;

    /// <summary>导入台架包后重新读取台架配置；返回读取错误，没有错误时为空。</summary>
    internal string ReloadBenchConfig()
    {
        LoadBench();
        return _benchLoadError;
    }
    /// <summary>测试数据根目录；模拟测试时改为其中的 Simulation 子目录，和实机数据分开。</summary>
    public string TestLogDir => IsSimulationActive ? SimulationLogDir : ReportService.GetDirectoryPath(Project.ReportDirectory);

    public static string SystemVersion => "FigKeyTestSuite_" + SoftwareVersionBadge;

    // ============================ 台架配置 ============================

    /// <summary>读取台架配置（不存在时先写出模板，不覆盖任何现存文件）。读不了时退回全部未确认的模板并记录错误原因。</summary>
    private BenchConfig LoadBench()
    {
        try
        {
            _bench = BenchConfig.LoadOrCreate(BenchPath, labViewDefault: true);
            _benchLoadError = "";
        }
        catch (Exception e)
        {
            _benchLoadError = e.Message;
            Info("ERROR", $"Could not read the bench configuration {BenchPath}: {e.Message}. All bench data is treated as missing.");
            _bench = BenchConfig.CreateTemplate();
        }
        Project.Uts.EnsureStationBts();
        _bench.ApplyUtsStationBindings(Project.Uts, Project.Stations);
        // 模拟测试：在内存里补齐仿真用的 UDS / DCAN(U) 路由，让脚本里的诊断步骤也能交给仿真 ECU；不写回 Bench.json
        if (IsSimulationActive) _bench.PrepareForSimulation(Math.Max(6, Project.Stations.Count));
        Hub.Bench = _bench;
        if (_stationManager is not null)
            foreach (var runtime in _stationManager.Stations) runtime.Hub.Bench = _bench;
        var nodes = _bench.UdsNodes.OrderBy(n => n.Key).Select(n => $"UDS{n.Key} {Loc.T(n.Value.IsUsable ? "Cycle.Confirmed" : "Cycle.Unconfirmed")}");
        var prefix = _benchLoadError.Length > 0 ? Loc.F("Cycle.BenchReadFailedPrefix", _benchLoadError) : Loc.T("Cycle.BenchPrefix");
        CycleBenchText = Loc.F(
            "Cycle.BenchSummary",
            prefix,
            string.Join(", ", nodes),
            string.IsNullOrWhiteSpace(_bench.Dbc.Path) ? Loc.T("Cycle.NotProvided") : Path.GetFileName(_bench.Dbc.Path),
            Loc.T(_bench.Power.Confirmed ? "Cycle.Confirmed" : "Cycle.Unconfirmed"),
            EndStateLabel(_bench.Power.NormalEnd),
            EndStateLabel(_bench.Power.AbortEnd));
        return _bench;
    }

    private static string EndStateLabel(OutputEndState state) =>
        Loc.F(
            "Cycle.EndStateFormat",
            Loc.T(state.PowerOff ? "Cycle.EndPowerOff" : "Cycle.EndKeepPower"),
            Loc.T(state.RelaysOff ? "Cycle.EndRelaysOff" : "Cycle.EndKeepRelays"));

    [RelayCommand]
    private void OpenBenchConfig()
    {
        try
        {
            LoadBench();
            Process.Start(new ProcessStartInfo(BenchPath) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            Info("ERROR", $"Could not open the bench configuration {BenchPath}: {e.Message}");
        }
    }

    [RelayCommand]
    private void OpenTestLogDir() => OpenDirectoryInExplorer(TestLogDir, "TestLog folder");

    // ============================ 循环脚本 ============================

    public bool LoadCycleScript(string path) => LoadCycleScript(path, switchToCycleTab: true);

    public bool LoadCycleScript(string path, bool switchToCycleTab)
    {
        if (IsRunning)
        {
            LastCycleError = "Test is running; stop the test before changing the power script.";
            return false;
        }
        LastCycleError = "";
        var nextPath = path?.Trim() ?? "";
        var changed = !string.Equals(Project.CycleScriptPath, nextPath, StringComparison.OrdinalIgnoreCase);
        var refreshingLoadedSame = !changed && _cyclePlan is not null &&
                                   string.Equals(_cyclePlan.Path, nextPath, StringComparison.OrdinalIgnoreCase);
        if (refreshingLoadedSame)
            CaptureCycleSettings();
        if (!string.IsNullOrWhiteSpace(nextPath) && changed)
        {
            Project.CycleScriptPath = nextPath;
            Project.CycleRoundsOverride = null;
            Project.Uts.StartCycle = 1;
            CycleStartText = "1";
            MarkProjectDirty();
        }
        try
        {
            var plan = PowerCycleLoader.Load(nextPath);
            foreach (var w in plan.Warnings) Info("WARN", $"Cycle script {plan.Name}: {w}");
            _cyclePlan = plan;
            Project.CycleScriptPath = nextPath;
            var phases = plan.PhasesPerRound();
            CycleName = plan.Name;
            CycleToolTip = Loc.F("Cycle.LoadedTip", plan.Path, phases.Count, FormatElapsed(plan.RoundDwell), plan.TableRounds);
            // 表内的轮数填进界面，操作员可以修改；同一表刷新或工程恢复时保留有效覆盖，非法起始值不静默钳位
            var effectiveRounds = Project.CycleRoundsOverride is int savedRounds && savedRounds >= 1
                ? savedRounds
                : plan.TableRounds;
            LoopCountText = effectiveRounds.ToString(CultureInfo.InvariantCulture);
            CycleStartText = Project.Uts.StartCycle.ToString(CultureInfo.InvariantCulture);
            Info("INFO", $"Loaded cycle script {plan.Name}: {phases.Count} phases per round, dwell {plan.RoundDwell.TotalMinutes:0.###} min per round, table rounds {plan.TableRounds} ({nextPath})");
            RefreshCyclePlan();
            NotifyCycleChanged();
            // 循环计划页已从界面移除，加载循环脚本后不再跳转过去
            return true;
        }
        catch (ScriptFormatException e)
        {
            _cyclePlan = null;
            CycleName = Loc.T("Cycle.NotLoaded");
            CycleToolTip = string.IsNullOrWhiteSpace(nextPath) ? Loc.T("Cycle.LoadTip") : Loc.F("Cycle.LoadFailedTip", nextPath);
            LastCycleError = e.Message;
            foreach (var line in e.Message.Split('\n')) Info("ERROR", line);
            RefreshCyclePlan();
            NotifyCycleChanged();
        }
        catch (Exception e)
        {
            _cyclePlan = null;
            CycleName = Loc.T("Cycle.NotLoaded");
            CycleToolTip = string.IsNullOrWhiteSpace(nextPath) ? Loc.T("Cycle.LoadTip") : Loc.F("Cycle.LoadFailedTip", nextPath);
            LastCycleError = $"Failed to read power script: {e.Message}";
            Info("ERROR", $"Could not load cycle script {nextPath}: {e.Message}");
            RefreshCyclePlan();
            NotifyCycleChanged();
        }
        if (switchToCycleTab) SelectedTab = 0;
        return false;
    }

    /// <summary>在保存工程或刷新同一个已加载电源表前，同步界面上的有效循环轮数与起始轮次（无电源脚本时同样保留）。</summary>
    private void CaptureCycleSettings()
    {
        if (int.TryParse(LoopCountText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) && rounds >= 1)
            Project.CycleRoundsOverride = rounds;
        if (int.TryParse(CycleStartText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) && start >= 1)
            Project.Uts.StartCycle = start;
    }

    [RelayCommand]
    private void LoadCycleScript()
    {
        if (IsRunning) return;
        var current = _cyclePlan?.Path;
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Cycle.Dlg.Title"),
            Filter = Loc.T("Cycle.Dlg.Filter"),
            InitialDirectory = current is not null && Directory.Exists(Path.GetDirectoryName(current)) ? Path.GetDirectoryName(current) : TestPowerDir,
        };
        if (dialog.ShowDialog() == true) LoadCycleScript(dialog.FileName);
    }

    [RelayCommand]
    private void UnloadCycleScript()
    {
        if (IsRunning || (_cyclePlan is null && string.IsNullOrEmpty(Project.CycleScriptPath))) return;
        _cyclePlan = null;
        Project.CycleScriptPath = "";
        if (!int.TryParse(LoopCountText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) || rounds < 1)
        {
            rounds = 1;
            LoopCountText = "1";
        }
        Project.CycleRoundsOverride = rounds;
        if (!int.TryParse(CycleStartText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) || start < 1 || start > rounds)
        {
            Project.Uts.StartCycle = 1;
            CycleStartText = "1";
        }
        else
        {
            Project.Uts.StartCycle = start;
        }
        MarkProjectDirty();
        CycleName = Loc.T("Cycle.NotLoaded");
        CycleToolTip = Loc.T("Cycle.LoadTip");
        Info("INFO", "Cycle script unloaded. Start runs the sequence by configured test count without power cycling.");
        RefreshCyclePlan();
        NotifyCycleChanged();
    }

    /// <summary>仅暂存电源自动脚本路径，不立即解析表格；待点击 🔄 刷新后再加载显示 Power Step。</summary>
    public void SetPendingCycleScriptPath(string path)
    {
        if (IsRunning) return;
        var next = path ?? "";
        if (!string.Equals(Project.CycleScriptPath, next, StringComparison.OrdinalIgnoreCase))
        {
            Project.CycleRoundsOverride = null;
            Project.Uts.StartCycle = 1;
            CycleStartText = "1";
        }
        _cyclePlan = null;
        Project.CycleScriptPath = next;
        MarkProjectDirty();
        CycleName = Loc.T("Cycle.NotLoaded");
        CycleToolTip = string.IsNullOrWhiteSpace(next)
            ? Loc.T("Cycle.LoadTip")
            : Loc.F("Cycle.PendingTip", next);
        RefreshCyclePlan();
        NotifyCycleChanged();
    }

    private void NotifyCycleChanged()
    {
        OnPropertyChanged(nameof(HasCycle));
        OnPropertyChanged(nameof(IsOriginalScript));
        OnPropertyChanged(nameof(ShowCycleTab));
        if (IsDv && !IsRunning) RefreshStationSteps();
    }

    /// <summary>脚本或工程变化后：重新读台架配置，更新可选的准备 / 休眠表；默认不自动解析电源脚本，仅在刷新时加载。</summary>
    private void OnScriptChangedForCycle(bool restoreProject)
    {
        _cycleRefreshing = true;
        try
        {
            CycleSheetOptions.Clear();
            CycleSheetOptions.Add(NoSheet);
            if (_script is { IsOriginalWorkbook: true } or { IsFigKeySequence: true })
                foreach (var name in _script.AuxSheets.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)) CycleSheetOptions.Add(name);

            // 准备表和休眠表必须明确指定。原有工作簿里名为 Initial / Sleep 的表作为初始选择，界面上可以改。
            string Pick(string saved, string fallback) =>
                restoreProject && saved.Length > 0 && CycleSheetOptions.Contains(saved) ? saved
                : restoreProject && (saved == NoSheet || saved == "（不执行）") ? NoSheet
                : CycleSheetOptions.FirstOrDefault(o => o.Equals(fallback, StringComparison.OrdinalIgnoreCase)) ?? NoSheet;
            CyclePrepareSheet = Pick(Project.CyclePrepareSheet, "Initial");
            CycleSleepSheet = Pick(Project.CycleSleepSheet, "Sleep");
            if (restoreProject) CycleIntervalText = Project.CycleIntervalSec.ToString("0.###", CultureInfo.InvariantCulture);
        }
        finally { _cycleRefreshing = false; }

        if (restoreProject)
        {
            _cyclePlan = null;
            CycleName = Loc.T("Cycle.NotLoaded");
            CycleToolTip = string.IsNullOrWhiteSpace(Project.CycleScriptPath)
                ? Loc.T("Cycle.LoadTip")
                : Loc.F("Cycle.KeptDefaultTip", Project.CycleScriptPath);
            if (Project.CycleRoundsOverride is int savedRounds && savedRounds >= 1)
                LoopCountText = savedRounds.ToString(CultureInfo.InvariantCulture);
            else
                LoopCountText = "1";
            CycleStartText = Math.Max(1, Project.Uts.StartCycle).ToString(CultureInfo.InvariantCulture);
        }
        RefreshCyclePlan();
        NotifyCycleChanged();
        RebuildSidebarCycleNodes();
    }

    partial void OnCyclePrepareSheetChanged(string value)
    {
        if (_cycleRefreshing) return;
        if (Project.CyclePrepareSheet == value) return;
        Project.CyclePrepareSheet = value;
        MarkProjectDirty();
        RefreshCyclePlan();
        RebuildSidebarCycleNodes();
        if (HasCycle && IsDv && !IsRunning) RefreshStationSteps();
    }

    partial void OnCycleSleepSheetChanged(string value)
    {
        if (_cycleRefreshing) return;
        if (Project.CycleSleepSheet == value) return;
        Project.CycleSleepSheet = value;
        MarkProjectDirty();
        RefreshCyclePlan();
        RebuildSidebarCycleNodes();
        if (HasCycle && IsDv && !IsRunning) RefreshStationSteps();
    }

    private static string SheetName(string option) => option == NoSheet ? "" : option;

    private IEnumerable<TestNodeViewModel> AuxLeaves()
    {
        if (_cyclePrepareGroupNode is not null)
            foreach (var l in _cyclePrepareGroupNode.Leaves()) yield return l;
        if (_cycleSleepGroupNode is not null)
            foreach (var l in _cycleSleepGroupNode.Leaves()) yield return l;
    }

    /// <summary>同步主界面右侧 Function/Tree 侧栏：只显示已勾选的工作分组/测试项，Initial 与 Sleep 除外默认显示。</summary>
    private void RebuildSidebarCycleNodes()
    {
        _auxNodeById.Clear();
        _cyclePrepareGroupNode = null;
        _cycleSleepGroupNode = null;

        var showAux = _script is { IsOriginalWorkbook: true } or { IsFigKeySequence: true };
        if (showAux && SheetName(CyclePrepareSheet) is { Length: > 0 } prepSheet &&
            _script!.AuxSheets.TryGetValue(prepSheet, out var prepItems) &&
            FunctionGroups.All(g => !g.Title.Equals(prepSheet, StringComparison.OrdinalIgnoreCase)))
        {
            _cyclePrepareGroupNode = BuildAuxGroupNode(prepSheet, prepItems);
        }

        if (showAux && _script is { IsFigKeySequence: true } figKey)
        {
            var sleepSteps = figKey.AuxSheets.GetValueOrDefault("SleepSetup", [])
                .Concat(figKey.AuxSheets.GetValueOrDefault("Sleep", [])).ToArray();
            if (sleepSteps.Length > 0)
                _cycleSleepGroupNode = BuildAuxGroupNode("Sleep", sleepSteps);
        }
        else if (showAux && SheetName(CycleSleepSheet) is { Length: > 0 } sleepSheet &&
            _script!.AuxSheets.TryGetValue(sleepSheet, out var sleepItems) &&
            FunctionGroups.All(g => !g.Title.Equals(sleepSheet, StringComparison.OrdinalIgnoreCase)))
        {
            _cycleSleepGroupNode = BuildAuxGroupNode(sleepSheet, sleepItems);
        }

        RefreshSidebarSelectionVisibility();
    }

    /// <summary>按当前勾选状态刷新主界面右侧栏显示（保留已有的 Initial / Sleep 辅助节点状态）。</summary>
    private void RefreshSidebarSelectionVisibility()
    {
        SidebarFunctionGroups.Clear();
        SidebarNodes.Clear();

        if (_cyclePrepareGroupNode is not null)
        {
            SidebarFunctionGroups.Add(_cyclePrepareGroupNode);
            SidebarNodes.Add(_cyclePrepareGroupNode);
        }

        foreach (var root in Nodes)
        {
            if (root.IsVisibleInSidebar)
                SidebarNodes.Add(root);
        }
        foreach (var grp in FunctionGroups)
        {
            if (grp.IsVisibleInSidebar)
                SidebarFunctionGroups.Add(grp);
        }

        if (_cycleSleepGroupNode is not null)
        {
            SidebarFunctionGroups.Add(_cycleSleepGroupNode);
            SidebarNodes.Add(_cycleSleepGroupNode);
        }
    }

    private TestNodeViewModel BuildAuxGroupNode(string sheetName, IReadOnlyList<TestItemDefinition> items)
    {
        var grp = new TestNodeViewModel(NodeKind.Group, sheetName) { IsCycleAux = true };
        foreach (var item in items)
        {
            var leaf = new TestNodeViewModel(NodeKind.Item, item.Name, grp, item) { IsCycleAux = true };
            leaf.SetCheckedSilently(!ExcelScriptLoader.IsUnavailable(item));
            grp.Children.Add(leaf);
            _auxNodeById[item.Id] = leaf;
        }
        grp.RefreshUpwards();
        grp.RefreshGroupStatus();
        return grp;
    }

    /// <summary>当前设置下各阶段要执行的步骤。工作步骤取测试树的全部步骤，勾选状态决定是否执行。</summary>
    private CycleSequences BuildCycleSequences(TestScript script)
    {
        var leaves = AllLeaves().ToList();
        var chosen = leaves.Where(l => l.IsChecked == true).Select(l => l.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prepare = script.IsOriginalWorkbook ? SheetName(CyclePrepareSheet) : "";
        var sleep = script.IsOriginalWorkbook ? SheetName(CycleSleepSheet) : "";
        return CycleSequences.Build(script, leaves.Select(l => l.Definition!), prepare, sleep, Project.CycleSleepRepeatRow, item => chosen.Contains(item.Id));
    }

    private static List<TestItemDefinition> CycleOverviewSteps(CycleSequences sequences) =>
        sequences.Steps.Where(step => step.Executable).Select(step => step.Item).ToList();

    private void RefreshEnabledCyclePhases()
    {
        if (_cyclePlan is null) return;
        SyncCyclePhasesFromPlan(_cyclePlan);
        var active = _cyclePlan.PhasesPerRound().Count;
        CycleToolTip = Loc.F("Cycle.SelectedPhasesTip", _cyclePlan.Path, active, _cyclePlan.AllPhases.Count(), FormatElapsed(_cyclePlan.RoundDwell), _cyclePlan.TableRounds);
    }

    private void SyncCyclePhasesFromPlan(PowerCyclePlan plan)
    {
        CyclePhases.Clear();
        foreach (var p in plan.PhasesPerRound())
        {
            string Line(string name) => p.Lines.TryGetValue(name, out var on) && on ? "ON" : "OFF";
            CyclePhases.Add(new CyclePhaseRow(p.Row, p.Cycle, p.Step, p.Voltage.ToString("0.###", CultureInfo.InvariantCulture), p.WorkText,
                Line("ACC"), Line("IG1"), Line("VBAT1"), Line("VBAT2"), Line("VBAT3"), Line("VBAT4"),
                FormatDwell(p.Dwell), p.IntervalSec?.ToString("0.###", CultureInfo.InvariantCulture) ?? Loc.T("Cycle.DefaultInterval"),
                p.WaitSec > 0 ? p.WaitSec.ToString("0.###", CultureInfo.InvariantCulture) : ""));
        }
    }

    private static string StageLabel(CycleStage stage) => stage switch
    {
        CycleStage.Prepare => Loc.T("Cycle.Stage.Prepare"),
        CycleStage.Work => Loc.T("Cycle.Stage.Work"),
        CycleStage.SleepEnter => Loc.T("Cycle.Stage.SleepEnter"),
        _ => Loc.T("Cycle.Stage.SleepRepeat"),
    };

    private static string NeedLabel(string need) => need switch
    {
        StepNeed.UdsNode => Loc.T("Cycle.Need.UdsNode"),
        StepNeed.Dbc => Loc.T("Cycle.Need.Dbc"),
        StepNeed.Device => Loc.T("Cycle.Need.Device"),
        StepNeed.Workbook => Loc.T("Cycle.Need.Workbook"),
        StepNeed.TypeSemantics => Loc.T("Cycle.Need.TypeSemantics"),
        StepNeed.Unknown => Loc.T("Cycle.Need.Unknown"),
        _ => "",
    };

    /// <summary>刷新“循环计划”页：阶段表、实际要执行的准备 / 工作 / 休眠步骤、缺资料的步骤及原因。</summary>
    [RelayCommand]
    private void RefreshCyclePlan()
    {
        LoadBench();
        CyclePhases.Clear();
        PowerSteps.Clear();
        if (_cyclePlan is { } plan)
        {
            foreach (var p in plan.AllPhases)
            {
                var totalHours = (int)p.Dwell.TotalHours;
                var remMinutes = p.Dwell.TotalMinutes - totalHours * 60.0;
                PowerSteps.Add(new PowerStepRow(
                    p,
                    p.Voltage.ToString("0.###", CultureInfo.InvariantCulture),
                    p.Work ? "ON" : "OFF",
                    totalHours.ToString(CultureInfo.InvariantCulture),
                    remMinutes.ToString("0.##", CultureInfo.InvariantCulture),
                    RefreshEnabledCyclePhases));
            }
            SyncCyclePhasesFromPlan(plan);
        }
        RebuildSidebarCycleNodes();

        CycleSteps.Clear();
        if (_script is not { } script || !IsDv)
        {
            CycleSummaryText = HasCycle ? Loc.T("Cycle.Summary.RequiresDv") : "";
            return;
        }
        CycleSequences sequences;
        try { sequences = BuildCycleSequences(script); }
        catch (ScriptFormatException e)
        {
            CycleSummaryText = Loc.F("Cycle.Summary.ConfigError", e.Message);
            Info("ERROR", e.Message);
            return;
        }
        foreach (var s in sequences.Steps)
        {
            var p = s.Item.Params;
            var fromWorkbook = p.GetString("src_sheet").Length > 0;
            CycleSteps.Add(new CycleStepRow(StageLabel(s.Stage),
                fromWorkbook ? p.GetString("src_sheet") : s.Item.Group, p.GetInt("src_row", 0),
                p.GetString("src_function"), fromWorkbook ? p.GetString("src_type") : s.Item.Executor, fromWorkbook ? p.GetString("src_command") : s.Item.Name,
                p.GetString("src_min"), p.GetString("src_max"), p.GetString("src_unit"),
                s.Executable ? "Run" : s.Available ? "Unchecked" : "Missing Info", s.Available ? "" : NeedLabel(p.GetString("need")), s.Available ? "" : p.GetString("reason")));
        }
        int Run(CycleStage stage) => sequences.Steps.Count(s => s.Stage == stage && s.Executable);
        var missing = sequences.NotExecuted.Count;
        var work = sequences.Steps.Count(s => s.Stage == CycleStage.Work);
        CycleSummaryText = Loc.F("Cycle.Summary.PerPass", Run(CycleStage.Prepare), Run(CycleStage.Work), work, Run(CycleStage.SleepEnter), Run(CycleStage.SleepRepeat)) +
                           (missing > 0 ? Loc.F("Cycle.Summary.Missing", missing) : "") +
                           (sequences.SleepRepeatRow > 0 ? Loc.F("Cycle.Summary.SleepRepeatRow", sequences.SleepRepeatRow) : "");
    }

    private static string FormatDwell(TimeSpan dwell) =>
        dwell.TotalHours >= 1 ? Loc.F("Cycle.DwellHrMin", (int)dwell.TotalHours, dwell.Minutes) : Loc.F("Cycle.DwellMin", dwell.TotalMinutes);

    // ============================ 执行 ============================

    private bool CycleInputError(string label, string log)
    {
        RunInfoText = label;
        Info("WARN", log);
        return false;
    }

    /// <param name="allowUnlimited">IO 切换模式下允许 0 轮，表示不限轮数，按 IO 一直切换直到手动停止。</param>
    private bool TryReadCycleInputs(out int rounds, out int startRound, out double interval, out double scale, bool allowUnlimited = false)
    {
        startRound = 1;
        interval = scale = 0;
        if (!int.TryParse(LoopCountText, out rounds) || rounds < (allowUnlimited ? 0 : 1))
            return allowUnlimited
                ? CycleInputError(Loc.T("Script.Start.RoundsInvalid"), "Enter a nonnegative whole number of rounds. Use 0 for unlimited rounds.")
                : CycleInputError(Loc.T("Cycle.Err.RoundsMin"), "Enter a whole number of rounds of at least 1 for the cycle test.");
        if (!int.TryParse(CycleStartText, out startRound) || startRound < 1 || (rounds > 0 && startRound > rounds))
            return CycleInputError(Loc.F("Cycle.Err.StartRange", rounds), $"Enter a start cycle between 1 and {rounds}.");
        const NumberStyles styles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
        if (!double.TryParse(CycleIntervalText, styles, CultureInfo.InvariantCulture, out interval) || !double.IsFinite(interval) || interval < 0)
            return CycleInputError(Loc.T("Cycle.Err.IntervalNonNeg"), "Enter a nonnegative default interval in seconds.");
        if (!double.TryParse(CycleTimeScaleText, styles, CultureInfo.InvariantCulture, out scale) || !double.IsFinite(scale) || scale < 1)
            return CycleInputError(Loc.T("Cycle.Err.ScaleMin"), "Enter a time scale of 1 or greater.");
        if (scale > 1 && !Project.UseSimulation)
            return CycleInputError(Loc.T("Cycle.Err.ScaleHardware"), "Time scale must be set to 1 for hardware runs.");
        return true;
    }

    /// <summary>实机启动前：列出电源与继电器接线映射和结束后的输出状态，由操作员确认。</summary>
    private bool ConfirmHardwareStart(PowerCyclePlan plan, int rounds, IReadOnlyList<StationViewModel> enabled, bool useDmcPower, bool currentSweep)
    {
        var power = _bench.Power;
        string relaySummary;
        if (useDmcPower)
        {
            var stationLines = string.Join("\n", enabled.Select(s =>
            {
                var dmc = _bench.Station(s.Index)!.DmcManual!;
                return $"    {s.Name}: {dmc.Port}/ID{dmc.ModuleId} · KL30=CH{dmc.Kl30Channel}, IGON_CDCU=CH{dmc.IgnitionChannel}";
            }));
            relaySummary = $"Relay Board: DMC-DIO48 (verified per-station mapping)\n{stationLines}";
        }
        else
        {
            var declared = plan.DeclaredLines.Count > 0 ? plan.DeclaredLines : BenchConfig.SupplyLines;
            var lines = string.Join("\n", declared.Select(l =>
                power.Lines.TryGetValue(l, out var cfg)
                    ? $"    {l}: ON \"{cfg.OnCommand}\", OFF \"{cfg.OffCommand}\""
                    : $"    {l}: No command configured"));
            relaySummary = $"Relay Board: {power.RelayAddress}\n{lines}";
        }
        var voltages = string.Join(" → ", plan.PhasesPerRound().Select(p => $"{p.Step} {p.Voltage:0.###}V"));
        var text = FigKeyTestSuite.App.Localization.Loc.F(
            "Main.Cycle.HardwareConfirmBody",
            rounds,
            FormatDwell(plan.RoundDwell),
            Project.Instruments.PowerSupplyAddress,
            voltages,
            relaySummary,
            EndStateLabel(power.NormalEnd),
            EndStateLabel(power.AbortEnd));
        if (currentSweep && SelectedProfile is { Currents.Count: > 0 } profile)
            text += "\n\n" + Loc.F("Cycle.CurrentSweepConfirm",
                string.Join(" → ", profile.Currents.Select(spec => $"{spec.Voltage:0.###} V").Distinct()));
        return MessageBox.Show(
            text,
            FigKeyTestSuite.App.Localization.Loc.T("Main.Cycle.HardwareConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>启用了 IO 测试/休眠切换、实机运行、但没有加载电源脚本：开始时也走循环流程，由 IO 切换测试和休眠。</summary>
    internal bool UsesIoWorkSleepWithoutPowerConfig =>
        !HasCycle && !Project.UseSimulation && Project.Uts is { SleepIoEnabled: true } && _script is not null;

    /// <summary>IO 切换模式下各阶段的步骤：准备表默认 Initial，休眠表默认 Sleep（循环计划页里指定了就用指定的）。</summary>
    private CycleSequences BuildIoWorkSleepSequences(TestScript script)
    {
        var leaves = AllLeaves().ToList();
        var chosen = leaves.Where(l => l.IsChecked == true).Select(l => l.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prepare = IoWorkSleepPlan.ResolveSheet(script, script.IsOriginalWorkbook ? SheetName(CyclePrepareSheet) : "", IoWorkSleepPlan.DefaultPrepareSheet);
        var sleep = IoWorkSleepPlan.ResolveSheet(script, script.IsOriginalWorkbook ? SheetName(CycleSleepSheet) : "", IoWorkSleepPlan.DefaultSleepSheet);
        return CycleSequences.Build(script, leaves.Select(l => l.Definition!), prepare, sleep, Project.CycleSleepRepeatRow, item => chosen.Contains(item.Id));
    }

    private async Task RunCycleAsync(bool ioWorkSleep = false)
    {
        LastCycleSummary = null;
        var profile = SelectedProfile;
        var plan = ioWorkSleep ? IoWorkSleepPlan.Create() : _cyclePlan;
        var script = _script;
        if (profile is null || plan is null || IsRunning || _loading || IsShuttingDown || !CanStartWithCurrentPowerState()) return;
        if (!IsDv || script is null)
        {
            CycleInputError(Loc.T("Cycle.Err.RequiresDv"), "The cycle test needs a DV sequence. Load the original bench workbook first.");
            return;
        }
        if (!TryReadCycleInputs(out var rounds, out var startRound, out var interval, out var scale, allowUnlimited: ioWorkSleep)) return;
        if (!ioWorkSleep && Project.CycleRoundsOverride != rounds)
        {
            Project.CycleRoundsOverride = rounds;
            MarkProjectDirty();
        }
        if (Project.Uts.StartCycle != startRound)
        {
            Project.Uts.StartCycle = startRound;
            MarkProjectDirty();
        }
        if (!Stations.Any(s => s.Enabled))
        {
            Info("WARN", "Enable at least one station in Station Overview.");
            SelectedTab = StationTabIndex;
            return;
        }
        if (!ioWorkSleep) RefreshCyclePlan();
        CycleSequences sequences;
        try { sequences = ioWorkSleep ? BuildIoWorkSleepSequences(script) : BuildCycleSequences(script); }
        catch (ScriptFormatException e)
        {
            Info("ERROR", e.Message);
            LastCycleError = e.Message;
            return;
        }
        if (ioWorkSleep)
        {
            // 没有休眠步骤就无法按 IO 让产品休眠：不开始，说明原因
            if (sequences.Executable(CycleStage.SleepEnter).Count + sequences.Executable(CycleStage.SleepRepeat).Count == 0)
            {
                var msg = Loc.T("Cycle.Err.IoNoSleepSheet");
                Info("WARN", "IO work/sleep switching is enabled but the script has no sleep steps (no 'Sleep' sheet and no sleep sheet chosen on the Cycle Plan page). " +
                             "Load a workbook with a Sleep sheet (e.g. the LOOP script) or turn the IO switching off.");
                RunInfoText = msg;
                LastCycleError = msg;
                return;
            }
            plan = IoWorkSleepPlan.Create(IoWorkSleepPlan.NominalVoltage(sequences.Executable(CycleStage.Prepare)));
        }
        _cycleCountsPerPhase = plan.CountPassesPerPhase;
        if (ioWorkSleep)
        {
            Info("INFO", $"IO work/sleep mode (no power config loaded): prepare sheet '{(sequences.PrepareSheet.Length > 0 ? sequences.PrepareSheet : "(none)")}', " +
                         $"sleep sheet '{sequences.SleepSheet}', rounds {(rounds > 0 ? rounds.ToString(CultureInfo.InvariantCulture) : "unlimited")}");
        }
        var execCount = sequences.Executable(CycleStage.Prepare).Count
            + sequences.Executable(CycleStage.Work).Count
            + sequences.Executable(CycleStage.SleepEnter).Count
            + sequences.Executable(CycleStage.SleepRepeat).Count;
        if (plan.PhasesPerRound().Count == 0)
        {
            var msg = Loc.T("Cycle.Err.NoPowerStep");
            Info("WARN", "No Power Step is checked in the current Power Config; check at least 1 step in Config -> Power Step.");
            RunInfoText = msg;
            LastCycleError = msg;
            return;
        }
        if (execCount == 0)
        {
            var notExecCount = sequences.NotExecuted.Count;
            var msg = notExecCount > 0
                ? Loc.F("Cycle.Err.AllStepsMissing", notExecCount)
                : Loc.T("Cycle.Err.NoExecSteps");
            Info("WARN", notExecCount > 0
                ? $"All {notExecCount} steps in the selected sequence groups are missing bench info and cannot execute; switch to a matching test script or configure UDS/Power/DBC in Config."
                : "No executable test steps checked in current sequence (e.g., TEST? column in TestGroup is empty); check groups in Function or Config, or load DV-DebugTemplate-AutoTest.xlsx.");
            RunInfoText = msg;
            LastCycleError = msg;
            return;
        }
        if (Math.Abs(Project.CycleIntervalSec - interval) > 1e-9)
        {
            Project.CycleIntervalSec = interval;
            MarkProjectDirty();
        }

        var cycleStartAt = DateTime.Now;
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runCancellation = cancellation;
        _runCompletion = completion;
        var ct = cancellation.Token;
        var clock = new Stopwatch();
        CycleSummary? summary = null;
        string? currentLogDirectory = null;
        var logSimulated = IsSimulationActive;
        IRelayBoard? relays = null;
        var cycleOwnsSupply = false;
        var useDmcPower = false;
        IReadOnlyList<string>? cycleCommandRelayLines = null;
        IsRunning = true;
        _isCycleRunning = true;
        IsPaused = false;
        CanPause = false;
        OverallText = "Running";
        RunInfoText = Loc.F("Cycle.Run.Preparing", plan.Name);
        ExportHistoryPdfCommand.NotifyCanExecuteChanged();
        if (SelectedTab != CycleTabIndex && SelectedTab != StationTabIndex && (SelectedTab < 0 || SelectedTab > 5))
            SelectedTab = DefaultTab;
        try
        {
            await _ethPollTask.WaitAsync(ct);
            LoadBench();
            if (!Project.UseSimulation && _benchLoadError.Length > 0)
            {
                Info("ERROR", $"Hardware cycle test blocked: bench configuration {BenchPath} could not be read: {_benchLoadError}");
                RunInfoText = Loc.F("Cycle.Err.BenchCorrupt", _benchLoadError);
                OverallText = "ERROR";
                SelectedTab = 0;
                return;
            }
            await ApplyRuntimeAsync(startingRun: true);
            ct.ThrowIfCancellationRequested();
            var manager = _stationManager ?? throw new InvalidOperationException("Station runtime is not ready");
            var enabled = Stations.Where(s => s.Enabled).ToList();
            useDmcPower = !_bench.Power.Confirmed && _bench.HasVerifiedDmcPower(enabled.Select(s => s.Index));
            cycleCommandRelayLines = !Project.UseSimulation && !useDmcPower && !ioWorkSleep ? plan.DeclaredLines : null;
            // IO 切换模式不由软件切电源和继电器（交给 Initial / Sleep 表），和普通测试一样不需要电源继电器接线图确认
            if (!Project.UseSimulation && !ioWorkSleep)
            {
                var problems = useDmcPower
                    ? (manager.Bench.HasPowerSupply
                        ? new List<string>()
                        : new List<string> { "The programmable power supply is not configured (Project Settings → Instruments)" })
                    : _bench.PowerProblems(manager.Bench.HasPowerSupply, plan.DeclaredLines);
                if (problems.Count > 0)
                {
                    foreach (var problem in problems) Info("ERROR", "Hardware cycle test blocked: " + problem);
                    Info("ERROR", $"Complete and confirm the power and relay wiring map in {BenchPath} before a hardware run.");
                    RunInfoText = Loc.T("Cycle.Err.WiringMissing");
                    OverallText = "ERROR";
                    SelectedTab = 0;
                    return;
                }
                if (!ConfirmHardwareStart(plan, rounds, enabled, useDmcPower,
                    sequences.Steps.Any(s => s.Executable && s.Item.Executor == "instrument.current")))
                {
                    Info("WARN", "Hardware cycle test was not started: the operator did not confirm the wiring map.");
                    RunInfoText = Loc.T("Cycle.Err.WiringUnconfirmed");
                    OverallText = "—";
                    return;
                }
            }

            ApplyStationSteps(CycleOverviewSteps(sequences));
            _runStations = enabled;
            if (SelectedStation is not { Enabled: true }) SelectedStation = enabled[0];
            foreach (var station in enabled)
            {
                station.ResetRunningLed();
                station.OnStarted();
            }
            Results.Clear();
            PassCount = FailCount = WarnCount = StepWarningCount = 0;
            foreach (var leaf in AllLeaves()) leaf.Status = TestStatus.NotRun;
            foreach (var leaf in AuxLeaves()) leaf.Status = TestStatus.NotRun;
            foreach (var n in SidebarNodes) n.RefreshGroupStatus();
            ClearCurrentSelections();

            _cycleStageTotals.Clear();
            _cycleFirstItemIds.Clear();
            _stationCycleUi.Clear();
            _lastActivatedSidebarTitle = "";
            _lastDisplayedRound = 0;
            foreach (var stage in Enum.GetValues<CycleStage>())
            {
                var execList = sequences.Executable(stage);
                _cycleStageTotals[stage] = execList.Count;
                _cycleFirstItemIds[stage] = execList.FirstOrDefault()?.Id ?? "";
            }
            foreach (var s in enabled)
                _stationCycleUi[s.Index] = new StationCycleUiState();

            CaptureSelection();
            var projectSnapshot = Project.Clone();
            projectSnapshot.UseSimulation = IsSimulationActive;
            // 只生成 PDF_Log 下的测试项汇总 PDF，不生成按工位的 Reports 报告
            projectSnapshot.ReportPdf = false;
            projectSnapshot.ReportExcel = false;
            var cycleStations = enabled.Select(s => new CycleStation(s.Index, ResolveStationDut(s.Index), manager.Stations.First(r => r.Index == s.Index).Hub)).ToList();
            relays = Project.UseSimulation
                ? new SimulatedRelayBoard()
                : ioWorkSleep
                    ? null // 结束时的继电器复位由 FinishAutomaticPowerAsync 按台架设置处理，与普通测试一致
                    : useDmcPower
                        ? new DmcCycleRelayBoard(enabled.Select(s => _bench.Station(s.Index)!.DmcManual!).ToList())
                        : new CommandRelayBoard(_bench.Power);
            IPowerSupply? powerSupply = manager.Bench.PowerSupply;
            var runner = new CycleRunner(profile, projectSnapshot, powerSupply, relays, _debugRegistry, Store);
            var configs = projectSnapshot.Stations;
            runner.Log += (e, index) =>
            {
                var name = index < 0 ? "Cycle" : configs[index].Name;
                _fileLogger.Write(e with { Message = $"[{name}] {e.Message}" });
                _uiLogBuffer.Enqueue(e, name);
            };
            runner.LogDirectoryCreated += directory =>
            {
                currentLogDirectory = directory;
                PostRunUiUpdate(() => CycleLogDirText = directory);
            };
            runner.PhaseChanged += state => PostRunUiUpdate(() => ShowCyclePhase(state));
            runner.ItemStarted += (index, item, stage) => PostRunUiUpdate(() => OnCycleItemStarted(Stations[index], item, stage));
            runner.ItemFinished += (index, item, result, stage) => PostRunUiUpdate(() => OnCycleItemFinished(Stations[index], item, result, stage));

            var tableRounds = plan.TableRounds;
            var options = new CycleOptions
            {
                Rounds = rounds,
                StartRound = startRound,
                RoundsSource = ioWorkSleep
                    ? rounds > 0 ? "operator setting (IO work/sleep mode)" : "operator setting 0 = unlimited (IO work/sleep mode)"
                    : rounds == tableRounds ? "cycle table Cycle No." : "operator setting, overrides the cycle table",
                DefaultIntervalSec = interval, TimeScale = scale, LogRoot = TestLogDir,
                DurationLimit = CliCycleDurationLimit,
                SequencePath = script.Path, CyclePath = plan.Path, SystemVersion = VersionBadgeText,
                TestName = ResolveTestName(script.Path, ioWorkSleep
                    ? Path.GetFileNameWithoutExtension(script.Name)
                    : $"{Path.GetFileNameWithoutExtension(script.Name)} + {Path.GetFileNameWithoutExtension(plan.Name)}"),
                Environment = CurrentEnvironmentReading,
                SlotDuts = ResolveSlotDuts(),
                SaveCanLog = true,
                SaveTdms = true,
                LogFormat = string.Equals(Project.Uts?.TestDataLayout, "CcuV17", StringComparison.OrdinalIgnoreCase)
                    ? TestDataFormat.CcuV17 : TestDataFormat.Template,
                NormalEnd = _bench.Power.NormalEnd, AbortEnd = _bench.Power.AbortEnd,
                SettleMs = _bench.Power.SettleMs,
                // 仿真时不动真实串口；禁用时完全不打开 COM 口，按循环表定时切换
                WorkSleepSignal = !Project.UseSimulation && Project.Uts is { SleepIoEnabled: true } io
                    ? new ZhongshengIoModule(io.SleepIoPort, io.SleepIoBaudRate, io.SleepIoSlaveId, io.SleepIoInputAddress, io.SleepIoWorkWhenHigh)
                    : null,
                // 「高级参数」：IO 轮询间隔与防抖次数
                WorkSleepPollInterval = TimeSpan.FromMilliseconds((Project.Uts?.Tuning ?? new RuntimeTuning()).IoPollIntervalMs),
                WorkSleepDebounceReads = (Project.Uts?.Tuning ?? new RuntimeTuning()).IoDebounceReads,
            };
            options.Notes.Add($"Bench configuration: {BenchPath}");
            options.Notes.Add(Project.UseSimulation ? "Mode: simulation" : "Mode: hardware");
            options.Notes.Add(options.WorkSleepSignal is { } workSignal
                ? $"Work/sleep switching: by input {workSignal.Description}; Work=ON phases run while it reads test, Work=OFF phases while it reads sleep"
                : $"Work/sleep switching: by the cycle table dwell times{(Project.Uts?.SleepIoEnabled == true ? " (IO input enabled but not used in simulation)" : "")}");
            if (ioWorkSleep)
                options.Notes.Add($"IO work/sleep mode: no power config loaded. Test phase = prepare sheet '{(sequences.PrepareSheet.Length > 0 ? sequences.PrepareSheet : "(none)")}' then the checked groups, repeated; " +
                                  $"sleep phase = sheet '{sequences.SleepSheet}' entry once, then the quiescent-current part repeated. Supply and relays are switched only by those steps.");
            options.Notes.Add("UDS nodes: " + string.Join("; ", _bench.UdsNodes.OrderBy(n => n.Key).Select(n =>
                n.Value.IsUsable ? $"UDS{n.Key} CAN{n.Value.CanChannel} 0x{n.Value.RequestId:X}/0x{n.Value.ResponseId:X} DL{n.Value.TxDataLength}" : $"UDS{n.Key} not confirmed")));
            options.Notes.Add($"DBC: {(string.IsNullOrWhiteSpace(_bench.Dbc.Path) ? "not provided" : _bench.ResolveDbcPath() + $" on CAN{_bench.Dbc.CanChannel}")}");

            var effectiveRounds = rounds > 0 ? rounds - startRound + 1 : 0;
            var total = TimeSpan.FromTicks((long)(plan.RoundDwell.Ticks * effectiveRounds / scale));
            ResetLiveTelemetry();
            ShowingPowerProgress = true;
            cycleStartAt = DateTime.Now;
            TestStartText = cycleStartAt.ToString("yyyy/MM/dd HH:mm:ss");
            EstimatedEndText = total > TimeSpan.Zero ? (cycleStartAt + total).ToString("yyyy/MM/dd HH:mm:ss") : "—";
            StepTotalTimeText = FormatHourMin(total);
            StepRemainingTimeText = FormatHourMin(total);
            clock.Start();
            _cycleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => UpdateCycleClock(clock, cycleStartAt, total), _ui);
            RunInfoText = Loc.F("Cycle.Run.Started", ioWorkSleep ? Loc.T("Cycle.IoPlanName") : plan.Name,
                rounds > 0 ? rounds.ToString(CultureInfo.InvariantCulture) : Loc.T("Cycle.RoundsUnlimited"),
                scale > 1 ? Loc.F("Cycle.Run.TimeScaleSuffix", scale) : "");
            ct.ThrowIfCancellationRequested();
            cycleOwnsSupply = true;
            summary = await Task.Run(() => runner.RunAsync(plan, sequences, cycleStations, options, ct), CancellationToken.None);
            OverallText = summary.Overall;
            CycleLogDirText = summary.LogDirectory;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            OverallText = "ABORT";
        }
        catch (Exception e)
        {
            Info("ERROR", "Cycle test failed to complete: " + e.Message);
            OverallText = "ERROR";
        }
        finally
        {
            string? pdfLogDir = null;
            try
            {
                try { (relays as IDisposable)?.Dispose(); }
                catch (Exception ex) { Info("WARN", "Relay board dispose failed: " + ex.Message); }
                _cycleTimer?.Stop();
                _cycleTimer = null;
                clock.Stop();
                try { await DrainRunUiUpdatesAsync(); }
                catch { }
                var endState = summary is null || summary.Aborted || summary.Error.Length > 0
                    ? _bench.Power.AbortEnd
                    : _bench.Power.NormalEnd;
                var needShutdown = cycleOwnsSupply && (endState.PowerOff || endState.RelaysOff);
                var cycleEndStateFailed = summary?.EndStateCleanupFailed == true;
                bool shutdownSucceeded;
                if (needShutdown)
                {
                    shutdownSucceeded = await FinishAutomaticPowerAsync(endState, cycleEndStateFailed ? cycleCommandRelayLines : null);
                }
                else
                {
                    shutdownSucceeded = true;
                }
                _latestBusVolt = null;
                _cycleState = null;
                CycleRemainingText = "—";
                CycleItemText = "—";
                EstimatedEndText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
                StepTotalTimeText = FormatHourMin(clock.Elapsed);
                StepRemainingTimeText = "00:00:00";
                CurrentStepRemainingTimeText = ShowingPowerProgress ? "00:00:00" : "—";
                foreach (var station in _runStations)
                {
                    if (_stationCycleUi.TryGetValue(station.Index, out var finalPhase))
                        station.LastPhaseCounter = finalPhase.StepCounterText;
                    station.CommitRoundResult(aborted: summary is null || summary.Aborted);
                    station.IsBusy = false;
                    station.AbortRunningStep();
                    if (station.Overall != "Running") continue;
                    station.Overall = summary?.StationVerdict(station.Index) ?? OverallText;
                    station.CurrentStep = Loc.T(summary is { Aborted: true } ? "Cycle.StationAborted" : "Cycle.StationFinished");
                    station.BatchPercent = summary is { Aborted: false, Error.Length: 0 } ? 100 : station.BatchPercent;
                    station.BatchPercentText = $"{station.BatchPercent:0}%";
                    SyncStationState(station);
                }
                UpdateStationAggregate();
                if (summary is not null)
                {
                    var result = summary.Overall switch
                    {
                        "PARTIAL" => (summary.NotExecutedSteps > 0, summary.IncompletePhases > 0) switch
                        {
                            (true, true) => Loc.F("Cycle.Result.PartialBoth", summary.NotExecutedSteps, summary.IncompletePhases),
                            (true, false) => Loc.T("Cycle.Result.PartialMissing"),
                            (false, true) => Loc.F("Cycle.Result.PartialIncomplete", summary.IncompletePhases),
                            _ => Loc.T("Cycle.Result.Partial"),
                        },
                        "ABORT" => Loc.T("Cycle.Result.Aborted"),
                        "N/A" => Loc.T("Cycle.Result.NA"),
                        var other => other,
                    };
                    RunInfoText = Loc.F("Cycle.Run.FinishedSummary", summary.RoundsCompleted,
                                      summary.RoundsPlanned > 0 ? summary.RoundsPlanned.ToString(CultureInfo.InvariantCulture) : Loc.T("Cycle.RoundsUnlimited"),
                                      result, summary.PassSteps, summary.FailSteps) +
                                  (summary.MissingRequiredSteps > 0 ? Loc.F("Cycle.RequiredSkipped", summary.MissingRequiredSteps) : "") +
                                  (summary.NotExecutedSteps > 0 ? Loc.F("Cycle.Run.MissingSkippedSuffix", summary.NotExecutedSteps) : "") +
                                  (summary.IncompletePhases > 0 ? Loc.F("Cycle.Run.IncompletePassSuffix", summary.IncompletePhases) : "") +
                                  Loc.F("Cycle.Run.ElapsedLogSuffix", FormatElapsed(clock.Elapsed), summary.LogDirectory);
                    BatchPercent = summary is { Aborted: false, Error.Length: 0 } ? 100 : BatchPercent;
                    BatchPercentText = $"{BatchPercent:0}%";
                }
                if (!shutdownSucceeded)
                {
                    RunInfoText += Loc.T("Run.HardwareShutdownIncomplete");
                    OverallText = "ERROR";
                    await RecordShutdownFailureAsync(summary?.StationRuns);
                    if (summary is not null)
                        summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + "Hardware shutdown incomplete.";
                }
                LastCycleSummary = summary;
                if (summary?.StationRuns is { Count: > 0 } cycleRuns)
                {
                    foreach (var run in cycleRuns)
                    {
                        var st = _runStations.FirstOrDefault(s =>
                            string.Equals(s.Name, run.Station, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(s.ModuleLabel.Replace(" ", ""), run.Station.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
                        if (st is not null)
                        {
                            st.LastRun = run;
                            if (!string.IsNullOrEmpty(run.Mis)) st.Mis = run.Mis;
                        }
                    }
                    _lastBatchRuns = cycleRuns.ToList();
                    _lastRun = SelectedStation?.LastRun ?? cycleRuns[0];
                }
                else if (ct.IsCancellationRequested)
                {
                    var abortedRuns = PersistEarlyAbortedRuns(
                        profile,
                        dv: true,
                        mode: RunMode.DvPvAuto,
                        started: cycleStartAt,
                        round: startRound,
                        totalRounds: rounds,
                        stationTarget: null);
                    if (abortedRuns.Count > 0)
                    {
                        _lastBatchRuns = abortedRuns;
                        _lastRun = SelectedStation?.LastRun ?? abortedRuns[0];
                    }
                }
                pdfLogDir = !string.IsNullOrWhiteSpace(summary?.LogDirectory)
                    ? summary.LogDirectory
                    : currentLogDirectory;
                RefreshHistory();
            }
            finally
            {
                _isCycleRunning = false;
                IsRunning = false;
                IsPaused = false;
                CanPause = false;
                ClearActiveRunningStep();
                CurrentStepCounterText = SelectedStation?.StepCounter ?? "—";
                _stationCycleUi.Clear();
                _cycleStageTotals.Clear();
                _cycleFirstItemIds.Clear();
                _lastActivatedSidebarTitle = "";
                ClearCurrentSelections();
                ExportHistoryPdfCommand.NotifyCanExecuteChanged();
                _runCancellation = null;
                _runCompletion = null;
                completion.TrySetResult();
                // 已断电且界面已退出“测试中”：后台生成 PDF 文档日志，不占用下一次测试
                StartBackgroundPdfExport(pdfLogDir, logSimulated, summary);
            }
        }
    }

    private bool CanStartWithCurrentPowerState()
    {
        if (IsSimulationActive || !_shutdownTracker.HasPendingFailure) return true;
        RunInfoText = Loc.T("Run.PendingHardwareShutdown");
        OverallText = "ERROR";
        Info("ERROR", RunInfoText);
        return false;
    }

    private async Task<bool> FinishAutomaticPowerAsync(OutputEndState endState, IReadOnlyList<string>? commandRelayLines = null)
    {
        var simulation = IsSimulationActive;
        var supplies = new HashSet<IPowerSupply>();
        if (endState.PowerOff)
        {
            if (_stationManager?.Bench.PowerSupply is { } shared) supplies.Add(shared);
            if (Hub.PowerSupply is { } single) supplies.Add(single);
            if (_stationManager is not null)
                foreach (var runtime in _stationManager.Stations)
                    if (runtime.Hub.PowerSupply is { } stationSupply) supplies.Add(stationSupply);
        }
        var boards = new Dictionary<int, DmcManualConfig>();
        if (endState.RelaysOff && !simulation)
        {
            foreach (var station in _runStations)
                if (_bench.Station(station.Index)?.DmcManual is { ModuleId: >= 0 } dmc && !string.IsNullOrWhiteSpace(dmc.Port))
                    boards[station.Index] = dmc;
        }
        var success = false;
        try
        {
            success = await ShutdownAutoPowerAsync(endState.PowerOff, endState.RelaysOff, supplies, boards, commandRelayLines);
        }
        catch (Exception error)
        {
            Info("ERROR", "Hardware shutdown failed: " + error.Message);
        }
        if (!simulation && !success)
        {
            PowerBenchConfig? commandBoard = null;
            if (commandRelayLines is { Count: > 0 })
            {
                commandBoard = new PowerBenchConfig
                {
                    RelayAddress = ScpiSessions.ResolveConfiguredAddress(_bench.Power.RelayAddress),
                    Lines = new(_bench.Power.Lines, StringComparer.OrdinalIgnoreCase)
                };
            }
            var targets = new HardwareShutdownTargets(ProjectPath, supplies.OfType<ScpiBench>().Select(s => s.ShutdownTarget).ToArray(),
                boards, commandBoard);
            _shutdownTracker.RecordAttempt(false, endState.PowerOff, endState.RelaysOff,
                Loc.T("Run.PendingHardwareShutdown"), commandRelayLines, targets);
        }
        return success;
    }

    private async Task<bool> ShutdownAutoPowerAsync(bool powerOff, bool relaysOff, HashSet<IPowerSupply> psus,
        Dictionary<int, DmcManualConfig> boards, IReadOnlyList<string>? commandRelayLines)
    {
        var offSucceeded = true;
        if (powerOff)
        {
            offSucceeded = await InstrumentCommands.SwitchOffAsync(psus, Info);
            if (psus.Count == 0)
                Info(Project.UseSimulation ? "INFO" : "WARN", "No power supply is connected, so no output OFF command was sent.");
            else if (offSucceeded)
                Info("INFO", $"Power supply output OFF command completed on {psus.Count} supply(ies).");
        }

        var relaysReset = true;
        if (relaysOff && !Project.UseSimulation)
        {
            var relayBoards = new List<(string Station, Action Reset)>();
            foreach (var (index, dmc) in boards)
                relayBoards.Add(($"Module {index + 1}", () => dmc.OperateRelays("RESET", false, CancellationToken.None)));
            relaysReset = await InstrumentCommands.ResetRelaysAsync(relayBoards, Info);
            if (relayBoards.Count == 0)
                Info("INFO", "No DMC relay board is configured for the run stations, so KL30 / IGON relays were not reset.");
            else if (relaysReset)
                Info("INFO", $"DMC relays reset (KL30 / IGON OFF) on {relayBoards.Count} station(s).");

            if (commandRelayLines is { Count: > 0 })
            {
                try
                {
                    using var commandBoard = new CommandRelayBoard(_bench.Power);
                    foreach (var line in commandRelayLines)
                    {
                        try
                        {
                            await commandBoard.SetAsync(line, false, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            relaysReset = false;
                            Info("ERROR", $"Could not turn OFF supply line {line}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    relaysReset = false;
                    Info("ERROR", $"Could not connect relay board {_bench.Power.RelayAddress} for shutdown reset: {ex.Message}");
                }
            }
        }

        if (powerOff)
        {
            if (_stationManager is not null)
            {
                foreach (var r in _stationManager.Stations)
                    r.Hub.SimEcu?.SetPower(false);
            }
            Hub?.SimEcu?.SetPower(false);

            // 真实电源关断指令结束后没有新的遥测，不能用 0.00 代替实际读数。
            var postShutdownReading = Project.UseSimulation && offSucceeded ? "0.00" : "—";
            LiveVoltText = postShutdownReading;
            LiveCurrText = postShutdownReading;
        }
        return offSucceeded && relaysReset;
    }

    private void RefreshUiForNewCyclePass(StationViewModel station, bool clearAux)
    {
        station.RefreshForNewCyclePass();
        if (clearAux && _stationCycleUi.TryGetValue(station.Index, out var st))
            st.AuxItemStatus.Clear();
        if (!ReferenceEquals(station, SelectedStation)) return;

        Results.Clear();
        SelectedResult = null;
        foreach (var leaf in AllLeaves())
        {
            leaf.Status = TestStatus.NotRun;
            leaf.IsCurrent = false;
        }
        if (clearAux)
        {
            foreach (var leaf in AuxLeaves())
            {
                leaf.Status = TestStatus.NotRun;
                leaf.IsCurrent = false;
            }
        }
        foreach (var node in SidebarNodes)
        {
            node.RefreshGroupStatus();
            node.RuntimeBadge = "";
        }
    }

    private void ShowCyclePhase(CyclePhaseState state)
    {
        var isNewRound = _lastDisplayedRound > 0 && state.Round != _lastDisplayedRound;
        _lastDisplayedRound = state.Round;
        _cycleState = state;
        if (isNewRound)
        {
            foreach (var station in _runStations)
            {
                station.CommitRoundResult(aborted: false);
                RefreshUiForNewCyclePass(station, clearAux: true);
            }
            UpdateStationAggregate();
            _memoryWatchdog.MaybeCompactBetweenRounds();
        }
        var phase = state.Phase;
        CycleRoundText = state.TotalRounds > 0
            ? Loc.F("Progress.RoundOfTotal", state.Round, state.TotalRounds)
            : Loc.F("Progress.Round", state.Round);
        CyclePhaseText = $"{phase.Step}（{state.PhaseIndex} / {state.PhaseCount}）";
        CycleVoltageText = phase.ApplySupply || phase.Voltage > 0 ? $"{phase.Voltage:0.###} V" : "—";
        _latestBusVolt = phase.Voltage;
        LiveVoltText = $"{phase.Voltage:0.00}";
        _ = PollLiveTelemetryAsync(force: true);
        CycleWorkText = Loc.T(phase.Work ? "Cycle.WorkOn" : "Cycle.WorkOff");
        CycleLinesText = phase.ApplySupply ? phase.LinesText : Loc.T("Cycle.LinesByScript");
        foreach (var station in _runStations) station.CurrentStep = Loc.F("Cycle.StationStage", phase.Step, Loc.T(phase.Work ? "Cycle.StageWork" : "Cycle.StageSleep"));

        var sleepFirstTotal = _cycleStageTotals.GetValueOrDefault(CycleStage.SleepEnter) > 0
            ? _cycleStageTotals.GetValueOrDefault(CycleStage.SleepEnter)
            : _cycleStageTotals.GetValueOrDefault(CycleStage.SleepRepeat);
        foreach (var station in _runStations)
        {
            if (!_stationCycleUi.TryGetValue(station.Index, out var st))
            {
                st = new StationCycleUiState();
                _stationCycleUi[station.Index] = st;
            }
            st.Stage = null;
            st.SleepPass = 0;
            st.WorkPass = 0;
            if (_cycleCountsPerPhase) st.SequenceNo = 1;
            else if (isNewRound) st.SequenceNo = Math.Max(st.SequenceNo + 1, state.Round);
            else if (st.SequenceNo <= 0) st.SequenceNo = state.Round;
            st.StepIndex = 0;
            st.StepTotal = phase.Work ? _cycleStageTotals.GetValueOrDefault(CycleStage.Work) : sleepFirstTotal;
            st.ActiveItemId = "";
            st.ActiveItemRunning = false;
            st.IsSleepingPhase = !phase.Work;
            st.ActiveGroupTitle = !phase.Work && _cycleSleepGroupNode is not null ? _cycleSleepGroupNode.Title : "";
            st.Badge = !phase.Work ? Loc.T("Cycle.Badge.SleepPrep") : "";
            st.StepCounterText = st.StepTotal <= 0
                ? Loc.F("Cycle.StationStage", phase.Step, Loc.T(phase.Work ? "Cycle.StageWork" : "Cycle.StageSleep"))
                : !phase.Work ? Loc.F("Cycle.Counter.Sleep", 0, st.StepTotal) : $"0 / {st.StepTotal}";
        }
        if (SelectedStation is { } sel && _stationCycleUi.ContainsKey(sel.Index))
            SyncCycleUiToSidebar(sel, forceScroll: !phase.Work);

        var (phaseTotal, phaseRemaining) = GetPhaseTiming(state);
        CurrentStepTotalTimeText = state.InputControlled ? "—" : FormatPhaseTime(phaseTotal);
        CurrentStepRemainingTimeText = state.InputControlled ? Loc.T("Cycle.WaitingForInput") : FormatPhaseTime(phaseRemaining);
    }

    private void UpdateCycleClock(Stopwatch clock, DateTime startAt, TimeSpan total)
    {
        var elapsed = clock.Elapsed;
        var overallRemaining = total - elapsed;
        if (overallRemaining < TimeSpan.Zero) overallRemaining = TimeSpan.Zero;

        if (_cycleState is { } state)
        {
            var (phaseTotal, remaining) = GetPhaseTiming(state);
            CurrentStepTotalTimeText = FormatPhaseTime(phaseTotal);
            CurrentStepRemainingTimeText = FormatPhaseTime(remaining);
            if (state.InputControlled)
            {
                // 由 DI 切换信号结束的阶段没有固定结束时刻
                CurrentStepTotalTimeText = "—";
                CurrentStepRemainingTimeText = Loc.T("Cycle.WaitingForInput");
                CycleRemainingText = CurrentStepRemainingTimeText;
            }
            else
                CycleRemainingText = remaining > TimeSpan.Zero ? CurrentStepRemainingTimeText : Loc.T("Cycle.TimeReached");
        }

        StepTotalTimeText = FormatHourMin(total > elapsed ? total : elapsed);
        StepRemainingTimeText = FormatPhaseTime(overallRemaining);
        EstimatedEndText = total > TimeSpan.Zero ? (startAt + total).ToString("yyyy/MM/dd HH:mm:ss") : "—";
        if (IsRunning)
            _ = PollLiveTelemetryAsync();

        BatchPercent = total > TimeSpan.Zero ? Math.Clamp(elapsed / total * 100, 0, 99) : 0;
        BatchPercentText = $"{BatchPercent:0}%";
        BatchProgressText = Loc.F("Cycle.BatchProgress", CycleRoundText, CyclePhaseText, CycleVoltageText, CycleRemainingText, FormatElapsed(elapsed), FormatElapsed(total));
        foreach (var station in _runStations)
        {
            station.BatchPercent = BatchPercent;
            station.BatchPercentText = BatchPercentText;
            station.BatchProgressText = Loc.F("Cycle.StationProgress", CycleRoundText, CyclePhaseText, CycleRemainingText);
        }
    }

    /// <summary>基于单调 Stopwatch 计算当前 Power Step 的有效驻留总时长与截断到零的剩余时长。</summary>
    private static (TimeSpan Total, TimeSpan Remaining) GetPhaseTiming(CyclePhaseState state)
    {
        var total = state.EffectiveDwell > TimeSpan.Zero
            ? state.EffectiveDwell
            : state.Deadline - state.Started;
        if (total < TimeSpan.Zero) total = TimeSpan.Zero;
        var phaseElapsed = state.StartedTimestamp > 0
            ? Stopwatch.GetElapsedTime(state.StartedTimestamp)
            : DateTime.Now - state.Started;
        var remaining = total - phaseElapsed;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        return (total, remaining);
    }

    private void OnCycleItemStarted(StationViewModel station, TestItemDefinition item, CycleStage stage)
    {
        if (!_stationCycleUi.TryGetValue(station.Index, out var st))
        {
            st = new StationCycleUiState();
            _stationCycleUi[station.Index] = st;
        }

        var stageTotal = Math.Max(1, _cycleStageTotals.GetValueOrDefault(stage, 1));
        var firstId = _cycleFirstItemIds.GetValueOrDefault(stage, "");
        if (stage == CycleStage.SleepRepeat)
        {
            if (st.Stage != CycleStage.SleepRepeat || string.Equals(item.Id, firstId, StringComparison.OrdinalIgnoreCase))
            {
                var restarted = st.Stage == CycleStage.SleepRepeat && st.SleepPass > 0;
                st.SleepPass++;
                if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
                else if (restarted) st.SequenceNo++;
                st.StepIndex = 1;
                // IO 切换模式：静态电流逐次往后追加，不清屏
                if (restarted && !_cycleCountsPerPhase) RefreshUiForNewCyclePass(station, clearAux: false);
            }
            else st.StepIndex++;
        }
        else if (stage == CycleStage.Work)
        {
            if (st.Stage != CycleStage.Work || string.Equals(item.Id, firstId, StringComparison.OrdinalIgnoreCase))
            {
                var restarted = st.WorkPass > 0;
                st.WorkPass++;
                if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
                else if (restarted) st.SequenceNo++;
                st.StepIndex = 1;
                if (restarted) RefreshUiForNewCyclePass(station, clearAux: false);
            }
            else st.StepIndex++;
        }
        else if (st.Stage != stage)
        {
            if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
            st.StepIndex = 1;
        }
        else
        {
            st.StepIndex++;
        }

        st.Stage = stage;
        st.StepTotal = stageTotal;
        st.ActiveItemId = item.Id;
        st.ActiveItemRunning = true;
        st.IsSleepingPhase = stage is CycleStage.SleepEnter or CycleStage.SleepRepeat;

        var phaseStep = _cycleState?.Phase.Step ?? "";
        var stepPos = Math.Min(st.StepIndex, stageTotal);
        switch (stage)
        {
            case CycleStage.SleepRepeat:
                var sleepPass = Math.Max(1, st.SleepPass);
                station.CurrentStep = Loc.F("Cycle.Step.SleepLoop", phaseStep, sleepPass, item.Name);
                st.Badge = Loc.F("Cycle.Badge.LoopPass", sleepPass);
                st.StepCounterText = $"{stepPos} / {stageTotal} · #{sleepPass}";
                break;
            case CycleStage.SleepEnter:
                station.CurrentStep = $"{phaseStep} · {StageLabel(stage)} · {item.Name}";
                st.Badge = Loc.T("Cycle.Badge.SleepEntry");
                st.StepCounterText = Loc.F("Cycle.Counter.Sleep", stepPos, stageTotal);
                break;
            case CycleStage.Prepare:
                station.CurrentStep = $"{phaseStep} · {StageLabel(stage)} · {item.Name}";
                st.Badge = Loc.T("Cycle.Badge.Preparing");
                st.StepCounterText = Loc.F("Cycle.Counter.Prep", stepPos, stageTotal);
                break;
            default:
                var workPass = Math.Max(1, st.WorkPass);
                station.CurrentStep = Loc.F("Cycle.Step.WorkLoop", phaseStep, workPass, item.Name);
                st.Badge = workPass > 1 ? Loc.F("Cycle.Badge.PassN", workPass) : "";
                st.StepCounterText = $"{stepPos} / {stageTotal}";
                break;
        }

        var targetNode = FindSidebarLeafNode(item.Id);
        st.ActiveGroupTitle = targetNode?.Parent?.Title
            ?? (stage == CycleStage.Prepare ? _cyclePrepareGroupNode?.Title
                : stage is CycleStage.SleepEnter or CycleStage.SleepRepeat ? _cycleSleepGroupNode?.Title
                : item.Group)
            ?? "";
        station.MarkStepRunning(item);
        if (stage != CycleStage.Work)
            st.AuxItemStatus[item.Id] = TestStatus.Running;

        if (!ReferenceEquals(station, SelectedStation)) return;
        CycleItemText = $"{station.DisplayName}：{station.CurrentStep}";
        SyncCycleUiToSidebar(station, forceScroll: stage is CycleStage.SleepEnter or CycleStage.SleepRepeat);
    }

    private void OnCycleItemFinished(StationViewModel station, TestItemDefinition item, TestResult result, CycleStage stage)
    {
        if (result.Status == TestStatus.Warn) StepWarningCount++;
        // 长时间循环会产生大量结果：界面只保留当前轮次结果，完整记录在 TestLog 的数据文件里
        for (var cap = MaxCycleResultRows; station.Results.Count >= cap;) station.Results.RemoveAt(0);
        var seqNo = _stationCycleUi.TryGetValue(station.Index, out var uiState) && uiState.SequenceNo > 0
            ? uiState.SequenceNo
            : (_cycleState?.Round ?? 1);
        var row = station.OnItemFinished(item, result, seqNo,
            fallbackVolt: EffectiveTraceVolt(),
            fallbackTemp: EffectiveTraceTempC(),
            fallbackHumidity: EffectiveTraceHumidity());
        Monitor.RecordTestResult(station.Index, item, result, EffectiveTraceVolt(), EffectiveTraceTempC());
        if (_stationCycleUi.TryGetValue(station.Index, out var st))
        {
            st.ActiveItemRunning = false;
            if (stage != CycleStage.Work)
                st.AuxItemStatus[item.Id] = result.Status;
            if (stage == CycleStage.SleepRepeat)
            {
                var pass = Math.Max(1, st.SleepPass);
                station.CurrentStep = Loc.F("Cycle.Step.SleepLoop", _cycleState?.Phase.Step ?? "", pass, item.Name);
            }
        }
        if (ReferenceEquals(station, SelectedStation))
        {
            UpdateLiveTelemetryFromResult(result);
            _ = PollLiveTelemetryAsync();
        }
        if (!ReferenceEquals(station, SelectedStation)) return;

        var node = FindSidebarLeafNode(item.Id);
        if (node is not null)
        {
            node.Status = result.Status;
            // SleepRepeat 的等待间隔期间仍处于休眠循环中，保持节点与 Sleep 分组黄色高亮
            var keepCurrent = st is { Stage: CycleStage.SleepRepeat };
            node.IsCurrent = keepCurrent;
            node.Parent?.RefreshGroupStatus();
            if (keepCurrent && node.Parent is not null)
            {
                node.Parent.IsCurrent = true;
                node.Parent.Status = TestStatus.Running;
                node.Parent.RuntimeBadge = st!.Badge;
            }
        }
        if (st is { Stage: CycleStage.SleepRepeat } &&
            string.Equals(ActiveRunningModule, station.DisplayName, StringComparison.Ordinal))
        {
            var sleepGroup = string.IsNullOrWhiteSpace(_cycleSleepGroupNode?.Title) ? "Sleep" : _cycleSleepGroupNode.Title;
            UpdateActiveRunningStep(station.DisplayName, item, sleepGroup);
        }

        for (var cap = MaxCycleResultRows; Results.Count >= cap;) Results.RemoveAt(0);
        Results.Add(row);
        if (SelectedResult is null) SelectedResult = row;
    }

    private TestNodeViewModel? FindSidebarLeafNode(string itemId) =>
        _nodeById.TryGetValue(itemId, out var workNode) ? workNode
        : _auxNodeById.TryGetValue(itemId, out var auxNode) ? auxNode
        : null;

    /// <summary>把指定工位的循环状态与 Sleep/Work 高亮同步到主界面右侧边栏与计数器。</summary>
    internal void SyncCycleUiToSidebar(StationViewModel? station, bool forceScroll = false)
    {
        if (station is null || !_stationCycleUi.TryGetValue(station.Index, out var st))
            return;

        foreach (var leaf in AuxLeaves())
        {
            leaf.Status = st.AuxItemStatus.TryGetValue(leaf.Id, out var s) ? s : TestStatus.NotRun;
            leaf.IsCurrent = false;
        }
        _cyclePrepareGroupNode?.RefreshGroupStatus();
        _cycleSleepGroupNode?.RefreshGroupStatus();

        foreach (var leaf in AllLeaves()) leaf.IsCurrent = false;
        foreach (var grp in FunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        foreach (var grp in SidebarFunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }

        CurrentStepCounterText = st.StepCounterText;
        if (!IsRunning && !string.IsNullOrEmpty(station.CurrentStep))
        {
            CurrentItemText = $"{station.DisplayName}：{station.CurrentStep}";
            CurrentItemToolTip = CurrentItemText;
        }

        var activeLeaf = !string.IsNullOrEmpty(st.ActiveItemId) ? FindSidebarLeafNode(st.ActiveItemId) : null;
        if (IsRunning)
        {
            if (activeLeaf?.Definition is { } item)
                UpdateActiveRunningStep(station.DisplayName, item, st.ActiveGroupTitle);
            else
            {
                ActiveRunningModule = station.DisplayName;
                CurrentItemText = CurrentItemToolTip = station.CurrentStep;
            }
        }
        if (activeLeaf is not null)
        {
            if (st.ActiveItemRunning)
                activeLeaf.Status = TestStatus.Running;
            activeLeaf.IsCurrent = st.ActiveItemRunning || st.Stage == CycleStage.SleepRepeat;
            if (activeLeaf.Parent is not null)
                activeLeaf.Parent.IsExpanded = true;
        }

        var activeGroup = activeLeaf?.Parent
            ?? SidebarFunctionGroups.FirstOrDefault(g => string.Equals(g.Title, st.ActiveGroupTitle, StringComparison.OrdinalIgnoreCase))
            ?? (st.IsSleepingPhase ? _cycleSleepGroupNode : null);
        if (activeGroup is not null)
        {
            activeGroup.IsExpanded = true;
            activeGroup.IsCurrent = true;
            if (st.ActiveItemRunning || st.IsSleepingPhase)
                activeGroup.Status = TestStatus.Running;
            activeGroup.RuntimeBadge = st.Badge;
            if (forceScroll || !string.Equals(_lastActivatedSidebarTitle, activeGroup.Title, StringComparison.OrdinalIgnoreCase))
            {
                _lastActivatedSidebarTitle = activeGroup.Title;
                SidebarGroupActivated?.Invoke(activeGroup);
            }
        }
    }
}
