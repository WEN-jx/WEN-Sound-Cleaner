namespace WENSoundCleaner.Core;

/// <summary>
/// 应用的基本信息。放在 Core 类库中，用于验证 App 层对 Core 的引用是否正常。
/// </summary>
public static class AppInfo
{
    /// <summary>应用名称。</summary>
    public const string Name = "WEN Sound Cleaner";

    /// <summary>
    /// 当前版本号。
    ///
    /// ⚠️ 它与 App 项目的 <c>&lt;Version&gt;</c>（写入 exe 的版本资源）是【两个地方】。
    ///    改版本号时必须一起改，否则状态栏显示 1.0.0、文件属性里却是别的数字。
    ///    之所以不把 exe 版本读出来显示：那样在单元测试（没有 exe 资源）里会取到空值。
    /// </summary>
    public const string Version = "1.0.1";

    /// <summary>当前发布阶段说明。</summary>
    public const string Stage = "V1 正式版";

    /// <summary>
    /// 已完成、但【不占用 Stage 编号】的增强功能。
    ///
    /// 系统托盘 + 任务进度保护最初被写成「Stage 9」，后来音效包功能
    /// 正式占用了 Stage 9，于是把它改成非编号功能 ——
    /// 两个不同的功能顶着同一个编号，以后翻报告和翻提交历史都会打架。
    /// </summary>
    public const string TrayFeature = "系统托盘与任务进度保护（关闭窗口不退出程序，任务进度可恢复）";
}
