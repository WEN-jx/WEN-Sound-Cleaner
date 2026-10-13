#:project ../../src/WENSoundCleaner.Core/WENSoundCleaner.Core.csproj

// ============================================================
// 把【指定的】数据库升级到当前结构版本（v1 → v2）。
//
// 这是一个【显式】的验证工具：必须手动传 --database <路径>，
// 不传就直接退出。它不会去找默认路径，也不会自己去猜真实库在哪。
//
// 为什么需要它：
//   真实库有 53 万行，不能等到「启动界面时顺便升级」才发现问题。
//   先用这个工具在【副本】上跑一遍，确认升级在真实数据上确实
//   「一行不少、列都补上、版本号正确」，再去动真身。
//
// 用法（先在副本上验证）：
//   dotnet run .workbuddy-ai/tools/migrate-database.cs -- --database "E:\Temp\copy.db"
//
// ⚠️ 它会【写】你给它的那个文件（ALTER TABLE + PRAGMA user_version）。
//    所以它只做这一件事，而且要求路径必须显式给出。
// ============================================================

using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;

var databasePath = ReadArgument(args, "--database");

if (string.IsNullOrWhiteSpace(databasePath))
{
    Console.WriteLine("用法：--database <数据库文件路径>");
    Console.WriteLine("本工具会把这个文件升级到当前结构版本，必须显式指定路径。");
    return 2;
}

databasePath = Path.GetFullPath(databasePath);

if (!File.Exists(databasePath))
{
    Console.WriteLine($"文件不存在：{databasePath}");
    return 2;
}

Console.WriteLine($"数据库：{databasePath}");
Console.WriteLine($"大小  ：{new FileInfo(databasePath).Length:N0} 字节");
Console.WriteLine();

Console.WriteLine("========== 升级前 ==========");
Report(databasePath);

var service = new DatabaseService(databasePath);
service.Initialize();

// 连接池会把文件占住，释放掉才能让外面的校验脚本正常打开
SqliteConnection.ClearAllPools();

Console.WriteLine();
Console.WriteLine("========== 升级后 ==========");
Report(databasePath);

Console.WriteLine();
Console.WriteLine("完成。");

return 0;

static void Report(string path)
{
    using var connection = new SqliteConnection(
        new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
    connection.Open();

    Console.WriteLine($"  user_version : {Scalar(connection, "PRAGMA user_version;")}");

    var tables = Query(
        connection,
        "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;");
    Console.WriteLine($"  用户表       : {tables.Count} 张 -> {string.Join(", ", tables)}");

    var indexes = Query(
        connection,
        "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%' ORDER BY name;");
    Console.WriteLine($"  索引         : {indexes.Count} 个");

    foreach (var table in tables)
    {
        Console.WriteLine($"  {table,-12} : {Scalar(connection, $"SELECT COUNT(*) FROM {table};")} 行");
    }

    Console.WriteLine($"  Files.Bitrate    存在 : {ColumnExists(connection, "Files", "Bitrate")}");
    Console.WriteLine($"  Operations.FileCount 存在 : {ColumnExists(connection, "Operations", "FileCount")}");

    // 关键：升级不能改变已有数据的可读性
    var hashed = Scalar(connection, "SELECT COUNT(*) FROM Files WHERE FileHash IS NOT NULL;");
    Console.WriteLine($"  FileHash 非空         : {hashed}");
}

static bool ColumnExists(SqliteConnection connection, string table, string column)
{
    using var command = connection.CreateCommand();
    command.CommandText = $"PRAGMA table_info({table});";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

static string Scalar(SqliteConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar()?.ToString() ?? "(null)";
}

static List<string> Query(SqliteConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var result = new List<string>();
    while (reader.Read())
    {
        result.Add(reader.GetString(0));
    }

    return result;
}

static string? ReadArgument(string[] arguments, string name)
{
    for (var index = 0; index < arguments.Length - 1; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}
