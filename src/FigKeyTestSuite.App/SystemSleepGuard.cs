using System.Runtime.InteropServices;
using System.Windows;

namespace FigKeyTestSuite.App;

/// <summary>
/// 测试运行期间阻止系统待机与关屏。
/// 支持新型待机（Modern Standby）的机器在关屏后会冻结桌面进程，长周期测试会因此出现多秒停顿并误判超时，
/// 所以除 ES_SYSTEM_REQUIRED 外还必须请求 ES_DISPLAY_REQUIRED。
/// SetThreadExecutionState 按线程生效，统一在 UI 线程上设置与释放。
/// </summary>
internal static class SystemSleepGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    public static void Set(bool keepAwake)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply(keepAwake);
        else
            dispatcher.BeginInvoke(() => Apply(keepAwake));
    }

    private static void Apply(bool keepAwake)
    {
        try
        {
            SetThreadExecutionState(keepAwake ? EsContinuous | EsSystemRequired | EsDisplayRequired : EsContinuous);
        }
        catch { /* 电源请求失败不影响测试本身 */ }
    }
}
