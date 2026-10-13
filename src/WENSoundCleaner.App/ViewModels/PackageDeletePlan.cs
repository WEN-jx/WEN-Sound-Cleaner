namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 删除确认窗口要展示的【一个包】。
///
/// ============================================================
/// 【需求 §十五：确认窗口必须说清「真实影响」】
/// ============================================================
/// 只说「这个包 2,932 个音频 / 1.4 GB」是不够的。
/// 用户是在「A 和 B 共有 1,466 个重复音频」这个语境下按下删除的，
/// 很容易以为「删掉的只是那 1,466 个重复的」——
/// 实际上整个文件夹都会进回收站，包括另外 1,466 个【不重复】的。
///
/// 所以除了包自己的规模，这里还带着：
///   · <see cref="PartnerTitle"/> / <see cref="PartnerName"/>：在和谁比；
///   · <see cref="SharedFileCount"/> / <see cref="SharedBytes"/>：共有多少重复；
///   · <see cref="UnsharedFileCount"/>：这个包里【没有】重复的那部分 ——
///     它们也会一起被删掉，而这一点用户最容易忽略。
///
/// ⚠️ 这是【只读】的数据：生成它不会动任何东西。
/// </summary>
/// <param name="SideLabel">「A」/「B」（用来拼按钮文字「删除整个音效包 A」）。</param>
/// <param name="SideTitle">「音效包 A」/「音效包 B」。</param>
/// <param name="Name">包名（目录名）。</param>
/// <param name="FullPath">包的完整路径。删除和撤销都以它为准。</param>
/// <param name="FileCount">包内 ACTIVE 音频数（含还没算过 Hash 的）。</param>
/// <param name="HashedFileCount">包内算过 Hash 且去重后的文件数。</param>
/// <param name="TotalSize">包内音频总大小。</param>
/// <param name="PartnerTitle">对方是 A 还是 B。</param>
/// <param name="PartnerName">对方包的名字。</param>
/// <param name="SharedFileCount">和对方包共有的重复音频数。</param>
/// <param name="SharedBytes">这些重复音频的字节数（单边）。</param>
public sealed record PackageDeleteEntry(
    string SideLabel,
    string SideTitle,
    string Name,
    string FullPath,
    int FileCount,
    int HashedFileCount,
    long TotalSize,
    string PartnerTitle,
    string PartnerName,
    int SharedFileCount,
    long SharedBytes)
{
    /// <summary>人类可读的大小。</summary>
    public string TotalSizeText => SizeText.Format(TotalSize);

    /// <summary>人类可读的重复数据量。</summary>
    public string SharedBytesText => SizeText.Format(SharedBytes);

    /// <summary>
    /// 「文件数量：2,932 个音频　·　总大小：1.4 GB」。
    ///
    /// ⚠️ 刻意写成【一个字符串】而不是在 XAML 里用 &lt;Run&gt; 拼：
    /// <c>TextBlock.Text</c> 在内容由 &lt;Run&gt; 组成时读出来是空的，
    /// 于是「窗口上到底写了什么」这件事就没法在测试里读出来了 ——
    /// 而确认窗口上的每一个字都是最后一道闸门的一部分。
    /// </summary>
    public string ScaleLabelText => $"文件数量：{FileCount:N0} 个音频　·　总大小：{TotalSizeText}";

    /// <summary>「与音效包 B「Rain」共有 1,466 个重复音频（1.4 GB）」。</summary>
    public string SharedText =>
        $"与{PartnerTitle}「{PartnerName}」共有 {SharedFileCount:N0} 个重复音频（{SharedBytesText}）";

    /// <summary>
    /// 这个包里【算过 Hash 且没有】在对方包里出现的音频数（保守估计）。
    ///
    /// ⚠️ 用 <see cref="HashedFileCount"/> 而不是 <see cref="FileCount"/>：
    /// 还没算过 Hash 的文件【不知道】有没有重复，把它们算成「不重复」
    /// 会夸大损失；算成「重复」又会隐瞒损失。所以只说确定的那部分。
    /// </summary>
    public int UnsharedFileCount => Math.Max(HashedFileCount - SharedFileCount, 0);

    /// <summary>包里确实有【不重复】的内容 —— 删掉它真的会损失东西。</summary>
    public bool HasUnsharedFiles => UnsharedFileCount > 0;

    /// <summary>
    /// 「其中 N 个音频在对方包里没有重复 —— 它们也会一起被移入回收站。」
    ///
    /// 这句话是确认窗口上最重要的一句：它把「删重复」和「删整个包」
    /// 之间的差距直接说出来。
    /// </summary>
    public string UnsharedImpactText =>
        $"其中 {UnsharedFileCount:N0} 个音频在{PartnerTitle}「{PartnerName}」里【没有】重复 —— "
        + "它们也会一起被移入回收站。";

    /// <summary>有多少文件没算过 Hash（这部分「有没有重复」是未知的）。</summary>
    public int UnhashedFileCount => Math.Max(FileCount - HashedFileCount, 0);

    public bool HasUnhashedFiles => UnhashedFileCount > 0;

    /// <summary>「还有 N 个音频没有算过 Hash，它们有没有重复是未知的。」</summary>
    public string UnhashedNoteText =>
        $"另有 {UnhashedFileCount:N0} 个音频还没算过 Hash，它们有没有重复是未知的。";
}

/// <summary>
/// 一次音效包删除的确认数据。
///
/// ⚠️ 这是【只读】的：生成它不会动任何东西，用户取消就什么都不会发生。
/// 真正动手的是调用方在确认窗口返回 true 之后做的事。
///
/// ============================================================
/// 【为什么这里【没有】逐个重复文件的清单】
/// ============================================================
/// 确认窗口要回答的是「我要删掉哪个文件夹、它多大、和对方重合多少」——
/// 是一个【关于文件夹的决定】。
/// 逐行「哪个文件和哪个文件重复」是主面板上的「逐行对照」，
/// 那里看得到、也不承担删除动作。
///
/// 把文件名清单搬进确认窗口，会让这个窗口看起来像
/// 「勾选几个 WAV 然后删掉它们」—— 那正是需求 §19 禁止的形态。
/// </summary>
/// <param name="Entries">要删的每一个包。当前设计一次只删一侧，所以最多一个。</param>
/// <param name="TotalPackages">包数。</param>
/// <param name="TotalFiles">音频文件总数。</param>
/// <param name="TotalBytes">总字节数。</param>
public sealed record PackageDeletePlan(
    IReadOnlyList<PackageDeleteEntry> Entries,
    int TotalPackages,
    int TotalFiles,
    long TotalBytes)
{
    /// <summary>一个包都没勾。</summary>
    public bool IsEmpty => Entries.Count == 0;

    /// <summary>人类可读的总大小。</summary>
    public string TotalSizeText => SizeText.Format(TotalBytes);

    /// <summary>「1 个音效包 · 2,932 个音频 · 1.4 GB」。</summary>
    public string TotalsText => $"{TotalPackages} 个音效包 · {TotalFiles:N0} 个音频 · {TotalSizeText}";

    /// <summary>
    /// 确认按钮上的字。
    ///
    /// ⚠️ 必须和真实动作一致：写「删除整个音效包 A」，不写「确定」「删除」。
    /// 用户按下它的时候必须知道自己要做什么 —— 这是需求 §5 的核心。
    /// </summary>
    public string ConfirmButtonText => Entries.Count switch
    {
        0 => "删除整个文件夹",
        1 => $"删除整个音效包 {Entries[0].SideLabel}",
        _ => "删除整个文件夹",
    };

    /// <summary>「将整个文件夹及其内容移入回收站」这句固定说明里要用的包名。</summary>
    public string ScopeText => Entries.Count == 1
        ? $"将「{Entries[0].Name}」整个文件夹及其内容移入回收站"
        : "将下面每一个文件夹及其内容移入回收站";
}
