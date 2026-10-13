using System.IO;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 界面测试专用的临时数据根目录。
///
/// 只做一件事：给 <see cref="WENSoundCleaner.Core.AppPaths"/> 一个干净的、可以随便写的目录，
/// 结束后把 SQLite 连接池清掉再删干净 —— 保证永远碰不到真实数据库
/// （E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db）。
///
/// ============================================================
/// 【为什么清池必须限定到具体连接串】
/// ============================================================
/// 用 SqliteConnection.ClearAllPools() 也能删掉文件，但它是【进程级】的：
/// 会顺手关掉【别的测试】正在用的空闲连接。
///
/// Stage 6 新增的多个数据库测试是并行跑的，用全局清池就会出现
/// 「A 测试收尾，把 B 测试正在用的连接关了」这种偶发失败 ——
/// Core 测试项目里已经真的踩过一次（见 MEMORY.md）。
///
/// 所以这里改成 ClearPool：只清【这一个数据库】对应的池。
/// 连接串必须来自 DatabaseService（唯一来源），自己拼一个「差不多」的
/// 字符串会清错池，而且不会报错 —— 问题会被静默吞掉。
/// </summary>
internal sealed class TempDataRoot : IDisposable
{
    /// <summary>
    /// 界面测试建库时统一使用的 journal 模式，与 Core 测试保持一致。
    ///
    /// 界面测试的临时库同样是「建 → 写 → 删」的一次性产物，
    /// 默认的 <c>delete</c> 模式会为每个写事务在磁盘上建一个 <c>.db-journal</c>，
    /// 而本机的安全软件会把每次删除搬进回收站。详见 <see cref="TempDatabase.JournalMode"/>。
    /// </summary>
    public const string JournalMode = TempDatabase.JournalMode;

    public TempDataRoot()
    {
        Root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerUiTests",
            "ui-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Root);
    }

    /// <summary>临时根目录，直接当数据根目录用。</summary>
    public string Root { get; }

    /// <summary>
    /// 这个临时目录里用到的数据库服务。
    /// 设置之后，Dispose 会针对它的连接串精确清池。
    /// </summary>
    public DatabaseService? Database { get; set; }

    public void Dispose()
    {
        if (Database is not null)
        {
            using var connection = Database.OpenConnection();
            SqliteConnection.ClearPool(connection);
        }

        // 文件句柄的释放不一定是瞬时的，给它几次机会再放弃。
        // 走 RealDelete 而不是 Directory.Delete：这台机器上后者会把整棵目录树
        // 搬进回收站（详见 RealDelete 上的实测表）。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                RealDelete.DirectoryTree(Root);

                if (!Directory.Exists(Root))
                {
                    return;
                }

                Thread.Sleep(50);
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }

        // 临时目录清理失败不应该让测试变成失败
    }
}
