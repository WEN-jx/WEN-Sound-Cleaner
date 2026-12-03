using Microsoft.Data.Sqlite;
using WEN.Audio.Contracts;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 闭环 4 的回归测试：资产身份映射必须活过"删库"，以及接入层真的报 1.4。
///
/// 测试库一律建在 <c>E:\Temp\wen-cleaner-verify\</c>，不落 C 盘、不碰真实库
/// （真实库路径在构造时就被拦下）。
/// </summary>
public sealed class PlatformSchemaTests : IDisposable
{
    private const string TestRoot = @"E:\Temp\wen-cleaner-verify";

    private readonly string _directory;

    public PlatformSchemaTests()
    {
        _directory = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private DatabaseService CreateDatabase()
    {
        var path = Path.Combine(_directory, "test.db");

        // 安全网：绝不允许测试指到真实库上。
        if (string.Equals(
                Path.GetFullPath(path),
                Path.GetFullPath(AppPaths.Default.DatabaseFile),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("测试不能用真实数据库。");
        }

        var service = new DatabaseService(path, "memory");
        service.Initialize();
        return service;
    }

    private static long SeedLibraryWithFile(DatabaseService db, string root, string fileName)
    {
        var libraryId = db.AddLibrary(new LibraryModel
        {
            Name = "身份测试库",
            RootPath = root,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });

        var fullPath = Path.Combine(root, fileName);
        db.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = fullPath,
            Filename = Path.GetFileName(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = 1024,
            ModifiedTime = new DateTime(2026, 1, 2),
            FileHash = "hash-" + fileName,
            Status = FileStatuses.Active,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });

        return libraryId;
    }

    private static void InsertMapping(DatabaseService db, long fileId, string assetId)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO FileAssetMap (file_id, asset_id, platform_asset_id, content_id, mapped_at) " +
            "VALUES ($file, $asset, NULL, NULL, $at);";
        command.Parameters.AddWithValue("$file", fileId);
        command.Parameters.AddWithValue("$asset", assetId);
        command.Parameters.AddWithValue("$at", "2026-01-01 00:00:00.000");
        command.ExecuteNonQuery();
    }

    private static int CountMappings(DatabaseService db)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM FileAssetMap;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Fact]
    public void FileAssetMap_Has_No_Foreign_Key_To_Files()
    {
        var db = CreateDatabase();

        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_list(FileAssetMap);";
        using var reader = command.ExecuteReader();

        // 有外键就说明 DDL 又挂回去了——那会把"删库丢身份"的缺陷带回来。
        Assert.False(reader.Read(), "FileAssetMap 不应再对 Files 设外键（尤其不能是 ON DELETE CASCADE）。");
    }

    [Fact]
    public void Deleting_A_Library_Keeps_The_Asset_Identity_Mapping()
    {
        var db = CreateDatabase();
        const string root = @"E:\Temp\wen-cleaner-verify\media";
        var libraryId = SeedLibraryWithFile(db, root, "kick.wav");

        var fileId = ReadSingleFileId(db);
        var assetId = Guid.CreateVersion7().ToString("D");
        InsertMapping(db, fileId, assetId);
        Assert.Equal(1, CountMappings(db));

        // 删库：Files 行会随 FK_Files_Libraries 级联删除……
        Assert.True(db.DeleteLibrary(libraryId));
        Assert.Equal(0, CountFiles(db));

        // ……但身份映射必须活着，否则重新添加同一目录会生成新 asset_id，
        // Platform 侧看到的是"旧资产消失 + 新资产出现"。
        Assert.Equal(1, CountMappings(db));

        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT asset_id FROM FileAssetMap WHERE file_id = $file;";
        command.Parameters.AddWithValue("$file", fileId);
        Assert.Equal(assetId, command.ExecuteScalar() as string);
    }

    private static long ReadSingleFileId(DatabaseService db)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Files LIMIT 1;";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static int CountFiles(DatabaseService db)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Files;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    // ---------------- 接入层：协议版本与能力声明 ----------------

    [Fact]
    public void Protocol_Version_Follows_The_Contract()
    {
        // 写死 "1.0" 曾让 Cleaner 在平台升到 1.4 后仍然报 1.0——
        // 这种漂移不报错，只会让新方法悄悄不可用。
        Assert.Equal(ProtocolVersions.Current, PlatformIntegrationOptions.ProtocolVersion);
        Assert.Equal("1.4", PlatformIntegrationOptions.ProtocolVersion);
    }

    [Fact]
    public void Integration_Declares_Capability_Read()
    {
        var names = PlatformIntegrationOptions.DeclaredCapabilityDeclarations
            .Select(d => d.Name)
            .ToList();

        Assert.Contains(CapabilityNames.CapabilityRead, names);
    }

    [Fact]
    public void Integration_Is_Still_Off_By_Default()
    {
        // 灰度开关必须保持默认关闭：Cleaner 首先是能独立运行的工具。
        Assert.False(new PlatformIntegrationOptions().Enabled);
    }
}
