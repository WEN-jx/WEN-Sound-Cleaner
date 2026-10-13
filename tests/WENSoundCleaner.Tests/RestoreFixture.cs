using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 假的回收站目录定位：无论什么路径，回收站都在同一个临时目录里。
///
/// 这样整条「枚举 → 解析 → 匹配 → 恢复」的链路可以在一个假回收站上真跑一遍，
/// 而用户真实的 <c>C:\$Recycle.Bin</c> 一个字节都不会被碰到。
/// </summary>
public sealed class FakeRecycleBinLocator(Func<string, string?> resolve) : IRecycleBinLocator
{
    /// <inheritdoc />
    public string? TryGetRecycleBinFolder(string originalPath) => resolve(originalPath);

    /// <summary>所有路径都指向同一个目录。</summary>
    public static FakeRecycleBinLocator AtFolder(string folder) => new(_ => folder);

    /// <summary>一律返回 null，模拟「不支持的路径类型」。</summary>
    public static FakeRecycleBinLocator Unsupported() => new(_ => null);
}

/// <summary>
/// 可编程的假搬运器。
///
/// 「目标被占」「搬不动」这些情况没法用真实文件稳定制造出来，
/// 把结果做成一个委托之后，它们就都变成了确定性的断言。
/// </summary>
public sealed class FakeRestoreFileMover(Func<string, string, RestoreMoveResult>? behaviour = null)
    : IRestoreFileMover
{
    private readonly Func<string, string, RestoreMoveResult> _behaviour =
        behaviour ?? ((_, _) => RestoreMoveResult.Success());

    /// <summary>被调用过的 (数据路径, 目标路径)，按调用顺序。</summary>
    public List<(string DataPath, string TargetPath)> Calls { get; } = [];

    public int CallCount => Calls.Count;

    /// <summary>这个目标路径有没有被搬过。</summary>
    public bool WasCalledFor(string targetPath) =>
        Calls.Any(call => string.Equals(call.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public RestoreMoveResult Move(string dataPath, string originalPath)
    {
        Calls.Add((dataPath, originalPath));
        return _behaviour(dataPath, originalPath);
    }

    /// <summary>一律成功。</summary>
    public static FakeRestoreFileMover AlwaysSucceeds() => new();

    /// <summary>一律失败，原因固定。</summary>
    public static FakeRestoreFileMover AlwaysFails(
        RestoreMoveFailureKind kind = RestoreMoveFailureKind.AccessDenied) =>
        new((_, _) => RestoreMoveResult.Failure(kind, RestoreMoveResult.Describe(kind)));

    /// <summary>对指定的那几个目标路径失败，其余【真的搬】。</summary>
    /// <remarks>
    /// 注意和 <see cref="AlwaysSucceeds"/> 的区别：
    /// AlwaysSucceeds 是「什么都不做但报成功」，专门用来验证
    /// <c>RestoreService</c> 会自己发现文件没回来（那个测试要求 0 个成功）。
    /// 而这里失败的只是个别文件，其余必须真的搬回去 ——
    /// 否则「一个失败、一个成功」这种最典型的部分成功场景根本造不出来，
    /// 因为服务搬完之后的「文件真的在吗」复查会把假的成功全部识破。
    /// </remarks>
    public static FakeRestoreFileMover FailsFor(
        IEnumerable<string> targetPaths,
        RestoreMoveFailureKind kind = RestoreMoveFailureKind.AccessDenied)
    {
        ArgumentNullException.ThrowIfNull(targetPaths);

        var set = new HashSet<string>(targetPaths, StringComparer.OrdinalIgnoreCase);
        var real = new RestoreFileMover();

        return new FakeRestoreFileMover((dataPath, target) => set.Contains(target)
            ? RestoreMoveResult.Failure(kind, RestoreMoveResult.Describe(kind))
            : real.Move(dataPath, target));
    }
}

/// <summary>
/// 一个【真的会把文件搬进假回收站】的回收站实现。
///
/// ============================================================
/// 【为什么不是「什么都不做然后返回成功」】
/// ============================================================
/// 普通的假实现只是返回成功，文件其实还留在原处。
/// 那样就没法测撤销 —— 因为「原位置已经有同名文件」永远成立，
/// 所有东西都会变成 DestinationExists。
///
/// 这里改成真的做一遍回收站做的事：
///   1. 写一个符合真实布局的 $I（原始路径 + 大小 + 删除时间）；
///   2. 把原文件搬到 $R（同卷改名，和系统行为一致，不涉及删除）；
///   3. 返回成功。
///
/// 于是「Stage 7 清理 → Stage 8 撤销」可以在临时目录里【完整跑通】：
/// 清理用的是真实的 CleanupService，撤销用的是真实的 RestoreService，
/// 只有「调用 Windows 回收站 API」这一步是假的。
/// </summary>
public sealed class SimulatingRecycleBin(string binFolder) : IRecycleBinService
{
    private readonly Func<string, RecycleBinResult>? _behaviour = null;
    private int _counter;

    public SimulatingRecycleBin(string binFolder, Func<string, RecycleBinResult> behaviour)
        : this(binFolder)
        => _behaviour = behaviour;

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; } = binFolder;

    /// <summary>被交给回收站的文件路径，按顺序。</summary>
    public List<string> Calls { get; } = [];

    /// <summary>写出来的 $I / $R 条目，按顺序。</summary>
    public List<RecycleBinEntry> Entries { get; } = [];

    /// <inheritdoc />
    public RecycleBinResult SendToRecycleBin(string fullPath)
    {
        Calls.Add(fullPath);

        if (_behaviour is not null)
        {
            return _behaviour(fullPath);
        }

        if (!File.Exists(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.FileNotFound, RecycleBinResult.Describe(RecycleFailureKind.FileNotFound));
        }

        var size = new FileInfo(fullPath).Length;
        var deletedTime = DateTime.Now;

        var entry = RecycleBinFixture.WriteMetadataOnly(
            BinFolder,
            fullPath,
            size,
            deletedTime,
            suffix: RecycleBinFixture.Suffix(_counter++));

        // 同卷改名 —— 和 Windows 回收站做的事一样，不涉及删除。
        File.Move(fullPath, entry.DataPath);
        Entries.Add(entry);

        return RecycleBinResult.Success();
    }
}

/// <summary>
/// 撤销测试的夹具：临时数据库 + 临时目录 + 真实扫描 / 真实 Hash + 假回收站 + 真搬运器。
///
/// 数据走的是真实链路（建文件 → 扫描 → 算 Hash → 真的清理 → 真的撤销），
/// 只有「调用 Windows 回收站 API」和「回收站目录在哪」两步是假的。
/// 全程只在临时目录里，绝不会碰 E:\WEN Sound Cleaner Data 下的真实数据，
/// 也不会往用户真实的回收站里放任何东西。
/// </summary>
public sealed class RestoreFixture : IDisposable
{
    private readonly ScanFixture _scan = new();
    private int _counter;

    public RestoreFixture()
    {
        BinFolder = _scan.Directory.CreateSubdirectory("fake-recycle-bin");

        Parser = new RecycleBinParser();
        Locator = FakeRecycleBinLocator.AtFolder(BinFolder);
        Mover = new RestoreFileMover();

        Restore = new RestoreService(_scan.Db, Parser, Locator, Mover)
        {
            // 测试里关掉进度节流，保证每个文件都能收到进度事件
            ProgressInterval = TimeSpan.Zero,
        };
    }

    public TempDirectory Directory => _scan.Directory;

    public DatabaseService Db => _scan.Db;

    /// <summary>R1：所有会动文件/写库的服务共用的那一把闸门。</summary>
    public OperationGate Gate => _scan.Gate;

    public LibraryModel Library => _scan.Library;

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; }

    public IRecycleBinParser Parser { get; }

    public IRecycleBinLocator Locator { get; private set; }

    /// <summary>真的搬运器（用 File.Move）。</summary>
    public IRestoreFileMover Mover { get; private set; }

    /// <summary>被测的撤销服务。</summary>
    public RestoreService Restore { get; private set; }

    /// <summary>换一个搬运器（假的），并让撤销服务改用新的那个。</summary>
    public void UseMover(IRestoreFileMover mover)
    {
        ArgumentNullException.ThrowIfNull(mover);

        Mover = mover;
        Restore = new RestoreService(Db, Parser, Locator, mover) { ProgressInterval = TimeSpan.Zero };
    }

    /// <summary>换一个回收站定位（例如一律返回 null），并让撤销服务改用新的那个。</summary>
    public void UseLocator(IRecycleBinLocator locator)
    {
        ArgumentNullException.ThrowIfNull(locator);

        Locator = locator;
        Restore = new RestoreService(Db, Parser, locator, Mover) { ProgressInterval = TimeSpan.Zero };
    }

    public Task<WENSoundCleaner.Core.Scanner.ScanResult> ScanAsync() => _scan.ScanAsync();

    public Task<WENSoundCleaner.Core.Hashing.HashResult> HashAsync() => _scan.HashAsync();

    /// <summary>
    /// 造一组内容完全相同的文件，返回它们的完整路径。
    ///
    /// <paramref name="subdirectory"/> 不为空时放进一个子目录。
    /// 这一条是必需的，不是装饰：假回收站目录就在临时根目录下，
    /// 「用户把整个文件夹删掉」这种测试如果删的是根目录，
    /// 会连回收站一起删掉，于是测出来的其实是「回收站被清空了」。
    /// </summary>
    public List<string> CreateDuplicateGroup(
        string prefix,
        int count,
        int size = 2048,
        byte fill = 7,
        string? subdirectory = null)
    {
        var paths = new List<string>(count);

        for (var index = 0; index < count; index++)
        {
            var name = $"{prefix}_{index}.wav";

            // 用 Path.Combine 而不是拼 "alpha/"：数据库里存的是扫描器规范化过的
            // 路径（分隔符是 \），手工拼出来的正斜杠会让按路径查记录直接查不到。
            var relative = subdirectory is null ? name : Path.Combine(subdirectory, name);

            paths.Add(Directory.CreateFile(relative, size, fill: fill));
        }

        return paths;
    }

    /// <summary>按完整路径取 Files.Id。</summary>
    public long IdOf(string fullPath)
    {
        var record = Db.GetFilesByLibrary(Library.Id)
            .FirstOrDefault(file => string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));

        return record?.Id ?? throw new InvalidOperationException($"数据库里没有这个文件的记录：{fullPath}");
    }

    public string StatusOf(long fileId) => Db.GetFileById(fileId)?.Status ?? "(记录不存在)";

    public string StatusOfPath(string fullPath) => StatusOf(IdOf(fullPath));

    public string? HashOfPath(string fullPath) => Db.GetFileById(IdOf(fullPath))?.FileHash;

    /// <summary>
    /// 制造「这个文件已经在回收站里、数据库也这么认为」的状态。
    ///
    /// 做的是 Windows 回收站做的事：写 $I、把原文件搬到 $R、把 Files 置成 DELETED、
    /// 写一条 MOVE_TO_RECYCLE_BIN 操作记录。
    /// </summary>
    /// <param name="fullPath">原来的完整路径。</param>
    /// <param name="deletedTime">删除时间；不传就用当前时间。</param>
    /// <param name="batchId">写进操作记录的批次号；不传就自动生成一个。</param>
    /// <param name="recordedSize">写进操作记录的【文件大小】。用来制造「记录和回收站对不上」。</param>
    /// <param name="recordedStatus">写进操作记录的 FileStatus。默认是 DELETED。</param>
    public RecycleBinEntry RecycleOne(
        string fullPath,
        DateTime? deletedTime = null,
        string? batchId = null,
        long? recordedSize = null,
        string recordedStatus = FileStatuses.Deleted)
    {
        var when = deletedTime ?? DateTime.Now;
        var actualSize = new FileInfo(fullPath).Length;

        var entry = RecycleBinFixture.WriteMetadataOnly(
            BinFolder,
            fullPath,
            actualSize,
            when,
            suffix: RecycleBinFixture.Suffix(_counter++));

        File.Move(fullPath, entry.DataPath);

        Db.UpdateFileStatus(IdOf(fullPath), FileStatuses.Deleted);

        Db.AddOperation(new OperationModel
        {
            BatchId = batchId ?? BatchId.New(),
            OperationType = OperationTypes.MoveToRecycleBin,
            OperatedTime = when,
            OriginalPath = fullPath,
            TargetPath = null,
            FileStatus = recordedStatus,
            FileSize = recordedSize ?? actualSize,
            Note = "已发送到 Windows 回收站。",
        });

        return entry;
    }

    /// <summary>批量制造「已经在回收站里」的状态。整批共用同一个批次号（一次清理 = 一个批次）。</summary>
    public List<RecycleBinEntry> RecycleMany(
        IEnumerable<string> paths,
        DateTime? deletedTime = null,
        string? batchId = null)
    {
        var entries = new List<RecycleBinEntry>();
        var when = deletedTime ?? DateTime.Now;
        var batch = batchId ?? BatchId.New();

        foreach (var path in paths)
        {
            entries.Add(RecycleOne(path, when, batch));
        }

        return entries;
    }

    /// <summary>
    /// 再建一个音频库，并把【同一个路径】也登记进去（状态同样是 DELETED）。
    ///
    /// ============================================================
    /// 【为什么要用 SQL 直接写，而不是调 LibraryService.AddLibrary】
    /// ============================================================
    /// <c>AddLibrary</c> 会拒绝「与已有音频库嵌套」的根目录，
    /// 也就是说正常操作走不到「同一个路径挂在两个音频库下面」这个状态。
    /// 但数据库本身允许（<c>UX_Files_LibraryId_FullPath</c> 是 LibraryId + FullPath 两列），
    /// 而撤销的三个查询都建立在「一个路径只算一次」这个假设上。
    /// 所以这里把那个状态直接造出来，把假设钉死 —— 不指望它真会发生，
    /// 只是不希望哪天 SQL 被改成 JOIN 之后没人发现。
    /// </summary>
    /// <returns>新建的音频库 Id。</returns>
    public long AddSecondLibrarySharing(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        using var connection = Db.OpenConnection();

        long libraryId;

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Libraries (Name, RootPath, CreatedTime, UpdatedTime)
                VALUES ('第二个库', $root, $now, $now)
                RETURNING Id;
                """;
            // RootPath 上有唯一约束，所以第二个库得用一个不同的根目录。
            // 这里故意用一个「嵌套在第一个库里面」的根 —— 反正 AddLibrary 本来就
            // 会拒绝嵌套，这个状态只能靠 SQL 造出来，根目录是不是合理已经不重要了。
            command.Parameters.AddWithValue(
                "$root", Path.Combine(Path.GetDirectoryName(fullPath)!, "另一个库"));
            command.Parameters.AddWithValue("$now", DateTime.Now.ToString(
                "yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));

            libraryId = (long)command.ExecuteScalar()!;
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Files (LibraryId, FullPath, Filename, Extension, FileSize,
                                   ModifiedTime, Duration, SampleRate, BitDepth, Channels,
                                   Format, FileHash, Status, CreatedTime, UpdatedTime)
                SELECT $libraryId, FullPath, Filename, Extension, FileSize,
                       ModifiedTime, Duration, SampleRate, BitDepth, Channels,
                       Format, FileHash, Status, CreatedTime, UpdatedTime
                FROM Files
                WHERE FullPath = $path;
                """;
            command.Parameters.AddWithValue("$libraryId", libraryId);
            command.Parameters.AddWithValue("$path", fullPath);
            command.ExecuteNonQuery();
        }

        return libraryId;
    }

    /// <summary>直接写一条操作记录（用来造「失败 / 跳过」的清理记录）。</summary>
    public void AddRecycleOperation(
        string fullPath,
        string? batchId,
        string? fileStatus,
        DateTime? operatedTime = null,
        long? fileSize = null)
    {
        Db.AddOperation(new OperationModel
        {
            BatchId = batchId ?? BatchId.New(),
            OperationType = OperationTypes.MoveToRecycleBin,
            OperatedTime = operatedTime ?? DateTime.Now,
            OriginalPath = fullPath,
            FileStatus = fileStatus,
            FileSize = fileSize,
            Note = fileStatus == FileStatuses.Deleted ? "已发送到 Windows 回收站。" : "未执行：测试造的数据。",
        });
    }

    /// <summary>读 Operations 表里某个批次的行。</summary>
    public List<OperationModel> OperationsOf(string batchId) => CleanupOperations(batchId);

    /// <summary>Operations 表里所有行，按 Id。</summary>
    public List<OperationModel> AllOperations() => CleanupOperations(null);

    /// <summary>Operations 表的总行数。</summary>
    public long OperationCount()
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Operations;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 数据库指纹：三张表的行数、主键和，以及 Files 每行的
    /// 「Id | 状态 | Hash | 大小 | 路径」。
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
            parts.Add(Convert.ToString(
                command.ExecuteScalar(),
                System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join("\n", parts);
    }

    /// <summary>Files 里每个 (Id, Hash) 的指纹。用来证明撤销没有重算任何 Hash。</summary>
    public string HashFingerprint()
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(GROUP_CONCAT(Id || '|' || COALESCE(FileHash, '-'), ';'), '') " +
            "FROM (SELECT Id, FileHash FROM Files ORDER BY Id);";

        return Convert.ToString(
            command.ExecuteScalar(),
            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>假回收站里现在有多少个 $I。</summary>
    public int MetadataCount() => System.IO.Directory.Exists(BinFolder)
        ? System.IO.Directory.GetFiles(BinFolder, "$I*").Length
        : 0;

    /// <summary>假回收站里现在有多少个 $R。</summary>
    public int DataCount() => System.IO.Directory.Exists(BinFolder)
        ? System.IO.Directory.GetFiles(BinFolder, "$R*").Length
        : 0;

    private List<OperationModel> CleanupOperations(string? batchId)
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = batchId is null
            ? """
              SELECT Id, BatchId, OperationType, OperatedTime,
                     OriginalPath, TargetPath, FileStatus, FileSize, Note
              FROM Operations
              ORDER BY Id;
              """
            : """
              SELECT Id, BatchId, OperationType, OperatedTime,
                     OriginalPath, TargetPath, FileStatus, FileSize, Note
              FROM Operations
              WHERE BatchId = $batchId
              ORDER BY Id;
              """;

        if (batchId is not null)
        {
            command.Parameters.AddWithValue("$batchId", batchId);
        }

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

    public void Dispose() => _scan.Dispose();
}
