namespace WENSoundCleaner.Core.Merge;

/// <summary>一个文件在合并里的最终结果。</summary>
public enum MergeOutcome
{
    /// <summary>复制成功，目标位置本来没有这个文件。</summary>
    Copied,

    /// <summary>什么都没做（内容已经在目标里 / 同名但内容不同）。</summary>
    Skipped,

    /// <summary>失败。目标位置没有被改动。</summary>
    Failed,
}

/// <summary>
/// 一个文件的合并结果。
/// </summary>
/// <param name="SourcePath">源文件的完整路径。</param>
/// <param name="TargetPath">目标文件的完整路径（跳过时是它对应的位置）。</param>
/// <param name="Outcome">结果。</param>
/// <param name="FileSize">文件大小（成功复制时是真的写过去的字节数）。</param>
/// <param name="Note">可以直接显示给用户的一句话。</param>
public sealed record MergeItemResult(
    string SourcePath,
    string TargetPath,
    MergeOutcome Outcome,
    long FileSize,
    string Note);

/// <summary>
/// 一次合并的完整结果。
///
/// ============================================================
/// 【删除源音效包的三道闸门】
/// ============================================================
///   1. 所有要复制的文件【都成功了】（<see cref="FailedCount"/> 为 0）；
///   2. 逐个核对过：每一个目标文件都真的在磁盘上、而且大小对得上
///      （<see cref="VerificationPassed"/>）；
///   3. 目标包确实已经包含了源包的全部内容 —— 也就是【没有内容冲突】
///      （见 <see cref="MergePlan.CanDeleteSource"/>）。
///
/// 只要有一条不满足，源包【一个字节都不会动】。
/// 合并失败还把源删掉，等于把用户的东西弄丢 —— 那是本项目绝对不允许发生的事。
/// </summary>
/// <param name="BatchId">本次合并自己的批次号。</param>
/// <param name="Items">逐条结果。</param>
/// <param name="Cancelled">是不是被用户取消的。</param>
/// <param name="VerificationPassed">复制结果是否全部核对通过。</param>
/// <param name="VerificationNote">核对结论（中文，可直接显示）。</param>
/// <param name="RegisteredFileCount">成功登记进数据库的新文件数。</param>
/// <param name="SourceDeleted">源音效包是否真的被删除了（进了回收站）。</param>
/// <param name="SourceDeletionNote">关于「有没有删源包」的一句话说明。</param>
/// <param name="SourceDeleteResult">删除源包的真实结果（没删就是 null）。</param>
/// <param name="Rejection">
/// R1：如果这次合并【根本没开始】（另一个任务占着操作闸门），这里是一句给用户看的原因；
/// 正常执行（无论成功失败）都是 null。它和「失败」是两回事 —— 拒绝时一个字节都没动。
/// </param>
public sealed record MergeResult(
    string BatchId,
    IReadOnlyList<MergeItemResult> Items,
    bool Cancelled,
    bool VerificationPassed,
    string VerificationNote,
    int RegisteredFileCount,
    bool SourceDeleted,
    string SourceDeletionNote,
    Packages.PackageCleanupResult? SourceDeleteResult,
    string? Rejection = null)
{
    /// <summary>复制成功的文件数。</summary>
    public int CopiedCount => CountOf(MergeOutcome.Copied);

    /// <summary>跳过的文件数。</summary>
    public int SkippedCount => CountOf(MergeOutcome.Skipped);

    /// <summary>失败的文件数。</summary>
    public int FailedCount => CountOf(MergeOutcome.Failed);

    /// <summary>这次合并【根本没开始】（闸门被别的任务占着）。</summary>
    public bool WasRejected => Rejection is not null;

    /// <summary>真的写过去的字节数合计。</summary>
    public long CopiedBytes
    {
        get
        {
            long total = 0;

            foreach (var item in Items)
            {
                if (item.Outcome == MergeOutcome.Copied)
                {
                    total += item.FileSize;
                }
            }

            return total;
        }
    }

    /// <summary>一件坏事都没发生。</summary>
    public bool Succeeded => Rejection is null && !Cancelled && FailedCount == 0;

    /// <summary>
    /// 因为【另一个任务正占着操作闸门】而没有开始的一次合并（R1）。
    ///
    /// 逐条结果为空（一个文件都没碰），<see cref="Rejection"/> 里放着给用户看的原因，
    /// <see cref="Succeeded"/> 为 false —— 绝不把「没跑」说成「成功」。
    /// </summary>
    /// <param name="batchId">批次号。</param>
    /// <param name="message">给用户看的一句话（说明是哪个任务占着闸门）。</param>
    public static MergeResult Rejected(string batchId, string message) =>
        new(
            batchId,
            Items: [],
            Cancelled: false,
            VerificationPassed: false,
            VerificationNote: message,
            RegisteredFileCount: 0,
            SourceDeleted: false,
            SourceDeletionNote: message,
            SourceDeleteResult: null,
            Rejection: message);

    /// <summary>失败的那些条目（界面上要能逐条看到原因）。</summary>
    public IReadOnlyList<MergeItemResult> Failures
    {
        get
        {
            var failures = new List<MergeItemResult>();

            foreach (var item in Items)
            {
                if (item.Outcome == MergeOutcome.Failed)
                {
                    failures.Add(item);
                }
            }

            return failures;
        }
    }

    private int CountOf(MergeOutcome outcome)
    {
        var count = 0;

        foreach (var item in Items)
        {
            if (item.Outcome == outcome)
            {
                count++;
            }
        }

        return count;
    }
}
