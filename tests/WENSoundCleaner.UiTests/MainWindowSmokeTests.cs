using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 界面测试单独成一个「不并行」的集合。
///
/// 原因：WPF 窗口和 SQLite 连接池都是进程级资源，
/// 让它和别的测试并行跑容易互相干扰（尤其是清连接池那一步）。
/// </summary>
[CollectionDefinition("UI", DisableParallelization = true)]
public sealed class UiTestCollection
{
}

/// <summary>
/// 界面外壳（WPF）的运行时冒烟测试。
///
/// ============================================================
/// 【为什么必须有这一组测试】
/// ============================================================
/// XAML 的绑定路径、事件处理器名字、资源引用 —— 这些全都是【运行期才解析的字符串】，
/// 编译期一律不报错。所以「编译 0 错误 + 全部单元测试通过」完全可能同时成立，
/// 而程序一启动就崩。
///
/// 这不是假设。Stage 5 收尾时真的抓到了这样一个 bug：
///   ProgressBar.Value 来自 RangeBase.ValueProperty，注册时带了 BindsTwoWayByDefault；
///   而 ViewModel 里的 ScanProgressValue 是 private set（对外只读）。
///   WPF 按双向绑定去连，发现属性只读 → 直接抛 InvalidOperationException。
///   这个崩溃从 Stage 3 就潜伏在代码里，193 个 Core 测试一个都没碰到它，
///   因为 Core 测试根本不会去 Show() 一个窗口。
///
/// 这一组测试做的事情就是把窗口真的开一次：创建 HWND、跑完整布局、挂上全部绑定。
/// 任何绑定 / 事件 / 资源问题都会在这里当场暴露。
///
/// 全程使用临时数据目录，不碰真实数据库。
/// </summary>
[Collection("UI")]
public sealed class MainWindowSmokeTests
{
    /// <summary>
    /// 窗口能完整加载：XAML 解析、所有页签里的绑定全部挂载、布局完成，全程不抛异常。
    /// </summary>
    [Fact]
    public void MainWindow_LoadsItsXamlAndAttachesEveryBinding()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();

                // 逐个界面表面都走一遍 —— 见 CollectButtonLabelsFromEverySurface 的说明。
                CollectButtonLabelsFromEverySurface(window);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 窗口自己的底色必须真的解析成主题笔刷 —— 不能悄悄退回系统默认的白底。
    ///
    /// ============================================================
    /// 【为什么要单独盯这一条】
    /// ============================================================
    /// <c>Window.Background</c> 是【根元素自己的属性】，而主题是在
    /// <c>&lt;Window.Resources&gt;</c> 里合并的 —— 那是一个【属性元素】。
    /// XAML 先把根元素的所有属性处理完，再去处理属性元素，
    /// 所以 Background 赋值时 Window.Resources 还是空字典。
    ///
    /// 于是：
    ///   · 写 <c>StaticResource</c> → 当场抛「找不到资源」，
    ///     <c>InitializeComponent()</c> 直接炸，【窗口根本打不开】；
    ///   · 写 <c>DynamicResource</c> → 延迟到渲染时解析，能查到。
    ///
    /// 危险的是后者的失败方式：<c>DynamicResource</c> 查不到时【不抛异常】，
    /// 只是把属性留在默认值上，窗口变成一片白。
    /// 那时候「窗口能打开」的测试照样全绿 —— 所以必须显式断言颜色。
    ///
    /// 这个坑编译期完全看不出来（0 警告 0 错误），只有真的 Show() 一次才知道。
    /// </summary>
    [Fact]
    public void MainWindow_ResolvesItsOwnBackgroundFromTheTheme()
    {
        using var data = new TempDataRoot();

        // ⚠️ 颜色要在 STA 线程【内部】取出来再返回。
        // SolidColorBrush 是 Freezable，有线程亲和性，跨线程读它的属性会抛异常。
        var (actualColor, expectedColor) = StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();
                window.UpdateLayout();

                var themeBrush = (SolidColorBrush)window.FindResource("AudioToolBackgroundBrush");
                var windowBrush = window.Background as SolidColorBrush;

                return (windowBrush?.Color, themeBrush.Color);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.NotNull(actualColor);
        Assert.Equal(expectedColor, actualColor!.Value);
    }

    /// <summary>
    /// 界面确实渲染出了两个工作区该有的控件 —— 而不只是「没报错」。
    ///
    /// 这一条同时验证三件事：
    ///   1. 视觉树真的建起来了（不是空壳，说明布局跑完了）；
    ///   2. 两个一级工作区各自的关键入口都在
    ///      —— 包括 Stage 6 的「取消本组保留 / 清除全部选择 / 复制完整路径」；
    ///   3. 后台任务面板里那三块（扫描 / Hash / 补读）的入口都在
    ///      —— 它们现在藏在顶栏那个 ● 后面，不再是常驻的一整块。
    /// </summary>
    [Fact]
    public void MainWindow_RendersTheWorkspaceControls()
    {
        using var data = new TempDataRoot();

        var labels = StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();
                return CollectButtonLabelsFromEverySurface(window);
            }
            finally
            {
                window.Close();
            }
        });

        // 精确重复：查看
        Assert.Contains("重新统计", labels);
        Assert.Contains("打开所在文件夹", labels);

        // 精确重复：选择保留 + 复制完整路径
        Assert.Contains("复制完整路径", labels);
        Assert.Contains("取消本组保留", labels);
        Assert.Contains("清除全部选择", labels);

        // 精确重复：清理入口 + 取消清理
        Assert.Contains("执行清理", labels);
        Assert.Contains("取消清理", labels);

        // 精确重复：撤销入口（列表 + 刷新 + 恢复 + 取消）
        Assert.Contains("刷新", labels);
        Assert.Contains("恢复文件…", labels);
        Assert.Contains("取消恢复", labels);

        // 后台任务：扫描 / Hash / 补读都还在（只是搬进了面板里）
        Assert.Contains("开始扫描", labels);
        Assert.Contains("计算 Hash", labels);
        Assert.Contains("补读音频信息", labels);
        Assert.Contains("取消补读", labels);

        // 三级工具：空文件夹
        Assert.Contains("扫描空文件夹", labels);
        Assert.Contains("清理选中空文件夹…", labels);
    }

    /// <summary>
    /// Hash 必须能取消。
    ///
    /// ============================================================
    /// 【这条是验收走查时补上的】
    /// ============================================================
    /// 走查真的在 SFX 库（172,122 个文件没算过 Hash）上点了一次「计算 Hash」，
    /// 结果发现【没有任何办法停下来】：界面上根本没有取消入口，
    /// 会话的 Cancel() 只在关窗口的 Dispose 里被调用过。
    ///
    /// 扫描有「取消」、补读有「取消补读」，只有 Hash 没有 ——
    /// 而它恰恰是最慢的那个（要把几十 GB 全读一遍）。
    ///
    /// 同时钉住「数量」那一行：只有一根进度条、连「还剩多少个」都看不到，
    /// 用户没法判断要不要等下去。
    /// </summary>
    [Fact]
    public void MainWindow_HashTaskCanBeCancelled_AndShowsHowFarItIs()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var cancel = StaTestHost.FindByName<Button>(window, "CancelHashButton");

                Assert.Equal("取消", cancel.Content);

                // 空闲时不能点 —— 没有在跑的 Hash，就没什么可取消的。
                Assert.False(cancel.IsEnabled);

                // 计数那一行的初值。
                var viewModel = (MainViewModel)window.DataContext;

                Assert.Equal("0", viewModel.HashedCountText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 顶栏上的每一个入口，点下去都要真的打开它自己那一块，而不是打开别的东西。
    ///
    /// ============================================================
    /// 【为什么这条必须单独测】
    /// ============================================================
    /// 面板的 <c>Visibility</c> 绑错了属性、或者两个入口共用了同一个面板标志，
    /// 编译期一样不报错 —— 用户点「音效库」却弹出了「文件列表」，
    /// 而这种错只有真的点一下才知道。
    ///
    /// 而且它顺便守住一条更重要的规则（需求 §25.7）：
    /// 同一时刻【只能有一个】辅助面板打开。
    /// </summary>
    [Fact]
    public void MainWindow_EveryTopBarEntryOpensItsOwnSurface()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();

                var shell = ShellOf(window);

                // ---------- 音效库 ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavLibraryButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(shell.IsLibraryPanelOpen, "点了「音效库」却没有打开音效库面板。");
                Assert.False(shell.IsFileListPanelOpen, "音效库和文件列表不该同时打开。");

                // ---------- 再点一次 = 关掉 ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavLibraryButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.False(shell.IsLibraryPanelOpen, "再点一次「音效库」应该把它关掉。");

                // ---------- 文件列表（它是【同层】的，必须把音效库挤掉） ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavLibraryButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavFileListButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(shell.IsFileListPanelOpen, "点了「文件列表」却没有打开文件列表面板。");
                Assert.False(shell.IsLibraryPanelOpen, "音效库和文件列表是同一层，必须互斥。");

                // ---------- ⋯ 更多 ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavMoreButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(shell.IsMoreMenuOpen, "点了「⋯」却没有打开更多菜单。");

                // ---------- ● 后台任务 ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavTaskButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(shell.IsTaskCenterOpen, "点了 ● 却没有打开后台任务面板。");

                // ---------- 空文件夹（三级工具，藏在菜单里） ----------
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "NavMoreButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                StaTestHost.Click(StaTestHost.FindByName<Button>(window, "MoreMenuEmptyFoldersButton"));
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                Assert.True(shell.IsEmptyFolderToolOpen, "点了「更多 → 空文件夹」却没有打开工具页。");
                Assert.False(shell.IsMoreMenuOpen, "点了菜单项之后菜单必须【立刻】关掉。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 「恢复文件…」在【一个批次都没选中】的时候必须是灰的。
    ///
    /// 和「执行清理」是同一条规则：没选就点，等于让程序自己决定恢复哪一批。
    /// </summary>
    [Fact]
    public void MainWindow_RestoreFilesButton_IsDisabledUntilABatchIsSelected()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();

                // 【必须显式切到「精确重复」】工作区的控件是用到才创建的。
                ActivateWorkspace(window, "精确重复");

                var button = StaTestHost.FindByName<Button>(window, "RestoreFilesButton");

                Assert.NotNull(button);
                Assert.False(
                    button.IsEnabled,
                    "一个可撤销批次都没选的时候，「恢复文件…」必须是禁用的。");

                // 「刷新」按钮则应该一直可以点 —— 它是用户找到批次的第一步。
                var refresh = StaTestHost.FindByName<Button>(window, "RefreshRestoreBatchesButton");

                Assert.NotNull(refresh);
                Assert.True(refresh.IsEnabled, "「刷新」不该被禁用，否则用户没法发现可撤销的清理。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 「执行清理」在【一组保留都没标记】的时候必须是灰的。
    ///
    /// 这是 Stage 7 最要紧的一条界面规则：没有保留选择就点清理，
    /// 等于让程序自己决定该留下哪一份 —— 那是绝对不允许的。
    /// 光在视图模型里判断还不够，按钮真的被禁用了才算数。
    /// </summary>
    [Fact]
    public void MainWindow_ExecuteCleanupButton_IsDisabledUntilSomethingIsMarkedKept()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();

                // 【必须显式切到「精确重复」】WPF 的 TabControl 是「用到才创建」的，
                // 而且切走之后会把上一页的视觉子树摘掉 ——
                // 停在「音效包重复清理」页时，精确重复页里的按钮根本不在树里。
                ActivateWorkspace(window, "精确重复");

                var button = StaTestHost.FindByName<Button>(window, "ExecuteCleanupButton");

                Assert.NotNull(button);
                Assert.False(
                    button.IsEnabled,
                    "一组保留都没标记的时候，「执行清理」必须是禁用的。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 界面里【没有任何】永久删除 / 一键批量 / 自动决定的入口。
    ///
    /// ============================================================
    /// 【Stage 7 为什么要改这条测试】
    /// ============================================================
    /// Stage 6 时这条测试禁掉了「清理」这两个字，因为那时候界面确实
    /// 一点清理能力都没有。Stage 7 按要求加了「执行清理」——
    /// 所以不能简单地把它从禁用词里删掉（那是放宽规则），
    /// 而要改成一条【更强】的断言：
    ///
    ///   · 含「清理」的按钮只允许出现几个精确的名字；
    ///   · 「清理全部 / 自动清理 / 一键清理 / 智能清理」这类
    ///     会绕过用户逐个确认的说法，一律禁止；
    ///   · 「删除 / Delete / 永久 / 移除」这些词依然一个都不许出现 ——
    ///     本程序从头到尾没有永久删除这条路径。
    ///
    /// ============================================================
    /// 【Stage 9 为什么又要改一次】
    /// ============================================================
    /// Stage 9 新增了「音效包（文件夹级）管理」，用户明确要求按钮就叫
    /// 「删除选中音效包」。所以「删除」这两个字不能再一概而论 ——
    /// 但同样【不能只是把它从禁用词里删掉】，那等于把规则放空。
    ///
    /// 改成一条更精确的断言：
    ///   · 「删除」只允许出现在几个【精确的】按钮文字上：
    ///     「删除整个音效包 A」/「删除整个音效包 B」（A / B 两侧各自一个，
    ///     点它只会弹出确认窗口）和「删除整个文件夹」（确认窗口里那一下）；
    ///   · 它们都只针对【文件夹】，而且都走回收站 ——
    ///     所以额外断言：这些文字里不许出现音频扩展名（<c>.wav</c>），
    ///     否则就变成了「删除某个音频文件」，那是需求 §19 明令禁止的设计；
    ///   · 「永久 / 移除 / 一键 / Delete」依然一个字都不许出现。
    ///
    /// ============================================================
    /// 【Stage 9.6 又改了：导航标签和操作标签分开守】
    /// ============================================================
    /// 工作区重构之后，顶栏上出现了「音效包重复清理」这个【导航】标签 ——
    /// 它含「清理」两个字，但它不是「清理入口」，它是「去哪儿」。
    ///
    /// 直接把它加进白名单是最省事的做法，但那会让规则变糊：
    /// 以后任何名字里带「清理」的按钮都能用「我也是导航」搪塞过去。
    ///
    /// 所以改成两条【各自更严格】的断言：
    ///   · 导航标签（顶栏上那些，<c>x:Name</c> 以 Nav 开头）必须
    ///     【严格等于】下面那六个名字 —— 以后谁往顶栏加一个入口，
    ///     都必须先在这里写下它的名字，不可能悄悄多出一个按钮；
    ///   · 操作标签（其余全部按钮）继续守原来的白名单。
    /// 而且导航标签也要过一遍禁用词（永久 / 移除 / 一键 / Delete）。
    /// </summary>
    [Fact]
    public void MainWindow_ProvidesNoWayToDeleteAnything()
    {
        using var data = new TempDataRoot();

        var (labels, navLabels) = StaTestHost.RunOnStaThread(() =>
        {
            var window = CreateWindow(data);

            try
            {
                window.Show();

                var all = CollectButtonLabelsFromEverySurface(window);

                return (all, CollectNavLabels(window));
            }
            finally
            {
                window.Close();
            }
        });

        // 先确认真的收到了按钮 —— 否则下面的断言会因为「列表是空的」而假通过
        Assert.NotEmpty(labels);

        // ---------- 零、顶栏导航标签必须严格等于这一组 ----------
        string[] expectedNavLabels =
        [
            "音效包重复清理",
            "精确重复",
            "音效库",
            "文件列表",
            "⋯",
            "●",
        ];

        Assert.Equal(
            expectedNavLabels.OrderBy(text => text, StringComparer.Ordinal),
            navLabels.OrderBy(text => text, StringComparer.Ordinal));

        // ---------- 一、永久删除 / 批量操作的说法，一个都不许出现 ----------
        string[] forbiddenWords = ["永久", "移除", "一键", "Delete"];

        var offenders = labels
            .Concat(navLabels)
            .Where(label => forbiddenWords.Any(word => label.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"界面里出现了永久删除类入口：{string.Join("、", offenders)}");

        // ---------- 二、「删除」只能是这几个精确的、只针对文件夹的名字 ----------
        //
        // Stage 9.1 把音效包面板从「两栏各自勾选、一个『删除选中音效包…』按钮」
        // 改成了「A / B 两侧各有一个按钮」——
        // 因为一次只删一侧，按钮上的字必须自己说清删的是哪一侧，
        // 否则用户点「删 B」的时候根本不知道自己会不会把 A 删掉。
        // 所以这里的白名单跟着换成新的三个名字，规则本身一个字没放松：
        // 「删除」仍然只允许出现在【针对文件夹】的按钮上。
        string[] allowedDeleteLabels =
        [
            "删除整个音效包 A",
            "删除整个音效包 B",
            "删除整个文件夹",
        ];

        var deleteLabels = labels
            .Where(label => label.Contains("删除", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(deleteLabels);

        var unexpectedDelete = deleteLabels
            .Where(label => !allowedDeleteLabels.Contains(label, StringComparer.Ordinal))
            .ToList();

        Assert.True(
            unexpectedDelete.Count == 0,
            $"界面里出现了未预期的删除入口：{string.Join("、", unexpectedDelete)}");

        // ---------- 三、这些删除入口说的必须是【文件夹】，不能是某个音频 ----------
        // 需求 §19：不得出现「☑ Impact_01.wav / [删除 WAV]」这种主要清理操作。
        Assert.All(
            deleteLabels,
            label => Assert.DoesNotContain(".wav", label, StringComparison.OrdinalIgnoreCase));

        // ---------- 四、含「清理」的按钮只能是这几个精确的名字 ----------
        // Stage 9 多出来的那一个是空文件夹清理 —— 它同样必须由用户逐个勾选、
        // 再经过一次确认，而且它只针对【空目录】，不碰任何音频。
        string[] allowedCleanupLabels = ["执行清理", "取消清理", "清理选中空文件夹…"];

        var cleanupLabels = labels
            .Where(label => label.Contains("清理", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(cleanupLabels);

        var unexpected = cleanupLabels
            .Where(label => !allowedCleanupLabels.Contains(label, StringComparer.Ordinal))
            .ToList();

        Assert.True(
            unexpected.Count == 0,
            $"界面里出现了未预期的清理入口：{string.Join("、", unexpected)}");
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>
    /// 在临时数据目录上建一套服务 + 视图模型，再把窗口造出来。
    /// </summary>
    internal static MainWindow CreateWindow(TempDataRoot data)
    {
        // 注入假的回收站：冒烟测试也绝不允许真的动到磁盘上的任何文件。
        var services = AppServices.Create(new AppPaths(data.Root), new FakeRecycleBinService(), TempDataRoot.JournalMode);

        // 让临时目录知道该清哪个连接池（收尾时按连接串精确清，不动别人的）
        data.Database = services.Database;

        return CreateWindow(services);
    }

    /// <summary>
    /// 用一个已经建好的服务集合造窗口。
    ///
    /// 运行时流程测试需要「先扫描 + 先算 Hash，再开窗口」，
    /// 所以服务必须由调用方准备好，不能在这里重新建一份。
    /// </summary>
    internal static MainWindow CreateWindow(AppServices services)
    {
        var viewModel = new MainViewModel(services);

        return new MainWindow(viewModel)
        {
            // 不要真的在屏幕上闪一个窗口：挪到屏幕外、全透明、不占任务栏。
            // 但 HWND 照样创建、布局照样跑、绑定照样挂 —— 要验证的正是这些。
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            Opacity = 0,
            Left = -32000,
            Top = -32000,
        };
    }

    /// <summary>取窗口的外壳状态机（辅助面板的开关状态都在它身上）。</summary>
    internal static ShellViewModel ShellOf(DependencyObject window) =>
        window is FrameworkElement { DataContext: MainViewModel viewModel }
            ? viewModel.Shell
            : throw new InvalidOperationException("主窗口的 DataContext 不是 MainViewModel。");

    /// <summary>
    /// 逐个界面表面走一遍，把每一处出现的按钮文字收集起来。
    ///
    /// ============================================================
    /// 【为什么必须逐个走】
    /// ============================================================
    /// 1. WPF 的 TabControl 是「用到才创建」的：
    ///    没被选中过的页签里的控件根本不存在，里面的绑定自然也从来没被解析过 ——
    ///    只 Show() 一次的话，第二个工作区里的绑定错误完全测不出来；
    ///    反过来，切走之后上一页的视觉子树会被摘掉，
    ///    所以必须【每切一页就收集一次】，最后合起来看。
    ///
    /// 2. 辅助面板（音效库 / 文件列表 / 更多 / 后台任务 / 空文件夹）在关闭时
    ///    虽然仍留在视觉树里（Visibility=Collapsed 不会移除元素），
    ///    但这里还是逐个打开一遍 —— 因为「打开」这个动作本身会让
    ///    面板内部那些【依赖可见性的绑定和模板】真正跑起来，
    ///    而它们才是最容易写错的部分。
    ///
    /// 这一条正是那个 ProgressBar 崩溃能躲过前面所有测试的原因之一。
    /// </summary>
    internal static List<string> CollectButtonLabelsFromEverySurface(DependencyObject window)
    {
        var labels = new List<string>();
        var tabControl = StaTestHost.FindFirst<TabControl>(window);

        if (tabControl is not null)
        {
            for (var index = 0; index < tabControl.Items.Count; index++)
            {
                tabControl.SelectedIndex = index;
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                labels.AddRange(CollectActionButtonLabels(window));
            }
        }
        else
        {
            labels.AddRange(CollectActionButtonLabels(window));
        }

        // 逐个打开辅助面板，收集它们内部的按钮。
        if (window is FrameworkElement { DataContext: MainViewModel viewModel })
        {
            ShellPanel[] surfaces =
            [
                ShellPanel.Library,
                ShellPanel.FileList,
                ShellPanel.MoreMenu,
                ShellPanel.TaskCenter,
                ShellPanel.EmptyFolders,
            ];

            foreach (var surface in surfaces)
            {
                viewModel.Shell.Open(surface);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));
                labels.AddRange(CollectActionButtonLabels(window));
                viewModel.Shell.CloseAllPanels();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(80));
            }
        }

        return labels.Distinct().ToList();
    }

    /// <summary>
    /// 把主窗口的 TabControl 切到第 <paramref name="index"/> 页并等布局跑完。
    ///
    /// 单独抽出来是因为「切页」这件事必须显式做：
    /// 停在别的页上时，这一页里的控件是不存在的。
    /// </summary>
    internal static void ActivateTab(DependencyObject window, int index)
    {
        var tabControl = StaTestHost.FindFirst<TabControl>(window);

        if (tabControl is null)
        {
            return;
        }

        tabControl.SelectedIndex = index;
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
    }

    /// <summary>
    /// 按【页签文字】切到某个一级工作区。
    ///
    /// ⚠️ 刻意不按下标切。Stage 9.6 把「音效包重复清理」放到了第一个 ——
    ///    如果测试写死 <c>ActivateTab(window, 0)</c> 来表示「切到精确重复」，
    ///    那这个改动会让四条测试默默地去到了错的页面，
    ///    而它们多半还是会「通过」（因为找不到控件时会抛异常，但
    ///    「找到的是另一页的按钮」不会）。按文字切就不会有这种歧义。
    /// </summary>
    internal static void ActivateWorkspace(DependencyObject window, string header)
    {
        var tabControl = StaTestHost.FindFirst<TabControl>(window);

        if (tabControl is null)
        {
            throw new InvalidOperationException("主窗口里找不到一级工作区的宿主 TabControl。");
        }

        for (var index = 0; index < tabControl.Items.Count; index++)
        {
            if (tabControl.Items[index] is TabItem item
                && string.Equals(item.Header as string, header, StringComparison.Ordinal))
            {
                tabControl.SelectedIndex = index;
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                return;
            }
        }

        throw new InvalidOperationException($"主窗口里找不到名为「{header}」的一级工作区。");
    }

    /// <summary>沿视觉树收集所有【操作类】按钮的文字（不含顶栏导航）。</summary>
    private static List<string> CollectActionButtonLabels(DependencyObject root) =>
        StaTestHost.FindAll<ButtonBase>(root)
            .Where(button => !IsNavigationButton(button))
            .Select(button => button.Content)
            .OfType<string>()
            .ToList();

    /// <summary>沿视觉树收集所有【顶栏导航】按钮的文字。</summary>
    internal static List<string> CollectNavLabels(DependencyObject root) =>
        StaTestHost.FindAll<ButtonBase>(root)
            .Where(IsNavigationButton)
            .Select(button => button.Content)
            .OfType<string>()
            .ToList();

    /// <summary>
    /// 这个按钮是不是「顶栏导航」。
    ///
    /// 判据是 <c>x:Name</c> 以 <c>Nav</c> 开头。用名字而不是用内容来判，
    /// 是因为「音效包重复清理」这个【导航标签】里含「清理」两个字 ——
    /// 按内容判的话，规则要么把它误伤，要么就得为它开一个白名单口子。
    /// </summary>
    private static bool IsNavigationButton(ButtonBase button) =>
        button.Name.StartsWith("Nav", StringComparison.Ordinal);
}
