namespace FigKeyTestSuite.Core.Diagnostics;

/// <summary>
/// 选择 WPF 的渲染方式。
/// <para>
/// 默认用软件渲染。2026-12-10 在酷翼 1 号台架抓的两份 dump 显示：硬件渲染时，Intel UHD 770
/// （驱动 32.0.101.7088）的 D3D9 路径在测试期间持续泄漏约 264KB 的表面，一轮测试后原生内存
/// 涨到约 1GB，并且不会释放。软件渲染完全不走 D3D9。
/// </para>
/// 需要硬件渲染时，可用命令行 <c>--render hardware</c>，或设环境变量 <c>FIGKEY_RENDER_MODE=hardware</c>。
/// 命令行优先于环境变量。
/// </summary>
public static class RenderModeSelection
{
    public const string EnvVar = "FIGKEY_RENDER_MODE";
    public const string CommandLineSwitch = "--render";

    /// <summary>解析结果：是否只用软件渲染，以及写进软件日志的说明。</summary>
    public sealed record Choice(bool SoftwareOnly, string Description);

    public static Choice Resolve(string? commandLineValue, string? environmentValue)
    {
        if (TryParse(commandLineValue, out var fromCli))
            return Describe(fromCli, $"command line {CommandLineSwitch} {commandLineValue!.Trim()}");
        if (TryParse(environmentValue, out var fromEnv))
            return Describe(fromEnv, $"{EnvVar}={environmentValue!.Trim()}");

        var ignored = new List<string>();
        if (!string.IsNullOrWhiteSpace(commandLineValue)) ignored.Add($"{CommandLineSwitch} {commandLineValue.Trim()}");
        if (!string.IsNullOrWhiteSpace(environmentValue)) ignored.Add($"{EnvVar}={environmentValue.Trim()}");
        var source = ignored.Count == 0
            ? "default"
            : $"default; ignored unrecognised {string.Join(", ", ignored)} (use hardware or software)";
        return Describe(true, source);
    }

    private static Choice Describe(bool softwareOnly, string source) =>
        new(softwareOnly, $"UI rendering: {(softwareOnly ? "software" : "hardware (GPU)")} ({source}).");

    private static bool TryParse(string? value, out bool softwareOnly)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "software" or "sw" or "cpu":
                softwareOnly = true;
                return true;
            case "hardware" or "hw" or "gpu":
                softwareOnly = false;
                return true;
            default:
                softwareOnly = true;
                return false;
        }
    }
}
