using System.Buffers;
using System.Security.Cryptography;

namespace WENSoundCleaner.Core.Hashing;

/// <summary>
/// 流式计算文件的 SHA-256。
///
/// ============================================================
/// 【为什么不能用 File.ReadAllBytes】
/// ============================================================
/// 一个音频文件几百 MB 很常见，一个音效库里有几万个这样的文件。
/// File.ReadAllBytes 会把整个文件读进内存 —— 算 33 万个文件时，
/// 只要碰到几个大文件，内存就会飙到几个 GB。
///
/// 这里用 IncrementalHash（增量哈希）+ 一块 1 MB 的复用缓冲区：
/// 每次只读 1 MB，喂给哈希器，然后这块内存就被下一轮覆盖。
/// 无论文件多大，占用的内存都固定在 1 MB 左右。
///
/// 缓冲区从 ArrayPool 借，用完归还，避免每个文件都新分配 1 MB 造成 GC 压力。
/// </summary>
public static class FileHasher
{
    /// <summary>默认的读取缓冲区大小：1 MB。</summary>
    public const int DefaultBufferSize = 1024 * 1024;

    /// <summary>
    /// 计算文件的 SHA-256，返回大写十六进制字符串（64 个字符）。
    ///
    /// 如果文件正在被别的程序写入，打开会失败并抛出异常 ——
    /// 这是刻意的：宁可报错让上层记下来，也不要读到一个「算到一半」的哈希。
    /// </summary>
    /// <param name="filePath">文件完整路径。</param>
    /// <param name="cancellationToken">取消令牌。每读一块检查一次，取消能及时生效。</param>
    public static string ComputeSha256(string filePath, CancellationToken cancellationToken = default)
        => ComputeSha256(filePath, DefaultBufferSize, cancellationToken);

    /// <summary>计算文件的 SHA-256，可自定义缓冲区大小（测试里会用到小缓冲区）。</summary>
    public static string ComputeSha256(string filePath, int bufferSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (bufferSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "缓冲区大小必须大于 0。");
        }

        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 0,                 // 不用 FileStream 自己的缓冲，直接读进下面借来的缓冲区
            FileOptions.SequentialScan);   // 告诉系统这是顺序读取，它就能提前预读

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, bufferSize)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
