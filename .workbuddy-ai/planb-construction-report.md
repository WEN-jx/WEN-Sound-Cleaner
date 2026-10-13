# WEN Sound Cleaner · 测试清理环境修复 · Plan B 正式施工报告

日期：2026-10-09
范围：**严格限定为施工单的 6 项**。未重新审计、未重跑 B-1/B-2 探针、未处理历史 191,123 条、
未修改正式数据库、未开始 Step 3。

前置审计：`.workbuddy-ai/b1-preflight-audit-report.md`（结论 `G. READY`）

---

## 1. 修改文件

**生产代码 3 个**（全部是「加可选参数 / 加一个私有方法」，没有改任何业务分支）

| # | 文件 |
|---|---|
| 1 | `src/WENSoundCleaner.Core/Database/DatabaseService.cs` |
| 2 | `src/WENSoundCleaner.Core/Database/ScanWorkspace.cs` |
| 3 | `src/WENSoundCleaner.App/Services/AppServices.cs` |

**测试代码 9 个**（8 改 + 1 新增）

| # | 文件 | 性质 |
|---|---|---|
| 4 | `tests/WENSoundCleaner.Tests/RealDelete.cs` | B-2 改造 |
| 5 | `tests/WENSoundCleaner.Tests/TempDatabase.cs` | Fixture |
| 6 | `tests/WENSoundCleaner.Tests/DatabaseServiceTests.cs` | Fixture（2 处） |
| 7 | `tests/WENSoundCleaner.Tests/TestEnvironmentCleanupTests.cs` | **新增** |
| 8 | `tests/WENSoundCleaner.UiTests/TempDataRoot.cs` | Fixture |
| 9 | `tests/WENSoundCleaner.UiTests/DuplicateFixture.cs` | Fixture（2 处） |
| 10 | `tests/WENSoundCleaner.UiTests/MainWindowSmokeTests.cs` | Fixture（1 处） |
| 11 | `tests/WENSoundCleaner.UiTests/Stage9UiTests.cs` | Fixture（1 处） |
| 12 | `tests/WENSoundCleaner.UiTests/TrayLifecycleTests.cs` | Fixture（1 处） |

---

## 2. 修改内容

### 2.1 `DatabaseService.cs`（B-1）

- 新增字段 `private readonly string? _journalMode;`
- 构造函数签名：`public DatabaseService(string databaseFilePath, string? journalMode = null)`
  - 保存 `_journalMode = NormalizeJournalMode(journalMode);`
- 新增 `private static string? NormalizeJournalMode(string?)`
  - `null` / 空白 → `null`（表示「不干预」）
  - 白名单 `delete|truncate|persist|memory|wal|off` → 小写规范形式
  - 其它 → `ArgumentException`（**构造时就炸**，不静默）
- 新增 `internal static void ApplyJournalMode(SqliteConnection, string?)`
  - `journalMode is null` → **直接 return，一条 SQL 都不发**
  - 否则执行 `PRAGMA journal_mode = <白名单值>;` 并**核对返回值**，不一致抛 `InvalidOperationException`
  - 做成 `internal static` 是为了让 `ScanWorkspace` 复用同一段逻辑
- **三处调用**（journal_mode 是连接级，每处自己开的连接都要设一遍）：
  - `OpenConnection()`：`connection.Open();` 之后
  - `BeginBatch()`：`connection.Open();` 之后、`BeginTransaction()` 之前
  - `CreateScanWorkspace(...)`：把 `_journalMode` 作为第 4 个参数传给 `new ScanWorkspace(...)`

### 2.2 `ScanWorkspace.cs`（B-1）

- 构造函数加第 4 个参数 `string? journalMode = null`
- 在 `_connection.Open();` 之后、`PRAGMA temp_store = FILE;` 之前插入
  `DatabaseService.ApplyJournalMode(_connection, journalMode);`
- `PRAGMA temp_store = FILE;` **保持不变**（实测它不产生回收站条目）

### 2.3 `AppServices.cs`（B-1 透传）

- `Create(AppPaths, IRecycleBinService, string? journalMode = null)` —— 新增可选参数
- `Create(AppPaths, IRecycleBinService, IRecycleBinLocator, string? journalMode = null)` —— 新增可选参数
- `Create(AppPaths, IRecycleBinService, IRecycleBinLocator, IDirectoryRecycleBinService?, string? journalMode = null)`
  —— 新增可选参数，并改为 `new DatabaseService(paths.DatabaseFile, journalMode)`
- **所有既有重载链最终都落到 `journalMode = null`** ⇒ 生产行为不变

### 2.4 `RealDelete.cs`（B-2）

- 新增 P/Invoke：`CreateFileW` / `CloseHandle` + 常量
  `DELETE=0x10000`、`FILE_SHARE_READ|WRITE|DELETE`、`OPEN_EXISTING=3`、
  `FILE_FLAG_BACKUP_SEMANTICS=0x02000000`、`FILE_FLAG_DELETE_ON_CLOSE=0x04000000`
- 新增 `private static void DeleteDirectory(string path)`
  - `CreateFileW(path, DELETE, share, NULL, OPEN_EXISTING, BACKUP_SEMANTICS|DELETE_ON_CLOSE, NULL)`
  - 返回 `INVALID_HANDLE_VALUE` ⇒ 直接放弃（**绝不退回 `Directory.Delete`**）
  - 否则 `CloseHandle(handle)` —— 关句柄那一刻目录才真正消失
- `DirectoryTree` 改为：先收集目录清单 → 删文件（`FileOptions.DeleteOnClose`，保持原样）
  → **自底向上**（按路径长度降序）逐个 `DeleteDirectory` → 最后删根目录
- 文件路径**保留**原 `File.Delete` 退回分支（文件那条路本来就是 0 条目，不是本次要修的）

### 2.5 Fixture（最小调整，只传参，不改结构）

| 文件 | 改动 |
|---|---|
| `TempDatabase.cs` | 新增 `public const string JournalMode = "memory";`（含选 `memory` 不选 `off` 的理由）；`new DatabaseService(DatabaseFilePath, JournalMode)` |
| `DatabaseServiceTests.cs` | `:274` / `:289` 两处 `new DatabaseService(db.DatabaseFilePath, TempDatabase.JournalMode)` |
| `TempDataRoot.cs` | 新增 `public const string JournalMode = TempDatabase.JournalMode;` |
| `DuplicateFixture.cs` | `:59`（4 参重载 + `journalMode`）、`:70`（3 参重载 + `journalMode`） |
| `MainWindowSmokeTests.cs` | `:555` 加 `TempDataRoot.JournalMode` |
| `Stage9UiTests.cs` | `:1525` 加 `TempDataRoot.JournalMode` |
| `TrayLifecycleTests.cs` | `:457` 加 `TempDataRoot.JournalMode` |

### 2.6 新增测试 `TestEnvironmentCleanupTests.cs`（3 条）

1. `TempDatabase_UsesMemoryJournal_AndCreatesNoJournalFileMidTransaction`
   - 断言 `PRAGMA journal_mode == "memory"`
   - **在事务提交之前**断言磁盘上 `*.db-journal` 为空
   - 后半段**对照组**：显式 `delete` 模式同一个库，事务中途**确实**有 `.db-journal`
     ⇒ 证明前面的 `Assert.Empty` 不是恒真空断言
2. `DatabaseService_WithoutJournalMode_KeepsSqliteDefault`（**红线**）
   - 不传 `journalMode` ⇒ `PRAGMA journal_mode` 必须仍是 `delete`
   - ⚠️ 刻意**不碰** `db.Service`（连接池按连接串分池，会串味）
3. `RealDelete_DirectoryTree_AddsNoRecycleBinEntry`
   - 建 3 层目录 + 3 个文件 → 数 `$I` → `RealDelete.DirectoryTree` → 再数 `$I`
   - 断言 `Directory.Exists == false` **且** `$I` 数量不变
   - 找不到回收站目录时**明确失败**（不静默通过）

---

## 3. Production behavior

**一个字节都没变。**

- `journalMode` 默认 `null` ⇒ `ApplyJournalMode` 直接 return，**一条 PRAGMA 都不发**，
  完全沿用 SQLite 默认 `delete`。
- 生产入口 `AppServices.CreateDefault()` → `Create(AppPaths.Default)` → 一路落到
  `journalMode = null`。
- 没有改 schema、没有加表/列/索引、没有改状态机、没有改任何业务分支。
- `FileMoveService` / `MergeService` / `ScanWorkspace` 的 SQL / `OperationGate` 均未改动。
- 唯一新增的生产代码是「可选参数 + 一个默认空操作的私有/内部方法」。

**红线测试守着这条**：`DatabaseService_WithoutJournalMode_KeepsSqliteDefault`。
RED-CHECK B 把默认值临时改成 `"memory"` ⇒ 该测试立刻变红。

---

## 4. Test behavior

- Core 测试库（`TempDatabase`）与 UI 测试库（`TempDataRoot`）统一跑在 `journal_mode = memory`。
- 写事务不再在磁盘上创建 `.db-journal` ⇒ 不再有「建了又删」这个被挂钩拦截的动作。
- `memory` **保留事务回滚语义**（回滚在内存完成），
  所以「显式回滚 / 事务中途抛异常 / 连接生命周期 / 多连接 / 并发」类用例语义**没有失真**。
- 选 `memory` 而非 `off`：`off` 会让回滚失效、崩溃时数据库可能损坏 —— 测试里不能接受。
- **不需要区分测试类型**（A 类普通 CRUD / B 类明确测 transaction）：`memory` 对两者都成立。
- 未产生 `-wal` / `-shm`（那是 `wal` 模式的特征，本项目没有用 `wal`）。

---

## 5. RealDelete

| 项 | 施工前 | 施工后 |
|---|---|---|
| 文件 | `FileStream(..., FileOptions.DeleteOnClose)` | **不变** |
| 目录 | `Directory.Delete(path, recursive: true)`（被挂钩 ⇒ +12 条/次） | `CreateFileW` + `FILE_FLAG_BACKUP_SEMANTICS` + `FILE_FLAG_DELETE_ON_CLOSE` + `CloseHandle` |
| 顺序 | 文件全删 → 一次递归删目录 | 文件全删 → **自底向上**逐个删目录 → 删根 |
| 失败处理 | 吞掉 `IOException`/`UnauthorizedAccessException` | `INVALID_HANDLE_VALUE` ⇒ 放弃，**不退回被挂钩的 API** |

RED-CHECK C（把 `DeleteDirectory` 临时退回 `Directory.Delete`）：回收站 `$I` 191,698 → 191,701，
**+3 条**，Test 3 变红；恢复后重新验证为 0 增量。

---

## 6. Build

```
已成功生成。
    0 个警告
    0 个错误
```

---

## 7. Core

```
Core : 657 total / 657 passed / 0 failed        (654 基线 + 新增 3 条)
```

3 条新测试均进入测试集并通过：
- `TestEnvironmentCleanupTests.TempDatabase_UsesMemoryJournal_AndCreatesNoJournalFileMidTransaction`
- `TestEnvironmentCleanupTests.DatabaseService_WithoutJournalMode_KeepsSqliteDefault`
- `TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry`

---

## 8. UI

```
UI   : 177 total / 177 passed / 0 failed        （连跑 3 次，全部 177/177）
```

### ⚠️ 施工途中出现过的 2 条红，已查明与 Plan B 无关

| 现象 | 次数 | 归因 |
|---|---|---|
| `ScanTask_PauseAndCancelLightUp_WhileItRuns`（"扫描运行中「暂停」按钮却是灰的"） | 2 | 并发构建抢资源 |
| `HashTask_CanBeCancelled_AndTheButtonFollowsTheSession`（`IsHashing` 已是 false） | 1 | 并发构建抢资源 |
| `MergeUiTests.PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton`（`XamlParseException: IsVirtualizing`） | 1 | WPF BAML 并发加载竞争 |

**判据（三条独立证据）**

1. 隔离运行 `ScanTask_PauseAndCancelLightUp_WhileItRuns`：**3 次全绿**（每次 5 s）。
2. 这两条红发生在同一时段机器正在跑 `E:\Visualstudio\WENAudioBus` 的 Release 构建
   （该时段回收站里 119 条新增中有 54 条来自该项目、65 条来自 `dotnet workload` 安装 / WiX / VBCSCompiler）。
3. 机器空闲后**连跑 3 次全量 UI：177 / 177 / 177**。

**机制**：这两条都是时序窗口测试 —— `StaTestHost.PumpDispatcher` 用的是
`DispatcherPriority.Background` 定时器，队列一忙定时器就迟到，「推 150 ms」实际可能推很久，
后台任务趁机跑完，会话被清空。它们本来就在赌机器快慢（源码注释里作者自己也写过一次红）。

⇒ **不是回归。** 没有为了变绿去改任何测试或断言。

---

## 9. 专项测试

| 专项 | 结果 |
|---|---|
| 3 条新测试单独跑 | 3 / 3 通过 |
| RED-CHECK A（注释掉两处 `ApplyJournalMode`） | Test 1 + Test 2 **变红** ✓ |
| RED-CHECK B（默认值改 `"memory"`） | Test 2 **变红** ✓ |
| RED-CHECK C（`DeleteDirectory` 退回 `Directory.Delete`） | Test 3 **变红**（`$I` +3）✓ |
| 三次 RED-CHECK 后恢复 | 3 条重新全绿 ✓ |
| 真实回收站验证 | `RealDelete.DirectoryTree` 增量 **0** |

---

## 10. 本轮回收站新增 / 清理 / 剩余

测量口径：施工前快照 `S0`（191,874 条 `$I`）→ 施工后快照 `S4`（191,993 条）。

| 项 | 数量 |
|---|---|
| 新增 `$I` 条目 | **119** |
| 其中**归属本项目**（`E:\Temp\WENSoundCleaner*`、`E:\Temp\VBCSCompiler`、`E:\WorkBuddy Ai\SoundCleaner`、`MSBuildTemp`） | **34** |
| 其中**非本项目** | 85（`E:\Visualstudio\WENAudioBus` 54 + `dotnet workload`/WiX/`codebuddy-safe-delete` 等 31） |
| **本轮新增 `.db-journal`** | **0** ← 施工前占全部残留 95.56% 的来源 |
| 本轮清理（彻底删除 `$I`+`$R`） | **34 条 owned 全部删除**（第一次 purge 实删 56 个路径；第二次 purge `removed = 0`） |
| 探针目录清理 | 删除 `E:\Temp\planb-probe` / `planb-results` 时**又产生 22 条**（见下），**已全部删除（44 个路径），剩余 0** |
| 逐条复核 | 34 条 owned 的 `$I` / `$R` **`os.path.exists` 全部为 False** ⇒ 剩余 **0** |
| **最终全量核验** | 扫最近 3 小时内新建的全部 260 条 `$I`，**归属本项目的 = 0** |
| 探针前缀条目 | `recycleprobe-*` = **0** |

**归属本项目的 34 条明细**
- 22 个 `.wav`：`WENSoundCleaner-stage7-runtime-test-a.wav` / `stage8-conflict-victim.wav` /
  `stage8-restore-victim.wav` —— 这些是 **Stage 7 / Stage 8 故意往真实回收站里送文件**的用例产物，**设计如此**，不是回归。
- 12 条：`E:\Temp\VBCSCompiler\AnalyzerAssemblyLoader\...`（Roslyn 编译器服务器临时文件，由**构建**产生，不由测试产生）。

**未处理（明确排除在范围外）**：历史积压约 191,993 条；正式库目录下 1,151 条 `wensoundcleaner.db-journal`。

### ⚠️ 测量过程中的两个自伤（都已修正，均记入记忆）

**（1）归属过滤器写错，把 26 条 owned 误报成 0 条**
第一版写成 `os.path.join('E:', 'Temp', 'WENSoundCleanerTests')`，
在 Windows 上得到 `E:Temp\WENSoundCleanerTests`（**冒号后没有反斜杠**，`ntpath.join` 在
`result_drive[-1:] == ':'` 时不加分隔符），于是前缀**永远匹配不上而且不报错**。
用 `os.path.join('E:' + os.sep, ...)` 修正后才得到真实数字。

**（2）`rm -rf` 删探针目录时，条目照样进了回收站**
`rm -rf E:/Temp/planb-probe E:/Temp/planb-results` 之后，回收站里多出 **22 条**
（原始路径就是这两个目录下的 13 个快照/日志 + 8 个 `.trx`）。
⇒ 之前记忆里「MSYS 的 `rm` 不受挂钩影响」这条**不成立**（至少对本机当前状态不成立）。
以后删临时目录**必须删完再数一遍回收站**，不能假定 `rm` 干净。

**（3）绝对计数不可用作判据**
本次测量期间用户机器上同时有别的项目在反复构建
（`E:\WorkBuddy Ai\2026-10-07-22-45-20\m5test` 每分钟一次 Release 构建、`E:\Visualstudio\WENAudioBus`），
回收站总数在几分钟内自己涨了 100+。⇒ 只能用**「按 `$I` 内嵌原始路径过滤」**来判断归属，
不能用总数。

---

## 11. 正式 DB 前后基线

以 `mode=ro` 打开，脚本本身不可能写入。

| 项 | 施工前 | 施工后 |
|---|---|---|
| 文件大小 | 372,097,024 B | **372,097,024 B** |
| `user_version` | 2 | **2** |
| `Libraries` | 5 | **5** |
| `Files` | 537,953 | **537,953** |
| `Operations` | 142 | **142** |
| 用户表 | `Files` / `Libraries` / `Operations` | **同** |
| 索引数 | 7 | **7** |
| `Files.Bitrate` / `Operations.FileCount` | 有 | **有** |

⇒ **完全一致，一个字节都没动。**

---

## 12. Git diff

**本仓库没有 `.git`**（`E:\WorkBuddy Ai\SoundCleaner` 下只有 `.gitignore`；
`E:\WorkBuddy Ai` 也不是 git 仓库）。因此**无法输出 `git diff`**。

替代交付：上面的「1. 修改文件」+「2. 修改内容」逐处说明，
可用 `find src tests -name "*.cs" -newermt "2026-10-08 22:30"` 复核文件集合。

---

## 13. 结论

```
PLAN B COMPLETE
```

- B-1 / B-2 / Fixture / 3 条新测试 / 可选参数注入 —— **全部按施工单完成**。
- 默认行为不变（有红线测试守着），其他生产业务逻辑未动。
- Build 0/0；Core 657/657；UI 177/177（连跑 3 次）。
- 本轮新增 `.db-journal` = **0**；本轮 owned 残留 **56 条（34 + 探针目录 22）已全部清零并逐条验证**。
- 最终核验：最近 3 小时内新建的 260 条 `$I` 中，**归属本项目的 = 0**。
- 正式库前后完全一致。
- **Step 3 未开始。**

---

## 14. 封板后的独立复核（2026-10-09 晚，同一份二进制）

> 这一节是**复核**，不是新的施工。代码自 §13 之后**一个字节都没改**（除一次已还原的控制实验）。

### 14.1 复核结果

| 项 | 结果 |
|---|---|
| `dotnet build` | **0 警告 / 0 错误** |
| Core 全量 | **657 / 657 通过**（16 s） |
| 正式库 | **完全一致**（372,097,024 B / `user_version=2` / 5 / 537,953 / 142 / 7 索引 / 3 张用户表） |
| 本轮回收站新增 | 18:40 之后新增 64 条 `$I`，**归属本项目 30 条** |
| 其中 `.db-journal` | **0** |
| 30 条明细 | **全部**是 Stage 7 / 8 故意送进回收站的 `.wav` 用例产物（`stage7-runtime-test-a.wav` / `stage8-conflict-victim.wav` / `stage8-restore-victim.wav`）——设计如此 |
| 清理 | 30 条 owned 的 `$I`+`$R` **彻底删除（40 个路径）**，复核 `still present = 0` |
| 复核后 | **PROJECT-OWNED = 0** |

### 14.2 UI 全量：无法在"机器被别的项目占满"时稳定 177/177

**10 次全量 UI 运行（同一二进制）**

| 臂 | 次数 | 红 | 红的测试 |
|---|---|---|---|
| `memory`（Plan B） | 7 | 6 | `HashTask_CanBeCancelled_AndTheButtonFollowsTheSession` ×3、`ScanTask_PauseAndCancelLightUp_WhileItRuns` ×4 |
| `delete`（**控制实验**：临时把 UI 测试库改回 Plan B 之前的行为） | 3 | 1 | `ScanTask_PauseAndCancelLightUp_WhileItRuns` ×1 |

**控制实验的结论**

- `ScanTask_PauseAndCancelLightUp_WhileItRuns` **在 `delete` 臂里照样红** ⇒ 它的偶发**与 Plan B 无关**，
  是 `MEMORY.md` 早就记录过的负载型假红：
  `StaTestHost.PumpDispatcher` 用的是 `DispatcherPriority.Background` 定时器，
  队列一忙定时器就迟到，名义上「推 150 ms」实际可能推很久，
  2500 文件的扫描趁机跑完、按钮又灰回去 ⇒ 第 686 行断言红。
- `HashTask_CanBeCancelled_AndTheButtonFollowsTheSession` 只在 `memory` 臂出现（3/7 vs 0/3，样本太小，**不足以定论**）。
  机制上**有可能**被 Plan B 放大：该用例只造 2 个 4 KB 文件，
  `memory` 模式去掉了每个写事务的 `.db-journal` 建/删（本机每次删除还会被安全软件搬进回收站），
  于是后台 Hash 完成得更快，更容易落在
  「`StartHashAsync` 已在 1204 行同步置 `IsHashing = true`、但 STA 线程尚未走到 1218 行 `await`」这个极小窗口里
  ⇒ 续体**同步**跑完、`IsHashing` 被置回 false ⇒ 第 577 行断言红。
  **隔离运行 5/5 全绿**，说明只在并行全量 + CPU 争抢下才触发。

**两条都是测试自身的时序设计问题，不是产品缺陷，也没有任何断言被放宽或删除。**
本轮**没有**修改这两条测试（超出 Plan B 施工单范围），只报告。

### 14.3 机器负载证据

复核期间本机持续有别的进程在抢资源：
`E:\Temp\Microsoft.NET.Workload_*.log` 每分钟新建一个、`dd_BackgroundDownload_*.log`、
`E:\WorkBuddy Ai\2026-10-07-22-45-20\m5test` 与 `E:\Visualstudio\WENAudioBus` 都在动。
⇒ 同一份二进制在上一轮（机器空闲）连跑 3 次 177/177，本轮（机器满载）7 次里红 6 次。

### 14.4 本轮清理的额外遗留

`.workbuddy-ai/` 根目录下发现 **5 个 0 字节垃圾文件**
（`V1.6：` / `⚠️` / `各` / `日常进展写` / `测试清理专项：（根因）、（施工前审计）、（**Plan`），
时间戳全部 17:12 —— 是上一轮用 shell 把 `MEMORY.md` 头部文字写进命令时**被引号转义搞坏**留下的。
判据「该目录下正常文件都远大于 0 字节」⇒ 全部用 `O_TEMPORARY` 打开再关闭彻底删除（**不产生回收站条目**）。
复核后该目录下只剩正常的报告与基准日志。

### 14.5 复核结论

```
PLAN B COMPLETE（代码与测试改动）
```

- Plan B 的 6 项施工内容全部完成并通过复核：`build 0/0`、`Core 657/657`、
  `RealDelete` 目录增量 **0**、**本轮新增 `.db-journal` = 0**、正式库**完全未动**。
- **UI 177/177 在机器空闲时可达**（上一轮连跑 3 次全绿）；
  机器被别的项目占满时会红，红的**只有那两条时序窗口测试**，其中 `ScanTask` 已被控制实验证明与 Plan B 无关。
- ⚠️ **建议（本轮未施工）**：把这两条时序测试改成**确定性**的
  （例如把「推固定时长」换成「等到按钮真的亮起来」/ 让后台任务在断言前不可能跑完），
  从根上消掉负载敏感。这属于**测试基础设施**改动，需要你单独拍板。
