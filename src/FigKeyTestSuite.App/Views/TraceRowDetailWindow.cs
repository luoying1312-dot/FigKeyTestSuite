using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.App.ViewModels;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.App.Views;

/// <summary>Module 明细表双击某一行时弹出的详情窗口：本行字段 + 所属测试项的全部测量值与原始报文。</summary>
public sealed class TraceRowDetailWindow : Window
{
    private readonly StringBuilder _copyText = new();

    public TraceRowDetailWindow(MeasurementTraceRow row, string moduleName)
    {
        Title = $"{Loc.T("Detail.Title")} — {moduleName} · {row.StepNo}";
        Width = 960;
        Height = 720;
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 12.5;

        var root = new DockPanel { Margin = new Thickness(16) };

        // 底部按钮
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var copy = new Button { Content = Loc.T("Detail.Copy"), MinWidth = 96, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) => { try { Clipboard.SetText(_copyText.ToString()); } catch { } };
        var close = new Button { Content = Loc.T("Detail.Close"), MinWidth = 96, Padding = new Thickness(12, 4, 12, 4), IsCancel = true, IsDefault = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var stack = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        // 标题 + 结果徽标
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 2, 10, 2),
            Background = LevelBrush(row.ResultLevel),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = row.Result, Foreground = Brushes.White, FontWeight = FontWeights.Bold },
        };
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);
        header.Children.Add(new TextBlock
        {
            Text = row.ParentRow?.Name is { Length: > 0 } name ? name : row.StepNo,
            FontSize = 18, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(header);

        AddSection(stack, Loc.T("Detail.Section.Row"), new (string, string)[]
        {
            (Loc.T("Detail.Module"), moduleName),
            (Loc.T("Detail.RowNo"), row.RowIndex.ToString()),
            (Loc.T("Detail.Time"), row.Time),
            (Loc.T("Detail.Round"), row.SeqNo.ToString()),
            (Loc.T("Detail.Function"), row.Function),
            (Loc.T("Detail.StepNo"), row.StepNo),
            (Loc.T("Detail.Command"), row.Command),
            (Loc.T("Detail.Response"), row.Response),
            (Loc.T("Detail.Data"), row.Data),
            (Loc.T("Detail.LimitMin"), row.LimitMin),
            (Loc.T("Detail.LimitMax"), row.LimitMax),
            (Loc.T("Detail.Unit"), row.Unit),
            (Loc.T("Detail.Result"), row.Result),
            (Loc.T("Detail.Volt"), row.VoltText),
            (Loc.T("Detail.Temp"), row.TempText),
            (Loc.T("Detail.Humidity"), row.HumidityText),
        });

        if (row.ParentRow?.Result is { } result)
        {
            AddSection(stack, Loc.T("Detail.Section.Item"), new (string, string)[]
            {
                (Loc.T("Detail.ItemName"), result.Name),
                (Loc.T("Detail.ItemId"), result.ItemId),
                (Loc.T("Detail.Group"), string.IsNullOrWhiteSpace(result.Group) ? result.Category.ToString() : result.Group),
                (Loc.T("Detail.Status"), FigKeyTestSuite.Core.Engine.TestEngine.StatusText(result.Status)),
                (Loc.T("Detail.Message"), result.Message),
                (Loc.T("Detail.StartTime"), result.StartTime.ToString("yyyy/MM/dd HH:mm:ss.fff")),
                (Loc.T("Detail.Duration"), $"{result.DurationMs:0} ms"),
            });

            if (result.Measurements.Count > 0)
            {
                AddTitle(stack, $"{Loc.T("Detail.Section.Measurements")} ({result.Measurements.Count})");
                var grid = MakeGrid();
                grid.Columns.Add(Col(Loc.T("Detail.Col.Name"), nameof(Measurement.Name), 2));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Value"), nameof(Measurement.ValueText), 2));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Expected"), nameof(Measurement.ExpectedText), 2));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Judge"), nameof(Measurement.PassText), 0.7));
                grid.ItemsSource = result.Measurements;
                stack.Children.Add(grid);
                _copyText.AppendLine($"[{Loc.T("Detail.Section.Measurements")}]");
                foreach (var m in result.Measurements)
                    _copyText.AppendLine($"{m.Name}\t{m.ValueText}\t{m.ExpectedText}\t{m.PassText}");
                _copyText.AppendLine();
            }

            if (result.Raw.Count > 0)
            {
                AddTitle(stack, $"{Loc.T("Detail.Section.Raw")} ({result.Raw.Count})");
                var grid = MakeGrid();
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = Loc.T("Detail.Col.Time"),
                    Binding = new System.Windows.Data.Binding(nameof(RawExchange.Time)) { StringFormat = "HH:mm:ss.fff" },
                    Width = new DataGridLength(0.9, DataGridLengthUnitType.Star),
                });
                grid.Columns.Add(Col(Loc.T("Detail.Col.Channel"), nameof(RawExchange.Channel), 0.6));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Request"), nameof(RawExchange.Request), 2.5));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Response"), nameof(RawExchange.Response), 2.5));
                grid.Columns.Add(Col(Loc.T("Detail.Col.Elapsed"), nameof(RawExchange.ElapsedMs), 0.6));
                grid.ItemsSource = result.Raw;
                stack.Children.Add(grid);
                _copyText.AppendLine($"[{Loc.T("Detail.Section.Raw")}]");
                foreach (var r in result.Raw)
                    _copyText.AppendLine($"{r.Time:HH:mm:ss.fff}\t{r.Channel}\t{r.Request}\t{r.Response}\t{r.ElapsedMs:0.#}ms");
            }
        }

        Content = root;
    }

    private void AddSection(Panel parent, string title, IEnumerable<(string Label, string Value)> fields)
    {
        AddTitle(parent, title);
        _copyText.AppendLine($"[{title}]");
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var r = 0;
        foreach (var (label, value) in fields)
        {
            var text = string.IsNullOrEmpty(value) ? "—" : value;
            _copyText.AppendLine($"{label}: {text}");
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var lbl = new TextBlock { Text = label, Foreground = Brushes.DimGray, Margin = new Thickness(0, 3, 8, 3), VerticalAlignment = VerticalAlignment.Top };
            // 只读文本框：长报文可换行、可选中复制
            var val = new TextBox
            {
                Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(0),
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            };
            Grid.SetRow(lbl, r);
            Grid.SetRow(val, r);
            Grid.SetColumn(val, 1);
            grid.Children.Add(lbl);
            grid.Children.Add(val);
            r++;
        }
        _copyText.AppendLine();
        parent.Children.Add(grid);
    }

    private static void AddTitle(Panel parent, string title) =>
        parent.Children.Add(new TextBlock
        {
            Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13.5,
            Margin = new Thickness(0, 10, 0, 4),
            Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)),
        });

    private static DataGrid MakeGrid() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column,
        CanUserAddRows = false, MaxHeight = 280, Margin = new Thickness(0, 0, 0, 6),
        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 11.5,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)),
        BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD1, 0xD1, 0xD6)),
    };

    private static DataGridTextColumn Col(string header, string path, double star)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        return new DataGridTextColumn
        {
            Header = header,
            Binding = new System.Windows.Data.Binding(path) { Mode = System.Windows.Data.BindingMode.OneWay },
            Width = new DataGridLength(star, DataGridLengthUnitType.Star),
            ElementStyle = style,
        };
    }

    private static Brush LevelBrush(string level) => level switch
    {
        "PASS" => new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)),
        "FAIL" => new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)),
        "WARN" => new SolidColorBrush(Color.FromRgb(0xFF, 0x95, 0x00)),
        _ => new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)),
    };
}
