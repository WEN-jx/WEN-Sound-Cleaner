using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Metadata;

/// <summary>
/// 给已有文件补读音频 metadata（时长 / 采样率 / 位深 / 声道 / 格式 / 比特率）。
///
/// ============================================================
/// 【它和「扫描」「算 Hash」是什么关系】
/// ============================================================
/// 三件事各管各的，互不重叠：
///   扫描     → 找出有哪些文件（写 FullPath / FileSize / ModifiedTime）
///   算 Hash  → 判断内容是否重复（写 FileHash，要读【整个文件】）
///   补读     → 读出技术属性（写六个 metadata 列，只读【文件头】）
///
/// ⚠️ 补读【绝不重算 Hash】。真实库实测：
///    · 只读文件头：约 6.5 ~ 34 毫秒/文件（取决于寻道）；
///    · 读完整文件算 SHA-256：差几个数量级。
/// 53.7 万个文件上，这个差别就是「一小时」和「一整天」。
///
/// ============================================================
/// 【续跑不需要任何新机制】
/// ============================================================
/// 别的任务要记断点，是因为「走到哪了」只存在于内存里。
/// 补读不一样：**「还没读过」这件事本身就写在数据库里**
/// （<c>Format IS NULL</c>）。
///
/// 所以：
///   · 中途取消 → 已经写好的那些文件自动不再是「待处理」；
///   · 关掉软件明天再跑 → 直接从剩下的开始，一行断点代码都不用写。
///
/// 这也是为什么这个服务【没有】接 JobCheckpoint ——
/// 接了反而多一份需要维护、还可能和数据库不一致的状态。
///
/// ============================================================
/// 【内存有界】
/// ============================================================
/// 每次只取 <see cref="BatchSize"/> 条记录，处理完就丢；
/// 每 <see cref="CommitBatchSize"/> 条写操作提交一次事务。
/// 不会把 53 万条记录读进内存。
/// </summary>
public interface IMetadataBackfillService
{
    /// <summary>进度上报间隔。</summary>
    TimeSpan ProgressInterval { get; set; }

    /// <summary>开始补读，立刻返回一个可暂停 / 可取消的会话。</summary>
    IMetadataBackfillSession Start(
        long libraryId,
        IProgress<MetadataBackfillProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>补读到结束（测试和工具用）。</summary>
    Task<MetadataBackfillResult> RunAsync(
        long libraryId,
        IProgress<MetadataBackfillProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AudioMetadataBackfillService : IMetadataBackfillService
{
    /// <summary>每次从数据库取多少条待处理记录。</summary>
    private const int BatchSize = 200;

    /// <summary>每累计这么多条写操作提交一次事务。</summary>
    private const int CommitBatchSize = 500;

    private readonly DatabaseService _database;
    private readonly OperationGate _gate;

    /// <param name="database">数据库服务。</param>
    /// <param name="gate">
    /// 操作闸门（R1）：保证「补读」不会和扫描 / 移动 / Hash / 清理 / 合并 /
    /// 空文件夹清理同时跑。
    ///
    /// ⚠️ 【不给默认值】：谁忘了把它传进来，谁就没有互斥保护。
    /// </param>
    public AudioMetadataBackfillService(DatabaseService database, OperationGate gate)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _gate = gate;
    }

    /// <inheritdoc />
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public IMetadataBackfillSession Start(
        long libraryId,
        IProgress<MetadataBackfillProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var session = new MetadataBackfillSession(libraryId, progress, ProgressInterval);
        session.LinkCancellation(cancellationToken);
        session.AttachCompletion(Task.Run(() => Run(libraryId, session), CancellationToken.None));

        return session;
    }

    /// <inheritdoc />
    public Task<MetadataBackfillResult> RunAsync(
        long libraryId,
        IProgress<MetadataBackfillProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Start(libraryId, progress, cancellationToken).Completion;

    // ================================================================
    // 主流程
    // ================================================================

    private MetadataBackfillResult Run(long libraryId, MetadataBackfillSession session)
    {
        var startedAt = DateTime.Now;
        var errors = new JobErrorCollector();
        var counters = new BackfillCounters();

        // ---------- 操作闸门（R1） ----------
        // 补读读文件头、写它自己那几行的 metadata 列。它和「移动 / 扫描」写的是
        // 同一张表的同一批记录，同时跑会互相把对方的结论盖掉。
        // 拿不到闸门就什么都不做地失败，绝不排队等。
        using var gateLease = _gate.TryEnter(OperationGate.ScopeBackfill);

        try
        {
            if (gateLease is null)
            {
                errors.Add(new JobError
                {
                    Message = $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                        + "本次补读未开始，磁盘和数据库都没有被改动。",
                });
                session.SetStatus(JobStatus.Failed);
            }
            else
            {
                var library = _database.GetLibraryById(libraryId);

                if (library is null)
                {
                    errors.Add(new JobError { Message = $"音频库不存在（Id = {libraryId}）。" });
                    session.SetStatus(JobStatus.Failed);
                }
                else
                {
                    session.SetStatus(JobStatus.Preparing);
                    counters.TotalCount = _database.CountFilesNeedingMetadata(libraryId);

                    session.SetStatus(JobStatus.Running);
                    ProcessPendingFiles(libraryId, session, errors, counters);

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

        var result = new MetadataBackfillResult
        {
            Status = session.Status,
            LibraryId = libraryId,
            TotalCount = counters.TotalCount,
            ProcessedCount = counters.ProcessedCount,
            ReadCount = counters.ReadCount,
            UnknownCount = counters.UnknownCount,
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
        MetadataBackfillSession session,
        JobErrorCollector errors,
        BackfillCounters counters)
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

                var page = _database.GetFilesNeedingMetadata(libraryId, afterId, BatchSize);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (var file in page)
                {
                    session.WaitIfPaused();
                    session.ThrowIfCancellationRequested();

                    session.Report(BuildProgress(session, counters, errors, file.FullPath));

                    try
                    {
                        var metadata = AudioMetadataReader.Read(file.FullPath);

                        // 一个字段都没读到就【不写库】。
                        // 不是怕弄乱游标（Format 本来就是 NULL，写了也还是 NULL），
                        // 而是这个 UPDATE 只会白白刷一次磁盘、把 UpdatedTime 推到现在 ——
                        // 而我们其实什么都没学到。读不出来的文件下次还会被取出来重试。
                        if (!metadata.IsEmpty)
                        {
                            _database.SetFileAudioMetadata(file.Id, metadata);
                            counters.ReadCount++;
                            pendingWrites++;
                        }
                        else
                        {
                            counters.UnknownCount++;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // 单个文件读不了不能让整批停下来
                        errors.Add(file.FullPath, exception);
                        counters.UnknownCount++;
                    }

                    counters.ProcessedCount++;

                    // 游标必须往前走，否则读不出来的文件会被反复取出来死循环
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

    private static MetadataBackfillProgress BuildProgress(
        MetadataBackfillSession session,
        BackfillCounters counters,
        JobErrorCollector errors,
        string? currentFile) => new()
        {
            Status = session.Status,
            CurrentFile = currentFile,
            TotalCount = counters.TotalCount,
            ProcessedCount = counters.ProcessedCount,
            ReadCount = counters.ReadCount,
            UnknownCount = counters.UnknownCount,
            ErrorCount = errors.Count,
        };

    private sealed class BackfillCounters
    {
        public long TotalCount { get; set; }

        public long ProcessedCount { get; set; }

        public long ReadCount { get; set; }

        public long UnknownCount { get; set; }
    }
}
