using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Query;

/// <summary>
/// 给界面用的文件查询服务。
///
/// ============================================================
/// 【为什么这里是 async，而 DatabaseService 是同步的】
/// ============================================================
/// Microsoft.Data.Sqlite 的底层驱动本身就是同步的，把它包成 async 只是「假异步」。
/// 所以 Core 最底层的 <see cref="Database.DatabaseService"/> 老老实实保持同步。
///
/// 但界面需要的是「点一下按钮，界面不卡」。所以在这一层用 Task.Run
/// 把同步的 SQLite 调用挪到线程池上执行 —— 这是真的把工作搬走了，不是假装异步。
///
/// 分层的意义就在这里：
///   界面 → 只认 IFileQueryService（异步，不会卡界面）
///   引擎 → DatabaseService（同步，诚实、好测试）
/// 以后要换成真正的异步驱动（比如换成别的数据库），只需要改这一层的实现。
///
/// ============================================================
/// 【为什么每个方法都必须是分页的】
/// ============================================================
/// Files 表可能有 33 万条以上记录。任何一个「返回全部记录」的方法
/// 都会让界面卡死、内存暴涨。所以这里不存在无分页的查询接口。
/// </summary>
public interface IFileQueryService
{
    /// <summary>分页查询文件列表。这是界面获取文件数据的唯一入口。</summary>
    Task<PagedResult<FileModel>> GetFilesAsync(FileQuery query, CancellationToken cancellationToken = default);

    /// <summary>统计满足条件的文件总数。</summary>
    Task<long> CountFilesAsync(FileQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// 分页查询重复文件分组（由 SQLite 聚合，不会把全部 Hash 读进内存）。
    ///
    /// ============================================================
    /// 【为什么这里没有 libraryId 参数】
    /// ============================================================
    /// 重复检测【故意是跨音频库的】，这是产品语义决定的，不是漏写：
    ///
    ///   用户有 33 万素材，很可能同时挂了 E:\SFX 和 F:\Backup 两个库。
    ///   最有价值的重复恰恰是「E:\SFX 里的某个文件和 F:\Backup 里的某个文件一模一样」——
    ///   如果按库筛选，这种跨库重复就永远查不出来了。
    ///
    /// 所以重复检测的范围是「数据库里所有 ACTIVE 且算过 Hash 的文件」，
    /// 和文件列表那种「先选一个库再看内容」的语义正好相反。
    /// 这也是 Stage 4 已经验证过的设计，Stage 5 不破坏它。
    ///
    /// 筛选条件（与 <see cref="Database.DatabaseService.GetDuplicateSummary"/> 严格一致）：
    ///   FileHash IS NOT NULL、Status = ACTIVE、每组至少 2 份。
    /// </summary>
    Task<PagedResult<DuplicateHashGroup>> GetDuplicateGroupsAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 重复文件的总体统计：组数、文件数、理论可回收字节数。
    /// 由 SQLite 一条聚合查询算出，不加载任何文件记录。
    /// </summary>
    Task<DuplicateSummary> GetDuplicateSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询某一组重复文件包含哪些文件（只返回 ACTIVE 的，和分组统计口径一致）。
    /// </summary>
    Task<IReadOnlyList<FileModel>> GetFilesByHashAsync(
        string fileHash,
        int limit = 500,
        CancellationToken cancellationToken = default);

    /// <summary>拿到某个音频库的统计摘要（各状态数量、总大小等）。</summary>
    Task<LibrarySummary> GetSummaryAsync(long libraryId, CancellationToken cancellationToken = default);
}
