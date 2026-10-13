namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 后台任务的种类。
///
/// ============================================================
/// 【为什么现在就要把它单独列出来】
/// ============================================================
/// 目前只有「扫描」和「计算 Hash」两种耗时任务。它们的进度快照要落盘，
/// 落盘时就必须说清楚「这是哪一种任务的进度」——
/// 否则下次启动看到一份进度文件，根本不知道该拿它去续哪个任务。
///
/// 这里刻意用【字符串常量】而不是 enum：
///   · 它要写进 JSON，字符串读起来一眼就懂（"scan" 比 0 清楚得多）；
///   · 以后加新的任务类型时，旧版本程序读到不认识的字符串，
///     可以安全地当成「不认识的任务」忽略掉，而不是解析失败直接崩。
/// </summary>
public static class JobKind
{
    /// <summary>音频库扫描（遍历目录、增量写库）。</summary>
    public const string Scan = "scan";

    /// <summary>Hash 计算。</summary>
    public const string Hash = "hash";

    /// <summary>全部已知的任务种类。落盘时用它校验，防止写进一个拼错的名字。</summary>
    public static IReadOnlyList<string> All { get; } = [Scan, Hash];

    /// <summary>这个种类是否是本程序认识的。</summary>
    public static bool IsKnown(string? kind) =>
        kind is not null && All.Contains(kind, StringComparer.Ordinal);

    /// <summary>给用户看的名字。</summary>
    public static string DisplayName(string? kind) => kind switch
    {
        Scan => "音效库扫描",
        Hash => "Hash 计算",
        _ => "后台任务",
    };
}
