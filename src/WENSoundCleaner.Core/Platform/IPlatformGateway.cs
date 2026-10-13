using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// Cleaner 侧对 WEN Audio Platform 的访问入口。
///
/// ============================================================
/// 【这一层存在的意义】
/// ============================================================
/// Cleaner 的其它部分（扫描、移动、清理……）不应该知道：
///   · Platform 用的是 Named Pipe 还是别的传输；
///   · JSON-RPC 的帧格式长什么样；
///   · SDK 的 <c>PlatformClient</c> 有哪些方法。
/// 它们只知道「有这么一件事需要告诉 Platform」，然后调用本接口。
///
/// 于是「Platform 不在」这件事就被隔离在这一层里：调用方拿到的只是
/// 一个 false，而不是一个异常。
///
/// ============================================================
/// ⭐⭐ 【铁律：任何方法都不许抛】
/// ============================================================
/// 施工单第一节：Cleaner 是「被接入方」，接入不成功不能影响它自己的工作。
/// 所以本接口的每一个方法都必须满足：
///   · 连接失败 → 返回 false；
///   · 发布失败 → 返回 false；
///   · 内部异常 → 记日志后吞掉，绝不向上冒泡到调用方（尤其是 UI 线程）。
/// 「Platform 挂了导致 Cleaner 的扫描报错」是绝对不允许发生的。
/// ⚠️ 它同时是「等待用户授权」的入口（<see cref="IPlatformTaskCenter"/>，Stage 6-B）：
///    界面通过它看清单、点批准 / 拒绝。执行本身仍然只有一条路径（任务循环）。
/// </summary>
public interface IPlatformGateway : IPlatformEventSink, IPlatformTaskCenter, IAsyncDisposable
{
    /// <summary>当前连接状态。</summary>
    ConnectionState State { get; }

    /// <summary>是否处于「已连接且已注册」状态。</summary>
    bool IsConnected { get; }

    /// <summary>连接状态变化。UI 用它显示「已接入 / 未接入」。</summary>
    event EventHandler<ConnectionState>? StateChanged;

    /// <summary>
    /// 尝试连接并注册。
    ///
    /// ⚠️ 失败返回 false，**不抛**。这是调用方唯一需要处理的返回值。
    ///
    /// ⚠️ 它是**单次尝试**。生产启动路径【不应该】直接调它 ——
    ///    应该调 <see cref="StartConnectSupervisor"/>，否则「启动那一刻接不上」
    ///    会变成「这个进程再也不接了」（R3）。
    /// </summary>
    Task<bool> TryConnectAsync(CancellationToken ct = default);

    /// <summary>
    /// 启动连接监督循环：接不上就按指数退避重试，掉线了自动接回来（R3）。
    ///
    /// ⚠️ 非阻塞：它只在自己的后台线程上跑，界面线程一微秒都不等。
    ///    未启用接入时返回 false 并且**一个后台任务都不起**。
    /// </summary>
    /// <returns>true = 这一次真的启动了监督循环；false = 未启用 / 已在运行 / 已释放。</returns>
    bool StartConnectSupervisor();

    /// <summary>主动断开（进程退出时调用）。同样不抛。</summary>
    Task DisconnectAsync();

    // ============================================================
    // 事件发布（Cleaner → Platform）
    // ============================================================
    // 见 <see cref="IPlatformEventSink"/> —— 那些方法定义在窄接口里，
    // 网关只是它的一个实现。这样扫描/移动等模块可以只依赖窄接口。

    // ============================================================
    // 事件订阅（Platform → Cleaner）
    // ============================================================

    /// <summary>
    /// 启动事件订阅（独立连接 + 自动补拉）。失败静默降级。
    /// </summary>
    Task StartEventSubscriptionAsync(CancellationToken ct = default);

    // ============================================================
    // 任务（Platform → Cleaner）
    // ============================================================

    /// <summary>
    /// 启动接单循环（轮询 + 事件双通道）。失败静默降级。
    /// </summary>
    Task StartTaskLoopAsync(CancellationToken ct = default);
}
