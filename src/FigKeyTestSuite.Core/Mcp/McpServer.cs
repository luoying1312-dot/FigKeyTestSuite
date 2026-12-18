using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FigKeyTestSuite.Core.Mcp;

/// <summary>initialize 返回给客户端的服务信息。Instructions 是给 AI 的使用说明。</summary>
public sealed record McpServerInfo(string Name, string Title, string Version, string Instructions);

/// <summary>一次工具调用的记录（AI 接口窗口的“最近调用”列表和软件日志用）。</summary>
public sealed record McpCallRecord(
    DateTime Time,
    string Client,
    string Tool,
    McpToolAccess Access,
    string Arguments,
    bool Ok,
    string Summary,
    double DurationMs);

/// <summary>JSON-RPC 协议层错误（方法不存在、参数不对）。</summary>
public sealed class McpProtocolException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>一次 HTTP 请求的会话信息。</summary>
public sealed class McpRequestContext
{
    /// <summary>请求头 Mcp-Session-Id。</summary>
    public string? SessionId { get; init; }
    /// <summary>User-Agent，没有会话名称时用来标识客户端。</summary>
    public string? UserAgent { get; init; }
    /// <summary>initialize 新建的会话；HTTP 层把它写进响应头 Mcp-Session-Id。</summary>
    public string? NewSessionId { get; set; }
}

/// <summary>
/// 内置的 MCP 服务端（Streamable HTTP 传输，只做请求 / 响应，不开服务端推送流）。
/// <list type="bullet">
/// <item>只监听本机回环地址 127.0.0.1 和 ::1；远程台架通过 SSH 端口转发访问。</item>
/// <item>除 GET /health 外每个请求都要带 Authorization: Bearer 令牌；校验 Host / Origin，防止网页借浏览器访问。</item>
/// <item>控制操作串行执行，停止请求独立处理。排队期间撤销授权或收到停止请求会使旧请求失效。</item>
/// </list>
/// </summary>
public sealed class McpServer : IAsyncDisposable
{
    public const string Endpoint = "/mcp";
    public const string HealthPath = "/health";
    public const string LatestProtocolVersion = "2025-11-25";
    public static readonly IReadOnlyList<string> SupportedProtocolVersions = [LatestProtocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"];

    private const int MaxHeaderLine = 16 * 1024;
    private const int MaxHeaderLines = 100;
    private const int MaxBodyBytes = 8 * 1024 * 1024;
    private const int MaxConnections = 16;
    private const int MaxRecentCalls = 200;
    private const int MaxSessions = 64;

    private readonly McpServerInfo _info;
    private readonly Func<string> _token;
    private readonly Func<bool> _allowControl;
    private readonly List<McpTool> _tools = new();
    private readonly Dictionary<string, McpTool> _toolsByName = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private long _controlEpoch;
    private readonly AsyncLocal<long?> _requestEpoch = new();

    // 调用已离开服务器队列后，还可能在界面线程队列中等待。
    public Func<bool> CaptureControlCheck()
    {
        var epoch = _requestEpoch.Value;
        return () => _allowControl() && (epoch is null || epoch == Interlocked.Read(ref _controlEpoch));
    }
    public void CancelQueuedControls() => Interlocked.Increment(ref _controlEpoch);
    private readonly SemaphoreSlim _connections = new(MaxConnections, MaxConnections);
    private readonly object _sync = new();
    private readonly LinkedList<McpCallRecord> _recentCalls = new();
    private readonly Dictionary<string, string> _sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOrder = new();
    private readonly List<TcpListener> _listeners = new();
    private readonly List<Task> _acceptLoops = new();
    private CancellationTokenSource? _cts;

    public McpServer(McpServerInfo info, Func<string> token, Func<bool> allowControl)
    {
        _info = info;
        _token = token;
        _allowControl = allowControl;
    }

    /// <summary>每次工具调用结束后触发（在线程池线程上）。</summary>
    public event Action<McpCallRecord>? CallCompleted;

    /// <summary>写软件日志：级别（INFO / WARN / ERROR）和内容。</summary>
    public Action<string, string>? Log { get; set; }

    /// <summary>实际监听的端口（Start 传 0 时由系统分配）。</summary>
    public int Port { get; private set; }

    public bool IsListening => _cts is { IsCancellationRequested: false } && _listeners.Count > 0;

    public IReadOnlyList<McpTool> Tools
    {
        get { lock (_sync) return _tools.ToList(); }
    }

    public void Register(McpTool tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Name)) throw new ArgumentException("Tool name is required.", nameof(tool));
        lock (_sync)
        {
            if (!_toolsByName.TryAdd(tool.Name, tool)) throw new InvalidOperationException($"Tool {tool.Name} is already registered.");
            _tools.Add(tool);
        }
    }

    public IReadOnlyList<McpCallRecord> RecentCalls()
    {
        lock (_sync) return _recentCalls.ToList();
    }

    /// <summary>开始监听 127.0.0.1（必须成功）和 ::1（本机没有 IPv6 时跳过）。端口被占用时抛出 SocketException。</summary>
    public void Start(int port)
    {
        if (_cts is not null) throw new InvalidOperationException("The MCP server is already started.");
        var v4 = new TcpListener(IPAddress.Loopback, port);
        v4.Start();
        Port = ((IPEndPoint)v4.LocalEndpoint).Port;
        _listeners.Add(v4);
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var v6 = new TcpListener(IPAddress.IPv6Loopback, Port);
                v6.Start();
                _listeners.Add(v6);
            }
            catch (SocketException)
            {
                // ::1 不可用（禁用了 IPv6 或端口被别的程序占了 IPv6）：只用 127.0.0.1
            }
        }
        _cts = new CancellationTokenSource();
        foreach (var listener in _listeners)
            _acceptLoops.Add(Task.Run(() => AcceptLoopAsync(listener, _cts.Token)));
    }

    public async ValueTask DisposeAsync()
    {
        var cts = _cts;
        if (cts is null) return;
        cts.Cancel();
        foreach (var listener in _listeners)
        {
            try { listener.Stop(); }
            catch (SocketException) { }
        }
        try { await Task.WhenAll(_acceptLoops).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        _listeners.Clear();
        _acceptLoops.Clear();
        cts.Dispose();
        _cts = null;
    }

    // ============================ JSON-RPC ============================

    /// <summary>处理一条 JSON-RPC 消息。请求返回响应对象；通知和客户端发来的响应返回 null。</summary>
    public async Task<JsonObject?> HandleMessageAsync(JsonNode? message, McpRequestContext context, CancellationToken ct)
    {
        if (message is not JsonObject obj)
            return ErrorResponse(null, -32600, "Invalid Request: a JSON-RPC message must be an object.");
        var hasId = obj.TryGetPropertyValue("id", out var idNode);
        var method = obj["method"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;
        if (method is null)
        {
            // 客户端发来的响应（回复服务端请求）没有 method，忽略
            var isResponse = hasId && (obj.ContainsKey("result") || obj.ContainsKey("error"));
            return isResponse ? null : ErrorResponse(idNode, -32600, "Invalid Request: method is required.");
        }
        if (!hasId) return null;    // 通知：notifications/initialized、notifications/cancelled 等，不需要回复
        try
        {
            var result = await DispatchAsync(method, obj["params"] as JsonObject ?? new JsonObject(), context, ct);
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode?.DeepClone(), ["result"] = result };
        }
        catch (McpProtocolException e)
        {
            return ErrorResponse(idNode, e.Code, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log?.Invoke("ERROR", $"[MCP] {method} failed: {e.GetType().Name}: {e.Message}");
            return ErrorResponse(idNode, -32603, "Internal error: " + e.Message);
        }
    }

    private async Task<JsonNode> DispatchAsync(string method, JsonObject parameters, McpRequestContext context, CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
                return Initialize(parameters, context);
            case "ping":
            case "logging/setLevel":
                return new JsonObject();
            case "tools/list":
                return ListTools();
            case "tools/call":
                return await CallToolAsync(parameters, context, ct);
            case "resources/list":
                return new JsonObject { ["resources"] = new JsonArray() };
            case "resources/templates/list":
                return new JsonObject { ["resourceTemplates"] = new JsonArray() };
            case "prompts/list":
                return new JsonObject { ["prompts"] = new JsonArray() };
            default:
                throw new McpProtocolException(-32601, $"Method not found: {method}");
        }
    }

    private JsonObject Initialize(JsonObject parameters, McpRequestContext context)
    {
        var requested = parameters["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var version = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : LatestProtocolVersion;
        var clientName = parameters["clientInfo"]?["name"] is JsonValue n && n.TryGetValue<string>(out var cn) ? cn : null;
        var clientVersion = parameters["clientInfo"]?["version"] is JsonValue cv && cv.TryGetValue<string>(out var cvs) ? cvs : null;
        var sessionId = Guid.NewGuid().ToString("N");
        context.NewSessionId = sessionId;
        var label = string.IsNullOrWhiteSpace(clientName) ? context.UserAgent ?? "unknown" : $"{clientName} {clientVersion}".Trim();
        lock (_sync)
        {
            _sessions[sessionId] = Truncate(label, 80);
            _sessionOrder.Enqueue(sessionId);
            while (_sessionOrder.Count > MaxSessions) _sessions.Remove(_sessionOrder.Dequeue());
        }
        Log?.Invoke("INFO", $"[MCP] AI client connected: {label} (protocol {version})");
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = _info.Name, ["title"] = _info.Title, ["version"] = _info.Version },
            ["instructions"] = _info.Instructions,
        };
    }

    private JsonObject ListTools()
    {
        var tools = new JsonArray();
        foreach (var tool in Tools)
        {
            var readOnly = tool.Access == McpToolAccess.Read;
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Title,
                ["description"] = readOnly ? tool.Description : tool.Description + "（操作类工具：需要在软件 AI 接口设置里打开“允许操作”。）",
                ["inputSchema"] = tool.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["title"] = tool.Title,
                    ["readOnlyHint"] = readOnly,
                    ["destructiveHint"] = !readOnly,
                    ["openWorldHint"] = false,
                },
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    private async Task<JsonObject> CallToolAsync(JsonObject parameters, McpRequestContext context, CancellationToken ct)
    {
        var name = parameters["name"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (string.IsNullOrWhiteSpace(name)) throw new McpProtocolException(-32602, "Invalid params: tool name is required.");
        McpTool? tool;
        lock (_sync) _toolsByName.TryGetValue(name, out tool);
        if (tool is null) throw new McpProtocolException(-32602, $"Unknown tool: {name}");
        var args = parameters["arguments"] as JsonObject ?? new JsonObject();
        var argsText = Truncate(args.ToJsonString(McpToolResult.JsonOptions), 300);
        var client = ClientLabel(context);
        var watch = Stopwatch.StartNew();
        McpToolResult result;
        var epoch = Interlocked.Read(ref _controlEpoch);
        if (tool.Access == McpToolAccess.Control && !_allowControl())
        {
            result = McpToolResult.Error(
                $"工具 {tool.Name} 会操作软件，但 AI 接口当前只允许读取状态。需要管理员在软件“用户 → AI 接口（MCP）”里勾选“允许 AI 操作软件”。");
        }
        else
        {
            var stop = tool.Access == McpToolAccess.Control && tool.Name == "stop_test";
            var gated = tool.Access == McpToolAccess.Control && !stop;
            if (stop) CancelQueuedControls();
            if (gated) await _controlGate.WaitAsync(ct);
            var previousEpoch = _requestEpoch.Value;
            _requestEpoch.Value = gated ? epoch : null;
            try
            {
                if (gated && (epoch != Interlocked.Read(ref _controlEpoch) || !_allowControl()))
                    throw new McpToolException("等待期间收到停止请求或控制权限已改变，操作已取消。");
                result = await tool.Handler(args, ct);
            }
            catch (McpToolException e)
            {
                result = McpToolResult.Error(e.Message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Log?.Invoke("ERROR", $"[MCP] Tool {tool.Name} failed: {e.GetType().Name}: {e.Message}");
                result = McpToolResult.Error($"{e.GetType().Name}: {e.Message}");
            }
            finally
            {
                _requestEpoch.Value = previousEpoch;
                if (gated) _controlGate.Release();
            }
        }
        watch.Stop();
        var record = new McpCallRecord(DateTime.Now, client, tool.Name, tool.Access, argsText, !result.IsError, result.Summary(), watch.Elapsed.TotalMilliseconds);
        lock (_sync)
        {
            _recentCalls.AddFirst(record);
            while (_recentCalls.Count > MaxRecentCalls) _recentCalls.RemoveLast();
        }
        if (tool.Access == McpToolAccess.Control)
            Log?.Invoke(result.IsError ? "WARN" : "INFO",
                $"[AI/MCP] {client} → {tool.Name} {argsText} → {(result.IsError ? "rejected: " : "")}{Truncate(record.Summary, 200)}");
        try { CallCompleted?.Invoke(record); }
        catch (Exception e) { Log?.Invoke("WARN", $"[MCP] Call listener failed: {e.Message}"); }
        return result.ToJson();
    }

    private string ClientLabel(McpRequestContext context)
    {
        if (context.SessionId is { } id)
            lock (_sync)
                if (_sessions.TryGetValue(id, out var label)) return label;
        return Truncate(context.UserAgent ?? "unknown", 80);
    }

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ============================ HTTP ============================

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) when (ct.IsCancellationRequested) { return; }
            catch (SocketException e)
            {
                Log?.Invoke("WARN", $"[MCP] Accept failed: {e.Message}");
                await Task.Delay(200, CancellationToken.None);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            var acquired = await _connections.WaitAsync(0, CancellationToken.None);
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                if (!acquired)
                {
                    await WriteResponseAsync(stream, HttpResponseData.Text(503, "Too many connections."), serverToken);
                    return;
                }
                HttpRequestData? request;
                using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
                {
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        request = await HttpRequestData.ReadAsync(stream, readTimeout.Token);
                    }
                    catch (HttpProtocolException e)
                    {
                        await WriteResponseAsync(stream, HttpResponseData.Text(e.Status, e.Message), serverToken);
                        return;
                    }
                }
                if (request is null) return;
                var response = await ProcessHttpAsync(request, serverToken);
                await WriteResponseAsync(stream, response, serverToken);
                try { client.Client.Shutdown(SocketShutdown.Send); }
                catch (SocketException) { }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 客户端断开或服务停止
            }
            finally
            {
                if (acquired) _connections.Release();
            }
        }
    }

    private async Task<HttpResponseData> ProcessHttpAsync(HttpRequestData request, CancellationToken ct)
    {
        var path = request.Path;
        var query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        if (path.Length > 1) path = path.TrimEnd('/');

        // 防 DNS 重绑定：只接受本机主机名；浏览器网页发来的跨站请求（Origin 不是本机）一律拒绝
        if (request.Header("Host") is { } host && !IsLoopbackHost(host))
            return HttpResponseData.Text(403, "Forbidden: the Host header must be localhost / 127.0.0.1 / [::1].");
        if (request.Header("Origin") is { } origin && !IsLoopbackOrigin(origin))
            return HttpResponseData.Text(403, "Forbidden: cross-origin requests are not allowed.");

        if (path.Equals(HealthPath, StringComparison.OrdinalIgnoreCase))
            return request.Method == "GET"
                ? HttpResponseData.Json(200, new JsonObject { ["status"] = "ok", ["name"] = _info.Name, ["version"] = _info.Version })
                : HttpResponseData.Text(405, "Method not allowed.", ("Allow", "GET"));
        if (!path.Equals(Endpoint, StringComparison.OrdinalIgnoreCase) && path != "/")
            return HttpResponseData.Text(404, $"Not found. The MCP endpoint is {Endpoint}.");
        if (!IsAuthorized(request.Header("Authorization")))
            return HttpResponseData.Json(401,
                new JsonObject { ["error"] = "Missing or wrong access token. Send the header 'Authorization: Bearer <token>' shown in FigKey Test Suite → User → AI Interface (MCP)." },
                ("WWW-Authenticate", "Bearer realm=\"FigKey Test Suite\""));

        switch (request.Method)
        {
            case "POST":
                break;
            case "DELETE":
                if (request.Header("Mcp-Session-Id") is { } closing)
                    lock (_sync) _sessions.Remove(closing);
                return HttpResponseData.Empty(204);
            default:
                // 不提供服务端推送流（GET SSE），按规范返回 405
                return HttpResponseData.Text(405, "Method not allowed. Use POST.", ("Allow", "POST, DELETE"));
        }

        JsonNode? message;
        try
        {
            message = JsonNode.Parse(request.Body);
        }
        catch (JsonException e)
        {
            return HttpResponseData.Json(400, ErrorResponse(null, -32700, "Parse error: " + e.Message));
        }
        var context = new McpRequestContext
        {
            SessionId = request.Header("Mcp-Session-Id"),
            UserAgent = request.Header("User-Agent"),
        };
        JsonNode? reply;
        if (message is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (await HandleMessageAsync(item, context, ct) is { } r) replies.Add(r);
            reply = replies.Count > 0 ? replies : null;
        }
        else reply = await HandleMessageAsync(message, context, ct);

        if (reply is null) return HttpResponseData.Empty(202);
        return context.NewSessionId is { } session
            ? HttpResponseData.Json(200, reply, ("Mcp-Session-Id", session))
            : HttpResponseData.Json(200, reply);
    }

    private bool IsAuthorized(string? authorization)
    {
        var expected = _token();
        if (string.IsNullOrEmpty(expected) || string.IsNullOrWhiteSpace(authorization)) return false;
        var value = authorization.Trim();
        if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var presented = Encoding.UTF8.GetBytes(value[7..].Trim());
        return CryptographicOperations.FixedTimeEquals(presented, Encoding.UTF8.GetBytes(expected));
    }

    internal static bool IsLoopbackHost(string host)
    {
        host = host.Trim();
        string name;
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            if (end < 0) return false;
            name = host[1..end];
        }
        else
        {
            var colon = host.LastIndexOf(':');
            name = colon >= 0 && host.IndexOf(':') == colon ? host[..colon] : host;
        }
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name == "127.0.0.1" || name == "::1";
    }

    internal static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static async Task WriteResponseAsync(Stream stream, HttpResponseData response, CancellationToken ct)
    {
        var head = new StringBuilder();
        head.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {response.Status} {ReasonPhrase(response.Status)}\r\n");
        if (response.ContentType is { } type) head.Append("Content-Type: ").Append(type).Append("\r\n");
        head.Append(CultureInfo.InvariantCulture, $"Content-Length: {response.Body.Length}\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n");
        foreach (var (name, value) in response.Headers) head.Append(name).Append(": ").Append(value).Append("\r\n");
        head.Append("\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes, ct);
        if (response.Body.Length > 0) await stream.WriteAsync(response.Body, ct);
        await stream.FlushAsync(ct);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        411 => "Length Required",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Status",
    };

    private sealed class HttpProtocolException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private sealed class HttpResponseData
    {
        public int Status { get; init; }
        public string? ContentType { get; init; }
        public byte[] Body { get; init; } = [];
        public (string Name, string Value)[] Headers { get; init; } = [];

        public static HttpResponseData Empty(int status) => new() { Status = status };

        public static HttpResponseData Text(int status, string text, params (string, string)[] headers) => new()
        {
            Status = status,
            ContentType = "text/plain; charset=utf-8",
            Body = Encoding.UTF8.GetBytes(text),
            Headers = headers,
        };

        public static HttpResponseData Json(int status, JsonNode body, params (string, string)[] headers) => new()
        {
            Status = status,
            ContentType = "application/json; charset=utf-8",
            Body = Encoding.UTF8.GetBytes(body.ToJsonString(McpToolResult.JsonOptions)),
            Headers = headers,
        };
    }

    /// <summary>HTTP/1.1 请求（一个连接只处理一个请求，响应后关闭连接）。</summary>
    private sealed class HttpRequestData
    {
        private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

        public string Method { get; private init; } = "";
        public string Path { get; private init; } = "/";
        public byte[] Body { get; private set; } = [];

        public string? Header(string name) => _headers.TryGetValue(name, out var v) && v.Length > 0 ? v : null;

        public static async Task<HttpRequestData?> ReadAsync(Stream stream, CancellationToken ct)
        {
            var reader = new ByteReader(stream);
            var requestLine = await reader.ReadLineAsync(ct);
            while (requestLine is { Length: 0 }) requestLine = await reader.ReadLineAsync(ct);
            if (requestLine is null) return null;
            var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                throw new HttpProtocolException(400, "Bad request line.");
            var request = new HttpRequestData { Method = parts[0].ToUpperInvariant(), Path = parts[1] };
            for (var count = 0; ; count++)
            {
                if (count > MaxHeaderLines) throw new HttpProtocolException(431, "Too many headers.");
                var line = await reader.ReadLineAsync(ct) ?? throw new HttpProtocolException(400, "Connection closed in headers.");
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                if (colon <= 0) throw new HttpProtocolException(400, "Bad header line.");
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                request._headers[name] = request._headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
            }

            if (request.Header("Transfer-Encoding") is { } encoding)
            {
                if (!encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    throw new HttpProtocolException(501, "Unsupported transfer encoding.");
                request.Body = await ReadChunkedAsync(reader, ct);
            }
            else if (request.Header("Content-Length") is { } lengthText)
            {
                if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                    throw new HttpProtocolException(400, "Bad Content-Length.");
                if (length > MaxBodyBytes) throw new HttpProtocolException(413, "Request body too large.");
                request.Body = await reader.ReadExactAsync(length, ct);
            }
            else if (request.Method == "POST")
                throw new HttpProtocolException(411, "Content-Length is required.");
            return request;
        }

        private static async Task<byte[]> ReadChunkedAsync(ByteReader reader, CancellationToken ct)
        {
            using var body = new MemoryStream();
            while (true)
            {
                var sizeLine = await reader.ReadLineAsync(ct) ?? throw new HttpProtocolException(400, "Truncated chunked body.");
                var semicolon = sizeLine.IndexOf(';');
                if (semicolon >= 0) sizeLine = sizeLine[..semicolon];
                if (!int.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
                    throw new HttpProtocolException(400, "Bad chunk size.");
                if (size == 0)
                {
                    // 跳过 trailer
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                    return body.ToArray();
                }
                if (body.Length + size > MaxBodyBytes) throw new HttpProtocolException(413, "Request body too large.");
                body.Write(await reader.ReadExactAsync(size, ct));
                _ = await reader.ReadLineAsync(ct);
            }
        }
    }

    private sealed class ByteReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _pos;
        private int _len;

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            _pos = 0;
            _len = await stream.ReadAsync(_buffer, ct);
            return _len > 0;
        }

        /// <summary>读一行（去掉 CRLF）。连接在行首关闭时返回 null。</summary>
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_pos >= _len && !await FillAsync(ct))
                    return line.Length == 0 ? null : line.ToString();
                var b = _buffer[_pos++];
                if (b == (byte)'\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    return line.ToString();
                }
                line.Append((char)b);
                if (line.Length > MaxHeaderLine) throw new HttpProtocolException(431, "Header line too long.");
            }
        }

        public async ValueTask<byte[]> ReadExactAsync(int count, CancellationToken ct)
        {
            var result = new byte[count];
            var written = 0;
            while (written < count)
            {
                if (_pos >= _len && !await FillAsync(ct)) throw new HttpProtocolException(400, "Truncated request body.");
                var take = Math.Min(count - written, _len - _pos);
                Buffer.BlockCopy(_buffer, _pos, result, written, take);
                _pos += take;
                written += take;
            }
            return result;
        }
    }
}
