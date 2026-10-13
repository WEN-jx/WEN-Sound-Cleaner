using WENSoundCleaner.Core.FolderDiff;

namespace WENSoundCleaner.Core.Merge;

/// <summary>
/// 合并计划里的一条 —— 「这一个文件要怎么处理」。
///
/// ⚠️ 它只是【一条执行明细】，不是「让用户做决定的一行」。
/// 本层没有任何需要用户逐条回答的问题（见 <see cref="MergeAction"/>）。
/// </summary>
/// <param name="Reason">为什么进计划（相同 / 源独有 / 冲突）。</param>
/// <param name="Action">要做的动作。</param>
/// <param name="RelativePath">相对路径。源和目标用的是同一条 —— 本层从不改名、从不覆盖。</param>
/// <param name="Source">源文件。</param>
/// <param name="ExistingTarget">目标位置上已经存在的文件（只有冲突才有）。</param>
public sealed record MergePlanItem(
    MergeItemReason Reason,
    MergeAction Action,
    string RelativePath,
    FileSideInfo Source,
    FileSideInfo? ExistingTarget)
{
    /// <summary>这个条目会真的写文件。</summary>
    public bool WritesFile => Action == MergeAction.Copy;

    /// <summary>这是一条内容冲突（同名但内容不同）。</summary>
    public bool IsConflict => Reason == MergeItemReason.Conflict;
}

/// <summary>
/// 一份合并计划 —— 就是预览窗口上给用户看的那份东西。
///
/// ============================================================
/// 【它是纯数据，不碰任何文件】
/// ============================================================
/// 算计划的过程只读数据库，一个字节都不会写。
/// 用户取消的话这份计划直接被丢掉。
/// </summary>
/// <param name="PackagePathA">A 包路径。</param>
/// <param name="PackagePathB">B 包路径。</param>
/// <param name="Direction">合并方向。</param>
/// <param name="Items">逐条计划。</param>
/// <param name="TargetOnlyCount">目标包里有、源包里没有的文件数（不需要任何动作）。</param>
/// <param name="DeleteSourceAfterMerge">合并成功并验证之后，是否删除源音效包。</param>
public sealed record MergePlan(
    string PackagePathA,
    string PackagePathB,
    MergeDirection Direction,
    IReadOnlyList<MergePlanItem> Items,
    int TargetOnlyCount,
    bool DeleteSourceAfterMerge)
{
    /// <summary>空的计划（还没选包）。</summary>
    public static readonly MergePlan Empty = new(
        string.Empty, string.Empty, MergeDirection.AtoB, [], 0, false);

    /// <summary>源包路径（A → B 时是 A）。</summary>
    public string SourcePackagePath =>
        Direction == MergeDirection.AtoB ? PackagePathA : PackagePathB;

    /// <summary>目标包路径（A → B 时是 B）。</summary>
    public string TargetPackagePath =>
        Direction == MergeDirection.AtoB ? PackagePathB : PackagePathA;

    /// <summary>源包显示名。</summary>
    public string SourceName => PathHelper.LastSegment(SourcePackagePath);

    /// <summary>目标包显示名。</summary>
    public string TargetName => PathHelper.LastSegment(TargetPackagePath);

    /// <summary>方向箭头文字：「A → B」。</summary>
    public string DirectionText =>
        Direction == MergeDirection.AtoB ? "A → B" : "B → A";

    /// <summary>目标音效包的显示名（「最终以它为准」的那一个）。</summary>
    public string TargetSideLabel => Direction == MergeDirection.AtoB ? "B" : "A";

    /// <summary>源音效包的显示名。</summary>
    public string SourceSideLabel => Direction == MergeDirection.AtoB ? "A" : "B";

    /// <summary>会真的被复制过去的文件数。</summary>
    public int CopyCount
    {
        get
        {
            var count = 0;

            foreach (var item in Items)
            {
                if (item.WritesFile)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>
    /// 内容已经在目标音效包里、不需要复制的文件数。
    ///
    /// ⚠️ 它和 <see cref="SkipCount"/> 不是一回事：<see cref="SkipCount"/>
    /// 还包括那些「同名但内容不同」的冲突文件。预览里必须分开说 ——
    /// 把两者并成一句「将跳过 2 个」，用户就分不清
    /// 「这两个文件是因为内容一样才跳过」还是「因为冲突才跳过」。
    /// </summary>
    public int IdenticalCount
    {
        get
        {
            var count = 0;

            foreach (var item in Items)
            {
                if (item.Reason == MergeItemReason.Identical)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>会被跳过的文件数（内容已经在目标包里 / 同名但内容不同）。</summary>
    public int SkipCount
    {
        get
        {
            var count = 0;

            foreach (var item in Items)
            {
                if (item.Action == MergeAction.Skip)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>同名但内容不同的文件数。这些文件【两边都不会被动】。</summary>
    public int ConflictCount
    {
        get
        {
            var count = 0;

            foreach (var item in Items)
            {
                if (item.IsConflict)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>要复制的字节数合计。</summary>
    public long CopyBytes
    {
        get
        {
            long total = 0;

            foreach (var item in Items)
            {
                if (item.WritesFile)
                {
                    total += item.Source.FileSize;
                }
            }

            return total;
        }
    }

    /// <summary>一对包都没有（还没选）。</summary>
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(PackagePathA) && !string.IsNullOrWhiteSpace(PackagePathB);

    /// <summary>没有文件需要复制（源包的内容已经全在目标包里）。</summary>
    public bool HasNothingToCopy => CopyCount == 0;

    /// <summary>
    /// 可以开始合并。
    ///
    /// ⚠️ 只有「没选包」才拦。有冲突【不拦】——
    /// 冲突的文件本来就不会被碰（<see cref="MergeAction.Skip"/>），
    /// 该复制的那部分照样应该复制过去。
    /// </summary>
    public bool CanExecute => IsValid;

    /// <summary>
    /// 允许删除源音效包。
    ///
    /// ============================================================
    /// 【为什么有冲突就不许删源包】
    /// ============================================================
    /// 冲突的含义是「同一条路径，源包和目标包各有一份内容不同的文件」。
    /// 合并之后目标包拿到的是它自己那一份 —— 也就是说
    /// <b>源包里的那一份在目标包里【没有对应物】</b>。
    ///
    /// 这时候把源包删掉，就等于把那些只存在于源包里的内容一起送走。
    /// 那正是用户最怕的事。所以：目标包还没有包含源包的全部内容时，
    /// 本层【拒绝】删除源包，并且把原因如实说出来。
    ///
    /// 换句话说：能不能删源包，判据是「目标包现在是不是已经包含了源包的全部内容」，
    /// 而不是「用户勾没勾那个框」。
    /// </summary>
    public bool CanDeleteSource => IsValid && ConflictCount == 0;
}
