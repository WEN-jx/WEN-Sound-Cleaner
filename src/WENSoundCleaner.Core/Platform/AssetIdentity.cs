using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 身份翻译工具：把 Cleaner 的身份概念翻译成 Platform 的身份概念。
///
/// ============================================================
/// 【必须严格区分的四种身份】
/// ============================================================
///   · <b>Cleaner File ID</b>  = <c>Files.Id</c>（自增主键，随会话/重建可能变化）
///   · <b>Platform Asset ID</b> = UUIDv7（路径无关、一次生成永不改写）
///   · <b>Content ID</b>       = <c>sha256:&lt;hex&gt;</c>（【内容】身份，与实例无关）
///   · <b>Location</b>         = <c>Files.FullPath</c>（位置，**不是身份**）
///
/// ⚠️ 最容易犯的错误是「用 Content ID 当 Asset ID」。两者语义完全不同：
///    两份内容【完全一样】的音频文件 —— 例如同一个音效在库里存了两份 ——
///    Content ID 相同，但它们必须是【两个不同的资产】，各自有自己的 Asset ID。
///    Platform 的 <c>RelationshipKind.DuplicateOf</c> 就是用来表达这种关系的。
/// </summary>
public static class AssetIdentity
{
    /// <summary>
    /// 生成一个 Cleaner 侧的稳定资产身份（UUIDv7）。
    ///
    /// ⚠️ 这【不是】Platform 的 AssetId。两者的区别见
    ///    <see cref="FileAssetMapStore"/> 与 DatabaseSchema 里 FileAssetMap 的说明：
    ///      · 本方法生成的 → 存在 FileAssetMap.asset_id，本地生成、与 Platform 无关；
    ///      · Platform 生成的 → 存在 FileAssetMap.platform_asset_id，CreateAsset 之后才有。
    ///
    /// 用 Platform 契约自带的 <see cref="AssetId.New"/>（UUIDv7）而不是自己拼 GUID：
    /// 复用同一套 ID 格式，让两边「看起来一样、语义不同」的两个 ID 至少
    /// 在格式与校验上是统一的（同一套 TryParse 能同时校验它们）。
    /// 返回 canonical 字符串形式（无前缀），与两个列的存储格式一致。
    /// </summary>
    public static string NewAssetId() => AssetId.New().ToString();

    /// <summary>
    /// 判断一个字符串是不是合法的 AssetId。
    /// 接受带 <c>asset:</c> 前缀与不带的两种写法（Platform 的 TryParse 语义）。
    /// </summary>
    public static bool IsValidAssetId(string? value) => AssetId.TryParse(value, out _);

    /// <summary>
    /// 把 Cleaner 的 <c>Files.FileHash</c> 翻译成 Platform 的 Content ID 规范串。
    ///
    /// 输入：SHA-256 的 64 位十六进制（大小写均可，Cleaner 存的是小写）。
    /// 输出：<c>sha256:&lt;64位小写hex&gt;</c>；无法识别时返回 null。
    ///
    /// ⚠️ 返回 null 表示「内容身份尚未建立」，对应 Platform 的
    ///    <c>HashStatus.Pending</c> —— 与 Cleaner 的「哈希可空、可增量补算」
    ///    机制天然对齐（<c>CountFilesNeedingHash</c> / <c>SetFileHash</c>）。
    ///
    /// ⚠️ 这里【不抛异常】。Cleaner 的 FileHash 来自用户磁盘上的历史数据，
    ///    遇到一条脏数据不应该让整批对账中断 —— 返回 null 让它走 Pending 分支。
    /// </summary>
    public static string? ToContentId(string? fileHash)
    {
        if (string.IsNullOrWhiteSpace(fileHash))
        {
            return null;
        }

        var hash = fileHash.Trim().ToLowerInvariant();

        if (hash.Length != 64)
        {
            return null;
        }

        foreach (var c in hash)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return null;
            }
        }

        // 到这里格式已确认合法，FromHash 不会再抛。
        return ContentId.FromHash(hash).ToPrefixedString();
    }

    /// <summary>
    /// 判断一个字符串是不是合法的 Content ID（<c>sha256:&lt;hex&gt;</c>）。
    /// </summary>
    public static bool IsValidContentId(string? value) => ContentId.TryParse(value, out _);

    /// <summary>
    /// 把 Cleaner 的 <c>Libraries.Id</c> 翻译成 Platform 的库引用 ID。
    ///
    /// 用 <c>cleaner-lib-{Id}</c> 这种带来源前缀的形式，而不是裸数字：
    /// Platform 上可能同时存在多个应用的库引用，裸数字会撞车
    /// （Cleaner 的「库 1」和 Library 的「库 1」是两回事）。
    /// </summary>
    public static string ToLibraryRefId(long libraryId) => $"cleaner-lib-{libraryId}";
}
