using System.Collections.Generic;
using System.IO;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Restore;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 6-A：生产启动接线（解决 R1「接入层运行时不可达」）。
///
/// ============================================================
/// 【这些测试守的是什么】
/// ============================================================
/// R1 的症状是：<c>AppServices.CreateWithPlatform</c> 与 <c>TryConnectAsync</c>
/// 在生产代码里**一个调用点都没有** ⇒ 即使 <c>Enabled = true</c> 也永远不连接，
/// <c>Core/Platform/</c> 整整 15 个文件是死代码。
///
/// 所以这里要证明两件事：
///   1. **配置真的能决定要不要建网关**（不然接线就是假的）；
///   2. **未启用时连网关对象都不存在**（产品硬约束 ①：默认关闭时保持原有单机行为）。
///
/// ⚠️ 全部使用临时数据目录 + 假回收站，绝不碰真实数据目录、真实库、真实管道。
/// </summary>
public sealed class PlatformStartupWiringTests
{
    private static AppServices BuildServices(TempDataRoot temp, PlatformSettings? settings)
    {
        var paths = new AppPaths(temp.Root);

        if (settings is not null)
        {
            paths.EnsureDirectoriesCreated();
            var store = new PlatformSettingsStore(paths.PlatformSettingsFile);

            if (!store.Save(settings))
            {
                throw new InvalidOperationException("写入临时 platform-settings.json 失败。");
            }
        }

        var services = AppServices.CreateFromSettings(
            paths,
            new FakeRecycleBinService(),
            new RecycleBinLayout("S-1-5-21-0-0-0-1001"));

        // 让 TempDataRoot 知道要清哪个连接池。
        temp.Database = services.Database;

        return services;
    }

    [Fact]
    public void CreateFromSettings_WithoutSettingsFile_DoesNotCreateGateway()
    {
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, settings: null);

        // ⭐ 这是「默认关闭」的硬证据：不是「连不上」，而是**根本没有这个对象**。
        Assert.Null(services.Platform);
    }

    [Fact]
    public void CreateFromSettings_WithDisabledSettings_DoesNotCreateGateway()
    {
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, new PlatformSettings { Enabled = false });

        Assert.Null(services.Platform);
    }

    [Fact]
    public void CreateFromSettings_WithEnabledSettings_CreatesGatewayButDoesNotConnect()
    {
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, new PlatformSettings { Enabled = true });

        Assert.NotNull(services.Platform);

        // ⭐ 组合根【只创建对象，不连接】—— 连接必须是启动流程后面显式的一步。
        //    这条断言把「构造服务 = 偷偷连出去」这种回退挡在门外。
        Assert.False(services.Platform!.IsConnected);
    }

    [Fact]
    public void CreateFromSettings_AlwaysExposesSettingsStore_SoUserCanEnableLater()
    {
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, settings: null);

        // 未启用时也要能拿到这个 store —— 否则用户永远没有办法把它打开。
        Assert.Equal(
            Path.Combine(temp.Root, "Database", "platform-settings.json"),
            services.PlatformSettings.FilePath);
    }

    [Fact]
    public async Task TryConnectAsync_WhenHostAbsent_ReturnsFalseWithoutThrowing()
    {
        // 产品硬约束 ④：Platform 离线 / 连接失败，不得阻塞 Cleaner 本地功能。
        // 这里用一个几乎肯定不存在的管道名，证明「连不上」是一条正常返回 false 的路径。
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, new PlatformSettings { Enabled = true });

        var options = new PlatformIntegrationOptions
        {
            Enabled = true,
            PipeName = "WEN.Audio.Platform.nonexistent-" + Guid.NewGuid().ToString("N"),
            ConnectTimeoutMs = 500,
        };

        await using var gateway = new PlatformGateway(options, services.Database);

        var connected = await gateway.TryConnectAsync();

        Assert.False(connected);
        Assert.False(gateway.IsConnected);
        Assert.Equal(ConnectionState.Unavailable, gateway.State);
    }

    [Fact]
    public async Task TryConnectAsync_WhenDisabled_ReturnsFalseAndStaysDisconnected()
    {
        using var temp = new TempDataRoot();

        var services = BuildServices(temp, settings: null);

        await using var gateway = new PlatformGateway(
            PlatformIntegrationOptions.Disabled, services.Database);

        var connected = await gateway.TryConnectAsync();

        Assert.False(connected);
        Assert.Equal(ConnectionState.Disconnected, gateway.State);
    }

    // ================================================================
    // 退出时的后台任务生命周期
    // ================================================================

    [Fact]
    public void Exit_DisposesPlatformBeforeShutdown()
    {
        var order = new List<string>();
        var platform = new RecordingAsyncDisposable(() => order.Add("platform"));

        var coordinator = new ApplicationExitCoordinator(
            tray: null,
            viewModel: null,
            shutdown: () => order.Add("shutdown"),
            platform: platform);

        coordinator.Exit();

        Assert.Equal(1, platform.DisposeCount);
        Assert.Equal(new[] { "platform", "shutdown" }, order);
    }

    [Fact]
    public void Exit_WhenPlatformDisposeThrows_StillShutsDown()
    {
        // ⚠️ 退出不能被「关不干净」拦住。网关关闭时抛异常也必须照常结束进程，
        //    否则用户点了「退出软件」却退不出去 —— 那比不干净地退出糟得多。
        var shutdownCalled = false;

        var coordinator = new ApplicationExitCoordinator(
            tray: null,
            viewModel: null,
            shutdown: () => shutdownCalled = true,
            platform: new ThrowingAsyncDisposable());

        coordinator.Exit();

        Assert.True(shutdownCalled);
    }

    [Fact]
    public void Exit_WithoutPlatform_StillShutsDown()
    {
        var shutdownCalled = false;

        var coordinator = new ApplicationExitCoordinator(
            tray: null,
            viewModel: null,
            shutdown: () => shutdownCalled = true);

        coordinator.Exit();

        Assert.True(shutdownCalled);
    }

    private sealed class RecordingAsyncDisposable(Action onDispose) : IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingAsyncDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            throw new InvalidOperationException("模拟网关关闭时抛异常。");
    }
}
