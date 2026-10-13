namespace WENSoundCleaner.Core.Merge;

/// <summary>一次文件复制的结果。</summary>
/// <param name="Succeeded">是否成功。</param>
/// <param name="BytesCopied">实际写过去的字节数（失败时是 0）。</param>
/// <param name="FailureMessage">失败原因（中文，可直接显示）。</param>
public sealed record MergeCopyResult(bool Succeeded, long BytesCopied, string? FailureMessage)
{
    /// <summary>成功。</summary>
    public static MergeCopyResult Ok(long bytes) => new(true, bytes, null);

    /// <summary>失败。</summary>
    public static MergeCopyResult Fail(string message) => new(false, 0, message);
}

/// <summary>
/// 把源文件复制到目标位置的能力。
///
/// ============================================================
/// 【为什么要有这个接口】
/// ============================================================
/// 和 <c>IRecycleBinService</c> 同一个理由：把「真的会写用户磁盘」的那一步
/// 收成一个方法，测试就能用它覆盖「目标已存在 / 磁盘满 / 没有权限」这些
/// 现实里一定会遇到的失败，而不用真的去制造磁盘满。
///
/// ============================================================
/// 【实现者必须遵守的两条】
/// ============================================================
///   1. 目标已经存在时【必须失败】。绝不覆盖 ——
///      合并这一层讨论的是「两个音效包的关系」，
///      它没有资格替用户决定「目标包里那个同名文件可以扔掉」。
///   2. 目标目录不存在时【必须自己建出来】。合并是按相对路径还原
///      目录结构的，目标包里那条子目录很可能还不存在。
/// </summary>
public interface IMergeFileCopier
{
    /// <summary>把 <paramref name="sourcePath"/> 复制到 <paramref name="targetPath"/>。</summary>
    MergeCopyResult Copy(string sourcePath, string targetPath);
}

/// <summary>
/// <see cref="IMergeFileCopier"/> 的真实实现。
///
/// ⚠️ 这里【没有】任何删除能力，而且复制用的是
/// <c>File.Copy(source, target, overwrite: false)</c> 那个重载 ——
/// 「覆盖」这个选项在语言层面就传不进来。
/// </summary>
public sealed class MergeFileCopier : IMergeFileCopier
{
    /// <inheritdoc />
    public MergeCopyResult Copy(string sourcePath, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        try
        {
            if (!File.Exists(sourcePath))
            {
                return MergeCopyResult.Fail("源文件在磁盘上已经不存在。");
            }

            // 语言层面就没有覆盖开关：这个重载的第三参数写死 false。
            // 传 true 的话「绝不覆盖目标包里已有的文件」这条规矩就没了。
            if (File.Exists(targetPath))
            {
                return MergeCopyResult.Fail("目标位置已经有同名文件，未覆盖。");
            }

            var directory = Path.GetDirectoryName(targetPath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(sourcePath, targetPath, overwrite: false);

            return MergeCopyResult.Ok(new FileInfo(targetPath).Length);
        }
        catch (Exception exception)
        {
            return MergeCopyResult.Fail(Describe(exception));
        }
    }

    /// <summary>把异常翻成一句用户看得懂的话。</summary>
    public static string Describe(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "没有权限访问这个位置。",
        DirectoryNotFoundException => "目标文件夹不存在，而且没能建出来。",
        PathTooLongException => "路径太长，Windows 处理不了。",
        IOException io when io.Message.Contains("space", StringComparison.OrdinalIgnoreCase)
            => "磁盘空间不足。",
        IOException io when io.Message.Contains("being used", StringComparison.OrdinalIgnoreCase)
            => "文件正被其它程序占用。",
        IOException io => $"读写失败：{io.Message}",
        _ => $"复制失败：{exception.Message}",
    };
}
