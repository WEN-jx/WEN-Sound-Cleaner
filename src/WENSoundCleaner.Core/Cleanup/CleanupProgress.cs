namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 清理过程中的一次进度快照。
///
/// 和扫描 / Hash 的进度一样，这里只放「已经发生的事实」，
/// 不放进度条要画到哪儿 —— 百分比由界面自己算。
/// </summary>
/// <param name="Processed">已经处理完的文件数（成功 + 失败 + 跳过）。</param>
/// <param name="Succeeded">其中成功发送到回收站的数量。</param>
/// <param name="Failed">其中失败的数量。</param>
/// <param name="Skipped">其中因为安全检查未通过而跳过的数量。</param>
/// <param name="Total">计划里一共多少个文件。</param>
/// <param name="CurrentFile">正在处理的文件路径，可能为 null（终态快照）。</param>
public sealed record CleanupProgress(
    int Processed,
    int Succeeded,
    int Failed,
    int Skipped,
    int Total,
    string? CurrentFile)
{
    /// <summary>完成百分比（0–100）。</summary>
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Processed * 100d / Total, 0, 100);

    /// <summary>界面上一行话的进度文本。</summary>
    public string Describe() =>
        $"已处理 {Processed:N0} / {Total:N0}　成功 {Succeeded:N0}　失败 {Failed:N0}　跳过 {Skipped:N0}";
}
