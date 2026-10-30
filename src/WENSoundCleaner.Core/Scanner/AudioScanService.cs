using WENSoundCleaner.Core.Audio;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Core.Scanner;

/// <summary>
/// 音频库扫描服务。
///
/// ============================================================
/// 【本阶段（Stage 4）做什么】
/// ============================================================
///   1. 递归遍历目录，找出支持的音频文件；
///   2. 把基础文件信息写入数据库（不读取音频内容）；
///   3. 基础增量判断：路径 + 大小 + 修改时间都没变就跳过。
///
/// 明确不做（属于后续 Stage）：解析音频元数据、删除文件、回收站、Undo。
///
/// ============================================================
/// 【为什么是「两遍遍历」】
/// ============================================================
/// 进度条需要一个总数，否则只能显示不确定进度。所以：
///   第一遍：只数有多少个音频文件，【不保存任何路径】；
///   第二遍：重新遍历一次，逐个处理并写数据库。
/// 多走一遍目录的代价，换来的是一个可靠的进度条和恒定的内存占用，很划算。
///
/// ============================================================
/// 【内存有界】
/// ============================================================
/// 整个过程里和文件数相关的内存结构【一个都没有】：
///   · 磁盘路径不进 List；
///   · 数据库已有记录不进 Dictionary；
///   · 「见过哪些路径」放在 SQLite 临时表里（见 <see cref="ScanWorkspace"/>）。
/// 唯一的例外是单个目录内的文件列表，它的上限是「最大目录的文件数」，不是「音频库的文件数」。
///
/// ============================================================
/// 【局部扫描（V1.6 Step 1）】
/// ============================================================
/// <see cref="ScanRequest.ScanRoots"/> 为空 ⇒ 从库根遍历整棵树（V1.5 行为，逐字节不变）。
/// 给了范围 ⇒ 只从这几个目录出发遍历，其它目录一个字节都不碰。
/// 范围的校验（必须在本库内、必须规范化、<c>..</c> 不许逃出去）全部在
/// <see cref="ScanScope.Resolve"/> 里，不合法就【拒绝整条请求】，不做任何「自动修正」。
///
/// ⭐ 收尾时的「缺失文件标记」有一条安全闸门，规则只有一条：
///     【这次扫描一条错误都没有】才允许做。
/// 因为它的判据是「数据库里有、这次没见过 ⇒ 丢了」，而
/// <see cref="Walk"/> 遇到读不了的目录只会记一条错误就继续 ——
/// 那些目录下面的文件全都没进「见过集合」。这时候照常标记，
/// 就会把一批好好躺在磁盘上的文件标成 MISSING。
///
/// 闸门之上还分两种做法，绝不能搞混：
///   · 整库扫描 → 库级 <see cref="ScanWorkspace.MarkMissing"/>；
///   · 局部扫描 → 只对本次扫过的那几棵子树做 <see cref="ScanWorkspace.MarkMissingUnder"/>。
///     局部扫描用库级标记，会把库里其余几十万个「没扫到」的记录全标成丢失。
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 本类只读磁盘、只写自己的 SQLite 数据库，
/// 不会删除、移动或修改任何音频文件，也不会修改任何 Windows 设置。
/// </summary>
public sealed class AudioScanService : IScanService
{
    private readonly DatabaseService _database;
    private readonly JobCheckpointStore? _checkpointStore;
    private readonly OperationGate _gate;

    /// <summary>
    /// 文件记录的稳定身份（<c>FileAssetMap</c>）。
    ///
    /// ⚠️ 它【不是】Platform 接入的附属品，而是「这条记录是谁」这件事本身。
    ///    所以它【永远存在】，与「有没有启用 Platform 接入」无关 ——
    ///    启用与否只决定「要不要把身份告诉 Platform」，不决定「要不要有身份」。
    /// </summary>
    private readonly FileAssetMapStore _assetMap;

    /// <summary>
    /// 生态接入的事件出口。
    ///
    /// ⚠️ 默认是 <see cref="NullPlatformEventSink"/>（什么都不做），
    ///    所以不传它就等于「完全不接入 Platform」，扫描行为与 V1.0.0 一致。
    /// </summary>
    private readonly IPlatformEventSink _events;

    /// <summary>
    /// 建立扫描服务。
    /// </summary>
    /// <param name="database">数据库服务。</param>
    /// <param name="checkpointStore">
    /// 任务进度快照的存放位置。传 null 表示【不保存进度】——
    /// 现有的一大批单元测试就是这么建的，它们关心的是扫描逻辑本身，
    /// 不需要每次都在磁盘上留一份进度文件。
    /// 生产环境（AppServices）一定会传一个真实的位置进来。
    /// </param>
    /// <param name="gate">
    /// 操作闸门（V1.6 Step 2 §十八）：保证「扫描」和「文件操作」不会同时跑。
    ///
    /// ⚠️ 默认值是「自己新造一个」而不是「共享的那个」——
    /// 这样现有测试不用改。代价是：谁不传，谁就没有互斥保护。
    /// 生产环境由 <c>AppServices</c> 显式传入共享实例；
    /// 需要验证互斥的测试也自己传一个。
    /// </param>
    /// <param name="events">
    /// 生态接入的事件出口（可选）。
    ///
    /// ⚠️ 它必须是【非阻塞】的：扫描主循环每秒要过一万多个文件，
    ///    任何一次网络等待都会把吞吐量打下来。接口本身已把这一点写成铁律
    ///    （见 <see cref="IPlatformEventSink"/>）。
    /// </param>
    public AudioScanService(
        DatabaseService database,
        JobCheckpointStore? checkpointStore = null,
        OperationGate? gate = null,
        IPlatformEventSink? events = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _checkpointStore = checkpointStore;
        _gate = gate ?? new OperationGate();
        _events = events ?? NullPlatformEventSink.Instance;
        _assetMap = new FileAssetMapStore(database);
    }

    /// <inheritdoc />
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public IScanSession StartScan(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var session = new ScanSession(request.LibraryId, progress, ProgressInterval);
        session.LinkCancellation(cancellationToken);

        // 用 Task.Run 把扫描放到线程池，界面调用 StartScan 会立刻返回。
        // 注意这里传 CancellationToken.None：取消由会话自己管（Cancel() 也会取消外部令牌），
        // 如果在这里传 token，任务会被直接标记成 Canceled 而拿不到我们精心构造的 ScanResult。
        session.AttachCompletion(Task.Run(() => Run(request, session), CancellationToken.None));

        return session;
    }

    /// <inheritdoc />
    public Task<ScanResult> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => StartScan(request, progress, cancellationToken).Completion;

    // ================================================================
    // 主流程
    // ================================================================

    private ScanResult Run(ScanRequest request, ScanSession session)
    {
        var startedAt = DateTime.Now;
        var errors = new JobErrorCollector();
        var counters = new ScanCounters();

        // 进度快照：只有调用方给了存放位置才启用。
        // 每次调用本方法都会新建一份，所以两次扫描之间不会串状态。
        var checkpoint = CreateCheckpoint(request, startedAt);
        var saver = _checkpointStore is null ? null : new JobCheckpointSaver(_checkpointStore);

        LibraryModel? library = null;

        // 本次实际扫描的起点。范围不合法时保持为空，结果里会如实说明。
        IReadOnlyList<string> scanRoots = [];
        var isFullLibrary = false;

        // 「缺失文件标记」到底有没有做。没做时必须让界面说出来，
        // 而不是让用户以为数据库的状态已经完全可信。
        var missingCheckPerformed = false;
        string? missingCheckSkippedReason = null;

        // ---------- 操作闸门（V1.6 Step 2 §十八） ----------
        // 扫描和「文件移动」对「磁盘 + 数据库」这一对东西有相反的假设，
        // 同时跑会互相把对方刚做完的事推翻（详见 OperationGate 上的长注释）。
        // 拿不到闸门就【什么都不做】地失败，绝不排队等一个几分钟的扫描跑完。
        using var gateLease = _gate.TryEnter(OperationGate.ScopeScan);

        // ⚠️ 闸门在手，才去读音频库。
        // 反过来的话，闸门忙的时候会先去碰一下数据库，而对面正握着写事务 ——
        // 报出来的可能是一条与事实无关的「database is locked」，
        // 而不是用户真正需要知道的「另一个任务正在跑」。
        if (gateLease is not null)
        {
            library = _database.GetLibraryById(request.LibraryId);
        }

        try
        {
            if (gateLease is null)
            {
                errors.Add(new JobError
                {
                    Message = $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                        + "本次扫描未开始，磁盘和数据库都没有被改动。",
                });
                session.SetStatus(JobStatus.Failed);
            }
            else if (library is null)
            {
                errors.Add(new JobError { Message = $"音频库不存在（Id = {request.LibraryId}）。" });
                session.SetStatus(JobStatus.Failed);
            }
            else if (!Directory.Exists(library.RootPath))
            {
                errors.Add(new JobError
                {
                    Path = library.RootPath,
                    Message = "音频库根目录不存在。",
                });
                session.SetStatus(JobStatus.Failed);
            }
            else
            {
                // ---------- 解析扫描范围（V1.6 局部扫描的入口） ----------
                // 没有提供范围 ⇒ 整库扫描，和 V1.5 完全一样。
                var scope = ScanScope.Resolve(request.ScanRoots, library.RootPath);

                if (!scope.IsValid)
                {
                    // 范围不合法就【拒绝这次扫描】。
                    // 绝不「自动把它修正成别的路径」—— 那等于替用户改了他要扫什么。
                    errors.Add(new JobError
                    {
                        Path = scope.InvalidRoot ?? library.RootPath,
                        Message = scope.ErrorMessage ?? "扫描范围无效，已拒绝扫描。",
                    });
                    session.SetStatus(JobStatus.Failed);
                }
                else
                {
                    scanRoots = scope.Roots;
                    isFullLibrary = scope.IsFullLibrary;

                    // 快照里补上音频库信息 —— 重启之后界面要能显示「上次扫的是哪个库」。
                    checkpoint.LibraryName = library.Name;
                    checkpoint.RootPaths = [.. scanRoots];

                    // ---------- 第一遍：只数数量 ----------
                    session.SetStatus(JobStatus.Preparing);

                    foreach (var root in scanRoots)
                    {
                        Walk(
                            root,
                            errors,
                            onDirectory: directory =>
                            {
                                session.WaitIfPaused();
                                session.ThrowIfCancellationRequested();
                                session.Report(BuildPreparingProgress(session, counters, errors, directory, request));
                            },
                            onFile: _ => counters.TotalFiles++);
                    }

                    // 总数出来了，先存一份 —— 这一步在断电恢复时很有价值：
                    // 有了总数，下次启动就能直接显示「12,583 / 86,421」，
                    // 而不是先显示一个孤零零的 12,583。
                    CaptureAndSave(saver, checkpoint, session, counters, errors, currentFile: null, force: true);

                    // ---------- 第二遍：逐个处理并写数据库 ----------
                    session.SetStatus(JobStatus.Running);

                    using (var workspace = _database.CreateScanWorkspace(library.Id))
                    {
                        foreach (var root in scanRoots)
                        {
                            Walk(
                                root,
                                errors,
                                onDirectory: directory =>
                                {
                                    session.WaitIfPaused();
                                    session.ThrowIfCancellationRequested();

                                    // 也上报目录：一是让界面能看到「正在扫描哪个文件夹」，
                                    // 二是空目录里没有文件，不上报的话界面会一直停在上一个文件名上。
                                    session.Report(BuildRunningProgress(session, counters, errors, directory, request));
                                },
                                onFile: file =>
                                {
                                    ProcessFile(workspace, file, session, errors, counters, request, _events);

                                    // 每处理完一个文件就交给节流器判断一次要不要落盘。
                                    // 它内部按「每 100 个 或 每 3 秒」决定，绝大多数调用会直接返回。
                                    CaptureAndSave(saver, checkpoint, session, counters, errors, file, force: false);
                                });
                        }

                        // ---------- 先把扫描自己的发现落盘 ----------
                        // ⚠️ 这一步【不能省】，而且必须放在闸门之前。
                        //
                        // 每 1000 次写才提交一次，所以最后不到 1000 条还挂在事务里，
                        // 而 Dispose 是【回滚】而不是提交（见 ScanWorkspace.Dispose）。
                        // 以前这个尾巴是靠 MarkMissing 内部那次 Flush 顺手提交的 ——
                        // 那是个巧合。一旦闸门把 MarkMissing 拦下来（有错误时就是这样），
                        // 巧合就没了，最后一批文件的记录会被整批回滚掉，
                        // 表现是「扫描发现了 500 个文件，数据库里一个都没有」。
                        //
                        // 所以提交必须由扫描自己显式负责，和后面做不做缺失标记无关。
                        workspace.Flush();

                        // ---------- 收尾：缺失文件标记（带安全闸门） ----------
                        // 见 CanMarkMissing 上的长注释：有错误就一律不做。
                        if (CanMarkMissing(errors.Count))
                        {
                            counters.MissingCount = isFullLibrary
                                ? workspace.MarkMissing()
                                : MarkMissingWithin(workspace, scanRoots);

                            missingCheckPerformed = true;
                        }
                        else
                        {
                            missingCheckSkippedReason = DescribeMissingSkipReason(errors.Count);
                        }
                    }

                    // ---------- 收尾：把这个库里还没有身份的记录补齐 ----------
                    // 新文件在上面的循环里已经当场拿到了身份；这一步补的是
                    // 「这个库升级之前就存在、从来没被分配过身份」的历史记录
                    // （真实库里有 53.7 万条）。
                    //
                    // ⚠️ 为什么放在扫描结束时做，而不是程序启动时做：
                    //    扫描是用户明确要求的、已经在等结果的动作，多花一两秒补齐身份
                    //    是它本来就要付的代价；而启动时的每一毫秒都直接写在用户脸上。
                    //    「已有素材再次扫描 → 复用原身份」这条要求，天然就落在这一步上。
                    //
                    // ⚠️ 只对【整库扫描】做。局部扫描（移动之后的复核）只碰两个目录，
                    //    为它跑一遍全库补齐属于 §五.14 禁止的「全表聚合」。
                    if (isFullLibrary)
                    {
                        try
                        {
                            var ensured = _assetMap.EnsureMappings(library.Id);
                            counters.IdentityMappedCount = ensured.NewlyMapped;
                        }
                        catch (Exception exception)
                        {
                            // 文件记录已经落库了，身份没补上不影响这次扫描的正确性 ——
                            // 但要如实说出来，并让下一次扫描再试一次。
                            errors.Add(new JobError
                            {
                                Path = library.RootPath,
                                Message = $"补齐文件身份映射失败：{exception.Message}",
                            });
                        }
                    }

                    // 扫描的数据已经全部提交。刷新一次统计信息，让后续的重复检测
                    // 能选对索引（30 万行实测：能让「按 Hash 取一组」从 79 毫秒降到 0.3 毫秒）。
                    // 必须放在 workspace 释放之后 —— 那时写事务才真正结束。
                    //
                    // ⚠️ 只有【整库扫描】才刷新，局部扫描一律跳过。
                    //
                    // ANALYZE 是一条【全表聚合】：它把 Files / Operations 整张表
                    // 连同每一个索引都扫一遍（30 万行实测 0.18 秒，53.7 万行更久）。
                    // 而局部扫描（V1.6 Step 3：移动一个文件之后复核那两个父目录）
                    // 只改了库里极少数几行，根本不会让统计信息失真到需要重算的程度 ——
                    // 原来的统计信息依然是这份数据上最好的估计。
                    //
                    // 所以对局部扫描来说，这一次 ANALYZE 是纯粹的浪费：
                    // 它既慢，又和本次结果毫无关系。而需求 §五.14 明确要求
                    // 「局部扫描不得触发全库 Hash 或全表聚合」，这条就是它的落点。
                    if (isFullLibrary)
                    {
                        DatabaseStatistics.Refresh(_database, errors);
                    }

                    session.SetStatus(JobStatus.Completed);
                }
            }
        }
        catch (OperationCanceledException)
        {
            session.SetStatus(JobStatus.Cancelled);
        }
        catch (Exception exception)
        {
            errors.Add(library?.RootPath ?? string.Empty, exception);
            session.SetStatus(JobStatus.Failed);
        }

        var result = new ScanResult
        {
            Status = session.Status,
            LibraryId = session.LibraryId,
            LibraryRootPath = library?.RootPath ?? string.Empty,
            TotalFiles = counters.TotalFiles,
            ScannedCount = counters.ScannedCount,
            AddedCount = counters.AddedCount,
            UpdatedCount = counters.UpdatedCount,
            RestoredCount = counters.RestoredCount,
            SkippedCount = counters.SkippedCount,
            MissingCount = counters.MissingCount,
            IdentityMappedCount = counters.IdentityMappedCount,
            ErrorCount = errors.Count,
            ErrorsTruncated = errors.IsTruncated,
            Elapsed = DateTime.Now - startedAt,
            Errors = errors.Errors,
            ScanRoots = scanRoots,
            IsLocalScan = scanRoots.Count > 0 && !isFullLibrary,
            MissingCheckPerformed = missingCheckPerformed,
            MissingCheckSkippedReason = missingCheckSkippedReason,
        };

        // ---------- 收尾时的进度快照 ----------
        // 需求：「任务结束立即保存」。
        //   · 正常跑完 → 记成 completed 并【删掉】快照，
        //     下次启动就不该再问「要不要继续上次那个已经做完的任务」；
        //   · 被取消 / 失败 → 保留快照并记成对应状态，
        //     用户下次启动能看到「上次那个任务停在这儿了」，自己决定要不要重来。
        FinalizeCheckpoint(saver, checkpoint, session, counters, errors);

        // 最后强制上报一次，保证界面一定拿到终态（平时是按 100 毫秒节流的）
        session.Report(BuildFinalProgress(session, counters, errors, request), force: true);
        session.Dispose();

        return result;
    }

    // ================================================================
    // 缺失文件标记的安全闸门（V1.6 Step 1 的核心）
    // ================================================================

    /// <summary>
    /// 允许执行「缺失文件标记」的唯一条件：<b>这次扫描一条错误都没有</b>。
    ///
    /// ============================================================
    /// 【为什么必须是「零错误」，而不是「跑完了」】
    /// ============================================================
    /// 「缺失文件标记」的判据是：
    ///     数据库里状态是 ACTIVE，但这次的「见过集合」里没有它。
    /// 它成立的前提是「见过集合」= 磁盘上真实存在的一切。
    ///
    /// 而 <see cref="Walk"/> 对目录是【逐个 try/catch】的：某个目录没权限、
    /// 盘掉了、网络断了、junction 目标丢了 —— 它只记一条错误就继续走下一个。
    /// 那些没读到的目录下面的文件，于是【一个都没进见过集合】。
    ///
    /// 这时候如果照常标记，结果就是把一批好好躺在磁盘上的文件
    /// 全部标成 MISSING —— 用户会以为文件丢了，而其实只是当时读不到。
    /// 这是纯粹的数据损坏，而且它伪装成「一次成功的扫描」。
    ///
    /// 所以闸门定在这里：只要有【任何一条】错误，就整件事不做。
    /// 宁可让「丢失」这件事晚一点、准一点地被发现，
    /// 也不要制造一批假的「丢失」。
    ///
    /// ⚠️ 取消同样不满足这个条件 —— 但取消根本走不到这里：
    /// <see cref="Walk"/> 会把 <see cref="OperationCanceledException"/> 原样抛出，
    /// 直接被 <see cref="Run"/> 的 catch 接住，压根不会执行到收尾。
    /// </summary>
    /// <param name="errorCount">本次扫描累计的错误数。</param>
    private static bool CanMarkMissing(int errorCount) => errorCount == 0;

    /// <summary>没有执行缺失标记时，给用户看的原因。</summary>
    private static string DescribeMissingSkipReason(int errorCount) =>
        $"本次扫描有 {errorCount:N0} 处目录或文件没能读取，无法确认音效库的完整状态，" +
        "因此没有执行缺失文件标记（不会有文件被误标为丢失）。";

    /// <summary>
    /// 局部扫描的收尾：只对本次扫过的那几棵子树做缺失标记。
    ///
    /// ⚠️ 绝不能在这里退化成库级的 <see cref="ScanWorkspace.MarkMissing"/>：
    /// 局部扫描的「见过集合」里只有这几棵子树，库级标记会把库里其余
    /// 几十万个从没扫过的文件全部标成 MISSING。
    /// </summary>
    private static int MarkMissingWithin(ScanWorkspace workspace, IReadOnlyList<string> roots)
    {
        var marked = 0;

        foreach (var root in roots)
        {
            marked += workspace.MarkMissingUnder(root);
        }

        return marked;
    }

    // ================================================================
    // 任务进度快照
    // ================================================================

    /// <summary>建立一份新的快照。</summary>
    private static JobCheckpoint CreateCheckpoint(ScanRequest request, DateTime startedAt) => new()
    {
        TaskType = JobKind.Scan,
        TaskId = ResolveTaskId(request, startedAt),
        Status = JobCheckpointStatus.Running,
        StartedAt = startedAt,
        UpdatedAt = startedAt,
        LibraryId = request.LibraryId,
    };

    /// <summary>
    /// 决定这次任务用哪个 TaskId。
    ///
    /// 续跑时【沿用上次的 Id】，这样两次运行在用户看来是同一条任务；
    /// 全新开始则生成一个新的。
    ///
    /// 注意 processedFiles 等计数不沿用 —— 它们描述的是
    /// 「这一次运行干了多少活」，不是「累计干了多少活」。
    /// </summary>
    private static string ResolveTaskId(ScanRequest request, DateTime startedAt) =>
        string.IsNullOrWhiteSpace(request.ResumeFrom?.TaskId)
            ? $"{JobKind.Scan}-{startedAt:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}"
            : request.ResumeFrom!.TaskId;

    /// <summary>
    /// 把当前进度抄进快照，并交给节流器决定要不要落盘。
    /// </summary>
    private static void CaptureAndSave(
        JobCheckpointSaver? saver,
        JobCheckpoint checkpoint,
        ScanSession session,
        ScanCounters counters,
        JobErrorCollector errors,
        string? currentFile,
        bool force)
    {
        if (saver is null)
        {
            return;
        }

        var snapshot = BuildRunningProgress(session, counters, errors, currentFile, resume: null);

        checkpoint.Status = JobCheckpointStatus.FromJobStatus(session.Status);
        checkpoint.Stage = DescribeStage(session.Status);
        checkpoint.TotalFiles = counters.TotalFiles > 0 ? counters.TotalFiles : null;
        checkpoint.ProcessedFiles = counters.ScannedCount;
        checkpoint.SuccessFiles = counters.AddedCount + counters.UpdatedCount + counters.RestoredCount;
        checkpoint.FailedFiles = errors.Count;
        checkpoint.SkippedFiles = counters.SkippedCount;
        checkpoint.Progress = snapshot.ProgressPercent;
        checkpoint.LastProcessedPath = currentFile;

        if (force)
        {
            saver.SaveNow(checkpoint);
        }
        else
        {
            saver.ReportProcessed(checkpoint);
        }
    }

    /// <summary>
    /// 任务收尾时对进度快照的处理。
    ///
    /// ============================================================
    /// 【三种结局，三种处理】
    /// ============================================================
    ///   正常跑完 → 【删掉】快照。
    ///       任务已经做完了，留着它只会让用户下次启动被问
    ///       「要不要继续上次那个已经完成的任务」—— 比不提示还烦人。
    ///
    ///   失败     → 覆盖成 failed。
    ///       这是一次【有结论的】运行，不是「被打断了」。
    ///       用户需要知道它失败了，但不需要被问「要不要接着跑」——
    ///       接着跑一个刚刚失败的任务，多半还是失败。
    ///
    ///   被取消   → 【什么都不做】，保留最后一次节流保存的内容。
    ///       ⚠️ 这里是最关键的一条，也是最容易被写错的一条。
    ///       「取消」有两种来源，而它们对用户的意义完全不同：
    ///         · 用户按了界面上的「取消扫描」；
    ///         · 程序正在退出（托盘菜单的「退出软件」/ 关闭机器），
    ///           退出流程顺手把任务取消掉。
    ///       两种情况下任务都【确实没做完】。而快照里此刻记的是
    ///       「running + 已经处理了多少」—— 那正是真相。
    ///       如果这里把它改写成 cancelled，第二次启动就不会问用户了，
    ///       等于把「任务没做完」这件事悄悄抹掉 —— 那正是这个功能要防的。
    ///
    ///       代价是：用户主动取消之后，下次启动仍会被问一次要不要继续。
    ///       这是可以接受的 —— 对话框上有「取消」，而且任务确实没做完。
    /// </summary>
    private static void FinalizeCheckpoint(
        JobCheckpointSaver? saver,
        JobCheckpoint checkpoint,
        ScanSession session,
        ScanCounters counters,
        JobErrorCollector errors)
    {
        if (saver is null)
        {
            return;
        }

        if (session.Status == JobStatus.Completed)
        {
            saver.Clear();
            return;
        }

        if (session.Status == JobStatus.Cancelled)
        {
            // 保留现场，一个字都不改。理由见上面的长注释。
            return;
        }

        // 失败：把现场连同失败状态一起写下来。
        checkpoint.Status = JobCheckpointStatus.FromJobStatus(session.Status);
        checkpoint.Stage = DescribeStage(session.Status);
        checkpoint.TotalFiles = counters.TotalFiles > 0 ? counters.TotalFiles : null;
        checkpoint.ProcessedFiles = counters.ScannedCount;
        checkpoint.SuccessFiles = counters.AddedCount + counters.UpdatedCount + counters.RestoredCount;
        checkpoint.FailedFiles = errors.Count;
        checkpoint.SkippedFiles = counters.SkippedCount;
        checkpoint.Progress = BuildFinalProgress(session, counters, errors, resume: null).ProgressPercent;
        checkpoint.LastProcessedPath = null;
        checkpoint.ErrorMessage = errors.Errors.Count > 0 ? errors.Errors[0].Message : null;

        saver.SaveNow(checkpoint);
    }

    /// <summary>给用户看的阶段文字。</summary>
    private static string DescribeStage(JobStatus status) => status switch
    {
        JobStatus.Idle => "空闲",
        JobStatus.Preparing => "正在统计文件数量",
        JobStatus.Running => "正在扫描",
        JobStatus.Paused => "已暂停",
        JobStatus.Completed => "已完成",
        JobStatus.Cancelled => "已取消",
        JobStatus.Failed => "失败",
        _ => status.ToString(),
    };

    // ================================================================
    // 单个文件
    // ================================================================

    private static void ProcessFile(
        ScanWorkspace workspace,
        string path,
        ScanSession session,
        JobErrorCollector errors,
        ScanCounters counters,
        ScanRequest request,
        IPlatformEventSink events)
    {
        session.WaitIfPaused();
        session.ThrowIfCancellationRequested();

        // 先上报「马上要处理这个文件」，界面上看到的就是当前正在处理的文件。
        // 顺带一个好处：进度回调里如果删掉了这个文件，后面的判断会如实地记一条错误，
        // 而不是静悄悄地漏过去。
        session.Report(BuildRunningProgress(session, counters, errors, path, request));

        string normalizedPath;
        try
        {
            normalizedPath = PathHelper.Normalize(path);
        }
        catch (Exception exception)
        {
            errors.Add(path, exception);
            return;
        }

        // 【顺序很重要】先登记「见过」，再去读文件信息。
        // 文件可能在枚举之后、读信息之前被删掉；那种情况下它仍然算「这次见过」，
        // 不应该被 MarkMissing 误判成 MISSING（那会让用户以为文件丢了）。
        workspace.MarkSeen(normalizedPath);

        long fileSize;
        DateTime modifiedTime;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                errors.Add(new JobError { Path = path, Message = "文件在扫描过程中消失了。" });
                return;
            }

            fileSize = info.Length;
            modifiedTime = SqliteTime.TruncateToMilliseconds(info.LastWriteTime);
        }
        catch (Exception exception)
        {
            errors.Add(path, exception);
            return;
        }

        var existing = workspace.Find(normalizedPath);
        var filename = Path.GetFileName(normalizedPath);
        var extension = AudioFileExtensions.Normalize(Path.GetExtension(normalizedPath));

        if (existing is not { } record)
        {
            var newFileId = workspace.InsertNew(normalizedPath, filename, extension, fileSize, modifiedTime);
            counters.AddedCount++;

            // ---------- 新记录当场拿到稳定身份 ----------
            // ⚠️ 和上面那条 INSERT 在【同一个事务】里（见 ScanWorkspace.InsertAssetIdentity）。
            //    这一行是「素材身份」这件事在生产环境里的出生点：
            //    没有它，FileAssetMap 永远是空表，移动/改名之后的身份继承、
            //    Platform 资产绑定、任务反查全部无从谈起。
            //
            // ⚠️ content_id 这时一定是 NULL：扫描只登记「这里有一个文件」，
            //    不读内容、不算 Hash。内容身份由算 Hash 之后回填
            //    （见 AudioHashService 里的 SetAssetContentId）。
            workspace.InsertAssetIdentity(newFileId, AssetIdentity.NewAssetId());

            // 生态接入：把「发现了新文件」告诉 Platform。
            // ⚠️ 这是【非阻塞】的（只往有界队列塞一个对象），
            //    返回 false 只表示没入队（未接入 / 队列满），
            //    扫描主循环不会因此慢一微秒，也不会因此失败。
            events.PublishFileDiscovered(newFileId);
        }
        else if (record.FileSize == fileSize && record.ModifiedTime == modifiedTime)
        {
            if (string.Equals(record.Status, FileStatuses.Missing, StringComparison.Ordinal))
            {
                // 之前被标记为 MISSING，现在文件又出现了 → 恢复为 ACTIVE
                workspace.Restore(record.Id);
                counters.RestoredCount++;
            }
            else
            {
                // 路径 + 大小 + 修改时间都没变 → 跳过，不重复分析。
                // 注意 UNREADABLE 也走这里：它只是「上次读失败」，文件本身没变，
                // 留给 Hash 任务去重试，扫描不应该把它改回 ACTIVE。
                counters.SkippedCount++;
            }
        }
        else
        {
            // 文件变了 → 更新基础信息，记录 Id 保持不变，同时清空旧 Hash
            workspace.UpdateChanged(record.Id, filename, extension, fileSize, modifiedTime);
            counters.UpdatedCount++;
        }

        counters.ScannedCount++;
    }

    // ================================================================
    // 目录遍历
    // ================================================================

    /// <summary>
    /// 递归遍历目录树：对每个目录调用 <paramref name="onDirectory"/>，
    /// 对每个支持的音频文件调用 <paramref name="onFile"/>。
    ///
    /// 用显式栈而不是递归调用，避免目录层级过深时栈溢出。
    /// 每个目录单独 try/catch：某个目录没有访问权限只会记一条错误，不会让整个扫描失败。
    /// </summary>
    private static void Walk(
        string rootPath,
        JobErrorCollector errors,
        Action<string> onDirectory,
        Action<string> onFile)
    {
        var pending = new Stack<string>();
        pending.Push(rootPath);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            onDirectory(directory);

            try
            {
                // 用 EnumerateFiles 而不是 GetFiles：不需要把一个目录的文件名一次性变成数组。
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (AudioFileExtensions.IsSupportedFile(file))
                    {
                        onFile(file);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消 / 暂停的信号不能被当成「目录读不了」吞掉
                throw;
            }
            catch (Exception exception)
            {
                errors.Add(directory, exception);
            }

            string[] subDirectories;
            try
            {
                subDirectories = Directory.GetDirectories(directory);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add(directory, exception);
                continue;
            }

            foreach (var subDirectory in subDirectories)
            {
                // 跳过符号链接 / junction，否则目录成环会导致无限递归
                if (IsReparsePoint(subDirectory, errors))
                {
                    continue;
                }

                pending.Push(subDirectory);
            }
        }
    }

    private static bool IsReparsePoint(string directory, JobErrorCollector errors)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception)
        {
            errors.Add(directory, exception);

            // 属性都读不到，就当作要跳过，避免后续处理再出问题
            return true;
        }
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static ScanProgress BuildPreparingProgress(
        ScanSession session,
        ScanCounters counters,
        JobErrorCollector errors,
        string directory,
        ScanRequest request) => new()
        {
            Status = session.Status,
            CurrentFile = directory,
            ScannedCount = counters.TotalFiles,
            TotalCount = null,
            ErrorCount = errors.Count,
            IsResumed = request.ResumeFrom is not null,
            ResumedFromCount = request.ResumeFrom?.ProcessedFiles ?? 0,
        };

    private static ScanProgress BuildRunningProgress(
        ScanSession session,
        ScanCounters counters,
        JobErrorCollector errors,
        string? currentFile,
        ScanRequest? resume) => new()
        {
            Status = session.Status,
            CurrentFile = currentFile,
            ScannedCount = counters.ScannedCount,
            TotalCount = counters.TotalFiles,
            AddedCount = counters.AddedCount,
            UpdatedCount = counters.UpdatedCount,
            SkippedCount = counters.SkippedCount,
            RestoredCount = counters.RestoredCount,
            MissingCount = counters.MissingCount,
            ErrorCount = errors.Count,
            IsResumed = resume?.ResumeFrom is not null,
            ResumedFromCount = resume?.ResumeFrom?.ProcessedFiles ?? 0,
        };

    private static ScanProgress BuildFinalProgress(
        ScanSession session,
        ScanCounters counters,
        JobErrorCollector errors,
        ScanRequest? resume) => new()
        {
            Status = session.Status,
            CurrentFile = null,
            ScannedCount = counters.ScannedCount,
            TotalCount = counters.TotalFiles,
            AddedCount = counters.AddedCount,
            UpdatedCount = counters.UpdatedCount,
            SkippedCount = counters.SkippedCount,
            RestoredCount = counters.RestoredCount,
            MissingCount = counters.MissingCount,
            ErrorCount = errors.Count,
            IsResumed = resume?.ResumeFrom is not null,
            ResumedFromCount = resume?.ResumeFrom?.ProcessedFiles ?? 0,
        };

    /// <summary>扫描过程中的计数器。</summary>
    private sealed class ScanCounters
    {
        /// <summary>第一遍统计到的音频文件总数。</summary>
        public long TotalFiles { get; set; }

        public long ScannedCount { get; set; }

        public long AddedCount { get; set; }

        public long UpdatedCount { get; set; }

        public long RestoredCount { get; set; }

        public long SkippedCount { get; set; }

        public long MissingCount { get; set; }

        /// <summary>
        /// 本次收尾时为【已有记录】补建的身份映射数量（新文件不在此列，它们当场就建好了）。
        ///
        /// ⚠️ 升级后的第一次整库扫描这里会是一个很大的数（真实库约 53.7 万）；
        ///    之后每次都会是 0 —— 这个数字因此也是「身份是否已经全量覆盖」的判据。
        /// </summary>
        public long IdentityMappedCount { get; set; }
    }
}
