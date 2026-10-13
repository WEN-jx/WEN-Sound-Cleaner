namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 已确认的重复文件清理：把重复组里【没有】被标记为保留的文件发送到 Windows 回收站。
///
/// ============================================================
/// 【它做的和它绝不做的】
/// ============================================================
/// 做：
///   · 根据用户的「保留」选择重新查数据库，算出到底有哪些文件要处理；
///   · 在用户最终确认之后，逐个文件发送到回收站；
///   · 按【真实结果】写 Operations、更新 Files.Status。
///
/// 绝不做：
///   · 永久删除（没有 File.Delete 这条路径）；
///   · 自动挑一份「保留」；
///   · 在没有保留文件的情况下清理任何一组；
///   · 在删除之前先把数据库状态改掉；
///   · 把失败的文件标成 DELETED；
///   · 碰 MISSING / UNREADABLE / DELETED 的文件；
///   · 把整个重复组当成一个文件夹去操作。
///
/// ============================================================
/// 【为什么分成两步】
/// ============================================================
/// <see cref="BuildPlanAsync"/> 是只读的，可以先跑一遍给用户看；
/// <see cref="ExecuteAsync"/> 才会动文件。中间隔着一个用户点确认的瞬间 ——
/// 这个瞬间是整条链路上唯一不可逆的入口，必须由人来按下。
/// </summary>
public interface ICleanupService
{
    /// <summary>
    /// 进度上报的最小间隔。默认 100 毫秒。
    ///
    /// 一次清理可能涉及上万个文件，每个都上报一次会把界面线程淹掉。
    /// 测试里可以设为 <see cref="TimeSpan.Zero"/>，让每个文件都上报，结果才是确定的。
    /// </summary>
    TimeSpan ProgressInterval { get; set; }

    /// <summary>
    /// 每多少个文件提交一次数据库事务。默认 200，允许范围 1–1000。
    ///
    /// 为什么不是「一个文件一个事务」，也不是「整批一个大事务」：
    ///   · 一个文件一个事务 —— 上万个文件要提交上万次，太慢；
    ///   · 一个大事务 —— 中途崩溃会一次性丢掉全部记录，
    ///     而文件其实已经进了回收站，数据库和磁盘就对不上了。
    /// 折中成小批次：崩溃最多丢掉「最后一批的记录」，
    /// 这些文件在下次扫描时会被如实标记为 MISSING，不会丢数据。
    /// </summary>
    int BatchSize { get; set; }

    /// <summary>
    /// 生成清理计划（只读，不改任何东西）。
    ///
    /// 会重新查一遍数据库，而不是拿界面上显示的数字来用：
    /// 界面上的列表可能是几分钟前加载的，期间文件可能已经被删掉或改过。
    /// </summary>
    Task<CleanupPlan> BuildPlanAsync(CleanupRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行清理计划。
    ///
    /// 对每个文件依次：重新校验 → 发送到回收站 → 按真实结果记 Operations →
    /// 成功才把 Files.Status 改成 DELETED。
    ///
    /// 【取消】返回的 <see cref="CleanupResult"/> 里 <see cref="CleanupResult.Cancelled"/> 为 true，
    /// 已经处理的文件如实记账，还没轮到的记为「未处理」并保持原状态 ——
    /// 本方法【不会】抛出 OperationCanceledException，因为调用方需要拿到这份部分结果。
    /// </summary>
    Task<CleanupResult> ExecuteAsync(
        CleanupPlan plan,
        IProgress<CleanupProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
