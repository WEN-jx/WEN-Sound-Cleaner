namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 一个音频文件的技术属性（界面「文件浏览」里显示的那几列）。
///
/// ============================================================
/// 【为什么单独一个类型，而不是直接散在 FileModel 上】
/// ============================================================
/// 因为 A / B 对比要回答的问题是「这两边【属性】一样吗」，
/// 而这个问题只在「同一组字段」上才有意义。把它收成一个值对象之后，
/// 「哪些字段参与对比」这件事就只有一处定义 ——
/// 否则迟早会出现「界面比了 5 个字段、报告里说 6 个」这种对不上的情况。
///
/// ============================================================
/// 【null 的语义：不是「不一样」，是「还不知道」】
/// ============================================================
/// 六个字段全部可空，因为真实库里 53.7 万行【一个值都没有填过】
/// （列是建表时就预留的，但从来没写过）。
/// 所以：
///
///   · 两边都有值且不等 → 才算「不同」；
///   · 只要有一边是 null → 算「未知」，【不】算不同。
///
/// 这条规则很重要：如果把 null 当成 0 或者当成「不同」，
/// 那么在补读完成之前，界面上每一对文件都会被标成「属性不同」——
/// 一个 100% 误报的提示比没有提示更糟，用户会直接忽略它。
/// </summary>
/// <param name="Duration">时长，秒。</param>
/// <param name="SampleRate">采样率，Hz。</param>
/// <param name="BitDepth">位深。</param>
/// <param name="Channels">声道数。</param>
/// <param name="Format">容器格式，例如 WAV / FLAC。</param>
/// <param name="Bitrate">比特率，kbps。</param>
public sealed record AudioAttributes(
    double? Duration,
    int? SampleRate,
    int? BitDepth,
    int? Channels,
    string? Format,
    int? Bitrate)
{
    /// <summary>六个字段全空。用于判断「这个文件还没读过 metadata」。</summary>
    public static readonly AudioAttributes Empty = new(null, null, null, null, null, null);

    /// <summary>一个值都没有（还没补读过）。</summary>
    public bool IsEmpty =>
        Duration is null
        && SampleRate is null
        && BitDepth is null
        && Channels is null
        && Format is null
        && Bitrate is null;

    /// <summary>至少有一个值。</summary>
    public bool HasAnyValue => !IsEmpty;

    /// <summary>
    /// 列出与另一组属性【确实不同】的字段名（中文，可直接显示给用户）。
    ///
    /// 只有两边都有值且不相等才算不同 —— 见类型注释里关于 null 的说明。
    /// 返回空列表 = 要么完全一样，要么信息不足。
    /// 想区分这两种情况请配合 <see cref="IsEmpty"/> 一起看。
    /// </summary>
    public IReadOnlyList<string> DifferingFieldsFrom(AudioAttributes other)
    {
        ArgumentNullException.ThrowIfNull(other);

        var fields = new List<string>(6);

        if (Differs(Duration, other.Duration))
        {
            fields.Add("时长");
        }

        if (Differs(SampleRate, other.SampleRate))
        {
            fields.Add("采样率");
        }

        if (Differs(BitDepth, other.BitDepth))
        {
            fields.Add("位深");
        }

        if (Differs(Channels, other.Channels))
        {
            fields.Add("声道");
        }

        if (Differs(Format, other.Format))
        {
            fields.Add("格式");
        }

        if (Differs(Bitrate, other.Bitrate))
        {
            fields.Add("比特率");
        }

        return fields;
    }

    /// <summary>两边都有值且不相等。</summary>
    public bool DiffersFrom(AudioAttributes other) => DifferingFieldsFrom(other).Count > 0;

    /// <summary>时长用浮点比较，容差 1 毫秒 —— 见 <see cref="Differs(double?, double?)"/>。</summary>
    private static bool Differs(double? left, double? right) =>
        left.HasValue && right.HasValue && Math.Abs(left.Value - right.Value) > 0.001;

    private static bool Differs(int? left, int? right) =>
        left.HasValue && right.HasValue && left.Value != right.Value;

    private static bool Differs(string? left, string? right) =>
        !string.IsNullOrEmpty(left)
        && !string.IsNullOrEmpty(right)
        && !string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
