// 【必须显式写】这个文件也会被 WENSoundCleaner.UiTests（net10.0-windows + UseWPF）
// 以链接方式编译。WPF 项目的隐式 using 集合里没有 System.IO，
// 少这一行链接过去就会一片 CS0103（Path / Directory 全都不存在）。
// 对 net10.0 那个项目来说这一行只是重复了隐式导入，不产生任何警告。
using System.IO;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 测试专用的临时数据库。
///
/// 每个实例在系统临时目录下创建独立的文件夹，测试结束后整个删掉。
/// 绝对不会读写 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
public sealed class TempDatabase : IDisposable
{
    /// <summary>
    /// 测试库统一使用的 SQLite journal 模式。
    ///
    /// ============================================================
    /// 【为什么测试必须显式设成 memory】
    /// ============================================================
    /// 本机第三方安全软件把删除 API 挂钩到了回收站。SQLite 在默认的
    /// <c>delete</c> 模式下，【每个写事务】都会在磁盘上建一个 <c>.db-journal</c>
    /// 再把它删掉 —— 这次删除由 SQLite 原生代码发起，同样被挂钩拦下。
    ///
    /// 后果实测：一次全量测试就能往回收站里塞进十几万条 <c>.db-journal</c>
    /// （占全部测试残留的 95% 以上）。而 <c>memory</c> 模式下 journal 只存在于内存里，
    /// 磁盘上从头到尾不产生这个文件，也就没有东西可以被搬进回收站。
    ///
    /// 选 <c>memory</c> 而不是 <c>off</c>：两者都不产生磁盘 journal，
    /// 但 <c>memory</c> 仍然保留事务回滚语义（回滚在内存里完成），
    /// 而 <c>off</c> 会让回滚失效、崩溃时数据库可能损坏 ——
    /// 测试里仍然有大量「显式回滚 / 事务中途抛异常」的用例，必须保持真实语义。
    ///
    /// ⚠️ 这是【连接级】设置：每个新开的连接都要重新设一遍，
    /// 所以 <see cref="DatabaseService"/> 在每一处开连接的地方都会执行它。
    /// </summary>
    public const string JournalMode = "memory";

    public TempDatabase()
    {
        RootDirectory = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerTests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(RootDirectory);

        DatabaseFilePath = Path.Combine(RootDirectory, "test.db");

        // 安全网：万一将来有人改错了默认路径，这里会立刻拦下来，
        // 避免测试把真实数据库当成临时库用。
        if (string.Equals(
                Path.GetFullPath(DatabaseFilePath),
                Path.GetFullPath(AppPaths.Default.DatabaseFile),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("测试不能使用真实数据库文件。");
        }

        Service = new DatabaseService(DatabaseFilePath, JournalMode);
    }

    /// <summary>临时根目录。</summary>
    public string RootDirectory { get; }

    /// <summary>临时数据库文件路径。</summary>
    public string DatabaseFilePath { get; }

    /// <summary>被测的数据库服务。</summary>
    public DatabaseService Service { get; }

    /// <summary>打开一个直连的 SQLite 连接，供测试直接检查表结构等底层状态。</summary>
    public SqliteConnection OpenConnection() => Service.OpenConnection();

    /// <summary>查询数据库中全部用户表的名称。</summary>
    public IReadOnlyList<string> GetTableNames()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";

        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>读取 SQLite 的结构版本号。</summary>
    public long GetSchemaVersion()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>查询数据库中全部用户索引的名称（排除 SQLite 自动创建的）。</summary>
    public IReadOnlyList<string> GetIndexNames()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%' ORDER BY name;";

        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>直接执行一条 SQL。仅供测试制造特殊状态（例如把统计信息丢掉）。</summary>
    public void Execute(string sql)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (TryDeleteRootDirectory())
        {
            return;
        }

        // 删不掉，几乎总是因为连接池里还留着指向这个文件的空闲连接
        // （Microsoft.Data.Sqlite 默认开启连接池，Dispose 只是把连接还给池）。
        //
        // ============================================================
        // 【为什么这里不能用 SqliteConnection.ClearAllPools()】
        // ============================================================
        // ClearAllPools 是【进程级】的：它会把这个进程里所有空闲的池化连接
        // 一并关掉 —— 包括【别的测试】正在用的那些。
        //
        // 这曾经造成过一次非常难查的偶发失败：某个测试收尾时清了全局池，
        // 恰好打断另一个测试正在跑的 ANALYZE，sqlite_stat1 没被建出来，
        // 于是 Analyze_IsIdempotent 里「前后两次快照」对不上，随机失败。
        //
        // ClearPool 只清【这一个连接串】对应的池。每个 TempDatabase 都有
        // 自己的临时路径，连接串天然不同，所以不可能清到别人的池。
        // 注意连接串必须由 DatabaseService 提供：自己拼一个「差不多」的字符串
        // 会指向另一个池，清不掉而且不报错。
        using (var connection = Service.OpenConnection())
        {
            SqliteConnection.ClearPool(connection);
        }

        TryDeleteRootDirectory();
    }

    private bool TryDeleteRootDirectory()
    {
        // 走 RealDelete 而不是 Directory.Delete：这台机器上后者会把整个临时库
        // （.db + 一堆 .db-journal）搬进 Windows 回收站，磁盘空间一点没释放。
        // 详见 RealDelete 上的实测表。
        //
        // RealDelete 自己吞掉「删不掉」的异常，所以这里要靠「目录还在不在」判断成败 ——
        // 删不掉几乎总是因为连接池里还有空闲连接握着这个 .db（见 Dispose 里的说明）。
        RealDelete.DirectoryTree(RootDirectory);

        return !Directory.Exists(RootDirectory);
    }
}
