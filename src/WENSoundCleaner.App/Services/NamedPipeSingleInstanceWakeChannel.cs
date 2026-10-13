using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 用【本机命名管道】实现的唤醒通道。
///
/// ============================================================
/// 【为什么选命名管道，而不是别的本机 IPC】
/// ============================================================
/// 需求要的只是「第二个实例戳一下第一个实例，让它把窗口亮出来」——
/// 一次、单向、一个字节的信息量。备选方案：
///
///   · 注册一个自定义窗口消息 + 找窗口句柄 + PostMessage ——
///     要先想办法拿到首实例的 HWND（进程内没有共享的地方存它），
///     找不到句柄时还得退化成枚举顶层窗口，比管道脆得多；
///   · 内存映射文件 + 轮询 —— 要自己定协议、自己做超时；
///   · WCF / 套接字 —— 为一个字节引入一整套监听端口和防火墙语义，太重。
///
/// 命名管道是 .NET 自带、不需要额外依赖、天然本机（不经过网络栈）、
/// 而且「客户端连上服务端」这件事本身就带有【就绪等待】语义 ——
/// 正好对应需求里那句「必须处理启动时通信服务尚未就绪的情况」。
///
/// ============================================================
/// 【协议：连上就是请求，内容不重要】
/// ============================================================
/// 客户端连上之后写一个字节就断开。服务端读到【至少一个字节】就算一次唤醒请求。
/// 之所以不做更复杂的协议：这条通道只承载「有人又点了一次图标」这一个事实，
/// 多传一个字段就多一份两边可能不一致的地方。
///
/// ⚠️ 消息【没有】送达时绝不重试到天荒地老，也绝不因此去开第二个窗口 ——
/// 见 <see cref="ISingleInstanceWakeChannel.TrySendWake"/> 的说明。
///
/// ============================================================
/// 【管道名里为什么带 Windows 会话号（任务 A-R1 · M-B）】
/// ============================================================
/// ⚠️ 命名管道是【机器级】对象：名字空间是 <c>\\.\pipe\</c>，
/// 而 <c>Local\</c> 这个前缀只对 Mutex / Event / Semaphore 之类的内核对象生效，
/// **对命名管道无效**。于是出现了一个危险的不一致：
///   · 锁（Mutex）带 <c>Local\</c> ⇒ 只在【本会话】可见；
///   · 管道不带任何会话标识 ⇒ 【整台机器】共用一个名字。
///
/// 两个登录会话（例如远程桌面 + 控制台）同时运行本程序时会出两种问题：
///   1. 第二条管道建不出来 —— 服务端实例数上限是 1，第二个会话的
///      <c>new NamedPipeServerStream</c> 会抛 <c>IOException</c>（实例已满）；
///   2. 唤醒打错人 —— 第二个会话的次级实例连上的是【第一个会话】的管道，
///      于是被弹出来的是别人那个会话的窗口。
///
/// 所以管道名里必须带会话号：同一会话的多个实例用同一条管道，
/// 不同会话各用各的。⚠️ Mutex 那一侧【保持 <c>Local\</c> 不变】——
/// 需求要的就是「同一会话内单实例」，换成 <c>Global\</c> 会把
/// 「同一个用户开两个远程桌面会话」这种正常用法一起挡掉。
///
/// ============================================================
/// 【管道为什么必须显式带 DACL（任务 A-R2 · M-A）】
/// ============================================================
/// ⚠️ 上面刚说过「管道是机器级对象」—— 它同时意味着
/// <c>new NamedPipeServerStream(...)</c> 用的是【系统默认 DACL】，
/// 而默认 DACL 里含 <c>Everyone</c> 与 <c>ANONYMOUS LOGON</c>。
///
/// 于是本机**任何**用户、**任何**进程都能连上这条管道并触发唤醒 ——
/// 也就是能把首实例的窗口弹到前台。会话号只隔离了「不同会话之间」，
/// 隔离不了「同一台机器上的其他用户」。
///
/// 所以创建管道时**必须**显式传一个只授权当前用户 SID 的
/// <see cref="PipeSecurity"/>，见 <see cref="CreateCurrentUserPipeSecurity"/>。
/// ⚠️ 注意：<c>NamedPipeServerStream</c> 的构造函数【没有任何一个】接受
/// <see cref="PipeSecurity"/> —— 唯一入口是 <c>NamedPipeServerStreamAcl.Create</c>。
/// </summary>
public sealed class NamedPipeSingleInstanceWakeChannel : ISingleInstanceWakeChannel
{
    /// <summary>
    /// 客户端等待服务端出现的时间上限。
    ///
    /// 它同时承担两件事：
    ///   1. 首实例刚起来、管道还没创建好 —— 等一下就好；
    ///   2. 首实例正在两次 <c>WaitForConnection</c> 之间换实例 —— 也等一下就好。
    /// 超过这个时间还没人接，就认定「没送到」，如实返回 false。
    /// </summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 第一次失败之后的退避时长（任务 A-R1 · M-C）。
    ///
    /// ⚠️ 它必须【大于零】。监听循环里每一次 <c>new NamedPipeServerStream</c>
    /// 都可能因为「管道名字已被占用」立刻失败 —— 那种失败会立刻返回，
    /// 于是循环会以每秒几十万次的速度空转，把一颗 CPU 吃满。
    /// 本机实测过这个形态（跨会话共存时触发）。
    /// </summary>
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 退避时长的上限。
    ///
    /// ⚠️ 有上限是刻意的：无限增长会让「首实例把管道让出来」之后
    /// 还要等很久才恢复监听；固定 200ms 又会让长时间失败烧掉一点 CPU。
    /// 200 → 400 → 800 → 1600 → 2000（封顶）是个够用的折中。
    /// </summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(2000);

    private readonly string _pipeName;

    /// <summary>
    /// 本通道所有管道实例共用的安全描述符（任务 A-R2 · M-A）。
    ///
    /// ⚠️ 由本实例【独占持有】，创建之后【绝不修改】——
    /// 所以监听循环每一轮把它交给 <c>NamedPipeServerStreamAcl.Create</c> 时，
    /// 拿到的都是同一份、内容稳定的 DACL，不存在并发改写。
    /// </summary>
    private readonly PipeSecurity _pipeSecurity;

    private readonly CancellationTokenSource _cancellation = new();

    private Task? _listenLoop;

    private int _attemptCount;

    private Exception? _listeningFault;

    private Exception? _subscriberFault;

    /// <param name="instanceId">
    /// 实例标识。管道名由它和会话号一起派生，所以不同实例标识、不同会话的通道
    /// 互不干扰 —— 测试因此可以并行跑，不会互相串消息。
    /// </param>
    /// <param name="sessionId">
    /// Windows 会话号。为 null 时取当前进程所在会话。
    ///
    /// ⚠️ 做成可注入是【为了测试】：会话号是「同一会话共用一条管道、不同会话分开」
    /// 这件事的唯一输入，而测试不可能真的去切换 Windows 登录会话。
    /// 生产环境（<see cref="SingleInstanceSession.CreateDefault"/>）不传，走默认值。
    /// </param>
    /// <param name="pipeSecurity">
    /// 管道的安全描述符（DACL）。为 null 时用
    /// <see cref="CreateCurrentUserPipeSecurity"/>（**只授权当前 Windows 用户**）。
    ///
    /// ⚠️ 做成可注入**同样只为测试**：要证明「监听循环真的把这份 DACL 用上了」，
    /// 唯一办法是注入一份【故意的】DACL（例如只授权一个不匹配的 SID），
    /// 然后看当前用户是不是真的连不上。生产环境（<see cref="SingleInstanceSession.CreateDefault"/>）
    /// 不传 ⇒ 走默认值 ⇒ **默认安全策略没有任何绕过入口**。
    /// </param>
    public NamedPipeSingleInstanceWakeChannel(
        string instanceId,
        int? sessionId = null,
        PipeSecurity? pipeSecurity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        SessionId = sessionId ?? ResolveCurrentSessionId();

        // ⚠️ 只算一次，服务端和客户端都用这一个字段 ——
        //    这是「两边名字必须一致」的唯一保证点。
        _pipeName = BuildPipeName(instanceId, SessionId);

        // 默认 = 只允许当前用户。注入点只存在于测试里，生产不传。
        _pipeSecurity = pipeSecurity ?? CreateCurrentUserPipeSecurity();
    }

    /// <summary>管道名。测试用它断言「名字确实是按实例标识 + 会话号分开的」。</summary>
    public string PipeName => _pipeName;

    /// <summary>本通道使用的 Windows 会话号。</summary>
    public int SessionId { get; }

    /// <inheritdoc />
    public event EventHandler? WakeRequested;

    /// <summary>
    /// 监听循环已经跑过的轮数（任务 A-R1 · M-C 的观测面）。
    ///
    /// 测试用它来证明「失败之后有退避」：紧循环会在几微秒内跑完 3 轮，
    /// 而有退避时 3 轮至少要 600ms。
    /// </summary>
    public int ListeningAttemptCount => Volatile.Read(ref _attemptCount);

    /// <summary>
    /// 监听任务是否还在跑（任务 A-R1 · M-C 的观测面）。
    ///
    /// 用来断言「真正退出之后监听任务确实结束了」—— 而不是只把取消令牌按了一下。
    /// </summary>
    public bool IsListening => Volatile.Read(ref _listenLoop) is { IsCompleted: false };

    /// <summary>
    /// 让监听循环【结束】的那个异常（任务 A-R1 · M-C 的观测面）。
    ///
    /// 只有【不可恢复】的异常才会落在这里 —— 它意味着监听能力已经没了，
    /// 而且必须能被看见，不能被静默吞掉。
    /// 正常取消、以及可恢复异常（<see cref="IOException"/>）都不会写这里。
    /// </summary>
    public Exception? ListeningFault => Volatile.Read(ref _listeningFault);

    /// <summary>
    /// 最近一次由【唤醒事件订阅者】抛出的异常（任务 A-R1 · M-C 的观测面）。
    ///
    /// 订阅者抛异常绝不能让监听循环死掉，但也【不】静默吞掉 —— 记在这里，
    /// 测试和排查都能看到。
    /// </summary>
    public Exception? SubscriberFault => Volatile.Read(ref _subscriberFault);

    /// <summary>
    /// 按实例标识 + Windows 会话号算出管道名。
    ///
    /// ⚠️ 管道名里不能出现反斜杠，所以这里不用路径分隔符。
    /// ⚠️ 会话号必须在名字里 —— 命名管道是机器级的，不带会话号就会跨会话串。
    /// </summary>
    public static string BuildPipeName(string instanceId, int sessionId) =>
        $"{instanceId}.{sessionId}.SingleInstance.Wake";

    /// <summary>
    /// 造一个「只允许【当前 Windows 用户】访问」的管道安全描述符（任务 A-R2 · M-A）。
    ///
    /// ============================================================
    /// 【为什么必须显式给 DACL】
    /// ============================================================
    /// 命名管道是【机器级】对象（<c>Local\</c> 前缀对它无效），
    /// <c>new NamedPipeServerStream(...)</c> 用的是【系统默认 DACL】——
    /// 那里面含 <c>Everyone</c> 与 <c>ANONYMOUS LOGON</c>。
    /// 于是本机任何用户、任何进程都能连上唤醒管道、把首实例的窗口弹出来。
    ///
    /// ============================================================
    /// 【三条必须同时成立，缺一条都等于没修】
    /// ============================================================
    ///   1. <see cref="PipeSecurity.SetAccessRuleProtection"/>(true, false) ——
    ///      **断开继承**。不调用它的话，默认 DACL 会以「继承来的 ACE」形式留下来，
    ///      下面那条 Allow 只是「再多给一份」⇒ Everyone 照样能连。
    ///   2. 主体用 **SID**（<see cref="WindowsIdentity.User"/>），**不是用户名字符串** ——
    ///      用户名可被伪造、会随本地化变化；SID 才是内核认的那个身份。
    ///   3. 权限只给**实测够用的最小集合**，不给 FullControl。
    /// </summary>
    public static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();

        // ⚠️ 拿不到 SID 必须【明确失败】—— 绝不允许「取不到就退化成宽松权限」，
        //    那会把一个安全缺口伪装成一次成功启动。
        var user = identity.User
            ?? throw new InvalidOperationException(
                "无法取得当前 Windows 用户的 SID，拒绝以宽松权限创建唤醒管道。");

        var security = new PipeSecurity();

        // 断开继承：默认 DACL 里的 Everyone / ANONYMOUS LOGON 就此不再出现。
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        // ⚠️ 权限集合是【实测】出来的，不是猜的：
        //    · ReadWrite         —— 客户端要写、服务端要读；
        //    · Synchronize       —— 客户端按 GENERIC_WRITE 打开时会请求它；
        //    · CreateNewInstance —— 服务端每轮循环都要新建一个管道实例。
        //    实测：只给这三项，当前用户可以正常连接；
        //    把主体换成一个不匹配的 SID，当前用户会被内核以
        //    UnauthorizedAccessException 拒绝。
        security.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        return security;
    }

    /// <inheritdoc />
    public void StartListening()
    {
        if (Volatile.Read(ref _listenLoop) is not null)
        {
            return;
        }

        // 放到线程池上：WaitForConnection 是阻塞式等待，
        // 绝不能让它占着调用它的那条线程（生产环境那是界面线程）。
        Volatile.Write(ref _listenLoop, Task.Run(() => ListenLoopAsync(_cancellation.Token)));
    }

    /// <summary>
    /// 监听循环的【最外层兜底】。
    ///
    /// ⚠️ 它的存在只为了一件事：监听任务【绝不能】以 faulted 状态结束。
    /// 这个 Task 没有任何人去 await（它是后台的、生命周期和进程一样长），
    /// 一旦它带着异常结束，那个异常就是「无人观察的后台异常」——
    /// .NET 会静默把它吞掉，而用户看到的现象是「首实例从此再也收不到唤醒」，
    /// 没有任何线索。所以这里兜住一切，并把它记到 <see cref="ListeningFault"/>。
    /// </summary>
    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunListenLoopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _listeningFault, exception);
        }
    }

    private async Task RunListenLoopAsync(CancellationToken cancellationToken)
    {
        // 连续失败次数。成功一轮就清零 —— 它决定退避时长。
        var consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref _attemptCount);

            NamedPipeServerStream? server = null;

            try
            {
                // ⚠️ 必须走 Acl 工厂，不能用 new NamedPipeServerStream(...)：
                //    后者的构造函数【没有任何一个】接受 PipeSecurity ⇒ 用系统默认 DACL
                //    （含 Everyone / ANONYMOUS LOGON）⇒ 本机谁都能连。
                //    ⚠️ 这是本循环体里【唯一】为 M-A 改动的一行，控制流/异常/退避/取消全部未动。
                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity: _pipeSecurity);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                // 内容是什么都行；能读出一个字节就说明确实有客户端连上了。
                var buffer = new byte[1];
                var read = await server.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                // ⚠️ read == 0 表示「客户端连上又立刻断开，一个字节都没写」——
                //    那不是一次唤醒请求，不能凭空把窗口弹出来。
                if (read > 0)
                {
                    RaiseWakeRequested();
                }

                consecutiveFailures = 0;

                // 成功一轮 ⇒ 立刻回去等下一个，【不】退避。
                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // ---------- 正常取消 ----------
                // 应用真正退出了（Dispose ⇒ Cancel）。必须及时退出，不能拖。
                return;
            }
            catch (OperationCanceledException exception)
            {
                // 取消令牌没被按过却收到取消 ⇒ 不是我们预期的情况。
                // 不静默吞掉，记下来并结束循环。
                Volatile.Write(ref _listeningFault, exception);
                return;
            }
            catch (IOException)
            {
                // ---------- 可恢复 ----------
                // 管道名字被别的进程占着（服务端实例已满）、客户端连上又断开、
                // 对端收摊 —— 都是「等一等就能好」的情况。计数，走退避。
                consecutiveFailures++;
            }
            catch (Exception exception)
            {
                // ---------- 不可恢复 ----------
                // 例如权限不足、平台不支持。重试一万次也不会好，
                // 所以结束循环，并且【记下来】—— 绝不静默吞掉，
                // 也绝不用「无限重试」把问题掩盖成「看起来还在跑」。
                Volatile.Write(ref _listeningFault, exception);
                return;
            }
            finally
            {
                server?.Dispose();
            }

            // 只有失败才会走到这里（成功那条上面 continue 掉了）。
            try
            {
                await Task.Delay(ComputeRetryDelay(consecutiveFailures), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 退避期间被取消 ⇒ 同样及时退出。
                return;
            }
        }
    }

    /// <summary>
    /// 第 n 次连续失败之后该等多久。200 → 400 → 800 → 1600 → 2000（封顶）。
    ///
    /// ⚠️ 返回值恒 &gt; 0 —— 「不许无延迟紧循环」这条要求就落在这一点上。
    /// </summary>
    private static TimeSpan ComputeRetryDelay(int consecutiveFailures)
    {
        // 指数最多涨到 2^8 = 256 倍，再乘下去也没意义（反正会被上限截断）。
        var steps = Math.Clamp(consecutiveFailures - 1, 0, 8);

        var milliseconds = InitialRetryDelay.TotalMilliseconds * Math.Pow(2, steps);

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, MaxRetryDelay.TotalMilliseconds));
    }

    /// <summary>
    /// 把「有人来敲门」转成事件。
    ///
    /// ⚠️ 必须【逐个订阅者】调用，不能直接 <c>WakeRequested?.Invoke</c>：
    /// 多播委托是「前一个抛了，后面全部不跑，而且异常直接冒出去」——
    /// 在监听循环里那意味着**订阅者一个手滑就把监听能力永久废掉**。
    /// </summary>
    private void RaiseWakeRequested()
    {
        var handlers = WakeRequested;

        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler)handler)(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                // 不静默吞掉 —— 记下来；但循环继续，后面的订阅者照常收到。
                Volatile.Write(ref _subscriberFault, exception);
            }
        }
    }

    /// <inheritdoc />
    public bool TrySendWake()
    {
        try
        {
            using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.Out);

            // 这一步会在「服务端还没出现」时一直等，直到超时 ——
            // 需求里那句「必须处理启动时通信服务尚未就绪」就是靠它兜住的。
            client.Connect((int)ConnectTimeout.TotalMilliseconds);

            client.WriteByte(1);
            client.Flush();

            return true;
        }
        catch (TimeoutException)
        {
            // 等了 ConnectTimeout 还没人来接 ⇒ 没有首实例在听。
            return false;
        }
        catch (IOException)
        {
            // 管道断开 / 对端已经收摊。
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // 同会话内一般不会发生；真发生了也按「没送到」处理，
            // 绝不允许调用方因此去开第二个窗口。
            return false;
        }
    }

    /// <summary>当前进程所在的 Windows 会话号。</summary>
    private static int ResolveCurrentSessionId()
    {
        using var process = Process.GetCurrentProcess();

        return process.SessionId;
    }

    /// <summary>
    /// 停止监听。
    ///
    /// ⚠️ 只取消、<b>不</b> <c>Dispose</c> 那个 <see cref="CancellationTokenSource"/>：
    /// 监听循环可能正卡在 <c>WaitForConnectionAsync</c> 上，token 被释放的话
    /// 会在收摊的一瞬间抛 <see cref="ObjectDisposedException"/>。
    /// 这个对象随进程一起消失，不值得为它引入一个只在退出路径上才出现的竞态。
    ///
    /// 取消之后监听任务会自己结束（见 <see cref="IsListening"/>）——
    /// 不会留下一个挂着的后台线程。
    /// </summary>
    public void Dispose() => _cancellation.Cancel();
}
