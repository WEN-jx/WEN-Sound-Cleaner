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
///   1. 同一进程内：<see cref="_inFlight"/> 保证一个 taskId 同时只被处理一次；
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
    private readonly PlatformAwaitingStore _awaiting;
    private readonly PlatformTaskAuthorization _authorization;
    private readonly FileAssetMapStore _assetMap;
    private readonly IReadOnlyDictionary<TaskType, IPlatformTaskHandler> _handlers;
    private readonly IPlatformLogger _log;
    private readonly string _applicationId;
    private readonly TimeSpan _pollInterval;

    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wakeSignal = new(0);

    /// <summary>
    /// 正在处理的任务：taskId → 「这一轮处理彻底结束」的信号。
    ///
    /// ⭐ 它同时承担两件事：
    ///   1. **互斥** —— 同一个 taskId 同时只被处理一次
    ///      （轮询与事件通道同时送来同一条任务、用户在界面上连点两下「批准」）；
    ///   2. **交接** —— 用户点「批准」时，轮询循环可能正好还在收尾同一条任务：
    ///      它已经把任务推进到 <c>WaitingForUser</c>、也已经写进了待授权清单，
    ///      但还没走到 <c>finally</c>。这时 <see cref="ApproveAsync"/> 必须**等这个信号**。
    ///
    /// ⚠️ 少了第 2 条就有一个**静默的数据丢失**：界面说「已批准」，文件一动没动，
    ///    而清单条目已经被移走 ⇒ 这条任务在 Platform 上永远停在 WaitingForUser，
    ///    本地也再没有任何人知道它存在。这正是 R2 换了个样子回来。
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _inFlight =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 「等当前这一轮处理结束」的上限。正常情况（交接场景）是亚毫秒级；
    /// 设一个上限只是为了不让界面在异常情况下无限等待。
    /// </summary>
    private static readonly TimeSpan HandoverWait = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _taskCancellations =
        new(StringComparer.Ordinal);

    private Task? _loopTask;
    private int _started;

    public PlatformTaskLoop(
        IPlatformTaskChannel channel,
        PlatformTaskJournal journal,
        PlatformAwaitingStore awaiting,
        PlatformTaskAuthorization authorization,
        FileAssetMapStore assetMap,
        IEnumerable<IPlatformTaskHandler> handlers,
        string applicationId,
        IPlatformLogger? logger = null,
        TimeSpan? pollInterval = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _awaiting = awaiting ?? throw new ArgumentNullException(nameof(awaiting));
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

    // ================================================================
    // 等待用户授权（Stage 6-B）
    // ================================================================

    /// <summary>
    /// 当前等待用户授权的任务（落盘的清单，未连接时也有内容）。
    /// </summary>
    public IReadOnlyList<PlatformAwaitingTask> AwaitingTasks => _awaiting.Entries;

    /// <summary>待授权清单发生变化（新增 / 移除）。可能在后台线程上触发。</summary>
    public event EventHandler? AwaitingTasksChanged;

    private void RaiseAwaitingChanged()
    {
        try
        {
            AwaitingTasksChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.Warn("待授权清单变化通知的订阅者抛出了异常（已忽略）。", ex);
        }
    }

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

        // ⭐ R4：如果这条任务正等着用户授权，取消通知必须把它从清单里去掉 ——
        //    否则它会永远留在界面上，而用户点「批准」时又因为 Platform 侧已经是
        //    Cancelled 而失败。那正是 R2 换了个样子回来。
        if (_awaiting.Remove(taskId))
        {
            _log.Info($"待授权任务已被取消，从清单移除：taskId={taskId}。");
            RaiseAwaitingChanged();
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

        // Stage 6-B：把「本地记着在等用户授权」的清单和 Platform 对一遍。
        // ⚠️ 这一步【只对账，不执行】—— 上次没被批准的，这次照样不会被执行。
        try
        {
            await ReconcileAwaitingAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("待授权任务对账失败，继续进入正常轮询。", ex);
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
    /// 处理一个【轮询发现】的任务（还没接单）。
    ///
    /// ⚠️ 本方法【不抛】：所有失败都变成日志 + 一次状态收尾。
    /// </summary>
    private Task<PlatformTaskExecution?> ProcessTaskAsync(TaskRecord task, CancellationToken ct) =>
        RunTaskAsync(task, alreadyAccepted: false, ct);

    /// <summary>
    /// 处理一个任务：接单 → 授权检查 → 执行 → 逐项报告 → 完成。
    ///
    /// ⚠️ 本方法【不抛】：所有失败都变成日志 + 一次状态收尾。
    ///    一个任务的失败绝不能让整个循环退出。
    /// </summary>
    /// <param name="task">Platform 上的任务。</param>
    /// <param name="alreadyAccepted">
    /// true = 这条任务已经接过了（**用户批准的 WaitingForUser 任务**走这条路）：
    ///   不再调用 <c>AcceptTaskAsync</c>（它已经不是可接手状态），
    ///   也不再过授权闸门（用户刚刚点的「批准」**就是**这一次的授权）。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>真正执行了才返回执行结果；被跳过 / 只进了待授权清单时返回 null。</returns>
    private async Task<PlatformTaskExecution?> RunTaskAsync(
        TaskRecord task, bool alreadyAccepted, CancellationToken ct)
    {
        // ⚠️ 同一个 taskId 同时只处理一次。这一条同时挡住两种重复：
        //    · 轮询与事件通道同时送来同一条任务；
        //    · 用户在界面上连点两下「批准」。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_inFlight.TryAdd(task.TaskId, completion))
        {
            return null;
        }

        using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _taskCancellations[task.TaskId] = taskCts;

        // ============================================================
        // ⭐⭐ R6：账本必须在【接单之前】写。
        // ============================================================
        // 原先是在「接单成功之后、推进 Running 之前」才写。中间那半秒里进程被杀，
        // 就会出现一个**谁也不知道的死局**：
        //   · Platform 上任务已经是 Accepted；
        //   · ListPendingTasks 只返回 Created / Pending ⇒ 重启后再也看不到它；
        //   · 本地账本里又没有它 ⇒ 断线恢复也覆盖不到。
        // 任务于是永远卡在 Accepted 上，没有任何人能再处理它。
        //
        // 提前到接单之前写就没有这个缝：无论死在哪一步，账本里都有它，
        // 重启时的恢复扫描至少能把它标成 Recoverable（**不重跑**）。
        var journalled = _journal.Begin(task.TaskId, task.Type);
        if (!journalled)
        {
            _log.Warn($"未能把任务写入本地账本（taskId={task.TaskId}）—— 断线恢复将无法覆盖它。");
        }

        try
        {
            if (_cancelRequested.TryRemove(task.TaskId, out _))
            {
                _log.Info($"任务在执行前已被取消：taskId={task.TaskId}。");
                return null;
            }

            // ---------- 1. 接单（幂等，见 TryAcceptAsync） ----------
            if (!alreadyAccepted && !await TryAcceptAsync(task, taskCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            // ---------- 2. 有没有对应处理器 ----------
            if (!_handlers.TryGetValue(task.Type, out var handler))
            {
                await FailSafelyAsync(task.TaskId, "TASK_TYPE_UNSUPPORTED",
                    $"WEN Sound Cleaner 不支持执行 {task.Type} 类型的任务。",
                    taskCts.Token).ConfigureAwait(false);
                return null;
            }

            // ---------- 3. ⭐ 授权闸门（在动任何东西之前） ----------
            if (!alreadyAccepted && !_authorization.IsAllowed(task.Type, handler.IsDestructive))
            {
                var reason = PlatformTaskAuthorization.DescribeWaitingReason(task.Type);

                await _channel.UpdateTaskStatusAsync(
                    task.TaskId, TaskStatus.WaitingForUser, reason, taskCts.Token).ConfigureAwait(false);

                // ⭐ Stage 6-B：把它落进本地清单。
                //    不做这一步的话，Platform 侧会永远停在 WaitingForUser 而没有任何人能再找到它（R2）。
                RememberAwaiting(task, handler, reason);

                _log.Info($"任务需要用户授权，已置于 WaitingForUser：taskId={task.TaskId}（{task.Type}）。");
                return null;
            }

            // ---------- 4~8. 真正执行 ----------
            return await ExecuteAcceptedTaskAsync(task, handler, taskCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 任务被取消：Platform 侧已经是 Cancelled，**不能**再 CompleteTask（非法转换）。
            _log.Info($"任务已被取消，未上报完成结果：taskId={task.TaskId}。");
            return null;
        }
        catch (Exception ex)
        {
            _log.Warn($"任务处理失败：taskId={task.TaskId}。", ex);

            // ⚠️ 走 FailSafelyAsync 而不是直接 FailTask：它保证只用【合法】转换。
            await FailSafelyAsync(task.TaskId, "TASK_PROCESSING_FAILED", ex.Message, CancellationToken.None)
                .ConfigureAwait(false);

            return null;
        }
        finally
        {
            if (journalled)
            {
                _journal.Finish(task.TaskId);
            }

            _taskCancellations.TryRemove(task.TaskId, out _);
            _cancelRequested.TryRemove(task.TaskId, out _);

            // 放开互斥，并唤醒可能在等这次交接的「批准 / 拒绝」。
            // ⚠️ TrySetResult 必须在【移出字典之后】—— 否则等待方醒来时
            //    还能看到自己那条已经作废的信号。
            if (_inFlight.TryRemove(task.TaskId, out var mine))
            {
                mine.TrySetResult();
            }
        }
    }

    /// <summary>
    /// 接单，并且对「响应丢失」这一类故障保持幂等（R6）。
    ///
    /// ============================================================
    /// 【为什么不能把接单失败一律当成失败】
    /// ============================================================
    /// 接单是一次网络往返，失败有三种完全不同的形态：
    ///   1. **请求没到** —— 任务还是 Created / Pending，下次轮询还能看到它，重试即可；
    ///   2. **Platform 接了，但响应丢了** —— 任务已经是 Accepted，
    ///      <c>ListPendingTasks</c> **再也看不到它**。这时若当成失败，
    ///      它就永远卡在 Accepted 上，谁也不知道；
    ///   3. 任务已经被别人/被取消 —— 已经是终态，什么都不该做。
    ///
    /// 区分它们的唯一办法是**重新读一次任务**。本方法就是做这件事。
    /// </summary>
    /// <returns>true = 可以继续按「已经接单」往下走；false = 这次跳过（留给下一次轮询 / 别的机制）。</returns>
    private async Task<bool> TryAcceptAsync(TaskRecord task, CancellationToken ct)
    {
        try
        {
            await _channel.AcceptTaskAsync(task.TaskId, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var current = await TryGetTaskAsync(task.TaskId, ct).ConfigureAwait(false);

            if (current is null)
            {
                // 读都读不回来 ⇒ 现在判断不了任何事，留给下一次轮询重试。
                // 任务还是可接手状态（否则它也不会出现在这次轮询里）。
                _log.Warn($"接单失败且读不回任务，留待下次轮询重试：taskId={task.TaskId}。", ex);
                return false;
            }

            if (current.Status == TaskStatus.Accepted)
            {
                _log.Info(
                    $"接单响应丢失，但 Platform 上这条任务已经是 Accepted，按已接单继续："
                    + $"taskId={task.TaskId}。");
                return true;
            }

            if (TaskStateMachine.IsTerminal(current.Status))
            {
                _log.Info($"接单失败，但任务已经是终态「{current.Status}」，跳过：taskId={task.TaskId}。");
                return false;
            }

            if (current.Status == TaskStatus.Running)
            {
                // ⚠️ 绝不在 Running 上重跑：上一次执行可能已经动过一部分文件。
                //    真正该做这件事的是断线恢复（它会把它标成 Recoverable，不重跑）。
                _log.Warn(
                    $"接单失败，但任务在 Platform 上已经是 Running —— 不重跑，交给断线恢复："
                    + $"taskId={task.TaskId}。");
                return false;
            }

            _log.Warn($"接单失败，任务仍是「{current.Status}」，留待下次轮询重试：taskId={task.TaskId}。", ex);
            return false;
        }
    }

    /// <summary>
    /// 等「这条任务当前这一轮处理」彻底结束（最多 <see cref="HandoverWait"/>）。
    ///
    /// ============================================================
    /// 【为什么批准 / 拒绝之前必须等】
    /// ============================================================
    /// 轮询循环把一条破坏性任务推进到 <c>WaitingForUser</c> 的顺序是：
    ///     ① 回写 Platform 状态；② 写本地待授权清单；③ 记日志；④ finally 放开互斥。
    /// 用户完全可能在 ② 之后、④ 之前点下「批准」（界面一看到清单有条目就能点）。
    /// 若此时不等，<c>RunTaskAsync</c> 会因为互斥被占而**直接返回 null** ——
    /// 结果是「批准成功」这句话说了，文件却一动没动，而且清单条目已经被移走。
    ///
    /// ⚠️ 用信号量 / <see cref="TaskCompletionSource"/> 而不是 <c>Thread.Sleep</c>：
    ///    这里等的是一个**状态**（那一轮处理结束），不是一个固定时长。
    /// </summary>
    private async Task WaitForHandoverAsync(string taskId, CancellationToken ct)
    {
        if (!_inFlight.TryGetValue(taskId, out var inFlight))
        {
            return;
        }

        try
        {
            await inFlight.Task.WaitAsync(HandoverWait, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 超时 / 已取消：交给调用方「重新从 Platform 读一次状态」去判断，绝不在这里猜。
        }
    }

    /// <summary>读任务；失败返回 null（绝不抛）。</summary>
    private async Task<TaskRecord?> TryGetTaskAsync(string taskId, CancellationToken ct)
    {
        try
        {
            return await _channel.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn($"读取任务失败：taskId={taskId}。", ex);
            return null;
        }
    }

    /// <summary>
    /// 执行一个【已经接单】的任务：推进 Running → 登记操作 → 执行 → 收尾 → 完成。
    ///
    /// ⚠️ 调用方必须已经持有 <see cref="_inFlight"/> 里的那个 taskId，
    ///    并且已经把它写进了账本（<see cref="RunTaskAsync"/> 负责，且必须在接单之前）。
    ///
    /// ⭐ 轮询路径与「用户批准」路径**共用这一段** ——
    ///    这是「只有一条执行路径」这条要求的落点：
    ///    批准不可能绕开落账、操作登记、幂等键这些保护。
    ///
    /// ⭐⭐ R5：本方法【只】从 Running 出发去 Completed。
    ///    绝不出现 WaitingForUser → Completed 这种跳跃 —— 它在 Platform 上
    ///    是非法转换（TasksModel.cs:107 里 WaitingForUser 只允许去 Running /
    ///    Cancelled / Failed），会被 TaskStateIllegal 直接拒绝。
    /// </summary>
    private async Task<PlatformTaskExecution> ExecuteAcceptedTaskAsync(
        TaskRecord task, IPlatformTaskHandler handler, CancellationToken ct)
    {
        var batchId = $"plat-{task.TaskId}";

        // ---------- 推进 Running ----------
        // ⭐ WaitingForUser → Running 是【合法】转换（TasksModel.cs:107），
        //    所以「用户批准」这条路径不需要任何 Platform 协议扩展。
        //    Accepted → Running 同样合法。
        //
        // ⚠️ 这一步失败就【绝不能】再往下走：后面 CompleteTask 要求从 Running 出发，
        //    而任务此刻可能还停在 WaitingForUser —— 那会得到一次非法转换。
        await _channel.UpdateTaskStatusAsync(
            task.TaskId, TaskStatus.Running, waitingReason: null, ct).ConfigureAwait(false);

        // ---------- 登记操作 ----------
        var operationType = MapOperationType(task.Type);
        var operationId = await _channel.ReportOperationStartedAsync(
            operationType, task.InputAssets, task.TaskId, batchId, ct).ConfigureAwait(false);

        // ---------- 执行 ----------
        var targets = ResolveTargets(task.InputAssets);
        var context = new PlatformTaskContext(task, targets, batchId, _log);

        PlatformTaskExecution execution;
        try
        {
            execution = await handler.ExecuteAsync(context, ct).ConfigureAwait(false);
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

        // ---------- 结束操作 ----------
        var operationStatus = execution.FailureCount == 0
            ? OperationStatus.Completed
            : OperationStatus.Failed;

        try
        {
            await _channel.CompleteOperationAsync(
                operationId,
                operationStatus,
                BuildOperationDetails(execution),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 操作收尾失败不该把已经做完的事说成没做 —— 记日志，继续报任务结果。
            _log.Warn($"结束操作失败：taskId={task.TaskId}，operationId={operationId}。", ex);
        }

        // ---------- 完成任务（幂等键） ----------
        var result = BuildTaskResult(execution, operationId);
        await _channel.CompleteTaskAsync(
            task.TaskId, result, IdempotencyKey(task.TaskId), ct).ConfigureAwait(false);

        _log.Info(
            $"任务完成：taskId={task.TaskId}，成功 {execution.SuccessCount} / "
            + $"失败 {execution.FailureCount} / 跳过 {execution.SkippedCount}。");

        return execution;
    }

    /// <summary>
    /// 尽力把一个任务推进到 <c>Failed</c>，而且**只用合法转换**（R5）。
    ///
    /// ============================================================
    /// 【为什么不能直接 FailTask】
    /// ============================================================
    /// <c>Accepted → Failed</c> 在 Platform 的状态机里是**非法**的
    /// （TasksModel.cs:105：Accepted 只允许去 Running / WaitingForUser / Cancelled）。
    /// 直接 <c>FailTask</c> 会被 <c>TaskStateIllegal</c> 拒绝，然后：
    ///   · 任务留在 Accepted；
    ///   · <c>ListPendingTasks</c> 只看 Created / Pending ⇒ 它从此消失；
    ///   · 本地账本那一轮也已经销账 ⇒ 断线恢复也找不到它。
    /// 结果是**永久卡死**，而且全程不报错。
    ///
    /// 所以这里统一先经一次 <c>Running</c>：
    ///   · Accepted → Running      合法；
    ///   · WaitingForUser → Running 合法；
    ///   · Running → Running        合法（幂等重放）；
    ///   · Interrupted / Recoverable → Running 合法。
    /// 然后再 Fail。已经处于终态的任务则**什么都不做** —— 绝不把
    /// 一个已经 Completed 的任务改写成 Failed。
    /// </summary>
    private async Task FailSafelyAsync(string taskId, string code, string message, CancellationToken ct)
    {
        try
        {
            var current = await TryGetTaskAsync(taskId, ct).ConfigureAwait(false);

            if (current is not null && TaskStateMachine.IsTerminal(current.Status))
            {
                _log.Info($"任务已经是终态「{current.Status}」，不再上报失败：taskId={taskId}。");
                return;
            }

            if (current is null || current.Status != TaskStatus.Running)
            {
                await _channel.UpdateTaskStatusAsync(
                    taskId, TaskStatus.Running, waitingReason: null, ct).ConfigureAwait(false);
            }

            await FailAsync(taskId, code, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 上报失败本身再失败也不能把循环拖垮 —— 如实记日志。
            _log.Warn($"上报任务失败时出错（已忽略）：taskId={taskId}。", ex);
        }
    }

    // ================================================================
    // 用户授权闭环（Stage 6-B）
    // ================================================================

    /// <summary>把一条「在等用户授权」的任务记进本地清单（失败只记日志，不让任务失败）。</summary>
    private void RememberAwaiting(TaskRecord task, IPlatformTaskHandler handler, string reason)
    {
        try
        {
            var targets = ResolveTargets(task.InputAssets);
            var context = new PlatformTaskContext(task, targets, $"preview-{task.TaskId}", _log);
            var previews = handler.PreviewTargets(context);

            var assets = new List<PlatformAwaitingAsset>(previews.Count);

            foreach (var preview in previews)
            {
                long? localFileId = null;

                foreach (var target in targets)
                {
                    if (string.Equals(target.AssetId.Value, preview.AssetId, StringComparison.Ordinal))
                    {
                        localFileId = target.LocalFileId;
                        break;
                    }
                }

                assets.Add(new PlatformAwaitingAsset(
                    preview.AssetId, localFileId, preview.SourcePath, preview.TargetPath, preview.Note));
            }

            var entry = new PlatformAwaitingTask(
                task.TaskId,
                task.Type,
                task.SourceApplicationId,
                reason,
                DateTimeOffset.UtcNow,
                assets);

            if (!_awaiting.Add(entry))
            {
                _log.Warn($"未能把待授权任务写入本地清单（taskId={task.TaskId}）—— 重启后它将不可见。");
            }

            RaiseAwaitingChanged();
        }
        catch (Exception ex)
        {
            // 清单写不进去不该让任务失败 —— 任务在 Platform 上仍然是 WaitingForUser，只是本地看不见。
            _log.Warn($"记录待授权任务失败：taskId={task.TaskId}。", ex);
        }
    }

    /// <summary>
    /// 用户批准执行。
    ///
    /// ⚠️ 这是**唯一**一条「外部任务动了用户文件」的合法入口。
    ///    它执行的每一步都与轮询路径完全相同（<see cref="ExecuteAcceptedTaskAsync"/>）。
    /// </summary>
    public async Task<PlatformAuthorizationDecision> ApproveAsync(
        string taskId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "任务 ID 为空。");
        }

        // ⭐ 先等轮询循环把这条任务彻底放下 —— 否则可能拿到「清单还没写进去」
        //    或者「互斥还被占着」的中间态，从而把一次真实点击变成一句空话。
        await WaitForHandoverAsync(taskId, ct).ConfigureAwait(false);

        if (_awaiting.TryGet(taskId) is null)
        {
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "这条任务已经不在待授权清单里了。");
        }

        TaskRecord? task;

        try
        {
            // ⭐ 一定要【重新从 Platform 读一次】：本地这份清单只是给人看的，
            //    真正要执行的是 Platform 上那条任务的当前状态。
            task = await _channel.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"批准任务前读取任务失败：taskId={taskId}。", ex);
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Failed, "无法从 Platform 读取这条任务，请稍后重试。");
        }

        if (task is null)
        {
            _awaiting.Remove(taskId);
            RaiseAwaitingChanged();
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "Platform 上已经找不到这条任务，已从清单移除。");
        }

        if (task.Status != TaskStatus.WaitingForUser)
        {
            // 已经不是「等用户」了 —— 对账并移出清单，但**绝不**擅自执行。
            _awaiting.Remove(taskId);
            RaiseAwaitingChanged();
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.AlreadyDecided,
                $"这条任务在 Platform 上已经是「{task.Status}」，不需要（也不会）再执行。");
        }

        // ⭐ 先移出清单，再执行：连点两下「批准」时第二下会拿到 NotFound，
        //    不可能执行两次（再加一层 _inFlight 兜底）。
        _awaiting.Remove(taskId);
        RaiseAwaitingChanged();

        _log.Info($"用户已批准执行 Platform 任务：taskId={taskId}（{task.Type}）。");

        var execution = await RunTaskAsync(WithUserConfirmation(task), alreadyAccepted: true, ct)
            .ConfigureAwait(false);

        return execution is null
            ? new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Executed,
                "已批准；这条任务没有被执行（可能已被取消，或执行前就出错了）。")
            : new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Executed,
                $"已执行：成功 {execution.SuccessCount} 项，失败 {execution.FailureCount} 项，"
                + $"跳过 {execution.SkippedCount} 项。");
    }

    /// <summary>
    /// 用户拒绝执行。会**如实回写** Platform 为 <c>Cancelled</c>。
    ///
    /// ⚠️ 回写失败时**保留清单条目**，用户可以稍后再点一次 ——
    ///    绝不「本地删掉就当没发生」（那样任务会在 Platform 上永远卡着）。
    /// </summary>
    public async Task<PlatformAuthorizationDecision> RejectAsync(
        string taskId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "任务 ID 为空。");
        }

        // ⭐ 先等轮询循环把这条任务彻底放下 —— 否则可能拿到「清单还没写进去」
        //    或者「互斥还被占着」的中间态，从而把一次真实点击变成一句空话。
        await WaitForHandoverAsync(taskId, ct).ConfigureAwait(false);

        if (_awaiting.TryGet(taskId) is null)
        {
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "这条任务已经不在待授权清单里了。");
        }

        TaskRecord? task;

        try
        {
            task = await _channel.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"拒绝任务前读取任务失败：taskId={taskId}。", ex);
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Failed, "无法从 Platform 读取这条任务，请稍后重试。");
        }

        if (task is null)
        {
            _awaiting.Remove(taskId);
            RaiseAwaitingChanged();
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.NotFound, "Platform 上已经找不到这条任务，已从清单移除。");
        }

        if (task.Status != TaskStatus.WaitingForUser)
        {
            _awaiting.Remove(taskId);
            RaiseAwaitingChanged();
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.AlreadyDecided,
                $"这条任务在 Platform 上已经是「{task.Status}」，不需要再拒绝。");
        }

        try
        {
            // WaitingForUser → Cancelled 是合法转换（TasksModel.cs:107）。
            await _channel.UpdateTaskStatusAsync(
                taskId, TaskStatus.Cancelled, "用户拒绝执行该任务。", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"拒绝任务时回写 Platform 失败：taskId={taskId}。", ex);
            return new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Failed,
                "回写 Platform 失败，这条任务仍在待授权清单里，可以稍后再试。");
        }

        _awaiting.Remove(taskId);
        RaiseAwaitingChanged();

        _log.Info($"用户已拒绝 Platform 任务：taskId={taskId}。");

        return new PlatformAuthorizationDecision(
            PlatformAuthorizationOutcome.Rejected,
            "已拒绝，并已把这条任务在 Platform 上标记为「已取消」。");
    }

    /// <summary>
    /// 把本地待授权清单与 Platform 对一遍（进程启动、连上 Platform 之后跑一次）。
    ///
    /// ⚠️ **只对账，不执行**：上次没被批准的，这次照样不会被批准。
    ///    这正是「崩溃恢复不得自动重跑可能已执行过的文件操作」这条硬约束在授权链路上的落点。
    /// </summary>
    private async Task ReconcileAwaitingAsync(CancellationToken ct)
    {
        var entries = _awaiting.Entries;
        if (entries.Count == 0)
        {
            return;
        }

        _log.Info($"发现 {entries.Count} 个等待用户授权的任务，开始与 Platform 对账。");
        var changed = false;

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var current = await _channel.GetTaskAsync(entry.TaskId, ct).ConfigureAwait(false);

                if (current is null)
                {
                    _awaiting.Remove(entry.TaskId);
                    changed = true;
                    _log.Info($"待授权任务在 Platform 上已不存在，移出清单：taskId={entry.TaskId}。");
                    continue;
                }

                if (current.Status == TaskStatus.WaitingForUser)
                {
                    // 仍然在等 —— 保持一致，什么都不做。
                    continue;
                }

                if (current.Status == TaskStatus.Running)
                {
                    // 说明「批准」执行到一半进程没了。**绝不自动重跑** ——
                    // 与断线恢复同一条政策：标记为可恢复，由发起方或用户决定。
                    await _channel.UpdateTaskStatusAsync(
                        entry.TaskId, TaskStatus.Interrupted, "执行进程中断。", ct).ConfigureAwait(false);

                    await _channel.UpdateTaskStatusAsync(
                        entry.TaskId, TaskStatus.Recoverable, "等待发起方或用户决定是否重做。", ct)
                        .ConfigureAwait(false);

                    _awaiting.Remove(entry.TaskId);
                    changed = true;
                    _log.Info($"待授权任务上次执行到一半被中断，已标记为可恢复：taskId={entry.TaskId}。");
                    continue;
                }

                // 终态（Completed / Failed / Cancelled）或其它状态：它已经不需要用户授权了。
                _awaiting.Remove(entry.TaskId);
                changed = true;
                _log.Info($"待授权任务当前状态为 {current.Status}，移出清单：taskId={entry.TaskId}。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单条对账失败不能挡住其它任务 —— 保留清单条目，下次启动再试。
                _log.Warn($"待授权任务对账失败，保留清单条目待下次重试：taskId={entry.TaskId}。", ex);
            }
        }

        if (changed)
        {
            RaiseAwaitingChanged();
        }
    }

    /// <summary>
    /// 复制一份任务记录，并注入 <c>confirmed: true</c>。
    ///
    /// ============================================================
    /// 【为什么用户点「批准」要等于把 confirmed 打开】
    /// ============================================================
    /// 破坏性任务有两道闸门：
    ///   1. 应用级授权（默认拒绝）→ 任务进 WaitingForUser；
    ///   2. 任务参数里的 <c>confirmed: true</c>。
    ///
    /// 用户点下「批准」的那一刻，第 1 道闸门已经被**这一次点击**打开了；
    /// 如果不同时满足第 2 道，批准就永远只会得到一个
    /// <c>DESTRUCTIVE_OPERATION_NOT_CONFIRMED</c> —— 界面上的「批准」变成一句空话。
    ///
    /// ⚠️ 只改**本地这份副本**：参数从不回传给 Platform，
    ///    Platform 上的任务记录一个字节都不会被改动。
    /// </summary>
    private static TaskRecord WithUserConfirmation(TaskRecord task)
    {
        var parameters = task.Parameters is null
            ? new JsonObject()
            : (JsonObject)task.Parameters.DeepClone();

        parameters[PlatformTaskHandlers.ConfirmedParameter] = true;

        return task with { Parameters = parameters };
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
