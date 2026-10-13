using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 恢复确认窗口的内容。
///
/// ============================================================
/// 【这个窗口存在的意义】
/// ============================================================
/// 它是「把回收站里的东西搬回磁盘」之前的那一道闸门。
/// 它必须把两件事同时说清楚：
///
///   1. 【能恢复什么】—— 几个文件、多大；
///   2. 【哪些恢复不了、为什么】—— 这一条比第一条重要得多。
///
/// 第 2 条容易被忽略，但它是这个功能最容易被误解的地方：
/// 用户点了「恢复」，结果只有一半回来了，如果界面上只报「恢复了 3 个」，
/// 他根本不知道剩下 2 个为什么没回来（回收站被清空过？目标已经有文件了？）。
/// 所以确认窗口上就要先把不可恢复的那部分列出来。
///
/// 本类【不含任何 WPF 引用】。
/// </summary>
public sealed class RestoreConfirmViewModel
{
    /// <summary>最多预览多少个文件路径。</summary>
    public const int PreviewLimit = 20;

    /// <summary>最多列几条不可恢复的原因。</summary>
    private const int BlockedReasonLimit = 8;

    public RestoreConfirmViewModel(RestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        Plan = plan;

        ReadyCountText = $"{plan.ReadyCount:N0} 个";
        ReadyBytesText = SizeText.Format(plan.ReadyBytes);

        BlockedCount = plan.TotalCount - plan.ReadyCount;
        HasBlocked = BlockedCount > 0;
        BlockedSummaryText = HasBlocked
            ? $"另有 {BlockedCount:N0} 个文件这次恢复不了，原因见下方。它们不会被改动。"
            : string.Empty;

        BlockedReasons = BuildBlockedReasons(plan);

        var preview = new List<string>(Math.Min(plan.ReadyCount, PreviewLimit));
        foreach (var item in plan.ReadyItems)
        {
            if (preview.Count >= PreviewLimit)
            {
                break;
            }

            preview.Add(item.OriginalPath);
        }

        PreviewPaths = preview;

        PreviewNoteText = plan.ReadyCount > preview.Count
            ? $"为避免界面卡顿，这里只列出前 {preview.Count:N0} 个，一共 {plan.ReadyCount:N0} 个。"
            : $"一共 {plan.ReadyCount:N0} 个。";

        TruncationText = plan.WasTruncated
            ? $"这一批还有更多文件（数据库里共 {plan.TotalUndoableCount:N0} 条），"
              + "本次只处理上面这些。恢复完可以再点一次「恢复文件」继续。"
            : string.Empty;

        BatchIdText = $"批次号：{plan.BatchId}";

        WarningText =
            "这些文件会从 Windows 回收站【搬回原来的完整路径】，"
            + "数据库状态也会改回「正常」。"
            + "\n\n【绝不会覆盖】原位置已经存在的文件："
            + "如果那个路径上已经有东西（哪怕是你自己刚放回去的），"
            + "这一个就会被跳过，你原来的文件一个字节都不会变。"
            + "\n\n如果原来的文件夹已经不在了，程序会【重新创建这个文件夹】。";
    }

    /// <summary>这次要执行的计划（只读）。</summary>
    public RestorePlan Plan { get; }

    public string ReadyCountText { get; }

    public string ReadyBytesText { get; }

    /// <summary>这次恢复不了的数量。</summary>
    public int BlockedCount { get; }

    public bool HasBlocked { get; }

    public string BlockedSummaryText { get; }

    /// <summary>不可恢复的原因（最多几条）。</summary>
    public IReadOnlyList<string> BlockedReasons { get; }

    /// <summary>待恢复文件路径的预览。</summary>
    public IReadOnlyList<string> PreviewPaths { get; }

    public string PreviewNoteText { get; }

    /// <summary>计划被上限截断时的说明。</summary>
    public string TruncationText { get; }

    public bool HasTruncation => !string.IsNullOrEmpty(TruncationText);

    public string BatchIdText { get; }

    public string WarningText { get; }

    private static IReadOnlyList<string> BuildBlockedReasons(RestorePlan plan)
    {
        var reasons = new List<string>();

        foreach (var item in plan.Items)
        {
            if (reasons.Count >= BlockedReasonLimit)
            {
                break;
            }

            if (item.State == RestorePlanItemState.Ready)
            {
                continue;
            }

            reasons.Add($"{item.Filename}：{item.Reason ?? RestorePlanItemStates.Describe(item.State)}");
        }

        if (plan.TotalCount - plan.ReadyCount > reasons.Count)
        {
            reasons.Add($"……还有 {plan.TotalCount - plan.ReadyCount - reasons.Count:N0} 个，原因类似。");
        }

        return reasons;
    }
}

/// <summary>恢复结果窗口里的一行：一个没成功的文件。</summary>
/// <param name="Filename">文件名。</param>
/// <param name="OriginalPath">回收前的原始路径。</param>
/// <param name="OutcomeText">「失败」/「跳过」/「未处理」。</param>
/// <param name="Reason">原因。</param>
public sealed record RestoreIssueRow(string Filename, string OriginalPath, string OutcomeText, string Reason);

/// <summary>
/// 恢复结果窗口的内容。
///
/// ============================================================
/// 【「恢复了几个」和「还有几个在回收站里」必须同时说】
/// ============================================================
/// 一次恢复可以部分成功。如果只报成功的数字，用户会以为整批都回来了，
/// 于是既不会去重试，也不会去回收站里找 —— 那些文件就真的被忘了。
/// 所以这里除了成功数，还必须给出「失败 + 跳过 + 未处理」的明细。
///
/// 本类【不含任何 WPF 引用】。
/// </summary>
public sealed class RestoreResultViewModel
{
    public RestoreResultViewModel(RestoreResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        Result = result;

        RestoredCountText = $"{result.Restored:N0} 个";
        RestoredBytesText = SizeText.Format(result.RestoredBytes);

        FailedCountText = $"{result.Failed:N0} 个";
        SkippedCountText = $"{result.Skipped:N0} 个";
        NotProcessedCountText = $"{result.NotProcessed:N0} 个";

        HasFailures = result.Failed > 0;
        HasSkipped = result.Skipped > 0;
        HasNotProcessed = result.NotProcessed > 0;

        // 只有「没成功」的那些才值得列出来 —— 成功的已经回到磁盘上了。
        Issues =
        [
            .. result.Items
                .Where(item => item.Outcome != RestoreItemOutcome.Restored)
                .Select(item => new RestoreIssueRow(
                    item.Filename,
                    item.OriginalPath,
                    DescribeOutcome(item.Outcome),
                    item.Reason ?? string.Empty))
        ];

        HasIssues = Issues.Count > 0;

        IssuesNoteText = HasIssues
            ? $"共 {Issues.Count:N0} 项没有恢复成功，明细见下方。它们仍然在回收站里，可以稍后重试。"
            : "没有失败项。";

        Cancelled = result.Cancelled;
        CancelledText = result.Cancelled
            ? $"已取消：还有 {result.NotProcessed:N0} 个文件没有被处理，它们保持原状。"
            : string.Empty;

        CreatedDirectoryText = result.CreatedDirectories > 0
            ? $"其中 {result.CreatedDirectories:N0} 个文件的父目录已经不存在，程序重新创建了它。"
            : string.Empty;

        HasCreatedDirectory = result.CreatedDirectories > 0;

        HeadlineText = BuildHeadline(result);

        BatchIdText = $"批次号：{result.BatchId}";
    }

    public RestoreResult Result { get; }

    /// <summary>一句话总结。</summary>
    public string HeadlineText { get; }

    public string RestoredCountText { get; }

    /// <summary>【实际】恢复的字节数。</summary>
    public string RestoredBytesText { get; }

    public string FailedCountText { get; }

    public string SkippedCountText { get; }

    public string NotProcessedCountText { get; }

    public bool HasFailures { get; }

    public bool HasSkipped { get; }

    public bool HasNotProcessed { get; }

    public bool HasIssues { get; }

    public bool Cancelled { get; }

    public string CancelledText { get; }

    public string CreatedDirectoryText { get; }

    public bool HasCreatedDirectory { get; }

    public string BatchIdText { get; }

    public IReadOnlyList<RestoreIssueRow> Issues { get; }

    public string IssuesNoteText { get; }

    private static string BuildHeadline(RestoreResult result)
    {
        if (result.TotalCount == 0)
        {
            return "没有需要恢复的文件。";
        }

        if (result.AllRestored)
        {
            return $"全部完成：{result.Restored:N0} 个文件已恢复到原来的位置。";
        }

        if (result.Restored == 0)
        {
            return "没有任何文件被恢复。回收站和磁盘上的一切都保持原样。";
        }

        return $"部分完成：{result.Restored:N0} 个已恢复，"
             + $"{result.Failed + result.Skipped + result.NotProcessed:N0} 个还在回收站里。";
    }

    private static string DescribeOutcome(RestoreItemOutcome outcome) => outcome switch
    {
        RestoreItemOutcome.Failed => "失败",
        RestoreItemOutcome.Skipped => "跳过",
        RestoreItemOutcome.NotProcessed => "未处理",
        _ => "已恢复",
    };
}
