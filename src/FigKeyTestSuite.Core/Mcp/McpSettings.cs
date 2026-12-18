using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FigKeyTestSuite.Core.Mcp;

/// <summary>
/// AI 接口（MCP）的本机设置，存放在数据目录的 mcp_settings.json。
/// 默认关闭；打开后只监听本机回环地址，每个请求都要带访问令牌。
/// </summary>
public sealed class McpSettings
{
    public const string FileName = "mcp_settings.json";
    public const int DefaultPort = 47821;

    /// <summary>是否随软件启动 AI 接口。</summary>
    public bool Enabled { get; set; }

    /// <summary>本机监听端口（127.0.0.1 / ::1）。</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>是否允许 AI 操作软件（启动 / 停止测试、加载脚本、勾选步骤等）。关闭时只能读取状态。</summary>
    public bool AllowControl { get; set; }

    /// <summary>访问令牌：请求头 Authorization: Bearer 令牌。</summary>
    public string Token { get; set; } = "";

    public static string DefaultPath => Path.Combine(AppPaths.LocalDataDir, FileName);

    public static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public McpSettings Clone() => (McpSettings)MemberwiseClone();

    /// <summary>读取设置；文件不存在或损坏时返回默认设置（关闭）。没有令牌时生成一个新令牌（未保存）。</summary>
    public static McpSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        McpSettings settings;
        try
        {
            settings = File.Exists(path)
                ? JsonSerializer.Deserialize<McpSettings>(File.ReadAllText(path), SerializerOptions) ?? new McpSettings()
                : new McpSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new McpSettings();
        }
        if (!IsValidPort(settings.Port)) settings.Port = DefaultPort;
        settings.Token = settings.Token?.Trim() ?? "";
        if (settings.Token.Length < 16)
        {
            settings.Token = NewToken();
            // 手工改过的设置文件缺少令牌时补写，软件和 --mcp-stdio 转接读到的是同一个令牌
            if (File.Exists(path))
            {
                try { settings.Save(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return settings;
    }

    /// <summary>原子写入（先写临时文件再替换）。</summary>
    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        if (!IsValidPort(Port)) throw new ArgumentOutOfRangeException(nameof(Port), Port, "Port must be between 1024 and 65535.");
        if (string.IsNullOrWhiteSpace(Token) || Token.Trim().Length < 16) throw new ArgumentException("Token must be at least 16 characters.", nameof(Token));
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SerializerOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>HTTP 传输要带的请求头。</summary>
    public string AuthorizationHeader => $"Authorization: Bearer {Token}";

    public string EndpointUrl => $"http://127.0.0.1:{Port}{McpServer.Endpoint}";

    /// <summary>TOML 格式的客户端配置（mcp_servers 表）：HTTP 直连和 stdio 转接两种写法。HTTP 与 stdio 的键不能写在同一张表里。</summary>
    public string ClientConfigToml(string exePath, string serverName = "figkey-test-suite") =>
        $$"""
        [mcp_servers.{{serverName}}]
        url = {{TomlString(EndpointUrl)}}
        http_headers = { Authorization = {{TomlString("Bearer " + Token)}} }

        [mcp_servers.{{serverName}}-stdio]
        command = {{TomlString(exePath)}}
        args = ["--mcp-stdio"]
        """;

    private static string TomlString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\t': sb.Append(@"\t"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                default:
                    if (char.IsControl(c)) sb.Append(@"\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>JSON 格式的客户端配置（mcpServers）：HTTP 直连和 stdio 转接两种写法。</summary>
    public string ClientConfigJson(string exePath, string serverName = "figkey-test-suite")
    {
        var config = new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                [serverName] = new Dictionary<string, object>
                {
                    ["type"] = "http",
                    ["url"] = EndpointUrl,
                    ["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Token },
                },
                [serverName + "-stdio"] = new Dictionary<string, object>
                {
                    ["command"] = exePath,
                    ["args"] = new[] { "--mcp-stdio" },
                },
            },
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };
}
