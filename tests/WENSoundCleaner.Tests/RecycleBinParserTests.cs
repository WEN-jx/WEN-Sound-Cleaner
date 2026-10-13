using System.Text;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// <see cref="RecycleBinParser"/> 的测试。
///
/// ============================================================
/// 【这一组测试的字节是从真实回收站里 dump 出来的】
/// ============================================================
/// 下面的 <c>RealDump...</c> 常量不是「按文档编的」，
/// 而是在本机（Windows 11 / NT 10.0.22621）真的把文件送进回收站之后，
/// 把生成的 $I 原样 dump 出来的十六进制。
///
/// 这样做的好处是：解析器如果和【真实】格式差一个字节，这里立刻变红；
/// 而如果只是和我们自己编的格式对得上，那测试就是自说自话。
///
/// 三个样本覆盖了三种情况：
///   · 普通 ASCII 路径、1234 字节的文件
///   · 带中文 / 希腊字母 / 欧元符号的路径（验证 UTF-16LE 不被搞坏）
///   · 目录条目（大小为 0、文件名没有扩展名）
/// </summary>
public sealed class RecycleBinParserTests
{
    private const string Sid = "S-1-5-21-2639584568-3529496401-3291523829-1034";

    private const string BinFolder = @"E:\$Recycle.Bin\" + Sid + @"\";

    /// <summary>真实 dump：1234 字节的 .wav，原始路径 44 个可见字符。</summary>
    private const string RealDumpWavHex =
        "0200000000000000D204000000000000A0E136B8F14FDD012D00000045003A00" +
        "5C005700530043002D005300740061006700650038002D00500072006F006200" +
        "65002D00390032003400320062003000360039005C00700072006F0062006500" +
        "2D0061006C007000680061002E007700610076000000";

    /// <summary>真实 dump：64 字节，路径里有中文 / Ω / €。</summary>
    private const string RealDumpUnicodeHex =
        "02000000000000004000000000000000602051B8F14FDD012B00000045003A00" +
        "5C005700530043002D005300740061006700650038002D00500072006F006200" +
        "65002D00390032003400320062003000360039005C00A2634B6D2D002D4E8765" +
        "2D00A9032D00AC202E007700610076000000";

    /// <summary>真实 dump：目录条目，大小 0，名字没有扩展名。</summary>
    private const string RealDumpDirectoryHex =
        "02000000000000000000000000000000C09265B8F14FDD012A00000045003A00" +
        "5C005700530043002D005300740061006700650038002D00500072006F006200" +
        "65002D00390032003400320062003000360039005C00700072006F0062006500" +
        "2D007300750062006400690072000000";

    private const string WavOriginalPath = @"E:\WSC-Stage8-Probe-9242b069\probe-alpha.wav";

    private const string UnicodeOriginalPath = @"E:\WSC-Stage8-Probe-9242b069\探测-中文-Ω-€.wav";

    private const string DirectoryOriginalPath = @"E:\WSC-Stage8-Probe-9242b069\probe-subdir";

    /// <summary>真实 dump 里记录的 FILETIME。本机实测值。</summary>
    private const long WavDeletedTicks = 134351463487300000L;

    private static readonly RecycleBinParser Parser = new();

    // ================================================================
    // 真实 dump：正常解析
    // ================================================================

    [Fact]
    public void Parse_RealDump_ReadsEveryField()
    {
        var result = ParseReal(RealDumpWavHex, "$IC78RVT.wav");

        Assert.True(result.Succeeded, result.Message);

        var item = result.Item!;

        Assert.Equal(RecycleBinParser.Version2, item.Version);
        Assert.Equal(1234L, item.FileSize);
        Assert.Equal(WavOriginalPath, item.OriginalPath);
        Assert.Equal(@"E:\", item.RecycleBinVolume);
    }

    [Fact]
    public void Parse_RealDump_RecycleBinIdIsTheMetadataFileName()
    {
        var result = ParseReal(RealDumpWavHex, "$IC78RVT.wav");

        // Id 用 $I 的文件名，而不是随机后缀 —— 这样它能同时定位 $I 和 $R。
        Assert.Equal("$IC78RVT.wav", result.Item!.RecycleBinId);
        Assert.Equal(BinFolder + "$IC78RVT.wav", result.Item.MetadataPath);
    }

    [Fact]
    public void Parse_RealDump_PairsTheDataFileByReplacingOnlyTheFirstTwoCharacters()
    {
        var result = ParseReal(RealDumpWavHex, "$IC78RVT.wav");

        // $R 的名字里【没有】原始文件名，只有随机后缀和扩展名。
        Assert.Equal(BinFolder + "$RC78RVT.wav", result.Item!.DataPath);
        Assert.DoesNotContain("probe-alpha", result.Item.DataPath, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RealDump_LengthInvariantHolds()
    {
        var bytes = Hex(RealDumpWavHex);

        // 实测恒等式：文件长度 == 28 + 2 × 路径字符数（字符数含结尾 NUL）。
        var charCount = BitConverter.ToInt32(bytes, RecycleBinParser.PathLengthFieldOffset);

        Assert.Equal(45, charCount);
        Assert.Equal(RecycleBinParser.HeaderSizeV2 + (charCount * 2), bytes.Length);
        Assert.Equal(118, bytes.Length);
    }

    [Fact]
    public void Parse_RealDump_CharCountIncludesTheTerminatingNul()
    {
        var bytes = Hex(RealDumpWavHex);
        var charCount = BitConverter.ToInt32(bytes, RecycleBinParser.PathLengthFieldOffset);

        // 这是最容易写错的一处：44 个【可见】字符，字段值是 45。
        // 按可见字符数去解析就会少读两个字节，并且把长度恒等式算错。
        Assert.Equal(44, WavOriginalPath.Length);
        Assert.Equal(WavOriginalPath.Length + 1, charCount);
    }

    [Fact]
    public void Parse_RealDump_DeletionTimeIsAUtcFileTime()
    {
        var result = ParseReal(RealDumpWavHex, "$IC78RVT.wav");
        var item = result.Item!;

        Assert.Equal(WavDeletedTicks, BitConverter.ToInt64(Hex(RealDumpWavHex), 16));

        // FILETIME → DateTime → FILETIME 必须分毫不差。
        Assert.Equal(WavDeletedTicks, item.DeletedTime.ToFileTimeUtc());

        // 界面上要显示本地时间，所以 Kind 必须是 Local。
        Assert.Equal(DateTimeKind.Local, item.DeletedTime.Kind);

        // 绝对时刻（与机器时区无关）：本机实测 17:05:48.730（UTC+8）。
        Assert.Equal(
            new DateTime(2026, 9, 29, 9, 5, 48, 730, DateTimeKind.Utc),
            item.DeletedTime.ToUniversalTime());
    }

    /// <summary>
    /// 【这条测试守的是一个不报错的 bug】
    ///
    /// $I 里存的是 FILETIME（从 1601 年起算），而 .NET 的 DateTime.Ticks
    /// 从 0001 年起算，两者正好差 1600 年。
    /// 直接把 FILETIME 塞进 new DateTime(ticks, ...) 不会抛异常、不会为 null，
    /// 只会得到一个 0426 年的时间 —— 这个 bug 在 Stage 8 里被本测试抓到过一次。
    /// </summary>
    [Fact]
    public void Parse_RealDump_FileTimeIsNotConfusedWithDateTimeTicks()
    {
        var fileTime = BitConverter.ToInt64(Hex(RealDumpWavHex), 16);
        var expectedUtc = new DateTime(2026, 9, 29, 9, 5, 48, 730, DateTimeKind.Utc);

        // 两个数字相差正好 1600 年，绝不会相等。
        Assert.NotEqual(expectedUtc.Ticks, fileTime);
        Assert.Equal(RecycleBinParser.FileTimeEpochTicks, expectedUtc.Ticks - fileTime);

        // 走正确的换算才得到 2026 年；直接当 Ticks 用会得到 0426 年。
        Assert.Equal(2026, DateTime.FromFileTimeUtc(fileTime).Year);
        Assert.Equal(426, new DateTime(fileTime, DateTimeKind.Utc).Year);
    }

    [Fact]
    public void Parse_RealDump_UnicodePathRoundTrips()
    {
        var result = ParseReal(RealDumpUnicodeHex, "$I6QRIN2.wav");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(UnicodeOriginalPath, result.Item!.OriginalPath);
        Assert.Equal(64L, result.Item.FileSize);
    }

    [Fact]
    public void Parse_RealDump_DirectoryEntry_HasZeroSizeAndNoExtension()
    {
        var result = ParseReal(RealDumpDirectoryHex, "$ILAJ6ZP");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0L, result.Item!.FileSize);
        Assert.Equal(DirectoryOriginalPath, result.Item.OriginalPath);

        // 目录条目没有扩展名，配对规则照样成立。
        Assert.Equal(BinFolder + "$RLAJ6ZP", result.Item.DataPath);
    }

    // ================================================================
    // 最强的一条：我们造的 fixture 必须和真实 dump 逐字节相同
    // ================================================================

    [Theory]
    [InlineData(RealDumpWavHex, "$IC78RVT.wav", WavOriginalPath)]
    [InlineData(RealDumpUnicodeHex, "$I6QRIN2.wav", UnicodeOriginalPath)]
    [InlineData(RealDumpDirectoryHex, "$ILAJ6ZP", DirectoryOriginalPath)]
    public void BuildMetadata_ReproducesTheRealDumpByteForByte(
        string realHex, string metadataFileName, string originalPath)
    {
        var real = Hex(realHex);
        var ticks = BitConverter.ToInt64(real, 16);
        var size = BitConverter.ToInt64(real, 8);

        var rebuilt = RecycleBinFixture.BuildMetadata(
            version: RecycleBinParser.Version2,
            fileSize: size,
            deletedFileTimeTicksUtc: ticks,
            originalPath: originalPath);

        // 逐字节相同 —— 这一条同时钉死了：
        //   头部长度 28、各字段偏移、字符数含 NUL、UTF-16LE、结尾 NUL。
        Assert.Equal(real.Length, rebuilt.Length);
        Assert.Equal(Convert.ToHexString(real), Convert.ToHexString(rebuilt));

        // 顺带确认「$I 的名字 → $R 的名字」这条规则在真实文件名上也成立。
        Assert.Equal(
            "$R" + metadataFileName[2..],
            RecycleBinLayout.TryToDataFileName(metadataFileName));
    }

    // ================================================================
    // 失败路径：每一种「不可信」都必须是显式原因
    // ================================================================

    [Fact]
    public void Parse_TooShort_IsRejected()
    {
        var result = RecycleBinParser.Parse(new byte[10], BinFolder + "$IAAAAAA.wav");

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleBinParseFailure.TooShort, result.Failure);
    }

    [Fact]
    public void Parse_UnknownVersion_IsRejected()
    {
        var bytes = Hex(RealDumpWavHex);
        BitConverter.TryWriteBytes(bytes.AsSpan(0), 99L);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.UnsupportedVersion, result.Failure);
    }

    [Fact]
    public void Parse_TruncatedFile_IsRejected()
    {
        var bytes = Hex(RealDumpWavHex)[..100];

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.LengthMismatch, result.Failure);
    }

    [Fact]
    public void Parse_TamperedCharCount_IsRejected()
    {
        var bytes = Hex(RealDumpWavHex);
        BitConverter.TryWriteBytes(bytes.AsSpan(RecycleBinParser.PathLengthFieldOffset), 46);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.LengthMismatch, result.Failure);
    }

    [Fact]
    public void Parse_AbsurdCharCount_IsRejectedWithoutOverflowing()
    {
        var bytes = Hex(RealDumpWavHex);

        // 一个被改坏成 0x7FFFFFFF 的字段乘 2 就会溢出成负数。
        BitConverter.TryWriteBytes(bytes.AsSpan(RecycleBinParser.PathLengthFieldOffset), int.MaxValue);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.LengthMismatch, result.Failure);
    }

    [Fact]
    public void Parse_EmptyPath_IsRejected()
    {
        // 路径字段只有一个 NUL（也就是「空字符串 + 结尾 NUL」），长度恒等式仍然成立，
        // 所以它会走到「路径是空的」这一条，而不是被长度检查挡掉。
        var bytes = new byte[RecycleBinParser.HeaderSizeV2 + 2];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), RecycleBinParser.Version2);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), 10L);
        BitConverter.TryWriteBytes(bytes.AsSpan(16), WavDeletedTicks);
        BitConverter.TryWriteBytes(bytes.AsSpan(RecycleBinParser.PathLengthFieldOffset), 1);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.PathEmpty, result.Failure);
    }

    [Fact]
    public void Parse_RelativePath_IsRejected()
    {
        var bytes = RecycleBinFixture.BuildMetadata(2, 10, WavDeletedTicks, @"some\relative\file.wav");

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.PathNotFullyQualified, result.Failure);
    }

    [Fact]
    public void Parse_PathWithInteriorNul_IsRejected()
    {
        var path = @"E:\a" + '\0' + @"b.wav";
        var bytes = RecycleBinFixture.BuildMetadata(2, 10, WavDeletedTicks, path);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.PathContainsNul, result.Failure);
    }

    [Fact]
    public void Parse_PathOnAnotherVolume_IsRejected()
    {
        // $I 在 E: 上，记录的原始路径却在 D: —— 元数据被改过或者放错了位置。
        var bytes = RecycleBinFixture.BuildMetadata(2, 10, WavDeletedTicks, @"D:\SFX\a.wav");

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.VolumeMismatch, result.Failure);
    }

    [Fact]
    public void Parse_NegativeSize_IsRejected()
    {
        var bytes = Hex(RealDumpWavHex);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), -1L);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.InvalidSize, result.Failure);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public void Parse_ImpossibleDeletionTime_IsRejected(long ticks)
    {
        var bytes = Hex(RealDumpWavHex);
        BitConverter.TryWriteBytes(bytes.AsSpan(16), ticks);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IC78RVT.wav");

        Assert.Equal(RecycleBinParseFailure.InvalidDeletedTime, result.Failure);
    }

    [Fact]
    public void Parse_MetadataNameWithoutTheIPrefix_IsRejected()
    {
        var bytes = Hex(RealDumpWavHex);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "not-an-I-file.wav");

        Assert.Equal(RecycleBinParseFailure.InvalidMetadataName, result.Failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_BlankMetadataPath_IsRejected(string metadataPath)
    {
        var result = RecycleBinParser.Parse(Hex(RealDumpWavHex), metadataPath);

        Assert.Equal(RecycleBinParseFailure.MetadataMissing, result.Failure);
    }

    // ================================================================
    // 版本 1：本机没有样本，所以只能造，而且要求更严
    // ================================================================

    [Fact]
    public void Parse_Version1_UsesA24ByteHeaderAndNulTerminatedPath()
    {
        var bytes = RecycleBinFixture.BuildMetadata(1, 4096, WavDeletedTicks, WavOriginalPath);

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(RecycleBinParser.Version1, result.Item!.Version);
        Assert.Equal(4096L, result.Item.FileSize);
        Assert.Equal(WavOriginalPath, result.Item.OriginalPath);
        Assert.Equal(RecycleBinParser.HeaderSizeV1 + ((WavOriginalPath.Length + 1) * 2), bytes.Length);
    }

    [Fact]
    public void Parse_Version1_WithoutTrailingNul_IsRejected()
    {
        var bytes = RecycleBinFixture.BuildMetadata(1, 4096, WavDeletedTicks, WavOriginalPath);
        bytes[^1] = 0x41;
        bytes[^2] = 0x00;

        var result = RecycleBinParser.Parse(bytes, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.LengthMismatch, result.Failure);
    }

    [Fact]
    public void Parse_Version1_WithOddRemainder_IsRejected()
    {
        var bytes = RecycleBinFixture.BuildMetadata(1, 4096, WavDeletedTicks, WavOriginalPath);
        var truncated = bytes[..^1];

        var result = RecycleBinParser.Parse(truncated, BinFolder + "$IAAAAAA.wav");

        Assert.Equal(RecycleBinParseFailure.LengthMismatch, result.Failure);
    }

    // ================================================================
    // TryParse：从磁盘真的读一次
    // ================================================================

    [Fact]
    public void TryParse_ReadsARealFileFromDisk()
    {
        using var temp = new TempDirectory();
        var binFolder = temp.CreateSubdirectory("bin");
        var originalPath = Path.Combine(temp.Root, "audio", "alpha.wav");
        var content = new byte[1234];
        var deletedTime = new DateTime(2026, 9, 29, 17, 5, 48, 730, DateTimeKind.Local);

        var entry = RecycleBinFixture.WriteEntry(binFolder, originalPath, content, deletedTime, suffix: "C78RVT");

        var result = Parser.TryParse(entry.MetadataPath);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(originalPath, result.Item!.OriginalPath);
        Assert.Equal(1234L, result.Item.FileSize);
        Assert.Equal(entry.DataPath, result.Item.DataPath);

        // 从磁盘读出来的和直接解析字节必须完全一致。
        var fromBytes = RecycleBinParser.Parse(File.ReadAllBytes(entry.MetadataPath), entry.MetadataPath);
        Assert.Equal(fromBytes.Item!.OriginalPath, result.Item.OriginalPath);
        Assert.Equal(fromBytes.Item.DeletedTime, result.Item.DeletedTime);
    }

    [Fact]
    public void TryParse_MissingFile_IsReportedAsMetadataMissing()
    {
        using var temp = new TempDirectory();
        var missing = Path.Combine(temp.Root, "bin", "$IAAAAAA.wav");

        var result = Parser.TryParse(missing);

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleBinParseFailure.MetadataMissing, result.Failure);
    }

    [Fact]
    public void TryParse_DirectoryInsteadOfFile_IsReportedAsMetadataMissing()
    {
        using var temp = new TempDirectory();
        var directory = temp.CreateSubdirectory("$IAAAAAA.wav");

        var result = Parser.TryParse(directory);

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleBinParseFailure.MetadataMissing, result.Failure);
    }

    [Theory]
    [InlineData(RecycleBinParseFailure.MetadataMissing)]
    [InlineData(RecycleBinParseFailure.LengthMismatch)]
    [InlineData(RecycleBinParseFailure.VolumeMismatch)]
    [InlineData(RecycleBinParseFailure.PathNotFullyQualified)]
    public void Describe_EveryFailureHasAHumanReadableMessage(RecycleBinParseFailure failure)
    {
        var message = RecycleBinParseResult.Describe(failure);

        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.NotEqual(failure.ToString(), message);
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static RecycleBinParseResult ParseReal(string hex, string metadataFileName) =>
        RecycleBinParser.Parse(Hex(hex), BinFolder + metadataFileName);

    private static byte[] Hex(string hex)
    {
        var clean = hex.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        Assert.Equal(0, clean.Length % 2);

        var bytes = new byte[clean.Length / 2];

        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
        }

        return bytes;
    }
}
