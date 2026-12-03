using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// T4 / T5：事件发布点 + 未接入时的降级。
///
/// ============================================================
/// 【这两条一起测的原因】
/// ============================================================
/// 它们是一个硬币的两面：
///   · T4 要求「接入之后，事情发生了要报出去」；
///   · T5 要求「没接入的时候，一个字节的额外副作用都不能有」。
///
/// 只测 T4 会漏掉「默认就把 Platform 连上了」这种灾难性回归；
/// 只测 T5 会漏掉「报是报了、报错了对象」这种静默错误。
///
/// ⚠️ 全程临时目录 + 临时库。真实音频库（H:\）与真实数据库都不参与。
/// </summary>
public sealed class EventPublishingTests
{
    [Fact]
    public async Task Scan_PublishesFileDiscovered_ForEachNewFile()
    {
        using var env = new IntegrationEnvironment(out var sink);

        env.Directory.CreateFile(@"a.wav", fill: 1);
        env.Directory.CreateFile(@"sub\b.wav", fill: 2);
        env.Directory.CreateFile(@"sub\c.mp3", fill: 3);

        var result = await env.ScanAsync();

        Assert.Equal(3, result.AddedCount);
        Assert.Equal(3, sink.CountOf(nameof(IPlatformEventSink.PublishFileDiscovered)));

        // ⭐ 报出去的 FileId 必须是【真实落库的那个 Id】，不是 0、也不是行号。
        var reportedIds = sink.Events
            .Where(e => e.Name == nameof(IPlatformEventSink.PublishFileDiscovered))
            .Select(e => e.FileId)
            .ToList();

        Assert.All(reportedIds, id => Assert.NotNull(id));

        var actualIds = (await env.Queries.GetFilesAsync(new FileQuery())).Items
            .Select(f => f.Id)
            .ToList();

        Assert.Equal(
            actualIds.OrderBy(id => id),
            reportedIds.Select(id => id!.Value).OrderBy(id => id));
    }

    [Fact]
    public async Task Scan_DoesNotPublish_ForUnchangedFilesOnSecondScan()
    {
        using var env = new IntegrationEnvironment(out var sink);

        env.Directory.CreateFile(@"a.wav", fill: 1);
        await env.ScanAsync();

        var afterFirst = sink.CountOf(nameof(IPlatformEventSink.PublishFileDiscovered));
        Assert.Equal(1, afterFirst);

        // 第二次扫描：文件没变，不该有任何「新发现」。
        var second = await env.ScanAsync();
        Assert.Equal(0, second.AddedCount);
        Assert.Equal(afterFirst, sink.CountOf(nameof(IPlatformEventSink.PublishFileDiscovered)));
    }

    [Fact]
    public async Task Hash_PublishesHashCompleted_WithTheExactHashWrittenToDatabase()
    {
        using var env = new IntegrationEnvironment(out var sink);

        env.Directory.CreateFile(@"a.wav", fill: 1);
        env.Directory.CreateFile(@"b.wav", fill: 2);
        await env.ScanAsync();

        sink.Clear();

        var hashResult = await env.Hasher.HashAsync(
            new HashRequest { LibraryId = env.Library.Id }, null, CancellationToken.None);

        Assert.Equal(2, hashResult.HashedCount);
        Assert.Equal(2, sink.CountOf(nameof(IPlatformEventSink.PublishHashCompleted)));

        // ⭐ 报出去的哈希必须和落库的哈希【一模一样】。
        //    不一致的话，Platform 那边的 Content ID 会和本地对不上，
        //    而且这种错在界面上完全看不出来。
        foreach (var published in sink.Events
                     .Where(e => e.Name == nameof(IPlatformEventSink.PublishHashCompleted)))
        {
            var file = env.Db.GetFileById(published.FileId!.Value);
            Assert.NotNull(file);
            Assert.Equal(file!.FileHash, published.Arg1);
            Assert.Equal(64, published.Arg1!.Length);
        }
    }

    [Fact]
    public async Task NullSink_LeavesScanAndHashBehaviourIdenticalToV1()
    {
        // ============================================================
        // T5：没接入 Platform 时，扫描 / 哈希的行为必须与 V1.0.0 一致
        // ============================================================
        // ⚠️ 这条测试的判据是「NullSink 返回 false，但流程照跑、结果照对」——
        //    不是「没有异常」。扫描期间任何一处把返回值当成「必须成功」，
        //    这里就会体现为计数不对。
        using var env = new IntegrationEnvironment(out _);   // 不传 sink ⇒ 用 NullPlatformEventSink

        env.Directory.CreateFile(@"a.wav", fill: 1);
        env.Directory.CreateFile(@"b.wav", fill: 2);

        var scan = await env.ScanAsync();
        Assert.Equal(2, scan.AddedCount);

        var hash = await env.Hasher.HashAsync(
            new HashRequest { LibraryId = env.Library.Id }, null, CancellationToken.None);
        Assert.Equal(2, hash.HashedCount);

        var files = (await env.Queries.GetFilesAsync(new FileQuery())).Items.ToList();
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.NotNull(f.FileHash));
    }

    [Fact]
    public void DefaultIntegrationOptions_AreDisabled()
    {
        // ⭐ 灰度的根：默认配置必须是「不接入」。
        //    如果哪天有人把默认值改成 true，整台机器上所有 Cleaner
        //    启动时都会去连一个可能不存在的 Host —— 这条会立刻失败。
        var options = new PlatformIntegrationOptions();

        Assert.False(options.Enabled);
        Assert.Equal("wen.sound-cleaner", options.ApplicationId);
        // 断言"跟随 Platform 契约的当前版本"，而不是写死某个号：
        // 写死会变成"平台升了、Cleaner 还报旧版本"，而这种漂移不报错，
        // 只会让新方法悄悄不可用（Library 就因此在 1.2 上停了两个版本）。
        Assert.Equal(WEN.Audio.Contracts.ProtocolVersions.Current, PlatformIntegrationOptions.ProtocolVersion);
    }

    [Fact]
    public void NullEventSink_EveryMethodReturnsFalse_AndNeverThrows()
    {
        var sink = NullPlatformEventSink.Instance;

        Assert.False(sink.PublishFileDiscovered(1));
        Assert.False(sink.PublishHashCompleted(1, new string('a', 64)));
        Assert.False(sink.PublishFileMoved(1, @"C:\a", @"C:\b", "batch"));
        Assert.False(sink.PublishFileRenamed(1, @"C:\a", @"C:\b", "batch"));
        Assert.False(sink.PublishFileDeleted(1, @"C:\a", "用户确认", "batch"));
        Assert.False(sink.PublishFileRestored(1, @"C:\a", "batch"));
        Assert.False(sink.PublishFileMissing(1));
        Assert.False(sink.PublishVolumeOffline(@"H:\"));
        Assert.False(sink.PublishOperationOutcome("batch", true, "ok"));
    }
}
