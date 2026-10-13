namespace WENSoundCleaner.Core.Duplicates;

/// <summary>包内某一种扩展名的音频数量与总大小。</summary>
/// <param name="Extension">扩展名，统一小写带点，例如 <c>.wav</c>。</param>
/// <param name="FileCount">这种扩展名的文件数。</param>
/// <param name="TotalSize">这些文件的大小之和。</param>
public sealed record PackageFormatCount(string Extension, int FileCount, long TotalSize);

/// <summary>
/// 一个音效包的格式构成（需求 §十二：包格式一致性）。
///
/// ============================================================
/// 【为什么要显示这个】
/// ============================================================
/// 「⚠ 混合格式」是用户判断「这个包是不是一个正规的素材包」的一条线索：
/// 一个正经的 Boom Library 包里不该同时躺着 .wav 和 .mp3。
/// 混着通常意味着这个文件夹被手工拼过 —— 那它和另一个包的「重复」
/// 就更可能只是部分重合。
///
/// ============================================================
/// 【为什么用扩展名而不是解析出来的 Format】
/// ============================================================
/// 因为 <c>Files.Format</c> 这一列在真实库里 53.7 万行【全是空的】
/// （建表时预留了，但从来没有写过）。扩展名是唯一现在就有值的信号。
///
/// 补读 metadata 之后 Format 会有值，届时「扩展名说 .wav、实际是 MP3」
/// 这种不一致会由 §十三 的属性对比暴露出来 ——
/// 两件事各有各的位置，不混在一起。
/// </summary>
/// <param name="Entries">按文件数从多到少排序的构成明细。</param>
public sealed record PackageFormatSummary(IReadOnlyList<PackageFormatCount> Entries)
{
    /// <summary>空的构成（没有音频的目录）。</summary>
    public static readonly PackageFormatSummary Empty = new([]);

    /// <summary>包里有超过一种格式。</summary>
    public bool IsMixed => Entries.Count > 1;

    /// <summary>包里只有一种格式（正常素材包的样子）。</summary>
    public bool IsUniform => Entries.Count == 1;

    /// <summary>包里一个音频都没有（不该出现在对比里，用于断言）。</summary>
    public bool IsEmpty => Entries.Count == 0;

    /// <summary>数量最多的那种扩展名。</summary>
    public string PrimaryExtension => Entries.Count > 0 ? Entries[0].Extension : "—";

    /// <summary>包内音频总数（各格式之和）。</summary>
    public int TotalFiles
    {
        get
        {
            var total = 0;
            foreach (var entry in Entries)
            {
                total += entry.FileCount;
            }

            return total;
        }
    }

    /// <summary>
    /// 给界面用的一句话，例如「✓ 一致（.wav）」或「⚠ 混合格式（.wav 120 · .mp3 4）」。
    /// </summary>
    public string Describe()
    {
        if (IsEmpty)
        {
            return "—";
        }

        if (IsUniform)
        {
            return $"✓ 一致（{PrimaryExtension}）";
        }

        var parts = new List<string>(Entries.Count);
        foreach (var entry in Entries)
        {
            parts.Add($"{entry.Extension} {entry.FileCount:N0}");
        }

        return $"⚠ 混合格式（{string.Join(" · ", parts)}）";
    }
}
