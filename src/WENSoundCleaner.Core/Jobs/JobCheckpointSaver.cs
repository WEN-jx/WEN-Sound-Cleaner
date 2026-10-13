using System.Diagnostics;

namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 任务进度快照的【节流保存器】。
///
/// ============================================================
/// 【为什么不能每处理一个文件就写一次磁盘】
/// ============================================================
/// 33 万个文件就是 33 万次写盘。除了把磁盘 I/O 拉满、让扫描本身慢一大截之外，
/// 没有任何好处 —— 而且这些写操作会和扫描自己写数据库的 I/O 抢资源。
///
/// ============================================================
/// 【保存时机：两个条件满足任意一个就保存】
/// ============================================================
///   1. 累计处理了 <see cref="DefaultFileInterval"/>（100）个文件；
///   2. 距离上次保存已经过了 <see cref="DefaultTimeInterval"/>（3 秒）。
///
/// 为什么需要「或」：
///   · 只看文件数 → 如果卡在某个巨大文件上（算 Hash 时很常见），
///     可能几十秒都不保存一次，这时断电就白干了；
///   · 只看时间   → 如果扫描速度极快，会写得太频繁，失去节流的意义。
/// 两个一起用，才能既「不丢太多」又「不写太多」。
///
/// ============================================================
/// 【线程安全】
/// ============================================================
/// 本类是【单线程使用】的：它只被任务自己那一条后台线程调用。
/// 这一点由任务执行路径保证 —— 保存动作发生在「处理完一个文件之后」，
/// 而那一步永远在同一条线程上。所以这里不加锁，
/// 加了反而会让人误以为它可以被多线程共享。
/// </summary>
public sealed class JobCheckpointSaver
{
    /// <summary>默认的文件数间隔。</summary>
    public const int DefaultFileInterval = 100;

    /// <summary>默认的时间间隔。</summary>
    public static readonly TimeSpan DefaultTimeInterval = TimeSpan.FromSeconds(3);

    private readonly JobCheckpointStore _store;
    private readonly int _fileInterval;
    private readonly TimeSpan _timeInterval;

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private long _pendingSinceLastSave;
    private TimeSpan _lastSaveAt;
    private bool _lastSaveSucceeded = true;
    private int _saveCount;

    public JobCheckpointSaver(
        JobCheckpointStore store,
        int fileInterval = DefaultFileInterval,
        TimeSpan? timeInterval = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _store = store;
        _fileInterval = fileInterval < 1 ? 1 : fileInterval;
        _timeInterval = timeInterval ?? DefaultTimeInterval;
    }

    /// <summary>到目前为止一共真正写盘了多少次。测试用它验证节流确实生效了。</summary>
    public int SaveCount => _saveCount;

    /// <summary>最后一次保存是否成功。用来在界面上如实提示「进度没能保存」。</summary>
    public bool LastSaveSucceeded => _lastSaveSucceeded;

    /// <summary>
    /// 报告「又处理完了一个单位」，由本类决定现在要不要保存。
    /// </summary>
    /// <returns>这次调用是否真的写盘了。</returns>
    public bool ReportProcessed(JobCheckpoint checkpoint) =>
        MaybeSave(checkpoint, unitsProcessed: 1);

    /// <summary>
    /// 报告「又处理完了 <paramref name="unitsProcessed"/> 个单位」。
    /// 批量任务（例如 Hash 每批处理 200 条）用这个，避免在一个批次里判断 200 次。
    /// </summary>
    public bool ReportProcessed(JobCheckpoint checkpoint, int unitsProcessed) =>
        MaybeSave(checkpoint, unitsProcessed < 1 ? 1 : unitsProcessed);

    /// <summary>
    /// 强制保存一次，忽略节流。用于：
    ///   · 任务正常结束时（需求明确要求「任务结束立即保存」）；
    ///   · 任务被取消时（保存到哪就是哪）；
    ///   · 任务失败时（保留现场，方便下次看到）。
    /// </summary>
    public bool SaveNow(JobCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        _lastSaveSucceeded = _store.TrySave(checkpoint);
        _saveCount++;
        _pendingSinceLastSave = 0;
        _lastSaveAt = _clock.Elapsed;

        return _lastSaveSucceeded;
    }

    /// <summary>
    /// 任务已经正常收尾，把快照删掉 —— 下次启动就不该再问「要不要继续」了。
    /// </summary>
    public bool Clear() => _store.TryDelete();

    private bool MaybeSave(JobCheckpoint checkpoint, int unitsProcessed)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        _pendingSinceLastSave += unitsProcessed;

        var enoughFiles = _pendingSinceLastSave >= _fileInterval;
        var enoughTime = _clock.Elapsed - _lastSaveAt >= _timeInterval;

        // 两个条件满足【任意一个】就保存。
        if (!enoughFiles && !enoughTime)
        {
            return false;
        }

        return SaveNow(checkpoint);
    }
}
