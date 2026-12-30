using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.App;

/// <summary>
/// 启动时的「上次任务没做完」询问窗口。
///
/// 只做两件事：把 Core 算好的判断交给视图模型去排版、把用户的选择变成
/// <see cref="Choice"/>。它【不】自己去读快照文件，也【不】自己决定
/// 「能不能继续」—— 那些是 <see cref="JobResumePolicy"/> 的职责。
///
/// <c>ShowDialog()</c> 之后调用方读 <see cref="Choice"/>：
/// 它比 DialogResult 多带一个维度，因为这里有三个互不相同的结局
/// （继续 / 重新开始 / 取消），而 DialogResult 只有 true/false。
/// </summary>
public partial class ResumeTaskWindow : Window
{
    public ResumeTaskWindow(JobResumeDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ViewModel = new ResumeTaskViewModel(decision);
        DataContext = ViewModel;
    }

    /// <summary>这个窗口上显示的内容。</summary>
    public ResumeTaskViewModel ViewModel { get; }

    /// <summary>用户按了哪个按钮。默认是「取消」（包括直接关掉窗口 / 按 Esc）。</summary>
    public ResumeTaskChoice Choice { get; private set; } = ResumeTaskChoice.Cancelled;

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = ResumeTaskChoice.Continue;
        DialogResult = true;
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = ResumeTaskChoice.Restart;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        // 「取消」的语义是「现在不决定」，不是「把上次那个任务丢掉」。
        // 所以这里只关窗口，快照原封不动地留在磁盘上，下次启动还会问。
        Choice = ResumeTaskChoice.Cancelled;
        DialogResult = false;
    }
}
