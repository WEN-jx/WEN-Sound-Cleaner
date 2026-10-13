namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 系统托盘右键菜单的【定义】。
///
/// ============================================================
/// 【为什么菜单的文字放在 Core，而不是直接写在托盘实现里】
/// ============================================================
/// 需求明确规定了菜单里必须有哪些项：
///     显示主界面 / 隐藏主界面 / 当前任务状态 / 退出软件
///
/// 这四条是【功能约定】，不是「Windows 通知区域怎么画菜单」这种平台细节。
/// 把它放在 Core 里，有两个好处：
///   1. 它是纯数据，测试可以直接断言「四项一个都不少、顺序也对」，
///      不需要真的去创建一个 Windows 通知区域图标；
///   2. 真正的托盘实现（App 层）退化成「照着这张表往菜单里塞控件」，
///      想漏掉一项都难。
///
/// 这也符合本项目的分工：Core 说「要有什么」，界面说「怎么画出来」。
/// </summary>
public static class TrayMenu
{
    /// <summary>显示主界面。</summary>
    public const string ShowWindow = "显示主界面";

    /// <summary>隐藏主界面。</summary>
    public const string HideWindow = "隐藏主界面";

    /// <summary>当前任务状态。</summary>
    public const string ShowStatus = "当前任务状态";

    /// <summary>退出软件。⚠️ 全程序唯一一条真正结束进程的路径。</summary>
    public const string Exit = "退出软件";

    /// <summary>
    /// 菜单项的显示顺序。<c>null</c> 表示一条分隔线。
    ///
    /// 分隔线的位置是有讲究的：
    ///   · 「显示 / 隐藏」是一对，挨着放；
    ///   · 「当前任务状态」是只读查询，单独一段；
    ///   · 「退出软件」是唯一会结束程序的动作，必须和其它项隔开 ——
    ///     免得用户想点「当前任务状态」时手一滑把程序关了。
    /// </summary>
    public static IReadOnlyList<string?> Layout { get; } =
        [ShowWindow, HideWindow, null, ShowStatus, null, Exit];

    /// <summary>菜单里所有【可点击】项的显示文字（不含分隔线），按显示顺序。</summary>
    public static IReadOnlyList<string> ItemLabels { get; } =
        [.. Layout.Where(label => label is not null).Select(label => label!)];
}
