using System.Text.Json;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Tests;

public sealed class ProjectRelativePathTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "figkey_projrel_" + Guid.NewGuid().ToString("N")[..8]);

    public ProjectRelativePathTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Scripts_next_to_the_project_are_saved_relative_and_loaded_absolute()
    {
        var projectDir = Path.Combine(_dir, "酷翼CCU");
        var file = Path.Combine(projectDir, "酷翼CCU.fk");
        var script = Path.Combine(projectDir, "seq.xlsx");
        var cycle = Path.Combine(projectDir, "power", "1P.xlsx");
        var outside = Path.Combine(_dir, "elsewhere", "other.xlsx");
        var project = new TestProject { ScriptPath = script, CycleScriptPath = cycle };

        ConfigStore.SaveProject(project, file);

        using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
        {
            Assert.Equal("seq.xlsx", doc.RootElement.GetProperty("scriptPath").GetString());
            Assert.Equal(Path.Combine("power", "1P.xlsx"), doc.RootElement.GetProperty("cycleScriptPath").GetString());
        }
        Assert.Equal(script, project.ScriptPath);          // 内存中的工程不受影响
        Assert.Equal(cycle, project.CycleScriptPath);

        var loaded = ConfigStore.LoadProject(file);
        Assert.Equal(script, loaded.ScriptPath);
        Assert.Equal(cycle, loaded.CycleScriptPath);

        // 工程目录之外的脚本保持绝对路径
        project.ScriptPath = outside;
        ConfigStore.SaveProject(project, file);
        Assert.Equal(outside, ConfigStore.LoadProject(file).ScriptPath);

        // 工程整体搬到别处后相对路径跟着走
        var moved = Path.Combine(_dir, "moved");
        project.ScriptPath = script;
        ConfigStore.SaveProject(project, file);
        Directory.Move(projectDir, moved);
        Assert.Equal(Path.Combine(moved, "seq.xlsx"), ConfigStore.LoadProject(Path.Combine(moved, "酷翼CCU.fk")).ScriptPath);
    }

    [Fact]
    public void Bundled_default_project_references_its_packaged_sequence()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var file = Path.Combine(root, "src", "FigKeyTestSuite.App", "projects", "酷翼CCU", "酷翼CCU.fk");
        var project = ConfigStore.LoadProject(file);
        Assert.False(project.UseSimulation);
        Assert.True(File.Exists(project.ScriptPath), $"Missing packaged sequence: {project.ScriptPath}");
        Assert.StartsWith(Path.GetDirectoryName(file)!, project.ScriptPath, StringComparison.OrdinalIgnoreCase);
    }
}
