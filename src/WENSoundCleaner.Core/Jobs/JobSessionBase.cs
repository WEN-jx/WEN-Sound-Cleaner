namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 后台任务会话的公共实现。
///
/// 这里只放【和业务无关的机制】：暂停 / 继续 / 取消 / 状态 / 进度节流。
/// 扫描和计算 Hash 都继承它，这样两边的行为完全一致，
/// 不会出现「扫描能取消、Hash 取消不了」这类不一致的问题。
///
/// 【暂停】内部用一个「继续闸门」(ManualResetEventSlim)。
/// 任务线程每处理完一个单位就在闸门前等一下；暂停 = 关闸，继续 = 开闸。
/// 这样暂停是真正停住，不会空转烧 CPU。
///
/// 【取消】取消时除了发出 CancellationToken，还会把闸门一起打开，
/// 保证即使任务正停在暂停状态也能立刻醒过来退出 —— 取消一定生效。
///
/// 【进度节流】33 万个文件会产生 33 万次进度事件。如果每次都往界面推，
/// 界面线程会被淹没，反而卡死。这里按 <see cref="ProgressInterval"/> 限流
/// （默认 100 毫秒一次）；最后一次用 force = true 强制上报，保证界面一定拿到终态。
/// </summary>
/// <typeparam name="TProgress">进度快照类型。</typeparam>
/// <typeparam name="TResult">任务结果类型。</typeparam>
public abstract class JobSessionBase<TProgress, TResult> : IJobSession<TResult>
{
    private readonly ManualResetEventSlim _resumeGate = new(initialState: true);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly IProgress<TProgress>? _progress;
    private readonly TimeSpan _progressInterval;
    private readonly object _reportLock = new();

    private CancellationTokenRegistration _linkedRegistration;
    private int _status = (int)JobStatus.Idle;
    private int _statusBeforePause = (int)JobStatus.Idle;
    private DateTime _lastReportUtc = DateTime.MinValue;
    private bool _disposed;

    protected JobSessionBase(long libraryId, IProgress<TProgress>? progress, TimeSpan progressInterval)
    {
        LibraryId = libraryId;
        _progress = progress;
        _progressInterval = progressInterval < TimeSpan.Zero ? TimeSpan.Zero : progressInterval;
    }

    /// <inheritdoc />
    public long LibraryId { get; }

    /// <inheritdoc />
    public JobStatus Status => (JobStatus)Volatile.Read(ref _status);

    /// <inheritdoc />
    public bool IsPaused => !_resumeGate.IsSet;

    /// <inheritdoc />
    public Task<TResult> Completion { get; private set; } = Task.FromResult(default(TResult)!);

    /// <inheritdoc />
    public void Pause()
    {
        if (_disposed)
        {
            return;
        }

        var current = Status;
        if (current is not (JobStatus.Preparing or JobStatus.Running))
        {
            return;
        }

        Volatile.Write(ref _statusBeforePause, (int)current);
        _resumeGate.Reset();
        SetStatus(JobStatus.Paused);
    }

    /// <inheritdoc />
    public void Resume()
    {
        if (_disposed || Status != JobStatus.Paused)
        {
            return;
        }

        _resumeGate.Set();
        SetStatus((JobStatus)Volatile.Read(ref _statusBeforePause));
    }

    /// <inheritdoc />
    public void Cancel()
    {
        if (_disposed)
        {
            return;
        }

        _cancellation.Cancel();

        // 如果任务正卡在暂停的闸门前，这里必须放行，否则它永远看不到取消信号
        _resumeGate.Set();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _linkedRegistration.Dispose();
        _resumeGate.Dispose();
        _cancellation.Dispose();
    }

    // ================================================================
    // 以下供派生类与同一程序集内的服务使用
    // ================================================================

    /// <summary>会话是否已经释放。</summary>
    protected bool IsDisposed => _disposed;

    /// <summary>本会话的取消令牌。传给耗时的循环，让取消能及时生效。</summary>
    protected internal CancellationToken CancellationToken => _cancellation.Token;

    /// <summary>设置状态。</summary>
    protected internal void SetStatus(JobStatus status) => Volatile.Write(ref _status, (int)status);

    /// <summary>挂上真正执行的任务。</summary>
    protected internal void AttachCompletion(Task<TResult> completion) => Completion = completion;

    /// <summary>
    /// 上报进度。默认按 <see cref="ProgressInterval"/> 节流；
    /// <paramref name="force"/> 为 true 时必定上报（用于最后一次终态进度）。
    /// </summary>
    protected internal void Report(TProgress progress, bool force = false)
    {
        if (_progress is null || _disposed)
        {
            return;
        }

        if (!force)
        {
            lock (_reportLock)
            {
                var now = DateTime.UtcNow;
                if (now - _lastReportUtc < _progressInterval)
                {
                    return;
                }

                _lastReportUtc = now;
            }
        }

        _progress.Report(progress);
    }

    /// <summary>把外部传入的取消令牌接到本会话上。</summary>
    internal void LinkCancellation(CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        _linkedRegistration = cancellationToken.Register(
            static state => ((JobSessionBase<TProgress, TResult>)state!).Cancel(),
            this);
    }

    /// <summary>如果处于暂停状态，就在这里阻塞等待，直到继续或被取消。</summary>
    internal void WaitIfPaused() => _resumeGate.Wait(_cancellation.Token);

    /// <summary>被取消时抛出 OperationCanceledException。</summary>
    internal void ThrowIfCancellationRequested() => _cancellation.Token.ThrowIfCancellationRequested();
}
