using System.IO.Compression;
using System.Text.Json;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Models;
using Xunit;

namespace FigKeyTestSuite.Core.Tests;

public sealed class BenchConfigPackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "figkey-benchpack-" + Guid.NewGuid().ToString("N"));

    public BenchConfigPackageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static string BenchJson(bool rsuEnabled)
    {
        var bench = BenchConfig.CreateTemplate();
        bench.Rsu.Enabled = rsuEnabled;
        bench.Rsu.CardMapIniPath = "ini/5U.ini";
        return JsonSerializer.Serialize(bench, ConfigStore.JsonOptions);
    }

    [Fact]
    public void ExportThenImportCarriesBenchAndReferencedFilesAndBacksUpTarget()
    {
        var source = Dir("old-profiles");
        File.WriteAllText(Path.Combine(source, BenchConfig.FileName), BenchJson(rsuEnabled: true));
        Directory.CreateDirectory(Path.Combine(source, "ini"));
        File.WriteAllText(Path.Combine(source, "ini", "5U.ini"), "[slots]");
        Directory.CreateDirectory(Path.Combine(source, BenchConfigPackage.BackupFolderName, "old"));
        File.WriteAllText(Path.Combine(source, BenchConfigPackage.BackupFolderName, "old", "x.json"), "{}");

        var zip = Path.Combine(_root, "pack.zip");
        Assert.Equal(2, BenchConfigPackage.Export(source, zip));

        var target = Dir("new-profiles");
        File.WriteAllText(Path.Combine(target, BenchConfig.FileName), BenchJson(rsuEnabled: false));
        var result = BenchConfigPackage.Import(zip, target);

        Assert.Equal(2, result.FilesWritten);
        Assert.True(BenchConfig.LoadOrCreate(Path.Combine(target, BenchConfig.FileName)).Rsu.Enabled);
        Assert.Equal("[slots]", File.ReadAllText(Path.Combine(target, "ini", "5U.ini")));
        Assert.False(BenchConfig.LoadOrCreate(Path.Combine(result.BackupDirectory, BenchConfig.FileName)).Rsu.Enabled);
        Assert.False(result.ProfilesChanged);
    }

    [Fact]
    public void ImportSingleLegacyFileIsWrittenAsBenchJson()
    {
        var legacy = Path.Combine(_root, BenchConfig.LegacyFileName);
        File.WriteAllText(legacy, BenchJson(rsuEnabled: true));
        var target = Dir("profiles");

        var result = BenchConfigPackage.Import(legacy, target);

        Assert.Equal(1, result.FilesWritten);
        Assert.Equal("", result.BackupDirectory);
        Assert.True(BenchConfig.LoadOrCreate(Path.Combine(target, BenchConfig.FileName)).Rsu.Enabled);
    }

    [Fact]
    public void ImportPackageWithNestedProfilesFolderAndLegacyName()
    {
        var zip = Path.Combine(_root, "nested.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("profiles/" + BenchConfig.LegacyFileName).Open()))
                writer.Write(BenchJson(rsuEnabled: true));
            using (var writer = new StreamWriter(archive.CreateEntry("profiles/product.profile.json").Open()))
                writer.Write("{}");
        }
        var target = Dir("profiles");

        var result = BenchConfigPackage.Import(zip, target);

        Assert.True(File.Exists(Path.Combine(target, BenchConfig.FileName)));
        Assert.False(File.Exists(Path.Combine(target, BenchConfig.LegacyFileName)));
        Assert.True(File.Exists(Path.Combine(target, "product.profile.json")));
        Assert.True(result.ProfilesChanged);
    }

    [Fact]
    public void RejectsJsonThatIsNotABenchConfiguration()
    {
        var uts = Path.Combine(_root, "bench_config.uts.json");
        File.WriteAllText(uts, JsonSerializer.Serialize(new UtsBenchConfig(), ConfigStore.JsonOptions));
        var target = Dir("profiles");
        File.WriteAllText(Path.Combine(target, BenchConfig.FileName), BenchJson(rsuEnabled: true));

        Assert.Throws<InvalidDataException>(() => BenchConfigPackage.Import(uts, target));
        Assert.True(BenchConfig.LoadOrCreate(Path.Combine(target, BenchConfig.FileName)).Rsu.Enabled);
        Assert.False(Directory.Exists(Path.Combine(target, BenchConfigPackage.BackupFolderName)));
    }

    [Fact]
    public void RejectsPackageEntriesOutsideProfiles()
    {
        var zip = Path.Combine(_root, "evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry(BenchConfig.FileName).Open()))
                writer.Write(BenchJson(rsuEnabled: true));
            using (var writer = new StreamWriter(archive.CreateEntry("../outside.txt").Open()))
                writer.Write("x");
        }
        var target = Dir("profiles");

        Assert.Throws<InvalidDataException>(() => BenchConfigPackage.Import(zip, target));
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
        Assert.False(File.Exists(Path.Combine(target, BenchConfig.FileName)));
    }

    [Fact]
    public void ExportRequiresBenchConfiguration()
    {
        Assert.Throws<FileNotFoundException>(() => BenchConfigPackage.Export(Dir("empty"), Path.Combine(_root, "x.zip")));
    }
}
