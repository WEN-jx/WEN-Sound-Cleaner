namespace WENSoundCleaner.Core.Query;

/// <summary>
/// 一组内容完全相同的文件（同一个 FileHash）。
///
/// 这个对象是【由 SQLite 聚合出来的】，不是把 33 万条 Hash 读到内存里再分组的。
/// SQL 用的是 GROUP BY FileHash HAVING COUNT(*) &gt; 1，
/// 数据库只把「重复的那些组」返回给 .NET，内存占用只和「重复组的数量」有关。
/// </summary>
public sealed class DuplicateHashGroup
{
    /// <summary>这一组文件的 SHA-256。</summary>
    public string FileHash { get; init; } = string.Empty;

    /// <summary>这一组有几个文件（内容完全相同）。</summary>
    public long CopyCount { get; init; }

    /// <summary>单个文件的大小。内容相同，所以组内每个文件大小都一样。</summary>
    public long FileSize { get; init; }

    /// <summary>
    /// 如果只保留一份、其余删掉，能省下多少字节。
    /// 这就是「清理重复文件」的价值，按它倒序排就能先看到最值得清理的组。
    /// </summary>
    public long WastedBytes => FileSize * (CopyCount - 1);
}
