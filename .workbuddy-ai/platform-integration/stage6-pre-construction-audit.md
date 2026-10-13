# WEN Sound Cleaner — Stage 6 施工前只读审计报告

> 审计对象：**WEN Sound Cleaner**（Platform 接入专项 Stage 6 施工前审计）
> 审计性质：**只读**。本报告不修改任何源代码 / 配置 / 数据库 / 用户数据 / Git 历史。
> 审计时间：2026-10-13
> 结论摘要：**当前接入层代码在运行时不可达（dead code）**；`WaitingForUser` 是**没有出口的死胡同**；UI 侧**完全没有** Platform 任务界面。**建议施工前先由用户决策「是否把接入真正接线到 App 启动」**（见 §7 Step 0）。

---

## 1. 项目身份确认

| 项 | 实际值 | 证据 |
|----|--------|------|
| 仓库根目录 | `E:\WorkBuddy Ai\SoundCleaner` | `pwd` → `/e/WorkBuddy Ai/SoundCleaner` |
| Git 分支 / HEAD | **不存在** | `git rev-parse --show-toplevel` → `fatal: not a git repository (or any of the parent directories): .git` |
| 工作区状态 | **无法判定**（无版本控制） | `ls -la .git` → `No such file or directory` |
| 最近 Stage 0–5 提交记录 | **不存在** | 同上。项目从 V1.0.0 起就没有 `.git` |
| 未提交的用户修改 | **无法判定**（无 VCS） | — |
| 运行进程 | 无 `WENSoundCleaner` / 无 `dotnet` 进程 | `tasklist` 过滤为空 |
| 数据库锁 | 无 | `E:\WEN Sound Cleaner Data\Database\` 下**没有** `-journal` / `-wal` / `-shm` |
| 发布基线 | 存在 | `dist/framework-dependent/WENSoundCleaner.App.exe` 等 12 个文件 |

### ⚠️ 施工单第二节要求的 Git 信息无法提供

- 施工单要求报告「当前 Git 分支、HEAD、工作区状态、最近 Stage 0–5 的实际提交记录」。
- **实际：本仓库没有 `.git`**，因此以上四项**全部无法提供**。
- 这与项目既有约定一致（`MEMORY.md` 已记录「没有 `.git`」），**不是本次审计发现的异常**。
- 后果：**Stage 0–5 不存在任何提交记录或版本标签**；回退能力只能靠**文件级备份**，**不得伪造提交记录或版本标签**（项目铁律）。

### 数据库只读校验（未被接入改动）

`.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）实测：

```
文件大小(字节) : 372097024        ← 与基线一致
user_version   : 2                ← 仍为 2，未被迁移
Libraries      : 5 行
Files          : 537953 行
Operations     : 142 行
索引数量       : 7
用户表         : ['Files', 'Libraries', 'Operations']
```

⇒ **真实库与 V1.0.0 基线逐项一致**（`372,097,024 B` / `uv=2` / 3 表 / 7 索引 / `5·537,953·142`）。Stage 2 的 `FileAssetMap`（v2→v3）**只在副本上验证过，真实库未被迁移**。

---

## 2. 当前真实架构

### 2.1 组合根接线（`src/WENSoundCleaner.App/Services/AppServices.cs`）

```
App.xaml.cs:204   _services = AppServices.CreateDefault();
                        │
                        └─ AppServices ctor (AppServices.cs:41  platformOptions = null)
                                 │
                                 ├─ AppServices.cs:71   IPlatformEventSink events = NullPlatformEventSink.Instance;
                                 ├─ AppServices.cs:82   if (platformOptions is { Enabled: true }) { ... }   ← false，整段跳过
                                 │       ├─ :84  Platform = new PlatformGateway(platformOptions, database, logger:null, new PlatformTaskWiring(...))
                                 │       │            └─ :88-104  PlatformTaskWiring(
                                 │       │                        JournalPath: paths.PlatformTaskJournalFile,
                                 │       │                        Authorization: new PlatformTaskAuthorization(),   ← 默认拒绝破坏性
                                 │       │                        HandlerFactory: sink => [ HashAssetTaskHandler, FileMoveTaskHandler(renames:false), FileMoveTaskHandler(renames:true) ])
                                 │       └─ :105 events = Platform;
                                 ├─ :109  Scanner = new AudioScanService(database, Checkpoints, Operations, events);
                                 ├─ :110  Hasher  = new AudioHashService(database, Operations, events);
                                 ├─ :117  Cleanup = new CleanupService(database, recycleBin, Operations, events);
                                 ├─ :121  Restore = new RestoreService(database, new RecycleBinParser(), recycleBinLocator, new RestoreFileMover(), events);
                                 └─ :175-176 Workflow = new FileMoveWorkflow(Move, Scanner, Operations, events,
                                                                             platformOptions is { Enabled: true } ? new FileAssetMapStore(database) : null);
```

`AppServices.cs:422`（`CreateDefault`）与 `:436`（`CreateWithPlatform`）签名：

- `CreateDefault()` → `new AppServices(..., platformOptions: null)` ⇒ **`Platform` 属性为 `null`，`events` 恒为 `NullPlatformEventSink.Instance`**。
- `CreateWithPlatform(..., PlatformIntegrationOptions platformOptions)`（`:436-458`）→ 唯一能真正建网关的入口。

### 2.2 ⭐⭐ 关键发现：接入层当前**不可达**

| 事实 | 证据 |
|------|------|
| `AppServices.CreateWithPlatform` 在全仓库**零调用点** | `grep -rn "CreateWithPlatform" src tests tools --include=*.cs` → 仅命中定义行 `AppServices.cs:436` |
| `App.xaml.cs:204` 用的是 `CreateDefault()` | 同上 |
| `IPlatformGateway.TryConnectAsync` 在**生产代码中零调用点** | `grep -rn "TryConnectAsync" src tests tools` → 仅命中接口声明（`IPlatformGateway.cs:46`）、实现（`PlatformGateway.cs:112`）、注释 |
| 订阅与接单循环**只在 `TryConnectAsync` 成功之后**才启动 | `PlatformGateway.cs:194-198`：`if (connected) { await StartEventSubscriptionAsync(ct); await StartTaskLoopAsync(ct); }` |

⇒ **即使把 `Enabled` 设为 `true`，Cleaner 也永远不会连接 Platform**（没人调 `TryConnectAsync`），于是**永远不会订阅事件、永远不会接单**。
⇒ 当前 `Core/Platform/` 的 11 个文件 + `Tasks/` 4 个文件在**运行时全部是死代码**。
⇒ 这不影响 V1.0.0 单机行为（`NullPlatformEventSink` 零开销），但意味着**「生态接入」尚未真正接线**。

### 2.3 任务层调用链（仅在假设接线后的路径上成立）

```
PlatformGateway.StartEventSubscriptionAsync (PlatformGateway.cs:489-520)
    └─ PlatformClient.SubscribeEventsAsync(HandleInboundEventAsync)   (SDK:191)
           └─ HandleInboundEventAsync (PlatformGateway.cs:588-633)
                 ├─ :593 RememberEvent(eventId)          ← 幂等去重（有界 8192，:690-712）
                 ├─ :602 过滤自身事件（LoopGuard 源头）
                 ├─ :611 TaskCreated  → HandleTaskCreated  (:635-664) → _taskLoop.SignalWork()
                 └─ :615 TaskCancelled→ HandleTaskCancelled(:666-675) → _taskLoop.RequestCancel()

PlatformGateway.StartTaskLoopAsync (PlatformGateway.cs:535-580)
    └─ new PlatformTaskLoop(new PlatformTaskChannel(client), new PlatformTaskJournal(journalPath),
                            authorization, assetMap, handlerFactory(this), applicationId, log, pollInterval)

PlatformTaskLoop.RunAsync (PlatformTaskLoop.cs:153-193)
    ├─ :160 RecoverInterruptedTasksAsync   ← 断线恢复（只迁移状态，不重跑）
    └─ :171 PollOnceAsync (:195-214)
            └─ :197 ListPendingTasksAsync  →  :206 过滤 targetApplicationId  →  :212 ProcessTaskAsync

PlatformTaskLoop.ProcessTaskAsync (PlatformTaskLoop.cs:221-357)
    ├─ :223 _running.TryAdd(taskId)                          ← 进程内幂等
    ├─ :236 _cancelRequested 检查                            ← 执行前已取消则跳过
    ├─ :243 AcceptTaskAsync
    ├─ :246 处理器查找失败 → FailAsync(TASK_TYPE_UNSUPPORTED)
    ├─ :255 ⭐ 授权闸门 _authorization.IsAllowed(...)  → 否 ⇒ :258 UpdateTaskStatusAsync(WaitingForUser) 并 return
    ├─ :266 journal.Begin(taskId, type)                      ← 落本地账
    ├─ :272 UpdateTaskStatusAsync(Running)
    ├─ :277 ReportOperationStartedAsync
    ├─ :281-287 ResolveTargets → handler.ExecuteAsync
    ├─ :306 CompleteOperationAsync
    ├─ :320 CompleteTaskAsync(IdempotencyKey(taskId))        ← 幂等键 :475 = "wen.sound-cleaner:{taskId}"
    └─ :348 finally { journal.Finish; 清理 _taskCancellations / _cancelRequested / _running }
```

**处理器的能力边界（重要安全设计）**：`PlatformTaskContext`（`PlatformTaskAbstractions.cs:173-177`）**不包含** `IPlatformTaskChannel` ⇒ 处理器**无法自行调用 Platform**。所有与 Platform 的往返集中在任务循环一处。

**已实现的处理器**（`PlatformTaskHandlers.cs`）：

| 处理器 | TaskType | `IsDestructive` | 底层能力 |
|--------|----------|-----------------|----------|
| `HashAssetTaskHandler`（`:45-142`） | `HashAsset` | **false**（`:60`） | `FileHasher.ComputeSha256` + `SetFileHash`（`:104-105`），**不走** `AudioHashService`（按库批处理，会把「算 3 个」变成「扫全库」） |
| `FileMoveTaskHandler`（`:165-372`，`renames:false`） | `MoveAsset` | **true**（`:188`） | `FileMoveWorkflow`（V1.6 封板链路，**一行移动逻辑未重写**） |
| `FileMoveTaskHandler`（`renames:true`） | `RenameAsset` | **true** | 同上（参数用 `newFileName`，同目录改名） |

其余 `TaskType`（如 `OrganizeLibrary` / `MetadataUpdate` / `RestoreAsset`）**无处理器** ⇒ 走 `:246-252` → `FailAsync("TASK_TYPE_UNSUPPORTED")`，**诚实拒绝**。

---

## 3. WaitingForUser 状态机（逐项追踪）

### 3.1 哪些任务会进入 WaitingForUser

**唯一入口**：`PlatformTaskLoop.ProcessTaskAsync` 第 254-263 行。

```csharp
// ---------- 3. ⭐ 授权闸门（在动任何东西之前） ----------
if (!_authorization.IsAllowed(task.Type, handler.IsDestructive))
{
    var reason = PlatformTaskAuthorization.DescribeWaitingReason(task.Type);
    await _channel.UpdateTaskStatusAsync(
        task.TaskId, TaskStatus.WaitingForUser, reason, taskCts.Token);
    return;
}
```

判据 = `PlatformTaskAuthorization.IsAllowed`（`PlatformTaskAbstractions.cs:233-241`）：

```csharp
public bool IsAllowed(TaskType type, bool destructive)
{
    if (AllowedTypes is { } allowed && !allowed.Contains(type)) return false;
    return !destructive || AllowDestructiveTasks;
}
```

- 组合根传的是 `new PlatformTaskAuthorization()`（`AppServices.cs:95`）⇒ `AllowDestructiveTasks = false`、`AllowedTypes = null`。
- ⇒ **所有 `IsDestructive == true` 的处理器都被拒** ⇒ 目前即 **`MoveAsset` / `RenameAsset`**。
- `HashAsset`（`IsDestructive == false`）**不会被拒**，直接执行。

### 3.2 哪些文件操作会触发授权要求

由处理器自行声明的 `IsDestructive`（`PlatformTaskAbstractions.cs:187-202`）决定，当前：

- **触发**：`MoveAsset`（移动文件）、`RenameAsset`（重命名文件）。
- **不触发**：`HashAsset`（只读磁盘 + 只写数据库 `Files.FileHash`）。
- ⚠️ **缺口**：`DeleteAsset` / `RestoreAsset` 等**没有处理器**，因此**既不会触发授权、也不会执行**（走 `TASK_TYPE_UNSUPPORTED`）。

### 3.3 WaitingForUser 状态保存在哪里

**答案：只在 Platform 端。Cleaner 本地不保存。**

| 存储位置 | 是否保存 WaitingForUser | 证据 |
|----------|------------------------|------|
| Platform `tasks` 表 | ✅ 保存（`status` + `waiting_reason`） | `TaskManager.UpdateStatusAsync`（`TaskManager.cs:142-148`）写 `Status` / `WaitingReason` |
| Platform 事件流 | ✅ 产生一条 `TaskCreated` 类型事件（载荷含 `status`） | `TaskManager.cs:150-164`（中间状态复用 `EventType.TaskCreated`，`_ =>` 分支） |
| Cleaner `PlatformTaskJournal`（`platform-tasks.json`） | ❌ **不保存** | `journal.Begin` 在**授权通过之后**才调用（`PlatformTaskLoop.cs:266`），且 `Begin` 内部写死 `TaskStatus.Running.ToString()`（`PlatformTaskJournal.cs:94-95`） |
| Cleaner 数据库 | ❌ 不保存 | 全仓 `grep WaitingForUser` 在 `Core/` 只命中任务层，无任何表字段 |
| Cleaner 内存 | ❌ 不保存 | 授权拒绝分支直接 `return`，未写入 `_running` 之外的任何结构 |

⇒ **重启后 Cleaner 完全不知道有这条待授权任务**（Platform 侧状态仍在，发起方仍可见）。

### 3.4 用户拒绝后，任务状态如何变化

**⚠️ 无实现。** 全仓库没有任何「用户拒绝」的代码路径：

- `grep -rn "拒绝\|Decline\|Reject" src/WENSoundCleaner.App` → 无 Platform 任务相关命中。
- 任务循环里**没有**「从 WaitingForUser 退回」的分支。

### 3.5 用户取消后，任务状态如何变化

| 场景 | 行为 | 证据 |
|------|------|------|
| 任务**正在执行**时收到 `TaskCancelled` 事件 | `RequestCancel` → `cts.Cancel()` → `handler.ExecuteAsync` 抛 `OperationCanceledException` → `:327-331` 记日志，**不**调 `CompleteTask`（因为 Platform 侧已是 Cancelled，再 Complete 是非法转换） | `PlatformTaskLoop.cs:122-139`、`:327-331` |
| 任务**尚未开始**时收到取消 | `_cancelRequested.TryAdd(taskId, 0)`；下次被取出时 `:236-240` 直接跳过 | `PlatformTaskLoop.cs:140-144`、`:236-240` |
| 任务**已处于 WaitingForUser** 时收到取消 | ⚠️ `_cancelRequested.TryAdd` 记一笔，但该任务**永远不会再出现在 `ListPendingTasksAsync` 里** ⇒ **这笔记录永远不会被消费**（`finally` 里的 `TryRemove` 也走不到） | 见 §3.7 |

### 3.6 用户授权后，如何重新进入执行流程

**⚠️ 无实现。** 这是本审计**最严重的功能缺口**：

- 状态机**允许** `WaitingForUser → Running`（`TasksModel.cs:107`：`[TaskStatus.WaitingForUser] = [TaskStatus.Running, TaskStatus.Cancelled, TaskStatus.Failed]`）。
- Platform 服务端**也允许**：`TaskManager.UpdateStatusAsync` 用 `TaskStateMachine.CanTransition`（`TaskManager.cs:137`），故 `UpdateTaskStatusAsync(taskId, Running)` **会成功**。
- 但 **Cleaner 没有任何代码调用它**。
- 且 **`ListPendingTasksAsync` 看不到 WaitingForUser 的任务**：`TaskStore.ListPendingAsync` SQL 为
  `WHERE target_app = $tgt AND status IN ($created, $pending)`（`Stores.cs:66-73`）——只返回 `Created` / `Pending`。

⇒ **结论：`WaitingForUser` 是当前实现的死胡同（dead end）。任务进得去、出不来。**
⇒ 恢复它的唯一办法是**发起方在 Platform 侧主动 `CancelTask`**，或**Cleaner 新增一条「按 taskId 直接推进」的路径**（见 §7 Step 1）。

### 3.7 执行成功 / 失败 / 部分成功如何回传

| 结局 | 回传 | 证据 |
|------|------|------|
| 成功 | `CompleteTaskAsync(taskId, TaskResult, "wen.sound-cleaner:{taskId}")` | `PlatformTaskLoop.cs:320-321`、`:488-497` |
| 失败（处理器返回失败） | 同上（`FailureCount > 0`），`CompleteOperationAsync` 状态取 `Failed` | `:300-302`、`:319` |
| 部分成功 | `TaskResult.SuccessCount/FailureCount/SkippedCount` + `Changes` + `Errors`；`TaskResult.IsPartial` 在 Platform 侧由 `FailureCount>0 \|\| SkippedCount>0` 判定（`TasksModel.cs:47-50`） | `:488-497` |
| 处理过程抛异常 | `FailAsync("TASK_PROCESSING_FAILED")` → `FailTaskAsync` | `:332-345`、`:510-516` |
| 不支持的任务类型 | `FailAsync("TASK_TYPE_UNSUPPORTED")` | `:246-252` |

### 3.8 软件关闭或崩溃后，任务能否恢复

**部分能。** `PlatformTaskJournal`（`PlatformTaskJournal.cs`，JSON 文件 `E:\WEN Sound Cleaner Data\Database\platform-tasks.json`，路径见 `AppPaths.cs:73`）：

- **开工前写账**（`:88-99`，注释明确「必须在动手之前写」），**收工后删账**（`:103-116`）。
- 重启时 `RecoverInterruptedTasksAsync`（`PlatformTaskLoop.cs:377-437`）：
  - 任务在 Platform 上已不存在 ⇒ 清账（`:395-400`）；
  - 已终态 ⇒ 清账（`:402-407`）；
  - 状态为 `Running` / `Accepted` ⇒ 迁到 `Interrupted`（`:411-412`）再迁到 `Recoverable`（`:414-416`）；
  - **⚠️ 刻意不自动重跑**（`:363-376` 长注释）：崩溃前可能已移动 5 个里的 3 个，重跑会把那 3 个再动一次。
- ⚠️ **只有「授权通过并进入执行」的任务才写账**。`WaitingForUser` 的任务**不写账** ⇒ 崩溃/重启后 Cleaner 对它的存在**一无所知**。

### 3.9 Platform 重复投递任务时，是否可能重复执行

三层防护：

1. **进程内**：`_running.TryAdd(task.TaskId, 0)`（`PlatformTaskLoop.cs:223`）——同一 taskId 同时只处理一次。
2. **跨进程**：`PlatformTaskJournal` 记「正在做」，重启走恢复而非重做（`:377-437`）。
3. **对 Platform**：`CompleteTaskAsync` 带**确定性**幂等键 `wen.sound-cleaner:{taskId}`（`:475`，`:472-474` 注释强调「绝不能带时间戳 / Guid / 随机数」）；Platform 端 `TaskManager.CompleteAsync` 同键返回既有结果（`TaskManager.cs:186-196`）。

⚠️ **但 `AcceptTaskAsync` 本身不幂等**：`TaskManager.AcceptAsync` 用 `CanTransition(existing.Status, Accepted)`（`TaskManager.cs:93`），而 `CanTransition(Accepted, Accepted)` 因「非终态允许同状态重放」返回 `true`（`TasksModel.cs:117-121`）⇒ 重复 Accept 会**再产生一条 `TaskAccepted` 事件**。实际影响小（Cleaner 侧有 `_running` 去重），但**不是零成本**。

### 3.10 状态流转图（实际实现）

```
                        ┌──────────────────────────────────────────┐
                        │  仅「已接线 + Enabled」时才存在这条路径     │
                        └──────────────────────────────────────────┘

  Platform: Created ──┐
  Platform: Pending ──┴──> [ListPendingTasksAsync 可见]
                                │
                                ▼
                     PlatformTaskLoop.PollOnceAsync
                                │
                                ▼
                        AcceptTaskAsync  ──> Accepted
                                │
                                ▼
                  _handlers.TryGetValue(task.Type)  ── 无 ──> FailAsync(TASK_TYPE_UNSUPPORTED) ──> Failed
                                │ 有
                                ▼
              ╔═════════════════════════════════════════════════╗
              ║  _authorization.IsAllowed(type, destructive)?   ║
              ╚═════════════════════════════════════════════════╝
                    │ 否                                    │ 是
                    ▼                                       ▼
        UpdateTaskStatusAsync(WaitingForUser)      journal.Begin  →  Running
                    │                                       │
                    │                                       ▼
        ╔═══════════════════════╗                 ReportOperationStarted
        ║  ⛔ 死胡同（无出口）    ║                          │
        ║  没有任何代码能把它     ║                          ▼
        ║  推回 Running          ║                 handler.ExecuteAsync
        ║  ListPendingTasks 也   ║                          │
        ║  看不到它              ║                          ▼
        ╚═══════════════════════╝                 CompleteOperation
                    │                                       │
                    ▼                                       ▼
        ┌────────────────────────┐              CompleteTask(幂等键)
        │  只能由【发起方】在      │                          │
        │  Platform 侧 CancelTask │                          ▼
        │  才能离开此状态          │                     Completed
        └────────────────────────┘

  ── 崩溃 / 关闭 ──
  journal 有账 + Platform 状态 Running/Accepted
        └──> Interrupted ──> Recoverable      （只迁移状态，不自动重跑）
```

**已实现（绿）**：`Created/Pending → Accepted → Running → Completed/Failed`；`Running → Interrupted → Recoverable`；`Running → Cancelled`（经事件）；`Accepted → WaitingForUser`。
**未实现（红）**：`WaitingForUser → Running`（授权后恢复）；`WaitingForUser → Failed`（用户拒绝）；`WaitingForUser → Cancelled`（Cleaner 侧主动取消）。

---

## 4. 安全审计

### 4.1 逐项结论

| # | 审计项 | 结论 | 证据 |
|---|--------|------|------|
| 1 | 授权前是否绝对禁止文件操作 | ✅ **成立** | 授权检查（`PlatformTaskLoop.cs:255`）在 `handler.ExecuteAsync`（`:287`）之前，且**在** `journal.Begin`（`:266`）与 `ReportOperationStartedAsync`（`:277`）之前；被拒路径只调 `UpdateTaskStatusAsync`，不碰磁盘 |
| 2 | 授权确认后、执行前是否重新检查源/目标路径 | ✅ **成立** | `FileMoveService.Execute` 第 322-342 行 `Recheck(plan)`（`FileMoveService.cs:388-423`）：重查 DB 记录 → 状态必须 `ACTIVE` → `FileSize`/`ModifiedTime` 必须与 plan 一致 → `InspectSource`（磁盘存在 + 大小/时间一致）→ 目标不得已存在 |
| 3 | 文件在等待授权期间发生变化 | ✅ **覆盖** | `Recheck` 第 405-408 行 `SourceChanged`；第 410-415 行 `InspectSource` |
| 4 | 源文件不存在 | ✅ **覆盖** | `InspectSource` → `SourceMissingOnDisk`（`FileMoveService.cs:647-652`） |
| 5 | 目标路径已存在 | ✅ **覆盖** | plan 阶段 `FileMoveBlockReason.TargetExists`（`:200`）+ Recheck `:417-420` |
| 6 | 重复任务如何防止重复操作 | ✅ 三层（见 §3.9）；⚠️ `AcceptTask` 非幂等 | `PlatformTaskLoop.cs:223`、`:475`；`TaskManager.cs:186-196`、`:93` |
| 7 | 用户拒绝后是否保证不执行 | ⚠️ **无法评估（无实现）** | 见 §3.4。默认拒绝 = 不动文件，但**没有「拒绝」这个动作** |
| 8 | 任务超时、断线、重连如何处理 | ⚠️ **部分缺失** | 配置项 `ReconnectBackoffMs` / `ReconnectBackoffMaxMs` 存在（`PlatformIntegrationOptions.cs`），但 `TryConnectAsync` **没有重连循环** ⇒ 断线后不会自动重连 |
| 9 | 状态不确定时是否错误地自动重试 | ✅ **不重试** | `RecoverInterruptedTasksAsync` 刻意只迁移状态（`PlatformTaskLoop.cs:363-376`） |
| 10 | 是否存在绕过 Cleaner 原有安全机制的调用路径 | ✅ **未发现** | `FileMoveTaskHandler` 复用 `FileMoveWorkflow`（`:268`）→ `FileMoveService`；闸门 R1（`FileMoveWorkflow.cs:119-137` `BeginNestedScope` + `TryEnter`）与 12 条前置校验全在；处理器接口不含 `IPlatformTaskChannel`（`PlatformTaskAbstractions.cs:164-167`） |

### 4.2 ⭐ Platform 来源任务 vs 本地用户操作的权限对比

**结论：Platform 来源任务的门槛【更高】，不存在提权路径。**

| | 本地用户操作 | Platform 来源任务 |
|--|--------------|-------------------|
| 前置校验 | `FileMoveService.BuildPlan` 12 条 | 同（复用同一链路） |
| 执行前复核 | `Recheck` | 同 |
| 闸门 R1 | ✅ | ✅ |
| 授权闸门 | ❌ 无 | ✅ `PlatformTaskAuthorization`（默认拒绝破坏性） |
| 显式确认参数 | ❌ 无 | ✅ `parameters.confirmed == true`（`PlatformTaskHandlers.cs:196-202`） |
| 可调用的 Platform API | — | ❌ 处理器拿不到 `IPlatformTaskChannel` |

⇒ **Platform 任务比本地用户操作多两道闸门**，符合施工单「Platform 来源的任务不能获得高于 Cleaner 本地用户操作的文件操作权限」。

### 4.3 风险清单

| # | 风险 | 代码位置 | 触发条件 | 后果 | 建议 |
|---|------|----------|----------|------|------|
| **R1** | **接入层不可达** | `AppServices.cs:436`（零调用）/ `App.xaml.cs:204` / `PlatformGateway.cs:112`（`TryConnectAsync` 零调用） | 任何运行 | 「生态接入」实为死代码；永远不连接、不订阅、不接单 | **Stage 6 必须先由用户决策是否接线**（§7 Step 0） |
| **R2** | **WaitingForUser 无出口** | `PlatformTaskLoop.cs:255-263` | 破坏性任务到达 | 任务永久卡住；用户无法授权、无法拒绝 | Stage 6 实现（§7 Step 1-4） |
| **R3** | **无断线重连循环** | `PlatformGateway.cs`（无对应代码） | Host 重启 / 网络中断 | 断线后永不恢复 | Stage 6 或 Stage 7 |
| **R4** | **取消对 WaitingForUser 无效** | `PlatformTaskLoop.cs:122-145`、`:236-240` | 已 WaitingForUser 时收到 `TaskCancelled` | `_cancelRequested` 条目永久残留（内存泄漏，量极小） | Stage 6 随 R2 一并处理 |
| **R5** | **`CompleteTask` 从 WaitingForUser 非法（协议实现 vs 文档不一致）** | `TasksModel.cs:107`（不含 `Completed`）vs `docs/Spec/task-protocol.md:121`（写 `WaitingForUser → Completed`） | 若在 WaitingForUser 上直接 Complete | Platform 抛 `TaskStateIllegal` | 记录为**协议文档缺口**；Cleaner 侧须**先转 `Running` 再 Complete** |
| **R6** | `AcceptTask` 非幂等 | `TaskManager.cs:93`、`TasksModel.cs:117-121` | 重复 Accept | 多余 `TaskAccepted` 事件 | 影响小；已有 `_running` 去重 |
| **R7** | 无「已执行」持久记录 | `PlatformTaskJournal`（`Finish` 即删） | `CompleteTask` 断线失败 | 无重复执行风险，但**无对账依据** | Stage 7 |
| **R8** | 4 个事件无协议方法 | `PlatformGateway.cs:360-370` | 哈希/删除/恢复/丢失/磁盘离线 | 无法上报（已如实记日志） | 已登记；需 Platform 侧 ADR |

---

## 5. UI 差距

### 5.1 已有界面（可复用）

| 组件 | 位置 | 说明 |
|------|------|------|
| **任务中心滑入面板** | `MainWindow.xaml:1238-1244` `TaskCenterPanel`，样式 `FadeInTaskCenterStyle`（`:256-260`），`Shell.IsTaskCenterOpen` 控制可见性 | 440 宽，右侧滑入，`ScrollViewer` + `StackPanel`，**天然可承载「待授权任务」列表** |
| 导航栏任务入口 | `MainWindow.xaml:401-406` `NavTaskButton`，`Content="{Binding TaskEntryText}"` | `MainViewModel.cs:449`：`TaskEntryText => RunningTaskCount == 0 ? "●" : $"● {RunningTaskCount}"` —— **徽标计数机制现成**，可扩展「待授权 N」 |
| 更多菜单入口 | `MainWindow.xaml:1567` `MoreMenuTaskCenterButton` | 同上 |
| 事件转发 | `MainWindow.xaml.cs:161-165`（`TaskCenterButton_Click` / `TaskCenterCloseButton_Click`）、`:192-195`（`MoreMenuTaskCenterButton_Click`） | 只做「事件转发 + 面板状态切换」，符合「UI 是可替换外壳」铁律 |
| 面板内容 | `MainWindow.xaml:1269-1342+` | 扫描 / Hash / 补读 的**运行进度**（状态/数量/错误/当前文件/进度条） |
| 确认对话框模板 | `RestoreConfirmWindow.xaml`、`CleanupConfirmWindow.xaml`、`PackageCleanupConfirmWindow.xaml` | 可作为「任务授权确认框」的版式模板 |
| 崩溃恢复对话框 | `ResumeTaskWindow.xaml`（`:49` 「上次有一个任务没有做完」，`:131-137` 「继续任务 / 重新开始」） | ⚠️ **针对扫描/Hash 的 checkpoint，与 Platform 任务无关**，不可直接复用 |

### 5.2 缺失交互（**全部缺失**）

`grep -rn "Platform\|WaitingForUser\|TaskRecord" src/WENSoundCleaner.App` 除 `AppServices.cs` 外**零命中** ⇒ UI 侧没有任何 Platform 任务实现。

| 施工单 §三.B 要求 | 现状 |
|-------------------|------|
| 待授权任务入口 | ❌ |
| 显示任务来源与任务 ID | ❌ |
| 显示操作类型 | ❌ |
| 显示源路径、目标路径、文件数量 | ❌ |
| 显示操作影响与风险 | ❌ |
| 提供确认 / 拒绝 / 取消操作 | ❌ |
| 显示执行进度与最终结果 | ❌ |
| 区分 等待授权 / 执行中 / 成功 / 失败 / 拒绝 / 取消 | ❌ |
| 查看历史任务 | ❌ |

### 5.3 布局约束（**不得破坏**）

顶层 `Grid` 为 **4 行**（`MainWindow.xaml:310-319`）：

```
Row 0  Height=Auto   → 导航栏 Border（含 NavTaskButton）
Row 1  Height=Auto   → LibraryChangeBanner（默认 Collapsed）
Row 2  Height=*      → MainAreaGrid（主工作区 + 浮层，TaskCenterPanel 在此行）
Row 3  Height=Auto   → 状态栏
```

⇒ 待授权入口**必须作为 Row 2 的 overlay**（与现有 `TaskCenterPanel` 同级），**不得新增顶层行**（会破坏「对比两张界面快照」的既有 UI 测试）。

---

## 6. Platform 1.0 兼容性

> 只读核对当前项目引用的 Platform 1.0 公开契约与 SDK，**未修改 Platform 任何文件**。

### 6.1 已经存在的能力

| 能力 | API | 位置 |
|------|-----|------|
| 任务 ID | `TaskId`（`TaskId.New().ToString()`） | `TaskManager.cs:29` |
| 任务状态定义 | 10 态枚举 `Created/Pending/Accepted/Running/Completed/Failed/Cancelled/WaitingForUser/Interrupted/Recoverable` | `Enums.cs:120-131` |
| 状态机 | `TaskStateMachine.CanTransition` / `IsTerminal` / `IsClaimable` | `TasksModel.cs:97-134` |
| 任务授权机制 | 能力表 `AuthorizationService.Requirements`；任务生命周期方法**无能力要求**（`RequiresCapability` 返回 false） | `Security.cs:101-129` |
| 任务确认后状态流转 | `UpdateTaskStatusAsync(taskId, status, waitingReason, ct)` | `SDK:143-147`；`TaskManager.cs:116-169` |
| 执行结果回传 | `CompleteTaskAsync(taskId, TaskResult, idempotencyKey)` / `FailTaskAsync` | `SDK:148-155` |
| 幂等机制 | `CompleteAsync` 同键返回既有结果；`CreateAsync` 同键抛冲突 | `TaskManager.cs:186-196`、`:48-57` |
| 事件发布/订阅 | `SubscribeEventsAsync(handler)` + 自动补拉 + `AcknowledgeEventAsync` | `SDK:191`、`SDK:240` |
| 断线重连/补偿 | 订阅连接内建「handler 正常返回才 ACK，异常则按游标重投」 | `SDK:191-240` |
| 版本兼容 | `CheckCompatibilityAsync(clientProtocolVersion)` | `SDK:69` |
| 操作登记 | `ReportOperationStartedAsync` / `CompleteOperationAsync` | `SDK:167-188` |

### 6.2 无法表达的能力（协议缺口，**已登记，未擅自扩展**）

| 施工单要求 | Platform 1.0 现状 | Cleaner 处理 |
|------------|-------------------|--------------|
| 哈希更新上报 | `AssetHashUpdated` **无发送点** | `PlatformGateway.cs:360-370` 如实记日志 |
| 删除上报 | `AssetDeleted` **无发送点** | 同上 |
| 恢复上报 | `AssetRestored` **无发送点** | 同上 |
| 重命名上报 | `AssetRenamed` **无发送点**（移动/重命名共用 `UpdateAssetLocation`） | 走 `UpdateAssetLocationAsync`（`PlatformGateway.cs:347-348`） |
| 文件丢失 / 磁盘离线 | 无对应事件与方法 | 同上，记日志 |

**资产域写方法全集**（`SDK`）：`CreateAsset` / `UpdateAssetLocation` / `UpdateMetadata` / `CreateAssetVersion` / `PublishAsset` —— 仅 5 个。

### 6.3 关键判断：「用户授权」能否用已有能力表达

**✅ 能，不需要协议扩展。**

- `WaitingForUser → Running` 在状态机里是**合法转换**（`TasksModel.cs:107`）。
- `TaskManager.UpdateStatusAsync` 用 `CanTransition` 校验（`TaskManager.cs:137`）⇒ `UpdateTaskStatusAsync(taskId, Running)` **会成功**。
- Platform 没有专门的 `AuthorizeTask` / `ConfirmTask` 方法，但**通用状态推进即可表达**「用户已授权」。
- ⇒ 符合施工单 §四.D「先检查是否能用已有通用事件、任务结果或状态更新表达」。

⚠️ **唯一真正的协议不一致**（R5）：`task-protocol.md:121` 声明 `CompleteTask | Running/WaitingForUser → Completed`，但 `TaskStateMachine` **不允许** `WaitingForUser → Completed`（`TasksModel.cs:107`）。⇒ Cleaner 侧必须**先 `UpdateTaskStatusAsync(Running)` 再 `CompleteTaskAsync`**，否则会收到 `TaskStateIllegal`。**这是文档缺口，不需要改 Platform 代码**。

### 6.4 哪些只是 Mock 验证

**全部 32 项接入测试**均使用测试替身，**没有任何真实 Host / 真实 Platform 参与**：

- `FakeTaskChannel`（`PlatformTestDoubles.cs:184-259`）实现 `IPlatformTaskChannel` 8 个方法。
- `RecordingEventSink`（同文件 `:46`、`:171`）记录发布与调用。
- `TempDatabase` / `TempDirectory` / `IntegrationEnvironment`（`IntegrationEnvironment.cs`）—— 全部在临时目录。

测试清单（26 个 `[Fact]`/`[Theory]` 方法，展开 32 个用例）：

```
AssetIdentityTests       : Backfill_CoversEveryFile… / Backfill_IsIdempotent… / ReassignMapping_KeepsAssetId…
                           ReassignMapping_RefusesInvalidArguments… / ToContentId_Normalizes… / ToContentId_ReturnsNull…
                           RefreshContentId_UpdatesContent_ButNeverTouchesAssetId
                           TwoCopiesOfSameContent_GetDistinctAssetIds_ButSameContentId
                           MappingOperations_NeverChangeFilesRows / FileAssetMap_HasForeignKeyCascade_ToFiles
EventPublishingTests     : Scan_PublishesFileDiscovered_ForEachNewFile / Scan_DoesNotPublish_ForUnchangedFilesOnSecondScan
                           Hash_PublishesHashCompleted_WithTheExactHashWrittenToDatabase
                           NullSink_LeavesScanAndHashBehaviourIdenticalToV1
                           DefaultIntegrationOptions_AreDisabled / NullEventSink_EveryMethodReturnsFalse_AndNeverThrows
TaskLoopTests            : HashTask_RunsFullLifecycle_AcceptRunReportComplete / CompleteTask_UsesDeterministicIdempotencyKey
                           DestructiveTask_WithoutAuthorization_GoesToWaitingForUser_AndNeverExecutes
                           DestructiveTask_AuthorizedButNotConfirmed_FailsWithoutMovingFile
                           DestructiveTask_AuthorizedAndConfirmed_ActuallyMoves
                           UnsupportedTaskType_FailsWithExplicitCode / TaskTargetingAnotherApplication_IsIgnored
                           CancelledBeforeExecution_IsSkipped_AndNeverAccepted
                           Recovery_MarksInterruptedRunningTaskAsRecoverable / Authorization_DefaultsToDenyDestructive
```

⚠️ **依施工单 §一.7 与 §九：以上结果不得描述为「真实 Platform 集成通过」，只能说「Mock 验证通过」。**
⚠️ **没有任何测试覆盖 `WaitingForUser → Running` 的恢复路径**（对应 R2 缺口）。

---

## 7. Stage 6 最小施工方案

> ⚠️ 以下为**方案**，本阶段**不施工**。依赖顺序自上而下。

### Step 0 —— 前置决策（非代码，**必须先做**）

| 项 | 内容 |
|----|------|
| 问题 | 当前接入层**不可达**（R1）。Stage 6 若不做「接线」，则所有授权/UI 功能都**无从触发**。 |
| 需要用户决策 | ① 是否让 `App.xaml.cs` 改用 `CreateWithPlatform` 并调用 `TryConnectAsync`？② 若接线，`Enabled` 默认值是否仍为 `false`（即「接线但不启用」）？ |
| 不做的后果 | Stage 6 交付的功能**只能在测试中验证**，运行时依旧不可达。 |
| 风险 | 接线会改变运行时行为（尝试连接管道）。**必须用户显式授权**。 |

### Step 1 —— WaitingForUser 出口：授权 / 拒绝（Core）

| 项 | 内容 |
|----|------|
| 修改范围 | `Core/Platform/Tasks/PlatformTaskLoop.cs`（新增公开方法）；复用已有 `IPlatformTaskChannel.UpdateTaskStatusAsync` / `FailTaskAsync` |
| 预计文件 | `PlatformTaskLoop.cs`（+ 可能 `PlatformTaskAbstractions.cs` 加枚举） |
| 实施方法 | 新增 `Task<...> ApproveWaitingTaskAsync(string taskId, ct)`：① `UpdateTaskStatusAsync(taskId, Running)`；② 因任务不在 `ListPendingTasks` 中，需**按 taskId 直接进入执行**（不能靠轮询）——建议抽出 `ProcessTaskByIdAsync(taskId)` 复用 `ProcessTaskAsync` 的执行段（`:265-325`）。新增 `DeclineWaitingTaskAsync(string taskId, string reason, ct)`：调 `FailTaskAsync`（**不**用 `CompleteTask`，因 R5） |
| 测试方法 | `FakeTaskChannel` 造 WaitingForUser 任务 → 调 Approve → 断言状态依次为 Running → Completed；调 Decline → 断言 Failed 且文件未动 |
| 验收条件 | Mock 下 `WaitingForUser → Running → Completed` 与 `WaitingForUser → Failed` 两条路径均可跑通 |
| 风险 / 回滚 | 低（新增方法，不改现有分支）。回滚 = 删除新方法 |

### Step 2 —— 待授权任务持久化（Core）

| 项 | 内容 |
|----|------|
| 问题 | Platform SDK **没有** `ListTasksByStatus`；`ListPendingTasks` 只返回 `Created`/`Pending`（`Stores.cs:66-73`）。⇒ Cleaner 必须**自己记住**它推入 WaitingForUser 的 taskId |
| 修改范围 | `Core/Platform/Tasks/PlatformTaskJournal.cs` 扩展，或新增 `PlatformPendingApprovalStore.cs` |
| 预计文件 | 新增 1 个（推荐独立文件，避免污染现有 journal 语义） |
| 实施方法 | 与 `PlatformTaskJournal` 同模式：原子写 JSON（`Save()` 同款「临时文件 + `File.Move` 覆盖」），位于 `AppPaths` 数据目录。记录 `taskId` / `type` / `waitingReason` / `inputAssets` / `parameters` 摘要 / `createdAt` |
| 测试方法 | 写入 → 重建 store → 断言仍能读出；文件损坏 → 返回空且不抛 |
| 验收条件 | 重启后待授权清单完整保留；损坏文件不导致启动失败 |
| 风险 / 回滚 | 中（新增持久化文件）。回滚 = 删除文件 + 删调用点；无数据迁移 |

### Step 3 —— 授权入口 UI（App）

| 项 | 内容 |
|----|------|
| 修改范围 | `MainWindow.xaml`（`TaskCenterPanel` 内新增「待授权任务」区）、`MainWindow.xaml.cs`（事件转发）、新增 `ViewModels/PendingTaskViewModel.cs` |
| 预计文件 | 3 个（1 新增 + 2 修改） |
| 实施方法 | 复用 `FadeInTaskCenterStyle` 面板壳与 `Shell` 状态机；每条待授权任务显示：来源 / 任务 ID / 操作类型 / 源路径 / 目标路径 / 文件数 / 风险说明；按钮「确认执行」/「拒绝」。**不得新增顶层 Grid 行**（保持 Row 0-3），入口放在 Row 2 的 overlay |
| 测试方法 | UI 测试用 `StaTestHost.WaitUntil(...)`（⚠️ **禁用** `task.GetAwaiter().GetResult()` 直接等待，会自死锁） |
| 验收条件 | 面板可开合；无待授权任务时不显示；不破坏既有界面快照测试 |
| 风险 / 回滚 | 中（UI 变更）。回滚 = 还原 XAML + 删除新 ViewModel |

### Step 4 —— 授权决定回写 Core（App → Core）

| 项 | 内容 |
|----|------|
| 修改范围 | `AppServices.cs` 暴露 `PlatformTaskLoop` 引用（经 `IPlatformGateway` 新增属性，或新增独立服务）；`PendingTaskViewModel` 调 Step 1 的方法 |
| 实施方法 | `IPlatformGateway` 新增 `ApproveWaitingTaskAsync` / `DeclineWaitingTaskAsync`，由 `PlatformGateway` 转发给 `_taskLoop` |
| 测试方法 | 集成测试：Mock 通道 + 真实 loop，走 UI ViewModel 的公开方法 |
| 验收条件 | 点「确认」→ 文件被移动（测试临时目录）；点「拒绝」→ 文件未动 |
| 风险 / 回滚 | 中。回滚 = 还原接口 |

### Step 5 —— 接线到 App 启动（**依赖 Step 0 决策**）

| 项 | 内容 |
|----|------|
| 修改范围 | `App.xaml.cs:204` |
| 实施方法 | 改 `CreateWithPlatform(...)` + 在合适时机 `await Platform.TryConnectAsync()`（失败仅降级，不影响启动） |
| 测试方法 | 启动测试：无 Platform 时启动耗时与 V1.0.0 一致；`Enabled=false` 时零副作用 |
| 验收条件 | `Enabled=false` 时行为与 V1.0.0 **逐字节一致** |
| 风险 / 回滚 | **高**（改变运行时行为）。回滚 = 还原 `App.xaml.cs` |

### Step 6 —— 测试与回归

| 项 | 内容 |
|----|------|
| 实施方法 | 新增测试（Step 1-4）+ Core 全量（现 732）+ UI 全量（现 212）+ 构建 0 警告 0 错误 + **RED-CHECK**（撤掉新逻辑确认测试变红） |
| 验收条件 | 见 §8 |

---

## 8. Stage 6 验收标准（PASS / FAIL）

| ID | 标准 | 判定方法 | 通过条件 |
|----|------|----------|----------|
| **A** | 授权前零文件操作 | 造 WaitingForUser 任务，断言磁盘与 DB 未变 | 源文件仍在原处；`Files` 行未变；无 `ReportOperationStarted` 调用（已有测试保持） |
| **B** | 授权后执行前重新校验 | 授权后、执行前篡改源文件 mtime | 必须拒绝；文件未动；错误含 `SourceChanged` |
| **C** | 拒绝后不执行 | 调 Decline | 文件未动；任务进入 `Failed`（非 `Completed`，因 R5） |
| **D** | 重启后待授权任务仍在 | 写账 → 重建 store → 读 | 清单仍含该 taskId；字段完整 |
| **E** | 已执行任务不重复 | `CompleteTask` 断线失败 → 重启 | 不重跑；Platform 侧状态不重复推进 |
| **F** | 结果不确定时进人工核查 | Running 崩溃 → 重启 | 状态为 `Recoverable`，**不自动重跑**（已有测试保持） |
| **G** | UI 待授权入口 | 有/无待授权任务两种情形 | 有则可见可开合；无则隐藏；**顶层 Grid 仍为 4 行** |
| **H** | 构建与回归 | `dotnet build` + `dotnet test`（Core/UI） | **0 警告 0 错误**；Core ≥ 732 全绿；UI 212 全绿 |
| **I** | 真实库未被污染 | `check-real-db.py` | `372,097,024 B` / `uv=2` / 3 表 / 7 索引 / `5·537,953·142` |
| **J** | 未启用时零副作用 | `Enabled=false` 运行 | 不建 `PlatformGateway`；`platform-tasks.json` 不被创建；行为与 V1.0.0 一致 |

**任一 FAIL ⇒ Stage 6 未通过。** 另：**Mock 测试通过 ≠ 真实生态互通**，不得混用措辞。

---

## 9. 暂不处理事项（**不得借 Stage 6 扩大范围**）

| 事项 | 归属 | 理由 |
|------|------|------|
| 三应用真实联合测试（Cleaner + Library + Platform Host） | **Stage 7** | 施工单 §九明确「本阶段暂不进行」 |
| 4 个协议缺口（`AssetHashUpdated`/`AssetDeleted`/`AssetRestored`/`AssetRenamed`） | **需 Platform 侧 ADR** | 施工单 §十一：不得擅自修改 Platform 1.0 冻结协议 |
| 断线重连循环（R3） | **Stage 7** | 与「真实 Host 联调」同批处理更有意义 |
| 事件订阅补偿重放对账（R7 对账依据） | **Stage 7** | 依赖真实 Platform |
| 界面「历史任务查看」 | **Stage 7+** | 需要 Platform 侧 `ListBySourceAsync`（SDK 未暴露）或本地全量台账 |
| 30 万行 / 58.4 万条目性能回归 | **维持不测** | 本机内存子系统不稳（DOCP/XMP 3600MHz），且接入默认关闭走零开销路径 |
| V1 未验证项（跨 Windows 用户 ACL、运行中拔盘、托盘退出路径、长时间浸泡） | **维持** | 与本阶段无关 |
| Library 元数据管理职责 | **不接手** | 施工单 §一.5 |

---

## 附录：本次审计使用的只读命令

```
pwd / git rev-parse --show-toplevel / git status / ls -la .git
tasklist | grep -i "WENSoundCleaner|dotnet"
ls -la "E:/WEN Sound Cleaner Data/Database/"
python .workbuddy-ai/tools/check-real-db.py          （mode=ro）
find src/WENSoundCleaner.Core/Platform -name "*.cs"
grep -rn "TryConnectAsync|CreateWithPlatform|IPlatformEventSink" src tests tools --include=*.cs
grep -rn "Platform|WaitingForUser|TaskRecord" src/WENSoundCleaner.App --include=*.cs --include=*.xaml
（只读读取 Platform 源码：Contracts / Tasks / Storage / Security / Protocol / SDK / docs/Spec）
```

**未执行**：任何构建（避免覆盖既有构建产物）、任何测试（避免动数据）、任何写操作、任何进程终止、任何 Git 操作。

---

## 结论

1. **项目身份**：仓库根 `E:\WorkBuddy Ai\SoundCleaner`，**无 `.git`** ⇒ 施工单要求的 Git 分支/HEAD/工作区/提交记录**无法提供**。数据库与 V1.0.0 基线**逐项一致**，未被接入改动。
2. **当前真实架构**：接入层（11 + 4 文件）已完整实现，但 **`CreateWithPlatform` 与 `TryConnectAsync` 在生产代码中零调用点** ⇒ **运行时不可达**。
3. **WaitingForUser**：入口唯一（授权闸门），状态**只存在 Platform 端**，**没有出口** —— 授权/拒绝/恢复**全部未实现**，是**死胡同**。
4. **安全**：授权前零文件操作、执行前 `Recheck`、双闸门、处理器无法直连 Platform —— **核心安全设计成立**；风险集中在「未接线」（R1）、「无出口」（R2）、「无重连」（R3）。
5. **UI**：**零** Platform 任务界面；但**已有**可复用的任务中心面板壳与徽标计数机制。
6. **Platform 兼容**：任务生命周期/幂等/事件订阅/版本兼容**均存在**；「用户授权」**可用 `UpdateTaskStatusAsync(Running)` 表达，无需协议扩展**；4 个事件上报**无法表达**；32 项测试**全部为 Mock 验证**。
7. **最小方案**：6 个 Step，**Step 0 必须先由用户决策「是否接线」**。
8. **验收**：10 条 PASS/FAIL 标准。
9. **暂不处理**：8 项，归 Stage 7 / ADR / 维持。

**⛔ 审计到此结束。等待用户审阅并明确授权后，方可开始 Stage 6 施工。**
