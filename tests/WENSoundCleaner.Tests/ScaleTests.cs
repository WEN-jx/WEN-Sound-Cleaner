using System.Diagnostics;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 轻量级规模测试：往数据库里灌 2 万条 Files 记录，
/// 验证分页查询和重复分组在「记录很多」时的行为是对的。
///
/// ============================================================
/// 【为什么是 2 万，而不是 30 万】
/// ============================================================
/// 2 万条能在几秒内跑完，可以留在每次 dotnet test 里当回归测试。
/// 完整的 30 万条规模验证是一个【独立的手动性能测试】，
/// 见 tools/WENSoundCleaner.Benchmarks，不会在 dotnet test 里自动执行。
///
/// 用 <c>Category=Performance</c> 标记，需要时可以只跑它：
///     dotnet test --filter Category=Performance
///
/// ============================================================
/// 【这个测试真正要守住的东西】
/// ============================================================
///   · 分页查询只能加载「一页」，加载量和总行数无关；
///   · 重复分组由 SQLite 聚合，不把 2 万个 Hash 读进内存；
///   · 内存占用不会随着不断翻页而持续增长。
/// </summary>
[Trait("Category", "Performance")]
public class ScaleTests
{
    /// <summary>灌入的记录条数。</summary>
    private const int RowCount = 20_000;

    /// <summary>每 4 条里有 3 条共享同一个 Hash，于是形成 5000 组、每组 3 份的重复。</summary>
    private const int DuplicateGroupCount = RowCount / 4;

    /// <summary>有 Hash 的行数：每组 3 份 × 5000 组。</summary>
    private const int HashedRowCount = DuplicateGroupCount * 3;

    // ============================================================
    // 分页
    // ============================================================

    [Fact]
    public void PagedQuery_LoadsOnlyOnePage_RegardlessOfTotalRows()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        var query = new FileQuery { LibraryId = libraryId, Page = 1, PageSize = 100 };

        Assert.Equal(RowCount, database.Service.CountFiles(query));

        var allocated = MeasureAllocation(() => database.Service.GetFilesPaged(query), out var page);

        Assert.Equal(100, page.Items.Count);
        Assert.Equal(RowCount, page.TotalCount);
        Assert.Equal(200, page.TotalPages);

        // 如果实现是「先把 2 万条全读出来，再在内存里切页」，
        // 这里的分配量至少是几 MB。真正分页的话，一次只有几十 KB。
        Assert.True(
            allocated < 1_000_000,
            $"加载 100 条记录分配了 {allocated:N0} 字节，说明没有真正分页。");
    }

    [Fact]
    public void PagedQuery_EveryPageHasExactlyPageSizeItems()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        const int pageSize = 500;
        var expectedPages = RowCount / pageSize;
        var ids = new HashSet<long>();

        for (var page = 1; page <= expectedPages; page++)
        {
            var result = database.Service.GetFilesPaged(new FileQuery
            {
                LibraryId = libraryId,
                Page = page,
                PageSize = pageSize,
            });

            Assert.Equal(pageSize, result.Items.Count);

            foreach (var item in result.Items)
            {
                Assert.True(ids.Add(item.Id), $"Id {item.Id} 在翻页时重复出现了。");
            }
        }

        Assert.Equal(RowCount, ids.Count);
    }

    /// <summary>翻到很后面的页时，分配量不应该比第一页大 —— 否则说明每页都在重扫全表并缓存。</summary>
    [Fact]
    public void PagedQuery_LaterPagesDoNotAllocateMore()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        var firstPageAllocated = MeasureAllocation(
            () => database.Service.GetFilesPaged(new FileQuery { LibraryId = libraryId, Page = 1, PageSize = 100 }),
            out _);

        var lastPageAllocated = MeasureAllocation(
            () => database.Service.GetFilesPaged(new FileQuery { LibraryId = libraryId, Page = 200, PageSize = 100 }),
            out var lastPage);

        Assert.Equal(100, lastPage.Items.Count);

        Assert.True(
            lastPageAllocated < firstPageAllocated * 3 + 200_000,
            $"第 1 页分配 {firstPageAllocated:N0} 字节，第 200 页分配 {lastPageAllocated:N0} 字节，后面的页明显更贵。");
    }

    // ============================================================
    // 重复分组
    // ============================================================

    [Fact]
    public void DuplicateGroups_AreAggregatedBySqlite_NotInMemory()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        // 用一条 COUNT 就能知道有多少组重复，不需要把任何 Hash 读进内存
        Assert.Equal(DuplicateGroupCount, database.Service.CountDuplicateHashGroups());

        var allocated = MeasureAllocation(
            () => database.Service.GetDuplicateHashGroupsPaged(1, 50),
            out var groups);

        Assert.Equal(50, groups.Items.Count);
        Assert.Equal(DuplicateGroupCount, groups.TotalCount);
        Assert.All(groups.Items, g => Assert.Equal(3, g.CopyCount));
        Assert.All(groups.Items, g => Assert.Equal(g.FileSize * 2, g.WastedBytes));

        // 2 万个 Hash 如果被读到内存里再分组，这里会是好几 MB
        Assert.True(
            allocated < 1_000_000,
            $"查询一页重复分组分配了 {allocated:N0} 字节，说明分组没有交给 SQLite 做。");
    }

    [Fact]
    public void DuplicateGroups_OrderedByWastedSpaceDescending()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        var groups = database.Service.GetDuplicateHashGroupsPaged(1, 20);

        var wasted = groups.Items.Select(g => g.WastedBytes).ToList();
        Assert.Equal(wasted.OrderByDescending(w => w), wasted);
    }

    [Fact]
    public void GetFilesByHash_ReturnsOnlyThatGroup()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        var groups = database.Service.GetDuplicateHashGroupsPaged(1, 1);
        var hash = groups.Items[0].FileHash;

        var copies = database.Service.GetFilesByHash(hash);

        Assert.Equal(3, copies.Count);
        Assert.All(copies, f => Assert.Equal(hash, f.FileHash));
    }

    /// <summary>
    /// 重复统计摘要（Stage 5）也必须是 SQLite 一条聚合查询算出来的，
    /// 而且三个数字要和种子数据严丝合缝。
    /// </summary>
    [Fact]
    public void DuplicateSummary_IsComputedBySqlite()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        // 种子规则：每组 3 份，单份大小 = 1024 + (组号 % 512) * 16
        long expectedRecoverable = 0;
        for (var group = 0; group < DuplicateGroupCount; group++)
        {
            var size = 1024L + group % 512 * 16L;
            expectedRecoverable += size * 2;   // 3 份留 1 份 → 省 2 份
        }

        var allocated = MeasureAllocation(
            () => database.Service.GetDuplicateSummary(),
            out var summary);

        Assert.Equal(DuplicateGroupCount, summary.GroupCount);
        Assert.Equal(HashedRowCount, summary.FileCount);
        Assert.Equal(expectedRecoverable, summary.RecoverableBytes);

        // 返回的只是一个装着 3 个 long 的小对象，不该有任何记录被读进内存
        Assert.True(
            allocated < 100_000,
            $"重复统计摘要分配了 {allocated:N0} 字节，说明它把记录读进内存了。");
    }

    // ============================================================
    // 统计摘要
    // ============================================================

    [Fact]
    public void Summary_IsComputedBySqlite()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();
        var libraryId = Seed(database.Service, RowCount);

        var summary = database.Service.GetLibrarySummary(libraryId);

        Assert.Equal(RowCount, summary.TotalCount);
        Assert.Equal(HashedRowCount, summary.HashedCount);
        Assert.Equal(RowCount - HashedRowCount, summary.PendingHashCount);
        Assert.True(summary.TotalSize > 0);
    }

    // ============================================================
    // 写入吞吐
    // ============================================================

    /// <summary>
    /// 事务批次的写入吞吐。
    ///
    /// 注意这里量的是 <c>DatabaseService.AddFile</c> 这条【通用】写入路径：
    /// 每行都要新建命令、重新解析 SQL、创建十几个参数对象，所以并不快。
    /// 真正跑扫描时走的是 <see cref="ScanWorkspace"/> 的预编译语句，快得多
    /// （具体数字见 tools/WENSoundCleaner.Benchmarks）。
    ///
    /// 这条断言只是守住「事务批次确实生效了」这个底线：
    /// 没有事务批次的话，SQLite 每行都要刷一次盘，速度会掉到几百行/秒。
    /// </summary>
    [Fact]
    public void BatchedInsert_HandlesManyRowsQuickly()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();

        var stopwatch = Stopwatch.StartNew();
        var libraryId = Seed(database.Service, RowCount);
        stopwatch.Stop();

        Assert.Equal(RowCount, database.Service.CountFiles(new FileQuery { LibraryId = libraryId }));

        var rowsPerSecond = RowCount / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
        Assert.True(
            rowsPerSecond > 5_000,
            $"批量写入只有 {rowsPerSecond:N0} 行/秒，事务批次可能没生效。");
    }

    // ============================================================
    // 辅助
    // ============================================================

    /// <summary>灌入指定数量的假记录，返回音频库 Id。</summary>
    private static long Seed(DatabaseService database, int count)
    {
        var library = new LibraryModel
        {
            Name = "规模测试库",
            RootPath = @"E:\WEN-Scale-Test-Only",
        };

        database.AddLibrary(library);

        using var batch = database.BeginBatch();

        for (var i = 0; i < count; i++)
        {
            var group = i / 4;
            var belongsToGroup = i % 4 != 0;

            database.AddFile(new FileModel
            {
                LibraryId = library.Id,
                FullPath = $@"E:\WEN-Scale-Test-Only\folder-{i / 500:D4}\sound-{i:D6}.wav",
                Filename = $"sound-{i:D6}.wav",
                Extension = ".wav",
                FileSize = 1024 + (group % 512) * 16,
                ModifiedTime = new DateTime(2026, 1, 1).AddSeconds(i),
                Status = FileStatuses.Active,

                // 每 4 条里有 3 条共享同一个 Hash（另外 1 条留空，模拟还没算 Hash 的文件）
                FileHash = belongsToGroup ? BuildHash(group) : null,
            });
        }

        return library.Id;
    }

    private static string BuildHash(int group) => group.ToString("X8").PadLeft(64, '0');

    /// <summary>测量一次操作在当前线程上分配了多少字节。</summary>
    private static long MeasureAllocation<T>(Func<T> action, out T result)
    {
        // 先跑一次预热（JIT、连接池、语句准备都在这一次完成）
        _ = action();

        var before = GC.GetAllocatedBytesForCurrentThread();
        result = action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
