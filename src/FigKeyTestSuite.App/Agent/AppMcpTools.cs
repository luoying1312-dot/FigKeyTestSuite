using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FigKeyTestSuite.App.ViewModels;
using FigKeyTestSuite.Core.Mcp;
using static FigKeyTestSuite.Core.Mcp.McpSchema;

namespace FigKeyTestSuite.App.Agent;

/// <summary>FigKey Test Suite 提供给 AI 的 MCP 工具。读取类随时可用；操作类需要设置里打开“允许操作”。</summary>
internal static class AppMcpTools
{
    public const string ServerName = "figkey-test-suite";

    public const string Instructions = """
        FigKey Test Suite 是汽车电子测试台架（酷翼 / 麦格纳 CCU）的上位机。本接口让 AI 读取软件状态、分析调试，并在允许时操作软件。
        排查问题的常用顺序：
        1. get_status：版本、工程和脚本、是否在运行、当前步骤、进度、结论、模拟 / 实机模式、数据目录。
        2. get_logs level="ERROR,WARN"：界面执行日志里最近的错误和警告。更早的日志用 list_log_files + read_log_file
           （root=app：按天的软件日志 yyyyMMdd.log、异常日志 app_exceptions_yyyyMMdd.log；root=testlog：测试数据 / TestLog 目录）。
        3. get_results only_failed=true：失败步骤的测量值、上下限和报文；多工位时用 module=1..6 指定 Module。历史运行用 get_history / get_history_run。
        4. get_stations / get_hardware / get_bench_config：各 Module 的连接与在线状态、ECU / Agent / RSU、台架配置。
        5. 界面没反应：list_windows 看是否弹出了确认框（AI 不能替操作员点）；get_process_info 看内存、句柄和界面线程是否卡住；screenshot 截图看界面。
        操作类工具（start_test、stop_test、load_script、select_steps、run_step 等）需要管理员在软件“用户 → AI 接口（MCP）”里勾选“允许 AI 操作软件”，
        并与界面按钮走同一套检查。这是连着实物的测试台架：实机模式下启动测试会给产品上电、切换继电器；不确定时先问用户。
        实机循环测试启动时的接线确认框必须由现场人员确认。所有时间都是台架电脑的本地时间。
        """;

    public static void Register(McpServer server, MainViewModel vm, Dispatcher ui, Func<bool> allowControl)
    {
        var t = new Tools(vm, ui, allowControl, server);

        // ---------------- 读取 ----------------
        server.Register(new McpTool("get_status", "软件状态",
            "软件总体状态：版本、工程、已加载的测试序列和电源循环脚本、是否在运行 / 暂停、当前 Module 和步骤、进度、PASS/FAIL 计数、" +
            "实时电压电流温度、模拟或实机模式、管理员是否登录、数据和日志目录。排查问题时先调用它。",
            Object(), McpToolAccess.Read, t.GetStatus));
        server.Register(new McpTool("get_stations", "各 Module 状态",
            "多工位（Module 1..6）各自的启用状态、当前步骤、进度、结论、计数、ECU / Agent / 车载以太网在线状态、最新电压温度电流，以及最近失败的步骤。单 DUT 时给出单机连接状态。",
            Object(), McpToolAccess.Read, t.GetStations));
        server.Register(new McpTool("get_logs", "执行日志",
            "界面“执行日志”里的记录（最多保留最近 4000 行），可按级别、关键字、Module 过滤，返回最后 limit 行。",
            Object(
                ("limit", Int("返回的行数，默认 100", 1, 1000), false),
                ("level", Str("级别过滤，逗号分隔，例如 \"ERROR,WARN\"；不填为全部"), false),
                ("contains", Str("消息或步骤 ID 里包含的文字（不区分大小写）"), false),
                ("station", Str("Module 名称过滤，例如 \"Module 2\""), false)),
            McpToolAccess.Read, t.GetLogs));
        server.Register(new McpTool("get_results", "当前测试结果",
            "本次运行的步骤结果：状态、消息、测量值与上下限、重测记录，可选附带通信报文。",
            Object(
                ("module", Int("Module 序号 1..6；不填时单 DUT 返回本机结果，多工位返回所有 Module", 1, 6), false),
                ("only_failed", Bool("只返回 FAIL / ERROR / WARN 的步骤"), false),
                ("limit", Int("返回最后多少条，默认 50", 1, 500), false),
                ("include_raw", Bool("附带每步最后 20 条 UDS / Agent / CAN 报文"), false)),
            McpToolAccess.Read, t.GetResults));
        server.Register(new McpTool("get_script", "测试序列",
            "已加载测试序列脚本的分组和步骤：步骤 ID、名称、分组、是否勾选、本次状态、执行器、命令、超时、上下限、是否缺台架资料。",
            Object(
                ("include_steps", Bool("是否列出步骤，默认 true"), false),
                ("only_checked", Bool("只列出勾选的步骤"), false),
                ("group", Str("只列出名称包含这段文字的分组里的步骤"), false),
                ("limit", Int("最多列出多少步，默认 300", 1, 3000), false)),
            McpToolAccess.Read, t.GetScript));
        server.Register(new McpTool("get_hardware", "设备连接",
            "单机和各 Module 的设备连接：ECU / Agent 是否连接和地址、程控电源 / 电流表类型、RSU 机箱（仿真与否、卡位、矩阵和 IO 点数、当前接通的信号）、台架配置读取错误。",
            Object(), McpToolAccess.Read, t.GetHardware));
        server.Register(new McpTool("get_bench_config", "台架配置",
            "台架配置文件 Bench.json 的路径和内容，以及 profiles 目录里的配置文件列表。",
            Object(("max_chars", Int("内容最多返回多少字符，默认 60000", 1000, 400000), false)),
            McpToolAccess.Read, t.GetBenchConfig));
        server.Register(new McpTool("get_history", "历史运行",
            "结果库里最近的运行记录：RunId、产品、模式、Module、开始结束时间、结论、通过 / 失败数、是否仿真。",
            Object(
                ("limit", Int("返回条数，默认 20", 1, 200), false),
                ("only_failed", Bool("只返回结论不是 PASS 的运行"), false)),
            McpToolAccess.Read, t.GetHistory));
        server.Register(new McpTool("get_history_run", "历史运行明细",
            "按 RunId 读取一次历史运行的全部步骤结果。",
            Object(
                ("run_id", Str("get_history 返回的 runId"), true),
                ("only_failed", Bool("只返回 FAIL / ERROR / WARN 的步骤，默认 true"), false),
                ("limit", Int("最多返回多少步，默认 100", 1, 2000), false),
                ("include_raw", Bool("附带通信报文"), false)),
            McpToolAccess.Read, t.GetHistoryRun));
        server.Register(new McpTool("list_log_files", "日志文件列表",
            "列出日志目录里的文件（按修改时间倒序）。root=app 是软件日志目录（按天的 yyyyMMdd.log、异常日志、内存诊断）；root=testlog 是测试数据 / TestLog 目录，可用 subdir 进入子目录。",
            Object(
                ("root", Str("app 或 testlog，默认 app", "app", "testlog"), false),
                ("subdir", Str("root 下的子目录（相对路径）"), false),
                ("limit", Int("最多列出多少项，默认 50", 1, 500), false)),
            McpToolAccess.Read, t.ListLogFiles));
        server.Register(new McpTool("read_log_file", "读日志文件",
            "读日志文件的最后若干行；给了 contains 时在整个文件里找包含这段文字的行（带行号）。file 可写 today（今天的软件日志）、exceptions（今天的异常日志）或 root 下的相对路径。",
            Object(
                ("file", Str("today / exceptions / 相对 root 的文件路径，默认 today"), false),
                ("root", Str("app 或 testlog，默认 app", "app", "testlog"), false),
                ("tail", Int("返回最后多少行，默认 200", 1, 5000), false),
                ("contains", Str("只返回包含这段文字的行（不区分大小写）"), false)),
            McpToolAccess.Read, t.ReadLogFile));
        server.Register(new McpTool("get_process_info", "进程与界面线程",
            "软件进程的内存（工作集、私有内存、GC 堆）、句柄数、线程数、CPU 时间、运行时长，以及界面线程响应时间（判断界面是否卡住）。不依赖界面线程，界面卡住时也能用。",
            Object(), McpToolAccess.Read, t.GetProcessInfo));
        server.Register(new McpTool("list_windows", "打开的窗口和弹框",
            "软件当前打开的窗口，以及正在显示的系统对话框（确认框、错误框）的标题、文字和按钮。界面卡在等操作员确认时用它查看。",
            Object(), McpToolAccess.Read, t.ListWindows));
        server.Register(new McpTool("screenshot", "界面截图",
            "截取软件窗口的画面（PNG）。默认主窗口；window 可写 active（当前活动窗口）或窗口标题 / 类型名称里的一段文字。系统对话框截不到，用 list_windows 读它的文字。",
            Object(
                ("window", Str("main / active / 窗口标题或类型名称里的文字，默认 main"), false),
                ("max_width", Int("图片最大宽度（像素），默认 1600", 400, 3840), false)),
            McpToolAccess.Read, t.Screenshot));
        server.Register(new McpTool("wait_for_state", "等待状态",
            "等待软件进入指定状态后返回：idle（没有测试在运行）、running（测试在运行）、paused（已暂停）。超时也会返回当前状态（reached=false）。",
            Object(
                ("state", Str("目标状态", "idle", "running", "paused"), true),
                ("timeout_seconds", Int("最长等待秒数，默认 60", 1, 600), false)),
            McpToolAccess.Read, t.WaitForState));

        // ---------------- 操作 ----------------
        server.Register(new McpTool("start_test", "启动测试",
            "与点“启动”相同：按当前勾选的步骤和轮数 / 时长启动测试（加载了电源循环脚本时启动循环测试）。可同时设置轮数、时长和起始轮。" +
            "模拟测试模式下需要 confirm_simulation=true。实机模式下会给产品上电；实机循环测试会弹接线确认框，需要现场人员确认。",
            Object(
                ("rounds", Int("轮数（0 表示不限轮数）；不填用界面上的值", 0, 1_000_000), false),
                ("duration_minutes", Num("仅普通循环支持正数时长限制（分钟）。电源循环和 IO 模式请省略或传 0。"), false),
                ("start_cycle", Int("起始轮（循环测试从第几轮开始）", 1, 1_000_000), false),
                ("confirm_simulation", Bool("当前是模拟测试模式时必须传 true，表示确认这是模拟测试"), false)),
            McpToolAccess.Control, t.StartTest));
        server.Register(new McpTool("stop_test", "停止测试",
            "与点“停止”并确认相同：中断当前测试，软件按收尾流程关闭电源输出。必须说明停止原因（写进软件日志）。",
            Object(("reason", Str("停止原因"), true)),
            McpToolAccess.Control, t.StopTest));
        server.Register(new McpTool("pause_resume_test", "暂停 / 继续",
            "与菜单“暂停 / 继续”相同：暂停正在运行的测试，或继续已暂停的测试。",
            Object(), McpToolAccess.Control, t.PauseResume));
        server.Register(new McpTool("load_script", "加载测试序列",
            "加载测试序列脚本（.xlsx / .xlsm / .json），与 Config 里选择并刷新加载相同。相对路径在 scripts、scripts\\Test Sequence 和工程目录里找。测试运行时不能加载。",
            Object(
                ("path", Str("脚本文件的完整路径或相对路径"), true),
                ("remember", Bool("是否把路径记进工程文件，默认 true"), false)),
            McpToolAccess.Control, t.LoadScript));
        server.Register(new McpTool("load_cycle_script", "加载电源循环脚本",
            "加载电源循环表（Test Power），与“选择电源配置文件”相同。相对路径在 scripts\\Test Power 和工程目录里找。",
            Object(("path", Str("电源循环表的完整路径或相对路径"), true)),
            McpToolAccess.Control, t.LoadCycleScript));
        server.Register(new McpTool("load_project", "打开工程",
            "打开工程文件（.fk）。当前工程有未保存的修改时需要 discard_changes=true。",
            Object(
                ("path", Str("工程文件的完整路径或相对路径"), true),
                ("discard_changes", Bool("放弃当前工程未保存的修改"), false)),
            McpToolAccess.Control, t.LoadProject));
        server.Register(new McpTool("select_steps", "勾选步骤",
            "修改测试树勾选：all 全选、none 全不选、default 恢复脚本默认、ids 按步骤 ID 或分组名称勾选 / 取消（checked），only 只勾选给出的这些。",
            Object(
                ("mode", Str("勾选方式", "all", "none", "default", "ids", "only"), true),
                ("ids", StrArray("mode=ids / only 时的步骤 ID 或分组名称"), false),
                ("checked", Bool("mode=ids 时勾选（true，默认）还是取消（false）"), false)),
            McpToolAccess.Control, t.SelectSteps));
        server.Register(new McpTool("set_module_enabled", "启用 / 停用 Module",
            "多工位时启用或停用某个 Module（与六工位总览里的开关相同）。",
            Object(
                ("module", Int("Module 序号", 1, 6), true),
                ("enabled", Bool("true 启用，false 停用"), true)),
            McpToolAccess.Control, t.SetModuleEnabled));
        server.Register(new McpTool("show_tab", "切换页签",
            "切换主界面页签，便于截图或让现场人员查看：module1..module6、stations、monitor、results、log、history、cycle。",
            Object(("tab", Str("页签名称或序号 0..11"), true)),
            McpToolAccess.Control, t.ShowTab));
        server.Register(new McpTool("run_step", "运行单个步骤",
            "与测试树右键“运行此项”相同：只运行一个步骤（多工位时在 module 指定的 Module 上运行），可等待结束并返回这一步的结果。",
            Object(
                ("id", Str("步骤 ID（get_script 返回的 id）"), true),
                ("module", Int("多工位时在哪个 Module 上运行", 1, 6), false),
                ("wait_seconds", Int("等待运行结束的最长秒数，默认 60；0 表示不等", 0, 600), false),
                ("confirm_simulation", Bool("当前是模拟测试模式时必须传 true"), false)),
            McpToolAccess.Control, t.RunStep));
    }

    private sealed class Tools(MainViewModel vm, Dispatcher ui, Func<bool> allowControl, McpServer server)
    {
        private static readonly DateTime ProcessStarted = Process.GetCurrentProcess().StartTime;

        // ---------------- 界面线程 ----------------

        private async Task<T> OnUi<T>(Func<T> func, CancellationToken ct, int timeoutMs = 10_000)
        {
            if (ui.HasShutdownStarted) throw new McpToolException("软件正在退出。");
            var op = ui.InvokeAsync(() =>
            {
                try { return (Value: func(), Error: (ExceptionDispatchInfo?)null); }
                catch (Exception e) { return (Value: default(T)!, Error: ExceptionDispatchInfo.Capture(e)); }
            }, DispatcherPriority.Normal, ct);
            (T Value, ExceptionDispatchInfo? Error) result;
            try
            {
                result = await op.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);
            }
            catch (TimeoutException)
            {
                op.Abort();
                throw new McpToolException(
                    $"软件界面线程 {timeoutMs / 1000} 秒内没有响应，界面可能卡住了。用 get_process_info 和 list_windows（不依赖界面线程）继续排查。");
            }
            result.Error?.Throw();
            return result.Value;
        }

        private Task<T> ControlOnUi<T>(Func<T> func, CancellationToken ct, int timeoutMs = 10_000)
        {
            var stillAllowed = server.CaptureControlCheck();
            return OnUi(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!stillAllowed()) throw new McpToolException("操作已取消，等待期间收到停止请求或控制权限已改变。");
                return func();
            }, ct, timeoutMs);
        }

        private async Task<T> OnUiAsync<T>(Func<Task<T>> func, CancellationToken ct, int timeoutMs = 120_000)
        {
            var task = await ControlOnUi(func, ct);
            try
            {
                return await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);
            }
            catch (TimeoutException)
            {
                throw new McpToolException($"操作 {timeoutMs / 1000} 秒内没有完成，可能仍在进行，用 get_status 查看。");
            }
        }

        private async Task<double?> PingUiAsync(int timeoutMs)
        {
            if (ui.HasShutdownStarted) return null;
            var watch = Stopwatch.StartNew();
            try
            {
                await ui.InvokeAsync(static () => { }, DispatcherPriority.Normal).Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
                return Math.Round(watch.Elapsed.TotalMilliseconds, 1);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        // ---------------- 读取 ----------------

        public async Task<McpToolResult> GetStatus(JsonObject args, CancellationToken ct)
        {
            var status = await OnUi(vm.AgentStatus, ct);
            return McpToolResult.Json(new
            {
                status,
                aiInterface = new { allowControl = allowControl() },
                dialogs = NativeDialogs.List(),
            });
        }

        public async Task<McpToolResult> GetStations(JsonObject args, CancellationToken ct) =>
            McpToolResult.Json(await OnUi(vm.AgentStations, ct));

        public async Task<McpToolResult> GetLogs(JsonObject args, CancellationToken ct)
        {
            var limit = McpArgs.Int(args, "limit", 100, 1, 1000);
            var levels = (McpArgs.Str(args, "level") ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
            var contains = McpArgs.Str(args, "contains");
            var station = McpArgs.Str(args, "station");
            return McpToolResult.Json(await OnUi(() => vm.AgentLogs(limit, levels, contains, station), ct));
        }

        public async Task<McpToolResult> GetResults(JsonObject args, CancellationToken ct)
        {
            var module = McpArgs.OptInt(args, "module");
            var onlyFailed = McpArgs.Bool(args, "only_failed", false);
            var limit = McpArgs.Int(args, "limit", 50, 1, 500);
            var raw = McpArgs.Bool(args, "include_raw", false);
            return McpToolResult.Json(await OnUi(() => vm.AgentResults(module, onlyFailed, limit, raw), ct));
        }

        public async Task<McpToolResult> GetScript(JsonObject args, CancellationToken ct)
        {
            var include = McpArgs.Bool(args, "include_steps", true);
            var onlyChecked = McpArgs.Bool(args, "only_checked", false);
            var group = McpArgs.Str(args, "group");
            var limit = McpArgs.Int(args, "limit", 300, 1, 3000);
            return McpToolResult.Json(await OnUi(() => vm.AgentScript(include, onlyChecked, group, limit), ct));
        }

        public async Task<McpToolResult> GetHardware(JsonObject args, CancellationToken ct) =>
            McpToolResult.Json(await OnUi(vm.AgentHardware, ct));

        public async Task<McpToolResult> GetBenchConfig(JsonObject args, CancellationToken ct)
        {
            var maxChars = McpArgs.Int(args, "max_chars", 60_000, 1000, 400_000);
            var (benchPath, profilesDir) = await OnUi(() => (vm.BenchPath, vm.ProfilesDir), ct);
            return await Task.Run(() =>
            {
                string? content = null;
                if (File.Exists(benchPath))
                {
                    content = ReadShared(benchPath);
                    if (content.Length > maxChars) content = content[..maxChars] + $"\n…（已截断，共 {content.Length} 字符）";
                }
                var files = Directory.Exists(profilesDir)
                    ? new DirectoryInfo(profilesDir).EnumerateFiles("*", SearchOption.AllDirectories)
                        .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase).Take(200)
                        .Select(f => new { path = Path.GetRelativePath(profilesDir, f.FullName), size = f.Length, modified = Stamp(f.LastWriteTime) }).ToList()
                    : null;
                return McpToolResult.Json(new { benchPath, exists = content is not null, content, profilesDir, files });
            }, ct);
        }

        public async Task<McpToolResult> GetHistory(JsonObject args, CancellationToken ct)
        {
            var limit = McpArgs.Int(args, "limit", 20, 1, 200);
            var onlyFailed = McpArgs.Bool(args, "only_failed", false);
            return await Task.Run(() =>
            {
                var runs = vm.Store.ListRuns(onlyFailed ? 500 : limit)
                    .Where(r => !onlyFailed || r.Overall != "PASS")
                    .Take(limit)
                    .Select(r => new
                    {
                        runId = r.RunId,
                        product = r.Product,
                        mode = r.Mode,
                        station = r.Station,
                        cycle = r.CycleText,
                        start = Stamp(r.StartTime),
                        end = Stamp(r.EndTime),
                        overall = r.Overall,
                        aborted = r.Aborted,
                        pass = r.Pass,
                        fail = r.Fail,
                        total = r.Total,
                        simulated = r.Simulated,
                        softwareVersion = r.SoftwareVersion,
                    }).ToList();
                return McpToolResult.Json(new { count = runs.Count, runs });
            }, ct);
        }

        public async Task<McpToolResult> GetHistoryRun(JsonObject args, CancellationToken ct)
        {
            var id = McpArgs.RequiredStr(args, "run_id");
            var onlyFailed = McpArgs.Bool(args, "only_failed", true);
            var limit = McpArgs.Int(args, "limit", 100, 1, 2000);
            var raw = McpArgs.Bool(args, "include_raw", false);
            return await Task.Run(() =>
            {
                var run = vm.Store.LoadRun(id) ?? throw new McpToolException($"结果库里没有 RunId {id}。用 get_history 查看。");
                var rows = run.Results.Select((r, i) => (Index: i + 1, Result: r))
                    .Where(x => !onlyFailed || x.Result.Status is Core.Models.TestStatus.Fail or Core.Models.TestStatus.Error or Core.Models.TestStatus.Warn)
                    .Take(limit)
                    .Select(x => MainViewModel.AgentResultDto(x.Index, x.Result, raw))
                    .ToList();
                return McpToolResult.Json(new
                {
                    runId = run.RunId,
                    product = run.ProductName,
                    mode = run.Mode.ToString(),
                    testKind = run.TestKind,
                    station = run.Station,
                    @operator = run.Operator,
                    softwareVersion = run.SoftwareVersion,
                    agentVersion = run.AgentVersion,
                    simulated = run.Simulated,
                    start = Stamp(run.StartTime),
                    end = Stamp(run.EndTime),
                    aborted = run.Aborted,
                    overall = run.Overall,
                    pass = run.PassCount,
                    fail = run.FailCount,
                    warn = run.WarnCount,
                    total = run.TotalCount,
                    retained = run.Results.Count,
                    omitted = run.Omitted,
                    skipped = run.SkipCount,
                    incompletePhases = run.IncompletePhases,
                    requiredSkipped = run.MissingRequiredSteps,
                    unavailable = run.UnavailableSteps,
                    returned = rows.Count,
                    results = rows,
                });
            }, ct);
        }

        private async Task<(string Root, string AppLogs)> ResolveRootAsync(string root, CancellationToken ct)
        {
            var appLogs = Path.Combine(vm.DataDir, "logs");
            return root.Trim().ToLowerInvariant() switch
            {
                "app" or "" => (appLogs, appLogs),
                "testlog" or "test" or "data" => (await OnUi(() => vm.TestLogDir, ct), appLogs),
                _ => throw new McpToolException("root 只能是 app 或 testlog。"),
            };
        }

        private static string SafeCombine(string root, string relative)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(rootFull, relative.Trim().Trim('"')));
            if (!full.Equals(rootFull, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new McpToolException("路径必须在日志目录里面（不能用 .. 或绝对路径跳出去）。");
            return full;
        }

        public async Task<McpToolResult> ListLogFiles(JsonObject args, CancellationToken ct)
        {
            var (root, _) = await ResolveRootAsync(McpArgs.Str(args, "root") ?? "app", ct);
            var sub = McpArgs.Str(args, "subdir");
            var limit = McpArgs.Int(args, "limit", 50, 1, 500);
            var dir = sub is null ? root : SafeCombine(root, sub);
            return await Task.Run(() =>
            {
                if (!Directory.Exists(dir)) throw new McpToolException($"目录不存在：{dir}");
                var info = new DirectoryInfo(dir);
                // 目录枚举给出的大小和时间对正在写入的日志是旧值，逐个刷新
                var entries = info.EnumerateFileSystemInfos()
                    .Select(e =>
                    {
                        try { e.Refresh(); }
                        catch (IOException) { }
                        return e;
                    })
                    .OrderByDescending(e => e.LastWriteTime)
                    .Take(limit)
                    .Select(e => new
                    {
                        name = e.Name,
                        type = e is DirectoryInfo ? "dir" : "file",
                        size = (e as FileInfo)?.Length,
                        modified = Stamp(e.LastWriteTime),
                    }).ToList();
                return McpToolResult.Json(new { root, dir, count = entries.Count, entries });
            }, ct);
        }

        public async Task<McpToolResult> ReadLogFile(JsonObject args, CancellationToken ct)
        {
            var (root, appLogs) = await ResolveRootAsync(McpArgs.Str(args, "root") ?? "app", ct);
            var file = McpArgs.Str(args, "file") ?? "today";
            var tail = McpArgs.Int(args, "tail", 200, 1, 5000);
            var contains = McpArgs.Str(args, "contains");
            var path = file.ToLowerInvariant() switch
            {
                "today" => Path.Combine(appLogs, $"{DateTime.Now:yyyyMMdd}.log"),
                "exceptions" => Path.Combine(appLogs, $"app_exceptions_{DateTime.Now:yyyyMMdd}.log"),
                _ => SafeCombine(root, file),
            };
            return await Task.Run(() =>
            {
                if (!File.Exists(path))
                    throw new McpToolException(file.Equals("exceptions", StringComparison.OrdinalIgnoreCase)
                        ? $"今天没有异常日志（{path} 不存在），说明今天没有记录到未处理的异常。"
                        : $"文件不存在：{path}。用 list_log_files 查看有哪些文件。");
                var (lines, totalLines, scanned) = TailLines(path, tail, contains, ct);
                var header = new StringBuilder();
                header.Append(CultureInfo.InvariantCulture, $"# {path}  ({new FileInfo(path).Length} bytes, modified {Stamp(File.GetLastWriteTime(path))})\n");
                header.Append(contains is null
                    ? $"# last {lines.Count} line(s){(scanned ? "" : " of the last 8 MB")}\n"
                    : $"# {lines.Count} matching line(s) for \"{contains}\" (last {tail} shown, {totalLines} lines scanned)\n");
                var text = header + string.Join("\n", lines);
                if (text.Length > 300_000) text = text[^300_000..];
                return McpToolResult.Text(text);
            }, ct);
        }

        private static (List<string> Lines, int TotalLines, bool WholeFile) TailLines(string path, int count, string? contains, CancellationToken ct)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const long window = 8 * 1024 * 1024;
            var whole = contains is not null || stream.Length <= window;
            if (!whole) stream.Seek(-window, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            if (!whole) reader.ReadLine();     // 丢掉截断的半行
            var queue = new Queue<string>(count + 1);
            var lineNo = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNo++;
                if ((lineNo & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                if (contains is not null && !line.Contains(contains, StringComparison.OrdinalIgnoreCase)) continue;
                if (line.Length > 2000) line = line[..2000] + "…";
                queue.Enqueue(contains is null ? line : $"L{lineNo}: {line}");
                if (queue.Count > count) queue.Dequeue();
            }
            return (queue.ToList(), lineNo, whole);
        }

        public async Task<McpToolResult> GetProcessInfo(JsonObject args, CancellationToken ct)
        {
            var ping = await PingUiAsync(3000);
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            const double mb = 1024 * 1024;
            var gc = GC.GetGCMemoryInfo();
            return McpToolResult.Json(new
            {
                processId = p.Id,
                version = MainViewModel.SoftwareVersionBadge,
                started = Stamp(ProcessStarted),
                uptime = (DateTime.Now - ProcessStarted).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture),
                memory = new
                {
                    workingSetMb = Math.Round(p.WorkingSet64 / mb, 1),
                    peakWorkingSetMb = Math.Round(p.PeakWorkingSet64 / mb, 1),
                    privateMb = Math.Round(p.PrivateMemorySize64 / mb, 1),
                    gcHeapMb = Math.Round(GC.GetTotalMemory(false) / mb, 1),
                    gcCommittedMb = Math.Round(gc.TotalCommittedBytes / mb, 1),
                    gcCollections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
                    systemMemoryLoadPercent = gc.TotalAvailableMemoryBytes > 0
                        ? Math.Round(100.0 * gc.MemoryLoadBytes / gc.TotalAvailableMemoryBytes, 1) : (double?)null,
                },
                handles = p.HandleCount,
                threads = p.Threads.Count,
                cpuSeconds = Math.Round(p.TotalProcessorTime.TotalSeconds, 1),
                uiThread = new
                {
                    responsive = ping is not null,
                    pingMs = ping,
                    note = ping is null ? "界面线程 3 秒内没有响应：界面卡住了（或正在执行很长的同步操作）。" : null,
                },
                dialogs = NativeDialogs.List(),
                runtime = Environment.Version.ToString(),
                os = Environment.OSVersion.VersionString,
            });
        }

        public async Task<McpToolResult> ListWindows(JsonObject args, CancellationToken ct)
        {
            var dialogs = NativeDialogs.List();
            object? windows = null;
            string? uiError = null;
            try
            {
                windows = await OnUi(() => Application.Current.Windows.OfType<Window>().Select(w => new
                {
                    type = w.GetType().Name,
                    title = w.Title,
                    visible = w.IsVisible,
                    active = w.IsActive,
                    state = w.WindowState.ToString(),
                    owner = w.Owner?.GetType().Name,
                    size = $"{w.ActualWidth:0}x{w.ActualHeight:0}",
                }).ToList(), ct, 3000);
            }
            catch (McpToolException e)
            {
                uiError = e.Message;
            }
            return McpToolResult.Json(new
            {
                windows,
                dialogs,
                uiError,
                note = dialogs.Count > 0 ? "有系统对话框正在等待操作员处理；AI 不能替操作员点击。" : null,
            });
        }

        public async Task<McpToolResult> Screenshot(JsonObject args, CancellationToken ct)
        {
            var which = McpArgs.Str(args, "window") ?? "main";
            var maxWidth = McpArgs.Int(args, "max_width", 1600, 400, 3840);
            var (png, caption) = await OnUi(() =>
            {
                var windows = Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible).ToList();
                var target = which.ToLowerInvariant() switch
                {
                    "main" => Application.Current.MainWindow,
                    "active" => windows.FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow,
                    _ => windows.FirstOrDefault(w => w.Title.Contains(which, StringComparison.OrdinalIgnoreCase) ||
                                                     w.GetType().Name.Contains(which, StringComparison.OrdinalIgnoreCase)),
                } ?? throw new McpToolException($"没有找到窗口“{which}”。用 list_windows 查看打开的窗口。");
                var bytes = Capture(target, maxWidth, out var w, out var h);
                return (bytes, $"{target.GetType().Name} “{target.Title}” {w}x{h}");
            }, ct, 15_000);
            return McpToolResult.Image(png, caption);
        }

        private static byte[] Capture(Window window, int maxWidth, out int width, out int height)
        {
            // 渲染窗口模板的客户区（含窗口背景）；取不到时退回窗口内容
            var root = (VisualTreeHelper.GetChildrenCount(window) > 0 ? VisualTreeHelper.GetChild(window, 0) as FrameworkElement : null)
                       ?? window.Content as FrameworkElement;
            if (root is null || root.ActualWidth < 1 || root.ActualHeight < 1)
                throw new McpToolException("窗口还没有可截取的内容（可能还没显示完或已最小化）。");
            var dpi = VisualTreeHelper.GetDpi(root);
            var pw = Math.Max(1, (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX));
            var ph = Math.Max(1, (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY));
            var bitmap = new RenderTargetBitmap(pw, ph, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen())
                dc.DrawRectangle(window.Background ?? Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bitmap.Render(background);
            bitmap.Render(root);
            BitmapSource source = bitmap;
            if (pw > maxWidth)
            {
                var scale = (double)maxWidth / pw;
                source = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }
            width = source.PixelWidth;
            height = source.PixelHeight;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }

        public async Task<McpToolResult> WaitForState(JsonObject args, CancellationToken ct)
        {
            var state = (McpArgs.RequiredStr(args, "state")).ToLowerInvariant();
            if (state is not ("idle" or "running" or "paused")) throw new McpToolException("state 只能是 idle、running 或 paused。");
            var timeout = TimeSpan.FromSeconds(McpArgs.Int(args, "timeout_seconds", 60, 1, 600));
            var watch = Stopwatch.StartNew();
            while (true)
            {
                // 判定和返回的当前状态取自界面线程上的同一次读取，避免两次读取之间测试刚好开始 / 结束而前后矛盾
                var (shutting, summary) = await OnUi(() => (vm.IsShuttingDown, new
                {
                    vm.IsRunning,
                    vm.IsPaused,
                    overall = vm.OverallText,
                    status = vm.BottomStatusText,
                    info = vm.RunInfoText,
                    currentItem = vm.CurrentItemText,
                    progress = vm.BatchProgressText,
                }), ct);
                var reached = state switch
                {
                    "idle" => !summary.IsRunning,
                    "running" => summary.IsRunning,
                    _ => summary.IsPaused,
                };
                if (reached || watch.Elapsed >= timeout || shutting)
                {
                    return McpToolResult.Json(new
                    {
                        reached,
                        state,
                        waitedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
                        shuttingDown = shutting ? true : (bool?)null,
                        current = summary,
                        dialogs = NativeDialogs.List(),
                    });
                }
                await Task.Delay(500, ct);
            }
        }

        // ---------------- 操作 ----------------

        /// <summary>在界面线程上发起运行，然后最多等 8 秒确认测试真的开始了（或弹出了需要现场确认的对话框）。</summary>
        private async Task<(bool Started, McpToolResult? Failure, Task Run)> StartAndConfirmAsync(Func<Task> start, string what, CancellationToken ct)
        {
            var (before, run) = await ControlOnUi(() => (vm.AgentRunStarts, start()), ct);
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (await OnUi(() => vm.AgentRunStarts, ct) > before) return (true, null, run);
                var dialogs = NativeDialogs.List();
                if (dialogs.Count > 0)
                    return (false, McpToolResult.Json(new
                    {
                        started = false,
                        waitingForOperator = true,
                        dialogs,
                        note = $"{what}前软件弹出了确认框，需要现场操作员处理（AI 不能代替点击）。操作员确认后用 get_status 查看。",
                    }), run);
                if (run.IsCompleted) break;
                await Task.Delay(150, ct);
            }
            if (await OnUi(() => vm.AgentRunStarts, ct) > before) return (true, null, run);
            if (!run.IsCompleted)
                return (false, McpToolResult.Json(new
                {
                    started = false,
                    pending = true,
                    note = $"{what}还在准备中（例如正在连接设备），稍后用 get_status 查看是否开始运行。",
                }), run);
            var (info, logs) = await OnUi(() => (vm.RunInfoText, vm.AgentLogs(8, ["WARN", "ERROR"], null, null)), ct);
            return (false, McpToolResult.JsonError(new
            {
                started = false,
                error = $"{what}没有开始：{(string.IsNullOrWhiteSpace(info) ? "原因见日志" : info)}",
                recentWarnings = logs,
            }), run);
        }

        public async Task<McpToolResult> StartTest(JsonObject args, CancellationToken ct)
        {
            var rounds = McpArgs.OptInt(args, "rounds");
            var minutes = McpArgs.OptNum(args, "duration_minutes");
            var startCycle = McpArgs.OptInt(args, "start_cycle");
            var confirm = McpArgs.Bool(args, "confirm_simulation", false);
            var (started, failure, _) = await StartAndConfirmAsync(() => vm.AgentStartTest(confirm, rounds, minutes, startCycle), "测试", ct);
            if (!started) return failure!;
            var status = await OnUi(() => new
            {
                started = true,
                simulation = vm.IsSimulationActive,
                rounds = vm.LoopCountText,
                durationMinutes = vm.HasCycle || vm.UsesIoWorkSleepWithoutPowerConfig ? null : vm.LoopDurationText,
                cycle = vm.HasCycle ? vm.CycleName : null,
                info = vm.RunInfoText,
                progress = vm.BatchProgressText,
                note = "测试已开始。用 wait_for_state state=idle 等待结束，或 get_status / get_stations 查看进度。",
            }, ct);
            return McpToolResult.Json(status);
        }

        public async Task<McpToolResult> StopTest(JsonObject args, CancellationToken ct)
        {
            var reason = McpArgs.RequiredStr(args, "reason");
            return McpToolResult.Text(await ControlOnUi(() => vm.AgentStopTest(reason), ct));
        }

        public async Task<McpToolResult> PauseResume(JsonObject args, CancellationToken ct) =>
            McpToolResult.Text(await ControlOnUi(vm.AgentPauseResume, ct));

        public async Task<McpToolResult> LoadScript(JsonObject args, CancellationToken ct)
        {
            var path = McpArgs.RequiredStr(args, "path");
            var remember = McpArgs.Bool(args, "remember", true);
            return McpToolResult.Json(await OnUiAsync(() => vm.AgentLoadScriptAsync(path, remember), ct));
        }

        public async Task<McpToolResult> LoadCycleScript(JsonObject args, CancellationToken ct)
        {
            var path = McpArgs.RequiredStr(args, "path");
            return McpToolResult.Json(await ControlOnUi(() => vm.AgentLoadCycleScript(path), ct, 60_000));
        }

        public async Task<McpToolResult> LoadProject(JsonObject args, CancellationToken ct)
        {
            var path = McpArgs.RequiredStr(args, "path");
            var discard = McpArgs.Bool(args, "discard_changes", false);
            return McpToolResult.Json(await OnUiAsync(() => vm.AgentLoadProjectAsync(path, discard), ct));
        }

        public async Task<McpToolResult> SelectSteps(JsonObject args, CancellationToken ct)
        {
            var mode = McpArgs.RequiredStr(args, "mode");
            var ids = McpArgs.StrList(args, "ids");
            var check = McpArgs.Bool(args, "checked", true);
            return McpToolResult.Json(await ControlOnUi(() => vm.AgentSelectSteps(mode, ids, check), ct));
        }

        public async Task<McpToolResult> SetModuleEnabled(JsonObject args, CancellationToken ct)
        {
            var module = McpArgs.OptInt(args, "module") ?? throw new McpToolException("缺少参数 module。");
            var enabled = McpArgs.OptBool(args, "enabled") ?? throw new McpToolException("缺少参数 enabled。");
            return McpToolResult.Json(await ControlOnUi(() => vm.AgentSetStationEnabled(module, enabled), ct));
        }

        public async Task<McpToolResult> ShowTab(JsonObject args, CancellationToken ct)
        {
            var tab = McpArgs.RequiredStr(args, "tab");
            return McpToolResult.Json(await ControlOnUi(() => vm.AgentShowTab(tab), ct));
        }

        public async Task<McpToolResult> RunStep(JsonObject args, CancellationToken ct)
        {
            var id = McpArgs.RequiredStr(args, "id");
            var module = McpArgs.OptInt(args, "module");
            var wait = McpArgs.Int(args, "wait_seconds", 60, 0, 600);
            var confirm = McpArgs.Bool(args, "confirm_simulation", false);
            var (started, failure, run) = await StartAndConfirmAsync(() => vm.AgentRunStep(id, module, confirm), $"步骤 {id} ", ct);
            if (!started) return failure!;
            if (wait == 0) return McpToolResult.Text($"步骤 {id} 已开始运行。用 wait_for_state state=idle 等待结束，再用 get_results 查看结果。");
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(wait), ct);
            }
            catch (TimeoutException)
            {
                return McpToolResult.Text($"步骤 {id} 运行超过 {wait} 秒还没结束。用 wait_for_state / get_results 继续查看。");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return McpToolResult.Error($"步骤 {id} 运行出错：{e.Message}");
            }
            var result = await OnUi(() =>
            {
                var rows = module is int m && m >= 1 && m <= vm.Stations.Count
                    ? vm.Stations[m - 1].Results
                    : vm.IsDv && vm.SelectedStation is { } sel ? sel.Results : (IReadOnlyList<ResultRow>)vm.Results;
                var row = rows.LastOrDefault(r => string.Equals(r.ItemId, id, StringComparison.OrdinalIgnoreCase));
                return row is null ? null : MainViewModel.AgentResultDto(row.Index, row.Result, includeRaw: true);
            }, ct);
            return result is null
                ? McpToolResult.Text($"步骤 {id} 已运行结束，但结果表里没有找到它的结果（见 get_logs）。")
                : McpToolResult.Json(new { finished = true, result });
        }

        private static string Stamp(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        private static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }
}
