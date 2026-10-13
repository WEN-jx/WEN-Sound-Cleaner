# Stage 4 报告 — 任务接收、执行、返回与恢复

> 施工单第七节（任务安全）、第三节第 ⑧⑨⑩ 项、第六节（双向通信）、第八节（施工顺序）。
> 交付物对应第十节第 ⑥ 项「事件与任务适配器」。

---

## 一、这一阶段做了什么

把「Platform 派一个任务给 Cleaner → Cleaner 执行 → 把结果还回去」这条链路建起来。

```
后台循环：ListPendingTasks()
   → 过滤 targetApp == 本应用
   → AcceptTask(taskId)
   → ⭐ 授权闸门（默认拒绝破坏性任务）
   → 落本地账本（断线恢复用）
   → UpdateTaskStatus(Running)
   → ReportOperationStarted(...)
   → 执行（复用 V1 封板的 FileMoveWorkflow / FileHasher）
   → CompleteOperation(...)
   → CompleteTask(result, idempotencyKey)   // 幂等
```

---

## 二、新增文件

| 文件 | 职责 |
|------|------|
| `Platform/Tasks/PlatformTaskAbstractions.cs` | `IPlatformTaskChannel` 窄接口、`PlatformTaskChannel` 生产实现、`IPlatformTaskHandler`、`PlatformTaskAuthorization`、`PlatformTaskWiring`、结果/上下文记录 |
| `Platform/Tasks/PlatformTaskLoop.cs` | 任务循环本体（接单 / 授权 / 执行 / 逐项报告 / 完成 / 取消 / 恢复） |
| `Platform/Tasks/PlatformTaskHandlers.cs` | 内置处理器：`HashAssetTaskHandler`、`FileMoveTaskHandler`（移动 / 重命名） |
| `Platform/Tasks/PlatformTaskJournal.cs` | 「正在进行中的任务」本地流水账（JSON 小文件，原子写，读写不抛） |

---

## 三、⭐⭐ 设计决定 1：授权闸门默认**拒绝**破坏性任务

### 3.1 为什么

Cleaner 从 V1.0.0 起就有一条铁律：**绝不自动删除、绝不替用户决定动哪个文件**。
一个来自 Platform 的任务同样不能绕过它。

所以 `PlatformTaskAuthorization.Default`：

| 任务性质 | 默认 | 行为 |
|----------|------|------|
| 非破坏性（`HashAsset` —— 只读文件、只写库里的哈希） | **允许** | 正常执行 |
| 破坏性（`MoveAsset` / `RenameAsset` / `RestoreAsset`） | **拒绝** | 推进到 `WaitingForUser`，写明原因，**不执行、也不失败** |

这不是「没做完」，而是**故意的产品行为**。

### 3.2 两道闸门，不是冗余

| 闸门 | 位置 | 挡什么 |
|------|------|--------|
| ① 授权闸门 | 任务循环，**执行之前** | 「整个应用还没被授权做破坏性操作」 |
| ② 显式确认 | `FileMoveTaskHandler` 内部 | 「**这一个任务本身**没被确认」（协议 task-protocol §3.5：`parameters.confirmed == true`） |

缺任何一个都**不会动文件**。

### 3.3 RED-CHECK 证据

把 `IsAllowed` 临时改成 `return true`（闸门失效）：

```
[FAIL] DestructiveTask_WithoutAuthorization_GoesToWaitingForUser_AndNeverExecutes
[FAIL] Authorization_DefaultsToDenyDestructive
失败! - 失败: 2，通过: 30
```

恢复后重新全绿。⇒ 这两条测试**确实在测闸门**，不是恒真断言。

---

## 四、⭐⭐ 设计决定 2：复用 V1 封板链路，一行移动逻辑都不重写

`FileMoveTaskHandler` 只做一件事：**把任务参数翻译成一次 `FileMoveRequest`**。
真正的移动走的是 V1.6 封板的完整链路：

```
FileMoveWorkflow
  → 12 条前置校验（FileMoveService.BuildPlan）
  → 文件系统搬运
  → 数据库同步
  → 搬完后对【源父目录 + 目标父目录】做局部复核扫描
```

同样地，`HashAssetTaskHandler` 用的是**同一个** `FileHasher.ComputeSha256` —— 算法与 V1.0.0 完全一致。

⚠️ 一个刻意的**不**复用：`HashAssetTaskHandler` **不**走 `AudioHashService`。
那个服务是**按库**批处理的（「把这个库里所有缺哈希的都算一遍」），而任务是**按资产**点名的。
硬套会把「算 3 个文件」变成「扫全库」。

---

## 五、设计决定 3：幂等键必须**确定性**

```csharp
private string IdempotencyKey(string taskId) => $"wen.sound-cleaner:{taskId}";
```

⭐ 绝不能带时间戳 / Guid / 随机数 —— 那样每次重放都是新键，
Platform 的去重（宪法 7.3）就**完全失效**了，而且这种错误在功能上「看不出来」。

三层幂等：

1. **同一进程内**：`_running`（`ConcurrentDictionary`）保证一个 taskId 同时只被处理一次；
2. **跨进程重启**：本地账本记下「正在做」，重启时走**恢复**而不是**重做**；
3. **对 Platform**：`CompleteTask` 带上述确定性幂等键。

---

## 六、设计决定 4：断线恢复只迁移状态，**不自动重跑**

崩溃前它可能已经移动了 5 个文件里的 3 个。重跑会把那 3 个**再动一次** ——
对一个「会动用户文件」的操作来说，这是不可接受的猜测。

所以恢复路径是（对齐 Platform `task-protocol` §5）：

```
账本里有 taskId + Platform 上还是 Running/Accepted
   → UpdateTaskStatus(Interrupted, "执行进程中断。")
   → UpdateTaskStatus(Recoverable, "等待发起方或用户决定是否重做。")
   → 销账
```

**是否重做由发起方（或用户）决定。**

账本本身刻意做成 JSON 小文件而不是数据库表：它是**派生数据**，删掉最多让恢复做不了，
不会丢任何用户数据 —— 与既有的 `JobCheckpointStore` / `LibraryStateStore` 同一种东西。

---

## 七、取消

| 时机 | 行为 |
|------|------|
| 任务还没开始执行 | 记一笔，等它真被取出来时**直接跳过**（不接单、不完成） |
| 任务正在执行 | 通过 `CancellationToken` 打断；`OperationCanceledException` 被捕获后**不再** `CompleteTask`（Platform 侧已是 `Cancelled`，再完成是非法转换） |

---

## 八、组合根接线（`AppServices`）

```csharp
IPlatformEventSink events = NullPlatformEventSink.Instance;
if (platformOptions is { Enabled: true })
{
    Platform = new PlatformGateway(platformOptions, database, logger: null,
        new PlatformTaskWiring(
            paths.PlatformTaskJournalFile,
            new PlatformTaskAuthorization(),          // ⚠️ 默认：拒绝破坏性任务
            eventSink => [
                new HashAssetTaskHandler(database, eventSink),
                new FileMoveTaskHandler(database, Workflow, renames: false),
                new FileMoveTaskHandler(database, Workflow, renames: true),
            ]));
    events = Platform;
}
```

⭐ 处理器用**工厂委托**惰性构造：它们需要 `FileMoveWorkflow`，
而工作流是在组合根里**晚于**网关创建的（网关要先存在，因为工作流要拿它当事件出口）。
把构造推迟到 `StartTaskLoopAsync` 那一刻，两个方向就都通了。

⚠️ 未接入 Platform 时**整条路径都不存在**（网关为 null，`PlatformTaskWiring` 也不会被构造）。

---

## 九、⚠️ 协议覆盖缺口（如实记录，未擅自扩展）

| 施工单要求 | Platform 1.0 是否有对应方法 | Cleaner 现状 |
|------------|------------------------------|--------------|
| 新文件发现 | ✅ `CreateAsset` | 已接（按需创建资产） |
| 位置变化（移动） | ✅ `UpdateAssetLocation` | 已接 |
| 位置变化（重命名） | ✅ `UpdateAssetLocation` | 已接 |
| 哈希完成 | ❌ **无发送点** | 如实记日志 |
| 删除 | ❌ **无发送点** | 如实记日志 |
| 恢复 | ❌ **无发送点** | 如实记日志 |
| 丢失 | ❌ **无发送点** | 如实记日志 |
| 磁盘离线 | ❌ **无发送点** | 如实记日志 |

读 Platform 真实源码确认：`AssetHashUpdated` / `AssetDeleted` / `AssetRestored` / `AssetRenamed`
这几个事件类型**在 `PlatformServices` 里没有任何发送点** —— 协议里有事件枚举，但没有对应的公开方法。

按施工单第十一节「先记录问题、提出最小兼容方案」，**未修改 Platform 任何代码**。
最小兼容方案已在 `stage3-events-report.md` §七 提出（**未实施**）。

---

## 十、本阶段**未**做的事（不得标为通过）

- ❌ 未与真实 Platform Host 联调 —— 施工单第九节明确本阶段不做三应用真实联合测试。
- ❌ 未验证「真实 Platform 上任务状态的端到端往返」—— 全部用内存替身验证。
- ❌ 未实现 `OrganizeLibrary` 等「按规则重组整个库」的任务 —— **刻意**拒绝（`TASK_TYPE_UNSUPPORTED`），
  因为 Cleaner 没有经过封板验证的对应能力，一个诚实的「不支持」远好过一个猜出来的「差不多」。
- ❌ 未实现任务取消后的「清理已做一半的副作用」—— 半途取消的文件操作按 `Recoverable` 交由发起方决定。
- ⚠️ 界面上**没有**「任务等待用户授权」的确认入口 —— 破坏性任务当前会停在 `WaitingForUser`。
  这是**有意的安全默认值**，不是遗漏。
