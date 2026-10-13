using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Metadata;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.Tests;

/// <summary>
/// R1：Core 层【统一操作互斥】。
///
/// ============================================================
/// 【这一组守的是什么】
/// ============================================================
/// 一次文件移动的完整链路是「文件系统移动 → 数据库同步 → 局部扫描」。
/// 在 R1 之前，闸门只在【单步】上生效：移动那一步取一次、扫描那一步取一次，
/// 两步之间有一个闸门空闲的窗口；而且 Hash / 清理 / 合并 / 补读 / 空文件夹清理
/// 【根本不取闸门】。
///
/// R1 之后：工作流开一个可嵌套作用域，自始至终独占闸门；
/// 其余会动文件 / 写库的操作全部纳入同一把闸门。
///
/// 这里用【确定性的暂停点】证明这件事：让工作流停在「移动已完成、
/// 局部扫描正在跑」那一刻（闸门正被工作流握着），
/// 再逐个去试其它操作 —— 它们必须被 Core 拒绝，而且一个字节都不能动。
///
/// ⚠️ 全程只用临时目录 + 临时数据库 + 合成音频；绝不碰真实音频库。
/// ⚠️ 暂停点是 <see cref="TaskCompletionSource"/>，不是 Thread.Sleep。
/// </summary>
public class OperationGateR1Tests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static ScanResult Confirmed(long libraryId) => new()
    {
        Status = JobStatus.Completed,
        LibraryId = libraryId,
        IsLocalScan = true,
        MissingCheckPerformed = true,
        ErrorCount = 0,
    };

    // ================================================================
    // ①–⑥ 移动进行中：其它操作一个都进不来
    // ================================================================

    /// <summary>① 移动进行中，整库扫描不能进入。</summary>
    [Fact]
    public async Task WholeLibraryScan_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var scan = await fixture.Move.Scanner.ScanAsync(
            new ScanRequest { LibraryId = fixture.Library.Id });

        Assert.Equal(JobStatus.Failed, scan.Status);
        Assert.Contains("另一个文件操作正在进行中", DescribeErrors(scan), StringComparison.Ordinal);

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    /// <summary>② 移动进行中，算 Hash 不能进入。</summary>
    [Fact]
    public async Task Hash_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var hash = await fixture.Move.Hasher.HashAsync(
            new HashRequest { LibraryId = fixture.Library.Id });

        Assert.Equal(JobStatus.Failed, hash.Status);
        Assert.Contains("另一个文件操作正在进行中", DescribeErrors(hash), StringComparison.Ordinal);

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    /// <summary>③ 移动进行中，重复清理不能进入（一个文件都不许进回收站）。</summary>
    [Fact]
    public async Task Cleanup_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();

        // ⚠️ 这里【必须】造一对「真在磁盘上 + 真在库里有记录 + 内容确实相同」的重复文件。
        //
        //    这一条最初用的是 C:\nowhere\ 那种根本不存在的路径 —— 结果无论闸门在不在，
        //    清理都会因为「文件记录已经不存在」而跳过，四条断言条条恒真，
        //    什么都证明不了。RED-CHECK 把闸门撤掉时它照样是绿的，这才暴露出来。
        //    所以现在按真实链路造数据：建文件 → 扫描 → 算 Hash → 拼一份真的能执行的计划。
        var keep = PathHelper.Normalize(fixture.Move.CreateAudio("D/keep.wav", sizeInBytes: 2048, fill: 11));
        var victim = PathHelper.Normalize(fixture.Move.CreateAudio("D/victim.wav", sizeInBytes: 2048, fill: 11));

        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var keepId = fixture.IdOf(keep);
        var victimId = fixture.IdOf(victim);
        var hash = fixture.HashOf(victimId);

        // 前提：这两个真的是同一个重复组 —— 否则清理会因为 Hash 对不上而跳过。
        Assert.Equal(hash, fixture.HashOf(keepId));
        Assert.True(File.Exists(victim), "前提：待清理的文件真的在磁盘上。");

        var plan = new CleanupPlan(
            [
                new CleanupPlanGroup(
                    hash,
                    KeepFileId: keepId,
                    KeepFullPath: keep,
                    Items:
                    [
                        new CleanupPlanItem(
                            FileId: victimId,
                            FullPath: victim,
                            Filename: "victim.wav",
                            FileSize: 2048,
                            FileHash: hash,
                            KeepFileId: keepId,
                            KeepFullPath: keep),
                    ]),
            ],
            []);

        var result = await fixture.Cleanup.ExecuteAsync(plan);

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(result.TotalCount, result.SkippedCount);
        Assert.True(result.NothingSucceeded);
        Assert.Equal(0, fixture.RecycleBin.CallCount);

        // 不只看「没删」——还要看「它知道自己为什么没删」。
        // 少了这一条，「因为文件本来就不存在而跳过」也能让上面四条断言成立。
        Assert.Contains(
            "另一个文件操作正在进行中",
            result.Items.Single().Reason!,
            StringComparison.Ordinal);

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    /// <summary>④ 移动进行中，音效包合并不能进入。</summary>
    [Fact]
    public async Task Merge_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var plan = new MergePlan(
            fixture.Directory.Combine("PackA"),
            fixture.Directory.Combine("PackB"),
            MergeDirection.AtoB,
            [],
            TargetOnlyCount: 0,
            DeleteSourceAfterMerge: true);

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.True(result.WasRejected);
        Assert.False(result.Succeeded);
        Assert.Contains("另一个文件操作正在进行中", result.Rejection!, StringComparison.Ordinal);
        Assert.Equal(0, result.CopiedCount);

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    /// <summary>⑤ 移动进行中，metadata 补读不能进入。</summary>
    [Fact]
    public async Task MetadataBackfill_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var result = await fixture.Backfill.RunAsync(fixture.Library.Id);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.Contains("另一个文件操作正在进行中", DescribeErrors(result), StringComparison.Ordinal);

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    /// <summary>⑥ 移动进行中，空文件夹清理不能进入（一个目录都不许动）。</summary>
    [Fact]
    public async Task EmptyFolderCleanup_IsRejected_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out _, out _);

        await blocker.Entered.WaitAsync(Timeout);

        var emptyDirectory = fixture.Directory.CreateSubdirectory("empty-1");
        var request = new EmptyFolderCleanupRequest(
            [new EmptyFolder(emptyDirectory, "empty-1")],
            fixture.Directory.Root);

        var result = await fixture.EmptyFolderCleanup.ExecuteAsync(request);

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.True(result.NothingHappened);
        Assert.True(Directory.Exists(emptyDirectory));

        blocker.Release();
        Assert.Equal(FileMoveWorkflowOutcome.Moved, (await moveTask).Outcome);
    }

    // ================================================================
    // ⑦ 移动完成之后：其它操作正常恢复
    // ================================================================

    /// <summary>⑦ 移动结束之后，闸门被放掉，别的操作照常能跑。</summary>
    [Fact]
    public async Task OtherOperations_WorkAgain_AfterTheMoveCompleted()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out var source, out var target);

        await blocker.Entered.WaitAsync(Timeout);
        blocker.Release();

        var move = await moveTask;
        Assert.Equal(FileMoveWorkflowOutcome.Moved, move.Outcome);
        Assert.False(fixture.Gate.IsBusy);

        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));

        // 闸门空了 ⇒ 扫描 / Hash 都能正常跑完（不再是「另一个操作正在进行中」）。
        var scan = await fixture.Move.Scanner.ScanAsync(
            new ScanRequest { LibraryId = fixture.Library.Id });
        Assert.Equal(JobStatus.Completed, scan.Status);

        var hash = await fixture.Move.Hasher.HashAsync(
            new HashRequest { LibraryId = fixture.Library.Id });
        Assert.Equal(JobStatus.Completed, hash.Status);
        Assert.False(fixture.Gate.IsBusy);
    }

    // ================================================================
    // ⑧ 移动失败 / 被拒之后：闸门必须正常释放
    // ================================================================

    /// <summary>⑧a 计划本身不能执行 ⇒ 工作流一步都不走，闸门当场还回去。</summary>
    [Fact]
    public async Task GateIsReleased_WhenThePlanCannotExecute()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        // 先把目标位置占上 ⇒ 计划会因为「绝不覆盖」而不能执行。
        fixture.Move.CreateAudio("B/kick.wav", fill: 8);

        var result = await fixture.Move.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Rejected, result.Outcome);
        Assert.False(result.FileWasMoved);
        Assert.False(fixture.Gate.IsBusy);
        Assert.Null(fixture.Gate.CurrentOperation);
    }

    /// <summary>⑧b 文件系统移动失败 ⇒ 闸门同样必须释放（不能把闸门漏在手里）。</summary>
    [Fact]
    public async Task GateIsReleased_WhenTheFileSystemMoveFailed()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        var workflow = new FileMoveWorkflow(
            new FileMoveService(
                fixture.Db,
                new ThrowingFileMover(),
                fixture.Gate),
            fixture.Move.Scanner,
            fixture.Gate);

        var result = await workflow.ExecuteAsync(fixture.Move.PlanFor(source, target));

        Assert.Equal(FileMoveWorkflowOutcome.Failed, result.Outcome);
        Assert.False(fixture.Gate.IsBusy);

        // 闸门还回来了 ⇒ 下一次扫描能正常跑。
        var scan = await fixture.Move.Scanner.ScanAsync(
            new ScanRequest { LibraryId = fixture.Library.Id });
        Assert.Equal(JobStatus.Completed, scan.Status);
    }

    /// <summary>
    /// ⑧c 闸门被【别的任务】占着时，工作流自己一步都不走，而且如实说出来。
    ///
    /// ⭐ 这条同时守住「可嵌套作用域不能把别人的锁当成自己的」：
    ///    测试是在【另一个异步流】里握着闸门的，工作流拿不到就必须失败。
    /// </summary>
    [Fact]
    public async Task Workflow_IsRejected_WhenAnotherTaskHoldsTheGate()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        using var other = fixture.Gate.TryEnter(OperationGate.ScopeScan);
        Assert.NotNull(other);

        var result = await fixture.Move.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Rejected, result.Outcome);
        Assert.False(result.FileWasMoved);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));

        // 别人的租约还在手里 —— 工作流没有把它抢走，也没有提前放掉。
        Assert.True(fixture.Gate.IsBusy);
        Assert.Equal(OperationGate.ScopeScan, fixture.Gate.CurrentOperation);
    }

    // ================================================================
    // ⑨ 局部扫描仍然只扫指定的两个父目录
    // ================================================================

    /// <summary>
    /// ⑨ 走【真实扫描器】的完整工作流：局部扫描只覆盖源 / 目标那两个父目录。
    ///
    /// ⭐ 这同时是 R1 的核心证据：工作流全程握着闸门，
    ///    而它内部的真实 <c>AudioScanService</c> 照样能取到闸门（嵌套获取）——
    ///    如果可嵌套作用域没生效，这次局部扫描会当场失败、结局退化成「未能确认」。
    /// </summary>
    [Fact]
    public async Task LocalScan_InsideTheWorkflow_OnlyCoversTheTwoParentDirectories()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var sourceDirectory = fixture.Directory.CreateSubdirectory("A");
        var targetDirectory = fixture.Directory.CreateSubdirectory("B");
        var target = Path.Combine(targetDirectory, "kick.wav");

        // 库里另外放一个目录，它【不该】出现在这次局部扫描的范围里。
        fixture.Move.CreateAudio("C/unrelated.wav", fill: 9);

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        var result = await fixture.Move.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Moved, result.Outcome);
        Assert.NotNull(result.LocalScan);
        Assert.True(result.LocalScan!.IsLocalScan);

        // 只扫了那两个父目录，一个不多一个不少。
        Assert.Equal(
            new[] { sourceDirectory, targetDirectory }.OrderBy(path => path, StringComparer.OrdinalIgnoreCase),
            result.LocalScan.ScanRoots.OrderBy(path => path, StringComparer.OrdinalIgnoreCase));

        Assert.False(fixture.Gate.IsBusy);
    }

    // ================================================================
    // ⑩ 局部扫描不触发全库 ANALYZE（全表聚合）
    // ================================================================

    /// <summary>
    /// ⑩ 工作流内部的局部扫描【不是】全库扫描。
    ///
    /// <c>AudioScanService.Run</c> 收尾那次 <c>DatabaseStatistics.Refresh</c>（= ANALYZE，
    /// 一次全表聚合）只在整库扫描时才跑，判据正是 <c>ScanResult.IsLocalScan</c>。
    /// 所以「这一次是局部扫描」这件事本身就证明那次 ANALYZE 没跑。
    ///
    /// ⚠️ 「判据确实生效」这件事由
    ///    <c>DatabaseStatisticsTests.LocalScan_DoesNotRefreshQueryStatistics</c> 直接守着。
    /// </summary>
    [Fact]
    public async Task LocalScan_InsideTheWorkflow_IsNotAWholeLibraryScan()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        fixture.Move.CreateAudio("C/unrelated.wav", fill: 9);

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        var result = await fixture.Move.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Moved, result.Outcome);
        Assert.True(result.LocalScan!.IsLocalScan);

        // 局部扫描只碰了那两个父目录 —— 库根之外的第三个目录（C）没被它碰过。
        Assert.DoesNotContain(
            fixture.Directory.CreateSubdirectory("C"),
            result.LocalScan.ScanRoots);
    }

    // ================================================================
    // ⑪ 不发生死锁
    // ================================================================

    /// <summary>
    /// ⑪ 「工作流全程持闸 + 内部服务自己取闸」不会死锁。
    ///
    /// 如果没有可嵌套作用域，这一条会【直接挂住】：工作流握着闸门，
    /// 里面的移动 / 扫描双双拿不到锁。所以这里给一个明确的超时 ——
    /// 死锁时测试会在 30 秒内失败，而不是永远转下去。
    /// </summary>
    [Fact]
    public async Task Workflow_HoldsTheGateAcrossMoveAndScan_WithoutDeadlocking()
    {
        using var fixture = new GateExclusionFixture();
        var source = fixture.Move.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.Move.ScanAsync();
        await fixture.Move.HashAsync();

        var result = await fixture.Move.WorkflowMoveAsync(source, target).WaitAsync(Timeout);

        // 移动那一步和扫描那一步都成功 ⇒ 两个嵌套获取都拿到了锁。
        Assert.Equal(FileMoveWorkflowOutcome.Moved, result.Outcome);
        Assert.True(result.Move.Succeeded);
        Assert.NotNull(result.LocalScan);

        // 工作流结束后闸门必须干净地还回来。
        Assert.False(fixture.Gate.IsBusy);
        Assert.Null(fixture.Gate.CurrentOperation);

        // 而且能再拿一次（证明确实归零了，没有把信号量顶到 2）。
        using var lease = fixture.Gate.TryEnter(OperationGate.ScopeScan);
        Assert.NotNull(lease);
    }

    // ================================================================
    // ⑫ 不出现两个操作同时修改同一批文件记录
    // ================================================================

    /// <summary>
    /// ⑫ 移动进行中，所有可能改到同一批 Files 记录的操作都被拒绝 ——
    /// 因此不会有第二个写入者。
    ///
    /// 判据：移动结束后，库里关于这两个路径的记录条数与状态与
    /// 「只有这一次移动发生过」完全一致。
    /// </summary>
    [Fact]
    public async Task NoOtherOperationTouchesTheSameFileRecords_WhileAMoveIsInProgress()
    {
        using var fixture = new GateExclusionFixture();
        var (moveTask, blocker) = fixture.StartMoveAndPauseAtLocalScan(out var source, out var target);

        await blocker.Entered.WaitAsync(Timeout);

        var scan = await fixture.Move.Scanner.ScanAsync(
            new ScanRequest { LibraryId = fixture.Library.Id });
        var hash = await fixture.Move.Hasher.HashAsync(
            new HashRequest { LibraryId = fixture.Library.Id });
        var cleanup = await fixture.Cleanup.ExecuteAsync(SingleItemCleanupPlan());
        var backfill = await fixture.Backfill.RunAsync(fixture.Library.Id);

        Assert.Equal(JobStatus.Failed, scan.Status);
        Assert.Equal(JobStatus.Failed, hash.Status);
        Assert.Equal(0, cleanup.SucceededCount);
        Assert.Contains(
            "另一个文件操作正在进行中",
            cleanup.Items.Single().Reason!,
            StringComparison.Ordinal);
        Assert.Equal(JobStatus.Failed, backfill.Status);

        blocker.Release();

        var move = await moveTask;
        Assert.Equal(FileMoveWorkflowOutcome.Moved, move.Outcome);

        // 只有这一次移动写过库：源 MISSING、目标 ACTIVE，一条不多一条不少。
        Assert.Equal(2, fixture.Move.CountFiles());
        Assert.Equal(FileStatuses.Missing, fixture.Move.StatusOf(source));
        Assert.Equal(FileStatuses.Active, fixture.Move.StatusOf(target));

        // 而且只有移动那一次操作日志（被拒的四个操作什么都没写）。
        Assert.Equal(1, fixture.Move.CountOperations());
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static CleanupPlan SingleItemCleanupPlan()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        return new CleanupPlan(
            [
                new CleanupPlanGroup(
                    hash,
                    KeepFileId: 1,
                    KeepFullPath: @"C:\nowhere\keep.wav",
                    Items:
                    [
                        new CleanupPlanItem(
                            FileId: 2,
                            FullPath: @"C:\nowhere\victim.wav",
                            Filename: "victim.wav",
                            FileSize: 128,
                            FileHash: hash,
                            KeepFileId: 1,
                            KeepFullPath: @"C:\nowhere\keep.wav"),
                    ]),
            ],
            []);
    }

    private static string DescribeErrors(ScanResult scan) =>
        string.Join(" | ", scan.Errors.Select(error => error.Message));

    private static string DescribeErrors(HashResult hash) =>
        string.Join(" | ", hash.Errors.Select(error => error.Message));

    private static string DescribeErrors(MetadataBackfillResult backfill) =>
        string.Join(" | ", backfill.Errors.Select(error => error.Message));
}

/// <summary>
/// R1 专用夹具：一个移动夹具 + 其余「会动文件 / 会写库」的服务，
/// 全部指向【同一个】闸门、【同一个】临时库、【同一个】临时目录。
///
/// 这才是生产环境的形状（<c>AppServices</c> 只造一个 <c>OperationGate</c> 发给所有服务）。
/// 各造各的闸门等于完全没有互斥保护，而且不会有任何报错。
/// </summary>
public sealed class GateExclusionFixture : IDisposable
{
    private readonly FileMoveFixture _move = new();

    public GateExclusionFixture()
    {
        var binFolder = _move.Directory.CreateSubdirectory("fake-recycle-bin");

        RecycleBin = FakeRecycleBinService.AlwaysSucceeds();

        Cleanup = new CleanupService(Db, RecycleBin, Gate);

        EmptyFolderCleanup = new EmptyFolderCleanupService(
            Db,
            new SimulatingDirectoryRecycleBin(binFolder),
            Gate);

        Backfill = new AudioMetadataBackfillService(Db, Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Merge = new MergeService(
            Db,
            new MergeFileCopier(),
            new PackageCleanupService(Db, RecycleBin, new SimulatingDirectoryRecycleBin(binFolder)),
            Gate);
    }

    public FileMoveFixture Move => _move;

    public DatabaseService Db => _move.Db;

    public OperationGate Gate => _move.Gate;

    public LibraryModel Library => _move.Library;

    public TempDirectory Directory => _move.Directory;

    /// <summary>按完整路径取 Files.Id（数据库里没有这个文件就直接失败）。</summary>
    ///
    /// ⚠️ 必须先 <see cref="PathHelper.Normalize"/>：<c>TempDirectory.CreateFile("D/keep.wav")</c>
    ///    拼出来的是 <c>…\D/keep.wav</c>（<c>Path.Combine</c> 不把 <c>/</c> 换成 <c>\</c>），
    ///    而扫描写进数据库的是遍历磁盘时拿到的 <c>…\D\keep.wav</c>。
    ///    不规范化就永远查不到 —— 而且不报错，只会「记录不见了」。
    public long IdOf(string fullPath) =>
        (Db.GetFileByPath(Library.Id, PathHelper.Normalize(fullPath))
            ?? throw new InvalidOperationException($"数据库里没有这个文件的记录：{fullPath}")).Id;

    /// <summary>取某个文件的 Hash。</summary>
    public string HashOf(long fileId) =>
        Db.GetFileById(fileId)?.FileHash
        ?? throw new InvalidOperationException($"Id = {fileId} 还没有 Hash。");

    public FakeRecycleBinService RecycleBin { get; }

    public CleanupService Cleanup { get; }

    public EmptyFolderCleanupService EmptyFolderCleanup { get; }

    public AudioMetadataBackfillService Backfill { get; }

    public MergeService Merge { get; }

    /// <summary>
    /// 起一次【真实的】移动，并把它钉在「移动已完成、局部扫描正在跑」那一刻 ——
    /// 那时工作流正握着闸门。返回的 <see cref="BlockingScanService"/> 是
    /// 那个确定性的暂停点：<c>Entered</c> 表示已经到点，<c>Release()</c> 才放行。
    /// </summary>
    public (Task<FileMoveWorkflowResult> MoveTask, BlockingScanService Blocker)
        StartMoveAndPauseAtLocalScan(out string source, out string target)
    {
        source = Move.CreateAudio("A/kick.wav", fill: 7);
        target = Directory.Combine(@"B\kick.wav");

        Move.ScanAsync().GetAwaiter().GetResult();
        Move.HashAsync().GetAwaiter().GetResult();

        var blocker = new BlockingScanService(new ScanResult
        {
            Status = JobStatus.Completed,
            LibraryId = Library.Id,
            IsLocalScan = true,
            MissingCheckPerformed = true,
            ErrorCount = 0,
        });

        var workflow = new FileMoveWorkflow(Move.Move, blocker, Gate);

        return (workflow.ExecuteAsync(Move.PlanFor(source, target)), blocker);
    }

    public void Dispose() => _move.Dispose();
}

/// <summary>
/// 一个「进到 <c>ScanAsync</c> 就停住、直到被显式放行」的扫描服务。
///
/// 用途：给并发测试一个【确定性的暂停点】——
/// <see cref="Entered"/> 表示工作流已经走到局部扫描（闸门正被它握着），
/// <see cref="Release"/> 之后它才返回结果。
/// 绝不靠 <c>Thread.Sleep</c> 猜时序。
/// </summary>
public sealed class BlockingScanService(ScanResult result) : IScanService
{
    private readonly TaskCompletionSource _entered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>已经进到局部扫描了。</summary>
    public Task Entered => _entered.Task;

    /// <summary>放行，让这次扫描返回。</summary>
    public void Release() => _release.TrySetResult();

    public TimeSpan ProgressInterval { get; set; } = TimeSpan.Zero;

    public IScanSession StartScan(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("工作流只走 ScanAsync。");

    public async Task<ScanResult> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _entered.TrySetResult();
        await _release.Task.ConfigureAwait(false);

        return result;
    }
}
