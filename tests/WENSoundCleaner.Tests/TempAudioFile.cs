// 和 TempDatabase 一样，这个文件也会被 link 进 WPF 测试项目，
// 那边没有隐式 System.IO，必须显式写。
using System.IO;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 一个临时音频文件。每个实例在自己的临时目录里，销毁时整个目录真正删掉。
///
/// 用 <see cref="RealDelete"/> 而不是 <c>File.Delete</c>：
/// 这台机器上的安全软件会把删除重定向到回收站，
/// 那样测试就会往用户的回收站里堆垃圾（实测积过 18 万个条目）。
/// </summary>
internal sealed class TempAudioFile : IDisposable
{
    private TempAudioFile(string rootDirectory, string path)
    {
        RootDirectory = rootDirectory;
        Path = path;
    }

    /// <summary>这个文件所在的临时目录。</summary>
    public string RootDirectory { get; }

    /// <summary>文件的完整路径。</summary>
    public string Path { get; }

    /// <summary>建一个临时音频文件，内容就是给定的字节。</summary>
    public static TempAudioFile Create(string extension, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        var root = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "WENSoundCleanerAudioTests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);

        var path = System.IO.Path.Combine(root, "sample" + extension);
        File.WriteAllBytes(path, bytes);

        return new TempAudioFile(root, path);
    }

    public void Dispose()
    {
        RealDelete.DirectoryTree(RootDirectory);
    }
}
