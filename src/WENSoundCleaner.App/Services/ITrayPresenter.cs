namespace WENSoundCleaner.App.Services;

/// <summary>
/// 系统托盘的抽象。
///
/// ============================================================
/// 【为什么要有这个接口】
/// ============================================================
/// 真正实现（<see cref="TrayIconService"/>）会去调 Windows 的通知区域，
/// 那是【进程外的系统资源】：在测试机、远程会话、或者干脆没有通知区域的环境里，
/// 它可能创建不出来。
///
/// 而「点 × 是隐藏还是退出」「托盘菜单点了之后干什么」这些
/// 【真正需要被测试守住的规则】，和系统资源没有半点关系。
/// 所以把它们和系统资源隔开：
///   · 界面只认识这个接口；
///   · 测试注入一个假的，就能完整走一遍「关闭 → 隐藏 → 从托盘恢复 → 退出」的流程；
///   · 真实现只负责「把 Windows 的托盘接上来」这一件事。
///
/// 这样也符合本项目的分工：Core 不知道界面，界面不知道系统外壳。
/// </summary>
public interface ITrayPresenter : IDisposable
{
    /// <summary>托盘图标当前是否真的存在。</summary>
    bool IsVisible { get; }

    /// <summary>创建并显示托盘图标。</summary>
    void Show();

    /// <summary>更新悬停提示文字。超长时由实现负责裁剪（系统对长度有硬限制）。</summary>
    void UpdateTooltip(string text);

    /// <summary>弹一个气泡通知。同一个任务只应该调用一次。</summary>
    void Notify(string title, string message);

    /// <summary>用户要求显示主界面（双击图标，或菜单里的「显示主界面」）。</summary>
    event EventHandler? ShowRequested;

    /// <summary>用户要求隐藏主界面（菜单里的「隐藏主界面」）。</summary>
    event EventHandler? HideRequested;

    /// <summary>用户点了「当前任务状态」。</summary>
    event EventHandler? StatusRequested;

    /// <summary>用户点了「退出软件」。这是【唯一】一条真正结束程序的路径。</summary>
    event EventHandler? ExitRequested;
}
