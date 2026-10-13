namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 空文件夹清理的【根目录保护】。
///
/// ============================================================
/// 【为什么这是一个独立的小类，而不是散在各处的 if】
/// ============================================================
/// 「不许删掉根目录」是这个功能里唯一一条【出错就无法挽回】的规则：
/// 删掉 H:\Sound Library 本身，用户丢的是整个库；
/// 删掉 H:\，丢的是整块盘。
///
/// 把它写成一个可以被单独测试的纯函数，是为了让「什么算受保护」
/// 有唯一答案 —— 而不是靠三个地方各写一遍 if，然后漏掉其中一个。
///
/// ============================================================
/// 【两类受保护目录】
/// ============================================================
///   1. 扫描根目录（ScanRoot）
///      用户说「扫描 H:\Sound Library」，意思是「看看它【里面】有什么」，
///      不是「看看它自己该不该删」。
///      即使它扫完确实是空的，也不能把它自己列进待删列表。
///
///   2. 盘符根目录（DriveRoot）
///      C:\  D:\  E:\  H:\ …… 以及 UNC 的 \\server\share
///      这些永远是禁区，无论用户扫描的是什么。
///
/// ⚠️ 注意这两个检查是【分开】的：用户完全可能去扫 D:\ ，
/// 那时 ScanRoot 和 DriveRoot 是同一个东西，但即使他不扫 D:\，
/// D:\ 也依然是受保护的。
/// </summary>
public static class EmptyFolderGuard
{
    /// <summary>
    /// 这个目录能不能被列入「待清理的空文件夹」？
    /// </summary>
    /// <param name="candidatePath">候选目录。</param>
    /// <param name="scanRoot">本次扫描的根目录。</param>
    /// <returns>true 表示【受保护，不许删】。</returns>
    public static bool IsProtected(string candidatePath, string scanRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scanRoot);

        if (IsDriveRoot(candidatePath))
        {
            return true;
        }

        // 扫描根目录本身受保护 —— 用 PathHelper 的层级比较，
        // 所以 "E:\SFX2" 不会被 "E:\SFX" 误伤。
        return PathHelper.AreSame(candidatePath, scanRoot);
    }

    /// <summary>
    /// 这个路径是不是盘符根目录 / 共享根目录？
    ///
    /// 判据是「规范化之后，它正好等于自己的根」：
    ///   C:\            → 根是 C:\        → 相等 → 是根目录
    ///   \\srv\share    → 根是 \\srv\share → 相等 → 是根目录
    ///   C:\SFX         → 根是 C:\        → 不等 → 不是根目录
    /// </summary>
    public static bool IsDriveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var normalized = PathHelper.Normalize(path);
            var root = Path.GetPathRoot(normalized);

            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            return string.Equals(
                PathHelper.Normalize(root),
                normalized,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // 连规范化都做不到的路径，按「受保护」处理 ——
            // 宁可少删一个，也不要删错一个。
            return true;
        }
    }
}
