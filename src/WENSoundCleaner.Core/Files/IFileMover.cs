using System.IO;

namespace WENSoundCleaner.Core.Files;

/// <summary>
/// 「把磁盘上的一个文件从一个路径搬到另一个路径」这件事，本身【为什么没成功】。
///
/// ⚠️ 它和 <see cref="FileMoveOutcomeKind"/> 不是一回事：
/// 那个描述的是【整件事】的结局（还要算上数据库同步），
/// 这个只描述【文件系统那一步】。
/// </summary>
public enum FileMoveFailureKind
{
    /// <summary>成功了。</summary>
    None = 0,

    /// <summary>路径不是有效的绝对路径。</summary>
    InvalidPath,

    /// <summary>源文件在磁盘上不存在。</summary>
    SourceMissing,

    /// <summary>目标位置已经有文件或目录。</summary>
    DestinationExists,

    /// <summary>源和目标不在同一个卷上。</summary>
    CrossVolume,

    /// <summary>文件系统操作抛了异常（权限、被占用、磁盘满……）。</summary>
    IoError,

    /// <summary>异常没抛，但移动之后的目标位置仍然没有东西。</summary>
    Unknown,
}

/// <summary>
/// 一次文件系统移动的结果。
///
/// 刻意用 <see cref="Succeeded"/> 这个后置条件式的布尔，而不是「有没有抛异常」——
/// 见 <see cref="FileSystemFileMover"/> 上的说明。
/// </summary>
public sealed class FileMoveAttempt
{
    private FileMoveAttempt(
        bool succeeded,
        FileMoveFailureKind failure,
        string message,
        bool createdDirectory)
    {
        Succeeded = succeeded;
        Failure = failure;
        Message = message;
        CreatedDirectory = createdDirectory;
    }

    /// <summary>文件现在确实在新位置、而且旧位置确实没有了。</summary>
    public bool Succeeded { get; }

    /// <summary>失败原因（成功时是 <see cref="FileMoveFailureKind.None"/>）。</summary>
    public FileMoveFailureKind Failure { get; }

    /// <summary>给用户看的一句话。</summary>
    public string Message { get; }

    /// <summary>
    /// 这次移动顺手补建了目标父目录。
    ///
    /// 如实记下来的理由和恢复那边一样：这是一个【副作用】，
    /// 用户事后看目录结构时得能解释「这个空目录是哪来的」。
    /// </summary>
    public bool CreatedDirectory { get; }

    /// <summary>成功。</summary>
    public static FileMoveAttempt Success(bool createdDirectory) =>
        new(true, FileMoveFailureKind.None, "移动成功。", createdDirectory);

    /// <summary>失败。</summary>
    public static FileMoveAttempt FailureOf(
        FileMoveFailureKind failure,
        string message,
        bool createdDirectory = false) =>
        new(false, failure, message, createdDirectory);
}

/// <summary>
/// 把文件从一个路径搬到另一个路径的能力。
///
/// 单独抽成接口的唯一理由是【测试】：需要能注入一个「一定失败」的实现，
/// 去验证「移动失败时数据库一个字节都不写」。
/// </summary>
public interface IFileMover
{
    /// <summary>
    /// 搬。不抛异常，所有失败都在返回值里。
    ///
    /// 调用方必须已经确认过「目标不存在、源存在、同卷」——
    /// 但本实现【仍然会把这几条再查一遍】，因为它是最后一道防线。
    /// </summary>
    FileMoveAttempt Move(string sourcePath, string targetPath);
}

/// <summary>
/// <see cref="IFileMover"/> 的真实实现。和 <c>RestoreFileMover</c> 是同一个套路，
/// 理由也完全一样，这里只把【移动特有】的那几条写清楚。
///
/// ============================================================
/// 【用 File.Move 的两参数重载 —— 让「不覆盖」变成语言层面做不到】
/// ============================================================
/// <c>File.Move(source, destination)</c> 在目标已存在时【必定失败】（抛 IOException），
/// 没有 overwrite 开关可传。也就是说：即使上面的预检查被绕过，
/// 底层也不可能覆盖掉用户的文件。
/// ⚠️ 绝不使用 <c>File.Move(src, dst, overwrite: true)</c>。
///
/// ============================================================
/// 【判成败看后置条件，不看有没有抛异常】
/// ============================================================
/// 和清理 / 恢复那两边同样的道理：移动完，去磁盘上看
/// 「源还在不在、目标在不在」，才是唯一算数的判据。
/// 尤其在网络盘、被安全软件插手的目录上，抛了异常但文件其实已经过去了
/// （或者反过来）这种事是存在的。
///
/// ============================================================
/// 【为什么只搬文件，不搬目录】
/// ============================================================
/// V1.6 Step 2 的最小能力就是「搬一个音频文件」。
/// 搬目录是整包整理（Step 3+）的事，而且它的撤销语义完全不同
/// （Windows 把目录摊平进回收站，见 <c>OperationTypes.MoveDirectoryToRecycleBin</c>）。
/// 所以这里遇到一个目录路径会直接拒绝，而不是顺手 Directory.Move 一下。
/// </summary>
public sealed class FileSystemFileMover : IFileMover
{
    /// <inheritdoc />
    public FileMoveAttempt Move(string sourcePath, string targetPath)
    {
        // ---------- 1. 路径本身要站得住 ----------
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.InvalidPath, "源路径或目标路径为空。");
        }

        if (!Path.IsPathFullyQualified(sourcePath) || !Path.IsPathFullyQualified(targetPath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.InvalidPath, "源路径或目标路径不是有效的绝对路径。");
        }

        // ---------- 2. 绝不跨卷 ----------
        // 跨卷的 File.Move 底层是「复制 + 删除原件」：需要两倍空间、
        // 不再是原子操作、中途失败会留下半份文件。需求 §七 明确拒绝。
        try
        {
            if (!PathHelper.SameVolume(sourcePath, targetPath))
            {
                return FileMoveAttempt.FailureOf(
                    FileMoveFailureKind.CrossVolume, FileMoveMessages.CrossVolume);
            }
        }
        catch (Exception)
        {
            // SameVolume 内部要规范化路径，路径里有非法字符时它会抛。
            // 那种路径根本不可能被搬，按「路径不合法」报，不要让它炸出去。
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.InvalidPath, "源路径或目标路径不是有效的绝对路径。");
        }

        // ---------- 3. 目标位置绝不能已经有东西 ----------
        // 文件、目录都算占用。而且【不区分「是不是同一个文件」】——
        // 程序没有资格替用户判断「这两个是一样的，覆盖掉没关系」。
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.DestinationExists, FileMoveMessages.TargetExists);
        }

        // ---------- 4. 源必须真的在，而且必须是一个【文件】 ----------
        if (Directory.Exists(sourcePath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.InvalidPath, "源路径是一个目录；本能力只搬文件，不搬目录。");
        }

        if (!File.Exists(sourcePath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.SourceMissing, "源文件在磁盘上不存在。");
        }

        // ---------- 5. 必要时补建目标父目录 ----------
        var createdDirectory = false;

        try
        {
            var parent = Path.GetDirectoryName(targetPath);

            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                Directory.CreateDirectory(parent);
                createdDirectory = true;
            }
        }
        catch (Exception exception)
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.IoError, exception.Message, createdDirectory);
        }

        // ---------- 6. 真正的动作 ----------
        try
        {
            File.Move(sourcePath, targetPath);
        }
        catch (Exception exception)
        {
            return FileMoveAttempt.FailureOf(Describe(exception), exception.Message, createdDirectory);
        }

        // ---------- 7. 以后置条件为准 ----------
        if (File.Exists(sourcePath) || !File.Exists(targetPath))
        {
            return FileMoveAttempt.FailureOf(
                FileMoveFailureKind.Unknown,
                "移动之后的结果与预期不符（源文件仍然存在，或目标位置没有文件）。",
                createdDirectory);
        }

        return FileMoveAttempt.Success(createdDirectory);
    }

    private static FileMoveFailureKind Describe(Exception exception) => exception switch
    {
        UnauthorizedAccessException => FileMoveFailureKind.IoError,
        IOException => FileMoveFailureKind.IoError,
        NotSupportedException => FileMoveFailureKind.InvalidPath,
        ArgumentException => FileMoveFailureKind.InvalidPath,
        _ => FileMoveFailureKind.Unknown,
    };
}
