using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Scanner;

/// <summary>
/// 扫描进度快照。界面通过 <see cref="IProgress{T}"/> 收到这个对象来刷新显示。
///
/// 所有计数都是 long。33 万这个量级 int 还够用，但换成 long 不花任何代价，
/// 以后音频库涨到几百万条也不用回来改类型。
/// </summary>
public sealed class ScanProgress
{
    /// <summary>当前状态。</summary>
    public JobStatus Status { get; init; } = JobStatus.Idle;

    /// <summary>当前正在处理的文件或目录。</summary>
    public string? CurrentFile { get; init; }

    /// <summary>
    /// 已处理数量。
    /// 准备阶段表示「已统计到的音频文件数」，处理阶段表示「已处理的文件数」。
    /// </summary>
    public long ScannedCount { get; init; }

    /// <summary>
    /// 总数量。只有准备阶段跑完才能可靠得知，准备阶段为 null。
    /// </summary>
    public long? TotalCount { get; init; }

    /// <summary>新增记录数。</summary>
    public long AddedCount { get; init; }

    /// <summary>更新记录数。</summary>
    public long UpdatedCount { get; init; }

    /// <summary>跳过（未变化）记录数。</summary>
    public long SkippedCount { get; init; }

    /// <summary>从 MISSING 恢复为 ACTIVE 的记录数。</summary>
    public long RestoredCount { get; init; }

    /// <summary>被标记为 MISSING 的记录数。</summary>
    public long MissingCount { get; init; }

    /// <summary>累计错误数量。</summary>
    public int ErrorCount { get; init; }

    /// <summary>
    /// 本次扫描是不是「接着上次继续」的。是的话界面会额外说明一句，
    /// 免得用户看到进度条不从 0 开始而以为程序出了问题。
    /// </summary>
    public bool IsResumed { get; init; }

    /// <summary>
    /// 续跑时，上次已经处理过的数量。
    /// 它只被用来把进度条和计数画得连贯（从上次的位置往后走），
    /// 【不参与】任何「该跳过哪些文件」的判断。
    /// </summary>
    public long ResumedFromCount { get; init; }

    /// <summary>
    /// 「从用户视角看，一共处理了多少」= 上次处理过的 + 这一次处理的。
    ///
    /// 界面和托盘提示都应该显示这个数，而不是只显示 <see cref="ScannedCount"/>：
    /// 续跑时后者会从 0 开始涨，用户会以为刚才那几万个白扫了。
    ///
    /// ⚠️ 它同样是【纯展示】用的，不参与任何处理判断。
    /// </summary>
    public long EffectiveScannedCount => ScannedCount + (IsResumed ? Math.Max(ResumedFromCount, 0) : 0);

    /// <summary>
    /// 进度百分比（0-100）。总数未知时为 null（界面此时应该显示不确定进度）。
    ///
    /// 续跑时分子要从上次的位置起算，否则进度条会先跳回 0 再往上涨，
    /// 用户会以为「刚才那 5 万个白扫了」。
    /// 分母仍然用【这一遍重新数出来的总数】—— 它是最新的真相，
    /// 上次的总数可能已经因为增删文件而不准了。
    /// 万一上次的位置已经超过这一遍数出来的总数（文件被删了），
    /// 就用 Min 夹住，绝不显示超过 100%。
    /// </summary>
    public double? ProgressPercent
    {
        get
        {
            if (TotalCount is not long total)
            {
                return null;
            }

            if (total <= 0)
            {
                return 100.0;
            }

            var done = (IsResumed ? Math.Max(ResumedFromCount, 0) : 0) + ScannedCount;

            return Math.Min(100.0, done * 100.0 / total);
        }
    }
}
