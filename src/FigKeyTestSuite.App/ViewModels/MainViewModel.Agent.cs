using System.Globalization;
using System.IO;
using FigKeyTestSuite.Core.Comm.Rsu;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Mcp;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.App.ViewModels;

/// <summary>
/// AI 接口（MCP）读取状态、操作软件的入口。全部方法都在界面线程上调用（由 AppMcpTools 切到界面线程）。
/// 操作类方法与界面按钮走同一套命令和检查；不能执行时抛出 <see cref="McpToolException"/>，原因原样返回给 AI。
/// </summary>
public partial class MainViewModel
{
    /// <summary>AI 接口宿主（App 启动时创建）。AI 接口窗口通过它修改设置、查看调用记录。</summary>
    internal FigKeyTestSuite.App.Agent.AppMcpHost? McpHost { get; set; }

    private const int MaxAgentTextLength = 2000;

    /// <summary>测试开始运行的次数（IsRunning 变为 true 时加一）。AI 启动测试后用它判断这次是否真的开始了。</summary>
    internal int AgentRunStarts { get; private set; }

    /// <summary>AI 接口写软件日志（线程安全）。</summary>
    internal void AgentLog(string level, string message) => Info(level, message);

    internal static string AgentTabName(int tab) => tab switch
    {
        >= 0 and <= 5 => $"module{tab + 1}",
        StationTabIndex => "stations",
        MonitorTabIndex => "monitor",
        ResultsTabIndex => "results",
        LogTabIndex => "log",
        HistoryTabIndex => "history",
        CycleTabIndex => "cycle",
        _ => tab.ToString(CultureInfo.InvariantCulture),
    };

    internal static int? AgentParseTab(string name)
    {
        var key = name.Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "");
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index is >= 0 and <= CycleTabIndex)
            return index;
        if (key.StartsWith("module", StringComparison.Ordinal) && int.TryParse(key["module".Length..], out var module) && module is >= 1 and <= 6)
            return module - 1;
        return key switch
        {
            "stations" or "overview" or "sixstation" => StationTabIndex,
            "monitor" or "waveform" => MonitorTabIndex,
            "results" or "result" => ResultsTabIndex,
            "log" or "logs" => LogTabIndex,
            "history" => HistoryTabIndex,
            "cycle" or "power" => CycleTabIndex,
            _ => null,
        };
    }

    private static string AgentTrim(string? text, int max = MaxAgentTextLength) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    // ============================ 读取 ============================

    internal object AgentStatus() => new
    {
        app = new
        {
            name = App.DisplayName,
            version = SoftwareVersionBadge,
            processId = Environment.ProcessId,
            windowTitle = WindowTitle,
            language = FigKeyTestSuite.App.Localization.Loc.Instance.CurrentCode,
        },
        project = new
        {
            path = ProjectPath,
            dirty = IsProjectDirty,
            testKind = Project.TestKind.ToString(),
            product = SelectedProfile?.DisplayName,
            multiStation = IsDv,
        },
        script = new
        {
            loaded = HasLoadedScript,
            name = _script?.Name,
            path = _script?.Path,
            pendingPath = HasLoadedScript ? null : _pendingScriptPath,
            groups = _script?.Groups.Count,
            steps = _script?.Items.Count,
            checkedSteps = CheckedItems().Count,
            lastError = AgentTrim(LastScriptError),
        },
        cycle = new
        {
            loaded = HasCycle,
            name = CycleName,
            path = Project.CycleScriptPath,
            running = IsCycleRunning,
            round = CycleRoundText,
            phase = CyclePhaseText,
            voltage = CycleVoltageText,
            remaining = CycleRemainingText,
            item = CycleItemText,
            summary = CycleSummaryText,
            logDir = CycleLogDirText,
            lastError = AgentTrim(LastCycleError),
        },
        run = new
        {
            running = IsRunning,
            paused = IsPaused,
            canPause = CanPause,
            shuttingDown = IsShuttingDown,
            loading = _loading,
            overall = OverallText,
            status = BottomStatusText,
            info = RunInfoText,
            currentModule = ActiveRunningModule,
            currentItem = CurrentItemText,
            progress = BatchPercentText,
            progressText = BatchProgressText,
            stepCounter = CurrentStepCounterText,
            testStart = TestStartText,
            estimatedEnd = EstimatedEndText,
            passCount = PassCount,
            failCount = FailCount,
            warnCount = WarnCount,
            stepWarnings = StepWarningCount,
            rounds = LoopCountText,
            durationMinutes = HasCycle || UsesIoWorkSleepWithoutPowerConfig ? null : LoopDurationText,
            startCycle = CycleStartText,
            pendingHardwareShutdown = !IsSimulationActive && _shutdownTracker.HasPendingFailure,
        },
        telemetry = new
        {
            volt = LiveVoltText,
            curr = LiveCurrText,
            temp = LiveTempText,
            maxTemp = LiveMaxTempText,
            chamberTemp = LiveChamberTempText,
            humidity = LiveHumidityText,
            coolingTemp = LiveCoolingTempText,
            coolingFlow = LiveCoolingFlowText,
        },
        mode = new
        {
            simulation = IsSimulationActive,
            simulationSwitch = SimulationModeEnabled,
            cliDemo = AllowCliSimulation,
            stations = Stations.Count,
            enabledStations = Stations.Count(s => s.Enabled),
        },
        user = new { id = CurrentUserId, role = CurrentUserRole, admin = AdminSession.IsAuthenticated },
        ui = new { selectedTab = SelectedTab, selectedTabName = AgentTabName(SelectedTab), selectedStation = SelectedStation?.Index + 1 },
        paths = new
        {
            dataDir = DataDir,
            appLogDir = Path.Combine(DataDir, "logs"),
            testLogDir = TestLogDir,
            reportDir = Project.ReportDirectory,
            benchPath = BenchPath,
            scriptsDir = ScriptsDir,
        },
    };

    internal object AgentStations() => new
    {
        multiStation = IsDv,
        singleDut = IsDv ? null : new
        {
            ecu = new { connected = Hub.EcuConnected, endpoint = Hub.EcuEndpoint },
            agent = new { connected = Hub.AgentConnected, endpoint = Hub.AgentEndpoint, version = Hub.Agent.Version },
            results = Results.Count,
            failed = Results.Where(r => r.Status is TestStatus.Fail or TestStatus.Error).TakeLast(10)
                .Select(r => new { r.ItemId, r.Name, status = r.Status.ToString(), message = AgentTrim(r.Message, 300) }).ToList(),
        },
        stations = Stations.Select(s => new
        {
            module = s.Index + 1,
            name = s.DisplayName,
            enabled = s.Enabled,
            busy = s.IsBusy,
            currentStep = s.CurrentStep,
            done = s.Done,
            total = s.Total,
            progress = s.BatchPercentText,
            progressText = s.BatchProgressText,
            overall = s.Overall,
            overallLabel = s.OverallLabel,
            led = s.ModuleTabStatus.ToString(),
            mis = s.Mis,
            counts = new
            {
                pass = s.PassCount, fail = s.FailCount, warn = s.WarnCount,
                roundsPass = s.FinalPassCount, roundsFail = s.FinalFailCount, roundsWarn = s.FinalWarnCount,
            },
            connection = new
            {
                ecuIp = s.EcuIp,
                txIpP7 = s.TxIpEndP7,
                t1VlanIpP8 = s.TxIpEndP8,
                ecu = s.EcuConnected,
                agent = s.AgentConnected,
                t1_1 = new { endpoint = s.EthT1P5Endpoint, online = s.EthT1P5Online },
                t1_2 = new { endpoint = s.EthT1P6Endpoint, online = s.EthT1P6Online },
                tx = new { endpoint = s.EthTxEndpoint, online = s.EthTxOnline },
            },
            latest = new
            {
                volt = s.LatestVolt, temp = s.LatestTemp, cabinetTemp = s.LatestCabinetTemp, currMa = s.LatestCurrMa,
                chamberTemp = s.LatestChamberTemp, humidity = s.LatestHumidity, coolingTemp = s.LatestCoolingTemp, coolingFlow = s.LatestCoolingFlow,
            },
            results = s.Results.Count,
            failed = s.Results.Where(r => r.Status is TestStatus.Fail or TestStatus.Error).TakeLast(10)
                .Select(r => new { r.ItemId, r.Name, status = r.Status.ToString(), message = AgentTrim(r.Message, 300) }).ToList(),
        }).ToList(),
    };

    internal object AgentLogs(int limit, IReadOnlyCollection<string> levels, string? contains, string? station)
    {
        var levelSet = levels.Select(l => l.Trim().ToUpperInvariant()).Where(l => l.Length > 0).ToHashSet();
        var rows = Logs.Where(r =>
                (levelSet.Count == 0 || levelSet.Contains(r.Level.ToUpperInvariant())) &&
                (string.IsNullOrEmpty(contains) ||
                 r.Message.Contains(contains, StringComparison.OrdinalIgnoreCase) ||
                 r.ItemId.Contains(contains, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrEmpty(station) || r.Station.Contains(station, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return new
        {
            totalInView = Logs.Count,
            matched = rows.Count,
            returned = Math.Min(limit, rows.Count),
            note = "界面日志最多保留最近 4000 行，操作员也可能清空过；更早的日志用 read_log_file 读 logs 目录里的按天日志。",
            rows = rows.Skip(Math.Max(0, rows.Count - limit))
                .Select(r => new { time = r.Time, station = r.Station, item = r.ItemId, level = r.Level, message = AgentTrim(r.Message) })
                .ToList(),
        };
    }

    internal static object AgentResultDto(int index, TestResult r, bool includeRaw) => new
    {
        index,
        itemId = r.ItemId,
        name = r.Name,
        group = r.Group,
        status = r.Status.ToString(),
        message = AgentTrim(r.Message),
        start = r.StartTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        durationMs = Math.Round(r.DurationMs),
        measurements = r.Measurements.Take(60).Select(m => new
        {
            name = m.Name,
            value = AgentTrim(m.Value, 500),
            unit = m.Unit,
            min = m.Min,
            max = m.Max,
            expected = m.Expected,
            pass = m.Pass,
        }).ToList(),
        moreMeasurements = r.Measurements.Count > 60 ? r.Measurements.Count - 60 : (int?)null,
        attempts = r.Attempts?.Select(a => new { a.Attempt, a.MaxAttempts, status = a.Status.ToString(), a.DurationMs, message = AgentTrim(a.Message, 300) }).ToList(),
        raw = includeRaw
            ? r.Raw.TakeLast(20).Select(x => new
            {
                time = x.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                channel = x.Channel,
                request = AgentTrim(x.Request, 400),
                response = AgentTrim(x.Response, 400),
                elapsedMs = Math.Round(x.ElapsedMs, 1),
            }).ToList()
            : null,
    };

    internal object AgentResults(int? module, bool onlyFailed, int limit, bool includeRaw)
    {
        IReadOnlyList<ResultRow> source;
        string scope;
        if (module is int m)
        {
            if (m < 1 || m > Stations.Count) throw new McpToolException($"module 超出范围：当前有 {Stations.Count} 个 Module。");
            source = Stations[m - 1].Results;
            scope = Stations[m - 1].DisplayName;
        }
        else if (IsDv && Stations.Count > 0)
        {
            source = Stations.SelectMany(s => s.Results).OrderBy(r => r.Result.StartTime).ToList();
            scope = "all modules";
        }
        else
        {
            source = Results.ToList();
            scope = "single DUT";
        }
        var rows = onlyFailed ? source.Where(r => r.Status is TestStatus.Fail or TestStatus.Error or TestStatus.Warn).ToList() : source.ToList();
        return new
        {
            scope,
            total = source.Count,
            matched = rows.Count,
            counts = source.GroupBy(r => r.Status).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            results = rows.Skip(Math.Max(0, rows.Count - limit)).Select(r => AgentResultDto(r.Index, r.Result, includeRaw)).ToList(),
        };
    }

    internal object AgentScript(bool includeSteps, bool onlyChecked, string? group, int limit)
    {
        var leaves = AllLeaves().Select(l => (Node: l, Aux: false))
            .Concat(AuxLeaves().Select(l => (Node: l, Aux: true)))
            .Where(x => x.Node.Definition is not null)
            .Where(x => !onlyChecked || x.Node.IsChecked == true)
            .Where(x => string.IsNullOrEmpty(group) ||
                        (x.Node.Parent?.Title ?? x.Node.Definition!.Group).Contains(group, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return new
        {
            loaded = HasLoadedScript,
            name = _script?.Name,
            path = _script?.Path,
            productId = _script?.ProductId,
            testKind = _script?.TestKind.ToString(),
            isOriginalWorkbook = _script?.IsOriginalWorkbook,
            groups = Nodes.SelectMany(n => n.Children).Select(g => new
            {
                name = g.Title,
                steps = g.Leaves().Count(),
                @checked = g.Leaves().Count(l => l.IsChecked == true),
                status = g.Status.ToString(),
            }).ToList(),
            auxSheets = _script?.AuxSheets.ToDictionary(kv => kv.Key, kv => kv.Value.Count),
            cyclePrepareSheet = CyclePrepareSheet,
            cycleSleepSheet = CycleSleepSheet,
            warnings = _script?.Warnings.Take(50).ToList(),
            matchedSteps = leaves.Count,
            steps = includeSteps
                ? leaves.Take(limit).Select(x =>
                {
                    var d = x.Node.Definition!;
                    return new
                    {
                        id = d.Id,
                        name = d.Name,
                        group = x.Node.Parent?.Title ?? d.Group,
                        aux = x.Aux ? true : (bool?)null,
                        @checked = x.Node.IsChecked == true,
                        status = x.Node.Status.ToString(),
                        executor = d.Executor,
                        command = AgentTrim(d.Command, 300),
                        timeoutMs = d.TimeoutMs,
                        abortOnFail = d.AbortOnFail ? true : (bool?)null,
                        warnOnly = d.WarnOnly ? true : (bool?)null,
                        unavailable = ExcelScriptLoader.IsUnavailable(d) ? true : (bool?)null,
                        limits = d.Limits.Count == 0 ? null : d.Limits.Select(c => new { field = c.Field, label = c.Label, min = c.Min, max = c.Max, expect = c.Expect, unit = c.Unit, judge = c.Judge }).ToList(),
                    };
                }).ToList()
                : null,
        };
    }

    internal object AgentHardware()
    {
        object HubInfo(DeviceHub hub) => new
        {
            simulated = hub.Simulated,
            ecu = new { connected = hub.EcuConnected, endpoint = hub.EcuEndpoint },
            agent = new { connected = hub.AgentConnected, endpoint = hub.AgentEndpoint, version = hub.Agent.Version },
            powerSupply = hub.PowerSupply?.GetType().Name,
            currentMeter = hub.CurrentMeter?.GetType().Name,
            unstoppedStep = hub.HasUnstoppedStep ? true : (bool?)null,
        };
        var rsu = ActiveDisplayRsu;
        var relays = rsu.GetNamedRelayStates();
        return new
        {
            singleDut = HubInfo(Hub),
            stations = _stationManager?.Stations.Select(r => new { module = r.Index + 1, hub = HubInfo(r.Hub) }).ToList(),
            rsu = new
            {
                simulated = rsu.Simulated,
                subnet = rsu.SubnetPrefix,
                port = rsu.Port,
                cards = rsu.GetCardPositionsSnapshot(),
                matrixPoints = rsu.GetMatrixMapSnapshot().Count,
                ioPoints = rsu.GetIoMapSnapshot().GroupBy(p => p.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()),
                closedSignals = relays.Where(kv => kv.Value).Select(kv => kv.Key).Take(200).ToList(),
            },
            benchLoadError = string.IsNullOrEmpty(_benchLoadError) ? null : _benchLoadError,
            instrumentsEnabled = Project.Instruments.Enabled,
            powerSupplyAddress = Project.Instruments.PowerSupplyAddress,
            meterAddress = Project.Instruments.MeterAddress,
        };
    }

    // ============================ 操作 ============================

    private void AgentRequireIdle(string action)
    {
        if (IsShuttingDown) throw new McpToolException($"软件正在退出，不能{action}。");
        if (IsRunning) throw new McpToolException($"测试正在运行，不能{action}。先等测试结束或用 stop_test 停止。");
        if (_loading) throw new McpToolException($"正在加载工程或脚本，稍后再{action}。");
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal ||
            System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().Any(w =>
                w.IsVisible && w is Views.UtsManualWindow or Views.UtsConfigWindow or Views.UtsNiMaxWindow) == true)
            throw new McpToolException($"请先结束手动调试或关闭配置、确认窗口，再{action}。");
    }

    private void AgentRequireSimulationConfirmed(bool confirmSimulation)
    {
        if (_simulationModeEnabled && !AllowCliSimulation && !confirmSimulation)
            throw new McpToolException("当前是“模拟测试”模式（结果不是实测数据）。确认要跑模拟测试时，传 confirm_simulation=true 再调用。");
    }

    /// <summary>与点“启动”相同。模拟测试的启动确认由参数 confirm_simulation 代替弹框；实机循环测试的接线确认框仍需现场人员确认。</summary>
    internal Task AgentStartTest(bool confirmSimulation, int? rounds, double? durationMinutes, int? startCycle)
    {
        AgentRequireIdle("启动测试");
        if (!HasLoadedScript) throw new McpToolException("还没有加载测试序列脚本：先用 load_script 加载。");
        AgentRequireSimulationConfirmed(confirmSimulation);
        var cycle = HasCycle || UsesIoWorkSleepWithoutPowerConfig;
        if (cycle && durationMinutes is > 0)
            throw new McpToolException("电源循环和 IO 切换模式不支持 duration_minutes，请使用轮数或停止命令。");
        var countText = rounds?.ToString(CultureInfo.InvariantCulture) ?? LoopCountText;
        var startText = startCycle?.ToString(CultureInfo.InvariantCulture) ?? CycleStartText;
        var minutesText = durationMinutes?.ToString("0.################", CultureInfo.InvariantCulture) ?? LoopDurationText;
        if (!int.TryParse(countText, out var count) || count < 0 || (HasCycle && count == 0))
            throw new McpToolException("轮数无效，电源循环至少需要 1 轮。");
        if (!int.TryParse(startText, out var first) || first < 1 || (count > 0 && first > count))
            throw new McpToolException("起始轮次必须在有效轮数范围内。");
        if (durationMinutes is double d && (!double.IsFinite(d) || d < 0 || d >= TimeSpan.MaxValue.TotalMinutes) ||
            !cycle && (!double.TryParse(minutesText, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                       CultureInfo.InvariantCulture, out var minutes) || !double.IsFinite(minutes) ||
                       minutes < 0 || minutes >= TimeSpan.MaxValue.TotalMinutes || count == 0 && TimeSpan.FromMinutes(minutes) == TimeSpan.Zero))
            throw new McpToolException("时长无效或没有设置轮数和时长限制。");
        var old = (LoopCountText, LoopDurationText, CycleStartText);
        var starts = AgentRunStarts;
        try
        {
            (LoopCountText, LoopDurationText, CycleStartText) = (countText, cycle ? old.LoopDurationText : minutesText, startText);
            Info("WARN", $"[AI/MCP] Test start requested (rounds {countText}, start {startText}, minutes {(cycle ? "N/A" : minutesText)}).");
            return AgentRunWithSimulationConfirmation(confirmSimulation, () => StartCommand.ExecuteAsync(null));
        }
        finally
        {
            // 启动被同步校验拒绝时不保留请求中的临时参数。
            if (AgentRunStarts == starts)
                (LoopCountText, LoopDurationText, CycleStartText) = old;
        }
    }

    private Task AgentRunWithSimulationConfirmation(bool confirmSimulation, Func<Task> start)
    {
        var previous = SimulationStartConfirmation;
        if (confirmSimulation)
            SimulationStartConfirmation = () =>
            {
                Info("WARN", "[AI/MCP] Simulation test start confirmed through the AI interface. Results are not real measurements.");
                return true;
            };
        Task task;
        try
        {
            // 启动确认在命令的同步部分里执行，返回前恢复原来的确认方式
            task = start();
        }
        finally
        {
            SimulationStartConfirmation = previous;
        }
        _ = task.ContinueWith(t => Info("ERROR", $"[AI/MCP] Run failed: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return task;
    }

    /// <summary>与“停止”按钮相同，但不弹确认框（AI 调用时必须给出原因，写进日志）。</summary>
    internal string AgentStopTest(string reason)
    {
        if (_runCancellation is not { IsCancellationRequested: false })
            throw new McpToolException(IsRunning ? "已经在停止中，等待安全收尾完成。" : "当前没有正在运行的测试。");
        Info("WARN", $"[AI/MCP] Test stop requested through the AI interface: {AgentTrim(reason, 300)}");
        StopCore();
        return "已请求停止测试：软件正在中断当前步骤并按收尾流程关闭输出。用 get_status / wait_for_state 查看何时停止完成。";
    }

    internal string AgentPauseResume()
    {
        if (!IsRunning) throw new McpToolException("当前没有正在运行的测试。");
        if (!IsPaused && !CanPause) throw new McpToolException("当前测试阶段不能暂停（循环测试或正在收尾时不支持暂停）。");
        var wasPaused = IsPaused;
        PauseResumeCommand.Execute(null);
        Info("WARN", $"[AI/MCP] Test {(wasPaused ? "resumed" : "paused")} through the AI interface.");
        return IsPaused ? "测试已暂停。" : wasPaused ? "测试已继续。" : "暂停请求未生效（引擎当前不能暂停）。";
    }

    /// <summary>相对路径依次在脚本目录、Test Sequence / Test Power 目录、工程所在目录里找。</summary>
    internal string AgentResolveFile(string path, params string?[] roots)
    {
        var trimmed = path.Trim().Trim('"');
        if (Path.IsPathRooted(trimmed))
            return File.Exists(trimmed) ? Path.GetFullPath(trimmed) : throw new McpToolException($"文件不存在：{trimmed}");
        var candidates = roots.Concat([ScriptsDir, string.IsNullOrEmpty(ProjectPath) ? null : Path.GetDirectoryName(ProjectPath)])
            .Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in candidates)
        {
            var full = Path.GetFullPath(Path.Combine(root!, trimmed));
            if (File.Exists(full)) return full;
        }
        throw new McpToolException($"找不到文件 {trimmed}（相对路径会在脚本目录、Test Sequence / Test Power 目录和工程目录里找）。");
    }

    internal async Task<object> AgentLoadScriptAsync(string path, bool remember)
    {
        AgentRequireIdle("加载脚本");
        var file = AgentResolveFile(path, TestSequenceDir);
        Info("WARN", $"[AI/MCP] Loading test sequence through the AI interface: {file}");
        if (!await LoadScriptAsync(file, remember))
            throw new McpToolException("脚本加载失败：" + AgentTrim(LastScriptError));
        return new { loaded = _script?.Name, path = _script?.Path, groups = _script?.Groups.Count, steps = _script?.Items.Count, checkedSteps = CheckedItems().Count, warnings = _script?.Warnings.Take(20).ToList() };
    }

    internal object AgentLoadCycleScript(string path)
    {
        AgentRequireIdle("加载电源循环脚本");
        var file = AgentResolveFile(path, TestPowerDir);
        Info("WARN", $"[AI/MCP] Loading power cycle table through the AI interface: {file}");
        if (!LoadCycleScript(file))
            throw new McpToolException("电源循环脚本加载失败：" + AgentTrim(LastCycleError));
        return new { loaded = CycleName, path = Project.CycleScriptPath, summary = CycleSummaryText };
    }

    internal async Task<object> AgentLoadProjectAsync(string path, bool discardChanges)
    {
        AgentRequireIdle("打开工程");
        var file = AgentResolveFile(path, Path.Combine(AppContext.BaseDirectory, "projects"));
        if (IsProjectDirty && !discardChanges)
            throw new McpToolException("当前工程有未保存的修改。确认可以放弃这些修改时传 discard_changes=true；否则先让操作员保存。");
        Info("WARN", $"[AI/MCP] Opening project through the AI interface: {file}{(IsProjectDirty ? " (unsaved changes discarded)" : "")}");
        await LoadProjectAsync(file);
        if (string.IsNullOrWhiteSpace(ProjectPath) || !string.Equals(Path.GetFullPath(ProjectPath), file, StringComparison.OrdinalIgnoreCase))
            throw new McpToolException("工程没有打开，原因见软件日志（get_logs level=ERROR）。");
        return new { project = ProjectPath, script = _script?.Name, steps = _script?.Items.Count, cycle = HasCycle ? CycleName : null };
    }

    internal object AgentSelectSteps(string mode, IReadOnlyList<string> ids, bool check)
    {
        AgentRequireIdle("修改勾选");
        if (!HasLoadedScript) throw new McpToolException("还没有加载测试序列脚本。");
        switch (mode.Trim().ToLowerInvariant())
        {
            case "all":
                CheckAllCommand.Execute(null);
                break;
            case "none":
                UncheckAllCommand.Execute(null);
                break;
            case "default":
                CheckDefaultCommand.Execute(null);
                break;
            case "ids":
            case "only":
            {
                if (ids.Count == 0) throw new McpToolException("mode=ids / only 时需要 ids（步骤 ID 或分组名称）。");
                var leaves = AllLeaves().ToList();
                var groups = Nodes.SelectMany(n => n.Children).ToList();
                var targets = new List<TestNodeViewModel>();
                var unknown = new List<string>();
                foreach (var id in ids)
                {
                    var target = leaves.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))
                                 ?? groups.FirstOrDefault(g => string.Equals(g.Title, id, StringComparison.OrdinalIgnoreCase));
                    if (target is not null) targets.Add(target);
                    else unknown.Add(id);
                }
                if (unknown.Count > 0)
                    throw new McpToolException($"找不到这些步骤或分组：{string.Join(", ", unknown.Take(20))}。用 get_script 查看步骤 ID。");
                if (mode.Equals("only", StringComparison.OrdinalIgnoreCase))
                    foreach (var n in Nodes) n.IsChecked = false;
                foreach (var node in targets) node.IsChecked = mode.Equals("only", StringComparison.OrdinalIgnoreCase) || check;
                MarkProjectDirty();
                RefreshSidebarSelectionVisibility();
                if (IsDv) RefreshStationSteps();
                break;
            }
            default:
                throw new McpToolException("mode 只能是 all / none / default / ids / only。");
        }
        Info("INFO", $"[AI/MCP] Step selection changed through the AI interface (mode {mode}, {ids.Count} id(s)).");
        return new { checkedSteps = CheckedItems().Count, totalSteps = AllLeaves().Count() };
    }

    internal object AgentSetStationEnabled(int module, bool enabled)
    {
        AgentRequireIdle("启用 / 停用 Module");
        if (module < 1 || module > Stations.Count) throw new McpToolException($"module 超出范围：当前有 {Stations.Count} 个 Module。");
        Stations[module - 1].Enabled = enabled;
        Info("WARN", $"[AI/MCP] {Stations[module - 1].DisplayName} {(enabled ? "enabled" : "disabled")} through the AI interface.");
        return new { module, enabled = Stations[module - 1].Enabled, enabledModules = Stations.Where(s => s.Enabled).Select(s => s.Index + 1).ToList() };
    }

    internal object AgentShowTab(string tab)
    {
        if (AgentParseTab(tab) is not int index)
            throw new McpToolException("tab 可以是 module1..module6、stations、monitor、results、log、history、cycle 或 0..11。");
        SelectedTab = index;
        return new { selectedTab = SelectedTab, name = AgentTabName(SelectedTab), note = SelectedTab != index ? "单 DUT 模式没有这个 Module 页签，已回到 Module 1。" : null };
    }

    /// <summary>与测试树右键“运行此项”相同：只跑一个步骤（多工位时在指定 Module 上跑）。</summary>
    internal Task AgentRunStep(string id, int? module, bool confirmSimulation)
    {
        AgentRequireIdle("运行单个步骤");
        AgentRequireSimulationConfirmed(confirmSimulation);
        var node = AllLeaves().Concat(AuxLeaves()).FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))
                   ?? throw new McpToolException($"找不到步骤 {id}。用 get_script 查看步骤 ID。");
        if (IsDv)
        {
            if (module is int m)
            {
                if (m < 1 || m > Stations.Count) throw new McpToolException($"module 超出范围：当前有 {Stations.Count} 个 Module。");
                if (!Stations[m - 1].Enabled) throw new McpToolException("目标 Module 没有启用。");
                if (node.Definition?.Executor == FigKeyTestSuite.Core.Engine.TestEngine.ReportExecutorKey)
                    throw new McpToolException("报告类步骤不能单独运行。");
                SelectedStation = Stations[m - 1];
            }
            if (SelectedStation is not { Enabled: true }) throw new McpToolException("选中的 Module 没有启用：传 module 指定一个启用的 Module。");
        }
        if (!CanRunNode(node)) throw new McpToolException("这个步骤现在不能单独运行（报告类步骤不能单独运行，或软件正忙）。");
        Info("WARN", $"[AI/MCP] Running single step {node.Id} through the AI interface{(IsDv ? $" on {SelectedStation?.DisplayName}" : "")}.");
        return AgentRunWithSimulationConfirmation(confirmSimulation, () => RunNodeCommand.ExecuteAsync(node));
    }
}
