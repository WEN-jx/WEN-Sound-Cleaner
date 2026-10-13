using WENSoundCleaner.Core.FolderDiff;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 「对比结果页」里的一行文件明细（需求 §二）。
///
/// ============================================================
/// 【它只回答「这个文件长什么样」，不回答「要不要动它」】
/// ============================================================
/// 需求 §九 明确要求这是给【声音后期】的人看的，不是给开发者看的：
///   · 不显示 Hash 的完整值（只显示前 16 位，鼠标悬停才有全部）；
///   · 不知道的字段一律写「未读取」，绝不写 0、也绝不写「一致」；
///   · 「路径不同但内容相同」必须说出来 —— 那是重复文件，不是冲突。
/// </summary>
/// <param name="Filename">文件名（A 侧优先，A 侧没有就用 B 侧的）。</param>
/// <param name="SizeText">文件大小。</param>
/// <param name="RelativePathText">所在相对路径。两边路径不一样时会同时写出来。</param>
/// <param name="FormatText">文件格式。数据库里没读过就退化成扩展名。</param>
/// <param name="DurationText">时长。没读过就是「未读取」。</param>
/// <param name="HashText">SHA-256（截断显示）。没算过就是「未计算」。</param>
/// <param name="NoteText">这一行值得提醒的一句话（路径不同 / 内容不同 / 没算 Hash）。</param>
/// <param name="FullHash">完整 Hash（鼠标悬停用），没有就是空串。</param>
public sealed record DiffFileRow(
    string Filename,
    string SizeText,
    string RelativePathText,
    string FormatText,
    string DurationText,
    string HashText,
    string NoteText,
    string FullHash)
{
    /// <summary>从 Core 的差异条目造一行。</summary>
    public static DiffFileRow From(DiffEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var side = entry.A ?? entry.B;

        return new DiffFileRow(
            Filename: entry.Filename,
            SizeText: ViewModels.SizeText.Format(entry.FileSize),
            RelativePathText: BuildPathText(entry),
            FormatText: BuildFormatText(side),
            DurationText: BuildDurationText(side),
            HashText: BuildHashText(entry),
            NoteText: BuildNoteText(entry),
            FullHash: entry.FileHash ?? string.Empty);
    }

    /// <summary>
    /// SHA-256 的显示。
    ///
    /// ⚠️ 用 <see cref="DiffEntry.HashKnown"/> 而不是「有没有一个非空的 Hash」：
    /// 冲突行可能【只有一边】算过 Hash（补读跑了一半），那时候
    /// 显示另一边的 Hash 会让用户以为「这一条的内容已经确认过了」——
    /// 而实际上两边是不是同一个内容，现在根本不知道。
    /// 不知道就说不知道，具体的那一边在合并窗口里会完整列出来。
    /// </summary>
    private static string BuildHashText(DiffEntry entry) =>
        entry.HashKnown ? Shorten(entry.FileHash) : "未计算";

    /// <summary>
    /// 所在相对路径。
    ///
    /// ⚠️ 两边路径不一样时【必须都写出来】：那一类正是需求 §八 说的
    /// 「路径不同但内容 Hash 一致」的重复文件。只写一条路径的话，
    /// 用户会以为另一边也是同一个位置，合并时就会奇怪「为什么没复制」。
    /// </summary>
    private static string BuildPathText(DiffEntry entry) => entry.PathsDiffer
        ? $"A: {entry.RelativePathA}　·　B: {entry.RelativePathB}"
        : entry.RelativePath;

    /// <summary>
    /// 文件格式。
    ///
    /// ⚠️ 数据库里的 Format 是「补读音频信息」跑出来的，真实库里 53.7 万行一个都没填过。
    /// 那时候退回【扩展名】—— 扩展名是从文件名来的，永远知道，而且它是真话
    /// （.wav 就是 .wav），只是不如文件头里的容器格式准确。
    /// 绝不因为读不到格式就写「未读取」而把明明知道的扩展名也丢掉。
    /// </summary>
    private static string BuildFormatText(FileSideInfo? side)
    {
        if (side is null)
        {
            return AudioAttributesText.Unknown;
        }

        return side.Attributes.Format is { Length: > 0 } format
            ? format
            : side.Extension is { Length: > 0 } extension
                ? extension
                : AudioAttributesText.Unknown;
    }

    /// <summary>时长：只有真读过文件头才有，否则就是「未读取」。</summary>
    private static string BuildDurationText(FileSideInfo? side) =>
        side?.Attributes.Duration is { } duration
            ? AudioAttributesText.FormatDuration(duration)
            : AudioAttributesText.Unknown;

    private static string BuildNoteText(DiffEntry entry) => entry.Category switch
    {
        DiffCategory.Identical when entry.PathsDiffer =>
            "路径不同、内容相同（重复文件）",

        DiffCategory.Conflict when !entry.HashKnown =>
            "还没算过 Hash，无法确认内容是否相同",

        DiffCategory.Conflict => "同一条路径、内容不同",

        _ => string.Empty,
    };

    private static string Shorten(string? hash) => hash switch
    {
        null or "" => "未计算",
        { Length: <= 16 } => hash,
        _ => hash[..16] + "…",
    };
}

/// <summary>
/// 对比结果页里【一类文件】的摘要行（需求 §二）。
///
/// ============================================================
/// 【默认只显示摘要，点开才列文件 —— 而且点开时才真的造行对象】
/// ============================================================
/// 需求 §二 明确要求「默认不要显示全部文件」，§九 要求「默认只显示摘要」。
/// 这不只是界面好看：真实库里一个包可以有几千个文件，四个分类
/// 一次性造出上万个行对象，正是这个项目一直在避免的事。
///
/// 所以 <see cref="Files"/> 是【惰性】的 —— 只有第一次展开才造，
/// 而且有 <see cref="MaxRows"/> 上限。<see cref="Count"/> 永远是真实数量，
/// 界面必须同时显示「只列出前 N 个」。
///
/// ============================================================
/// 【⚠️ 这一类行上【没有】任何「保留哪一份」的动作】
/// ============================================================
/// 本页属于【音效包级】：它回答的是「这两个音效包是什么关系」。
/// 「同名的两个文件留哪一份」是【文件级】的问题，属于「精确重复」那一页。
///
/// 所以这里的唯一动作是「打开 A / B 所在文件夹」——
/// 那是【看】，不是【改】。整包的整理动作在页面最下面的「整理方式」那一段。
/// </summary>
public sealed class DiffCategoryRow : ObservableObject
{
    /// <summary>一类里最多列出多少行明细。</summary>
    public const int MaxRows = 2_000;

    private readonly IReadOnlyList<DiffEntry> _entries;

    private bool _isExpanded;
    private bool _loaded;

    /// <param name="category">哪一类。</param>
    /// <param name="entries">这一类的全部条目。</param>
    /// <param name="sideAPath">A 包目录（「打开 A 所在文件夹」用）。</param>
    /// <param name="sideBPath">B 包目录。</param>
    public DiffCategoryRow(
        DiffCategory category,
        IReadOnlyList<DiffEntry> entries,
        string sideAPath,
        string sideBPath)
    {
        ArgumentNullException.ThrowIfNull(entries);

        Category = category;
        _entries = entries;
        SideAPath = sideAPath;
        SideBPath = sideBPath;
    }

    /// <summary>哪一类。</summary>
    public DiffCategory Category { get; }

    /// <summary>A 包目录。</summary>
    public string SideAPath { get; }

    /// <summary>B 包目录。</summary>
    public string SideBPath { get; }

    /// <summary>这一类一共有多少个文件（真实数量，不受明细上限影响）。</summary>
    public int Count => _entries.Count;

    /// <summary>这一类占多少字节。</summary>
    public long TotalBytes
    {
        get
        {
            long total = 0;

            foreach (var entry in _entries)
            {
                total += entry.FileSize;
            }

            return total;
        }
    }

    /// <summary>「96 个文件 · 192 KB」。</summary>
    public string CountText => $"{Count:N0} 个文件 · {ViewModels.SizeText.Format(TotalBytes)}";

    /// <summary>「✓ 相同文件」/「← A 独有」/「→ B 独有」/「⚠ 内容冲突」。</summary>
    public string HeaderText => Category switch
    {
        DiffCategory.Identical => "✓ 相同文件",
        DiffCategory.OnlyInA => "← A 独有",
        DiffCategory.OnlyInB => "→ B 独有",
        _ => "⚠ 内容冲突",
    };

    // ================================================================
    // 统计卡片用的四个字段（Stage 9.3）
    //
    // ================================================================
    // 「差异统计」那一段是【四张小卡片】，不是一张大表格：
    // 大数字在上、名称在中、一句解释在下。
    //
    // ⚠️ 这四组字段和上面的 HeaderText / CountText 是【两套】：
    //    · HeaderText 带着 ✓ ← → ⚠ 图标，是折叠区里那一行的标题；
    //    · TitleText  是干净的「相同文件」四个字，是卡片上的名称。
    //    把它们合成一个属性的话，要么卡片上多出一个图标，
    //    要么折叠区那一行少一个图标 —— 两边都会变难看。
    // ================================================================

    /// <summary>卡片左上角的小图标（✓ / ← / → / ⚠）。</summary>
    public string IconText => Category switch
    {
        DiffCategory.Identical => "✓",
        DiffCategory.OnlyInA => "←",
        DiffCategory.OnlyInB => "→",
        _ => "⚠",
    };

    /// <summary>卡片上的名称：相同文件 / A 独有 / B 独有 / 内容冲突。</summary>
    public string TitleText => Category switch
    {
        DiffCategory.Identical => "相同文件",
        DiffCategory.OnlyInA => "A 独有",
        DiffCategory.OnlyInB => "B 独有",
        _ => "内容冲突",
    };

    /// <summary>卡片上那句补充说明（一句话说清这一类是什么）。</summary>
    public string CaptionText => Category switch
    {
        DiffCategory.Identical => "两边都有",
        DiffCategory.OnlyInA => "仅存在于 A",
        DiffCategory.OnlyInB => "仅存在于 B",
        _ => "文件内容不同",
    };

    /// <summary>卡片上的大数字（带千分位）。</summary>
    public string CountDisplay => Count.ToString("N0");

    /// <summary>
    /// 卡片该用哪个色调 —— 界面上用它挑颜色，不在视图模型里出现任何 Brush。
    ///
    /// 只有四个取值，和 <see cref="DiffCategory"/> 一一对应：
    /// <c>Ok</c> / <c>Warn</c> / <c>Warn</c> / <c>Danger</c>。
    /// </summary>
    public string AccentKey => Category switch
    {
        DiffCategory.Identical => "Ok",
        DiffCategory.OnlyInA => "Warn",
        DiffCategory.OnlyInB => "Warn",
        _ => "Danger",
    };

    /// <summary>这一类是什么（一句话，给用户看的）。</summary>
    public string HintText => Category switch
    {
        DiffCategory.Identical => "两边内容完全一样。合并时不会复制它们。",
        DiffCategory.OnlyInA => "只有 A 里有。整理方向选 A → B 时，这些会被复制到 B。",
        DiffCategory.OnlyInB => "只有 B 里有。整理方向选 B → A 时，这些会被复制到 A。",

        // ⚠️ 这里【不许】写「必须由你决定留哪一个」—— 本页没有那个入口。
        _ => "同一条相对路径，两边内容不一样。合并不会动它们中的任何一个 —— "
             + "要处理具体文件，请到「精确重复」页面。",
    };

    /// <summary>展开了（明细才可见）。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value))
            {
                return;
            }

            if (value)
            {
                EnsureLoaded();
            }
        }
    }

    /// <summary>这一类的明细行（第一次展开时才造，最多 <see cref="MaxRows"/> 行）。</summary>
    public IReadOnlyList<DiffFileRow> Files { get; private set; } = [];

    /// <summary>明细被上限截断了。</summary>
    public bool IsTruncated => Count > Files.Count;

    /// <summary>「只列出前 2,000 个，其余 N 个未显示。」</summary>
    public string TruncationNote => IsTruncated
        ? $"只列出前 {MaxRows:N0} 个，其余 {Count - Files.Count:N0} 个未显示。"
        : string.Empty;

    /// <summary>这一类里有没有可以「打开所在文件夹」的一侧。</summary>
    public bool CanOpenFolder => Category switch
    {
        DiffCategory.OnlyInA => SideAPath.Length > 0,
        DiffCategory.OnlyInB => SideBPath.Length > 0,
        _ => false,
    };

    /// <summary>「打开 A 所在文件夹」/「打开 B 所在文件夹」（不适用时是空串）。</summary>
    public string OpenFolderText => Category switch
    {
        DiffCategory.OnlyInA => "打开 A 所在文件夹",
        DiffCategory.OnlyInB => "打开 B 所在文件夹",
        _ => string.Empty,
    };

    /// <summary>「打开 A 所在文件夹」要打开的目录。</summary>
    public string OpenFolderPath => Category switch
    {
        DiffCategory.OnlyInA => SideAPath,
        DiffCategory.OnlyInB => SideBPath,
        _ => string.Empty,
    };

    /// <summary>刷新「明细是不是被截断了」这类派生属性。</summary>
    public void NotifyLoaded()
    {
        OnPropertyChanged(nameof(Files));
        OnPropertyChanged(nameof(IsTruncated));
        OnPropertyChanged(nameof(TruncationNote));
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        var take = Math.Min(MaxRows, _entries.Count);
        var rows = new List<DiffFileRow>(take);

        for (var index = 0; index < take; index++)
        {
            rows.Add(DiffFileRow.From(_entries[index]));
        }

        Files = rows;

        NotifyLoaded();
    }
}
