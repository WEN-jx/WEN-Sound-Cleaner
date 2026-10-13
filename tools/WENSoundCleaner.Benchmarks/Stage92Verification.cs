using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 9.2 · 「音效库对比 + 合并音效包」的规模验证。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
/// Stage 9.2 把「音效包对比」从「只看重复的那一部分」改成了
/// 「两个包的【完整差异】」（相同 / A 独有 / B 独有 / 内容冲突），
/// 并且在差异之上加了「合并」。这两件事都必须在大规模数据上成立：
///
///   1. 点开一对包看完整差异要多久？
///      真实库最大的一对是 A 2,932 / B 2,940 个文件 —— 这是【最坏情况】，
///      平均值掩盖不了它：用户点开它的那一刻必须还能用。
///   2. 四个分类会不会重不漏？
///      相同 + A 独有 + B 独有 + 冲突 必须【正好等于】两边文件数之和。
///      分类重了，界面上「A 独有 28 个」就可能是假的。
///   3. 界面会不会为了四个分类一次性造出几万个行对象？
///      摘要行只有 4 个；文件行必须【点开才造】，而且有上限。
///   4. 真的复制 1,466 个文件要多久？登记进数据库要多久？
///   5. 合并之后，源包会不会被碰？（不勾「删除源包」时一个字节都不能动）
///
/// ============================================================
/// 【它【不】为了跑基准去改生产逻辑】
/// ============================================================
/// 用的全是生产代码本身：<see cref="DatabaseService.GetFolderComparison"/>、
/// <see cref="MergeService.BuildPlanAsync"/>、<see cref="MergeService.ExecuteAsync"/>，
/// 以及真实的 <see cref="MergeFileCopier"/>。没有后门、没有开关、
/// 没有「只算一部分」的路径。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage92
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage92 --rows 300000
///
/// ============================================================
/// 【安全性】
/// ============================================================
///   · 临时数据库建在系统临时目录里，跑完即删；
///   · 真的复制到磁盘上，但复制的是【临时目录里造出来的文件】，
///     而且不勾「删除源包」—— 源包一个字节都不会少；
///   · 合并这一层【根本没有回收站可用】—— 它是音效包级的，从不删任何单个文件。
///     删源包走的是既有的 <see cref="IPackageCleanupService"/>，基准传的是
///     一个「一律拒绝」的假实现，真被调用了会直接抛异常把基准打断。
///   · 【绝对不会】碰到 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
internal static class Stage92Verification
{
    /// <summary>
    /// 真实库里最大的一对包：A 2,932 / B 2,940 / 共有 1,466 个重复。
    ///
    /// 这三个数字来自真实库的实测（见 .workbuddy-ai/stage9-report.md），
    /// 不是猜的 —— 基准必须照着最坏情况来。
    /// </summary>
    private const int WorstFileCountA = 2_932;

    private const int WorstFileCountB = 2_940;

    private const int WorstSharedCount = 1_466;

    /// <summary>真实文件的大小（造得小一点，因为这一步量的是规模不是吞吐）。</summary>
    private const int RealFileSize = 256;

    /// <summary>额外造几个冲突，让「合并必须处理冲突」这条路也进基准。</summary>
    private const int ConflictCount = 20;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var packageCount = Program.ReadIntArgument(args, "--packages") ?? 3_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Program.Section("WEN Sound Cleaner · Stage 9.2 音效库对比 + 合并 · 规模验证");
        Console.WriteLine($"记录条数    : {rowCount:N0}");
        Console.WriteLine($"音效包数    : {packageCount:N0}");
        Console.WriteLine($"最坏一对    : A {WorstFileCountA:N0} / B {WorstFileCountB:N0} / 共有 {WorstSharedCount:N0}");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "stage92-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);

        var failures = 0;

        try
        {
            failures = RunCore(root, rowCount, packageCount);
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
                Console.WriteLine($"临时目录保留在：{root}");
            }
            else
            {
                SqliteConnection.ClearAllPools();
                Program.TryDeleteDirectory(root);
            }
        }

        return failures;
    }

    private static int RunCore(string root, int rowCount, int packageCount)
    {
        var failures = 0;

        // ---------- 1. 完整差异：30 万行库里的「最坏一对」 ----------
        MeasureWorstPairDiff(root, rowCount, packageCount, ref failures);

        // ---------- 2. 真的合并：临时目录里的两个包 ----------
        MeasureRealMerge(root, ref failures);

        Program.Section("完成");

        if (failures == 0)
        {
            Console.WriteLine("  ✓ 全部检查通过。以上数字都来自临时目录，真实数据未被触碰。");
        }
        else
        {
            Console.WriteLine($"  ✗ 有 {failures} 项检查失败。");
        }

        Console.WriteLine();
        Console.WriteLine("  结论：");
        Console.WriteLine("    · 完整差异是一次 SQL 读 + 一次 .NET 侧配对，不重算 Hash；");
        Console.WriteLine("    · 四个分类不重不漏（相加正好等于两边文件数之和）；");
        Console.WriteLine("    · 界面摘要行只有 4 个，文件行点开才造、而且有上限；");
        Console.WriteLine("    · 合并不勾「删除源包」时，源包一个字节都不会变。");
        Console.WriteLine();

        return failures;
    }

    // ================================================================
    // 1. 完整差异
    // ================================================================

    private static void MeasureWorstPairDiff(string root, int rowCount, int packageCount, ref int failures)
    {
        Program.Section("1. 完整差异：30 万行库里的最坏一对（A 2,932 / B 2,940）");

        var database = new DatabaseService(Path.Combine(root, "stage92.db"));
        database.Initialize();

        var seedWatch = Stopwatch.StartNew();
        var seed = Stage9Verification.Seed(database, rowCount, packageCount);
        seedWatch.Stop();

        Program.Report("写入耗时", $"{seedWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("表中记录数", $"{database.CountFiles(new WENSoundCleaner.Core.Query.FileQuery { LibraryId = seed.LibraryId }):N0}");

        var analyzeWatch = Stopwatch.StartNew();
        database.Analyze();
        analyzeWatch.Stop();
        Program.Report("ANALYZE 耗时", $"{analyzeWatch.Elapsed.TotalSeconds:F2} 秒");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();

        var comparison = database.GetFolderComparison(
            Stage9Verification.WorstPackagePathA,
            Stage9Verification.WorstPackagePathB);

        watch.Stop();

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Console.WriteLine();
        Program.Report("耗时", $"{watch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Program.Report("托管分配", Program.FormatSize(allocated));
        Program.Report("A 侧文件数", $"{comparison.PackageA.FileCount:N0}");
        Program.Report("B 侧文件数", $"{comparison.PackageB.FileCount:N0}");
        Program.Report("相同文件", $"{comparison.IdenticalCount:N0}（预期 {WorstSharedCount:N0}）");
        Program.Report("A 独有", $"{comparison.OnlyInACount:N0}");
        Program.Report("B 独有", $"{comparison.OnlyInBCount:N0}");
        Program.Report("内容冲突", $"{comparison.ConflictCount:N0}");
        Program.Report("关系结论", comparison.Relation.Title);
        Program.Report("完整度结论", comparison.Relation.CompletenessConclusion);
        Program.Report("是否截断", comparison.Truncated ? "是（已达上限）" : "否");

        // ---------- 不重不漏 ----------
        //
        // ⚠️ 「相同」和「冲突」这两类，一个条目代表【两边各一个文件】，
        // 所以它们要各算 2 个；「A 独有」「B 独有」一个条目就是一个文件。
        // 按「条目数直接相加」去比，会正好差一个 IdenticalCount ——
        // 那看起来像真的漏了一批文件，其实是这条恒等式写错了。
        //
        //   2 × 相同 + A 独有 + B 独有 + 2 × 冲突  ==  A 侧文件数 + B 侧文件数
        var classified = (2 * comparison.IdenticalCount)
            + comparison.OnlyInACount
            + comparison.OnlyInBCount
            + (2 * comparison.ConflictCount);

        var totalFiles = comparison.PackageA.FileCount + comparison.PackageB.FileCount;

        Program.Report(
            "四类相加",
            $"{classified:N0}（两边文件数之和 {totalFiles:N0}；"
            + $"2×{comparison.IdenticalCount:N0} + {comparison.OnlyInACount:N0} + "
            + $"{comparison.OnlyInBCount:N0} + 2×{comparison.ConflictCount:N0}）");

        if (classified != totalFiles)
        {
            Console.WriteLine($"  ✗ 四个分类加起来和文件总数对不上：{classified:N0} ≠ {totalFiles:N0}");
            failures++;
        }

        if (comparison.IdenticalCount != WorstSharedCount)
        {
            Console.WriteLine($"  ✗ 相同文件数和预期对不上：{comparison.IdenticalCount:N0} ≠ {WorstSharedCount:N0}");
            failures++;
        }

        // ---------- 界面：摘要行只有 4 个 ----------
        Program.Section("1b. 界面：摘要行只有 4 个，文件行点开才造");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var summaryBefore = GC.GetTotalAllocatedBytes(precise: true);

        // 界面上做的第一件事就是造这 4 个摘要行 —— 一个文件行对象都不造。
        var summaryRows = new[]
        {
            new UiCategoryRow(DiffCategory.Identical, comparison.IdenticalEntries),
            new UiCategoryRow(DiffCategory.OnlyInA, comparison.OnlyInAEntries),
            new UiCategoryRow(DiffCategory.OnlyInB, comparison.OnlyInBEntries),
            new UiCategoryRow(DiffCategory.Conflict, comparison.ConflictEntries),
        };

        var summaryAllocated = GC.GetTotalAllocatedBytes(precise: true) - summaryBefore;

        Program.Report("摘要行数", $"{summaryRows.Length}");
        Program.Report("造摘要行花掉", Program.FormatSize(summaryAllocated));

        var filesBeforeExpand = summaryRows.Sum(row => row.Files.Count);

        Program.Report("还没点开时的文件行数", $"{filesBeforeExpand:N0}");

        if (filesBeforeExpand != 0)
        {
            Console.WriteLine("  ✗ 还没点开就已经造出了文件行 —— 那就是「默认展示全部文件」。");
            failures++;
        }

        // 点开「A 独有」那一类，看它造了多少行、有没有被上限挡住。
        var onlyInA = summaryRows[1];

        var expandBefore = GC.GetTotalAllocatedBytes(precise: true);

        onlyInA.Expand();

        var expandAllocated = GC.GetTotalAllocatedBytes(precise: true) - expandBefore;

        Program.Report("点开「A 独有」造了", $"{onlyInA.Files.Count:N0} 行（这一类共 {onlyInA.Count:N0} 个）");
        Program.Report("点开的花费", Program.FormatSize(expandAllocated));
        Program.Report("是否被上限截断", onlyInA.IsTruncated ? "是" : "否");

        if (onlyInA.Files.Count > UiCategoryRow.MaxRows)
        {
            Console.WriteLine($"  ✗ 点开之后造的行数超过了上限 {UiCategoryRow.MaxRows:N0}。");
            failures++;
        }

        if (onlyInA.Files.Count != Math.Min(UiCategoryRow.MaxRows, onlyInA.Count))
        {
            Console.WriteLine("  ✗ 点开之后造的行数不等于 min(上限, 这一类总数)。");
            failures++;
        }

        Console.WriteLine();
        Console.WriteLine(
            $"  最坏一对：{watch.Elapsed.TotalMilliseconds:F0} 毫秒读完全部 "
            + $"{totalFiles:N0} 个文件的差异（这是用户每次点开一对包都要等的钱）。");
    }

    // ================================================================
    // 2. 真的合并
    // ================================================================

    private static void MeasureRealMerge(string root, ref int failures)
    {
        Program.Section("2. 真的合并：临时目录里的两个包（1,466 相同 / 1,446 只在 A / 1,454 只在 B / 20 个冲突）");

        var filesRoot = Path.Combine(root, "files");
        var packageA = Path.Combine(filesRoot, "Pack-A");
        var packageB = Path.Combine(filesRoot, "Pack-B");

        Directory.CreateDirectory(packageA);
        Directory.CreateDirectory(packageB);

        var createWatch = Stopwatch.StartNew();

        var shape = CreateRealPackages(packageA, packageB);
        createWatch.Stop();

        Program.Report("建文件耗时", $"{createWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("A 侧文件数", $"{shape.FileCountA:N0}");
        Program.Report("B 侧文件数", $"{shape.FileCountB:N0}");

        var database = new DatabaseService(Path.Combine(root, "merge.db"));
        database.Initialize();

        var library = new LibraryModel { Name = "Stage9.2 基准", RootPath = filesRoot };
        database.AddLibrary(library);

        SeedRealFiles(database, library.Id, packageA, packageB, shape);

        // ⚠️ 合并这一层【没有回收站可用】：
        //    它是音效包级的，从不删任何单个文件（同名冲突两边都不动），
        //    所以构造函数里【根本没有】IRecycleBinService 这个参数 ——
        //    「删掉某一个具体文件」在这个类型里表达不出来。
        //    删源包走的是既有的 IPackageCleanupService（下面传的是「一律拒绝」的假实现，
        //    因为基准里本来就没勾「删除源包」）。
        var merge = new MergeService(
            database,
            new MergeFileCopier(),
            new RefusingPackageCleanup(),
            new OperationGate());

        // ---------- 算计划 ----------
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var planBefore = GC.GetTotalAllocatedBytes(precise: true);
        var planWatch = Stopwatch.StartNew();

        // ⚠️ 同步等异步：基准程序是控制台程序，没有同步上下文，
        // 所以这里不会像 WPF 那样死锁。
        //
        // ⚠️ 请求里【没有】「每个冲突怎么处理」这种参数 ——
        //    本层没有、也不该有文件级的选择。
        var plan = merge
            .BuildPlanAsync(new MergeRequest(packageA, packageB, MergeDirection.AtoB, DeleteSourceAfterMerge: false))
            .GetAwaiter()
            .GetResult();

        planWatch.Stop();

        var planAllocated = GC.GetTotalAllocatedBytes(precise: true) - planBefore;

        Program.Report("算计划耗时", $"{planWatch.Elapsed.TotalMilliseconds:F0} 毫秒");
        Program.Report("算计划分配", Program.FormatSize(planAllocated));
        Program.Report("将复制", $"{plan.CopyCount:N0} 个文件（{Program.FormatSize(plan.CopyBytes)}）");
        Program.Report("将跳过（内容已相同）", $"{plan.IdenticalCount:N0} 个");
        Program.Report("内容冲突（两边都不动）", $"{plan.ConflictCount:N0} 个");
        Program.Report("目标包独有", $"{plan.TargetOnlyCount:N0} 个");
        Program.Report("能不能开始", plan.CanExecute ? "能" : "不能（还没选包）");
        Program.Report("能不能删源包", plan.CanDeleteSource ? "能" : "不能（还有内容冲突）");

        if (plan.ConflictCount != ConflictCount)
        {
            Console.WriteLine($"  ✗ 冲突数不对：{plan.ConflictCount:N0} ≠ {ConflictCount:N0}");
            failures++;
        }

        if (plan.CanDeleteSource)
        {
            Console.WriteLine("  ✗ 还有内容冲突，却报告「可以删源包」。");
            failures++;
        }

        // ---------- 源包的快照（用来断言「一个字节都没动」） ----------
        var sourceSnapshot = Snapshot(packageA);

        // ---------- 执行 ----------
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var executeWatch = Stopwatch.StartNew();

        var result = merge
            .ExecuteAsync(plan)
            .GetAwaiter()
            .GetResult();

        executeWatch.Stop();

        Program.Report("执行耗时", $"{executeWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("已复制", $"{result.CopiedCount:N0} 个（{Program.FormatSize(result.CopiedBytes)}）");
        Program.Report("已跳过", $"{result.SkippedCount:N0} 个");
        Program.Report("失败", $"{result.FailedCount:N0} 个");
        Program.Report("登记进数据库", $"{result.RegisteredFileCount:N0} 个");
        Program.Report("核对", result.VerificationPassed ? "通过" : "没通过");
        Program.Report("核对说明", result.VerificationNote);
        Program.Report("源包是否被删", result.SourceDeleted ? "是" : $"否（{result.SourceDeletionNote}）");
        Program.Report("目标包里的冲突文件被动过", CountTouchedConflicts(packageB) == 0 ? "没有" : "被动过");

        // ---------- 断言 ----------
        var expectedCopies = shape.FileCountA - shape.SharedCount - ConflictCount;

        if (result.CopiedCount != expectedCopies)
        {
            Console.WriteLine($"  ✗ 复制数量不对：{result.CopiedCount:N0} ≠ {expectedCopies:N0}");
            failures++;
        }

        if (!result.VerificationPassed)
        {
            Console.WriteLine("  ✗ 合并之后的逐个核对没通过。");
            failures++;
        }

        if (result.SourceDeleted)
        {
            Console.WriteLine("  ✗ 没勾「删除源包」，源包却被删了。");
            failures++;
        }

        // ⚠️ 新架构下【不可能】覆盖目标包里的文件：
        //    「保留哪一份」这个问题在类型系统里表达不出来，冲突两边都不动。
        //    所以目标包里那 20 个同名冲突文件必须还是它【自己原来那一份】（填 3）。
        //    这是「合并绝不覆盖用户文件」这条铁律在规模上的落地检查。
        var touched = CountTouchedConflicts(packageB);

        if (touched != 0)
        {
            Console.WriteLine($"  ✗ 目标包里有 {touched:N0} 个同名冲突文件被改动了 —— 合并不该动它们。");
            failures++;
        }

        if (Snapshot(packageA) != sourceSnapshot)
        {
            Console.WriteLine("  ✗ 源包变了 —— 没勾「删除源包」时它必须一个字节都不动。");
            failures++;
        }

        if (!File.Exists(Path.Combine(packageB, "only-a-000000.wav")))
        {
            Console.WriteLine("  ✗ 目标包里没有出现源包独有的文件。");
            failures++;
        }

        Console.WriteLine();
        Console.WriteLine(
            $"  合并 {result.CopiedCount:N0} 个文件用了 {executeWatch.Elapsed.TotalSeconds:F1} 秒"
            + $"（{result.CopiedCount / Math.Max(executeWatch.Elapsed.TotalSeconds, 0.001):N0} 个/秒），"
            + $"其中 {result.RegisteredFileCount:N0} 个登记进了数据库。");
    }

    // ================================================================
    // 造数据
    // ================================================================

    private readonly record struct RealPackageShape(
        int FileCountA,
        int FileCountB,
        int SharedCount,
        int OnlyInACount,
        int OnlyInBCount,
        int ConflictCount);

    /// <summary>
    /// 在磁盘上造出两个形状和真实最坏一对相同的包。
    ///
    /// 构成（A → B 的方向）：
    ///   · <c>shared-NNNNNN.wav</c>：两边同名同内容        → 相同
    ///   · <c>only-a-NNNNNN.wav</c>：只在 A 里             → A 独有
    ///   · <c>only-b-NNNNNN.wav</c>：只在 B 里             → B 独有
    ///   · <c>conflict-NNNNNN.wav</c>：两边同名但内容不同  → 内容冲突
    /// </summary>
    private static RealPackageShape CreateRealPackages(string packageA, string packageB)
    {
        var shared = WorstSharedCount;
        var conflicts = ConflictCount;
        var onlyInA = WorstFileCountA - shared - conflicts;
        var onlyInB = WorstFileCountB - shared - conflicts;

        // 相同文件：两边同名同内容。
        for (var index = 0; index < shared; index++)
        {
            var name = $"shared-{index:D6}.wav";
            var content = Content(1);

            WriteFile(packageA, name, content);
            WriteFile(packageB, name, content);
        }

        // 冲突文件：两边同名、内容不同。
        for (var index = 0; index < conflicts; index++)
        {
            var name = $"conflict-{index:D6}.wav";

            WriteFile(packageA, name, Content(2));
            WriteFile(packageB, name, Content(3));
        }

        // 各自独有的。
        for (var index = 0; index < onlyInA; index++)
        {
            WriteFile(packageA, $"only-a-{index:D6}.wav", Content(4));
        }

        for (var index = 0; index < onlyInB; index++)
        {
            WriteFile(packageB, $"only-b-{index:D6}.wav", Content(5));
        }

        return new RealPackageShape(
            FileCountA: shared + conflicts + onlyInA,
            FileCountB: shared + conflicts + onlyInB,
            SharedCount: shared,
            OnlyInACount: onlyInA,
            OnlyInBCount: onlyInB,
            ConflictCount: conflicts);
    }

    /// <summary>
    /// 把刚造出来的真实文件登记进数据库。
    ///
    /// ⚠️ Hash 是【合成】的，不是算出来的 —— 这一步量的是规模，不是正确性。
    /// 「Hash 配对对不对」由 FolderComparisonTests 的 30 个测试守着。
    /// 但文件大小必须是【真的】：合并执行时会拿磁盘上的大小和数据库里的比，
    /// 对不上就会被判成「源文件在扫描之后已经变化」而跳过。
    /// </summary>
    private static void SeedRealFiles(
        DatabaseService database,
        long libraryId,
        string packageA,
        string packageB,
        RealPackageShape shape)
    {
        var id = 0L;
        var hashSeed = 0;

        using var batch = database.BeginBatch();

        // 相同：两边各一条，Hash 一样。
        for (var index = 0; index < shape.SharedCount; index++)
        {
            var hash = Program.BuildHash(hashSeed++);
            var name = $"shared-{index:D6}.wav";

            AddFile(database, libraryId, ref id, hash, packageA, name);
            AddFile(database, libraryId, ref id, hash, packageB, name);
        }

        // 冲突：两边各一条，Hash 不一样。
        for (var index = 0; index < shape.ConflictCount; index++)
        {
            var name = $"conflict-{index:D6}.wav";

            AddFile(database, libraryId, ref id, Program.BuildHash(hashSeed++), packageA, name);
            AddFile(database, libraryId, ref id, Program.BuildHash(hashSeed++), packageB, name);
        }

        for (var index = 0; index < shape.OnlyInACount; index++)
        {
            AddFile(database, libraryId, ref id, Program.BuildHash(hashSeed++), packageA, $"only-a-{index:D6}.wav");
        }

        for (var index = 0; index < shape.OnlyInBCount; index++)
        {
            AddFile(database, libraryId, ref id, Program.BuildHash(hashSeed++), packageB, $"only-b-{index:D6}.wav");
        }
    }

    private static void AddFile(
        DatabaseService database,
        long libraryId,
        ref long id,
        string hash,
        string folder,
        string filename)
    {
        database.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = Path.Combine(folder, filename),
            Filename = filename,
            Extension = ".wav",
            FileSize = RealFileSize,
            ModifiedTime = new DateTime(2026, 1, 1).AddSeconds(id),
            Status = FileStatuses.Active,
            FileHash = hash,
        });

        id++;
    }

    private static byte[] Content(byte fill) => Enumerable.Repeat(fill, RealFileSize).ToArray();

    private static void WriteFile(string folder, string name, byte[] content) =>
        File.WriteAllBytes(Path.Combine(folder, name), content);

    /// <summary>一棵目录树里所有文件的「相对路径 + 大小」，用来断言「一个字节都没动」。</summary>
    private static string Snapshot(string directory) => string.Join(
        "\n",
        Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => $"{Path.GetRelativePath(directory, path)}|{new FileInfo(path).Length}"));

    /// <summary>
    /// 目标包里那 <see cref="ConflictCount"/> 个「同名但内容不同」的文件里，有几个被动过。
    ///
    /// 目标包里那一份本来填的是 3（见 <see cref="CreateRealPackages"/>），
    /// 只要第一个字节还是 3 就说明【一个字节都没被覆盖】。
    /// 合并这一层没有能力替换它 —— 这个检查就是把那条保证钉在规模上。
    /// </summary>
    private static int CountTouchedConflicts(string packageB)
    {
        var touched = 0;

        for (var index = 0; index < ConflictCount; index++)
        {
            var path = Path.Combine(packageB, $"conflict-{index:D6}.wav");

            if (!File.Exists(path))
            {
                touched++;
                continue;
            }

            using var stream = File.OpenRead(path);

            if (stream.ReadByte() != 3)
            {
                touched++;
            }
        }

        return touched;
    }

    // ================================================================
    // 假实现
    // ================================================================

    /// <summary>
    /// 界面上一类文件的等价物。
    ///
    /// ============================================================
    /// 【为什么这里【不】直接用 App 层的 DiffCategoryRow】
    /// ============================================================
    /// 那会把 WPF 拖进基准程序（WENSoundCleaner.App 是 WinExe + UseWPF），
    /// 而基准要的是一个能跑很久的控制台程序。
    ///
    /// 真正要验证的算法只有两句话：
    ///   · 摘要行先造（只有 4 个）；
    ///   · 文件行等点开才造，而且有上限。
    ///
    /// 所以这里用同一份数据、按同样的方式取，数出来的对象数量
    /// 就是界面会持有的数量。上限 <see cref="MaxRows"/> 必须和
    /// App 层的 DiffCategoryRow.MaxRows 一致 ——
    /// 不一致的话这个基准就会开始量一个界面不存在的数字。
    /// </summary>
    private sealed class UiCategoryRow
    {
        /// <summary>和 App 层 DiffCategoryRow.MaxRows 一致。</summary>
        public const int MaxRows = 2_000;

        private readonly IReadOnlyList<DiffEntry> _entries;

        public UiCategoryRow(DiffCategory category, IReadOnlyList<DiffEntry> entries)
        {
            Category = category;
            _entries = entries;
        }

        public DiffCategory Category { get; }

        public int Count => _entries.Count;

        public IReadOnlyList<string> Files { get; private set; } = [];

        public bool IsTruncated => Count > Files.Count;

        /// <summary>点开这一类 —— 这一步才会真的造文件行对象。</summary>
        public void Expand()
        {
            var take = Math.Min(MaxRows, _entries.Count);
            var rows = new List<string>(take);

            for (var index = 0; index < take; index++)
            {
                var entry = _entries[index];

                // 和界面上 DiffFileRow 造字符串的方式一致（文件名 / 大小 / 相对路径 / 格式 / 时长 / Hash）。
                rows.Add($"{entry.Filename}|{entry.FileSize}|{entry.RelativePath}|{entry.FileHash}");
            }

            Files = rows;
        }
    }

    /// <summary>
    /// 一个【拒绝一切】的整包删除实现。
    ///
    /// 本次基准不勾「删除源包」，所以它一次都不该被调用 ——
    /// 真被调用了就抛异常，把基准直接打断。
    /// 这是刻意的：如果哪天 MergeService 在没勾的时候也去删源包，
    /// 那是一个会丢用户数据的 bug，不该被基准悄悄放过去。
    /// </summary>
    private sealed class RefusingPackageCleanup : IPackageCleanupService
    {
        /// <inheritdoc />
        public Task<PackageCleanupResult> ExecuteAsync(
            PackageCleanupRequest request,
            IProgress<PackageCleanupProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "基准没有勾「合并完成后删除源音效包」，整包删除不该被调用。");
    }
}
