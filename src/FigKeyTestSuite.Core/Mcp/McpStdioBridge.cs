using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FigKeyTestSuite.Core.Mcp;

/// <summary>
/// stdio 转接：给只支持 stdio 的 MCP 客户端用（"FigKey Test Suite.exe" --mcp-stdio）。
/// 从标准输入逐行读 JSON-RPC 消息，转发到本机已经运行的软件的 HTTP 接口，响应写回标准输出。
/// 令牌每次从设置文件读取，软件里重新生成令牌后不用改客户端配置。
/// </summary>
public static class McpStdioBridge
{
    public static async Task<int> RunAsync(TextReader input, TextWriter output, Func<Uri> endpoint, Func<string?> token,
        CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromMinutes(10);
        string? session = null;
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonNode? id = null;
            var isRequest = false;
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj)
                {
                    isRequest = obj.ContainsKey("method") && obj.TryGetPropertyValue("id", out id);
                    id = id?.DeepClone();
                }
            }
            catch (JsonException e)
            {
                await WriteAsync(output, Error(null, -32700, "Parse error: " + e.Message), ct);
                continue;
            }

            var target = endpoint();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, target)
                {
                    Content = new StringContent(line, new UTF8Encoding(false), "application/json"),
                };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (token() is { Length: > 0 } t) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
                if (session is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
                using var response = await http.SendAsync(request, ct);
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var values)) session = values.FirstOrDefault() ?? session;
                var body = await response.Content.ReadAsStringAsync(ct);
                if (!isRequest) continue;
                if (!response.IsSuccessStatusCode)
                {
                    var hint = response.StatusCode == HttpStatusCode.Unauthorized
                        ? "访问令牌不对：请在软件“用户 → AI 接口（MCP）”里确认令牌，并确认本转接和软件使用同一个数据目录。"
                        : $"HTTP {(int)response.StatusCode}";
                    await WriteAsync(output, Error(id, -32000, $"{hint} {body}".Trim()), ct);
                    continue;
                }
                if (body.Length == 0) continue;
                JsonNode? reply;
                try
                {
                    reply = JsonNode.Parse(body);
                }
                catch (JsonException)
                {
                    await WriteAsync(output, Error(id, -32603, "FigKey Test Suite returned a non-JSON response."), ct);
                    continue;
                }
                if (reply is not null) await WriteAsync(output, reply, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                if (isRequest)
                    await WriteAsync(output, Error(id, -32000,
                        $"无法连接 FigKey Test Suite 的 AI 接口 {target}：请确认软件已经启动，并在“用户 → AI 接口（MCP）”里开启了接口。({e.Message})"), ct);
            }
        }
        return 0;
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static async Task WriteAsync(TextWriter output, JsonNode message, CancellationToken ct)
    {
        // stdio 传输每条消息一行，不能有换行
        await output.WriteLineAsync(message.ToJsonString(new JsonSerializerOptions { WriteIndented = false }).AsMemory(), ct);
        await output.FlushAsync(ct);
    }
}
