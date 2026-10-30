using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Scanner;

/// <summary>一次扫描的最终结果。</summary>
public sealed class ScanResult
{
    /// <summary>空结果，用于尚未开始的会话。</summary>
    public static ScanResult Empty { get; } = new();

    /// <summary>结束时的状态。</summary>
    public JobStatus Status { get; init; } = JobStatus.Idle;

    /// <summary>音频库 Id。</summary>
    public long LibraryId { get; init; }

    /// <summary>音频库根目录。</summary>
    public string LibraryRootPath { get; init; } = string.Empty;

    /// <summary>准备阶段统计到的音频文件总数。</summary>
    public long TotalFiles { get; init; }

    /// <summary>实际处理过的文件数。</summary>
    public long ScannedCount { get; init; }

    /// <summary>新增的记录数。</summary>
    public long AddedCount { get; init; }

    /// <summary>因为大小或修改时间变化而更新的记录数。</summary>
    public long UpdatedCount { get; init; }

    /// <summary>之前被标记为 MISSING、这次又出现并恢复为 ACTIVE 的记录数。</summary>
    public long RestoredCount { get; init; }

    /// <summary>大小和修改时间都没变、直接跳过的记录数。</summary>
    public long SkippedCount { get; init; }

    /// <summary>被标记为 MISSING 的记录数。</summary>
    public long MissingCount { get; init; }

    /// <summary>
    /// 本次收尾时为【升级前就存在】的记录补建的身份映射数量。
    ///
    /// ============================================================
    /// 【为什么它必须出现在结果里】
    /// ============================================================
    /// 新文件的身份是「登记时当场建好」的，看不见也不需要看。
    /// 但历史记录（真实库 53.7 万条）是在扫描收尾时批量补齐的 ——
    /// 那一步要么跑完、要么因为异常没跑完。这个数字就是那一步的收据：
    ///   · 升级后第一次整库扫描 → 一个很大的数；
    ///   · 之后每次 → 0（说明身份已经全量覆盖，没有遗漏）。
    /// 没有它，「补齐到底做没做」就只能靠猜。
    /// </summary>
    public long IdentityMappedCount { get; init; }

    /// <summary>错误数量（包含没有保留明细的那些）。</summary>
    public int ErrorCount { get; init; }

    /// <summary>错误明细是否因为超过上限而被截断。</summary>
    public bool ErrorsTruncated { get; init; }

    /// <summary>耗时。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>错误明细（最多保留一部分，避免 33 万个坏文件把内存吃光）。</summary>
    public IReadOnlyList<JobError> Errors { get; init; } = [];

    // ================================================================
    // V1.6：扫描范围与「缺失文件标记」到底有没有做
    // ================================================================

    /// <summary>本次实际扫描的起点目录（规范化后的绝对路径）。</summary>
    public IReadOnlyList<string> ScanRoots { get; init; } = [];

    /// <summary>本次是不是局部扫描（范围小于整个音频库）。</summary>
    public bool IsLocalScan { get; init; }

    /// <summary>
    /// 收尾时【有没有真的执行】「缺失文件标记」。
    ///
    /// ============================================================
    /// 【为什么必须把它单独说出来】
    /// ============================================================
    /// 「扫描跑完了」和「数据库的状态可以信了」是两件事。
    /// 只要有任何一个目录因为权限 / IO 错误没读到，那些文件就没进
    /// 「这次见过」的集合 —— 此时若照常执行缺失标记，就会把一批
    /// 好好躺在磁盘上的文件标成 MISSING。
    ///
    /// 所以那种情况下我们【故意不做】这一步，并且必须让界面如实说出来，
    /// 而不是让用户以为数据库已经完全可信。
    /// </summary>
    public bool MissingCheckPerformed { get; init; }

    /// <summary>没有执行缺失标记的原因（执行了时为 null）。</summary>
    public string? MissingCheckSkippedReason { get; init; }

    /// <summary>
    /// 这次扫描的结果是否【完全可信】：
    /// 跑完了、一条错误都没有、而且缺失标记确实做过了。
    ///
    /// ⚠️ 界面必须用它（而不是只看 <see cref="Status"/>）来决定说
    /// 「扫描完成」还是「扫描未能完整确认」。
    /// </summary>
    public bool IsFullyConfirmed =>
        Status == JobStatus.Completed && ErrorCount == 0 && MissingCheckPerformed;

    /// <summary>
    /// 跑完了、但结果【不完整】：有错误，或者因为不放心而没做缺失标记。
    /// </summary>
    public bool IsPartial => Status == JobStatus.Completed && !IsFullyConfirmed;
}
