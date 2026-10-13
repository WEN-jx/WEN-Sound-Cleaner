namespace WENSoundCleaner.Core.Query;

/// <summary>
/// 分页查询的结果外壳。
///
/// 界面永远只拿到「一页」，而不是全部记录。
/// 33 万条 Files 如果一次性塞进 DataGrid，界面会直接卡死；
/// 每次只取 <see cref="PageSize"/> 条（默认 100），内存和界面开销就都是恒定的。
/// </summary>
/// <typeparam name="T">条目类型。</typeparam>
public sealed class PagedResult<T>
{
    /// <summary>本页的条目。只有这一页，不是全部。</summary>
    public IReadOnlyList<T> Items { get; init; } = [];

    /// <summary>当前页码，从 1 开始。</summary>
    public int Page { get; init; } = 1;

    /// <summary>每页条数。</summary>
    public int PageSize { get; init; } = FileQuery.DefaultPageSize;

    /// <summary>满足条件的总条数（用 COUNT 查出来的，不加载记录本身）。</summary>
    public long TotalCount { get; init; }

    /// <summary>总页数。</summary>
    public int TotalPages => PageSize <= 0 ? 0 : (int)((TotalCount + PageSize - 1) / PageSize);

    /// <summary>是否还有上一页。</summary>
    public bool HasPrevious => Page > 1;

    /// <summary>是否还有下一页。</summary>
    public bool HasNext => Page < TotalPages;

    /// <summary>构造一个空结果。</summary>
    public static PagedResult<T> Empty(int page = 1, int pageSize = FileQuery.DefaultPageSize) =>
        new() { Page = page, PageSize = pageSize, TotalCount = 0 };
}
