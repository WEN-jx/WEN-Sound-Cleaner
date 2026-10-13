using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// <see cref="ICleanupService"/> 的实现。
///
/// ============================================================
/// 【整条链路】
/// ============================================================
///   界面上的「保留」选择（内存里的 Dictionary&lt;Hash, FileId&gt;）
///     ↓ BuildPlanAsync（只读）
///   Core 重新查数据库：这些组现在还有哪些 ACTIVE 文件
///     ↓
///   排除每一组的保留文件 → CleanupPlan（打算把哪些文件发送到回收站）
///     ↓ 用户在确认窗口里点「发送到回收站」
///   ExecuteAsync
///     ↓ 逐个文件
///   重新校验 → 发送到回收站 → 按【真实结果】记 Operations → 成功才改 Files.Status
///     ↓
///   CleanupResult（成功 / 失败 / 跳过 / 未处理，以及【实际】释放空间）
///
/// ============================================================
/// 【数据库事务和文件操作不是原子的，所以顺序不能反】
/// ============================================================
/// 正确的顺序永远是：先动文件，再按结果写库。
/// 反过来（先写 DELETED 再去删）一旦中间崩溃，数据库就会宣称一个
/// 其实还在磁盘上的文件已经没了 —— 而本程序的所有判断都基于数据库。
///
/// 崩溃时的最坏情况：最后一批文件的记录丢了，但它们已经进了回收站。
/// 下次扫描会发现「记录是 ACTIVE、磁盘上没有了」，如实标记成 MISSING。
/// 文件本身在回收站里，用户能拿回来。这是可以接受的代价，
/// 也正因为如此，本类【不做】复杂的事务恢复机制。
/// </summary>
public sealed class CleanupService : ICleanupService
{
    /// <summary>默认每批提交多少个文件。</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>每批最少 / 最多多少个文件。</summary>
    public const int MinBatchSize = 1;

    /// <summary>每批最多多少个文件。</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>
    /// 单个重复组最多读取多少个文件。
    ///
    /// 和界面上的组内文件上限一致。一个 Hash 有上千个副本是病态情况，
    /// 真遇上了也只会「这一轮先清理前 1000 个」，绝不会把整张表读进内存。
    /// </summary>
    private const int MaxGroupFiles = FileQuery.MaxPageSize;

    private readonly DatabaseService _database;
    private readonly IRecycleBinService _recycleBin;
    private readonly OperationGate _gate;
    private readonly IPlatformEventSink _events;

    private int _batchSize = DefaultBatchSize;

    /// <param name="database">数据库服务。</param>
    /// <param name="recycleBin">
    /// 真正把文件送进回收站的能力。生产环境是 Windows 回收站实现，
    /// 测试里是假的实现 —— 测试跑完磁盘上不会少任何文件。
    /// </param>
    /// <param name="gate">
    /// 操作闸门（R1）：清理会删文件 + 写库，绝不能和扫描 / 移动 / Hash / 合并 /
    /// 补读 / 空文件夹清理同时跑。
    ///
    /// ⚠️ 【不给默认值】：谁忘了把它传进来，谁就没有互斥保护。
    /// </param>
    /// <param name="events">
    /// Platform 事件出口（可选）。不传 = <see cref="NullPlatformEventSink"/>，
    /// 行为与 V1.0.0 完全一致。
    /// </param>
    public CleanupService(
        DatabaseService database,
        IRecycleBinService recycleBin,
        OperationGate gate,
        IPlatformEventSink? events = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(recycleBin);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _recycleBin = recycleBin;
        _gate = gate;
        _events = events ?? NullPlatformEventSink.Instance;
    }

    /// <inheritdoc />
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public int BatchSize
    {
        get => _batchSize;
        set => _batchSize = Math.Clamp(value, MinBatchSize, MaxBatchSize);
    }

    // ================================================================
    // 第一步：生成计划（只读）
    // ================================================================

    /// <inheritdoc />
    public Task<CleanupPlan> BuildPlanAsync(CleanupRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(() => BuildPlan(request), cancellationToken);
    }

    /// <summary>
    /// 生成清理计划。
    ///
    /// 本方法只读数据库、只读文件属性，【不会】改动任何东西：
    /// 不写数据库、不移动、不删除、不进回收站。
    /// </summary>
    private CleanupPlan BuildPlan(CleanupRequest request)
    {
        var groups = new List<CleanupPlanGroup>();
        var skipped = new List<SkippedCleanupGroup>();

        foreach (var pair in request.KeepSelection)
        {
            var fileHash = pair.Key;
            var keepFileId = pair.Value;

            if (string.IsNullOrWhiteSpace(fileHash))
            {
                // 组 Key 必须是 SHA-256。空 Key 说明调用方传错了东西。
                // 这种情况【不】悄悄跳过 —— 记下来让用户看得见，
                // 否则「少清理了一组」会被无声地吞掉。
                skipped.Add(new SkippedCleanupGroup(fileHash, "组标识无效（不是 SHA-256），已跳过。"));
                continue;
            }

            // 和 Stage 5 / Stage 6 用的是同一条查询：
            //   WHERE FileHash = @hash AND Status = 'ACTIVE'
            // 也就是说 MISSING / UNREADABLE / DELETED 和没有 Hash 的记录
            // 从一开始就不在候选范围里。
            var files = _database.GetFilesByHash(fileHash, MaxGroupFiles);

            var keep = FindById(files, keepFileId);

            if (keep is null)
            {
                // 用户当初选的那一份已经不是这一组的 ACTIVE 文件了
                // （被删了、被标记成 MISSING、或者被重新 Hash 到了别的组）。
                // 这时候如果还去清理其它副本，就会把内容彻底弄丢。
                // 所以整组跳过 —— 这不是「自动修复」，而是「拒绝行动」。
                skipped.Add(new SkippedCleanupGroup(
                    fileHash,
                    "当初选择的保留文件已经不是这一组的 ACTIVE 文件了，整组跳过。"));
                continue;
            }

            if (!File.Exists(keep.FullPath))
            {
                // 数据库说它在，磁盘上说它不在。以磁盘为准：
                // 保留文件都不在磁盘上了，这一组就不能再动。
                skipped.Add(new SkippedCleanupGroup(
                    fileHash,
                    $"要保留的文件在磁盘上已经不存在了，整组跳过：{keep.FullPath}"));
                continue;
            }

            var items = new List<CleanupPlanItem>();
            foreach (var file in files)
            {
                // 保留文件永远不进计划。这是「一个组最多一个保留」这条规则
                // 在清理阶段的延续，也是唯一不能出错的地方。
                if (file.Id == keepFileId)
                {
                    continue;
                }

                items.Add(new CleanupPlanItem(
                    FileId: file.Id,
                    FullPath: file.FullPath,
                    Filename: file.Filename,
                    FileSize: file.FileSize,
                    FileHash: fileHash,
                    KeepFileId: keep.Id,
                    KeepFullPath: keep.FullPath));
            }

            if (items.Count == 0)
            {
                skipped.Add(new SkippedCleanupGroup(
                    fileHash,
                    "这一组已经只剩保留文件，没有需要清理的副本。"));
                continue;
            }

            groups.Add(new CleanupPlanGroup(fileHash, keep.Id, keep.FullPath, items));
        }

        return new CleanupPlan(groups, skipped);
    }

    // ================================================================
    // 第二步：执行计划
    // ================================================================

    /// <inheritdoc />
    public Task<CleanupResult> ExecuteAsync(
        CleanupPlan plan,
        IProgress<CleanupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // 故意传 CancellationToken.None：取消由我们自己在循环里处理，
        // 这样任务不会被直接标记成 Canceled，调用方一定拿得到那份部分结果。
        // （和扫描 / Hash 的做法一致。）
        return Task.Run(() => Execute(plan, progress, cancellationToken), CancellationToken.None);
    }

    private CleanupResult Execute(
        CleanupPlan plan,
        IProgress<CleanupProgress>? progress,
        CancellationToken cancellationToken)
    {
        // ---------- 操作闸门（R1） ----------
        // 清理会删文件 + 写库。拿不到闸门就【一步都不走】，
        // 如实返回「本次清理未开始」，绝不排队等、绝不动任何文件。
        using var gateLease = _gate.TryEnter(OperationGate.ScopeCleanup);

        if (gateLease is null)
        {
            return CleanupResult.Rejected(
                plan,
                NewBatchId(),
                $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                + "本次清理未开始，磁盘和数据库都没有被改动。");
        }

        var batchId = NewBatchId();
        var items = plan.Items;

        var results = new List<CleanupItemResult>(items.Count);
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;
        var processed = 0;
        var lastReportUtc = DateTime.MinValue;

        var index = 0;

        // 取消之后【不再处理任何文件】。已经进了回收站的文件也不会被还原 ——
        // 那属于 Stage 8，本阶段不做。
        while (index < items.Count && !cancellationToken.IsCancellationRequested)
        {
            var batchCount = Math.Min(_batchSize, items.Count - index);
            var doneInBatch = 0;

            // 一批一个事务。文件操作在事务外面发生，写库在事务里面，
            // 所以「崩溃最多丢掉最后一批的记录」，而不是丢掉整次清理的记录。
            using (_database.BeginBatch())
            {
                for (var offset = 0; offset < batchCount; offset++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var item = items[index + offset];
                    var result = ProcessOne(batchId, item);

                    results.Add(result);
                    doneInBatch++;

                    switch (result.Outcome)
                    {
                        case CleanupItemOutcome.Succeeded:
                            succeeded++;
                            break;

                        case CleanupItemOutcome.Failed:
                            failed++;
                            break;

                        default:
                            skipped++;
                            break;
                    }

                    processed++;
                    ReportProgress(item.FullPath, force: false);
                }
            }

            index += doneInBatch;
        }

        var cancelled = index < items.Count;

        if (cancelled)
        {
            // 还没轮到的文件：如实记为「未处理」，数据库里保持原状态。
            for (var rest = index; rest < items.Count; rest++)
            {
                results.Add(new CleanupItemResult(
                    FileId: items[rest].FileId,
                    FullPath: items[rest].FullPath,
                    Filename: items[rest].Filename,
                    FileSize: items[rest].FileSize,
                    FileHash: items[rest].FileHash,
                    Outcome: CleanupItemOutcome.NotProcessed,
                    Reason: "已取消，未处理。"));
            }
        }

        ReportProgress(null, force: true);

        return new CleanupResult(batchId, cancelled, results);

        // ------------------------------------------------------------
        // 局部函数：节流上报进度
        //
        // 一次清理可能有上万个文件，每个都上报会把界面线程淹掉。
        // 这里按 ProgressInterval 限流（默认 100 毫秒一次），
        // 最后一次用 force = true 强制上报，保证界面一定拿到终态。
        // 只在单个后台线程上跑，不需要加锁。
        // ------------------------------------------------------------
        void ReportProgress(string? currentFile, bool force)
        {
            if (progress is null)
            {
                return;
            }

            if (!force)
            {
                var now = DateTime.UtcNow;
                if (now - lastReportUtc < ProgressInterval)
                {
                    return;
                }

                lastReportUtc = now;
            }

            progress.Report(new CleanupProgress(
                Processed: processed,
                Succeeded: succeeded,
                Failed: failed,
                Skipped: skipped,
                Total: items.Count,
                CurrentFile: currentFile));
        }
    }

    /// <summary>
    /// 处理一个文件。
    ///
    /// 顺序不能变：先重新校验，再动文件，最后按【真实结果】写库。
    /// 尤其是「先写数据库再动文件」这种写法在本项目里是绝对禁止的 ——
    /// 中间崩溃会让数据库宣称一个还在磁盘上的文件已经没了。
    /// </summary>
    private CleanupItemResult ProcessOne(string batchId, CleanupPlanItem item)
    {
        // ---------- 1. 用 Id 重新读一次记录 ----------
        // 计划是几十秒甚至几分钟前生成的，这期间数据库可能已经变了。
        // 重新读一次拿到的是「此刻的事实」，而不是计划里的旧快照。
        var record = _database.GetFileById(item.FileId);

        if (record is null)
        {
            return Record(batchId, item, CleanupItemOutcome.Skipped, "文件记录已经不存在，未执行清理。", fileStatus: null);
        }

        if (!string.Equals(record.Status, FileStatuses.Active, StringComparison.Ordinal))
        {
            // MISSING / UNREADABLE / DELETED 一律不碰。
            // 注意这一条守的和 BuildPlan 里的 SQL 过滤【不是同一件事】：
            // 那里保证「计划生成时它还是 ACTIVE」，这里保证
            // 「计划生成之后到真正动手之前，它的状态没有被改掉」。
            return Record(
                batchId,
                item,
                CleanupItemOutcome.Skipped,
                $"文件状态已经变成 {record.Status}，未执行清理。",
                record.Status);
        }

        if (!string.Equals(record.FileHash, item.FileHash, StringComparison.Ordinal))
        {
            // 它已经不属于这个重复组了。
            return Record(batchId, item, CleanupItemOutcome.Skipped, "文件内容标记已经变化，未执行清理。", record.Status);
        }

        if (record.Id == item.KeepFileId)
        {
            // 正常流程里这一条永远不可能命中（计划生成时就把保留文件排除了）。
            // 万一命中，说明上游出了问题 —— 那也绝不动它。
            return Record(batchId, item, CleanupItemOutcome.Skipped, "这是本组要保留的文件，绝不清理。", record.Status);
        }

        // ---------- 2. 保留文件还在不在 ----------
        if (!File.Exists(item.KeepFullPath))
        {
            return Record(
                batchId,
                item,
                CleanupItemOutcome.Skipped,
                "本组要保留的文件已不在磁盘上，整组未执行清理。",
                record.Status);
        }

        // ---------- 3. 目标文件还在不在 ----------
        if (!File.Exists(record.FullPath))
        {
            // 文件在磁盘上已经没有了 —— 不调用回收站 API（调了也是失败），
            // 如实记成失败，数据库状态【保持原样】，让用户自己决定怎么办。
            return Record(batchId, item, CleanupItemOutcome.Failed, "文件在磁盘上已经不存在。", record.Status);
        }

        // ---------- 4. 大小 / 修改时间必须和「算 Hash 时的那个文件」一致 ----------
        long actualSize;
        DateTime actualModified;

        try
        {
            var info = new FileInfo(record.FullPath);
            if (!info.Exists)
            {
                // 从上面那次检查到这里之间文件又没了。同样是「不动手」。
                // 故意用和上面一模一样的文案：对用户来说这是同一件事。
                return Record(batchId, item, CleanupItemOutcome.Failed, "文件在磁盘上已经不存在。", record.Status);
            }

            actualSize = info.Length;
            actualModified = SqliteTime.TruncateToMilliseconds(info.LastWriteTime);
        }
        catch (Exception exception)
        {
            return Record(
                batchId,
                item,
                CleanupItemOutcome.Failed,
                RecycleBinResult.Describe(RecycleBinResult.ClassifyException(exception)),
                record.Status);
        }

        if (actualSize != record.FileSize || actualModified != record.ModifiedTime)
        {
            // 文件在算完 Hash 之后被改过了。它现在的【内容】和保留文件不一定一样，
            // 拿它去跟保留文件比「重复」已经不成立了。
            // 所以不清理、也不去重新算 Hash（那是扫描 / Hash 任务的职责）。
            return Record(batchId, item, CleanupItemOutcome.Skipped, "文件已发生变化，未执行清理。", record.Status);
        }

        // ---------- 5. 真正的动作：发送到回收站 ----------
        // 整个 Stage 7 里唯一会动到用户文件的一行。
        var recycle = _recycleBin.SendToRecycleBin(record.FullPath);

        if (!recycle.Succeeded)
        {
            var reason = string.IsNullOrWhiteSpace(recycle.FailureMessage)
                ? RecycleBinResult.Describe(recycle.FailureKind)
                : recycle.FailureMessage;

            // 失败的文件【保持真实状态】，绝不标成 DELETED。
            return Record(batchId, item, CleanupItemOutcome.Failed, reason, record.Status);
        }

        // 只有确认进了回收站，才允许改数据库状态。
        _database.UpdateFileStatus(record.Id, FileStatuses.Deleted);

        // Platform 事件：这个文件已经离开磁盘、进了回收站。
        // ⚠️ 只在【确认回收成功之后】发 —— 失败的文件仍然在磁盘上，
        //    发「已删除」会让 Platform 以为文件没了。
        _events.PublishFileDeleted(record.Id, record.FullPath, reason: null, batchId);

        return Record(batchId, item, CleanupItemOutcome.Succeeded, reason: null, fileStatus: FileStatuses.Deleted);
    }

    /// <summary>
    /// 记一行操作日志，并生成这次处理的结果行。
    ///
    /// 成功、失败、跳过都会留下一条 Operations 记录 ——
    /// 这样「这一批到底对哪些文件做过判断、判断结果是什么」是可以事后追溯的。
    /// 只有「因为取消而没轮到」的文件不记（那时候确实什么都还没发生）。
    ///
    /// <see cref="OperationModel.Note"/> 一定会说明白发生了什么：
    /// 成功写「已发送到 Windows 回收站」，失败写「回收站操作失败：…」，
    /// 跳过写「未执行：…」。绝不会出现一条记录让人以为文件被删了其实没有。
    /// </summary>
    private CleanupItemResult Record(
        string batchId,
        CleanupPlanItem item,
        CleanupItemOutcome outcome,
        string? reason,
        string? fileStatus)
    {
        _database.AddOperation(new OperationModel
        {
            BatchId = batchId,
            OperationType = OperationTypes.MoveToRecycleBin,
            OriginalPath = item.FullPath,

            // 回收站里的路径由 Windows 自己决定（$R 随机名 + 卷级 $Recycle.Bin），
            // 程序不预测也不编造，所以这一列留空。
            TargetPath = null,

            FileStatus = fileStatus,
            FileSize = item.FileSize,
            Note = BuildNote(outcome, reason),
        });

        return new CleanupItemResult(
            FileId: item.FileId,
            FullPath: item.FullPath,
            Filename: item.Filename,
            FileSize: item.FileSize,
            FileHash: item.FileHash,
            Outcome: outcome,
            Reason: reason);
    }

    private static string BuildNote(CleanupItemOutcome outcome, string? reason) => outcome switch
    {
        CleanupItemOutcome.Succeeded => "已发送到 Windows 回收站。",
        CleanupItemOutcome.Failed => $"回收站操作失败：{reason}",
        CleanupItemOutcome.Skipped => $"未执行：{reason}",
        _ => "未处理。",
    };

    /// <summary>
    /// 生成批次号：<c>yyyyMMdd-HHmmss-XXXXXX</c>，例如 <c>20260929-143012-A1B2C3</c>。
    ///
    /// 用户点一次「发送到回收站」= 一个批次。
    ///
    /// 【Stage 8 起改为共用 <see cref="BatchId.New"/>】撤销那边也要写批次号，
    /// 两边的格式必须是同一个实现，否则按 BatchId 排序看历史就会错乱。
    /// 行为与原来完全一致。
    /// </summary>
    private static string NewBatchId() => BatchId.New();

    private static FileModel? FindById(IReadOnlyList<FileModel> files, long id)
    {
        foreach (var file in files)
        {
            if (file.Id == id)
            {
                return file;
            }
        }

        return null;
    }
}
