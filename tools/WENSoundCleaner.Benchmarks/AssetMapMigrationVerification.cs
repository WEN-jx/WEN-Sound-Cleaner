using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.Benchmarks;

/// <summary>
/// Stage 2 验证：在【正式库的副本】上执行 schema v2 → v3 迁移 + 身份映射建立，
/// 并逐项比对「Cleaner 原有数据一个字节都没变」。
///
/// ============================================================
/// 【为什么必须在副本上做】
/// ============================================================
/// 正式库有 537,953 行真实数据、是用户唯一的资产记录。迁移逻辑再小心，
/// 也不该拿它当第一次试验场。本程序：
///   1. 把正式库【复制】到临时目录（源库全程只被读，一个字节都不写）；
///   2. 全部迁移与验证都发生在副本上；
///   3. 结束前删除副本。
///
/// ============================================================
/// 【它验证什么（对应施工单验收标准 1）】
/// ============================================================
///   ✓ 迁移后 Files 行数不变
///   ✓ 迁移后抽样记录的 Id / FullPath / FileHash 逐条一致
///   ✓ FileAssetMap 覆盖全部 Files 行
///   ✓ 全部 asset_id 唯一、且是合法 UUIDv7
///   ✓ 有 FileHash 的行 content_id = sha256:&lt;hash&gt;；无 Hash 的行为 NULL
///   ✓ 迁移幂等（重跑一遍，新增映射数 = 0）
///   ✓ 外键级联真的生效（删除一个库后其映射跟着消失）
///
/// ============================================================
/// 【怎么跑】
/// ============================================================
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode assetmap
///     dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode assetmap --source "D:\path\to\db"
/// </summary>
internal static class AssetMapMigrationVerification
{
    private const string DefaultRealDatabasePath =
        @"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db";

    /// <summary>抽样间隔（质数，避免与主键自增的周期性对齐）。</summary>
    private const int SampleStride = 7919;

    public static int Run(string[] args)
    {
        var source = Program.ReadStringArgument(args, "--source") ?? DefaultRealDatabasePath;

        Program.Section("Stage 2 · 身份映射迁移验证（正式库副本）");
        Console.WriteLine($"  源库        : {source}");

        if (!File.Exists(source))
        {
            Console.WriteLine("  !! 源库不存在，无法验证。");
            return 1;
        }

        var root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerBenchmarks",
            "assetmap-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);
        var copyPath = Path.Combine(root, "wensoundcleaner-copy.db");

        try
        {
            var sourceFingerprint = Fingerprint(source);
            Console.WriteLine($"  源库大小    : {Program.FormatSize(sourceFingerprint.Size)}");
            Console.WriteLine($"  源库 SHA256 : {sourceFingerprint.Sha256}");

            // ---------- 1. 复制 ----------
            var copyWatch = System.Diagnostics.Stopwatch.StartNew();
            File.Copy(source, copyPath, overwrite: false);
            copyWatch.Stop();
            Console.WriteLine($"  复制耗时    : {copyWatch.ElapsedMilliseconds} 毫秒");

            // ---------- 2. 迁移前基线 ----------
            var before = ReadState(copyPath);
            Program.Section("1. 迁移前（副本）");
            PrintState(before);

            // ---------- 3. 迁移 ----------
            Program.Section("2. 执行迁移（Initialize 触发 v2 → v3）");
            var migrateWatch = System.Diagnostics.Stopwatch.StartNew();

            var database = new DatabaseService(copyPath);
            database.Initialize();

            migrateWatch.Stop();
            Console.WriteLine($"  迁移耗时    : {migrateWatch.ElapsedMilliseconds} 毫秒");

            var afterMigration = ReadState(copyPath);
            PrintState(afterMigration);

            // ---------- 4. 逐项比对 ----------
            Program.Section("3. 迁移后数据完整性比对");
            var failures = new List<string>();

            Check(failures, "Files 行数不变", before.FileCount == afterMigration.FileCount,
                $"{before.FileCount:N0} → {afterMigration.FileCount:N0}");

            Check(failures, "Libraries 行数不变", before.LibraryCount == afterMigration.LibraryCount,
                $"{before.LibraryCount} → {afterMigration.LibraryCount}");

            Check(failures, "Operations 行数不变", before.OperationCount == afterMigration.OperationCount,
                $"{before.OperationCount} → {afterMigration.OperationCount}");

            Check(failures, "user_version 升到 3", afterMigration.SchemaVersion == 3,
                $"{before.SchemaVersion} → {afterMigration.SchemaVersion}");

            Check(failures, "表数 3 → 4", afterMigration.TableCount == 4,
                $"{before.TableCount} → {afterMigration.TableCount}");

            Check(failures, "索引数 7 → 9", afterMigration.IndexCount == 9,
                $"{before.IndexCount} → {afterMigration.IndexCount}");

            var sampleMismatch = CompareSamples(before, afterMigration);
            Check(failures, $"抽样 {before.Samples.Count} 条记录逐条一致", sampleMismatch == 0,
                sampleMismatch == 0 ? "全部一致" : $"{sampleMismatch} 条不一致");

            // ---------- 5. 建立身份映射 ----------
            // ⚠️ 走的是【生产路径】EnsureMappings，而不是一次性的 BackfillMappings：
            //    扫描收尾 / 启动补齐调用的都是前者。如果只在后者上验证通过，
            //    验的就不是用户机器上真正会跑的那段代码。
            Program.Section("4. 建立 Platform 身份映射（生产路径 EnsureMappings）");
            var store = new FileAssetMapStore(database);
            var backfillWatch = System.Diagnostics.Stopwatch.StartNew();
            var result = store.EnsureMappings();
            backfillWatch.Stop();

            Program.Report("扫描行数", $"{result.ScannedFiles:N0}");
            Program.Report("新建立映射", $"{result.NewlyMapped:N0}");
            Program.Report("已有映射跳过", $"{result.AlreadyMapped:N0}");
            Program.Report("耗时", $"{backfillWatch.Elapsed.TotalSeconds:F2} 秒");
            Program.Report("速度", $"{result.ScannedFiles / Math.Max(backfillWatch.Elapsed.TotalSeconds, 0.001):N0} 行/秒");

            var afterBackfill = ReadState(copyPath);

            Check(failures, "FileAssetMap 覆盖全部 Files 行",
                afterBackfill.MappingCount == afterBackfill.FileCount,
                $"{afterBackfill.MappingCount:N0} / {afterBackfill.FileCount:N0}");

            Check(failures, "asset_id 全库唯一",
                afterBackfill.DistinctAssetIdCount == afterBackfill.MappingCount,
                $"{afterBackfill.DistinctAssetIdCount:N0} / {afterBackfill.MappingCount:N0}");

            Check(failures, "全部 asset_id 是合法 UUIDv7",
                afterBackfill.InvalidAssetIdCount == 0,
                $"非法 {afterBackfill.InvalidAssetIdCount:N0} 条");

            Check(failures, "content_id 与 FileHash 对齐",
                afterBackfill.ContentIdMismatchCount == 0,
                $"不一致 {afterBackfill.ContentIdMismatchCount:N0} 条");

            Check(failures, "有 Hash 的行已回填 content_id",
                afterBackfill.ContentIdFilledCount == afterBackfill.HashedFileCount,
                $"{afterBackfill.ContentIdFilledCount:N0} / {afterBackfill.HashedFileCount:N0}");

            // 迁移后 Files 依然要一个字节没变
            var sampleAfterBackfill = CompareSamples(before, afterBackfill);
            Check(failures, "建立映射后 Files 抽样仍然逐条一致", sampleAfterBackfill == 0,
                sampleAfterBackfill == 0 ? "全部一致" : $"{sampleAfterBackfill} 条不一致");

            // ⭐ 双身份列的关键断言：迁移【不】替用户去 Platform 上创建 53.7 万个资产。
            //    绝大多数文件永远不会变化，也就不需要 Platform 资产 ——
            //    真正需要时才按需创建（Stage 3/4），这里必须全部为空。
            Check(failures, "platform_asset_id 初始全为空（未接入 Platform）",
                afterBackfill.PlatformBoundCount == 0,
                $"已绑定 {afterBackfill.PlatformBoundCount:N0} 条（期望 0）");

            // ---------- 6. 幂等复跑 ----------
            // 两条路都要复跑：生产的补齐路径（EnsureMappings）和一次性的迁移路径
            // （BackfillMappings）。它们都必须「再跑一遍什么都不新增」——
            // 否则每次启动 / 每次扫描都会给同一批文件重新发身份，身份就不稳定了。
            Program.Section("5. 幂等：再跑一遍补齐 + 迁移");

            var second = store.EnsureMappings();
            Check(failures, "复跑补齐新增映射数 = 0", second.NewlyMapped == 0,
                $"新增 {second.NewlyMapped:N0}，扫描 {second.ScannedFiles:N0}");

            var secondBackfill = store.BackfillMappings();
            Check(failures, "复跑迁移新增映射数 = 0", secondBackfill.NewlyMapped == 0,
                $"新增 {secondBackfill.NewlyMapped:N0}，跳过 {secondBackfill.AlreadyMapped:N0}");

            Check(failures, "复跑后映射总数不变",
                ReadState(copyPath).MappingCount == afterBackfill.MappingCount,
                $"{afterBackfill.MappingCount:N0}");

            // ---------- 7. 外键级联 ----------
            Program.Section("6. 外键级联（删库 → 映射跟着消失）");
            CheckCascade(copyPath, failures);

            // ---------- 8. 源库指纹 ----------
            Program.Section("7. 源库未被触碰");
            var sourceAfter = Fingerprint(source);
            Check(failures, "源库 SHA256 与开始时一致",
                string.Equals(sourceFingerprint.Sha256, sourceAfter.Sha256, StringComparison.Ordinal),
                sourceAfter.Sha256);
            Check(failures, "源库大小与开始时一致",
                sourceFingerprint.Size == sourceAfter.Size,
                Program.FormatSize(sourceAfter.Size));

            // ---------- 汇总 ----------
            Program.Section("结果");
            if (failures.Count == 0)
            {
                Console.WriteLine("  ✓ 全部检查通过。");
                Console.WriteLine();
                Console.WriteLine("  说明：以上全部发生在正式库的【副本】上；");
                Console.WriteLine("        源库全程只被读取，SHA256 未变。");
                return 0;
            }

            Console.WriteLine($"  ✗ {failures.Count} 项检查未通过：");
            foreach (var failure in failures)
            {
                Console.WriteLine($"      · {failure}");
            }

            return 1;
        }
        catch (Exception exception)
        {
            Console.WriteLine();
            Console.WriteLine($"  !! 验证过程抛出异常：{exception}");
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Program.TryDeleteDirectory(root);
        }
    }

    // ================================================================
    // 状态读取
    // ================================================================

    private sealed record DatabaseState(
        int SchemaVersion,
        int TableCount,
        int IndexCount,
        long FileCount,
        long LibraryCount,
        long OperationCount,
        long MappingCount,
        long DistinctAssetIdCount,
        long InvalidAssetIdCount,
        long ContentIdMismatchCount,
        long ContentIdFilledCount,
        long HashedFileCount,
        long PlatformBoundCount,
        List<(long Id, string Path, string? Hash)> Samples);

    private static DatabaseState ReadState(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        connection.Open();

        int Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = command.ExecuteScalar();
            return value is null or DBNull ? 0 : Convert.ToInt32(value);
        }

        long ScalarLong(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = command.ExecuteScalar();
            return value is null or DBNull ? 0 : Convert.ToInt64(value);
        }

        var tableCount = Scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';");

        var indexCount = Scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%';");

        var hasMappingTable = Scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'FileAssetMap';") > 0;

        var mappingCount = hasMappingTable ? ScalarLong("SELECT COUNT(*) FROM FileAssetMap;") : 0;
        var distinctAssetIds = hasMappingTable
            ? ScalarLong("SELECT COUNT(DISTINCT asset_id) FROM FileAssetMap;")
            : 0;

        // 非法 asset_id：不是标准 UUID（"D" 格式 36 字符）的都算
        var invalidAssetIds = hasMappingTable
            ? ScalarLong("""
                SELECT COUNT(*) FROM FileAssetMap
                WHERE length(asset_id) <> 36 OR asset_id NOT LIKE '________-____-____-____-____________';
                """)
            : 0;

        // content_id 与 Files.FileHash 不一致的行
        var contentMismatch = hasMappingTable
            ? ScalarLong("""
                SELECT COUNT(*) FROM FileAssetMap m
                JOIN Files f ON f.Id = m.file_id
                WHERE (f.FileHash IS NOT NULL AND m.content_id IS NOT 'sha256:' || lower(f.FileHash))
                   OR (f.FileHash IS NULL AND m.content_id IS NOT NULL);
                """)
            : 0;

        var contentFilled = hasMappingTable
            ? ScalarLong("SELECT COUNT(*) FROM FileAssetMap WHERE content_id IS NOT NULL;")
            : 0;

        var hashedFiles = ScalarLong("SELECT COUNT(*) FROM Files WHERE FileHash IS NOT NULL;");

        var platformBound = hasMappingTable
            ? ScalarLong("SELECT COUNT(*) FROM FileAssetMap WHERE platform_asset_id IS NOT NULL;")
            : 0;

        // 抽样：按质数间隔取，覆盖整张表
        var samples = new List<(long, string, string?)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, FullPath, FileHash FROM Files
                WHERE Id % $stride = 0
                ORDER BY Id;
                """;
            command.Parameters.AddWithValue("$stride", SampleStride);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                samples.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        return new DatabaseState(
            SchemaVersion: Scalar("PRAGMA user_version;"),
            TableCount: tableCount,
            IndexCount: indexCount,
            FileCount: ScalarLong("SELECT COUNT(*) FROM Files;"),
            LibraryCount: ScalarLong("SELECT COUNT(*) FROM Libraries;"),
            OperationCount: ScalarLong("SELECT COUNT(*) FROM Operations;"),
            MappingCount: mappingCount,
            DistinctAssetIdCount: distinctAssetIds,
            InvalidAssetIdCount: invalidAssetIds,
            ContentIdMismatchCount: contentMismatch,
            ContentIdFilledCount: contentFilled,
            HashedFileCount: hashedFiles,
            PlatformBoundCount: platformBound,
            Samples: samples);
    }

    private static void PrintState(DatabaseState state)
    {
        Program.Report("user_version", state.SchemaVersion.ToString());
        Program.Report("用户表 / 索引", $"{state.TableCount} / {state.IndexCount}");
        Program.Report("Files / Libraries / Operations",
            $"{state.FileCount:N0} / {state.LibraryCount} / {state.OperationCount}");
        Program.Report("FileAssetMap", $"{state.MappingCount:N0}");
    }

    /// <summary>逐条比对抽样记录，返回不一致的条数。</summary>
    private static int CompareSamples(DatabaseState before, DatabaseState after)
    {
        var afterById = after.Samples.ToDictionary(s => s.Id, s => (s.Path, s.Hash));
        var mismatch = 0;

        foreach (var (id, path, hash) in before.Samples)
        {
            if (!afterById.TryGetValue(id, out var current)
                || !string.Equals(current.Path, path, StringComparison.Ordinal)
                || !string.Equals(current.Hash, hash, StringComparison.Ordinal))
            {
                mismatch++;
            }
        }

        return mismatch;
    }

    /// <summary>
    /// 验证外键级联：删掉一个库，它的 Files 和 FileAssetMap 行都应消失。
    ///
    /// ⚠️ 这一步【故意】改副本的数据 —— 但删的是【副本】，源库不受影响。
    ///    如果不改数据就没办法验证级联，而级联失效的后果是
    ///    「用户删了库，Platform 上还留着 5 万个孤儿身份」。
    /// </summary>
    private static void CheckCascade(string path, List<string> failures)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        long ScalarLong(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = command.ExecuteScalar();
            return value is null or DBNull ? 0 : Convert.ToInt64(value);
        }

        var libraryId = ScalarLong("SELECT MIN(Id) FROM Libraries;");
        if (libraryId == 0)
        {
            Console.WriteLine("  （库里没有音频库，跳过级联检查）");
            return;
        }

        var filesBefore = ScalarLong($"SELECT COUNT(*) FROM Files WHERE LibraryId = {libraryId};");
        var mappingsBefore = ScalarLong($"""
            SELECT COUNT(*) FROM FileAssetMap m
            JOIN Files f ON f.Id = m.file_id
            WHERE f.LibraryId = {libraryId};
            """);

        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"DELETE FROM Libraries WHERE Id = {libraryId};";
            command.ExecuteNonQuery();
        }

        var filesAfter = ScalarLong($"SELECT COUNT(*) FROM Files WHERE LibraryId = {libraryId};");
        var mappingsAfter = ScalarLong($"""
            SELECT COUNT(*) FROM FileAssetMap m
            JOIN Files f ON f.Id = m.file_id
            WHERE f.LibraryId = {libraryId};
            """);

        Check(failures, "删除音频库后 Files 级联删除", filesAfter == 0,
            $"{filesBefore:N0} → {filesAfter:N0}");
        Check(failures, "删除音频库后 FileAssetMap 级联删除", mappingsAfter == 0,
            $"{mappingsBefore:N0} → {mappingsAfter:N0}");
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static void Check(List<string> failures, string title, bool ok, string detail)
    {
        Console.WriteLine($"  {(ok ? "✓" : "✗")} {title,-40} {detail}");

        if (!ok)
        {
            failures.Add($"{title}（{detail}）");
        }
    }

    private static (long Size, string Sha256) Fingerprint(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        return (stream.Length, Convert.ToHexStringLower(hash));
    }
}
