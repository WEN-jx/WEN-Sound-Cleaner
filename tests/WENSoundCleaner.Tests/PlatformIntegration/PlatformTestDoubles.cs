using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Workflows;
using WEN.Audio.Contracts;
using TaskStatus = WEN.Audio.Contracts.TaskStatus;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// 一个「只记录、不做别的」的事件出口。
///
/// ============================================================
/// 【它测的是哪一件事】
/// ============================================================
/// 接入 Platform 之后，扫描 / 哈希 / 移动 / 清理 / 恢复都会在**原有落库动作之后**
/// 顺手报告一句「我这里发生了 X」。这些报告点如果接错位置（例如写库前就报、
/// 或者报了但 FileId 是错的），在真实环境里表现为「Platform 那边资产对不上」——
/// 而本地功能一切正常，极难发现。
///
/// 所以这里用一个把调用原样记下来的替身，断言「哪一件事、在什么时候、带什么参数」
/// 被报告了。它【不】连任何 Platform —— 施工单第九节明确本阶段不做真实联合测试。
/// </summary>
public sealed class RecordingEventSink : IPlatformEventSink
{
    private readonly ConcurrentQueue<PublishedEvent> _events = new();

    public IReadOnlyList<PublishedEvent> Events => [.. _events];

    /// <summary>清空已记录的事件（用于「只关心某个阶段之后发生了什么」的断言）。</summary>
    public void Clear()
    {
        while (_events.TryDequeue(out _))
        {
            // 排空即可。
        }
    }

    /// <summary>按名称取某一类事件的次数。</summary>
    public int CountOf(string name) => _events.Count(e => e.Name == name);

    public PublishedEvent? First(string name) => _events.FirstOrDefault(e => e.Name == name);

    public bool PublishFileDiscovered(long fileId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileDiscovered), fileId, null, null));
        return true;
    }

    public bool PublishHashCompleted(long fileId, string fileHash)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishHashCompleted), fileId, fileHash, null));
        return true;
    }

    public bool PublishFileMoved(long fileId, string oldPath, string newPath, string? batchId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileMoved), fileId, oldPath, newPath));
        return true;
    }

    public bool PublishFileRenamed(long fileId, string oldPath, string newPath, string? batchId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileRenamed), fileId, oldPath, newPath));
        return true;
    }

    public bool PublishFileDeleted(long fileId, string path, string? reason, string? batchId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileDeleted), fileId, path, null));
        return true;
    }

    public bool PublishFileRestored(long fileId, string restoredPath, string? batchId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileRestored), fileId, restoredPath, null));
        return true;
    }

    public bool PublishFileMissing(long fileId)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishFileMissing), fileId, null, null));
        return true;
    }

    public bool PublishVolumeOffline(string rootPath)
    {
        _events.Enqueue(new PublishedEvent(nameof(PublishVolumeOffline), null, rootPath, null));
        return true;
    }

    public bool PublishOperationOutcome(string batchId, bool succeeded, string? detail)
    {
        _events.Enqueue(new PublishedEvent(
            nameof(PublishOperationOutcome), null, batchId, succeeded ? "true" : "false"));
        return true;
    }
}

/// <summary>被记录下来的一次报告。</summary>
/// <param name="Name">方法名。</param>
/// <param name="FileId">文件 Id（没有时为 null）。</param>
/// <param name="Arg1">第一个字符串参数。</param>
/// <param name="Arg2">第二个字符串参数。</param>
public sealed record PublishedEvent(string Name, long? FileId, string? Arg1, string? Arg2);

/// <summary>
/// 内存版任务通道。
///
/// ============================================================
/// 【它替代的是哪一个真实对象】
/// ============================================================
/// 生产环境里 <see cref="IPlatformTaskChannel"/> 由 <c>PlatformTaskChannel</c> 实现，
/// 把每个调用转发给 <c>PlatformClient</c>（一个 sealed class，必须真的连 Host 才能用）。
///
/// 本阶段不连真实 Host，所以用这个内存实现来验证**任务循环自己的逻辑**：
///   · 状态机是不是按协议推进（Accepted → Running → Completed）；
///   · 授权闸门有没有在执行之前生效；
///   · 幂等键是不是确定性的；
///   · 取消能不能打断正在跑的任务。
///
/// ⚠️ 它【不】验证 Platform 侧的协议实现 —— 那是 Platform 自己的测试范围。
///    任何「用这个替身跑通了」的结论都只能说明 Cleaner 这一侧的自洽性，
///    绝不能写成「与 Platform 完成互通」（施工单第九节的硬性措辞要求）。
/// </summary>
public sealed class FakeTaskChannel : IPlatformTaskChannel
{
    private readonly Dictionary<string, TaskRecord> _tasks = new(StringComparer.Ordinal);
    private readonly List<RecordedCall> _calls = [];

    /// <summary>所有被调用过的方法名（顺序记录）。</summary>
    public IReadOnlyList<string> CallNames => [.. _calls.Select(c => c.Name)];

    /// <summary>登记一个「等着被接手」的任务。</summary>
    public TaskRecord AddPendingTask(
        string taskId,
        TaskType type,
        string targetApplicationId,
        IReadOnlyList<AssetId>? inputAssets = null,
        JsonObject? parameters = null)
    {
        var task = new TaskRecord
        {
            TaskId = taskId,
            Type = type,
            SourceApplicationId = "wen.audio.library",
            TargetApplicationId = targetApplicationId,
            Status = TaskStatus.Created,
            InputAssets = inputAssets ?? [],
            Parameters = parameters,
        };

        _tasks[taskId] = task;
        return task;
    }

    /// <summary>取任务当前状态（不存在返回 null）。</summary>
    public TaskRecord? Get(string taskId) => _tasks.TryGetValue(taskId, out var t) ? t : null;

    /// <summary>所有已完成任务携带的幂等键。</summary>
    public IReadOnlyList<string?> CompletedIdempotencyKeys =>
        [.. _calls.Where(c => c.Name == nameof(CompleteTaskAsync)).Select(c => c.IdempotencyKey)];

    /// <summary>某方法被调用的次数。</summary>
    public int CountOf(string name) => _calls.Count(c => c.Name == name);

    /// <summary>
    /// 置为 true 时，所有状态推进都抛异常 —— 用来模拟「Platform 暂时不可用」。
    ///
    /// ⚠️ 只在少数「写回失败时该怎么办」的用例里打开；默认 false，不影响其它测试。
    /// </summary>
    public bool FailStatusUpdates { get; set; }

    /// <summary>
    /// 接单时的行为，用来模拟「请求发出去了但响应丢了」这一类真实网络故障（R6）。
    /// </summary>
    public AcceptBehavior AcceptMode { get; set; } = AcceptBehavior.Normal;

    /// <summary>
    /// 所有状态推进的记录：(taskId, 从, 到)。
    ///
    /// ⭐ 它是「状态机有没有按协议推进」的唯一直接证据 ——
    ///    只断言终态是不够的：<c>Accepted → Failed</c> 和
    ///    <c>Accepted → Running → Failed</c> 的终态完全一样，但前者在真实
    ///    Platform 上会被拒绝（TaskStateIllegal），任务会永远卡住。
    /// </summary>
    public IReadOnlyList<StatusTransition> StatusTransitions => [.. _transitions];

    /// <summary>某个任务经历过的状态序列（含起点）。</summary>
    public IReadOnlyList<TaskStatus> StatusPathOf(string taskId)
    {
        var path = new List<TaskStatus>();

        foreach (var transition in _transitions)
        {
            if (!string.Equals(transition.TaskId, taskId, StringComparison.Ordinal))
            {
                continue;
            }

            if (path.Count == 0)
            {
                path.Add(transition.From);
            }

            path.Add(transition.To);
        }

        return path;
    }

    /// <summary>
    /// 按 **Platform 自己的状态机**推进状态。
    ///
    /// ⚠️ 这一道校验是刻意加上的：替身如果比真实 Platform 宽松，
    ///    那么「循环推进了非法转换」这件事在测试里【永远看不出来】，
    ///    而它在真实环境里的表现是「任务永久卡在 Accepted」——
    ///    一个既不会报错、也不会自己恢复的死局。
    /// </summary>
    private void Transition(string taskId, TaskStatus to)
    {
        var task = _tasks[taskId];

        if (!TaskStateMachine.CanTransition(task.Status, to))
        {
            throw new InvalidOperationException(
                $"非法状态转换：{task.Status} → {to}（taskId={taskId}）。");
        }

        _transitions.Add(new StatusTransition(taskId, task.Status, to));
        _tasks[taskId] = task with { Status = to };
    }

    /// <summary>把某个任务标记成「已经被别人接手」，用于测试断线恢复。</summary>
    public void SetStatus(string taskId, TaskStatus status)
    {
        if (_tasks.TryGetValue(taskId, out var task))
        {
            _tasks[taskId] = task with { Status = status };
        }
    }

    // ---------------- IPlatformTaskChannel ----------------

    public Task<IReadOnlyList<TaskRecord>> ListPendingTasksAsync(CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(ListPendingTasksAsync), null, null));

        IReadOnlyList<TaskRecord> pending =
            [.. _tasks.Values.Where(t => TaskStateMachine.IsClaimable(t.Status))];

        return Task.FromResult(pending);
    }

    public Task<TaskRecord> AcceptTaskAsync(string taskId, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(AcceptTaskAsync), taskId, null));

        if (AcceptMode == AcceptBehavior.FailBeforeAccepting)
        {
            // 请求根本没到 Platform —— 任务还是可接手状态。
            throw new InvalidOperationException("模拟接单请求失败（Platform 尚未接单）。");
        }

        Transition(taskId, TaskStatus.Accepted);

        if (AcceptMode == AcceptBehavior.FailAfterAccepting)
        {
            // ⭐ 最阴险的一种：Platform 那边【已经接单了】，但响应在网络上丢了。
            //    客户端看到的是一次异常，而任务其实已经不是可接手状态 ——
            //    ListPendingTasks 从此再也看不到它。
            throw new InvalidOperationException("模拟接单响应丢失（Platform 其实已经接单）。");
        }

        return Task.FromResult(_tasks[taskId]);
    }

    public Task<TaskRecord> UpdateTaskStatusAsync(
        string taskId, TaskStatus status, string? waitingReason = null, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(UpdateTaskStatusAsync), taskId, status.ToString()));

        if (FailStatusUpdates)
        {
            throw new InvalidOperationException("模拟 Platform 暂时不可用。");
        }

        Transition(taskId, status);
        _tasks[taskId] = _tasks[taskId] with { WaitingReason = waitingReason };
        return Task.FromResult(_tasks[taskId]);
    }

    public Task<string> ReportOperationStartedAsync(
        OperationType type,
        IReadOnlyList<AssetId>? assetIds,
        string? taskId,
        string? batchId,
        CancellationToken ct = default)
    {
        var operationId = $"op-{_calls.Count}";
        _calls.Add(new RecordedCall(nameof(ReportOperationStartedAsync), taskId, operationId));
        return Task.FromResult(operationId);
    }

    public Task CompleteOperationAsync(
        string operationId, OperationStatus status, JsonObject? details = null, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(CompleteOperationAsync), operationId, status.ToString()));
        return Task.CompletedTask;
    }

    public Task<TaskRecord> CompleteTaskAsync(
        string taskId, TaskResult result, string? idempotencyKey, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(CompleteTaskAsync), taskId, idempotencyKey));

        Transition(taskId, TaskStatus.Completed);
        _tasks[taskId] = _tasks[taskId] with { Result = result };
        return Task.FromResult(_tasks[taskId]);
    }

    public Task<TaskRecord> FailTaskAsync(string taskId, TaskError error, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(FailTaskAsync), taskId, error.Code));

        Transition(taskId, TaskStatus.Failed);
        _tasks[taskId] = _tasks[taskId] with { Error = error };
        return Task.FromResult(_tasks[taskId]);
    }

    public Task<TaskRecord?> GetTaskAsync(string taskId, CancellationToken ct = default)
    {
        _calls.Add(new RecordedCall(nameof(GetTaskAsync), taskId, null));
        return Task.FromResult(Get(taskId));
    }

    private readonly List<StatusTransition> _transitions = [];

    private sealed record RecordedCall(string Name, string? TaskId, string? IdempotencyKey);
}

/// <summary>一次状态推进。</summary>
/// <param name="TaskId">任务 ID。</param>
/// <param name="From">推进前状态。</param>
/// <param name="To">推进后状态。</param>
public sealed record StatusTransition(string TaskId, TaskStatus From, TaskStatus To);

/// <summary>接单行为（模拟不同的网络故障形态）。</summary>
public enum AcceptBehavior
{
    /// <summary>正常接单。</summary>
    Normal,

    /// <summary>请求失败，Platform 没有接单（任务仍可接手）。</summary>
    FailBeforeAccepting,

    /// <summary>Platform 已经接单，但响应丢失。</summary>
    FailAfterAccepting,
}

/// <summary>
/// 任务侧测试的公共夹具：临时库 + 身份映射 + 一个空的账本文件。
///
/// ⚠️ 账本文件落在 <see cref="TempDatabase.RootDirectory"/> 里，
///    和数据库同生共死 —— 测试结束整个目录被删，不会在用户数据目录留任何东西。
/// </summary>
public sealed class PlatformTaskFixture : IDisposable
{
    public PlatformTaskFixture()
    {
        Database = new TempDatabase();
        Database.Service.Initialize();

        AssetMap = new FileAssetMapStore(Database.Service);
        JournalPath = Path.Combine(Database.RootDirectory, "platform-tasks.json");
        AwaitingPath = Path.Combine(Database.RootDirectory, "platform-awaiting.json");
        Channel = new FakeTaskChannel();

        // Files.LibraryId 有外键约束（生产连接串开了 Foreign Keys），
        // 所以必须先有一条 Libraries 记录，否则 AddFile 会当场被 SQLite 拒绝。
        LibraryId = Database.Service.AddLibrary(new Core.Models.LibraryModel
        {
            Name = "接入测试库",
            RootPath = Path.Combine(Database.RootDirectory, "library"),
            CreatedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
            UpdatedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
        });
    }

    public TempDatabase Database { get; }

    /// <summary>夹具预置的音频库 Id（所有测试文件都挂在这一个库下）。</summary>
    public long LibraryId { get; }

    public FileAssetMapStore AssetMap { get; }

    public string JournalPath { get; }

    /// <summary>「等待用户授权」清单文件（Stage 6-B）。</summary>
    public string AwaitingPath { get; }

    public FakeTaskChannel Channel { get; }

    public DatabaseService Db => Database.Service;

    /// <summary>往库里插一条文件记录并给它建立身份映射，返回 (FileId, AssetId)。</summary>
    public (long FileId, string AssetId) AddMappedFile(
        string fullPath,
        string? hash = null,
        long? libraryId = null)
    {
        var fileId = Db.AddFile(new Core.Models.FileModel
        {
            LibraryId = libraryId ?? LibraryId,
            FullPath = fullPath,
            Filename = Path.GetFileName(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = 1024,
            ModifiedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
        });

        if (hash is not null)
        {
            Db.SetFileHash(fileId, hash);
        }

        var assetId = AssetMap.GetOrCreateAssetId(fileId, hash);
        return (fileId, assetId);
    }

    public void Dispose() => Database.Dispose();
}

/// <summary>
/// 「任务驱动真实文件移动」测试的夹具。
///
/// ============================================================
/// 【它和 <see cref="PlatformTaskFixture"/> 的区别】
/// ============================================================
/// 前者只往库里插记录，文件不必真实存在 —— 够测哈希与身份。
/// 但「授权之后真的会搬文件」这一条必须有一条**真实的 V1.6 移动链路**：
/// 临时目录当音频库根 → 扫描登记 → 移动 → 搬完后局部复核扫描。
/// 本夹具就是把这条链路搭起来，且全部落在临时目录里。
///
/// ⚠️ 搬的是 <see cref="TempDirectory"/> 造出来的临时文件，测试结束整个目录删除。
/// </summary>
public sealed class PlatformMoveFixture : IDisposable
{
    public PlatformMoveFixture()
    {
        Database = new TempDatabase();
        Database.Service.Initialize();

        Directory = new TempDirectory();
        Libraries = new LibraryService(Database.Service);
        Library = Libraries.AddLibrary("移动接入测试库", Directory.Root);

        Gate = new OperationGate();
        Scanner = new AudioScanService(Database.Service, gate: Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Move = new FileMoveService(Database.Service, new FileSystemFileMover(), Gate);
        AssetMap = new FileAssetMapStore(Database.Service);
        Events = new RecordingEventSink();

        Workflow = new FileMoveWorkflow(Move, Scanner, Gate, Events, AssetMap);

        Channel = new FakeTaskChannel();
        JournalPath = Path.Combine(Database.RootDirectory, "platform-tasks.json");
        AwaitingPath = Path.Combine(Database.RootDirectory, "platform-awaiting.json");
    }

    public TempDatabase Database { get; }

    public TempDirectory Directory { get; }

    public LibraryService Libraries { get; }

    public Core.Models.LibraryModel Library { get; }

    public OperationGate Gate { get; }

    public AudioScanService Scanner { get; }

    public FileMoveService Move { get; }

    public FileMoveWorkflow Workflow { get; }

    public FileAssetMapStore AssetMap { get; }

    public RecordingEventSink Events { get; }

    public FakeTaskChannel Channel { get; }

    public string JournalPath { get; }

    /// <summary>「等待用户授权」清单文件（Stage 6-B）。</summary>
    public string AwaitingPath { get; }

    public DatabaseService Db => Database.Service;

    /// <summary>造一个临时文件、扫描登记、并建立「本地身份 + 平台身份」映射。</summary>
    public async Task<(long FileId, string AssetId, string Path)> CreateScannedFileAsync(
        string relativePath, int sizeInBytes = 2048, byte fill = 3)
    {
        var path = Directory.CreateFile(relativePath, sizeInBytes: sizeInBytes, fill: fill);

        var scan = await Scanner.ScanAsync(
            new ScanRequest { LibraryId = Library.Id }, null, CancellationToken.None);
        Assert.True(scan.AddedCount >= 1, "扫描应当至少登记一个文件。");

        var file = Db.GetFileById(FindFileIdByPath(path));
        Assert.NotNull(file);

        var assetId = AssetMap.GetOrCreateAssetId(file!.Id, file.FileHash);
        AssetMap.BindPlatformAssetId(file.Id, assetId);

        return (file.Id, assetId, path);
    }

    private long FindFileIdByPath(string fullPath)
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Files WHERE FullPath = $path LIMIT 1;";
        command.Parameters.AddWithValue("$path", fullPath);
        return Convert.ToInt64(command.ExecuteScalar()!);
    }

    public void Dispose()
    {
        Database.Dispose();
        Directory.Dispose();
    }
}

