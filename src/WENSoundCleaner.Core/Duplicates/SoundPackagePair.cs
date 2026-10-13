namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 一对【有重复关系】的音效包。
///
/// ============================================================
/// 【这是「精确重复」和「音效包」之间缺的那一环】
/// ============================================================
/// 精确重复发现的是「这个 Hash 有两份」。但用户管理资产的单位是【文件夹】，
/// 所以他真正要看的句子是：
///
///     「A 这个包和 B 那个包，是同一批素材」
///
/// 本对象就是这句话的数据形态：把 <see cref="DuplicateFilePair"/> 按
/// 【父文件夹】聚合起来。A 和 B 的先后是稳定的（按路径排序），
/// 所以同一对包不会既出现 (A,B) 又出现 (B,A)。
///
/// ============================================================
/// 【两个数字必须分开表达（需求 §三）】
/// ============================================================
/// 界面上出现过「124 个音频 · 61 个重复」这种写法，把两个完全不同的量
/// 并列成一句话 —— 用户没法判断「到底是 124 个都重复，还是只重复了 61 个」。
/// 它们是两个问题：
///
///   · <see cref="FileCountA"/>  = A 包【自己】有几个音频（124）；
///   · <see cref="SharedFileCount"/> = A 和 B【共有】几个音频（61）。
///
/// 而且这不是边缘情况：真实库里 12,952 对包中有 5,486 对（42%）
/// 的重复数【小于】包内音频数。所以两个数字必须各有各的位置。
///
/// ============================================================
/// 【一个包可以同时对上很多个包（需求 §七）】
/// ============================================================
/// 真实数据里平均每个包有 8.65 个对手，最多的一个有 106 个。
/// 所以 A 和 B 只是「这一对」，绝不能被当成「A 的那一组」——
/// 本对象只描述两个包之间的一条边，不描述任何分组。
/// </summary>
/// <param name="PackagePathA">A 包目录的完整路径（带结尾反斜杠）。</param>
/// <param name="PackagePathB">B 包目录的完整路径。</param>
/// <param name="SharedFileCount">两边内容相同的【不同 Hash】数。</param>
/// <param name="SharedBytes">这些重复文件的字节数（单边，不含副本）。</param>
/// <param name="FileCountA">A 包自己的 ACTIVE 音频文件数（含未算 Hash 的）。</param>
/// <param name="TotalSizeA">A 包这些音频的大小之和。</param>
/// <param name="HashedFileCountA">A 包里【算过 Hash 且去重后】的文件数。</param>
/// <param name="FileCountB">B 包自己的 ACTIVE 音频文件数。</param>
/// <param name="TotalSizeB">B 包这些音频的大小之和。</param>
/// <param name="HashedFileCountB">B 包里算过 Hash 且去重后的文件数。</param>
public sealed record SoundPackagePair(
    string PackagePathA,
    string PackagePathB,
    int SharedFileCount,
    long SharedBytes,
    int FileCountA,
    long TotalSizeA,
    int HashedFileCountA,
    int FileCountB,
    long TotalSizeB,
    int HashedFileCountB)
{
    /// <summary>A 包的显示名（目录名，不含路径）。</summary>
    public string NameA => PathHelper.LastSegment(PackagePathA);

    /// <summary>B 包的显示名。</summary>
    public string NameB => PathHelper.LastSegment(PackagePathB);

    /// <summary>
    /// A 里【每一个算过 Hash 的文件】都能在 B 里找到。
    ///
    /// 注意用的是 <see cref="HashedFileCountA"/> 而不是 <see cref="FileCountA"/>：
    /// 如果 A 里有文件还没算过 Hash，那它们【不知道】有没有重复，
    /// 不能算作「已覆盖」。用 FileCountA 会在包内有自身重复时误判。
    /// </summary>
    public bool CoversAllOfA => HashedFileCountA > 0 && SharedFileCount >= HashedFileCountA;

    /// <summary>B 里每一个算过 Hash 的文件都能在 A 里找到。</summary>
    public bool CoversAllOfB => HashedFileCountB > 0 && SharedFileCount >= HashedFileCountB;

    /// <summary>
    /// 只重复了一部分 —— 删掉整个包会连带删掉不重复的内容（需求 §十五）。
    ///
    /// 这是界面上最需要提醒用户的一种情况：用户看到「61 个重复」
    /// 很容易以为删了只损失 61 个，实际上整个包都会进回收站。
    /// </summary>
    public bool IsPartialOverlap => !CoversAllOfA && !CoversAllOfB;

    /// <summary>A 里【没有】在 B 里出现过的音频数（保守估计）。</summary>
    public int UnsharedFileCountA => Math.Max(HashedFileCountA - SharedFileCount, 0);

    /// <summary>B 里没有在 A 里出现过的音频数（保守估计）。</summary>
    public int UnsharedFileCountB => Math.Max(HashedFileCountB - SharedFileCount, 0);
}
