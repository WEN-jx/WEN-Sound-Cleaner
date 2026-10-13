namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 一个后台任务的会话：界面通过它来暂停、继续、取消，并观察状态。
/// </summary>
public interface IJobSession : IDisposable
{
    /// <summary>本任务针对的音频库 Id。</summary>
    long LibraryId { get; }

    /// <summary>当前状态。</summary>
    JobStatus Status { get; }

    /// <summary>是否处于暂停状态。</summary>
    bool IsPaused { get; }

    /// <summary>暂停。</summary>
    void Pause();

    /// <summary>从暂停中继续。</summary>
    void Resume();

    /// <summary>取消。即使任务正停在暂停状态，取消也必须立刻生效。</summary>
    void Cancel();
}

/// <summary>
/// 带结果的会话。完成后 await <see cref="Completion"/> 就能拿到最终结果。
/// </summary>
/// <typeparam name="TResult">任务结果类型。</typeparam>
public interface IJobSession<TResult> : IJobSession
{
    /// <summary>任务本身。</summary>
    Task<TResult> Completion { get; }
}
