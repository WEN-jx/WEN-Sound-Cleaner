using WENSoundCleaner.Core.Duplicates;

namespace WENSoundCleaner.Core.FolderDiff;

/// <summary>
/// 两个音效包之间的【完整差异】—— 不只是重复的那一部分。
///
/// ============================================================
/// 【它和 PackageComparison 的分工】
/// ============================================================
/// <see cref="PackageComparison"/> 只回答「两边共有的重复文件是哪些」，
/// 那是「音效包重复清理」阶段的视角。
///
/// 本类型回答的是另一个问题：「把两个包摊开来逐条比，到底差在哪」——
/// 相同 / A 独有 / B 独有 / 内容冲突，四类齐全。这也是合并的依据。
///
/// ============================================================
/// 【分类规则（唯一一处定义）】
/// ============================================================
/// 第一步，按【相对路径】配对：
///   · 同路径 + 两边 Hash 相同        → 相同
///   · 同路径 + 两边 Hash 不同        → 内容冲突
///   · 同路径 + 有一边没算过 Hash      → 内容冲突（无法确认，交给用户决定）
///   · 只有一边有这个路径              → 先记下来，进第二步
///
/// 第二步，剩下的按【内容 Hash】配对：
///   · 两边各有一个 Hash 相同的文件    → 相同（需求 §八：路径不同、内容一样 = 重复文件）
///   · 配不上对的                     → A 独有 / B 独有
///
/// ⚠️ 第二步是需求 §八 明确要求的：「如果两个文件只是路径不同但内容 Hash
/// 完全一致，应判定为『重复文件』，而不是『冲突』」。
///
/// ⚠️ 一个文件只落在【一类】里。冲突的文件不再计入 A 独有 / B 独有 ——
/// 否则四个数字加起来会比实际文件数还多。
///
/// ============================================================
/// 【没算过 Hash 的文件怎么算】
/// ============================================================
/// 它们的内容是未知的，所以【只能按路径判断】：路径在对方那边没有，
/// 就算作独有。这样得到的包含关系是【保守】的 —— 只会在「证据不足」时
/// 说「存在差异」，绝不会反过来谎称「完全包含」。
/// 未分析的数量会单独报出来，界面必须如实显示。
/// </summary>
public sealed record FolderComparison(
    SoundPackageProfile PackageA,
    SoundPackageProfile PackageB,
    IReadOnlyList<DiffEntry> IdenticalEntries,
    IReadOnlyList<DiffEntry> OnlyInAEntries,
    IReadOnlyList<DiffEntry> OnlyInBEntries,
    IReadOnlyList<DiffEntry> ConflictEntries,
    int UnanalyzedCountA,
    int UnanalyzedCountB,
    bool Truncated)
{
    /// <summary>一个文件都没比出来的空结果（还没选包时）。</summary>
    public static readonly FolderComparison Empty = new(
        new SoundPackageProfile(string.Empty, "—", 0, 0, 0, PackageFormatSummary.Empty),
        new SoundPackageProfile(string.Empty, "—", 0, 0, 0, PackageFormatSummary.Empty),
        [],
        [],
        [],
        [],
        0,
        0,
        false);

    /// <summary>相同文件数（同路径同内容 + 不同路径同内容）。</summary>
    public int IdenticalCount => IdenticalEntries.Count;

    /// <summary>A 独有文件数。</summary>
    public int OnlyInACount => OnlyInAEntries.Count;

    /// <summary>B 独有文件数。</summary>
    public int OnlyInBCount => OnlyInBEntries.Count;

    /// <summary>内容冲突数（同名不同内容）。</summary>
    public int ConflictCount => ConflictEntries.Count;

    /// <summary>有没有比出任何东西（用来区分「没有差异」和「还没对比」）。</summary>
    public bool IsEmpty =>
        IdenticalCount == 0 && OnlyInACount == 0 && OnlyInBCount == 0 && ConflictCount == 0;

    /// <summary>
    /// 「谁包含谁」的结论。⚠️ 这是整个界面上最重要的一句话 ——
    /// 它必须说出方向，不能是「一侧被完全覆盖」。
    /// </summary>
    public FolderRelation Relation => FolderRelation.From(
        OnlyInACount,
        OnlyInBCount,
        ConflictCount,
        IdenticalCount,
        UnanalyzedCountA,
        UnanalyzedCountB);

    /// <summary>A 独有的文件字节数合计。</summary>
    public long OnlyInABytes => SumBytes(OnlyInAEntries);

    /// <summary>B 独有的文件字节数合计。</summary>
    public long OnlyInBBytes => SumBytes(OnlyInBEntries);

    /// <summary>
    /// 内容相同的那些文件的字节数合计（单边，不含副本）。
    ///
    /// ⚠️ 这是「两边重复的量」，不是包的规模 —— 界面上必须和包自己的大小
    /// 分开说，否则用户分不清「这个包 1.4 GB」和「重复了 1.4 GB」（需求 §三）。
    /// </summary>
    public long IdenticalBytes => SumBytes(IdenticalEntries);

    /// <summary>按类别取条目（界面点分类摘要时用）。</summary>
    public IReadOnlyList<DiffEntry> Entries(DiffCategory category) => category switch
    {
        DiffCategory.Identical => IdenticalEntries,
        DiffCategory.OnlyInA => OnlyInAEntries,
        DiffCategory.OnlyInB => OnlyInBEntries,
        _ => ConflictEntries,
    };

    /// <summary>按类别取数量。</summary>
    public int CountOf(DiffCategory category) => category switch
    {
        DiffCategory.Identical => IdenticalCount,
        DiffCategory.OnlyInA => OnlyInACount,
        DiffCategory.OnlyInB => OnlyInBCount,
        _ => ConflictCount,
    };

    /// <summary>
    /// 用两侧的原始文件清单算出完整差异。
    ///
    /// 这是分类规则的【唯一实现】—— 界面、合并预览、测试都走这一条路，
    /// 所以不会出现「界面上说 A 独有 28 个、合并时却复制了 30 个」。
    /// </summary>
    /// <param name="packageA">A 侧包信息。</param>
    /// <param name="packageB">B 侧包信息。</param>
    /// <param name="filesA">A 包里的全部 ACTIVE 文件。</param>
    /// <param name="filesB">B 包里的全部 ACTIVE 文件。</param>
    /// <param name="truncated">两侧文件清单是否被上限截断了。</param>
    public static FolderComparison Build(
        SoundPackageProfile packageA,
        SoundPackageProfile packageB,
        IReadOnlyList<FileSideInfo> filesA,
        IReadOnlyList<FileSideInfo> filesB,
        bool truncated = false)
    {
        ArgumentNullException.ThrowIfNull(packageA);
        ArgumentNullException.ThrowIfNull(packageB);
        ArgumentNullException.ThrowIfNull(filesA);
        ArgumentNullException.ThrowIfNull(filesB);

        var byPathA = IndexByPath(filesA);
        var byPathB = IndexByPath(filesB);

        var identical = new List<DiffEntry>();
        var onlyInA = new List<DiffEntry>();
        var onlyInB = new List<DiffEntry>();
        var conflicts = new List<DiffEntry>();

        var leftoverA = new List<FileSideInfo>();
        var leftoverB = new List<FileSideInfo>();

        // ---------- 第一步：按相对路径配对 ----------
        foreach (var (path, fileA) in byPathA)
        {
            if (!byPathB.TryGetValue(path, out var fileB))
            {
                leftoverA.Add(fileA);
                continue;
            }

            if (fileA.HashKnown && fileB.HashKnown)
            {
                if (string.Equals(fileA.FileHash, fileB.FileHash, StringComparison.OrdinalIgnoreCase))
                {
                    identical.Add(new DiffEntry(DiffCategory.Identical, fileA, fileB));
                }
                else
                {
                    conflicts.Add(new DiffEntry(DiffCategory.Conflict, fileA, fileB));
                }
            }
            else
            {
                // 有一边没算过 Hash —— 不能断言「相同」，交给用户决定。
                conflicts.Add(new DiffEntry(DiffCategory.Conflict, fileA, fileB));
            }
        }

        foreach (var (path, fileB) in byPathB)
        {
            if (!byPathA.ContainsKey(path))
            {
                leftoverB.Add(fileB);
            }
        }

        // ---------- 第二步：剩下的按内容 Hash 配对 ----------
        // 目的只有一个：把「路径不同、内容一样」认成重复文件（需求 §八）。
        var poolB = new Dictionary<string, Queue<FileSideInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var fileB in leftoverB)
        {
            if (!fileB.HashKnown)
            {
                continue;
            }

            if (!poolB.TryGetValue(fileB.FileHash!, out var queue))
            {
                queue = new Queue<FileSideInfo>();
                poolB[fileB.FileHash!] = queue;
            }

            queue.Enqueue(fileB);
        }

        foreach (var fileA in leftoverA)
        {
            if (fileA.HashKnown
                && poolB.TryGetValue(fileA.FileHash!, out var queue)
                && queue.Count > 0)
            {
                identical.Add(new DiffEntry(DiffCategory.Identical, fileA, queue.Dequeue()));
                continue;
            }

            onlyInA.Add(new DiffEntry(DiffCategory.OnlyInA, fileA, null));
        }

        foreach (var (_, queue) in poolB)
        {
            while (queue.Count > 0)
            {
                onlyInB.Add(new DiffEntry(DiffCategory.OnlyInB, null, queue.Dequeue()));
            }
        }

        // 路径只在 B、而且没算过 Hash 的，走不到上面的池子里，单独收一下。
        foreach (var fileB in leftoverB)
        {
            if (!fileB.HashKnown)
            {
                onlyInB.Add(new DiffEntry(DiffCategory.OnlyInB, null, fileB));
            }
        }

        // ---------- 排序：稳定、可复现 ----------
        Sort(identical);
        Sort(onlyInA);
        Sort(onlyInB);
        Sort(conflicts);

        return new FolderComparison(
            packageA,
            packageB,
            identical,
            onlyInA,
            onlyInB,
            conflicts,
            UnanalyzedIn(filesA),
            UnanalyzedIn(filesB),
            truncated);
    }

    private static Dictionary<string, FileSideInfo> IndexByPath(IReadOnlyList<FileSideInfo> files)
    {
        // 同一个包里同一条相对路径只可能有一个文件（FullPath 唯一），
        // 所以不需要处理「重复键」。
        var map = new Dictionary<string, FileSideInfo>(files.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            map[file.RelativePath] = file;
        }

        return map;
    }

    private static int UnanalyzedIn(IReadOnlyList<FileSideInfo> files)
    {
        var count = 0;

        foreach (var file in files)
        {
            if (!file.HashKnown)
            {
                count++;
            }
        }

        return count;
    }

    private static void Sort(List<DiffEntry> entries) =>
        entries.Sort(static (left, right) => string.Compare(
            left.RelativePath,
            right.RelativePath,
            StringComparison.OrdinalIgnoreCase));

    private static long SumBytes(IReadOnlyList<DiffEntry> entries)
    {
        long total = 0;

        foreach (var entry in entries)
        {
            total += entry.FileSize;
        }

        return total;
    }
}
