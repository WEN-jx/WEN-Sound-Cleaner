namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 一次清理请求：用户想让程序处理哪些重复组。
///
/// ============================================================
/// 【这份「选择」只活在内存里】
/// ============================================================
/// <see cref="KeepSelection"/> 就是界面 Session 里的那个
/// <c>Dictionary&lt;string, long&gt;</c>（SHA-256 → 保留文件的 Files.Id）：
///   · 不写数据库、不加表加列、不落 JSON / 配置文件 / Cache；
///   · 关掉程序就没了，崩溃后一律当成「一个都没选」；
///   · 它只是「用户本次运行的操作意图」，不是文件属性、不是永久标签。
///
/// 所以这个请求对象本身也不持久化 —— 它只是把「用户此刻选了什么」
/// 从界面递给 Core 的一次性参数。
///
/// ============================================================
/// 【组 Key 必须就是 SHA-256】
/// ============================================================
/// 一个 Hash 就是一个重复组，天然唯一且稳定，不需要在数据库里加
/// GroupId 之类的列。字典的 Key 必须是
/// <see cref="Query.DuplicateHashGroup.FileHash"/>。
/// </summary>
public sealed class CleanupRequest
{
    /// <summary>创建一个清理请求。</summary>
    /// <param name="keepSelection">
    /// 「保留」选择：Key = 重复组的 SHA-256，Value = 要保留的那一份的 Files.Id。
    /// 传空表示用户什么都没选，此时生成的计划必然为空 —— 也就什么都不会发生。
    /// </param>
    public CleanupRequest(IReadOnlyDictionary<string, long> keepSelection)
    {
        ArgumentNullException.ThrowIfNull(keepSelection);
        KeepSelection = keepSelection;
    }

    /// <summary>「保留」选择：SHA-256 → 保留文件的 Files.Id。</summary>
    public IReadOnlyDictionary<string, long> KeepSelection { get; }

    /// <summary>用户选了几组。</summary>
    public int SelectedGroupCount => KeepSelection.Count;
}
