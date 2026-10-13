namespace WENSoundCleaner.Core.Snapshot;

/// <summary>
/// 一个音频库「上次确认过的状态」。
///
/// ============================================================
/// 【它是什么，以及它【不是】什么】
/// ============================================================
/// 它是「上次我们确认过这个库长什么样」的一张【摘要】，
/// 唯一用途是**下次启动时做轻量变动检测**。
///
/// ⚠️ 它【不是】同步的依据。数据库与磁盘的一致性永远靠
/// 「扫描确认 + 局部扫描」保证；快照只回答一个问题：
/// **外部世界看起来变了没有？**
///
/// ⚠️ 它【绝不】记录每个文件的路径清单 —— 那会和 Files 表重复，
/// 而且会让快照文件从几 KB 涨到几十 MB。这里只记**顶层条目名**：
/// 音效库的「包」就是顶层文件夹，用户关心的变化恰好发生在这一层。
/// </summary>
public sealed class LibraryStateSnapshot
{
    /// <summary>音频库 Id（对应 Libraries 表主键）。</summary>
    public long LibraryId { get; init; }

    /// <summary>音频库显示名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>音频库根目录完整路径。</summary>
    public string RootPath { get; init; } = string.Empty;

    /// <summary>保存那一刻该库里 ACTIVE 的记录数（仅作诊断，不参与变动判定）。</summary>
    public long ActiveFileCount { get; init; }

    /// <summary>保存那一刻该库记录的总字节数（仅作诊断，不参与变动判定）。</summary>
    public long TotalBytes { get; init; }

    /// <summary>
    /// 保存那一刻根目录下的**顶层条目名**（文件与文件夹都算），已排序。
    ///
    /// ⚠️ <c>null</c> 与空列表是**两件不同的事**：
    ///   · <c>null</c> ⇒ 保存时根目录就不可访问（离线 / 无权限）⇒ 这次没有可信的基线；
    ///   · 空列表 ⇒ 根目录当时**确实**是空的。
    /// 把这两者混为一谈，会在「硬盘暂时没插」时凭空报出「整个库被删了」。
    /// </summary>
    public List<string>? TopLevelEntries { get; init; }

    /// <summary>这条状态是什么时候确认的。</summary>
    public DateTime ConfirmedAt { get; init; }
}

/// <summary>
/// 整份状态快照：一次「确认过」的全部音频库状态。
///
/// 存成 JSON（和 <c>pending-task.json</c> / <c>ui-settings.json</c> 同级），
/// **不动数据库结构** —— 它是一份可以随时丢弃、随时重建的派生数据。
/// </summary>
public sealed class StateSnapshot
{
    /// <summary>当前快照格式版本。将来字段变化时用它做兼容判断。</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>格式版本。读到不认识的版本时，整份快照按「不可用」处理。</summary>
    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>生成时间。</summary>
    public DateTime GeneratedAt { get; init; }

    /// <summary>生成原因（整库扫描完成 / 任务完成 / 正常退出）。仅作诊断。</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>每个音频库一条。</summary>
    public List<LibraryStateSnapshot> Libraries { get; init; } = [];
}
