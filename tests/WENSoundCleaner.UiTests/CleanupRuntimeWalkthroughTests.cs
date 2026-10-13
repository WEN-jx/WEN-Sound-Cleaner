using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WENSoundCleaner.App;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 7 的【真实 WPF 运行时流程】测试：从界面点「执行清理」一路走到结果窗口。
///
/// ============================================================
/// 【为什么非要在真窗口里走一遍】
/// ============================================================
/// Core 那 249 个测试证明的是「清理逻辑对」。它们证明不了：
///   · 「执行清理」这个按钮真的连在 <c>ExecuteCleanupButton_Click</c> 上吗？
///   · 没选保留时按钮真的按不动吗？
///   · 确认窗口真的弹出来了吗？上面的三个数字真的来自本次计划吗？
///   · 最终那个按钮上写的真的是「发送到回收站」吗？
///   · 点完之后界面真的自己刷新了、不需要重启程序吗？
/// 这些全是运行期才解析的绑定和事件，编译器一个字都不会检查。
///
/// ============================================================
/// 【模态窗口怎么测】
/// ============================================================
/// 「执行清理」会 <c>ShowDialog()</c> —— 模态窗口自己推一个嵌套消息循环，
/// 测试会直接卡死在那儿。所以这里用一个 <see cref="DispatcherTimer"/>：
/// 它在消息循环里跑，等确认窗口出现、把它上面的数字记下来、再模拟用户点按钮。
///
/// 这正是用户的手会做的事，只不过点击是我们发起的。
///
/// ============================================================
/// 【安全】
/// ============================================================
/// 全程用 <see cref="FakeRecycleBinService"/>：它一个文件都不碰。
/// 所以这两个测试跑完，用户磁盘上一个字节都不会少。
/// </summary>
[Collection("UI")]
public sealed class CleanupRuntimeWalkthroughTests
{
    /// <summary>三个重复组，每组 3 份 —— 名字一眼能看出是哪一组。</summary>
    private static readonly string[] GroupPrefixes = ["alpha", "bravo", "charlie"];

    // ================================================================
    // 一、点「执行清理」→ 确认窗口出现 → 点取消 → 什么都没发生
    // ================================================================

    [Fact]
    public async Task Stage7Walkthrough_CancelInTheConfirmWindow_ChangesNothingAtAll()
    {
        using var fixture = new DuplicateFixture();
        await SeedAsync(fixture);

        var databaseBefore = fixture.DatabaseFingerprint();
        var diskBefore = fixture.DiskFingerprint();

        var observed = StaTestHost.RunOnStaThread(
            () => WalkThrough(fixture, confirm: false),
            TimeSpan.FromMinutes(3));

        // 绑定一条都不许错 —— 绑定失败不会崩，只会让界面安静地空着
        Assert.Empty(observed.BindingErrors);

        // ---------- 安全：整个流程没有改数据库、没有碰磁盘、没调回收站 ----------
        Assert.Equal(databaseBefore, fixture.DatabaseFingerprint());
        Assert.Equal(diskBefore, fixture.DiskFingerprint());
        Assert.Equal(0, fixture.RecycleBin.CallCount);
        Assert.Equal(0, fixture.RowCounts().Operations);

        // ---------- 但确认窗口确实出现过，而且数字是对的 ----------
        Assert.NotNull(observed.ConfirmViewModel);
        Assert.Equal("2 组", observed.ConfirmViewModel!.GroupCountText);
        Assert.Equal("4 个", observed.ConfirmViewModel.FileCountText);
        Assert.Equal("发送到回收站", observed.ConfirmButtonText);
        Assert.Equal("取消", observed.CancelButtonText);

        // 确认窗口关掉之后，界面回到「已取消」的状态
        Assert.Equal("已取消，没有对任何文件做任何操作。", observed.CleanupStatusText);
        Assert.False(observed.CleanupRunning);
    }

    // ================================================================
    // 二、点「执行清理」→ 确认窗口 → 点「发送到回收站」→ 真的执行 + 界面自动刷新
    // ================================================================

    [Fact]
    public async Task Stage7Walkthrough_ConfirmInTheConfirmWindow_RecyclesOnlyTheNonKeptCopies()
    {
        using var fixture = new DuplicateFixture();
        await SeedAsync(fixture);

        var diskBefore = fixture.DiskFingerprint();

        var observed = StaTestHost.RunOnStaThread(
            () => WalkThrough(fixture, confirm: true),
            TimeSpan.FromMinutes(3));

        Assert.Empty(observed.BindingErrors);

        // ---------- 回收站只被这些路径调用过：两个组的「非保留」两份 ----------
        var expected = observed.CleanedPaths.OrderBy(path => path, StringComparer.Ordinal).ToList();
        var actual = fixture.RecycleBin.Calls.OrderBy(path => path, StringComparer.Ordinal).ToList();

        Assert.Equal(4, actual.Count);
        Assert.Equal(expected, actual);

        // 保留的那两份绝对不在里面 —— 这是最要紧的一条
        Assert.DoesNotContain(observed.KeptPaths[0], actual);
        Assert.DoesNotContain(observed.KeptPaths[1], actual);

        // ---------- 数据库：成功的那些变成 DELETED，保留的仍是 ACTIVE ----------
        Assert.All(
            observed.CleanedPaths,
            path => Assert.Equal("DELETED", fixture.StatusOfPath(path)));

        Assert.All(
            observed.KeptPaths,
            path => Assert.Equal("ACTIVE", fixture.StatusOfPath(path)));

        // 一次点击 = 一个批次，四个文件都在同一个批次里
        Assert.Equal(4, fixture.RowCounts().Operations);
        Assert.Single(observed.OperationBatchIds);
        Assert.All(observed.OperationTypes, type => Assert.Equal("MOVE_TO_RECYCLE_BIN", type));

        // ---------- 结果窗口 ----------
        Assert.NotNull(observed.ResultViewModel);
        Assert.Equal("4 个", observed.ResultViewModel!.SucceededCountText);
        Assert.Equal("0 个", observed.ResultViewModel.FailedCountText);
        Assert.False(observed.ResultViewModel.HasFailures);
        Assert.Equal("全部完成：4 个文件已发送到 Windows 回收站。", observed.ResultViewModel.HeadlineText);

        // 实际释放的空间必须等于这 4 个文件的大小之和（不是「理论值」）
        Assert.Equal(observed.CleanedBytes, observed.ResultViewModel.Result.SucceededBytes);

        // ---------- 界面自己刷新了，不需要重启程序 ----------
        // 两个组被清到只剩保留的那一份 → 它们不再是重复组；没动过的那组还在
        Assert.Equal(1, observed.GroupCountAfterCleanup);

        // 已经不存在的那两组，它们的 Keep 选择也必须被清掉
        Assert.Equal(0, observed.KeepCountAfterCleanup);

        // 清理流程本身一个字节都没碰磁盘（回收站是假的）
        Assert.Equal(diskBefore, fixture.DiskFingerprint());
    }

    // ================================================================
    // 流程本体
    // ================================================================

    private static WalkthroughObservation WalkThrough(DuplicateFixture fixture, bool confirm)
    {
        var bindingErrors = new BindingErrorCollector();

        try
        {
            var window = MainWindowSmokeTests.CreateWindow(fixture.Services);
            var viewModel = (MainViewModel)window.DataContext;
            var duplicates = viewModel.Duplicates;

            var keptPaths = new List<string>();
            var cleanedPaths = new List<string>();

            try
            {
                window.Show();
                window.UpdateLayout();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                // 必须先切到「精确重复」工作区 —— WPF 的 TabControl 是用到才创建的，
                // 停在别的页上时这一页里的按钮根本不存在。
                //
                // ⚠️ 按【文字】切，不按下标。Stage 9.6 把「音效包重复清理」放到了
                //    第一个位置，写死下标 0 会让这条测试悄悄跑到错的页面上。
                MainWindowSmokeTests.ActivateWorkspace(window, "精确重复");

                StaTestHost.WaitUntil(
                    () => duplicates.Groups.Count == GroupPrefixes.Length,
                    "重复组加载完成");

                var executeButton = StaTestHost.FindByName<Button>(window, "ExecuteCleanupButton");
                var groupGrid = StaTestHost.FindByName<DataGrid>(window, "DuplicateGroupDataGrid");
                var fileGrid = StaTestHost.FindByName<DataGrid>(window, "GroupFileDataGrid");

                // ---------- 没选保留时，按钮必须是灰的 ----------
                Assert.False(
                    executeButton.IsEnabled,
                    "一个「保留」都没选，「执行清理」就不该能点 —— 程序绝不替用户挑。");

                // ---------- 在两个组里各选一份保留 ----------
                foreach (var prefix in GroupPrefixes.Take(2))
                {
                    // 按这一组的 SHA-256 精确找到它 —— 不去猜列表顺序。
                    var groupHash = fixture.HashOfPath(
                        Path.Combine(fixture.AudioDirectory, prefix + "_0.wav"));

                    var group = duplicates.Groups.Single(
                        candidate => candidate.FileHash == groupHash);

                    SelectRow(groupGrid, group);

                    StaTestHost.WaitUntil(
                        () => duplicates.GroupFiles.Count == 3,
                        $"「{prefix}」组的组内文件加载完成");

                    var keepRow = duplicates.GroupFiles[0];

                    // 勾的是【界面上那个单选框】，不是直接改视图模型 ——
                    // 这一条同时守着 Stage 6 那个「DataGrid 里 TwoWay 不回写」的坑。
                    var radio = FindKeepRadioButton(fileGrid, keepRow);
                    radio.IsChecked = true;
                    StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                    Assert.True(radio.IsChecked);
                    Assert.True(keepRow.IsKept, "点了「保留」单选框之后，视图模型必须收到这个选择。");

                    keptPaths.Add(keepRow.FullPath);
                    cleanedPaths.AddRange(
                        duplicates.GroupFiles.Where(row => !row.IsKept).Select(row => row.FullPath));
                }

                Assert.Equal(2, duplicates.KeepCount);

                // ---------- 选了保留之后，按钮才亮起来 ----------
                Assert.True(
                    executeButton.IsEnabled,
                    "已经选了「保留」，「执行清理」必须变成可点的。");

                // ---------- 点「执行清理」 ----------
                using var dialogs = new DialogDriver(window, confirm);
                StaTestHost.Click(executeButton);

                if (confirm)
                {
                    StaTestHost.WaitUntil(
                        () => dialogs.ResultClosed,
                        "结果窗口出现并被关闭",
                        TimeSpan.FromMinutes(2));
                }
                else
                {
                    StaTestHost.WaitUntil(
                        () => dialogs.ConfirmClosed,
                        "确认窗口被取消",
                        TimeSpan.FromMinutes(1));
                }

                // 让刷新 / 收尾的续体都跑完
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                // ---------- 数据库里这一批 Operation 的批次号与类型 ----------
                var operations = fixture.AllOperations();

                return new WalkthroughObservation(
                    [.. bindingErrors.Errors],
                    keptPaths,
                    cleanedPaths,
                    cleanedPaths.Sum(path => new FileInfo(path).Length),
                    dialogs.ConfirmViewModel,
                    dialogs.ResultViewModel,
                    dialogs.ConfirmButtonText,
                    dialogs.CancelButtonText,
                    duplicates.CleanupStatusText,
                    duplicates.CleanupRunning,
                    duplicates.Groups.Count,
                    duplicates.KeepCount,
                    [.. operations.Select(operation => operation.BatchId).Distinct()],
                    [.. operations.Select(operation => operation.OperationType)]);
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

    // ================================================================
    // 数据与辅助
    // ================================================================

    /// <summary>三个重复组，每组 3 份，内容各不相同。</summary>
    private static async Task SeedAsync(DuplicateFixture fixture)
    {
        for (var index = 0; index < GroupPrefixes.Length; index++)
        {
            fixture.CreateCopies(GroupPrefixes[index], count: 3, size: 2048, fill: (byte)(index + 1));
        }

        await fixture.ScanAsync();
        await fixture.HashAsync();
    }

    private static void SelectRow(DataGrid grid, object row)
    {
        grid.SelectedItem = null;
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(100));

        grid.SelectedItem = row;
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(150));
    }

    private static RadioButton FindKeepRadioButton(DataGrid grid, object row)
    {
        grid.ScrollIntoView(row);
        grid.UpdateLayout();
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

        return StaTestHost.FindAll<RadioButton>(grid)
                   .FirstOrDefault(radio => ReferenceEquals(radio.DataContext, row))
               ?? throw new InvalidOperationException(
                   "在组内文件列表里找不到这一行的「保留」单选框 —— 该行可能没有被虚拟化渲染出来。");
    }

    /// <summary>走完流程后带出来的观测结果。</summary>
    private sealed record WalkthroughObservation(
        IReadOnlyList<string> BindingErrors,
        IReadOnlyList<string> KeptPaths,
        IReadOnlyList<string> CleanedPaths,
        long CleanedBytes,
        CleanupConfirmViewModel? ConfirmViewModel,
        CleanupResultViewModel? ResultViewModel,
        string? ConfirmButtonText,
        string? CancelButtonText,
        string CleanupStatusText,
        bool CleanupRunning,
        int GroupCountAfterCleanup,
        long KeepCountAfterCleanup,
        IReadOnlyList<string> OperationBatchIds,
        IReadOnlyList<string> OperationTypes);

    /// <summary>
    /// 模态对话框驱动器。
    ///
    /// ============================================================
    /// 【为什么需要它】
    /// ============================================================
    /// 「执行清理」会 <c>ShowDialog()</c>，模态窗口自己推一个嵌套消息循环，
    /// 测试线程会一直卡在那儿 —— 既没有结果也没有报错。
    /// 这个类用一个 <see cref="DispatcherTimer"/> 在消息循环里等窗口出现，
    /// 出现之后把内容记下来、再模拟用户点按钮，然后让流程继续往下走。
    ///
    /// 它做的正是用户的手会做的事，只不过点击是测试发起的。
    /// </summary>
    private sealed class DialogDriver : IDisposable
    {
        private readonly Window _owner;
        private readonly bool _confirm;
        private readonly DispatcherTimer _timer;

        private bool _clicked;

        public DialogDriver(Window owner, bool confirm)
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

        public CleanupConfirmViewModel? ConfirmViewModel { get; private set; }

        public CleanupResultViewModel? ResultViewModel { get; private set; }

        public string? ConfirmButtonText { get; private set; }

        public string? CancelButtonText { get; private set; }

        /// <summary>确认窗口已经关掉了（取消那一路的终点）。</summary>
        public bool ConfirmClosed { get; private set; }

        /// <summary>结果窗口出现过并被关掉了（确认那一路的终点）。</summary>
        public bool ResultClosed { get; private set; }

        public void Dispose() => _timer.Stop();

        private void OnTick(object? sender, EventArgs e)
        {
            var confirmWindow = _owner.OwnedWindows.OfType<CleanupConfirmWindow>().FirstOrDefault();
            var resultWindow = _owner.OwnedWindows.OfType<CleanupResultWindow>().FirstOrDefault();

            // ---------- 1. 确认窗口刚出现 ----------
            if (!_clicked && confirmWindow is not null && confirmWindow.IsLoaded)
            {
                ConfirmViewModel = confirmWindow.ViewModel;
                ConfirmButtonText = ButtonText(confirmWindow, "ConfirmCleanupButton");
                CancelButtonText = ButtonText(confirmWindow, "CancelCleanupConfirmButton");

                _clicked = true;

                // 真的去点按钮，而不是直接设 DialogResult ——
                // 这样按钮上的 Click 处理器也一并被测到。
                StaTestHost.Click(Button(confirmWindow, _confirm
                    ? "ConfirmCleanupButton"
                    : "CancelCleanupConfirmButton"));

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
            ?? throw new InvalidOperationException($"确认窗口里找不到名为「{name}」的按钮。");

        private static string? ButtonText(Window window, string name) =>
            Button(window, name).Content as string;
    }
}
