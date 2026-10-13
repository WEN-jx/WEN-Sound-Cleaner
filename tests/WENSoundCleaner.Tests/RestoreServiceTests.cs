using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// <see cref="RestoreService"/> 的测试。
///
/// ============================================================
/// 【这一组测试真的会搬文件】
/// ============================================================
/// 用的搬运器是【真的】<see cref="RestoreFileMover"/>（底层 File.Move），
/// 回收站是一个临时目录里的假回收站。也就是说：
/// 文件真的从回收站目录被搬回了原位置，内容逐字节比对过。
///
/// 只有两件事是假的：调用 Windows 回收站 API、以及「回收站目录在哪」。
/// 全程在临时目录里，不会碰真实数据库，也不会往用户的回收站里放东西。
/// </summary>
public sealed class RestoreServiceTests
{
    private const string BatchA = "20260929-170548-AAAAAA";
    private const string BatchB = "20260929-180000-BBBBBB";

    // ================================================================
    // 找可撤销的批次
    // ================================================================

    [Fact]
    public async Task FindUndoableBatches_IsEmpty_BeforeAnythingWasRecycled()
    {
        using var fixture = new RestoreFixture();
        fixture.CreateDuplicateGroup("alpha", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        Assert.Empty(await fixture.Restore.FindUndoableBatchesAsync());
    }

    [Fact]
    public async Task FindUndoableBatches_FindsTheBatchAfterARealCleanup()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var candidates = await fixture.Restore.FindUndoableBatchesAsync();

        var candidate = Assert.Single(candidates);
        Assert.Equal(2, candidate.FileCount);
        Assert.True(candidate.TotalBytes > 0);
    }

    [Fact]
    public async Task FindUndoableBatches_ExcludesRowsWhereTheRecycleFailed()
    {
        using var fixture = new RestoreFixture();
        var paths = await ScanGroupAsync(fixture);

        // 一次「失败」的清理：文件没进回收站，FileStatus 仍然是 ACTIVE。
        // 整批只有这一条，所以这一批压根不该出现在候选里。
        fixture.AddRecycleOperation(paths[1], BatchA, FileStatuses.Active);

        Assert.Empty(await fixture.Restore.FindUndoableBatchesAsync());
    }

    [Fact]
    public async Task FindUndoableBatches_ExcludesRowsThatWereSkipped()
    {
        using var fixture = new RestoreFixture();
        var paths = await ScanGroupAsync(fixture);

        fixture.AddRecycleOperation(paths[1], BatchA, FileStatuses.Active);

        // 跳过和失败在数据库里长得一样（FileStatus 没变），
        // 所以这里断言的是「两种都不会被当成可撤销」。
        Assert.Empty(await fixture.Restore.FindUndoableBatchesAsync());
    }

    /// <summary>
    /// 一批里【既有成功也有失败】时，成功的那几条照样可以撤销 ——
    /// 失败的行不该把整批一起拖下水。
    /// </summary>
    [Fact]
    public async Task FindUndoableBatches_KeepsTheSuccessfulRows_InAMixedBatch()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 同一批里再塞一条失败的记录（例如某个文件当时被占用）。
        fixture.AddRecycleOperation(paths[0], BatchA, FileStatuses.Active);

        var candidate = Assert.Single(await fixture.Restore.FindUndoableBatchesAsync());

        Assert.Equal(BatchA, candidate.BatchId);

        // 只数真正成功的那两条。
        Assert.Equal(2, candidate.FileCount);
    }

    [Fact]
    public async Task FindUndoableBatches_ExcludesABatchThatWasAlreadyRestored()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);
        Assert.Equal(2, result.Restored);

        // 已经恢复过的批次不许再撤销一次。
        Assert.Empty(await fixture.Restore.FindUndoableBatchesAsync());
    }

    [Fact]
    public async Task FindUndoableBatches_ExcludesTheOlderBatch_WhenTheSamePathWasRecycledAgain()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 批次 A 回收 → 撤销 → 又被批次 B 回收。
        var planA = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(planA);

        fixture.RecycleMany([paths[1], paths[2]], batchId: BatchB);

        var candidates = await fixture.Restore.FindUndoableBatchesAsync();

        // 只能看到 B。A 的那两条记录还在，但它们已经不是「最新的成功回收」了。
        var candidate = Assert.Single(candidates);
        Assert.Equal(BatchB, candidate.BatchId);
    }

    [Fact]
    public async Task FindUndoableBatches_CountsAPathOnce_EvenWhenTwoLibrariesShareIt()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 把 paths[1] 再挂到第二个音频库上，状态同样是 DELETED。
        fixture.AddSecondLibrarySharing(paths[1]);

        var candidates = await fixture.Restore.FindUndoableBatchesAsync();

        // 物理上只有一个文件，所以「这一批还能撤几个」只能是 2 个 / 4096 字节 ——
        // 不能因为「两条 Files 记录都指向它」就数成 3 个 / 6144 字节。
        var candidate = Assert.Single(candidates);
        Assert.Equal(BatchA, candidate.BatchId);
        Assert.Equal(2, candidate.FileCount);
        Assert.Equal(4096, candidate.TotalBytes);

        // 建计划那一边：Files 是按路径 LEFT JOIN 回来的，所以同一个路径的两条记录
        // 会让操作行出现两次。真正的安全性质是「同一个路径【只恢复一次】」——
        // 多出来的那一条会被标成 Invalid，而不是真的去搬两次文件。
        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        Assert.Equal(2, plan.ReadyCount);

        var duplicate = Assert.Single(
            plan.Items, item => item.State == RestorePlanItemState.Invalid);
        Assert.Contains("出现了多次", duplicate.Reason, StringComparison.Ordinal);

        // 去重是靠这个集合做的，不是靠 SQL —— 所以这条断言才是真正要守的东西。
        Assert.Equal(2, plan.ReadyItems.Select(item => item.TargetPath).Distinct().Count());
    }

    [Fact]
    public async Task FindUndoableBatches_KeepsTheBatch_AfterAFailedRestoreAttempt()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 第一个文件搬不动（例如被占用），第二个正常。
        fixture.UseMover(FakeRestoreFileMover.FailsFor([paths[1]]));

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Failed);

        // 【关键】失败的尝试不许把这一批永久踢出候选 ——
        // 用户把占用解除之后必须还能再撤一次。
        var candidate = Assert.Single(await fixture.Restore.FindUndoableBatchesAsync());
        Assert.Equal(BatchA, candidate.BatchId);
        Assert.Equal(1, candidate.FileCount);
    }

    [Fact]
    public async Task FindUndoableBatches_OrdersNewestFirst()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture, batchId: BatchA);

        fixture.RecycleOne(paths[0], deletedTime: DateTime.Now.AddMinutes(1), batchId: BatchB);

        var candidates = await fixture.Restore.FindUndoableBatchesAsync();

        Assert.Equal(2, candidates.Count);
        Assert.Equal(BatchB, candidates[0].BatchId);
        Assert.Equal(BatchA, candidates[1].BatchId);
    }

    // ================================================================
    // 建计划：只读
    // ================================================================

    [Fact]
    public async Task BuildPlan_DoesNotModifyTheDatabaseOrTheDisk()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var beforeDb = fixture.DatabaseFingerprint();
        var beforeBin = BinFingerprint(fixture);

        await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.Equal(beforeDb, fixture.DatabaseFingerprint());
        Assert.Equal(beforeBin, BinFingerprint(fixture));
        Assert.False(File.Exists(paths[1]));
        Assert.False(File.Exists(paths[2]));
    }

    [Fact]
    public async Task BuildPlan_MarksEverythingReady_WhenTheBinMatches()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.Equal(2, plan.TotalCount);
        Assert.Equal(2, plan.ReadyCount);
        Assert.Equal(2, plan.ReadyItems.Count);
        Assert.True(plan.HasReady);
        Assert.False(plan.WasTruncated);
        Assert.Null(plan.DescribeBlocked());

        foreach (var item in plan.Items)
        {
            Assert.Equal(RestorePlanItemState.Ready, item.State);
            Assert.Null(item.Reason);
            Assert.NotNull(item.RecycleBinItem);

            // 本阶段目标路径永远等于原始路径。
            Assert.Equal(item.OriginalPath, item.TargetPath);
        }
    }

    [Fact]
    public async Task BuildPlan_IsEmpty_ForAnUnknownBatch()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest("不存在-的-批次"));

        Assert.True(plan.IsEmpty);
        Assert.False(plan.HasReady);
        Assert.Equal(0, plan.TotalUndoableCount);
    }

    [Fact]
    public async Task BuildPlan_MarksDestinationExists_WhenTheFileIsBackAtItsOriginalPlace()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 用户自己手动把文件恢复了（或者另放了一个同名文件）。
        File.WriteAllBytes(paths[1], [1, 2, 3, 4]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.DestinationExists, item.State);
        Assert.Contains("未覆盖", item.Reason, StringComparison.Ordinal);
        Assert.Equal(1, plan.ReadyCount);
    }

    [Fact]
    public async Task BuildPlan_MarksDestinationExists_WhenOnlyTheMetadataIsGoneButTheFileIsBack()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 用户手动恢复：$I 和 $R 都没了，但原位置有文件。
        RemoveBinEntry(fixture, paths[1]);
        File.WriteAllBytes(paths[1], [9, 9, 9]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.Equal(RestorePlanItemState.DestinationExists, ItemFor(plan, paths[1]).State);
    }

    [Fact]
    public async Task BuildPlan_MarksMissingFromRecycleBin_WhenTheUserEmptiedIt()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        RemoveBinEntry(fixture, paths[1]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.MissingFromRecycleBin, item.State);
        Assert.Contains("找不到", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksMissingFromRecycleBin_WhenOnlyTheDataFileIsGone()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var entry = EntryFor(fixture, paths[1]);
        File.Delete(entry.DataPath);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.Equal(RestorePlanItemState.MissingFromRecycleBin, ItemFor(plan, paths[1]).State);
    }

    [Fact]
    public async Task BuildPlan_MarksMismatch_WhenTheDataFileSizeDiffersFromTheMetadata()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // $I 说 2048 字节，$R 里其实只有 10 字节。
        var entry = EntryFor(fixture, paths[1]);
        File.WriteAllBytes(entry.DataPath, new byte[10]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Mismatch, item.State);
        Assert.Contains("不一致", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksMismatch_WhenTheRecordedSizeDiffersFromTheMetadata()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 再造一条「同一个路径、但记录里大小是 999」的清理记录。
        fixture.AddRecycleOperation(paths[1], BatchA, FileStatuses.Deleted, fileSize: 999);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Mismatch, item.State);
        Assert.Contains("大小对不上", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksMismatch_WhenTheOnlyEntryIsHoursOffInTime()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        RemoveBinEntry(fixture, paths[1]);

        // 只剩一个 3 小时前的历史条目 —— 那不是这一次清理留下的。
        RecycleBinFixture.WriteMetadataOnly(
            fixture.BinFolder, paths[1], new FileInfo(EntryFor(fixture, paths[2]).DataPath).Length,
            DateTime.Now.AddHours(-3), suffix: "OLD001");

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Mismatch, item.State);
        Assert.Contains("容差", item.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// 同一个路径被清理过多次时，必须挑中【真正对应的那一个】。
    /// 这是整个匹配逻辑里最容易做错的地方：只看路径的话，
    /// 会挑中一个早就没了的旧条目，然后把「数据不在」误判成「用户清空过回收站」。
    /// </summary>
    [Fact]
    public async Task BuildPlan_PicksTheEntryClosestInTime_WhenTheSamePathHasHistory()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 先造一个 3 小时前的历史条目（只有 $I，没有 $R —— 数据早就没了）。
        RecycleBinFixture.WriteMetadataOnly(
            fixture.BinFolder, paths[1], 2048, DateTime.Now.AddHours(-3), suffix: "OLD001");

        // 再让「这一次」真的把它回收一遍。
        // 文件要先回到磁盘上 —— 模拟「上一次撤销把文件还回去了，用户又删了一次」，
        // 这正是同一个路径会有多条 $I 的真实成因。
        File.WriteAllBytes(paths[1], new byte[2048]);
        var current = fixture.RecycleOne(paths[1], deletedTime: DateTime.Now.AddMinutes(2), batchId: BatchA);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Ready, item.State);
        Assert.Equal(current.MetadataPath, item.RecycleBinItem!.MetadataPath);
        Assert.DoesNotContain("OLD001", item.RecycleBinItem.MetadataPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksInvalid_ForNetworkPaths()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        fixture.UseLocator(FakeRecycleBinLocator.Unsupported());

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        foreach (var item in plan.Items)
        {
            Assert.Equal(RestorePlanItemState.Invalid, item.State);
            Assert.Contains("网络位置", item.Reason, StringComparison.Ordinal);
        }

        Assert.Equal(0, plan.ReadyCount);
    }

    [Fact]
    public async Task BuildPlan_MarksInvalid_WhenTheFileRecordIsGone()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        DeleteFileRecord(fixture, paths[1]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Invalid, item.State);
        Assert.Contains("记录已经不存在", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksInvalid_WhenTheFileStatusIsNoLongerDeleted()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        fixture.Db.UpdateFileStatus(fixture.IdOf(paths[1]), FileStatuses.Active);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Invalid, item.State);
        Assert.Contains("不是已删除", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksInvalid_WhenTheOperationHasNoFileSize()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        fixture.AddRecycleOperation(paths[1], BatchA, FileStatuses.Deleted, fileSize: null);

        // 把原来那条带大小的记录删掉，只留下没有大小的那一条。
        DeleteRecycleOperationFor(fixture, paths[1], keepNewest: true);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Invalid, item.State);
        Assert.Contains("没有文件大小", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_MarksInvalid_ForADirectoryEntry()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        // 把 $R 换成目录。
        var entry = EntryFor(fixture, paths[1]);
        File.Delete(entry.DataPath);
        Directory.CreateDirectory(entry.DataPath);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var item = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.Invalid, item.State);
        Assert.Contains("目录", item.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPlan_ReportsTruncation_WhenTheBatchIsBiggerThanTheLimit()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        fixture.Restore.MaxPlanItems = 1;

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.Equal(1, plan.TotalCount);
        Assert.Equal(2, plan.TotalUndoableCount);
        Assert.True(plan.WasTruncated);
        Assert.Equal(1, plan.ReadyCount);
    }

    [Fact]
    public async Task BuildPlan_DescribesWhyItemsAreBlocked()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        RemoveBinEntry(fixture, paths[1]);
        File.WriteAllBytes(paths[2], [7, 7, 7]);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        Assert.False(plan.HasReady);

        var summary = plan.DescribeBlocked();
        Assert.NotNull(summary);
        Assert.Contains("回收站里已经找不到", summary, StringComparison.Ordinal);
        Assert.Contains("原位置已经有同名文件", summary, StringComparison.Ordinal);
    }

    // ================================================================
    // 执行：真的把文件搬回来
    // ================================================================

    [Fact]
    public async Task Execute_RestoresTheFileToItsOriginalPath()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var original = File.ReadAllBytes(EntryFor(fixture, paths[1]).DataPath);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(2, result.Restored);
        Assert.True(result.AllRestored);

        // 内容逐字节一致 —— 恢复不是「造一个大小相同的空文件」。
        Assert.Equal(original, File.ReadAllBytes(paths[1]));
        Assert.Equal(original, File.ReadAllBytes(paths[2]));
    }

    [Fact]
    public async Task Execute_SetsTheStatusBackToActive()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[2]));
    }

    [Fact]
    public async Task Execute_MakesTheDuplicateGroupAppearAgain()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var keepId = fixture.IdOf(paths[0]);
        var hash = fixture.HashOfPath(paths[0])!;

        // 清理之后这一组只剩保留文件，已经不是重复组了。
        Assert.Single(fixture.Db.GetFilesByHash(hash));

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(plan);

        // 恢复之后重复组【自动】重新出现 —— 靠的是 Stage 5 那条 SQL，
        // 不需要我们手工去建组。
        Assert.Equal(3, fixture.Db.GetFilesByHash(hash).Count);
        Assert.Single(fixture.Db.GetDuplicateHashGroupsPaged(1, 10).Items);
        Assert.Equal(keepId, fixture.IdOf(paths[0]));
    }

    [Fact]
    public async Task Execute_WritesOneRestoreOperationPerFile()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        var rows = fixture.OperationsOf(result.BatchId);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(OperationTypes.Restore, row.OperationType));
        Assert.All(rows, row => Assert.Equal(FileStatuses.Active, row.FileStatus));

        // 原始路径写回收前的位置，目标路径写实际恢复到的位置。
        Assert.All(rows, row => Assert.Equal(row.OriginalPath, row.TargetPath));
        Assert.All(rows, row => Assert.Contains("恢复到原位置", row.Note, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_DoesNotRehashAnything()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var before = fixture.HashFingerprint();

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(plan);

        // 恢复只比对大小，绝不重算 SHA-256。
        Assert.Equal(before, fixture.HashFingerprint());
    }

    [Fact]
    public async Task Execute_OnlyTouchesStatusAndOperations()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(plan);

        // 只有被恢复的那两个文件状态变了；保留文件从来没被动过。
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[0]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[2]));

        Assert.Single(fixture.Db.GetLibraries());
        Assert.Equal(3, fixture.Db.GetFilesByLibrary(fixture.Library.Id).Count);
    }

    [Fact]
    public async Task Execute_LeavesTheRecycleBinEntriesInPlace()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var metadataBefore = fixture.MetadataCount();
        var dataBefore = fixture.DataCount();

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        await fixture.Restore.ExecuteAsync(plan);

        // 恢复【不是】删掉 $I / $R —— 程序从不永久删除任何东西。
        // 数据文件被搬走了，但元数据一个都不许少。
        Assert.Equal(metadataBefore, fixture.MetadataCount());
        Assert.Equal(dataBefore - 2, fixture.DataCount());
    }

    [Fact]
    public async Task Execute_CreatesTheMissingParentDirectory_AndRecordsIt()
    {
        using var fixture = new RestoreFixture();

        // 放进子目录是必须的：假回收站就在临时根目录下，
        // 如果这一组文件也在根目录，下面那句递归删除会把回收站一起删掉，
        // 测出来的就变成「回收站被清空」了。
        var paths = await SetUpGroupAsync(fixture, subdirectory: "alpha");

        // 用户把整个文件夹删掉了。
        Directory.Delete(Path.GetDirectoryName(paths[1])!, recursive: true);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        Assert.Equal(2, plan.ReadyCount);

        var result = await fixture.Restore.ExecuteAsync(plan);

        // 两个文件都回来了。
        Assert.Equal(2, result.Restored);
        Assert.True(File.Exists(paths[1]));
        Assert.True(File.Exists(paths[2]));

        // 目录只被补建了一次 —— 第二个文件搬回来的时候目录已经在了。
        Assert.Equal(1, result.CreatedDirectories);

        // 而且「补建了目录」这件事必须被记录下来（正好一条）。
        var rows = fixture.OperationsOf(result.BatchId);
        var mentioned = rows.Count(row => row.Note?.Contains("补建", StringComparison.Ordinal) == true);
        Assert.Equal(1, mentioned);
    }

    [Fact]
    public async Task Execute_DoesNotCreateADirectoryWhenItIsNotNeeded()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(0, result.CreatedDirectories);
    }

    /// <summary>每个文件都会上报一次进度，最后一条是终态。</summary>
    [Fact]
    public async Task Execute_ReportsProgressForEveryFile()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var progress = new List<RestoreProgress>();
        var result = await fixture.Restore.ExecuteAsync(plan, new InlineProgress<RestoreProgress>(progress.Add));

        // 每处理完一个文件上报一次（2 次），最后再强制上报一次终态，所以是 3 条。
        Assert.Equal(3, progress.Count);
        Assert.Equal([1, 2, 2], progress.Select(snapshot => snapshot.Processed));

        // 前两条都带着「正在处理哪个文件」，最后一条是终态、没有当前文件。
        Assert.All(progress.Take(2), snapshot => Assert.False(string.IsNullOrEmpty(snapshot.CurrentFile)));
        Assert.Null(progress[^1].CurrentFile);

        Assert.Equal(2, progress[^1].Total);
        Assert.Equal(2, progress[^1].Restored);
        Assert.True(result.AllRestored);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(5000, 1000)]
    [InlineData(1000, 1000)]
    public void BatchSize_IsClamped(int requested, int expected)
    {
        using var fixture = new RestoreFixture();

        fixture.Restore.BatchSize = requested;

        Assert.Equal(expected, fixture.Restore.BatchSize);
    }

    // ================================================================
    // 冲突：绝不覆盖
    // ================================================================

    /// <summary>
    /// 目标位置【在建计划之前】就已经有文件了（例如用户手工从回收站还原过一次）。
    /// 这种冲突在建计划时就看出来了，它压根不是 Ready、不会被执行；
    /// 而那个「建计划之后才被占」的竞态由下一个测试覆盖。
    /// </summary>
    [Fact]
    public async Task Execute_NeverOverwritesAnExistingFile()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var userContent = new byte[] { 42, 42, 42 };
        File.WriteAllBytes(paths[1], userContent);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        var blocked = ItemFor(plan, paths[1]);
        Assert.Equal(RestorePlanItemState.DestinationExists, blocked.State);
        Assert.Equal(1, plan.ReadyCount);

        var result = await fixture.Restore.ExecuteAsync(plan);

        // 只有没冲突的那一个被执行。
        Assert.Equal(1, result.Restored);
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[2]));

        // 用户的文件必须原封不动 —— 一个字节都不许变，状态也不许动。
        Assert.Equal(userContent, File.ReadAllBytes(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));

        // 回收站里的那一份也还在（既没被覆盖，也没被删）。
        Assert.True(File.Exists(EntryFor(fixture, paths[1]).DataPath));
    }

    [Fact]
    public async Task Execute_NeverOverwrites_EvenWhenTheDestinationAppearsAfterThePlan()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        // 计划说两个都 Ready；执行前把第一个位置占了。
        Assert.Equal(2, plan.ReadyCount);

        var userContent = new byte[] { 5, 5, 5, 5, 5 };
        File.WriteAllBytes(paths[1], userContent);

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(userContent, File.ReadAllBytes(paths[1]));

        // 回收站里的那一份必须还在（没有被覆盖、也没有被删）。
        var entry = EntryFor(fixture, paths[1]);
        Assert.True(File.Exists(entry.DataPath));
    }

    [Fact]
    public async Task Execute_DoesNotOverwrite_EvenIfTheMoverWouldTry()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        // 用一个「什么都不做但报成功」的假搬运器：
        // 服务必须自己发现文件没回来，绝不改数据库状态。
        fixture.UseMover(FakeRestoreFileMover.AlwaysSucceeds());

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(0, result.Restored);
        Assert.Equal(2, result.Failed);
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));
    }

    [Fact]
    public async Task Execute_Fails_WhenTheFileComesBackWithTheWrongSize()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var expectedSize = plan.Items[0].FileSize!.Value;

        // 一个「真的把文件放到目标位置了，但大小不对」的搬运器。
        // 现实里这对应「文件被搬坏了 / 搬到一半中断 / 同名但内容不同的旧文件」。
        // 服务只比大小、不重算 Hash，所以它必须靠这一步把这种情况拦下来 ——
        // 否则数据库会宣称一个内容已经不对的文件是 ACTIVE 的。
        fixture.UseMover(new FakeRestoreFileMover((_, target) =>
        {
            File.WriteAllBytes(target, new byte[expectedSize + 1]);
            return RestoreMoveResult.Success();
        }));

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(0, result.Restored);
        Assert.Equal(2, result.Failed);
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));

        Assert.All(result.Items, item =>
        {
            Assert.Equal(RestoreItemOutcome.Failed, item.Outcome);
            Assert.Contains("不一致", item.Reason, StringComparison.Ordinal);
        });

        // 失败也必须留痕，而且状态写的是「它现在真实的处境」（还是 DELETED）。
        var rows = fixture.OperationsOf(result.BatchId);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(OperationTypes.Restore, row.OperationType);
            Assert.Equal(FileStatuses.Deleted, row.FileStatus);
        });
    }

    [Fact]
    public async Task Execute_Fails_WhenTheMoverFails_AndKeepsTheStatusDeleted()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        fixture.UseMover(FakeRestoreFileMover.AlwaysFails(RestoreMoveFailureKind.FileInUse));

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(2, result.Failed);
        Assert.Equal(0, result.RestoredBytes);
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));

        var rows = fixture.OperationsOf(result.BatchId);
        Assert.All(rows, row => Assert.Equal(FileStatuses.Deleted, row.FileStatus));
        Assert.All(rows, row => Assert.Contains("恢复失败", row.Note, StringComparison.Ordinal));
    }

    // ================================================================
    // 执行前重新校验
    // ================================================================

    [Fact]
    public async Task Execute_Skips_WhenTheStatusChangedSinceThePlan()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        // 计划生成之后，这一条被别的流程改成了 MISSING。
        fixture.Db.UpdateFileStatus(fixture.IdOf(paths[1]), FileStatuses.Missing);

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Skipped);

        // MISSING 必须保持 MISSING —— 绝不被改成 ACTIVE。
        Assert.Equal(FileStatuses.Missing, fixture.StatusOfPath(paths[1]));
        Assert.False(File.Exists(paths[1]));
    }

    [Fact]
    public async Task Execute_Skips_WhenTheFileRecordDisappearedSinceThePlan()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        DeleteFileRecord(fixture, paths[1]);

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Skipped);
        Assert.False(File.Exists(paths[1]));
    }

    [Fact]
    public async Task Execute_Fails_WhenTheBinEntryDisappearsAfterThePlan()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        Assert.Equal(2, plan.ReadyCount);

        // 用户在两秒钟里清空了回收站。
        RemoveBinEntry(fixture, paths[1]);

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Failed);

        // 【关键】恢复不了就绝不许把状态改回 ACTIVE。
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.False(File.Exists(paths[1]));
    }

    [Fact]
    public async Task Execute_DoesNotTouchAnything_WhenNothingIsReady()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        RemoveBinEntry(fixture, paths[1]);
        RemoveBinEntry(fixture, paths[2]);

        var before = fixture.DatabaseFingerprint();

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));
        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Empty(result.Items);
        Assert.Equal(before, fixture.DatabaseFingerprint());
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
    }

    // ================================================================
    // 取消
    // ================================================================

    [Fact]
    public async Task Cancel_StopsProcessingTheRemainingFiles()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        // 第一个文件的进度一出来就取消。
        using var cts = new CancellationTokenSource();
        var result = await fixture.Restore.ExecuteAsync(
            plan,
            new InlineProgress<RestoreProgress>(_ => cts.Cancel()),
            cts.Token);

        Assert.True(result.Cancelled);

        // 撤销不是「要么全做要么全不做」：取消的那一刻第一个文件已经搬完了，
        // 它必须被如实算成成功，而不是被回滚或者被谎报成没做。
        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.NotProcessed);

        Assert.True(File.Exists(paths[1]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[1]));

        // 没轮到的那个：文件还在回收站里，状态保持 DELETED。
        Assert.False(File.Exists(paths[2]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));
    }

    [Fact]
    public async Task Cancel_KeepsTheRemainingFilesDeleted()
    {
        using var fixture = new RestoreFixture();
        var paths = await SetUpGroupAsync(fixture);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await fixture.Restore.ExecuteAsync(plan, cancellationToken: cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(2, result.NotProcessed);
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));
        Assert.False(File.Exists(paths[1]));
    }

    [Fact]
    public async Task Cancel_BeforeAnyWork_WritesNoOperations()
    {
        using var fixture = new RestoreFixture();
        await SetUpGroupAsync(fixture);

        var before = fixture.OperationCount();

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(BatchA));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await fixture.Restore.ExecuteAsync(plan, cancellationToken: cts.Token);

        Assert.Equal(before, fixture.OperationCount());
    }

    // ================================================================
    // 真实端到端：Stage 7 清理 → Stage 8 撤销
    // ================================================================

    /// <summary>
    /// 走完整链路：真实的 CleanupService 把重复副本送进假回收站，
    /// 再由真实的 RestoreService 把它们搬回来。
    ///
    /// 这是本阶段最有分量的一条测试：它同时证明了
    /// 「清理写下的操作记录足以让撤销找到正确的回收站条目」和
    /// 「恢复之后文件的内容、位置、数据库状态三者都对」。
    /// </summary>
    [Fact]
    public async Task RealRoundTrip_CleanupThenRestore_ContentIsIdentical()
    {
        using var fixture = new RestoreFixture();
        var paths = fixture.CreateDuplicateGroup("alpha", 3);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(paths[0]);
        var hash = fixture.HashOfPath(paths[0])!;
        var originalBytes = paths.ToDictionary(
            path => path, path => File.ReadAllBytes(path), StringComparer.OrdinalIgnoreCase);

        // ---- Stage 7：真实清理（只有回收站 API 是假的）----
        var bin = new SimulatingRecycleBin(fixture.BinFolder);
        var cleanup = new CleanupService(fixture.Db, bin, fixture.Gate) { ProgressInterval = TimeSpan.Zero };

        var cleanupPlan = await cleanup.BuildPlanAsync(
            new CleanupRequest(new Dictionary<string, long>(StringComparer.Ordinal) { [hash] = keepId }));

        var cleanupResult = await cleanup.ExecuteAsync(cleanupPlan);

        Assert.Equal(2, cleanupResult.SucceededCount);
        Assert.False(File.Exists(paths[1]));
        Assert.False(File.Exists(paths[2]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));

        // ---- Stage 8：找到这一批并撤销 ----
        var candidate = Assert.Single(await fixture.Restore.FindUndoableBatchesAsync());
        Assert.Equal(cleanupResult.BatchId, candidate.BatchId);
        Assert.Equal(2, candidate.FileCount);

        var restorePlan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(candidate.BatchId));
        Assert.Equal(2, restorePlan.ReadyCount);

        var restoreResult = await fixture.Restore.ExecuteAsync(restorePlan);

        // ---- 磁盘：文件回来了，内容一模一样 ----
        Assert.Equal(2, restoreResult.Restored);
        Assert.True(File.Exists(paths[1]));
        Assert.True(File.Exists(paths[2]));
        Assert.Equal(originalBytes[paths[1]], File.ReadAllBytes(paths[1]));
        Assert.Equal(originalBytes[paths[2]], File.ReadAllBytes(paths[2]));

        // 保留文件从头到尾没被动过。
        Assert.Equal(originalBytes[paths[0]], File.ReadAllBytes(paths[0]));

        // ---- 数据库：状态回到 ACTIVE，重复组自动重现 ----
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(paths[2]));
        Assert.Equal(3, fixture.Db.GetFilesByHash(hash).Count);

        // ---- 再撤一次：已经没有可撤销的东西了 ----
        Assert.Empty(await fixture.Restore.FindUndoableBatchesAsync());
    }

    [Fact]
    public async Task RealRoundTrip_RestoringOnlySomeFiles_LeavesTheRestDeleted()
    {
        using var fixture = new RestoreFixture();
        var paths = fixture.CreateDuplicateGroup("alpha", 6);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(paths[0]);
        var hash = fixture.HashOfPath(paths[0])!;

        var bin = new SimulatingRecycleBin(fixture.BinFolder);
        var cleanup = new CleanupService(fixture.Db, bin, fixture.Gate) { ProgressInterval = TimeSpan.Zero };

        var cleanupPlan = await cleanup.BuildPlanAsync(
            new CleanupRequest(new Dictionary<string, long>(StringComparer.Ordinal) { [hash] = keepId }));

        await cleanup.ExecuteAsync(cleanupPlan);

        Assert.Equal(5, fixture.MetadataCount());

        // 让其中两个恢复不了：一个位置被占，一个回收站条目被清掉。
        var entry = EntryFor(fixture, paths[1]);
        File.Delete(entry.DataPath);

        File.WriteAllBytes(paths[2], [1, 1, 1, 1, 1, 1, 1, 1]);

        var candidate = Assert.Single(await fixture.Restore.FindUndoableBatchesAsync());
        Assert.Equal(5, candidate.FileCount);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(candidate.BatchId));

        // 5 个里 3 个 Ready，1 个 MissingFromRecycleBin，1 个 DestinationExists。
        Assert.Equal(3, plan.ReadyCount);
        Assert.Equal(1, plan.CountOf(RestorePlanItemState.MissingFromRecycleBin));
        Assert.Equal(1, plan.CountOf(RestorePlanItemState.DestinationExists));

        var result = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(3, result.Restored);
        Assert.Equal(3, result.Items.Count);

        // 成功的三个：状态回到 ACTIVE。
        foreach (var path in new[] { paths[3], paths[4], paths[5] })
        {
            Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(path));
        }

        // 失败的两个：状态保持 DELETED，一个都没有被误标成 ACTIVE。
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[1]));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(paths[2]));

        // 重复组现在有 4 个 ACTIVE 副本（保留的那个 + 恢复回来的三个）。
        Assert.Equal(4, fixture.Db.GetFilesByHash(hash).Count);
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>
    /// 造一组 3 个相同文件、扫描、算 Hash，然后把后两个「回收」掉
    /// （写 $I、把文件搬进假回收站、置 DELETED、写操作记录）。
    /// </summary>
    private static async Task<List<string>> SetUpGroupAsync(
        RestoreFixture fixture,
        string batchId = BatchA,
        string? subdirectory = null)
    {
        var paths = await ScanGroupAsync(fixture, subdirectory);

        fixture.RecycleMany([paths[1], paths[2]], batchId: batchId);

        return paths;
    }

    /// <summary>造一组 3 个相同文件、扫描、算 Hash，但【什么都不回收】。</summary>
    private static async Task<List<string>> ScanGroupAsync(
        RestoreFixture fixture,
        string? subdirectory = null)
    {
        var paths = fixture.CreateDuplicateGroup("alpha", 3, subdirectory: subdirectory);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        return paths;
    }

    private static RestorePlanItem ItemFor(RestorePlan plan, string originalPath) =>
        plan.Items.Single(item =>
            string.Equals(item.OriginalPath, originalPath, StringComparison.OrdinalIgnoreCase));

    private static RecycleBinEntry EntryFor(RestoreFixture fixture, string originalPath)
    {
        var metadata = System.IO.Directory
            .GetFiles(fixture.BinFolder, "$I*")
            .Select(path => fixture.Parser.TryParse(path))
            .Where(result => result.Succeeded)
            .Select(result => result.Item!)
            .SingleOrDefault(item =>
                string.Equals(item.OriginalPath, originalPath, StringComparison.OrdinalIgnoreCase));

        return metadata is null
            ? throw new InvalidOperationException($"假回收站里没有这个路径的条目：{originalPath}")
            : new RecycleBinEntry(
                metadata.MetadataPath, metadata.DataPath, metadata.OriginalPath, metadata.FileSize, metadata.DeletedTime);
    }

    /// <summary>把假回收站里某个路径的 $I / $R 都拿掉，模拟「用户清空了回收站」。</summary>
    private static void RemoveBinEntry(RestoreFixture fixture, string originalPath)
    {
        var entry = EntryFor(fixture, originalPath);

        if (File.Exists(entry.DataPath))
        {
            File.Delete(entry.DataPath);
        }

        File.Delete(entry.MetadataPath);
    }

    /// <summary>把 Files 记录整个删掉（模拟用户把音频库移除了）。</summary>
    private static void DeleteFileRecord(RestoreFixture fixture, string fullPath)
    {
        using var connection = fixture.Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Files WHERE FullPath = $path;";
        command.Parameters.AddWithValue("$path", fullPath);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 把某个路径的回收操作记录删掉，只留下最新的那一条（或者只留下最旧的）。
    /// 用来精确构造「只剩一条没有大小的记录」这种情形。
    /// </summary>
    private static void DeleteRecycleOperationFor(RestoreFixture fixture, string fullPath, bool keepNewest)
    {
        using var connection = fixture.Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = keepNewest
            ? """
              DELETE FROM Operations
              WHERE OriginalPath = $path
                AND Id < (SELECT MAX(Id) FROM Operations WHERE OriginalPath = $path);
              """
            : """
              DELETE FROM Operations
              WHERE OriginalPath = $path
                AND Id = (SELECT MAX(Id) FROM Operations WHERE OriginalPath = $path);
              """;
        command.Parameters.AddWithValue("$path", fullPath);
        command.ExecuteNonQuery();
    }

    /// <summary>假回收站目录的指纹：每个 $I / $R 的名字、大小、写入时间。</summary>
    private static string BinFingerprint(RestoreFixture fixture) =>
        string.Join(
            "\n",
            System.IO.Directory
                .GetFiles(fixture.BinFolder, "*")
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    var info = new System.IO.FileInfo(path);
                    return $"{info.Name}|{info.Length}|{info.LastWriteTimeUtc:O}";
                }));
}
