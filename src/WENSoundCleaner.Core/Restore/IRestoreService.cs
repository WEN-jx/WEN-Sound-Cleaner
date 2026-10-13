using WENSoundCleaner.Core.Database;

namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 撤销（把清理过的文件从回收站恢复到原位置）的能力。
///
/// ============================================================
/// 【整条链路】
/// ============================================================
///   FindUndoableBatchesAsync（只读）
///     ↓ 从 Operations 出发找「当初确实进了回收站、现在还能撤销」的批次
///   BuildPlanAsync（只读）
///     ↓ 对某一批逐个文件：解析 $I → 配对 $R → 和数据库记录比对 → 逐项状态
///   RestorePlan（Ready / MissingFromRecycleBin / DestinationExists / Mismatch / Invalid）
///     ↓ 用户在确认窗口里点「恢复文件」
///   ExecuteAsync
///     ↓ 只处理 Ready；恢复前再校验一次；搬回去之后再校验大小；最后才改 Files.Status
///   RestoreResult（恢复 / 失败 / 跳过 / 未处理，以及【实际】恢复的字节数）
///
/// ============================================================
/// 【本阶段绝不做的事】
/// ============================================================
///   · 绝不覆盖目标位置已有的文件（那是第一条安全规则）；
///   · 绝不永久删除任何东西（包括 $I / $R —— 它们是用户还能拿回文件的凭据）；
///   · 绝不为「恢复不了」的文件把数据库状态改成 ACTIVE；
///   · 绝不重新计算文件 Hash（恢复只比对大小，算 Hash 是扫描 / Hash 任务的职责）；
///   · 绝不扫描整个音频库来找撤销候选（一切从 Operations 出发）。
/// </summary>
public interface IRestoreService
{
    /// <summary>进度上报的节流间隔。</summary>
    TimeSpan ProgressInterval { get; set; }

    /// <summary>每批提交多少个文件。会被夹到 1..1000。</summary>
    int BatchSize { get; set; }

    /// <summary>
    /// 找出还能撤销的清理批次，最近的在前面。
    ///
    /// 这个方法【不读磁盘】—— 它只回答「数据库这边能不能撤」。
    /// 回收站里那个文件还在不在，要等 <see cref="BuildPlanAsync"/> 才知道。
    /// </summary>
    Task<IReadOnlyList<RecycleBatchCandidate>> FindUndoableBatchesAsync(
        int limit = 20,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 为某个批次生成撤销计划。本方法【只读】：
    /// 不写数据库、不移动任何文件、也不会创建目录。
    /// </summary>
    Task<RestorePlan> BuildPlanAsync(RestoreRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行撤销计划。只处理 <see cref="RestorePlanItemState.Ready"/> 的那些行。
    /// </summary>
    Task<RestoreResult> ExecuteAsync(
        RestorePlan plan,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
