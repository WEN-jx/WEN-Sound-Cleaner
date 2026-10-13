using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 恢复确认窗口 / 恢复结果窗口那两个视图模型的测试。
///
/// ============================================================
/// 【为什么值得单独测】
/// ============================================================
/// 这两个类不碰磁盘、不碰数据库，看起来「没什么可测的」——
/// 但它们决定的是用户在按下不可逆按钮【之前】能看到什么。
/// 尤其是「哪些恢复不了、为什么」这一段：
/// 少列一行，用户就会以为整批都会回来，然后对着「只恢复了 3 个」发懵。
///
/// 所以这里用【手工构造的计划与结果】把每一个分支都摆出来 ——
/// 这些状态在真实磁盘上很难稳定复现（要制造「回收站被清空」「目标被占用」），
/// 但它们的展示逻辑必须被测到。
///
/// 本类不需要 STA 线程：这两个视图模型是纯对象，不含任何 WPF 类型。
/// </summary>
public sealed class RestoreDialogViewModelTests
{
    // ================================================================
    // 确认窗口
    // ================================================================

    [Fact]
    public void ConfirmViewModel_ReportsHowManyCanBeRestored()
    {
        var plan = BuildPlan(
            Ready("E:\\SFX\\a.wav", 2048),
            Ready("E:\\SFX\\b.wav", 4096));

        var viewModel = new RestoreConfirmViewModel(plan);

        Assert.Equal("2 个", viewModel.ReadyCountText);
        Assert.Equal("6 KB", viewModel.ReadyBytesText);
        Assert.False(viewModel.HasBlocked);
        Assert.Empty(viewModel.BlockedReasons);
        Assert.Equal("一共 2 个。", viewModel.PreviewNoteText);
        Assert.Equal(["E:\\SFX\\a.wav", "E:\\SFX\\b.wav"], viewModel.PreviewPaths);
    }

    /// <summary>
    /// 恢复不了的那些必须被【逐条】列出来，而不是压成一句「无法恢复」。
    ///
    /// 四种原因对用户要做的事完全不同：回收站被清空过（拿不回来了）、
    /// 原位置有同名文件（大概率是自己恢复过）、数据对不上（条目损坏）、
    /// 路径不合法（网络位置）。
    /// </summary>
    [Fact]
    public void ConfirmViewModel_ListsEveryBlockedFileWithItsReason()
    {
        var plan = BuildPlan(
            Ready("E:\\SFX\\keep.wav", 1024),
            Blocked("E:\\SFX\\gone.wav", RestorePlanItemState.MissingFromRecycleBin, "回收站里找不到这个条目。"),
            Blocked("E:\\SFX\\occupied.wav", RestorePlanItemState.DestinationExists, "原位置已经有同名文件，不覆盖。"),
            Blocked("\\\\server\\share\\net.wav", RestorePlanItemState.Invalid, "网络位置不支持。"));

        var viewModel = new RestoreConfirmViewModel(plan);

        Assert.Equal("1 个", viewModel.ReadyCountText);
        Assert.Equal(3, viewModel.BlockedCount);
        Assert.True(viewModel.HasBlocked);
        Assert.Contains("另有 3 个文件这次恢复不了", viewModel.BlockedSummaryText, StringComparison.Ordinal);

        // 三条原因各占一行，而且都带着文件名 —— 用户得知道是哪一个。
        Assert.Equal(3, viewModel.BlockedReasons.Count);
        Assert.Contains(viewModel.BlockedReasons, line => line.Contains("gone.wav", StringComparison.Ordinal));
        Assert.Contains(viewModel.BlockedReasons, line => line.Contains("occupied.wav", StringComparison.Ordinal));
        Assert.Contains(viewModel.BlockedReasons, line => line.Contains("net.wav", StringComparison.Ordinal));

        // 原因用的是计划里那句具体说明，不是「无法恢复」四个字。
        Assert.Contains(
            viewModel.BlockedReasons,
            line => line.Contains("原位置已经有同名文件", StringComparison.Ordinal));

        // 只有 Ready 的会进预览 —— 恢复不了的不该出现在「即将恢复」的列表里。
        Assert.Equal(["E:\\SFX\\keep.wav"], viewModel.PreviewPaths);
    }

    [Fact]
    public void ConfirmViewModel_SaysNothingCanBeRestored_WhenNothingIsReady()
    {
        var plan = BuildPlan(
            Blocked("E:\\SFX\\a.wav", RestorePlanItemState.MissingFromRecycleBin, "回收站里找不到这个条目。"),
            Blocked("E:\\SFX\\b.wav", RestorePlanItemState.MissingFromRecycleBin, "回收站里找不到这个条目。"));

        var viewModel = new RestoreConfirmViewModel(plan);

        Assert.Equal("0 个", viewModel.ReadyCountText);
        Assert.Equal(2, viewModel.BlockedCount);
        Assert.Empty(viewModel.PreviewPaths);

        // 计划本身不空（有两行），只是没有一行能恢复 —— 这两种情况界面要说清楚。
        Assert.False(plan.IsEmpty);
        Assert.False(plan.HasReady);
    }

    /// <summary>超过预览上限时只列前 20 个，并明确说明还有多少没列出来。</summary>
    [Fact]
    public void ConfirmViewModel_LimitsThePreview()
    {
        var items = Enumerable
            .Range(0, 30)
            .Select(index => Ready($"E:\\SFX\\{index:D3}.wav", 1024))
            .ToArray();

        var viewModel = new RestoreConfirmViewModel(BuildPlan(items));

        Assert.Equal(RestoreConfirmViewModel.PreviewLimit, viewModel.PreviewPaths.Count);
        Assert.Contains("只列出前 20 个", viewModel.PreviewNoteText, StringComparison.Ordinal);
        Assert.Contains("一共 30 个", viewModel.PreviewNoteText, StringComparison.Ordinal);
    }

    /// <summary>计划被上限截断时必须说出来，否则用户以为这一批就这么点东西。</summary>
    [Fact]
    public void ConfirmViewModel_MentionsTruncation()
    {
        var plan = new RestorePlan("20260930-120000-ABC123", [Ready("E:\\SFX\\a.wav", 1024)], 500);

        var viewModel = new RestoreConfirmViewModel(plan);

        Assert.True(plan.WasTruncated);
        Assert.True(viewModel.HasTruncation);
        Assert.Contains("共 500 条", viewModel.TruncationText, StringComparison.Ordinal);
        Assert.Contains("再点一次", viewModel.TruncationText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 警告文案里必须同时出现两件最要紧的事：
    /// 「不覆盖」和「会补建文件夹」。
    /// </summary>
    [Fact]
    public void ConfirmViewModel_WarnsAboutOverwriteAndDirectoryCreation()
    {
        var viewModel = new RestoreConfirmViewModel(BuildPlan(Ready("E:\\SFX\\a.wav", 1024)));

        Assert.Contains("绝不会覆盖", viewModel.WarningText, StringComparison.Ordinal);
        Assert.Contains("重新创建这个文件夹", viewModel.WarningText, StringComparison.Ordinal);
    }

    // ================================================================
    // 结果窗口
    // ================================================================

    [Fact]
    public void ResultViewModel_ReportsAFullSuccess()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: false,
            [
                Restored("E:\\SFX\\a.wav", 2048),
                Restored("E:\\SFX\\b.wav", 4096),
            ]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.Equal("2 个", viewModel.RestoredCountText);
        Assert.Equal("6 KB", viewModel.RestoredBytesText);
        Assert.False(viewModel.HasIssues);
        Assert.Empty(viewModel.Issues);
        Assert.Equal("没有失败项。", viewModel.IssuesNoteText);
        Assert.Equal("全部完成：2 个文件已恢复到原来的位置。", viewModel.HeadlineText);
    }

    /// <summary>
    /// 部分成功：成功的那几个【不】列进明细，没成功的一个都不能漏。
    ///
    /// 这是最容易写错的地方 —— 把成功的也列进去，用户会以为出了问题；
    /// 漏掉失败的，用户以为全回来了。
    /// </summary>
    [Fact]
    public void ResultViewModel_ReportsPartialSuccess_AndListsOnlyTheProblems()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: false,
            [
                Restored("E:\\SFX\\ok1.wav", 1024),
                Restored("E:\\SFX\\ok2.wav", 1024),
                Restored("E:\\SFX\\ok3.wav", 1024),
                Failed("E:\\SFX\\locked.wav", 1024, "文件正被占用"),
                Skipped("E:\\SFX\\occupied.wav", 1024, "原位置已经有同名文件，未覆盖。"),
            ]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.Equal("3 个", viewModel.RestoredCountText);
        Assert.Equal("3 KB", viewModel.RestoredBytesText);
        Assert.Equal("1 个", viewModel.FailedCountText);
        Assert.Equal("1 个", viewModel.SkippedCountText);
        Assert.Equal("0 个", viewModel.NotProcessedCountText);

        // 明细里【只有】没成功的那两个。
        Assert.Equal(2, viewModel.Issues.Count);
        Assert.DoesNotContain(viewModel.Issues, row => row.Filename.StartsWith("ok", StringComparison.Ordinal));

        Assert.Contains(viewModel.Issues, row => row.OutcomeText == "失败" && row.Filename == "locked.wav");
        Assert.Contains(viewModel.Issues, row => row.OutcomeText == "跳过" && row.Filename == "occupied.wav");

        // 头部一句话必须把「还在回收站里」这件事说出来。
        Assert.Equal("部分完成：3 个已恢复，2 个还在回收站里。", viewModel.HeadlineText);
        Assert.Contains("仍然在回收站里", viewModel.IssuesNoteText, StringComparison.Ordinal);
    }

    [Fact]
    public void ResultViewModel_ReportsNothingRestored()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: false,
            [Failed("E:\\SFX\\a.wav", 1024, "拒绝访问")]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.Equal("0 个", viewModel.RestoredCountText);
        Assert.Equal("没有任何文件被恢复。回收站和磁盘上的一切都保持原样。", viewModel.HeadlineText);
    }

    /// <summary>取消之后必须说清「还有几个没轮到」，它们并没有失败。</summary>
    [Fact]
    public void ResultViewModel_ReportsCancellation()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: true,
            [
                Restored("E:\\SFX\\a.wav", 1024),
                NotProcessed("E:\\SFX\\b.wav", 1024),
                NotProcessed("E:\\SFX\\c.wav", 1024),
            ]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.True(viewModel.Cancelled);
        Assert.Equal("1 个", viewModel.RestoredCountText);
        Assert.Equal("2 个", viewModel.NotProcessedCountText);
        Assert.Contains("还有 2 个文件没有被处理", viewModel.CancelledText, StringComparison.Ordinal);
        Assert.Equal("部分完成：1 个已恢复，2 个还在回收站里。", viewModel.HeadlineText);
    }

    /// <summary>补建过目录时必须说出来 —— 磁盘上多出来的东西不能悄悄出现。</summary>
    [Fact]
    public void ResultViewModel_MentionsCreatedDirectories()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: false,
            [
                Restored("E:\\SFX\\a.wav", 1024, createdDirectory: true),
                Restored("E:\\SFX\\b.wav", 1024),
            ]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.True(viewModel.HasCreatedDirectory);
        Assert.Equal(1, result.CreatedDirectories);
        Assert.Contains("重新创建了它", viewModel.CreatedDirectoryText, StringComparison.Ordinal);
    }

    [Fact]
    public void ResultViewModel_SaysNothingWasCreated_WhenNoDirectoryWasNeeded()
    {
        var result = new RestoreResult(
            "20260930-120000-ABC123",
            cancelled: false,
            [Restored("E:\\SFX\\a.wav", 1024)]);

        var viewModel = new RestoreResultViewModel(result);

        Assert.False(viewModel.HasCreatedDirectory);
        Assert.Equal(string.Empty, viewModel.CreatedDirectoryText);
    }

    // ================================================================
    // 构造计划 / 结果的辅助
    // ================================================================

    private static RestorePlan BuildPlan(params RestorePlanItem[] items) =>
        new("20260930-120000-ABC123", items, items.Length);

    private static RestorePlanItem Ready(string path, long size) =>
        Item(path, size, RestorePlanItemState.Ready, "可以恢复");

    private static RestorePlanItem Blocked(string path, RestorePlanItemState state, string reason) =>
        Item(path, 1024, state, reason);

    private static RestorePlanItem Item(string path, long size, RestorePlanItemState state, string reason) =>
        new(
            FileId: 1,
            OriginalPath: path,
            TargetPath: path,
            Filename: System.IO.Path.GetFileName(path),
            FileSize: size,
            BatchId: "20260930-120000-ABC123",
            RecycledTime: new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Local),
            State: state,
            Reason: reason,
            RecycleBinItem: null);

    private static RestoreItemResult Restored(string path, long size, bool createdDirectory = false) =>
        new(1, path, System.IO.Path.GetFileName(path), size, RestoreItemOutcome.Restored, null, createdDirectory);

    private static RestoreItemResult Failed(string path, long size, string reason) =>
        new(1, path, System.IO.Path.GetFileName(path), size, RestoreItemOutcome.Failed, reason, false);

    private static RestoreItemResult Skipped(string path, long size, string reason) =>
        new(1, path, System.IO.Path.GetFileName(path), size, RestoreItemOutcome.Skipped, reason, false);

    private static RestoreItemResult NotProcessed(string path, long size) =>
        new(1, path, System.IO.Path.GetFileName(path), size, RestoreItemOutcome.NotProcessed, "已取消，未处理。", false);
}
