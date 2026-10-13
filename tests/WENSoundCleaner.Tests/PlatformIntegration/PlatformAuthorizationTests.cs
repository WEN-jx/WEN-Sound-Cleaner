using System.Diagnostics;
using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// Stage 6-B：WaitingForUser 授权闭环（解决 R2）。
///
/// ============================================================
/// 【R2 是什么】
/// ============================================================
/// 授权闸门把破坏性任务推进到 <c>WaitingForUser</c> 之后就**没有出口**了：
///   · 状态只存在 Platform 上，本地不保存；
///   · <c>ListPendingTasks</c> 只返回 <c>Created</c> / <c>Pending</c>，
///     永远看不到 WaitingForUser 的任务。
///   ⇒ 任务在 Platform 上**永远卡住**。
///
/// 这一组测试守的就是「出口真的存在」：
///   ① 待授权任务**落盘**（重启还在）；
///   ② 批准之后**才**动文件，而且走的是与轮询完全相同的那条链路；
///   ③ 拒绝会**如实回写** Platform 为 Cancelled；
///   ④ 取消 / 已别处决定 / Platform 上消失 —— 都会被对账掉，**且绝不执行**。
///
/// ⚠️ 全部用内存版通道替身 + 临时目录。它证明的是 **Cleaner 这一侧**的自洽性，
///    不构成「与 Platform 完成互通」的证据（施工单第九节的措辞要求）。
/// </summary>
public sealed class PlatformAuthorizationTests
{
    private const string AppId = "wen.sound-cleaner";

    // ============================================================
    // ① 待授权任务必须落盘
    // ============================================================

    [Fact]
    public async Task DestructiveTask_IsPersistedWithSourceAndTargetPaths()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-wait", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        var entry = loop.AwaitingTasks[0];

        Assert.Equal("task-wait", entry.TaskId);
        Assert.Equal(TaskType.MoveAsset, entry.Type);
        Assert.Equal("wen.audio.library", entry.SourceApplicationId);
        Assert.Contains("授权", entry.WaitingReason);

        // ⭐ 界面要显示「从哪搬到哪」—— 这两条必须在落盘的那一刻就记下来，
        //    而不是等用户点开面板时再猜（那时文件可能已经变了）。
        var asset = Assert.Single(entry.Assets);
        Assert.Equal(assetId, asset.AssetId);
        Assert.Equal(source, asset.SourcePath);
        Assert.Equal(target, asset.TargetPath);
    }

    [Fact]
    public async Task AwaitingList_SurvivesRestart()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-restart", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using (var first = BuildLoop(fixture))
        {
            first.Start();
            await WaitUntil(() => first.AwaitingTasks.Count == 1);
        }

        // 「重启」：换一个全新的 store 实例读同一个文件。
        var reopened = new PlatformAwaitingStore(fixture.AwaitingPath);
        var entry = Assert.Single(reopened.Entries);

        Assert.Equal("task-restart", entry.TaskId);
        Assert.Equal(source, Assert.Single(entry.Assets).SourcePath);
    }

    [Fact]
    public async Task NonDestructiveTask_ExecutesDirectly_AndNeverEntersAwaitingList()
    {
        using var fixture = new PlatformTaskFixture();
        using var dir = new TempDirectory();

        var path = dir.CreateFile("h.wav", fill: 5);
        var (fileId, assetId) = fixture.AddMappedFile(path);
        fixture.AssetMap.BindPlatformAssetId(fileId, assetId);

        fixture.Channel.AddPendingTask("task-hash", TaskType.HashAsset, AppId, [AssetId.Parse(assetId)]);

        await using var loop = BuildHashLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-hash")?.Status == TaskStatus.Completed);

        Assert.Empty(loop.AwaitingTasks);
    }

    // ============================================================
    // ② 批准 —— 唯一一条「外部任务动用户文件」的合法入口
    // ============================================================

    [Fact]
    public async Task Approve_ExecutesTheTask_AndMovesTheFile()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-ok", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        // ⭐ 在批准之前：文件一动没动。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));

        var decision = await loop.ApproveAsync("task-ok");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, decision.Outcome);

        // ⭐ 批准之后：文件真的搬过去了，任务真的完成了。
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(TaskStatus.Completed, fixture.Channel.Get("task-ok")!.Status);
        Assert.Empty(loop.AwaitingTasks);

        // ⭐ 走的仍然是「接单 → 登记操作 → 完成」那条链路里的后三步
        //    （接单在进入 WaitingForUser 之前已经做过了，不会再做第二次）。
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.AcceptTaskAsync)));
    }

    [Fact]
    public async Task Approve_Twice_ExecutesOnlyOnce()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-twice", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        var first = await loop.ApproveAsync("task-twice");
        var second = await loop.ApproveAsync("task-twice");

        Assert.Equal(PlatformAuthorizationOutcome.Executed, first.Outcome);

        // ⭐ 第二次必须被挡住（清单里已经没有它了）——
        //    「连点两下批准」绝不能变成「搬两次文件」。
        Assert.Equal(PlatformAuthorizationOutcome.NotFound, second.Outcome);

        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(1, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
    }

    [Fact]
    public async Task Approve_WhenSourceDisappearedWhileWaiting_DoesNotCreateAnything()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-gone", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        // ⭐ 等待期间源文件没了（用户自己删的 / 盘掉了）。
        File.Delete(source);

        await loop.ApproveAsync("task-gone");

        // ⭐ 绝不能凭空造出一个文件，也不能假装成功。
        Assert.False(File.Exists(target));
        Assert.Equal(1, fixture.Channel.Get("task-gone")!.Result!.FailureCount);
    }

    [Fact]
    public async Task Approve_WhenTargetBecameOccupiedWhileWaiting_NeverOverwrites()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-busy", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        // ⭐ 等待期间目标位置被别的文件占了。
        File.WriteAllText(target, "occupied-by-someone-else");

        await loop.ApproveAsync("task-busy");

        // ⭐⭐ Cleaner 从 V1.0.0 起就绝不覆盖。那个文件必须原封不动。
        Assert.Equal("occupied-by-someone-else", File.ReadAllText(target));
        Assert.True(File.Exists(source), "移动被拒绝时源文件必须还在。");
        Assert.Equal(1, fixture.Channel.Get("task-busy")!.Result!.FailureCount);
    }

    // ============================================================
    // ③ 拒绝 —— 必须如实回写 Platform
    // ============================================================

    [Fact]
    public async Task Reject_WritesCancelledBackToPlatform_AndNeverTouchesTheFile()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-no", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target, [PlatformTaskHandlers.ConfirmedParameter] = true });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        var decision = await loop.RejectAsync("task-no");

        Assert.Equal(PlatformAuthorizationOutcome.Rejected, decision.Outcome);

        // ⭐ 必须回写 Platform —— 否则任务会在那边永远卡着（R2 换个样子回来）。
        Assert.Equal(TaskStatus.Cancelled, fixture.Channel.Get("task-no")!.Status);

        // ⭐ 文件一动没动，也没有登记过任何操作。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Empty(loop.AwaitingTasks);
    }

    [Fact]
    public async Task Reject_WhenPlatformWriteFails_KeepsTheEntrySoTheUserCanRetry()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-flaky", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        fixture.Channel.FailStatusUpdates = true;

        var decision = await loop.RejectAsync("task-flaky");

        Assert.Equal(PlatformAuthorizationOutcome.Failed, decision.Outcome);

        // ⭐ 写不回去就【不能】把它从清单里删掉 —— 删掉 = 任务永远卡在 Platform 上。
        Assert.Single(loop.AwaitingTasks);

        // ⭐ 而且绝不能「本地删掉就当拒绝了」—— 文件一动没动。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    // ============================================================
    // ④ 对账：取消 / 已别处决定 / Platform 上消失
    // ============================================================

    [Fact]
    public async Task Cancel_WhileAwaiting_RemovesTheEntry_AndNeverExecutes()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        fixture.Channel.AddPendingTask(
            "task-cxl", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });

        await using var loop = BuildLoop(fixture);
        loop.Start();
        await WaitUntil(() => loop.AwaitingTasks.Count == 1);

        // Platform 侧发来取消通知（事件通道）。
        loop.RequestCancel("task-cxl");

        await WaitUntil(() => loop.AwaitingTasks.Count == 0);

        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Reconcile_DropsEntry_WhenTaskNoLongerExistsOnPlatform()
    {
        using var fixture = new PlatformMoveFixture();

        SeedAwaiting(fixture, "task-vanished");

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => loop.AwaitingTasks.Count == 0);

        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
    }

    [Fact]
    public async Task Reconcile_DropsEntry_WhenTaskWasDecidedElsewhere()
    {
        using var fixture = new PlatformMoveFixture();

        SeedAwaiting(fixture, "task-decided");
        fixture.Channel.AddPendingTask("task-decided", TaskType.MoveAsset, AppId);
        fixture.Channel.SetStatus("task-decided", TaskStatus.Cancelled);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => loop.AwaitingTasks.Count == 0);

        // ⭐ 别人已经决定了，Cleaner **绝不自作主张**执行它。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
    }

    [Fact]
    public async Task Reconcile_WhenTaskIsRunning_MarksRecoverable_AndDoesNotRerunIt()
    {
        using var fixture = new PlatformMoveFixture();

        SeedAwaiting(fixture, "task-halfway");
        fixture.Channel.AddPendingTask("task-halfway", TaskType.MoveAsset, AppId);
        fixture.Channel.SetStatus("task-halfway", TaskStatus.Running);

        await using var loop = BuildLoop(fixture);
        loop.Start();

        await WaitUntil(() => fixture.Channel.Get("task-halfway")?.Status == TaskStatus.Recoverable);

        Assert.Empty(loop.AwaitingTasks);

        // ⭐⭐ 「批准执行到一半进程被杀」绝不能自动重跑 ——
        //     崩溃前可能已经搬了几个文件，重跑会把它们再动一次。
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.CompleteTaskAsync)));
        Assert.Equal(0, fixture.Channel.CountOf(nameof(IPlatformTaskChannel.ReportOperationStartedAsync)));
    }

    [Fact]
    public async Task Approve_WhenTaskIsNoLongerWaiting_DoesNotExecute()
    {
        using var fixture = new PlatformMoveFixture();

        var (_, assetId, source) = await fixture.CreateScannedFileAsync(@"in\song.wav");
        var target = Path.Combine(fixture.Directory.CreateSubdirectory("out"), "song.wav");

        SeedAwaiting(fixture, "task-stale");
        fixture.Channel.AddPendingTask("task-stale", TaskType.MoveAsset, AppId, [AssetId.Parse(assetId)],
            new JsonObject { ["targetPath"] = target });
        fixture.Channel.SetStatus("task-stale", TaskStatus.Completed);

        await using var loop = BuildLoop(fixture);

        var decision = await loop.ApproveAsync("task-stale");

        Assert.Equal(PlatformAuthorizationOutcome.AlreadyDecided, decision.Outcome);

        // ⭐ 已经完成的（或已被拒绝的）任务，批准它【不会】再动一次文件。
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Approve_WhenNotInAwaitingList_ReturnsNotFound()
    {
        using var fixture = new PlatformMoveFixture();

        await using var loop = BuildLoop(fixture);

        var decision = await loop.ApproveAsync("task-never-seen");

        Assert.Equal(PlatformAuthorizationOutcome.NotFound, decision.Outcome);
    }

    // ============================================================
    // 清单存储本身的健壮性
    // ============================================================

    [Fact]
    public void AwaitingStore_CorruptFile_IsTreatedAsEmpty_AndDoesNotThrow()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-awaiting.json");
        File.WriteAllText(path, "{ not json at all");

        var store = new PlatformAwaitingStore(path);

        Assert.Empty(store.Entries);
    }

    [Fact]
    public void AwaitingStore_UnknownFormatVersion_IsTreatedAsEmpty()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-awaiting.json");
        File.WriteAllText(path, """{ "formatVersion": 99, "entries": [ { "taskId": "x" } ] }""");

        var store = new PlatformAwaitingStore(path);

        // ⚠️ 字段含义可能已经变了 —— 宁可这次看不到，也不要拿旧数据去展示「批准」按钮。
        Assert.Empty(store.Entries);
    }

    [Fact]
    public void AwaitingStore_AddIsIdempotentByTaskId()
    {
        using var directory = new TempDirectory();
        var store = new PlatformAwaitingStore(Path.Combine(directory.Root, "platform-awaiting.json"));

        var entry = new PlatformAwaitingTask(
            "task-1", TaskType.MoveAsset, "src", "reason", DateTimeOffset.UtcNow, []);

        Assert.True(store.Add(entry));
        Assert.True(store.Add(entry with { WaitingReason = "reason-2" }));

        var stored = Assert.Single(store.Entries);
        Assert.Equal("reason-2", stored.WaitingReason);
    }

    // ============================================================
    // 工具
    // ============================================================

    /// <summary>默认授权：破坏性任务一律拒绝 —— 与生产默认完全一致。</summary>
    private static PlatformTaskLoop BuildLoop(PlatformMoveFixture fixture) =>
        new(
            fixture.Channel,
            new PlatformTaskJournal(fixture.JournalPath),
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new FileMoveTaskHandler(fixture.Db, fixture.Workflow, renames: false)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

    /// <summary>只带哈希处理器的循环（非破坏性任务的对照）。</summary>
    private static PlatformTaskLoop BuildHashLoop(PlatformTaskFixture fixture) =>
        new(
            fixture.Channel,
            new PlatformTaskJournal(fixture.JournalPath),
            new PlatformAwaitingStore(fixture.AwaitingPath),
            PlatformTaskAuthorization.Default,
            fixture.AssetMap,
            [new HashAssetTaskHandler(fixture.Db)],
            AppId,
            pollInterval: TimeSpan.FromMilliseconds(20));

    /// <summary>预先往清单里放一条，模拟「上次运行留下的待授权任务」。</summary>
    private static void SeedAwaiting(PlatformMoveFixture fixture, string taskId)
    {
        var store = new PlatformAwaitingStore(fixture.AwaitingPath);

        Assert.True(store.Add(new PlatformAwaitingTask(
            taskId,
            TaskType.MoveAsset,
            "wen.audio.library",
            "等待授权",
            DateTimeOffset.UtcNow.AddMinutes(-5),
            [])));
    }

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
