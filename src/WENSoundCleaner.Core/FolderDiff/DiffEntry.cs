using WENSoundCleaner.Core.Duplicates;

namespace WENSoundCleaner.Core.FolderDiff;

/// <summary>
/// 一个文件在两个音效包之间的归类。
///
/// ============================================================
/// 【只有四类，而且四类互斥、不重复计数】
/// ============================================================
/// 界面上要回答的问题只有四个（需求 §一）：
///
///   相同文件 —— 两边内容一样；
///   A 独有   —— A 里有、B 里没有；
///   B 独有   —— B 里有、A 里没有；
///   内容冲突 —— 同一条相对路径，两边内容不一样。
///
/// 「同名同 Hash」= 相同；「不同名但 Hash 相同」= 相同（内容重复）；
/// 「同名不同 Hash」= 冲突。这三条是需求 §八 明确规定的，
/// 本枚举就是它们的落点。
///
/// ⚠️ 一个文件【只会】落在其中一类里。冲突的文件【不】同时计入
/// A 独有 / B 独有 —— 否则「A 独有 3 + B 独有 2 + 冲突 3」会让人以为
/// 一共有 8 个差异文件，实际只有 5 条路径。
/// </summary>
public enum DiffCategory
{
    /// <summary>两边内容一样（同路径同 Hash，或者不同路径但 Hash 相同）。</summary>
    Identical,

    /// <summary>只有 A 里有这个内容。</summary>
    OnlyInA,

    /// <summary>只有 B 里有这个内容。</summary>
    OnlyInB,

    /// <summary>同一条相对路径，两边内容不同。必须由用户决定留哪一个。</summary>
    Conflict,
}

/// <summary>
/// 差异条目里【一侧】的文件信息（A 侧或者 B 侧）。
///
/// ⚠️ 一侧可能没有这个文件（例如 A 独有的行，B 侧就是 null），
/// 所以 <see cref="DiffEntry"/> 里的两个字段都是可空的。
/// </summary>
/// <param name="RelativePath">相对音效包根目录的路径，例如 <c>Sub\footstep_01.wav</c>。</param>
/// <param name="FullPath">磁盘上的完整路径。</param>
/// <param name="Filename">文件名（含扩展名）。</param>
/// <param name="FileSize">文件大小，字节。</param>
/// <param name="FileHash">SHA-256。⚠️ 为 null 表示【还没算过 Hash】，
/// 不是「内容和别人不同」—— 见 <see cref="DiffEntry.HashKnown"/>。</param>
/// <param name="Attributes">技术属性（时长 / 采样率 / 位深 / 声道 / 格式 / 比特率）。</param>
public sealed record FileSideInfo(
    string RelativePath,
    string FullPath,
    string Filename,
    long FileSize,
    string? FileHash,
    AudioAttributes Attributes)
{
    /// <summary>这个文件算过 Hash（内容已知）。</summary>
    public bool HashKnown => !string.IsNullOrEmpty(FileHash);

    /// <summary>扩展名（小写带点）。从文件名里取，避免再多查一列。</summary>
    public string Extension
    {
        get
        {
            var dot = Filename.LastIndexOf('.');

            return dot < 0 ? string.Empty : Filename[dot..].ToLowerInvariant();
        }
    }
}

/// <summary>
/// 两个音效包之间【一条】差异 —— 一相对路径一条，或者一个内容一份。
///
/// ============================================================
/// 【为什么 RelativePath 有两个】
/// ============================================================
/// 「内容相同但路径不同」的那一类（需求 §八 说的「重复文件」）里，
/// A 和 B 的相对路径本来就【不一样】。
/// 只留一个 RelativePath 的话，界面上就说不清这个文件在 A 里叫什么、
/// 在 B 里又叫什么 —— 而合并正是按路径落盘的。
/// </summary>
/// <param name="Category">归到哪一类。</param>
/// <param name="A">A 侧的文件（A 里没有这个内容时为 null）。</param>
/// <param name="B">B 侧的文件（B 里没有这个内容时为 null）。</param>
public sealed record DiffEntry(DiffCategory Category, FileSideInfo? A, FileSideInfo? B)
{
    /// <summary>显示用的相对路径：优先用 A 侧的，A 侧没有就用 B 侧的。</summary>
    public string RelativePath => A?.RelativePath ?? B?.RelativePath ?? string.Empty;

    /// <summary>A 侧的相对路径（A 里没有就是空串）。</summary>
    public string RelativePathA => A?.RelativePath ?? string.Empty;

    /// <summary>B 侧的相对路径（B 里没有就是空串）。</summary>
    public string RelativePathB => B?.RelativePath ?? string.Empty;

    /// <summary>两边的相对路径确实不一样（内容一样、位置不一样）。</summary>
    public bool PathsDiffer =>
        A is not null
        && B is not null
        && !string.Equals(A.RelativePath, B.RelativePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>文件名（优先 A 侧）。</summary>
    public string Filename => A?.Filename ?? B?.Filename ?? string.Empty;

    /// <summary>文件大小（优先 A 侧）。</summary>
    public long FileSize => A?.FileSize ?? B?.FileSize ?? 0;

    /// <summary>Hash（优先 A 侧）。</summary>
    public string? FileHash => A?.FileHash ?? B?.FileHash;

    /// <summary>两侧都算过 Hash。</summary>
    public bool HashKnown => (A is null || A.HashKnown) && (B is null || B.HashKnown);
}
