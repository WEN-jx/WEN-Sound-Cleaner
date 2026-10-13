using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WENSoundCleaner.App;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 系统托盘 / 任务进度保护（Stage 9.5 / Patch）新增的对话框的运行时测试。
///
/// ============================================================
/// 【为什么对话框也必须真的开一次】
/// ============================================================
/// XAML 的绑定路径、事件处理器名字、资源引用 —— 全是【运行期才解析的字符串】，
/// 编译期一律不报错。而这两个对话框恰好都很容易写错：
///   · 恢复对话框上有个 ProgressBar，它的 Value 默认是【双向】绑定，
///     接到一个只读属性上就会在 ShowDialog 的瞬间抛异常；
///   · 「继续任务」按钮要按 CanResume 变灰，绑错了就永远可点或永远不可点。
///
/// 所以下面每一条都是「真的把窗口 ShowDialog 出来，再真的点一下按钮」。
/// </summary>
[Collection("UI")]
public sealed class TrayDialogTests
{
    // ================================================================
    // 恢复对话框
    // ================================================================

    [Fact]
    public void ResumeWindow_ContinueButton_ReportsContinue()
    {
        var choice = StaTestHost.RunOnStaThread(() =>
            ShowResumeDialog(Checkpoint(), "继续任务"));

        Assert.Equal(ResumeTaskChoice.Continue, choice);
    }

    [Fact]
    public void ResumeWindow_RestartButton_ReportsRestart()
    {
        var choice = StaTestHost.RunOnStaThread(() =>
            ShowResumeDialog(Checkpoint(), "重新开始"));

        Assert.Equal(ResumeTaskChoice.Restart, choice);
    }

    /// <summary>
    /// 「取消」的语义是「现在不决定」，不是「把上次那个任务丢掉」。
    /// 所以它必须回报 Cancelled —— 调用方据此保留快照，下次启动还会问。
    /// </summary>
    [Fact]
    public void ResumeWindow_CancelButton_ReportsCancelled()
    {
        var choice = StaTestHost.RunOnStaThread(() =>
            ShowResumeDialog(Checkpoint(), "取消"));

        Assert.Equal(ResumeTaskChoice.Cancelled, choice);
    }

    /// <summary>直接关掉窗口（等于按 Esc）也算取消。</summary>
    [Fact]
    public void ResumeWindow_ClosingTheWindow_DefaultsToCancelled()
    {
        var (choice, viewModel) = StaTestHost.RunOnStaThread(() =>
        {
            var decision = JobResumePolicy.Evaluate(Checkpoint(), _ => true);

            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new ResumeTaskWindow(decision) { Owner = owner };

                using var driver = new DialogDriver<ResumeTaskWindow>(owner, closeInsteadOfClick: true);

                dialog.ShowDialog();

                return (dialog.Choice, dialog.ViewModel);
            }
            finally
            {
                owner.Close();
            }
        });

        Assert.Equal(ResumeTaskChoice.Cancelled, choice);

        // 顺便确认窗口上显示的确实是快照里的东西，而不是一堆空白
        Assert.Equal("音效库扫描", viewModel.TaskName);
        Assert.Equal("12,583 / 86,421", viewModel.ProgressText);
    }

    /// <summary>
    /// 不能继续时（例如上次那个盘符现在不在），「继续任务」必须是灰的，
    /// 但窗口仍然要弹出来告诉用户【为什么】——
    /// 否则用户会以为上次那个任务凭空消失了。
    /// </summary>
    [Fact]
    public void ResumeWindow_ContinueButtonIsDisabled_WhenTheTaskCannotBeResumed()
    {
        StaTestHost.RunOnStaThread(() =>
        {
            var decision = JobResumePolicy.Evaluate(Checkpoint(), _ => false);

            Assert.True(decision.ShouldPrompt);
            Assert.False(decision.CanResume);

            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new ResumeTaskWindow(decision) { Owner = owner };

                using var driver = new DialogDriver<ResumeTaskWindow>(owner, "取消");

                dialog.ShowDialog();

                var button = StaTestHost.FindByName<Button>(dialog, "ResumeContinueButton");

                Assert.False(
                    button.IsEnabled,
                    "不能继续的时候「继续任务」必须禁用 —— 点了也没用，只会让用户困惑。");

                // 而且必须把原因写出来
                Assert.Contains("E:\\SFX", dialog.ViewModel.Message, StringComparison.Ordinal);
                Assert.Contains("打不开", dialog.ViewModel.Message, StringComparison.Ordinal);
            }
            finally
            {
                owner.Close();
            }
        });
    }

    [Fact]
    public void ResumeWindow_ShowsEveryFieldFromTheCheckpoint()
    {
        StaTestHost.RunOnStaThread(() =>
        {
            var decision = JobResumePolicy.Evaluate(Checkpoint(), _ => true);

            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new ResumeTaskWindow(decision) { Owner = owner };

                using var driver = new DialogDriver<ResumeTaskWindow>(owner, "取消");

                dialog.ShowDialog();

                var viewModel = dialog.ViewModel;

                Assert.Equal("音效库扫描", viewModel.TaskName);
                Assert.Equal("12,583 / 86,421", viewModel.ProgressText);
                Assert.Equal("正在扫描", viewModel.StageText);
                Assert.Equal("测试音频库", viewModel.LibraryNameText);
                Assert.Equal("E:\\SFX", viewModel.RootPathsText);
                Assert.True(viewModel.CanResume);
                Assert.False(viewModel.IsProgressIndeterminate);
                Assert.Equal(14.56, viewModel.ProgressPercent, 3);
            }
            finally
            {
                owner.Close();
            }
        });
    }

    /// <summary>快照里没有百分比时，进度条显示成不确定状态，而不是假装 0%。</summary>
    [Fact]
    public void ResumeWindow_ShowsAnIndeterminateBarWhenThePercentageIsUnknown()
    {
        var checkpoint = Checkpoint();
        checkpoint.Progress = null;
        checkpoint.TotalFiles = null;

        StaTestHost.RunOnStaThread(() =>
        {
            var decision = JobResumePolicy.Evaluate(checkpoint, _ => true);

            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new ResumeTaskWindow(decision) { Owner = owner };

                using var driver = new DialogDriver<ResumeTaskWindow>(owner, "取消");

                dialog.ShowDialog();

                Assert.True(dialog.ViewModel.IsProgressIndeterminate);
                Assert.Equal("12,583", dialog.ViewModel.ProgressText);
            }
            finally
            {
                owner.Close();
            }
        });
    }

    // ================================================================
    // 首次关闭提示
    // ================================================================

    [Fact]
    public void CloseToTrayHint_ReportsDoNotShowAgain_WhenTheBoxIsChecked()
    {
        var (doNotShowAgain, buttonText) = StaTestHost.RunOnStaThread(() =>
        {
            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new CloseToTrayHintWindow { Owner = owner };

                using var driver = new DialogDriver<CloseToTrayHintWindow>(
                    owner,
                    "知道了",
                    beforeClick: window =>
                        StaTestHost.FindByName<CheckBox>(window, "DoNotShowAgainCheckBox").IsChecked = true);

                dialog.ShowDialog();

                return (dialog.DoNotShowAgain, (string)StaTestHost.FindButtonByContent(dialog, "知道了").Content);
            }
            finally
            {
                owner.Close();
            }
        });

        Assert.True(doNotShowAgain);
        Assert.Equal("知道了", buttonText);
    }

    /// <summary>不勾「不再提示」时，下次点 × 还要再提示一次。</summary>
    [Fact]
    public void CloseToTrayHint_DefaultsToShowingAgainNextTime()
    {
        var doNotShowAgain = StaTestHost.RunOnStaThread(() =>
        {
            var owner = CreateOffscreenOwner();

            try
            {
                var dialog = new CloseToTrayHintWindow { Owner = owner };

                using var driver = new DialogDriver<CloseToTrayHintWindow>(owner, "知道了");

                dialog.ShowDialog();

                return dialog.DoNotShowAgain;
            }
            finally
            {
                owner.Close();
            }
        });

        Assert.False(doNotShowAgain);
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>一份「跑到一半被强杀」留下的快照。</summary>
    private static JobCheckpoint Checkpoint() => new()
    {
        TaskType = JobKind.Scan,
        TaskId = "scan-20260930140305-abc123",
        Status = JobCheckpointStatus.Running,
        StartedAt = new DateTime(2026, 9, 30, 14, 3, 5),
        UpdatedAt = new DateTime(2026, 9, 30, 14, 20, 11),
        LibraryId = 7,
        LibraryName = "测试音频库",
        RootPaths = ["E:\\SFX"],
        TotalFiles = 86421,
        ProcessedFiles = 12583,
        SuccessFiles = 12304,
        FailedFiles = 135,
        SkippedFiles = 73982,
        Progress = 14.56,
        Stage = "正在扫描",
    };

    private static Window CreateOffscreenOwner()
    {
        var owner = new Window
        {
            Title = "测试宿主窗口",
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            Opacity = 0,
            Left = -32000,
            Top = -32000,
        };

        owner.Show();
        return owner;
    }

    /// <summary>把恢复对话框 ShowDialog 出来、点一个按钮、返回用户的选择。</summary>
    private static ResumeTaskChoice ShowResumeDialog(JobCheckpoint checkpoint, string buttonContent)
    {
        var decision = JobResumePolicy.Evaluate(checkpoint, _ => true);

        var owner = CreateOffscreenOwner();

        try
        {
            var dialog = new ResumeTaskWindow(decision) { Owner = owner };

            using var driver = new DialogDriver<ResumeTaskWindow>(owner, buttonContent);

            dialog.ShowDialog();

            Assert.True(driver.Found, $"恢复对话框里找不到文字为「{buttonContent}」的按钮。");

            return dialog.Choice;
        }
        finally
        {
            owner.Close();
        }
    }

    /// <summary>
    /// 模态对话框驱动器。
    ///
    /// ============================================================
    /// 【为什么需要它】
    /// ============================================================
    /// <c>ShowDialog()</c> 会推一个【嵌套消息循环】，测试线程就卡在那儿了 ——
    /// 既没有结果也没有报错。这个类用 <see cref="DispatcherTimer"/>
    /// 在消息循环里等窗口出现，出现之后模拟用户点按钮，然后让流程继续。
    ///
    /// 它做的正是用户的手会做的事，只不过点击是测试发起的。
    /// 也正因为走的是真的按钮 Click 事件，XAML 里
    /// <c>Click="Xxx_Click"</c> 的名字写错了会当场暴露。
    /// </summary>
    private sealed class DialogDriver<TWindow> : IDisposable
        where TWindow : Window
    {
        private readonly Window _owner;
        private readonly string? _buttonContent;
        private readonly Action<TWindow>? _beforeClick;
        private readonly bool _closeInsteadOfClick;
        private readonly DispatcherTimer _timer;

        public DialogDriver(
            Window owner,
            string? buttonContent = null,
            Action<TWindow>? beforeClick = null,
            bool closeInsteadOfClick = false)
        {
            _owner = owner;
            _buttonContent = buttonContent;
            _beforeClick = beforeClick;
            _closeInsteadOfClick = closeInsteadOfClick;

            _timer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(30),
            };

            _timer.Tick += OnTick;
            _timer.Start();
        }

        /// <summary>窗口出现过、并且已经被操作过了。</summary>
        public bool Found { get; private set; }

        public void Dispose() => _timer.Stop();

        private void OnTick(object? sender, EventArgs e)
        {
            if (Found)
            {
                return;
            }

            var dialog = _owner.OwnedWindows.OfType<TWindow>().FirstOrDefault(window => window.IsLoaded);

            if (dialog is null)
            {
                return;
            }

            Found = true;
            _timer.Stop();

            _beforeClick?.Invoke(dialog);

            if (_closeInsteadOfClick)
            {
                dialog.Close();
                return;
            }

            StaTestHost.Click(StaTestHost.FindButtonByContent(dialog, _buttonContent!));
        }
    }
}
