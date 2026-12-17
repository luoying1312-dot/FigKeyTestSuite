using System.Globalization;
using System.Net;

namespace FigKeyTestSuite.Core.Models;

/// <summary>
/// 「工程与高级设置 → 高级参数」：原先写死在代码里的运行参数，随工程文件保存。
/// 默认值与改为可配置之前的行为完全一致；旧工程没有这一节时按默认值运行。
/// </summary>
public sealed class RuntimeTuning
{
    // ── 测试重试与等待 ───────────────────────────────────────────────
    /// <summary>LVDS 比对启动（LvdsStartComparison）至少尝试的次数，含第一次；脚本重试次数更大时以脚本为准。</summary>
    public int LvdsStartMinAttempts { get; set; } = 2;
    /// <summary>LVDS 比对启动重试前的最短等待（ms），脚本重试间隔更大时以脚本为准。</summary>
    public int LvdsStartRetryDelayMs { get; set; } = 500;
    /// <summary>ABT 屏（DMS/OMS/NGX 摄像头）启动比对前等待摄像头出图的时间（ms），0 为不等待。</summary>
    public int AbtCameraSettleMs { get; set; } = 3000;
    /// <summary>LvdsResult 重试时重抓参考帧后、读取像素统计前的等待（ms）。</summary>
    public int LvdsRestartSettleMs { get; set; } = 1000;

    // ── IO 休眠唤醒 ─────────────────────────────────────────────────
    /// <summary>测试/休眠 IO 输入的轮询间隔（ms）。</summary>
    public int IoPollIntervalMs { get; set; } = 500;
    /// <summary>连续读到几次相同的新电平才认定切换（防抖）。</summary>
    public int IoDebounceReads { get; set; } = 2;
    /// <summary>循环 / IO 模式下界面结果表最多保留的行数（完整数据在数据文件里）。</summary>
    public int MaxCycleResultRows { get; set; } = 2000;

    // ── 以太网与在线探测 ─────────────────────────────────────────────
    /// <summary>DUT 的 100M TX 地址（脚本 EthP7 没写地址时使用），同时决定各工位网卡所在网段。</summary>
    public string DutIp { get; set; } = "172.20.20.33";
    /// <summary>T1-1（P5）在线探测的目标地址（脚本 TSNS1 没写地址时使用）。</summary>
    public string T1P5TargetIp { get; set; } = "172.20.20.44";
    /// <summary>T1-2（P6）在线探测的目标地址（脚本 TSNS2 没写地址时使用）。</summary>
    public string T1P6TargetIp { get; set; } = "172.20.20.45";
    /// <summary>后台以太网在线探测的间隔（s）。</summary>
    public int EthProbeIntervalSec { get; set; } = 4;
    /// <summary>每个工位一次 TX 在线探测的总超时（ms）。</summary>
    public int EthProbeTimeoutMs { get; set; } = 1200;
    /// <summary>TX 在线探测里单次 ping 的超时（ms）。</summary>
    public int EthPingTimeoutMs { get; set; } = 250;
    /// <summary>没按 DUT{n}TX 命名的网卡，按地址末段识别为工位 1 TX 的起始值（工位 n = 起始值 + n - 1）。</summary>
    public int TxNicOctetStart { get; set; } = 231;
    /// <summary>没按 DUT{n}VLAN 命名的网卡，按地址末段识别为工位 1 T1 VLAN 的起始值，可填多个（逗号分隔）。</summary>
    public string VlanNicOctetStarts { get; set; } = "241,191,221";

    // ── 屏幕采集显示 ─────────────────────────────────────────────────
    /// <summary>屏幕采集显示窗口自动刷新间隔（s）。</summary>
    public int ScreenRefreshSec { get; set; } = 2;
    /// <summary>屏幕采集窗口只显示本次运行采集的图片；关闭则显示目录里最新的一张（可能是以前的）。</summary>
    public bool ScreenOnlyCurrentRun { get; set; } = true;

    /// <summary>DUT 所在网段前缀（如 "172.20.20."），由 <see cref="DutIp"/> 推出；地址无效时用默认网段。</summary>
    public string DutSubnetPrefix
    {
        get
        {
            var ip = (DutIp ?? "").Trim();
            if (IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.Count(c => c == '.') == 3)
                return ip[..(ip.LastIndexOf('.') + 1)];
            return "172.20.20.";
        }
    }

    /// <summary>解析 <see cref="VlanNicOctetStarts"/>，忽略无效项；全部无效时返回默认 241 / 191 / 221。</summary>
    public IReadOnlyList<int> VlanOctetStartList()
    {
        var list = (VlanNicOctetStarts ?? "")
            .Split([',', '，', ';', ' ', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1)
            .Where(v => v is >= 1 and <= 249)
            .Distinct()
            .ToList();
        return list.Count > 0 ? list : [241, 191, 221];
    }

    /// <summary>把越界或空值改回合理范围（加载旧工程、手工改坏时兜底）。</summary>
    public void Normalize()
    {
        var d = new RuntimeTuning();
        LvdsStartMinAttempts = Math.Clamp(LvdsStartMinAttempts, 1, 10);
        LvdsStartRetryDelayMs = Math.Clamp(LvdsStartRetryDelayMs, 0, 60_000);
        AbtCameraSettleMs = Math.Clamp(AbtCameraSettleMs, 0, 60_000);
        LvdsRestartSettleMs = Math.Clamp(LvdsRestartSettleMs, 0, 60_000);
        IoPollIntervalMs = Math.Clamp(IoPollIntervalMs, 50, 10_000);
        IoDebounceReads = Math.Clamp(IoDebounceReads, 1, 20);
        MaxCycleResultRows = Math.Clamp(MaxCycleResultRows, 100, 100_000);
        DutIp = ValidIpOr(DutIp, d.DutIp);
        T1P5TargetIp = ValidIpOr(T1P5TargetIp, d.T1P5TargetIp);
        T1P6TargetIp = ValidIpOr(T1P6TargetIp, d.T1P6TargetIp);
        EthProbeIntervalSec = Math.Clamp(EthProbeIntervalSec, 1, 600);
        EthProbeTimeoutMs = Math.Clamp(EthProbeTimeoutMs, 100, 30_000);
        EthPingTimeoutMs = Math.Clamp(EthPingTimeoutMs, 50, 10_000);
        TxNicOctetStart = Math.Clamp(TxNicOctetStart, 1, 249);
        VlanNicOctetStarts = string.Join(",", VlanOctetStartList());
        ScreenRefreshSec = Math.Clamp(ScreenRefreshSec, 1, 60);
    }

    private static string ValidIpOr(string? value, string fallback)
    {
        var s = (value ?? "").Trim();
        return s.Count(c => c == '.') == 3 && IPAddress.TryParse(s, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? s : fallback;
    }
}
