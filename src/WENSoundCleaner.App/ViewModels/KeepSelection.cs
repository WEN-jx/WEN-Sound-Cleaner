namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 用户标记的「保留」选择。
///
/// ============================================================
/// 【四个概念不能混为一谈】
/// ============================================================
///   文件              = 磁盘上真实的音频素材。本类【绝不碰它】。
///   File Record       = Files 表里的一行索引。本类【绝不改它】。
///   Duplicate Group   = 数据库/界面里的逻辑分组（同一个 SHA-256）。不是文件夹、不是新素材。
///   Keep Selection    = 用户在当前 Session 里做的决定。← 就是本类
///
/// 换句话说：
///   用户点「保留」，只是在一个内存字典里写下一个「我打算留这份」的标记。
///   磁盘上三个文件一动不动，数据库一行都没变。
///   真正的文件操作是 Stage 7 的事，而且必须由用户明确确认清理才会发生。
///
/// ============================================================
/// 【为什么不写数据库】
/// ============================================================
/// 不新增 SelectedFileId / KeepFileId / UserSelection / DuplicateGroupId 之类字段或表。
/// 理由：
///   1. 这是「当前这次操作的想法」，不是素材本身的属性 ——
///      把它持久化会让「上次挑了一半」这种半成品状态一直挂在库里；
///   2. 一旦落库，它就会被下一个 Stage 的清理流程当成依据，
///      而用户可能只是随手点了一下看看；
///   3. 关掉程序就消失，是这里最安全、也最容易理解的语义。
///
/// ============================================================
/// 【Key 是什么】
/// ============================================================
/// 用的是 <c>DuplicateHashGroup.FileHash</c>（完整 SHA-256）。
/// 它天然就是稳定唯一的：一个 Hash 就是一个组，组与组之间不会重复。
/// 所以【不需要】为了 Selection 给数据库新增 GroupId —— 现有模型已经够用。
///
/// ============================================================
/// 【为什么 Value 是文件主键而不是路径】
/// ============================================================
/// 用 Files.Id：路径可能很长，而且同一个路径理论上会随重新扫描而变化；
/// Id 是数据库里稳定的身份。界面要显示路径时再去查。
///
/// ============================================================
/// 【本类不含任何 WPF 引用】
/// ============================================================
/// 纯内存数据结构，可以直接单元测试。
/// </summary>
public sealed class KeepSelection
{
    /// <summary>组 Key（SHA-256）→ 该组被标记为「保留」的文件主键。</summary>
    private readonly Dictionary<string, long> _keptFileIdsByGroup = new(StringComparer.Ordinal);

    /// <summary>已经做出选择的组数。用于界面显示「已保留 N 组」。</summary>
    public int Count => _keptFileIdsByGroup.Count;

    /// <summary>一个选择都没有。</summary>
    public bool IsEmpty => _keptFileIdsByGroup.Count == 0;

    /// <summary>
    /// 取某一组当前标记保留的文件主键。这一组还没选过时返回 <c>null</c>。
    ///
    /// 注意返回 null 的含义是「用户还没决定」，
    /// 【不是】「这一组不需要保留」—— 程序不会替用户做任何决定。
    /// </summary>
    public long? GetKeptFileId(string groupKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupKey);

        return _keptFileIdsByGroup.TryGetValue(groupKey, out var fileId) ? fileId : null;
    }

    /// <summary>某一组里，某个文件是不是被标记为保留。</summary>
    public bool IsKept(string groupKey, long fileId) =>
        _keptFileIdsByGroup.TryGetValue(groupKey, out var kept) && kept == fileId;

    /// <summary>某一组是否已经做出选择。</summary>
    public bool HasSelection(string groupKey) =>
        _keptFileIdsByGroup.ContainsKey(groupKey);

    /// <summary>
    /// 把某一组的保留文件设为 <paramref name="fileId"/>。
    ///
    /// 一个组【最多只能有一个】保留文件，所以这一步会覆盖该组之前的选择 ——
    /// 这正是「选了 B 就自动取消 A」的实现。
    ///
    /// 返回是否真的发生了变化（界面可以据此决定要不要刷新）。
    /// </summary>
    public bool Keep(string groupKey, long fileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupKey);

        if (_keptFileIdsByGroup.TryGetValue(groupKey, out var existing) && existing == fileId)
        {
            return false;
        }

        _keptFileIdsByGroup[groupKey] = fileId;
        return true;
    }

    /// <summary>取消某一组的保留。返回是否真的发生了变化。</summary>
    public bool Clear(string groupKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupKey);

        return _keptFileIdsByGroup.Remove(groupKey);
    }

    /// <summary>清除全部选择。返回是否真的发生了变化。</summary>
    public bool ClearAll()
    {
        if (_keptFileIdsByGroup.Count == 0)
        {
            return false;
        }

        _keptFileIdsByGroup.Clear();
        return true;
    }

    /// <summary>
    /// 当前选择的只读快照。仅供测试与诊断使用，不要拿它去驱动界面。
    /// </summary>
    public IReadOnlyDictionary<string, long> Snapshot =>
        new Dictionary<string, long>(_keptFileIdsByGroup, StringComparer.Ordinal);
}
