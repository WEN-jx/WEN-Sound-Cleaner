namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 一条「被送进回收站、而且现在还可以撤销」的操作记录，
/// 连同它对应的 Files 记录当前状态。
///
/// ============================================================
/// 【为什么要连 Files 一起取回来】
/// ============================================================
/// Operations 只说明「当初清理成功过」，它是一份【历史快照】。
/// 文件现在到底怎么样，要看 Files：
///
///   · Files 记录已经没了        → 不能恢复（没有记录可改状态）
///   · Files.Status 已经不是 DELETED → 说明期间已经被恢复过、或者被别的流程改过
///
/// 只凭 Operations 就下结论，会把「已经恢复过的批次」又当成可以撤销一次。
/// </summary>
/// <param name="OperationId">Operations 行的 Id，用来判断「是不是这条路径上最新的操作」。</param>
/// <param name="BatchId">批次号。</param>
/// <param name="OriginalPath">回收【之前】的原始路径。</param>
/// <param name="FileSize">当初清理时记录的文件大小。可能为 null（老数据）。目录恒为 0。</param>
/// <param name="OperatedTime">当初执行清理的时间。</param>
/// <param name="FileId">Files 记录的 Id；记录已经不在了就是 null。</param>
/// <param name="FileStatus">Files 记录【现在】的状态；记录已经不在了就是 null。</param>
/// <param name="OperationType">
/// 当初那条操作记录的类型（<see cref="OperationTypes"/>）。
///
/// ============================================================
/// 【为什么必须把它取回来】
/// ============================================================
/// 它是判断「这一条该搬文件还是该搬目录」的【唯一可靠依据】。
/// 有人会想用 <c>FileSize = 0</c> 区分 —— 那是错的：
/// 一个 0 字节的文件和一个目录在数据上完全一样，
/// 而两者要做的动作正好相反。判错就会把用户的空文件当成目录，
/// 或者对着一个目录调 <c>File.Move</c> 而永远失败。
///
/// ⚠️ 还有一个更隐蔽的坑：目录行在 <c>Files</c> 表里【永远没有记录】
/// （空目录根本不是音频，包目录也不是），
/// 所以它的 <paramref name="FileId"/> 和 <paramref name="FileStatus"/> 都是 null。
/// 如果只看这两个字段，就分不清「一个目录」和「一条记录被删掉的音频」——
/// 这两种情况的处理方式完全不同。
/// </param>
public sealed record RecycledFileRow(
    long OperationId,
    string BatchId,
    string OriginalPath,
    long? FileSize,
    DateTime OperatedTime,
    long? FileId,
    string? FileStatus,
    string OperationType)
{
    /// <summary>这一条当初被删的是一个目录（不是文件）。</summary>
    public bool IsDirectory =>
        string.Equals(OperationType, OperationTypes.MoveDirectoryToRecycleBin, StringComparison.Ordinal);
}
