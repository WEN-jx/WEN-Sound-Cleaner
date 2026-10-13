namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 一个文件在这次清理里的最终结局。
///
/// 分成四类而不是「成功 / 失败」两类，是因为这四件事对用户的意义完全不同：
///   · 已发送到回收站 —— 真的处理了；
///   · 失败           —— 试过了，Windows 拒绝了（被占用 / 没权限）；
///   · 跳过           —— 试都没试：文件没了、内容变了、记录已经不是 ACTIVE；
///   · 未处理         —— 用户取消了，还没轮到它。
/// 后两类都【没有】动过文件，把它们混进「失败」会让人以为文件出了问题。
/// </summary>
public enum CleanupItemOutcome
{
    /// <summary>已经成功发送到 Windows 回收站。</summary>
    Succeeded = 0,

    /// <summary>调用了回收站操作，但失败（文件仍在原处）。</summary>
    Failed,

    /// <summary>执行前的安全检查没通过，【没有】执行任何操作。</summary>
    Skipped,

    /// <summary>用户取消，这个文件还没轮到就被放下了。</summary>
    NotProcessed,
}

/// <summary>
/// 清理结果里的一行：一个文件最终的结局。
///
/// 每个文件都有独立的一行 —— 这就是「部分成功」能被如实汇报、
/// 也能被用户逐个查看的原因。
/// </summary>
/// <param name="FileId">Files.Id。</param>
/// <param name="FullPath">文件完整路径（取自数据库）。</param>
/// <param name="Filename">文件名，仅用于显示。</param>
/// <param name="FileSize">文件大小（字节），取自数据库。</param>
/// <param name="FileHash">所属重复组的 SHA-256。</param>
/// <param name="Outcome">最终结局。</param>
/// <param name="Reason">
/// 失败或跳过的原因（中文，一句话）。成功和未处理时为 null。
/// </param>
public sealed record CleanupItemResult(
    long FileId,
    string FullPath,
    string Filename,
    long FileSize,
    string FileHash,
    CleanupItemOutcome Outcome,
    string? Reason);

/// <summary>
/// 一次清理的完整结果。
///
/// ============================================================
/// 【理论 vs 实际】
/// ============================================================
/// <see cref="CleanupPlan.TotalBytes"/> 是「理论上能释放多少」；
/// 这里只提供【实际】数字：<see cref="SucceededBytes"/> 只累加
/// 真正进了回收站的文件。界面上必须把这两个数字分开显示 ——
/// 把理论值当成结果汇报，用户会以为空间真的回来了。
///
/// ============================================================
/// 【它不负责撤销】
/// ============================================================
/// 本阶段没有任何 Undo / Restore。进了回收站的文件要拿回来，
/// 请用户自己在 Windows 资源管理器里还原 —— 那是 Stage 8 才可能做的事。
/// </summary>
public sealed class CleanupResult
{
    private readonly IReadOnlyList<CleanupItemResult> _items;
    private IReadOnlyList<CleanupItemResult>? _issues;

    /// <param name="batchId">本次操作的批次号。用户点一次「发送到回收站」= 一个批次。</param>
    /// <param name="cancelled">用户是否中途取消了。</param>
    /// <param name="items">每个文件的结局。</param>
    public CleanupResult(string batchId, bool cancelled, IReadOnlyList<CleanupItemResult> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentNullException.ThrowIfNull(items);

        BatchId = batchId;
        Cancelled = cancelled;
        _items = items;

        long succeededBytes = 0;
        long failedBytes = 0;
        long skippedBytes = 0;
        long notProcessedBytes = 0;
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;
        var notProcessed = 0;

        foreach (var item in items)
        {
            switch (item.Outcome)
            {
                case CleanupItemOutcome.Succeeded:
                    succeeded++;
                    succeededBytes += item.FileSize;
                    break;

                case CleanupItemOutcome.Failed:
                    failed++;
                    failedBytes += item.FileSize;
                    break;

                case CleanupItemOutcome.Skipped:
                    skipped++;
                    skippedBytes += item.FileSize;
                    break;

                default:
                    notProcessed++;
                    notProcessedBytes += item.FileSize;
                    break;
            }
        }

        SucceededCount = succeeded;
        FailedCount = failed;
        SkippedCount = skipped;
        NotProcessedCount = notProcessed;

        SucceededBytes = succeededBytes;
        FailedBytes = failedBytes;
        SkippedBytes = skippedBytes;
        NotProcessedBytes = notProcessedBytes;
    }

    /// <summary>本次操作的批次号（Operations.BatchId）。</summary>
    public string BatchId { get; }

    /// <summary>用户是否取消了这次清理。</summary>
    public bool Cancelled { get; }

    /// <summary>每个文件的结局，顺序与 <see cref="CleanupPlan.Items"/> 一致。</summary>
    public IReadOnlyList<CleanupItemResult> Items => _items;

    /// <summary>成功发送到回收站的文件数。</summary>
    public int SucceededCount { get; }

    /// <summary>回收站操作失败的文件数。</summary>
    public int FailedCount { get; }

    /// <summary>执行前安全检查未通过、没有执行的文件数。</summary>
    public int SkippedCount { get; }

    /// <summary>因为取消而没有被处理的文件数。</summary>
    public int NotProcessedCount { get; }

    /// <summary>【实际】释放的空间：只算真正进了回收站的文件。</summary>
    public long SucceededBytes { get; }

    /// <summary>失败文件占的空间（没有释放）。</summary>
    public long FailedBytes { get; }

    /// <summary>被跳过的文件占的空间（没有释放）。</summary>
    public long SkippedBytes { get; }

    /// <summary>未处理文件占的空间（没有释放）。</summary>
    public long NotProcessedBytes { get; }

    /// <summary>计划里一共多少个文件。</summary>
    public int TotalCount => _items.Count;

    /// <summary>已经尝试处理过的文件数（成功 + 失败 + 跳过）。</summary>
    public int ProcessedCount => SucceededCount + FailedCount + SkippedCount;

    /// <summary>没有成功的文件：失败 + 跳过。界面上的「查看失败项」列的就是这些。</summary>
    public IReadOnlyList<CleanupItemResult> Issues =>
        _issues ??= [.. _items.Where(item => item.Outcome != CleanupItemOutcome.Succeeded)];

    /// <summary>一次都没成功，而且计划里本来有东西 —— 界面要给出更强的提示。</summary>
    public bool NothingSucceeded => SucceededCount == 0 && TotalCount > 0;

    /// <summary>
    /// 因为【另一个任务正占着操作闸门】而没有开始的一次清理（R1）。
    ///
    /// 计划里的每个文件都记成 <see cref="CleanupItemOutcome.Skipped"/> ——
    /// 「试都没试」正是事实：磁盘和数据库一个字节都没变。
    /// </summary>
    /// <param name="plan">本来打算执行的计划。</param>
    /// <param name="batchId">批次号（界面按它归类）。</param>
    /// <param name="message">给用户看的一句话（说明是哪个任务占着闸门）。</param>
    public static CleanupResult Rejected(CleanupPlan plan, string batchId, string message)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var items = new List<CleanupItemResult>(plan.Items.Count);

        foreach (var item in plan.Items)
        {
            items.Add(new CleanupItemResult(
                item.FileId,
                item.FullPath,
                item.Filename,
                item.FileSize,
                item.FileHash,
                CleanupItemOutcome.Skipped,
                message));
        }

        return new CleanupResult(batchId, cancelled: false, items);
    }
}
