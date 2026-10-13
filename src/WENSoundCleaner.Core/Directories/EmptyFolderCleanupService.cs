using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 空文件夹清理。
///
/// ============================================================
/// 【它和音频扫描 / Hash / 重复清理【完全无关】】
/// ============================================================
/// 这个接口不认识 <c>Files</c> 表里的音频，不需要 Hash，
/// 也不参与任何重复判断。它只回答一个问题：
///   「用户勾选的这几个空目录，能不能安全地送进回收站？」
///
/// 这一点是刻意的。把两件事混在一起，用户就永远说不清
/// 「我点这一下到底会不会动我的音频文件」。
/// </summary>
public interface IEmptyFolderCleanupService
{
    /// <summary>
    /// 清理用户勾选的空文件夹。
    ///
    /// 不抛异常：每个目录的结果都在返回值的 <see cref="EmptyFolderCleanupResult.Items"/> 里。
    /// </summary>
    Task<EmptyFolderCleanupResult> ExecuteAsync(
        EmptyFolderCleanupRequest request,
        IProgress<EmptyFolderCleanupProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IEmptyFolderCleanupService"/> 的实现。
///
/// ============================================================
/// 【清理之前必须重新确认「它现在还是空的」】
/// ============================================================
/// 扫描和清理之间可能隔了很久。用户扫完去倒了杯水，回来点清理 ——
/// 这期间完全可能有人（或某个程序）往那个目录里放了个文件。
///
/// 而回收站的目录删除是【递归】的：不重新确认的话，
/// 那个新放进来的文件会被一起带走，而它从来没出现在用户的勾选列表里。
/// 所以「空目录检查」不是防御性编程，它是这个功能里唯一的安全闸。
///
/// ============================================================
/// 【为什么从最深的目录开始】
/// ============================================================
/// 一个目录必须为空才能安全删除。如果列表里同时有 A 和 A\B
/// （用户手动拼出来的、或者上一轮留下的旧列表），
/// 先删 A 会失败（里面还有 B），先删 B 则两个都能成功。
/// 所以按路径深度从深到浅排。
/// </summary>
public sealed class EmptyFolderCleanupService : IEmptyFolderCleanupService
{
    /// <summary>默认每批提交多少个目录。</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>每批最多多少个目录。</summary>
    public const int MaxBatchSize = 1000;

    private readonly DatabaseService _database;
    private readonly IDirectoryRecycleBinService _directoryRecycleBin;
    private readonly OperationGate _gate;

    private int _batchSize = DefaultBatchSize;

    /// <param name="database">数据库服务。</param>
    /// <param name="directoryRecycleBin">把目录送进回收站的能力。</param>
    /// <param name="gate">
    /// 操作闸门（R1）：清理空文件夹会删目录 + 写库，绝不能和扫描 / 移动 /
    /// Hash / 清理 / 合并 / 补读同时跑。
    ///
    /// ⚠️ 【不给默认值】：谁忘了把它传进来，谁就没有互斥保护。
    /// </param>
    public EmptyFolderCleanupService(
        DatabaseService database,
        IDirectoryRecycleBinService directoryRecycleBin,
        OperationGate gate)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(directoryRecycleBin);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _directoryRecycleBin = directoryRecycleBin;
        _gate = gate;
    }

    /// <summary>进度上报的最小间隔。</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>每批提交多少个目录。</summary>
    public int BatchSize
    {
        get => _batchSize;
        set => _batchSize = Math.Clamp(value, 1, MaxBatchSize);
    }

    /// <inheritdoc />
    public Task<EmptyFolderCleanupResult> ExecuteAsync(
        EmptyFolderCleanupRequest request,
        IProgress<EmptyFolderCleanupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 和别处一致：故意传 None，取消由我们在循环里处理，
        // 保证调用方拿到的是【部分结果】而不是一个异常。
        return Task.Run(() => Execute(request, progress, cancellationToken), CancellationToken.None);
    }

    private EmptyFolderCleanupResult Execute(
        EmptyFolderCleanupRequest request,
        IProgress<EmptyFolderCleanupProgress>? progress,
        CancellationToken cancellationToken)
    {
        var batchId = BatchId.New();

        // ---------- 操作闸门（R1） ----------
        // 拿不到闸门就【一个目录都不动】，如实返回「本次清理未开始」。
        using var gateLease = _gate.TryEnter(OperationGate.ScopeEmptyFolderCleanup);

        if (gateLease is null)
        {
            return EmptyFolderCleanupResult.Rejected(
                request,
                batchId,
                $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                + "本次清理未开始，磁盘和数据库都没有被改动。");
        }

        // 从最深的开始 —— 见类注释。
        var ordered = request.Folders
            .OrderByDescending(folder => Depth(folder.FullPath))
            .ThenBy(folder => folder.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<EmptyFolderCleanupItemResult>(ordered.Count);
        var newlyEmpty = new List<EmptyFolder>();

        // 已经作为「新变空的父目录」报过的，不要重复报。
        var reportedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var deleted = 0;
        var failed = 0;
        var skipped = 0;
        var processed = 0;
        var lastReportUtc = DateTime.MinValue;
        var cancelled = false;

        var index = 0;

        while (index < ordered.Count && !cancellationToken.IsCancellationRequested)
        {
            var count = Math.Min(_batchSize, ordered.Count - index);
            var doneInBatch = 0;

            // 一批一个事务。目录操作在事务外面发生，写库在事务里面。
            using (_database.BeginBatch())
            {
                for (var offset = 0; offset < count; offset++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var folder = ordered[index + offset];
                    var result = ProcessOne(batchId, folder, request.ScanRoot);

                    results.Add(result);
                    doneInBatch++;
                    processed++;

                    switch (result.Outcome)
                    {
                        case EmptyFolderCleanupOutcome.Deleted:
                            deleted++;
                            CollectNewlyEmptyParent(folder.FullPath, request.ScanRoot, newlyEmpty, reportedParents);
                            break;

                        case EmptyFolderCleanupOutcome.Failed:
                            failed++;
                            break;

                        default:
                            skipped++;
                            break;
                    }

                    ReportProgress(folder.FullPath, force: false);
                }
            }

            index += doneInBatch;
        }

        if (index < ordered.Count)
        {
            cancelled = true;

            for (var rest = index; rest < ordered.Count; rest++)
            {
                results.Add(new EmptyFolderCleanupItemResult(
                    ordered[rest].FullPath,
                    ordered[rest].Name,
                    EmptyFolderCleanupOutcome.Skipped,
                    "已取消，未处理。"));
            }
        }

        ReportProgress(null, force: true);

        return new EmptyFolderCleanupResult(batchId, cancelled, results, newlyEmpty);

        // ------------------------------------------------------------
        // 局部函数
        // ------------------------------------------------------------
        void ReportProgress(string? current, bool force)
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

            progress.Report(new EmptyFolderCleanupProgress(
                Processed: processed,
                Deleted: deleted,
                Failed: failed,
                Skipped: skipped,
                Total: ordered.Count,
                CurrentPath: current));
        }
    }

    /// <summary>
    /// 清理一个空目录。
    ///
    /// 顺序不能变：先重新校验，再动目录，最后按【真实结果】写库。
    /// </summary>
    private EmptyFolderCleanupItemResult ProcessOne(
        string batchId,
        EmptyFolder folder,
        string scanRoot)
    {
        var path = folder.FullPath;

        // ---------- 1. 根目录保护（每一次都重新判，不信任扫描时的结论） ----------
        // 扫描时挡过一次，这里再挡一次是刻意的：列表可能来自上一轮的扫描，
        // 也可能被别处拼出来。真正动手的地方必须自己把关。
        if (EmptyFolderGuard.IsProtected(path, scanRoot))
        {
            var reason = EmptyFolderGuard.IsDriveRoot(path)
                ? "这是盘符根目录，绝不允许删除。"
                : "这是本次扫描的根目录本身，绝不允许删除。";

            Record(batchId, path, fileStatus: null, note: $"未执行：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Skipped, reason);
        }

        // ---------- 2. 目录还在不在 ----------
        if (!Directory.Exists(path))
        {
            const string reason = "目录已经不存在了。";

            Record(batchId, path, fileStatus: null, note: $"未执行：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Skipped, reason);
        }

        // ---------- 3. 现在还是空的吗（这一条是唯一的安全闸） ----------
        bool hasContent;

        try
        {
            hasContent = Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception exception)
        {
            var reason = FileSystemProbe.Describe(exception);

            Record(batchId, path, fileStatus: null, note: $"未执行：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Failed, reason);
        }

        if (hasContent)
        {
            const string reason = "目录里已经有了内容（扫描之后被放进了东西），未执行清理。";

            Record(batchId, path, fileStatus: null, note: $"未执行：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Skipped, reason);
        }

        // ---------- 4. 真正的动作 ----------
        var recycle = _directoryRecycleBin.SendDirectoryToRecycleBin(path);

        if (!recycle.Succeeded)
        {
            var reason = string.IsNullOrWhiteSpace(recycle.FailureMessage)
                ? RecycleBinResult.Describe(recycle.FailureKind)
                : recycle.FailureMessage;

            // 失败的目录【保持真实状态】：写 null，绝不写 DELETED。
            Record(batchId, path, fileStatus: null, note: $"清理失败：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Failed, reason);
        }

        // ---------- 5. 后置条件 ----------
        if (Directory.Exists(path))
        {
            const string reason = "回收站操作之后目录仍在原处。";

            Record(batchId, path, fileStatus: null, note: $"清理失败：{reason}");

            return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Failed, reason);
        }

        // ---------- 6. 只有确认进了回收站，才允许写 DELETED ----------
        Record(batchId, path, fileStatus: FileStatuses.Deleted, note: "空文件夹已发送到 Windows 回收站。");

        return new EmptyFolderCleanupItemResult(path, folder.Name, EmptyFolderCleanupOutcome.Deleted, null);
    }

    /// <summary>
    /// 删掉一个目录之后，看看它的父目录是不是也变空了。
    ///
    /// ⚠️ 只是【识别并记下来】，绝不在这里动手删。
    /// 用户勾的是子目录，父目录从来没被勾选过 ——
    /// 顺手把它删掉就是「一个用户没批准的删除动作」。
    /// 需求 §11–§12 明确要求：只识别、加入候选列表，由用户再确认。
    /// </summary>
    private static void CollectNewlyEmptyParent(
        string deletedPath,
        string scanRoot,
        List<EmptyFolder> newlyEmpty,
        HashSet<string> reportedParents)
    {
        string? parent;

        try
        {
            parent = Path.GetDirectoryName(PathHelper.Normalize(deletedPath));
        }
        catch (Exception)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(parent))
        {
            return;
        }

        // 受保护的目录不进候选列表（扫描根目录 / 盘符根目录）。
        if (EmptyFolderGuard.IsProtected(parent, scanRoot))
        {
            return;
        }

        if (!reportedParents.Add(parent))
        {
            return;
        }

        try
        {
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                newlyEmpty.Add(new EmptyFolder(parent, PathHelper.LastSegment(parent)));
            }
        }
        catch (Exception)
        {
            // 父目录读不到就当作「不空」—— 少报一个候选，好过报错。
        }
    }

    /// <summary>
    /// 记一行操作日志。
    ///
    /// <see cref="OperationModel.FileStatus"/> 是撤销的开关：
    /// 只有【确认成功】写 <c>DELETED</c>，失败和跳过写 null。
    /// 撤销的候选查询只认 <c>FileStatus = 'DELETED'</c>，
    /// 所以没删掉的目录永远不会被当成「可以撤销的删除」。
    /// </summary>
    private void Record(string batchId, string path, string? fileStatus, string note)
    {
        _database.AddOperation(new OperationModel
        {
            BatchId = batchId,
            OperationType = OperationTypes.MoveDirectoryToRecycleBin,
            OriginalPath = path,

            // 回收站里的路径由 Windows 决定，程序不预测也不编造。
            TargetPath = null,

            FileStatus = fileStatus,

            // 空目录没有大小，写 0 而不是 null ——
            // 「大小未知」和「大小就是 0」是两件事，别混。
            FileSize = 0,

            Note = note,
        });
    }

    /// <summary>路径深度（分隔符个数）。只用于排序，不要求精确。</summary>
    private static int Depth(string path) =>
        string.IsNullOrEmpty(path) ? 0 : path.Count(PathHelper.IsSeparator);
}
