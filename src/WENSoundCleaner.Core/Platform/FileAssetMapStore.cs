using System.Diagnostics;
using WENSoundCleaner.Core.Database;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 身份映射的读写与批量建立。
///
/// ============================================================
/// 【这一层解决的核心问题】
/// ============================================================
/// Cleaner 原来的身份是 <c>(LibraryId, FullPath)</c> 联合唯一 + <c>Files.Id</c> 自增。
/// 这个身份有两个问题：
///   1. 它绑在【路径】上 —— 而路径会变（移动、重命名、换盘），身份不该跟着变；
///   2. <c>Files.Id</c> 取决于插入顺序 —— 删库重建后同一个文件的 Id 会变。
/// Platform 的宪法第一条要求「资产身份不可丢失」，所以必须另建一套稳定身份。
///
/// 做法：<c>FileAssetMap</c> 表把 <c>Files.Id</c> 映射到一个 UUIDv7。
/// 这个 UUIDv7 一次生成、永不改写；文件怎么移动都不影响它。
///
/// ============================================================
/// 【幂等与可中断】
/// ============================================================
/// 53.7 万行的批量建立可能中途被打断（关机、取消）。所以：
///   · 读是「按主键顺序推进」，不依赖任何游标文件；
///   · 写是 <c>INSERT OR IGNORE</c>，已存在的映射绝不覆盖；
///   · 于是「重跑一遍」永远安全，最多是白跑一些已完成的批次。
/// </summary>
public sealed class FileAssetMapStore
{
    /// <summary>默认批次大小（施工单建议 5000 行/批）。</summary>
    public const int DefaultBatchSize = 5000;

    private readonly DatabaseService _database;

    public FileAssetMapStore(DatabaseService database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    /// <summary>已建立映射的文件记录数。</summary>
    public long CountMappings() => _database.CountAssetMappings();

    /// <summary>取某个文件的 Platform AssetId；没有映射时返回 null。</summary>
    public string? TryGetAssetId(long fileId) => _database.TryGetAssetId(fileId);

    /// <summary>按 Platform AssetId 反查 Cleaner 文件记录 Id。</summary>
    public long? TryGetFileId(string assetId) => _database.TryGetFileIdByAssetId(assetId);

    /// <summary>
    /// 取一个文件的 Asset ID；没有就【现在建一个】。
    ///
    /// ⚠️ 并发下两个线程可能同时为同一个 file_id 生成 ID。
    ///    最终只会有一个写进去（file_id 是主键），另一个被 OR IGNORE 丢掉。
    ///    所以这里插入后【再读一次】，返回数据库里真正生效的那个 ——
    ///    否则调用方可能拿着一个从未落库的 ID 去发事件，Platform 那边查无此资产。
    /// </summary>
    public string GetOrCreateAssetId(long fileId, string? fileHash)
    {
        var existing = _database.TryGetAssetId(fileId);
        if (existing is not null)
        {
            return existing;
        }

        var candidate = AssetIdentity.NewAssetId();
        _database.InsertAssetMapping(fileId, candidate, AssetIdentity.ToContentId(fileHash));

        return _database.TryGetAssetId(fileId) ?? candidate;
    }

    /// <summary>
    /// 给所有还没有映射的 Files 记录建立映射。
    ///
    /// ⚠️ 用 <see cref="DatabaseService.BeginBatch"/> 每批一个事务：
    ///    5000 行一个事务 vs 5000 个事务，在 SQLite 上差几十倍。
    ///
    /// ⚠️ 全程只写 FileAssetMap 一张表。Files 的行数、哈希、路径
    ///    在这之后必须【一个字节都没变】—— 这是 Stage 2 的硬验收项。
    /// </summary>
    public AssetMapBackfillResult BackfillMappings(
        int batchSize = DefaultBatchSize,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var stopwatch = Stopwatch.StartNew();

        var maxFileId = _database.GetMaxFileId();
        var scanned = 0;
        var newlyMapped = 0;
        var alreadyMapped = 0;
        var cursor = 0L;

        while (cursor < maxFileId)
        {
            ct.ThrowIfCancellationRequested();

            var rows = _database.GetFilesForAssetMapping(cursor, batchSize);
            if (rows.Count == 0)
            {
                break;
            }

            using (_database.BeginBatch())
            {
                foreach (var (fileId, fileHash) in rows)
                {
                    var inserted = _database.InsertAssetMapping(
                        fileId,
                        AssetIdentity.NewAssetId(),
                        AssetIdentity.ToContentId(fileHash));

                    if (inserted)
                    {
                        newlyMapped++;
                    }
                    else
                    {
                        alreadyMapped++;
                    }
                }
            }

            cursor = rows[^1].FileId;
            scanned += rows.Count;
            progress?.Report(scanned);
        }

        stopwatch.Stop();

        return new AssetMapBackfillResult(
            ScannedFiles: scanned,
            NewlyMapped: newlyMapped,
            AlreadyMapped: alreadyMapped,
            Elapsed: stopwatch.Elapsed);
    }

    /// <summary>
    /// 补齐映射：只处理【还没有身份】的记录。
    ///
    /// ============================================================
    /// 【它和 BackfillMappings 是两件事，不能互相替代】
    /// ============================================================
    /// <see cref="BackfillMappings"/> 是「一次性迁移」：它把每一行都读一遍，
    /// 靠 INSERT OR IGNORE 丢掉已有的。第一次全量建立时这样最省事。
    ///
    /// 本方法是「日常补齐」：扫描结束、启动维护都会调用它，所以它【必须便宜】——
    /// 只读确实没有身份的那些行（判据走 FileAssetMap 主键，不重算全表连接）。
    /// 库里的身份已经全量覆盖时，它的代价是「按主键顺序扫一遍 Files + 每行一次索引探测」，
    /// 在 53.7 万行上约零点几秒，且不写任何一行。
    ///
    /// ⚠️ 幂等：重跑任意多次，结果完全相同。身份一个都不会被改写。
    /// </summary>
    /// <param name="libraryId">只补这个库；null = 全部库。</param>
    /// <param name="batchSize">每批多少行（一个事务）。</param>
    /// <param name="progress">进度回调（累计处理行数）。</param>
    public AssetMapBackfillResult EnsureMappings(
        long? libraryId = null,
        int batchSize = DefaultBatchSize,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var stopwatch = Stopwatch.StartNew();
        var scanned = 0;
        var newlyMapped = 0;
        var cursor = 0L;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var rows = _database.GetFilesMissingAssetMapping(libraryId, cursor, batchSize);
            if (rows.Count == 0)
            {
                break;
            }

            using (_database.BeginBatch())
            {
                foreach (var (fileId, fileHash) in rows)
                {
                    if (_database.InsertAssetMapping(
                            fileId,
                            AssetIdentity.NewAssetId(),
                            AssetIdentity.ToContentId(fileHash)))
                    {
                        newlyMapped++;
                    }
                }
            }

            cursor = rows[^1].FileId;
            scanned += rows.Count;
            progress?.Report(scanned);
        }

        stopwatch.Stop();

        return new AssetMapBackfillResult(
            ScannedFiles: scanned,
            NewlyMapped: newlyMapped,
            AlreadyMapped: scanned - newlyMapped,
            Elapsed: stopwatch.Elapsed);
    }

    /// <summary>
    /// 保证某条文件记录有身份，返回它。已经有映射时【原样返回】，一个字段都不改。
    ///
    /// 返回 null 只有一种情况：这条 Files 记录不存在。
    ///
    /// ⚠️ 它刻意【不】使用调用方给的哈希（那需要多一个参数，而多数调用点手上
    ///    也没有），而是从 Files 表里读当前的 FileHash —— 内容的真相只有一份。
    /// </summary>
    public string? EnsureMapping(long fileId)
    {
        if (fileId <= 0)
        {
            return null;
        }

        var existing = _database.TryGetAssetId(fileId);
        if (existing is not null)
        {
            return existing;
        }

        var file = _database.GetFileById(fileId);
        if (file is null)
        {
            return null;
        }

        var candidate = AssetIdentity.NewAssetId();
        _database.InsertAssetMapping(fileId, candidate, AssetIdentity.ToContentId(file.FileHash));

        // 并发下另一个线程可能先写进去了 —— 以库里那个为准（同 GetOrCreateAssetId）。
        return _database.TryGetAssetId(fileId) ?? candidate;
    }

    /// <summary>
    /// 哈希算完之后回填内容身份。
    ///
    /// ⚠️ 只更新 content_id，**不碰 asset_id** —— 内容身份变了（比如文件被替换成
    ///    另一段音频）不代表实例身份变了：那仍然「同一个资产位置上的同一份记录」，
    ///    只是内容变了。Platform 用 AssetVersion 表达这件事。
    /// </summary>
    public bool RefreshContentId(long fileId, string? fileHash) =>
        _database.SetAssetContentId(fileId, AssetIdentity.ToContentId(fileHash));

    // ============================================================
    // Platform 资产身份（与 Cleaner 本地身份严格分开）
    // ============================================================
    //
    // ⚠️ 这一组方法与上面那一组【不是同一件事】：
    //   · 上面的 asset_id  = Cleaner 侧稳定身份，本地生成、与 Platform 无关；
    //   · 下面的 platform_asset_id = Platform 真正生成的 AssetId，
    //     只有真的在 Platform 上创建过资产才有值。
    //
    // 为什么必须分开：读 Platform 真实源码确认，CreateAssetAsync 内部
    // 执行 AssetId = AssetId.New()，AssetDraft 里没有 assetId 字段 ——
    // 客户端【无法】指定 Platform 资产 ID。见 DatabaseSchema 里 FileAssetMap
    // 定义处的详细说明。

    /// <summary>取某个文件在 Platform 上的资产 ID；未创建时为 null（正常状态）。</summary>
    public string? TryGetPlatformAssetId(long fileId) => _database.TryGetPlatformAssetId(fileId);

    /// <summary>按 Platform 资产 ID 反查 Cleaner 文件记录 Id。</summary>
    public long? TryGetFileIdByPlatformAssetId(string platformAssetId) =>
        _database.TryGetFileIdByPlatformAssetId(platformAssetId);

    /// <summary>已经在 Platform 上创建过资产的文件记录数。</summary>
    public long CountPlatformAssetMappings() => _database.CountPlatformAssetMappings();

    /// <summary>
    /// 回填 Platform 资产 ID（CreateAsset 成功后调用）。
    ///
    /// ============================================================
    /// 【它必须能「无中生有」】
    /// ============================================================
    /// 上一版这里直接调 <c>DatabaseService</c> 的一条纯 UPDATE，没有映射行时
    /// 静默地更新 0 行 —— 而调用方（<c>PlatformGateway.EnsurePlatformAssetAsync</c>）
    /// 又不看返回值。结果是：Platform 上资产真的建出来了，本地一个字节都没记，
    /// 下一次同一个文件再变一次，又去建一个新资产。身份在两边分裂。
    ///
    /// 现在这一层负责两件事：
    ///   1. 先把本地身份准备好（<see cref="EnsureMapping"/>，没有就建一个）；
    ///   2. 再写 platform_asset_id（不存在的行由 UPSERT 直接建出来）。
    ///
    /// ⚠️ 和 <see cref="EnsureMapping"/> 一样按「先查后写」走：正常路径上
    ///    只多一次 SELECT，绑定的次数本来就极少（只在文件真的要上报变化时）。
    /// </summary>
    /// <returns>
    /// true = 写完之后库里的 platform_asset_id 就是 <paramref name="platformAssetId"/>；
    /// false = 该文件记录不存在 / 它已经绑定了【另一个】Platform 资产（拒绝覆盖）/ 写库失败。
    /// </returns>
    public bool BindPlatformAssetId(long fileId, string platformAssetId) =>
        BindPlatformAssetId(fileId, platformAssetId, replaceExisting: false);

    /// <summary>
    /// 同 <see cref="BindPlatformAssetId(long, string)"/>，但可以选择覆盖已有绑定。
    ///
    /// <paramref name="replaceExisting"/> 只给一种场景用：Platform 侧数据库被重建，
    /// 本地记住的旧 ID 已经彻底失效（那边查无此资产）。这是人工修复动作，
    /// 正常流程【永远】不要传 true —— 覆盖一个仍然有效的绑定 = 把那个资产变成孤儿。
    /// </summary>
    public bool BindPlatformAssetId(long fileId, string platformAssetId, bool replaceExisting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformAssetId);

        var normalized = platformAssetId.Trim();

        // 只接受合法 AssetId。存进去一个畸形字符串，之后所有反查都会静默失配，
        // 而那是最难查的一类问题 —— 宁可在写入前当场拒绝。
        if (!AssetIdentity.IsValidAssetId(normalized))
        {
            throw new ArgumentException($"不是合法的 AssetId：{platformAssetId}", nameof(platformAssetId));
        }

        var localAssetId = EnsureMapping(fileId);
        if (localAssetId is null)
        {
            return false;
        }

        return _database.SetPlatformAssetId(fileId, localAssetId, normalized, replaceExisting);
    }

    /// <summary>
    /// 把身份映射从源记录转移到目标记录（文件移动 / 重命名后调用）。
    ///
    /// 见 <see cref="DatabaseService.ReassignAssetMapping"/> 的详细说明：
    /// 目的是让「同一个物理文件搬家之后 Asset ID 不变」。
    /// 目标记录已有映射时返回 false 且【一个字段都不改】—— 绝不覆盖既有身份。
    /// </summary>
    public bool ReassignMapping(long fromFileId, long toFileId) =>
        _database.ReassignAssetMapping(fromFileId, toFileId);
}

/// <summary>批量建立映射的结果。</summary>
/// <param name="ScannedFiles">扫描过的 Files 行数。</param>
/// <param name="NewlyMapped">本次新建立映射的行数。</param>
/// <param name="AlreadyMapped">已有映射、本次跳过的行数。</param>
/// <param name="Elapsed">耗时。</param>
public sealed record AssetMapBackfillResult(
    int ScannedFiles,
    int NewlyMapped,
    int AlreadyMapped,
    TimeSpan Elapsed)
{
    /// <summary>是否所有扫过的行都已经有映射。</summary>
    public bool IsComplete => ScannedFiles == NewlyMapped + AlreadyMapped;
}

/// <summary>
/// Cleaner 文件状态 → Platform 资产状态的翻译。
///
/// ============================================================
/// 【为什么需要一个专门的翻译，而不是直接强转】
/// ============================================================
/// 两边的状态集不是一一对应的：
///
///   Cleaner Status（4 个）        Platform AssetState（9 个）
///   ─────────────────────         ─────────────────────────
///   ACTIVE      （存在且可读） →   Available
///   MISSING     （磁盘上没了） →   Missing
///   UNREADABLE  （在但读不了） →   PendingVerification
///   DELETED     （已删除记录） →   Deleted
///
/// ⚠️ 最容易出错的是 MISSING → OfflineVolume：
///    外置硬盘没插的时候，Cleaner 会把文件标成 MISSING。但那【不是】用户删了文件，
///    只是盘不在。Platform 对这两种情况分得很清楚（Missing vs OfflineVolume），
///    而且明确要求「硬盘未连接不得判 Deleted」。
///    所以判断「盘在不在」是发布方（Cleaner）的责任 —— 见
///    <see cref="IsVolumeOnline"/> 与事件发布层。
/// </summary>
public static class AssetStateMapping
{
    /// <summary>Cleaner 的文件状态常量（与 Files.Status 的 CHECK 约束一致）。</summary>
    public const string Active = "ACTIVE";
    public const string Missing = "MISSING";
    public const string Unreadable = "UNREADABLE";
    public const string Deleted = "DELETED";

    /// <summary>把 Cleaner 的 Status 文本翻译成 Platform 的 <see cref="AssetState"/>。</summary>
    public static AssetState ToPlatformState(string? cleanerStatus) => cleanerStatus switch
    {
        Active => AssetState.Available,
        Missing => AssetState.Missing,
        Unreadable => AssetState.PendingVerification,
        Deleted => AssetState.Deleted,

        // 未知状态：宁可说「待验证」，也不要猜成 Available。
        // 猜错的代价是 Platform 认为一个其实有问题的资产是可用的。
        _ => AssetState.PendingVerification,
    };

    /// <summary>
    /// 判断某个路径所在卷当前是否在线。
    ///
    /// ⚠️ 只在「要上报 MISSING」之前调用。结果是 true 才能报 Missing，
    ///    否则应当报 OfflineVolume —— 见类型注释里的说明。
    /// </summary>
    public static bool IsVolumeOnline(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(root) && Directory.Exists(root);
        }
        catch (Exception)
        {
            // 路径本身畸形 —— 当作「无法确认」，由调用方走 OfflineVolume / PendingVerification。
            return false;
        }
    }
}
