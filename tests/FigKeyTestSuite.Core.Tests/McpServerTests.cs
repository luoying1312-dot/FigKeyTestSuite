using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Mcp;

namespace FigKeyTestSuite.Core.Tests;

public sealed class McpServerTests : IAsyncLifetime
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private volatile bool _allowControl;
    private TaskCompletionSource? _admitted;
    private int _controlCalls;
    private McpServer _server = null!;
    private readonly HttpClient _http = new();

    public Task InitializeAsync()
    {
        _server = new McpServer(new McpServerInfo("figkey-test", "FigKey Test", "1.2.3", "使用说明"), () => Token, () =>
        {
            var allowed = _allowControl;
            _admitted?.TrySetResult();
            return allowed;
        });
        _server.Register(new McpTool("echo", "Echo", "返回参数", McpSchema.Object(("text", McpSchema.Str("文字"), true)), McpToolAccess.Read,
            (args, _) => Task.FromResult(McpToolResult.Text("echo:" + McpArgs.RequiredStr(args, "text")))));
        _server.Register(new McpTool("refuse", "Refuse", "拒绝执行", McpSchema.Object(), McpToolAccess.Read,
            (_, _) => throw new McpToolException("当前状态不允许")));
        _server.Register(new McpTool("crash", "Crash", "内部异常", McpSchema.Object(), McpToolAccess.Read,
            (_, _) => throw new InvalidOperationException("boom")));
        _server.Register(new McpTool("act", "Act", "操作", McpSchema.Object(), McpToolAccess.Control, (_, _) =>
        {
            Interlocked.Increment(ref _controlCalls);
            return Task.FromResult(McpToolResult.Text("done"));
        }));
        _server.Register(new McpTool("image", "Image", "图片", McpSchema.Object(), McpToolAccess.Read,
            (_, _) => Task.FromResult(McpToolResult.Image([1, 2, 3], "caption"))));
        _server.Start(0);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
    }

    private Uri Endpoint => new($"http://127.0.0.1:{_server.Port}{McpServer.Endpoint}");

    private sealed record Reply(HttpStatusCode Status, JsonNode? Body, string? SessionId);

    private async Task<Reply> PostAsync(string json, string? token = Token, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        configure?.Invoke(request);
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var body = response.Content.Headers.ContentType?.MediaType == "application/json" && text.Length > 0 ? JsonNode.Parse(text) : null;
        var session = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.First() : null;
        return new Reply(response.StatusCode, body, session);
    }

    private static string Rpc(string method, object? parameters = null, int id = 1) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });

    private Task<Reply> CallAsync(string tool, object? args = null) =>
        PostAsync(Rpc("tools/call", new { name = tool, arguments = args ?? new { } }));

    private static string FirstText(Reply reply) => reply.Body!["result"]!["content"]![0]!["text"]!.GetValue<string>();

    private static bool IsError(Reply reply) => reply.Body!["result"]!["isError"]?.GetValue<bool>() == true;

    [Fact]
    public async Task Initialize_negotiates_the_protocol_version_and_opens_a_session()
    {
        var reply = await PostAsync(Rpc("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "unit-test", version = "9" },
        }));

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        var result = reply.Body!["result"]!;
        Assert.Equal("2025-06-18", result["protocolVersion"]!.GetValue<string>());
        Assert.Equal("figkey-test", result["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal("使用说明", result["instructions"]!.GetValue<string>());
        Assert.NotNull(result["capabilities"]!["tools"]);
        Assert.False(string.IsNullOrEmpty(reply.SessionId));

        var unknown = await PostAsync(Rpc("initialize", new { protocolVersion = "1999-01-01" }));
        Assert.Equal(McpServer.LatestProtocolVersion, unknown.Body!["result"]!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task Calls_are_labelled_with_the_client_name_from_initialize()
    {
        var init = await PostAsync(Rpc("initialize", new { protocolVersion = "2025-06-18", clientInfo = new { name = "claude-code", version = "2.1" } }));
        await PostAsync(Rpc("tools/call", new { name = "echo", arguments = new { text = "x" } }),
            configure: r => r.Headers.Add("Mcp-Session-Id", init.SessionId));

        Assert.Equal("claude-code 2.1", _server.RecentCalls()[0].Client);
    }

    [Fact]
    public async Task Notifications_get_202_without_a_body()
    {
        var reply = await PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Equal(HttpStatusCode.Accepted, reply.Status);
        Assert.Null(reply.Body);
    }

    [Fact]
    public async Task Tools_list_marks_read_and_control_tools()
    {
        var reply = await PostAsync(Rpc("tools/list"));

        var tools = reply.Body!["result"]!["tools"]!.AsArray();
        Assert.Equal(5, tools.Count);
        var echo = tools.Single(t => t!["name"]!.GetValue<string>() == "echo")!;
        Assert.True(echo["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.Equal("object", echo["inputSchema"]!["type"]!.GetValue<string>());
        Assert.Equal("text", echo["inputSchema"]!["required"]![0]!.GetValue<string>());
        var act = tools.Single(t => t!["name"]!.GetValue<string>() == "act")!;
        Assert.False(act["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(act["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.Contains("允许操作", act["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_tools_return_text_and_failures_become_tool_errors()
    {
        var echo = await CallAsync("echo", new { text = "你好" });
        Assert.Equal("echo:你好", FirstText(echo));
        Assert.False(IsError(echo));

        var missing = await CallAsync("echo");
        Assert.True(IsError(missing));
        Assert.Contains("text", FirstText(missing));

        var refused = await CallAsync("refuse");
        Assert.True(IsError(refused));
        Assert.Equal("当前状态不允许", FirstText(refused));

        var crashed = await CallAsync("crash");
        Assert.True(IsError(crashed));
        Assert.Contains("boom", FirstText(crashed));
    }

    [Fact]
    public async Task Control_tools_run_only_when_control_is_allowed()
    {
        _allowControl = false;
        var denied = await CallAsync("act");
        Assert.True(IsError(denied));
        Assert.Contains("允许 AI 操作软件", FirstText(denied));
        Assert.Equal(0, _controlCalls);

        _allowControl = true;
        var allowed = await CallAsync("act");
        Assert.False(IsError(allowed));
        Assert.Equal("done", FirstText(allowed));
        Assert.Equal(1, _controlCalls);

        var calls = _server.RecentCalls();
        Assert.Equal("act", calls[0].Tool);
        Assert.True(calls[0].Ok);
        Assert.Equal(McpToolAccess.Control, calls[0].Access);
        Assert.False(calls[1].Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_bypasses_wait_and_queued_controls_recheck_permission(bool stop)
    {
        _allowControl = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Register(new McpTool("run_step", "wait", "", McpSchema.Object(), McpToolAccess.Control, async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return McpToolResult.Text("finished");
        }));
        _server.Register(new McpTool("stop_test", "stop", "", McpSchema.Object(), McpToolAccess.Control,
            (_, _) => Task.FromResult(McpToolResult.Text("stopped"))));
        var run = CallAsync("run_step");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = CallAsync("act");
        try
        {
            await _admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (stop)
                Assert.Equal("stopped", FirstText(await CallAsync("stop_test").WaitAsync(TimeSpan.FromSeconds(3))));
            else _allowControl = false;
            Assert.False(run.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.False(IsError(await run));
        Assert.True(IsError(await queued));
        Assert.Equal(0, _controlCalls);
    }

    [Fact]
    public async Task Revocation_invalidates_dispatched_control_even_after_reauthorization()
    {
        _allowControl = true;
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Register(new McpTool("dispatch", "dispatch", "", McpSchema.Object(), McpToolAccess.Control, async (_, ct) =>
        {
            var allowed = _server.CaptureControlCheck();
            posted.TrySetResult();
            await resume.Task.WaitAsync(ct);
            return allowed() ? McpToolResult.Text("executed") : McpToolResult.Error("cancelled");
        }));
        var request = CallAsync("dispatch");
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _allowControl = false;
        _server.CancelQueuedControls();
        _allowControl = true;
        resume.TrySetResult();
        Assert.True(IsError(await request));
        Assert.False(IsError(await CallAsync("act")));
    }

    [Fact]
    public async Task Image_results_carry_base64_png()
    {
        var reply = await CallAsync("image");

        var content = reply.Body!["result"]!["content"]!.AsArray();
        Assert.Equal("caption", content[0]!["text"]!.GetValue<string>());
        Assert.Equal("image", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("AQID", content[1]!["data"]!.GetValue<string>());
        Assert.Equal("image/png", content[1]!["mimeType"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_tools_and_methods_are_protocol_errors()
    {
        var tool = await CallAsync("nope");
        Assert.Equal(-32602, tool.Body!["error"]!["code"]!.GetValue<int>());

        var method = await PostAsync(Rpc("foo/bar", id: 42));
        Assert.Equal(-32601, method.Body!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(42, method.Body!["id"]!.GetValue<int>());

        var ping = await PostAsync(Rpc("ping"));
        Assert.NotNull(ping.Body!["result"]);
    }

    [Fact]
    public async Task Requests_without_the_right_token_are_rejected()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(Rpc("tools/list"), token: null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(Rpc("tools/list"), token: "wrong-token-wrong-token")).Status);

        using var health = await _http.GetAsync(new Uri($"http://127.0.0.1:{_server.Port}{McpServer.HealthPath}"));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Contains("\"ok\"", await health.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Token, await health.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Browser_origins_and_foreign_hosts_are_rejected()
    {
        var foreignOrigin = await PostAsync(Rpc("tools/list"), configure: r => r.Headers.Add("Origin", "http://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.Status);

        var rebinding = await PostAsync(Rpc("tools/list"), configure: r => r.Headers.Host = "evil.example:47821");
        Assert.Equal(HttpStatusCode.Forbidden, rebinding.Status);

        var localOrigin = await PostAsync(Rpc("tools/list"), configure: r => r.Headers.Add("Origin", "http://localhost:3000"));
        Assert.Equal(HttpStatusCode.OK, localOrigin.Status);

        var tunnelPort = await PostAsync(Rpc("tools/list"), configure: r => r.Headers.Host = "127.0.0.1:53110");
        Assert.Equal(HttpStatusCode.OK, tunnelPort.Status);
    }

    [Fact]
    public async Task Get_is_not_offered_and_bad_json_is_a_parse_error()
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var getResponse = await _http.SendAsync(get);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getResponse.StatusCode);

        var bad = await PostAsync("{not json");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal(-32700, bad.Body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Chunked_request_bodies_are_accepted()
    {
        var reply = await PostAsync(Rpc("tools/call", new { name = "echo", arguments = new { text = "chunk" } }),
            configure: r => r.Headers.TransferEncodingChunked = true);

        Assert.Equal("echo:chunk", FirstText(reply));
    }

    [Fact]
    public async Task Stdio_bridge_forwards_messages_and_skips_notification_replies()
    {
        var input = new StringReader(string.Join("\n",
            Rpc("initialize", new { protocolVersion = "2025-06-18", clientInfo = new { name = "stdio-client" } }, id: 1),
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            Rpc("tools/call", new { name = "echo", arguments = new { text = "via stdio" } }, id: 2)) + "\n");
        var output = new StringWriter();

        var code = await McpStdioBridge.RunAsync(input, output, () => Endpoint, () => Token, CancellationToken.None);

        Assert.Equal(0, code);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("figkey-test", JsonNode.Parse(lines[0])!["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        var call = JsonNode.Parse(lines[1])!;
        Assert.Equal(2, call["id"]!.GetValue<int>());
        Assert.Equal("echo:via stdio", call["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("stdio-client", _server.RecentCalls()[0].Client);
    }

    [Fact]
    public async Task Stdio_bridge_reports_a_missing_server_and_a_wrong_token()
    {
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var output = new StringWriter();
        await McpStdioBridge.RunAsync(new StringReader(Rpc("tools/list", id: 5) + "\n"), output,
            () => new Uri($"http://127.0.0.1:{closedPort}/mcp"), () => Token, CancellationToken.None);
        var offline = JsonNode.Parse(output.ToString().Trim())!;
        Assert.Equal(5, offline["id"]!.GetValue<int>());
        Assert.Equal(-32000, offline["error"]!["code"]!.GetValue<int>());
        Assert.Contains("无法连接", offline["error"]!["message"]!.GetValue<string>());

        var wrong = new StringWriter();
        await McpStdioBridge.RunAsync(new StringReader(Rpc("tools/list", id: 6) + "\n"), wrong,
            () => Endpoint, () => "wrong-token-wrong-token", CancellationToken.None);
        Assert.Contains("令牌", JsonNode.Parse(wrong.ToString().Trim())!["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_busy_port_fails_to_start_and_dispose_is_idempotent()
    {
        var second = new McpServer(new McpServerInfo("x", "x", "1", ""), () => Token, () => false);
        Assert.ThrowsAny<SocketException>(() => second.Start(_server.Port));
        await second.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public void Settings_default_to_off_and_round_trip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-mcp-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, McpSettings.FileName);
            var fresh = McpSettings.Load(path);
            Assert.False(fresh.Enabled);
            Assert.False(fresh.AllowControl);
            Assert.Equal(McpSettings.DefaultPort, fresh.Port);
            Assert.Equal(48, fresh.Token.Length);
            Assert.False(File.Exists(path));

            fresh.Enabled = true;
            fresh.Port = 50123;
            fresh.Save(path);
            var loaded = McpSettings.Load(path);
            Assert.True(loaded.Enabled);
            Assert.Equal(50123, loaded.Port);
            Assert.Equal(fresh.Token, loaded.Token);
            Assert.Equal("Authorization: Bearer " + loaded.Token, loaded.AuthorizationHeader);
            var json = System.Text.Json.Nodes.JsonNode.Parse(loaded.ClientConfigJson(@"C:\App\FigKey Test Suite.exe"))!;
            Assert.Equal("http://127.0.0.1:50123/mcp", (string?)json["mcpServers"]!["figkey-test-suite"]!["url"]);
            Assert.Equal("Bearer " + loaded.Token, (string?)json["mcpServers"]!["figkey-test-suite"]!["headers"]!["Authorization"]);
            Assert.Equal(@"C:\App\FigKey Test Suite.exe", (string?)json["mcpServers"]!["figkey-test-suite-stdio"]!["command"]);

            var toml = loaded.ClientConfigToml(@"C:\App\FigKey ""Test"" Suite.exe");
            Assert.Contains("[mcp_servers.figkey-test-suite]", toml);
            Assert.Contains("url = \"http://127.0.0.1:50123/mcp\"", toml);
            Assert.Contains("http_headers = { Authorization = \"Bearer " + loaded.Token + "\" }", toml);
            Assert.Contains("[mcp_servers.figkey-test-suite-stdio]", toml);
            Assert.Contains(@"command = ""C:\\App\\FigKey \""Test\"" Suite.exe""", toml);
            Assert.Contains("args = [\"--mcp-stdio\"]", toml);

            File.WriteAllText(path, """{"enabled":true,"port":80,"token":""}""");
            var repaired = McpSettings.Load(path);
            Assert.Equal(McpSettings.DefaultPort, repaired.Port);
            Assert.Equal(48, repaired.Token.Length);
            Assert.Equal(repaired.Token, McpSettings.Load(path).Token);

            File.WriteAllText(path, "{broken");
            Assert.False(McpSettings.Load(path).Enabled);
            Assert.Throws<ArgumentOutOfRangeException>(() => new McpSettings { Port = 80, Token = McpSettings.NewToken() }.Save(path));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Arguments_accept_string_forms()
    {
        var args = JsonNode.Parse("""{"n":"5","d":"2.5","b":"true","list":"a, b ,c","arr":["x"," y "],"bad":"x"}""")!.AsObject();

        Assert.Equal(5, McpArgs.OptInt(args, "n"));
        Assert.Equal(2.5, McpArgs.OptNum(args, "d"));
        Assert.True(McpArgs.Bool(args, "b", false));
        Assert.Equal(["a", "b", "c"], McpArgs.StrList(args, "list"));
        Assert.Equal(["x", "y"], McpArgs.StrList(args, "arr"));
        Assert.Equal(1000, McpArgs.Int(JsonNode.Parse("""{"limit":99999}""")!.AsObject(), "limit", 10, 1, 1000));
        Assert.Throws<McpToolException>(() => McpArgs.OptInt(args, "bad"));
        Assert.Null(McpArgs.OptInt(args, "missing"));
    }

    [Theory]
    [InlineData("127.0.0.1:47821", true)]
    [InlineData("localhost", true)]
    [InlineData("[::1]:47821", true)]
    [InlineData("LOCALHOST:1", true)]
    [InlineData("192.168.1.5:47821", false)]
    [InlineData("evil.example", false)]
    [InlineData("127.0.0.1.evil.example:80", false)]
    public void Host_header_check(string host, bool expected) => Assert.Equal(expected, McpServer.IsLoopbackHost(host));
}
