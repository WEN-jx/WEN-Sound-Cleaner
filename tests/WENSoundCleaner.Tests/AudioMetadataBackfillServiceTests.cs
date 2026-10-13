using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Metadata;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 补读音频 metadata 的测试（需求 §九、§十三）。
///
/// ============================================================
/// 【为什么这里必须用真文件，不能像 PackagePairTests 那样直接插库】
/// ============================================================
/// 被测服务干的事就是【打开磁盘上的文件】。
/// 直接往 Files 表里插记录，它就一个文件都读不到 ——
/// 那样测出来的只是「它没崩」，不是「它读对了」。
///
/// 所以这里一律：真建文件 → 真扫描 → 真算 Hash → 再补读，
/// 断言具体到 44100 / 16 / 2 这种数值。
/// </summary>
public class AudioMetadataBackfillServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>1 秒的 44.1kHz / 16bit / 立体声 WAV。</summary>
    private static byte[] OneSecondWav() => AudioHeaderBuilder.Wav(
        channels: 2,
        sampleRate: 44100,
        bitsPerSample: 16,
        dataBytes: 176_400);

    private static AudioMetadataBackfillService CreateService(ScanFixture fixture)
        => new(fixture.Db, fixture.Gate) { ProgressInterval = TimeSpan.Zero };

    private static Task<MetadataBackfillResult> BackfillAsync(ScanFixture fixture)
        => CreateService(fixture).RunAsync(fixture.Library.Id);

    // ============================================================
    // 1. 基本功能：把待处理的文件都读出来
    // ============================================================
    [Fact]
    public async Task Backfill_ReadsMetadataForPendingFiles()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("kick.wav", OneSecondWav());
        fixture.Directory.CreateFileFromBytes(
            Path.Combine("sub", "snare.wav"),
            // 48000 × 1 × 24 ÷ 8 = 144000 B/s → 144000 字节正好 1 秒
            AudioHeaderBuilder.Wav(channels: 1, sampleRate: 48000, bitsPerSample: 24, dataBytes: 144_000));

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var result = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.ProcessedCount);
        Assert.Equal(2, result.ReadCount);
        Assert.Equal(0, result.UnknownCount);
        Assert.Equal(0, result.ErrorCount);
        Assert.False(result.ErrorsTruncated);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        var kick = files.Single(f => f.Filename == "kick.wav");
        Assert.Equal("WAV", kick.Format);
        Assert.Equal(44100, kick.SampleRate);
        Assert.Equal(16, kick.BitDepth);
        Assert.Equal(2, kick.Channels);
        Assert.Equal(1.0, kick.Duration!.Value, 3);

        // 44100 × 2 × 16 ÷ 8 = 176400 B/s，× 8 ÷ 1000 = 1411.2 → 1411 kbps
        Assert.Equal(1411, kick.Bitrate);

        var snare = files.Single(f => f.Filename == "snare.wav");
        Assert.Equal("WAV", snare.Format);
        Assert.Equal(48000, snare.SampleRate);
        Assert.Equal(24, snare.BitDepth);
        Assert.Equal(1, snare.Channels);
        Assert.Equal(1.0, snare.Duration!.Value, 3);
    }

    // ============================================================
    // 2. 补读【绝不】重算 Hash，也不碰 ModifiedTime / FileSize / Status
    //
    //    这是整个 Stage 9.1 里最容易被"顺手"破坏的一条：
    //    补读顺手把 Hash 也算了，看起来是"优化"，
    //    实际上会把 53.7 万个文件从「读文件头」变成「读整个文件」，
    //    而且 ModifiedTime 一改，下一次增量扫描会把整库当成"全都变了"。
    // ============================================================
    [Fact]
    public async Task Backfill_DoesNotRecomputeHashOrTouchFileIdentity()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("kick.wav", OneSecondWav());

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var before = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();

        // 故意写一个【不可能是真 Hash】的值。
        // 补读一旦重算 Hash，这个值就会被 64 位十六进制覆盖 —— 测试立刻变红。
        Assert.True(fixture.Db.SetFileHash(before.Id, "not-a-real-hash"));

        await BackfillAsync(fixture).WaitAsync(Timeout);

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();

        Assert.Equal("not-a-real-hash", after.FileHash);
        Assert.Equal(before.ModifiedTime, after.ModifiedTime);
        Assert.Equal(before.FileSize, after.FileSize);
        Assert.Equal(FileStatuses.Active, after.Status);

        // 同时确认它确实干活了（否则上面几条断言在"什么都没发生"时也会过）
        Assert.Equal("WAV", after.Format);
        Assert.Equal(44100, after.SampleRate);
    }

    // ============================================================
    // 3. 第二次跑：没有待处理的
    // ============================================================
    [Fact]
    public async Task Backfill_SecondRun_HasNothingToDo()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFileFromBytes("a.wav", OneSecondWav());

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var first = await BackfillAsync(fixture).WaitAsync(Timeout);
        Assert.Equal(1, first.ReadCount);

        var second = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(0, second.TotalCount);
        Assert.Equal(0, second.ProcessedCount);
        Assert.Equal(0, second.ReadCount);
    }

    // ============================================================
    // 4. 空库
    // ============================================================
    [Fact]
    public async Task Backfill_WithNothingPending_CompletesImmediately()
    {
        using var fixture = new ScanFixture();

        var result = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(0, result.ProcessedCount);
        Assert.Equal(0, result.ErrorCount);
    }

    // ============================================================
    // 5. 读不出来的文件：不中断、不死循环、如实计数
    //
    //    两种"读不出来"：
    //      · 内容不是音频（解析失败）；
    //      · 数据库里有、磁盘上已经没了（打不开）。
    //    两种都必须【只处理一次】—— 游标不前进的话这里会转到天荒地老。
    // ============================================================
    [Fact]
    public async Task Backfill_UnreadableAndMissingFiles_AreCountedAsUnknownWithoutStalling()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("good.wav", OneSecondWav());
        fixture.Directory.CreateFileFromBytes("garbage.wav", [0x00, 0x01, 0x02, 0x03, 0x04]);

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        // 数据库里有、磁盘上已经没了
        AddFile(
            fixture,
            fixture.Directory.Combine(Path.Combine("gone", "ghost.wav")),
            FileStatuses.Active,
            "ghost-hash");

        // 读不出内容的两个文件，补读【不应该】往它们身上写任何东西
        // （写了也全是 NULL，只会白刷一次盘并把 UpdatedTime 推到现在）。
        var before = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .ToDictionary(f => f.Filename, f => f.UpdatedTime);

        var result = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(3, result.TotalCount);

        // ← 关键：3 个文件就是处理 3 次。死循环的话这里会是 200、400……
        Assert.Equal(3, result.ProcessedCount);
        Assert.Equal(1, result.ReadCount);
        Assert.Equal(2, result.UnknownCount);
        Assert.Equal(0, result.ErrorCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal("WAV", files.Single(f => f.Filename == "good.wav").Format);
        Assert.Null(files.Single(f => f.Filename == "garbage.wav").Format);
        Assert.Null(files.Single(f => f.Filename == "ghost.wav").Format);

        Assert.Equal(before["garbage.wav"], files.Single(f => f.Filename == "garbage.wav").UpdatedTime);
        Assert.Equal(before["ghost.wav"], files.Single(f => f.Filename == "ghost.wav").UpdatedTime);

        // 反证：读成功的那个文件【确实】被写了（UpdatedTime 变了）
        Assert.NotEqual(before["good.wav"], files.Single(f => f.Filename == "good.wav").UpdatedTime);
    }

    // ============================================================
    // 6. 只处理 ACTIVE
    //
    //    MISSING / DELETED 的文件本来就不该再花时间去读；
    //    UNREADABLE 是「上次读失败」，补读只读文件头，不该顺手改它的状态。
    // ============================================================
    [Fact]
    public async Task Backfill_OnlyProcessesActiveFiles()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("good.wav", OneSecondWav());

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        AddFile(fixture, fixture.Directory.Combine("missing.wav"), FileStatuses.Missing, "h1");
        AddFile(fixture, fixture.Directory.Combine("deleted.wav"), FileStatuses.Deleted, "h2");
        AddFile(fixture, fixture.Directory.Combine("unreadable.wav"), FileStatuses.Unreadable, "h3");

        var result = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.ReadCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal("WAV", files.Single(f => f.Filename == "good.wav").Format);
        Assert.All(
            files.Where(f => f.Status != FileStatuses.Active),
            f => Assert.Null(f.Format));
    }

    // ============================================================
    // 7. 只动指定的那个音频库
    // ============================================================
    [Fact]
    public async Task Backfill_OnlyTouchesTheRequestedLibrary()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("a.wav", OneSecondWav());

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        using var otherDirectory = new TempDirectory();
        var otherLibrary = fixture.Db.AddLibrary(new LibraryModel
        {
            Name = "另一个库",
            RootPath = otherDirectory.Root,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });

        var otherPath = otherDirectory.CreateFileFromBytes("b.wav", OneSecondWav());
        AddFileTo(fixture.Db, otherLibrary, otherPath, FileStatuses.Active, "other-hash");

        var result = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal("WAV", fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single().Format);

        // 另一个库的记录必须原封不动
        Assert.Null(fixture.Db.GetFilesByLibrary(otherLibrary).Single().Format);
    }

    // ============================================================
    // 8. 不存在的音频库 → 失败并给出原因，而不是静默"完成"
    // ============================================================
    [Fact]
    public async Task Backfill_OnUnknownLibrary_FailsWithAnError()
    {
        using var fixture = new ScanFixture();

        var result = await CreateService(fixture).RunAsync(9999).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(0, result.ProcessedCount);
        Assert.NotEmpty(result.Errors);
    }

    // ============================================================
    // 9. MP3：容器格式与平均码率
    //    bitrateIndex 9 + MPEG1 Layer III = 128 kbps；sampleRateIndex 0 = 44100。
    // ============================================================
    [Fact]
    public async Task Backfill_ReadsMp3FormatAndAverageBitrate()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes(
            "loop.mp3",
            AudioHeaderBuilder.Mp3Cbr(bitrateIndex: 9, sampleRateIndex: 0, totalBytes: 128_000));

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        await BackfillAsync(fixture).WaitAsync(Timeout);

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();

        Assert.Equal("MP3", file.Format);
        Assert.Equal(128, file.Bitrate);
        Assert.Equal(44100, file.SampleRate);
        Assert.Equal(2, file.Channels);

        // MP3 没有"位深"这个概念，必须是 null 而不是 0
        Assert.Null(file.BitDepth);

        // 128000 字节 ÷ 128 kbps = 8 秒
        Assert.Equal(8.0, file.Duration!.Value, 3);
    }

    // ============================================================
    // 10. 进度：最后一次上报必须是终态，界面靠它收尾
    // ============================================================
    [Fact]
    public async Task Backfill_ReportsFinalProgressAsCompleted()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFileFromBytes("a.wav", OneSecondWav());

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var reports = new List<MetadataBackfillProgress>();

        var result = await CreateService(fixture)
            .RunAsync(fixture.Library.Id, new InlineProgress<MetadataBackfillProgress>(reports.Add))
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.NotEmpty(reports);

        var last = reports[^1];
        Assert.Equal(JobStatus.Completed, last.Status);
        Assert.Equal(1, last.TotalCount);
        Assert.Equal(1, last.ProcessedCount);
        Assert.Equal(1, last.ReadCount);
        Assert.Equal(1.0, last.Fraction, 3);
    }

    // ============================================================
    // 11. 取消：已经读到的【保留】，没轮到的下次继续
    //
    //     这就是"续跑不需要任何新机制"的证明 ——
    //     游标（Format IS NULL）就在数据库里，取消不需要记任何东西。
    // ============================================================
    [Fact]
    public async Task Backfill_Cancellation_KeepsWrittenMetadataAndResumes()
    {
        using var fixture = new ScanFixture();

        for (var index = 0; index < 5; index++)
        {
            fixture.Directory.CreateFileFromBytes($"file{index}.wav", OneSecondWav());
        }

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        using var cancellation = new CancellationTokenSource();

        // 第一次上报（也就是第一个文件即将被处理）时立刻取消。
        // 取消信号在【下一个】文件开头才被检查到，所以第一个文件一定已经写好了。
        var progress = new InlineProgress<MetadataBackfillProgress>(report =>
        {
            if (report.CurrentFile is not null)
            {
                cancellation.Cancel();
            }
        });

        var first = await CreateService(fixture)
            .RunAsync(fixture.Library.Id, progress, cancellation.Token)
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Cancelled, first.Status);
        Assert.InRange(first.ProcessedCount, 1, 4);
        Assert.Equal(first.ProcessedCount, first.ReadCount);

        // 已写入的 metadata 必须还在（取消 ≠ 回滚）
        var afterCancel = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(first.ReadCount, afterCancel.Count(f => f.Format is not null));

        // 再跑一次，剩下的必须被补完
        var second = await BackfillAsync(fixture).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(5 - first.ReadCount, second.TotalCount);

        var afterResume = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(5, afterResume.Count(f => f.Format is not null));
    }

    // ============================================================
    // 12. 端到端：补读让「A/B 属性对比」从"信息不足"变成"可判定"
    //
    //     补读之前，两个 Hash 相同的文件属性全是 null，
    //     对比只能诚实地报「未读」；
    //     补读之后必须变成「已读且一致」。
    // ============================================================
    [Fact]
    public async Task Backfill_TurnsPackageComparisonFromUnknownIntoComparable()
    {
        using var fixture = new ScanFixture();

        var wav = OneSecondWav();
        fixture.Directory.CreateFileFromBytes(Path.Combine("PackA", "kick.wav"), wav);
        fixture.Directory.CreateFileFromBytes(Path.Combine("PackB", "kick.wav"), wav);

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var pathA = fixture.Directory.Combine("PackA");
        var pathB = fixture.Directory.Combine("PackB");

        var before = fixture.Db.GetPackageComparison(pathA, pathB);
        Assert.Equal(1, before.TotalSharedFileCount);
        Assert.Equal(1, before.MetadataIncompleteCount);
        Assert.Equal(0, before.AttributeDifferenceCount);

        await BackfillAsync(fixture).WaitAsync(Timeout);

        var after = fixture.Db.GetPackageComparison(pathA, pathB);
        Assert.Equal(1, after.TotalSharedFileCount);

        // 现在两边都读到了：不再是"信息不足"
        Assert.Equal(0, after.MetadataIncompleteCount);

        // 而且字节相同的两个文件，属性必然一致
        Assert.Equal(0, after.AttributeDifferenceCount);
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static void AddFile(
        ScanFixture fixture,
        string fullPath,
        string status,
        string? hash)
        => AddFileTo(fixture.Db, fixture.Library.Id, fullPath, status, hash);

    private static void AddFileTo(
        DatabaseService database,
        long libraryId,
        string fullPath,
        string status,
        string? hash)
    {
        database.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = fullPath,

            // 不变量：Filename 必须恰好是 FullPath 的最后一段，
            // 否则父目录会算错（产品代码依赖这一点）
            Filename = Path.GetFileName(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = 1234,
            ModifiedTime = new DateTime(2026, 1, 2),
            FileHash = hash,
            Status = status,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }
}
