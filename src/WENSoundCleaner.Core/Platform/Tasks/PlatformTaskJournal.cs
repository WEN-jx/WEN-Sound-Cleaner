using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Core.Platform.Tasks;

/// <summary>
/// 「正在进行中的任务」的本地流水账。
///
/// ============================================================
/// 【它解决的是哪一个具体问题】
/// ============================================================
/// 施工单第三节第 ⑩ 条要求「断线恢复」。而断线恢复最麻烦的一种是
/// **执行到一半进程被杀掉**：
///
///   · 任务在 Platform 上停在 <c>Running</c>；
///   · 重新上线后 <c>ListPendingTasks</c> **看不到它**（它已经不是可接手状态了）；
///   · 于是 Cleaner 永远不会再碰它 —— 任务在 Platform 上永远卡着。
///
/// 光靠 Platform 的接口无法知道「上次我正做到哪一个」。所以必须在**本地**留一份账：
/// 开工前写一条、收工后删一条。重启时凡是还留在账上的，就是「上次没走完的」。
///
/// ============================================================
/// 【为什么是一个 JSON 小文件，而不是数据库里加一张表】
/// ============================================================
/// 它是一份**派生数据**：删掉它最多让「恢复」这件事做不了，不会丢任何用户数据。
/// 而它和 <c>JobCheckpointStore</c> / <c>LibraryStateStore</c> 是同一种东西 ——
/// 「和数据目录同生共死的小文件」。放进主库会多一张需要迁移、需要维护的表，
/// 收益却为零。
///
/// ⚠️ 读写**都不抛异常**（和既有两个 Store 一致）：
///    · 读不了 ⇒ 当作「没有未完成任务」，正常启动；
///    · 写不了 ⇒ 返回 false，如实上报，绝不让任务因为写不了账而失败。
/// </summary>
public sealed class PlatformTaskJournal
{
    /// <summary>文件格式版本。不认识的版本一律当作空账。</summary>
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PlatformTaskJournalEntry> _entries = new(StringComparer.Ordinal);

    public PlatformTaskJournal(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;

        foreach (var entry in ReadFromDisk())
        {
            _entries[entry.TaskId] = entry;
        }
    }

    /// <summary>账本文件的完整路径。</summary>
    public string FilePath => _filePath;

    /// <summary>临时文件（和正式文件同目录，保证替换是同卷原子操作）。</summary>
    private string TempFilePath => _filePath + ".tmp";

    /// <summary>当前还挂着的任务（进程启动时加载的那一份）。</summary>
    public IReadOnlyList<PlatformTaskJournalEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries.Values];
            }
        }
    }

    /// <summary>
    /// 记下「这个任务开始执行了」。
    ///
    /// ⚠️ 必须在**动手之前**写。写晚了的话，进程恰好在那半秒里被杀，
    ///    这笔账就不存在，重启后也就永远发现不了这个任务。
    /// </summary>
    /// <returns>true = 已经落盘；false = 落盘失败（调用方如实记日志，但不因此中断任务）。</returns>
    public bool Begin(string taskId, TaskType type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_lock)
        {
            _entries[taskId] = new PlatformTaskJournalEntry(
                taskId, type, TaskStatus.Running.ToString(), DateTimeOffset.UtcNow);

            return Save();
        }
    }

    /// <summary>记下「这个任务已经走完」（成功 / 失败 / 等待用户都算走完这一轮）。</summary>
    /// <returns>true = 已经从账上移除并落盘。</returns>
    public bool Finish(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_lock)
        {
            if (!_entries.Remove(taskId))
            {
                return true;
            }

            return Save();
        }
    }

    private IReadOnlyList<PlatformTaskJournalEntry> ReadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return [];
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            var document = JsonSerializer.Deserialize<PlatformTaskJournalDocument>(json, SerializerOptions);

            // ⚠️ 版本不认识 ⇒ 当作空账。宁可「这次不做恢复」，
            //    也不要拿一份字段含义已经变了的旧数据去猜任务状态。
            if (document is null || document.FormatVersion != CurrentFormatVersion)
            {
                return [];
            }

            return document.Entries ?? [];
        }
        catch (Exception)
        {
            // JSON 坏了 / 被独占 / 权限不对 —— 一律当成「没有未完成任务」。
            return [];
        }
    }

    /// <summary>调用方必须已经持有 <see cref="_lock"/>。</summary>
    private bool Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var document = new PlatformTaskJournalDocument
            {
                FormatVersion = CurrentFormatVersion,
                Entries = [.. _entries.Values],
            };

            var json = JsonSerializer.Serialize(document, SerializerOptions);

            // 「先写临时文件并落盘 → 再原子替换」：和既有两个 Store 完全一致。
            using (var stream = new FileStream(
                       TempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(TempFilePath, _filePath, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>账上的一条：某个任务「上次被本进程接手过」。</summary>
/// <param name="TaskId">Platform 任务 ID。</param>
/// <param name="Type">任务类型（恢复时用来判断要不要接着做）。</param>
/// <param name="LastStatus">写账时它处在什么状态（目前只会是 Running）。</param>
/// <param name="StartedAt">开始执行的时刻（UTC）。</param>
public sealed record PlatformTaskJournalEntry(
    string TaskId,
    TaskType Type,
    string LastStatus,
    DateTimeOffset StartedAt);

/// <summary>账本文件的序列化形态。</summary>
internal sealed class PlatformTaskJournalDocument
{
    public int FormatVersion { get; set; }

    public List<PlatformTaskJournalEntry>? Entries { get; set; }
}
