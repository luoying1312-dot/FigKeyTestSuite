using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using FigKeyTestSuite.App.Agent;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.App.ViewModels;
using FigKeyTestSuite.Core.Mcp;

namespace FigKeyTestSuite.App.Views;

/// <summary>
/// AI 接口（MCP）设置：开关、端口、是否允许操作、访问令牌、连接命令、技能文件，以及最近的工具调用记录。
/// 修改需要管理员登录；未登录时只能查看状态和调用记录。
/// </summary>
public partial class UtsMcpWindow : Window
{
    public const string SkillName = "figkey-test-suite";
    private const int MaxRows = 200;

    private readonly MainViewModel _vm;
    private readonly AppMcpHost? _host;
    private readonly ObservableCollection<CallRow> _calls = new();
    private McpSettings _draft;
    private bool _loading;
    private bool _dirty;
    private bool _showToken;

    public sealed record CallRow(string Time, string Client, string Tool, string Access, string Result, string Duration, string Arguments, string Summary);

    /// <summary>软件自带的技能文件（安装目录 ai\skills\figkey-test-suite\SKILL.md）。</summary>
    public static string BundledSkillPath => Path.Combine(AppContext.BaseDirectory, "ai", "skills", SkillName, "SKILL.md");

    /// <summary>
    /// 技能要装到的用户级目录：通用的 ~/.agents/skills 一定装；本机装过的 AI 客户端（~/.claude、~/.codex）也各装一份。
    /// </summary>
    public static IReadOnlyList<string> SkillInstallPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { Path.Combine(home, ".agents") };
        foreach (var client in new[] { ".claude", ".codex" })
        {
            var dir = Path.Combine(home, client);
            if (Directory.Exists(dir)) roots.Add(dir);
        }
        return roots.Select(root => Path.Combine(root, "skills", SkillName, "SKILL.md")).ToList();
    }

    private string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, App.DisplayName + ".exe");

    public UtsMcpWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _host = vm.McpHost;
        _draft = _host?.Settings ?? McpSettings.Load();
        CallsGrid.ItemsSource = _calls;
        LoadDraft();
        foreach (var record in _host?.RecentCalls() ?? []) _calls.Add(ToRow(record));
        RefreshAdmin();
        RefreshStatus();
        if (_host is not null)
        {
            _host.StateChanged += OnHostStateChanged;
            _host.CallCompleted += OnCallCompleted;
        }
        _vm.AdminSession.Changed += OnAdminChanged;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            if (_host is not null)
            {
                _host.StateChanged -= OnHostStateChanged;
                _host.CallCompleted -= OnCallCompleted;
            }
            _vm.AdminSession.Changed -= OnAdminChanged;
        };
    }

    private bool IsAdmin => _vm.AdminSession.IsAuthenticated;

    private void LoadDraft()
    {
        _loading = true;
        try
        {
            EnabledCheck.IsChecked = _draft.Enabled;
            PortBox.Text = _draft.Port.ToString(CultureInfo.InvariantCulture);
            AllowControlCheck.IsChecked = _draft.AllowControl;
        }
        finally
        {
            _loading = false;
        }
        RefreshTexts();
    }

    private void RefreshTexts()
    {
        TokenBox.Text = _showToken ? _draft.Token : Mask(_draft.Token);
        ShowTokenButton.Content = Loc.T(_showToken ? "Mcp.HideToken" : "Mcp.ShowToken");
        EndpointText.Text = _draft.EndpointUrl;
        var header = _draft.AuthorizationHeader;
        CommandBox.Text = _showToken ? header : header.Replace(_draft.Token, Mask(_draft.Token));
        ConnectHint.Text = Loc.F("Mcp.ConnectHint", _draft.Port);
    }

    private static string Mask(string token) =>
        token.Length <= 8 ? new string('•', token.Length) : token[..4] + new string('•', 12) + token[^4..];

    private void RefreshAdmin()
    {
        var admin = IsAdmin;
        EnabledCheck.IsEnabled = admin;
        PortBox.IsEnabled = admin;
        AllowControlCheck.IsEnabled = admin;
        NewTokenButton.IsEnabled = admin;
        SaveButton.IsEnabled = admin;
        AdminHint.Visibility = admin ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshStatus()
    {
        var settings = _host?.Settings ?? _draft;
        string text;
        string brush;
        if (_host?.IsListening == true)
        {
            text = Loc.F("Mcp.Status.On", settings.EndpointUrl, Loc.T(settings.AllowControl ? "Mcp.Status.Control" : "Mcp.Status.ReadOnly"));
            brush = settings.AllowControl ? "WarnBrush" : "PassBrush";
        }
        else if (_host?.LastError is { } error)
        {
            text = Loc.F("Mcp.Status.Failed", error);
            brush = "FailBrush";
        }
        else
        {
            text = Loc.T("Mcp.Status.Off");
            brush = "MutedBrush";
        }
        StatusText.Text = text;
        StatusDot.Fill = TryFindResource(brush) as Brush ?? Brushes.Gray;
    }

    private void OnHostStateChanged() => Dispatcher.BeginInvoke(RefreshStatus);

    private void OnAdminChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(RefreshAdmin);

    private void OnCallCompleted(McpCallRecord record) => Dispatcher.BeginInvoke(() =>
    {
        _calls.Insert(0, ToRow(record));
        while (_calls.Count > MaxRows) _calls.RemoveAt(_calls.Count - 1);
    });

    private static CallRow ToRow(McpCallRecord r) => new(
        r.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        r.Client,
        r.Tool,
        Loc.T(r.Access == McpToolAccess.Control ? "Mcp.Access.Control" : "Mcp.Access.Read"),
        Loc.T(r.Ok ? "Mcp.Result.Ok" : "Mcp.Result.Fail"),
        r.DurationMs.ToString("0", CultureInfo.InvariantCulture) + " ms",
        r.Arguments == "{}" ? "" : r.Arguments,
        r.Summary.Replace('\n', ' '));

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        if (int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && McpSettings.IsValidPort(port))
            _draft.Port = port;
        RefreshTexts();
        FeedbackText.Text = Loc.T("Mcp.Status.Unsaved");
    }

    private void OnSettingChanged(object sender, RoutedEventArgs e) => MarkDirty();

    private void OnAllowControlChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var answer = MessageBox.Show(this, Loc.T("Mcp.ControlConfirm"), Loc.T("Mcp.Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            _loading = true;
            AllowControlCheck.IsChecked = false;
            _loading = false;
            return;
        }
        MarkDirty();
    }

    private void OnShowTokenClick(object sender, RoutedEventArgs e)
    {
        _showToken = !_showToken;
        RefreshTexts();
    }

    private void OnCopyTokenClick(object sender, RoutedEventArgs e) => Copy(_draft.Token);

    private void OnNewTokenClick(object sender, RoutedEventArgs e)
    {
        if (!IsAdmin) return;
        if (MessageBox.Show(this, Loc.T("Mcp.NewTokenConfirm"), Loc.T("Mcp.Title"), MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _draft.Token = McpSettings.NewToken();
        MarkDirty();
    }

    private void OnCopyJsonClick(object sender, RoutedEventArgs e) => Copy(_draft.ClientConfigJson(ExePath, SkillName));

    private void OnCopyTomlClick(object sender, RoutedEventArgs e) => Copy(_draft.ClientConfigToml(ExePath, SkillName));

    private void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            FeedbackText.Text = Loc.T(_dirty ? "Mcp.CopiedUnsaved" : "Mcp.Copied");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            FeedbackText.Text = ex.Message;
        }
    }

    private void OnInstallSkillClick(object sender, RoutedEventArgs e)
    {
        var source = BundledSkillPath;
        if (!File.Exists(source))
        {
            FeedbackText.Text = Loc.F("Mcp.SkillMissing", source);
            return;
        }
        try
        {
            var destinations = SkillInstallPaths();
            foreach (var destination in destinations)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: true);
            }
            FeedbackText.Text = Loc.F("Mcp.SkillInstalled", string.Join("  |  ", destinations.Select(Path.GetDirectoryName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FeedbackText.Text = ex.Message;
        }
    }

    private void OnOpenSkillDirClick(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(BundledSkillPath)!;
        try
        {
            if (!Directory.Exists(dir))
            {
                FeedbackText.Text = Loc.F("Mcp.SkillMissing", BundledSkillPath);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            FeedbackText.Text = ex.Message;
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!IsAdmin)
        {
            FeedbackText.Text = Loc.T("Mcp.AdminRequired");
            return;
        }
        if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || !McpSettings.IsValidPort(port))
        {
            FeedbackText.Text = Loc.T("Mcp.Err.Port");
            return;
        }
        var next = _draft.Clone();
        next.Enabled = EnabledCheck.IsChecked == true;
        next.Port = port;
        next.AllowControl = AllowControlCheck.IsChecked == true;
        SaveButton.IsEnabled = false;
        try
        {
            string? error;
            if (_host is not null) error = await _host.ApplyAsync(next, save: true);
            else
            {
                next.Save();
                error = null;
            }
            _draft = next;
            _dirty = false;
            FeedbackText.Text = error is null ? Loc.T("Mcp.Saved") : Loc.F("Mcp.Status.Failed", error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            FeedbackText.Text = ex.Message;
        }
        finally
        {
            SaveButton.IsEnabled = IsAdmin;
            RefreshTexts();
            RefreshStatus();
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_dirty || !IsAdmin) return;
        if (MessageBox.Show(this, Loc.T("Mcp.DiscardConfirm"), Loc.T("Mcp.Title"), MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
