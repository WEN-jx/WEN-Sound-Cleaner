using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 数据库服务测试。全部使用 <see cref="TempDatabase"/> 提供的临时数据库，
/// 不会污染 E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db。
/// </summary>
public class DatabaseServiceTests
{
    // ============================================================
    // 1. 数据库首次创建成功
    // ============================================================
    [Fact]
    public void Initialize_CreatesDatabaseWithAllTables()
    {
        using var db = new TempDatabase();

        db.Service.Initialize();

        Assert.True(File.Exists(db.DatabaseFilePath), "数据库文件应该被创建。");

        var tables = db.GetTableNames();
        Assert.Contains("Libraries", tables);
        Assert.Contains("Files", tables);
        Assert.Contains("Operations", tables);

        // v3 起新增的身份映射表（Platform 接入用）。
        Assert.Contains("FileAssetMap", tables);

        Assert.Equal(3L, db.GetSchemaVersion());
    }

    // ============================================================
    // 2. 重复初始化成功
    // ============================================================
    [Fact]
    public void Initialize_CanBeCalledRepeatedly()
    {
        using var db = new TempDatabase();

        db.Service.Initialize();
        db.Service.Initialize();
        db.Service.Initialize();

        var tables = db.GetTableNames();
        Assert.Contains("Libraries", tables);
        Assert.Contains("Files", tables);
        Assert.Contains("Operations", tables);
        Assert.Equal(3L, db.GetSchemaVersion());
    }

    [Fact]
    public void Initialize_DoesNotEraseExistingData()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        db.Service.Initialize();

        Assert.NotNull(db.Service.GetLibraryById(libraryId));
    }

    // ============================================================
    // 3. 新增 Library 成功
    // ============================================================
    [Fact]
    public void AddLibrary_InsertsLibraryAndReturnsId()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        var library = NewLibrary();
        var id = db.Service.AddLibrary(library);

        Assert.True(id > 0);
        Assert.Equal(id, library.Id);

        var loaded = db.Service.GetLibraryById(id);
        Assert.NotNull(loaded);
        Assert.Equal("测试音频库", loaded.Name);
        Assert.Equal(@"E:\TestLibrary", loaded.RootPath);
        Assert.NotEqual(default, loaded.CreatedTime);
        Assert.NotEqual(default, loaded.UpdatedTime);
    }

    // ============================================================
    // 4. 新增 File 成功
    // ============================================================
    [Fact]
    public void AddFile_InsertsFileAndReturnsId()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        var file = NewFile(libraryId);
        var id = db.Service.AddFile(file);

        Assert.True(id > 0);
        Assert.Equal(id, file.Id);

        var loaded = db.Service.GetFileById(id);
        Assert.NotNull(loaded);
        Assert.Equal(libraryId, loaded.LibraryId);
        Assert.Equal(@"E:\TestLibrary\a.wav", loaded.FullPath);
        Assert.Equal("a.wav", loaded.Filename);
        Assert.Equal(".wav", loaded.Extension);
        Assert.Equal(12345L, loaded.FileSize);
        Assert.Equal(FileStatuses.Active, loaded.Status);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, 678), loaded.ModifiedTime);
    }

    // ============================================================
    // 5. Duration / Sample Rate / Bit Depth / Channels 可以为 NULL
    // ============================================================
    [Fact]
    public void AddFile_AllowsNullAudioMetadata()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        var file = NewFile(libraryId);
        file.Duration = null;
        file.SampleRate = null;
        file.BitDepth = null;
        file.Channels = null;
        file.Format = null;
        file.FileHash = null;

        var id = db.Service.AddFile(file);

        var loaded = db.Service.GetFileById(id);
        Assert.NotNull(loaded);
        Assert.Null(loaded.Duration);
        Assert.Null(loaded.SampleRate);
        Assert.Null(loaded.BitDepth);
        Assert.Null(loaded.Channels);
        Assert.Null(loaded.Format);
        Assert.Null(loaded.FileHash);
    }

    [Fact]
    public void AddFile_StoresAudioMetadataWhenProvided()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        var file = NewFile(libraryId);
        file.Duration = 12.345;
        file.SampleRate = 48000;
        file.BitDepth = 24;
        file.Channels = 2;
        file.Format = "WAV";
        file.FileHash = "ABC123";

        var id = db.Service.AddFile(file);

        var loaded = db.Service.GetFileById(id);
        Assert.NotNull(loaded);
        Assert.Equal(12.345, loaded.Duration);
        Assert.Equal(48000, loaded.SampleRate);
        Assert.Equal(24, loaded.BitDepth);
        Assert.Equal(2, loaded.Channels);
        Assert.Equal("WAV", loaded.Format);
        Assert.Equal("ABC123", loaded.FileHash);
    }

    // ============================================================
    // 6. 查询数据成功
    // ============================================================
    [Fact]
    public void Queries_ReturnInsertedData()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        var libraryId = db.Service.AddLibrary(NewLibrary());
        db.Service.AddFile(NewFile(libraryId, @"E:\TestLibrary\a.wav"));
        db.Service.AddFile(NewFile(libraryId, @"E:\TestLibrary\b.wav"));

        var libraries = db.Service.GetLibraries();
        Assert.Single(libraries);
        Assert.Equal(libraryId, libraries[0].Id);

        var files = db.Service.GetFilesByLibrary(libraryId);
        Assert.Equal(2, files.Count);
        Assert.Equal(@"E:\TestLibrary\a.wav", files[0].FullPath);
        Assert.Equal(@"E:\TestLibrary\b.wav", files[1].FullPath);

        Assert.Empty(db.Service.GetFilesByLibrary(libraryId + 999));
        Assert.Null(db.Service.GetFileById(999999));
        Assert.Null(db.Service.GetLibraryById(999999));
    }

    [Fact]
    public void UpdateFileStatus_ChangesStatusAndRefreshesUpdatedTime()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());
        var fileId = db.Service.AddFile(NewFile(libraryId));

        var before = db.Service.GetFileById(fileId)!;

        var updated = db.Service.UpdateFileStatus(fileId, FileStatuses.Missing);

        Assert.True(updated);
        var after = db.Service.GetFileById(fileId)!;
        Assert.Equal(FileStatuses.Missing, after.Status);
        Assert.True(after.UpdatedTime >= before.UpdatedTime);

        // 更新不存在的 Id 应该返回 false，而不是抛异常
        Assert.False(db.Service.UpdateFileStatus(999999, FileStatuses.Missing));
    }

    [Fact]
    public void AddOperation_InsertsLogRow()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        var operation = new OperationModel
        {
            BatchId = "batch-001",
            OperationType = "MOVE_TO_RECYCLE_BIN",
            OriginalPath = @"E:\TestLibrary\a.wav",
            TargetPath = @"E:\$Recycle.Bin\xxx",
            FileStatus = FileStatuses.Deleted,
            FileSize = 12345,
            Note = "测试日志",
        };

        var id = db.Service.AddOperation(operation);

        Assert.True(id > 0);
        Assert.Equal(id, operation.Id);

        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT BatchId, OperationType, OriginalPath, TargetPath, FileStatus, FileSize, Note
            FROM Operations
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("batch-001", reader.GetString(0));
        Assert.Equal("MOVE_TO_RECYCLE_BIN", reader.GetString(1));
        Assert.Equal(@"E:\TestLibrary\a.wav", reader.GetString(2));
        Assert.Equal(@"E:\$Recycle.Bin\xxx", reader.GetString(3));
        Assert.Equal(FileStatuses.Deleted, reader.GetString(4));
        Assert.Equal(12345L, reader.GetInt64(5));
        Assert.Equal("测试日志", reader.GetString(6));
    }

    // ============================================================
    // 7. 数据重新打开后仍然存在
    // ============================================================
    [Fact]
    public void Data_PersistsAfterReopeningDatabase()
    {
        using var db = new TempDatabase();

        long libraryId;
        long fileId;

        // 第一次打开：写入数据后释放
        {
            var first = new DatabaseService(db.DatabaseFilePath, TempDatabase.JournalMode);
            first.Initialize();
            libraryId = first.AddLibrary(NewLibrary());
            fileId = first.AddFile(NewFile(libraryId));

            // 只清【这一个数据库】的连接池，模拟「彻底关掉再重开」。
            //
            // 不能用 SqliteConnection.ClearAllPools()：它是进程级的，
            // 会顺带关掉别的测试正在用的空闲连接，造成难以复现的偶发失败。
            using var connection = first.OpenConnection();
            SqliteConnection.ClearPool(connection);
        }

        // 第二次打开：同一文件，应该能读到之前的数据
        {
            var second = new DatabaseService(db.DatabaseFilePath, TempDatabase.JournalMode);
            second.Initialize();

            var library = second.GetLibraryById(libraryId);
            Assert.NotNull(library);
            Assert.Equal(@"E:\TestLibrary", library.RootPath);

            var file = second.GetFileById(fileId);
            Assert.NotNull(file);
            Assert.Equal(@"E:\TestLibrary\a.wav", file.FullPath);
            Assert.Equal(12345L, file.FileSize);
        }
    }

    // ============================================================
    // 8. 外键约束有效
    // ============================================================
    [Fact]
    public void ForeignKey_RejectsFileWithUnknownLibrary()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        var file = NewFile(libraryId: 9999);

        var ex = Assert.Throws<SqliteException>(() => db.Service.AddFile(file));
        Assert.Contains("FOREIGN KEY", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ForeignKey_CascadeDeletesFilesWhenLibraryIsRemoved()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());
        db.Service.AddFile(NewFile(libraryId));
        db.Service.AddFile(NewFile(libraryId, @"E:\TestLibrary\b.wav"));

        Assert.Equal(2, db.Service.GetFilesByLibrary(libraryId).Count);

        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM Libraries WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", libraryId);
            command.ExecuteNonQuery();
        }

        // 级联删除生效：音频库没了，它下面的文件记录也应该一起没了
        Assert.Empty(db.Service.GetFilesByLibrary(libraryId));
    }

    [Fact]
    public void UniqueIndex_RejectsDuplicatePathInSameLibrary()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());
        db.Service.AddFile(NewFile(libraryId, @"E:\TestLibrary\a.wav"));

        var duplicate = NewFile(libraryId, @"E:\TestLibrary\a.wav");

        var ex = Assert.Throws<SqliteException>(() => db.Service.AddFile(duplicate));
        Assert.Contains("UNIQUE", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================
    // 9. Status 约束有效
    // ============================================================
    [Fact]
    public void Status_CheckConstraint_RejectsInvalidStatusOnInsert()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        var file = NewFile(libraryId);
        file.Status = "NOT_A_REAL_STATUS";

        var ex = Assert.Throws<SqliteException>(() => db.Service.AddFile(file));
        Assert.Contains("CHECK", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Status_CheckConstraint_RejectsInvalidStatusOnUpdate()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());
        var fileId = db.Service.AddFile(NewFile(libraryId));

        var ex = Assert.Throws<SqliteException>(
            () => db.Service.UpdateFileStatus(fileId, "NOT_A_REAL_STATUS"));
        Assert.Contains("CHECK", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 状态没有被改坏
        Assert.Equal(FileStatuses.Active, db.Service.GetFileById(fileId)!.Status);
    }

    [Fact]
    public void Status_CheckConstraint_AcceptsAllDefinedStatuses()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();
        var libraryId = db.Service.AddLibrary(NewLibrary());

        var index = 0;
        foreach (var status in FileStatuses.All)
        {
            var file = NewFile(libraryId, $@"E:\TestLibrary\status-{index++}.wav");
            file.Status = status;

            var id = db.Service.AddFile(file);

            Assert.Equal(status, db.Service.GetFileById(id)!.Status);
        }
    }

    // ============================================================
    // 测试数据构造
    // ============================================================
    private static LibraryModel NewLibrary(string rootPath = @"E:\TestLibrary") => new()
    {
        Name = "测试音频库",
        RootPath = rootPath,
    };

    private static FileModel NewFile(long libraryId, string fullPath = @"E:\TestLibrary\a.wav") => new()
    {
        LibraryId = libraryId,
        FullPath = fullPath,
        Filename = Path.GetFileName(fullPath),
        Extension = Path.GetExtension(fullPath),
        FileSize = 12345,
        ModifiedTime = new DateTime(2026, 1, 2, 3, 4, 5, 678),
        Status = FileStatuses.Active,
    };
}
