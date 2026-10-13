namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 「包视图」里的一行：一个【存在跨音效包重复】的音效包。
///
/// ============================================================
/// 【为什么除了包对视图，还要有包视图（需求 §七 + 用户选择）】
/// ============================================================
/// 真实数据是 12,952 对 / 2,993 个包，平均一个包 8.65 个对手，
/// 最多的一个有 106 个对手。
///
/// 按「包对」看，那个 106 个对手的包会在列表里出现 106 次 ——
/// 翻找起来很累。按「包」看就只有一行，点进去再选要跟谁比。
///
/// 两个视图的数据是同一份（同一个聚合结果），只是组织方式不同，
/// 所以它们不可能给出互相矛盾的结论。
/// </summary>
/// <param name="PackagePath">包目录的完整路径。</param>
/// <param name="PartnerCount">有几个对手包（去重后的邻接度）。</param>
/// <param name="DuplicateFileCount">
/// 这个包里有几个音频是【跨包重复】的（不同 Hash 数，跨所有对手去重）。
///
/// ⚠️ 这个数【不是】把每一对的重复数加起来 —— 一个 Hash 可能同时出现在
/// 三个包里，加两次就重复计数了。
/// </param>
/// <param name="FileCount">包自己的 ACTIVE 音频文件数。</param>
/// <param name="TotalSize">包内音频的大小之和。</param>
public sealed record SoundPackageDuplicateSummary(
    string PackagePath,
    int PartnerCount,
    int DuplicateFileCount,
    int FileCount,
    long TotalSize)
{
    /// <summary>包的显示名（目录名，不含路径）。</summary>
    public string Name => PathHelper.LastSegment(PackagePath);

    /// <summary>包里的音频一个都不跨包重复（不该出现在结果里，用于断言）。</summary>
    public bool HasNoDuplicates => DuplicateFileCount == 0;
}
