using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Reports;

/// <summary>
/// 单个测试项在整次测试中的执行统计（PDF 文档日志的一行）。
/// 同一功能组、步骤编号、上下限与单位视为同一项；指令 / 响应保存最近一次的报文样例。
/// </summary>
public sealed class StepSummaryEntry
{
    public string Function { get; set; } = "";
    public string StepNo { get; set; } = "";
    public string Command { get; set; } = "";
    public string Response { get; set; } = "";
    public string LimitMin { get; set; } = "";
    public string LimitMax { get; set; } = "";
    public string Unit { get; set; } = "";
    public int Tested { get; set; }
    public int Pass { get; set; }
    public int Fail { get; set; }
    public int Other { get; set; }
    public string FirstFailTime { get; set; } = "";
    public string FirstFailRound { get; set; } = "";
    public string LastFailData { get; set; } = "";
    public string LastData { get; set; } = "";
}

/// <summary>一个工位整次测试的测试项汇总（按首次出现顺序，即脚本顺序）。</summary>
public sealed class StepSummaryFile
{
    public string FirstStation { get; set; } = "";
    public string FirstDut { get; set; } = "";
    public int Rounds { get; set; }
    public int TotalRows { get; set; }
    public int PassCount { get; set; }
    public int FailCount { get; set; }
    public int OtherCount { get; set; }
    public List<StepSummaryEntry> Steps { get; set; } = new();

    /// <summary>测试数据 CSV 对应的汇总文件路径：<c>PDF_Log\{CSV 文件名}.summary.json</c>。</summary>
    public static string PathFor(string dataCsvPath) =>
        Path.Combine(Path.GetDirectoryName(dataCsvPath) ?? "", ReportService.TestLogPdfFolderName,
            Path.GetFileNameWithoutExtension(dataCsvPath) + ".summary.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        File.Move(temp, path, overwrite: true);
        // 只是生成 PDF 用的中间数据：隐藏，PDF 生成成功后删除
        File.SetAttributes(path, FileAttributes.Hidden);
    }

    public static void DeleteQuietly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static StepSummaryFile? TryLoad(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<StepSummaryFile>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// 测试过程中按测试项实时累计执行次数与 PASS / FAIL 次数，包括 CSV 不记录的继电器、等待、只发送的 CAN 报文等步骤。
/// 内存只与测试项数量有关，与循环轮数无关。线程安全。
/// </summary>
public sealed class StepSummaryCollector
{
    private const int MaxTextChars = 300;
    private static readonly Regex CanPrefixRegex = new(@"^CAN\d+\s+(?:CANFDB|CANFD|CAN)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class StationState
    {
        public readonly StepSummaryFile File = new();
        public readonly Dictionary<(string, string, string, string, string), StepSummaryEntry> Index = new();
    }

    private readonly object _sync = new();
    private readonly Dictionary<int, StationState> _stations = new();

    /// <summary>记录一个测试项结果。拆分方式与界面明细表一致：有测量值时每个测量值一行，否则整步一行。</summary>
    public void Record(int stationIndex, string module, string dut, int round, DateTime time, string function,
        TestItemDefinition item, TestResult result)
    {
        var timeText = (result.StartTime == default ? time : result.StartTime).ToString("yy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        var func = string.IsNullOrWhiteSpace(function)
            ? string.IsNullOrWhiteSpace(result.Group) ? result.Category.ToString() : result.Group
            : function;
        var itemId = string.IsNullOrWhiteSpace(result.ItemId) ? item.Id : result.ItemId;
        var itemName = string.IsNullOrWhiteSpace(result.Name) ? item.Name : result.Name;

        lock (_sync)
        {
            if (!_stations.TryGetValue(stationIndex, out var state))
            {
                state = new StationState();
                state.File.FirstStation = module;
                state.File.FirstDut = dut;
                _stations[stationIndex] = state;
            }
            if (round > state.File.Rounds) state.File.Rounds = round;

            if (result.Measurements.Count == 0)
            {
                var raw = result.Raw.FirstOrDefault();
                Add(state, round, timeText, func, $"{itemId} · {itemName}", raw?.Request, raw?.Response,
                    "", "", "", result.Message, result.Status switch
                    {
                        TestStatus.Pass => TestStatus.Pass,
                        TestStatus.Fail or TestStatus.Error => TestStatus.Fail,
                        _ => TestStatus.Warn,
                    });
                return;
            }

            for (var i = 0; i < result.Measurements.Count; i++)
            {
                var m = result.Measurements[i];
                var raw = i < result.Raw.Count ? result.Raw[i] : result.Raw.LastOrDefault();
                var min = m.Min is double mn ? mn.ToString("0.###", CultureInfo.InvariantCulture) : "";
                var max = m.Max is double mx ? mx.ToString("0.###", CultureInfo.InvariantCulture)
                    : (m.Min is null && !string.IsNullOrWhiteSpace(m.Expected) ? m.Expected! : "");
                var status = m.Pass switch
                {
                    true => TestStatus.Pass,
                    false => TestStatus.Fail,
                    null => TestStatus.Warn,   // 仅记录（含继电器、等待等）
                };
                Add(state, round, timeText, func, $"{itemId} · {m.Name}", raw?.Request, raw?.Response,
                    min, max, m.Unit ?? "", m.Value, status);
            }

            // 步骤失败但原因不在任何测量值里（超时、否定响应等）：与 CSV 一样另记整步一行 FAIL
            if (result.Status is TestStatus.Fail or TestStatus.Error && !result.Measurements.Any(m => m.Pass == false))
            {
                var raw = result.Raw.LastOrDefault();
                Add(state, round, timeText, func, $"{itemId} · {itemName}", raw?.Request, raw?.Response,
                    "", "", "", result.Message, TestStatus.Fail);
            }
        }
    }

    private static void Add(StationState state, int round, string time, string function, string stepNo,
        string? request, string? response, string min, string max, string unit, string? data, TestStatus status)
    {
        var key = (function, stepNo, min, max, unit);
        if (!state.Index.TryGetValue(key, out var e))
        {
            e = new StepSummaryEntry
            {
                Function = Clip(function), StepNo = Clip(stepNo),
                LimitMin = Clip(min), LimitMax = Clip(max), Unit = Clip(unit),
            };
            state.Index[key] = e;
            state.File.Steps.Add(e);
        }
        e.Tested++;
        state.File.TotalRows++;
        var cmd = Clean(request);
        var rsp = Clean(response);
        if (cmd.Length > 0) e.Command = cmd;
        if (rsp.Length > 0 || cmd.Length > 0) e.Response = rsp;
        e.LastData = Clean(data);
        switch (status)
        {
            case TestStatus.Pass:
                e.Pass++;
                state.File.PassCount++;
                break;
            case TestStatus.Fail:
                e.Fail++;
                state.File.FailCount++;
                if (e.FirstFailTime.Length == 0)
                {
                    e.FirstFailTime = time;
                    e.FirstFailRound = round.ToString(CultureInfo.InvariantCulture);
                }
                e.LastFailData = e.LastData;
                break;
            default:
                e.Other++;
                state.File.OtherCount++;
                break;
        }
    }

    /// <summary>取某工位当前汇总的快照（深拷贝，可在测试继续运行时安全保存）。</summary>
    public StepSummaryFile? Snapshot(int stationIndex)
    {
        lock (_sync)
        {
            if (!_stations.TryGetValue(stationIndex, out var state)) return null;
            var json = JsonSerializer.Serialize(state.File);
            return JsonSerializer.Deserialize<StepSummaryFile>(json);
        }
    }

    private static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return Clip(CanPrefixRegex.Replace(text.Trim(), "").Replace("\r", " ").Replace("\n", " "));
    }

    private static string Clip(string text) =>
        text.Length <= MaxTextChars ? text : string.Concat(text.AsSpan(0, MaxTextChars), " …");
}
