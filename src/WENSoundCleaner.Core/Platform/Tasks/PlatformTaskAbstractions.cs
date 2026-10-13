using System.Text.Json.Nodes;
using WEN.Audio.Contracts;
using WEN.Audio.SDK;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Core.Platform.Tasks;

/// <summary>
/// 任务侧与 Platform 通信的**窄接口**。
///
/// ============================================================
/// 【为什么不让任务循环直接用 PlatformClient】
/// ============================================================
/// <see cref="PlatformClient"/> 是一个 <c>sealed class</c>，没有接口、也不可替换。
/// 如果任务循环直接依赖它，那「测试任务循环」就只有一个办法：起一个真的 Host。
/// 而施工单第九节明确要求本阶段**不**做真实联合测试 ——
/// 于是任务循环就会变成一段永远无法验证的代码。
///
/// 把任务循环真正需要的 8 个方法抽成这个接口之后：
///   · 生产环境用 <see cref="PlatformTaskChannel"/>（薄薄一层转发）；
///   · 测试里用假的实现，可以在**完全不联网**的情况下验证
///     「接单 → 执行 → 逐项报告 → 完成」的整条链路，以及幂等与取消。
///
/// ⚠️ 这个接口【只包含任务相关方法】。事件订阅、资产创建各有各的入口 ——
///    接口越窄，越难被误用。
/// </summary>
public interface IPlatformTaskChannel
{
    /// <summary>列出「派给本应用、且当前可接手」的任务。</summary>
    Task<IReadOnlyList<TaskRecord>> ListPendingTasksAsync(CancellationToken ct = default);

    /// <summary>接单。非目标任务会被 Platform 拒绝。</summary>
    Task<TaskRecord> AcceptTaskAsync(string taskId, CancellationToken ct = default);

    /// <summary>推进任务状态（Running / WaitingForUser / Interrupted）。</summary>
    Task<TaskRecord> UpdateTaskStatusAsync(
        string taskId, TaskStatus status, string? waitingReason = null, CancellationToken ct = default);

    /// <summary>登记一个操作，返回 OperationId。</summary>
    Task<string> ReportOperationStartedAsync(
        OperationType type,
        IReadOnlyList<AssetId>? assetIds,
        string? taskId,
        string? batchId,
        CancellationToken ct = default);

    /// <summary>结束一个已登记的操作。</summary>
    Task CompleteOperationAsync(
        string operationId, OperationStatus status, JsonObject? details = null, CancellationToken ct = default);

    /// <summary>完成任务（<paramref name="idempotencyKey"/> 必填，Platform 按它去重）。</summary>
    Task<TaskRecord> CompleteTaskAsync(
        string taskId, TaskResult result, string? idempotencyKey, CancellationToken ct = default);

    /// <summary>任务失败。</summary>
    Task<TaskRecord> FailTaskAsync(string taskId, TaskError error, CancellationToken ct = default);

    /// <summary>读任务当前状态（断线恢复时用）。不存在返回 null。</summary>
    Task<TaskRecord?> GetTaskAsync(string taskId, CancellationToken ct = default);
}

/// <summary>
/// <see cref="IPlatformTaskChannel"/> 的生产实现：把调用原样转给 <see cref="PlatformClient"/>。
///
/// ⚠️ 它**只转发，不加工**：不做重试、不做缓存、不吞异常。
///    重试与幂等的判断属于任务循环（那里才知道「这一步失败之后该干什么」）。
/// </summary>
public sealed class PlatformTaskChannel : IPlatformTaskChannel
{
    private readonly PlatformClient _client;

    public PlatformTaskChannel(PlatformClient client) =>
        _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <inheritdoc />
    public Task<IReadOnlyList<TaskRecord>> ListPendingTasksAsync(CancellationToken ct = default) =>
        _client.ListPendingTasksAsync(ct);

    /// <inheritdoc />
    public Task<TaskRecord> AcceptTaskAsync(string taskId, CancellationToken ct = default) =>
        _client.AcceptTaskAsync(taskId, ct);

    /// <inheritdoc />
    public Task<TaskRecord> UpdateTaskStatusAsync(
        string taskId, TaskStatus status, string? waitingReason = null, CancellationToken ct = default) =>
        _client.UpdateTaskStatusAsync(taskId, status, waitingReason, ct);

    /// <inheritdoc />
    public Task<string> ReportOperationStartedAsync(
        OperationType type,
        IReadOnlyList<AssetId>? assetIds,
        string? taskId,
        string? batchId,
        CancellationToken ct = default) =>
        _client.ReportOperationStartedAsync(type, assetIds, taskId, batchId, ct);

    /// <inheritdoc />
    public Task CompleteOperationAsync(
        string operationId, OperationStatus status, JsonObject? details = null, CancellationToken ct = default) =>
        _client.CompleteOperationAsync(operationId, status, details, ct);

    /// <inheritdoc />
    public Task<TaskRecord> CompleteTaskAsync(
        string taskId, TaskResult result, string? idempotencyKey, CancellationToken ct = default) =>
        _client.CompleteTaskAsync(taskId, result, idempotencyKey, ct);

    /// <inheritdoc />
    public Task<TaskRecord> FailTaskAsync(string taskId, TaskError error, CancellationToken ct = default) =>
        _client.FailTaskAsync(taskId, error, ct);

    /// <inheritdoc />
    public Task<TaskRecord?> GetTaskAsync(string taskId, CancellationToken ct = default) =>
        _client.GetTaskAsync(taskId, ct);
}

/// <summary>
/// 一次任务执行的结果（处理器返回给任务循环）。
///
/// ⚠️ 它刻意和 <see cref="TaskResult"/> 分开：处理器不该关心「幂等键怎么算」
///    「OperationIds 怎么汇总」这些协议细节，它只报告「我做了几件、成了几件」。
/// </summary>
/// <param name="SuccessCount">成功处理的资产数。</param>
/// <param name="FailureCount">失败数。</param>
/// <param name="SkippedCount">跳过数（例如资产在本地找不到对应文件）。</param>
/// <param name="Changes">逐个资产的真实变化（供 Platform 与发起方核对）。</param>
/// <param name="Errors">逐项错误说明。</param>
/// <param name="Summary">给人和机器看的一句话总结。</param>
public sealed record PlatformTaskExecution(
    int SuccessCount,
    int FailureCount,
    int SkippedCount,
    IReadOnlyList<TaskAssetChange> Changes,
    IReadOnlyList<TaskError> Errors,
    string? Summary)
{
    /// <summary>「一件事都没做成，而且不是因为我们不支持」—— 这种情况按失败上报。</summary>
    public static PlatformTaskExecution Failed(string code, string message) =>
        new(0, 1, 0, [], [new TaskError { Code = code, Message = message }], message);

    /// <summary>「不支持这类任务」—— 明确的、不猜的失败。</summary>
    public static PlatformTaskExecution Unsupported(TaskType type) =>
        Failed(
            "TASK_TYPE_UNSUPPORTED",
            $"WEN Sound Cleaner 不支持执行 {type} 类型的任务。");
}

/// <summary>
/// 任务里的一个输入资产，以及它在本地映射到的文件记录。
/// </summary>
/// <param name="AssetId">Platform 上的资产 ID。</param>
/// <param name="LocalFileId">
/// Cleaner <c>Files.Id</c>；**null = 本地找不到对应文件**。
///
/// ⚠️ null 是正常情况，不是错误：Platform 上可能存在一个 Cleaner 从未见过的资产
///    （由别的应用创建、或映射尚未建立）。这时必须按「跳过」处理并如实上报，
///    绝不能凭路径或哈希去猜它对应哪一条本地记录 ——
///    猜错的后果是动错了用户的文件。
/// </param>
public sealed record PlatformTaskTarget(AssetId AssetId, long? LocalFileId);

/// <summary>
/// 「等待授权」界面里一个文件的只读预览。
///
/// ============================================================
/// 【为什么由处理器给出，而不是任务循环自己推】
/// ============================================================
/// 「<c>parameters.targetPath</c> 才是目标路径」这件事只有 <see cref="FileMoveTaskHandler"/> 知道；
/// 「重命名 = 同目录 + newFileName」也只有它知道。
/// 如果让任务循环去解析参数，同一个规则就会有两份实现 ——
/// 两份实现早晚会走样，而走样的后果是**界面给用户看的路径和真正会被动的路径不是同一个**。
///
/// ⚠️ <see cref="SourcePath"/> / <see cref="TargetPath"/> 都只是**给人看的**，
///    它们不参与执行：执行时仍然重新读一次磁盘与数据库。
/// </summary>
/// <param name="AssetId">Platform 资产 ID。</param>
/// <param name="SourcePath">源路径（本地记录里的那个）。</param>
/// <param name="TargetPath">目标路径（推不出来时为 null）。</param>
/// <param name="Note">补充说明（例如「本地没有对应文件，执行时会跳过」）。</param>
public sealed record PlatformTaskTargetPreview(
    string AssetId,
    string? SourcePath,
    string? TargetPath,
    string? Note);

/// <summary>
/// 处理器拿到的全部上下文。
///
/// ⚠️ 它【不包含】<see cref="IPlatformTaskChannel"/>：处理器**不许**自己去调 Platform。
///    所有与 Platform 的往返都由任务循环统一做 ——
///    这样「什么时候推进状态、什么时候登记操作、失败怎么收尾」只有一处逻辑，
///    不会出现「某个处理器悄悄把任务推进到 Running 却没登记操作」这种事。
/// </summary>
/// <param name="Task">Platform 上的任务记录。</param>
/// <param name="Targets">逐个输入资产及其本地映射（顺序与 <see cref="TaskRecord.InputAssets"/> 一致）。</param>
/// <param name="BatchId">本次执行对应的 Cleaner 批次号（写 Operations 用）。</param>
/// <param name="Log">日志出口。</param>
public sealed record PlatformTaskContext(
    TaskRecord Task,
    IReadOnlyList<PlatformTaskTarget> Targets,
    string BatchId,
    IPlatformLogger Log);

/// <summary>
/// 一类任务的执行者。
///
/// ⚠️ <see cref="IsDestructive"/> 是安全声明，不是说明文字：
///    任务循环用它决定「这类任务需不需要用户授权」。
///    一个会动用户文件的处理器如果把它写成 false，就等于绕过了授权闸门 ——
///    所以每个实现的这一项都必须按「它会不会改磁盘上的东西」如实回答。
/// </summary>
public interface IPlatformTaskHandler
{
    /// <summary>本处理器负责哪一类任务。</summary>
    TaskType Type { get; }

    /// <summary>本处理器会不会动用户的文件（移动 / 重命名 / 删除 / 恢复都算）。</summary>
    bool IsDestructive { get; }

    /// <summary>
    /// 只读地描述「这次任务会动哪些文件」，供「等待用户授权」界面展示。
    ///
    /// ⚠️ 实现**绝不能动任何文件、也不能写数据库** —— 它是在用户还没点头之前被调用的。
    ///    任何异常都要自己吞掉（返回空列表即可），因为「说不清会动什么」
    ///    不该让任务直接失败，只该让界面少显示一点信息。
    /// </summary>
    IReadOnlyList<PlatformTaskTargetPreview> PreviewTargets(PlatformTaskContext context);

    /// <summary>
    /// 执行任务。
    ///
    /// ⚠️ 实现【不抛异常】：任何失败都要变成 <see cref="PlatformTaskExecution"/> 里的计数与错误，
    ///    否则任务循环只能把整个任务标成 Failed，丢掉「哪几项成了、哪几项没成」这个信息。
    /// </summary>
    Task<PlatformTaskExecution> ExecuteAsync(PlatformTaskContext context, CancellationToken ct);
}

/// <summary>
/// 任务授权闸门（施工单第七节：**禁止未经用户授权删除 / 覆盖 / 移动真实文件**）。
///
/// ============================================================
/// 【默认拒绝，而不是默认允许】
/// ============================================================
/// 默认配置下：
///   · **非破坏性**任务（读文件算哈希等）→ 允许；
///   · **破坏性**任务（移动 / 重命名 / 删除 / 恢复）→ **拒绝**，
///     任务被推进到 <c>WaitingForUser</c> 并如实说明原因，**不执行、也不失败**。
///
/// 这不是「没做完」，而是**故意的产品行为**：
/// Cleaner 从 V1.0.0 起就有一条铁律 —— 绝不自动删除、绝不替用户决定动哪个文件。
/// 一个来自 Platform 的任务同样不能绕过它。
/// </summary>
public sealed class PlatformTaskAuthorization
{
    /// <summary>是否允许执行破坏性任务。默认 false。</summary>
    public bool AllowDestructiveTasks { get; init; }

    /// <summary>
    /// 允许执行的任务类型白名单。为 null 表示「除破坏性限制之外不额外限制」。
    /// </summary>
    public IReadOnlySet<TaskType>? AllowedTypes { get; init; }

    /// <summary>默认：只允许非破坏性任务。</summary>
    public static PlatformTaskAuthorization Default { get; } = new();

    /// <summary>这一项任务现在能不能执行。</summary>
    public bool IsAllowed(TaskType type, bool destructive)
    {
        if (AllowedTypes is { } allowed && !allowed.Contains(type))
        {
            return false;
        }

        return !destructive || AllowDestructiveTasks;
    }

    /// <summary>被拒绝时给用户看的原因（会写进任务的 WaitingReason）。</summary>
    public static string DescribeWaitingReason(TaskType type) =>
        $"WEN Sound Cleaner 尚未获得执行 {type} 类任务的授权。"
        + "这类任务会改动磁盘上的真实文件，本程序不会在用户确认之前执行它。";
}

/// <summary>
/// 把「任务循环需要的一切」打包交给网关。
///
/// ============================================================
/// 【为什么用工厂委托，而不是直接给一组处理器】
/// ============================================================
/// 处理器需要 <c>FileMoveWorkflow</c>，而工作流是在组合根里**晚于**网关创建的
/// （网关要先于扫描/移动服务存在，因为那些服务要拿它当事件出口）。
/// 用工厂委托把「真正构造处理器」推迟到 <c>StartTaskLoopAsync</c> 的那一刻，
/// 两个方向就都通了 —— 那时组合根已经全部建好。
///
/// ⚠️ 未接入 Platform 时**整条路径都不存在**（网关为 null，本记录也不会被构造）。
/// </summary>
/// <param name="JournalPath">任务流水账文件的完整路径。</param>
/// <param name="AwaitingPath">
/// 「等待用户授权」清单文件的完整路径（Stage 6-B）。
///
/// ⚠️ 刻意做成**必填**（没有默认值）：这份清单如果没人提供路径，
///    R2 就会原封不动地回来 —— 待授权任务只活在内存里，重启即丢。
///    必填能让「忘了接线」在编译期就被发现。
/// </param>
/// <param name="Authorization">授权闸门（默认拒绝破坏性任务）。</param>
/// <param name="HandlerFactory">构造处理器集合（惰性求值）。</param>
/// <param name="PollInterval">轮询间隔；null = <see cref="PlatformTaskLoop.DefaultPollInterval"/>。</param>
public sealed record PlatformTaskWiring(
    string JournalPath,
    string AwaitingPath,
    PlatformTaskAuthorization Authorization,
    Func<IPlatformEventSink, IEnumerable<IPlatformTaskHandler>> HandlerFactory,
    TimeSpan? PollInterval = null);
