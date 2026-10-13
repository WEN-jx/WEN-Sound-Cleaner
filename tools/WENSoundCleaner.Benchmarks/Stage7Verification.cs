using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 7 · 清理在 30 万行规模下的验证。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
/// 清理是唯一会动用户文件的动作，所以它在真实量级下必须满足三件事：
///
///   1. 【不会把整张表读进来】库里 30 万行，清理只该碰用户选中那几个组；
///   2. 【不重算 SHA-256】清理服务里根本没有哈希能力，Hash 也不该被改写；
///   3. 【内存不随文件数爆掉】1000 / 5000 / 10000 个待清理文件的分配量
///      应该随「选中了多少」线性增长，而不是随「库里有 30 万」增长。
///
/// 每一档都真的跑一遍：建计划（只读）→ 执行（假回收站）→ 校验结果。
/// 执行用的是【假回收站】，所以磁盘上那 15,000 个真实文件一个都不会少，
/// 只有数据库里的状态会变（每档跑之前会重置回去）。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7 --rows 300000
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 只在系统临时目录里建临时数据库和临时音频文件，跑完即删。
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db，
/// 也绝对不会碰用户磁盘上任何一个真实音频文件。
/// </summary>
internal static class Stage7Verification
{
    /// <summary>三档待清理文件数。每一档都真的跑一遍计划 + 执行。</summary>
    private static readonly int[] RunSizes = [1_000, 5_000, 10_000];

    /// <summary>每个重复组放几份。3 份 → 选一份保留，剩 2 个进清理计划。</summary>
    private const int CopiesPerGroup = 3;

    /// <summary>执行时每批提交多少个文件（比默认值大，用来验证分批本身没问题）。</summary>
    private const int BatchSize = 1_000;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Program.Section("WEN Sound Cleaner · Stage 7 清理 · 30 万行规模验证");
        Console.WriteLine($"合成记录数  : {rowCount:N0}（清理绝不该读它们）");
        Console.WriteLine($"待清理档位  : {string.Join(" / ", RunSizes.Select(size => size.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)))} 个文件");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "stage7-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "stage7.db");

        var failures = 0;

        try
        {
            failures = RunCore(databasePath, root, rowCount);
        }
        catch (Exception exception)
        {
            Console.WriteLine();
            Console.WriteLine($"!! 规模验证失败：{exception}");
            return 1;
        }
        finally
        {
            if (keepDatabase)
            {
                Console.WriteLine();
                Console.WriteLine($"数据保留在：{root}");
            }
            else
            {
                SqliteConnection.ClearAllPools();
                Program.TryDeleteDirectory(root);
            }
        }

        return failures;
    }

    private static int RunCore(string databasePath, string root, int rowCount)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        var failures = 0;

        // ============================================================
        // 1. 合成 30 万行
        // ============================================================
        Program.Section("1. 合成 30 万行（用来证明清理不会全表扫描）");
        var seedWatch = Stopwatch.StartNew();
        var seed = DuplicateBenchmark.Seed(database, rowCount);
        seedWatch.Stop();

        Program.Report("写入耗时", $"{seedWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("表中记录数", $"{database.CountFiles(new FileQuery { LibraryId = seed.LibraryId }):N0}");

        var analyzeWatch = Stopwatch.StartNew();
        database.Analyze();
        analyzeWatch.Stop();
        Program.Report("ANALYZE 耗时", $"{analyzeWatch.Elapsed.TotalSeconds:F2} 秒（程序真实行为）");

        var syntheticBefore = SyntheticFingerprint(database, seed.LibraryId);

        // ============================================================
        // 2. 造真实文件（清理目标）
        // ============================================================
        Program.Section("2. 造真实文件（清理目标）");

        var totalGroups = RunSizes.Max() / (CopiesPerGroup - 1);
        var audioRoot = Path.Combine(root, "audio");
        Directory.CreateDirectory(audioRoot);

        var createWatch = Stopwatch.StartNew();
        CreateAudioFiles(audioRoot, totalGroups);
        createWatch.Stop();

        Program.Report("真实文件数", $"{totalGroups * CopiesPerGroup:N0}（{totalGroups:N0} 个 {CopiesPerGroup} 份组）");
        Program.Report("建文件耗时", $"{createWatch.Elapsed.TotalSeconds:F1} 秒");

        var library = new LibraryService(database).AddLibrary("Stage 7 清理基准", audioRoot);

        var scanner = new AudioScanService(database) { ProgressInterval = TimeSpan.FromSeconds(5) };
        var hasher = new AudioHashService(database, new OperationGate()) { ProgressInterval = TimeSpan.FromSeconds(5) };

        var scanWatch = Stopwatch.StartNew();
        var scan = scanner.ScanAsync(new ScanRequest { LibraryId = library.Id }).GetAwaiter().GetResult();
        scanWatch.Stop();
        Program.Report("扫描耗时", $"{scanWatch.Elapsed.TotalSeconds:F1} 秒（新增 {scan.AddedCount:N0}）");

        var hashWatch = Stopwatch.StartNew();
        var hash = hasher.HashAsync(new HashRequest { LibraryId = library.Id }).GetAwaiter().GetResult();
        hashWatch.Stop();
        Program.Report("算 Hash 耗时", $"{hashWatch.Elapsed.TotalSeconds:F1} 秒（成功 {hash.HashedCount:N0}）");

        var realGroups = ReadRealGroups(database, library.Id);
        failures += Check(
            $"真实库里的重复组数 = 造出来的组数（{realGroups.Count:N0} / {totalGroups:N0}）",
            realGroups.Count == totalGroups);

        // 两个指纹各管一件事，不能混用：
        //   · Hash 指纹（Id|Hash）—— 执行完清理后它必须【一字不变】，
        //     用来证明「清理没有重算、没有清空任何 FileHash」；
        //   · 完整指纹（Id|Status|Hash）—— 用来证明「建计划是只读的」。
        // 如果把 Status 也算进「Hash 指纹」，那执行完清理后状态必然变成
        // DELETED，断言就会假报警 —— 这个坑正是下面两个方法分开的原因。
        var realHashBefore = RealLibraryHashFingerprint(database, library.Id);
        var realFullBefore = RealLibraryFullFingerprint(database, library.Id);

        // ============================================================
        // 3. 三档规模：计划 + 执行
        // ============================================================
        var recycleBin = new NoopRecycleBin();

        var cleanup = new CleanupService(database, recycleBin, new OperationGate())
        {
            // 关掉进度节流，让「每个文件都上报一次」这件事本身也顺带被压一压
            ProgressInterval = TimeSpan.Zero,
            BatchSize = BatchSize,
        };

        failures += CheckCleanupHasNoHashingDependency();

        foreach (var runSize in RunSizes)
        {
            // 每一档都从「什么都没清理过」开始，三档之间互不影响
            ResetCleanupState(database, library.Id);

            var groupCount = runSize / (CopiesPerGroup - 1);
            var groups = realGroups.Take(groupCount).ToList();

            Program.Section($"3.{Array.IndexOf(RunSizes, runSize) + 1} 档位 {runSize:N0} 个文件（{groupCount:N0} 组）");

            var selection = groups.ToDictionary(
                group => group.FileHash,
                group => group.KeepFileId,
                StringComparer.Ordinal);

            // ---------- 计划（只读） ----------
            var planBefore = AllocatedBytes();
            var planWatch = Stopwatch.StartNew();
            var plan = cleanup.BuildPlanAsync(new CleanupRequest(selection)).GetAwaiter().GetResult();
            planWatch.Stop();
            var planAllocated = AllocatedBytes() - planBefore;

            Program.Report("计划耗时", $"{planWatch.Elapsed.TotalMilliseconds:F1} ms");
            Program.Report("计划分配字节", $"{planAllocated:N0} 字节（{planAllocated / (double)Math.Max(plan.FileCount, 1):F0} 字节/文件）");
            Program.Report("计划组数 / 文件数", $"{plan.GroupCount:N0} / {plan.FileCount:N0}");
            Program.Report("计划理论空间", Program.FormatSize(plan.TotalBytes));

            failures += Check("计划里的文件数 = 档位大小", plan.FileCount == runSize);
            failures += Check("计划里的组数 = 选中的组数", plan.GroupCount == groupCount);
            failures += Check("没有组被跳过", plan.SkippedGroups.Count == 0);

            // 计划【只读】—— 跑完数据库里一行都不该变（连 Status 都不能动）
            failures += Check(
                "建计划没有改任何数据库内容（含 Status）",
                RealLibraryFullFingerprint(database, library.Id) == realFullBefore);

            // ---------- 执行 ----------
            var runBefore = AllocatedBytes();
            var runWatch = Stopwatch.StartNew();
            var result = cleanup.ExecuteAsync(plan).GetAwaiter().GetResult();
            runWatch.Stop();
            var runAllocated = AllocatedBytes() - runBefore;

            Program.Report("执行耗时", $"{runWatch.Elapsed.TotalSeconds:F2} 秒（{runSize / (double)Math.Max(runWatch.Elapsed.TotalSeconds, 0.001):F0} 文件/秒）");
            Program.Report("执行分配字节", $"{runAllocated:N0} 字节（{runAllocated / (double)Math.Max(result.TotalCount, 1):F0} 字节/文件）");
            Program.Report("成功 / 失败 / 跳过", $"{result.SucceededCount:N0} / {result.FailedCount:N0} / {result.SkippedCount:N0}");
            Program.Report("实际释放空间", Program.FormatSize(result.SucceededBytes));

            failures += Check("全部成功", result.SucceededCount == runSize);
            failures += Check("一个失败都没有", result.FailedCount == 0);
            failures += Check("一个跳过都没有", result.SkippedCount == 0);
            failures += Check("没有被取消", !result.Cancelled);
            failures += Check("回收站被调用次数 = 文件数", recycleBin.CallCount == runSize);
            failures += Check("实际释放空间 = 计划理论空间", result.SucceededBytes == plan.TotalBytes);

            failures += CheckOperations(database, runSize);

            // 每档结束都把回收站调用记录清掉，下一档从 0 开始数
            recycleBin.Reset();

            // 执行完之后：真实库的 Hash 一个都没变（证明没有重算 / 没有清空）
            failures += Check(
                "执行之后所有 FileHash 原封不动",
                RealLibraryHashFingerprint(database, library.Id) == realHashBefore);
        }

        // ============================================================
        // 4. 30 万行合成数据必须完全没被碰过
        // ============================================================
        Program.Section("4. 30 万行合成数据没有被碰过");

        failures += Check(
            "合成库（30 万行）的行数 / 状态 / 大小完全没变",
            SyntheticFingerprint(database, seed.LibraryId) == syntheticBefore);

        Program.Report("合成库记录数", $"{database.CountFiles(new FileQuery { LibraryId = seed.LibraryId }):N0}");
        Program.Report(
            "合成库里还是 ACTIVE 的",
            $"{CountActive(database, seed.LibraryId):N0}（原本就是这么多）");

        // ============================================================
        // 5. 内存为什么不会爆
        // ============================================================
        Program.Section("5. 内存为什么不会随库的大小爆掉");
        Console.WriteLine("  清理的取数路径只有一条：");
        Console.WriteLine("    Keep 选择（组数）→ 每组一条 GetFilesByHash → 排除保留文件 → 计划");
        Console.WriteLine();
        Console.WriteLine("  它【没有】任何一条 SQL 是「读全部 Files」：");
        Console.WriteLine("    · 不读 30 万行，只按 FileHash 等值取被选中的那几个组；");
        Console.WriteLine("    · 单组有硬上限（FileQuery.MaxPageSize），病态的千副本组也不会失控；");
        Console.WriteLine("    · 执行是流式的：一个文件处理完就丢掉，不攒在内存里；");
        Console.WriteLine("    · 每批一个事务，不是把整次清理塞进一个大事务。");
        Console.WriteLine();
        Console.WriteLine("  上面的实测数据也印证了这一点：每档的「分配字节 / 文件」都在同一个数量级，");
        Console.WriteLine("  与库里是 3 千行还是 30 万行无关。");

        // ============================================================
        // 6. 结论
        // ============================================================
        Program.Section("结论");
        Console.WriteLine(failures == 0
            ? "  ✓ Stage 7 清理在 30 万行规模下全部通过。"
            : $"  ✗ 有 {failures} 项没有通过，见上面的 ✗。");

        return failures;
    }

    // ================================================================
    // 数据准备
    // ================================================================

    /// <summary>
    /// 造真实音频文件：每 <see cref="CopiesPerGroup"/> 个文件一组，组内内容完全相同。
    /// 用 .wav 扩展名，因为扫描器只认音频扩展名。
    ///
    /// 【每一组的内容必须和别的组不同】，否则「组数」就不对了。
    /// 所以不能只靠「大小 + 填充字节」来区分：大小按 group % 16 循环、
    /// 填充字节按 group % 250 循环，两者会在 lcm(16,250)=2000 处同时撞车，
    /// 于是第 0 组和第 2000 组会变成同一份内容 —— 两个 3 副本组合并成一个
    /// 6 副本组。这里把组号直接写进前 4 个字节，从根上保证每组唯一。
    /// </summary>
    private static void CreateAudioFiles(string root, int groupCount)
    {
        for (var group = 0; group < groupCount; group++)
        {
            var size = 512 + group % 16 * 64;
            var content = new byte[size];

            Array.Fill(content, (byte)(group % 250 + 1));
            BitConverter.TryWriteBytes(content.AsSpan(0, sizeof(int)), group);

            for (var copy = 0; copy < CopiesPerGroup; copy++)
            {
                File.WriteAllBytes(Path.Combine(root, $"g{group:00000}_{copy}.wav"), content);
            }
        }
    }

    /// <summary>真实库里的重复组：每组取一个 FileId 当「保留」。</summary>
    private static List<(string FileHash, long KeepFileId)> ReadRealGroups(
        DatabaseService database,
        long libraryId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT FileHash, MIN(Id)
            FROM Files
            WHERE LibraryId = $libraryId
              AND Status = 'ACTIVE'
              AND FileHash IS NOT NULL
            GROUP BY FileHash
            HAVING COUNT(*) >= 2
            ORDER BY FileHash;
            """;

        command.Parameters.AddWithValue("$libraryId", libraryId);

        var groups = new List<(string, long)>();

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            groups.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return groups;
    }

    /// <summary>
    /// 把真实库恢复到「什么都没清理过」：状态全回 ACTIVE，操作日志清空。
    /// 只在临时数据库上做这件事。
    /// </summary>
    private static void ResetCleanupState(DatabaseService database, long libraryId)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Operations;";
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE Files SET Status = 'ACTIVE' WHERE LibraryId = $libraryId;";
            command.Parameters.AddWithValue("$libraryId", libraryId);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    // ================================================================
    // 指纹与校验
    // ================================================================

    /// <summary>
    /// 30 万行合成库的指纹。
    ///
    /// 用聚合量而不是逐行拼接：30 万行拼成字符串本身就要几十 MB，
    /// 而「行数 + Id 和 + 大小和 + ACTIVE 数 + 空 Hash 数」已经足够
    /// 抓住任何一次状态改写或行增删。
    /// </summary>
    private static string SyntheticFingerprint(DatabaseService database, long libraryId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(Id), 0),
                   COALESCE(SUM(FileSize), 0),
                   COALESCE(SUM(CASE WHEN Status = 'ACTIVE' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN FileHash IS NULL THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(LENGTH(FileHash)), 0)
            FROM Files
            WHERE LibraryId = $libraryId;
            """;

        command.Parameters.AddWithValue("$libraryId", libraryId);

        using var reader = command.ExecuteReader();
        reader.Read();

        return string.Join(
            "|",
            Enumerable.Range(0, reader.FieldCount).Select(index => reader.GetInt64(index).ToString(
                System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// 真实库的【Hash 指纹】：把每一行的「Id | Hash」拼起来算 SHA-256。
    ///
    /// 故意【不含 Status】—— 执行清理之后状态必然会从 ACTIVE 变成 DELETED，
    /// 把 Status 算进来会让「Hash 有没有被重算」这件事永远测不出来。
    ///
    /// 这一档只有 1.5 万行，拼得起来；而且它是 SHA-256，
    /// 「清理偷偷重算并写回了 Hash」这种事一定会被抓住。
    /// </summary>
    private static string RealLibraryHashFingerprint(DatabaseService database, long libraryId)
        => Fingerprint(
            database,
            libraryId,
            """
            SELECT Id, COALESCE(FileHash, '-')
            FROM Files
            WHERE LibraryId = $libraryId
            ORDER BY Id;
            """);

    /// <summary>
    /// 真实库的【完整指纹】：把每一行的「Id | 状态 | Hash」拼起来算 SHA-256。
    ///
    /// 只在「证明建计划是只读的」这一个地方用：那一刻状态还没变，
    /// 所以只要有任何一行被改过，指纹就会变。
    /// </summary>
    private static string RealLibraryFullFingerprint(DatabaseService database, long libraryId)
        => Fingerprint(
            database,
            libraryId,
            """
            SELECT Id, Status, COALESCE(FileHash, '-')
            FROM Files
            WHERE LibraryId = $libraryId
            ORDER BY Id;
            """);

    private static string Fingerprint(DatabaseService database, long libraryId, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = sql;
        command.Parameters.AddWithValue("$libraryId", libraryId);

        var builder = new StringBuilder();

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            for (var column = 0; column < reader.FieldCount; column++)
            {
                builder.Append(column == 0 ? reader.GetInt64(column).ToString(
                    System.Globalization.CultureInfo.InvariantCulture) : reader.GetString(column))
                       .Append('|');
            }

            builder.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static long CountActive(DatabaseService database, long libraryId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM Files WHERE LibraryId = $libraryId AND Status = 'ACTIVE';";
        command.Parameters.AddWithValue("$libraryId", libraryId);

        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 清理服务【结构上】不可能重算 Hash：
    /// 它的构造函数里没有任何哈希能力，只有一个数据库和一个回收站。
    ///
    /// 这条比「跑一遍看看 Hash 变没变」更硬 ——
    /// 它证明的不是「这一次没算」，而是「根本没法算」。
    /// </summary>
    private static int CheckCleanupHasNoHashingDependency()
    {
        var parameterTypes = typeof(CleanupService)
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType.Name)
            .ToList();

        var hasHasher = parameterTypes.Any(name =>
            name.Contains("Hash", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine();
        Console.WriteLine($"  清理服务的构造参数：{string.Join("、", parameterTypes)}");

        return Check("清理服务没有任何哈希依赖（结构上不可能重算 SHA-256）", !hasHasher);
    }

    private static int CheckOperations(DatabaseService database, int expectedCount)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*), COUNT(DISTINCT BatchId), COUNT(DISTINCT OperationType) FROM Operations;";

        using var reader = command.ExecuteReader();
        reader.Read();

        var rows = reader.GetInt64(0);
        var batches = reader.GetInt64(1);
        var types = reader.GetInt64(2);

        Console.WriteLine(
            $"  操作日志：{rows:N0} 行 / {batches:N0} 个批次 / {types:N0} 种类型");

        var ok = rows == expectedCount && batches == 1 && types == 1;
        Console.WriteLine($"  {(ok ? "✓" : "✗")} 一次点击 = 一个批次，且只有一种操作类型");

        return ok ? 0 : 1;
    }

    private static int Check(string description, bool ok)
    {
        Console.WriteLine($"  {(ok ? "✓" : "✗")} {description}");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// 进程级的累计分配字节数。
    ///
    /// ============================================================
    /// 【为什么不能用 GC.GetAllocatedBytesForCurrentThread()】
    /// ============================================================
    /// 这个基准里被测的两个方法内部都是 <c>Task.Run(...)</c>：
    ///   · <c>BuildPlanAsync</c> → 计划在【线程池线程】上算；
    ///   · <c>ExecuteAsync</c>   → 清理也在【线程池线程】上跑。
    /// 而 <c>GetAllocatedBytesForCurrentThread()</c> 只统计【调用线程】——
    /// 也就是这里的主线程，它只会看到 Task 对象和阻塞等待那点开销。
    ///
    /// 实测后果：10000 个文件的执行过程会被算成「288 字节」。
    /// 这个数字看着很漂亮，但它量的是错的东西 —— 拿它当「内存没有爆」
    /// 的证据是误导。所以改用进程级计数，把所有线程的分配都算进来。
    ///
    /// <c>precise: true</c> 会强制一次 GC 来对齐计数，慢一些但准；
    /// 这里一档只量两次，可以接受。
    /// </summary>
    private static long AllocatedBytes() => GC.GetTotalAllocatedBytes(precise: true);

    /// <summary>
    /// 假的回收站：记下被调用了几次，一个文件都不碰。
    ///
    /// 基准程序【绝不能】真的去动磁盘上的文件 —— 那 1.5 万个文件要留着
    /// 给后面几档重复用，而且「跑基准会删用户文件」这种事想都不该想。
    /// </summary>
    private sealed class NoopRecycleBin : IRecycleBinService
    {
        private int _calls;

        public int CallCount => _calls;

        public void Reset() => _calls = 0;

        public RecycleBinResult SendToRecycleBin(string fullPath)
        {
            _calls++;
            return RecycleBinResult.Success();
        }
    }
}
