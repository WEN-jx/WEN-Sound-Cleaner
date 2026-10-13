using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 结构升级（v1 → v2 → v3）的回归测试。
///
/// ============================================================
/// 【为什么这一个文件值得单独存在】
/// ============================================================
/// v2 只加了两列、v3 只加了一张 <c>FileAssetMap</c> 表（Platform 接入的身份映射），
/// 看上去都是小事。但它们是【唯一】会去改用户真实库结构的代码 ——
/// 而且真实库里有 53 万行不能丢的数据。
///
/// 更要紧的是：这里防的不是「加列/加表失败」，而是
/// 【「版本号说已经是最新的，列/表却不在」这个静默状态】。
/// 一旦进入那个状态，所有「要不要升级」的判断都会认为不用升，
/// 于是这个库永远缺列，而且没有任何报错。所以有一条测试专门伪造这个状态，
/// 要求 Initialize 必须能自己修好。
///
/// ⚠️ 本文件里写死的 <c>2L</c> / <c>3L</c> 是【产品当前的结构版本】，
///    它会随产品演进变化（v2 → v3 就改过一次）。这不是「放宽断言」：
///    断言守的始终是「Initialize 之后库的版本 == 产品声明的版本」，
///    只是那个版本号本身按设计前进了。
///
/// 这些测试全部在 <see cref="TempDatabase"/> 的临时目录里跑，
/// 绝不碰 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
public class SchemaMigrationTests
{
    /// <summary>
    /// v1 时代的建表脚本，原样抄下来当夹具。
    ///
    /// 故意【不】引用 <c>DatabaseSchema</c>：夹具必须是「历史事实的快照」，
    /// 如果它跟着产品代码一起变，那这些测试就永远测不出升级问题 ——
    /// 因为「老库长什么样」会被悄悄改成「新库长什么样」。
    /// </summary>
    private const string Version1Schema = """
        CREATE TABLE IF NOT EXISTS Libraries (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            Name        TEXT    NOT NULL,
            RootPath    TEXT    NOT NULL COLLATE NOCASE,
            CreatedTime TEXT    NOT NULL,
            UpdatedTime TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS UX_Libraries_RootPath ON Libraries (RootPath);

        CREATE TABLE IF NOT EXISTS Files (
            Id           INTEGER PRIMARY KEY AUTOINCREMENT,
            LibraryId    INTEGER NOT NULL,
            FullPath     TEXT    NOT NULL COLLATE NOCASE,
            Filename     TEXT    NOT NULL,
            Extension    TEXT    NOT NULL,
            FileSize     INTEGER NOT NULL,
            ModifiedTime TEXT    NOT NULL,
            Duration     REAL        NULL,
            SampleRate   INTEGER     NULL,
            BitDepth     INTEGER     NULL,
            Channels     INTEGER     NULL,
            Format       TEXT        NULL,
            FileHash     TEXT        NULL,
            Status       TEXT    NOT NULL DEFAULT 'ACTIVE',
            CreatedTime  TEXT    NOT NULL,
            UpdatedTime  TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS UX_Files_LibraryId_FullPath ON Files (LibraryId, FullPath);
        CREATE INDEX IF NOT EXISTS IX_Files_LibraryId ON Files (LibraryId);
        CREATE INDEX IF NOT EXISTS IX_Files_FileHash  ON Files (FileHash);
        CREATE INDEX IF NOT EXISTS IX_Files_Status    ON Files (Status);

        CREATE TABLE IF NOT EXISTS Operations (
            Id            INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId       TEXT    NOT NULL,
            OperationType TEXT    NOT NULL,
            OperatedTime  TEXT    NOT NULL,
            OriginalPath  TEXT        NULL,
            TargetPath    TEXT        NULL,
            FileStatus    TEXT        NULL,
            FileSize      INTEGER     NULL,
            Note          TEXT        NULL
        );
        CREATE INDEX IF NOT EXISTS IX_Operations_BatchId      ON Operations (BatchId);
        CREATE INDEX IF NOT EXISTS IX_Operations_OperatedTime ON Operations (OperatedTime);

        PRAGMA user_version = 1;
        """;

    // ============================================================
    // 1. 老库升级：两列都补上，版本号跟着走
    // ============================================================
    [Fact]
    public void Initialize_UpgradesVersion1Database_ByAddingBothColumns()
    {
        using var db = new TempDatabase();
        CreateVersion1Database(db);

        Assert.False(ColumnExists(db, "Files", "Bitrate"));
        Assert.False(ColumnExists(db, "Operations", "FileCount"));
        Assert.Equal(1L, db.GetSchemaVersion());

        db.Service.Initialize();

        Assert.True(ColumnExists(db, "Files", "Bitrate"), "升级后 Files.Bitrate 必须存在。");
        Assert.True(ColumnExists(db, "Operations", "FileCount"), "升级后 Operations.FileCount 必须存在。");
        Assert.Equal(3L, db.GetSchemaVersion());
    }

    // ============================================================
    // 2. 升级绝不能丢数据
    // ============================================================
    [Fact]
    public void Initialize_Upgrade_KeepsExistingRowsUntouched()
    {
        using var db = new TempDatabase();
        CreateVersion1Database(db);

        db.Execute(
            """
            INSERT INTO Libraries (Id, Name, RootPath, CreatedTime, UpdatedTime)
            VALUES (1, '老库', 'H:\SFX', '2026-01-01 00:00:00.000', '2026-01-01 00:00:00.000');

            INSERT INTO Files (
                LibraryId, FullPath, Filename, Extension, FileSize, ModifiedTime,
                Duration, SampleRate, BitDepth, Channels, Format, FileHash,
                Status, CreatedTime, UpdatedTime)
            VALUES (
                1, 'H:\SFX\Pack\a.wav', 'a.wav', '.wav', 1234, '2026-01-02 03:04:05.000',
                NULL, NULL, NULL, NULL, NULL, 'ABC123',
                'ACTIVE', '2026-01-01 00:00:00.000', '2026-01-01 00:00:00.000');

            INSERT INTO Operations (
                BatchId, OperationType, OperatedTime, OriginalPath, TargetPath,
                FileStatus, FileSize, Note)
            VALUES (
                'batch-old', 'MOVE_TO_RECYCLE_BIN', '2026-01-03 00:00:00.000',
                'H:\SFX\Pack\b.wav', NULL, 'DELETED', 4321, '历史记录');
            """);

        db.Service.Initialize();

        // 老数据一行不少、值不变
        Assert.Equal(1, CountRows(db, "Libraries"));
        Assert.Equal(1, CountRows(db, "Files"));
        Assert.Equal(1, CountRows(db, "Operations"));

        var file = db.Service.GetFileById(1);
        Assert.NotNull(file);
        Assert.Equal("H:\\SFX\\Pack\\a.wav", file!.FullPath);
        Assert.Equal("ABC123", file.FileHash);
        Assert.Equal(1234, file.FileSize);

        // 新列对老行是 NULL —— 不是 0，也不是随便一个默认值
        Assert.Null(file.Bitrate);
    }

    // ============================================================
    // 3. 【核心】版本号已经说自己是 v2，但列其实不在 —— 必须自愈
    //
    //    这正是「建表脚本顺手写版本号」会造成的坏状态：
    //    升级逻辑如果只看版本号，就会认为无事可做，
    //    于是这个库永远缺列，而且永远不报错。
    // ============================================================
    [Fact]
    public void Initialize_SelfHeals_WhenVersionSaysNewerButColumnsAreMissing()
    {
        using var db = new TempDatabase();
        CreateVersion1Database(db);

        // 伪造坏状态：表还是 v1 的样子，版本号却已经写了 2
        db.Execute("PRAGMA user_version = 2;");
        Assert.Equal(2L, db.GetSchemaVersion());
        Assert.False(ColumnExists(db, "Files", "Bitrate"));

        db.Service.Initialize();

        Assert.True(ColumnExists(db, "Files", "Bitrate"), "版本号说谎时也必须把列补上。");
        Assert.True(ColumnExists(db, "Operations", "FileCount"));
    }

    // ============================================================
    // 4. 重复初始化不会因为「列已经存在」而报错
    // ============================================================
    [Fact]
    public void Initialize_OnAlreadyUpgradedDatabase_IsANoOp()
    {
        using var db = new TempDatabase();
        CreateVersion1Database(db);

        db.Service.Initialize();
        db.Service.Initialize();
        db.Service.Initialize();

        Assert.Equal(3L, db.GetSchemaVersion());
        Assert.Equal(1, CountColumn(db, "Files", "Bitrate"));

        // 索引集合也不能因为升级而变化
        Assert.Equal(
            [
                "IX_Files_FileHash",
                "IX_Files_LibraryId",
                "IX_Files_Status",
                "IX_Operations_BatchId",
                "IX_Operations_OperatedTime",
                "UX_FileAssetMap_AssetId",
                "UX_FileAssetMap_PlatformAssetId",
                "UX_Files_LibraryId_FullPath",
                "UX_Libraries_RootPath",
            ],
            db.GetIndexNames());
    }

    // ============================================================
    // 4.5 「已经是最新版本」的库，重复 Initialize 不能改动文件一个字节
    //
    // ============================================================
    // 【为什么这条必须存在】
    // ============================================================
    // PRAGMA user_version = N 即使写进去的值和原来一样，也会改写数据库
    // 第 1 页的头部（file change counter / version-valid-for）。
    //
    // 后果是：用户数据一个字节都没动，但「程序被启动过一次」这件事
    // 变成能从 .db 文件的 SHA-256 上看出来 —— 而
    // 「正式库绝不能被程序自己改动」是这个项目的底线，
    // 「启动前后正式库指纹一致」也是封板验收里要报的一条。
    //
    // 实测：在 372,097,024 字节的正式库上，那一句无条件的 PRAGMA
    //       会改动 3 个字节（全部落在页 1 头部，offset 27 / 92-99）。
    //
    // ⚠️ 这条测试断言的是【文件字节】，不是「版本号还是 2」——
    //    后者在修复前也是成立的（见上面那条 IsANoOp 测试），
    //    所以它测不出这个问题。只有比字节才测得到。
    // ============================================================
    [Fact]
    public void Initialize_OnAlreadyUpToDateDatabase_DoesNotTouchTheFileAtAll()
    {
        using var db = new TempDatabase();

        // 先建到当前版本，并让所有写入落盘。
        db.Service.Initialize();
        Assert.Equal(3L, db.GetSchemaVersion());

        var before = ReadAllBytesShared(db.DatabaseFilePath);

        db.Service.Initialize();
        db.Service.Initialize();
        db.Service.Initialize();

        var after = ReadAllBytesShared(db.DatabaseFilePath);

        Assert.Equal(before.Length, after.Length);

        var differing = new List<int>();
        for (var index = 0; index < before.Length; index++)
        {
            if (before[index] != after[index])
            {
                differing.Add(index);
            }
        }

        Assert.True(
            differing.Count == 0,
            $"重复 Initialize 改动了数据库文件的 {differing.Count} 个字节"
            + $"（前几个偏移：{string.Join(", ", differing.Take(8))}）。"
            + "已经在当前版本上的库，初始化必须是零写入。");

        // 顺带确认版本号和结构确实还是对的 —— 否则「零写入」可能是
        // 「什么都没做」换来的。
        Assert.Equal(3L, db.GetSchemaVersion());
        Assert.Equal(9, db.GetIndexNames().Count);
    }

    // ============================================================
    // 5. 升级后的老库和全新的库，行为必须完全一样
    //
    //    两边的列【物理顺序】其实不同（ALTER ADD COLUMN 加在最后，
    //    而新建库按 DDL 的位置），所以这一条同时在守
    //    「所有查询都是显式列名、不依赖物理顺序」这件事。
    // ============================================================
    [Fact]
    public void UpgradedDatabase_BehavesExactlyLikeAFreshOne()
    {
        using var upgraded = new TempDatabase();
        CreateVersion1Database(upgraded);
        upgraded.Service.Initialize();

        using var fresh = new TempDatabase();
        fresh.Service.Initialize();

        foreach (var database in new[] { upgraded, fresh })
        {
            var libraryId = database.Service.AddLibrary(new LibraryModel
            {
                Name = "库",
                RootPath = @"H:\SFX",
                CreatedTime = new DateTime(2026, 1, 1),
                UpdatedTime = new DateTime(2026, 1, 1),
            });

            var fileId = database.Service.AddFile(new FileModel
            {
                LibraryId = libraryId,
                FullPath = @"H:\SFX\Pack\a.wav",
                Filename = "a.wav",
                Extension = ".wav",
                FileSize = 480_000,
                ModifiedTime = new DateTime(2026, 1, 2),
                Duration = 5.0,
                SampleRate = 48_000,
                BitDepth = 24,
                Channels = 2,
                Format = "WAV",
                Bitrate = 1_536,
                FileHash = "HASH-A",
                Status = FileStatuses.Active,
                CreatedTime = new DateTime(2026, 1, 1),
                UpdatedTime = new DateTime(2026, 1, 1),
            });

            // 六个 metadata 字段全部原样读回来
            var read = database.Service.GetFileById(fileId);
            Assert.NotNull(read);
            Assert.Equal(5.0, read!.Duration);
            Assert.Equal(48_000, read.SampleRate);
            Assert.Equal(24, read.BitDepth);
            Assert.Equal(2, read.Channels);
            Assert.Equal("WAV", read.Format);
            Assert.Equal(1_536, read.Bitrate);
        }
    }

    // ============================================================
    // 6. Operations.FileCount 能写能读（整包删除的汇总行靠它）
    // ============================================================
    [Fact]
    public void Operations_FileCount_RoundTrips()
    {
        using var db = new TempDatabase();
        CreateVersion1Database(db);
        db.Service.Initialize();

        db.Service.AddOperation(new OperationModel
        {
            BatchId = "batch-1",
            OperationType = OperationTypes.MovePackageToRecycleBin,
            OperatedTime = new DateTime(2026, 1, 3),
            OriginalPath = @"H:\SFX\Pack",
            FileSize = 999,
            FileCount = 124,
        });

        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT FileCount FROM Operations WHERE OperationType = 'MOVE_PACKAGE_TO_RECYCLE_BIN';";

        Assert.Equal(124L, (long)command.ExecuteScalar()!);
    }

    // ============================================================
    // 夹具辅助
    // ============================================================

    private static void CreateVersion1Database(TempDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = Version1Schema;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 按【共享读写】的方式把数据库文件整个读出来。
    ///
    /// ⚠️ 不能用 <c>File.ReadAllBytes</c>：它内部按 <c>FileShare.Read</c> 打开，
    ///    也就是「不许别人写」。而 SQLite 的连接池此刻正拿着这个文件的可写句柄，
    ///    于是直接抛 IOException —— 那不是「文件坏了」，只是共享模式不兼容。
    ///    这里显式允许别人同时读写，读到的就是磁盘上真实的内容。
    /// </summary>
    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        return buffer.ToArray();
    }

    private static bool ColumnExists(TempDatabase database, string table, string column)
        => CountColumn(database, table, column) > 0;

    private static int CountColumn(TempDatabase database, string table, string column)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();

        // 表名来自测试内部的字面量，不含用户输入
        command.CommandText = $"PRAGMA table_info({table});";

        using var reader = command.ExecuteReader();
        var count = 0;
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    private static int CountRows(TempDatabase database, string table)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (int)(long)command.ExecuteScalar()!;
    }
}
