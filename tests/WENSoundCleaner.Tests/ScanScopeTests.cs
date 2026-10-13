using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 扫描范围（局部扫描的「范围」）的校验测试。
///
/// 这一层是【纯函数】，不碰磁盘、不碰数据库 —— 它只回答一个问题：
/// 「用户给的这几个路径，能不能被当成这次扫描的范围？」
///
/// 它必须能挡住的东西：
///   · 跑到音频库外面的路径（包括用 <c>..</c> 拼出去的）；
///   · 只有公共字符串前缀、其实不是子目录的路径（<c>A</c> vs <c>AB</c>）；
///   · 根本不是合法路径的字符串。
/// 并且它【绝不能】把不合法的路径「顺手修正」成别的 —— 只能拒绝。
/// </summary>
public class ScanScopeTests
{
    private const string LibraryRoot = @"E:\Library";

    // ============================================================
    // 不提供范围 = 整库扫描（V1.5 行为）
    // ============================================================

    [Fact]
    public void Resolve_Null_MeansWholeLibrary()
    {
        var scope = ScanScope.Resolve(null, LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library"], scope.Roots);
    }

    [Fact]
    public void Resolve_EmptyList_MeansWholeLibrary()
    {
        var scope = ScanScope.Resolve([], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library"], scope.Roots);
    }

    [Fact]
    public void Resolve_LibraryRootItself_IsWholeLibrary()
    {
        var scope = ScanScope.Resolve([@"E:\Library"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
    }

    [Fact]
    public void Resolve_LibraryRootWithTrailingSeparator_IsWholeLibrary()
    {
        var scope = ScanScope.Resolve([@"E:\Library\"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
    }

    [Fact]
    public void Resolve_LibraryRootInDifferentCase_IsWholeLibrary()
    {
        var scope = ScanScope.Resolve([@"e:\library"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
    }

    // ============================================================
    // 子目录 = 局部扫描
    // ============================================================

    [Fact]
    public void Resolve_Subdirectory_IsLocalScan()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.False(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library\A"], scope.Roots);
    }

    [Fact]
    public void Resolve_DeepSubdirectory_IsLocalScan()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A\B\C"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.False(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library\A\B\C"], scope.Roots);
    }

    [Fact]
    public void Resolve_MultipleSubdirectories_KeepsAllOfThem()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A", @"E:\Library\B"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.False(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library\A", @"E:\Library\B"], scope.Roots);
    }

    /// <summary>
    /// 范围里只要有一个起点就是音频库根目录，覆盖的就已经是整个库了。
    /// </summary>
    [Fact]
    public void Resolve_SubdirectoryPlusLibraryRoot_IsWholeLibrary()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A", @"E:\Library"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.True(scope.IsFullLibrary);
    }

    // ============================================================
    // Test 8：不在音频库内 → 拒绝
    // ============================================================

    [Fact]
    public void Resolve_AnotherLibrary_IsRejected()
    {
        var scope = ScanScope.Resolve([@"H:\OtherLibrary"], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.Empty(scope.Roots);
        Assert.Equal(@"H:\OtherLibrary", scope.InvalidRoot);
        Assert.NotNull(scope.ErrorMessage);
        Assert.Contains("不在音频库根目录", scope.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_AnotherDrive_IsRejected()
    {
        var scope = ScanScope.Resolve([@"D:\Library"], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.Empty(scope.Roots);
    }

    /// <summary>
    /// 范围里【混着】一个合法和一个非法路径时，整条请求都要被拒绝 ——
    /// 绝不能「合法的照扫、非法的悄悄丢掉」。
    /// </summary>
    [Fact]
    public void Resolve_OneInvalidAmongValid_RejectsTheWholeRequest()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A", @"H:\OtherLibrary"], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.Empty(scope.Roots);
        Assert.Equal(@"H:\OtherLibrary", scope.InvalidRoot);
    }

    // ============================================================
    // Test 9：公共字符串前缀 ≠ 父子关系
    // ============================================================

    /// <summary>
    /// <c>E:\Library\AB</c> 以 <c>E:\Library\A</c> 开头，但它【不是】它的子目录。
    /// 用 <c>StartsWith</c> 判断就会把隔壁目录当成自己的范围。
    /// </summary>
    [Fact]
    public void Resolve_SharedPrefixButNotAChild_IsRejected()
    {
        var scope = ScanScope.Resolve([@"E:\Library\AB"], @"E:\Library\A");

        Assert.False(scope.IsValid);
        Assert.Equal(@"E:\Library\AB", scope.InvalidRoot);
    }

    [Fact]
    public void Resolve_SiblingWithSharedPrefix_IsRejected()
    {
        var scope = ScanScope.Resolve([@"E:\Library\声音"], @"E:\Library\声");

        Assert.False(scope.IsValid);
    }

    // ============================================================
    // Test 10：.. 必须先规范化再判断
    // ============================================================

    /// <summary>
    /// <c>E:\Library\A\..\B</c> 规范化之后是 <c>E:\Library\B</c>，
    /// 仍然是库内路径 ⇒ 合法，而且范围要写成规范化后的样子。
    /// </summary>
    [Fact]
    public void Resolve_DotDotInsideLibrary_IsNormalizedAndAccepted()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A\..\B"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.False(scope.IsFullLibrary);
        Assert.Equal([@"E:\Library\B"], scope.Roots);
    }

    [Fact]
    public void Resolve_SingleDot_IsNormalized()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A\.\B"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.Equal([@"E:\Library\A\B"], scope.Roots);
    }

    /// <summary>
    /// <c>..</c> 拼到库外面去了 —— 规范化之后是 <c>E:\Other</c>，必须拒绝。
    /// </summary>
    [Fact]
    public void Resolve_DotDotEscapingLibrary_IsRejected()
    {
        var scope = ScanScope.Resolve([@"E:\Library\..\Other"], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.Equal(@"E:\Other", scope.InvalidRoot);
    }

    [Fact]
    public void Resolve_DotDotEscapingToDriveRoot_IsRejected()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A\..\..\.."], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.Equal(@"E:\", scope.InvalidRoot);
    }

    // ============================================================
    // 去重 / 非法输入
    // ============================================================

    [Fact]
    public void Resolve_SameRootInDifferentCase_IsDeduped()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A", @"e:\library\a\"], LibraryRoot);

        Assert.True(scope.IsValid);
        Assert.Single(scope.Roots);
        Assert.Equal(@"E:\Library\A", scope.Roots[0]);
    }

    [Fact]
    public void Resolve_WhitespaceEntry_IsRejected()
    {
        var scope = ScanScope.Resolve(["   "], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.NotNull(scope.ErrorMessage);
    }

    /// <summary>
    /// ⚠️ 用 NUL 字符而不是 <c>|</c>：在 .NET Core 上
    /// <c>Path.GetInvalidPathChars()</c> 返回【空数组】，<c>|</c> 这种
    /// 以前算非法的字符现在会被照单全收。真正会让
    /// <c>Path.GetFullPath</c> 抛异常的只剩内嵌的 NUL。
    /// </summary>
    [Fact]
    public void Resolve_IllegalPathCharacters_IsRejected()
    {
        var scope = ScanScope.Resolve(["E:\\Library\\bad\0name"], LibraryRoot);

        Assert.False(scope.IsValid);
        Assert.NotNull(scope.ErrorMessage);
    }

    [Fact]
    public void Resolve_IllegalLibraryRoot_IsRejected()
    {
        var scope = ScanScope.Resolve([@"E:\Library\A"], "E:\\bad\0root");

        Assert.False(scope.IsValid);
        Assert.NotNull(scope.ErrorMessage);
    }
}
