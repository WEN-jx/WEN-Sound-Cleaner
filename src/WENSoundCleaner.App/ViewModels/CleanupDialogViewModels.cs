using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 清理确认窗口的内容。
///
/// ============================================================
/// 【这个窗口存在的意义】
/// ============================================================
/// 它是整条链路上唯一不可逆的那一步之前的最后一道闸门。
/// 用户在这里看到的三个数字必须来自【当前真实的计划】：
///   · 已选择保留的重复组：几组
///   · 将发送到回收站的文件：几个
///   · 理论释放空间：多少
/// 绝不能拿整个数据库的「重复文件总数 / 理论可释放总量」来充数 ——
/// 那是「如果全都清理」的数字，不是「你这次选了什么」的数字。
///
/// ============================================================
/// 【为什么不在这个窗口里列出全部文件】
/// ============================================================
/// 计划里可能有几千个文件。为了显示列表而把它们全部变成界面对象，
/// 会让「弹个确认框」变成一次几秒钟的卡顿。
/// 所以只列前 <see cref="PreviewLimit"/> 个，剩下的用一句话说明。
/// 这些路径本来就已经在计划里了，展示它们不产生任何额外查询。
///
/// 本类【不含任何 WPF 引用】。
/// </summary>
public sealed class CleanupConfirmViewModel
{
    /// <summary>最多预览多少个文件路径。</summary>
    public const int PreviewLimit = 20;

    /// <summary>最多列几条跳过原因。</summary>
    private const int SkippedReasonLimit = 5;

    public CleanupConfirmViewModel(CleanupPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        Plan = plan;

        GroupCountText = $"{plan.GroupCount:N0} 组";
        FileCountText = $"{plan.FileCount:N0} 个";
        TotalBytesText = SizeText.Format(plan.TotalBytes);

        SkippedGroupCount = plan.SkippedGroups.Count;
        HasSkippedGroups = plan.SkippedGroups.Count > 0;
        SkippedSummaryText = HasSkippedGroups
            ? $"另有 {plan.SkippedGroups.Count:N0} 组会被跳过（原因见下方），它们不会被清理。"
            : string.Empty;

        SkippedReasons =
        [
            .. plan.SkippedGroups
                .Take(SkippedReasonLimit)
                .Select(group => $"{Shorten(group.FileHash)}：{group.Reason}")
        ];

        var preview = new List<string>(Math.Min(plan.FileCount, PreviewLimit));
        foreach (var item in plan.Items)
        {
            if (preview.Count >= PreviewLimit)
            {
                break;
            }

            preview.Add(item.FullPath);
        }

        PreviewPaths = preview;

        PreviewNoteText = plan.FileCount > preview.Count
            ? $"为避免界面卡顿，这里只列出前 {preview.Count:N0} 个，一共 {plan.FileCount:N0} 个。"
            : $"一共 {plan.FileCount:N0} 个。";

        WarningText =
            "这些文件会被【移动到 Windows 回收站】，不是永久删除 —— " +
            "事后可以在资源管理器里还原。" +
            "\n被标记为「保留」的那一份永远不会出现在这个计划里。" +
            "\n本阶段【没有】撤销功能，请确认后再继续。";
    }

    /// <summary>这次要执行的计划（只读）。</summary>
    public CleanupPlan Plan { get; }

    public string GroupCountText { get; }

    public string FileCountText { get; }

    public string TotalBytesText { get; }

    /// <summary>会被跳过的组数。</summary>
    public int SkippedGroupCount { get; }

    public bool HasSkippedGroups { get; }

    public string SkippedSummaryText { get; }

    /// <summary>跳过原因（最多几条）。</summary>
    public IReadOnlyList<string> SkippedReasons { get; }

    /// <summary>待处理文件路径的预览。</summary>
    public IReadOnlyList<string> PreviewPaths { get; }

    public string PreviewNoteText { get; }

    public string WarningText { get; }

    private static string Shorten(string hash) =>
        string.IsNullOrEmpty(hash) || hash.Length <= 16
            ? hash
            : string.Concat(hash.AsSpan(0, 16), "…");
}

/// <summary>清理结果窗口里的一行：一个没成功的文件。</summary>
/// <param name="Filename">文件名。</param>
/// <param name="FullPath">完整路径。</param>
/// <param name="OutcomeText">「失败」还是「未执行」。</param>
/// <param name="Reason">原因。</param>
public sealed record CleanupIssueRow(string Filename, string FullPath, string OutcomeText, string Reason);

/// <summary>
/// 清理结果窗口的内容。
///
/// ============================================================
/// 【理论 vs 实际，必须分清楚】
/// ============================================================
/// 确认窗口上的「理论释放空间」是【打算】释放多少；
/// 这里的「实际释放空间」只累加【真的进了回收站】的文件。
/// 部分失败的时候这两个数字不一样 —— 界面必须把实际值单独说出来，
/// 否则用户会以为空间已经回来了。
///
/// 本类【不含任何 WPF 引用】。
/// </summary>
public sealed class CleanupResultViewModel
{
    public CleanupResultViewModel(CleanupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        Result = result;

        SucceededCountText = $"{result.SucceededCount:N0} 个";
        SucceededBytesText = SizeText.Format(result.SucceededBytes);
        FailedCountText = $"{result.FailedCount:N0} 个";
        FailedBytesText = SizeText.Format(result.FailedBytes);
        SkippedCountText = $"{result.SkippedCount:N0} 个";
        SkippedBytesText = SizeText.Format(result.SkippedBytes);

        HasFailures = result.FailedCount > 0;
        HasSkipped = result.SkippedCount > 0;
        HasIssues = result.Issues.Count > 0;

        Cancelled = result.Cancelled;
        CancelledText = result.Cancelled
            ? $"已取消：还有 {result.NotProcessedCount:N0} 个文件没有被处理，它们保持原状。"
            : string.Empty;

        HeadlineText = BuildHeadline(result);

        BatchIdText = $"批次号：{result.BatchId}";

        Issues =
        [
            .. result.Issues.Select(item => new CleanupIssueRow(
                item.Filename,
                item.FullPath,
                DescribeOutcome(item.Outcome),
                item.Reason ?? string.Empty))
        ];

        IssuesNoteText = HasIssues
            ? $"共 {result.Issues.Count:N0} 项没有成功，明细见下方。"
            : "没有失败项。";
    }

    public CleanupResult Result { get; }

    /// <summary>一句话总结。</summary>
    public string HeadlineText { get; }

    public string SucceededCountText { get; }

    /// <summary>【实际】释放的空间。</summary>
    public string SucceededBytesText { get; }

    public string FailedCountText { get; }

    public string FailedBytesText { get; }

    public string SkippedCountText { get; }

    public string SkippedBytesText { get; }

    public bool HasFailures { get; }

    public bool HasSkipped { get; }

    public bool HasIssues { get; }

    public bool Cancelled { get; }

    public string CancelledText { get; }

    public string BatchIdText { get; }

    public IReadOnlyList<CleanupIssueRow> Issues { get; }

    public string IssuesNoteText { get; }

    private static string BuildHeadline(CleanupResult result)
    {
        if (result.TotalCount == 0)
        {
            return "没有需要清理的文件。";
        }

        if (result.SucceededCount == result.TotalCount)
        {
            return $"全部完成：{result.SucceededCount:N0} 个文件已发送到 Windows 回收站。";
        }

        if (result.NothingSucceeded)
        {
            return "没有任何文件被发送到回收站。磁盘上一切照旧。";
        }

        return $"部分完成：{result.SucceededCount:N0} 个已发送到回收站，"
             + $"{result.FailedCount + result.SkippedCount:N0} 个没有处理。";
    }

    private static string DescribeOutcome(CleanupItemOutcome outcome) => outcome switch
    {
        CleanupItemOutcome.Failed => "失败",
        CleanupItemOutcome.Skipped => "未执行",
        CleanupItemOutcome.NotProcessed => "未处理",
        _ => "成功",
    };
}
