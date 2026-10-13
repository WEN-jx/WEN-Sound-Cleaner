namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 目录遍历里反复要用的几个小判断。
///
/// ============================================================
/// 【为什么要单独抽出来】
/// ============================================================
/// 「这个条目是目录吗」「它是不是重解析点」「这个异常怎么跟用户解释」
/// 这三件事在空文件夹扫描和音效包删除里都要做，而且都【必须做对】：
///
///   · 判断错「是不是目录」→ 会对着一个文件递归，或者漏掉一整棵子树；
///   · 漏判重解析点 → 顺着目录联接走回祖先，扫描永远不结束，
///     或者删掉一个指向别处的联接；
///   · 异常翻译不一致 → 同一件事在界面上一处说「没权限」一处说「未知错误」，
///     用户没法判断该不该去处理。
///
/// 所以它们只有一份实现。两个功能共用同一套判断，
/// 就不会出现「扫描那边挡住了重解析点、删除那边忘了挡」这种事。
/// </summary>
internal static class FileSystemProbe
{
    /// <summary>
    /// 这个路径是不是目录？
    ///
    /// 问不出属性时返回 false（当成文件）—— 最坏的结果是少进一层，
    /// 而不是把一个读不到的东西当成目录去递归。
    /// </summary>
    public static bool IsDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 这个路径是不是重解析点（目录联接 / 符号链接）？
    ///
    /// ⚠️ 这类目录【绝对不能进去】，也不能删：
    /// 进去会顺着联接绕回祖先（无限循环）；删掉它则可能被理解成
    /// 「删掉联接指向的那个真实目录」。两种后果都是灾难。
    ///
    /// 问不出属性时返回 false，交给上层按普通条目处理 ——
    /// 上层在真正动手之前还会再确认一次。
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 把一个异常翻译成用户能看懂的一句话。
    ///
    /// 绝不把异常消息原文往界面上送 —— 那些消息里夹着路径和 HRESULT，
    /// 对用户没有意义，而且英文。这里只按类型分类。
    /// </summary>
    public static string Describe(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "没有访问权限，已跳过。",
        DirectoryNotFoundException => "目录已经不存在，已跳过。",
        PathTooLongException => "路径太长，已跳过。",
        IOException => "目录暂时不可用（可能正被别的程序占用），已跳过。",
        _ => $"读取失败（{exception.GetType().Name}），已跳过。",
    };
}
