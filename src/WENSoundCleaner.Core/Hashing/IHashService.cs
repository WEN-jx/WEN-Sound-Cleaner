using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Hashing;

/// <summary>
/// 一次 Hash 任务的请求参数。
/// </summary>
public sealed class HashRequest
{
    /// <summary>要计算 Hash 的音频库 Id。</summary>
    public required long LibraryId { get; init; }
}

/// <summary>Hash 任务的进度快照。</summary>
public sealed class HashProgress
{
    /// <summary>当前状态。</summary>
    public JobStatus Status { get; init; } = JobStatus.Idle;

    /// <summary>当前正在处理的文件。</summary>
    public string? CurrentFile { get; init; }

    /// <summary>已处理数量。</summary>
    public long HashedCount { get; init; }

    /// <summary>本次需要处理的总数。</summary>
    public long TotalCount { get; init; }

    /// <summary>已经读过的总字节数。</summary>
    public long ProcessedBytes { get; init; }

    /// <summary>累计错误数量。</summary>
    public int ErrorCount { get; init; }

    /// <summary>进度百分比（0-100）。</summary>
    public double? ProgressPercent => TotalCount > 0
        ? Math.Min(100.0, HashedCount * 100.0 / TotalCount)
        : Status == JobStatus.Completed ? 100.0 : null;
}

/// <summary>一次 Hash 任务的最终结果。</summary>
public sealed class HashResult
{
    /// <summary>空结果，用于尚未开始的会话。</summary>
    public static HashResult Empty { get; } = new();

    /// <summary>结束时的状态。</summary>
    public JobStatus Status { get; init; } = JobStatus.Idle;

    /// <summary>音频库 Id。</summary>
    public long LibraryId { get; init; }

    /// <summary>本次需要计算 Hash 的文件总数。</summary>
    public long TotalCount { get; init; }

    /// <summary>成功算出 Hash 的文件数。</summary>
    public long HashedCount { get; init; }

    /// <summary>一共读了多少字节。</summary>
    public long ProcessedBytes { get; init; }

    /// <summary>错误数量（包含没有保留明细的那些）。</summary>
    public int ErrorCount { get; init; }

    /// <summary>错误明细是否被截断。</summary>
    public bool ErrorsTruncated { get; init; }

    /// <summary>耗时。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>错误明细。</summary>
    public IReadOnlyList<JobError> Errors { get; init; } = [];
}

/// <summary>Hash 任务的会话。</summary>
public interface IHashSession : IJobSession<HashResult>
{
}

/// <summary>
/// Hash 服务。
///
/// 和扫描一样，界面只认识这个接口，完全不知道文件是怎么读、怎么算的。
/// 流式计算、批次提交、出错处理全在 <see cref="AudioHashService"/> 里。
/// </summary>
public interface IHashService
{
    /// <summary>进度上报的最小间隔。默认 100 毫秒。</summary>
    TimeSpan ProgressInterval { get; set; }

    /// <summary>启动一次 Hash 计算。本方法立即返回，计算在后台线程上进行。</summary>
    IHashSession StartHash(
        HashRequest request,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>启动 Hash 计算并直接等待结果。</summary>
    Task<HashResult> HashAsync(
        HashRequest request,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
