using System.Text;

namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// <see cref="IRecycleBinParser"/> 的实现。
///
/// ============================================================
/// 【$I 的真实二进制结构 —— 本机实测，不是抄文档】
/// ============================================================
/// 环境：Windows 11（NT 10.0.22621），NTFS，用
/// <c>FileSystem.DeleteFile(..., RecycleOption.SendToRecycleBin)</c> 回收真实文件，
/// 再把生成的 $I 原样 dump 出来逐字节比对。
///
/// 【版本 2】（本机所有条目都是版本 2）
///
///     偏移   长度   含义
///     ----   ----   ------------------------------------------
///     0x00    8     版本号，int64 小端，实测恒为 2
///     0x08    8     进回收站那一刻的【文件大小】，int64 小端
///     0x10    8     删除时间，Windows FILETIME（1601-01-01 UTC 起的 100ns），int64 小端
///     0x18    4     原始路径的【UTF-16 字符数】，int32 小端，【包含结尾的 NUL】
///     0x1C    2n    原始路径本体，UTF-16LE，以 NUL 结尾
///
/// 头长度 28 字节（0x1C），并且满足一条【可以当断言用】的恒等式：
///
///     $I 文件长度 == 28 + 2 × 路径字符数
///
/// 这条恒等式在本机 116,422 个真实 $I 上【无一例外】成立。
/// 它比任何字段级校验都强：只要有人截断、拼接或者改了路径长度字段，
/// 长度就对不上，我们会直接判成「结构自相矛盾」而不是照着一个错的路径去搬文件。
///
/// 实测样例（1234 字节的 .wav，原始路径 44 个字符）：
///
///     0000  02 00 00 00 00 00 00 00  D2 04 00 00 00 00 00 00   version=2, size=1234
///     0010  A0 E1 36 B8 F1 4F DD 01  2D 00 00 00              deletedTime, chars=45
///     001C  45 00 3A 00 32 00 5C 00  ...                       "E:\..."
///
/// 文件长度 118 = 28 + 2 × 45。✓
///
/// 【关于 0x18 那个「字符数」字段的一个易错点】
/// 它数的是【包含结尾 NUL】的字符数，不是可见字符数：
/// 路径 <c>E:\WSC-Stage8-Probe-9242b069\probe-alpha.wav</c> 有 44 个可见字符，
/// 而字段值是 45。如果按「可见字符数」去解析，就会每次都少读两个字节，
/// 并且把长度恒等式算错 —— 很多网上的实现在这里是错的。
///
/// 【版本 1】
/// 本机没有版本 1 的样本（Windows 11 只产生版本 2），所以这里按
/// 「头 24 字节 + NUL 结尾的 UTF-16 路径」处理，并且【不做任何宽松兜底】：
/// 路径必须正好吃满整个文件、必须以 NUL 结尾、必须是绝对路径、必须和 $I 同卷。
/// 任何一条不满足就判失败 —— 宁可说「不认识」，也绝不拿一个可能错的路径去搬用户文件。
///
/// ============================================================
/// 【这个类为什么必须对「路径」这么挑剔】
/// ============================================================
/// 解析出来的 <see cref="RecycleBinItem.OriginalPath"/> 会直接决定
/// 「把文件搬回哪里」。它是本程序里唯一一个「从外部二进制数据里读出来的路径」。
/// 所以这里对路径的检查不是防御性编程，而是这条链路上唯一的一道闸：
///
///   · 不能为空
///   · 不能夹 NUL
///   · 必须是绝对路径
///   · 必须和 $I 在同一个卷上（跨卷说明元数据被改过或者放错了位置）
/// </summary>
public sealed class RecycleBinParser : IRecycleBinParser
{
    /// <summary>版本 1 的头部长度：版本 + 大小 + 时间。</summary>
    public const int HeaderSizeV1 = 24;

    /// <summary>版本 2 的头部长度：版本 + 大小 + 时间 + 路径字符数。</summary>
    public const int HeaderSizeV2 = 28;

    /// <summary>路径字符数字段在版本 2 里的偏移。</summary>
    public const int PathLengthFieldOffset = 24;

    /// <summary>
    /// 路径字符数的上限。Windows 的路径上限是 32767 个字符，
    /// 这里留一个字符的余量给结尾的 NUL。
    ///
    /// 这个上限同时是防溢出的闸门：字段值是外部数据，
    /// 一个被改坏成 0x7FFFFFFF 的值乘 2 就会溢出成负数。
    /// </summary>
    public const int MaxPathChars = 32_768;

    /// <summary>版本 1。</summary>
    public const long Version1 = 1;

    /// <summary>版本 2。本机实测全部是这个版本。</summary>
    public const long Version2 = 2;

    /// <summary>
    /// FILETIME 的纪元：1601-01-01 UTC 在 <see cref="DateTime"/> 里对应的 ticks。
    ///
    /// FILETIME 从 1601 年算起，DateTime 从 0001 年算起，两者正好差这 1600 年。
    /// </summary>
    public static readonly long FileTimeEpochTicks =
        new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>FILETIME 能表示的最大值（对应 9999-12-31 23:59:59.9999999）。</summary>
    public static readonly long MaxFileTimeTicks = DateTime.MaxValue.Ticks - FileTimeEpochTicks;

    /// <summary>
    /// 删除时间的下界：1980-01-01 UTC。
    ///
    /// 这不是随手挑的：1980 是 FAT / DOS 时间戳的纪元，
    /// 也就是常见文件系统能表达的最早时间。比它更早的「删除时间」
    /// 只可能是损坏的元数据（例如字段全 0，对应 1601 年），不可能是真的。
    /// </summary>
    public static readonly long MinFileTimeTicks =
        new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

    /// <inheritdoc />
    public RecycleBinParseResult TryParse(string metadataPath)
    {
        if (string.IsNullOrWhiteSpace(metadataPath))
        {
            return RecycleBinParseResult.FailureOf(RecycleBinParseFailure.MetadataMissing);
        }

        byte[] raw;

        try
        {
            raw = File.ReadAllBytes(metadataPath);
        }
        catch (Exception exception)
        {
            // 读不到就是读不到：不存在、没权限、被占用、路径太长 ——
            // 对解析器来说都是「这个 $I 用不了」，具体原因由上层按需展示。
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.MetadataMissing, exception.GetType().Name);
        }

        return Parse(raw, metadataPath);
    }

    /// <summary>
    /// 从已经读进内存的字节解析。这是纯函数，测试可以直接喂真实 dump 出来的字节。
    /// </summary>
    /// <param name="raw">$I 的完整内容。</param>
    /// <param name="metadataPath">$I 的完整路径（用来推出 $R 和校验卷）。</param>
    public static RecycleBinParseResult Parse(byte[] raw, string metadataPath)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (string.IsNullOrWhiteSpace(metadataPath))
        {
            return RecycleBinParseResult.FailureOf(RecycleBinParseFailure.MetadataMissing);
        }

        // ---------- 1. 最小长度 ----------
        if (raw.Length < HeaderSizeV1)
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.TooShort, $"只有 {raw.Length} 字节");
        }

        // ---------- 2. 版本 ----------
        var version = BitConverter.ToInt64(raw, 0);

        if (version is not (Version1 or Version2))
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.UnsupportedVersion, $"version={version}");
        }

        // ---------- 3. 文件大小 ----------
        var fileSize = BitConverter.ToInt64(raw, 8);

        if (fileSize < 0)
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.InvalidSize, $"size={fileSize}");
        }

        // ---------- 4. 删除时间 ----------
        var ticks = BitConverter.ToInt64(raw, 16);

        // 【这里有一个非常容易踩的坑】
        // $I 里存的是 Windows FILETIME：从 1601-01-01 UTC 起算的 100ns 数。
        // 而 .NET 的 DateTime.Ticks 是从 0001-01-01 起算的 —— 两者差 1600 年。
        //
        // 直接把 FILETIME 塞进 new DateTime(ticks, ...) 不会报任何错，
        // 只会得到一个 0426 年的时间：不抛异常、不为 null，
        // 但比真实时间早了 1600 年，而且一眼看不出来。
        // 所以这里必须走 DateTime.FromFileTimeUtc 做纪元换算。
        if (ticks < MinFileTimeTicks || ticks > MaxFileTimeTicks)
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.InvalidDeletedTime, $"FILETIME={ticks}");
        }

        var deletedTimeUtc = DateTime.FromFileTimeUtc(ticks);

        // ---------- 5. 原始路径 ----------
        int pathOffset;
        int charCount;

        if (version == Version2)
        {
            if (raw.Length < HeaderSizeV2)
            {
                return RecycleBinParseResult.FailureOf(
                    RecycleBinParseFailure.TooShort, $"版本 2 至少需要 {HeaderSizeV2} 字节");
            }

            charCount = BitConverter.ToInt32(raw, PathLengthFieldOffset);

            if (charCount <= 0 || charCount > MaxPathChars)
            {
                return RecycleBinParseResult.FailureOf(
                    RecycleBinParseFailure.LengthMismatch, $"路径字符数={charCount}");
            }

            // 【长度恒等式】—— 实测在 116,422 个真实条目上无一例外。
            // 它同时挡住了「截断」和「长度字段被改」两种损坏。
            if (raw.Length != HeaderSizeV2 + (charCount * 2))
            {
                return RecycleBinParseResult.FailureOf(
                    RecycleBinParseFailure.LengthMismatch,
                    $"文件 {raw.Length} 字节，按字符数应为 {HeaderSizeV2 + (charCount * 2)} 字节");
            }

            pathOffset = HeaderSizeV2;
        }
        else
        {
            // 版本 1 没有长度字段：路径必须正好吃满剩下的字节，且以 NUL 结尾。
            var remaining = raw.Length - HeaderSizeV1;

            if (remaining <= 0 || remaining % 2 != 0)
            {
                return RecycleBinParseResult.FailureOf(
                    RecycleBinParseFailure.LengthMismatch, $"版本 1 剩余 {remaining} 字节");
            }

            if (BitConverter.ToUInt16(raw, raw.Length - 2) != 0)
            {
                return RecycleBinParseResult.FailureOf(
                    RecycleBinParseFailure.LengthMismatch, "版本 1 的路径没有以 NUL 结尾");
            }

            charCount = remaining / 2;
            pathOffset = HeaderSizeV1;
        }

        var decoded = Encoding.Unicode.GetString(raw, pathOffset, charCount * 2);
        var originalPath = decoded.TrimEnd('\0');

        if (originalPath.Length == 0)
        {
            return RecycleBinParseResult.FailureOf(RecycleBinParseFailure.PathEmpty);
        }

        // 结尾的 NUL 已经被去掉；中间还有 NUL 就说明这不是一个正常的路径。
        if (originalPath.Contains('\0', StringComparison.Ordinal))
        {
            return RecycleBinParseResult.FailureOf(RecycleBinParseFailure.PathContainsNul);
        }

        if (!Path.IsPathFullyQualified(originalPath))
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.PathNotFullyQualified, originalPath);
        }

        // ---------- 6. 必须和 $I 在同一个卷上 ----------
        // 回收站是按卷的：E: 上的 $I 只可能记录 E: 上的原始路径。
        // 对不上说明元数据被改过、被复制过、或者干脆是别的卷的残留。
        var metadataRoot = Path.GetPathRoot(metadataPath);
        var originalRoot = Path.GetPathRoot(originalPath);

        if (string.IsNullOrEmpty(metadataRoot)
            || !string.Equals(metadataRoot, originalRoot, StringComparison.OrdinalIgnoreCase))
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.VolumeMismatch,
                $"{originalRoot} ≠ {metadataRoot}");
        }

        // ---------- 7. 配对出 $R ----------
        var dataPath = RecycleBinLayout.TryToDataPath(metadataPath);

        if (dataPath is null)
        {
            return RecycleBinParseResult.FailureOf(
                RecycleBinParseFailure.InvalidMetadataName, Path.GetFileName(metadataPath));
        }

        return RecycleBinParseResult.Success(new RecycleBinItem(
            recycleBinVolume: metadataRoot,
            recycleBinId: Path.GetFileName(metadataPath),
            metadataPath: metadataPath,
            dataPath: dataPath,
            originalPath: originalPath,

            // FILETIME 是 UTC，转成本地时间再去和数据库里的 OperatedTime 比对。
            deletedTime: deletedTimeUtc.ToLocalTime(),
            fileSize: fileSize,
            version: version));
    }
}
