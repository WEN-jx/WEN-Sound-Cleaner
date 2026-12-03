using WENSoundCleaner.Core;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 数据目录规划测试。
/// 确保程序数据放在 E 盘，而不是 C 盘，并且与程序代码目录分离。
/// </summary>
public class AppPathsTests
{
    [Fact]
    public void Default_DataRoot_ShouldBeOnDriveE()
    {
        var paths = AppPaths.Default;

        Assert.Equal(@"E:\WEN Sound Cleaner Data", paths.DataRoot);
        Assert.StartsWith(@"E:\", paths.DataRoot, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\", paths.DataRoot, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Default_DatabaseFile_ShouldBeInDatabaseSubfolder()
    {
        // 只断言"相对数据根的结构"，不写死盘符：
        // 换盘、换机器、或将来把数据根做成可配置，这条测试都不该失败。
        var paths = AppPaths.Default;

        Assert.Equal(Path.Combine(paths.DataRoot, "Database"), paths.DatabaseDirectory);
        Assert.Equal(Path.Combine(paths.DataRoot, "Database", "wensoundcleaner.db"), paths.DatabaseFile);
        Assert.Equal(Path.Combine(paths.DataRoot, "Logs"), paths.LogsDirectory);
        Assert.Equal(Path.Combine(paths.DataRoot, "Cache"), paths.CacheDirectory);
        Assert.Equal(Path.Combine(paths.DataRoot, "Backup"), paths.BackupDirectory);
    }

    [Fact]
    public void EnsureDirectoriesCreated_ShouldCreateAllFourDirectories()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerTests",
            "apppaths-" + Guid.NewGuid().ToString("N"));

        try
        {
            var paths = new AppPaths(tempRoot);
            paths.EnsureDirectoriesCreated();

            Assert.True(Directory.Exists(paths.DataRoot));
            Assert.True(Directory.Exists(paths.DatabaseDirectory));
            Assert.True(Directory.Exists(paths.LogsDirectory));
            Assert.True(Directory.Exists(paths.CacheDirectory));
            Assert.True(Directory.Exists(paths.BackupDirectory));

            // 重复调用不应该报错
            paths.EnsureDirectoriesCreated();
        }
        finally
        {
            // 走 RealDelete：这台机器上 Directory.Delete 会把整棵目录树搬进回收站，
            // 每次跑测试都往回收站里倒垃圾（详见 RealDelete 上的实测表）。
            RealDelete.DirectoryTree(tempRoot);
        }
    }
}
