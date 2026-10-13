namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 回收站里的【一个条目】。
///
/// ============================================================
/// 【Windows 回收站的真实结构（本机实测，Windows 11 22621）】
/// ============================================================
/// 每个卷各有一个回收站目录，按用户 SID 再分一层：
///
///     E:\$Recycle.Bin\S-1-5-21-...-1034\
///         $IDJP98V.wav      ← 元数据文件（我们叫它 $I）
///         $RDJP98V.wav      ← 真正的数据文件（我们叫它 $R）
///
/// 两个文件靠【同名的随机后缀】配对（这里是 <c>DJP98V</c>），
/// 而 $R 的文件名【不是】原始文件名 —— 原始名字只写在 $I 里面。
/// 所以「恢复」这件事必须是：
///
///     $I（读出原始路径） → 配对 → $R（真正的字节）
///
/// 绝不能把 $R 的名字当成原始文件名，也不能把回收站当成普通文件夹去遍历。
///
/// ============================================================
/// 【为什么这个类一个字段都不许猜】
/// ============================================================
/// <see cref="OriginalPath"/> 必须来自 $I 的二进制内容，
/// 【绝不能】从数据库的 Operations.OriginalPath 反推 ——
/// 那样就等于「拿数据库去证明数据库」，$I 里写的是什么就永远验不出来。
/// 数据库里的路径只用来【比对】，不用来【生成】。
/// </summary>
public sealed class RecycleBinItem
{
    /// <summary>创建一个回收站条目。所有参数都必须来自 $I 的真实内容。</summary>
    /// <param name="recycleBinVolume">该条目所在的卷根，例如 <c>E:\</c>。</param>
    /// <param name="recycleBinId">$I 的文件名，例如 <c>$IDJP98V.wav</c>。它是这个条目在本卷内的唯一标识。</param>
    /// <param name="metadataPath">$I 的完整路径。</param>
    /// <param name="dataPath">配对出来的 $R 完整路径。</param>
    /// <param name="originalPath">回收【之前】的原始完整路径。来自 $I 内容。</param>
    /// <param name="deletedTime">进入回收站的时间（本地时间）。来自 $I 内容。</param>
    /// <param name="fileSize">进回收站那一刻的文件大小。来自 $I 内容。</param>
    /// <param name="version">$I 的结构版本（本机实测为 2）。</param>
    public RecycleBinItem(
        string recycleBinVolume,
        string recycleBinId,
        string metadataPath,
        string dataPath,
        string originalPath,
        DateTime deletedTime,
        long fileSize,
        long version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recycleBinVolume);
        ArgumentException.ThrowIfNullOrWhiteSpace(recycleBinId);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);

        if (fileSize < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fileSize), fileSize, "文件大小不可能为负数。");
        }

        RecycleBinVolume = recycleBinVolume;
        RecycleBinId = recycleBinId;
        MetadataPath = metadataPath;
        DataPath = dataPath;
        OriginalPath = originalPath;
        DeletedTime = deletedTime;
        FileSize = fileSize;
        Version = version;
    }

    /// <summary>条目所在的卷根，例如 <c>E:\</c>。回收站是【按卷】存在的，所以这个字段必须记下来。</summary>
    public string RecycleBinVolume { get; }

    /// <summary>
    /// 条目在本卷回收站内的唯一标识 —— 就是 $I 的文件名，例如 <c>$IDJP98V.wav</c>。
    /// 用文件名而不是随机后缀，是因为它同时能定位 $I 和 $R 两个文件。
    /// </summary>
    public string RecycleBinId { get; }

    /// <summary>$I 的完整路径。这是元数据，删除它等于让这个条目变成孤儿。</summary>
    public string MetadataPath { get; }

    /// <summary>$R 的完整路径。这里面才是真正的文件字节。</summary>
    public string DataPath { get; }

    /// <summary>回收【之前】的原始完整路径。来自 $I 内容，不是从数据库反推的。</summary>
    public string OriginalPath { get; }

    /// <summary>进入回收站的时间（本地时间）。来自 $I 内容。</summary>
    public DateTime DeletedTime { get; }

    /// <summary>进回收站那一刻的文件大小（字节）。来自 $I 内容。</summary>
    public long FileSize { get; }

    /// <summary>$I 的结构版本。</summary>
    public long Version { get; }

    /// <inheritdoc />
    public override string ToString() =>
        $"$I={RecycleBinId} size={FileSize} deleted={DeletedTime:yyyy-MM-dd HH:mm:ss.fff} original={OriginalPath}";
}
