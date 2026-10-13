namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 解析一个 $I 元数据文件可能失败的原因。
///
/// ============================================================
/// 【为什么要分得这么细】
/// ============================================================
/// $I 是【磁盘上的二进制文件】，不是我们写的，所以它可能是：
/// 被截断的、被别的工具改过的、版本对不上的、或者干脆是个同名垃圾文件。
///
/// 一个「读不出来就跳过」的实现会把所有情况压成一句话，
/// 于是「这个卷的格式我们不认识」和「这个条目刚好是空的」
/// 在界面上长得一模一样，用户没法判断到底是哪儿的问题。
///
/// 更要紧的是：解析出来的【原始路径】会直接决定文件被搬到哪里去。
/// 路径只要错一个字符，用户的文件就被搬到别的地方了。
/// 所以每一种「不可信」都必须是一个显式的、可断言的失败原因。
/// </summary>
public enum RecycleBinParseFailure
{
    /// <summary>没有失败。</summary>
    None = 0,

    /// <summary>$I 文件不存在、读不到、或者路径本身为空。</summary>
    MetadataMissing,

    /// <summary>$I 比最小结构还短，一定是被截断了。</summary>
    TooShort,

    /// <summary>版本号不是我们认识的 1 / 2。</summary>
    UnsupportedVersion,

    /// <summary>$I 的长度和「路径字符数」这个字段对不上 —— 结构自相矛盾。</summary>
    LengthMismatch,

    /// <summary>$I 的文件名不以 $I 开头，推不出配对的 $R。</summary>
    InvalidMetadataName,

    /// <summary>原始路径是空的。</summary>
    PathEmpty,

    /// <summary>原始路径中间夹了 NUL 字符。</summary>
    PathContainsNul,

    /// <summary>原始路径不是绝对路径（相对路径、只有文件名、UNC 之外的可疑形式）。</summary>
    PathNotFullyQualified,

    /// <summary>原始路径所在的卷和 $I 所在的卷不一致 —— 元数据被改过或者放错了地方。</summary>
    VolumeMismatch,

    /// <summary>记录的文件大小是负数。</summary>
    InvalidSize,

    /// <summary>记录的删除时间越界，转换不成合法时间。</summary>
    InvalidDeletedTime,
}
