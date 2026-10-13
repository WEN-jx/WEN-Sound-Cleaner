using System.Buffers.Binary;
using System.Text;
using WENSoundCleaner.Core.Audio;

namespace WENSoundCleaner.Core.Metadata;

/// <summary>
/// 只读音频文件头，读出时长 / 采样率 / 位深 / 声道 / 格式 / 比特率。
///
/// ============================================================
/// 【为什么不引入第三方音频库】
/// ============================================================
/// 需求 §二十二 明确禁止引入新的大框架，而且这件事自己做更可控：
/// 这六个数全部在文件【开头几十到几千字节】里，格式都是定长结构。
/// 一个几百行的只读解析器，比拖进来一个几十 MB 的音频框架更符合本项目的风格。
///
/// ============================================================
/// 【只读，而且绝不改文件】
/// ============================================================
/// 一律以 <see cref="FileAccess.Read"/> + <see cref="FileShare.Read"/> 打开：
///   · 读权限 → 从代码层面就不可能改到用户的文件；
///   · 共享读 → 不会把用户正在用的文件锁住。
///
/// ============================================================
/// 【任何解析失败都返回「未知」，绝不抛异常】
/// ============================================================
/// 补读任务要走过 53.7 万个文件，其中必然有损坏的、截断的、
/// 扩展名和内容对不上的。一个坏文件不能中断整批任务，
/// 所以这里把所有异常都吞掉并返回 <see cref="AudioMetadata.Unknown"/>。
///
/// ⚠️ 吞异常在这里是【正确】的，和别处「不许吞异常」的规矩不冲突：
/// 这个方法的返回值本身就把「读不出来」表达成了一个合法结果（null），
/// 调用方拿到 null 会如实显示「—」，不会误以为读成功了。
///
/// ============================================================
/// 【支持范围，以及一个明确不做的决定】
/// ============================================================
///   .wav  → RIFF 的 "fmt " / "data" 块
///   .aif / .aiff → FORM 的 "COMM" 块
///   .flac → 第一个 metadata 块（STREAMINFO）
///   .mp3  → 跳过 ID3v2，读帧头；VBR 走 Xing/Info 头算平均码率
///
///   .m4a  → 【不做】，如实返回未知。
///           它是 MP4 容器，要递归解析 atom 树才能拿到 mvhd。
///           真实库里只有 1 个 .m4a 文件 —— 为它写一段没人验证过的
///           递归解析代码，风险和收益完全不成比例。
///           界面上它会显示成「—」，这是诚实的，不是漏掉。
/// </summary>
public static class AudioMetadataReader
{
    /// <summary>
    /// 最多往后找多少字节。WAV 的 data 块可以很大，但我们只需要它的【长度】，
    /// 不需要读内容，所以一路 seek 过去就行 —— 这个上限只用来兜底，
    /// 防止病态文件把我们卡在一个无限循环里。
    /// </summary>
    private const int MaxHeaderScan = 1 << 20;

    /// <summary>读一个文件。任何失败都返回 <see cref="AudioMetadata.Unknown"/>。</summary>
    public static AudioMetadata Read(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return AudioMetadata.Unknown;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            return Read(stream, Path.GetExtension(filePath), stream.Length);
        }
        catch (Exception)
        {
            // 打不开、被占用、路径太长、文件消失…… 一律算「未知」
            return AudioMetadata.Unknown;
        }
    }

    /// <summary>
    /// 从一个流里读。
    ///
    /// ============================================================
    /// 【先看内容，再看扩展名】
    /// ============================================================
    /// 扩展名是【用户可改的字符串】，不是事实。真实库里 50 万个 .wav 里
    /// 混着改过名的文件是很正常的事，而「一个 .wav 其实是 MP3」
    /// 恰恰是 A/B 对比最该暴露出来的一种差异。
    ///
    /// 所以这里先按【文件头魔数】认容器（RIFF / FORM / fLaC / ID3 / 帧同步），
    /// 认不出来才退回按扩展名分派。两种都能处理时以内容为准。
    /// </summary>
    /// <param name="stream">可 seek 的流。</param>
    /// <param name="extension">扩展名（大小写不敏感），仅在内容认不出来时使用。</param>
    /// <param name="streamLength">流的长度，用于算压缩格式的平均码率。</param>
    public static AudioMetadata Read(Stream stream, string extension, long? streamLength = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            var container = DetectContainer(stream) ?? FromExtension(extension);

            // 探测读掉了开头几个字节，解析器要从头开始
            stream.Seek(0, SeekOrigin.Begin);

            return container switch
            {
                Container.Wav => ReadWav(stream),
                Container.Aiff => ReadAiff(stream),
                Container.Flac => ReadFlac(stream, streamLength),
                Container.Mp3 => ReadMp3(stream, streamLength),
                _ => AudioMetadata.Unknown,
            };
        }
        catch (Exception)
        {
            // 见类型注释：坏文件不能中断整批补读
            return AudioMetadata.Unknown;
        }
    }

    private enum Container
    {
        Unknown,
        Wav,
        Aiff,
        Flac,
        Mp3,
    }

    private static Container FromExtension(string extension) =>
        AudioFileExtensions.Normalize(extension) switch
        {
            AudioFileExtensions.Wav => Container.Wav,
            AudioFileExtensions.Aif => Container.Aiff,
            AudioFileExtensions.Aiff => Container.Aiff,
            AudioFileExtensions.Flac => Container.Flac,
            AudioFileExtensions.Mp3 => Container.Mp3,

            // .m4a 是 MP4 容器，本项目明确不解析（见类型注释）
            _ => Container.Unknown,
        };

    /// <summary>
    /// 按开头 12 字节的魔数认容器。认不出来返回 null。
    ///
    /// 只读不移动位置（读之前先记下位置，读完退回去）。
    /// </summary>
    private static Container? DetectContainer(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return null;
        }

        var origin = stream.Position;
        Span<byte> magic = stackalloc byte[12];

        try
        {
            if (!TryReadExactly(stream, magic))
            {
                return null;
            }

            if (MatchesAscii(magic[..4], "RIFF") && MatchesAscii(magic[8..12], "WAVE"))
            {
                return Container.Wav;
            }

            if (MatchesAscii(magic[..4], "FORM")
                && (MatchesAscii(magic[8..12], "AIFF") || MatchesAscii(magic[8..12], "AIFC")))
            {
                return Container.Aiff;
            }

            if (MatchesAscii(magic[..4], "fLaC"))
            {
                return Container.Flac;
            }

            // MP3：要么有 ID3v2 标签，要么直接就是帧同步
            if (MatchesAscii(magic[..3], "ID3"))
            {
                return Container.Mp3;
            }

            if (magic[0] == 0xFF && (magic[1] & 0xE0) == 0xE0)
            {
                return Container.Mp3;
            }

            return null;
        }
        finally
        {
            stream.Seek(origin, SeekOrigin.Begin);
        }
    }

    // ================================================================
    // WAV —— RIFF 容器
    //
    //   0  "RIFF"  (4)
    //   4  块大小  (4, 小端)
    //   8  "WAVE"  (4)
    //   12 之后是一串块：id(4) + 大小(4, 小端) + 内容(大小，奇数补一字节)
    //
    //   "fmt " 给声道数 / 采样率 / 位深；
    //   "data" 的大小 ÷ 每秒字节数 = 时长（不需要读音频内容本身）。
    // ================================================================
    private static AudioMetadata ReadWav(Stream stream)
    {
        Span<byte> header = stackalloc byte[12];
        if (!TryReadExactly(stream, header)
            || !MatchesAscii(header[..4], "RIFF")
            || !MatchesAscii(header[8..12], "WAVE"))
        {
            return AudioMetadata.Unknown;
        }

        int? channels = null;
        int? sampleRate = null;
        int? bitDepth = null;
        long? byteRate = null;
        long? dataSize = null;

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        var scanned = 12;

        while (scanned < MaxHeaderScan && TryReadExactly(stream, chunkHeader))
        {
            scanned += 8;

            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);

            if (MatchesAscii(chunkHeader[..4], "fmt ") && size >= 16)
            {
                if (!TryReadExactly(stream, format))
                {
                    break;
                }

                scanned += 16;

                channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..4]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(format[4..8]);
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format[8..12]);
                bitDepth = BinaryPrimitives.ReadUInt16LittleEndian(format[14..16]);

                // fmt 块可能比 16 字节长（WAVE_FORMAT_EXTENSIBLE 是 40），跳过剩余部分
                Skip(stream, size - 16 + (size & 1));
                scanned += (int)(size - 16 + (size & 1));
                continue;
            }

            if (MatchesAscii(chunkHeader[..4], "data"))
            {
                dataSize = size;

                // 只需要长度，不用读内容 —— 直接跳过去
                Skip(stream, size + (size & 1));
                scanned += (int)(size + (size & 1));

                // data 之后没有我们要的东西了
                break;
            }

            // 不认识的块：跳过（块大小为奇数时要多跳一个填充字节）
            Skip(stream, size + (size & 1));
            scanned += (int)(size + (size & 1));
        }

        if (sampleRate is null && bitDepth is null && channels is null && dataSize is null)
        {
            return AudioMetadata.Unknown;
        }

        double? duration = null;
        if (dataSize is { } data && byteRate is > 0)
        {
            duration = data / (double)byteRate.Value;
        }

        // PCM 的比特率 = 每秒字节数 × 8；有 byteRate 就是确定值
        int? bitrate = byteRate is > 0 ? (int)Math.Round(byteRate.Value * 8 / 1000.0) : null;

        return new AudioMetadata(duration, sampleRate, bitDepth, channels, "WAV", bitrate);
    }

    // ================================================================
    // AIFF / AIFF-C —— FORM 容器（大端）
    //
    //   0  "FORM"  (4)
    //   4  块大小  (4, 大端)
    //   8  "AIFF" 或 "AIFC" (4)
    //   之后是块：id(4) + 大小(4, 大端) + 内容
    //
    //   "COMM" 给声道数 / 采样帧数 / 位深 / 采样率（80 位扩展浮点）
    //   时长 = 采样帧数 ÷ 采样率
    // ================================================================
    private static AudioMetadata ReadAiff(Stream stream)
    {
        Span<byte> header = stackalloc byte[12];
        if (!TryReadExactly(stream, header)
            || !MatchesAscii(header[..4], "FORM")
            || (!MatchesAscii(header[8..12], "AIFF") && !MatchesAscii(header[8..12], "AIFC")))
        {
            return AudioMetadata.Unknown;
        }

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> comm = stackalloc byte[18];
        var scanned = 12;

        while (scanned < MaxHeaderScan && TryReadExactly(stream, chunkHeader))
        {
            scanned += 8;

            var size = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[4..8]);

            if (!MatchesAscii(chunkHeader[..4], "COMM") || size < 18)
            {
                Skip(stream, size + (size & 1));
                scanned += (int)(size + (size & 1));
                continue;
            }

            if (!TryReadExactly(stream, comm))
            {
                break;
            }

            var channels = BinaryPrimitives.ReadUInt16BigEndian(comm[..2]);
            var sampleFrames = BinaryPrimitives.ReadUInt32BigEndian(comm[2..6]);
            int? bitDepth = BinaryPrimitives.ReadUInt16BigEndian(comm[6..8]);
            var sampleRate = ReadExtendedFloat(comm[8..18]);

            if (sampleRate is null or <= 0)
            {
                return new AudioMetadata(null, null, bitDepth, channels, "AIFF", null);
            }

            var duration = sampleFrames / sampleRate.Value;

            // 未压缩 PCM：比特率是确定值
            int? bitrate = bitDepth is > 0
                ? (int)Math.Round(sampleRate.Value * bitDepth.Value * channels / 1000.0)
                : null;

            return new AudioMetadata(
                duration,
                (int)Math.Round(sampleRate.Value),
                bitDepth,
                channels,
                "AIFF",
                bitrate);
        }

        return AudioMetadata.Unknown;
    }

    // ================================================================
    // FLAC
    //
    //   0  "fLaC"
    //   4  之后是一串 metadata 块：1 字节（最后块标志 + 类型）+ 3 字节长度（大端）
    //   类型 0 = STREAMINFO，长度恒为 34：
    //     最小块(2) 最大块(2) 最小帧(3) 最大帧(3)
    //     然后 8 字节：
    //       采样率    20 位
    //       声道-1     3 位
    //       位深-1     5 位
    //       总采样数  36 位
    // ================================================================
    private static AudioMetadata ReadFlac(Stream stream, long? streamLength)
    {
        Span<byte> magic = stackalloc byte[4];
        if (!TryReadExactly(stream, magic) || !MatchesAscii(magic, "fLaC"))
        {
            return AudioMetadata.Unknown;
        }

        Span<byte> blockHeader = stackalloc byte[4];
        Span<byte> streamInfo = stackalloc byte[34];
        var scanned = 4;

        while (scanned < MaxHeaderScan && TryReadExactly(stream, blockHeader))
        {
            scanned += 4;

            var isLast = (blockHeader[0] & 0x80) != 0;
            var blockType = blockHeader[0] & 0x7F;
            var blockLength = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];

            if (blockType != 0)
            {
                // 不是 STREAMINFO：跳过（STREAMINFO 按规范必须是第一个块）
                Skip(stream, blockLength);
                scanned += blockLength;

                if (isLast)
                {
                    break;
                }

                continue;
            }

            if (!TryReadExactly(stream, streamInfo))
            {
                break;
            }

            // 采样率 / 声道 / 位深 / 总采样数 打包在第 10..17 这 8 个字节里
            ulong packed = 0;
            for (var index = 10; index < 18; index++)
            {
                packed = (packed << 8) | streamInfo[index];
            }

            var sampleRate = (int)((packed >> 44) & 0xFFFFF);
            var channels = (int)((packed >> 41) & 0x7) + 1;
            var bitDepth = (int)((packed >> 36) & 0x1F) + 1;
            var totalSamples = (long)(packed & 0xFFFFFFFFF);

            double? duration = sampleRate > 0 && totalSamples > 0
                ? totalSamples / (double)sampleRate
                : null;

            // FLAC 是无损【压缩】，比特率只能是平均码率：
            // 文件总字节 ÷ 时长。算不出来就留空，绝不硬凑。
            int? bitrate = null;
            if (duration is > 0 && streamLength is > 0)
            {
                bitrate = (int)Math.Round(streamLength.Value * 8 / duration.Value / 1000.0);
            }

            return new AudioMetadata(
                duration,
                sampleRate > 0 ? sampleRate : null,
                bitDepth,
                channels,
                "FLAC",
                bitrate);
        }

        return AudioMetadata.Unknown;
    }

    // ================================================================
    // MP3
    //
    //   可能先有一个 ID3v2 标签（"ID3" + 版本(2) + 标志(1) + 同步安全长度(4)），
    //   跳过它之后才是第一个帧头（4 字节）：
    //     AAAAAAAA AAABBCCD EEEEFFGH IIJJKLMM
    //     BB  版本（00=2.5, 10=2, 11=1）
    //     CC  层  （01=Layer3, 10=Layer2, 11=Layer1）
    //     EEEE 比特率索引
    //     II   采样率索引
    //     F    填充位
    //     JJ   声道模式（11=单声道）
    //
    //   VBR 文件在第一个帧里有一个 Xing/Info 头，能给出【总帧数】，
    //   于是时长 = 总帧数 × 每帧采样数 ÷ 采样率，
    //   平均码率 = 文件字节数 × 8 ÷ 时长。
    //   没有 Xing 头就按 CBR 处理。
    // ================================================================
    private static AudioMetadata ReadMp3(Stream stream, long? streamLength)
    {
        var id3Size = SkipId3(stream);

        Span<byte> frame = stackalloc byte[4];
        var searched = 0;

        // 找帧同步：0xFF 且高 3 位是 111
        while (searched < MaxHeaderScan)
        {
            var first = stream.ReadByte();
            if (first < 0)
            {
                return AudioMetadata.Unknown;
            }

            searched++;

            if (first != 0xFF)
            {
                continue;
            }

            var second = stream.ReadByte();
            if (second < 0)
            {
                return AudioMetadata.Unknown;
            }

            searched++;

            if ((second & 0xE0) != 0xE0)
            {
                // 不是同步字，退回去一个字节继续找
                stream.Seek(-1, SeekOrigin.Current);
                continue;
            }

            frame[0] = (byte)first;
            frame[1] = (byte)second;

            if (!TryReadExactly(stream, frame[2..4]))
            {
                return AudioMetadata.Unknown;
            }

            break;
        }

        var versionBits = (frame[1] >> 3) & 0x03;
        var layerBits = (frame[1] >> 1) & 0x03;
        var bitrateIndex = (frame[2] >> 4) & 0x0F;
        var sampleRateIndex = (frame[2] >> 2) & 0x03;
        var channelMode = (frame[3] >> 6) & 0x03;

        // 帧头最低位 = 0 表示有 CRC 保护，帧头后面多 2 字节校验码。
        // Xing 头在 CRC【之后】，所以这个偏移不能漏 —— 漏了就会
        // 在带 CRC 的文件上找不到 Xing，于是把 VBR 当成 CBR 算错时长。
        var hasCrc = (frame[1] & 0x01) == 0;

        // 00 = MPEG 2.5，01 = 保留，10 = MPEG 2，11 = MPEG 1
        var version = versionBits switch
        {
            0 => 25,
            2 => 2,
            3 => 1,
            _ => 0,
        };

        // 01 = Layer III，10 = Layer II，11 = Layer I
        var layer = layerBits switch
        {
            1 => 3,
            2 => 2,
            3 => 1,
            _ => 0,
        };

        if (version == 0 || layer == 0 || sampleRateIndex == 3)
        {
            return AudioMetadata.Unknown;
        }

        var sampleRate = SampleRates(version)[sampleRateIndex];
        var bitrate = Bitrates(version, layer)[bitrateIndex];

        if (sampleRate <= 0)
        {
            return AudioMetadata.Unknown;
        }

        var samplesPerFrame = SamplesPerFrame(version, layer);

        // ---- 找 Xing / Info 头（VBR 才有）----
        // 位置 = 帧头(4) + 可选 CRC(2) + 边信息
        var sideInfoSize = SideInfoSize(version, channelMode == 3);
        var xingOffset = 4 + (hasCrc ? 2 : 0) + sideInfoSize;

        var frameStart = stream.Position - 4;
        long? frameCount = null;

        stream.Seek(frameStart + xingOffset, SeekOrigin.Begin);
        Span<byte> xing = stackalloc byte[12];
        if (TryReadExactly(stream, xing)
            && (MatchesAscii(xing[..4], "Xing") || MatchesAscii(xing[..4], "Info")))
        {
            var flags = BinaryPrimitives.ReadUInt32BigEndian(xing[4..8]);
            if ((flags & 0x01) != 0)
            {
                frameCount = BinaryPrimitives.ReadUInt32BigEndian(xing[8..12]);
            }
        }

        double? duration = null;
        int? averageBitrate = null;

        if (frameCount is > 0)
        {
            duration = frameCount.Value * (double)samplesPerFrame / sampleRate;

            if (streamLength is > 0)
            {
                averageBitrate = (int)Math.Round(
                    (streamLength.Value - id3Size) * 8 / duration.Value / 1000.0);
            }
        }
        else if (bitrate > 0 && streamLength is > 0)
        {
            // CBR：时长 = 音频字节数 ÷ 每秒字节数
            duration = (streamLength.Value - id3Size) * 8 / (bitrate * 1000.0);
            averageBitrate = bitrate;
        }

        if (bitrate <= 0 && averageBitrate is null)
        {
            // 比特率索引为 0（"free"格式）—— 我们不猜
            return new AudioMetadata(duration, sampleRate, null, channelMode == 3 ? 1 : 2, "MP3", null);
        }

        return new AudioMetadata(
            duration,
            sampleRate,
            null,
            channelMode == 3 ? 1 : 2,
            "MP3",
            averageBitrate ?? bitrate);
    }

    /// <summary>跳过 ID3v2 标签，返回它占了多少字节。</summary>
    private static long SkipId3(Stream stream)
    {
        Span<byte> header = stackalloc byte[10];
        if (!TryReadExactly(stream, header) || !MatchesAscii(header[..3], "ID3"))
        {
            stream.Seek(0, SeekOrigin.Begin);
            return 0;
        }

        // 长度是「同步安全整数」：每个字节只用低 7 位
        var size = ((header[6] & 0x7F) << 21)
            | ((header[7] & 0x7F) << 14)
            | ((header[8] & 0x7F) << 7)
            | (header[9] & 0x7F);

        var total = 10 + size;

        // 标志位 0x10 = 有页脚，再加 10 字节
        if ((header[5] & 0x10) != 0)
        {
            total += 10;
        }

        stream.Seek(total, SeekOrigin.Begin);
        return total;
    }

    private static int[] SampleRates(int version) => version switch
    {
        1 => [44_100, 48_000, 32_000],
        2 => [22_050, 24_000, 16_000],
        _ => [11_025, 12_000, 8_000],
    };

    private static int[] Bitrates(int version, int layer)
    {
        if (version == 1)
        {
            return layer switch
            {
                1 => [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448],
                2 => [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
                _ => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
            };
        }

        return layer switch
        {
            1 => [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],
            _ => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
        };
    }

    private static int SamplesPerFrame(int version, int layer) => layer switch
    {
        1 => 384,
        2 => 1152,
        _ => version == 1 ? 1152 : 576,
    };

    private static int SideInfoSize(int version, bool mono) => version == 1
        ? (mono ? 17 : 32)
        : (mono ? 9 : 17);

    /// <summary>
    /// 读 80 位 IEEE 754 扩展浮点（AIFF 的采样率就用这个格式）。
    /// </summary>
    private static double? ReadExtendedFloat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 10)
        {
            return null;
        }

        var exponent = BinaryPrimitives.ReadUInt16BigEndian(bytes[..2]);

        ulong mantissa = 0;
        for (var index = 2; index < 10; index++)
        {
            mantissa = (mantissa << 8) | bytes[index];
        }

        if (exponent == 0 && mantissa == 0)
        {
            return 0;
        }

        // 0x7FFF 是无穷 / NaN
        if (exponent == 0x7FFF)
        {
            return null;
        }

        // 带显式整数位的扩展浮点：值 = 尾数 × 2^(指数 - 16383 - 63)
        return mantissa * Math.Pow(2, exponent - 16383 - 63);
    }

    private static bool MatchesAscii(ReadOnlySpan<byte> bytes, string ascii)
    {
        if (bytes.Length < ascii.Length)
        {
            return false;
        }

        for (var index = 0; index < ascii.Length; index++)
        {
            if (bytes[index] != (byte)ascii[index])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>读满整个缓冲区；读不满返回 false（不抛异常）。</summary>
    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        var total = 0;

        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }

    /// <summary>往后跳若干字节（可能为负，但绝不跳过文件开头）。</summary>
    private static void Skip(Stream stream, long count)
    {
        if (count <= 0)
        {
            return;
        }

        stream.Seek(count, SeekOrigin.Current);
    }
}
