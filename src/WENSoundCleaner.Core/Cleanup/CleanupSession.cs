namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 一次清理里被删除的【一个音效包】。
///
/// 需求 §十六 要求「本次清理回收站」能按包展示：包名 / 原始路径 / 文件数 / 大小。
/// 这份数据就来自那条 <see cref="Database.OperationTypes.MovePackageToRecycleBin"/>
/// 汇总行 —— 没有它，一个包会被显示成十几个「目录」（包根 + 每一层子目录）。
/// </summary>
/// <param name="PackagePath">包目录被删之前的完整路径。</param>
/// <param name="Name">包目录名（显示用）。</param>
/// <param name="FileCount">汇总行记录的包内音频数（当初尝试删除的数量）。</param>
/// <param name="TotalBytes">这个包里【确实进了回收站】的音频字节合计。</param>
public sealed record CleanupSessionPackage(
    string PackagePath,
    string Name,
    int FileCount,
    long TotalBytes);

/// <summary>
/// 一次清理会话 —— 对应 <c>Operations</c> 里的一个 <c>BatchId</c>。
///
/// ============================================================
/// 【为什么「一次清理」就是「一个 BatchId」】
/// ============================================================
/// 用户按下一次「发送到回收站」= 一个 BatchId，
/// 成功 / 失败 / 跳过【每一条都写一行】Operations，都带同一个 BatchId。
/// 所以「本次清理回收站」不需要任何新表 —— 它就是按 BatchId 分组。
///
/// ============================================================
/// 【EntryCount 和 UndoableCount 的区别，为什么两个都要有】
/// ============================================================
///   EntryCount    = 这次清理【确实送进回收站】的条目数（文件行 + 目录行）；
///   UndoableCount = 其中【现在还能恢复】的有几个。
///
/// ⚠️ EntryCount 统计的是「真的进去了」，不是「尝试过」——
/// 失败和跳过的行写的是原来的状态（ACTIVE），不算进去。
/// 否则一次彻底失败的清理会显示成「已不可恢复」，
/// 而它其实是「什么都没删」—— 这两句话对用户的意义完全不同。
///
/// 同理，只给 UndoableCount 一个数字也不行：
/// 「已经恢复过了」和「当初就失败了」都会是 0，
/// 但前者不用管，后者需要用户自己去看那些文件还在不在。
///
/// ⚠️ 两个计数【都不含】包级汇总行
/// （<see cref="Database.OperationTypes.MovePackageToRecycleBin"/>）。
/// 它不对应任何真实文件，混进去会让「文件数」凭空多出来。
///
/// ============================================================
/// 【为什么这里没有 SizeText / 格式化字符串】
/// ============================================================
/// 字节转「1.4 GB」是【显示】的事，属于可替换外壳（App），
/// 所以这里只给数字，由界面去格式化。Core 不重复实现一份格式化规则，
/// 免得两处不一致（一个是 1024 进制、一个是 1000 进制这种）。
/// </summary>
/// <param name="BatchId">批次号，例如 <c>20260929-170548-A1B2C3</c>。</param>
/// <param name="OperatedTime">这次清理最后一次操作的时间。</param>
/// <param name="FileCount">这次清理【确实送进回收站】的音频文件数。</param>
/// <param name="TotalBytes">这些音频的字节合计。</param>
/// <param name="EntryCount">这次清理确实送进回收站的条目数（文件 + 目录，不含包汇总行）。</param>
/// <param name="UndoableCount">其中现在还能恢复的条目数。</param>
/// <param name="Packages">这次清理删掉的音效包（文件级清理时为空）。</param>
public sealed record CleanupSession(
    string BatchId,
    DateTime OperatedTime,
    int FileCount,
    long TotalBytes,
    int EntryCount,
    int UndoableCount,
    IReadOnlyList<CleanupSessionPackage> Packages)
{
    /// <summary>这次清理删的是整个音效包（而不是零散文件）。</summary>
    public bool IsPackageCleanup => Packages.Count > 0;

    /// <summary>现在还能恢复（需求 §十七 / §十八：能撤才给按钮）。</summary>
    public bool IsUndoable => UndoableCount > 0;

    /// <summary>
    /// 这次清理的条目已经全部恢复回去了。
    ///
    /// 注意判据是 <see cref="EntryCount"/> &gt; 0 且 <see cref="UndoableCount"/> == 0 ——
    /// 加 EntryCount &gt; 0 是为了区分「全部恢复了」和「这次清理一条都没成功」，
    /// 后者的两个计数也都是 0，但它显然不叫「已恢复」。
    /// </summary>
    public bool IsFullyRestored => EntryCount > 0 && UndoableCount == 0;

    /// <summary>恢复了一部分（需求 §十八：部分恢复之后不许再整批恢复）。</summary>
    public bool IsPartiallyRestored => UndoableCount > 0 && UndoableCount < EntryCount;

    /// <summary>这次清理删的是什么（音效包 / 重复文件 / 空文件夹）。</summary>
    public string KindText => IsPackageCleanup
        ? "音效包"
        : FileCount > 0
            ? "重复文件"
            : "空文件夹";

    /// <summary>
    /// 状态文字（需求 §十六要的「状态 / 能否撤销」）。
    ///
    /// 刻意把「还能恢复几个」写出来，而不是只说「可恢复」——
    /// 部分恢复过的批次只说「可恢复」会让用户以为整个包都能回来。
    /// </summary>
    public string StatusText
    {
        get
        {
            if (IsFullyRestored)
            {
                return "已全部恢复";
            }

            if (IsUndoable && IsPartiallyRestored)
            {
                return $"可恢复（{UndoableCount:N0} / {EntryCount:N0} 项）";
            }

            if (IsUndoable)
            {
                return "可恢复";
            }

            if (EntryCount == 0)
            {
                return "没有成功清理任何项目";
            }

            return "已不可恢复";
        }
    }
}
