namespace WENSoundCleaner.Core;

/// <summary>
/// 文件路径工具。
///
/// Windows 上的路径比较很容易踩坑，本类集中处理三件事：
///   1. 规范化：转成绝对路径、解析 . 和 ..、去掉末尾多余的目录分隔符；
///   2. 忽略大小写比较：NTFS 默认不区分大小写，E:\SFX 和 e:\sfx 是同一个目录；
///   3. 按【目录层级】判断父子关系，而不是简单字符串前缀，
///      因此 E:\SFX2 不会被误判成 E:\SFX 的子目录。
/// </summary>
public static class PathHelper
{
    /// <summary>
    /// 规范化路径：转成绝对路径、解析 . 和 ..、去掉末尾多余的目录分隔符。
    /// 不会改变路径中字母的大小写。
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("路径不能为空。", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);

        // 盘符根目录（例如 E:\）本身就以分隔符结尾，不能把它也剪掉，
        // 否则 E:\ 会变成 E:，语义就从「E 盘根目录」变成了「E 盘的当前目录」。
        if (!string.IsNullOrEmpty(root) && fullPath.Length > root.Length)
        {
            fullPath = fullPath.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        }

        return fullPath;
    }

    /// <summary>判断两个路径是否指向同一个位置（忽略大小写）。</summary>
    public static bool AreSame(string pathA, string pathB)
    {
        return string.Equals(
            Normalize(pathA),
            Normalize(pathB),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断 <paramref name="child"/> 是否是 <paramref name="parent"/> 本身或它的子目录。
    ///
    /// 关键点：比较的是目录层级，不是字符串前缀。
    /// 例如 E:\SFX2 虽然以 "E:\SFX" 开头，但它不是 E:\SFX 的子目录，本方法返回 false。
    /// </summary>
    public static bool IsSameOrDescendantOf(string child, string parent)
    {
        var childPath = Normalize(child);
        var parentPath = Normalize(parent);

        if (string.Equals(childPath, parentPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!childPath.StartsWith(parentPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // parent 是盘符根目录（例如 E:\）时，同一盘上的任何路径都是它的子路径
        if (EndsWithSeparator(parentPath))
        {
            return true;
        }

        // 其余情况：parent 后面必须紧跟一个目录分隔符，才算真正的子目录。
        // E:\SFX  vs  E:\SFX2   → 下一个字符是 '2'，不是分隔符 → 不是子目录
        // E:\SFX  vs  E:\SFX\G  → 下一个字符是 '\' → 是子目录
        return IsSeparator(childPath[parentPath.Length]);
    }

    /// <summary>判断两个路径是否存在父子关系（任意方向，含完全相同）。</summary>
    public static bool AreNested(string pathA, string pathB)
    {
        return IsSameOrDescendantOf(pathA, pathB)
            || IsSameOrDescendantOf(pathB, pathA);
    }

    /// <summary>
    /// 判断两个路径是否在【同一个卷】上。
    ///
    /// ============================================================
    /// 【为什么需要它】
    /// ============================================================
    /// <c>File.Move</c> 只在同一个卷上是「改名」——原子、瞬间、不需要两倍空间。
    /// 一旦跨卷，它底层退化成「复制一份再删掉原件」，于是：
    ///   · 需要两倍空间，空间不够时会中途失败，留下【半份文件】；
    ///   · 不再是原子操作，断电/取消会留下一个「源和目标都在」的中间态；
    ///   · 进度不可知，几十 GB 的文件会把界面卡死。
    /// 所以 V1.6 的移动能力【明确拒绝跨卷】（需求 §七），
    /// 而拒绝的第一步就是能判出「跨没跨卷」。
    ///
    /// ============================================================
    /// 【判据是「卷根」而不是「盘符字母」】
    /// ============================================================
    /// 用 <see cref="Path.GetPathRoot(string)"/> 取卷根再忽略大小写比较：
    ///   E:\SFX\a.wav  vs  e:\SFX\b.wav   → 都是 "E:\"    → 同卷
    ///   E:\SFX\a.wav  vs  F:\SFX\b.wav   → "E:\" / "F:\" → 跨卷
    /// 对 UNC 路径它给出 <c>\\server\share</c>，同样是「同一台机器的同一个共享」才算同卷。
    ///
    /// ⚠️ 已知局限（写在这里，免得以后有人以为它更聪明）：
    /// 它认的是【路径前缀】，不是真正的卷序列号。所以
    ///   · 挂在同一个卷不同挂载点的两个路径，会被判成【跨卷】（假阴性，偏保守）；
    ///   · 通过 subst / 符号链接绕出来的同一块盘，会被判成【同卷】（假阳性）。
    /// 本项目所有音频库都是普通盘符路径，这两种情况都不会出现；
    /// 真出现了也只是「本该能搬的说不搬」，不会造成数据损坏。
    /// </summary>
    /// <param name="pathA">第一个路径。</param>
    /// <param name="pathB">第二个路径。</param>
    public static bool SameVolume(string pathA, string pathB)
    {
        var rootA = Path.GetPathRoot(Normalize(pathA));
        var rootB = Path.GetPathRoot(Normalize(pathB));

        if (string.IsNullOrEmpty(rootA) || string.IsNullOrEmpty(rootB))
        {
            // 取不到卷根（相对路径在 Normalize 里已经被转成绝对路径，
            // 所以这里只有极端异常情况）⇒ 一律当作【不同卷】，宁可拒绝。
            return false;
        }

        return string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判断字符是否是目录分隔符（同时接受 \ 和 /）。</summary>
    public static bool IsSeparator(char value)
    {
        return value == Path.DirectorySeparatorChar
            || value == Path.AltDirectorySeparatorChar;
    }

    /// <summary>
    /// 把路径规范化成「目录前缀」：保证末尾【一定】有一个目录分隔符。
    ///
    /// 用途是「只匹配这个目录【里面】的东西」：
    ///   E:\SFX      → E:\SFX\
    ///   E:\SFX\     → E:\SFX\
    ///   E:\         → E:\      （盘符根目录本来就以分隔符结尾）
    ///
    /// ⚠️ 关键点：末尾的分隔符不能省。
    /// 少了它，"E:\SFX" 这个前缀会把 "E:\SFX2\a.wav" 也匹配进来 ——
    /// 那等于把隔壁目录的文件算进了这个包，而后续动作是【删文件夹】。
    /// </summary>
    public static string NormalizeDirectoryPrefix(string path)
    {
        var normalized = Normalize(path);

        return EndsWithSeparator(normalized)
            ? normalized
            : normalized + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// 取路径的最后一段（目录名 / 文件名）。只用于显示。
    ///
    /// 路径本身不合法时【不抛异常】，原样返回 —— 一个显示用的名字
    /// 不该把整个列表查询炸掉。
    /// </summary>
    public static string LastSegment(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path ?? string.Empty;
        }

        try
        {
            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 盘符根目录剪完会变成 "E:"，要原样还回去。
            if (trimmed.Length == 2 && trimmed[1] == ':')
            {
                return path;
            }

            var index = trimmed.LastIndexOfAny(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);

            return index >= 0 ? trimmed[(index + 1)..] : trimmed;
        }
        catch (Exception)
        {
            return path;
        }
    }

    /// <summary>
    /// 把「包根目录 + 包内相对路径」拼成完整路径。
    ///
    /// ⚠️ 只做拼接，【不做任何规范化】，也不校验结果是否还在包内 ——
    /// 需要判断「这个路径是不是跑到包外面去了」的调用方自己用
    /// <see cref="IsSameOrDescendantOf"/> 再查一次。
    ///
    /// 之所以要单独一个方法：相对路径来自数据库里的 FullPath 切片，
    /// 分隔符是 <c>\</c>，而 <c>Path.Combine</c> 在不同平台上不一样。
    /// 合并、打开文件夹、复制到对方这几处都要拼同一个东西，
    /// 各写一遍迟早会有一处把分隔符搞错。
    /// </summary>
    public static string CombineRelative(string directory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return directory;
        }

        return Path.Combine(directory, relativePath);
    }

    private static bool EndsWithSeparator(string path)
    {
        return path.Length > 0 && IsSeparator(path[^1]);
    }
}
