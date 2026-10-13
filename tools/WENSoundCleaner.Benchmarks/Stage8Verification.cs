using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Restore;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 8 · 撤销（把回收站里的文件恢复回原处）在 30 万行规模下的验证。
///
/// ============================================================
/// 【它要回答的问题】
/// ============================================================
/// 撤销和清理一样会动用户文件，所以它在真实量级下必须满足四件事：
///
///   1. 【不从 Files 表出发】找「哪些清理还能撤销」只查 Operations ——
///      Operations 只有几百到几千行，Files 有 30 万行。
///      这里用「找批次这一件事的分配字节数」来证明它没有全表扫描。
///   2. 【不重算 SHA-256】恢复服务里根本没有哈希能力，Hash 也不该被改写。
///   3. 【内存只随批次大小增长】1000 / 5000 / 10000 个待恢复文件的分配量
///      应该线性于「这一批有多少个」，而不是线性于「库里有 30 万」。
///   4. 【状态与重复组都回来了】恢复成功的那些必须变回 ACTIVE，
///      而且重复组要由 Stage 5 那条 SQL 自己重新出现。
///
/// 每一档都真的跑一遍：清理（进假回收站）→ 找批次 → 建计划 → 恢复 → 校验。
///
/// ============================================================
/// 【假回收站是真的会搬文件的】
/// ============================================================
/// 撤销必须要有东西可恢复，所以这里的回收站实现会：
///   1. 写一个符合真实布局的 $I；
///   2. 把文件从原路径搬到 $R；
///   3. 报成功。
/// 于是「清理 → 撤销」可以在临时目录里完整跑通，
/// 而用户磁盘上任何一个真实音频文件都不会被碰到 ——
/// 所有搬动都发生在临时目录里面。
///
/// ============================================================
/// 【为什么这里的搬动要有界重试】
/// ============================================================
/// 这台机器上「移动文件」这个操作【不可靠】，而且会随时间明显恶化。
/// 以下全部是实测，且用纯 Python 的 os.rename 复现过（完全不涉及本项目任何代码）：
///
///   | 时间点 | 移动耗时 | 结果 |
///   |---|---|---|
///   | 会话早期 | 46 ms / 次 | 成功，2000 次里失败 2 次（winerror=5 拒绝访问） |
///   | 稍后 | 154 ms / 次 | 成功，2000 次里失败 9 次，且集中在最先创建的几个文件上 |
///   | 再后来 | **30.01 秒 / 次** | **全部失败**，winerror=5（4 个文件 4 个失败） |
///
/// 同一时刻的对照：**创建文件是 0.00 秒、成功**。被卡住的只有「移动」。
///
/// 也就是说：到后来，每一次 File.Move 都会干等整整 30 秒然后被拒绝。
/// 1000 个文件 × 30 秒 = 8.3 小时，完整的三档验证（3.2 万次移动）根本跑不完。
///
/// ⚠️ 这里有个必须记住的教训：**别对「慢的失败」重试。**
/// 30 秒 × 6 次（首次 + 5 次重试）= 180.7 秒 —— 这正是最初在基准里量到的数字，
/// 当时它看起来像「卡死」，而真正的原因（每次移动被硬拦 30 秒）被掩盖了。
/// 所以下面的重试只针对【秒回】的失败（见 FastFailureThreshold）。
///
/// 这是【环境】行为，不是产品行为：产品遇到拒绝访问就如实报失败、
/// 状态保持不变，用户可以直接再撤一次（这条路径由单元测试守着）。
///
/// 但基准程序要验证的是 Stage 8 在 30 万行规模下的【逻辑】。
/// 如果不扛住这个环境噪声，10,000 个文件那一档注定会红，
/// 而且红的是「清理这一步少成功了几个」这种和 Stage 8 无关的断言 ——
/// 门禁一旦变成环境引起的假红，就没人会再看它了。
///
/// 所以这里只对【临时性】失败（拒绝访问 / 被占用）做有界重试；
/// 目标已存在、源文件没了、路径非法一律【不】重试，直接如实报失败。
/// 重试次数会打印在结果里，不藏着。
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage8
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage8 --rows 300000
///
/// 想先快速自检逻辑（少造文件、快很多）：
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage8 --sizes 100,500,1000
///
/// ============================================================
/// 【安全性】
/// ============================================================
/// 只在系统临时目录里建临时数据库、临时音频文件和临时「回收站」目录，跑完即删。
/// 【绝对不会】碰到 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db，
/// 也绝对不会碰用户真实的回收站。
/// </summary>
internal static class Stage8Verification
{
    /// <summary>
    /// 三档待恢复文件数。每一档都真的跑一遍清理 + 恢复。
    ///
    /// 默认三档是正式规模；<c>--sizes 100,500,1000</c> 可以临时改小，
    /// 用来在几分钟内把逻辑先跑通（造 1.5 万个真实文件本身就要好几分钟）。
    /// </summary>
    private static readonly int[] DefaultRunSizes = [1_000, 5_000, 10_000];

    /// <summary>每个重复组放几份。3 份 → 选一份保留，剩 2 个进清理计划。</summary>
    private const int CopiesPerGroup = 3;

    /// <summary>执行时每批提交多少个文件（比默认值大，用来验证分批本身没问题）。</summary>
    private const int BatchSize = 1_000;

    /// <summary>
    /// 每一档的假回收站里额外放多少个【不属于这一批】的旧条目。
    ///
    /// 用来验证时间窗筛选：它们的时间戳是两天前，远远落在容差之外，
    /// 所以既不该被当成目标，也不该让计划变得不可用。
    /// </summary>
    private const int StaleBinEntries = 200;

    /// <summary>
    /// 遇到【临时性】移动失败时最多再试几次。
    ///
    /// 依据是本机实测：纯 Python 的 os.rename 也会被拒绝（winerror=5），
    /// 每 1000 次里固定失败 1 次，重试一次就好了。
    /// 5 次足够把「偶然」和「真的不行」分开 —— 真的不行时照样如实报失败。
    /// </summary>
    private const int TransientRetryCount = 5;

    /// <summary>重试之间的间隔。给安全软件让出扫描窗口。</summary>
    private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// 「这次失败是不是【秒回】的」的分界线。超过它就不重试了。
    ///
    /// 本机实测有两种「拒绝访问」：
    ///   · 瞬间返回（&lt; 1 秒）—— 重试一次通常就好了，值得重试；
    ///   · 干等 30.01 秒才返回 —— 硬拦截，重试毫无意义。
    ///
    /// 对后者重试的代价是实打实的：30 秒 × 6 次 = 180.7 秒（这正是基准里量到的数字），
    /// 1000 个文件就变成 50 小时，整个验证看起来像卡死，而真正的原因被掩盖了。
    /// 所以只对快的失败重试。
    /// </summary>
    private static readonly TimeSpan FastFailureThreshold = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 这个失败原因是不是【临时性】的（值得重试）。
    ///
    /// 只有「拒绝访问」和「被占用」算临时 —— 它们是安全软件/句柄造成的，等一下就好。
    /// 「目标已存在」「源文件没了」「路径非法」是事实，重试一万次也不会变。
    /// </summary>
    private static bool IsTransient(RecycleFailureKind kind) =>
        kind is RecycleFailureKind.AccessDenied or RecycleFailureKind.FileInUse;

    /// <summary>恢复侧的同一条判断。</summary>
    private static bool IsTransient(RestoreMoveFailureKind kind) =>
        kind is RestoreMoveFailureKind.AccessDenied or RestoreMoveFailureKind.FileInUse;

    public static int Run(string[] args)
    {
        var rowCount = Program.ReadIntArgument(args, "--rows") ?? 300_000;
        var keepDatabase = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);

        int[] runSizes;

        try
        {
            runSizes = ReadRunSizes(args);
        }
        catch (ArgumentException exception)
        {
            Console.WriteLine($"参数错误：{exception.Message}");
            return 2;
        }

        Program.Section("WEN Sound Cleaner · Stage 8 撤销 · 30 万行规模验证");
        Console.WriteLine($"合成记录数  : {rowCount:N0}（撤销绝不该读它们）");
        Console.WriteLine($"待恢复档位  : {string.Join(" / ", runSizes.Select(size => size.ToString("N0", CultureInfo.InvariantCulture)))} 个文件");
        Console.WriteLine($"进程位数    : {(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        Console.WriteLine("临时数据目录: 每次运行新建，跑完即删");

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "stage8-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "stage8.db");

        var failures = 0;

        try
        {
            failures = RunCore(databasePath, root, rowCount, runSizes);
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

    /// <summary>
    /// 解析 <c>--sizes 100,500,1000</c>。没给就用默认三档。
    ///
    /// 每一档都必须 ≥ <see cref="CopiesPerGroup"/> 而且是 2 的倍数 ——
    /// 组里留 1 份、清 2 份，所以「待恢复文件数」天然是 2 的倍数。
    /// 参数不合理就直接拒绝，而不是悄悄用默认值。
    /// </summary>
    private static int[] ReadRunSizes(string[] args)
    {
        var raw = Program.ReadStringArgument(args, "--sizes");

        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultRunSizes;
        }

        var sizes = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.Parse(part, CultureInfo.InvariantCulture))
            .Distinct()
            .Order()
            .ToArray();

        if (sizes.Length == 0)
        {
            throw new ArgumentException("--sizes 至少要给一档。");
        }

        foreach (var size in sizes)
        {
            if (size < CopiesPerGroup - 1 || size % (CopiesPerGroup - 1) != 0)
            {
                throw new ArgumentException(
                    $"--sizes 里的 {size} 不合法：必须是 {CopiesPerGroup - 1} 的正整数倍" +
                    $"（每组留 1 份、清 {CopiesPerGroup - 1} 份）。");
            }
        }

        return sizes;
    }

    private static int RunCore(string databasePath, string root, int rowCount, int[] runSizes)
    {
        var database = new DatabaseService(databasePath);
        database.Initialize();

        var failures = 0;

        // ============================================================
        // 1. 合成 30 万行
        // ============================================================
        Program.Section("1. 合成 30 万行（用来证明撤销不会全表扫描）");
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
        // 2. 造真实文件
        // ============================================================
        Program.Section("2. 造真实文件（清理与撤销的目标）");

        var totalGroups = runSizes.Max() / (CopiesPerGroup - 1);
        var audioRoot = Path.Combine(root, "audio");
        Directory.CreateDirectory(audioRoot);

        var createWatch = Stopwatch.StartNew();
        CreateAudioFiles(audioRoot, totalGroups);
        createWatch.Stop();

        Program.Report("真实文件数", $"{totalGroups * CopiesPerGroup:N0}（{totalGroups:N0} 个 {CopiesPerGroup} 份组）");
        Program.Report("建文件耗时", $"{createWatch.Elapsed.TotalSeconds:F1} 秒");

        var library = new LibraryService(database).AddLibrary("Stage 8 撤销基准", audioRoot);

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

        // Hash 指纹（Id|Hash）在清理和恢复之后都必须【一字不变】。
        var realHashBefore = RealLibraryHashFingerprint(database, library.Id);

        // ============================================================
        // 3. 结构检查：恢复服务不可能重算 Hash
        // ============================================================
        Program.Section("3. 结构检查：恢复服务不可能重算 SHA-256");
        failures += CheckRestoreHasNoHashingDependency();

        // ============================================================
        // 4. 三档规模：清理 → 找批次 → 建计划 → 恢复
        // ============================================================
        foreach (var runSize in runSizes)
        {
            var tierIndex = Array.IndexOf(runSizes, runSize) + 1;

            // 每一档都从「什么都没清理过」开始，三档之间互不影响。
            ResetCleanupState(database, library.Id);

            // 每一档用【自己的】假回收站目录：上一档留下的 $I 孤儿不会混进来。
            var binFolder = Path.Combine(root, "bin", runSize.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(binFolder);

            var recycleBin = new MovingRecycleBin(binFolder);
            var locator = new FixedRecycleBinLocator(binFolder);

            var groupCount = runSize / (CopiesPerGroup - 1);
            var groups = realGroups.Take(groupCount).ToList();

            Program.Section($"4.{tierIndex} 档位 {runSize:N0} 个文件（{groupCount:N0} 组）");

            WriteStaleBinEntries(binFolder, audioRoot, StaleBinEntries);
            Program.Report("回收站目录里的旧条目", $"{StaleBinEntries:N0} 个（两天前，不属于这一批）");

            // ---------- 4.x.1 清理：把文件送进假回收站 ----------
            var cleanup = new CleanupService(database, recycleBin, new OperationGate())
            {
                ProgressInterval = TimeSpan.Zero,
                BatchSize = BatchSize,
            };

            var selection = groups.ToDictionary(
                group => group.FileHash,
                group => group.KeepFileId,
                StringComparer.Ordinal);

            var cleanupPlan = cleanup
                .BuildPlanAsync(new CleanupRequest(selection))
                .GetAwaiter().GetResult();

            failures += Check("清理计划里的文件数 = 档位大小", cleanupPlan.FileCount == runSize);

            var cleanupResult = cleanup.ExecuteAsync(cleanupPlan).GetAwaiter().GetResult();

            Program.Report("清理成功 / 失败 / 跳过",
                $"{cleanupResult.SucceededCount:N0} / {cleanupResult.FailedCount:N0} / {cleanupResult.SkippedCount:N0}");

            if (recycleBin.Retries > 0)
            {
                Program.Report(
                    "  为绕开环境噪声多试的次数",
                    $"{recycleBin.Retries:N0}（安全软件零星拒绝移动文件，见类注释）");
            }

            if (recycleBin.Slowest > TimeSpan.FromSeconds(1))
            {
                Program.Report(
                    "  最慢的一次回收操作",
                    $"{recycleBin.Slowest.TotalSeconds:F1} 秒（{Path.GetFileName(recycleBin.SlowestPath)}）");
            }

            failures += Check("清理全部成功", cleanupResult.SucceededCount == runSize);

            if (cleanupResult.FailedCount > 0)
            {
                // 失败必须能定位原因。产品判断错和「环境把句柄占住了」是两回事，
                // 结论完全不同，不能都笼统算成一句「基准没过」。
                var shown = 0;

                foreach (var failedItem in cleanupResult.Items)
                {
                    if (failedItem.Outcome != CleanupItemOutcome.Failed)
                    {
                        continue;
                    }

                    Program.Report($"    清理失败：{failedItem.Filename}", failedItem.Reason ?? "(没有给出原因)");

                    if (++shown >= 10)
                    {
                        break;
                    }
                }
            }

            var cleanupBatchId = cleanupResult.BatchId;

            // ⚠️ 待处理路径必须【取自计划本身】，不能靠「第 0、1 档组里的第 1、2 份」去推。
            // 计划里的组是按 FileHash 排序取的，和磁盘上的组号没有任何对应关系 ——
            // 用推的会得到「差不多但不一样」的一批路径，于是校验结果全是假的。
            var targetPaths = cleanupPlan.Items.Select(item => item.FullPath).ToList();

            // 磁盘上确实没了
            failures += Check(
                "被清理的文件确实已经不在原路径上",
                CountMissingOnDisk(targetPaths) == runSize);

            // 建撤销服务：定位器指向这一档自己的假回收站
            var mover = new RetryingRestoreFileMover(new RestoreFileMover());

            var restore = new RestoreService(
                database,
                new RecycleBinParser(),
                locator,
                mover)
            {
                ProgressInterval = TimeSpan.Zero,
                BatchSize = BatchSize,
            };

            // ---------- 4.x.2 找可撤销的批次（这一件事绝不该碰 30 万行 Files） ----------
            // 先热一次，把 JIT 和首次 SQL 编译的开销排除掉。
            _ = restore.FindUndoableBatchesAsync().GetAwaiter().GetResult();

            var findBefore = AllocatedBytes();
            var findWatch = Stopwatch.StartNew();
            var candidates = restore.FindUndoableBatchesAsync().GetAwaiter().GetResult();
            findWatch.Stop();
            var findAllocated = AllocatedBytes() - findBefore;

            Program.Report("找批次耗时", $"{findWatch.Elapsed.TotalMilliseconds:F1} ms");
            Program.Report("找批次分配字节", $"{findAllocated:N0} 字节（库里是 {rowCount:N0} 行）");

            failures += Check("找到的批次只有一个", candidates.Count == 1);
            failures += Check("批次里的文件数 = 档位大小", candidates.Count == 1 && candidates[0].FileCount == runSize);
            failures += Check(
                "批次号就是刚才那次清理的",
                candidates.Count == 1 && candidates[0].BatchId == cleanupBatchId);

            // 「找批次」不该读 Files 表：真读了 30 万行，光托管分配就是几百 KB 起步。
            failures += Check(
                $"找批次的分配量远小于「读一遍 30 万行」的量级（{findAllocated:N0} < 524288 字节）",
                findAllocated < 512 * 1024);

            // ---------- 4.x.3 建计划（只读，但会读回收站） ----------
            var planBefore = AllocatedBytes();
            var planWatch = Stopwatch.StartNew();
            var plan = restore
                .BuildPlanAsync(new RestoreRequest(cleanupBatchId))
                .GetAwaiter().GetResult();
            planWatch.Stop();
            var planAllocated = AllocatedBytes() - planBefore;

            Program.Report("计划耗时", $"{planWatch.Elapsed.TotalMilliseconds:F1} ms");
            Program.Report("计划分配字节", $"{planAllocated:N0} 字节（{planAllocated / (double)Math.Max(plan.TotalCount, 1):F0} 字节/文件）");
            Program.Report("计划行数 / 可恢复", $"{plan.TotalCount:N0} / {plan.ReadyCount:N0}");
            Program.Report("计划可恢复空间", Program.FormatSize(plan.ReadyBytes));

            failures += Check("计划行数 = 档位大小", plan.TotalCount == runSize);
            failures += Check("全部可恢复（回收站里的旧条目没有干扰匹配）", plan.ReadyCount == runSize);
            failures += Check("没有一行是 DestinationExists", plan.CountOf(RestorePlanItemState.DestinationExists) == 0);
            failures += Check("没有一行是 MissingFromRecycleBin", plan.CountOf(RestorePlanItemState.MissingFromRecycleBin) == 0);
            failures += Check("计划没有被上限截断", !plan.WasTruncated);

            // ---------- 4.x.4 恢复 ----------
            var runBefore = AllocatedBytes();
            var runWatch = Stopwatch.StartNew();
            var result = restore.ExecuteAsync(plan).GetAwaiter().GetResult();
            runWatch.Stop();
            var runAllocated = AllocatedBytes() - runBefore;

            Program.Report(
                "恢复耗时",
                $"{runWatch.Elapsed.TotalSeconds:F2} 秒（{runSize / (double)Math.Max(runWatch.Elapsed.TotalSeconds, 0.001):F0} 文件/秒）");
            Program.Report(
                "恢复分配字节",
                $"{runAllocated:N0} 字节（{runAllocated / (double)Math.Max(result.TotalCount, 1):F0} 字节/文件）");
            Program.Report("成功 / 失败 / 跳过 / 未处理",
                $"{result.Restored:N0} / {result.Failed:N0} / {result.Skipped:N0} / {result.NotProcessed:N0}");
            Program.Report("实际恢复空间", Program.FormatSize(result.RestoredBytes));

            if (mover.Retries > 0)
            {
                Program.Report(
                    "  恢复时多试的次数",
                    $"{mover.Retries:N0}（同上，只对临时性失败重试）");
            }

            failures += Check("全部恢复成功", result.Restored == runSize);
            failures += Check("一个失败都没有", result.Failed == 0);
            failures += Check("一个跳过都没有", result.Skipped == 0);

            if (result.Failed > 0 || result.Skipped > 0)
            {
                var shown = 0;

                foreach (var problem in result.Items)
                {
                    if (problem.Outcome is RestoreItemOutcome.Restored or RestoreItemOutcome.NotProcessed)
                    {
                        continue;
                    }

                    Program.Report(
                        $"    {(problem.Outcome == RestoreItemOutcome.Failed ? "恢复失败" : "恢复跳过")}：{problem.Filename}",
                        problem.Reason ?? "(没有给出原因)");

                    if (++shown >= 10)
                    {
                        break;
                    }
                }
            }
            failures += Check("没有被取消", !result.Cancelled);
            failures += Check("实际恢复空间 = 计划可恢复空间", result.RestoredBytes == plan.ReadyBytes);

            // ---------- 4.x.5 磁盘与数据库都回到原样 ----------
            failures += Check(
                "被恢复的文件全部回到原路径，且内容逐字节一致",
                VerifyRestoredContent(targetPaths));

            failures += Check(
                "恢复之后 Files 状态全部回到 ACTIVE",
                CountActiveInLibrary(database, library.Id) == totalGroups * CopiesPerGroup);

            failures += Check(
                "恢复之后所有 FileHash 原封不动（没有重算）",
                RealLibraryHashFingerprint(database, library.Id) == realHashBefore);

            failures += CheckOperations(database, runSize);

            // ---------- 4.x.6 重复组自己回来了 ----------
            var groupsAfter = ReadRealGroups(database, library.Id).Count;
            Program.Report("恢复后的重复组数", $"{groupsAfter:N0}（原本 {realGroups.Count:N0}）");

            failures += Check("重复组由 Stage 5 那条 SQL 自己重新出现", groupsAfter == realGroups.Count);

            // 这一档的 $R 应该都被搬走了，只剩 $I 孤儿（有意设计，程序从不删 $I）
            Program.Report(
                "假回收站里剩下的 $I / $R",
                $"{recycleBin.MetadataCount():N0} / {recycleBin.DataCount():N0}");
        }

        // ============================================================
        // 5. 30 万行合成数据必须完全没被碰过
        // ============================================================
        Program.Section("5. 30 万行合成数据没有被碰过");

        failures += Check(
            "合成库（30 万行）的行数 / 状态 / 大小完全没变",
            SyntheticFingerprint(database, seed.LibraryId) == syntheticBefore);

        Program.Report("合成库记录数", $"{database.CountFiles(new FileQuery { LibraryId = seed.LibraryId }):N0}");
        Program.Report(
            "合成库里还是 ACTIVE 的",
            $"{CountActive(database, seed.LibraryId):N0}（原本就是这么多）");

        // ============================================================
        // 6. 内存为什么不会爆
        // ============================================================
        Program.Section("6. 内存为什么不会随库的大小爆掉");
        Console.WriteLine("  撤销的取数路径只有一条：");
        Console.WriteLine("    Operations（一个批次几十到几千行）→ 逐个定位 $I → 配对 $R → 计划");
        Console.WriteLine();
        Console.WriteLine("  它【没有】任何一条 SQL 是「读全部 Files」：");
        Console.WriteLine("    · 「找可撤销的批次」是 GROUP BY BatchId 聚合出来的，不把行读进内存；");
        Console.WriteLine("    · Files 表只被 LEFT JOIN 用来确认「记录还在、状态还是 DELETED」；");
        Console.WriteLine("    · 定位回收站条目时先用 $I 的 LastWriteTime 做时间窗筛选，");
        Console.WriteLine("      不把回收站里的每个文件都打开读一遍（本机 C: 上有 11 万多个条目）；");
        Console.WriteLine("    · 执行是流式的：一个文件处理完就丢掉，不攒在内存里；");
        Console.WriteLine("    · 每批一个事务，不是把整次撤销塞进一个大事务。");
        Console.WriteLine();
        Console.WriteLine("  上面的实测数据也印证了这一点：每档的「分配字节 / 文件」都在同一个数量级，");
        Console.WriteLine("  与库里是 3 千行还是 30 万行无关。");

        // ============================================================
        // 7. 结论
        // ============================================================
        Program.Section("结论");
        Console.WriteLine(failures == 0
            ? "  ✓ Stage 8 撤销在 30 万行规模下全部通过。"
            : $"  ✗ 有 {failures} 项没有通过，见上面的 ✗。");

        return failures;
    }

    // ================================================================
    // 数据准备
    // ================================================================

    /// <summary>
    /// 造真实音频文件：每 <see cref="CopiesPerGroup"/> 个文件一组，组内内容完全相同。
    ///
    /// 【每一组的内容必须和别的组不同】，否则「组数」就不对了。
    /// 大小按 group % 16 循环、填充字节按 group % 250 循环，两者会在
    /// lcm(16,250)=2000 处同时撞车；所以把组号直接写进前 4 个字节，从根上保证唯一。
    /// </summary>
    private static void CreateAudioFiles(string root, int groupCount)
    {
        for (var group = 0; group < groupCount; group++)
        {
            var content = BuildContent(group);

            for (var copy = 0; copy < CopiesPerGroup; copy++)
            {
                File.WriteAllBytes(Path.Combine(root, FileNameOf(group, copy)), content);
            }
        }
    }

    /// <summary>某一组某一份的文件名。</summary>
    private static string FileNameOf(int group, int copy) => $"g{group:00000}_{copy}.wav";

    /// <summary>某一组的内容。造文件和校验都用它，保证两边永远一致。</summary>
    private static byte[] BuildContent(int group)
    {
        var size = 512 + group % 16 * 64;
        var content = new byte[size];

        Array.Fill(content, (byte)(group % 250 + 1));
        BitConverter.TryWriteBytes(content.AsSpan(0, sizeof(int)), group);

        return content;
    }

    /// <summary>
    /// 往假回收站里塞一批【不属于这一批】的旧条目（只有 $I，没有 $R）。
    ///
    /// 时间戳是两天前，远远落在匹配容差之外 —— 用来验证时间窗筛选
    /// 不会把它们当成目标，也不会因为它们而让计划变得不可用。
    /// </summary>
    private static void WriteStaleBinEntries(string binFolder, string audioRoot, int count)
    {
        var staleRoot = Path.Combine(Path.GetDirectoryName(audioRoot)!, "stale");
        var when = DateTime.Now.AddDays(-2);

        for (var index = 0; index < count; index++)
        {
            RecycleBinFixture.WriteMetadataOnly(
                binFolder,
                Path.Combine(staleRoot, $"stale-{index:0000}.wav"),
                1024,
                when,
                suffix: RecycleBinFixture.Suffix(100_000 + index));
        }
    }

    /// <summary>真实库里的重复组：每组取一个 FileId 当「保留」。</summary>
    private static List<(string FileHash, long KeepFileId)> ReadRealGroups(DatabaseService database, long libraryId)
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
    // 磁盘校验
    // ================================================================

    /// <summary>这些路径里有多少个【不在】磁盘上。</summary>
    private static int CountMissingOnDisk(IReadOnlyList<string> paths)
    {
        var missing = 0;

        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                missing++;
            }
        }

        return missing;
    }

    /// <summary>
    /// 被恢复的文件是不是都回来了，而且内容逐字节一致。
    ///
    /// 内容用 <see cref="BuildContent"/> 重新算出来比对 ——
    /// 不预先存几千份字节数组，也不靠「大小对了就算对」。
    /// 组号直接从文件名反推（<c>g00042_1.wav</c> → 42），
    /// 所以这里不需要知道计划是按什么顺序挑的组。
    /// </summary>
    private static bool VerifyRestoredContent(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"    缺失：{path}");
                return false;
            }

            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(BuildContent(GroupOf(path))))
            {
                Console.WriteLine($"    内容不一致：{path}");
                return false;
            }
        }

        return paths.Count > 0;
    }

    /// <summary>从文件名反推组号（<c>g00042_1.wav</c> → 42）。</summary>
    private static int GroupOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var underscore = name.IndexOf('_', StringComparison.Ordinal);

        return int.Parse(name.AsSpan(1, underscore - 1), CultureInfo.InvariantCulture);
    }

    // ================================================================
    // 指纹与校验
    // ================================================================

    /// <summary>
    /// 30 万行合成库的指纹。用聚合量而不是逐行拼接：
    /// 30 万行拼成字符串本身就要几十 MB，而「行数 + Id 和 + 大小和 + ACTIVE 数」
    /// 已经足够抓住任何一次状态改写或行增删。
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
                CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// 真实库的 Hash 指纹：把每一行的「Id | Hash」拼起来算 SHA-256。
    ///
    /// 故意【不含 Status】—— 清理和恢复都会改状态，
    /// 把 Status 算进来会让「Hash 有没有被重算」这件事永远测不出来。
    /// </summary>
    private static string RealLibraryHashFingerprint(DatabaseService database, long libraryId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, COALESCE(FileHash, '-')
            FROM Files
            WHERE LibraryId = $libraryId
            ORDER BY Id;
            """;

        command.Parameters.AddWithValue("$libraryId", libraryId);

        var builder = new StringBuilder();

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            builder.Append(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture))
                   .Append('|')
                   .Append(reader.GetString(1))
                   .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static long CountActive(DatabaseService database, long libraryId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM Files WHERE LibraryId = $libraryId AND Status = 'ACTIVE';";
        command.Parameters.AddWithValue("$libraryId", libraryId);

        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static long CountActiveInLibrary(DatabaseService database, long libraryId)
        => CountActive(database, libraryId);

    /// <summary>
    /// 撤销服务【结构上】不可能重算 Hash：
    /// 它的构造函数里没有任何哈希能力。
    ///
    /// 这条比「跑一遍看看 Hash 变没变」更硬 ——
    /// 它证明的不是「这一次没算」，而是「根本没法算」。
    /// </summary>
    private static int CheckRestoreHasNoHashingDependency()
    {
        var parameterTypes = typeof(RestoreService)
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType.Name)
            .ToList();

        var hasHasher = parameterTypes.Any(name =>
            name.Contains("Hash", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine($"  恢复服务的构造参数：{string.Join("、", parameterTypes)}");

        return Check("恢复服务没有任何哈希依赖（结构上不可能重算 SHA-256）", !hasHasher);
    }

    /// <summary>
    /// 一次清理 + 一次撤销之后，Operations 里应该是：
    ///   N 行 MOVE_TO_RECYCLE_BIN + N 行 RESTORE，两个批次、两种类型。
    /// </summary>
    private static int CheckOperations(DatabaseService database, int expectedPerType)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT OperationType, COUNT(*), COUNT(DISTINCT BatchId)
            FROM Operations
            GROUP BY OperationType
            ORDER BY OperationType;
            """;

        var rows = new List<(string Type, long Count, long Batches)>();

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        Console.WriteLine("  操作日志：" + string.Join(
            "　",
            rows.Select(row => $"{row.Type} {row.Count:N0} 行 / {row.Batches:N0} 个批次")));

        var recycle = rows.SingleOrDefault(row => row.Type == OperationTypes.MoveToRecycleBin);
        var restore = rows.SingleOrDefault(row => row.Type == OperationTypes.Restore);

        var ok = rows.Count == 2
                 && recycle.Count == expectedPerType
                 && recycle.Batches == 1
                 && restore.Count == expectedPerType
                 && restore.Batches == 1;

        Console.WriteLine($"  {(ok ? "✓" : "✗")} 清理与撤销各写一个批次，行数都等于 {expectedPerType:N0}");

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
    /// 【为什么不能用 GC.GetAllocatedBytesForCurrentThread()】
    /// 被测的方法内部都是 <c>Task.Run(...)</c>，真正的分配发生在【线程池线程】上，
    /// 主线程只能看到 Task 对象那点开销 —— 实测会把「10000 个文件的恢复」
    /// 算成一个很小的数字。要量真实分配量就必须用进程级计数。
    ///
    /// <c>precise: true</c> 会强制一次 GC 来对齐计数，慢一些但准；
    /// 这里一档只量几次，可以接受。
    /// </summary>
    private static long AllocatedBytes() => GC.GetTotalAllocatedBytes(precise: true);

    /// <summary>
    /// 一个【真的会把文件搬进假回收站目录】的回收站实现。
    ///
    /// 撤销必须有东西可恢复，所以它不能只报成功：它要写 $I、把文件搬到 $R。
    /// $I 的字节由 <see cref="RecycleBinFixture.BuildMetadata"/> 生成 ——
    /// 那份实现是被本机真实 dump 逐字节钉死的。
    ///
    /// 所有搬动都发生在临时目录里，用户真实的回收站一个条目都不会多。
    /// </summary>
    private sealed class MovingRecycleBin(string binFolder) : IRecycleBinService
    {
        private int _counter;

        public int CallCount { get; private set; }

        /// <summary>为了绕开环境噪声而多试的次数（会被打印出来）。</summary>
        public int Retries { get; private set; }

        public int MetadataCount() => Directory.Exists(binFolder)
            ? Directory.GetFiles(binFolder, "$I*").Length
            : 0;

        public int DataCount() => Directory.Exists(binFolder)
            ? Directory.GetFiles(binFolder, "$R*").Length
            : 0;

        public RecycleBinResult SendToRecycleBin(string fullPath)
        {
            // 单次回收的耗时必须能被看见。
            //
            // 本机实测：安全软件会让个别 File.Move【卡 18~180 秒然后成功】——
            // 不报错、不失败，就是干等。不量出来的话，规模验证会表现得像「卡死了」，
            // 而真正的原因（环境）完全看不出来。超过 5 秒就立刻打一行。
            var watch = Stopwatch.StartNew();
            var result = Send(fullPath);
            watch.Stop();

            if (watch.Elapsed > Slowest)
            {
                Slowest = watch.Elapsed;
                SlowestPath = fullPath;
            }

            if (watch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Console.WriteLine(
                    $"    [环境卡顿] {Path.GetFileName(fullPath)} 用了 {watch.Elapsed.TotalSeconds:F1} 秒 → {(result.Succeeded ? "最终成功" : result.FailureMessage)}");
            }

            return result;
        }

        /// <summary>最慢的一次回收操作（用来如实汇报环境的影响）。</summary>
        public TimeSpan Slowest { get; private set; }

        /// <summary>最慢的那一次是哪个文件。</summary>
        public string? SlowestPath { get; private set; }

        private RecycleBinResult Send(string fullPath)
        {
            CallCount++;

            if (!File.Exists(fullPath))
            {
                return RecycleBinResult.Failure(RecycleFailureKind.FileNotFound, "文件不存在");
            }

            // $I 只写一次。重试只重试「搬文件」这一步 ——
            // 每重试一次就重写一个 $I 的话，会平白留下孤儿元数据，
            // 把「剩下的 $I 个数」这条断言弄脏。
            RecycleBinEntry entry;

            try
            {
                entry = RecycleBinFixture.WriteMetadataOnly(
                    binFolder,
                    fullPath,
                    new FileInfo(fullPath).Length,
                    DateTime.Now,
                    suffix: RecycleBinFixture.Suffix(_counter++));
            }
            catch (Exception exception)
            {
                return RecycleBinResult.FromException(exception);
            }

            for (var attempt = 0; ; attempt++)
            {
                var attemptWatch = Stopwatch.StartNew();

                try
                {
                    File.Move(fullPath, entry.DataPath);
                    Retries += attempt;
                    return RecycleBinResult.Success();
                }
                catch (Exception exception)
                {
                    attemptWatch.Stop();

                    var kind = RecycleBinResult.ClassifyException(exception);

                    // 只重试【秒回】的临时失败。见 FastFailureThreshold 上的实测说明。
                    if (attempt >= TransientRetryCount
                        || !IsTransient(kind)
                        || attemptWatch.Elapsed >= FastFailureThreshold)
                    {
                        Retries += attempt;
                        return RecycleBinResult.FromException(exception);
                    }

                    Thread.Sleep(TransientRetryDelay);
                }
            }
        }
    }

    /// <summary>
    /// 给基准用的搬运器：包一层 <see cref="RestoreFileMover"/>，只对临时性失败重试。
    ///
    /// 为什么不改产品里的 <see cref="RestoreFileMover"/>：
    /// 产品【就应该】在拒绝访问时报失败、保持状态不变、让用户再撤一次。
    /// 「失败要如实汇报」这条行为由单元测试守着，不该为了基准好跑就改掉。
    /// 要扛环境的是基准程序这一侧。
    /// </summary>
    private sealed class RetryingRestoreFileMover(RestoreFileMover inner) : IRestoreFileMover
    {
        /// <summary>为了绕开环境噪声而多试的次数（会被打印出来）。</summary>
        public int Retries { get; private set; }

        public RestoreMoveResult Move(string dataPath, string originalPath)
        {
            for (var attempt = 0; ; attempt++)
            {
                var attemptWatch = Stopwatch.StartNew();
                var result = inner.Move(dataPath, originalPath);
                attemptWatch.Stop();

                // 只重试【秒回】的临时失败，理由见 FastFailureThreshold。
                if (result.Succeeded
                    || attempt >= TransientRetryCount
                    || !IsTransient(result.FailureKind)
                    || attemptWatch.Elapsed >= FastFailureThreshold)
                {
                    Retries += attempt;
                    return result;
                }

                Thread.Sleep(TransientRetryDelay);
            }
        }
    }

    /// <summary>把「回收站目录在哪」固定成这一档的假目录。</summary>
    private sealed class FixedRecycleBinLocator(string binFolder) : IRecycleBinLocator
    {
        public string? TryGetRecycleBinFolder(string originalPath) => binFolder;
    }
}
