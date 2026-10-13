using System.Windows;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 把「用户点了托盘菜单的哪一项」和「窗口 / 任务该怎么样」接起来。
///
/// ============================================================
/// 【为什么值得单独一个类】
/// ============================================================
/// 这个功能的核心规则全部落在这几根线上：
///   · 双击托盘图标 / 「显示主界面」 → 窗口回来，进度还在；
///   · 「隐藏主界面」               → 窗口藏起来，任务照跑；
///   · 「当前任务状态」             → 告诉用户现在在干什么；
///   · 「退出软件」                 → 【唯一】真正结束程序的路径；
///   · 任务跑完时，窗口看不见才弹气泡。
///
/// 这些规则如果直接写在 App 里，就【只能靠手点】来验证 ——
/// 因为 App 的启动流程会去碰真实的数据目录
/// （E:\WEN Sound Cleaner Data），那是本项目的铁律所禁止的。
///
/// 抽出来之后，托盘和窗口都可以是假的（或挪到屏幕外的真窗口），
/// 于是「点 × 是隐藏还是退出」「双击图标窗口会不会回来」
/// 「任务跑完窗口隐藏时有没有通知」全都变成了可断言的事实。
///
/// 它【不做】业务判断：不知道任务跑到哪儿了、不知道有没有重复文件，
/// 只是把事件接到动作上。
/// </summary>
public sealed class TrayWindowCoordinator : IDisposable
{
    private readonly Window _window;
    private readonly ITrayPresenter _tray;
    private readonly MainViewModel _viewModel;
    private readonly Action _showTaskStatus;
    private readonly Action _exit;

    private bool _disposed;

    /// <param name="window">主窗口。</param>
    /// <param name="tray">系统托盘。</param>
    /// <param name="viewModel">主视图模型（提供托盘文案和「任务完成」通知）。</param>
    /// <param name="showTaskStatus">「当前任务状态」被点击时该做什么（弹一个只读提示）。</param>
    /// <param name="exit">「退出软件」被点击时该做什么。</param>
    public TrayWindowCoordinator(
        Window window,
        ITrayPresenter tray,
        MainViewModel viewModel,
        Action showTaskStatus,
        Action exit)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(tray);
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(showTaskStatus);
        ArgumentNullException.ThrowIfNull(exit);

        _window = window;
        _tray = tray;
        _viewModel = viewModel;
        _showTaskStatus = showTaskStatus;
        _exit = exit;

        _tray.ShowRequested += OnShowRequested;
        _tray.HideRequested += OnHideRequested;
        _tray.StatusRequested += OnStatusRequested;
        _tray.ExitRequested += OnExitRequested;

        _viewModel.TrayTextChanged += OnTrayTextChanged;
        _viewModel.TaskFinished += OnTaskFinished;

        // 构造时先把当前文案推一次。
        //
        // 不推的话，托盘上那行字会由【托盘实现自己的初始值】决定 ——
        // 于是「就绪」这两个字有了两个来源，改了一个忘了另一个就会不一致。
        // 以视图模型为准，任何时刻托盘显示的都是它算出来的那一份。
        _tray.UpdateTooltip(_viewModel.TrayText);
    }

    /// <summary>任务完成通知累计弹了几次。测试用它验证「窗口可见时不打扰用户」。</summary>
    public int NotificationCount { get; private set; }

    /// <summary>
    /// 双击图标 / 菜单「显示主界面」：把窗口叫回来。
    ///
    /// 三步都要做：Show（它可能只是被 Hide 了，窗口对象还在）、
    /// 还原最小化状态、Activate 抢到前台。
    /// 少了最后一步的话，窗口会出现在别的程序【后面】——
    /// 用户点了「显示主界面」却什么也没看见，会以为程序卡死了。
    ///
    /// ⚠️ 它是 public 的，因为「把窗口叫回来」有【两个】触发源：
    ///    · 用户点托盘（<see cref="OnShowRequested"/>）；
    ///    · 第二个实例启动时发来的唤醒请求（由 App 转发到这里）。
    ///    两者必须是同一段代码 —— 否则「最小化时能不能恢复」
    ///    这种细节会出现两份实现，早晚走偏。
    /// </summary>
    public void ShowMainWindow()
    {
        _window.Show();

        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    private void OnShowRequested(object? sender, EventArgs e) => ShowMainWindow();

    private void OnHideRequested(object? sender, EventArgs e) => _window.Hide();

    private void OnStatusRequested(object? sender, EventArgs e) => _showTaskStatus();

    /// <summary>「退出软件」—— 全程序唯一一条真正结束进程的路径。</summary>
    private void OnExitRequested(object? sender, EventArgs e) => _exit();

    /// <summary>进度变了就刷新悬停提示。视图模型只负责算出文字。</summary>
    private void OnTrayTextChanged(object? sender, EventArgs e) => _tray.UpdateTooltip(_viewModel.TrayText);

    /// <summary>
    /// 任务正常跑完时弹一次气泡 —— 但【只在窗口看不见的时候】。
    ///
    /// ============================================================
    /// 【为什么不弹 / 为什么必须弹】
    /// ============================================================
    /// 需求明确要求：窗口如果是隐藏的，【不要】把它自动弹出来打扰用户，
    /// 而是走托盘通知 —— 用户可能正在别的程序里干活，一个突然蹦到前面的
    /// 窗口比一个安静的气泡讨厌得多。
    ///
    /// 反过来也成立，而且同样重要：窗口就在用户眼前时【不】弹气泡 ——
    /// 界面上刚刷出来的「扫描完成，共处理 …」他本来就看得见，
    /// 再弹一个只是噪音。这一条同时就是「通知不要过于频繁」的保证：
    /// 一次任务最多一个气泡，而且只有用户没在看界面时才弹。
    /// </summary>
    private void OnTaskFinished(object? sender, TaskFinishedNotice notice)
    {
        if (_window.IsVisible)
        {
            return;
        }

        _tray.Notify(notice.Title, notice.Message);
        NotificationCount++;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _tray.ShowRequested -= OnShowRequested;
        _tray.HideRequested -= OnHideRequested;
        _tray.StatusRequested -= OnStatusRequested;
        _tray.ExitRequested -= OnExitRequested;

        _viewModel.TrayTextChanged -= OnTrayTextChanged;
        _viewModel.TaskFinished -= OnTaskFinished;
    }
}
