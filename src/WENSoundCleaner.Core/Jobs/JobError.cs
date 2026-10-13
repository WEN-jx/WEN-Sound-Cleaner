namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 后台任务过程中出现的一次错误。
///
/// 单个文件或目录出问题只会产生一条错误记录，不会中断整个任务。
/// </summary>
public sealed class JobError
{
    /// <summary>出错的文件或目录路径。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>错误信息。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>发生时间。</summary>
    public DateTime Time { get; init; } = DateTime.Now;

    /// <summary>由异常构造一条错误记录。</summary>
    public static JobError From(string path, Exception exception) => new()
    {
        Path = path,
        Message = exception.Message,
    };
}
