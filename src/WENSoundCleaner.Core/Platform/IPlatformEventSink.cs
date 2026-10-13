namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 「把 Cleaner 这边发生的事告诉 Platform」的出口。
///
/// ============================================================
/// 【为什么把它从 IPlatformGateway 里拆出来】
/// ============================================================
/// 扫描 / 哈希 / 移动 / 清理 / 恢复这几个服务只需要「报告发生了什么」，
/// 它们不需要连接管理、不需要接单、不需要订阅事件。
/// 给它们一个完整网关接口等于让每个服务都拿到一把它用不上的钥匙 ——
/// 而接口越窄，越不容易被误用（也越容易在测试里替换成假的）。
///
/// ============================================================
/// ⭐⭐ 【铁律：所有方法都不许抛，且都必须是非阻塞的】
/// ============================================================
/// 这些方法的调用点全都在**扫描主循环 / 移动主流程**里面。
///   · 抛异常 → 会把一次正常的扫描变成一次失败；
///   · 阻塞等待网络 → 会把「每秒 1.1 万个文件」的扫描拖成「每秒几十个」。
/// 所以实现必须是「写进有界队列就返回」，返回 false 只表示没入队
/// （未接入 / 队列满），调用方按需记日志，**不做任何补救动作**。
/// </summary>
public interface IPlatformEventSink
{
    /// <summary>扫描发现了新文件。</summary>
    bool PublishFileDiscovered(long fileId);

    /// <summary>某个文件的哈希计算完成。</summary>
    bool PublishHashCompleted(long fileId, string fileHash);

    /// <summary>文件被移动（路径变化，身份不变）。</summary>
    bool PublishFileMoved(long fileId, string oldPath, string newPath, string? batchId);

    /// <summary>文件被重命名。</summary>
    bool PublishFileRenamed(long fileId, string oldPath, string newPath, string? batchId);

    /// <summary>文件被删除（进入回收站）。</summary>
    bool PublishFileDeleted(long fileId, string path, string? reason, string? batchId);

    /// <summary>文件被从回收站恢复。</summary>
    bool PublishFileRestored(long fileId, string restoredPath, string? batchId);

    /// <summary>文件在磁盘上找不到了。</summary>
    bool PublishFileMissing(long fileId);

    /// <summary>某个卷（外置硬盘）离线。</summary>
    bool PublishVolumeOffline(string rootPath);

    /// <summary>一次操作的最终结果（成功 / 失败）。</summary>
    bool PublishOperationOutcome(string batchId, bool succeeded, string? detail);
}

/// <summary>
/// 一个「什么都不做」的事件出口。
///
/// ⚠️ 它是各个服务的**默认值**：不传事件出口 = 完全不接入 Platform，
///    服务的代码路径与 V1.0.0 一模一样（只是多了几次「返回 false」的判断）。
///    这样「接入」对 Cleaner 的单机运行是**零影响**的。
/// </summary>
public sealed class NullPlatformEventSink : IPlatformEventSink
{
    public static NullPlatformEventSink Instance { get; } = new();

    private NullPlatformEventSink()
    {
    }

    public bool PublishFileDiscovered(long fileId) => false;

    public bool PublishHashCompleted(long fileId, string fileHash) => false;

    public bool PublishFileMoved(long fileId, string oldPath, string newPath, string? batchId) => false;

    public bool PublishFileRenamed(long fileId, string oldPath, string newPath, string? batchId) => false;

    public bool PublishFileDeleted(long fileId, string path, string? reason, string? batchId) => false;

    public bool PublishFileRestored(long fileId, string restoredPath, string? batchId) => false;

    public bool PublishFileMissing(long fileId) => false;

    public bool PublishVolumeOffline(string rootPath) => false;

    public bool PublishOperationOutcome(string batchId, bool succeeded, string? detail) => false;
}
