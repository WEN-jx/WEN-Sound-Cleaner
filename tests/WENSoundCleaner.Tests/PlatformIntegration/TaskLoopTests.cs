using System.Diagnostics;
using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// T6：任务闭环 —— 接单 → 授权检查 → 执行 → 逐项报告 → 完成，
/// 外加取消、幂等、断线恢复。
///
/// ============================================================
/// 【⚠️ 这一组测试「不是」什么】
/// ============================================================
/// 它用一个内存版通道替身，验证的是 **Cleaner 这一侧的任务循环逻辑**。
/// 它【不】验证 Platform 侧的协议实现，也【不】构成「与 Platform 完成互通」的证据 ——
/// 施工单第九节对此有明确的措辞要求。真实三应用联合测试留待后续阶段。
///
/// ============================================================
/// 【为什么不用 Thread.Sleep 等结果】
/// ============================================================
/// 任务循环跑在后台线程上，「等 200 毫秒」在慢机器上会偶发失败、
/// 在快机器上会白等。所以全部用 <see cref="WaitUntil"/> 等**状态**，
/// 而不是等时长 —— 这也是项目里并发测试的既定纪律。
/// </summary>
public sealed class TaskLoopTests
{
    private const string AppId = "wen.sound-cleaner";

    // ============================================================
    // T6：完整的成功闭环
    // ============================================================

    [Fact]
    public async Task HashTask_RunsFullLifecycle_AcceptRunReportComplete()
    {
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        // 造一个真实的临时文件，并把它接进「本地记录 + 平台身份映射」。
        var path = dir.CreateFile("song.wav", sizeInBytes: 2048, fill: 7);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask(
            "task-1", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-1")?.Status == TaskStatus.Completed);

        // ---------- 协议规定的推进顺序 ----------
        var names = fixture.Channel.CallNames;
        Assert.Contains(nameof(IPlatformTaskChannel.ListPendingTasksAsync), names);
        Assert.Contains(nameof(IPlatformTaskChannel.AcceptTaskAsync), names);
        Assert.Contains(nameof(IPlatformTaskChannel.ReportOperationStartedAsync), names);
        Assert.Contains(nameof(IPlatformTaskChannel.CompleteOperationAsync), names);
        Assert.Contains(nameof(IPlatformTaskChannel.CompleteTaskAsync), names);

        Assert.True(
            IndexOf(fixture, nameof(IPlatformTaskChannel.AcceptTaskAsync))
            < IndexOf(fixture, nameof(IPlatformTaskChannel.UpdateTaskStatusAsync)),
            "必须先接单，再推进状态。");

        // ---------- 结果 ----------
        var task = fixture.Channel.Get("task-1")!;
        Assert.Equal(TaskStatus.Completed, task.Status);
        Assert.NotNull(task.Result);
        Assert.Equal(1, task.Result!.SuccessCount);
        Assert.Equal(0, task.Result.FailureCount);
        Assert.Equal(0, task.Result.SkippedCount);
        Assert.Single(task.Result.OperationIds);

        // ---------- 副作用：哈希真的落库了 ----------
        var stored = fixture.Db.GetFileById(fileId);
        Assert.NotNull(stored);
        Assert.NotNull(stored!.FileHash);
        Assert.Equal(64, stored.FileHash!.Length);
    }

    [Fact]
    public async Task CompleteTask_UsesDeterministicIdempotencyKey()
    {
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("x.wav", fill: 3);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-42", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => fixture.Channel.Get("task-42")?.Status == TaskStatus.Completed);

        var key = Assert.Single(fixture.Channel.CompletedIdempotencyKeys);

        // ⭐ 幂等键必须【确定性】地由 taskId 推出来。
        //    带时间戳 / Guid 的话，重放会变成一次全新的完成事件，
        //    Platform 的去重完全失效 —— 而且这种错误在功能上「看不出来」。
        Assert.Equal("wen.sound-cleaner:task-42", key);

        // 再断言一次：它不是随机 Guid、也不含时间戳 —— 换一个 taskId 得到的键
        // 必须只随 taskId 变化（同样输入永远同样输出）。
        Assert.False(Guid.TryParse(key, out _));
    }

    // ============================================================
    // ⭐⭐ 授权闸门：默认拒绝破坏性任务
    // ============================================================

    [Fact]
    public async Task DestructiveTask_WithoutAuthorization_GoesToWaitingForUser_AndNeverExecutes()
    {
        using var fixture = new PlatformMoveFixture();

        var (fileId, assetId, source) = await fixture.CreateScannedFileAsync(@"in\move-me.wav");
        var targetDir = fixture.Directory.CreateSubdirectory("moved");
        var target = Path.Combine(targetDir, "move-me.wav");

        fixture.Channel.AddPendingTask(
            "task-move",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        // ⚠️ 必须注册一个**真正的** MoveAsset 处理器 —— 否则任务会因为
        //    「类型不支持」直接失败，根本走不到授权闸门，这条测试就变成了假证据。
        //    默认授权：破坏性任务一律拒绝。
        var journal = new PlatformTaskJournal(fixture.JournalPath);

        await using var loop = new PlatformTaskLoop(
            fixture.Channel,
            journal,
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: false)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-move")?.Status == TaskStatus.WaitingForUser);

        var task = fixture.Channel.Get("task-move")!;
        Assert.Equal(TaskStatus.WaitingForUser, task.Status);
        Assert.NotNull(task.WaitingReason);
        Assert.Contains("授权", task.WaitingReason!);

        // ⭐⭐ 最要紧的断言：文件【一动没动】，数据库也【一个字节没改】。
        Assert.True(File.Exists(source), "未经授权不得移动用户文件。");
        Assert.False(File.Exists(target));
        Assert.Equal(source, fixture.Db.GetFileById(fileId)!.FullPath);

        // 也没有登记过任何操作 —— 「等待授权」不是「正在执行」。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    [Fact]
    public async Task DestructiveTask_AuthorizedButNotConfirmed_FailsWithoutMovingFile()
    {
        using var fixture = new PlatformMoveFixture();

        var (fileId, assetId, source) = await fixture.CreateScannedFileAsync(@"in\move-me.wav");
        var targetDir = fixture.Directory.CreateSubdirectory("moved");
        var target = Path.Combine(targetDir, "move-me.wav");

        // ⚠️ 注意：这里【没有】confirmed 参数。
        fixture.Channel.AddPendingTask(
            "task-move2",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        // 第一道闸门放开（授权允许破坏性），第二道（显式确认）仍然会挡住。
        var journal = new PlatformTaskJournal(fixture.JournalPath);

        await using var loop = new PlatformTaskLoop(
            fixture.Channel,
            journal,
            new PlatformAwaitingStore(fixture.AwaitingPath),
            new PlatformTaskAuthorization { AllowDestructiveTasks = true },
            fixture.AssetMap,
            [new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: false)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

        loop.Start();
        await WaitUntil(() => fixture.Channel.Get("task-move2")?.Status == TaskStatus.Completed);

        var task = fixture.Channel.Get("task-move2")!;

        // 任务「完成」了，但结果是失败 —— 因为缺显式确认。
        Assert.Equal(1, task.Result!.FailureCount);
        Assert.Equal(0, task.Result.SuccessCount);
        Assert.Contains(
            task.Result.Errors,
            e => e.Code == PlatformTaskHandlers.NotConfirmedCode);

        // ⭐ 文件仍然一动没动。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(source, fixture.Db.GetFileById(fileId)!.FullPath);
    }

    [Fact]
    public async Task DestructiveTask_AuthorizedAndConfirmed_ActuallyMoves()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\move-me.wav");

        // 目标目录必须先存在（FileMoveService 的 12 条前置校验里没有「自动建目录」）。
        var targetDir = fixture.Directory.CreateSubdirectory("moved");
        var target = Path.Combine(targetDir, "move-me.wav");

        fixture.Channel.AddPendingTask(
            "task-move3",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        var journal = new PlatformTaskJournal(fixture.JournalPath);

        await using var loop = new PlatformTaskLoop(
            fixture.Channel,
            journal,
            new PlatformAwaitingStore(fixture.AwaitingPath),
            // 显式放开破坏性授权（默认是拒绝的）。
            new PlatformTaskAuthorization { AllowDestructiveTasks = true },
            fixture.AssetMap,
            [new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: false)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

        loop.Start();
        await WaitUntil(() => fixture.Channel.Get("task-move3")?.Status == TaskStatus.Completed);

        var task = fixture.Channel.Get("task-move3")!;
        Assert.Equal(1, task.Result!.SuccessCount);
        Assert.Equal(0, task.Result.FailureCount);

        // 文件真的搬过去了。
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));

        // 移动事件被报出去了。
        Assert.Equal(1, fixture.Events.CountOf(nameof(IPlatformEventSink.PublishFileMoved)));
    }

    // ============================================================
    // 其它边界
    // ============================================================

    [Fact]
    public async Task UnsupportedTaskType_FailsWithExplicitCode()
    {
        using var fixture = new PlatformTaskFixture();

        // OrganizeLibrary 没有处理器 —— 必须明确拒绝，不许「差不多做一下」。
        fixture.Channel.AddPendingTask("task-org", TaskType.OrganizeLibrary, AppId);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-org")?.Status == TaskStatus.Failed);

        var task = fixture.Channel.Get("task-org")!;
        Assert.Equal("TASK_TYPE_UNSUPPORTED", task.Error!.Code);
    }

    [Fact]
    public async Task TaskTargetingAnotherApplication_IsIgnored()
    {
        using var fixture = new PlatformTaskFixture();

        fixture.Channel.AddPendingTask("task-other", TaskType.HashAsset, "wen.audio.library");

        await using var loop = BuildLoop(fixture);
        loop.Start();

        // 给它足够的机会去（错误地）接手：等一次轮询走完。
        await WaitUntil(() => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ListPendingTasksAsync)) >= 2);

        // ⭐ 别人的任务一个方法都不该被调用。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)));
        Assert.Equal(TaskStatus.Created, fixture.Channel.Get("task-other")!.Status);
    }

    [Fact]
    public async Task CancelledBeforeExecution_IsSkipped_AndNeverAccepted()
    {
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("c.wav", fill: 1);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-cancel", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        // 循环还没启动就先收到取消通知。
        await using var loop = BuildLoop(fixture);
        loop.RequestCancel("task-cancel");
        loop.Start();

        await WaitUntil(() => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ListPendingTasksAsync)) >= 1);

        // 任务不该被接单、也不该被完成。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(TaskStatus.Created, fixture.Channel.Get("task-cancel")!.Status);
    }

    [Fact]
    public async Task Recovery_MarksInterruptedRunningTaskAsRecoverable()
    {
        using var fixture = new PlatformTaskFixture();

        // 模拟「上次执行到一半进程被杀」：账本里留着一条，Platform 上是 Running。
        var journal = new PlatformTaskJournal(fixture.JournalPath);
        Assert.True(journal.Begin("task-stuck", TaskType.HashAsset));

        fixture.Channel.AddPendingTask("task-stuck", TaskType.HashAsset, AppId);
        fixture.Channel.SetStatus("task-stuck", TaskStatus.Running);

        await using var loop = new PlatformTaskLoop(
            fixture.Channel,
            journal,
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new HashAssetTaskHandler(fixture.Db)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-stuck")?.Status == TaskStatus.Recoverable);

        var task = fixture.Channel.Get("task-stuck")!;
        Assert.Equal(TaskStatus.Recoverable, task.Status);

        // ⭐ 恢复【只迁移状态，不自动重跑】—— 崩在半途的操作重做可能把
        //    已经动过的文件再动一次。是否重做由发起方决定。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    [Fact]
    public void Authorization_DefaultsToDenyDestructive()
    {
        var auth = PlatformTaskAuthorization.Default;

        // 非破坏性：允许。
        Assert.True(auth.IsAllowed(TaskType.HashAsset, destructive: false));

        // 破坏性：拒绝。
        Assert.False(auth.IsAllowed(TaskType.MoveAsset, destructive: true));
        Assert.False(auth.IsAllowed(TaskType.RenameAsset, destructive: true));
        Assert.False(auth.IsAllowed(TaskType.RestoreAsset, destructive: true));

        // 显式放开之后才允许。
        var opened = new PlatformTaskAuthorization { AllowDestructiveTasks = true };
        Assert.True(opened.IsAllowed(TaskType.MoveAsset, destructive: true));

        // 白名单优先于破坏性开关。
        var limited = new PlatformTaskAuthorization
        {
            AllowDestructiveTasks = true,
            AllowedTypes = new HashSet<TaskType> { TaskType.HashAsset },
        };
        Assert.True(limited.IsAllowed(TaskType.HashAsset, destructive: false));
        Assert.False(limited.IsAllowed(TaskType.MoveAsset, destructive: true));
    }

    // ============================================================
    // 工具
    // ============================================================

    private static PlatformTaskLoop BuildLoop(
        PlatformTaskFixture fixture,
        PlatformTaskAuthorization? authorization = null,
        Func<IPlatformEventSink, IEnumerable<IPlatformTaskHandler>>? handlers = null)
    {
        var journal = new PlatformTaskJournal(fixture.JournalPath);

        return new PlatformTaskLoop(
            fixture.Channel,
            journal,
            new PlatformAwaitingStore(fixture.AwaitingPath),
            authorization ?? PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            handlers?.Invoke(NullPlatformEventSink.Instance)
                ?? [new HashAssetTaskHandler(fixture.Db)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));
    }

    private static int IndexOf(PlatformTaskFixture fixture, string methodName)
    {
        var names = fixture.Channel.CallNames;
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == methodName)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>等一个状态成立，最多等 <paramref name="timeoutMs"/>。等的是状态，不是时长。</summary>
    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10_000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"等待条件超时（{timeoutMs} ms）。");
    }
}
