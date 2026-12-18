using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Can;
using FigKeyTestSuite.Core.Comm.Fengke;
using FigKeyTestSuite.Core.Comm.Rsu;

namespace FigKeyTestSuite.App.Views;

/// <summary>打开 RSU 机箱窗口所需的主界面状态。</summary>
public sealed class RsuChassisContext
{
    public required Func<LxiRsuClient?> Rsu { get; init; }
    public Func<bool> IsRunning { get; init; } = () => false;
    public Func<bool> IsAdmin { get; init; } = () => false;
    /// <summary>软件处于模拟测试模式：CAN / LIN 卡不访问硬件。</summary>
    public Func<bool> IsSimulation { get; init; } = () => true;
    /// <summary>当前台架配置（Bench.json），用于把扫描到的槽位写入 5U.ini、取 CAN 默认波特率。</summary>
    public Func<BenchConfig?> Bench { get; init; } = () => null;
    /// <summary>（工位索引，用途 CAN1 / CAN2 / LIN，通道名 FKVCI:设备:通道）。</summary>
    public Func<IEnumerable<(int StationIndex, string Role, string Channel)>> VciBindings { get; init; } = () => [];
    /// <summary>运行状态变化通知源：开始测试时立即关闭本窗口打开的 CAN / LIN 通道。</summary>
    public INotifyPropertyChanged? RunStateSource { get; init; }
    /// <summary>工程里各 Module 的 CAN1 / CAN2 / LIN 通道绑定（工位索引 0 起），板卡 IO 配置的 CAN / LIN 页签用。</summary>
    public Func<IReadOnlyList<VciStationBinding>> VciStationBindings { get; init; } = () => [];
    /// <summary>把 CAN / LIN 页签改好的绑定写回工程并同步到台架工位；成功返回 null，失败返回原因。为 null 时页签只读。</summary>
    public Func<IReadOnlyList<VciStationBinding>, string?>? ApplyVciStationBindings { get; init; }
}

/// <summary>一个 Module 的 FKVCI 通道绑定。</summary>
public sealed record VciStationBinding(int StationIndex, string Can1, string Can2, string Lin);


/// <summary>CAN / LIN 收发记录的一行。</summary>
public sealed record BusLogRow(string Time, string Bus, string Dir, string Id, int Dlc, string Data, string Flags);

/// <summary>机箱里的 FKVCI CAN / LIN 卡：扫描、打开通道、收发报文和记录。</summary>
public partial class UtsRsuChassisWindow
{
    private const int MaxLogRows = 500;
    private const int MaxPendingRows = 5000;
    private const int AutoScanIntervalSec = 30;

    private readonly ObservableCollection<BusLogRow> _busLog = new();
    private readonly ConcurrentQueue<BusLogRow> _busPending = new();
    private readonly Dictionary<(int Dev, int Ch), ICanAdapter> _canOpen = new();
    private readonly Dictionary<(int Dev, int Ch), FkVciLinAdapter> _linOpen = new();
    private readonly HashSet<(int Dev, int Ch)> _canPeriodic = new();
    private readonly Dictionary<(int Dev, int Ch), bool> _canTermination = new();
    private readonly ConcurrentDictionary<(bool Lin, int Dev, int Ch), long> _rxCounts = new();
    private readonly ConcurrentDictionary<(bool Lin, int Dev, int Ch), long> _txCounts = new();
    private readonly Dictionary<(int Dev, int Ch), double> _busLoad = new();
    private readonly Dictionary<(bool Lin, int Ch), TextBlock> _busStatText = new();
    private readonly object _linIoLock = new();
    private readonly DispatcherTimer _busTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
    private DataGrid? _busLogGrid;
    private ICollectionView? _busLogView;
    private IReadOnlyList<VciCardInfo> _vciCards = [];
    private IReadOnlyCollection<int>? _vciScan;
    private Func<string> _vciScanNote = () => "";
    private int? _selectedVci;
    private bool _selLin;
    private int _selCh;
    private bool _linPolling;
    private bool _busLoadPolling;
    private bool _logOnlySelected;
    private long _droppedRows;
    private int _busTick;
    private DateTime _lastAutoScan = DateTime.MinValue;

    private string _canBitrate = "";
    private string _canDataBitrate = "";
    private bool _canFd = true;
    private string _canId = "0x100";
    private bool _canExt;
    private bool _canBrs = true;
    private string _canData = "01 02 03 04 05 06 07 08";
    private string _canPeriod = "0";
    private string _linBaud = "19200";
    private string _linId = "0x3C";
    private string _linData = "01 02 03 04 05 06 07 08";
    private bool _linEnhanced = true;

    /// <summary>模拟测试模式或本机没有 fkvci 库时，CAN / LIN 卡只在软件里仿真。</summary>
    private bool VciSimulated => _context.IsSimulation() || !FkNative.IsAvailable(FkNative.VciLib);

    private bool VciHardware => !VciSimulated;

    private void InitCanLin()
    {
        var bench = _context.Bench();
        _canBitrate = (bench?.CanBitrate ?? 500_000).ToString(CultureInfo.InvariantCulture);
        _canDataBitrate = (bench?.CanDataBitrate ?? 2_000_000).ToString(CultureInfo.InvariantCulture);
        _busLogView = CollectionViewSource.GetDefaultView(_busLog);
        _busLogView.Filter = o => !_logOnlySelected || o is BusLogRow r && r.Bus == BusLabel(_selectedVci ?? -1, _selLin, _selCh);
        _busTimer.Tick += OnBusTick;
        _busTimer.Start();
        if (_context.RunStateSource is { } source) source.PropertyChanged += OnRunStateChanged;
    }

    private void CleanupCanLin()
    {
        _busTimer.Stop();
        if (_context.RunStateSource is { } source) source.PropertyChanged -= OnRunStateChanged;
        CloseAllBusChannels();
    }

    /// <summary>运行状态 / 模拟模式 / 登录用户变化。</summary>
    private void OnRunStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        var name = e.PropertyName ?? "";
        if (name.Length > 0 && name is not ("IsRunning" or "IsShuttingDown" or "IsSimulationActive" or "CurrentUserRole")) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnRunStateChanged(sender, e));
            return;
        }
        if (_closing) return;
        var hadChannels = _canOpen.Count + _linOpen.Count > 0;
        if (name == "CurrentUserRole")
        {
            // 管理员注销：实机写权限立即失效
            if (!_isAdmin()) Relock(Loc.T("Rsu.Relocked"));
        }
        else if (name == "IsSimulationActive")
        {
            // 切换模拟 / 实机：已打开的通道属于旧模式，全部关闭并重新上锁；扫描结果作废
            _opCts?.Cancel();
            if (_busy) _closeBusAfterOp = true;
            else CloseAllBusChannels();
            _vciScan = null;
            Relock(Loc.T("Rsu.ModeChangedRelocked"));
            if (hadChannels) SetStatus(Loc.T("Rsu.Can.ClosedForMode"));
        }
        else if (_isRunning())
        {
            // 测试开始：中止正在进行的操作；测试马上要打开同样的 CAN / LIN 通道，先关掉本窗口打开的
            _opCts?.Cancel();
            if (_busy) _closeBusAfterOp = true;
            else CloseAllBusChannels();
            Relock();
            if (hadChannels) SetStatus(Loc.T("Rsu.Can.ClosedForRun"));
        }
        else return;
        RebuildSlots();
        RebuildDetail();
        UpdateGateUi();
    }

    /// <summary>关闭前把本窗口打开过的 120Ω 终端电阻关掉（共享通道或复位不恢复终端电阻时，免得一直挂在 DUT 总线上）。</summary>
    private void DisposeCan((int Dev, int Ch) key, ICanAdapter adapter)
    {
        if (_canTermination.TryGetValue(key, out var on) && on && adapter is FkVciCanAdapter fk)
        {
            try { fk.SetTerminalResistor(false); } catch { }
        }
        try { adapter.Dispose(); } catch { }
    }

    private void CloseAllBusChannels()
    {
        foreach (var (key, adapter) in _canOpen)
            DisposeCan(key, adapter);
        _canOpen.Clear();
        _canPeriodic.Clear();
        _canTermination.Clear();
        lock (_linIoLock)
        {
            foreach (var lin in _linOpen.Values)
            {
                try { lin.Dispose(); } catch { }
            }
        }
        _linOpen.Clear();
    }

    private IReadOnlyList<VciCardInfo> BuildVciCards()
    {
        try
        {
            return VciChassisLayout.Build(_context.VciBindings(), _vciScan);
        }
        catch
        {
            return [];
        }
    }

    private VciCardInfo? SelectedVciCard => _selectedVci is { } d ? _vciCards.FirstOrDefault(c => c.DeviceIndex == d) : null;

    private static string BusLabel(int device, bool lin, int channel) => $"#{device} {(lin ? "LIN" : "CAN")}{channel + 1}";

    // ============================ 扫描 ============================

    /// <summary>扫描 FKVCI 设备。本进程没有打开任何 FKVCI 设备时用厂商库扫描，否则改用 ping，避免打扰正在使用的连接。</summary>
    private async Task<string> ScanVciAsync(CancellationToken ct)
    {
        if (VciSimulated)
        {
            _vciScan = VciChassisLayout.Build(_context.VciBindings(), null).Select(c => c.DeviceIndex).ToList();
            var simMode = _context.IsSimulation();
            _vciScanNote = () => simMode ? Loc.T("Rsu.Can.SimMode") : Loc.T("Rsu.Can.NoDll");
            return Loc.F("Rsu.Can.ScanSim", _vciScan.Count);
        }
        var open = FkVciCanAdapter.OpenDevices();
        int[] found;
        if (open.Length == 0)
        {
            found = await Task.Run(() => FkVciCanAdapter.ScanDevices(500), ct);
            _vciScanNote = () => Loc.T("Rsu.Can.ScanVendor");
        }
        else
        {
            found = await PingVciDevicesAsync(ct);
            found = found.Union(open).OrderBy(d => d).ToArray();
            var openText = string.Join(", ", open.Select(d => $"#{d}"));
            _vciScanNote = () => Loc.F("Rsu.Can.ScanPing", openText);
        }
        _vciScan = found;
        return Loc.F("Rsu.Can.ScanResult", found.Length, found.Length == 0 ? "-" : string.Join(", ", found.Select(d => $"#{d}")));
    }

    private static async Task<int[]> PingVciDevicesAsync(CancellationToken ct)
    {
        var tasks = FkVciCanAdapter.DeviceIps.Select(async (ip, index) =>
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(ip, 300);
                return reply.Status == IPStatus.Success ? index : -1;
            }
            catch
            {
                return -1;
            }
        });
        var results = await Task.WhenAll(tasks).WaitAsync(ct);
        return results.Where(i => i >= 0).ToArray();
    }

    // ============================ 机箱上的 CAN / LIN 卡 ============================

    private void AddVciFaces()
    {
        _vciCards = BuildVciCards();
        if (_vciCards.Count == 0) return;
        var divider = new Border
        {
            Width = 18,
            Margin = new Thickness(3, 0, 3, 0),
            CornerRadius = new CornerRadius(4),
            Background = Frozen("#161B22"),
            Child = new TextBlock
            {
                Text = "CAN / LIN · FKVCI",
                Foreground = FaceMuted,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                LayoutTransform = new RotateTransform(-90),
            },
        };
        SlotPanel.Children.Add(divider);
        foreach (var card in _vciCards)
            SlotPanel.Children.Add(BuildVciFace(card));
    }

    private FrameworkElement BuildVciFace(VciCardInfo card)
    {
        var selected = _selectedVci == card.DeviceIndex;
        var face = new Border
        {
            Width = 88,
            Height = 214,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? SelectedOutline : Frozen("#4B5563"),
            Background = new LinearGradientBrush(((SolidColorBrush)FaceplateTop).Color, ((SolidColorBrush)FaceplateBottom).Color, 90),
            Cursor = Cursors.Hand,
            ToolTip = VciTooltip(card),
        };
        if (selected) face.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Color.FromRgb(0x4F, 0xA3, 0xFF), BlurRadius = 12, ShadowDepth = 0, Opacity = 0.8 };
        MarkSelected(face, selected);
        face.MouseLeftButtonUp += (_, _) => SelectVci(card.DeviceIndex);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        face.Child = grid;
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(3, 3, 0, 0), Background = Frozen("#E11D48") });

        var top = new Grid { Margin = new Thickness(6, 4, 6, 0) };
        top.Children.Add(Screw(HorizontalAlignment.Left));
        top.Children.Add(Screw(HorizontalAlignment.Right));
        top.Children.Add(new TextBlock { Text = Loc.F("Rsu.Can.DeviceNo", card.DeviceIndex), Foreground = FaceText, FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        Grid.SetRow(top, 1);
        grid.Children.Add(top);

        var title = new StackPanel { Margin = new Thickness(4, 6, 4, 0) };
        title.Children.Add(new TextBlock { Text = card.Model, Foreground = FaceText, FontSize = 15, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
        title.Children.Add(new TextBlock { Text = Loc.F("Rsu.Can.FaceKind", card.CanChannels, card.LinChannels), Foreground = FaceMuted, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center });
        Grid.SetRow(title, 2);
        grid.Children.Add(title);

        // 每路一个灯：上面 CAN，下面 LIN；打开的通道亮绿灯，工位在用的通道描边
        var lamps = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        lamps.Children.Add(VciLampRow(card, lin: false));
        lamps.Children.Add(VciLampRow(card, lin: true));
        Grid.SetRow(lamps, 3);
        grid.Children.Add(lamps);

        var open = _canOpen.Keys.Count(k => k.Dev == card.DeviceIndex) + _linOpen.Keys.Count(k => k.Dev == card.DeviceIndex);
        var bottom = new StackPanel { Margin = new Thickness(6, 0, 6, 6) };
        var stateRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        stateRow.Children.Add(new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 4, 0), Fill = StateBrush(card.State), VerticalAlignment = VerticalAlignment.Center });
        stateRow.Children.Add(new TextBlock { Text = StateText(card.State), Foreground = FaceMuted, FontSize = 10 });
        bottom.Children.Add(stateRow);
        bottom.Children.Add(new TextBlock
        {
            Text = Loc.F("Rsu.Can.OpenCount", open),
            Foreground = open > 0 ? LedOn : FaceMuted,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });
        bottom.Children.Add(new TextBlock
        {
            Text = card.IpAddress,
            Foreground = FaceMuted,
            FontSize = 9,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });
        Grid.SetRow(bottom, 4);
        grid.Children.Add(bottom);
        return face;
    }

    private FrameworkElement VciLampRow(VciCardInfo card, bool lin)
    {
        var count = lin ? card.LinChannels : card.CanChannels;
        var row = new UniformGridLamps(3);
        for (var ch = 0; ch < count; ch++)
        {
            var open = lin ? _linOpen.ContainsKey((card.DeviceIndex, ch)) : _canOpen.ContainsKey((card.DeviceIndex, ch));
            var used = lin ? card.LinUses(ch).Any() : card.CanUses(ch).Any();
            row.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(2),
                Fill = open ? LedOn : LedOffDark,
                Stroke = used ? Frozen("#93C5FD") : null,
                StrokeThickness = used ? 1.2 : 0,
            });
        }
        row.Panel.Margin = new Thickness(0, lin ? 6 : 0, 0, 0);
        return row.Panel;
    }

    /// <summary>固定列数的小灯阵列（对 UniformGrid 的薄封装，避免引用不同命名空间时重名）。</summary>
    private sealed class UniformGridLamps(int columns)
    {
        public readonly System.Windows.Controls.Primitives.UniformGrid Panel = new() { Columns = Math.Max(1, columns), HorizontalAlignment = HorizontalAlignment.Center };
        public void Add(UIElement e) => Panel.Children.Add(e);
    }

    private string VciTooltip(VciCardInfo card)
    {
        var lines = new List<string> { $"FKVCI #{card.DeviceIndex} · {card.IpAddress}", StateText(card.State), Loc.F("Rsu.Can.FaceKind", card.CanChannels, card.LinChannels) };
        foreach (var use in card.Uses)
            lines.Add($"Module {use.StationIndex + 1} {use.Role} → {(use.IsLin ? "LIN" : "CAN")}{use.Channel + 1}");
        if (_vciScanNote() is { Length: > 0 } note) lines.Add(note);
        return string.Join("\n", lines);
    }

    private void SelectVci(int device)
    {
        _selectedVci = device;
        _selected = null;
        _scrollToSelection = true;
        RebuildSlots();
        RebuildDetail();
        DetailScroll.ScrollToHome();
        _busLogView?.Refresh();
    }

    private string VciSignature()
    {
        var sb = new System.Text.StringBuilder("V");
        sb.Append(_selectedVci).Append('|').Append(_selLin ? 'L' : 'C').Append(_selCh).Append('|');
        foreach (var c in _vciCards) sb.Append(c.DeviceIndex).Append(':').Append((int)c.State).Append(':').Append(c.LinChannels).Append(';');
        foreach (var k in _canOpen.Keys.OrderBy(k => k)) sb.Append('c').Append(k.Dev).Append('.').Append(k.Ch);
        foreach (var k in _linOpen.Keys.OrderBy(k => k)) sb.Append('l').Append(k.Dev).Append('.').Append(k.Ch);
        foreach (var k in _canPeriodic.OrderBy(k => k)) sb.Append('p').Append(k.Dev).Append('.').Append(k.Ch);
        foreach (var k in _canTermination.OrderBy(k => k.Key)) sb.Append('t').Append(k.Key.Dev).Append('.').Append(k.Key.Ch).Append(k.Value ? '1' : '0');
        return sb.ToString();
    }

    // ============================ CAN / LIN 控制面板 ============================

    private void BuildVciDetail(VciCardInfo card)
    {
        DetailStripe.Background = Frozen("#E11D48");
        DetailTitle.Text = $"{Loc.F("Rsu.Can.DeviceNo", card.DeviceIndex)} · {card.Model}";
        var sub = new List<string>
        {
            Loc.F("Rsu.Can.Kind", card.CanChannels, card.LinChannels),
            "IP " + card.IpAddress,
            StateText(card.State),
            VciSimulated ? (_context.IsSimulation() ? Loc.T("Rsu.Can.SimMode") : Loc.T("Rsu.Can.NoDll")) : Loc.T("Rsu.ModeHw"),
        };
        DetailSubtitle.Text = string.Join("  ·  ", sub);
        DetailHint.Text = Loc.T("Rsu.Can.Hint") + (card.State == RsuSlotState.Missing ? "  " + Loc.T("Rsu.Missing.Detail") : "") +
                          (card.OutOfRange.Count > 0
                              ? "  " + Loc.F("Rsu.Can.OutOfRange", card.CanChannels, card.LinChannels,
                                  string.Join(", ", card.OutOfRange.Select(u => $"M{u.StationIndex + 1} {u.Role} → {(u.IsLin ? "LIN" : "CAN")}{u.Channel + 1}")))
                              : "");
        AddAction(Loc.T("Rsu.Can.CloseCard"), danger: false, () => CloseCardChannelsAsync(card));

        if (_selCh < 0 || _selCh >= (_selLin ? card.LinChannels : card.CanChannels))
        {
            _selLin = false;
            _selCh = 0;
        }
        _busStatText.Clear();

        var root = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        root.Children.Add(SectionHeader(Loc.F("Rsu.Can.CanSection", card.CanChannels)));
        var canWrap = FitWrap();
        for (var ch = 0; ch < card.CanChannels; ch++) canWrap.Children.Add(BusTile(card, lin: false, ch));
        root.Children.Add(canWrap);
        root.Children.Add(SectionHeader(Loc.F("Rsu.Can.LinSection", card.LinChannels)));
        var linWrap = FitWrap();
        for (var ch = 0; ch < card.LinChannels; ch++) linWrap.Children.Add(BusTile(card, lin: true, ch));
        root.Children.Add(linWrap);

        root.Children.Add(_selLin ? LinEditor(card, _selCh) : CanEditor(card, _selCh));
        root.Children.Add(BusLogPanel());
        DetailScroll.Content = root;
        UpdateBusStats();
    }

    private TextBlock SectionHeader(string text) => new()
    {
        Text = text,
        Style = (Style)FindResource("SectionTitle"),
        Margin = new Thickness(0, 6, 0, 6),
    };

    private FrameworkElement BusTile(VciCardInfo card, bool lin, int ch)
    {
        var key = (card.DeviceIndex, ch);
        var open = lin ? _linOpen.ContainsKey(key) : _canOpen.ContainsKey(key);
        var selected = _selLin == lin && _selCh == ch;
        var tile = new Border
        {
            Width = 132,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? AccentStroke : open ? (Brush)FindResource("Ui.Brush.PassBorder") : (Brush)FindResource("BorderBrush"),
            Background = open ? (Brush)FindResource("Ui.Brush.PassSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(8, 5, 8, 6),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.Hand,
            ToolTip = Loc.T("Rsu.Can.TileTip"),
        };
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Ellipse
        {
            Width = 12,
            Height = 12,
            Margin = new Thickness(0, 0, 6, 0),
            Fill = open ? LedOn : LedOffLight,
            Stroke = open ? LedOnBorder : LedOffLightBorder,
            Effect = open ? Glow() : null,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock { Text = $"{(lin ? "LIN" : "CAN")}{ch + 1}", FontWeight = FontWeights.SemiBold });
        if (!lin && _canPeriodic.Contains(key))
            head.Children.Add(new TextBlock { Text = "  " + Loc.T("Rsu.Can.PeriodicTag"), Foreground = (Brush)FindResource("WarnBrush"), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        var uses = (lin ? card.LinUses(ch) : card.CanUses(ch)).ToList();
        stack.Children.Add(new TextBlock
        {
            Text = uses.Count == 0 ? Loc.T("Rsu.Can.Unused") : string.Join(", ", uses.Select(u => $"M{u.StationIndex + 1} {u.Role}")),
            Foreground = uses.Count == 0 ? (Brush)FindResource("Ui.Brush.TextTertiary") : AccentStroke,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var stat = new TextBlock
        {
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
        };
        _busStatText[(lin, ch)] = stat;
        stack.Children.Add(stat);
        tile.Child = stack;
        tile.MouseLeftButtonUp += (_, _) =>
        {
            _selLin = lin;
            _selCh = ch;
            RebuildDetail();
            _busLogView?.Refresh();
        };
        return tile;
    }

    private void UpdateBusStats()
    {
        if (_selectedVci is not { } dev) return;
        foreach (var ((lin, ch), text) in _busStatText)
        {
            var rx = _rxCounts.GetValueOrDefault((lin, dev, ch));
            var tx = _txCounts.GetValueOrDefault((lin, dev, ch));
            var load = !lin && _busLoad.TryGetValue((dev, ch), out var l) && _canOpen.ContainsKey((dev, ch)) ? $" · {l:0.#}%" : "";
            text.Text = $"RX {rx} · TX {tx}{load}";
        }
    }

    private FrameworkElement CanEditor(VciCardInfo card, int ch)
    {
        var dev = card.DeviceIndex;
        var key = (dev, ch);
        var open = _canOpen.ContainsKey(key);
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(SectionHeader(Loc.F("Rsu.Can.EditorTitle", BusLabel(dev, false, ch))));

        var row1 = EditorRow();
        row1.Margin = new Thickness(0, 0, 0, 0);
        row1.Children.Add(EditorLabel(Loc.T("Rsu.Can.Bitrate")));
        var bitrate = EditorBox(_canBitrate, 90, t => _canBitrate = t);
        bitrate.IsEnabled = !open;
        row1.Children.Add(bitrate);
        row1.Children.Add(EditorLabel(Loc.T("Rsu.Can.DataBitrate")));
        var dataBitrate = EditorBox(_canDataBitrate, 90, t => _canDataBitrate = t);
        dataBitrate.IsEnabled = !open;
        row1.Children.Add(dataBitrate);
        row1.Children.Add(EditorCheck("CAN FD", _canFd, v => _canFd = v, enabled: !open));
        var openButton = EditorButton(open ? Loc.T("Rsu.Can.Close") : Loc.T("Rsu.Can.Open"), primary: !open);
        openButton.Click += async (_, _) => await (open ? CloseCanAsync(dev, ch) : OpenCanAsync(dev, ch));
        row1.Children.Add(openButton);
        if (open && VciHardware)
        {
            var term = EditorCheck(Loc.T("Rsu.Can.Termination"), _canTermination.GetValueOrDefault(key), _ => { }, enabled: true);
            term.ToolTip = Loc.T("Rsu.Can.TerminationTip");
            term.Click += async (_, _) => await SetTerminationAsync(dev, ch, term.IsChecked == true);
            row1.Children.Add(term);
        }
        panel.Children.Add(row1);

        var row2 = EditorRow();
        row2.Children.Add(EditorLabel("ID"));
        row2.Children.Add(EditorBox(_canId, 90, t => _canId = t));
        row2.Children.Add(EditorCheck(Loc.T("Rsu.Can.Extended"), _canExt, v => _canExt = v));
        row2.Children.Add(EditorCheck("BRS", _canBrs, v => _canBrs = v));
        row2.Children.Add(EditorLabel(Loc.T("Rsu.Can.Data")));
        row2.Children.Add(EditorBox(_canData, 260, t => _canData = t));
        row2.Children.Add(EditorLabel(Loc.T("Rsu.Can.Period")));
        row2.Children.Add(EditorBox(_canPeriod, 60, t => _canPeriod = t));
        var send = EditorButton(Loc.T("Rsu.Can.Send"), primary: true);
        send.IsEnabled = open;
        send.Click += async (_, _) => await SendCanAsync(dev, ch);
        row2.Children.Add(send);
        if (_canPeriodic.Contains(key))
        {
            var stop = EditorButton(Loc.T("Rsu.Can.StopPeriodic"), primary: false);
            stop.Click += async (_, _) => await StopPeriodicAsync(dev, ch);
            row2.Children.Add(stop);
        }
        panel.Children.Add(row2);
        if (!open)
            panel.Children.Add(new TextBlock { Text = Loc.T("Rsu.Can.OpenFirst"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 6, 0, 0) });
        return panel;
    }

    private FrameworkElement LinEditor(VciCardInfo card, int ch)
    {
        var dev = card.DeviceIndex;
        var open = _linOpen.ContainsKey((dev, ch));
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(SectionHeader(Loc.F("Rsu.Can.EditorTitle", BusLabel(dev, true, ch))));

        var row1 = EditorRow();
        row1.Margin = new Thickness(0, 0, 0, 0);
        row1.Children.Add(EditorLabel(Loc.T("Rsu.Lin.Baud")));
        var baud = EditorBox(_linBaud, 80, t => _linBaud = t);
        baud.IsEnabled = !open;
        row1.Children.Add(baud);
        var openButton = EditorButton(open ? Loc.T("Rsu.Can.Close") : Loc.T("Rsu.Lin.OpenMaster"), primary: !open);
        openButton.Click += async (_, _) => await (open ? CloseLinAsync(dev, ch) : OpenLinAsync(dev, ch));
        row1.Children.Add(openButton);
        panel.Children.Add(row1);

        var row2 = EditorRow();
        row2.Children.Add(EditorLabel("ID"));
        row2.Children.Add(EditorBox(_linId, 70, t => _linId = t));
        row2.Children.Add(EditorLabel(Loc.T("Rsu.Can.Data")));
        row2.Children.Add(EditorBox(_linData, 220, t => _linData = t));
        row2.Children.Add(EditorCheck(Loc.T("Rsu.Lin.Enhanced"), _linEnhanced, v => _linEnhanced = v));
        var write = EditorButton(Loc.T("Rsu.Lin.MasterWrite"), primary: true);
        write.IsEnabled = open;
        write.Click += async (_, _) => await LinTransmitAsync(dev, ch, request: false);
        row2.Children.Add(write);
        var read = EditorButton(Loc.T("Rsu.Lin.MasterRead"), primary: false);
        read.IsEnabled = open;
        read.ToolTip = Loc.T("Rsu.Lin.MasterReadTip");
        read.Click += async (_, _) => await LinTransmitAsync(dev, ch, request: true);
        row2.Children.Add(read);
        panel.Children.Add(row2);
        if (!open)
            panel.Children.Add(new TextBlock { Text = Loc.T("Rsu.Can.OpenFirst"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 6, 0, 0) });
        return panel;
    }

    private CheckBox EditorCheck(string text, bool value, Action<bool> onChanged, bool enabled = true)
    {
        var box = new CheckBox
        {
            Content = text,
            IsChecked = value,
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
        };
        box.Click += (_, _) => onChanged(box.IsChecked == true);
        return box;
    }

    private FrameworkElement BusLogPanel()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new TextBlock { Text = Loc.T("Rsu.Can.Log"), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        var only = EditorCheck(Loc.T("Rsu.Can.LogOnlySelected"), _logOnlySelected, v =>
        {
            _logOnlySelected = v;
            _busLogView?.Refresh();
        });
        header.Children.Add(only);
        var clear = EditorButton(Loc.T("Rsu.Can.LogClear"), primary: false);
        clear.Margin = new Thickness(0);
        clear.Click += (_, _) =>
        {
            _busLog.Clear();
            _droppedRows = 0;
        };
        header.Children.Add(clear);
        panel.Children.Add(header);

        _busLogGrid ??= CreateBusLogGrid();
        if (_busLogGrid.Parent is Panel oldParent) oldParent.Children.Remove(_busLogGrid);
        panel.Children.Add(_busLogGrid);
        return panel;
    }

    private DataGrid CreateBusLogGrid()
    {
        var grid = new DataGrid
        {
            Height = 230,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserSortColumns = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HorizontalGridLinesBrush = (Brush)FindResource("Ui.Brush.GridLine"),
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            ItemsSource = _busLogView,
            EnableRowVirtualization = true,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        void Col(string header, string path, double width) =>
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = new DataGridLength(width) });
        Col(Loc.T("Rsu.Can.Col.Time"), nameof(BusLogRow.Time), 100);
        Col(Loc.T("Rsu.Can.Col.Bus"), nameof(BusLogRow.Bus), 80);
        Col(Loc.T("Rsu.Can.Col.Dir"), nameof(BusLogRow.Dir), 48);
        Col("ID", nameof(BusLogRow.Id), 96);
        Col("DLC", nameof(BusLogRow.Dlc), 44);
        Col(Loc.T("Rsu.Can.Data"), nameof(BusLogRow.Data), 470);
        Col(Loc.T("Rsu.Can.Col.Flags"), nameof(BusLogRow.Flags), 130);
        return grid;
    }

    private void Log(int dev, bool lin, int ch, string dir, uint id, ReadOnlySpan<byte> data, string flags)
    {
        if (_busPending.Count >= MaxPendingRows)
        {
            Interlocked.Increment(ref _droppedRows);
            return;
        }
        _busPending.Enqueue(new BusLogRow(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), BusLabel(dev, lin, ch), dir,
            lin ? $"0x{id:X2}" : id > 0x7FF ? $"0x{id:X8}" : $"0x{id:X3}", data.Length, ToHex(data), flags));
    }

    private void OnBusTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        var added = false;
        var batch = new List<BusLogRow>();
        while (_busPending.TryDequeue(out var row)) batch.Add(row);
        if (batch.Count > MaxLogRows) batch = batch.GetRange(batch.Count - MaxLogRows, MaxLogRows);
        foreach (var row in batch)
        {
            _busLog.Add(row);
            added = true;
        }
        while (_busLog.Count > MaxLogRows) _busLog.RemoveAt(0);
        if (added && _busLogGrid is { IsVisible: true } grid && grid.Items.Count > 0)
            grid.ScrollIntoView(grid.Items[^1]);
        UpdateBusStats();

        // LIN 没有接收回调：通道打开时每 200 ms 轮询一次
        if (_linOpen.Count > 0 && !_busy && !_linPolling && VciHardware)
        {
            _linPolling = true;
            var targets = _linOpen.ToList();
            _ = Task.Run(() =>
            {
                try
                {
                    foreach (var ((dev, ch), lin) in targets)
                    {
                        IReadOnlyList<LinFrame> frames;
                        lock (_linIoLock)
                        {
                            if (!lin.IsConnected) continue;
                            frames = lin.Receive(32, 0);
                        }
                        foreach (var f in frames)
                        {
                            _rxCounts.AddOrUpdate((true, dev, ch), 1, (_, n) => n + 1);
                            Log(dev, true, ch, "RX", f.LinId, f.Data ?? [], LinFlags(f));
                        }
                    }
                }
                catch { }
                finally { _linPolling = false; }
            });
        }

        // 每秒读一次 CAN 总线负载（只读选中卡上已打开的通道）
        if (++_busTick % 5 == 0 && !_busLoadPolling && _selectedVci is { } device &&
            _canOpen.FirstOrDefault(kv => kv.Key.Dev == device).Value is FkVciCanAdapter adapter)
        {
            _busLoadPolling = true;
            _ = Task.Run(() =>
            {
                try { return adapter.GetBusLoad(FkVciCanAdapter.ChannelCount); }
                catch { return Array.Empty<double>(); }
            }).ContinueWith(t =>
            {
                _busLoadPolling = false;
                if (t.Result.Length == 0) return;
                for (var c = 0; c < t.Result.Length; c++) _busLoad[(device, c)] = t.Result[c];
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    private static string LinFlags(LinFrame f) => f.MsgType switch
    {
        FkNative.LinMsgTypeMasterWrite => "MW",
        FkNative.LinMsgTypeMasterRead => "MR",
        FkNative.LinMsgTypeData => "DATA",
        FkNative.LinMsgTypeWakeUp => "WAKE",
        _ => $"0x{f.MsgType:X2}",
    } + (f.EnhancedChecksum ? " ENH" : " CLS");

    // ============================ CAN / LIN 操作 ============================

    private Task OpenCanAsync(int dev, int ch)
    {
        if (!int.TryParse(_canBitrate.Trim(), out var bitrate) || bitrate is < 10_000 or > 1_000_000 ||
            !int.TryParse(_canDataBitrate.Trim(), out var dataBitrate) || dataBitrate is < 100_000 or > 8_000_000)
        {
            SetStatus(Loc.T("Rsu.Can.InvalidBitrate"));
            return Task.CompletedTask;
        }
        var fd = _canFd;
        // 实机上打开通道会按所填波特率初始化控制器并接入总线，与发送一样需要解锁
        return RunAsync(Loc.F("Rsu.Can.OpOpen", BusLabel(dev, false, ch)), write: true, vci: true, async (_, ct) =>
        {
            var simulated = VciSimulated;
            ICanAdapter adapter = simulated ? new VirtualCanAdapter() : new FkVciCanAdapter();
            var config = new CanBusConfig
            {
                Channel = simulated ? $"RSUVIEW:{FkVciCanAdapter.FormatChannel(dev, ch)}" : FkVciCanAdapter.FormatChannel(dev, ch),
                Bitrate = bitrate,
                DataBitrate = dataBitrate,
                Fd = fd,
            };
            try
            {
                await Task.Run(() => adapter.Open(config), ct);
            }
            catch
            {
                adapter.Dispose();
                throw;
            }
            adapter.FrameReceived += frame =>
            {
                _rxCounts.AddOrUpdate((false, dev, ch), 1, (_, n) => n + 1);
                Log(dev, false, ch, "RX", frame.Id, frame.Data, CanFlags(frame));
            };
            if (_closing || _isRunning())
            {
                adapter.Dispose();
                return Loc.T("Rsu.Can.ClosedForRun");
            }
            _canOpen[(dev, ch)] = adapter;
            return $"{bitrate}/{(fd ? dataBitrate.ToString(CultureInfo.InvariantCulture) : "-")} {(fd ? "FD" : "CAN")}";
        });
    }

    private Task CloseCanAsync(int dev, int ch) =>
        RunAsync(Loc.F("Rsu.Can.OpClose", BusLabel(dev, false, ch)), write: false, vci: true, async (_, _) =>
        {
            if (_canOpen.Remove((dev, ch), out var adapter)) await Task.Run(() => DisposeCan((dev, ch), adapter));
            _canPeriodic.Remove((dev, ch));
            _canTermination.Remove((dev, ch));
            return null;
        });

    private Task CloseCardChannelsAsync(VciCardInfo card) =>
        RunAsync(Loc.F("Rsu.Can.OpCloseCard", card.DeviceIndex), write: false, vci: true, async (_, _) =>
        {
            var cans = _canOpen.Where(kv => kv.Key.Dev == card.DeviceIndex).ToList();
            var lins = _linOpen.Where(kv => kv.Key.Dev == card.DeviceIndex).ToList();
            foreach (var (key, adapter) in cans)
            {
                _canOpen.Remove(key);
                _canPeriodic.Remove(key);
                await Task.Run(() => DisposeCan(key, adapter));
                _canTermination.Remove(key);
            }
            foreach (var (key, lin) in lins)
            {
                _linOpen.Remove(key);
                await Task.Run(() => { lock (_linIoLock) lin.Dispose(); });
            }
            return Loc.F("Rsu.Can.ClosedCount", cans.Count + lins.Count);
        });

    private Task SendCanAsync(int dev, int ch)
    {
        if (!TryParseHexUInt(_canId, out var id) || id > (_canExt ? 0x1FFFFFFFu : 0x7FFu))
        {
            SetStatus(Loc.F("Rsu.Can.InvalidId", _canExt ? "0x1FFFFFFF" : "0x7FF"));
            return Task.CompletedTask;
        }
        if (!TryParseHexBytes(_canData, out var data))
        {
            SetStatus(Loc.T("Rsu.Can.InvalidData"));
            return Task.CompletedTask;
        }
        if (!int.TryParse(_canPeriod.Trim(), out var period) || period is < 0 or > 60_000)
        {
            SetStatus(Loc.T("Rsu.Can.InvalidPeriod"));
            return Task.CompletedTask;
        }
        if (!_canOpen.TryGetValue((dev, ch), out var adapter))
        {
            SetStatus(Loc.T("Rsu.Can.OpenFirst"));
            return Task.CompletedTask;
        }
        var fd = _canFd;
        if (!fd && data.Length > 8)
        {
            SetStatus(Loc.T("Rsu.Can.ClassicTooLong"));
            return Task.CompletedTask;
        }
        if (data.Length > 64)
        {
            SetStatus(Loc.T("Rsu.Can.FdTooLong"));
            return Task.CompletedTask;
        }
        if (fd && CanFd.RoundUp(data.Length) != data.Length) Array.Resize(ref data, CanFd.RoundUp(data.Length));
        var frame = new CanFrame(id, data, _canExt, fd, fd && _canBrs);
        var what = Loc.F("Rsu.Can.OpSend", BusLabel(dev, false, ch), $"0x{id:X}") + (period > 0 ? $" / {period} ms" : "");
        return RunAsync(what, write: true, hardware: adapter is FkVciCanAdapter, vci: true, op: async (_, ct) =>
        {
            if (period > 0)
            {
                if (adapter is FkVciCanAdapter fk)
                    await Task.Run(() => fk.StartHardwarePeriodic(frame, (uint)period), ct);
                _canPeriodic.Add((dev, ch));
            }
            else
            {
                await Task.Run(() => adapter.Send(frame), ct);
            }
            _txCounts.AddOrUpdate((false, dev, ch), 1, (_, n) => n + 1);
            Log(dev, false, ch, "TX", frame.Id, frame.Data, CanFlags(frame) + (period > 0 ? $" PER {period}ms" : ""));
            return null;
        });
    }

    private Task StopPeriodicAsync(int dev, int ch) =>
        RunAsync(Loc.F("Rsu.Can.OpStopPeriodic", BusLabel(dev, false, ch)), write: false, vci: true, async (_, _) =>
        {
            if (_canOpen.TryGetValue((dev, ch), out var adapter) && adapter is FkVciCanAdapter fk)
                await Task.Run(() => fk.StopHardwarePeriodic(-1));
            _canPeriodic.Remove((dev, ch));
            return null;
        });

    private Task SetTerminationAsync(int dev, int ch, bool enable) =>
        RunAsync(Loc.F("Rsu.Can.OpTermination", BusLabel(dev, false, ch), enable ? "ON" : "OFF"), write: true, vci: true,
            hardware: _canOpen.GetValueOrDefault((dev, ch)) is FkVciCanAdapter, op: async (_, _) =>
        {
            if (_canOpen.TryGetValue((dev, ch), out var adapter) && adapter is FkVciCanAdapter fk)
                await Task.Run(() => fk.SetTerminalResistor(enable));
            _canTermination[(dev, ch)] = enable;
            return null;
        });

    private Task OpenLinAsync(int dev, int ch)
    {
        if (!uint.TryParse(_linBaud.Trim(), out var baud) || baud is < 1_000 or > 20_000)
        {
            SetStatus(Loc.T("Rsu.Lin.InvalidBaud"));
            return Task.CompletedTask;
        }
        return RunAsync(Loc.F("Rsu.Can.OpOpen", BusLabel(dev, true, ch)), write: true, vci: true, async (_, ct) =>
        {
            var lin = new FkVciLinAdapter { Simulated = VciSimulated };
            await Task.Run(() => lin.Open(dev, ch, baud, master: true), ct);
            if (_closing || _isRunning())
            {
                lin.Dispose();
                return Loc.T("Rsu.Can.ClosedForRun");
            }
            _linOpen[(dev, ch)] = lin;
            return $"{baud} bps · master";
        });
    }

    private Task CloseLinAsync(int dev, int ch) =>
        RunAsync(Loc.F("Rsu.Can.OpClose", BusLabel(dev, true, ch)), write: false, vci: true, async (_, _) =>
        {
            if (_linOpen.Remove((dev, ch), out var lin))
                await Task.Run(() => { lock (_linIoLock) lin.Dispose(); });
            return null;
        });

    private Task LinTransmitAsync(int dev, int ch, bool request)
    {
        if (!TryParseHexUInt(_linId, out var id) || id > 0x3F)
        {
            SetStatus(Loc.T("Rsu.Lin.InvalidId"));
            return Task.CompletedTask;
        }
        if (!TryParseHexBytes(_linData, out var data) || data.Length > 8 || (!request && data.Length == 0))
        {
            SetStatus(Loc.T("Rsu.Lin.InvalidData"));
            return Task.CompletedTask;
        }
        if (!_linOpen.TryGetValue((dev, ch), out var lin))
        {
            SetStatus(Loc.T("Rsu.Can.OpenFirst"));
            return Task.CompletedTask;
        }
        var length = request ? (data.Length == 0 ? 8 : data.Length) : data.Length;
        var frame = new LinFrame((byte)id, request ? new byte[length] : data, _linEnhanced,
            request ? FkNative.LinMsgTypeMasterRead : FkNative.LinMsgTypeMasterWrite);
        var what = Loc.F(request ? "Rsu.Lin.OpRead" : "Rsu.Lin.OpWrite", BusLabel(dev, true, ch), $"0x{id:X2}");
        return RunAsync(what, write: true, hardware: !lin.Simulated, vci: true, op: async (_, ct) =>
        {
            var echo = await Task.Run(() => { lock (_linIoLock) return lin.Transmit(frame); }, ct);
            _txCounts.AddOrUpdate((true, dev, ch), 1, (_, n) => n + 1);
            Log(dev, true, ch, "TX", frame.LinId, request ? [] : frame.Data, LinFlags(frame));
            if (!request) return null;
            if (lin.Simulated)
            {
                Log(dev, true, ch, "RX", echo.LinId, echo.Data ?? [], LinFlags(echo));
                return Loc.F("Rsu.Lin.Response", ToHex(echo.Data ?? []));
            }
            // 主节点读：发帧头后在 200 ms 内等从节点应答
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 200)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = await Task.Run(() => { lock (_linIoLock) return lin.Receive(32, 20); }, ct);
                foreach (var f in chunk)
                {
                    _rxCounts.AddOrUpdate((true, dev, ch), 1, (_, n) => n + 1);
                    Log(dev, true, ch, "RX", f.LinId, f.Data ?? [], LinFlags(f));
                    if (f.MsgType == FkNative.LinMsgTypeData && f.LinId == (byte)id)
                        return Loc.F("Rsu.Lin.Response", ToHex(f.Data ?? []));
                }
            }
            return Loc.T("Rsu.Lin.NoResponse");
        });
    }

    private static string CanFlags(CanFrame f) =>
        string.Join(" ", new[] { f.Fd ? "FD" : "CAN", f.Fd && f.Brs ? "BRS" : "", f.Extended ? "EXT" : "" }.Where(s => s.Length > 0));

    private static string ToHex(ReadOnlySpan<byte> data) =>
        string.Join(" ", data.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    internal static bool TryParseHexUInt(string text, out uint value)
    {
        var t = (text ?? "").Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value) && t.Length > 0;
    }

    /// <summary>解析 "01 02 0A"、"01,02,0A" 或 "01020A"；空串得到空数组。</summary>
    internal static bool TryParseHexBytes(string text, out byte[] data)
    {
        data = [];
        var t = (text ?? "").Trim();
        if (t.Length == 0) return true;
        var parts = t.Split([' ', ',', ';', '-', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)) parts[0] = parts[0][2..];
        var tokens = parts.Length == 1 && parts[0].Length > 2
            ? (parts[0].Length % 2 == 0 ? parts[0].Chunk(2).Select(c => new string(c)).ToArray() : null)
            : parts.Select(p => p.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? p[2..] : p).ToArray();
        if (tokens is null) return false;
        var bytes = new List<byte>(tokens.Length);
        foreach (var token in tokens)
        {
            if (token.Length is < 1 or > 2 || !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return false;
            bytes.Add(b);
        }
        data = bytes.ToArray();
        return true;
    }
}
