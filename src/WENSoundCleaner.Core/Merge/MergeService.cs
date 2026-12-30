using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.Core.Merge;

/// <summary>
/// 一次合并的请求参数。
///
/// ============================================================
/// 【这里为什么没有「每个冲突怎么办」】
/// ============================================================
/// 本层是【音效包级】的：它回答的是「这两个音效包是什么关系、要不要并成一个」。
/// 「某一个同名文件该留哪一份」是【文件级】的问题，属于「精确重复」那一层。
///
/// 所以这个请求里【根本不存在】让调用方逐条回答文件级问题的字段 ——
/// 调用方没有机会把那一层的问题塞进来。
/// </summary>
/// <param name="PackagePathA">A 包路径。</param>
/// <param name="PackagePathB">B 包路径。</param>
/// <param name="Direction">合并方向（决定谁是源、谁是目标）。</param>
/// <param name="DeleteSourceAfterMerge">
/// 合并成功【并且核对通过、而且没有内容冲突】之后，是否删除源音效包。默认 false。
/// </param>
public sealed record MergeRequest(
    string PackagePathA,
    string PackagePathB,
    MergeDirection Direction,
    bool DeleteSourceAfterMerge)
{
    /// <summary>源包路径（A → B 时是 A）。</summary>
    public string SourcePackagePath =>
        Direction == MergeDirection.AtoB ? PackagePathA : PackagePathB;

    /// <summary>目标包路径（A → B 时是 B）。</summary>
    public string TargetPackagePath =>
        Direction == MergeDirection.AtoB ? PackagePathB : PackagePathA;
}

/// <summary>
/// 合并两个音效包 —— 纯【音效包级】操作。
///
/// ============================================================
/// 【它只做四件事，而且顺序不能变】
/// ============================================================
///   1. 算计划（只读，不碰任何文件）；
///   2. 把源包独有的文件复制过去（同名的、内容相同的、冲突的，一律不动）；
///   3. 逐个核对目标文件真的在磁盘上、大小对得上；
///   4. 只有前三步都干净、并且目标包确实已经包含源包全部内容，才允许删除源包（走回收站）。
///
/// ============================================================
/// 【三条绝不妥协的规矩】
/// ============================================================
///   · 绝不覆盖：目标位置已经有文件时，复制【一定失败】。
///     本层没有任何「用源那一份替换目标那一份」的动作
///     （见 <see cref="MergeAction"/>）—— 它没有资格替用户决定
///     「目标包里那个同名文件可以扔掉」。
///   · 绝不永久删除：源包走的是既有的整包回收站流程。
///   · 合并失败 / 有冲突时【一个字节都不删】：只要目标包还没有完整包含源包的内容，
///     就绝不碰源包 —— 合并没做干净还把源删掉，等于把用户的东西弄丢。
/// </summary>
public interface IMergeService
{
    /// <summary>
    /// 算一份合并计划给预览窗口看。纯只读：不复制、不删除、不写数据库。
    /// </summary>
    Task<MergePlan> BuildPlanAsync(MergeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行合并。
    ///
    /// 执行的是【传进来的这份计划】，而且每一条在执行前都会按当下的
    /// 磁盘与数据库状态重新校验一遍 —— 绝不拿用户点按钮那一刻的快照去动文件。
    /// 不抛异常：所有失败都在返回值的 <see cref="MergeResult.Items"/> 里。
    /// </summary>
    Task<MergeResult> ExecuteAsync(
        MergePlan plan,
        IProgress<MergeProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IMergeService"/> 的实现。
/// </summary>
public sealed class MergeService : IMergeService
{
    /// <summary>默认每批提交多少个条目。</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>每批最少 / 最多多少个条目。</summary>
    public const int MinBatchSize = 1;

    /// <summary>每批最多多少个条目。</summary>
    public const int MaxBatchSize = 1000;

    private readonly DatabaseService _database;
    private readonly IMergeFileCopier _copier;
    private readonly IPackageCleanupService _packageCleanup;
    private readonly OperationGate _gate;

    private int _batchSize = DefaultBatchSize;

    /// <param name="database">数据库服务。</param>
    /// <param name="copier">复制文件的能力。</param>
    /// <param name="packageCleanup">整包删除（复用既有机制，不另写一套删除）。</param>
    /// <param name="gate">
    /// 操作闸门（R1）：合并会复制文件 + 删源包 + 写库，绝不能和扫描 / 移动 /
    /// Hash / 清理 / 补读 / 空文件夹清理同时跑。
    ///
    /// ⚠️ 【不给默认值】：谁忘了把它传进来，谁就没有互斥保护。
    /// </param>
    public MergeService(
        DatabaseService database,
        IMergeFileCopier copier,
        IPackageCleanupService packageCleanup,
        OperationGate gate)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(copier);
        ArgumentNullException.ThrowIfNull(packageCleanup);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _copier = copier;
        _packageCleanup = packageCleanup;
        _gate = gate;
    }

    /// <summary>进度上报的最小间隔。</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>每批提交多少个条目。</summary>
    public int BatchSize
    {
        get => _batchSize;
        set => _batchSize = Math.Clamp(value, MinBatchSize, MaxBatchSize);
    }

    // ================================================================
    // 算计划
    // ================================================================

    /// <inheritdoc />
    public Task<MergePlan> BuildPlanAsync(
        MergeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(() => BuildPlan(request), CancellationToken.None);
    }

    private MergePlan BuildPlan(MergeRequest request)
    {
        var pathA = PathHelper.Normalize(request.PackagePathA);
        var pathB = PathHelper.Normalize(request.PackagePathB);

        var comparison = _database.GetFolderComparison(pathA, pathB);

        var sourceIsA = request.Direction == MergeDirection.AtoB;

        var items = new List<MergePlanItem>();

        // ---------- 1. 内容相同的：跳过（不需要复制） ----------
        foreach (var entry in comparison.IdenticalEntries)
        {
            var source = sourceIsA ? entry.A : entry.B;

            if (source is null)
            {
                continue;
            }

            items.Add(new MergePlanItem(
                MergeItemReason.Identical,
                MergeAction.Skip,
                source.RelativePath,
                source,
                ExistingTarget: null));
        }

        // ---------- 2. 只有源包才有的：复制 ----------
        var sourceOnly = sourceIsA ? comparison.OnlyInAEntries : comparison.OnlyInBEntries;

        foreach (var entry in sourceOnly)
        {
            var source = sourceIsA ? entry.A : entry.B;

            if (source is null)
            {
                continue;
            }

            items.Add(new MergePlanItem(
                MergeItemReason.OnlyInSource,
                MergeAction.Copy,
                source.RelativePath,
                source,
                ExistingTarget: null));
        }

        // ---------- 3. 冲突：只标记，不动 ----------
        // 同名但内容不同。目标包里那一份保持原样，源包里的那一份也不会被复制过去 ——
        // 本层不替用户决定留哪一份（那是「精确重复」那一层的职责）。
        // 这里把它记进计划，是为了让用户看得见「还有 N 个文件目标包里没有对应物」，
        // 并且让【删除源包】这个动作被拦住（见 MergePlan.CanDeleteSource）。
        foreach (var entry in comparison.ConflictEntries)
        {
            var source = sourceIsA ? entry.A : entry.B;
            var target = sourceIsA ? entry.B : entry.A;

            if (source is null || target is null)
            {
                continue;
            }

            items.Add(new MergePlanItem(
                MergeItemReason.Conflict,
                MergeAction.Skip,
                source.RelativePath,
                source,
                ExistingTarget: target));
        }

        return new MergePlan(
            pathA,
            pathB,
            request.Direction,
            items,
            TargetOnlyCount: sourceIsA ? comparison.OnlyInBCount : comparison.OnlyInACount,
            request.DeleteSourceAfterMerge);
    }

    // ================================================================
    // 执行
    // ================================================================

    /// <inheritdoc />
    public async Task<MergeResult> ExecuteAsync(
        MergePlan plan,
        IProgress<MergeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // ---------- 操作闸门（R1） ----------
        // 使用可嵌套作用域：合并内部会调用 PackageCleanupService（它自己也取闸门）。
        using var nested = _gate.BeginNestedScope();
        using var gateLease = _gate.TryEnter(OperationGate.ScopeMerge);

        if (gateLease is null)
        {
            return MergeResult.Rejected(
                BatchId.New(),
                $"另一个文件操作正在进行中（{_gate.CurrentOperation}），"
                + "本次合并未开始，磁盘和数据库都没有被改动。");
        }

        // 故意传 CancellationToken.None：取消由我们自己在循环里处理，
        // 这样调用方一定拿得到那份【部分结果】，而不是一个 Canceled 异常。
        var core = await Task
            .Run(() => ExecuteCore(plan, progress, cancellationToken), CancellationToken.None)
            .ConfigureAwait(false);

        // ---------- 删除源包：三道闸门都过了才允许 ----------
        var blocker = SourceDeletionBlocker(plan, core);

        if (blocker is not null)
        {
            return Build(core, sourceDeleted: false, sourceDeleteResult: null, blocker);
        }

        var cleanup = await _packageCleanup
            .ExecuteAsync(
                new PackageCleanupRequest(
                    Packages:
                    [
                        new PackageCleanupItem(
                            PackagePath: plan.SourcePackagePath,
                            Name: plan.SourceName,
                            FileCount: 0,
                            TotalSize: 0),
                    ],
                    ProtectedRoots: [.. _database.GetLibraries().Select(library => library.RootPath)]),
                progress: null,
                cancellationToken: CancellationToken.None)
            .ConfigureAwait(false);

        var deleted = cleanup.DeletedPackages > 0;

        return Build(
            core,
            deleted,
            cleanup,
            deleted
                ? $"源音效包「{plan.SourceName}」已按既有流程移入回收站（批次 {Shorten(cleanup.BatchId)}）。"
                : $"源音效包没有删除：{FirstReason(cleanup)}");
    }

    /// <summary>
    /// 判断「能不能删源音效包」。返回 null 表示三道闸门都过了，可以删；
    /// 否则返回一句【可以直接显示给用户的原因】。
    ///
    /// ============================================================
    /// 【顺序就是重要性顺序】
    /// ============================================================
    ///   1. 用户压根没勾「合并后删除源音效包」—— 那就什么都不用说；
    ///   2. 合并被取消 —— 半途而废，绝不删；
    ///   3. 核对没过 —— 「报告说复制成功、其实没写下去」是最坏的一种谎，
    ///      这时候删源包等于把用户的东西弄丢；
    ///   4. 还有内容冲突 —— 目标包里没有源包那些文件的对应物，
    ///      删源包会连它们一起丢掉（判据是「目标包是否已包含源包全部内容」，
    ///      而不是「用户勾没勾」）。
    ///
    /// ⚠️ 第 4 条和第 1 条是两回事：即使勾了框，只要有冲突就仍然不删。
    /// </summary>
    private static string? SourceDeletionBlocker(MergePlan plan, CoreRun core)
    {
        if (!plan.DeleteSourceAfterMerge)
        {
            return "你选择了保留源音效包，没有删除它。";
        }

        if (core.Run.Cancelled)
        {
            return "合并被取消，没有删除源音效包。";
        }

        if (!core.Verification.Passed)
        {
            return "核对没有通过，没有删除源音效包。";
        }

        if (plan.ConflictCount > 0)
        {
            return $"还有 {plan.ConflictCount:N0} 个同名但内容不同的文件 —— 合并之后目标音效包里是它自己那一份，"
                + "源音效包里的那一份在目标包里没有对应，删掉源包会连它们一起丢掉。"
                + "所以没有删除源音效包。";
        }

        return null;
    }

    private static MergeResult Build(
        CoreRun core,
        bool sourceDeleted,
        PackageCleanupResult? sourceDeleteResult,
        string sourceDeletionNote) =>
        new(
            core.Run.BatchId,
            core.Results,
            core.Run.Cancelled,
            core.Verification.Passed,
            core.Verification.Note,
            core.RegisteredCount,
            sourceDeleted,
            sourceDeletionNote,
            sourceDeleteResult);

    private static string FirstReason(PackageCleanupResult cleanup)
    {
        foreach (var item in cleanup.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.Reason))
            {
                return item.Reason;
            }
        }

        return "没有删除任何东西。";
    }

    private CoreRun ExecuteCore(
        MergePlan plan,
        IProgress<MergeProgress>? progress,
        CancellationToken cancellationToken)
    {
        var run = new Run
        {
            BatchId = BatchId.New(),
            Cancellation = cancellationToken,
            Total = plan.Items.Count,
            Progress = progress,
            ProgressInterval = ProgressInterval,
        };

        var results = new List<MergeItemResult>(plan.Items.Count);
        var registered = 0;

        run.Report(force: true);

        var index = 0;

        while (index < plan.Items.Count)
        {
            if (run.Cancellation.IsCancellationRequested)
            {
                run.Cancelled = true;
                break;
            }

            var count = Math.Min(_batchSize, plan.Items.Count - index);
            var done = 0;

            using (_database.BeginBatch())
            {
                for (var offset = 0; offset < count; offset++)
                {
                    if (run.Cancellation.IsCancellationRequested)
                    {
                        run.Cancelled = true;
                        break;
                    }

                    var outcome = ProcessItem(run, plan, plan.Items[index + offset]);

                    results.Add(outcome.Result);
                    run.Processed++;

                    if (outcome.Registered)
                    {
                        registered++;
                    }

                    done++;
                }
            }

            index += done;
            run.Report(force: false);
        }

        run.Report(force: true);

        return new CoreRun(run, results, registered, Verify(plan, results));
    }

    /// <summary>
    /// 处理一条计划。
    ///
    /// ⚠️ 顺序不能变：先重新校验（源文件还在不在、大小对不对），
    /// 再动文件，最后按【真实结果】写库。
    /// 和 Stage 7 的重复清理、Stage 9 的整包删除是同一套规矩。
    /// </summary>
    private ItemOutcome ProcessItem(Run run, MergePlan plan, MergePlanItem item)
    {
        var sourcePath = item.Source.FullPath;
        var targetPath = PathHelper.CombineRelative(plan.TargetPackagePath, item.RelativePath);

        run.CurrentPath = sourcePath;

        // ---------- 1. 不需要动文件的，直接给结论 ----------
        if (item.Action == MergeAction.Skip)
        {
            run.Skipped++;

            return ItemOutcome.Skipped(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Skipped, item.Source.FileSize,
                    item.Reason == MergeItemReason.Identical
                        ? "两边内容相同，不需要复制。"
                        : "同名但内容不同：目标音效包里那一份保持原样，这一份也没有被复制过去。"
                          + "要不要留哪一份属于「精确重复」那一层的事，这里不动它。"));
        }

        // ---------- 2. 源文件还在不在 ----------
        if (!File.Exists(sourcePath))
        {
            run.Failed++;
            return ItemOutcome.Failed(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Failed, 0,
                    "源文件在磁盘上已经不存在，没有复制。"));
        }

        long actualSize;

        try
        {
            actualSize = new FileInfo(sourcePath).Length;
        }
        catch (Exception exception)
        {
            run.Failed++;
            return ItemOutcome.Failed(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Failed, 0,
                    MergeFileCopier.Describe(exception)));
        }

        // ---------- 3. 源文件在扫描之后有没有被改过 ----------
        if (actualSize != item.Source.FileSize)
        {
            run.Skipped++;
            return ItemOutcome.Skipped(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Skipped, actualSize,
                    "源文件在扫描之后已经变化（大小对不上），没有复制。请重新扫描后再合并。"));
        }

        // ---------- 4. 真正的动作：复制（绝不覆盖） ----------
        var copy = _copier.Copy(sourcePath, targetPath);

        if (!copy.Succeeded)
        {
            run.Failed++;
            return ItemOutcome.Failed(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Failed, 0,
                    copy.FailureMessage!));
        }

        // ---------- 5. 后置条件：目标文件真的在了吗 ----------
        if (!File.Exists(targetPath))
        {
            run.Failed++;
            return ItemOutcome.Failed(
                new MergeItemResult(sourcePath, targetPath, MergeOutcome.Failed, 0,
                    "复制之后目标文件仍然不在磁盘上。"));
        }

        // ---------- 6. 登记进数据库 ----------
        var registered = Register(plan, item, targetPath, copy.BytesCopied);

        run.Copied++;

        return new ItemOutcome(
            new MergeItemResult(sourcePath, targetPath, MergeOutcome.Copied, copy.BytesCopied, "复制成功。"),
            registered);
    }

    /// <summary>
    /// 把复制过去的文件登记进数据库。
    ///
    /// ⚠️ 登记失败【不算】合并失败：文件已经在磁盘上了，
    /// 说成失败会让用户以为要重来一遍。这里如实返回 false，
    /// 由结果里的「已登记 N 个」体现出来。
    /// </summary>
    private bool Register(MergePlan plan, MergePlanItem item, string targetPath, long size)
    {
        var library = _database.FindLibraryContaining(targetPath);

        if (library is null)
        {
            // 目标包不在任何已注册的音频库下面 —— 不登记，但也不假装登记了。
            return false;
        }

        DateTime modified;

        try
        {
            modified = new FileInfo(targetPath).LastWriteTime;
        }
        catch (Exception)
        {
            modified = DateTime.Now;
        }

        _database.UpsertMergedFile(
            libraryId: library.Id,
            fullPath: targetPath,
            filename: Path.GetFileName(targetPath),
            fileSize: size,
            modifiedTime: modified,
            fileHash: item.Source.FileHash,
            attributes: item.Source.Attributes);

        return true;
    }

    // ================================================================
    // 核对（需求 §六：验证复制结果 → 确认目标文件存在 → 再进入删除阶段）
    // ================================================================

    /// <summary>
    /// 逐个核对：计划里说要写的每一个文件，现在是不是真的在磁盘上、大小对不对。
    ///
    /// ⚠️ 这是删除源包之前的【最后一道闸门】。它只信磁盘，不信我们自己的返回值 ——
    /// 「报告说复制成功、其实没写下去」是最坏的一种谎。
    /// </summary>
    private static Verification Verify(MergePlan plan, IReadOnlyList<MergeItemResult> results)
    {
        var expected = 0;

        foreach (var item in plan.Items)
        {
            if (item.WritesFile)
            {
                expected++;
            }
        }

        var verified = 0;
        var problems = new List<string>();

        foreach (var result in results)
        {
            if (result.Outcome != MergeOutcome.Copied)
            {
                continue;
            }

            try
            {
                var info = new FileInfo(result.TargetPath);

                if (info.Exists && info.Length == result.FileSize)
                {
                    verified++;
                    continue;
                }
            }
            catch (Exception exception)
            {
                problems.Add(MergeFileCopier.Describe(exception));
                continue;
            }

            problems.Add($"目标文件核对不通过：{result.TargetPath}");
        }

        var failed = 0;

        foreach (var result in results)
        {
            if (result.Outcome == MergeOutcome.Failed)
            {
                failed++;
            }
        }

        if (expected == 0)
        {
            return new Verification(true, "没有任何文件需要复制，目标音效包本来就包含源音效包的全部内容。");
        }

        if (failed > 0)
        {
            return new Verification(
                false,
                $"有 {failed:N0} 个文件没有复制成功，所以没有删除源音效包。");
        }

        if (verified != expected)
        {
            var detail = problems.Count > 0 ? $"（{problems[0]}）" : string.Empty;

            return new Verification(
                false,
                $"核对不通过：计划要写 {expected:N0} 个文件，只确认了 {verified:N0} 个{detail}。"
                + "没有删除源音效包。");
        }

        return new Verification(
            true,
            $"已逐个核对：{verified:N0} 个文件都真的在目标音效包里，大小也对得上。");
    }

    private static string Shorten(string batchId) =>
        string.IsNullOrEmpty(batchId) ? "—" : batchId.Length <= 8 ? batchId : batchId[..8];

    // ================================================================
    // 内部类型
    // ================================================================

    /// <summary>一条计划的处理结果 + 它有没有被登记进数据库。</summary>
    private readonly record struct ItemOutcome(MergeItemResult Result, bool Registered)
    {
        public static ItemOutcome Skipped(MergeItemResult result) => new(result, false);

        public static ItemOutcome Failed(MergeItemResult result) => new(result, false);
    }

    /// <summary>核对结论。</summary>
    private readonly record struct Verification(bool Passed, string Note);

    /// <summary>执行阶段的所有产出。</summary>
    private sealed record CoreRun(
        Run Run,
        IReadOnlyList<MergeItemResult> Results,
        int RegisteredCount,
        Verification Verification);

    /// <summary>一次运行的累计状态。只在单个后台线程上跑，不需要加锁。</summary>
    private sealed class Run
    {
        public string BatchId { get; init; } = string.Empty;

        public CancellationToken Cancellation { get; init; }

        public bool Cancelled { get; set; }

        public int Total { get; init; }

        public int Processed { get; set; }

        public int Copied { get; set; }

        public int Skipped { get; set; }

        public int Failed { get; set; }

        public string? CurrentPath { get; set; }

        public IProgress<MergeProgress>? Progress { get; init; }

        public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);

        private DateTime _lastReportUtc = DateTime.MinValue;

        /// <summary>节流上报进度，最后一次用 force = true 保证界面拿到终态。</summary>
        public void Report(bool force)
        {
            if (Progress is null)
            {
                return;
            }

            if (!force)
            {
                var now = DateTime.UtcNow;

                if (now - _lastReportUtc < ProgressInterval)
                {
                    return;
                }

                _lastReportUtc = now;
            }

            Progress.Report(new MergeProgress(Processed, Total, Copied, Skipped, Failed, CurrentPath));
        }
    }
}
