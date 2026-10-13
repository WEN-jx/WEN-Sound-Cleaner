namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// A / B 对比里一侧的包信息（需求 §三、§五、§十二）。
///
/// ⚠️ 两侧各自持有自己的完整路径，因为界面上 A 和 B 必须
/// 【各有各的「打开文件夹」按钮】——
/// 用户要能分别跳过去亲眼看看这两个包，而不是只能跳其中一个。
/// </summary>
/// <param name="PackagePath">包目录的完整路径。</param>
/// <param name="Name">包目录名（显示用）。</param>
/// <param name="FileCount">包自己的 ACTIVE 音频文件数。</param>
/// <param name="TotalSize">包内音频的大小之和。</param>
/// <param name="HashedFileCount">包内算过 Hash 且去重后的文件数。</param>
/// <param name="Formats">格式构成。</param>
public sealed record SoundPackageProfile(
    string PackagePath,
    string Name,
    int FileCount,
    long TotalSize,
    int HashedFileCount,
    PackageFormatSummary Formats);

/// <summary>
/// 两个音效包的完整对照结果。
///
/// ============================================================
/// 【它必须能回答的四个问题】
/// ============================================================
///   1. A 里有几个音频、B 里有几个音频（各自的总数，不是重复数）；
///   2. 两边共有的重复音频有几个（<see cref="TotalSharedFileCount"/>）；
///   3. 逐行看，具体哪两个文件重复（<see cref="Pairs"/>，按 Hash 配对）；
///   4. 有没有「Hash 一样但属性不一样」的（<see cref="AttributeDifferenceCount"/>）。
///
/// 第 1 和第 2 个数字【必须分开显示】——
/// 把它们并列成「124 个音频 · 61 个重复」正是 Stage 9 要修的毛病。
///
/// ============================================================
/// 【关于第 4 个问题的一个诚实说明】
/// ============================================================
/// 两个文件如果 SHA-256 完全相同，那么它们的字节完全一样，
/// 于是从字节里读出来的采样率 / 位深 / 声道【必然】也一样。
///
/// 所以「Hash 相同但属性不同」在正常情况下【不应该出现】。
/// 一旦出现，只有三种可能，而且三种都值得让用户看见：
///   · 有一边的 metadata 还没补读（null）→ 属于「信息不足」；
///   · 有一边的文件头解析失败 → 说明那个文件可能已经损坏；
///   · 两边的 metadata 是在文件内容不同的时候读的（历史残留）。
/// 因此这里如实统计，并且把「信息不足」和「确实不同」分开计数。
/// </summary>
/// <param name="PackageA">A 侧包信息。</param>
/// <param name="PackageB">B 侧包信息。</param>
/// <param name="Pairs">逐行配对明细，按文件名排序。</param>
/// <param name="TotalSharedFileCount">两边共有的重复音频总数（可能大于 Pairs.Count）。</param>
/// <param name="Truncated">明细是否被上限截断了。</param>
public sealed record PackageComparison(
    SoundPackageProfile PackageA,
    SoundPackageProfile PackageB,
    IReadOnlyList<DuplicateFilePair> Pairs,
    int TotalSharedFileCount,
    bool Truncated)
{
    /// <summary>明细行数。</summary>
    public int ShownPairCount => Pairs.Count;

    /// <summary>确实有属性不同的行数（需求 §十三）。</summary>
    public int AttributeDifferenceCount
    {
        get
        {
            var count = 0;
            foreach (var pair in Pairs)
            {
                if (pair.AttributesDiffer)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>至少有一边没读过 metadata 的行数。</summary>
    public int MetadataIncompleteCount
    {
        get
        {
            var count = 0;
            foreach (var pair in Pairs)
            {
                if (pair.MetadataIncomplete)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>两边的文件名对不上的行数（内容一样、名字不一样）。</summary>
    public int NameDifferenceCount
    {
        get
        {
            var count = 0;
            foreach (var pair in Pairs)
            {
                if (pair.NamesDiffer)
                {
                    count++;
                }
            }

            return count;
        }
    }
}
