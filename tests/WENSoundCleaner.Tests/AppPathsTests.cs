using WENSoundCleaner.Core;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 数据目录规划测试。
/// 确保程序数据放在 E 盘，而不是 C 盘，并且与程序代码目录分离。
/// </summary>
public class AppPathsTests
{
    [Fact]
    public void Default_DataRoot_Follows_The_Documented_Precedence()
    {
        // 不再断言"一定是 E 盘"：换台没有 E 盘的机器，那条断言只会误报。
        // 现在断言的是**规则本身**，任何机器上都成立。
        var paths = AppPaths.Default;
        var overridden = Environment.GetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable);

        if (!string.IsNullOrWhiteSpace(overridden))
        {
            Assert.Equal(overridden.Trim(), paths.DataRoot);
            return;
        }

        if (Directory.Exists(@"E:\"))
        {
            Assert.Equal(@"E:\WEN Sound Cleaner Data", paths.DataRoot);
            return;
        }

        // 没有 E 盘：必须落在非系统盘；只有整机仅剩系统盘时才允许降级到 LocalApplicationData。
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var onSystemDrive = paths.DataRoot.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.True(
            !onSystemDrive || paths.DataRoot.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase),
            $"没有 E 盘时，数据根不应落在系统盘上（当前：{paths.DataRoot}）。");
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
