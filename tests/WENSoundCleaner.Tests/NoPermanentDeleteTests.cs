namespace WENSoundCleaner.Tests;

/// <summary>
/// 把「本项目绝不存在永久删除这条路径」变成可执行的断言。
///
/// ============================================================
/// 【为什么值得单独测，而且必须扫源码】
/// ============================================================
/// 功能测试只能证明「我想到的那些路径没有永久删除」。
/// 但只要有人在某个分支里顺手写一句 File.Delete，测试未必覆盖得到 ——
/// 而这个功能一旦写错，用户丢的是真素材。
///
/// 所以这里换一个角度：直接读 src 下的每一行【代码】（注释不算），
/// 看有没有出现永久删除类的 API。这是一个「无论怎么改都不会漏」的检查 ——
/// 除非有人显式删掉这条测试，否则它永远为真。
///
/// 同时做正向断言：那个唯一允许的删除动作必须【是】回收站语义，
/// 而且要显式写出来（RecycleOption.SendToRecycleBin）。
/// 只禁不立的话，把实现删空也能通过。
/// </summary>
public sealed class NoPermanentDeleteTests
{
    /// <summary>
    /// 永久删除类的 API。命中任意一个就说明存在绕过回收站的路径。
    /// </summary>
    private static readonly string[] ForbiddenApis =
    [
        "File.Delete(",
        "Directory.Delete(",
        "FileInfo.Delete(",
        "DirectoryInfo.Delete(",
        "SHFileOperation",          // 老 API，标志位写错就会变成永久删除
        "MoveFileEx",               // 同上
        "RecycleOption.DeletePermanently",
    ];

    /// <summary>src 下的代码里【不许】出现任何永久删除调用。</summary>
    [Fact]
    public void SourceCode_ContainsNoPermanentDeleteApi()
    {
        var root = RepositoryRoot();
        var sourceDirectory = Path.Combine(root, "src");

        Assert.True(Directory.Exists(sourceDirectory), $"找不到源码目录：{sourceDirectory}");

        var offenders = new List<string>();

        foreach (var file in EnumerateSourceFiles(sourceDirectory))
        {
            var code = StripComments(File.ReadAllText(file));

            foreach (var api in ForbiddenApis)
            {
                if (code.Contains(api, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} → {api}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "源码里出现了永久删除类的调用：" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// 唯一那个删除动作必须是「发送到回收站」，而且必须显式声明。
    ///
    /// 光禁止是不够的 —— 如果哪天有人把实现清空，前一条测试照样绿。
    /// </summary>
    [Fact]
    public void TheOnlyDeleteCall_IsTheRecycleBinOne()
    {
        var root = RepositoryRoot();
        var implementation = Path.Combine(
            root, "src", "WENSoundCleaner.App", "Services", "WindowsRecycleBinService.cs");

        Assert.True(File.Exists(implementation), $"找不到回收站实现：{implementation}");

        var code = StripComments(File.ReadAllText(implementation));

        Assert.Contains("RecycleOption.SendToRecycleBin", code, StringComparison.Ordinal);
        Assert.Contains("UIOption.OnlyErrorDialogs", code, StringComparison.Ordinal);

        // 反过来也要确认：没有用「永久删除」那个选项
        Assert.DoesNotContain("DeletePermanently", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// Core 里【不许】出现 Windows 专有的回收站 API。
    ///
    /// 回收站实现只能待在界面层：Core 是 net10.0 的跨平台类库，
    /// 一旦它引用了 Microsoft.VisualBasic.FileIO 或 RecycleOption，
    /// 「换一个界面 / 换一个宿主」这件事就做不成了。
    /// （CoreDependencyTests 从程序集引用角度守这条，这里从源码角度再守一次。）
    /// </summary>
    [Fact]
    public void Core_ContainsNoWindowsSpecificRecycleApi()
    {
        var root = RepositoryRoot();
        var coreDirectory = Path.Combine(root, "src", "WENSoundCleaner.Core");

        string[] forbidden =
        [
            "Microsoft.VisualBasic",
            "RecycleOption.",
            "UIOption.",
            "FileSystem.Delete",
        ];

        var offenders = new List<string>();

        foreach (var file in EnumerateSourceFiles(coreDirectory))
        {
            var code = StripComments(File.ReadAllText(file));

            foreach (var api in forbidden)
            {
                if (code.Contains(api, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} → {api}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Core 里出现了 Windows 专有的回收站 API：" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    // ================================================================
    // 辅助
    //
    // 「剥注释」和「找仓库根目录」这两件事在 SourceScanner 里只有一份实现 ——
    // 它们剥错了不会报错，只会让断言悄悄失效，所以不能让每个测试各写一份。
    // ================================================================

    private static IEnumerable<string> EnumerateSourceFiles(string directory) =>
        SourceScanner.EnumerateSourceFiles(directory);

    private static string RepositoryRoot() => SourceScanner.RepositoryRoot();

    private static string StripComments(string source) => SourceScanner.StripComments(source);
}
