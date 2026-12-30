using System.Text.Json.Nodes;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Workflows;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform.Tasks;

/// <summary>
/// 内置任务处理器。
///
/// ============================================================
/// 【为什么只做这几类】
/// ============================================================
/// 每一类都必须满足两条：
///   1. Cleaner 有**现成的、经过封板验证的**能力去做它（不新写文件操作逻辑）；
///   2. 做完之后 Cleaner 的数据库与磁盘**仍然自洽**。
///
/// 不满足的（例如 OrganizeLibrary 那种「按规则重组整个库」）**不做**，
/// 由任务循环以 <c>TASK_TYPE_UNSUPPORTED</c> 明确拒绝 ——
/// 一个诚实的「不支持」远好过一个猜出来的「差不多」。
/// </summary>
public static class PlatformTaskHandlers
{
    /// <summary>破坏性操作必须带的显式确认参数名（施工单 task-protocol §3.5）。</summary>
    public const string ConfirmedParameter = "confirmed";

    /// <summary>缺少显式确认时的错误码。</summary>
    public const string NotConfirmedCode = "DESTRUCTIVE_OPERATION_NOT_CONFIRMED";
}

/// <summary>
/// HashAsset：给输入资产重算内容指纹。
///
/// ⚠️ 它**不是**破坏性操作：只读文件、只写数据库的 <c>Files.FileHash</c>，
///    磁盘上的文件一个字节都不动。
///
/// ⚠️ 它【不】走 <c>AudioHashService</c>：那个服务是**按库**批处理的
///    （「把这个库里所有缺哈希的都算一遍」），而这里是**按资产**点名的。
///    硬套会把「算 3 个文件」变成「扫全库」。
///    但底层的 <see cref="FileHasher"/> 是同一个 —— 算法与 V1.0.0 完全一致。
/// </summary>
public sealed class HashAssetTaskHandler : IPlatformTaskHandler
{
    private readonly DatabaseService _database;
    private readonly IPlatformEventSink _events;
    private readonly OperationGate? _gate;

    public HashAssetTaskHandler(
        DatabaseService database,
        IPlatformEventSink? events = null,
        OperationGate? gate = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _events = events ?? NullPlatformEventSink.Instance;
        _gate = gate;
    }

    /// <inheritdoc />
    public TaskType Type => TaskType.HashAsset;

    /// <inheritdoc />
    public bool IsDestructive => false;

    /// <inheritdoc />
    public IReadOnlyList<PlatformTaskTargetPreview> PreviewTargets(PlatformTaskContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var previews = new List<PlatformTaskTargetPreview>(context.Targets.Count);

        foreach (var target in context.Targets)
        {
            // ⚠️ 只读：只查数据库，不碰磁盘、不写任何东西。
            try
            {
                if (target.LocalFileId is not { } fileId)
                {
                    previews.Add(new PlatformTaskTargetPreview(
                        target.AssetId.Value, null, null, "本地没有对应的文件记录，执行时会跳过。"));
                    continue;
                }

                var file = _database.GetFileById(fileId);

                previews.Add(file is null
                    ? new PlatformTaskTargetPreview(
                        target.AssetId.Value, null, null, "本地文件记录已不存在，执行时会跳过。")
                    : new PlatformTaskTargetPreview(target.AssetId.Value, file.FullPath, null, null));
            }
            catch (Exception)
            {
                // 说不清会动什么，不该让任务失败 —— 只是界面少显示一行。
                previews.Add(new PlatformTaskTargetPreview(target.AssetId.Value, null, null, null));
            }
        }

        return previews;
    }

    /// <inheritdoc />
    public Task<PlatformTaskExecution> ExecuteAsync(PlatformTaskContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        using var gateLease = _gate?.TryEnter(OperationGate.ScopeHash);
        if (_gate is not null && gateLease is null)
        {
            return Task.FromResult(new PlatformTaskExecution(
                0,
                0,
                context.Targets.Count,
                [],
                [new TaskError
                {
                    Code = "OPERATION_BUSY",
                    Message = $"另一个文件操作正在进行中（{_gate.CurrentOperation}），本次哈希计算未开始。",
                }],
                $"操作繁忙（{_gate.CurrentOperation}），本次任务已跳过。"));
        }

        var success = 0;
        var failure = 0;
        var skipped = 0;
        var changes = new List<TaskAssetChange>();
        var errors = new List<TaskError>();

        foreach (var target in context.Targets)
        {
            ct.ThrowIfCancellationRequested();

            if (target.LocalFileId is not { } fileId)
            {
                skipped++;
                errors.Add(new TaskError
                {
                    Code = "ASSET_NOT_MAPPED_LOCALLY",
                    Message = "该资产在本地没有对应的文件记录，已跳过。",
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            var file = _database.GetFileById(fileId);
            if (file is null)
            {
                skipped++;
                errors.Add(new TaskError
                {
                    Code = "LOCAL_FILE_RECORD_MISSING",
                    Message = "本地文件记录已不存在，已跳过。",
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            try
            {
                var hash = FileHasher.ComputeSha256(file.FullPath, ct);
                _database.SetFileHash(file.Id, hash);
                _events.PublishHashCompleted(file.Id, hash);

                success++;
                changes.Add(new TaskAssetChange
                {
                    AssetId = target.AssetId,
                    OldLocation = file.FullPath,
                    NewLocation = file.FullPath,
                    State = AssetState.Available,
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failure++;
                errors.Add(new TaskError
                {
                    Code = "HASH_FAILED",
                    Message = ex.Message,
                    AssetId = target.AssetId.Value,
                    Detail = file.FullPath,
                });
            }
        }

        return Task.FromResult(new PlatformTaskExecution(
            success,
            failure,
            skipped,
            changes,
            errors,
            $"哈希完成 {success} 项，失败 {failure} 项，跳过 {skipped} 项。"));
    }
}

/// <summary>
/// MoveAsset / RenameAsset：把输入资产对应的文件搬到新位置 / 换个名字。
///
/// ============================================================
/// 【⭐⭐ 这是破坏性操作，两道闸门都必须在】
/// ============================================================
///   1. **授权闸门**（任务循环里的 <see cref="PlatformTaskAuthorization"/>）——
///      默认拒绝，任务进 WaitingForUser；
///   2. **显式确认参数**（本处理器检查 <c>parameters.confirmed == true</c>）——
///      协议 task-protocol §3.5 的要求。
///
/// 缺任何一个都**不会动文件**。这不是冗余：第一道挡的是「整个应用还没被授权」，
/// 第二道挡的是「这一个任务本身没被确认」。
///
/// ============================================================
/// 【真正的移动一行都没有重写】
/// ============================================================
/// 它调用的就是 V1.6 封板的那条链路
/// （<see cref="FileMoveWorkflow"/>：12 条前置校验 → 搬运 → 数据库同步 → 局部复核扫描）。
/// 本处理器只负责把任务参数翻译成一次 <see cref="FileMoveRequest"/>。
/// </summary>
public sealed class FileMoveTaskHandler : IPlatformTaskHandler
{
    private readonly DatabaseService _database;
    private readonly FileMoveWorkflow _workflow;
    private readonly bool _renames;

    /// <param name="database">数据库服务（读文件记录）。</param>
    /// <param name="workflow">移动工作流（V1.6 封板链路）。</param>
    /// <param name="renames">
    /// true = 本处理器处理 <see cref="TaskType.RenameAsset"/>（参数是 <c>newFileName</c>，同目录改名）；
    /// false = 处理 <see cref="TaskType.MoveAsset"/>（参数是 <c>targetPath</c>，完整目标路径）。
    /// </param>
    public FileMoveTaskHandler(DatabaseService database, FileMoveWorkflow workflow, bool renames)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _renames = renames;
    }

    /// <inheritdoc />
    public TaskType Type => _renames ? TaskType.RenameAsset : TaskType.MoveAsset;

    /// <inheritdoc />
    public bool IsDestructive => true;

    /// <inheritdoc />
    public IReadOnlyList<PlatformTaskTargetPreview> PreviewTargets(PlatformTaskContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var previews = new List<PlatformTaskTargetPreview>(context.Targets.Count);

        foreach (var target in context.Targets)
        {
            // ⚠️ 只读：只查数据库 + 解析参数，绝不 BuildPlan、绝不动磁盘。
            //    界面要显示的是「它打算做什么」，不是「它已经做了什么」。
            try
            {
                if (target.LocalFileId is not { } fileId)
                {
                    previews.Add(new PlatformTaskTargetPreview(
                        target.AssetId.Value, null, null, "本地没有对应的文件记录，执行时会跳过。"));
                    continue;
                }

                var file = _database.GetFileById(fileId);
                if (file is null)
                {
                    previews.Add(new PlatformTaskTargetPreview(
                        target.AssetId.Value, null, null, "本地文件记录已不存在，执行时会跳过。"));
                    continue;
                }

                if (!TryResolveTargetPath(context.Task.Parameters, file, out var targetPath, out var pathError))
                {
                    previews.Add(new PlatformTaskTargetPreview(
                        target.AssetId.Value, file.FullPath, null, pathError));
                    continue;
                }

                previews.Add(new PlatformTaskTargetPreview(
                    target.AssetId.Value, file.FullPath, targetPath, null));
            }
            catch (Exception)
            {
                previews.Add(new PlatformTaskTargetPreview(target.AssetId.Value, null, null, null));
            }
        }

        return previews;
    }

    /// <inheritdoc />
    public async Task<PlatformTaskExecution> ExecuteAsync(PlatformTaskContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        // ---------- 闸门二：显式确认 ----------
        if (!IsConfirmed(context.Task.Parameters))
        {
            return PlatformTaskExecution.Failed(
                PlatformTaskHandlers.NotConfirmedCode,
                $"这是一次会改动磁盘文件的操作，任务参数必须显式带上 "
                + $"\"{PlatformTaskHandlers.ConfirmedParameter}\": true 才会执行。");
        }

        var success = 0;
        var failure = 0;
        var skipped = 0;
        var changes = new List<TaskAssetChange>();
        var errors = new List<TaskError>();

        foreach (var target in context.Targets)
        {
            ct.ThrowIfCancellationRequested();

            if (target.LocalFileId is not { } fileId)
            {
                skipped++;
                errors.Add(new TaskError
                {
                    Code = "ASSET_NOT_MAPPED_LOCALLY",
                    Message = "该资产在本地没有对应的文件记录，已跳过。",
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            var file = _database.GetFileById(fileId);
            if (file is null)
            {
                skipped++;
                errors.Add(new TaskError
                {
                    Code = "LOCAL_FILE_RECORD_MISSING",
                    Message = "本地文件记录已不存在，已跳过。",
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            if (!TryResolveTargetPath(context.Task.Parameters, file, out var targetPath, out var pathError))
            {
                failure++;
                errors.Add(new TaskError
                {
                    Code = "TASK_PARAMETERS_INVALID",
                    Message = pathError,
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            var request = new FileMoveRequest(file.FullPath, targetPath, file.LibraryId);
            var plan = _workflow.BuildPlan(request);

            if (!plan.CanExecute)
            {
                // ⚠️ 计划阶段就被拒 —— 磁盘和数据库一个字节都没动。
                //    如实转述 Cleaner 自己给出的理由（界面用的也是同一句话）。
                failure++;
                errors.Add(new TaskError
                {
                    Code = "MOVE_BLOCKED",
                    Message = plan.BlockMessage ?? "移动被拒绝。",
                    AssetId = target.AssetId.Value,
                });
                continue;
            }

            var outcome = await _workflow.ExecuteAsync(plan, ct).ConfigureAwait(false);

            if (outcome.Succeeded)
            {
                success++;
                changes.Add(new TaskAssetChange
                {
                    AssetId = target.AssetId,
                    OldLocation = file.FullPath,
                    NewLocation = outcome.Move.TargetPath,
                    State = AssetState.Moved,
                });
            }
            else
            {
                // ⚠️ 注意这里把「文件其实已经搬过去了、只是数据库没同步」
                //    也算作失败 —— 因为对 Platform 而言，它关心的
                //    「资产现在在哪」这件事**还没被独立印证**。
                //    但错误信息里会如实写出 Cleaner 的原话，不掩盖。
                failure++;
                errors.Add(new TaskError
                {
                    Code = outcome.Outcome.ToString(),
                    Message = outcome.Message,
                    AssetId = target.AssetId.Value,
                    Detail = file.FullPath,
                });
            }
        }

        return new PlatformTaskExecution(
            success,
            failure,
            skipped,
            changes,
            errors,
            $"移动/重命名完成 {success} 项，失败 {failure} 项，跳过 {skipped} 项。");
    }

    private static bool IsConfirmed(JsonObject? parameters) =>
        parameters is not null
        && parameters.TryGetPropertyValue(PlatformTaskHandlers.ConfirmedParameter, out var node)
        && node is JsonValue value
        && value.TryGetValue<bool>(out var confirmed)
        && confirmed;

    private bool TryResolveTargetPath(
        JsonObject? parameters, FileModel file, out string targetPath, out string error)
    {
        targetPath = string.Empty;
        error = string.Empty;

        if (parameters is null)
        {
            error = "任务缺少参数。";
            return false;
        }

        if (_renames)
        {
            if (!TryReadString(parameters, "newFileName", out var newFileName))
            {
                error = "重命名任务缺少字符串参数 newFileName。";
                return false;
            }

            var directory = Path.GetDirectoryName(file.FullPath);
            if (string.IsNullOrEmpty(directory))
            {
                error = "无法从源路径推导出所在目录。";
                return false;
            }

            targetPath = Path.Combine(directory, newFileName);
            return true;
        }

        if (!TryReadString(parameters, "targetPath", out var raw))
        {
            error = "移动任务缺少字符串参数 targetPath。";
            return false;
        }

        targetPath = raw;
        return true;
    }

    private static bool TryReadString(JsonObject parameters, string name, out string value)
    {
        value = string.Empty;

        if (!parameters.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (!jsonValue.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text;
        return true;
    }
}
