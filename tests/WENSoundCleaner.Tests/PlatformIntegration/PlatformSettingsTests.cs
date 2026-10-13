using System.Text;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// <see cref="PlatformSettingsStore"/> 与 <see cref="PlatformSettings"/> 的行为。
///
/// ============================================================
/// 【这些测试守的是什么】
/// ============================================================
/// 施工单产品硬约束第 ③ 条：**用户未明确启用 Platform 时，不得连接真实 Host**。
/// 而「有没有明确启用」的唯一依据就是这份配置文件。所以这里守的其实是
/// 一条安全性质：**任何非预期情况都不能被读成「已启用」**。
///
/// ⚠️ 反过来说，「读不到 → 关闭」这个断言单独看是**恒真**的
///    （Enabled 本来就是 false），所以这里【必须】配一条
///    「文件里明明写着 true → 读到 true」的用例，
///    否则整组测试证明不了「Load 真的读了文件」。
/// </summary>
public sealed class PlatformSettingsTests
{
    [Fact]
    public void Load_WhenFileDoesNotExist_ReturnsDisabled()
    {
        using var directory = new TempDirectory();
        var store = new PlatformSettingsStore(Path.Combine(directory.Root, "platform-settings.json"));

        var settings = store.Load();

        Assert.False(settings.Enabled);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsEnabledTrue()
    {
        using var directory = new TempDirectory();
        var store = new PlatformSettingsStore(Path.Combine(directory.Root, "platform-settings.json"));

        Assert.True(store.Save(new PlatformSettings { Enabled = true }));

        // ⭐ 这一条才是「Load 真的读了文件」的证据。
        Assert.True(store.Load().Enabled);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsOptionalFields()
    {
        using var directory = new TempDirectory();
        var store = new PlatformSettingsStore(Path.Combine(directory.Root, "platform-settings.json"));

        Assert.True(store.Save(new PlatformSettings
        {
            Enabled = true,
            PipeName = "WEN.Audio.Platform.test",
            HostExecutablePath = @"E:\somewhere\host.exe",
        }));

        var loaded = store.Load();

        Assert.True(loaded.Enabled);
        Assert.Equal("WEN.Audio.Platform.test", loaded.PipeName);
        Assert.Equal(@"E:\somewhere\host.exe", loaded.HostExecutablePath);
    }

    [Fact]
    public void Load_WhenFileIsCorrupt_ReturnsDisabled_AndDoesNotThrow()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-settings.json");
        File.WriteAllText(path, "{ this is not valid json ", Encoding.UTF8);

        var store = new PlatformSettingsStore(path);

        var settings = store.Load();

        Assert.False(settings.Enabled);
    }

    [Fact]
    public void Load_WhenFileIsEmpty_ReturnsDisabled()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-settings.json");
        File.WriteAllText(path, string.Empty, Encoding.UTF8);

        var store = new PlatformSettingsStore(path);

        Assert.False(store.Load().Enabled);
    }

    [Fact]
    public void Load_WhenJsonHasNoEnabledField_ReturnsDisabled()
    {
        // 典型场景：以后有人手写这份文件、只写了 pipeName。
        // 「没写 enabled」必须被读成「没启用」，绝不能被读成「默认启用」。
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-settings.json");
        File.WriteAllText(path, """{ "pipeName": "WEN.Audio.Platform.v1" }""", Encoding.UTF8);

        var store = new PlatformSettingsStore(path);

        Assert.False(store.Load().Enabled);
    }

    [Fact]
    public void Save_LeavesNoTempFileBehind()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Root, "platform-settings.json");
        var store = new PlatformSettingsStore(path);

        Assert.True(store.Save(new PlatformSettings { Enabled = true }));

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void ToOptions_WhenDisabled_KeepsProtocolDefaults()
    {
        var options = PlatformSettings.Default.ToOptions();

        Assert.False(options.Enabled);

        // ⚠️ 关闭时也【必须】是「协议默认值」，不能是 null 或空串 ——
        //    否则一旦有人误用了这个 options，构造出的 SDK 配置就是坏的。
        Assert.Equal(PlatformIntegrationOptions.DefaultPipeName, options.PipeName);
        Assert.Equal(PlatformIntegrationOptions.DefaultApplicationId, options.ApplicationId);
    }

    [Fact]
    public void ToOptions_WhenEnabled_AppliesOverridesOnlyWhenPresent()
    {
        var withOverrides = new PlatformSettings
        {
            Enabled = true,
            PipeName = "custom-pipe",
            HostExecutablePath = @"E:\host.exe",
        }.ToOptions();

        Assert.True(withOverrides.Enabled);
        Assert.Equal("custom-pipe", withOverrides.PipeName);
        Assert.Equal(@"E:\host.exe", withOverrides.HostExecutablePath);

        var withoutOverrides = new PlatformSettings { Enabled = true }.ToOptions();

        Assert.True(withoutOverrides.Enabled);
        Assert.Equal(PlatformIntegrationOptions.DefaultPipeName, withoutOverrides.PipeName);
        Assert.Null(withoutOverrides.HostExecutablePath);
    }

    [Fact]
    public void ToOptions_NeverEnablesAutoStartHost()
    {
        // 「要不要起一个后台 Host 进程」绝不能由配置文件悄悄打开 ——
        // 必须由用户显式决定，而当前没有任何界面/配置项表达它，所以恒为 false。
        var options = new PlatformSettings { Enabled = true }.ToOptions();

        Assert.False(options.AutoStartHost);
        Assert.Null(options.HostExecutablePath);
    }
}
