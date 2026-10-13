namespace WENSoundCleaner.Core.Restore;

/// <summary>一个文件在撤销过程中的结局。</summary>
public enum RestoreItemOutcome
{
    /// <summary>文件确实回到了原来的位置，数据库状态也已经改成 ACTIVE。</summary>
    Restored = 0,

    /// <summary>尝试了但失败了。数据库状态【保持原样】，绝不会被改成 ACTIVE。</summary>
    Failed,

    /// <summary>没有尝试（目标被占、状态已变等）。数据库状态保持原样。</summary>
    Skipped,

    /// <summary>因为取消而没轮到。什么都没发生。</summary>
    NotProcessed,
}

/// <summary>一个文件的撤销结果。</summary>
/// <param name="FileId">Files 记录的 Id；记录不在了就是 null。</param>
/// <param name="OriginalPath">回收前的原始路径。</param>
/// <param name="Filename">文件名，仅供界面显示。</param>
/// <param name="FileSize">文件大小。</param>
/// <param name="Outcome">结局。</param>
/// <param name="Reason">失败 / 跳过 / 未处理的原因。</param>
/// <param name="CreatedDirectory">为了放下这个文件是否补建过父目录。</param>
public sealed record RestoreItemResult(
    long? FileId,
    string OriginalPath,
    string Filename,
    long FileSize,
    RestoreItemOutcome Outcome,
    string? Reason,
    bool CreatedDirectory);

/// <summary>
/// 一次撤销的完整结果。
///
/// <see cref="RestoredBytes"/> 是【实际恢复成功的】字节数，不是计划里的理论值 ——
/// 部分成功时这两个数字不一样，报告里必须给真的那个。
/// </summary>
public sealed class RestoreResult
{
    /// <param name="batchId">这次撤销自己写下的批次号（Operations.BatchId）。</param>
    /// <param name="cancelled">是否被取消（取消后剩下的文件不会被处理）。</param>
    /// <param name="items">逐个文件的结果。</param>
    public RestoreResult(string batchId, bool cancelled, IReadOnlyList<RestoreItemResult> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentNullException.ThrowIfNull(items);

        BatchId = batchId;
        Cancelled = cancelled;
        Items = items;

        var restored = 0;
        var failed = 0;
        var skipped = 0;
        var notProcessed = 0;
        var createdDirectories = 0;
        long restoredBytes = 0;

        foreach (var item in items)
        {
            switch (item.Outcome)
            {
                case RestoreItemOutcome.Restored:
                    restored++;
                    restoredBytes += item.FileSize;
                    break;

                case RestoreItemOutcome.Failed:
                    failed++;
                    break;

                case RestoreItemOutcome.Skipped:
                    skipped++;
                    break;

                default:
                    notProcessed++;
                    break;
            }

            if (item.CreatedDirectory)
            {
                createdDirectories++;
            }
        }

        Restored = restored;
        Failed = failed;
        Skipped = skipped;
        NotProcessed = notProcessed;
        RestoredBytes = restoredBytes;
        CreatedDirectories = createdDirectories;
    }

    /// <summary>这次撤销写下的批次号。</summary>
    public string BatchId { get; }

    /// <summary>是否被取消。</summary>
    public bool Cancelled { get; }

    /// <summary>逐个文件的结果。</summary>
    public IReadOnlyList<RestoreItemResult> Items { get; }

    /// <summary>结果里的行数（已恢复 + 失败 + 跳过 + 未处理）。</summary>
    public int TotalCount => Items.Count;

    /// <summary>恢复成功的文件数。</summary>
    public int Restored { get; }

    /// <summary>失败的文件数。</summary>
    public int Failed { get; }

    /// <summary>跳过的文件数。</summary>
    public int Skipped { get; }

    /// <summary>因为取消而没轮到的文件数。</summary>
    public int NotProcessed { get; }

    /// <summary>实际恢复成功的总字节数。</summary>
    public long RestoredBytes { get; }

    /// <summary>本次操作补建了多少个父目录。</summary>
    public int CreatedDirectories { get; }

    /// <summary>是否每一个文件都恢复成功了。</summary>
    public bool AllRestored => Failed == 0 && Skipped == 0 && NotProcessed == 0;
}
