using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FigKeyTestSuite.App.ViewModels;
using FigKeyTestSuite.App.Views;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.App;

/// <summary>
/// 应用入口。命令行：
///   "FigKey Test Suite.exe" [工程文件.fk]
///   "FigKey Test Suite.exe" --demo dv|ee|emc|run [--script 脚本.xlsx] [--tab N] [--shot 截图.png] [--exit]
///     仿真模式下加载脚本、点一次“启动”并可截图，用于演示 / 冒烟验证。dv / ee / emc 加载对应的默认脚本；
///     --script 加载指定脚本（此时 --demo 取任意值都只表示“启动”）。
///   操作手册截图：--doc-shots 目录（初始化后截首屏，其余截图在演示结束后生成）
///   DV 六工位附加参数：[--station N] 选中第 N 个工位  [--disable 2,5] 禁用工位  [--inject voltage|temp|dtc|boot|fault] 向选中工位注入故障
///   循环测试：--script 原有工作簿.xlsx --cycle 循环表.xlsx [--rounds N] [--interval 秒] [--timescale 倍率]（倍率只在仿真模式下有效）
/// </summary>
public partial class App : Application
{
    public const string DisplayName = "FigKey Test Suite";
    private static readonly object ExceptionLogLock = new();
    private int _showingExceptionDialog;
    private bool _automatedCli;

    /// <summary>本次启动选定的渲染方式，由 MainViewModel 写进软件日志。</summary>
    public static FigKeyTestSuite.Core.Diagnostics.RenderModeSelection.Choice? RenderChoice { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 2 && e.Args[0] == "--native-worker")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var code = await FigKeyTestSuite.Core.Comm.Rsu.NativeWorkerHost.RunAsync(e.Args[1]);
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                RecordAppException("OnStartup.NativeWorker", ex, isTerminating: true);
                Environment.Exit(1);
            }
            return;
        }
        if (e.Args.Length >= 1 && e.Args[0] == "--mcp-stdio")
        {
            // stdio 转接：给只支持 stdio 的 AI 客户端用，转发到本机已运行软件的 AI 接口，不打开窗口
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code;
            try
            {
                code = await RunMcpStdioBridgeAsync(e.Args);
            }
            catch (Exception ex)
            {
                RecordAppException("OnStartup.McpStdio", ex, isTerminating: true);
                code = 1;
            }
            Environment.Exit(code);
            return;
        }
        base.OnStartup(e);
        FigKeyTestSuite.App.Localization.Loc.Instance.LoadSavedLanguage();
        RegisterGlobalExceptionHandlers();

        string? project = null, demo = null, shot = null, inject = null, disable = null, script = null, editor = null, manualShot = null, nimaxShot = null;
        string? docShots = null, render = null;
        string? cycle = null, timeScale = null, rounds = null, interval = null, soakMinutes = null, soakResult = null;
        var midShot = 0.0;
        var tab = -1;
        var station = 0;
        var exit = false;
        for (var i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--demo" when i + 1 < e.Args.Length: demo = e.Args[++i]; break;
                case "--shot" when i + 1 < e.Args.Length: shot = e.Args[++i]; break;
                case "--tab" when i + 1 < e.Args.Length: int.TryParse(e.Args[++i], out tab); break;
                case "--station" when i + 1 < e.Args.Length: int.TryParse(e.Args[++i], out station); break;
                case "--inject" when i + 1 < e.Args.Length: inject = e.Args[++i]; break;
                case "--disable" when i + 1 < e.Args.Length: disable = e.Args[++i]; break;
                case "--script" when i + 1 < e.Args.Length: script = e.Args[++i]; break;
                case "--editor" when i + 1 < e.Args.Length: editor = e.Args[++i]; break;
                case "--manual-shot" when i + 1 < e.Args.Length: manualShot = e.Args[++i]; break;
                case "--doc-shots" when i + 1 < e.Args.Length: docShots = e.Args[++i]; break;
                case "--nimax-shot" when i + 1 < e.Args.Length: nimaxShot = e.Args[++i]; break;
                case "--cycle" when i + 1 < e.Args.Length: cycle = e.Args[++i]; break;
                case "--timescale" when i + 1 < e.Args.Length: timeScale = e.Args[++i]; break;
                case "--rounds" when i + 1 < e.Args.Length: rounds = e.Args[++i]; break;
                case "--interval" when i + 1 < e.Args.Length: interval = e.Args[++i]; break;
                case "--soak-minutes": soakMinutes = i + 1 < e.Args.Length ? e.Args[++i] : ""; break;
                case "--soak-result": soakResult = i + 1 < e.Args.Length ? e.Args[++i] : ""; break;
                case "--midshot" when i + 1 < e.Args.Length: double.TryParse(e.Args[++i], System.Globalization.CultureInfo.InvariantCulture, out midShot); break;
                case "--exit": exit = true; break;
                case FigKeyTestSuite.Core.Diagnostics.RenderModeSelection.CommandLineSwitch when i + 1 < e.Args.Length: render = e.Args[++i]; break;
                default:
                    if (ConfigStore.IsProjectFile(e.Args[i])) project = e.Args[i];
                    break;
            }
        }

        // 必须在第一个窗口创建前设置。原因和切换方法见 RenderModeSelection。
        RenderChoice = FigKeyTestSuite.Core.Diagnostics.RenderModeSelection.Resolve(
            render, Environment.GetEnvironmentVariable(FigKeyTestSuite.Core.Diagnostics.RenderModeSelection.EnvVar));
        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderChoice.SoftwareOnly
            ? System.Windows.Interop.RenderMode.SoftwareOnly
            : System.Windows.Interop.RenderMode.Default;

        TimeSpan? soakDuration = null;
        if (soakMinutes is not null || soakResult is not null)
        {
            if (demo is null || script is null || cycle is null || !exit || string.IsNullOrWhiteSpace(soakResult) ||
                !double.TryParse(soakMinutes, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) ||
                !double.IsFinite(minutes) || minutes <= 0 || minutes > TimeSpan.FromDays(30).TotalMinutes)
            {
                Shutdown(2);
                return;
            }
            soakDuration = TimeSpan.FromMinutes(minutes);
            if (soakDuration <= TimeSpan.Zero)
            {
                Shutdown(2);
                return;
            }
        }

        _automatedCli = exit || demo is not null || shot is not null || editor is not null ||
            manualShot is not null || docShots is not null || nimaxShot is not null;
        // 正常启动且没有指定工程时，默认打开随软件打包的酷翼CCU工程（命令行演示 / 截图保持原样）
        if (project is null && !_automatedCli && File.Exists(MainViewModel.DefaultProjectFile))
            project = MainViewModel.DefaultProjectFile;
        if (demo is not null && FigKeyTestSuite.Core.AppPaths.DataDirOverride is null)
        {
            var simulationDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FigKeyTestSuite-Simulation");
            Environment.SetEnvironmentVariable(FigKeyTestSuite.Core.AppPaths.DataDirEnvVar, simulationDir);
        }
        var vm = new MainViewModel
        {
            // 仅显式传入 --demo 命令行时启用本地仿真模式，正常产线启动始终强制实机硬件模式
            AllowCliSimulation = demo is not null,
            CliCycleDurationLimit = soakDuration,
        };
        var window = new MainWindow(vm)
        {
            SuppressClosePrompts = _automatedCli,
            ShowActivated = docShots is null,
        };
        MainWindow = window;
        window.Show();
        try
        {
            await vm.InitializeAsync(project);
        }
        catch (Exception ex)
        {
            RecordAppException("OnStartup.InitializeAsync", ex);
            if (!_automatedCli)
                MessageBox.Show(window, "Initialization failed:\n" + ex.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
            if (exit) window.Close();
            return;
        }
        await StartMcpHostAsync(vm);

        if (demo is null && shot is null && editor is null && manualShot is null && docShots is null && nimaxShot is null) return;
        try
        {
            if (docShots is not null)
            {
                Directory.CreateDirectory(docShots);
                await Dispatcher.InvokeAsync(
                    () => SaveScreenshot(window, Path.Combine(docShots, "00-first-launch.png")),
                    DispatcherPriority.ApplicationIdle);
            }

            // 演示前先加载脚本：--script 指定的脚本，或对应测试类型的默认脚本
            if (script is not null)
            {
                vm.ManualScriptPath = script;
                if (!await vm.LoadScriptAsync(script) && soakDuration is not null)
                    throw new InvalidDataException("Unable to load the requested soak sequence.");
            }
            else
                switch (demo)
                {
                    case "dv": await vm.SwitchTestKindAsync(TestKind.DV); break;
                    case "emc": await vm.SwitchTestKindAsync(TestKind.EMC); break;
                    case "ee": await vm.SwitchTestKindAsync(TestKind.EE); break;
                }
            // 循环测试：--cycle 循环表.xlsx，仿真验证时用 --timescale 缩短时长；--rounds / --interval 对应界面上的轮数和默认间隔
            if (cycle is not null && !vm.LoadCycleScript(cycle) && soakDuration is not null)
                throw new InvalidDataException("Unable to load the requested soak power table.");
            if (rounds is not null) vm.LoopCountText = rounds;
            if (timeScale is not null) vm.CycleTimeScaleText = timeScale;
            if (interval is not null) vm.CycleIntervalText = interval;
            if (disable is not null)
                foreach (var part in disable.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(part, out var n) && n >= 1 && n <= vm.Stations.Count) vm.Stations[n - 1].Enabled = false;
            if (station >= 1 && station <= vm.Stations.Count) vm.SelectedStation = vm.Stations[station - 1];
            switch (inject)
            {
                case "voltage": vm.InjectVoltage = true; break;
                case "temp": vm.InjectTemperature = true; break;
                case "dtc": vm.InjectDtc = true; break;
                case "boot": vm.InjectBoot = true; break;
                case "fault": vm.InjectFault = true; break;
            }
            // --midshot 秒数：启动后隔这么久先截一张运行中的画面（文件名在 --shot 的基础上加 .running）
            if (demo is not null && shot is not null && midShot > 0)
            {
                var runningShot = Path.ChangeExtension(shot, ".running.png");
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(midShot) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (tab >= 0) vm.SelectedTab = tab;
                    Dispatcher.BeginInvoke(() => SaveScreenshot(window, runningShot), DispatcherPriority.ApplicationIdle);
                };
                timer.Start();
            }
            if (demo is not null) await vm.StartCommand.ExecuteAsync(null);      // 等同于点击“启动”
            if (soakDuration is null && tab >= 0) vm.SelectedTab = tab;
            if (docShots is not null) await SaveDocScreenshotsAsync(window, vm, docShots);
            if (soakDuration is not null) return;
            // --editor 工作表:行号[,行号…]：打开脚本编辑窗口，依次发送这些行；截图时截编辑窗口
            Window target = window;
            if (editor is not null && window.OpenScriptEditor() is { } editorWindow)
            {
                await editorWindow.DemoAsync(editor);
                target = editorWindow;
            }
            if (shot is not null)
            {
                await Task.Delay(tab == MainViewModel.MonitorTabIndex ? 6000 : 800);      // 监控页多等几秒积累曲线数据
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(target, shot);
            }
            if (manualShot is not null)
            {
                Directory.CreateDirectory(manualShot);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(window, Path.Combine(manualShot, "verify_default_main.png"));

                var mw = new FigKeyTestSuite.App.Views.UtsManualWindow(vm) { Owner = window };
                mw.Show();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_default_manual.png"));
                await mw.ExerciseDemoAsync(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_manual_tab1.png"));
                await mw.ExerciseDemoAsync(1);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_manual_tab2.png"));
                mw.Close();

                var dw = new FigKeyTestSuite.App.Views.UtsDebugWindow(vm) { Owner = window };
                dw.Show();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await dw.ExerciseDemoAsync();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(dw, Path.Combine(manualShot, "verify_debug_win.png"));
                dw.Close();

                var cw = new FigKeyTestSuite.App.Views.UtsConfigWindow(vm) { Owner = window };
                cw.Show();
                cw.ExerciseConfigDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_script.png"));
                cw.ExerciseConfigDemo(1);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_sys.png"));
                cw.ExerciseConfigDemo(2);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_can.png"));
                cw.ExerciseConfigDemo(3);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_rf.png"));

                var nw = new FigKeyTestSuite.App.Views.UtsNiMaxWindow(vm) { Owner = cw };
                nw.Show();
                nw.ExerciseDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(nw, Path.Combine(manualShot, "verify_nimax.png"));
                nw.Close();
                cw.Close();
            }
            if (nimaxShot is not null)
            {
                var nw = new FigKeyTestSuite.App.Views.UtsNiMaxWindow(vm) { Owner = window };
                nw.Show();
                nw.ExerciseDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(nw, nimaxShot);
                nw.Close();
            }
        }
        catch (Exception ex)
        {
            RecordAppException("OnStartup.CliDemo", ex);
            if (!_automatedCli)
                MessageBox.Show(window, "CLI demo execution failed:\n" + ex.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (soakDuration is not null)
            {
                var exitCode = 2;
                try
                {
                    var runStatus = vm.RunInfoText;
                    await vm.BeginOrGetShutdownTask();
                    var logsFlushed = vm.FlushSoakLogs();
                    vm.FinalizeShutdownLogs();
                    var summary = vm.LastCycleSummary;
                    var result = new
                    {
                        ProcessId = Environment.ProcessId,
                        DurationRequestedMinutes = soakDuration.Value.TotalMinutes,
                        LogsFlushed = logsFlushed,
                        ApplicationShutdownCompleted = true,
                        Result = summary is null ? null : new
                        {
                            summary.Overall, summary.Error, summary.Aborted, summary.Started, summary.Stopped,
                            summary.DurationLimitReached, summary.RoundsPlanned, summary.RoundsCompleted,
                            summary.TotalPhasesExecuted, summary.PassSteps, summary.FailSteps, summary.WarnSteps, summary.SkipSteps,
                            summary.NotExecutedSteps, summary.UnavailableSteps, summary.IncompletePhases,
                            summary.DataRows, summary.FailRows, summary.BusLogWriteFailures,
                            summary.Stations, summary.LogDirectory,
                        },
                        Status = runStatus,
                    };
                    var destination = Path.GetFullPath(soakResult!);
                    var temporary = destination + ".tmp";
                    File.WriteAllText(temporary, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                    File.Move(temporary, destination, overwrite: true);
                    if (logsFlushed && summary is { Overall: "PASS", FailRows: 0 })
                        exitCode = 0;
                }
                catch (Exception ex)
                {
                    RecordAppException("OnStartup.SoakShutdown", ex);
                }
                window.FinishAutomatedShutdown(exitCode);
            }
            else if (exit) window.Close();
        }
    }

    /// <summary>按 mcp_settings.json 启动 AI 接口（默认关闭）。启动失败只记日志，不影响软件使用。</summary>
    private async Task StartMcpHostAsync(MainViewModel vm)
    {
        try
        {
            var host = new FigKeyTestSuite.App.Agent.AppMcpHost(vm, Dispatcher);
            vm.McpHost = host;
            Exit += (_, _) =>
            {
                try { host.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
                catch (Exception ex) { RecordAppException("Exit.McpHost", ex); }
            };
            await host.StartAsync();
        }
        catch (Exception ex)
        {
            RecordAppException("OnStartup.McpHost", ex);
        }
    }

    /// <summary>
    /// "FigKey Test Suite.exe" --mcp-stdio [--port N]：标准输入输出上的 MCP 转接。
    /// 端口和令牌每条消息都从本机的 mcp_settings.json 重新读取（与软件同一个数据目录，受 FIGKEY_DATA_DIR 影响）。
    /// </summary>
    private static async Task<int> RunMcpStdioBridgeAsync(string[] args)
    {
        int? port = null;
        for (var i = 1; i < args.Length - 1; i++)
            if (args[i] == "--port" && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) &&
                FigKeyTestSuite.Core.Mcp.McpSettings.IsValidPort(p))
                port = p;
        var utf8 = new System.Text.UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        return await FigKeyTestSuite.Core.Mcp.McpStdioBridge.RunAsync(
            input,
            output,
            () => new Uri($"http://127.0.0.1:{port ?? FigKeyTestSuite.Core.Mcp.McpSettings.Load().Port}{FigKeyTestSuite.Core.Mcp.McpServer.Endpoint}"),
            () => FigKeyTestSuite.Core.Mcp.McpSettings.Load().Token,
            CancellationToken.None);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            RecordAppException("DispatcherUnhandledException", args.Exception);
            if (IsFatalException(args.Exception)) return;
            args.Handled = true;
            if (!_automatedCli && Interlocked.CompareExchange(ref _showingExceptionDialog, 1, 0) == 0)
            {
                try
                {
                    MessageBox.Show("An unhandled exception occurred:\n" + args.Exception.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    Volatile.Write(ref _showingExceptionDialog, 0);
                }
            }
            if (Windows.Count == 0)
                Shutdown(1);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            RecordAppException("TaskScheduler.UnobservedTaskException", args.Exception);
            if (!IsFatalException(args.Exception))
                args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            RecordAppException("AppDomain.UnhandledException", args.ExceptionObject as Exception, args.IsTerminating);
        };
    }

    private static bool IsFatalException(Exception? ex)
    {
        if (ex is null) return false;
        if (ex is OutOfMemoryException or StackOverflowException or AccessViolationException
            or AppDomainUnloadedException or BadImageFormatException or InvalidProgramException)
            return true;
        if (ex is AggregateException agg)
            return agg.InnerExceptions.Any(IsFatalException);
        return ex.InnerException is not null && IsFatalException(ex.InnerException);
    }

    private static void RecordAppException(string source, Exception? ex, bool isTerminating = false)
    {
        try
        {
            var dataDir = FigKeyTestSuite.Core.AppPaths.LocalDataDir;
            var logDir = Path.Combine(dataDir, "logs");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, $"app_exceptions_{DateTime.Now:yyyyMMdd}.log");
            var detail = ex is null ? "(non-Exception object)" : $"{ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}";
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}]{(isTerminating ? " [Terminating]" : "")}\n{detail}\n\n";
            lock (ExceptionLogLock)
                File.AppendAllText(logPath, entry);
        }
        catch
        {
            // 日志写入失败时不再二次抛出
        }
    }

    private async Task SaveDocScreenshotsAsync(MainWindow window, MainViewModel vm, string directory)
    {
        await SaveDocMenuAsync(window, window.UserMenuButton, Path.Combine(directory, "02-user-menu.png"));
        await SaveDocMenuAsync(window, window.DisplayMenuButton, Path.Combine(directory, "02-display-menu.png"));
        // Module 1 页签的右键菜单（打开工位调试）
        var previousTab = vm.SelectedTab;
        vm.SelectedTab = 0;
        await SaveDocMenuAsync(window, window.Module1Tab, Path.Combine(directory, "07-module-context-menu.png"));
        vm.SelectedTab = previousTab;

        var login = new UtsUserWindow(vm);
        login.SelectAdminRoleForScreenshot();
        await SaveDocWindowAsync(window, login, Path.Combine(directory, "11-user-login.png"));

        // RSU 机箱可视化控制：仿真机箱上接通几个点位后截图（选中主矩阵卡）
        var chassisContext = vm.CreateRsuChassisContext();
        // 截图不碰实机：台架配置启用了 RSU 时改用一个独立的仿真客户端（否则打开窗口会广播扫描真实机箱）
        var demoRsu = new FigKeyTestSuite.Core.Comm.Rsu.LxiRsuClient(simulated: true);
        var shotContext = new RsuChassisContext
        {
            Rsu = () => chassisContext.Rsu() is { Simulated: true } simRsu ? simRsu : demoRsu,
            IsRunning = chassisContext.IsRunning,
            IsAdmin = () => false,
            // 截图只用仿真 CAN / LIN，不碰本机可能连着的 FKVCI 设备
            IsSimulation = () => true,
            Bench = chassisContext.Bench,
            VciBindings = chassisContext.VciBindings,
            VciStationBindings = chassisContext.VciStationBindings,
            // 截图里 CAN / LIN 页签显示为可编辑；截图流程不会点保存
            ApplyVciStationBindings = _ => null,
        };
        // 负载卡 / DIO / PWM 卡没有 RsuIo.ini 时用示例配置，截图里能看到卡上的脚本信号（只改仿真客户端）
        if (shotContext.Rsu() is { Simulated: true } shotRsu && shotRsu.GetIoMapSnapshot().Count == 0)
            shotRsu.ApplyIoPoints([
                .. FigKeyTestSuite.Core.Comm.Rsu.RsuIoConfig.Example(),
                // AI 信号视图的示例：分压 1/3 的电源电压、电流传感器（0.5 A/V）
                new FigKeyTestSuite.Core.Comm.Rsu.RsuIoPoint("VBAT", 1, "AI45-1", 7, FigKeyTestSuite.Core.Comm.Rsu.RsuIoKind.AiIn, Gain: 3),
                new FigKeyTestSuite.Core.Comm.Rsu.RsuIoPoint("I_Load", 1, "AI45-1", 8, FigKeyTestSuite.Core.Comm.Rsu.RsuIoKind.AiIn, Gain: 0.5, Unit: "A"),
                // AO 信号视图的示例：AO CH8 输出、AI CH9 回读（同名信号回环）
                new FigKeyTestSuite.Core.Comm.Rsu.RsuIoPoint("VSENSE", 1, "AO15-1", 8, FigKeyTestSuite.Core.Comm.Rsu.RsuIoKind.AoOut, AoOn: 2.5, AoOff: 0.5),
                new FigKeyTestSuite.Core.Comm.Rsu.RsuIoPoint("VSENSE", 1, "AI45-1", 9, FigKeyTestSuite.Core.Comm.Rsu.RsuIoKind.AiIn),
            ]);
        var chassis = new UtsRsuChassisWindow(shotContext)
        {
            Owner = window,
            ShowActivated = false,
        };
        try
        {
            chassis.Show();
            await chassis.ExerciseDemoAsync();
            // 渲染客户区（内容 Grid 带外边距，直接渲染 Content 会右移被裁）
            async Task ShotAsync(string file) => await Dispatcher.InvokeAsync(() =>
            {
                if (VisualTreeHelper.GetChild(chassis, 0) is FrameworkElement clientArea)
                    SaveScreenshot(clientArea, Path.Combine(directory, file));
            }, DispatcherPriority.ApplicationIdle);
            await ShotAsync("09-rsu-chassis.png");
            chassis.SelectDemoCard("L2402-1");
            await ShotAsync("09-rsu-chassis-load.png");
            chassis.SelectDemoCard("DIO45-1");
            await ShotAsync("09-rsu-chassis-dio.png");
            chassis.SelectDemoCard("AI45-1");
            await ShotAsync("09-rsu-chassis-ai.png");
            // AI 信号视图在上面，全部通道表在下方
            chassis.SelectDemoCard("AI45-1", scrollToEnd: true);
            await ShotAsync("09-rsu-chassis-ai-channels.png");
            chassis.SelectDemoCard("AO15-1");
            await ShotAsync("09-rsu-chassis-ao.png");
            chassis.SelectDemoVci();
            await ShotAsync("09-rsu-chassis-canlin.png");

            // 矩阵卡配置窗口
            var matrixConfig = new UtsRsuMatrixConfigWindow(shotContext);
            matrixConfig.ExerciseDemo();
            await SaveDocWindowAsync(chassis, matrixConfig, Path.Combine(directory, "09-rsu-matrix-config.png"));

            // IO 卡配置窗口：负载卡、PWM 卡、CAN / LIN 卡页签
            foreach (var (tab, file) in new[] { (0, "09-rsu-io-load.png"), (1, "09-rsu-io-dio.png"), (2, "09-rsu-io-pwm.png"), (3, "09-rsu-io-ai.png"), (4, "09-rsu-io-ao.png"), (5, "09-rsu-io-canlin.png") })
            {
                var ioConfig = new UtsRsuIoConfigWindow(shotContext);
                ioConfig.ExerciseDemo(tab);
                await SaveDocWindowAsync(chassis, ioConfig, Path.Combine(directory, file));
            }

        }
        finally { chassis.Close(); }

        // 中盛继电器 IO 窗口：仿真模块上吸合两路继电器后截图（不打开串口）
        var zsContext = vm.CreateZhongshengIoContext();
        var zsWindow = new UtsZhongshengIoWindow(new ZhongshengIoContext
        {
            Settings = zsContext.Settings,
            IsRunning = zsContext.IsRunning,
            IsAdmin = () => false,
            IsSimulation = () => true,
        });
        zsWindow.ExerciseDemo();
        await SaveDocWindowAsync(window, zsWindow, Path.Combine(directory, "09-zhongsheng-io.png"));
        await SaveDocWindowAsync(window, new UtsScreenDisplayWindow(),
            Path.Combine(directory, "09-screen-display.png"));

        // 测试配置窗口“仪器与工位绑定”页签（第 5 个页签）
        var config = new UtsConfigWindow(vm) { Owner = window, ShowActivated = false };
        try
        {
            config.Show();
            config.ExerciseConfigDemo(4);
            await Dispatcher.InvokeAsync(() => SaveScreenshot(config, Path.Combine(directory, "06-config-instruments.png")),
                DispatcherPriority.ApplicationIdle);
            // 「工程与高级设置 → 高级参数」页（第 6 个页签的第 4 个子页）
            config.ExerciseConfigDemo(5, 3);
            await Dispatcher.InvokeAsync(() => SaveScreenshot(config, Path.Combine(directory, "06-config-tuning.png")),
                DispatcherPriority.ApplicationIdle);
        }
        finally { config.Close(); }

        // 手动测试窗口“继电器与 CAN/UDS”页签（左侧第 3 个页签）
        var manual = new UtsManualWindow(vm) { Owner = window, ShowActivated = false };
        try
        {
            manual.Show();
            await manual.ExerciseDemoAsync(2);
            await Dispatcher.InvokeAsync(() => SaveScreenshot(manual, Path.Combine(directory, "08-manual-relay-can.png")),
                DispatcherPriority.ApplicationIdle);
        }
        finally { manual.Close(); }

        await SaveDocMcpWindowAsync(window, vm, Path.Combine(directory, "15-ai-mcp.png"));

        // 测试项参数窗口：取测试树里的第一个测试项
        static TestNodeViewModel? FirstItem(IEnumerable<TestNodeViewModel> nodes)
        {
            foreach (var n in nodes)
            {
                if (n.IsItem) return n;
                if (FirstItem(n.Children) is { } child) return child;
            }
            return null;
        }
        if (FirstItem(vm.Nodes) is { } item)
        {
            vm.InspectItem(item);
            await SaveDocWindowAsync(window, new TestItemParametersWindow { DataContext = vm },
                Path.Combine(directory, "10-test-item-params.png"));
        }
    }

    /// <summary>
    /// AI 接口窗口截图：用临时设置文件开一个只读接口（默认端口被占用时换空闲端口），
    /// 按真实客户端的方式调用几次工具填出“最近调用”，截图后关闭接口并恢复原来的宿主。
    /// </summary>
    private async Task SaveDocMcpWindowAsync(MainWindow window, MainViewModel vm, string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"figkey-docshot-mcp-{Environment.ProcessId}");
        var settingsPath = Path.Combine(dir, FigKeyTestSuite.Core.Mcp.McpSettings.FileName);
        var port = FigKeyTestSuite.Core.Mcp.McpSettings.DefaultPort;
        try
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            probe.Start();
        }
        catch (System.Net.Sockets.SocketException)
        {
            using var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            free.Start();
            port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        }
        var settings = new FigKeyTestSuite.Core.Mcp.McpSettings
        {
            Enabled = true,
            Port = port,
            Token = FigKeyTestSuite.Core.Mcp.McpSettings.NewToken(),
        };
        settings.Save(settingsPath);
        var previous = vm.McpHost;
        var host = new FigKeyTestSuite.App.Agent.AppMcpHost(vm, Dispatcher, settingsPath);
        try
        {
            await host.StartAsync();
            vm.McpHost = host;
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            string? session = null;
            var id = 0;
            async Task RpcAsync(string method, object parameters)
            {
                var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters });
                using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, settings.EndpointUrl)
                {
                    Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", settings.Token);
                if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
                using var response = await http.SendAsync(request);
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var values)) session = values.First();
            }
            await RpcAsync("initialize", new
            {
                protocolVersion = FigKeyTestSuite.Core.Mcp.McpServer.LatestProtocolVersion,
                clientInfo = new { name = "mcp-client", version = "1.0" },
            });
            await RpcAsync("tools/call", new { name = "get_status", arguments = new { } });
            await RpcAsync("tools/call", new { name = "get_logs", arguments = new { level = "ERROR,WARN", limit = 50 } });
            await RpcAsync("tools/call", new { name = "get_results", arguments = new { only_failed = true } });
            await RpcAsync("tools/call", new { name = "get_process_info", arguments = new { } });
            // 只读模式下操作类工具被拒绝，记录里显示为“失败 / 拒绝”
            await RpcAsync("tools/call", new { name = "start_test", arguments = new { } });
            await SaveDocWindowAsync(window, new UtsMcpWindow(vm), path);

            // 关闭接口：检查停用后不再监听
            var off = settings.Clone();
            off.Enabled = false;
            await host.ApplyAsync(off, save: false);
            if (host.IsListening) throw new InvalidOperationException("The AI interface is still listening after it was disabled.");
        }
        finally
        {
            vm.McpHost = previous;
            await host.DisposeAsync();
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private async Task SaveDocWindowAsync(Window owner, Window window, string path)
    {
        window.Owner = owner;
        window.ShowActivated = false;
        try
        {
            window.Show();
            await Dispatcher.InvokeAsync(() =>
            {
                // 渲染窗口模板的客户区，保留内容的外边距及窗口背景。
                if (VisualTreeHelper.GetChild(window, 0) is FrameworkElement clientArea)
                    SaveScreenshot(clientArea, path);
            }, DispatcherPriority.ApplicationIdle);
        }
        finally
        {
            window.Close();
        }
    }

    private async Task SaveDocMenuAsync(Window window, FrameworkElement button, string path)
    {
        var menu = button.ContextMenu;
        if (menu is null) return;
        // ContextMenu 打开时会捕获鼠标。先渲染实际菜单，再在不接收输入的 Popup 中显示。
        var image = new Image();
        var popup = new Popup
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            AllowsTransparency = true,
            IsHitTestVisible = false,
            StaysOpen = true,
            Child = image,
        };
        menu.DataContext = button.DataContext;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                menu.Arrange(new Rect(menu.DesiredSize));
                image.Source = RenderScreenshot(menu);
                image.Width = menu.ActualWidth;
                image.Height = menu.ActualHeight;
            }, DispatcherPriority.ApplicationIdle);
            popup.IsOpen = true;
            await Dispatcher.InvokeAsync(() =>
            {
                if (window.Content is FrameworkElement root)
                    SaveScreenshot(root, path, image, menu);
            }, DispatcherPriority.ApplicationIdle);
        }
        finally
        {
            popup.IsOpen = false;
            menu.ClearValue(FrameworkElement.DataContextProperty);
        }
    }

    private static void SaveScreenshot(Window window, string path)
    {
        if (window.Content is FrameworkElement root)
            SaveScreenshot(root, path);
    }

    private static void SaveScreenshot(FrameworkElement root, string path, Image? overlay = null,
        FrameworkElement? overlayRoot = null)
    {
        var bitmap = RenderScreenshot(root);
        var overlayBitmap = overlay?.Source as BitmapSource;
        var overlayBounds = Rect.Empty;
        if (overlay is not null && overlayBitmap is not null)
        {
            var offset = root.PointFromScreen(overlay.PointToScreen(new Point()));
            overlayBounds = new Rect(offset, overlay.RenderSize);
            var layer = new DrawingVisual();
            using (var drawing = layer.RenderOpen())
            {
                drawing.DrawImage(overlayBitmap, overlayBounds);
            }
            bitmap.Render(layer);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        encoder.Save(stream);

        if (Environment.GetEnvironmentVariable("FIGKEY_DOC_LAYOUT") == "1")
            TrySaveScreenshotLayout(path, root, bitmap, overlayRoot, overlayBitmap, overlayBounds);
    }

    private sealed record ScreenshotElement(string Type, string Text, int X, int Y, int W, int H, string Name);

    private static void TrySaveScreenshotLayout(string path, FrameworkElement root, BitmapSource bitmap,
        FrameworkElement? overlayRoot, BitmapSource? overlayBitmap, Rect overlayBounds)
    {
        try
        {
            var elements = new List<ScreenshotElement>();
            var imageBounds = new Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight);
            var toPixels = Matrix.Identity;
            toPixels.Scale(bitmap.DpiX / 96, bitmap.DpiY / 96);
            AddScreenshotElements(root, toPixels, imageBounds, elements);

            if (overlayRoot is not null && overlayBitmap is not null && !overlayBounds.IsEmpty)
            {
                // DrawImage stretches the popup bitmap's DIP size to the overlay rectangle.
                var menuToRoot = new Matrix(overlayBounds.Width / overlayBitmap.Width, 0, 0,
                    overlayBounds.Height / overlayBitmap.Height, overlayBounds.X, overlayBounds.Y);
                var menuBounds = Rect.Intersect(imageBounds, new MatrixTransform(toPixels).TransformBounds(overlayBounds));
                // The arranged menu is rendered offscreen without a presentation source.
                AddScreenshotElements(overlayRoot, menuToRoot * toPixels, menuBounds, elements, offscreen: true);
            }

            using var stream = File.Create(path + ".layout.json");
            JsonSerializer.Serialize(stream, elements, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
                WriteIndented = true,
            });
        }
        catch
        {
            // A layout export failure must not affect the PNG.
        }
    }

    private static void AddScreenshotElements(FrameworkElement root, Matrix toPixels, Rect imageBounds,
        List<ScreenshotElement> elements, bool offscreen = false)
    {
        var pixelTransform = new MatrixTransform(toPixels);
        var visibleText = new List<string>();
        Visit(root, imageBounds);

        void Visit(Visual visual, Rect clip)
        {
            if (clip.IsEmpty || visual is UIElement ui && (offscreen ? ui.Visibility != Visibility.Visible : !ui.IsVisible))
                return;

            var toRoot = visual == root ? Transform.Identity : visual.TransformToAncestor(root);
            if (VisualTreeHelper.GetClip(visual) is { } visualClip)
            {
                clip.Intersect(pixelTransform.TransformBounds(toRoot.TransformBounds(visualClip.Bounds)));
                if (clip.IsEmpty)
                    return;
            }

            var firstText = visibleText.Count;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            {
                if (VisualTreeHelper.GetChild(visual, i) is Visual child)
                    Visit(child, clip);
            }

            // ButtonBase includes CheckBox and DataGridColumnHeader; HeaderedContentControl
            // includes TabItem, GroupBox and Expander.
            if (visual is not FrameworkElement element || element.ActualWidth <= 0 || element.ActualHeight <= 0
                || element is not (TextBlock or ButtonBase or HeaderedContentControl or MenuItem or ComboBox or TextBox or DataGrid))
                return;

            var bounds = pixelTransform.TransformBounds(toRoot.TransformBounds(new Rect(element.RenderSize)));
            bounds.Intersect(clip);
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                return;

            var text = element switch
            {
                TextBlock textBlock => textBlock.Text,
                TextBox textBox => textBox.Text,
                DataGrid grid => "DataGrid:" + ReadHeader(grid.Columns.Where(column => column.Visibility == Visibility.Visible)
                    .MinBy(column => column.DisplayIndex)?.Header),
                _ when visibleText.Count > firstText => string.Join(" ", visibleText.GetRange(firstText, visibleText.Count - firstText)),
                MenuItem menuItem => ReadHeader(menuItem.Header),
                HeaderedContentControl headered => headered.Header as string ?? headered.Content as string ?? "",
                ContentControl content => content.Content as string ?? "",
                ComboBox comboBox => comboBox.Text,
                _ => "",
            };

            if (element is TextBlock && !string.IsNullOrWhiteSpace(text))
                visibleText.Add(text);

            var left = (int)Math.Floor(bounds.Left);
            var top = (int)Math.Floor(bounds.Top);
            var right = (int)Math.Ceiling(bounds.Right);
            var bottom = (int)Math.Ceiling(bounds.Bottom);
            elements.Add(new ScreenshotElement(element.GetType().Name, text, left, top, right - left, bottom - top, element.Name));
        }

        static string ReadHeader(object? header) => header switch
        {
            string text => text,
            TextBlock label => label.Text,
            AccessText label => label.Text,
            _ => "",
        };
    }

    private static RenderTargetBitmap RenderScreenshot(FrameworkElement element)
    {
        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap((int)(element.ActualWidth * dpi.DpiScaleX),
            (int)(element.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(element);
        return bitmap;
    }
}
