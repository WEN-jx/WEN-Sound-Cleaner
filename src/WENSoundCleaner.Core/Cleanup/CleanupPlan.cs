namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 清理计划里的一个【待发送到回收站的文件】。
///
/// 这个对象里的每一项都来自数据库里真实的一条 File Record
/// （Id / FullPath / FileSize / FileHash），【不是】界面上显示的文本，
/// 也不是文件名匹配出来的结果 —— 后者在重名文件上会直接指向错的文件。
///
/// 每一项都记着自己所属那一组的「保留文件」，这样执行阶段
/// 不需要再去查一次「这一组该留哪个」，也就能在最后关头再做一次
/// 「我是不是要动保留文件」的自检。
/// </summary>
/// <param name="FileId">Files.Id。执行阶段的唯一身份凭据。</param>
/// <param name="FullPath">文件完整路径，直接取自数据库。</param>
/// <param name="Filename">文件名，仅用于显示。</param>
/// <param name="FileSize">计划生成时数据库里记录的大小（字节）。</param>
/// <param name="FileHash">所属重复组的 SHA-256。</param>
/// <param name="KeepFileId">这一组被用户标记为「保留」的那一份的 Files.Id。</param>
/// <param name="KeepFullPath">被保留那一份的完整路径。</param>
public sealed record CleanupPlanItem(
    long FileId,
    string FullPath,
    string Filename,
    long FileSize,
    string FileHash,
    long KeepFileId,
    string KeepFullPath);

/// <summary>
/// 清理计划里的一个重复组：保留哪一份、其余哪几份打算发送到回收站。
/// </summary>
/// <param name="FileHash">这一组的 SHA-256，也是「保留」选择的组 Key。</param>
/// <param name="KeepFileId">被保留那一份的 Files.Id。永远不会出现在 <paramref name="Items"/> 里。</param>
/// <param name="KeepFullPath">被保留那一份的完整路径。</param>
/// <param name="Items">本组打算发送到回收站的文件。</param>
public sealed record CleanupPlanGroup(
    string FileHash,
    long KeepFileId,
    string KeepFullPath,
    IReadOnlyList<CleanupPlanItem> Items);

/// <summary>
/// 被跳过的重复组：用户选过保留，但这一组当前不能清理。
///
/// 跳过的原因必须让用户看到 —— 悄悄少清理几个文件比报错更糟。
/// </summary>
/// <param name="FileHash">这一组的 SHA-256。</param>
/// <param name="Reason">为什么跳过（一句话，中文）。</param>
public sealed record SkippedCleanupGroup(string FileHash, string Reason);

/// <summary>
/// 清理计划：在用户最终确认之前，程序【打算】做什么的一份只读预览。
///
/// ============================================================
/// 【它不会改任何东西】
/// ============================================================
/// 生成计划的过程只读数据库、只读文件属性（大小 / 修改时间），
/// 不写数据库、不移动、不删除、不进回收站。用户点「取消」时，
/// 这份计划被丢掉就结束了，磁盘上一切照旧。
///
/// ============================================================
/// 【它只覆盖用户明确选过保留的组】
/// ============================================================
/// 计划的范围完全由用户的「保留」选择决定：
///   组 A 选了保留 → 计划里有 A 的其它副本
///   组 C 没选保留 → 计划里【一个字都没有】
/// 程序绝不会顺手把没选过的组也算进来，更不会「自动挑一份保留」。
/// </summary>
public sealed class CleanupPlan
{
    /// <summary>空计划（没有任何可清理的文件）。</summary>
    public static CleanupPlan Empty { get; } = new([], []);

    private readonly IReadOnlyList<CleanupPlanItem> _items;

    /// <param name="groups">可以清理的组。</param>
    /// <param name="skippedGroups">用户选过保留、但当前不能清理的组。</param>
    public CleanupPlan(
        IReadOnlyList<CleanupPlanGroup> groups,
        IReadOnlyList<SkippedCleanupGroup> skippedGroups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(skippedGroups);

        Groups = groups;
        SkippedGroups = skippedGroups;

        var items = new List<CleanupPlanItem>();
        long totalBytes = 0;

        foreach (var group in groups)
        {
            foreach (var item in group.Items)
            {
                items.Add(item);
                totalBytes += item.FileSize;
            }
        }

        _items = items;
        TotalBytes = totalBytes;
    }

    /// <summary>可以清理的组（已选保留、且组内还有其它副本）。</summary>
    public IReadOnlyList<CleanupPlanGroup> Groups { get; }

    /// <summary>用户选过保留、但当前不能清理的组，以及原因。</summary>
    public IReadOnlyList<SkippedCleanupGroup> SkippedGroups { get; }

    /// <summary>
    /// 待发送到回收站的文件（已展平，顺序稳定：先按组，再按组内顺序）。
    /// 执行阶段就按这个顺序一个一个处理。
    /// </summary>
    public IReadOnlyList<CleanupPlanItem> Items => _items;

    /// <summary>能清理的组数。</summary>
    public int GroupCount => Groups.Count;

    /// <summary>待发送到回收站的文件数。</summary>
    public int FileCount => _items.Count;

    /// <summary>
    /// 理论释放空间：待处理文件大小之和。
    ///
    /// 【注意】这是「理论」值 —— 真正释放了多少要等执行完，
    /// 看 <see cref="CleanupResult.SucceededBytes"/>，两者可能不一样。
    /// </summary>
    public long TotalBytes { get; }

    /// <summary>没有任何文件要处理。</summary>
    public bool IsEmpty => _items.Count == 0;
}
