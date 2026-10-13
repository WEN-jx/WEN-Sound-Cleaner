using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Tests;

/// <summary>
/// Stage 5 · 精确重复检测（SHA-256）的测试。
///
/// ============================================================
/// 【本阶段唯一成立的重复判定标准】
/// ============================================================
///     FileHash 完全相同 + Status = ACTIVE + FileHash 非 NULL
///
/// 下面每一个测试都在反复确认这条规则：
///   · 文件名相同、大小相同、目录结构相似 —— 都不算重复；
///   · 只有内容（SHA-256）完全一致才算；
///   · MISSING / DELETED / 没算过 Hash 的文件一律不参与。
///
/// ============================================================
/// 【安全】
/// ============================================================
/// 全部使用 <see cref="ScanFixture"/>（临时数据库 + 临时目录），
/// 绝不会读写 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
public class DuplicateDetectionTests
{
    // ============================================================
    // 1. 两个相同文件
    // ============================================================

    [Fact]
    public async Task TwoIdenticalFiles_FormOneGroupWithTwoFiles()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 4000, fill: 7);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 4000, fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(1, groups.TotalCount);

        var group = Assert.Single(groups.Items);
        Assert.Equal(2, group.CopyCount);
        Assert.Equal(4000L, group.FileSize);
        Assert.Equal(4000L, group.WastedBytes);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(1, summary.GroupCount);
        Assert.Equal(2, summary.FileCount);
        Assert.Equal(4000L, summary.RecoverableBytes);
    }

    // ============================================================
    // 2. 三个相同文件
    // ============================================================

    [Fact]
    public async Task ThreeIdenticalFiles_FormOneGroupWithRecoverableTwoCopies()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "kick", count: 3, size: 5000, fill: 11);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(1, groups.TotalCount);

        var group = Assert.Single(groups.Items);
        Assert.Equal(3, group.CopyCount);

        // 3 份只留 1 份 → 省下 2 份
        Assert.Equal(10_000L, group.WastedBytes);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(1, summary.GroupCount);
        Assert.Equal(3, summary.FileCount);
        Assert.Equal(10_000L, summary.RecoverableBytes);
    }

    // ============================================================
    // 3. 内容只改变 1 个字节
    // ============================================================

    /// <summary>
    /// 两个文件大小完全一样、只差最后 1 个字节 —— 必须判定为「不重复」。
    /// 这条测试守的是「按内容而不是按大小判重」。
    /// </summary>
    [Fact]
    public async Task FilesDifferingByOneByte_HaveDifferentHashesAndNoGroups()
    {
        using var fixture = new ScanFixture();

        var content = new byte[4096];
        Array.Fill(content, (byte)0x5A);

        fixture.Directory.CreateFileFromBytes("original.wav", content);

        // 复制一份，只把最后一个字节改掉
        var modified = (byte[])content.Clone();
        modified[^1] = 0x5B;
        fixture.Directory.CreateFileFromBytes("one_byte_off.wav", modified);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 大小必须一致，否则这条测试就退化成「按大小判重」了
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Equal(4096L, f.FileSize));

        // 两个不同的 Hash，零个重复组
        var hashes = files.Select(f => f.FileHash).Distinct().ToList();
        Assert.Equal(2, hashes.Count);

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.FileCount);
        Assert.Equal(0, summary.RecoverableBytes);
    }

    // ============================================================
    // 4. 同名但内容不同
    // ============================================================

    [Fact]
    public async Task SameFilenameInDifferentFolders_WithDifferentContent_IsNotDuplicate()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "door.wav"), sizeInBytes: 3000, fill: 1);
        fixture.Directory.CreateFile(Path.Combine("B", "door.wav"), sizeInBytes: 3000, fill: 2);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);

        // 顺便确认：文件名确实相同（否则这条测试没有测到想测的东西）
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Equal("door.wav", f.Filename));
    }

    // ============================================================
    // 5. 大小相同但内容不同
    // ============================================================

    [Fact]
    public async Task SameFileSize_WithDifferentContent_IsNotDuplicate()
    {
        using var fixture = new ScanFixture();

        // 大小都是 8192，内容完全不同
        fixture.Directory.CreateFile("same_size_1.wav", sizeInBytes: 8192, fill: 100);
        fixture.Directory.CreateFile("same_size_2.wav", sizeInBytes: 8192, fill: 200);
        fixture.Directory.CreateFile("same_size_3.wav", sizeInBytes: 8192, fill: 200);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        // 只有 2 和 3 重复，1 不算
        Assert.Equal(1, groups.TotalCount);
        Assert.Equal(2, groups.Items[0].CopyCount);
        Assert.Equal(8192L, groups.Items[0].FileSize);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(2, summary.FileCount);
        Assert.Equal(8192L, summary.RecoverableBytes);
    }

    // ============================================================
    // 6. 一个副本变成 MISSING
    // ============================================================

    [Fact]
    public async Task MissingCopies_AreExcludedFromTheGroup()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 3, size: 5000, fill: 9);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        Assert.Equal(3, (await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items[0].CopyCount);

        // 从磁盘上删掉一份，重新扫描 → 它变成 MISSING
        File.Delete(fixture.Directory.Combine("dup_0.wav"));
        await fixture.ScanAsync();

        // 记录还在，状态是 MISSING，Hash 仍然保留
        var record = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(f => f.Filename == "dup_0.wav");
        Assert.Equal(FileStatuses.Missing, record.Status);
        Assert.NotNull(record.FileHash);

        // 但重复组里只剩下 2 份 ACTIVE
        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(1, groups.TotalCount);
        Assert.Equal(2, groups.Items[0].CopyCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(2, summary.FileCount);
        Assert.Equal(5000L, summary.RecoverableBytes);
    }

    /// <summary>如果一份都没了（全部 MISSING），这个 Hash 就不再是重复组。</summary>
    [Fact]
    public async Task Group_Disappears_WhenEveryCopyIsMissing()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "gone", count: 2, size: 2000, fill: 3);

        await fixture.ScanAsync();
        await fixture.HashAsync();
        Assert.Equal(1, (await fixture.Files.GetDuplicateGroupsAsync(1, 50)).TotalCount);

        File.Delete(fixture.Directory.Combine("gone_0.wav"));
        File.Delete(fixture.Directory.Combine("gone_1.wav"));
        await fixture.ScanAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);
    }

    // ============================================================
    // 7. 一个副本变成 DELETED
    // ============================================================

    [Fact]
    public async Task DeletedCopies_AreExcludedFromTheGroup()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 3, size: 5000, fill: 13);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 手工把其中一份标记为 DELETED（模拟 Stage 7 清理过的文件）
        var target = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(f => f.Filename == "dup_1.wav");
        Assert.True(fixture.Db.UpdateFileStatus(target.Id, FileStatuses.Deleted));

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(1, groups.TotalCount);
        Assert.Equal(2, groups.Items[0].CopyCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(2, summary.FileCount);
        Assert.Equal(5000L, summary.RecoverableBytes);
    }

    [Fact]
    public async Task Group_Disappears_WhenEveryCopyIsDeleted()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "gone", count: 2, size: 2000, fill: 4);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        foreach (var file in fixture.Db.GetFilesByLibrary(fixture.Library.Id))
        {
            fixture.Db.UpdateFileStatus(file.Id, FileStatuses.Deleted);
        }

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.RecoverableBytes);
    }

    // ============================================================
    // 8. FileHash 为 NULL
    // ============================================================

    [Fact]
    public async Task FilesWithoutHash_NeverParticipateInDuplicateDetection()
    {
        using var fixture = new ScanFixture();

        // 内容完全一样，但只扫描、不算 Hash
        CreateCopies(fixture, "dup", count: 2, size: 3000, fill: 5);

        await fixture.ScanAsync();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.FileCount);

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Equal(0, groups.TotalCount);

        // 算完 Hash 之后，同一批文件立刻变成一组重复
        await fixture.HashAsync();

        var afterHash = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(1, afterHash.GroupCount);
        Assert.Equal(2, afterHash.FileCount);
    }

    // ============================================================
    // 9. 多个重复组
    // ============================================================

    /// <summary>
    /// Hash A → 3 份（每组 4000 字节）
    /// Hash B → 2 份（每组 2000 字节）
    /// Hash C → 4 份（每组 6000 字节）
    ///
    /// 组数 = 3，文件数 = 9，可回收 = 2×4000 + 1×2000 + 3×6000 = 28000
    /// </summary>
    [Fact]
    public async Task MultipleGroups_AreAggregatedCorrectly()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "groupA", count: 3, size: 4000, fill: 41);
        CreateCopies(fixture, "groupB", count: 2, size: 2000, fill: 42);
        CreateCopies(fixture, "groupC", count: 4, size: 6000, fill: 43);

        // 一个独一无二的文件，不应该被算进去
        fixture.Directory.CreateFile("unique.wav", sizeInBytes: 4000, fill: 99);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();

        Assert.Equal(3, summary.GroupCount);
        Assert.Equal(9, summary.FileCount);
        Assert.Equal(28_000L, summary.RecoverableBytes);

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(3, groups.TotalCount);
        Assert.Equal(3 + 2 + 4, groups.Items.Sum(g => g.CopyCount));

        // 排序：可释放空间从大到小 → C(18000) > A(8000) > B(2000)
        Assert.Equal(new long[] { 18_000L, 8_000L, 2_000L }, groups.Items.Select(g => g.WastedBytes));
    }

    // ============================================================
    // 10. 分页
    // ============================================================

    /// <summary>
    /// 造 120 组重复（每组 2 份，内容各不相同），按每页 50 组翻 3 页。
    /// 必须一页不漏、一页不重。
    /// </summary>
    [Fact]
    public async Task GroupPaging_CoversEveryGroupExactlyOnce()
    {
        using var fixture = new ScanFixture();

        const int groupCount = 120;
        const int pageSize = 50;

        for (var group = 0; group < groupCount; group++)
        {
            // 每组用不同的填充字节 → 内容不同 → Hash 不同
            // 注意填充分布在 1..120，且文件大小统一为 1000，
            // 所以这些组之间【只可能】靠内容区分，不可能靠大小区分。
            CreateCopies(fixture, $"g{group:D3}", count: 2, size: 1000, fill: (byte)(group + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var firstPage = await fixture.Files.GetDuplicateGroupsAsync(1, pageSize);

        Assert.Equal(groupCount, firstPage.TotalCount);
        Assert.Equal(3, firstPage.TotalPages);
        Assert.Equal(pageSize, firstPage.Items.Count);
        Assert.False(firstPage.HasPrevious);
        Assert.True(firstPage.HasNext);

        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        var expectedPageSizes = new[] { 50, 50, 20 };

        for (var page = 1; page <= firstPage.TotalPages; page++)
        {
            var result = await fixture.Files.GetDuplicateGroupsAsync(page, pageSize);

            Assert.Equal(page, result.Page);
            Assert.Equal(expectedPageSizes[page - 1], result.Items.Count);

            foreach (var group in result.Items)
            {
                Assert.True(seenHashes.Add(group.FileHash), $"Hash {group.FileHash} 在两页里都出现了。");
            }
        }

        Assert.Equal(groupCount, seenHashes.Count);
    }

    [Fact]
    public async Task GroupPaging_LastPageHasRemainder()
    {
        using var fixture = new ScanFixture();

        for (var group = 0; group < 7; group++)
        {
            CreateCopies(fixture, $"g{group}", count: 2, size: 500, fill: (byte)(group + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var page = await fixture.Files.GetDuplicateGroupsAsync(3, 3);

        Assert.Equal(7, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.Single(page.Items);
        Assert.True(page.HasPrevious);
        Assert.False(page.HasNext);
    }

    // ============================================================
    // 11. Hash → 组内文件
    // ============================================================

    [Fact]
    public async Task GetFilesByHash_ReturnsEveryActiveCopyOfThatGroup()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "kick", count: 3, size: 7000, fill: 21);
        fixture.Directory.CreateFile("other.wav", sizeInBytes: 7000, fill: 22);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);
        var copies = await fixture.Files.GetFilesByHashAsync(group.FileHash);

        Assert.Equal(3, copies.Count);
        Assert.All(copies, f => Assert.Equal(group.FileHash, f.FileHash));
        Assert.All(copies, f => Assert.Equal(FileStatuses.Active, f.Status));

        // 组内文件必须来自不同的路径
        Assert.Equal(3, copies.Select(f => f.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>
    /// 组内文件查询必须和分组统计用同一套筛选条件，
    /// 否则会出现「标题写 3 份、下面列出 4 个」这种自相矛盾。
    /// </summary>
    [Fact]
    public async Task GetFilesByHash_DoesNotReturnMissingOrDeletedCopies()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "dup", count: 4, size: 2500, fill: 31);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        // 一份标记 DELETED
        fixture.Db.UpdateFileStatus(
            files.Single(f => f.Filename == "dup_0.wav").Id,
            FileStatuses.Deleted);

        // 一份从磁盘删掉 → MISSING
        File.Delete(fixture.Directory.Combine("dup_1.wav"));
        await fixture.ScanAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);
        Assert.Equal(2, group.CopyCount);

        var copies = await fixture.Files.GetFilesByHashAsync(group.FileHash);

        Assert.Equal(2, copies.Count);
        Assert.Equal(2, group.CopyCount);
    }

    [Fact]
    public async Task GetFilesByHash_RespectsTheLimit()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "many", count: 6, size: 1200, fill: 55);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var group = Assert.Single((await fixture.Files.GetDuplicateGroupsAsync(1, 50)).Items);

        var limited = await fixture.Files.GetFilesByHashAsync(group.FileHash, limit: 2);

        Assert.Equal(2, limited.Count);
        Assert.Equal(6, group.CopyCount);
    }

    // ============================================================
    // 统计口径一致性
    // ============================================================

    /// <summary>
    /// 摘要里的三个数字必须和「把所有分页走一遍」的结果完全一致。
    /// 这是防止两条 SQL 的筛选条件悄悄跑偏的最后一道保险。
    /// </summary>
    [Fact]
    public async Task Summary_MatchesWalkingEveryPage()
    {
        using var fixture = new ScanFixture();

        CreateCopies(fixture, "a", count: 2, size: 1000, fill: 1);
        CreateCopies(fixture, "b", count: 3, size: 2000, fill: 2);
        CreateCopies(fixture, "c", count: 5, size: 3000, fill: 3);
        CreateCopies(fixture, "d", count: 2, size: 4000, fill: 4);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();

        long groups = 0;
        long files = 0;
        long recoverable = 0;

        const int pageSize = 2;
        var totalPages = (await fixture.Files.GetDuplicateGroupsAsync(1, pageSize)).TotalPages;

        for (var page = 1; page <= totalPages; page++)
        {
            var result = await fixture.Files.GetDuplicateGroupsAsync(page, pageSize);

            foreach (var group in result.Items)
            {
                groups++;
                files += group.CopyCount;
                recoverable += group.FileSize * (group.CopyCount - 1);
            }
        }

        Assert.Equal(summary.GroupCount, groups);
        Assert.Equal(summary.FileCount, files);
        Assert.Equal(summary.RecoverableBytes, recoverable);
    }

    [Fact]
    public async Task EmptyLibrary_HasNoDuplicates()
    {
        using var fixture = new ScanFixture();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();

        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.FileCount);
        Assert.Equal(0, summary.RecoverableBytes);

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        Assert.Empty(groups.Items);
        Assert.Equal(0, groups.TotalCount);
        Assert.Equal(0, groups.TotalPages);
    }

    /// <summary>每个文件都独一无二时，不应该产生任何重复组。</summary>
    [Fact]
    public async Task AllUniqueFiles_ProduceNoGroups()
    {
        using var fixture = new ScanFixture();

        for (var i = 0; i < 30; i++)
        {
            fixture.Directory.CreateFile($"unique-{i:D3}.wav", sizeInBytes: 1000, fill: (byte)(i + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();

        Assert.Equal(0, summary.GroupCount);
        Assert.Equal(0, summary.FileCount);
        Assert.Equal(0, summary.RecoverableBytes);
    }

    // ============================================================
    // 辅助
    // ============================================================

    /// <summary>创建 <paramref name="count"/> 个内容完全相同的文件。</summary>
    private static void CreateCopies(ScanFixture fixture, string prefix, int count, int size, byte fill)
    {
        for (var i = 0; i < count; i++)
        {
            fixture.Directory.CreateFile($"{prefix}_{i}.wav", sizeInBytes: size, fill: fill);
        }
    }
}
