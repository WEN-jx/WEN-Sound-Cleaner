namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 回收站操作失败的原因分类。
///
/// 为什么要分类而不是只留一句异常消息：
///   · 界面要能一眼看出「是文件没了、还是没权限、还是被别的程序占着」；
///   · 测试要能断言「拒绝访问」和「文件不存在」走的是不同分支；
///   · 异常消息里常常带 Windows 的路径和 HRESULT，直接给用户看没有意义。
/// </summary>
public enum RecycleFailureKind
{
    /// <summary>没有失败。</summary>
    None = 0,

    /// <summary>文件在磁盘上已经不存在了。</summary>
    FileNotFound,

    /// <summary>没有权限（只读文件、受保护目录、权限不足）。</summary>
    AccessDenied,

    /// <summary>文件正被别的程序占用。</summary>
    FileInUse,

    /// <summary>路径无效（空路径、非法字符、盘符不存在）。</summary>
    InvalidPath,

    /// <summary>回收站操作本身失败（例如该卷没有回收站、回收站被策略禁用）。</summary>
    RecycleBinFailed,

    /// <summary>其它未归类的错误。</summary>
    Unknown,
}

/// <summary>
/// 一次「把某个文件发送到回收站」的结果。
///
/// 这是一个很窄的契约：调用方只会问「成功了吗」，失败时再问「为什么」。
/// 成功时不携带任何额外信息 —— 成功就是成功，没有「部分成功」这种中间态。
/// </summary>
public sealed class RecycleBinResult
{
    private RecycleBinResult(bool succeeded, RecycleFailureKind failureKind, string? failureMessage)
    {
        Succeeded = succeeded;
        FailureKind = failureKind;
        FailureMessage = failureMessage;
    }

    /// <summary>是否已经成功进入回收站。</summary>
    public bool Succeeded { get; }

    /// <summary>失败原因分类。成功时为 <see cref="RecycleFailureKind.None"/>。</summary>
    public RecycleFailureKind FailureKind { get; }

    /// <summary>
    /// 给用户看的一句短说明（中文，不含堆栈、不含 HRESULT）。
    /// 成功时为 null。
    /// </summary>
    public string? FailureMessage { get; }

    /// <summary>成功。</summary>
    public static RecycleBinResult Success() =>
        new(true, RecycleFailureKind.None, null);

    /// <summary>失败。</summary>
    /// <param name="kind">原因分类。</param>
    /// <param name="message">给用户看的短说明。</param>
    public static RecycleBinResult Failure(RecycleFailureKind kind, string message)
    {
        if (kind == RecycleFailureKind.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(kind),
                "失败结果必须带上具体的失败原因，不能用 None。");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new RecycleBinResult(false, kind, message);
    }

    /// <summary>失败原因分类对应的中文说明（用于把分类转成一句话）。</summary>
    public static string Describe(RecycleFailureKind kind) => kind switch
    {
        RecycleFailureKind.None => "成功",
        RecycleFailureKind.FileNotFound => "文件不存在",
        RecycleFailureKind.AccessDenied => "拒绝访问",
        RecycleFailureKind.FileInUse => "文件正被占用",
        RecycleFailureKind.InvalidPath => "路径无效",
        RecycleFailureKind.RecycleBinFailed => "回收站操作失败",
        _ => "未知错误",
    };

    /// <summary>
    /// 把一个 .NET 异常翻译成失败原因分类。
    ///
    /// 这是「异常 → 用户能看懂的原因」的【唯一实现】，
    /// 生产用的回收站实现和清理服务都走这里，不各自抄一份。
    ///
    /// 只按类型和 HResult 判断，绝不把异常消息原文往界面上送 ——
    /// 那些消息里常常夹着路径和 HRESULT，对用户没有意义。
    /// </summary>
    public static RecycleFailureKind ClassifyException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // 【顺序很重要】FileNotFoundException / DirectoryNotFoundException /
        // PathTooLongException 全都是 IOException 的派生类，
        // 更具体的类型必须写在前面，否则会被后面那条 IOException 抢先匹配掉。
        return exception switch
        {
            UnauthorizedAccessException => RecycleFailureKind.AccessDenied,
            FileNotFoundException or DirectoryNotFoundException => RecycleFailureKind.FileNotFound,
            PathTooLongException => RecycleFailureKind.InvalidPath,

            // Windows 的「文件被占用」是两个具体的 Win32 错误码，
            // 它们和别的 IO 错误一样都是 IOException，只能靠 HResult 区分：
            //   ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33)
            IOException io when IsFileInUse(io) => RecycleFailureKind.FileInUse,

            // 其余的 IO 错误：系统拒绝了这次操作（磁盘只读、卷不支持回收站等）
            IOException => RecycleFailureKind.RecycleBinFailed,

            ArgumentException or NotSupportedException => RecycleFailureKind.InvalidPath,

            _ => RecycleFailureKind.Unknown,
        };
    }

    /// <summary>把异常直接转成一个失败结果。</summary>
    public static RecycleBinResult FromException(Exception exception)
    {
        var kind = ClassifyException(exception);
        return Failure(kind, Describe(kind));
    }

    private const int SharingViolation = unchecked((int)0x80070020);

    private const int LockViolation = unchecked((int)0x80070021);

    private static bool IsFileInUse(IOException exception) =>
        exception.HResult is SharingViolation or LockViolation;
}
