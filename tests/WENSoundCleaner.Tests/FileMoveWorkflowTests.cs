using System.IO;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.Tests;

/// <summary>
/// V1.6 Step 3：一次「安全文件移动」完整链路的行为测试。
///
/// ============================================================
/// 【它和 FileMoveServiceTests 的分工】
/// ============================================================
/// <c>FileMoveServiceTests</c> 守的是「移动本身」：12 条前置校验、
/// 后置条件复核、数据库同步、Hash/metadata 的沿用。
///
/// 这一组守的是【移动之后那一步】：搬完了到底有没有对
/// 「源父目录 + 目标父目录」做一次局部扫描，以及
/// 「扫了但没扫干净」和「根本没扫」会不会被说成成功。
///
/// 两者都跑在临时目录 + 临时数据库上，碰不到任何真实音频库。
/// </summary>
public class FileMoveWorkflowTests
{
    // ================================================================
    // 正常路径：搬完 → 扫两个父目录 → 完整确认
    // ================================================================

    /// <summary>
    /// 正常移动：文件到了新位置、数据库同步了、局部扫描完整确认 ——
    /// 只有这三件事齐全才允许说「成功」。
    ///
    /// ⭐ 这条同时是一条【闸门】的集成证据：移动那一步自己拿了
    ///    <c>ScopeFileMove</c>，紧接着的扫描要拿 <c>ScopeScan</c>。
    ///    如果移动没把租约放掉（或者工作流自己又包了一层锁），
    ///    这次扫描会当场失败 —— 那时下面的断言就会红。
    /// </summary>
    [Fact]
    public async Task Workflow_MovesTheFileAndConfirmsItWithALocalScan()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 768, fill: 7);
        var targetDirectory = fixture.Directory.CreateSubdirectory("B");
        var target = Path.Combine(targetDirectory, "kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var hashBefore = fixture.RecordOf(source)!.FileHash;
        Assert.NotNull(hashBefore);

        var result = await fixture.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Moved, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.True(result.FileWasMoved);
        Assert.True(result.DatabaseIsSynced);

        // ⭐ 判据是磁盘上的事实，不是返回值
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));

        // ⭐ 移动之后【真的扫过了】，而且扫的是那两个父目录
        Assert.NotNull(result.LocalScan);
        Assert.True(result.LocalScan!.IsLocalScan);
        Assert.True(result.LocalScan.IsFullyConfirmed);
        Assert.Equal(0, result.LocalScan.ErrorCount);
        Assert.Equal(
            new[] { fixture.Directory.CreateSubdirectory("A"), targetDirectory },
            result.LocalScan.ScanRoots);

        // ⭐ 局部扫描没有为同一个文件再造一条记录，也没有把 Hash 弄丢
        Assert.Equal(2, fixture.CountFiles());
        Assert.Equal(hashBefore, fixture.RecordOf(target)!.FileHash);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));

        Assert.Equal(1, fixture.CountOperations());
        Assert.Null(result.UnconfirmedReason);

        // ⭐ 闸门没有泄漏：两次操作都放掉了
        Assert.False(fixture.Gate.IsBusy);
        Assert.Null(fixture.Gate.CurrentOperation);
    }

    /// <summary>
    /// 同一个目录内的改名：两个父目录是同一个 ⇒ 只扫一个目录。
    /// 「最小范围」必须是【真的最小】，不能顺手把整个库扫一遍。
    /// </summary>
    [Fact]
    public async Task Workflow_ScansOnlyOneDirectory_WhenSourceAndTargetShareTheParent()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"A\kick-renamed.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var result = await fixture.WorkflowMoveAsync(source, target);

        Assert.Equal(FileMoveWorkflowOutcome.Moved, result.Outcome);
        Assert.NotNull(result.LocalScan);
        Assert.Single(result.LocalScan!.ScanRoots);
        Assert.Equal(fixture.Directory.CreateSubdirectory("A"), result.LocalScan.ScanRoots[0]);

        // ⭐ 扫描起点里【没有】音频库根目录 —— 这就是「没有退化成整库扫描」
        Assert.DoesNotContain(
            fixture.Library.RootPath,
            result.LocalScan.ScanRoots,
            StringComparer.OrdinalIgnoreCase);
    }

    // ================================================================
    // 被拒 / 失败：一个字节都没动 ⇒ 绝不扫
    // ================================================================

    /// <summary>
    /// 计划阶段就被拒绝时【根本不该调用扫描器】。
    ///
    /// 这里用一个「会记录自己被调用过几次」的假扫描器 —— 这是唯一能
    /// 观察到「有没有去扫」的办法，也正因为如此才需要把它单独测出来：
    /// 一次凭空多出来的扫描会让用户以为「刚才那下其实动了什么」。
    /// </summary>
    [Fact]
    public async Task Workflow_DoesNotScanAtAll_WhenThePlanWasRejected()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var occupied = fixture.CreateAudio("B/kick.wav", sizeInBytes: 999, fill: 8);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var scanner = new StubScanService(Confirmed(fixture.Library.Id));
        var workflow = new FileMoveWorkflow(fixture.Move, scanner, fixture.Gate);

        var result = await workflow.ExecuteAsync(fixture.PlanFor(source, occupied));

        Assert.Equal(FileMoveWorkflowOutcome.Rejected, result.Outcome);
        Assert.False(result.FileWasMoved);
        Assert.Null(result.LocalScan);
        Assert.Equal(0, scanner.Calls);

        // 磁盘和数据库一个字节都没动
        Assert.True(File.Exists(source));
        Assert.Equal(999, new FileInfo(occupied).Length);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(source));
        Assert.Equal(0, fixture.CountOperations());
    }

    /// <summary>文件系统移动失败 ⇒ 同样一次扫描都不许发生。</summary>
    [Fact]
    public async Task Workflow_DoesNotScanAtAll_WhenTheFileSystemMoveFailed()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var scanner = new StubScanService(Confirmed(fixture.Library.Id));
        var workflow = new FileMoveWorkflow(
            new FileMoveService(fixture.Db, new FailingFileMover(), fixture.Gate),
            scanner,
            fixture.Gate);

        var result = await workflow.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(FileMoveWorkflowOutcome.Failed, result.Outcome);
        Assert.Equal(0, scanner.Calls);
        Assert.True(File.Exists(source));
        Assert.Equal(0, fixture.CountOperations());
    }

    // ================================================================
    // 同步失败：必须【说出来】，而且不许自动扫（不许拿 Hash 换一致）
    // ================================================================

    /// <summary>
    /// 文件已经在磁盘上搬过去了，但数据库同步失败。
    ///
    /// 必须做到四件事，一件都不能少：
    ///   1. 结局是 <see cref="FileMoveWorkflowOutcome.MovedNotSynced"/>，不是成功；
    ///   2. 文件留在新位置，【没有】被反向搬回去；
    ///   3. 说清楚「文件系统与数据库暂时不一致」；
    ///   4. 【没有】自动去扫那两个目录。
    ///
    /// ⭐ 第 4 条是刻意的：同步失败的三种情形分不清是哪一种。如果是
    ///    「写新记录」那一步失败，目标位置在库里根本没有记录，而局部扫描
    ///    给新文件写库时走的是 InsertNew，会把 FileHash 写成 NULL。
    ///    那等于用「丢掉这个文件的内容指纹」换一次「看起来一致」。
    /// </summary>
    [Fact]
    public async Task Workflow_ReportsInconsistency_AndDoesNotAutoScan_WhenDatabaseSyncFails()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var hashBefore = fixture.RecordOf(source)!.FileHash;
        var scanner = new StubScanService(Confirmed(fixture.Library.Id));
        var workflow = new FileMoveWorkflow(fixture.Move, scanner, fixture.Gate);

        var plan = fixture.PlanFor(source, target);
        Assert.True(plan.CanExecute);

        // 制造一个「数据库写不进去」的状态：把操作日志表改名。
        fixture.Execute("ALTER TABLE Operations RENAME TO Operations_hidden;");

        var result = await workflow.ExecuteAsync(plan);

        Assert.Equal(FileMoveWorkflowOutcome.MovedNotSynced, result.Outcome);
        Assert.True(result.FileWasMoved);
        Assert.False(result.Succeeded);
        Assert.False(result.DatabaseIsSynced);
        Assert.Null(result.LocalScan);

        // ⭐ 不许自动扫
        Assert.Equal(0, scanner.Calls);

        // ⭐ 说清楚了「暂时不一致」
        Assert.Contains("暂时不一致", result.Message, StringComparison.Ordinal);
        Assert.Equal(result.Message, result.UnconfirmedReason);

        // ⭐ 保留事实：文件在新位置，没有被搬回去
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));

        // ⭐ Hash 一个都没丢（前两步已经写进去了）
        Assert.Equal(hashBefore, fixture.RecordOf(target)!.FileHash);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));

        // ⭐ 没有写成功的 MOVE_FILE
        Assert.Equal(0, fixture.ExecuteScalar("SELECT COUNT(*) FROM Operations_hidden;"));
    }

    // ================================================================
    // 扫了但没扫干净：不许说成「成功」
    // ================================================================

    /// <summary>
    /// 局部扫描「跑完了但有目录读不到」⇒ 缺失标记没做 ⇒ 结局只能是
    /// <see cref="FileMoveWorkflowOutcome.MovedNotConfirmed"/>。
    ///
    /// ⭐ 这条测的是工作流的【判断】：它必须原样采信
    ///    <see cref="ScanResult.IsFullyConfirmed"/>，绝不自己重新推一遍
    ///    「状态是 Completed 就算成功」。
    ///    真正的「有错误就不许标 MISSING」由 AudioScanService 保证，
    ///    已由 LocalScanTests 覆盖 —— 两件事分开测，任何一边坏了
    ///    另一边的结论才不会跟着一起变得不可信。
    /// </summary>
    [Fact]
    public async Task Workflow_ReportsNotConfirmed_WhenTheLocalScanIsIncomplete()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var partial = new ScanResult
        {
            Status = JobStatus.Completed,
            LibraryId = fixture.Library.Id,
            LibraryRootPath = fixture.Directory.Root,
            IsLocalScan = true,
            ErrorCount = 1,
            MissingCheckPerformed = false,
            MissingCheckSkippedReason = "本次扫描有 1 处目录或文件没能读取，因此没有执行缺失文件标记。",
            Errors = [new JobError { Message = "测试用的目录读取失败。" }],
        };

        var scanner = new StubScanService(partial);
        var workflow = new FileMoveWorkflow(fixture.Move, scanner, fixture.Gate);

        var result = await workflow.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(FileMoveWorkflowOutcome.MovedNotConfirmed, result.Outcome);
        Assert.False(result.Succeeded);

        // 文件确实搬好了、数据库确实同步了 —— 只是【没被独立印证】
        Assert.True(result.FileWasMoved);
        Assert.True(result.DatabaseIsSynced);
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));

        // ⭐ 扫描器收到的范围就是那两个父目录，不是整个库
        Assert.Equal(1, scanner.Calls);
        Assert.NotNull(scanner.Requests[0].ScanRoots);
        Assert.Equal(
            new[] { fixture.Directory.CreateSubdirectory("A"), fixture.Directory.CreateSubdirectory("B") },
            scanner.Requests[0].ScanRoots!);

        // ⭐ 原因如实带出来，而且说的是「缺失文件标记」这件事
        Assert.NotNull(result.UnconfirmedReason);
        Assert.Contains("缺失文件标记", result.UnconfirmedReason, StringComparison.Ordinal);

        // ⭐ 工作流自己【没有】改过任何文件状态：
        //    源仍是 MISSING、目标仍是 ACTIVE，一条不多一条不少。
        Assert.Equal(2, fixture.CountFiles());
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
    }

    /// <summary>扫描被取消 ⇒ 同样是「未能确认」，不是失败也不是成功。</summary>
    [Fact]
    public async Task Workflow_ReportsNotConfirmed_WhenTheLocalScanWasCancelled()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var cancelled = new ScanResult
        {
            Status = JobStatus.Cancelled,
            LibraryId = fixture.Library.Id,
            LibraryRootPath = fixture.Directory.Root,
            IsLocalScan = true,
            MissingCheckPerformed = false,
        };

        var workflow = new FileMoveWorkflow(fixture.Move, new StubScanService(cancelled), fixture.Gate);
        var result = await workflow.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(FileMoveWorkflowOutcome.MovedNotConfirmed, result.Outcome);
        Assert.Equal(FileMoveWorkflowMessages.ScanCancelled, result.UnconfirmedReason);

        // 取消的只是复核，文件本身照样搬好了
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));
        Assert.NotNull(fixture.RecordOf(target));
    }

    /// <summary>
    /// 局部扫描【根本没能开始】（闸门被别的任务占着）⇒ 结局只能是「未能确认」。
    ///
    /// ⭐ 「移动与扫描不能危险并发」这件事本身由 Core 的闸门保证，
    ///    已经由 FileMoveServiceTests 的两条守着：
    ///      · <c>Scan_DoesNotStart_WhileAFileOperationHoldsTheGate</c>
    ///      · <c>Move_IsRejected_WhileAScanHoldsTheGate</c>
    ///    那两条合起来就是「两者绝不会同时跑」。
    ///    这里测的是【另一件事】：当扫描真的没跑成时，工作流会不会谎报成功。
    ///    所以用一个返回「闸门忙」结果的假扫描器 —— 只有这样才能确定性地
    ///    造出那个状态，而不是靠一个几乎永远碰不到的时序窗口。
    /// </summary>
    [Fact]
    public async Task Workflow_ReportsNotConfirmed_WhenTheLocalScanCouldNotStart()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var gateBusy = new ScanResult
        {
            Status = JobStatus.Failed,
            LibraryId = fixture.Library.Id,
            LibraryRootPath = fixture.Directory.Root,
            IsLocalScan = true,
            ErrorCount = 1,
            MissingCheckPerformed = false,
            Errors =
            [
                new JobError
                {
                    Message = $"另一个文件操作正在进行中（{OperationGate.ScopeScan}），"
                        + "本次扫描未开始，磁盘和数据库都没有被改动。",
                },
            ],
        };

        var workflow = new FileMoveWorkflow(fixture.Move, new StubScanService(gateBusy), fixture.Gate);
        var result = await workflow.ExecuteAsync(fixture.PlanFor(source, target));

        // 文件搬好了，数据库也同步了
        Assert.True(result.FileWasMoved);
        Assert.True(result.DatabaseIsSynced);
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(source));

        // ⭐ 但复核没跑成 ⇒ 不许说成功
        Assert.Equal(FileMoveWorkflowOutcome.MovedNotConfirmed, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.LocalScan);
        Assert.Equal(JobStatus.Failed, result.LocalScan!.Status);
        Assert.Contains(
            "另一个文件操作正在进行中",
            result.LocalScan.Errors[0].Message,
            StringComparison.Ordinal);

        // ⭐ 而且【没有】因此把文件搬回去，也【没有】把源记录改回来
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
        Assert.Equal(2, fixture.CountFiles());
        Assert.Equal(1, fixture.CountOperations());
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static ScanResult Confirmed(long libraryId) => new()
    {
        Status = JobStatus.Completed,
        LibraryId = libraryId,
        IsLocalScan = true,
        MissingCheckPerformed = true,
        ErrorCount = 0,
    };
}

/// <summary>
/// 一个「返回事先准备好的结果」的扫描服务。
///
/// 用途：把工作流的【判断】和扫描器本身分开测。
///   · 「该不该扫、扫哪几个目录、扫完的结果怎么翻成结论」—— 工作流的责任；
///   · 「那次扫描会不会误标 MISSING」—— AudioScanService 的责任（LocalScanTests）。
/// 两者混在一条测试里，任何一边坏了都会让另一边的结论跟着不可信。
/// </summary>
public sealed class StubScanService(ScanResult result) : IScanService
{
    private readonly List<ScanRequest> _requests = [];

    public TimeSpan ProgressInterval { get; set; } = TimeSpan.Zero;

    /// <summary>被调用了几次。</summary>
    public int Calls => _requests.Count;

    /// <summary>每一次收到的请求（按调用顺序）。</summary>
    public IReadOnlyList<ScanRequest> Requests => _requests;

    public IScanSession StartScan(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("工作流只走 ScanAsync。");

    public Task<ScanResult> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _requests.Add(request);
        return Task.FromResult(result);
    }
}
