using System.Diagnostics;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// 在**真实规模的真实数据**上测量查询路径的耗时。
///
/// ============================================================
/// 【为什么不直接用合成数据（--rows 300000）就够了】
/// ============================================================
/// 合成数据回答的是「30 万行会不会崩」，但真实库和它有两点不一样：
///   · 真实库有 53.8 万行，而且**分布极不均匀** ——
///     一个库里 31 万个文件、另一个库里 1.6 万个，索引选择率差很多；
///   · 真实的 FullPath 长得多、目录层级深得多，而 Stage 9 的
///     「音效包」聚合恰恰是在 FullPath 上做 substr + GROUP BY。
/// 这两点都可能让「合成数据上很快」的查询在真实库上变成几十秒。
///
/// ============================================================
/// 【安全：绝不打开真实库本身】
/// ============================================================
/// 本模式做的是「把真实库**复制**一份到临时目录，然后在副本上跑」。
/// 真实库文件从头到尾【不会被打开】，连只读都不会 ——
/// 所以无论下面这段代码写错什么，都不可能改动正式数据。
/// 副本用 <see cref="RealDelete"/> 彻底删除，不留回收站条目。
/// </summary>
internal static class RealDatabaseVerification
{
    public static int Run(string[] args)
    {
        var source = ReadArgument(args, "--source") ?? AppPaths.Default.DatabaseFile;

        Section("WEN Sound Cleaner · 真实库查询性能（在副本上测量）");

        if (!File.Exists(source))
        {
            Console.WriteLine($"找不到数据库：{source}");
            return 1;
        }

        var sourceSize = new FileInfo(source).Length;

        Console.WriteLine($"真实库路径  : {source}");
        Console.WriteLine($"真实库大小  : {sourceSize:N0} 字节（{sourceSize / 1024.0 / 1024.0:N2} MB）");
        Console.WriteLine("⚠️ 真实库本身不会被打开，下面全部在临时副本上跑。");
        Console.WriteLine();

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerRealDbCheck",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var copyPath = Path.Combine(root, "real-copy.db");

        try
        {
            var copyWatch = Stopwatch.StartNew();
            File.Copy(source, copyPath, overwrite: false);
            copyWatch.Stop();

            Console.WriteLine($"复制耗时    : {copyWatch.ElapsedMilliseconds:N0} 毫秒");

            var database = new DatabaseService(copyPath, "memory");
            database.Initialize();

            PrintStructure(database);
            MeasureQueries(database);

            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine();
            Console.WriteLine($"运行失败：{exception.GetType().Name} {exception.Message}");
            return 1;
        }
        finally
        {
            try
            {
                RealDelete.DirectoryTree(root);
            }
            catch (Exception)
            {
                // 临时目录删不掉不该让整个测量算失败。
            }
        }
    }

    // ================================================================
    // 结构：先证明副本和真实库是同一个结构
    // ================================================================

    private static void PrintStructure(DatabaseService database)
    {
        Section("1. 副本的结构（应当与正式库完全一致）");

        using var connection = database.OpenConnection();

        long Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        Console.WriteLine($"user_version          : {Scalar("PRAGMA user_version")}");

        foreach (var table in new[] { "Libraries", "Files", "Operations" })
        {
            Console.WriteLine($"{table,-22}: {Scalar($"SELECT COUNT(*) FROM {table}")} 行");
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%' ORDER BY name";

            using var reader = command.ExecuteReader();

            var names = new List<string>();

            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }

            Console.WriteLine($"索引数量              : {names.Count}");
        }

        // 库的构成：哪个库多大，直接决定下面每个查询要扫多少行。
        //
        // ⚠️ RootPath 在 Libraries 表上，不在 Files 表上 ——
        //    这里必须 JOIN，而不是从 Files 里取一个不存在的列。
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT f.LibraryId,
                       l.RootPath,
                       COUNT(*) AS Total,
                       SUM(CASE WHEN f.Status = 'ACTIVE' THEN 1 ELSE 0 END) AS Active,
                       SUM(CASE WHEN f.FileHash IS NOT NULL THEN 1 ELSE 0 END) AS Hashed
                FROM Files f
                JOIN Libraries l ON l.Id = f.LibraryId
                GROUP BY f.LibraryId
                ORDER BY Total DESC
                """;

            using var reader = command.ExecuteReader();

            Console.WriteLine();
            Console.WriteLine("  库 Id  总行数       ACTIVE     已算Hash    根目录");

            while (reader.Read())
            {
                Console.WriteLine(
                    $"  {reader.GetInt64(0),-6} {reader.GetInt64(2),-11:N0} {reader.GetInt64(3),-11:N0} "
                    + $"{reader.GetInt64(4),-11:N0} {reader.GetString(1)}");
            }
        }
    }

    // ================================================================
    // 查询耗时
    // ================================================================

    private static void MeasureQueries(DatabaseService database)
    {
        var libraries = database.GetLibraries();

        Section("2. 界面每次操作会触发的查询");

        // ---------- 2.1 音效库列表 ----------
        Measure("音效库列表（GetLibraries）", 20, () => database.GetLibraries());

        // ---------- 2.2 每个库的统计摘要 ----------
        foreach (var library in libraries)
        {
            var id = library.Id;

            Measure(
                $"库摘要 · {Shorten(library.RootPath)}（GetLibrarySummary）",
                5,
                () => database.GetLibrarySummary(id));

            Measure(
                $"待算 Hash 计数 · {Shorten(library.RootPath)}（CountFilesNeedingHash）",
                3,
                () => database.CountFilesNeedingHash(id));

            Measure(
                $"文件计数 · {Shorten(library.RootPath)}（CountFiles，ACTIVE）",
                3,
                () => database.CountFiles(new FileQuery { LibraryId = id, Status = "ACTIVE" }));

            Measure(
                $"分页第 1 页 · {Shorten(library.RootPath)}（GetFilesPaged）",
                5,
                () => database.GetFilesPaged(
                    new FileQuery { LibraryId = id, Status = "ACTIVE", Page = 1, PageSize = 100 }));

            // 深翻页是最容易退化的地方：如果实现是「先全读出来再切」，
            // 第 5000 页会比第 1 页慢几十倍。
            Measure(
                $"分页第 5000 页 · {Shorten(library.RootPath)}（GetFilesPaged）",
                3,
                () => database.GetFilesPaged(
                    new FileQuery { LibraryId = id, Status = "ACTIVE", Page = 5000, PageSize = 100 }));
        }

        Section("3. 精确重复（Stage 5）：全表 GROUP BY FileHash");

        Measure("重复统计（GetDuplicateSummary）", 3, () => database.GetDuplicateSummary());
        Measure("重复组计数（CountDuplicateHashGroups）", 3, () => database.CountDuplicateHashGroups());
        Measure(
            "重复组第 1 页（GetDuplicateHashGroupsPaged）",
            3,
            () => database.GetDuplicateHashGroupsPaged(1, FileQuery.DefaultDuplicateGroupPageSize));

        Section("4. 音效包级聚合（Stage 9）：按父目录 GROUP BY");

        foreach (var library in libraries)
        {
            var id = library.Id;
            var rootPath = library.RootPath;

            Measure(
                $"音效包清单 · {Shorten(rootPath)}（GetPackages）",
                2,
                () => database.GetPackages(rootPath, 5000, id));
        }

        Section("5. 查询计划：确认走的是索引，而不是全表扫");
        ExplainDuplicateGrouping(database);
    }

    private static void ExplainDuplicateGrouping(DatabaseService database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            EXPLAIN QUERY PLAN
            SELECT FileHash, COUNT(*)
            FROM Files
            WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
            GROUP BY FileHash
            HAVING COUNT(*) > 1
            """;

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            Console.WriteLine("  " + reader.GetString(reader.FieldCount - 1));
        }
    }

    /// <summary>
    /// 跑 <paramref name="times"/> 次并报告最快 / 最慢。
    ///
    /// ⚠️ 刻意报**最快**而不是平均：这一组测量的目的是回答
    ///    「用户点下去要等多久」。第一次调用往往带着 JIT 和冷缓存，
    ///    把它混进平均值里会把结论拖向悲观。最快值代表「热起来之后的样子」，
    ///    最慢值代表「最坏情况」，两个一起看才有意义。
    /// </summary>
    private static void Measure(string title, int times, Action action)
    {
        action(); // 预热一次，把 JIT / 连接建立排除在计时之外

        var best = long.MaxValue;
        var worst = 0L;

        for (var index = 0; index < times; index++)
        {
            var watch = Stopwatch.StartNew();
            action();
            watch.Stop();

            best = Math.Min(best, watch.ElapsedMilliseconds);
            worst = Math.Max(worst, watch.ElapsedMilliseconds);
        }

        Console.WriteLine($"  {title,-58} 最快 {best,7:N0} ms   最慢 {worst,7:N0} ms");
    }

    private static string Shorten(string path)
    {
        const int limit = 18;

        if (path.Length <= limit)
        {
            return path;
        }

        return "…" + path[^limit..];
    }

    private static string? ReadArgument(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', 78));
        Console.WriteLine("  " + title);
        Console.WriteLine(new string('=', 78));
        Console.WriteLine();
    }
}
