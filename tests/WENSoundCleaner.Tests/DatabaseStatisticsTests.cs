using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Tests;

/// <summary>
/// SQLite 统计信息（ANALYZE）的测试。
///
/// ============================================================
/// 【为什么这件事值得单独测】
/// ============================================================
/// 没有统计信息时，SQLite 对任何等值条件都按「大约命中 10 行」估算，
/// 于是会选错索引。30 万行实测：查一组重复文件本来要扫遍全部 30 万条索引项，
/// 耗时 79.1 毫秒；跑了 ANALYZE 之后改用 FileHash 索引直接定位，降到 0.3 毫秒。
///
/// 所以「扫描 / Hash 之后有没有刷新统计信息」是一个会影响真实性能的行为，
/// 不能靠「反正程序还能跑」蒙过去。
///
/// ============================================================
/// 【安全】
/// ============================================================
/// 全部使用 <see cref="ScanFixture"/>（临时数据库 + 临时目录）。
/// </summary>
public class DatabaseStatisticsTests
{
    // ============================================================
    // 扫描 / Hash 之后会刷新统计信息
    // ============================================================

    [Fact]
    public async Task Scan_RefreshesQueryStatistics()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1000, fill: 1);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 2000, fill: 2);

        // 还没扫描过，数据库里不应该有统计信息
        Assert.DoesNotContain("sqlite_stat1", fixture.Database.GetTableNames());

        var result = await fixture.ScanAsync();

        // ANALYZE 跑失败的话会被记成错误，所以这两个断言同时守住了「没失败」和「跑过了」
        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.ErrorCount);

        Assert.Contains("sqlite_stat1", fixture.Database.GetTableNames());
    }

    /// <summary>
    /// Hash 之后也要刷新 —— 因为 FileHash 的分布正是在这一步发生剧变的
    /// （大量 NULL 变成真 Hash），而重复检测的查询计划全靠它。
    /// </summary>
    [Fact]
    public async Task Hash_RefreshesQueryStatistics()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1000, fill: 1);
        await fixture.ScanAsync();

        // 故意把统计信息丢掉，这样就能确定后面看到的是 Hash 这一步重建的
        fixture.Database.Execute("DROP TABLE IF EXISTS sqlite_stat1;");
        Assert.DoesNotContain("sqlite_stat1", fixture.Database.GetTableNames());

        var result = await fixture.HashAsync();

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.ErrorCount);
        Assert.Contains("sqlite_stat1", fixture.Database.GetTableNames());
    }

    // ============================================================
    // V1.6 Step 3 §五.14：局部扫描【不许】触发全表聚合
    // ============================================================

    /// <summary>
    /// ⭐ 局部扫描不得刷新统计信息。
    ///
    /// ============================================================
    /// 【为什么这条值得单独守】
    /// ============================================================
    /// <c>ANALYZE</c> 是一条【全表聚合】：它把 Files / Operations 整张表
    /// 连同每一个索引都扫一遍。对一次「移动一个文件之后复核两个父目录」
    /// 的局部扫描来说，它既慢（30 万行实测 0.18 秒，53.7 万行更久）
    /// 又和本次结果毫无关系 —— 那几行改动根本不会让统计信息失真。
    ///
    /// 判据是 <c>sqlite_stat1</c>：SQLite 里只有 ANALYZE 会写出这张表，
    /// 所以「这张表在不在」就是「有没有跑过全表聚合」的可观察形式。
    ///
    /// ⚠️ 反过来的那一半也必须成立（见上面的 <c>Scan_RefreshesQueryStatistics</c>）：
    ///    整库扫描【必须】照旧刷新，否则重复检测的查询计划会退化 264 倍。
    ///    两条一起才说明我们改的是「局部扫描」这一个分支，而不是把 ANALYZE 关掉了。
    /// </summary>
    [Fact]
    public async Task LocalScan_DoesNotRefreshQueryStatistics()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"), sizeInBytes: 1000, fill: 1);
        fixture.Directory.CreateFile(Path.Combine("B", "b.wav"), sizeInBytes: 2000, fill: 2);

        // 先整库扫一次 —— 这一步【应该】刷新统计信息
        await fixture.ScanAsync();
        Assert.Contains("sqlite_stat1", fixture.Database.GetTableNames());

        // 故意把统计信息丢掉，这样后面看到的一定是「这一次扫描」造成的
        fixture.Database.Execute("DROP TABLE IF EXISTS sqlite_stat1;");
        Assert.DoesNotContain("sqlite_stat1", fixture.Database.GetTableNames());

        var result = await fixture.ScanRootsAsync([fixture.Directory.Combine("A")]);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.IsLocalScan);
        Assert.Equal(0, result.ErrorCount);

        // ⭐ 局部扫描没有跑全表聚合
        Assert.DoesNotContain("sqlite_stat1", fixture.Database.GetTableNames());

        // ⭐ 而且这次扫描真的干了活（不是「因为什么都没做所以没 ANALYZE」）
        Assert.Equal(1, result.SkippedCount + result.AddedCount + result.UpdatedCount);
    }

    // ============================================================
    // ANALYZE 本身的性质
    // ============================================================

    [Fact]
    public void Analyze_OnEmptyDatabase_DoesNotThrow()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();

        database.Service.Analyze();
        database.Service.Analyze();

        Assert.Contains("sqlite_stat1", database.GetTableNames());
    }

    [Fact]
    public void Analyze_IsIdempotent()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();

        database.Service.Analyze();
        var first = database.GetTableNames();

        database.Service.Analyze();
        var second = database.GetTableNames();

        Assert.Equal(first, second);
    }

    /// <summary>
    /// ANALYZE 只写 sqlite_stat1，绝不能动结构版本，也不能增删索引。
    ///
    /// 这一条同时是「本阶段决定不加新索引」这个决策的守门人：
    /// 如果哪天有人偷偷加了 IX_Files_Status_FileHash_FileSize，这个测试会立刻失败，
    /// 逼他回来看基准报告里的体积 / 写入代价。
    ///
    /// ⚠️ 名单里那两个 <c>UX_FileAssetMap_*</c> 是 v3（Platform 身份映射）【有意】
    ///    加上的，不是被偷偷加进去的：它们建在一张新表上，与 Files 的读写代价无关。
    ///    守门人真正要盯的是【Files 表上】有没有多出新索引 —— 那一条没变。
    /// </summary>
    [Fact]
    public void Analyze_DoesNotTouchSchemaVersionOrIndexes()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();

        var versionBefore = database.GetSchemaVersion();
        var indexesBefore = database.GetIndexNames();

        database.Service.Analyze();

        Assert.Equal(versionBefore, database.GetSchemaVersion());
        Assert.Equal(indexesBefore, database.GetIndexNames());

        Assert.Equal(3L, database.GetSchemaVersion());
        Assert.Equal(
            new[]
            {
                "IX_Files_FileHash",
                "IX_Files_LibraryId",
                "IX_Files_Status",
                "IX_Operations_BatchId",
                "IX_Operations_OperatedTime",
                "UX_FileAssetMap_AssetId",
                "UX_FileAssetMap_PlatformAssetId",
                "UX_Files_LibraryId_FullPath",
                "UX_Libraries_RootPath",
            },
            indexesBefore);
    }

    /// <summary>
    /// ANALYZE 只影响「优化器怎么查」，绝不能影响「查出来是什么」。
    /// 统计信息一变结果就变，那才是真正可怕的事故。
    /// </summary>
    [Fact]
    public async Task Analyze_DoesNotChangeQueryResults()
    {
        using var fixture = new ScanFixture();

        // 造 3 组重复 + 1 个唯一文件
        fixture.Directory.CreateFile("a1.wav", sizeInBytes: 4000, fill: 11);
        fixture.Directory.CreateFile("a2.wav", sizeInBytes: 4000, fill: 11);
        fixture.Directory.CreateFile("a3.wav", sizeInBytes: 4000, fill: 11);

        fixture.Directory.CreateFile("b1.wav", sizeInBytes: 2000, fill: 22);
        fixture.Directory.CreateFile("b2.wav", sizeInBytes: 2000, fill: 22);

        fixture.Directory.CreateFile("unique.wav", sizeInBytes: 1000, fill: 33);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var summaryBefore = await fixture.Files.GetDuplicateSummaryAsync();
        var groupsBefore = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        var hashBefore = groupsBefore.Items[0].FileHash;
        var copiesBefore = await fixture.Files.GetFilesByHashAsync(hashBefore);

        fixture.Db.Analyze();

        var summaryAfter = await fixture.Files.GetDuplicateSummaryAsync();
        var groupsAfter = await fixture.Files.GetDuplicateGroupsAsync(1, 50);
        var copiesAfter = await fixture.Files.GetFilesByHashAsync(hashBefore);

        Assert.Equal(summaryBefore.GroupCount, summaryAfter.GroupCount);
        Assert.Equal(summaryBefore.FileCount, summaryAfter.FileCount);
        Assert.Equal(summaryBefore.RecoverableBytes, summaryAfter.RecoverableBytes);

        Assert.Equal(groupsBefore.TotalCount, groupsAfter.TotalCount);
        Assert.Equal(
            groupsBefore.Items.Select(g => (g.FileHash, g.CopyCount, g.FileSize)),
            groupsAfter.Items.Select(g => (g.FileHash, g.CopyCount, g.FileSize)));

        Assert.Equal(
            copiesBefore.Select(f => f.Id),
            copiesAfter.Select(f => f.Id));
    }

    /// <summary>
    /// 统计信息应该如实反映表的规模 —— 这是「ANALYZE 真的读懂了这张表」的证据。
    ///
    /// sqlite_stat1 的 stat 列格式是「行数 [后面跟着每个索引的平均条目数]」，
    /// 所以每一行的第一段都应该是这张表的行数。
    /// </summary>
    [Fact]
    public async Task Statistics_ReflectTheActualRowCount()
    {
        using var fixture = new ScanFixture();

        const int fileCount = 40;
        for (var i = 0; i < fileCount; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D3}.wav", sizeInBytes: 1000 + i, fill: (byte)(i + 1));
        }

        await fixture.ScanAsync();

        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT stat FROM sqlite_stat1 WHERE tbl = 'Files';";

        using var reader = command.ExecuteReader();
        var rowCounts = new List<int>();
        while (reader.Read())
        {
            // stat 形如 "40 40 40"，取第一段
            var firstToken = reader.GetString(0).Split(' ')[0];
            rowCounts.Add(int.Parse(firstToken, System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.NotEmpty(rowCounts);
        Assert.All(rowCounts, count => Assert.Equal(fileCount, count));
    }

    /// <summary>
    /// ANALYZE 必须能在「有很多行、并且已经算过 Hash」的真实形态下跑完，不能只在小表上有效。
    /// </summary>
    [Fact]
    public async Task Analyze_HandlesManyRowsWithHashes()
    {
        using var fixture = new ScanFixture();

        for (var i = 0; i < 60; i++)
        {
            // 每 3 个一组重复
            fixture.Directory.CreateFile($"g{i / 3:D2}_{i % 3}.wav", sizeInBytes: 1000, fill: (byte)(i / 3 + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        fixture.Db.Analyze();

        var summary = await fixture.Files.GetDuplicateSummaryAsync();
        Assert.Equal(20, summary.GroupCount);
        Assert.Equal(60, summary.FileCount);
    }
}
