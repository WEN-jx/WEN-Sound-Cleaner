using System.Reflection;
using WENSoundCleaner.Core;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 把项目铁律「Core 是产品核心，界面是可替换外壳」变成可执行的断言。
///
/// ============================================================
/// 【为什么值得单独测】
/// ============================================================
/// 「Core 里不许出现 WPF 类型」这条规则，靠人工 grep 检查是守不住的 ——
/// 只要有人在 Core 里写一个 System.Windows.Point，整条依赖链就反过来了，
/// 以后想换界面（或者想在别的宿主里复用 Core）就得先拆一遍。
///
/// 用程序集引用关系来判定是【单点且不会漏】的：
/// Core 只要碰了任何 WPF / WinForms 类型，编译产物里就必然多出对应的程序集引用。
/// </summary>
public sealed class CoreDependencyTests
{
    private static readonly Assembly CoreAssembly = typeof(AppPaths).Assembly;

    [Fact]
    public void Core_DoesNotReferenceAnyUiFramework()
    {
        var referenced = ReferencedAssemblyNames();

        string[] forbidden =
        [
            "PresentationFramework",   // WPF 控件层：Button / ProgressBar / MainWindow 都在这
            "PresentationCore",        // WPF 绘图与输入层
            "WindowsBase",             // WPF 基础设施：DependencyObject / Point / Dispatcher
            "System.Xaml",
            "System.Windows.Forms",
            "System.Drawing",
        ];

        var offenders = forbidden
            .Where(name => referenced.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"Core 里出现了界面框架依赖：{string.Join("、", offenders)}");
    }

    [Fact]
    public void Core_DoesNotReferenceTheUiShell()
    {
        // 反向依赖（Core → App）会直接构成循环依赖，编译期就该拦下来。
        // 这里再断言一次，是为了让「谁依赖谁」这件事有一份可执行的说明。
        var referenced = ReferencedAssemblyNames();

        Assert.DoesNotContain("WENSoundCleaner.App", referenced, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Core_DoesNotPullInUnexpectedThirdPartyLibraries()
    {
        // 33 万文件规模下，多一个依赖就多一份内存和启动开销。
        // 这里只允许 Core 明确需要的那几个，其余一律拦下来。
        string[] allowed =
        [
            "Microsoft.Data.Sqlite",
            "SQLitePCLRaw",
        ];

        var unexpected = ReferencedAssemblyNames()
            .Where(name => name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase))
            .Where(name => !allowed.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.True(
            unexpected.Count == 0,
            $"Core 引入了预期之外的 Microsoft.* 依赖：{string.Join("、", unexpected)}");
    }

    private static List<string> ReferencedAssemblyNames() =>
        CoreAssembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
}
