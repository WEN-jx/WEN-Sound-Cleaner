using WENSoundCleaner.Core.Duplicates;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 音频属性 → 一行可读文字。
///
/// ============================================================
/// 【null 一律显示成「未读取」，绝不显示成 0 或者「一致」】
/// ============================================================
/// 真实库里 53.7 万行的 metadata 一个值都没有填过（要跑「补读音频信息」才会有）。
/// 如果把这些 null 显示成 0 或者干脆留空，用户会以为「这个文件真的是 0 Hz」；
/// 更糟的是 A/B 对比里会把两边都空的情况说成「属性一致」——
/// 那是一句看起来很确定、实际上是空话的结论。
///
/// 所以这里的规则只有一条：**不知道就说不知道**。
/// </summary>
internal static class AudioAttributesText
{
    /// <summary>还没读过 metadata 时显示的词。整个界面上只有这一种写法。</summary>
    public const string Unknown = "未读取";

    /// <summary>「44100 Hz · 16 bit · 2 ch · 1.00 s · 1411 kbps」，没有的字段直接省略。</summary>
    public static string Format(AudioAttributes? attributes)
    {
        if (attributes is null || attributes.IsEmpty)
        {
            return Unknown;
        }

        var parts = new List<string>(5);

        if (attributes.Format is { Length: > 0 } format)
        {
            parts.Add(format);
        }

        if (attributes.SampleRate is { } sampleRate)
        {
            parts.Add($"{sampleRate:N0} Hz");
        }

        if (attributes.BitDepth is { } bitDepth)
        {
            parts.Add($"{bitDepth} bit");
        }

        if (attributes.Channels is { } channels)
        {
            parts.Add($"{channels} ch");
        }

        if (attributes.Duration is { } duration)
        {
            parts.Add(FormatDuration(duration));
        }

        if (attributes.Bitrate is { } bitrate)
        {
            // FLAC / MP3 的比特率天然是平均值，用「≈」而不是「=」。
            // 给一个看起来精确、实际是估算的数字比不给更危险。
            var prefix = IsAverageBitrate(attributes.Format) ? "≈" : string.Empty;
            parts.Add($"{prefix}{bitrate:N0} kbps");
        }

        return parts.Count == 0 ? Unknown : string.Join(" · ", parts);
    }

    /// <summary>时长：1 秒以内用毫秒，1 分钟以内用秒，再长用 mm:ss。</summary>
    public static string FormatDuration(double seconds)
    {
        if (seconds < 0)
        {
            return Unknown;
        }

        if (seconds < 1)
        {
            return $"{seconds * 1000:F0} ms";
        }

        if (seconds < 60)
        {
            return $"{seconds:F2} s";
        }

        var minutes = (int)(seconds / 60);
        var remainder = seconds - (minutes * 60);

        return $"{minutes}:{remainder:00.0}";
    }

    /// <summary>单个字段的显示（用于「文件浏览」那种一列一个字段的表格）。</summary>
    public static string OrUnknown(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Unknown : value;

    /// <summary>数值字段的显示。</summary>
    public static string OrUnknown(long? value, string suffix = "") =>
        value is null ? Unknown : $"{value.Value:N0}{suffix}";

    private static bool IsAverageBitrate(string? format) =>
        string.Equals(format, "FLAC", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "MP3", StringComparison.OrdinalIgnoreCase);
}

/// <summary>「包视图」里的一行。</summary>
public sealed record SoundPackageRow(SoundPackageDuplicateSummary Source)
{
    public string Name => Source.Name;

    public string PackagePath => Source.PackagePath;

    /// <summary>有几个对手包。</summary>
    public int PartnerCount => Source.PartnerCount;

    /// <summary>这个包里跨包重复的音频数。</summary>
    public int DuplicateFileCount => Source.DuplicateFileCount;

    /// <summary>包自己的音频数。</summary>
    public int FileCount => Source.FileCount;

    public long TotalSize => Source.TotalSize;

    public string SizeText => ViewModels.SizeText.Format(Source.TotalSize);

    /// <summary>
    /// 「包内 124 个音频 · 其中跨包重复 61 个 · 3 个对手包 · 1.4 GB」。
    ///
    /// ⚠️ 「其中」这两个字是必须的。需求 §三 明确禁止把包内总数和重复数
    /// 并列成「124 个音频 · 61 个重复」—— 那样用户没法判断
    /// 「到底 124 个都重复，还是只重复了 61 个」。
    /// </summary>
    public string SummaryText =>
        $"包内 {FileCount:N0} 个音频 · 其中跨包重复 {DuplicateFileCount:N0} 个 · "
        + $"{PartnerCount:N0} 个对手包 · {SizeText}";
}

/// <summary>「包对视图」里的一行。</summary>
public sealed record PackagePairRow(SoundPackagePair Source)
{
    public string NameA => Source.NameA;

    public string NameB => Source.NameB;

    public string PackagePathA => Source.PackagePathA;

    public string PackagePathB => Source.PackagePathB;

    public int SharedFileCount => Source.SharedFileCount;

    public int FileCountA => Source.FileCountA;

    public int FileCountB => Source.FileCountB;

    public long SharedBytes => Source.SharedBytes;

    public string SharedBytesText => ViewModels.SizeText.Format(Source.SharedBytes);

    /// <summary>「A 2,932 个音频」——两侧各自的规模，绝不和重复数混在一起。</summary>
    public string SideAText => $"{NameA}（{FileCountA:N0} 个音频）";

    public string SideBText => $"{NameB}（{FileCountB:N0} 个音频）";

    /// <summary>
    /// 重叠程度 —— ⚠️ 【必须说出方向】。
    ///
    /// ============================================================
    /// 【旧版这里写的是「一侧被完全覆盖」】
    /// ============================================================
    /// 用户看完不知道到底是 A 被 B 覆盖、还是 B 被 A 覆盖 ——
    /// 而这恰恰是他决定「删哪一个、往哪个方向合并」的唯一依据。
    /// 一句没有方向的结论等于没有结论。
    ///
    /// 「部分重叠」是界面上最需要提醒用户的一种情况（需求 §十五）：
    /// 用户看到「61 个重复」很容易以为删了只损失 61 个，
    /// 实际上【整个包】都会进回收站 —— 包括那些不重复的。
    /// </summary>
    public string OverlapText => Source.IsPartialOverlap
        ? "部分重叠"
        : Source.CoversAllOfA && Source.CoversAllOfB
            ? "两边完全一致"
            : Source.CoversAllOfA
                // A 里每一个算过 Hash 的文件都能在 B 里找到 ⟹ B 包含 A。
                ? "B 完全包含 A"
                : "A 完全包含 B";

    public bool IsPartialOverlap => Source.IsPartialOverlap;

    /// <summary>「A 2,932 · B 2,940 · 共有重复 1,466 个音频（1.4 GB）」。</summary>
    public string SummaryText =>
        $"A {FileCountA:N0} · B {FileCountB:N0} · 共有重复 {SharedFileCount:N0} 个音频（{SharedBytesText}）";
}

/// <summary>
/// A / B 对比里【一侧】的包信息（需求 §四：两侧各有各的文件数、总大小、打开文件夹）。
///
/// ⚠️ A 和 B 是同一套数据的两个视角，不是「两个扫描结果」。
/// 本对象只是把 <see cref="SoundPackageProfile"/> 里已经算好的数字摆出来。
/// </summary>
public sealed class PackageSideViewModel(string sideLabel, string title) : ObservableObject
{
    private string _name = "—";
    private string _fullPath = string.Empty;
    private int _fileCount;
    private int _hashedFileCount;
    private long _totalSize;
    private string _formatText = AudioAttributesText.Unknown;

    /// <summary>「A」/「B」—— 用于拼按钮文字「删除整个音效包 A」。</summary>
    public string SideLabel { get; } = sideLabel;

    /// <summary>「音效包 A」/「音效包 B」。</summary>
    public string Title { get; } = title;

    public string Name
    {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    public string FullPath
    {
        get => _fullPath;
        private set
        {
            if (SetProperty(ref _fullPath, value))
            {
                OnPropertyChanged(nameof(HasPath));
            }
        }
    }

    /// <summary>选好了一对包（用来决定「打开文件夹」「删除」能不能点）。</summary>
    public bool HasPath => !string.IsNullOrWhiteSpace(FullPath);

    /// <summary>包自己的音频数 —— 【不是】重复数。</summary>
    public int FileCount
    {
        get => _fileCount;
        private set
        {
            if (SetProperty(ref _fileCount, value))
            {
                OnPropertyChanged(nameof(FileCountText));
            }
        }
    }

    public long TotalSize
    {
        get => _totalSize;
        private set
        {
            if (SetProperty(ref _totalSize, value))
            {
                OnPropertyChanged(nameof(TotalSizeText));
            }
        }
    }

    /// <summary>「2,932 个音频」。</summary>
    public string FileCountText => $"{FileCount:N0} 个音频";

    /// <summary>
    /// 包内【算过 Hash 且去重后】的文件数。
    ///
    /// ⚠️ 它和 <see cref="FileCount"/> 是两个数：还没算过 Hash 的文件
    /// 「有没有重复」是未知的。删除确认窗口靠这两个数之差
    /// 告诉用户「有多少内容其实还没分析过」。
    /// </summary>
    public int HashedFileCount
    {
        get => _hashedFileCount;
        private set
        {
            if (SetProperty(ref _hashedFileCount, value))
            {
                OnPropertyChanged(nameof(HashedFileCountText));
            }
        }
    }

    /// <summary>「已分析 2,900 个」。</summary>
    public string HashedFileCountText => $"已分析 {HashedFileCount:N0} 个";

    public string TotalSizeText => ViewModels.SizeText.Format(TotalSize);

    /// <summary>「✓ 一致（.wav）」/「⚠ 混合格式（.wav 120 · .mp3 4）」（需求 §十二）。</summary>
    public string FormatText
    {
        get => _formatText;
        private set => SetProperty(ref _formatText, value);
    }

    /// <summary>清空（还没选对比对象时）。</summary>
    public void Clear()
    {
        Name = "—";
        FullPath = string.Empty;
        FileCount = 0;
        HashedFileCount = 0;
        TotalSize = 0;
        FormatText = AudioAttributesText.Unknown;
    }

    /// <summary>用 Core 的对照结果填上。</summary>
    public void Load(SoundPackageProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        Name = profile.Name;
        FullPath = profile.PackagePath;
        FileCount = profile.FileCount;
        HashedFileCount = profile.HashedFileCount;
        TotalSize = profile.TotalSize;
        FormatText = profile.Formats.Describe();
    }
}
