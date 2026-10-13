using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;

namespace WENSoundCleaner.Tests;

/// <summary>
/// Stage 7 的核心测试：把重复组里【没有标记为保留】的文件发送到回收站。
///
/// ============================================================
/// 【这一组测试到底在守什么】
/// ============================================================
/// 它是整个项目里唯一涉及「动用户文件」的功能，所以要守的东西比别的阶段多：
///
///   1. 没有保留选择 → 什么都别做（绝不替用户决定留哪一份）；
///   2. 保留文件永远不能被碰 —— 这是最容易出人命的一条；
///   3. 数据库状态只能按【真实结果】改：成功才 DELETED，失败保持原样；
///   4. MISSING / UNREADABLE / DELETED 一律不碰；
///   5. 执行前必须重新校验（文件还在不在、有没有变过）；
///   6. 部分成功要如实汇报，取消要立刻停住；
///   7. 生成计划的过程【完全只读】。
///
/// ============================================================
/// 【为什么回收站是假的】
/// ============================================================
/// 真的把文件送进回收站会污染用户机器，而且没法稳定制造
/// 「被占用」「没权限」这些失败场景。所以这里用一个可编程的假实现，
/// 只负责记账和返回结果 —— 它一个字节都不写磁盘。
/// 真实回收站 API 的行为由另一组专门的运行测试负责验证。
/// </summary>
public sealed class CleanupServiceTests
{
    private const int FileSize = 2048;

    // ================================================================
    // 一、生成计划（只读）
    // ================================================================

    /// <summary>一个保留都没选时，计划必须是空的 —— 也就是什么都不会发生。</summary>
    [Fact]
    public async Task BuildPlan_IsEmpty_WhenNothingIsSelected()
    {
        using var fixture = new CleanupFixture();
        fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(new Dictionary<string, long>()));

        Assert.True(plan.IsEmpty);
        Assert.Equal(0, plan.GroupCount);
        Assert.Equal(0, plan.FileCount);
        Assert.Equal(0, plan.TotalBytes);
        Assert.Empty(plan.SkippedGroups);
    }

    /// <summary>计划里【绝不能】出现被标记为保留的那一份。</summary>
    [Fact]
    public async Task BuildPlan_ExcludesTheKeepFile()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        Assert.Equal(1, plan.GroupCount);
        Assert.Equal(2, plan.FileCount);
        Assert.DoesNotContain(plan.Items, item => item.FileId == keepId);
        Assert.DoesNotContain(plan.Items, item => item.FullPath == copies[0]);
        Assert.All(plan.Items, item => Assert.Equal(keepId, item.KeepFileId));
    }

    /// <summary>只清理用户选过保留的那些组；没选过的组一个字都不许出现。</summary>
    [Fact]
    public async Task BuildPlan_CoversOnlyTheSelectedGroups()
    {
        using var fixture = new CleanupFixture();
        var groupA = fixture.CreateDuplicateGroup("aaa", 2, fill: 11);
        var groupB = fixture.CreateDuplicateGroup("bbb", 3, fill: 22);
        fixture.CreateDuplicateGroup("ccc", 2, fill: 33);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepA = fixture.IdOf(groupA[0]);
        var keepB = fixture.IdOf(groupB[1]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepA, keepB)));

        Assert.Equal(2, plan.GroupCount);
        Assert.Equal(3, plan.FileCount);   // A 剩 1 份 + B 剩 2 份

        var plannedPaths = plan.Items.Select(item => item.FullPath).ToList();
        Assert.Contains(groupA[1], plannedPaths);
        Assert.Contains(groupB[0], plannedPaths);
        Assert.Contains(groupB[2], plannedPaths);

        // 没选保留的那一组（ccc）必须完全不在计划里
        Assert.DoesNotContain(plannedPaths, path => path.Contains("ccc_", StringComparison.Ordinal));
    }

    /// <summary>MISSING / UNREADABLE / DELETED 的副本不进计划 —— 它们本来就不算重复。</summary>
    [Fact]
    public async Task BuildPlan_ExcludesMissingUnreadableAndDeletedCopies()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 4);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        fixture.SetStatus(fixture.IdOf(copies[1]), FileStatuses.Unreadable);
        fixture.SetStatus(fixture.IdOf(copies[2]), FileStatuses.Missing);
        fixture.SetStatus(fixture.IdOf(copies[3]), FileStatuses.Deleted);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        // 组里只剩保留文件一个 ACTIVE → 没有可清理的副本 → 整组跳过
        Assert.Equal(0, plan.FileCount);
        Assert.Single(plan.SkippedGroups);
    }

    /// <summary>理论释放空间 = 计划里每个文件大小之和。</summary>
    [Fact]
    public async Task BuildPlan_ReportsTheoreticalBytes()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3, size: FileSize);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));

        Assert.Equal(2, plan.FileCount);
        Assert.Equal(2L * FileSize, plan.TotalBytes);
    }

    /// <summary>
    /// 生成计划【完全只读】：数据库一个字节都不改，磁盘上文件一个都不动。
    ///
    /// 这条是「用户点了执行清理，然后在确认窗口点了取消」的底层保证。
    /// </summary>
    [Fact]
    public async Task BuildPlan_DoesNotModifyTheDatabaseOrTheDisk()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var before = fixture.DatabaseFingerprint();
        var diskBefore = fixture.DiskFingerprint();
        var fileCountBefore = fixture.FileCount();

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));

        Assert.Equal(2, plan.FileCount);
        Assert.Equal(before, fixture.DatabaseFingerprint());
        Assert.Equal(diskBefore, fixture.DiskFingerprint());
        Assert.Equal(fileCountBefore, fixture.FileCount());
        Assert.Equal(0, fixture.OperationCount());
        Assert.Equal(0, fixture.RecycleBin.CallCount);
    }

    /// <summary>
    /// 用户当初选的那一份已经不是 ACTIVE 了 → 整组跳过。
    ///
    /// 这一条极其重要：如果保留文件已经不在了还去清理其它副本，
    /// 这一组的内容就彻底没了。
    /// </summary>
    [Fact]
    public async Task BuildPlan_SkipsTheGroup_WhenTheKeepFileIsNoLongerActive()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        fixture.SetStatus(keepId, FileStatuses.Missing);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        Assert.True(plan.IsEmpty);
        Assert.Single(plan.SkippedGroups);
        Assert.Contains("保留文件", plan.SkippedGroups[0].Reason, StringComparison.Ordinal);
    }

    /// <summary>保留文件在数据库里是 ACTIVE，但磁盘上已经没有了 → 整组跳过。</summary>
    [Fact]
    public async Task BuildPlan_SkipsTheGroup_WhenTheKeepFileIsGoneFromDisk()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        File.Delete(copies[0]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        Assert.True(plan.IsEmpty);
        Assert.Single(plan.SkippedGroups);
        Assert.Contains("磁盘", plan.SkippedGroups[0].Reason, StringComparison.Ordinal);
    }

    /// <summary>组标识不是 SHA-256 时不要悄悄跳过，要留下一条可见的说明。</summary>
    [Fact]
    public async Task BuildPlan_ReportsBlankGroupKeysInsteadOfIgnoringThem()
    {
        using var fixture = new CleanupFixture();

        var selection = new Dictionary<string, long>(StringComparer.Ordinal) { [string.Empty] = 1 };

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(selection));

        Assert.True(plan.IsEmpty);
        Assert.Single(plan.SkippedGroups);
        Assert.Contains("组标识无效", plan.SkippedGroups[0].Reason, StringComparison.Ordinal);
    }

    // ================================================================
    // 二、执行 —— 成功路径
    // ================================================================

    /// <summary>一组两份，保留一份 → 另一份进回收站，数据库状态变 DELETED。</summary>
    [Fact]
    public async Task Execute_SingleGroupSingleCopy_SendsItToTheRecycleBinAndMarksDeleted()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 2);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var victimId = fixture.IdOf(copies[1]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(FileSize, result.SucceededBytes);

        // 回收站只被叫了一次，而且是那一个文件
        Assert.Equal(1, fixture.RecycleBin.CallCount);
        Assert.Equal(copies[1], fixture.RecycleBin.Calls[0]);

        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(victimId));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));
    }

    /// <summary>一组三份 → 两份进回收站。</summary>
    [Fact]
    public async Task Execute_SingleGroupMultipleCopies_SendsEveryNonKeptCopy()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(2, fixture.RecycleBin.CallCount);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(copies[1])));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(copies[2])));
    }

    /// <summary>
    /// 【最关键的一条】保留文件永远不能被交给回收站。
    ///
    /// 不管是正常执行、部分失败还是取消，它都不许出现在回收站的调用记录里。
    /// </summary>
    [Fact]
    public async Task Execute_NeverTouchesTheKeepFile()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 5);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        // 先断言最严重的那一条：保留文件【绝不能】被交给回收站。
        // 故意放在数量断言前面 —— 否则一旦有人写坏了，报错只会是
        // 「4 和 5 不相等」，完全看不出真正的问题在哪。
        Assert.False(
            fixture.RecycleBin.WasCalledFor(copies[0]),
            "保留文件被交给了回收站 —— 这是最严重的一类错误。");

        // 保留文件的数据库状态也必须原封不动。
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));

        // 其余 4 份都进了回收站。
        Assert.Equal(4, result.SucceededCount);

        // 【这里故意不用 File.Exists 断言「保留文件还在磁盘上」】
        // FakeRecycleBinService 根本不碰磁盘，那个断言永远不会失败，
        // 是个只会亮的假绿灯。「保留文件真的还在磁盘上」这件事由
        // WindowsRecycleBinRuntimeTests 用真实的回收站来验证。
    }

    /// <summary>多个组一起清理，互不干扰。</summary>
    [Fact]
    public async Task Execute_MultipleGroups_AllSucceed()
    {
        using var fixture = new CleanupFixture();
        var groupA = fixture.CreateDuplicateGroup("aaa", 2, fill: 11);
        var groupB = fixture.CreateDuplicateGroup("bbb", 4, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepA = fixture.IdOf(groupA[0]);
        var keepB = fixture.IdOf(groupB[2]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepA, keepB)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(2, plan.GroupCount);
        Assert.Equal(4, result.SucceededCount);   // A 的 1 份 + B 的 3 份
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepA));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepB));
        Assert.Equal(4, fixture.RecycleBin.CallCount);
    }

    /// <summary>一组被彻底清干净之后，它就不再是重复组了。</summary>
    [Fact]
    public async Task Execute_RemovesTheGroupFromDuplicates_WhenAllCopiesAreCleaned()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var fileHash = fixture.HashOf(keepId);

        Assert.Equal(3, fixture.ActiveCopyCount(fileHash));
        Assert.Equal(1, fixture.Db.CountDuplicateHashGroups());

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(1, fixture.ActiveCopyCount(fileHash));
        Assert.Equal(0, fixture.Db.CountDuplicateHashGroups());
    }

    /// <summary>一次执行 = 一个 BatchId；每个文件一条 Operations 记录。</summary>
    [Fact]
    public async Task Execute_RecordsOneOperationPerFile_UnderOneBatchId()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        var operations = fixture.OperationsOf(result.BatchId);

        Assert.Equal(2, operations.Count);
        Assert.All(operations, operation => Assert.Equal(result.BatchId, operation.BatchId));
        Assert.All(operations, operation => Assert.Equal(FileStatuses.Deleted, operation.FileStatus));

        // 保留文件没有对应的操作记录
        Assert.DoesNotContain(operations, operation => operation.OriginalPath == copies[0]);
    }

    /// <summary>只允许一个「发送到回收站」的操作类型，不许出现互相竞争的字符串。</summary>
    [Fact]
    public async Task Execute_UsesTheDocumentedOperationType()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 2);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        var operations = fixture.OperationsOf(result.BatchId);

        Assert.All(operations, operation =>
            Assert.Equal(OperationTypes.MoveToRecycleBin, operation.OperationType));

        // 清理只会写 MOVE_TO_RECYCLE_BIN。整张表只有这五个名字：
        // 清理用的那个、Stage 9 删【目录】用的那个、Stage 9.1 删【整个音效包】时
        // 额外记的那条汇总行、撤销用的反向操作，以及 V1.6 Step 2 的【文件移动】。
        // 多出任何别的名字（DELETE / UNDO / REMOVE / ...）都要在这里变红。
        //
        // ⚠️ 文件回收和目录回收【必须是两个不同的取值】，不能合并成一个。
        // 撤销时要靠它判断「这一条该搬文件还是该搬目录」，而 Operations 表里
        // 没有别的列能表达这件事（FileSize = 0 对 0 字节文件和空目录是一样的）。
        Assert.Equal(
            [
                OperationTypes.MoveToRecycleBin,
                OperationTypes.MoveDirectoryToRecycleBin,
                OperationTypes.MovePackageToRecycleBin,
                OperationTypes.Restore,
                OperationTypes.MoveFile,
            ],
            OperationTypes.All);

        // ⚠️ 包级汇总行【绝对不能】混进「回收」这一类。
        // 它不对应任何真实路径，而撤销的候选筛选（AllRecycle）是按路径去重的 ——
        // 混进去会让同一个包里的文件被数两遍（一次来自文件行、一次来自汇总行），
        // 界面上就会显示「这个包有 2 倍的文件」。
        Assert.DoesNotContain(OperationTypes.MovePackageToRecycleBin, OperationTypes.AllRecycle);

        // ⚠️ MOVE_FILE 同样【绝对不能】混进「回收」这一类，理由和上面不一样：
        // 移动根本没有进回收站，也就没有 $R 可以搬回来。
        // 混进去会让一条永远无法执行的候选出现在「可撤销的清理」列表里。
        Assert.DoesNotContain(OperationTypes.MoveFile, OperationTypes.AllRecycle);

        Assert.Equal(
            [OperationTypes.MoveToRecycleBin, OperationTypes.MoveDirectoryToRecycleBin],
            OperationTypes.AllRecycle);
    }

    /// <summary>两次点击 = 两个不同的批次号。</summary>
    [Fact]
    public async Task Execute_UsesADifferentBatchIdForEachRun()
    {
        using var fixture = new CleanupFixture();
        var groupA = fixture.CreateDuplicateGroup("aaa", 2, fill: 11);
        var groupB = fixture.CreateDuplicateGroup("bbb", 2, fill: 22);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var planA = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(groupA[0]))));
        var resultA = await fixture.Cleanup.ExecuteAsync(planA);

        var planB = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(groupB[0]))));
        var resultB = await fixture.Cleanup.ExecuteAsync(planB);

        Assert.NotEqual(resultA.BatchId, resultB.BatchId);
        Assert.Single(fixture.OperationsOf(resultA.BatchId));
        Assert.Single(fixture.OperationsOf(resultB.BatchId));
    }

    /// <summary>实际释放空间只算真正进了回收站的文件。</summary>
    [Fact]
    public async Task Execute_ReportsTheActuallyFreedBytes()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3, size: FileSize);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        fixture.UseRecycleBin(FakeRecycleBinService.FailsFor([copies[1]]));

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        // 理论是 2 个文件；实际只有 1 个成功
        Assert.Equal(2L * FileSize, plan.TotalBytes);
        Assert.Equal(FileSize, result.SucceededBytes);
        Assert.Equal(FileSize, result.FailedBytes);
        Assert.NotEqual(plan.TotalBytes, result.SucceededBytes);
    }

    // ================================================================
    // 三、执行 —— 失败与部分成功
    // ================================================================

    /// <summary>
    /// 部分成功：成功的置 DELETED，失败的保持原状，两边都要如实报出来。
    ///
    /// 这一条同时覆盖了「失败绝不置 DELETED」这条铁律。
    /// </summary>
    [Fact]
    public async Task Execute_PartialSuccess_ReportsBothSidesAndKeepsTheFailedFileActive()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 4);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var failedId = fixture.IdOf(copies[2]);

        fixture.UseRecycleBin(FakeRecycleBinService.FailsFor(
            [copies[2]],
            RecycleFailureKind.FileInUse));

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(3, plan.FileCount);
        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.False(result.Cancelled);

        // 成功的两个 → DELETED
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(copies[1])));
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(copies[3])));

        // 失败的那个 → 保持 ACTIVE
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(failedId));

        // 保留的那个 → 保持 ACTIVE
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));

        // 组还在：保留文件 + 那个失败的，一共 2 个 ACTIVE 记录 → 它仍然是重复组
        Assert.Equal(2, fixture.ActiveCopyCount(fixture.HashOf(keepId)));
        Assert.Equal(1, fixture.Db.CountDuplicateHashGroups());
    }

    /// <summary>全部失败 → 一个都不许置 DELETED。</summary>
    [Fact]
    public async Task Execute_AllFail_MarksNothingAsDeleted()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        fixture.UseRecycleBin(FakeRecycleBinService.AlwaysFails(RecycleFailureKind.AccessDenied));

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        var statusesBefore = copies.Select(path => fixture.StatusOf(fixture.IdOf(path))).ToList();

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(2, result.FailedCount);
        Assert.Equal(0, result.SucceededBytes);
        Assert.True(result.NothingSucceeded);

        Assert.Equal(
            statusesBefore,
            copies.Select(path => fixture.StatusOf(fixture.IdOf(path))).ToList());

        Assert.All(copies, path => Assert.Equal(FileStatuses.Active, fixture.StatusOf(fixture.IdOf(path))));
    }

    /// <summary>失败的文件连 Hash 都不该被改（不重新算 Hash，也不清空）。</summary>
    [Fact]
    public async Task Execute_FailedFile_KeepsItsRealStatusAndItsHash()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var failedId = fixture.IdOf(copies[1]);
        var hashBefore = fixture.HashOf(failedId);

        fixture.UseRecycleBin(FakeRecycleBinService.AlwaysFails());

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(FileStatuses.Active, fixture.StatusOf(failedId));
        Assert.Equal(hashBefore, fixture.HashOf(failedId));
    }

    /// <summary>失败原因必须写进 Operations.Note，而且不能是 Windows 的原始消息。</summary>
    [Fact]
    public async Task Execute_RecordsTheFailureReasonInTheOperationNote()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 2);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        fixture.UseRecycleBin(FakeRecycleBinService.AlwaysFails(RecycleFailureKind.FileInUse));

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        var operation = Assert.Single(fixture.OperationsOf(result.BatchId));

        Assert.NotNull(operation.Note);
        Assert.Contains("回收站操作失败", operation.Note, StringComparison.Ordinal);
        Assert.Contains("文件正被占用", operation.Note, StringComparison.Ordinal);
        Assert.Equal(FileStatuses.Active, operation.FileStatus);
        Assert.Equal(copies[1], operation.OriginalPath);
    }

    // ================================================================
    // 四、执行 —— 执行前的重新校验
    // ================================================================

    /// <summary>计划生成之后文件在磁盘上没了 → 记为失败，而且【不要】去调回收站。</summary>
    [Fact]
    public async Task Execute_FileGoneFromDisk_IsFailedAndTheRecycleBinIsNotCalled()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var goneId = fixture.IdOf(copies[1]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        // 计划已生成，此刻文件被别的东西删掉了
        File.Delete(copies[1]);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(1, result.FailedCount);
        Assert.Equal(1, result.SucceededCount);

        Assert.False(
            fixture.RecycleBin.WasCalledFor(copies[1]),
            "文件已经不在磁盘上了，不该再去调回收站。");

        // 失败原因必须来自「动手【之前】的前置检查」，
        // 而不是「把文件交给回收站之后系统报的文件不存在」。
        // 两者措辞不同（前置检查说的是「磁盘上」），这条断言把
        // 「先检查、再动手」这个顺序钉死 —— 否则就算把前置检查删掉，
        // 后面的 FileInfo 也会抛异常兜住，测试依然是绿的（实测过）。
        var failed = result.Items.Single(item => item.Outcome == CleanupItemOutcome.Failed);
        Assert.Contains("磁盘上", failed.Reason, StringComparison.Ordinal);

        // 数据库里【保持原状】，不标 DELETED
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(goneId));
    }

    /// <summary>文件在算完 Hash 之后被改过（修改时间变了）→ 跳过，绝不清理。</summary>
    [Fact]
    public async Task Execute_FileChangedOnDisk_IsSkippedAndTheRecycleBinIsNotCalled()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var changedId = fixture.IdOf(copies[1]);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        File.SetLastWriteTime(copies[1], DateTime.Now.AddMinutes(5));

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(1, result.SucceededCount);

        var skipped = result.Items.Single(item => item.Outcome == CleanupItemOutcome.Skipped);
        Assert.Contains("文件已发生变化", skipped.Reason, StringComparison.Ordinal);

        Assert.False(fixture.RecycleBin.WasCalledFor(copies[1]));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(changedId));
    }

    /// <summary>文件大小变了（内容被换过）→ 同样跳过。</summary>
    [Fact]
    public async Task Execute_FileResizedOnDisk_IsSkipped()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3, size: FileSize);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        File.WriteAllBytes(copies[1], new byte[FileSize * 3]);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(1, result.SkippedCount);
        Assert.False(fixture.RecycleBin.WasCalledFor(copies[1]));
    }

    /// <summary>计划生成之后文件状态变了（例如被标成 MISSING）→ 跳过。</summary>
    [Fact]
    public async Task Execute_FileStatusChangedSinceThePlan_IsSkipped()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        fixture.SetStatus(fixture.IdOf(copies[1]), FileStatuses.Unreadable);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(1, result.SkippedCount);
        Assert.False(fixture.RecycleBin.WasCalledFor(copies[1]));
        Assert.Equal(FileStatuses.Unreadable, fixture.StatusOf(fixture.IdOf(copies[1])));
    }

    /// <summary>保留文件在磁盘上没了 → 整组都不能动（哪怕计划已经生成好了）。</summary>
    [Fact]
    public async Task Execute_KeepFileGoneFromDisk_BlocksTheWholeGroup()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        Assert.Equal(2, plan.FileCount);

        File.Delete(copies[0]);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(2, result.SkippedCount);
        Assert.Equal(0, fixture.RecycleBin.CallCount);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(fixture.IdOf(copies[1])));
    }

    /// <summary>MISSING / UNREADABLE 的副本从头到尾都不该被碰。</summary>
    [Fact]
    public async Task Execute_NeverTouchesMissingUnreadableOrDeletedFiles()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 4);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var unreadableId = fixture.IdOf(copies[2]);
        fixture.SetStatus(unreadableId, FileStatuses.Unreadable);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        // 只有 copies[1] 和 copies[3] 该被处理
        Assert.Equal(2, plan.FileCount);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(2, result.SucceededCount);
        Assert.False(fixture.RecycleBin.WasCalledFor(copies[2]));
        Assert.Equal(FileStatuses.Unreadable, fixture.StatusOf(unreadableId));
    }

    // ================================================================
    // 五、取消
    // ================================================================

    /// <summary>
    /// 取消之后立刻停止，剩下的文件一个都不许再处理。
    ///
    /// 触发方式：每处理完一个文件上报一次进度，进度回调里在第 2 个之后取消。
    /// （测试里 ProgressInterval = 0，所以每个文件都会上报。）
    /// </summary>
    [Fact]
    public async Task Cancel_StopsProcessingTheRemainingFiles()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 7);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        Assert.Equal(6, plan.FileCount);

        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<CleanupProgress>(snapshot =>
        {
            if (snapshot.Processed >= 2)
            {
                cancellation.Cancel();
            }
        });

        var result = await fixture.Cleanup.ExecuteAsync(plan, progress, cancellation.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(4, result.NotProcessedCount);

        // 回收站只被叫了两次 —— 取消是真的停住了，不是「全部跑完再报已取消」
        Assert.Equal(2, fixture.RecycleBin.CallCount);
    }

    /// <summary>取消之后，还没轮到的文件必须保持 ACTIVE（绝不 DELETED）。</summary>
    [Fact]
    public async Task Cancel_KeepsTheRemainingFilesActive()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 6);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));

        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<CleanupProgress>(snapshot =>
        {
            if (snapshot.Processed >= 1)
            {
                cancellation.Cancel();
            }
        });

        var result = await fixture.Cleanup.ExecuteAsync(plan, progress, cancellation.Token);

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(4, result.NotProcessedCount);

        // 只有第一个非保留文件被处理了
        Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(copies[1])));

        foreach (var path in copies.Skip(2))
        {
            Assert.Equal(FileStatuses.Active, fixture.StatusOf(fixture.IdOf(path)));
        }

        // 保留文件安然无恙
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));
    }

    /// <summary>一开始就取消 → 一个文件都不处理，而且不抛异常（要能拿到部分结果）。</summary>
    [Fact]
    public async Task Cancel_BeforeAnyWork_ProcessesNothing()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await fixture.Cleanup.ExecuteAsync(plan, cancellationToken: cancellation.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(0, result.ProcessedCount);
        Assert.Equal(2, result.NotProcessedCount);
        Assert.Equal(0, fixture.RecycleBin.CallCount);
        Assert.Equal(0, fixture.OperationCount());
    }

    // ================================================================
    // 六、边界与参数
    // ================================================================

    /// <summary>空计划：什么都不做，也不写任何记录。</summary>
    [Fact]
    public async Task Execute_EmptyPlan_DoesNothing()
    {
        using var fixture = new CleanupFixture();

        var before = fixture.DatabaseFingerprint();
        var result = await fixture.Cleanup.ExecuteAsync(CleanupPlan.Empty);

        Assert.Equal(0, result.TotalCount);
        Assert.False(result.Cancelled);
        Assert.Equal(before, fixture.DatabaseFingerprint());
        Assert.Equal(0, fixture.RecycleBin.CallCount);
    }

    /// <summary>每批文件数会被夹到 1..1000 之间。</summary>
    [Fact]
    public void BatchSize_IsClamped()
    {
        using var fixture = new CleanupFixture();

        fixture.Cleanup.BatchSize = 0;
        Assert.Equal(CleanupService.MinBatchSize, fixture.Cleanup.BatchSize);

        fixture.Cleanup.BatchSize = -5;
        Assert.Equal(CleanupService.MinBatchSize, fixture.Cleanup.BatchSize);

        fixture.Cleanup.BatchSize = 99999;
        Assert.Equal(CleanupService.MaxBatchSize, fixture.Cleanup.BatchSize);

        fixture.Cleanup.BatchSize = 300;
        Assert.Equal(300, fixture.Cleanup.BatchSize);
    }

    /// <summary>
    /// 批次很小的时候，跨批次的清理依然完全正确（每批一个事务，
    /// 不能因为分批而漏掉或多处理文件）。
    /// </summary>
    [Fact]
    public async Task Execute_AcrossManySmallBatches_IsStillCorrect()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 9);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        fixture.Cleanup.BatchSize = 2;

        var keepId = fixture.IdOf(copies[0]);
        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(8, result.SucceededCount);
        Assert.Equal(8, fixture.RecycleBin.CallCount);
        Assert.Equal(8, fixture.OperationCount());
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(keepId));

        foreach (var path in copies.Skip(1))
        {
            Assert.Equal(FileStatuses.Deleted, fixture.StatusOf(fixture.IdOf(path)));
        }
    }

    /// <summary>每个文件都会上报一次进度，最后一条是终态。</summary>
    [Fact]
    public async Task Execute_ReportsProgressForEveryFile()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 4);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = await fixture.Cleanup.BuildPlanAsync(
            new CleanupRequest(fixture.KeepSelection(fixture.IdOf(copies[0]))));

        var snapshots = new List<CleanupProgress>();
        var result = await fixture.Cleanup.ExecuteAsync(plan, new InlineProgress<CleanupProgress>(snapshots.Add));

        // 每处理完一个文件上报一次（3 次），最后再强制上报一次终态，所以是 4 条。
        Assert.Equal(4, snapshots.Count);
        Assert.Equal([1, 2, 3, 3], snapshots.Select(snapshot => snapshot.Processed));

        // 前三条都带着「正在处理哪个文件」，最后一条是终态、没有当前文件
        Assert.All(snapshots.Take(3), snapshot => Assert.False(string.IsNullOrEmpty(snapshot.CurrentFile)));

        var last = snapshots[^1];
        Assert.Equal(3, last.Total);
        Assert.Equal(3, last.Succeeded);
        Assert.Equal(0, last.Failed);
        Assert.Equal(100, last.Percent);
        Assert.Null(last.CurrentFile);

        Assert.Equal(3, result.SucceededCount);
    }

    /// <summary>
    /// 清理【不会】重新计算 Hash：数据库里已有的 FileHash 原封不动。
    ///
    /// 这一条是「不要重新计算 SHA-256」的可执行版本 ——
    /// 如果清理流程偷偷去读文件内容算 Hash，失败文件那些 33 万行规模的
    /// 场景会立刻变得不可用。
    /// </summary>
    [Fact]
    public async Task Execute_DoesNotRecomputeOrClearExistingHashes()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var hash = fixture.HashOf(keepId);

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        await fixture.Cleanup.ExecuteAsync(plan);

        // 保留文件：Hash 还在
        Assert.Equal(hash, fixture.HashOf(keepId));

        // 被清理掉的文件：记录还在（只是状态变了），Hash 也还在 ——
        // 这正是 Stage 8 做还原所需要的
        var cleaned = fixture.Db.GetFileById(fixture.IdOf(copies[1]));
        Assert.NotNull(cleaned);
        Assert.Equal(hash, cleaned.FileHash);
        Assert.Equal(FileStatuses.Deleted, cleaned.Status);
    }

    /// <summary>清理过程不写除 Operations / Files.Status 之外的任何东西。</summary>
    [Fact]
    public async Task Execute_OnlyTouchesStatusAndOperations()
    {
        using var fixture = new CleanupFixture();
        var copies = fixture.CreateDuplicateGroup("dup", 3);
        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keepId = fixture.IdOf(copies[0]);
        var victimId = fixture.IdOf(copies[1]);
        var victimBefore = fixture.Db.GetFileById(victimId)!;

        var plan = await fixture.Cleanup.BuildPlanAsync(new CleanupRequest(fixture.KeepSelection(keepId)));
        await fixture.Cleanup.ExecuteAsync(plan);

        var victimAfter = fixture.Db.GetFileById(victimId)!;

        Assert.Equal(victimBefore.FullPath, victimAfter.FullPath);
        Assert.Equal(victimBefore.FileSize, victimAfter.FileSize);
        Assert.Equal(victimBefore.ModifiedTime, victimAfter.ModifiedTime);
        Assert.Equal(victimBefore.FileHash, victimAfter.FileHash);
        Assert.Equal(victimBefore.LibraryId, victimAfter.LibraryId);
        Assert.Equal(FileStatuses.Deleted, victimAfter.Status);

        // 只多了「这一批」的记录
        Assert.Equal(2, fixture.OperationCount());
    }
}
