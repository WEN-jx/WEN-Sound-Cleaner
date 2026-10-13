using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Snapshot;

/// <summary>一个音频库相对于「上次确认过的状态」的结论。</summary>
public enum LibraryChangeState
{
    /// <summary>顶层条目完全一致 —— 没有发现变化。</summary>
    Unchanged,

    /// <summary>顶层条目有增有减 —— 发现了变化。</summary>
    Changed,

    /// <summary>
    /// **无法确认**：库根读不到（离线 / 无权限），或者上次保存时就读不到。
    ///
    /// ⚠️ 这个状态存在的全部意义就是「**不猜**」。
    /// 把「读不到」当成「文件没了」，会让拔掉一块移动硬盘变成
    /// 「整个音效库被删除」—— 那是本程序绝对不能犯的错。
    /// </summary>
    Unconfirmed,

    /// <summary>快照里没有这个库的记录（例如刚加入的音效库，还没确认过）。</summary>
    NotRecorded,
}

/// <summary>单个音频库的变动检测结论。</summary>
public sealed class LibraryChange
{
    /// <summary>音频库 Id。</summary>
    public long LibraryId { get; init; }

    /// <summary>音频库显示名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>音频库根目录。</summary>
    public string RootPath { get; init; } = string.Empty;

    /// <summary>结论。</summary>
    public LibraryChangeState State { get; init; }

    /// <summary>新增的顶层条目名（仅 <see cref="LibraryChangeState.Changed"/> 时非空）。</summary>
    public List<string> AddedEntries { get; init; } = [];

    /// <summary>消失的顶层条目名（仅 <see cref="LibraryChangeState.Changed"/> 时非空）。</summary>
    public List<string> RemovedEntries { get; init; } = [];

    /// <summary>需要向用户解释的一句话（无法确认时是原因）。</summary>
    public string? Note { get; init; }
}

/// <summary>
/// 整份变动检测报告。
///
/// ⚠️ 它【只报告】，不做任何决定 —— 不会自动扫描，更不会碰任何文件。
/// 清理永远由用户决定。
/// </summary>
public sealed class LibraryChangeReport
{
    /// <summary>本次启动有没有读到可用的快照。首次运行时为 false。</summary>
    public bool HasSnapshot { get; init; }

    /// <summary>逐库结论（顺序与传入的库列表一致）。</summary>
    public List<LibraryChange> Changes { get; init; } = [];

    /// <summary>无变化的库数。</summary>
    public int UnchangedCount { get; init; }

    /// <summary>有变化的库数。</summary>
    public int ChangedCount { get; init; }

    /// <summary>无法确认的库数。</summary>
    public int UnconfirmedCount { get; init; }

    /// <summary>还没有确认过状态的库数。</summary>
    public int NotRecordedCount { get; init; }

    /// <summary>
    /// 有没有**需要告诉用户**的内容。
    ///
    /// ⚠️ 「无变化」不算 —— 那正是我们希望看到的结果，不该打扰用户。
    /// 首次运行（没有快照）也不算 —— 那时候没有任何基线可比，说了只会让人困惑。
    /// </summary>
    public bool HasAnythingToReport =>
        HasSnapshot && (ChangedCount + UnconfirmedCount + NotRecordedCount) > 0;

    /// <summary>给用户看的一句话摘要；没有要报告的內容时为空字符串。</summary>
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// 启动时的音效库变动检测。
///
/// ============================================================
/// 【它做什么】
/// ============================================================
/// 拿「上次确认过的顶层条目」和「现在磁盘上的顶层条目」比，得出
/// <see cref="LibraryChangeState"/> 四态之一。**纯比较，零副作用。**
///
/// ============================================================
/// 【它绝对不做什么】
/// ============================================================
///   · 不自动扫描（是否扫描由用户决定）；
///   · 不删除、不移动、不改数据库；
///   · 不把「读不到」当成「没有了」（那是 <see cref="LibraryChangeState.Unconfirmed"/>）。
/// </summary>
public sealed class LibraryChangeDetector
{
    private readonly Func<string, TopLevelProbeResult> _probe;

    /// <param name="probe">
    /// 顶层探测函数。默认用真实的文件系统探测；
    /// 做成可注入**只为测试** —— 否则没法在不起真实磁盘结构的前提下验证「离线」等分支。
    /// </param>
    public LibraryChangeDetector(Func<string, TopLevelProbeResult>? probe = null)
    {
        _probe = probe ?? TopLevelProbe.Probe;
    }

    /// <summary>对当前注册的全部音频库做一次变动检测。</summary>
    /// <param name="snapshot">上次保存的状态快照；null = 首次运行。</param>
    /// <param name="libraries">当前数据库里注册的音频库。</param>
    public LibraryChangeReport Detect(StateSnapshot? snapshot, IReadOnlyList<LibraryModel> libraries)
    {
        ArgumentNullException.ThrowIfNull(libraries);

        var saved = new Dictionary<long, LibraryStateSnapshot>();

        if (snapshot is not null)
        {
            foreach (var entry in snapshot.Libraries)
            {
                saved[entry.LibraryId] = entry;
            }
        }

        var changes = new List<LibraryChange>(libraries.Count);

        foreach (var library in libraries)
        {
            changes.Add(DetectOne(library, saved));
        }

        return Build(changes, hasSnapshot: snapshot is not null);
    }

    private LibraryChange DetectOne(LibraryModel library, Dictionary<long, LibraryStateSnapshot> saved)
    {
        if (!saved.TryGetValue(library.Id, out var baseline))
        {
            return new LibraryChange
            {
                LibraryId = library.Id,
                Name = library.Name,
                RootPath = library.RootPath,
                State = LibraryChangeState.NotRecorded,
                Note = "该音效库还没有确认过的状态记录。",
            };
        }

        var probed = _probe(library.RootPath);

        if (!probed.Available)
        {
            return new LibraryChange
            {
                LibraryId = library.Id,
                Name = library.Name,
                RootPath = library.RootPath,
                State = LibraryChangeState.Unconfirmed,
                Note = probed.Error ?? "无法访问该音效库根目录。",
            };
        }

        if (baseline.TopLevelEntries is null)
        {
            return new LibraryChange
            {
                LibraryId = library.Id,
                Name = library.Name,
                RootPath = library.RootPath,
                State = LibraryChangeState.Unconfirmed,
                Note = "上次保存状态时该音效库就不可访问，没有可比对的基线。",
            };
        }

        var before = new HashSet<string>(baseline.TopLevelEntries, StringComparer.OrdinalIgnoreCase);
        var now = new HashSet<string>(probed.Entries, StringComparer.OrdinalIgnoreCase);

        var added = now.Except(before, StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var removed = before.Except(now, StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (added.Count == 0 && removed.Count == 0)
        {
            return new LibraryChange
            {
                LibraryId = library.Id,
                Name = library.Name,
                RootPath = library.RootPath,
                State = LibraryChangeState.Unchanged,
            };
        }

        return new LibraryChange
        {
            LibraryId = library.Id,
            Name = library.Name,
            RootPath = library.RootPath,
            State = LibraryChangeState.Changed,
            AddedEntries = added,
            RemovedEntries = removed,
        };
    }

    private static LibraryChangeReport Build(List<LibraryChange> changes, bool hasSnapshot)
    {
        var report = new LibraryChangeReport
        {
            HasSnapshot = hasSnapshot,
            Changes = changes,
            UnchangedCount = changes.Count(c => c.State == LibraryChangeState.Unchanged),
            ChangedCount = changes.Count(c => c.State == LibraryChangeState.Changed),
            UnconfirmedCount = changes.Count(c => c.State == LibraryChangeState.Unconfirmed),
            NotRecordedCount = changes.Count(c => c.State == LibraryChangeState.NotRecorded),
        };

        if (!report.HasAnythingToReport)
        {
            return report;
        }

        return new LibraryChangeReport
        {
            HasSnapshot = report.HasSnapshot,
            Changes = report.Changes,
            UnchangedCount = report.UnchangedCount,
            ChangedCount = report.ChangedCount,
            UnconfirmedCount = report.UnconfirmedCount,
            NotRecordedCount = report.NotRecordedCount,
            Summary = BuildSummary(changes),
        };
    }

    /// <summary>
    /// 一句话摘要。**只讲变化项**，绝不把整个音效库列出来 ——
    /// 用户的库有几十万个文件，复述一遍没有任何价值。
    /// </summary>
    private static string BuildSummary(List<LibraryChange> changes)
    {
        var parts = new List<string>();

        foreach (var change in changes)
        {
            switch (change.State)
            {
                case LibraryChangeState.Changed:
                    parts.Add($"{change.Name}：{DescribeChanged(change)}");
                    break;

                case LibraryChangeState.Unconfirmed:
                    parts.Add($"{change.Name}：无法确认（{change.Note}）");
                    break;

                case LibraryChangeState.NotRecorded:
                    parts.Add($"{change.Name}：还没有确认过的状态记录");
                    break;
            }
        }

        return string.Join("；", parts) + "。";
    }

    private static string DescribeChanged(LibraryChange change)
    {
        var bits = new List<string>();

        if (change.AddedEntries.Count > 0)
        {
            bits.Add($"新增 {change.AddedEntries.Count} 项（{Preview(change.AddedEntries)}）");
        }

        if (change.RemovedEntries.Count > 0)
        {
            bits.Add($"消失 {change.RemovedEntries.Count} 项（{Preview(change.RemovedEntries)}）");
        }

        return string.Join("，", bits);
    }

    private const int PreviewLimit = 3;

    private static string Preview(IReadOnlyList<string> names)
    {
        if (names.Count <= PreviewLimit)
        {
            return string.Join("、", names);
        }

        return string.Join("、", names.Take(PreviewLimit)) + " 等";
    }
}
