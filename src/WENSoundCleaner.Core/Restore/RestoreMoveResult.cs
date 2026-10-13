using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 「把回收站里的数据搬回原位置」这一步失败的原因。
///
/// 和 <see cref="RecycleFailureKind"/> 分开，是因为两边要区分的东西不一样：
/// 这里最要紧的是 <see cref="DestinationExists"/> ——
/// 它是本阶段第一条安全规则（绝不覆盖用户已有的文件）的落点，
/// 必须是一个能被测试直接断言的状态，而不是被归进「其它 IO 错误」。
/// </summary>
public enum RestoreMoveFailureKind
{
    /// <summary>没有失败。</summary>
    None = 0,

    /// <summary>目标位置已经有一个文件了。绝不覆盖。</summary>
    DestinationExists,

    /// <summary>回收站里的数据文件（$R）已经不在了。</summary>
    SourceMissing,

    /// <summary>没有权限。</summary>
    AccessDenied,

    /// <summary>文件正被别的程序占用。</summary>
    FileInUse,

    /// <summary>路径无效。</summary>
    InvalidPath,

    /// <summary>其它未归类的错误。</summary>
    Unknown,
}

/// <summary>
/// 一次「把 $R 搬回原位置」的结果。
///
/// 会带上 <see cref="CreatedDirectory"/>：如果为了放下这个文件
/// 顺手建了缺失的父目录，必须如实记下来 —— 那是本次操作对磁盘做的
/// 【除移动之外的唯一改动】，报告里要能说清楚。
/// </summary>
public sealed class RestoreMoveResult
{
    private RestoreMoveResult(
        bool succeeded,
        bool createdDirectory,
        RestoreMoveFailureKind failureKind,
        string? failureMessage)
    {
        Succeeded = succeeded;
        CreatedDirectory = createdDirectory;
        FailureKind = failureKind;
        FailureMessage = failureMessage;
    }

    /// <summary>文件是否已经回到了目标位置。</summary>
    public bool Succeeded { get; }

    /// <summary>是否创建过缺失的父目录。</summary>
    public bool CreatedDirectory { get; }

    /// <summary>失败原因。成功时为 <see cref="RestoreMoveFailureKind.None"/>。</summary>
    public RestoreMoveFailureKind FailureKind { get; }

    /// <summary>给用户看的一句短说明。成功时为 null。</summary>
    public string? FailureMessage { get; }

    /// <summary>成功。</summary>
    public static RestoreMoveResult Success(bool createdDirectory = false) =>
        new(true, createdDirectory, RestoreMoveFailureKind.None, null);

    /// <summary>失败。</summary>
    public static RestoreMoveResult Failure(
        RestoreMoveFailureKind kind,
        string message,
        bool createdDirectory = false)
    {
        if (kind == RestoreMoveFailureKind.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(kind), "失败结果必须带上具体原因，不能用 None。");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new RestoreMoveResult(false, createdDirectory, kind, message);
    }

    /// <summary>把异常翻译成失败结果。</summary>
    public static RestoreMoveResult FromException(Exception exception, bool createdDirectory = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // 「目标已存在」必须先认出来：它是本阶段最要紧的一条，
        // 一旦被归进「其它 IO 错误」，测试和界面就都看不出真正的原因了。
        if (IsAlreadyExists(exception))
        {
            return Failure(
                RestoreMoveFailureKind.DestinationExists,
                Describe(RestoreMoveFailureKind.DestinationExists),
                createdDirectory);
        }

        // 其余的复用清理那一边【唯一】的异常分类实现，不另抄一份。
        var kind = RecycleBinResult.ClassifyException(exception) switch
        {
            RecycleFailureKind.FileNotFound => RestoreMoveFailureKind.SourceMissing,
            RecycleFailureKind.AccessDenied => RestoreMoveFailureKind.AccessDenied,
            RecycleFailureKind.FileInUse => RestoreMoveFailureKind.FileInUse,
            RecycleFailureKind.InvalidPath => RestoreMoveFailureKind.InvalidPath,
            _ => RestoreMoveFailureKind.Unknown,
        };

        return Failure(kind, Describe(kind), createdDirectory);
    }

    /// <summary>失败原因的中文说明。</summary>
    public static string Describe(RestoreMoveFailureKind kind) => kind switch
    {
        RestoreMoveFailureKind.None => "成功",

        // 「同名文件」是刻意写宽的说法：目标位置上无论是文件还是目录都算被占，
        // 因为本项目的安全规则是「原位置已经有东西就一律不碰」，
        // 不区分占用它的到底是哪一种。
        RestoreMoveFailureKind.DestinationExists => "原位置已经有同名文件或目录，未覆盖。",

        RestoreMoveFailureKind.SourceMissing => "回收站里的数据已经不存在。",
        RestoreMoveFailureKind.AccessDenied => "拒绝访问。",
        RestoreMoveFailureKind.FileInUse => "文件正被其它程序占用。",
        RestoreMoveFailureKind.InvalidPath => "路径无效。",
        _ => "移动失败。",
    };

    /// <summary>ERROR_ALREADY_EXISTS。</summary>
    private const int AlreadyExists = unchecked((int)0x800700B7);

    /// <summary>ERROR_FILE_EXISTS。</summary>
    private const int FileExists = unchecked((int)0x80070050);

    private static bool IsAlreadyExists(Exception exception) =>
        exception.HResult is AlreadyExists or FileExists;
}
