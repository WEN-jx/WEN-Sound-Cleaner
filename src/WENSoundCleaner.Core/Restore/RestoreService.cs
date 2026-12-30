using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// <see cref="IRestoreService"/> 的实现。
///
/// ============================================================
/// 【匹配为什么要同时看三样东西】
/// ============================================================
/// 回收站里的 $I 记录的是「原始路径 + 大小 + 删除时间」。
/// 而数据库里记的是「原始路径 + 大小 + 清理时间」。两边必须一起对，因为：
///
///   同一个路径可以被【清理 → 恢复 → 再清理】，于是回收站里会同时存在
///   好几个指向同一路径的 $I。本机实测：C 盘 116,422 个条目里有 1,799 个
///   路径出现了多次。只看路径的话，会挑中一个历史的、早就没了的条目，
///   然后把「找不到数据」当成「用户清空过回收站」—— 结论完全是错的。
///
/// 所以匹配规则是：
///   1. $I 里的原始路径 == 数据库里的 OriginalPath；
///   2. $I 里的文件大小 == 数据库里的 FileSize；
///   3. $I 里的删除时间和 OperatedTime 最接近，并且落在容差之内。
///
/// 三条都满足才叫「找到了同一个条目」。
///
/// ============================================================
/// 【为什么不整盘扫描回收站】
/// ============================================================
/// 一次撤销只关心【这一批】的文件。所以：
///   · 从 Operations 出发，只取这一批的记录（绝不扫 33 万条 Files）；
///   · 只枚举这一批涉及的卷的回收站目录（通常就一个卷）；
///   · 先用 $I 的 LastWriteTime 做一次时间窗筛选（实测 $I 的 LastWriteTime
///     就等于删除时间），把绝大多数条目挡在「打开并解析」之前；
///   · 万一时间窗把该有的条目筛掉了（例如系统时间被改过），
///     会自动再跑一遍【不带筛选】的完整扫描兜底。
///
/// 结果就是：常见情况下只需要真正解析几十个 $I，
/// 而内存只随「这一批有多少文件」增长，和库里有 3 千行还是 30 万行无关。
/// </summary>
public sealed class RestoreService : IRestoreService
{
    /// <summary>默认每批提交多少个文件。</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>每批最少 / 最多多少个文件。</summary>
    public const int MinBatchSize = 1;

    /// <summary>每批最多多少个文件。</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>
    /// 删除时间和清理时间允许相差多久。
    ///
    /// 实测两者相差在毫秒级（先落盘再写库），5 分钟已经非常宽松。
    /// 放宽不是为了容忍错配，而是为了容忍「系统时间被调整过」这类环境问题；
    /// 真正的把关是「挑最接近的那一个」—— 同路径的多个历史条目里，
    /// 只有真正对应的那个才会落在最近的位置。
    /// </summary>
    public static readonly TimeSpan DefaultMatchTolerance = TimeSpan.FromMinutes(5);

    private const string MetadataSearchPattern = RecycleBinLayout.MetadataPrefix + "*";

    private readonly DatabaseService _database;
    private readonly IRecycleBinParser _parser;
    private readonly IRecycleBinLocator _locator;
    private readonly IRestoreFileMover _mover;
    private readonly IPlatformEventSink _events;
    private readonly OperationGate? _gate;

    private int _batchSize = DefaultBatchSize;

    /// <param name="database">数据库服务。</param>
    /// <param name="parser">$I 解析器（只读）。</param>
    /// <param name="locator">回收站目录定位（生产环境按卷 + 当前用户 SID）。</param>
    /// <param name="mover">
    /// 真正把文件搬回去的能力。生产环境用 <see cref="RestoreFileMover"/>，
    /// 测试里可以换成假的 —— 一个真实文件都不会被动到。
    /// </param>
    /// <param name="events">
    /// Platform 事件出口（可选）。不传 = <see cref="NullPlatformEventSink"/>，
    /// 行为与 V1.0.0 完全一致。
    /// </param>
    /// <param name="gate">可选的操作闸门（生产环境必传）。</param>
    public RestoreService(
        DatabaseService database,
        IRecycleBinParser parser,
        IRecycleBinLocator locator,
        IRestoreFileMover mover,
        IPlatformEventSink? events = null,
        OperationGate? gate = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentNullException.ThrowIfNull(locator);
        ArgumentNullException.ThrowIfNull(mover);

        _database = database;
        _parser = parser;
        _locator = locator;
        _mover = mover;
        _events = events ?? NullPlatformEventSink.Instance;
        _gate = gate;
    }

    /// <inheritdoc />
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>删除时间和清理时间允许相差多久。</summary>
    public TimeSpan MatchTolerance { get; set; } = DefaultMatchTolerance;

    /// <summary>
    /// 单个批次最多装载多少个文件到计划里。
    ///
    /// 超过上限时计划会标记 <see cref="RestorePlan.WasTruncated"/>，
    /// 用户再点一次撤销就能把剩下的恢复完 —— 已经恢复的那些
    /// 不再是「这条路径上最新的成功回收」，会自动从下一轮候选里消失。
    /// </summary>
    public int MaxPlanItems { get; set; } = DatabaseService.MaxUndoFileCount;

    /// <inheritdoc />
    public int BatchSize
    {
        get => _batchSize;
        set => _batchSize = Math.Clamp(value, MinBatchSize, MaxBatchSize);
    }

    // ================================================================
    // 第一步：找可撤销的批次（只读，不碰磁盘）
    // ================================================================

    /// <inheritdoc />
    public Task<IReadOnlyList<RecycleBatchCandidate>> FindUndoableBatchesAsync(
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => _database.GetUndoableRecycleBatches(limit), cancellationToken);

    // ================================================================
    // 第二步：生成撤销计划（只读，会读磁盘但绝不修改）
    // ================================================================

    /// <inheritdoc />
    public Task<RestorePlan> BuildPlanAsync(RestoreRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(() => BuildPlan(request), cancellationToken);
    }

    /// <summary>
    /// 生成撤销计划。
    ///
    /// 本方法只读数据库、只读回收站、只读文件属性，【不会】改动任何东西：
    /// 不写数据库、不移动、不删除、不创建目录。
    /// </summary>
    private RestorePlan BuildPlan(RestoreRequest request)
    {
        var rows = _database.GetUndoableRecycleOperations(request.BatchId, MaxPlanItems);
        var totalUndoable = _database.CountUndoableRecycleOperations(request.BatchId);

        // 这个批次里有没有目录被删除 —— 它决定「没有 Files 记录的文件」算正常还是算异常。
        // 详细理由见 RestorePlan.ContainsDirectoryOperations。
        var containsDirectories = rows.Any(row => row.IsDirectory);

        var pending = new List<Pending>(rows.Count);
        var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------- 1. 先做「不需要碰磁盘」的判断 ----------
        foreach (var row in rows)
        {
            pending.Add(CreatePending(row, claimedPaths, containsDirectories));
        }

        // ---------- 2. 只对还悬着的行去读回收站 ----------
        var unresolved = new List<Pending>();

        foreach (var item in pending)
        {
            if (item.State is null && item.BinFolder is not null)
            {
                unresolved.Add(item);
            }
        }

        if (unresolved.Count > 0)
        {
            foreach (var group in unresolved.GroupBy(item => item.BinFolder!, StringComparer.OrdinalIgnoreCase))
            {
                ScanBinFolder(group.Key, [.. group]);
            }
        }

        // ---------- 3. 收尾：还没定下来的行 ----------
        foreach (var item in pending)
        {
            if (item.State is null)
            {
                Finalize(item);
            }
        }

        var items = new List<RestorePlanItem>(pending.Count);

        foreach (var item in pending)
        {
            items.Add(new RestorePlanItem(
                FileId: item.Row.FileId,
                OriginalPath: item.Row.OriginalPath,
                TargetPath: item.TargetPath,
                Filename: item.Filename,
                FileSize: item.Row.FileSize,
                BatchId: item.Row.BatchId,
                RecycledTime: item.Row.OperatedTime,
                State: item.State!.Value,
                Reason: item.Reason,
                RecycleBinItem: item.BinItem,
                IsDirectory: item.Row.IsDirectory));
        }

        return new RestorePlan(request.BatchId, items, totalUndoable, containsDirectories);
    }

    /// <summary>
    /// 建立一个待判定的行，并做掉所有不需要磁盘的判断。
    /// </summary>
    /// <param name="row">操作记录。</param>
    /// <param name="claimedPaths">本批次里已经认领过的路径（同一个路径只恢复一次）。</param>
    /// <param name="containsDirectories">这个批次里有没有目录被删除。</param>
    private Pending CreatePending(RecycledFileRow row, HashSet<string> claimedPaths, bool containsDirectories)
    {
        var targetPath = row.OriginalPath;
        var pending = new Pending(row, targetPath, SafeFileName(targetPath));

        // 数据库记录本身能不能用
        if (row.FileSize is null)
        {
            pending.Fail(RestorePlanItemState.Invalid, "操作记录里没有文件大小，无法校验，未恢复。");
            return pending;
        }

        if (row.IsDirectory)
        {
            // ---------- 目录 ----------
            // 目录在 Files 表里【永远】没有记录（空目录不是音频，包目录也不是），
            // 所以它的 FileId / FileStatus 必然都是 null。
            // 这里刻意【不】用「FileId 是 null 就不行」去挡它 ——
            // 那会把每一个目录都判成不可恢复，整个目录级撤销就没了。
            // 目录能不能恢复，完全由回收站里的条目决定（下面 ScanBinFolder 那一步）。
        }
        else if (row.FileId is not null
                 && !string.Equals(row.FileStatus, FileStatuses.Deleted, StringComparison.Ordinal))
        {
            // ---------- 文件，而且数据库里还有这条记录 ----------
            // 那它必须【还是】DELETED。否则说明这期间它已经被恢复过、
            // 或者被别的流程改过 —— 那就不能再来一次。
            pending.Fail(
                RestorePlanItemState.Invalid,
                $"文件记录现在的状态是 {row.FileStatus}，不是已删除，未恢复。");
            return pending;
        }
        else if (row.FileId is null && !containsDirectories)
        {
            // ---------- 文件，记录没了，而且这不是一次整目录删除 ----------
            // 只删文件的批次里出现「记录没了」，说明记录被别的东西删掉了
            // （例如用户删掉了那个音频库，外键级联带走了它）。
            // 这种情况下不恢复 —— 恢复了也没有记录可以改状态，
            // 数据库和磁盘会对不上。这是 Stage 8 就定下的规则，Stage 9 不动它。
            pending.Fail(RestorePlanItemState.Invalid, "文件记录已经不存在，未恢复。");
            return pending;
        }

        // 剩下的情况就是：文件，没有 Files 记录，而且这是一次【整目录删除】。
        // 那很正常 —— 音效包里的封面图、说明文档从来就没进过 Files 表。
        // 它们必须跟着包一起恢复回来，否则包就残了（需求 §6）。

        // 路径本身能不能用
        if (!Path.IsPathFullyQualified(targetPath))
        {
            pending.Fail(RestorePlanItemState.Invalid, "原始路径不是绝对路径，未恢复。");
            return pending;
        }

        var binFolder = _locator.TryGetRecycleBinFolder(targetPath);

        if (binFolder is null)
        {
            pending.Fail(
                RestorePlanItemState.Invalid,
                "不支持的路径类型（网络位置没有回收站），未恢复。");
            return pending;
        }

        // 同一个路径在本批次里出现了多次（例如同一个路径被两个音频库各记了一份）。
        // 物理上只有一个文件，所以只恢复一次，其余如实标出来。
        if (!claimedPaths.Add(targetPath))
        {
            pending.Fail(RestorePlanItemState.Invalid, "同一个原始路径在本批次里出现了多次，只恢复一次。");
            return pending;
        }

        pending.BinFolder = binFolder;
        return pending;
    }

    // ================================================================
    // 扫描回收站目录，给悬着的行找配对
    // ================================================================

    private void ScanBinFolder(string binFolder, List<Pending> items)
    {
        var windowStart = items.Min(item => item.Row.OperatedTime) - MatchTolerance;
        var windowEnd = items.Max(item => item.Row.OperatedTime) + MatchTolerance;

        var byPath = new Dictionary<string, List<Pending>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (!byPath.TryGetValue(item.Row.OriginalPath, out var list))
            {
                list = [];
                byPath[item.Row.OriginalPath] = list;
            }

            list.Add(item);
        }

        var skippedByTimeFilter = 0;
        var folderUnavailable = false;

        // 两遍：第一遍带时间窗筛选（快），第二遍不带（准）。
        // 只有在「确实有时间窗跳过的东西」且「还有行没配上」时才值得跑第二遍。
        for (var pass = 0; pass < 2; pass++)
        {
            var useTimeFilter = pass == 0;

            try
            {
                foreach (var metadataPath in Directory.EnumerateFiles(binFolder, MetadataSearchPattern))
                {
                    if (useTimeFilter)
                    {
                        DateTime lastWrite;

                        try
                        {
                            lastWrite = File.GetLastWriteTime(metadataPath);
                        }
                        catch (Exception)
                        {
                            // 单个文件读不到属性，跳过它就好，不影响别人。
                            continue;
                        }

                        // 实测 $I 的 LastWriteTime 就等于删除时间，所以这一条能挡掉绝大多数条目，
                        // 省下「打开 + 读 + 解析」的开销。
                        if (lastWrite < windowStart || lastWrite > windowEnd)
                        {
                            skippedByTimeFilter++;
                            continue;
                        }
                    }

                    var parsed = _parser.TryParse(metadataPath);

                    if (!parsed.Succeeded)
                    {
                        continue;
                    }

                    MatchCandidate(parsed.Item!, byPath);
                }
            }
            catch (Exception)
            {
                // 目录不存在、没权限、枚举中途失败 —— 都当成「这里找不到东西」。
                folderUnavailable = true;
            }

            if (pass == 0)
            {
                var stillMissing = false;

                foreach (var item in items)
                {
                    if (item.SizedCandidate is null && item.AnyCandidate is null)
                    {
                        stillMissing = true;
                        break;
                    }
                }

                if (!stillMissing || skippedByTimeFilter == 0)
                {
                    break;
                }
            }
        }

        foreach (var item in items)
        {
            item.BinFolderUnavailable = folderUnavailable;
            Settle(item);
        }
    }

    private static void MatchCandidate(RecycleBinItem candidate, Dictionary<string, List<Pending>> byPath)
    {
        if (!byPath.TryGetValue(candidate.OriginalPath, out var candidates))
        {
            return;
        }

        foreach (var item in candidates)
        {
            var delta = (item.Row.OperatedTime - candidate.DeletedTime).Duration();

            // 「大小也对得上」的候选优先 —— 同路径的多个历史条目里，
            // 只有真正对应的那一个的大小会和数据库记录一致。
            if (item.Row.FileSize == candidate.FileSize && delta < item.SizedDelta)
            {
                item.SizedCandidate = candidate;
                item.SizedDelta = delta;
            }

            if (delta < item.AnyDelta)
            {
                item.AnyCandidate = candidate;
                item.AnyDelta = delta;
            }
        }
    }

    /// <summary>
    /// 根据扫到的候选，决定这一行的状态。
    /// 只有「大小对得上 + 时间在容差内」才进一步看磁盘上的真实情况。
    /// </summary>
    private void Settle(Pending item)
    {
        if (item.SizedCandidate is not null && item.SizedDelta <= MatchTolerance)
        {
            EvaluateOnDisk(item, item.SizedCandidate);
            return;
        }

        if (item.AnyCandidate is not null)
        {
            // 找到了这个路径的条目，但和记录对不上 —— 可能是别的历史删除，
            // 也可能是元数据被改过。无论哪种，都不动它。
            var reason = item.Row.FileSize != item.AnyCandidate.FileSize
                ? $"回收站里有这个路径的条目，但大小对不上（回收站 {item.AnyCandidate.FileSize}，记录 {item.Row.FileSize}），未恢复。"
                : $"回收站里有这个路径的条目，但时间差 {item.AnyDelta.TotalMinutes:F1} 分钟，超出了容差，未恢复。";

            item.Fail(RestorePlanItemState.Mismatch, reason);
            item.BinItem = item.AnyCandidate;
        }
    }

    /// <summary>
    /// 配对上了之后再确认磁盘上的实际情况：目标被占没有、$R 在不在、大小一致不一致。
    ///
    /// ============================================================
    /// 【文件和目录走的校验不一样，而且必须不一样】
    /// ============================================================
    /// 文件：$R 必须是一个【文件】，而且它的大小必须和 $I 里记的一致 ——
    ///       大小是「这份数据还是当初那一份」的唯一证据（故意不重算 Hash）。
    ///
    /// 目录：$R 必须是一个【目录】。大小【不比】：目录条目的 $I 里大小恒为 0
    ///       （实测），而且空目录本来就没有内容可比。
    ///       它的「还是当初那一条」由 $I 本身保证（路径 + 时间 + 卷都对上了）。
    ///
    /// ⚠️ 两者的类型必须和记录里的 <see cref="RestorePlanItem.IsDirectory"/> 对上。
    /// 对不上说明元数据被改过或者配错了条目 —— 那种情况一律不猜、不动手。
    /// </summary>
    private static void EvaluateOnDisk(Pending item, RecycleBinItem binItem)
    {
        item.BinItem = binItem;

        // 1. 目标位置优先：原位置已经有东西就一律不碰，
        //    不管回收站里那一份看起来多正确。
        if (Exists(item.TargetPath))
        {
            item.Fail(RestorePlanItemState.DestinationExists, "原位置已经有同名文件，未覆盖。");
            return;
        }

        var dataIsDirectory = Directory.Exists(binItem.DataPath);

        // 2. 目录：$R 必须是一个目录
        if (item.IsDirectory)
        {
            if (!dataIsDirectory)
            {
                item.Fail(
                    RestorePlanItemState.MissingFromRecycleBin,
                    "回收站里已经找不到这个目录的条目（可能已经被清空或手动恢复过）。");
                return;
            }

            // 目录没有大小可比，到这里就足够了。
            item.Succeed();
            return;
        }

        // 3. 文件：$R 必须是一个文件
        if (dataIsDirectory)
        {
            item.Fail(
                RestorePlanItemState.Invalid,
                "回收站里这一条是目录，但记录说是文件，两边对不上，未恢复。");
            return;
        }

        if (!File.Exists(binItem.DataPath))
        {
            item.Fail(
                RestorePlanItemState.MissingFromRecycleBin,
                "回收站里只剩元数据、没有数据文件（可能已经被手动恢复或清空过）。");
            return;
        }

        // 4. 数据文件的大小必须和 $I 里记的一致
        long actualSize;

        try
        {
            actualSize = new FileInfo(binItem.DataPath).Length;
        }
        catch (Exception exception)
        {
            item.Fail(RestorePlanItemState.Invalid, $"读不到回收站里的数据文件：{exception.GetType().Name}。");
            return;
        }

        if (actualSize != binItem.FileSize)
        {
            item.Fail(
                RestorePlanItemState.Mismatch,
                $"回收站里的数据文件大小（{actualSize}）和元数据（{binItem.FileSize}）不一致，未恢复。");
            return;
        }

        item.Succeed();
    }

    /// <summary>没有配对到任何条目时的收尾。</summary>
    private static void Finalize(Pending item)
    {
        if (Exists(item.TargetPath))
        {
            item.Fail(
                RestorePlanItemState.DestinationExists,
                "原位置已经有同名文件（可能已经被手动恢复过），未覆盖。");
            return;
        }

        if (item.BinFolderUnavailable)
        {
            item.Fail(RestorePlanItemState.MissingFromRecycleBin, "读不到回收站目录，无法确认条目是否还在。");
            return;
        }

        item.Fail(
            RestorePlanItemState.MissingFromRecycleBin,
            "回收站里已经找不到这个条目（可能已被清空）。");
    }

    // ================================================================
    // 第三步：执行（唯一会动文件的阶段）
    // ================================================================

    /// <inheritdoc />
    public Task<RestoreResult> ExecuteAsync(
        RestorePlan plan,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // 故意传 CancellationToken.None：取消由我们自己在循环里处理，
        // 这样调用方一定拿得到那份部分结果。（和清理的做法一致。）
        return Task.Run(() => Execute(plan, progress, cancellationToken), CancellationToken.None);
    }

    private RestoreResult Execute(
        RestorePlan plan,
        IProgress<RestoreProgress>? progress,
        CancellationToken cancellationToken)
    {
        var batchId = BatchId.New();
        var items = OrderForExecution(plan);

        using var gateLease = _gate?.TryEnter(OperationGate.ScopeRestore);
        if (_gate is not null && gateLease is null)
        {
            var rejected = items
                .Select(item => new RestoreItemResult(
                    FileId: item.FileId,
                    OriginalPath: item.OriginalPath,
                    Filename: item.Filename,
                    FileSize: item.FileSize ?? 0,
                    Outcome: RestoreItemOutcome.NotProcessed,
                    Reason: $"另一个文件操作正在进行中（{_gate.CurrentOperation}），本次恢复未开始。",
                    CreatedDirectory: false))
                .ToList();
            return new RestoreResult(batchId, cancelled: false, rejected);
        }

        var results = new List<RestoreItemResult>(items.Count);
        var restored = 0;
        var failed = 0;
        var skipped = 0;
        var processed = 0;
        var lastReportUtc = DateTime.MinValue;

        var index = 0;

        // 取消之后【不再处理任何文件】。已经恢复的那些保持恢复状态。
        while (index < items.Count && !cancellationToken.IsCancellationRequested)
        {
            var batchCount = Math.Min(_batchSize, items.Count - index);
            var doneInBatch = 0;

            // 一批一个事务。文件操作在事务外面发生，写库在事务里面，
            // 所以「崩溃最多丢掉最后一批的记录」，而不是丢掉整次撤销的记录。
            using (_database.BeginBatch())
            {
                for (var offset = 0; offset < batchCount; offset++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var item = items[index + offset];
                    var result = ProcessOne(batchId, item, plan.ContainsDirectoryOperations);

                    results.Add(result);
                    doneInBatch++;

                    switch (result.Outcome)
                    {
                        case RestoreItemOutcome.Restored:
                            restored++;
                            break;

                        case RestoreItemOutcome.Failed:
                            failed++;
                            break;

                        default:
                            skipped++;
                            break;
                    }

                    processed++;
                    ReportProgress(item.OriginalPath, force: false);
                }
            }

            index += doneInBatch;
        }

        var cancelled = index < items.Count;

        if (cancelled)
        {
            for (var rest = index; rest < items.Count; rest++)
            {
                results.Add(new RestoreItemResult(
                    FileId: items[rest].FileId,
                    OriginalPath: items[rest].OriginalPath,
                    Filename: items[rest].Filename,
                    FileSize: items[rest].FileSize ?? 0,
                    Outcome: RestoreItemOutcome.NotProcessed,
                    Reason: "已取消，未处理。",
                    CreatedDirectory: false));
            }
        }

        ReportProgress(null, force: true);

        return new RestoreResult(batchId, cancelled, results);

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

            progress.Report(new RestoreProgress(
                Processed: processed,
                Restored: restored,
                Failed: failed,
                Skipped: skipped,
                Total: items.Count,
                CurrentFile: currentFile));
        }
    }

    /// <summary>
    /// 恢复一个文件。
    ///
    /// 顺序不能变：先重新校验，再动文件，最后按【真实结果】写库。
    /// 尤其是「先把状态改成 ACTIVE 再去搬文件」这种写法在本项目里绝对禁止 ——
    /// 中间崩溃会让数据库宣称一个其实还在回收站里的文件已经恢复了。
    /// </summary>
    /// <param name="batchId">这一批的批次号。</param>
    /// <param name="item">计划里的一行。</param>
    /// <param name="allowMissingFileRecord">
    /// 允许「文件在 Files 表里没有记录」——
    /// 只在【整目录删除】的批次里为 true（随包一起删掉的封面图、说明文档等）。
    /// 详见 <see cref="RestorePlan.ContainsDirectoryOperations"/>。
    /// </param>
    private RestoreItemResult ProcessOne(string batchId, RestorePlanItem item, bool allowMissingFileRecord)
    {
        // ---------- 1. 用 Id 重新读一次记录 ----------
        // 计划是几十秒前生成的，这期间数据库可能已经变了。
        //
        // ⚠️ 只有【有 FileId】才去读。目录、以及随音效包一起删除的非音频文件
        // 在 Files 表里根本没有记录，这是正常的 —— 它们没有状态可改，
        // 能不能恢复完全由回收站里的条目决定，所以这里继续往下走。
        FileModel? record = null;

        if (item.FileId is not null)
        {
            record = _database.GetFileById(item.FileId.Value);

            if (record is null && !allowMissingFileRecord)
            {
                // 计划生成之后记录被删掉了（例如用户删掉了那个音频库，
                // 外键级联把记录带走了）。
                // 只删文件的批次里，这说明数据库和磁盘已经对不上，
                // 恢复一个没有记录的文件只会让它们更对不上 —— 所以不恢复。
                // （Stage 8 定下的规则，Stage 9 不动它。）
                return Record(
                    batchId, item, RestoreItemOutcome.Skipped, "文件记录已经不存在，未恢复。", fileStatus: null);
            }

            if (record is not null
                && !string.Equals(record.Status, FileStatuses.Deleted, StringComparison.Ordinal))
            {
                // 计划生成之后它的状态被改过了（可能已经被恢复过）。
                return Record(
                    batchId,
                    item,
                    RestoreItemOutcome.Skipped,
                    $"文件状态已经变成 {record.Status}，未恢复。",
                    record.Status);
            }
        }

        // ---------- 2. 恢复前重新确认 $I 和 $R 都还在 ----------
        var binItem = item.RecycleBinItem;

        if (binItem is null)
        {
            return Record(batchId, item, RestoreItemOutcome.Failed, "计划里没有回收站条目，未恢复。", record?.Status);
        }

        if (!File.Exists(binItem.MetadataPath))
        {
            return Record(
                batchId, item, RestoreItemOutcome.Failed, "回收站元数据文件已经不在了，未恢复。", record?.Status);
        }

        if (item.IsDirectory)
        {
            // 目录：$R 必须还是一个目录。
            if (!Directory.Exists(binItem.DataPath))
            {
                return Record(
                    batchId, item, RestoreItemOutcome.Failed, "回收站里的目录已经不在了，未恢复。", record?.Status);
            }
        }
        else if (!File.Exists(binItem.DataPath))
        {
            return Record(
                batchId, item, RestoreItemOutcome.Failed, "回收站里的数据文件已经不在了，未恢复。", record?.Status);
        }

        // ---------- 3. 目标位置必须还是空的 ----------
        if (Exists(item.TargetPath))
        {
            return Record(batchId, item, RestoreItemOutcome.Skipped, "原位置已经有同名文件，未覆盖。", record?.Status);
        }

        // ---------- 4. 真正的动作：搬回去 ----------
        // 文件搬文件，目录搬目录 —— 由 <see cref="RestoreFileMover"/> 按 $R 的真实类型决定。
        var move = _mover.Move(binItem.DataPath, item.TargetPath);

        if (!move.Succeeded)
        {
            // 失败的东西【保持真实状态】，绝不标成 ACTIVE。
            var reason = string.IsNullOrWhiteSpace(move.FailureMessage)
                ? RestoreMoveResult.Describe(move.FailureKind)
                : move.FailureMessage;

            return Record(batchId, item, RestoreItemOutcome.Failed, reason, record?.Status, move.CreatedDirectory);
        }

        // ---------- 5. 后置校验 ----------
        if (item.IsDirectory)
        {
            // 目录：只要它真的在原位置出现了就算成功。
            // 故意不比对大小 —— 空目录没有大小，$I 里记的恒为 0。
            if (!Directory.Exists(item.TargetPath))
            {
                return Record(
                    batchId,
                    item,
                    RestoreItemOutcome.Failed,
                    "移动之后目标位置仍然没有这个目录，未改动数据库状态。",
                    record?.Status,
                    move.CreatedDirectory);
            }

            return Record(
                batchId, item, RestoreItemOutcome.Restored, reason: null,
                fileStatus: FileStatuses.Active, createdDirectory: move.CreatedDirectory);
        }

        if (!File.Exists(item.TargetPath))
        {
            return Record(
                batchId,
                item,
                RestoreItemOutcome.Failed,
                "移动之后目标位置仍然没有这个文件，未改动数据库状态。",
                record?.Status,
                move.CreatedDirectory);
        }

        long actualSize;

        try
        {
            actualSize = new FileInfo(item.TargetPath).Length;
        }
        catch (Exception exception)
        {
            return Record(
                batchId,
                item,
                RestoreItemOutcome.Failed,
                $"恢复之后读不到目标文件：{exception.GetType().Name}，未改动数据库状态。",
                record?.Status,
                move.CreatedDirectory);
        }

        // 故意不重新算 Hash：恢复只比对大小。
        // 重算 SHA-256 会把整批撤销变成一次全量 Hash，那是扫描 / Hash 任务的事。
        //
        // ⚠️ 只有【有记录】才比大小。
        // 目录、以及随音效包一起删除的非音频文件（封面图、说明文档）
        // 在 Files 表里根本没有记录，没有可比的对象 —— 拿 null 去比
        // 会让每一个这样的文件都被判成「大小对不上」而报失败，
        // 尽管它已经好好地回到原位置了。
        // 那是「报告说失败、其实成功了」这一类最坏的结果：
        // 用户会以为包没恢复，实际上包已经回来了。
        if (record is not null && actualSize != record.FileSize)
        {
            return Record(
                batchId,
                item,
                RestoreItemOutcome.Failed,
                $"文件已经回到原位置，但大小（{actualSize}）和记录（{record.FileSize}）不一致，未改动数据库状态。",
                record.Status,
                move.CreatedDirectory);
        }

        // ---------- 6. 只有确认东西真的回来了，才允许改数据库状态 ----------
        // 有 Files 记录才改；目录和非音频文件本来就没有记录可改。
        if (record is not null)
        {
            _database.UpdateFileStatus(record.Id, FileStatuses.Active);

            // Platform 事件：这个文件已经回到磁盘上、重新可用。
            // ⚠️ 只在【确认文件真的回来了】之后发；恢复失败的仍然在回收站里。
            //    身份沿用同一条 Files 记录 ⇒ Asset ID 天然不变。
            _events.PublishFileRestored(record.Id, item.TargetPath, batchId);
        }

        return Record(
            batchId, item, RestoreItemOutcome.Restored, reason: null,
            fileStatus: FileStatuses.Active, createdDirectory: move.CreatedDirectory);
    }

    /// <summary>
    /// 记一行操作日志，并生成这次处理的结果行。
    ///
    /// 和清理那一边一致：恢复成功、失败、跳过都会留下一条 Operations 记录，
    /// 这样「这一批到底对哪些文件做过判断、判断结果是什么」可以事后追溯。
    /// 只有「因为取消而没轮到」的文件不记。
    ///
    /// <see cref="OperationModel.OriginalPath"/> 写【回收前的原始路径】，
    /// <see cref="OperationModel.TargetPath"/> 写【实际恢复到的目标路径】。
    /// 本阶段两者永远相等，但仍然分开写 —— 这样以后支持「恢复到别的目录」时
    /// 历史记录的含义不会变。
    ///
    /// 【一条重要的副作用】失败和跳过也会写 RESTORE 行，但它们【不会】把
    /// 这个批次永久踢出可撤销候选：候选查询只认「更新的【成功】回收」。
    /// 所以文件被占用之类的临时问题解决之后，用户可以直接再撤一次。
    /// </summary>
    private RestoreItemResult Record(
        string batchId,
        RestorePlanItem item,
        RestoreItemOutcome outcome,
        string? reason,
        string? fileStatus,
        bool createdDirectory = false)
    {
        _database.AddOperation(new OperationModel
        {
            BatchId = batchId,
            OperationType = OperationTypes.Restore,
            OriginalPath = item.OriginalPath,
            TargetPath = item.TargetPath,
            FileStatus = fileStatus,
            FileSize = item.FileSize,
            Note = BuildNote(outcome, reason, createdDirectory, item.IsDirectory),
        });

        return new RestoreItemResult(
            FileId: item.FileId,
            OriginalPath: item.OriginalPath,
            Filename: item.Filename,
            FileSize: item.FileSize ?? 0,
            Outcome: outcome,
            Reason: reason,
            CreatedDirectory: createdDirectory);
    }

    private static string BuildNote(
        RestoreItemOutcome outcome,
        string? reason,
        bool createdDirectory,
        bool isDirectory)
    {
        if (outcome != RestoreItemOutcome.Restored)
        {
            return outcome switch
            {
                RestoreItemOutcome.Failed => $"恢复失败：{reason}",
                RestoreItemOutcome.Skipped => $"未执行：{reason}",
                _ => "未处理。",
            };
        }

        var what = isDirectory ? "目录" : "文件";

        return createdDirectory
            ? $"已从 Windows 回收站把{what}恢复到原位置（补建了缺失的父目录）。"
            : $"已从 Windows 回收站把{what}恢复到原位置。";
    }

    /// <summary>
    /// 决定执行顺序：<b>目录在前（父目录在前），文件在后</b>。
    ///
    /// ============================================================
    /// 【为什么必须这样排 —— 不排会「看起来恢复了、其实报了一堆跳过」】
    /// ============================================================
    /// 操作记录是按「先所有文件、再目录（从最深的开始）」的顺序写进去的，
    /// 而撤销是按记录顺序执行的。如果照着这个顺序恢复：
    ///
    ///   · 先恢复 <c>Pack\Sub\C.wav</c> —— 它的父目录 <c>Pack\Sub</c> 不存在，
    ///     于是 <see cref="RestoreFileMover"/> 会【顺手把父目录补建出来】；
    ///   · 再恢复目录 <c>Pack\Sub</c> —— 它已经在了，于是被判成
    ///     <see cref="RestorePlanItemState.DestinationExists"/>「原位置已经有同名文件」而【跳过】。
    ///
    /// 结果磁盘上的树其实是完整的，但报给用户的是「2 个目录被跳过」，
    /// 而且那两条目录的 <c>$I/$R</c> 永远留在回收站里没人认领 ——
    /// 用户会在回收站里看到几个「明明已经撤销了」的空目录条目。
    ///
    /// 把目录排在前面、并且父目录排在子目录前面，这两个问题一起消失：
    /// 目录先被搬回原位，文件再搬进已经存在的目录里，每个条目都被消费掉，
    /// 报出来的结果也和真实发生的事一致。
    ///
    /// ============================================================
    /// 【只对「含目录的批次」生效】
    /// ============================================================
    /// 只删文件的批次（Stage 7 的重复清理）里一个目录行都没有，
    /// 排序结果和原来完全一样 —— 所以 Stage 1～8 的行为一个字节都没变。
    /// 这不是巧合，是刻意的：新行为只在新场景下生效。
    /// </summary>
    private static IReadOnlyList<RestorePlanItem> OrderForExecution(RestorePlan plan)
    {
        var ready = plan.ReadyItems;

        if (!plan.ContainsDirectoryOperations)
        {
            return ready;
        }

        var ordered = new List<RestorePlanItem>(ready.Count);

        // 目录按深度从浅到深。父目录一定比子目录浅，所以「浅的在前」
        // 就等于「父目录一定先于子目录被恢复」。
        // OrderBy 是稳定排序，同深度的目录保持原来的先后。
        ordered.AddRange(ready
            .Where(item => item.IsDirectory)
            .OrderBy(item => Depth(item.TargetPath)));

        ordered.AddRange(ready.Where(item => !item.IsDirectory));

        return ordered;
    }

    /// <summary>路径深度（分隔符个数）。只用于排序，不要求精确。</summary>
    private static int Depth(string path) =>
        string.IsNullOrEmpty(path) ? 0 : path.Count(PathHelper.IsSeparator);

    /// <summary>文件或目录存在都算「被占」。</summary>
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// 取文件名。路径本身不合法时不能让它把整批撤销炸掉 ——
    /// 名字只是给界面看的，取不到就原样返回路径。
    /// </summary>
    private static string SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            return string.IsNullOrEmpty(name) ? path : name;
        }
        catch (Exception)
        {
            return path;
        }
    }

    /// <summary>计划生成过程中的可变行。只有 <see cref="RestoreService"/> 内部用。</summary>
    private sealed class Pending(RecycledFileRow row, string targetPath, string filename)
    {
        public RecycledFileRow Row { get; } = row;

        public string TargetPath { get; } = targetPath;

        public string Filename { get; } = filename;

        /// <summary>这一条当初被删的是一个目录（不是文件）。</summary>
        public bool IsDirectory => Row.IsDirectory;

        public string? BinFolder { get; set; }

        public bool BinFolderUnavailable { get; set; }

        public RestorePlanItemState? State { get; private set; }

        public string? Reason { get; private set; }

        public RecycleBinItem? BinItem { get; set; }

        /// <summary>「大小也对得上」的候选，以及它的时间差。</summary>
        public RecycleBinItem? SizedCandidate { get; set; }

        public TimeSpan SizedDelta { get; set; } = TimeSpan.MaxValue;

        /// <summary>任意候选里最接近的那个（用来在大小对不上时说清楚原因）。</summary>
        public RecycleBinItem? AnyCandidate { get; set; }

        public TimeSpan AnyDelta { get; set; } = TimeSpan.MaxValue;

        public void Succeed()
        {
            State = RestorePlanItemState.Ready;
            Reason = null;
        }

        public void Fail(RestorePlanItemState state, string reason)
        {
            State = state;
            Reason = reason;
        }
    }
}
