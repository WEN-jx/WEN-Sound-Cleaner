using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Core.Hashing;

/// <summary>
/// 音频库 Hash 计算服务。
///
/// ============================================================
/// 【处理哪些文件】
/// ============================================================
/// 只处理 FileHash 还是 NULL 的 ACTIVE / UNREADABLE 记录：
///   · 新扫描进来的文件天然是 NULL，会在这里被算上；
///   · 扫描时发现大小或修改时间变了，会把 FileHash 清成 NULL，于是自动进入这里重算；
///   · 上次读取失败被标成 UNREADABLE 的，这次会重试（文件可能只是被 DAW 临时占用了）。
/// 已经算过的文件不会重复计算。
///
/// ============================================================
/// 【内存有界】
/// ============================================================
/// 每次只从数据库取一小批（<see cref="BatchSize"/> 条）待处理记录，
/// 算完就丢掉，不会把 33 万条记录或 33 万个 Hash 留在内存里。
/// 文件内容是流式读取的（见 <see cref="FileHasher"/>），也不会整个读进内存。
///
/// ============================================================
/// 【出错怎么办】
/// ============================================================
/// 单个文件读不了只会记一条错误 + 把该文件标成 UNREADABLE，然后继续处理下一个。
/// 不会因为一个坏文件就让整个任务失败。
/// </summary>
public sealed class AudioHashService : IHashService
{
    /// <summary>每次从数据库取多少条待处理记录。</summary>
    private const int BatchSize = 200;

    /// <summary>每累计这么多条写操作提交一次事务。</summary>
    private const int CommitBatchSize = 1000;

    private readonly DatabaseService _database;
    private readonly OperationGate _gate;
    private readonly IPlatformEventSink _events;

    /// <param name="database">数据库服务。</param>
    /// <param name="gate">
    /// 操作闸门（R1）：保证「算 Hash」不会和扫描 / 移动 / 清理 / 合并 / 补读 /
    /// 空文件夹清理同时跑。
    ///
    /// ⚠️ 和 <c>FileMoveService</c> 一样【不给默认值】：谁忘了把它传进来，
    /// 谁就没有互斥保护，编译器会当场提醒。
    /// </param>
    /// <param name="events">
    /// Platform 事件出口（可选）。不传（或传 null）= 用 <see cref="NullPlatformEventSink"/>，
    /// 行为与 V1.0.0 完全一致（不产生任何副作用）。
    ///
    /// ⚠️ 与 <paramref name="gate"/> 不同，这里【给默认值】是刻意的：
    /// 事件发布是「可选的对外通告」，不是「内部安全前提」，不该强迫每个调用点都改。
    /// </param>
    public AudioHashService(DatabaseService database, OperationGate gate, IPlatformEventSink? events = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _gate = gate;
        _events = events ?? NullPlatformEventSink.Instance;
    }

    /// <inheritdoc />
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public IHashSession StartHash(
        HashRequest request,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var session = new HashSession(request.LibraryId, progress, ProgressInterval);
        session.LinkCancellation(cancellationToken);
        session.AttachCompletion(Task.Run(() => Run(request, session), CancellationToken.None));

        return session;
    }

    /// <inheritdoc />
    public Task<HashResult> HashAsync(
        HashRequest request,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => StartHash(request, progress, cancellationToken).Completion;

    // ================================================================
    // 主流程
    // ================================================================

    private HashResult Run(HashRequest request, HashSession session)
    {
        var startedAt = DateTime.Now;
        var errors = new JobErrorCollector();
        var counters = new HashCounters();

        // ---------- 操作闸门（R1） ----------
        // 算 Hash 会读【整个文件】、并写它自己那一行的 FileHash。它和「移动 / 扫描」
        // 对同一批记录有相反的假设：移动把源文件搬走之后，Hash 若还拿着那条旧记录
        // 去读，会把源记录误标成 UNREADABLE（本可自愈，但结论是错的）。
        // 拿不到闸门就【什么都不做】地失败，绝不排队等一个可能几分钟的任务跑完。
        using var gateLease = _gate.TryEnter(OperationGate.ScopeHash);

        try
        {
            if (gateLease is null)
            {
                errors.Add(new JobError
                {
                    Message = $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                        + "本次 Hash 计算未开始，磁盘和数据库都没有被改动。",
                });
                session.SetStatus(JobStatus.Failed);
            }
            else
            {
                var library = _database.GetLibraryById(request.LibraryId);

                if (library is null)
                {
                    errors.Add(new JobError { Message = $"音频库不存在（Id = {request.LibraryId}）。" });
                    session.SetStatus(JobStatus.Failed);
                }
                else
                {
                    session.SetStatus(JobStatus.Preparing);
                    counters.TotalCount = _database.CountFilesNeedingHash(request.LibraryId);

                    session.SetStatus(JobStatus.Running);
                    ProcessPendingFiles(request.LibraryId, session, errors, counters);

                    // Hash 写完之后 FileHash 的分布完全变了（大量 NULL 变成真 Hash），
                    // 这正是统计信息最需要更新的时候 —— 重复检测的查询计划就靠它。
                    // 此时 ProcessPendingFiles 里的所有事务批次都已经提交并释放。
                    DatabaseStatistics.Refresh(_database, errors);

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
            errors.Add(string.Empty, exception);
            session.SetStatus(JobStatus.Failed);
        }

        var result = new HashResult
        {
            Status = session.Status,
            LibraryId = session.LibraryId,
            TotalCount = counters.TotalCount,
            HashedCount = counters.HashedCount,
            ProcessedBytes = counters.ProcessedBytes,
            ErrorCount = errors.Count,
            ErrorsTruncated = errors.IsTruncated,
            Elapsed = DateTime.Now - startedAt,
            Errors = errors.Errors,
        };

        session.Report(BuildProgress(session, counters, errors, currentFile: null), force: true);
        session.Dispose();

        return result;
    }

    private void ProcessPendingFiles(
        long libraryId,
        HashSession session,
        JobErrorCollector errors,
        HashCounters counters)
    {
        var batch = _database.BeginBatch();
        var pendingWrites = 0;
        var afterId = 0L;

        try
        {
            while (true)
            {
                session.WaitIfPaused();
                session.ThrowIfCancellationRequested();

                var page = _database.GetFilesNeedingHash(libraryId, afterId, BatchSize);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (var file in page)
                {
                    session.WaitIfPaused();
                    session.ThrowIfCancellationRequested();

                    // 先上报，界面上看到的就是当前正在算的文件
                    session.Report(BuildProgress(session, counters, errors, file.FullPath));

                    try
                    {
                        var hash = FileHasher.ComputeSha256(file.FullPath, session.CancellationToken);
                        _database.SetFileHash(file.Id, hash);

                        // 内容身份回填到身份映射表（实例身份 asset_id 一个字节都不动）。
                        // ⚠️ 这两列说的是两件事：Files.FileHash 是「这份内容是什么」，
                        //    FileAssetMap.asset_id 是「它是谁」。同一条记录换了内容，
                        //    AssetId 不变（Platform 用 AssetVersion 表达），ContentId 才变。
                        //    没有这一行，content_id 会永远是 NULL —— 「内容身份」这条
                        //    能力就此变成了一句注释。
                        _database.SetAssetContentId(file.Id, AssetIdentity.ToContentId(hash));

                        // Platform 事件：内容指纹算完了。
                        // ⚠️ 这是【尽力而为】的对外通告，不是数据库事务的一部分：
                        //    PlatformEventSink 约定「不阻塞、不抛」，发布失败绝不能让哈希失败。
                        _events.PublishHashCompleted(file.Id, hash);

                        counters.HashedCount++;
                        counters.ProcessedBytes += file.FileSize;
                        pendingWrites++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // 单个文件读不了不能让整个任务失败
                        errors.Add(file.FullPath, exception);
                        _database.MarkFileUnreadable(file.Id);
                        pendingWrites++;
                    }

                    // 游标必须往前走，否则读不了的文件会被反复取出来死循环
                    afterId = file.Id;

                    if (pendingWrites >= CommitBatchSize)
                    {
                        batch.Dispose();
                        batch = _database.BeginBatch();
                        pendingWrites = 0;
                    }
                }
            }
        }
        finally
        {
            batch.Dispose();
        }
    }

    private static HashProgress BuildProgress(
        HashSession session,
        HashCounters counters,
        JobErrorCollector errors,
        string? currentFile) => new()
        {
            Status = session.Status,
            CurrentFile = currentFile,
            HashedCount = counters.HashedCount,
            TotalCount = counters.TotalCount,
            ProcessedBytes = counters.ProcessedBytes,
            ErrorCount = errors.Count,
        };

    /// <summary>Hash 过程中的计数器。</summary>
    private sealed class HashCounters
    {
        public long TotalCount { get; set; }

        public long HashedCount { get; set; }

        public long ProcessedBytes { get; set; }
    }
}
