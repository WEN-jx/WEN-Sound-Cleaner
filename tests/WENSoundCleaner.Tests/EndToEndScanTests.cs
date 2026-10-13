using System.Text;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Query;
using Xunit.Abstractions;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 端到端验证：在一个真实的临时目录上跑完整流程
/// （扫描 → 算 Hash → 分页查询），并把结果打印出来方便人工核对。
///
/// 全程只使用临时目录和临时数据库，不碰任何真实音频库，
/// 也不碰 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
public class EndToEndScanTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealScan_OnTempDirectory_ProducesCorrectRecords()
    {
        using var fixture = new ScanFixture();

        // 造一棵有层次的目录树：5 种支持的格式 + 若干不支持的文件
        fixture.Directory.CreateFile("kick.wav", sizeInBytes: 1024, lastWriteTime: new DateTime(2026, 5, 1, 9, 0, 0));
        fixture.Directory.CreateFile("snare.WAV", sizeInBytes: 2048, lastWriteTime: new DateTime(2026, 5, 1, 9, 1, 0));
        fixture.Directory.CreateFile("notes.txt", sizeInBytes: 128);

        fixture.Directory.CreateFile(Path.Combine("drums", "hihat.aiff"), sizeInBytes: 4096, lastWriteTime: new DateTime(2026, 5, 2, 10, 0, 0));
        fixture.Directory.CreateFile(Path.Combine("drums", "tom.aif"), sizeInBytes: 4096);

        fixture.Directory.CreateFile(Path.Combine("pads", "warm.flac"), sizeInBytes: 8192, lastWriteTime: new DateTime(2026, 5, 3, 11, 0, 0));
        fixture.Directory.CreateFile(Path.Combine("pads", "pad.MP3"), sizeInBytes: 3072);

        fixture.Directory.CreateFile(Path.Combine("misc", "vocal.m4a"), sizeInBytes: 5120, lastWriteTime: new DateTime(2026, 5, 4, 12, 0, 0));
        fixture.Directory.CreateFile(Path.Combine("misc", "readme.md"), sizeInBytes: 64);

        // ---------- 第一次扫描 ----------
        var first = await fixture.ScanAsync();

        output.WriteLine("=========== 第一次扫描 ===========");
        output.WriteLine($"音频库      : {fixture.Library.Name}");
        output.WriteLine($"根目录      : {fixture.Library.RootPath}");
        output.WriteLine($"状态        : {first.Status}");
        output.WriteLine($"发现文件数  : {first.TotalFiles}");
        output.WriteLine($"新增/更新/跳过 : {first.AddedCount} / {first.UpdatedCount} / {first.SkippedCount}");
        output.WriteLine($"错误数      : {first.ErrorCount}");
        output.WriteLine($"耗时        : {first.Elapsed.TotalMilliseconds:F0} 毫秒");
        output.WriteLine("");
        output.WriteLine(DumpFiles(fixture.Db, fixture.Library.Id, fixture.Library.RootPath));

        Assert.Equal(JobStatus.Completed, first.Status);
        Assert.Equal(7, first.TotalFiles);
        Assert.Equal(7, first.AddedCount);
        Assert.Equal(0, first.ErrorCount);

        // ---------- 第二次扫描（全部未变化，应该全部跳过）----------
        var second = await fixture.ScanAsync();

        output.WriteLine("=========== 第二次扫描（增量）===========");
        output.WriteLine($"状态        : {second.Status}");
        output.WriteLine($"新增/更新/跳过 : {second.AddedCount} / {second.UpdatedCount} / {second.SkippedCount}");
        output.WriteLine($"标记丢失    : {second.MissingCount}");
        output.WriteLine("");

        Assert.Equal(7, second.SkippedCount);
        Assert.Equal(0, second.AddedCount);

        // ---------- 改一个文件、删一个文件，再扫一次 ----------
        var changed = fixture.Directory.Combine(Path.Combine("drums", "hihat.aiff"));
        File.WriteAllBytes(changed, new byte[9999]);
        File.SetLastWriteTime(changed, new DateTime(2026, 9, 1, 0, 0, 0));

        var deleted = fixture.Directory.Combine(Path.Combine("pads", "pad.MP3"));
        File.Delete(deleted);

        var third = await fixture.ScanAsync();

        output.WriteLine("=========== 第三次扫描（改了 1 个、删了 1 个）===========");
        output.WriteLine($"状态        : {third.Status}");
        output.WriteLine($"新增/更新/跳过 : {third.AddedCount} / {third.UpdatedCount} / {third.SkippedCount}");
        output.WriteLine($"标记丢失    : {third.MissingCount}");
        output.WriteLine("");
        output.WriteLine(DumpFiles(fixture.Db, fixture.Library.Id, fixture.Library.RootPath));

        Assert.Equal(1, third.UpdatedCount);
        Assert.Equal(1, third.MissingCount);
        Assert.Equal(5, third.SkippedCount);

        // ---------- 校验数据库里的最终状态 ----------
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        // 记录一条都不能少：删掉的文件只是变成 MISSING，不是删除记录
        Assert.Equal(7, files.Count);

        var hihat = files.Single(f => f.Filename == "hihat.aiff");
        Assert.Equal(9999L, hihat.FileSize);
        Assert.Equal(FileStatuses.Active, hihat.Status);

        var pad = files.Single(f => f.Filename == "pad.MP3");
        Assert.Equal(FileStatuses.Missing, pad.Status);

        // 扩展名统一为小写带点
        Assert.All(files, f => Assert.Equal(f.Extension, f.Extension.ToLowerInvariant()));
        Assert.All(files, f => Assert.StartsWith(".", f.Extension));

        // 扫描阶段这些字段必须全部为 null
        Assert.All(files, f =>
        {
            Assert.Null(f.Duration);
            Assert.Null(f.SampleRate);
            Assert.Null(f.BitDepth);
            Assert.Null(f.Channels);
            Assert.Null(f.Format);
            Assert.Null(f.FileHash);
        });

        Assert.Equal(6, files.Count(f => f.Status == FileStatuses.Active));

        // ---------- 算 Hash ----------
        var hashed = await fixture.HashAsync();

        output.WriteLine("=========== 计算 Hash ===========");
        output.WriteLine($"状态        : {hashed.Status}");
        output.WriteLine($"待处理/成功 : {hashed.TotalCount} / {hashed.HashedCount}");
        output.WriteLine($"读取字节    : {hashed.ProcessedBytes}");
        output.WriteLine($"错误数      : {hashed.ErrorCount}");
        output.WriteLine($"耗时        : {hashed.Elapsed.TotalMilliseconds:F0} 毫秒");
        output.WriteLine("");
        output.WriteLine(DumpFiles(fixture.Db, fixture.Library.Id, fixture.Library.RootPath));

        // 只有 6 个 ACTIVE 文件需要算 Hash（pad.MP3 是 MISSING，读不到）
        Assert.Equal(JobStatus.Completed, hashed.Status);
        Assert.Equal(6, hashed.TotalCount);
        Assert.Equal(6, hashed.HashedCount);
        Assert.Equal(0, hashed.ErrorCount);

        var hashedFiles = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.All(
            hashedFiles.Where(f => f.Status == FileStatuses.Active),
            f => Assert.NotNull(f.FileHash));
        Assert.Null(hashedFiles.Single(f => f.Filename == "pad.MP3").FileHash);

        // ---------- 分页查询 ----------
        var page1 = await fixture.Files.GetFilesAsync(new FileQuery
        {
            LibraryId = fixture.Library.Id,
            Page = 1,
            PageSize = 3,
            SortBy = FileSortField.Filename,
        });

        output.WriteLine("=========== 分页查询（每页 3 条）===========");
        output.WriteLine($"第 {page1.Page} / {page1.TotalPages} 页，共 {page1.TotalCount} 条，本页 {page1.Items.Count} 条");
        foreach (var item in page1.Items)
        {
            output.WriteLine($"  {item.Filename}");
        }

        Assert.Equal(7, page1.TotalCount);
        Assert.Equal(3, page1.TotalPages);
        Assert.Equal(3, page1.Items.Count);
        Assert.True(page1.HasNext);
        Assert.False(page1.HasPrevious);
    }

    private static string DumpFiles(DatabaseService database, long libraryId, string rootPath)
    {
        var builder = new StringBuilder();
        builder.AppendLine("数据库中 Files 表的记录：");
        builder.AppendLine("  Id | 状态       | 扩展名 |    大小 | 修改时间            | Hash(前 12 位) | 相对路径");

        foreach (var file in database.GetFilesByLibrary(libraryId))
        {
            var relative = Path.GetRelativePath(rootPath, file.FullPath);
            var hash = file.FileHash is { Length: >= 12 } value ? value[..12] : "—";

            builder.AppendLine(
                $"  {file.Id,2} | {file.Status,-10} | {file.Extension,-6} | {file.FileSize,7} | " +
                $"{file.ModifiedTime:yyyy-MM-dd HH:mm:ss} | {hash,-14} | {relative}");
        }

        return builder.ToString();
    }
}
