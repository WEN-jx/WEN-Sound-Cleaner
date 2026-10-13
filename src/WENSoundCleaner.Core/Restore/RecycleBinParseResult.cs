namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 解析一个 $I 文件的结果。要么拿到一个完整的 <see cref="RecycleBinItem"/>，
/// 要么拿到一个明确的失败原因 —— 没有「大概能用」这种中间状态。
///
/// 这个类型本身不抛异常：$I 是磁盘上的外部数据，
/// 「读不了」是完全正常的情况，不应该让整批撤销中断。
/// </summary>
public sealed class RecycleBinParseResult
{
    private RecycleBinParseResult(
        RecycleBinItem? item,
        RecycleBinParseFailure failure,
        string? message)
    {
        Item = item;
        Failure = failure;
        Message = message;
    }

    /// <summary>解析成功时的条目；失败时为 null。</summary>
    public RecycleBinItem? Item { get; }

    /// <summary>失败原因。成功时为 <see cref="RecycleBinParseFailure.None"/>。</summary>
    public RecycleBinParseFailure Failure { get; }

    /// <summary>是否成功。</summary>
    public bool Succeeded => Item is not null;

    /// <summary>给用户看的一句短说明（中文）。成功时为 null。</summary>
    public string? Message { get; }

    /// <summary>成功。</summary>
    public static RecycleBinParseResult Success(RecycleBinItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new RecycleBinParseResult(item, RecycleBinParseFailure.None, null);
    }

    /// <summary>失败。</summary>
    public static RecycleBinParseResult FailureOf(RecycleBinParseFailure failure, string? detail = null)
    {
        if (failure == RecycleBinParseFailure.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(failure), "失败结果必须带上具体原因，不能用 None。");
        }

        var message = Describe(failure);

        if (!string.IsNullOrWhiteSpace(detail))
        {
            message = $"{message}（{detail}）";
        }

        return new RecycleBinParseResult(null, failure, message);
    }

    /// <summary>失败原因对应的中文说明。</summary>
    public static string Describe(RecycleBinParseFailure failure) => failure switch
    {
        RecycleBinParseFailure.None => "成功",
        RecycleBinParseFailure.MetadataMissing => "回收站元数据文件读不到",
        RecycleBinParseFailure.TooShort => "回收站元数据文件不完整",
        RecycleBinParseFailure.UnsupportedVersion => "回收站元数据版本不认识",
        RecycleBinParseFailure.LengthMismatch => "回收站元数据结构自相矛盾",
        RecycleBinParseFailure.InvalidMetadataName => "不是合法的回收站元数据文件名",
        RecycleBinParseFailure.PathEmpty => "回收站元数据里的原始路径是空的",
        RecycleBinParseFailure.PathContainsNul => "回收站元数据里的原始路径含有非法字符",
        RecycleBinParseFailure.PathNotFullyQualified => "回收站元数据里的原始路径不是绝对路径",
        RecycleBinParseFailure.VolumeMismatch => "回收站元数据里的原始路径不在本卷上",
        RecycleBinParseFailure.InvalidSize => "回收站元数据里记录的文件大小非法",
        RecycleBinParseFailure.InvalidDeletedTime => "回收站元数据里记录的删除时间非法",
        _ => "未知原因",
    };
}
