using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Tests;

/// <summary>
/// Stage 6 · 重复组语义与分页确定性的测试。
///
/// ============================================================
/// 【为什么 Stage 6 还要测这些】
/// ============================================================
/// Stage 6 的界面把「重复组」当成了用户做决定的基本单位：
/// 点开一组 → 看到组内文件 → 标记保留哪一份。
///
/// 于是 Stage 5 里那些「只是查一查」的性质，到了 Stage 6 变成了
/// 【用户做决定的依据】：
///
///   · 如果分组口径松了（把 UNREADABLE 也算进来），
///     用户会在一组「其实并不完全一样」的文件里做选择；
///   · 如果分页顺序不稳定，用户翻到第 3 页会看到第 1 页已经看过的组，
///     而有的组永远看不到 —— 他会以为「都看过了」；
///   · 如果组内文件不都来自同一个 SHA-256，
///     那「保留一份、其余是重复」这个前提本身就是错的。
///
/// 所以这些不是「重复劳动」，而是把 Stage 5 的语义
/// 从「查得对」升级成「可以拿来做决定」。
///
/// ============================================================
/// 【安全】
/// ============================================================
/// 全部使用 <see cref="ScanFixture"/>（临时数据库 + 临时目录）。
/// </summary>
public class DuplicateGroupStage6Tests
{
    // ============================================================
    // 分组口径：UNREADABLE 不参与
    // ============================================================

    /// <summary>
    /// 读不出来的文件（UNREADABLE）不能被算作一份「内容相同的副本」。
    ///
    /// 用 <c>MarkFileUnreadable</c> 而不是手工改状态：
    /// 这正是 Hash 任务遇到读不了的文件时会走的路径，
    /// 保证测的是真实行为，不是一个人造状态。
    /// </summary>
    [Fact]
    public async Task UnreadableCopies_AreExcludedFromTheGroup()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 3, size: 5000, fill: 61);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        Assert.Equal(1, (await fixture.Files.GetDuplicateGroupsAsync(1, 50)).TotalCount);

        var target = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(f => f.Filename == "dup_1.wav");
        fixture.Db.MarkFileUnreadable(target.Id);

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(1, groups.TotalCount);
        Assert.Equal(2, groups.Items[0].CopyCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(2, summary.FileCount);
        Assert.Equal(5000L, summary.RecoverableBytes);
    }

    /// <summary>一份都读不出来的时候，这个 Hash 就不再是重复组。</summary>
    [Fact]
    public async Task Group_Disappears_WhenEveryCopyIsUnreadable()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "gone", count: 2, size: 2000, fill: 62);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        foreach (var file in fixture.Db.GetFilesByLibrary(fixture.Library.Id))
        {
            fixture.Db.MarkFileUnreadable(file.Id);
        }

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.FileCount);
        Assert.Equal(0, summary.RecoverableBytes);
    }

    // ============================================================
    // 组内文件：必须真的是「同一份内容」
    // ============================================================

    /// <summary>
    /// 组内每一个文件的 Hash 都必须和组的 Hash 完全一致。
    ///
    /// 这条是「保留一份、其余是重复」这个前提的地基。
    /// 只要有一个文件的 Hash 对不上，用户的整个决定就是错的。
    /// </summary>
    [Fact]
    public async Task GroupFiles_AllShareTheSameHashAsTheGroup()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "kick", count: 4, size: 3000, fill: 63);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);
        var files = await fixture.Files.GetFilesByHashAsync(group.FileHash);

        Assert.Equal(4, files.Count);
        Assert.Equal(group.CopyCount, files.Count);

        // 每一个都真的带着这个 Hash，而且都不是 NULL
        Assert.All(files, file =>
        {
            Assert.False(string.IsNullOrEmpty(file.FileHash));
            Assert.Equal(group.FileHash, file.FileHash);
        });

        // 内容相同 ⇒ 大小必然相同
        Assert.All(files, file => Assert.Equal(group.FileSize, file.FileSize));

        // 主键不重复（同一份文件不会被列两次）
        Assert.Equal(files.Count, files.Select(f => f.Id).Distinct().Count());
    }

    /// <summary>
    /// 组内文件里不能混进 MISSING / DELETED / UNREADABLE。
    ///
    /// 这条守的是「界面上列出来的每一份，都是用户真的能去处理的文件」——
    /// 如果一个已经不存在的文件被列在里面，用户可能会选它当保留，
    /// 结果就是「保留了唯一删掉的那一份」。
    /// </summary>
    [Fact]
    public async Task GroupFiles_ContainNoMissingDeletedOrUnreadableCopies()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 5, size: 4000, fill: 64);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var all = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .OrderBy(f => f.Filename, StringComparer.Ordinal)
            .ToList();

        // dup_1 删掉（下次扫描会变成 MISSING）、dup_2 手工置 DELETED、dup_3 置 UNREADABLE
        File.Delete(fixture.Directory.Combine("dup_1.wav"));
        fixture.Db.UpdateFileStatus(all.Single(f => f.Filename == "dup_2.wav").Id, FileStatuses.Deleted);
        fixture.Db.MarkFileUnreadable(all.Single(f => f.Filename == "dup_3.wav").Id);

        await fixture.ScanAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);
        Assert.Equal(2, group.CopyCount);

        var files = await fixture.Files.GetFilesByHashAsync(group.FileHash);

        Assert.Equal(2, files.Count);
        Assert.All(files, file => Assert.Equal(FileStatuses.Active, file.Status));

        // 剩下的一定是没被动过的那两份
        Assert.Equal(
            new[] { "dup_0.wav", "dup_4.wav" },
            files.Select(f => f.Filename).OrderBy(n => n, StringComparer.Ordinal));
    }

    /// <summary>没算过 Hash 的文件不可能出现在任何组里（Hash 为 NULL，无从匹配）。</summary>
    [Fact]
    public async Task GroupFiles_NeverIncludeFilesWithoutAHash()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 3, size: 2500, fill: 65);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 新加一个文件，只扫描不算 Hash
        fixture.Directory.CreateFile("no_hash.wav", sizeInBytes: 2500, fill: 65);
        await fixture.ScanAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);
        var files = await fixture.Files.GetFilesByHashAsync(group.FileHash);

        Assert.Equal(3, files.Count);
        Assert.DoesNotContain(files, f => f.Filename == "no_hash.wav");
        Assert.All(files, f => Assert.False(string.IsNullOrEmpty(f.FileHash)));
    }

    // ============================================================
    // 分页确定性
    // ============================================================

    /// <summary>
    /// 同一页查两次，顺序必须一模一样。
    ///
    /// 排序不稳定的话，用户翻页时会出现「同一个组在两页上都出现」
    /// 或者「某个组哪一页都看不到」——而他会以为自己已经看过全部了。
    /// </summary>
    [Fact]
    public async Task DuplicateGroupPaging_IsDeterministicAcrossRepeatedPasses()
    {
        using var fixture = new ScanFixture();

        await SeedGroupsAsync(fixture, groupCount: 25);

        var first = await ReadAllGroupsAsync(fixture, pageSize: 7);
        var second = await ReadAllGroupsAsync(fixture, pageSize: 7);

        Assert.Equal(25, first.Count);

        // 两次完整翻页，顺序完全一致
        Assert.Equal(
            first.Select(g => g.FileHash),
            second.Select(g => g.FileHash));

        // 单页重复查询也一样
        var page1 = await fixture.Files.GetDuplicateGroupsAsync(2, 7);
        var page2 = await fixture.Files.GetDuplicateGroupsAsync(2, 7);

        Assert.Equal(
            page1.Items.Select(g => g.FileHash),
            page2.Items.Select(g => g.FileHash));
    }

    /// <summary>
    /// 分页顺序必须满足文档里写的契约：可释放空间从大到小，相同则按 Hash 升序。
    ///
    /// 有了这个全序（Hash 是分组键，组间不会重复），
    /// 分页才是稳定的 —— 这也是【不需要】为分页新增索引的原因。
    /// </summary>
    [Fact]
    public async Task DuplicateGroupPaging_FollowsTheDocumentedOrder()
    {
        using var fixture = new ScanFixture();

        await SeedGroupsAsync(fixture, groupCount: 25);

        var all = await ReadAllGroupsAsync(fixture, pageSize: 6);
        Assert.Equal(25, all.Count);

        // 可释放空间单调不增
        for (var i = 1; i < all.Count; i++)
        {
            Assert.True(
                all[i - 1].WastedBytes >= all[i].WastedBytes,
                $"第 {i} 组的可释放空间比前一组大，排序不对。");
        }

        // 可释放空间相同的相邻组，按 Hash 升序
        for (var i = 1; i < all.Count; i++)
        {
            if (all[i - 1].WastedBytes != all[i].WastedBytes)
            {
                continue;
            }

            Assert.True(
                string.CompareOrdinal(all[i - 1].FileHash, all[i].FileHash) < 0,
                "可释放空间相同的两组没有按 Hash 升序排列，排序不是全序。");
        }
    }

    /// <summary>
    /// 把每一页拼起来，必须不重不漏地覆盖所有组 —— 而且页大小除不尽时要正确收尾。
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(25)]
    [InlineData(50)]
    public async Task DuplicateGroupPaging_CoversEveryGroupExactlyOnce(int pageSize)
    {
        using var fixture = new ScanFixture();

        await SeedGroupsAsync(fixture, groupCount: 25);

        var all = await ReadAllGroupsAsync(fixture, pageSize);

        Assert.Equal(25, all.Count);
        Assert.Equal(25, all.Select(g => g.FileHash).Distinct().Count());

        // 和「一次性拿到全部组」的结果完全一致（25 组小于单页上限，可以一次查完）
        var single = await fixture.Files.GetDuplicateGroupsAsync(1, 1000);
        Assert.Equal(
            single.Items.Select(g => g.FileHash),
            all.Select(g => g.FileHash));
    }

    /// <summary>统计数字和「把每一页翻完」得到的数字必须一致。</summary>
    [Fact]
    public async Task Summary_MatchesWalkingEveryPage_ForStage6Groups()
    {
        using var fixture = new ScanFixture();

        await SeedGroupsAsync(fixture, groupCount: 25);

        var all = await ReadAllGroupsAsync(fixture, pageSize: 4);
        var summary = await fixture.Files.GetDuplicateSummaryAsync();

        Assert.Equal(all.Count, summary.GroupCount);
        Assert.Equal(all.Sum(g => g.CopyCount), summary.FileCount);
        Assert.Equal(all.Sum(g => g.WastedBytes), summary.RecoverableBytes);
    }

    // ============================================================
    // 辅助
    // ============================================================

    /// <summary>
    /// 造 <paramref name="groupCount"/> 个重复组，每组的份数和单文件大小都不一样。
    ///
    /// 大小和份数交错，是为了让「可释放空间」有重复也有区分度 ——
    /// 只有这样才能真正验证排序是全序，而不是碰巧。
    /// </summary>
    private static async Task SeedGroupsAsync(ScanFixture fixture, int groupCount)
    {
        for (var i = 0; i < groupCount; i++)
        {
            var copies = 2 + (i % 4);          // 2 ~ 5 份
            var size = 1000 + (i % 5) * 500;   // 1000 ~ 3000 字节

            for (var copy = 0; copy < copies; copy++)
            {
                fixture.Directory.CreateFile(
                    $"g{i:D3}_{copy}.wav",
                    sizeInBytes: size,
                    fill: (byte)(i + 1));
            }
        }

        // 一个独一无二的文件，不该出现在任何组里
        fixture.Directory.CreateFile("unique.wav", sizeInBytes: 7777, fill: 250);

        await fixture.ScanAsync();
        await fixture.HashAsync();
    }

    /// <summary>按指定页大小翻完所有页，返回按显示顺序排列的组。</summary>
    private static async Task<List<DuplicateHashGroup>> ReadAllGroupsAsync(
        ScanFixture fixture,
        int pageSize)
    {
        var all = new List<DuplicateHashGroup>();
        var page = 1;

        while (true)
        {
            var result = await fixture.Files.GetDuplicateGroupsAsync(page, pageSize);

            if (result.Items.Count == 0)
            {
                break;
            }

            all.AddRange(result.Items);

            if (page >= result.TotalPages)
            {
                break;
            }

            page++;

            // 防呆：分页实现出错时不要变成死循环
            Assert.True(page <= 1000, "翻页没有终止，分页实现可能有问题。");
        }

        return all;
    }

    /// <summary>创建 <paramref name="count"/> 个内容完全相同的文件。</summary>
    private static void CreateCopies(ScanFixture fixture, string prefix, int count, int size, byte fill)
    {
        for (var i = 0; i < count; i++)
        {
            fixture.Directory.CreateFile($"{prefix}_{i}.wav", sizeInBytes: size, fill: fill);
        }
    }
}
