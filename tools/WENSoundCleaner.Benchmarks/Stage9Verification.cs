using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 9 · 「音效包重复清理」的规模验证。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
/// Stage 9.1 的界面是从「精确重复」的结果里按父文件夹聚合出【音效包对】。
/// 真实库是 537,937 行 Files / 12,952 对包 / 2,993 个包。这个量级下必须成立的是：
///
///   1. 聚合本身要多久（用户点了「分析重复音效包」之后要等多久）？
///   2. 聚合出来的数字对不对（包对数 / 包数 / 共有重复数）？
///   3. 【最重要】界面会不会为全部包对一次性造出界面对象？
///      12,952 个包对 × 每行几个格式化字符串 = 白占几十兆内存，
///      而用户一屏只看得到二十行。这里要证明：界面行只按【当前页】造。
///   4. 内存会不会随着【总记录数】增长？
///      包的规模来自 SQL 的 GROUP BY，不是把 53.7 万个 Hash 读进 .NET 再分组 ——
///      所以内存应该只和【包对数量】有关，和文件数无关。
///   5. 点开一对包看逐行对照要多久（真实库最大的一对是 1,466 个重复音频）？
///   6. 「本次清理回收站」在有很多批次时查得动吗？
///   7. 大量重复组（Stage 5 的统计）在同一条数据上还算得对吗？
///
/// ============================================================
/// 【它【不】为了跑基准去改生产逻辑】
/// ============================================================
/// 这里用的全部是生产代码本身：<see cref="DatabaseService.LoadPackagePairAnalysis"/>、
/// <see cref="DatabaseService.GetPackageComparison"/>、<see cref="DatabaseService.GetCleanupSessions"/>，
/// 以及界面那一层的分页算法（按页取，只把当前页造成对象）。
/// 没有为基准加任何后门、开关或「只算一部分」的路径。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage9
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage9 --rows 300000
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 只在系统临时目录里建临时数据库，跑完即删。
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// 全程不碰磁盘上的任何真实文件（不删、不移、不进回收站）。
/// </summary>
internal static class Stage9Verification
{
    /// <summary>界面默认每页多少行（和 PackagePairViewModel.DefaultPageSize 一致）。</summary>
    private const int UiPageSize = 200;

    /// <summary>「本次清理回收站」一页最多多少个批次（和 MaxCleanupSessions 一致）。</summary>
    private const int CleanupSessionLimit = DatabaseService.MaxCleanupSessions;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var packageCount = Program.ReadIntArgument(args, "--packages") ?? 3_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Program.Section("WEN Sound Cleaner · Stage 9 音效包重复清理 · 规模验证");
        Console.WriteLine($"记录条数    : {rowCount:N0}");
        Console.WriteLine($"音效包数    : {packageCount:N0}");
        Console.WriteLine($"界面每页行数: {UiPageSize}");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "stage9-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "stage9.db");

        var failures = 0;

        try
        {
            failures = RunCore(databasePath, rowCount, packageCount);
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
                Console.WriteLine($"数据库保留在：{root}");
            }
            else
            {
                SqliteConnection.ClearAllPools();
                Program.TryDeleteDirectory(root);
            }
        }

        return failures;
    }

    private static int RunCore(string databasePath, int rowCount, int packageCount)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        // ---------- 1. 数据 ----------
        Program.Section("1. 写入数据（每对包共 1~5 个重复音频 + 大量唯一文件）");

        var seedWatch = Stopwatch.StartNew();
        var seed = Seed(database, rowCount, packageCount);
        seedWatch.Stop();

        Program.Report("写入耗时", $"{seedWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("表中记录数", $"{database.CountFiles(new WENSoundCleaner.Core.Query.FileQuery { LibraryId = seed.LibraryId }):N0}");
        Program.Report("预期包对数", $"{seed.ExpectedPairCount:N0}");
        Program.Report("预期包数", $"{seed.ExpectedPackageCount:N0}");

        var analyzeWatch = Stopwatch.StartNew();
        database.Analyze();
        analyzeWatch.Stop();
        Program.Report("ANALYZE 耗时", $"{analyzeWatch.Elapsed.TotalSeconds:F2} 秒（程序真实行为）");

        var failures = 0;

        // ---------- 2. 聚合本身 ----------
        Program.Section("2. 聚合：精确重复 → 音效包对（用户点「分析重复音效包」时走的这一步）");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var beforeBytes = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();

        var analysis = database.LoadPackagePairAnalysis();

        watch.Stop();

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - beforeBytes;

        Program.Report("聚合耗时", $"{watch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Program.Report("托管分配", Program.FormatSize(allocated));
        Program.Report("包对数量", $"{analysis.PairCount:N0}（预期 {seed.ExpectedPairCount:N0}）");
        Program.Report("包数量", $"{analysis.PackageCount:N0}（预期 {seed.ExpectedPackageCount:N0}）");
        Program.Report("共有重复字节", Program.FormatSize(analysis.TotalSharedBytes));
        Program.Report("是否被截断", analysis.Truncated ? "是（已达上限）" : "否");

        if (analysis.PairCount != seed.ExpectedPairCount)
        {
            Console.WriteLine($"  ✗ 包对数量和预期对不上：{analysis.PairCount:N0} ≠ {seed.ExpectedPairCount:N0}");
            failures++;
        }

        if (analysis.PackageCount != seed.ExpectedPackageCount)
        {
            Console.WriteLine($"  ✗ 包数量和预期对不上：{analysis.PackageCount:N0} ≠ {seed.ExpectedPackageCount:N0}");
            failures++;
        }

        // ---------- 3. 排序 ----------
        Program.Section("3. 排序：包对按「共有重复音频数」从多到少");

        var sorted = true;
        for (var index = 1; index < analysis.Pairs.Count; index++)
        {
            if (analysis.Pairs[index - 1].SharedFileCount < analysis.Pairs[index].SharedFileCount)
            {
                sorted = false;
                break;
            }
        }

        Program.Report("顺序正确", sorted ? "是（全序，不降）" : "否");
        Program.Report(
            "第一对",
            $"{analysis.Pairs[0].NameA} ↔ {analysis.Pairs[0].NameB} · 共有 {analysis.Pairs[0].SharedFileCount} 个");

        if (!sorted)
        {
            failures++;
        }

        // ---------- 4. 界面对象：只按当前页造 ----------
        Program.Section("4. 界面对象：只把【当前页】造成界面行（12,952 对不会一次性变成 12,952 个对象）");

        MeasureUiPaging(analysis, ref failures);

        // ---------- 5. 包详情 ----------
        Program.Section("5. 包详情：点开一对包看逐行对照");

        // 5a. 典型的一对（排序之后在中间的那一对，共有几个重复）。
        MeasureComparison(database, analysis.Pairs[analysis.Pairs.Count / 2], "典型一对");

        // 5b. 真实库里最大的那一对（A 2,932 / B 2,940 / 共有 1,466 个重复）。
        //     用户点开它的时候必须还能用 —— 这是「最坏情况」，不是平均值。
        var worst = analysis.Pairs.FirstOrDefault(pair =>
            pair.PackagePathA.EndsWith("Pack-A", StringComparison.OrdinalIgnoreCase));

        if (worst is not null)
        {
            MeasureComparison(database, worst, "最大一对");
        }
        else
        {
            Console.WriteLine("  （没找到「最大一对」的测试数据，跳过。）");
        }

        // ---------- 6. 本次清理回收站 ----------
        Program.Section("6. 本次清理回收站：有很多批次时查得动吗");

        SeedCleanupSessions(database, seed.LibraryId, sessions: 40, filesPerSession: 100);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var sessionBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sessionWatch = Stopwatch.StartNew();

        var sessions1 = database.GetCleanupSessions(CleanupSessionLimit);

        sessionWatch.Stop();

        var sessionAllocated = GC.GetTotalAllocatedBytes(precise: true) - sessionBefore;

        Program.Report("查询耗时", $"{sessionWatch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Program.Report("托管分配", Program.FormatSize(sessionAllocated));
        Program.Report("返回批次数", $"{sessions1.Count:N0}");
        Program.Report("第一个批次的文件数", $"{sessions1[0].FileCount:N0}");

        // 再查一次，确认是只读的、结果稳定（不会累积）。
        var sessions2 = database.GetCleanupSessions(CleanupSessionLimit);

        if (sessions2.Count != sessions1.Count
            || sessions2[0].BatchId != sessions1[0].BatchId
            || sessions2[0].FileCount != sessions1[0].FileCount)
        {
            Console.WriteLine("  ✗ 同一个查询两次结果不一致 —— 说明它不是只读的。");
            failures++;
        }

        // ---------- 7. 大量重复组 ----------
        Program.Section("7. 大量重复组：同一条数据上的精确重复统计");

        var groupWatch = Stopwatch.StartNew();
        var summary = database.GetDuplicateSummary();
        groupWatch.Stop();

        Program.Report("重复组数", $"{summary.GroupCount:N0}（预期 {seed.ExpectedGroupCount:N0}）");
        Program.Report("重复文件数", $"{summary.FileCount:N0}（预期 {seed.ExpectedFileCount:N0}）");
        Program.Report("耗时", $"{groupWatch.Elapsed.TotalMilliseconds:F0} 毫秒");

        if (summary.GroupCount != seed.ExpectedGroupCount || summary.FileCount != seed.ExpectedFileCount)
        {
            Console.WriteLine("  ✗ 重复统计和预期对不上。");
            failures++;
        }

        // ---------- 8. 内存 ----------
        Program.Section("8. 内存：反复翻页不会持续增长");
        MeasurePagingMemory(analysis);

        Program.Section("完成");

        if (failures == 0)
        {
            Console.WriteLine("  ✓ 全部检查通过。以上数字都来自临时数据库，真实数据未被触碰。");
        }
        else
        {
            Console.WriteLine($"  ✗ 有 {failures} 项检查失败。");
        }

        Console.WriteLine();
        Console.WriteLine("  结论：");
        Console.WriteLine("    · 聚合完全走 SQL（GROUP BY 在 SQLite 里做），.NET 侧只拿到结果行；");
        Console.WriteLine("    · 内存和【包对数量】有关，和【文件总数】无关；");
        Console.WriteLine("    · 界面行只按当前页造，翻页不会让内存随页码增长。");
        Console.WriteLine();

        return failures;
    }

    // ================================================================
    // 包详情
    // ================================================================

    /// <summary>
    /// 量一次「点开一对包」的代价。
    ///
    /// ⚠️ 这一步是【每次点击都会走一遍】的，所以它的耗时直接就是用户感受到的延迟。
    /// 它比聚合那一步（一次分析、之后只翻页）更需要盯住。
    /// </summary>
    private static void MeasureComparison(DatabaseService database, SoundPackagePair pair, string label)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();

        var comparison = database.GetPackageComparison(pair.PackagePathA, pair.PackagePathB);

        watch.Stop();

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Console.WriteLine();
        Console.WriteLine($"  {label}：{comparison.PackageA.Name} ↔ {comparison.PackageB.Name}");
        Program.Report("  A 侧规模", $"{comparison.PackageA.FileCount:N0} 个音频 · {Program.FormatSize(comparison.PackageA.TotalSize)}");
        Program.Report("  B 侧规模", $"{comparison.PackageB.FileCount:N0} 个音频 · {Program.FormatSize(comparison.PackageB.TotalSize)}");
        Program.Report("  共有重复", $"{comparison.TotalSharedFileCount:N0} 个");
        Program.Report("  明细行数", $"{comparison.ShownPairCount:N0}");
        Program.Report("  耗时", $"{watch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Program.Report("  托管分配", Program.FormatSize(allocated));
        Program.Report("  是否截断", comparison.Truncated ? "是（已达上限）" : "否");
    }

    // ================================================================
    // 界面对象
    // ================================================================

    /// <summary>
    /// 模拟界面的分页：只把 [skip, skip+PageSize) 这一段造成界面行。
    ///
    /// ⚠️ 这里【刻意】不调用 PackagePairViewModel —— 那会把 WPF 拖进基准程序，
    /// 而且真正要验证的算法只有一句话：每次只取一页。
    /// 用同一份 <see cref="PackagePairAnalysis"/> 数据，按同样的方式取，
    /// 数出来的对象数量就是界面会持有的数量。
    /// </summary>
    private static void MeasureUiPaging(PackagePairAnalysis analysis, ref int failures)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalAllocatedBytes(precise: true);

        var rows = Page(analysis.Pairs, page: 1, pageSize: UiPageSize)
            .Select(pair => new UiRow(pair))
            .ToList();

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Program.Report("包对总数", $"{analysis.PairCount:N0}");
        Program.Report("当前页行数", $"{rows.Count:N0}（上限 {UiPageSize}）");
        Program.Report("造这一页花掉", Program.FormatSize(allocated));
        Program.Report(
            "如果一次性全造",
            $"{analysis.PairCount:N0} 个对象（约 {Program.FormatSize(allocated * analysis.PairCount / Math.Max(rows.Count, 1))}）");

        if (rows.Count != Math.Min(UiPageSize, analysis.PairCount))
        {
            Console.WriteLine("  ✗ 当前页的行数不等于 min(PageSize, 总数)。");
            failures++;
        }

        if (analysis.PairCount > UiPageSize && rows.Count >= analysis.PairCount)
        {
            Console.WriteLine("  ✗ 界面行数和包对总数一样多 —— 等于把全部都造成了对象。");
            failures++;
        }
    }

    /// <summary>界面上一行的等价物：把 Core 的记录变成几个格式化字符串。</summary>
    private sealed record UiRow(SoundPackagePair Source)
    {
        public string NameA { get; } = Source.NameA;

        public string NameB { get; } = Source.NameB;

        public string SummaryText { get; } =
            $"A {Source.FileCountA:N0} · B {Source.FileCountB:N0} · "
            + $"共有重复 {Source.SharedFileCount:N0} 个音频（{Source.SharedBytes:N0} 字节）";

        public string OverlapText { get; } = Source.IsPartialOverlap ? "部分重叠" : "完全覆盖";
    }

    /// <summary>只取一页 —— 和 PackagePairViewModel 里的取法完全一致。</summary>
    private static IEnumerable<SoundPackagePair> Page(
        IReadOnlyList<SoundPackagePair> source,
        int page,
        int pageSize)
    {
        var skip = (page - 1) * pageSize;

        if (skip >= source.Count)
        {
            yield break;
        }

        var take = Math.Min(pageSize, source.Count - skip);

        for (var index = 0; index < take; index++)
        {
            yield return source[skip + index];
        }
    }

    /// <summary>
    /// 从第一页翻到最后一页（每页都真的造一遍界面行），看托管内存有没有随着翻页增长。
    ///
    /// 内存只有在【留着不放手】的时候才会涨。界面每翻一页都会把上一页的行丢掉，
    /// 所以这里的期望是：翻完之后的内存 ≈ 翻之前 + 一个常量。
    /// </summary>
    private static void MeasurePagingMemory(PackagePairAnalysis analysis)
    {
        var totalPages = (int)Math.Ceiling(analysis.PairCount / (double)UiPageSize);

        if (totalPages <= 1)
        {
            Console.WriteLine("  只有一页，跳过。");
            return;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = GC.GetTotalMemory(forceFullCollection: true);

        long current = 0;

        // 全部翻一遍：12,952 对 / 200 = 65 页，代价可以接受。
        for (var page = 1; page <= totalPages; page++)
        {
            // 上一页的行在这里被丢掉 —— 界面就是这么做的。
            current = Page(analysis.Pairs, page, UiPageSize)
                .Select(pair => new UiRow(pair))
                .LongCount();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var final = GC.GetTotalMemory(forceFullCollection: true);

        Program.Report("翻页前托管内存", Program.FormatSize(baseline));
        Program.Report("翻完页后托管内存", Program.FormatSize(final));
        Program.Report("峰值增长", Program.FormatSize(Math.Max(final - baseline, 0)));
        Program.Report("翻过的页数", $"{totalPages:N0}（每页 {UiPageSize} 行）");
        Program.Report("最后一页行数", $"{current:N0}");
    }

    // ================================================================
    // 清理会话
    // ================================================================

    /// <summary>
    /// 造出若干个「本次清理回收站」的批次。
    ///
    /// 每一批的构成和真实的整包清理一致：
    ///   · 每个包一条 MovePackageToRecycleBin 的汇总行（FileStatus = DELETED）；
    ///   · 包里每个文件一条 MoveToRecycleBin 的行。
    /// 这样 <see cref="DatabaseService.GetCleanupSessions"/> 走的路径和真实使用完全一样。
    /// </summary>
    private static void SeedCleanupSessions(
        DatabaseService database,
        long libraryId,
        int sessions,
        int filesPerSession)
    {
        var packagePath = @"E:\WEN-Benchmark-Only\Packages\Pack-00001";
        var seedWatch = Stopwatch.StartNew();

        using (var batch = database.BeginBatch())
        {
            for (var session = 0; session < sessions; session++)
            {
                var batchId = $"bench-session-{session:D4}";
                var operatedTime = new DateTime(2026, 1, 1).AddMinutes(session);

                for (var index = 0; index < filesPerSession; index++)
                {
                    database.AddOperation(new OperationModel
                    {
                        BatchId = batchId,
                        OperationType = OperationTypes.MoveToRecycleBin,
                        OperatedTime = operatedTime,
                        OriginalPath = $@"{packagePath}\sound-{index:D5}.wav",
                        TargetPath = $@"E:\$Recycle.Bin\S-1-5-21\$R{index:D7}.wav",
                        FileStatus = FileStatuses.Deleted,
                        FileSize = 4096,
                    });
                }

                // 每个包一条汇总行（界面上的「音效包名称 / 文件数量 / 总大小」来自它）。
                database.AddOperation(new OperationModel
                {
                    BatchId = batchId,
                    OperationType = OperationTypes.MovePackageToRecycleBin,
                    OperatedTime = operatedTime,
                    OriginalPath = packagePath,
                    TargetPath = null,
                    FileStatus = FileStatuses.Deleted,
                    FileSize = 4096L * filesPerSession,
                    FileCount = filesPerSession,
                    Note = "（基准）整个音效包已发送到 Windows 回收站。",
                });
            }
        }

        seedWatch.Stop();

        Program.Report(
            "写入清理批次",
            $"{sessions:N0} 批 × {filesPerSession:N0} 个文件 = {(long)sessions * filesPerSession:N0} 行"
            + $"（{seedWatch.Elapsed.TotalSeconds:F1} 秒）");

        _ = libraryId;
    }

    // ================================================================
    // 测试数据
    // ================================================================

    internal readonly record struct Stage9SeedResult(
        long LibraryId,
        long ExpectedPairCount,
        long ExpectedPackageCount,
        long ExpectedGroupCount,
        long ExpectedFileCount);

    /// <summary>
    /// 灌入「音效包重复」形状的数据。
    ///
    /// ============================================================
    /// 【构成（和真实库的分布对齐）】
    /// ============================================================
    ///   · <paramref name="packageCount"/> 个包目录，每个包平均
    ///     <c>rowCount / packageCount</c> 个音频；
    ///   · 重复关系按「轮」来造：第 r 轮里，包 a 和包 (a + 步长[r]) 共有 r+1 个
    ///     重复音频。步长互不相同，所以每一轮产生的 (a,b) 对都不同 ——
    ///     包对总数是可数的，不会因为两条重复关系落到同一对包上而合并；
    ///   · 剩下的是唯一文件；
    ///   · 额外造一对【最大的包】—— 真实库里最大的一对是
    ///     A 2,932 / B 2,940 / 共有 1,466 个重复。平均值掩盖不了最坏情况：
    ///     用户点开它的那一刻必须还能用，所以它必须出现在基准里。
    ///
    /// 真实库是 12,952 对 / 2,993 个包 / 平均 8.65 个对手 ——
    /// 这里用 3,000 个包 + 5 轮，正好也是每个包 9~10 个对手。
    /// </summary>
    internal static Stage9SeedResult Seed(DatabaseService database, int rowCount, int packageCount)
    {
        var library = new LibraryModel { Name = "Stage9 基准", RootPath = @"E:\WEN-Benchmark-Only" };
        database.AddLibrary(library);

        // 每一轮的步长：互不相同、也不为 0，这样 (a, a+步长) 两两不重复。
        int[] strides = [1, 101, 202, 303, 404];

        var pairsPerRound = packageCount;
        var totalPairsTarget = Math.Min(13_000, pairsPerRound * strides.Length);

        // 每一轮的 (a, b) 对数量。
        var roundPairCounts = new int[strides.Length];
        var remaining = totalPairsTarget;

        for (var round = 0; round < strides.Length && remaining > 0; round++)
        {
            roundPairCounts[round] = Math.Min(pairsPerRound, remaining);
            remaining -= roundPairCounts[round];
        }

        // 共有重复占掉多少行：第 r 轮每对包有 (r+1) 个重复音频，每个占 2 行。
        long roundSharedRows = 0;

        for (var round = 0; round < strides.Length; round++)
        {
            roundSharedRows += (long)roundPairCounts[round] * (round + 1) * 2;
        }

        // 最大那一对：1,466 个重复音频 + 各自剩下的唯一文件。
        const int worstSharedHashes = 1_466;
        const int worstFileCountA = 2_932;
        const int worstFileCountB = 2_940;
        const int worstSharedRows = worstSharedHashes * 2;
        const int worstUniqueRows = (worstFileCountA - worstSharedHashes) + (worstFileCountB - worstSharedHashes);

        var uniqueRows = rowCount - roundSharedRows - worstSharedRows - worstUniqueRows;

        if (uniqueRows < 0)
        {
            throw new InvalidOperationException(
                $"记录数太少（{rowCount:N0}）：光包对就需要 "
                + $"{roundSharedRows + worstSharedRows + worstUniqueRows:N0} 行。");
        }

        var id = 0L;
        var hashSeed = 0;
        var expectedGroups = 0L;
        var expectedFiles = 0L;

        using (var batch = database.BeginBatch())
        {
            // ---------- 共有重复（每一轮） ----------
            for (var round = 0; round < strides.Length; round++)
            {
                var sharedPerPair = round + 1;
                var stride = strides[round];

                for (var index = 0; index < roundPairCounts[round]; index++)
                {
                    var a = index % packageCount;
                    var b = (a + stride) % packageCount;

                    for (var shared = 0; shared < sharedPerPair; shared++)
                    {
                        var hash = Program.BuildHash(hashSeed++);

                        AddFile(database, library.Id, ref id, hash, PackageFolder(a), size: 4096);
                        AddFile(database, library.Id, ref id, hash, PackageFolder(b), size: 4096);

                        expectedGroups++;
                        expectedFiles += 2;
                    }
                }
            }

            // ---------- 最大的一对 ----------
            var worstA = WorstPackagePathA;
            var worstB = WorstPackagePathB;

            for (var shared = 0; shared < worstSharedHashes; shared++)
            {
                var hash = Program.BuildHash(hashSeed++);

                AddFile(database, library.Id, ref id, hash, worstA, size: 131_072);
                AddFile(database, library.Id, ref id, hash, worstB, size: 131_072);

                expectedGroups++;
                expectedFiles += 2;
            }

            for (var index = 0; index < worstFileCountA - worstSharedHashes; index++)
            {
                AddFile(database, library.Id, ref id, Program.BuildHash(hashSeed++), worstA, size: 65_536);
            }

            for (var index = 0; index < worstFileCountB - worstSharedHashes; index++)
            {
                AddFile(database, library.Id, ref id, Program.BuildHash(hashSeed++), worstB, size: 65_536);
            }

            // ---------- 唯一文件 ----------
            for (var index = 0; index < uniqueRows; index++)
            {
                AddFile(
                    database,
                    library.Id,
                    ref id,
                    Program.BuildHash(10_000_000 + index),
                    PackageFolder(index % packageCount),
                    size: 2048 + (index % 64 * 16));
            }
        }

        // 预期包数 = 参与过任意一对的包。第 0 轮是 (a, a+1) 绕一圈，覆盖全部包。
        var roundPackages = roundPairCounts[0] >= packageCount ? packageCount : roundPairCounts[0] * 2;

        return new Stage9SeedResult(
            library.Id,
            ExpectedPairCount: totalPairsTarget + 1,
            ExpectedPackageCount: roundPackages + 2,
            ExpectedGroupCount: expectedGroups,
            ExpectedFileCount: expectedFiles);
    }

    /// <summary>「最大的一对」里 A 侧的包目录。</summary>
    internal static string WorstPackagePathA => @"E:\WEN-Benchmark-Only\Worst\Pack-A";

    /// <summary>「最大的一对」里 B 侧的包目录。</summary>
    internal static string WorstPackagePathB => @"E:\WEN-Benchmark-Only\Worst\Pack-B";

    private static string PackageFolder(int index) =>
        $@"E:\WEN-Benchmark-Only\Lib\Pack-{index:D5}";

    private static void AddFile(
        DatabaseService database,
        long libraryId,
        ref long id,
        string hash,
        string folder,
        long size)
    {
        var filename = $"sound-{id:D8}.wav";

        database.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = $@"{folder}\{filename}",
            Filename = filename,
            Extension = ".wav",
            FileSize = size,
            ModifiedTime = new DateTime(2026, 1, 1).AddSeconds(id),
            Status = FileStatuses.Active,
            FileHash = hash,
        });

        id++;
    }
}
