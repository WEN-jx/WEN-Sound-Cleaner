namespace WENSoundCleaner.Core.Metadata;

/// <summary>补读 metadata 的进度快照。</summary>
public sealed record MetadataBackfillProgress
{
    /// <summary>当前状态。</summary>
    public Jobs.JobStatus Status { get; init; }

    /// <summary>正在读的那个文件（可能为 null）。</summary>
    public string? CurrentFile { get; init; }

    /// <summary>开始时待处理的文件总数。</summary>
    public long TotalCount { get; init; }

    /// <summary>已经处理过的文件数（含读不出来的）。</summary>
    public long ProcessedCount { get; init; }

    /// <summary>成功读到至少一个字段的文件数。</summary>
    public long ReadCount { get; init; }

    /// <summary>一个字段都没读出来的文件数。</summary>
    public long UnknownCount { get; init; }

    /// <summary>处理过程中出的错（打不开文件等）。</summary>
    public int ErrorCount { get; init; }

    /// <summary>完成比例，0..1。总数未知时返回 0。</summary>
    public double Fraction => TotalCount > 0
        ? Math.Clamp(ProcessedCount / (double)TotalCount, 0, 1)
        : 0;
}

/// <summary>补读 metadata 的结果。</summary>
public sealed record MetadataBackfillResult
{
    /// <summary>结束状态。</summary>
    public Jobs.JobStatus Status { get; init; }

    /// <summary>音频库 Id。</summary>
    public long LibraryId { get; init; }

    /// <summary>开始时待处理的总数。</summary>
    public long TotalCount { get; init; }

    /// <summary>实际处理过的文件数。</summary>
    public long ProcessedCount { get; init; }

    /// <summary>成功读到至少一个字段的文件数。</summary>
    public long ReadCount { get; init; }

    /// <summary>一个字段都没读出来的文件数。</summary>
    public long UnknownCount { get; init; }

    /// <summary>出错条数。</summary>
    public int ErrorCount { get; init; }

    /// <summary>错误是否被截断显示。</summary>
    public bool ErrorsTruncated { get; init; }

    /// <summary>耗时。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>错误明细（最多若干条）。</summary>
    public IReadOnlyList<Jobs.JobError> Errors { get; init; } = [];
}
