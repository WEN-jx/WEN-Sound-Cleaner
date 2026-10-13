namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 后台任务的状态。扫描和 Hash 共用这一套状态。
/// </summary>
public enum JobStatus
{
    /// <summary>尚未开始。</summary>
    Idle = 0,

    /// <summary>准备阶段（例如扫描正在枚举文件、Hash 正在统计待处理数量）。</summary>
    Preparing,

    /// <summary>正在处理。</summary>
    Running,

    /// <summary>已暂停。</summary>
    Paused,

    /// <summary>正常完成。</summary>
    Completed,

    /// <summary>被取消。</summary>
    Cancelled,

    /// <summary>因为异常而失败。</summary>
    Failed,
}
