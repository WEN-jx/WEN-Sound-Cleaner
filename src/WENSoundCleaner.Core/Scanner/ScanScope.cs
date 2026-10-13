namespace WENSoundCleaner.Core.Scanner;

/// <summary>
/// 一次扫描的【范围】——「这次到底扫了哪些目录」。
///
/// ============================================================
/// 【为什么需要它】
/// ============================================================
/// V1.5 的扫描只会做一件事：从 <c>Library.RootPath</c> 出发遍历整棵树。
/// V1.6 要在「用户处理完一个文件 / 一个音效包之后」只更新那几个目录，
/// 而不是把 53 万个文件重新走一遍 —— 所以扫描必须先能接受一个范围。
///
/// 但「范围」不能只是一个字符串：它必须经过校验，否则一个写错的路径
/// 就可能让程序去扫别的音频库、或者把 <c>..</c> 拼出来的路径当成合法范围。
/// 这个类型就是那道校验，也是「这次是不是整库扫描」的唯一判据。
///
/// ============================================================
/// 【不变量】
/// ============================================================
///   · <see cref="Roots"/> 里的路径一定是【规范化过的绝对路径】；
///   · 每一个都一定位于音频库根目录【之内】（含根目录自己）；
///   · 大小写不同的重复项已经被去掉；
///   · <see cref="IsFullLibrary"/> 为真 ⟺ 这次的范围覆盖了整个音频库。
///
/// 校验失败时 <see cref="IsValid"/> 为 false，并且带着
/// <see cref="InvalidRoot"/> 和 <see cref="ErrorMessage"/> —— 调用方要做的
/// 是【拒绝这次扫描并如实告诉用户】，绝不是把路径悄悄修正成别的。
/// </summary>
public sealed class ScanScope
{
    private static readonly string[] NoRoots = [];

    private ScanScope(
        bool isValid,
        IReadOnlyList<string> roots,
        bool isFullLibrary,
        string? invalidRoot,
        string? errorMessage)
    {
        IsValid = isValid;
        Roots = roots;
        IsFullLibrary = isFullLibrary;
        InvalidRoot = invalidRoot;
        ErrorMessage = errorMessage;
    }

    /// <summary>范围是否合法。为 false 时调用方必须拒绝扫描。</summary>
    public bool IsValid { get; }

    /// <summary>规范化之后的扫描起点（绝对路径，全部位于音频库内）。</summary>
    public IReadOnlyList<string> Roots { get; }

    /// <summary>
    /// 这次扫描是否覆盖了整个音频库。
    ///
    /// ⚠️ 它决定收尾时允许执行哪种「缺失文件标记」：
    ///   整库扫描 → 允许库级标记（还要再满足「零错误」这个条件）；
    ///   局部扫描 → 只允许【范围限定】的标记，绝不能碰范围外的记录。
    /// 详见 <c>AudioScanService</c> 里收尾那一段的长注释。
    /// </summary>
    public bool IsFullLibrary { get; }

    /// <summary>被拒绝的那个路径（校验失败时才有值）。</summary>
    public string? InvalidRoot { get; }

    /// <summary>给用户看的拒绝原因（校验失败时才有值）。</summary>
    public string? ErrorMessage { get; }

    /// <summary>整库范围。</summary>
    public static ScanScope ForFullLibrary(string libraryRootPath)
    {
        var normalized = PathHelper.Normalize(libraryRootPath);
        return new ScanScope(true, [normalized], isFullLibrary: true, null, null);
    }

    /// <summary>
    /// 解析请求里的范围。
    ///
    /// <paramref name="requestedRoots"/> 为 null 或空 ⇒ 整库扫描，
    /// 这是 V1.5 一直以来的行为，必须逐字节保持兼容。
    /// </summary>
    public static ScanScope Resolve(IReadOnlyList<string>? requestedRoots, string libraryRootPath)
    {
        if (requestedRoots is null || requestedRoots.Count == 0)
        {
            return ForFullLibrary(libraryRootPath);
        }

        string libraryRoot;

        try
        {
            libraryRoot = PathHelper.Normalize(libraryRootPath);
        }
        catch (Exception exception)
        {
            return Invalid(libraryRootPath, $"音频库根目录不是有效路径：{exception.Message}");
        }

        var roots = new List<string>(requestedRoots.Count);

        foreach (var requested in requestedRoots)
        {
            if (string.IsNullOrWhiteSpace(requested))
            {
                return Invalid(requested ?? string.Empty, "扫描范围里有空白路径，已拒绝扫描。");
            }

            string normalized;

            try
            {
                // Normalize 会解析 . 和 ..、转成绝对路径。
                // 所以 "H:\Library\A\..\B" 会被正确还原成 "H:\Library\B"，
                // 而不是带着 ".." 去做后面的包含判断。
                normalized = PathHelper.Normalize(requested);
            }
            catch (Exception exception)
            {
                return Invalid(requested, $"扫描范围不是有效路径（{requested}）：{exception.Message}");
            }

            // ⚠️ 用 IsSameOrDescendantOf 而不是 StartsWith：
            // 它比较的是【目录层级】，所以 H:\Library\AB 不会被当成
            // H:\Library\A 的子目录（字符串前缀会把这两者混为一谈）。
            if (!PathHelper.IsSameOrDescendantOf(normalized, libraryRoot))
            {
                return Invalid(
                    normalized,
                    $"扫描范围（{normalized}）不在音频库根目录（{libraryRoot}）之内，已拒绝扫描。");
            }

            // 大小写不同的同一个目录只保留一份
            if (!roots.Any(existing => PathHelper.AreSame(existing, normalized)))
            {
                roots.Add(normalized);
            }
        }

        if (roots.Count == 0)
        {
            return ForFullLibrary(libraryRoot);
        }

        // 只要有一个起点就是音频库根目录，这次的范围就已经覆盖了整个库。
        var isFullLibrary = roots.Any(root => PathHelper.AreSame(root, libraryRoot));

        return new ScanScope(true, roots, isFullLibrary, null, null);
    }

    private static ScanScope Invalid(string invalidRoot, string message) =>
        new(false, NoRoots, isFullLibrary: false, invalidRoot, message);
}
