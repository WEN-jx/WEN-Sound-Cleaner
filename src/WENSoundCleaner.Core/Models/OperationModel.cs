namespace WENSoundCleaner.Core.Models;

/// <summary>
/// 操作日志。对应数据库中的 Operations 表。
///
/// 一行记录 = 对【一个文件】执行的一次操作。
/// 同一次清理操作涉及的多个文件，共用同一个 <see cref="BatchId"/>，
/// 这样以后实现「撤销最近一次清理操作」时，只要按 BatchId 把整批取回来即可。
/// </summary>
public sealed class OperationModel
{
    /// <summary>主键。新增时由数据库生成，查询时回填。</summary>
    public long Id { get; set; }

    /// <summary>
    /// 批次号。同一次清理操作中的所有文件记录共用同一个值。
    /// 默认自动生成，因此 new 出来的每一条记录各自属于不同批次；
    /// 需要归为同一批时，把同一个 BatchId 赋给多条记录即可。
    /// </summary>
    public string BatchId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>操作类型，例如 MOVE_TO_RECYCLE_BIN / RESTORE_FROM_RECYCLE_BIN。</summary>
    public string OperationType { get; set; } = string.Empty;

    /// <summary>操作发生的时间。</summary>
    public DateTime OperatedTime { get; set; }

    /// <summary>操作前的原始路径。</summary>
    public string? OriginalPath { get; set; }

    /// <summary>操作后的目标路径。</summary>
    public string? TargetPath { get; set; }

    /// <summary>操作完成后该文件的记录状态，例如 DELETED。</summary>
    public string? FileStatus { get; set; }

    /// <summary>该文件的大小，单位字节。用于撤销前估算空间。</summary>
    public long? FileSize { get; set; }

    /// <summary>
    /// 这一次操作涉及的文件数量。
    ///
    /// ⚠️ 这一列是 Stage 9.1 才加的（结构版本 v1 → v2），因为「本次清理回收站」
    /// 要以【音效包】为单位显示「这个包里有几个文件」，
    /// 而一行 Operations 描述的是【一个】路径，本身没有地方放这个数。
    ///
    /// 现在只有 <see cref="OperationTypes.MovePackageToRecycleBin"/> 那一行会写它
    /// （整包删除时额外记的那条「包级」汇总行）；
    /// 逐文件、逐目录的行仍然保持 null —— 它们的「数量」恒等于 1，写了反而是噪音。
    /// </summary>
    public int? FileCount { get; set; }

    /// <summary>备注。</summary>
    public string? Note { get; set; }
}
