namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 撤销的进度。
///
/// 和清理的进度一样按时间节流上报：一次撤销可能有上万个文件，
/// 每个都上报会把界面线程淹掉。
/// </summary>
/// <param name="Processed">已经处理完的文件数。</param>
/// <param name="Restored">其中真正恢复成功的。</param>
/// <param name="Failed">其中失败的。</param>
/// <param name="Skipped">其中跳过的（目标被占、状态已变等）。</param>
/// <param name="Total">本次计划要处理的文件总数（只算可以恢复的那些）。</param>
/// <param name="CurrentFile">正在处理的文件路径。</param>
public sealed record RestoreProgress(
    int Processed,
    int Restored,
    int Failed,
    int Skipped,
    int Total,
    string? CurrentFile)
{
    /// <summary>完成百分比（0–100）。</summary>
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Processed * 100d / Total, 0, 100);

    /// <summary>界面上一行话的进度文本。</summary>
    public string Describe() =>
        $"已处理 {Processed:N0} / {Total:N0}　已恢复 {Restored:N0}　失败 {Failed:N0}　跳过 {Skipped:N0}";
}
