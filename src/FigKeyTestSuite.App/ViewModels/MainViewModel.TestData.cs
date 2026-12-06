using System.IO;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Reports;

namespace FigKeyTestSuite.App.ViewModels;

public sealed partial class MainViewModel
{
    private NonCycleLogSession? _activeRunLog;

    private string ResolveStationDut(int index)
    {
        var uiDut = index >= 0 && index < Project.Uts.DutInfos.Count
            ? Project.Uts.DutInfos[index]?.Trim() ?? ""
            : "";
        if (uiDut.Length > 0) return uiDut;
        return _bench.Station(index)?.Dut?.Trim() ?? "";
    }

    private string[] ResolveSlotDuts()
    {
        var slots = new string[TestProject.StationCount];
        for (var i = 0; i < slots.Length; i++)
            slots[i] = ResolveStationDut(i);
        return slots;
    }

    private EnvironmentReading CurrentEnvironmentReading() => CurrentEnvironmentReading(-1);

    private EnvironmentReading CurrentEnvironmentReading(int stationIndex)
    {
        var st = stationIndex >= 0 && stationIndex < Stations.Count ? Stations[stationIndex] : null;
        return new EnvironmentReading(
            EffectiveTraceTempC() ?? double.NaN,
            EffectiveTraceHumidity() ?? double.NaN,
            st?.LatestCoolingTemp ?? _latestCoolingTempC ?? double.NaN,
            st?.LatestCoolingFlow ?? _latestCoolingFlow ?? double.NaN);
    }

    private string ResolveTestName(string sequencePath, string fallback = "")
    {
        if (!string.IsNullOrWhiteSpace(Project.Uts.TestCaseName))
            return Project.Uts.TestCaseName.Trim();
        if (!string.IsNullOrWhiteSpace(fallback))
            return fallback;
        var file = Path.GetFileNameWithoutExtension(sequencePath);
        return !string.IsNullOrWhiteSpace(file)
            ? file
            : (SelectedProfile?.DisplayName ?? SelectedProfile?.Id ?? "FigKeyTest");
    }

    private NonCycleLogSession? StartNonCycleRunLog(
        IReadOnlyList<CycleStation> stations,
        string sequencePath,
        int totalRounds)
    {
        if (stations.Count == 0) return null;
        var txId = (uint)(SelectedProfile?.Diag.CanRequestId ?? 0x756);
        var rxId = (uint)(SelectedProfile?.Diag.CanResponseId ?? 0x7D6);
        try
        {
            var format = string.Equals(Project.Uts?.TestDataLayout, "CcuV17", StringComparison.OrdinalIgnoreCase)
                ? TestDataFormat.CcuV17
                : TestDataFormat.Template;
            return new NonCycleLogSession(
                TestLogDir,
                DateTime.Now,
                stations,
                ResolveSlotDuts(),
                sequencePath,
                VersionBadgeText,
                ResolveTestName(sequencePath),
                totalRounds,
                txId,
                rxId,
                CurrentEnvironmentReading,
                format,
                Path.GetFileNameWithoutExtension(sequencePath));
        }
        catch (Exception e)
        {
            Info("WARN", $"Failed to create test data log directory: {e.Message}");
            return null;
        }
    }

    // 测试结束后在后台生成的 PDF 文档日志任务（只在 UI 线程上读写）；退出程序前会等它们写完。
    private readonly List<Task> _pdfExportTasks = new();

    /// <summary>断电并结束“测试中”状态后，在后台生成 PDF 文档日志。</summary>
    private void StartBackgroundPdfExport(string? logDir)
    {
        if (string.IsNullOrWhiteSpace(logDir)) return;
        _pdfExportTasks.RemoveAll(t => t.IsCompleted);
        _pdfExportTasks.Add(AutoExportTestLogPdfAsync(logDir));
    }

    /// <summary>退出前等待后台 PDF 生成完成，最多等 <paramref name="timeout"/>。</summary>
    private async Task WaitForPdfExportsAsync(TimeSpan timeout)
    {
        _pdfExportTasks.RemoveAll(t => t.IsCompleted);
        if (_pdfExportTasks.Count == 0) return;
        RunInfoText = FigKeyTestSuite.App.Localization.Loc.T("App.WaitingPdfLog");
        var all = Task.WhenAll(_pdfExportTasks.ToArray());
        if (await Task.WhenAny(all, Task.Delay(timeout)) != all)
            Info("WARN", $"PDF test log generation did not finish within {timeout.TotalSeconds:0} s before exit; the CSV data is complete.");
    }

    /// <summary>测试结束后自动将本次日志目录内的 CSV 测试数据表格生成同格式 PDF 文档日志并归类到 PDF_Log 子目录。</summary>
    private async Task AutoExportTestLogPdfAsync(string? logDir)
    {
        if (string.IsNullOrWhiteSpace(logDir) || !Directory.Exists(logDir)) return;
        try
        {
            var files = await Task.Run(() => ReportService.ExportTestLogToPdf(logDir));
            foreach (var f in files)
                Info("INFO", "Auto-generated PDF test log: " + f);
        }
        catch (Exception e)
        {
            Info("WARN", $"Failed to auto-generate PDF test log in {logDir}: {e.Message}");
        }
    }
}
