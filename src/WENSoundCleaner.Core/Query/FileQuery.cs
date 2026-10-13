namespace WENSoundCleaner.Core.Query;

/// <summary>文件列表的排序字段。</summary>
public enum FileSortField
{
    /// <summary>按 Id（即入库顺序）。</summary>
    Id = 0,

    /// <summary>按文件名。</summary>
    Filename,

    /// <summary>按文件大小。</summary>
    FileSize,

    /// <summary>按修改时间。</summary>
    ModifiedTime,

    /// <summary>按状态。</summary>
    Status,

    /// <summary>按扩展名。</summary>
    Extension,
}

/// <summary>
/// 文件列表查询条件 + 分页参数。
///
/// 这是「界面要一页数据」的标准入参。所有条件都会变成 SQL 参数，
/// 不会拼接到 SQL 文本里（唯一拼进 SQL 的是排序字段名，但它来自枚举白名单，不是用户输入）。
/// </summary>
public sealed class FileQuery
{
    /// <summary>默认每页条数。</summary>
    public const int DefaultPageSize = 100;

    /// <summary>
    /// 每页条数上限。
    ///
    /// 有这个上限，界面就不可能在一次查询里把 33 万条全拉出来 ——
    /// 这是「不要把 33 万条记录加载到控件里」这条要求在代码层面的兜底。
    /// </summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    /// 重复分组列表的默认每页组数。
    ///
    /// 比文件列表的 100 小一些，因为重复组这一屏要展示的信息更多
    /// （Hash、份数、单文件大小、可释放空间），50 组左右刚好一屏能看完。
    /// </summary>
    public const int DefaultDuplicateGroupPageSize = 50;

    /// <summary>限定音频库。null 表示不限定（跨库查询）。</summary>
    public long? LibraryId { get; init; }

    /// <summary>限定状态，例如 ACTIVE / MISSING。null 表示不限定。</summary>
    public string? Status { get; init; }

    /// <summary>限定扩展名，例如 .wav。null 表示不限定。</summary>
    public string? Extension { get; init; }

    /// <summary>文件名包含的关键字（不区分大小写）。null 或空表示不限定。</summary>
    public string? FilenameContains { get; init; }

    /// <summary>排序字段。</summary>
    public FileSortField SortBy { get; init; } = FileSortField.Id;

    /// <summary>是否倒序。</summary>
    public bool Descending { get; init; }

    /// <summary>页码，从 1 开始。</summary>
    public int Page { get; init; } = 1;

    /// <summary>每页条数，会被夹在 1..<see cref="MaxPageSize"/> 之间。</summary>
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>把页码和每页条数夹到合法范围。</summary>
    public (int Page, int PageSize, int Offset) Normalize()
    {
        var pageSize = Math.Clamp(PageSize, 1, MaxPageSize);
        var page = Math.Max(Page, 1);

        // 用 long 算偏移量，避免 page 很大时 int 溢出
        var offset = (long)(page - 1) * pageSize;
        if (offset > int.MaxValue)
        {
            offset = int.MaxValue;
        }

        return (page, pageSize, (int)offset);
    }
}
