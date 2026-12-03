using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Platform;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// T1 / T2 / T3 / T8：身份生成、移动身份保持、内容身份、迁移不变量。
///
/// ============================================================
/// 【这一组测试守的是施工单第四节「资产身份兼容」】
/// ============================================================
/// 核心命题只有一句：**身份与位置必须分开**。
/// 一个文件的「它是谁」不能因为它搬了个家就变 —— 否则 Platform 那边
/// 会看到一个资产凭空消失、另一个资产凭空出现，用户标签 / 收藏全丢。
///
/// ⚠️ 全部在临时库上跑，绝不碰 E:\WEN Sound Cleaner Data 下的真实库。
/// </summary>
public sealed class AssetIdentityTests
{
    // ============================================================
    // T1：身份生成 —— 全量覆盖 + 全库唯一 + UUIDv7 格式
    // ============================================================

    [Fact]
    public void Backfill_CoversEveryFile_WithUniqueValidAssetIds()
    {
        using var fixture = new PlatformTaskFixture();
        var db = fixture.Db;

        // 造 200 条文件记录：一半有哈希、一半没有。
        var expectedIds = new HashSet<long>();
        for (var i = 0; i < 200; i++)
        {
            var hash = i % 2 == 0 ? HashOf(i) : null;
            var (fileId, _) = fixture.AddMappedFile($@"C:\lib\track{i:D3}.wav", hash);
            expectedIds.Add(fileId);
        }

        // 先清空映射，让 BackfillMappings 从头建立一遍（模拟 53.7 万行的真实场景）。
        ExecuteSql(fixture, "DELETE FROM FileAssetMap;");
        Assert.Equal(0, fixture.AssetMap.CountMappings());

        var result = fixture.AssetMap.BackfillMappings(batchSize: 64);

        Assert.Equal(200, result.ScannedFiles);
        Assert.Equal(200, result.NewlyMapped);
        Assert.Equal(0, result.AlreadyMapped);
        Assert.True(result.IsComplete);
        Assert.Equal(200, fixture.AssetMap.CountMappings());

        // 逐条：每条文件记录都要能查到身份，且格式合法、互不相同。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fileId in expectedIds)
        {
            var assetId = fixture.AssetMap.TryGetAssetId(fileId);
            Assert.NotNull(assetId);
            Assert.True(AssetIdentity.IsValidAssetId(assetId), $"不是合法 AssetId：{assetId}");
            Assert.True(seen.Add(assetId!), $"AssetId 重复：{assetId}");
        }

        Assert.Equal(200, seen.Count);
    }

    [Fact]
    public void Backfill_IsIdempotent_SecondRunAddsNothing()
    {
        using var fixture = new PlatformTaskFixture();
        for (var i = 0; i < 50; i++)
        {
            fixture.AddMappedFile($@"C:\lib\a{i}.wav");
        }

        ExecuteSql(fixture, "DELETE FROM FileAssetMap;");

        var first = fixture.AssetMap.BackfillMappings(batchSize: 16);
        Assert.Equal(50, first.NewlyMapped);

        var snapshot = Snapshot(fixture);

        var second = fixture.AssetMap.BackfillMappings(batchSize: 16);
        Assert.Equal(0, second.NewlyMapped);
        Assert.Equal(50, second.AlreadyMapped);

        // ⭐ 幂等的判据不是「返回 0」，而是「一条身份都没被改写」。
        Assert.Equal(snapshot, Snapshot(fixture));
    }

    // ============================================================
    // T2：移动 / 重命名后身份保持
    // ============================================================

    [Fact]
    public void ReassignMapping_KeepsAssetId_WhenFileMovesToNewRecord()
    {
        using var fixture = new PlatformTaskFixture();

        // 移动的实现是「新路径插一条记录 + 老记录删掉」，
        // 所以身份必须从旧记录【转移】到新记录，而不是重新生成。
        var (oldFileId, oldAssetId) = fixture.AddMappedFile(@"C:\lib\before.wav", HashOf(1));

        var (newFileId, _) = fixture.AddMappedFile(@"C:\lib\sub\after.wav", HashOf(1));

        // 新记录默认自带一个新身份（AddMappedFile 会建），先确认它确实不同。
        var newAssetIdBefore = fixture.AssetMap.TryGetAssetId(newFileId);
        Assert.NotNull(newAssetIdBefore);
        Assert.NotEqual(oldAssetId, newAssetIdBefore);

        // 目标已有映射 ⇒ 转移必须【拒绝】，且一个字段都不改。
        Assert.False(fixture.AssetMap.ReassignMapping(oldFileId, newFileId));
        Assert.Equal(oldAssetId, fixture.AssetMap.TryGetAssetId(oldFileId));
        Assert.Equal(newAssetIdBefore, fixture.AssetMap.TryGetAssetId(newFileId));

        // 把目标那条身份摘掉（模拟「新记录还没来得及建映射」），再转移。
        ExecuteSql(fixture, $"DELETE FROM FileAssetMap WHERE file_id = {newFileId};");

        Assert.True(fixture.AssetMap.ReassignMapping(oldFileId, newFileId));

        // ⭐ 核心断言：搬家之后 AssetId 一模一样。
        Assert.Equal(oldAssetId, fixture.AssetMap.TryGetAssetId(newFileId));

        // 老记录那条映射已经不在（身份是「转移」不是「复制」）。
        Assert.Null(fixture.AssetMap.TryGetAssetId(oldFileId));

        // 反查也仍然指向新记录。
        Assert.Equal(newFileId, fixture.AssetMap.TryGetFileId(oldAssetId));
    }

    [Fact]
    public void ReassignMapping_RefusesInvalidArguments_WithoutTouchingData()
    {
        using var fixture = new PlatformTaskFixture();
        var (fileId, assetId) = fixture.AddMappedFile(@"C:\lib\x.wav");

        Assert.False(fixture.AssetMap.ReassignMapping(fileId, fileId));   // 自己到自己
        Assert.False(fixture.AssetMap.ReassignMapping(0, fileId));         // 非法源
        Assert.False(fixture.AssetMap.ReassignMapping(fileId, -1));        // 非法目标

        Assert.Equal(assetId, fixture.AssetMap.TryGetAssetId(fileId));
    }

    // ============================================================
    // T3：内容身份
    // ============================================================

    [Theory]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    public void ToContentId_NormalizesToLowercaseSha256Prefix(string hash)
    {
        var contentId = AssetIdentity.ToContentId(hash);

        Assert.NotNull(contentId);
        Assert.StartsWith("sha256:", contentId);
        Assert.Equal("sha256:" + hash.ToLowerInvariant(), contentId);
        Assert.True(AssetIdentity.IsValidContentId(contentId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-hash")]
    [InlineData("abcd")]                                    // 太短
    [InlineData("z3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")] // 非 hex
    public void ToContentId_ReturnsNull_ForUnusableInput(string? hash)
    {
        // ⚠️ 关键：不抛异常。脏数据来自用户磁盘上的历史库，
        //    一条坏哈希不能让整批对账中断 —— 走 Pending 分支即可。
        Assert.Null(AssetIdentity.ToContentId(hash));
    }

    [Fact]
    public void RefreshContentId_UpdatesContent_ButNeverTouchesAssetId()
    {
        using var fixture = new PlatformTaskFixture();
        var (fileId, assetId) = fixture.AddMappedFile(@"C:\lib\content.wav");   // 无哈希

        Assert.Null(ReadContentId(fixture, fileId));

        fixture.AssetMap.RefreshContentId(fileId, HashOf(7));

        // 内容身份建立了……
        Assert.Equal("sha256:" + HashOf(7), ReadContentId(fixture, fileId));

        // ⭐ ……但实例身份一个字节都没动。
        //    这正是「同一个资产换了内容」与「换了一个资产」的区别：
        //    前者 AssetId 不变（Platform 用 AssetVersion 表达），后者才换 ID。
        Assert.Equal(assetId, fixture.AssetMap.TryGetAssetId(fileId));

        // 内容清空（例如文件被改动、哈希失效）也不能动 AssetId。
        fixture.AssetMap.RefreshContentId(fileId, null);
        Assert.Null(ReadContentId(fixture, fileId));
        Assert.Equal(assetId, fixture.AssetMap.TryGetAssetId(fileId));
    }

    [Fact]
    public void TwoCopiesOfSameContent_GetDistinctAssetIds_ButSameContentId()
    {
        using var fixture = new PlatformTaskFixture();

        // ⭐⭐ 这是最容易搞错的一条：同一个音效在库里存了两份。
        //     内容一样 ⇒ ContentId 相同；但它们是【两个资产】⇒ AssetId 必须不同。
        var hash = HashOf(42);
        var (firstFileId, firstAssetId) = fixture.AddMappedFile(@"C:\lib\copy-a.wav", hash);
        var (secondFileId, secondAssetId) = fixture.AddMappedFile(@"C:\lib\copy-b.wav", hash);

        Assert.NotEqual(firstAssetId, secondAssetId);
        Assert.NotEqual(firstFileId, secondFileId);

        Assert.Equal(ReadContentId(fixture, firstFileId), ReadContentId(fixture, secondFileId));
        Assert.NotNull(ReadContentId(fixture, firstFileId));
    }

    // ============================================================
    // T8：迁移不变量 —— 只加表，绝不动既有数据
    // ============================================================

    [Fact]
    public void MappingOperations_NeverChangeFilesRows()
    {
        using var fixture = new PlatformTaskFixture();
        var db = fixture.Db;

        for (var i = 0; i < 30; i++)
        {
            fixture.AddMappedFile($@"C:\lib\m{i}.wav", i % 3 == 0 ? HashOf(i) : null);
        }

        ExecuteSql(fixture, "DELETE FROM FileAssetMap;");

        var before = SnapshotFiles(db);

        fixture.AssetMap.BackfillMappings(batchSize: 8);

        // ⭐ Stage 2 的硬验收项：建立身份映射【绝不能】改动 Files 任何一行。
        Assert.Equal(30, before.Count);
        Assert.Equal(before, SnapshotFiles(db));
    }

    [Fact]
    public void FileAssetMap_HasNoForeignKey_SoIdentityOutlivesTheFile()
    {
        // 这条测试在 2026-12-03 被**反转**了。
        // 原来的断言是"删文件时映射必须跟着级联删除，别留孤儿"。
        // 那个设计会让"删库后重新添加同一目录"生成新的 asset_id，
        // Platform 侧看到的是"旧资产消失 + 新资产出现"，与「身份不可丢失」冲突。
        // 现在改为：映射独立存活。孤儿映射是**有意保留**的，不是脏数据
        // （file_id 是自增值、不复用，不会串到别的文件上）。
        using var fixture = new PlatformTaskFixture();
        var db = fixture.Db;

        var (fileId, assetId) = fixture.AddMappedFile(@"C://lib//cascade.wav");
        Assert.Equal(1, fixture.AssetMap.CountMappings());

        // 直接删 Files 行（生产里由库删除流程触发）。
        ExecuteSql(fixture, $"DELETE FROM Files WHERE Id = {fileId};");

        Assert.Equal(0, CountFilesWithId(db, fileId));
        Assert.Equal(1, fixture.AssetMap.CountMappings());
        Assert.Equal(fileId, fixture.AssetMap.TryGetFileId(assetId));
    }

    // ============================================================
    // 工具
    // ============================================================

    private static string HashOf(int seed)
    {
        // 造一个合法的 64 位小写十六进制串（不要求是真实文件哈希）。
        var s = $"{seed:x8}";
        return string.Concat(Enumerable.Repeat(s, 8))[..64];
    }

    /// <summary>直接执行一条 SQL（测试制造特殊状态用，绕过服务层）。</summary>
    private static void ExecuteSql(PlatformTaskFixture fixture, string sql)
    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? ReadContentId(PlatformTaskFixture fixture, long fileId)    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content_id FROM FileAssetMap WHERE file_id = $id;";
        command.Parameters.AddWithValue("$id", fileId);

        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (string)value;
    }

    private static Dictionary<long, string?> Snapshot(PlatformTaskFixture fixture)
    {
        var map = new Dictionary<long, string?>();
        foreach (var (fileId, assetId) in ReadAllMappings(fixture))
        {
            map[fileId] = assetId;
        }

        return map;
    }

    private static IReadOnlyList<(long FileId, string AssetId)> ReadAllMappings(PlatformTaskFixture fixture)
    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_id, asset_id FROM FileAssetMap ORDER BY file_id;";

        var rows = new List<(long, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        return rows;
    }

    private static long CountFilesWithId(DatabaseService db, long fileId)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Files WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", fileId);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static IReadOnlyList<string> SnapshotFiles(DatabaseService db)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT Id, LibraryId, FullPath, FileSize, COALESCE(FileHash, ''), Status "
            + "FROM Files ORDER BY Id;";

        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(string.Join(
                '|',
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return rows;
    }
}
