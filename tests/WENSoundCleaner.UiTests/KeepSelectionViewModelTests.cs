using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 6 · 「保留」选择的完整行为测试。
///
/// ============================================================
/// 【本阶段最核心的两条断言】
/// ============================================================
///   1. 选择只活在当前 Session 里 —— 切换 Group、翻页都不会丢，
///      但换一个视图模型（等价于重启程序）就什么都不剩；
///   2. 选择【不改数据库、不改磁盘上的任何文件】。
///
/// 第 2 条尤其重要：用户点了「保留」，程序唯一的变化就是内存里一个字典多了一项。
/// 真正的清理是 Stage 7 的事，而且必须由用户明确确认。
///
/// 数据全部来自临时目录里的真实扫描 + 真实 Hash，
/// 绝不碰 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
public sealed class KeepSelectionViewModelTests
{
    // ============================================================
    // 默认状态
    // ============================================================

    /// <summary>刚打开时一个选择都没有，组内每一行也都是「未选择」。</summary>
    [Fact]
    public async Task StartsEmpty_AndEveryRowDefaultsToNotKept()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        Assert.Equal(0, viewModel.KeepCount);
        Assert.False(viewModel.HasAnyKeep);
        Assert.False(viewModel.HasKeepInCurrentGroup);
        Assert.Empty(viewModel.KeepSnapshot);

        var group = await OpenGroupWithCopiesAsync(viewModel, 3);

        Assert.Equal(3, viewModel.GroupFiles.Count);
        Assert.All(viewModel.GroupFiles, row => Assert.False(row.IsKept));
        Assert.Null(viewModel.GetKeptFileId(group.FileHash));
    }

    // ============================================================
    // 选择一个文件
    // ============================================================

    [Fact]
    public async Task Keep_MarksTheFileAndReportsIt()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var group = await OpenGroupWithCopiesAsync(viewModel, 3);
        var chosen = viewModel.GroupFiles[1];

        // 这就是界面上点一下单选框会发生的事
        chosen.IsKept = true;

        Assert.True(chosen.IsKept);
        Assert.Equal(1, viewModel.KeepCount);
        Assert.True(viewModel.HasAnyKeep);
        Assert.True(viewModel.HasKeepInCurrentGroup);
        Assert.Equal(chosen.Id, viewModel.GetKeptFileId(group.FileHash));
    }

    /// <summary>一个组最多只能有一个保留：选了 B，A 必须自动取消。</summary>
    [Fact]
    public async Task Keep_SelectingAnotherFileUnchecksTheFirst()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var group = await OpenGroupWithCopiesAsync(viewModel, 3);
        var first = viewModel.GroupFiles[0];
        var third = viewModel.GroupFiles[2];

        first.IsKept = true;
        Assert.True(first.IsKept);

        third.IsKept = true;

        Assert.False(first.IsKept);
        Assert.True(third.IsKept);

        // 无论如何，标记为保留的永远只有一份
        Assert.Single(viewModel.GroupFiles, row => row.IsKept);
        Assert.Equal(1, viewModel.KeepCount);
        Assert.Equal(third.Id, viewModel.GetKeptFileId(group.FileHash));
    }

    /// <summary>不同组可以分别选择，互不干扰。</summary>
    [Fact]
    public async Task Keep_TracksMultipleGroupsSeparately()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var kick = await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;
        var kickKeptId = viewModel.GroupFiles[0].Id;

        var snare = await OpenGroupWithCopiesAsync(viewModel, 2);
        viewModel.GroupFiles[1].IsKept = true;
        var snareKeptId = viewModel.GroupFiles[1].Id;

        Assert.Equal(2, viewModel.KeepCount);
        Assert.Equal(kickKeptId, viewModel.GetKeptFileId(kick.FileHash));
        Assert.Equal(snareKeptId, viewModel.GetKeptFileId(snare.FileHash));
    }

    // ============================================================
    // 取消选择
    // ============================================================

    [Fact]
    public async Task ClearCurrentGroupKeep_RemovesOnlyThatGroup()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var kick = await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;

        var snare = await OpenGroupWithCopiesAsync(viewModel, 2);
        viewModel.GroupFiles[0].IsKept = true;

        Assert.Equal(2, viewModel.KeepCount);

        // 取消当前这一组（snare）
        viewModel.ClearCurrentGroupKeep();

        Assert.Equal(1, viewModel.KeepCount);
        Assert.Null(viewModel.GetKeptFileId(snare.FileHash));
        Assert.NotNull(viewModel.GetKeptFileId(kick.FileHash));
        Assert.All(viewModel.GroupFiles, row => Assert.False(row.IsKept));
        Assert.False(viewModel.HasKeepInCurrentGroup);
    }

    [Fact]
    public async Task ClearAllKeeps_RemovesEverything()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;

        await OpenGroupWithCopiesAsync(viewModel, 2);
        viewModel.GroupFiles[0].IsKept = true;

        Assert.Equal(2, viewModel.KeepCount);

        viewModel.ClearAllKeeps();

        Assert.Equal(0, viewModel.KeepCount);
        Assert.False(viewModel.HasAnyKeep);
        Assert.Empty(viewModel.KeepSnapshot);
        Assert.All(viewModel.GroupFiles, row => Assert.False(row.IsKept));
    }

    // ============================================================
    // 跨 Group / 跨页保持
    // ============================================================

    /// <summary>切走再切回来，之前的选择必须还在。</summary>
    [Fact]
    public async Task Selection_SurvivesGroupSwitch()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var kick = await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[1].IsKept = true;
        var keptId = viewModel.GroupFiles[1].Id;

        // 切到另一组
        await OpenGroupWithCopiesAsync(viewModel, 2);
        Assert.Equal(1, viewModel.KeepCount);

        // 切回原来那一组
        await OpenGroupAsync(viewModel, kick);

        var restored = viewModel.GroupFiles.Single(row => row.Id == keptId);
        Assert.True(restored.IsKept);
        Assert.True(viewModel.HasKeepInCurrentGroup);
        Assert.Equal(1, viewModel.KeepCount);
    }

    /// <summary>翻页不会弄丢选择；翻回来之后仍然看得到。</summary>
    [Fact]
    public async Task Selection_SurvivesPagingAndReturning()
    {
        using var fixture = new DuplicateFixture();

        // 6 个组，每组 2 份，内容各不相同
        for (var i = 0; i < 6; i++)
        {
            fixture.CreateCopies($"g{i}", count: 2, size: 1000 + i * 100, fill: (byte)(i + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        viewModel.PageSize = 2;

        await viewModel.ApplyPageSizeAsync();
        Assert.Equal(2, viewModel.Groups.Count);

        // 第 1 页选一个
        var firstPageGroup = await OpenGroupAtIndexAsync(viewModel, 0);
        viewModel.GroupFiles[0].IsKept = true;
        var keptOnFirstPage = viewModel.GroupFiles[0].Id;

        // 翻到第 2 页再选一个
        await viewModel.GoToNextPageAsync();
        Assert.Equal(2, viewModel.Groups.Count);

        await OpenGroupAtIndexAsync(viewModel, 0);
        viewModel.GroupFiles[1].IsKept = true;

        Assert.Equal(2, viewModel.KeepCount);

        // 翻回第 1 页
        await viewModel.GoToPreviousPageAsync();

        var sameGroup = viewModel.Groups.Single(g => g.FileHash == firstPageGroup.FileHash);
        await OpenGroupAsync(viewModel, sameGroup);

        Assert.True(viewModel.GroupFiles.Single(row => row.Id == keptOnFirstPage).IsKept);
        Assert.Equal(2, viewModel.KeepCount);
    }

    /// <summary>重新统计（刷新）不该抹掉用户已经做出的决定。</summary>
    [Fact]
    public async Task Selection_SurvivesRefresh()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var group = await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;
        var keptId = viewModel.GroupFiles[0].Id;

        await viewModel.RefreshAsync();

        Assert.Equal(1, viewModel.KeepCount);
        Assert.Equal(keptId, viewModel.GetKeptFileId(group.FileHash));
    }

    // ============================================================
    // Session 语义：关掉就没了
    // ============================================================

    /// <summary>
    /// 选择只活在当前程序运行期间。
    ///
    /// 换一个全新的视图模型，等价于关掉程序再打开 ——
    /// 上一次的选择必须一点都不剩，因为选择根本没有被持久化过。
    /// </summary>
    [Fact]
    public async Task Selection_IsSessionOnly_AFreshViewModelStartsEmpty()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var first = fixture.ViewModel;
        await first.LoadPageAsync(1);

        await OpenGroupWithCopiesAsync(first, 3);
        first.GroupFiles[0].IsKept = true;

        Assert.Equal(1, first.KeepCount);

        // 全新的视图模型 = 重新打开程序
        var second = new DuplicateViewModel(fixture.Services.Files, fixture.Services.Cleanup);
        await second.LoadPageAsync(1);

        Assert.Equal(0, second.KeepCount);
        Assert.False(second.HasAnyKeep);
        Assert.Empty(second.KeepSnapshot);

        await OpenGroupWithCopiesAsync(second, 3);
        Assert.All(second.GroupFiles, row => Assert.False(row.IsKept));
    }

    // ============================================================
    // 安全：选择不改数据库、不改磁盘
    // ============================================================

    /// <summary>
    /// 用户点「保留」不能对数据库产生任何影响。
    ///
    /// 具体来说：不产生 UPDATE Files、不产生 INSERT Operations、不产生 DELETE Files。
    /// 这里用「整库指纹」来断言，一次覆盖三张表的所有列。
    /// </summary>
    [Fact]
    public async Task Keep_DoesNotChangeTheDatabase()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var before = fixture.DatabaseFingerprint();
        var rowsBefore = fixture.RowCounts();

        // 一堆「用户操作」：选择、换选、跨组选择、取消、再选、翻页
        await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;
        viewModel.GroupFiles[2].IsKept = true;
        viewModel.ClearCurrentGroupKeep();

        await OpenGroupWithCopiesAsync(viewModel, 2);
        viewModel.GroupFiles[0].IsKept = true;

        await viewModel.GoToNextPageAsync();
        await viewModel.GoToPreviousPageAsync();

        await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[1].IsKept = true;
        viewModel.ClearAllKeeps();

        var after = fixture.DatabaseFingerprint();
        var rowsAfter = fixture.RowCounts();

        Assert.Equal(before, after);
        Assert.Equal(rowsBefore, rowsAfter);

        // 明确一点：本阶段绝不会往 Operations 表里写任何东西
        Assert.Equal(0, rowsAfter.Operations);
    }

    /// <summary>
    /// 整个 Stage 6 不修改任何真实音频文件：不改名、不移动、不删除、不改内容与时间戳。
    /// </summary>
    [Fact]
    public async Task Keep_DoesNotTouchAnyFileOnDisk()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("kick", count: 3, size: 4000, fill: 11);
        fixture.CreateCopies("snare", count: 2, size: 2000, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var viewModel = fixture.ViewModel;
        await viewModel.LoadPageAsync(1);

        var before = fixture.DiskFingerprint();

        await OpenGroupWithCopiesAsync(viewModel, 3);
        viewModel.GroupFiles[0].IsKept = true;

        await OpenGroupWithCopiesAsync(viewModel, 2);
        viewModel.GroupFiles[1].IsKept = true;

        viewModel.ClearAllKeeps();

        var after = fixture.DiskFingerprint();

        Assert.Equal(before, after);

        // 文件数量也没变（没有多出副本、也没有少掉）
        Assert.Equal(5, fixture.AudioFileCount());
    }

    // ============================================================
    // 辅助
    // ============================================================

    private static DuplicateGroupRow GroupWithCopies(DuplicateViewModel viewModel, long copies) =>
        viewModel.Groups.Single(group => group.CopyCount == copies);

    private static async Task<DuplicateGroupRow> OpenGroupWithCopiesAsync(
        DuplicateViewModel viewModel,
        long copies)
    {
        var group = GroupWithCopies(viewModel, copies);
        await OpenGroupAsync(viewModel, group);
        return group;
    }

    private static async Task<DuplicateGroupRow> OpenGroupAtIndexAsync(
        DuplicateViewModel viewModel,
        int index)
    {
        var group = viewModel.Groups[index];
        await OpenGroupAsync(viewModel, group);
        return group;
    }

    private static async Task OpenGroupAsync(DuplicateViewModel viewModel, DuplicateGroupRow group)
    {
        viewModel.SelectedGroup = group;
        await viewModel.SelectGroupAsync();
    }
}
