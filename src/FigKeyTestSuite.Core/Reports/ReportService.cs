using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace FigKeyTestSuite.Core.Reports;

/// <summary>自动收尾后的批次结论。CSV 中的测量行不包含所有中止、缺项及收尾错误。</summary>
public sealed record TestLogOutcome(string Batch, bool Simulated, Dictionary<string, string> Stations)
{
    internal string Resolve(string station, bool hasFailure)
    {
        if (Batch is "ERROR" or "ABORT") return Batch;
        if (hasFailure) return "FAIL";
        var verdict = Stations.GetValueOrDefault(station, Batch);
        return verdict is "PASS" or "FAIL" or "PARTIAL" or "ABORT" or "ERROR" or "SKIP" or "WARN" or "N/A"
            ? verdict : "N/A";
    }
}

/// <summary>
/// 测试报告生成：PDF + Excel 双格式。
/// 文件名：[产品型号]_[MIS编号]_[日期时间].pdf / .xlsx。
/// </summary>
public static class ReportService
{
    private static readonly (string Section, string Title)[] DvSections =
    {
        ("version", "Version Checks"), ("bootcounter", "Boot Counter Deltas"), ("dtc", "DTC List"),
        ("fault", "Active Faults"), ("current", "Current Consumption"), ("voltage", "Voltage Diagnostics"), ("temperature", "Temperature Diagnostics"),
    };

    private static readonly object ExportLock = new();

    public static string GetDirectoryPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        // 隔离测试（FIGKEY_DATA_DIR）与默认运行共用统一的报告/模板日志根目录，避免分叉到不同目录
        var customDataDir = AppPaths.DataDirOverride;
        return customDataDir is not null
            ? Path.Combine(customDataDir, "Reports")
            : Path.Combine(AppPaths.DocumentsDir, "Reports");
    }

    public static string ResolveDirectory(string? configured)
    {
        var dir = GetDirectoryPath(configured);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly char[] WindowsInvalidFileNameChars =
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
        '\0', '\x01', '\x02', '\x03', '\x04', '\x05', '\x06', '\x07',
        '\x08', '\x09', '\x0A', '\x0B', '\x0C', '\x0D', '\x0E', '\x0F',
        '\x10', '\x11', '\x12', '\x13', '\x14', '\x15', '\x16', '\x17',
        '\x18', '\x19', '\x1A', '\x1B', '\x1C', '\x1D', '\x1E', '\x1F',
    };

    public static string BuildFileName(RunRecord run)
    {
        static string Clean(string? s) =>
            string.IsNullOrEmpty(s) ? "" : string.Concat(s.Split(WindowsInvalidFileNameChars)).Replace(' ', '-');
        var mis = string.IsNullOrWhiteSpace(run.Mis) ? "NOMIS" : Clean(run.Mis);
        // 多工位并行时各工位同时开始，文件名追加工位以免重名
        var station = string.IsNullOrWhiteSpace(run.Station) ? "" : "_" + Clean(run.Station);
        var cycle = run.Cycle is { } c ? $"_{c.BatchId:N}_Round{c.Round}" : "";
        var item = run.Mode == RunMode.Selected && station.Length > 0
            ? $"_{(run.Results.Count == 1 ? "SingleItem" : "SelectedItems")}_{run.RunId}"
            : "";
        return $"{Clean(run.ProductName)}_{mis}_{run.StartTime:yyyyMMdd_HHmmss}{cycle}{item}{station}";
    }

    /// <summary>导出报告并返回生成的文件路径。</summary>
    public static List<string> Export(RunRecord run, string directory, bool pdf = true, bool excel = true) =>
        Export(run, directory, pdf, excel, provisional: false);

    /// <summary>
    /// 导出报告。暂定产物使用 <c>.xlsx.pending</c> / <c>.pdf.pending</c>，不能当作最终报告。
    /// 最终文件先写到旁边的临时名，写完再替换正式路径，避免半截内容覆盖旧的 PASS。
    /// </summary>
    public static List<string> Export(RunRecord run, string directory, bool pdf, bool excel, bool provisional)
    {
        var files = new List<string>();
        if (!pdf && !excel) return files;
        Directory.CreateDirectory(directory);
        var baseName = Path.Combine(directory, BuildFileName(run));
        // 多工位并行时可能同时出报告；PDF / Excel 库的全局字体缓存不保证线程安全，这里串行生成
        lock (ExportLock)
        {
            if (excel)
                files.Add(WritePublished(baseName + ".xlsx", provisional, path => WriteExcel(run, path, provisional)));
            if (pdf)
                files.Add(WritePublished(baseName + ".pdf", provisional, path => WritePdf(run, path, provisional)));
        }
        return files;
    }

    private static string WritePublished(string finalPath, bool provisional, Action<string> write)
    {
        if (provisional)
        {
            var pending = finalPath + ".pending";
            write(pending);
            return pending;
        }

        var publishing = finalPath + ".publishing";
        write(publishing);
        try
        {
            File.Move(publishing, finalPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(publishing)) File.Delete(publishing); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return finalPath;
    }

    private static List<(string Key, string Value)> Header(RunRecord run, bool provisional = false)
    {
        var rows = new List<(string Key, string Value)>
        {
        ("Product Model", run.ProductName),
        ("Test Type", (string.IsNullOrEmpty(run.TestKind) ? "—" : run.TestKind) + (string.IsNullOrEmpty(run.Station) ? "" : $"    Station: {run.Station}")),
        ("Serial Number (MIS)", string.IsNullOrEmpty(run.Mis) ? "—" : run.Mis),
        ("Software Version", string.IsNullOrEmpty(run.SoftwareVersion) ? "—" : run.SoftwareVersion),
        ("SDK Version",string.IsNullOrEmpty(run.SdkVersion) ? "—" : run.SdkVersion),
        ("MCM6C Software Version", string.IsNullOrEmpty(run.Mcm6cVersion) ? "—" : run.Mcm6cVersion),
        ("Agent Version", string.IsNullOrEmpty(run.AgentVersion) ? "—" : run.AgentVersion),
        ("Run Mode", TestEngine.ModeName(run.Mode, run.TestKind) + (run.Cycle is null ? "" : $" · {run.Cycle}") +
                     (run.Cycle?.DurationLimit is { } limit ? $" · Duration limit {limit.TotalMinutes:0.###} min" : "") +
                     (run.Simulated ? " (simulation data)" : "")),
        ("Operator", string.IsNullOrEmpty(run.Operator) ? "—" : run.Operator),
        ("Test Time", $"{run.StartTime:yyyy-MM-dd HH:mm:ss} ~ {run.EndTime:HH:mm:ss}"),
        ("Counts", $"PASS {run.PassCount} / FAIL {run.FailCount} / WARN {run.WarnCount} / SKIP {run.SkipCount} / Total {run.TotalCount}"),
        ("Overall Result", run.Overall + (run.Aborted ? " (aborted)" : "")),
        };
        if (run.ShutdownIncomplete)
            rows.Add(("Hardware shutdown", "Incomplete. Check power supply and relay state."));
        if (run.Omitted is { Total: > 0 } omitted)
            rows.Add(("Retained details", $"{run.Results.Count} of {run.TotalCount} steps. Omitted: PASS {omitted.Pass}, FAIL {omitted.Fail}, WARN {omitted.Warn}, SKIP {omitted.Skip}. See the original test log."));
        if (run.IncompletePhases > 0 || run.MissingRequiredSteps > 0 || run.UnavailableSteps > 0)
            rows.Add(("Coverage", $"Incomplete phases: {run.IncompletePhases}, required skips: {run.MissingRequiredSteps}, unavailable steps: {run.UnavailableSteps}"));
        if (provisional)
            rows.Add(("Report Standing", "Provisional. This file is not the final report."));
        if (!string.IsNullOrEmpty(run.PersistenceError))
            rows.Add(("Result Archive", "Not saved: " + run.PersistenceError));
        return rows;
    }

    // ============================ Excel ============================

    public static void WriteExcel(RunRecord run, string path, bool provisional = false)
    {
        using var wb = new XLWorkbook();
        var red = XLColor.FromHtml("#F8D0D0");
        var green = XLColor.FromHtml("#DDF2DD");
        var amber = XLColor.FromHtml("#FCEBC5");
        var headerFill = XLColor.FromHtml("#1F3A5F");

        void StyleHeader(IXLRange range)
        {
            range.Style.Font.Bold = true;
            range.Style.Font.FontColor = XLColor.White;
            range.Style.Fill.BackgroundColor = headerFill;
            range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        void ConditionalStatus(IXLRange rows, string statusColumn)
        {
            rows.AddConditionalFormat().WhenIsTrue($"OR(${statusColumn}2=\"FAIL\",${statusColumn}2=\"ERROR\")").Fill.SetBackgroundColor(red);
            rows.AddConditionalFormat().WhenIsTrue($"OR(${statusColumn}2=\"WARN\",${statusColumn}2=\"ABORT\")").Fill.SetBackgroundColor(amber);
        }

        // 汇总
        var ws = wb.AddWorksheet("Summary");
        ws.Cell(1, 1).Value = "FigKey Test Suite — Test Report";
        ws.Range(1, 1, 1, 2).Merge().Style.Font.SetBold().Font.SetFontSize(15);
        var row = 3;
        foreach (var (k, v) in Header(run, provisional))
        {
            ws.Cell(row, 1).Value = k;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = v;
            if (k == "Overall Result") ws.Cell(row, 2).Style.Fill.BackgroundColor = run.Overall == "PASS" ? green : red;
            row++;
        }
        ws.Column(1).Width = 27;
        ws.Column(2).Width = 70;

        // 测试结果：每个测试项一行
        ws = wb.AddWorksheet("Test Results");
        string[] cols = { "No.", "Item ID", "Name", "Category", "Expected", "Actual", "Result", "Failure Reason / Details", "Time (ms)", "Start Time" };
        for (var c = 0; c < cols.Length; c++) ws.Cell(1, c + 1).Value = cols[c];
        StyleHeader(ws.Range(1, 1, 1, cols.Length));
        row = 2;
        foreach (var r in run.Results)
        {
            ws.Cell(row, 1).Value = row - 1;
            ws.Cell(row, 2).Value = r.ItemId;
            ws.Cell(row, 3).Value = r.Name;
            ws.Cell(row, 4).Value = $"{r.Category} / {r.Group}";
            ws.Cell(row, 5).Value = Truncate(string.Join("\n", r.Measurements.Where(m => m.ExpectedText.Length > 0).Select(m => $"{m.Name}: {m.ExpectedText}")));
            ws.Cell(row, 6).Value = Truncate(string.Join("\n", r.Measurements.Select(m => $"{m.Name}: {m.ValueText}")));
            ws.Cell(row, 7).Value = TestEngine.StatusText(r.Status);
            ws.Cell(row, 8).Value = Truncate(r.Message);
            ws.Cell(row, 9).Value = Math.Round(r.DurationMs);
            ws.Cell(row, 10).Value = r.StartTime.ToString("HH:mm:ss");
            row++;
        }
        if (row > 2)
        {
            var body = ws.Range(2, 1, row - 1, cols.Length);
            body.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            body.Style.Alignment.WrapText = true;
            ConditionalStatus(body, "G");
        }
        double[] widths = { 6, 14, 34, 28, 46, 46, 9, 50, 10, 10 };
        for (var c = 0; c < widths.Length; c++) ws.Column(c + 1).Width = widths[c];
        ws.SheetView.FreezeRows(1);

        // 测量明细：每个测量值一行
        ws = wb.AddWorksheet("Measurements");
        string[] mcols = { "Item ID", "Test Item", "Measurement", "Expected", "Actual", "Unit", "Result" };
        for (var c = 0; c < mcols.Length; c++) ws.Cell(1, c + 1).Value = mcols[c];
        StyleHeader(ws.Range(1, 1, 1, mcols.Length));
        row = 2;
        foreach (var r in run.Results)
        foreach (var m in r.Measurements)
        {
            ws.Cell(row, 1).Value = r.ItemId;
            ws.Cell(row, 2).Value = r.Name;
            ws.Cell(row, 3).Value = m.Name;
            ws.Cell(row, 4).Value = m.ExpectedText;
            if (m.Numeric is double d && !double.IsNaN(d) && !double.IsInfinity(d)) ws.Cell(row, 5).Value = d; else ws.Cell(row, 5).Value = m.Value;
            ws.Cell(row, 6).Value = m.Unit ?? "";
            ws.Cell(row, 7).Value = m.PassText;
            row++;
        }
        if (row > 2) ConditionalStatus(ws.Range(2, 1, row - 1, mcols.Length), "G");
        double[] mwidths = { 14, 34, 36, 30, 44, 8, 8 };
        for (var c = 0; c < mwidths.Length; c++) ws.Column(c + 1).Width = mwidths[c];
        ws.SheetView.FreezeRows(1);

        // DV/PV 分区表
        foreach (var (section, title) in DvSections)
        {
            var rows = run.Results.Where(r => r.Section == section).ToList();
            if (rows.Count == 0) continue;
            ws = wb.AddWorksheet(title.Length > 28 ? title[..28] : title);
            string[] scols = { "Item ID", "Item", "Expected / Specification", "Actual", "Result" };
            for (var c = 0; c < scols.Length; c++) ws.Cell(1, c + 1).Value = scols[c];
            StyleHeader(ws.Range(1, 1, 1, scols.Length));
            row = 2;
            foreach (var r in rows)
            foreach (var m in r.Measurements)
            {
                ws.Cell(row, 1).Value = r.ItemId;
                ws.Cell(row, 2).Value = m.Name;
                ws.Cell(row, 3).Value = m.ExpectedText;
                ws.Cell(row, 4).Value = m.ValueText;
                ws.Cell(row, 5).Value = m.PassText;
                row++;
            }
            if (row > 2) ConditionalStatus(ws.Range(2, 1, row - 1, scols.Length), "E");
            double[] swidths = { 14, 40, 30, 60, 8 };
            for (var c = 0; c < swidths.Length; c++) ws.Column(c + 1).Width = swidths[c];
            ws.SheetView.FreezeRows(1);
        }

        // 原始通信数据（UDS 请求 / 响应、Agent 命令）
        ws = wb.AddWorksheet("Raw Data");
        string[] rcols = { "Item ID", "Time", "Channel", "Request", "Response", "Time (ms)" };
        for (var c = 0; c < rcols.Length; c++) ws.Cell(1, c + 1).Value = rcols[c];
        StyleHeader(ws.Range(1, 1, 1, rcols.Length));
        row = 2;
        foreach (var r in run.Results)
        foreach (var x in r.Raw)
        {
            ws.Cell(row, 1).Value = r.ItemId;
            ws.Cell(row, 2).Value = x.Time.ToString("HH:mm:ss.fff");
            ws.Cell(row, 3).Value = x.Channel;
            ws.Cell(row, 4).Value = Truncate(x.Request);
            ws.Cell(row, 5).Value = Truncate(x.Response);
            ws.Cell(row, 6).Value = Math.Round(x.ElapsedMs, 1);
            row++;
        }
        double[] rwidths = { 14, 14, 10, 50, 100, 10 };
        for (var c = 0; c < rwidths.Length; c++) ws.Column(c + 1).Width = rwidths[c];
        ws.SheetView.FreezeRows(1);

        // ClosedXML 只接受正式的 xlsx 扩展名。先写入内存，再落到调用方给出的路径，
        // 这样暂定文件可以用 .pending，最终文件也可以先落在旁边的临时名上。
        using var buffer = new MemoryStream();
        wb.SaveAs(buffer);
        File.WriteAllBytes(path, buffer.ToArray());
    }

    private static string Truncate(string text, int max = 30000) => text.Length <= max ? text : text[..max] + " …";

    // ============================ PDF ============================

    private static bool _fontConfigured;
    private static bool _useCustomFontName;
    private const string FontName = "FigKey CJK";
    private const int MaxPdfResultRows = 5000;

    /// <summary>
    /// 中文字体解析器：PDFsharp 无法直接读取 .ttc 字体集合（微软雅黑、宋体），
    /// 这里使用系统自带的 TrueType 中文字体（等线 → 黑体 → 楷体）。
    /// </summary>
    private sealed class CjkFontResolver : IFontResolver
    {
        private static readonly string FontDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> FontCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string? Regular = FirstExisting(
            "Deng.ttf", "simhei.ttf", "simkai.ttf", "simfang.ttf",
            "NotoSansCJKsc-Regular.ttf", "NotoSansSC-Regular.ttf", "arialuni.ttf",
            "segoeui.ttf", "arial.ttf", "calibri.ttf", "tahoma.ttf");
        // 仅当常规体与对应粗体同属同一中文字体族时使用独立粗体文件；避免常规体用 simhei.ttf 时粗体误回退到无汉字的 arialbd.ttf
        private static readonly string? BoldFile = Regular is not null &&
            string.Equals(Path.GetFileName(Regular), "Deng.ttf", StringComparison.OrdinalIgnoreCase)
            ? FirstExisting("Dengb.ttf")
            : null;

        public static bool HasAnyFont => Regular is not null;

        private static string? FirstExisting(params string[] names) =>
            names.Select(n => Path.Combine(FontDir, n)).FirstOrDefault(File.Exists);

        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
        {
            if (Regular is null) return null;
            if (bold && BoldFile is not null) return new FontResolverInfo(BoldFile, false, italic);
            return new FontResolverInfo(Regular, bold, italic);     // 无粗体文件时由 PDFsharp 模拟加粗
        }

        public byte[]? GetFont(string faceName) => FontCache.GetOrAdd(faceName, static path =>
        {
            try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        });
    }

    private static void EnsureFonts()
    {
        lock (ExportLock)
        {
            if (!_fontConfigured)
            {
                _fontConfigured = true;
                if (CjkFontResolver.HasAnyFont)
                {
                    try { GlobalFontSettings.FontResolver ??= new CjkFontResolver(); }
                    catch (InvalidOperationException) { /* 已被其他代码初始化 */ }
                }
            }
            _useCustomFontName = CjkFontResolver.HasAnyFont && GlobalFontSettings.FontResolver is CjkFontResolver;
        }
    }

    public static void WritePdf(RunRecord run, string path, bool provisional = false)
    {
        EnsureFonts();
        var doc = new Document();
        doc.Info.Title = "FigKey Test Suite Test Report";
        var normal = doc.Styles[StyleNames.Normal]!;
        if (_useCustomFontName) normal.Font.Name = FontName;
        normal.Font.Size = 9;
        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = Orientation.Landscape;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(2.0);
        section.PageSetup.FooterDistance = Unit.FromCentimeter(0.8);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.Format.Font.Size = 8;
        footer.AddText(SanitizePdfText($"{run.ProductName}  {run.Mis}  —  Page "));
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        var title = section.AddParagraph("FigKey Test Suite — Test Report");
        title.Format.Font.Size = 16;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = 8;

        var okColor = new Color(0xDD, 0xF2, 0xDD);
        var failColor = new Color(0xF8, 0xD0, 0xD0);
        var warnColor = new Color(0xFC, 0xEB, 0xC5);
        var headColor = new Color(0x1F, 0x3A, 0x5F);

        Table NewTable(params double[] widthsCm)
        {
            var t = section.AddTable();
            t.Borders.Width = 0.4;
            t.Borders.Color = Colors.Gray;
            t.Format.Font.Size = 8;
            foreach (var w in widthsCm) t.AddColumn(Unit.FromCentimeter(w));
            return t;
        }

        void HeaderRow(Table t, params string[] names)
        {
            var hr = t.AddRow();
            hr.HeadingFormat = true;
            hr.Shading.Color = headColor;
            hr.Format.Font.Color = Colors.White;
            hr.Format.Font.Bold = true;
            for (var i = 0; i < names.Length; i++) hr.Cells[i].AddParagraph(SanitizePdfText(names[i]));
        }

        void Heading(string text)
        {
            var p = section.AddParagraph(SanitizePdfText(text));
            p.Format.Font.Size = 11;
            p.Format.Font.Bold = true;
            p.Format.SpaceBefore = 10;
            p.Format.SpaceAfter = 4;
            p.Format.KeepWithNext = true;
        }

        // 概要
        var info = NewTable(4.5, 21.5);
        foreach (var (k, v) in Header(run, provisional))
        {
            var r = info.AddRow();
            r.Cells[0].AddParagraph(SanitizePdfText(k)).Format.Font.Bold = true;
            r.Cells[1].AddParagraph(Wrap(v));
            if (k == "Overall Result") r.Cells[1].Shading.Color = run.Overall == "PASS" ? okColor : failColor;
        }

        var pdfResults = SelectPdfResults(run.Results, out var omittedPassCount);
        if (omittedPassCount > 0)
        {
            var note = info.AddRow();
            note.Cells[0].AddParagraph("PDF Row Limit").Format.Font.Bold = true;
            note.Cells[1].AddParagraph(Wrap($"Showing {pdfResults.Count} of {run.Results.Count} steps (all non-PASS steps retained; {omittedPassCount} intermediate PASS steps omitted for PDF size)."));
        }

        // 逐项结果
        Heading("Detailed Test Results");
        var table = NewTable(1.0, 2.6, 6.6, 2.0, 12.0, 1.8);
        HeaderRow(table, "No.", "Item ID", "Name", "Result", "Actual / Failure Reason", "Time (ms)");
        var index = 1;
        foreach (var r in pdfResults)
        {
            var tr = table.AddRow();
            tr.Cells[0].AddParagraph(index++.ToString(CultureInfo.InvariantCulture));
            tr.Cells[1].AddParagraph(Wrap(Truncate(r.ItemId ?? "", 80)));
            tr.Cells[2].AddParagraph(Wrap(Truncate(r.Name ?? "", 240)));
            tr.Cells[3].AddParagraph(TestEngine.StatusText(r.Status));
            var detail = r.Status is TestStatus.Pass
                ? string.Join("; ", r.Measurements.Take(6).Select(m => $"{m.Name}={m.ValueText}")) + (r.Measurements.Count > 6 ? " …" : "")
                : (r.Message ?? "");
            if (string.IsNullOrEmpty(detail)) detail = r.Message ?? "";
            tr.Cells[4].AddParagraph(Wrap(Truncate(detail, 600)));
            tr.Cells[5].AddParagraph(r.DurationMs.ToString("0", CultureInfo.InvariantCulture));
            tr.Cells[3].Shading.Color = r.Status switch
            {
                TestStatus.Pass => okColor,
                TestStatus.Fail or TestStatus.Error => failColor,
                _ => warnColor,
            };
        }

        // DV/PV 分区
        foreach (var (key, name) in DvSections)
        {
            var rows = pdfResults.Where(r => r.Section == key).ToList();
            if (rows.Count == 0) continue;
            Heading(name);
            var t = NewTable(2.6, 7.4, 5.5, 8.7, 1.8);
            HeaderRow(t, "Item ID", "Item", "Expected / Specification", "Actual", "Result");
            foreach (var r in rows)
            foreach (var m in r.Measurements)
            {
                var tr = t.AddRow();
                tr.Cells[0].AddParagraph(Wrap(Truncate(r.ItemId ?? "", 80)));
                tr.Cells[1].AddParagraph(Wrap(Truncate(m.Name ?? "", 200)));
                tr.Cells[2].AddParagraph(Wrap(Truncate(m.ExpectedText ?? "", 200)));
                tr.Cells[3].AddParagraph(Wrap(Truncate(m.ValueText ?? "", 300)));
                tr.Cells[4].AddParagraph(SanitizePdfText(m.PassText));
                if (m.Pass == false) tr.Shading.Color = failColor;
            }
        }

        // UDS 原始数据
        var raws = pdfResults.SelectMany(r => r.Raw.Where(x => x.Channel is "DoIP" or "DoCAN").Select(x => (r.ItemId, x))).Take(2000).ToList();
        if (raws.Count > 0)
        {
            Heading("Raw UDS Responses");
            var t = NewTable(2.6, 2.4, 6.0, 15.0);
            HeaderRow(t, "Item ID", "Time", "Request", "Response");
            foreach (var (id, x) in raws)
            {
                var tr = t.AddRow();
                tr.Cells[0].AddParagraph(Wrap(Truncate(id ?? "", 80)));
                tr.Cells[1].AddParagraph(x.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
                tr.Cells[2].AddParagraph(Wrap(Truncate(x.Request ?? "", 200)));
                tr.Cells[3].AddParagraph(Wrap(Truncate(x.Response ?? "", 900)));
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(path);
    }

    private static List<TestResult> SelectPdfResults(IReadOnlyList<TestResult> all, out int omittedPassCount)
    {
        omittedPassCount = 0;
        if (all.Count <= MaxPdfResultRows)
            return all.ToList();

        var selected = new List<TestResult>(MaxPdfResultRows);
        var nonPassIndices = new HashSet<int>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Status != TestStatus.Pass)
                nonPassIndices.Add(i);
        }

        if (nonPassIndices.Count >= MaxPdfResultRows)
        {
            for (var i = 0; i < all.Count && selected.Count < MaxPdfResultRows; i++)
            {
                if (nonPassIndices.Contains(i)) selected.Add(all[i]);
            }
            omittedPassCount = all.Count - selected.Count;
            return selected;
        }

        var passBudget = MaxPdfResultRows - nonPassIndices.Count;
        var headBudget = passBudget / 2;
        var tailBudget = passBudget - headBudget;
        var keptPassIndices = new HashSet<int>();
        for (var i = 0; i < all.Count && keptPassIndices.Count < headBudget; i++)
        {
            if (!nonPassIndices.Contains(i)) keptPassIndices.Add(i);
        }
        var tailKept = 0;
        for (var i = all.Count - 1; i >= 0 && tailKept < tailBudget; i--)
        {
            if (!nonPassIndices.Contains(i) && keptPassIndices.Add(i)) tailKept++;
        }
        for (var i = 0; i < all.Count; i++)
        {
            if (nonPassIndices.Contains(i) || keptPassIndices.Contains(i))
                selected.Add(all[i]);
        }
        omittedPassCount = all.Count - selected.Count;
        return selected;
    }

    /// <summary>过滤 PDF 不安全的控制字符并规范化换行。</summary>
    private static string SanitizePdfText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var needsClean = false;
        foreach (var ch in text)
        {
            if ((ch < 0x20 && ch != '\n' && ch != '\r' && ch != '\t') || ch == 0x7F || ch == '\r')
            {
                needsClean = true;
                break;
            }
        }
        if (!needsClean) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\t') { sb.Append(' '); continue; }
            if (ch < 0x20 && ch != '\n') continue;
            if (ch == 0x7F) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>在长串连接符或超长连续段处插入软换行点，既保证窄表格不溢出，也避免逐字切碎中文影响检索与复制。</summary>
    private static string Wrap(string? rawText)
    {
        var text = SanitizePdfText(rawText);
        if (text.Length < 12) return text;
        var sb = new StringBuilder(text.Length + text.Length / 8);
        var run = 0;
        var cjkRun = 0;
        foreach (var ch in text)
        {
            sb.Append(ch);
            if (char.IsWhiteSpace(ch)) { run = 0; cjkRun = 0; continue; }
            run++;
            if (ch > 0x2E80) cjkRun++;
            if ((ch is '_' or ';' or ',' or '/' or '=' or '-' && run >= 6) || cjkRun >= 8 || run >= 24)
            {
                sb.Append('\u200B');
                run = 0;
                cjkRun = 0;
            }
        }
        return sb.ToString();
    }

    // ============================ 从测试日志目录解析与导出 PDF ============================

    private static readonly Regex ModuleFileRegex = new(@"Module\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 从一次测试生成的日志目录（含 *_Info.txt 与 Module*_Data.csv / *_Fail.csv）还原各工位的运行记录，
    /// 兼容 Template、CcuV17 与 FigKey 三种日志目录格式。
    /// </summary>
    public static List<RunRecord> LoadRunsFromTestLogDirectory(string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
            throw new DirectoryNotFoundException($"Test log directory not found: {logDirectory}");

        var infoFile = Directory.EnumerateFiles(logDirectory, "*_Info.txt", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var dataFiles = Directory.EnumerateFiles(logDirectory, "*_Data.csv", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var failFiles = Directory.EnumerateFiles(logDirectory, "*_Fail.csv", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (infoFile is null && dataFiles.Count == 0 && failFiles.Count == 0)
            throw new InvalidOperationException($"No test log files (*_Info.txt / *_Data.csv / *_Fail.csv) found in: {logDirectory}");

        var testName = "";
        var sequencePath = "";
        var sysVersion = "";
        var totalRounds = 1;
        var startTime = Directory.GetCreationTime(logDirectory);
        var endTime = Directory.GetLastWriteTime(logDirectory);
        var slotDuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (infoFile is not null)
        {
            foreach (var rawLine in ReadLogLines(infoFile))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("Test Config Path:", StringComparison.OrdinalIgnoreCase))
                    sequencePath = line["Test Config Path:".Length..].Trim();
                else if (line.StartsWith("Sys.Version:", StringComparison.OrdinalIgnoreCase))
                    sysVersion = line["Sys.Version:".Length..].Trim();
                else if (line.StartsWith("Test Name:", StringComparison.OrdinalIgnoreCase))
                    testName = line["Test Name:".Length..].Trim().TrimEnd('_');
                else if (line.StartsWith("Test Total Cycle NO.:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(line["Test Total Cycle NO.:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRounds) && parsedRounds >= 1)
                        totalRounds = parsedRounds;
                }
                else if (line.StartsWith("Test Start:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLogDateTime(line["Test Start:".Length..].Trim(), out var parsedStart))
                        startTime = parsedStart;
                }
                else if (line.StartsWith("Test Stop:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLogDateTime(line["Test Stop:".Length..].Trim(), out var parsedEnd))
                        endTime = parsedEnd;
                }
                else if (line.StartsWith("Module", StringComparison.OrdinalIgnoreCase))
                {
                    var underscore = line.IndexOf('_');
                    if (underscore > 6)
                    {
                        var modKey = line[..underscore].Trim();
                        var dut = line[(underscore + 1)..].Trim();
                        if (dut.Length > 0 && !dut.Contains(",DUT:", StringComparison.OrdinalIgnoreCase))
                            slotDuts[modKey] = dut;
                    }
                    var dutTagIdx = line.IndexOf(",DUT:", StringComparison.OrdinalIgnoreCase);
                    if (dutTagIdx > 0)
                    {
                        var m = ModuleFileRegex.Match(line[..dutTagIdx]);
                        if (m.Success)
                            slotDuts[$"Module{m.Groups[1].Value}"] = line[(dutTagIdx + 5)..].Trim();
                    }
                }
            }
        }

        var productName = !string.IsNullOrWhiteSpace(testName)
            ? testName
            : !string.IsNullOrWhiteSpace(sequencePath)
                ? Path.GetFileNameWithoutExtension(sequencePath)
                : Path.GetFileName(logDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(productName)) productName = "TestLog";

        var outcome = ReadOutcome(logDirectory);
        var batchId = Guid.NewGuid();
        var runs = new List<RunRecord>();
        var csvSources = dataFiles.Count > 0 ? dataFiles : failFiles;

        foreach (var csvFile in csvSources)
        {
            var fileName = Path.GetFileName(csvFile);
            var modMatch = ModuleFileRegex.Match(fileName);
            var stationTag = modMatch.Success ? $"Module{modMatch.Groups[1].Value}" : "";
            var results = new List<TestResult>();
            var detectedDut = "";
            var maxRound = 1;
            DateTime? firstRowTime = null;
            DateTime? lastRowTime = null;
            var seqIndex = 0;

            foreach (var rawLine in ReadLogLines(csvFile))
            {
                var line = rawLine.TrimStart('\t', ' ');
                if (string.IsNullOrWhiteSpace(line)) continue;
                var cols = line.Split(',');
                if (cols.Length < 10) continue;
                if (cols[0].Trim().Equals("Time", StringComparison.OrdinalIgnoreCase)) continue;

                seqIndex++;
                var rowTime = TryParseLogDateTime(cols[0].Trim(), out var dt) ? dt : startTime;
                firstRowTime ??= rowTime;
                lastRowTime = rowTime;

                var moduleCol = cols.Length > 5 ? cols[5].Trim() : "";
                if (seqIndex == 1 && ModuleFileRegex.Match(moduleCol) is { Success: true } rowModule)
                    stationTag = $"Module{rowModule.Groups[1].Value}";
                else if (stationTag.Length == 0 && moduleCol.Length > 0) stationTag = moduleCol;
                var dutCol = cols.Length > 6 ? cols[6].Trim() : "";
                if (detectedDut.Length == 0 && dutCol.Length > 0) detectedDut = dutCol;
                if (cols.Length > 7 && int.TryParse(cols[7].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rNo) && rNo > maxRound)
                    maxRound = rNo;

                var function = cols.Length > 8 ? cols[8].Trim() : "";
                var stepName = cols.Length > 9 ? cols[9].Trim() : "";
                var dataVal = cols.Length > 10 ? cols[10].Trim() : "";
                var minText = cols.Length > 11 ? cols[11].Trim() : "";
                var maxText = cols.Length > 12 ? cols[12].Trim() : "";
                var unit = cols.Length > 13 ? cols[13].Trim() : "";
                var resultWord = cols.Length > 14 ? cols[14].Trim() : "";

                var status = ParseLogResultStatus(resultWord);
                double? numericVal = double.TryParse(dataVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num) ? num : null;
                double? minVal = double.TryParse(minText, NumberStyles.Float, CultureInfo.InvariantCulture, out var mn) && double.IsFinite(mn) ? mn : null;
                double? maxVal = double.TryParse(maxText, NumberStyles.Float, CultureInfo.InvariantCulture, out var mx) && double.IsFinite(mx) ? mx : null;
                var expected = minVal is null && maxVal is null
                    ? (!string.IsNullOrEmpty(minText) ? minText : maxText)
                    : null;
                bool? measPass = status switch
                {
                    TestStatus.Pass => true,
                    TestStatus.Fail or TestStatus.Error => false,
                    _ => null,
                };

                var itemResult = new TestResult
                {
                    ItemId = $"L{seqIndex:D4}",
                    Name = stepName.Length > 0 ? stepName : (function.Length > 0 ? function : $"Step {seqIndex}"),
                    Category = TestCategory.DV,
                    Group = function,
                    Status = status,
                    Message = status is TestStatus.Fail or TestStatus.Error or TestStatus.Aborted ? dataVal : "",
                    StartTime = rowTime,
                };
                itemResult.Measurements.Add(new Measurement
                {
                    Name = itemResult.Name,
                    Value = dataVal,
                    Numeric = numericVal,
                    Min = minVal,
                    Max = maxVal,
                    Expected = expected,
                    Unit = unit,
                    Pass = measPass,
                });
                results.Add(itemResult);
            }

            if (results.Count == 0) continue;
            var mis = detectedDut.Length > 0
                ? detectedDut
                : (stationTag.Length > 0 && slotDuts.TryGetValue(stationTag, out var mappedDut) ? mappedDut : "");
            var runStart = firstRowTime ?? startTime;
            var runEnd = lastRowTime is { } lr && lr >= runStart ? lr : (endTime >= runStart ? endTime : runStart);
            var aborted = outcome?.Batch == "ABORT" || results.Any(r => r.Status == TestStatus.Aborted);
            runs.Add(new RunRecord
            {
                ProductId = productName,
                ProductName = productName,
                Mode = RunMode.DvPvAuto,
                Cycle = new TestCycle(batchId, maxRound, Math.Max(totalRounds, maxRound)),
                TestKind = nameof(TestKind.DV),
                Station = stationTag,
                Simulated = outcome?.Simulated ?? false,
                LogVerdict = outcome?.Resolve(stationTag, results.Any(r => r.Status is TestStatus.Fail or TestStatus.Error)),
                Mis = mis,
                SoftwareVersion = sysVersion,
                StartTime = runStart,
                EndTime = runEnd,
                Aborted = aborted,
                Results = results,
            });
        }

        if (runs.Count == 0)
        {
            runs.Add(new RunRecord
            {
                ProductId = productName,
                ProductName = productName,
                Mode = RunMode.DvPvAuto,
                Cycle = new TestCycle(batchId, 1, totalRounds),
                Simulated = outcome?.Simulated ?? false,
                Aborted = outcome?.Batch == "ABORT",
                LogVerdict = outcome?.Resolve("", false),
                TestKind = nameof(TestKind.DV),
                SoftwareVersion = sysVersion,
                StartTime = startTime,
                EndTime = endTime >= startTime ? endTime : startTime,
            });
        }
        return runs;
    }

    /// <summary>自动生成的同格式 PDF 文档日志默认归类子目录名。</summary>
    public const string TestLogPdfFolderName = "PDF_Log";

    private const string OutcomeFile = "TestLogOutcome.json";
    private static TestLogOutcome? ReadOutcome(string directory)
    {
        var path = Path.Combine(directory, OutcomeFile);
        if (!File.Exists(path)) return null;
        var value = JsonSerializer.Deserialize<TestLogOutcome>(File.ReadAllText(path));
        return value is { Stations: not null } && !string.IsNullOrWhiteSpace(value.Batch)
            ? value : throw new InvalidDataException($"Invalid test log outcome: {path}");
    }

    /// <summary>
    /// 从测试日志目录读取每个工位的 CSV 表格（*_Data.csv，若无则回退 *_Fail.csv）与 *_Info.txt，
    /// 生成与 CSV 表格 15 列格式一致的 PDF 文档日志。
    /// 未指定 <paramref name="outputDirectory"/> 时默认归类输出到 <paramref name="logDirectory"/> 下的 <see cref="TestLogPdfFolderName"/> 子目录。
    /// </summary>
    public static List<string> ExportTestLogToPdf(string logDirectory, string? outputDirectory = null, TestLogOutcome? outcome = null)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
            throw new DirectoryNotFoundException($"Test log directory not found: {logDirectory}");

        var infoFile = Directory.EnumerateFiles(logDirectory, "*_Info.txt", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var dataFiles = Directory.EnumerateFiles(logDirectory, "*_Data.csv", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var failFiles = Directory.EnumerateFiles(logDirectory, "*_Fail.csv", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (infoFile is null && dataFiles.Count == 0 && failFiles.Count == 0)
            throw new InvalidOperationException($"No test log files (*_Info.txt / *_Data.csv / *_Fail.csv) found in: {logDirectory}");

        var meta = ParseTestLogInfo(infoFile, logDirectory);
        var targetDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(logDirectory, TestLogPdfFolderName)
            : outputDirectory.Trim();
        Directory.CreateDirectory(targetDir);

        var csvSources = dataFiles.Count > 0 ? dataFiles : failFiles;
        var exported = new List<string>(Math.Max(1, csvSources.Count));

        lock (ExportLock)
        {
            if (outcome is not null)
            {
                // 将共同中止和收尾错误写进每个工位的最终判定，保留原始 CSV 中的步骤状态。
                var final = outcome;
                outcome = final with { Stations = final.Stations.Keys.ToDictionary(key => key, key => final.Resolve(key, false)) };
                WritePublished(Path.Combine(logDirectory, OutcomeFile), false,
                    path => File.WriteAllText(path, JsonSerializer.Serialize(outcome)));
            }
            else
                outcome = ReadOutcome(logDirectory);
            foreach (var csvFile in csvSources)
            {
                // 优先用测试过程中累计的测试项汇总（含继电器、等待与 CAN 报文）；旧日志没有汇总文件时退回读 CSV
                var summaryPath = StepSummaryFile.PathFor(csvFile);
                var parsed = StepSummaryFile.TryLoad(summaryPath) ?? ParseCsvLogSummary(csvFile);
                if (parsed.TotalRows == 0) continue;

                var pdfName = Path.GetFileNameWithoutExtension(csvFile) + ".pdf";
                var pdfPath = Path.Combine(targetDir, pdfName);
                exported.Add(WritePublished(pdfPath, provisional: false,
                    path => WriteTestLogTablePdf(meta, Path.GetFileName(csvFile), parsed, path, outcome)));
                StepSummaryFile.DeleteQuietly(summaryPath);   // 中间数据，PDF 生成成功后不再保留
            }

            if (exported.Count == 0)
            {
                // 所有 CSV 均为空行（如提前中止）时仍输出一份含表头与测试概要的 PDF
                var fallbackSource = csvSources.FirstOrDefault();
                var parsed = fallbackSource is not null
                    ? StepSummaryFile.TryLoad(StepSummaryFile.PathFor(fallbackSource)) ?? ParseCsvLogSummary(fallbackSource)
                    : new StepSummaryFile();
                var pdfName = fallbackSource is not null
                    ? Path.GetFileNameWithoutExtension(fallbackSource) + ".pdf"
                    : $"{SanitizeFilePart(meta.ProductName)}_TestLog.pdf";
                var pdfPath = Path.Combine(targetDir, pdfName);
                exported.Add(WritePublished(pdfPath, provisional: false,
                    path => WriteTestLogTablePdf(meta, fallbackSource is not null ? Path.GetFileName(fallbackSource) : pdfName, parsed, path, outcome)));
            }
        }

        return exported;
    }

    private sealed record TestLogInfoMeta(
        string ProductName,
        string SequencePath,
        string SysVersion,
        int TotalRounds,
        DateTime StartTime,
        DateTime EndTime,
        Dictionary<string, string> SlotDuts);

    private static string SanitizeFilePart(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "TestLog";
        var cleaned = string.Concat(text.Trim().Split(WindowsInvalidFileNameChars)).Replace(' ', '-');
        return cleaned.Length > 0 ? cleaned : "TestLog";
    }

    private static TestLogInfoMeta ParseTestLogInfo(string? infoFile, string logDirectory)
    {
        var testName = "";
        var sequencePath = "";
        var sysVersion = "";
        var totalRounds = 1;
        var startTime = Directory.GetCreationTime(logDirectory);
        var endTime = Directory.GetLastWriteTime(logDirectory);
        var slotDuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (infoFile is not null)
        {
            foreach (var rawLine in ReadLogLines(infoFile))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("Test Config Path:", StringComparison.OrdinalIgnoreCase))
                    sequencePath = line["Test Config Path:".Length..].Trim();
                else if (line.StartsWith("Sys.Version:", StringComparison.OrdinalIgnoreCase))
                    sysVersion = line["Sys.Version:".Length..].Trim();
                else if (line.StartsWith("Test Name:", StringComparison.OrdinalIgnoreCase))
                    testName = line["Test Name:".Length..].Trim().TrimEnd('_');
                else if (line.StartsWith("Test Total Cycle NO.:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(line["Test Total Cycle NO.:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRounds) && parsedRounds >= 1)
                        totalRounds = parsedRounds;
                }
                else if (line.StartsWith("Test Start:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLogDateTime(line["Test Start:".Length..].Trim(), out var parsedStart))
                        startTime = parsedStart;
                }
                else if (line.StartsWith("Test Stop:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLogDateTime(line["Test Stop:".Length..].Trim(), out var parsedEnd))
                        endTime = parsedEnd;
                }
                else if (line.StartsWith("Module", StringComparison.OrdinalIgnoreCase))
                {
                    var underscore = line.IndexOf('_');
                    if (underscore > 6)
                    {
                        var modKey = line[..underscore].Trim();
                        var dut = line[(underscore + 1)..].Trim();
                        if (dut.Length > 0 && !dut.Contains(",DUT:", StringComparison.OrdinalIgnoreCase))
                            slotDuts[modKey] = dut;
                    }
                    var dutTagIdx = line.IndexOf(",DUT:", StringComparison.OrdinalIgnoreCase);
                    if (dutTagIdx > 0)
                    {
                        var m = ModuleFileRegex.Match(line[..dutTagIdx]);
                        if (m.Success)
                            slotDuts[$"Module{m.Groups[1].Value}"] = line[(dutTagIdx + 5)..].Trim();
                    }
                }
            }
        }

        var productName = !string.IsNullOrWhiteSpace(testName)
            ? testName
            : !string.IsNullOrWhiteSpace(sequencePath)
                ? Path.GetFileNameWithoutExtension(sequencePath)
                : Path.GetFileName(logDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(productName)) productName = "TestLog";

        return new TestLogInfoMeta(productName, sequencePath, sysVersion, totalRounds, startTime, endTime, slotDuts);
    }

    /// <summary>逐行读取 CSV 数据行（跳过表头与空行），每行规范为 15 列。</summary>
    private static IEnumerable<string[]> ReadCsvLogRows(string csvFile)
    {
        var headerSeen = false;
        foreach (var rawLine in ReadLogLines(csvFile))
        {
            var line = rawLine.TrimStart('\t', ' ');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cols = line.Split(',');
            if (!headerSeen && cols.Length > 0 && cols[0].Trim().Equals("Time", StringComparison.OrdinalIgnoreCase))
            {
                headerSeen = true;
                continue;
            }
            if (cols.Length < 10) continue;

            var normalized = new string[15];
            for (var i = 0; i < normalized.Length; i++)
                normalized[i] = i < cols.Length ? cols[i].Trim() : "";
            yield return normalized;
        }
    }

    /// <summary>
    /// 旧日志（没有测试项汇总文件）的退路：一遍流式读取 CSV，按测试项（功能组 + 步骤编号 + 上下限 + 单位）
    /// 累计测试次数与 PASS / FAIL 次数。CSV 不含指令 / 响应，CCU 格式也不含继电器等仅记录的步骤。
    /// </summary>
    private static StepSummaryFile ParseCsvLogSummary(string csvFile)
    {
        var steps = new List<StepSummaryEntry>();
        var index = new Dictionary<(string, string, string, string, string), StepSummaryEntry>();
        int total = 0, pass = 0, fail = 0, other = 0, rounds = 0;
        string firstStation = "", firstDut = "";
        foreach (var row in ReadCsvLogRows(csvFile))
        {
            total++;
            if (total == 1) firstStation = row[5];
            if (firstDut.Length == 0 && !string.IsNullOrWhiteSpace(row[6])) firstDut = row[6];
            if (int.TryParse(row[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var round) && round > rounds)
                rounds = round;

            var key = (row[8], row[9], row[11], row[12], row[13]);
            if (!index.TryGetValue(key, out var stat))
            {
                stat = new StepSummaryEntry { Function = row[8], StepNo = row[9], LimitMin = row[11], LimitMax = row[12], Unit = row[13] };
                index[key] = stat;
                steps.Add(stat);
            }
            stat.Tested++;
            switch (ParseLogResultStatus(row[14]))
            {
                case TestStatus.Pass:
                    pass++;
                    stat.Pass++;
                    break;
                case TestStatus.Fail or TestStatus.Error:
                    fail++;
                    stat.Fail++;
                    if (stat.FirstFailTime.Length == 0)
                    {
                        stat.FirstFailTime = row[0];
                        stat.FirstFailRound = row[7];
                    }
                    stat.LastFailData = row[10];
                    break;
                default:
                    other++;
                    stat.Other++;
                    break;
            }
        }
        return new StepSummaryFile
        {
            Steps = steps, TotalRows = total, PassCount = pass, FailCount = fail, OtherCount = other,
            Rounds = rounds, FirstStation = firstStation, FirstDut = firstDut,
        };
    }

    /// <summary>
    /// 输出按测试项汇总的 PDF 文档日志（A4 横向）：每个测试项一行，列出指令 / 响应报文、测试次数、
    /// PASS / FAIL 次数、首次失败时间与轮次、最近一次失败的实测值。逐行明细保留在 CSV 中。
    /// </summary>
    private static void WriteTestLogTablePdf(TestLogInfoMeta meta, string sourceFileName, StepSummaryFile tableData, string path, TestLogOutcome? outcome)
    {
        EnsureFonts();
        var doc = new Document();
        doc.Info.Title = $"Test Log — {meta.ProductName}";
        var normal = doc.Styles[StyleNames.Normal]!;
        if (_useCustomFontName) normal.Font.Name = FontName;
        normal.Font.Size = 7.5;

        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = Orientation.Landscape;
        // A4 横向宽 29.7 cm，左右各留 0.8 cm → 可用宽度 28.1 cm
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(0.8);
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.0);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(1.4);
        section.PageSetup.FooterDistance = Unit.FromCentimeter(0.5);

        var modMatch = ModuleFileRegex.Match(tableData.FirstStation);
        if (!modMatch.Success) modMatch = ModuleFileRegex.Match(sourceFileName);
        var stationTag = modMatch.Success ? $"Module{modMatch.Groups[1].Value}" : "";
        if (stationTag.Length == 0 && tableData.TotalRows > 0)
            stationTag = tableData.FirstStation;
        var dutNo = tableData.FirstDut.Length > 0
            ? tableData.FirstDut
            : stationTag.Length > 0 && meta.SlotDuts.TryGetValue(stationTag, out var mapped) ? mapped : "—";
        if (string.IsNullOrWhiteSpace(dutNo)) dutNo = "—";

        // 统计按整份 CSV 的全部记录计算
        var passCount = tableData.PassCount;
        var failCount = tableData.FailCount;
        var warnCount = tableData.OtherCount;
        var totalRows = tableData.TotalRows;
        var overall = outcome?.Resolve(stationTag, failCount > 0)
            ?? (failCount > 0 ? "FAIL" : passCount > 0 ? "PASS" : totalRows == 0 ? "N/A" : "WARN");

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.Format.Font.Size = 7.5;
        footer.AddText(SanitizePdfText($"{meta.ProductName}  {stationTag}  DUT:{dutNo}  —  Page "));
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        var title = section.AddParagraph(SanitizePdfText($"{meta.ProductName} — Test Item Summary ({sourceFileName})"));
        title.Format.Font.Size = 12;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = 4;

        var okColor = new Color(0xDD, 0xF2, 0xDD);
        var failColor = new Color(0xF8, 0xD0, 0xD0);
        var warnColor = new Color(0xFC, 0xEB, 0xC5);
        var headColor = new Color(0x1F, 0x3A, 0x5F);
        var stripeColor = new Color(0xF7, 0xF9, 0xFC);

        // 紧凑概要表（总宽 28.1 cm）
        var infoTable = section.AddTable();
        infoTable.Borders.Width = 0.35;
        infoTable.Borders.Color = Colors.Gray;
        infoTable.Format.Font.Size = 7.5;
        infoTable.AddColumn(Unit.FromCentimeter(3.2));
        infoTable.AddColumn(Unit.FromCentimeter(10.85));
        infoTable.AddColumn(Unit.FromCentimeter(3.2));
        infoTable.AddColumn(Unit.FromCentimeter(10.85));

        void AddInfoPair(string k1, string v1, string k2, string v2, Color? v2Bg = null)
        {
            var r = infoTable.AddRow();
            r.Cells[0].AddParagraph(SanitizePdfText(k1)).Format.Font.Bold = true;
            r.Cells[1].AddParagraph(Wrap(v1));
            r.Cells[2].AddParagraph(SanitizePdfText(k2)).Format.Font.Bold = true;
            r.Cells[3].AddParagraph(Wrap(v2));
            if (v2Bg is { } bg) r.Cells[3].Shading.Color = bg;
        }

        AddInfoPair(
            "Test Name", meta.ProductName,
            "Overall Result", overall,
            overall == "PASS" ? okColor : overall is "FAIL" or "ERROR" ? failColor : warnColor);
        if (outcome is not null)
            AddInfoPair("Data source", outcome.Simulated ? "SIMULATION" : "Hardware",
                "Batch result", outcome.Batch, outcome.Batch == "PASS" ? okColor : outcome.Batch is "FAIL" or "ERROR" ? failColor : warnColor);
        AddInfoPair(
            "Module / DUT", $"{(stationTag.Length > 0 ? stationTag : "—")} / {dutNo}",
            "Records", $"PASS {passCount} / FAIL {failCount} / OTHER {warnCount} / Total {totalRows}");
        var failingItems = tableData.Steps.Count(s => s.Fail > 0);
        AddInfoPair(
            "Test Time", $"{meta.StartTime:yyyy-MM-dd HH:mm:ss} ~ {meta.EndTime:yyyy-MM-dd HH:mm:ss}",
            "Test Items", $"{tableData.Steps.Count} items  ·  {failingItems} with FAIL",
            failingItems > 0 ? failColor : okColor);
        AddInfoPair(
            "Sys.Version", string.IsNullOrWhiteSpace(meta.SysVersion) ? "—" : meta.SysVersion,
            "Cycles", $"Executed {tableData.Rounds}  /  Planned {meta.TotalRounds}");
        if (!string.IsNullOrWhiteSpace(meta.SequencePath))
        {
            var r = infoTable.AddRow();
            r.Cells[0].AddParagraph("Test Config Path").Format.Font.Bold = true;
            r.Cells[1].MergeRight = 2;
            r.Cells[1].AddParagraph(Wrap(meta.SequencePath));
        }

        {
            var note = infoTable.AddRow();
            note.Cells[0].AddParagraph("Note").Format.Font.Bold = true;
            note.Cells[1].MergeRight = 2;
            note.Cells[1].AddParagraph(Wrap(
                "One row per test item, including relay, wait and CAN message steps: how many times it was tested and how many times it passed / failed. " +
                "Command / Response / Data show the latest values. The per-record detail is in the CSV file and the CAN logs."));
        }

        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 4;
        spacer.Format.SpaceAfter = 2;

        // 按测试项汇总表（总宽 28.1 cm）
        string[] headers =
        [
            "No.", "Function", "Step No.", "Command", "Response", "Data\n(latest)", "Limit.Min", "Limit.Max", "Unit",
            "Tested", "PASS", "FAIL", "Record\n/ Other", "First FAIL\n(Time / Round)", "Last FAIL Data",
        ];
        double[] colWidthsCm = [0.7, 1.7, 4.4, 3.6, 3.6, 2.2, 1.4, 1.4, 0.9, 1.0, 1.0, 1.0, 1.0, 2.0, 2.2];

        var grid = section.AddTable();
        grid.Borders.Width = 0.35;
        grid.Borders.Color = Colors.Gray;
        grid.Format.Font.Size = 6.5;
        grid.LeftPadding = Unit.FromPoint(2.5);
        grid.RightPadding = Unit.FromPoint(2.5);
        grid.TopPadding = Unit.FromPoint(2.0);
        grid.BottomPadding = Unit.FromPoint(2.0);
        foreach (var w in colWidthsCm)
            grid.AddColumn(Unit.FromCentimeter(w));

        var hr = grid.AddRow();
        hr.HeadingFormat = true;
        hr.Shading.Color = headColor;
        hr.Format.Font.Color = Colors.White;
        hr.Format.Font.Bold = true;
        for (var c = 0; c < headers.Length; c++)
            hr.Cells[c].AddParagraph(SanitizePdfText(headers[c]));

        for (var i = 0; i < tableData.Steps.Count; i++)
        {
            var s = tableData.Steps[i];
            var tr = grid.AddRow();
            if (i % 2 == 1)
                tr.Shading.Color = stripeColor;

            string[] values =
            [
                (i + 1).ToString(CultureInfo.InvariantCulture),
                s.Function,
                Truncate(s.StepNo, 300),
                // 长报文只显示前 120 个字符，完整报文在 CAN / UDS 日志里
                Truncate(s.Command, 120),
                Truncate(s.Response, 120),
                Truncate(s.LastData, 200),
                s.LimitMin,
                s.LimitMax,
                s.Unit,
                s.Tested.ToString(CultureInfo.InvariantCulture),
                s.Pass.ToString(CultureInfo.InvariantCulture),
                s.Fail.ToString(CultureInfo.InvariantCulture),
                s.Other.ToString(CultureInfo.InvariantCulture),
                s.Fail > 0 ? $"{s.FirstFailTime} / {s.FirstFailRound}" : "—",
                s.Fail > 0 ? Truncate(s.LastFailData, 200) : "—",
            ];
            for (var c = 0; c < values.Length; c++)
            {
                var p = tr.Cells[c].AddParagraph(Wrap(values[c]));
                if (c is 0 or >= 9 and <= 12) p.Format.Alignment = ParagraphAlignment.Center;
            }

            // FAIL 列：有失败标红，有通过标绿；只有记录的步骤（继电器、等待等）不着色
            const int failCol = 11;
            if (s.Fail > 0 || s.Pass > 0)
                tr.Cells[failCol].Shading.Color = s.Fail > 0 ? failColor : okColor;
            if (s.Fail > 0)
            {
                tr.Cells[failCol].Format.Font.Bold = true;
                tr.Cells[14].Shading.Color = failColor;
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(path);
    }

    /// <summary>流式逐行读取日志文件（带 UTF-8 BOM 按 UTF-8，否则按 GBK），不把整个文件读进内存。</summary>
    private static IEnumerable<string> ReadLogLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bom = new byte[3];
        var read = 0;
        while (read < 3 && fs.Read(bom, read, 3 - read) is var n && n > 0) read += n;
        var utf8 = read == 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF;
        fs.Position = utf8 ? 3 : 0;
        using var reader = new StreamReader(fs, utf8 ? new UTF8Encoding(false) : FigKeyLog.Gbk, detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    private static TestStatus ParseLogResultStatus(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TestStatus.Pass;
        return value.Trim().ToUpperInvariant() switch
        {
            "PASS" => TestStatus.Pass,
            "FAIL" => TestStatus.Fail,
            "ERROR" => TestStatus.Error,
            "ABORT" or "ABORTED" => TestStatus.Aborted,
            "SKIP" or "SKIPPED" => TestStatus.Skipped,
            "WARN" or "WARNING" => TestStatus.Warn,
            "NOTRUN" or "NOT RUN" => TestStatus.NotRun,
            "RECORD" => TestStatus.Pass,
            _ => TestStatus.Pass,
        };
    }

    private static bool TryParseLogDateTime(string text, out DateTime dt)
    {
        string[] formats =
        {
            "yy/MM/dd HH:mm:ss.fff",
            "yy/MM/dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy/M/d HH:mm:ss",
            "yyyy/MM/dd HH:mm:ss",
        };
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            return true;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt);
    }
}
