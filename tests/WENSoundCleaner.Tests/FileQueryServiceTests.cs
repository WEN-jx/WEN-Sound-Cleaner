using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 分页查询 / 重复分组 / 统计摘要的测试。
///
/// 这些是「33 万条记录也不能把界面拖垮」在代码层面的保障：
/// 任何一次查询都只能拿到一页，聚合全部由 SQLite 做。
/// </summary>
public class FileQueryServiceTests
{
    /// <summary>造一个有 25 个文件的音频库，方便测翻页边界。</summary>
    private static async Task<ScanFixture> CreateFixtureAsync(int fileCount = 25)
    {
        var fixture = new ScanFixture();

        for (var i = 0; i < fileCount; i++)
        {
            // 大小各不相同，方便验证排序
            fixture.Directory.CreateFile($"file-{i:D3}.wav", sizeInBytes: 1000 + i, fill: (byte)(i % 250 + 1));
        }

        await fixture.ScanAsync();
        return fixture;
    }

    // ============================================================
    // 分页
    // ============================================================

    [Fact]
    public async Task GetFilesAsync_ReturnsOnlyOnePage()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Page = 1,
            PageSize = 10,
        });

        Assert.Equal(10, page.Items.Count);
        Assert.Equal(25, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.False(page.HasPrevious);
        Assert.True(page.HasNext);
    }

    [Fact]
    public async Task GetFilesAsync_LastPageHasRemainder()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Page = 3,
            PageSize = 10,
        });

        Assert.Equal(5, page.Items.Count);
        Assert.True(page.HasPrevious);
        Assert.False(page.HasNext);
    }

    [Fact]
    public async Task GetFilesAsync_PagesDoNotOverlapAndCoverEverything()
    {
        using var fixture = await CreateFixtureAsync();

        var seen = new HashSet<long>();

        for (var pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var page = await fixture.Files.GetFilesAsync(new FileQuery
            {
                LibraryId = fixture.Library.Id,
                Page = pageNumber,
                PageSize = 10,
            });

            foreach (var item in page.Items)
            {
                Assert.True(seen.Add(item.Id), $"Id {item.Id} 在不同页里出现了两次。");
            }
        }

        Assert.Equal(25, seen.Count);
    }

    /// <summary>每页条数必须被夹在上限之内，界面不可能一次把全部记录拉走。</summary>
    [Fact]
    public async Task GetFilesAsync_PageSizeIsClamped()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Page = 1,
            PageSize = 999_999,
        });

        Assert.Equal(FileQuery.MaxPageSize, page.PageSize);
        Assert.Equal(25, page.Items.Count);
    }

    [Fact]
    public async Task GetFilesAsync_InvalidPageNumber_IsClampedToOne()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Page = -5,
            PageSize = 10,
        });

        Assert.Equal(1, page.Page);
    }

    [Fact]
    public async Task GetFilesAsync_EmptyResult_ReturnsEmptyPage()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            FilenameContains = "绝对不存在的名字",
        });

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
        Assert.Equal(0, page.TotalPages);
    }

    // ============================================================
    // 排序
    // ============================================================

    [Fact]
    public async Task GetFilesAsync_SortByFileSizeDescending()
    {
        using var fixture = await CreateFixtureAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            SortBy = FileSortField.FileSize,
            Descending = true,
            PageSize = 5,
        });

        var sizes = page.Items.Select(f => f.FileSize).ToList();
        Assert.Equal(sizes.OrderByDescending(s => s), sizes);
        Assert.Equal(1024L, sizes[0]);
    }

    // ============================================================
    // 筛选
    // ============================================================

    [Fact]
    public async Task GetFilesAsync_FilterByStatus()
    {
        using var fixture = await CreateFixtureAsync(fileCount: 6);

        // 删掉两个文件，再扫一次 → 它们变成 MISSING
        File.Delete(fixture.Directory.Combine("file-000.wav"));
        File.Delete(fixture.Directory.Combine("file-001.wav"));
        await fixture.ScanAsync();

        var missing = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Status = FileStatuses.Missing,
        });

        var active = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Status = FileStatuses.Active,
        });

        Assert.Equal(2, missing.TotalCount);
        Assert.Equal(4, active.TotalCount);
    }

    [Fact]
    public async Task GetFilesAsync_FilterByExtension()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile("b.wav");
        fixture.Directory.CreateFile("c.flac");
        fixture.Directory.CreateFile("d.mp3");

        await fixture.ScanAsync();

        var wavs = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Extension = ".wav",
        });

        Assert.Equal(2, wavs.TotalCount);
        Assert.All(wavs.Items, f => Assert.Equal(".wav", f.Extension));
    }

    [Fact]
    public async Task GetFilesAsync_FilterByFilenameContains()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("kick_01.wav");
        fixture.Directory.CreateFile("kick_02.wav");
        fixture.Directory.CreateFile("snare.wav");

        await fixture.ScanAsync();

        var kicks = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            FilenameContains = "kick",
        });

        Assert.Equal(2, kicks.TotalCount);
    }

    /// <summary>LIKE 的通配符必须被转义，否则搜 "100%" 会变成「以 100 开头」。</summary>
    [Theory]
    [InlineData("100%", 1)]
    [InlineData("a_b", 1)]
    [InlineData("100", 2)]
    public async Task GetFilesAsync_EscapesLikeWildcards(string search, int expected)
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("100%_take1.wav");
        fixture.Directory.CreateFile("a_b.wav");
        fixture.Directory.CreateFile("1000.wav");

        await fixture.ScanAsync();

        var page = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            FilenameContains = search,
        });

        Assert.Equal(expected, page.TotalCount);
    }

    [Fact]
    public async Task CountFilesAsync_MatchesPagedTotal()
    {
        using var fixture = await CreateFixtureAsync();

        var query = new FileQuery { LibraryId = fixture.Library.Id };
        var count = await fixture.Files.CountFilesAsync(query);
        var page = await fixture.Files.GetFilesAsync(query);

        Assert.Equal(page.TotalCount, count);
    }

    // ============================================================
    // 重复分组（全部由 SQLite 聚合）
    // ============================================================

    [Fact]
    public async Task GetDuplicateGroupsAsync_FindsGroupsByHash()
    {
        using var fixture = new ScanFixture();

        // 3 个内容相同的文件
        fixture.Directory.CreateFile("kick_a.wav", sizeInBytes: 5000, fill: 11);
        fixture.Directory.CreateFile("kick_b.wav", sizeInBytes: 5000, fill: 11);
        fixture.Directory.CreateFile(Path.Combine("backup", "kick_c.wav"), sizeInBytes: 5000, fill: 11);

        // 2 个内容相同（但和上面那组不同）的文件
        fixture.Directory.CreateFile("snare_a.wav", sizeInBytes: 3000, fill: 22);
        fixture.Directory.CreateFile("snare_b.wav", sizeInBytes: 3000, fill: 22);

        // 独一无二的文件，不应该出现在结果里
        fixture.Directory.CreateFile("unique.wav", sizeInBytes: 1000, fill: 33);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(2, groups.TotalCount);

        var kick = groups.Items.Single(g => g.CopyCount == 3);
        Assert.Equal(5000L, kick.FileSize);
        Assert.Equal(10_000L, kick.WastedBytes);

        var snare = groups.Items.Single(g => g.CopyCount == 2);
        Assert.Equal(3000L, snare.FileSize);
        Assert.Equal(3000L, snare.WastedBytes);

        // 排序规则：能省下的空间从大到小
        Assert.Equal(kick.FileHash, groups.Items[0].FileHash);
    }

    [Fact]
    public async Task GetDuplicateGroupsAsync_NoDuplicates_ReturnsEmpty()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1000, fill: 1);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 1000, fill: 2);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(0, groups.TotalCount);
        Assert.Empty(groups.Items);
    }

    [Fact]
    public async Task GetDuplicateGroupsAsync_IgnoresFilesWithoutHash()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1000, fill: 1);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 1000, fill: 1);

        await fixture.ScanAsync();
        // 故意不算 Hash

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 50);

        Assert.Equal(0, groups.TotalCount);
    }

    [Fact]
    public async Task GetDuplicateGroupsAsync_IsPaged()
    {
        using var fixture = new ScanFixture();

        // 造 5 组重复文件
        for (var group = 0; group < 5; group++)
        {
            for (var copy = 0; copy < 2; copy++)
            {
                fixture.Directory.CreateFile(
                    $"g{group}_c{copy}.wav",
                    sizeInBytes: 1000 + group * 100,
                    fill: (byte)(group + 1));
            }
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var firstPage = await fixture.Files.GetDuplicateGroupsAsync(1, 2);

        Assert.Equal(5, firstPage.TotalCount);
        Assert.Equal(2, firstPage.Items.Count);
        Assert.Equal(3, firstPage.TotalPages);
        Assert.True(firstPage.HasNext);
    }

    [Fact]
    public async Task GetFilesByHashAsync_ReturnsAllCopies()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 2000, fill: 5);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 2000, fill: 5);
        fixture.Directory.CreateFile("c.wav", sizeInBytes: 2000, fill: 6);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var groups = await fixture.Files.GetDuplicateGroupsAsync(1, 10);
        var hash = groups.Items.Single().FileHash;

        var copies = await fixture.Files.GetFilesByHashAsync(hash);

        Assert.Equal(2, copies.Count);
        Assert.All(copies, f => Assert.Equal(hash, f.FileHash));
    }

    // ============================================================
    // 统计摘要
    // ============================================================

    [Fact]
    public async Task GetSummaryAsync_CountsByStatusAndSize()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1000, fill: 1);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 2000, fill: 2);
        fixture.Directory.CreateFile("c.wav", sizeInBytes: 3000, fill: 3);

        await fixture.ScanAsync();
        File.Delete(fixture.Directory.Combine("c.wav"));
        await fixture.ScanAsync();

        var beforeHash = await fixture.Files.GetSummaryAsync(fixture.Library.Id);
        Assert.Equal(3, beforeHash.TotalCount);
        Assert.Equal(2, beforeHash.ActiveCount);
        Assert.Equal(1, beforeHash.MissingCount);
        Assert.Equal(6000, beforeHash.TotalSize);
        Assert.Equal(0, beforeHash.HashedCount);
        Assert.Equal(3, beforeHash.PendingHashCount);

        await fixture.HashAsync();

        var afterHash = await fixture.Files.GetSummaryAsync(fixture.Library.Id);
        Assert.Equal(2, afterHash.HashedCount);
        Assert.Equal(1, afterHash.PendingHashCount);
    }

    [Fact]
    public async Task GetSummaryAsync_EmptyLibrary_ReturnsZeros()
    {
        using var fixture = new ScanFixture();

        var summary = await fixture.Files.GetSummaryAsync(fixture.Library.Id);

        Assert.Equal(0, summary.TotalCount);
        Assert.Equal(0, summary.TotalSize);
    }

    [Fact]
    public async Task GetSummaryAsync_UnknownLibrary_ReturnsZeros()
    {
        using var fixture = new ScanFixture();

        var summary = await fixture.Files.GetSummaryAsync(999999);

        Assert.Equal(999999, summary.LibraryId);
        Assert.Equal(0, summary.TotalCount);
    }
}
