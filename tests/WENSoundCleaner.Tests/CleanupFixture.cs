using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 假的回收站实现。
///
/// ============================================================
/// 【它绝不做的事】
/// ============================================================
/// 不碰磁盘。不删、不移、不进回收站，连一次 File.Exists 都没有。
/// 所以整套清理测试可以在任何环境下跑，跑完用户磁盘上一个文件都不会少，
/// 回收站里也不会多出东西 —— 这一点比「测到了多少分支」更重要。
///
/// 代价是：成功之后文件其实还留在原处（数据库却已经写成 DELETED）。
/// 这对被测逻辑没有任何影响，因为清理服务判断的是
/// <see cref="RecycleBinResult"/>，而不是自己去摸磁盘。
///
/// ============================================================
/// 【为什么它可编程】
/// ============================================================
/// 「部分成功」「全部失败」「被占用」这些场景没法用真实文件稳定制造出来
/// （要造一个「被占用」的文件得真的把它锁住，还要赌系统行为）。
/// 把每个文件的返回结果做成一个委托，这些场景就都变成了确定性的断言。
/// </summary>
public sealed class FakeRecycleBinService : IRecycleBinService
{
    private readonly Func<string, RecycleBinResult> _behaviour;

    /// <param name="behaviour">每个文件返回什么。传 null 表示一律成功。</param>
    public FakeRecycleBinService(Func<string, RecycleBinResult>? behaviour = null)
        => _behaviour = behaviour ?? (_ => RecycleBinResult.Success());

    /// <summary>被调用过的文件路径，按调用顺序。用来断言「到底动过哪几个文件」。</summary>
    public List<string> Calls { get; } = [];

    public int CallCount => Calls.Count;

    /// <summary>这个路径有没有被交给回收站。</summary>
    public bool WasCalledFor(string fullPath) =>
        Calls.Contains(fullPath, StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public RecycleBinResult SendToRecycleBin(string fullPath)
    {
        Calls.Add(fullPath);
        return _behaviour(fullPath);
    }

    /// <summary>一律成功。</summary>
    public static FakeRecycleBinService AlwaysSucceeds() => new();

    /// <summary>一律失败，原因固定。</summary>
    public static FakeRecycleBinService AlwaysFails(
        RecycleFailureKind kind = RecycleFailureKind.RecycleBinFailed) =>
        new(_ => RecycleBinResult.Failure(kind, RecycleBinResult.Describe(kind)));

    /// <summary>对指定的那几个路径失败，其余成功。</summary>
    public static FakeRecycleBinService FailsFor(
        IEnumerable<string> paths,
        RecycleFailureKind kind = RecycleFailureKind.AccessDenied)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);

        return new FakeRecycleBinService(path => set.Contains(path)
            ? RecycleBinResult.Failure(kind, RecycleBinResult.Describe(kind))
            : RecycleBinResult.Success());
    }
}

/// <summary>
/// 清理测试的夹具：临时数据库 + 临时目录 + 真的扫描 / 真的算 Hash + 假的回收站。
///
/// 数据走的是真实链路（建文件 → 扫描 → 算 Hash → SQLite 分组），
/// 只有「最后把文件送进回收站」那一步是假的。
/// 这样「成功才置 DELETED」「失败绝不置 DELETED」这些断言才有分量 ——
/// 它们是在一个真实的数据库状态上成立的。
///
/// 全程只在临时目录里，绝不会碰 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
public sealed class CleanupFixture : IDisposable
{
    private readonly ScanFixture _scan = new();

    public CleanupFixture()
    {
        RecycleBin = FakeRecycleBinService.AlwaysSucceeds();

        Cleanup = new CleanupService(_scan.Db, RecycleBin, _scan.Gate)
        {
            // 测试里关掉进度节流，保证每个文件都能收到进度事件
            ProgressInterval = TimeSpan.Zero,
        };
    }

    public TempDirectory Directory => _scan.Directory;

    public DatabaseService Db => _scan.Db;

    public LibraryModel Library => _scan.Library;

    /// <summary>假的回收站。测试用它断言「到底动过哪几个文件」。</summary>
    public FakeRecycleBinService RecycleBin { get; private set; }

    /// <summary>被测的清理服务。</summary>
    public CleanupService Cleanup { get; private set; }

    /// <summary>
    /// 换一个假回收站，并让清理服务改用新的那个。
    /// 测试通常在建好文件之后才决定「哪个文件该失败」。
    /// </summary>
    public void UseRecycleBin(FakeRecycleBinService recycleBin)
    {
        ArgumentNullException.ThrowIfNull(recycleBin);

        RecycleBin = recycleBin;
        Cleanup = new CleanupService(Db, recycleBin, _scan.Gate) { ProgressInterval = TimeSpan.Zero };
    }

    public Task<ScanResult> ScanAsync() => _scan.ScanAsync();

    public Task<HashResult> HashAsync() => _scan.HashAsync();

    /// <summary>造一组内容完全相同的文件，返回它们的完整路径。</summary>
    public List<string> CreateDuplicateGroup(string prefix, int count, int size = 2048, byte fill = 7)
    {
        var paths = new List<string>(count);

        for (var index = 0; index < count; index++)
        {
            paths.Add(Directory.CreateFile($"{prefix}_{index}.wav", size, fill: fill));
        }

        return paths;
    }

    /// <summary>按完整路径取数据库里的文件记录。</summary>
    public FileModel FileAt(string fullPath)
    {
        var record = Db.GetFilesByLibrary(Library.Id)
            .FirstOrDefault(file => string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));

        return record ?? throw new InvalidOperationException($"数据库里没有这个文件的记录：{fullPath}");
    }

    /// <summary>按完整路径取 Files.Id。</summary>
    public long IdOf(string fullPath) => FileAt(fullPath).Id;

    /// <summary>取某个文件所在的重复组的 Hash。</summary>
    public string HashOf(long fileId)
    {
        var file = Db.GetFileById(fileId) ?? throw new InvalidOperationException($"没有 Id = {fileId} 的记录。");
        return file.FileHash ?? throw new InvalidOperationException($"Id = {fileId} 还没有 Hash。");
    }

    /// <summary>
    /// 用「要保留哪几个文件」拼出一个保留选择（Hash → Files.Id）。
    /// 组 Key 必须是 SHA-256 —— 一个 Hash 就是一个组。
    /// </summary>
    public IReadOnlyDictionary<string, long> KeepSelection(params long[] keepFileIds)
    {
        var selection = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var fileId in keepFileIds)
        {
            selection[HashOf(fileId)] = fileId;
        }

        return selection;
    }

    /// <summary>取某个文件的当前状态。</summary>
    public string StatusOf(long fileId) =>
        Db.GetFileById(fileId)?.Status ?? "(记录不存在)";

    /// <summary>直接改一个文件的状态。用来制造 MISSING / UNREADABLE / DELETED。</summary>
    public void SetStatus(long fileId, string status) => Db.UpdateFileStatus(fileId, status);

    /// <summary>读 Operations 表里某个批次的行。</summary>
    public List<OperationModel> OperationsOf(string batchId)
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, BatchId, OperationType, OperatedTime,
                   OriginalPath, TargetPath, FileStatus, FileSize, Note
            FROM Operations
            WHERE BatchId = $batchId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$batchId", batchId);

        using var reader = command.ExecuteReader();
        var rows = new List<OperationModel>();

        while (reader.Read())
        {
            rows.Add(new OperationModel
            {
                Id = reader.GetInt64(0),
                BatchId = reader.GetString(1),
                OperationType = reader.GetString(2),
                OperatedTime = DateTime.Parse(
                    reader.GetString(3),
                    System.Globalization.CultureInfo.InvariantCulture),
                OriginalPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                TargetPath = reader.IsDBNull(5) ? null : reader.GetString(5),
                FileStatus = reader.IsDBNull(6) ? null : reader.GetString(6),
                FileSize = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                Note = reader.IsDBNull(8) ? null : reader.GetString(8),
            });
        }

        return rows;
    }

    /// <summary>Operations 表的总行数。</summary>
    public long OperationCount()
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Operations;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 数据库的指纹：三张表的行数、主键和，以及 Files 每行的
    /// 「Id | 状态 | Hash | 大小 | 路径」。
    ///
    /// 一条断言就能覆盖全表 —— 用来证明「生成计划不改数据库」。
    /// </summary>
    public string DatabaseFingerprint()
    {
        using var connection = Db.OpenConnection();

        string[] queries =
        [
            "SELECT COUNT(*) FROM Libraries;",
            "SELECT COUNT(*) FROM Files;",
            "SELECT COALESCE(SUM(Id), 0) FROM Files;",
            "SELECT COALESCE(SUM(FileSize), 0) FROM Files;",
            "SELECT COALESCE(GROUP_CONCAT(Id || '|' || Status || '|' || COALESCE(FileHash, '-') || '|' || FileSize || '|' || FullPath, ';'), '') " +
                "FROM (SELECT Id, Status, FileHash, FileSize, FullPath FROM Files ORDER BY Id);",
            "SELECT COUNT(*) FROM Operations;",
        ];

        var parts = new List<string>(queries.Length);

        foreach (var sql in queries)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            parts.Add(Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join("\n", parts);
    }

    /// <summary>磁盘指纹：目录下每个文件的名字、大小、写入时间。</summary>
    public string DiskFingerprint()
    {
        var entries = System.IO.Directory
            .GetFiles(Directory.Root, "*", System.IO.SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
            {
                var info = new System.IO.FileInfo(path);
                return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc:O}";
            });

        return string.Join("\n", entries);
    }

    /// <summary>目录下现在有多少个文件。</summary>
    public int FileCount() => System.IO.Directory.GetFiles(Directory.Root).Length;

    /// <summary>某个 Hash 现在还有几个 ACTIVE 文件（= 它还是不是重复组）。</summary>
    public int ActiveCopyCount(string fileHash) => Db.GetFilesByHash(fileHash).Count;

    public void Dispose()
    {
        _scan.Dispose();
    }
}
