namespace WENSoundCleaner.Core.Query;

/// <summary>
/// 重复文件的总体统计。
///
/// ============================================================
/// 【这三个数字是怎么算出来的】
/// ============================================================
/// 全部由 SQLite 一条聚合查询算出，不加载任何文件记录：
///
/// <code>
/// SELECT COUNT(*), SUM(CopyCount), SUM(FileSize * (CopyCount - 1))
/// FROM (
///     SELECT FileHash, COUNT(*) AS CopyCount, MIN(FileSize) AS FileSize
///     FROM Files
///     WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
///     GROUP BY FileHash
///     HAVING COUNT(*) > 1
/// );
/// </code>
///
/// ============================================================
/// 【这三个数字只是统计，不是操作指令】
/// ============================================================
/// <see cref="RecoverableBytes"/> 表示「如果每组只保留一份，理论上能省下多少空间」。
/// 它【不代表程序会去删任何东西】—— 保留哪一份必须由用户决定，那是 Stage 6 的事。
/// </summary>
public sealed class DuplicateSummary
{
    /// <summary>
    /// 重复组的数量。
    ///
    /// 一个 Hash = 一个组。例如 Hash A 有 3 份、Hash B 有 2 份、Hash C 有 5 份，
    /// 那么 GroupCount = 3（是「组」的数量，不是文件的数量）。
    /// </summary>
    public long GroupCount { get; init; }

    /// <summary>
    /// 所有重复组里的文件总数。
    ///
    /// 接着上面的例子：3 + 2 + 5 = 10。
    /// 注意这里面【只包含 ACTIVE 且 FileHash 非 NULL 的文件】，
    /// MISSING / DELETED / UNREADABLE 以及没算过 Hash 的文件都不计入。
    /// </summary>
    public long FileCount { get; init; }

    /// <summary>
    /// 理论可回收的字节数 = SUM(FileSize × (CopyCount - 1))。
    ///
    /// 含义是「每组只留一份的话能省下多少」。例如 100 MB 有 3 份，
    /// 可回收 100 MB × (3 - 1) = 200 MB。
    ///
    /// 再次强调：这只是统计。程序不会因为算出这个数字就去删文件。
    /// </summary>
    public long RecoverableBytes { get; init; }

    /// <summary>没有任何重复时的空统计。</summary>
    public static DuplicateSummary Empty { get; } = new();
}
