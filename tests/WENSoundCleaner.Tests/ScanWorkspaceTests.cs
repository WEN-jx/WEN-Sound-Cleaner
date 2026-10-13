using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 扫描工作区的测试。
///
/// 这一层是「33 万条记录不爆内存」的关键：
///   · 「见过哪些路径」放在临时表里，而不是内存里的 HashSet；
///   · 临时表只存在于那一个连接上，连接一关就没了，绝不写进正式数据库文件。
/// </summary>
public class ScanWorkspaceTests
{
    [Fact]
    public async Task Scan_DoesNotLeaveAnyTemporaryTableBehind()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");
        fixture.Directory.CreateFile("b.wav");

        await fixture.ScanAsync();

        // 正式数据库里只应该有这几张用户表
        // （sqlite_sequence 是 SQLite 自己为 AUTOINCREMENT 维护的内部表，不算）
        // ⚠️ FileAssetMap 是 v3 起的身份映射表（Platform 接入），
        //    它【不是】扫描用的临时表 —— 扫描自己的临时表在 temp. 库里（见下面几行）。
        Assert.Equal(
            new[] { "FileAssetMap", "Files", "Libraries", "Operations" },
            fixture.Database.GetTableNames()
                .Where(n => !n.StartsWith("sqlite_", StringComparison.Ordinal))
                .OrderBy(n => n));

        // 换一个连接看：临时表根本不存在
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM temp._scan_seen;";

        Assert.Throws<SqliteException>(() => command.ExecuteScalar());
    }

    [Fact]
    public async Task Scan_CanRunTwiceWithoutTemporaryTablePollution()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("a.wav");

        await fixture.ScanAsync();
        var second = await fixture.ScanAsync();

        // 第二次扫描如果沿用了上一次的临时表，这里就会变成 0 而不是 1
        Assert.Equal(1, second.SkippedCount);
        Assert.Equal(0, second.MissingCount);
    }

    [Fact]
    public void ScanWorkspace_Find_ReturnsNullForUnknownPath()
    {
        using var fixture = new ScanFixture();

        using var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id);

        Assert.Null(workspace.Find(@"E:\definitely\not\there.wav"));
    }

    [Fact]
    public void ScanWorkspace_Find_ReturnsExistingRecord()
    {
        using var fixture = new ScanFixture();
        var path = fixture.Directory.CreateFile("a.wav", sizeInBytes: 1234);

        // 直接往数据库里写一条，再用工作区查出来
        var normalized = PathHelper.Normalize(path);
        fixture.Db.AddFile(new FileModel
        {
            LibraryId = fixture.Library.Id,
            FullPath = normalized,
            Filename = "a.wav",
            Extension = ".wav",
            FileSize = 1234,
            ModifiedTime = new DateTime(2026, 1, 1),
            Status = FileStatuses.Active,
        });

        using var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id);
        var found = workspace.Find(normalized);

        Assert.NotNull(found);
        Assert.Equal(1234L, found!.Value.FileSize);
        Assert.Equal(new DateTime(2026, 1, 1), found.Value.ModifiedTime);
        Assert.Equal(FileStatuses.Active, found.Value.Status);
    }

    [Fact]
    public void ScanWorkspace_DisposeWithoutFlush_RollsBackPendingWrites()
    {
        using var fixture = new ScanFixture();

        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id, commitBatchSize: 1000))
        {
            var path = @"E:\fake\a.wav";
            workspace.MarkSeen(path);
            workspace.InsertNew(path, "a.wav", ".wav", 1024, DateTime.Now);

            // 故意不 Flush 就直接 Dispose —— 未提交的批次应该被回滚
        }

        Assert.Empty(fixture.Db.GetFilesByLibrary(fixture.Library.Id));
    }

    [Fact]
    public void ScanWorkspace_Flush_MakesWritesVisibleToOtherConnections()
    {
        using var fixture = new ScanFixture();

        using var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id, commitBatchSize: 1);

        var path = @"E:\fake\a.wav";
        workspace.MarkSeen(path);
        workspace.InsertNew(path, "a.wav", ".wav", 1024, DateTime.Now);

        // commitBatchSize = 1，每次写操作之后都已经提交
        using var other = fixture.Database.OpenConnection();
        using var command = other.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Files;";

        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task ScanWorkspace_MarkMissing_OnlyTouchesActiveFilesNotSeen()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("keep.wav");
        fixture.Directory.CreateFile("gone.wav");
        fixture.Directory.CreateFile("unreadable.wav");

        await fixture.ScanAsync();

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        var unreadable = files.Single(f => f.Filename == "unreadable.wav");
        fixture.Db.MarkFileUnreadable(unreadable.Id);

        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            workspace.MarkSeen(files.Single(f => f.Filename == "keep.wav").FullPath);
            workspace.Flush();

            Assert.Equal(1, workspace.MarkMissing());
        }

        var after = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(FileStatuses.Active, after.Single(f => f.Filename == "keep.wav").Status);
        Assert.Equal(FileStatuses.Missing, after.Single(f => f.Filename == "gone.wav").Status);

        // UNREADABLE 不是「文件没了」，MarkMissing 不能碰它
        Assert.Equal(FileStatuses.Unreadable, after.Single(f => f.Filename == "unreadable.wav").Status);
    }

    [Fact]
    public void ScanWorkspace_MarkMissing_EmptySeenSet_MarksEverythingMissing()
    {
        using var fixture = new ScanFixture();
        var path = fixture.Directory.CreateFile("a.wav");
        var normalized = PathHelper.Normalize(path);

        fixture.Db.AddFile(new FileModel
        {
            LibraryId = fixture.Library.Id,
            FullPath = normalized,
            Filename = "a.wav",
            Extension = ".wav",
            FileSize = 1024,
            ModifiedTime = DateTime.Now,
            Status = FileStatuses.Active,
        });

        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            // 一条都没 MarkSeen：相当于目录空了，所有记录都该变成 MISSING
            Assert.Equal(1, workspace.MarkMissing());
        }

        Assert.Equal(
            FileStatuses.Missing,
            fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single().Status);
    }

    [Fact]
    public async Task ScanWorkspace_SeenPathsAreCaseInsensitive()
    {
        using var fixture = new ScanFixture();
        fixture.Directory.CreateFile("MixedCase.wav");

        await fixture.ScanAsync();

        var file = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single();

        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            // 用全大写再 MarkSeen 一次，仍然应该被认成「见过」
            workspace.MarkSeen(file.FullPath.ToUpperInvariant());
            workspace.Flush();

            Assert.Equal(0, workspace.MarkMissing());
        }

        Assert.Equal(
            FileStatuses.Active,
            fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single().Status);
    }
}
