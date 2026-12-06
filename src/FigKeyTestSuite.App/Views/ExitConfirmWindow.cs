using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FigKeyTestSuite.App.Localization;

namespace FigKeyTestSuite.App.Views;

/// <summary>
/// 退出确认：第一步二次确认（默认按钮是“取消”，防止误按回车退出），第二步倒计时延时，倒计时结束才真正退出，期间可取消。
/// </summary>
public sealed class ExitConfirmWindow : Window
{
    public const int DefaultCountdownSeconds = 5;

    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 0, 0, 14) };
    private readonly ProgressBar _progress = new() { Height = 6, Margin = new Thickness(0, 0, 0, 16), Visibility = Visibility.Collapsed };
    private readonly Button _primary = new() { MinWidth = 100, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _cancel = new() { MinWidth = 100, Padding = new Thickness(14, 5, 14, 5), IsCancel = true };
    private DispatcherTimer? _timer;
    private int _remaining;

    private ExitConfirmWindow(Window owner)
    {
        Owner = owner;
        Title = Loc.T("Exit.Title");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_primary);
        buttons.Children.Add(_cancel);
        _cancel.Content = Loc.T("Common.Cancel");
        _cancel.Click += (_, _) => { DialogResult = false; };

        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        root.Children.Add(_message);
        root.Children.Add(_progress);
        root.Children.Add(buttons);
        Content = root;
        Closed += (_, _) => _timer?.Stop();
    }

    /// <summary>第一步：确定要退出吗？测试运行中时提示会中止测试并安全断电。</summary>
    public static bool Confirm(Window owner, bool testRunning)
    {
        var w = new ExitConfirmWindow(owner);
        w._message.Text = Loc.T(testRunning ? "Exit.ConfirmRunning" : "Exit.Confirm");
        if (testRunning) w._message.Foreground = new SolidColorBrush(Color.FromRgb(0xC2, 0x41, 0x0C));
        w._primary.Content = Loc.T("Exit.Exit");
        w._primary.Click += (_, _) => { w.DialogResult = true; };
        w._cancel.IsDefault = true;   // 回车 = 取消
        w.Loaded += (_, _) => w._cancel.Focus();
        return w.ShowDialog() == true;
    }

    /// <summary>第二步：倒计时 <paramref name="seconds"/> 秒后退出；可“立即退出”或“取消”。</summary>
    public static bool Countdown(Window owner, int seconds = DefaultCountdownSeconds)
    {
        var w = new ExitConfirmWindow(owner) { _remaining = Math.Max(1, seconds) };
        w._progress.Visibility = Visibility.Visible;
        w._progress.Maximum = w._remaining;
        w._progress.Value = w._remaining;
        w._primary.Content = Loc.T("Exit.Now");
        w._primary.Click += (_, _) => { w.DialogResult = true; };
        w._cancel.IsDefault = true;
        w.UpdateCountdownText();
        w._timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
        {
            w._remaining--;
            w._progress.Value = w._remaining;
            if (w._remaining <= 0)
            {
                w._timer!.Stop();
                w.DialogResult = true;
                return;
            }
            w.UpdateCountdownText();
        }, w.Dispatcher);
        w.Loaded += (_, _) => { w._cancel.Focus(); w._timer.Start(); };
        return w.ShowDialog() == true;
    }

    private void UpdateCountdownText() => _message.Text = Loc.F("Exit.Countdown", _remaining);
}
