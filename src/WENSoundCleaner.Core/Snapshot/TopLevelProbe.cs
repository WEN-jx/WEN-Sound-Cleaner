namespace WENSoundCleaner.Core.Snapshot;

/// <summary>
/// 一次「库根能不能读、顶层有什么」的探测结果。
/// </summary>
/// <param name="Available">根目录存在且能枚举（false = 离线 / 无权限 / 不是目录）。</param>
/// <param name="Entries">顶层条目名（文件与文件夹都算），已排序。不可用时为空。</param>
/// <param name="Error">不可用时的中文原因；可用时为 null。</param>
public readonly record struct TopLevelProbeResult(
    bool Available,
    IReadOnlyList<string> Entries,
    string? Error);

/// <summary>
/// 「轻量校验」到底能验证什么 —— 这是启动变动检测的核心取舍。
///
/// ============================================================
/// 【为什么只枚举一层，而不是遍历整棵树】
/// ============================================================
/// 真实库规模是 58 万+ 条目。遍历整棵树来比对「文件数 / 总大小」
/// 在机械硬盘上要几十秒到几分钟（实测 17.9 万条目冷缓存下超过 12 分钟）——
/// 那不是「启动时的轻量检查」，而是「启动时又跑了一遍扫描」。
///
/// 所以这里只做**一层**枚举，它能可靠地回答两件事：
///   1. 库根**还在不在、能不能读**（离线 / 拔盘 / 权限不足 → 无法确认，绝不猜）；
///   2. 顶层的「包」有没有**新增 / 消失** —— 这恰好是用户最关心的变化。
///
/// 深层变动（某个包内部多了几个文件）**发现不了**，这是刻意接受的限制：
/// 它由用户主动扫描来确认，而不是每次启动都偷偷遍历 58 万条目。
///
/// ⚠️ 必须用 <see cref="Directory.EnumerateFileSystemEntries(string)"/> 的
/// **非递归重载** —— 项目铁律禁止 <c>GetFileSystemEntries</c> / <c>AllDirectories</c>
/// （它们会一次性把整棵树拉进内存）。这里只取一层，天然是流式的。
/// </summary>
public static class TopLevelProbe
{
    /// <summary>探测一个音频库根目录的顶层内容。</summary>
    public static TopLevelProbeResult Probe(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return new TopLevelProbeResult(false, [], "音频库根目录路径为空。");
        }

        if (!Directory.Exists(rootPath))
        {
            // ⚠️ 走到这里【只说明「现在读不到」】——
            //    外置硬盘没插、网络路径断开、盘符被改，都会长这样。
            //    绝不允许把它解读成「用户删掉了整个音效库」。
            return new TopLevelProbeResult(false, [], "目录不存在或暂时不可访问（可能是外置硬盘未连接）。");
        }

        try
        {
            var entries = new List<string>();

            foreach (var entry in Directory.EnumerateFileSystemEntries(rootPath))
            {
                var name = Path.GetFileName(entry);
                if (!string.IsNullOrEmpty(name))
                {
                    entries.Add(name);
                }
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);

            return new TopLevelProbeResult(true, entries, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new TopLevelProbeResult(false, [], "目录存在但无法读取（可能是权限不足或磁盘暂时离线）。");
        }
    }
}
