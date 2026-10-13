namespace WENSoundCleaner.Core.Merge;

/// <summary>合并进度。</summary>
/// <param name="Processed">已经处理完的条目数。</param>
/// <param name="Total">条目总数。</param>
/// <param name="Copied">已经复制成功的文件数。</param>
/// <param name="Skipped">已经跳过的文件数。</param>
/// <param name="Failed">已经失败的文件数。</param>
/// <param name="CurrentPath">当前正在处理的路径（显示用）。</param>
public sealed record MergeProgress(
    int Processed,
    int Total,
    int Copied,
    int Skipped,
    int Failed,
    string? CurrentPath);
