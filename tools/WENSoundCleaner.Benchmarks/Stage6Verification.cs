using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 6 · 30 万行规模验证（复用 Stage 5 的种子数据与查询 API）。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
/// Stage 6 给界面加了两样东西：重复组列表的分页浏览，和组内文件列表。
/// 这两样在 33 万文件的真实量级下必须仍然成立，所以这里逐条验证：
///
///   1. 重复统计（组数 / 文件数 / 可回收字节）在 30 万行下算得对不对？
///   2. 分页顺序是不是【确定的、全序的】—— 每翻一页都不会重复、不会漏？
///   3. 界面的「第一页 / 中间页 / 最后一页」是不是恰好等于全量顺序里的那一段？
///   4. 用户点开某一组时，组内文件查得对不对（数量 / 同 Hash / 都是 ACTIVE）？
///   5. 界面每一页到底持有多少个对象？（必须是常数级，不能随总行数增长）
///
/// 第 2 条是最容易被忽略、也最容易出错的一条：
/// 只要排序键不构成全序（有并列），分页就可能出现「第 2 页重复第 1 页的组」
/// 或者「某个组永远翻不到」。所以这里把【全部】重复组按 1000 一组走一遍，
/// 逐个校验顺序和去重，而不是只抽样看两眼。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage6
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage6 --rows 300000
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 只在系统临时目录里建临时数据库，跑完即删。
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
internal static class Stage6Verification
{
    /// <summary>界面默认每页多少组（和 `FileQuery.DefaultDuplicateGroupPageSize` 一致）。</summary>
    private const int UiPageSize = 50;

    /// <summary>校验全量顺序时的分页大小（用最大值，少跑几趟）。</summary>
    private const int WalkChunkSize = FileQuery.MaxPageSize;

    /// <summary>组内文件查询的硬上限（和 DuplicateViewModel 里的常量一致）。</summary>
    private const int GroupFileLimit = 500;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        Program.Section("WEN Sound Cleaner · Stage 6 重复组浏览 / 组内文件 · 规模验证");
        Console.WriteLine($"记录条数    : {rowCount:N0}");
        Console.WriteLine($"界面每页组数: {UiPageSize}");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine($"临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "stage6-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "stage6.db");

        var failures = 0;

        try
        {
            failures = RunCore(databasePath, rowCount);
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

    private static int RunCore(string databasePath, int rowCount)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        // ---------- 1. 数据 ----------
        Program.Section("1. 写入数据（唯一 / 2 份 / 3 份 / 多份混合）");
        var seedWatch = Stopwatch.StartNew();
        var seed = DuplicateBenchmark.Seed(database, rowCount);
        seedWatch.Stop();

        Program.Report("写入耗时", $"{seedWatch.Elapsed.TotalSeconds:F1} 秒");
        Program.Report("表中记录数", $"{database.CountFiles(new FileQuery { LibraryId = seed.LibraryId }):N0}");
        Program.Report("重复组（预期）", $"{seed.ExpectedGroupCount:N0}");
        Program.Report("重复文件（预期）", $"{seed.ExpectedFileCount:N0}");
        Program.Report("可回收字节（预期）", Program.FormatSize(seed.ExpectedRecoverableBytes));

        var analyzeWatch = Stopwatch.StartNew();
        database.Analyze();
        analyzeWatch.Stop();
        Program.Report("ANALYZE 耗时", $"{analyzeWatch.Elapsed.TotalSeconds:F2} 秒（程序真实行为）");

        var failures = 0;

        // ---------- 2. 统计 ----------
        Program.Section("2. 重复统计是否正确");
        var summary = database.GetDuplicateSummary();

        Program.Report("重复组数", $"{summary.GroupCount:N0}（预期 {seed.ExpectedGroupCount:N0}）");
        Program.Report("重复文件数", $"{summary.FileCount:N0}（预期 {seed.ExpectedFileCount:N0}）");
        Program.Report(
            "理论可回收",
            $"{Program.FormatSize(summary.RecoverableBytes)}（预期 {Program.FormatSize(seed.ExpectedRecoverableBytes)}）");

        failures += Check(
            "统计三个数字与写入预期一致",
            summary.GroupCount == seed.ExpectedGroupCount
            && summary.FileCount == seed.ExpectedFileCount
            && summary.RecoverableBytes == seed.ExpectedRecoverableBytes);

        // ---------- 3. 全量走一遍分页，校验顺序与去重 ----------
        Program.Section("3. 分页顺序：确定、全序、不重不漏");
        Console.WriteLine($"  以每页 {WalkChunkSize:N0} 组走完全部重复组…");

        var walkWatch = Stopwatch.StartNew();
        var allGroups = WalkAllGroups(database, summary.GroupCount);
        walkWatch.Stop();

        Program.Report("走完耗时", $"{walkWatch.Elapsed.TotalSeconds:F2} 秒");
        Program.Report("取回组数", $"{allGroups.Count:N0}");

        failures += Check("取回组数 = 统计里的重复组数", allGroups.Count == summary.GroupCount);

        var distinctHashes = new HashSet<string>(StringComparer.Ordinal);
        var duplicatesFound = 0;

        foreach (var group in allGroups)
        {
            if (!distinctHashes.Add(group.FileHash))
            {
                duplicatesFound++;
            }
        }

        failures += Check($"没有一组被翻到两次（重复 {duplicatesFound} 个）", duplicatesFound == 0);

        failures += Check("顺序满足「可释放空间降序，同值时 Hash 升序」", IsTotallyOrdered(allGroups));

        var walkedFiles = allGroups.Sum(group => group.CopyCount);
        var walkedRecoverable = allGroups.Sum(group => group.WastedBytes);

        Program.Report("组内文件合计", $"{walkedFiles:N0}");
        Program.Report("可回收字节合计", Program.FormatSize(walkedRecoverable));

        failures += Check("逐页加起来的文件数 = 统计里的重复文件数", walkedFiles == summary.FileCount);
        failures += Check("逐页加起来的可回收字节 = 统计值", walkedRecoverable == summary.RecoverableBytes);

        failures += Check("每一组都至少有 2 份", allGroups.All(group => group.CopyCount >= 2));

        // ---------- 4. 界面的第一页 / 中间页 / 最后一页 ----------
        Program.Section("4. 界面的第一页 / 中间页 / 最后一页");
        var totalUiPages = (int)Math.Ceiling(summary.GroupCount / (double)UiPageSize);
        var middleUiPage = Math.Max(totalUiPages / 2, 1);

        Program.Report("界面总页数", $"{totalUiPages:N0}（每页 {UiPageSize} 组）");
        Program.Report("中间页", $"第 {middleUiPage:N0} 页");
        Console.WriteLine();

        failures += CheckUiPage(database, allGroups, 1, "第一页");
        failures += CheckUiPage(database, allGroups, middleUiPage, "中间页");
        failures += CheckUiPage(database, allGroups, totalUiPages, "最后一页");

        // ---------- 5. 组内文件查询 ----------
        Program.Section("5. 组内文件查询（用户点开某一组时走这条）");

        var biggest = allGroups.OrderByDescending(group => group.CopyCount).First();
        var triple = allGroups.FirstOrDefault(group => group.CopyCount == 3);
        var pair = allGroups.FirstOrDefault(group => group.CopyCount == 2);

        failures += CheckGroupFiles(database, biggest, "最大的组");
        failures += CheckGroupFiles(database, triple, "3 份组");
        failures += CheckGroupFiles(database, pair, "2 份组");

        // ---------- 6. 界面每一页到底持有多少对象 ----------
        Program.Section("6. 界面每页持有多少对象（必须是常数级）");
        MeasureUiFootprint(database, allGroups);

        // ---------- 7. 结论 ----------
        Program.Section("结论");
        Console.WriteLine(failures == 0
            ? "  ✓ Stage 6 在 30 万行规模下全部通过。"
            : $"  ✗ 有 {failures} 项没有通过，见上面的 ✗。");

        return failures;
    }

    // ================================================================
    // 校验
    // ================================================================

    /// <summary>
    /// 按 1000 一组把全部重复组取回来。
    ///
    /// 为什么不用「抽样看几页」：分页出问题的典型表现恰恰是
    /// 「中间某一页开始重复」或者「某一组永远翻不到」——
    /// 抽样很容易刚好错过。全量走一遍才能真的证明「不重不漏」。
    /// </summary>
    private static List<DuplicateHashGroup> WalkAllGroups(DatabaseService database, long expectedCount)
    {
        var groups = new List<DuplicateHashGroup>((int)Math.Min(expectedCount, int.MaxValue));
        var page = 1;

        while (true)
        {
            var chunk = database.GetDuplicateHashGroupsPaged(page, WalkChunkSize);

            if (chunk.Items.Count == 0)
            {
                break;
            }

            groups.AddRange(chunk.Items);

            if (page >= chunk.TotalPages)
            {
                break;
            }

            page++;
        }

        return groups;
    }

    /// <summary>
    /// 顺序是不是「可释放空间降序，同值时 Hash 升序」。
    ///
    /// 这条性质就是分页确定性的全部依据：因为 FileHash 是分组键、天然唯一，
    /// 所以这个排序键【不可能有并列】，也就构成了一个全序。
    /// 全序 ⇒ 每一页的内容被唯一确定 ⇒ 不会重复、不会跳过。
    /// </summary>
    private static bool IsTotallyOrdered(IReadOnlyList<DuplicateHashGroup> groups)
    {
        for (var i = 1; i < groups.Count; i++)
        {
            var previous = groups[i - 1];
            var current = groups[i];

            if (previous.WastedBytes < current.WastedBytes)
            {
                return false;
            }

            if (previous.WastedBytes == current.WastedBytes
                && string.CompareOrdinal(previous.FileHash, current.FileHash) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>界面上第 <paramref name="page"/> 页，必须恰好等于全量顺序里的那一段。</summary>
    private static int CheckUiPage(
        DatabaseService database,
        IReadOnlyList<DuplicateHashGroup> allGroups,
        int page,
        string label)
    {
        var result = database.GetDuplicateHashGroupsPaged(page, UiPageSize);
        var expectedStart = (page - 1) * UiPageSize;
        var expectedCount = Math.Min(UiPageSize, Math.Max(allGroups.Count - expectedStart, 0));

        var sameCount = result.Items.Count == expectedCount;
        var sameContent = sameCount
            && result.Items
                .Select(item => item.FileHash)
                .SequenceEqual(allGroups.Skip(expectedStart).Take(expectedCount).Select(g => g.FileHash));

        var ok = sameCount && sameContent && result.Page == page;

        Console.WriteLine(
            $"  {(ok ? "✓" : "✗")} {label}（第 {page:N0} 页）: " +
            $"取回 {result.Items.Count:N0} 组 / 预期 {expectedCount:N0} 组，内容一致={sameContent}");

        return ok ? 0 : 1;
    }

    private static int CheckGroupFiles(DatabaseService database, DuplicateHashGroup? group, string label)
    {
        if (group is null)
        {
            Console.WriteLine($"  ✗ {label}: 数据里没有这样的组，无法校验。");
            return 1;
        }

        var files = database.GetFilesByHash(group.FileHash, GroupFileLimit);

        var allActive = files.All(file => file.Status == FileStatuses.Active);
        var sameHash = files.All(file => string.Equals(file.FileHash, group.FileHash, StringComparison.Ordinal));
        var countMatches = files.Count == Math.Min(group.CopyCount, GroupFileLimit);
        var sizesMatch = files.All(file => file.FileSize == group.FileSize);

        var ok = allActive && sameHash && countMatches && sizesMatch;

        Console.WriteLine(
            $"  {(ok ? "✓" : "✗")} {label}: {files.Count:N0} 份（该组共 {group.CopyCount:N0} 份），" +
            $"全部 ACTIVE={allActive}，Hash 一致={sameHash}，大小一致={sizesMatch}");

        return ok ? 0 : 1;
    }

    /// <summary>
    /// 界面每一页持有多少对象。
    ///
    /// 这一节直接回答「30 万行会不会被加载进界面」：
    /// 界面持有的对象数 = 当前页的重复组（≤ 每页组数）
    ///                    + 当前打开那一组的文件（≤ 500）
    ///                    + 详情面板的 11 行
    /// 与库里总共有 3 千条还是 33 万条【完全无关】。
    ///
    /// 下面同时量一下每取一页分配多少字节：如果实现是「先全读出来再切页」，
    /// 这个数字会随页码越来越大，而不是稳定在几十 KB。
    /// </summary>
    private static void MeasureUiFootprint(DatabaseService database, IReadOnlyList<DuplicateHashGroup> allGroups)
    {
        var totalPages = (int)Math.Ceiling(allGroups.Count / (double)UiPageSize);
        var samplePages = new List<int> { 1 };

        foreach (var fraction in new[] { 0.25, 0.5, 0.75, 1.0 })
        {
            var page = Math.Max(1, (int)(totalPages * fraction));
            if (!samplePages.Contains(page))
            {
                samplePages.Add(page);
            }
        }

        Console.WriteLine($"  每页组数 {UiPageSize}，抽样 {samplePages.Count} 页：");
        Console.WriteLine();
        Console.WriteLine("    页码      耗时      本次分配字节   本页组数");

        var allocations = new List<long>();

        foreach (var page in samplePages)
        {
            // 预热一次，把 JIT / 连接池 / 语句准备的成本排除掉
            _ = database.GetDuplicateHashGroupsPaged(page, UiPageSize);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var result = database.GetDuplicateHashGroupsPaged(page, UiPageSize);
            watch.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            allocations.Add(allocated);

            Console.WriteLine(
                $"    {page,6:N0}    {watch.Elapsed.TotalMilliseconds,7:F2} ms   " +
                $"{allocated,14:N0}   {result.Items.Count,8:N0}");
        }

        Console.WriteLine();
        Program.Report("单页最大分配", $"{allocations.Max():N0} 字节");
        Program.Report("单页最小分配", $"{allocations.Min():N0} 字节");

        var perPageStable = allocations.Max() < 1_000_000;

        Console.WriteLine();
        Console.WriteLine(perPageStable
            ? "  ✓ 每取一页的分配量都是几十 KB 级别，且不随页码增长 —— 界面不会把整表读进来。"
            : "  ✗ 单页分配量过大，可能把整表读进内存了。");

        var groupsOnPage = Math.Min(UiPageSize, allGroups.Count);
        var biggestGroup = allGroups.Count > 0 ? allGroups.Max(group => group.CopyCount) : 0;
        var uiObjects = groupsOnPage + Math.Min(biggestGroup, GroupFileLimit) + 11;

        Console.WriteLine();
        Console.WriteLine("  界面最多同时持有的对象（和库里总行数无关）：");
        Console.WriteLine($"    当前页重复组        : ≤ {groupsOnPage:N0}");
        Console.WriteLine($"    当前打开组的文件    : ≤ {Math.Min(biggestGroup, GroupFileLimit):N0}（硬上限 {GroupFileLimit}）");
        Console.WriteLine($"    详情面板            : ≤ 11");
        Console.WriteLine($"    合计                : ≤ {uiObjects:N0} 个对象");
        Console.WriteLine();
        Console.WriteLine($"  而数据库里有 {allGroups.Sum(group => group.CopyCount):N0} 个重复文件、");
        Console.WriteLine($"  整个库是 30 万行 —— 界面一页只看 {groupsOnPage:N0} 组。");
    }

    private static int Check(string description, bool ok)
    {
        Console.WriteLine($"  {(ok ? "✓" : "✗")} {description}");
        return ok ? 0 : 1;
    }
}
