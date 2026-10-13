namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 「接着上次继续」时，交给任务的起点信息。
///
/// ============================================================
/// 【它是干什么的 —— 以及它【不是】干什么的】
/// ============================================================
/// ⚠️⚠️ 这里最要紧的一点：<see cref="ProcessedFiles"/> 【不参与任何处理判断】。
///
/// 它只被用来：
///   1. 让进度条不从 0 开始 —— 上次做到 50,000，这次就从 50,000 往后画，
///      否则用户会以为「怎么又从零开始了」；
///   2. 在界面上如实显示「这是接着上次的进度」。
///
/// 它【绝对不】被用来决定「该跳过前多少个文件」。
/// 原因是需求第六条点名的那个坑：文件顺序会变。
/// 目录里新加一个文件、删除一个文件、或者文件系统的枚举顺序变一下，
/// 第 12583 个文件就换人了 —— 按数字跳过，跳过的是一批【完全不相干】的文件。
///
/// ============================================================
/// 【那真正的「不重复处理」靠什么保证】
/// ============================================================
/// 靠本项目【本来就有】的增量扫描逻辑，一行新代码都不需要：
///
///   磁盘上的路径 → 去 Files 表按 (LibraryId, FullPath) 查
///     ├─ 没有记录            → 新增（真干活）
///     ├─ 大小 + 修改时间没变  → 跳过（不重复分析）
///     └─ 大小或修改时间变了   → 更新 + 清空 Hash（真干活）
///
/// 所以续跑的正确做法就是【把整个目录原样再走一遍】：
/// 已经处理过且没变化的文件会被自动跳过，只有真正还没处理过的才会被干活。
/// 这正是「基于稳定标识（路径 + 大小 + 修改时间）而不是计数器」的做法，
/// 也是需求第六条要求的那个方向。
/// </summary>
public sealed class JobResumePoint
{
    /// <summary>任务种类。</summary>
    public required string TaskType { get; init; }

    /// <summary>上次的任务 Id（沿用，方便把两次运行看成同一条任务）。</summary>
    public required string TaskId { get; init; }

    /// <summary>音频库 Id。</summary>
    public required long LibraryId { get; init; }

    /// <summary>⚠️ 只用于进度显示，绝不用于决定跳过多少文件。</summary>
    public required long ProcessedFiles { get; init; }

    /// <summary>上次统计到的文件总数，用于让进度条的分母保持一致。未知时为 null。</summary>
    public long? TotalFiles { get; init; }

    /// <summary>上次的进度百分比。</summary>
    public double? Progress { get; init; }

    /// <summary>从一份快照建立续跑起点。</summary>
    public static JobResumePoint From(JobCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        return new JobResumePoint
        {
            TaskType = checkpoint.TaskType,
            TaskId = checkpoint.TaskId,
            LibraryId = checkpoint.LibraryId,
            ProcessedFiles = checkpoint.ProcessedFiles,
            TotalFiles = checkpoint.TotalFiles,
            Progress = checkpoint.Progress,
        };
    }
}
