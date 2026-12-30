using Microsoft.Data.Sqlite;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 数据库服务。负责建立数据库连接，并对 Libraries / Files / Operations 三张表做读写。
///
/// 关于同步 / 异步：本类的方法都是同步的。原因是 Microsoft.Data.Sqlite 的底层驱动
/// 本身就是同步的，写成 async 只是假异步，反而让初学者更难理解。真正的耗时操作
/// （扫描磁盘）会在后台线程里执行，不会卡住界面。
/// </summary>
public sealed class DatabaseService
{
    /// <summary>Files 表的查询列，顺序必须与 ReadFile 中的序号一致。</summary>
    private const string FileColumns = """
        Id, LibraryId, FullPath, Filename, Extension, FileSize, ModifiedTime,
        Duration, SampleRate, BitDepth, Channels, Format, Bitrate, FileHash, Status,
        CreatedTime, UpdatedTime
        """;

    private readonly string _connectionString;

    /// <summary>
    /// 可选的 SQLite journal 模式。为 null 表示【完全不干预】，沿用 SQLite 默认行为。
    /// 详见 <see cref="DatabaseService(string, string?)"/> 的说明。
    /// </summary>
    private readonly string? _journalMode;

    // 批量写入事务（受 _batchLock 保护状态读写）。仅开启该批次的线程复用同一个连接和事务，避免跨线程串用连接。
    private readonly Lock _batchLock = new();
    private SqliteConnection? _batchConnection;
    private SqliteTransaction? _batchTransaction;
    private int _batchThreadId;

    /// <summary>
    /// 创建数据库服务。
    /// </summary>
    /// <param name="databaseFilePath">
    /// 数据库文件的完整路径。生产环境用 <see cref="AppPaths.Default"/> 的 DatabaseFile；
    /// 测试时传入临时目录下的文件，避免污染真实数据库。
    /// </param>
    /// <param name="journalMode">
    /// 可选的 SQLite journal 模式，取值 <c>delete</c> / <c>truncate</c> / <c>persist</c> /
    /// <c>memory</c> / <c>wal</c> / <c>off</c>。
    ///
    /// ============================================================
    /// 【默认值 null 的含义：一个字节都不改】
    /// ============================================================
    /// 为 null 时，本服务【不发送任何 PRAGMA】，完全沿用 SQLite 的默认行为
    /// （即 <c>delete</c>）。生产环境就是走这条路 ——
    /// 这个参数是给【测试】用的，让测试库不要每个写事务都在磁盘上
    /// 建一个 <c>.db-journal</c> 再删掉它。
    ///
    /// 测试基础设施传入 <c>"memory"</c>，原因见 <c>tests/.../TempDatabase.cs</c>：
    /// 本机第三方安全软件把删除 API 挂钩到回收站，于是「建一个 journal 再删掉」
    /// 这个动作会把测试的临时产物源源不断地搬进回收站。
    ///
    /// ============================================================
    /// 【为什么必须在每个连接上单独设 —— 它是连接级的，不是库级的】
    /// ============================================================
    /// SQLite 里只有 WAL 是【持久化】在数据库文件里的；其余模式都是
    /// 【连接级】的开关，新开一条连接就回到默认值。
    /// 所以本类在【每一处】自己开连接的地方都会重新执行一次 PRAGMA：
    /// <see cref="OpenConnection"/>、<see cref="BeginBatch"/>、以及扫描工作区。
    /// </param>
    public DatabaseService(string databaseFilePath, string? journalMode = null)
    {
        if (string.IsNullOrWhiteSpace(databaseFilePath))
        {
            throw new ArgumentException("数据库文件路径不能为空。", nameof(databaseFilePath));
        }

        DatabaseFilePath = databaseFilePath;
        DatabaseDirectory = Path.GetDirectoryName(databaseFilePath) ?? string.Empty;
        _journalMode = NormalizeJournalMode(journalMode);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,

            // SQLite 默认不强制外键约束，必须每个连接显式打开，否则 FK 形同虚设
            ForeignKeys = true,

            // 命令级超时 60s，配合连接级 busy_timeout 防止并发读写时瞬时触发 SQLite Error 5
            DefaultTimeout = 60,
        }.ToString();
    }

    /// <summary>
    /// 校验并规范化 journal 模式。
    ///
    /// 传 null / 空串 → 返回 null（表示「不干预」，默认行为）；
    /// 传合法值 → 返回小写规范形式；
    /// 传别的 → 抛 <see cref="ArgumentException"/>。
    ///
    /// 为什么要白名单：这个值会被拼进 <c>PRAGMA journal_mode = ?</c>，
    /// 而 PRAGMA 不接受参数占位符，只能拼字符串。白名单让拼接天然不可能被注入，
    /// 也让「写错一个字母」在构造时立刻炸掉，而不是静默地什么都没设置。
    /// </summary>
    private static string? NormalizeJournalMode(string? journalMode)
    {
        if (string.IsNullOrWhiteSpace(journalMode))
        {
            return null;
        }

        var normalized = journalMode.Trim().ToLowerInvariant();

        return normalized switch
        {
            "delete" or "truncate" or "persist" or "memory" or "wal" or "off" => normalized,
            _ => throw new ArgumentException(
                $"不支持的 journal 模式：'{journalMode}'。可用值：delete / truncate / persist / memory / wal / off。",
                nameof(journalMode)),
        };
    }

    /// <summary>
    /// 在一条刚打开的连接上应用 journal 模式。
    ///
    /// <paramref name="journalMode"/> 为 null 时【直接返回，一条 SQL 都不发】——
    /// 这是「默认行为完全不变」的保证。
    ///
    /// 调用时机：连接刚 Open、还没有开始任何事务的时候。
    /// （journal 模式不能在事务中途切换，SQLite 会忽略并返回当前值。）
    ///
    /// 做成 internal static 是为了让 <see cref="ScanWorkspace"/> 也能复用同一段逻辑 ——
    /// 它自己开连接，也必须自己设一遍。
    /// </summary>
    internal static void ApplyJournalMode(SqliteConnection connection, string? journalMode)
    {
        if (journalMode is null)
        {
            return;
        }

        using var command = connection.CreateCommand();

        // 走白名单的值，不存在注入面（见 NormalizeJournalMode）
        command.CommandText = $"PRAGMA journal_mode = {journalMode};";

        // PRAGMA journal_mode 会返回【实际生效】的模式。
        // 值非法时 SQLite 不报错，只是原样返回旧模式 —— 所以这里必须核对返回值，
        // 否则「设置了但没生效」会被静默吞掉。
        var actual = command.ExecuteScalar() as string;
        if (!string.Equals(actual, journalMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"journal 模式设置失败：期望 '{journalMode}'，实际 '{actual ?? "<null>"}'。");
        }
    }

    /// <summary>
    /// 在连接上设置 SQLite 锁等待超时（默认 30 秒），避免并发读写或短时写锁立刻抛 SQLite Error 5 (database is locked)。
    /// 属于连接级内存参数，不修改磁盘文件或 journal 模式。
    /// </summary>
    internal static void ApplyBusyTimeout(SqliteConnection connection, int timeoutMs = 30_000)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout = {timeoutMs};";
        command.ExecuteNonQuery();
    }

    /// <summary>数据库文件的完整路径。</summary>
    public string DatabaseFilePath { get; }

    /// <summary>数据库文件所在目录。若路径中没有目录部分，则为空字符串。</summary>
    public string DatabaseDirectory { get; }

    // ================================================================
    // 初始化
    // ================================================================

    /// <summary>
    /// 初始化数据库：建立目录、建立三张表和索引、补齐老库缺的列、写入结构版本。
    ///
    /// 本方法可以重复调用。所有 DDL 都带 IF NOT EXISTS，
    /// 数据库已存在或表已存在时不会报错。
    ///
    /// ============================================================
    /// 【顺序：建表 → 补列 → 写版本号，一步都不能换】
    /// ============================================================
    ///   · 先建表：新库在这一步就拿到了完整的 v2 结构；
    ///   · 再补列：老库的 CREATE TABLE IF NOT EXISTS 是空操作，缺的列在这里补。
    ///     判断依据是「这一列在不在」而不是「版本号是多少」，
    ///     所以上次升级被打断也能自愈；
    ///   · 最后才写版本号：在此之前数据库对外仍然是老版本号，
    ///     不会出现「宣称 v2 却缺列」的状态。
    ///
    /// 详见 <see cref="DatabaseSchema"/> 上的说明。
    /// </summary>
    public void Initialize()
    {
        if (!string.IsNullOrWhiteSpace(DatabaseDirectory))
        {
            Directory.CreateDirectory(DatabaseDirectory);
        }

        using var scope = CreateCommand();

        scope.Command.CommandText = DatabaseSchema.CreateSql;
        scope.Command.ExecuteNonQuery();

        foreach (var addition in DatabaseSchema.ColumnAdditions)
        {
            if (ColumnExists(scope.Command, addition.Table, addition.Column))
            {
                continue;
            }

            // 复用同一个命令对象，但参数不能残留（DDL 本身不带参数，这里只是保险）
            scope.Command.Parameters.Clear();
            scope.Command.CommandText = addition.Sql;
            scope.Command.ExecuteNonQuery();
        }

        scope.Command.Parameters.Clear();

        // ============================================================
        // ⚠️ 只有版本号【确实不一样】时才写。
        // ============================================================
        // PRAGMA user_version = N 即使写进去的值和原来一模一样，
        // 也会改写数据库第 1 页的头部（file change counter 和
        // version-valid-for），从而让整个 .db 文件的 SHA-256 变化。
        //
        // 用户数据一个字节都没动，但「程序被启动过一次」这件事
        // 就变成能从文件指纹上看出来的变化了 —— 对
        // 「正式库绝不能被程序自己改动」这条底线来说，这是完全不必要的干扰，
        // 也让「启动前后库文件指纹一致」这条验收无法成立。
        //
        // 实测：在 372,097,024 字节的正式库上，那一句 PRAGMA 会改动
        //       3 个字节（全部落在页 1 头部）。加上这个判断之后，
        //       对已经是当前版本的库，启动流程对数据库文件【零写入】。
        if (ReadSchemaVersion(scope.Command) != DatabaseSchema.Version)
        {
            scope.Command.CommandText = DatabaseSchema.SetVersionSql;
            scope.Command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 读出当前的 <c>PRAGMA user_version</c>。
    ///
    /// 空的 / 全新的数据库读到 0，正好和任何真实版本号都不相等，
    /// 所以「新库要写版本号」这条路径天然成立。
    /// </summary>
    private static long ReadSchemaVersion(SqliteCommand command)
    {
        command.CommandText = "PRAGMA user_version;";

        var value = command.ExecuteScalar();

        return value is null or DBNull ? 0L : Convert.ToInt64(value);
    }

    /// <summary>
    /// 判断某张表上有没有某一列。
    ///
    /// 表名和列名只能来自 <see cref="DatabaseSchema.ColumnAdditions"/> 里写死的字面量，
    /// 不含任何用户输入 —— 所以这里的字符串拼接不构成注入。
    /// （PRAGMA 不接受参数占位符，只能用字面量拼。）
    /// </summary>
    private static bool ColumnExists(SqliteCommand command, string table, string column)
    {
        command.CommandText = $"PRAGMA table_info({table});";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // table_info 的第 1 列（序号 1）是列名
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 刷新 SQLite 的查询统计信息（执行 <c>ANALYZE;</c>）。
    ///
    /// ============================================================
    /// 【为什么这件事必须做，而且比加索引更重要】
    /// ============================================================
    /// SQLite 的查询优化器靠 sqlite_stat1 里的统计信息来判断「一个条件大概能命中多少行」。
    /// 如果从来没有跑过 ANALYZE，这张表是空的，优化器就只能瞎猜 ——
    /// 它对【任何】等值条件都按「大约命中 10 行」估算。
    ///
    /// 后果在 30 万行的真实数据上实测过，非常严重：
    ///   查一组重复文件（<c>WHERE FileHash = ? AND Status = 'ACTIVE' ORDER BY Id LIMIT 500</c>）
    ///   优化器认为 Status='ACTIVE'（实际 30 万行）和 FileHash='xxx'（实际几行）
    ///   一样便宜，于是选了 IX_Files_Status —— 结果扫遍了全部 30 万条索引项，
    ///   耗时 79.1 毫秒。
    ///
    /// 跑一次 ANALYZE 之后，优化器知道 Status 的区分度极低、FileHash 的区分度极高，
    /// 于是改用 IX_Files_FileHash 直接定位，同一条查询降到 0.3 毫秒 —— 快了 264 倍，
    /// 而且【一个新索引都不用加】。
    ///
    /// 代价：30 万行实测只要 0.18 秒，相对一次完整扫描（约 72 秒）可以忽略不计。
    ///
    /// ============================================================
    /// 【什么时候调用】
    /// ============================================================
    /// 只在扫描 / Hash 任务成功收尾后调用 —— 那才是 Files 表内容真正变化的时刻。
    /// 不要在 <see cref="Initialize"/> 里调用：刚建好的库是空的，统计信息没有意义。
    ///
    /// 必须在所有写事务（尤其是 <see cref="BeginBatch"/> 和 <see cref="ScanWorkspace"/>）
    /// 都结束之后再调用。
    /// </summary>
    public void Analyze()
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "ANALYZE;";
        scope.Command.ExecuteNonQuery();
    }

    // ================================================================
    // 批量写入事务
    // ================================================================

    /// <summary>
    /// 开启一个写事务批次。
    ///
    /// 在 using 范围内，本服务所有写操作都会合并进同一个事务，离开 using 时一次性提交。
    /// 扫描上万个文件时，这比每条记录单独提交快几十倍（SQLite 默认每条语句都要刷盘）。
    ///
    /// 注意：同一个实例同一时间只能有一个批次，不支持嵌套，也不是线程安全的。
    /// </summary>
    public IDisposable BeginBatch()
    {
        SqliteConnection connection;
        lock (_batchLock)
        {
            if (_batchConnection is not null)
            {
                throw new InvalidOperationException("已经有一个批次正在进行中，不支持嵌套。");
            }

            connection = new SqliteConnection(_connectionString);
            connection.Open();

            try
            {
                // 连接级锁等待超时 + journal 模式
                ApplyBusyTimeout(connection);
                ApplyJournalMode(connection, _journalMode);

                _batchTransaction = connection.BeginTransaction();
                _batchConnection = connection;
                _batchThreadId = Environment.CurrentManagedThreadId;
            }
            catch
            {
                _batchTransaction?.Dispose();
                _batchTransaction = null;
                _batchConnection = null;
                _batchThreadId = 0;
                connection.Dispose();
                throw;
            }
        }

        return new BatchScope(this);
    }

    private void EndBatch()
    {
        SqliteTransaction? transaction;
        SqliteConnection? connection;

        lock (_batchLock)
        {
            transaction = _batchTransaction;
            connection = _batchConnection;
            _batchTransaction = null;
            _batchConnection = null;
            _batchThreadId = 0;
        }

        if (transaction is null || connection is null)
        {
            return;
        }

        try
        {
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
        finally
        {
            transaction.Dispose();
            connection.Dispose();
        }
    }

    private sealed class BatchScope(DatabaseService owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.EndBatch();
        }
    }

    // ================================================================
    // Libraries
    // ================================================================

    /// <summary>
    /// 新增一个音频库。
    ///
    /// 若 <see cref="LibraryModel.CreatedTime"/> / <see cref="LibraryModel.UpdatedTime"/>
    /// 还是默认值（0001-01-01），会自动填入当前时间，避免写入无意义的时间。
    /// </summary>
    /// <returns>新记录的 Id。</returns>
    public long AddLibrary(LibraryModel library)
    {
        ArgumentNullException.ThrowIfNull(library);

        var now = DateTime.Now;
        if (library.CreatedTime == default) { library.CreatedTime = now; }
        if (library.UpdatedTime == default) { library.UpdatedTime = now; }

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            INSERT INTO Libraries (Name, RootPath, CreatedTime, UpdatedTime)
            VALUES ($name, $rootPath, $createdTime, $updatedTime)
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$name", library.Name);
        command.Parameters.AddWithValue("$rootPath", library.RootPath);
        command.Parameters.AddWithValue("$createdTime", SqliteTime.ToDb(library.CreatedTime));
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(library.UpdatedTime));

        var id = (long)command.ExecuteScalar()!;
        library.Id = id;
        return id;
    }

    /// <summary>按 Id 查询一个音频库，不存在时返回 null。</summary>
    public LibraryModel? GetLibraryById(long id)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT Id, Name, RootPath, CreatedTime, UpdatedTime
            FROM Libraries
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadLibrary(reader) : null;
    }

    /// <summary>查询全部音频库，按 Id 升序。</summary>
    public IReadOnlyList<LibraryModel> GetLibraries()
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT Id, Name, RootPath, CreatedTime, UpdatedTime
            FROM Libraries
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();
        var result = new List<LibraryModel>();
        while (reader.Read())
        {
            result.Add(ReadLibrary(reader));
        }

        return result;
    }

    /// <summary>
    /// 删除一个音频库。它下面的文件记录会通过外键级联一起删除。
    ///
    /// 注意：只删数据库记录，不碰磁盘上的任何文件。
    /// </summary>
    /// <returns>确实删除了返回 true。</returns>
    public bool DeleteLibrary(long libraryId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = "DELETE FROM Libraries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", libraryId);

        return command.ExecuteNonQuery() > 0;
    }

    // ================================================================
    // Files
    // ================================================================

    /// <summary>
    /// 新增一条文件记录。
    ///
    /// 若 <see cref="FileModel.CreatedTime"/> / <see cref="FileModel.UpdatedTime"/>
    /// 还是默认值，会自动填入当前时间。
    /// </summary>
    /// <returns>新记录的 Id。</returns>
    public long AddFile(FileModel file)
    {
        ArgumentNullException.ThrowIfNull(file);

        var now = DateTime.Now;
        if (file.CreatedTime == default) { file.CreatedTime = now; }
        if (file.UpdatedTime == default) { file.UpdatedTime = now; }

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            INSERT INTO Files (
                LibraryId, FullPath, Filename, Extension, FileSize, ModifiedTime,
                Duration, SampleRate, BitDepth, Channels, Format, Bitrate, FileHash,
                Status, CreatedTime, UpdatedTime
            )
            VALUES (
                $libraryId, $fullPath, $filename, $extension, $fileSize, $modifiedTime,
                $duration, $sampleRate, $bitDepth, $channels, $format, $bitrate, $fileHash,
                $status, $createdTime, $updatedTime
            )
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$libraryId", file.LibraryId);
        command.Parameters.AddWithValue("$fullPath", file.FullPath);
        command.Parameters.AddWithValue("$filename", file.Filename);
        command.Parameters.AddWithValue("$extension", file.Extension);
        command.Parameters.AddWithValue("$fileSize", file.FileSize);
        command.Parameters.AddWithValue("$modifiedTime", SqliteTime.ToDb(file.ModifiedTime));
        AddNullableParameter(command, "$duration", file.Duration);
        AddNullableParameter(command, "$sampleRate", file.SampleRate);
        AddNullableParameter(command, "$bitDepth", file.BitDepth);
        AddNullableParameter(command, "$channels", file.Channels);
        AddNullableParameter(command, "$format", file.Format);
        AddNullableParameter(command, "$bitrate", file.Bitrate);
        AddNullableParameter(command, "$fileHash", file.FileHash);
        command.Parameters.AddWithValue("$status", file.Status);
        command.Parameters.AddWithValue("$createdTime", SqliteTime.ToDb(file.CreatedTime));
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(file.UpdatedTime));

        var id = (long)command.ExecuteScalar()!;
        file.Id = id;
        return id;
    }

    /// <summary>按 Id 查询一条文件记录，不存在时返回 null。</summary>
    public FileModel? GetFileById(long id)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT {FileColumns}
            FROM Files
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadFile(reader) : null;
    }

    /// <summary>
    /// 按「音频库 + 完整路径」查一条文件记录，不存在时返回 null。
    ///
    /// ============================================================
    /// 【为什么必须有它：移动文件时要先拿到【那一条】记录】
    /// ============================================================
    /// V1.6 Step 2 的移动流程第一步是「读取源文件 DB 记录」，然后逐条确认
    /// 记录存在、状态是 ACTIVE、大小和修改时间与磁盘一致。这些都需要【整条记录】，
    /// 而不是「在不在」。
    ///
    /// 为什么不是「用 GetFilesUnderDirectory 再筛一遍」：那个方法按【目录前缀】
    /// 取一整个目录（含子目录）的文件，一个 2,940 个文件的包里它会读出几千行
    /// 再让调用方自己找 —— 白白多做几千倍的工作，而且没有 LibraryId 过滤。
    ///
    /// ⚠️ 为什么要传 <paramref name="libraryId"/> 而不是只给路径：
    /// <c>UX_Files_LibraryId_FullPath</c> 是 (LibraryId, FullPath) 上的唯一索引，
    /// 单独按路径查【不保证只有一行】（同一个路径理论上可以在两个互相嵌套的库里
    /// 各有一条记录）。少一个条件就会从「唯一确定」退化成「随便挑一条」，
    /// 而挑错的那一条会让后面「旧记录标 MISSING」标到别的库上去。
    ///
    /// 走的就是那个唯一索引，代价是一次索引查找，和文件数无关。
    /// </summary>
    /// <param name="libraryId">记录所属的音频库。</param>
    /// <param name="fullPath">文件完整路径（按 NOCASE 比较，和唯一索引一致）。</param>
    public FileModel? GetFileByPath(long libraryId, string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT {FileColumns}
            FROM Files
            WHERE LibraryId = $libraryId AND FullPath = $fullPath COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$fullPath", fullPath);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadFile(reader) : null;
    }

    /// <summary>
    /// 合并把文件复制到目标音效包之后，把这个文件登记进数据库。
    ///
    /// ============================================================
    /// 【为什么必须登记，而不是「让用户重扫一遍」】
    /// ============================================================
    /// 不登记的话，目标包在数据库里就是【残缺】的 ——
    /// 用户紧接着再做一次对比，看到的是合并前的旧数据，
    /// 会以为合并没生效，然后再合并一次。
    ///
    /// 而且登记是【便宜】的：源文件的 Hash 已经在库里了，
    /// 复制不改内容，所以直接沿用，不需要重新读一遍文件算 SHA-256。
    ///
    /// ============================================================
    /// 【为什么是 upsert 而不是 insert】
    /// ============================================================
    /// 「保留源」这个选项会先把这个位置上的旧文件送进回收站（那条记录变成
    /// DELETED），再把源文件复制过来 —— 同一路径会第二次落库。
    /// 而 <c>UX_Files_LibraryId_FullPath</c> 是唯一索引，
    /// 直接 INSERT 会撞约束。所以：有旧行就更新它（把它复活成 ACTIVE），
    /// 没有才插新行。
    ///
    /// 复用同一行还有个好处：这个文件的 CreatedTime 保持第一次扫描时的时间，
    /// 「这个文件是什么时候进库的」不会因为一次合并而丢失。
    /// </summary>
    /// <returns>这条记录的 Id。</returns>
    public long UpsertMergedFile(
        long libraryId,
        string fullPath,
        string filename,
        long fileSize,
        DateTime modifiedTime,
        string? fileHash,
        AudioAttributes attributes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentNullException.ThrowIfNull(attributes);

        var now = DateTime.Now;
        var extension = Path.GetExtension(filename).ToLowerInvariant();
        var modified = SqliteTime.ToDb(SqliteTime.TruncateToMilliseconds(modifiedTime));

        using var scope = CreateCommand();
        var command = scope.Command;

        // 先看这个位置有没有旧记录（可能是一条已经 DELETED 的）。
        command.CommandText = """
            SELECT Id FROM Files
            WHERE LibraryId = $libraryId AND FullPath = $fullPath COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$fullPath", fullPath);

        var existing = command.ExecuteScalar();

        if (existing is long existingId)
        {
            command.Parameters.Clear();
            command.CommandText = """
                UPDATE Files SET
                    Filename     = $filename,
                    Extension    = $extension,
                    FileSize     = $fileSize,
                    ModifiedTime = $modifiedTime,
                    Duration     = $duration,
                    SampleRate   = $sampleRate,
                    BitDepth     = $bitDepth,
                    Channels     = $channels,
                    Format       = $format,
                    Bitrate      = $bitrate,
                    FileHash     = $fileHash,
                    Status       = $status,
                    UpdatedTime  = $updatedTime
                WHERE Id = $id;
                """;
            AddMergedFileParameters(command, filename, extension, fileSize, modified, fileHash, attributes);
            command.Parameters.AddWithValue("$status", FileStatuses.Active);
            command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(now));
            command.Parameters.AddWithValue("$id", existingId);
            command.ExecuteNonQuery();

            return existingId;
        }

        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO Files (
                LibraryId, FullPath, Filename, Extension, FileSize, ModifiedTime,
                Duration, SampleRate, BitDepth, Channels, Format, Bitrate, FileHash,
                Status, CreatedTime, UpdatedTime
            )
            VALUES (
                $libraryId, $fullPath, $filename, $extension, $fileSize, $modifiedTime,
                $duration, $sampleRate, $bitDepth, $channels, $format, $bitrate, $fileHash,
                $status, $createdTime, $updatedTime
            )
            RETURNING Id;
            """;
        AddMergedFileParameters(command, filename, extension, fileSize, modified, fileHash, attributes);
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$fullPath", fullPath);
        command.Parameters.AddWithValue("$status", FileStatuses.Active);
        command.Parameters.AddWithValue("$createdTime", SqliteTime.ToDb(now));
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(now));

        return (long)command.ExecuteScalar()!;
    }

    private static void AddMergedFileParameters(
        SqliteCommand command,
        string filename,
        string extension,
        long fileSize,
        string modified,
        string? fileHash,
        AudioAttributes attributes)
    {
        command.Parameters.AddWithValue("$filename", filename);
        command.Parameters.AddWithValue("$extension", extension);
        command.Parameters.AddWithValue("$fileSize", fileSize);
        command.Parameters.AddWithValue("$modifiedTime", modified);
        AddNullableParameter(command, "$duration", attributes.Duration);
        AddNullableParameter(command, "$sampleRate", attributes.SampleRate);
        AddNullableParameter(command, "$bitDepth", attributes.BitDepth);
        AddNullableParameter(command, "$channels", attributes.Channels);
        AddNullableParameter(command, "$format", attributes.Format);
        AddNullableParameter(command, "$bitrate", attributes.Bitrate);
        AddNullableParameter(command, "$fileHash", fileHash);
    }

    /// <summary>
    /// 查询某个音频库下的全部文件记录，按 Id 升序。
    ///
    /// ⚠️ 这个方法会把整张表读进内存。音频库有 33 万条记录时，它会一次性创建
    /// 33 万个 FileModel 对象 —— 界面绝对不要用它。
    ///
    /// 界面请用 <see cref="GetFilesPaged"/>（每次只取一页）；
    /// 扫描请用 <see cref="ScanWorkspace"/>（预编译语句 + 临时表，内存与文件数无关）。
    /// 这个方法现在只供测试和小规模场景使用。
    /// </summary>
    public IReadOnlyList<FileModel> GetFilesByLibrary(long libraryId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT {FileColumns}
            FROM Files
            WHERE LibraryId = $libraryId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);

        using var reader = command.ExecuteReader();
        var result = new List<FileModel>();
        while (reader.Read())
        {
            result.Add(ReadFile(reader));
        }

        return result;
    }

    /// <summary>
    /// 更新文件状态，同时刷新 UpdatedTime。
    ///
    /// 本方法不做状态合法性检查，而是交给数据库的 CHECK 约束把关 ——
    /// 传入非法状态时 SQLite 会直接抛出异常，这样约束只有一处定义，不会两边不一致。
    /// </summary>
    /// <returns>确实更新到了记录返回 true；Id 不存在返回 false。</returns>
    public bool UpdateFileStatus(long fileId, string status)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            UPDATE Files
            SET Status = $status,
                UpdatedTime = $updatedTime
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(DateTime.Now));
        command.Parameters.AddWithValue("$id", fileId);

        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 更新文件的基础信息（大小、修改时间、状态），同时刷新 UpdatedTime。
    /// 用于增量扫描：文件内容变了但路径没变，记录 Id 保留不变。
    /// </summary>
    /// <returns>确实更新到了记录返回 true。</returns>
    public bool UpdateFileBasicInfo(FileModel file)
    {
        ArgumentNullException.ThrowIfNull(file);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            UPDATE Files
            SET FileSize = $fileSize,
                ModifiedTime = $modifiedTime,
                Status = $status,
                UpdatedTime = $updatedTime
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$fileSize", file.FileSize);
        command.Parameters.AddWithValue("$modifiedTime", SqliteTime.ToDb(file.ModifiedTime));
        command.Parameters.AddWithValue("$status", file.Status);
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(DateTime.Now));
        command.Parameters.AddWithValue("$id", file.Id);

        return command.ExecuteNonQuery() > 0;
    }

    // ================================================================
    // Files —— 分页查询
    //
    // 这一组方法存在的唯一理由：Files 表可能有 33 万条甚至更多记录，
    // 界面绝不能一次全取。所有查询都必须带 LIMIT，并且 COUNT 和取数据分开做。
    // ================================================================

    /// <summary>
    /// 按条件分页查询文件列表。
    ///
    /// 只返回一页（最多 <see cref="FileQuery.MaxPageSize"/> 条），
    /// 同时用一条独立的 COUNT 查询拿到总数，用于显示「第 x / y 页」。
    /// </summary>
    public PagedResult<FileModel> GetFilesPaged(FileQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (page, pageSize, offset) = query.Normalize();
        var items = new List<FileModel>(pageSize);

        using (var scope = CreateCommand())
        {
            var command = scope.Command;
            var where = BuildFileWhereClause(query, command);
            var sortColumn = ResolveSortColumn(query.SortBy);
            var direction = query.Descending ? "DESC" : "ASC";

            // 排序末尾一定补上 Id：
            // 只按 FileSize 这类会重复的字段排序时，同值行的先后顺序是不确定的，
            // 翻页时会出现「上一页见过、下一页又出现」的重复或漏项。
            command.CommandText = $"""
                SELECT {FileColumns}
                FROM Files
                WHERE {where}
                ORDER BY {sortColumn} {direction}, Id
                LIMIT $limit OFFSET $offset;
                """;
            command.Parameters.AddWithValue("$limit", pageSize);
            command.Parameters.AddWithValue("$offset", offset);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                items.Add(ReadFile(reader));
            }
        }

        return new PagedResult<FileModel>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = CountFiles(query),
        };
    }

    /// <summary>统计满足条件的文件总数。不会加载任何记录。</summary>
    public long CountFiles(FileQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        using var scope = CreateCommand();
        var command = scope.Command;
        var where = BuildFileWhereClause(query, command);

        command.CommandText = $"SELECT COUNT(*) FROM Files WHERE {where};";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 查询指定 Hash 对应的全部 ACTIVE 文件（用于展示一组重复文件里到底有哪几个）。
    ///
    /// 为什么只返回 ACTIVE：
    ///   重复组的份数（<see cref="Query.DuplicateHashGroup.CopyCount"/>）本来就是
    ///   按 ACTIVE 数出来的。如果这里把 MISSING / DELETED 也返回，
    ///   界面上就会出现「标题写 3 份、下面列出 4 个文件」这种自相矛盾的情况。
    ///   所以组内文件查询和分组统计必须用同一套筛选条件。
    ///
    /// 上限：单个 Hash 的文件数通常远小于 33 万，但仍然必须有硬上限，
    /// 避免极端情况下（比如同一个文件被复制了上千份）把整张表读进内存。
    /// </summary>
    public IReadOnlyList<FileModel> GetFilesByHash(string fileHash, int limit = 500)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileHash);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT {FileColumns}
            FROM Files
            WHERE FileHash = $fileHash
              AND Status = $active
            ORDER BY Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$fileHash", fileHash);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, FileQuery.MaxPageSize));

        using var reader = command.ExecuteReader();
        var result = new List<FileModel>();
        while (reader.Read())
        {
            result.Add(ReadFile(reader));
        }

        return result;
    }

    // ================================================================
    // Files —— 音效包（Stage 9）
    //
    // 【为什么音效包不需要新表】
    // 包 = 音频文件的【直接父目录】。既然每个文件都已经在 Files 里，
    // 「谁是一个包」就是一个纯派生的事实：
    //     父目录 = FullPath 去掉末尾的 "\文件名"
    // 所以这里用 substr(FullPath, 1, length(FullPath) - length(Filename) - 1)
    // 现算，而不是新增 Directory / Package 表，也不是第二次遍历磁盘。
    // 数据库结构一个字节都没动。
    // ================================================================

    /// <summary>
    /// 列出某个根目录下所有【音效包】，按路径排序。
    ///
    /// ============================================================
    /// 【性能：这是一次全表扫描，已知并接受】
    /// ============================================================
    /// 筛选条件是「FullPath 以 rootPath 开头」，而 Files 上【没有】
    /// FullPath 单列索引（只有 (LibraryId, FullPath) 的联合唯一索引），
    /// 所以 Status = 'ACTIVE' 这个条件几乎命中全表 —— 优化器只能扫。
    ///
    /// 这是刻意的取舍：本方法是用户【明确点了一下「扫描这个文件夹」】
    /// 才会跑的一次性动作，而且有进度、可取消。
    /// 为了它加一个 FullPath 索引会让数据库体积和写入速度都变差，
    /// 而那两样是每天都在付的代价。真要卡了再按实测数据决定
    /// （和 Stage 5/8 的索引政策一致：不做投机性索引）。
    ///
    /// 当 rootPath 正好是某个音频库的根目录时，调用方可以传
    /// <paramref name="libraryId"/>，让它走 IX_Files_LibraryId。
    /// </summary>
    /// <param name="rootPath">要枚举的根目录（含它下面的所有层级）。</param>
    /// <param name="limit">最多返回多少个包。</param>
    /// <param name="libraryId">已知的音频库 Id，可空。传了会快很多。</param>
    public IReadOnlyList<SoundPackage> GetPackages(string rootPath, int limit = 5000, long? libraryId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        var prefix = PathHelper.NormalizeDirectoryPrefix(rootPath);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            WITH active AS (
                SELECT LibraryId,
                       FileSize,
                       FileHash,
                       substr(FullPath, 1, length(FullPath) - length(Filename) - 1) AS PackagePath
                FROM Files
                WHERE Status = $active
                  AND substr(FullPath, 1, length($prefix)) = $prefix COLLATE NOCASE
                  AND ($libraryId IS NULL OR LibraryId = $libraryId)
            ),
            duplicateHashes AS (
                SELECT FileHash
                FROM Files
                WHERE Status = $active AND FileHash IS NOT NULL
                GROUP BY FileHash
                HAVING COUNT(*) > 1
            )
            SELECT a.PackagePath,
                   MAX(a.LibraryId)  AS LibraryId,
                   COUNT(*)          AS FileCount,
                   COALESCE(SUM(a.FileSize), 0) AS TotalSize,
                   COUNT(d.FileHash) AS DuplicateFileCount
            FROM active a
            LEFT JOIN duplicateHashes d ON d.FileHash = a.FileHash
            GROUP BY a.PackagePath
            ORDER BY a.PackagePath
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$prefix", prefix);
        command.Parameters.AddWithValue("$libraryId", (object?)libraryId ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100_000));

        using var reader = command.ExecuteReader();
        var result = new List<SoundPackage>();

        while (reader.Read())
        {
            var packagePath = reader.GetString(0);

            result.Add(new SoundPackage(
                FullPath: packagePath,
                Name: PathHelper.LastSegment(packagePath),
                LibraryId: reader.GetInt64(1),
                FileCount: (int)reader.GetInt64(2),
                TotalSize: reader.GetInt64(3),
                DuplicateFileCount: (int)reader.GetInt64(4)));
        }

        return result;
    }

    /// <summary>
    /// 列出某个目录【及其所有子目录】下的音频文件记录。
    ///
    /// ============================================================
    /// 【和 GetPackages 的口径差别，别混用】
    /// ============================================================
    /// <see cref="GetPackages"/> 只统计「直接父目录等于这个包」的文件；
    /// 本方法统计的是【整棵子树】。两者回答的是不同问题：
    ///   · GetPackages   → 「这个包自己有几个音频」（用于列表显示）
    ///   · 本方法        → 「删掉这个包会动到哪些记录」（用于清理前逐个重校验）
    ///
    /// ============================================================
    /// 【为什么删除前一定要先把它们读出来】
    /// ============================================================
    /// 清理的铁律是「先动文件，再按【真实结果】写库」，而「真实结果」必须
    /// 逐个文件对照 Files 记录来判断（它是不是 ACTIVE、大小和 Hash 有没有变）。
    ///
    /// 如果在删除过程中才去查数据库（每删一个文件查一次），
    /// 33 万行的 Files 表上没有 FullPath 单列索引，那会退化成
    /// 「每个文件一次全表扫描」—— 一个几百文件的包就能把界面卡死。
    /// 所以一次性按前缀取出来，在内存里建字典。
    ///
    /// 结果只随【这一个包】的文件数增长，不随整库大小增长。
    /// </summary>
    /// <param name="directoryPath">目录路径（含子目录）。</param>
    /// <param name="limit">最多返回多少条，防止病态目录吃光内存。</param>
    public IReadOnlyList<FileModel> GetFilesUnderDirectory(string directoryPath, int limit = 50_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        var prefix = PathHelper.NormalizeDirectoryPrefix(directoryPath);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT {FileColumns}
            FROM Files
            WHERE Status = $active
              AND substr(FullPath, 1, length($prefix)) = $prefix COLLATE NOCASE
            ORDER BY FullPath
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$prefix", prefix);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200_000));

        using var reader = command.ExecuteReader();
        var result = new List<FileModel>();

        while (reader.Read())
        {
            result.Add(ReadFile(reader));
        }

        return result;
    }

    /// <summary>
    /// 找出两个音效包里【内容相同】的音频（同一个 Hash 在两边各至少一份）。
    ///
    /// ============================================================
    /// 【这是给用户看的「判断依据」，不是删除指令】
    /// ============================================================
    /// 用户之所以要 A / B 两栏对照，就是想回答一个问题：
    ///   「A 里这个包，和 B 里那个包，是不是同一批素材？」
    /// 本方法把「两边共有的音频」如实列出来，让用户自己决定删哪一个包。
    ///
    /// ⚠️ 本方法【只读】，而且结果里【没有任何删除动作】。
    /// 最终被删的永远是【整个音效包文件夹】，不是这里列出来的某个音频。
    ///
    /// ============================================================
    /// 【文件名可能不一样，所以两边都要返回】
    /// ============================================================
    /// 内容相同的两个文件完全可以叫不同的名字（`Impact_01.wav` vs `冲击01.wav`）。
    /// 只返回一边的名字会让用户以为对不上，所以两个名字都带出来。
    ///
    /// 走的是 IX_Files_FileHash（JOIN 的 b 侧），a 侧按路径前缀过滤。
    /// 这是用户明确点一下才跑的一次性查询，不在任何热路径上。
    /// </summary>
    /// <param name="packagePathA">左边的包路径。</param>
    /// <param name="packagePathB">右边的包路径。</param>
    /// <param name="limit">最多返回多少条。</param>
    public IReadOnlyList<SharedAudio> GetSharedAudio(string packagePathA, string packagePathB, int limit = 500)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        var prefixA = PathHelper.NormalizeDirectoryPrefix(packagePathA);
        var prefixB = PathHelper.NormalizeDirectoryPrefix(packagePathB);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT a.FileHash,
                   a.Filename, a.FullPath, a.FileSize,
                   b.Filename, b.FullPath
            FROM Files a
            JOIN Files b ON b.FileHash = a.FileHash
            WHERE a.Status = $active
              AND b.Status = $active
              AND a.FileHash IS NOT NULL
              AND substr(a.FullPath, 1, length($prefixA)) = $prefixA COLLATE NOCASE
              AND substr(b.FullPath, 1, length($prefixB)) = $prefixB COLLATE NOCASE
            ORDER BY a.FileHash, a.FullPath, b.FullPath
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$prefixA", prefixA);
        command.Parameters.AddWithValue("$prefixB", prefixB);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));

        using var reader = command.ExecuteReader();
        var result = new List<SharedAudio>();

        while (reader.Read())
        {
            result.Add(new SharedAudio(
                FileHash: reader.GetString(0),
                FilenameInA: reader.GetString(1),
                PathInA: reader.GetString(2),
                FileSize: reader.GetInt64(3),
                FilenameInB: reader.GetString(4),
                PathInB: reader.GetString(5)));
        }

        return result;
    }

    // ================================================================
    // Files —— 重复文件分组
    //
    // 关键：分组和聚合全部交给 SQLite 做（GROUP BY + HAVING）。
    // 绝不能把 33 万条 Hash 读到 .NET 里再用 Dictionary 分组 —— 那会直接吃掉几百 MB。
    // 数据库只会把「重复的那些组」返回给我们。
    // ================================================================

    /// <summary>
    /// 分页查询重复文件分组（内容完全相同、文件数大于 1 的 Hash）。
    /// 按「能省下的空间」从大到小排。
    /// </summary>
    public PagedResult<DuplicateHashGroup> GetDuplicateHashGroupsPaged(int page, int pageSize)
    {
        var normalizedPageSize = Math.Clamp(pageSize, 1, FileQuery.MaxPageSize);
        var normalizedPage = Math.Max(page, 1);
        var offset = (long)(normalizedPage - 1) * normalizedPageSize;
        if (offset > int.MaxValue)
        {
            offset = int.MaxValue;
        }

        var items = new List<DuplicateHashGroup>(normalizedPageSize);
        long? totalCount = null;

        using (var scope = CreateCommand())
        {
            var command = scope.Command;

            // 单次 GROUP BY 配合窗口函数 COUNT(*) OVER()，避免翻页时连续扫描两遍全表，且零过期缓存风险。
            command.CommandText = """
                SELECT FileHash,
                       COUNT(*) AS CopyCount,
                       MIN(FileSize) AS FileSize,
                       COUNT(*) OVER() AS TotalGroups
                FROM Files
                WHERE FileHash IS NOT NULL AND Status = $active
                GROUP BY FileHash
                HAVING COUNT(*) > 1
                ORDER BY MIN(FileSize) * (COUNT(*) - 1) DESC, FileHash
                LIMIT $limit OFFSET $offset;
                """;
            command.Parameters.AddWithValue("$active", FileStatuses.Active);
            command.Parameters.AddWithValue("$limit", normalizedPageSize);
            command.Parameters.AddWithValue("$offset", (int)offset);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                totalCount ??= reader.GetInt64(3);
                items.Add(new DuplicateHashGroup
                {
                    FileHash = reader.GetString(0),
                    CopyCount = reader.GetInt64(1),
                    FileSize = reader.GetInt64(2),
                });
            }
        }

        return new PagedResult<DuplicateHashGroup>
        {
            Items = items,
            Page = normalizedPage,
            PageSize = normalizedPageSize,
            TotalCount = totalCount ?? CountDuplicateHashGroups(),
        };
    }

    /// <summary>统计有多少组重复文件。同样由 SQLite 聚合得出。</summary>
    public long CountDuplicateHashGroups()
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT COUNT(*) FROM (
                SELECT FileHash
                FROM Files
                WHERE FileHash IS NOT NULL AND Status = $active
                GROUP BY FileHash
                HAVING COUNT(*) > 1
            );
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);

        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 一次性算出重复文件的三个统计数字：组数、文件数、理论可回收字节数。
    ///
    /// ============================================================
    /// 【为什么是一条 SQL，而不是三次查询】
    /// ============================================================
    /// 三个数字都来自「同一个分组结果」，只是聚合方式不同：
    ///   · 组数 = 有多少个分组
    ///   · 文件数 = 每个分组的份数之和
    ///   · 可回收 = 每个分组 (单文件大小 × (份数 - 1)) 之和
    ///
    /// 所以让 SQLite 先 GROUP BY 一次，再在外层同时算这三个 SUM 就够了。
    /// 如果分成三条 SQL，就要把 33 万行分组三遍 —— 完全是浪费。
    ///
    /// ============================================================
    /// 【内存】
    /// ============================================================
    /// 返回的只有一个 <see cref="DuplicateSummary"/> 对象（三个 long）。
    /// 分组结果全部在 SQLite 内部消化掉了，没有任何 FileModel 或 Hash 字符串进入 .NET 内存。
    ///
    /// ============================================================
    /// 【筛选条件必须和分组查询保持一致】
    /// ============================================================
    /// 和 <see cref="GetDuplicateHashGroupsPaged"/> 用的是同一套条件：
    ///   FileHash IS NOT NULL（没算过 Hash 的不参与）
    ///   Status = 'ACTIVE'    （MISSING / DELETED / UNREADABLE 不参与）
    ///   HAVING COUNT(*) &gt; 1  （至少两份才算重复）
    /// 两边条件一旦不一致，界面上「统计说有 128 组」和「列表只列出 120 组」就会对不上。
    /// </summary>
    public DuplicateSummary GetDuplicateSummary()
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(CopyCount), 0),
                COALESCE(SUM(FileSize * (CopyCount - 1)), 0)
            FROM (
                SELECT FileHash, COUNT(*) AS CopyCount, MIN(FileSize) AS FileSize
                FROM Files
                WHERE FileHash IS NOT NULL AND Status = $active
                GROUP BY FileHash
                HAVING COUNT(*) > 1
            );
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return DuplicateSummary.Empty;
        }

        return new DuplicateSummary
        {
            GroupCount = reader.GetInt64(0),
            FileCount = reader.GetInt64(1),
            RecoverableBytes = reader.GetInt64(2),
        };
    }

    // ================================================================
    // Files —— 音频库统计摘要（全部由 SQLite 聚合）
    // ================================================================

    /// <summary>一次性拿到某个音频库的各状态数量和总大小。</summary>
    public LibrarySummary GetLibrarySummary(long libraryId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(FileSize), 0),
                COALESCE(SUM(CASE WHEN Status = $active THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Status = $missing THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Status = $unreadable THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Status = $deleted THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN FileHash IS NOT NULL THEN 1 ELSE 0 END), 0)
            FROM Files
            WHERE LibraryId = $libraryId;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$missing", FileStatuses.Missing);
        command.Parameters.AddWithValue("$unreadable", FileStatuses.Unreadable);
        command.Parameters.AddWithValue("$deleted", FileStatuses.Deleted);
        command.Parameters.AddWithValue("$libraryId", libraryId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return new LibrarySummary { LibraryId = libraryId };
        }

        return new LibrarySummary
        {
            LibraryId = libraryId,
            TotalCount = reader.GetInt64(0),
            TotalSize = reader.GetInt64(1),
            ActiveCount = reader.GetInt64(2),
            MissingCount = reader.GetInt64(3),
            UnreadableCount = reader.GetInt64(4),
            DeletedCount = reader.GetInt64(5),
            HashedCount = reader.GetInt64(6),
        };
    }

    // ================================================================
    // Files —— Hash 相关
    // ================================================================

    /// <summary>统计还有多少个文件需要计算 Hash。</summary>
    public long CountFilesNeedingHash(long libraryId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            SELECT COUNT(*)
            FROM Files
            WHERE LibraryId = $libraryId
              AND FileHash IS NULL
              AND Status IN ($active, $unreadable);
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$unreadable", FileStatuses.Unreadable);

        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 按 Id 游标取一批待计算 Hash 的文件。
    ///
    /// 这里用「Id &gt; 上一批最后一个 Id」而不是 OFFSET：
    /// 每算完一条，它的 FileHash 就不再是 NULL，会从结果集里消失。
    /// 如果用 OFFSET，结果集边缩边翻页，会漏掉记录。游标法不受影响。
    /// </summary>
    public IReadOnlyList<PendingHashFile> GetFilesNeedingHash(long libraryId, long afterId, int limit)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT Id, FullPath, FileSize
            FROM Files
            WHERE LibraryId = $libraryId
              AND Id > $afterId
              AND FileHash IS NULL
              AND Status IN ($active, $unreadable)
            ORDER BY Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$afterId", afterId);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$unreadable", FileStatuses.Unreadable);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));

        using var reader = command.ExecuteReader();
        var result = new List<PendingHashFile>();
        while (reader.Read())
        {
            result.Add(new PendingHashFile(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2)));
        }

        return result;
    }

    /// <summary>
    /// 写入算好的 Hash，并把状态恢复成 ACTIVE（上次读失败被标记为 UNREADABLE 的，这次读成功了）。
    /// </summary>
    public bool SetFileHash(long fileId, string fileHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileHash);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            UPDATE Files
            SET FileHash = $fileHash,
                Status = $active,
                UpdatedTime = $updatedTime
            WHERE Id = $id AND Status IN ($active, $unreadable);
            """;
        command.Parameters.AddWithValue("$fileHash", fileHash);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$unreadable", FileStatuses.Unreadable);
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(DateTime.Now));
        command.Parameters.AddWithValue("$id", fileId);

        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>把一个文件标记为读不了。文件本身不动，只改状态。</summary>
    public bool MarkFileUnreadable(long fileId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            UPDATE Files
            SET Status = $unreadable,
                UpdatedTime = $updatedTime
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$unreadable", FileStatuses.Unreadable);
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(DateTime.Now));
        command.Parameters.AddWithValue("$id", fileId);

        return command.ExecuteNonQuery() > 0;
    }

    // ================================================================
    // Files —— 音频 metadata 补读（Stage 9.1）
    //
    // 【为什么要补读，而不是重算】
    // Duration / SampleRate / BitDepth / Channels / Format / Bitrate 这六列
    // 建表时就预留了，但从来没有写过 —— 真实库 537,937 行【全是 NULL】。
    // 补读只读每个文件的【文件头】（几十到几千字节），
    // 【绝不重算 SHA-256】—— 那要读完整文件，代价差几个数量级。
    //
    // 【为什么用 Format IS NULL 判断「还没读过」】
    // 因为任何一次成功的解析都会写下 Format（WAV/AIFF/FLAC/MP3）。
    // 解析失败的文件六个字段会保持 NULL，于是下次还会被取出来重试 ——
    // 这是刻意的：上次失败可能只是因为文件被 DAW 临时占用了。
    // 代价是「待处理数」不会归零，所以任务结果里会如实分开报
    // 「成功了多少 / 读不出来多少」，而不是假装全都成功了。
    // ================================================================

    /// <summary>还有多少个文件没读过 metadata。</summary>
    public long CountFilesNeedingMetadata(long libraryId)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT COUNT(*)
            FROM Files
            WHERE LibraryId = $libraryId
              AND Status    = $active
              AND Format IS NULL;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);

        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 按 Id 游标取一批还没读过 metadata 的文件。
    ///
    /// 用「Id &gt; afterId」而不是 OFFSET：游标一旦跳过就再也不回头，
    /// 于是读不出来的文件不会被反复取出来导致死循环
    /// （和 <see cref="GetFilesNeedingHash"/> 完全一样的理由）。
    /// </summary>
    /// <param name="libraryId">音频库。</param>
    /// <param name="afterId">上一批的最后一个 Id。</param>
    /// <param name="limit">最多取多少条。</param>
    public IReadOnlyList<PendingHashFile> GetFilesNeedingMetadata(long libraryId, long afterId, int limit)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            SELECT Id, FullPath, FileSize
            FROM Files
            WHERE LibraryId = $libraryId
              AND Status    = $active
              AND Format IS NULL
              AND Id > $afterId
            ORDER BY Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$libraryId", libraryId);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$afterId", afterId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));

        using var reader = command.ExecuteReader();
        var result = new List<PendingHashFile>();

        while (reader.Read())
        {
            result.Add(new PendingHashFile(
                Id: reader.GetInt64(0),
                FullPath: reader.GetString(1),
                FileSize: reader.GetInt64(2)));
        }

        return result;
    }

    /// <summary>
    /// 写入一个文件的 metadata。
    ///
    /// ⚠️ 只写这六列，【不碰】FileHash / FileSize / ModifiedTime / Status ——
    /// 补读是「加信息」，不是「重新认定这个文件」。
    /// 尤其不能碰 ModifiedTime：增量扫描靠它判断文件有没有变，
    /// 改了它会让下一次扫描把整个库当成「全都变了」。
    /// </summary>
    public bool SetFileAudioMetadata(long fileId, Metadata.AudioMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            UPDATE Files
            SET Duration    = $duration,
                SampleRate  = $sampleRate,
                BitDepth    = $bitDepth,
                Channels    = $channels,
                Format      = $format,
                Bitrate     = $bitrate,
                UpdatedTime = $updatedTime
            WHERE Id = $id;
            """;
        AddNullableParameter(command, "$duration", metadata.Duration);
        AddNullableParameter(command, "$sampleRate", metadata.SampleRate);
        AddNullableParameter(command, "$bitDepth", metadata.BitDepth);
        AddNullableParameter(command, "$channels", metadata.Channels);
        AddNullableParameter(command, "$format", metadata.Format);
        AddNullableParameter(command, "$bitrate", metadata.Bitrate);
        command.Parameters.AddWithValue("$updatedTime", SqliteTime.ToDb(DateTime.Now));
        command.Parameters.AddWithValue("$id", fileId);

        return command.ExecuteNonQuery() > 0;
    }

    // ================================================================
    // 扫描工作区
    // ================================================================

    /// <summary>
    /// 为一次扫描创建工作区：独占一个连接 + 事务 + 一张临时表。
    ///
    /// 为什么要独占连接：临时表是「按连接」存在的，只有同一个连接才看得到。
    /// 关闭连接时临时表自动消失，不会在数据库文件里留下任何东西。
    /// </summary>
    public ScanWorkspace CreateScanWorkspace(
        long libraryId,
        int commitBatchSize = ScanWorkspace.DefaultCommitBatchSize)
        => new(_connectionString, libraryId, commitBatchSize, _journalMode);

    // ================================================================
    // Operations
    // ================================================================

    /// <summary>
    /// 新增一条操作日志。
    ///
    /// 若 <see cref="OperationModel.OperatedTime"/> 还是默认值，会自动填入当前时间。
    /// </summary>
    /// <returns>新记录的 Id。</returns>
    public long AddOperation(OperationModel operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (operation.OperatedTime == default)
        {
            operation.OperatedTime = DateTime.Now;
        }

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = """
            INSERT INTO Operations (
                BatchId, OperationType, OperatedTime,
                OriginalPath, TargetPath, FileStatus, FileSize, FileCount, Note
            )
            VALUES (
                $batchId, $operationType, $operatedTime,
                $originalPath, $targetPath, $fileStatus, $fileSize, $fileCount, $note
            )
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$batchId", operation.BatchId);
        command.Parameters.AddWithValue("$operationType", operation.OperationType);
        command.Parameters.AddWithValue("$operatedTime", SqliteTime.ToDb(operation.OperatedTime));
        AddNullableParameter(command, "$originalPath", operation.OriginalPath);
        AddNullableParameter(command, "$targetPath", operation.TargetPath);
        AddNullableParameter(command, "$fileStatus", operation.FileStatus);
        AddNullableParameter(command, "$fileSize", operation.FileSize);
        AddNullableParameter(command, "$fileCount", operation.FileCount);
        AddNullableParameter(command, "$note", operation.Note);

        var id = (long)command.ExecuteScalar()!;
        operation.Id = id;
        return id;
    }

    // ================================================================
    // Operations —— 撤销（Stage 8）
    //
    // 【撤销的取数路径只有一条：从 Operations 出发】
    // 一次清理只会写下「被清理的那几个文件」条数的操作记录，
    // 而 Files 有 33 万行。所以「找可撤销的批次」这件事必须从 Operations 开始，
    // 绝不能反过来去扫 Files —— 那会把整个库读一遍，还读不出任何
    // 「当初到底清理成功了没有」的信息。
    // ================================================================

    /// <summary>
    /// 单个批次最多装载多少个文件到撤销计划里。
    ///
    /// 这是一个硬上限，防止病态情况下把几十万条记录读进内存。
    /// 超过上限时计划会如实标记「被截断」，用户可以再点一次撤销把剩下的恢复完
    /// —— 因为已经恢复的那些文件不再是「这条路径上最新的操作」，
    /// 会自动从下一轮候选里消失。
    /// </summary>
    public const int MaxUndoFileCount = 50_000;

    /// <summary>
    /// 「每条原始路径上【最新的那一次成功回收】」。
    ///
    /// 撤销的三个查询都要表达同一件事：一条 <c>MOVE_*_TO_RECYCLE_BIN</c> 记录
    /// 只有在「这条路径上没有更新的成功回收」时才算数。
    /// 把它抽成一份，是因为三处各写一遍迟早会写歪一处 ——
    /// 而写歪的后果是「撤销过的批次又出现在列表里」或者「该能撤的撤不了」。
    ///
    /// ⚠️ 这里必须【同时认文件和目录两种回收类型】
    /// （<c>OperationType IN ($recycle, $recycleDir)</c>）。
    /// 只认文件的话，一个「只删过空文件夹」的批次永远不会认为自己被更新过，
    /// 于是撤销完还赖在候选列表里不走。
    ///
    /// 为什么用这个写法而不是相关 <c>NOT EXISTS</c>，
    /// 见 <see cref="GetUndoableRecycleBatches"/> 上的实测说明。
    /// </summary>
    private const string LatestSuccessfulRecycleCte = """
        WITH latest(Id, OriginalPath) AS (
            SELECT MAX(Id), OriginalPath
            FROM Operations
            WHERE OperationType IN ($recycle, $recycleDir)
              AND FileStatus    = $deleted
              AND OriginalPath IS NOT NULL
            GROUP BY OriginalPath
        )
        """;

    /// <summary>
    /// 给上面那个 CTE 补参数。三个撤销查询共用，避免漏加一个。
    /// </summary>
    private static void AddRecycleParameters(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$recycle", OperationTypes.MoveToRecycleBin);
        command.Parameters.AddWithValue("$recycleDir", OperationTypes.MoveDirectoryToRecycleBin);
        command.Parameters.AddWithValue("$deleted", FileStatuses.Deleted);
    }

    /// <summary>
    /// 找出还能撤销的清理批次，最近的在前面。
    ///
    /// ============================================================
    /// 【什么才算「还能撤销」—— 三个条件缺一不可】
    /// ============================================================
    ///   1. <c>OperationType = MOVE_TO_RECYCLE_BIN</c> 且 <c>FileStatus = DELETED</c>：
    ///      Stage 7 只在【确认进了回收站之后】才写 DELETED，
    ///      失败和跳过写的都是原来的 ACTIVE。所以这一条 = 「当初确实回收成功了」。
    ///
    ///   2. <c>NOT EXISTS(同一条路径上更新的【成功】回收)</c>：
    ///      这条是【撤销过的批次不许再撤销一次】的关键。一次撤销会写一条 RESTORE，
    ///      于是这条路径上最新的操作变成了 RESTORE，整个批次自然从候选里消失
    ///      —— 不需要额外记一个「已撤销」标志位。
    ///
    ///      注意这里限定的是「更新的【成功】回收」，而不是「更新的任意操作」：
    ///        · 只认 <c>OperationType = MOVE_TO_RECYCLE_BIN</c> 且 <c>FileStatus = DELETED</c>，
    ///          所以一次【失败】的撤销（它写的 RESTORE 行不改文件状态）
    ///          不会把这一批永久踢出候选 —— 用户可以解锁文件之后再撤一次。
    ///        · 同一个路径「清理 → 恢复 → 又被清理」时，新的那次清理会把老的批次
    ///          挤掉，于是撤销的永远是【当前躺在回收站里的那一份】。
    ///
    ///   3. <c>Files.Status 仍然是 DELETED</c>：
    ///      Operations 是历史快照，Files 才是现在的事实。
    ///      两条都满足才说明「数据库认为它现在躺在回收站里」。
    ///      这一条也顺带保证了「已经成功恢复过的批次」不会再被当成可撤销。
    ///
    /// 注意这里【不检查回收站里那个文件还在不在】—— 那需要读磁盘，
    /// 是 RestoreService 建计划时的事。本方法只回答「数据库这边能不能撤」。
    ///
    /// ============================================================
    /// 【为什么写成「CTE 取最新 + 相关 IN」而不是「相关 NOT EXISTS」】
    /// ============================================================
    /// 这个改写不是风格问题，是【实测出来的】。原来写的是
    /// <c>NOT EXISTS (SELECT 1 FROM Operations newer WHERE newer.OriginalPath = o.OriginalPath
    /// AND ... AND newer.Id > o.Id)</c>，而 Operations 上没有 OriginalPath 索引，
    /// 于是 SQLite 只能退化成 <c>SEARCH newer USING INTEGER PRIMARY KEY (rowid>?)</c>
    /// —— 对每一行都扫一遍「Id 比它大的所有行」，整体是 O(n²)。
    ///
    /// 30 万行 Files + 一个批次的实测（同一台机器，同一份数据）：
    ///   批次 1,000 行 →    68 ms
    ///   批次 10,000 行 → 2,593 ms
    ///   批次 20,000 行 → 15,764 ms
    ///   批次 50,000 行 → 139,066 ms ← 就是 <see cref="MaxUndoFileCount"/> 的上限
    ///
    /// 而 <see cref="MaxUndoFileCount"/> 恰好是 50,000：用户只要清理过 5 万份重复副本，
    /// 打开界面或点一下「刷新」就会卡住两分多钟，而且没有进度、不能取消。
    ///
    /// 改成现在这样之后（同一份数据实测）：
    ///   批次 1,000 行 → 1.4 ms（49.9×）
    ///   批次 10,000 行 → 15.7 ms（161.2×）
    ///   批次 20,000 行 → 35.1 ms
    ///   批次 50,000 行 → 103.7 ms（1,341×）
    ///
    /// 关键是查询计划变了：那个子查询从「每行跑一次的相关子查询」变成了
    /// <c>LIST SUBQUERY</c> + <c>REUSE</c>（SQLite 只算一次，再用 Bloom filter 过滤）。
    ///
    /// 【这个改写没有加任何索引】—— 用的还是原来那两个（IX_Operations_BatchId、
    /// IX_Files_Status），所以数据库体积和写入速度一个字节都没变。
    /// 也【不依赖 ANALYZE】：有没有统计信息，查询计划完全一样、耗时也一样
    /// （实测 1,000 / 10,000 / 20,000 / 50,000 四档两边都一致）。
    /// 这一条是特意验证过的 —— 靠 SQLite 自动索引的写法在没跑过 ANALYZE 时会退化回二次方。
    ///
    /// 【语义完全等价】改写前后逐行比对过（含回收失败行、跳过行、文件记录已消失的行、
    /// 更老的历史批次、RESTORE 行，以及「同一个路径被两个音频库各记了一份」）：
    /// 「Id = 这条路径上最大的成功回收 Id」和「不存在更新的成功回收」是同一件事。
    /// 用 IN 而不是 INNER JOIN 也是刻意的：同一个路径可能在两个音频库里各有一条记录，
    /// 用 JOIN 会把行数翻倍，于是 FileCount 和 TotalBytes 都会算多。
    /// </summary>
    /// <param name="limit">最多返回多少个批次。会被夹到 1..100。</param>
    public IReadOnlyList<RecycleBatchCandidate> GetUndoableRecycleBatches(int limit = 20)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            {LatestSuccessfulRecycleCte},
            restored(Id, OriginalPath) AS (
                SELECT MAX(Id), OriginalPath
                FROM Operations
                WHERE OperationType = $restore
                  AND FileStatus    = $active
                  AND OriginalPath IS NOT NULL
                GROUP BY OriginalPath
            )
            SELECT o.BatchId,
                   COUNT(*)                     AS FileCount,
                   COALESCE(SUM(o.FileSize), 0) AS TotalBytes,
                   MAX(o.OperatedTime)          AS LastOperatedTime
            FROM latest l
            JOIN Operations o ON o.Id = l.Id
            LEFT JOIN restored r ON r.OriginalPath = l.OriginalPath
            WHERE l.OriginalPath IN (
                    SELECT f.FullPath FROM Files f WHERE f.Status = $deleted
                  )
               OR (
                    o.OperationType = $recycleDir
                    AND (r.Id IS NULL OR r.Id < l.Id)
                  )
            GROUP BY o.BatchId
            ORDER BY MAX(o.OperatedTime) DESC, o.BatchId DESC
            LIMIT $limit;
            """;
        AddRecycleParameters(command);
        command.Parameters.AddWithValue("$restore", OperationTypes.Restore);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));

        using var reader = command.ExecuteReader();
        var result = new List<RecycleBatchCandidate>();

        while (reader.Read())
        {
            result.Add(new RecycleBatchCandidate(
                BatchId: reader.GetString(0),
                FileCount: (int)reader.GetInt64(1),
                TotalBytes: reader.GetInt64(2),
                RecycledTime: SqliteTime.FromDb(reader.GetString(3))));
        }

        return result;
    }

    /// <summary>
    /// 取一个批次里所有【还能撤销】的文件，连同它们 Files 记录的当前状态。
    ///
    /// 筛选条件和 <see cref="GetUndoableRecycleBatches"/> 完全一致
    /// （成功过、是这条路径上最新的操作、Files 还认为它被删了），
    /// 只是限定在某一个 BatchId 上。
    ///
    /// 这里用 LEFT JOIN 而不是 INNER JOIN：Files 记录已经不在了的文件
    /// 也要取回来，好让界面上能说清楚「为什么这一个恢复不了」，
    /// 而不是让它悄悄消失。
    ///
    /// 筛选用 <see cref="LatestSuccessfulRecycleCte"/> 而不是相关 <c>NOT EXISTS</c>，
    /// 原因和 <see cref="GetUndoableRecycleBatches"/> 一样（那里有实测数据）：
    /// 相关子查询在批次大的时候是 O(n²)。
    /// </summary>
    /// <param name="batchId">批次号。</param>
    /// <param name="limit">最多返回多少条，会被夹到 1..<see cref="MaxUndoFileCount"/>。</param>
    public IReadOnlyList<RecycledFileRow> GetUndoableRecycleOperations(string batchId, int limit = MaxUndoFileCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            {LatestSuccessfulRecycleCte}
            SELECT o.Id,
                   o.BatchId,
                   o.OriginalPath,
                   o.FileSize,
                   o.OperatedTime,
                   o.OperationType,
                   f.Id     AS FileId,
                   f.Status AS FileStatus
            FROM latest l
            JOIN Operations o ON o.Id = l.Id
            LEFT JOIN Files f
                   ON f.FullPath = o.OriginalPath
            WHERE o.BatchId = $batchId
            ORDER BY o.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$batchId", batchId);
        AddRecycleParameters(command);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, MaxUndoFileCount));

        using var reader = command.ExecuteReader();
        var result = new List<RecycledFileRow>();

        while (reader.Read())
        {
            result.Add(new RecycledFileRow(
                OperationId: reader.GetInt64(0),
                BatchId: reader.GetString(1),
                OriginalPath: reader.GetString(2),
                FileSize: reader.IsDBNull(3) ? null : reader.GetInt64(3),
                OperatedTime: SqliteTime.FromDb(reader.GetString(4)),
                OperationType: reader.GetString(5),
                FileId: reader.IsDBNull(6) ? null : reader.GetInt64(6),
                FileStatus: reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return result;
    }

    /// <summary>
    /// 数一个批次里【还能撤销】的文件总数。
    ///
    /// 用来发现「计划被 <see cref="MaxUndoFileCount"/> 截断了」这件事：
    /// 总数比计划里的条目多，就说明还剩下一部分没进计划。
    ///
    /// 和 <see cref="GetUndoableRecycleOperations"/> 用同一份
    /// <see cref="LatestSuccessfulRecycleCte"/>，所以两者的口径永远一致 ——
    /// 两处口径不一致会直接表现为「计划说 500 个、实际只装了 499 个」。
    /// </summary>
    public int CountUndoableRecycleOperations(string batchId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            {LatestSuccessfulRecycleCte}
            SELECT COUNT(*)
            FROM latest l
            JOIN Operations o ON o.Id = l.Id
            WHERE o.BatchId = $batchId;
            """;
        command.Parameters.AddWithValue("$batchId", batchId);
        AddRecycleParameters(command);

        return (int)(long)command.ExecuteScalar()!;
    }

    // ================================================================
    // 本次清理回收站（Stage 9.1 · 需求 §十六–§二十）
    //
    // 【它就是按 BatchId 分组，没有新表】
    //   用户按一次「发送到回收站」= 一个 BatchId，
    //   成功 / 失败 / 跳过每一条都写一行 Operations，都带同一个 BatchId。
    //   所以「一次清理」这件事本来就完整地记在库里了。
    //
    // 【它和「撤销上一次清理」是什么关系】
    //   同一批数据，两个视角：
    //     · GetUndoableRecycleBatches → 只列【还能撤】的批次（Stage 8 的撤销下拉框用）；
    //     · GetCleanupSessions        → 列【所有】清理批次，并说清每一批现在的状态
    //                                   （已恢复 / 部分恢复 / 不可恢复）。
    //   后者是用户要的「回收站记录」，前者只是它的一个筛选子集。
    // ================================================================

    /// <summary>一次最多列出多少个清理会话。</summary>
    public const int MaxCleanupSessions = 100;

    /// <summary>
    /// 列出最近的清理会话（需求 §十六：会话号 / 时间 / 音效包 / 原始路径 /
    /// 文件数 / 总大小 / 状态 / 能否撤销）。
    ///
    /// 两个查询：先取会话行，再取这些会话里的音效包汇总行。
    /// 两者用【同一段 visible 子查询】限定范围，所以不可能出现
    /// 「列表里有这个会话、点进去没有包」这种对不上的情况。
    ///
    /// ⚠️ 文件数与总大小统计的是【确实进了回收站】的那些
    /// （<c>FileStatus = DELETED</c>），不是「尝试过的」。
    /// 一次失败或跳过的清理不该在回收站里显示成「删了 1.4 GB」。
    /// </summary>
    /// <param name="limit">最多返回多少个会话，会被夹到 1..<see cref="MaxCleanupSessions"/>。</param>
    public IReadOnlyList<CleanupSession> GetCleanupSessions(int limit = 50)
    {
        var clamped = Math.Clamp(limit, 1, MaxCleanupSessions);

        var headers = ReadCleanupSessionHeaders(clamped);
        if (headers.Count == 0)
        {
            return [];
        }

        var packages = ReadCleanupSessionPackages(clamped);

        var result = new List<CleanupSession>(headers.Count);

        foreach (var header in headers)
        {
            result.Add(new CleanupSession(
                BatchId: header.BatchId,
                OperatedTime: header.OperatedTime,
                FileCount: header.FileCount,
                TotalBytes: header.TotalBytes,
                EntryCount: header.EntryCount,
                UndoableCount: header.UndoableCount,
                Packages: packages.TryGetValue(header.BatchId, out var list) ? list : []));
        }

        return result;
    }

    private sealed record CleanupSessionHeader(
        string BatchId,
        DateTime OperatedTime,
        int FileCount,
        long TotalBytes,
        int EntryCount,
        int UndoableCount);

    private List<CleanupSessionHeader> ReadCleanupSessionHeaders(int limit)
    {
        using var scope = CreateCommand();
        var command = scope.Command;
        command.CommandText = $"""
            {LatestSuccessfulRecycleCte},
            restored(Id, OriginalPath) AS (
                SELECT MAX(Id), OriginalPath
                FROM Operations
                WHERE OperationType = $restore
                  AND FileStatus    = $active
                  AND OriginalPath IS NOT NULL
                GROUP BY OriginalPath
            ),
            visible(BatchId) AS (
                SELECT BatchId
                FROM Operations
                GROUP BY BatchId
                ORDER BY MAX(OperatedTime) DESC, BatchId DESC
                LIMIT $limit
            ),
            undoable(BatchId, UndoableCount) AS (
                SELECT o.BatchId, COUNT(*)
                FROM latest l
                JOIN Operations o ON o.Id = l.Id
                LEFT JOIN restored r ON r.OriginalPath = l.OriginalPath
                WHERE l.OriginalPath IN (
                        SELECT f.FullPath FROM Files f WHERE f.Status = $deleted
                      )
                   OR (
                        o.OperationType = $recycleDir
                        AND (r.Id IS NULL OR r.Id < l.Id)
                      )
                GROUP BY o.BatchId
            )
            SELECT o.BatchId,
                   MAX(o.OperatedTime) AS OperatedTime,
                   COUNT(CASE WHEN o.OperationType = $recycle AND o.FileStatus = $deleted
                              THEN 1 END) AS FileCount,
                   COALESCE(SUM(CASE WHEN o.OperationType = $recycle AND o.FileStatus = $deleted
                                     THEN o.FileSize ELSE 0 END), 0) AS TotalBytes,
                   COUNT(CASE WHEN o.OperationType IN ($recycle, $recycleDir)
                                   AND o.FileStatus = $deleted
                              THEN 1 END) AS EntryCount,
                   COALESCE(u.UndoableCount, 0) AS UndoableCount
            FROM Operations o
            JOIN visible v ON v.BatchId = o.BatchId
            LEFT JOIN undoable u ON u.BatchId = o.BatchId
            GROUP BY o.BatchId
            ORDER BY MAX(o.OperatedTime) DESC, o.BatchId DESC;
            """;
        AddRecycleParameters(command);
        command.Parameters.AddWithValue("$restore", OperationTypes.Restore);
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var result = new List<CleanupSessionHeader>();

        while (reader.Read())
        {
            result.Add(new CleanupSessionHeader(
                BatchId: reader.GetString(0),
                OperatedTime: SqliteTime.FromDb(reader.GetString(1)),
                FileCount: (int)reader.GetInt64(2),
                TotalBytes: reader.GetInt64(3),
                EntryCount: (int)reader.GetInt64(4),
                UndoableCount: (int)reader.GetInt64(5)));
        }

        return result;
    }

    /// <summary>
    /// 取最近 <paramref name="limit"/> 个会话里的音效包汇总行，按 BatchId 分组。
    ///
    /// 只查包级汇总行（<see cref="OperationTypes.MovePackageToRecycleBin"/>）。
    /// 老批次（Stage 7/8/9 的文件级 / 目录级清理）没有这类行，
    /// 于是那些会话的 Packages 是空列表 —— 界面据此显示成「重复文件」或「空文件夹」，
    /// 而不是硬凑出一个包名。
    /// </summary>
    private Dictionary<string, List<CleanupSessionPackage>> ReadCleanupSessionPackages(int limit)
    {
        using var scope = CreateCommand();
        var command = scope.Command;

        // 每个包里【确实进了回收站】的音频字节合计。
        // 用 substr 而不是 LIKE 做前缀匹配：包路径里可能含 % 或 _（都是 LIKE 的通配符），
        // 而文件名里出现下划线非常常见 —— 用 LIKE 会静默匹配到别的包。
        command.CommandText = """
            SELECT o.BatchId,
                   o.OriginalPath,
                   COALESCE(o.FileCount, 0) AS FileCount,
                   COALESCE((
                       SELECT SUM(f.FileSize)
                       FROM Operations f
                       WHERE f.BatchId       = o.BatchId
                         AND f.OperationType = $recycle
                         AND f.FileStatus    = $deleted
                         AND substr(f.OriginalPath, 1, length(o.OriginalPath) + 1)
                             = o.OriginalPath || '\'
                   ), 0) AS TotalBytes
            FROM Operations o
            JOIN (
                SELECT BatchId
                FROM Operations
                GROUP BY BatchId
                ORDER BY MAX(OperatedTime) DESC, BatchId DESC
                LIMIT $limit
            ) v ON v.BatchId = o.BatchId
            WHERE o.OperationType = $package
            ORDER BY o.Id;
            """;
        command.Parameters.AddWithValue("$recycle", OperationTypes.MoveToRecycleBin);
        command.Parameters.AddWithValue("$deleted", FileStatuses.Deleted);
        command.Parameters.AddWithValue("$package", OperationTypes.MovePackageToRecycleBin);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, List<CleanupSessionPackage>>(StringComparer.Ordinal);

        while (reader.Read())
        {
            var batchId = reader.GetString(0);
            var path = reader.GetString(1);

            if (!result.TryGetValue(batchId, out var list))
            {
                list = [];
                result[batchId] = list;
            }

            list.Add(new CleanupSessionPackage(
                PackagePath: path,
                Name: PathHelper.LastSegment(path),
                FileCount: (int)reader.GetInt64(2),
                TotalBytes: reader.GetInt64(3)));
        }

        return result;
    }

    // ================================================================
    // 音效包重复（Stage 9.1）
    //
    // 【这一组方法回答的问题】
    //   「精确重复」已经算出哪些 Hash 有多份。但用户管理资产的单位是文件夹，
    //   所以他真正要看的句子是「A 这个包和 B 那个包是同一批素材」。
    //   这一组方法就是把「哪些文件重复」聚合成「哪些包有重复关系」。
    //
    // 【没有新表、没有新列、没有新索引】
    //   包 = 音频文件的【直接父目录】，是纯派生的事实：
    //       父目录 = FullPath 去掉末尾的 "\文件名"
    //   所以整条链路都是查询投影，数据库结构一个字节都没动。
    // ================================================================

    /// <summary>
    /// 一次分析最多返回多少对音效包。
    ///
    /// 真实库实测是 12,952 对，离这个上限还很远。
    /// 设上限是为了防止病态数据（例如把整个磁盘当音效库扫）
    /// 一次性造出几百万个对象把内存吃光。
    /// 触到上限时结果会标记 <see cref="PackagePairAnalysis.Truncated"/>，
    /// 界面必须如实说出来。
    /// </summary>
    public const int MaxPackagePairs = 50_000;

    /// <summary>
    /// A / B 对比最多返回多少行明细。
    ///
    /// 真实数据里最大的一对是 1,466 个重复音频，离上限很远。
    /// 明细是给人看的，几千行已经远超「能看」的范围了。
    /// </summary>
    public const int MaxPackageComparisonRows = 5_000;

    /// <summary>
    /// 一个文件所属音效包（= 它的【直接父目录】）的 SQL 表达式。
    ///
    /// <c>substr(FullPath, 1, length(FullPath) - length(Filename) - 1)</c>
    /// 的含义是「去掉末尾的文件名和它前面那个分隔符」。
    /// SQLite 的 substr 在长度为负时会返回前缀，所以这个写法不需要分支。
    ///
    /// ⚠️ 它依赖「Filename 恰好是 FullPath 的最后一段」这个不变量。
    /// 扫描器保证了这一点；任何新增的写路径也必须保证 ——
    /// 否则父目录会算错，而且是【静默算错】。
    ///
    /// ⚠️⚠️ 结果【不带】结尾反斜杠：`H:\AMB\Rain`。
    /// 因为它把文件名【和它前面那个分隔符】一起去掉了。
    /// 所以拿它去比较时要用 <see cref="PathHelper.Normalize"/>，
    /// 绝不能用 <see cref="PathHelper.NormalizeDirectoryPrefix"/> ——
    /// 后者会补出一个结尾反斜杠，于是等值比较永远不成立，
    /// 而且【不报错】，只表现为「一对包都打不开」。这个坑踩过一次。
    ///
    /// ⚠️ 盘符根目录下的文件是唯一的例外：`E:\a.wav` 会算出 `E:`。
    /// 那是无效目录名，所以任何基于它的删除都会失败 —— 失败是安全的。
    /// 真实库里没有这种文件。
    /// </summary>
    private const string PackagePathExpression =
        "substr(FullPath, 1, length(FullPath) - length(Filename) - 1)";

    /// <summary>
    /// 同上，但带上表别名（JOIN 时两个 Files 都要算自己的父目录）。
    ///
    /// 写成方法而不是对上面的常量做字符串替换 ——
    /// 那种替换一旦有人改了常量里的写法就会静默失效，
    /// 而失效的后果是父目录算错，也就是【删错文件夹】。
    /// </summary>
    private static string PackagePathExpressionFor(string alias) =>
        $"substr({alias}.FullPath, 1, length({alias}.FullPath) - length({alias}.Filename) - 1)";

    /// <summary>
    /// 「音效包对」聚合的前半段，两条查询共用。
    ///
    /// ============================================================
    /// 【为什么重复的定义是 COUNT(DISTINCT Parent) > 1，而不是 COUNT(*) > 1】
    /// ============================================================
    /// 后者会把【包内自重复】（同一个 Hash 在同一个目录里有两份）也算进来。
    /// 那种重复不会产生任何包对，但会让「这个包有几个重复音频」被算大 ——
    /// 界面上就会出现「说有 5 个重复，点进去一个对手都没有」。
    ///
    /// 用 COUNT(DISTINCT Parent) 之后，「跨包重复」这个语义就写死在定义里了，
    /// 包对和包视图两个口径不可能对不上。
    ///
    /// ⚠️ 只有一份定义是刻意的。如果两条查询各写一遍，
    /// 迟早会改歪一处，然后两个视图给出互相矛盾的数字 ——
    /// 那种 bug 极难发现，因为两边单独看都挺合理。
    /// </summary>
    private const string PackagePairPrefixSql = $"""
        WITH f AS (
            SELECT FileHash,
                   FileSize,
                   {PackagePathExpression} AS Parent
            FROM Files
            WHERE Status = $active
        ),
        pkg AS (
            SELECT Parent,
                   COUNT(*)                   AS FileCount,
                   COALESCE(SUM(FileSize), 0) AS TotalSize,
                   COUNT(DISTINCT FileHash)   AS HashedFileCount
            FROM f
            GROUP BY Parent
        ),
        hashed AS (
            SELECT FileHash, FileSize, Parent FROM f WHERE FileHash IS NOT NULL
        ),
        crossDup AS (
            SELECT FileHash
            FROM hashed
            GROUP BY FileHash
            HAVING COUNT(DISTINCT Parent) > 1
        ),
        hit AS (
            SELECT DISTINCT FileHash, Parent, FileSize
            FROM hashed
            WHERE FileHash IN (SELECT FileHash FROM crossDup)
        )
        """;

    /// <summary>分析期间用到的两张临时表的名字。带前缀避免和别的东西撞名。</summary>
    private const string PackageTempTable = "wsc_pair_pkg";

    private const string HitTempTable = "wsc_pair_hit";

    /// <summary>
    /// 算出所有【有重复关系】的音效包对，以及涉及到的音效包。
    ///
    /// ============================================================
    /// 【为什么两条查询要共用一次前缀计算】
    /// ============================================================
    /// 包对视图和包视图的聚合前缀完全一样，只有最后的 GROUP BY 不同。
    /// 实测（真实库，537,937 行）：
    ///
    ///   各查各的（前缀算两遍） : 8.7 秒
    ///   前缀只算一遍（临时表） : 4.7 秒
    ///
    /// 差的那 4 秒纯粹是白算的。所以这里在【同一个连接】上把前缀物化成两张
    /// 临时表，再分别跑两个便宜的聚合。
    ///
    /// ⚠️ 临时表是【按连接】存在的，而 Microsoft.Data.Sqlite 默认开启连接池 ——
    /// 连接 Dispose 之后底层句柄会带着临时表回到池里。
    /// 所以本方法结束时【必须】显式 DROP，否则下一次从池里拿到这个连接的
    /// 命令会看到「表已存在」而报错。创建前也先 DROP IF EXISTS 兜一层。
    ///
    /// 临时表只活在临时文件里，不会在数据库文件上留下任何东西。
    /// </summary>
    /// <param name="limit">最多返回多少对，会被夹到 1..<see cref="MaxPackagePairs"/>。</param>
    private const string FilesDerivedTempTable = "wsc_pair_f";

    public PackagePairAnalysis LoadPackagePairAnalysis(int limit = MaxPackagePairs)
    {
        var normalizedLimit = Math.Clamp(limit, 1, MaxPackagePairs);

        using var connection = OpenConnection();

        try
        {
            DropPackageTempTables(connection);

            // 单次扫描 Files 派生 pkg 与 hit，并给 hit(FileHash, Parent) 建临时索引以加速自连接（零正式库结构变更）。
            ExecuteNonQuery(
                connection,
                $"""
                CREATE TEMP TABLE {FilesDerivedTempTable} AS
                SELECT FileHash,
                       FileSize,
                       {PackagePathExpression} AS Parent
                FROM Files
                WHERE Status = $active;
                """,
                ("$active", FileStatuses.Active));

            ExecuteNonQuery(
                connection,
                $"""
                CREATE TEMP TABLE {PackageTempTable} AS
                SELECT Parent,
                       COUNT(*)                   AS FileCount,
                       COALESCE(SUM(FileSize), 0) AS TotalSize,
                       COUNT(DISTINCT FileHash)   AS HashedFileCount
                FROM {FilesDerivedTempTable}
                GROUP BY Parent;
                CREATE INDEX temp.IX_{PackageTempTable}_Parent ON {PackageTempTable}(Parent);
                """);

            ExecuteNonQuery(
                connection,
                $"""
                CREATE TEMP TABLE {HitTempTable} AS
                WITH hashed AS (
                    SELECT FileHash, FileSize, Parent FROM {FilesDerivedTempTable} WHERE FileHash IS NOT NULL
                ),
                crossDup AS (
                    SELECT FileHash
                    FROM hashed
                    GROUP BY FileHash
                    HAVING COUNT(DISTINCT Parent) > 1
                )
                SELECT DISTINCT FileHash, Parent, FileSize
                FROM hashed
                WHERE FileHash IN (SELECT FileHash FROM crossDup);
                CREATE INDEX temp.IX_{HitTempTable}_Hash_Parent ON {HitTempTable}(FileHash, Parent);
                """);

            ExecuteNonQuery(connection, $"DROP TABLE IF EXISTS {FilesDerivedTempTable};");

            var pairs = ReadSoundPackagePairs(connection, normalizedLimit);
            var truncated = pairs.Count > normalizedLimit;
            if (truncated)
            {
                pairs.RemoveAt(pairs.Count - 1);
            }

            var packages = ReadSoundPackageSummaries(connection, normalizedLimit, out var packagesTruncated);

            return new PackagePairAnalysis(pairs, packages, truncated || packagesTruncated);
        }
        finally
        {
            DropPackageTempTables(connection);
        }
    }

    private static void DropPackageTempTables(SqliteConnection connection) =>
        ExecuteNonQuery(
            connection,
            $"DROP TABLE IF EXISTS {FilesDerivedTempTable}; DROP TABLE IF EXISTS {PackageTempTable}; DROP TABLE IF EXISTS {HitTempTable};");

    private List<SoundPackagePair> ReadSoundPackagePairs(SqliteConnection connection, int limit)
    {
        using var command = connection.CreateCommand();

        // 多取一行用来判断「是不是被截断了」，取回来之后再看要不要丢掉
        command.CommandText = $"""
            SELECT p.PackagePathA, p.PackagePathB, p.SharedFileCount, p.SharedBytes,
                   pa.FileCount, pa.TotalSize, pa.HashedFileCount,
                   pb.FileCount, pb.TotalSize, pb.HashedFileCount
            FROM (
                SELECT a.Parent AS PackagePathA,
                       b.Parent AS PackagePathB,
                       COUNT(*)                    AS SharedFileCount,
                       COALESCE(SUM(a.FileSize),0) AS SharedBytes
                FROM {HitTempTable} a
                JOIN {HitTempTable} b ON b.FileHash = a.FileHash AND a.Parent < b.Parent
                GROUP BY a.Parent, b.Parent
            ) p
            JOIN {PackageTempTable} pa ON pa.Parent = p.PackagePathA
            JOIN {PackageTempTable} pb ON pb.Parent = p.PackagePathB
            ORDER BY p.SharedFileCount DESC, p.PackagePathA, p.PackagePathB
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);

        using var reader = command.ExecuteReader();
        var result = new List<SoundPackagePair>();

        while (reader.Read())
        {
            result.Add(new SoundPackagePair(
                PackagePathA: reader.GetString(0),
                PackagePathB: reader.GetString(1),
                SharedFileCount: (int)reader.GetInt64(2),
                SharedBytes: reader.GetInt64(3),
                FileCountA: (int)reader.GetInt64(4),
                TotalSizeA: reader.GetInt64(5),
                HashedFileCountA: (int)reader.GetInt64(6),
                FileCountB: (int)reader.GetInt64(7),
                TotalSizeB: reader.GetInt64(8),
                HashedFileCountB: (int)reader.GetInt64(9)));
        }

        return result;
    }

    private List<SoundPackageDuplicateSummary> ReadSoundPackageSummaries(
        SqliteConnection connection,
        int limit,
        out bool truncated)
    {
        using var command = connection.CreateCommand();

        // 对手数必须由 SQL 数，不能在 .NET 里把每一对的重复数加起来 ——
        // 一个 Hash 可能同时出现在三个包里，加两次就重复计数了。
        command.CommandText = $"""
            WITH edges AS (
                SELECT DISTINCT a.Parent AS Parent, b.Parent AS Partner
                FROM {HitTempTable} a
                JOIN {HitTempTable} b ON b.FileHash = a.FileHash AND a.Parent < b.Parent
            ),
            both AS (
                SELECT Parent, Partner FROM edges
                UNION
                SELECT Partner, Parent FROM edges
            ),
            degree AS (
                SELECT Parent, COUNT(*) AS PartnerCount FROM both GROUP BY Parent
            )
            SELECT h.Parent,
                   COUNT(*)                 AS DuplicateFileCount,
                   pk.FileCount,
                   pk.TotalSize,
                   COALESCE(d.PartnerCount, 0) AS PartnerCount
            FROM {HitTempTable} h
            JOIN {PackageTempTable} pk ON pk.Parent = h.Parent
            LEFT JOIN degree d ON d.Parent = h.Parent
            GROUP BY h.Parent
            ORDER BY PartnerCount DESC, DuplicateFileCount DESC, h.Parent
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);

        using var reader = command.ExecuteReader();
        var result = new List<SoundPackageDuplicateSummary>();

        while (reader.Read())
        {
            result.Add(new SoundPackageDuplicateSummary(
                PackagePath: reader.GetString(0),
                PartnerCount: (int)reader.GetInt64(4),
                DuplicateFileCount: (int)reader.GetInt64(1),
                FileCount: (int)reader.GetInt64(2),
                TotalSize: reader.GetInt64(3)));
        }

        truncated = result.Count > limit;
        if (truncated)
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    /// <summary>
    /// 两个音效包的完整对照：两侧包信息 + 逐行配对明细。
    ///
    /// ============================================================
    /// 【配对依据只有 FileHash】
    /// ============================================================
    /// 内容相同不代表名字相同（`Impact_01.wav` 和 `冲击01.wav` 可以逐字节一样）。
    /// 按文件名配对会同时犯两个方向的错：漏掉真正重复的，
    /// 又把只是重名的不同文件凑成一对。
    ///
    /// ⚠️ 本方法【只读】。返回的每一行都不是删除指令 ——
    /// 用户删的是【整个音效包文件夹】，永远不是这里的某一个文件。
    /// </summary>
    /// <param name="packagePathA">A 包路径。</param>
    /// <param name="packagePathB">B 包路径。</param>
    /// <param name="limit">明细最多返回多少行。</param>
    public PackageComparison GetPackageComparison(
        string packagePathA,
        string packagePathB,
        int limit = MaxPackageComparisonRows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        var normalizedLimit = Math.Clamp(limit, 1, MaxPackageComparisonRows);

        // ⚠️ 这里必须用 Normalize 而不是 NormalizeDirectoryPrefix。
        // 包路径是由 PackagePathExpression 算出来的，它把文件名【和它前面那个
        // 分隔符】一起去掉，所以结果【不带】结尾反斜杠（H:\AMB\Rain）。
        // 用 NormalizeDirectoryPrefix 会补出一个结尾反斜杠，
        // 于是 SQL 里 substr(...) = $prefix 永远匹配不上 —— 结果是
        // 界面上一对包都打不开，而且不报错。这个坑已经踩过一次。
        var pathA = PathHelper.Normalize(packagePathA);
        var pathB = PathHelper.Normalize(packagePathB);

        using var connection = OpenConnection();

        var profileA = ReadPackageProfile(connection, pathA);
        var profileB = ReadPackageProfile(connection, pathB);
        var totalShared = CountSharedHashes(connection, pathA, pathB);
        var pairs = ReadDuplicateFilePairs(connection, pathA, pathB, normalizedLimit + 1);

        var truncated = pairs.Count > normalizedLimit;
        if (truncated)
        {
            pairs.RemoveAt(pairs.Count - 1);
        }

        return new PackageComparison(profileA, profileB, pairs, totalShared, truncated);
    }

    /// <summary>
    /// 完整差异时，每一侧最多读多少个文件。
    ///
    /// 真实库里最大的一个包约 3,000 个音频，离上限很远。
    /// 设上限是为了防止病态数据（例如把整个磁盘当一个包）把内存吃光；
    /// 触到上限时结果会标记 <see cref="FolderComparison.Truncated"/>，
    /// 界面必须如实说出来，不能让用户以为「就这么多」。
    /// </summary>
    public const int MaxDiffFilesPerSide = 20_000;

    /// <summary>
    /// 两个音效包的【完整差异】—— 相同 / A 独有 / B 独有 / 内容冲突。
    ///
    /// ============================================================
    /// 【它和 GetPackageComparison 的区别】
    /// ============================================================
    /// 那个方法只取「两边共有重复」的那一部分，用来做「重复清理」。
    /// 本方法把两个包【摊开来逐条比】，包括只在一边出现的文件 ——
    /// 因为「谁包含谁」这个问题，只有看全了两边的文件才回答得了。
    ///
    /// ⚠️ 纯只读，而且【不扫磁盘】：两侧的文件清单全部来自数据库。
    /// 分类规则只有一份实现，在 <see cref="FolderComparison.Build"/>。
    /// </summary>
    /// <param name="packagePathA">A 包路径。</param>
    /// <param name="packagePathB">B 包路径。</param>
    /// <param name="limit">每侧最多读多少个文件。</param>
    public FolderComparison GetFolderComparison(
        string packagePathA,
        string packagePathB,
        int limit = MaxDiffFilesPerSide)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        var normalizedLimit = Math.Clamp(limit, 1, MaxDiffFilesPerSide);

        // 和 GetPackageComparison 同理：包路径不带结尾反斜杠，
        // 必须用 Normalize 而不是 NormalizeDirectoryPrefix。
        var pathA = PathHelper.Normalize(packagePathA);
        var pathB = PathHelper.Normalize(packagePathB);

        using var connection = OpenConnection();

        var profileA = ReadPackageProfile(connection, pathA);
        var profileB = ReadPackageProfile(connection, pathB);

        var filesA = ReadPackageFiles(connection, pathA, normalizedLimit + 1);
        var filesB = ReadPackageFiles(connection, pathB, normalizedLimit + 1);

        var truncated = filesA.Count > normalizedLimit || filesB.Count > normalizedLimit;

        if (filesA.Count > normalizedLimit)
        {
            filesA.RemoveAt(filesA.Count - 1);
        }

        if (filesB.Count > normalizedLimit)
        {
            filesB.RemoveAt(filesB.Count - 1);
        }

        return FolderComparison.Build(profileA, profileB, filesA, filesB, truncated);
    }

    /// <summary>
    /// 批量预加载一组音效包的文件与档案信息（单次线性扫描 Files，避免 O(包数 × 全库行数) 重复扫描）。
    /// </summary>
    internal Dictionary<string, (SoundPackageProfile Profile, List<FileSideInfo> Files, bool Truncated)> LoadPackageFilesBatch(
        IReadOnlyCollection<string> packagePaths,
        int maxFilesPerPackage = MaxDiffFilesPerSide)
    {
        var result = new Dictionary<string, (SoundPackageProfile, List<FileSideInfo>, bool)>(StringComparer.OrdinalIgnoreCase);
        if (packagePaths.Count == 0)
        {
            return result;
        }

        var normalizedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in packagePaths)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                normalizedTargets.Add(PathHelper.Normalize(raw));
            }
        }

        if (normalizedTargets.Count == 0)
        {
            return result;
        }

        var normalizedLimit = Math.Clamp(maxFilesPerPackage, 1, MaxDiffFilesPerSide);
        var buckets = new Dictionary<string, (int Count, long Size, HashSet<string> Hashes, Dictionary<string, (int Count, long Size)> Formats, List<FileSideInfo> Files, bool Truncated)>(StringComparer.OrdinalIgnoreCase);

        using (var connection = OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT Filename, FullPath, FileSize, FileHash,
                       Duration, SampleRate, BitDepth, Channels, Format, Bitrate,
                       {PackagePathExpression} AS Parent
                FROM Files
                WHERE Status = $active;
                """;
            command.Parameters.AddWithValue("$active", FileStatuses.Active);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var parent = reader.GetString(10);
                if (!normalizedTargets.Contains(parent))
                {
                    continue;
                }

                if (!buckets.TryGetValue(parent, out var bucket))
                {
                    bucket = (0, 0L, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, (int Count, long Size)>(StringComparer.OrdinalIgnoreCase), [], false);
                }

                var filename = reader.GetString(0);
                var fullPath = reader.GetString(1);
                var fileSize = reader.GetInt64(2);
                var fileHash = reader.IsDBNull(3) ? null : reader.GetString(3);
                var attrs = ReadAudioAttributes(reader, 4);

                bucket.Count++;
                bucket.Size += fileSize;
                if (fileHash is not null)
                {
                    bucket.Hashes.Add(fileHash);
                }

                if (!string.IsNullOrWhiteSpace(attrs.Format))
                {
                    var prev = bucket.Formats.TryGetValue(attrs.Format, out var fc) ? fc : (Count: 0, Size: 0L);
                    bucket.Formats[attrs.Format] = (prev.Count + 1, prev.Size + fileSize);
                }

                if (bucket.Files.Count < normalizedLimit)
                {
                    var prefixLength = parent.Length + 1;
                    var rel = fullPath.Length > prefixLength ? fullPath[prefixLength..] : filename;
                    bucket.Files.Add(new FileSideInfo(rel, fullPath, filename, fileSize, fileHash, attrs));
                }
                else
                {
                    bucket.Truncated = true;
                }

                buckets[parent] = bucket;
            }
        }

        foreach (var path in normalizedTargets)
        {
            if (buckets.TryGetValue(path, out var b))
            {
                var fmtList = b.Formats
                    .OrderByDescending(kv => kv.Value.Count)
                    .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => new PackageFormatCount(kv.Key, kv.Value.Count, kv.Value.Size))
                    .ToList();
                var profile = new SoundPackageProfile(
                    path,
                    PathHelper.LastSegment(path),
                    b.Count,
                    b.Size,
                    b.Hashes.Count,
                    new PackageFormatSummary(fmtList));
                result[path] = (profile, b.Files, b.Truncated);
            }
            else
            {
                var empty = new SoundPackageProfile(path, PathHelper.LastSegment(path), 0, 0, 0, PackageFormatSummary.Empty);
                result[path] = (empty, [], false);
            }
        }

        return result;
    }

    /// <summary>数据库健康状态快照（供设置与平台状态窗口显示）。</summary>
    public DatabaseHealthSnapshot GetHealthSnapshot()
    {
        long sizeBytes = 0;
        try
        {
            if (File.Exists(DatabaseFilePath))
            {
                sizeBytes = new FileInfo(DatabaseFilePath).Length;
            }
        }
        catch
        {
            // 文件不可读时如实显示 0
        }

        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();

        cmd.CommandText = "PRAGMA journal_mode;";
        var mode = cmd.ExecuteScalar() as string ?? "unknown";

        cmd.CommandText = "SELECT COUNT(*) FROM Libraries;";
        var libraries = Convert.ToInt64(cmd.ExecuteScalar()!);

        cmd.CommandText = "SELECT COUNT(*), COUNT(FileHash) FROM Files;";
        long totalFiles = 0;
        long hashedFiles = 0;
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                totalFiles = r.GetInt64(0);
                hashedFiles = r.GetInt64(1);
            }
        }

        return new DatabaseHealthSnapshot(DatabaseFilePath, sizeBytes, mode, libraries, totalFiles, hashedFiles);
    }

    /// <summary>执行 SQLite VACUUM 整理碎片（耗时操作，调用方应持有 OperationGate）。</summary>
    public void Vacuum()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "VACUUM;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 读一个包里全部 ACTIVE 文件，并算出【相对包根目录】的路径。
    ///
    /// 相对路径在 .NET 里算而不是在 SQL 里算，是因为 SQL 里要再写一遍
    /// 前缀表达式，而那个表达式一旦和 <see cref="PackagePathExpression"/>
    /// 不一致就会【静默】算错 —— 算错的后果是合并时把文件复制到错误的目录。
    /// 按长度切前缀只需要长度对得上，大小写不同也不影响。
    /// </summary>
    private static List<FileSideInfo> ReadPackageFiles(
        SqliteConnection connection,
        string packagePath,
        int limit)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Filename, FullPath, FileSize, FileHash,
                   Duration, SampleRate, BitDepth, Channels, Format, Bitrate
            FROM Files
            WHERE Status = $active
              AND {PackagePathExpression} = $packagePath COLLATE NOCASE
            ORDER BY FullPath
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$packagePath", packagePath);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var result = new List<FileSideInfo>();

        // 「包路径 + 一个分隔符」的长度：切掉它剩下的就是相对路径。
        var prefixLength = packagePath.Length + 1;

        while (reader.Read())
        {
            var filename = reader.GetString(0);
            var fullPath = reader.GetString(1);

            var relativePath = fullPath.Length > prefixLength
                ? fullPath[prefixLength..]
                : filename;

            result.Add(new FileSideInfo(
                RelativePath: relativePath,
                FullPath: fullPath,
                Filename: filename,
                FileSize: reader.GetInt64(2),
                FileHash: reader.IsDBNull(3) ? null : reader.GetString(3),
                Attributes: ReadAudioAttributes(reader, 4)));
        }

        return result;
    }

    /// <summary>
    /// 读一个包里全部 ACTIVE 文件的原始行（供合并前重校验用）。
    ///
    /// 和 <see cref="ReadPackageFiles"/> 是同一份 SQL ——
    /// 合并执行时必须拿【当下】的数据库状态再核一遍，
    /// 不能拿用户点「开始合并」时的那份快照去动文件。
    /// </summary>
    internal List<FileSideInfo> ReadPackageFilesForMerge(string packagePath, int limit = MaxDiffFilesPerSide)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);

        using var connection = OpenConnection();

        return ReadPackageFiles(connection, PathHelper.Normalize(packagePath), limit);
    }

    /// <summary>
    /// 查一个路径属于哪个音频库（合并后要把新文件登记进去）。
    ///
    /// 取【最长的】那个匹配根目录：库可以嵌套注册（H:\SFX 和 H:\SFX\Boom），
    /// 这时候文件属于更具体的那个库。
    /// 返回 null 表示这个路径不在任何已注册的库下面 ——
    /// 那种情况下【不登记】，由调用方如实告诉用户。
    /// </summary>
    public LibraryModel? FindLibraryContaining(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        LibraryModel? best = null;

        foreach (var library in GetLibraries())
        {
            if (!PathHelper.IsSameOrDescendantOf(path, library.RootPath))
            {
                continue;
            }

            if (best is null || library.RootPath.Length > best.RootPath.Length)
            {
                best = library;
            }
        }

        return best;
    }

    /// <summary>
    /// 数两个包里共有多少个【不同的 Hash】（= 重复音频数）。
    ///
    /// 用 COUNT(DISTINCT a.FileHash) 而不是 COUNT(*)：
    /// 一个包里同一个 Hash 可能有两份，那样 COUNT(*) 会把它算两次。
    /// 「重复音频数」问的是【有几种内容重复】，不是【有几个文件行】。
    /// </summary>
    private static int CountSharedHashes(SqliteConnection connection, string pathA, string pathB)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(DISTINCT a.FileHash)
            FROM Files a
            JOIN Files b ON b.FileHash = a.FileHash
            WHERE a.Status = $active
              AND b.Status = $active
              AND a.FileHash IS NOT NULL
              AND {PackagePathExpressionFor("a")} = $pathA COLLATE NOCASE
              AND {PackagePathExpressionFor("b")} = $pathB COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$pathA", pathA);
        command.Parameters.AddWithValue("$pathB", pathB);

        return (int)(long)command.ExecuteScalar()!;
    }

    /// <summary>读一个包的概况：文件数、总大小、算过 Hash 的数量、格式构成。</summary>
    private static SoundPackageProfile ReadPackageProfile(SqliteConnection connection, string packagePath)
    {
        int fileCount;
        long totalSize;
        int hashedFileCount;

        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT COUNT(*),
                       COALESCE(SUM(FileSize), 0),
                       COUNT(DISTINCT FileHash)
                FROM Files
                WHERE Status = $active
                  AND {PackagePathExpression} = $packagePath COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$active", FileStatuses.Active);
            command.Parameters.AddWithValue("$packagePath", packagePath);

            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                fileCount = 0;
                totalSize = 0;
                hashedFileCount = 0;
            }
            else
            {
                fileCount = (int)reader.GetInt64(0);
                totalSize = reader.GetInt64(1);
                hashedFileCount = (int)reader.GetInt64(2);
            }
        }

        var formats = new List<PackageFormatCount>();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT Extension, COUNT(*), COALESCE(SUM(FileSize), 0)
                FROM Files
                WHERE Status = $active
                  AND {PackagePathExpression} = $packagePath COLLATE NOCASE
                GROUP BY Extension
                ORDER BY COUNT(*) DESC, Extension;
                """;
            command.Parameters.AddWithValue("$active", FileStatuses.Active);
            command.Parameters.AddWithValue("$packagePath", packagePath);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                formats.Add(new PackageFormatCount(
                    Extension: reader.GetString(0),
                    FileCount: (int)reader.GetInt64(1),
                    TotalSize: reader.GetInt64(2)));
            }
        }

        return new SoundPackageProfile(
            PackagePath: packagePath,
            Name: PathHelper.LastSegment(packagePath),
            FileCount: fileCount,
            TotalSize: totalSize,
            HashedFileCount: hashedFileCount,
            Formats: new PackageFormatSummary(formats));
    }

    private static List<DuplicateFilePair> ReadDuplicateFilePairs(
        SqliteConnection connection,
        string pathA,
        string pathB,
        int limit)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.FileHash,
                   a.Filename, a.FullPath, a.FileSize,
                   a.Duration, a.SampleRate, a.BitDepth, a.Channels, a.Format, a.Bitrate,
                   b.Filename, b.FullPath,
                   b.Duration, b.SampleRate, b.BitDepth, b.Channels, b.Format, b.Bitrate
            FROM Files a
            JOIN Files b ON b.FileHash = a.FileHash
            WHERE a.Status = $active
              AND b.Status = $active
              AND a.FileHash IS NOT NULL
              AND {PackagePathExpressionFor("a")} = $pathA COLLATE NOCASE
              AND {PackagePathExpressionFor("b")} = $pathB COLLATE NOCASE
            ORDER BY a.Filename, a.FullPath, b.Filename, b.FullPath
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$active", FileStatuses.Active);
        command.Parameters.AddWithValue("$pathA", pathA);
        command.Parameters.AddWithValue("$pathB", pathB);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var result = new List<DuplicateFilePair>();

        while (reader.Read())
        {
            result.Add(new DuplicateFilePair(
                FileHash: reader.GetString(0),
                FilenameInA: reader.GetString(1),
                PathInA: reader.GetString(2),
                FileSize: reader.GetInt64(3),
                AttributesInA: ReadAudioAttributes(reader, 4),
                FilenameInB: reader.GetString(10),
                PathInB: reader.GetString(11),
                AttributesInB: ReadAudioAttributes(reader, 12)));
        }

        return result;
    }

    /// <summary>从 reader 的指定偏移处读六个 metadata 字段。</summary>
    private static AudioAttributes ReadAudioAttributes(SqliteDataReader reader, int offset) => new(
        Duration: reader.IsDBNull(offset) ? null : reader.GetDouble(offset),
        SampleRate: reader.IsDBNull(offset + 1) ? null : reader.GetInt32(offset + 1),
        BitDepth: reader.IsDBNull(offset + 2) ? null : reader.GetInt32(offset + 2),
        Channels: reader.IsDBNull(offset + 3) ? null : reader.GetInt32(offset + 3),
        Format: reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
        Bitrate: reader.IsDBNull(offset + 5) ? null : reader.GetInt32(offset + 5));

    /// <summary>在已有连接上执行一条（或几条）语句，可带参数。</summary>
    private static void ExecuteNonQuery(
        SqliteConnection connection,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            AddNullableParameter(command, name, value);
        }

        command.ExecuteNonQuery();
    }

    // ================================================================
    // Platform 接入：FileAssetMap 身份映射
    // ================================================================
    //
    // ⚠️ 这一组方法是【生态接入专用】的，不参与 Cleaner 的任何既有业务逻辑。
    //    它们只读写 FileAssetMap 这一张表，绝不碰 Files / Libraries / Operations。
    //
    // ⚠️ 为什么放在 DatabaseService 里，而不是让接入层自己 OpenConnection：
    //    CreateCommand() 会自动复用 BeginBatch 的事务，53.7 万行的批量迁移
    //    因此能在一个事务里跑完，而不是每行一次 fsync（差几个数量级）。
    //    自己去开连接就等于绕过了这个优化，而且不会报错。

    /// <summary>已建立 Platform 身份映射的文件记录数。</summary>
    public long CountAssetMappings()
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT COUNT(*) FROM FileAssetMap;";
        return Convert.ToInt64(scope.Command.ExecuteScalar()!);
    }

    /// <summary>取某个文件记录的 Platform AssetId；没有映射时返回 null。</summary>
    public string? TryGetAssetId(long fileId)
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT asset_id FROM FileAssetMap WHERE file_id = $fileId;";
        scope.Command.Parameters.AddWithValue("$fileId", fileId);
        return scope.Command.ExecuteScalar() as string;
    }

    /// <summary>按 Platform AssetId 反查 Cleaner 文件记录 Id；没有映射时返回 null。</summary>
    public long? TryGetFileIdByAssetId(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
        {
            return null;
        }

        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT file_id FROM FileAssetMap WHERE asset_id = $assetId;";
        scope.Command.Parameters.AddWithValue("$assetId", assetId.Trim());

        var value = scope.Command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    /// <summary>
    /// 按 Id 顺序读一批 Files 记录，用于建立身份映射。
    ///
    /// ⚠️ 刻意【不】去查「哪些 file_id 还没有映射」：
    ///    那个查询（LEFT JOIN ... IS NULL 或 NOT IN 子查询）在 53.7 万行上
    ///    每批都要重算一次，而且随着映射表变大越来越慢。
    ///    改为「按主键顺序推进 + 写入用 INSERT OR IGNORE」——
    ///    顺序扫主键是 SQLite 最擅长的操作，幂等由唯一约束兜底，
    ///    于是中断后重跑天然安全，不需要记录任何游标。
    /// </summary>
    /// <param name="afterFileId">只取 Id 大于它的记录（上一批的最大 Id）。</param>
    /// <param name="limit">本批最多取多少行。</param>
    public IReadOnlyList<(long FileId, string? FileHash)> GetFilesForAssetMapping(long afterFileId, int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        using var scope = CreateCommand();
        scope.Command.CommandText = """
            SELECT Id, FileHash
            FROM Files
            WHERE Id > $afterId
            ORDER BY Id
            LIMIT $limit;
            """;
        scope.Command.Parameters.AddWithValue("$afterId", afterFileId);
        scope.Command.Parameters.AddWithValue("$limit", limit);

        var rows = new List<(long, string?)>();
        using var reader = scope.Command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>
    /// 写入一条身份映射。
    ///
    /// ⚠️ 用 <c>INSERT OR IGNORE</c>：已存在的映射【绝不覆盖】。
    ///    这是「Asset ID 一次生成、永不改写」这条宪法要求在代码里的落点 ——
    ///    重复执行迁移不会把身份改掉。
    /// </summary>
    /// <returns>true = 本次新插入；false = 该 file_id 已有映射（或 asset_id 撞车）。</returns>
    public bool InsertAssetMapping(long fileId, string assetId, string? contentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);

        using var scope = CreateCommand();
        scope.Command.CommandText = """
            INSERT OR IGNORE INTO FileAssetMap (file_id, asset_id, content_id, mapped_at)
            VALUES ($fileId, $assetId, $contentId, $mappedAt);
            """;
        scope.Command.Parameters.AddWithValue("$fileId", fileId);
        scope.Command.Parameters.AddWithValue("$assetId", assetId);
        scope.Command.Parameters.AddWithValue("$contentId", (object?)contentId ?? DBNull.Value);
        scope.Command.Parameters.AddWithValue(
            "$mappedAt", SqliteTime.ToDb(SqliteTime.TruncateToMilliseconds(DateTime.Now)));

        return scope.Command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 回填内容身份（哈希算完之后）。没有对应映射时返回 false。
    /// </summary>
    public bool SetAssetContentId(long fileId, string? contentId)
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "UPDATE FileAssetMap SET content_id = $contentId WHERE file_id = $fileId;";
        scope.Command.Parameters.AddWithValue("$contentId", (object?)contentId ?? DBNull.Value);
        scope.Command.Parameters.AddWithValue("$fileId", fileId);

        return scope.Command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 取某个文件记录在 Platform 上的资产 ID。
    ///
    /// ⚠️ 返回 null 是【正常状态】，不是错误：它表示「这个文件还没在 Platform
    ///    上创建过资产」。绝大多数文件永远不会变化，也就不需要 Platform 资产。
    /// </summary>
    public string? TryGetPlatformAssetId(long fileId)
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT platform_asset_id FROM FileAssetMap WHERE file_id = $fileId;";
        scope.Command.Parameters.AddWithValue("$fileId", fileId);
        return scope.Command.ExecuteScalar() as string;
    }

    /// <summary>
    /// 回填 Platform 资产 ID（CreateAsset 成功之后）。
    ///
    /// ============================================================
    /// 【为什么是 UPSERT，而不是原来那条 UPDATE】
    /// ============================================================
    /// 上一版的实现是一条纯 <c>UPDATE</c>，注释写着「只更新 platform_asset_id」。
    /// 那条语句在「这一行还不存在」的时候更新 0 行、返回 false，
    /// 而它唯一的调用方忽略了返回值 —— 于是：
    ///
    ///   Platform 上资产已经建好了（一个真实的 UUIDv7 已经存在）
    ///   → 本地一行都没写进去
    ///   → 下一次上报同一个文件时又查不到绑定 → 又 CreateAsset 一次
    ///   → **Platform 上同一个文件出现了好几个资产**
    ///
    /// 这不是「少了一个字段」，而是身份在两边分裂。所以这里必须是 UPSERT：
    /// 没有行就【建行】，有行就【只改 platform_asset_id】，绝不碰 asset_id
    /// （后者是 Cleaner 的本地稳定身份，与 Platform 是否在线无关）。
    ///
    /// ============================================================
    /// 【绝不覆盖一个已经对外公布过的身份】
    /// ============================================================
    /// <c>platform_asset_id</c> 一旦写过，就意味着「Platform 那边确实有这么一个资产」。
    /// 拿另一个 ID 去覆盖它，等于把一个已有资产从本地账本上抹掉 ——
    /// 那个资产之后再也找不到对应的本地文件，标签 / 收藏 / 版本全部变成孤儿。
    ///
    /// 所以 DO UPDATE 带了一个 WHERE：
    ///   · 原来是 NULL（还没绑定）→ 写入；
    ///   · 原来就是这个值（重复调用）→ 写同一个值，幂等成功；
    ///   · 原来是【另一个值】→ 一行都不改，返回 false，由调用方决定怎么办。
    ///
    /// <paramref name="replaceExisting"/> 是给「Platform 侧数据库被重建、
    /// 旧 ID 已经彻底失效」这种人祸准备的手动修复入口，默认关闭。
    /// </summary>
    /// <param name="fileId">Files.Id。</param>
    /// <param name="localAssetId">本地稳定身份；仅在需要新建映射行时用到。</param>
    /// <param name="platformAssetId">Platform 返回的 AssetId。</param>
    /// <param name="replaceExisting">true = 允许覆盖一个不同的既有绑定（仅限手动修复）。</param>
    /// <returns>true = 写完之后库里的值就是 <paramref name="platformAssetId"/>。</returns>
    public bool SetPlatformAssetId(
        long fileId,
        string localAssetId,
        string platformAssetId,
        bool replaceExisting = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAssetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformAssetId);

        if (fileId <= 0)
        {
            return false;
        }

        using var scope = CreateCommand();
        scope.Command.CommandText = """
            INSERT INTO FileAssetMap (file_id, asset_id, platform_asset_id, content_id, mapped_at)
            VALUES ($fileId, $localAssetId, $platformAssetId, NULL, $mappedAt)
            ON CONFLICT (file_id) DO UPDATE SET
                platform_asset_id = excluded.platform_asset_id
            WHERE $replaceExisting = 1
               OR FileAssetMap.platform_asset_id IS NULL
               OR FileAssetMap.platform_asset_id = excluded.platform_asset_id;
            """;
        scope.Command.Parameters.AddWithValue("$fileId", fileId);
        scope.Command.Parameters.AddWithValue("$localAssetId", localAssetId);
        scope.Command.Parameters.AddWithValue("$platformAssetId", platformAssetId.Trim());
        scope.Command.Parameters.AddWithValue("$mappedAt", SqliteTime.ToDb(DateTime.Now));
        scope.Command.Parameters.AddWithValue("$replaceExisting", replaceExisting ? 1 : 0);

        return scope.Command.ExecuteNonQuery() > 0;
    }

    /// <summary>按 Platform 资产 ID 反查 Cleaner 文件记录 Id。</summary>
    public long? TryGetFileIdByPlatformAssetId(string platformAssetId)
    {
        if (string.IsNullOrWhiteSpace(platformAssetId))
        {
            return null;
        }

        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT file_id FROM FileAssetMap WHERE platform_asset_id = $assetId;";
        scope.Command.Parameters.AddWithValue("$assetId", platformAssetId.Trim());

        var value = scope.Command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    /// <summary>已经在 Platform 上创建过资产的文件记录数。</summary>
    public long CountPlatformAssetMappings()
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT COUNT(*) FROM FileAssetMap WHERE platform_asset_id IS NOT NULL;";
        return Convert.ToInt64(scope.Command.ExecuteScalar()!);
    }

    /// <summary>
    /// 把身份映射从一条文件记录【转移】到另一条记录（移动 / 重命名专用）。
    ///
    /// ============================================================
    /// 【为什么移动需要它】
    /// ============================================================
    /// Cleaner 的移动会写【两条】记录：目标位置 upsert 一条新的（<c>TargetFileId</c>）、
    /// 旧记录标成 MISSING（<c>SourceFileId</c>，【不删除】）。
    /// 但 Platform 那边，同一个物理文件的 Asset ID 在移动前后必须保持不变
    /// （施工单第四节：「文件移动和重命名不应无故改变 Asset ID」）。
    ///
    /// 而 <c>FileAssetMap.asset_id</c> 是按 <c>file_id</c> 建的唯一索引 ——
    /// 物理文件换了记录 Id，身份就会跟着换。所以必须在这里显式搬一次：
    /// 把源记录的身份行改成挂在目标记录上。
    ///
    /// ============================================================
    /// 【绝不覆盖既有身份】
    /// ============================================================
    /// 目标记录有可能【本来就】有映射 —— <c>UpsertMergedFile</c> 会复用同一路径上
    /// 已存在的旧记录（例如一条早已 DELETED 的行）。那条映射代表的是
    /// 「以前在这个位置上的另一个物理文件」，和本次移动过来的文件不是一回事。
    /// 直接覆盖 = 把两个文件的身份揉成一个，属于不可挽回的错乱。
    /// 所以：目标已有映射时【原样不动、返回 false】，宁可不继承，也不猜。
    /// </summary>
    /// <returns>
    /// true = 确实把一条映射搬过去了；
    /// false = 源没有映射 / 目标已有映射 / 两个 Id 相同或非法。
    /// </returns>
    public bool ReassignAssetMapping(long fromFileId, long toFileId)
    {
        if (fromFileId <= 0 || toFileId <= 0 || fromFileId == toFileId)
        {
            return false;
        }

        using var scope = CreateCommand();
        var command = scope.Command;

        command.CommandText = "SELECT 1 FROM FileAssetMap WHERE file_id = $toFileId LIMIT 1;";
        command.Parameters.AddWithValue("$toFileId", toFileId);
        if (command.ExecuteScalar() is not null)
        {
            return false;
        }

        command.Parameters.Clear();
        command.CommandText = "UPDATE FileAssetMap SET file_id = $toFileId WHERE file_id = $fromFileId;";
        command.Parameters.AddWithValue("$toFileId", toFileId);
        command.Parameters.AddWithValue("$fromFileId", fromFileId);

        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 按 Id 顺序读一批【还没有身份映射】的 Files 记录。
    ///
    /// ============================================================
    /// 【它和 GetFilesForAssetMapping 的分工】
    /// ============================================================
    /// 后者是「首次全量建立映射」用的：不知道谁有谁没有，于是把每一行都读出来，
    /// 靠 <c>INSERT OR IGNORE</c> 把已有的丢掉。它在一次性的迁移里很合适
    /// （顺序扫主键，没有任何随机查找），但【不能每次扫描都跑】——
    /// 那等于每次都把 53.7 万行重新读一遍再原样丢弃。
    ///
    /// 本方法是「补齐」用的：只要还没身份的。判据 <c>NOT EXISTS</c> 走的是
    /// <c>FileAssetMap</c> 的主键（file_id），每行一次索引探测；
    /// 而外层仍然是按 Id 顺序推进，没有排序、没有临时表。
    ///
    /// ⚠️ 唯一的代价是：当「没身份的记录」很稀疏时，一批要扫过很多有身份的行
    ///    才能凑够 <paramref name="limit"/> 条。这是可以接受的 ——
    ///    整轮补齐对 Files 只做一次线性遍历，和「一次全表顺序读」同阶。
    /// </summary>
    /// <param name="libraryId">只处理这个库的记录；null = 全部库。</param>
    /// <param name="afterFileId">只取 Id 大于它的记录（上一批的最大 Id）。</param>
    /// <param name="limit">本批最多取多少行。</param>
    public IReadOnlyList<(long FileId, string? FileHash)> GetFilesMissingAssetMapping(
        long? libraryId,
        long afterFileId,
        int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        using var scope = CreateCommand();

        // 两个变体而不是一个 `($libraryId IS NULL OR ...)`：
        // 后者会让 SQLite 放弃 IX_Files_LibraryId，退化成全表扫。
        scope.Command.CommandText = libraryId is null
            ? """
                SELECT f.Id, f.FileHash
                FROM Files f
                WHERE f.Id > $afterId
                  AND NOT EXISTS (SELECT 1 FROM FileAssetMap m WHERE m.file_id = f.Id)
                ORDER BY f.Id
                LIMIT $limit;
                """
            : """
                SELECT f.Id, f.FileHash
                FROM Files f
                WHERE f.LibraryId = $libraryId
                  AND f.Id > $afterId
                  AND NOT EXISTS (SELECT 1 FROM FileAssetMap m WHERE m.file_id = f.Id)
                ORDER BY f.Id
                LIMIT $limit;
                """;

        if (libraryId is { } id)
        {
            scope.Command.Parameters.AddWithValue("$libraryId", id);
        }

        scope.Command.Parameters.AddWithValue("$afterId", afterFileId);
        scope.Command.Parameters.AddWithValue("$limit", limit);

        var rows = new List<(long, string?)>();
        using var reader = scope.Command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>Files 表当前的最大 Id（迁移循环的终点）。空表返回 0。</summary>
    public long GetMaxFileId()
    {
        using var scope = CreateCommand();
        scope.Command.CommandText = "SELECT COALESCE(MAX(Id), 0) FROM Files;";
        return Convert.ToInt64(scope.Command.ExecuteScalar()!);
    }

    // ================================================================
    // 连接
    // ================================================================

    /// <summary>
    /// 打开一个直连本数据库的连接。调用方负责释放。
    ///
    /// 服务内部的每条命令都是走这个方法拿连接的，所以它是本服务连接串的【唯一来源】。
    ///
    /// 公开出来的用途：
    ///   · 测试需要绕过服务层直接检查底层状态（表结构、sqlite_stat1 等）；
    ///   · 工具需要在收尾时针对【这一个数据库】清理连接池。
    ///     这一点很关键：<c>SqliteConnection.ClearPool</c> 是按连接串分池的，
    ///     必须用完全一样的连接串才能清到同一个池。
    ///     如果自己去拼一个「看起来差不多」的连接串，清的就是另一个池 —— 等于没清，
    ///     而且不会报错，问题会被静默吞掉。
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // 连接级锁等待超时 + journal 模式（null 时 ApplyJournalMode 是空操作）
        ApplyBusyTimeout(connection);
        ApplyJournalMode(connection, _journalMode);

        return connection;
    }

    // ================================================================
    // 内部辅助
    // ================================================================

    /// <summary>
    /// 创建一个命令。
    ///
    /// 没有批次（或调用方位于其他线程）时：新开一个连接，命令执行完由 CommandScope 负责关闭连接。
    /// 当前线程处于批次内时：复用批次的连接和事务，命令执行完不关连接。
    /// </summary>
    private CommandScope CreateCommand()
    {
        lock (_batchLock)
        {
            if (_batchConnection is not null && Environment.CurrentManagedThreadId == _batchThreadId)
            {
                var batchedCommand = _batchConnection.CreateCommand();
                batchedCommand.Transaction = _batchTransaction;
                return new CommandScope(batchedCommand, ownedConnection: null);
            }
        }

        var connection = OpenConnection();
        return new CommandScope(connection.CreateCommand(), connection);
    }

    /// <summary>把可空参数写入命令，null 转成 DBNull。</summary>
    private static void AddNullableParameter(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    /// <summary>
    /// 根据查询条件拼出 WHERE 子句，并把所有值作为 SQL 参数写入命令。
    ///
    /// 注意：拼进 SQL 文本的只有固定的列名和 $ 参数名，
    /// 用户输入的值一律走参数，不存在拼接注入的可能。
    /// </summary>
    private static string BuildFileWhereClause(FileQuery query, SqliteCommand command)
    {
        var conditions = new List<string>();

        if (query.LibraryId is { } libraryId)
        {
            conditions.Add("LibraryId = $qLibraryId");
            command.Parameters.AddWithValue("$qLibraryId", libraryId);
        }

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            conditions.Add("Status = $qStatus");
            command.Parameters.AddWithValue("$qStatus", query.Status);
        }

        if (!string.IsNullOrWhiteSpace(query.Extension))
        {
            conditions.Add("Extension = $qExtension");
            command.Parameters.AddWithValue("$qExtension", query.Extension);
        }

        if (!string.IsNullOrWhiteSpace(query.FilenameContains))
        {
            // 转义 LIKE 的通配符，否则用户搜 "100%" 会变成「以 100 开头」
            conditions.Add(@"Filename LIKE $qFilename ESCAPE '\'");
            command.Parameters.AddWithValue("$qFilename", $"%{EscapeLike(query.FilenameContains)}%");
        }

        return conditions.Count == 0 ? "1 = 1" : string.Join(" AND ", conditions);
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
             .Replace("%", @"\%", StringComparison.Ordinal)
             .Replace("_", @"\_", StringComparison.Ordinal);

    /// <summary>
    /// 把排序枚举映射成列名。
    ///
    /// 用白名单映射而不是直接把字符串拼进 SQL —— 这是排序字段唯一安全的做法。
    /// </summary>
    private static string ResolveSortColumn(FileSortField field) => field switch
    {
        FileSortField.Filename => "Filename",
        FileSortField.FileSize => "FileSize",
        FileSortField.ModifiedTime => "ModifiedTime",
        FileSortField.Status => "Status",
        FileSortField.Extension => "Extension",
        _ => "Id",
    };

    private static LibraryModel ReadLibrary(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        RootPath = reader.GetString(2),
        CreatedTime = SqliteTime.FromDb(reader.GetString(3)),
        UpdatedTime = SqliteTime.FromDb(reader.GetString(4)),
    };

    private static FileModel ReadFile(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        LibraryId = reader.GetInt64(1),
        FullPath = reader.GetString(2),
        Filename = reader.GetString(3),
        Extension = reader.GetString(4),
        FileSize = reader.GetInt64(5),
        ModifiedTime = SqliteTime.FromDb(reader.GetString(6)),
        Duration = reader.IsDBNull(7) ? null : reader.GetDouble(7),
        SampleRate = reader.IsDBNull(8) ? null : reader.GetInt32(8),
        BitDepth = reader.IsDBNull(9) ? null : reader.GetInt32(9),
        Channels = reader.IsDBNull(10) ? null : reader.GetInt32(10),
        Format = reader.IsDBNull(11) ? null : reader.GetString(11),
        Bitrate = reader.IsDBNull(12) ? null : reader.GetInt32(12),
        FileHash = reader.IsDBNull(13) ? null : reader.GetString(13),
        Status = reader.GetString(14),
        CreatedTime = SqliteTime.FromDb(reader.GetString(15)),
        UpdatedTime = SqliteTime.FromDb(reader.GetString(16)),
    };

    /// <summary>
    /// 一条命令的使用范围。负责在命令用完后关闭「自己开的」连接。
    /// </summary>
    private readonly struct CommandScope(SqliteCommand command, SqliteConnection? ownedConnection) : IDisposable
    {
        /// <summary>本次使用的命令。</summary>
        public SqliteCommand Command { get; } = command;

        public void Dispose()
        {
            Command.Dispose();
            ownedConnection?.Dispose();
        }
    }
}

/// <summary>数据库只读健康快照。</summary>
public sealed record DatabaseHealthSnapshot(
    string FilePath,
    long FileSizeBytes,
    string JournalMode,
    long LibraryCount,
    long TotalFileCount,
    long HashedFileCount);
