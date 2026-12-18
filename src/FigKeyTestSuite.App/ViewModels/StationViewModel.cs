using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.App.ViewModels;

/// <summary>测试类型下拉项。</summary>
public sealed record TestKindOption(TestKind Kind, string Label);

/// <summary>单个工位上某一个测试项的实时状态与结果摘要（供工位卡片小方格与 6 工位对比矩阵共用）。</summary>
public partial class StationStepCell : ObservableObject
{
    public int StationIndex { get; init; }
    public string StationName { get; set; } = "";
    public string ItemId { get; init; } = "";
    public string ItemName { get; init; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveStatus), nameof(StatusBadge), nameof(DisplayLabel), nameof(DisplayValueText), nameof(CellToolTip))]
    private TestStatus _status = TestStatus.NotRun;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveStatus), nameof(StatusBadge), nameof(DisplayLabel), nameof(DisplayValueText), nameof(CellToolTip))]
    private bool _enabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CellToolTip))]
    private string _message = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel), nameof(CellToolTip))]
    private string _durationText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValueSummary), nameof(DisplayValueText), nameof(CellToolTip))]
    private string _valueSummary = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CellToolTip))]
    private string _detailSummary = "";

    public ResultRow? ResultRow { get; set; }

    public TestStatus EffectiveStatus => Enabled ? Status : TestStatus.NotRun;
    public bool HasValueSummary => ValueSummary.Length > 0;

    /// <summary>状态标签文本（不含耗时，避免挤压实测结果值列宽）。</summary>
    /// <remarks>PASS / FAIL / WARN / ERROR 是判定代码，与报告一致不翻译；其余状态词按界面语言显示。</remarks>
    public string StatusBadge => !Enabled ? Loc.T("Status.Off") : StatusWord(Status);

    /// <summary>左侧实测结果值展示文案：有实测值显示实测值，运行前/禁用显示占位。</summary>
    public string DisplayValueText => !Enabled ? Loc.T("Status.Disabled")
        : HasValueSummary ? ValueSummary
        : Status == TestStatus.Running ? Loc.T("Status.TestingValue")
        : "—";

    public string DisplayLabel => !Enabled ? Loc.T("Status.Disabled")
        : Status == TestStatus.Pass && DurationText.Length > 0 ? $"PASS · {DurationText}"
        : StatusWord(Status);

    private static string StatusWord(TestStatus status) => status switch
    {
        TestStatus.Pass => "PASS",
        TestStatus.Fail => "FAIL",
        TestStatus.Error => "ERROR",
        TestStatus.Warn => "WARN",
        TestStatus.Running => Loc.T("Status.Run"),
        TestStatus.Skipped => Loc.T("Status.Skip"),
        TestStatus.Aborted => Loc.T("Status.Stop"),
        _ => Loc.T("Status.Idle"),
    };

    public string CellToolTip =>
        $"{StationName} · {ItemId} {ItemName}\n" + Loc.F("Cell.Tip.Status", DisplayLabel) +
        (ValueSummary.Length > 0 ? "\n" + Loc.F("Cell.Tip.Result", ValueSummary) : "") +
        (DetailSummary.Length > 0 ? "\n" + Loc.F("Cell.Tip.Measured", DetailSummary) : "") +
        (Message.Length > 0 && !string.Equals(Message, DetailSummary, StringComparison.Ordinal) ? "\n" + Loc.F("Cell.Tip.Note", Message) : "");
}

/// <summary>Module 页签明细表中的单条测量跟踪行（首列序号 + UTS CCU 15 列，其中 Seq. No. 显示当前轮次）。</summary>
public sealed class MeasurementTraceRow
{
    public int RowIndex { get; init; }
    public string Time { get; init; } = "";
    public string VoltText { get; init; } = "—";
    public string TempText { get; init; } = "NaN";
    public string HumidityText { get; init; } = "NaN";
    public string CoolingTempText { get; init; } = "NaN";
    public string CoolingFlowText { get; init; } = "NaN";
    public int SeqNo { get; init; }
    public string Function { get; init; } = "";
    public string StepNo { get; init; } = "";
    public string Command { get; init; } = "";
    public string Response { get; init; } = "";
    public string Data { get; init; } = "";
    public string LimitMin { get; init; } = "";
    public string LimitMax { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Result { get; init; } = "";
    public string ResultLevel { get; init; } = "INFO";
    public ResultRow? ParentRow { get; init; }

    /// <summary>兼容 5 参数重载：将一个测试项结果展开为若干条单测量行。</summary>
    public static IReadOnlyList<MeasurementTraceRow> Expand(int seqNo, TestResult result, double? busVolt, double? ecuTemp, ResultRow? parentRow = null)
        => ExpandWithRound(seqNo, seqNo, result, busVolt, ecuTemp, null, null, null, parentRow);

    /// <summary>将一个测试项结果展开为若干条单测量行（每条测量配对一条 UDS/Agent 交互报文与环境遥测快照）。</summary>
    public static IReadOnlyList<MeasurementTraceRow> Expand(
        int seqNo,
        TestResult result,
        double? busVolt,
        double? ecuTemp,
        double? humidity,
        double? coolingTemp,
        double? coolingFlow,
        ResultRow? parentRow = null)
        => ExpandWithRound(seqNo, seqNo, result, busVolt, ecuTemp, humidity, coolingTemp, coolingFlow, parentRow);

    /// <summary>将一个测试项结果展开为带递增行序号与测试轮次的测量明细行。</summary>
    public static IReadOnlyList<MeasurementTraceRow> ExpandWithRound(
        int startingRowIndex,
        int roundNo,
        TestResult result,
        double? busVolt,
        double? ecuTemp,
        double? humidity,
        double? coolingTemp,
        double? coolingFlow,
        ResultRow? parentRow = null)
    {
        var time = (result.StartTime == default ? DateTime.Now : result.StartTime).ToString("yy/MM/dd HH:mm:ss");
        var function = string.IsNullOrWhiteSpace(result.Group) ? result.Category.ToString() : result.Group;
        var voltStr = busVolt is double bv ? $"{bv:0.00}" : "—";
        var tempStr = ecuTemp is double et ? $"{et:0.0}" : "NaN";
        var humStr = humidity is double hm ? hm.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "NaN";
        var coolTempStr = coolingTemp is double ct ? $"{ct:0.0}" : "NaN";
        var coolFlowStr = coolingFlow is double cf ? cf.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "NaN";
        var rows = new List<MeasurementTraceRow>();
        var nextRow = Math.Max(1, startingRowIndex);

        if (result.Measurements.Count == 0)
        {
            var raw = result.Raw.FirstOrDefault();
            var level = result.Status switch
            {
                TestStatus.Pass => "PASS",
                TestStatus.Fail or TestStatus.Error => "FAIL",
                _ => "WARN",
            };
            rows.Add(new MeasurementTraceRow
            {
                RowIndex = nextRow,
                Time = time,
                VoltText = voltStr,
                TempText = tempStr,
                HumidityText = humStr,
                CoolingTempText = coolTempStr,
                CoolingFlowText = coolFlowStr,
                SeqNo = roundNo,
                Function = function,
                StepNo = $"{result.ItemId} · {result.Name}",
                Command = StripCanChannelPrefix(raw?.Request),
                Response = TrimCanResponse(raw?.Response),
                Data = StripCanChannelPrefix(result.Message),
                Result = level == "PASS" ? "Pass" : level == "FAIL" ? "Fail" : result.Status.ToString(),
                ResultLevel = level,
                ParentRow = parentRow,
            });
            return rows;
        }

        for (var i = 0; i < result.Measurements.Count; i++)
        {
            var m = result.Measurements[i];
            var raw = i < result.Raw.Count ? result.Raw[i] : result.Raw.LastOrDefault();
            var level = m.Pass switch
            {
                true => "PASS",
                false => "FAIL",
                null => result.Status is TestStatus.Warn ? "WARN" : "INFO",
            };
            var resultLabel = m.Pass switch
            {
                true => "Pass",
                false => "Fail",
                null => result.Status == TestStatus.Warn ? "Warn" : "Record",
            };
            var minStr = m.Min is double mn ? mn.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "";
            var maxStr = m.Max is double mx ? mx.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                : (m.Min is null && !string.IsNullOrWhiteSpace(m.Expected) ? m.Expected! : "");
            var rowVolt = string.Equals(m.Unit, "V", StringComparison.OrdinalIgnoreCase) && m.Numeric is double mv && mv > 5
                ? $"{mv:0.00}"
                : voltStr;
            var isCoolingTemp = m.Name.Contains("Cool", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("水冷", StringComparison.OrdinalIgnoreCase);
            var isChamberTemp = m.Name.Contains("Chamber", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("温箱", StringComparison.OrdinalIgnoreCase);
            var isCabinetTemp = IsCabinetTempName(m.Name);
            var rowTemp = string.Equals(m.Unit, "℃", StringComparison.OrdinalIgnoreCase) && !isCoolingTemp && !isChamberTemp && !isCabinetTemp && m.Numeric is double mt
                ? $"{mt:0.0}"
                : tempStr;
            var rowCoolTemp = string.Equals(m.Unit, "℃", StringComparison.OrdinalIgnoreCase) && isCoolingTemp && m.Numeric is double mct
                ? $"{mct:0.0}"
                : coolTempStr;
            var rowHum = (string.Equals(m.Unit, "%RH", StringComparison.OrdinalIgnoreCase) || string.Equals(m.Unit, "RH", StringComparison.OrdinalIgnoreCase)) && m.Numeric is double mh
                ? mh.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                : humStr;
            var rowCoolFlow = (string.Equals(m.Unit, "L/min", StringComparison.OrdinalIgnoreCase) || string.Equals(m.Unit, "LPM", StringComparison.OrdinalIgnoreCase)) && m.Numeric is double mcf
                ? mcf.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                : coolFlowStr;

            rows.Add(new MeasurementTraceRow
            {
                RowIndex = nextRow++,
                Time = time,
                VoltText = rowVolt,
                TempText = rowTemp,
                HumidityText = rowHum,
                CoolingTempText = rowCoolTemp,
                CoolingFlowText = rowCoolFlow,
                SeqNo = roundNo,
                Function = function,
                StepNo = $"{result.ItemId} · {m.Name}",
                Command = StripCanChannelPrefix(raw?.Request),
                Response = TrimCanResponse(raw?.Response),
                Data = StripCanChannelPrefix(m.Value),
                LimitMin = minStr,
                LimitMax = maxStr,
                Unit = m.Unit ?? "",
                Result = resultLabel,
                ResultLevel = level,
                ParentRow = parentRow,
            });
        }
        return rows;
    }

    private static readonly Regex CanPrefixRegex = new(@"^CAN\d+\s+(?:CANFDB|CANFD|CAN)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MaxUiCellChars = 2048;

    /// <summary>去除“CAN1 CAN / CAN2 CANFDB ”等总线通道名与协议前缀，只保留报文帧内容本身，并对超长字符串做 UI 保护截断。</summary>
    internal static string StripCanChannelPrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = CanPrefixRegex.Replace(text.TrimStart(), "");
        return cleaned.Length > MaxUiCellChars
            ? string.Concat(cleaned.AsSpan(0, MaxUiCellChars), $" …(+{cleaned.Length - MaxUiCellChars} chars)")
            : cleaned;
    }

    internal static string TrimCanResponse(string? text) => StripCanChannelPrefix(text).Trim();

    internal static bool IsCabinetTempName(string name) =>
        name.Contains("Cabinet", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Rack", StringComparison.OrdinalIgnoreCase)
        || name.Contains("机柜", StringComparison.OrdinalIgnoreCase);

    /// <summary>从测试结果中单独提取机柜温度传感器读数。</summary>
    public static double? ExtractCabinetTemp(TestResult result)
    {
        double? cabinetTemp = null;
        foreach (var m in result.Measurements)
        {
            if (string.Equals(m.Unit, "℃", StringComparison.OrdinalIgnoreCase) && m.Numeric is double t && IsCabinetTempName(m.Name))
                cabinetTemp = t;
        }
        return cabinetTemp;
    }
}

/// <summary>六工位测试项状态与结果对比矩阵的一行（对应序列中的一个测试项）。</summary>
public sealed class StationMatrixRow
{
    public int Index { get; init; }
    public string ItemId { get; init; } = "";
    public string Name { get; init; } = "";
    public IReadOnlyList<StationStepCell> Cells { get; init; } = Array.Empty<StationStepCell>();
}

/// <summary>
/// DV 工位卡片：工位配置（启用、ECU 地址）与本工位的运行状态和结果。
/// 配置直接写入工程文件中的 <see cref="StationConfig"/>。
/// </summary>
public partial class StationViewModel : ObservableObject
{
    public const int MaxResultRows = 2000;
    /// <summary>每个 Module 结果表最多保留的行数。一轮 FCT（约 1000 步）展开后约 1500 行，留足余量保证整轮可查。</summary>
    public const int MaxTraceRows = 5000;
    private readonly Dictionary<string, StationStepCell> _cellById = new(StringComparer.OrdinalIgnoreCase);

    public StationConfig Config { get; }
    public int Index => Config.Index;

    /// <summary>本工位最近一次执行的结果行（切换选中工位时显示到“测试结果”页）。</summary>
    public List<ResultRow> Results { get; } = new();
    /// <summary>Module 页签按测量项展开的执行明细跟踪行。</summary>
    public ObservableCollection<MeasurementTraceRow> TraceRows { get; } = new();
    /// <summary>本工位各测试项的实时状态单元（供卡片状态点阵与 6 工位对比矩阵绑定）。</summary>
    public ObservableCollection<StationStepCell> StepCells { get; } = new();
    /// <summary>测试项 ID → 状态（切换选中工位时刷新测试树）。</summary>
    public Dictionary<string, TestStatus> ItemStatus { get; } = new();
    public RunRecord? LastRun { get; set; }
    public string CurrentItemId { get; private set; } = "";
    public string? LastPhaseCounter { get; internal set; }
    public string StepCounter => !Enabled ? "—" : LastPhaseCounter ?? $"{Done} / {Total}";
    public double? LatestVolt { get; private set; }
    public double? LatestTemp { get; private set; }
    public double? LatestCabinetTemp { get; private set; }
    public double? LatestCurrMa { get; private set; }
    public double? LatestChamberTemp { get; private set; }
    public double? LatestHumidity { get; private set; }
    public double? LatestCoolingTemp { get; private set; }
    public double? LatestCoolingFlow { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(EcuConnectionText), nameof(DutConnectionToolTip))] private bool _ecuConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentConnectionText), nameof(DutConnectionToolTip))] private bool _agentConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EthOnlineCount), nameof(DutConnectionToolTip))] private bool _ethT1P5Online;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EthOnlineCount), nameof(DutConnectionToolTip))] private bool _ethT1P6Online;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EthOnlineCount), nameof(DutConnectionToolTip))] private bool _ethTxOnline;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DutConnectionToolTip))] private string _ethT1P5Endpoint = "192.168.246.201";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DutConnectionToolTip))] private string _ethT1P6Endpoint = "192.168.246.202";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DutConnectionToolTip))] private string _ethTxEndpoint = "172.20.20.33";

    /// <summary>界面上的统一名称：Module 1..6（原 DUT1 / Station 1 / 工位 1 三种叫法合并为一种）。</summary>
    public string ModuleLabel => $"Module {Index + 1}";
    public string DutLabel => ModuleLabel;
    public int EthOnlineCount => (EthT1P5Online ? 1 : 0) + (EthT1P6Online ? 1 : 0) + (EthTxOnline ? 1 : 0);
    public string EcuConnectionText => Loc.T(EcuConnected ? "Conn.EcuConnected" : "Conn.EcuDisconnected");
    public string AgentConnectionText => Loc.T(AgentConnected ? "Conn.AgentConnected" : "Conn.AgentDisconnected");
    public string DutConnectionToolTip =>
        $"{DutLabel}{(Enabled ? "" : $" ({Loc.T("Status.Disabled")})")} · " +
        $"T1-1 ({EthT1P5Endpoint}): {OnlineWord(EthT1P5Online)} | " +
        $"T1-2 ({EthT1P6Endpoint}): {OnlineWord(EthT1P6Online)} | " +
        $"TX ({EthTxEndpoint}): {OnlineWord(EthTxOnline)}";
    private static string OnlineWord(bool online) => Loc.T(online ? "Conn.Online" : "Conn.Offline");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private bool _isBusy;
    [ObservableProperty] private string _currentStep = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private int _done;
    [ObservableProperty] private int _total = 1;
    [ObservableProperty] private double _batchPercent;
    [ObservableProperty] private string _batchPercentText = "0%";
    [ObservableProperty] private string _batchProgressText = Loc.T("Status.IdleText");
    [ObservableProperty] private string _mis = "—";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverallLabel), nameof(ModuleTabStatus))]
    private string _overall = "—";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private int _passCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private int _failCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private int _warnCount;

    // 按“工位 × 轮次”统计的最终结果次数：一轮里任一项失败记 FAIL，全部通过记 PASS，没有通过项也没有失败项记 WARN。
    // 与上面的测试项计数分开，跨轮累计；只在重新载入步骤（新一批测试开始）时清零。
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private int _finalPassCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus), nameof(OverallLabel))] private int _finalFailCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus), nameof(OverallLabel))] private int _finalWarnCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModuleTabStatus))] private bool _hasRunningFailWarning;
    private bool _roundHasResult, _roundHasPass, _roundHasFail, _roundMissingRequired;

    /// <summary>按整轮结果文字计入一次最终结果（PASS / FAIL / ERROR 计入，ABORT 不计，其余记 WARN）。</summary>
    public void CountFinalResult(string? overall)
    {
        ClearRoundFlags();
        switch (overall)
        {
            case "PASS": FinalPassCount++; break;
            case "FAIL" or "ERROR": FinalFailCount++; break;
            case "ABORT" or "Running" or "—" or null or "": break;
            default: FinalWarnCount++; break;
        }
    }

    /// <summary>循环测试：一轮结束时按本轮测试项结果计入一次最终结果。中止的未完成轮次只在已出现失败时记 FAIL。</summary>
    public void CommitRoundResult(bool aborted)
    {
        if (_roundHasResult)
        {
            if (_roundHasFail) FinalFailCount++;
            else if (aborted) { }
            else if (_roundMissingRequired) FinalWarnCount++;
            else if (_roundHasPass) FinalPassCount++;
            else FinalWarnCount++;
        }
        ClearRoundFlags();
    }

    public void ResetFinalCounts()
    {
        FinalPassCount = FinalFailCount = FinalWarnCount = 0;
        HasRunningFailWarning = false;
        ClearRoundFlags();
    }

    /// <summary>测试运行中复位该工位状态灯告警（恢复为蓝色），不影响真实 FAIL 计数与最终判定。</summary>
    public void ResetRunningLed() => HasRunningFailWarning = false;

    private void ClearRoundFlags() => _roundHasResult = _roundHasPass = _roundHasFail = _roundMissingRequired = false;

    /// <summary>Module 页签 LED 状态（未开始/未启用灰，测试中蓝，测试中出现 FAIL 变黄，结束 PASS 绿，结束 FAIL 红）。</summary>
    public TestStatus ModuleTabStatus => !Enabled ? TestStatus.NotRun
        : IsBusy ? (HasRunningFailWarning ? TestStatus.Warn : TestStatus.Running)
        : FailCount > 0 || FinalFailCount > 0 || Overall is "FAIL" or "ERROR" or "ABORT" ? TestStatus.Fail
        : Overall == "PARTIAL" || FinalWarnCount > 0 ? TestStatus.Warn
        : (Done > 0 || FinalPassCount > 0) && Overall == "PASS" ? TestStatus.Pass
        : TestStatus.NotRun;

    private readonly Func<UtsBenchConfig>? _getUts;

    /// <summary>启用状态变化（用于刷新汇总）。</summary>
    public event Action? EnabledChanged;
    /// <summary>工位配置变化（名称、启用状态、ECU IP 或 TX IP）。</summary>
    public event Action? ConfigChanged;

    public StationViewModel(StationConfig config, Func<UtsBenchConfig>? getUts = null)
    {
        Config = config;
        _getUts = getUts;
    }

    public string Name
    {
        get => Config.Name;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? $"Station {Index + 1}" : value.Trim();
            if (Config.Name == next) return;
            Config.Name = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
            foreach (var cell in StepCells) cell.StationName = DisplayName;
            ConfigChanged?.Invoke();
        }
    }

    /// <summary>
    /// 显示名：默认名（空或 “Station N”）统一显示为 “Module N”；用户自定义过的名称原样显示。
    /// 存储的 Name 不改，报告、绑定和旧工程文件仍按原值工作。
    /// </summary>
    public string DisplayName => IsDefaultStationName(Name) ? ModuleLabel : Name;

    private static bool IsDefaultStationName(string? name) =>
        string.IsNullOrWhiteSpace(name) || DefaultStationNameRegex().IsMatch(name.Trim());

    [GeneratedRegex(@"^(Station|DUT|Module|工位)\s*_?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultStationNameRegex();
    // 卡片标题是整批判定。保留 Overall 供本轮统计和每轮报告使用。
    public string OverallLabel => Overall is "ERROR" or "ABORT" ? Overall
        : FinalFailCount > 0 ? "FAIL"
        : FinalWarnCount > 0 && Overall == "PASS" ? "WARN" : Overall;

    public bool Enabled
    {
        get => Config.Enabled;
        set
        {
            if (Config.Enabled == value) return;
            Config.Enabled = value;
            foreach (var cell in StepCells) cell.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DutConnectionToolTip));
            OnPropertyChanged(nameof(ModuleTabStatus));
            EnabledChanged?.Invoke();
            ConfigChanged?.Invoke();
        }
    }

    /// <summary>产品 IP 变化（用于刷新地址冲突提示）。</summary>
    public event Action? EcuIpChanged;

    /// <summary>该工位产品的 DoIP 地址，在“工程设置 → DV 工位产品 IP”里填写。</summary>
    public string EcuIp
    {
        get => Config.EcuIp;
        set
        {
            var next = (value ?? "").Trim();
            if (Config.EcuIp == next) return;
            Config.EcuIp = next;
            OnPropertyChanged();
            EcuIpChanged?.Invoke();
            ConfigChanged?.Invoke();
        }
    }

    public int EcuPort
    {
        get => Config.EcuPort;
        set
        {
            if (Config.EcuPort == value) return;
            Config.EcuPort = value;
            OnPropertyChanged();
            ConfigChanged?.Invoke();
        }
    }

    public string AgentIp
    {
        get => Config.AgentIp;
        set
        {
            var next = (value ?? "").Trim();
            if (Config.AgentIp == next) return;
            Config.AgentIp = next;
            OnPropertyChanged();
            ConfigChanged?.Invoke();
        }
    }

    public int AgentPort
    {
        get => Config.AgentPort;
        set
        {
            if (Config.AgentPort == value) return;
            Config.AgentPort = value;
            OnPropertyChanged();
            ConfigChanged?.Invoke();
        }
    }

    /// <summary>该工位 EthP7（100M TX 直连）源网卡 IP 或末段尾号，存于 <see cref="UtsBenchConfig.TxIpEndP7"/>。</summary>
    public string TxIpEndP7
    {
        get => ReadUtsStationList(uts => uts.TxIpEndP7);
        set => WriteUtsStationList(uts => uts.TxIpEndP7, value, nameof(TxIpEndP7));
    }

    /// <summary>该工位 EthP8（T1 VLAN）源网卡 IP 或末段尾号，存于 <see cref="UtsBenchConfig.TxIpEndP8"/>。</summary>
    public string TxIpEndP8
    {
        get => ReadUtsStationList(uts => uts.TxIpEndP8);
        set => WriteUtsStationList(uts => uts.TxIpEndP8, value, nameof(TxIpEndP8));
    }

    /// <summary>导入外部台架配置后刷新工位 TX IP 绑定显示。</summary>
    internal void NotifyTxIpsChanged()
    {
        OnPropertyChanged(nameof(TxIpEndP7));
        OnPropertyChanged(nameof(TxIpEndP8));
    }

    private string ReadUtsStationList(Func<UtsBenchConfig, List<string>> selector)
    {
        var uts = _getUts?.Invoke();
        if (uts is null || Index < 0) return "";
        uts.EnsureStationBts();
        var list = selector(uts);
        return Index < list.Count ? list[Index] ?? "" : "";
    }

    private void WriteUtsStationList(Func<UtsBenchConfig, List<string>> selector, string? value, string propertyName)
    {
        var uts = _getUts?.Invoke();
        if (uts is null || Index < 0) return;
        uts.EnsureStationBts();
        var list = selector(uts);
        if (Index >= list.Count) return;
        var next = (value ?? "").Trim();
        if (string.Equals(list[Index], next, StringComparison.Ordinal)) return;
        list[Index] = next;
        OnPropertyChanged(propertyName);
        ConfigChanged?.Invoke();
    }

    /// <summary>设置本轮实际执行的步骤数，并重建本工位的测试项状态单元。</summary>
    public void SetSteps(IReadOnlyCollection<TestItemDefinition> sequence, bool resetBatch = true)
    {
        Total = sequence.Count;
        BatchPercent = 0;
        BatchPercentText = "0%";
        BatchProgressText = Loc.T("Status.IdleText");
        StepCells.Clear();
        _cellById.Clear();
        foreach (var item in sequence)
        {
            var cell = new StationStepCell
            {
                StationIndex = Index,
                StationName = DisplayName,
                ItemId = item.Id,
                ItemName = item.Name,
                Enabled = Enabled,
            };
            StepCells.Add(cell);
            _cellById[item.Id] = cell;
        }
        if (resetBatch) ResetFinalCounts();
        Reset();
    }

    private int _traceRowCounter;

    // 配置窗口重建测试树时会清空结果集合。仅保留有上限的界面数据，不恢复连接或设备状态。
    internal Action<StationViewModel> CaptureResultDisplay()
    {
        var results = Results.ToArray();
        var traces = TraceRows.ToArray();
        var statuses = ItemStatus.ToArray();
        var cells = StepCells.ToArray();
        var counters = (Done, Total, PassCount, FailCount, WarnCount, FinalPassCount, FinalFailCount, FinalWarnCount);
        var display = (LastRun, Mis, Overall, CurrentStep, BatchPercent, BatchPercentText, BatchProgressText, _traceRowCounter, LastPhaseCounter);
        return station =>
        {
            station.Results.Clear();
            station.Results.AddRange(results);
            station.TraceRows.Clear();
            foreach (var row in traces) station.TraceRows.Add(row);
            station.ItemStatus.Clear();
            foreach (var (id, status) in statuses) station.ItemStatus[id] = status;
            station.StepCells.Clear();
            station._cellById.Clear();
            foreach (var cell in cells)
            {
                cell.Enabled = station.Enabled;
                cell.StationName = station.DisplayName;
                station.StepCells.Add(cell);
                station._cellById[cell.ItemId] = cell;
            }
            (station.Done, station.Total, station.PassCount, station.FailCount, station.WarnCount,
                station.FinalPassCount, station.FinalFailCount, station.FinalWarnCount) = counters;
            (station.LastRun, station.Mis, station.Overall, station.CurrentStep, station.BatchPercent,
                station.BatchPercentText, station.BatchProgressText, station._traceRowCounter, station.LastPhaseCounter) = display;
        };
    }

    /// <summary>清空运行状态（开始新一轮执行前，或切换产品 / 工程后）。</summary>
    public void Reset()
    {
        LastPhaseCounter = null;
        _traceRowCounter = 0;
        Results.Clear();
        TraceRows.Clear();
        ItemStatus.Clear();
        LastRun = null;
        CurrentItemId = "";
        LatestVolt = null;
        LatestTemp = null;
        LatestCabinetTemp = null;
        LatestCurrMa = null;
        LatestChamberTemp = null;
        LatestHumidity = null;
        LatestCoolingTemp = null;
        LatestCoolingFlow = null;
        IsBusy = false;
        CurrentStep = Loc.T("Status.IdleText");
        Done = 0;
        Mis = "—";
        Overall = "—";
        PassCount = FailCount = WarnCount = 0;
        ClearRoundFlags();
        foreach (var cell in StepCells)
        {
            cell.Status = TestStatus.NotRun;
            cell.Enabled = Enabled;
            cell.Message = "";
            cell.DurationText = "";
            cell.ValueSummary = "";
            cell.DetailSummary = "";
            cell.ResultRow = null;
        }
    }

    /// <summary>循环测试进入新一轮/新一次循环时刷新界面明细与步骤状态（保留累计计数与最新遥测，完整日志仍在磁盘记录）。</summary>
    public void RefreshForNewCyclePass()
    {
        _traceRowCounter = 0;
        Results.Clear();
        TraceRows.Clear();
        ItemStatus.Clear();
        CurrentItemId = "";
        foreach (var cell in StepCells)
        {
            cell.Status = TestStatus.NotRun;
            cell.Message = "";
            cell.DurationText = "";
            cell.ValueSummary = "";
            cell.DetailSummary = "";
            cell.ResultRow = null;
        }
    }

    public void OnStarted()
    {
        IsBusy = true;
        CurrentStep = Loc.T("Status.WaitingStep");
        Overall = "Running";
    }

    public void OnItemStarted(TestItemDefinition item)
    {
        CurrentStep = Loc.F("Status.StepOfTotal", Math.Min(Done + 1, Total), Total, item.Name);
        MarkStepRunning(item);
    }

    internal void MarkStepRunning(TestItemDefinition item)
    {
        CurrentItemId = item.Id;
        ItemStatus[item.Id] = TestStatus.Running;
        if (_cellById.TryGetValue(item.Id, out var cell))
        {
            cell.Status = TestStatus.Running;
            cell.Message = "";
            cell.DurationText = "";
            cell.ValueSummary = "";
            cell.DetailSummary = "";
            cell.ResultRow = null;
        }
    }

    internal void AbortRunningStep()
    {
        if (ItemStatus.GetValueOrDefault(CurrentItemId) != TestStatus.Running) return;
        ItemStatus[CurrentItemId] = TestStatus.Aborted;
        if (_cellById.TryGetValue(CurrentItemId, out var cell))
        {
            cell.Status = TestStatus.Aborted;
        }
    }

    public ResultRow OnItemFinished(
        TestItemDefinition item,
        TestResult result,
        int roundNo = 1,
        double? fallbackVolt = null,
        double? fallbackTemp = null,
        double? fallbackHumidity = null)
    {
        ItemStatus[item.Id] = result.Status;
        if (result.Status != TestStatus.Aborted) Done++;
        var row = new ResultRow { Index = Results.Count + 1, Result = result };
        if (Results.Count >= MaxResultRows)
            Results.RemoveRange(0, Results.Count - MaxResultRows + 1);
        Results.Add(row);
        ExtractTelemetrySnapshot(result, out var volt, out var temp, out var currMa,
            out var chamberTemp, out var humidity, out var coolingTemp, out var coolingFlow);
        if (volt is not null) LatestVolt = volt;
        if (temp is not null) LatestTemp = temp;
        if (MeasurementTraceRow.ExtractCabinetTemp(result) is double cabinetTemp)
            LatestCabinetTemp = cabinetTemp;
        if (currMa is not null) LatestCurrMa = currMa;
        if (chamberTemp is not null) LatestChamberTemp = chamberTemp;
        if (humidity is not null) LatestHumidity = humidity;
        if (coolingTemp is not null) LatestCoolingTemp = coolingTemp;
        if (coolingFlow is not null) LatestCoolingFlow = coolingFlow;
        var expanded = MeasurementTraceRow.ExpandWithRound(_traceRowCounter + 1, roundNo, result,
            LatestVolt ?? fallbackVolt,
            LatestCabinetTemp ?? fallbackTemp ?? LatestTemp,
            LatestHumidity ?? fallbackHumidity,
            LatestCoolingTemp, LatestCoolingFlow, row);
        _traceRowCounter += expanded.Count;
        // 长周期 DV 严格封顶 TraceRows，防止 6 工位 × 数月运行导致 UI DataGrid 与 ParentRow 强引用链 OOM
        var overflow = TraceRows.Count + expanded.Count - MaxTraceRows;
        if (overflow > 0)
        {
            var drop = Math.Min(TraceRows.Count, overflow + 200);
            for (var d = 0; d < drop; d++) TraceRows.RemoveAt(0);
        }
        foreach (var trace in expanded)
            TraceRows.Add(trace);

        switch (result.Status)
        {
            case TestStatus.Pass: PassCount++; break;
            case TestStatus.Fail or TestStatus.Error:
                FailCount++;
                HasRunningFailWarning = true;
                break;
            default: WarnCount++; break;
        }
        if (result.Status != TestStatus.Aborted)
        {
            _roundHasResult = true;
            if (FigKeyTestSuite.Core.Engine.TestContext.MissingRequiredMeasurement(item, result)) _roundMissingRequired = true;
            if (result.Status == TestStatus.Pass) _roundHasPass = true;
            else if (result.Status is TestStatus.Fail or TestStatus.Error) _roundHasFail = true;
        }
        if (_cellById.TryGetValue(item.Id, out var cell))
        {
            cell.Status = result.Status;
            cell.Message = result.Message ?? "";
            cell.DurationText = result.DurationMs > 0 ? $"{result.DurationMs:0}ms" : "";
            cell.ValueSummary = result.SummarizeValue();
            cell.DetailSummary = result.SummarizeDetails();
            cell.ResultRow = row;
        }
        return row;
    }

    /// <summary>从测试结果中抽取当前母线电压、板卡温度和电流读数（兼容旧 4 参数调用）。</summary>
    public static void ExtractTelemetrySnapshot(TestResult result, out double? volt, out double? temp, out double? currMa)
        => ExtractTelemetrySnapshot(result, out volt, out temp, out currMa, out _, out _, out _, out _);

    /// <summary>从测试结果中抽取电压、板温、电流及温箱/湿度/水冷遥测快照。</summary>
    public static void ExtractTelemetrySnapshot(
        TestResult result,
        out double? volt,
        out double? temp,
        out double? currMa,
        out double? chamberTemp,
        out double? humidity,
        out double? coolingTemp,
        out double? coolingFlow)
    {
        volt = null;
        temp = null;
        currMa = null;
        chamberTemp = null;
        humidity = null;
        coolingTemp = null;
        coolingFlow = null;
        foreach (var m in result.Measurements)
        {
            if (string.Equals(m.Unit, "V", StringComparison.OrdinalIgnoreCase) && m.Numeric is double v && v > 5)
                volt = v;
            else if (string.Equals(m.Unit, "℃", StringComparison.OrdinalIgnoreCase) && m.Numeric is double t)
            {
                if (m.Name.Contains("Chamber", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("温箱", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("环境", StringComparison.OrdinalIgnoreCase))
                    chamberTemp = t;
                else if (m.Name.Contains("Cool", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("水冷", StringComparison.OrdinalIgnoreCase))
                    coolingTemp = t;
                else if (!MeasurementTraceRow.IsCabinetTempName(m.Name))
                    temp = t;
            }
            else if ((string.Equals(m.Unit, "%RH", StringComparison.OrdinalIgnoreCase) || string.Equals(m.Unit, "RH", StringComparison.OrdinalIgnoreCase)
                      || (string.Equals(m.Unit, "%", StringComparison.OrdinalIgnoreCase) && (m.Name.Contains("Humid", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("湿", StringComparison.OrdinalIgnoreCase))))
                     && m.Numeric is double h)
            {
                humidity = h;
            }
            else if ((string.Equals(m.Unit, "L/min", StringComparison.OrdinalIgnoreCase) || string.Equals(m.Unit, "LPM", StringComparison.OrdinalIgnoreCase)
                      || (m.Name.Contains("Flow", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("流量", StringComparison.OrdinalIgnoreCase)))
                     && m.Numeric is double cf)
            {
                coolingFlow = cf;
            }
            else if (string.Equals(m.Unit, "mA", StringComparison.OrdinalIgnoreCase) && m.Numeric is double ma)
                currMa = ma;
            else if (string.Equals(m.Unit, "A", StringComparison.OrdinalIgnoreCase) && m.Numeric is double a)
                currMa = a * 1000.0;
            else if (m.Name.Contains("Power-On", StringComparison.OrdinalIgnoreCase))
            {
                var token = m.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (double.TryParse(token, System.Globalization.CultureInfo.InvariantCulture, out var pv))
                    volt = pv;
            }
        }
    }

    public void OnFinished(RunRecord run)
    {
        LastRun = run;
        IsBusy = false;
        CurrentItemId = "";
        CurrentStep = !string.IsNullOrEmpty(run.PersistenceError)
            ? FigKeyTestSuite.App.Localization.Loc.F("Status.ResultNotSaved", run.PersistenceError)
            : FigKeyTestSuite.App.Localization.Loc.T(run.Aborted ? "Status.RoundAborted" : "Status.RoundFinished");
        Overall = run.Overall;
        CountFinalResult(run.Aborted ? "ABORT" : run.Overall);
        if (!string.IsNullOrEmpty(run.Mis)) Mis = run.Mis;
    }

    /// <summary>内存告警时主动收缩界面明细缓冲（保留最近 500 条供现场查看，完整数据已在磁盘落盘）。</summary>
    public void TrimUiBuffersForMemoryPressure(int keepRows = 500)
    {
        if (Results.Count > keepRows)
            Results.RemoveRange(0, Results.Count - keepRows);
        while (TraceRows.Count > keepRows)
            TraceRows.RemoveAt(0);
    }
}
