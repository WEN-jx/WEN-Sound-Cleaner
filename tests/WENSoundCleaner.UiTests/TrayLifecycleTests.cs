using System.IO;
using System.Windows;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「系统托盘 + 任务进度保护」的运行时测试。
///
/// ============================================================
/// 【这一组测试对应需求里的哪几条验收】
/// ============================================================
///   Test 1  开始扫描 → 点 × → 窗口消失、托盘还在、扫描继续；
///           再打开 → 任务还在跑、进度没丢
///   Test 2  扫描过程中关闭窗口 → 任务照常跑完
///   Test 3  扫描过程中托盘「退出软件」→ 任务停下、托盘摘掉、收摊只做一次
///   Test 5  没有后台任务时点 × → 窗口隐藏、程序留在托盘；双击 → 窗口回来
///
///   （Test 4「强杀后重启续跑」在 Core 的 ScanCheckpointTests 里，
///     那里能真的控制「跑到一半」这件事。）
///
/// ============================================================
/// 【为什么不能直接测 App 类】
/// ============================================================
/// App.OnStartup 会调用 AppServices.CreateDefault()，也就是去碰
/// 【真实的数据目录】E:\WEN Sound Cleaner Data —— 那是本项目的铁律所禁止的。
///
/// 所以「App 里怎么接线」被拆成了两个可以注入依赖的类：
///   · <see cref="TrayWindowCoordinator"/>     托盘事件 → 窗口行为
///   · <see cref="ApplicationExitCoordinator"/> 退出的顺序和幂等
/// 下面用【和 App 完全一样的方式】把它们接起来（见 TrayHarness 的注释），
/// 于是这些规则真的被测到了，而不是靠肉眼 review。
/// </summary>
[Collection("UI")]
public sealed class TrayLifecycleTests
{
    // ================================================================
    // Test 5：点 × 只是隐藏
    // ================================================================

    /// <summary>
    /// 托盘可用时，点 × 必须【隐藏】而不是退出；双击图标 / 菜单能把窗口叫回来。
    /// </summary>
    [Fact]
    public void Close_WithATray_HidesTheWindowAndTheTrayCanBringItBack()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            Assert.True(harness.Window.HideOnClose, "托盘起来了，「关闭 = 隐藏」就必须打开。");

            var closeToTrayRequested = 0;
            harness.Window.CloseToTrayRequested += (_, _) => closeToTrayRequested++;

            harness.Window.Show();

            // ---------- 点 × ----------
            harness.Window.Close();

            Assert.False(harness.Window.IsVisible, "点 × 之后窗口必须隐藏。");
            Assert.Equal(
                0,
                harness.ClosedCount);   // 窗口【没有】被关掉，只是藏起来了
            Assert.True(
                harness.Window.IsLoaded,
                "窗口只是被隐藏，不是被关掉 —— 它必须还能再显示出来。");
            Assert.Equal(1, closeToTrayRequested);

            // ---------- 双击托盘图标 ----------
            tray.RaiseShowRequested();

            Assert.True(harness.Window.IsVisible, "双击托盘图标之后窗口必须回来。");

            // ---------- 菜单「隐藏主界面」 ----------
            tray.RaiseHideRequested();

            Assert.False(harness.Window.IsVisible);
        });
    }

    /// <summary>
    /// 托盘【没起来】时必须退回「关闭 = 退出」的老行为。
    ///
    /// 这是整个功能里最要紧的一条安全兜底：远程会话、通知区域被组策略关掉、
    /// explorer 没在跑 —— 这些情况下隐藏窗口等于把用户关在门外，
    /// 窗口没了，也没有任何办法把它叫回来。
    /// </summary>
    [Fact]
    public void Close_WithoutATray_ReallyClosesTheWindow()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();   // 故意让托盘创建失败

            using var harness = new TrayHarness(environment.Services, tray, trayAvailable: false);

            Assert.False(tray.IsVisible);
            Assert.False(
                harness.Window.HideOnClose,
                "托盘不可用时必须保持「关闭 = 退出」—— 否则进程会变成没有窗口也没有托盘的幽灵。");

            harness.Window.Show();
            harness.Window.Close();

            Assert.Equal(1, harness.ClosedCount);
            Assert.False(harness.Window.IsVisible);
        });
    }

    /// <summary>
    /// 托盘不可用时的「真的关闭」必须顺手把正在跑的任务取消掉，
    /// 否则进程退出后后台线程还在写数据库。
    /// </summary>
    [Fact]
    public void Close_WithoutATray_CancelsTheRunningTask()
    {
        using var environment = new TrayTestEnvironment(fileCount: 800);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray, trayAvailable: false);

            harness.Window.Show();

            _ = harness.ViewModel.StartScanAsync();
            Assert.True(harness.ViewModel.IsScanning);

            harness.Window.Close();

            StaTestHost.WaitUntil(() => !harness.ViewModel.IsScanning, "扫描停止");

            Assert.Equal("已取消", harness.ViewModel.ScanStatusText);
        });
    }

    // ================================================================
    // Test 1 / Test 2：关掉窗口之后任务照常跑完
    // ================================================================

    /// <summary>
    /// ⭐ 需求最核心的一条：
    ///
    ///   扫描进行中 → 点 × → 窗口消失，但【任务继续跑】；
    ///   任务跑完之后，因为窗口是隐藏的，用【托盘通知】告诉用户，而不是把窗口弹出来。
    /// </summary>
    [Fact]
    public void ClosingDuringAScan_DoesNotStopIt_AndItFinishesAndNotifiesThroughTheTray()
    {
        using var environment = new TrayTestEnvironment(fileCount: 120);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            Assert.True(
                harness.Window.HideOnClose,
                "托盘可用时必须允许「关闭 = 隐藏」。");

            _ = harness.ViewModel.StartScanAsync();
            Assert.True(harness.ViewModel.IsScanning, "扫描必须已经跑起来了。");

            // ---------- 扫描进行中点 × ----------
            harness.Window.Close();

            Assert.False(harness.Window.IsVisible);

            // 窗口是【藏起来】的，不是被关掉的 ——
            // 被关掉的话，窗口对象就废了，双击托盘也叫不回来。
            Assert.Equal(0, harness.ClosedCount);

            Assert.True(
                harness.ViewModel.IsScanning,
                "点 × 之后任务必须【继续跑】—— 这正是这个功能存在的理由。");

            // ---------- 等它跑完 ----------
            // 等 TaskFinished 而不是 IsScanning：后者在任务真正收尾（刷完库、刷完列表）
            // 之前就变 false 了，那时气泡还没弹。
            StaTestHost.WaitUntil(
                () => harness.TaskFinishedCount > 0,
                "扫描跑完并通知",
                TimeSpan.FromSeconds(60));

            Assert.False(harness.ViewModel.IsScanning);
            Assert.Contains("扫描完成", harness.ViewModel.ScanResultText, StringComparison.Ordinal);

            // ---------- 窗口是隐藏的 → 必须用托盘通知 ----------
            var notification = Assert.Single(tray.Notifications);

            Assert.Equal("音效库扫描完成", notification.Title);
            Assert.Contains("共处理", notification.Message, StringComparison.Ordinal);

            // ---------- 悬停提示最后停在「任务完成」 ----------
            Assert.Equal(
                TrayTooltip.Build(TrayTooltip.Completed),
                tray.LastTooltip);
        });
    }

    /// <summary>
    /// 反过来：窗口就在用户眼前时【不】弹气泡。
    ///
    /// 界面上刚刷出来的「扫描完成，共处理 …」他本来就看得见，
    /// 再弹一个气泡只是噪音。这一条同时就是「通知不要过于频繁」的保证。
    /// </summary>
    [Fact]
    public void VisibleWindow_DoesNotPopABalloon()
    {
        using var environment = new TrayTestEnvironment(fileCount: 120);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            _ = harness.ViewModel.StartScanAsync();

            // 一直等到任务【彻底】收尾（含收尾后的刷新），而不是只等 IsScanning ——
            // 否则这个断言会因为「还没轮到弹气泡」而假通过，
            // 那样它就没有在测「窗口可见时不弹气泡」这件事了。
            StaTestHost.WaitUntil(
                () => harness.TaskFinishedCount > 0,
                "扫描跑完并通知",
                TimeSpan.FromSeconds(60));

            Assert.Empty(tray.Notifications);
        });
    }

    /// <summary>
    /// 悬停提示必须跟着任务走：扫描期间显示「正在扫描：N / M」，
    /// 而不是一直停在「就绪」。
    /// </summary>
    [Fact]
    public void TrayTooltip_FollowsTheScan()
    {
        using var environment = new TrayTestEnvironment(fileCount: 60);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            Assert.Equal(TrayTooltip.Build(TrayTooltip.Ready), tray.LastTooltip);

            _ = harness.ViewModel.StartScanAsync();

            StaTestHost.WaitUntil(
                () => !harness.ViewModel.IsScanning,
                "扫描跑完",
                TimeSpan.FromSeconds(60));

            Assert.Contains(
                tray.Tooltips,
                text => text.Contains("正在扫描", StringComparison.Ordinal));

            Assert.Equal(TrayTooltip.Build(TrayTooltip.Completed), tray.LastTooltip);

            // 托盘提示永远不能超过系统上限 —— 超了是抛异常，不是被截断
            Assert.All(tray.Tooltips, text => Assert.True(text.Length <= TrayTooltip.MaxLength));
        });
    }

    // ================================================================
    // 菜单里的「当前任务状态」
    // ================================================================

    [Fact]
    public void TrayMenu_StatusRequest_AsksTheHostToShowTheStatus()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            tray.RaiseStatusRequested();

            Assert.Equal(1, harness.StatusRequestCount);

            // 「当前任务状态」不该顺手把窗口打开或关掉 —— 它只是查询
            Assert.True(harness.Window.IsVisible);
        });
    }

    // ================================================================
    // Test 3：托盘「退出软件」才是真正的退出
    // ================================================================

    [Fact]
    public void TrayExit_StopsTheTask_RemovesTheTrayIcon_AndShutsDownExactlyOnce()
    {
        using var environment = new TrayTestEnvironment(fileCount: 800);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            _ = harness.ViewModel.StartScanAsync();
            Assert.True(harness.ViewModel.IsScanning);

            // ---------- 托盘菜单「退出软件」 ----------
            tray.RaiseExitRequested();

            Assert.Equal(1, harness.ExitRequestCount);
            Assert.Equal(1, harness.ShutdownCount);

            // ⚠️ 顺序：托盘图标必须先摘掉，否则进程没了图标还挂在通知区域上
            Assert.True(tray.Disposed, "退出时必须先把托盘图标摘掉（否则会留下幽灵图标）。");

            // 退出流程会把正在跑的任务停掉
            StaTestHost.WaitUntil(() => !harness.ViewModel.IsScanning, "扫描停止");

            Assert.Equal("已取消", harness.ViewModel.ScanStatusText);

            // ---------- 收摊只做一次 ----------
            // 事件会再触发（菜单确实被点了），但托盘不会被 Dispose 第二次、
            // 进程也不会被结束第二次。
            tray.RaiseExitRequested();

            Assert.Equal(2, harness.ExitRequestCount);
            Assert.Equal(1, harness.ShutdownCount);
        });
    }

    // ================================================================
    // 退出流程本身：顺序 + 幂等（不需要 WPF，纯逻辑）
    // ================================================================

    [Fact]
    public void ExitCoordinator_DisposesTheTrayBeforeStoppingTheTask_AndThenShutsDown()
    {
        var tray = new FakeTrayPresenter();
        var viewModel = new TrackingDisposable();

        var shutdownCount = 0;
        var trayWasGoneWhenShuttingDown = false;
        var taskWasStoppedWhenShuttingDown = false;

        var coordinator = new ApplicationExitCoordinator(tray, viewModel, () =>
        {
            shutdownCount++;
            trayWasGoneWhenShuttingDown = tray.Disposed;
            taskWasStoppedWhenShuttingDown = viewModel.IsDisposed;
        });

        Assert.False(coordinator.HasExited);

        coordinator.Exit();

        // 顺序不能变：先摘托盘 → 再停任务 → 最后结束进程
        Assert.True(
            trayWasGoneWhenShuttingDown,
            "结束进程之前必须已经摘掉托盘图标，否则会留下一个点不动的幽灵图标。");
        Assert.True(
            taskWasStoppedWhenShuttingDown,
            "结束进程之前必须已经停掉后台任务，否则后台线程会在进程退出时被硬砍。");

        Assert.Equal(1, shutdownCount);
        Assert.True(coordinator.HasExited);
    }

    [Fact]
    public void ExitCoordinator_IsIdempotent()
    {
        var tray = new FakeTrayPresenter();
        var viewModel = new TrackingDisposable();

        var shutdownCount = 0;

        var coordinator = new ApplicationExitCoordinator(tray, viewModel, () => shutdownCount++);

        coordinator.Exit();
        coordinator.Exit();
        coordinator.Exit();

        Assert.Equal(1, shutdownCount);
        Assert.Equal(1, viewModel.DisposeCount);
    }

    [Fact]
    public void ExitCoordinator_ToleratesAMissingTray()
    {
        var shutdown = 0;

        var coordinator = new ApplicationExitCoordinator(null, null, () => shutdown++);

        coordinator.Exit();

        Assert.Equal(1, shutdown);
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>会数自己被 Dispose 了几次的假对象。</summary>
    private sealed class TrackingDisposable : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
            DisposeCount++;
        }
    }
}

/// <summary>
/// 一个临时的「数据目录 + 音频目录 + 一个音频库」。
/// 全程不碰 E:\WEN Sound Cleaner Data。
/// </summary>
internal sealed class TrayTestEnvironment : IDisposable
{
    private readonly TempDataRoot _data = new();
    private readonly TempDirectory _audio = new();

    public TrayTestEnvironment(int fileCount = 0)
    {
        // 注入假的回收站：这些测试绝不允许真的动到磁盘上的任何文件。
        Services = AppServices.Create(new AppPaths(_data.Root), new FakeRecycleBinService(), TempDataRoot.JournalMode);

        // 让临时目录知道该清哪个连接池（收尾时按连接串精确清，不动别人的）
        _data.Database = Services.Database;

        for (var index = 0; index < fileCount; index++)
        {
            _audio.CreateFile($"f{index:D4}.wav", sizeInBytes: 64, fill: (byte)index);
        }

        Library = new LibraryService(Services.Database).AddLibrary("测试音频库", _audio.Root);
    }

    public AppServices Services { get; }

    public LibraryModel Library { get; }

    public void Dispose()
    {
        _data.Dispose();
        _audio.Dispose();
    }
}

/// <summary>
/// 按【和 App 完全一样的方式】把窗口、托盘、视图模型接起来。
///
/// ============================================================
/// 【为什么可以这么写，而不是直接测 App】
/// ============================================================
/// App 里那几行接线是这样的：
///     _window.HideOnClose = _tray.IsVisible;
///     _exit = new ApplicationExitCoordinator(_tray, _viewModel, Shutdown);
///     _trayWindow = new TrayWindowCoordinator(_window, _tray, _viewModel, ShowStatus, ExitApplication);
///
/// 这里逐行照抄，只把两个「碰真实资源」的东西换掉：
///   · 数据目录 → 临时目录；
///   · Shutdown() → 一个计数器（测试里当然不能真的把测试宿主关掉）。
///
/// 接线本身（谁订阅谁、谁先谁后）是【产品代码】，
/// 所以测试守的是真东西；被替换掉的只有那两个注入点。
/// </summary>
internal sealed class TrayHarness : IDisposable
{
    private readonly ApplicationExitCoordinator _exit;

    /// <param name="services">临时数据目录上建起来的服务集合。</param>
    /// <param name="tray">假托盘。</param>
    /// <param name="trayAvailable">
    /// 托盘能不能创建出来。false 用来模拟「远程会话 / 通知区域被组策略关掉」——
    /// 那时 <see cref="ITrayPresenter.Show"/> 会失败并留下 IsVisible = false，
    /// 和真实现的行为一致。
    /// </param>
    public TrayHarness(AppServices services, FakeTrayPresenter tray, bool trayAvailable = true)
    {
        Tray = tray;

        // 和 App 里完全一致：先 Show()，再看 IsVisible 决定要不要允许隐藏窗口。
        if (trayAvailable)
        {
            tray.Show();
        }

        ViewModel = new MainViewModel(services);

        Window = new MainWindow(ViewModel)
        {
            // 不要真的在屏幕上闪一个窗口：挪到屏幕外、全透明、不占任务栏。
            // 但 HWND 照样创建、布局照样跑、绑定照样挂。
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            Opacity = 0,
            Left = -32000,
            Top = -32000,

            // 和 App 里那一行完全对应
            HideOnClose = tray.IsVisible,
        };

        Window.Closed += (_, _) => ClosedCount++;

        _exit = new ApplicationExitCoordinator(tray, ViewModel, () => ShutdownCount++);

        Coordinator = new TrayWindowCoordinator(
            Window,
            tray,
            ViewModel,
            () => StatusRequestCount++,
            () =>
            {
                ExitRequestCount++;
                _exit.Exit();
            });

        // ⚠️ 必须【在协调器之后】订阅。
        //
        // 事件处理器按订阅顺序调用：协调器先跑（它才是弹气泡的那个），
        // 这个计数器后跑。于是「TaskFinishedCount 变成 1」就意味着
        // 「气泡该弹的已经弹完了」—— 测试可以据此确定性地等待，
        // 而不是等 IsScanning，那个信号来得太早（见下面各测试的注释）。
        ViewModel.TaskFinished += (_, _) => TaskFinishedCount++;
    }

    public FakeTrayPresenter Tray { get; }

    public MainViewModel ViewModel { get; }

    public MainWindow Window { get; }

    public TrayWindowCoordinator Coordinator { get; }

    /// <summary>窗口【真的被关掉】了几次（隐藏不算）。</summary>
    public int ClosedCount { get; private set; }

    /// <summary>托盘菜单「退出软件」被触发的次数。</summary>
    public int ExitRequestCount { get; private set; }

    /// <summary>「当前任务状态」被触发的次数。</summary>
    public int StatusRequestCount { get; private set; }

    /// <summary>真正结束进程被调用的次数（生产环境这里是 Application.Shutdown）。</summary>
    public int ShutdownCount { get; private set; }

    /// <summary>
    /// 视图模型报「任务跑完了」的次数。
    ///
    /// ============================================================
    /// 【为什么不能用 IsScanning 当「跑完了」的信号】
    /// ============================================================
    /// 视图模型在 finally 里把 IsScanning 置 false，但那时活还没干完 ——
    /// 后面还要刷库摘要、刷文件列表、刷重复信息，最后才触发 TaskFinished。
    ///
    /// 只等 IsScanning 的话，测试会在「已经不算在扫描了，但气泡还没弹」
    /// 那一小段时间里返回，于是断言气泡时什么都看不到（真实踩过）。
    /// 而且这是【刻意】的顺序：先把界面收拾干净再弹，用户点通知回来才不会看到旧数据。
    ///
    /// 所以这里等 TaskFinished —— 它才是「任务真的收尾了」的那个点。
    /// </summary>
    public int TaskFinishedCount { get; private set; }

    public void Dispose()
    {
        // 先解开「关闭 = 隐藏」，否则收尾时的 Close() 只会把窗口藏起来
        Window.HideOnClose = false;

        Coordinator.Dispose();

        if (ClosedCount == 0)
        {
            Window.Close();
        }

        ViewModel.Dispose();
        Tray.Dispose();
    }
}
