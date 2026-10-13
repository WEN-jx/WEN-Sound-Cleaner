using System.Security.Cryptography;
using WENSoundCleaner.Core.Hashing;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 流式 SHA-256 的测试。
///
/// 重点验证两件事：
///   1. 结果必须和「一次性哈希整个字节数组」完全一致（正确性）；
///   2. 用很小的缓冲区（强迫分很多次读取）算出来的结果也必须一致（证明流式拼接没写错）。
/// </summary>
public class FileHasherTests
{
    [Fact]
    public void ComputeSha256_EmptyFile_MatchesKnownValue()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("empty.wav", sizeInBytes: 0);

        var hash = FileHasher.ComputeSha256(path);

        // 空内容的 SHA-256 是一个固定值
        Assert.Equal(
            "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855",
            hash);
    }

    [Fact]
    public void ComputeSha256_ReturnsUppercaseHexOf64Chars()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("a.wav", sizeInBytes: 1234, fill: 7);

        var hash = FileHasher.ComputeSha256(path);

        Assert.Equal(64, hash.Length);
        Assert.Equal(hash.ToUpperInvariant(), hash);
        Assert.All(hash, c => Assert.True(char.IsAsciiHexDigit(c)));
    }

    [Fact]
    public void ComputeSha256_MatchesOneShotHash()
    {
        using var directory = new TempDirectory();

        var content = new byte[300_000];
        Random.Shared.NextBytes(content);
        var path = directory.CreateFile("big.wav", sizeInBytes: content.Length);
        File.WriteAllBytes(path, content);

        var expected = Convert.ToHexString(SHA256.HashData(content));
        var actual = FileHasher.ComputeSha256(path);

        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// 缓冲区故意开得极小（只有 7 字节），强迫 300KB 的文件分四万多次读取。
    /// 如果流式拼接有任何 off-by-one，这里一定会对不上。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(4096)]
    [InlineData(FileHasher.DefaultBufferSize)]
    public void ComputeSha256_DifferentBufferSizes_ProduceSameHash(int bufferSize)
    {
        using var directory = new TempDirectory();

        var content = new byte[100_000];
        Random.Shared.NextBytes(content);
        var path = directory.CreateFile("a.wav", sizeInBytes: content.Length);
        File.WriteAllBytes(path, content);

        var expected = Convert.ToHexString(SHA256.HashData(content));
        var actual = FileHasher.ComputeSha256(path, bufferSize);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ComputeSha256_IdenticalContent_ProducesSameHash()
    {
        using var directory = new TempDirectory();

        var a = directory.CreateFile("a.wav", sizeInBytes: 5000, fill: 42);
        var b = directory.CreateFile(Path.Combine("sub", "b.flac"), sizeInBytes: 5000, fill: 42);

        Assert.Equal(FileHasher.ComputeSha256(a), FileHasher.ComputeSha256(b));
    }

    [Fact]
    public void ComputeSha256_DifferentContent_ProducesDifferentHash()
    {
        using var directory = new TempDirectory();

        var a = directory.CreateFile("a.wav", sizeInBytes: 5000, fill: 1);
        var b = directory.CreateFile("b.wav", sizeInBytes: 5000, fill: 2);

        Assert.NotEqual(FileHasher.ComputeSha256(a), FileHasher.ComputeSha256(b));
    }

    /// <summary>内容相同但文件名不同，Hash 必须相同 —— 这正是查重能工作的前提。</summary>
    [Fact]
    public void ComputeSha256_SameContentDifferentName_SameHash()
    {
        using var directory = new TempDirectory();

        var a = directory.CreateFile("kick_01.wav", sizeInBytes: 2048, fill: 9);
        var b = directory.CreateFile("kick_copy_final.wav", sizeInBytes: 2048, fill: 9);

        Assert.Equal(FileHasher.ComputeSha256(a), FileHasher.ComputeSha256(b));
    }

    [Fact]
    public void ComputeSha256_MissingFile_Throws()
    {
        using var directory = new TempDirectory();

        Assert.Throws<FileNotFoundException>(
            () => FileHasher.ComputeSha256(directory.Combine("nope.wav")));
    }

    [Fact]
    public void ComputeSha256_EmptyPath_Throws()
    {
        Assert.Throws<ArgumentException>(() => FileHasher.ComputeSha256("   "));
    }

    [Fact]
    public void ComputeSha256_InvalidBufferSize_Throws()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("a.wav");

        Assert.Throws<ArgumentOutOfRangeException>(() => FileHasher.ComputeSha256(path, 0));
    }

    /// <summary>文件被别的程序独占打开时，读取必须失败并抛异常，而不是算出一个错的 Hash。</summary>
    [Fact]
    public void ComputeSha256_LockedFile_Throws()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("locked.wav", sizeInBytes: 4096);

        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => FileHasher.ComputeSha256(path));
    }

    [Fact]
    public void ComputeSha256_Cancelled_Throws()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("a.wav", sizeInBytes: 200_000);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => FileHasher.ComputeSha256(path, 4096, cancellation.Token));
    }

    /// <summary>算 Hash 只能读文件，绝对不能修改它。</summary>
    [Fact]
    public void ComputeSha256_DoesNotModifyFile()
    {
        using var directory = new TempDirectory();
        var path = directory.CreateFile("a.wav", sizeInBytes: 3000, fill: 5);

        var beforeLength = new FileInfo(path).Length;
        var beforeTime = File.GetLastWriteTimeUtc(path);
        var beforeBytes = File.ReadAllBytes(path);

        FileHasher.ComputeSha256(path);

        Assert.Equal(beforeLength, new FileInfo(path).Length);
        Assert.Equal(beforeTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(beforeBytes, File.ReadAllBytes(path));
    }
}
