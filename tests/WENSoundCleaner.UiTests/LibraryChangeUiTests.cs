using System.IO;
using System.Windows;
using System.Windows.Controls;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Snapshot;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 阶段 6：启动变动检测在【界面层】的行为。
///
/// ============================================================
/// 【Core 层已经测过什么，这一层还要测什么】
/// ============================================================
/// 比较逻辑本身（四态、离线不报「没了」、只讲变化项）已经在
/// <c>LibraryChangeDetectionTests</c> 里被 19 条测试钉住了 —— 这里不重复。
///
/// 这一层要回答的是另外两个问题：
///   1. 那条横幅【真的】在窗口里吗？它的显隐绑对了吗？点「知道了」真的收起来吗？
///      —— 这些全是运行期才解析的字符串，编译 0 错误完全可能同时成立而程序一开就错。
///   2. 从「保存快照」到「下次启动读回来做检测」这条链路，端到端真的通吗？
///      单独测「存取」和单独测「比较」都可能全绿，而中间那一段接错了线。
///
/// 全程使用临时数据目录 + 临时音效库目录，不碰真实数据库和真实音效库。
/// </summary>
[Collection("UI")]
public sealed class LibraryChangeUiTests
{
    // ================================================================
    // 一、没有变化要报告时：横幅完全不出现，而且不占位
    // ================================================================

    /// <summary>
    /// 启动后什么都没检测到（这是绝大多数情况），横幅必须是收起的，
    /// 而且【高度为 0】—— 否则窗口顶部会凭空多出一条空白带。
    ///
    /// ⚠️ 只断言「没报错」是不够的：<c>BoolToVis</c> 转换器写错名字、
    ///    绑定路径拼错，都不会抛异常，只是让横幅永远可见 / 永远不可见。
    ///    所以这里显式断言 <c>Visibility</c>。
    /// </summary>
    [Fact]
    public void Banner_IsCollapsed_WhenNothingWasDetected()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var viewModel = (MainViewModel)window.DataContext;
                var banner = StaTestHost.FindByName<Border>(window, "LibraryChangeBanner");

                Assert.False(viewModel.HasLibraryChangeNotice);
                Assert.Equal(Visibility.Collapsed, banner.Visibility);
                Assert.Equal(0d, banner.ActualHeight);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 二、有变化时：横幅出现，显示的是【摘要】，点「知道了」收起
    // ================================================================

    /// <summary>
    /// 检测到变化之后，横幅出现、文字就是视图模型给出的那一句摘要，
    /// 点「知道了」之后收回去（并且视图模型里的摘要也清空）。
    ///
    /// ⚠️ 「点一下」走的是 XAML 里写的 <c>Click="DismissLibraryChangeBanner_Click"</c> ——
    ///    所以这条测试同时守着那个事件处理器的名字。
    ///    名字写错的话，<c>InitializeComponent()</c> 会当场抛异常，
    ///    但更糟的情况是名字对了、方法体忘了做实事：那样界面看起来一切正常，
    ///    用户点了按钮却什么都不会发生。
    /// </summary>
    [Fact]
    public void Banner_ShowsTheSummary_AndCollapsesOnDismiss()
    {
        using var data = new TempDataRoot();

        const string summary = "测试库：消失 1 项（Beta）。";

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var viewModel = (MainViewModel)window.DataContext;
                var banner = StaTestHost.FindByName<Border>(window, "LibraryChangeBanner");
                var bannerText = StaTestHost.FindByName<TextBlock>(window, "LibraryChangeBannerText");

                // ---------- 显示 ----------
                viewModel.ShowLibraryChangeNotice(summary);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                Assert.True(viewModel.HasLibraryChangeNotice);
                Assert.Equal(Visibility.Visible, banner.Visibility);

                // 横幅必须真的占到了高度 —— 只改 Visibility 但外层没给它行高，
                // 用户一样看不到（这一条同时守着根 Grid 的行定义）。
                StaTestHost.WaitUntil(
                    () => banner.ActualHeight > 0,
                    "横幅真的占到高度",
                    () => $"Visibility={banner.Visibility}，ActualHeight={banner.ActualHeight}",
                    TimeSpan.FromSeconds(10));

                // 显示的是摘要本身，不是「音效库有变化」那句固定标题。
                Assert.Equal(summary, bannerText.Text);

                // ---------- 收起 ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "DismissLibraryChangeButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                Assert.False(viewModel.HasLibraryChangeNotice);
                Assert.Equal(string.Empty, viewModel.LibraryChangeNotice);
                Assert.Equal(Visibility.Collapsed, banner.Visibility);
                Assert.Equal(0d, banner.ActualHeight);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 三、横幅是【纯通知】：点它不会启动任何任务，也不会写快照
    // ================================================================

    /// <summary>
    /// 需求 §阶段 6.9：不得因启动检查自动删除文件；而且「要不要处理」
    /// 必须由用户决定 —— 那么点「知道了」就只能是「知道了」，不能顺手
    /// 起一次扫描、也不能顺手保存快照。
    ///
    /// ⚠️ 断言的是「没有任务在跑」+「快照文件没被创建」这两个只有目标路径
    ///    才会成立的量。不是「方法返回了 false」那种两边都成立的量。
    /// </summary>
    [Fact]
    public void DismissingTheBanner_StartsNoWork_AndWritesNoSnapshot()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var viewModel = (MainViewModel)window.DataContext;
                var snapshotFile = new AppPaths(data.Root).LibraryStateFile;

                viewModel.ShowLibraryChangeNotice("测试库：新增 1 项（Gamma）。");
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "DismissLibraryChangeButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                Assert.False(viewModel.IsScanning, "点「知道了」绝不能把扫描跑起来。");
                Assert.False(viewModel.IsHashing, "点「知道了」绝不能把 Hash 跑起来。");
                Assert.False(viewModel.IsBackfillingMetadata, "点「知道了」绝不能把补读跑起来。");

                Assert.False(
                    File.Exists(snapshotFile),
                    "点「知道了」不该写快照 —— 快照只在「扫描完成」和「正常退出」两个时点写。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 四、端到端：保存 → 重启读回 → 发现顶层条目消失
    // ================================================================

    /// <summary>
    /// 完整链路走一遍：注册一个真实目录当音效库 → 退出时保存快照 →
    /// 下次启动读回快照 → 对磁盘做一次真实变化 → 检测出来。
    ///
    /// ⚠️ 这里【真的动磁盘】（删掉一个顶层文件夹），但全部发生在临时目录里。
    ///
    /// ⚠️ 这条同时守着「保存用的探测器」和「检测用的探测器」是同一套语义：
    ///    两边哪怕只差一个「是否包含隐藏项 / 是否排序」，结果都会变成
    ///    「每次启动都说有变化」或者「变化永远检测不到」。
    /// </summary>
    [Fact]
    public void Snapshot_EndToEnd_DetectsARemovedTopLevelEntry()
    {
        using var data = new TempDataRoot();

        var libraryRoot = Path.Combine(data.Root, "library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Alpha"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Beta"));

        var services = AppServices.Create(
            new AppPaths(data.Root), new FakeRecycleBinService(), TempDataRoot.JournalMode);

        data.Database = services.Database;

        services.Libraries.AddLibrary("测试库", libraryRoot);

        var observed = StaTestHost.RunOnStaThread(() =>
        {
            using var viewModel = new MainViewModel(services);

            // ---------- ① 退出时保存 ----------
            var saved = viewModel.TrySaveLibraryStateNow(LibraryStateCapture.ReasonExit);

            // ---------- ② 下次启动读回 ----------
            var snapshot = services.LibraryState.TryRead();
            var baseline = snapshot?.Libraries.SingleOrDefault();

            // ---------- ③ 磁盘上真的少了一个顶层包 ----------
            RealDelete.DirectoryTree(Path.Combine(libraryRoot, "Beta"));

            var report = services.Changes.Detect(snapshot, services.Libraries.GetLibraries());

            return new SnapshotObservation(
                saved,
                baseline is not null,
                baseline?.TopLevelEntries,
                report.HasSnapshot,
                report.HasAnythingToReport,
                report.Changes.SingleOrDefault()?.State,
                report.Changes.SingleOrDefault()?.RemovedEntries ?? new List<string>(),
                report.Changes.SingleOrDefault()?.AddedEntries ?? new List<string>(),
                report.Summary);
        });

        // ---------- ① ----------
        Assert.True(observed.Saved, "退出时保存快照应该成功。");

        // ---------- ② ----------
        Assert.True(observed.BaselineReadBack, "下次启动应该能读回快照。");
        Assert.Equal(["Alpha", "Beta"], observed.BaselineEntries);

        // ---------- ③ ----------
        Assert.True(observed.HasSnapshot);
        Assert.True(observed.HasAnythingToReport, "顶层包消失了，必须报告出来。");
        Assert.Equal(LibraryChangeState.Changed, observed.State);
        Assert.Equal(["Beta"], observed.RemovedEntries);
        Assert.Empty(observed.AddedEntries);

        // 摘要只讲变化项，不能把整个库复述一遍。
        Assert.Contains("Beta", observed.Summary, StringComparison.Ordinal);
        Assert.Contains("消失", observed.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha", observed.Summary, StringComparison.Ordinal);
    }

    // ================================================================
    // 五、端到端：硬盘不在 ≠ 整个库被删了
    // ================================================================

    /// <summary>
    /// 库根目录【读不到】的时候，结论必须是「无法确认」，而且
    /// <c>RemovedEntries</c> 必须是空的。
    ///
    /// ============================================================
    /// 【为什么这条是整组里最要紧的一条】
    /// ============================================================
    /// 拔掉一块移动硬盘、或者临时没权限，都会让根目录读不到。
    /// 如果把它当成「文件都没了」，程序就会在用户刚插上硬盘、还没挂载完的那一刻
    /// 告诉用户「你的音效库被删光了」—— 那是本程序绝对不能犯的错。
    ///
    /// ⚠️ 同时钉住「另一条路径确实会报出来」（上一条测试就是）：否则
    ///    「永远是 Unconfirmed」也能让这条测试变绿，那它就什么也没测到。
    /// </summary>
    [Fact]
    public void Snapshot_EndToEnd_UnreachableRoot_IsUnconfirmed_AndNeverReportsRemoval()
    {
        using var data = new TempDataRoot();

        var libraryRoot = Path.Combine(data.Root, "library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Alpha"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Beta"));

        var services = AppServices.Create(
            new AppPaths(data.Root), new FakeRecycleBinService(), TempDataRoot.JournalMode);

        data.Database = services.Database;

        services.Libraries.AddLibrary("测试库", libraryRoot);

        var observed = StaTestHost.RunOnStaThread(() =>
        {
            using var viewModel = new MainViewModel(services);

            Assert.True(viewModel.TrySaveLibraryStateNow(LibraryStateCapture.ReasonExit));

            var snapshot = services.LibraryState.TryRead();

            // ---------- 模拟「外置硬盘离线」：整个库根目录不见了 ----------
            RealDelete.DirectoryTree(libraryRoot);

            var report = services.Changes.Detect(snapshot, services.Libraries.GetLibraries());
            var change = report.Changes.Single();

            return new OfflineObservation(
                change.State,
                change.RemovedEntries,
                change.AddedEntries,
                change.Note,
                report.Summary);
        });

        Assert.Equal(LibraryChangeState.Unconfirmed, observed.State);
        Assert.Empty(observed.RemovedEntries);
        Assert.Empty(observed.AddedEntries);
        Assert.False(string.IsNullOrWhiteSpace(observed.Note), "「无法确认」必须给出原因，不能只说一句「不知道」。");
        Assert.Contains("无法确认", observed.Summary, StringComparison.Ordinal);
    }

    private sealed record SnapshotObservation(
        bool Saved,
        bool BaselineReadBack,
        IReadOnlyList<string>? BaselineEntries,
        bool HasSnapshot,
        bool HasAnythingToReport,
        LibraryChangeState? State,
        IReadOnlyList<string> RemovedEntries,
        IReadOnlyList<string> AddedEntries,
        string Summary);

    private sealed record OfflineObservation(
        LibraryChangeState State,
        IReadOnlyList<string> RemovedEntries,
        IReadOnlyList<string> AddedEntries,
        string? Note,
        string Summary);
}
