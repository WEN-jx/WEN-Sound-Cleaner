using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WENSoundCleaner.Core.Restore;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 6-C：用户授权界面。
///
/// ============================================================
/// 【这一组测试守的是「用户的权利」，不是「功能有没有实现」】
/// ============================================================
/// Platform 上处于 <c>WaitingForUser</c> 的任务，用 <c>ListPendingTasks</c> 看不到 ——
/// 没有界面，用户就永远没有机会批准它们，那些任务会一直卡着。
/// 但反过来说，这个界面一旦写松了，就会变成「外部应用通过 Cleaner 动用户文件」的入口。
///
/// 所以这里要钉住的四件事：
///   1. **批准之前一个文件都不许动** —— 而且「点批准」本身也不能动；
///   2. **没有默认批准** —— 必须再点一次「确认执行」；
///   3. **状态文字不许撒谎** —— 用户决定之前绝不能出现「已完成」；
///   4. **连不上 Platform 时如实说**，不是静默当作成功。
///
/// ⚠️ 全部使用临时数据目录 + 假回收站，绝不碰真实数据目录、真实库、真实管道。
/// </summary>
[Collection("UI")]
public sealed class PlatformAuthorizationUiTests
{
    // ================================================================
    // 一、视图模型层（不需要开窗口，用假的清单来源）
    // ================================================================

    [Fact]
    public void BeginApprove_OnlyAsksForConfirmation_AndCallsNothing()
    {
        // ⭐⭐ 这是整个 Stage 6-C 最要紧的一条：
        //    「点批准」和「执行」必须是两件事。第一次点击只能把确认框显示出来。
        var center = new FakeTaskCenter();
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        viewModel.BeginApprove(row);

        Assert.True(row.IsConfirming, "点了「批准并执行」之后必须进入二次确认。");
        Assert.Equal(0, center.ApproveCalls);
        Assert.Equal(1, viewModel.AwaitingCount);
        Assert.True(viewModel.HasAwaitingTasks);
    }

    [Fact]
    public void CancelApprove_LeavesEverythingExactlyAsItWas()
    {
        var center = new FakeTaskCenter();
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        viewModel.BeginApprove(row);
        viewModel.CancelApprove(row);

        Assert.False(row.IsConfirming);
        Assert.Equal(0, center.ApproveCalls);
        Assert.Equal(0, center.RejectCalls);
        Assert.Equal(1, viewModel.AwaitingCount);
        Assert.Equal(string.Empty, viewModel.StatusText);
    }

    [Fact]
    public async Task ConfirmApprove_ForwardsExactlyOnce_AndDropsTheEntryWhenDone()
    {
        var center = new FakeTaskCenter { ApproveMessage = "已批准：移动了 1 个文件。" };
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        viewModel.BeginApprove(row);
        await viewModel.ApproveAsync(row);

        Assert.Equal(1, center.ApproveCalls);
        Assert.Equal("task-1", center.LastApprovedId);

        // 清单是权威来源：执行掉的那条会从里面消失。
        Assert.Empty(viewModel.Tasks);
        Assert.Equal(0, viewModel.AwaitingCount);

        // 结果必须如实转述给用户。
        Assert.Equal("已批准：移动了 1 个文件。", viewModel.StatusText);
        Assert.True(viewModel.HasStatus);
    }

    [Fact]
    public async Task Reject_NeverApproves_AndSaysSo()
    {
        var center = new FakeTaskCenter { RejectMessage = "已拒绝，任务已取消。" };
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        await viewModel.RejectAsync(row);

        Assert.Equal(1, center.RejectCalls);
        Assert.Equal(0, center.ApproveCalls);
        Assert.Equal("task-1", center.LastRejectedId);
        Assert.Equal("已拒绝，任务已取消。", viewModel.StatusText);
    }

    [Fact]
    public async Task WhenPlatformCannotBeReached_TheEntryStays_AndTheUserIsTold()
    {
        // 产品硬约束 ④ + 界面诚实：连不上就说连不上，
        // 而且**清单必须留着** —— 否则这条任务在 Platform 上永远卡住。
        var center = new FakeTaskCenter
        {
            ApproveOutcome = PlatformAuthorizationOutcome.Unavailable,
            ApproveMessage = "当前没有连上 WEN Audio Platform，无法批准任务（清单会保留，稍后可以再试）。",
            RemoveOnDecide = false,
        };

        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        await viewModel.ApproveAsync(row);

        Assert.Single(viewModel.Tasks);
        Assert.Equal(1, viewModel.AwaitingCount);
        Assert.Contains("无法批准", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("清单会保留", viewModel.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusText_NeverClaimsCompletion_BeforeTheUserDecides()
    {
        // ⭐ 施工单明确禁止「把任务已收到显示为任务已完成」。
        //    这条断言直接检查那句话本身，而不是检查它有没有被渲染出来。
        var center = new FakeTaskCenter();
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        Assert.Contains("等待你的决定", row.StatusText, StringComparison.Ordinal);
        Assert.Contains("尚未执行", row.StatusText, StringComparison.Ordinal);

        Assert.DoesNotContain("已完成", row.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("已处理", row.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("已收到", row.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Row_ExposesEverythingTheUserNeedsToMakeADecision()
    {
        var center = new FakeTaskCenter();
        center.Seed(NewTask(
            "task-abc",
            source: "wen.audio-bus",
            sourcePath: @"H:\SFX\A\kick.wav",
            targetPath: @"H:\SFX\B\kick.wav"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        Assert.Equal("移动文件", row.TypeText);
        Assert.Equal("wen.audio-bus", row.SourceApplicationText);
        Assert.Contains("确认", row.ReasonText, StringComparison.Ordinal);
        Assert.NotEqual("—", row.WaitingSinceText);

        var asset = Assert.Single(row.Assets);
        Assert.Equal(@"H:\SFX\A\kick.wav", asset.SourceText);
        Assert.Equal(@"H:\SFX\B\kick.wav", asset.TargetText);
        Assert.True(asset.HasTarget);

        // 风险说明必须同时说清「批准之后会怎样」和「现在什么都没发生」。
        Assert.Contains("移动", row.RiskText, StringComparison.Ordinal);
        Assert.Contains("在此之前不会", row.RiskText, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutPlatform_TheSectionNeverShows()
    {
        // 产品硬约束 ① / ②：没接入时界面上【一个像素都不该多】。
        using var viewModel = new PlatformAuthorizationViewModel(center: null);

        Assert.False(viewModel.IsAvailable);
        Assert.False(viewModel.ShowSection);
        Assert.Equal(0, viewModel.AwaitingCount);
        Assert.Empty(viewModel.Tasks);
    }

    [Fact]
    public void AwaitingListChanged_IsPickedUp_AndConfirmationSurvivesARefresh()
    {
        // ⚠️ 这条守的是一个很容易写错的地方：
        //    刷新时如果重建行对象，「点了批准、确认框一闪就没了」——
        //    因为 IsConfirming 被新对象顶掉了。
        var center = new FakeTaskCenter();
        center.Seed(NewTask("task-1"));

        using var viewModel = new PlatformAuthorizationViewModel(center);
        var row = Assert.Single(viewModel.Tasks);

        viewModel.BeginApprove(row);
        Assert.True(row.IsConfirming);

        // 后台线程通知「清单变了」（这里只是同一个清单再来一次）。
        center.RaiseChanged();

        var afterRefresh = Assert.Single(viewModel.Tasks);
        Assert.Same(row, afterRefresh);
        Assert.True(afterRefresh.IsConfirming, "刷新把用户的二次确认状态抹掉了。");

        // 再来一条新的，两条都要在。
        center.Seed(NewTask("task-2"));
        Assert.Equal(2, viewModel.AwaitingCount);
    }

    [Fact]
    public void Dispose_StopsListeningToTheCenter()
    {
        var center = new FakeTaskCenter();
        center.Seed(NewTask("task-1"));

        var viewModel = new PlatformAuthorizationViewModel(center);
        Assert.Equal(1, viewModel.AwaitingCount);

        viewModel.Dispose();

        // 释放之后再变化也不该被处理（而且不能抛）。
        center.Seed(NewTask("task-2"));

        Assert.Equal(1, viewModel.AwaitingCount);
    }

    // ================================================================
    // 二、真界面（WPF）—— 用**生产接线**跑通「清单 → 面板 → 点击」
    // ================================================================

    [Fact]
    public void TaskCenter_ShowsTheAwaitingTask_WithSourceTypePathsAndRisk()
    {
        using var temp = new TempDataRoot();

        var source = CreateSourceFile(temp);
        var services = BuildServicesWithAwaitingTask(temp, source, @"H:\SFX\B\kick.wav");

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                var section = SectionOf(window);

                Assert.Equal(Visibility.Visible, section.Visibility);

                var texts = StaTestHost.FindAll<TextBlock>(section)
                    .Select(block => block.Text)
                    .ToList();

                Assert.Contains("等待你授权的任务", texts);
                Assert.Contains("移动文件", texts);
                Assert.Contains("wen.audio-bus", texts);
                Assert.Contains(texts, text => text.Contains(source, StringComparison.Ordinal));
                Assert.Contains(texts, text => text.Contains(@"H:\SFX\B\kick.wav", StringComparison.Ordinal));
                Assert.Contains(texts, text => text.Contains("在此之前不会", StringComparison.Ordinal));

                // 顶栏入口要把「有人在等你批准」说出来。
                Assert.Contains("待授权 1", viewModel.TaskEntryText, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TaskCenter_FirstClickOnApprove_OnlyShowsTheConfirmation_AndTouchesNoFile()
    {
        using var temp = new TempDataRoot();

        var source = CreateSourceFile(temp);
        var target = @"H:\SFX\B\kick.wav";
        var services = BuildServicesWithAwaitingTask(temp, source, target);

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                var row = Assert.Single(viewModel.PlatformAuthorization.Tasks);
                var section = SectionOf(window);

                // 默认状态：没有在确认，也没有任何决定。
                Assert.False(row.IsConfirming);
                Assert.False(row.HasDecision);

                StaTestHost.Click(StaTestHost.FindButtonByContent(section, "批准并执行"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));

                Assert.True(row.IsConfirming, "第一次点击必须只是把二次确认显示出来。");

                // ⭐⭐ 文件一个字节都没动，而且连「去连 Platform」都没发生
                //    （真发生的话会写一条「无法批准」的反馈）。
                Assert.True(File.Exists(source), "点「批准并执行」不能动源文件。");
                Assert.False(File.Exists(target), "点「批准并执行」不能创建目标文件。");
                Assert.Equal(string.Empty, viewModel.PlatformAuthorization.StatusText);
                Assert.Single(viewModel.PlatformAuthorization.Tasks);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TaskCenter_CancelInTheConfirmation_LeavesTheTaskWaiting()
    {
        using var temp = new TempDataRoot();

        var source = CreateSourceFile(temp);
        var services = BuildServicesWithAwaitingTask(temp, source, @"H:\SFX\B\kick.wav");

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                var row = Assert.Single(viewModel.PlatformAuthorization.Tasks);
                var section = SectionOf(window);

                StaTestHost.Click(StaTestHost.FindButtonByContent(section, "批准并执行"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(row.IsConfirming);

                // ⚠️ 全窗口里「取消」这个名字有五个（扫描 / Hash / 清理 / 恢复…），
                //    所以必须在授权段落【内部】找，否则会点到别的按钮上 ——
                //    而那种失败看起来会像「取消没生效」，非常难查。
                StaTestHost.Click(StaTestHost.FindButtonByContent(section, "取消"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));

                Assert.False(row.IsConfirming, "点「取消」必须退出二次确认。");
                Assert.True(File.Exists(source));
                Assert.Equal(string.Empty, viewModel.PlatformAuthorization.StatusText);
                Assert.Single(viewModel.PlatformAuthorization.Tasks);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TaskCenter_ConfirmExecute_ReportsOffline_InsteadOfPretendingSuccess()
    {
        // ⚠️ 本机没有 Platform Host，所以「确认执行」一定会走到
        //    「连不上 → 如实回报」这条路径。这正是要守的东西：
        //    连不上时**清单必须保留**、**必须说清楚**，而不是静默当作成功
        //    （静默当作成功 = 那条任务在 Platform 上永远卡着，而用户以为处理过了）。
        using var temp = new TempDataRoot();

        var source = CreateSourceFile(temp);
        var services = BuildServicesWithAwaitingTask(temp, source, @"H:\SFX\B\kick.wav");

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                var row = Assert.Single(viewModel.PlatformAuthorization.Tasks);
                var section = SectionOf(window);

                StaTestHost.Click(StaTestHost.FindButtonByContent(section, "批准并执行"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(row.IsConfirming);

                StaTestHost.Click(StaTestHost.FindButtonByContent(section, "确认执行"));
                StaTestHost.WaitUntil(
                    () => viewModel.PlatformAuthorization.HasStatus,
                    "「确认执行」之后要给出反馈");

                Assert.Contains(
                    "无法批准",
                    viewModel.PlatformAuthorization.StatusText,
                    StringComparison.Ordinal);

                // 没有连上 ⇒ 什么都没执行，清单也还在。
                Assert.Single(viewModel.PlatformAuthorization.Tasks);
                Assert.True(File.Exists(source));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TaskCenter_Reject_SaysItIsOffline_AndNeverTouchesTheFile()
    {
        using var temp = new TempDataRoot();

        var source = CreateSourceFile(temp);
        var services = BuildServicesWithAwaitingTask(temp, source, @"H:\SFX\B\kick.wav");

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                StaTestHost.Click(StaTestHost.FindButtonByContent(SectionOf(window), "拒绝"));
                StaTestHost.WaitUntil(
                    () => viewModel.PlatformAuthorization.HasStatus,
                    "「拒绝」之后要给出反馈");

                Assert.Contains(
                    "无法拒绝",
                    viewModel.PlatformAuthorization.StatusText,
                    StringComparison.Ordinal);

                Assert.True(File.Exists(source), "「拒绝」永远不能动文件。");
                Assert.Single(viewModel.PlatformAuthorization.Tasks);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TaskCenter_HidesTheSection_AndTheBadge_WhenPlatformIsNotEnabled()
    {
        // 产品硬约束 ①：默认关闭时必须保持原有单机行为。
        using var temp = new TempDataRoot();

        var paths = new AppPaths(temp.Root);
        paths.EnsureDirectoriesCreated();

        // ⚠️ 刻意【不】写 platform-settings.json，并把待授权清单留在磁盘上 ——
        //    这一条要证明的正是「没有接入时，磁盘上有清单也不会显示出来」。
        var store = new PlatformAwaitingStore(paths.PlatformAwaitingFile);
        store.Add(NewTask("task-should-not-show"));

        var services = AppServices.CreateFromSettings(
            paths,
            new FakeRecycleBinService(),
            new RecycleBinLayout("S-1-5-21-0-0-0-1001"));

        temp.Database = services.Database;

        Assert.Null(services.Platform);

        StaTestHost.RunOnStaThread(() =>
        {
            var (window, viewModel) = OpenTaskCenter(services);

            try
            {
                var section = SectionOf(window);

                Assert.NotEqual(Visibility.Visible, section.Visibility);
                Assert.False(viewModel.PlatformAuthorization.ShowSection);
                Assert.Equal(0, viewModel.PlatformAuthorization.AwaitingCount);

                // 顶栏入口必须还是那个安静的小点。
                Assert.Equal("●", viewModel.TaskEntryText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainWindow_TopLevelGridStillHasExactlyFourRows()
    {
        // ⚠️ 施工单：授权界面【不得】改动顶层 Grid 的行结构。
        //    这条断言把「往顶层加一行」这种改动直接挡在门外。
        using var temp = new TempDataRoot();

        var services = AppServices.Create(
            new AppPaths(temp.Root), new FakeRecycleBinService(), TempDataRoot.JournalMode);

        temp.Database = services.Database;

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(services);

            try
            {
                window.Show();

                var root = Assert.IsType<Grid>(window.Content);

                Assert.Equal(4, root.RowDefinitions.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static PlatformAwaitingTask NewTask(
        string taskId,
        string source = "wen.audio-bus",
        string sourcePath = @"H:\SFX\A\kick.wav",
        string targetPath = @"H:\SFX\B\kick.wav") =>
        new(
            taskId,
            TaskType.MoveAsset,
            source,
            "移动文件会改动磁盘上的内容，需要你确认后才会执行。",
            new DateTimeOffset(2026, 10, 13, 9, 30, 0, TimeSpan.Zero),
            [new PlatformAwaitingAsset("asset:01", LocalFileId: null, sourcePath, targetPath, Note: null)]);

    /// <summary>在临时目录里造一个真的源文件，用来断言「一动没动」。</summary>
    private static string CreateSourceFile(TempDataRoot temp)
    {
        var directory = Path.Combine(temp.Root, "lib");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, "kick.wav");
        File.WriteAllBytes(path, [0x52, 0x49, 0x46, 0x46, 0x00, 0x01, 0x02, 0x03]);

        return path;
    }

    /// <summary>
    /// 建一套**已启用 Platform** 的服务，并把一条待授权任务写进落盘清单。
    ///
    /// ⚠️ 走的是 <see cref="AppServices.CreateFromSettings"/> ——
    ///    也就是生产启动那条路径。清单由真实的
    ///    <see cref="PlatformAwaitingStore"/> 落盘、由真实的
    ///    <c>PlatformGateway</c> 读回来，中间没有任何假实现。
    /// </summary>
    private static AppServices BuildServicesWithAwaitingTask(
        TempDataRoot temp, string sourcePath, string targetPath)
    {
        var paths = new AppPaths(temp.Root);
        paths.EnsureDirectoriesCreated();

        var settings = new PlatformSettingsStore(paths.PlatformSettingsFile);

        if (!settings.Save(new PlatformSettings { Enabled = true }))
        {
            throw new InvalidOperationException("写入临时 platform-settings.json 失败。");
        }

        var store = new PlatformAwaitingStore(paths.PlatformAwaitingFile);

        if (!store.Add(NewTask("task-6c-0001", sourcePath: sourcePath, targetPath: targetPath)))
        {
            throw new InvalidOperationException("写入临时 platform-awaiting.json 失败。");
        }

        var services = AppServices.CreateFromSettings(
            paths,
            new FakeRecycleBinService(),
            new RecycleBinLayout("S-1-5-21-0-0-0-1001"));

        temp.Database = services.Database;

        if (services.Platform is null)
        {
            throw new InvalidOperationException("配置写着 enabled=true，却没有建出网关。");
        }

        return services;
    }

    /// <summary>开窗口并把后台任务面板打开（授权段落只在面板可见时才真正生成控件）。</summary>
    private static (MainWindow Window, MainViewModel ViewModel) OpenTaskCenter(AppServices services)
    {
        var window = MainWindowSmokeTests.CreateWindow(services);
        var viewModel = (MainViewModel)window.DataContext;

        window.Show();

        // ⚠️ 必须先打开面板：面板默认是 Collapsed，而 Collapsed 的元素
        //    不参与布局 ⇒ ItemsControl 不会生成任何项容器 ⇒
        //    里面的按钮根本不在视觉树里，后面的查找会直接抛「找不到」。
        viewModel.Shell.Open(ShellPanel.TaskCenter);
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

        return (window, viewModel);
    }

    /// <summary>授权段落本身（搜索按钮时用它做范围）。</summary>
    private static StackPanel SectionOf(DependencyObject window) =>
        StaTestHost.FindByName<StackPanel>(window, "PlatformAuthorizationSection");

    /// <summary>
    /// 假的待授权清单来源。
    ///
    /// 它让「点一下到底调没调用 Core」这件事变成可以直接计数的断言 ——
    /// 比「看看文件有没有被搬走」精确得多。
    /// </summary>
    private sealed class FakeTaskCenter : IPlatformTaskCenter
    {
        private readonly List<PlatformAwaitingTask> _items = [];

        public int ApproveCalls { get; private set; }

        public int RejectCalls { get; private set; }

        public string? LastApprovedId { get; private set; }

        public string? LastRejectedId { get; private set; }

        public PlatformAuthorizationOutcome ApproveOutcome { get; set; } =
            PlatformAuthorizationOutcome.Executed;

        public string ApproveMessage { get; set; } = "已批准并执行完成。";

        public PlatformAuthorizationOutcome RejectOutcome { get; set; } =
            PlatformAuthorizationOutcome.Rejected;

        public string RejectMessage { get; set; } = "已拒绝，任务已取消。";

        /// <summary>处理完之后要不要把这条从清单里移掉（模拟 Core 的行为）。</summary>
        public bool RemoveOnDecide { get; set; } = true;

        public IReadOnlyList<PlatformAwaitingTask> AwaitingTasks => [.. _items];

        public event EventHandler? AwaitingTasksChanged;

        public void Seed(params PlatformAwaitingTask[] tasks)
        {
            _items.AddRange(tasks);
            RaiseChanged();
        }

        public void RaiseChanged() => AwaitingTasksChanged?.Invoke(this, EventArgs.Empty);

        public Task<PlatformAuthorizationDecision> ApproveAsync(
            string taskId, CancellationToken ct = default)
        {
            ApproveCalls++;
            LastApprovedId = taskId;

            if (RemoveOnDecide)
            {
                _items.RemoveAll(task => string.Equals(task.TaskId, taskId, StringComparison.Ordinal));
            }

            return Task.FromResult(new PlatformAuthorizationDecision(ApproveOutcome, ApproveMessage));
        }

        public Task<PlatformAuthorizationDecision> RejectAsync(
            string taskId, CancellationToken ct = default)
        {
            RejectCalls++;
            LastRejectedId = taskId;

            if (RemoveOnDecide)
            {
                _items.RemoveAll(task => string.Equals(task.TaskId, taskId, StringComparison.Ordinal));
            }

            return Task.FromResult(new PlatformAuthorizationDecision(RejectOutcome, RejectMessage));
        }
    }
}
