using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Comm.Rsu;

namespace FigKeyTestSuite.App.Views;

/// <summary>矩阵卡配置表的一行：某个 Module 的一个脚本信号在一张矩阵卡上的点位。</summary>
public sealed class MatrixConfigRow : INotifyPropertyChanged
{
    private int _module = 1;
    private string _signal = "";
    private string _card = RsuChassisLayout.PrimaryMatrixCardName;
    private string _points = "";
    private string _check = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Module { get => _module; set => Set(ref _module, value); }

    public string Signal
    {
        get => _signal;
        set
        {
            if (Set(ref _signal, (value ?? "").Trim())) OnChanged(nameof(ScriptUsage));
        }
    }

    public string Card { get => _card; set => Set(ref _card, (value ?? "").Trim()); }

    /// <summary>点位，逗号分隔：<c>1C1,2C2</c>；单个点位也可写 <c>M32X4-2:3C9</c> 指定其他矩阵卡。</summary>
    public string Points { get => _points; set => Set(ref _points, (value ?? "").Trim()); }

    /// <summary>校验结果（空 = 没问题）。</summary>
    public string Check { get => _check; set => Set(ref _check, value ?? ""); }

    /// <summary>脚本里 Relay / ADO 步骤的写法。</summary>
    public string ScriptUsage => Signal.Length == 0 ? "" : $"{Signal}-T  /  {Signal}-F";

    public MatrixConfigRow Clone() => new() { Module = Module, Signal = Signal, Card = Card, Points = Points };

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }

    private void OnChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 矩阵卡配置：编辑 Configure.ini（脚本信号名 → 各 Module 的矩阵点位）。脚本里 Relay / ADO 步骤写 <c>信号名-T</c> / <c>信号名-F</c>，
/// 按当前 Module 取这里的点位接通 / 断开矩阵卡；一个信号可以对应多个点位、可以在不同矩阵卡上。
/// 保存时写入台架配置指定的 Configure.ini（没有则在 Bench.json 同目录新建并写入 rsu.matrixIniPath），先备份，立即生效。
/// </summary>
public partial class UtsRsuMatrixConfigWindow : Window
{
    private readonly RsuChassisContext _context;
    private readonly ObservableCollection<MatrixConfigRow> _rows = new();
    private readonly ICollectionView _view;
    private int _filterModule;
    private bool _dirty;

    public UtsRsuMatrixConfigWindow(RsuChassisContext context)
    {
        InitializeComponent();
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => _filterModule == 0 || o is MatrixConfigRow r && r.Module == _filterModule;
        _rows.CollectionChanged += (_, e) =>
        {
            _dirty = true;
            foreach (MatrixConfigRow r in e.NewItems ?? Array.Empty<MatrixConfigRow>()) r.PropertyChanged += OnRowChanged;
        };

        ModuleFilter.Items.Add(Loc.T("Rsu.Matrix.AllModules"));
        for (var m = 1; m <= RsuMatrixConfig.MaxSlot; m++)
        {
            ModuleFilter.Items.Add($"Module {m}");
            CopyTarget.Items.Add($"Module {m}");
        }
        ModuleFilter.SelectedIndex = 0;
        CopyTarget.SelectedIndex = 1;
        BuildColumns();
        RowsGrid.ItemsSource = _view;
        Load();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MatrixConfigRow.Check) or nameof(MatrixConfigRow.ScriptUsage)) return;
        _dirty = true;
    }

    /// <summary>矩阵卡下拉框：5U.ini 里配置的矩阵卡，加上主矩阵卡和表里已用到的卡。</summary>
    private List<string> MatrixCardNames()
    {
        var names = new List<string> { RsuChassisLayout.PrimaryMatrixCardName };
        if (_context.Rsu() is { } rsu)
            names.AddRange(rsu.GetCardPositionsSnapshot().Keys.Where(n =>
                RsuCardCatalog.TryParseCardName(n, out var t) && RsuCardCatalog.Find(t)?.Kind == RsuCardKind.Matrix));
        names.AddRange(_rows.Select(r => r.Card).Where(c => c.Length > 0));
        return names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void BuildColumns()
    {
        RowsGrid.Columns.Clear();
        RowsGrid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "Module",
            ItemsSource = Enumerable.Range(1, RsuMatrixConfig.MaxSlot).ToList(),
            SelectedItemBinding = new Binding(nameof(MatrixConfigRow.Module)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(80),
        });
        RowsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = Loc.T("Rsu.Mx.Col.Signal"),
            Binding = new Binding(nameof(MatrixConfigRow.Signal)) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
            Width = new DataGridLength(170),
        });
        RowsGrid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = Loc.T("Rsu.Mx.Col.Card"),
            ItemsSource = MatrixCardNames(),
            SelectedItemBinding = new Binding(nameof(MatrixConfigRow.Card)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(120),
        });
        RowsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = Loc.T("Rsu.Mx.Col.Points"),
            Binding = new Binding(nameof(MatrixConfigRow.Points)) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
            Width = new DataGridLength(150),
            FontFamily = (System.Windows.Media.FontFamily)FindResource("Ui.Font.Mono"),
        });
        RowsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = Loc.T("Rsu.Mx.Col.Script"),
            Binding = new Binding(nameof(MatrixConfigRow.ScriptUsage)),
            IsReadOnly = true,
            Width = new DataGridLength(230),
            FontFamily = (System.Windows.Media.FontFamily)FindResource("Ui.Font.Mono"),
        });
        RowsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = Loc.T("Rsu.Mx.Col.Check"),
            Binding = new Binding(nameof(MatrixConfigRow.Check)),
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
        });
    }

    // ============================ 加载 ============================

    private (string Path, bool Configured)? ResolvePath()
    {
        var bench = _context.Bench();
        if (bench is null || string.IsNullOrWhiteSpace(bench.FilePath)) return null;
        return RsuCardMap.ResolvePath(bench.Rsu.MatrixIniPath, bench.FilePath, RsuMatrixConfig.DefaultFileName);
    }

    private void Load()
    {
        IReadOnlyList<RsuMatrixPoint> points = [];
        var resolved = ResolvePath();
        string source;
        if (resolved is { Configured: true } r && File.Exists(r.Path))
        {
            try
            {
                points = RsuMatrixConfig.Parse(File.ReadLines(r.Path));
                source = Loc.F("Rsu.Mx.FromFile", r.Path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                points = _context.Rsu()?.GetMatrixMapSnapshot() ?? [];
                source = Loc.F("Rsu.Mx.FileError", r.Path, ex.Message);
            }
        }
        else
        {
            points = _context.Rsu()?.GetMatrixMapSnapshot() ?? [];
            source = resolved is { } target
                ? Loc.F(target.Configured ? "Rsu.Mx.FileMissing" : "Rsu.Mx.NotConfigured", target.Path)
                : Loc.T("Rsu.AddCfg.NoBench");
        }
        FileText.Text = source;

        _rows.Clear();
        foreach (var g in points
                     .GroupBy(p => (p.SlotIndex, Signal: p.SignalName, Card: p.CardName))
                     .OrderBy(g => g.Key.SlotIndex).ThenBy(g => g.Key.Signal, StringComparer.OrdinalIgnoreCase))
        {
            _rows.Add(new MatrixConfigRow
            {
                Module = g.Key.SlotIndex,
                Signal = g.Key.Signal,
                Card = g.Key.Card,
                Points = string.Join(",", g.Select(p => p.PointText)),
            });
        }
        BuildColumns();
        _dirty = false;
        SetStatus(Loc.F("Rsu.Mx.Loaded", _rows.Count));
    }

    // ============================ 校验 ============================

    /// <summary>把表格转成点位并逐行标出问题；有问题返回 null。</summary>
    private List<RsuMatrixPoint>? BuildPoints()
    {
        var points = new List<(MatrixConfigRow Row, RsuMatrixPoint Point)>();
        var bad = 0;
        var knownCards = _context.Rsu()?.GetCardPositionsSnapshot();
        var warnings = new List<string>();
        foreach (var row in _rows)
        {
            row.Check = "";
            var errors = new List<string>();
            if (row.Signal.Length == 0) errors.Add(Loc.T("Rsu.Mx.Err.NoSignal"));
            if (row.Module is < 1 or > RsuMatrixConfig.MaxSlot) errors.Add(Loc.T("Rsu.Mx.Err.Module"));
            var tokens = row.Points.Split([',', ' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) errors.Add(Loc.T("Rsu.Mx.Err.NoPoints"));
            foreach (var token in tokens)
            {
                if (!RsuMatrixConfig.TryParsePoint(token, row.Signal, row.Module, out var point))
                {
                    errors.Add(Loc.F("Rsu.Mx.Err.Format", token));
                    continue;
                }
                // 点位里没写卡名时用本行的矩阵卡；主矩阵卡不写卡名
                if (point.Card is null && !row.Card.Equals(RsuChassisLayout.PrimaryMatrixCardName, StringComparison.OrdinalIgnoreCase))
                    point = point with { Card = row.Card };
                if (!RsuCardCatalog.TryParseCardName(point.CardName, out var type) || RsuCardCatalog.Find(type) is not { Kind: RsuCardKind.Matrix } spec)
                {
                    errors.Add(Loc.F("Rsu.Mx.Err.Card", point.CardName));
                    continue;
                }
                if (point.Bus < 1 || point.Bus > spec.Buses || point.Channel < 1 || point.Channel > spec.Channels)
                {
                    errors.Add(Loc.F("Rsu.Mx.Err.Range", token, spec.Model, spec.Buses, spec.Channels));
                    continue;
                }
                if (knownCards is not null && !knownCards.ContainsKey(point.CardName))
                    warnings.Add(Loc.F("Rsu.Mx.Warn.CardMissing", point.CardName));
                points.Add((row, point));
            }
            if (errors.Count > 0)
            {
                row.Check = string.Join("；", errors);
                bad++;
            }
        }
        // 同一 Module 的同一信号（可能分在几行）：两个点位不能占同一张卡的同一通道
        foreach (var group in points.GroupBy(p => (p.Point.SlotIndex, Signal: p.Point.SignalName.ToUpperInvariant())))
        {
            foreach (var dup in group.GroupBy(p => (Card: p.Point.CardName.ToUpperInvariant(), p.Point.Channel)).Where(g => g.Count() > 1))
            {
                foreach (var (row, point) in dup)
                {
                    row.Check = string.Join("；", new[] { row.Check, Loc.F("Rsu.Mx.Err.Conflict", point.CardName, point.Channel) }.Where(s => s.Length > 0));
                }
                bad++;
            }
        }
        var distinctWarnings = warnings.Distinct().ToList();
        if (bad > 0)
        {
            SetStatus(Loc.F("Rsu.Mx.HasErrors", _rows.Count(r => r.Check.Length > 0)));
            return null;
        }
        SetStatus(Loc.F("Rsu.Mx.Valid", points.Select(p => (p.Point.SlotIndex, p.Point.SignalName.ToUpperInvariant())).Distinct().Count(), points.Count)
                  + (distinctWarnings.Count > 0 ? "  " + string.Join("；", distinctWarnings) : ""));
        return points.Select(p => p.Point).ToList();
    }

    private void SetStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";

    // ============================ 按钮 ============================

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        _filterModule = Math.Max(0, ModuleFilter.SelectedIndex);
        _view.Refresh();
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        var row = new MatrixConfigRow { Module = _filterModule > 0 ? _filterModule : 1 };
        _rows.Add(row);
        RowsGrid.SelectedItem = row;
        RowsGrid.ScrollIntoView(row);
        RowsGrid.CurrentCell = new DataGridCellInfo(row, RowsGrid.Columns[1]);
        RowsGrid.Focus();
        RowsGrid.BeginEdit();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in RowsGrid.SelectedItems.OfType<MatrixConfigRow>().ToList()) _rows.Remove(row);
    }

    /// <summary>把选中行（没选时为当前筛选的 Module 全部行）复制到目标 Module，通道号整体加偏移。</summary>
    private void OnCopyModuleClick(object sender, RoutedEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var source = RowsGrid.SelectedItems.OfType<MatrixConfigRow>().ToList();
        if (source.Count == 0 && _filterModule > 0) source = _rows.Where(r => r.Module == _filterModule).ToList();
        if (source.Count == 0)
        {
            SetStatus(Loc.T("Rsu.Mx.CopyNothing"));
            return;
        }
        var target = CopyTarget.SelectedIndex + 1;
        if (!int.TryParse(CopyOffset.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) || offset is < -63 or > 63)
        {
            SetStatus(Loc.T("Rsu.Mx.BadOffset"));
            return;
        }
        var added = 0;
        foreach (var row in source)
        {
            var copy = row.Clone();
            copy.Module = target;
            copy.Points = string.Join(",", row.Points.Split([',', ' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries).Select(token =>
                RsuMatrixConfig.TryParsePoint(token, row.Signal, row.Module, out var p)
                    ? (p.Card is null ? "" : p.Card + ":") + $"{p.Bus}C{p.Channel + offset}"
                    : token));
            // 目标 Module 已有同名信号、同一张卡的行时覆盖，避免重复
            var existing = _rows.FirstOrDefault(r => r.Module == target && r.Signal.Equals(copy.Signal, StringComparison.OrdinalIgnoreCase) &&
                                                     r.Card.Equals(copy.Card, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) existing.Points = copy.Points;
            else _rows.Add(copy);
            added++;
        }
        SetStatus(Loc.F("Rsu.Mx.Copied", added, target, offset));
        BuildPoints();
    }

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (_dirty && MessageBox.Show(this, Loc.T("Rsu.Mx.DiscardConfirm"), Loc.T("Rsu.Mx.Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        Load();
    }

    private void OnValidateClick(object sender, RoutedEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        BuildPoints();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_context.IsRunning())
        {
            SetStatus(Loc.T("Rsu.Gate.Running"));
            return;
        }
        var points = BuildPoints();
        if (points is null) return;
        var bench = _context.Bench();
        if (bench is null || string.IsNullOrWhiteSpace(bench.FilePath) || !File.Exists(bench.FilePath))
        {
            SetStatus(Loc.T("Rsu.AddCfg.NoBench"));
            return;
        }
        var (path, configured) = RsuCardMap.ResolvePath(bench.Rsu.MatrixIniPath, bench.FilePath, RsuMatrixConfig.DefaultFileName);
        var signals = points.Select(p => (p.SlotIndex, p.SignalName.ToUpperInvariant())).Distinct().Count();
        var body = Loc.F("Rsu.Mx.SaveConfirm", signals, points.Count, path)
                   + (configured ? "" : "\n\n" + Loc.F("Rsu.Mx.BenchNote", bench.FilePath, RsuMatrixConfig.DefaultFileName));
        if (MessageBox.Show(this, body, Loc.T("Rsu.Mx.Title"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
            return;
        try
        {
            var now = DateTime.Now;
            var backup = RsuMatrixConfig.Write(path, points, now);
            if (!configured)
            {
                RsuCardMap.SetBenchRsuPath(bench.FilePath, "matrixIniPath", RsuMatrixConfig.DefaultFileName, now);
                bench.Rsu.MatrixIniPath = RsuMatrixConfig.DefaultFileName;
            }
            // 立即生效：当前 RSU 客户端（实机或仿真）按新文件重新加载；之后连接 / 开始测试时也按这份文件加载
            _context.Rsu()?.LoadMatrixMapFromIni(path);
            _dirty = false;
            FileText.Text = Loc.F("Rsu.Mx.FromFile", path);
            SetStatus(Loc.F("Rsu.Mx.Saved", signals, path, backup ?? "-"));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Rsu.Op.Failed", Loc.T("Rsu.Mx.Save"), ex.Message));
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_dirty && MessageBox.Show(this, Loc.T("Rsu.Mx.DiscardConfirm"), Loc.T("Rsu.Mx.Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
        base.OnClosing(e);
    }

    /// <summary>手册截图：选中 Module 1 并做一次校验。</summary>
    internal void ExerciseDemo()
    {
        ModuleFilter.SelectedIndex = 1;
        BuildPoints();
        _dirty = false;
    }
}
