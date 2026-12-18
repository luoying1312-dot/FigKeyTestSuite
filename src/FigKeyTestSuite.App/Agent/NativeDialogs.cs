using System.Runtime.InteropServices;
using System.Text;

namespace FigKeyTestSuite.App.Agent;

/// <summary>
/// 列出本进程当前显示的 Win32 对话框（MessageBox 等，窗口类 #32770）和它们的文字。
/// 软件“卡住”时经常是在等操作员点确认框，AI 用它判断界面在等什么。只读，不会点按钮。
/// </summary>
internal static class NativeDialogs
{
    internal sealed record DialogInfo(string Title, string Text, IReadOnlyList<string> Buttons);

    public static IReadOnlyList<DialogInfo> List()
    {
        var pid = (uint)Environment.ProcessId;
        var result = new List<DialogInfo>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !IsWindowVisible(hwnd) || ClassName(hwnd) != "#32770") return true;
            var texts = new List<string>();
            var buttons = new List<string>();
            EnumChildWindows(hwnd, (child, _) =>
            {
                var cls = ClassName(child);
                var text = WindowText(child).Replace("&", "").Trim();
                if (text.Length == 0) return true;
                if (cls.Equals("Button", StringComparison.OrdinalIgnoreCase)) buttons.Add(text);
                else if (cls.Equals("Static", StringComparison.OrdinalIgnoreCase)) texts.Add(text);
                return true;
            }, IntPtr.Zero);
            result.Add(new DialogInfo(WindowText(hwnd), string.Join("\n", texts), buttons));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static string ClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private static string WindowText(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var sb = new StringBuilder(Math.Min(length + 1, 8192));
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hwnd);
}
