using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Comm.Instruments;

namespace FigKeyTestSuite.App.Views;

/// <summary>中盛 IO 模块设置：是否用于循环测试的测试/休眠切换、串口、站号、测试/休眠信号所在 DI（0 起）与电平含义。</summary>
public sealed record ZhongshengIoSettings(bool WorkSleepEnabled, string Port, int BaudRate, int SlaveId, int WorkInputAddress, bool WorkWhenHigh);

/// <summary>打开中盛继电器 IO 窗口所需的主界面状态。</summary>
public sealed class ZhongshengIoContext
{
    public Func<ZhongshengIoSettings> Settings { get; init; } = () => new(false, "COM30", 9600, 1, 0, true);
    public Func<bool> IsRunning { get; init; } = () => false;
    public Func<bool> IsAdmin { get; init; } = () => false;
    /// <summary>软件处于模拟测试模式：中盛 IO 只在软件里仿真，不打开串口。</summary>
    public Func<bool> IsSimulation { get; init; } = () => true;
    /// <summary>运行状态、模拟模式、登录用户变化的通知源。</summary>
    public INotifyPropertyChanged? StateSource { get; init; }
}

/// <summary>
/// 中盛 RS485 继电器 IO 模块（Modbus RTU）可视化：DI 输入灯、继电器输出开关、自动识别路数。
/// 串口只在点「读取」「识别路数」、切换继电器或勾选「自动刷新输入」时短暂打开，与循环测试的测试/休眠轮询共用同一把串口锁；
/// 测试运行中不读写。实机切换继电器需要管理员登录并解锁；注销、切换模拟模式或开始测试时自动上锁并中止正在进行的操作。
/// </summary>
public partial class UtsZhongshengIoWindow : Window
{
    private const int MaxChannels = 32;
    private const int PollIntervalMs = 1500;

    private static readonly Brush LedOn = Frozen("#22C55E");
    private static readonly Brush LedOnBorder = Frozen("#15803D");
    private static readonly Brush LedOff = Frozen("#E2E8F0");
    private static readonly Brush LedOffBorder = Frozen("#94A3B8");
    private static readonly Brush LedUnknown = Frozen("#FFFFFF");
    private static readonly Brush RelayOn = Frozen("#F59E0B");
    private static readonly Brush Accent = Frozen("#2563EB");

    private readonly ZhongshengIoContext _context;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource? _opCts;
    private bool _busy;
    private bool _unlocked;
    private bool _closing;
    private bool _closeConfirmed;
    private bool _releasingOnClose;
    private DateTime _lastPoll = DateTime.MinValue;

    private string _port = "COM30";
    private string _baud = "9600";
    private string _slave = "1";
    private int _diCount = 8;
    private int _doCount = 8;
    private bool[]? _di;
    private bool[]? _do;
    private bool? _online;
    private readonly bool[] _simDi = new bool[MaxChannels];
    private readonly bool[] _simDo = new bool[MaxChannels];

    /// <summary>本窗口在实机上吸合过的继电器：记下当时的串口和站号，关窗释放时发回同一个模块。</summary>
    private readonly HashSet<(string Port, int Baud, int Slave, int Index)> _touched = new();

    public UtsZhongshengIoWindow(ZhongshengIoContext context)
    {
        InitializeComponent();
        _context = context ?? throw new ArgumentNullException(nameof(context));
        var s = _context.Settings();
        _port = string.IsNullOrWhiteSpace(s.Port) ? "COM30" : s.Port.Trim();
        _baud = s.BaudRate.ToString(CultureInfo.InvariantCulture);
        _slave = s.SlaveId.ToString(CultureInfo.InvariantCulture);
        if (s.WorkInputAddress is >= 0 and < MaxChannels) _simDi[s.WorkInputAddress] = s.WorkWhenHigh;
        _timer.Tick += OnTick;
        Loc.LanguageChanged += OnLanguageChanged;
        if (_context.StateSource is { } source) source.PropertyChanged += OnStateChanged;
        Closed += OnClosedCleanup;
        SetStatus(Loc.T("Rsu.Footer.Ready"));
        Rebuild();
        _timer.Start();
    }

    private bool Hardware => !_context.IsSimulation();

    private ZhongshengIoSettings Settings => _context.Settings();

    // ============================ 门控 ============================

    private string? BlockReason(bool write)
    {
        if (_context.IsRunning()) return Loc.T("Rsu.Zs.Gate.Running");
        if (write && Hardware && (!_unlocked || !_context.IsAdmin())) return Loc.T("Rsu.Zs.Gate.Locked");
        return null;
    }

    private void Relock(string? note = null)
    {
        if (!_unlocked) return;
        _unlocked = false;
        UnlockCheck.IsChecked = false;
        if (note is not null) SetStatus(note);
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnStateChanged(sender, e));
            return;
        }
        if (_closing) return;
        switch (e.PropertyName)
        {
            case "IsRunning" or "IsShuttingDown" or null or "":
                if (_context.IsRunning())
                {
                    // 测试开始：中止正在进行的读写（多步操作在下一步前停下），并重新上锁
                    _opCts?.Cancel();
                    Relock(Loc.T("Rsu.Relocked"));
                }
                break;
            case "IsSimulationActive":
                // 切换模拟 / 实机：之前读到的状态不再代表当前模式，重新上锁
                _opCts?.Cancel();
                _di = null;
                _do = null;
                _online = null;
                Relock(Loc.T("Rsu.Zs.ModeChanged"));
                break;
            case "CurrentUserRole":
                if (!_context.IsAdmin()) Relock(Loc.T("Rsu.Zs.AdminLoggedOut"));
                break;
            default:
                return;
        }
        Rebuild();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        if (_unlocked && (_context.IsRunning() || !_context.IsAdmin() || !Hardware)) Relock(Loc.T("Rsu.Relocked"));
        UpdateGateUi();
        if (AutoPollCheck.IsChecked == true && !_busy && !_context.IsRunning() &&
            (DateTime.Now - _lastPoll).TotalMilliseconds >= PollIntervalMs)
        {
            _lastPoll = DateTime.Now;
            _ = ReadAsync(quiet: true);
        }
    }

    private void OnLanguageChanged(UiLanguage _) => Dispatcher.InvokeAsync(Rebuild);

    private void UpdateGateUi()
    {
        var running = _context.IsRunning();
        ModeText.Text = Hardware ? Loc.T("Rsu.Mode.Hw") : Loc.T("Rsu.Zs.Sim");
        ModeChip.Background = (Brush)FindResource(Hardware ? "Ui.Brush.RunSurface" : "Ui.Brush.WarnSurface");
        ModeChip.BorderBrush = (Brush)FindResource(Hardware ? "Ui.Brush.RunBorder" : "Ui.Brush.WarnBorder");
        ModeText.Foreground = (Brush)FindResource(Hardware ? "RunBrush" : "WarnBrush");
        ConnText.Text = Loc.F("Rsu.Zs.Sub", _port, _baud, _slave, _diCount, _doCount) + "  ·  " + StateText();

        UnlockCheck.IsEnabled = Hardware && !running && !_busy;
        UnlockCheck.IsChecked = _unlocked;
        UnlockCheck.ToolTip = !Hardware ? Loc.T("Rsu.Unlock.SimTip") : _context.IsAdmin() ? Loc.T("Rsu.Zs.Unlock.Tip") : Loc.T("Rsu.Unlock.AdminRequired");
        ProbeButton.IsEnabled = !running && !_busy;
        ReadButton.IsEnabled = !running && !_busy;
        AllOffButton.IsEnabled = BlockReason(write: true) is null && !_busy && _doCount > 0;

        string text, surface, border, fore;
        if (running) { text = Loc.T("Rsu.Zs.Gate.Running"); (surface, border, fore) = ("Ui.Brush.NeutralSurface", "BorderBrush", "MutedBrush"); }
        else if (!Hardware) { text = Loc.T("Rsu.Zs.Gate.Sim"); (surface, border, fore) = ("Ui.Brush.WarnSurface", "Ui.Brush.WarnBorder", "WarnBrush"); }
        else if (_unlocked) { text = Loc.T("Rsu.Gate.HwWritable"); (surface, border, fore) = ("Ui.Brush.FailSurface", "Ui.Brush.FailBorder", "FailBrush"); }
        else { text = Loc.T("Rsu.Zs.Gate.Locked"); (surface, border, fore) = ("Ui.Brush.RunSurface", "Ui.Brush.RunBorder", "RunBrush"); }
        GateText.Text = text;
        GateBanner.Background = (Brush)FindResource(surface);
        GateBanner.BorderBrush = (Brush)FindResource(border);
        GateText.Foreground = (Brush)FindResource(fore);
    }

    private void SetStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";

    private string StateText() =>
        !Hardware ? Loc.T("Rsu.Zs.Sim") : _online switch { true => Loc.T("Rsu.Zs.Online"), false => Loc.T("Rsu.Zs.Offline"), _ => Loc.T("Rsu.Zs.NotRead") };

    private async Task RunAsync(string what, bool write, Func<CancellationToken, Task<string?>> op, bool quiet = false)
    {
        if (_busy)
        {
            if (!quiet) SetStatus(Loc.F("Rsu.Op.Busy", what));
            return;
        }
        var reason = BlockReason(write);
        if (reason is not null)
        {
            if (!quiet) SetStatus(Loc.F("Rsu.Op.Blocked", what, reason));
            Rebuild();
            return;
        }
        _busy = true;
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _opCts = opCts;
        UpdateGateUi();
        try
        {
            var note = await op(opCts.Token);
            if (!quiet) SetStatus(note is null ? what : Loc.F("Rsu.Op.Done", what, note));
            else if (note is not null) SetStatus(note);
        }
        catch (OperationCanceledException) when (opCts.IsCancellationRequested)
        {
            if (!_windowCts.IsCancellationRequested) SetStatus(Loc.F("Rsu.Op.Failed", what, Loc.T("Rsu.Zs.Aborted")));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Rsu.Op.Failed", what, ex.Message));
        }
        finally
        {
            _opCts = null;
            _busy = false;
            if (!_closing)
            {
                if (!quiet || !BodyScroll.IsKeyboardFocusWithin) Rebuild();
                else UpdateGateUi();
            }
        }
    }

    // ============================ 模块读写 ============================

    private (string Port, int Baud, int Slave) ParseSettings()
    {
        if (string.IsNullOrWhiteSpace(_port)) throw new ArgumentException(Loc.F("Rsu.Zs.InvalidSettings", Loc.T("Rsu.Zs.Port")));
        if (!int.TryParse(_baud.Trim(), out var baud) || baud is < 1200 or > 115200)
            throw new ArgumentException(Loc.F("Rsu.Zs.InvalidSettings", Loc.T("Rsu.Zs.Baud")));
        if (!int.TryParse(_slave.Trim(), out var slave) || slave is < 1 or > 247)
            throw new ArgumentException(Loc.F("Rsu.Zs.InvalidSettings", Loc.T("Rsu.Zs.Slave")));
        return (_port.Trim(), baud, slave);
    }

    private ZhongshengIoModule CreateModule(string port, int baud, int slave, int timeoutMs, int attempts)
    {
        var s = Settings;
        return new ZhongshengIoModule(port, baud, slave, Math.Clamp(s.WorkInputAddress, 0, 0xFFFF), s.WorkWhenHigh, timeoutMs, attempts);
    }

    private ZhongshengIoModule CreateModule(int timeoutMs, int attempts)
    {
        var (port, baud, slave) = ParseSettings();
        return CreateModule(port, baud, slave, timeoutMs, attempts);
    }

    private void ThrowIfRunning(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_context.IsRunning()) throw new OperationCanceledException(Loc.T("Rsu.Zs.Aborted"));
    }

    private Task ReadAsync(bool quiet) =>
        RunAsync(Loc.T("Rsu.Zs.OpRead"), write: false, async ct =>
        {
            if (!Hardware) return Loc.F("Rsu.Zs.ReadResult", _simDi.Take(_diCount).Count(b => b), _simDo.Take(_doCount).Count(b => b));
            var module = CreateModule(300, 1);
            bool[] di, dos;
            try
            {
                di = await module.ReadInputsAsync(_diCount, ct: ct);
                ThrowIfRunning(ct);
                dos = _doCount > 0 ? await module.ReadCoilsAsync(_doCount, ct: ct) : [];
            }
            catch (IOException)
            {
                _online = false;
                throw;
            }
            _di = di;
            _do = dos;
            _online = true;
            var result = Loc.F("Rsu.Zs.ReadResult", di.Count(b => b), dos.Count(b => b));
            return quiet ? Loc.F("Rsu.Polled", result) : result;
        }, quiet);

    private Task ProbeAsync() =>
        RunAsync(Loc.T("Rsu.Zs.OpProbe"), write: false, async ct =>
        {
            if (!Hardware) return Loc.F("Rsu.Zs.ProbeResult", _diCount, _doCount);
            var module = CreateModule(300, 2);
            try
            {
                var (inputs, coils) = await module.ProbeChannelCountsAsync(ct);
                ThrowIfRunning(ct);
                _diCount = Math.Clamp(inputs, 1, MaxChannels);
                _doCount = Math.Clamp(coils, 0, MaxChannels);
                var di = await module.ReadInputsAsync(_diCount, ct: ct);
                ThrowIfRunning(ct);
                var dos = _doCount > 0 ? await module.ReadCoilsAsync(_doCount, ct: ct) : [];
                _di = di;
                _do = dos;
                _online = true;
            }
            catch (IOException)
            {
                _online = false;
                throw;
            }
            return Loc.F("Rsu.Zs.ProbeResult", _diCount, _doCount);
        });

    private Task SetRelayAsync(int index, bool on) =>
        RunAsync(Loc.F("Rsu.Zs.OpDo", index + 1, on ? Loc.T("Rsu.Zs.On") : Loc.T("Rsu.Zs.Off")), write: true, async ct =>
        {
            if (!Hardware)
            {
                _simDo[index] = on;
                return null;
            }
            var (port, baud, slave) = ParseSettings();
            var module = CreateModule(port, baud, slave, 500, 2);
            // 先记下来再写：即使应答丢失、继电器实际已动作，关窗时也会提示释放
            if (on) _touched.Add((port, baud, slave, index));
            await module.WriteCoilAsync((ushort)index, on, ct);
            if (!on) _touched.Remove((port, baud, slave, index));
            // 写完回读，界面显示模块的实际状态
            try
            {
                _do = await module.ReadCoilsAsync(_doCount, ct: ct);
                _online = true;
            }
            catch (IOException)
            {
                if (_do is { } cache && index < cache.Length) cache[index] = on;
            }
            return null;
        });

    private Task AllOffAsync() =>
        RunAsync(Loc.T("Rsu.Zs.OpAllOff"), write: true, async ct =>
        {
            if (_doCount == 0) return Loc.T("Rsu.Zs.NoDo");
            if (!Hardware)
            {
                Array.Clear(_simDo);
                return null;
            }
            var (port, baud, slave) = ParseSettings();
            var module = CreateModule(port, baud, slave, 500, 2);
            await module.WriteCoilsAsync(0, new bool[_doCount], ct);
            _do = new bool[_doCount];
            _touched.RemoveWhere(t => t.Port.Equals(port, StringComparison.OrdinalIgnoreCase) && t.Baud == baud && t.Slave == slave && t.Index < _doCount);
            return null;
        });

    private void OnProbeClick(object sender, RoutedEventArgs e) => _ = ProbeAsync();

    private void OnReadClick(object sender, RoutedEventArgs e) => _ = ReadAsync(quiet: false);

    private void OnAllOffClick(object sender, RoutedEventArgs e) => _ = AllOffAsync();

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        if (UnlockCheck.IsChecked != true)
        {
            _unlocked = false;
            SetStatus(Loc.T("Rsu.Unlock.Locked"));
            UpdateGateUi();
            return;
        }
        string? reason = !Hardware ? Loc.T("Rsu.Unlock.SimTip")
            : _context.IsRunning() ? Loc.T("Rsu.Zs.Gate.Running")
            : !_context.IsAdmin() ? Loc.T("Rsu.Unlock.AdminRequired")
            : null;
        if (reason is null &&
            MessageBox.Show(this, Loc.T("Rsu.Zs.Unlock.Confirm"), Loc.T("Rsu.Unlock.ConfirmTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            reason = Loc.T("Rsu.Unlock.Cancelled");
        _unlocked = reason is null;
        SetStatus(reason ?? Loc.T("Rsu.Gate.HwWritable"));
        Rebuild();
    }

    // ============================ 界面 ============================

    private List<bool?> DiStates() => Enumerable.Range(0, _diCount)
        .Select(i => Hardware ? (_di is { } d && i < d.Length ? d[i] : (bool?)null) : _simDi[i]).ToList();

    private List<bool?> DoStates() => Enumerable.Range(0, _doCount)
        .Select(i => Hardware ? (_do is { } d && i < d.Length ? d[i] : (bool?)null) : _simDo[i]).ToList();

    private void Rebuild()
    {
        if (_closing) return;
        var s = Settings;
        HintText.Text = Loc.T("Rsu.Zs.Hint");
        var root = new StackPanel();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        row.Children.Add(Label(Loc.T("Rsu.Zs.Port")));
        var port = new ComboBox { Width = 100, Height = 26, IsEditable = true, Margin = new Thickness(0, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center };
        string[] names;
        try { names = SerialPort.GetPortNames(); }
        catch { names = []; }
        foreach (var n in names.Append(_port).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase))
            port.Items.Add(n);
        port.Text = _port;
        port.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_, _) => _port = port.Text.Trim()));
        row.Children.Add(port);
        row.Children.Add(Label(Loc.T("Rsu.Zs.Baud")));
        row.Children.Add(Box(_baud, 70, t => _baud = t));
        row.Children.Add(Label(Loc.T("Rsu.Zs.Slave")));
        row.Children.Add(Box(_slave, 50, t => _slave = t));
        row.Children.Add(Label(Loc.T("Rsu.Zs.DiCount")));
        row.Children.Add(CountCombo(1, _diCount, n => { _diCount = n; _di = null; }));
        row.Children.Add(Label(Loc.T("Rsu.Zs.DoCount")));
        row.Children.Add(CountCombo(0, _doCount, n => { _doCount = n; _do = null; }));
        root.Children.Add(row);

        var di = DiStates();
        root.Children.Add(new TextBlock
        {
            Text = Loc.F("Rsu.Zs.WorkInfo", s.WorkInputAddress + 1, s.WorkWhenHigh ? Loc.T("Rsu.High") : Loc.T("Rsu.Low"),
                       s.WorkSleepEnabled ? Loc.T("Rsu.Zs.Enabled") : Loc.T("Rsu.Zs.Disabled")) +
                   (di.ElementAtOrDefault(s.WorkInputAddress) is bool level ? "  ·  " + Loc.F("Rsu.Zs.WorkNow", level == s.WorkWhenHigh ? "TEST" : "SLEEP") : ""),
            Foreground = Accent,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(Section(Loc.F("Rsu.Zs.DiSection", _diCount)));
        var diWrap = new WrapPanel();
        for (var i = 0; i < di.Count; i++) diWrap.Children.Add(DiTile(i, di[i], i == s.WorkInputAddress));
        root.Children.Add(diWrap);

        root.Children.Add(Section(Loc.F("Rsu.Zs.DoSection", _doCount)));
        if (_doCount == 0)
        {
            root.Children.Add(new TextBlock { Text = Loc.T("Rsu.Zs.NoDo"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary") });
        }
        else
        {
            var doWrap = new WrapPanel();
            var dos = DoStates();
            for (var i = 0; i < dos.Count; i++) doWrap.Children.Add(RelayTile(i, dos[i]));
            root.Children.Add(doWrap);
        }
        root.Children.Add(Legend());
        BodyScroll.Content = root;
        UpdateGateUi();
    }

    private TextBlock Label(string text) => new() { Text = text, Style = (Style)FindResource("FieldLabel"), Margin = new Thickness(0, 0, 6, 0) };

    private static TextBox Box(string text, double width, Action<string> onChanged)
    {
        var box = new TextBox { Text = text, Width = width, Margin = new Thickness(0, 0, 14, 0), FontFamily = new FontFamily("Consolas") };
        box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }

    private TextBlock Section(string text) => new() { Text = text, Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 10, 0, 6) };

    private ComboBox CountCombo(int min, int selected, Action<int> onChanged)
    {
        var combo = new ComboBox { Width = 60, Height = 26, Margin = new Thickness(0, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center };
        for (var n = min; n <= MaxChannels; n++) combo.Items.Add(n);
        combo.SelectedItem = Math.Clamp(selected, min, MaxChannels);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not int n) return;
            onChanged(n);
            Rebuild();
        };
        return combo;
    }

    private FrameworkElement DiTile(int i, bool? high, bool isWork)
    {
        var tile = new Border
        {
            Width = 112,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(isWork ? 2 : 1),
            BorderBrush = isWork ? Accent : (Brush)FindResource("BorderBrush"),
            Background = high == true ? (Brush)FindResource("Ui.Brush.PassSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(8, 5, 8, 6),
            Margin = new Thickness(0, 0, 6, 6),
            ToolTip = Loc.F("Rsu.Dio.DiTip", i + 1, high is null ? Loc.T("Rsu.NotRead") : high.Value ? Loc.T("Rsu.High") : Loc.T("Rsu.Low")),
        };
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Ellipse
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 6, 0),
            Fill = high == true ? LedOn : high == false ? LedOff : LedUnknown,
            Stroke = high == true ? LedOnBorder : LedOffBorder,
            StrokeDashArray = high is null ? new DoubleCollection { 2, 2 } : null,
            Effect = high == true ? Glow(Color.FromRgb(0x22, 0xC5, 0x5E)) : null,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock { Text = $"DI{i + 1}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = isWork ? Loc.T("Rsu.Zs.WorkTag") : high is null ? Loc.T("Rsu.NotRead") : high.Value ? Loc.T("Rsu.High") : Loc.T("Rsu.Low"),
            Foreground = isWork ? Accent : (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
        });
        tile.Child = stack;
        return tile;
    }

    private FrameworkElement RelayTile(int index, bool? on)
    {
        var tile = new Border
        {
            Width = 112,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = on == true ? (Brush)FindResource("Ui.Brush.WarnBorder") : (Brush)FindResource("BorderBrush"),
            Background = on == true ? (Brush)FindResource("Ui.Brush.WarnSurface") : (Brush)FindResource("Ui.Brush.SurfaceSubtle"),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.Hand,
            ToolTip = Loc.F("Rsu.Zs.DoTip", index + 1, on is null ? Loc.T("Rsu.NotRead") : on.Value ? Loc.T("Rsu.Zs.On") : Loc.T("Rsu.Zs.Off")),
        };
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Border
        {
            Width = 20,
            Height = 15,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1.5),
            BorderBrush = on == true ? Frozen("#92400E") : LedOffBorder,
            Background = on == true ? RelayOn : LedOff,
            Effect = on == true ? Glow(Color.FromRgb(0xF5, 0x9E, 0x0B)) : null,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock { Text = $"DO{index + 1}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = on is null ? Loc.T("Rsu.NotRead") : on.Value ? Loc.T("Rsu.Zs.On") : Loc.T("Rsu.Zs.Off"),
            Foreground = on == true ? (Brush)FindResource("WarnBrush") : (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
        });
        tile.Child = stack;
        tile.MouseLeftButtonUp += (_, _) => _ = SetRelayAsync(index, on != true);
        return tile;
    }

    private FrameworkElement Legend()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = Loc.T("Rsu.Legend"), Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 0, 8, 0) });
        foreach (var (fill, text) in new[] { (LedOn, Loc.T("Rsu.High")), (RelayOn, Loc.T("Rsu.Zs.On")), (LedOff, Loc.T("Rsu.Zs.Off")), (LedUnknown, Loc.T("Rsu.NotRead")) })
        {
            row.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = fill, Stroke = LedOffBorder, StrokeThickness = 0.8, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, Foreground = (Brush)FindResource("Ui.Brush.TextTertiary"), Margin = new Thickness(0, 0, 14, 0) });
        }
        return row;
    }

    private static DropShadowEffect Glow(Color color) => new() { Color = color, BlurRadius = 9, ShadowDepth = 0, Opacity = 0.85 };

    private static SolidColorBrush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // ============================ 关闭 ============================

    /// <summary>本窗口在实机上吸合过、可能仍吸合的继电器。当前串口 / 站号的回读为断开的不算；读不到或换了模块的按「可能吸合」算。</summary>
    private List<(string Port, int Baud, int Slave, int Index)> ActiveTouched()
    {
        (string Port, int Baud, int Slave)? current = null;
        try { current = ParseSettings(); }
        catch (ArgumentException) { }
        return _touched.Where(t =>
        {
            var same = current is { } c && c.Port.Equals(t.Port, StringComparison.OrdinalIgnoreCase) && c.Baud == t.Baud && c.Slave == t.Slave;
            return !(same && _do is { } d && t.Index < d.Length && !d[t.Index]);
        }).OrderBy(t => t.Port).ThenBy(t => t.Slave).ThenBy(t => t.Index).ToList();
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
            e.Cancel = true;
            return;
        }
        if (_busy)
        {
            // 操作还在进行（帧可能已发出），等它结束、记录更新后再关
            e.Cancel = true;
            SetStatus(Loc.T("Rsu.Close.Busy"));
            return;
        }
        var active = _context.IsRunning() ? [] : ActiveTouched();
        if (active.Count == 0)
        {
            _closeConfirmed = true;
            base.OnClosing(e);
            return;
        }
        var lines = active.Select(t => $"  {t.Port} #{t.Slave} · DO{t.Index + 1}").ToList();
        var list = string.Join("\n", lines.Take(12)) + (lines.Count > 12 ? "\n  …" : "");
        var answer = MessageBox.Show(this, Loc.F("Rsu.Close.Confirm", lines.Count, list), Loc.T("Rsu.Zs.Title"),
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
        // 确认框打开期间可能已经开始测试：此时不再写串口
        if (_context.IsRunning())
        {
            MessageBox.Show(this, Loc.T("Rsu.Close.RunningNow"), Loc.T("Rsu.Zs.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _releasingOnClose = true;
        IsEnabled = false;
        SetStatus(Loc.T("Rsu.Close.Releasing"));
        var errors = new List<string>();
        foreach (var t in active)
        {
            try
            {
                await CreateModule(t.Port, t.Baud, t.Slave, 500, 2).WriteCoilAsync((ushort)t.Index, false);
                _touched.Remove(t);
            }
            catch (Exception ex)
            {
                errors.Add($"{t.Port} #{t.Slave} DO{t.Index + 1}: {ex.Message}");
            }
        }
        IsEnabled = true;
        _releasingOnClose = false;
        if (errors.Count > 0)
        {
            MessageBox.Show(this, Loc.F("Rsu.Close.ReleaseFailed", string.Join("\n", errors)), Loc.T("Rsu.Zs.Title"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus(Loc.F("Rsu.Op.Failed", Loc.T("Rsu.Close.Releasing"), string.Join("; ", errors)));
            Rebuild();
            return;
        }
        _closeConfirmed = true;
        Close();
    }

    private void OnClosedCleanup(object? sender, EventArgs e)
    {
        _closing = true;
        _timer.Stop();
        _windowCts.Cancel();
        Loc.LanguageChanged -= OnLanguageChanged;
        if (_context.StateSource is { } source) source.PropertyChanged -= OnStateChanged;
    }

    /// <summary>手册截图：仿真模块上吸合两路继电器。</summary>
    internal void ExerciseDemo()
    {
        if (Hardware) return;
        _simDo[0] = true;
        _simDo[3] = true;
        _simDi[2] = true;
        Rebuild();
    }
}
