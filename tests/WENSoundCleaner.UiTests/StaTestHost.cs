using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 在 STA 线程上跑 WPF 相关代码的公共工具。
///
/// ============================================================
/// 【为什么必须是 STA】
/// ============================================================
/// WPF 的 Window 只能在 STA 线程上创建，而 xUnit 默认跑在 MTA 线程上，
/// 直接用会抛「The calling thread must be STA」。
///
/// ============================================================
/// 【为什么还要自己推消息循环】
/// ============================================================
/// 窗口 Show() 只是创建了 HWND。绑定求值、布局、以及视图模型里
/// await 之后的续体，全都排在 Dispatcher 队列里 ——
/// 不把队列跑起来，它们一个都不会执行，测试会「看起来什么都没发生」。
///
/// ============================================================
/// 【为什么有超时】
/// ============================================================
/// 界面上有 MessageBox。如果代码走进弹窗分支，STA 线程会被模态循环卡住，
/// 测试就会永远挂在那里 —— 既没有结果也没有报错，非常难查。
/// 所以这里统一加超时：超时就让测试明确失败，并提示可能是弹窗阻塞。
/// </summary>
internal static class StaTestHost
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static void RunOnStaThread(Action body, TimeSpan? timeout = null) =>
        RunOnStaThread(() =>
        {
            body();
            return true;
        }, timeout);

    public static T RunOnStaThread<T>(Func<T> body, TimeSpan? timeout = null)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;

        var thread = new Thread(() =>
        {
            // ============================================================
            // 【必须显式装上 DispatcherSynchronizationContext】
            // ============================================================
            // 真实的 WPF 界面线程上，这个上下文是 WPF 自己装好的 ——
            // 所以视图模型 / 事件处理器里 await 之后的续体一定会回到界面线程。
            //
            // 我们这条自建 STA 线程没有那层保障：只取 Dispatcher.CurrentDispatcher
            // 【不会】装任何 SynchronizationContext。不装的话
            // SynchronizationContext.Current 就是 null，await 之后的续体会落到
            // 【线程池线程】上 —— 那时在界面代码里 new 一个 Window 就会抛
            // 「调用线程必须为 STA」，而且是以【未处理异常】的形式直接崩掉测试宿主。
            //
            // Stage 7 的「执行清理」正是这么炸出来的：按钮处理器在 await 之后
            // 去 new CleanupConfirmWindow()，续体落到了线程池线程上。
            // （真实程序里不会发生，因为 WPF 的输入系统总是在界面线程上派发点击。）
            // ============================================================
            var dispatcher = Dispatcher.CurrentDispatcher;

            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(dispatcher));

            try
            {
                result = body();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(timeout ?? DefaultTimeout))
        {
            throw new TimeoutException(
                "在 STA 线程上运行界面代码超时。"
                + "最常见的原因是代码走进了 MessageBox 分支，"
                + "模态弹窗把消息循环卡住了。");
        }

        failure?.Throw();
        return result;
    }

    /// <summary>
    /// 让当前线程的消息循环空转一小段时间，把排队的布局 / 绑定 / 异步回填都跑掉。
    /// </summary>
    public static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();

        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = duration,
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };

        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// 一直推消息循环，直到条件成立或者超时。
    ///
    /// 比「睡固定时长」可靠得多：机器快的时候不用白等，机器慢的时候也不会假失败。
    /// </summary>
    public static void WaitUntil(Func<bool> condition, string description, TimeSpan? timeout = null) =>
        WaitUntil(condition, description, describeActualState: null, timeout);

    /// <summary>
    /// 同上，但超时的时候把「实际状态」一并报出来。
    ///
    /// ============================================================
    /// 【为什么值得多这一个参数】
    /// ============================================================
    /// 「按钮没亮」这一句话本身几乎无法定位问题，因为至少有两种完全不同的原因：
    ///   · 会话已经跑完了 —— 那说明夹具太小 / 观测得太晚，是【测试的问题】；
    ///   · 会话还在跑，只是通知没送到 —— 那才是【产品的问题】。
    /// 只有把 IsScanning / CanPauseScan / 按钮的 IsEnabled 一起打出来，
    /// 失败报告才能自己回答「到底是哪一种」。
    /// </summary>
    public static void WaitUntil(
        Func<bool> condition,
        string description,
        Func<string>? describeActualState,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var limit = timeout ?? TimeSpan.FromSeconds(15);
        var deadline = DateTime.UtcNow + limit;

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            PumpDispatcher(TimeSpan.FromMilliseconds(50));
        }

        var actual = describeActualState is null ? string.Empty : $" 实际状态：{describeActualState()}";

        throw new TimeoutException($"等待「{description}」超时（{limit.TotalSeconds:F1} 秒）。{actual}");
    }

    // ================================================================
    // 交互
    // ================================================================

    /// <summary>
    /// 「点一下」一个按钮。
    ///
    /// ============================================================
    /// 【为什么用 RaiseEvent 而不是自动化对等体】
    /// ============================================================
    /// <c>ButtonAutomationPeer</c> 的 Invoke 会 <c>Dispatcher.BeginInvoke</c>，
    /// 也就是说点击是【异步】发生的 —— 测试里就得再套一层等待，
    /// 而且失败时很难说清到底是「没点上」还是「还没轮到」。
    ///
    /// 直接 RaiseEvent 走的是同一条路由：XAML 里的
    /// <c>Click="Xxx_Click"</c> 注册的就是 <c>ButtonBase.ClickEvent</c> 的处理器，
    /// 所以事件照样会送到生产代码里，而且是同步的，测试好推理得多。
    /// </summary>
    public static void Click(ButtonBase button)
    {
        ArgumentNullException.ThrowIfNull(button);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    /// <summary>按按钮上的文字找按钮。</summary>
    public static ButtonBase FindButtonByContent(DependencyObject root, string content)
        => FindAll<ButtonBase>(root)
               .FirstOrDefault(button => button.Content is string text && text == content)
           ?? throw new InvalidOperationException($"视觉树里找不到文字为「{content}」的按钮。");

    // ================================================================
    // 视觉树查找
    // ================================================================

    /// <summary>沿视觉树找第一个指定类型的元素。</summary>
    public static T? FindFirst<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (var child in Children(root))
        {
            if (child is T match)
            {
                return match;
            }

            var found = FindFirst<T>(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>沿视觉树收集所有指定类型的元素（按视觉树顺序）。</summary>
    public static List<T> FindAll<T>(DependencyObject root)
        where T : DependencyObject
    {
        var found = new List<T>();
        Walk(root, found);
        return found;

        static void Walk(DependencyObject node, List<T> found)
        {
            foreach (var child in Children(node))
            {
                if (child is T match)
                {
                    found.Add(match);
                }

                Walk(child, found);
            }
        }
    }

    /// <summary>
    /// 按 x:Name 找元素。
    ///
    /// x:Name 生成的字段是 internal 的，测试在另一个程序集里拿不到；
    /// 但 WPF 会把名字写进 FrameworkElement.Name，沿视觉树找一样可靠。
    /// </summary>
    public static T FindByName<T>(DependencyObject root, string name)
        where T : FrameworkElement
        => FindAll<T>(root).FirstOrDefault(element => element.Name == name)
           ?? throw new InvalidOperationException($"视觉树里找不到名为「{name}」的 {typeof(T).Name}。");

    private static IEnumerable<DependencyObject> Children(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);

        for (var index = 0; index < count; index++)
        {
            yield return VisualTreeHelper.GetChild(node, index);
        }
    }
}
