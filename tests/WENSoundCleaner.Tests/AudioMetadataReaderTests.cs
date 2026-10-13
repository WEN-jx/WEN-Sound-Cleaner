using WENSoundCleaner.Core.Metadata;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 音频文件头解析器的测试。
///
/// ============================================================
/// 【为什么自己造字节，而不是塞几个真音频文件进仓库】
/// ============================================================
/// 真音频文件的问题不是大小，是【说不清】：一个 wav 测出来 44100 Hz，
/// 你没法一眼看出这个 44100 是解析器算对的，还是碰巧蒙对的。
/// 自己造字节，每个字段的值都是测试里写死的常量，
/// 断言就能精确到「读出来的必须正好是 44100」。
///
/// 而且这样才能造出真实文件很难摆出来的情况：
/// 扩展名说是 .wav 其实是 MP3、ID3 标签特别长、带 CRC 的帧、
/// 截断到只剩一半的文件头。
///
/// ============================================================
/// 【这些测试同时在守一条安全底线】
/// ============================================================
/// 解析器必须【只读】。测试里会对比读之前和读之后的文件字节 ——
/// 一旦哪天有人在解析路径上加了写操作，这里会立刻红。
/// </summary>
public class AudioMetadataReaderTests
{
    // ============================================================
    // WAV
    // ============================================================
    [Fact]
    public void Wav_ReadsAllSixFields()
    {
        using var file = TempAudioFile.Create(
            ".wav",
            AudioHeaderBuilder.Wav(
                channels: 2,
                sampleRate: 44_100,
                bitsPerSample: 16,
                dataBytes: 176_400));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("WAV", metadata.Format);
        Assert.Equal(2, metadata.Channels);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.Equal(16, metadata.BitDepth);

        // dataBytes / byteRate = 176400 / 176400 = 1 秒
        Assert.NotNull(metadata.Duration);
        Assert.Equal(1.0, metadata.Duration!.Value, precision: 3);

        // PCM 比特率 = 采样率 × 位深 × 声道 = 44100×16×2 = 1411200 bps = 1411 kbps
        Assert.Equal(1411, metadata.Bitrate);
    }

    [Fact]
    public void Wav_HandlesExtraChunksBeforeFmt()
    {
        // 真实 WAV 里 fmt 前面常有一个 "LIST" 之类的块，
        // 解析器必须能跳过去而不是在那里就放弃
        var bytes = AudioHeaderBuilder.Wav(2, 48_000, 24, 288_000, extraChunkBeforeFmt: ("LIST", 26));

        using var file = TempAudioFile.Create(".wav", bytes);
        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("WAV", metadata.Format);
        Assert.Equal(48_000, metadata.SampleRate);
        Assert.Equal(24, metadata.BitDepth);
        Assert.Equal(2, metadata.Channels);
    }

    [Fact]
    public void Wav_HandlesOddSizedChunkPadding()
    {
        // 块大小为奇数时后面有一个填充字节，漏掉它后面所有块都会错位
        var bytes = AudioHeaderBuilder.Wav(1, 22_050, 8, 22_050, extraChunkBeforeFmt: ("junk", 7));

        using var file = TempAudioFile.Create(".wav", bytes);
        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("WAV", metadata.Format);
        Assert.Equal(22_050, metadata.SampleRate);
        Assert.Equal(8, metadata.BitDepth);
        Assert.Equal(1, metadata.Channels);
    }

    [Fact]
    public void Wav_WithoutFmtChunk_IsUnknown()
    {
        // 只有 RIFF/WAVE 头，后面什么都没有
        var bytes = new byte[12];
        "RIFF"u8.CopyTo(bytes);
        "WAVE"u8.CopyTo(bytes.AsSpan(8));

        using var file = TempAudioFile.Create(".wav", bytes);
        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.True(metadata.IsEmpty);
    }

    // ============================================================
    // AIFF
    // ============================================================
    [Fact]
    public void Aiff_ReadsAllSixFields()
    {
        using var file = TempAudioFile.Create(
            ".aif",
            AudioHeaderBuilder.Aiff(channels: 2, sampleRate: 44_100, bitsPerSample: 16, sampleFrames: 44_100));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("AIFF", metadata.Format);
        Assert.Equal(2, metadata.Channels);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.Equal(16, metadata.BitDepth);
        Assert.Equal(1.0, metadata.Duration!.Value, precision: 3);
        Assert.Equal(1411, metadata.Bitrate);
    }

    [Fact]
    public void Aiff_ReadsNonPowerOfTwoSampleRate()
    {
        // 80 位扩展浮点最容易在这里写错：22050 和 44100 的尾数位不一样
        using var file = TempAudioFile.Create(
            ".aiff",
            AudioHeaderBuilder.Aiff(1, 22_050, 8, 22_050));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal(22_050, metadata.SampleRate);
        Assert.Equal(1, metadata.Channels);
        Assert.Equal(8, metadata.BitDepth);
    }

    // ============================================================
    // FLAC
    // ============================================================
    [Fact]
    public void Flac_ReadsStreamInfo()
    {
        using var file = TempAudioFile.Create(
            ".flac",
            AudioHeaderBuilder.Flac(channels: 2, sampleRate: 44_100, bitsPerSample: 16, totalSamples: 88_200));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("FLAC", metadata.Format);
        Assert.Equal(2, metadata.Channels);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.Equal(16, metadata.BitDepth);
        Assert.Equal(2.0, metadata.Duration!.Value, precision: 3);

        // FLAC 是压缩格式，比特率只能是平均码率 —— 必须能算出来
        Assert.NotNull(metadata.Bitrate);
        Assert.True(metadata.IsAverageBitrateFormat);
    }

    [Fact]
    public void Flac_WithUnknownTotalSamples_LeavesDurationNull()
    {
        // 总采样数为 0 = 未知（流式编码的 FLAC 就是这样）
        using var file = TempAudioFile.Create(
            ".flac",
            AudioHeaderBuilder.Flac(2, 44_100, 16, totalSamples: 0));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("FLAC", metadata.Format);
        Assert.Null(metadata.Duration);

        // 时长不知道 → 平均码率也算不出来 → 必须是 null，不能硬凑
        Assert.Null(metadata.Bitrate);
    }

    // ============================================================
    // MP3
    // ============================================================
    [Fact]
    public void Mp3_Cbr_ReadsBitrateAndComputesDuration()
    {
        // MPEG1 Layer3, 128 kbps, 44100 Hz, 立体声
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Mp3Cbr(bitrateIndex: 9, sampleRateIndex: 0, totalBytes: 128_000));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("MP3", metadata.Format);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.Equal(2, metadata.Channels);
        Assert.Equal(128, metadata.Bitrate);

        // 128000 字节 × 8 ÷ 128000 bps = 8 秒
        Assert.Equal(8.0, metadata.Duration!.Value, precision: 1);

        // MP3 没有位深这个概念 —— 必须是 null，不能填 16 糊弄过去
        Assert.Null(metadata.BitDepth);
    }

    [Fact]
    public void Mp3_SkipsId3Tag()
    {
        // ID3 标签大小 2000 字节，解析器必须先跳过去才能找到帧头
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Mp3Cbr(9, 0, totalBytes: 128_000, id3PayloadBytes: 2_000));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("MP3", metadata.Format);
        Assert.Equal(128, metadata.Bitrate);
        Assert.Equal(44_100, metadata.SampleRate);
    }

    [Fact]
    public void Mp3_Vbr_UsesXingFrameCountForAverageBitrate()
    {
        // 100 帧 × 1152 采样 ÷ 44100 = 2.612 秒
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Mp3VbrWithXing(
                frameCount: 100,
                bitrateIndex: 9,
                sampleRateIndex: 0,
                totalBytes: 60_000));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("MP3", metadata.Format);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.NotNull(metadata.Duration);
        Assert.Equal(2.612, metadata.Duration!.Value, precision: 2);

        // 平均码率 ≈ 60000×8÷2.612÷1000 ≈ 184 kbps
        Assert.NotNull(metadata.Bitrate);
        Assert.InRange(metadata.Bitrate!.Value, 170, 200);
    }

    [Fact]
    public void Mp3_MonoChannelMode_IsOneChannel()
    {
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Mp3Cbr(9, 0, totalBytes: 64_000, mono: true));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal(1, metadata.Channels);
    }

    [Fact]
    public void Mp3_Mpeg2Version_UsesItsOwnTables()
    {
        // MPEG2 Layer3：比特率表完全不同，采样率也减半
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Mp3Cbr(
                bitrateIndex: 8,
                sampleRateIndex: 0,
                totalBytes: 64_000,
                versionBits: 0b10));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal(22_050, metadata.SampleRate);
        Assert.Equal(64, metadata.Bitrate);   // MPEG2 Layer3 索引 8 = 64 kbps
    }

    // ============================================================
    // 失败路径：必须返回「未知」，绝不能抛异常
    // ============================================================
    [Fact]
    public void UnsupportedExtension_IsUnknown()
    {
        using var file = TempAudioFile.Create(".m4a", new byte[4096]);

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.True(metadata.IsEmpty);
    }

    [Fact]
    public void GarbageFile_IsUnknown_AndDoesNotThrow()
    {
        var garbage = new byte[4096];
        Random.Shared.NextBytes(garbage);

        using var file = TempAudioFile.Create(".wav", garbage);

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.True(metadata.IsEmpty);
    }

    [Fact]
    public void TruncatedFile_IsUnknown_AndDoesNotThrow()
    {
        // 一个正常的 WAV 头，但只留前 20 字节
        var full = AudioHeaderBuilder.Wav(2, 44_100, 16, 1000);
        using var file = TempAudioFile.Create(".wav", full[..20]);

        var metadata = AudioMetadataReader.Read(file.Path);

        // 允许读到一部分，但绝不能抛异常
        Assert.True(metadata.IsEmpty || metadata.SampleRate is not null);
    }

    [Fact]
    public void MissingFile_IsUnknown()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.wav");

        var metadata = AudioMetadataReader.Read(path);

        Assert.True(metadata.IsEmpty);
    }

    [Fact]
    public void EmptyPath_IsUnknown()
    {
        Assert.True(AudioMetadataReader.Read(string.Empty).IsEmpty);
    }

    [Fact]
    public void ExtensionSaysWavButContentIsMp3_ReportsTheRealFormat()
    {
        // 这正是「扩展名不可信」的现场：解析器必须按内容说话
        using var file = TempAudioFile.Create(
            ".wav",
            AudioHeaderBuilder.Mp3Cbr(9, 0, totalBytes: 64_000));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("MP3", metadata.Format);
        Assert.Equal(128, metadata.Bitrate);
    }

    [Fact]
    public void ExtensionSaysMp3ButContentIsWav_ReportsTheRealFormat()
    {
        // 反方向也要成立：只按扩展名分派的话，这个文件会被 MP3 解析器
        // 当成乱码，六个字段全空 —— 而它其实是一个完好的 WAV
        using var file = TempAudioFile.Create(
            ".mp3",
            AudioHeaderBuilder.Wav(2, 44_100, 16, 176_400));

        var metadata = AudioMetadataReader.Read(file.Path);

        Assert.Equal("WAV", metadata.Format);
        Assert.Equal(44_100, metadata.SampleRate);
        Assert.Equal(16, metadata.BitDepth);
        Assert.Equal(2, metadata.Channels);
    }

    // ============================================================
    // 【安全】解析器绝不能改文件
    // ============================================================
    [Fact]
    public void Reader_NeverModifiesTheFile()
    {
        var bytes = AudioHeaderBuilder.Wav(2, 44_100, 16, 176_400);
        using var file = TempAudioFile.Create(".wav", bytes);

        var before = File.ReadAllBytes(file.Path);
        var modifiedBefore = File.GetLastWriteTimeUtc(file.Path);

        AudioMetadataReader.Read(file.Path);

        var after = File.ReadAllBytes(file.Path);

        Assert.Equal(before, after);
        Assert.Equal(modifiedBefore, File.GetLastWriteTimeUtc(file.Path));
    }

    [Fact]
    public void Reader_DoesNotLockTheFile()
    {
        var bytes = AudioHeaderBuilder.Wav(2, 44_100, 16, 176_400);
        using var file = TempAudioFile.Create(".wav", bytes);

        AudioMetadataReader.Read(file.Path);

        // 读完之后必须还能独占打开（说明解析器没留下句柄）
        using var stream = new FileStream(
            file.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(stream.Length > 0);
    }
}
