using WENSoundCleaner.App.Services;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 假的系统托盘。
///
/// ============================================================
/// 【为什么必须有一个假的】
/// ============================================================
/// 真实现（<see cref="TrayIconService"/>）会去调 Windows 的通知区域 ——
/// 那是【进程外的系统资源】：在远程会话、通知区域被组策略关掉、
/// 或者干脆没有 explorer 的环境里，它可能创建不出来。
///
/// 而「点 × 是隐藏还是退出」「双击图标窗口会不会回来」
/// 「任务跑完窗口隐藏时有没有通知」这些【真正要守住的规则】，
/// 和系统资源没有半点关系。
///
/// 所以这里换一个记录型的实现：
///   · 菜单项被点了 → 直接触发对应事件，测试可以精确控制时序；
///   · 悬停提示 / 气泡通知 → 记下来，测试可以直接断言。
///
/// 它对 <see cref="Notify"/> 的处理刻意和真实现保持一致
/// （图标不可见时不弹）—— 否则测试会验证一个现实中不成立的行为。
/// </summary>
internal sealed class FakeTrayPresenter : ITrayPresenter
{
    public bool IsVisible { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>每一次悬停提示的文字，按调用顺序。</summary>
    public List<string> Tooltips { get; } = [];

    /// <summary>每一次气泡通知。</summary>
    public List<(string Title, string Message)> Notifications { get; } = [];

    /// <summary>最近一次悬停提示。</summary>
    public string? LastTooltip => Tooltips.Count == 0 ? null : Tooltips[^1];

    public event EventHandler? ShowRequested;

    public event EventHandler? HideRequested;

    public event EventHandler? StatusRequested;

    public event EventHandler? ExitRequested;

    public void Show() => IsVisible = true;

    public void UpdateTooltip(string text)
    {
        if (Disposed)
        {
            return;
        }

        Tooltips.Add(text);
    }

    public void Notify(string title, string message)
    {
        // 和真实现一致：图标没显示出来就没有气泡可弹。
        if (Disposed || !IsVisible)
        {
            return;
        }

        Notifications.Add((title, message));
    }

    public void Dispose()
    {
        Disposed = true;
        IsVisible = false;
    }

    // ================================================================
    // 测试用来「点菜单 / 双击图标」的入口
    // ================================================================

    public void RaiseShowRequested() => ShowRequested?.Invoke(this, EventArgs.Empty);

    public void RaiseHideRequested() => HideRequested?.Invoke(this, EventArgs.Empty);

    public void RaiseStatusRequested() => StatusRequested?.Invoke(this, EventArgs.Empty);

    public void RaiseExitRequested() => ExitRequested?.Invoke(this, EventArgs.Empty);
}
