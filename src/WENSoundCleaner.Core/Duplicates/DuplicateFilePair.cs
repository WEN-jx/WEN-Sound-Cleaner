namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 一对【内容完全相同】的音频文件 —— 一个在 A 包里，一个在 B 包里。
///
/// ============================================================
/// 【这一层为什么必须存在】
/// ============================================================
/// Stage 9.1 修正的核心就是这条链路：
///
///     精确重复（Hash 相同）
///       → DuplicateFilePair     ← 就是本对象：具体哪两个文件重复
///       → SoundPackagePair         把这些文件对按【父文件夹】聚合
///       → PackageComparison        A / B 逐行对照
///
/// 「精确重复」页里已经有 Hash 分组了，但那个粒度回答不了
/// 「A 包和 B 包到底哪些文件重复」—— 因为一个 Hash 可能出现在三个包里。
/// 本对象就是「按包拆开之后的那一行」。
///
/// ============================================================
/// 【按 Hash 配对，不是按文件名配对】
/// ============================================================
/// 内容相同不代表名字相同：`Impact_01.wav` 和 `冲击01.wav` 可以逐字节一样。
/// 所以配对依据【只有】<see cref="FileHash"/>，
/// 文件名只用于显示。按文件名配对会把真正重复的漏掉，
/// 还会把只是重名的不同文件凑成一对 —— 两个方向都错。
///
/// ⚠️ 这是【只读的判断依据】，不是删除指令。
/// 用户删的是【整个音效包文件夹】，永远不是这里列出的某一个文件。
/// </summary>
/// <param name="FileHash">两边相同的 SHA-256。</param>
/// <param name="FilenameInA">在 A 包里的文件名（可能和 B 不同）。</param>
/// <param name="PathInA">在 A 包里的完整路径。</param>
/// <param name="FileSize">文件大小。Hash 相同则两边必然一样，所以只存一份。</param>
/// <param name="AttributesInA">A 侧的技术属性。</param>
/// <param name="FilenameInB">在 B 包里的文件名。</param>
/// <param name="PathInB">在 B 包里的完整路径。</param>
/// <param name="AttributesInB">B 侧的技术属性。</param>
public sealed record DuplicateFilePair(
    string FileHash,
    string FilenameInA,
    string PathInA,
    long FileSize,
    AudioAttributes AttributesInA,
    string FilenameInB,
    string PathInB,
    AudioAttributes AttributesInB)
{
    /// <summary>两边的文件名不一样（值得提示一下，否则用户会以为对不上）。</summary>
    public bool NamesDiffer =>
        !string.Equals(FilenameInA, FilenameInB, StringComparison.OrdinalIgnoreCase);

    /// <summary>两边确实有属性不同。</summary>
    public bool AttributesDiffer => AttributesInA.DiffersFrom(AttributesInB);

    /// <summary>具体哪些属性不同（中文，可直接显示）。</summary>
    public IReadOnlyList<string> DifferingFields => AttributesInA.DifferingFieldsFrom(AttributesInB);

    /// <summary>
    /// 至少有一边还没读过 metadata。
    ///
    /// 这时候「属性一样」是【不知道】，不是「确认一样」——
    /// 界面必须区分这两种状态，否则在补读完成之前会给出一个
    /// 看起来很确定、实际上是空话的结论。
    /// </summary>
    public bool MetadataIncomplete => AttributesInA.IsEmpty || AttributesInB.IsEmpty;
}
