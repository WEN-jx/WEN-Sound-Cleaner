namespace WENSoundCleaner.Core.Query;

/// <summary>某个音频库的统计摘要。全部由 SQLite 的聚合查询算出，不加载任何记录。</summary>
public sealed class LibrarySummary
{
    /// <summary>音频库 Id。</summary>
    public long LibraryId { get; init; }

    /// <summary>记录总数（含各种状态）。</summary>
    public long TotalCount { get; init; }

    /// <summary>ACTIVE 数量。</summary>
    public long ActiveCount { get; init; }

    /// <summary>MISSING 数量。</summary>
    public long MissingCount { get; init; }

    /// <summary>UNREADABLE 数量。</summary>
    public long UnreadableCount { get; init; }

    /// <summary>DELETED 数量。</summary>
    public long DeletedCount { get; init; }

    /// <summary>已经算过 Hash 的数量。</summary>
    public long HashedCount { get; init; }

    /// <summary>所有记录的文件大小之和（字节）。</summary>
    public long TotalSize { get; init; }

    /// <summary>还没算 Hash 的数量。</summary>
    public long PendingHashCount => TotalCount - HashedCount;
}
