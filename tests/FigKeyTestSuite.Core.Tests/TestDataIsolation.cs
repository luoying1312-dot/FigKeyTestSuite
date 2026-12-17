using System.Runtime.CompilerServices;
using FigKeyTestSuite.Core;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>
/// 测试程序集加载时把 FIGKEY_DATA_DIR 指到临时目录。
/// 没有显式设置 ReportDirectory 的用例（例如 new TestProject()）因此不会再把报告、
/// 循环日志写进本机“文档\FigKeyTestSuite\Reports”，与用户真实测试数据混在一起。
/// 外部已设置该变量时保持不变。
/// </summary>
internal static class TestDataIsolation
{
    [ModuleInitializer]
    internal static void Init()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.DataDirEnvVar))) return;
        var dir = Path.Combine(Path.GetTempPath(), "FigKeyTestSuite.Tests", Environment.ProcessId.ToString());
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvVar, dir);
    }
}
