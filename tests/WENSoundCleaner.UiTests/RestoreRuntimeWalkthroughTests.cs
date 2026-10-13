using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WENSoundCleaner.App;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 8 的【真实 WPF 运行时流程】测试：从界面点「恢复文件…」一路走到结果窗口。
///
/// ============================================================
/// 【为什么非要在真窗口里走一遍】
/// ============================================================
/// Core 那 54 个 RestoreService 测试证明的是「撤销逻辑对」。它们证明不了：
///   · 「恢复文件…」这个按钮真的连在 <c>RestoreFilesButton_Click</c> 上吗？
///   · 下拉框真的能看到 Stage 7 留下的那一批吗？选中的东西真的回写到视图模型了吗？
///   · 确认窗口真的弹出来了吗？上面真的写着「能恢复几个」吗？
///   · 最后那个按钮上写的真的是「恢复文件」吗？
///   · 恢复完之后重复组真的自己回来了吗（不需要重启程序）？
/// 这些全是运行期才解析的绑定和事件，编译器一个字都不会检查。
///
/// ============================================================
/// 【为什么清理那一步不在这个测试里点按钮】
/// ============================================================
/// Stage 7 的「点按钮 + 模态确认窗口 + 结果窗口」已经由
/// <c>CleanupRuntimeWalkthroughTests</c> 完整覆盖过了，再点一遍没有新信息。
/// 而且这里必须在开窗口【之前】把清理做完：清理那几步要 await，
/// 在 STA 线程上用 <c>GetAwaiter().GetResult()</c> 去等会直接死锁
/// （续体要回投到被阻塞的那个线程上）。
/// 所以这里用真实的 Core 服务做一次真实的清理，把注意力全留给 Stage 8 的界面。
///
/// ============================================================
/// 【模态窗口怎么测】
/// ============================================================
/// 「恢复文件…」会 <c>ShowDialog()</c> —— 模态窗口自己推一个嵌套消息循环，
/// 测试会直接卡死在那儿。所以这里用一个 <see cref="DispatcherTimer"/>：
/// 它在消息循环里跑，等确认窗口出现、把它上面的数字记下来、再模拟用户点按钮。
///
/// ============================================================
/// 【它会对磁盘做什么】
/// ============================================================
/// 全程在临时目录里：临时数据目录 + 临时音频目录 + 临时「假回收站」目录。
/// 回收站实现是 <see cref="SimulatedRecycleBinService"/> —— 它真的会把文件
/// 搬进那个临时目录，但那个目录测试结束就整个删掉。
///
/// 【不会】碰用户真实的回收站，【不会】碰 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
[Collection("UI")]
public sealed class RestoreRuntimeWalkthroughTests
{
    /// <summary>要清理的那一组。</summary>
    private const string CleanedGroupPrefix = "alpha";

    /// <summary>不动的那一组 —— 用来验证「没被碰过的组一直还在」。</summary>
    private const string UntouchedGroupPrefix = "bravo";

    // ================================================================
    // 一、完整走一遍：界面恢复 → 文件回到原位、重复组自己回来
    // ================================================================

    [Fact]
    public async Task Stage8Walkthrough_RestoreBringsTheRecycledCopiesBack()
    {
        using var fixture = new DuplicateFixture(simulateRecycleBin: true);
        var scenario = await RecycleOneGroupAsync(fixture);

        var observed = StaTestHost.RunOnStaThread(
            () => WalkThrough(fixture, scenario, confirmRestore: true),
            TimeSpan.FromMinutes(5));

        // 绑定一条都不许错 —— 绑定失败不会崩，只会让界面安静地空着
        Assert.Empty(observed.BindingErrors);

        // ---------- 磁盘：文件真的回来了，而且内容一模一样 ----------
        Assert.Equal(2, scenario.RecycledPaths.Count);
        Assert.All(scenario.RecycledPaths, path => Assert.True(File.Exists(path)));

        foreach (var path in scenario.RecycledPaths)
        {
            Assert.Equal(scenario.OriginalBytes[path], File.ReadAllBytes(path));
            Assert.Equal("ACTIVE", fixture.StatusOfPath(path));
        }

        // 保留的那一份从头到尾没被动过
        Assert.Equal("ACTIVE", fixture.StatusOfPath(scenario.KeptPath));

        // ---------- 界面上看到的东西 ----------
        Assert.NotNull(observed.ConfirmViewModel);
        Assert.Equal("2 个", observed.ConfirmViewModel!.ReadyCountText);
        Assert.Equal("恢复文件", observed.ConfirmButtonText);
        Assert.Equal("取消", observed.CancelButtonText);

        Assert.NotNull(observed.ResultViewModel);
        Assert.Equal("2 个", observed.ResultViewModel!.RestoredCountText);
        Assert.Equal("0 个", observed.ResultViewModel.FailedCountText);
        Assert.False(observed.ResultViewModel.HasIssues);
        Assert.Equal("全部完成：2 个文件已恢复到原来的位置。", observed.ResultViewModel.HeadlineText);

        // ---------- 数据库：RESTORE 记录写进去了，而且只有这一种类型 ----------
        Assert.Equal(2, observed.RestoreOperationCount);
        Assert.Equal(["RESTORE"], observed.RestoreOperationTypes);

        // ---------- 重复组【自己回来了】 ----------
        // 恢复之前：被清理的那一组只剩保留的一份，已经不是重复组（只有 1 组）。
        // 恢复之后：又变回 3 份 —— 靠的是 Stage 5 那条 SQL，界面没有手工造过任何组。
        Assert.Equal(1, observed.GroupCountBeforeRestore);
        Assert.Equal(2, observed.GroupCountAfterRestore);

        // ---------- 可撤销列表：这一批已经恢复干净，不该再出现 ----------
        Assert.Equal(0, observed.BatchCountAfterRestore);
    }

    // ================================================================
    // 二、在确认窗口里点取消 → 什么都没发生
    // ================================================================

    [Fact]
    public async Task Stage8Walkthrough_CancelInTheConfirmWindow_ChangesNothingAtAll()
    {
        using var fixture = new DuplicateFixture(simulateRecycleBin: true);
        var scenario = await RecycleOneGroupAsync(fixture);

        var observed = StaTestHost.RunOnStaThread(
            () => WalkThrough(fixture, scenario, confirmRestore: false),
            TimeSpan.FromMinutes(5));

        Assert.Empty(observed.BindingErrors);

        // ---------- 确认窗口确实出现过，而且数字是对的 ----------
        Assert.NotNull(observed.ConfirmViewModel);
        Assert.Equal("2 个", observed.ConfirmViewModel!.ReadyCountText);
        Assert.Equal("恢复文件", observed.ConfirmButtonText);
        Assert.Equal("取消", observed.CancelButtonText);

        // ---------- 但一个文件都没被恢复 ----------
        Assert.All(scenario.RecycledPaths, path => Assert.False(File.Exists(path)));
        Assert.All(scenario.RecycledPaths, path => Assert.Equal("DELETED", fixture.StatusOfPath(path)));

        // 回收站里的 $R 也一个都没少
        Assert.Equal(0, observed.DataCountDelta);

        // 没有写任何 RESTORE 记录
        Assert.Equal(0, observed.RestoreOperationCount);

        // 重复组没变：那一组仍然只剩保留的一份
        Assert.Equal(1, observed.GroupCountAfterRestore);

        // 可撤销的那一批还在（用户随时可以再来一次）
        Assert.Equal(1, observed.BatchCountAfterRestore);

        // 界面回到「已取消」
        Assert.Equal("已取消，没有对任何文件做任何操作。", observed.RestoreStatusText);
    }

    // ================================================================
    // 场景搭建（在开窗口之前完成，避免 STA 线程上 await 死锁）
    // ================================================================

    /// <summary>
    /// 造两个重复组，每组 3 份；用【真实的 CleanupService】把其中一组的
    /// 两个副本送进【假回收站】（真的搬走文件、真的写 $I）。
    /// </summary>
    private static async Task<RecycleScenario> RecycleOneGroupAsync(DuplicateFixture fixture)
    {
        foreach (var (prefix, fill) in new[]
                 {
                     (CleanedGroupPrefix, (byte)1),
                     (UntouchedGroupPrefix, (byte)2),
                 })
        {
            fixture.CreateCopies(prefix, count: 3, size: 2048, fill: fill);
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var keptPath = Path.Combine(fixture.AudioDirectory, CleanedGroupPrefix + "_0.wav");
        var keptId = fixture.IdOfPath(keptPath);
        var hash = fixture.HashOfPath(keptPath);

        var recycledPaths = new[]
        {
            Path.Combine(fixture.AudioDirectory, CleanedGroupPrefix + "_1.wav"),
            Path.Combine(fixture.AudioDirectory, CleanedGroupPrefix + "_2.wav"),
        };

        var originalBytes = recycledPaths.ToDictionary(
            path => path, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

        // ---------- Stage 7：真实清理（回收站是「真的搬文件」的假实现） ----------
        var cleanup = new CleanupService(fixture.Services.Database, fixture.RecycleBin, fixture.Services.Operations)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        var plan = await cleanup.BuildPlanAsync(
            new CleanupRequest(
                new Dictionary<string, long>(StringComparer.Ordinal) { [hash] = keptId }));

        var result = await cleanup.ExecuteAsync(plan);

        if (result.SucceededCount != recycledPaths.Length)
        {
            var detail = string.Join(
                Environment.NewLine,
                result.Items.Select(item => $"{item.Outcome} / {item.Reason} / {item.FullPath}"));

            throw new InvalidOperationException(
                "把文件送进假回收站失败了 —— 后面的恢复测试没有意义。"
                + Environment.NewLine + detail);
        }

        return new RecycleScenario(keptPath, recycledPaths, originalBytes);
    }

    // ================================================================
    // 流程本体（STA 线程上跑，只驱动 Stage 8 的界面）
    // ================================================================

    private static WalkthroughObservation WalkThrough(
        DuplicateFixture fixture,
        RecycleScenario scenario,
        bool confirmRestore)
    {
        var bindingErrors = new BindingErrorCollector();

        try
        {
            var window = MainWindowSmokeTests.CreateWindow(fixture.Services);
            var viewModel = (MainViewModel)window.DataContext;
            var duplicates = viewModel.Duplicates;
            var restore = viewModel.Restore;

            try
            {
                window.Show();
                window.UpdateLayout();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                // 必须先切到「精确重复」工作区 —— WPF 的 TabControl 是用到才创建的。
                //
                // ⚠️ 按【文字】切，不按下标：Stage 9.6 把「音效包重复清理」
                //    放到了第一个位置。
                MainWindowSmokeTests.ActivateWorkspace(window, "精确重复");

                // 被清理的那一组只剩 1 份，已经不成组；没动过的那一组还在。
                StaTestHost.WaitUntil(
                    () => duplicates.Groups.Count == 1,
                    "重复组加载完成");

                var groupCountBeforeRestore = duplicates.Groups.Count;

                // ---------- 1. 可撤销的批次会自己出现在下拉框里 ----------
                var refreshButton = StaTestHost.FindByName<Button>(window, "RefreshRestoreBatchesButton");
                var restoreButton = StaTestHost.FindByName<Button>(window, "RestoreFilesButton");
                var batchComboBox = StaTestHost.FindByName<ComboBox>(window, "RestoreBatchComboBox");

                // MainViewModel 启动时就会查一次可撤销的清理（只读、只查 Operations 表），
                // 并默认选中第一条 —— 所以这里等的是「自动加载完成」。
                StaTestHost.WaitUntil(
                    () => restore.Batches.Count == 1,
                    "可撤销批次加载完成");

                Assert.Equal(scenario.RecycledPaths.Count, restore.Batches[0].FileCount);

                // 绑定方向一（源 → 界面）：下拉框上显示的确实就是这一条。
                Assert.Same(restore.Batches[0], batchComboBox.SelectedItem);
                Assert.True(restoreButton.IsEnabled);

                // ---------- 2. 绑定方向二（界面 → 源）：清掉选择，按钮必须立刻变灰 ----------
                batchComboBox.SelectedItem = null;
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                Assert.Null(restore.SelectedBatch);
                Assert.False(
                    restoreButton.IsEnabled,
                    "把下拉框的选择清掉之后，「恢复文件…」必须变回灰色 —— "
                    + "没选批次就点，等于让程序自己决定恢复哪一批。");

                // ---------- 3. 点「刷新」：列表重新查一遍，并自动选回第一条 ----------
                StaTestHost.Click(refreshButton);

                StaTestHost.WaitUntil(
                    () => restore.Batches.Count == 1 && restore.SelectedBatch is not null,
                    "刷新后可撤销批次仍在，并已自动选中");

                Assert.True(restoreButton.IsEnabled);

                // ---------- 4. 在界面上选中它（走真实的 TwoWay 绑定） ----------
                batchComboBox.SelectedItem = restore.Batches[0];
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                Assert.NotNull(restore.SelectedBatch);
                Assert.Equal(scenario.RecycledPaths.Count, restore.SelectedBatch!.FileCount);
                Assert.True(
                    restoreButton.IsEnabled,
                    "选好批次之后，「恢复文件…」必须变成可点的。");

                var dataBefore = fixture.RecycleBinDataCount();

                // ---------- 3. 点「恢复文件…」 ----------
                using var dialogs = new RestoreDialogDriver(window, confirmRestore);
                StaTestHost.Click(restoreButton);

                if (confirmRestore)
                {
                    StaTestHost.WaitUntil(
                        () => dialogs.ResultClosed,
                        "恢复结果窗口出现并被关闭",
                        TimeSpan.FromMinutes(2));
                }
                else
                {
                    StaTestHost.WaitUntil(
                        () => dialogs.ConfirmClosed,
                        "恢复确认窗口被取消",
                        TimeSpan.FromMinutes(2));
                }

                // 让刷新 / 收尾的续体都跑完
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(500));

                var dataAfter = fixture.RecycleBinDataCount();

                // ---------- 4. 读数据库里的 RESTORE 记录 ----------
                var restoreOperations = fixture.AllOperations()
                    .Where(operation => operation.OperationType == "RESTORE")
                    .ToList();

                return new WalkthroughObservation(
                    [.. bindingErrors.Errors],
                    dialogs.ConfirmViewModel,
                    dialogs.ResultViewModel,
                    dialogs.ConfirmButtonText,
                    dialogs.CancelButtonText,
                    restoreOperations.Count,
                    [.. restoreOperations.Select(operation => operation.OperationType).Distinct()],
                    groupCountBeforeRestore,
                    duplicates.Groups.Count,
                    restore.Batches.Count,
                    restore.StatusText,
                    dataBefore - dataAfter);
            }
            finally
            {
                window.Close();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));
            }
        }
        finally
        {
            bindingErrors.Dispose();
        }
    }

    /// <summary>一次真实清理留下的东西。</summary>
    private sealed record RecycleScenario(
        string KeptPath,
        IReadOnlyList<string> RecycledPaths,
        IReadOnlyDictionary<string, byte[]> OriginalBytes);

    /// <summary>走完流程后带出来的观测结果。</summary>
    private sealed record WalkthroughObservation(
        IReadOnlyList<string> BindingErrors,
        RestoreConfirmViewModel? ConfirmViewModel,
        RestoreResultViewModel? ResultViewModel,
        string? ConfirmButtonText,
        string? CancelButtonText,
        int RestoreOperationCount,
        IReadOnlyList<string> RestoreOperationTypes,
        int GroupCountBeforeRestore,
        int GroupCountAfterRestore,
        int BatchCountAfterRestore,
        string RestoreStatusText,
        int DataCountDelta);

    /// <summary>
    /// 恢复流程的模态对话框驱动器。
    ///
    /// 和 Stage 7 那个是同一种做法（<see cref="DispatcherTimer"/> 在消息循环里等窗口出现），
    /// 只是认的窗口类型不同，所以各写一个、互不干扰。
    /// </summary>
    private sealed class RestoreDialogDriver : IDisposable
    {
        private readonly Window _owner;
        private readonly bool _confirm;
        private readonly DispatcherTimer _timer;

        private bool _clicked;

        public RestoreDialogDriver(Window owner, bool confirm)
        {
            _owner = owner;
            _confirm = confirm;

            _timer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(30),
            };

            _timer.Tick += OnTick;
            _timer.Start();
        }

        public RestoreConfirmViewModel? ConfirmViewModel { get; private set; }

        public RestoreResultViewModel? ResultViewModel { get; private set; }

        public string? ConfirmButtonText { get; private set; }

        public string? CancelButtonText { get; private set; }

        /// <summary>确认窗口已经关掉了（取消那一路的终点）。</summary>
        public bool ConfirmClosed { get; private set; }

        /// <summary>结果窗口出现过并被关掉了（确认那一路的终点）。</summary>
        public bool ResultClosed { get; private set; }

        public void Dispose() => _timer.Stop();

        private void OnTick(object? sender, EventArgs e)
        {
            var confirmWindow = _owner.OwnedWindows.OfType<RestoreConfirmWindow>().FirstOrDefault();
            var resultWindow = _owner.OwnedWindows.OfType<RestoreResultWindow>().FirstOrDefault();

            // ---------- 1. 确认窗口刚出现 ----------
            if (!_clicked && confirmWindow is not null && confirmWindow.IsLoaded)
            {
                ConfirmViewModel = confirmWindow.ViewModel;
                ConfirmButtonText = ButtonText(confirmWindow, "ConfirmRestoreButton");
                CancelButtonText = ButtonText(confirmWindow, "CancelRestoreConfirmButton");

                _clicked = true;

                // 真的去点按钮，而不是直接设 DialogResult ——
                // 这样按钮上的 Click 处理器也一并被测到。
                StaTestHost.Click(Button(confirmWindow, _confirm
                    ? "ConfirmRestoreButton"
                    : "CancelRestoreConfirmButton"));

                return;
            }

            // ---------- 2. 结果窗口出现（只有确认那一路才有） ----------
            if (resultWindow is not null && resultWindow.IsLoaded)
            {
                ResultViewModel = resultWindow.ViewModel;
                _timer.Stop();

                resultWindow.Close();
                ResultClosed = true;
                return;
            }

            // ---------- 3. 取消那一路：确认窗口关掉就结束了 ----------
            if (_clicked && !_confirm && confirmWindow is null)
            {
                _timer.Stop();
                ConfirmClosed = true;
            }
        }

        private static Button Button(Window window, string name) =>
            window.FindName(name) as Button
            ?? throw new InvalidOperationException($"恢复确认窗口里找不到名为「{name}」的按钮。");

        private static string? ButtonText(Window window, string name) =>
            Button(window, name).Content as string;
    }
}
