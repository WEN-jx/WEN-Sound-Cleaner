using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WENSoundCleaner.App.Services;

// ⚠️ 必须写全名：WENSoundCleaner.App 既是命名空间、又是这个类所在的命名空间，
//    在 WENSoundCleaner.UiTests 里直接写 App 会被解析成【命名空间】。
using AppShell = WENSoundCleaner.App.App;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「同一 Windows 用户会话里只能有一个实例」的定向测试。
///
/// ============================================================
/// 【它守的是哪条事故】
/// ============================================================
/// R1 给「会动文件 / 会大范围写库」的操作加的那把闸门
/// （<c>Core.Jobs.OperationGate</c>）是【进程内】的 —— 每个进程各造一个。
/// 而主窗口点 × 只是隐藏到托盘，用户很容易以为程序关了、再双击一次图标。
/// 两个进程于是打开【同一个】数据库，R1 在单进程内消灭的那种交错
/// （「A 在扫描、B 在移动」）就会重新出现。
///
/// ============================================================
/// 【两条必须遵守的测试纪律】
/// ============================================================
/// 1. <b>实例标识必须唯一</b>（<see cref="NewInstanceId"/>）。
///    否则测试会去抢正式程序正在用的那把锁，或者几个并行跑的测试互相抢锁 ——
///    后者会表现成「随机失败」，而且失败信息和被测逻辑看起来毫无关系。
///
/// 2. <b>「第二个实例」必须换一条线程</b>。
///    <see cref="Mutex"/> 的所有权是【按线程可重入】的：同一个线程
///    第二次 <c>WaitOne</c> 会成功。真实世界里第二个实例永远是另一个进程
///    （也就是另一条线程），所以测试里也必须换线程，
///    否则会把一个假通过当成真结论。
/// </summary>
[Collection("UI")]
public sealed class SingleInstanceTests
{
    // ================================================================
    // 1. 第一次启动成功取得锁
    // ================================================================

    [Fact]
    public void FirstLaunch_AcquiresTheLock_AndStartsThePrimaryApplication()
    {
        var instanceId = NewInstanceId();

        using var harness = new SessionHarness(instanceId);

        var startCount = 0;

        var outcome = harness.Session.Start(() => startCount++);

        Assert.Equal(SingleInstanceStartOutcome.Primary, outcome);
        Assert.True(harness.Session.IsPrimary);
        Assert.True(harness.Guard.IsHeld, "首实例必须真的握着锁。");
        Assert.Equal(1, startCount);

        // 首实例必须在「开始启动」之前就已经在听唤醒请求了 ——
        // 否则第二个实例来敲门的那一下会没人接。
        Assert.True(
            harness.Channel.ListeningStarted,
            "首实例必须马上开始监听唤醒请求，否则会出现「敲了门没人应」的窗口期。");

        // 名字确实按实例标识分开（测试之间、测试与正式程序之间互不干扰）。
        Assert.Equal(SingleInstanceGuard.BuildMutexName(instanceId), harness.Guard.MutexName);
        Assert.StartsWith(@"Local\", harness.Guard.MutexName, StringComparison.Ordinal);
    }

    // ================================================================
    // 2. 第二次启动无法取得锁
    // ================================================================

    [Fact]
    public void SecondLaunch_CannotAcquireTheLock()
    {
        var instanceId = NewInstanceId();

        using var running = new RunningInstanceStub(instanceId);

        using var second = new SingleInstanceGuard(instanceId);

        Assert.False(
            second.TryAcquire(),
            "已经有实例握着锁时，第二次启动必须拿不到 —— 否则两个进程会开同一个数据库。");
        Assert.False(second.IsHeld);
    }

    // ================================================================
    // 3. 第一个实例隐藏到托盘后仍然持锁
    // ================================================================

    /// <summary>
    /// ⭐ 这是这个功能最容易被写错的一条。
    ///
    /// 「关掉窗口」在界面上看起来像是「程序结束了」，
    /// 于是很容易顺手在这里把锁也放掉 —— 而它其实只是隐藏到托盘，
    /// 后台任务还在跑、数据库还在写。
    /// </summary>
    [Fact]
    public void HidingToTheTray_KeepsTheLock()
    {
        using var environment = new TrayTestEnvironment();

        var instanceId = NewInstanceId();

        using var session = new SessionHarness(instanceId);
        session.Session.Start(() => { });

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            // ---------- 点 × ----------
            harness.Window.Close();

            Assert.False(harness.Window.IsVisible, "点 × 之后窗口必须是隐藏的。");
            Assert.Equal(0, harness.ClosedCount);   // 隐藏，不是关闭
        });

        Assert.True(session.Guard.IsHeld, "隐藏到托盘【不】释放锁 —— 后台任务还在跑。");

        Assert.False(
            TryAcquireOnAnotherThread(instanceId),
            "首实例隐藏到托盘期间，别的实例必须依然抢不到锁。");
    }

    // ================================================================
    // 4. 第二次启动能够唤醒已有实例（走真实的命名管道）
    // ================================================================

    [Fact]
    public async Task SecondLaunch_WakesTheRunningInstance_ThroughTheRealNamedPipe()
    {
        var instanceId = NewInstanceId();

        using var primary = new SingleInstanceSession(
            new SingleInstanceGuard(instanceId),
            new NamedPipeSingleInstanceWakeChannel(instanceId));

        var woken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        primary.WakeRequested += (_, _) => woken.TrySetResult(true);

        Assert.Equal(SingleInstanceStartOutcome.Primary, primary.Start(() => { }));

        // ---------- 第二个实例 ----------
        // 换一条线程：真实的第二个实例是另一个进程，锁在别的线程手上。
        using var second = new SingleInstanceSession(
            new SingleInstanceGuard(instanceId),
            new NamedPipeSingleInstanceWakeChannel(instanceId));

        var secondOutcome = SingleInstanceStartOutcome.Primary;

        RunOnAnotherThread(() => secondOutcome = second.Start(() => { }));

        Assert.Equal(SingleInstanceStartOutcome.Secondary, secondOutcome);

        Assert.True(
            second.LastWakeDelivered,
            "命名管道必须把唤醒请求送到首实例（客户端会等服务端就绪，见 ConnectTimeout）。");

        // 等【收到唤醒请求】这个状态本身，而不是睡一个猜出来的时长。
        Assert.True(
            await woken.Task.WaitAsync(TimeSpan.FromSeconds(15)),
            "首实例必须收到第二个实例发来的唤醒请求。");
    }

    // ================================================================
    // 5. 已有窗口最小化时可以正确恢复
    // ================================================================

    [Fact]
    public void WakeRequest_RestoresAMinimizedWindow()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();

            // 前置条件：先让它【真的】变成最小化。
            // 不断这一条的话，「恢复」这件事根本没被测到 ——
            // 窗口本来就正常显示时调 ShowMainWindow() 也会通过。
            harness.Window.WindowState = WindowState.Minimized;
            Assert.Equal(WindowState.Minimized, harness.Window.WindowState);

            harness.Coordinator.ShowMainWindow();

            Assert.Equal(WindowState.Normal, harness.Window.WindowState);
            Assert.True(harness.Window.IsVisible);
        });
    }

    /// <summary>
    /// 隐藏到托盘的窗口同样必须被唤醒请求叫回来。
    ///
    /// 这里刻意走【和 App 完全一样】的那条线：
    /// 通道收到请求 → 会话转发 → 宿主把窗口叫回来。
    /// </summary>
    [Fact]
    public void WakeRequest_BringsBackAWindowThatIsHiddenToTheTray()
    {
        using var environment = new TrayTestEnvironment();

        var instanceId = NewInstanceId();

        using var session = new SessionHarness(instanceId);

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            // 和 App 里那一行完全对应：唤醒请求 → 把窗口叫回来。
            session.Session.WakeRequested += (_, _) => harness.Coordinator.ShowMainWindow();

            session.Session.Start(() => { });

            harness.Window.Show();
            harness.Window.Close();     // 点 × ⇒ 隐藏到托盘

            Assert.False(harness.Window.IsVisible);

            // ---------- 第二个实例来敲门 ----------
            session.Channel.RaiseWakeRequested();

            Assert.True(
                harness.Window.IsVisible,
                "唤醒请求必须把隐藏到托盘的窗口叫回来，而不是新建一个窗口。");
            Assert.Equal(0, harness.ClosedCount);
        });
    }

    // ================================================================
    // 6. 真正退出后锁可以释放
    // ================================================================

    [Fact]
    public void AfterARealExit_TheLockIsReleased()
    {
        var instanceId = NewInstanceId();

        var harness = new SessionHarness(instanceId);

        harness.Session.Start(() => { });

        // 前置条件：还在跑的时候，别的实例抢不到。
        Assert.False(TryAcquireOnAnotherThread(instanceId));

        // ---------- 真正退出（生产环境是 App.OnExit 里那一下） ----------
        harness.Session.Dispose();

        Assert.False(harness.Guard.IsHeld);

        Assert.True(
            TryAcquireOnAnotherThread(instanceId),
            "真正退出之后锁必须已经释放，否则程序再也起不来。");

        // 幂等：再释放一次不会炸，也不会把别人刚拿到的锁弄坏。
        harness.Session.Dispose();

        harness.Dispose();
    }

    // ================================================================
    // 7. 异常退出后锁可以重新获得
    // ================================================================

    /// <summary>
    /// ⭐ 模拟「上一个实例被任务管理器结束 / 崩溃」：
    /// 一条线程把互斥体拿走，然后【不释放】就结束 —— 内核把所有权标成
    /// 「弃置（abandoned）」，而内核对象本身还在（本进程还开着句柄）。
    ///
    /// 这一支必须当成「拿到了」。写错的话，一次崩溃会让程序永远起不来，
    /// 而且用户完全看不懂为什么。
    /// </summary>
    [Fact]
    public void AfterACrash_TheLockCanBeAcquiredAgain()
    {
        var instanceId = NewInstanceId();
        var mutexName = SingleInstanceGuard.BuildMutexName(instanceId);

        // 这个句柄由【本测试进程】一直开着，所以内核对象不会被销毁 ——
        // 这样才能真正走到「名字还在、但持有者已经死了」那一条分支。
        var handleKeeper = new Mutex(initiallyOwned: false, mutexName);

        var owner = new Thread(() => handleKeeper.WaitOne());

        owner.Start();
        owner.Join();   // ← 线程结束了，但它没有 ReleaseMutex

        // 前置条件：确认我们真的在「内核对象还在」的分支上。
        // 不断这一条的话，下面那次「拿到」可能只是因为对象压根没被创建过。
        using (var probe = new Mutex(initiallyOwned: false, mutexName, out var createdNew))
        {
            Assert.False(
                createdNew,
                "前置条件：内核对象必须还在 —— 这一条模拟的是「上一个实例异常结束」，不是「从来没启动过」。");
        }

        using var guard = new SingleInstanceGuard(instanceId);

        Assert.True(
            guard.TryAcquire(),
            "上一个实例异常结束之后，下次启动必须能重新拿到锁。");

        guard.Dispose();
        handleKeeper.Dispose();
    }

    // ================================================================
    // 8. 两个实例同时启动时只有一个成功
    // ================================================================

    /// <summary>
    /// 用 <see cref="Barrier"/> 让两条线程在同一个瞬间一起去抢锁 ——
    /// 确定性同步，不靠睡固定时长猜时序。
    ///
    /// ============================================================
    /// 【两道屏障，缺一不可 —— 两次都真的踩过】
    /// ============================================================
    /// 第一道（<c>gate</c>）：让两条线程在同一个瞬间开抢。
    ///
    /// 第二道（<c>bothDone</c>）：让两条线程【都拿到结果之前谁都不许结束】。
    /// 这一道是补上来的，原因很隐蔽：
    ///   · 第一版写成「lambda 结束就 Dispose」—— 赢家跑完立刻把锁放了，
    ///     输家才轮到执行 <c>WaitOne(0)</c>，看到的是一把空闲的锁 ⇒ 两条都「赢」；
    ///   · 第二版只改成「不 Dispose」，但线程本身还是会结束 ——
    ///     线程一结束，内核把互斥体标成【弃置（abandoned）】，
    ///     输家的 <c>WaitOne(0)</c> 于是抛 <c>AbandonedMutexException</c>，
    ///     而那一支的处理是「拿到了」⇒ 又是两条都「赢」。
    ///
    /// 真实世界里，两个「同时启动」的实例都是【活着】的：
    /// 赢家会一直握着锁直到用户选「退出软件」。所以测试也必须让两条线程都活着。
    /// </summary>
    [Fact]
    public void TwoInstancesStartingAtTheSameInstant_OnlyOneWins()
    {
        for (var round = 0; round < 20; round++)
        {
            var instanceId = NewInstanceId();

            using var gate = new Barrier(2);
            using var bothDone = new Barrier(2);

            var results = new bool[2];
            var guards = new SingleInstanceGuard?[2];
            var threads = new Thread[2];

            for (var index = 0; index < threads.Length; index++)
            {
                var slot = index;

                threads[slot] = new Thread(() =>
                {
                    var guard = new SingleInstanceGuard(instanceId);

                    // 先建好（两个进程都已经起来了），再对齐，然后同时抢。
                    guards[slot] = guard;

                    gate.SignalAndWait();

                    results[slot] = guard.TryAcquire();

                    // ⚠️ 两条线程都拿到结果之前，谁都不许结束 ——
                    //    否则赢家一退出就会把互斥体变成「弃置」，
                    //    输家会合法地接管它，变成两条都赢。
                    bothDone.SignalAndWait();
                })
                {
                    IsBackground = true,
                };

                threads[slot].Start();
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }

            Assert.Equal(1, results.Count(acquired => acquired));

            // 赢家到这里才放手（和真实程序一样：退出时才释放）。
            foreach (var guard in guards)
            {
                guard?.Dispose();
            }
        }
    }

    // ================================================================
    // 9. 第二个实例不会初始化第二套 AppServices
    // ================================================================

    /// <summary>
    /// ⭐ 单实例限制真正要防的事：不是「多开一个窗口」难看，
    /// 而是「第二个进程也把服务建起来、也去开那个数据库」。
    /// 所以这里断言的是【启动动作一次都没执行】。
    /// </summary>
    [Fact]
    public void TheSecondInstance_NeverBuildsItsOwnServices()
    {
        var instanceId = NewInstanceId();

        using var running = new RunningInstanceStub(instanceId);

        using var second = new SessionHarness(instanceId);

        // 生产环境里这个动作就是 AppServices.CreateDefault() + 建主窗口。
        var serviceBuildCount = 0;
        var windowCount = 0;

        var outcome = second.Session.Start(() =>
        {
            serviceBuildCount++;
            windowCount++;
        });

        Assert.Equal(SingleInstanceStartOutcome.Secondary, outcome);
        Assert.True(second.Session.IsSecondary);

        Assert.Equal(0, serviceBuildCount);
        Assert.Equal(0, windowCount);

        Assert.False(second.Guard.IsHeld, "第二个实例绝不能持有锁。");
        Assert.Equal(1, second.Channel.SendCount);   // 该做的唤醒还是做了
    }

    // ================================================================
    // 10. 唤醒请求失败时不会错误创建第二个主窗口
    // ================================================================

    [Fact]
    public void WhenTheWakeRequestFails_TheSecondInstanceStillOpensNoWindow()
    {
        var instanceId = NewInstanceId();

        using var running = new RunningInstanceStub(instanceId);

        using var second = new SessionHarness(instanceId);

        // 模拟「首实例还没把管道建起来 / 管道不通 / 超时」。
        second.Channel.SendSucceeds = false;

        var windowCount = 0;

        var outcome = second.Session.Start(() => windowCount++);

        Assert.Equal(SingleInstanceStartOutcome.Secondary, outcome);

        Assert.Equal(1, second.Channel.SendCount);   // 确实尝试过唤醒
        Assert.False(second.Session.LastWakeDelivered);

        // ⭐ 这一条是硬约束：叫不醒首实例【也绝不】退回去自己开一个窗口 ——
        //    那等于把单实例限制整个绕过去。
        Assert.Equal(0, windowCount);
    }

    // ================================================================
    // 任务 A-R1 · M-B：管道名必须带 Windows 会话号
    // ================================================================

    /// <summary>
    /// 命名管道是【机器级】对象（<c>Local\</c> 前缀只对 Mutex 之类的内核对象生效，
    /// 对管道无效），所以不同登录会话必须用【不同】的管道名。
    ///
    /// 否则两个会话会去抢同一个管道名（服务端实例上限是 1）：后起来的那个
    /// 建不出管道（IOException），而且它的次级实例的唤醒会打到别人的窗口上。
    /// </summary>
    [Fact]
    public void PipeName_DifferentSessions_ProduceDifferentNames()
    {
        // 这两条断言都不建真管道，用固定标识更易读。
        const string instanceId = "WEN Sound Cleaner PipeName Test";

        var sessionOne = NamedPipeSingleInstanceWakeChannel.BuildPipeName(instanceId, sessionId: 1);
        var sessionTwo = NamedPipeSingleInstanceWakeChannel.BuildPipeName(instanceId, sessionId: 2);

        Assert.NotEqual(sessionOne, sessionTwo);

        // 契约：名字里确实带着会话号（客户端和服务端靠它对齐）。
        Assert.Equal($"{instanceId}.1.SingleInstance.Wake", sessionOne);
        Assert.Equal($"{instanceId}.2.SingleInstance.Wake", sessionTwo);
    }

    /// <summary>
    /// 反过来：同一会话的多个实例必须用【同一条】管道 ——
    /// 否则第二个实例根本敲不到第一个的门。
    ///
    /// 顺带守住「客户端和服务端名字一致」：两边都只认构造函数里算出来的那一个字段。
    /// </summary>
    [Fact]
    public void PipeName_SameSession_ProducesTheSameName()
    {
        const string instanceId = "WEN Sound Cleaner PipeName Test";

        using var first = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId: 7);
        using var second = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId: 7);

        Assert.Equal(7, first.SessionId);
        Assert.Equal(first.PipeName, second.PipeName);

        // 同一实例标识、不同会话 ⇒ 必须分开。
        using var otherSession = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId: 8);

        Assert.Equal(8, otherSession.SessionId);
        Assert.NotEqual(first.PipeName, otherSession.PipeName);
    }

    // ================================================================
    // 任务 A-R1 · M-C：监听循环的退避、恢复与异常分级
    // ================================================================

    /// <summary>
    /// ⭐ 建不出管道时【绝不允许】无延迟空转。
    ///
    /// 用「占住整条管道」造出【真实的】<see cref="IOException"/>：服务端实例数
    /// 上限是 1，占满之后通道每一次建服务端都会立刻失败。没有退避的话，
    /// 这个循环会以每秒几十万次空转，把一颗 CPU 吃满（跨会话共存时真实触发过）。
    ///
    /// 然后放开管道，证明「一次失败不会永久破坏监听能力」。
    /// </summary>
    [Fact]
    public void Listening_WhenThePipeCannotBeCreated_RetriesWithBackoff_AndThenRecovers()
    {
        var instanceId = NewInstanceId();
        const int sessionId = 4242;

        var pipeName = NamedPipeSingleInstanceWakeChannel.BuildPipeName(instanceId, sessionId);

        // 占住整条管道 ⇒ 通道每次建服务端都会抛 IOException。
        using var occupier = new NamedPipeServerStream(
            pipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        using var channel = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId);

        var woken = 0;
        channel.WakeRequested += (_, _) => Interlocked.Increment(ref woken);

        var startedAt = Stopwatch.StartNew();
        channel.StartListening();

        // 等「已经重试到第 3 轮」这个【状态】本身，而不是睡一个猜出来的时长。
        StaTestHost.WaitUntil(
            () => channel.ListeningAttemptCount >= 3,
            "监听循环重试到第 3 轮",
            () => $"尝试轮数={channel.ListeningAttemptCount}，"
                  + $"ListeningFault={channel.ListeningFault?.GetType().Name ?? "无"}",
            TimeSpan.FromSeconds(30));

        var elapsed = startedAt.Elapsed;

        // 退避 200 + 400 ⇒ 3 轮至少要 600ms。紧循环会在几微秒内跑完。
        Assert.True(
            elapsed >= TimeSpan.FromMilliseconds(400),
            $"3 轮失败尝试只用了 {elapsed.TotalMilliseconds:F0}ms ⇒ 监听循环在无延迟空转。");

        // 建不出管道是【可恢复】的：不能因此把监听能力永久废掉。
        Assert.Null(channel.ListeningFault);
        Assert.True(channel.IsListening);

        // ---------- 放开管道 ⇒ 必须真的恢复监听并能收到唤醒 ----------
        occupier.Dispose();

        StaTestHost.WaitUntil(
            () => channel.TrySendWake(),
            "管道放开后唤醒可以送达",
            TimeSpan.FromSeconds(30));

        StaTestHost.WaitUntil(
            () => Volatile.Read(ref woken) > 0,
            "首实例收到唤醒",
            TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// ⭐ 订阅者抛异常【绝不能】把监听循环弄死，而且不能静默吞掉。
    ///
    /// 多播委托的默认语义是「前一个抛了，后面全不跑，异常直接冒出去」——
    /// 放在监听循环里，那意味着一个手滑的订阅者就把唤醒能力永久废掉，
    /// 而用户看到的现象只是「点了图标没反应」。
    /// </summary>
    [Fact]
    public async Task Listening_WhenASubscriberThrows_KeepsListening_AndRecordsTheFault()
    {
        var instanceId = NewInstanceId();
        const int sessionId = 4243;

        using var channel = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId);

        var firstWake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 第一个订阅者【每次都抛】。
        channel.WakeRequested += (_, _) =>
        {
            firstWake.TrySetResult(true);
            throw new InvalidOperationException("订阅者炸了");
        };

        channel.StartListening();

        StaTestHost.WaitUntil(() => channel.IsListening, "监听任务起来");

        // ---------- 第一次唤醒：订阅者抛异常 ----------
        StaTestHost.WaitUntil(() => channel.TrySendWake(), "第一次唤醒送达", TimeSpan.FromSeconds(20));
        StaTestHost.WaitUntil(() => firstWake.Task.IsCompleted, "第一个订阅者被调用", TimeSpan.FromSeconds(20));
        Assert.True(await firstWake.Task);

        // 异常必须被记下来 —— 不许静默吞掉。
        StaTestHost.WaitUntil(() => channel.SubscriberFault is not null, "订阅者异常被记录");
        Assert.IsType<InvalidOperationException>(channel.SubscriberFault);

        // ⭐ 关键：监听循环没有被这次异常杀死。
        Assert.True(channel.IsListening, "订阅者抛异常绝不能杀死监听循环。");
        Assert.Null(channel.ListeningFault);

        // ---------- 第二次唤醒：后面加的订阅者照样收得到 ----------
        channel.WakeRequested += (_, _) => secondWake.TrySetResult(true);

        StaTestHost.WaitUntil(() => channel.TrySendWake(), "第二次唤醒送达", TimeSpan.FromSeconds(20));
        StaTestHost.WaitUntil(() => secondWake.Task.IsCompleted, "第二个订阅者被调用", TimeSpan.FromSeconds(20));
        Assert.True(await secondWake.Task);
    }

    /// <summary>
    /// 取消之后监听任务必须【真的】结束 —— 否则退出后还挂着一个后台线程。
    /// </summary>
    [Fact]
    public void Listening_AfterDispose_TheLoopEnds()
    {
        var instanceId = NewInstanceId();
        const int sessionId = 4244;

        using var channel = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId);

        channel.StartListening();

        StaTestHost.WaitUntil(() => channel.IsListening, "监听任务起来");

        channel.Dispose();

        StaTestHost.WaitUntil(() => !channel.IsListening, "监听任务结束", TimeSpan.FromSeconds(20));

        // 正常取消不算「故障」。
        Assert.Null(channel.ListeningFault);
    }

    // ================================================================
    // 任务 A-R1 · M-D：退出期间不再唤醒窗口
    // ================================================================

    /// <summary>
    /// 判据的真值表。
    ///
    /// ⚠️ 最后一行是【前置条件】性质的断言：正常运行时这个判据必须是 false ——
    ///    否则「退出时不唤醒」就变成了「永远不唤醒」，那条规则什么都没证明。
    /// </summary>
    [Fact]
    public void ShouldIgnoreWakeRequest_OnlyBlocksWhileShuttingDown()
    {
        // 我们自己的退出流程开始了 ⇒ 丢掉
        Assert.True(AppShell.ShouldIgnoreWakeRequest(isShuttingDown: true, isDispatcherShuttingDown: false));

        // 界面消息循环已经停了 ⇒ 也丢掉（这时候 Show() 会在界面线程上抛异常）
        Assert.True(AppShell.ShouldIgnoreWakeRequest(isShuttingDown: false, isDispatcherShuttingDown: true));

        Assert.True(AppShell.ShouldIgnoreWakeRequest(isShuttingDown: true, isDispatcherShuttingDown: true));

        // ⭐ 前置条件：正常运行时【必须】放行，否则唤醒功能整个失效。
        Assert.False(AppShell.ShouldIgnoreWakeRequest(isShuttingDown: false, isDispatcherShuttingDown: false));
    }

    /// <summary>
    /// ⭐ 退出流程开始之后到达的唤醒请求，不得把窗口重新显示出来。
    ///
    /// 走【和 App 完全一样】的那条线（判据 → 才去 <c>ShowMainWindow</c>），
    /// 并且先断一条前置条件：不退出时唤醒本来【是会】成功的 ——
    /// 否则这个测试可能因为「窗口压根没被隐藏」而假通过。
    /// </summary>
    [Fact]
    public void WakeRequest_WhileTheApplicationIsShuttingDown_DoesNotRestoreTheWindow()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();
            harness.Window.Close();     // 点 × ⇒ 隐藏到托盘

            Assert.False(harness.Window.IsVisible);

            // ---------- 前置条件：不退出时，唤醒【本来是会】把窗口叫回来的 ----------
            WakeAsAppWould(harness, isShuttingDown: false);

            Assert.True(
                harness.Window.IsVisible,
                "前置条件：正常状态下唤醒必须能把窗口叫回来，否则下面的断言什么也没证明。");

            harness.Window.Close();
            Assert.False(harness.Window.IsVisible);

            // ---------- 退出流程已经开始了 ----------
            WakeAsAppWould(harness, isShuttingDown: true);

            Assert.False(
                harness.Window.IsVisible,
                "退出流程开始后，唤醒请求绝不能再把窗口叫回来。");

            // 也没有新建 / 关掉任何窗口。
            Assert.Equal(0, harness.ClosedCount);
        });
    }

    /// <summary>
    /// ⭐ M-D 的关键补充：判据必须在【回调内部】求值，
    /// 才能挡住「已经排进 Dispatcher 队列」的唤醒回调 —— 而不只是挡住新来的请求。
    ///
    /// ============================================================
    /// 【它守的是哪条事故】
    /// ============================================================
    /// <c>App.OnWakeRequested</c> 收到唤醒时【不】立刻动窗口，而是把动作
    /// <c>Dispatcher.InvokeAsync</c> 到界面线程（因为唤醒事件在后台监听线程上触发）。
    /// 于是存在一个真实的时序：回调【已经排进队列】，退出流程【之后】才开始。
    ///
    /// 如果判据写在 <c>InvokeAsync</c> 【外面】（入队那一刻求值），这段已经排队的回调
    /// 会带着「当时还没在退出」的结论跑下去，把用户刚关掉的窗口又弹回来 ——
    /// 而且是在界面消息循环正在停的时候 <c>Show()</c>，可能直接抛异常。
    ///
    /// ============================================================
    /// 【为什么这个测试不会假通过】
    /// ============================================================
    /// 窗口不可见有【两种】原因：判据挡住了，或者回调压根没跑。
    /// 所以这里先断一条前置条件（不退出时排队的唤醒【本来是会】把窗口叫回来的），
    /// 并且用「回调确实执行过」这个标记来等 —— 而不是睡一个猜出来的时长。
    ///
    /// ⚠️ App 不可实例化，所以这里守的是「判据 + Dispatcher 执行时序」这个组合，
    ///    和 <c>App.OnWakeRequested</c> 的接线本身由代码审查保证。
    /// </summary>
    [Fact]
    public void WakeRequest_QueuedBeforeShutdown_IsBlockedWhenItRuns()
    {
        using var environment = new TrayTestEnvironment();

        StaTestHost.RunOnStaThread(() =>
        {
            var tray = new FakeTrayPresenter();

            using var harness = new TrayHarness(environment.Services, tray);

            harness.Window.Show();
            harness.Window.Close();     // 点 × ⇒ 隐藏到托盘
            Assert.False(harness.Window.IsVisible);

            var isShuttingDown = false;

            // ---------- 前置条件：不退出时，排队的唤醒【本来是会】把窗口叫回来 ----------
            var firstRan = false;

            harness.Window.Dispatcher.InvokeAsync(() =>
            {
                firstRan = true;
                WakeAsAppWould(harness, isShuttingDown);
            });

            StaTestHost.WaitUntil(() => firstRan, "前置条件的唤醒回调被执行", TimeSpan.FromSeconds(5));

            Assert.True(
                harness.Window.IsVisible,
                "前置条件：正常状态下，排队的唤醒必须能把窗口叫回来 —— 否则下面的断言什么也没证明。");

            harness.Window.Close();
            Assert.False(harness.Window.IsVisible);

            // ---------- 唤醒回调【先排进队列】，退出流程【之后】才开始 ----------
            var secondRan = false;

            harness.Window.Dispatcher.InvokeAsync(() =>
            {
                secondRan = true;
                WakeAsAppWould(harness, isShuttingDown);
            });

            // ⭐ 此刻回调还在队列里、尚未被执行 —— 退出流程现在才开始。
            //    界面线程此刻正跑着本测试，不会去处理队列，
            //    所以「置位发生在执行之前」是确定性的，不靠时序猜测。
            isShuttingDown = true;

            StaTestHost.WaitUntil(() => secondRan, "排队的唤醒回调被执行", TimeSpan.FromSeconds(5));

            Assert.False(
                harness.Window.IsVisible,
                "退出流程开始后，连【已经排队】的唤醒回调也必须被挡住 —— "
                + "判据若写在入队那一刻求值，这里就会把用户刚关掉的窗口又弹回来。");
        });
    }

    /// <summary>
    /// 和 <c>App.OnWakeRequested</c> 里的那一行完全一致：先过判据，才去动窗口。
    /// </summary>
    private static void WakeAsAppWould(TrayHarness harness, bool isShuttingDown)
    {
        if (AppShell.ShouldIgnoreWakeRequest(isShuttingDown, harness.Window.Dispatcher.HasShutdownStarted))
        {
            return;
        }

        harness.Coordinator.ShowMainWindow();
    }

    // ================================================================
    // 任务 A-R2 · M-A：命名管道访问控制（DACL）
    // ================================================================

    /// <summary>
    /// ⭐ 生产用的安全对象建出来的管道，DACL 里【只应该有当前 Windows 用户】。
    ///
    /// ============================================================
    /// 【为什么必须读【真实管道】的 DACL，而不是检查那个对象】
    /// ============================================================
    /// 「PipeSecurity 对象建成功了」这件事本身什么也不能证明 ——
    /// 它可能压根没被用上，也可能被系统默认 DACL 盖过去。
    /// 所以这里先用【生产方法】建一个真管道，再用
    /// <c>PipesAclExtensions.GetAccessControl()</c> 把**内核里那份 DACL** 读回来。
    ///
    /// ⭐ 最关键的一条是 <c>AreAccessRulesProtected</c>：
    /// 不调用 <c>SetAccessRuleProtection(true, false)</c> 的话，
    /// 系统默认 DACL（含 Everyone / ANONYMOUS LOGON）会以「继承」形式留下来，
    /// 那时下面那条 Allow 只是「再多给一份」—— 等于没修。
    /// </summary>
    [Fact]
    public void PipeAcl_GrantsOnlyTheCurrentUser_AndDropsEveryone()
    {
        var instanceId = NewInstanceId();
        const int sessionId = 4250;

        using var channel = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId);

        using var server = NamedPipeServerStreamAcl.Create(
            channel.PipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: NamedPipeSingleInstanceWakeChannel.CreateCurrentUserPipeSecurity());

        // ---------- 读回内核里那份真实 DACL ----------
        var dacl = server.GetAccessControl();

        Assert.True(
            dacl.AreAccessRulesProtected,
            "必须断开 DACL 继承 —— 否则默认 DACL 里的 Everyone / ANONYMOUS LOGON 会留下来。");

        var allowed = dacl
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .Select(rule => (SecurityIdentifier)rule.IdentityReference)
            .ToList();

        using var me = WindowsIdentity.GetCurrent();
        var currentUser = me.User!;

        Assert.Contains(allowed, sid => sid.Equals(currentUser));

        // ⭐ 恰好只有当前用户 —— 多一个主体都是缺口。
        Assert.All(
            allowed,
            sid => Assert.True(
                sid.Equals(currentUser),
                $"DACL 里出现了不该有的主体：{sid.Value}"));

        // 再显式点名两个最危险的宽泛主体（免得上面那条断言以后被人改松）。
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);       // S-1-1-0
        var anonymous = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);  // S-1-5-7

        Assert.DoesNotContain(allowed, sid => sid.Equals(everyone));
        Assert.DoesNotContain(allowed, sid => sid.Equals(anonymous));
    }

    /// <summary>
    /// ⭐ 生产 ACL 下，当前用户的客户端必须能真的连上，而且**服务端要真的观察到连接**。
    ///
    /// 只断言「客户端 Connect 没抛异常」是不够的 —— 那可能是「连上了但服务端没反应」。
    /// 所以这里等 <c>WaitForConnectionAsync</c> 完成：它才是「服务端确实收到了连接」的证据。
    /// </summary>
    [Fact]
    public async Task PipeAcl_AllowsTheCurrentUserToConnect()
    {
        var instanceId = NewInstanceId();
        const int sessionId = 4251;

        using var channel = new NamedPipeSingleInstanceWakeChannel(instanceId, sessionId);

        using var server = NamedPipeServerStreamAcl.Create(
            channel.PipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: NamedPipeSingleInstanceWakeChannel.CreateCurrentUserPipeSecurity());

        var accepted = server.WaitForConnectionAsync();

        using (var client = new NamedPipeClientStream(".", channel.PipeName, PipeDirection.Out))
        {
            // 带明确超时：管道没建起来时不会无限等。
            client.Connect(3000);

            Assert.True(client.IsConnected, "当前用户必须能被生产 ACL 放行。");
        }

        // 服务端必须真的观察到这次连接 —— 而不是「客户端自己以为连上了」。
        var observed = true;

        try
        {
            await accepted.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            observed = false;
        }

        Assert.True(observed, "服务端必须真的观察到这次连接（而不是客户端自己以为连上了）。");
    }

    /// <summary>
    /// ⭐⭐ 两段式：先证明「生产 ACL 下唤醒本来【是能】送到的」，
    /// 再证明「DACL 不授权当前用户时，内核真的把连接【拒掉】了」。
    ///
    /// ============================================================
    /// 【为什么必须两段，而且第二段要认【异常类型】】
    /// ============================================================
    /// 「连不上」有三种完全不同的原因，只有一种是我们要的：
    ///   · 管道根本不存在（服务端没建起来） ⇒ Connect 抛 <c>TimeoutException</c>；
    ///   · 服务端已退出               ⇒ Connect 抛 <c>TimeoutException</c>/<c>IOException</c>；
    ///   · DACL 不授权                ⇒ Connect 抛 <c>UnauthorizedAccessException</c>。
    ///
    /// 只看「TrySendWake 返回 false」会把前两种**冒充**成 ACL 拒绝。
    /// 所以第二段直接用原始客户端 <c>Connect</c>，并断言异常类型**恰好是**
    /// <c>UnauthorizedAccessException</c> —— 那才唯一地说明「管道在、但被拒了」。
    ///
    /// ⚠️ 这一段同时证明了「监听循环【真的】用上了注入的 DACL」——
    /// 如果循环忽略了它，用的就是默认 DACL，当前用户会畅通无阻，测试必然变红。
    /// </summary>
    [Fact]
    public void PipeAcl_DeniesAUserThatIsNotGranted()
    {
        // ============================================================
        // A. 正常授权：前置条件 —— 生产 ACL 下唤醒【本来是会】送到的
        // ============================================================
        var allowedId = NewInstanceId();
        const int allowedSession = 4252;

        using (var allowed = new NamedPipeSingleInstanceWakeChannel(allowedId, allowedSession))
        {
            var woken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            allowed.WakeRequested += (_, _) => woken.TrySetResult(true);

            allowed.StartListening();

            StaTestHost.WaitUntil(() => allowed.IsListening, "生产 ACL 通道开始监听");

            Assert.True(
                allowed.TrySendWake(),
                "前置条件：生产 ACL 下，当前用户必须能把唤醒送出去。");

            StaTestHost.WaitUntil(
                () => woken.Task.IsCompleted,
                "前置条件：生产 ACL 下首实例收到唤醒",
                TimeSpan.FromSeconds(20));

            Assert.Null(allowed.ListeningFault);
        }

        // ============================================================
        // B. 未授权：只授权一个【不可能匹配】的 SID
        // ============================================================
        var deniedId = NewInstanceId();
        const int deniedSession = 4253;

        using var denied = new NamedPipeSingleInstanceWakeChannel(
            deniedId,
            deniedSession,
            CreateForeignOnlyPipeSecurity());

        var deniedWakeCount = 0;

        denied.WakeRequested += (_, _) => Interlocked.Increment(ref deniedWakeCount);

        denied.StartListening();

        // 先证明「服务端确实存在且在监听」——否则「连不上」可能只是没有服务端。
        StaTestHost.WaitUntil(() => denied.IsListening, "未授权通道开始监听");
        StaTestHost.WaitUntil(
            () => denied.ListeningAttemptCount >= 1,
            "未授权通道至少创建过一次管道实例");

        // ⭐ 关键：认【异常类型】。TimeoutException = 管道不存在（假象）；只有
        //    UnauthorizedAccessException 才唯一说明「管道在、但内核拒绝了当前用户」。
        using (var probe = new NamedPipeClientStream(".", denied.PipeName, PipeDirection.Out))
        {
            var error = Record.Exception(() => probe.Connect(3000));

            Assert.IsType<UnauthorizedAccessException>(error);
        }

        // 生产方法自己也要能优雅地把它当「没送到」处理。
        Assert.False(
            denied.TrySendWake(),
            "DACL 只授权了别的 SID ⇒ 当前用户的连接被拒绝 ⇒ TrySendWake 必须返回 false。");

        // 服务端仍在正常监听（再次排除「服务端不存在 / 已经退出」）。
        Assert.True(denied.IsListening);
        Assert.Null(denied.ListeningFault);

        // 从头到尾没有收到任何唤醒。
        Assert.Equal(0, Volatile.Read(ref deniedWakeCount));
    }

    /// <summary>
    /// 只授权一个**不可能匹配任何真实账号**的 SID 的安全对象。
    ///
    /// ⚠️ 用「不存在的域用户 SID」而不是 <c>Administrators</c> 之类的已知组：
    /// 后者在「当前用户恰好属于该组」时会被放行，测试就假通过了。
    /// 这个 SID 谁也不可能是。
    /// </summary>
    private static PipeSecurity CreateForeignOnlyPipeSecurity()
    {
        var foreign = new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-4444");

        var security = new PipeSecurity();

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        security.AddAccessRule(new PipeAccessRule(
            foreign,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return security;
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>
    /// 每个测试一个唯一的实例标识。
    ///
    /// ⚠️ 绝不能共用一个固定名字：那会让测试去抢正式程序的锁，
    /// 也会让并行跑的测试互相抢锁 —— 表现成随机失败。
    /// </summary>
    private static string NewInstanceId() =>
        "WEN Sound Cleaner Test " + Guid.NewGuid().ToString("N");

    /// <summary>
    /// 在【另一条线程】上试着抢锁。
    ///
    /// ⚠️ 必须换线程：<see cref="Mutex"/> 对同一条线程是可重入的，
    /// 在本线程再抢一次会成功 —— 那会把「第二次启动拿不到锁」这条结论变成假的。
    /// </summary>
    private static bool TryAcquireOnAnotherThread(string instanceId)
    {
        var acquired = false;

        RunOnAnotherThread(() =>
        {
            using var guard = new SingleInstanceGuard(instanceId);
            acquired = guard.TryAcquire();
        });

        return acquired;
    }

    /// <summary>在一条一次性线程上跑一段代码，跑完就 Join —— 确定性，不等固定时长。</summary>
    private static void RunOnAnotherThread(Action body)
    {
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new InvalidOperationException("在另一条线程上执行时抛了异常。", failure);
        }
    }

    /// <summary>
    /// 「已经有一个实例在跑」这件事的替身：在【另一条线程】上持有同名互斥体，
    /// 并且一直持有到 <see cref="Dispose"/>。
    ///
    /// 这样才等价于真实的第二个进程 —— 见类注释里那条「必须换线程」的说明。
    /// </summary>
    private sealed class RunningInstanceStub : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly ManualResetEventSlim _keepAlive = new(false);
        private readonly Thread _thread;

        public RunningInstanceStub(string instanceId)
        {
            _mutex = new Mutex(initiallyOwned: false, SingleInstanceGuard.BuildMutexName(instanceId));

            using var acquired = new ManualResetEventSlim(false);

            _thread = new Thread(() =>
            {
                _mutex.WaitOne();
                acquired.Set();
                _keepAlive.Wait();
            })
            {
                IsBackground = true,
            };

            _thread.Start();

            // 确定性：等它【真的】拿到锁再返回，而不是睡一会儿赌它拿到了。
            acquired.Wait();
        }

        public void Dispose()
        {
            _keepAlive.Set();
            _thread.Join();
            _mutex.Dispose();
            _keepAlive.Dispose();
        }
    }

    /// <summary>一把锁 + 一条假通道，组装成和 App 一样的会话。</summary>
    private sealed class SessionHarness : IDisposable
    {
        public SessionHarness(string instanceId)
        {
            Guard = new SingleInstanceGuard(instanceId);
            Channel = new FakeSingleInstanceWakeChannel();
            Session = new SingleInstanceSession(Guard, Channel);
        }

        public SingleInstanceGuard Guard { get; }

        public FakeSingleInstanceWakeChannel Channel { get; }

        public SingleInstanceSession Session { get; }

        public void Dispose() => Session.Dispose();
    }

    /// <summary>
    /// 假的唤醒通道：不碰任何系统资源，而且「送不送得到」可以由测试指定 ——
    /// 「唤醒失败时绝不自己开窗口」那条规则全靠它才能被断言。
    /// </summary>
    private sealed class FakeSingleInstanceWakeChannel : ISingleInstanceWakeChannel
    {
        public bool ListeningStarted { get; private set; }

        public int SendCount { get; private set; }

        /// <summary>下一次 <see cref="TrySendWake"/> 会不会成功。</summary>
        public bool SendSucceeds { get; set; } = true;

        public event EventHandler? WakeRequested;

        public void StartListening() => ListeningStarted = true;

        public bool TrySendWake()
        {
            SendCount++;
            return SendSucceeds;
        }

        /// <summary>假装首实例收到了一次唤醒请求（测试用来驱动整条链路）。</summary>
        public void RaiseWakeRequested() => WakeRequested?.Invoke(this, EventArgs.Empty);

        public void Dispose()
        {
        }
    }
}
