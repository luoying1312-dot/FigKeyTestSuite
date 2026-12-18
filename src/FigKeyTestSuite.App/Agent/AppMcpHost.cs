using System.Net.Sockets;
using System.Windows.Threading;
using FigKeyTestSuite.App.ViewModels;
using FigKeyTestSuite.Core.Mcp;

namespace FigKeyTestSuite.App.Agent;

/// <summary>
/// 按 mcp_settings.json 启停内置 MCP 服务。令牌和“允许操作”改了立即生效；开关或端口改了才重启监听。
/// </summary>
internal sealed class AppMcpHost : IAsyncDisposable
{
    private readonly MainViewModel _vm;
    private readonly Dispatcher _ui;
    private readonly string _settingsPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile McpSettings _settings;
    private McpServer? _server;

    public AppMcpHost(MainViewModel vm, Dispatcher ui, string? settingsPath = null)
    {
        _vm = vm;
        _ui = ui;
        _settingsPath = settingsPath ?? McpSettings.DefaultPath;
        _settings = McpSettings.Load(_settingsPath);
    }

    /// <summary>状态变化（启动、停止、设置改变）。可能在后台线程触发。</summary>
    public event Action? StateChanged;

    /// <summary>每次工具调用结束后触发（后台线程）。</summary>
    public event Action<McpCallRecord>? CallCompleted;

    public McpSettings Settings => _settings.Clone();
    public string SettingsPath => _settingsPath;
    public bool IsListening => _server?.IsListening == true;
    public int? ListeningPort => _server?.IsListening == true ? _server.Port : null;
    public string? LastError { get; private set; }
    public IReadOnlyList<McpCallRecord> RecentCalls() => _server?.RecentCalls() ?? [];

    public Task StartAsync() => ApplyAsync(_settings, save: false);

    /// <summary>应用新设置（可选先保存）。返回启动失败的原因，成功时为 null。</summary>
    public async Task<string?> ApplyAsync(McpSettings next, bool save)
    {
        await _gate.WaitAsync();
        try
        {
            if (save) next.Save(_settingsPath);
            var previous = _settings;
            _settings = next.Clone();
            if (!next.Enabled || !next.AllowControl || previous.Token != next.Token)
                _server?.CancelQueuedControls();
            LastError = null;
            if (_server is not null && (!_settings.Enabled || _server.Port != _settings.Port))
            {
                await _server.DisposeAsync();
                _server = null;
                _vm.AgentLog("INFO", "[MCP] AI interface stopped.");
            }
            if (_settings.Enabled && _server is null)
            {
                var server = new McpServer(
                    new McpServerInfo(AppMcpTools.ServerName, App.DisplayName, MainViewModel.SoftwareVersionBadge, AppMcpTools.Instructions),
                    () => _settings.Token,
                    () => _settings.Enabled && _settings.AllowControl)
                {
                    Log = (level, message) => _vm.AgentLog(level, message),
                };
                AppMcpTools.Register(server, _vm, _ui, () => _settings.Enabled && _settings.AllowControl);
                server.CallCompleted += record => CallCompleted?.Invoke(record);
                try
                {
                    server.Start(_settings.Port);
                    _server = server;
                    _vm.AgentLog(_settings.AllowControl ? "WARN" : "INFO",
                        $"[MCP] AI interface listening on {_settings.EndpointUrl} (local only, token required). AI control of the software: {(_settings.AllowControl ? "ALLOWED" : "read-only")}.");
                }
                catch (SocketException e)
                {
                    await server.DisposeAsync();
                    LastError = $"端口 {_settings.Port} 无法监听（可能被其他程序占用）：{e.Message}";
                    _vm.AgentLog("ERROR", $"[MCP] AI interface could not listen on port {_settings.Port}: {e.Message}");
                }
            }
            else if (_server is not null && previous.AllowControl != _settings.AllowControl)
            {
                _vm.AgentLog("WARN", $"[MCP] AI control of the software is now {(_settings.AllowControl ? "ALLOWED" : "off (read-only)")}.");
            }
            if (_server is not null && previous.Token != _settings.Token)
                _vm.AgentLog("INFO", "[MCP] AI interface access token changed; clients must use the new token.");
        }
        finally
        {
            _gate.Release();
        }
        StateChanged?.Invoke();
        return LastError;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_server is not null) await _server.DisposeAsync();
            _server = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
