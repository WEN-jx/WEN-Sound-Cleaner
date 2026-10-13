# Stage 0 — WEN Sound Cleaner 基线审计与保护报告

> 任务：WEN Sound Cleaner 接入 WEN Audio Platform 1.0
> 依据：施工单《WEN Sound Cleaner — Platform 1.0 生态接入施工单》第二节（最高优先级：保护现有成果）
> 施工方：DeepSeek ｜ 日期：2026-10-13 ｜ 方式：**只读实测**，本阶段未修改任何生产代码或数据

---

## 1. 审计范围与方法

| 项 | 方法 | 结论来源 |
|---|---|---|
| 真实项目结构 | 目录遍历 + csproj 读取 | 实测 |
| Git 状态 | `git status` | 实测 |
| 发布包 | `ls dist/framework-dependent/` | 实测 |
| 数据库 | `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`） | 实测 |
| 构建基线 | `dotnet build WENSoundCleaner.slnx` | 实测 |
| Platform 规范 | 逐份精读 `docs/Spec/` + `src/` 真实源码 | 实测 |

**重要前提**：施工单第二节明确要求「不得假定当前目录、数据库数量或版本与历史报告完全一致」。本节所有数字均为**本轮现场实测**，不引用历史报告。

---

## 2. Cleaner 真实状态（实测）

### 2.1 Git 状态 —— ⚠️ 无仓库

```
$ git status
fatal: not a git repository (or any of the parent directories): .git
```

**结论：Cleaner 项目没有 `.git` 目录**，不存在可回退的 Git 基线。

⇒ **对施工单的影响（必须记录）**：
- 施工单要求「现有 V1.0.0 必须作为**可回退的独立基线**保留」。在没有 Git 的前提下，回退能力**只能靠文件级备份**，不能靠 `git checkout`。
- 本项目既有纪律（见 `MEMORY.md`）：**不得伪造提交记录或版本标签**。因此本任务全程不创建任何 Git 对象。
- **回退方案**：见 §5「基线保护措施」。

### 2.2 项目结构（实测）

```
WENSoundCleaner.slnx
├── src/WENSoundCleaner.Core/      net10.0        产品核心（无任何 UI 类型）
├── src/WENSoundCleaner.App/       net10.0-windows  WPF 外壳（UseWPF, x64）
├── tests/WENSoundCleaner.Tests/   net10.0        Core 测试
├── tests/WENSoundCleaner.UiTests/ net10.0-windows 真实 Show() 窗口的测试
└── tools/WENSoundCleaner.Benchmarks/ net10.0     规模验证（手动跑）
```

**已确认**：全仓库 `grep -rl "WEN.Audio"` → **0 命中**。即**当前尚无任何 Platform 接入代码**，本任务是从零开始的纯增量接入。

### 2.3 数据库基线（只读实测，`check-real-db.py`）

| 项 | 实测值 |
|---|---|
| 文件 | `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db` |
| 大小 | `372,097,024 B` |
| `user_version` | `2` |
| 用户表 | `Files` / `Libraries` / `Operations`（恰好 3 张） |
| 索引数 | **7**（`IX_Files_FileHash`、`IX_Files_LibraryId`、`IX_Files_Status`、`IX_Operations_BatchId`、`IX_Operations_OperatedTime`、`UX_Files_LibraryId_FullPath`、`UX_Libraries_RootPath`） |
| `Libraries` | 5 行 |
| `Files` | 537,953 行 |
| `Operations` | 142 行 |
| `sqlite_stat1` | 存在（已 ANALYZE） |
| v2 关键列 | `Files.Bitrate` 有、`Operations.FileCount` 有 |

**与 `MEMORY.md` 记载的 V1 封板基线完全一致** ⇒ 数据库自封板以来未被改动。

### 2.4 发布包（实测）

`dist/framework-dependent/` 共 **12 个文件**：`WENSoundCleaner.App.exe`(544,256 B)、`WENSoundCleaner.App.dll`、`WENSoundCleaner.Core.dll`、`Microsoft.Data.Sqlite.dll`、`SQLitePCLRaw.*.dll`(3)、`e_sqlite3.dll`、2× `.pdb`、`.deps.json`、`.runtimeconfig.json`。

### 2.5 构建基线（实测）

```
$ dotnet build WENSoundCleaner.slnx
已成功生成。  0 个警告  0 个错误
```

### 2.6 测试基线

按 `MEMORY.md` 记载为 **Core 700 / UI 212**（2026-10-12 V1 封板）。本阶段未重跑全量测试（留待 Stage 5 回归）；构建已确认全绿。

### 2.7 必须保护的功能清单（施工单第二节）

| # | 功能 | 承载代码 | 本任务处理 |
|---|---|---|---|
| 1 | 扫描 / 哈希 / 查重 / 整理 | `Core/Scanner` `Hashing` `Duplicates` `Packages` | **不改** |
| 2 | 文件夹 / 音效包级重复清理 | `Core/Packages` `Cleanup` `Merge` | **不改** |
| 3 | 精确重复检测（SHA-256） | `Core/Duplicates` `Files` | **不改** |
| 4 | 文件移动 / 删除 / 恢复 / 操作历史 | `Core/Files/FileMoveService` `Restore` `Database.Operations` | **不改**（只在成功点追加事件发布） |
| 5 | Snapshot + 启动变化检测 | `Core/Snapshot` | **不改** |
| 6 | 已有 UI 与用户工作流 | `App/`（MainWindow + ViewModels） | 仅加设置页/托盘状态展示 |
| 7 | SQLite 数据库 / 索引 / 历史 | `Core/Database` | **只增表增索引，不改现有列语义** |
| 8 | 发布版本与构建配置 | `dist/`、各 csproj | **不改** |

---

## 3. WEN Audio Platform 1.0 真实状态（实测）

### 3.1 位置与形态

```
E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\
```

- **可运行系统**（非仅文档）：8 个源码项目、22 个工程、49 个手写 `.cs`、8,121 行。
- 状态（Platform 侧 `2026-10-13.md` 记载，本轮读取）：编译 0 警告 0 错误；测试 **99/99**；E2E `TestRunner all` EXIT=0。

### 3.2 与接入直接相关的真实资产

| 资产 | 路径 | 用途 |
|---|---|---|
| 客户端 SDK | `src/WEN.Audio.SDK/PlatformClient.cs`(307 行) + `PipeTransport.cs` + `SdkOptions.cs` | **接入主入口** |
| 契约（冻结） | `src/WEN.Audio.Contracts/`（9 文件） | 类型/枚举/ID/JSON-RPC |
| 施工单 | `handoff/DeepSeek_Cleaner_Integration_SOP.md` | **Platform 侧已为本项目写好** |
| 规范 | `docs/Spec/`（7 份：api-reference / event-protocol / task-protocol / data-model / error-codes / schema / state-machines） | 冻结协议 |

### 3.3 传输与身份（实测自 SDK/Contracts）

| 项 | 值 |
|---|---|
| 传输 | Named Pipe + JSON-RPC 2.0（单行 JSON + `\n`，上限 16 MiB） |
| 管道名 | `WEN.Audio.Platform.v1`（`SdkOptions.PipeName` 默认值） |
| Host 单实例 Mutex | `Local\WEN.Audio.Platform.Host` |
| AssetId | UUIDv7，`Guid.CreateVersion7().ToString("D")`，前缀 `asset:` |
| ContentId | `sha256:<64位小写hex>` |
| 客户端协议版本 | `1.0` |
| 应用种类 | `ApplicationKind.SoundCleaner`（枚举值 0） |
| 序列化 | camelCase、枚举 PascalCase 字符串、null 省略、ISO-8601 |

### 3.4 SDK 能力清单（`PlatformClient` 公开方法，实测）

**平台**：`ConnectAsync` / `GetPlatformInfoAsync` / `CheckCompatibilityAsync` / `GetApplicationCapabilitiesAsync`
**资产**：`CreateAssetAsync` / `GetAssetAsync` / `ResolveAssetAsync` / `SearchAssetsAsync` / `GetAssetRelationshipsAsync` / `UpdateAssetLocationAsync` / `UpdateMetadataAsync` / `CreateAssetVersionAsync` / `PublishAssetAsync`
**任务**：`CreateTaskAsync` / `AcceptTaskAsync` / `UpdateTaskStatusAsync` / `CompleteTaskAsync` / `FailTaskAsync` / `CancelTaskAsync` / `GetTaskAsync` / `ListPendingTasksAsync`
**操作**：`ReportOperationStartedAsync` / `CompleteOperationAsync`
**事件**：`SubscribeEventsAsync(handler)` / `AcknowledgeEventAsync(sequence)`

⇒ **施工单第三节要求的 10 项接入能力，SDK 全部原生支持，无需扩展冻结协议。**

### 3.5 施工单要求的关键机制（已由 Platform 实现）

- **事件不丢**：事件溯源，`SubscribeEvents(fromSequence)` 游标补拉，至少一次投递。
- **不重**：`IdempotencyKey`，SDK 在 handler 失败时**不 ACK** ⇒ 重连重投。
- **不乱**：全局单调 `Sequence`。
- **不死循环**：`LoopGuard` 因果链签名去重（Platform 侧拦截）。
- **断线恢复**：SDK 以本地已 ACK 游标为 `fromSequence` 自动补拉。

---

## 4. 关键差异与接入点判定

### 4.1 目标框架 —— ✅ 完全兼容

| 项目 | TFM |
|---|---|
| Cleaner `Core` / `Tests` / `Benchmarks` | `net10.0` |
| Platform `Contracts` / `SDK` | `net10.0` |
| Cleaner `App` / `UiTests` | `net10.0-windows` |

⇒ **适配器项目定为 `net10.0`**，可被 Core 直接 ProjectReference，也可被 App（net10.0-windows）与 UI 测试引用。**无任何 TFM 冲突。**

### 4.2 身份模型差异（施工单第四节）

| Platform | Cleaner 实测 | 处置 |
|---|---|---|
| `AssetId`（UUIDv7） | 无；身份 = `(LibraryId, FullPath)` + `Files.Id` 自增 | **新增 `FileAssetMap` 映射表**（不改 `Files` 主键） |
| `ContentIdentity.Hash` | `Files.FileHash`（可空） | 直映射；空 = `HashStatus.Pending` |
| `LibraryRef.LibraryId` | `Libraries.Id` | 文本化引用 |
| `AssetLocation.Path` | `Files.FullPath` | 位置，非身份 |

### 4.3 数据库迁移点（实测）

`DatabaseService.Initialize()`（`Database/DatabaseService.cs:183-230`）已有成熟的增量迁移机制：
1. `DatabaseSchema.CreateSql`（全 `IF NOT EXISTS`）
2. `DatabaseSchema.ColumnAdditions`（逐列 `PRAGMA table_info` 判断后补列）
3. **仅当 `ReadSchemaVersion != Version` 时**才写 `PRAGMA user_version`

⇒ **v2 → v3 迁移只需**：在 `DatabaseSchema` 增 `CreateSql` 片段 + `Version` 改 3。机制现成，**不新增迁移框架**。

### 4.4 组合根（实测）

`App/Services/AppServices.cs`(371 行) 是全程序唯一组合根，已有 18 个服务。接入服务 `PlatformGateway` **加在这里**，符合「UI 是可替换外壳」的既有分层。

---

## 5. 基线保护措施（本任务全程遵守）

### 5.1 回退方案（无 Git 条件下的替代）

| 层 | 保护措施 |
|---|---|
| 代码 | 接入代码**全部新增文件**，放 `Core/Platform/`（新目录）+ `Core/Database/` 新文件；对现有文件的改动**仅限**：`DatabaseSchema.cs`（加 1 个 `CREATE TABLE` + 版本号 2→3）、`AppServices.cs`（加 1 个服务属性）、`DatabaseService.cs`（加映射表读写方法）。**改动点逐条记录在 Stage 5 报告**。 |
| 数据库 | **先备份再迁移**。迁移只 `CREATE TABLE IF NOT EXISTS` + `CREATE UNIQUE INDEX IF NOT EXISTS`，**纯追加**。回退 = `DROP TABLE FileAssetMap`，`Files`/`Libraries`/`Operations` 零影响。 |
| 发布包 | `dist/framework-dependent/` **不改**，保持 V1.0.0 可独立运行。 |

### 5.2 施工单「禁止」清单的落实

| 禁止项 | 落实方式 |
|---|---|
| 1. 重写 Cleaner V1 | 全部新增，不改既有逻辑 |
| 2. 重建/清空数据库 | 只 `CREATE ... IF NOT EXISTS` |
| 3. 删除/重置历史 Operations | 全程不写 `Operations` 表 |
| 4. 改 `Files` 主键 | 映射表独立，`Files.Id` 不动 |
| 5. 改变原有文件操作行为 | 事件发布为**成功后的旁路**，失败只记日志 |
| 6. 用 Platform 库替代 Cleaner 库 | Platform 只存引用，Cleaner 库仍是唯一事实源 |
| 7. 混淆 Asset ID 与 Cleaner 主键 | `FileAssetMap` 显式区分两列 |
| 8. 改变 Cleaner 产品定位 | 默认 `PlatformIntegrationEnabled = false`，不接入时行为与 V1.0.0 **完全一致** |

---

## 6. 风险登记

| 风险 | 影响 | 缓解 |
|---|---|---|
| 无 Git 基线 | 无法 `git revert` | 逐处记录改动点；接入代码以新增文件为主；数据库只加表 |
| 真实库迁移 | 537,953 行数据 | 先备份；纯追加 DDL；回滚 = 删表；**先副本验证再上正式库** |
| 双写放大扫描耗时 | 30 万行扫描性能 | 有界队列 + 后台消费者（施工单 W2）；Stage 5 性能回归门禁 |
| 本机硬件不稳（蓝屏史） | 大规模 IO 测试不可靠 | 不做大规模 IO 压测，用中量级可复现基准并如实记录 |
| 跨仓库 ProjectReference | 路径耦合 | 见 Stage 1 决策记录 |

---

## 7. 本阶段结论

1. **Cleaner 现状与 `MEMORY.md` 记载一致**，V1.0.0 基线完好、可独立运行。
2. **无 Git**：回退能力依赖文件级备份与「只增不改」的施工纪律，已如实登记。
3. **Platform 1.0 规范完整、SDK 齐备**，施工单第三节 10 项要求**全部有原生支持**，**无需扩展冻结协议**。
4. **TFM 完全兼容**，适配器定为 `net10.0`，无跨框架适配成本。
5. **接入方式为纯增量**：新增 `Core/Platform/` + 1 张映射表 + 组合根 1 处接线。
6. **未发现需要暂停报告的情形**（无真实数据风险、无不可逆迁移、无协议破坏、无范围扩张）。

⇒ **Stage 0 通过，进入 Stage 1。**
