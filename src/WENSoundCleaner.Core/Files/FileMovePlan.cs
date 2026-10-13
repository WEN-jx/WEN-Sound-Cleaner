using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Files;

/// <summary>
/// 一份「把某个文件搬到某个位置」的计划。
///
/// ============================================================
/// 【为什么计划和执行要分开，而不是一个 ExecuteAsync(request) 搞定】
/// ============================================================
/// 因为「能不能搬」和「真的搬」之间隔着用户的一次确认。
/// 界面需要在用户点按钮【之前】就把结论摆出来：
///   「这个文件在磁盘上变了，得重新扫一遍」/「目标已经有同名文件了」/
///   「这两个位置不在同一个盘上」。
/// 这些结论全部来自【只读】检查，所以 <see cref="FileMoveService.BuildPlan"/>
/// 可以放心地在任何线程、任何时刻反复调用 —— 它不会碰任何文件、不会写数据库。
///
/// ⚠️ 但计划是【一份快照】，不是许可。真正执行时每一条都会被重新校验一遍
/// （见 <c>FileMoveService.ExecuteAsync</c>）——
/// 从用户看到计划到用户点下按钮，中间可能过了几分钟，磁盘和数据库都可能变了。
/// 拿一份旧快照去动用户的文件，是这一层最不能犯的错。
/// </summary>
public sealed class FileMovePlan
{
    private FileMovePlan(
        bool canExecute,
        FileMoveBlockReason blockReason,
        string? blockMessage,
        long libraryId,
        string sourcePath,
        string targetPath,
        FileModel? source,
        LibraryModel? targetLibrary)
    {
        CanExecute = canExecute;
        BlockReason = blockReason;
        BlockMessage = blockMessage;
        LibraryId = libraryId;
        SourcePath = sourcePath;
        TargetPath = targetPath;
        Source = source;
        TargetLibrary = targetLibrary;
    }

    /// <summary>这份计划能不能执行。</summary>
    public bool CanExecute { get; }

    /// <summary>不能执行的原因（可以执行时是 <see cref="FileMoveBlockReason.None"/>）。</summary>
    public FileMoveBlockReason BlockReason { get; }

    /// <summary>不能执行时给用户看的一句话。</summary>
    public string? BlockMessage { get; }

    /// <summary>所属音频库。</summary>
    public long LibraryId { get; }

    /// <summary>规范化之后的源路径。</summary>
    public string SourcePath { get; }

    /// <summary>规范化之后的目标路径。</summary>
    public string TargetPath { get; }

    /// <summary>源文件在数据库里的那一条记录（不能执行时可能是 null）。</summary>
    public FileModel? Source { get; }

    /// <summary>目标所属的音频库。</summary>
    public LibraryModel? TargetLibrary { get; }

    /// <summary>可以执行。</summary>
    public static FileMovePlan Ready(
        long libraryId,
        string sourcePath,
        string targetPath,
        FileModel source,
        LibraryModel targetLibrary)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(targetLibrary);

        return new FileMovePlan(
            canExecute: true,
            FileMoveBlockReason.None,
            blockMessage: null,
            libraryId,
            sourcePath,
            targetPath,
            source,
            targetLibrary);
    }

    /// <summary>不能执行。</summary>
    public static FileMovePlan Blocked(
        long libraryId,
        string sourcePath,
        string targetPath,
        FileMoveBlockReason reason,
        string message,
        FileModel? source = null,
        LibraryModel? targetLibrary = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        return new FileMovePlan(
            canExecute: false,
            reason,
            message,
            libraryId,
            sourcePath,
            targetPath,
            source,
            targetLibrary);
    }
}

/// <summary>
/// 一次移动的最终结果。
///
/// ⚠️ <see cref="Succeeded"/> 只有在 <see cref="FileMoveOutcomeKind.Moved"/> 时才为真 ——
/// 也就是「文件系统移动成功 + 源/目标验证成功 + 数据库同步成功」三者齐全
/// （需求 §十一）。失败时【绝不】写一条成功的 MOVE_FILE 操作日志。
/// </summary>
public sealed class FileMoveResult
{
    /// <summary>最终结局。</summary>
    public FileMoveOutcomeKind Outcome { get; init; }

    /// <summary>被拒绝时，是哪一条规则拦下的。</summary>
    public FileMoveBlockReason BlockReason { get; init; }

    /// <summary>给用户看的一句话。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>规范化之后的源路径。</summary>
    public string SourcePath { get; init; } = string.Empty;

    /// <summary>规范化之后的目标路径。</summary>
    public string TargetPath { get; init; } = string.Empty;

    /// <summary>源文件原来的记录 Id（旧记录被标成 MISSING，但【没有被删掉】）。</summary>
    public long? SourceFileId { get; init; }

    /// <summary>目标位置的新记录 Id。</summary>
    public long? TargetFileId { get; init; }

    /// <summary>文件大小（字节）。</summary>
    public long FileSize { get; init; }

    /// <summary>这次移动写下的操作批次号（只有成功时才有）。</summary>
    public string? BatchId { get; init; }

    /// <summary>这次移动顺手补建了目标父目录。</summary>
    public bool CreatedDirectory { get; init; }

    /// <summary>
    /// 移动之后【最小范围】的局部扫描起点（需求 §十四 / §十五）：
    /// 源和目标的【直接父目录】，两个相同就只留一个。
    ///
    /// ⚠️ 界面在操作完之后要校正数据库时，扫的必须是这两个目录，
    /// 不能是「整个 H:」、不能是「整个音频库」、更不能是「所有库」。
    /// 一个文件搬家动到的只有它自己，所以只可能影响这两个目录的内容。
    /// 移动完之后这两个目录里的东西仍然和数据库对不上（比如目标目录里
    /// 多了一个文件、源目录里少了一个），所以它们正是需要确认的地方。
    ///
    /// ⚠️ 空列表表示「这次没有动过任何东西」（被拒绝 / 失败），
    /// 界面不应该因此去扫任何目录。
    /// </summary>
    public IReadOnlyList<string> SuggestedScanRoots { get; init; } = [];

    /// <summary>三者齐全才算成功。</summary>
    public bool Succeeded => Outcome == FileMoveOutcomeKind.Moved;

    /// <summary>文件在磁盘上已经搬过去了（不管数据库同步成没成）。</summary>
    public bool FileWasMoved =>
        Outcome == FileMoveOutcomeKind.Moved || Outcome == FileMoveOutcomeKind.MovedButNotSynced;

    /// <summary>在碰任何东西之前就被拒绝了：磁盘和数据库都没有被改动。</summary>
    public static FileMoveResult Rejected(
        FileMovePlan plan,
        FileMoveBlockReason reason,
        string message)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(message);

        return new FileMoveResult
        {
            Outcome = FileMoveOutcomeKind.Rejected,
            BlockReason = reason,
            Message = message,
            SourcePath = plan.SourcePath,
            TargetPath = plan.TargetPath,
            SourceFileId = plan.Source?.Id,
            FileSize = plan.Source?.FileSize ?? 0,
        };
    }

    /// <summary>文件系统那一步失败：文件没到新位置，数据库没被改动。</summary>
    public static FileMoveResult Failed(FileMovePlan plan, string message)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(message);

        return new FileMoveResult
        {
            Outcome = FileMoveOutcomeKind.Failed,
            Message = message,
            SourcePath = plan.SourcePath,
            TargetPath = plan.TargetPath,
            SourceFileId = plan.Source?.Id,
            FileSize = plan.Source?.FileSize ?? 0,
        };
    }

    /// <summary>完全成功。</summary>
    public static FileMoveResult Moved(
        FileMovePlan plan,
        long targetFileId,
        string batchId,
        long fileSize,
        bool createdDirectory)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        return new FileMoveResult
        {
            Outcome = FileMoveOutcomeKind.Moved,
            Message = "移动完成，数据库已同步。",
            SourcePath = plan.SourcePath,
            TargetPath = plan.TargetPath,
            SourceFileId = plan.Source?.Id,
            TargetFileId = targetFileId,
            FileSize = fileSize,
            BatchId = batchId,
            CreatedDirectory = createdDirectory,
            SuggestedScanRoots = FileMoveService.SuggestedScanRoots(plan.SourcePath, plan.TargetPath),
        };
    }

    /// <summary>
    /// 文件已经搬过去了，但数据库同步没完成。
    ///
    /// ⚠️ 这一支【不会】把文件搬回去，也不会假装成功。它只做两件事：
    ///   1. 如实说出「文件系统与数据库暂时不一致」；
    ///   2. 给出需要重新确认的目录，让界面能引导用户做一次【最小范围】的校正。
    /// </summary>
    public static FileMoveResult NotSynced(FileMovePlan plan, long fileSize, string reason)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(reason);

        return new FileMoveResult
        {
            Outcome = FileMoveOutcomeKind.MovedButNotSynced,
            Message =
                $"文件已经移动（{plan.TargetPath}），但数据库同步没有完成：{reason}"
                + " 文件系统与数据库暂时不一致，请重新扫描以校正；"
                + "本程序不会为了迁就数据库而把文件搬回去。",
            SourcePath = plan.SourcePath,
            TargetPath = plan.TargetPath,
            SourceFileId = plan.Source?.Id,
            FileSize = fileSize,
            SuggestedScanRoots = FileMoveService.SuggestedScanRoots(plan.SourcePath, plan.TargetPath),
        };
    }
}
