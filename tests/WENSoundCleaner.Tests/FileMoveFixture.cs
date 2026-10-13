using System.IO;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 文件移动（V1.6 Step 2）测试的公共夹具。
///
/// 和 <see cref="ScanFixture"/> 一样：临时数据库 + 临时目录，绝不会碰到
/// E:\WEN Sound Cleaner Data 下的真实数据，更不会去动用户真实音频库里的文件。
///
/// ⚠️ 这个夹具里有一个【真的会移动磁盘文件】的服务（<see cref="FileMoveService"/>
/// 配 <c>FileSystemFileMover</c>）。它移动的永远是 <see cref="TempDirectory"/>
/// 造出来的临时文件 —— 临时目录在 <see cref="Dispose"/> 里整个删掉。
/// </summary>
public sealed class FileMoveFixture : IDisposable
{
    private readonly List<TempDirectory> _extraDirectories = [];

    public FileMoveFixture()
    {
        Database = new TempDatabase();
        Database.Service.Initialize();

        Directory = new TempDirectory();
        Libraries = new LibraryService(Database.Service);
        Library = Libraries.AddLibrary("移动测试库", Directory.Root);

        // 扫描和移动共用【同一个】闸门 —— 这正是生产环境 AppServices 的做法。
        Gate = new OperationGate();

        Scanner = new AudioScanService(Database.Service, gate: Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Hasher = new AudioHashService(Database.Service, Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Move = new FileMoveService(Database.Service, new FileSystemFileMover(), Gate);

        // V1.6 Step 3：移动 + 移动后局部扫描的完整链路。
        // 和 AppServices 里一样，用【同一个】Scanner 和【同一个】Gate。
        // R1 之后工作流自己拿走闸门（全程），内部两个服务变成嵌套获取。
        Workflow = new FileMoveWorkflow(Move, Scanner, Gate);
    }

    public TempDatabase Database { get; }

    public TempDirectory Directory { get; }

    public LibraryService Libraries { get; }

    public LibraryModel Library { get; }

    public OperationGate Gate { get; }

    public AudioScanService Scanner { get; }

    public AudioHashService Hasher { get; }

    public FileMoveService Move { get; }

    /// <summary>V1.6 Step 3：移动 + 移动后对两个父目录做局部扫描的完整链路。</summary>
    public FileMoveWorkflow Workflow { get; }

    public DatabaseService Db => Database.Service;

    /// <summary>再挂一个音频库（用它自己的临时目录），用来测「目标属于另一个库」。</summary>
    public (LibraryModel Library, TempDirectory Directory) AddSecondLibrary(string name = "第二个库")
    {
        var directory = new TempDirectory();
        _extraDirectories.Add(directory);
        var library = Libraries.AddLibrary(name, directory.Root);
        return (library, directory);
    }

    // ================================================================
    // 动作
    // ================================================================

    /// <summary>整库扫描，直接等结果。</summary>
    public Task<ScanResult> ScanAsync(CancellationToken cancellationToken = default) =>
        Scanner.ScanAsync(new ScanRequest { LibraryId = Library.Id }, cancellationToken: cancellationToken);

    /// <summary>局部扫描（只扫给定的那几个目录），直接等结果。</summary>
    public Task<ScanResult> ScanRootsAsync(
        IReadOnlyList<string> scanRoots,
        CancellationToken cancellationToken = default) =>
        Scanner.ScanAsync(
            new ScanRequest { LibraryId = Library.Id, ScanRoots = scanRoots },
            cancellationToken: cancellationToken);

    /// <summary>算 Hash，直接等结果。</summary>
    public Task<HashResult> HashAsync(CancellationToken cancellationToken = default) =>
        Hasher.HashAsync(new HashRequest { LibraryId = Library.Id }, cancellationToken: cancellationToken);

    /// <summary>造一个音频文件（内容由 <paramref name="fill"/> 决定，方便造出不同的 Hash）。</summary>
    public string CreateAudio(string relativePath, int sizeInBytes = 1024, byte fill = 0) =>
        Directory.CreateFile(relativePath, sizeInBytes, fill: fill);

    /// <summary>对某个路径算一份移动计划。</summary>
    public FileMovePlan PlanFor(string sourcePath, string targetPath) =>
        Move.BuildPlan(new FileMoveRequest(sourcePath, targetPath, Library.Id));

    /// <summary>对某个路径执行一次移动（自己先算计划）。</summary>
    public Task<FileMoveResult> MoveAsync(string sourcePath, string targetPath) =>
        Move.ExecuteAsync(PlanFor(sourcePath, targetPath));

    /// <summary>对某个路径执行一次【完整链路】的移动（移动 + 移动后局部扫描）。</summary>
    public Task<FileMoveWorkflowResult> WorkflowMoveAsync(string sourcePath, string targetPath) =>
        Workflow.ExecuteAsync(PlanFor(sourcePath, targetPath));

    // ================================================================
    // 断言用的小工具
    // ================================================================

    /// <summary>
    /// 取某个路径在数据库里的那一条记录（不存在返回 null）。
    ///
    /// ⚠️ 这里必须 <see cref="PathHelper.Normalize"/> 一下：
    /// <c>TempDirectory.CreateFile("A/kick.wav")</c> 拼出来的是
    /// <c>…\A/kick.wav</c>（<c>Path.Combine</c> 不会把 <c>/</c> 换成 <c>\</c>），
    /// 而扫描写进数据库的是遍历磁盘时拿到的 <c>…\A\kick.wav</c>。
    /// 不规范化就永远查不到 —— 而且不会报错，只会「记录不见了」。
    /// </summary>
    public FileModel? RecordOf(string fullPath, long? libraryId = null) =>
        Db.GetFileByPath(libraryId ?? Library.Id, PathHelper.Normalize(fullPath));

    /// <summary>取某个路径在数据库里的状态（没有记录返回 null）。</summary>
    public string? StatusOf(string fullPath, long? libraryId = null) =>
        RecordOf(fullPath, libraryId)?.Status;

    /// <summary>数据库里一共有多少条文件记录。</summary>
    public int CountFiles() => Scalar("SELECT COUNT(*) FROM Files;");

    /// <summary>数据库里一共有多少条操作日志。</summary>
    public int CountOperations() => Scalar("SELECT COUNT(*) FROM Operations;");

    /// <summary>某个批次里的操作日志（按 Id 升序）。</summary>
    public IReadOnlyList<OperationModel> OperationsOf(string batchId)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, BatchId, OperationType, OperatedTime,
                   OriginalPath, TargetPath, FileStatus, FileSize, FileCount, Note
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
                // SqliteTime 在 Core 里是 internal，测试拿不到它；
                // 数据库里存的是 "yyyy-MM-dd HH:mm:ss.fff"，直接按不变文化解析。
                OperatedTime = DateTime.Parse(
                    reader.GetString(3),
                    System.Globalization.CultureInfo.InvariantCulture),
                OriginalPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                TargetPath = reader.IsDBNull(5) ? null : reader.GetString(5),
                FileStatus = reader.IsDBNull(6) ? null : reader.GetString(6),
                FileSize = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                FileCount = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                Note = reader.IsDBNull(9) ? null : reader.GetString(9),
            });
        }

        return rows;
    }

    /// <summary>某个库下、某个路径前缀下的文件记录条数。</summary>
    public int CountRecordsUnder(string directoryPrefix) => Scalar(
        "SELECT COUNT(*) FROM Files WHERE FullPath LIKE $prefix ESCAPE '\\';",
        command =>
        {
            var escaped = directoryPrefix
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);

            command.Parameters.AddWithValue("$prefix", escaped + "%");
        });

    /// <summary>直接执行一条 SQL（测试用来制造特殊状态）。</summary>
    public void Execute(string sql) => Database.Execute(sql);

    /// <summary>直接查一个标量（测试用来验证底层状态）。</summary>
    public int ExecuteScalar(string sql) => Scalar(sql);

    private int Scalar(string sql, Action<Microsoft.Data.Sqlite.SqliteCommand>? configure = null)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure?.Invoke(command);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        foreach (var directory in _extraDirectories)
        {
            directory.Dispose();
        }

        Database.Dispose();
        Directory.Dispose();
    }
}

/// <summary>
/// 一个「一定失败」的搬运实现：不碰任何文件，直接返回失败。
///
/// 用来验证「文件系统没搬成 ⇒ 数据库一个字节都不写」（失败顺序 A）。
/// </summary>
public sealed class FailingFileMover(string message = "测试用的失败。") : IFileMover
{
    public int Calls { get; private set; }

    public FileMoveAttempt Move(string sourcePath, string targetPath)
    {
        Calls++;
        return FileMoveAttempt.FailureOf(FileMoveFailureKind.IoError, message);
    }
}

/// <summary>
/// 一个「谎报成功」的搬运实现：什么都不做，但返回成功。
///
/// 用来验证失败顺序 B —— 也就是「报告说搬成功了，其实磁盘上什么都没变」。
/// 这正是最危险的一种谎：如果代码只信返回值，就会把数据库改成一个
/// 与磁盘完全不符的状态。
/// </summary>
public sealed class LyingFileMover : IFileMover
{
    public int Calls { get; private set; }

    public FileMoveAttempt Move(string sourcePath, string targetPath)
    {
        Calls++;
        return FileMoveAttempt.Success(createdDirectory: false);
    }
}

/// <summary>
/// 一个「抛异常」的搬运实现：用来验证服务仍然守住「不抛异常」的承诺。
/// </summary>
public sealed class ThrowingFileMover : IFileMover
{
    public FileMoveAttempt Move(string sourcePath, string targetPath) =>
        throw new IOException("测试用的异常。");
}

/// <summary>
/// 一个「真的搬，但搬完顺手把目标文件的修改时间改掉」的搬运实现。
///
/// ============================================================
/// 【它模拟的是一件真实发生过的、而且是偶发的事】
/// ============================================================
/// 实测（E: 卷，真实文件系统）：刚做完 <c>File.Move</c> 的那一瞬间，
/// 去读目标文件的 <c>LastWriteTime</c>，读到的【不是它真实的值】——
/// 实测是「当前时刻」，比真实值晚约 1 秒，几毫秒之后才稳定。
/// （单独测「写文件 → 等 1.5 秒 → File.Move」，前后是同一个值，
///  所以这不是 File.Move 的错，而是「读得太早」的错。）
///
/// 那个现象是【偶发】的 —— 大概五次里复现四次。偶发的护栏不算护栏，
/// 所以这里把它做成【确定性】的：搬完之后主动把目标的修改时间推到 1 小时以后。
///
/// 它固定的是这条不变式：<b>移动之后写库的「大小 + 修改时间」必须沿用源记录，
/// 绝不能重新去问一次磁盘。</b>一旦服务重新读磁盘，数据库里就会写进这个
/// 被改掉的值 ⇒ 新记录与源记录不再逐位相同 ⇒ 下一次局部扫描判「文件变了」⇒
/// <c>UpdateChanged</c> 把 <c>FileHash</c> 清成 NULL ⇒ 一次搬家丢掉内容指纹。
/// </summary>
public sealed class TamperingTimestampMover : IFileMover
{
    private readonly FileSystemFileMover _inner = new();

    /// <summary>目标文件的修改时间被推后了多久（测试用它来确认这个实现真的动了手脚）。</summary>
    public static readonly TimeSpan Shift = TimeSpan.FromHours(1);

    public FileMoveAttempt Move(string sourcePath, string targetPath)
    {
        var attempt = _inner.Move(sourcePath, targetPath);

        if (attempt.Succeeded)
        {
            File.SetLastWriteTime(targetPath, File.GetLastWriteTime(targetPath) + Shift);
        }

        return attempt;
    }
}
