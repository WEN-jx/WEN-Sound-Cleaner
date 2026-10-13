using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Query;

/// <summary>
/// <see cref="IFileQueryService"/> 的实现。
///
/// 本类只做一件事：把同步的数据库查询挪到线程池上执行，让界面不卡。
/// 真正的 SQL 全在 <see cref="DatabaseService"/> 里，这里一行 SQL 都没有。
/// </summary>
public sealed class FileQueryService(DatabaseService database) : IFileQueryService
{
    private readonly DatabaseService _database = database
        ?? throw new ArgumentNullException(nameof(database));

    /// <inheritdoc />
    public Task<PagedResult<FileModel>> GetFilesAsync(FileQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.Run(() => _database.GetFilesPaged(query), cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> CountFilesAsync(FileQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.Run(() => _database.CountFiles(query), cancellationToken);
    }

    /// <inheritdoc />
    public Task<PagedResult<DuplicateHashGroup>> GetDuplicateGroupsAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
        => Task.Run(() => _database.GetDuplicateHashGroupsPaged(page, pageSize), cancellationToken);

    /// <inheritdoc />
    public Task<DuplicateSummary> GetDuplicateSummaryAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => _database.GetDuplicateSummary(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<FileModel>> GetFilesByHashAsync(
        string fileHash,
        int limit = 500,
        CancellationToken cancellationToken = default)
        => Task.Run(() => _database.GetFilesByHash(fileHash, limit), cancellationToken);

    /// <inheritdoc />
    public Task<LibrarySummary> GetSummaryAsync(long libraryId, CancellationToken cancellationToken = default)
        => Task.Run(() => _database.GetLibrarySummary(libraryId), cancellationToken);
}
