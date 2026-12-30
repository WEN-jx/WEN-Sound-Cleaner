using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;
using WEN.Audio.SDK;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// <see cref="IPlatformGateway"/> 的实现：封装 Platform SDK 的连接生命周期，
/// 并把 Cleaner 侧发生的事**异步**转成 Platform 调用。
///
/// ============================================================
/// 【设计要点】
/// ============================================================
/// 1. **降级优先**：连接不上不是错误，是常态（用户没装 Platform、Host 没起、
///    正在重启……）。所有失败路径都返回 false 并记日志，绝不抛。
/// 2. **未启用即零动作**：<see cref="PlatformIntegrationOptions.Enabled"/> 为 false 时，
///    连 SDK 的构造函数都不会被调用 —— 不建连接、不起后台任务、不占任何资源。
/// 3. **生命周期串行化**：连接/断开用一把信号量串起来。
/// 4. **发布不阻塞**：<see cref="IPlatformEventSink"/> 的方法只往有界队列里塞一个对象
///    就返回。真正的 JSON-RPC 往返由后台 pump 做 —— 扫描主循环一微秒都不会等它。
///
/// ============================================================
/// ⭐⭐ 【协议覆盖缺口（必须如实记录）】
/// ============================================================
/// 读 Platform 1.0 真实源码后确认，资产域只有 5 个写方法：
///     CreateAsset / UpdateAssetLocation / UpdateMetadata / CreateAssetVersion / PublishAsset
/// 而 <c>AssetHashUpdated</c> / <c>AssetDeleted</c> / <c>AssetRestored</c> /
/// <c>AssetRenamed</c> 这四种事件在 <c>PlatformServices</c> 里【没有任何发送点】。
///
/// 也就是说，施工单第六节要求的这些上报**没有对应的 API 可以表达**：
///     文件删除、文件恢复、文件丢失、磁盘离线、已有资产的哈希更新
///
/// 本实现的处理是：**如实记日志，绝不假装成功**。
/// 不擅自扩展 Platform 冻结协议（施工单第十一节）。
/// 最小兼容方案见 Stage 3 报告。
/// </summary>
public sealed class PlatformGateway : IPlatformGateway
{
    private readonly PlatformIntegrationOptions _options;
    private readonly DatabaseService _database;
    private readonly FileAssetMapStore _assetMap;
    private readonly IPlatformLogger _log;
    private readonly PlatformTaskWiring? _taskWiring;

    /// <summary>
    /// 「等待用户授权」清单（Stage 6-B）。未配置任务接线时为 null。
    ///
    /// ⚠️ 在**构造函数**里就建好（而不是等连上再建）：
    ///    用户完全可能先关掉程序、第二天再打开来处理待授权任务 ——
    ///    那时候还没连上 Platform，但清单必须已经能读出来。
    /// </summary>
    private readonly PlatformAwaitingStore? _awaiting;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>入站事件去重窗口大小（见 <see cref="RememberEvent"/>）。</summary>
    private const int MaxRememberedEventIds = 8192;

    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenEventOrder = new();
    private readonly Lock _seenLock = new();

    /// <summary>出站队列。未启用时为 null（连队列都不建）。</summary>
    private readonly Channel<OutboundEvent>? _outbound;

    private PlatformClient? _client;
    private Task? _pumpTask;
    private Task? _supervisorTask;
    private PlatformTaskLoop? _taskLoop;
    private bool _subscriptionStarted;
    private bool _disposed;
    private int _supervisorStarted;

    public PlatformGateway(
        PlatformIntegrationOptions options,
        DatabaseService database,
        IPlatformLogger? logger = null,
        PlatformTaskWiring? taskWiring = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _log = logger ?? NullPlatformLogger.Instance;
        _taskWiring = taskWiring;
        _assetMap = new FileAssetMapStore(database);

        // Stage 6-B：等待用户授权的清单 —— 落盘，且【未连接时也读得出来】。
        if (taskWiring is not null)
        {
            _awaiting = new PlatformAwaitingStore(taskWiring.AwaitingPath);
        }

        if (_options.Enabled)
        {
            _outbound = Channel.CreateBounded<OutboundEvent>(
                new BoundedChannelOptions(Math.Max(_options.OutboundQueueCapacity, 1))
                {
                    // 队列满时【丢弃最新一条】而不是阻塞调用方。
                    // 丢事件的代价是「Platform 少知道一条变化」，
                    // 而阻塞的代价是「用户的扫描卡住」—— 后者不可接受。
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                    SingleWriter = false,
                });
        }
    }

    /// <inheritdoc />
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    /// <inheritdoc />
    public bool IsConnected => State == ConnectionState.Connected && _client?.IsConnected == true;

    /// <inheritdoc />
    public event EventHandler<ConnectionState>? StateChanged;

    // ================================================================
    // 等待用户授权（Stage 6-B，IPlatformTaskCenter）
    // ================================================================

    /// <inheritdoc />
    public IReadOnlyList<PlatformAwaitingTask> AwaitingTasks => _awaiting?.Entries ?? [];

    /// <inheritdoc />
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

    /// <inheritdoc />
    public Task<PlatformAuthorizationDecision> ApproveAsync(string taskId, CancellationToken ct = default) =>
        ForwardToTaskLoopAsync(
            taskId,
            (loop, id, token) => loop.ApproveAsync(id, token),
            "当前没有连上 WEN Audio Platform，无法批准任务（清单会保留，稍后可以再试）。",
            ct);

    /// <inheritdoc />
    public Task<PlatformAuthorizationDecision> RejectAsync(string taskId, CancellationToken ct = default) =>
        ForwardToTaskLoopAsync(
            taskId,
            (loop, id, token) => loop.RejectAsync(id, token),
            "当前没有连上 WEN Audio Platform，无法拒绝任务（清单会保留，稍后可以再试）。",
            ct);

    /// <summary>
    /// 把「批准 / 拒绝」转给接单循环 —— 只有它手上有与 Platform 的连接。
    ///
    /// ⚠️ 未连接（<see cref="_taskLoop"/> 为 null）时**明确返回 Unavailable**，
    ///    而不是假装成功：拒绝必须回写 Platform，做不到就要如实说做不到。
    /// </summary>
    private Task<PlatformAuthorizationDecision> ForwardToTaskLoopAsync(
        string taskId,
        Func<PlatformTaskLoop, string, CancellationToken, Task<PlatformAuthorizationDecision>> action,
        string unavailableMessage,
        CancellationToken ct)
    {
        var loop = _taskLoop;

        if (loop is null)
        {
            return Task.FromResult(new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Unavailable, unavailableMessage));
        }

        return action(loop, taskId, ct);
    }

    /// <summary>因为队列满而被丢弃的事件数（可观测性；不影响正确性）。</summary>
    public long DroppedEventCount { get; private set; }

    /// <summary>
    /// 一共尝试过几次连接（含失败的那些）。
    ///
    /// ⭐ 它存在的唯一理由是**可观测性**：「重连到底有没有在跑」这件事
    ///    如果只能靠看日志，就没法被测试直接断言 —— 而「重连没跑」
    ///    恰恰是 R3 的症状（接不上一次就永远不接了）。
    /// </summary>
    public int ConnectAttempts { get; private set; }

    // ================================================================
    // 断线重连（R3）
    // ================================================================

    /// <summary>
    /// 启动「连接监督」后台循环：**接不上就退避重试，掉线了自动接回来**。
    ///
    /// ============================================================
    /// 【R3 是什么】
    /// ============================================================
    /// Stage 6-A 之前，<c>TryConnectAsync</c> 在生产代码里**只被调用一次**：
    /// 启动那一刻接不上（用户还没开 Platform、Host 正在重启、管道还没建好），
    /// 这个进程就**再也不会尝试**了。用户除了重启 Cleaner 没有任何办法。
    /// 掉线之后同样不会自己回来。
    ///
    /// ============================================================
    /// 【为什么是退避而不是固定间隔】
    /// ============================================================
    /// 固定间隔（例如每秒一次）在「Platform 一整天都没开」的情况下会白白
    /// 尝试几万次；而退避到 <see cref="PlatformIntegrationOptions.ReconnectBackoffMaxMs"/>
    /// 封顶之后，最坏情况也只是每 30 秒一次 —— 足够快地恢复，
    /// 又不会变成一台一直在敲门的机器。
    ///
    /// ============================================================
    /// 【它绝不做的事】
    /// ============================================================
    ///   · 未启用时**一个后台任务都不起**（<see cref="PlatformIntegrationOptions.Enabled"/> = false 直接返回）；
    ///   · 不阻塞任何本地功能 —— 它只在自己的后台线程上跑，失败只记日志；
    ///   · 不因为重连失败而改变 Cleaner 的任何行为。
    /// </summary>
    /// <returns>
    /// true = 这一次真的启动了监督循环；
    /// false = 未启用 / 已经启动了 / 网关已释放。
    /// </returns>
    public bool StartConnectSupervisor()
    {
        if (!_options.Enabled || _disposed)
        {
            return false;
        }

        // 幂等：重复调用不会起第二个循环（两个循环会各自重连、互相抢客户端）。
        if (Interlocked.Exchange(ref _supervisorStarted, 1) == 1)
        {
            return false;
        }

        _supervisorTask = Task.Run(() => SuperviseAsync(_shutdown.Token), CancellationToken.None);
        return true;
    }

    /// <summary>
    /// 退避序列的下一步：翻倍，但不超过上限，也不低于起点。
    ///
    /// ⚠️ 单独抽成一个**纯函数**，是为了让它能被确定性地断言 ——
    ///    「退避有没有封顶」这件事如果只能靠计时去猜，测试必然不稳定。
    /// </summary>
    public static TimeSpan NextReconnectDelay(TimeSpan current, TimeSpan initial, TimeSpan max)
    {
        if (max < initial)
        {
            max = initial;
        }

        if (current < initial)
        {
            return initial;
        }

        var doubled = current.TotalMilliseconds * 2;

        return doubled >= max.TotalMilliseconds ? max : TimeSpan.FromMilliseconds(doubled);
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        var initial = TimeSpan.FromMilliseconds(Math.Max(_options.ReconnectBackoffMs, 50));
        var max = TimeSpan.FromMilliseconds(
            Math.Max(_options.ReconnectBackoffMaxMs, initial.TotalMilliseconds));

        // 已经连着的时候不空转：隔一段时间确认一次链路还在。
        var healthCheck = max < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : max;

        var delay = initial;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (IsConnected)
                {
                    delay = initial;
                    await Task.Delay(healthCheck, ct).ConfigureAwait(false);
                    continue;
                }

                var connected = await TryConnectAsync(ct).ConfigureAwait(false);

                if (connected)
                {
                    delay = initial;
                    _log.Info("已（重新）接入 WEN Audio Platform。");
                    continue;
                }

                _log.Info(
                    $"暂时接不上 WEN Audio Platform（管道 {_options.PipeName}），"
                    + $"{delay.TotalSeconds:F0} 秒后重试。Cleaner 单机功能不受影响。");

                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = NextReconnectDelay(delay, initial, max);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 监督循环自己绝不能死掉 —— 死了就再也没人重连了。
                _log.Warn("接入重连循环出错，稍后继续。", ex);

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
    }

    // ================================================================
    // 连接
    // ================================================================

    /// <inheritdoc />
    public async Task<bool> TryConnectAsync(CancellationToken ct = default)
    {
        // 未启用：这不是「失败」，是「按配置不接入」。
        // 刻意在创建任何 SDK 对象【之前】返回，保证未启用时零副作用。
        if (!_options.Enabled)
        {
            SetState(ConnectionState.Disconnected);
            return false;
        }

        ConnectAttempts++;

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        var connected = false;
        var isReconnect = false;
        try
        {
            if (_disposed)
            {
                return false;
            }

            if (IsConnected)
            {
                // 已经连上了：订阅与接单循环在【首次连接】时就已经启动过，
                // 这里不必（也不应该）再来一次 —— 重复订阅会重复收事件。
                return true;
            }

            // ============================================================
            // 上一次的客户端还在、但链路已经断了 —— 先释放它。
            // ============================================================
            // ⚠️ 不释放的话，每次重连都会漏掉一个 PlatformClient（它自己
            //    持有管道与后台读线程）。一天重连几百次就是几百个泄漏对象。
            // ⚠️ 同时这也意味着「这是一次重连」：订阅和接单循环都挂在**旧**客户端上，
            //    必须重建 —— 否则重连之后我们会拿着一个已释放的客户端去收发消息，
            //    表现是「连上了，但再也收不到任何事件、也接不了任何任务」。
            var stale = _client;
            if (stale is not null)
            {
                _client = null;
                isReconnect = true;

                await SafeDisposeAsync(stale).ConfigureAwait(false);
            }

            SetState(ConnectionState.Connecting);

            var sdkOptions = new SdkOptions
            {
                PipeName = _options.PipeName,
                ApplicationId = _options.ApplicationId,
                DisplayName = _options.DisplayName,
                Version = AppInfo.Version,
                Kind = PlatformIntegrationOptions.Kind,
                Capabilities = _options.Capabilities,
                CapabilityDeclarations = _options.CapabilityDeclarations,
                HostExecutablePath = _options.HostExecutablePath,
                AutoStartHost = _options.AutoStartHost,
                ClientProtocolVersion = PlatformIntegrationOptions.ProtocolVersion,
                ConnectTimeoutMs = _options.ConnectTimeoutMs,
            };

            var client = new PlatformClient(sdkOptions);

            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SafeDisposeAsync(client).ConfigureAwait(false);

                _log.Warn(
                    $"连接 WEN Audio Platform 失败（管道 {_options.PipeName}），接入功能降级。",
                    ex);

                SetState(ConnectionState.Unavailable);
                return false;
            }

            _client = client;
            SetState(ConnectionState.Connected);

            _log.Info(
                $"已接入 WEN Audio Platform（协议 {client.Platform?.ProtocolVersion}，"
                + $"应用 {_options.ApplicationId}，声明能力 {_options.Capabilities.Count} 项）。");

            // 连接成功后才启动发布循环。
            _pumpTask ??= Task.Run(() => PumpAsync(_shutdown.Token), CancellationToken.None);

            connected = true;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        // ============================================================
        // 订阅与接单在**离开生命周期闸门之后**才启动。
        // ============================================================
        // 两者各自都要做网络往返，把它们压在闸门里会拖慢 DisconnectAsync。
        // 而且两者都【只做锦上添花】的事 —— 失败不影响已经建立的主连接。
        if (connected)
        {
            if (isReconnect)
            {
                // 旧循环拿着的是已经被释放的客户端 —— 必须换成新的。
                await StopTaskLoopAsync().ConfigureAwait(false);

                // 订阅也要重新建（旧订阅挂在旧连接上）。
                _subscriptionStarted = false;
            }

            await StartEventSubscriptionAsync(ct).ConfigureAwait(false);
            await StartTaskLoopAsync(ct).ConfigureAwait(false);
        }

        return connected;
    }

    /// <summary>
    /// 停掉接单循环（重连前必须先停：它握着旧客户端）。
    ///
    /// ⚠️ 待授权清单**不受影响** —— 它属于 <see cref="PlatformAwaitingStore"/>，
    ///    与客户端生命周期无关，新循环会接着用它。
    /// </summary>
    private async Task StopTaskLoopAsync()
    {
        var loop = _taskLoop;
        _taskLoop = null;

        if (loop is null)
        {
            return;
        }

        try
        {
            await loop.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("重连前停止接单循环时出错（已忽略）。", ex);
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = _client;
            _client = null;

            if (client is not null)
            {
                await SafeDisposeAsync(client).ConfigureAwait(false);
            }

            SetState(ConnectionState.Disconnected);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        // 主动断开时也要把接单循环停掉并允许重新订阅 ——
        // 否则之后的重连会拿着一份「挂在旧连接上」的循环和订阅标志，
        // 表现是「连上了，但收不到事件、也接不了任务」。
        await StopTaskLoopAsync().ConfigureAwait(false);
        _subscriptionStarted = false;
    }

    // ================================================================
    // 事件发布（入队即返回）
    // ================================================================

    /// <inheritdoc />
    public bool PublishFileDiscovered(long fileId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileDiscovered, fileId, null, null, null, null, null, false));

    /// <inheritdoc />
    public bool PublishHashCompleted(long fileId, string fileHash) =>
        Enqueue(new OutboundEvent(OutboundEventKind.HashCompleted, fileId, null, null, null, fileHash, null, false));

    /// <inheritdoc />
    public bool PublishFileMoved(long fileId, string oldPath, string newPath, string? batchId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileMoved, fileId, oldPath, newPath, batchId, null, null, false));

    /// <inheritdoc />
    public bool PublishFileRenamed(long fileId, string oldPath, string newPath, string? batchId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileRenamed, fileId, oldPath, newPath, batchId, null, null, false));

    /// <inheritdoc />
    public bool PublishFileDeleted(long fileId, string path, string? reason, string? batchId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileDeleted, fileId, path, null, batchId, null, reason, false));

    /// <inheritdoc />
    public bool PublishFileRestored(long fileId, string restoredPath, string? batchId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileRestored, fileId, null, restoredPath, batchId, null, null, false));

    /// <inheritdoc />
    public bool PublishFileMissing(long fileId) =>
        Enqueue(new OutboundEvent(OutboundEventKind.FileMissing, fileId, null, null, null, null, null, false));

    /// <inheritdoc />
    public bool PublishVolumeOffline(string rootPath) =>
        Enqueue(new OutboundEvent(OutboundEventKind.VolumeOffline, 0, rootPath, null, null, null, null, false));

    /// <inheritdoc />
    public bool PublishOperationOutcome(string batchId, bool succeeded, string? detail) =>
        Enqueue(new OutboundEvent(OutboundEventKind.OperationOutcome, 0, null, null, batchId, null, detail, succeeded));

    private bool Enqueue(OutboundEvent item)
    {
        if (_outbound is null || _disposed || !IsConnected)
        {
            return false;
        }

        if (_outbound.Writer.TryWrite(item))
        {
            return true;
        }

        DroppedEventCount++;
        return false;
    }

    // ================================================================
    // 出站 pump
    // ================================================================

    private async Task PumpAsync(CancellationToken ct)
    {
        var reader = _outbound!.Reader;

        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    try
                    {
                        await HandleAsync(item, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        // 单条事件失败不能拖垮整个循环 —— 记日志继续。
                        _log.Warn($"上报事件失败（{item.Kind}，fileId={item.FileId}）。", ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
        catch (Exception ex)
        {
            _log.Warn("事件发布循环异常退出。", ex);
        }
    }

    private async Task HandleAsync(OutboundEvent item, CancellationToken ct)
    {
        var client = _client;
        if (client is null || !client.IsConnected)
        {
            return;
        }

        switch (item.Kind)
        {
            case OutboundEventKind.FileDiscovered:
                await EnsurePlatformAssetAsync(client, item.FileId, ct).ConfigureAwait(false);
                break;

            case OutboundEventKind.FileMoved:
            case OutboundEventKind.FileRenamed:
            {
                var assetId = await EnsurePlatformAssetAsync(client, item.FileId, ct).ConfigureAwait(false);
                if (assetId is null)
                {
                    break;
                }

                // 1) 公共文件身份（ADR-012）：FileId 不变，只换 LocationId 并保留历史位置。
                await SyncMovedAssetFileAsync(
                    client,
                    assetId.Value,
                    item.OldPath,
                    item.NewPath!,
                    isRename: item.Kind == OutboundEventKind.FileRenamed,
                    operationId: item.BatchId,
                    ct).ConfigureAwait(false);

                // 2) 资产快照的位置信息照旧更新（UpdateAssetLocation 产生 AssetMoved，Asset ID 不变）。
                await client.UpdateAssetLocationAsync(
                    assetId.Value, item.NewPath!, item.OldPath, item.BatchId, ct).ConfigureAwait(false);

                _log.Info($"已上报位置变化：{item.OldPath} → {item.NewPath}");
                break;
            }

            case OutboundEventKind.OperationOutcome:
                // 操作结果通过 ReportOperation 上报；这里只在日志留痕。
                _log.Info(
                    $"操作结果：batch={item.BatchId} 成功={item.Succeeded} {item.Detail}");
                break;

            case OutboundEventKind.HashCompleted:
            {
                // Platform 1.4 尚无独立的「仅更新文件哈希」写接口，切勿误标为 Missing！
                // 若文件记录尚未建立资产快照，这里仅诚实记日志（新建资产会在 FileDiscovered/FileMoved 触发时携带哈希）。
                var file = _database.GetFileById(item.FileId);
                if (file is null)
                {
                    break;
                }

                _log.Info(
                    $"HashCompleted：本地哈希已写入 fileId={item.FileId}（hash={item.FileHash ?? file.FileHash}）；"
                    + "当前协议无独立更新哈希接口，保持文件在线状态不变。");
                break;
            }

            case OutboundEventKind.FileRestored:
            {
                var file = _database.GetFileById(item.FileId);
                if (file is null)
                {
                    break;
                }

                var lookup = await client.GetAssetFileByPathAsync(file.FullPath, ct).ConfigureAwait(false);
                if (!lookup.Found || lookup.File is null)
                {
                    _log.Info(
                        $"FileRestored：Platform 侧没有该路径绑定（fileId={item.FileId}），"
                        + "说明它从未被上报过，无需变更状态。");
                    break;
                }

                var target = AssetStateMapping.IsVolumeOnline(file.FullPath)
                    ? AssetFileState.Active
                    : AssetFileState.OfflineVolume;

                await client.SetAssetFileStateAsync(lookup.File.FileId, target, ct).ConfigureAwait(false);
                _log.Info($"FileRestored：已恢复文件状态 fileId={lookup.File.FileId} → {target}");
                break;
            }

            case OutboundEventKind.FileDeleted:
            case OutboundEventKind.FileMissing:
            {
                // 1.4 起有了 SetAssetFileState：文件进入回收站或磁盘缺失时上报对应状态。
                var file = _database.GetFileById(item.FileId);
                if (file is null)
                {
                    break;
                }

                var lookup = await client.GetAssetFileByPathAsync(file.FullPath, ct).ConfigureAwait(false);
                if (!lookup.Found || lookup.File is null)
                {
                    _log.Info(
                        $"{item.Kind}：Platform 侧没有这个路径的绑定（fileId={item.FileId}），"
                        + "说明它从未被上报过，无需变更状态。");
                    break;
                }

                // 卷离线 ≠ 文件被删：状态必须区分，否则盘插回来后会被当成新文件。
                var target = AssetStateMapping.IsVolumeOnline(file.FullPath)
                    ? AssetFileState.Missing
                    : AssetFileState.OfflineVolume;

                await client.SetAssetFileStateAsync(lookup.File.FileId, target, ct).ConfigureAwait(false);
                _log.Info($"{item.Kind}：已上报文件状态 fileId={lookup.File.FileId} → {target}");
                break;
            }

            case OutboundEventKind.VolumeOffline:
                // ⭐ 协议缺口：Platform 1.0 没有能表达这些变化的写方法。
                //    如实记录，不假装成功（见类型注释里的缺口说明）。
                _log.Info(
                    $"本地已记录但【无法上报 Platform 1.0】（无对应协议方法）："
                    + $"{item.Kind}，fileId={item.FileId}，detail={item.Detail ?? item.NewPath}");
                break;

            default:
                _log.Warn($"未知的出站事件类型：{item.Kind}");
                break;
        }
    }

    /// <summary>
    /// 同步一次"文件搬家"：保证 Platform 侧的 FileId 不因改名/移动而改变。
    /// </summary>
    /// <remarks>
    /// 顺序是有讲究的：先按旧路径反查已登记的文件身份；查不到才补绑（兼容从未上报过的文件）；
    /// 最后才 Move。若直接 Move 而没有身份，Platform 会找不到要移动的对象。
    /// 失败只记日志：位置变化已经通过 UpdateAssetLocation 上报，身份同步是加固而非前提。
    /// </remarks>
    private async Task SyncMovedAssetFileAsync(
        PlatformClient client,
        AssetId assetId,
        string? oldPath,
        string newPath,
        bool isRename,
        string? operationId,
        CancellationToken ct)
    {
        try
        {
            AssetFileRecord? record = null;
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                var lookup = await client.GetAssetFileByPathAsync(oldPath, ct).ConfigureAwait(false);
                record = lookup.Found ? lookup.File : null;
            }

            if (record is null)
            {
                var bindPath = string.IsNullOrWhiteSpace(oldPath) ? newPath : oldPath;
                record = await client.BindAssetFileAsync(assetId, bindPath!, ct: ct).ConfigureAwait(false);
            }

            if (record is null)
            {
                return;
            }

            if (!string.Equals(record.Path, newPath, StringComparison.OrdinalIgnoreCase))
            {
                await client.MoveAssetFileAsync(
                    record.FileId, newPath, isRename: isRename, operationId: operationId, ct: ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"同步公共文件身份失败（assetId={assetId}，{oldPath} → {newPath}）：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 确保某个 Cleaner 文件在 Platform 上有对应资产，返回它的 AssetId。
    ///
    /// ⚠️ 这是「按需创建」而不是「全量预创建」：
    ///    53.7 万个文件里，绝大多数永远不会变化。为了「有个身份」而先做
    ///    53.7 万次 RPC 是纯粹的浪费；只有真的要上报变化时才创建。
    ///    本地稳定身份（FileAssetMap.asset_id）在 Stage 2 已经全量生成，
    ///    「身份不可丢失」这条要求并不依赖 Platform 在线。
    /// </summary>
    private async Task<AssetId?> EnsurePlatformAssetAsync(
        PlatformClient client, long fileId, CancellationToken ct)
    {
        if (fileId <= 0)
        {
            return null;
        }

        // 已经绑定过 → 直接用。
        var bound = _assetMap.TryGetPlatformAssetId(fileId);
        if (bound is not null && AssetId.TryParse(bound, out var existing))
        {
            return existing;
        }

        var file = _database.GetFileById(fileId);
        if (file is null)
        {
            _log.Warn($"找不到 Files 记录（fileId={fileId}），跳过资产创建。");
            return null;
        }

        var draft = new AssetDraft
        {
            Locations =
            [
                new AssetLocation
                {
                    Path = file.FullPath,
                    VolumeId = SafeVolumeId(file.FullPath),
                    IsPrimary = true,
                    FileSize = file.FileSize,
                    ModifiedTime = new DateTimeOffset(
                        DateTime.SpecifyKind(file.ModifiedTime, DateTimeKind.Local)),
                },
            ],
            ContentHash = file.FileHash,
            HashStatus = file.FileHash is null ? HashStatus.Pending : HashStatus.Computed,
            Metadata = new AssetMetadata
            {
                FileName = file.Filename,
                Extension = file.Extension,
                FileSize = file.FileSize,
            },
            Libraries =
            [
                new LibraryRef
                {
                    LibraryId = AssetIdentity.ToLibraryRefId(file.LibraryId),
                    SourceApplicationId = _options.ApplicationId,
                },
            ],
            InitialState = AssetStateMapping.ToPlatformState(file.Status),
        };

        var asset = await client.CreateAssetAsync(draft, ct).ConfigureAwait(false);

        // ADR-012：把物理路径登记进 asset_file_map，别人才可能按路径反查到同一个文件身份。
        // 失败不推翻资产创建——资产已经建好了，丢一次绑定比丢一个资产轻。
        try
        {
            await client.BindAssetFileAsync(
                asset.AssetId, file.FullPath, file.FileHash, file.FileSize, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"登记公共文件身份失败（fileId={fileId}，path={file.FullPath}）：{ex.Message}", ex);
        }

        // ---------- 把 Platform 发的身份记到本地 ----------
        // ⚠️ 这一步【必须】成功，否则刚才那次 CreateAsset 就白做了：
        //    Platform 上多了一个资产，本地却记不住它，下一次同一个文件再变化时
        //    又会去建一个新资产 —— 一个文件在 Platform 上变成好几个资产，
        //    用户看到的是「同一段音频出现了很多条」。
        //
        //    上一版这里调的是一个纯 UPDATE，没有映射行时静默失败、返回值还被忽略。
        //    现在 BindPlatformAssetId 会先把本地身份准备好，再写绑定，并且如实返回成败。
        //    失败只剩两种可能，都值得让用户知道：
        //      · 这条文件记录已经绑定了【另一个】Platform 资产（拒绝覆盖，见 SetPlatformAssetId）；
        //      · 数据库写入失败。
        if (!_assetMap.BindPlatformAssetId(fileId, asset.AssetId.ToString()))
        {
            _log.Warn(
                $"Platform 资产已创建，但本地未能写入绑定：fileId={fileId}，assetId={asset.AssetId}。"
                + "该文件可能已经绑定了另一个 Platform 资产（本地身份与平台身份不一致，需要人工核对）。");
        }
        else
        {
            _log.Info($"已在 Platform 上创建资产：fileId={fileId} → {asset.AssetId}");
        }

        return asset.AssetId;
    }

    private static string? SafeVolumeId(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ================================================================
    // 订阅与任务（Stage 3 订阅 / Stage 4 接单）
    // ================================================================

    /// <summary>
    /// 订阅 Platform 事件流。
    ///
    /// ============================================================
    /// 【SDK 已经把「至少一次」做掉了，本类只负责「幂等」】
    /// ============================================================
    /// <see cref="PlatformClient.SubscribeEventsAsync"/> 内部：
    ///   · 另起一条独立连接，后台读取通知；
    ///   · handler 正常返回后才 <c>AcknowledgeEvent</c>；
    ///   · handler 抛异常则【不 ACK】，重连后按游标重投。
    ///
    /// 也就是说「同一条事件可能被投递多次」是【协议保证】的行为，
    /// 不是异常。所以本类的 handler 必须能对同一条事件重复执行而无副作用 ——
    /// 见 <see cref="HandleInboundEventAsync"/> 里的 <see cref="RememberEvent"/>。
    ///
    /// ============================================================
    /// 【它和主连接是两条连接】
    /// ============================================================
    /// 订阅用的是 SDK 内部的第二条管道，本类的 <see cref="_client"/> 只被用来
    /// 「发起订阅」。因此订阅失败【不影响】已建立的主连接，
    /// 只是「收不到别人的事件」而已 —— 如实记日志，不把状态改成 Disconnected。
    /// </summary>
    /// <inheritdoc />
    public async Task StartEventSubscriptionAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var client = _client;
        if (client is null || !client.IsConnected)
        {
            _log.Info("尚未连接 Platform，跳过事件订阅。");
            return;
        }

        if (_subscriptionStarted)
        {
            // 订阅是幂等的：重复调用不建第二条订阅（会重复收事件）。
            _log.Info("事件订阅已经建立，忽略重复请求。");
            return;
        }

        try
        {
            await client.SubscribeEventsAsync(HandleInboundEventAsync, ct).ConfigureAwait(false);
            _subscriptionStarted = true;
            _log.Info("已订阅 Platform 事件流。");
        }
        catch (Exception ex)
        {
            _log.Warn("订阅 Platform 事件流失败，接入功能降级（不影响 Cleaner 单机运行）。", ex);
        }
    }

    /// <summary>
    /// 启动接单循环。
    ///
    /// ============================================================
    /// 【为什么是「懒创建」】
    /// ============================================================
    /// 循环需要 <see cref="PlatformTaskChannel"/>，而通道要一个**已连接**的
    /// <see cref="PlatformClient"/>。客户端只有在 <see cref="TryConnectAsync"/>
    /// 成功之后才存在 —— 所以循环只能在这里、这时才建。
    ///
    /// 幂等：重复调用不会起第二个循环（两个循环会各自接单、互相抢任务）。
    /// </summary>
    /// <inheritdoc />
    public Task StartTaskLoopAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled || _taskWiring is null)
        {
            return Task.CompletedTask;
        }

        var client = _client;
        if (client is null || !client.IsConnected)
        {
            _log.Info("尚未连接 Platform，跳过接单循环启动。");
            return Task.CompletedTask;
        }

        if (_taskLoop is not null)
        {
            _log.Info("接单循环已经启动，忽略重复请求。");
            return Task.CompletedTask;
        }

        try
        {
            var awaiting = _awaiting ?? new PlatformAwaitingStore(_taskWiring.AwaitingPath);

            var loop = new PlatformTaskLoop(
                new PlatformTaskChannel(client),
                new PlatformTaskJournal(_taskWiring.JournalPath),
                awaiting,
                _taskWiring.Authorization,
                _assetMap,
                _taskWiring.HandlerFactory(this),
                _options.ApplicationId,
                _log,
                _taskWiring.PollInterval);

            // 待授权清单的变化要透给界面（「来了一个需要你点头的任务」）。
            loop.AwaitingTasksChanged += (_, _) => RaiseAwaitingChanged();

            loop.Start(ct);
            _taskLoop = loop;

            _log.Info(
                $"接单循环已启动，支持 {loop.SupportedTypes.Count} 类任务："
                + string.Join("、", loop.SupportedTypes));
        }
        catch (Exception ex)
        {
            _log.Warn("启动接单循环失败，接入功能降级（不影响 Cleaner 单机运行）。", ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 处理一条入站事件。
    ///
    /// ⚠️ 本方法【绝不能抛】：抛出去 = 不 ACK = 事件被反复重投，
    ///    最后把订阅连接拖垮。所有异常都在这里被吞成一条日志。
    /// </summary>
    private Task HandleInboundEventAsync(EventEnvelope envelope)
    {
        try
        {
            // ---------- 1. 幂等：同一条事件（按 EventId）只处理一次 ----------
            if (!RememberEvent(envelope.EventId))
            {
                return Task.CompletedTask;
            }

            // ---------- 2. 忽略自己发出的事件（LoopGuard 的源头过滤） ----------
            // Platform 会把我们上报的事件（AssetCreated / AssetMoved…）也推回来。
            // 那些是我们自己行为的回声，再处理一次就等于自己响应自己 ——
            // 正是 LoopGuard 要防的循环。第一道防线：根本不处理。
            if (string.Equals(
                    envelope.SourceApplicationId, _options.ApplicationId, StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"忽略自身事件回环：{envelope.EventType}（seq={envelope.Sequence}）。");
                return Task.CompletedTask;
            }

            switch (envelope.EventType)
            {
                case EventType.TaskCreated:
                    HandleTaskCreated(envelope);
                    break;

                case EventType.TaskCancelled:
                    HandleTaskCancelled(envelope);
                    break;

                default:
                    _log.Info(
                        $"收到 Platform 事件：{envelope.EventType}"
                        + $"（seq={envelope.Sequence}，源={envelope.SourceApplicationId}，"
                        + $"asset={envelope.AssetId}）。");
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"处理 Platform 事件失败（{envelope.EventType}，seq={envelope.Sequence}）。", ex);
        }

        return Task.CompletedTask;
    }

    private void HandleTaskCreated(EventEnvelope envelope)
    {
        TaskCreatedPayload? payload = null;
        try
        {
            payload = envelope.Payload.Deserialize<TaskCreatedPayload>(JsonDefaults.Wire);
        }
        catch (Exception ex)
        {
            _log.Warn($"TaskCreated 载荷解析失败（taskId={envelope.TaskId}）。", ex);
        }

        // 不是派给我们的任务 —— 与我们无关，安静跳过（但已经 ACK 掉，不留积压）。
        if (payload is not null
            && !string.Equals(payload.TargetApplicationId, _options.ApplicationId, StringComparison.OrdinalIgnoreCase))
        {
            _log.Info(
                $"收到派给其它应用的任务：taskId={envelope.TaskId}，目标={payload.TargetApplicationId}，已忽略。");
            return;
        }

        _log.Info(
            $"收到派给本应用的任务：taskId={envelope.TaskId}，类型={payload?.Type}"
            + $"（seq={envelope.Sequence}）。");

        // 把「现在有活了」插队到接单循环的等待前面。
        // ⚠️ 只是【叫醒】它，不在这里做任何任务处理 ——
        //    接单 / 授权 / 执行 / 回报全部只有一条路径（PlatformTaskLoop）。
        _taskLoop?.SignalWork();
    }

    private void HandleTaskCancelled(EventEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.TaskId))
        {
            return;
        }

        _log.Info($"收到任务取消通知：taskId={envelope.TaskId}（seq={envelope.Sequence}）。");
        _taskLoop?.RequestCancel(envelope.TaskId);
    }

    /// <summary>
    /// 记住一条事件的 EventId；返回 false 表示之前已经见过（重复投递）。
    ///
    /// ============================================================
    /// 【为什么是有界的】
    /// ============================================================
    /// 事件流是长期的，把每一个 EventId 都留着会一直涨。这里只保留最近
    /// <see cref="MaxRememberedEventIds"/> 条 —— 而「至少一次 + 按游标重投」
    /// 的重投窗口远小于这个规模，所以有界去重足够用。
    ///
    /// ⚠️ 去重只针对「重复投递」，不针对「同一条业务事实的两条事件」：
    ///    后者 EventId 不同，本来就该各处理各的。
    /// </summary>
    private bool RememberEvent(string eventId)
    {
        if (string.IsNullOrEmpty(eventId))
        {
            return true;
        }

        lock (_seenLock)
        {
            if (!_seenEventIds.Add(eventId))
            {
                return false;
            }

            _seenEventOrder.Enqueue(eventId);
            while (_seenEventOrder.Count > MaxRememberedEventIds)
            {
                _seenEventIds.Remove(_seenEventOrder.Dequeue());
            }

            return true;
        }
    }

    // ================================================================
    // 释放
    // ================================================================

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                await _shutdown.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 取消本身不该抛；真抛了也不影响后续释放。
            }

            var client = _client;
            _client = null;

            if (client is not null)
            {
                await SafeDisposeAsync(client).ConfigureAwait(false);
            }

            SetState(ConnectionState.Disconnected);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        // 先停接单循环：它会调 Platform，必须在客户端被释放之前退出。
        var taskLoop = _taskLoop;
        _taskLoop = null;
        if (taskLoop is not null)
        {
            try
            {
                await taskLoop.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn("释放接单循环时发生异常（已忽略）。", ex);
            }
        }

        // 等 pump 退出，避免进程退出时还在写日志/用已释放的客户端。
        var pump = _pumpTask;
        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 超时或已取消 —— 都不阻塞关闭。
            }
        }

        // 重连监督循环同样要等它退出：它还在后台反复建连接的话，
        // 进程会在「已经认为关完了」之后继续往外敲门。
        // ⚠️ 它平时停在 Task.Delay 上，而 _shutdown 已经被取消，所以这里几乎立刻返回。
        var supervisor = _supervisorTask;
        if (supervisor is not null)
        {
            try
            {
                await supervisor.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 超时或已取消 —— 都不阻塞关闭。
            }
        }

        _shutdown.Dispose();
        _lifecycleGate.Dispose();
    }

    private void SetState(ConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;

        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            _log.Warn("连接状态通知的订阅者抛出了异常（已忽略）。", ex);
        }
    }

    private async Task SafeDisposeAsync(PlatformClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("释放 Platform 客户端时发生异常（已忽略）。", ex);
        }
    }

    /// <summary>出站事件（队列元素）。</summary>
    private sealed record OutboundEvent(
        OutboundEventKind Kind,
        long FileId,
        string? OldPath,
        string? NewPath,
        string? BatchId,
        string? FileHash,
        string? Detail,
        bool Succeeded);

    private enum OutboundEventKind
    {
        FileDiscovered,
        HashCompleted,
        FileMoved,
        FileRenamed,
        FileDeleted,
        FileRestored,
        FileMissing,
        VolumeOffline,
        OperationOutcome,
    }
}
