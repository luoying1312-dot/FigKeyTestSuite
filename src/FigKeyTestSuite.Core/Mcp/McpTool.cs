using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FigKeyTestSuite.Core.Mcp;

/// <summary>
/// 工具权限。Read 只读取状态；Control 会改变软件状态（启动 / 停止测试、加载脚本等），
/// 只有在 AI 接口设置里打开“允许操作”后才执行。
/// </summary>
public enum McpToolAccess
{
    Read,
    Control,
}

public delegate Task<McpToolResult> McpToolHandler(JsonObject args, CancellationToken ct);

/// <summary>一个 MCP 工具：名称、说明、参数 JSON Schema、权限和实现。</summary>
public sealed record McpTool(
    string Name,
    string Title,
    string Description,
    JsonObject InputSchema,
    McpToolAccess Access,
    McpToolHandler Handler);

/// <summary>工具执行失败、需要原样告诉 AI 的原因（参数不对、当前状态不允许等）。</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>tools/call 的结果：文本、JSON 文本或 PNG 图片。</summary>
public sealed class McpToolResult
{
    /// <summary>工具结果里 JSON 的写法：驼峰字段名、中文不转义、NaN 照常输出、省略 null。</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public List<JsonObject> Content { get; } = new();
    public bool IsError { get; init; }

    public static McpToolResult Text(string text, bool isError = false)
    {
        var result = new McpToolResult { IsError = isError };
        result.Content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        return result;
    }

    public static McpToolResult Json(object? value) =>
        Text(value is JsonNode node ? node.ToJsonString(JsonOptions) : JsonSerializer.Serialize(value, JsonOptions));

    public static McpToolResult Error(string message) => Text(message, isError: true);

    /// <summary>以 JSON 写出的失败结果（带上下文，例如最近的警告日志）。</summary>
    public static McpToolResult JsonError(object? value) =>
        Text(value is JsonNode node ? node.ToJsonString(JsonOptions) : JsonSerializer.Serialize(value, JsonOptions), isError: true);

    public static McpToolResult Image(byte[] png, string? caption = null)
    {
        var result = new McpToolResult();
        if (!string.IsNullOrWhiteSpace(caption))
            result.Content.Add(new JsonObject { ["type"] = "text", ["text"] = caption });
        result.Content.Add(new JsonObject
        {
            ["type"] = "image",
            ["data"] = Convert.ToBase64String(png),
            ["mimeType"] = "image/png",
        });
        return result;
    }

    /// <summary>调用记录里显示的简短结果：第一段文本的开头。</summary>
    public string Summary(int max = 160)
    {
        foreach (var item in Content)
        {
            if (item["type"]?.GetValue<string>() == "image") return "[image]";
            if (item["text"]?.GetValue<string>() is { } text)
                return text.Length <= max ? text : text[..max] + "…";
        }
        return "";
    }

    internal JsonObject ToJson()
    {
        var content = new JsonArray();
        foreach (var item in Content) content.Add(item.DeepClone());
        var obj = new JsonObject { ["content"] = content };
        if (IsError) obj["isError"] = true;
        return obj;
    }
}

/// <summary>拼工具参数 JSON Schema 的简写。</summary>
public static class McpSchema
{
    public static JsonObject Object(params (string Name, JsonObject Schema, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, schema, isRequired) in properties)
        {
            props[name] = schema;
            if (isRequired) required.Add(name);
        }
        var obj = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) obj["required"] = required;
        return obj;
    }

    public static JsonObject Str(string description, params string[] enumValues)
    {
        var obj = new JsonObject { ["type"] = "string", ["description"] = description };
        if (enumValues.Length > 0)
        {
            var values = new JsonArray();
            foreach (var v in enumValues) values.Add(v);
            obj["enum"] = values;
        }
        return obj;
    }

    public static JsonObject Int(string description, int? minimum = null, int? maximum = null)
    {
        var obj = new JsonObject { ["type"] = "integer", ["description"] = description };
        if (minimum is int min) obj["minimum"] = min;
        if (maximum is int max) obj["maximum"] = max;
        return obj;
    }

    public static JsonObject Num(string description) => new() { ["type"] = "number", ["description"] = description };

    public static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

    public static JsonObject StrArray(string description) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "string" },
        ["description"] = description,
    };
}

/// <summary>读取工具参数。数字和布尔值也接受字符串写法（部分客户端会把参数都当字符串传）。</summary>
public static class McpArgs
{
    public static string? Str(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return null;
        var text = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public static string RequiredStr(JsonObject args, string name) =>
        Str(args, name) ?? throw new McpToolException($"缺少参数 {name}。");

    public static int? OptInt(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Abs(d - Math.Round(d)) < 1e-9 &&
                d is >= int.MinValue and <= int.MaxValue) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        throw new McpToolException($"参数 {name} 必须是整数。");
    }

    /// <summary>可选整数，超出范围时夹到范围内（用于 limit 之类的数量参数）。</summary>
    public static int Int(JsonObject args, string name, int defaultValue, int min, int max) =>
        Math.Clamp(OptInt(args, name) ?? defaultValue, min, max);

    public static double? OptNum(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (v.TryGetValue<string>(out var s) &&
                double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                return parsed;
        }
        throw new McpToolException($"参数 {name} 必须是数字。");
    }

    public static bool? OptBool(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s))
            {
                if (bool.TryParse(s.Trim(), out var parsed)) return parsed;
                if (s.Trim() is "1") return true;
                if (s.Trim() is "0") return false;
            }
        }
        throw new McpToolException($"参数 {name} 必须是 true 或 false。");
    }

    public static bool Bool(JsonObject args, string name, bool defaultValue) => OptBool(args, name) ?? defaultValue;

    /// <summary>字符串数组；也接受逗号分隔的单个字符串。</summary>
    public static IReadOnlyList<string> StrList(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return [];
        if (node is JsonArray array)
            return array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "")
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        return (Str(args, name) ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
