using System.Windows;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Snapshot;

namespace WENSoundCleaner.App;

/// <summary>
/// 应用入口 / 进程级外壳。
///
/// ============================================================
/// 【为什么这里要写全 System.Windows.Application】
/// ============================================================
/// 本项目开启了 UseWindowsForms（系统托盘需要 NotifyIcon），
/// 于是隐式 using 里同时出现了 System.Windows.Forms 和 System.Windows。
/// 这两个命名空间【都有一个 Application 类】，
/// 不写全就会报 CS0104「不明确的引用」。
///
/// 这不是凑合 —— 显式写全反而把「我要的是 WPF 的 Application」这件事
/// 固定下来了，以后谁再加一个 using 也不会悄悄换掉基类。
///
/// ============================================================
/// 【本类负责什么】
/// ============================================================
/// 它是「进程活着」这件事的唯一负责人。具体说，只有它知道：
///   · 主窗口和系统托盘是两个【各自独立】的存在（关掉一个不代表关掉另一个）；
///   · 哪一条路径才是真正的「退出程序」；
///   · 启动时该按什么顺序把服务 / 窗口 / 托盘接起来。
///
/// 它【不做】任何业务判断：不查数据库、不遍历目录、不算 Hash、
/// 不知道「什么算重复」。这些全在 Core 和视图模型里。
/// 界面行为（托盘事件接到窗口上、退出顺序、窗口什么时候隐藏）
/// 分别交给了 <see cref="TrayWindowCoordinator"/> 和
/// <see cref="ApplicationExitCoordinator"/> —— 那两个类都能被测试直接断言，
/// 而本类因为要碰真实数据目录，是【不能】在测试里实例化的。
///
/// ============================================================
/// 【核心规则：关闭窗口 ≠ 退出程序】
/// ============================================================
///   · 用户点主窗口的 × → 窗口隐藏，托盘图标留着，后台任务继续跑；
///   · 双击托盘图标 / 菜单「显示主界面」 → 窗口回来，进度还在；
///   · 只有托盘菜单的「退出软件」 → 才真的结束进程。
///
/// ⚠️ 有一个必须守住的前提：**托盘真的起来了**才允许「关闭 = 隐藏」。
/// 托盘创建失败（远程会话、通知区域被组策略关掉、explorer 没在跑）时，
/// 隐藏窗口等于把用户关在门外 —— 窗口没了，也没有任何办法把它叫回来。
/// 那种情况下必须退回「关闭 = 退出」的老行为：难用，但不会丢东西。
/// </summary>
public partial class App : System.Windows.Application
{
    private SingleInstanceSession? _singleInstance;
    private AppServices? _services;
    internal AppServices? Services => _services;
    internal MainViewModel? ViewModel => _viewModel;
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private ITrayPresenter? _tray;
    private ApplicationExitCoordinator? _exit;
    private TrayWindowCoordinator? _trayWindow;

    /// <summary>
    /// 收到过唤醒请求，但那时窗口还没接好。
    ///
    /// 第二个实例可能在我们刚开始启动、<c>TrayWindowCoordinator</c> 还没建出来的时候
    /// 就来敲门。那一下不能丢 —— 否则用户会觉得「我点了图标，什么也没发生」。
    /// 所以先记下来，等窗口 Show 出来之后补一次。
    /// </summary>
    private bool _wakePending;

    /// <summary>
    /// 退出流程是否已经开始。
    ///
    /// ⚠️ 一旦为 true，就【再也】不碰窗口 —— 见 <see cref="OnWakeRequested"/>。
    /// 它只在界面线程上读写（<c>OnExit</c> 和唤醒回调都跑在界面线程上），
    /// 所以不需要任何同步原语。
    /// </summary>
    private bool _shuttingDown;

    // ================================================================
    // 启动
    // ================================================================

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        try
        {
            if (!ClaimSingleInstance())
            {
                // ---------- 本进程是第二个实例 ----------
                // 上面已经把唤醒请求发给首实例了。
                //
                // ⚠️ 走到这里时，本进程【没有】建过 AppServices、没有碰过数据库、
                //    也没有开过任何窗口 —— 这是单实例限制最要紧的一条：
                //    抢不到锁却还是把服务建起来，等于让两个进程开同一个数据库。
                Shutdown(0);
                return;
            }
            // 注意：ClaimSingleInstance() 内部已通过 _singleInstance.Start(StartApplication) 启动主窗口，
            // 此处不可再次调用 StartApplication()，否则每次双击都会弹出两个主窗口！
        }
        catch (Exception exception)
        {
            // 启动阶段出问题（数据目录建不出来、数据库打不开……）必须【说清楚】
            // 再退出。直接让异常飞出去的话，用户看到的是一个没有任何提示就消失的程序，
            // 或者一个他根本看不懂的 .NET 崩溃对话框。
            MessageBox.Show(
                $"程序启动失败：\n\n{exception.Message}",
                AppInfo.Name,
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(1);
        }
    }

    /// <summary>
    /// 抢单实例锁；抢不到就唤醒已有实例。
    ///
    /// ============================================================
    /// 【为什么必须是 OnStartup 的【第一件事】】
    /// ============================================================
    /// 只要晚一步，就可能已经建了服务、连了数据库 ——
    /// 而那时再发现「原来已经有实例在跑」已经晚了：
    /// 两个进程都拿到了同一份数据目录，R1 的进程内闸门谁也拦不住谁。
    ///
    /// 所以顺序被固定成：抢锁 → （抢到才）建服务 → 开窗口。
    /// <see cref="SingleInstanceSession.Start"/> 把这条顺序写死在一个方法里，
    /// 测试可以直接断言「第二实例没有执行启动动作」。
    /// </summary>
    /// <returns>true = 本进程是首实例，可以继续启动。</returns>
    private bool ClaimSingleInstance()
    {
        _singleInstance = SingleInstanceSession.CreateDefault();

        // ⚠️ 先订阅、再 Start：唤醒请求可能在任何时刻到达
        //    （首实例的监听循环一开就在等），订阅晚一步就可能丢掉一次敲门。
        _singleInstance.WakeRequested += OnWakeRequested;

        return _singleInstance.Start(StartApplication) == SingleInstanceStartOutcome.Primary;
    }

    /// <summary>
    /// 这个唤醒请求该不该被丢掉（任务 A-R1 · M-D）。
    ///
    /// ============================================================
    /// 【为什么做成 public static 的纯函数】
    /// ============================================================
    /// 本类【不能】被测试实例化 —— 一启动就去碰真实数据目录
    /// （<c>AppServices.CreateDefault()</c>），那是本项目的铁律所禁止的。
    /// 如果这条判据直接内联在 <see cref="OnWakeRequested"/> 里，它就【只能靠肉眼 review】。
    ///
    /// 抽成一个不依赖任何实例状态的纯函数之后，「退出时不再唤醒窗口」这条规则
    /// 就变成了可断言的事实，而不是一句注释里的承诺。
    ///
    /// 两个入参分别对应两种「已经在退出了」：
    ///   · <paramref name="isShuttingDown"/>            —— 我们自己的退出流程开始了；
    ///   · <paramref name="isDispatcherShuttingDown"/> —— 界面消息循环已经停了。
    /// 后者是兜底：真到了那一步再 <c>Show()</c> 会在界面线程上抛异常，
    /// 而那是未处理异常，表现成「关个软件还报错」。
    /// </summary>
    public static bool ShouldIgnoreWakeRequest(bool isShuttingDown, bool isDispatcherShuttingDown) =>
        isShuttingDown || isDispatcherShuttingDown;

    /// <summary>
    /// 首实例收到「第二个实例来敲门」。
    ///
    /// ⚠️ 这个事件在【后台监听线程】上触发 —— 碰窗口必须切回界面线程。
    /// </summary>
    private void OnWakeRequested(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            // ⚠️ 退出流程一开始，就【绝不】再把窗口叫出来。
            //
            //    两个理由，缺一不可：
            //      · 正确性：用户已经点了「退出软件」，把窗口弹回来违背他的意思；
            //      · 安全性：界面消息循环正在停，这时候 Show() 会在界面线程上抛异常，
            //        而界面线程上的未处理异常会把「关软件」变成「关软件时崩一下」。
            //
            //    这个回调与 OnExit 都跑在界面线程上，所以二者不会交错：
            //    要么它在 OnExit 之前跑完（那时窗口还好好活着），
            //    要么它在 OnExit 之后看到标记并直接返回。
            if (ShouldIgnoreWakeRequest(_shuttingDown, Dispatcher.HasShutdownStarted))
            {
                return;
            }

            if (_trayWindow is null)
            {
                // 窗口 / 托盘还没接好（启动极早期就到了唤醒请求）。
                // 先记下来，StartApplication 把窗口 Show 出来之后会补一次。
                _wakePending = true;
                return;
            }

            _trayWindow.ShowMainWindow();
        });
    }

    private void StartApplication()
    {
        // 用局部变量持有组合根：这样下面几处使用都不必再判空，
        // 也避免「字段在两次使用之间可能被改掉」的可空性告警。
        var services = AppServices.CreateDefault();
        _services = services;
        ThemeManager.Initialize(services.UiSettings);
        _viewModel = new MainViewModel(services);

        _window = new MainWindow(_viewModel);

        // 走到 Closed 说明窗口是【真的被关掉】了，不是隐藏。
        // 只有两种情况会到这儿：
        //   · 托盘没起来（HideOnClose = false，退回老行为）；
        //   · 用户点了托盘菜单里的「退出软件」。
        _window.Closed += (_, _) => ExitApplication();

        // 首次点 × 时弹一次「其实只是最小化到托盘」的提示。
        _window.CloseToTrayRequested += (_, _) => ShowCloseToTrayHint();

        _tray = new TrayIconService();
        _tray.Show();

        // ⚠️ 见类注释：托盘起不来就不许隐藏窗口。
        _window.HideOnClose = _tray.IsVisible;

        // 退出流程的编排单独一个类：它有三个依赖、一个有讲究的顺序、而且必须幂等，
        // 这些都能被测试直接断言。放在这里的话，测试就得连真实数据目录一起碰。
        //
        // ⚠️ 第 4 个参数是 Platform 网关（未接入时为 null）：退出时必须把它也收掉，
        //    否则接单循环 / 事件发布循环会在进程消失时被硬切断。
        _exit = new ApplicationExitCoordinator(_tray, _viewModel, Shutdown, services.Platform);

        // 「托盘菜单点了什么」到「窗口该怎么样」的接线也单独一个类，理由同上。
        _trayWindow = new TrayWindowCoordinator(
            _window,
            _tray,
            _viewModel,
            ShowCurrentTaskStatus,
            ExitApplication);

        _window.Show();

        // 启动过程中可能已经有第二个实例来敲过门（那时窗口还没建好）。
        // 补一次，否则用户会觉得「点了图标什么也没发生」。
        if (_wakePending)
        {
            _wakePending = false;
            _trayWindow.ShowMainWindow();
        }

        // 窗口出来之后再问「上次那个任务要不要接着跑」——
        // 先弹对话框再开窗口的话，用户会对着一个空荡荡的桌面看到一个没有归属的问题。
        PromptForUnfinishedTask();

        // 阶段 6：启动时的音效库变动检测。
        // ⚠️ 它只【看】库根的顶层条目名、只【报】变化 ——
        //    绝不自动扫描，绝不碰任何文件。要不要处理由用户决定。
        StartLibraryChangeCheck();

        // Stage 6-A：用户启用接入时才【尝试连接一次】Platform，且绝不阻塞启动。
        // ⚠️ 放在最后：本地启动的所有事情都已经就绪，接入只是锦上添花。
        StartPlatformConnection();

        // 文件身份补齐：把「升级前就存在、还没有身份」的记录补上映射行。
        // ⚠️ 和接入无关，所以放在接入之后、而且不依赖它是否启用。
        StartAssetIdentityEnsure();
    }

    /// <summary>
    /// 启动时补齐文件身份映射（后台、非阻塞、失败不影响启动）。
    ///
    /// ============================================================
    /// 【为什么需要它 —— 它补的是哪一批记录】
    /// ============================================================
    /// 新文件的身份是扫描时当场建立的（见 <c>ScanWorkspace.InsertAssetIdentity</c>）。
    /// 但真实库里有一批「在这套身份机制之前就存在」的记录：本机是 537,953 条。
    /// 它们不会因为「以后再扫描一次」就自动获得身份 —— 扫描遇到已存在的路径会跳过。
    ///
    /// 所以必须有人把这一批补上。两条路都会走：
    ///   · 整库扫描结束时（<c>AudioScanService</c>）—— 用户主动扫的时候顺手补齐；
    ///   · 程序启动时（就是这里）—— 用户不扫描也能补上。
    ///
    /// ============================================================
    /// 【为什么必须守这些规矩】
    /// ============================================================
    ///   · 后台线程：53.7 万行要几秒，放在界面线程上就是「程序启动卡住」；
    ///   · 抢闸门、拿不到就走：它和扫描一样大范围写库，同时跑会互相撞锁。
    ///     拿不到说明正好有扫描 / 哈希在跑 —— 扫描结束时会自己补齐，不必在这里等；
    ///   · 只写 FileAssetMap 一张表：身份补齐【绝不】改动 Files 的任何一行；
    ///   · 全部吞掉异常：这是维护性工作，失败只意味着「这次没补上」，下次启动再来。
    /// </summary>
    private void StartAssetIdentityEnsure()
    {
        if (_services is null)
        {
            return;
        }

        var services = _services;

        _ = Task.Run(() =>
        {
            try
            {
                // ⚠️ 具体的「抢闸门 → 补齐 → 拿不到就放弃」全部在 Core 里
                //    （AssetIdentityMaintenance.TryRun），这样那几条性质能在测试里
                //    用临时库直接断言 —— App 这类是没法在测试里实例化的。
                AssetIdentityMaintenance.TryRun(services.AssetIdentities, services.Operations);
            }
            catch (Exception)
            {
                // 维护性工作，任何失败都不该影响程序运行。
            }
        });
    }

    /// <summary>
    /// 启动 WEN Audio Platform 的接入监督循环（Stage 6-A 接线 / Stage 6-D 补重连）。
    ///
    /// ============================================================
    /// 【它为什么必须是「非阻塞的后台监督」】
    /// ============================================================
    /// 施工单产品硬约束：
    ///   · ③ 用户未明确启用 Platform 时，不得连接真实 Host；
    ///   · ④ Platform 离线 / 连接失败 / 版本不兼容，不得阻塞 Cleaner 本地功能；
    ///   · ⑤ 不得高频无限重试。
    ///
    /// Stage 6-A 在这里只做了「连接一次」。R3 就是那一次之后的后果：
    /// 启动那一刻 Platform 没开（用户还没启动它、Host 正在重启、管道还没建好），
    /// 这个进程就**再也不会尝试**了，掉线之后同样不会自己回来 ——
    /// 用户唯一的办法是重启 Cleaner。
    ///
    /// 现在改成交给 <c>PlatformGateway.StartConnectSupervisor()</c>：
    ///   · 它在**自己的后台线程**上跑，界面线程一微秒都不会等；
    ///   · 接不上就按 2 的幂退避重试（<c>ReconnectBackoffMs</c> 起、封顶
    ///     <c>ReconnectBackoffMaxMs</c>），**不是忙循环**；
    ///   · 已经连着的时候只做低频健康检查，掉线了自动接回来；
    ///   · 任何失败只记日志，Cleaner 本地功能一切照常。
    ///
    /// ⚠️ 未启用时 <c>_services.Platform</c> 就是 null，本方法立刻返回 ——
    ///    一个 SDK 对象都不会建、一条管道都不会碰、一个后台任务都不会起，
    ///    单机行为与 V1.0.0 完全一致。
    /// </summary>
    private void StartPlatformConnection()
    {
        var platform = _services?.Platform;

        if (platform is null)
        {
            // 未启用接入 —— 这是【正常路径】，不是错误。
            return;
        }

        try
        {
            // ⚠️ StartConnectSupervisor 自己只做「起一个后台任务」，不 await 任何网络调用。
            platform.StartConnectSupervisor();
        }
        catch (Exception)
        {
            // 接入失败只影响「能不能收 Platform 派的任务」，不影响本地任何功能。
            // 连「起监督循环」这一步都不该让启动失败。
        }
    }

    /// <summary>
    /// 启动时的音效库变动检测（阶段 6）。
    ///
    /// ============================================================
    /// 【为什么必须放到后台线程，而且整段 try/catch】
    /// ============================================================
    /// 它要枚举每个库根的**一层**条目 —— 真实库有 5 个根目录、58 万+ 条目，
    /// 冷缓存下机械硬盘枚举顶层也可能要几百毫秒。放在界面线程上，
    /// 用户看到的就是「程序启动卡住」。
    ///
    /// 而且它是**辅助信息**：查不出来（快照损坏、库全离线）不该影响启动。
    /// 所以这里 catch 一切 —— 最坏的结果只是「这次没有变动提示」。
    ///
    /// ============================================================
    /// 【它绝对不做的事】
    /// ============================================================
    ///   · 不自动扫描（那要用户点按钮）；
    ///   · 不删除、不移动、不改数据库；
    ///   · 不把「读不到」当成「文件没了」——
    ///     外置硬盘没插只会显示「无法确认」，绝不会报成「整个库被删了」。
    /// </summary>
    private void StartLibraryChangeCheck()
    {
        if (_viewModel is null || _services is null)
        {
            return;
        }

        var viewModel = _viewModel;
        var services = _services;

        _ = Task.Run(() =>
        {
            try
            {
                var libraries = services.Libraries.GetLibraries();

                if (libraries.Count == 0)
                {
                    return;
                }

                var snapshot = services.LibraryState.TryRead();
                var report = services.Changes.Detect(snapshot, libraries);

                if (!report.HasAnythingToReport)
                {
                    return;
                }

                // 回到界面线程再改视图模型：它绑在界面上，必须由界面线程更新。
                Dispatcher.InvokeAsync(() =>
                {
                    if (ShouldIgnoreWakeRequest(_shuttingDown, Dispatcher.HasShutdownStarted))
                    {
                        return;
                    }

                    viewModel.ShowLibraryChangeNotice(report.Summary);
                });
            }
            catch (Exception)
            {
                // 变动检测是辅助信息，任何失败都不该影响程序启动。
            }
        });
    }

    // ================================================================
    // 托盘菜单的动作
    // ================================================================

    private void ShowCurrentTaskStatus()
    {
        // 直接用托盘提示那份文字。
        // 它本来就是「当前任务状态」的唯一真相（就绪 / 正在扫描：N / M / 任务完成），
        // 这里再单独算一份只会让两处慢慢走偏。
        var text = _viewModel?.TrayText ?? TrayTooltip.Build(TrayTooltip.Ready);

        MessageBox.Show(text, "当前任务状态", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 首次点 × 时的提示。用户在对话框上勾了「不再提示」就写进设置文件，以后不再弹。
    /// </summary>
    private void ShowCloseToTrayHint()
    {
        if (_services is null || _window is null)
        {
            return;
        }

        var settings = _services.UiSettings.Load();

        if (settings.SuppressCloseToTrayHint)
        {
            return;
        }

        // 此刻主窗口还是可见的，所以可以把它当作 Owner —— 提示会正正当当地
        // 出现在用户刚才操作的那个窗口上面，而不是屏幕角落里。
        var hint = new CloseToTrayHintWindow { Owner = _window };

        hint.ShowDialog();

        if (!hint.DoNotShowAgain)
        {
            return;
        }

        settings.SuppressCloseToTrayHint = true;
        _services.UiSettings.Save(settings);
    }

    // ================================================================
    // 启动时恢复上次没做完的任务
    // ================================================================

    private void PromptForUnfinishedTask()
    {
        if (_viewModel is null || _window is null)
        {
            return;
        }

        var decision = _viewModel.CheckForUnfinishedTask();

        if (!decision.ShouldPrompt || decision.Checkpoint is null)
        {
            return;
        }

        var dialog = new ResumeTaskWindow(decision) { Owner = _window };

        dialog.ShowDialog();

        switch (dialog.Choice)
        {
            case ResumeTaskChoice.Continue:
                // 「继续任务」——真的把任务重新跑起来，而且【不从头开始】。
                // 之所以能保证不从头开始：扫描本来就有
                // 「路径 + 大小 + 修改时间」的增量判断，已经处理过且没变化的文件
                // 会被自动跳过；进度条也会从上次那个数字往后画。
                _ = ResumeUnfinishedTaskCoreAsync();
                break;

            case ResumeTaskChoice.Restart:
                // 「重新开始」——只丢掉「上次停在哪」这条线索。
                // 数据库里已经扫描出来的记录一条都不会动，
                // 所以重新扫一遍照样是增量的，不会真的重头做一遍无用功。
                _viewModel.DiscardUnfinishedTask();
                break;

            default:
                // 「取消」= 现在不决定。快照留着，下次启动还会问。
                break;
        }
    }

    /// <summary>
    /// 把「继续上次的任务」跑起来。
    ///
    /// 故意做成 <c>async Task</c> + 一层 <c>async void</c> 包装：
    /// 这是从一个同步的对话框回调里发起的，直接写 <c>async void</c> 的话，
    /// 万一有异常飞出来就会以「未处理异常」的形式结束进程。
    /// </summary>
    private async Task ResumeUnfinishedTaskCoreAsync()
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var error = await _viewModel.ResumeUnfinishedTaskAsync();

            if (error is not null && _window is not null)
            {
                MessageBox.Show(
                    _window,
                    error,
                    "继续上次的任务",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception exception)
        {
            if (_window is not null)
            {
                MessageBox.Show(
                    _window,
                    exception.Message,
                    "继续上次的任务",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    // ================================================================
    // 退出
    // ================================================================

    /// <summary>
    /// 真正的退出流程。可以重复调用，只会生效一次。
    ///
    /// 具体的顺序和理由都在 <see cref="ApplicationExitCoordinator"/> 里
    /// （那里能写清楚、也能被测试直接断言）。
    /// 这里只负责在「还没启动完就要求退出」的情况下兜底 ——
    /// 例如数据目录建不出来，OnStartup 里直接 Shutdown(1)。
    /// </summary>
    private void ExitApplication()
    {
        if (_exit is null)
        {
            Shutdown();
            return;
        }

        _exit.Exit();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // ⚠️ 第一件事：把「正在退出」立起来（任务 A-R1 · M-D）。
        //
        //    从这一刻起，任何到达的唤醒请求都不再能碰窗口 ——
        //    这既避免在 shutdown 期间 Show() 抛异常，也避免把用户
        //    刚关掉的窗口又弹回来。
        _shuttingDown = true;

        // 幂等：正常从托盘「退出软件」退的时候，这里什么都不用做。
        // 它兜的是别的退出路径（例如启动失败时的 Shutdown(1)）。
        _trayWindow?.Dispose();

        // 引用也清掉：这样即使有唤醒请求漏过上面那个标记，
        // 它也只会变成一个无害的 _wakePending 标记，碰不到任何窗口对象。
        _trayWindow = null;

        // 阶段 6：正常退出前把「音频库现在长什么样」拍成快照，
        // 这样下次启动才有可比对的基线。
        // ⚠️ 放在 ExitApplication()【之前】：那一步会停后台任务并 Shutdown()。
        //    整段内部 try/catch —— 存不下快照不该让退出流程出问题。
        _viewModel?.TrySaveLibraryStateNow(LibraryStateCapture.ReasonExit);

        ExitApplication();

        // ⚠️ 单实例锁【最后】才放，而且只在这里放。
        //
        //    放在这个位置的理由：走到 OnExit 说明这个进程【真的】要结束了
        //    （托盘「退出软件」、或托盘起不来时的「关闭 = 退出」）。
        //    而窗口点 × 只是隐藏到托盘 —— 那条路径根本不会走到这里，
        //    所以「隐藏时仍然持锁」是自动成立的，不需要额外判断。
        //
        //    放在【最后】的理由：进程还在收摊（摘托盘、停后台任务）的时候，
        //    别的实例不该抢进来 —— 那时数据库和任务都还没停干净。
        _singleInstance?.Dispose();
        ThemeManager.Shutdown();

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        var logger = _services?.Logger ?? new FilePlatformLogger(AppPaths.Default.LogsDirectory);
        logger.Error("界面线程未处理异常", e.Exception);

        try
        {
            MessageBox.Show(
                $"界面出现未预期错误（详情已写入 Logs\\cleaner.log）：\n\n{e.Exception.Message}",
                AppInfo.Name,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // 弹窗自身不可用时仅依赖日志文件
        }

        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var logger = _services?.Logger ?? new FilePlatformLogger(AppPaths.Default.LogsDirectory);
        var ex = e.ExceptionObject as Exception;
        logger.Error($"后台线程未处理异常（IsTerminating={e.IsTerminating}）: {e.ExceptionObject}", ex);
    }
}
