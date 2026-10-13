// 【必须显式写】这个文件也会被 WENSoundCleaner.UiTests（net10.0-windows + UseWPF）
// 以链接方式编译。WPF 项目的隐式 using 集合里没有 System.IO。
using System.IO;
using System.Text;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 一个「假回收站」里的一条记录，方便测试拿到自己刚造出来的路径。
/// </summary>
public sealed record RecycleBinEntry(
    string MetadataPath,
    string DataPath,
    string OriginalPath,
    long FileSize,
    DateTime DeletedTime);

/// <summary>
/// 造一个【和真实 Windows 回收站一模一样】的假回收站。
///
/// ============================================================
/// 【为什么必须是「一模一样」，而不是「差不多」】
/// ============================================================
/// 整个 Stage 8 里唯一一处「路径来自程序外部」的地方就是 $I 文件。
/// 如果测试用的 $I 是我们自己随手编的格式，那么解析器只要和
/// 我们自己编的格式对得上就能全绿 —— 而真实机器上可能一个都读不出来。
///
/// 所以这里的写法是：先在本机真实回收一批文件、把 $I 原样 dump 出来，
/// 再让 <see cref="BuildMetadata"/> 按同样参数生成一份，逐字节比对。
/// 那个比对测试在 <c>RecycleBinParserTests</c> 里（真实 dump 的字节直接写在测试里）。
///
/// 也就是说：<b>这个 fixture 的字节布局是被真实数据钉死的</b>。
/// 一旦有人改动了字段偏移或者「字符数是否含 NUL」，那个测试立刻变红。
///
/// ============================================================
/// 【本机实测的版本 2 布局（28 字节头）】
/// ============================================================
///     0x00  8   版本号 int64 LE = 2
///     0x08  8   文件大小 int64 LE
///     0x10  8   删除时间 FILETIME（UTC，100ns）int64 LE
///     0x18  4   路径的 UTF-16 字符数 int32 LE，【含结尾 NUL】
///     0x1C  2n  路径本体 UTF-16LE，NUL 结尾
///
/// ============================================================
/// 【一个容易被忽略但必须做的细节：$I 的 LastWriteTime】
/// ============================================================
/// 真实回收站里，$I 文件的 LastWriteTime 就等于删除时间（实测吻合到毫秒）。
/// 这不是可有可无的装饰：撤销时为了不在一个有 11 万个条目的回收站里
/// 逐个打开文件，会先用 LastWriteTime 做一次时间窗筛选。
/// 所以 fixture 必须把它设成删除时间，否则测试跑的是「真实世界不会出现的情况」。
/// </summary>
internal static class RecycleBinFixture
{
    /// <summary>
    /// 按真实布局生成一份 $I 的字节。
    ///
    /// 版本 2 会写入「路径字符数」字段（含 NUL），版本 1 不写。
    /// </summary>
    /// <param name="version">结构版本：1 或 2。</param>
    /// <param name="fileSize">进回收站那一刻的文件大小。</param>
    /// <param name="deletedFileTimeTicksUtc">
    /// 删除时间的 <b>FILETIME</b>（从 1601-01-01 UTC 起算的 100ns 数）。
    ///
    /// 【注意不是 DateTime.Ticks】后者从 0001 年起算，两者差 1600 年。
    /// 传错的话不会报错，只会得到一个 0426 年的时间。
    /// 从 <see cref="DateTime"/> 转换请用 <c>ToUniversalTime().ToFileTimeUtc()</c>。
    /// </param>
    /// <param name="originalPath">回收前的原始路径。</param>
    public static byte[] BuildMetadata(
        long version,
        long fileSize,
        long deletedFileTimeTicksUtc,
        string originalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(originalPath);

        // 结尾一定要带 NUL —— 真实文件就是这样，而且「字符数」字段把它算进去了。
        var pathBytes = Encoding.Unicode.GetBytes(originalPath + '\0');

        var headerSize = version == RecycleBinParser.Version2
            ? RecycleBinParser.HeaderSizeV2
            : RecycleBinParser.HeaderSizeV1;

        var buffer = new byte[headerSize + pathBytes.Length];

        BitConverter.TryWriteBytes(buffer.AsSpan(0), version);
        BitConverter.TryWriteBytes(buffer.AsSpan(8), fileSize);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), deletedFileTimeTicksUtc);

        if (version == RecycleBinParser.Version2)
        {
            // 含结尾 NUL，这正是真实数据的行为。
            BitConverter.TryWriteBytes(
                buffer.AsSpan(RecycleBinParser.PathLengthFieldOffset),
                pathBytes.Length / 2);
        }

        pathBytes.CopyTo(buffer, headerSize);
        return buffer;
    }

    /// <summary>
    /// 在假回收站目录里放一对 $I / $R。
    ///
    /// $I 和 $R 的名字规则与真实回收站一致：
    /// <c>$I</c> / <c>$R</c> + 6 位随机后缀 + 【原文件的扩展名】。
    /// </summary>
    /// <param name="binFolder">假回收站目录（会被创建）。</param>
    /// <param name="originalPath">回收前的原始路径。必须和 binFolder 在同一个卷上。</param>
    /// <param name="content">文件内容。大小会如实写进 $I。</param>
    /// <param name="deletedTimeLocal">删除时间（本地时间）。</param>
    /// <param name="version">$I 的结构版本。</param>
    /// <param name="suffix">指定后缀（测试需要确定性时传）；不传就随机生成。</param>
    public static RecycleBinEntry WriteEntry(
        string binFolder,
        string originalPath,
        byte[] content,
        DateTime deletedTimeLocal,
        long version = RecycleBinParser.Version2,
        string? suffix = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        ArgumentNullException.ThrowIfNull(content);

        Directory.CreateDirectory(binFolder);

        var extension = Path.GetExtension(originalPath);
        var actualSuffix = suffix ?? Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        var metadataPath = Path.Combine(binFolder, RecycleBinLayout.MetadataPrefix + actualSuffix + extension);
        var dataPath = Path.Combine(binFolder, RecycleBinLayout.DataPrefix + actualSuffix + extension);

        var bytes = BuildMetadata(
            version, content.Length, ToFileTimeTicks(deletedTimeLocal), originalPath);

        File.WriteAllBytes(metadataPath, bytes);
        File.WriteAllBytes(dataPath, content);

        // 真实回收站里 $I 的 LastWriteTime 就是删除时间（实测吻合）。
        // 撤销时的时间窗筛选依赖这一点，所以 fixture 必须照着做。
        File.SetLastWriteTime(metadataPath, deletedTimeLocal);

        return new RecycleBinEntry(metadataPath, dataPath, originalPath, content.Length, deletedTimeLocal);
    }

    /// <summary>
    /// 只放 $I、不放 $R —— 用来造出「用户已经手动恢复 / 清空过回收站」的情形。
    /// </summary>
    public static RecycleBinEntry WriteMetadataOnly(
        string binFolder,
        string originalPath,
        long fileSize,
        DateTime deletedTimeLocal,
        long version = RecycleBinParser.Version2,
        string? suffix = null)
    {
        Directory.CreateDirectory(binFolder);

        var extension = Path.GetExtension(originalPath);
        var actualSuffix = suffix ?? Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var metadataPath = Path.Combine(binFolder, RecycleBinLayout.MetadataPrefix + actualSuffix + extension);
        var dataPath = Path.Combine(binFolder, RecycleBinLayout.DataPrefix + actualSuffix + extension);

        File.WriteAllBytes(
            metadataPath,
            BuildMetadata(version, fileSize, ToFileTimeTicks(deletedTimeLocal), originalPath));
        File.SetLastWriteTime(metadataPath, deletedTimeLocal);

        return new RecycleBinEntry(metadataPath, dataPath, originalPath, fileSize, deletedTimeLocal);
    }

    /// <summary>
    /// 本地时间 → FILETIME。
    ///
    /// 必须走 <c>ToFileTimeUtc</c>：它做的是「1601 年起算」的换算。
    /// 直接拿 <c>DateTime.Ticks</c> 当 FILETIME 会早 1600 年，而且不报错。
    /// </summary>
    public static long ToFileTimeTicks(DateTime deletedTimeLocal) =>
        deletedTimeLocal.ToUniversalTime().ToFileTimeUtc();

    /// <summary>生成确定性的 6 位后缀，避免测试之间互相干扰。</summary>
    public static string Suffix(int index)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var value = Math.Abs(index);

        var chars = new char[6];

        for (var i = 5; i >= 0; i--)
        {
            chars[i] = alphabet[value % alphabet.Length];
            value /= alphabet.Length;
        }

        return new string(chars);
    }
}
