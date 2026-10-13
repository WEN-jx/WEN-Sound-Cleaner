using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform.Tasks;

/// <summary>
/// 「等待用户授权」的 Platform 任务清单（Stage 6-B，解决 R2）。
///
/// ============================================================
/// 【R2 是什么，为什么必须落盘】
/// ============================================================
/// 授权闸门把破坏性任务推进到 <c>WaitingForUser</c> 之后就**没有出口**了：
///   · 状态只存在 Platform 上；
///   · <c>ListPendingTasks</c> 只返回 <c>Created</c> / <c>Pending</c>，
///     永远看不到 <c>WaitingForUser</c> 的任务；
///   · 于是这个任务在 Platform 上会**永远卡住**，Cleaner 也再没有任何机会处理它。
///
/// 所以「有哪几个任务在等用户点头」这件事必须在**本地**留一份清单，
/// 而且要**落盘** —— 用户完全可能先关掉程序、第二天再来处理。
///
/// ============================================================
/// 【它只存「给用户看的说明」，不存任何可执行的东西】
/// ============================================================
/// 一条记录里只有：任务 ID、类型、来源应用、等待原因、以及每个资产的
/// 「源路径 / 目标路径」预览。真正的执行参数始终以 Platform 上的任务为准 ——
/// 批准时会**重新从 Platform 读一次任务**（见 <c>PlatformTaskLoop.ApproveAsync</c>），
/// 绝不拿本地这份可能已经过期的副本去执行。
///
/// ⚠️ 读写都不抛异常（和既有的三个 Store 一致）。
/// </summary>
public sealed class PlatformAwaitingStore
{
    /// <summary>文件格式版本。不认识的版本一律当作空清单。</summary>
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PlatformAwaitingTask> _entries = new(StringComparer.Ordinal);

    public PlatformAwaitingStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;

        foreach (var entry in ReadFromDisk())
        {
            _entries[entry.TaskId] = entry;
        }
    }

    /// <summary>清单文件的完整路径。</summary>
    public string FilePath => _filePath;

    private string TempFilePath => _filePath + ".tmp";

    /// <summary>当前等待用户授权的任务（按等待开始时间升序，最老的排前面）。</summary>
    public IReadOnlyList<PlatformAwaitingTask> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries.Values.OrderBy(entry => entry.WaitingSince)];
            }
        }
    }

    /// <summary>清单里有没有这一条。</summary>
    public bool Contains(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        lock (_lock)
        {
            return _entries.ContainsKey(taskId);
        }
    }

    /// <summary>取一条；没有返回 null。</summary>
    public PlatformAwaitingTask? TryGet(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        lock (_lock)
        {
            return _entries.TryGetValue(taskId, out var entry) ? entry : null;
        }
    }

    /// <summary>
    /// 记下「这个任务在等用户授权」。同 ID 覆盖（幂等：重复投递不会产生两条）。
    /// </summary>
    /// <returns>true = 已经落盘；false = 落盘失败（调用方记日志，但不因此中断任务）。</returns>
    public bool Add(PlatformAwaitingTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(task.TaskId);

        lock (_lock)
        {
            _entries[task.TaskId] = task;
            return Save();
        }
    }

    /// <summary>把一条从清单里去掉（已批准 / 已拒绝 / 已被取消 / 已经不在 Platform 上）。</summary>
    /// <returns>true = 清单里本来就没有，或已经成功移除并落盘。</returns>
    public bool Remove(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return true;
        }

        lock (_lock)
        {
            if (!_entries.Remove(taskId))
            {
                return true;
            }

            return Save();
        }
    }

    private IReadOnlyList<PlatformAwaitingTask> ReadFromDisk()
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

            var document = JsonSerializer.Deserialize<PlatformAwaitingDocument>(json, SerializerOptions);

            // ⚠️ 版本不认识 ⇒ 当作空清单。宁可「这次看不到待授权任务」，
            //    也不要拿一份字段含义已经变了的旧数据去展示给用户点「批准」。
            if (document is null || document.FormatVersion != CurrentFormatVersion)
            {
                return [];
            }

            return document.Entries ?? [];
        }
        catch (Exception)
        {
            // JSON 坏了 / 被独占 / 权限不对 —— 一律当成「没有待授权任务」。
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

            var document = new PlatformAwaitingDocument
            {
                FormatVersion = CurrentFormatVersion,
                Entries = [.. _entries.Values],
            };

            var json = JsonSerializer.Serialize(document, SerializerOptions);

            // 「先写临时文件并落盘 → 再原子替换」：与既有的三个 Store 完全一致。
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

/// <summary>
/// 一条「等待用户授权」的任务。
///
/// ⚠️ 这里存的是**给用户看的说明**，不是执行参数。批准时会重新从 Platform 读任务。
/// </summary>
/// <param name="TaskId">Platform 任务 ID。</param>
/// <param name="Type">任务类型。</param>
/// <param name="SourceApplicationId">发起方应用 ID（界面要显示「谁在请求」）。</param>
/// <param name="WaitingReason">为什么在等（来自授权闸门的人类可读说明）。</param>
/// <param name="WaitingSince">什么时候开始等的（UTC）。</param>
/// <param name="Assets">涉及的文件（源路径 / 目标路径预览）。</param>
public sealed record PlatformAwaitingTask(
    string TaskId,
    TaskType Type,
    string SourceApplicationId,
    string WaitingReason,
    DateTimeOffset WaitingSince,
    IReadOnlyList<PlatformAwaitingAsset> Assets);

/// <summary>
/// 待授权任务里的一个文件。
/// </summary>
/// <param name="AssetId">Platform 资产 ID。</param>
/// <param name="LocalFileId">本地 <c>Files.Id</c>；null = 本地没有对应记录。</param>
/// <param name="SourcePath">源路径（本地记录里那个）。</param>
/// <param name="TargetPath">目标路径（能推出来才有）。</param>
/// <param name="Note">补充说明（例如「本地没有对应文件，执行时会跳过」）。</param>
public sealed record PlatformAwaitingAsset(
    string AssetId,
    long? LocalFileId,
    string? SourcePath,
    string? TargetPath,
    string? Note);

/// <summary>清单文件的序列化形态。</summary>
internal sealed class PlatformAwaitingDocument
{
    public int FormatVersion { get; set; }

    public List<PlatformAwaitingTask>? Entries { get; set; }
}
