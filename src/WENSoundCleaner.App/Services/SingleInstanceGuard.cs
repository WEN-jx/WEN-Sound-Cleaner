using System.Threading;
using WENSoundCleaner.Core;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 单实例锁：保证【同一 Windows 用户会话】里，同一时间只有一个本程序实例在跑。
///
/// ============================================================
/// 【它解决的是什么问题】
/// ============================================================
/// V1.6 Step 3 的 R1 给所有「会动文件、会大范围读写数据库」的操作
/// 加了一把统一的操作闸门（<c>Core.Jobs.OperationGate</c>）。
/// 但那把闸门是【进程内】的对象 —— 每个进程各造一个，
/// 谁也看不见谁。
///
/// 而本程序的主窗口点 × 只是【隐藏到托盘】（见 <c>MainWindow.OnWindowClosing</c>），
/// 用户很容易以为程序已经关了，于是再双击一次图标 ⇒ 第二个进程起来，
/// 打开【同一个】数据库文件（路径由 <c>AppPaths.DefaultDataRoot</c> 写死），
/// 于是「A 实例在扫描、B 实例在移动」这种交错重新变得可能 ——
/// 那正是 R1 要在单进程内消灭的事故形态。
///
/// 所以这里补上进程这一层：同一会话里只允许一个实例。
///
/// ============================================================
/// 【为什么用命名 Mutex，而不是「查进程名然后杀掉它」】
/// ============================================================
/// 命名内核对象由 Windows 自己维护，不需要我们去枚举进程、
/// 更不需要去结束别人的进程（那既危险又不礼貌）。
/// 进程无论怎么死 —— 正常退出、任务管理器结束、崩溃 ——
/// 内核都会在进程结束时关掉它的所有句柄，锁自然就没了。
/// 这条「崩溃也能自动释放」的性质，是文件锁做不到的。
///
/// ============================================================
/// 【为什么名字带 Local\ 前缀】
/// ============================================================
/// 需求是「同一【用户会话】里只能有一个实例」，不是「整台机器只能有一个」。
/// <c>Local\</c> 恰好就是这个语义：内核对象只在本会话（登录会话）里可见。
/// 于是「同一个用户开了两个远程桌面会话」这种正常用法不会被误挡，
/// 而「同一会话里双击两次」会被挡住。
///
/// ============================================================
/// 【实例标识可注入，是为了测试】
/// ============================================================
/// 生产环境用 <see cref="DefaultInstanceId"/>（产品名）。
/// 测试必须传一个【唯一的】标识，理由有两条：
///   · 不能让测试去抢正式程序正在用的那把锁；
///   · 不能让并行跑的测试之间互相抢锁（那会变成随机的假失败）。
/// 所以构造函数接受 instanceId，而不是把名字写死。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>生产环境用的实例标识（产品名）。</summary>
    public const string DefaultInstanceId = AppInfo.Name;

    private readonly object _sync = new();

    private Mutex? _mutex;

    /// <param name="instanceId">
    /// 实例标识。为 null / 空白时用 <see cref="DefaultInstanceId"/>。
    /// 测试请传一个唯一值（例如带 GUID 的字符串）。
    /// </param>
    public SingleInstanceGuard(string? instanceId = null)
    {
        InstanceId = string.IsNullOrWhiteSpace(instanceId)
            ? DefaultInstanceId
            : instanceId.Trim();

        MutexName = BuildMutexName(InstanceId);
    }

    /// <summary>实例标识。</summary>
    public string InstanceId { get; }

    /// <summary>内核对象的名字（带 <c>Local\</c> 前缀）。测试用它来断言「名字确实是按实例标识分开的」。</summary>
    public string MutexName { get; }

    /// <summary>此刻本对象是否握着锁。</summary>
    public bool IsHeld
    {
        get
        {
            lock (_sync)
            {
                return _mutex is not null;
            }
        }
    }

    /// <summary>按实例标识算出内核对象的名字。</summary>
    public static string BuildMutexName(string instanceId) =>
        $@"Local\{instanceId}.SingleInstance";

    /// <summary>
    /// 试着取得锁。<b>不等待</b>：已经有别的实例握着就立刻返回 false。
    ///
    /// ============================================================
    /// 【为什么是「拿不到就走」】
    /// ============================================================
    /// 和 <c>OperationGate.TryEnter</c> 同一个理由：首实例可能正在跑几分钟的扫描，
    /// 让第二个实例「排队等它跑完」只会让用户对着一个没有任何反应的图标发呆。
    /// 拿不到就如实走「唤醒已有实例」那条路。
    ///
    /// ============================================================
    /// 【三种结果，都在这里落定】
    /// ============================================================
    ///   · 内核里还没有这个名字 ⇒ 我们是第一个，<c>WaitOne(0)</c> 立即成功；
    ///   · 已经有实例握着 ⇒ <c>WaitOne(0)</c> 返回 false ⇒ 本次启动不是首实例；
    ///   · 名字还在、但上一个持有者【异常结束】了 ⇒ 内核抛
    ///     <see cref="AbandonedMutexException"/> 并把所有权【直接交给我们】。
    ///     这一支必须当成「拿到」，否则一次崩溃会让程序永远起不来。
    /// </summary>
    public bool TryAcquire()
    {
        lock (_sync)
        {
            // 同一个对象重复调用：已经是我们的了。
            if (_mutex is not null)
            {
                return true;
            }

            var mutex = new Mutex(initiallyOwned: false, MutexName);

            bool acquired;

            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // 上一个实例被强杀 / 崩溃 ⇒ 内核把所有权交给我们。
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }

            _mutex = mutex;
            return true;
        }
    }

    /// <summary>
    /// 释放锁。可以重复调用（第二次什么都不做）。
    ///
    /// ============================================================
    /// 【为什么不调用 Mutex.ReleaseMutex()】
    /// ============================================================
    /// <see cref="Mutex"/> 的【所有权绑定线程】：取得它的那个线程必须自己释放它，
    /// 换一个线程调 <c>ReleaseMutex</c> 会抛 <see cref="ApplicationException"/>。
    /// 而「真正退出」这条路径上的收摊动作（摘托盘、停任务、结束进程）
    /// 未必保证跑在当初取得锁的那条线程上 —— 把一个和线程绑定的释放动作
    /// 塞进退出流程，等于给自己埋一个「关软件时偶尔报错」的坑。
    ///
    /// 直接关句柄就够了，而且语义正好是我们想要的：
    /// 内核对象在【最后一个句柄被关闭】时销毁。
    /// 本进程是唯一持有者，所以句柄一关，锁就没了 ——
    /// 下一个进程创建同名对象时会拿到一个全新的、没人持有的互斥体。
    ///
    /// 进程崩溃 / 被任务管理器结束时，Windows 会自动关掉它的全部句柄，
    /// 效果完全一样 —— 这正是「异常退出后下次仍能启动」的保证。
    /// </summary>
    public void Dispose()
    {
        Mutex? mutex;

        lock (_sync)
        {
            mutex = _mutex;
            _mutex = null;
        }

        mutex?.Dispose();
    }
}
