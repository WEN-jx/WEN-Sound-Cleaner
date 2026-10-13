using System.IO;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 测试环境清理专项（Plan B）的三条守护测试。
///
/// ============================================================
/// 【背景：这台机器上「删掉」等于「搬进回收站」】
/// ============================================================
/// 本机第三方安全软件把 .NET 进程里的删除 API 挂钩重定向到了回收站。
/// 于是「测试跑完清理临时文件」这个动作，实际上变成了往回收站里搬东西 ——
/// 实测积了 18 万条 / 7.72 GB，其中 95% 以上是 SQLite 的 <c>.db-journal</c>。
///
/// Plan B 用两条修复堵住它：
///   · B-1：测试库统一用 <c>journal_mode = memory</c>，写事务不再在磁盘上建 journal；
///   · B-2：<see cref="RealDelete"/> 删目录改用 <c>FILE_FLAG_DELETE_ON_CLOSE</c>，
///          不再退回会被挂钩的 <c>Directory.Delete</c>。
///
/// 下面三条测试分别守住这两条修复，以及「生产默认行为没被改坏」这条红线。
/// </summary>
public sealed class TestEnvironmentCleanupTests
{
    // ============================================================
    // Test 1：测试库用 memory 模式，写事务不再产生 .db-journal
    // ============================================================
    /// <summary>
    /// <see cref="TempDatabase"/> 建出来的库必须跑在 <c>memory</c> 模式下，
    /// 并且【写事务进行到一半】的时候磁盘上也不该出现 <c>.db-journal</c>。
    ///
    /// 为什么要在「事务进行到一半」检查：
    ///   <c>delete</c> 模式下的 journal 文件是【短命】的 —— 事务一提交就被删掉。
    ///   所以「事务结束后磁盘上没有 journal」这句话在两种模式下都成立，
    ///   根本区分不出好坏。只有把检查点放在事务【提交之前】，才是真正的判据。
    ///
    /// 对照组（本测试后半段）：同一个库、显式用 <c>delete</c> 模式，
    /// 事务中途磁盘上【确实】有 <c>.db-journal</c> ——
    /// 这证明前面那条 <c>Assert.Empty</c> 不是恒真的空断言。
    /// </summary>
    [Fact]
    public void TempDatabase_UsesMemoryJournal_AndCreatesNoJournalFileMidTransaction()
    {
        // ── 正式组：TempDatabase 默认的 memory 模式 ──
        using (var db = new TempDatabase())
        {
            db.Service.Initialize();

            Assert.Equal("memory", ReadJournalMode(db.Service));

            using (db.Service.BeginBatch())
            {
                db.Service.AddLibrary(NewLibrary());

                // 事务还没提交。delete 模式下此刻磁盘上必然有 test.db-journal。
                Assert.Empty(Directory.GetFiles(db.RootDirectory, "*.db-journal", SearchOption.AllDirectories));
            }
        }

        // ── 对照组：显式用 delete 模式，证明确实能观察到 journal ──
        using (var control = new TempDatabase())
        {
            var controlService = new DatabaseService(control.DatabaseFilePath, "delete");
            controlService.Initialize();

            Assert.Equal("delete", ReadJournalMode(controlService));

            using (controlService.BeginBatch())
            {
                controlService.AddLibrary(NewLibrary());

                Assert.NotEmpty(Directory.GetFiles(control.RootDirectory, "*.db-journal", SearchOption.AllDirectories));
            }
        }
    }

    // ============================================================
    // Test 2（最重要）：不传 journalMode 时，默认行为一个字节都不许变
    // ============================================================
    /// <summary>
    /// 不给 <see cref="DatabaseService"/> 传 <c>journalMode</c> 时，
    /// 它必须仍然走 SQLite 的默认值 <c>delete</c>。
    ///
    /// 这条是 Plan B 的【红线测试】：B-1 加了一个可选参数，
    /// 如果实现时不小心把默认值写成了 <c>memory</c>，生产库就会在没人察觉的情况下
    /// 换掉 journal 模式（而生产库是用户真实数据，绝不能这么改）。
    ///
    /// ⚠️ 实现细节：这里【绝不能】碰 <c>db.Service</c>。
    /// 它和下面这个默认服务共用同一个连接串（同一个文件路径），
    /// 而 Microsoft.Data.Sqlite 的连接池是【按连接串分池】的 ——
    /// 一旦 <c>db.Service</c> 先开过连接，池里就会留下一条已经被设成 memory 的物理连接，
    /// 后面拿到的就是那条连接，测试会读出 memory 而不是 delete。
    /// </summary>
    [Fact]
    public void DatabaseService_WithoutJournalMode_KeepsSqliteDefault()
    {
        using var db = new TempDatabase();

        // 故意不传第二个参数 —— 走生产的默认路径
        var service = new DatabaseService(db.DatabaseFilePath);
        service.Initialize();

        Assert.Equal("delete", ReadJournalMode(service));
    }

    // ============================================================
    // Test 3：RealDelete 删目录不往回收站里放东西
    // ============================================================
    /// <summary>
    /// <see cref="RealDelete.DirectoryTree"/> 删掉一整棵目录树之后，
    /// 所在卷的回收站里 <c>$I</c> 条目数量必须【一个都不增加】。
    ///
    /// 为什么要专门测「目录」：
    ///   文件那条路径本来就用 <c>FILE_FLAG_DELETE_ON_CLOSE</c>，实测 0 条目；
    ///   出问题的是收尾的 <c>Directory.Delete(recursive: true)</c> —— 实测 +12 条。
    ///   B-2 把它换成了裸 <c>CreateFileW</c> + <c>FILE_FLAG_DELETE_ON_CLOSE</c>，
    ///   这条测试就是那个改动的护栏。
    ///
    /// 关于「回收站目录是扁平的」：一个卷的回收站里，
    /// 所有 <c>$I</c> / <c>$R</c> 都直接躺在 <c>&lt;卷&gt;\$Recycle.Bin&lt;SID&gt;\</c> 下面，
    /// 所以数一遍只是一个目录列举，不需要递归，开销可控。
    ///
    /// ============================================================
    /// 【判据为什么是「新增条目里有没有属于本次探针的」，而不是「$I 总数不变」】
    /// ============================================================
    /// ⚠️ 原来这里断言的是 <c>before == after</c>（回收站里 $I 的**绝对计数**不变）。
    /// 那是**错的** —— 它在全量并行运行时反复假失败：
    ///   · 本测试单独跑，永远通过；
    ///   · Core 全量并行跑，3/3 失败（实测 177,447 → 177,449）。
    ///
    /// 根因不是本测试，也不是 <see cref="RealDelete"/>：
    /// **回收站是按【卷】的，而本机的临时目录和回收站都在 E: 卷上** ⇒
    /// 并行跑的其他测试类（它们也在建/删临时文件、也会落回收站）
    /// 会在本测试的 before / after 两次采样之间往同一个回收站里放条目。
    ///
    /// 这正是本项目在 Plan B 期间就写进 memory 的那条教训：
    /// **「绝对计数不能当判据，只能按 $I 内嵌原始路径过滤归属」**。
    ///
    /// 所以现在只认一件事：**本次删除之后，回收站里【新增】的条目里，
    /// 有没有哪一条的原始路径落在探针目录下面**。
    /// 别人家的条目再多也不影响结论；而 <see cref="RealDelete"/> 一旦真的退化
    /// （例如退回 <c>Directory.Delete(recursive: true)</c>，实测 +12 条），
    /// 泄漏出来的条目原始路径必然在探针目录下 ⇒ 断言立刻变红。
    /// 断言没有被放宽，反而从「易受干扰」变成了「只认自己的账」。
    /// </summary>
    [Fact]
    public void RealDelete_DirectoryTree_AddsNoRecycleBinEntry()
    {
        var probeRoot = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerTests",
            "recycleprobe-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path.Combine(probeRoot, "sub", "deeper"));
        File.WriteAllText(Path.Combine(probeRoot, "a.txt"), "a");
        File.WriteAllText(Path.Combine(probeRoot, "sub", "b.txt"), "b");
        File.WriteAllText(Path.Combine(probeRoot, "sub", "deeper", "c.txt"), "c");

        try
        {
            var binFolders = FindRecycleBinFolders(probeRoot);

            // 这条测试是环境相关的（它存在的原因本身就是这台机器上的挂钩），
            // 找不到回收站说明环境不对，宁可明确失败也不要静默通过。
            Assert.NotEmpty(binFolders);

            var before = ListMetadataEntries(binFolders);

            RealDelete.DirectoryTree(probeRoot);

            Assert.False(Directory.Exists(probeRoot), "RealDelete 应该把整棵目录树真正删掉。");

            var after = ListMetadataEntries(binFolders);

            // 只解析【本次新增】的条目，并按 $I 内嵌的原始路径判断归属。
            // 并行测试往同一个回收站里放的条目会在这一步被排除掉。
            var leaked = new List<string>();

            foreach (var metadataPath in after)
            {
                if (before.Contains(metadataPath))
                {
                    continue;
                }

                var parsed = new RecycleBinParser().TryParse(metadataPath);

                if (parsed.Item is { } item
                    && item.OriginalPath.StartsWith(probeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    leaked.Add(item.OriginalPath);
                }
            }

            Assert.True(
                leaked.Count == 0,
                $"RealDelete 把探针目录送进了回收站（{leaked.Count} 条）：" +
                string.Join("; ", leaked));
        }
        finally
        {
            // 兜底：万一上面某条断言先炸了，也别把探针目录留在磁盘上
            RealDelete.DirectoryTree(probeRoot);
        }
    }

    // ============================================================
    // 辅助
    // ============================================================

    /// <summary>读一条由 <paramref name="service"/> 开出来的连接实际生效的 journal 模式。</summary>
    private static string ReadJournalMode(DatabaseService service)
    {
        using var connection = service.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";

        return (string)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 找出 <paramref name="probePath"/> 所在卷的回收站里、当前能读到的用户目录。
    ///
    /// 只做路径拼接和目录列举，不判断「哪个 SID 是我的」——
    /// 数所有能读到的用户目录更保守（别人的条目不会让增量变小）。
    /// </summary>
    private static IReadOnlyList<string> FindRecycleBinFolders(string probePath)
    {
        var volumeRoot = RecycleBinLayout.TryGetVolumeRoot(probePath);
        if (volumeRoot is null)
        {
            return [];
        }

        var binRoot = Path.Combine(volumeRoot, RecycleBinLayout.RecycleBinFolderName);
        if (!Directory.Exists(binRoot))
        {
            return [];
        }

        var folders = new List<string>();
        try
        {
            foreach (var sidFolder in Directory.EnumerateDirectories(binRoot))
            {
                folders.Add(sidFolder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 尽力而为：能读到几个算几个
        }

        return folders;
    }

    /// <summary>
    /// 列出这些回收站目录里全部 <c>$I</c> 条目的完整路径。
    ///
    /// ⚠️ 返回**集合**而不是计数：本测试的判据是「新增了哪些条目」，
    /// 而不是「总数变了没有」—— 后者会被并行测试的回收站活动污染
    /// （见 <see cref="RealDelete_DirectoryTree_AddsNoRecycleBinEntry"/> 的说明）。
    /// </summary>
    private static HashSet<string> ListMetadataEntries(IEnumerable<string> binFolders)
    {
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in binFolders)
        {
            try
            {
                foreach (var file in Directory.GetFiles(folder, RecycleBinLayout.MetadataPrefix + "*"))
                {
                    entries.Add(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 读不了就跳过：宁可少数，也不要把「读不到」当成「没有」
            }
        }

        return entries;
    }

    private static LibraryModel NewLibrary() => new()
    {
        Name = "测试音频库",
        RootPath = @"E:\TestLibrary",
    };
}
