using System.IO.Compression;
using System.Text.Json;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Bench;

/// <summary>导入台架包的结果。</summary>
public sealed record BenchPackageImportResult(int FilesWritten, string BackupDirectory, bool ProfilesChanged);

/// <summary>
/// 台架包：把 profiles 文件夹（Bench.json 台架接线与硬件资料、产品配置以及它们引用的 .ini/.dbc 等文件）
/// 打成一个 .zip，用于换电脑或换新的免安装包时整体迁移。
/// 导入前把现有 profiles 备份到 profiles\_backup\yyyyMMdd_HHmmss。
/// </summary>
public static class BenchConfigPackage
{
    public const string BackupFolderName = "_backup";

    private static readonly string[] BenchMarkers = { "power", "rsu", "stations", "udsNodes" };

    /// <summary>把 profiles 文件夹打包成 zip（不含备份目录）。返回打包的文件数。</summary>
    public static int Export(string profilesDir, string zipPath)
    {
        var root = Path.GetFullPath(profilesDir);
        if (!File.Exists(Path.Combine(root, BenchConfig.FileName)) && !File.Exists(Path.Combine(root, BenchConfig.LegacyFileName)))
            throw new FileNotFoundException($"No bench configuration ({BenchConfig.FileName}) was found in {root}.");

        var destination = Path.GetFullPath(zipPath);
        if (IsUnder(destination, root))
            throw new IOException("Save the bench package outside the profiles folder.");

        var temporary = destination + ".tmp";
        var count = 0;
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(root, file);
                    if (IsBackupPath(relative)) continue;
                    zip.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Optimal);
                    count++;
                }
            }
            File.Move(temporary, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
        return count;
    }

    /// <summary>
    /// 导入台架包（.zip）或单个台架配置文件（Bench.json / L243.bench.json）。
    /// 先校验内容，再备份现有 profiles，最后写入；单个旧名文件写成 Bench.json。
    /// </summary>
    public static BenchPackageImportResult Import(string source, string profilesDir)
    {
        var root = Path.GetFullPath(profilesDir);
        var sourcePath = Path.GetFullPath(source);
        var files = Path.GetExtension(sourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ? ReadPackage(sourcePath, root)
            : ReadSingleBenchFile(sourcePath);

        Directory.CreateDirectory(root);
        var backup = Backup(root);
        foreach (var (relative, content) in files)
        {
            var target = Path.GetFullPath(Path.Combine(root, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + ".tmp";
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, target, overwrite: true);
        }
        var profilesChanged = files.Keys.Any(k => k.EndsWith(".profile.json", StringComparison.OrdinalIgnoreCase));
        return new BenchPackageImportResult(files.Count, backup, profilesChanged);
    }

    private static Dictionary<string, byte[]> ReadPackage(string zipPath, string root)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();

        // 允许压缩包里多包了一层 profiles 文件夹
        var prefix = "";
        if (!entries.Any(e => IsBenchFileName(e.FullName)))
        {
            var nested = entries.FirstOrDefault(e => IsBenchFileName(e.Name) && e.FullName.Count(c => c == '/') == 1);
            if (nested is null)
                throw new InvalidDataException($"The package does not contain {BenchConfig.FileName}.");
            prefix = nested.FullName[..(nested.FullName.IndexOf('/') + 1)];
        }

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var relative = entry.FullName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            if (IsBackupPath(relative)) continue;
            // 防止压缩包里的 ..\ 路径写到 profiles 之外
            if (Path.IsPathRooted(relative) || !IsUnder(Path.GetFullPath(Path.Combine(root, relative)), root))
                throw new InvalidDataException($"The package contains an invalid path: {entry.FullName}");
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files[relative] = buffer.ToArray();
        }

        // 只有旧名文件时改成新名，软件只读 Bench.json
        if (!files.ContainsKey(BenchConfig.FileName) && files.Remove(BenchConfig.LegacyFileName, out var legacy))
            files[BenchConfig.FileName] = legacy;
        if (!files.TryGetValue(BenchConfig.FileName, out var bench))
            throw new InvalidDataException($"The package does not contain {BenchConfig.FileName}.");
        Validate(bench, BenchConfig.FileName);
        return files;
    }

    private static Dictionary<string, byte[]> ReadSingleBenchFile(string path)
    {
        var content = File.ReadAllBytes(path);
        Validate(content, Path.GetFileName(path));
        return new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [BenchConfig.FileName] = content };
    }

    /// <summary>必须是台架配置，而不是 .uts.json 或其他 JSON；且能按台架配置读出来。</summary>
    private static void Validate(byte[] content, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.EnumerateObject().Any(p => BenchMarkers.Contains(p.Name, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{name} is not a bench configuration (expected the power / rsu / stations sections of {BenchConfig.FileName}).");
            _ = JsonSerializer.Deserialize<BenchConfig>(content, ConfigStore.JsonOptions)
                ?? throw new InvalidDataException($"{name} is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{name} is not valid JSON: {e.Message}", e);
        }
    }

    private static string Backup(string root)
    {
        var existing = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !IsBackupPath(Path.GetRelativePath(root, f)))
            .ToList();
        if (existing.Count == 0) return "";
        var backup = Path.Combine(root, BackupFolderName, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        foreach (var file in existing)
        {
            var target = Path.Combine(backup, Path.GetRelativePath(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        return backup;
    }

    private static bool IsBenchFileName(string name) =>
        name.Equals(BenchConfig.FileName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BenchConfig.LegacyFileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsBackupPath(string relative)
    {
        var first = relative.Split('\\', '/')[0];
        return first.Equals(BackupFolderName, StringComparison.OrdinalIgnoreCase) ||
               relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnder(string path, string root)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
