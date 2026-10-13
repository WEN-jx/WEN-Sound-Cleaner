// 【必须显式写】这个文件同时被 WENSoundCleaner.Tests（net10.0）和
// WENSoundCleaner.UiTests（net10.0-windows + UseWPF）以链接方式编译。
// WPF 项目的隐式 using 集合里【没有】System.IO，
// 少这一行链接过去就会一片 CS0103（Path / Directory / File 全都不存在）。
// 对 net10.0 那个项目来说这一行只是重复了隐式导入，不产生任何警告。
using System.IO;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 测试专用的临时目录。测试结束后整个删掉，不会碰到任何真实音频库。
/// </summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Root = Path.Combine(
            Path.GetTempPath(),
            "WENSoundCleanerTests",
            "scan-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Root);
    }

    /// <summary>临时根目录。</summary>
    public string Root { get; }

    /// <summary>创建（或获取）一个子目录，返回完整路径。</summary>
    public string CreateSubdirectory(string relativePath)
    {
        var fullPath = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    /// <summary>
    /// 创建一个文件。默认 1024 字节，内容用 <paramref name="fill"/> 填充，
    /// 方便让不同文件拥有不同的内容（Stage 4 算 Hash 时会用到）。
    /// </summary>
    public string CreateFile(
        string relativePath,
        int sizeInBytes = 1024,
        DateTime? lastWriteTime = null,
        byte fill = 0)
    {
        var fullPath = Path.Combine(Root, relativePath);
        var directory = Path.GetDirectoryName(fullPath);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var content = new byte[sizeInBytes];
        if (fill != 0)
        {
            Array.Fill(content, fill);
        }

        File.WriteAllBytes(fullPath, content);

        if (lastWriteTime.HasValue)
        {
            File.SetLastWriteTime(fullPath, lastWriteTime.Value);
        }

        return fullPath;
    }

    /// <summary>
    /// 用给定的字节内容创建文件。
    ///
    /// 专门用来制造「只差 1 个字节」这类精确场景 ——
    /// 用 <see cref="CreateFile"/> 只能整份填充同一个字节，
    /// 造不出「除了最后一个字节以外全都一样」的两个文件。
    /// </summary>
    public string CreateFileFromBytes(string relativePath, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.Combine(Root, relativePath);
        var directory = Path.GetDirectoryName(fullPath);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(fullPath, content);
        return fullPath;
    }

    /// <summary>把相对路径拼成完整路径（不创建任何东西）。</summary>
    public string Combine(string relativePath) => Path.Combine(Root, relativePath);

    public void Dispose()
    {
        // 走 RealDelete 而不是 Directory.Delete：这台机器上后者会把整棵目录树
        // 搬进 Windows 回收站（详见 RealDelete 上的实测表），
        // 于是每次跑测试都在往回收站里倒几百 MB，磁盘空间一点没释放。
        RealDelete.DirectoryTree(Root);
    }
}
