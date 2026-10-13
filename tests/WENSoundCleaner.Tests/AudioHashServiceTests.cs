using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Tests;

/// <summary>Hash 服务的测试。全部在临时目录 + 临时数据库上跑。</summary>
public class AudioHashServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Hash_ComputesHashForAllActiveFiles()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("a.wav", sizeInBytes: 1024, fill: 1);
        fixture.Directory.CreateFile("b.wav", sizeInBytes: 2048, fill: 2);
        fixture.Directory.CreateFile(Path.Combine("sub", "c.flac"), sizeInBytes: 512, fill: 3);

        await fixture.ScanAsync();
        var result = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(3, result.HashedCount);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(1024 + 2048 + 512, result.ProcessedBytes);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.All(files, f => Assert.NotNull(f.FileHash));
        Assert.All(files, f => Assert.Equal(64, f.FileHash!.Length));
    }

    /// <summary>内容完全相同的两个文件必须算出同一个 Hash —— 这是查重的根基。</summary>
    [Fact]
    public async Task Hash_IdenticalFiles_GetSameHash()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("kick.wav", sizeInBytes: 4096, fill: 77);
        fixture.Directory.CreateFile(Path.Combine("backup", "kick copy.wav"), sizeInBytes: 4096, fill: 77);
        fixture.Directory.CreateFile("other.wav", sizeInBytes: 4096, fill: 88);

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        var kick = files.Single(f => f.Filename == "kick.wav");
        var copy = files.Single(f => f.Filename == "kick copy.wav");
        var other = files.Single(f => f.Filename == "other.wav");

        Assert.Equal(kick.FileHash, copy.FileHash);
        Assert.NotEqual(kick.FileHash, other.FileHash);
    }

    [Fact]
    public async Task Hash_SecondRun_HasNothingToDo()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav", fill: 3);

        await fixture.ScanAsync();
        var first = await fixture.HashAsync().WaitAsync(Timeout);
        Assert.Equal(1, first.HashedCount);

        var second = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(0, second.TotalCount);
        Assert.Equal(0, second.HashedCount);
    }

    /// <summary>文件变了 → 扫描会清空 Hash → Hash 任务必须重新算它。</summary>
    [Fact]
    public async Task Hash_AfterFileChanged_RecomputesOnlyThatFile()
    {
        using var fixture = new ScanFixture();

        var changedPath = fixture.Directory.CreateFile("changed.wav", sizeInBytes: 1024, fill: 1);
        fixture.Directory.CreateFile("stable.wav", sizeInBytes: 1024, fill: 2);

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        var before = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(f => f.Filename == "changed.wav");

        File.WriteAllBytes(changedPath, new byte[2048]);
        File.SetLastWriteTime(changedPath, new DateTime(2026, 7, 7, 7, 7, 7));

        await fixture.ScanAsync();
        var result = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.HashedCount);

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(f => f.Filename == "changed.wav");

        Assert.Equal(before.Id, after.Id);
        Assert.NotNull(after.FileHash);
        Assert.NotEqual(before.FileHash, after.FileHash);
    }

    /// <summary>MISSING 的文件读不到，不应该进入待处理队列。</summary>
    [Fact]
    public async Task Hash_SkipsMissingFiles()
    {
        using var fixture = new ScanFixture();

        var gone = fixture.Directory.CreateFile("gone.wav", fill: 1);
        fixture.Directory.CreateFile("stays.wav", fill: 2);

        await fixture.ScanAsync();
        File.Delete(gone);
        await fixture.ScanAsync();

        var result = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.HashedCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Null(files.Single(f => f.Filename == "gone.wav").FileHash);
        Assert.NotNull(files.Single(f => f.Filename == "stays.wav").FileHash);
    }

    /// <summary>
    /// 单个文件读不了：记一条错误、把该文件标成 UNREADABLE，但任务必须继续跑完。
    /// 这里用一个被独占打开的文件来制造「读不了」。
    /// </summary>
    [Fact]
    public async Task Hash_UnreadableFile_IsRecordedButDoesNotFailTheJob()
    {
        using var fixture = new ScanFixture();

        var lockedPath = fixture.Directory.CreateFile("locked.wav", sizeInBytes: 4096, fill: 1);
        fixture.Directory.CreateFile("fine.wav", sizeInBytes: 4096, fill: 2);

        await fixture.ScanAsync();

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await fixture.HashAsync().WaitAsync(Timeout);

            Assert.Equal(JobStatus.Completed, result.Status);
            Assert.Equal(2, result.TotalCount);
            Assert.Equal(1, result.HashedCount);
            Assert.Equal(1, result.ErrorCount);
            Assert.NotEmpty(result.Errors);
        }

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(FileStatuses.Unreadable, files.Single(f => f.Filename == "locked.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "fine.wav").Status);
        Assert.NotNull(files.Single(f => f.Filename == "fine.wav").FileHash);
    }

    /// <summary>上次读失败被标成 UNREADABLE 的文件，这次能读了就要恢复成 ACTIVE。</summary>
    [Fact]
    public async Task Hash_UnreadableFile_BecomesActiveWhenItBecomesReadable()
    {
        using var fixture = new ScanFixture();
        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 4096, fill: 1);

        await fixture.ScanAsync();

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failed = await fixture.HashAsync().WaitAsync(Timeout);
            Assert.Equal(1, failed.ErrorCount);
        }

        var afterFailure = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(FileStatuses.Unreadable, afterFailure.Status);
        Assert.Null(afterFailure.FileHash);

        // 文件能读了 → 重新跑一次必须成功并恢复状态
        var recovered = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(1, recovered.HashedCount);
        Assert.Equal(0, recovered.ErrorCount);

        var afterRecovery = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(FileStatuses.Active, afterRecovery.Status);
        Assert.NotNull(afterRecovery.FileHash);
    }

    /// <summary>扫描不应该把 UNREADABLE 当成「文件回来了」而错误地恢复成 ACTIVE。</summary>
    [Fact]
    public async Task Hash_UnreadableSurvivesAScan()
    {
        using var fixture = new ScanFixture();
        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 4096, fill: 1);

        await fixture.ScanAsync();

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await fixture.HashAsync().WaitAsync(Timeout);
        }

        var scanResult = await fixture.ScanAsync().WaitAsync(Timeout);

        Assert.Equal(0, scanResult.RestoredCount);
        Assert.Equal(1, scanResult.SkippedCount);

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();
        Assert.Equal(FileStatuses.Unreadable, file.Status);
    }

    [Fact]
    public async Task Hash_ReportsProgress()
    {
        using var fixture = new ScanFixture();
        for (var i = 0; i < 20; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D2}.wav", sizeInBytes: 1024, fill: (byte)(i + 1));
        }

        await fixture.ScanAsync();

        var events = new List<HashProgress>();
        var result = await fixture.HashAsync(new InlineProgress<HashProgress>(events.Add)).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.NotEmpty(events);
        Assert.Contains(events, e => e.Status == JobStatus.Running);
        Assert.Contains(events, e => e.ProgressPercent is > 0);

        var last = events[^1];
        Assert.Equal(JobStatus.Completed, last.Status);
        Assert.Equal(20, last.HashedCount);
        Assert.Equal(20, last.TotalCount);
    }

    [Fact]
    public async Task Hash_Cancelled_StopsEarly()
    {
        using var fixture = new ScanFixture();
        for (var i = 0; i < 100; i++)
        {
            fixture.Directory.CreateFile($"file-{i:D3}.wav", sizeInBytes: 20_000, fill: (byte)(i % 250 + 1));
        }

        await fixture.ScanAsync();

        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<HashProgress>(p =>
        {
            if (p.Status == JobStatus.Running && p.HashedCount >= 5)
            {
                cancellation.Cancel();
            }
        });

        var result = await fixture.HashAsync(progress, cancellation.Token).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Cancelled, result.Status);

        var hashed = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Count(f => f.FileHash is not null);
        Assert.True(hashed < 100, $"取消后不应该算完全部文件，实际算了 {hashed} 个。");
    }

    [Fact]
    public async Task Hash_UnknownLibrary_FailsWithoutThrowing()
    {
        using var fixture = new ScanFixture();

        var result = await fixture.Hasher
            .HashAsync(new HashRequest { LibraryId = 999999 })
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
    }

    [Fact]
    public async Task Hash_EmptyLibrary_CompletesWithNothingToDo()
    {
        using var fixture = new ScanFixture();

        var result = await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(0, result.HashedCount);
    }

    /// <summary>算 Hash 只能读文件，绝对不能修改它。</summary>
    [Fact]
    public async Task Hash_DoesNotModifyFilesOnDisk()
    {
        using var fixture = new ScanFixture();

        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 8192, fill: 6);
        var beforeLength = new FileInfo(path).Length;
        var beforeTime = File.GetLastWriteTimeUtc(path);
        var beforeBytes = File.ReadAllBytes(path);

        await fixture.ScanAsync();
        await fixture.HashAsync().WaitAsync(Timeout);

        Assert.Equal(beforeLength, new FileInfo(path).Length);
        Assert.Equal(beforeTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(beforeBytes, File.ReadAllBytes(path));
    }
}
