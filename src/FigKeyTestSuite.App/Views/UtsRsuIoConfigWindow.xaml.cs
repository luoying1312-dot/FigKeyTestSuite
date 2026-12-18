using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Comm.Fengke;
using FigKeyTestSuite.Core.Comm.Rsu;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.App.Views;

/// <summary>配置表行的公共部分：属性变更通知和校验结果。</summary>
public abstract class RsuConfigRowBase : INotifyPropertyChanged
{
    private int _module = 1;
    private string _check = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Module { get => _module; set => Set(ref _module, value); }

    /// <summary>校验结果（空 = 没问题）。</summary>
    public string Check { get => _check; set => Set(ref _check, value ?? ""); }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }

    protected void OnChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    internal void AddCheck(string text) => Check = Check.Length == 0 ? text : Check + "；" + text;
}

/// <summary>负载卡 / DIO 卡配置表的一行：某个 Module 的脚本信号在一张卡上的一个通道。</summary>
public sealed class IoConfigRow : RsuConfigRowBase
{
    private string _signal = "";
    private string _card = "";
    private int _channel = 1;
    private string _option = "";

    public RsuIoKind Kind { get; init; } = RsuIoKind.Load;

    public string Signal
    {
        get => _signal;
        set { if (Set(ref _signal, (value ?? "").Trim())) OnChanged(nameof(ScriptUsage)); }
    }

    public string Card { get => _card; set => Set(ref _card, (value ?? "").Trim()); }

    public int Channel { get => _channel; set => Set(ref _channel, value); }

    /// <summary>负载卡：L1NC / L1NO / L2NC / L2NO；DIO：HIGH（高电平有效）/ LOW（低电平有效）。</summary>
    public string Option { get => _option; set => Set(ref _option, (value ?? "").Trim().ToUpperInvariant()); }

    public string ScriptUsage => Signal.Length == 0 ? "" : $"Relay  {Signal}-T  /  {Signal}-F";

    public IoConfigRow Clone() => new() { Kind = Kind, Module = Module, Signal = Signal, Card = Card, Channel = Channel, Option = Option };
}

/// <summary>PWM 卡（P 卡）配置表的一行：某个 Module 的 PWM 信号用的输出通道和回读通道。</summary>
public sealed class PwmConfigRow : RsuConfigRowBase
{
    private string _signal = RsuIoConfig.DefaultPwmSignal;
    private string _outCard = "PWMO45-1";
    private int _outChannel = 1;
    private string _inCard = "PWMI45-1";
    private int _inChannel = 1;

    public string Signal
    {
        get => _signal;
        set { if (Set(ref _signal, (value ?? "").Trim())) OnChanged(nameof(ScriptUsage)); }
    }

    public string OutCard { get => _outCard; set => Set(ref _outCard, (value ?? "").Trim()); }
    public int OutChannel { get => _outChannel; set => Set(ref _outChannel, value); }

    /// <summary>回读卡（PWMI45）；为空时 PWM 步骤只输出、不回读判定。</summary>
    public string InCard { get => _inCard; set => Set(ref _inCard, (value ?? "").Trim()); }
    public int InChannel { get => _inChannel; set => Set(ref _inChannel, value); }

    public string ScriptUsage => Signal.Length == 0 ? ""
        : Signal.Equals(RsuIoConfig.DefaultPwmSignal, StringComparison.OrdinalIgnoreCase) ? "PWM  200|50" : $"PWM  200|50|{Signal}";

    public PwmConfigRow Clone() => new() { Module = Module, Signal = Signal, OutCard = OutCard, OutChannel = OutChannel, InCard = InCard, InChannel = InChannel };
}

/// <summary>AI 采集卡配置表的一行：某个 Module 的脚本信号读哪路 AI45 通道，以及换算成工程值的倍率、偏移、单位。</summary>
public sealed class AiConfigRow : RsuConfigRowBase
{
    private string _signal = RsuIoConfig.DefaultAiSignal;
    private string _card = "AI45-1";
    private int _channel = 1;
    private double _gain = 1;
    private double _offset;
    private string _unit = "";

    public string Signal
    {
        get => _signal;
        set { if (Set(ref _signal, (value ?? "").Trim())) OnChanged(nameof(ScriptUsage)); }
    }

    public string Card { get => _card; set => Set(ref _card, (value ?? "").Trim()); }
    public int Channel { get => _channel; set => Set(ref _channel, value); }
    public double Gain { get => _gain; set { if (Set(ref _gain, value)) OnChanged(nameof(Range)); } }
    public double Offset { get => _offset; set { if (Set(ref _offset, value)) OnChanged(nameof(Range)); } }

    /// <summary>工程值单位，空为 V。</summary>
    public string Unit { get => _unit; set { if (Set(ref _unit, (value ?? "").Trim())) OnChanged(nameof(Range)); } }

    /// <summary>AI45 输入 ±10 V 对应的工程值范围。</summary>
    public string Range
    {
        get
        {
            var a = -10 * Gain + Offset;
            var b = 10 * Gain + Offset;
            var unit = Unit.Length == 0 ? "V" : Unit;
            return $"{Math.Min(a, b).ToString("0.###", CultureInfo.InvariantCulture)} … {Math.Max(a, b).ToString("0.###", CultureInfo.InvariantCulture)} {unit}";
        }
    }

    public string ScriptUsage => Signal.Length == 0 ? ""
        : Signal.Equals(RsuIoConfig.DefaultAiSignal, StringComparison.OrdinalIgnoreCase) ? Loc.T("Rsu.Io.Ai.DefaultUsage") : $"Voltage  {Signal}";

    public AiConfigRow Clone() => new() { Module = Module, Signal = Signal, Card = Card, Channel = Channel, Gain = Gain, Offset = Offset, Unit = Unit };
}

/// <summary>AO 输出卡配置表的一行：某个 Module 的脚本信号用哪路 AO15 通道，以及 Relay 接通 / 断开时输出的电压。</summary>
public sealed class AoConfigRow : RsuConfigRowBase
{
    private string _signal = "VREF";
    private string _card = "AO15-1";
    private int _channel = 1;
    private double _on = 5;
    private double _off;

    public string Signal
    {
        get => _signal;
        set { if (Set(ref _signal, (value ?? "").Trim())) OnChanged(nameof(ScriptUsage)); }
    }

    public string Card { get => _card; set => Set(ref _card, (value ?? "").Trim()); }
    public int Channel { get => _channel; set => Set(ref _channel, value); }

    /// <summary>接通电压（Relay -T、AO 步骤不写电压时），0–10 V。</summary>
    public double OnVolts { get => _on; set => Set(ref _on, value); }

    /// <summary>断开电压（Relay -F），0–10 V。</summary>
    public double OffVolts { get => _off; set => Set(ref _off, value); }

    public string ScriptUsage => Signal.Length == 0 ? "" : $"Relay {Signal}-T / -F  ·  AO {Signal}|3.3";

    public AoConfigRow Clone() => new() { Module = Module, Signal = Signal, Card = Card, Channel = Channel, OnVolts = OnVolts, OffVolts = OffVolts };
}

/// <summary>CAN / LIN 卡配置表的一行：一个 Module 的 CAN1 / CAN2 / LIN 通道。</summary>
public sealed class VciConfigRow : RsuConfigRowBase
{
    private string _can1 = "";
    private string _can2 = "";
    private string _lin = "";

    public int StationIndex { get; init; }
    public string ModuleText => $"Module {StationIndex + 1}";

    public string Can1 { get => _can1; set { if (Set(ref _can1, (value ?? "").Trim())) OnChanged(nameof(Cards)); } }
    public string Can2 { get => _can2; set { if (Set(ref _can2, (value ?? "").Trim())) OnChanged(nameof(Cards)); } }
    public string Lin { get => _lin; set { if (Set(ref _lin, (value ?? "").Trim())) OnChanged(nameof(Cards)); } }

    /// <summary>本 Module 用到的 FKVCI 卡（设备号和 IP）。</summary>
    public string Cards
    {
        get
        {
            var devices = new SortedSet<int>();
            foreach (var name in new[] { Can1, Can2, Lin })
            {
                if (!FkVciCanAdapter.IsFkChannel(name)) continue;
                try { devices.Add(FkVciCanAdapter.ParseChannel(name).Device); }
                catch (ArgumentException) { }
            }
            return string.Join(", ", devices.Select(d => $"{VciChassisLayout.CardModel} #{d}  {FkVciCanAdapter.DeviceIps[d]}"));
        }
    }
}

/// <summary>
/// 板卡 IO 配置：负载卡（L 卡）、DIO 卡、PWM 卡（P 卡）的脚本信号写在 RsuIo.ini（Relay 步骤 <c>信号-T</c> / <c>信号-F</c>、PWM 步骤按它切换），
/// CAN / LIN 卡页签编辑工程里各 Module 的 FKVCI 通道（每卡 6 路 CAN + 6 路 LIN）。
/// RsuIo.ini 保存时写入台架配置指定的文件（没有则在 Bench.json 同目录新建并写入 rsu.ioIniPath），先备份，立即生效；
/// CAN / LIN 通道写回工程，需要再保存工程。
/// </summary>
public partial class UtsRsuIoConfigWindow : Window
{
    private static readonly string[] LoadModes = ["L1NC", "L1NO", "L2NC", "L2NO"];
    private static readonly string[] DioLevels = ["HIGH", "LOW"];

    private readonly RsuChassisContext _context;
    private readonly ObservableCollection<IoConfigRow> _load = new();
    private readonly ObservableCollection<IoConfigRow> _dio = new();
    private readonly ObservableCollection<PwmConfigRow> _pwm = new();
    private readonly ObservableCollection<AiConfigRow> _aiRows = new();
    private readonly ObservableCollection<AoConfigRow> _aoRows = new();
    private readonly ObservableCollection<VciConfigRow> _can = new();
    private int _filterModule;
    private bool _loading;
    private bool _ioDirty;
    private bool _canDirty;

    public UtsRsuIoConfigWindow(RsuChassisContext context)
    {
        InitializeComponent();
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Track(_load, () => _ioDirty = true);
        Track(_dio, () => _ioDirty = true);
        Track(_pwm, () => _ioDirty = true);
        Track(_aiRows, () => _ioDirty = true);
        Track(_aoRows, () => _ioDirty = true);
        Track(_can, () => _canDirty = true);

        ModuleFilter.Items.Add(Loc.T("Rsu.Matrix.AllModules"));
        for (var m = 1; m <= RsuIoConfig.MaxSlot; m++)
        {
            ModuleFilter.Items.Add($"Module {m}");
            CopyTarget.Items.Add($"Module {m}");
        }
        ModuleFilter.SelectedIndex = 0;
        CopyTarget.SelectedIndex = 1;
        LoadGrid.ItemsSource = FilteredView(_load);
        DioGrid.ItemsSource = FilteredView(_dio);
        PwmGrid.ItemsSource = FilteredView(_pwm);
        AiGrid.ItemsSource = FilteredView(_aiRows);
        AoGrid.ItemsSource = FilteredView(_aoRows);
        CanGrid.ItemsSource = FilteredView(_can);
        CanGrid.IsReadOnly = _context.ApplyVciStationBindings is null;
        Load();
        UpdateToolbar();
    }

    private ICollectionView FilteredView<T>(ObservableCollection<T> rows) where T : RsuConfigRowBase
    {
        var view = new ListCollectionView(rows);
        view.Filter = o => _filterModule == 0 || o is RsuConfigRowBase r && r.Module == _filterModule;
        return view;
    }

    private void Track<T>(ObservableCollection<T> rows, Action markDirty) where T : RsuConfigRowBase
    {
        rows.CollectionChanged += (_, e) =>
        {
            if (!_loading) markDirty();
            foreach (T r in e.NewItems ?? Array.Empty<T>())
                r.PropertyChanged += (_, pe) =>
                {
                    if (_loading || pe.PropertyName is nameof(RsuConfigRowBase.Check) or nameof(IoConfigRow.ScriptUsage) or nameof(VciConfigRow.Cards) or nameof(AiConfigRow.Range)) return;
                    markDirty();
                };
        };
    }

    private enum Page { Load, Dio, Pwm, Ai, Ao, Can }

    private Page CurrentPage =>
        Tabs.SelectedItem == DioTab ? Page.Dio :
        Tabs.SelectedItem == PwmTab ? Page.Pwm :
        Tabs.SelectedItem == AiTab ? Page.Ai :
        Tabs.SelectedItem == AoTab ? Page.Ao :
        Tabs.SelectedItem == CanTab ? Page.Can : Page.Load;

    private DataGrid CurrentGrid => CurrentPage switch
    {
        Page.Dio => DioGrid,
        Page.Pwm => PwmGrid,
        Page.Ai => AiGrid,
        Page.Ao => AoGrid,
        Page.Can => CanGrid,
        _ => LoadGrid,
    };

    private DataGrid[] AllGrids => [LoadGrid, DioGrid, PwmGrid, AiGrid, AoGrid, CanGrid];

    /// <summary>负载卡 / DIO / PWM / AI / AO 五个表的全部行（写进 RsuIo.ini 的那部分）。</summary>
    private IEnumerable<RsuConfigRowBase> IoRows => _load.Concat(_dio).Cast<RsuConfigRowBase>().Concat(_pwm).Concat(_aiRows).Concat(_aoRows);

    // ============================ 列 ============================

    /// <summary>5U.ini 里配置的某类板卡名，加上默认卡名和表里已用到的卡名。</summary>
    private List<string> CardNames(RsuCardKind kind, string fallback, IEnumerable<string> used, bool allowEmpty = false)
    {
        var names = new List<string> { fallback };
        if (_context.Rsu() is { } rsu)
            names.AddRange(rsu.GetCardPositionsSnapshot().Keys.Where(n => RsuCardCatalog.TryParseCardName(n, out var t) && RsuCardCatalog.Find(t)?.Kind == kind));
        names.AddRange(used.Where(c => c.Length > 0));
        var list = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (allowEmpty) list.Insert(0, "");
        return list;
    }

    private DataGridComboBoxColumn ModuleColumn() => new()
    {
        Header = "Module",
        ItemsSource = Enumerable.Range(1, RsuIoConfig.MaxSlot).ToList(),
        SelectedItemBinding = new Binding(nameof(RsuConfigRowBase.Module)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
        Width = new DataGridLength(80),
    };

    private DataGridTextColumn TextColumn(string header, string path, double width, bool mono = false, bool readOnly = false)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus, Mode = readOnly ? BindingMode.OneWay : BindingMode.TwoWay },
            IsReadOnly = readOnly,
            Width = new DataGridLength(width),
        };
        if (mono) col.FontFamily = (System.Windows.Media.FontFamily)FindResource("Ui.Font.Mono");
        return col;
    }

    private static DataGridComboBoxColumn ComboColumn(string header, string path, IEnumerable<string> items, double width) => new()
    {
        Header = header,
        ItemsSource = items.ToList(),
        SelectedItemBinding = new Binding(path) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
        Width = new DataGridLength(width),
    };

    private DataGridTextColumn CheckColumn() => new()
    {
        Header = Loc.T("Rsu.Mx.Col.Check"),
        Binding = new Binding(nameof(RsuConfigRowBase.Check)),
        IsReadOnly = true,
        Width = new DataGridLength(1, DataGridLengthUnitType.Star),
        ElementStyle = new Style(typeof(TextBlock))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, FindResource("FailBrush")),
                new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap),
            },
        },
    };

    private void BuildColumns()
    {
        LoadGrid.Columns.Clear();
        LoadGrid.Columns.Add(ModuleColumn());
        LoadGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Signal"), nameof(IoConfigRow.Signal), 150));
        LoadGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.LoadCard"), nameof(IoConfigRow.Card), CardNames(RsuCardKind.Load, "L2402-1", _load.Select(r => r.Card)), 110));
        LoadGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Channel"), nameof(IoConfigRow.Channel), 70, mono: true));
        LoadGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.LoadMode"), nameof(IoConfigRow.Option), LoadModes, 100));
        LoadGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Script"), nameof(IoConfigRow.ScriptUsage), 230, mono: true, readOnly: true));
        LoadGrid.Columns.Add(CheckColumn());

        DioGrid.Columns.Clear();
        DioGrid.Columns.Add(ModuleColumn());
        DioGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Signal"), nameof(IoConfigRow.Signal), 150));
        DioGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.DioCard"), nameof(IoConfigRow.Card), CardNames(RsuCardKind.DigitalIo, "DIO45-1", _dio.Select(r => r.Card)), 110));
        DioGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Do"), nameof(IoConfigRow.Channel), 70, mono: true));
        DioGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.Level"), nameof(IoConfigRow.Option), DioLevels, 100));
        DioGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Script"), nameof(IoConfigRow.ScriptUsage), 230, mono: true, readOnly: true));
        DioGrid.Columns.Add(CheckColumn());

        PwmGrid.Columns.Clear();
        PwmGrid.Columns.Add(ModuleColumn());
        PwmGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Signal"), nameof(PwmConfigRow.Signal), 110));
        PwmGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.PwmOut"), nameof(PwmConfigRow.OutCard), CardNames(RsuCardKind.PwmOutput, "PWMO45-1", _pwm.Select(r => r.OutCard)), 110));
        PwmGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Channel"), nameof(PwmConfigRow.OutChannel), 70, mono: true));
        PwmGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.PwmIn"), nameof(PwmConfigRow.InCard), CardNames(RsuCardKind.PwmInput, "PWMI45-1", _pwm.Select(r => r.InCard), allowEmpty: true), 130));
        PwmGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Channel"), nameof(PwmConfigRow.InChannel), 70, mono: true));
        PwmGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Script"), nameof(PwmConfigRow.ScriptUsage), 170, mono: true, readOnly: true));
        PwmGrid.Columns.Add(CheckColumn());

        AiGrid.Columns.Clear();
        AiGrid.Columns.Add(ModuleColumn());
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Signal"), nameof(AiConfigRow.Signal), 130));
        AiGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.AiCard"), nameof(AiConfigRow.Card), CardNames(RsuCardKind.AnalogInput, "AI45-1", _aiRows.Select(r => r.Card)), 100));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Channel"), nameof(AiConfigRow.Channel), 60, mono: true));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Gain"), nameof(AiConfigRow.Gain), 70, mono: true));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Offset"), nameof(AiConfigRow.Offset), 70, mono: true));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Unit"), nameof(AiConfigRow.Unit), 60, mono: true));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Range"), nameof(AiConfigRow.Range), 150, mono: true, readOnly: true));
        AiGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Script"), nameof(AiConfigRow.ScriptUsage), 230, mono: true, readOnly: true));
        AiGrid.Columns.Add(CheckColumn());

        AoGrid.Columns.Clear();
        AoGrid.Columns.Add(ModuleColumn());
        AoGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Signal"), nameof(AoConfigRow.Signal), 140));
        AoGrid.Columns.Add(ComboColumn(Loc.T("Rsu.Io.Col.AoCard"), nameof(AoConfigRow.Card), CardNames(RsuCardKind.AnalogOutput, "AO15-1", _aoRows.Select(r => r.Card)), 100));
        AoGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.Channel"), nameof(AoConfigRow.Channel), 60, mono: true));
        AoGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.AoOn"), nameof(AoConfigRow.OnVolts), 100, mono: true));
        AoGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.AoOff"), nameof(AoConfigRow.OffVolts), 100, mono: true));
        AoGrid.Columns.Add(TextColumn(Loc.T("Rsu.Mx.Col.Script"), nameof(AoConfigRow.ScriptUsage), 280, mono: true, readOnly: true));
        AoGrid.Columns.Add(CheckColumn());

        CanGrid.Columns.Clear();
        CanGrid.Columns.Add(TextColumn("Module", nameof(VciConfigRow.ModuleText), 80, readOnly: true));
        CanGrid.Columns.Add(TextColumn("CAN1", nameof(VciConfigRow.Can1), 130, mono: true));
        CanGrid.Columns.Add(TextColumn("CAN2", nameof(VciConfigRow.Can2), 130, mono: true));
        CanGrid.Columns.Add(TextColumn("LIN", nameof(VciConfigRow.Lin), 130, mono: true));
        CanGrid.Columns.Add(TextColumn(Loc.T("Rsu.Io.Col.VciCard"), nameof(VciConfigRow.Cards), 260, mono: true, readOnly: true));
        CanGrid.Columns.Add(CheckColumn());
    }

    // ============================ 加载 ============================

    private (string Path, bool Configured)? ResolvePath()
    {
        var bench = _context.Bench();
        if (bench is null || string.IsNullOrWhiteSpace(bench.FilePath)) return null;
        return RsuCardMap.ResolvePath(bench.Rsu.IoIniPath, bench.FilePath, RsuIoConfig.DefaultFileName);
    }

    private void Load()
    {
        _loading = true;
        try
        {
            IReadOnlyList<RsuIoPoint> points;
            var resolved = ResolvePath();
            string source;
            if (resolved is { Configured: true } r && File.Exists(r.Path))
            {
                try
                {
                    points = RsuIoConfig.Parse(File.ReadLines(r.Path));
                    source = Loc.F("Rsu.Mx.FromFile", r.Path);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    points = _context.Rsu()?.GetIoMapSnapshot() ?? [];
                    source = Loc.F("Rsu.Mx.FileError", r.Path, ex.Message);
                }
            }
            else
            {
                points = _context.Rsu()?.GetIoMapSnapshot() ?? [];
                source = resolved is { } target
                    ? Loc.F(target.Configured ? "Rsu.Mx.FileMissing" : "Rsu.Io.NotConfigured", target.Path)
                    : Loc.T("Rsu.AddCfg.NoBench");
            }
            FileText.Text = source;

            _load.Clear();
            _dio.Clear();
            _pwm.Clear();
            _aiRows.Clear();
            _aoRows.Clear();
            foreach (var p in points.Where(p => p.Kind == RsuIoKind.AoOut))
                _aoRows.Add(new AoConfigRow { Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, OnVolts = p.AoOn, OffVolts = p.AoOff });
            foreach (var p in points.Where(p => p.Kind == RsuIoKind.AiIn))
                _aiRows.Add(new AiConfigRow { Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, Gain = p.Gain, Offset = p.Offset, Unit = p.Unit ?? "" });
            foreach (var p in points.Where(p => p.Kind is RsuIoKind.Load or RsuIoKind.Dio))
            {
                var row = new IoConfigRow
                {
                    Kind = p.Kind,
                    Module = p.SlotIndex,
                    Signal = p.SignalName,
                    Card = p.CardName,
                    Channel = p.Channel,
                    Option = p.Kind == RsuIoKind.Load ? RsuIoConfig.LoadModeText(p.Mode) : p.ActiveLow ? "LOW" : "HIGH",
                };
                (p.Kind == RsuIoKind.Load ? _load : _dio).Add(row);
            }
            foreach (var g in points.Where(p => p.Kind is RsuIoKind.PwmOut or RsuIoKind.PwmIn)
                         .GroupBy(p => (p.SlotIndex, Signal: p.SignalName.ToUpperInvariant())))
            {
                var output = g.FirstOrDefault(p => p.Kind == RsuIoKind.PwmOut);
                var input = g.FirstOrDefault(p => p.Kind == RsuIoKind.PwmIn);
                _pwm.Add(new PwmConfigRow
                {
                    Module = g.Key.SlotIndex,
                    Signal = g.First().SignalName,
                    OutCard = output.Card is null ? "" : output.CardName,
                    OutChannel = output.Card is null ? 1 : output.Channel,
                    InCard = input.Card is null ? "" : input.CardName,
                    InChannel = input.Card is null ? 1 : input.Channel,
                });
            }

            _can.Clear();
            foreach (var b in _context.VciStationBindings().OrderBy(b => b.StationIndex))
                _can.Add(new VciConfigRow { StationIndex = b.StationIndex, Module = b.StationIndex + 1, Can1 = b.Can1, Can2 = b.Can2, Lin = b.Lin });

            BuildColumns();
            _ioDirty = false;
            _canDirty = false;
            SetStatus(Loc.F("Rsu.Io.Loaded", _load.Count, _dio.Count, _pwm.Count, _aiRows.Count, _aoRows.Count, _can.Count));
        }
        finally
        {
            _loading = false;
        }
    }

    // ============================ 校验 ============================

    /// <summary>把负载卡 / DIO / PWM / AI 四个表转成 RsuIo.ini 点位并逐行标出问题；有问题返回 null。</summary>
    private List<RsuIoPoint>? BuildPoints(bool report = true)
    {
        var knownCards = _context.Rsu()?.GetCardPositionsSnapshot();
        var warnings = new List<string>();
        var entries = new List<(RsuConfigRowBase Row, RsuIoPoint Point)>();
        foreach (var row in IoRows) row.Check = "";

        bool CheckCard(RsuConfigRowBase row, string card, RsuIoKind kind, int channel, out RsuCardSpec? spec)
        {
            spec = null;
            if (!RsuCardCatalog.TryParseCardName(card, out var type) || RsuIoConfig.KindOf(type) != kind)
            {
                row.AddCheck(Loc.F("Rsu.Io.Err.Card", card.Length == 0 ? "-" : card));
                return false;
            }
            spec = RsuCardCatalog.Find(type)!;
            if (channel < 1 || channel > spec.Channels)
            {
                row.AddCheck(Loc.F("Rsu.Io.Err.Channel", channel, spec.Model, spec.Channels));
                return false;
            }
            if (knownCards is not null && !knownCards.ContainsKey(card)) warnings.Add(Loc.F("Rsu.Mx.Warn.CardMissing", card));
            return true;
        }

        foreach (var row in _load.Concat(_dio))
        {
            if (row.Signal.Length == 0) row.AddCheck(Loc.T("Rsu.Mx.Err.NoSignal"));
            if (row.Module is < 1 or > RsuIoConfig.MaxSlot) row.AddCheck(Loc.T("Rsu.Mx.Err.Module"));
            if (!CheckCard(row, row.Card, row.Kind, row.Channel, out var spec)) continue;
            var mode = LxiLoadMode.LoadOff;
            if (row.Kind == RsuIoKind.Load && (!RsuIoConfig.TryParseLoadMode(row.Option, out mode) || !spec!.LoadModes.Contains(mode)))
            {
                row.AddCheck(Loc.F("Rsu.Io.Err.Mode", row.Option.Length == 0 ? "-" : row.Option, spec!.Model,
                    string.Join(" / ", spec.LoadModes.Where(m => m != LxiLoadMode.LoadOff).Select(RsuIoConfig.LoadModeText))));
                continue;
            }
            if (row.Check.Length > 0) continue;
            entries.Add((row, new RsuIoPoint(row.Signal, row.Module, row.Card, (byte)row.Channel, row.Kind, mode,
                row.Kind == RsuIoKind.Dio && row.Option == "LOW")));
        }

        foreach (var row in _pwm)
        {
            if (row.Signal.Length == 0) row.AddCheck(Loc.T("Rsu.Mx.Err.NoSignal"));
            if (row.Module is < 1 or > RsuIoConfig.MaxSlot) row.AddCheck(Loc.T("Rsu.Mx.Err.Module"));
            var outOk = CheckCard(row, row.OutCard, RsuIoKind.PwmOut, row.OutChannel, out _);
            var inOk = row.InCard.Length == 0 || CheckCard(row, row.InCard, RsuIoKind.PwmIn, row.InChannel, out _);
            if (!outOk || !inOk || row.Check.Length > 0) continue;
            entries.Add((row, new RsuIoPoint(row.Signal, row.Module, row.OutCard, (byte)row.OutChannel, RsuIoKind.PwmOut)));
            if (row.InCard.Length > 0)
                entries.Add((row, new RsuIoPoint(row.Signal, row.Module, row.InCard, (byte)row.InChannel, RsuIoKind.PwmIn)));
        }

        foreach (var row in _aiRows)
        {
            if (row.Signal.Length == 0) row.AddCheck(Loc.T("Rsu.Mx.Err.NoSignal"));
            if (row.Module is < 1 or > RsuIoConfig.MaxSlot) row.AddCheck(Loc.T("Rsu.Mx.Err.Module"));
            var cardOk = CheckCard(row, row.Card, RsuIoKind.AiIn, row.Channel, out _);
            if (!double.IsFinite(row.Gain) || row.Gain == 0 || Math.Abs(row.Gain) > 10_000) row.AddCheck(Loc.T("Rsu.Io.Err.Gain"));
            if (!double.IsFinite(row.Offset) || Math.Abs(row.Offset) > 1_000_000) row.AddCheck(Loc.T("Rsu.Io.Err.Offset"));
            if (row.Unit.Length > 8 || row.Unit.Any(c => !(char.IsAsciiLetter(c) || c == '%'))) row.AddCheck(Loc.T("Rsu.Io.Err.Unit"));
            if (!cardOk || row.Check.Length > 0) continue;
            entries.Add((row, new RsuIoPoint(row.Signal, row.Module, row.Card, (byte)row.Channel, RsuIoKind.AiIn,
                Gain: row.Gain, Offset: row.Offset, Unit: row.Unit.Length == 0 ? null : row.Unit)));
        }

        foreach (var row in _aoRows)
        {
            if (row.Signal.Length == 0) row.AddCheck(Loc.T("Rsu.Mx.Err.NoSignal"));
            if (row.Module is < 1 or > RsuIoConfig.MaxSlot) row.AddCheck(Loc.T("Rsu.Mx.Err.Module"));
            var cardOk = CheckCard(row, row.Card, RsuIoKind.AoOut, row.Channel, out _);
            if (!double.IsFinite(row.OnVolts) || !double.IsFinite(row.OffVolts) ||
                row.OnVolts is < 0 or > RsuIoConfig.AoMaxVolts || row.OffVolts is < 0 or > RsuIoConfig.AoMaxVolts)
                row.AddCheck(Loc.F("Rsu.Io.Err.AoVolts", RsuIoConfig.AoMaxVolts));
            if (!cardOk || row.Check.Length > 0) continue;
            entries.Add((row, new RsuIoPoint(row.Signal, row.Module, row.Card, (byte)row.Channel, RsuIoKind.AoOut, AoOn: row.OnVolts, AoOff: row.OffVolts)));
        }

        // 同一 Module 的同一信号：不能两次用同一张卡的同一通道；PWM 信号不能和其他信号同名；一个 PWM / AI 信号只占一行
        foreach (var group in entries.GroupBy(e => (e.Point.SlotIndex, Signal: e.Point.SignalName.ToUpperInvariant())))
        {
            foreach (var dup in group.GroupBy(e => (Card: e.Point.CardName.ToUpperInvariant(), e.Point.Channel)).Where(g => g.Count() > 1))
                foreach (var (row, point) in dup) row.AddCheck(Loc.F("Rsu.Mx.Err.Conflict", point.CardName, point.Channel));
            var pwmRows = group.Where(e => e.Row is PwmConfigRow).Select(e => e.Row).Distinct().ToList();
            if (pwmRows.Count > 0 && group.Any(e => e.Row is not PwmConfigRow))
                foreach (var row in group.Select(e => e.Row).Distinct()) row.AddCheck(Loc.T("Rsu.Io.Err.PwmMixed"));
            if (pwmRows.Count > 1)
                foreach (var row in pwmRows) row.AddCheck(Loc.T("Rsu.Io.Err.PwmDup"));
            var aiRows = group.Where(e => e.Row is AiConfigRow).Select(e => e.Row).Distinct().ToList();
            if (aiRows.Count > 1)
                foreach (var row in aiRows) row.AddCheck(Loc.T("Rsu.Io.Err.AiDup"));
        }

        var bad = IoRows.Count(r => r.Check.Length > 0);
        var points = entries.Select(e => e.Point).ToList();
        if (bad == 0)
        {
            // 与读文件时同一套规则兜底
            var errors = RsuIoConfig.Validate(points);
            if (errors.Count > 0)
            {
                if (report) SetStatus(Loc.F("Rsu.Io.HasErrors", errors.Count) + "  " + errors[0]);
                return null;
            }
        }
        if (bad > 0)
        {
            if (report) SetStatus(Loc.F("Rsu.Mx.HasErrors", bad));
            return null;
        }
        var distinctWarnings = warnings.Distinct().ToList();
        if (report)
            SetStatus(Loc.F("Rsu.Mx.Valid", points.Select(p => (p.SlotIndex, p.SignalName.ToUpperInvariant())).Distinct().Count(), points.Count)
                      + (distinctWarnings.Count > 0 ? "  " + string.Join("；", distinctWarnings) : ""));
        return points;
    }

    /// <summary>校验 CAN / LIN 页签：FKVCI 通道格式、每卡 6 路 CAN / 6 路 LIN、同一 Module 两路 CAN 相同、不同 Module 抢同一通道。有问题返回 null。</summary>
    private List<VciStationBinding>? BuildVci(bool report = true)
    {
        var owners = new Dictionary<(bool Lin, string Key), VciConfigRow>();
        foreach (var row in _can) row.Check = "";
        foreach (var row in _can)
        {
            foreach (var (role, value, isLin) in new[] { ("CAN1", row.Can1, false), ("CAN2", row.Can2, false), ("LIN", row.Lin, true) })
            {
                if (value.Length == 0) continue;
                var key = value.ToUpperInvariant();
                if (FkVciCanAdapter.IsFkChannel(value))
                {
                    try
                    {
                        var (device, channel, _) = FkVciCanAdapter.ParseChannel(value);
                        var limit = isLin ? VciChassisLayout.CardLinChannels : VciChassisLayout.CardCanChannels;
                        if (channel >= limit)
                        {
                            row.AddCheck(Loc.F("Rsu.Io.Err.VciRange", role, value, limit, limit - 1));
                            continue;
                        }
                        key = FkVciCanAdapter.FormatChannel(device, channel);
                    }
                    catch (ArgumentException ex)
                    {
                        row.AddCheck($"{role}: {ex.Message}");
                        continue;
                    }
                }
                if (owners.TryGetValue((isLin, key), out var other))
                {
                    if (ReferenceEquals(other, row)) row.AddCheck(Loc.F("Rsu.Io.Err.VciSame", value));
                    else
                    {
                        row.AddCheck(Loc.F("Rsu.Io.Err.VciShared", value, other.ModuleText));
                        other.AddCheck(Loc.F("Rsu.Io.Err.VciShared", value, row.ModuleText));
                    }
                }
                else owners[(isLin, key)] = row;
            }
        }
        var bad = _can.Count(r => r.Check.Length > 0);
        if (bad > 0)
        {
            if (report) SetStatus(Loc.F("Rsu.Mx.HasErrors", bad));
            return null;
        }
        if (report) SetStatus(Loc.F("Rsu.Io.Can.Valid", _can.Count));
        return _can.Select(r => new VciStationBinding(r.StationIndex, r.Can1, r.Can2, r.Lin)).ToList();
    }

    private void SetStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";

    // ============================ 工具栏 ============================

    private void UpdateToolbar()
    {
        var can = CurrentPage == Page.Can;
        var editable = !can;
        foreach (var element in new FrameworkElement[] { AddButton, DeleteButton, CopyButton, CopyTarget, OffsetLabel, CopyOffset, ExampleButton })
            element.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        AutoVciButton.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        AutoVciButton.IsEnabled = _context.ApplyVciStationBindings is not null;
        HintText.Text = CurrentPage switch
        {
            Page.Dio => Loc.T("Rsu.Io.Hint.Dio"),
            Page.Pwm => Loc.T("Rsu.Io.Hint.Pwm"),
            Page.Ai => Loc.T("Rsu.Io.Hint.Ai"),
            Page.Ao => Loc.F("Rsu.Io.Hint.Ao", RsuIoConfig.AoMaxVolts),
            Page.Can => Loc.F("Rsu.Io.Hint.Can", VciChassisLayout.CardCanChannels, VciChassisLayout.CardLinChannels)
                        + (_context.ApplyVciStationBindings is null ? "  " + Loc.T("Rsu.Io.Can.ReadOnly") : ""),
            _ => Loc.T("Rsu.Io.Hint.Load"),
        };
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // 表格里下拉框的选择变化也会冒泡到这里
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        UpdateToolbar();
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        _filterModule = Math.Max(0, ModuleFilter.SelectedIndex);
        foreach (var grid in AllGrids)
            (grid.ItemsSource as ICollectionView)?.Refresh();
    }

    private int NewRowModule => _filterModule > 0 ? _filterModule : 1;

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        CurrentGrid.CommitEdit(DataGridEditingUnit.Row, true);
        object row;
        switch (CurrentPage)
        {
            case Page.Load:
                var load = new IoConfigRow { Kind = RsuIoKind.Load, Module = NewRowModule, Card = "L2402-1", Channel = 1, Option = "L1NO" };
                _load.Add(load);
                row = load;
                break;
            case Page.Dio:
                var dio = new IoConfigRow { Kind = RsuIoKind.Dio, Module = NewRowModule, Card = "DIO45-1", Channel = 1, Option = "HIGH" };
                _dio.Add(dio);
                row = dio;
                break;
            case Page.Pwm:
                var used = _pwm.Where(r => r.Module == NewRowModule).Select(r => r.Signal).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var name = RsuIoConfig.DefaultPwmSignal;
                for (var n = 2; used.Contains(name); n++) name = $"{RsuIoConfig.DefaultPwmSignal}{n}";
                var pwm = new PwmConfigRow { Module = NewRowModule, Signal = name, OutChannel = NewRowModule, InChannel = NewRowModule };
                _pwm.Add(pwm);
                row = pwm;
                break;
            case Page.Ai:
                var usedAi = _aiRows.Where(r => r.Module == NewRowModule).Select(r => r.Signal).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var aiName = RsuIoConfig.DefaultAiSignal;
                for (var n = 2; usedAi.Contains(aiName); n++) aiName = $"AI{n}";
                var nextChannel = _aiRows.Where(r => r.Card.Equals("AI45-1", StringComparison.OrdinalIgnoreCase)).Select(r => r.Channel).DefaultIfEmpty(0).Max() + 1;
                var ai = new AiConfigRow { Module = NewRowModule, Signal = aiName, Channel = Math.Clamp(nextChannel, 1, 45) };
                _aiRows.Add(ai);
                row = ai;
                break;
            case Page.Ao:
                var usedAo = _aoRows.Where(r => r.Module == NewRowModule).Select(r => r.Signal).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var aoName = "VREF";
                for (var n = 2; usedAo.Contains(aoName); n++) aoName = $"AO{n}";
                var nextAo = _aoRows.Where(r => r.Card.Equals("AO15-1", StringComparison.OrdinalIgnoreCase)).Select(r => r.Channel).DefaultIfEmpty(0).Max() + 1;
                var ao = new AoConfigRow { Module = NewRowModule, Signal = aoName, Channel = Math.Clamp(nextAo, 1, 15) };
                _aoRows.Add(ao);
                row = ao;
                break;
            default:
                return;
        }
        var grid = CurrentGrid;
        BuildColumns();
        grid.SelectedItem = row;
        grid.ScrollIntoView(row);
        grid.CurrentCell = new DataGridCellInfo(row, grid.Columns[1]);
        grid.Focus();
        grid.BeginEdit();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var grid = CurrentGrid;
        grid.CommitEdit(DataGridEditingUnit.Row, true);
        foreach (var row in grid.SelectedItems.OfType<object>().ToList())
        {
            switch (row)
            {
                case IoConfigRow io: (io.Kind == RsuIoKind.Load ? _load : _dio).Remove(io); break;
                case PwmConfigRow pwm: _pwm.Remove(pwm); break;
                case AiConfigRow ai: _aiRows.Remove(ai); break;
                case AoConfigRow ao: _aoRows.Remove(ao); break;
            }
        }
    }

    /// <summary>把选中行（没选时为当前筛选的 Module 全部行）复制到目标 Module，通道号整体加偏移；目标 Module 已有同名信号、同一张卡的行时覆盖。</summary>
    private void OnCopyModuleClick(object sender, RoutedEventArgs e)
    {
        var grid = CurrentGrid;
        grid.CommitEdit(DataGridEditingUnit.Row, true);
        var target = CopyTarget.SelectedIndex + 1;
        if (!int.TryParse(CopyOffset.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) || offset is < -44 or > 44)
        {
            SetStatus(Loc.T("Rsu.Mx.BadOffset"));
            return;
        }
        var selected = grid.SelectedItems.OfType<RsuConfigRowBase>().ToList();
        var count = 0;
        if (CurrentPage is Page.Load or Page.Dio)
        {
            var rows = CurrentPage == Page.Load ? _load : _dio;
            var source = selected.OfType<IoConfigRow>().ToList();
            if (source.Count == 0 && _filterModule > 0) source = rows.Where(r => r.Module == _filterModule).ToList();
            foreach (var row in source)
            {
                var copy = row.Clone();
                copy.Module = target;
                copy.Channel = row.Channel + offset;
                var existing = rows.FirstOrDefault(r => r.Module == target && r.Signal.Equals(copy.Signal, StringComparison.OrdinalIgnoreCase) &&
                                                        r.Card.Equals(copy.Card, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    existing.Channel = copy.Channel;
                    existing.Option = copy.Option;
                }
                else rows.Add(copy);
                count++;
            }
        }
        else if (CurrentPage == Page.Pwm)
        {
            var source = selected.OfType<PwmConfigRow>().ToList();
            if (source.Count == 0 && _filterModule > 0) source = _pwm.Where(r => r.Module == _filterModule).ToList();
            foreach (var row in source)
            {
                var copy = row.Clone();
                copy.Module = target;
                copy.OutChannel = row.OutChannel + offset;
                copy.InChannel = row.InChannel + offset;
                var existing = _pwm.FirstOrDefault(r => r.Module == target && r.Signal.Equals(copy.Signal, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) _pwm[_pwm.IndexOf(existing)] = copy;
                else _pwm.Add(copy);
                count++;
            }
        }
        else if (CurrentPage == Page.Ai)
        {
            var source = selected.OfType<AiConfigRow>().ToList();
            if (source.Count == 0 && _filterModule > 0) source = _aiRows.Where(r => r.Module == _filterModule).ToList();
            foreach (var row in source)
            {
                var copy = row.Clone();
                copy.Module = target;
                copy.Channel = row.Channel + offset;
                var existing = _aiRows.FirstOrDefault(r => r.Module == target && r.Signal.Equals(copy.Signal, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) _aiRows[_aiRows.IndexOf(existing)] = copy;
                else _aiRows.Add(copy);
                count++;
            }
        }
        else if (CurrentPage == Page.Ao)
        {
            var source = selected.OfType<AoConfigRow>().ToList();
            if (source.Count == 0 && _filterModule > 0) source = _aoRows.Where(r => r.Module == _filterModule).ToList();
            foreach (var row in source)
            {
                var copy = row.Clone();
                copy.Module = target;
                copy.Channel = row.Channel + offset;
                var existing = _aoRows.FirstOrDefault(r => r.Module == target && r.Signal.Equals(copy.Signal, StringComparison.OrdinalIgnoreCase) &&
                                                          r.Card.Equals(copy.Card, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) _aoRows[_aoRows.IndexOf(existing)] = copy;
                else _aoRows.Add(copy);
                count++;
            }
        }
        if (count == 0)
        {
            SetStatus(Loc.T("Rsu.Mx.CopyNothing"));
            return;
        }
        SetStatus(Loc.F("Rsu.Mx.Copied", count, target, offset));
        BuildPoints(report: false);
    }

    /// <summary>本页填入示例配置（与仿真内置的逻辑点位一致），已有行时先确认替换。</summary>
    private void OnExampleClick(object sender, RoutedEventArgs e)
    {
        CurrentGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var page = CurrentPage;
        var existing = page switch { Page.Load => _load.Count, Page.Dio => _dio.Count, Page.Pwm => _pwm.Count, Page.Ai => _aiRows.Count, Page.Ao => _aoRows.Count, _ => 0 };
        if (existing > 0 && MessageBox.Show(this, Loc.F("Rsu.Io.ExampleConfirm", existing), Loc.T("Rsu.Io.Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        FillExample(page);
        SetStatus(Loc.T("Rsu.Io.ExampleFilled"));
        BuildPoints(report: false);
    }

    private void FillExample(Page page)
    {
        var example = RsuIoConfig.Example();
        switch (page)
        {
            case Page.Load:
                _load.Clear();
                foreach (var p in example.Where(p => p.Kind == RsuIoKind.Load))
                    _load.Add(new IoConfigRow { Kind = RsuIoKind.Load, Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, Option = RsuIoConfig.LoadModeText(p.Mode) });
                break;
            case Page.Dio:
                _dio.Clear();
                foreach (var p in example.Where(p => p.Kind == RsuIoKind.Dio))
                    _dio.Add(new IoConfigRow { Kind = RsuIoKind.Dio, Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, Option = p.ActiveLow ? "LOW" : "HIGH" });
                break;
            case Page.Pwm:
                _pwm.Clear();
                for (var m = 1; m <= RsuIoConfig.MaxSlot; m++)
                    _pwm.Add(new PwmConfigRow { Module = m, OutChannel = m, InChannel = m });
                break;
            case Page.Ai:
                _aiRows.Clear();
                foreach (var p in example.Where(p => p.Kind == RsuIoKind.AiIn))
                    _aiRows.Add(new AiConfigRow { Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, Gain = p.Gain, Offset = p.Offset, Unit = p.Unit ?? "" });
                break;
            case Page.Ao:
                _aoRows.Clear();
                foreach (var p in example.Where(p => p.Kind == RsuIoKind.AoOut))
                    _aoRows.Add(new AoConfigRow { Module = p.SlotIndex, Signal = p.SignalName, Card = p.CardName, Channel = p.Channel, OnVolts = p.AoOn, OffVolts = p.AoOff });
                break;
        }
    }

    /// <summary>CAN / LIN 页签：按每卡 6 路 CAN + 6 路 LIN 重新分配（每卡带 3 个 Module）。</summary>
    private void OnAutoVciClick(object sender, RoutedEventArgs e)
    {
        CanGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (MessageBox.Show(this, Loc.F("Rsu.Io.Can.AutoConfirm", VciChassisLayout.CardCanChannels, VciChassisLayout.CardLinChannels), Loc.T("Rsu.Io.Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        foreach (var row in _can)
        {
            row.Can1 = UtsBenchConfig.DefaultVciChannel(row.StationIndex, "CAN1");
            row.Can2 = UtsBenchConfig.DefaultVciChannel(row.StationIndex, "CAN2");
            row.Lin = UtsBenchConfig.DefaultVciChannel(row.StationIndex, "LIN");
        }
        BuildVci();
    }

    private bool ConfirmDiscard() =>
        !(_ioDirty || _canDirty) ||
        MessageBox.Show(this, Loc.T("Rsu.Mx.DiscardConfirm"), Loc.T("Rsu.Io.Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (ConfirmDiscard()) Load();
    }

    private void OnValidateClick(object sender, RoutedEventArgs e)
    {
        CurrentGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (CurrentPage == Page.Can) BuildVci();
        else BuildPoints();
    }

    // ============================ 保存 ============================

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        foreach (var grid in AllGrids) grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_context.IsRunning())
        {
            SetStatus(Loc.T("Rsu.Gate.Running"));
            return;
        }
        if (!_ioDirty && !_canDirty)
        {
            SetStatus(Loc.T("Rsu.Io.NothingToSave"));
            return;
        }
        List<RsuIoPoint>? points = null;
        if (_ioDirty)
        {
            points = BuildPoints();
            if (points is null)
            {
                SelectFirstErrorTab();
                return;
            }
        }
        List<VciStationBinding>? vci = null;
        if (_canDirty)
        {
            if (_context.ApplyVciStationBindings is null)
            {
                SetStatus(Loc.T("Rsu.Io.Can.ReadOnly"));
                return;
            }
            vci = BuildVci();
            if (vci is null)
            {
                Tabs.SelectedItem = CanTab;
                return;
            }
        }

        var bench = _context.Bench();
        string? path = null;
        var configured = true;
        var body = new List<string>();
        if (points is not null)
        {
            if (bench is null || string.IsNullOrWhiteSpace(bench.FilePath) || !File.Exists(bench.FilePath))
            {
                SetStatus(Loc.T("Rsu.AddCfg.NoBench"));
                return;
            }
            (path, configured) = RsuCardMap.ResolvePath(bench.Rsu.IoIniPath, bench.FilePath, RsuIoConfig.DefaultFileName);
            body.Add(Loc.F("Rsu.Io.SaveConfirm", points.Select(p => (p.SlotIndex, p.SignalName.ToUpperInvariant())).Distinct().Count(), points.Count, path));
            if (!configured) body.Add(Loc.F("Rsu.Io.BenchNote", bench.FilePath, RsuIoConfig.DefaultFileName));
        }
        if (vci is not null) body.Add(Loc.F("Rsu.Io.Can.SaveConfirm", vci.Count));
        if (MessageBox.Show(this, string.Join("\n\n", body), Loc.T("Rsu.Io.Title"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
            return;
        if (_context.IsRunning())
        {
            SetStatus(Loc.T("Rsu.Gate.Running"));
            return;
        }

        var done = new List<string>();
        try
        {
            if (points is not null && bench is not null && path is not null)
            {
                var now = DateTime.Now;
                var backup = RsuIoConfig.Write(path, points, now);
                if (!configured)
                {
                    RsuCardMap.SetBenchRsuPath(bench.FilePath, "ioIniPath", RsuIoConfig.DefaultFileName, now);
                    bench.Rsu.IoIniPath = RsuIoConfig.DefaultFileName;
                }
                // 立即生效：当前 RSU 客户端（实机或仿真）按新文件重新加载；之后连接 / 开始测试时也按这份文件加载
                _context.Rsu()?.LoadIoMapFromIni(path);
                _ioDirty = false;
                FileText.Text = Loc.F("Rsu.Mx.FromFile", path);
                done.Add(Loc.F("Rsu.Io.Saved", points.Count, path, backup ?? "-"));
            }
            if (vci is not null)
            {
                var error = _context.ApplyVciStationBindings!(vci);
                if (error is not null)
                {
                    SetStatus(string.Join("  ", done.Append(Loc.F("Rsu.Op.Failed", "CAN / LIN", error))));
                    return;
                }
                _canDirty = false;
                done.Add(Loc.F("Rsu.Io.Can.Saved", vci.Count));
            }
            SetStatus(string.Join("  ", done));
        }
        catch (Exception ex)
        {
            SetStatus(string.Join("  ", done.Append(Loc.F("Rsu.Op.Failed", Loc.T("Rsu.Mx.Save"), ex.Message))));
        }
    }

    private void SelectFirstErrorTab()
    {
        if (_load.Any(r => r.Check.Length > 0)) Tabs.SelectedItem = LoadTab;
        else if (_dio.Any(r => r.Check.Length > 0)) Tabs.SelectedItem = DioTab;
        else if (_pwm.Any(r => r.Check.Length > 0)) Tabs.SelectedItem = PwmTab;
        else if (_aiRows.Any(r => r.Check.Length > 0)) Tabs.SelectedItem = AiTab;
        else if (_aoRows.Any(r => r.Check.Length > 0)) Tabs.SelectedItem = AoTab;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        foreach (var grid in AllGrids) grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!ConfirmDiscard()) e.Cancel = true;
        base.OnClosing(e);
    }

    /// <summary>手册截图：打开指定页签，表为空时填入示例，选中 Module 1 并校验。</summary>
    internal void ExerciseDemo(int tab)
    {
        Tabs.SelectedIndex = Math.Clamp(tab, 0, Tabs.Items.Count - 1);
        UpdateToolbar();
        var page = CurrentPage;
        if (page is Page.Load && _load.Count == 0 || page is Page.Dio && _dio.Count == 0 || page is Page.Pwm && _pwm.Count == 0 ||
            page is Page.Ai && _aiRows.Count == 0 || page is Page.Ao && _aoRows.Count == 0)
        {
            FillExample(page);
            BuildColumns();
        }
        if (page == Page.Can) BuildVci();
        else
        {
            ModuleFilter.SelectedIndex = 1;
            BuildPoints();
        }
        _ioDirty = false;
        _canDirty = false;
    }
}
