using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 6 视图模型测试的夹具：临时数据目录 + 真的扫描 + 真的算 Hash + 一个 DuplicateViewModel。
///
/// ============================================================
/// 【为什么要「真的」跑扫描和 Hash，而不是往数据库里塞假数据】
/// ============================================================
/// 因为这一组测试要证明的核心命题是「用户标记保留不会改数据库」。
/// 如果数据是手工塞进去的，那条断言就失去了说服力 ——
/// 它只能说明「一个假的场景下没写库」。
///
/// 走真实链路（建文件 → 扫描 → 算 Hash → SQLite 分组）之后，
/// 「选择保留前后数据库指纹完全一致」才是一句有分量的话。
///
/// 全程只在临时目录里，绝不会碰 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
internal sealed class DuplicateFixture : IDisposable
{
    private readonly TempDataRoot _data = new();

    public DuplicateFixture()
        : this(simulateRecycleBin: false)
    {
    }

    /// <param name="simulateRecycleBin">
    /// true 时换成一个【真的会把文件搬进临时目录里的假回收站】的实现，
    /// 并把「回收站目录在哪」固定成那个目录。
    ///
    /// Stage 7 的测试不需要它（清理那一步只要报成功就够了）；
    /// Stage 8 的撤销流程必须有它 —— 否则文件根本没离开原路径，
    /// 撤销时每一个都会撞上「目标已存在」。
    /// </param>
    public DuplicateFixture(bool simulateRecycleBin)
    {
        AudioDirectory = Path.Combine(_data.Root, "audio");
        Directory.CreateDirectory(AudioDirectory);

        Paths = new AppPaths(_data.Root);

        if (simulateRecycleBin)
        {
            BinFolder = Path.Combine(_data.Root, "fake-recycle-bin");
            Directory.CreateDirectory(BinFolder);

            RecycleBin = new SimulatedRecycleBinService(BinFolder);
            Services = AppServices.Create(
                Paths,
                RecycleBin,
                new FixedRecycleBinLocator(BinFolder),
                TempDataRoot.JournalMode);
        }
        else
        {
            // 注入假的回收站：界面测试里【绝不允许】真的动到任何文件。
            // 连「把窗口真的开起来走一遍」的那种测试也一样安全。
            RecycleBin = new FakeRecycleBinService();
            Services = AppServices.Create(Paths, RecycleBin, TempDataRoot.JournalMode);
        }

        // 让临时目录按【这个数据库的连接串】精确清池，不动别人的
        _data.Database = Services.Database;

        Library = Services.Libraries.AddLibrary("测试音频库", AudioDirectory);

        ViewModel = new DuplicateViewModel(Services.Files, Services.Cleanup);
    }

    /// <summary>放测试音频素材的目录（也是这个音频库的根目录）。</summary>
    public string AudioDirectory { get; }

    public AppPaths Paths { get; }

    public AppServices Services { get; }

    /// <summary>假的回收站。测试可以用它断言「有没有被调用过」。</summary>
    public FakeRecycleBinService RecycleBin { get; }

    /// <summary>假回收站目录；只有 <c>simulateRecycleBin: true</c> 时才有意义。</summary>
    public string? BinFolder { get; }

    public LibraryModel Library { get; }

    /// <summary>被测的重复面板视图模型。</summary>
    public DuplicateViewModel ViewModel { get; }

    /// <summary>造一个音频文件。内容用 <paramref name="fill"/> 填充，同 fill 即同内容。</summary>
    public string CreateAudioFile(string name, int size, byte fill)
    {
        var path = Path.Combine(AudioDirectory, name);
        File.WriteAllBytes(path, Enumerable.Repeat(fill, size).ToArray());
        return path;
    }

    /// <summary>造 <paramref name="count"/> 个内容完全相同的文件（一个重复组）。</summary>
    public void CreateCopies(string prefix, int count, int size, byte fill)
    {
        for (var i = 0; i < count; i++)
        {
            CreateAudioFile($"{prefix}_{i}.wav", size, fill);
        }
    }

    public Task<ScanResult> ScanAsync() =>
        Services.Scanner.ScanAsync(new ScanRequest { LibraryId = Library.Id });

    public Task<HashResult> HashAsync() =>
        Services.Hasher.HashAsync(new HashRequest { LibraryId = Library.Id });

    /// <summary>
    /// 数据库的指纹。
    ///
    /// 取的是三张表的行数、主键和、以及 Files 表每行的
    /// 「Id | 状态 | Hash | 完整路径」串起来的结果。
    /// 只要有任何一行被改过、加过、删过，这个字符串就会变。
    ///
    /// 用指纹而不是「逐字段比对」的原因：它是一条断言就能覆盖全表所有列，
    /// 不会因为将来加了新列而出现「测了但没测全」的漏洞。
    /// </summary>
    public string DatabaseFingerprint()
    {
        using var connection = Services.Database.OpenConnection();

        string[] queries =
        [
            "SELECT COUNT(*) FROM Libraries;",
            "SELECT COALESCE(SUM(Id), 0) FROM Libraries;",
            "SELECT COALESCE(GROUP_CONCAT(Id || '|' || Name || '|' || RootPath, ';'), '') FROM (SELECT Id, Name, RootPath FROM Libraries ORDER BY Id);",

            "SELECT COUNT(*) FROM Files;",
            "SELECT COALESCE(SUM(Id), 0) FROM Files;",
            "SELECT COALESCE(SUM(FileSize), 0) FROM Files;",
            "SELECT COALESCE(SUM(CASE WHEN FileHash IS NULL THEN 1 ELSE 0 END), 0) FROM Files;",
            "SELECT COALESCE(GROUP_CONCAT(Id || '|' || Status || '|' || COALESCE(FileHash, '-') || '|' || FullPath, ';'), '') " +
                "FROM (SELECT Id, Status, FileHash, FullPath FROM Files ORDER BY Id);",

            "SELECT COUNT(*) FROM Operations;",
            "SELECT COALESCE(SUM(Id), 0) FROM Operations;",
        ];

        var parts = new List<string>(queries.Length);

        foreach (var sql in queries)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;

            var value = command.ExecuteScalar();
            parts.Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join("\n", parts);
    }

    /// <summary>三张表的行数。用于直白地断言「一行都没多、一行都没少」。</summary>
    public (long Libraries, long Files, long Operations) RowCounts()
    {
        using var connection = Services.Database.OpenConnection();

        return (
            CountRows(connection, "Libraries"),
            CountRows(connection, "Files"),
            CountRows(connection, "Operations"));

        static long CountRows(SqliteConnection connection, string table)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table};";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 磁盘指纹：每个文件的名字、大小、写入时间、创建时间。
    ///
    /// 任何移动 / 重命名 / 删除 / 改写都会让它变化。
    /// Stage 6 铁律之一是「整个阶段不碰任何真实音频文件」，
    /// 这条指纹就是那句承诺的可执行版本。
    /// </summary>
    public string DiskFingerprint()
    {
        var entries = Directory
            .GetFiles(AudioDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
            {
                var info = new FileInfo(path);
                return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc:O}|{info.CreationTimeUtc:O}";
            });

        return string.Join("\n", entries);
    }

    /// <summary>音频库目录下现在有多少个文件。</summary>
    public int AudioFileCount() => Directory.GetFiles(AudioDirectory).Length;

    // ================================================================
    // Stage 7 新增：清理流程要用到的几个只读查询
    // ================================================================

    /// <summary>
    /// 某个文件在数据库里的状态（ACTIVE / MISSING / UNREADABLE / DELETED）。
    /// 查不到这一行时返回一句明确的说明，而不是抛异常 ——
    /// 断言失败时看得见「这一行不存在」比看见一个 NullReference 有用得多。
    /// </summary>
    public string StatusOfPath(string fullPath) =>
        Scalar<string>("SELECT Status FROM Files WHERE FullPath = $path;", fullPath)
        ?? "(数据库里没有这个路径)";

    /// <summary>某个文件的 SHA-256。用来在组列表里精确找到它属于哪一组。</summary>
    public string HashOfPath(string fullPath) =>
        Scalar<string>("SELECT FileHash FROM Files WHERE FullPath = $path;", fullPath)
        ?? "(数据库里没有这个路径)";

    /// <summary>某个文件在 Files 表里的 Id。</summary>
    public long IdOfPath(string fullPath) =>
        Scalar<long>("SELECT Id FROM Files WHERE FullPath = $path;", fullPath);

    /// <summary>
    /// 假回收站里现在有多少个 $R。
    /// 没启用模拟回收站（<see cref="FakeRecycleBinService"/> 不碰磁盘）时恒为 0。
    /// </summary>
    public int RecycleBinDataCount() =>
        RecycleBin is SimulatedRecycleBinService simulated ? simulated.DataCount() : 0;

    /// <summary>
    /// Operations 表里的全部行，按写入顺序。
    ///
    /// Stage 7 用它断言「用户点一次 = 一个批次号」以及
    /// 「写进去的操作类型只有一个取值」。
    /// </summary>
    public IReadOnlyList<OperationRow> AllOperations()
    {
        using var connection = Services.Database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText =
            "SELECT BatchId, OperationType, OriginalPath, FileStatus FROM Operations ORDER BY Id;";

        var rows = new List<OperationRow>();

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new OperationRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return rows;
    }

    /// <summary>某个文件在磁盘上的字节数。</summary>
    public long SizeOfPath(string fullPath) => new FileInfo(fullPath).Length;

    private T? Scalar<T>(string sql, string path)
    {
        using var connection = Services.Database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = sql;
        command.Parameters.AddWithValue("$path", path);

        var value = command.ExecuteScalar();

        return value is null || value is DBNull ? default : (T)value;
    }

    public void Dispose()
    {
        // 先让视图模型松手（它会退订组内文件行的事件），再删临时目录
        _data.Dispose();
    }
}

/// <summary>
/// Operations 表里的一行（只取 Stage 7 的断言需要的那几列）。
/// </summary>
/// <param name="BatchId">批次号。用户点一次「发送到回收站」= 一个批次。</param>
/// <param name="OperationType">操作类型，本阶段只有一个取值。</param>
/// <param name="OriginalPath">被操作文件的完整路径。</param>
/// <param name="FileStatus">记这条日志时文件的状态；跳过时为 null。</param>
internal sealed record OperationRow(
    string BatchId,
    string OperationType,
    string OriginalPath,
    string? FileStatus);
