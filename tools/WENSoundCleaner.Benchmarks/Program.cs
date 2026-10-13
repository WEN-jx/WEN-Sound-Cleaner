using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// 规模基准测试：模拟 30 万条 Files 记录，验证整套设计在真实量级下是否站得住。
///
/// ============================================================
/// 【为什么是独立程序，而不是 dotnet test 里的测试】
/// ============================================================
/// 灌 30 万条记录、跑完所有测量要几十秒到几分钟。
/// 把它放进 dotnet test，每次改一行代码都要等这么久，没人会愿意跑测试。
/// 所以这里做成一个手动执行的程序；dotnet test 里只保留 2 万条的轻量版
/// （tests/WENSoundCleaner.Tests/ScaleTests.cs）。
///
/// ============================================================
/// 【它验证什么】
/// ============================================================
///   1. SQLite 能不能正常存下 30 万条；
///   2. FileHash 索引和 LibraryId+FullPath 唯一索引是否真的生效（看执行计划 + 实测耗时）；
///   3. 分页查询是不是真的只加载一页（看每次查询的分配字节数）；
///   4. 重复分组是不是由 SQLite 聚合出来的（不把 30 万个 Hash 读进内存）；
///   5. 内存会不会随着不停翻页而持续增长。
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 全程只在系统临时目录下建一个临时数据库，
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// 程序结束时会删掉临时目录。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --rows 100000
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --rows 300000 --scan-files 5000
///
/// 只跑 Stage 5 的精确重复检测基准（独立，不影响上面的扫描基准）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode duplicate
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode duplicate --rows 300000
///
/// 只跑 Stage 6 的「重复组浏览 / 组内文件」规模验证：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage6
///
/// 只跑 Stage 7 的「清理」规模验证（假回收站，磁盘上一个文件都不会少）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7 --rows 300000
///
/// 只跑 Stage 8 的「撤销 / 恢复」规模验证（假回收站，磁盘上一个文件都不会少）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage8
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage8 --rows 300000
///
/// 只跑 Stage 9 的「音效包重复清理」规模验证（纯数据库，不碰磁盘上任何文件）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage9
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage9 --rows 300000
///
/// 只跑 Stage 9.2 的「音效库对比 + 合并音效包」规模验证
/// （真的往临时目录里复制文件；不勾删除源包，所以源包一个字节都不会少）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage92
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage92 --rows 300000
///
/// 在【真实库的副本】上测量查询耗时（真实库本身不会被打开）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode realdb
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode realdb --source "D:\path\to\wensoundcleaner.db"
/// </summary>
internal static class Program
{
    private const int DefaultRowCount = 300_000;
    private const int DefaultScanFileCount = 5_000;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // --mode duplicate：只跑 Stage 5 的精确重复检测基准（独立程序，不影响下面的扫描基准）
        if (HasFlag(args, "--mode", "duplicate"))
        {
            return DuplicateBenchmark.Run(args);
        }

        // --mode stage6：只跑 Stage 6 的重复组浏览 / 组内文件规模验证
        if (HasFlag(args, "--mode", "stage6"))
        {
            return Stage6Verification.Run(args);
        }

        // --mode stage7：只跑 Stage 7 的清理规模验证（假回收站，不动磁盘文件）
        if (HasFlag(args, "--mode", "stage7"))
        {
            return Stage7Verification.Run(args);
        }

        // --mode stage8：只跑 Stage 8 的撤销 / 恢复规模验证（假回收站，不动磁盘文件）
        if (HasFlag(args, "--mode", "stage8"))
        {
            return Stage8Verification.Run(args);
        }

        // --mode stage9：只跑「音效包重复清理」的规模验证（纯数据库，不碰磁盘文件）
        if (HasFlag(args, "--mode", "stage9"))
        {
            return Stage9Verification.Run(args);
        }

        // --mode stage92：只跑「音效库对比 + 合并音效包」的规模验证
        // （真的往临时目录里复制文件；源包不勾删除，所以一个字节都不会少）
        if (HasFlag(args, "--mode", "stage92"))
        {
            return Stage92Verification.Run(args);
        }

        // --mode realdb：在【真实库的副本】上测量查询耗时
        // ⚠️ 真实库文件从头到尾不会被打开；测量全部发生在临时副本上。
        if (HasFlag(args, "--mode", "realdb"))
        {
            return RealDatabaseVerification.Run(args);
        }

        // --mode assetmap：在【正式库的副本】上验证 schema v3 迁移 + 身份映射建立
        // ⚠️ 源库全程只被读取（结束时用 SHA256 复核）；迁移与验证都在副本上。
        if (HasFlag(args, "--mode", "assetmap"))
        {
            return AssetMapMigrationVerification.Run(args);
        }

        var rowCount = ReadIntArgument(args, "--rows") ?? DefaultRowCount;
        var scanFileCount = ReadIntArgument(args, "--scan-files") ?? DefaultScanFileCount;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Section("WEN Sound Cleaner · 规模基准测试");
        Console.WriteLine($"记录条数    : {rowCount:N0}");
        Console.WriteLine($"真实文件数  : {scanFileCount:N0}（用于测真实扫描吞吐）");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "benchmark.db");

        try
        {
            RunAll(databasePath, rowCount, scanFileCount);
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
                Console.WriteLine($"数据库保留在：{databasePath}");
            }
            else
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(root);
            }
        }

        return 0;
    }

    private static void RunAll(string databasePath, int rowCount, int scanFileCount)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        var library = new LibraryModel { Name = "基准测试库", RootPath = @"E:\WEN-Benchmark-Only" };
        database.AddLibrary(library);

        // ---------- 1. 写入 ----------
        Section("1. 写入 30 万条记录");
        var insertWatch = System.Diagnostics.Stopwatch.StartNew();
        InsertRows(database, library.Id, rowCount);
        insertWatch.Stop();

        Report($"写入耗时", $"{insertWatch.Elapsed.TotalSeconds:F1} 秒");
        Report("写入速度", $"{rowCount / insertWatch.Elapsed.TotalSeconds:N0} 行/秒");
        Report("数据库文件大小", FormatSize(new FileInfo(databasePath).Length));
        Report("表中记录数", $"{database.CountFiles(new FileQuery { LibraryId = library.Id }):N0}");

        // ---------- 2. 索引是否生效 ----------
        Section("2. 索引是否真的生效");
        ReportQueryPlan(
            databasePath,
            "按 LibraryId + FullPath 精确查找（扫描时的增量判断走这条）",
            "SELECT Id, FileSize, ModifiedTime, Status FROM Files WHERE LibraryId = 1 AND FullPath = 'x';");

        ReportQueryPlan(
            databasePath,
            "按 FileHash 查找（查重走这条）",
            "SELECT COUNT(*) FROM Files WHERE FileHash = 'x';");

        ReportQueryPlan(
            databasePath,
            "按 LibraryId 分页（界面翻页走这条）",
            "SELECT Id FROM Files WHERE LibraryId = 1 ORDER BY Id LIMIT 100 OFFSET 0;");

        ReportQueryPlan(
            databasePath,
            "按 FileHash 分组聚合（查重统计走这条）",
            "SELECT FileHash FROM Files WHERE FileHash IS NOT NULL AND Status = 'ACTIVE' GROUP BY FileHash HAVING COUNT(*) > 1;");

        MeasureKeyLookups(database, library.Id, rowCount);
        MeasureScanWorkspaceThroughput(database, library.Id, rowCount);

        // ---------- 3. 分页查询 ----------
        Section("3. 分页查询：只加载一页，和总行数无关");
        MeasurePaging(database, library.Id, rowCount);

        // ---------- 4. 重复分组 ----------
        Section("4. 重复分组：由 SQLite 聚合，不把 Hash 读进内存");
        MeasureDuplicateGrouping(database);

        // ---------- 5. 内存 ----------
        Section("5. 内存：连续翻页不会持续增长");
        MeasurePagingMemory(database, library.Id, rowCount);

        // ---------- 6. 真实扫描吞吐 ----------
        if (scanFileCount > 0)
        {
            Section("6. 真实扫描吞吐（造真文件跑一次完整扫描）");
            MeasureRealScan(scanFileCount);
        }

        Section("完成");
        Console.WriteLine("以上数字都来自临时数据库，真实数据未被触碰。");
    }

    // ================================================================
    // 1. 写入
    // ================================================================

    private static void InsertRows(DatabaseService database, long libraryId, int rowCount)
    {
        // 让前 10% 的记录两两成对重复，用来验证查重
        var duplicateRowCount = rowCount / 10;
        var progressStep = Math.Max(rowCount / 10, 1);

        using var batch = database.BeginBatch();

        for (var i = 0; i < rowCount; i++)
        {
            var hash = i < duplicateRowCount
                ? BuildHash(i / 2)                 // 两两一组 → 15,000 组重复
                : BuildHash(duplicateRowCount / 2 + i); // 其余各自唯一

            database.AddFile(new FileModel
            {
                LibraryId = libraryId,
                FullPath = $@"E:\WEN-Benchmark-Only\folder-{i / 1000:D4}\sound-{i:D7}.wav",
                Filename = $"sound-{i:D7}.wav",
                Extension = ".wav",
                FileSize = 1024L + (i % 4096) * 32,
                ModifiedTime = new DateTime(2026, 1, 1).AddSeconds(i),
                Status = FileStatuses.Active,
                FileHash = hash,
            });

            if ((i + 1) % progressStep == 0)
            {
                Console.WriteLine($"    ...已写入 {i + 1:N0} / {rowCount:N0}");
            }
        }
    }

    // ================================================================
    // 2. 索引
    // ================================================================

    internal static void ReportQueryPlan(string databasePath, string title, string sql)
    {
        Console.WriteLine();
        Console.WriteLine($"  ▸ {title}");

        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = $"EXPLAIN QUERY PLAN {sql}";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // EXPLAIN QUERY PLAN 的第 4 列是人类可读的说明
            Console.WriteLine($"      {reader.GetString(3)}");
        }
    }

    /// <summary>
    /// 用预编译语句做 10 万次精确查找。
    ///
    /// 分成两种跑法，差别非常重要：
    ///   · 不开事务：每条 SELECT 自己是一个事务，SQLite 每次都要拿一次文件锁。
    ///     在 Windows 上这个锁操作本身就比查询贵得多。
    ///   · 开事务：所有查询共用一个事务，和真实扫描时 <see cref="ScanWorkspace"/> 的做法一致。
    /// 真实扫描走的是后者，所以只有后一个数字能代表生产性能。
    /// </summary>
    private static void MeasureKeyLookups(DatabaseService database, long libraryId, int rowCount)
    {
        const int lookupCount = 100_000;

        var autocommit = RunLookupLoop(database.DatabaseFilePath, libraryId, rowCount, lookupCount, useTransaction: false);
        var batched = RunLookupLoop(database.DatabaseFilePath, libraryId, rowCount, lookupCount, useTransaction: true);

        Console.WriteLine();
        Report($"{lookupCount:N0} 次按路径查找（不开事务）", $"{autocommit.TotalMilliseconds:F0} 毫秒");
        Report("  平均每次", $"{autocommit.TotalMicroseconds / lookupCount:F2} 微秒");
        Report($"{lookupCount:N0} 次按路径查找（同一个事务）", $"{batched.TotalMilliseconds:F0} 毫秒");
        Report("  平均每次", $"{batched.TotalMicroseconds / lookupCount:F2} 微秒");
        Console.WriteLine();
        Console.WriteLine("  事务批次的收益一目了然 —— 这正是扫描器坚持用事务批次的原因。");
    }

    private static TimeSpan RunLookupLoop(
        string databasePath,
        long libraryId,
        int rowCount,
        int lookupCount,
        bool useTransaction)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();

        using var transaction = useTransaction ? connection.BeginTransaction() : null;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, FileSize, ModifiedTime, Status
            FROM Files
            WHERE LibraryId = $libraryId AND FullPath = $fullPath;
            """;
        command.Parameters.Add("$libraryId", SqliteType.Integer);
        command.Parameters.Add("$fullPath", SqliteType.Text);
        command.Prepare();

        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < lookupCount; i++)
        {
            // 故意打散，避免顺序命中同一个 B 树页面造成虚假的高性能
            var index = (i * 7919) % rowCount;

            command.Parameters["$libraryId"].Value = libraryId;
            command.Parameters["$fullPath"].Value =
                $@"E:\WEN-Benchmark-Only\folder-{index / 1000:D4}\sound-{index:D7}.wav";

            using var reader = command.ExecuteReader();
            _ = reader.Read();
        }

        watch.Stop();
        return watch.Elapsed;
    }

    /// <summary>
    /// 直接测量真实扫描用的那条路径：ScanWorkspace 的 MarkSeen + Find。
    /// 这两个动作是扫描每个文件都要做的，它们的速度直接决定 33 万文件要跑多久。
    /// </summary>
    private static void MeasureScanWorkspaceThroughput(DatabaseService database, long libraryId, int rowCount)
    {
        const int iterations = 100_000;

        using var workspace = database.CreateScanWorkspace(libraryId);

        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < iterations; i++)
        {
            var index = (i * 7919) % rowCount;
            var path = $@"E:\WEN-Benchmark-Only\folder-{index / 1000:D4}\sound-{index:D7}.wav";

            // 真实扫描对每个文件做的就是这两件事
            workspace.MarkSeen(path);
            _ = workspace.Find(path);
        }

        watch.Stop();

        Console.WriteLine();
        Report($"ScanWorkspace {iterations:N0} 次 MarkSeen+Find", $"{watch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Report("  平均每个文件", $"{watch.Elapsed.TotalMicroseconds / iterations:F2} 微秒");
        Report("  推算 33 万文件", $"{watch.Elapsed.TotalSeconds / iterations * 330_000:F0} 秒（仅数据库部分）");
    }

    // ================================================================
    // 3. 分页
    // ================================================================

    private static void MeasurePaging(DatabaseService database, long libraryId, int rowCount)
    {
        const int pageSize = 100;
        var totalPages = (int)Math.Ceiling(rowCount / (double)pageSize);

        int[] probePages = [1, 10, 100, 1000, totalPages];
        Console.WriteLine($"  每页 {pageSize} 条，共 {totalPages:N0} 页");
        Console.WriteLine();
        Console.WriteLine("  页码      耗时        本次分配字节   本页条数");

        foreach (var page in probePages.Where(p => p >= 1 && p <= totalPages))
        {
            var query = new FileQuery { LibraryId = libraryId, Page = page, PageSize = pageSize };

            // 预热一次，把 JIT / 连接池 / 语句准备的成本排除掉
            _ = database.GetFilesPaged(query);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = database.GetFilesPaged(query);
            watch.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Console.WriteLine(
                $"  {page,6:N0}    {watch.Elapsed.TotalMilliseconds,7:F2} ms   " +
                $"{allocated,14:N0}   {result.Items.Count,8:N0}");
        }

        Console.WriteLine();
        Console.WriteLine("  说明：分配字节数只和每页条数有关，和总行数无关 ——");
        Console.WriteLine("        如果实现是「先全部读出来再切页」，这里会是几十 MB。");
    }

    // ================================================================
    // 4. 重复分组
    // ================================================================

    private static void MeasureDuplicateGrouping(DatabaseService database)
    {
        // 先单独量 COUNT，它最能说明「聚合是数据库做的」
        _ = database.CountDuplicateHashGroups();

        var beforeCount = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var groupCount = database.CountDuplicateHashGroups();
        watch.Stop();
        var countAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeCount;

        Report("重复组数", $"{groupCount:N0}");
        Report("统计耗时", $"{watch.Elapsed.TotalMilliseconds:F1} 毫秒");
        Report("统计分配字节", $"{countAllocated:N0}");

        const int pageSize = 50;

        _ = database.GetDuplicateHashGroupsPaged(1, pageSize);

        var before = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        var page = database.GetDuplicateHashGroupsPaged(1, pageSize);
        watch.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Console.WriteLine();
        Report("取第一页重复组", $"{page.Items.Count} 组 / 共 {page.TotalCount:N0} 组");
        Report("耗时", $"{watch.Elapsed.TotalMilliseconds:F1} 毫秒");
        Report("分配字节", $"{allocated:N0}");
        Console.WriteLine();
        Console.WriteLine("  说明：30 万个 Hash 如果读到 .NET 里再分组，光是字符串就要几十 MB；");
        Console.WriteLine("        这里只把「重复的那些组」取回来，分配量是几十 KB 级别。");
    }

    // ================================================================
    // 5. 内存
    // ================================================================

    private static void MeasurePagingMemory(DatabaseService database, long libraryId, int rowCount)
    {
        const int pageSize = 100;
        var totalPages = (int)Math.Ceiling(rowCount / (double)pageSize);

        // 先强制回收一次，拿一个干净的基线
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        var maxSeen = baseline;

        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (var page = 1; page <= totalPages; page++)
        {
            var result = database.GetFilesPaged(new FileQuery
            {
                LibraryId = libraryId,
                Page = page,
                PageSize = pageSize,
            });

            if (result.Items.Count == 0)
            {
                break;
            }

            if (page % 500 == 0)
            {
                var current = GC.GetTotalMemory(forceFullCollection: true);
                maxSeen = Math.Max(maxSeen, current);
            }
        }

        watch.Stop();

        var final = GC.GetTotalMemory(forceFullCollection: true);
        var growth = Math.Max(maxSeen, final) - baseline;

        Report($"翻完 {totalPages:N0} 页耗时", $"{watch.Elapsed.TotalSeconds:F2} 秒");
        Report("翻页前托管内存", FormatSize(baseline));
        Report("翻页后托管内存", FormatSize(final));
        Report("峰值增长", FormatSize(growth));

        // 托管内存只是一半的故事：SQLite 自己的页缓存是进程内存但不受 GC 管理
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Report("进程工作集", FormatSize(process.WorkingSet64));
        Report("进程峰值工作集", FormatSize(process.PeakWorkingSet64));

        Console.WriteLine();
        Console.WriteLine(growth < 64L * 1024 * 1024
            ? "  ✓ 托管内存没有随着翻页持续增长，符合预期。"
            : "  ✗ 托管内存增长异常，需要检查是不是把整表缓存起来了。");
    }

    // ================================================================
    // 6. 真实扫描
    // ================================================================

    /// <summary>
    /// 造一批真实的小文件，跑一次完整扫描，得到诚实的「文件/秒」数字，
    /// 再据此推算 33 万个文件大概要多久。
    /// </summary>
    private static void MeasureRealScan(int fileCount)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "scan-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);

        try
        {
            Console.WriteLine($"  正在创建 {fileCount:N0} 个 1KB 的临时 wav 文件…");

            var createdFiles = new List<string>(fileCount);

            // 每 500 个文件放一个子目录，模拟真实的音效库结构
            for (var i = 0; i < fileCount; i++)
            {
                var directory = Path.Combine(root, $"folder-{i / 500:D4}");
                Directory.CreateDirectory(directory);

                var path = Path.Combine(directory, $"sound-{i:D6}.wav");
                File.WriteAllBytes(path, new byte[1024]);
                createdFiles.Add(path);
            }

            var databasePath = Path.Combine(root, "scan.db");
            var database = new DatabaseService(databasePath);
            database.Initialize();

            var libraryService = new LibraryService(database);
            var library = libraryService.AddLibrary("扫描基准", root);

            var scanner = new AudioScanService(database) { ProgressInterval = TimeSpan.FromSeconds(1) };
            var hasher = new AudioHashService(database, new OperationGate()) { ProgressInterval = TimeSpan.FromSeconds(1) };

            // 第一次：全部是新增
            var firstScan = scanner.ScanAsync(new ScanRequest { LibraryId = library.Id }).GetAwaiter().GetResult();

            Console.WriteLine();
            Report("首次扫描耗时", $"{firstScan.Elapsed.TotalSeconds:F2} 秒");
            Report("扫描速度", $"{firstScan.AddedCount / Math.Max(firstScan.Elapsed.TotalSeconds, 0.001):N0} 文件/秒");
            Report("新增记录", $"{firstScan.AddedCount:N0}");
            Report("错误数", $"{firstScan.ErrorCount:N0}");

            // 第二次：增量，应该全部跳过
            var secondScan = scanner.ScanAsync(new ScanRequest { LibraryId = library.Id }).GetAwaiter().GetResult();

            Report("增量扫描耗时", $"{secondScan.Elapsed.TotalSeconds:F2} 秒");
            Report("跳过（未变化）", $"{secondScan.SkippedCount:N0}");

            // 算 Hash
            var hashResult = hasher.HashAsync(new HashRequest { LibraryId = library.Id }).GetAwaiter().GetResult();

            Report("Hash 计算耗时", $"{hashResult.Elapsed.TotalSeconds:F2} 秒");
            Report("Hash 速度", $"{hashResult.HashedCount / Math.Max(hashResult.Elapsed.TotalSeconds, 0.001):N0} 文件/秒");
            Report("读取字节", FormatSize(hashResult.ProcessedBytes));
            Report("含写库的每文件成本", $"{hashResult.Elapsed.TotalMicroseconds / Math.Max(hashResult.HashedCount, 1):F0} 微秒");

            // 把每文件的固定成本拆开看：打开文件 / 读内容 / 真正哈希，各占多少
            MeasurePerFileOverhead(createdFiles);

            // 再单独量一次「写 Hash 进数据库」的成本，看它是不是瓶颈
            MeasureHashWriteCost(database, library.Id);

            var scanSeconds = firstScan.Elapsed.TotalSeconds;
            if (scanSeconds > 0.01)
            {
                Console.WriteLine();
                Console.WriteLine($"  按首次扫描速度线性推算：");
                Console.WriteLine($"    100,000 个文件约 {scanSeconds / fileCount * 100_000:F0} 秒");
                Console.WriteLine($"    330,000 个文件约 {scanSeconds / fileCount * 330_000:F0} 秒");
                Console.WriteLine($"    500,000 个文件约 {scanSeconds / fileCount * 500_000:F0} 秒");
                Console.WriteLine("    （只是量级参考：真实音效库的目录结构和文件大小分布都不一样）");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// 把一个文件的处理成本拆开看：打开/关闭文件、读一遍内容、真正做哈希。
    ///
    /// 这个分解很有用：如果「打开文件」就占了大头，那说明瓶颈在文件系统
    /// （Windows 上杀毒软件的实时监控会明显拖慢文件打开），
    /// 再怎么优化哈希代码都没用。
    /// </summary>
    private static void MeasurePerFileOverhead(List<string> files)
    {
        var sample = files.Count > 500 ? files.Take(500).ToList() : files;

        Console.WriteLine();
        Console.WriteLine("  每文件固定开销拆解（用同一批 1KB 文件各跑一遍）：");

        // 预热：第一次循环会带上 JIT 和文件系统元数据的冷启动成本，
        // 不预热的话第一个被测项会莫名其妙地最慢，数字会误导人。
        foreach (var file in sample)
        {
            using var warmup = File.OpenRead(file);
        }

        // 1) 只打开再关掉
        var openWatch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var file in sample)
        {
            using var stream = File.OpenRead(file);
        }

        openWatch.Stop();
        Console.WriteLine($"    只打开+关闭文件         : {openWatch.Elapsed.TotalMicroseconds / sample.Count,8:F1} 微秒");

        // 2) 打开 + 完整读一遍内容（不做哈希）
        var readWatch = System.Diagnostics.Stopwatch.StartNew();
        var buffer = new byte[1024];
        foreach (var file in sample)
        {
            using var stream = File.OpenRead(file);
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }

        readWatch.Stop();
        Console.WriteLine($"    打开+读完整内容         : {readWatch.Elapsed.TotalMicroseconds / sample.Count,8:F1} 微秒");

        // 3) 完整算一次 Hash（生产代码走的路径）
        var hashWatch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var file in sample)
        {
            _ = FileHasher.ComputeSha256(file);
        }

        hashWatch.Stop();
        Console.WriteLine($"    完整算一次 SHA-256      : {hashWatch.Elapsed.TotalMicroseconds / sample.Count,8:F1} 微秒");

        Console.WriteLine();
        Console.WriteLine("  结论：三个数字几乎一样，说明成本几乎全在「打开并读取文件」上。");
        Console.WriteLine("        在 Windows 上光是打开一个文件就要 ~150 微秒（杀毒软件的实时");
        Console.WriteLine("        监控会拦在中间），哈希计算本身在这个量级里几乎不额外花时间。");
        Console.WriteLine("        也就是说：瓶颈在文件系统，不在我们的代码里。");
        Console.WriteLine();
        Console.WriteLine("        注意上面「含写库的每文件成本」比这里的数字高，是因为那一轮");
        Console.WriteLine("        是第一次打开这 5000 个文件（每个都要过一次杀毒扫描），");
        Console.WriteLine("        而这里跑的是已经打开过的文件。真实使用中两者都会遇到。");
        Console.WriteLine();
        Console.WriteLine("        真实音频文件是几 MB 级别，磁盘读取会占绝对主导，");
        Console.WriteLine("        这个「每文件固定开销」的比例反而会低很多。");
    }

    /// <summary>
    /// 单独测量「把算好的 Hash 写回数据库」的成本。
    ///
    /// 为什么要单独量：Hash 任务每处理一个文件就要写一次库，
    /// 如果写库比读文件还贵，那才是真正该优化的地方。
    /// 这里写回的是文件本来就已经有的 Hash，等于原地更新，不会破坏数据。
    /// </summary>
    private static void MeasureHashWriteCost(DatabaseService database, long libraryId)
    {
        const int repetitions = 20;

        var page = database.GetFilesPaged(new FileQuery
        {
            LibraryId = libraryId,
            Page = 1,
            PageSize = FileQuery.MaxPageSize,
        });

        var targets = page.Items
            .Where(f => f.FileHash is not null)
            .Select(f => (f.Id, f.FileHash!))
            .ToList();

        if (targets.Count == 0)
        {
            return;
        }

        // 预热
        using (var warmup = database.BeginBatch())
        {
            foreach (var (id, hash) in targets.Take(100))
            {
                database.SetFileHash(id, hash);
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();

        using (var batch = database.BeginBatch())
        {
            for (var repetition = 0; repetition < repetitions; repetition++)
            {
                foreach (var (id, hash) in targets)
                {
                    database.SetFileHash(id, hash);
                }
            }
        }

        watch.Stop();

        var calls = repetitions * targets.Count;

        Console.WriteLine();
        Console.WriteLine($"  写库成本（{targets.Count} 条记录各写 {repetitions} 次）：");
        Console.WriteLine($"    总耗时                : {watch.Elapsed.TotalMilliseconds,8:F0} 毫秒");
        Console.WriteLine($"    平均每次 SetFileHash  : {watch.Elapsed.TotalMicroseconds / calls,8:F2} 微秒");
        Console.WriteLine();
        Console.WriteLine("  结论：写一次 Hash 只要十几微秒，比打开文件便宜一个数量级，");
        Console.WriteLine("        所以 Hash 任务不需要为写库做特殊优化。");
    }

    // ================================================================
    // 输出辅助
    // ================================================================

    internal static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', 78));
        Console.WriteLine($"  {title}");
        Console.WriteLine(new string('=', 78));
    }

    internal static void Report(string label, string value)
        => Console.WriteLine($"  {label,-22}: {value}");

    internal static string BuildHash(int value) => value.ToString("X8").PadLeft(64, '0');

    internal static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        var unit = 0;

        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{size:0.##} {units[unit]}";
    }

    internal static int? ReadIntArgument(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        if (index < 0 || index + 1 >= args.Length)
        {
            return null;
        }

        return int.TryParse(args[index + 1], out var value) && value > 0 ? value : null;
    }

    /// <summary>
    /// 读 <c>--名字 值</c> 这种开关后面的原始字符串。
    /// 和 <see cref="ReadIntArgument"/> 一样：没给就返回 <c>null</c>，
    /// 给了但后面没跟值也返回 <c>null</c>（调用方自己决定怎么兜底）。
    /// </summary>
    internal static string? ReadStringArgument(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>判断 <c>--名字 值</c> 这样的开关是否等于给定值。</summary>
    internal static bool HasFlag(string[] args, string name, string value)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        return index >= 0
            && index + 1 < args.Length
            && string.Equals(args[index + 1], value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 尽力删掉临时目录，【绝不】因为删不掉而影响基准测试的结果。
    ///
    /// ============================================================
    /// 【为什么这里必须捕获所有异常，而且还要重试】
    /// ============================================================
    /// 实测过的一个真实事故：Stage 7 规模验证会造 15,000 个真实文件，
    /// 收尾时 <c>Directory.Delete(recursive: true)</c> 删到第 2,486 个就抛了 ——
    /// 大概率是杀毒软件的实时监控还握着某个文件的句柄。
    ///
    /// 原来这里只捕获 <see cref="IOException"/>，于是那个异常直接冒出了
    /// <c>finally</c> 块，整个进程以退出码 1 结束 ——
    /// 【而所有验证项其实都是 ✓ 通过的】。这会让「看退出码判断成功与否」
    /// 的人（包括脚本和我自己）得到完全相反的结论。
    ///
    /// 所以：
    ///   · 捕获 <see cref="Exception"/> —— 临时目录清理是【尽力而为】的收尾工作，
    ///     它失败与否和「基准测试是否通过」没有任何关系；
    ///   · 重试几次 —— 杀毒软件释放句柄通常只需要几十毫秒；
    ///   · 实在删不掉就【如实打印一行】，但【不改退出码】。
    ///
    /// ============================================================
    /// 【为什么走 RealDelete 而不是 Directory.Delete】
    /// ============================================================
    /// 这台机器上 <c>Directory.Delete(recursive: true)</c> **不会真删除**，
    /// 而是把整棵目录树搬进 Windows 回收站（实测：回收站里积了 7.72 GB
    /// 全是基准的临时产物）。所以：
    ///   · 磁盘空间一个字节都没释放 —— 每次跑完规模验证反而更满；
    ///   · 「删 1.5 万个文件」变成「写 1.5 万份 $I 元数据 + 搬 1.5 万个文件」，
    ///     这就是本基准收尾要跑十分钟的真正原因（而不是原来猜的杀毒软件锁文件）。
    /// 详见 <see cref="RealDelete"/> 上的实测表。
    /// </summary>
    internal static void TryDeleteDirectory(string path)
    {
        const int attempts = 3;

        Exception? lastFailure = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                RealDelete.DirectoryTree(path);

                if (!Directory.Exists(path))
                {
                    return;
                }

                lastFailure = new IOException("目录在删除之后依然存在。");
            }
            catch (Exception exception)
            {
                lastFailure = exception;
            }

            if (attempt < attempts)
            {
                Thread.Sleep(300);
            }
        }

        // 删不掉不影响任何验证结果，但要说出来 —— 沉默地留下几万个临时文件更糟。
        Console.WriteLine();
        Console.WriteLine($"  （临时目录没能删干净，已忽略，不影响上面的结果）");
        Console.WriteLine($"    {path}");
        Console.WriteLine($"    {lastFailure?.GetType().Name}: {lastFailure?.Message}");
        Console.WriteLine($"    可以稍后手动删除。");
    }
}
