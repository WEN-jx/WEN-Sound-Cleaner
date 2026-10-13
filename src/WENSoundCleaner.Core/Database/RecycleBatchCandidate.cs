namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 一个「还能撤销」的清理批次。
///
/// 这是撤销界面【唯一】的数据来源 —— 撤销候选必须从 Operations 出发去找，
/// 绝不能去扫描 33 万条 Files 记录。一次清理只会产生「被清理的那几个文件」
/// 条数的操作记录，而 Files 有 33 万行：两者的量级完全不同。
/// </summary>
/// <param name="BatchId">批次号，例如 <c>20260929-170548-A1B2C3</c>。</param>
/// <param name="FileCount">这一批里【确实进了回收站、而且现在还能撤销】的文件数。</param>
/// <param name="TotalBytes">这些文件的字节数合计，用来在界面上显示「将恢复多少」。</param>
/// <param name="RecycledTime">这一批最后一次操作的时间。</param>
public sealed record RecycleBatchCandidate(
    string BatchId,
    int FileCount,
    long TotalBytes,
    DateTime RecycledTime);
