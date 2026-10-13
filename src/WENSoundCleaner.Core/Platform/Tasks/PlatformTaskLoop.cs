using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Core.Platform.Tasks;

/// <summary>
/// 任务循环：**接单 → 授权检查 → 执行 → 逐项报告 → 完成任务**，
/// 外加断线恢复、取消、幂等。
///
/// ============================================================
/// 【为什么用「轮询 + 事件」双通道】
/// ============================================================
/// 施工单 task-protocol §3.2 明确推荐「先 ListPendingTasks 再订阅事件」：
///   · 事件通道可能因为订阅建立得晚而漏掉一条 TaskCreated；
///   · 轮询通道可能因为「任务刚建好、还没到下一次轮询」而慢一拍。
/// 两者一起用，任何一个单独失效都不会让任务永远卡住。
/// 事件到达时调 <see cref="SignalWork"/>，立刻把下一次轮询提前到现在。
///
/// ============================================================
/// 【⭐⭐ 授权闸门：绝不替用户动文件】
/// ============================================================
/// 一个来自 Platform 的任务**不能绕过** Cleaner 从 V1.0.0 起的铁律。
/// 所以流程里「授权检查」排在**执行之前、接单之后**：
///   · 没授权 ⇒ 推进到 <c>WaitingForUser</c>，如实写明原因，**不执行、也不失败**；
///   · 授权了 ⇒ 才走真正的执行路径。
/// 默认配置下破坏性任务（移动 / 重命名 / 删除 / 恢复）一律未授权。
///
/// ============================================================
/// 【幂等：同一条任务重放不会做第二次】
/// ============================================================
/// 三层：
///   1. 同一进程内：<see cref="_running"/> 保证一个 taskId 同时只被处理一次；
///   2. 跨进程重启：<see cref="_journal"/> 记下「正在做」，重启时走恢复而不是重做；
///   3. 对 Platform：<c>CompleteTask</c> 带一个**确定性**幂等键
///      （<c>wen.sound-cleaner:{taskId}</c>），重放返回首次结果、不重复产生事件。
///
/// ⚠️ 任务循环**不抛异常**：任何一步失败都变成日志 + 状态收尾。
///    一个任务的失败绝不能让整个循环退出。
/// </summary>
public sealed class PlatformTaskLoop : IAsyncDisposable
{
    /// <summary>默认轮询间隔。事件到达会把等待提前结束，所以它只是「兜底」。</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    private readonly IPlatformTaskChannel _channel;
    private readonly PlatformTaskJournal _journal;
    private readonly PlatformTaskAuthorization _authorization;
    private readonly FileAssetMapStore _assetMap;
    private readonly IReadOnlyDictionary<TaskType, IPlatformTaskHandler> _handlers;
    private readonly IPlatformLogger _log;
    private readonly string _applicationId;
    private readonly TimeSpan _pollInterval;

    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wakeSignal = new(0);
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _taskCancellations =
        new(StringComparer.Ordinal);

    private Task? _loopTask;
    private int _started;

    public PlatformTaskLoop(
        IPlatformTaskChannel channel,
        PlatformTaskJournal journal,
        PlatformTaskAuthorization authorization,
        FileAssetMapStore assetMap,
        IEnumerable<IPlatformTaskHandler> handlers,
        string applicationId,
        IPlatformLogger? logger = null,
        TimeSpan? pollInterval = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _assetMap = assetMap ?? throw new ArgumentNullException(nameof(assetMap));
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);

        _handlers = handlers.ToDictionary(handler => handler.Type);
        _applicationId = applicationId;
        _log = logger ?? NullPlatformLogger.Instance;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <summary>本循环认识哪几类任务（可观测性 / 交付清单用）。</summary>
    public IReadOnlyCollection<TaskType> SupportedTypes => [.. _handlers.Keys];

    /// <summary>
    /// 启动循环（幂等：重复调用只起一个后台任务）。
    /// 会先做一次断线恢复，再进入轮询。
    /// </summary>
    public void Start(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _loopTask = Task.Run(() => RunAsync(ct), CancellationToken.None);
    }

    /// <summary>把「现在就去看看有没有新任务」插队到等待前面。事件订阅收到 TaskCreated 时调用。</summary>
    public void SignalWork()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
        }
        catch (Exception)
        {
            // 信号量已释放/已销毁 —— 不影响正确性，下一次轮询照样会跑。
        }
    }

    /// <summary>请求取消某个正在执行的任务（事件订阅收到 TaskCancelled 时调用）。</summary>
    public void RequestCancel(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        if (_taskCancellations.TryGetValue(taskId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (Exception)
            {
                // 已经取消过 / 已经销毁 —— 都无所谓。
            }
        }
        else
        {
            // 还没开始执行：记一笔，等它真的被取出来时直接跳过。
            _cancelRequested.TryAdd(taskId, 0);
        }
    }

    private readonly ConcurrentDictionary<string, byte> _cancelRequested = new(StringComparer.Ordinal);

    // ================================================================
    // 主循环
    // ================================================================

    private async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;

        try
        {
            await RecoverInterruptedTasksAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("任务恢复（断线恢复）失败，继续进入正常轮询。", ex);
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 一次轮询失败（例如 Platform 临时不可用）不能杀掉整个循环。
                _log.Warn("任务轮询失败，稍后重试。", ex);
            }

            try
            {
                // 事件到达会提前唤醒；否则最多等一个轮询间隔。
                await _wakeSignal.WaitAsync(_pollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var pending = await _channel.ListPendingTasksAsync(ct).ConfigureAwait(false);

        foreach (var task in pending)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (!string.Equals(task.TargetApplicationId, _applicationId, StringComparison.OrdinalIgnoreCase))
            {
                // 理论上 Platform 已经按注册身份过滤过；这里再挡一道，绝不误接别人的任务。
                continue;
            }

            await ProcessTaskAsync(task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 处理一个任务。
    ///
    /// ⚠️ 本方法【不抛】：所有失败都变成日志 + 一次状态收尾。
    /// </summary>
    private async Task ProcessTaskAsync(TaskRecord task, CancellationToken ct)
    {
        if (!_running.TryAdd(task.TaskId, 0))
        {
            return;
        }

        using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _taskCancellations[task.TaskId] = taskCts;

        var batchId = $"plat-{task.TaskId}";
        var journalled = false;

        try
        {
            if (_cancelRequested.TryRemove(task.TaskId, out _))
            {
                _log.Info($"任务在执行前已被取消：taskId={task.TaskId}。");
                return;
            }

            // ---------- 1. 接单 ----------
            await _channel.AcceptTaskAsync(task.TaskId, taskCts.Token).ConfigureAwait(false);

            // ---------- 2. 有没有对应处理器 ----------
            if (!_handlers.TryGetValue(task.Type, out var handler))
            {
                await FailAsync(task.TaskId, "TASK_TYPE_UNSUPPORTED",
                    $"WEN Sound Cleaner 不支持执行 {task.Type} 类型的任务。",
                    taskCts.Token).ConfigureAwait(false);
                return;
            }

            // ---------- 3. ⭐ 授权闸门（在动任何东西之前） ----------
            if (!_authorization.IsAllowed(task.Type, handler.IsDestructive))
            {
                var reason = PlatformTaskAuthorization.DescribeWaitingReason(task.Type);
                await _channel.UpdateTaskStatusAsync(
                    task.TaskId, TaskStatus.WaitingForUser, reason, taskCts.Token).ConfigureAwait(false);

                _log.Info($"任务需要用户授权，已置于 WaitingForUser：taskId={task.TaskId}（{task.Type}）。");
                return;
            }

            // ---------- 4. 落账 + 推进 Running ----------
            journalled = _journal.Begin(task.TaskId, task.Type);
            if (!journalled)
            {
                _log.Warn($"未能把任务写入本地账本（taskId={task.TaskId}）—— 断线恢复将无法覆盖它。");
            }

            await _channel.UpdateTaskStatusAsync(
                task.TaskId, TaskStatus.Running, waitingReason: null, taskCts.Token).ConfigureAwait(false);

            // ---------- 5. 登记操作 ----------
            var operationType = MapOperationType(task.Type);
            var operationId = await _channel.ReportOperationStartedAsync(
                operationType, task.InputAssets, task.TaskId, batchId, taskCts.Token).ConfigureAwait(false);

            // ---------- 6. 执行 ----------
            var targets = ResolveTargets(task.InputAssets);
            var context = new PlatformTaskContext(task, targets, batchId, _log);

            PlatformTaskExecution execution;
            try
            {
                execution = await handler.ExecuteAsync(context, taskCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"任务执行抛出异常：taskId={task.TaskId}。", ex);
                execution = PlatformTaskExecution.Failed("TASK_EXECUTION_THREW", ex.Message);
            }

            // ---------- 7. 结束操作 ----------
            var operationStatus = execution.FailureCount == 0
                ? OperationStatus.Completed
                : OperationStatus.Failed;

            try
            {
                await _channel.CompleteOperationAsync(
                    operationId,
                    operationStatus,
                    BuildOperationDetails(execution),
                    taskCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 操作收尾失败不该把已经做完的事说成没做 —— 记日志，继续报任务结果。
                _log.Warn($"结束操作失败：taskId={task.TaskId}，operationId={operationId}。", ex);
            }

            // ---------- 8. 完成任务（幂等键） ----------
            var result = BuildTaskResult(execution, operationId);
            await _channel.CompleteTaskAsync(
                task.TaskId, result, IdempotencyKey(task.TaskId), taskCts.Token).ConfigureAwait(false);

            _log.Info(
                $"任务完成：taskId={task.TaskId}，成功 {execution.SuccessCount} / "
                + $"失败 {execution.FailureCount} / 跳过 {execution.SkippedCount}。");
        }
        catch (OperationCanceledException)
        {
            // 任务被取消：Platform 侧已经是 Cancelled，**不能**再 CompleteTask（非法转换）。
            _log.Info($"任务已被取消，未上报完成结果：taskId={task.TaskId}。");
        }
        catch (Exception ex)
        {
            _log.Warn($"任务处理失败：taskId={task.TaskId}。", ex);

            try
            {
                await FailAsync(task.TaskId, "TASK_PROCESSING_FAILED", ex.Message, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception inner)
            {
                _log.Warn($"上报任务失败时又出错：taskId={task.TaskId}。", inner);
            }
        }
        finally
        {
            if (journalled)
            {
                _journal.Finish(task.TaskId);
            }

            _taskCancellations.TryRemove(task.TaskId, out _);
            _cancelRequested.TryRemove(task.TaskId, out _);
            _running.TryRemove(task.TaskId, out _);
        }
    }

    // ================================================================
    // 断线恢复
    // ================================================================

    /// <summary>
    /// 处理「上次没走完」的任务。
    ///
    /// ============================================================
    /// 【为什么是「标记为可恢复」，而不是「接着做」】
    /// ============================================================
    /// 施工单 task-protocol §5 规定的路径是：
    ///     崩溃后任务停在 Running → 由发起方 CancelTask，**或** Cleaner 以 Recoverable 恢复。
    ///
    /// 这里选后者，但**只做状态迁移，不自动重跑**：
    /// 崩溃前它可能已经移动了 5 个文件里的 3 个，重跑会把那 3 个再动一次 ——
    /// 对一个「会动用户文件」的操作来说，这是不可接受的猜测。
    /// 把状态标成 Recoverable 之后，是否重做由发起方（或用户）决定。
    /// </summary>
    private async Task RecoverInterruptedTasksAsync(CancellationToken ct)
    {
        var entries = _journal.Entries;
        if (entries.Count == 0)
        {
            return;
        }

        _log.Info($"发现 {entries.Count} 个上次未走完的任务，开始恢复。");

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var current = await _channel.GetTaskAsync(entry.TaskId, ct).ConfigureAwait(false);

                if (current is null)
                {
                    // Platform 上已经没有这条任务 —— 账本过时了，清掉。
                    _journal.Finish(entry.TaskId);
                    continue;
                }

                if (TaskStateMachine.IsTerminal(current.Status))
                {
                    // 上次其实已经走完了（只是没来得及销账）。清掉，不动 Platform。
                    _journal.Finish(entry.TaskId);
                    continue;
                }

                if (current.Status is TaskStatus.Running or TaskStatus.Accepted)
                {
                    await _channel.UpdateTaskStatusAsync(
                        entry.TaskId, TaskStatus.Interrupted, "执行进程中断。", ct).ConfigureAwait(false);

                    await _channel.UpdateTaskStatusAsync(
                        entry.TaskId, TaskStatus.Recoverable, "等待发起方或用户决定是否重做。", ct)
                        .ConfigureAwait(false);

                    _log.Info($"任务已标记为可恢复：taskId={entry.TaskId}（{entry.Type}）。");
                }
                else
                {
                    _log.Info($"任务当前状态 {current.Status}，无需恢复：taskId={entry.TaskId}。");
                }

                _journal.Finish(entry.TaskId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单个任务恢复失败不能挡住其它任务 —— 保留账本条目，下次启动再试。
                _log.Warn($"恢复任务失败，保留账本条目待下次启动重试：taskId={entry.TaskId}。", ex);
            }
        }
    }

    // ================================================================
    // 小工具
    // ================================================================

    /// <summary>
    /// 把输入资产逐个映射到本地文件记录。
    /// 查不到的**如实记为 null**（处理器按「跳过」处理），绝不猜。
    /// </summary>
    private IReadOnlyList<PlatformTaskTarget> ResolveTargets(IReadOnlyList<AssetId> assetIds)
    {
        if (assetIds.Count == 0)
        {
            return [];
        }

        var targets = new List<PlatformTaskTarget>(assetIds.Count);
        foreach (var assetId in assetIds)
        {
            var fileId = _assetMap.TryGetFileIdByPlatformAssetId(assetId.Value);
            if (fileId is null)
            {
                _log.Info($"输入资产在本地映射里找不到对应文件，将按「跳过」处理：assetId={assetId.Value}。");
            }

            targets.Add(new PlatformTaskTarget(assetId, fileId));
        }

        return targets;
    }

    /// <summary>
    /// 幂等键：**确定性**地由 taskId 推出来。
    ///
    /// ⚠️ 绝不能带时间戳 / Guid / 随机数 —— 那样每次重放都是新键，
    ///    Platform 的去重就完全失效了（宪法 7.3）。
    /// </summary>
    private string IdempotencyKey(string taskId) => $"wen.sound-cleaner:{taskId}";

    private static OperationType MapOperationType(TaskType type) => type switch
    {
        TaskType.OrganizeLibrary => OperationType.Organize,
        TaskType.RenameAsset => OperationType.Rename,
        TaskType.MoveAsset => OperationType.Move,
        TaskType.HashAsset => OperationType.Hash,
        TaskType.RestoreAsset => OperationType.Restore,
        TaskType.MetadataUpdate => OperationType.MetadataUpdate,
        _ => OperationType.Custom,
    };

    private static TaskResult BuildTaskResult(PlatformTaskExecution execution, string operationId) => new()
    {
        SuccessCount = execution.SuccessCount,
        FailureCount = execution.FailureCount,
        SkippedCount = execution.SkippedCount,
        Changes = execution.Changes,
        OperationIds = string.IsNullOrEmpty(operationId) ? [] : [operationId],
        Errors = execution.Errors,
        Summary = execution.Summary is null ? null : new JsonObject { ["text"] = execution.Summary },
    };

    private static JsonObject? BuildOperationDetails(PlatformTaskExecution execution) =>
        execution.Summary is null
            ? null
            : new JsonObject
            {
                ["successCount"] = execution.SuccessCount,
                ["failureCount"] = execution.FailureCount,
                ["skippedCount"] = execution.SkippedCount,
                ["summary"] = execution.Summary,
            };

    private async Task FailAsync(string taskId, string code, string message, CancellationToken ct)
    {
        await _channel.FailTaskAsync(
            taskId,
            new TaskError { Code = code, Message = message },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 取消本身不该抛。
        }

        // 让等待中的轮询立刻醒来退出。
        try
        {
            _wakeSignal.Release();
        }
        catch (Exception)
        {
            // 已满 / 已销毁 —— 无所谓。
        }

        var loop = _loopTask;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 超时或已取消 —— 都不阻塞关闭。
            }
        }

        foreach (var cts in _taskCancellations.Values)
        {
            try
            {
                cts.Dispose();
            }
            catch (Exception)
            {
                // 忽略。
            }
        }

        _shutdown.Dispose();
        _wakeSignal.Dispose();
    }
}
