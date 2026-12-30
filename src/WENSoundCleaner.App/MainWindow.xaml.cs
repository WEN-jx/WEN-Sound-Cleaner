using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.App;

/// <summary>
/// 主窗口。
///
/// ============================================================
/// 【本文件里没有业务逻辑】
/// ============================================================
/// 这个类只做三件事：
///   1. 建好服务（AppServices）和视图模型（MainViewModel），把界面绑上去；
///   2. 把按钮点击转成对视图模型方法的调用；
///   3. 需要弹窗、调用系统外壳（资源管理器）、读写剪贴板的时候动手 ——
///      这些是「界面行为」，不是业务逻辑。
///
/// 目录怎么遍历、增量怎么判断、Hash 怎么算、重复怎么判定、SQL 怎么写 —— 一件都不在这里。
/// 想验证这一点，只需要看这个文件的 using：没有任何 Database / Scanner / Hashing 命名空间。
///
/// 特别是 Stage 5 的重复检测：本文件【没有】任何一处知道「什么算重复」。
/// 它只知道「用户点了某一组，就让视图模型去查这一组有哪些文件」。
///
/// 想换一套全新的界面？把 MainWindow.xaml / MainWindow.xaml.cs 删掉重写即可，
/// MainViewModel / DuplicateViewModel 和整个 Core 都可以原样复用。
///
/// ============================================================
/// 【Stage 9.6：本文件多了「输入规则」这一件事】
/// ============================================================
/// 辅助面板的【开关状态】不在本文件里 —— 那是 ShellViewModel 的职责
/// （默认关闭、同层互斥、切页全关、不自动打开…… 那些规则必须能被逐条断言）。
///
/// 本文件只负责把「用户做了什么输入」翻译成对那个状态机的一次调用：
///   · 顶栏上的点击；
///   · Esc；
///   · 点菜单外面。
/// 以及一个纯表现的事：完成提示显示几秒。
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    /// <summary>
    /// 「任务完成」那条短提示显示多久。
    ///
    /// ⚠️ 它放在界面层，不放在视图模型里，理由有两个：
    ///   1. 「显示几秒」是纯粹的显示时长，不是业务状态；
    ///   2. 放进视图模型之后，测试就得等真实时间才能验证「它会不会自己消失」，
    ///      那种测试又慢又容易在慢机器上假失败。
    /// 现在视图模型只回答「有没有提示」（<c>HasTaskNotice</c>），
    /// 界面负责到点把它清掉。
    /// </summary>
    private static readonly TimeSpan TaskNoticeDuration = TimeSpan.FromSeconds(3.5);

    private readonly DispatcherTimer _taskNoticeTimer = new()
    {
        Interval = TaskNoticeDuration,
    };

    /// <summary>
    /// 生产环境用的构造函数：自己按默认数据目录（E:\WEN Sound Cleaner Data）建立服务。
    /// </summary>
    public MainWindow()
        : this(new MainViewModel(AppServices.CreateDefault()))
    {
    }

    /// <summary>
    /// 注入视图模型的构造函数。
    ///
    /// ============================================================
    /// 【为什么需要它】
    /// ============================================================
    /// XAML 的绑定错误、事件处理器名字写错、资源找不到 —— 这些
    /// 【编译期一律不报错】，只有窗口真正 Show() 的那一刻才会抛异常。
    /// 没有这个构造函数，测试就没法把窗口「真的开一次」，
    /// 于是这类崩溃可以一路潜伏到用户手里（Stage 5 收尾时抓到的那次就是这样）。
    ///
    /// 有了它，测试可以在临时数据目录上建一套服务，然后把这个窗口真的 Show() 出来。
    /// 顺带也说明「界面外壳是可替换的」：换界面时这个类整个删掉重写，
    /// 传进来的 MainViewModel 一行都不用改。
    /// </summary>
    public MainWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        ThemeManager.ApplyToWindow(this);
        UpdateThemeMenuCheckmarks();
        ThemeManager.ThemeChanged += OnThemeChanged;

        _viewModel = viewModel;
        DataContext = _viewModel;

        Closing += OnWindowClosing;

        // Esc 要在【隧道阶段】就拦下来：一旦焦点在某个 TextBox / ComboBox 里，
        // 冒泡阶段的 KeyDown 有可能被控件自己吃掉（下拉框就会用 Esc 关自己的列表）。
        // 走 PreviewKeyDown 能保证无论焦点在哪，这一下 Esc 都先到我们手上。
        PreviewKeyDown += OnWindowPreviewKeyDown;

        _taskNoticeTimer.Tick += OnTaskNoticeTimerTick;
        _viewModel.TaskNoticeChanged += OnTaskNoticeChanged;
    }

    /// <summary>外壳的状态机（辅助面板 / 一级工作区）。</summary>
    private ShellViewModel Shell => _viewModel.Shell;

    // ================================================================
    // 一级工作区（顶栏左侧那两个分段按钮）
    // ================================================================

    /// <summary>
    /// 切换一级工作区。
    ///
    /// ⚠️ 这里【没有】关面板的代码：关面板发生在
    /// <c>ShellViewModel.ActiveWorkspace</c> 的 setter 里。
    /// 界面只管把「用户点了哪个」交出去，规则只有一处定义。
    /// </summary>
    private void WorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var index))
        {
            return;
        }

        Shell.ActiveWorkspaceIndex = index;
    }

    // ================================================================
    // 辅助面板的开关（顶栏右侧那四个入口 + 面板上的 ×）
    //
    // ⚠️ 所有入口都走 Shell.Toggle / Shell.Close —— 本文件不自己维护
    //    「哪个面板开着」，那样的话同层互斥、切页全关这些规则就会有两份实现。
    // ================================================================

    private void LibraryPanelButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Toggle(ShellPanel.Library);

    private void LibraryPanelCloseButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Close(ShellPanel.Library);

    private void FileListPanelButton_Click(object sender, RoutedEventArgs e)
    {
        // 标题带上下文（需求 §25.5）：是哪个音频库、这一页有多少条。
        // 之所以要在【打开的那一刻】算：面板本身不查数据库，
        // 它只显示 MainViewModel 已经加载好的那一页。
        Shell.Toggle(ShellPanel.FileList, _viewModel.FileListPanelContextTitle);
    }

    private void FileListPanelCloseButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Close(ShellPanel.FileList);

    private void TaskCenterButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Toggle(ShellPanel.TaskCenter);

    private void TaskCenterCloseButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Close(ShellPanel.TaskCenter);

    // ================================================================
    // 等待你授权的任务（Stage 6-C）
    //
    // ⚠️ 本文件在这里【依然只做转发】：
    //    它不知道任务是什么、也不知道批准之后会发生什么 ——
    //    只把「用户点了哪一条的哪个按钮」转给视图模型。
    //    真正动文件的那条路径在 Core 的接单循环里，一行都不在这儿。
    //
    // ⚠️ 行对象从按钮的 DataContext 上取：每一条待授权任务是一个
    //    ItemsControl 项，它的 DataContext 就是那一个 AwaitingTaskRow。
    // ================================================================

    /// <summary>「批准并执行」—— 只是进入二次确认，此时【什么都不执行】。</summary>
    private void ApproveAwaitingTaskButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            _viewModel.PlatformAuthorization.BeginApprove(row);
        }
    }

    /// <summary>二次确认里的「确认执行」—— 这一下才会真的动文件。</summary>
    private async void ConfirmApproveAwaitingTaskButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await _viewModel.PlatformAuthorization.ApproveAsync(row);
        }
    }

    /// <summary>二次确认里的「取消」—— 退出确认，不改变任何状态。</summary>
    private void CancelApproveAwaitingTaskButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            _viewModel.PlatformAuthorization.CancelApprove(row);
        }
    }

    /// <summary>「拒绝」—— 如实回写 Platform 为 Cancelled，绝不碰任何文件。</summary>
    private async void RejectAwaitingTaskButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await _viewModel.PlatformAuthorization.RejectAsync(row);
        }
    }

    /// <summary>取按钮所属的那一条待授权任务。</summary>
    private static AwaitingTaskRow? RowOf(object sender) =>
        (sender as FrameworkElement)?.DataContext as AwaitingTaskRow;

    private void MoreMenuButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Toggle(ShellPanel.MoreMenu);

    private void EmptyFolderToolCloseButton_Click(object sender, RoutedEventArgs e) =>
        Shell.Close(ShellPanel.EmptyFolders);

    // ================================================================
    // ⋯ 更多 菜单
    // ================================================================

    /// <summary>
    /// 菜单项：空文件夹。
    ///
    /// ⚠️ 先关菜单、再开工具，顺序不能反。
    /// 需求 §25.12 要求「点击菜单项 → 菜单立刻关闭」；
    /// 而 Shell 只允许一个面板同时打开，所以「开工具」本身也会把菜单顶掉 ——
    /// 但显式写一次更清楚，也避免以后面板规则变化时这里悄悄错掉。
    /// </summary>
    private void MoreMenuEmptyFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        Shell.Close(ShellPanel.MoreMenu);
        Shell.Open(ShellPanel.EmptyFolders);
    }

    /// <summary>菜单项：扫描状态 —— 就是把后台任务面板打开。</summary>
    private void MoreMenuTaskCenterButton_Click(object sender, RoutedEventArgs e)
    {
        Shell.Close(ShellPanel.MoreMenu);
        Shell.Open(ShellPanel.TaskCenter);
    }

    /// <summary>菜单项：设置与平台状态。</summary>
    private void MoreMenuSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        Shell.Close(ShellPanel.MoreMenu);
        var services = (Application.Current as App)?.Services;
        if (services is null)
        {
            ShowInformation("设置与平台状态", "当前处于独立测试视图模式，无可用的本地服务容器。");
            return;
        }

        new SettingsWindow(services) { Owner = this }.ShowDialog();
    }

    private void MoreMenuThemeOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw })
        {
            return;
        }

        var pref = ThemeManager.ParsePreference(raw);
        var store = (Application.Current as App)?.Services?.UiSettings;
        ThemeManager.Apply(pref, store);
        ThemeManager.ApplyToWindow(this);
        UpdateThemeMenuCheckmarks();
    }

    private void OnThemeChanged(object? sender, ThemePalette palette) =>
        UpdateThemeMenuCheckmarks();

    private void UpdateThemeMenuCheckmarks()
    {
        var current = ThemeManager.CurrentPreference;
        SetThemeItemLabel(ThemeFollowSystemButton, ThemePreference.FollowSystem, "跟随系统", current);
        SetThemeItemLabel(ThemeDarkButton, ThemePreference.Dark, "黑夜工作室", current);
        SetThemeItemLabel(ThemeLightButton, ThemePreference.Light, "明亮白天", current);
        SetThemeItemLabel(ThemeWarmSlateButton, ThemePreference.WarmSlate, "石墨暖灰", current);
        SetThemeItemLabel(ThemeMidnightButton, ThemePreference.Midnight, "午夜深蓝", current);
    }

    private static void SetThemeItemLabel(Button button, ThemePreference option, string label, ThemePreference current) =>
        button.Content = option == current ? $"✓ {label}" : $"   {label}";

    /// <summary>
    /// 点了菜单外面（主工作区里任何地方）→ 关掉菜单。
    ///
    /// ⚠️ 只有【轻量菜单】有这条规则。音效库 / 文件列表这两个大面板
    ///    刻意不因为点外部而关闭（需求 §25.21）：用户点主工作区
    ///    往往是想一边看列表一边操作，而不是想把它关掉。
    /// </summary>
    private void MenuScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Shell.Close(ShellPanel.MoreMenu);
        e.Handled = true;
    }

    // ================================================================
    // Esc：一次只关一层（需求 §25.20）
    // ================================================================

    /// <summary>
    /// Esc 的优先级，从最上面那一层开始：
    ///   1. 轻量弹出菜单（⋯ 更多）
    ///   2. 工具页（空文件夹）
    ///   3. 辅助 / 系统面板（音效库、文件列表、后台任务）
    ///   4. 页面级状态（「音效包重复清理」里展开的对比详情）
    ///
    /// ⚠️ 一次【只关一层】。把所有东西一起关掉看起来更省事，
    ///    但用户按 Esc 的意思是「退一步」，不是「全部推倒重来」。
    ///
    /// ⚠️ 一个面板都没开的时候，Esc 【不】做任何「重动作」
    ///    （绝不退出程序、绝不取消正在跑的任务）。
    /// </summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (Shell.HandleEscape())
        {
            e.Handled = true;
            return;
        }

        // 页面级状态：把展开的「对比详情」收起来。
        // 注意用的是幂等的 CollapseDetails 而不是 ToggleDetails ——
        // 后者在本来收起的情况下按 Esc 反而会把它展开。
        _viewModel.Stage9.Packages.CollapseDetails();
    }

    // ================================================================
    // 完成提示的显示时长
    // ================================================================

    private void OnTaskNoticeChanged(object? sender, EventArgs e)
    {
        // 重新计时：连着完成两个任务时，不应该第一个的计时把第二个的提示吃掉。
        _taskNoticeTimer.Stop();
        _taskNoticeTimer.Start();
    }

    private void OnTaskNoticeTimerTick(object? sender, EventArgs e)
    {
        _taskNoticeTimer.Stop();
        _viewModel.ClearTaskNotice();
    }

    // ================================================================
    // 启动时的「音效库有变化」横幅
    // ================================================================

    /// <summary>
    /// 用户点横幅上的「知道了」。
    ///
    /// ⚠️ 这里【只关横幅，不做任何别的动作】—— 尤其不能顺手触发扫描。
    /// 「要不要清理、要不要重扫」是用户的决定；横幅只负责把
    /// 「上次关闭到现在，哪些库的顶层内容变了」这件事告诉用户。
    /// 与完成提示不同，这条横幅【没有】自动消失的计时器：它是需要
    /// 用户读完的信息，不是「刚做完一件事」的瞬时反馈。
    /// </summary>
    private void DismissLibraryChangeBanner_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DismissLibraryChangeNotice();

    private void ClearNotificationsButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ClearNotifications();

    /// <summary>
    /// 点窗口的 × 时，是【隐藏】还是【退出程序】。
    ///
    /// ============================================================
    /// 【默认 false，而且必须由 App 显式打开】
    /// ============================================================
    /// 因为「隐藏窗口」只有在【托盘图标真的存在】时才是安全的：
    /// 托盘起来了，用户双击图标就能把窗口叫回来；
    /// 托盘没起来（远程会话 / 通知区域被组策略关掉 / explorer 没跑），
    /// 隐藏窗口等于把用户关在门外 —— 窗口没了，也没有任何办法再打开它。
    ///
    /// 所以这个开关由 App 在确认「托盘已创建」之后才置为 true。
    /// 默认的 false 是安全的那一侧：退回「关闭 = 退出」的老行为。
    ///
    /// 本窗口【不】知道托盘是什么，也不去碰它 —— 它只知道自己该隐藏还是该退出。
    /// </summary>
    public bool HideOnClose { get; set; }

    /// <summary>
    /// 用户点了 ×、而且当前是「隐藏到托盘」模式。
    ///
    /// 界面外壳（App）订阅它去弹那次性的提示；本窗口自己不做弹窗，
    /// 因为它不该知道「要不要提示」「提示过了没有」这些事。
    /// 触发时窗口【还是可见的】，方便提示窗口拿它当 Owner。
    /// </summary>
    public event EventHandler? CloseToTrayRequested;

    /// <summary>
    /// 主窗口的关闭。
    ///
    /// ============================================================
    /// 【关闭窗口 ≠ 退出程序】
    /// ============================================================
    /// 这是本次功能最核心的一条规则。用户点 × 的意图通常只是
    /// 「这个窗口先别挡着我」，而不是「把正在跑的扫描扔掉」。
    /// 所以：
    ///   · 托盘可用 → 取消关闭、隐藏窗口。任务照跑、托盘图标留着，
    ///     用户双击托盘就能回来，进度一点都不丢；
    ///   · 托盘不可用 → 保持老行为（真的关掉），因为隐藏了就没法再打开。
    ///
    /// ⚠️ 这里【绝不】调用 Application.Exit() / Process.Kill()，
    /// 也【绝不】去动后台任务 —— 那正是这个功能要防的事情。
    /// 真正结束进程只有一条路：托盘菜单的「退出软件」（由 App 负责）。
    ///
    /// ⚠️ 反过来，托盘不可用时【必须】让关闭真的发生。
    /// 因为 App.xaml 把 ShutdownMode 改成了 OnExplicitShutdown，
    /// 如果这里既隐藏又不退出，进程就会变成一个没有窗口、也没有托盘的幽灵。
    /// </summary>
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        // 完成提示的定时器要先停：窗口藏到托盘之后它还开着的话，
        // 它会继续在界面线程上跑，没有任何意义。
        _taskNoticeTimer.Stop();
        _viewModel.TaskNoticeChanged -= OnTaskNoticeChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;

        if (!HideOnClose)
        {
            // 托盘不可用（或者根本没启用这个功能）：按老规矩来。
            _viewModel.Dispose();
            return;
        }

        e.Cancel = true;

        // 提示放在 Hide() 之前：这时窗口还在，提示可以正当地挂在它上面，
        // 用户看到的顺序是「点 × → 告诉我其实是隐藏了 → 窗口消失」。
        // 反过来先隐藏再弹，用户会觉得从一个看不见的地方冒出来一个对话框。
        CloseToTrayRequested?.Invoke(this, EventArgs.Empty);

        Hide();
    }

    // ================================================================
    // 音频库
    // ================================================================

    private async void AddLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择音频库文件夹",
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var error = await _viewModel.AddLibraryAsync(dialog.FolderName);
        if (error is not null)
        {
            ShowWarning("无法添加音频库", error);
        }
    }

    private async void LibraryListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => await _viewModel.SelectLibraryAsync();

    // ================================================================
    // 扫描
    // ================================================================

    private async void StartScanButton_Click(object sender, RoutedEventArgs e)
    {
        var error = await _viewModel.StartScanAsync();
        if (error is not null)
        {
            ShowWarning("开始扫描", error);
        }
    }

    private void PauseScanButton_Click(object sender, RoutedEventArgs e) => _viewModel.PauseScan();

    private void ResumeScanButton_Click(object sender, RoutedEventArgs e) => _viewModel.ResumeScan();

    private void CancelScanButton_Click(object sender, RoutedEventArgs e) => _viewModel.CancelScan();

    // ================================================================
    // Hash
    // ================================================================

    private async void StartHashButton_Click(object sender, RoutedEventArgs e)
    {
        var error = await _viewModel.StartHashAsync();
        if (error is not null)
        {
            ShowWarning("计算 Hash", error);
        }
    }

    /// <summary>
    /// 取消正在跑的 Hash。纯转发 —— 和「取消扫描」一模一样。
    ///
    /// 没有确认弹窗：取消只是【停下来】，它不改任何数据、不动任何文件。
    /// 已经算完并提交的 Hash 留在库里，下次再跑会从没算过的那些继续。
    /// </summary>
    private void CancelHashButton_Click(object sender, RoutedEventArgs e) => _viewModel.CancelHash();

    // ================================================================
    // 音频信息补读（Stage 9.1）
    //
    // 纯转发：这里不做任何业务判断，也不自己改状态。
    // 「能不能开始」「能不能取消」都由视图模型回答，界面只负责把点击交出去。
    //
    // ⚠️ 补读要跑 1~5 小时，所以【没有任何确认弹窗】是刻意的：
    // 用户是主动点这个按钮的，再弹一次「确定吗」只是多一次点击。
    // 真正需要确认的是【删东西】，补读只读文件头、不动任何文件。
    // ================================================================

    private async void StartBackfillButton_Click(object sender, RoutedEventArgs e)
    {
        var error = await _viewModel.StartMetadataBackfillAsync();
        if (error is not null)
        {
            ShowWarning("补读音频信息", error);
        }
    }

    private void CancelBackfillButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.CancelMetadataBackfill();

    // ================================================================
    // 文件列表分页
    // ================================================================

    private async void ApplyFilterButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.ApplyFilterAsync();

    private async void FirstPageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.GoToFirstPageAsync();

    private async void PreviousPageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.GoToPreviousPageAsync();

    private async void NextPageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.GoToNextPageAsync();

    private async void LastPageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.GoToLastPageAsync();

    // ================================================================
    // 单文件移动（V1.6 Step 3）—— 唯一一个「会真的搬用户文件」的入口
    //
    // 四步，和「执行清理」「恢复文件」完全对称，中间隔着用户亲手按下的那一下：
    //   1. 在文件列表里选中一行
    //   2. 选一个目标文件夹（必须在【同一个】音频库内）
    //   3. 让 Core 只读地算一份计划 —— 能不能搬、不能搬是为什么，全在计划里
    //   4. 用户确认之后才真正搬；搬完由 Core 的工作流对
    //      「源父目录 + 目标父目录」做一次局部扫描来复核
    //
    // ⚠️ 第 3 步算出「不能搬」时【不弹确认窗口】——
    //    一个只能点「取消」的窗口只会让用户以为程序坏了。
    // ================================================================

    /// <summary>
    /// 文件列表里换了一行 ⇒ 记下来。
    ///
    /// 视图模型只回答「选中的是哪一行」，它不知道 DataGrid 是什么。
    /// </summary>
    private void FileDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _viewModel.SelectedFileRow = FileDataGrid.SelectedItem as FileRow;

    private async void MoveFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedFileRow is null)
        {
            ShowWarning("移动文件", "请先在下面的列表里选中一个文件。");
            return;
        }

        // ---------- 1. 选目标文件夹 ----------
        var dialog = new OpenFolderDialog
        {
            Title = "选择要移动到的文件夹（必须在当前音频库内）",
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // ---------- 2. 只读地算一份移动计划 ----------
        var plan = _viewModel.BuildMovePlanForSelectedFile(dialog.FolderName);

        if (plan is null)
        {
            ShowWarning("移动文件", "请先选择一个音频库，并在列表里选中一个文件。");
            return;
        }

        if (!plan.CanExecute)
        {
            // 不能搬就把理由原样说出来。绝不「自动修正目标再搬」——
            // 那等于替用户改了他要搬到哪。
            ShowWarning("不能移动这个文件", plan.BlockMessage ?? "这次移动没有通过前置校验。");
            return;
        }

        // ---------- 3. 最后一道闸门 ----------
        if (!ConfirmMove(plan))
        {
            return;
        }

        // ---------- 4. 真正执行 ----------
        // Core 会在动手之前把 12 条校验【全部重跑一遍】—— 从上面那次只读检查
        // 到现在，磁盘和数据库都可能已经变了。
        var result = await _viewModel.RunMoveAsync(plan);

        if (result is null)
        {
            ShowWarning("移动文件", _viewModel.MoveStatusText);
            return;
        }

        ReportMoveResult(result);
    }

    /// <summary>
    /// 移动之前的确认。
    ///
    /// 两个【完整路径】都要写出来 —— 只写文件名是不够的：
    /// 用户要能一眼看出这次搬动会不会把文件放进一个他不想放的地方。
    /// </summary>
    private bool ConfirmMove(FileMovePlan plan)
    {
        var message =
            "即将移动这个文件：" + Environment.NewLine + Environment.NewLine
            + "源：" + plan.SourcePath + Environment.NewLine
            + "目标：" + plan.TargetPath + Environment.NewLine + Environment.NewLine
            + "移动不会改变文件内容，也不会进回收站；"
            + "旧路径的那条记录会被标记为「丢失」，但不会被删除。"
            + Environment.NewLine + Environment.NewLine
            + "确定要移动吗？";

        return MessageBox.Show(
            this,
            message,
            "确认移动文件",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>
    /// 把移动的结果如实报出来。
    ///
    /// ⚠️ 四种结局【分开说】，绝不合并成一句「操作完成」：
    ///   · 完整成功；
    ///   · 搬好了、数据库也同步了，但移动后的复核扫描没能完整确认；
    ///   · 搬好了但数据库没同步上 —— 这是明确的不一致，必须让用户看见；
    ///   · 被拒 / 失败（磁盘和数据库都没动）。
    ///
    /// 把第 2、3 种说成「完成」，就是在替用户下一个我们并不掌握的结论。
    /// </summary>
    private void ReportMoveResult(FileMoveWorkflowResult result)
    {
        switch (result.Outcome)
        {
            case FileMoveWorkflowOutcome.Moved:
                ShowInformation("移动完成", result.Message);
                break;

            case FileMoveWorkflowOutcome.MovedNotConfirmed:
                ShowWarning("移动完成，但未能完整确认", result.Message);
                break;

            case FileMoveWorkflowOutcome.MovedNotSynced:
                // 最需要用户看见的一种：文件已经在磁盘上搬过去了，数据库还停在旧状态。
                // 必须说清楚「文件本身是安全的」，否则用户会以为文件出事了。
                ShowWarning("文件已移动，但数据库未同步", result.Message);
                break;

            default:
                ShowWarning("移动未执行", result.Message);
                break;
        }
    }

    // ================================================================
    // 精确重复（Stage 5）—— 只查看，不删除
    // ================================================================

    private async void RefreshDuplicatesButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Duplicates.RefreshAsync();

    /// <summary>
    /// 改变「每页组数」之后回到第一页重新查。
    ///
    /// 这里必须判断 IsLoaded：WPF 在初始化绑定的时候也会触发一次 SelectionChanged，
    /// 不拦掉的话启动时会多跑一次完全没有必要的查询。
    /// </summary>
    private async void DuplicatePageSizeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { IsLoaded: true })
        {
            return;
        }

        await _viewModel.Duplicates.ApplyPageSizeAsync();
    }

    private async void FirstDuplicatePageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Duplicates.GoToFirstPageAsync();

    private async void PreviousDuplicatePageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Duplicates.GoToPreviousPageAsync();

    private async void NextDuplicatePageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Duplicates.GoToNextPageAsync();

    private async void LastDuplicatePageButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Duplicates.GoToLastPageAsync();

    private async void DuplicateGroupDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => await _viewModel.Duplicates.SelectGroupAsync();

    /// <summary>
    /// 取消当前这一组的「保留」选择。
    ///
    /// 只是把一个内存标记去掉，不碰磁盘上的文件，也不碰数据库。
    /// </summary>
    private void ClearGroupKeepButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.Duplicates.ClearCurrentGroupKeep();

    /// <summary>清除全部「保留」选择。同样只是内存状态。</summary>
    private void ClearAllKeepsButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.Duplicates.ClearAllKeeps();

    /// <summary>
    /// 在资源管理器里定位选中的文件。
    ///
    /// 这只是「界面去调用系统外壳」，不含任何业务判断：
    /// 该不该保留这个文件、能不能删 —— 本方法一概不关心。
    /// </summary>
    private void OpenGroupFileFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var path = _viewModel.Duplicates.SelectedGroupFile?.FullPath;

        if (string.IsNullOrWhiteSpace(path))
        {
            ShowWarning("打开所在文件夹", "请先在下面的列表里选中一个文件。");
            return;
        }

        if (!File.Exists(path))
        {
            ShowWarning(
                "打开所在文件夹",
                $"磁盘上找不到这个文件：\n{path}\n\n它可能已经被移动或删除了。");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            ShowWarning("打开所在文件夹", exception.Message);
        }
    }

    /// <summary>
    /// 把选中文件的完整路径复制到剪贴板。
    ///
    /// 这是 Stage 6 的硬性功能：界面上的路径常常需要截断显示，
    /// 但用户总得有办法拿到不截断的那一份。
    /// 本方法只读不写 —— 不碰文件，也不碰数据库。
    /// </summary>
    private void CopyGroupFilePathButton_Click(object sender, RoutedEventArgs e)
    {
        var path = _viewModel.Duplicates.SelectedGroupFile?.FullPath;

        if (string.IsNullOrWhiteSpace(path))
        {
            ShowWarning("复制完整路径", "请先在列表里选中一个文件。");
            return;
        }

        try
        {
            Clipboard.SetText(path);
        }
        catch (Exception exception)
        {
            // 剪贴板被别的程序占用时会抛异常，这里不应该让程序崩掉
            ShowWarning("复制完整路径", exception.Message);
        }
    }

    // ================================================================
    // 清理（Stage 7）—— 整个程序里唯一通向「动文件」的入口
    //
    // 四步，中间隔着用户亲手按下的那一下：
    //   1. BeginCleanupAsync  算一份【只读】的清理计划（重新查数据库）
    //   2. 弹确认窗口         用户看得到「几组 / 几个 / 多少空间」
    //   3. RunCleanupAsync    只有确认之后才真正执行
    //   4. 刷新 + 报结果
    //
    // 第 1 步之前按钮是灰的（没有保留选择时根本点不动），
    // 第 2 步取消的话，第 3 步根本不会被调用 —— 磁盘上一切照旧。
    // ================================================================

    private async void ExecuteCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        var duplicates = _viewModel.Duplicates;

        // R2：按钮已经因为「移动中」而变灰，但这里【再挡一次】——
        // 「按钮变灰」本身不是保护：任何调用路径都必须自己拒绝。
        // Core 的操作闸门是第三层（也是唯一真正说了算的那一层）。
        if (_viewModel.IsMovingFile)
        {
            ShowInformation("执行清理", "正在移动文件，请等这次移动结束后再执行清理。");
            return;
        }

        // ---------- 1. 只读地算一份清理计划 ----------
        var plan = await duplicates.BeginCleanupAsync();

        if (plan.IsEmpty)
        {
            // 没有可清理的东西就【不要】弹确认窗口 ——
            // 一个空窗口只会让用户以为程序坏了。
            ShowInformation("执行清理", duplicates.CleanupStatusText);
            duplicates.AbandonCleanup();
            return;
        }

        // ---------- 2. 最后一道闸门 ----------
        var confirm = new CleanupConfirmWindow(plan) { Owner = this };

        if (confirm.ShowDialog() != true)
        {
            duplicates.AbandonCleanup();
            return;
        }

        // ---------- 3. 真正执行 ----------
        var result = await duplicates.RunCleanupAsync(plan);

        // ---------- 4. 把界面上所有依赖数据库的东西重新查一遍 ----------
        await _viewModel.RefreshAfterCleanupAsync();

        new CleanupResultWindow(result) { Owner = this }.ShowDialog();
    }

    /// <summary>
    /// 取消正在进行的清理。
    ///
    /// 只会让「还没轮到」的文件不被处理，它们保持原状；
    /// 已经进了回收站的文件【不会】被自动还原 —— 那属于后续阶段。
    /// </summary>
    private void CancelCleanupButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.Duplicates.CancelCleanup();

    // ================================================================
    // 撤销 / 恢复（Stage 8）—— 把 Stage 7 送进回收站的文件捞回来
    //
    // 四步，和清理完全对称，中间同样隔着用户亲手按下的那一下：
    //   1. RefreshRestoreBatches —— 只读地列出「哪些清理还能撤销」
    //   2. BeginRestoreAsync     —— 只读地算一份恢复计划（重新查库 + 读回收站）
    //   3. 弹确认窗口            用户看得到「能恢复几个、哪些恢复不了、为什么」
    //   4. RunRestoreAsync       —— 只有确认之后才真正搬文件
    //
    // 第 2 步之后如果发现一个都恢复不了，就【不要】弹确认窗口 ——
    // 一个只能点「取消」的窗口只会让用户以为程序坏了。
    // ================================================================

    private async void RefreshRestoreBatchesButton_Click(object sender, RoutedEventArgs e)
        => await _viewModel.Restore.RefreshAsync();

    private async void RestoreFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var restore = _viewModel.Restore;

        // ---------- 1. 只读地算一份恢复计划 ----------
        var plan = await restore.BeginRestoreAsync();

        if (!plan.HasReady)
        {
            // 没有可恢复的东西就不要弹确认窗口。
            ShowInformation("恢复文件", restore.StatusText);
            restore.AbandonRestore();
            return;
        }

        // ---------- 2. 最后一道闸门 ----------
        var confirm = new RestoreConfirmWindow(plan) { Owner = this };

        if (confirm.ShowDialog() != true)
        {
            restore.AbandonRestore();
            return;
        }

        // ---------- 3. 真正执行 ----------
        var result = await restore.RunRestoreAsync(plan);

        // ---------- 4. 把界面上所有依赖数据库的东西重新查一遍 ----------
        await _viewModel.RefreshAfterRestoreAsync();

        new RestoreResultWindow(result) { Owner = this }.ShowDialog();
    }

    /// <summary>
    /// 取消正在进行的恢复。
    ///
    /// 只会让「还没轮到」的文件不被处理，它们保持原状；
    /// 已经搬回原处的文件【不会】被自动送回回收站 ——
    /// 那等于用一个不可逆的操作去撤销另一个操作。
    /// </summary>
    private void CancelRestoreButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.Restore.CancelRestore();

    // ================================================================
    // 界面辅助
    // ================================================================

    private void ShowWarning(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private void ShowInformation(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
}
