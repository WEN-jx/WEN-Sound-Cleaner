using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 恢复对话框上用户按了哪个按钮。
///
/// 用 enum 而不是 bool / DialogResult，是因为这里【有三个】互不相同的结局，
/// 而且「取消」和「关掉对话框」必须是同一个意思：
///   · 继续任务 —— 接着上次的位置跑；
///   · 重新开始 —— 丢掉「上次停在哪」这条线索，从头扫（数据库里的结果不动）；
///   · 取消     —— 现在不决定，快照留着，下次启动还会问。
/// 如果把「取消」写成 DialogResult=false 而不留痕，调用方就没法区分
/// 「用户选择了取消」和「窗口因为别的原因关掉了」。
/// </summary>
public enum ResumeTaskChoice
{
    /// <summary>取消 / 直接关掉窗口：什么都不改变。</summary>
    Cancelled = 0,

    /// <summary>接着上次的位置继续。</summary>
    Continue,

    /// <summary>丢掉上次的进度线索，重新开始。</summary>
    Restart,
}

/// <summary>
/// 恢复对话框要显示的全部内容。
///
/// 它只把 <see cref="JobResumeDecision"/> 翻译成一行行给用户看的文字，
/// 自己【不做任何判断】—— 「能不能继续」「为什么不能」都是
/// Core 里的 <see cref="JobResumePolicy"/> 算好的。
/// 视图模型一旦开始自己判断这些，界面和业务规则就会各说各话。
/// </summary>
public sealed class ResumeTaskViewModel
{
    public ResumeTaskViewModel(JobResumeDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        CanResume = decision.CanResume;
        Message = decision.Message;

        var checkpoint = decision.Checkpoint;

        TaskName = checkpoint?.DisplayName ?? "后台任务";
        ProgressText = checkpoint?.ProgressText ?? "—";
        StageText = string.IsNullOrWhiteSpace(checkpoint?.Stage) ? "—" : checkpoint!.Stage;
        LibraryNameText = string.IsNullOrWhiteSpace(checkpoint?.LibraryName) ? "—" : checkpoint!.LibraryName;

        var roots = checkpoint?.RootPaths ?? [];
        RootPathsText = roots.Count == 0 ? "—" : string.Join("\n", roots);

        StartedAtText = checkpoint is null
            ? "—"
            : checkpoint.StartedAt.ToString("yyyy-MM-dd HH:mm:ss");

        UpdatedAtText = checkpoint is null
            ? "—"
            : checkpoint.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss");

        // 进度条只在总数已知、而且快照里真的记了百分比时才显示；
        // 否则显示成不确定状态，而不是假装「0%」。
        ProgressPercent = checkpoint?.Progress ?? 0;
        HasProgressPercent = checkpoint?.Progress is not null;
    }

    /// <summary>能不能真的接着跑。false 时「继续任务」按钮是灰的。</summary>
    public bool CanResume { get; }

    /// <summary>给用户看的说明：为什么能继续，或者为什么不能。</summary>
    public string Message { get; }

    /// <summary>任务名（例如「音效库扫描」）。</summary>
    public string TaskName { get; }

    /// <summary>进度文字（例如「12,583 / 86,421」）。</summary>
    public string ProgressText { get; }

    /// <summary>快照里记的进度百分比。</summary>
    public double ProgressPercent { get; }

    /// <summary>快照里有没有百分比。没有的话进度条显示成不确定状态。</summary>
    public bool HasProgressPercent { get; }

    /// <summary>进度条是不是「不确定」状态（没有百分比时）。</summary>
    public bool IsProgressIndeterminate => !HasProgressPercent;

    /// <summary>上次停在哪一个阶段（例如「正在扫描」）。</summary>
    public string StageText { get; }

    /// <summary>音频库名字。</summary>
    public string LibraryNameText { get; }

    /// <summary>扫描目录，一行一个。</summary>
    public string RootPathsText { get; }

    /// <summary>任务开始时间。</summary>
    public string StartedAtText { get; }

    /// <summary>快照最后一次落盘的时间（约等于「上次跑到什么时候」）。</summary>
    public string UpdatedAtText { get; }
}
