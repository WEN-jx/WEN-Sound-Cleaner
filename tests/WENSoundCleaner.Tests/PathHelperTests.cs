using WENSoundCleaner.Core;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 路径规范化与嵌套判断测试。
/// 这里全部是纯字符串运算，不会访问磁盘。
/// </summary>
public class PathHelperTests
{
    [Fact]
    public void Normalize_RemovesTrailingSeparator()
    {
        Assert.Equal(@"E:\SFX", PathHelper.Normalize(@"E:\SFX\"));
        Assert.Equal(@"E:\SFX", PathHelper.Normalize(@"E:\SFX"));
        Assert.Equal(@"E:\SFX", PathHelper.Normalize(@"E:\SFX/"));
        Assert.Equal(@"E:\SFX", PathHelper.Normalize(@"E:\SFX\\\"));
    }

    [Fact]
    public void Normalize_KeepsDriveRoot()
    {
        Assert.Equal(@"E:\", PathHelper.Normalize(@"E:\"));
        Assert.Equal(@"E:\", PathHelper.Normalize(@"E:/"));
    }

    [Fact]
    public void Normalize_ResolvesDotSegments()
    {
        Assert.Equal(@"E:\SFX2", PathHelper.Normalize(@"E:\SFX\..\SFX2"));
        Assert.Equal(@"E:\SFX", PathHelper.Normalize(@"E:\SFX\."));
    }

    [Fact]
    public void AreSame_IgnoresCaseAndTrailingSeparator()
    {
        Assert.True(PathHelper.AreSame(@"E:\SFX", @"e:\sfx"));
        Assert.True(PathHelper.AreSame(@"E:\SFX", @"E:\SFX\"));
        Assert.False(PathHelper.AreSame(@"E:\SFX", @"E:\SFX2"));
    }

    [Fact]
    public void IsSameOrDescendantOf_TrueForRealChild()
    {
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX\Guns", @"E:\SFX"));
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX\Guns\Sub", @"E:\SFX"));
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX\Guns", @"E:\SFX\"));
        Assert.True(PathHelper.IsSameOrDescendantOf(@"e:\sfx\guns", @"E:\SFX"));
    }

    [Fact]
    public void IsSameOrDescendantOf_TrueForItself()
    {
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX", @"E:\SFX"));
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX\", @"e:\sfx"));
    }

    /// <summary>
    /// 这是最关键的一条：E:\SFX2 以 "E:\SFX" 开头，
    /// 但它不是 E:\SFX 的子目录，绝对不能误判。
    /// </summary>
    [Fact]
    public void IsSameOrDescendantOf_FalseForSharedPrefixButNotChild()
    {
        Assert.False(PathHelper.IsSameOrDescendantOf(@"E:\SFX2", @"E:\SFX"));
        Assert.False(PathHelper.IsSameOrDescendantOf(@"E:\SFX-old", @"E:\SFX"));
        Assert.False(PathHelper.IsSameOrDescendantOf(@"E:\SFX_backup", @"E:\SFX"));
        Assert.False(PathHelper.IsSameOrDescendantOf(@"E:\SFXGuns", @"E:\SFX"));
    }

    [Fact]
    public void IsSameOrDescendantOf_FalseForUnrelatedPaths()
    {
        Assert.False(PathHelper.IsSameOrDescendantOf(@"E:\SFX", @"E:\Music"));
        Assert.False(PathHelper.IsSameOrDescendantOf(@"D:\SFX", @"E:\SFX"));
    }

    [Fact]
    public void IsSameOrDescendantOf_HandlesDriveRoot()
    {
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX", @"E:\"));
        Assert.True(PathHelper.IsSameOrDescendantOf(@"E:\SFX\Guns", @"E:\"));
        Assert.False(PathHelper.IsSameOrDescendantOf(@"D:\SFX", @"E:\"));
    }

    [Fact]
    public void AreNested_WorksInBothDirections()
    {
        Assert.True(PathHelper.AreNested(@"E:\SFX", @"E:\SFX\Guns"));
        Assert.True(PathHelper.AreNested(@"E:\SFX\Guns", @"E:\SFX"));
        Assert.True(PathHelper.AreNested(@"E:\SFX", @"E:\SFX"));

        Assert.False(PathHelper.AreNested(@"E:\SFX", @"E:\SFX2"));
        Assert.False(PathHelper.AreNested(@"E:\SFX", @"E:\Music"));
    }

    [Fact]
    public void Normalize_ThrowsOnEmptyInput()
    {
        Assert.Throws<ArgumentException>(() => PathHelper.Normalize(""));
        Assert.Throws<ArgumentException>(() => PathHelper.Normalize("   "));
    }

    /// <summary>
    /// V1.6 Step 2：跨卷判断。移动能力明确拒绝跨卷，靠的就是它。
    /// </summary>
    [Fact]
    public void SameVolume_ComparesDriveRootsNotStrings()
    {
        // 同一个盘、大小写不同 ⇒ 同卷
        Assert.True(PathHelper.SameVolume(@"E:\SFX\a.wav", @"e:\Other\b.wav"));
        Assert.True(PathHelper.SameVolume(@"E:\SFX\a.wav", @"E:\SFX\b.wav"));

        // 不同盘 ⇒ 跨卷
        Assert.False(PathHelper.SameVolume(@"E:\SFX\a.wav", @"F:\SFX\b.wav"));
        Assert.False(PathHelper.SameVolume(@"E:\SFX\a.wav", @"Q:\v16\b.wav"));

        // 带 . 和 .. 的路径先被规范化，再比卷根
        Assert.True(PathHelper.SameVolume(@"E:\SFX\..\Other\a.wav", @"E:\SFX\b.wav"));
    }

    /// <summary>
    /// ⚠️ 已知局限，写成测试是为了让它【显式】存在，而不是哪天被人当成 bug 修掉：
    /// 它认的是路径前缀（卷根字符串），不是真正的卷序列号。
    /// </summary>
    [Fact]
    public void SameVolume_ComparesVolumeRootText()
    {
        // 同一个盘的两种写法（E: 与 e:）算同卷
        Assert.True(PathHelper.SameVolume(@"E:\a.wav", @"E:\b.wav"));

        // 盘符根目录本身也是合法输入
        Assert.True(PathHelper.SameVolume(@"E:\", @"E:\SFX\a.wav"));
    }
}
