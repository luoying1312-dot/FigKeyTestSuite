using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.App.Security;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Data;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Reports;
using FigKeyTestSuite.Core.Scripts;
using Microsoft.Win32;

namespace FigKeyTestSuite.App.ViewModels;

/// <summary>主窗口视图模型：工程管理、连接管理、测试树、执行控制、日志与结果。</summary>
public partial class MainViewModel : ObservableObject
{
    public const int MonitorTabIndex = 7;
    public const int ResultsTabIndex = 8;
    public const int LogTabIndex = 9;
    public const int HistoryTabIndex = 10;
    private const int MaxLogRows = 4000;
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly FileLogger _fileLogger;
    private readonly UiLogBuffer _uiLogBuffer;
    private readonly FigKeyTestSuite.Core.Diagnostics.MemoryWatchdog _memoryWatchdog;
    private readonly string _profilesDir;
    private readonly Dictionary<string, DiagConfig> _baseProfileDiags = new(StringComparer.OrdinalIgnoreCase);
    private List<TestItemDefinition> _items = new();
    private Dictionary<string, TestNodeViewModel> _nodeById = new();
    private RunRecord? _lastRun;
    private List<RunRecord> _lastBatchRuns = new();
    private bool _loading;
    private bool _suppressDirty;
    private CancellationTokenSource? _runCancellation;
    private TaskCompletionSource? _runCompletion;
    private readonly SafeShutdownTracker _shutdownTracker;
    private Task? _shutdownWorkTask;
    private bool _shutdownCompleted;

    public event Action? LogsFlushed;
    public Func<bool?>? ConfirmDiscardChanges { get; set; }

    public DeviceHub Hub { get; } = new();
    /// <summary>结果库、执行日志和 TestLog 所在的数据目录。</summary>
    public string DataDir { get; }
    public TestEngine Engine { get; }
    public ResultStore Store { get; }
    public MonitorViewModel Monitor { get; }
    public TestProject Project { get; private set; } = new();

    public ObservableCollection<ProductProfile> Profiles { get; } = new();
    public ObservableCollection<TestNodeViewModel> Nodes { get; } = new();
    public ObservableCollection<ParamRow> ParamRows { get; } = new();
    public ObservableCollection<string> LimitRows { get; } = new();
    public ObservableCollection<LogRow> Logs { get; } = new();
    public ObservableCollection<ResultRow> Results { get; } = new();
    public ObservableCollection<MeasurementTraceRow> SingleTraceRows { get; } = new();
    private int _singleTraceRowCounter;
    public ObservableCollection<MeasurementTraceRow> Module1TraceRows =>
        IsDv && Stations.Count > 0 ? Stations[0].TraceRows : SingleTraceRows;
    public ObservableCollection<TestNodeViewModel> FunctionItems { get; } = new();
    /// <summary>右侧 LabVIEW 风格 Function 列表（按测试模块/分组去重展示，运行到当前模块时整行亮黄色高亮）。</summary>
    public ObservableCollection<TestNodeViewModel> FunctionGroups { get; } = new();
    /// <summary>主界面右侧 Sidebar Function 列表（包含 Work 分组及循环 Prepare/Sleep 辅助阶段，不污染 Config 序列勾选）。</summary>
    public ObservableCollection<TestNodeViewModel> SidebarFunctionGroups { get; } = new();
    /// <summary>主界面右侧 Sidebar 测试树节点（包含 Work 树及循环 Prepare/Sleep 辅助阶段）。</summary>
    public ObservableCollection<TestNodeViewModel> SidebarNodes { get; } = new();
    public event Action<TestNodeViewModel>? SidebarGroupActivated;
    public ObservableCollection<RunSummary> History { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(VersionBadgeText))] private ProductProfile? _selectedProfile;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRunSelectedItem))] private TestNodeViewModel? _selectedNode;
    [ObservableProperty] private ResultRow? _selectedResult;
    [ObservableProperty] private RunSummary? _selectedHistory;
    [ObservableProperty] private IReadOnlyList<ResultRow> _historyDetails = [];
    [ObservableProperty] private ResultRow? _selectedHistoryResult;
    [ObservableProperty] private string _historyDetailTitle = "";
    [ObservableProperty] private string _projectPath = "";
    [ObservableProperty] private bool _isProjectDirty;
    [ObservableProperty] private string _windowTitle = App.DisplayName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSecondaryTabSelected), nameof(IsViewingHistory))] private int _selectedTab = DefaultTab;
    [ObservableProperty] private bool _autoScroll;
    [ObservableProperty] private bool _showStepTreeInSidebar;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentUserDisplay))] private string _currentUserId = UserRoles.Operator;
    /// <summary>报告和界面上的角色标签。调试授权不读它，只看 <see cref="AdminSession"/>。</summary>
    [ObservableProperty] private string _currentUserRole = UserRoles.Operator;
    /// <summary>软件管理员会话。调试是否放行只看密码校验后的 <see cref="AdminSession.IsAuthenticated"/>。</summary>
    public AdminSession AdminSession { get; }
    /// <summary>专用调试入口和命令使用软件管理员密码会话授权。</summary>
    public IDebugAuthorization DebugAuthorization { get; }

    public static string SoftwareVersionBadge { get; } = ResolveSoftwareVersionBadge();

    private static string ResolveSoftwareVersionBadge()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(MainViewModel).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? raw = null;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIndex = info.IndexOf('+');
            raw = (plusIndex >= 0 ? info[..plusIndex] : info).Trim();
        }
        if (string.IsNullOrWhiteSpace(raw))
            raw = assembly.GetName().Version?.ToString(3);
        if (string.IsNullOrWhiteSpace(raw))
            raw = "0.0.0";
        return raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "V" + raw[1..] : "V" + raw;
    }

    public string CurrentUserDisplay => Loc.F("Main.UserPrefix", CurrentUserId);
    public string LogCountDisplay => Loc.F("Main.Log.TotalFormat", Logs.Count);

    [RelayCommand] private void SetLanguageEnglish() => Loc.Instance.SetLanguage(UiLanguage.EnUs);
    [RelayCommand] private void SetLanguageChinese() => Loc.Instance.SetLanguage(UiLanguage.ZhCn);

    public bool IsSecondaryTabSelected => SelectedTab >= 6;
    public bool IsViewingHistory => SelectedTab is HistoryTabIndex or ResultsTabIndex;
    /// <summary>仅限命令行 --demo 冒烟/长周期老化使用；正常交互启动始终为 false。界面上的模拟测试开关见 MainViewModel.Simulation.cs。</summary>
    internal bool AllowCliSimulation { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentStatusDisplay), nameof(CurrentModuleDisplay), nameof(BottomStatusState), nameof(BottomStatusText), nameof(Module1TabStatus))]
    private bool _isRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentStatusDisplay), nameof(BottomStatusState), nameof(BottomStatusText))]
    private bool _isPaused;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _isShuttingDown;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentModuleDisplay))] private string _activeRunningModule = "";
    [ObservableProperty] private string _currentItemText = "";
    [ObservableProperty] private string _currentItemToolTip = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText), nameof(Module1TabStatus))] private int _passCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText), nameof(Module1TabStatus))] private int _failCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText))] private int _warnCount;
    // 多工位的 WarnCount 统计整轮判定，测试项警告单独跨轮累计。
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStepWarnings), nameof(BottomStatusText))]
    private int _stepWarningCount;
    public bool HasStepWarnings => StepWarningCount > 0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverallLabel), nameof(CurrentStatusDisplay), nameof(BottomStatusState), nameof(BottomStatusText), nameof(Module1TabStatus))]
    private string _overallText = "—";
    public string OverallLabel => OverallText == "Running" ? "Running" : OverallText;

    public string CurrentStatusDisplay => IsPaused ? Loc.T("Status.Paused")
        : IsRunning ? Loc.T("Status.Testing")
        : OverallText is "—" or "" ? Loc.T(HasLoadedScript ? "Status.Ready" : "Script.NotLoaded")
        : OverallText == "ABORT" ? Loc.T("Common.Stop") : OverallText;

    public string CurrentModuleDisplay => IsDv ? SelectedStation?.DisplayName ?? "—" : "Module 1";

    /// <summary>格式化当前正在执行的步骤显示文本（如 "RF_TX - TxPower_1" 或 "WakeUP_Sleep-R002"）。</summary>
    internal static string FormatActiveStepText(TestItemDefinition item, string? stageGroup = null)
    {
        var group = !string.IsNullOrWhiteSpace(stageGroup) ? stageGroup.Trim() : (item.Group ?? "").Trim();
        var name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name.Trim() : (item.Id ?? "").Trim();
        if (group.Length == 0) return name;
        if (name.Length == 0) return group;
        if (name.Equals(group, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(group + "-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(group + "_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(group + " ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(group + ":", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(group + "：", StringComparison.OrdinalIgnoreCase))
            return name;
        return $"{group} - {name}";
    }

    /// <summary>更新主界面右侧“当前测试 Module”和“当前测试项”的实时执行显示。</summary>
    internal void UpdateActiveRunningStep(string moduleDisplay, TestItemDefinition item, string? stageGroup = null)
    {
        ActiveRunningModule = moduleDisplay;
        var stepText = FormatActiveStepText(item, stageGroup);
        CurrentItemText = stepText;
        var idPart = !string.IsNullOrWhiteSpace(item.Id) &&
                     !stepText.Contains(item.Id, StringComparison.OrdinalIgnoreCase)
            ? $" ({item.Id})"
            : "";
        CurrentItemToolTip = string.IsNullOrWhiteSpace(moduleDisplay)
            ? $"{stepText}{idPart}"
            : $"{moduleDisplay}：{stepText}{idPart}";
    }

    internal void ClearActiveRunningStep()
    {
        ActiveRunningModule = "";
        CurrentItemText = "";
        CurrentItemToolTip = "";
    }

    public string VersionBadgeText => SoftwareVersionBadge;

    public string BottomStatusState => IsPaused ? "Paused"
        : IsRunning ? "Running"
        : OverallText == "PASS" ? "Pass"
        : OverallText is "PARTIAL" or "SKIP" ? "Warn"
        : OverallText is "FAIL" or "ERROR" or "ABORT" ? "Fail"
        : "Idle";

    public string BottomStatusText => IsPaused ? Loc.T("Status.TestPaused")
        : IsRunning ? Loc.F("Status.TestRunningDetail", BatchProgressText)
        : OverallText == "PASS" && HasStepWarnings ? Loc.F("Status.PassWithStepWarnings", StepWarningCount)
        : OverallText == "PASS" ? Loc.F("Status.TestPass", PassCount, WarnCount)
        : OverallText == "PARTIAL" ? Loc.T("Cycle.Result.Partial")
        : OverallText == "SKIP" ? "SKIP"
        : OverallText is "FAIL" or "ERROR" or "ABORT" ? Loc.F("Status.TestFail", FailCount, PassCount)
        : Loc.T(HasLoadedScript ? "Status.ReadyBanner" : "Script.Start.LoadFirst");

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Module1TabStatus))] private bool _hasRunningFailWarning;

    public TestStatus Module1TabStatus => IsDv && Stations.Count > 0 ? Stations[0].ModuleTabStatus
        : IsRunning ? (HasRunningFailWarning ? TestStatus.Warn : TestStatus.Running)
        : FailCount > 0 || OverallText is "FAIL" or "ERROR" or "ABORT" ? TestStatus.Fail
        : PassCount > 0 && OverallText == "PASS" ? TestStatus.Pass
        : TestStatus.NotRun;
    [ObservableProperty] private string _runInfoText = "";
    [ObservableProperty] private string _loopCountText = "1";
    [ObservableProperty] private string _loopDurationText = "0";


    [ObservableProperty] private string _itemTitle = Loc.T("Item.NoneSelected");
    [ObservableProperty] private string _itemMeta = "";
    [ObservableProperty] private string _itemDescription = "";
    [ObservableProperty] private string _itemAcceptance = "";
    [ObservableProperty] private string _itemTimeout = "";
    [ObservableProperty] private bool _itemSelected;

    public MainViewModel()
    {
        // 环境变量 FIGKEY_DATA_DIR 可以把结果库、日志和 TestLog 指到别处（隔离的仿真验证不写进日常使用的数据目录）
        var dataDir = FigKeyTestSuite.Core.AppPaths.LocalDataDir;
        Directory.CreateDirectory(dataDir);
        DataDir = dataDir;
        _fileLogger = new FileLogger(Path.Combine(dataDir, "logs"));
        _uiLogBuffer = new UiLogBuffer(Logs, _ui, MaxLogRows);
        _uiLogBuffer.BatchAppended += OnLogBatchAppended;
        _shutdownTracker = new SafeShutdownTracker(Path.Combine(dataDir, "pending-hardware-shutdown.json"),
            message => Info("ERROR", message));
        Store = new ResultStore(Path.Combine(dataDir, "results.db"));
        Engine = new TestEngine(Hub, store: Store);
        Monitor = new MonitorViewModel(Hub)
        {
            ChamberTempProvider = () => EffectiveTraceTempC(),
            SupplyVoltProvider = () => EffectiveTraceVolt(),
            StationIpProvider = idx => idx >= 0 && idx < Stations.Count ? Stations[idx].EcuIp : EcuIp,
        };
        Monitor.SetPollingContext(SelectedTab == MonitorTabIndex, IsRunning);
        Hub.ScriptCanFrame += (ch, isTx, frame) =>
            Monitor.RecordCanFrame(0, ch, isTx, frame, _bench?.CanBitrate ?? 500_000, _bench?.CanDataBitrate ?? 2_000_000);
        ScriptLabViewExecutor.TsnTrafficReported += OnTsnTrafficReported;
        Loc.LanguageChanged += OnLanguageChanged;
        Logs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(LogCountDisplay));
        AdminSession = new AdminSession(
            AdminPasswordStore.CreateDefault(),
            () => WindowsAdministratorDebugAuthorization.Instance.GetDenialReason() is null);
        AdminSession.Changed += (_, _) =>
        {
            CurrentUserRole = AdminSession.IsAuthenticated ? UserRoles.Admin : UserRoles.Operator;
            OnAdminSessionChangedForSimulation();
        };
        DebugAuthorization = new CallbackDebugAuthorization(() =>
            AdminSession.IsAuthenticated ? null : Loc.T("Debug.AppAdminRequired"));
        _profilesDir = Path.Combine(AppContext.BaseDirectory, "profiles");

        Engine.Log += e => { _fileLogger.Write(e); _uiLogBuffer.Enqueue(e); };
        Engine.ItemStarted += item => PostRunUiUpdate(() => OnItemStarted(item));
        Engine.ItemFinished += (item, result) => PostRunUiUpdate(() => OnItemFinished(item, result));
        Hub.StateChanged += () => OnUi(RefreshSingleDutConnectionStatus);
        _memoryWatchdog = new FigKeyTestSuite.Core.Diagnostics.MemoryWatchdog(
            DataDir,
            log: (level, msg) => Info(level, msg),
            onMemoryPressure: () => OnUi(TrimUiBuffersForMemoryPressure),
            reportDirectory: () => TestLogDir);
        _memoryWatchdog.Start(TimeSpan.FromSeconds(60));
        if (App.RenderChoice is { } render) Info("INFO", render.Description);
        StartEthStatusPolling();
        StartTempPolling();
    }

    private void OnTsnTrafficReported(ScriptLabViewExecutor.TsnTrafficReport report) =>
        OnUi(() =>
        {
            Monitor.RecordTsnTraffic(report);
            if (report.StationIndex < 0 || report.StationIndex >= Stations.Count) return;
            var st = Stations[report.StationIndex];
            var online = report.IsRunning || (!double.IsNaN(report.AvgMbps) && report.AvgMbps > 0);
            if (report.Slot == 1) st.EthT1P5Online = online;
            else if (report.Slot == 2) st.EthT1P6Online = online;
        });

    private void OnLanguageChanged(UiLanguage _) => OnUi(() =>
    {
        UpdateTitle();
        UpdateStationAggregate();
        OnPropertyChanged(nameof(CurrentUserDisplay));
        OnPropertyChanged(nameof(CurrentStatusDisplay));
        OnPropertyChanged(nameof(BottomStatusText));
        OnPropertyChanged(nameof(ProgressCaption));
        OnPropertyChanged(nameof(TimerCaption));
        OnPropertyChanged(nameof(CounterCaption));
        OnPropertyChanged(nameof(RunNodeLabel));
        OnPropertyChanged(nameof(LogCountDisplay));
        OnPropertyChanged(nameof(CurrentModuleDisplay));
        OnPropertyChanged(nameof(SingleDutEcuStatusDetail));
        OnPropertyChanged(nameof(SingleDutAgentStatusDetail));
        OnPropertyChanged(nameof(ScriptName));
        OnPropertyChanged(nameof(ScriptToolTip));
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(AgentIpHint));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(ReportDirectoryHint));
        OnPropertyChanged(nameof(StationIpWarning));
        OnPropertyChanged(nameof(DebugTarget));
    });

    private void TrimUiBuffersForMemoryPressure()
    {
        foreach (var st in Stations)
            st.TrimUiBuffersForMemoryPressure(500);
        while (SingleTraceRows.Count > 500) SingleTraceRows.RemoveAt(0);
        while (Results.Count > 500) Results.RemoveAt(0);
        Info("WARN", "[MemoryWatchdog] Memory is critically low: the result tables now keep only the last 500 rows per module. Full results are still in the CSV and PDF logs.");
    }

    // 测试步骤的界面更新让用户输入和计时器先执行。收尾前等待同优先级的更新依次处理完。
    private void PostRunUiUpdate(Action action) =>
        _ui.BeginInvoke(DispatcherPriority.Background, action);

    private Task DrainRunUiUpdatesAsync() =>
        _ui.InvokeAsync(static () => { }, DispatcherPriority.Background).Task;

    private void OnUi(Action action)
    {
        if (_ui.CheckAccess()) action();
        else _ui.BeginInvoke(action);
    }

    // ============================ 初始化 / 工程 ============================

    public async Task InitializeAsync(string? projectFile = null)
    {
        try
        {
            ProfileFactory.EnsureDefaultProfiles(_profilesDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 普通用户在只读的安装目录下无法补写默认产品配置：不影响读取已有配置
            Info("WARN", $"Could not write default product profiles to {_profilesDir} (folder is not writable for the current user): {e.Message}");
        }
        try
        {
            foreach (var p in ConfigStore.LoadProfiles(_profilesDir)) Profiles.Add(p);
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not load product profiles: " + e.Message);
        }
        if (Profiles.Count == 0)
        {
            Profiles.Add(ProfileFactory.Create(ProfileFactory.ProductA));
            Profiles.Add(ProfileFactory.Create(ProfileFactory.ProductB));
        }
        Info("INFO", $"Loaded {Profiles.Count} product profiles ({_profilesDir})");

        if (projectFile is not null && File.Exists(projectFile)) await LoadProjectAsync(projectFile);
        else await ApplyProjectAsync(new TestProject { TestKind = DefaultTestKind }, "");
        SelectedTab = DefaultTab;
        RefreshHistory();
    }

    partial void OnSelectedTabChanged(int value)
    {
        if (IsSingleDut && value is > 0 and <= StationTabIndex)
        {
            SelectedTab = DefaultTab;
            return;
        }
        Monitor.SetPollingContext(value == MonitorTabIndex, IsRunning);
        if (IsDv && value >= 0 && value < Stations.Count && !ReferenceEquals(SelectedStation, Stations[value]))
            SelectedStation = Stations[value];
        if (value == HistoryTabIndex)
            RefreshHistory();
    }

    [RelayCommand] private void ShowWaveformTab() => SelectedTab = SelectedTab == MonitorTabIndex ? (IsDv ? StationTabIndex : DefaultTab) : MonitorTabIndex;
    [RelayCommand]
    private void SelectMonitorStation(StationViewModel? station)
    {
        if (station is null) return;
        if (IsDv)
        {
            if (ReferenceEquals(SelectedStation, station))
                Monitor.SelectChannel(station.Index, StationHub(station) ?? Hub, station.DisplayName);
            else
                SelectedStation = station;
        }
        else
        {
            Monitor.SelectChannel(station.Index, Hub, station.DisplayName);
        }
    }
    [RelayCommand] private void ShowStationsTab() => SelectedTab = StationTabIndex;
    [RelayCommand] private void ReturnToModule1() => SelectedTab = DefaultTab;
    [RelayCommand] private void ToggleSidebarTree() => ShowStepTreeInSidebar = !ShowStepTreeInSidebar;

    partial void OnIsProjectDirtyChanged(bool value) => UpdateTitle();

    internal void MarkProjectDirty()
    {
        if (_loading || _suppressDirty || _cycleRefreshing) return;
        IsProjectDirty = true;
    }

    private async Task ApplyProjectAsync(TestProject project, string path, TestScript? loadedScript = null)
    {
        _loading = true;
        _suppressDirty = true;
        try
        {
            project.UseSimulation = IsSimulationActive;
            await ReleaseStationsAsync();            // 工位运行时绑定的是旧工程的工位配置
            Project = project;
            ProjectPath = path;
            RebuildStations();
            ClearRunDisplay();
            _script = loadedScript ?? ResolveProjectScript(project);
            var profile = Profiles.FirstOrDefault(p => p.Id == project.ProductId) ?? Profiles.First();
            project.ProductId = profile.Id;
            SelectedProfile = null;                  // 先清空，确保下面的赋值一定触发产品切换逻辑
            _loading = false;
            SelectedProfile = profile;
            OnPropertyChanged(string.Empty);         // 刷新全部“工程设置”绑定
            OnScriptChangedForCycle(restoreProject: true);
            IsProjectDirty = false;
            UpdateTitle();
            SelectedTab = DefaultTab;
            await ApplyRuntimeAsync();
        }
        finally
        {
            _loading = false;
            _suppressDirty = false;
        }
    }

    private void UpdateTitle() =>
        WindowTitle = $"{App.DisplayName} — {(string.IsNullOrEmpty(ProjectPath) ? Loc.T("Main.UntitledProject") : Path.GetFileName(ProjectPath))}{(IsProjectDirty ? " *" : "")}";

    public bool CanProceedWithProjectChange()
    {
        if (!IsProjectDirty || ConfirmDiscardChanges is null) return true;
        var choice = ConfirmDiscardChanges();
        if (choice is null) return false;
        if (choice == true) return TrySaveProjectInteractive();
        return true;
    }

    public bool TrySaveProject()
    {
        if (string.IsNullOrEmpty(ProjectPath)) return SaveProjectAsWithDialog();
        return SaveTo(ProjectPath);
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        if (IsRunning || IsShuttingDown || !CanProceedWithProjectChange()) return;
        await ApplyProjectAsync(new TestProject { ProductId = SelectedProfile?.Id ?? ProfileFactory.ProductA, TestKind = DefaultTestKind }, "");
        Info("INFO", "Created a new project");
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        if (IsRunning || IsShuttingDown || !CanProceedWithProjectChange()) return;
        var projectPattern = $"*{ConfigStore.ProjectExtension};*{ConfigStore.LegacyProjectExtension}";
        var dialog = new OpenFileDialog { Filter = $"FigKey Test Project ({projectPattern})|{projectPattern}|All Files (*.*)|*.*" };
        if (dialog.ShowDialog() == true) await LoadProjectAsync(dialog.FileName);
    }

    public async Task LoadProjectAsync(string file)
    {
        try
        {
            var project = ConfigStore.LoadProject(file);
            await ApplyProjectAsync(project, file);
            Info("INFO", "Loaded project: " + file);
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not load project: " + e.Message);
        }
    }

    [RelayCommand]
    private void SaveProject() => TrySaveProjectInteractive();

    [RelayCommand]
    private void SaveProjectAs()
    {
        if (!SaveProjectAsWithDialog() && LastSaveError is not null)
            OfferSaveAsAfterFailure();
    }

    private bool SaveProjectWithDialog()
    {
        var extension = ConfigStore.ProjectExtension;
        var name = string.IsNullOrEmpty(ProjectPath)
            ? (SelectedProfile?.DisplayName ?? "FigKey").Replace(' ', '_')
            : Path.GetFileNameWithoutExtension(ProjectPath);
        var dialog = new SaveFileDialog
        {
            Filter = $"FigKey Test Project (*{extension})|*{extension}",
            DefaultExt = extension,
            FileName = name + extension,
            InitialDirectory = Path.GetDirectoryName(ProjectPath) ?? "",
        };
        dialog.FileOk += (_, args) =>
        {
            if (Path.GetExtension(dialog.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase)) return;
            args.Cancel = true;
            System.Windows.MessageBox.Show(Loc.F("Project.InvalidExtension", extension), App.DisplayName);
        };
        return dialog.ShowDialog() == true && SaveTo(dialog.FileName);
    }

    /// <summary>最近一次 <see cref="SaveTo"/> 失败的异常；保存成功时清空。界面据此给出失败原因。</summary>
    public Exception? LastSaveError { get; private set; }

    /// <summary>最近一次保存失败的目标文件路径。</summary>
    public string LastSaveErrorPath { get; private set; } = "";

    public bool SaveTo(string file)
    {
        LastSaveError = null;
        LastSaveErrorPath = "";
        try
        {
            Project.Name = Path.GetFileNameWithoutExtension(file);
            CaptureSelection();
            CaptureCycleSettings();
            ConfigStore.SaveProject(Project, file);
            ProjectPath = file;
            IsProjectDirty = false;
            UpdateTitle();
            Info("INFO", "Saved project: " + file);
            return true;
        }
        catch (Exception e)
        {
            LastSaveError = e;
            LastSaveErrorPath = file;
            Info("ERROR", "Could not save project: " + e.Message);
            return false;
        }
    }

    /// <summary>把保存异常翻译成本地化的原因说明（附原始系统信息）。</summary>
    public static string DescribeSaveError(Exception? error)
    {
        if (error is null) return Loc.T("Project.SaveError.Unknown");
        var reason = error switch
        {
            ReadOnlyFileException => Loc.T("Project.SaveError.ReadOnly"),
            UnauthorizedAccessException => Loc.T("Project.SaveError.AccessDenied"),
            DirectoryNotFoundException => Loc.T("Project.SaveError.DirectoryMissing"),
            PathTooLongException => Loc.T("Project.SaveError.PathTooLong"),
            IOException => Loc.T("Project.SaveError.Io"),
            _ => Loc.T("Project.SaveError.Unknown"),
        };
        return Loc.F("Project.SaveError.Detail", reason, error.Message);
    }

    /// <summary>
    /// 保存失败后提示原因，并询问是否另存为新工程文件。
    /// 返回 true 表示另存成功；false 表示用户放弃或另存也失败。
    /// </summary>
    private bool OfferSaveAsAfterFailure()
    {
        while (LastSaveError is not null)
        {
            var choice = System.Windows.MessageBox.Show(
                Loc.F("Project.SaveFailed.Body", LastSaveErrorPath, DescribeSaveError(LastSaveError)),
                Loc.T("Project.SaveFailed.Title"),
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (choice != System.Windows.MessageBoxResult.Yes) return false;
            if (SaveProjectAsWithDialog()) return true;
            if (LastSaveError is null) return false;     // 用户取消了另存对话框
        }
        return false;
    }

    /// <summary>
    /// 保存当前工程；失败时弹窗说明原因并引导另存为。供主窗口“保存”和切换工程前的确认使用。
    /// </summary>
    public bool TrySaveProjectInteractive()
    {
        if (TrySaveProject()) return true;
        return OfferSaveAsAfterFailure();
    }

    /// <summary>用户选择“仅本次应用”时记录日志；工程保持未保存状态，退出前仍会提示保存。</summary>
    public void NoteSessionOnlyApply(string projectPath) =>
        Info("WARN", "Project changes applied for this session only; the project file was not overwritten: " + projectPath);

    /// <summary>弹出“另存为”对话框保存工程。用户取消时返回 false 且 <see cref="LastSaveError"/> 为 null。</summary>
    public bool SaveProjectAsWithDialog()
    {
        LastSaveError = null;
        LastSaveErrorPath = "";
        return SaveProjectWithDialog();
    }

    // ============================ 产品切换 / 测试树 ============================

    internal void RegisterBaseProfileDiag(ProductProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();
    }

    internal void ApplyProjectDiagOverride(ProductProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Id)) return;
        if (!_baseProfileDiags.ContainsKey(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();

        var match = Project.ProductDiagOverrides.FirstOrDefault(kv =>
            string.Equals(kv.Key, profile.Id, StringComparison.OrdinalIgnoreCase));
        profile.Diag = match.Value is not null
            ? match.Value.Clone()
            : _baseProfileDiags[profile.Id].Clone();
    }

    internal void SaveProjectDiagOverride(ProductProfile profile, DiagConfig updated)
    {
        if (!string.IsNullOrWhiteSpace(profile.Id) && !_baseProfileDiags.ContainsKey(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();
        profile.Diag = updated.Clone();
        if (!string.IsNullOrWhiteSpace(profile.Id))
        {
            var existingKey = Project.ProductDiagOverrides.Keys.FirstOrDefault(k =>
                string.Equals(k, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null && existingKey != profile.Id)
                Project.ProductDiagOverrides.Remove(existingKey);
            Project.ProductDiagOverrides[profile.Id] = updated.Clone();
        }
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(StationIpWarning));
        MarkProjectDirty();
    }

    partial void OnSelectedProfileChanged(ProductProfile? value)
    {
        if (value is null || _loading) return;
        var changed = Project.ProductId != value.Id;
        Project.ProductId = value.Id;
        if (changed)
        {
            Project.SelectedItems.Clear();       // 不同产品测试集不同，恢复默认勾选
            Project.ParamOverrides.Clear();
            MarkProjectDirty();
        }
        ApplyProjectDiagOverride(value);
        BuildTree(value);
        RefreshStationSteps();
        Monitor.SetProfile(value);
        OnPropertyChanged(nameof(ScriptInfo));
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(ProductDescription));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(StationIpWarning));
        if (changed)
        {
            Info("INFO", $"Selected product {value.DisplayName} and loaded {_items.Count} test items");
            ClearRunDisplay();
            _ = ApplyRuntimeAsync(restart: true);
        }
    }

    private void BuildTree(ProductProfile profile, HashSet<string>? currentSelection = null)
    {
        ClearTestItemSelection();
        // 序列来源是表格脚本：只有明确刷新/加载脚本后才生成测试组与步骤，默认打开时列表保持为空。
        var roots = new List<(string Title, List<TestItemDefinition> Items)>();
        if (_script is not null && _script.ProductId == profile.Id)
        {
            roots.Add(($"{_script.Name} ({KindLabel})", _script.Items.Select(i => i.Clone()).ToList()));
        }
        _items = roots.SelectMany(r => r.Items).ToList();
        foreach (var item in _items)
            if (!ExcelScriptLoader.IsUnavailable(item) && Project.ParamOverrides.TryGetValue(item.Id, out var overrides))
                item.Params = (JsonObject)overrides.DeepClone();

        foreach (var oldNode in AllTreeNodes()) oldNode.CheckedChanged -= OnTreeLeafCheckedChanged;
        Nodes.Clear();
        _nodeById = new Dictionary<string, TestNodeViewModel>();
        var selected = currentSelection ?? (Project.SelectedItems.Count > 0 ? Project.SelectedItems.ToHashSet() : null);
        var expandGroups = _items.Select(i => i.Group).Distinct().Count() <= 3;
        foreach (var (title, items) in roots)
        {
            var root = new TestNodeViewModel(NodeKind.Category, title) { IsExpanded = true };
            root.CheckedChanged += OnTreeLeafCheckedChanged;
            foreach (var group in items.GroupBy(i => i.Group))
            {
                var groupNode = new TestNodeViewModel(NodeKind.Group, group.Key, root) { IsExpanded = expandGroups };
                groupNode.CheckedChanged += OnTreeLeafCheckedChanged;
                foreach (var item in group)
                {
                    var node = new TestNodeViewModel(NodeKind.Item, item.Name, groupNode, item) { RunCommand = RunTreeNodesCommand };
                    node.SetCheckedSilently(selected?.Contains(item.Id) ?? item.DefaultSelected);
                    node.CheckedChanged += OnTreeLeafCheckedChanged;
                    groupNode.Children.Add(node);
                    _nodeById[item.Id] = node;
                }
                root.Children.Add(groupNode);
            }
            root.RefreshUpwards();
            root.RefreshGroupStatus();
            Nodes.Add(root);
        }
        FunctionItems.Clear();
        FunctionGroups.Clear();
        foreach (var leaf in AllLeaves()) FunctionItems.Add(leaf);
        foreach (var root in Nodes)
        foreach (var grp in root.Children)
            FunctionGroups.Add(grp);
        RebuildSidebarCycleNodes();
        SelectedNode = null;
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CurrentStatusDisplay));
        OnPropertyChanged(nameof(BottomStatusText));
    }

    private void ClearCurrentSelections()
    {
        foreach (var leaf in AllLeaves()) leaf.IsCurrent = false;
        foreach (var leaf in AuxLeaves()) leaf.IsCurrent = false;
        foreach (var grp in FunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        foreach (var grp in SidebarFunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
    }

    private void OnTreeLeafCheckedChanged()
    {
        MarkProjectDirty();
        RefreshSidebarSelectionVisibility();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    private IEnumerable<TestNodeViewModel> AllTreeNodes()
    {
        foreach (var root in Nodes)
        {
            yield return root;
            foreach (var group in root.Children)
            {
                yield return group;
                foreach (var leaf in group.Children) yield return leaf;
            }
        }
    }

    private IEnumerable<TestNodeViewModel> AllLeaves() => Nodes.SelectMany(n => n.Leaves());

    [RelayCommand]
    private void CheckAll()
    {
        foreach (var n in Nodes) n.IsChecked = true;
        if (Nodes.Count > 0) MarkProjectDirty();
        RefreshSidebarSelectionVisibility();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    [RelayCommand]
    private void UncheckAll()
    {
        foreach (var n in Nodes) n.IsChecked = false;
        if (Nodes.Count > 0) MarkProjectDirty();
        RefreshSidebarSelectionVisibility();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    [RelayCommand]
    private void CheckDefault()
    {
        foreach (var leaf in AllLeaves()) leaf.SetCheckedSilently(leaf.Definition!.DefaultSelected);
        foreach (var n in Nodes) n.RefreshUpwards();
        if (Nodes.Count > 0) MarkProjectDirty();
        RefreshSidebarSelectionVisibility();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    // ============================ 参数面板 ============================

    partial void OnSelectedNodeChanged(TestNodeViewModel? value)
    {
        ParamRows.Clear();
        LimitRows.Clear();
        var item = value?.Definition;
        ItemSelected = item is not null;
        if (item is null)
        {
            ItemTitle = value?.Title ?? Loc.T("Item.NoneSelected");
            ItemMeta = value is null ? "" : Loc.F("Item.Count", value.Leaves().Count());
            ItemDescription = ItemAcceptance = ItemTimeout = "";
            return;
        }
        ItemTitle = $"{item.Id}  {item.Name}";
        ItemMeta = Loc.F(
            "Item.Meta",
            item.Category,
            item.Group,
            item.Executor,
            item.Command is null ? "" : Loc.F("Item.MetaCommand", item.Command),
            item.Priority,
            item.AbortOnFail ? Loc.T("Item.MetaAbortOnFail") : "",
            item.WarnOnly ? Loc.T("Item.MetaWarnOnly") : "");
        ItemDescription = item.Description;
        ItemAcceptance = item.Acceptance;
        ItemTimeout = item.TimeoutMs.ToString();
        foreach (var kv in item.Params)
            ParamRows.Add(new ParamRow { Key = kv.Key, Value = kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "null" });
        foreach (var limit in item.Limits)
        {
            var m = new Measurement { Min = limit.Min, Max = limit.Max, Unit = limit.Unit, Expected = limit.Expect, Pass = limit.Judge ? true : null };
            LimitRows.Add($"{limit.Label ?? limit.Field} ({limit.Field}): {(limit.Judge ? m.ExpectedText : Loc.T("Item.LogOnly"))}");
        }
    }

    [RelayCommand]
    private void ApplyParams()
    {
        if (IsRunning) return;
        var item = SelectedNode?.Definition;
        if (item is null) return;
        var obj = new JsonObject();
        foreach (var row in ParamRows)
        {
            var text = row.Value.Trim();
            JsonNode? node;
            var original = item.Params[row.Key];
            if (original is JsonValue ov && ov.TryGetValue<string>(out _)) node = JsonValue.Create(text);   // 原值是字符串：保持字符串
            else
            {
                try { node = JsonNode.Parse(text); }
                catch (System.Text.Json.JsonException) { node = JsonValue.Create(text); }
            }
            obj[row.Key] = node;
        }
        item.Params = obj;
        if (int.TryParse(ItemTimeout, out var timeout) && timeout > 0) item.TimeoutMs = timeout;
        Project.ParamOverrides[item.Id] = (JsonObject)obj.DeepClone();
        MarkProjectDirty();
        Info("INFO", $"Updated parameters for {item.Id}");
    }

    [RelayCommand]
    private void ResetParams()
    {
        if (IsRunning) return;
        var item = SelectedNode?.Definition;
        var original = _script?.Items.FirstOrDefault(i => i.Id == item?.Id) ?? SelectedProfile?.FindItem(item?.Id ?? "");
        if (item is null || original is null) return;
        item.Params = (JsonObject)original.Params.DeepClone();
        item.TimeoutMs = original.TimeoutMs;
        Project.ParamOverrides.Remove(item.Id);
        MarkProjectDirty();
        OnSelectedNodeChanged(SelectedNode);
        Info("INFO", $"Restored default parameters for {item.Id}");
    }

    internal void InspectItem(TestNodeViewModel node)
    {
        if (ReferenceEquals(SelectedNode, node)) OnSelectedNodeChanged(node);
        else SelectedNode = node;
    }

    // ============================ 连接管理 ============================


    /// <summary>正常产线模式关闭内置仿真服务使用实机；命令行 --demo 或管理员打开模拟测试时启动单工位仿真器。</summary>
    private async Task ApplySimulationAsync(bool restart = false)
    {
        Project.UseSimulation = IsSimulationActive;
        if (IsSimulationActive)
        {
            if (SelectedProfile is not { } profile) return;
            try
            {
                if (restart && Hub.Simulated) await Hub.StopSimulationAsync();
                if (!Hub.Simulated) await Hub.StartSimulationAsync(profile);
            }
            catch (Exception e)
            {
                Info("ERROR", "Could not start simulator: " + e.Message);
            }
            return;
        }
        if (Hub.Simulated)
        {
            try
            {
                await Hub.StopSimulationAsync();
            }
            catch (Exception e)
            {
                Info("ERROR", "Could not stop simulator: " + e.Message);
            }
        }
    }

    // ============================ 执行控制 ============================

    // “启动”命令见 MainViewModel.Script.cs：执行脚本里勾选的步骤

    private bool CanRunSelection => !IsRunning && !_loading && !IsShuttingDown && (!IsDv || SelectedStation is { Enabled: true });

    private bool CanRunNode(TestNodeViewModel? node) =>
        CanRunSelection && node?.Definition is { } item && item.Executor != TestEngine.ReportExecutorKey;

    public bool CanRunSelectedItem => CanRunNode(SelectedNode);
    public string RunNodeLabel => IsDv
        ? Loc.F("Main.Side.RunThisItemOn", SelectedStation?.DisplayName ?? Loc.T("Main.Side.SelectedStation"))
        : Loc.T("Main.Side.RunThisItem");

    private void RefreshRunNodeCommand()
    {
        RunNodeCommand.NotifyCanExecuteChanged();
        RunTreeNodesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRunSelectedItem));
    }

    partial void OnIsRunningChanged(bool value)
    {
        if (value) AgentRunStarts++;
        StartCommand.NotifyCanExecuteChanged();
        LoadHistoryCommand.NotifyCanExecuteChanged();
        RefreshRunNodeCommand();
        ExportHistoryPdfCommand.NotifyCanExecuteChanged();
        ResetRunningLedCommand.NotifyCanExecuteChanged();
        Monitor.SetPollingContext(SelectedTab == MonitorTabIndex, value);
        SetEthStatusPollingPaused(value);
        SystemSleepGuard.Set(value);
        if (!value) ApplyPendingSimulationOff();
    }

    private bool CanResetRunningLed() => IsRunning;

    /// <summary>测试运行中将所有工位的状态灯告警复位为蓝色（不影响实际 FAIL 计数与最终判定）。</summary>
    [RelayCommand(CanExecute = nameof(CanResetRunningLed))]
    private void ResetRunningLed()
    {
        if (!IsRunning) return;
        HasRunningFailWarning = false;
        foreach (var station in Stations)
            station.ResetRunningLed();
        Info("INFO", "Reset running status LEDs to blue for all stations.");
    }

    /// <summary>右键菜单或参数窗口中的单项运行。</summary>
    [RelayCommand(CanExecute = nameof(CanRunNode))]
    private Task RunNodeAsync(TestNodeViewModel? node)
    {
        if (!CanRunNode(node) || !ConfirmSimulationStart()) return Task.CompletedTask;
        return RunRoundsAsync(RunMode.Selected, [node!.Definition!], 1, TimeSpan.Zero, IsDv ? SelectedStation : null);
    }

    private async Task RunRoundsAsync(RunMode mode, IReadOnlyList<TestItemDefinition> items, int count, TimeSpan durationLimit,
        StationViewModel? stationTarget = null, int startRound = 1)
    {
        var profile = SelectedProfile;
        if (profile is null || IsRunning || _loading || IsShuttingDown || !CanStartWithCurrentPowerState()) return;
        var dv = mode == RunMode.DvPvAuto || stationTarget is not null;
        if (items.Count == 0)
        {
            RunInfoText = Loc.T(dv ? "Run.NoDvSteps" : "Run.NoSelectedSteps");
            Info("WARN", dv ? "No DV/PV steps are available. Test skipped." : "Select at least one step in the test tree.");
            if (dv) OverallText = "SKIP";
            return;
        }
        if (dv && !Stations.Any(s => s.Enabled))
        {
            Info("WARN", "Enable at least one station in Station Overview.");
            SelectedTab = StationTabIndex;
            return;
        }

        var sequence = items.Select(item => item.Clone()).ToList();
        var effectiveStartRound = count > 0 ? Math.Clamp(startRound, 1, count) : Math.Max(1, startRound);
        var plannedRounds = count > 0 ? Math.Max(1, count - effectiveStartRound + 1) : 0;
        IReadOnlyList<TestItemDefinition> repeatSequence = sequence;
        if (mode == RunMode.DvPvAuto && stationTarget is null && _script is { IsFigKeySequence: false } &&
            (plannedRounds != 1 || durationLimit > TimeSpan.Zero))
        {
            var prepareGroup = _cyclePrepareGroupNode?.Title;
            repeatSequence = sequence.Where(item =>
                !string.Equals(item.Group, "Initial", StringComparison.OrdinalIgnoreCase) &&
                (prepareGroup is null || !string.Equals(item.Group, prepareGroup, StringComparison.OrdinalIgnoreCase))).ToList();
            if (repeatSequence.All(ExcelScriptLoader.IsUnavailable))
            {
                Info("INFO", "Only initialization steps are selected. They will run once.");
                count = effectiveStartRound;
                plannedRounds = 1;
                durationLimit = TimeSpan.Zero;
            }
        }
        var runStartedAt = DateTime.Now;
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runCancellation = cancellation;
        _runCompletion = completion;
        var ct = cancellation.Token;
        var modeName = stationTarget is not null ? $"{stationTarget.Name} · {(sequence.Count == 1 ? "Single Item" : "Selected Items")}"
            : dv ? "Six-Station Run" : TestEngine.ModeName(mode, Project.TestKind.ToString());
        var modeLabel = stationTarget is not null
            ? $"{stationTarget.DisplayName} · {Loc.T(sequence.Count == 1 ? "Run.SingleItem" : "Run.SelectedItems")}"
            : dv ? Loc.T("Run.SixModuleParallel") : RunModeLabel(mode, Project.TestKind.ToString());
        var description = $"{modeLabel} · {profile.DisplayName}";
        var looping = plannedRounds != 1 || count == 0 || durationLimit > TimeSpan.Zero || effectiveStartRound > 1;
        var batchId = looping ? Guid.NewGuid() : Guid.Empty;
        var finished = 0;
        var passed = 0;
        var aborted = 0;
        var skipped = 0;
        var partialRounds = 0;
        var partialModules = new HashSet<int>();
        var logSimulated = IsSimulationActive;
        var unsavedRuns = 0;
        IReadOnlyList<RunRecord>? lastRuns = null;
        StationManager.DvBatch? stationBatch = null;
        var elapsed = new Stopwatch();
        var limitReached = false;
        var batchOwnsPower = false;
        void OnRoundStarting() => batchOwnsPower = true;
        var limitReason = (Log: "", Label: "");
        IsRunning = true;
        IsPaused = false;
        CanPause = false;
        OverallText = "Running";
        PassCount = FailCount = WarnCount = StepWarningCount = 0;
        HasRunningFailWarning = false;
        foreach (var station in Stations) station.ResetRunningLed();
        RunInfoText = Loc.F("Run.Preparing", description);
        ExportHistoryPdfCommand.NotifyCanExecuteChanged();
        if (dv && SelectedTab > StationTabIndex) SelectedTab = DefaultTab;
        else if (!dv && SelectedTab > StationTabIndex) SelectedTab = DefaultTab;
        try
        {
            await _ethPollTask.WaitAsync(ct);
            if (stationTarget is not null)
            {
                // 等待加载脚本时正在准备的工位，单项执行只使用选中的工位。
                await _runtimeGate.WaitAsync(ct);
                _runtimeGate.Release();
            }
            else if (dv)
            {
                await ApplyRuntimeAsync(restart: false, startingRun: true);
            }
            ct.ThrowIfCancellationRequested();
            if (IsSingleDut && mode == RunMode.Selected && !sequence.Any(item => item.IsFigKeyStep))
                sequence = AddSingleDutSelectionConnections(profile, sequence);
            var manager = _stationManager;
            if (dv)
            {
                if (manager is null) throw new InvalidOperationException("Station runtime is not ready");
                ApplyStationSteps(sequence);
                if (stationTarget is not null)
                {
                    _runStations = [stationTarget];
                }
                else
                {
                    _runStations = Stations.Where(station => station.Enabled).ToList();
                    if (SelectedStation is not { Enabled: true }) SelectedStation = _runStations[0];
                }
                ApplyInjection(stationTarget);
                // 配置检查放在创建测试数据目录之前：通道冲突等设置错误直接报错，不留下只有表头的空报告
                if (stationTarget is null)
                    manager.ValidateDvRunSetup(profile, Project, sequence);
                if (repeatSequence.Count > 0 && repeatSequence.Count < sequence.Count)
                    stationBatch = manager.BeginDvBatch();
            }

            if (looping)
                Info("INFO", $"Starting loop test. Batch {batchId:N}, start round {effectiveStartRound}, round limit {(count == 0 ? "Unlimited" : count)}, duration limit {(durationLimit == TimeSpan.Zero ? "Unlimited" : $"{durationLimit.TotalMinutes:0.###} min")}");
            elapsed.Start();
            BeginBatchProgress(elapsed, count, durationLimit, sequence.Count, dv, effectiveStartRound);
            var logStations = dv
                ? _runStations.Select(s => new CycleStation(
                    s.Index,
                    ResolveStationDut(s.Index),
                    manager!.Stations.First(r => r.Index == s.Index).Hub)).ToList()
                : new List<CycleStation> { new(0, ResolveStationDut(0), Hub) };
            _activeRunLog = StartNonCycleRunLog(
                logStations,
                _script?.Path ?? Project.ScriptPath ?? "",
                count);
            if (_activeRunLog?.ScriptTrace is { Length: > 0 } scriptTrace)
                Info("INFO", scriptTrace);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // 在派发下一轮之前复查时长，避免界面调度跨过截止时间后再开一轮。
                if (finished > 0 && (plannedRounds > 0 && finished >= plannedRounds || durationLimit > TimeSpan.Zero && elapsed.Elapsed >= durationLimit))
                {
                    limitReached = true;
                    limitReason = plannedRounds > 0 && finished >= plannedRounds
                        ? ("Round limit reached", Loc.T("Run.RoundLimitReached"))
                        : ("Duration limit reached", Loc.T("Run.DurationLimitReached"));
                    break;
                }
                _batchRound = checked(effectiveStartRound + finished);
                _batchSingleDone = 0;
                var cycle = looping ? new TestCycle(batchId, _batchRound, count)
                {
                    DurationLimit = durationLimit > TimeSpan.Zero ? durationLimit : null,
                } : null;
                RunInfoText = $"{(cycle is null ? "" : $"{RoundLabel(cycle)} · ")}{description}";
                if (cycle is not null) Info("INFO", $"Starting loop test{cycle}");
                _activeRunLog?.BeginRound(_batchRound, count, description, elapsed.Elapsed);

                var roundSequence = finished > 0 ? repeatSequence : sequence;
                if (finished == 1 && stationBatch is not null)
                {
                    _batchSteps = roundSequence.Count;
                    ApplyStationSteps(roundSequence, resetBatch: false);
                }
                if (dv)
                    lastRuns = await RunStationsRoundAsync(manager!, profile, roundSequence, ct, cycle, stationTarget, stationBatch, OnRoundStarting);
                else
                {
                    OnRoundStarting();
                    lastRuns = await RunSingleRoundAsync(profile, sequence, mode, ct, cycle);
                }
                if (!dv)
                    foreach (var run in lastRuns) CountFinalResult(run);
                else
                    foreach (var station in _runStations)
                        if (station.Overall == "PARTIAL") partialModules.Add(station.Index);
                if (lastRuns.Count > 0)
                {
                    _lastBatchRuns = lastRuns.ToList();
                    _lastRun = SelectedStation?.LastRun ?? lastRuns[0];
                }
                finished++;
                unsavedRuns += lastRuns.Count(run => !string.IsNullOrEmpty(run.PersistenceError));
                var roundAborted = lastRuns.Any(run => run.Aborted);
                var roundPassed = lastRuns.All(run => run.Overall == "PASS");
                var roundSkipped = lastRuns.All(run => run.Overall == "SKIP");
                var partial = lastRuns.Any(run => run.Overall == "PARTIAL") &&
                    lastRuns.All(run => run.Overall is "PASS" or "PARTIAL" or "SKIP");
                if (roundAborted) aborted++;
                else if (roundPassed) passed++;
                else if (roundSkipped) skipped++;
                else if (partial) partialRounds++;

                if (cycle is not null)
                {
                    var result = roundAborted ? "ABORT" : roundPassed ? "PASS" : roundSkipped ? "SKIP" : partial ? "PARTIAL" : "FAIL";
                    Info(result, $"Loop test{cycle} finished: {result}");
                    _memoryWatchdog.MaybeCompactBetweenRounds();
                }
                ct.ThrowIfCancellationRequested();
                if (roundAborted)
                {
                    if (stationTarget is not null && sequence.Count == 1) limitReached = true;
                    if (looping) Info("WARN", "This round triggered the abort-on-failure policy. The loop test ended early.");
                    break;
                }
                await _ui.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
            }
            OverallText = stationTarget is not null ? lastRuns![0].Overall
                : limitReached && passed == finished ? "PASS"
                : limitReached && partialRounds > 0 && passed + skipped + partialRounds == finished ? "PARTIAL"
                : limitReached && skipped == finished ? "SKIP" : "FAIL";
            _memoryWatchdog.MaybeCompactBetweenRounds(force: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            OverallText = "ABORT";
        }
        catch (Exception e)
        {
            Info("ERROR", $"{modeName} failed to complete: {e.Message}");
            OverallText = "ERROR";
        }
        finally
        {
            if (stationBatch is not null)
            {
                try { await stationBatch.DisposeAsync(); }
                catch (Exception e)
                {
                    Info("ERROR", "Could not clean up the DV/PV batch: " + e.Message);
                    OverallText = "ERROR";
                }
            }
            var savedLogDir = "";
            if (_activeRunLog is { } activeLog)
            {
                try { await DrainRunUiUpdatesAsync(); } catch { }
                _activeRunLog = null;
                savedLogDir = activeLog.Directory;
                try
                {
                    activeLog.Close(CurrentEnvironmentReading);
                    if (savedLogDir.Length > 0) CycleLogDirText = savedLogDir;
                    if (activeLog.LvdsImagesArchived > 0)
                        Info("INFO", $"Archived {activeLog.LvdsImagesArchived} LVDS capture image(s) into the test data folder");
                }
                catch (Exception e)
                {
                    Info("ERROR", "Failed to finalize test data log: " + e.Message);
                }
                // PDF 文档日志放到断电、复位继电器并结束“测试中”状态之后再在后台生成（见本方法末尾）
            }
            if (ct.IsCancellationRequested && lastRuns is null)
            {
                var earlyAborted = PersistEarlyAbortedRuns(profile, dv, mode, runStartedAt, effectiveStartRound, count, stationTarget);
                if (earlyAborted.Count > 0)
                {
                    _lastBatchRuns = earlyAborted;
                    _lastRun = SelectedStation?.LastRun ?? earlyAborted[0];
                }
            }
            try
            {
                var seconds = elapsed.Elapsed.TotalSeconds;
                var duration = Loc.F("Run.ElapsedSeconds", seconds);
                var persistenceNote = unsavedRuns > 0 ? $" · {Loc.F("Status.UnsavedRuns", unsavedRuns)}" : "";
                var logNote = savedLogDir.Length > 0 ? Loc.F("Run.DataDirSuffix", savedLogDir) : "";
                if (looping)
                {
                    var rounds = plannedRounds > 0 ? $"{finished} / {plannedRounds}" : finished.ToString();
                    var failed = finished - passed - aborted - skipped - partialRounds;
                    var partialNote = partialRounds > 0 ? $" · PARTIAL {partialRounds}" : "";
                    RunInfoText = Loc.F("Run.LoopFinishedSummary", rounds, persistenceNote, passed, failed, aborted) +
                                  (skipped > 0 ? Loc.F("Run.SkippedSuffix", skipped) : "") + partialNote + $" · {duration}" +
                                  (limitReason.Label.Length > 0 ? $" · {limitReason.Label}" : "") + logNote;
                    var logSummary = $"Completed {rounds} rounds · PASS {passed} · FAIL {failed} · Aborted {aborted}" +
                                     (skipped > 0 ? $" · Skipped {skipped}" : "") + partialNote + $" · Elapsed {seconds:0.0} s" +
                                     (limitReason.Log.Length > 0 ? $" · {limitReason.Log}" : "") + persistenceNote;
                    Info(OverallText, $"Loop test batch {batchId:N} finished: {OverallText}. {logSummary}");
                }
                else
                {
                    var result = OverallText == "PARTIAL" ? Loc.T("Cycle.Result.PartialMissing")
                        : dv && stationTarget is null && lastRuns is not null
                        ? Loc.F("Run.ModulesPassed", lastRuns.Count(run => run.Overall == "PASS"), lastRuns.Count)
                        : OverallText;
                    var mis = dv ? "" : lastRuns?.FirstOrDefault()?.Mis;
                    RunInfoText = $"{description}{persistenceNote} · {result} · {duration}" + (string.IsNullOrEmpty(mis) ? "" : $" · MIS {mis}") + logNote;
                }
            }
            catch (Exception e)
            {
                Info("ERROR", "Failed to finalize run summary: " + e.Message);
            }
            finally
            {
                try
                {
                    // 单项 / 多选运行（含 DV 单工位选中项）是在已上电的产品上调试，不动电源；
                    // 整批运行与循环测试一致，按台架 power.normalEnd / power.abortEnd 决定结束后是否断电。
                    var normalEnd = !ct.IsCancellationRequested && OverallText != "ERROR" &&
                        lastRuns?.Any(run => run.Aborted) != true;
                    var endState = normalEnd ? _bench.Power.NormalEnd : _bench.Power.AbortEnd;
                    // 收尾策略和结果都写日志：成功关断原来是静默的，事后无法从日志确认中止后是否断电
                    var ownsAutomaticShutdown = mode != RunMode.Selected && batchOwnsPower;
                    if (ownsAutomaticShutdown)
                        Info("INFO", $"{(normalEnd ? "Normal end" : "Abort / error end")} per bench power settings: {endState}");
                    else if (mode != RunMode.Selected)
                        Info("INFO", "The test stopped before starting a round. This batch did not request power-off or relay reset.");
                    if (ownsAutomaticShutdown && (endState.PowerOff || endState.RelaysOff))
                    {
                        var shutdownSucceeded = await FinishAutomaticPowerAsync(endState);
                        if (!shutdownSucceeded)
                        {
                            RunInfoText += Loc.T("Run.HardwareShutdownIncomplete");
                            OverallText = "ERROR";
                            await RecordShutdownFailureAsync(lastRuns);
                        }
                    }
                }
                finally
                {
                    IsRunning = false;
                    IsPaused = false;
                    CanPause = false;
                    ClearActiveRunningStep();
                    try
                    {
                        ClearCurrentSelections();
                        RefreshHistory();
                        ExportHistoryPdfCommand.NotifyCanExecuteChanged();
                        EndBatchProgress(limitReached);
                    }
                    finally
                    {
                        _runCancellation = null;
                        _runCompletion = null;
                        completion.TrySetResult();
                        // 硬件已断电、界面已退出“测试中”：后台生成 PDF 文档日志，不阻塞断电，也不占用下一次测试
                        StartBackgroundPdfExport(savedLogDir, logSimulated, partialModules: partialModules);
                    }
                }
            }
        }
    }

    /// <summary>在引擎尚未产出运行记录即被手动停止时，为本次参与测试的目标落库一条 ABORT 历史记录。</summary>
    private List<RunRecord> PersistEarlyAbortedRuns(
        ProductProfile profile,
        bool dv,
        RunMode mode,
        DateTime started,
        int round,
        int totalRounds,
        StationViewModel? stationTarget)
    {
        var ended = DateTime.Now;
        var saved = new List<RunRecord>();
        var batchId = Guid.NewGuid();
        var cycle = totalRounds > 1 || round > 1 ? new TestCycle(batchId, Math.Max(1, round), Math.Max(0, totalRounds)) : null;

        if (dv)
        {
            var targets = stationTarget is not null
                ? new List<StationViewModel> { stationTarget }
                : (_runStations.Count > 0 ? _runStations : Stations.Where(s => s.Enabled).ToList());
            foreach (var st in targets)
            {
                var run = new RunRecord
                {
                    ProductId = profile.Id,
                    ProductName = profile.DisplayName,
                    Mode = mode,
                    Cycle = cycle,
                    TestKind = nameof(TestKind.DV),
                    Station = st.Name,
                    Operator = Project.Operator,
                    Mis = ResolveStationDut(st.Index),
                    SoftwareVersion = VersionBadgeText,
                    SdkVersion = Project.SdkVersion,
                    Mcm6cVersion = Project.Mcm6cVersion,
                    Simulated = Project.UseSimulation,
                    StartTime = started,
                    EndTime = ended,
                    Aborted = true,
                    Results =
                    [
                        new TestResult
                        {
                            ItemId = "run.aborted",
                            Name = "Operator Stop",
                            Category = TestCategory.DV,
                            Group = "System",
                            Status = TestStatus.Aborted,
                            Message = "Aborted by operator",
                            StartTime = ended,
                        },
                    ],
                };
                try
                {
                    Store.SaveRun(run);
                    run.Persisted = true;
                }
                catch (Exception e)
                {
                    run.PersistenceError = e.Message;
                    Info("ERROR", "Could not save aborted test record: " + e.Message);
                }
                st.LastRun = run;
                saved.Add(run);
            }
        }
        else
        {
            var run = new RunRecord
            {
                ProductId = profile.Id,
                ProductName = profile.DisplayName,
                Mode = mode,
                Cycle = cycle,
                TestKind = Project.TestKind.ToString(),
                Station = "",
                Operator = Project.Operator,
                Mis = ResolveStationDut(0),
                SoftwareVersion = VersionBadgeText,
                SdkVersion = Project.SdkVersion,
                Mcm6cVersion = Project.Mcm6cVersion,
                Simulated = Project.UseSimulation,
                StartTime = started,
                EndTime = ended,
                Aborted = true,
                Results =
                [
                    new TestResult
                    {
                        ItemId = "run.aborted",
                        Name = "Operator Stop",
                        Category = TestCategory.EE,
                        Group = "System",
                        Status = TestStatus.Aborted,
                        Message = "Aborted by operator",
                        StartTime = ended,
                    },
                ],
            };
            try
            {
                Store.SaveRun(run);
                run.Persisted = true;
            }
            catch (Exception e)
            {
                run.PersistenceError = e.Message;
                Info("ERROR", "Could not save aborted test record: " + e.Message);
            }
            saved.Add(run);
        }
        return saved;
    }

    private async Task<IReadOnlyList<RunRecord>> RunSingleRoundAsync(ProductProfile profile,
        IReadOnlyList<TestItemDefinition> items, RunMode mode, CancellationToken ct, TestCycle? cycle)
    {
        foreach (var item in items)
            if (FindSidebarLeafNode(item.Id) is { } node) node.Status = TestStatus.NotRun;
        foreach (var n in Nodes) n.RefreshGroupStatus();
        _cyclePrepareGroupNode?.RefreshGroupStatus();
        Results.Clear();
        SingleTraceRows.Clear();
        _singleTraceRowCounter = 0;
        SelectedResult = null;
        UpdateBatchProgress();
        CanPause = true;
        CaptureSelection();
        Project.Uts.EnsureStationBts();
        Project.Uts.SyncMirrorsFromNiMax();
        FigKeyTestSuite.Core.Comm.Instruments.ScpiSessions.RegisterNiMaxAliases(Project.Uts.NiMaxInstruments);
        Hub.Bench?.ApplyUtsStationBindings(Project.Uts, Project.Stations);
        var project = CreateRunProjectSnapshot();
        try
        {
            var run = await Task.Run(() => Engine.RunAsync(profile, project, items, mode, cancellationToken: ct, cycle: cycle), CancellationToken.None);
            _lastRun = run;
            return [run];
        }
        finally
        {
            await DrainRunUiUpdatesAsync();
            IsPaused = false;
            CanPause = false;
            ClearActiveRunningStep();
            ClearCurrentSelections();
        }
    }

    private void OnItemStarted(TestItemDefinition item)
    {
        if (!IsDv)
            UpdateActiveRunningStep("Module 1", item);
        ClearCurrentSelections();
        if (FindSidebarLeafNode(item.Id) is { } node)
        {
            node.Status = TestStatus.Running;
            node.IsCurrent = true;
            if (node.Parent is not null)
            {
                node.Parent.IsExpanded = true;
                node.Parent.IsCurrent = true;
                SidebarGroupActivated?.Invoke(node.Parent);
            }
            RefreshLeafGroups(node);
        }
    }

    private void OnItemFinished(TestItemDefinition item, TestResult result)
    {
        if (result.Status != TestStatus.Aborted) _batchSingleDone++;
        if (result.Status is TestStatus.Fail or TestStatus.Error) HasRunningFailWarning = true;
        UpdateBatchProgress();
        if (FindSidebarLeafNode(item.Id) is { } node)
        {
            node.Status = result.Status;
            RefreshLeafGroups(node);
        }
        var row = new ResultRow { Index = Results.Count + 1, Result = result };
        if (Results.Count >= StationViewModel.MaxResultRows) Results.RemoveAt(0);
        Results.Add(row);
        UpdateLiveTelemetryFromResult(result);
        Monitor.RecordTestResult(0, item, result, EffectiveTraceVolt(), EffectiveTraceTempC());
        var round = Math.Max(1, _batchRound);
        if (!IsDv) _activeRunLog?.RecordItem(0, item, result, round, CurrentEnvironmentReading(0));
        var expanded = MeasurementTraceRow.ExpandWithRound(_singleTraceRowCounter + 1, round, result,
            EffectiveTraceVolt(), EffectiveTraceTempC(), EffectiveTraceHumidity(), _latestCoolingTempC, _latestCoolingFlow, row);
        _singleTraceRowCounter += expanded.Count;
        var singleOverflow = SingleTraceRows.Count + expanded.Count - StationViewModel.MaxTraceRows;
        if (singleOverflow > 0)
        {
            var drop = Math.Min(SingleTraceRows.Count, singleOverflow + 200);
            for (var d = 0; d < drop; d++) SingleTraceRows.RemoveAt(0);
        }
        foreach (var trace in expanded)
            SingleTraceRows.Add(trace);
        _ = PollLiveTelemetryAsync();
        if (SelectedResult is null) SelectedResult = row;
    }

    /// <summary>单机模式：每轮结束按整轮结果计入一次 PASS / FAIL / WARN（ABORT 不计）。</summary>
    private void CountFinalResult(RunRecord run)
    {
        switch (run.Aborted ? "ABORT" : run.Overall)
        {
            case "PASS": PassCount++; break;
            case "FAIL" or "ERROR": FailCount++; break;
            case "ABORT" or null or "": break;
            default: WarnCount++; break;
        }
    }

    [RelayCommand]
    private void PauseResume()
    {
        if (!IsRunning) return;
        if (Engine.IsPaused) { Engine.Resume(); IsPaused = Engine.IsPaused; }
        else if (Engine.Pause()) IsPaused = true;
    }

    [RelayCommand]
    private void Stop()
    {
        if (_runCancellation is not { IsCancellationRequested: false }) return;
        var confirm = MessageBox.Show(
            "确认停止当前测试？停止后将中断当前运行并关闭电源输出。",
            "确认停止测试",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        StopCore();
    }

    private void StopCore()
    {
        if (_runCancellation is not { IsCancellationRequested: false } cancellation) return;
        CanPause = false;
        _batchClock?.Stop();
        RunInfoText = Loc.T("Run.Aborting");
        Info("WARN", "Operator requested a test abort");
        cancellation.Cancel();
    }

    // ============================ 日志 / 报告 / 历史 ============================

    private void OnLogBatchAppended() => LogsFlushed?.Invoke();

    private void Info(string level, string message)
    {
        var entry = new LogEntry(DateTime.Now, "", level, message);
        _fileLogger.Write(entry);
        _uiLogBuffer.Enqueue(entry);
    }

    [RelayCommand]
    private void ClearLog() => _uiLogBuffer.Clear();

    [RelayCommand]
    private void OpenExecutionLogDir()
    {
        var logsDir = Path.Combine(DataDir, "logs");
        try
        {
            Directory.CreateDirectory(logsDir);
            var todayLog = Path.Combine(logsDir, $"{DateTime.Now:yyyyMMdd}.log");
            var targetFile = File.Exists(todayLog)
                ? todayLog
                : Directory.EnumerateFiles(logsDir, "*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            if (!string.IsNullOrEmpty(targetFile) && File.Exists(targetFile))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = true });
                return;
            }
            OpenDirectoryInExplorer(logsDir, "application log folder");
        }
        catch (Exception e)
        {
            Info("WARN", $"Failed to open application log folder ({logsDir}): {e.Message}");
        }
    }

    private bool CanExport() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportHistoryPdfAsync()
    {
        if (IsRunning) return;
        if (SelectedHistory is null)
        {
            MessageBox.Show(Loc.T("Report.SelectHistoryFirst"), Loc.T("Report.ExportTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var loaded = Store.LoadRun(SelectedHistory.RunId);
        if (loaded is null) return;
        var outputDir = ReportService.ResolveDirectory(Project.ReportDirectory);
        await ExportRunRecordsAsync([loaded], outputDir, pdf: true, excel: false);
    }

    private async Task ExportRunRecordsAsync(IReadOnlyList<RunRecord> runs, string outputDir, bool pdf, bool excel)
    {
        try
        {
            var files = await Task.Run(() =>
            {
                var exported = new List<string>();
                foreach (var run in runs)
                    exported.AddRange(ReportService.Export(run, outputDir, pdf, excel));
                return exported;
            });
            NotifyExportSuccess(files, outputDir);
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not export report: " + e.Message);
            MessageBox.Show(Loc.F("Report.ExportFailedBody", e.Message), Loc.T("Report.ExportTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void NotifyExportSuccess(IReadOnlyList<string> files, string outputDir)
    {
        if (files.Count == 0)
        {
            Info("WARN", "Select at least one report format in Project Settings.");
            return;
        }
        foreach (var f in files) Info("INFO", "Report exported: " + f);
        RunInfoText = $"Report exported ({files.Count}): {Path.GetFileName(files[0])}";
        var preview = string.Join("\n", files.Take(8).Select(Path.GetFileName));
        if (files.Count > 8) preview += $"\n... (+{files.Count - 8})";
        var open = MessageBox.Show(
            Loc.F("Report.ExportSuccessBody", files.Count, outputDir, preview),
            Loc.T("Report.ExportTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Information,
            MessageBoxResult.Yes);
        if (open == MessageBoxResult.Yes)
            OpenDirectoryInExplorer(outputDir, "report folder");
    }

    private TestProject CreateRunProjectSnapshot()
    {
        var project = Project.Clone();
        // 现场工程默认沿用按测试项汇总的日志，需独立工位报告的工程可显式启用。
        if (!project.ExportStationReports)
        {
            project.ReportPdf = false;
            project.ReportExcel = false;
        }
        if (_activeRunLog is { } activeLog)
            project.ReportDirectory = Path.Combine(activeLog.Directory, "Reports");
        return project;
    }

    private void OpenDirectoryInExplorer(string directory, string label)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        }
        catch (Exception e) { Info("ERROR", $"Could not open {label}: " + e.Message); }
    }

    [RelayCommand]
    private void OpenReportDir() => OpenDirectoryInExplorer(ReportService.ResolveDirectory(Project.ReportDirectory), "report folder");

    [RelayCommand]
    private void BrowseReportDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.T("Main.Dlg.ReportDirTitle"),
            InitialDirectory = Directory.Exists(ReportDirectory) ? ReportDirectory : ReportService.ResolveDirectory(null)
        };
        if (dialog.ShowDialog() == true) ReportDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void RefreshHistory()
    {
        try
        {
            History.Clear();
            foreach (var r in Store.ListRuns()) History.Add(r);
        }
        catch (Exception e) { Info("ERROR", "Could not load test history: " + e.Message); }
    }

    [RelayCommand] private void ReturnToHistory() => SelectedTab = HistoryTabIndex;

    [RelayCommand(CanExecute = nameof(CanViewHistory))]
    private void LoadHistory()
    {
        if (SelectedHistory is null || IsRunning) return;
        var run = Store.LoadRun(SelectedHistory.RunId);
        if (run is null) return;
        // 历史明细单独展示，避免覆盖当前批次、工位选中项和导出对象。
        HistoryDetails = run.Results.Select((result, i) => new ResultRow { Index = i + 1, Result = result }).ToList();
        SelectedHistoryResult = HistoryDetails.FirstOrDefault(row => row.Status is TestStatus.Fail or TestStatus.Error)
            ?? HistoryDetails.FirstOrDefault();
        var source = Loc.T(run.Simulated ? "Sim.Badge" : "Main.History.Hardware");
        HistoryDetailTitle = $"{source} · {run.StartTime:yyyy-MM-dd HH:mm:ss} · {run.ProductName} · {RunModeLabel(run.Mode, run.TestKind)}" +
            (string.IsNullOrEmpty(run.Station) ? "" : $" · {run.Station}") +
            (run.Cycle is null ? "" : $" · {RoundLabel(run.Cycle)}") +
            $" · {SelectedHistory.VerdictDisplay}  (PASS {run.PassCount} / FAIL {run.FailCount} / WARN {run.WarnCount})" +
            (run.Omitted is null ? "" : Loc.F("Main.History.Retained", run.Results.Count, run.TotalCount));
        SelectedTab = ResultsTabIndex;
    }

    private bool CanViewHistory() => !IsRunning && SelectedHistory is not null;

    partial void OnSelectedHistoryChanged(RunSummary? value) => LoadHistoryCommand.NotifyCanExecuteChanged();

    // ============================ 工程设置绑定 ============================

    public string ProductDescription => SelectedProfile?.Description ?? "";

    public string DiagSummary
    {
        get
        {
            var d = SelectedProfile?.Diag;
            if (d is null) return "";
            return $"Transport {d.Transport}    ECU {d.EcuIp}:{d.Port} (VLAN {d.VlanId})    Tester 0x{d.TesterAddress:X4} -> ECU 0x{d.EcuAddress:X4}, Functional 0x{d.FunctionalAddress:X4}\n" +
                   $"P2 {d.P2ClientMs} ms / P2* {d.P2StarClientMs} ms    TesterPresent {d.TesterPresentIntervalMs} ms    Boot Wait {d.BootTimeoutSec} s    DTC Mask 0x{d.DtcStatusMask:X2}    Fault Routine RID 0x{d.FaultRoutineId:X4}\n" +
                   Loc.T("Main.DiagSummaryNote");
        }
    }

    public string OperatorName
    {
        get => Project.Operator;
        set
        {
            var next = value ?? "";
            if (Project.Operator == next) return;
            Project.Operator = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }

    public bool UseSimulation
    {
        get => IsSimulationActive && Project.UseSimulation;
        set
        {
            Project.UseSimulation = IsSimulationActive && value;
            OnPropertyChanged();
        }
    }

    public string AgentIp
    {
        get => Project.AgentIp;
        set { var next = value ?? ""; if (Project.AgentIp == next) return; Project.AgentIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string AgentPortText
    {
        get => Project.AgentPort > 0 ? Project.AgentPort.ToString() : "";
        set
        {
            var next = int.TryParse(value, out var p) ? p : 0;
            if (Project.AgentPort == next) { OnPropertyChanged(); return; }
            Project.AgentPort = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public string EcuIp
    {
        get => Project.EcuIp;
        set { var next = value ?? ""; if (Project.EcuIp == next) return; Project.EcuIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string AgentIpHint => Loc.F("Cfg.Hint.DefaultEndpoint", $"{SelectedProfile?.Agent.Ip}:{SelectedProfile?.Agent.Port}");
    public string EcuIpHint => Loc.F("Cfg.Hint.DefaultEndpoint", SelectedProfile?.Diag.EcuIp ?? "");

    public bool EeAbortOnFail
    {
        get => Project.EePolicy == FailPolicy.Abort;
        set { var next = value ? FailPolicy.Abort : FailPolicy.Skip; if (Project.EePolicy == next) return; Project.EePolicy = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public bool PtAbortOnFail
    {
        get => Project.PtPolicy == FailPolicy.Abort;
        set { var next = value ? FailPolicy.Abort : FailPolicy.Skip; if (Project.PtPolicy == next) return; Project.PtPolicy = next; OnPropertyChanged(); MarkProjectDirty(); }
    }

    public string ReportDirectory
    {
        get => Project.ReportDirectory;
        set { var next = value ?? ""; if (Project.ReportDirectory == next) return; Project.ReportDirectory = next; OnPropertyChanged(); OnPropertyChanged(nameof(ReportDirectoryHint)); OnPropertyChanged(nameof(TestLogDir)); MarkProjectDirty(); }
    }
    public string ReportDirectoryHint => Loc.F("Cfg.Hint.CurrentDir", ReportService.GetDirectoryPath(Project.ReportDirectory));
    public bool ReportPdf { get => Project.ReportPdf; set { if (Project.ReportPdf == value) return; Project.ReportPdf = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public bool ReportExcel { get => Project.ReportExcel; set { if (Project.ReportExcel == value) return; Project.ReportExcel = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public string SdkVersion { get => Project.SdkVersion; set { var next = value ?? ""; if (Project.SdkVersion == next) return; Project.SdkVersion = next; OnPropertyChanged(); OnPropertyChanged(nameof(VersionBadgeText)); MarkProjectDirty(); } }
    public string Mcm6cVersion { get => Project.Mcm6cVersion; set { var next = value ?? ""; if (Project.Mcm6cVersion == next) return; Project.Mcm6cVersion = next; OnPropertyChanged(); MarkProjectDirty(); } }

    private string Master(string key) => Project.MasterFile.TryGetValue(key, out var v) ? v : "";
    private void SetMaster(string key, string value, string property)
    {
        var next = (value ?? "").Trim();
        Project.MasterFile.TryGetValue(key, out var current);
        if (next.Length == 0)
        {
            if (current is null) { OnPropertyChanged(property); return; }
            Project.MasterFile.Remove(key);
        }
        else
        {
            if (current == next) { OnPropertyChanged(property); return; }
            Project.MasterFile[key] = next;
        }
        OnPropertyChanged(property);
        MarkProjectDirty();
    }
    public string MasterF180 { get => Master("F180"); set => SetMaster("F180", value, nameof(MasterF180)); }
    public string MasterF189 { get => Master("F189"); set => SetMaster("F189", value, nameof(MasterF189)); }
    public string Master0322 { get => Master("0322"); set => SetMaster("0322", value, nameof(Master0322)); }

    public string AllowedDtcText
    {
        get => string.Join(", ", Project.AllowedDtcs.Count > 0 ? Project.AllowedDtcs : SelectedProfile?.AllowedDtcs ?? new List<string>());
        set
        {
            var next = value.Split(new[] { ',', ';', ' ', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (Project.AllowedDtcs.SequenceEqual(next, StringComparer.Ordinal)) { OnPropertyChanged(); return; }
            Project.AllowedDtcs = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }

    public bool InstrumentsEnabled { get => Project.Instruments.Enabled; set { if (Project.Instruments.Enabled == value) return; Project.Instruments.Enabled = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public double? ManualVoltageV
    {
        get => Project.Instruments.ManualVoltageV;
        set
        {
            if (Project.Instruments.ManualVoltageV == value) return;
            Project.Instruments.ManualVoltageV = value;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public double? ManualCurrentLimitA
    {
        get => Project.Instruments.ManualCurrentLimitA;
        set
        {
            if (Project.Instruments.ManualCurrentLimitA == value) return;
            Project.Instruments.ManualCurrentLimitA = value;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public string PowerSupplyAddress { get => Project.Instruments.PowerSupplyAddress; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyAddress == next) return; Project.Instruments.PowerSupplyAddress = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string PowerSupplyReadCurrentCommand { get => Project.Instruments.PowerSupplyReadCurrentCommand; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyReadCurrentCommand == next) return; Project.Instruments.PowerSupplyReadCurrentCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string PowerSupplyReadVoltageCommand { get => Project.Instruments.PowerSupplyReadVoltageCommand; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyReadVoltageCommand == next) return; Project.Instruments.PowerSupplyReadVoltageCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string MeterAddress { get => Project.Instruments.MeterAddress; set { var next = value ?? ""; if (Project.Instruments.MeterAddress == next) return; Project.Instruments.MeterAddress = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string MeterQueryCommand { get => Project.Instruments.MeterQueryCommand; set { var next = value ?? ""; if (Project.Instruments.MeterQueryCommand == next) return; Project.Instruments.MeterQueryCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }

    // 仿真故障注入（仅仿真模式有效，用于演示 FAIL 判定）
    private bool _injectVoltage, _injectTemperature, _injectDtc, _injectBoot, _injectFault;
    public bool InjectVoltage { get => _injectVoltage; set { _injectVoltage = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectTemperature { get => _injectTemperature; set { _injectTemperature = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectDtc { get => _injectDtc; set { _injectDtc = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectBoot { get => _injectBoot; set { _injectBoot = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectFault { get => _injectFault; set { _injectFault = value; OnPropertyChanged(); ApplyInjection(); } }

    private void ApplyInjection(StationViewModel? station = null)
    {
        if (IsDv)
        {
            // DV 类型：只注入到选中的工位，便于演示“个别工位 FAIL、其余 PASS”
            if (_stationManager is null) return;
            foreach (var runtime in _stationManager.Stations)
                SetInjection(runtime.Hub.SimEcu?.Injection, runtime.Index == (station ?? SelectedStation)?.Index);
            return;
        }
        SetInjection(Hub.SimEcu?.Injection, true);
    }

    public Task BeginOrGetShutdownTask()
    {
        if (_shutdownWorkTask is { IsCompleted: false } existing)
            return existing;
        if (_shutdownCompleted)
            return Task.CompletedTask;

        IsShuttingDown = true;
        _shutdownWorkTask = ExecuteShutdownCoreAsync();
        return _shutdownWorkTask;
    }

    public void ResetShutdownIfIncomplete()
    {
        if (_shutdownCompleted) return;
        if (_shutdownWorkTask is { IsCompleted: false }) return;
        IsShuttingDown = false;
        _shutdownWorkTask = null;
    }

    public void FinalizeShutdownLogs()
    {
        _uiLogBuffer.Dispose();
        _fileLogger.Dispose();
        _shutdownCompleted = true;
    }

    internal bool FlushSoakLogs() => _fileLogger.Flush(TimeSpan.FromSeconds(15)) && _fileLogger.DroppedEntries == 0;

    private async Task ExecuteShutdownCoreAsync()
    {
        // 先等待在途测试完成安全中止与硬件断电，并确认电源/继电器关断成功后再销毁后台监控与设备连接，
        // 避免关断失败或 10s 等待超时返回主界面时进入半销毁状态或静默退场。
        await _shutdownTracker.EnsureHardwareShutdownBeforeExitAsync(
            _runCompletion?.Task,
            StopCore,
            async pending =>
            {
                try
                {
                    if (IsSimulationActive || pending.Targets is null)
                    {
                        Info("ERROR", Loc.T("Run.PendingHardwareShutdown"));
                        return false;
                    }
                    return await pending.Targets.RetryAsync(pending, Info);
                }
                catch (Exception ex)
                {
                    Info("ERROR", "Hardware shutdown retry failed: " + ex.Message);
                    return false;
                }
            },
            status => RunInfoText = status);
        // 硬件已断电：再等后台 PDF 文档日志写完，避免退出时留下半成品
        await WaitForPdfExportsAsync(TimeSpan.FromMinutes(3));
        _memoryWatchdog.Dispose();
        StopEthStatusPolling();
        await _ethPollTask;
        StopTempPolling();
        ScriptLabViewExecutor.TsnTrafficReported -= OnTsnTrafficReported;
        Loc.LanguageChanged -= OnLanguageChanged;
        Monitor.Stop();
        _cycleTimer?.Stop();
        RunInfoText = Loc.T("App.ExitingReleasing");
        await ReleaseStationsAsync();
        await Hub.DisposeAsync();
        DisposeManualRelays();
        FigKeyTestSuite.Core.Scripts.ScriptLabViewExecutor.ClearAllSleepQuiet();
        FigKeyTestSuite.Core.Comm.Instruments.ScpiSessions.CloseAllVisaSessions();
        FigKeyTestSuite.Core.Comm.Rsu.NativeWorkerHost.ShutdownAllWorkers();
        RunInfoText = Loc.T("App.ExitingReleased");
    }

    public async Task ShutdownAsync()
    {
        await BeginOrGetShutdownTask();
        FinalizeShutdownLogs();
    }
}

