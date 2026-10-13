namespace WENSoundCleaner.Core.FolderDiff;

/// <summary>
/// 两个音效包的关系 —— 四选一，而且【必须说清方向】。
///
/// ============================================================
/// 【这个类型存在的唯一理由：不许再说「一侧被完全覆盖」】
/// ============================================================
/// 旧界面上只有一句「一侧被完全覆盖」。用户看完不知道到底是
/// A 被 B 覆盖，还是 B 被 A 覆盖 —— 而这恰恰是他要决定
/// 「删哪一个、往哪个方向合并」的唯一依据。
/// 一句没有方向的结论等于没有结论。
///
/// ============================================================
/// 【「文件更多」绝不等于「文件更全」（需求 §一 的明确警告）】
/// ============================================================
/// 所以判定【只看包含关系】，不看数量：
///   · 「B 完全包含 A」成立的条件是【A 里每一个文件都能在 B 里找到】；
///   · 只要 A 有一个文件不在 B 里，就【不是】包含关系，
///     哪怕 B 的文件数是 A 的十倍。
/// 数量多的那一侧完全可能缺了对方的某一个文件。
/// </summary>
public enum FolderRelationKind
{
    /// <summary>两个音效包内容一致。</summary>
    Identical,

    /// <summary>A 完全包含 B（A 里能找到 B 的全部文件，且 A 还多出一些）。</summary>
    AContainsB,

    /// <summary>B 完全包含 A。</summary>
    BContainsA,

    /// <summary>双方各有独有文件（或存在内容冲突），不能互相完全包含。</summary>
    Differ,
}

/// <summary>
/// 一次对比的结论：关系 + 可以【直接显示给用户】的中文句子。
///
/// 这些句子刻意放在 Core 里而不是界面里，理由是：
/// 同一个结论在「对比结果页」和「合并预览窗口」都要出现，
/// 写两份迟早会出现「这边说 B 包含 A、那边说 A 包含 B」。
///
/// ============================================================
/// 【这一层的措辞是产品的一部分】
/// ============================================================
/// 「音效包重复清理」页面要回答的问题是
/// <b>「这两个音效包到底是什么关系」</b>，而不是
/// 「这里有两个文件，你选择保留哪一个」。
///
/// 所以这里的每一句话都【只谈包与包的关系】，一句都不谈具体文件怎么办 ——
/// 「留哪一份文件」属于「精确重复」那一层。
/// </summary>
/// <param name="Kind">四选一的关系。</param>
/// <param name="OnlyInACount">A 独有的文件数。</param>
/// <param name="OnlyInBCount">B 独有的文件数。</param>
/// <param name="ConflictCount">同名但内容不同的文件数。</param>
/// <param name="IdenticalCount">内容相同的文件数（同路径同内容 + 不同路径同内容）。</param>
/// <param name="UnanalyzedCountA">A 侧还没算过 Hash 的文件数（无法参与判断）。</param>
/// <param name="UnanalyzedCountB">B 侧还没算过 Hash 的文件数。</param>
public sealed record FolderRelation(
    FolderRelationKind Kind,
    int OnlyInACount,
    int OnlyInBCount,
    int ConflictCount,
    int IdenticalCount,
    int UnanalyzedCountA,
    int UnanalyzedCountB)
{
    /// <summary>
    /// 由四个计数推出关系。
    ///
    /// ⚠️ 内容冲突会【阻断】包含关系：同一条相对路径两边内容不同时，
    /// A 的那个文件其实并没有出现在 B 里（B 在那个位置放的是别的内容），
    /// 所以既不能说「B 包含 A」也不能说「A 包含 B」。
    /// </summary>
    public static FolderRelation From(
        int onlyInACount,
        int onlyInBCount,
        int conflictCount,
        int identicalCount,
        int unanalyzedCountA,
        int unanalyzedCountB)
    {
        var kind = conflictCount > 0
            ? FolderRelationKind.Differ
            : onlyInACount == 0 && onlyInBCount == 0
                ? FolderRelationKind.Identical
                : onlyInACount == 0
                    ? FolderRelationKind.BContainsA
                    : onlyInBCount == 0
                        ? FolderRelationKind.AContainsB
                        : FolderRelationKind.Differ;

        return new FolderRelation(
            kind,
            onlyInACount,
            onlyInBCount,
            conflictCount,
            identicalCount,
            unanalyzedCountA,
            unanalyzedCountB);
    }

    /// <summary>
    /// 第一部分之外最先要看的那句话 —— 核心结论的标题。
    ///
    /// 五种情况，五种说法（需求 §「视觉中心 = 关系」）：
    ///   ① 完全一致        → 「两个音效库内容一致」
    ///   ② B 完全包含 A    → 「B 完全包含 A」
    ///   ③ A 完全包含 B    → 「A 完全包含 B」
    ///   ④ 双方都有独有    → 「两个音效库存在差异」
    ///   ⑤ 存在内容冲突    → 「存在内容冲突」
    ///
    /// ⚠️ 冲突【优先于】包含关系：同一条路径两边内容不同时，
    /// A 的那个文件其实并没有出现在 B 里（B 在那个位置放的是别的内容），
    /// 所以这时候既不能说「B 包含 A」也不能说「A 包含 B」——
    /// 先让用户看到「存在内容冲突」才是诚实的。
    ///
    /// ⚠️ 而且它【必须带方向】。旧界面上的「一侧被完全覆盖」用户看完
    /// 不知道是谁覆盖谁，而方向恰恰是他决定往哪个方向合并的唯一依据。
    /// </summary>
    public string Title
    {
        get
        {
            if (ConflictCount > 0)
            {
                return "存在内容冲突";
            }

            return Kind switch
            {
                FolderRelationKind.Identical => "两个音效库内容一致",
                FolderRelationKind.AContainsB => "A 完全包含 B",
                FolderRelationKind.BContainsA => "B 完全包含 A",
                _ => "两个音效库存在差异",
            };
        }
    }

    /// <summary>
    /// 核心结论的展开说明 —— 一行一个事实，全部是【可以直接显示给用户】的中文。
    ///
    /// 包含关系成立时给出用户最想知道的两个数字（共有多少相同、另外多出多少），
    /// 不成立时把「各自独有多少」摊开，让用户自己看清差在哪 ——
    /// 而不是由代码去猜「谁更全」（那是「文件完整度」那一段的事）。
    ///
    /// ⚠️ 多行用 <c>"\n"</c> 拼。界面上的 TextBlock 会照原样换行，
    /// 所以这里的一句话就等于界面上的一行。
    /// </summary>
    public string Explanation
    {
        get
        {
            var lines = new List<string>();

            // ---------- 冲突永远是第一句 ----------
            // 它决定了后面那些数字该怎么读：同名的两个文件各自被算进了
            // 自己那一侧的「独有」，所以「B 另外包含 62 个文件」这句话
            // 在有冲突的时候必须和冲突一起看。
            if (ConflictCount > 0)
            {
                lines.Add($"有 {ConflictCount:N0} 个文件名称相同，但文件内容不同。");
            }

            switch (Kind)
            {
                case FolderRelationKind.Identical:
                    lines.Add($"共有 {IdenticalCount:N0} 个相同文件。");
                    break;

                case FolderRelationKind.AContainsB:
                    lines.Add($"A 与 B 共有 {IdenticalCount:N0} 个相同文件。");
                    lines.Add($"A 另外包含 {OnlyInACount:N0} 个文件。");
                    lines.Add("B 中的内容在 A 中均已存在。");
                    break;

                case FolderRelationKind.BContainsA:
                    lines.Add($"B 与 A 共有 {IdenticalCount:N0} 个相同文件。");
                    lines.Add($"B 另外包含 {OnlyInBCount:N0} 个文件。");
                    lines.Add("A 中的内容在 B 中均已存在。");
                    break;

                default:
                    // ⚠️ 只有一边有独有文件时【不许】写「双方各有对方没有的内容」——
                    //    那句话在那种情况下就是假的。所以两句分开判断。
                    if (OnlyInACount > 0)
                    {
                        lines.Add($"A 有 {OnlyInACount:N0} 个独有文件。");
                    }

                    if (OnlyInBCount > 0)
                    {
                        lines.Add($"B 有 {OnlyInBCount:N0} 个独有文件。");
                    }

                    if (OnlyInACount > 0 && OnlyInBCount > 0)
                    {
                        lines.Add("两个音效库均包含对方没有的内容，因此无法互相完全包含。");
                    }

                    break;
            }

            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// 结论的【可信度】说明。
    ///
    /// ⚠️ 有文件还没算过 Hash 时【必须】说出来：那些文件的内容是未知的，
    /// 只能按【路径】判断归属。上面那些数字对它们是「路径级」的结论，
    /// 不是「内容级」的结论 —— 不说清楚，用户会以为
    /// 「A 独有 28 个」里的每一个都确认过在 B 里没有同样的内容。
    ///
    /// 判定方向是【保守】的：证据不足时只会说「存在差异」，
    /// 绝不会反过来谎称「完全包含」。
    /// </summary>
    public string CertaintyNote
    {
        get
        {
            var total = UnanalyzedCountA + UnanalyzedCountB;

            if (total == 0)
            {
                return string.Empty;
            }

            var sides = UnanalyzedCountA > 0 && UnanalyzedCountB > 0
                ? $"A 侧 {UnanalyzedCountA:N0} 个、B 侧 {UnanalyzedCountB:N0} 个"
                : UnanalyzedCountA > 0
                    ? $"A 侧 {UnanalyzedCountA:N0} 个"
                    : $"B 侧 {UnanalyzedCountB:N0} 个";

            return $"⚠️ 还有 {total:N0} 个文件尚未计算 Hash（{sides}）。"
                + "这些文件只能按【路径】判断，它们的内容有没有在对方那边重复，现在看不出来。"
                + "在主界面点「计算 Hash」之后回来再看，结论会更准。";
        }
    }

    /// <summary>
    /// 「文件完整度」那一段的结论（需求 §三）。
    ///
    /// ============================================================
    /// 【为什么这一段必须由代码生成，而不是让用户自己推】
    /// ============================================================
    /// 用户要回答的问题是「谁更全」。这件事光看文件数是推不出来的 ——
    /// 数量多的那一侧完全可能缺了对方的某一个文件（需求 §一 的警告）。
    ///
    /// 所以这一段只在【包含关系成立】时才敢说「哪一方更完整」；
    /// 其余情况一律明说「无法判断哪一方更完整」，
    /// 绝不写「一侧被完全覆盖」这种没有方向的话。
    ///
    /// ⚠️ 冲突会让「更完整」这个结论失效：同一条路径两边内容不同时，
    /// 那一侧的版本并没有出现在对方那里 —— 谁更全说不清，得由用户决定。
    /// </summary>
    public string CompletenessConclusion => Kind switch
    {
        FolderRelationKind.Identical =>
            "两个音效库内容一致 —— 没有哪一方更完整。",

        // ⚠️ 只有【整个内容都存在于对方那边】时才敢说「额外包含」。
        //    说「A 的文件更多，所以 A 更完整」是错的 —— 数量多的那一侧
        //    完全可能缺了对方的某一个文件（需求 §一 的警告）。
        FolderRelationKind.AContainsB =>
            $"A 完全包含 B，并额外包含 {OnlyInACount:N0} 个文件 —— A 是内容更完整的音效包。",

        FolderRelationKind.BContainsA =>
            $"B 完全包含 A，并额外包含 {OnlyInBCount:N0} 个文件 —— B 是内容更完整的音效包。",

        // 只有冲突、没有独有文件：文件一一对得上，但内容对不上。
        _ when OnlyInACount == 0 && OnlyInBCount == 0 =>
            $"两边文件一一对应，但有 {ConflictCount:N0} 个同名文件内容不同 —— "
            + "并非完全包含，因此无法判断哪一方更完整。",

        // ⚠️ 这里【不许】写「双方各有对方没有的内容」—— 只有一边有独有文件时
        // 那句话就是假的。只说数字，让用户自己看。
        _ =>
            $"A 独有 {OnlyInACount:N0} 个、B 独有 {OnlyInBCount:N0} 个 —— "
            + "并非完全包含，因此无法判断哪一方更完整。",
    };

    /// <summary>「文件完整度」这个标题 —— 界面上只写一次，写在这里免得两边不一致。</summary>
    public const string CompletenessTitle = "文件完整度";

    /// <summary>
    /// 结论是确定的（没有未分析的文件）。
    /// </summary>
    public bool IsCertain => UnanalyzedCountA == 0 && UnanalyzedCountB == 0;

    /// <summary>多出来的文件数（包含关系成立时才有意义）。</summary>
    public int ExtraFileCount => Kind switch
    {
        FolderRelationKind.AContainsB => OnlyInACount,
        FolderRelationKind.BContainsA => OnlyInBCount,
        _ => 0,
    };
}
