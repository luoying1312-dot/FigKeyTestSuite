using System.Globalization;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Cycle;

/// <summary>
/// 启用 IO 测试/休眠切换、但没有加载电源脚本时使用的计划：一轮 = 测试阶段（Work=ON）+ 休眠阶段（Work=OFF），两个阶段都由 IO 信号结束。
/// 开始时总是先执行一遍准备表：IO 为测试就接着跑测试分组，IO 为休眠就接着执行休眠表（这段开头的休眠计入第 1 轮）。
/// <para>
/// 软件不设电压、不切供电线路：唤醒靠准备表（原台架工作簿的 Initial：IGON_CDCU-T、KL30-T、电源电压等），
/// 休眠靠休眠表（Sleep：关闭各功能、Sleep-T 断 IGON、停周期报文，然后重复测静态电流），与 LabVIEW 按 IO 切换测试/休眠的做法一致。
/// </para>
/// </summary>
public static class IoWorkSleepPlan
{
    public const string DefaultPrepareSheet = "Initial";
    public const string DefaultSleepSheet = "Sleep";
    public const string WorkStep = "IO-TEST";
    public const string SleepStep = "IO-SLEEP";
    public const string PlanName = "IO work/sleep";

    /// <param name="nominalVoltage">只用于显示和日志（准备表里的电源电压），软件不会按它设置电源。</param>
    public static PowerCyclePlan Create(double nominalVoltage = 0)
    {
        // 开始时 IO 为休眠：先跑一遍 Initial 再进入休眠，不空等 IO 变为测试；Seq. No. 按阶段计次，唤醒后从 1 重新计
        var plan = new PowerCyclePlan { Path = "", Name = PlanName, Sheet = "", DeclaredLines = [], EnterSignalStateAtStart = true, CountPassesPerPhase = true };
        var group = new PowerCycleGroup { Id = "IO", Repeat = 1 };
        group.Phases.Add(new PowerCyclePhase { Cycle = "IO", Step = WorkStep, Work = true, Voltage = nominalVoltage, ApplySupply = false });
        // 休眠：执行完休眠指令后连续循环采集静态电流，两次之间只按休眠表里自己的等待（如 Wait_100），不再加默认间隔
        group.Phases.Add(new PowerCyclePhase { Cycle = "IO", Step = SleepStep, Work = false, Voltage = nominalVoltage, ApplySupply = false, IntervalSec = 0 });
        plan.Groups.Add(group);
        return plan;
    }

    /// <summary>
    /// 选用的准备表或休眠表：配置里指定了就用指定的；没有指定时，原台架工作簿里有同名的辅助表（没在 TestGroup 里启用）就用它，否则为空。
    /// </summary>
    public static string ResolveSheet(TestScript script, string configured, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        if (!script.IsOriginalWorkbook) return "";
        return script.AuxSheets.Keys.FirstOrDefault(k => string.Equals(k, fallback, StringComparison.OrdinalIgnoreCase)) ?? "";
    }

    /// <summary>准备步骤里第一条电源步骤的电压（如 Initial 的 Power 14），只用于界面和日志；找不到时为 0。</summary>
    public static double NominalVoltage(IEnumerable<TestItemDefinition> prepare)
    {
        foreach (var item in prepare)
        {
            if (!string.Equals(item.Params.GetString("src_type"), "Power", StringComparison.OrdinalIgnoreCase)) continue;
            if (double.TryParse(item.Params.GetString("src_command").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var volts) &&
                double.IsFinite(volts) && volts > 0)
                return volts;
        }
        return 0;
    }
}
