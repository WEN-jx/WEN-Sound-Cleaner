using WENSoundCleaner.Core;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 冒烟测试：确认测试项目能引用到 Core 类库。
/// 真正的业务测试从 Stage 2 开始补充。
/// </summary>
public class SmokeTests
{
    [Fact]
    public void AppInfo_ShouldExposeNameAndVersion()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppInfo.Name));
        Assert.False(string.IsNullOrWhiteSpace(AppInfo.Version));
    }
}
