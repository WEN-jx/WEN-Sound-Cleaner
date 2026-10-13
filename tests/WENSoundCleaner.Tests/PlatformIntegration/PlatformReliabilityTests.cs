using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// Stage 6-D：可靠性修复（R3 断线重连 / R4 待授权取消 / R5 状态机一致性 / R6 接单幂等）。
///
/// ============================================================
/// 【这一组测试和前面那些的区别】
/// ============================================================
/// 前面的测试问的是「功能对不对」，这一组问的是
/// **「出了故障之后还会不会自己恢复、会不会永远卡死」**。
/// 这类 bug 的共同特征是：**不报错、不崩溃，只是任务永远停在那里**。
///
/// 所以替身 <see cref="FakeTaskChannel"/> 现在按 **Platform 自己的状态机**
/// 校验每一次推进 —— 否则「循环推进了非法转换」这件事在测试里永远看不出来。
///
/// ⚠️ 仍然只验证 Cleaner 这一侧的逻辑，不构成「与 Platform 完成互通」的证据。
/// </summary>
public sealed class PlatformReliabilityTests
{
    private const string AppId = "wen.sound-cleaner";

    // ================================================================
    // R3：断线重连
    // ================================================================

    [Fact]
    public void ReconnectDelay_DoublesAndCaps()
    {
        // 纯函数，确定性断言 —— 「退避有没有封顶」不能靠计时去猜。
        var initial = TimeSpan.FromSeconds(1);
        var max = TimeSpan.FromSeconds(30);

        var delay = initial;
        var seen = new List<double> { delay.TotalSeconds };

        for (var i = 0; i < 6; i++)
        {
            delay = PlatformGateway.NextReconnectDelay(delay, initial, max);
            seen.Add(delay.TotalSeconds);
        }

        Assert.Equal(new[] { 1.0, 2, 4, 8, 16, 30, 30 }, seen);

        // 上限永远不被突破。
        Assert.All(seen, seconds => Assert.True(seconds <= 30));

        // 起点之下的值会被抬回起点（不会退化成 0 延迟的忙循环）。
        Assert.Equal(
            TimeSpan.FromSeconds(1),
            PlatformGateway.NextReconnectDelay(TimeSpan.Zero, initial, max));
    }

    [Fact]
    public async Task StartConnectSupervisor_WhenDisabled_StartsNothingAndNeverConnects()
    {
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(PlatformIntegrationOptions.Disabled, fixture.Db);

        Assert.False(gateway.StartConnectSupervisor());

        // 给它足够的时间去（错误地）敲管道。
        Thread.Sleep(200);

        // ⭐ 产品硬约束 ①：未启用时连一次都不许试 —— 不是「试了但失败」。
        Assert.Equal(0, gateway.ConnectAttempts);
    }

    [Fact]
    public async Task StartConnectSupervisor_RetriesWithBackoff_AfterAFailedAttempt()
    {
        // ⭐ 这条就是 R3 本身：Stage 6-A 之前只连一次，接不上就永远不接了。
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(
            FastFailOptions(backoffMs: 40, backoffMaxMs: 80),
            fixture.Db,
            NullPlatformLogger.Instance);

        Assert.True(gateway.StartConnectSupervisor(), "第一次启动监督循环应当成功。");

        // 启动监督循环本身必须立刻返回（连接要等超时，绝不能卡住调用方）。
        await WaitUntil(
            () => gateway.ConnectAttempts >= 3,
            $"监督循环应当反复重试（当前 {gateway.ConnectAttempts} 次）");

        Assert.False(gateway.IsConnected);
    }

    [Fact]
    public async Task StartConnectSupervisor_IsIdempotent()
    {
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(FastFailOptions(), fixture.Db);

        Assert.True(gateway.StartConnectSupervisor());

        // ⭐ 两个监督循环会各自建客户端、互相抢连接 —— 必须只有一个。
        Assert.False(gateway.StartConnectSupervisor());
        Assert.False(gateway.StartConnectSupervisor());
    }

    [Fact]
    public async Task Dispose_StopsTheReconnectLoop()
    {
        using var fixture = new PlatformTaskFixture();

        var gateway = new PlatformGateway(
            FastFailOptions(backoffMs: 30, backoffMaxMs: 40), fixture.Db);

        gateway.StartConnectSupervisor();

        await WaitUntil(() => gateway.ConnectAttempts >= 2, "监督循环应当已经开始重试");

        await gateway.DisposeAsync();

        var afterDispose = gateway.ConnectAttempts;

        // ⚠️ 这里等的是「一个明显足够长、足以让活着的循环再敲很多次」的窗口。
        Thread.Sleep(400);

        Assert.Equal(afterDispose, gateway.ConnectAttempts);
    }

    [Fact]
    public async Task StartConnectSupervisor_DoesNotBlockTheCaller()
    {
        using var fixture = new PlatformTaskFixture();

        // 连接超时故意设成 3 秒 —— 如果监督循环在调用线程上跑，这里就会卡 3 秒。
        await using var gateway = new PlatformGateway(
            new PlatformIntegrationOptions
            {
                Enabled = true,
                PipeName = NonexistentPipe(),
                ConnectTimeoutMs = 3000,
                ReconnectBackoffMs = 1000,
                ReconnectBackoffMaxMs = 2000,
            },
            fixture.Db);

        var stopwatch = Stopwatch.StartNew();
        var started = gateway.StartConnectSupervisor();
        stopwatch.Stop();

        Assert.True(started);

        // 产品硬约束 ④：启动路径不能被 Platform 拖住。
        Assert.True(
            stopwatch.ElapsedMilliseconds < 1000,
            $"启动监督循环耗时 {stopwatch.ElapsedMilliseconds} 毫秒 —— 它必须在后台线程上跑。");
    }

    // ================================================================
    // R5：状态机与文档实现一致
    // ================================================================

    [Fact]
    public async Task UnsupportedTaskType_FailsThroughRunning_NeverJumpsFromAcceptedToFailed()
    {
        // ⭐⭐ R5 的原始症状：循环走的是 Accepted → Failed。
        //     这条在 Platform 上是【非法】转换（TasksModel.cs:105），
        //     会被 TaskStateIllegal 拒绝，任务永远卡在 Accepted 上，
        //     而 ListPendingTasks 只看 Created/Pending ⇒ 它从此消失。
        using var fixture = new PlatformTaskFixture();

        fixture.Channel.AddPendingTask("task-org", TaskType.OrganizeLibrary, AppId);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-org")?.Status == TaskStatus.Failed);

        Assert.Equal("TASK_TYPE_UNSUPPORTED", fixture.Channel.Get("task-org")!.Error!.Code);

        // ⭐ 完整的推进路径必须是逐级合法的，而且【经过 Running】。
        Assert.Equal(
            new[] { TaskStatus.Created, TaskStatus.Accepted, TaskStatus.Running, TaskStatus.Failed },
            fixture.Channel.StatusPathOf("task-org"));

        Assert.DoesNotContain(
            fixture.Channel.StatusTransitions,
            t => t.From == TaskStatus.Accepted && t.To == TaskStatus.Failed);
    }

    [Fact]
    public async Task HashTask_StatusPathIsAcceptedRunningCompleted()
    {
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("ok.wav", fill: 5);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-ok", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-ok")?.Status == TaskStatus.Completed);

        Assert.Equal(
            new[] { TaskStatus.Created, TaskStatus.Accepted, TaskStatus.Running, TaskStatus.Completed },
            fixture.Channel.StatusPathOf("task-ok"));
    }

    [Fact]
    public async Task ApprovedWaitingForUserTask_GoesThroughRunning_BeforeCompleted()
    {
        // ⭐⭐ R5 的正面要求：WaitingForUser **不得**直接跳到 Completed。
        //     必须 WaitingForUser → Running → Completed。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\approved.wav");
        var targetDir = fixture.Directory.CreateSubdirectory("approved");
        var target = Path.Combine(targetDir, "approved.wav");

        fixture.Channel.AddPendingTask(
            "task-approve",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-approve")?.Status == TaskStatus.WaitingForUser);

        var decision = await loop.ApproveAsync("task-approve");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        await WaitUntil(() => fixture.Channel.Get("task-approve")?.Status == TaskStatus.Completed);

        Assert.Equal(
            new[]
            {
                TaskStatus.Created, TaskStatus.Accepted, TaskStatus.WaitingForUser,
                TaskStatus.Running, TaskStatus.Completed,
            },
            fixture.Channel.StatusPathOf("task-approve"));

        Assert.True(File.Exists(target), "批准之后文件应当真的被搬过去了。");
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task Recovery_GoesThroughInterrupted_BeforeRecoverable()
    {
        using var fixture = new PlatformTaskFixture();

        var journal = new PlatformTaskJournal(fixture.JournalPath);
        Assert.True(journal.Begin("task-stuck", TaskType.HashAsset));

        fixture.Channel.AddPendingTask("task-stuck", TaskType.HashAsset, AppId);
        fixture.Channel.SetStatus("task-stuck", TaskStatus.Running);

        await using var loop = BuildLoop(fixture, journal);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-stuck")?.Status == TaskStatus.Recoverable);

        // Running → Recoverable 是非法跳跃（TasksModel.cs:106/108），必须经由 Interrupted。
        // ⚠️ 路径含起点：任务是被 SetStatus 直接置成 Running 的（那是故障前的既成状态，
        //    不是循环推进的），所以序列以 Running 开头 —— 循环自己推进的只有后两步。
        Assert.Equal(
            new[] { TaskStatus.Running, TaskStatus.Interrupted, TaskStatus.Recoverable },
            fixture.Channel.StatusPathOf("task-stuck"));

        Assert.DoesNotContain(
            fixture.Channel.StatusTransitions,
            t => t.From == TaskStatus.Running && t.To == TaskStatus.Recoverable);
    }

    // ================================================================
    // R6：接单幂等
    // ================================================================

    [Fact]
    public async Task Accept_WhenTheResponseIsLost_StillExecutesExactlyOnce()
    {
        // ⭐⭐ R6 的核心场景：Platform 接了单，但响应在网络上丢了。
        //     如果把它当成失败，任务就会永远卡在 Accepted 上（见 R5 的说明）。
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("lost.wav", fill: 9);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-lost", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);
        fixture.Channel.AcceptMode = AcceptBehavior.FailAfterAccepting;

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-lost")?.Status == TaskStatus.Completed);

        // 只执行了一次：接单也只发了一次（循环没有反复重接同一条任务）。
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));

        // 而且【没有】把它当成失败。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.FailTaskAsync)));
    }

    [Fact]
    public async Task Accept_WhenTheRequestNeverArrived_KeepsTheTaskClaimable()
    {
        // 请求根本没到 Platform ⇒ 任务还是可接手状态，必须**重试**，而不是判它失败。
        using var fixture = new PlatformTaskFixture();

        fixture.Channel.AddPendingTask("task-retry", TaskType.HashAsset, AppId);
        fixture.Channel.AcceptMode = AcceptBehavior.FailBeforeAccepting;

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(
            () => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)) >= 2,
            "接单失败之后应当继续重试");

        // ⭐ 绝不能把一个还没接手的任务判死：FailTask 从 Created/Pending 出发是非法转换。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.FailTaskAsync)));
        Assert.Equal(TaskStatus.Created, fixture.Channel.Get("task-retry")!.Status);
    }

    [Fact]
    public async Task Accept_IsJournaledBeforeTheRequestIsSent()
    {
        // ⭐⭐ R6 的另一半：账本必须在【接单之前】写。
        //     否则「Platform 已接单、本地还没推进 Running」这半秒里进程被杀，
        //     重启后既看不到它（ListPendingTasks 不返回 Accepted），
        //     账本里也没有它 ⇒ 任务永久卡死、无人知晓。
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("order.wav", fill: 2);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-order", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        var probe = new JournalProbeChannel(fixture.Channel, fixture.JournalPath);

        await using var loop = new PlatformTaskLoop(
            probe,
            new PlatformTaskJournal(fixture.JournalPath),
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new HashAssetTaskHandler(fixture.Db)],
            AppId,
            NullPlatformLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20));

        loop.Start();

        await WaitUntil(() => probe.SawJournalEntryAtAcceptTime is not null);

        // ⭐ 接单那一刻，账本里【必须已经有】这条任务。
        Assert.Equal("task-order", probe.SawJournalEntryAtAcceptTime);
    }

    // ================================================================
    // R2 竞态：批准与「轮询收尾」的交接
    // ================================================================

    [Fact]
    public async Task Approve_WhileTheLoopIsStillFinishingTheWaitingTransition_StillExecutes()
    {
        // ⭐⭐ 这是一条**确定性**复现，不靠 sleep 猜时序。
        //
        // 【竞态是什么】
        // 轮询循环把破坏性任务推进到 WaitingForUser 的顺序是：
        //     ① 回写 Platform 状态 → ② 写本地待授权清单 → ③ 记日志 → ④ finally 放开「正在处理」。
        // 界面一看到清单里有条目就允许用户点「批准」，也就是用户可以在 ② 之后、④ 之前点。
        // 旧实现在这个窗口里会因为互斥被占而**直接返回**，于是：
        //     · 界面显示「已批准」；
        //     · 文件一动没动；
        //     · 而清单条目已经被移走 ⇒ 任务在 Platform 上永远停在 WaitingForUser，
        //       本地也再没有任何人知道它存在。
        //
        // 【怎么做到确定性的】
        // 用一个「会在第 ③ 步停车」的日志实现，把循环**钉在窗口里**：
        // 此刻清单里一定有它（② 已完成），而「正在处理」一定还被占着（④ 还没到）。
        // 于是「批准到底有没有等」这件事变成了一次可断言的事实，而不是一场赛跑。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\race.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("race"), "race.wav");

        fixture.Channel.AddPendingTask(
            "task-race",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        var gate = new WaitingTransitionGate();
        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);

        await using var loop = BuildMoveLoop(fixture, awaiting, logger: gate);

        loop.Start();

        // 循环现在被钉在窗口里（② 已完成、④ 还没到）。
        await gate.Parked;

        Assert.True(awaiting.Contains("task-race"), "此刻清单里应当已经有这条任务。");
        Assert.False(File.Exists(target), "批准之前绝不能动文件。");

        var approve = loop.ApproveAsync("task-race");

        // ⭐⭐ 判据：批准必须**等**循环把这一轮收尾，而不是直接放弃。
        //     修复之前这里会是 true（已经返回），而且返回的是「已批准但没执行」。
        Assert.False(
            approve.IsCompleted,
            "批准必须等轮询循环放开这一轮处理，不能在这个窗口里直接放弃。");

        gate.Release();

        var decision = await approve;

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        // ⭐ 真正的后果断言：文件必须真的被搬过去了，任务必须真的完成。
        Assert.True(File.Exists(target), "批准之后文件必须真的被搬过去。");
        Assert.False(File.Exists(source));
        Assert.Equal(TaskStatus.Completed, fixture.Channel.Get("task-race")!.Status);

        Assert.Equal(
            new[]
            {
                TaskStatus.Created, TaskStatus.Accepted, TaskStatus.WaitingForUser,
                TaskStatus.Running, TaskStatus.Completed,
            },
            fixture.Channel.StatusPathOf("task-race"));
    }

    // ================================================================
    // R4：等待用户授权的任务被取消
    // ================================================================

    [Fact]
    public async Task Cancel_WhileWaitingForUser_KeepsItOutOfTheList_AndNeverExecutes()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\cancel-me.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("cancelled"), "cancel-me.wav");

        fixture.Channel.AddPendingTask(
            "task-cancel",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);

        await using var loop = BuildMoveLoop(fixture, awaiting);
        loop.Start();

        await WaitUntil(() => awaiting.Contains("task-cancel"));

        // Platform 侧发来取消通知（真实环境里是一条 TaskCancelled 事件）。
        loop.RequestCancel("task-cancel");

        Assert.False(awaiting.Contains("task-cancel"));

        // 再给循环几次轮询的机会 —— 它绝不能把这条任务捡起来执行。
        await Task.Delay(200);

        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.True(File.Exists(source), "被取消的任务绝不能动文件。");
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Recovery_DoesNotTouchATaskThatIsWaitingForUser()
    {
        // ⭐ 产品硬约束 ⑨：崩溃恢复不得自动重跑可能已执行过的文件操作。
        //    对「还在等用户授权」的任务来说，恢复扫描必须原样保留它 ——
        //    既不能执行、也不能把它标成 Recoverable 让它有机会被重做。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\waiting.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("waiting"), "waiting.wav");

        fixture.Channel.AddPendingTask(
            "task-waiting",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);
        var journal = new PlatformTaskJournal(fixture.JournalPath);

        await using (var first = BuildMoveLoop(fixture, awaiting, journal))
        {
            first.Start();
            await WaitUntil(() => awaiting.Contains("task-waiting"));
        }

        // 模拟「进程重启」：账本里恰好留着这条（上一轮还没销账），Platform 上是 WaitingForUser。
        Assert.True(journal.Begin("task-waiting", TaskType.MoveAsset));

        await using var second = BuildMoveLoop(
            fixture, new PlatformAwaitingStore(fixture.AwaitingPath), new PlatformTaskJournal(fixture.JournalPath));

        second.Start();

        // 等一次完整的启动扫描 + 至少一次轮询。
        await WaitUntil(
            () => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ListPendingTasksAsync)) >= 2,
            "第二次启动应当进入正常轮询");

        Assert.Equal(TaskStatus.WaitingForUser, fixture.Channel.Get("task-waiting")!.Status);

        // 绝不能被执行、也绝不能被改成 Recoverable。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.FailTaskAsync)));
        Assert.DoesNotContain(
            fixture.Channel.StatusTransitions,
            t => t.To == TaskStatus.Recoverable);

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));

        // 而且它必须还在清单里 —— 用户下次打开界面还要能看到它。
        Assert.True(awaiting.Contains("task-waiting") || new PlatformAwaitingStore(fixture.AwaitingPath).Contains("task-waiting"));
    }

    // ================================================================
    // 工具
    // ================================================================

    private static PlatformIntegrationOptions FastFailOptions(int backoffMs = 50, int backoffMaxMs = 100) =>
        new()
        {
            Enabled = true,
            PipeName = NonexistentPipe(),
            ConnectTimeoutMs = 200,
            ReconnectBackoffMs = backoffMs,
            ReconnectBackoffMaxMs = backoffMaxMs,
        };

    private static string NonexistentPipe() =>
        "WEN.Audio.Platform.absent-" + Guid.NewGuid().ToString("N");

    private static PlatformTaskLoop BuildLoop(
        PlatformTaskFixture fixture, PlatformTaskJournal? journal = null) =>
        new(
            fixture.Channel,
            journal ?? new PlatformTaskJournal(fixture.JournalPath),
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new HashAssetTaskHandler(fixture.Db)],
            AppId,
            NullPlatformLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20));

    private static PlatformTaskLoop BuildMoveLoop(
        PlatformMoveFixture fixture,
        PlatformAwaitingStore? awaiting = null,
        PlatformTaskJournal? journal = null,
        IPlatformLogger? logger = null) =>
        new(
            fixture.Channel,
            journal ?? new PlatformTaskJournal(fixture.JournalPath),
            awaiting ?? new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [
                new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: false),
                new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: true),
            ],
            AppId,
            logger ?? NullPlatformLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20));

    /// <summary>
    /// 等一个条件成立。⚠️ 是 <c>async Task</c> 而不是同步阻塞 ——
    /// 同步版会占着测试线程不放，掩盖「监督循环跑在哪个线程上」这类问题。
    /// </summary>
    private static async Task WaitUntil(
        Func<bool> condition, string description = "条件成立", int timeoutMs = 10_000)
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

        throw new TimeoutException($"等待「{description}」超时（{timeoutMs} 毫秒）。");
    }

    /// <summary>
    /// 一个「会在轮询循环把任务推进到 WaitingForUser 之后停车」的日志实现。
    ///
    /// 它把循环**钉在**「清单已写、互斥未放」那个窗口里，让「批准有没有等」
    /// 从一场赛跑变成一次可断言的事实。除此之外它什么都不做。
    ///
    /// ⚠️ 只在第一次命中标记的那条日志上停车，且最多停 10 秒 ——
    ///    测试失败时不会把整个测试进程挂死。
    /// </summary>
    private sealed class WaitingTransitionGate : IPlatformLogger
    {
        private const string Marker = "已置于 WaitingForUser";

        private readonly TaskCompletionSource _parked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ManualResetEventSlim _release = new(false);

        private int _blocked;

        /// <summary>循环已经停在窗口里了。</summary>
        public Task Parked => _parked.Task;

        /// <summary>放行循环。</summary>
        public void Release() => _release.Set();

        public void Info(string message)
        {
            if (message.Contains(Marker, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                _parked.TrySetResult();
                _release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        public void Warn(string message, Exception? exception = null)
        {
            // 这一组用例不关心日志内容。
        }
    }

    /// <summary>
    /// 一个「在接单那一刻偷看账本」的通道包装。
    ///
    /// 它回答的是一个**顺序**问题：账本到底是在接单之前写的，还是之后写的？
    /// 顺序错了不会让任何功能失败，只会让「接单之后立刻崩溃」这一种情况
    /// 变成永久死局 —— 所以必须直接断言顺序本身。
    /// </summary>
    private sealed class JournalProbeChannel : IPlatformTaskChannel
    {
        private readonly FakeTaskChannel _inner;
        private readonly string _journalPath;

        public JournalProbeChannel(FakeTaskChannel inner, string journalPath)
        {
            _inner = inner;
            _journalPath = journalPath;
        }

        /// <summary>接单那一刻账本里的内容（null = 当时账本里还没有这条任务）。</summary>
        public string? SawJournalEntryAtAcceptTime { get; private set; }

        public Task<IReadOnlyList<TaskRecord>> ListPendingTasksAsync(CancellationToken ct = default) =>
            _inner.ListPendingTasksAsync(ct);

        public Task<TaskRecord> AcceptTaskAsync(string taskId, CancellationToken ct = default)
        {
            SawJournalEntryAtAcceptTime = ReadJournalEntry(taskId);
            return _inner.AcceptTaskAsync(taskId, ct);
        }

        private string? ReadJournalEntry(string taskId)
        {
            try
            {
                if (!File.Exists(_journalPath))
                {
                    return null;
                }

                // ⚠️ 不能用 File.ReadAllBytes：SQLite / 别的写者可能持有可写句柄。
                using var stream = new FileStream(
                    _journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);

                var json = reader.ReadToEnd();

                return json.Contains($"\"TaskId\": \"{taskId}\"", StringComparison.Ordinal)
                    ? taskId
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public Task<TaskRecord> UpdateTaskStatusAsync(
            string taskId, TaskStatus status, string? waitingReason = null, CancellationToken ct = default) =>
            _inner.UpdateTaskStatusAsync(taskId, status, waitingReason, ct);

        public Task<string> ReportOperationStartedAsync(
            OperationType type,
            IReadOnlyList<AssetId>? assetIds,
            string? taskId,
            string? batchId,
            CancellationToken ct = default) =>
            _inner.ReportOperationStartedAsync(type, assetIds, taskId, batchId, ct);

        public Task CompleteOperationAsync(
            string operationId, OperationStatus status, JsonObject? details = null, CancellationToken ct = default) =>
            _inner.CompleteOperationAsync(operationId, status, details, ct);

        public Task<TaskRecord> CompleteTaskAsync(
            string taskId, TaskResult result, string? idempotencyKey, CancellationToken ct = default) =>
            _inner.CompleteTaskAsync(taskId, result, idempotencyKey, ct);

        public Task<TaskRecord> FailTaskAsync(string taskId, TaskError error, CancellationToken ct = default) =>
            _inner.FailTaskAsync(taskId, error, ct);

        public Task<TaskRecord?> GetTaskAsync(string taskId, CancellationToken ct = default) =>
            _inner.GetTaskAsync(taskId, ct);
    }
}
