using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Comm.Rsu;

namespace FigKeyTestSuite.App.Views;

/// <summary>
/// RSU 机箱可视化控制：上方按槽位画出机箱里的矩阵卡、负载卡和各类 IO 卡，下方按板卡类型给出可点选的控制面板。
/// 仿真机箱可直接操作；实机需要管理员登录并手动解锁，测试运行期间一律只读并自动重新上锁。
/// </summary>
public partial class UtsRsuChassisWindow : Window
{
    private const int PollIntervalMs = 1500;
    private const double MaxPwmFrequencyHz = 10_000_000;
    private const double MinPwmFrequencyHz = 0.25;

    private static readonly Brush LedOn = Frozen("#22C55E");
    private static readonly Brush LedOnBorder = Frozen("#15803D");
    private static readonly Brush LedOffLight = Frozen("#E2E8F0");
    private static readonly Brush LedOffLightBorder = Frozen("#94A3B8");
    private static readonly Brush LedOffDark = Frozen("#3F4854");
    private static readonly Brush LedUnknown = Frozen("#FFFFFF");
    private static readonly Brush LoadLed1 = Frozen("#F59E0B");
    private static readonly Brush LoadLed2 = Frozen("#A855F7");
    private static readonly Brush AccentStroke = Frozen("#2563EB");
    private static readonly Brush MatrixBusLine = Frozen("#94A3B8");
    private static readonly Brush MatrixChannelLine = Frozen("#D5DCE5");
    private static readonly Brush SelectedOutline = Frozen("#4FA3FF");
    private static readonly Brush FaceplateTop = Frozen("#46515E");
    private static readonly Brush FaceplateBottom = Frozen("#323B46");
    private static readonly Brush EmptySlotBrush = Frozen("#1B2128");
    private static readonly Brush FaceText = Frozen("#F3F4F6");
    private static readonly Brush FaceMuted = Frozen("#AEB7C2");
    private static readonly Brush ScrewBrush = Frozen("#6B7280");

    private readonly Func<LxiRsuClient?> _rsuProvider;
    private readonly Func<bool> _isRunning;
    private readonly Func<bool> _isAdmin;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();

    private LxiRsuClient? _rsu;
    private IReadOnlyList<LxiDiscoveredCard>? _scan;
    private IReadOnlyList<RsuSlotInfo> _slots = [];
    private byte? _selected;
    private bool _busy;
    private bool _unlocked;
    private bool _closeConfirmed;
    private bool _closing;
    private DateTime _lastPoll = DateTime.MinValue;
    private int _moduleFilter;
    private string _lastSignature = "";

    // 板卡不支持回读的输入值只保存在窗口里（DI / AI / PWM 采集）
    private readonly Dictionary<(byte Pos, byte Ch), bool> _di = new();
    private readonly Dictionary<(byte Pos, byte Ch), double> _ai = new();
    /// <summary>AI 各通道最近的读数（原始电压），AI 信号视图画曲线用，每路最多 <see cref="AiHistoryMax"/> 个。</summary>
    private readonly Dictionary<(byte Pos, byte Ch), List<double>> _aiHistory = new();
    private const int AiHistoryMax = 120;
    private readonly Dictionary<(byte Pos, byte Ch), PwmMeasurement> _pwmi = new();

    // 本窗口在实机上改动过的输出，关闭时提示是否断开
    // 本窗口在实机上下发过的输出及最后一次下发的状态（true = 接通 / 输出中）。
    // 自己记录、不依赖驱动缓存：RSU 实例重建或仿真 / 实机切换会清空驱动缓存，但继电器实际仍可能接通
    private readonly Dictionary<(LxiCardType Type, byte Pos, byte Ch), bool> _touched = new();

    // 输入框内容在重建面板时保留
    private byte _pwmChannel = 1;
    private string _pwmFreq = "1000";
    private string _pwmDuty = "50";
    private byte _aoChannel = 1;
    private string _aoVolt = "0";

    private readonly RsuChassisContext _context;

    public UtsRsuChassisWindow(RsuChassisContext context)
    {
        InitializeComponent();
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _rsuProvider = context.Rsu;
        _isRunning = context.IsRunning;
        _isAdmin = context.IsAdmin;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTick;
        Loc.LanguageChanged += OnLanguageChanged;
        Closed += OnClosedCleanup;
        InitCanLin();
        BindRsu(_rsuProvider());
        SetStatus(Loc.T("Rsu.Footer.Ready"));
        RebuildAll();
        _timer.Start();
        // 打开窗口后自动扫描一次机箱里的板卡（RSU 广播 + FKVCI CAN / LIN 卡）
        Loaded += (_, _) => Dispatcher.InvokeAsync(() => _ = ScanAllAsync(manual: false), DispatcherPriority.ApplicationIdle);
    }

    private RsuSlotInfo? SelectedSlot => _selected is { } p ? _slots.FirstOrDefault(s => s.Position == p) : null;

    private bool RsuHardware => _rsu is { Simulated: false };

    private bool AnyHardware => RsuHardware || VciHardware;

    // ============================ 状态与门控 ============================

    private void BindRsu(LxiRsuClient? rsu)
    {
        _rsu = rsu;
        _scan = null;
        _di.Clear();
        _ai.Clear();
        _aiHistory.Clear();
        _pwmi.Clear();
        if (_unlocked)
        {
            _unlocked = false;
            UnlockCheck.IsChecked = false;
        }
    }

    /// <summary>返回阻止本次操作的原因；null 表示允许。读取类操作在实机上不需要解锁。</summary>
    /// <param name="vci">操作对象是 FKVCI CAN / LIN 卡（不依赖 RSU 实例，实机与否看 CAN 卡）。</param>
    /// <param name="hardware">按操作对象本身判断是否实机（如已打开的 CAN 适配器类型）；为 null 时按当前模式判断。</param>
    private string? BlockReason(bool write, bool vci = false, bool? hardware = null)
    {
        if (!vci && _rsu is null) return Loc.T("Rsu.Gate.NoRsu");
        if (_isRunning()) return Loc.T("Rsu.Gate.Running");
        var hw = hardware ?? (vci ? VciHardware : RsuHardware);
        // 实机写操作每次都要求「已解锁」且「当前仍是管理员」：注销后立即失效
        if (write && hw && (!_unlocked || !_isAdmin())) return Loc.T("Rsu.Gate.Locked");
        return null;
    }

    private void Relock(string? note = null)
    {
        if (!_unlocked) return;
        _unlocked = false;
        UnlockCheck.IsChecked = false;
        if (note is not null) SetStatus(note);
    }

    private bool CanWrite => BlockReason(write: true) is null;

    private void UpdateGateUi()
    {
        var rsu = _rsu;
        var running = _isRunning();
        var simulated = rsu?.Simulated ?? true;

        var vciMode = !VciSimulated ? Loc.T("Rsu.Mode.Hw") : _context.IsSimulation() ? Loc.T("Rsu.Mode.Sim") : Loc.T("Rsu.Mode.NoDll");
        ModeText.Text = Loc.F("Rsu.ModeFormat", rsu is null ? Loc.T("Rsu.ModeNone") : simulated ? Loc.T("Rsu.Mode.Sim") : Loc.T("Rsu.Mode.Hw"), vciMode);
        var anyHw = AnyHardware;
        ModeChip.Background = (Brush)FindResource(anyHw ? "Ui.Brush.RunSurface" : "Ui.Brush.WarnSurface");
        ModeChip.BorderBrush = (Brush)FindResource(anyHw ? "Ui.Brush.RunBorder" : "Ui.Brush.WarnBorder");
        ModeText.Foreground = (Brush)FindResource(anyHw ? "RunBrush" : "WarnBrush");
        var newCards = UnconfiguredDetected().Count;
        AddToConfigButton.Visibility = newCards > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddToConfigButton.Content = Loc.F("Rsu.AddCfg.Button", newCards);
        AddToConfigButton.IsEnabled = !running && !_busy;

        var cardCount = _slots.Count(s => !s.IsEmpty);
        ConnText.Text = rsu is null ? "" : Loc.F("Rsu.ConnFormat", rsu.SubnetPrefix, rsu.Port, cardCount);
        ChassisSubnetText.Text = rsu is null ? "" : $"{rsu.SubnetPrefix}.x\n:{rsu.Port}";
        PowerLed.Fill = rsu is null ? LedOffDark : LedOn;
        LinkLed.Fill = rsu is null ? LedOffDark
            : simulated ? Frozen("#F59E0B")
            : _scan is { Count: > 0 } ? LedOn : _scan is null ? Frozen("#38BDF8") : Frozen("#EF4444");

        UnlockCheck.IsEnabled = anyHw && !running && !_busy;
        UnlockCheck.IsChecked = _unlocked;
        UnlockCheck.ToolTip = !anyHw ? Loc.T("Rsu.Unlock.SimTip")
            : _isAdmin() ? Loc.T("Rsu.Unlock.Tip") : Loc.T("Rsu.Unlock.AdminRequired");
        ScanButton.IsEnabled = !running && !_busy;
        RefreshButton.IsEnabled = !_busy;
        ReleaseChassisButton.IsEnabled = CanWrite && !_busy;
        DetailActions.IsEnabled = !_busy;

        string text;
        string surface, border, fore;
        if (rsu is null && _vciCards.Count == 0) { text = Loc.T("Rsu.Gate.NoRsu"); (surface, border, fore) = ("Ui.Brush.NeutralSurface", "BorderBrush", "MutedBrush"); }
        else if (running) { text = Loc.T("Rsu.Gate.Running"); (surface, border, fore) = ("Ui.Brush.NeutralSurface", "BorderBrush", "MutedBrush"); }
        else if (!anyHw) { text = Loc.T("Rsu.Gate.SimWritable"); (surface, border, fore) = ("Ui.Brush.WarnSurface", "Ui.Brush.WarnBorder", "WarnBrush"); }
        else if (_unlocked) { text = Loc.T("Rsu.Gate.HwWritable"); (surface, border, fore) = ("Ui.Brush.FailSurface", "Ui.Brush.FailBorder", "FailBrush"); }
        else { text = Loc.T("Rsu.Gate.Locked"); (surface, border, fore) = ("Ui.Brush.RunSurface", "Ui.Brush.RunBorder", "RunBrush"); }
        // RSU 和 CAN / LIN 一个实机、一个仿真时说明清楚，免得以为全是仿真或全是实机
        if (!running && anyHw && simulated && rsu is not null) text += "  " + Loc.T("Rsu.Gate.RsuSimNote");
        if (!running && RsuHardware && VciSimulated && _vciCards.Count > 0) text += "  " + Loc.T("Rsu.Gate.VciSimNote");
        GateText.Text = text;
        GateBanner.Background = (Brush)FindResource(surface);
        GateBanner.BorderBrush = (Brush)FindResource(border);
        GateText.Foreground = (Brush)FindResource(fore);

        var lastFrame = rsu?.SentFrames.LastOrDefault();
        LastFrameText.Text = Loc.F("Rsu.LastFrame", lastFrame is null ? "-" : BitConverter.ToString(lastFrame).Replace('-', ' '));
    }

    private void SetStatus(string text) =>
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";

    private void OnTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        var current = _rsuProvider();
        if (!ReferenceEquals(current, _rsu))
        {
            BindRsu(current);
            SetStatus(Loc.T("Rsu.Rebound"));
            RebuildAll();
            return;
        }
        var running = _isRunning();
        if (_unlocked && (running || !_isAdmin() || !AnyHardware)) Relock(Loc.T("Rsu.Relocked"));
        if (running && !_busy && _canOpen.Count + _linOpen.Count > 0)
        {
            // 运行状态通知没赶上时的兜底：测试中不保留本窗口打开的 CAN / LIN 通道
            CloseAllBusChannels();
            SetStatus(Loc.T("Rsu.Can.ClosedForRun"));
        }
        if (!_busy)
        {
            // 测试会改动同一个 RSU 客户端的状态缓存：状态有变化时才重画，运行中相当于实时监视，平时不打断悬停提示和输入
            var signature = StateSignature();
            if (signature != _lastSignature)
            {
                RebuildSlots();
                if (!DetailScroll.IsKeyboardFocusWithin) RebuildDetail();
            }
        }
        UpdateGateUi();

        if (AutoPollCheck.IsChecked == true && !running && !_busy &&
            (DateTime.Now - _lastPoll).TotalMilliseconds >= PollIntervalMs &&
            SelectedSlot is { Spec: { Kind: RsuCardKind.DigitalIo or RsuCardKind.AnalogInput } spec } slot)
        {
            _lastPoll = DateTime.Now;
            _ = spec.Kind == RsuCardKind.DigitalIo ? ReadDiAsync(slot, quiet: true) : ReadAllAiAsync(slot, spec, quiet: true);
        }

        // 定时自动扫描只做 RSU 广播（发现热插拔的板卡）；FKVCI 只在打开窗口和手动扫描时扫，不打扰正在用的 CAN 连接
        else if (AutoScanCheck.IsChecked == true && !running && !_busy &&
                 (DateTime.Now - _lastAutoScan).TotalSeconds >= AutoScanIntervalSec)
        {
            _ = ScanAllAsync(manual: false, includeVci: false);
        }
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        // 收发记录表的列标题是创建时写死的文字：换语言后重建
        _busLogGrid = null;
        Dispatcher.InvokeAsync(RebuildAll);
    }

    private Task RunAsync(string what, bool write, bool vci, Func<LxiRsuClient, CancellationToken, Task<string?>> op) =>
        RunAsync(what, write, op, quiet: false, vci: vci);

    private async Task RunAsync(string what, bool write, Func<LxiRsuClient, CancellationToken, Task<string?>> op, bool quiet = false, bool vci = false,
        bool? hardware = null)
    {
        if (_busy)
        {
            if (!quiet) SetStatus(Loc.F("Rsu.Op.Busy", what));
            return;
        }
        var reason = BlockReason(write, vci, hardware);
        if (reason is not null)
        {
            if (!quiet) SetStatus(Loc.F("Rsu.Op.Blocked", what, reason));
            RebuildDetail();
            return;
        }
        var rsu = _rsu!;
        _busy = true;
        // 每次操作一个取消源：开始测试时取消，多步操作（整箱释放、AO 逐路归零、读取全部）在下一步前停下
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _opCts = opCts;
        UpdateGateUi();
        try
        {
            var note = await op(rsu, opCts.Token);
            if (!quiet) SetStatus(note is null ? what : Loc.F("Rsu.Op.Done", what, note));
            else if (note is not null) SetStatus(note);
        }
        catch (OperationCanceledException) when (opCts.IsCancellationRequested)
        {
            if (!_cts.IsCancellationRequested) SetStatus(Loc.F("Rsu.Op.Failed", what, Loc.T("Rsu.Zs.Aborted")));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Rsu.Op.Failed", what, ex.Message));
        }
        finally
        {
            _opCts = null;
            _busy = false;
            // 操作期间开始了测试：现在再关本窗口打开的 CAN / LIN 通道（含刚启动的硬件周期发送）
            if (_closeBusAfterOp && !_closing)
            {
                _closeBusAfterOp = false;
                if (_isRunning()) CloseAllBusChannels();
            }
            if (!_closing)
            {
                RebuildSlots();
                // 自动刷新（静默）时如果正在面板里输入或展开下拉框，不重建面板，免得打断输入；下次状态变化时再画
                if (!quiet || !DetailScroll.IsKeyboardFocusWithin) RebuildDetail();
                UpdateGateUi();
            }
        }
    }

    private CancellationTokenSource? _opCts;
    private bool _closeBusAfterOp;
    private bool _releasingOnClose;

    /// <summary>
    /// 实机写操作前后记录输出状态：接通前先记（即使应答丢失、继电器已动作，关窗时也会提示释放），断开成功后再去掉。
    /// </summary>
    private async Task TrackedWriteAsync(RsuSlotInfo slot, byte channel, bool on, Func<Task> write)
    {
        var key = RsuHardware && slot.EffectiveType is { } type ? (type, slot.Position, channel) : ((LxiCardType, byte, byte)?)null;
        if (on && key is { } k1) _touched[k1] = true;
        await write();
        if (!on && key is { } k2) _touched.Remove(k2);
    }

    private void Untouch(byte position)
    {
        foreach (var k in _touched.Keys.Where(k => k.Pos == position).ToList()) _touched.Remove(k);
    }

    // ============================ 工具栏 ============================

    private async void OnScanClick(object sender, RoutedEventArgs e) => await ScanAllAsync(manual: true);

    /// <summary>扫描 RSU 板卡（广播）和 FKVCI CAN / LIN 卡；自动扫描时不写状态栏以外的提示。</summary>
    private Task ScanAllAsync(bool manual, bool includeVci = true)
    {
        _lastAutoScan = DateTime.Now;
        if (_closing || _isRunning()) return Task.CompletedTask;
        return RunAsync(Loc.T("Rsu.Op.Scan"), write: false, async (rsu, ct) =>
        {
            var notes = new List<string>();
            if (rsu is not null)
            {
                try
                {
                    var found = await rsu.ScanCardsAsync(ct);
                    var previous = _scan;
                    _scan = found;
                    if (manual || previous is null || !previous.SequenceEqual(found))
                        notes.Add(found.Count == 0 ? Loc.F("Rsu.Scan.None", rsu.SubnetPrefix) : Loc.F("Rsu.Scan.Result", found.Count,
                            string.Join(", ", found.Select(c => $"{RsuCardCatalog.ModelName(c.CardType)}@{c.Position}"))));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    notes.Add(Loc.F("Rsu.Op.Failed", "RSU", ex.Message));
                }
            }
            if (includeVci)
            {
                try { notes.Add(await ScanVciAsync(ct)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add(Loc.F("Rsu.Op.Failed", "FKVCI", ex.Message)); }
            }
            _slots = BuildSlots();
            _vciCards = BuildVciCards();
            if (SelectedSlot is null or { IsEmpty: true } && SelectedVciCard is null)
            {
                _selected = _slots.FirstOrDefault(s => !s.IsEmpty)?.Position;
                if (_selected is null) _selectedVci = _vciCards.FirstOrDefault()?.DeviceIndex;
            }
            var fresh = UnconfiguredDetected();
            if (fresh.Count > 0) notes.Add(Loc.F("Rsu.AddCfg.Found", fresh.Count));
            return notes.Count == 0 ? (manual ? Loc.T("Rsu.Scan.NoChange") : null) : string.Join("；", notes);
        }, quiet: !manual, vci: _rsu is null);
    }

    /// <summary>扫描到但 5U.ini 里没有配置的 RSU 板卡（型号可识别的）。</summary>
    private List<RsuSlotInfo> UnconfiguredDetected() =>
        _slots.Where(s => s.State == RsuSlotState.Detected && s.Spec is not null).ToList();

    private void OnAddToConfigClick(object sender, RoutedEventArgs e)
    {
        var rsu = _rsu;
        var bench = _context.Bench();
        if (rsu is null || _scan is null) return;
        if (_isRunning())
        {
            SetStatus(Loc.T("Rsu.Gate.Running"));
            return;
        }
        if (bench is null || string.IsNullOrWhiteSpace(bench.FilePath) || !System.IO.File.Exists(bench.FilePath))
        {
            SetStatus(Loc.T("Rsu.AddCfg.NoBench"));
            return;
        }
        var merge = RsuCardMap.MergeDetected(rsu.GetCardPositionsSnapshot(), _scan);
        if (merge.Added.Count == 0)
        {
            SetStatus(merge.Conflicts.Count > 0 ? Loc.F("Rsu.AddCfg.OnlyConflicts", string.Join("; ", merge.Conflicts)) : Loc.T("Rsu.AddCfg.Nothing"));
            return;
        }
        var (path, configured) = RsuCardMap.ResolvePath(bench.Rsu.CardMapIniPath, bench.FilePath);
        var body = Loc.F("Rsu.AddCfg.Confirm", string.Join("\n", merge.Added.Select(a => "  " + a)), path)
                   + (configured ? "" : "\n\n" + Loc.F("Rsu.AddCfg.BenchNote", bench.FilePath, RsuCardMap.DefaultFileName))
                   + (merge.Conflicts.Count > 0 ? "\n\n" + Loc.F("Rsu.AddCfg.Conflicts", string.Join("\n", merge.Conflicts.Select(c => "  " + c))) : "");
        if (MessageBox.Show(this, body, Loc.T("Rsu.AddCfg.Title"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
            return;
        try
        {
            var now = DateTime.Now;
            var backup = RsuCardMap.Write(path, merge.Map, now);
            if (!configured)
            {
                RsuCardMap.SetBenchCardMapPath(bench.FilePath, RsuCardMap.DefaultFileName, now);
                bench.Rsu.CardMapIniPath = RsuCardMap.DefaultFileName;
            }
            // 立即生效：当前 RSU 客户端按新文件重新加载槽位映射
            rsu.LoadCardPositionsFromIni(path);
            SetStatus(Loc.F("Rsu.AddCfg.Done", merge.Added.Count, path, backup ?? "-"));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Rsu.Op.Failed", Loc.T("Rsu.AddCfg.Title"), ex.Message));
        }
        RebuildAll();
    }

    private void OnMatrixConfigClick(object sender, RoutedEventArgs e)
    {
        new UtsRsuMatrixConfigWindow(_context) { Owner = this }.ShowDialog();
        RebuildAll();
    }

    private void OnIoConfigClick(object sender, RoutedEventArgs e)
    {
        new UtsRsuIoConfigWindow(_context) { Owner = this }.ShowDialog();
        RebuildAll();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RebuildAll();
        SetStatus(Loc.T("Rsu.Refreshed"));
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        var wanted = UnlockCheck.IsChecked == true;
        if (!wanted)
        {
            _unlocked = false;
            SetStatus(Loc.T("Rsu.Unlock.Locked"));
            UpdateGateUi();
            return;
        }
        string? reason = !AnyHardware ? Loc.T("Rsu.Unlock.SimTip")
            : _isRunning() ? Loc.T("Rsu.Gate.Running")
            : !_isAdmin() ? Loc.T("Rsu.Unlock.AdminRequired")
            : null;
        if (reason is null &&
            MessageBox.Show(this, Loc.T("Rsu.Unlock.Confirm"), Loc.T("Rsu.Unlock.ConfirmTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            reason = Loc.T("Rsu.Unlock.Cancelled");
        if (reason is not null)
        {
            _unlocked = false;
            SetStatus(reason);
        }
        else
        {
            _unlocked = true;
            SetStatus(Loc.T("Rsu.Gate.HwWritable"));
        }
        UpdateGateUi();
        RebuildDetail();
    }

    private async void OnReleaseChassisClick(object sender, RoutedEventArgs e)
    {
        if (RsuHardware && BlockReason(write: true) is null &&
            MessageBox.Show(this, Loc.T("Rsu.ReleaseChassis.Confirm"), Loc.T("Rsu.Close.Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunAsync(Loc.T("Rsu.Op.ReleaseChassis"), write: true, async (rsu, ct) =>
        {
            var done = new List<string>();
            var errors = new List<string>();
            foreach (var slot in _slots.Where(s => s.Spec is not null))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await ReleaseCardAsync(rsu, slot, slot.Spec!, ct);
                    Untouch(slot.Position);
                    done.Add($"{slot.Spec!.Model}@{slot.Position}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"{slot.Spec!.Model}@{slot.Position}: {ex.Message}");
                }
            }
            if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
            return string.Join(", ", done);
        });
    }

    private static async Task ReleaseCardAsync(LxiRsuClient rsu, RsuSlotInfo slot, RsuCardSpec spec, CancellationToken ct)
    {
        switch (spec.Kind)
        {
            case RsuCardKind.Matrix:
            case RsuCardKind.Load:
                await rsu.ReleaseAllRelaysAsync(spec.Type, slot.Position, ct);
                break;
            case RsuCardKind.DigitalIo:
                await rsu.ResetDioOutputsAsync(slot.Position, ct);
                break;
            case RsuCardKind.PwmOutput:
                await rsu.ClearAllPwmOutputsAsync(slot.Position, ct);
                break;
            case RsuCardKind.AnalogOutput:
                for (byte ch = 1; ch <= spec.Channels; ch++)
                    await rsu.SetAoVoltageAsync(slot.Position, ch, 0, ct);
                break;
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    // ============================ 机箱槽位 ============================

    private IReadOnlyList<RsuSlotInfo> BuildSlots()
    {
        var rsu = _rsu;
        if (rsu is null) return [];
        return RsuChassisLayout.Build(rsu.GetCardPositionsSnapshot(), _scan, rsu.ResolveCardIp);
    }

    private void RebuildAll()
    {
        if (_closing) return;
        RebuildSlots();
        if (SelectedVciCard is null && SelectedSlot is null or { IsEmpty: true })
        {
            _selectedVci = null;
            _selected = SelectedSlot is { IsEmpty: true } keep ? keep.Position : _slots.FirstOrDefault(s => !s.IsEmpty)?.Position;
            if (_selected is null) _selectedVci = _vciCards.FirstOrDefault()?.DeviceIndex;
            RebuildSlots();
        }
        RebuildDetail();
        UpdateGateUi();
    }

    private void RebuildSlots()
    {
        _slots = BuildSlots();
        _selectedFace = null;
        SlotPanel.Children.Clear();
        foreach (var slot in _slots)
            SlotPanel.Children.Add(BuildSlotFace(slot));
        AddVciFaces();
        _lastSignature = StateSignature(_slots);
        // 选中项变化时把选中的板卡滚到可见区（定时刷新不滚动，免得打断手动浏览）
        if (_scrollToSelection && _selectedFace is { } face)
        {
            _scrollToSelection = false;
            Dispatcher.InvokeAsync(() => face.BringIntoView(), DispatcherPriority.Loaded);
        }
    }

    private FrameworkElement? _selectedFace;
    private bool _scrollToSelection = true;

    private T MarkSelected<T>(T face, bool selected) where T : FrameworkElement
    {
        if (selected) _selectedFace = face;
        return face;
    }

    /// <summary>槽位、选中项和各通道状态拼成的指纹，用来判断定时刷新时是否需要重画。</summary>
    private string StateSignature(IReadOnlyList<RsuSlotInfo>? slots = null)
    {
        slots ??= BuildSlots();
        var sb = new System.Text.StringBuilder();
        sb.Append(_selected).Append('|');
        foreach (var slot in slots)
        {
            sb.Append(slot.Position).Append(':').Append((int)slot.State).Append(':').Append(slot.EffectiveType is { } t ? (int)t : -1).Append(':');
            foreach (var on in ChannelStates(slot, slot.Spec)) sb.Append(on switch { true => '1', false => '0', _ => '-' });
            if (slot.Spec is { HasBusResistor: true } && _rsu is { } rsu) sb.Append('R').Append(rsu.GetMatrixBusResistorMask(slot.Position));
            sb.Append(';');
        }
        sb.Append(VciSignature());
        return sb.ToString();
    }

    private FrameworkElement BuildSlotFace(RsuSlotInfo slot)
    {
        var selected = _selected == slot.Position;
        var spec = slot.Spec;
        var face = new Border
        {
            Width = 88,
            Height = 214,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? SelectedOutline : Frozen("#4B5563"),
            Background = slot.IsEmpty ? EmptySlotBrush : new LinearGradientBrush(((SolidColorBrush)FaceplateTop).Color, ((SolidColorBrush)FaceplateBottom).Color, 90),
            Cursor = Cursors.Hand,
            ToolTip = SlotTooltip(slot),
        };
        if (selected) face.Effect = new DropShadowEffect { Color = Color.FromRgb(0x4F, 0xA3, 0xFF), BlurRadius = 12, ShadowDepth = 0, Opacity = 0.8 };
        MarkSelected(face, selected);
        face.MouseLeftButtonUp += (_, _) => SelectSlot(slot.Position);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        face.Child = grid;

        var stripe = new Border
        {
            CornerRadius = new CornerRadius(3, 3, 0, 0),
            Background = slot.IsEmpty ? Brushes.Transparent : KindBrush(spec?.Kind ?? RsuCardKind.Unknown),
        };
        grid.Children.Add(stripe);

        var top = new Grid { Margin = new Thickness(6, 4, 6, 0) };
        top.Children.Add(Screw(HorizontalAlignment.Left));
        top.Children.Add(Screw(HorizontalAlignment.Right));
        top.Children.Add(new TextBlock
        {
            Text = Loc.F("Rsu.Slot", slot.Position),
            Foreground = slot.IsEmpty ? FaceMuted : FaceText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        Grid.SetRow(top, 1);
        grid.Children.Add(top);

        if (slot.IsEmpty)
        {
            var empty = new TextBlock
            {
                Text = Loc.T("Rsu.SlotEmpty"),
                Foreground = FaceMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(empty, 3);
            grid.Children.Add(empty);
            return face;
        }

        var title = new StackPanel { Margin = new Thickness(4, 6, 4, 0) };
        title.Children.Add(new TextBlock
        {
            Text = spec?.Model ?? RsuCardCatalog.ModelName(slot.EffectiveType ?? 0),
            Foreground = FaceText,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        title.Children.Add(new TextBlock
        {
            Text = KindShort(spec),
            Foreground = FaceMuted,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetRow(title, 2);
        grid.Children.Add(title);

        var states = ChannelStates(slot, spec);
        var active = states.Count(s => s == true);
        var dots = new UniformGrid
        {
            Columns = DotColumns(states.Count),
            Margin = new Thickness(8, 6, 8, 4),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        foreach (var on in states)
        {
            dots.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(1.5),
                Fill = on == true ? LedOn : on == false ? LedOffDark : Frozen("#2A313A"),
            });
        }
        Grid.SetRow(dots, 3);
        grid.Children.Add(dots);

        var bottom = new StackPanel { Margin = new Thickness(6, 0, 6, 6) };
        var stateRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        stateRow.Children.Add(new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 4, 0), Fill = StateBrush(slot.State), VerticalAlignment = VerticalAlignment.Center });
        stateRow.Children.Add(new TextBlock { Text = StateText(slot.State), Foreground = FaceMuted, FontSize = 10 });
        bottom.Children.Add(stateRow);
        bottom.Children.Add(new TextBlock
        {
            Text = spec is null ? "" : Loc.F("Rsu.ActiveCount", active),
            Foreground = active > 0 ? LedOn : FaceMuted,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });
        bottom.Children.Add(new TextBlock
        {
            Text = slot.IpAddress,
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

    private static FrameworkElement Screw(HorizontalAlignment side) => new Ellipse
    {
        Width = 7,
        Height = 7,
        Fill = ScrewBrush,
        Stroke = Frozen("#9CA3AF"),
        StrokeThickness = 0.6,
        HorizontalAlignment = side,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static int DotColumns(int count) => count switch
    {
        <= 4 => 2,
        <= 16 => 4,
        <= 24 => 4,
        <= 32 => 4,
        <= 45 => 5,
        _ => 6,
    };

    private string SlotTooltip(RsuSlotInfo slot)
    {
        var lines = new List<string> { Loc.F("Rsu.Slot", slot.Position) + $" · {slot.IpAddress}", StateText(slot.State) };
        if (slot.ConfiguredName is { } name) lines.Add(Loc.F("Rsu.Tip.Configured", name));
        if (slot.Detected is { } d) lines.Add(Loc.F("Rsu.Tip.Detected", RsuCardCatalog.ModelName(d.CardType), d.HardwareVersion, d.SoftwareVersion));
        if (slot.Spec is { } spec) lines.Add(KindLong(spec));
        return string.Join("\n", lines);
    }

    private void SelectSlot(byte position)
    {
        _selected = position;
        _selectedVci = null;
        _scrollToSelection = true;
        RebuildSlots();
        RebuildDetail();
        DetailScroll.ScrollToHome();
    }

    /// <summary>每个通道的有效状态：true=接通 / 高 / 输出中，false=断开，null=未读取。</summary>
    private List<bool?> ChannelStates(RsuSlotInfo slot, RsuCardSpec? spec)
    {
        var list = new List<bool?>();
        var rsu = _rsu;
        if (spec is null || rsu is null) return list;
        var pos = slot.Position;
        for (var i = 1; i <= spec.Channels; i++)
        {
            var ch = (byte)i;
            list.Add(spec.Kind switch
            {
                RsuCardKind.Matrix => rsu.GetMatrixChannelBus(pos, ch) > 0,
                RsuCardKind.Load => rsu.GetLoadChannelMode(spec.Type, pos, ch) != LxiLoadMode.LoadOff,
                RsuCardKind.DigitalIo => rsu.GetDioOutputPin(pos, ch),
                RsuCardKind.PwmOutput => PwmActive(rsu.GetPwmOutputState(pos, ch)),
                RsuCardKind.PwmInput => _pwmi.TryGetValue((pos, ch), out var m) ? m.FrequencyHz > 0 : null,
                RsuCardKind.AnalogInput => _ai.TryGetValue((pos, ch), out var v) ? Math.Abs(v) >= 0.05 : null,
                RsuCardKind.AnalogOutput => rsu.GetAoVoltage(pos, ch) is { } ao ? ao > 0 : false,
                _ => null,
            });
        }
        return list;
    }

    private static bool PwmActive((double FrequencyHz, double DutyPercent, bool Enabled)? s) =>
        s is { Enabled: true } st && st.FrequencyHz > 0 && st.DutyPercent > 0;

    // ============================ 控制面板 ============================

    private void RebuildDetail()
    {
        if (_closing) return;
        DetailActions.Children.Clear();

        if (SelectedVciCard is { } vciCard)
        {
            BuildVciDetail(vciCard);
            return;
        }
        var slot = SelectedSlot;
        if (slot is null || slot.IsEmpty)
        {
            DetailStripe.Background = Brushes.Transparent;
            DetailTitle.Text = slot is null ? Loc.T("Rsu.Detail.NoneTitle") : Loc.F("Rsu.Slot", slot.Position) + " · " + Loc.T("Rsu.SlotEmpty");
            DetailSubtitle.Text = _rsu is null ? Loc.T("Rsu.Gate.NoRsu") : Loc.T("Rsu.Detail.None");
            DetailHint.Text = _rsu is { Simulated: false } && _scan is null ? Loc.T("Rsu.Detail.ScanHint") : "";
            DetailScroll.Content = null;
            return;
        }

        var spec = slot.Spec;
        DetailStripe.Background = KindBrush(spec?.Kind ?? RsuCardKind.Unknown);
        DetailTitle.Text = Loc.F("Rsu.Slot", slot.Position) + " · " + (spec?.Model ?? RsuCardCatalog.ModelName(slot.EffectiveType ?? 0));
        var sub = new List<string>();
        if (spec is not null) sub.Add(KindLong(spec));
        if (slot.ConfiguredName is { } name) sub.Add(name);
        sub.Add("IP " + slot.IpAddress);
        sub.Add(StateText(slot.State));
        DetailSubtitle.Text = string.Join("  ·  ", sub);

        var hint = new List<string>();
        if (slot.State == RsuSlotState.Mismatch && slot.ConfiguredType is { } ct && slot.DetectedType is { } dt)
            hint.Add(Loc.F("Rsu.Mismatch.Detail", RsuCardCatalog.ModelName(ct), RsuCardCatalog.ModelName(dt)));
        if (slot.State == RsuSlotState.Missing) hint.Add(Loc.T("Rsu.Missing.Detail"));

        FrameworkElement? body = null;
        switch (spec?.Kind)
        {
            case RsuCardKind.Matrix:
                hint.Add(Loc.T("Rsu.Matrix.Hint"));
                body = BuildMatrixPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.ReleaseCard"), danger: true, () => ReleaseOneAsync(slot, spec));
                break;
            case RsuCardKind.Load:
                hint.Add(Loc.F("Rsu.Load.Hint", LoadModeText(spec.LoadModes.Count > 1 ? spec.LoadModes[1] : LxiLoadMode.LoadOff)));
                body = BuildLoadPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.ReleaseCard"), danger: true, () => ReleaseOneAsync(slot, spec));
                break;
            case RsuCardKind.DigitalIo:
                hint.Add(Loc.T("Rsu.Dio.Hint"));
                body = BuildDioPanel(slot);
                AddAction(Loc.T("Rsu.Action.ReadDi"), danger: false, () => ReadDiAsync(slot, quiet: false));
                AddAction(Loc.T("Rsu.Action.ReadDo"), danger: false, () => ReadDoAsync(slot));
                AddAction(Loc.T("Rsu.Action.DioReset"), danger: true, () => ReleaseOneAsync(slot, spec));
                break;
            case RsuCardKind.PwmOutput:
                hint.Add(Loc.T("Rsu.PwmOut.Hint"));
                body = BuildPwmOutPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.PwmClear"), danger: true, () => ReleaseOneAsync(slot, spec));
                break;
            case RsuCardKind.PwmInput:
                hint.Add(Loc.T("Rsu.PwmIn.Hint"));
                body = BuildPwmInPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.ReadAll"), danger: false, () => ReadAllPwmAsync(slot, spec));
                break;
            case RsuCardKind.AnalogInput:
                hint.Add(Loc.T("Rsu.Ai.Hint"));
                body = BuildAiPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.ReadAll"), danger: false, () => ReadAllAiAsync(slot, spec, quiet: false));
                break;
            case RsuCardKind.AnalogOutput:
                hint.Add(Loc.T("Rsu.Ao.Hint"));
                body = BuildAoPanel(slot, spec);
                AddAction(Loc.T("Rsu.Action.AoZero"), danger: true, () => ReleaseOneAsync(slot, spec));
                break;
            default:
                hint.Add(Loc.F("Rsu.Kind.Unknown", slot.EffectiveType is { } t ? $"0x{(byte)t:X2}" : "?"));
                break;
        }
        if (spec is { Kind: not (RsuCardKind.PwmInput or RsuCardKind.AnalogInput) }) hint.Add(Loc.T("Rsu.CacheNote"));
        // 负载卡 / DIO / PWM 卡：下面列出 RsuIo.ini 里落在这张卡上的脚本信号
        if (body is not null && spec?.Kind is RsuCardKind.Load or RsuCardKind.DigitalIo or RsuCardKind.PwmOutput or RsuCardKind.PwmInput)
        {
            var container = new StackPanel();
            container.Children.Add(body);
            container.Children.Add(BuildIoSignalList(slot, spec));
            body = container;
        }
        DetailHint.Text = string.Join("  ", hint);
        DetailScroll.Content = body;
    }

    /// <summary>RsuIo.ini 里落在本槽位板卡上的脚本信号（点位的板卡名与本槽位在 5U.ini 里的板卡名一致）；负载卡 / DIO 点击切换。</summary>
    private FrameworkElement BuildIoSignalList(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var rsu = _rsu!;
        var names = (slot.ConfiguredName ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var points = rsu.GetIoMapSnapshot()
            .Where(p => names.Any(n => n.Equals(p.CardName, StringComparison.OrdinalIgnoreCase)))
            .Where(p => _moduleFilter == 0 || p.SlotIndex == _moduleFilter)
            .ToList();
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(new TextBlock { Text = Loc.T("Rsu.Io.Signals"), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 0, 6) });
        if (points.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = Loc.T("Rsu.Io.NoSignalsHere"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), TextWrapping = TextWrapping.Wrap });
            return panel;
        }
        var wrap = FitWrap();
        foreach (var p in points)
        {
            var on = p.Kind switch
            {
                RsuIoKind.Load => p.Channel <= spec.Channels && rsu.GetLoadChannelMode(spec.Type, slot.Position, p.Channel) == p.Mode,
                RsuIoKind.Dio => p.Channel <= spec.Channels && rsu.GetDioOutputPin(slot.Position, p.Channel) != p.ActiveLow,
                RsuIoKind.PwmOut => rsu.GetPwmOutputState(slot.Position, p.Channel) is { Enabled: true },
                _ => false,
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                BorderBrush = on ? (Brush)FindResource("Ui.Brush.PassBorder") : (Brush)FindResource("BorderBrush"),
                Background = on ? (Brush)FindResource("Ui.Brush.PassSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
                Padding = new Thickness(8, 3, 10, 3),
                Margin = new Thickness(0, 0, 6, 6),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), Fill = on ? LedOn : LedOffLight, Stroke = on ? LedOnBorder : LedOffLightBorder, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = $"M{p.SlotIndex}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0), Foreground = (Brush)FindResource("MutedBrush") });
            row.Children.Add(new TextBlock { Text = p.SignalName, Foreground = (Brush)FindResource("TextBrush") });
            row.Children.Add(new TextBlock { Text = $"  {p}", FontFamily = (FontFamily)FindResource("Ui.Font.Mono"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") });
            chip.Child = row;
            var point = p;
            if (p.Kind is RsuIoKind.Load or RsuIoKind.Dio && p.Channel <= spec.Channels)
            {
                chip.Cursor = Cursors.Hand;
                chip.ToolTip = Loc.F("Rsu.Io.ChipTip", point.SignalName);
                chip.MouseLeftButtonUp += async (_, _) =>
                {
                    if (point.Kind == RsuIoKind.Load) await SetLoadAsync(slot, spec, point.Channel, on ? LxiLoadMode.LoadOff : point.Mode);
                    else await SetDoAsync(slot, point.Channel, on == point.ActiveLow);
                };
            }
            else
            {
                chip.ToolTip = point.Kind is RsuIoKind.PwmOut or RsuIoKind.PwmIn ? Loc.T("Rsu.Io.PwmChipTip") : null;
            }
            wrap.Children.Add(chip);
        }
        panel.Children.Add(wrap);
        return panel;
    }

    private void AddAction(string text, bool danger, Func<Task> action)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)FindResource(danger ? "DangerButton" : "ToolButton"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(6, 0, 0, 0),
        };
        button.Click += async (_, _) => await action();
        DetailActions.Children.Add(button);
    }

    private Task ReleaseOneAsync(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var what = spec.Kind switch
        {
            RsuCardKind.DigitalIo => Loc.F("Rsu.Op.DioReset", slot.Position),
            RsuCardKind.PwmOutput => Loc.F("Rsu.Op.PwmClear", slot.Position),
            RsuCardKind.AnalogOutput => Loc.F("Rsu.Op.AoZero", slot.Position),
            _ => Loc.F("Rsu.Op.Release", slot.Position),
        };
        return RunAsync(what, write: true, async (rsu, ct) =>
        {
            await ReleaseCardAsync(rsu, slot, spec, ct);
            Untouch(slot.Position);
            return null;
        });
    }

    // ---------- 矩阵卡 ----------

    private FrameworkElement BuildMatrixPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var rsu = _rsu!;
        var pos = slot.Position;
        // 只显示落在这张卡上的信号点位（点位的矩阵卡名与本槽位在 5U.ini 里的板卡名一致）
        var cardNames = (slot.ConfiguredName ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var points = rsu.GetMatrixMapSnapshot()
            .Where(p => cardNames.Any(n => n.Equals(p.CardName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var byCross = points.GroupBy(p => (p.Bus, p.Channel)).ToDictionary(g => g.Key, g => g.ToList());

        const double cell = 28;
        const double rowH = 34;
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        for (var c = 0; c < spec.Channels; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cell) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        for (var b = 0; b < spec.Buses; b++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rowH) });

        var resistorMask = spec.HasBusResistor ? rsu.GetMatrixBusResistorMask(pos) : (byte)0;

        // 通道竖线与表头
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            var closedBus = rsu.GetMatrixChannelBus(pos, ch);
            var head = new TextBlock
            {
                Text = c.ToString(CultureInfo.InvariantCulture),
                FontSize = 10.5,
                FontWeight = closedBus > 0 ? FontWeights.Bold : FontWeights.Normal,
                Foreground = closedBus > 0 ? (Brush)FindResource("PassBrush") : (Brush)FindResource("MutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                ToolTip = Loc.F("Rsu.Matrix.ChannelTip", c, closedBus == 0 ? Loc.T("Rsu.Op.Open") : Loc.F("Rsu.Matrix.Bus", closedBus)),
            };
            Grid.SetColumn(head, c);
            grid.Children.Add(head);

            var vline = new Rectangle
            {
                Width = 2,
                Fill = closedBus > 0 ? LedOn : MatrixChannelLine,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(vline, c);
            Grid.SetRow(vline, 1);
            Grid.SetRowSpan(vline, spec.Buses);
            grid.Children.Add(vline);
        }

        for (var b = 1; b <= spec.Buses; b++)
        {
            var bus = (byte)b;
            var row = b;
            var busUsed = Enumerable.Range(1, spec.Channels).Any(c => rsu.GetMatrixChannelBus(pos, (byte)c) == bus);

            // 总线横线
            var hline = new Rectangle
            {
                Height = 2,
                Fill = busUsed ? AccentStroke : MatrixBusLine,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(hline, row);
            Grid.SetColumn(hline, 1);
            Grid.SetColumnSpan(hline, spec.Channels);
            grid.Children.Add(hline);

            // 总线名称与 200Ω 电阻
            var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock
            {
                Text = Loc.F("Rsu.Matrix.Bus", b),
                FontWeight = FontWeights.SemiBold,
                Foreground = busUsed ? AccentStroke : (Brush)FindResource("TextBrush"),
                Width = 46,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (spec.HasBusResistor)
            {
                var bit = (byte)(1 << (b - 1));
                var res = new CheckBox
                {
                    Content = Loc.T("Rsu.Matrix.Resistor"),
                    IsChecked = (resistorMask & bit) != 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    ToolTip = Loc.F("Rsu.Matrix.ResistorTip", b),
                };
                res.Click += async (_, _) =>
                {
                    var current = rsu.GetMatrixBusResistorMask(pos);
                    var next = res.IsChecked == true ? (byte)(current | bit) : (byte)(current & ~bit);
                    await RunAsync(Loc.F("Rsu.Op.Resistor", pos, $"0x{next:X2}"), write: true, async (r, ct) =>
                    {
                        await r.SetMatrixBusResistorAsync(pos, next, ct);
                        return null;
                    });
                };
                label.Children.Add(res);
            }
            Grid.SetRow(label, row);
            grid.Children.Add(label);

            for (var c = 1; c <= spec.Channels; c++)
            {
                var ch = (byte)c;
                var closed = rsu.GetMatrixChannelBus(pos, ch) == bus;
                byCross.TryGetValue((bus, ch), out var signals);
                var dot = new Ellipse
                {
                    Width = closed ? 16 : signals is not null ? 12 : 9,
                    Height = closed ? 16 : signals is not null ? 12 : 9,
                    Fill = closed ? LedOn : signals is not null ? LedUnknown : LedOffLight,
                    Stroke = closed ? LedOnBorder : signals is not null ? AccentStroke : LedOffLightBorder,
                    StrokeThickness = signals is not null && !closed ? 2 : 1,
                    Effect = closed ? Glow() : null,
                };
                var hit = new Border
                {
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Child = dot,
                    ToolTip = CrossTip(ch, bus, closed, signals),
                };
                dot.HorizontalAlignment = HorizontalAlignment.Center;
                dot.VerticalAlignment = VerticalAlignment.Center;
                hit.MouseLeftButtonUp += async (_, _) => await ToggleCrossAsync(slot, spec, ch, bus);
                Grid.SetRow(hit, row);
                Grid.SetColumn(hit, c);
                grid.Children.Add(hit);
            }
        }

        var root = new StackPanel();
        root.Children.Add(grid);
        root.Children.Add(Legend(
            (LedOn, Loc.T("Rsu.Legend.Closed")),
            (LedUnknown, Loc.T("Rsu.Legend.Mapped")),
            (LedOffLight, Loc.T("Rsu.Legend.Open"))));

        if (points.Count > 0)
            root.Children.Add(BuildSignalList(slot, spec, points, byCross));
        else
            root.Children.Add(new TextBlock
            {
                Text = Loc.T("Rsu.Matrix.NoSignalsHere"),
                Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
                Margin = new Thickness(0, 10, 0, 0),
            });
        return root;
    }

    private string CrossTip(byte ch, byte bus, bool closed, List<RsuMatrixPoint>? signals)
    {
        var text = Loc.F("Rsu.Matrix.CellTip", ch, bus) + "  " + (closed ? Loc.T("Rsu.Legend.Closed") : Loc.T("Rsu.Legend.Open"));
        if (signals is { Count: > 0 })
            text += "\n" + Loc.F("Rsu.Matrix.CellSignals",
                string.Join(", ", signals.Select(s => $"Module {s.SlotIndex} {s.SignalName}")));
        return text;
    }

    private Task ToggleCrossAsync(RsuSlotInfo slot, RsuCardSpec spec, byte ch, byte bus)
    {
        var current = _rsu?.GetMatrixChannelBus(slot.Position, ch) ?? 0;
        var next = current == bus ? (byte)0 : bus;
        return RunAsync(Loc.F("Rsu.Op.MatrixSet", slot.Position, ch, next == 0 ? Loc.T("Rsu.Op.Open") : Loc.F("Rsu.Matrix.Bus", next)),
            write: true, async (rsu, ct) =>
            {
                await TrackedWriteAsync(slot, ch, next != 0, () => rsu.SetMatrixChannelAsync(spec.Type, slot.Position, ch, next, ct));
                return null;
            });
    }

    private FrameworkElement BuildSignalList(RsuSlotInfo slot, RsuCardSpec spec, IReadOnlyList<RsuMatrixPoint> points,
        Dictionary<(byte Bus, byte Channel), List<RsuMatrixPoint>> byCross)
    {
        var rsu = _rsu!;
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new TextBlock { Text = Loc.T("Rsu.Matrix.Signals"), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        var filter = new ComboBox { Width = 130, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
        filter.Items.Add(Loc.T("Rsu.Matrix.AllModules"));
        var modules = points.Select(p => p.SlotIndex).Distinct().OrderBy(i => i).ToList();
        foreach (var m in modules) filter.Items.Add($"Module {m}");
        filter.SelectedIndex = _moduleFilter > 0 && modules.Contains(_moduleFilter) ? modules.IndexOf(_moduleFilter) + 1 : 0;
        filter.SelectionChanged += (_, _) =>
        {
            _moduleFilter = filter.SelectedIndex <= 0 ? 0 : modules[filter.SelectedIndex - 1];
            RebuildDetail();
        };
        header.Children.Add(filter);
        panel.Children.Add(header);

        var wrap = FitWrap();
        foreach (var p in points.Where(p => _moduleFilter == 0 || p.SlotIndex == _moduleFilter))
        {
            var closed = p.Channel <= spec.Channels && p.Bus <= spec.Buses && rsu.GetMatrixChannelBus(slot.Position, p.Channel) == p.Bus;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                BorderBrush = closed ? (Brush)FindResource("Ui.Brush.PassBorder") : (Brush)FindResource("BorderBrush"),
                Background = closed ? (Brush)FindResource("Ui.Brush.PassSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
                Padding = new Thickness(8, 3, 10, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), Fill = closed ? LedOn : LedOffLight, Stroke = closed ? LedOnBorder : LedOffLightBorder, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = $"M{p.SlotIndex}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0), Foreground = (Brush)FindResource("MutedBrush") });
            row.Children.Add(new TextBlock { Text = p.SignalName, Foreground = (Brush)FindResource("TextBrush") });
            row.Children.Add(new TextBlock { Text = $"  {p}", FontFamily = (FontFamily)FindResource("Ui.Font.Mono"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") });
            chip.Child = row;
            var shared = byCross.TryGetValue((p.Bus, p.Channel), out var same)
                ? same.Where(o => o.SlotIndex != p.SlotIndex || !o.SignalName.Equals(p.SignalName, StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
            chip.ToolTip = Loc.F("Rsu.Matrix.CellTip", p.Channel, p.Bus) +
                (shared.Count > 0 ? "\n" + Loc.F("Rsu.Matrix.Shared", string.Join(", ", shared.Select(s => $"Module {s.SlotIndex} {s.SignalName}"))) : "");
            var point = p;
            chip.MouseLeftButtonUp += async (_, _) =>
            {
                if (point.Channel > spec.Channels || point.Bus > spec.Buses)
                {
                    SetStatus(Loc.F("Rsu.Matrix.OutOfRange", point));
                    return;
                }
                await ToggleCrossAsync(slot, spec, point.Channel, point.Bus);
            };
            wrap.Children.Add(chip);
        }
        panel.Children.Add(wrap);
        return panel;
    }

    // ---------- 负载卡 ----------

    private FrameworkElement BuildLoadPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var rsu = _rsu!;
        var pos = slot.Position;
        var wrap = FitWrap(new Thickness(0, 4, 0, 0));
        var onMode = spec.LoadModes.Count > 1 ? spec.LoadModes[1] : LxiLoadMode.LoadOff;
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            var mode = rsu.GetLoadChannelMode(spec.Type, pos, ch);
            var on = mode != LxiLoadMode.LoadOff;
            var tile = Tile(on);
            tile.Width = 160;
            var stack = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var led = new Ellipse
            {
                Width = 18,
                Height = 18,
                Fill = !on ? LedOffLight : (byte)mode >= 0x20 ? LoadLed2 : LoadLed1,
                Stroke = on ? Frozen("#92400E") : LedOffLightBorder,
                Effect = on ? Glow((byte)mode >= 0x20 ? Color.FromRgb(0xA8, 0x55, 0xF7) : Color.FromRgb(0xF5, 0x9E, 0x0B)) : null,
                Cursor = Cursors.Hand,
                ToolTip = Loc.F("Rsu.Load.LedTip", LoadModeText(onMode)),
                Margin = new Thickness(0, 0, 8, 0),
            };
            led.MouseLeftButtonUp += async (_, _) => await SetLoadAsync(slot, spec, ch, on ? LxiLoadMode.LoadOff : onMode);
            head.Children.Add(led);
            head.Children.Add(new TextBlock { Text = $"CH {c}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(head);

            var combo = new ComboBox { Height = 24, FontSize = 11, VerticalContentAlignment = VerticalAlignment.Center };
            foreach (var m in spec.LoadModes) combo.Items.Add(new ComboBoxItem { Content = LoadModeText(m), Tag = m });
            combo.SelectedIndex = Math.Max(0, spec.LoadModes.ToList().IndexOf(mode));
            combo.SelectionChanged += async (_, _) =>
            {
                if (combo.SelectedItem is ComboBoxItem { Tag: LxiLoadMode next } && next != rsu.GetLoadChannelMode(spec.Type, pos, ch))
                    await SetLoadAsync(slot, spec, ch, next);
            };
            stack.Children.Add(combo);
            tile.Child = stack;
            wrap.Children.Add(tile);
        }
        var root = new StackPanel();
        root.Children.Add(wrap);
        root.Children.Add(Legend((LoadLed1, "LOAD1"), (LoadLed2, "LOAD2"), (LedOffLight, Loc.T("Rsu.Legend.Open"))));
        return root;
    }

    private Task SetLoadAsync(RsuSlotInfo slot, RsuCardSpec spec, byte ch, LxiLoadMode mode) =>
        RunAsync(Loc.F("Rsu.Op.LoadSet", slot.Position, ch, LoadModeText(mode)), write: true, async (rsu, ct) =>
        {
            await TrackedWriteAsync(slot, ch, mode != LxiLoadMode.LoadOff, () => rsu.SetLoadChannelAsync(spec.Type, slot.Position, ch, mode, ct));
            return null;
        });

    // ---------- DIO ----------

    private FrameworkElement BuildDioPanel(RsuSlotInfo slot)
    {
        var rsu = _rsu!;
        var pos = slot.Position;
        var root = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        for (var g = 0; g < 3; g++)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                Background = (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
                Padding = new Thickness(10, 6, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            for (var i = 0; i < 15; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var title = new TextBlock
            {
                Text = Loc.F("Rsu.Dio.Group", $"0xB{g + 1}", g * 15 + 1, g * 15 + 15),
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("AccentBrush"),
                Margin = new Thickness(0, 0, 0, 4),
            };
            Grid.SetColumnSpan(title, 16);
            grid.Children.Add(title);

            AddRowLabel(grid, 1, Loc.T("Rsu.Dio.DO"));
            AddRowLabel(grid, 2, Loc.T("Rsu.Dio.DI"));
            for (var i = 0; i < 15; i++)
            {
                var pin = (byte)(g * 15 + i + 1);
                var high = rsu.GetDioOutputPin(pos, pin);
                var doCell = PinCell(pin, high, clickable: true);
                doCell.ToolTip = Loc.F("Rsu.Dio.DoTip", pin, high ? Loc.T("Rsu.High") : Loc.T("Rsu.Low"));
                doCell.MouseLeftButtonUp += async (_, _) => await SetDoAsync(slot, pin, !rsu.GetDioOutputPin(pos, pin));
                Grid.SetRow(doCell, 1);
                Grid.SetColumn(doCell, i + 1);
                grid.Children.Add(doCell);

                bool? di = _di.TryGetValue((pos, pin), out var d) ? d : null;
                var diCell = PinCell(pin, di, clickable: false);
                diCell.ToolTip = Loc.F("Rsu.Dio.DiTip", pin, di is null ? Loc.T("Rsu.NotRead") : di.Value ? Loc.T("Rsu.High") : Loc.T("Rsu.Low"));
                Grid.SetRow(diCell, 2);
                Grid.SetColumn(diCell, i + 1);
                grid.Children.Add(diCell);
            }
            card.Child = grid;
            root.Children.Add(card);
        }
        root.Children.Add(Legend((LedOn, Loc.T("Rsu.High")), (LedOffLight, Loc.T("Rsu.Low")), (LedUnknown, Loc.T("Rsu.NotRead"))));
        return root;
    }

    private void AddRowLabel(Grid grid, int row, string text)
    {
        var label = new TextBlock { Text = text, Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        Grid.SetRow(label, row);
        grid.Children.Add(label);
    }

    private FrameworkElement PinCell(byte pin, bool? high, bool clickable)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 3) };
        stack.Children.Add(new Ellipse
        {
            Width = 18,
            Height = 18,
            Fill = high == true ? LedOn : high == false ? LedOffLight : LedUnknown,
            Stroke = high == true ? LedOnBorder : high == false ? LedOffLightBorder : Frozen("#CBD5E1"),
            StrokeDashArray = high is null ? new DoubleCollection { 2, 2 } : null,
            Effect = high == true ? Glow() : null,
        });
        stack.Children.Add(new TextBlock
        {
            Text = pin.ToString(CultureInfo.InvariantCulture),
            FontSize = 10,
            Foreground = (Brush)FindResource("MutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        return new Border { Background = Brushes.Transparent, Child = stack, Cursor = clickable ? Cursors.Hand : Cursors.Arrow };
    }

    private Task SetDoAsync(RsuSlotInfo slot, byte pin, bool high) =>
        RunAsync(Loc.F("Rsu.Op.DoSet", slot.Position, pin, high ? Loc.T("Rsu.High") : Loc.T("Rsu.Low")), write: true, async (rsu, ct) =>
        {
            await TrackedWriteAsync(slot, pin, high, () => rsu.SetDioOutputPinAsync(slot.Position, pin, high, ct));
            return null;
        });

    private Task ReadDiAsync(RsuSlotInfo slot, bool quiet) =>
        RunAsync(Loc.F("Rsu.Op.ReadDi", slot.Position), write: false, async (rsu, ct) =>
        {
            for (var g = 0; g < 3; g++)
            {
                var bits = await rsu.ReadDioInputGroupAsync(slot.Position, (byte)(0xB1 + g), ct);
                for (var i = 0; i < 15; i++) _di[(slot.Position, (byte)(g * 15 + i + 1))] = bits[i];
            }
            return quiet ? Loc.F("Rsu.Polled", Loc.F("Rsu.Op.ReadDi", slot.Position)) : null;
        }, quiet);

    private Task ReadDoAsync(RsuSlotInfo slot) =>
        RunAsync(Loc.F("Rsu.Op.ReadDo", slot.Position), write: false, async (rsu, ct) =>
        {
            var high = 0;
            for (var g = 0; g < 3; g++)
                high += (await rsu.ReadDioOutputGroupAsync(slot.Position, (byte)(0xB1 + g), ct)).Count(b => b);
            return Loc.F("Rsu.Dio.ReadDoResult", high);
        });

    // ---------- PWM 输出 ----------

    private FrameworkElement BuildPwmOutPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var rsu = _rsu!;
        var pos = slot.Position;
        if (_pwmChannel < 1 || _pwmChannel > spec.Channels) _pwmChannel = 1;
        var root = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var wrap = FitWrap();
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            var state = rsu.GetPwmOutputState(pos, ch);
            var on = PwmActive(state);
            var chip = ValueChip(c, on, state is { } s ? $"{FormatHz(s.FrequencyHz)} · {s.DutyPercent:0.#}%" : Loc.T("Rsu.NotRead"), _pwmChannel == ch);
            chip.ToolTip = Loc.T("Rsu.PwmOut.ChipTip");
            chip.MouseLeftButtonUp += (_, _) =>
            {
                _pwmChannel = ch;
                if (rsu.GetPwmOutputState(pos, ch) is { } st && st.FrequencyHz > 0)
                {
                    _pwmFreq = st.FrequencyHz.ToString("0.###", CultureInfo.InvariantCulture);
                    _pwmDuty = st.DutyPercent.ToString("0.###", CultureInfo.InvariantCulture);
                }
                RebuildDetail();
            };
            wrap.Children.Add(chip);
        }
        root.Children.Add(wrap);

        var editor = EditorRow();
        var channel = ChannelCombo(spec.Channels, _pwmChannel, ch => _pwmChannel = ch);
        var freq = EditorBox(_pwmFreq, 110, t => _pwmFreq = t);
        var duty = EditorBox(_pwmDuty, 80, t => _pwmDuty = t);
        editor.Children.Add(EditorLabel(Loc.T("Rsu.Pwm.Channel")));
        editor.Children.Add(channel);
        editor.Children.Add(EditorLabel(Loc.T("Rsu.Pwm.Freq")));
        editor.Children.Add(freq);
        editor.Children.Add(EditorLabel(Loc.T("Rsu.Pwm.Duty")));
        editor.Children.Add(duty);
        var output = EditorButton(Loc.T("Rsu.Pwm.Output"), primary: true);
        output.Click += async (_, _) => await SetPwmAsync(slot, stop: false);
        var stopButton = EditorButton(Loc.T("Rsu.Pwm.StopCh"), primary: false);
        stopButton.Click += async (_, _) => await SetPwmAsync(slot, stop: true);
        editor.Children.Add(output);
        editor.Children.Add(stopButton);
        root.Children.Add(editor);
        return root;
    }

    private Task SetPwmAsync(RsuSlotInfo slot, bool stop)
    {
        var ch = _pwmChannel;
        if (!TryParse(_pwmFreq, out var freq) || freq < MinPwmFrequencyHz || freq > MaxPwmFrequencyHz)
        {
            SetStatus(Loc.F("Rsu.Invalid.Freq", MinPwmFrequencyHz, MaxPwmFrequencyHz));
            return Task.CompletedTask;
        }
        double duty = 0;
        if (!stop && (!TryParse(_pwmDuty, out duty) || duty is < 0 or > 100))
        {
            SetStatus(Loc.T("Rsu.Invalid.Duty"));
            return Task.CompletedTask;
        }
        // 停止 = 保持周期、占空比置 0（与 FigKey RSU 步骤收尾时的安全帧一致）
        return RunAsync(Loc.F("Rsu.Op.PwmSet", slot.Position, ch, FormatHz(freq), duty.ToString("0.###", CultureInfo.InvariantCulture)),
            write: true, async (rsu, ct) =>
            {
                await TrackedWriteAsync(slot, ch, duty > 0, () => rsu.SetPwmOutputAsync(slot.Position, ch, freq, duty, enable: true, ct));
                return null;
            });
    }

    // ---------- PWM 采集 ----------

    private FrameworkElement BuildPwmInPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var pos = slot.Position;
        var wrap = FitWrap(new Thickness(0, 4, 0, 0));
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            var has = _pwmi.TryGetValue((pos, ch), out var m);
            var chip = ValueChip(c, has ? m.FrequencyHz > 0 : null,
                has ? $"{FormatHz(m.FrequencyHz)} · {m.DutyPercent:0.#}%" : Loc.T("Rsu.NotRead"), false);
            chip.ToolTip = has ? Loc.F("Rsu.PwmIn.Tip", m.HighTimeNs, m.LowTimeNs) : Loc.T("Rsu.ClickToRead");
            chip.MouseLeftButtonUp += async (_, _) =>
                await RunAsync(Loc.F("Rsu.Op.PwmRead", pos) + $" CH{ch}", write: false, async (rsu, ct) =>
                {
                    var r = await rsu.ReadPwmInputAsync(pos, ch, ct);
                    _pwmi[(pos, ch)] = r;
                    return $"{FormatHz(r.FrequencyHz)} · {r.DutyPercent:0.##}%";
                });
            wrap.Children.Add(chip);
        }
        return wrap;
    }

    private Task ReadAllPwmAsync(RsuSlotInfo slot, RsuCardSpec spec) =>
        RunAsync(Loc.F("Rsu.Op.PwmRead", slot.Position), write: false, async (rsu, ct) =>
        {
            for (var c = 1; c <= spec.Channels; c++)
                _pwmi[(slot.Position, (byte)c)] = await rsu.ReadPwmInputAsync(slot.Position, (byte)c, ct);
            return Loc.F("Rsu.ReadCount", spec.Channels);
        });

    // ---------- AI ----------

    private static readonly Brush AiBrush = Frozen("#06B6D4");

    /// <summary>记一次 AI 读数：更新当前值，并追加到该通道的读数历史（超过上限丢掉最早的）。</summary>
    private void RecordAi(byte pos, byte ch, double volts)
    {
        _ai[(pos, ch)] = volts;
        if (!_aiHistory.TryGetValue((pos, ch), out var list)) _aiHistory[(pos, ch)] = list = new List<double>();
        list.Add(volts);
        if (list.Count > AiHistoryMax) list.RemoveRange(0, list.Count - AiHistoryMax);
    }

    /// <summary>RsuIo.ini 里落在本槽位板卡上的某类点位（点位板卡名与本槽位在 5U.ini 里的板卡名一致）。</summary>
    private IReadOnlyList<RsuIoPoint> IoPointsOnSlot(RsuSlotInfo slot, RsuIoKind kind)
    {
        var names = (slot.ConfiguredName ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return _rsu?.GetIoMapSnapshot()
            .Where(p => p.Kind == kind && names.Any(n => n.Equals(p.CardName, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.SlotIndex).ThenBy(p => p.Channel)
            .ToList() ?? [];
    }

    private IReadOnlyList<RsuIoPoint> AiPointsOnSlot(RsuSlotInfo slot) => IoPointsOnSlot(slot, RsuIoKind.AiIn);

    /// <summary>信号卡片左上角的 Module 号标签。</summary>
    private static Border ModuleBadge(int module, Brush brush)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = brush,
            Padding = new Thickness(5, 0, 5, 1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = $"M{module}", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
        };
        DockPanel.SetDock(badge, Dock.Left);
        return badge;
    }

    private Task ReadAiChannelAsync(byte pos, byte ch) =>
        RunAsync(Loc.F("Rsu.Op.AiRead", pos) + $" CH{ch}", write: false, async (rsu, ct) =>
        {
            var r = await rsu.ReadAiVoltageAsync(pos, ch, ct);
            RecordAi(pos, ch, r);
            return $"{r:0.000} V";
        });

    private FrameworkElement BuildAiPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var pos = slot.Position;
        var points = AiPointsOnSlot(slot);
        var byChannel = points.GroupBy(p => p.Channel).ToDictionary(g => g.Key, g => g.ToList());
        var root = new StackPanel();
        // 配置了脚本信号时，信号视图放在上面，下面是全部通道
        if (points.Count > 0)
        {
            root.Children.Add(BuildAiSignalView(slot, points));
            root.Children.Add(new TextBlock { Text = Loc.F("Rsu.Ai.AllChannels", spec.Channels), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 6, 0, 4) });
        }
        var wrap = FitWrap(new Thickness(0, 4, 0, 0));
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            double? v = _ai.TryGetValue((pos, ch), out var value) ? value : null;
            // 通道上配置了脚本信号时在通道号下面标出（M1 Voltage）；有信号的卡上其他通道留一行空白，各行高度一致
            var caption = byChannel.TryGetValue(ch, out var signals) ? string.Join(", ", signals.Select(p => $"M{p.SlotIndex} {p.SignalName}"))
                : points.Count > 0 ? "" : null;
            var chip = MeterChip(c, v, -10, 10, AiBrush, caption: caption);
            chip.ToolTip = string.IsNullOrEmpty(caption) ? Loc.T("Rsu.ClickToRead") : caption + "\n" + Loc.T("Rsu.ClickToRead");
            chip.MouseLeftButtonUp += async (_, _) => await ReadAiChannelAsync(pos, ch);
            wrap.Children.Add(chip);
        }
        root.Children.Add(wrap);
        if (points.Count == 0) root.Children.Add(BuildAiSignalView(slot, points));
        return root;
    }

    /// <summary>
    /// AI 信号视图：按 Module 列出 RsuIo.ini 里落在这张卡上的信号，显示换算后的工程值、原始电压、工程量程条和最近读数曲线。
    /// 点信号卡片读一次；勾选「自动刷新输入」时每 1.5 s 读一次全部通道，曲线随之更新。
    /// </summary>
    private FrameworkElement BuildAiSignalView(RsuSlotInfo slot, IReadOnlyList<RsuIoPoint> points)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        header.Children.Add(new TextBlock { Text = Loc.T("Rsu.Ai.View"), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        var modules = points.Select(p => p.SlotIndex).Distinct().OrderBy(i => i).ToList();
        if (modules.Count > 1)
        {
            var filter = new ComboBox { Width = 130, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
            filter.Items.Add(Loc.T("Rsu.Matrix.AllModules"));
            foreach (var m in modules) filter.Items.Add($"Module {m}");
            filter.SelectedIndex = _moduleFilter > 0 && modules.Contains(_moduleFilter) ? modules.IndexOf(_moduleFilter) + 1 : 0;
            filter.SelectionChanged += (_, _) =>
            {
                _moduleFilter = filter.SelectedIndex <= 0 ? 0 : modules[filter.SelectedIndex - 1];
                RebuildDetail();
            };
            header.Children.Add(filter);
        }
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock
        {
            Text = points.Count == 0 ? Loc.T("Rsu.Ai.NoSignalsHere") : Loc.F("Rsu.Ai.ViewHint", AiHistoryMax),
            Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        // 所有信号卡片连排（按 Module、通道排序），卡片标题带 Module 号
        var wrap = FitWrap();
        foreach (var p in points.Where(p => _moduleFilter == 0 || p.SlotIndex == _moduleFilter))
            wrap.Children.Add(AiSignalTile(slot.Position, p));
        panel.Children.Add(wrap);
        return panel;
    }

    private Border AiSignalTile(byte pos, RsuIoPoint p)
    {
        double? raw = _ai.TryGetValue((pos, p.Channel), out var r) ? r : null;
        var history = _aiHistory.TryGetValue((pos, p.Channel), out var h) ? h.Select(p.Scale).ToList() : [];
        var unit = p.DisplayUnit;
        var lo = Math.Min(p.Scale(-10), p.Scale(10));
        var hi = Math.Max(p.Scale(-10), p.Scale(10));

        var tile = new Border
        {
            Width = 236,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            Background = (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            ToolTip = Loc.T("Rsu.Ai.TileTip"),
        };
        tile.MouseLeftButtonUp += async (_, _) => await ReadAiChannelAsync(pos, p.Channel);
        var stack = new StackPanel();
        var head = new DockPanel();
        var chText = new TextBlock { Text = $"CH {p.Channel}", FontFamily = (FontFamily)FindResource("Ui.Font.Mono"), Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(chText, Dock.Right);
        head.Children.Add(chText);
        head.Children.Add(ModuleBadge(p.SlotIndex, AiBrush));
        head.Children.Add(new TextBlock { Text = p.SignalName, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = raw is { } rv ? $"{p.Scale(rv):0.000} {unit}" : Loc.T("Rsu.NotRead"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 2, 0, 0),
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{p}" + (raw is { } rv2 ? "  ·  " + Loc.F("Rsu.Ai.Raw", rv2.ToString("0.000", CultureInfo.InvariantCulture)) : ""),
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 6),
        });
        // 工程量程条（AI45 输入 ±10 V 换算后的范围）
        stack.Children.Add(RangeBar(raw is { } rv3 ? p.Scale(rv3) : null, lo, hi, AiBrush));
        var scale = new DockPanel { Margin = new Thickness(0, 1, 0, 4) };
        var hiText = new TextBlock { Text = $"{hi:0.##} {unit}", FontSize = 10, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") };
        DockPanel.SetDock(hiText, Dock.Right);
        scale.Children.Add(hiText);
        scale.Children.Add(new TextBlock { Text = $"{lo:0.##}", FontSize = 10, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") });
        stack.Children.Add(scale);
        stack.Children.Add(Sparkline(history, 214, 42));
        stack.Children.Add(new TextBlock
        {
            Text = history.Count >= 2
                ? Loc.F("Rsu.Ai.Stats", history.Min().ToString("0.000", CultureInfo.InvariantCulture), history.Max().ToString("0.000", CultureInfo.InvariantCulture),
                    history.Average().ToString("0.000", CultureInfo.InvariantCulture), history.Count)
                : Loc.T("Rsu.Ai.NeedMore"),
            FontSize = 10,
            Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
            Margin = new Thickness(0, 3, 0, 0),
        });
        tile.Child = stack;
        return tile;
    }

    /// <summary>量程条：从 0（不在量程内时从量程端点）画到当前值。</summary>
    private Grid RangeBar(double? value, double min, double max, Brush barBrush)
    {
        var track = new Grid { Height = 6 };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = LedOffLight });
        if (value is { } v && max > min)
        {
            var span = max - min;
            var zero = Math.Clamp((0 - min) / span, 0, 1);
            var at = Math.Clamp((v - min) / span, 0, 1);
            var left = Math.Min(zero, at);
            var width = Math.Abs(at - zero);
            var bar = new Border { CornerRadius = new CornerRadius(3), Background = barBrush, HorizontalAlignment = HorizontalAlignment.Left };
            track.SizeChanged += (_, e) =>
            {
                bar.Margin = new Thickness(e.NewSize.Width * left, 0, 0, 0);
                bar.Width = Math.Max(2, e.NewSize.Width * width);
            };
            track.Children.Add(bar);
        }
        return track;
    }

    /// <summary>读数曲线：按历史读数的最小 / 最大值上下留白缩放，最后一个点加圆点。</summary>
    private FrameworkElement Sparkline(IReadOnlyList<double> values, double width, double height)
    {
        var canvas = new Canvas { Width = width, Height = height, Background = (Brush)FindResource("PanelBrush"), ClipToBounds = true };
        if (values.Count < 2) return new Border { Child = canvas, BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
        var min = values.Min();
        var max = values.Max();
        var span = max - min;
        if (span < 1e-9) { min -= 0.5; max += 0.5; span = 1; }
        const double pad = 4;
        double X(int i) => pad + (width - 2 * pad) * i / (values.Count - 1);
        double Y(double v) => height - pad - (height - 2 * pad) * (v - min) / span;
        var line = new Polyline { Stroke = AiBrush, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round };
        for (var i = 0; i < values.Count; i++) line.Points.Add(new Point(X(i), Y(values[i])));
        canvas.Children.Add(line);
        var last = new Ellipse { Width = 6, Height = 6, Fill = AiBrush };
        Canvas.SetLeft(last, X(values.Count - 1) - 3);
        Canvas.SetTop(last, Y(values[^1]) - 3);
        canvas.Children.Add(last);
        return new Border { Child = canvas, BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
    }

    private Task ReadAllAiAsync(RsuSlotInfo slot, RsuCardSpec spec, bool quiet) =>
        RunAsync(Loc.F("Rsu.Op.AiRead", slot.Position), write: false, async (rsu, ct) =>
        {
            for (var c = 1; c <= spec.Channels; c++)
                RecordAi(slot.Position, (byte)c, await rsu.ReadAiVoltageAsync(slot.Position, (byte)c, ct));
            return quiet ? Loc.F("Rsu.Polled", Loc.F("Rsu.Op.AiRead", slot.Position)) : Loc.F("Rsu.ReadCount", spec.Channels);
        }, quiet);

    // ---------- AO ----------

    private FrameworkElement BuildAoPanel(RsuSlotInfo slot, RsuCardSpec spec)
    {
        var rsu = _rsu!;
        var pos = slot.Position;
        if (_aoChannel < 1 || _aoChannel > spec.Channels) _aoChannel = 1;
        var root = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        // 配置了脚本信号时，AO 信号视图放在上面，下面是全部通道和手动输出
        var points = IoPointsOnSlot(slot, RsuIoKind.AoOut);
        var byChannel = points.GroupBy(p => p.Channel).ToDictionary(g => g.Key, g => g.ToList());
        root.Children.Add(BuildAoSignalView(slot, points));
        if (points.Count > 0)
            root.Children.Add(new TextBlock { Text = Loc.F("Rsu.Ai.AllChannels", spec.Channels), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 6, 0, 4) });
        var wrap = FitWrap();
        for (var c = 1; c <= spec.Channels; c++)
        {
            var ch = (byte)c;
            var v = rsu.GetAoVoltage(pos, ch);
            var caption = byChannel.TryGetValue(ch, out var signals) ? string.Join(", ", signals.Select(p => $"M{p.SlotIndex} {p.SignalName}"))
                : points.Count > 0 ? "" : null;
            var chip = MeterChip(c, v, 0, 10, AoBrush, selected: _aoChannel == ch, caption: caption);
            chip.ToolTip = string.IsNullOrEmpty(caption) ? Loc.T("Rsu.Ao.ChipTip") : caption + "\n" + Loc.T("Rsu.Ao.ChipTip");
            chip.MouseLeftButtonUp += (_, _) =>
            {
                _aoChannel = ch;
                if (rsu.GetAoVoltage(pos, ch) is { } cur) _aoVolt = cur.ToString("0.###", CultureInfo.InvariantCulture);
                RebuildDetail();
            };
            wrap.Children.Add(chip);
        }
        root.Children.Add(wrap);

        var editor = EditorRow();
        editor.Children.Add(EditorLabel(Loc.T("Rsu.Pwm.Channel")));
        editor.Children.Add(ChannelCombo(spec.Channels, _aoChannel, ch => _aoChannel = ch));
        editor.Children.Add(EditorLabel(Loc.T("Rsu.Ao.Volt")));
        editor.Children.Add(EditorBox(_aoVolt, 90, t => _aoVolt = t));
        var set = EditorButton(Loc.T("Rsu.Ao.Set"), primary: true);
        set.Click += async (_, _) =>
        {
            var ch = _aoChannel;
            if (!TryParse(_aoVolt, out var volts) || volts is < 0 or > 10)
            {
                SetStatus(Loc.T("Rsu.Invalid.Volt"));
                return;
            }
            await SetAoAsync(slot, ch, volts);
        };
        editor.Children.Add(set);
        root.Children.Add(editor);
        return root;
    }

    private static readonly Brush AoBrush = Frozen("#14B8A6");

    private Task SetAoAsync(RsuSlotInfo slot, byte ch, double volts) =>
        RunAsync(Loc.F("Rsu.Op.AoSet", slot.Position, ch, volts.ToString("0.###", CultureInfo.InvariantCulture)), write: true, async (r, ct) =>
        {
            await TrackedWriteAsync(slot, ch, volts > 0, () => r.SetAoVoltageAsync(slot.Position, ch, volts, ct));
            return null;
        });

    /// <summary>
    /// AO 信号视图：RsuIo.ini 里落在这张卡上的 AO 信号卡片（当前输出、0–10 V 条、接通 / 断开按钮）；
    /// 同一信号配了 AI 通道时显示回读值和偏差，可点「回读」读一次。没有配置时只显示提示。
    /// </summary>
    private FrameworkElement BuildAoSignalView(RsuSlotInfo slot, IReadOnlyList<RsuIoPoint> points)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        header.Children.Add(new TextBlock { Text = Loc.T("Rsu.Ao.View"), Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        var modules = points.Select(p => p.SlotIndex).Distinct().OrderBy(i => i).ToList();
        if (modules.Count > 1)
        {
            var filter = new ComboBox { Width = 130, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
            filter.Items.Add(Loc.T("Rsu.Matrix.AllModules"));
            foreach (var m in modules) filter.Items.Add($"Module {m}");
            filter.SelectedIndex = _moduleFilter > 0 && modules.Contains(_moduleFilter) ? modules.IndexOf(_moduleFilter) + 1 : 0;
            filter.SelectionChanged += (_, _) =>
            {
                _moduleFilter = filter.SelectedIndex <= 0 ? 0 : modules[filter.SelectedIndex - 1];
                RebuildDetail();
            };
            header.Children.Add(filter);
        }
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock
        {
            Text = points.Count == 0 ? Loc.T("Rsu.Ao.NoSignalsHere") : Loc.T("Rsu.Ao.ViewHint"),
            Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var wrap = FitWrap();
        foreach (var p in points.Where(p => _moduleFilter == 0 || p.SlotIndex == _moduleFilter))
            wrap.Children.Add(AoSignalTile(slot, p));
        panel.Children.Add(wrap);
        return panel;
    }

    private Border AoSignalTile(RsuSlotInfo slot, RsuIoPoint p)
    {
        var rsu = _rsu!;
        var current = p.Channel <= 15 ? rsu.GetAoVoltage(slot.Position, p.Channel) : null;
        var tile = new Border
        {
            Width = 236,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = current is > 0 ? AoBrush : (Brush)FindResource("BorderBrush"),
            Background = (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 8, 8),
        };
        var stack = new StackPanel();
        var head = new DockPanel();
        var chText = new TextBlock { Text = $"CH {p.Channel}", FontFamily = (FontFamily)FindResource("Ui.Font.Mono"), Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(chText, Dock.Right);
        head.Children.Add(chText);
        head.Children.Add(ModuleBadge(p.SlotIndex, AoBrush));
        head.Children.Add(new TextBlock { Text = p.SignalName, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = current is { } v ? $"{v:0.000} V" : Loc.T("Rsu.Ao.NotSet"),
            FontSize = current is null ? 16 : 22,
            FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource(current is null ? "MutedBrush" : "TextBrush"),
            Margin = new Thickness(0, current is null ? 6 : 2, 0, current is null ? 4 : 0),
        });
        stack.Children.Add(new TextBlock
        {
            Text = p.ToString(),
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"),
            Margin = new Thickness(0, 0, 0, 6),
        });
        stack.Children.Add(RangeBar(current, 0, RsuIoConfig.AoMaxVolts, AoBrush));
        var scale = new DockPanel { Margin = new Thickness(0, 1, 0, 6) };
        var hiText = new TextBlock { Text = $"{RsuIoConfig.AoMaxVolts:0} V", FontSize = 10, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") };
        DockPanel.SetDock(hiText, Dock.Right);
        scale.Children.Add(hiText);
        scale.Children.Add(new TextBlock { Text = "0", FontSize = 10, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") });
        stack.Children.Add(scale);

        // 接通 / 断开（与脚本 Relay 信号-T / -F 输出相同的电压）
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (text, volts) in new[] { (Loc.F("Rsu.Ao.On", p.AoOn.ToString("0.###", CultureInfo.InvariantCulture)), p.AoOn), (Loc.F("Rsu.Ao.Off", p.AoOff.ToString("0.###", CultureInfo.InvariantCulture)), p.AoOff) })
        {
            var button = new Button { Content = text, Style = (Style)FindResource("ToolButton"), Height = 26, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 6, 0), FontSize = 11 };
            var target = volts;
            button.Click += async (_, _) =>
            {
                if (p.Channel > 15)
                {
                    SetStatus(Loc.F("Rsu.Matrix.OutOfRange", p));
                    return;
                }
                await SetAoAsync(slot, p.Channel, target);
            };
            buttons.Children.Add(button);
        }
        stack.Children.Add(buttons);

        // 同一信号配了 AI 通道：显示回读（工程值）和与当前输出的偏差
        var ai = rsu.FindIoRoutes(p.SlotIndex, p.SignalName).FirstOrDefault(x => x.Kind == RsuIoKind.AiIn);
        if (ai.Card is not null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var hasPos = rsu.TryResolveIoCard(ai, out _, out var aiPos);
            var read = new Button { Content = Loc.T("Rsu.Ao.Readback"), Style = (Style)FindResource("ToolButton"), Height = 24, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, IsEnabled = hasPos };
            read.Click += async (_, _) => await ReadAiChannelAsync(aiPos, ai.Channel);
            DockPanel.SetDock(read, Dock.Right);
            row.Children.Add(read);
            string text;
            if (hasPos && _ai.TryGetValue((aiPos, ai.Channel), out var raw))
            {
                var value = ai.Scale(raw);
                text = Loc.F("Rsu.Ao.ReadbackValue", $"{ai.CardName}:CH{ai.Channel}", $"{value:0.000} {ai.DisplayUnit}");
                if (current is { } set && ai.DisplayUnit == "V")
                    text += "  " + Loc.F("Rsu.Ao.Deviation", (value - set).ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture));
            }
            else text = Loc.F("Rsu.Ao.ReadbackValue", $"{ai.CardName}:CH{ai.Channel}", Loc.T("Rsu.NotRead"));
            row.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(row);
        }
        tile.Child = stack;
        return tile;
    }

    // ============================ 通用小部件 ============================

    /// <summary>控制面板外层可以横向滚动（矩阵卡较宽），WrapPanel 的最大宽度要跟可视区一致才会换行。</summary>
    private WrapPanel FitWrap(Thickness? margin = null)
    {
        var wrap = new WrapPanel { Margin = margin ?? new Thickness(0) };
        wrap.SetBinding(MaxWidthProperty, new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportWidth)) { Source = DetailScroll });
        return wrap;
    }

    private Border Tile(bool active) => new()
    {
        CornerRadius = new CornerRadius(6),
        BorderThickness = new Thickness(1),
        BorderBrush = active ? (Brush)FindResource("Ui.Brush.WarnBorder") : (Brush)FindResource("BorderBrush"),
        Background = active ? (Brush)FindResource("Ui.Brush.WarnSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
        Padding = new Thickness(8, 6, 8, 8),
        Margin = new Thickness(0, 0, 8, 8),
    };

    private Border ValueChip(int channel, bool? on, string value, bool selected)
    {
        var chip = new Border
        {
            Width = 132,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? AccentStroke : on == true ? (Brush)FindResource("Ui.Brush.PassBorder") : (Brush)FindResource("BorderBrush"),
            Background = on == true ? (Brush)FindResource("Ui.Brush.PassSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(8, 5, 8, 6),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.Hand,
        };
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Ellipse
        {
            Width = 10,
            Height = 10,
            Margin = new Thickness(0, 0, 6, 0),
            Fill = on == true ? LedOn : on == false ? LedOffLight : LedUnknown,
            Stroke = on == true ? LedOnBorder : LedOffLightBorder,
            StrokeDashArray = on is null ? new DoubleCollection { 2, 2 } : null,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock { Text = $"CH {channel}", FontWeight = FontWeights.SemiBold });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = value,
            Margin = new Thickness(0, 3, 0, 0),
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("MutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        chip.Child = stack;
        return chip;
    }

    private Border MeterChip(int channel, double? volts, double min, double max, Brush barBrush, bool selected = false, string? caption = null)
    {
        var chip = new Border
        {
            Width = 112,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? AccentStroke : (Brush)FindResource("BorderBrush"),
            Background = (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(8, 5, 8, 7),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.Hand,
        };
        var stack = new StackPanel();
        var head = new DockPanel();
        head.Children.Add(new TextBlock { Text = $"CH {channel}", FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("MutedBrush") });
        stack.Children.Add(head);
        if (caption is not null)
        {
            // 通道上配置的脚本信号（如 M1 Voltage）；空串只占一行，保持高度一致
            if (caption.Length > 0) chip.BorderBrush = selected ? AccentStroke : barBrush;
            stack.Children.Add(new TextBlock
            {
                Text = caption,
                FontSize = 10,
                Foreground = barBrush,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = volts is { } v ? $"{v:0.000} V" : Loc.T("Rsu.NotRead"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)FindResource("Ui.Font.Mono"),
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 2, 0, 4),
        });
        var track = new Grid { Height = 6 };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = LedOffLight });
        if (volts is { } value && max > min)
        {
            var span = max - min;
            var zero = Math.Clamp((0 - min) / span, 0, 1);
            var at = Math.Clamp((value - min) / span, 0, 1);
            var left = Math.Min(zero, at);
            var width = Math.Abs(at - zero);
            var bar = new Border { CornerRadius = new CornerRadius(3), Background = barBrush, HorizontalAlignment = HorizontalAlignment.Left };
            track.SizeChanged += (_, e) =>
            {
                bar.Margin = new Thickness(e.NewSize.Width * left, 0, 0, 0);
                bar.Width = Math.Max(2, e.NewSize.Width * width);
            };
            track.Children.Add(bar);
        }
        stack.Children.Add(track);
        chip.Child = stack;
        return chip;
    }

    private static StackPanel EditorRow() => new()
    {
        Orientation = Orientation.Horizontal,
        Margin = new Thickness(0, 10, 0, 0),
    };

    private TextBlock EditorLabel(string text) => new()
    {
        Text = text,
        Style = (Style)FindResource("FieldLabel"),
        Margin = new Thickness(0, 0, 6, 0),
    };

    private static ComboBox ChannelCombo(int channels, byte selected, Action<byte> onChanged)
    {
        var combo = new ComboBox { Width = 70, Height = 26, Margin = new Thickness(0, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center };
        for (var c = 1; c <= channels; c++) combo.Items.Add($"CH {c}");
        combo.SelectedIndex = Math.Clamp(selected - 1, 0, channels - 1);
        combo.SelectionChanged += (_, _) => onChanged((byte)(combo.SelectedIndex + 1));
        return combo;
    }

    private static TextBox EditorBox(string text, double width, Action<string> onChanged)
    {
        var box = new TextBox { Text = text, Width = width, Margin = new Thickness(0, 0, 14, 0), FontFamily = new FontFamily("Consolas") };
        box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }

    private Button EditorButton(string text, bool primary) => new()
    {
        Content = text,
        Style = (Style)FindResource(primary ? "PrimaryButton" : "ToolButton"),
        Height = 28,
        Padding = new Thickness(12, 0, 12, 0),
        Margin = new Thickness(0, 0, 6, 0),
    };

    private FrameworkElement Legend(params (Brush Fill, string Text)[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = Loc.T("Rsu.Legend"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 0, 8, 0) });
        foreach (var (fill, text) in items)
        {
            row.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = fill, Stroke = LedOffLightBorder, StrokeThickness = 0.8, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 0, 14, 0) });
        }
        return row;
    }

    private static DropShadowEffect Glow(Color? color = null) => new()
    {
        Color = color ?? Color.FromRgb(0x22, 0xC5, 0x5E),
        BlurRadius = 9,
        ShadowDepth = 0,
        Opacity = 0.85,
    };

    private static Brush KindBrush(RsuCardKind kind) => kind switch
    {
        RsuCardKind.Matrix => Frozen("#3B82F6"),
        RsuCardKind.Load => Frozen("#F59E0B"),
        RsuCardKind.DigitalIo => Frozen("#10B981"),
        RsuCardKind.PwmInput => Frozen("#8B5CF6"),
        RsuCardKind.PwmOutput => Frozen("#C026D3"),
        RsuCardKind.AnalogInput => Frozen("#06B6D4"),
        RsuCardKind.AnalogOutput => Frozen("#14B8A6"),
        _ => Frozen("#94A3B8"),
    };

    private static Brush StateBrush(RsuSlotState state) => state switch
    {
        RsuSlotState.Confirmed => Frozen("#22C55E"),
        RsuSlotState.Configured => Frozen("#94A3B8"),
        RsuSlotState.Detected => Frozen("#38BDF8"),
        RsuSlotState.Missing => Frozen("#EF4444"),
        RsuSlotState.Mismatch => Frozen("#F59E0B"),
        _ => Frozen("#4B5563"),
    };

    private static string StateText(RsuSlotState state) => Loc.T("Rsu.State." + state);

    private static string KindShort(RsuCardSpec? spec) => spec is null ? Loc.T("Rsu.KindShort.Unknown") : spec.Kind switch
    {
        RsuCardKind.Matrix => Loc.F("Rsu.KindShort.Matrix", spec.Channels, spec.Buses),
        RsuCardKind.Load => Loc.F("Rsu.KindShort.Load", spec.Channels, spec.RatedCurrentA ?? 0),
        _ => Loc.T("Rsu.KindShort." + spec.Kind),
    };

    private static string KindLong(RsuCardSpec spec) => spec.Kind switch
    {
        RsuCardKind.Matrix => Loc.F("Rsu.Kind.Matrix", spec.Channels, spec.Buses),
        RsuCardKind.Load => Loc.F("Rsu.Kind.Load", spec.Channels, spec.RatedCurrentA ?? 0),
        _ => Loc.T("Rsu.Kind." + spec.Kind),
    };

    private static string LoadModeText(LxiLoadMode mode) => mode switch
    {
        LxiLoadMode.LoadOff => Loc.T("Rsu.Load.Off"),
        LxiLoadMode.Load1OnPwrNc => "LOAD1 · PWR_NC",
        LxiLoadMode.Load1OnPwrNo => "LOAD1 · PWR_NO",
        LxiLoadMode.Load2OnPwrNc => "LOAD2 · PWR_NC",
        LxiLoadMode.Load2OnPwrNo => "LOAD2 · PWR_NO",
        _ => $"0x{(byte)mode:X2}",
    };

    private static string FormatHz(double hz) =>
        hz >= 1_000_000 ? $"{hz / 1_000_000:0.###} MHz"
        : hz >= 1_000 ? $"{hz / 1_000:0.###} kHz"
        : $"{hz:0.###} Hz";

    private static bool TryParse(string text, out double value) =>
        double.TryParse((text ?? "").Trim().Replace('，', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    private static SolidColorBrush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // ============================ 关闭 ============================

    /// <summary>本窗口在实机上接通、最后一次下发仍为接通的输出。</summary>
    private List<(LxiCardType Type, byte Pos, byte Ch)> ActiveTouched() =>
        _touched.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(t => t.Pos).ThenBy(t => t.Ch).ToList();

    private static async Task<List<string>> ReleaseTouchedAsync(LxiRsuClient rsu, IEnumerable<(LxiCardType Type, byte Pos, byte Ch)> outputs,
        Action<(LxiCardType Type, byte Pos, byte Ch)> released)
    {
        var errors = new List<string>();
        foreach (var (type, pos, ch) in outputs)
        {
            try
            {
                switch (RsuCardCatalog.Find(type)?.Kind)
                {
                    case RsuCardKind.Matrix: await rsu.SetMatrixChannelAsync(type, pos, ch, 0); break;
                    case RsuCardKind.Load: await rsu.SetLoadChannelAsync(type, pos, ch, LxiLoadMode.LoadOff); break;
                    case RsuCardKind.DigitalIo: await rsu.SetDioOutputPinAsync(pos, ch, false); break;
                    case RsuCardKind.PwmOutput:
                        var st = rsu.GetPwmOutputState(pos, ch);
                        await rsu.SetPwmOutputAsync(pos, ch, st?.FrequencyHz is > 0d ? st.Value.FrequencyHz : 1000, 0, enable: true);
                        break;
                    case RsuCardKind.AnalogOutput: await rsu.SetAoVoltageAsync(pos, ch, 0); break;
                }
                released((type, pos, ch));
            }
            catch (Exception ex)
            {
                errors.Add($"{RsuCardCatalog.ModelName(type)}@{pos} CH{ch}: {ex.Message}");
            }
        }
        return errors;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closeConfirmed || _closing)
        {
            base.OnClosing(e);
            return;
        }
        if (_releasingOnClose)
        {
            // 关窗释放还在进行，再点关闭不重复弹框、不重复释放
            e.Cancel = true;
            return;
        }
        if (_busy)
        {
            // 操作还在进行（帧可能已发出、记录还没更新），等它结束再关
            e.Cancel = true;
            SetStatus(Loc.T("Rsu.Close.Busy"));
            return;
        }
        var active = _isRunning() ? [] : ActiveTouched();
        if (active.Count == 0)
        {
            _closeConfirmed = true;
            base.OnClosing(e);
            return;
        }
        var lines = active.Select(t => $"  {RsuCardCatalog.ModelName(t.Type)} · {Loc.F("Rsu.Slot", t.Pos)} · CH{t.Ch}").ToList();
        var list = string.Join("\n", lines.Take(12)) + (lines.Count > 12 ? "\n  …" : "");
        if (!RsuHardware)
        {
            // RSU 已换成仿真客户端（切到模拟测试或台架配置关闭了 RSU）：本窗口无法再发实机帧，只提示
            var keep = MessageBox.Show(this, Loc.F("Rsu.Close.CannotRelease", lines.Count, list), Loc.T("Rsu.Close.Title"),
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (keep != MessageBoxResult.OK)
            {
                e.Cancel = true;
                return;
            }
            _closeConfirmed = true;
            base.OnClosing(e);
            return;
        }
        var answer = MessageBox.Show(this, Loc.F("Rsu.Close.Confirm", lines.Count, list), Loc.T("Rsu.Close.Title"),
            MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }
        if (answer == MessageBoxResult.No)
        {
            _closeConfirmed = true;
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        base.OnClosing(e);
        // 确认框打开期间主界面可能已经开始测试：此时不再向机箱发帧
        var rsu = _rsu;
        if (_isRunning() || rsu is not { Simulated: false })
        {
            MessageBox.Show(this, Loc.T("Rsu.Close.RunningNow"), Loc.T("Rsu.Close.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _releasingOnClose = true;
        _busy = true;
        IsEnabled = false;
        SetStatus(Loc.T("Rsu.Close.Releasing"));
        var errors = await ReleaseTouchedAsync(rsu, active, k => _touched.Remove(k));
        IsEnabled = true;
        _busy = false;
        _releasingOnClose = false;
        if (errors.Count > 0)
        {
            MessageBox.Show(this, Loc.F("Rsu.Close.ReleaseFailed", string.Join("\n", errors)), Loc.T("Rsu.Close.Title"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus(Loc.F("Rsu.Op.Failed", Loc.T("Rsu.Close.Releasing"), string.Join("; ", errors)));
            RebuildAll();
            return;
        }
        _closeConfirmed = true;
        Close();
    }
    private void OnClosedCleanup(object? sender, EventArgs e)
    {
        _closing = true;
        _timer.Stop();
        _cts.Cancel();
        Loc.LanguageChanged -= OnLanguageChanged;
        // 本窗口打开的 CAN / LIN 通道（含硬件周期发送）随窗口一起关闭
        CleanupCanLin();
    }

    // ============================ 手册截图 ============================

    /// <summary>手册截图：只在仿真机箱上接通几个矩阵交叉点、负载通道和 DO，选中主矩阵卡。</summary>
    internal async Task ExerciseDemoAsync()
    {
        var rsu = _rsu;
        if (rsu is not { Simulated: true }) return;
        var positions = rsu.GetCardPositionsSnapshot();
        if (positions.TryGetValue(RsuChassisLayout.PrimaryMatrixCardName, out var m32))
        {
            await rsu.SetMatrixChannelAsync(m32, 1, 1);
            await rsu.SetMatrixChannelAsync(m32, 3, 2);
            await rsu.SetMatrixChannelAsync(m32, 9, 1);
            await rsu.SetMatrixBusResistorAsync(m32, 0x01);
            _selected = m32;
        }
        if (positions.TryGetValue("L2402-1", out var l24))
        {
            await rsu.SetLoadChannelAsync(LxiCardType.L2402, l24, 1, LxiLoadMode.Load1OnPwrNo);
            await rsu.SetLoadChannelAsync(LxiCardType.L2402, l24, 13, LxiLoadMode.Load2OnPwrNo);
        }
        if (positions.TryGetValue("DIO45-1", out var dio))
        {
            await rsu.SetDioOutputPinAsync(dio, 1, true);
            await rsu.SetDioOutputPinAsync(dio, 4, true);
        }
        if (positions.TryGetValue("AO15-1", out var ao)) await rsu.SetAoVoltageAsync(ao, 2, 3.3);
        if (positions.TryGetValue("AI45-1", out var ai))
        {
            // 仿真：各通道给不同的电压并连读几轮，AI 信号视图里能看到读数曲线
            for (var round = 0; round < 24; round++)
                for (byte ch = 1; ch <= 45; ch++)
                {
                    rsu.SetSimulatedAiVoltage(ai, ch, Math.Round(1.2 + ch * 0.17 + 0.08 * Math.Sin(round / 3.0 + ch), 3));
                    RecordAi(ai, ch, await rsu.ReadAiVoltageAsync(ai, ch));
                }
        }
        // AO：接通 M1 VREF（CH1），VSENSE（CH8）输出 2.5 V；仿真里回环到同名 AI 通道（CH9），读一次作为回读
        if (positions.TryGetValue("AO15-1", out var ao2))
        {
            await rsu.SetAoVoltageAsync(ao2, 1, 5);
            await rsu.SetAoVoltageAsync(ao2, 8, 2.5);
            if (positions.TryGetValue("AI45-1", out var ai2)) RecordAi(ai2, 9, await rsu.ReadAiVoltageAsync(ai2, 9));
        }
        _scan = await rsu.ScanCardsAsync();

        // CAN / LIN 卡只在仿真时演示：打开 CAN1 和 LIN1，放几条示例报文
        if (VciSimulated && BuildVciCards() is { Count: > 0 } cards)
        {
            _vciScan = cards.Select(c => c.DeviceIndex).ToList();
            var dev = cards[0].DeviceIndex;
            var can = new FigKeyTestSuite.Core.Comm.Can.VirtualCanAdapter();
            can.Open(new FigKeyTestSuite.Core.Comm.Can.CanBusConfig { Channel = $"RSUVIEW:FKVCI:{dev}:0", Bitrate = 500_000, DataBitrate = 2_000_000, Fd = true });
            _canOpen[(dev, 0)] = can;
            var lin = new FigKeyTestSuite.Core.Comm.Fengke.FkVciLinAdapter { Simulated = true };
            lin.Open(dev, 0, 19200);
            _linOpen[(dev, 0)] = lin;
            Log(dev, false, 0, "TX", 0x100, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08], "FD BRS");
            Log(dev, false, 0, "RX", 0x18DAF110, [0x02, 0x50, 0x03, 0x00, 0x32, 0x01, 0xF4, 0x55], "FD BRS EXT");
            Log(dev, true, 0, "TX", 0x3C, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08], "MW ENH");
            _txCounts[(false, dev, 0)] = 1;
            _rxCounts[(false, dev, 0)] = 1;
            _txCounts[(true, dev, 0)] = 1;
        }
        RebuildAll();
    }

    /// <summary>手册截图：选中第一张 FKVCI CAN / LIN 卡。</summary>
    internal void SelectDemoVci()
    {
        if (_vciCards.FirstOrDefault() is { } card) SelectVci(card.DeviceIndex);
        OnBusTick(null, EventArgs.Empty);
    }

    /// <summary>手册截图：按 5U.ini 板卡名选中一张卡。</summary>
    internal void SelectDemoCard(string cardName, bool scrollToEnd = false)
    {
        if (_rsu?.GetCardPositionsSnapshot().TryGetValue(cardName, out var pos) == true) SelectSlot(pos);
        if (scrollToEnd)
        {
            DetailScroll.UpdateLayout();
            DetailScroll.ScrollToEnd();
        }
    }
}
