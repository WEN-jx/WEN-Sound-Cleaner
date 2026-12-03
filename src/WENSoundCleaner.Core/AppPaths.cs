namespace WENSoundCleaner.Core;

/// <summary>
/// 应用的路径规划。
///
/// 本项目的【程序代码】与【程序数据】是完全分离的：
///   程序代码：E:\WorkBuddy Ai\SoundCleaner\
///   程序数据：E:\WEN Sound Cleaner Data\
///
/// 数据目录放在 E 盘而不是 C 盘，避免占用系统盘空间。
/// </summary>
public sealed class AppPaths
{
    /// <summary>环境变量覆盖键：部署脚本或换机时显式指定数据根。</summary>
    public const string DataRootEnvironmentVariable = "WEN_SOUND_CLEANER_DATA_ROOT";

    /// <summary>无环境变量、且本机有 E 盘时使用的默认数据根。</summary>
    public const string DefaultDataRoot = @"E:\WEN Sound Cleaner Data";

    /// <summary>指向真实数据目录的默认实例（解析规则见 <see cref="ResolveDefaultDataRoot"/>）。</summary>
    public static AppPaths Default { get; } = new(ResolveDefaultDataRoot());

    /// <summary>
    /// 解析当前机器实际使用的数据根。优先级：
    /// <list type="number">
    /// <item>环境变量 <c>WEN_SOUND_CLEANER_DATA_ROOT</c>（显式指定，最高）；</item>
    /// <item>本机存在 E 盘 → 沿用 <see cref="DefaultDataRoot"/>（既有数据都在这里）；</item>
    /// <item>没有 E 盘 → 第一个可用的非系统盘，绝不占用系统盘；</item>
    /// <item>整机只有系统盘 → 才降级到 LocalApplicationData。</item>
    /// </list>
    /// </summary>
    public static string ResolveDefaultDataRoot()
    {
        var overridden = Environment.GetEnvironmentVariable(DataRootEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return overridden.Trim();
        }

        if (Directory.Exists(@"E:\"))
        {
            return DefaultDataRoot;
        }

        try
        {
            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

            var alternative = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .FirstOrDefault(d => !string.Equals(
                    d.RootDirectory.FullName, systemRoot, StringComparison.OrdinalIgnoreCase));

            if (alternative is not null)
            {
                return Path.Combine(alternative.RootDirectory.FullName, "WEN Sound Cleaner Data");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 枚举驱动器失败就按第 4 条降级，但不因此让程序起不来。
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEN Sound Cleaner Data");
    }

    /// <summary>
    /// 用指定的数据根目录创建路径规划。
    /// 测试时可以传入临时目录，从而不碰真实数据。
    /// </summary>
    public AppPaths(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            throw new ArgumentException("数据根目录不能为空。", nameof(dataRoot));
        }

        DataRoot = dataRoot;
    }

    /// <summary>数据根目录。</summary>
    public string DataRoot { get; }

    /// <summary>数据库目录。</summary>
    public string DatabaseDirectory => Path.Combine(DataRoot, "Database");

    /// <summary>数据库文件完整路径。</summary>
    public string DatabaseFile => Path.Combine(DatabaseDirectory, "wensoundcleaner.db");

    /// <summary>日志目录（Stage 2 仅建立目录，功能后续实现）。</summary>
    public string LogsDirectory => Path.Combine(DataRoot, "Logs");

    /// <summary>缓存目录（Stage 2 仅建立目录，功能后续实现）。</summary>
    public string CacheDirectory => Path.Combine(DataRoot, "Cache");

    /// <summary>备份目录（Stage 2 仅建立目录，功能后续实现）。</summary>
    public string BackupDirectory => Path.Combine(DataRoot, "Backup");

    /// <summary>
    /// 「未完成任务进度」快照文件。
    ///
    /// 放在 Database 目录而不是 Cache：它不是可以随便丢的缓存 ——
    /// 丢掉它的直接后果就是「上次扫到哪」永远找不回来了。
    /// 和数据放一起，备份数据目录时它也会被带上。
    /// </summary>
    public string JobCheckpointFile => Path.Combine(DatabaseDirectory, "pending-task.json");

    /// <summary>界面偏好设置文件（例如「关闭提示不再显示」）。</summary>
    public string UiSettingsFile => Path.Combine(DatabaseDirectory, "ui-settings.json");

    /// <summary>
    /// 「Platform 接入」的用户配置（是否接入、管道名等）。
    ///
    /// ⚠️ 和 <see cref="UiSettingsFile"/> 放在一起、也同样是「和数据目录同生共死的小文件」，
    ///    但它是【独立的一份】—— 因为「要不要接入 Platform」不是界面偏好，
    ///    而是这台机器是否参与生态的【显式决定】，语义完全不同，不该混在同一个文件里。
    ///
    /// ⚠️ 文件不存在（或损坏）⇒ 一律当作「不接入」。这是刻意的：
    ///    接入必须先由用户显式打开，程序绝不替用户决定。
    /// </summary>
    public string PlatformSettingsFile => Path.Combine(DatabaseDirectory, "platform-settings.json");

    /// <summary>
    /// 「Platform 任务流水账」文件（生态接入：断线恢复用）。
    ///
    /// ⚠️ 和 <see cref="JobCheckpointFile"/> 一样放在 Database 目录：
    ///    它不是可以随便丢的缓存 —— 丢掉它的直接后果是
    ///    「上次执行到一半就被杀掉的任务」永远无法被识别出来。
    ///
    /// ⚠️ 未接入 Platform 时这个文件【永远不会被创建】。
    /// </summary>
    public string PlatformTaskJournalFile => Path.Combine(DatabaseDirectory, "platform-tasks.json");

    /// <summary>
    /// 「等待用户授权的 Platform 任务」文件（Stage 6-B）。
    ///
    /// ⚠️ 必须落盘，不能只放内存：这些任务在 Platform 上停在 <c>WaitingForUser</c>，
    ///    而 <c>ListPendingTasks</c> **不会**返回它们 —— 一旦程序重启、
    ///    这份清单丢了，这些任务就永远没有任何人能再处理，永远卡在 Platform 上。
    ///
    /// ⚠️ 和 <see cref="PlatformTaskJournalFile"/> 一样，它是**派生数据**：
    ///    删掉它不会丢用户的素材，只会让「待授权列表」清空（Platform 侧的任务仍在）。
    /// </summary>
    public string PlatformAwaitingFile => Path.Combine(DatabaseDirectory, "platform-awaiting.json");

    /// <summary>
    /// 「音频库状态快照」目录。
    ///
    /// 单独一个目录而不是塞进 Database：它是一份**派生数据** ——
    /// 删掉它程序照常运行（只是下次启动少做一次变动检测），
    /// 所以不该和数据库文件混在一起，免得有人以为它和数据同等重要。
    /// </summary>
    public string SnapshotDirectory => Path.Combine(DataRoot, "Snapshot");

    /// <summary>
    /// 「音频库状态快照」文件（启动变动检测用）。
    ///
    /// ⚠️ 它是 JSON 文件，**不是数据库表** —— 加表/加列会动到用户真实数据的结构，
    /// 而这份快照随时可以丢弃重建，没有那个必要。
    /// </summary>
    public string LibraryStateFile => Path.Combine(SnapshotDirectory, "latest.snapshot.json");

    /// <summary>需要存在的全部目录，顺序为从外到内。</summary>
    public IReadOnlyList<string> AllDirectories =>
    [
        DataRoot,
        DatabaseDirectory,
        LogsDirectory,
        CacheDirectory,
        BackupDirectory,
        SnapshotDirectory,
    ];

    /// <summary>
    /// 建立数据目录结构。可以重复调用，目录已存在时不会报错。
    /// </summary>
    public void EnsureDirectoriesCreated()
    {
        foreach (var directory in AllDirectories)
        {
            Directory.CreateDirectory(directory);
        }
    }
}
