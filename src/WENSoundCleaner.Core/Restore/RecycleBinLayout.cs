namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 回收站在磁盘上的【摆放规则】：卷 → 回收站目录 → 当前用户目录，以及 $I / $R 的配对规则。
///
/// ============================================================
/// 【为什么卷必须从路径推出来，绝不能写死】
/// ============================================================
/// 回收站是【按卷】存在的：从 E: 删掉的文件进 E:\$Recycle.Bin，
/// 从 C: 删掉的文件进 C:\$Recycle.Bin，两者互不相干。
/// 写死 <c>C:\$Recycle.Bin</c> 的程序在只有 E: 盘素材的机器上永远找不到任何东西。
///
/// 本类只做「路径拼接」这一件事，不碰文件系统、不做任何存在性判断 ——
/// 判断留给 <see cref="RestoreService"/>，这样这一层是可以纯逻辑测试的。
///
/// ============================================================
/// 【SID 绝不写死】
/// ============================================================
/// 用户目录的名字是当前登录用户的 SID（本机实测是
/// <c>S-1-5-21-2639584568-3529496401-3291523829-1034</c>，
/// 注意它【不是】常见的 -1001）。不同机器、不同账户完全不同。
///
/// 所以 SID 由外部注入：Core 不引用任何 Windows 身份 API，
/// 由界面层把 <c>WindowsIdentity.GetCurrent().User</c> 传进来。
///
/// 本阶段【只处理当前用户自己的回收站】。别人的 SID 目录连读都读不了
/// （实测：访问其它 SID 目录直接 UnauthorizedAccessException），
/// 所以「误读别人的回收站」这件事在权限层面就不成立。
/// </summary>
public sealed class RecycleBinLayout : IRecycleBinLocator
{
    /// <summary>回收站目录的名字。<c>$Recycle.Bin</c>。</summary>
    public const string RecycleBinFolderName = "$Recycle.Bin";

    /// <summary>元数据文件的前缀。<c>$I</c>。</summary>
    public const string MetadataPrefix = "$I";

    /// <summary>数据文件的前缀。<c>$R</c>。</summary>
    public const string DataPrefix = "$R";

    /// <summary>创建一个按指定用户 SID 摆放的回收站布局。</summary>
    /// <param name="currentUserSid">
    /// 当前用户的 SID，例如 <c>S-1-5-21-...-1034</c>。
    /// 由界面层提供，Core 不自己去取。
    /// </param>
    public RecycleBinLayout(string currentUserSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentUserSid);

        // SID 会被拼进路径。带上分隔符就等于允许调用方把路径指到别处去，
        // 这里直接拒绝 —— 宁可在构造时炸掉，也不要拼出一个意外的目录。
        if (currentUserSid.Contains('\\', StringComparison.Ordinal)
            || currentUserSid.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"SID 里不允许出现路径分隔符：{currentUserSid}", nameof(currentUserSid));
        }

        CurrentUserSid = currentUserSid;
    }

    /// <summary>当前用户的 SID。</summary>
    public string CurrentUserSid { get; }

    /// <summary>
    /// 算出某个卷的回收站里【当前用户】的目录，例如 <c>E:\$Recycle.Bin\S-1-5-21-...-1034</c>。
    ///
    /// 只做拼接，【不判断目录是否存在】。
    /// 传进来的不是绝对路径（相对路径、空路径、UNC 之外的怪东西）时返回 null。
    /// </summary>
    public string? TryGetRecycleBinFolder(string originalPath)
    {
        var root = TryGetVolumeRoot(originalPath);

        return root is null
            ? null
            : Path.Combine(root, RecycleBinFolderName, CurrentUserSid);
    }

    /// <summary>
    /// 取路径所在的卷根，例如 <c>E:\</c>。
    ///
    /// 不是绝对路径时返回 null；UNC（<c>\\server\share\</c>）也返回 null ——
    /// 网络位置没有回收站，本阶段明确不支持。
    /// </summary>
    public static string? TryGetVolumeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(path))
        {
            return null;
        }

        // UNC 没有回收站：\\server\share\... 的 root 是 \\server\share\
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var root = Path.GetPathRoot(path);

        return string.IsNullOrEmpty(root) ? null : root;
    }

    /// <summary>
    /// 由 $I 的文件名推出配对的 $R 文件名。
    ///
    /// 规则：两个文件除了前两个字符（<c>$I</c> / <c>$R</c>）以外【完全相同】，
    /// 包括那段随机后缀和原文件的扩展名：
    ///
    ///     $IDJP98V.wav  →  $RDJP98V.wav
    ///     $ILAJ6ZP      →  $RLAJ6ZP        （目录条目没有扩展名）
    ///
    /// 这不是猜的：本机 116,422 个真实 $I 条目全部满足这条规则，
    /// 没有任何一个例外。
    ///
    /// 【注意】$R 的名字里【没有】原始文件名。原始名字只写在 $I 的内容里。
    /// </summary>
    public static string? TryToDataFileName(string metadataFileName)
    {
        if (string.IsNullOrWhiteSpace(metadataFileName))
        {
            return null;
        }

        if (!metadataFileName.StartsWith(MetadataPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var suffix = metadataFileName[MetadataPrefix.Length..];

        return suffix.Length == 0 ? null : DataPrefix + suffix;
    }

    /// <summary>由 $I 的完整路径推出配对的 $R 完整路径（不判断是否存在）。</summary>
    public static string? TryToDataPath(string metadataPath)
    {
        if (string.IsNullOrWhiteSpace(metadataPath))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(metadataPath);

        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        var dataFileName = TryToDataFileName(Path.GetFileName(metadataPath));

        return dataFileName is null ? null : Path.Combine(directory, dataFileName);
    }
}
