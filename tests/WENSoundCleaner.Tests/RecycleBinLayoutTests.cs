using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// <see cref="RecycleBinLayout"/> 的测试。
///
/// 这一层只做路径拼接，所以可以纯逻辑测：
/// 不需要任何真实回收站，也不会碰磁盘。
///
/// 最要紧的两条是「卷必须从路径推出来」和「UNC 必须被判为不支持」——
/// 前者保证只有 E: 盘的机器也能用，后者保证我们不会在一个没有回收站的
/// 网络位置上尝试「恢复」。
/// </summary>
public sealed class RecycleBinLayoutTests
{
    private const string Sid = "S-1-5-21-2639584568-3529496401-3291523829-1034";

    // ================================================================
    // 卷 → 回收站目录
    // ================================================================

    [Theory]
    [InlineData(@"E:\SFX\kick.wav", @"E:\")]
    [InlineData(@"C:\Users\W E N\Music\snare.wav", @"C:\")]
    [InlineData(@"D:\a\b\c\deep.wav", @"D:\")]
    public void TryGetRecycleBinFolder_UsesTheVolumeOfTheOriginalPath(string originalPath, string expectedRoot)
    {
        var layout = new RecycleBinLayout(Sid);

        Assert.Equal(expectedRoot, RecycleBinLayout.TryGetVolumeRoot(originalPath));
        Assert.Equal(
            Path.Combine(expectedRoot, "$Recycle.Bin", Sid),
            layout.TryGetRecycleBinFolder(originalPath));
    }

    [Fact]
    public void TryGetRecycleBinFolder_NeverHardCodesTheSystemDrive()
    {
        var layout = new RecycleBinLayout(Sid);

        var folder = layout.TryGetRecycleBinFolder(@"E:\SFX\kick.wav");

        // 从 E: 删掉的文件进 E:\$Recycle.Bin，不是 C:\$Recycle.Bin。
        Assert.StartsWith(@"E:\", folder, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\", folder, StringComparison.Ordinal);
    }

    [Fact]
    public void TryGetRecycleBinFolder_ContainsTheCurrentUserSidNotAHardCodedOne()
    {
        const string otherSid = "S-1-5-21-1111111111-2222222222-3333333333-4444";
        var layout = new RecycleBinLayout(otherSid);

        var folder = layout.TryGetRecycleBinFolder(@"E:\SFX\kick.wav");

        Assert.Contains(otherSid, folder, StringComparison.Ordinal);
        Assert.DoesNotContain(Sid, folder, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"")]
    [InlineData("   ")]
    [InlineData(@"SFX\kick.wav")]
    [InlineData(@"kick.wav")]
    public void TryGetRecycleBinFolder_ReturnsNullForNonAbsolutePaths(string originalPath)
    {
        var layout = new RecycleBinLayout(Sid);

        Assert.Null(layout.TryGetRecycleBinFolder(originalPath));
    }

    [Theory]
    [InlineData(@"\\server\share\SFX\kick.wav")]
    [InlineData(@"\\?\E:\SFX\kick.wav")]
    public void TryGetRecycleBinFolder_ReturnsNullForNetworkPaths(string originalPath)
    {
        var layout = new RecycleBinLayout(Sid);

        // 网络位置没有回收站：在那里「恢复」是没有意义的事情。
        Assert.Null(RecycleBinLayout.TryGetVolumeRoot(originalPath));
        Assert.Null(layout.TryGetRecycleBinFolder(originalPath));
    }

    // ================================================================
    // $I → $R 的配对规则
    // ================================================================

    [Theory]
    [InlineData("$IC78RVT.wav", "$RC78RVT.wav")]
    [InlineData("$I6QRIN2.wav", "$R6QRIN2.wav")]
    [InlineData("$ILAJ6ZP", "$RLAJ6ZP")]
    [InlineData("$I3VCRBV.db-journal", "$R3VCRBV.db-journal")]
    public void TryToDataFileName_ReplacesOnlyTheFirstTwoCharacters(string metadataFileName, string expected)
    {
        Assert.Equal(expected, RecycleBinLayout.TryToDataFileName(metadataFileName));
    }

    [Theory]
    [InlineData("$I")]
    [InlineData("not-an-I-file.wav")]
    [InlineData("$RABCDEF.wav")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryToDataFileName_ReturnsNullForAnythingThatIsNotMetadata(string metadataFileName)
    {
        Assert.Null(RecycleBinLayout.TryToDataFileName(metadataFileName));
    }

    [Fact]
    public void TryToDataPath_StaysInTheSameFolder()
    {
        var metadataPath = Path.Combine(@"E:\$Recycle.Bin", Sid, "$IC78RVT.wav");

        Assert.Equal(
            Path.Combine(@"E:\$Recycle.Bin", Sid, "$RC78RVT.wav"),
            RecycleBinLayout.TryToDataPath(metadataPath));
    }

    [Fact]
    public void TryToDataPath_ReturnsNullWhenTheNameCannotBePaired()
    {
        Assert.Null(RecycleBinLayout.TryToDataPath(Path.Combine(@"E:\$Recycle.Bin", Sid, "junk.wav")));
        Assert.Null(RecycleBinLayout.TryToDataPath(string.Empty));
    }

    // ================================================================
    // 构造参数
    // ================================================================

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsBlankSid(string sid)
    {
        Assert.Throws<ArgumentException>(() => new RecycleBinLayout(sid));
    }

    [Theory]
    [InlineData(@"..\..\Windows")]
    [InlineData(@"S-1-5\evil")]
    [InlineData("S-1-5/evil")]
    public void Constructor_RejectsSidWithPathSeparators(string sid)
    {
        // SID 会被拼进路径。允许分隔符就等于允许调用方把路径指到别的地方。
        Assert.Throws<ArgumentException>(() => new RecycleBinLayout(sid));
    }
}
