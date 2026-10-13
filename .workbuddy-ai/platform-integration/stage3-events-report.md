# Stage 3 报告 — 事件发布与订阅

> 施工单：WEN Sound Cleaner — Platform 1.0 生态接入施工单（第八节 Stage 3）
> 日期：2026-10-13
> 状态：**完成（事件发布 + 事件订阅）**，构建 0 警告 0 错误，Core 700/700、UI 212/212 全绿
> ⚠️ 本报告不含任何「真实 Library 联调通过」的结论 —— 按施工单第九节，本阶段不进行三应用真实联合测试。

---

## 一、这一阶段做了什么

把 Cleaner 侧真实发生的事，通过**一个窄接口**交给 Platform；同时把 Platform 推来的事件
接回来，带**幂等**与**自身事件过滤**。

| 项 | 落点 |
|----|------|
| 事件出口（窄接口） | `Core/Platform/IPlatformEventSink.cs`（9 个方法 + `NullPlatformEventSink`） |
| 事件出口（真实现） | `Core/Platform/PlatformGateway.cs`（有界 Channel + 后台 pump） |
| 事件订阅 | `PlatformGateway.StartEventSubscriptionAsync` + `HandleInboundEventAsync` |
| 发布点①：新文件发现 | `Scanner/AudioScanService.cs`（`ProcessFile` 落库后） |
| 发布点②：哈希完成 | `Hashing/AudioHashService.cs`（`SetFileHash` 之后） |
| 发布点③：移动 / 重命名 | `Workflows/FileMoveWorkflow.cs`（`ReportMove`） |
| 发布点④：删除 | `Cleanup/CleanupService.cs`（确认进回收站之后） |
| 发布点⑤：恢复 | `Restore/RestoreService.cs`（确认回到磁盘之后） |
| 组合根接线 | `App/Services/AppServices.cs`（默认关闭，`CreateWithPlatform` 显式开启） |

---

## 二、⭐ 最重要的设计决定：**默认零副作用**

`PlatformIntegrationOptions.Enabled` 默认 **false**。

- 未启用 ⇒ `AppServices` **一个 Platform 对象都不创建**，事件出口是
  `NullPlatformEventSink.Instance`（9 个方法全部 `return false`，什么都不做）。
- 于是各服务的代码路径与 V1.0.0 **逐条相同**，只是多了几次「返回 false」的判断。
- 启用必须走**显式入口** `AppServices.CreateWithPlatform(...)`：
  没有给现有 `Create` 重载加可选参数，因为 `Create(paths, recycleBin, null)`
  会在 `journalMode` 与 `platformOptions` 之间产生编译歧义。

**验证**：Core 700/700、UI 212/212 —— 未启用路径下行为与 V1.0.0 无差异。

---

## 三、发布点的「位置」是怎么定的

每个发布点都遵守同一条规矩：**先写数据库、再发事件**，而且只在**事实已经确认**之后发。

| 事件 | 发布条件 | 为什么不能更早 |
|------|----------|----------------|
| FileDiscovered | `InsertNew` 拿到新 Id 之后 | 没有 Id 就没有可引用的身份 |
| HashCompleted | `SetFileHash` 之后 | 哈希没落库就报「算完了」是假的 |
| FileMoved / Renamed | 移动结果 `FileWasMoved == true` 之后 | 被拒 / 失败时磁盘一个字节都没动 |
| FileDeleted | **确认进了回收站**之后 | 回收失败的文件仍在磁盘上 |
| FileRestored | **确认文件回到磁盘**之后 | 恢复失败的仍在回收站里 |

**非阻塞保证**：`IPlatformEventSink` 的每个方法只往有界队列塞一个对象就返回，
**绝不阻塞、绝不抛**。这条写进了接口的注释里，因为调用点全在扫描 / 移动主循环内 ——
抛异常会把一次正常扫描变成失败，阻塞会把「每秒上万文件」拖成「每秒几十个」。

---

## 四、⭐⭐ 移动时的身份继承（施工单第四节）

**问题**：Cleaner 的移动会写**两条**记录 —— 目标位置 upsert 一条新的（`TargetFileId`）、
旧记录标 MISSING（`SourceFileId`，**不删除**）。而 `FileAssetMap.asset_id` 是按
`file_id` 建的唯一索引 ⇒ 物理文件换了记录 Id，Asset ID 就跟着换了 ——
**直接违反「文件移动和重命名不应无故改变 Asset ID」。**

**解决**：新增 `DatabaseService.ReassignAssetMapping(fromFileId, toFileId)` +
`FileAssetMapStore.ReassignMapping`，在 `FileMoveWorkflow.ReportMove` 里于**发布事件之前**
把身份行从源记录搬到目标记录：

```
① 身份继承：source.FileAssetMap → target.FileAssetMap（asset_id / platform_asset_id 一起搬）
② 发布位置变化：此时事件里带的 targetFileId 已经持有身份
```

顺序**不能反**：反过来的话网关会以为目标是个全新文件，于是给它造一个新资产 ——
一次搬家凭空多出一个 Asset ID。

**安全边界（绝不覆盖既有身份）**：`UpsertMergedFile` 会复用同一路径上已存在的旧记录
（例如一条早已 DELETED 的行）。那条映射代表「以前在这个位置上的另一个物理文件」。
所以实现里先查目标有没有映射，**有就原样不动、返回 false** —— 宁可不继承，也不猜。

---

## 五、事件订阅：SDK 做「至少一次」，我们做「幂等」

`PlatformClient.SubscribeEventsAsync` 的语义（读源码确认）：

- 另起**独立连接**，后台读取通知；
- handler 正常返回后才 `AcknowledgeEvent`；
- handler 抛异常则**不 ACK**，重连后按游标重投。

⇒ 「同一条事件被投递多次」是**协议保证的行为**，不是异常。因此 `HandleInboundEventAsync`：

1. **幂等**：按 `EventId` 去重（`RememberEvent`，`HashSet` + `Queue` 有界窗口 8192 条）。
   有界是刻意的：事件流是长期的，重投窗口远小于 8192。
2. **自身事件过滤（LoopGuard 第一道）**：`SourceApplicationId == wen.sound-cleaner` 的事件
   是我们自己上报后被推回来的回声，**根本不处理** —— 正是 LoopGuard 要防的循环。
3. **派给别人的任务安静跳过**：`TaskCreated` 的 `TargetApplicationId` 不是我们 ⇒ 记一行日志就 ACK。
4. **绝不抛**：抛出去 = 不 ACK = 反复重投，最后拖垮订阅连接。所有异常吞成日志。
5. 订阅本身幂等：`_subscriptionStarted` 防止重复订阅（会重复收事件）。

⚠️ 订阅用的是**第二条管道**，失败**不影响**已建立的主连接，也不把状态改成 Disconnected ——
只是「收不到别人的事件」而已。

---

## 六、⭐⭐ 协议覆盖缺口（如实记录，未擅自扩展）

读 Platform 1.0 真实源码确认，资产域只有 5 个写方法：

```
CreateAsset / UpdateAssetLocation / UpdateMetadata / CreateAssetVersion / PublishAsset
```

而 `AssetHashUpdated` / `AssetDeleted` / `AssetRestored` / `AssetRenamed` 这四类事件
在 `PlatformServices` 里**没有任何发送点**。也就是说施工单第六节要求的这些上报
**没有对应的 API 可以表达**：

| 施工单要求上报 | Platform 1.0 有无 API | 本实现的处理 |
|----------------|----------------------|--------------|
| 新文件发现 | ✅ CreateAsset | 真实上报（按需创建资产） |
| 位置变化（移动 / 重命名） | ✅ UpdateAssetLocation | 真实上报（Asset ID 不变） |
| 哈希完成 | ❌ 无 | 本地记日志「无法上报 Platform 1.0」 |
| 删除 | ❌ 无 | 同上 |
| 恢复 | ❌ 无 | 同上 |
| 丢失 | ❌ 无 | 同上 |
| 磁盘离线 | ❌ 无 | 同上 |
| 操作成功 / 失败 | ⚠️ ReportOperation（Any 语义，见下） | 本地记日志 |

**处理原则**（施工单第十一节「先记录问题、提出最小兼容方案」）：
- **没有修改 Platform 任何一行代码**；
- `PlatformGateway.HandleAsync` 对这些事件**如实记日志「无法上报 Platform 1.0（无对应协议方法）」**，
  **绝不假装成功**；
- 最小兼容方案见第七节。

### 6.1 「操作结果」这一项的一个细节

Platform 的 `ReportOperation` 走**能力授权**，而 `AuthorizationService.Requirements` 用的是
`allowed.Any(...)`（**满足任意一个即可**）。Cleaner 声明的能力里包含 `Organize`，
因此**不需要**为「报告 Delete 操作」扩展协议或新增 `Delete` 能力。

---

## 七、最小兼容方案（提议，**未实施**）

供后续与 Platform 侧讨论，**本阶段一律不动 Platform 代码**：

1. **删除 / 恢复 / 丢失 / 磁盘离线**：建议 Platform 在 1.1 增补
   `UpdateAssetState(assetId, state, reason?)` 单一方法（而不是四个新方法），
   覆盖 Deleted / Missing / PendingVerification / Unavailable 四种状态迁移，
   并对应发出 `AssetDeleted` / `AssetRestored` 等既有事件。
   —— 这与数据模型里既有的 `AssetState` 枚举一致，属于**补发送点**而非**改协议**。
2. **哈希更新**：`AssetHashUpdated` 已有事件类型与 payload，只缺发送点。
   建议随 `UpdateAssetLocation` 同批补一个 `UpdateAssetContent(assetId, contentId, status)`。
3. **在缺口补齐之前**：Cleaner 侧**只记本地日志**，不重试、不降级伪造。
   事件语义在 Cleaner 内部**已经完整产生**（`IPlatformEventSink` 的 9 个方法都在被调用），
   一旦 Platform 提供方法，只需在 `PlatformGateway.HandleAsync` 里把对应分支从
   「记日志」改成「调用」，**其余代码一行不用动**。

---

## 八、改动的文件清单

**新增（Core/Platform/）**
- `IPlatformEventSink.cs`（窄接口 + Null 实现）
- `IPlatformGateway.cs`、`PlatformGateway.cs`
- `IPlatformLogger.cs`、`PlatformIntegrationOptions.cs`
- `AssetIdentity.cs`、`FileAssetMapStore.cs`

**修改（Core）**
- `Database/DatabaseSchema.cs`（v2→v3，+FileAssetMap 表与 2 个唯一索引）
- `Database/DatabaseService.cs`（身份映射方法组 + `ReassignAssetMapping`）
- `Database/ScanWorkspace.cs`（`InsertNew` 返回新 Id）
- `Scanner/AudioScanService.cs`（事件出口 + `PublishFileDiscovered`）
- `Hashing/AudioHashService.cs`（事件出口 + `PublishHashCompleted`）
- `Cleanup/CleanupService.cs`（事件出口 + `PublishFileDeleted`）
- `Restore/RestoreService.cs`（事件出口 + `PublishFileRestored`）
- `Workflows/FileMoveWorkflow.cs`（事件出口 + 身份继承 + `ReportMove`）
- `WENSoundCleaner.Core.csproj`（ProjectReference → Platform SDK）

**修改（App）**
- `Services/AppServices.cs`（可选网关 + `CreateWithPlatform`）

**修改（测试 —— 只更新「产品当前结构版本」这个预期值，未删测试、未放宽断言）**
- `SchemaMigrationTests.cs`、`DatabaseServiceTests.cs`、
  `DatabaseStatisticsTests.cs`、`ScanWorkspaceTests.cs`
  （`user_version` 2→3、表 3→4、索引 7→9）

> ⚠️ **诚实记录**：Stage 2 把 schema 升到 v3 时，这 4 个测试文件里的硬编码预期值
> 没有同步更新，导致 Core 有 7 条测试变红。本阶段补齐。
> 断言守的始终是「Initialize 之后库的版本 == 产品声明的版本」，只是那个版本号按设计前进了。

---

## 九、本阶段**未**做的事（不得标为通过）

- ❌ 未做三应用真实联合测试（施工单第九节明确要求本阶段不做）。
- ❌ 未接单、未执行任务、未返回任务结果 —— 那是 Stage 4。
- ❌ 未验证「真实 Platform Host 在线时的事件往返」—— 需要 Stage 5 的 Mock 协议测试。
- ❌ 未在真实 58.4 万条目库上跑接入路径（未启用 ⇒ 与 V1.0.0 相同路径，无新增风险）。
- ⚠️ `StartTaskLoopAsync` 仍是占位：记一行「属于 Stage 4」。
