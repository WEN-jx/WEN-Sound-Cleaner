namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 撤销计划里【一个文件】的状态。
///
/// ============================================================
/// 【为什么必须是显式状态，而不是一个 bool CanRestore】
/// ============================================================
/// 「不能恢复」有四种完全不同的原因，对用户来说要做的事也完全不同：
///
///   · 回收站里找不到了        → 可能被清空过，这个文件拿不回来了
///   · 原位置已经有同名文件    → 大概率是用户自己恢复过；也可能是另一个文件占了位
///   · 回收站里的数据对不上    → 条目损坏，或者时间/大小和记录的不是同一个
///   · 路径/记录本身不合法     → 网络位置、记录已删、大小缺失
///
/// 压成一个 false 的话，界面上只能写一句「无法恢复」，
/// 用户既不知道发生了什么，也不知道该不该去回收站里看一眼。
///
/// 只有 <see cref="Ready"/> 会被真正执行 —— 其余四种一律【不碰磁盘】。
/// </summary>
public enum RestorePlanItemState
{
    /// <summary>一切就绪，可以恢复。</summary>
    Ready = 0,

    /// <summary>回收站里找不到对应的条目（$I 或 $R 不在）。</summary>
    MissingFromRecycleBin,

    /// <summary>原来的位置已经有一个文件了。绝不覆盖，直接跳过。</summary>
    DestinationExists,

    /// <summary>找到了回收站条目，但元数据和数据库记录对不上。</summary>
    Mismatch,

    /// <summary>路径或记录本身不合法（不是绝对路径、网络位置、记录已删、大小缺失等）。</summary>
    Invalid,
}

/// <summary>把状态翻译成给用户看的一句话。</summary>
public static class RestorePlanItemStates
{
    /// <summary>中文说明。</summary>
    public static string Describe(RestorePlanItemState state) => state switch
    {
        RestorePlanItemState.Ready => "可以恢复",
        RestorePlanItemState.MissingFromRecycleBin => "回收站里已经找不到",
        RestorePlanItemState.DestinationExists => "原位置已经有同名文件",
        RestorePlanItemState.Mismatch => "回收站里的数据对不上",
        RestorePlanItemState.Invalid => "无法恢复",
        _ => "未知状态",
    };

    /// <summary>除了 <see cref="RestorePlanItemState.Ready"/> 以外的状态都【不会】被执行。</summary>
    public static bool IsActionable(RestorePlanItemState state) => state == RestorePlanItemState.Ready;
}
