namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 一条「能不能接着上次继续」的判断结果，连同给用户看的话。
/// </summary>
public sealed class JobResumeDecision
{
    /// <summary>是否应该向用户询问「要不要继续」。</summary>
    public bool ShouldPrompt { get; init; }

    /// <summary>能不能真的接着跑。false 时界面只提供「重新开始」和「取消」。</summary>
    public bool CanResume { get; init; }

    /// <summary>给用户看的说明（为什么不能继续，或者要接着做什么）。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>对应的快照。ShouldPrompt 为 false 时为 null。</summary>
    public JobCheckpoint? Checkpoint { get; init; }

    internal static JobResumeDecision No() => new() { ShouldPrompt = false };

    internal static JobResumeDecision Yes(JobCheckpoint checkpoint, bool canResume, string message) => new()
    {
        ShouldPrompt = true,
        CanResume = canResume,
        Message = message,
        Checkpoint = checkpoint,
    };
}

/// <summary>
/// 判断一份落盘的任务快照「该不该拿出来问用户」。
///
/// ============================================================
/// 【什么才算「未完成的任务」】
/// ============================================================
/// 同时满足这三条：
///   1. 快照的状态是 running（其余三种是明确的终态，不该打扰用户）；
///   2. 任务种类是本程序认识的；
///   3. 已经处理过至少一个单位 —— 一个都没处理的「任务」没有任何可续的价值，
///      而且几乎肯定是刚点下按钮就被强退了，直接重新开始更干净。
///
/// ============================================================
/// 【什么情况下「能继续」但「不该继续」】
/// ============================================================
/// 音频库被删掉了、或者它挂载的盘符（例如 H:）现在不在，
/// 这时【不能】续跑，但【仍然要告诉用户】——
/// 否则他会以为「上次那个任务凭空消失了」。
/// 所以这里返回 ShouldPrompt = true、CanResume = false，
/// 界面会显示原因，并且只提供「重新开始 / 取消」。
/// </summary>
public static class JobResumePolicy
{
    /// <summary>
    /// 判断快照。
    /// </summary>
    /// <param name="checkpoint">从磁盘读出来的快照，可以是 null。</param>
    /// <param name="libraryRootPathExists">
    /// 「音频库根目录现在还在不在」的判定函数。
    /// 做成参数是为了让本类保持纯逻辑 —— 它不该自己去碰磁盘，
    /// 那样测试就没法构造「盘符不在」这种场景了。
    /// </param>
    public static JobResumeDecision Evaluate(
        JobCheckpoint? checkpoint,
        Func<string, bool> libraryRootPathExists)
    {
        ArgumentNullException.ThrowIfNull(libraryRootPathExists);

        if (checkpoint is null)
        {
            return JobResumeDecision.No();
        }

        if (!JobCheckpointStatus.IsUnfinished(checkpoint.Status))
        {
            return JobResumeDecision.No();
        }

        if (!checkpoint.IsKnownTaskType)
        {
            return JobResumeDecision.No();
        }

        if (checkpoint.ProcessedFiles <= 0)
        {
            return JobResumeDecision.No();
        }

        var roots = checkpoint.RootPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        if (roots.Count == 0)
        {
            return JobResumeDecision.Yes(
                checkpoint,
                canResume: false,
                "上次的任务没有记录扫描目录，无法继续。");
        }

        var missing = roots.Where(root => !libraryRootPathExists(root)).ToList();

        if (missing.Count > 0)
        {
            return JobResumeDecision.Yes(
                checkpoint,
                canResume: false,
                $"上次扫描的目录现在打不开了：\n{string.Join("\n", missing)}\n\n" +
                "它可能被移动、重命名，或者所在磁盘没有接上。");
        }

        return JobResumeDecision.Yes(
            checkpoint,
            canResume: true,
            "可以接着上次的位置继续，已经处理过的文件不会重复处理。");
    }
}
