using Microsoft.Data.Sqlite;

namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 数据库里已经存在的一条文件记录。只取增量判断真正需要的字段，
/// 比整条 <see cref="Models.FileModel"/> 轻得多（后者有 16 个字段）。
/// </summary>
public readonly record struct ExistingFile(long Id, long FileSize, DateTime ModifiedTime, string Status);

/// <summary>
/// 扫描工作区：独占一个 SQLite 连接 + 事务 + 一张临时表，供一次扫描使用。
///
/// ============================================================
/// 【为什么需要这个东西】
/// ============================================================
/// Stage 3 的扫描器有两个会随文件数线性增长的内存结构：
///   1. 把磁盘上所有音频文件的路径存成一个 List&lt;string&gt;；
///   2. 把数据库里已有的全部记录读成一个 Dictionary&lt;string, FileModel&gt;。
/// 在 33 万个文件的规模下，这两样加起来是几百 MB，会直接把程序拖垮。
///
/// 这里把它们都换掉：
///   · 单条记录查询 → 预编译语句（走 LibraryId + FullPath 唯一索引），内存占用与文件数无关；
///   · 「这次扫描见过哪些路径」→ 临时表 _scan_seen。
///     临时表落在磁盘上的临时库（PRAGMA temp_store = FILE），不占托管内存，
///     也【不会写进正式数据库文件】，连接一关就自动消失。
///
/// ============================================================
/// 【事务策略】
/// ============================================================
/// 每累计 <see cref="DefaultCommitBatchSize"/> 次写操作提交一次。
/// 不能每条都提交（SQLite 每条都要刷盘，33 万条会慢到无法接受），
/// 也不能只提交一次（扫描被取消时全部进度都会丢掉）。
///
/// 取消时未提交的那一小批会被回滚，这是刻意的：
/// 宁可丢掉最后不到 1000 条，也不要留下一个「写了一半」的批次。
/// </summary>
public sealed class ScanWorkspace : IDisposable
{
    /// <summary>每累计这么多次写操作提交一次事务。</summary>
    public const int DefaultCommitBatchSize = 1000;

    /// <summary>存放「本次扫描见过的路径」的临时表。带 temp. 前缀，明确它不是正式表。</summary>
    private const string SeenTable = "temp._scan_seen";

    private readonly SqliteConnection _connection;
    private readonly long _libraryId;
    private readonly int _commitBatchSize;

    private SqliteTransaction _transaction;
    private SqliteCommand _findCommand;
    private SqliteCommand _insertCommand;
    private SqliteCommand _updateCommand;
    private SqliteCommand _restoreCommand;
    private SqliteCommand _markSeenCommand;
    private SqliteCommand _assetIdentityCommand;
    private SqliteCommand _clearContentIdCommand;

    private int _pendingWrites;
    private bool _disposed;

    internal ScanWorkspace(
        string connectionString,
        long libraryId,
        int commitBatchSize,
        string? journalMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _libraryId = libraryId;
        _commitBatchSize = commitBatchSize < 1 ? 1 : commitBatchSize;

        _connection = new SqliteConnection(connectionString);
        _connection.Open();

        // 连接级锁等待超时 + journal 模式（传 null 时 ApplyJournalMode 是空操作）
        DatabaseService.ApplyBusyTimeout(_connection);
        DatabaseService.ApplyJournalMode(_connection, journalMode);

        // 临时表必须落在磁盘上的临时库。
        // 如果留在内存里，33 万条路径又会回到「吃内存」的老路上。
        Execute("PRAGMA temp_store = FILE;");

        // 用 DROP + CREATE 而不是 CREATE IF NOT EXISTS：
        // Microsoft.Data.Sqlite 默认开启连接池，池子里还回来的连接可能带着上一次的临时表，
        // 这里必须保证每次都从干净状态开始，否则「见过哪些路径」会被上次的残留污染。
        Execute($"""
            DROP TABLE IF EXISTS {SeenTable};
            CREATE TEMP TABLE _scan_seen (Path TEXT PRIMARY KEY COLLATE NOCASE);
            """);

        _transaction = _connection.BeginTransaction();

        _findCommand = Prepare("""
            SELECT Id, FileSize, ModifiedTime, Status
            FROM Files
            WHERE LibraryId = $libraryId AND FullPath = $fullPath;
            """,
            ("$libraryId", SqliteType.Integer),
            ("$fullPath", SqliteType.Text));

        _insertCommand = Prepare("""
            INSERT INTO Files (
                LibraryId, FullPath, Filename, Extension, FileSize, ModifiedTime,
                Duration, SampleRate, BitDepth, Channels, Format, FileHash,
                Status, CreatedTime, UpdatedTime
            )
            VALUES (
                $libraryId, $fullPath, $filename, $extension, $fileSize, $modifiedTime,
                NULL, NULL, NULL, NULL, NULL, NULL,
                $status, $now, $now
            )
            RETURNING Id;
            """,
            ("$libraryId", SqliteType.Integer),
            ("$fullPath", SqliteType.Text),
            ("$filename", SqliteType.Text),
            ("$extension", SqliteType.Text),
            ("$fileSize", SqliteType.Integer),
            ("$modifiedTime", SqliteType.Text),
            ("$status", SqliteType.Text),
            ("$now", SqliteType.Text));

        // 文件内容变了：更新基础信息，同时把 FileHash 清空。
        // 大小或修改时间一变，旧 Hash 就一定不对了，必须重新算。
        _updateCommand = Prepare("""
            UPDATE Files
            SET Filename = $filename,
                Extension = $extension,
                FileSize = $fileSize,
                ModifiedTime = $modifiedTime,
                Status = $status,
                FileHash = NULL,
                UpdatedTime = $now
            WHERE Id = $id;
            """,
            ("$filename", SqliteType.Text),
            ("$extension", SqliteType.Text),
            ("$fileSize", SqliteType.Integer),
            ("$modifiedTime", SqliteType.Text),
            ("$status", SqliteType.Text),
            ("$now", SqliteType.Text),
            ("$id", SqliteType.Integer));

        _restoreCommand = Prepare("""
            UPDATE Files
            SET Status = $status,
                UpdatedTime = $now
            WHERE Id = $id;
            """,
            ("$status", SqliteType.Text),
            ("$now", SqliteType.Text),
            ("$id", SqliteType.Integer));

        _markSeenCommand = Prepare($"INSERT OR IGNORE INTO {SeenTable} (Path) VALUES ($path);",
            ("$path", SqliteType.Text));

        // 新文件登记之后立刻给它一个稳定身份。
        //
        // ⚠️ 为什么这条语句必须住在【扫描工作区的这个连接和事务】里，而不是
        //    由接入层另开一个连接去写：
        //    扫描期间本工作区一直握着一个写事务，第二个连接来写会直接撞上
        //    「database is locked」；更糟的是那个异常会被当成「扫描出错」，
        //    悄悄把一次正常的扫描变成一次失败的扫描。
        //    放在这里还有一个更重要的好处 —— 文件记录和它的身份在【同一个事务】里，
        //    要么一起落库、要么一起回滚，不会出现「有文件没身份」的半完成状态。
        //
        // ⚠️ INSERT OR IGNORE：同一个文件理论上不会被插两次，但真撞上了也
        //    绝不能改掉一个已经存在的身份（身份一次生成、永不改写）。
        _assetIdentityCommand = Prepare("""
            INSERT OR IGNORE INTO FileAssetMap (file_id, asset_id, content_id, mapped_at)
            VALUES ($fileId, $assetId, NULL, $now);
            """,
            ("$fileId", SqliteType.Integer),
            ("$assetId", SqliteType.Text),
            ("$now", SqliteType.Text));

        // 文件内容变了（大小 / 修改时间都变了）⇒ 旧的内容身份立刻作废。
        //
        // ⚠️ 必须和上面 _updateCommand 里那句「FileHash = NULL」成对出现：
        //    两处说的都是同一件事「这份内容的指纹已经不可信了」。
        //    只清 Files.FileHash 而留着 FileAssetMap.content_id，就会出现
        //    「文件记录说没算过哈希，映射表却指着一个旧的 sha256」——
        //    对账时这两张表会互相打脸，而且没有任何报错。
        //
        // ⚠️ 只动 content_id：asset_id 是实例身份，文件内容换了他还是他。
        _clearContentIdCommand = Prepare(
            "UPDATE FileAssetMap SET content_id = NULL WHERE file_id = $fileId;",
            ("$fileId", SqliteType.Integer));
    }

    /// <summary>本次扫描针对的音频库 Id。</summary>
    public long LibraryId => _libraryId;

    // ================================================================
    // 扫描期间调用的方法
    // ================================================================

    /// <summary>
    /// 记录「磁盘上确实存在这个路径」。
    ///
    /// 必须在读取文件信息【之前】调用：文件可能在枚举之后、读信息之前被删掉，
    /// 那种情况下它仍然算「这次见过」，不应该被误判成 MISSING。
    /// </summary>
    public void MarkSeen(string normalizedPath)
    {
        _markSeenCommand.Parameters["$path"].Value = normalizedPath;
        _markSeenCommand.ExecuteNonQuery();
        CountWrite();
    }

    /// <summary>查询数据库里已有的记录，不存在返回 null。</summary>
    public ExistingFile? Find(string normalizedPath)
    {
        _findCommand.Parameters["$libraryId"].Value = _libraryId;
        _findCommand.Parameters["$fullPath"].Value = normalizedPath;

        using var reader = _findCommand.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new ExistingFile(
            reader.GetInt64(0),
            reader.GetInt64(1),
            SqliteTime.FromDb(reader.GetString(2)),
            reader.GetString(3));
    }

    /// <summary>
    /// 新增一条记录，返回新记录的 Id。
    ///
    /// ⚠️ 返回值是【生态接入】加的（原来返回 void）：扫描发现新文件之后需要把
    ///    这个 Id 报给 Platform，所以插入时必须把 Id 带出来。
    ///    用 SQL 的 <c>RETURNING Id</c> 而不是插入后再 <c>SELECT last_insert_rowid()</c>：
    ///    后者要在扫描主循环里多跑一条语句，30 万次下来是实打实的开销，
    ///    而 RETURNING 是同一条语句的一部分，不增加往返。
    ///
    /// ⚠️ 返回值对现有调用方没有任何影响 —— 忽略返回值就是原来的行为。
    /// </summary>
    public long InsertNew(string fullPath, string filename, string extension, long fileSize, DateTime modifiedTime)
    {
        var now = SqliteTime.ToDb(DateTime.Now);

        _insertCommand.Parameters["$libraryId"].Value = _libraryId;
        _insertCommand.Parameters["$fullPath"].Value = fullPath;
        _insertCommand.Parameters["$filename"].Value = filename;
        _insertCommand.Parameters["$extension"].Value = extension;
        _insertCommand.Parameters["$fileSize"].Value = fileSize;
        _insertCommand.Parameters["$modifiedTime"].Value = SqliteTime.ToDb(modifiedTime);
        _insertCommand.Parameters["$status"].Value = FileStatuses.Active;
        _insertCommand.Parameters["$now"].Value = now;

        var id = (long)_insertCommand.ExecuteScalar()!;
        CountWrite();
        return id;
    }

    /// <summary>
    /// 给刚刚登记的文件记录建立稳定身份（写一行 <c>FileAssetMap</c>）。
    ///
    /// ============================================================
    /// 【为什么「扫描」是这个身份的出生地】
    /// ============================================================
    /// 扫描是 Cleaner 里【唯一】会把「磁盘上有一个新文件」变成「数据库里有一条记录」
    /// 的入口。身份如果不在这一刻生成，就只能靠事后补：
    ///   · 补的时候文件可能已经被移动过 → 补出来的身份对应哪个位置说不清；
    ///   · 补的动作如果没有人来触发（这正是上一版的真实状况），身份就永远不存在。
    ///
    /// 所以「插记录」和「发身份」被绑成一步，而且和文件记录在同一个事务里。
    ///
    /// ⚠️ <paramref name="assetId"/> 由调用方生成：这里刻意不去依赖
    ///    <c>WENSoundCleaner.Core.Platform.AssetIdentity</c> —— 数据库层不认识
    ///    「平台身份」这个概念，它只负责把别人算好的字符串写进去。
    ///    ID 的格式与生成规则只有一处（AssetIdentity），换个地方再写一遍就是隐患。
    /// </summary>
    /// <param name="fileId">刚插入的 Files.Id。</param>
    /// <param name="assetId">本地稳定资产身份（UUIDv7 的 canonical 字符串）。</param>
    /// <returns>true = 本次写入了一行；false = 该记录已经有身份（或撞唯一约束）。</returns>
    public bool InsertAssetIdentity(long fileId, string assetId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);

        _assetIdentityCommand.Parameters["$fileId"].Value = fileId;
        _assetIdentityCommand.Parameters["$assetId"].Value = assetId;
        _assetIdentityCommand.Parameters["$now"].Value = SqliteTime.ToDb(DateTime.Now);

        var inserted = _assetIdentityCommand.ExecuteNonQuery() > 0;
        CountWrite();
        return inserted;
    }

    /// <summary>文件大小或修改时间变了：更新记录，并清空旧的 FileHash。</summary>
    public void UpdateChanged(long id, string filename, string extension, long fileSize, DateTime modifiedTime)
    {
        _updateCommand.Parameters["$filename"].Value = filename;
        _updateCommand.Parameters["$extension"].Value = extension;
        _updateCommand.Parameters["$fileSize"].Value = fileSize;
        _updateCommand.Parameters["$modifiedTime"].Value = SqliteTime.ToDb(modifiedTime);
        _updateCommand.Parameters["$status"].Value = FileStatuses.Active;
        _updateCommand.Parameters["$now"].Value = SqliteTime.ToDb(DateTime.Now);
        _updateCommand.Parameters["$id"].Value = id;

        _updateCommand.ExecuteNonQuery();
        CountWrite();

        // 内容变了 ⇒ 内容身份作废（见构造里 _clearContentIdCommand 的说明）。
        _clearContentIdCommand.Parameters["$fileId"].Value = id;
        _clearContentIdCommand.ExecuteNonQuery();
        CountWrite();
    }

    /// <summary>之前被标记为 MISSING 的文件又出现了：恢复为 ACTIVE。</summary>
    public void Restore(long id)
    {
        _restoreCommand.Parameters["$status"].Value = FileStatuses.Active;
        _restoreCommand.Parameters["$now"].Value = SqliteTime.ToDb(DateTime.Now);
        _restoreCommand.Parameters["$id"].Value = id;

        _restoreCommand.ExecuteNonQuery();
        CountWrite();
    }

    // ================================================================
    // 收尾
    // ================================================================

    /// <summary>提交当前事务并重新开始，把已经处理好的结果落盘。</summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _transaction.Commit();
        _transaction.Dispose();
        _transaction = _connection.BeginTransaction();

        // 事务换了，所有命令都必须重新绑定到新事务上
        _findCommand.Transaction = _transaction;
        _insertCommand.Transaction = _transaction;
        _updateCommand.Transaction = _transaction;
        _restoreCommand.Transaction = _transaction;
        _markSeenCommand.Transaction = _transaction;
        _assetIdentityCommand.Transaction = _transaction;
        _clearContentIdCommand.Transaction = _transaction;

        _pendingWrites = 0;
    }

    /// <summary>
    /// 收尾：数据库里状态是 ACTIVE、但这次扫描一次都没见到的记录，标记为 MISSING。
    ///
    /// 这一步完全交给 SQLite 做（NOT EXISTS 子查询），
    /// 不需要把 33 万条路径或 33 万条记录读到 .NET 里比较。
    /// 只改状态，不删除记录 —— 用户可能只是临时拔了硬盘。
    ///
    /// ⚠️ 它是【库级】的：会检查这个音频库里的每一条 ACTIVE 记录。
    /// 所以它【只允许在「整库扫描 + 零错误」时调用】——
    /// 详见 <c>AudioScanService</c> 收尾那一段的安全闸门。
    /// 局部扫描请用 <see cref="MarkMissingUnder"/>。
    /// </summary>
    /// <returns>被标记为 MISSING 的记录数。</returns>
    public int MarkMissing()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 先把挂起的写操作提交掉，保证所有 MarkSeen 都已经落到临时表里
        Flush();

        int marked;

        using (var command = _connection.CreateCommand())
        {
            command.Transaction = _transaction;
            command.CommandText = $"""
                UPDATE Files
                SET Status = $missing, UpdatedTime = $now
                WHERE LibraryId = $libraryId
                  AND Status = $active
                  AND NOT EXISTS (
                      SELECT 1 FROM {SeenTable} s WHERE s.Path = Files.FullPath
                  );
                """;
            command.Parameters.AddWithValue("$missing", FileStatuses.Missing);
            command.Parameters.AddWithValue("$now", SqliteTime.ToDb(DateTime.Now));
            command.Parameters.AddWithValue("$libraryId", _libraryId);
            command.Parameters.AddWithValue("$active", FileStatuses.Active);

            marked = command.ExecuteNonQuery();
        }

        // MarkMissing 是收尾动作，结果必须当场落盘。
        // 不提交的话，紧接着的 Dispose 会把这批 UPDATE 一起回滚掉 ——
        // 表现就是「返回了 N 条被标记，但数据库里一条都没变」。
        Flush();

        return marked;
    }

    /// <summary>
    /// 收尾（局部版）：只把 <paramref name="rootPath"/> 这棵子树里、
    /// 状态是 ACTIVE、但这次扫描一次都没见到的记录，标记为 MISSING。
    ///
    /// ============================================================
    /// 【为什么必须有这个「局部版」】
    /// ============================================================
    /// 局部扫描只走了 <c>H:\1\环境声</c> 这一棵子树，临时表
    /// <c>_scan_seen</c> 里也就只有这棵子树里的路径。此时如果调用库级的
    /// <see cref="MarkMissing"/>，它的条件是「NOT EXISTS 于 _scan_seen」——
    /// 于是【库里其余 53 万个从没被扫过的文件会全部命中】，
    /// 一夜之间整个音频库被标成「丢失」。那是纯粹的数据损坏。
    ///
    /// 所以局部收尾必须把范围钉死在这棵子树里。
    ///
    /// ============================================================
    /// 【范围是怎么钉的 —— 为什么不能用 LIKE】
    /// ============================================================
    /// 前缀用的是 <see cref="PathHelper.NormalizeDirectoryPrefix"/> 的结果，
    /// 也就是【一定带尾分隔符】的目录前缀（<c>H:\1\环境声\</c>）。
    /// 尾分隔符不能省：少了它，<c>H:\1\环境声</c> 这个前缀会把
    /// <c>H:\1\环境声音\a.wav</c> 也算进来 —— 那是隔壁目录。
    ///
    /// 判定用 <c>substr(...) = $prefix</c> 而不是 <c>LIKE $prefix || '%'</c>：
    /// 路径里 <c>_</c>、<c>%</c>、<c>[</c> 都是合法字符，而它们在 LIKE 里
    /// 是【通配符】。用 LIKE 会让 <c>H:\1\环境_声\</c> 去匹配
    /// <c>H:\1\环境X声\</c> —— 又是一个「静默算错」。
    /// substr 只做长度切片，没有任何元字符语义。
    ///
    /// ⚠️ 调用方必须自己保证「这次扫描没有错误」。
    /// 只要子树里有一个目录因为权限读不到，它下面的文件就没进 _scan_seen，
    /// 这里会把它们误判成 MISSING。详见 <c>AudioScanService</c> 的安全闸门。
    /// </summary>
    /// <param name="rootPath">局部扫描的起点目录（绝对路径）。</param>
    /// <returns>被标记为 MISSING 的记录数。</returns>
    public int MarkMissingUnder(string rootPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        var prefix = PathHelper.NormalizeDirectoryPrefix(rootPath);

        // 先把挂起的写操作提交掉，保证所有 MarkSeen 都已经落到临时表里
        Flush();

        int marked;

        using (var command = _connection.CreateCommand())
        {
            command.Transaction = _transaction;
            command.CommandText = $"""
                UPDATE Files
                SET Status = $missing, UpdatedTime = $now
                WHERE LibraryId = $libraryId
                  AND Status = $active
                  AND substr(FullPath, 1, length($prefix)) = $prefix COLLATE NOCASE
                  AND NOT EXISTS (
                      SELECT 1 FROM {SeenTable} s WHERE s.Path = Files.FullPath
                  );
                """;
            command.Parameters.AddWithValue("$missing", FileStatuses.Missing);
            command.Parameters.AddWithValue("$now", SqliteTime.ToDb(DateTime.Now));
            command.Parameters.AddWithValue("$libraryId", _libraryId);
            command.Parameters.AddWithValue("$active", FileStatuses.Active);
            command.Parameters.AddWithValue("$prefix", prefix);

            marked = command.ExecuteNonQuery();
        }

        // 和 MarkMissing 同理：收尾动作的结果必须当场落盘。
        Flush();

        return marked;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 不提交：未提交的那一小批回滚掉，避免留下写了一半的批次。
        // 已经 Flush 过的批次早就落盘了，不会丢。
        _findCommand.Dispose();
        _insertCommand.Dispose();
        _updateCommand.Dispose();
        _restoreCommand.Dispose();
        _markSeenCommand.Dispose();
        _assetIdentityCommand.Dispose();
        _clearContentIdCommand.Dispose();

        _transaction.Dispose();

        // 临时表虽然只在临时库里，但连接池会把连接（连同它的临时表）还给池子。
        // 主动删掉，免得给下一次拿到这条连接的扫描留下一张残留的表。
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {SeenTable};";
            command.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // 连接已经不可用了就忽略，反正下次开会话时还会再 DROP 一次
        }

        _connection.Dispose();
    }

    // ================================================================
    // 内部辅助
    // ================================================================

    private void CountWrite()
    {
        if (++_pendingWrites >= _commitBatchSize)
        {
            Flush();
        }
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SqliteCommand Prepare(string sql, params (string Name, SqliteType Type)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;

        foreach (var (name, type) in parameters)
        {
            command.Parameters.Add(name, type);
        }

        command.Prepare();
        return command;
    }
}
