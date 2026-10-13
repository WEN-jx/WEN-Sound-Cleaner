using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.Core.Snapshot;

/// <summary>
/// 把「当前音频库的真实状态」拍成一份 <see cref="StateSnapshot"/>。
///
/// ============================================================
/// 【什么时候拍 —— 「低频 + 原子」，绝不逐文件写】
/// ============================================================
/// 需求明确禁止「大量 Snapshot 写入」。删 1,000 个文件就写 1,000 次盘，
/// 那是把快照变成了负担。所以只在三个**任务级**时点拍：
///   · 一次**完整确认**的整库扫描结束之后（<see cref="ReasonScanCompleted"/>）；
///   · 程序**正常退出**之前（<see cref="ReasonExit"/>）；
///   · 一轮整理任务结束之后（<see cref="ReasonTaskCompleted"/>）。
///
/// ⚠️ 异常退出 / 崩溃时不写（也写不了）—— 靠「上一次的快照 + 启动时轻量校验」兜底。
/// </summary>
public static class LibraryStateCapture
{
    /// <summary>整库扫描（完整确认）完成。</summary>
    public const string ReasonScanCompleted = "scan-completed";

    /// <summary>程序正常退出前。</summary>
    public const string ReasonExit = "exit";

    /// <summary>一轮整理任务完成。</summary>
    public const string ReasonTaskCompleted = "task-completed";

    /// <summary>拍一份快照。</summary>
    /// <param name="libraries">当前注册的音频库。</param>
    /// <param name="summaryLookup">
    /// 按 LibraryId 取统计摘要；取不到返回 null（只是诊断信息，缺失不影响变动检测）。
    /// </param>
    /// <param name="reason">生成原因，用本类的 <c>Reason*</c> 常量。</param>
    /// <param name="probe">顶层探测；默认真实文件系统。可注入**只为测试**。</param>
    /// <param name="now">生成时间；默认当前时间。可注入**只为测试**。</param>
    public static StateSnapshot Capture(
        IReadOnlyList<LibraryModel> libraries,
        Func<long, LibrarySummary?> summaryLookup,
        string reason,
        Func<string, TopLevelProbeResult>? probe = null,
        DateTime? now = null)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        ArgumentNullException.ThrowIfNull(summaryLookup);

        var effectiveProbe = probe ?? TopLevelProbe.Probe;
        var capturedAt = now ?? DateTime.Now;

        var entries = new List<LibraryStateSnapshot>(libraries.Count);

        foreach (var library in libraries)
        {
            var probed = effectiveProbe(library.RootPath);
            var summary = summaryLookup(library.Id);

            entries.Add(new LibraryStateSnapshot
            {
                LibraryId = library.Id,
                Name = library.Name,
                RootPath = library.RootPath,
                ActiveFileCount = summary?.ActiveCount ?? 0,
                TotalBytes = summary?.TotalSize ?? 0,

                // ⚠️ 探测不到时写 null，而**不是**空列表。
                //    空列表的含义是「这个库现在一个顶层条目都没有」——
                //    那会让下次启动把整个库报成「全部消失」。
                //
                // ⚠️ 这里自己排一次序，不依赖探测器「保证有序」——
                //    存进 JSON 的顺序必须是确定的，否则同一个库每次保存
                //    都会因为枚举顺序不同而产生一份「看起来变了」的文件。
                TopLevelEntries = probed.Available
                    ? [.. probed.Entries.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)]
                    : null,

                ConfirmedAt = capturedAt,
            });
        }

        return new StateSnapshot
        {
            GeneratedAt = capturedAt,
            Reason = reason,
            Libraries = entries,
        };
    }
}
