using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// Stage 9.1「精确重复 → 音效包对」这一层的测试。
///
/// ============================================================
/// 【为什么直接写数据库，而不是真的建文件再扫描】
/// ============================================================
/// 被测的这几个方法【只读数据库】——它们不碰磁盘，也不重算 Hash。
/// 所以测试里最有价值的东西是「Files 表里有什么」，
/// 而不是「磁盘上有什么」。直接插入记录有两个好处：
///
///   · 精确：能造出「同一个 Hash 在同一个目录里有两份」这种真实磁盘上
///     很难摆出来、但数据上完全合法的状态；
///   · 快：几十个测试不需要真的写文件、扫描、算 Hash。
///
/// 走真实链路的端到端测试在 Stage9Tests / UiTests 里，两者互补。
/// </summary>
public class PackagePairTests
{
    private const string Root = @"H:\Lib";

    // ============================================================
    // 1. 空库
    // ============================================================
    [Fact]
    public void Analysis_OnEmptyDatabase_ReturnsNothing()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        var analysis = db.Service.LoadPackagePairAnalysis();

        Assert.True(analysis.IsEmpty);
        Assert.Equal(0, analysis.PairCount);
        Assert.Equal(0, analysis.PackageCount);
        Assert.False(analysis.Truncated);
    }

    // ============================================================
    // 2. 两个包内容相同 → 一对
    // ============================================================
    [Fact]
    public void Analysis_PairsTwoPackagesThatShareContent()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 两个包各有 3 个文件，内容一一对应（audio_0/1/2 各自相同）
        AddPackage(db, library, "PackA", "hash-0", "hash-1", "hash-2");
        AddPackage(db, library, "PackB", "hash-0", "hash-1", "hash-2");

        var analysis = db.Service.LoadPackagePairAnalysis();

        var pair = Assert.Single(analysis.Pairs);
        Assert.Equal(3, pair.SharedFileCount);
        Assert.Equal(3, pair.FileCountA);
        Assert.Equal(3, pair.FileCountB);
        Assert.True(pair.CoversAllOfA);
        Assert.True(pair.CoversAllOfB);
        Assert.False(pair.IsPartialOverlap);
    }

    // ============================================================
    // 3. 内容完全不同 → 一对都没有
    // ============================================================
    [Fact]
    public void Analysis_DoesNotPairPackagesWithNoSharedContent()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "hash-a0", "hash-a1");
        AddPackage(db, library, "PackB", "hash-b0", "hash-b1");

        var analysis = db.Service.LoadPackagePairAnalysis();

        Assert.True(analysis.IsEmpty);
    }

    // ============================================================
    // 4. 【关键】包内自重复不产生包对
    //
    //    同一个 Hash 在【同一个目录】里有两份，是「包内重复」——
    //    它确实是个重复组，但和别的包没有任何关系。
    //    如果这里用了 COUNT(*) > 1 而不是 COUNT(DISTINCT Parent) > 1，
    //    这个包就会凭空出现在包视图里，点进去一个对手都没有。
    // ============================================================
    [Fact]
    public void Analysis_IgnoresDuplicatesInsideASinglePackage()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 同一个 Hash 在同一个包里两份
        AddFile(db, library, @"H:\Lib\PackA\same_1.wav", "hash-same");
        AddFile(db, library, @"H:\Lib\PackA\same_2.wav", "hash-same");

        var analysis = db.Service.LoadPackagePairAnalysis();

        Assert.True(analysis.IsEmpty, "包内重复不该产生任何包对。");
        Assert.Equal(0, analysis.PackageCount);
    }

    // ============================================================
    // 5. 一个包可以同时对上很多个包（需求 §七 不是假想）
    // ============================================================
    [Fact]
    public void Analysis_OnePackageCanPairWithManyOthers()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "shared");
        AddPackage(db, library, "PackB", "shared");
        AddPackage(db, library, "PackC", "shared");
        AddPackage(db, library, "PackD", "shared");

        var analysis = db.Service.LoadPackagePairAnalysis();

        // 4 个包两两配对 = 6 对，不是「合并成一个大组」
        Assert.Equal(6, analysis.PairCount);

        var packA = analysis.FindPackage(@"H:\Lib\PackA");
        Assert.NotNull(packA);
        Assert.Equal(3, packA!.PartnerCount);
    }

    // ============================================================
    // 6. 每一对只出现一次（不会既 (A,B) 又 (B,A)）
    // ============================================================
    [Fact]
    public void Analysis_ReportsEachPairExactlyOnce()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "shared");
        AddPackage(db, library, "PackB", "shared");

        var analysis = db.Service.LoadPackagePairAnalysis();

        var pair = Assert.Single(analysis.Pairs);
        Assert.True(
            string.CompareOrdinal(pair.PackagePathA, pair.PackagePathB) < 0,
            "A 必须排在 B 前面，否则同一对会出现两次。");
    }

    // ============================================================
    // 7. 【需求 §三】包自己的文件数 与 两边共有的重复数 必须分开
    // ============================================================
    [Fact]
    public void Analysis_SeparatesPackageFileCountFromSharedCount()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // A 有 5 个音频，其中只有 2 个和 B 重复
        AddPackage(db, library, "PackA", "shared-0", "shared-1", "only-a0", "only-a1", "only-a2");
        AddPackage(db, library, "PackB", "shared-0", "shared-1", "only-b0");

        var analysis = db.Service.LoadPackagePairAnalysis();

        var pair = Assert.Single(analysis.Pairs);
        Assert.Equal(2, pair.SharedFileCount);   // 共有的重复
        Assert.Equal(5, pair.FileCountA);        // A 自己的总数
        Assert.Equal(3, pair.FileCountB);        // B 自己的总数

        // 只重复了一部分 —— 删掉整个 A 会连带删掉 3 个不重复的
        Assert.True(pair.IsPartialOverlap);
        Assert.False(pair.CoversAllOfA);
        Assert.Equal(3, pair.UnsharedFileCountA);
    }

    // ============================================================
    // 8. 重复数按【不同 Hash】算，不按文件行数算
    //
    //    A 里同一个 Hash 有两份，B 里一份 → 共有的重复是 1 种，不是 2 行。
    // ============================================================
    [Fact]
    public void Analysis_CountsDistinctHashes_NotRows()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\copy_1.wav", "hash-x");
        AddFile(db, library, @"H:\Lib\PackA\copy_2.wav", "hash-x");
        AddFile(db, library, @"H:\Lib\PackB\only.wav", "hash-x");

        var analysis = db.Service.LoadPackagePairAnalysis();

        var pair = Assert.Single(analysis.Pairs);
        Assert.Equal(1, pair.SharedFileCount);
        Assert.Equal(2, pair.FileCountA);
        Assert.Equal(1, pair.FileCountB);
    }

    // ============================================================
    // 9. 只有 ACTIVE 的文件参与
    // ============================================================
    [Fact]
    public void Analysis_IgnoresFilesThatAreNotActive()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "hash-0", "hash-1");
        AddPackage(db, library, "PackB", "hash-0", "hash-1");

        // 把 B 里的 hash-1 标成已删除（例如它已经被清理进回收站了）
        var deleted = db.Service.GetFilesByHash("hash-1");
        Assert.Equal(2, deleted.Count);
        db.Service.UpdateFileStatus(deleted[1].Id, FileStatuses.Deleted);

        var analysis = db.Service.LoadPackagePairAnalysis();

        var pair = Assert.Single(analysis.Pairs);
        Assert.Equal(1, pair.SharedFileCount);
        Assert.Equal(2, pair.FileCountA);
        Assert.Equal(1, pair.FileCountB);
    }

    // ============================================================
    // 10. 还没算 Hash 的文件不参与配对
    // ============================================================
    [Fact]
    public void Analysis_IgnoresFilesWithoutHash()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\a.wav", null);
        AddFile(db, library, @"H:\Lib\PackB\b.wav", null);

        var analysis = db.Service.LoadPackagePairAnalysis();

        Assert.True(analysis.IsEmpty);
    }

    // ============================================================
    // 11. 【一致性】包视图与包对视图不可能互相矛盾
    // ============================================================
    [Fact]
    public void PackageView_IsAlwaysConsistentWithPairView()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "s0", "s1");
        AddPackage(db, library, "PackB", "s0", "s1", "s2");
        AddPackage(db, library, "PackC", "s2");
        AddPackage(db, library, "PackD", "s0");

        var analysis = db.Service.LoadPackagePairAnalysis();

        // 两个视图里的包集合必须完全相同
        var fromPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in analysis.Pairs)
        {
            fromPairs.Add(pair.PackagePathA);
            fromPairs.Add(pair.PackagePathB);
        }

        var fromView = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in analysis.Packages)
        {
            fromView.Add(package.PackagePath);
        }

        Assert.Equal(fromPairs, fromView);

        // 每个包的「对手数」必须等于它在包对里出现的次数
        var degree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in analysis.Pairs)
        {
            degree[pair.PackagePathA] = degree.GetValueOrDefault(pair.PackagePathA) + 1;
            degree[pair.PackagePathB] = degree.GetValueOrDefault(pair.PackagePathB) + 1;
        }

        foreach (var package in analysis.Packages)
        {
            Assert.Equal(degree.GetValueOrDefault(package.PackagePath), package.PartnerCount);
        }
    }

    // ============================================================
    // 12. 【需求 §四】按 Hash 配对，不是按文件名配对
    // ============================================================
    [Fact]
    public void Comparison_PairsByHash_NotByFilename()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 内容一样但名字完全不同
        AddFile(db, library, @"H:\Lib\PackA\Impact_01.wav", "hash-1");
        AddFile(db, library, @"H:\Lib\PackB\冲击01.wav", "hash-1");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        var pair = Assert.Single(comparison.Pairs);
        Assert.Equal("Impact_01.wav", pair.FilenameInA);
        Assert.Equal("冲击01.wav", pair.FilenameInB);
        Assert.True(pair.NamesDiffer);
        Assert.Equal(1, comparison.NameDifferenceCount);
        Assert.Equal(1, comparison.TotalSharedFileCount);
    }

    // ============================================================
    // 13. 反过来：名字一样但内容不同，不能被配成一对
    // ============================================================
    [Fact]
    public void Comparison_DoesNotPairFilesThatOnlyShareAName()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\same_name.wav", "hash-a");
        AddFile(db, library, @"H:\Lib\PackB\same_name.wav", "hash-b");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        Assert.Empty(comparison.Pairs);
        Assert.Equal(0, comparison.TotalSharedFileCount);
    }

    // ============================================================
    // 14. 【需求 §十三】Hash 相同但属性不同 → 必须暴露
    // ============================================================
    [Fact]
    public void Comparison_SurfacesAttributeDifferences()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\a.wav", "hash-1", sampleRate: 48_000, bitDepth: 24);
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "hash-1", sampleRate: 44_100, bitDepth: 24);

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        var pair = Assert.Single(comparison.Pairs);
        Assert.True(pair.AttributesDiffer);
        Assert.Equal(["采样率"], pair.DifferingFields);
        Assert.Equal(1, comparison.AttributeDifferenceCount);
        Assert.False(pair.MetadataIncomplete);
    }

    // ============================================================
    // 15. 【诚实性】metadata 没读出来，不能算成「属性不同」
    //
    //    这是最容易写错、后果最糟的一条：如果把 null 当成「不同」，
    //    那么补读完成之前界面上【每一对】都会被标成「属性不同」——
    //    一个 100% 误报的提示比没有提示更糟。
    // ============================================================
    [Fact]
    public void Comparison_MissingMetadata_IsReportedAsUnknown_NotAsDifference()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // 真实库现在的样子：metadata 六列全是 NULL
        AddFile(db, library, @"H:\Lib\PackA\a.wav", "hash-1");
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "hash-1");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        var pair = Assert.Single(comparison.Pairs);
        Assert.False(pair.AttributesDiffer, "两边都没读过，不能说它们不同。");
        Assert.True(pair.MetadataIncomplete, "但必须如实说「还不知道」。");
        Assert.Equal(0, comparison.AttributeDifferenceCount);
        Assert.Equal(1, comparison.MetadataIncompleteCount);
    }

    // ============================================================
    // 16. 一边有一边没有，同样算「未知」，不算「不同」
    // ============================================================
    [Fact]
    public void Comparison_OneSidedMetadata_IsUnknown_NotDifferent()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\a.wav", "hash-1", sampleRate: 48_000);
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "hash-1");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        var pair = Assert.Single(comparison.Pairs);
        Assert.False(pair.AttributesDiffer);
        Assert.True(pair.MetadataIncomplete);
    }

    // ============================================================
    // 17. 【需求 §十二】包格式一致性
    // ============================================================
    [Fact]
    public void Comparison_DetectsMixedFormats()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\Pure\a.wav", "h-a");
        AddFile(db, library, @"H:\Lib\Pure\b.wav", "h-b");

        AddFile(db, library, @"H:\Lib\Mixed\a.wav", "h-a");
        AddFile(db, library, @"H:\Lib\Mixed\b.mp3", "h-b");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\Pure", @"H:\Lib\Mixed");

        Assert.True(comparison.PackageA.Formats.IsUniform);
        Assert.Equal(".wav", comparison.PackageA.Formats.PrimaryExtension);
        Assert.StartsWith("✓ 一致", comparison.PackageA.Formats.Describe(), StringComparison.Ordinal);

        Assert.True(comparison.PackageB.Formats.IsMixed);
        Assert.StartsWith("⚠ 混合格式", comparison.PackageB.Formats.Describe(), StringComparison.Ordinal);
    }

    // ============================================================
    // 18. 两侧各自持有自己的路径（需求 §五：两边都要能打开文件夹）
    // ============================================================
    [Fact]
    public void Comparison_ExposesBothPackagePathsIndependently()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\a.wav", "hash-1");
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "hash-1");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        Assert.Equal(@"H:\Lib\PackA", comparison.PackageA.PackagePath);
        Assert.Equal(@"H:\Lib\PackB", comparison.PackageB.PackagePath);
        Assert.Equal("PackA", comparison.PackageA.Name);
        Assert.Equal("PackB", comparison.PackageB.Name);
        Assert.NotEqual(comparison.PackageA.PackagePath, comparison.PackageB.PackagePath);
    }

    // ============================================================
    // 19. 明细被上限截断时必须如实标记
    // ============================================================
    [Fact]
    public void Comparison_ReportsTruncation()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        for (var index = 0; index < 10; index++)
        {
            AddFile(db, library, $@"H:\Lib\PackA\a{index}.wav", $"hash-{index}");
            AddFile(db, library, $@"H:\Lib\PackB\a{index}.wav", $"hash-{index}");
        }

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB", limit: 4);

        Assert.True(comparison.Truncated);
        Assert.Equal(4, comparison.ShownPairCount);

        // 总数必须仍然是真实的 10，而不是被截断后的 4
        Assert.Equal(10, comparison.TotalSharedFileCount);
    }

    // ============================================================
    // 20. 【只读】对比查询绝不改动数据库
    // ============================================================
    [Fact]
    public void Comparison_IsReadOnly()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, @"H:\Lib\PackA\a.wav", "hash-1");
        AddFile(db, library, @"H:\Lib\PackB\a.wav", "hash-1");

        var filesBefore = db.Service.GetFilesByLibrary(library).Count;

        db.Service.LoadPackagePairAnalysis();
        db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        Assert.Equal(filesBefore, db.Service.GetFilesByLibrary(library).Count);
        Assert.Empty(db.Service.GetUndoableRecycleBatches());
    }

    // ============================================================
    // 21. 分析可以重复调用（临时表必须被清理干净）
    //
    //    临时表是【按连接】存在的，而连接会被放回池里。
    //    如果收尾时忘了 DROP，第二次调用就会撞上「表已存在」。
    // ============================================================
    [Fact]
    public void Analysis_CanBeCalledRepeatedly()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "hash-0", "hash-1");
        AddPackage(db, library, "PackB", "hash-0", "hash-1");

        var first = db.Service.LoadPackagePairAnalysis();
        var second = db.Service.LoadPackagePairAnalysis();
        var third = db.Service.LoadPackagePairAnalysis();

        Assert.Equal(1, first.PairCount);
        Assert.Equal(first.PairCount, second.PairCount);
        Assert.Equal(first.PairCount, third.PairCount);
    }

    // ============================================================
    // 22. 分析结果里的路径必须能直接喂回对比查询
    //
    //    这是踩过的一个坑：分析返回的包路径【不带】结尾反斜杠，
    //    而对比查询如果按「目录前缀」去补一个，就永远匹配不上，
    //    表现为「一对包都打不开」而且不报错。
    // ============================================================
    [Fact]
    public void Comparison_AcceptsPathsReturnedByAnalysis()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddPackage(db, library, "PackA", "hash-0", "hash-1");
        AddPackage(db, library, "PackB", "hash-0", "hash-1");

        var analysis = db.Service.LoadPackagePairAnalysis();
        var pair = Assert.Single(analysis.Pairs);

        // 原样把分析给出的路径喂回去
        var comparison = db.Service.GetPackageComparison(pair.PackagePathA, pair.PackagePathB);

        Assert.Equal(2, comparison.TotalSharedFileCount);
        Assert.Equal(2, comparison.ShownPairCount);
        Assert.Equal(2, comparison.PackageA.FileCount);
        Assert.Equal(2, comparison.PackageB.FileCount);

        // 带结尾反斜杠也必须能匹配上（用户可能从别处拷来一个带斜杠的路径）
        var withSlash = db.Service.GetPackageComparison(
            pair.PackagePathA + @"\", pair.PackagePathB + @"\");

        Assert.Equal(2, withSlash.TotalSharedFileCount);
    }

    // ============================================================
    // 23. 包内自重复不影响「共有重复」的计数
    // ============================================================
    [Fact]
    public void Comparison_InternalDuplicatesDoNotInflateSharedCount()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        // A 里同一个 Hash 两份，B 里一份
        AddFile(db, library, @"H:\Lib\PackA\x1.wav", "hash-x");
        AddFile(db, library, @"H:\Lib\PackA\x2.wav", "hash-x");
        AddFile(db, library, @"H:\Lib\PackB\x.wav", "hash-x");

        var comparison = db.Service.GetPackageComparison(@"H:\Lib\PackA", @"H:\Lib\PackB");

        Assert.Equal(1, comparison.TotalSharedFileCount);
        Assert.Equal(2, comparison.PackageA.FileCount);
        Assert.Equal(1, comparison.PackageA.HashedFileCount);
    }

    // ============================================================
    // 24. AudioAttributes 的 null 语义（值对象本身的单元测试）
    // ============================================================
    [Fact]
    public void AudioAttributes_TreatsUnknownValuesAsNotDifferent()
    {
        var unknown = AudioAttributes.Empty;
        var known = new AudioAttributes(1.0, 48_000, 24, 2, "WAV", 1_536);

        Assert.True(unknown.IsEmpty);
        Assert.False(known.IsEmpty);

        // 空 vs 有值 = 未知，不是「不同」
        Assert.False(unknown.DiffersFrom(known));
        Assert.False(known.DiffersFrom(unknown));

        // 两个都空 = 一样（都未知）
        Assert.False(unknown.DiffersFrom(AudioAttributes.Empty));

        // 两边都有值且不同 = 不同
        var different = known with { SampleRate = 44_100 };
        Assert.True(known.DiffersFrom(different));
        Assert.Equal(["采样率"], known.DifferingFieldsFrom(different));

        // 时长用容差比较，浮点误差不算不同
        Assert.False(known.DiffersFrom(known with { Duration = 1.0000001 }));
    }

    // ============================================================
    // 夹具
    // ============================================================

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
        string status = FileStatuses.Active,
        double? duration = null,
        int? sampleRate = null,
        int? bitDepth = null,
        int? channels = null,
        string? format = null,
        int? bitrate = null)
    {
        var filename = Path.GetFileName(fullPath);

        db.Service.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = fullPath,

            // 不变量：Filename 必须恰好是 FullPath 的最后一段，
            // 否则父目录会算错（产品代码依赖这一点）
            Filename = filename,
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = size,
            ModifiedTime = new DateTime(2026, 1, 2),
            Duration = duration,
            SampleRate = sampleRate,
            BitDepth = bitDepth,
            Channels = channels,
            Format = format,
            Bitrate = bitrate,
            FileHash = hash,
            Status = status,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }
}
