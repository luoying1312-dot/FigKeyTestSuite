using System.Security.Cryptography;
using FigKeyTestSuite.Core.Cycle;
using FigKeyTestSuite.Core.Engine;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>
/// 测试数据目录里的脚本快照：现场会在两次运行之间直接改同一个脚本文件的限值，
/// 只记路径无法追溯当时用的是哪一版，所以开测时把脚本原样复制一份并记录 SHA-256。
/// </summary>
public sealed class ScriptSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fk-script-snapshot-" + Guid.NewGuid().ToString("N"));

    public ScriptSnapshotTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private FigKeyLog NewLog(out CycleStation[] stations)
    {
        stations = [new CycleStation(0, "DUT1", new DeviceHub()), new CycleStation(1, "DUT2", new DeviceHub())];
        return new FigKeyLog(Path.Combine(_root, "TestLog"), DateTime.Now, stations, TestDataFormat.Template,
            enableCanLog: false, enableTdms: false);
    }

    [Fact]
    public void Snapshot_keeps_the_bytes_used_at_start_and_records_hash_without_changing_template_files()
    {
        byte[] original = [1, 2, 3, 4, 5];
        var script = Path.Combine(_root, "CEA2.0_FCT_14V.xlsx");
        File.WriteAllBytes(script, original);
        var missing = Path.Combine(_root, "missing.xlsx");

        string summary;
        string dir;
        string[] topLevelBefore;
        using (var log = NewLog(out var stations))
        {
            log.WriteInfoHeader(script, "", "V1.1.0", "FCT", stations, 1, DateTime.Now);
            topLevelBefore = Directory.GetFiles(log.Directory).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
            summary = log.ArchiveScriptSnapshot(script, "", missing);
            dir = log.Directory;
            // Info / Fail / Data 顶层文件按客户模板固定，快照只能放在子目录里
            Assert.Equal(topLevelBefore, Directory.GetFiles(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        }

        // 开测后脚本被改，快照仍是开测时的内容
        File.WriteAllBytes(script, [9, 9]);
        var folder = Path.Combine(dir, FigKeyLog.ScriptSnapshotFolderName);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(folder, "CEA2.0_FCT_14V.xlsx")));

        var sha = Convert.ToHexString(SHA256.HashData(original));
        var trace = File.ReadAllText(Path.Combine(folder, FigKeyLog.ScriptTraceFileName));
        Assert.Contains($"Source: {script}", trace);
        Assert.Contains($"SHA256: {sha}", trace);
        Assert.Contains("Size: 5 bytes", trace);
        Assert.Contains($"Source: {missing}", trace);
        Assert.Contains("Status: not found", trace);

        Assert.StartsWith("Script snapshot: ", summary);
        Assert.Contains(sha[..12], summary);
        Assert.Contains("missing.xlsx not found", summary);
    }

    [Fact]
    public void Script_held_open_by_excel_is_still_archived()
    {
        var script = Path.Combine(_root, "Open.xlsx");
        File.WriteAllBytes(script, [7, 7, 7]);
        // Excel 打开工作簿时持有写句柄、只共享读
        using var excel = new FileStream(script, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var log = NewLog(out _);

        var summary = log.ArchiveScriptSnapshot(script);

        Assert.DoesNotContain("could not be archived", summary);
        Assert.Equal([7, 7, 7], File.ReadAllBytes(Path.Combine(log.Directory, FigKeyLog.ScriptSnapshotFolderName, "Open.xlsx")));
    }

    [Fact]
    public void Same_file_name_from_two_folders_is_not_overwritten()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        var first = Path.Combine(_root, "a", "Seq.xlsx");
        var second = Path.Combine(_root, "b", "Seq.xlsx");
        File.WriteAllBytes(first, [1]);
        File.WriteAllBytes(second, [2]);
        using var log = NewLog(out _);

        log.ArchiveScriptSnapshot(first, second);

        var folder = Path.Combine(log.Directory, FigKeyLog.ScriptSnapshotFolderName);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(folder, "Seq.xlsx")));
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(folder, "Seq_2.xlsx")));
    }

    [Fact]
    public void Without_a_script_path_nothing_is_written()
    {
        using var log = NewLog(out _);

        Assert.Equal("", log.ArchiveScriptSnapshot("", null, "  "));
        Assert.False(Directory.Exists(Path.Combine(log.Directory, FigKeyLog.ScriptSnapshotFolderName)));
    }
}
