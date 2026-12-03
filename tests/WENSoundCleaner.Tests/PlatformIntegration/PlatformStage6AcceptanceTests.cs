using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// Stage 6-E：**整阶段验收**。
///
/// ============================================================
/// 【它和前面几组测试的区别】
/// ============================================================
/// 6-A / 6-B / 6-C / 6-D 各自验证「我这个子阶段做的事对不对」。
/// 这一组问的是另一个问题：
///
///     **施工单 §三 的十条产品与安全硬约束，作为一个整体，到底守住了没有？**
///
/// 所以每一条测试的名字前面都挂着它守的那条约束编号（C1…C10），
/// 断言也刻意挑「最坏情况下会不会伤到用户」这一侧：
///   · 未启用时会不会偷偷连出去；
///   · 没点头之前会不会动文件；
///   · 重启之后会不会自己把上次没批的任务做了；
///   · 崩溃恢复会不会把可能已经做过的事再做一遍。
///
/// ============================================================
/// ⚠️ 【它证明了什么、没证明什么】
/// ============================================================
/// 全部断言都在 Cleaner 这一侧，用的是内存替身通道。
/// 它能证明：**Cleaner 自己不会违反这十条约束**。
/// 它【不能】证明「与真实 Platform 完成互通」——
/// 三应用联合测试不在 Stage 6 范围内（施工单 §九）。
/// </summary>
public sealed class PlatformStage6AcceptanceTests
{
    private const string AppId = PlatformIntegrationOptions.DefaultApplicationId;

    // ================================================================
    // C1 / C2：默认关闭；关闭时保持原有单机行为
    // ================================================================

    [Fact]
    public async Task C1_DisabledOptions_NeverTouchesTheSdkOrThePipe()
    {
        // 硬约束 ①：Platform 集成默认关闭。
        // ⭐ 断言的是「一次都没试过」，不是「试了但失败了」—— 两者在日志里长得一样，
        //    但前者才是约束真正要求的东西。
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(PlatformIntegrationOptions.Disabled, fixture.Db);

        Assert.False(gateway.StartConnectSupervisor());
        Assert.False(await gateway.TryConnectAsync());

        Assert.Equal(0, gateway.ConnectAttempts);
        Assert.False(gateway.IsConnected);
        Assert.Equal(ConnectionState.Disconnected, gateway.State);

        // 连出站队列都不该存在 ⇒ 任何上报都只是安静地返回 false。
        Assert.False(gateway.PublishFileDiscovered(1));
        Assert.False(gateway.PublishHashCompleted(1, "sha256:" + new string('a', 64)));
        Assert.False(gateway.PublishVolumeOffline(@"Z:\"));
    }

    [Fact]
    public void C1_SettingsAreOffByDefault_AndOnlyAnExplicitTrueTurnsThemOn()
    {
        // 硬约束 ①③：开关必须【落盘】，而且任何非预期情况都不能让它变成「开」。
        // 「连不上」是小事，「没经用户同意就连出去」是大事。
        using var dir = new TempDirectory();

        var path = Path.Combine(dir.Root, "platform-settings.json");
        var store = new PlatformSettingsStore(path);

        // ① 文件不存在。
        Assert.False(store.Load().Enabled);

        // ② 明确写 false。
        Assert.True(store.Save(new PlatformSettings { Enabled = false }));
        Assert.False(store.Load().Enabled);

        // ③ 明确写 true —— 只有这一种情况才启用。
        Assert.True(store.Save(new PlatformSettings { Enabled = true }));
        Assert.True(store.Load().Enabled);

        // ④ 文件损坏。
        File.WriteAllText(path, "{ 这不是 JSON");
        Assert.False(store.Load().Enabled);

        // ⑤ 空文件。
        File.WriteAllText(path, string.Empty);
        Assert.False(store.Load().Enabled);

        // ⑥ 字段缺失。
        File.WriteAllText(path, "{ \"pipeName\": \"X\" }");
        Assert.False(store.Load().Enabled);
    }

    [Fact]
    public async Task C3_DisabledGateway_ReportsUnavailableInsteadOfPretending()
    {
        // 硬约束 ③⑥：未启用时不能连，也不能假装「已处理」。
        // ⚠️ 尤其不能把「拒绝」显示成成功 —— 拒绝必须回写 Platform，做不到就要说做不到。
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(PlatformIntegrationOptions.Disabled, fixture.Db);

        var approve = await gateway.ApproveAsync("task-anything");
        Assert.Equal(PlatformAuthorizationOutcome.Unavailable, approve.Outcome);
        Assert.Contains("没有连上", approve.Message);

        var reject = await gateway.RejectAsync("task-anything");
        Assert.Equal(PlatformAuthorizationOutcome.Unavailable, reject.Outcome);
    }

    [Fact]
    public async Task C4_ConnectFailure_IsSwallowed_AndTheLocalDatabaseKeepsWorking()
    {
        // 硬约束 ④：Platform 离线不得阻塞本地功能。
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(
            new PlatformIntegrationOptions
            {
                Enabled = true,
                PipeName = AbsentPipe(),
                ConnectTimeoutMs = 200,
            },
            fixture.Db);

        // 不抛 —— 这是调用方唯一需要处理的契约。
        Assert.False(await gateway.TryConnectAsync());
        Assert.False(gateway.IsConnected);

        // ⭐ 真正要断言的后果：本地功能照常。写一条、读回来。
        var (fileId, assetId) = fixture.AddMappedFile(@"E:\demo\still-works.wav");

        Assert.NotNull(fixture.Db.GetFileById(fileId));
        Assert.False(string.IsNullOrWhiteSpace(assetId));
    }

    [Fact]
    public async Task C4_SupervisorKeepsRetrying_WithoutEverBlockingOrThrowing()
    {
        // 硬约束 ④⑤：离线时要重试，但必须是退避重试、且绝不阻塞调用方。
        using var fixture = new PlatformTaskFixture();

        await using var gateway = new PlatformGateway(
            new PlatformIntegrationOptions
            {
                Enabled = true,
                PipeName = AbsentPipe(),
                ConnectTimeoutMs = 150,
                ReconnectBackoffMs = 40,
                ReconnectBackoffMaxMs = 60,
            },
            fixture.Db);

        var stopwatch = Stopwatch.StartNew();
        Assert.True(gateway.StartConnectSupervisor());
        stopwatch.Stop();

        Assert.True(
            stopwatch.ElapsedMilliseconds < 1000,
            $"启动监督循环耗时 {stopwatch.ElapsedMilliseconds} 毫秒 —— 它必须在后台线程上跑。");

        await WaitUntil(() => gateway.ConnectAttempts >= 3, "监督循环应当反复退避重试");

        // 一直连不上，但上报既不抛也不阻塞。
        Assert.False(gateway.PublishFileDiscovered(1));
        Assert.False(gateway.IsConnected);
    }

    // ================================================================
    // C5 / C6：授权闸门 —— 未授权前绝不执行任何文件操作
    // ================================================================

    [Fact]
    public async Task C5_DestructiveTask_IsNeverExecutedBeforeApproval()
    {
        // 硬约束 ⑤⑥：任何涉及文件操作的外部任务都必须先过 Cleaner 本地授权。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\gate.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("gate"), "gate.wav");

        fixture.Channel.AddPendingTask(
            "task-gate",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            // ⚠️ 注意：即使任务【自己】带上了 confirmed: true，也仍然要过用户这一关。
            //    那是第二道闸门，不是第一道的替代品。
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-gate")?.Status == TaskStatus.WaitingForUser);

        Assert.True(File.Exists(source), "没点头之前，源文件必须原地不动。");
        Assert.False(File.Exists(target), "没点头之前，目标位置绝不能出现文件。");
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
    }

    [Fact]
    public async Task C5_NonDestructiveTask_ExecutesWithoutEnteringTheAwaitingList()
    {
        // 硬约束 ⑤ 的另一面：闸门只挡「会动文件」的任务。
        // 算个哈希不需要用户点头 —— 否则接入就变成了一个只会堆积待办的功能。
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("hash-me.wav", fill: 7);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-hash", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        await using var loop = BuildHashLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-hash")?.Status == TaskStatus.Completed);

        Assert.Empty(loop.AwaitingTasks);
        Assert.Equal(
            new[] { TaskStatus.Created, TaskStatus.Accepted, TaskStatus.Running, TaskStatus.Completed },
            fixture.Channel.StatusPathOf("task-hash"));
    }

    [Fact]
    public async Task C6_UnauthorizedTask_IsNeitherCompletedNorFailed_ItJustWaits()
    {
        // 硬约束 ⑥ + R5：未授权 ≠ 失败。
        // ⚠️ 如果把「等用户点头」当成失败上报，Platform 上的任务就结束了，
        //    用户再也没有机会批准它 —— 界面上的「批准」会变成一句永远够不着的空话。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\wait.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("wait"), "wait.wav");

        fixture.Channel.AddPendingTask(
            "task-wait",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-wait")?.Status == TaskStatus.WaitingForUser);

        // 再给它几轮轮询的机会 —— 状态绝不能自己往下走。
        await Task.Delay(200);

        Assert.Equal(TaskStatus.WaitingForUser, fixture.Channel.Get("task-wait")!.Status);
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.FailTaskAsync)));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task C6_Rejection_WritesCancelledBack_AndNeverTouchesTheFile()
    {
        // 硬约束 ⑥：拒绝必须【如实回写】，不能只是本地删掉就当没发生。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\reject.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("rejected"), "reject.wav");

        fixture.Channel.AddPendingTask(
            "task-reject",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);

        await using var loop = BuildMoveLoop(fixture, awaiting);
        loop.Start();

        await WaitUntil(() => awaiting.Contains("task-reject"));

        var decision = await loop.RejectAsync("task-reject");

        Assert.Equal(PlatformAuthorizationOutcome.Rejected, decision.Outcome);
        Assert.Equal(TaskStatus.Cancelled, fixture.Channel.Get("task-reject")!.Status);
        Assert.False(awaiting.Contains("task-reject"));

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    // ================================================================
    // C7：启动时绝不自动接受待授权任务
    // ================================================================

    [Fact]
    public async Task C7_Restart_DoesNotAutoAcceptATaskThatWasWaitingForUser()
    {
        // 硬约束 ⑦：禁止启动时自动接受待授权任务。
        // ⭐ 这是最容易被「顺手做掉」的一条：重启后看到一条 WaitingForUser，
        //    「反正清单里都写着呢，直接执行吧」—— 那等于把用户的一次沉默当成同意。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\resume.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("resume"), "resume.wav");

        fixture.Channel.AddPendingTask(
            "task-resume",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        // 模拟「上次退出时它正等着用户点头」：Platform 侧 WaitingForUser + 本地清单有它。
        fixture.Channel.SetStatus("task-resume", TaskStatus.WaitingForUser);

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);
        Assert.True(awaiting.Add(new PlatformAwaitingTask(
            "task-resume",
            TaskType.MoveAsset,
            "wen.audio.library",
            "这是一次会改动磁盘文件的操作，需要你确认。",
            DateTimeOffset.UtcNow,
            [new PlatformAwaitingAsset(assetId, null, source, target, null)])));

        await using var loop = BuildMoveLoop(fixture, awaiting);
        loop.Start();

        await WaitUntil(
            () => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ListPendingTasksAsync)) >= 2,
            "重启后应当进入正常轮询");

        // ⭐ 它必须原样待着 —— 既没被执行，也没被改状态，也没从清单里消失。
        Assert.Equal(TaskStatus.WaitingForUser, fixture.Channel.Get("task-resume")!.Status);
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));

        Assert.True(awaiting.Contains("task-resume"), "重启后用户还得能在界面上看到它。");
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    // ================================================================
    // C8：批准之前必须重新检查源文件与目标路径
    // ================================================================

    [Fact]
    public async Task C8_Approval_ReChecksTheTargetPath_AndRefusesWhenItGotOccupied()
    {
        // 硬约束 ⑧：等待授权期间磁盘可能已经变了，批准时必须重新检查目标路径。
        // ⭐ 用户点头同意的是「把 A 搬到 B」，不是「把 B 覆盖掉」。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\conflict.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("conflict"), "conflict.wav");

        fixture.Channel.AddPendingTask(
            "task-conflict",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-conflict")?.Status == TaskStatus.WaitingForUser);

        // 用户还在犹豫的时候，目标位置被别人占了。
        File.WriteAllText(target, "别人先放这儿的，不许覆盖");

        var decision = await loop.ApproveAsync("task-conflict");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        // ⭐ 后果断言：目标内容一个字都没变，源文件还在原地。
        Assert.Equal("别人先放这儿的，不许覆盖", File.ReadAllText(target));
        Assert.True(File.Exists(source));

        var result = fixture.Channel.Get("task-conflict")!.Result;
        Assert.NotNull(result);
        Assert.Equal(0, result!.SuccessCount);
    }

    [Fact]
    public async Task C8_Approval_ReChecksTheSourceFile_AndDoesNotMoveSomethingThatIsGone()
    {
        // 硬约束 ⑧：源文件在等待期间消失了 —— 批准时必须以磁盘为准，不能按旧记录硬搬。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\vanished.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("vanished"), "vanished.wav");

        fixture.Channel.AddPendingTask(
            "task-vanished",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-vanished")?.Status == TaskStatus.WaitingForUser);

        File.Delete(source);
        Assert.False(File.Exists(source));

        var decision = await loop.ApproveAsync("task-vanished");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        // ⭐ 绝不能凭空在目标位置造出一个文件，也绝不能把失败说成成功。
        Assert.False(File.Exists(target));

        var result = fixture.Channel.Get("task-vanished")!.Result;
        Assert.NotNull(result);
        Assert.Equal(0, result!.SuccessCount);
    }

    [Fact]
    public async Task C8_Approval_ReReadsTheTaskFromPlatform_AndDoesNothingWhenItIsNoLongerWaiting()
    {
        // 硬约束 ⑧ 的前半句：本地清单只是给人看的，真正要执行的是 Platform 上那条任务的当前状态。
        // 别人（或用户自己）已经取消过它了 —— 批准绝不能把它「复活」。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\stale.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("stale"), "stale.wav");

        fixture.Channel.AddPendingTask(
            "task-stale",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-stale")?.Status == TaskStatus.WaitingForUser);

        // Platform 侧状态变了（真实环境里是一条 TaskCancelled 事件 / 另一个应用的决定）。
        fixture.Channel.SetStatus("task-stale", TaskStatus.Cancelled);

        var decision = await loop.ApproveAsync("task-stale");

        Assert.Equal(PlatformAuthorizationOutcome.AlreadyDecided, decision.Outcome);

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    // ================================================================
    // C9：崩溃恢复不得自动重跑可能已执行过的文件操作
    // ================================================================

    [Fact]
    public async Task C9_Recovery_MarksRunningAsRecoverable_WithoutRerunningIt()
    {
        // 硬约束 ⑨：崩溃前它可能已经移动了 5 个文件里的 3 个。
        // 重跑会把那 3 个再动一次 —— 对「会动用户文件」的操作来说这是不可接受的猜测。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\crash.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("crash"), "crash.wav");

        fixture.Channel.AddPendingTask(
            "task-crash",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        // 模拟「上次执行到一半进程被杀」：Platform 上停在 Running，本地账本里还记着它。
        fixture.Channel.SetStatus("task-crash", TaskStatus.Running);

        var journal = new PlatformTaskJournal(fixture.JournalPath);
        Assert.True(journal.Begin("task-crash", TaskType.MoveAsset));

        await using var loop = BuildMoveLoop(fixture, journal: journal);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-crash")?.Status == TaskStatus.Recoverable);

        Assert.Equal(
            new[] { TaskStatus.Running, TaskStatus.Interrupted, TaskStatus.Recoverable },
            fixture.Channel.StatusPathOf("task-crash"));

        // ⭐ 恢复只迁移状态，绝不碰文件。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
    }

    [Fact]
    public async Task C9_Recovery_NeverFailsOrCompletesAnything()
    {
        // 硬约束 ⑨ 的另一面：恢复阶段「报失败」和「报完成」都是说谎 ——
        // 我们并不知道它到底做完没有。唯一诚实的说法是「可恢复，等人决定」。
        using var fixture = new PlatformTaskFixture();

        var journal = new PlatformTaskJournal(fixture.JournalPath);
        Assert.True(journal.Begin("task-unknown", TaskType.HashAsset));

        fixture.Channel.AddPendingTask("task-unknown", TaskType.HashAsset, AppId);
        fixture.Channel.SetStatus("task-unknown", TaskStatus.Running);

        await using var loop = BuildHashLoop(fixture, journal);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-unknown")?.Status == TaskStatus.Recoverable);

        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.FailTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    [Fact]
    public async Task C9_Recovery_LeavesAWaitingForUserTaskExactlyWhereItIs()
    {
        // 硬约束 ⑨ 与 R2 的交界处：账本里有它、Platform 上还在等用户。
        // 恢复扫描既不能执行它，也不能把它标成 Recoverable —— 那会让它有机会被重做。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\held.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("held"), "held.wav");

        fixture.Channel.AddPendingTask(
            "task-held",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        fixture.Channel.SetStatus("task-held", TaskStatus.WaitingForUser);

        var journal = new PlatformTaskJournal(fixture.JournalPath);
        Assert.True(journal.Begin("task-held", TaskType.MoveAsset));

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);
        Assert.True(awaiting.Add(new PlatformAwaitingTask(
            "task-held",
            TaskType.MoveAsset,
            "wen.audio.library",
            "这是一次会改动磁盘文件的操作，需要你确认。",
            DateTimeOffset.UtcNow,
            [new PlatformAwaitingAsset(assetId, null, source, target, null)])));

        await using var loop = BuildMoveLoop(fixture, awaiting, journal);
        loop.Start();

        await WaitUntil(
            () => fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ListPendingTasksAsync)) >= 2,
            "恢复扫描之后应当进入正常轮询");

        Assert.Equal(TaskStatus.WaitingForUser, fixture.Channel.Get("task-held")!.Status);
        Assert.DoesNotContain(fixture.Channel.StatusTransitions, t => t.To == TaskStatus.Recoverable);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    // ================================================================
    // C10：Platform 1.0 公共协议保持冻结
    // ================================================================

    [Fact]
    public void C10_ProtocolConstants_AreExactlyTheFrozenOnes()
    {
        // 硬约束 ⑩：Cleaner 只能用 Platform 已经定义好的东西，不能自己发明。
        // 这四条只要有一条被「顺手改一下」，接入就会以最难查的方式坏掉：
        // 管道名不一致 = 连接超时；协议版本不一致 = 兼容性检查失败；
        // 应用 ID 变了 = 在 Platform 眼里变成一个新应用（任务、幂等键、事件来源全部错位）。
        Assert.Equal("WEN.Audio.Platform.v1", PlatformIntegrationOptions.DefaultPipeName);
        // 断言"跟随 Platform 契约的当前版本"，而不是写死某个号：
        // 写死会变成"平台升了、Cleaner 还报旧版本"，而这种漂移不报错，
        // 只会让新方法悄悄不可用（Library 就因此在 1.2 上停了两个版本）。
        Assert.Equal(WEN.Audio.Contracts.ProtocolVersions.Current, PlatformIntegrationOptions.ProtocolVersion);
        Assert.Equal("wen.sound-cleaner", PlatformIntegrationOptions.DefaultApplicationId);
        Assert.Equal(ApplicationKind.SoundCleaner, PlatformIntegrationOptions.Kind);
    }

    [Fact]
    public void C10_DeclaredCapabilities_AreAllRealPlatformCapabilities()
    {
        // 硬约束 ⑩：声明给 Platform 的能力必须都是 Capability 枚举里真实存在的值。
        // ⭐ 顺带钉住一个已经查证过的事实：Platform 1.0 的 Capability 里【没有】Delete，
        //    而 Cleaner 确实会把文件送进回收站 —— 我们靠声明 Organize 来覆盖它，
        //    而不是去改 Platform 的枚举（那正是协议冻结要禁止的事）。
        var declared = PlatformIntegrationOptions.DeclaredCapabilities;

        Assert.NotEmpty(declared);
        Assert.All(declared, capability => Assert.True(Enum.IsDefined(capability)));
        Assert.Equal(declared.Count, declared.Distinct().Count());

        Assert.False(
            Enum.IsDefined(typeof(Capability), "Delete"),
            "Platform 1.0 的 Capability 里不该出现 Delete —— 若出现了，说明协议被改过。");
    }

    // ================================================================
    // 端到端旅程（跨 6-A / 6-B / 6-C 的能力合在一起跑一遍）
    // ================================================================

    [Fact]
    public async Task Journey_AwaitingListIsReadableWithoutConnecting_ButNotExecutable()
    {
        // 6-B 的核心承诺：用户完全可能先关掉程序、第二天再打开来处理待授权任务 ——
        // 那时候还没连上 Platform，但清单必须已经能读出来。
        // 而 6-A 的承诺是：没启用时连一次都不许试。
        // 两条同时成立才是对的：**看得见、点不动**。
        using var fixture = new PlatformTaskFixture();

        var awaiting = new PlatformAwaitingStore(fixture.AwaitingPath);
        Assert.True(awaiting.Add(new PlatformAwaitingTask(
            "task-offline",
            TaskType.MoveAsset,
            "wen.audio.library",
            "这是一次会改动磁盘文件的操作，需要你确认。",
            DateTimeOffset.UtcNow,
            [new PlatformAwaitingAsset("asset:offline", 42, @"H:\1\offline.wav", @"H:\2\offline.wav", null)])));

        var wiring = new PlatformTaskWiring(
            fixture.JournalPath,
            fixture.AwaitingPath,
            PlatformTaskAuthorization.Default,
            _ => Array.Empty<IPlatformTaskHandler>());

        await using var gateway = new PlatformGateway(
            PlatformIntegrationOptions.Disabled, fixture.Db, taskWiring: wiring);

        // 看得见。
        var entry = Assert.Single(gateway.AwaitingTasks);
        Assert.Equal("task-offline", entry.TaskId);
        Assert.Equal(@"H:\1\offline.wav", Assert.Single(entry.Assets).SourcePath);

        // 点不动。
        Assert.Equal(
            PlatformAuthorizationOutcome.Unavailable,
            (await gateway.ApproveAsync("task-offline")).Outcome);

        // 而且一次都没试过连。
        Assert.Equal(0, gateway.ConnectAttempts);
    }

    [Fact]
    public async Task Journey_PollToApprovalToMove_ExecutesExactlyOnce_ThroughRunning()
    {
        // 把 6-B（授权闭环）+ 6-D（状态机 / 幂等）串起来跑一遍：
        //   轮询发现 → 接单 → 进待授权 → 用户批准 → 重读 → 执行 → 完成。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\journey.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("journey"), "journey.wav");

        fixture.Channel.AddPendingTask(
            "task-journey",
            TaskType.MoveAsset,
            AppId,
            [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildMoveLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-journey")?.Status == TaskStatus.WaitingForUser);

        var decision = await loop.ApproveAsync("task-journey");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        // 文件真的搬过去了。
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));

        // 状态推进逐级合法，而且【经过 Running】——
        // 绝不出现 WaitingForUser 直接跳到 Completed（R5）。
        Assert.Equal(
            new[]
            {
                TaskStatus.Created, TaskStatus.Accepted, TaskStatus.WaitingForUser,
                TaskStatus.Running, TaskStatus.Completed,
            },
            fixture.Channel.StatusPathOf("task-journey"));

        // 恰好一次：接单一次、登记一次、完成一次。
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));

        // 幂等键必须是确定性的（Platform 靠它去重）。
        Assert.Equal(
            new[] { "wen.sound-cleaner:task-journey" },
            fixture.Channel.CompletedIdempotencyKeys);

        Assert.Empty(loop.AwaitingTasks);
    }

    [Fact]
    public async Task Journey_CancelledWhileWaiting_IsRemovedFromTheList_AndNeverExecutes()
    {
        // R4 的端到端形态：Platform 在用户还没决定时把任务取消了。
        // 它必须从界面上消失（否则用户点「批准」必然失败），而且绝不能被执行。
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\cancel.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("cancelled"), "cancel.wav");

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

        loop.RequestCancel("task-cancel");

        Assert.False(awaiting.Contains("task-cancel"));

        await Task.Delay(200);

        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    // ================================================================
    // 工具
    // ================================================================

    private static string AbsentPipe() =>
        "WEN.Audio.Platform.absent-" + Guid.NewGuid().ToString("N");

    private static PlatformTaskLoop BuildHashLoop(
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
        PlatformTaskJournal? journal = null) =>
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
            NullPlatformLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20));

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
}
