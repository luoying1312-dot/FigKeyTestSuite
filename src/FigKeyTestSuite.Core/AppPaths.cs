namespace FigKeyTestSuite.Core;

/// <summary>
/// 软件的本机目录与环境变量名称。旧版本使用别的目录名 / 环境变量名，
/// 升级后首次访问时自动把旧目录改名沿用，旧环境变量仍可读取，现场数据与配置不丢。
/// </summary>
public static class AppPaths
{
    /// <summary>本机目录名（%LocalAppData%、ProgramData、文档 下各一个）。</summary>
    public const string FolderName = "FigKeyTestSuite";

    public const string DataDirEnvVar = "FIGKEY_DATA_DIR";
    public const string AgentSharedSecretEnvVar = "FIGKEY_AGENT_SHARED_SECRET";
    public const string UdsLevel3KeyEnvVar = "FIGKEY_UDS_LEVEL3_KEY";
    public const string LabViewSshPasswordEnvVar = "FIGKEY_LABVIEW_SSH_PASSWORD";

    // ---- 仅用于升级兼容：旧版本的目录名与环境变量名 ----
    private const string LegacyFolderName = "M57TestPlatform";
    private static readonly Dictionary<string, string> LegacyEnvVars = new(StringComparer.Ordinal)
    {
        [DataDirEnvVar] = "M57_DATA_DIR",
        [AgentSharedSecretEnvVar] = "M57_AGENT_SHARED_SECRET",
        [UdsLevel3KeyEnvVar] = "M57_UDS_LEVEL3_KEY",
        [LabViewSshPasswordEnvVar] = "M57_LABVIEW_SSH_PASSWORD",
    };

    private static readonly object MigrationLock = new();

    /// <summary>读取环境变量；新名称没有设置时读取旧版本名称。空白视为未设置。</summary>
    public static string? GetEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value) && LegacyEnvVars.TryGetValue(name, out var legacy))
            value = Environment.GetEnvironmentVariable(legacy);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>FIGKEY_DATA_DIR 指定的数据目录（隔离验证用）；未设置时为 null。</summary>
    public static string? DataDirOverride => GetEnv(DataDirEnvVar);

    /// <summary>%LocalAppData%\FigKeyTestSuite：结果库、日志、界面偏好。受 FIGKEY_DATA_DIR 覆盖。</summary>
    public static string LocalDataDir => DataDirOverride ?? Resolve(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>ProgramData\FigKeyTestSuite：本机管理员密码。</summary>
    public static string MachineDataDir => Resolve(Environment.SpecialFolder.CommonApplicationData);

    /// <summary>文档\FigKeyTestSuite：默认的报告 / 测试数据根目录。</summary>
    public static string DocumentsDir => Resolve(Environment.SpecialFolder.MyDocuments);

    /// <summary>
    /// 返回 {特殊目录}\FigKeyTestSuite。只有旧目录时整体改名过去；改名失败（文件被占用、无权限）时继续使用旧目录，保证数据可用。
    /// </summary>
    private static string Resolve(Environment.SpecialFolder folder)
    {
        var parent = Environment.GetFolderPath(folder);
        var current = Path.Combine(parent, FolderName);
        var legacy = Path.Combine(parent, LegacyFolderName);
        lock (MigrationLock)
        {
            if (Directory.Exists(current) || !Directory.Exists(legacy)) return current;
            try
            {
                Directory.Move(legacy, current);
                return current;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return legacy;
            }
        }
    }
}
