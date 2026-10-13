namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 一次「音效包重复」分析的完整结果 —— 包对视图和包视图用的是同一份数据。
///
/// ============================================================
/// 【为什么两个视图一次算完，而不是各查各的】
/// ============================================================
/// 两条聚合 SQL 的前半段（把 53.7 万行 Files 按父目录折叠、找出跨包重复的 Hash）
/// 完全一样，只有最后的 GROUP BY 不同。实测（真实库，537,937 行）：
///
///   各查各的（前缀算两遍）      : 8.7 秒
///   前缀只算一遍（临时表）      : 4.7 秒
///
/// 差的那 4 秒纯粹是白算的。而且两套 SQL 各写一遍前缀，
/// 迟早会改歪一处，于是包对视图和包视图给出互相矛盾的数字 ——
/// 那种 bug 极难发现，因为两边单独看都「挺合理」。
///
/// 所以前缀只有一份定义，两个视图共用它。见
/// <c>DatabaseService.LoadPackagePairAnalysis</c>。
/// </summary>
/// <param name="Pairs">所有有重复关系的包对，按重复音频数从多到少。</param>
/// <param name="Packages">所有涉及重复关系的包，按对手数从多到少。</param>
/// <param name="Truncated">
/// 结果是否被硬上限截断了。截断时界面必须如实说出来，
/// 不能让用户以为「就这么多」。
/// </param>
public sealed record PackagePairAnalysis(
    IReadOnlyList<SoundPackagePair> Pairs,
    IReadOnlyList<SoundPackageDuplicateSummary> Packages,
    bool Truncated)
{
    /// <summary>空结果。没扫过 / 没算过 Hash 的库就是这个样子。</summary>
    public static readonly PackagePairAnalysis Empty = new([], [], false);

    /// <summary>包对数量。</summary>
    public int PairCount => Pairs.Count;

    /// <summary>涉及的包数量。</summary>
    public int PackageCount => Packages.Count;

    /// <summary>所有重复音频的字节数合计（单边，即理论上能省下的空间）。</summary>
    public long TotalSharedBytes
    {
        get
        {
            long total = 0;
            foreach (var pair in Pairs)
            {
                total += pair.SharedBytes;
            }

            return total;
        }
    }

    /// <summary>什么都还没算出来（界面上要区分「没有重复」和「还没分析」）。</summary>
    public bool IsEmpty => Pairs.Count == 0;

    /// <summary>某一个包的全部对手（用于包视图点进去之后列出来）。</summary>
    public IReadOnlyList<SoundPackagePair> PairsFor(string packagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);

        var result = new List<SoundPackagePair>();
        foreach (var pair in Pairs)
        {
            if (PathHelper.AreSame(pair.PackagePathA, packagePath)
                || PathHelper.AreSame(pair.PackagePathB, packagePath))
            {
                result.Add(pair);
            }
        }

        return result;
    }

    /// <summary>查一个包的汇总行。</summary>
    public SoundPackageDuplicateSummary? FindPackage(string packagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);

        foreach (var package in Packages)
        {
            if (PathHelper.AreSame(package.PackagePath, packagePath))
            {
                return package;
            }
        }

        return null;
    }
}
