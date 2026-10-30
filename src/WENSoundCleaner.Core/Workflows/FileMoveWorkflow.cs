using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Core.Workflows;

/// <summary>
/// V1.6 Step 3：一次「安全文件移动」的完整链路。
///
/// ============================================================
/// 【它只补上链条的最后一步，一行移动逻辑都不重写】
/// ============================================================
/// 移动本身（12 条前置校验 → 文件系统搬运 → 后置条件复核 → 数据库同步）
/// 已经完整地实现在 <see cref="IFileMoveService"/> 里（V1.6 Step 2 交付）。
/// 本类【不重新实现】其中任何一条。
///
/// 它补的是需求 §三.2 那 8 步里的第 7 步：
///
///     搬完之后，对【源父目录 + 目标父目录】做一次局部扫描。
///
/// 为什么这一步不能省：移动写库之后，数据库里是
/// 「旧路径 MISSING + 新路径 ACTIVE」—— 而这句话是【移动代码自己说的】。
/// 局部扫描是唯一一个「重新读一遍磁盘」来印证它的动作。
/// 两个父目录之外，一个字节都不碰。
///
/// ============================================================
/// 【它为什么不在 Core/Files/ 目录下】
/// ============================================================
/// <c>Files/</c> 下有一条源码级护栏（见 <c>FileMoveServiceTests</c> 的
/// <c>FileMoveSource_NeverReachesForWholeTableOrHashingApis</c>）：移动的代码里
/// 不许出现 <c>IScanService</c> / <c>AudioScanService</c> / 整表查询。
/// 那条护栏是【故意】的 —— 它保证「移动一个文件」永远不会悄悄退化成一次全库操作。
/// 本类恰恰要调用扫描，所以它必须待在 <c>Files/</c> 之外。
///
/// ============================================================
/// 【闸门：工作流级独占（R1）】
/// ============================================================
/// V1.6 Step 3 时本类【不】自己拿 <see cref="Jobs.OperationGate"/>，理由是闸门不可重入：
/// 移动那一步由 <see cref="IFileMoveService"/> 自己拿（<c>ScopeFileMove</c>），
/// 扫描那一步由 <see cref="IScanService"/> 自己拿（<c>ScopeScan</c>），
/// 本类若再套一层，里面两个服务会当场拿不到锁、双双失败。
///
/// 代价是两步之间有一个【闸门空闲的窗口】：移动已结束、局部扫描还没开始。
/// 这期间别的任务可能把闸门拿走，让复核扫描失败（退化成「未能确认」）。
///
/// R1 把窗口彻底关掉：本类开一个【可嵌套作用域】（<see cref="Jobs.OperationGate.BeginNestedScope"/>）
/// 并拿走闸门，作用域内部那两个服务自己取的闸门会变成【嵌套获取】、照常成功。
/// 于是整个工作流（移动 + 局部扫描）自始至终独占闸门，
/// 别的操作（扫描 / Hash / 清理 / 合并 / 补读 / 空文件夹清理）在它跑完之前
/// 一律拿不到锁 —— 而且是在 Core 层被拒绝，不依赖界面把按钮变灰。
///
/// ⚠️ 拿不到锁时【一步都不走】，而且如实说「另一个任务正在进行中」，
///    绝不排队等、绝不谎报成功。
///
/// ============================================================
/// 【什么情况下【不】扫】
/// ============================================================
/// 只有「文件搬成功 + 数据库同步成功」才扫。另外三种一律不扫：
///   · 计划被拒 / 文件系统移动失败 —— 磁盘和数据库一个字节都没变，
///     这时候凭空扫一下只会让用户以为「刚才那下其实动了什么」；
///   · 文件搬成功但数据库同步失败 —— 见 <see cref="ExecuteAsync"/> 里的长注释：
///     自动扫会把「内容指纹」换成一次「看起来一致」。
/// </summary>
public sealed class FileMoveWorkflow
{
    private readonly IFileMoveService _move;
    private readonly IScanService _scanner;
    private readonly OperationGate _gate;
    private readonly IPlatformEventSink _events;
    private readonly FileAssetMapStore? _assetMap;

    /// <param name="move">移动服务（真正搬文件的那个）。</param>
    /// <param name="scanner">扫描服务（搬完之后复核两个父目录）。</param>
    /// <param name="gate">操作闸门（R1：整个工作流级独占）。</param>
    /// <param name="events">
    /// Platform 事件出口（可选）。不传 = <see cref="NullPlatformEventSink"/>，
    /// 行为与 V1.0.0 完全一致。
    /// </param>
    /// <param name="assetMap">
    /// 身份映射存储（可选）。传了它才会做「搬家后继承 Asset ID」这一步。
    ///
    /// ⚠️ 两个可选参数语义不同：
    ///    events 决定「要不要对外说」；
    ///    assetMap 决定「要不要保住身份」。
    ///
    /// ⚠️ 生产环境【永远】传它（见 AppServices），与是否接入 Platform 无关 ——
    ///    「同一个文件搬了家还是同一个资产」是 Cleaner 自己的数据要求，
    ///    不是 Platform 的附属概念。不传的只有那些根本不关心身份的单元测试。
    /// </param>
    public FileMoveWorkflow(
        IFileMoveService move,
        IScanService scanner,
        OperationGate gate,
        IPlatformEventSink? events = null,
        FileAssetMapStore? assetMap = null)
    {
        _move = move ?? throw new ArgumentNullException(nameof(move));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _events = events ?? NullPlatformEventSink.Instance;
        _assetMap = assetMap;
    }

    /// <summary>
    /// 只读地算一份移动计划（不碰磁盘、不碰数据库、不写库）。
    ///
    /// 直接转给 <see cref="IFileMoveService.BuildPlan"/>：
    /// 界面要在用户点确认【之前】就把「能不能搬、不能搬是为什么」摆出来。
    /// </summary>
    public FileMovePlan BuildPlan(FileMoveRequest request) => _move.BuildPlan(request);

    /// <summary>
    /// 执行一份计划，并在搬完之后对两个父目录做一次局部扫描。
    ///
    /// 本方法【不抛异常】：任何一步出问题都会变成一个带原因的
    /// <see cref="FileMoveWorkflowResult"/>。调用方（界面）只需要看 Outcome。
    /// </summary>
    public async Task<FileMoveWorkflowResult> ExecuteAsync(
        FileMovePlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // ---------- 0. 工作流级独占闸门（R1） ----------
        // 先开可嵌套作用域，再拿闸门：这样里面 FileMoveService / AudioScanService
        // 自己取的闸门都会变成嵌套获取，整个「移动 + 局部扫描」自始至终独占一把锁。
        using var nestedScope = _gate.BeginNestedScope();
        using var gateLease = _gate.TryEnter(OperationGate.ScopeFileMove);

        if (gateLease is null)
        {
            // 另一个任务（扫描 / Hash / 清理 / 合并 / 补读 / 空文件夹清理）正在跑。
            // 一步都不走：磁盘与数据库一个字节都没变，如实说出来。
            var busyMessage = FileMoveWorkflowMessages.AnotherTaskRunning(_gate.CurrentOperation);
            var rejected = FileMoveResult.Rejected(plan, FileMoveBlockReason.None, busyMessage);

            return FileMoveWorkflowResult.WithoutScan(rejected, busyMessage);
        }

        var move = await _move.ExecuteAsync(plan, cancellationToken).ConfigureAwait(false);

        // Platform 事件：把「这次移动到底发生了什么」如实说出去。
        // ⚠️ 它在任何早退之前执行 —— 被拒 / 失败也要让 Platform 知道这次操作的结果。
        ReportMove(move);

        // 只有【移动 + 数据库同步都成功】才往下走。
        //
        // ⚠️ 这里刻意用 Succeeded 而不是 FileWasMoved：
        //    「文件搬过去了但数据库没同步上」时【不能】自动扫那两个目录。
        //    原因是同步失败的三种情形我们分不清是哪一种 —— 如果是
        //    第①步（写新记录）失败，目标位置在库里根本没有记录，
        //    而局部扫描给新文件写库时会走 InsertNew，把 FileHash 写成 NULL
        //    （ScanWorkspace 的插入语句刻意不写 Hash）。
        //    那就等于用「丢掉这个文件的内容指纹」去换一次「看起来一致」。
        //    所以这一支只做两件事：如实报告 + 告诉用户该重新扫描。
        if (!move.Succeeded)
        {
            return FileMoveWorkflowResult.WithoutScan(move, move.Message);
        }

        if (move.SuggestedScanRoots.Count == 0)
        {
            // 理论上不会发生（两个父目录总是算得出来），但真发生了也必须说出来，
            // 而不是假装「已经校验过了」。
            return FileMoveWorkflowResult.WithoutScan(
                move,
                FileMoveWorkflowMessages.NoScanRoots);
        }

        ScanResult scan;

        try
        {
            scan = await _scanner.ScanAsync(
                new ScanRequest
                {
                    LibraryId = plan.LibraryId,
                    ScanRoots = move.SuggestedScanRoots,
                },
                progress: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // IScanService 的契约是「不抛异常」，这里是最后一道保险：
            // 校验这一步出任何意外，都不许把「文件其实已经搬成功了」这件事吞掉。
            return FileMoveWorkflowResult.WithoutScan(
                move,
                FileMoveWorkflowMessages.ScanThrew(exception.Message));
        }

        return FileMoveWorkflowResult.WithScan(move, scan);
    }

    /// <summary>
    /// 把一次移动的结果告诉 Platform（尽力而为，绝不抛）。
    ///
    /// ============================================================
    /// 【两个动作，顺序不能反】
    /// ============================================================
    ///   1. 身份继承：让目标位置的【新记录】沿用源记录的 Asset ID；
    ///   2. 发布位置变化：此时目标记录已经持有身份，事件里带的就是它。
    ///
    /// 反过来的话，事件里带的 targetFileId 在映射表里还是空的，
    /// 网关会以为「这是一个全新文件」，于是给它造一个新资产 ——
    /// 一次搬家就凭空多出一个 Asset ID，正是施工单第四节要禁止的事。
    ///
    /// ============================================================
    /// 【只在真的动过磁盘时发布】
    /// ============================================================
    /// 被拒 / 文件系统移动失败 ⇒ 磁盘上什么都没变，没有「位置变化」可报。
    /// 但只要有批次号，就仍然要报一次操作结果（失败也是一种结果）。
    /// </summary>
    private void ReportMove(FileMoveResult move)
    {
        if (move.FileWasMoved
            && move.SourceFileId is { } sourceFileId
            && move.TargetFileId is { } targetFileId)
        {
            if (_assetMap is not null)
            {
                // ① 身份继承：把源记录的身份搬到目标记录上。
                var inherited = _assetMap.ReassignMapping(sourceFileId, targetFileId);

                // ② 兜底：源记录本来就没有身份（例如它是升级前就存在的历史记录），
                //    或者目标位置【本来就】有一条别的记录带着身份（拒绝覆盖，见
                //    ReassignAssetMapping 的说明）。这两种情况下目标位置都可能没有身份，
                //    而「搬完之后这个文件没有身份」是不能接受的 —— 下一次上报就会被
                //    当成一个全新的资产。
                //    EnsureMapping 只在确实没有身份时才写，不会覆盖任何东西。
                if (!inherited)
                {
                    _assetMap.EnsureMapping(targetFileId);
                }
            }

            if (IsRename(move.SourcePath, move.TargetPath))
            {
                _events.PublishFileRenamed(targetFileId, move.SourcePath, move.TargetPath, move.BatchId);
            }
            else
            {
                _events.PublishFileMoved(targetFileId, move.SourcePath, move.TargetPath, move.BatchId);
            }
        }

        if (move.BatchId is { } batchId)
        {
            _events.PublishOperationOutcome(batchId, move.Succeeded, move.Message);
        }
    }

    /// <summary>
    /// 这次操作是「重命名」还是「搬家」—— 只看父目录有没有变。
    ///
    /// ⚠️ 两者在 Platform 1.0 上走的是同一个方法（<c>UpdateAssetLocation</c>），
    ///    分开只是为了让本地事件语义准确、日志可读。
    /// </summary>
    private static bool IsRename(string oldPath, string newPath) =>
        string.Equals(
            Path.GetDirectoryName(oldPath),
            Path.GetDirectoryName(newPath),
            StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一次移动工作流的结局。
///
/// ⚠️ 它比 <see cref="FileMoveOutcomeKind"/> 多了一层：移动成功之后，
///    局部扫描有没有把「磁盘确实是这个样子」这件事确认下来。
/// </summary>
public enum FileMoveWorkflowOutcome
{
    /// <summary>文件已到新位置、数据库已同步、局部扫描完整确认。这是唯一可以说「搬好了」的结局。</summary>
    Moved = 0,

    /// <summary>
    /// 文件已到新位置、数据库已同步，但局部扫描没能完整确认
    /// （有目录读不到 / 被取消 / 闸门被别的任务占着）。
    /// 不是损坏，是「还没被独立印证」—— 必须如实说出来。
    /// </summary>
    MovedNotConfirmed,

    /// <summary>
    /// 文件已到新位置，但数据库同步失败 ⇒ 明确的不一致，需要重新扫描校正。
    /// 【绝不】自动把文件搬回去。
    /// </summary>
    MovedNotSynced,

    /// <summary>计划阶段就被拒绝：磁盘与数据库都没动。</summary>
    Rejected,

    /// <summary>文件系统移动失败：磁盘与数据库都没动。</summary>
    Failed,
}

/// <summary>移动工作流对用户说的话。集中放在这里，测试直接引用常量，不写裸字符串。</summary>
public static class FileMoveWorkflowMessages
{
    /// <summary>源与目标的父目录都没能算出来（正常不会发生）。</summary>
    public const string NoScanRoots =
        "文件已经移动到新位置，但没能算出需要复核的目录，因此没有执行移动后校验。";

    /// <summary>
    /// 闸门被别的任务占着，工作流一步都没走（R1）。
    ///
    /// <paramref name="currentOperation"/> 是此刻握着闸门的那个操作的名字，
    /// 没有则为 null —— 不参与任何判断，只用于拼给用户看的提示。
    /// </summary>
    public static string AnotherTaskRunning(string? currentOperation) =>
        $"另一个任务正在进行中（{currentOperation}），本次移动没有开始，"
        + "磁盘和数据库都没有被改动。";

    /// <summary>移动成功、数据库也同步了，但移动后校验没能完整确认。</summary>
    public const string MovedButNotConfirmed =
        "文件已经移动到新位置，数据库也已同步。但移动后的复核扫描没能完整确认"
        + "（可能有目录读不到，或另一个任务正在占用）。建议稍后重新扫描一次。";

    /// <summary>移动成功、数据库也同步了，局部扫描完整通过。</summary>
    public const string MovedAndConfirmed =
        "文件已经移动到新位置，数据库已同步，移动后的复核扫描已完整确认。";

    /// <summary>文件搬过去了，但数据库没同步上。</summary>
    public const string MovedButNotSynced =
        "文件已经在磁盘上移动到新位置，但数据库同步失败。"
        + "文件系统与数据库暂时不一致，请重新扫描以校正；"
        + "本程序不会为了迁就数据库而把文件搬回去。";

    /// <summary>移动后校验抛异常时的说明。</summary>
    public static string ScanThrew(string message) =>
        $"文件已经移动到新位置，数据库也已同步，但移动后的复核扫描没能执行：{message}";

    /// <summary>局部扫描被取消时的说明。</summary>
    public const string ScanCancelled =
        "文件已经移动到新位置，数据库也已同步，但移动后的复核扫描被取消，未能完整确认。";
}

/// <summary>
/// 一次移动工作流的完整结果。
///
/// 它把三件事一起交给界面，一件都不许省：
///   1. <see cref="Move"/>      —— 移动那一步到底发生了什么（含拒绝 / 失败的原因）；
///   2. <see cref="LocalScan"/> —— 移动后那次局部扫描的结果（没跑就是 null）；
///   3. <see cref="Outcome"/>   —— 把上面两件事合成一句「现在到底能不能说成功」。
/// </summary>
public sealed record FileMoveWorkflowResult
{
    private FileMoveWorkflowResult(
        FileMoveWorkflowOutcome outcome,
        string message,
        FileMoveResult move,
        ScanResult? localScan,
        string? localScanSkippedReason)
    {
        Outcome = outcome;
        Message = message;
        Move = move;
        LocalScan = localScan;
        LocalScanSkippedReason = localScanSkippedReason;
    }

    /// <summary>结局。</summary>
    public FileMoveWorkflowOutcome Outcome { get; }

    /// <summary>给用户看的一句话。</summary>
    public string Message { get; }

    /// <summary>移动那一步的结果（一定不为 null）。</summary>
    public FileMoveResult Move { get; }

    /// <summary>移动后那次局部扫描的结果。没跑就是 null。</summary>
    public ScanResult? LocalScan { get; }

    /// <summary>局部扫描没跑 / 没跑完时，为什么。</summary>
    public string? LocalScanSkippedReason { get; }

    /// <summary>文件在磁盘上到底动了没有（被拒 / 失败时为 false）。</summary>
    public bool FileWasMoved => Move.FileWasMoved;

    /// <summary>
    /// 数据库此刻是否可信。
    ///
    /// ⚠️ 它【不等于】<see cref="Outcome"/>：一次「搬好了但复核没跑完」的移动，
    ///    数据库是同步的（写入那三步都成功了），只是「还没被独立印证」。
    ///    把这两件事混成一个布尔值，界面就没法把「不一致」和「未确认」分开说。
    /// </summary>
    public bool DatabaseIsSynced => Move.Succeeded;

    /// <summary>只有「搬好 + 数据库同步 + 复核完整通过」才叫成功。</summary>
    public bool Succeeded => Outcome == FileMoveWorkflowOutcome.Moved;

    /// <summary>没跑局部扫描（或跑了但没跑完）时，需要界面提示的那句话。</summary>
    public string? UnconfirmedReason => Outcome switch
    {
        FileMoveWorkflowOutcome.MovedNotSynced => Message,
        FileMoveWorkflowOutcome.MovedNotConfirmed => LocalScanSkippedReason
            ?? LocalScan?.MissingCheckSkippedReason
            ?? FileMoveWorkflowMessages.MovedButNotConfirmed,
        _ => null,
    };

    /// <summary>
    /// 没跑局部扫描时的结局。
    ///
    /// 三种情形都在这里落定，而且【分开说】：
    ///   · 计划被拒 / 移动失败 ⇒ Rejected / Failed（磁盘与数据库都没动）；
    ///   · 搬好了但数据库没同步 ⇒ MovedNotSynced（明确的不一致，不是成功）；
    ///   · 搬好了、同步了，但两个父目录没算出来 ⇒ MovedNotConfirmed。
    /// </summary>
    internal static FileMoveWorkflowResult WithoutScan(FileMoveResult move, string message)
    {
        var outcome = move.Outcome switch
        {
            FileMoveOutcomeKind.Rejected => FileMoveWorkflowOutcome.Rejected,
            FileMoveOutcomeKind.Failed => FileMoveWorkflowOutcome.Failed,
            FileMoveOutcomeKind.MovedButNotSynced => FileMoveWorkflowOutcome.MovedNotSynced,
            _ => FileMoveWorkflowOutcome.MovedNotConfirmed,
        };

        var text = outcome == FileMoveWorkflowOutcome.MovedNotSynced
            ? FileMoveWorkflowMessages.MovedButNotSynced
            : message;

        return new FileMoveWorkflowResult(outcome, text, move, null, message);
    }

    /// <summary>局部扫描跑过了。由它决定是「完整确认」还是「未能确认」。</summary>
    internal static FileMoveWorkflowResult WithScan(FileMoveResult move, ScanResult scan)
    {
        // ⚠️ 判据只用 ScanResult 自己给出的两个性质，不在这里重新推一遍：
        //    IsFullyConfirmed = 完成 && 零错误 && 真的做过缺失标记。
        //    需求 §三.3 要的正是「仅当扫描结果完整且可确认时才允许缺失状态更新」——
        //    而「有没有做缺失标记」这件事，只有扫描自己知道。
        if (scan.IsFullyConfirmed)
        {
            return new FileMoveWorkflowResult(
                FileMoveWorkflowOutcome.Moved,
                FileMoveWorkflowMessages.MovedAndConfirmed,
                move,
                scan,
                null);
        }

        var reason = scan.Status == JobStatus.Cancelled
            ? FileMoveWorkflowMessages.ScanCancelled
            : scan.MissingCheckSkippedReason ?? FileMoveWorkflowMessages.MovedButNotConfirmed;

        return new FileMoveWorkflowResult(
            FileMoveWorkflowOutcome.MovedNotConfirmed,
            reason,
            move,
            scan,
            reason);
    }
}
