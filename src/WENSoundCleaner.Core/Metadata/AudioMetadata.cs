namespace WENSoundCleaner.Core.Metadata;

/// <summary>
/// 从一个音频文件【文件头】里读出来的技术属性。
///
/// ============================================================
/// 【null 的语义：不知道，而不是 0】
/// ============================================================
/// 六个字段全部可空。读不出来就是 null —— 绝不填 0、
/// 也绝不按「文件大小 ÷ 时长」硬凑一个看起来很精确的值。
///
/// 这一条是刻意的（需求 §九 也明确要求）：一个假的精确数字
/// 比一个诚实的「—」危险得多，因为用户会拿它去做判断。
/// 界面上 null 一律显示成「—」。
///
/// ============================================================
/// 【为什么格式（Format）和比特率要分开看】
/// ============================================================
/// <see cref="Format"/> 是【容器格式】，由文件头自己声明（RIFF/AIFF/fLaC…），
/// 和扩展名【不一定】一致 —— 一个改名成 .wav 的 MP3 就在这里露馅。
///
/// <see cref="Bitrate"/> 对不同类型的文件含义不同：
///   · WAV / AIFF 是【无损未压缩】，比特率是采样率×位深×声道，是确定值；
///   · MP3 的 CBR 是确定值，VBR 只能给【平均】值；
///   · FLAC 是【无损压缩】，只能给平均码率。
/// 所以界面显示压缩格式的比特率时应当带「≈」——
/// 见 <see cref="IsAverageBitrateFormat"/>。
/// </summary>
/// <param name="Duration">时长，秒。</param>
/// <param name="SampleRate">采样率，Hz。</param>
/// <param name="BitDepth">位深。</param>
/// <param name="Channels">声道数。</param>
/// <param name="Format">容器格式，例如 WAV / AIFF / FLAC / MP3。</param>
/// <param name="Bitrate">比特率，kbps。压缩格式时是平均值。</param>
public sealed record AudioMetadata(
    double? Duration,
    int? SampleRate,
    int? BitDepth,
    int? Channels,
    string? Format,
    int? Bitrate)
{
    /// <summary>什么都没读出来。</summary>
    public static readonly AudioMetadata Unknown = new(null, null, null, null, null, null);

    /// <summary>六个字段全空。</summary>
    public bool IsEmpty =>
        Duration is null
        && SampleRate is null
        && BitDepth is null
        && Channels is null
        && Format is null
        && Bitrate is null;

    /// <summary>
    /// 这个容器格式的比特率天然是【平均值】（有损/无损压缩），
    /// 界面显示时应当带「≈」而不是当成精确值。
    /// </summary>
    public bool IsAverageBitrateFormat =>
        string.Equals(Format, "FLAC", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Format, "MP3", StringComparison.OrdinalIgnoreCase);
}
