using System.Text.Json.Serialization;

namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 一份【任务进度快照】，会被序列化成 JSON 存到磁盘上。
///
/// ============================================================
/// 【它解决什么问题】
/// ============================================================
/// 程序可能被 Windows 重启、崩溃、断电、或者被任务管理器强行结束 ——
/// 这些情况下没有任何「退出前保存」的机会。
/// 所以进度必须【运行期间就不断落盘】，重启之后才有东西可以接着用。
///
/// ============================================================
/// 【字段和需求里那份 JSON 的对应关系】
/// ============================================================
/// 需求给的样例里有 taskType / status / rootPaths / totalFiles /
/// processedFiles / successFiles / failedFiles / skippedFiles / progress，
/// 这里全部保留同样的名字（camelCase）。另外补了任务 ID、开始时间、
/// 当前阶段、当前文件、错误信息 —— 需求正文里明确要求这些也在。
///
/// ============================================================
/// 【⚠️ processedFiles 不是「续跑位置」】
/// ============================================================
/// 需求第六条特别强调：不要拿 processedFiles 当恢复位置，
/// 因为文件顺序一变，第 12583 个文件就换人了。
///
/// 本项目的做法是【根本不使用这个数字来定位】：
/// 扫描的进度真身存在 SQLite 的 Files 表里（路径 + 大小 + 修改时间），
/// 续跑时把整个目录再走一遍，已经处理过且没变化的文件会被增量逻辑直接跳过。
/// 所以 processedFiles / lastProcessedPath 在这里只有【展示和诊断】的用途，
/// 拿它们去决定「从第几个文件开始」是错的，代码里任何地方都没有这么做。
/// </summary>
public sealed class JobCheckpoint
{
    /// <summary>任务种类，取值见 <see cref="JobKind"/>。对应 JSON 的 <c>taskType</c>。</summary>
    [JsonPropertyName("taskType")]
    public string TaskType { get; set; } = string.Empty;

    /// <summary>本次任务的唯一标识，用来区分「同一类任务的两次不同运行」。</summary>
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    /// <summary>任务状态，取值见 <see cref="JobCheckpointStatus"/>。</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = JobCheckpointStatus.Running;

    /// <summary>任务开始时间。</summary>
    [JsonPropertyName("startedAt")]
    public DateTime StartedAt { get; set; }

    /// <summary>这份快照最后一次被写下的时间。</summary>
    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; }

    /// <summary>任务针对的音频库 Id。</summary>
    [JsonPropertyName("libraryId")]
    public long LibraryId { get; set; }

    /// <summary>音频库名字（重启之后界面要显示「哪个库」）。</summary>
    [JsonPropertyName("libraryName")]
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>扫描目录（音频库根目录）。需求要求保存这一项。</summary>
    [JsonPropertyName("rootPaths")]
    public List<string> RootPaths { get; set; } = [];

    /// <summary>文件总数。准备阶段还没统计出来时为 null。</summary>
    [JsonPropertyName("totalFiles")]
    public long? TotalFiles { get; set; }

    /// <summary>已经处理的数量。</summary>
    [JsonPropertyName("processedFiles")]
    public long ProcessedFiles { get; set; }

    /// <summary>成功数量（新增 + 更新 + 恢复）。</summary>
    [JsonPropertyName("successFiles")]
    public long SuccessFiles { get; set; }

    /// <summary>失败数量。</summary>
    [JsonPropertyName("failedFiles")]
    public long FailedFiles { get; set; }

    /// <summary>跳过数量。</summary>
    [JsonPropertyName("skippedFiles")]
    public long SkippedFiles { get; set; }

    /// <summary>进度百分比（0-100）。总数未知时为 null。</summary>
    [JsonPropertyName("progress")]
    public double? Progress { get; set; }

    /// <summary>当前阶段，给用户看的文字（例如「正在处理…」）。</summary>
    [JsonPropertyName("stage")]
    public string Stage { get; set; } = string.Empty;

    /// <summary>最后处理到的路径。⚠️ 只用于展示与诊断，【不是】续跑位置。</summary>
    [JsonPropertyName("lastProcessedPath")]
    public string? LastProcessedPath { get; set; }

    /// <summary>错误信息。没有错误时为 null。</summary>
    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>这份快照是不是一个本程序认识的任务。</summary>
    [JsonIgnore]
    public bool IsKnownTaskType => JobKind.IsKnown(TaskType);

    /// <summary>给用户看的任务名。</summary>
    [JsonIgnore]
    public string DisplayName => JobKind.DisplayName(TaskType);

    /// <summary>
    /// 「12,583 / 86,421」这样的一行进度文字；总数未知时只显示已处理数量。
    /// </summary>
    [JsonIgnore]
    public string ProgressText => TotalFiles is long total
        ? $"{ProcessedFiles:N0} / {total:N0}"
        : $"{ProcessedFiles:N0}";

    /// <summary>做一份深拷贝，避免把正在被后台线程修改的对象交出去序列化。</summary>
    public JobCheckpoint Clone() => new()
    {
        TaskType = TaskType,
        TaskId = TaskId,
        Status = Status,
        StartedAt = StartedAt,
        UpdatedAt = UpdatedAt,
        LibraryId = LibraryId,
        LibraryName = LibraryName,
        RootPaths = [.. RootPaths],
        TotalFiles = TotalFiles,
        ProcessedFiles = ProcessedFiles,
        SuccessFiles = SuccessFiles,
        FailedFiles = FailedFiles,
        SkippedFiles = SkippedFiles,
        Progress = Progress,
        Stage = Stage,
        LastProcessedPath = LastProcessedPath,
        ErrorMessage = ErrorMessage,
    };
}

/// <summary>
/// 快照里的任务状态。和 <see cref="JobStatus"/> 是两个东西：
/// <see cref="JobStatus"/> 是【运行期】的会话状态（含 Paused），
/// 这里只关心【落盘后重启时】该怎么理解它。
/// </summary>
public static class JobCheckpointStatus
{
    /// <summary>还在跑（或者被强行结束时停在「还在跑」）。</summary>
    public const string Running = "running";

    /// <summary>正常跑完了。</summary>
    public const string Completed = "completed";

    /// <summary>被用户取消了。</summary>
    public const string Cancelled = "cancelled";

    /// <summary>失败了。</summary>
    public const string Failed = "failed";

    /// <summary>把运行期的会话状态翻译成落盘用的状态。</summary>
    public static string FromJobStatus(JobStatus status) => status switch
    {
        JobStatus.Completed => Completed,
        JobStatus.Cancelled => Cancelled,
        JobStatus.Failed => Failed,
        // Idle / Preparing / Running / Paused 一律记成「还在跑」：
        // 被强行结束的程序，磁盘上留下的最后一份快照必然是这几种之一。
        _ => Running,
    };

    /// <summary>
    /// 这份快照是否代表「任务还没结束」。
    /// 只有 <see cref="Running"/> 算未完成 —— 其余三种都是明确的终态。
    /// </summary>
    public static bool IsUnfinished(string? status) =>
        string.Equals(status, Running, StringComparison.Ordinal);
}
