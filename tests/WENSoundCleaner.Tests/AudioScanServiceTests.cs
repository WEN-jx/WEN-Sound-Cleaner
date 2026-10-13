using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 扫描服务测试。全部在临时数据库 + 临时目录上进行，
/// 不会扫描、修改或删除任何真实音频库。
/// </summary>
public class AudioScanServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    // ============================================================
    // 5. 递归找到支持的 5 类音频文件
    // ============================================================
    [Fact]
    public async Task Scan_FindsSupportedFormatsRecursively()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("root.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "a.aiff"));
        fixture.Directory.CreateFile(Path.Combine("sub", "b.aif"));
        fixture.Directory.CreateFile(Path.Combine("sub", "deep", "c.flac"));
        fixture.Directory.CreateFile(Path.Combine("sub", "deep", "d.mp3"));
        fixture.Directory.CreateFile(Path.Combine("other", "e.m4a"));

        var result = await fixture.ScanAsync();

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(6, result.TotalFiles);
        Assert.Equal(6, result.AddedCount);
        Assert.Equal(0, result.ErrorCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(6, files.Count);

        var names = files.Select(f => f.Filename).OrderBy(n => n).ToList();
        Assert.Equal(
            new[] { "a.aiff", "b.aif", "c.flac", "d.mp3", "e.m4a", "root.wav" },
            names);
    }

    // ============================================================
    // 6. 忽略不支持的扩展名
    // ============================================================
    [Fact]
    public async Task Scan_IgnoresUnsupportedFiles()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("keep.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "keep2.flac"));
        fixture.Directory.CreateFile("skip.txt");
        fixture.Directory.CreateFile("skip.ogg");
        fixture.Directory.CreateFile("skip.wav.bak");
        fixture.Directory.CreateFile("noextension");
        fixture.Directory.CreateFile(Path.Combine("sub", "skip.docx"));

        var result = await fixture.ScanAsync();

        Assert.Equal(2, result.TotalFiles);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Contains(f.Extension, new[] { ".wav", ".flac" }));
    }

    // ============================================================
    // 7. Extension 统一为小写带点
    // ============================================================
    [Fact]
    public async Task Scan_NormalizesExtensionToLowerCaseWithDot()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("LOUD.WAV");
        fixture.Directory.CreateFile("Mixed.Mp3");
        fixture.Directory.CreateFile(Path.Combine("sub", "UPPER.FLAC"));

        await fixture.ScanAsync();

        var extensions = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Select(f => f.Extension)
            .OrderBy(e => e)
            .ToList();

        Assert.Equal(new[] { ".flac", ".mp3", ".wav" }, extensions);
    }

    // ============================================================
    // 8. 正确写入 FileSize / ModifiedTime
    // ============================================================
    [Fact]
    public async Task Scan_WritesFileSizeAndModifiedTime()
    {
        using var fixture = new ScanFixture();

        var modified = new DateTime(2026, 3, 4, 5, 6, 7);
        fixture.Directory.CreateFile("a.wav", sizeInBytes: 2048, lastWriteTime: modified);

        await fixture.ScanAsync();

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(2048L, file.FileSize);
        Assert.Equal(modified, file.ModifiedTime);
        Assert.Equal("a.wav", file.Filename);
    }

    [Fact]
    public async Task Scan_WritesNormalizedFullPath()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile(Path.Combine("sub", "a.wav"));

        await fixture.ScanAsync();

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        var expected = Path.Combine(fixture.Directory.Root, "sub", "a.wav");

        Assert.Equal(expected, file.FullPath);
    }

    // ============================================================
    // 9. 新文件默认 ACTIVE
    // ============================================================
    [Fact]
    public async Task Scan_NewFilesAreActive()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile("b.wav");

        await fixture.ScanAsync();

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Equal(FileStatuses.Active, f.Status));
    }

    // ============================================================
    // 10. 扫描阶段不碰音频元数据与 Hash
    // ============================================================
    [Fact]
    public async Task Scan_LeavesAudioMetadataAndHashAsNull()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "b.flac"));

        await fixture.ScanAsync();

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);

        Assert.All(files, file =>
        {
            Assert.Null(file.Duration);
            Assert.Null(file.SampleRate);
            Assert.Null(file.BitDepth);
            Assert.Null(file.Channels);
            Assert.Null(file.Format);
            Assert.Null(file.FileHash);
        });
    }

    // ============================================================
    // 11. 第二次扫描未变化文件会跳过
    // ============================================================
    [Fact]
    public async Task Scan_SecondRun_SkipsUnchangedFiles()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile("b.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "c.wav"));

        var first = await fixture.ScanAsync();
        Assert.Equal(3, first.AddedCount);
        Assert.Equal(0, first.SkippedCount);

        var idsBefore = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .ToDictionary(f => f.FullPath, f => f.Id);

        var second = await fixture.ScanAsync();

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(0, second.AddedCount);
        Assert.Equal(0, second.UpdatedCount);
        Assert.Equal(3, second.SkippedCount);

        var idsAfter = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .ToDictionary(f => f.FullPath, f => f.Id);

        Assert.Equal(idsBefore.Count, idsAfter.Count);
        foreach (var (path, id) in idsBefore)
        {
            Assert.Equal(id, idsAfter[path]);
        }
    }

    // ============================================================
    // 12. 文件 Size / ModifiedTime 变化后会更新
    // ============================================================
    [Fact]
    public async Task Scan_ChangedFileSize_UpdatesRecordAndKeepsId()
    {
        using var fixture = new ScanFixture();

        var path = fixture.Directory.CreateFile(
            "a.wav",
            sizeInBytes: 1024,
            lastWriteTime: new DateTime(2026, 1, 1, 0, 0, 0));

        await fixture.ScanAsync();
        var before = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();

        // 改大小 + 改修改时间
        File.WriteAllBytes(path, new byte[4096]);
        File.SetLastWriteTime(path, new DateTime(2026, 1, 2, 0, 0, 0));

        var second = await fixture.ScanAsync();

        Assert.Equal(1, second.UpdatedCount);
        Assert.Equal(0, second.AddedCount);
        Assert.Equal(0, second.SkippedCount);

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(4096L, after.FileSize);
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0), after.ModifiedTime);
    }

    [Fact]
    public async Task Scan_ChangedModifiedTimeOnly_UpdatesRecord()
    {
        using var fixture = new ScanFixture();

        var path = fixture.Directory.CreateFile(
            "a.wav",
            sizeInBytes: 1024,
            lastWriteTime: new DateTime(2026, 1, 1, 0, 0, 0));

        await fixture.ScanAsync();

        // 只改修改时间，大小不变
        File.SetLastWriteTime(path, new DateTime(2026, 6, 6, 6, 6, 6));

        var second = await fixture.ScanAsync();

        Assert.Equal(1, second.UpdatedCount);

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(1024L, after.FileSize);
        Assert.Equal(new DateTime(2026, 6, 6, 6, 6, 6), after.ModifiedTime);
    }

    /// <summary>
    /// 文件内容变了必须把旧 Hash 清空 —— 否则查重会拿着过期的 Hash 去比较。
    /// 这是「增量扫描」和「Hash」两个模块之间的关键约定。
    /// </summary>
    [Fact]
    public async Task Scan_ChangedFile_ClearsExistingHash()
    {
        using var fixture = new ScanFixture();

        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 1024);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var hashed = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.NotNull(hashed.FileHash);

        // 改内容
        File.WriteAllBytes(path, new byte[2048]);
        File.SetLastWriteTime(path, new DateTime(2026, 8, 8, 8, 8, 8));

        var second = await fixture.ScanAsync();
        Assert.Equal(1, second.UpdatedCount);

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Null(after.FileHash);
    }

    // ============================================================
    // 13. 数据库中原有文件实际消失后变成 MISSING
    // ============================================================
    [Fact]
    public async Task Scan_MissingFile_IsMarkedMissingButKept()
    {
        using var fixture = new ScanFixture();

        var gone = fixture.Directory.CreateFile("gone.wav");
        fixture.Directory.CreateFile("stays.wav");

        await fixture.ScanAsync();
        Assert.Equal(2, fixture.Db.GetFilesByLibrary(fixture.Library.Id).Count);

        File.Delete(gone);

        var second = await fixture.ScanAsync();

        Assert.Equal(1, second.MissingCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        // 记录不能从数据库里删掉，只是把状态改成 MISSING
        Assert.Equal(2, files.Count);
        Assert.Equal(FileStatuses.Missing, files.Single(f => f.Filename == "gone.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "stays.wav").Status);
    }

    [Fact]
    public async Task Scan_RestoredFile_BecomesActiveAgain()
    {
        using var fixture = new ScanFixture();

        var originalTime = new DateTime(2026, 1, 1, 0, 0, 0);
        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 1024, lastWriteTime: originalTime);

        await fixture.ScanAsync();

        File.Delete(path);
        var missingRun = await fixture.ScanAsync();
        Assert.Equal(1, missingRun.MissingCount);

        // 文件回来了，大小和修改时间都和原来一样
        File.WriteAllBytes(path, new byte[1024]);
        File.SetLastWriteTime(path, originalTime);

        var restoredRun = await fixture.ScanAsync();

        Assert.Equal(1, restoredRun.RestoredCount);
        Assert.Equal(0, restoredRun.AddedCount);

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(FileStatuses.Active, file.Status);
    }

    // ============================================================
    // 14. 单个不可访问文件 / 目录不会导致整个扫描失败
    // ============================================================

    /// <summary>
    /// 扫描器在读取文件信息【之前】就会上报「正在处理这个文件」，
    /// 所以在进度回调里把该文件删掉，就能确定性地制造「文件读不了」。
    /// </summary>
    [Fact]
    public async Task Scan_FileDisappearingDuringScan_DoesNotFailWholeScan()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a-victim.wav");
        fixture.Directory.CreateFile("b-good.wav");
        fixture.Directory.CreateFile("c-good.wav");

        var deleted = false;
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (deleted || p.Status != JobStatus.Running || string.IsNullOrEmpty(p.CurrentFile))
            {
                return;
            }

            // 目录也会被上报，这里只处理文件
            if (!File.Exists(p.CurrentFile))
            {
                return;
            }

            deleted = true;
            File.Delete(p.CurrentFile);
        });

        var result = await fixture.ScanAsync(progress);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.ErrorCount >= 1, "应该记录至少一条错误。");
        Assert.NotEmpty(result.Errors);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(2, files.Count);
    }

    /// <summary>
    /// 目录在遍历过程中被删掉时，Directory.EnumerateFiles 会抛异常。
    /// 这种情况只记一条错误，扫描必须继续跑完。
    /// </summary>
    [Fact]
    public async Task Scan_DirectoryDisappearingDuringScan_DoesNotFailWholeScan()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("good1.wav");
        fixture.Directory.CreateFile("good2.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "inner.wav"));

        var subDirectory = fixture.Directory.Combine("sub");
        var removed = false;

        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (removed || p.Status != JobStatus.Running)
            {
                return;
            }

            // 遍历到 sub 这个目录时把它整个删掉，
            // 紧接着的 Directory.EnumerateFiles 就会失败
            if (!string.Equals(p.CurrentFile, subDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            removed = true;
            Directory.Delete(subDirectory, recursive: true);
        });

        var result = await fixture.ScanAsync(progress);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.ErrorCount >= 1, "应该记录至少一条错误。");

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(
            new[] { "good1.wav", "good2.wav" },
            files.Select(f => f.Filename).OrderBy(n => n));
    }

    // ============================================================
    // 15. 取消 / 暂停 / 继续
    // ============================================================
    [Fact]
    public async Task Scan_ExternalCancellationToken_CancelsScan()
    {
        using var fixture = new ScanFixture();
        for (var i = 0; i < 200; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D3}.wav");
        }

        using var cancellation = new CancellationTokenSource();

        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.Status == JobStatus.Running && p.ScannedCount >= 5)
            {
                cancellation.Cancel();
            }
        });

        var result = await fixture.ScanAsync(progress, cancellation.Token).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Cancelled, result.Status);

        var written = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Count;
        Assert.True(written < 200, $"取消后不应该写完全部文件，实际写入 {written} 条。");
    }

    [Fact]
    public async Task Scan_CancelWhilePaused_StillCancels()
    {
        using var fixture = new ScanFixture();
        for (var i = 0; i < 200; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D3}.wav");
        }

        IScanSession? session = null;
        using var sessionReady = new ManualResetEventSlim(false);

        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.Status != JobStatus.Running)
            {
                return;
            }

            // 等测试线程把 session 变量赋好值，避免竞态
            sessionReady.Wait(TimeSpan.FromSeconds(10));

            session?.Pause();
            session?.Cancel();
        });

        session = fixture.Scanner.StartScan(
            new ScanRequest { LibraryId = fixture.Library.Id },
            progress);
        sessionReady.Set();

        // 关键：即使扫描停在暂停状态，取消也必须能立刻生效，不能卡死
        var result = await session.Completion.WaitAsync(Timeout);

        Assert.Equal(JobStatus.Cancelled, result.Status);
    }

    [Fact]
    public async Task Scan_PauseThenResume_CompletesNormally()
    {
        using var fixture = new ScanFixture();
        for (var i = 0; i < 60; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D3}.wav");
        }

        IScanSession? session = null;
        using var sessionReady = new ManualResetEventSlim(false);
        var paused = false;

        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (paused || p.Status != JobStatus.Running)
            {
                return;
            }

            paused = true;
            sessionReady.Wait(TimeSpan.FromSeconds(10));

            session?.Pause();

            // 暂停后立刻恢复，扫描应该正常跑完
            session?.Resume();
        });

        session = fixture.Scanner.StartScan(
            new ScanRequest { LibraryId = fixture.Library.Id },
            progress);
        sessionReady.Set();

        var result = await session.Completion.WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(60, fixture.Db.GetFilesByLibrary(fixture.Library.Id).Count);
    }

    // ============================================================
    // 16. 扫描进度事件
    // ============================================================
    [Fact]
    public async Task Scan_ReportsProgressEvents()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile("b.wav");
        fixture.Directory.CreateFile(Path.Combine("sub", "c.wav"));

        var events = new List<ScanProgress>();
        var progress = new InlineProgress<ScanProgress>(events.Add);

        var result = await fixture.ScanAsync(progress);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.NotEmpty(events);

        // 统计阶段应该上报过（此时总数还是未知的）
        Assert.Contains(events, e => e.Status == JobStatus.Preparing);
        Assert.Contains(events, e => e.Status == JobStatus.Preparing && e.TotalCount is null);

        // 处理阶段应该上报过进度百分比
        Assert.Contains(events, e => e.ProgressPercent is > 0);

        // 最后一次上报应该是终态，并且带上完整的总数
        var last = events[^1];
        Assert.Equal(JobStatus.Completed, last.Status);
        Assert.Equal(3, last.ScannedCount);
        Assert.Equal(3, last.TotalCount);
        Assert.Equal(3, last.AddedCount);
        Assert.Equal(0, last.ErrorCount);
    }

    [Fact]
    public async Task Scan_ProgressCallbackCanBeNull()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");

        var result = await fixture.ScanAsync();

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(1, result.AddedCount);
    }

    // ============================================================
    // 边界情况
    // ============================================================
    [Fact]
    public async Task Scan_EmptyLibrary_CompletesWithZeroFiles()
    {
        using var fixture = new ScanFixture();

        var result = await fixture.ScanAsync();

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.TotalFiles);
        Assert.Equal(0, result.ErrorCount);
    }

    [Fact]
    public async Task Scan_UnknownLibrary_FailsWithoutThrowing()
    {
        using var fixture = new ScanFixture();

        var result = await fixture.Scanner
            .ScanAsync(new ScanRequest { LibraryId = 999999 })
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
    }

    [Fact]
    public async Task Scan_MissingRootDirectory_FailsWithoutThrowing()
    {
        using var fixture = new ScanFixture();

        var root = fixture.Directory.Root;
        Directory.Delete(root, recursive: true);

        var result = await fixture.ScanAsync().WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
    }

    [Fact]
    public async Task Scan_DoesNotTouchFilesOnDisk()
    {
        using var fixture = new ScanFixture();

        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 512);
        var beforeTime = File.GetLastWriteTime(path);
        var beforeLength = new FileInfo(path).Length;

        await fixture.ScanAsync();

        Assert.True(File.Exists(path));
        Assert.Equal(beforeLength, new FileInfo(path).Length);
        Assert.Equal(beforeTime, File.GetLastWriteTime(path));
    }
}
