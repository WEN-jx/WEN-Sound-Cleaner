namespace WENSoundCleaner.Core.Files;

/// <summary>
/// 一次「把音频文件从 A 搬到 B」的请求。
///
/// ============================================================
/// 【为什么 <see cref="LibraryId"/> 是必填的】
/// ============================================================
/// 移动要回答的第一个问题是「源文件是哪一条数据库记录」。
/// 而数据库里能唯一确定一条记录的键是 <c>(LibraryId, FullPath)</c>
/// （就是 <c>UX_Files_LibraryId_FullPath</c> 那个唯一索引）。
/// 只给路径的话，同一个路径理论上可以在两个库各有一条记录 ——
/// 那时候程序只能「随便挑一条」，而挑错的后果是「旧记录标 MISSING」标到了
/// 另一个库的记录上。宁可要求调用方把它知道的事说清楚，也不要猜。
///
/// 它同时也就是需求 §六 里那个「允许的目标 Library」：
/// 目标路径必须落在【同一个】库里面。本版本不支持跨库移动 ——
/// 跨库会让「这个文件到底属于哪个库」变成一件需要重新判断的事，
/// 而 V1.6 Step 2 的目标只是把「同一个库内搬家」做扎实。
/// </summary>
/// <param name="SourceFullPath">源文件的完整路径（允许带 <c>.</c>/<c>..</c>，会被规范化）。</param>
/// <param name="TargetFullPath">目标完整路径（含文件名）。</param>
/// <param name="LibraryId">源文件所属的音频库；目标也必须在这个库里。</param>
public sealed record FileMoveRequest(
    string SourceFullPath,
    string TargetFullPath,
    long LibraryId);

/// <summary>
/// 一次移动【为什么不能做】。
///
/// 全部取值都是「在碰任何文件之前就能判出来的事」——
/// 也就是说，只要这个枚举不是 <see cref="None"/>，
/// 磁盘和数据库就【一个字节都没被改过】。
/// </summary>
public enum FileMoveBlockReason
{
    /// <summary>可以执行。</summary>
    None = 0,

    /// <summary>源路径不是有效的绝对路径。</summary>
    InvalidSourcePath,

    /// <summary>目标路径不是有效的绝对路径。</summary>
    InvalidTargetPath,

    /// <summary>目标就是源本身（同一个位置）。</summary>
    TargetIsSource,

    /// <summary>源和目标不在同一个卷上。</summary>
    CrossVolume,

    /// <summary>数据库里没有这个源文件的记录。</summary>
    SourceNotInDatabase,

    /// <summary>源文件的记录状态不是 ACTIVE。</summary>
    SourceNotActive,

    /// <summary>源文件在磁盘上不存在。</summary>
    SourceMissingOnDisk,

    /// <summary>源文件在磁盘上的大小或修改时间与数据库不一致。</summary>
    SourceChanged,

    /// <summary>目标路径不在任何已注册的音频库内。</summary>
    TargetNotInAnyLibrary,

    /// <summary>目标路径属于另一个音频库。</summary>
    TargetInDifferentLibrary,

    /// <summary>目标扩展名不是本程序支持的音频格式。</summary>
    TargetExtensionNotSupported,

    /// <summary>目标位置已经有同名文件或文件夹。</summary>
    TargetExists,
}

/// <summary>
/// 一次移动【最终是什么结局】。
///
/// ⚠️ 这四个取值是按「磁盘上到底发生了什么」分的，不是按「谁报的错」分的 ——
/// 用户真正需要知道的就是「我的文件现在在哪」。
/// </summary>
public enum FileMoveOutcomeKind
{
    /// <summary>
    /// 完全成功：文件系统移动成功 + 源/目标验证成功 + 数据库同步成功。
    /// 三者缺一不可（需求 §十一）。
    /// </summary>
    Moved = 0,

    /// <summary>
    /// 被拒绝：在碰任何东西之前就判出不能做。
    /// 磁盘和数据库都没有被改动。
    /// </summary>
    Rejected,

    /// <summary>
    /// 文件系统移动失败（或移动之后的验证不通过）。
    /// 文件【没有】到新位置；数据库没有被改动。
    /// </summary>
    Failed,

    /// <summary>
    /// 文件已经在磁盘上搬过去了，但数据库同步没能全部完成。
    /// <b>文件系统与数据库暂时不一致</b>，需要重新扫描校正。
    ///
    /// ⚠️ 走到这一步【绝不】反向把文件搬回去（需求 §十二/§十三）：
    /// 文件在磁盘上的位置是唯一的事实，程序没有资格用一次「反向移动」
    /// 去迁就自己没写成功的数据库 —— 那会制造第二次不可控的文件操作。
    /// </summary>
    MovedButNotSynced,
}

/// <summary>
/// 移动过程中给用户看的文字。
///
/// ============================================================
/// 【为什么这些句子要有名字，而不是散在各处现编】
/// ============================================================
/// 其中两句是【需求里逐字规定的】，它们必须一字不差地出现在界面上：
///   · 「源文件在操作前已经发生变化，请重新扫描后再处理。」
///   · 「当前版本不支持跨磁盘移动。」
/// 散着写迟早会有人改一处、漏一处，于是同一个原因在两处说法不一样。
/// 集中在这里，测试就能直接断言这两个常量。
/// </summary>
public static class FileMoveMessages
{
    /// <summary>需求 §五逐字规定的句子：磁盘状态和数据库对不上时拒绝移动。</summary>
    public const string SourceChanged = "源文件在操作前已经发生变化，请重新扫描后再处理。";

    /// <summary>需求 §七逐字规定的句子：不许跨卷。</summary>
    public const string CrossVolume = "当前版本不支持跨磁盘移动。";

    /// <summary>目标位置已经有东西时拒绝（本项目的第二条安全规则：绝不覆盖）。</summary>
    public const string TargetExists = "目标位置已经有同名文件或文件夹，已拒绝移动（绝不覆盖）。";

    /// <summary>给 <see cref="FileMoveBlockReason"/> 配一句给用户看的话。</summary>
    /// <param name="reason">拒绝原因。</param>
    /// <param name="detail">补充信息（例如当前状态、另一个库的名字、不支持的扩展名）。</param>
    public static string Describe(FileMoveBlockReason reason, string? detail = null) => reason switch
    {
        FileMoveBlockReason.None => "可以执行。",

        FileMoveBlockReason.InvalidSourcePath =>
            "源路径不是有效的绝对路径，已拒绝移动。",

        FileMoveBlockReason.InvalidTargetPath =>
            "目标路径不是有效的绝对路径，已拒绝移动。",

        FileMoveBlockReason.TargetIsSource =>
            "目标路径和源路径是同一个位置，已拒绝移动。",

        FileMoveBlockReason.CrossVolume =>
            CrossVolume,

        FileMoveBlockReason.SourceNotInDatabase =>
            "数据库里没有这个源文件的记录，请先扫描这个音频库。",

        FileMoveBlockReason.SourceNotActive =>
            $"源文件当前的记录状态是 {detail ?? "未知"}，不是 ACTIVE，已拒绝移动。",

        FileMoveBlockReason.SourceMissingOnDisk =>
            "源文件在磁盘上不存在，已拒绝移动。",

        FileMoveBlockReason.SourceChanged =>
            SourceChanged,

        FileMoveBlockReason.TargetNotInAnyLibrary =>
            "目标路径不在任何已注册的音频库内，已拒绝移动。",

        FileMoveBlockReason.TargetInDifferentLibrary =>
            $"目标路径属于另一个音频库（{detail ?? "未知"}），本版本只支持在同一个音频库内移动。",

        FileMoveBlockReason.TargetExtensionNotSupported =>
            $"目标文件名的扩展名（{detail ?? "未知"}）不是本程序支持的音频格式；"
            + "移动之后这个文件会从音频库里消失，因此已拒绝移动。",

        FileMoveBlockReason.TargetExists =>
            TargetExists,

        _ => "已拒绝移动。",
    };
}
