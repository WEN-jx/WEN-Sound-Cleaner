using System.Text;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 造出最小但【结构正确】的音频文件头，供解析器测试使用。
///
/// 每个字段的值都由调用方写死，所以断言可以精确到具体数值 ——
/// 用真音频文件做不到这一点（没法一眼看出 44100 是算对的还是蒙对的）。
/// </summary>
internal static class AudioHeaderBuilder
{
    // ================================================================
    // WAV —— RIFF 容器（小端）
    // ================================================================
    public static byte[] Wav(
        int channels,
        int sampleRate,
        int bitsPerSample,
        int dataBytes,
        (string Id, int Size)? extraChunkBeforeFmt = null)
    {
        var byteRate = sampleRate * channels * bitsPerSample / 8;
        var blockAlign = channels * bitsPerSample / 8;

        var chunks = new List<byte>();

        if (extraChunkBeforeFmt is { } extra)
        {
            Ascii(chunks, extra.Id);
            UInt32Le(chunks, (uint)extra.Size);
            chunks.AddRange(new byte[extra.Size + (extra.Size & 1)]);
        }

        Ascii(chunks, "fmt ");
        UInt32Le(chunks, 16);
        UInt16Le(chunks, 1);                       // 1 = PCM
        UInt16Le(chunks, (ushort)channels);
        UInt32Le(chunks, (uint)sampleRate);
        UInt32Le(chunks, (uint)byteRate);
        UInt16Le(chunks, (ushort)blockAlign);
        UInt16Le(chunks, (ushort)bitsPerSample);

        Ascii(chunks, "data");
        UInt32Le(chunks, (uint)dataBytes);
        chunks.AddRange(new byte[dataBytes]);

        var result = new List<byte>();
        Ascii(result, "RIFF");
        UInt32Le(result, (uint)(4 + chunks.Count));
        Ascii(result, "WAVE");
        result.AddRange(chunks);

        return [.. result];
    }

    // ================================================================
    // AIFF —— FORM 容器（大端），采样率是 80 位扩展浮点
    // ================================================================
    public static byte[] Aiff(int channels, int sampleRate, int bitsPerSample, int sampleFrames)
    {
        var comm = new List<byte>();
        Ascii(comm, "COMM");
        UInt32Be(comm, 18);
        UInt16Be(comm, (ushort)channels);
        UInt32Be(comm, (uint)sampleFrames);
        UInt16Be(comm, (ushort)bitsPerSample);
        comm.AddRange(ExtendedFloat(sampleRate));

        // SSND：解析器不会读到它，但真实文件里有，留着让夹具更像真的
        var ssnd = new List<byte>();
        Ascii(ssnd, "SSND");
        UInt32Be(ssnd, 8);
        UInt32Be(ssnd, 0);
        UInt32Be(ssnd, 0);

        var body = new List<byte>();
        body.AddRange(comm);
        body.AddRange(ssnd);

        var result = new List<byte>();
        Ascii(result, "FORM");
        UInt32Be(result, (uint)(4 + body.Count));
        Ascii(result, "AIFF");
        result.AddRange(body);

        return [.. result];
    }

    /// <summary>把整数采样率编成 80 位 IEEE 754 扩展浮点。</summary>
    private static byte[] ExtendedFloat(int value)
    {
        var exponent = 16398;
        var mantissa = (ulong)value << 48;

        while (mantissa != 0 && (mantissa & (1UL << 63)) == 0)
        {
            mantissa <<= 1;
            exponent--;
        }

        var bytes = new byte[10];
        bytes[0] = (byte)(exponent >> 8);
        bytes[1] = (byte)(exponent & 0xFF);

        for (var index = 0; index < 8; index++)
        {
            bytes[2 + index] = (byte)(mantissa >> (56 - (index * 8)));
        }

        return bytes;
    }

    // ================================================================
    // FLAC —— fLaC + STREAMINFO
    // ================================================================
    public static byte[] Flac(int channels, int sampleRate, int bitsPerSample, long totalSamples)
    {
        var result = new List<byte>();
        Ascii(result, "fLaC");

        // 块头：最后一块标志(1) + 类型(0 = STREAMINFO) + 长度(3, 大端)
        result.Add(0x80);
        result.Add(0);
        result.Add(0);
        result.Add(34);

        var info = new byte[34];
        WriteUInt16Be(info, 0, 4096);   // 最小块大小
        WriteUInt16Be(info, 2, 4096);   // 最大块大小
        // 4..9 是最小/最大帧大小，留 0

        var packed = ((ulong)sampleRate << 44)
            | ((ulong)(channels - 1) << 41)
            | ((ulong)(bitsPerSample - 1) << 36)
            | ((ulong)totalSamples & 0xF_FFFF_FFFF);

        for (var index = 0; index < 8; index++)
        {
            info[10 + index] = (byte)(packed >> (56 - (index * 8)));
        }

        result.AddRange(info);

        // 补一点数据，让文件长度大于头长度（FLAC 的平均码率要用文件长度）
        result.AddRange(new byte[4000]);

        return [.. result];
    }

    // ================================================================
    // MP3
    // ================================================================

    /// <summary>CBR：一个帧头 + 填充。</summary>
    public static byte[] Mp3Cbr(
        int bitrateIndex,
        int sampleRateIndex,
        int totalBytes,
        bool mono = false,
        int id3PayloadBytes = 0,
        int versionBits = 0b11)
    {
        var result = new List<byte>();

        AppendId3(result, id3PayloadBytes);
        AppendFrameHeader(result, bitrateIndex, sampleRateIndex, mono, versionBits);

        while (result.Count < totalBytes)
        {
            result.Add(0);
        }

        return [.. result];
    }

    /// <summary>VBR：帧头 + 边信息 + Xing 头（含总帧数）。</summary>
    public static byte[] Mp3VbrWithXing(
        int frameCount,
        int bitrateIndex,
        int sampleRateIndex,
        int totalBytes,
        int versionBits = 0b11)
    {
        var result = new List<byte>();

        AppendFrameHeader(result, bitrateIndex, sampleRateIndex, mono: false, versionBits);

        // MPEG1 立体声的边信息是 32 字节，Xing 头紧跟在它后面
        result.AddRange(new byte[32]);

        Ascii(result, "Xing");
        UInt32Be(result, 0x01);                  // flags：有帧数
        UInt32Be(result, (uint)frameCount);

        while (result.Count < totalBytes)
        {
            result.Add(0);
        }

        return [.. result];
    }

    private static void AppendFrameHeader(
        List<byte> target,
        int bitrateIndex,
        int sampleRateIndex,
        bool mono,
        int versionBits)
    {
        target.Add(0xFF);

        // 同步字低 3 位(111) + 版本(2) + 层(01 = Layer3) + 无 CRC(1)
        target.Add((byte)(0xE0 | ((versionBits & 0x03) << 3) | (0b01 << 1) | 0x01));

        target.Add((byte)(((bitrateIndex & 0x0F) << 4) | ((sampleRateIndex & 0x03) << 2)));

        target.Add(mono ? (byte)0xC0 : (byte)0x00);
    }

    private static void AppendId3(List<byte> target, int payloadBytes)
    {
        if (payloadBytes <= 0)
        {
            return;
        }

        Ascii(target, "ID3");
        target.Add(0x03);   // 版本
        target.Add(0x00);   // 修订
        target.Add(0x00);   // 标志

        // 长度是「同步安全整数」：每个字节只用低 7 位
        target.Add((byte)((payloadBytes >> 21) & 0x7F));
        target.Add((byte)((payloadBytes >> 14) & 0x7F));
        target.Add((byte)((payloadBytes >> 7) & 0x7F));
        target.Add((byte)(payloadBytes & 0x7F));

        target.AddRange(new byte[payloadBytes]);
    }

    // ================================================================
    // 字节写入小工具
    // ================================================================
    private static void Ascii(List<byte> target, string value) =>
        target.AddRange(Encoding.ASCII.GetBytes(value));

    private static void UInt16Le(List<byte> target, ushort value)
    {
        target.Add((byte)(value & 0xFF));
        target.Add((byte)(value >> 8));
    }

    private static void UInt32Le(List<byte> target, uint value)
    {
        target.Add((byte)(value & 0xFF));
        target.Add((byte)((value >> 8) & 0xFF));
        target.Add((byte)((value >> 16) & 0xFF));
        target.Add((byte)((value >> 24) & 0xFF));
    }

    private static void UInt16Be(List<byte> target, ushort value)
    {
        target.Add((byte)(value >> 8));
        target.Add((byte)(value & 0xFF));
    }

    private static void UInt32Be(List<byte> target, uint value)
    {
        target.Add((byte)((value >> 24) & 0xFF));
        target.Add((byte)((value >> 16) & 0xFF));
        target.Add((byte)((value >> 8) & 0xFF));
        target.Add((byte)(value & 0xFF));
    }

    private static void WriteUInt16Be(byte[] target, int offset, ushort value)
    {
        target[offset] = (byte)(value >> 8);
        target[offset + 1] = (byte)(value & 0xFF);
    }
}
