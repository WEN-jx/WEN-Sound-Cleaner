namespace WENSoundCleaner.App.Services;

/// <summary>一次启动在「单实例」这件事上的结局。</summary>
public enum SingleInstanceStartOutcome
{
    /// <summary>本进程拿到了锁，是首实例 —— <c>startPrimary</c> 已经执行过了。</summary>
    Primary = 0,

    /// <summary>
    /// 已经有实例在跑，本进程是第二个 —— 唤醒请求已经尽力发出去了，
    /// 而且<b>没有</b>执行 <c>startPrimary</c>。
    /// </summary>
    Secondary,
}

/// <summary>
/// 「单实例」这件事的完整装配：一把锁 + 一条唤醒通道。
///
/// ============================================================
/// 【它负责的三件事】
/// ============================================================
///   1. 抢锁 —— 抢到就是首实例；
///   2. 首实例：开始监听唤醒请求，并把「有人来敲门」转成一个事件；
///   3. 第二实例：向首实例发一次唤醒请求，然后<b>什么都不做</b>。
///
/// ============================================================
/// 【为什么把「启动决策」也放在这里，而不是写在 App 里】
/// ============================================================
/// 需求里有两条必须被测试守住的规则：
///   · 「第二个实例不会初始化第二套 AppServices」；
///   · 「唤醒请求失败时不会错误创建第二个主窗口」。
///
/// 这两条都发生在 <c>App.OnStartup</c> 里，而 App 是【不能】被测试实例化的 ——
/// 它一启动就会去碰真实数据目录（<c>AppServices.CreateDefault()</c>），
/// 那是本项目的铁律禁止的。
///
/// 所以把决策本身抽成 <see cref="Start"/>：它只做「抢锁 → 要么执行启动动作、
/// 要么发唤醒请求」这一件事，两个动作都由调用方注入。
/// 于是「第二实例到底有没有去建服务 / 建窗口」变成了一个可以精确计数的断言，
/// 而不是靠肉眼 review 一行 if。
/// </summary>
public sealed class SingleInstanceSession : IDisposable
{
    private readonly SingleInstanceGuard _guard;
    private readonly ISingleInstanceWakeChannel _channel;

    private bool _disposed;
    private bool _attempted;

    public SingleInstanceSession(SingleInstanceGuard guard, ISingleInstanceWakeChannel channel)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(channel);

        _guard = guard;
        _channel = channel;
    }

    /// <summary>本进程是否已经成了首实例。</summary>
    public bool IsPrimary { get; private set; }

    /// <summary>本进程是否已经是第二个实例（抢锁失败过）。</summary>
    public bool IsSecondary => !IsPrimary && _attempted;

    /// <summary>上一次 <see cref="RequestWake"/> 有没有把消息送到。</summary>
    public bool? LastWakeDelivered { get; private set; }

    /// <summary>
    /// 首实例收到唤醒请求。
    ///
    /// ⚠️ 在【后台线程】上触发（监听是异步的）。订阅方负责切回界面线程。
    /// </summary>
    public event EventHandler? WakeRequested;

    /// <summary>
    /// 用生产环境的实例标识（产品名）装配一把锁 + 一条命名管道。
    /// </summary>
    public static SingleInstanceSession CreateDefault()
    {
        var guard = new SingleInstanceGuard();

        return new SingleInstanceSession(
            guard,
            new NamedPipeSingleInstanceWakeChannel(guard.InstanceId));
    }

    /// <summary>
    /// 启动决策。
    ///
    /// 抢到锁 ⇒ 开始监听唤醒请求、执行 <paramref name="startPrimary"/>，返回 <see cref="SingleInstanceStartOutcome.Primary"/>。
    /// 抢不到 ⇒ 发一次唤醒请求，<b>绝不执行</b> <paramref name="startPrimary"/>，返回 <see cref="SingleInstanceStartOutcome.Secondary"/>。
    ///
    /// ⚠️ 「绝不执行 startPrimary」这一条是硬约束，不是优化：
    ///    抢不到锁却还是把服务建起来，就等于让两个进程去开同一个数据库 ——
    ///    那正是本类存在的理由。
    ///    唤醒失败（<see cref="ISingleInstanceWakeChannel.TrySendWake"/> 返回 false）
    ///    也<b>不</b>改变这个结论：宁可什么都不发生，也不能开第二套。
    /// </summary>
    /// <param name="startPrimary">首实例该做的事（生产环境：建服务、开窗口）。</param>
    public SingleInstanceStartOutcome Start(Action startPrimary)
    {
        ArgumentNullException.ThrowIfNull(startPrimary);

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_attempted)
        {
            throw new InvalidOperationException("启动决策只能做一次。");
        }

        _attempted = true;

        if (!_guard.TryAcquire())
        {
            // ---------- 第二个实例 ----------
            // 尽力把首实例的窗口叫出来。送不到也【不】退回去开自己的窗口。
            LastWakeDelivered = RequestWake();

            return SingleInstanceStartOutcome.Secondary;
        }

        // ---------- 首实例 ----------
        IsPrimary = true;

        // ⚠️ 顺序：先订阅、再开始听。
        //    反过来的话，从「开始听」到「订阅上」之间到达的请求会丢掉 ——
        //    那正是需求里说的「通信服务尚未就绪」那类窗口期。
        _channel.WakeRequested += OnChannelWakeRequested;
        _channel.StartListening();

        startPrimary();

        return SingleInstanceStartOutcome.Primary;
    }

    /// <summary>
    /// 作为第二个实例，向首实例发一次唤醒请求。返回是否送达。
    /// </summary>
    public bool RequestWake()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var delivered = _channel.TrySendWake();

        LastWakeDelivered = delivered;

        return delivered;
    }

    private void OnChannelWakeRequested(object? sender, EventArgs e) =>
        WakeRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 释放锁和通道。<b>只有真正退出程序时才调用</b> ——
    /// 窗口隐藏到托盘、任务在后台跑，都必须继续持有它。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _channel.WakeRequested -= OnChannelWakeRequested;
        _channel.Dispose();
        _guard.Dispose();
    }
}
