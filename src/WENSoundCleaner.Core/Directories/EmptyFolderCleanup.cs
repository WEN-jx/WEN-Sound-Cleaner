namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 清理一个空文件夹的结果。
///
/// 和音效包删除是【同一套三态】，但类型上是独立的一份 ——
/// 因为需求明确要求「空文件夹清理」是一个和音频完全无关的独立模块，
/// 它不该在类型上依赖 Packages 那边的任何东西。
/// </summary>
public enum EmptyFolderCleanupOutcome
{
    /// <summary>目录已经进回收站。</summary>
    Deleted = 0,

    /// <summary>出于安全原因没有动它。</summary>
    Skipped,

    /// <summary>尝试了，但失败了。</summary>
    Failed,
}

/// <summary>
/// 一次空文件夹清理的请求。
/// </summary>
/// <param name="Folders">用户勾选要清理的空文件夹。</param>
/// <param name="ScanRoot">
/// 本次扫描的根目录。
///
/// ⚠️ 它是【硬性安全要求】的一部分：即使这个根目录现在确实是空的，
/// 也绝不允许把它自己删掉 —— 用户说「扫描 H:\Sound Library」的意思是
/// 「看看它【里面】有什么」，不是「看看它自己该不该删」。
/// 盘符根目录（<c>H:\</c>）由 <see cref="EmptyFolderGuard.IsDriveRoot"/> 无条件挡掉。
/// </param>
public sealed record EmptyFolderCleanupRequest(
    IReadOnlyList<EmptyFolder> Folders,
    string ScanRoot);

/// <summary>一个空文件夹的处理结果。</summary>
/// <param name="FullPath">目录路径。</param>
/// <param name="Name">目录名。</param>
/// <param name="Outcome">结果。</param>
/// <param name="Reason">跳过 / 失败的原因。成功时为 null。</param>
public sealed record EmptyFolderCleanupItemResult(
    string FullPath,
    string Name,
    EmptyFolderCleanupOutcome Outcome,
    string? Reason);

/// <summary>
/// 一次空文件夹清理的结果。
/// </summary>
/// <param name="BatchId">批次号。撤销时按它找。</param>
/// <param name="Cancelled">是不是被取消的。</param>
/// <param name="Items">每个目录的结果。</param>
/// <param name="NewlyEmptyParents">
/// 【删完之后才变空的父目录】。
///
/// ============================================================
/// 【为什么只「识别」，绝不「顺手删掉」】
/// ============================================================
/// 用户删掉 <c>A\B</c> 之后，如果 <c>A</c> 里本来就没别的东西，
/// 那么 <c>A</c> 也变空了。这时候「顺手把 A 也删了」看起来很方便，
/// 但它是一个【用户没有勾选过的删除动作】——
/// 用户勾的是 B，结果 A 也没了，这是本项目的铁律明令禁止的。
///
/// 更糟的是如果一路向上删，删到用户根本没想到的层级上去了。
/// 所以这里只把「新变空的父目录」如实列出来，由界面把它们
/// 加进候选列表，让用户【再确认一次】。
///
/// 需求 §11–§12 就是这个意思：识别、加入列表、用户确认，不自动向上删。
/// </param>
public sealed record EmptyFolderCleanupResult(
    string BatchId,
    bool Cancelled,
    IReadOnlyList<EmptyFolderCleanupItemResult> Items,
    IReadOnlyList<EmptyFolder> NewlyEmptyParents)
{
    /// <summary>成功清理掉的目录数。</summary>
    public int DeletedCount => Items.Count(i => i.Outcome == EmptyFolderCleanupOutcome.Deleted);

    /// <summary>跳过的目录数。</summary>
    public int SkippedCount => Items.Count(i => i.Outcome == EmptyFolderCleanupOutcome.Skipped);

    /// <summary>失败的目录数。</summary>
    public int FailedCount => Items.Count(i => i.Outcome == EmptyFolderCleanupOutcome.Failed);

    /// <summary>一个目录都没动到。</summary>
    public bool NothingHappened => DeletedCount == 0;

    /// <summary>
    /// 因为【另一个任务正占着操作闸门】而没有开始的一次清理（R1）。
    ///
    /// 请求里的每个目录都记成 <see cref="EmptyFolderCleanupOutcome.Skipped"/> ——
    /// 「试都没试」正是事实：磁盘和数据库一个字节都没变。
    /// </summary>
    /// <param name="request">本来打算执行的请求。</param>
    /// <param name="batchId">批次号。</param>
    /// <param name="message">给用户看的一句话（说明是哪个任务占着闸门）。</param>
    public static EmptyFolderCleanupResult Rejected(
        EmptyFolderCleanupRequest request,
        string batchId,
        string message)
    {
        ArgumentNullException.ThrowIfNull(request);

        var items = new List<EmptyFolderCleanupItemResult>(request.Folders.Count);

        foreach (var folder in request.Folders)
        {
            items.Add(new EmptyFolderCleanupItemResult(
                folder.FullPath,
                folder.Name,
                EmptyFolderCleanupOutcome.Skipped,
                message));
        }

        return new EmptyFolderCleanupResult(batchId, Cancelled: false, items, []);
    }
}

/// <summary>清理进度。</summary>
/// <param name="Processed">已经处理过的目录数。</param>
/// <param name="Deleted">已成功清理的目录数。</param>
/// <param name="Failed">失败的目录数。</param>
/// <param name="Skipped">跳过的目录数。</param>
/// <param name="Total">一共要处理多少个目录。</param>
/// <param name="CurrentPath">当前正在处理的目录。</param>
public sealed record EmptyFolderCleanupProgress(
    int Processed,
    int Deleted,
    int Failed,
    int Skipped,
    int Total,
    string? CurrentPath);
