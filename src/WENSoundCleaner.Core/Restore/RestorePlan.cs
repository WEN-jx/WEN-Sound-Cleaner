namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 一次撤销的完整计划：某个清理批次里所有【曾经进过回收站】的文件，
/// 以及每一个现在能不能被恢复。
///
/// 本类型是【只读结果】：生成它的过程不写数据库、不动磁盘。
/// 真正会动文件的只有 <see cref="RestoreService.ExecuteAsync"/>，
/// 而且它只处理 <see cref="RestorePlanItemState.Ready"/> 的那些行。
/// </summary>
public sealed class RestorePlan
{
    private readonly List<RestorePlanItem> _readyItems;
    private readonly Dictionary<RestorePlanItemState, int> _stateCounts;

    /// <param name="batchId">批次号。</param>
    /// <param name="items">批次里的每一行（含不可恢复的行，好让界面能解释原因）。</param>
    /// <param name="totalUndoableCount">数据库里这个批次还能撤销的总数（可能大于 <paramref name="items"/> 的数量）。</param>
    /// <param name="containsDirectoryOperations">
    /// 这个批次里有【目录】被删除（整包删除 / 空文件夹清理）。
    /// </param>
    public RestorePlan(
        string batchId,
        IReadOnlyList<RestorePlanItem> items,
        int totalUndoableCount,
        bool containsDirectoryOperations = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentNullException.ThrowIfNull(items);

        BatchId = batchId;
        Items = items;
        TotalUndoableCount = totalUndoableCount;
        ContainsDirectoryOperations = containsDirectoryOperations;

        _readyItems = [];
        _stateCounts = [];

        foreach (var item in items)
        {
            _stateCounts[item.State] = _stateCounts.GetValueOrDefault(item.State) + 1;

            if (item.State == RestorePlanItemState.Ready)
            {
                _readyItems.Add(item);
            }
        }
    }

    /// <summary>批次号。</summary>
    public string BatchId { get; }

    /// <summary>
    /// 这个批次里有目录被删除。
    ///
    /// ============================================================
    /// 【它为什么决定「没有 Files 记录的文件」能不能恢复】
    /// ============================================================
    /// 撤销时的规则是「Files 记录没了 → 不恢复」，这条规则在【只删文件】的批次里是对的：
    /// 那说明记录被别的东西删掉了，恢复一个没有记录的文件会让数据库和磁盘对不上。
    ///
    /// 但在【整目录删除】的批次里，同一个现象有完全不同的原因：
    /// 音效包里除了音频，还有封面图、说明文档、子目录 ——
    /// 它们从来就没进过 Files 表，所以「没有记录」是【正常的】，
    /// 而不是异常。整包撤销必须把它们一起恢复回来，否则包就残了。
    ///
    /// 两种情况在数据上长得一模一样，但【原因】完全不同，所以处理方式必须不同。
    /// 区分它们的依据就是「这个批次里有没有目录操作」——
    /// 有目录操作，说明这是一次整目录删除，随行文件没有记录是预期之内的。
    ///
    /// （一次点击 = 一个批次 = 一种操作，所以批次级别的标志是够用的。）
    /// </summary>
    public bool ContainsDirectoryOperations { get; }

    /// <summary>计划里的每一行，按操作记录的顺序。</summary>
    public IReadOnlyList<RestorePlanItem> Items { get; }

    /// <summary>数据库里这个批次还能撤销的总条数。</summary>
    public int TotalUndoableCount { get; }

    /// <summary>计划里的行数。</summary>
    public int TotalCount => Items.Count;

    /// <summary>可以恢复的行。执行时只会处理这些。</summary>
    public IReadOnlyList<RestorePlanItem> ReadyItems => _readyItems;

    /// <summary>可以恢复的行数。</summary>
    public int ReadyCount => _readyItems.Count;

    /// <summary>可以恢复的总字节数。</summary>
    public long ReadyBytes
    {
        get
        {
            long total = 0;

            foreach (var item in _readyItems)
            {
                total += item.FileSize ?? 0;
            }

            return total;
        }
    }

    /// <summary>有没有任何一行可以恢复。</summary>
    public bool HasReady => _readyItems.Count > 0;

    /// <summary>这个批次一条可撤销的记录都没有。</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>
    /// 一份空计划。批次号用一个明确的占位值 ——
    /// 空计划是「什么都没算出来」的意思，不该被当成某个真实批次的结果。
    /// </summary>
    public static RestorePlan Empty { get; } = new("(空)", [], 0);

    /// <summary>
    /// 计划是否被上限截断了（还有一部分没进计划）。
    ///
    /// 用户可以再点一次撤销把剩下的恢复完：已经恢复的行不再是
    /// 「这条路径上最新的操作」，下一轮就不会再出现在候选里。
    /// </summary>
    public bool WasTruncated => TotalUndoableCount > Items.Count;

    /// <summary>某个状态有多少行。</summary>
    public int CountOf(RestorePlanItemState state) => _stateCounts.GetValueOrDefault(state);

    /// <summary>把不可恢复的行汇总成一句中文，例如「回收站里已经找不到（2 个）」。没有就是 null。</summary>
    public string? DescribeBlocked()
    {
        var parts = new List<string>();

        foreach (var state in new[]
                 {
                     RestorePlanItemState.MissingFromRecycleBin,
                     RestorePlanItemState.DestinationExists,
                     RestorePlanItemState.Mismatch,
                     RestorePlanItemState.Invalid,
                 })
        {
            var count = CountOf(state);

            if (count > 0)
            {
                parts.Add($"{RestorePlanItemStates.Describe(state)}（{count} 个）");
            }
        }

        return parts.Count == 0 ? null : string.Join("；", parts);
    }
}
