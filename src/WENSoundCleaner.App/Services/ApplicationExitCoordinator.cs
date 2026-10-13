namespace WENSoundCleaner.App.Services;

/// <summary>
/// 「真正退出程序」这件事的编排。
///
/// ============================================================
/// 【为什么值得单独一个类】
/// ============================================================
/// 退出看起来只是三行代码，但它有一个【顺序】要求，而且顺序错了
/// 症状很难看又很难复现：
///
///   1. 先摘托盘图标 —— 放到后面的话，进程都结束了图标还挂在通知区域上，
///      要等用户把鼠标划过去才消失（「幽灵图标」）。
///   2. 再停后台任务 —— 停止的同时让现场留在磁盘上，下次启动才能接着跑。
///   3. 最后才结束进程。
///
/// 如果这段逻辑直接写在 App 里，它就【只能靠肉眼 review】——
/// 因为 App 的启动流程会去碰真实的数据目录（E:\WEN Sound Cleaner Data），
/// 那是本项目的铁律所禁止的：测试绝不能碰真实库。
///
/// 把它抽出来之后，三个依赖（托盘 / 视图模型 / 结束进程）都可以注入假的，
/// 于是「顺序对不对」「重复调用会不会做两次」都变成了可断言的事实。
///
/// 它【不做】任何业务判断：不知道该不该退出、不知道任务跑到哪儿了，
/// 只负责「一旦决定要退，按什么顺序收摊」。
/// </summary>
public sealed class ApplicationExitCoordinator
{
    /// <summary>
    /// 等 Platform 网关收摊的上限。
    ///
    /// ⚠️ 有界是刻意的：正常情况它几十毫秒就结束了（取消 → 关连接 → 等两个循环退出）；
    ///    万一它卡住，用户点「退出软件」也不该被无限期挂住。
    ///    超时后照常结束进程 —— 最坏结果只是「这次关闭不够干净」，而不是「退不出去」。
    /// </summary>
    private static readonly TimeSpan PlatformShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly ITrayPresenter? _tray;
    private readonly IDisposable? _viewModel;
    private readonly Action _shutdown;
    private readonly IAsyncDisposable? _platform;

    private bool _exited;

    /// <param name="tray">系统托盘。可以为 null（托盘没起来的情况）。</param>
    /// <param name="viewModel">
    /// 主视图模型。它的 <c>Dispose()</c> 会取消后台任务 ——
    /// 取消之后进度快照会保持在「running + 已经处理到多少」，那正是下次启动要用的现场。
    /// </param>
    /// <param name="shutdown">真正结束进程的动作（生产环境是 <c>Application.Shutdown</c>）。</param>
    /// <param name="platform">
    /// Platform 接入网关（可选）。未接入时传 null。
    ///
    /// ⚠️ 它必须是 <see cref="IAsyncDisposable"/> 而**不是** <see cref="IDisposable"/>：
    ///    网关关闭时要「先停接单循环、再等事件发布循环退出、最后关连接」，
    ///    这几步都要等待（异步）。用同步 Dispose 会把「等」变成「不等」，留下半截状态。
    /// </param>
    public ApplicationExitCoordinator(
        ITrayPresenter? tray,
        IDisposable? viewModel,
        Action shutdown,
        IAsyncDisposable? platform = null)
    {
        ArgumentNullException.ThrowIfNull(shutdown);

        _tray = tray;
        _viewModel = viewModel;
        _shutdown = shutdown;
        _platform = platform;
    }

    /// <summary>退出流程已经跑过了。</summary>
    public bool HasExited => _exited;

    /// <summary>
    /// 执行退出。可以重复调用，只有第一次会生效。
    ///
    /// ============================================================
    /// 【为什么必须幂等】
    /// ============================================================
    /// 「退出」有不止一个入口：托盘菜单、主窗口真的被关掉、
    /// 启动失败时的 Shutdown()。它们可能在同一瞬间都触发一次
    /// （例如用户点了托盘「退出软件」，我们结束进程，主窗口随之关闭，
    /// 又走一遍关闭流程）。
    /// 不做幂等的话，托盘会被 Dispose 两次、视图模型会被取消两次，
    /// 而第二次取消时对象可能已经释放 —— 那会在退出的一瞬间抛异常，
    /// 用户看到的是「关个软件还报错」。
    /// </summary>
    public void Exit()
    {
        if (_exited)
        {
            return;
        }

        _exited = true;

        // ---------- 1. 先摘托盘图标 ----------
        _tray?.Dispose();

        // ---------- 2. 再停后台任务 ----------
        // 这一步【不】需要先把进度存一次：快照在任务运行期间本来就是不断落盘的
        // （每 100 个文件 或 每 3 秒），而且落盘用的是「先写临时文件再原子替换」，
        // 进程随时被杀，磁盘上留下的也一定是一份完整的快照。
        _viewModel?.Dispose();

        // ---------- 2.5 断开 Platform 接入 ----------
        // ⚠️ 必须在【结束进程之前】做，而且要【有界等待】。
        //    网关关闭时会：停接单循环 → 等事件发布循环退出 → 关掉连接。
        //    不等它的话，进程可能在「正在写管道 / 正在执行一个 Platform 任务」的
        //    半截状态里消失。
        //    但也【绝不能】无限等 —— 见 PlatformShutdownTimeout 的说明。
        //    超时 / 异常一律忽略：退出这件事不能被「关不干净」拦住。
        if (_platform is not null)
        {
            try
            {
                _platform.DisposeAsync().AsTask().Wait(PlatformShutdownTimeout);
            }
            catch (Exception)
            {
                // 忽略：见上。
            }
        }

        // ---------- 3. 最后结束进程 ----------
        _shutdown();
    }
}
