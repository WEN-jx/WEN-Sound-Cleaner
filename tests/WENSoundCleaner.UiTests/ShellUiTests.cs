using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WENSoundCleaner.App;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 外壳（一级工作区 + 辅助面板 + 后台任务 + 状态栏）的规则测试。
///
/// ============================================================
/// 【为什么这一组必须存在】
/// ============================================================
/// 需求 §25 给辅助面板写了一整套生命周期规则：默认关闭、同层互斥、
/// 切页全关、不自动打开、不记住打开状态、Esc 一次只关一层、
/// 不悬停打开、不移开关闭、只记尺寸不自动打开……
///
/// 这些规则里有一大半【光靠点界面是点不到的】：
///   · 「扫描完成时不许自动打开面板」—— 得真的跑一次扫描才知道；
///   · 「不许悬停打开」—— 根本没有一个「点一下」能证明它不存在；
///   · 「切页之后不许记住上次开的是哪个面板」—— 得先开、再切、再看。
///
/// 所以它们必须变成可以逐条断言的测试，而不是靠人记得去点。
///
/// 纯状态机的部分不需要窗口（<see cref="ShellViewModel"/> 里没有一个 WPF 类型）；
/// 涉及布局 / 真实扫描的那几条才真的开窗口。
/// </summary>
[Collection("UI")]
public sealed class ShellUiTests
{
    /// <summary>
    /// 后台任务类测试（扫描 / Hash）的夹具规模。
    ///
    /// ============================================================
    /// 【为什么需要一个明确的量级，而不是随手写个数】
    /// ============================================================
    /// 「扫描 / Hash 还在跑」是这一组断言的【前提】，而这个前提是会过期的：
    /// 2500 个文件在这台机器上整趟扫描只要 ~215 毫秒 ——
    /// 和一次 <c>PumpDispatcher</c> 同一个量级，等测试反应过来，任务早跑完了。
    ///
    /// 6000 个文件给出的实测值是：扫描 501 毫秒、Hash 855 毫秒，
    /// 观测窗口才有一倍以上的余量（真跑一次量出来的，不是估的）。
    ///
    /// 这也不是「加延时换绿」：真实场景是十几万个文件跑几秒到几十秒，
    /// 小夹具只是把测试退化成了「赌后台线程和 STA 线程谁先跑到」。
    /// </summary>
    private const int TaskRunFileCount = 6000;

    // ================================================================
    // 默认状态
    // ================================================================

    /// <summary>
    /// 打开软件时：所有辅助面板都是关的，停在「音效包重复清理」。
    ///
    /// 需求 §25.1：辅助面板默认【关闭】。
    /// 需求 §25.29：空闲画面应该几乎是空的。
    /// </summary>
    [Fact]
    public void Defaults_EveryPanelIsClosed_AndTheFirstWorkspaceIsPackageCleanup()
    {
        var shell = new ShellViewModel();

        Assert.Equal(ShellPanel.None, shell.ActivePanel);
        Assert.False(shell.IsLibraryPanelOpen);
        Assert.False(shell.IsFileListPanelOpen);
        Assert.False(shell.IsMoreMenuOpen);
        Assert.False(shell.IsTaskCenterOpen);
        Assert.False(shell.IsEmptyFolderToolOpen);
        Assert.False(shell.IsAnyPanelOpen);

        Assert.Equal(ShellWorkspace.PackageCleanup, shell.ActiveWorkspace);
        Assert.Equal(0, shell.ActiveWorkspaceIndex);
        Assert.True(shell.IsPackageWorkspaceActive);
        Assert.False(shell.IsDuplicateWorkspaceActive);
    }

    /// <summary>
    /// 音效库和文件列表是【同一层】，永远不能同时打开。
    ///
    /// 需求 §25.7 点名批评的就是「左边音效库、右边文件列表、中间主工作区」
    /// 那种排法 —— 主工作区会被挤成一个窄条。
    /// </summary>
    [Fact]
    public void SameTierPanels_AreMutuallyExclusive()
    {
        var shell = new ShellViewModel();

        shell.Open(ShellPanel.Library);
        Assert.True(shell.IsLibraryPanelOpen);

        shell.Open(ShellPanel.FileList);
        Assert.True(shell.IsFileListPanelOpen);
        Assert.False(shell.IsLibraryPanelOpen);

        shell.Open(ShellPanel.Library);
        Assert.True(shell.IsLibraryPanelOpen);
        Assert.False(shell.IsFileListPanelOpen);

        // 打开一个系统级面板（后台任务）也要把二级面板让开。
        shell.Open(ShellPanel.TaskCenter);
        Assert.True(shell.IsTaskCenterOpen);
        Assert.False(shell.IsLibraryPanelOpen);

        // 工具页同理。
        shell.Open(ShellPanel.EmptyFolders);
        Assert.True(shell.IsEmptyFolderToolOpen);
        Assert.False(shell.IsTaskCenterOpen);
    }

    // ================================================================
    // 开 / 关
    // ================================================================

    /// <summary>
    /// 同一个入口点第二次 = 关掉它（需求 §25.3 / §25.11）。
    /// </summary>
    [Fact]
    public void ClickingTheSameEntryTwice_ClosesThePanel()
    {
        var shell = new ShellViewModel();

        shell.Toggle(ShellPanel.Library);
        Assert.True(shell.IsLibraryPanelOpen);

        shell.Toggle(ShellPanel.Library);
        Assert.False(shell.IsLibraryPanelOpen);
        Assert.Equal(ShellPanel.None, shell.ActivePanel);
    }

    /// <summary>
    /// 点面板上的 × 只关它自己 —— 不会顺手把别的东西也关掉。
    ///
    /// 这条防的是「关闭请求过期」：用户点了 × 之后马上打开了另一个面板，
    /// 那个迟到的关闭不该把新的那个关掉。
    /// </summary>
    [Fact]
    public void ClosingAPanelThatIsNotOpen_IsAHarmlessNoOp()
    {
        var shell = new ShellViewModel();

        shell.Open(ShellPanel.FileList);
        shell.Close(ShellPanel.Library);

        Assert.True(shell.IsFileListPanelOpen, "关一个没开着的面板，不该把当前这个关掉。");

        shell.Close(ShellPanel.FileList);
        Assert.Equal(ShellPanel.None, shell.ActivePanel);
    }

    // ================================================================
    // 切工作区
    // ================================================================

    /// <summary>
    /// 切换一级工作区必须把所有辅助面板关掉（需求 §25.22）。
    /// </summary>
    [Theory]
    [InlineData(ShellPanel.Library)]
    [InlineData(ShellPanel.FileList)]
    [InlineData(ShellPanel.MoreMenu)]
    [InlineData(ShellPanel.TaskCenter)]
    [InlineData(ShellPanel.EmptyFolders)]
    public void SwitchingWorkspace_ClosesEveryPanel(ShellPanel panel)
    {
        var shell = new ShellViewModel();

        shell.Open(panel);
        Assert.Equal(panel, shell.ActivePanel);

        shell.ActiveWorkspaceIndex = 1;

        Assert.Equal(ShellPanel.None, shell.ActivePanel);
        Assert.False(shell.IsAnyPanelOpen);
    }

    /// <summary>
    /// 而且【不记住】上次开的是哪个（需求 §25.23）。
    ///
    /// 这条比「关掉」更强：用户切回原来那个工作区时，面板也【不该】自己回来。
    /// 理由：面板里装的是上一个上下文的数据（「A 独有 · 18 个文件」），
    /// 切回来的时候那个上下文已经没了，自动弹出来只会误导人。
    /// </summary>
    [Fact]
    public void SwitchingWorkspace_DoesNotRememberWhichPanelWasOpen()
    {
        var shell = new ShellViewModel();

        shell.Open(ShellPanel.FileList, "A 独有 · 18 个文件");
        shell.ActiveWorkspaceIndex = 1;
        shell.ActiveWorkspaceIndex = 0;

        Assert.Equal(ShellPanel.None, shell.ActivePanel);
        Assert.False(shell.IsFileListPanelOpen);
    }

    /// <summary>
    /// 顶栏的分段按钮和 TabControl 的 SelectedIndex 是同一个状态。
    ///
    /// 两个方向都要能走：点按钮 → 换页；测试 / 代码改 SelectedIndex → 按钮高亮跟着变。
    /// </summary>
    [Fact]
    public void WorkspaceIndex_AndWorkspaceEnum_StayInSync()
    {
        var shell = new ShellViewModel();

        shell.ActiveWorkspaceIndex = 1;
        Assert.Equal(ShellWorkspace.ExactDuplicate, shell.ActiveWorkspace);
        Assert.True(shell.IsDuplicateWorkspaceActive);
        Assert.False(shell.IsPackageWorkspaceActive);

        shell.ActiveWorkspace = ShellWorkspace.PackageCleanup;
        Assert.Equal(0, shell.ActiveWorkspaceIndex);
        Assert.True(shell.IsPackageWorkspaceActive);
    }

    /// <summary>
    /// 越界的下标要被夹回去，而不是把界面带到一个空页上。
    /// </summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(99)]
    public void WorkspaceIndex_OutOfRange_FallsBackToTheFirstWorkspace(int index)
    {
        var shell = new ShellViewModel();

        shell.ActiveWorkspaceIndex = index;

        Assert.Equal(ShellWorkspace.PackageCleanup, shell.ActiveWorkspace);
    }

    // ================================================================
    // Esc：一次只关一层
    // ================================================================

    /// <summary>
    /// 什么都没开的时候，Esc 【不】做任何事 —— 界面层要把它交给页面自己处理。
    ///
    /// 这一条守的是「Esc 不等于退出程序 / 不等于取消任务」。
    /// </summary>
    [Fact]
    public void Escape_WithNothingOpen_IsNotHandled()
    {
        var shell = new ShellViewModel();

        Assert.False(shell.HandleEscape());
        Assert.Equal(ShellPanel.None, shell.ActivePanel);
    }

    /// <summary>
    /// 开着一个面板时，Esc 关掉它并说「我处理了」。
    ///
    /// ⚠️ 而且一次只关【一层】。把所有东西一起关掉看起来更省事，
    ///    但用户按 Esc 的意思是「退一步」，不是「全部推倒重来」。
    /// </summary>
    [Theory]
    [InlineData(ShellPanel.Library)]
    [InlineData(ShellPanel.FileList)]
    [InlineData(ShellPanel.MoreMenu)]
    [InlineData(ShellPanel.TaskCenter)]
    [InlineData(ShellPanel.EmptyFolders)]
    public void Escape_ClosesOneLayerAtATime(ShellPanel panel)
    {
        var shell = new ShellViewModel();

        shell.Open(panel);

        Assert.True(shell.HandleEscape());
        Assert.Equal(ShellPanel.None, shell.ActivePanel);

        // 第二次按 Esc 就没有东西可关了 —— 交给页面。
        Assert.False(shell.HandleEscape());
    }

    // ================================================================
    // 尺寸：只记住尺寸
    // ================================================================

    /// <summary>
    /// 面板宽度被夹在需求 §25.25 给的区间里。
    /// </summary>
    [Theory]
    [InlineData(10, 220)]
    [InlineData(250, 250)]
    [InlineData(4000, 280)]
    public void LibraryPanelWidth_IsClamped(double input, double expected)
    {
        var shell = new ShellViewModel { LibraryPanelWidth = input };

        Assert.Equal(expected, shell.LibraryPanelWidth);
    }

    [Theory]
    [InlineData(10, 300)]
    [InlineData(360, 360)]
    [InlineData(4000, 420)]
    public void FileListPanelWidth_IsClamped(double input, double expected)
    {
        var shell = new ShellViewModel { FileListPanelWidth = input };

        Assert.Equal(expected, shell.FileListPanelWidth);
    }

    /// <summary>
    /// ⭐ 记住了尺寸【绝不】等于自动打开面板（需求 §25.24）。
    ///
    /// 这是这一组里最容易被实现错的一条：一个「顺手把上次状态也存下来」
    /// 的改动就会让它失效，而症状是「用户下次打开软件，主工作区被一个
    /// 自己没打开过的面板挡着」—— 用户会以为软件坏了。
    ///
    /// 所以这里显式地走一遍：设置宽度 → 新建一个外壳 → 面板仍然是关的。
    /// </summary>
    [Fact]
    public void RememberingPanelWidths_NeverOpensAPanel()
    {
        var shell = new ShellViewModel
        {
            LibraryPanelWidth = 275,
            FileListPanelWidth = 415,
        };

        Assert.Equal(275, shell.LibraryPanelWidth);
        Assert.Equal(415, shell.FileListPanelWidth);

        Assert.Equal(ShellPanel.None, shell.ActivePanel);
        Assert.False(shell.IsAnyPanelOpen);
    }

    // ================================================================
    // 上下文标题
    // ================================================================

    /// <summary>
    /// 文件列表的标题必须带上「这一批是什么、有几个」（需求 §25.5）。
    /// </summary>
    [Fact]
    public void FileListPanelTitle_IsContextual()
    {
        Assert.Equal("A 独有 · 18 个文件", ShellViewModel.BuildFileListTitle("A 独有", 18));
        Assert.Equal("重复文件 · 1,466 个文件", ShellViewModel.BuildFileListTitle("重复文件", 1466));
        Assert.Equal("文件列表 · 0 个文件", ShellViewModel.BuildFileListTitle("   ", 0));
    }

    /// <summary>
    /// 打开面板时传的上下文标题要真的被记住 —— 而不是永远显示默认的那一个。
    /// </summary>
    [Fact]
    public void OpeningWithAContext_RemembersIt_AndFallsBackToTheDefault()
    {
        var shell = new ShellViewModel();

        shell.Open(ShellPanel.FileList, "A 独有 · 18 个文件");
        Assert.Equal("A 独有 · 18 个文件", shell.FileListPanelTitle);

        shell.CloseAllPanels();
        shell.Open(ShellPanel.FileList);
        Assert.Equal(ShellViewModel.FileListDefaultTitle, shell.FileListPanelTitle);

        shell.Open(ShellPanel.Library, "Library_A · 文件");
        Assert.Equal("Library_A · 文件", shell.LibraryPanelTitle);

        shell.Open(ShellPanel.Library);
        Assert.Equal(ShellViewModel.LibraryDefaultTitle, shell.LibraryPanelTitle);
    }

    // ================================================================
    // 结构性护栏：不许有「悬停打开 / 移开关闭」
    // ================================================================

    /// <summary>
    /// ⭐ 外壳的状态机上【不存在】任何和「悬停 / 鼠标移开」有关的方法
    /// （需求 §25.18 / §25.19）。
    ///
    /// ============================================================
    /// 【为什么用反射守而不是用「点一下看看」】
    /// ============================================================
    /// 「悬停会自动打开」这件事是【一个不存在的行为】，没法通过操作来证明。
    /// 但可以让它没法被悄悄加进来：只要 API 上不存在
    /// Hover / MouseOut / MouseLeave 这类方法，XAML 就算写了
    /// MouseEnter 也调不到任何「打开面板」的能力。
    ///
    /// 这条护栏的价值在于：以后有人想加「鼠标移上去自动展开」的时候，
    /// 他会先看到这条测试失败，然后回来读这段注释。
    /// </summary>
    [Fact]
    public void ShellViewModel_HasNoHoverOrMouseOutApi()
    {
        string[] forbiddenFragments = ["hover", "mouseout", "mouseleave", "mouseenter"];

        var methodNames = typeof(ShellViewModel)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .ToList();

        var propertyNames = typeof(ShellViewModel)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(property => property.Name)
            .ToList();

        var offenders = methodNames
            .Concat(propertyNames)
            .Where(name => forbiddenFragments.Any(
                fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"外壳状态机上出现了悬停相关的 API：{string.Join("、", offenders)}。"
            + "辅助面板【绝不能】因为鼠标悬停而打开或关闭。");

        Assert.NotEmpty(methodNames);
    }

    /// <summary>
    /// ⭐ 主窗口的 XAML 里【不许】出现 MouseEnter / MouseLeave 事件处理器
    /// （需求 §25.18 / §25.19）。
    ///
    /// 光守状态机的 API 还不够：XAML 完全可以自己写一个
    /// <c>MouseEnter="Foo"</c>，然后在 Foo 里改 Visibility ——
    /// 那样反射测试是看不见的。所以这里直接扫源文件。
    ///
    /// ⚠️ 只扫 MainWindow.xaml，不扫主题文件：主题里的
    ///    <c>IsMouseOver</c> 触发器是用来做按钮变色（那是正常的、
    ///    也是必须有的），它改不了任何面板的开关。
    /// </summary>
    [Fact]
    public void MainWindowXaml_HasNoHoverEventHandlers()
    {
        var xaml = File.ReadAllText(FindRepositoryFile(
            Path.Combine("src", "WENSoundCleaner.App", "MainWindow.xaml")));

        Assert.DoesNotContain("MouseEnter", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MouseLeave", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsMouseOver", xaml, StringComparison.Ordinal);
    }

    // ================================================================
    // 真窗口：布局与状态栏
    // ================================================================

    /// <summary>
    /// ⭐ 辅助面板是【浮层】，绝不挤压主工作区（需求 §25.25 / §25.26）。
    ///
    /// 断言的是「打开面板前后，主工作区的实际宽度一模一样」。
    /// 这条比「看起来没被挤扁」有分量得多：它直接量了布局结果，
    /// 以后谁把面板改成常驻列，这里会立刻红。
    /// </summary>
    [Fact]
    public void OpeningAPanel_NeverSqueezesTheMainWorkspace()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                var shell = MainWindowSmokeTests.ShellOf(window);
                var tabControl = StaTestHost.FindByName<TabControl>(window, "MainTabControl");

                var before = tabControl.ActualWidth;

                Assert.True(before > 400, $"主工作区宽度只有 {before}，窗口布局没跑起来。");

                shell.Open(ShellPanel.Library);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                Assert.Equal(before, tabControl.ActualWidth, 1);

                shell.Open(ShellPanel.FileList);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                Assert.Equal(before, tabControl.ActualWidth, 1);

                shell.Open(ShellPanel.TaskCenter);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                Assert.Equal(before, tabControl.ActualWidth, 1);

                shell.CloseAllPanels();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));
                Assert.Equal(before, tabControl.ActualWidth, 1);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐ 空闲时：状态栏那一句是「空闲」，没有任何进度条露在外面，
    /// 而且【没有任何一根可见的进度条处在不确定态】。
    ///
    /// 需求 §十一 点名批评的就是「即使没有扫描，也一直在那里动」。
    /// 一个 <c>IsIndeterminate="True"</c> 的进度条会自己一直跑 ——
    /// 所以「空闲时没有可见的不确定态进度条」就是那条要求的可执行版本。
    /// </summary>
    [Fact]
    public void WhenIdle_TheStatusBarShowsNothingButIdle_AndNothingAnimates()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                var viewModel = (MainViewModel)window.DataContext;

                Assert.False(viewModel.HasActiveTask);
                Assert.Equal("空闲", viewModel.StatusBarText);
                Assert.False(viewModel.ShowStatusBarProgress);

                var statusProgress = StaTestHost.FindByName<ProgressBar>(window, "ShellStatusProgress");

                Assert.False(statusProgress.IsVisible, "空闲时状态栏不该露出进度条。");

                // 整棵树扫一遍：任何【看得见】的进度条都不许是不确定态。
                var visibleIndeterminate = StaTestHost
                    .FindAll<ProgressBar>(window)
                    .Where(bar => bar.IsVisible && bar.IsIndeterminate)
                    .ToList();

                Assert.True(
                    visibleIndeterminate.Count == 0,
                    $"空闲时有 {visibleIndeterminate.Count} 根可见的进度条处在不确定态 —— "
                    + "它们会一直自己动，正是需求 §十一 要消掉的东西。");

                // 顶栏那个入口空闲时就是一个小点。
                Assert.Equal("●", viewModel.TaskEntryText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐ Hash 必须真的能取消，而且按钮的可用状态要跟着会话走。
    ///
    /// ============================================================
    /// 【为什么这条不是「点一下看看它停不停」】
    /// ============================================================
    /// 真跑一次 Hash 再等它跑到一半，是要看运气的 —— 小库一瞬间就算完了。
    /// 但这里要守的东西其实【不依赖跑多久】：
    /// 「有没有一个可以取消的会话」在 <c>StartHashAsync</c> 返回的那一刻就已经定了
    /// （它是同步给 <c>_hashSession</c> 赋值的，完成回调要等消息泵才会跑）。
    ///
    /// 所以直接断言状态机的三个时刻：
    /// 空闲不可取消 → 跑起来可取消 → 取消之后又变回不可取消。
    ///
    /// 这条是【验收走查逼出来的】：走查在真实库上点了「计算 Hash」，
    /// SFX 库有 172,122 个文件要读几十 GB，结果发现界面上根本没有取消入口 ——
    /// 会话的 Cancel() 只在关窗口的 Dispose 里被调用过。
    /// 扫描有「取消」、补读有「取消补读」，只有 Hash 没有。
    ///
    /// ============================================================
    /// 【⚠️ 为什么夹具必须先扫描、而且必须够大】
    /// ============================================================
    /// 上面那句「不依赖跑多久」【只对了一半】，第一版就是栽在这里的：
    ///
    ///   <c>StartHashAsync</c> 里 <c>IsHashing = true</c> 之后紧接着
    ///   <c>_ = ContinueAfterHashAsync(session)</c>，而后者第一步就是
    ///   <c>await session.Completion</c>。await 一个【已经完成】的任务不会
    ///   回消息循环，而是【当场】把续体跑完 —— 于是 finally 里的
    ///   <c>IsHashing = false</c> 就在 StartHashAsync 内部执行掉了。
    ///
    /// 原来的夹具造了 2 个 4KB 文件、而且【从来没扫描过】—— 库里一条待算记录
    /// 都没有，整个 Hash 只是一次「查一下有没有活」的数据库往返，一两毫秒就结束。
    /// 这和「STA 线程从 StartHash 走到 await」是同一个量级，
    /// 于是「正在算」这个状态到底有没有被外面观察到，全看谁先跑到 ——
    /// 断言随机变红（实测：进程里线程池越热越容易红）。
    ///
    /// 所以这里先真扫一遍造出 6000 条待算记录（Hash 实测要跑 ~0.9 秒），
    /// 运行状态才是稳定可观察的。这不是「为了过测试加延时」——
    /// 被测的东西（一个有 172,122 个文件的库）本来就是跑几十秒的，
    /// 是原夹具把它退化成了一个根本不像真实场景的空任务。
    /// </summary>
    [Fact]
    public async Task HashTask_CanBeCancelled_AndTheButtonFollowsTheSession()
    {
        using var fixture = new DuplicateFixture();

        for (var index = 0; index < TaskRunFileCount; index++)
        {
            fixture.CreateAudioFile($"hashcancel_{index}.wav", 4096, (byte)(index % 251));
        }

        // 先扫描：没有扫描就没有「待算 Hash」的记录，Hash 会瞬间空转结束。
        await fixture.ScanAsync();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(fixture.Services);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var viewModel = (MainViewModel)window.DataContext;
                var cancel = StaTestHost.FindByName<Button>(window, "CancelHashButton");

                // ---------- 1. 空闲：不可取消 ----------
                Assert.False(viewModel.IsHashing);
                Assert.False(viewModel.CanCancelHash);
                Assert.False(cancel.IsEnabled, "空闲时「取消」不该是亮的。");

                // ---------- 2. 跑起来：可以取消 ----------
                Assert.Null(viewModel.StartHashAsync().GetAwaiter().GetResult());

                Assert.True(viewModel.IsHashing, "StartHashAsync 返回之后就该是「正在算」的状态。");
                Assert.True(
                    viewModel.CanCancelHash,
                    "Hash 跑起来之后必须可以取消 —— 它是最慢的任务，停不下来是不可接受的。");

                // 界面上的按钮也要跟着亮：视图模型对了、绑定没接上一样是白搭。
                //
                // ⚠️ 这里等的是【按钮自己亮起来】这个可观察状态，不是「推够久了所以它该亮了」。
                //    按钮的可用性是绑在 CanCancelHash 上的，而 CanCancelHash 的通知是
                //    在进度回调里发出去的 —— 那要等消息循环把回调跑掉。
                //    Hash 现在要跑 ~0.9 秒，所以「等到它亮」是稳的；
                //    反过来说，如果这里等到超时都等不到，那要么是夹具又退化成了空任务，
                //    要么是真的「绑定没接上」—— 诊断信息会把两种情况分开。
                StaTestHost.WaitUntil(
                    () => cancel.IsEnabled,
                    "Hash 运行中「取消」按钮亮起来",
                    () => $"IsHashing={viewModel.IsHashing}"
                        + $"、CanCancelHash={viewModel.CanCancelHash}"
                        + $"、CancelHashButton.IsEnabled={cancel.IsEnabled}"
                        + $"、HashStatusText={viewModel.HashStatusText}"
                        + $"、进度={viewModel.HashedCountText}",
                    TimeSpan.FromSeconds(30));

                // 会话必须【还在跑】—— 否则上面那条断言考的就成了「谁先跑完」。
                Assert.True(viewModel.IsHashing, "Hash 已经跑完了，这条测试失去意义。");

                // WPF 的单向绑定在源抛 PropertyChanged 时是【同步】把值写进目标依赖属性的
                // （被推迟的只是渲染，不是属性值），所以推完消息循环这里必定是最新值。
                Assert.True(
                    cancel.IsEnabled,
                    $"CanCancelHash 已经是 {viewModel.CanCancelHash}、IsHashing 是 {viewModel.IsHashing}，"
                    + "按钮却还是灰的 —— 绑定没接上。");

                // ---------- 3. 取消之后：又变回不可取消 ----------
                viewModel.CancelHash();

                StaTestHost.WaitUntil(
                    () => !viewModel.IsHashing,
                    "Hash 停下来",
                    () => $"IsHashing={viewModel.IsHashing}"
                        + $"、CanCancelHash={viewModel.CanCancelHash}"
                        + $"、HashStatusText={viewModel.HashStatusText}",
                    TimeSpan.FromSeconds(30));

                Assert.False(viewModel.CanCancelHash);

                StaTestHost.WaitUntil(
                    () => !cancel.IsEnabled,
                    "Hash 停下后「取消」按钮变灰",
                    () => $"IsHashing={viewModel.IsHashing}"
                        + $"、CanCancelHash={viewModel.CanCancelHash}"
                        + $"、CancelHashButton.IsEnabled={cancel.IsEnabled}",
                    TimeSpan.FromSeconds(30));

                Assert.False(cancel.IsEnabled, "取消之后「取消」应该又变灰。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐ 扫描跑起来的时候，「暂停 / 取消」必须真的亮起来，跑完又回到灰。
    ///
    /// ============================================================
    /// 【和上面那条 Hash 是一对，守的是同一个 bug 的另一半】
    /// ============================================================
    /// 这三个按钮的可用性是按【会话状态】（Preparing / Running / Paused）算出来的，
    /// 而 <c>StartScanAsync()</c> 是【立刻返回】的 —— 那一刻后台线程还没把状态
    /// 改成 Running，算出来的是「不能取消」。偏偏 <c>RaiseCommandStates()</c>
    /// 之后再也没有被调用过，于是三个按钮【永久灰着】：
    /// 用户既暂停不了也取消不了正在跑的扫描。
    ///
    /// Hash 那条测的是「同一个机制在 Hash 上通不通」；
    /// 这条测扫描这一半。两者共用 <c>RaiseTaskSummaryStates()</c> 里那五条通知，
    /// 但分属两个会话字段（<c>_scanSession</c> / <c>_hashSession</c>）——
    /// 只测一头的话，另一头漏掉通知照样全绿。
    ///
    /// ============================================================
    /// 【⚠️ 这条以前是随机红的，两处原因都出在「怎么等」上】
    /// ============================================================
    /// 要断言的事（「扫描运行中按钮是亮的」）只在【扫描进行中】才成立，
    /// 所以「扫描还在跑」是它的前提 —— 而那个前提是会过期的：
    ///
    ///   1. 【夹具太小】原来造 2500 个文件。实测：这台机器上整趟扫描只要 ~215 毫秒，
    ///      和一次 <c>PumpDispatcher</c> 是同一个量级。测试还没来得及看，扫描已经跑完了。
    ///      现在造 6000 个 —— 实测扫描 501 毫秒，观测窗口才有一倍以上余量。
    ///      （这不是「加延时换绿」：真实场景就是十几万个文件跑几秒到几十秒，
    ///      2500 个文件把这条测试退化成了「赌谁先跑完」。）
    ///
    ///   2. 【用固定时长代替状态】原来是 <c>PumpDispatcher(150ms)</c> 之后直接断言按钮亮着。
    ///      而按钮的可用性通知是在【进度回调】里发出去的（见 RaiseTaskSummaryStates），
    ///      推固定时长并不保证那一步已经跑完 —— 更要命的是，
    ///      150 毫秒加上前面等 <c>CanCancelScan</c> 的 ~60 毫秒，
    ///      正好把整趟 215 毫秒的扫描整个推完，按钮又灰了回去。
    ///      实测 10 次红 3 次，红的永远是这一行，而那一刻的实际状态是
    ///      <c>IsScanning=False</c>、<c>ScanStatusText=已完成</c>、<c>2,500 / 2,500</c> ——
    ///      铁证：不是「按钮没通知」，是「扫描已经结束了」。
    ///
    /// 现在改成等【按钮自己亮起来】这个可观察、可验证的目标状态：
    /// 它同时证明了「会话在跑」和「绑定接上了」，比推时间可靠得多，
    /// 而且超时会连实际状态一起报出来（见 <c>StaTestHost.WaitUntil</c>）。
    ///
    /// 参考量级：真实库 15,744 个文件增量扫描耗时 4.5 秒。
    /// </summary>
    [Fact]
    public void ScanTask_PauseAndCancelLightUp_WhileItRuns()
    {
        using var fixture = new DuplicateFixture();

        for (var index = 0; index < TaskRunFileCount; index++)
        {
            fixture.CreateAudioFile($"scanrun_{index}.wav", 4096, (byte)(index % 251));
        }

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(fixture.Services);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var viewModel = (MainViewModel)window.DataContext;

                var pause = StaTestHost.FindByName<Button>(window, "PauseScanButton");
                var resume = StaTestHost.FindByName<Button>(window, "ResumeScanButton");
                var cancel = StaTestHost.FindByName<Button>(window, "CancelScanButton");

                // ---------- 1. 空闲：三个都是灰的 ----------
                Assert.False(viewModel.IsScanning);

                Assert.False(pause.IsEnabled, "空闲时「暂停」不该是亮的。");
                Assert.False(resume.IsEnabled, "空闲时「继续」不该是亮的。");
                Assert.False(cancel.IsEnabled, "空闲时「取消」不该是亮的。");

                // ---------- 2. 跑起来：暂停 / 取消亮，继续仍然灰 ----------
                Assert.Null(viewModel.StartScanAsync().GetAwaiter().GetResult());

                StaTestHost.WaitUntil(
                    () => viewModel.CanCancelScan,
                    "扫描进入「可以取消」的状态",
                    () => $"IsScanning={viewModel.IsScanning}、ScanStatusText={viewModel.ScanStatusText}",
                    TimeSpan.FromSeconds(30));

                // 等到「暂停 / 取消」按钮【真的】亮起来。
                //
                // ⚠️ 不能写成「推 150 毫秒，然后假定它亮了」：
                //    按钮的通知是在进度回调里才发出去的，推固定时长不保证那一步已经跑完；
                //    而 150 毫秒 + 前面那 ~60 毫秒正好能推完整趟扫描，按钮又灰回去。
                //    等一个可观察的目标状态才是可靠的 —— 详见上面类注释里的实测记录。
                StaTestHost.WaitUntil(
                    () => pause.IsEnabled && cancel.IsEnabled,
                    "扫描运行中「暂停 / 取消」按钮亮起来",
                    () => $"IsScanning={viewModel.IsScanning}"
                        + $"、CanPauseScan={viewModel.CanPauseScan}"
                        + $"、CanResumeScan={viewModel.CanResumeScan}"
                        + $"、CanCancelScan={viewModel.CanCancelScan}"
                        + $"、Pause={pause.IsEnabled}"
                        + $"、Resume={resume.IsEnabled}"
                        + $"、Cancel={cancel.IsEnabled}"
                        + $"、ScanStatusText={viewModel.ScanStatusText}"
                        + $"、进度={viewModel.ScannedCountText}",
                    TimeSpan.FromSeconds(30));

                // 确认它真的还在跑 —— 否则下面那两条断言就毫无意义。
                Assert.True(viewModel.IsScanning, "扫描已经跑完了，这条测试失去意义。");

                Assert.True(pause.IsEnabled, "扫描运行中「暂停」按钮却是灰的。");
                Assert.False(resume.IsEnabled, "还没暂停过，「继续」不该是亮的。");
                Assert.True(cancel.IsEnabled, "扫描运行中「取消」按钮却是灰的。");

                // ---------- 3. 取消：三个都回到灰 ----------
                viewModel.CancelScan();

                StaTestHost.WaitUntil(
                    () => !viewModel.IsScanning,
                    "扫描停下来",
                    () => $"IsScanning={viewModel.IsScanning}、ScanStatusText={viewModel.ScanStatusText}",
                    TimeSpan.FromSeconds(60));

                // 同样是等状态，不是推固定时长：等三个按钮都回到灰。
                StaTestHost.WaitUntil(
                    () => !pause.IsEnabled && !resume.IsEnabled && !cancel.IsEnabled,
                    "扫描停下后「暂停 / 继续 / 取消」都回到灰",
                    () => $"IsScanning={viewModel.IsScanning}"
                        + $"、CanPauseScan={viewModel.CanPauseScan}"
                        + $"、CanResumeScan={viewModel.CanResumeScan}"
                        + $"、CanCancelScan={viewModel.CanCancelScan}"
                        + $"、Pause={pause.IsEnabled}"
                        + $"、Resume={resume.IsEnabled}"
                        + $"、Cancel={cancel.IsEnabled}",
                    TimeSpan.FromSeconds(30));

                Assert.False(pause.IsEnabled);
                Assert.False(resume.IsEnabled);
                Assert.False(cancel.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐ 空闲时把后台任务中心打开 —— 里面那三根进度条必须是【空的】，
    /// 既不能是满格，也不能是不确定态。
    ///
    /// ============================================================
    /// 【这条守的是什么】
    /// ============================================================
    /// 三根进度条的「不确定态」标志初值曾经是 <c>true</c>。
    /// 它其实【不动】—— 自定义模板里没有任何动画，像素级对比可以证明画面是静止的。
    /// 但不确定态的样式会把指示条【拉满整根】，于是程序刚打开、一次任务都没跑过，
    /// 用户看到的就是三根满格浅蓝长条，和「空闲」两个字摆在一起 ——
    /// 看起来就像一直在跑。
    ///
    /// 「不动」和「看起来不动」是两件事。
    /// 只断言「没有动画」会漏掉这个 bug，所以这里同时钉住 Value 和 IsIndeterminate。
    ///
    /// 顺带钉住另一半：任务【跑完之后】进度条要被清空，而不是留在 100%。
    /// </summary>
    [Fact]
    public void WhenIdle_TheTaskCenterShowsThreeEmptyProgressBars()
    {
        using var data = new TempDataRoot();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = MainWindowSmokeTests.CreateWindow(data);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                var viewModel = (MainViewModel)window.DataContext;

                // ---------- 第一层：视图模型本身 ----------
                Assert.False(viewModel.ScanProgressIndeterminate);
                Assert.False(viewModel.HashProgressIndeterminate);
                Assert.False(viewModel.BackfillProgressIndeterminate);

                Assert.Equal(0d, viewModel.ScanProgressValue);
                Assert.Equal(0d, viewModel.HashProgressValue);
                Assert.Equal(0d, viewModel.BackfillProgressValue);

                // ---------- 第二层：界面真的画出来 ----------
                viewModel.Shell.Open(ShellPanel.TaskCenter);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                var bars = StaTestHost
                    .FindAll<ProgressBar>(window)
                    .Where(bar => bar.IsVisible)
                    .ToList();

                Assert.True(
                    bars.Count >= 3,
                    $"后台任务中心里应该至少有三根进度条，实际只找到 {bars.Count} 根 —— 测试本身可能失效了。");

                var lit = bars
                    .Where(bar => bar.IsIndeterminate || bar.Value > 0)
                    .ToList();

                Assert.True(
                    lit.Count == 0,
                    $"空闲时有 {lit.Count} 根进度条是满的或者处在不确定态 —— "
                    + "用户会以为任务还在跑。空闲时它们必须是空的（Value = 0 且 IsIndeterminate = false）。");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐⭐ 后台任务【跑完的时候绝不自动打开面板】（需求 §25.14）。
    ///
    /// ============================================================
    /// 【为什么这条必须真的跑一次扫描】
    /// ============================================================
    /// 「任务完成时不弹面板」是一个【不动作】的承诺。
    /// 只测「面板默认是关的」证明不了它 —— 那个承诺失效的时刻
    /// 恰恰是扫描跑完的那一瞬间。
    ///
    /// 所以这里真的建文件、真的扫描、真的等它跑完，然后断言：
    ///   · 面板还是关的；
    ///   · 状态栏显示「扫描完成」；
    ///   · 过一会儿（ClearTaskNotice）它自己回到「空闲」。
    /// </summary>
    [Fact]
    public void WhenAScanFinishes_TheTaskCenterStaysClosed_AndTheStatusBarReturnsToIdle()
    {
        using var fixture = new DuplicateFixture();

        fixture.CreateCopies("statusbar", 2, 512, 11);

        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = new MainViewModel(fixture.Services);

            var window = new MainWindow(viewModel)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Opacity = 0,
                Left = -32000,
                Top = -32000,
            };

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                var shell = viewModel.Shell;

                Assert.Equal("空闲", viewModel.StatusBarText);
                Assert.False(shell.IsTaskCenterOpen);

                // ---------- 真的跑一次扫描 ----------
                Assert.Null(viewModel.StartScanAsync().GetAwaiter().GetResult());

                StaTestHost.WaitUntil(
                    () => viewModel.HasTaskNotice,
                    "扫描完成并给出提示",
                    TimeSpan.FromSeconds(60));

                // ---------- 完成之后：面板还是关的 ----------
                Assert.False(
                    shell.IsTaskCenterOpen,
                    "扫描完成时后台任务面板【自动打开了】—— 用户正在别处工作的时候，"
                    + "一个自己弹出来的面板比什么都不做更烦人。");

                // 状态栏给一句短提示，而不是把「已完成」永久留在屏幕上。
                Assert.Equal("扫描完成", viewModel.StatusBarText);
                Assert.False(viewModel.HasActiveTask);
                Assert.False(viewModel.ShowStatusBarProgress);
                Assert.Equal("●", viewModel.TaskEntryText);

                // ---------- 几秒之后它自己回到空闲 ----------
                // （界面上的定时器到点调用的就是这一个方法。）
                viewModel.ClearTaskNotice();

                Assert.Equal("空闲", viewModel.StatusBarText);
                Assert.False(viewModel.HasTaskNotice);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 任务跑起来的时候，顶栏入口要真的变成「● 1」并且状态栏开始报进度。
    ///
    /// 和上一条配成一对：一条守「该出现的时候要出现」，
    /// 一条守「不该出现的时候不许出现」。只测一头的话，
    /// 把状态栏整个写死成「空闲」也能通过。
    /// </summary>
    [Fact]
    public void WhileATaskRuns_TheStatusBarReportsIt_AndTheEntryShowsACount()
    {
        using var fixture = new DuplicateFixture();

        // 文件多造一点，好让扫描不会在断言之前就跑完。
        for (var index = 0; index < 400; index++)
        {
            fixture.CreateAudioFile($"busy_{index}.wav", 4096, (byte)(index % 251));
        }

        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = new MainViewModel(fixture.Services);

            var window = new MainWindow(viewModel)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Opacity = 0,
                Left = -32000,
                Top = -32000,
            };

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

                Assert.Null(viewModel.StartScanAsync().GetAwaiter().GetResult());

                StaTestHost.WaitUntil(() => viewModel.HasActiveTask, "扫描开始");

                Assert.True(viewModel.RunningTaskCount >= 1);
                Assert.StartsWith("● ", viewModel.TaskEntryText, StringComparison.Ordinal);
                Assert.Contains("正在扫描", viewModel.StatusBarText, StringComparison.Ordinal);
                Assert.True(viewModel.ShowStatusBarProgress);

                // 等它跑完，别把后台任务留在测试进程里。
                StaTestHost.WaitUntil(
                    () => !viewModel.HasActiveTask,
                    "扫描结束",
                    TimeSpan.FromSeconds(60));
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 工具
    // ================================================================

    /// <summary>
    /// 从测试程序集往上找到仓库根，再拼出要读的那个文件的完整路径。
    ///
    /// 判据是 <c>WENSoundCleaner.slnx</c> —— 它是仓库根独有的文件，
    /// 不像 bin / obj 那样到处都有同名目录。
    /// </summary>
    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "WENSoundCleaner.slnx")))
            {
                return Path.Combine(directory.FullName, relativePath);
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"从 {AppContext.BaseDirectory} 往上找不到 WENSoundCleaner.slnx，无法定位源文件。");
    }
}
