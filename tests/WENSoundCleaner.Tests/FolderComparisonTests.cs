using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 「音效包完整差异」这一层的测试（需求 §一 / §二 / §八）。
///
/// ============================================================
/// 【为什么直接写数据库】
/// ============================================================
/// 被测方法【只读数据库】，不碰磁盘、不重算 Hash。
/// 所以测试里最要紧的是「Files 表里有什么」。直接插记录能精确造出
/// 「同名不同 Hash」「不同名同 Hash」这些状态，而且几十个用例跑得飞快。
///
/// 走真实链路（真的建文件 → 扫描 → 算 Hash → 真的合并）的端到端测试
/// 在 MergeServiceTests 和 UiTests 里，两者互补。
/// </summary>
public class FolderComparisonTests
{
    private const string Root = @"H:\Lib";

    // ============================================================
    // 1. 四种关系：谁包含谁必须说清方向（需求 §一 / §三）
    // ============================================================

    [Fact]
    public void Relation_IdenticalPackages_SaysContentIsIdentical()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "h0", "h1", "h2");
        AddPackage(db, library, "PackB", "h0", "h1", "h2");

        var comparison = Compare(db);

        Assert.Equal(3, comparison.IdenticalCount);
        Assert.Equal(0, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);
        Assert.Equal(0, comparison.ConflictCount);
        Assert.Equal(FolderRelationKind.Identical, comparison.Relation.Kind);
        Assert.Equal("两个音效库内容一致", comparison.Relation.Title);
        Assert.Contains("共有 3 个相同文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Relation_BContainsA_SaysBContainsA_WithTheExtraCount()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // A 有 2 个，B 有 4 个，A 的两个都能在 B 里找到。
        AddPackage(db, library, "PackA", "h0", "h1");
        AddPackage(db, library, "PackB", "h0", "h1", "h2", "h3");

        var comparison = Compare(db);

        Assert.Equal(2, comparison.IdenticalCount);
        Assert.Equal(0, comparison.OnlyInACount);
        Assert.Equal(2, comparison.OnlyInBCount);
        Assert.Equal(FolderRelationKind.BContainsA, comparison.Relation.Kind);
        Assert.Equal("B 完全包含 A", comparison.Relation.Title);

        // 三行各说一件事：共有多少、另外多出多少、以及「A 的内容都在 B 里」。
        Assert.Contains("B 与 A 共有 2 个相同文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("B 另外包含 2 个文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("A 中的内容在 B 中均已存在。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Equal(2, comparison.Relation.ExtraFileCount);
    }

    [Fact]
    public void Relation_AContainsB_SaysAContainsB_NotTheOtherWayRound()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "h0", "h1", "h2", "h3");
        AddPackage(db, library, "PackB", "h0", "h1");

        var comparison = Compare(db);

        Assert.Equal(FolderRelationKind.AContainsB, comparison.Relation.Kind);
        Assert.Equal("A 完全包含 B", comparison.Relation.Title);
        Assert.Contains("A 与 B 共有 2 个相同文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("A 另外包含 2 个文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("B 中的内容在 A 中均已存在。", comparison.Relation.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Relation_BothHaveUniqueFiles_SaysTheyDiffer()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\shared_0.wav", "h0");
        AddFile(db, library, @"H:\Lib\PackA\shared_1.wav", "h1");
        AddFile(db, library, @"H:\Lib\PackA\only_a.wav", "only-a");

        AddFile(db, library, @"H:\Lib\PackB\shared_0.wav", "h0");
        AddFile(db, library, @"H:\Lib\PackB\shared_1.wav", "h1");
        AddFile(db, library, @"H:\Lib\PackB\only_b1.wav", "only-b1");
        AddFile(db, library, @"H:\Lib\PackB\only_b2.wav", "only-b2");

        var comparison = Compare(db);

        Assert.Equal(2, comparison.IdenticalCount);
        Assert.Equal(1, comparison.OnlyInACount);
        Assert.Equal(2, comparison.OnlyInBCount);
        Assert.Equal(0, comparison.ConflictCount);

        Assert.Equal(FolderRelationKind.Differ, comparison.Relation.Kind);
        Assert.Equal("两个音效库存在差异", comparison.Relation.Title);

        // ⚠️ 两句分开写：只有【两边都有】独有文件时才说得出最后那句话。
        Assert.Contains("A 有 1 个独有文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("B 有 2 个独有文件。", comparison.Relation.Explanation, StringComparison.Ordinal);
        Assert.Contains(
            "两个音效库均包含对方没有的内容，因此无法互相完全包含。",
            comparison.Relation.Explanation,
            StringComparison.Ordinal);
    }

    // ============================================================
    // 2. 【需求 §一 的明确警告】文件数量更多 ≠ 文件更全
    //
    //    A 有 10 个文件、B 只有 3 个，但 A 缺了 B 的一个文件 ——
    //    这时【不能】说「A 完全包含 B」，哪怕 A 的文件数是 B 的三倍。
    // ============================================================
    [Fact]
    public void Relation_MoreFilesDoesNotMeanContains()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // A：10 个文件（2 个和 B 相同 + 8 个独有）；B：3 个文件（2 个相同 + 1 个独有）。
        // ⚠️ 两边的文件名必须不同，否则同名的两个文件会变成「内容冲突」，
        //    那是另一条规则（见 Conflict_SameNameDifferentHash_IsAConflict）。
        for (var index = 0; index < 8; index++)
        {
            AddFile(db, library, $@"H:\Lib\PackA\a{index}.wav", $"a-only-{index}");
        }

        AddFile(db, library, @"H:\Lib\PackA\shared_0.wav", "shared-0");
        AddFile(db, library, @"H:\Lib\PackA\shared_1.wav", "shared-1");

        AddFile(db, library, @"H:\Lib\PackB\shared_0.wav", "shared-0");
        AddFile(db, library, @"H:\Lib\PackB\shared_1.wav", "shared-1");
        AddFile(db, library, @"H:\Lib\PackB\b_only.wav", "b-only");

        var comparison = Compare(db);

        Assert.Equal(10, comparison.PackageA.FileCount);
        Assert.Equal(3, comparison.PackageB.FileCount);

        // A 明显「文件更多」，但它没有包含 B。
        Assert.Equal(8, comparison.OnlyInACount);
        Assert.Equal(1, comparison.OnlyInBCount);
        Assert.Equal(2, comparison.IdenticalCount);
        Assert.Equal(FolderRelationKind.Differ, comparison.Relation.Kind);
        Assert.NotEqual("A 完全包含 B", comparison.Relation.Title);
    }

    // ============================================================
    // 3. 冲突：同名不同 Hash（需求 §八）
    // ============================================================

    [Fact]
    public void Conflict_SameNameDifferentHash_IsAConflict()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\footstep_01.wav", "hash-a");
        AddFile(db, library, @"H:\Lib\PackB\footstep_01.wav", "hash-b");

        var comparison = Compare(db);

        var conflict = Assert.Single(comparison.ConflictEntries);

        Assert.Equal(1, comparison.ConflictCount);
        Assert.Equal(0, comparison.IdenticalCount);
        Assert.Equal(0, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);
        Assert.Equal("footstep_01.wav", conflict.RelativePath);
        Assert.Equal("hash-a", conflict.A!.FileHash);
        Assert.Equal("hash-b", conflict.B!.FileHash);
    }

    [Fact]
    public void Conflict_BlocksContainment_EvenWhenNothingElseDiffers()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 两条路径，一条一样、一条同名不同内容。
        AddFile(db, library, @"H:\Lib\PackA\a.wav", "same");
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "same");
        AddFile(db, library, @"H:\Lib\PackA\b.wav", "version-a");
        AddFile(db, library, @"H:\Lib\PackB\b.wav", "version-b");

        var comparison = Compare(db);

        // B 里没有 A 的 b.wav（B 在那个位置放的是别的内容），
        // 所以既不是「B 包含 A」也不是「A 包含 B」。
        Assert.Equal(FolderRelationKind.Differ, comparison.Relation.Kind);
        Assert.Equal(1, comparison.ConflictCount);

        // 有冲突时，第一句永远是冲突本身 —— 它决定了后面那些数字该怎么读。
        Assert.Equal("存在内容冲突", comparison.Relation.Title);
        Assert.Contains(
            "有 1 个文件名称相同，但文件内容不同。",
            comparison.Relation.Explanation,
            StringComparison.Ordinal);
    }

    // ============================================================
    // 4. 相同：同名同 Hash、以及【不同名但同 Hash】（需求 §八）
    // ============================================================

    [Fact]
    public void Identical_SameNameSameHash_IsIdentical()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\kick.wav", "h-kick");
        AddFile(db, library, @"H:\Lib\PackB\kick.wav", "h-kick");

        var comparison = Compare(db);

        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal(0, comparison.ConflictCount);
        Assert.False(comparison.IdenticalEntries[0].PathsDiffer);
    }

    [Fact]
    public void Identical_DifferentNameSameHash_IsDuplicateNotConflict()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 需求 §八：「如果两个文件只是路径不同但内容 Hash 完全一致，
        //           应判定为『重复文件』，而不是『冲突』」。
        AddFile(db, library, @"H:\Lib\PackA\Impact_01.wav", "h-impact");
        AddFile(db, library, @"H:\Lib\PackB\冲击01.wav", "h-impact");

        var comparison = Compare(db);

        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal(0, comparison.ConflictCount);
        Assert.Equal(0, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);

        var entry = Assert.Single(comparison.IdenticalEntries);
        Assert.True(entry.PathsDiffer, "两边的相对路径确实不一样，界面要能说清这件事。");
        Assert.Equal("Impact_01.wav", entry.RelativePathA);
        Assert.Equal("冲击01.wav", entry.RelativePathB);
    }

    [Fact]
    public void Identical_OnlyShareAName_IsNotIdentical()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 名字一样、内容不一样 —— 不能因为名字一样就说「相同」。
        AddFile(db, library, @"H:\Lib\PackA\hit.wav", "h1");
        AddFile(db, library, @"H:\Lib\PackB\hit.wav", "h2");

        var comparison = Compare(db);

        Assert.Equal(0, comparison.IdenticalCount);
        Assert.Equal(1, comparison.ConflictCount);
    }

    // ============================================================
    // 5. 「包」的定义：文件的【直接父目录】
    //
    //    这是「精确重复 → 音效包对」一直以来的定义
    //    （见 DatabaseService.PackagePathExpression）。对比这一层必须和它一致，
    //    否则两个界面上的数字会对不上。
    //
    //    实测（真实库 537,937 行）：8,724 个包里【没有一个】包的子目录里
    //    还有音频。所以「包 = 直接父目录」在这份数据上等于「包 = 整棵目录树」，
    //    不会漏掉任何文件。
    // ============================================================

    [Fact]
    public void PackageIsTheDirectParentFolder_SubfoldersAreTheirOwnPackages()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\top.wav", "h-top");
        AddFile(db, library, @"H:\Lib\PackA\Sub\deep\boom.wav", "h-boom");

        var comparison = Compare(db);

        // PackA 这个包只有 top.wav；boom.wav 属于
        // 「H:\Lib\PackA\Sub\deep」那个包。
        Assert.Equal(1, comparison.PackageA.FileCount);

        var only = Assert.Single(comparison.OnlyInAEntries);
        Assert.Equal("top.wav", only.RelativePath);
    }

    [Fact]
    public void Subfolders_CanBeComparedAsPackagesOfTheirOwn()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\Sub\boom.wav", "h-boom");
        AddFile(db, library, @"H:\Lib\PackB\Sub\boom.wav", "h-boom");

        var comparison = db.Service.GetFolderComparison(
            @"H:\Lib\PackA\Sub", @"H:\Lib\PackB\Sub");

        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal("boom.wav", comparison.IdenticalEntries[0].RelativePath);
    }

    [Fact]
    public void RelativePath_IsTheFilenameForDirectChildren()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\kick.wav", "h-kick");

        var comparison = Compare(db);

        var only = Assert.Single(comparison.OnlyInAEntries);

        // 包里的文件都是它的直接子项，所以相对路径就是文件名。
        Assert.Equal("kick.wav", only.RelativePath);
        Assert.Equal("kick.wav", only.Filename);
        Assert.Equal(@"H:\Lib\PackA\kick.wav", only.A!.FullPath);
    }

    // ============================================================
    // 6. 没算过 Hash 的文件：如实报出来，不假装知道
    // ============================================================

    [Fact]
    public void UnanalyzedFiles_AreCountedAndExplained()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\known.wav", "h-known");
        AddFile(db, library, @"H:\Lib\PackA\unknown.wav", null);

        AddFile(db, library, @"H:\Lib\PackB\known.wav", "h-known");
        AddFile(db, library, @"H:\Lib\PackB\other.wav", null);

        var comparison = Compare(db);

        Assert.Equal(1, comparison.UnanalyzedCountA);
        Assert.Equal(1, comparison.UnanalyzedCountB);
        Assert.False(comparison.Relation.IsCertain);

        // 结论必须是【保守】的：没有证据就不说「完全包含」。
        Assert.Equal(FolderRelationKind.Differ, comparison.Relation.Kind);
        Assert.Contains("尚未计算 Hash", comparison.Relation.CertaintyNote, StringComparison.Ordinal);
    }

    [Fact]
    public void UnanalyzedFiles_WithTheSamePath_BecomeAConflict_NotASilentMatch()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 同一条路径，但两边都没算过 Hash —— 无法确认内容是否相同。
        AddFile(db, library, @"H:\Lib\PackA\mystery.wav", null);
        AddFile(db, library, @"H:\Lib\PackB\mystery.wav", null);

        var comparison = Compare(db);

        Assert.Equal(0, comparison.IdenticalCount);
        Assert.Equal(1, comparison.ConflictCount);
        Assert.False(comparison.ConflictEntries[0].HashKnown);
    }

    [Fact]
    public void FilesWithoutHash_AreStillCountedAsUniqueByPath()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\only-here.wav", null);

        var comparison = Compare(db);

        // 路径只出现在 A —— 按路径算它独有，同时如实报出「没算过 Hash」。
        Assert.Equal(1, comparison.OnlyInACount);
        Assert.Equal(1, comparison.UnanalyzedCountA);
    }

    // ============================================================
    // 7. 不活跃的文件不参与对比
    // ============================================================

    [Fact]
    public void DeletedAndMissingFiles_AreIgnored()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\live.wav", "h-live");
        AddFile(db, library, @"H:\Lib\PackA\gone.wav", "h-gone", status: FileStatuses.Deleted);
        AddFile(db, library, @"H:\Lib\PackB\live.wav", "h-live");
        AddFile(db, library, @"H:\Lib\PackB\lost.wav", "h-lost", status: FileStatuses.Missing);

        var comparison = Compare(db);

        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal(0, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);
        Assert.Equal(FolderRelationKind.Identical, comparison.Relation.Kind);
    }

    // ============================================================
    // 8. 一个包里同一个 Hash 有两份（包内自重复）
    // ============================================================

    [Fact]
    public void InternalDuplicates_AreCountedPerFile_NotPerHash()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // A 里同一个内容有两份；B 里只有一份。
        AddFile(db, library, @"H:\Lib\PackA\same_1.wav", "h-same");
        AddFile(db, library, @"H:\Lib\PackA\same_2.wav", "h-same");
        AddFile(db, library, @"H:\Lib\PackB\same.wav", "h-same");

        var comparison = Compare(db);

        // 这是按【文件】算的：A 里两份都各自归一类，不会因为 Hash 相同就合并。
        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal(1, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);

        // 三个文件的分类数加起来必须等于文件总数，不能有重复计数。
        Assert.Equal(2, comparison.PackageA.FileCount);
        Assert.Equal(comparison.PackageA.FileCount, comparison.IdenticalCount + comparison.OnlyInACount + comparison.ConflictCount);
    }

    // ============================================================
    // 9. 分类数之和 == 文件总数（不许重复计数）
    // ============================================================

    [Fact]
    public void CategoryCounts_NeverDoubleCountFiles()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "shared", "a-only", "conflict-a", "dup-a");
        AddPackage(db, library, "PackB", "shared", "b-only", "conflict-b", "dup-a");

        var comparison = Compare(db);

        // A 侧：shared(相同) + a-only(独有) + conflict-a(冲突) + dup-a(和 B 的 dup-a 相同)
        Assert.Equal(
            comparison.PackageA.FileCount,
            comparison.IdenticalCount + comparison.OnlyInACount + comparison.ConflictCount);

        Assert.Equal(
            comparison.PackageB.FileCount,
            comparison.IdenticalCount + comparison.OnlyInBCount + comparison.ConflictCount);

        Assert.Equal(FolderRelationKind.Differ, comparison.Relation.Kind);
    }

    // ============================================================
    // 10. 空包 / 只在一侧有文件
    // ============================================================

    [Fact]
    public void EmptyPackages_ProduceAnEmptyComparison()
    {
        using var db = new TempDatabase();
        Prepare(db);

        var comparison = Compare(db);

        Assert.True(comparison.IsEmpty);
        Assert.Equal(FolderRelationKind.Identical, comparison.Relation.Kind);
        Assert.Equal(0, comparison.PackageA.FileCount);
    }

    [Fact]
    public void OneSidedPackage_MeansTheOtherContainsIt()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 只有 A 有文件，B 是空的。
        AddPackage(db, library, "PackA", "h0", "h1");

        var comparison = Compare(db);

        Assert.Equal(2, comparison.OnlyInACount);
        Assert.Equal(0, comparison.OnlyInBCount);

        // A 有、B 没有 —— 所以是「A 完全包含 B」，方向不能反。
        Assert.Equal(FolderRelationKind.AContainsB, comparison.Relation.Kind);
        Assert.Equal("A 完全包含 B", comparison.Relation.Title);
    }

    // ============================================================
    // 11. 【回归】旧的那句模糊结论必须彻底消失
    // ============================================================

    [Fact]
    public void NoRelation_IsEverDescribedAsOneSidedCovered()
    {
        var kinds = new[]
        {
            FolderRelationKind.Identical,
            FolderRelationKind.AContainsB,
            FolderRelationKind.BContainsA,
            FolderRelationKind.Differ,
        };

        foreach (var kind in kinds)
        {
            var relation = FolderRelation.From(
                onlyInACount: kind == FolderRelationKind.AContainsB ? 0 : 1,
                onlyInBCount: kind == FolderRelationKind.BContainsA ? 0 : 1,
                conflictCount: 0,
                identicalCount: 0,
                unanalyzedCountA: 0,
                unanalyzedCountB: 0);

            // 这句是本次重构要彻底消灭的话：它不说是谁覆盖了谁。
            Assert.DoesNotContain("一侧被完全覆盖", relation.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("一侧被完全覆盖", relation.Explanation, StringComparison.Ordinal);

            // 反过来：只要涉及包含关系，句子【必须】带方向。
            if (relation.Kind is FolderRelationKind.AContainsB or FolderRelationKind.BContainsA)
            {
                Assert.Contains("完全包含", relation.Title, StringComparison.Ordinal);
            }

            // 而且【不许】出现任何文件级的措辞 —— 本层不处理具体文件。
            Assert.DoesNotContain("保留 A", relation.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("保留 B", relation.Title, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0, 0, 0, FolderRelationKind.Identical)]
    [InlineData(0, 3, 0, FolderRelationKind.BContainsA)]
    [InlineData(3, 0, 0, FolderRelationKind.AContainsB)]
    [InlineData(1, 1, 0, FolderRelationKind.Differ)]
    [InlineData(0, 0, 1, FolderRelationKind.Differ)]
    [InlineData(0, 2, 1, FolderRelationKind.Differ)]
    public void Relation_MapsCountsToTheFourCases(
        int onlyInA,
        int onlyInB,
        int conflicts,
        FolderRelationKind expected)
    {
        var relation = FolderRelation.From(onlyInA, onlyInB, conflicts, 0, 0, 0);

        Assert.Equal(expected, relation.Kind);
    }

    // ============================================================
    // 11b. 「文件完整度」的结论（需求 §三）
    // ============================================================

    /// <summary>
    /// ⭐ 「谁更完整」这件事【只有包含关系成立时】才敢说。
    ///
    /// ============================================================
    /// 【为什么这一段必须由代码生成】
    /// ============================================================
    /// 用户要回答的问题是「谁更全」，而这件事光看文件数是推不出来的 ——
    /// 数量多的那一侧完全可能缺了对方的某一个文件（需求 §一 的明确警告）。
    ///
    /// 所以四种情况各有各的说法，而且【只有】包含关系成立时才说
    /// 「哪一方更完整」；其余一律明说「无法判断哪一方更完整」。
    /// </summary>
    [Theory]
    [InlineData(0, 0, 0, "两个音效库内容一致")]
    [InlineData(3, 0, 0, "A 是内容更完整的音效包")]
    [InlineData(0, 3, 0, "B 是内容更完整的音效包")]
    [InlineData(1, 1, 0, "因此无法判断哪一方更完整")]
    [InlineData(0, 0, 2, "因此无法判断哪一方更完整")]
    [InlineData(0, 2, 1, "因此无法判断哪一方更完整")]
    public void Completeness_SaysWhichSideIsMoreComplete(
        int onlyInA,
        int onlyInB,
        int conflicts,
        string expectedFragment)
    {
        var relation = FolderRelation.From(onlyInA, onlyInB, conflicts, 0, 0, 0);

        Assert.Contains(expectedFragment, relation.CompletenessConclusion, StringComparison.Ordinal);

        // 而且标题只写一次（界面和 Core 用的是同一份字符串）。
        Assert.Equal("文件完整度", FolderRelation.CompletenessTitle);
    }

    /// <summary>
    /// ⭐ 「数量更多」绝不等于「更完整」。
    ///
    /// 只要有一方独有文件，就【不许】说「哪一方更完整」——
    /// 哪怕另一方的文件数是它的十倍。
    /// </summary>
    [Fact]
    public void Completeness_NeverClaimsAIsMoreCompleteWhenBothHaveUniqueFiles()
    {
        var relation = FolderRelation.From(
            onlyInACount: 1,
            onlyInBCount: 10,
            conflictCount: 0,
            identicalCount: 5,
            unanalyzedCountA: 0,
            unanalyzedCountB: 0);

        Assert.Contains("因此无法判断哪一方更完整", relation.CompletenessConclusion, StringComparison.Ordinal);
        Assert.DoesNotContain("是内容更完整的音效包", relation.CompletenessConclusion, StringComparison.Ordinal);

        // 而且那句话同样不能出现 —— 它没有方向。
        Assert.DoesNotContain("一侧被完全覆盖", relation.CompletenessConclusion, StringComparison.Ordinal);

        // 「并非完全包含」必须说出来 —— 用户要的就是这句话。
        Assert.Contains("并非完全包含", relation.CompletenessConclusion, StringComparison.Ordinal);
    }

    /// <summary>
    /// 内容相同的文件量（<c>IdenticalBytes</c>）只算【单边】，不含副本。
    ///
    /// ⚠️ 界面上的「重复了 1.4 GB」和「这个包 1.4 GB」是两个不同的量 ——
    /// 把两边加起来说，用户会以为重复的数据量翻倍了。
    /// </summary>
    [Fact]
    public void IdenticalBytes_CountsTheSharedFilesOnlyOnce()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 两个包各有一个 audio_0.wav（内容相同 = h0）；
        // 独有的那两个必须用【不同的文件名】，否则会变成「同名不同内容」= 冲突。
        AddPackage(db, library, "PackA", "h0");
        AddPackage(db, library, "PackB", "h0");

        AddFile(db, library, $@"{Root}\PackA\only_a.wav", "h1");
        AddFile(db, library, $@"{Root}\PackB\only_b.wav", "h2");

        var comparison = Compare(db);

        Assert.Equal(1, comparison.IdenticalCount);
        Assert.Equal(0, comparison.ConflictCount);

        // 单边 2048 —— 不是 4096。
        Assert.Equal(2048, comparison.IdenticalBytes);

        // 独有文件的字节数各算各的。
        Assert.Equal(2048, comparison.OnlyInABytes);
        Assert.Equal(2048, comparison.OnlyInBBytes);
    }

    // ============================================================
    // 12. 截断必须如实上报
    // ============================================================

    [Fact]
    public void Truncation_IsReported()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "h0", "h1", "h2");
        AddPackage(db, library, "PackB", "h0", "h1", "h2");

        // 每侧最多读 2 个 —— 会截断。
        var comparison = db.Service.GetFolderComparison(@"H:\Lib\PackA", @"H:\Lib\PackB", limit: 2);

        Assert.True(comparison.Truncated, "被上限截断时必须说出来，不能让用户以为就这么多。");
    }

    [Fact]
    public void NoTruncation_ForSmallPackages()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "h0");
        AddPackage(db, library, "PackB", "h0");

        Assert.False(Compare(db).Truncated);
    }

    // ============================================================
    // 夹具
    // ============================================================

    private static FolderComparison Compare(TempDatabase db) =>
        db.Service.GetFolderComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

    private static long Prepare(TempDatabase db)
    {
        db.Service.Initialize();

        return db.Service.AddLibrary(new LibraryModel
        {
            Name = "测试库",
            RootPath = Root,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }

    /// <summary>在 <c>H:\Lib\{name}</c> 里放一批音频，每个占一个给定的 Hash。</summary>
    private static void AddPackage(TempDatabase db, long libraryId, string name, params string[] hashes)
    {
        for (var index = 0; index < hashes.Length; index++)
        {
            AddFile(db, libraryId, $@"{Root}\{name}\audio_{index}.wav", hashes[index]);
        }
    }

    private static void AddFile(
        TempDatabase db,
        long libraryId,
        string fullPath,
        string? hash,
        long size = 2048,
        string status = FileStatuses.Active)
    {
        db.Service.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = fullPath,

            // 不变量：Filename 必须恰好是 FullPath 的最后一段，
            // 否则父目录会算错（产品代码依赖这一点）。
            Filename = Path.GetFileName(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = size,
            ModifiedTime = new DateTime(2026, 1, 2),
            FileHash = hash,
            Status = status,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }
}
