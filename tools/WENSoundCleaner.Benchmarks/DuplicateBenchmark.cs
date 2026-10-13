using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 5 · 精确重复检测基准测试（独立程序，和 30 万行扫描基准互不干扰）。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
///   1. 30 万行下，重复检测的三条查询（统计 / 分组分页 / 组内文件）真实耗时多少？
///   2. 内存占用会不会随着数据量或翻页而增长？
///   3. 「原有索引 + ANALYZE」这套生产配置够不够用？
///   4. 如果再补一个 (Status, FileHash, FileSize) 索引：
///        · 能快多少？多占多少空间？对扫描写入影响多大？
///      —— 这三个数字是「到底要不要加索引」的唯一依据。
///   5. 对照实验：如果【没有】统计信息，会退化到什么程度？
///      这是「为什么必须在扫描 / Hash 之后跑 ANALYZE」的证据。
///
/// ============================================================
/// 【重要：这里会先跑一次 ANALYZE】
/// ============================================================
/// 程序在每次扫描 / Hash 收尾后都会执行 ANALYZE（见 DatabaseStatistics.Refresh），
/// 所以「有统计信息」才是程序真实的运行状态。
/// 基准测试照着做，测出来的数字才对得上用户的实际体验。
/// 「没有统计信息」的状态放在最后一节当对照实验。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode duplicate
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode duplicate --rows 300000
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 全程只在系统临时目录下建临时数据库，跑完即删。
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
internal static class DuplicateBenchmark
{
    /// <summary>重复组列表每页多少组，和界面的默认值保持一致。</summary>
    private const int GroupPageSize = 50;

    /// <summary>候选索引的名字（本阶段决定不加，这里只用来量化「加了会怎样」）。</summary>
    private const string CandidateIndexName = "IX_Files_Status_FileHash_FileSize";

    /// <summary>测「写入影响」时各插入多少行。</summary>
    private const int InsertSampleRows = 50_000;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Program.Section("WEN Sound Cleaner · Stage 5 精确重复检测基准");
        Console.WriteLine($"记录条数    : {rowCount:N0}");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "dup-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "duplicate-benchmark.db");

        try
        {
            RunCore(databasePath, root, rowCount);
        }
        catch (Exception exception)
        {
            Console.WriteLine();
            Console.WriteLine($"!! 基准测试失败：{exception}");
            return 1;
        }
        finally
        {
            if (keepDatabase)
            {
                Console.WriteLine();
                Console.WriteLine($"数据库保留在：{root}");
            }
            else
            {
                SqliteConnection.ClearAllPools();
                Program.TryDeleteDirectory(root);
            }
        }

        return 0;
    }

    private static void RunCore(string databasePath, string rootDirectory, int rowCount)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        // ---------- 1. 写入测试数据 ----------
        Program.Section("1. 写入测试数据");
        var seedWatch = Stopwatch.StartNew();
        var seed = Seed(database, rowCount);
        seedWatch.Stop();

        Program.Report("写入耗时", $"{seedWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("写入速度", $"{rowCount / seedWatch.Elapsed.TotalSeconds:N0} 行/秒");
        Program.Report("表中记录数", $"{database.CountFiles(new FileQuery { LibraryId = seed.LibraryId }):N0}");
        Program.Report("重复组（预期）", $"{seed.ExpectedGroupCount:N0}");
        Program.Report("重复文件（预期）", $"{seed.ExpectedFileCount:N0}");
        Program.Report("可回收字节（预期）", Program.FormatSize(seed.ExpectedRecoverableBytes));
        Program.Report("数据库文件大小", Program.FormatSize(new FileInfo(databasePath).Length));

        // 程序在扫描 / Hash 收尾后一定会跑 ANALYZE，这里照着做
        var analyzeWatch = Stopwatch.StartNew();
        database.Analyze();
        analyzeWatch.Stop();
        Program.Report("ANALYZE 耗时", $"{analyzeWatch.Elapsed.TotalSeconds:F2} 秒（程序真实行为）");

        // ---------- 2. 生产配置的查询计划 ----------
        Program.Section("2. 生产配置（原有索引 + 统计信息）：真实查询计划");
        ReportDuplicateQueryPlans(databasePath);

        // ---------- 3. 生产配置的耗时 ----------
        Program.Section("3. 生产配置（原有索引 + 统计信息）：耗时与内存分配");
        var production = MeasureAndPrintDuplicateQueries(database, seed);

        // ---------- 4. 建候选索引 ----------
        Program.Section("4. 候选索引：加了会怎样（仅为测量，本阶段决定不加）");
        var sizeBeforeIndex = new FileInfo(databasePath).Length;

        var indexWatch = Stopwatch.StartNew();
        CreateCandidateIndex(databasePath);
        indexWatch.Stop();

        var sizeAfterIndex = new FileInfo(databasePath).Length;

        Program.Report("索引名", CandidateIndexName);
        Program.Report("建索引耗时", $"{indexWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("索引前数据库大小", Program.FormatSize(sizeBeforeIndex));
        Program.Report("索引后数据库大小", Program.FormatSize(sizeAfterIndex));
        Program.Report(
            "索引额外占用",
            $"{Program.FormatSize(sizeAfterIndex - sizeBeforeIndex)}" +
            $"（+{(sizeAfterIndex - sizeBeforeIndex) * 100.0 / Math.Max(sizeBeforeIndex, 1):F1}%）");

        // ---------- 5. 加索引后的查询计划与耗时 ----------
        Program.Section("5. 加候选索引后：查询计划");
        ReportDuplicateQueryPlans(databasePath);

        Program.Section("6. 加候选索引后：耗时与内存分配");
        var withIndex = MeasureAndPrintDuplicateQueries(database, seed);

        // ---------- 7. 对比 ----------
        Program.Section("7. 生产配置 vs 加候选索引");
        Console.WriteLine($"  {"查询",-34}{"生产配置",12}{"加候选索引",12}{"提速",10}");
        Console.WriteLine($"  {new string('-', 68)}");

        ReportComparison("重复统计（一条 SQL 聚合）", production.SummaryMs, withIndex.SummaryMs);
        ReportComparison("重复分组 第 1 页", production.FirstPageMs, withIndex.FirstPageMs);
        ReportComparison("重复分组 第 100 页", production.Page100Ms, withIndex.Page100Ms);
        ReportComparison("重复分组 最后一页", production.LastPageMs, withIndex.LastPageMs);
        ReportComparison("组内文件（一个 Hash）", production.FilesByHashMs, withIndex.FilesByHashMs);

        Console.WriteLine();
        Console.WriteLine("  分配字节数对比（只和每页组数有关，和总行数无关）：");
        Console.WriteLine($"    重复统计       : {production.SummaryAllocated,10:N0} → {withIndex.SummaryAllocated,10:N0}");
        Console.WriteLine($"    分组第 1 页    : {production.FirstPageAllocated,10:N0} → {withIndex.FirstPageAllocated,10:N0}");
        Console.WriteLine($"    组内文件       : {production.FilesByHashAllocated,10:N0} → {withIndex.FilesByHashAllocated,10:N0}");

        // ---------- 8. 统计数字正确性 ----------
        Program.Section("8. 统计数字是否正确（和写入时的预期比对）");
        var summary = database.GetDuplicateSummary();

        Program.Report("重复组数", $"{summary.GroupCount:N0}（预期 {seed.ExpectedGroupCount:N0}）");
        Program.Report("重复文件数", $"{summary.FileCount:N0}（预期 {seed.ExpectedFileCount:N0}）");
        Program.Report(
            "理论可回收",
            $"{Program.FormatSize(summary.RecoverableBytes)}（预期 {Program.FormatSize(seed.ExpectedRecoverableBytes)}）");

        var correct = summary.GroupCount == seed.ExpectedGroupCount
            && summary.FileCount == seed.ExpectedFileCount
            && summary.RecoverableBytes == seed.ExpectedRecoverableBytes;

        Console.WriteLine();
        Console.WriteLine(correct
            ? "  ✓ 三个统计数字与写入时的预期完全一致。"
            : "  ✗ 统计数字和预期对不上，需要检查 SQL。");

        // ---------- 9. 翻页内存 ----------
        Program.Section("9. 内存：反复翻重复组页面不会持续增长");
        MeasureGroupPagingMemory(database, summary.GroupCount);

        // ---------- 10. 写入影响 ----------
        Program.Section("10. 候选索引对扫描写入的影响");
        MeasureInsertImpact(rootDirectory);

        // ---------- 11. 对照实验 ----------
        MeasureWithoutStatistics(database, seed, databasePath, production, withIndex);

        Program.Section("完成");
        Console.WriteLine("以上数字都来自临时数据库，真实数据未被触碰。");
        Console.WriteLine();
        Console.WriteLine("  结论：生产配置 = 原有索引 + ANALYZE，不加新索引。");
        Console.WriteLine("        候选索引只存在于本基准的临时数据库里，没有进入生产 schema。");
    }

    // ================================================================
    // 测试数据
    // ================================================================

    internal readonly record struct SeedResult(
        long LibraryId,
        long ExpectedGroupCount,
        long ExpectedFileCount,
        long ExpectedRecoverableBytes);

    /// <summary>
    /// 灌入测试数据。构成刻意做得贴近真实音效库：
    ///   · 大部分文件是独一无二的；
    ///   · 一部分是「同一份素材被复制了两三次」；
    ///   · 有极少数「一份素材被复制了很多份」的大组（备份目录的典型样子）。
    /// </summary>
    internal static SeedResult Seed(DatabaseService database, int rowCount)
    {
        var library = new LibraryModel { Name = "重复检测基准", RootPath = @"E:\WEN-Benchmark-Only" };
        database.AddLibrary(library);

        // 拿四分之一的记录做重复，其余唯一
        var duplicateBudget = rowCount / 4;

        // 其中 2/3 做成「2 份组」，1/3 做成「3 份组」
        var pairRows = duplicateBudget / 3 * 2;
        var tripleRows = duplicateBudget - pairRows;

        var pairGroups = pairRows / 2;
        var tripleGroups = tripleRows / 3;
        var bigGroups = Math.Max(rowCount / 100_000, 1) * 5;   // 每 10 万行加 5 个「大组」
        const int bigGroupCopies = 20;

        var duplicateRows = pairGroups * 2 + tripleGroups * 3 + bigGroups * bigGroupCopies;
        var uniqueRows = Math.Max(rowCount - (int)duplicateRows, 0);

        long expectedGroups = 0;
        long expectedFiles = 0;
        long expectedRecoverable = 0;
        var id = 0L;
        var hashSeed = 0;

        using var batch = database.BeginBatch();

        // 2 份组
        for (var g = 0; g < pairGroups; g++)
        {
            var size = GroupFileSize(g);
            AddCopies(database, library.Id, ref id, hashSeed++, size, 2);
            expectedGroups++;
            expectedFiles += 2;
            expectedRecoverable += size;          // size × (2 - 1)
        }

        // 3 份组
        for (var g = 0; g < tripleGroups; g++)
        {
            var size = GroupFileSize(pairGroups + g);
            AddCopies(database, library.Id, ref id, hashSeed++, size, 3);
            expectedGroups++;
            expectedFiles += 3;
            expectedRecoverable += size * 2;      // size × (3 - 1)
        }

        // 大组（模拟「整个备份目录都是重复的」）
        for (var g = 0; g < bigGroups; g++)
        {
            var size = GroupFileSize(1_000_000 + g);
            AddCopies(database, library.Id, ref id, hashSeed++, size, bigGroupCopies);
            expectedGroups++;
            expectedFiles += bigGroupCopies;
            expectedRecoverable += size * (bigGroupCopies - 1);
        }

        // 唯一文件
        for (var u = 0; u < uniqueRows; u++)
        {
            AddFile(database, library.Id, id++, Program.BuildHash(10_000_000 + u), GroupFileSize(u));
        }

        return new SeedResult(library.Id, expectedGroups, expectedFiles, expectedRecoverable);
    }

    /// <summary>组内每个文件的字节数。同一个组里的副本大小必须一致（内容相同 ⇒ 大小相同）。</summary>
    internal static long GroupFileSize(int groupIndex) => 1024L + groupIndex % 4096 * 32L;

    internal static void AddCopies(DatabaseService database, long libraryId, ref long id, int hashSeed, long size, int count)
    {
        var hash = Program.BuildHash(hashSeed);

        for (var i = 0; i < count; i++)
        {
            AddFile(database, libraryId, id++, hash, size);
        }
    }

    internal static void AddFile(DatabaseService database, long libraryId, long id, string hash, long size)
    {
        database.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = $@"E:\WEN-Benchmark-Only\folder-{id / 1000:D4}\sound-{id:D7}.wav",
            Filename = $"sound-{id:D7}.wav",
            Extension = ".wav",
            FileSize = size,
            ModifiedTime = new DateTime(2026, 1, 1).AddSeconds(id),
            Status = FileStatuses.Active,
            FileHash = hash,
        });
    }

    // ================================================================
    // 查询计划
    // ================================================================

    private static void ReportDuplicateQueryPlans(string databasePath)
    {
        Program.ReportQueryPlan(
            databasePath,
            "重复统计：一次 GROUP BY 算出组数 / 文件数 / 可回收字节",
            """
            SELECT COUNT(*), SUM(CopyCount), SUM(FileSize * (CopyCount - 1))
            FROM (
                SELECT FileHash, COUNT(*) AS CopyCount, MIN(FileSize) AS FileSize
                FROM Files
                WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
                GROUP BY FileHash
                HAVING COUNT(*) > 1
            );
            """);

        Program.ReportQueryPlan(
            databasePath,
            "重复分组分页：GROUP BY + HAVING + ORDER BY + LIMIT",
            """
            SELECT FileHash, COUNT(*) AS CopyCount, MIN(FileSize) AS FileSize
            FROM Files
            WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
            GROUP BY FileHash
            HAVING COUNT(*) > 1
            ORDER BY MIN(FileSize) * (COUNT(*) - 1) DESC, FileHash
            LIMIT 50 OFFSET 0;
            """);

        Program.ReportQueryPlan(
            databasePath,
            "组内文件：按 Hash 取一组（用户点开某一组时走这条）",
            """
            SELECT Id, FullPath FROM Files
            WHERE FileHash = 'x' AND Status = 'ACTIVE'
            ORDER BY Id LIMIT 500;
            """);
    }

    // ================================================================
    // 耗时测量
    // ================================================================

    private readonly record struct Measurement(
        double SummaryMs,
        long SummaryAllocated,
        double FirstPageMs,
        long FirstPageAllocated,
        double Page100Ms,
        double LastPageMs,
        double FilesByHashMs,
        long FilesByHashAllocated);

    private static Measurement MeasureDuplicateQueries(DatabaseService database, SeedResult seed)
    {
        var totalPages = (int)Math.Ceiling(seed.ExpectedGroupCount / (double)GroupPageSize);

        // 重复统计
        var (summaryMs, summaryAllocated) = Measure(database.GetDuplicateSummary);

        // 分组分页：第 1 / 100 / 最后一页
        var (firstMs, firstAllocated) = Measure(() => database.GetDuplicateHashGroupsPaged(1, GroupPageSize));
        var (page100Ms, _) = Measure(() => database.GetDuplicateHashGroupsPaged(Math.Min(100, totalPages), GroupPageSize));
        var (lastMs, _) = Measure(() => database.GetDuplicateHashGroupsPaged(totalPages, GroupPageSize));

        // 组内文件：拿第一组来测
        var firstGroup = database.GetDuplicateHashGroupsPaged(1, 1);
        var (filesMs, filesAllocated) = firstGroup.Items.Count > 0
            ? Measure(() => database.GetFilesByHash(firstGroup.Items[0].FileHash))
            : (0d, 0L);

        return new Measurement(summaryMs, summaryAllocated, firstMs, firstAllocated, page100Ms, lastMs, filesMs, filesAllocated);
    }

    private static Measurement MeasureAndPrintDuplicateQueries(DatabaseService database, SeedResult seed)
    {
        var totalPages = (int)Math.Ceiling(seed.ExpectedGroupCount / (double)GroupPageSize);
        var result = MeasureDuplicateQueries(database, seed);

        Program.Report("重复组总页数", $"{totalPages:N0}（每页 {GroupPageSize} 组）");
        Program.Report("重复统计耗时", $"{result.SummaryMs:F1} 毫秒");
        Program.Report("  分配字节", $"{result.SummaryAllocated:N0}");
        Program.Report("分组第 1 页耗时", $"{result.FirstPageMs:F1} 毫秒");
        Program.Report("  分配字节", $"{result.FirstPageAllocated:N0}");
        Program.Report("分组第 100 页耗时", $"{result.Page100Ms:F1} 毫秒");
        Program.Report($"分组第 {totalPages:N0} 页耗时", $"{result.LastPageMs:F1} 毫秒");
        Program.Report("组内文件耗时", $"{result.FilesByHashMs:F1} 毫秒");
        Program.Report("  分配字节", $"{result.FilesByHashAllocated:N0}");

        return result;
    }

    /// <summary>先预热一次，再量第二次的耗时和当前线程分配字节数。</summary>
    private static (double Milliseconds, long Allocated) Measure<T>(Func<T> action)
    {
        _ = action();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        _ = action();
        watch.Stop();

        return (watch.Elapsed.TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void ReportComparison(string label, double beforeMs, double afterMs)
    {
        var speedup = afterMs > 0 ? beforeMs / afterMs : 0;

        Console.WriteLine(
            $"  {label,-34}{beforeMs,10:F1} ms{afterMs,10:F1} ms" +
            $"{(speedup > 1.05 ? $"{speedup,9:F2}×" : "         —")}");
    }

    // ================================================================
    // 索引 / 统计信息
    // ================================================================

    private static void CreateCandidateIndex(string databasePath)
        => Execute(databasePath, $"CREATE INDEX IF NOT EXISTS {CandidateIndexName} ON Files (Status, FileHash, FileSize);");

    private static void DropCandidateIndex(string databasePath)
        => Execute(databasePath, $"DROP INDEX IF EXISTS {CandidateIndexName};");

    private static void DropStatistics(string databasePath)
        => Execute(databasePath, "DROP TABLE IF EXISTS sqlite_stat1;");

    private static void Execute(string databasePath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // ================================================================
    // 内存
    // ================================================================

    /// <summary>
    /// 从第一页翻到最后一页，抽 20 页取样，看托管内存有没有随着页码增长。
    ///
    /// 为什么不把每一页都翻一遍：在 30 万行上，重复分组查询每页都要把整表分组一次
    /// （一百多毫秒），翻完几百页要一两分钟。抽样已经足够证明「内存和页码无关」，
    /// 完整的逐页遍历在 Stage 4 的分页基准里已经做过（3000 页只涨 55 KB）。
    /// </summary>
    private static void MeasureGroupPagingMemory(DatabaseService database, long totalGroups)
    {
        var totalPages = (int)Math.Ceiling(totalGroups / (double)GroupPageSize);
        if (totalPages <= 0)
        {
            Console.WriteLine("  没有重复组，跳过。");
            return;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = GC.GetTotalMemory(forceFullCollection: true);

        const int sampleCount = 20;
        var pages = new List<int>(sampleCount);

        for (var i = 0; i < sampleCount; i++)
        {
            var page = sampleCount == 1
                ? 1
                : 1 + (int)((long)i * (totalPages - 1) / (sampleCount - 1));

            if (!pages.Contains(page))
            {
                pages.Add(page);
            }
        }

        var maxAllocated = 0L;
        var watch = Stopwatch.StartNew();

        foreach (var page in pages)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = database.GetDuplicateHashGroupsPaged(page, GroupPageSize);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            maxAllocated = Math.Max(maxAllocated, allocated);

            if (result.Items.Count == 0)
            {
                Console.WriteLine($"  !! 第 {page} 页是空的，分页可能有问题。");
            }
        }

        watch.Stop();

        var final = GC.GetTotalMemory(forceFullCollection: true);
        var growth = final - baseline;

        Program.Report("抽样翻页数", $"{pages.Count} 页（共 {totalPages:N0} 页，页码 {pages[0]} … {pages[^1]}）");
        Program.Report("抽样翻页耗时", $"{watch.Elapsed.TotalSeconds:F2} 秒");
        Program.Report("翻页前托管内存", Program.FormatSize(baseline));
        Program.Report("翻页后托管内存", Program.FormatSize(final));
        Program.Report("增长", Program.FormatSize(growth));
        Program.Report("单页最大分配", $"{maxAllocated:N0} 字节");

        Console.WriteLine();
        Console.WriteLine(growth < 16L * 1024 * 1024
            ? "  ✓ 托管内存没有随着翻页持续增长，符合预期。"
            : "  ✗ 托管内存增长异常，需要检查是不是把重复组缓存起来了。");
    }

    // ================================================================
    // 写入影响
    // ================================================================

    /// <summary>
    /// 在「有 / 没有候选索引」两种情况下各插 5 万行，比较写入速度。
    ///
    /// 这是判断「值不值得加索引」的关键一半：索引能加速查询，
    /// 但每一次 INSERT / UPDATE / DELETE 都要同步维护它。
    /// 用户有 33 万文件，扫描阶段的写入量很大，这个代价必须算清楚。
    /// </summary>
    private static void MeasureInsertImpact(string rootDirectory)
    {
        var plainPath = Path.Combine(rootDirectory, "insert-plain.db");
        var indexedPath = Path.Combine(rootDirectory, "insert-indexed.db");

        var plainSeconds = InsertSample(plainPath, withCandidateIndex: false);
        var indexedSeconds = InsertSample(indexedPath, withCandidateIndex: true);

        Program.Report($"插入 {InsertSampleRows:N0} 行（无候选索引）", $"{plainSeconds:F2} 秒");
        Program.Report($"插入 {InsertSampleRows:N0} 行（有候选索引）", $"{indexedSeconds:F2} 秒");

        var perRowMicroseconds = (indexedSeconds - plainSeconds) * 1_000_000 / InsertSampleRows;
        var slowdown = indexedSeconds > 0 ? (indexedSeconds - plainSeconds) / indexedSeconds * 100 : 0;

        Program.Report("写入变慢", $"{slowdown:F1}%（每行多 {perRowMicroseconds:F1} 微秒）");

        Console.WriteLine();
        Console.WriteLine("  说明：Files 表本来就有 4 个索引（3 个普通 + 1 个唯一）。");
        Console.WriteLine("        再加一个索引，每次写入都要多维护一棵 B 树。");
        Console.WriteLine("        扫描走的是事务批次，所以要看绝对差值而不是百分比：");
        Console.WriteLine($"        33 万文件约多花 {perRowMicroseconds * 330_000 / 1_000_000:F1} 秒。");

        SqliteConnection.ClearAllPools();

        TryDelete(plainPath);
        TryDelete(indexedPath);
    }

    private static double InsertSample(string databasePath, bool withCandidateIndex)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        var library = new LibraryModel { Name = "写入影响测试", RootPath = @"E:\WEN-Benchmark-Only" };
        database.AddLibrary(library);

        if (withCandidateIndex)
        {
            CreateCandidateIndex(databasePath);
        }

        var watch = Stopwatch.StartNew();

        using (var batch = database.BeginBatch())
        {
            for (var i = 0; i < InsertSampleRows; i++)
            {
                AddFile(database, library.Id, i, Program.BuildHash(i), 1024L + i % 4096 * 32L);
            }
        }

        watch.Stop();
        return watch.Elapsed.TotalSeconds;
    }

    // ================================================================
    // 对照实验：没有统计信息会怎样
    // ================================================================

    /// <summary>
    /// 把统计信息丢掉再测一遍，看看优化器「瞎猜」的代价。
    ///
    /// ============================================================
    /// 【这一节存在的意义】
    /// ============================================================
    /// 它是「必须在扫描 / Hash 之后跑 ANALYZE」这个决定的证据。
    /// 没有统计信息时，SQLite 对任何等值条件都按「大约命中 10 行」估算，
    /// 于是认为 Status='ACTIVE'（实际 30 万行）和 FileHash='xxx'（实际几行）
    /// 一样便宜 —— 结果选了 IX_Files_Status，把 30 万条索引项全扫一遍。
    ///
    /// 跑 ANALYZE 之后优化器改用 IX_Files_FileHash 直接定位，
    /// 而【一个新索引都不用加】。
    /// </summary>
    private static void MeasureWithoutStatistics(
        DatabaseService database,
        SeedResult seed,
        string databasePath,
        Measurement production,
        Measurement withIndex)
    {
        Program.Section("11. 对照实验：如果没有统计信息会怎样");

        // 回到生产 schema（去掉候选索引），再抹掉统计信息。
        // 两处 ClearAllPools 很关键：SQLite 会把 schema 缓存在连接里，
        // 不把连接池清掉的话，EXPLAIN 可能还在用「有统计信息时」的旧缓存，
        // 打出来的查询计划就会和真实执行的计划对不上（而耗时却是真实的，非常误导人）。
        DropCandidateIndex(databasePath);
        SqliteConnection.ClearAllPools();

        DropStatistics(databasePath);
        SqliteConnection.ClearAllPools();

        Console.WriteLine("  模拟「从没跑过 ANALYZE」的状态：");
        Console.WriteLine();
        ReportDuplicateQueryPlans(databasePath);

        var noStats = MeasureAndPrintDuplicateQueries(database, seed);

        Console.WriteLine();
        Console.WriteLine("  ── 三种状态汇总（毫秒）──");
        Console.WriteLine($"  {"查询",-30}{"无统计信息",14}{"生产配置",12}{"再加候选索引",16}");
        Console.WriteLine($"  {new string('-', 74)}");

        ReportRow("重复统计", noStats.SummaryMs, production.SummaryMs, withIndex.SummaryMs);
        ReportRow("分组第 1 页", noStats.FirstPageMs, production.FirstPageMs, withIndex.FirstPageMs);
        ReportRow("分组第 100 页", noStats.Page100Ms, production.Page100Ms, withIndex.Page100Ms);
        ReportRow("分组最后一页", noStats.LastPageMs, production.LastPageMs, withIndex.LastPageMs);
        ReportRow("组内文件（一个 Hash）", noStats.FilesByHashMs, production.FilesByHashMs, withIndex.FilesByHashMs);

        Console.WriteLine();
        Console.WriteLine("  生产配置 = 原有索引 + ANALYZE（不加新索引）。");
        Console.WriteLine("  对照组的数字就是「忘了跑 ANALYZE」的代价。");
    }

    private static void ReportRow(string label, double a, double b, double c)
        => Console.WriteLine($"  {label,-30}{a,12:F1}  {b,10:F1}  {c,14:F1}");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 临时文件删不掉不影响基准测试结果
        }
    }
}
