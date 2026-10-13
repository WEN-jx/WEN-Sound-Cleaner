# WEN Sound Cleaner · 测试清理环境修复 · 方案 B 施工前只读审计

> 类型：**只读审计 + 最小实验**。**未修改任何代码、未修改正式数据库、未清理任何历史条目、未开始 Step 3。**
> 日期：2026-10-08
> 探针：`E:\Temp\b1-audit-probe\`（实验残留已逐条彻底删除并验证，探针工程已整个删除）

---

## A. 根因确认（一句话）

本机第三方安全软件把进程内的 `DeleteFileW` / `RemoveDirectoryW` 挂钩重定向到 Windows 回收站，而 SQLite 在 `journal_mode=delete`（项目**从未设置过** journal 模式，走默认值）下**每一个写事务**都要创建一次 `.db-journal` 并在提交/回滚时删除它 —— 这次删除由 **SQLite 原生代码**发起，同样被 Hook 拦下，于是**写事务数 ≈ 回收站条目数**。

---

## B. B-1 是否建议实施

### **YES**

### 推荐：`MEMORY`（**不是** `OFF`）

实测对比（同一个探针、同一批 6 个写事务：建表 + autocommit 插入 + 回滚事务 + 提交事务 + 异常事务 + Serializable 事务）：

| 模式 | 回收站条目 | 随事务数增长 | 持久化 | 回滚正确 | 备注 |
|---|---:|---|---|---|---|
| `delete`（现状） | **6 条 `.db-journal`** | ✅ 线性 | ❌ connection-level | ✅ | 就是当前问题 |
| **`memory`** | **0 条** | ❌ | ❌ connection-level | ✅ | ⭐ **推荐** |
| `off` | **0 条** | ❌ | ❌ connection-level | ✅ | 见下方「为什么不用 OFF」 |
| `wal` | **5 条**（1 `.db-journal` + 2 `.db-shm` + 2 `.db-wal`） | ❌ **常数级** | ✅ **database-level** | ✅ | 见 §F 的零改动备选方案 |

**为什么不用 `OFF`**：`OFF` 会关闭 SQLite 的原子提交保证（崩溃/写失败时数据库可能损坏）。虽然实测「插入后回滚」在 `OFF` 下也正确，但 `MEMORY` 同样 0 条目却保留了进程内原子性 —— **没有任何理由选更弱的那个**。

### 具体位置

**关键约束（实测钉死）：`journal_mode` 是 connection-level，不是 database-level。**
- `[E1]` 同一时刻开的**第二个连接**看到的是 `delete`（不是 `memory`）；
- `[I1]` 池化重开的连接**仍是** `memory`（同一条物理连接）；
- `[J1]` **`ClearPool` 之后新建的物理连接回到 `delete`**。

⇒ **在 Fixture 里跑一次 `PRAGMA journal_mode=MEMORY` 完全无效。** 必须在**每一个打开连接的地方**执行：

| # | 位置 | 行号 |
|---|---|---|
| 1 | `DatabaseService.OpenConnection()` | `src/WENSoundCleaner.Core/Database/DatabaseService.cs:2651-2656` |
| 2 | `DatabaseService.BeginBatch()` | `DatabaseService.cs:199-203` |
| 3 | `ScanWorkspace` 构造函数（连接串由 `DatabaseService.CreateScanWorkspace` 传入） | `ScanWorkspace.cs:67-68` + `DatabaseService.cs:1427` |

（这三处用的是**同一个连接串**（唯一来源 `_connectionString`，`DatabaseService.cs:50-57`），所以统一加一个私有方法 `ApplyJournalMode(connection)` 即可。）

### 是否需要区分测试类型

### **不需要。**

实测：`memory` 下 **ROLLBACK 正确**（`[B3]` 行数回到 1）、**异常未提交正确回滚**（`[D1]`）、**Serializable / ReadUncommitted 事务都正常**（`[F1]`/`[G1]`）。全项目只有 **1 条**测试显式依赖回滚语义（见 §七），它在 `memory` 下语义不变。

⇒ 若强行做「默认 MEMORY、少数测试 DELETE」的双轨，只会引入一个 Fixture 两种模式 + 每个测试类标注的复杂度，**收益为零**。

---

## C. B-2 是否建议实施

### **YES**

### 当前实现位置

`tests/WENSoundCleaner.Tests/RealDelete.cs`
- `DirectoryTree(string path)`：第 59-79 行。遍历所有文件走 `DeleteFile`（`FILE_FLAG_DELETE_ON_CLOSE`），最后 **第 71-78 行 `Directory.Delete(path, recursive: true)`** ← **问题就在这里**：`RemoveDirectoryW` 同样被 Hook，所以**每个被删的目录固定留 1 条回收站条目**。

### 建议修改位置

只改 `RealDelete.DirectoryTree` 的**最后一步**：把 `Directory.Delete(path, recursive: true)` 换成**自底向上逐个目录**用 P/Invoke 删除。其余（先删文件再删目录的顺序、吞异常的策略）保持不变。

### Windows API 方案（已实测成功）

```csharp
CreateFileW(
    dir,
    DELETE,                                        // 0x00010000
    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,  // 0x1 | 0x2 | 0x4
    IntPtr.Zero,
    OPEN_EXISTING,                                 // 3
    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_DELETE_ON_CLOSE,  // 0x02000000 | 0x04000000
    IntPtr.Zero);
CloseHandle(handle);
```

- `FILE_FLAG_BACKUP_SEMANTICS`(0x02000000) —— **必需**：`CreateFile` 打开**目录**的唯一开关（`FileStream` 打不开目录）。
- `FILE_FLAG_DELETE_ON_CLOSE`(0x04000000) —— **必需**：关句柄即删除，**不经过 `DeleteFileW` / `RemoveDirectoryW`**，所以绕过 Hook。
- `FILE_SHARE_READ|WRITE|DELETE` —— 建议全带，避免与别的句柄冲突。
- ⚠️ 目录必须**已经为空**才能删 —— 所以必须**自底向上（深度优先，子目录先于父目录）**。

### 实测结果

- 上一轮：13 个回收站**目录**条目全部彻底删除，**0 失败**。
- 本轮：11 个新条目（含 7 个 `.db-journal` 与 4 个 `-wal`/`-shm`）全部删除成功。
- 对照实验：普通 `Directory.Delete` 产生 1 条/目录；`RemoveDirectoryW` 微实验 **+1**；`FILE_FLAG_DELETE_ON_CLOSE` **0**。

### 是否会影响生产代码

**不会。** `RealDelete.cs` 位于 `tests/`，只在测试项目里编译（UiTests 以链接方式编译它）。生产 `src/` 里**没有**任何 `RealDelete` 引用。`NoPermanentDeleteTests` 只扫 `src/` 源码，因此测试侧新增 P/Invoke 也不会触发它的禁用表。

---

## D. 是否需要同时修改测试 Fixture

### **YES**（最小必要）

| # | 文件 / 位置 | 改动 |
|---|---|---|
| 1 | `tests/WENSoundCleaner.Tests/TempDatabase.cs:41` | `new DatabaseService(DatabaseFilePath, journalMode: "MEMORY")` |
| 2 | `tests/WENSoundCleaner.Tests/DatabaseServiceTests.cs:274` | 同上（这条测试要「两个服务实例指向同一个库」） |
| 3 | `tests/WENSoundCleaner.Tests/DatabaseServiceTests.cs:289` | 同上 |
| 4 | `tests/WENSoundCleaner.Tests/RealDelete.cs`（`DirectoryTree` 收尾） | B-2 的目录删除 |

**UI 测试（可选，但要完整覆盖就必须做）**：UI 测试的 `DatabaseService` 是**生产代码 `AppServices.Create` 造的**（`AppServices.cs:274`）。要让 UI 测试也用 `MEMORY`，需要：

| # | 位置 | 改动 |
|---|---|---|
| 5 | `src/WENSoundCleaner.App/Services/AppServices.cs:262-274` | `Create(...)` 加**可选**参数 `string? journalMode = null`，透传给 `DatabaseService` |
| 6 | `tests/WENSoundCleaner.UiTests/TempDataRoot.cs` | 暴露一个常量/属性（如 `public const string JournalMode = "MEMORY";`） |
| 7 | UI 测试里 5 处 `AppServices.Create(...)` 调用点 | 加具名参数 `journalMode: TempDataRoot.JournalMode` |

第 7 项的 5 个调用点：
- `DuplicateFixture.cs:59`、`DuplicateFixture.cs:66`
- `MainWindowSmokeTests.cs:555`
- `Stage9UiTests.cs:1525-1526`
- `TrayLifecycleTests.cs:457`

**覆盖范围与收益（按回收站普查的路径分布）**：

| 范围 | 覆盖的条目占比 | 需要的改动 |
|---|---:|---|
| 只做 Core（1–4） | `E:\Temp\WENSoundCleanerTests` 141,345 / 191,123 ≈ **74%** | 4 处，其中 3 处是测试代码 |
| Core + UI（1–7） | ≈ **98%**（含 `WENSoundCleanerUiTests` 46,303） | 7 处，其中 2 处是生产代码 |

> 说明：这是**最小集合**，不涉及测试框架重构、不改任何断言、不删任何测试。

---

## E. 是否需要新增测试

### 需要，共 **3 条**（Test 3 需真实回收站，可放 UiTests 或作为手动验证）

```
Test 1（Core）：测试数据库不产生 .db-journal
  用 TempDatabase 跑一批写事务（建表 + 若干 INSERT + 一次 ROLLBACK + 一次 COMMIT），
  断言：① 数据库目录里【只有】test.db，没有 -journal / -wal / -shm；
        ② PRAGMA journal_mode 返回 memory。

Test 2（Core，最重要）：生产默认行为零变化
  new DatabaseService(临时路径)   ← 【不传】journalMode
  断言 PRAGMA journal_mode 仍然是 delete。
  这条守住「生产代码行为字节级不变」，是本方案的安全阀。

Test 3（UiTests / 手动）：RealDelete.DirectoryTree 不产生回收站条目
  在临时目录里造 3 个文件 + 2 层子目录 → RealDelete.DirectoryTree
  断言：目录已消失，且真实回收站 $I 条目增量 == 0。

（既有回归，不新增）ScanWorkspaceTests.ScanWorkspace_DisposeWithoutFlush_RollsBackPendingWrites
  必须在 journalMode=MEMORY 下仍然通过 —— 这是「事务语义仍然可信」的唯一守门测试。
```

---

## F. 是否需要修改生产代码

### **YES —— 1 处新增可选参数（默认行为字节级不变）**

### 为什么测试基础设施无法单独解决（4 条硬理由）

1. **连接串是私有的，测试唯一能控制的只有路径。** `DatabaseService` 的构造函数只接收 `string databaseFilePath`；`Mode` / `Foreign Keys` 全部写死在 `DatabaseService.cs:50-57`。测试**无法**注入任何连接参数。
2. **连接在 3 处由 `DatabaseService` 内部创建**（`OpenConnection()` 2651、`BeginBatch()` 199、`ScanWorkspace` 67）。测试**拿不到**这些连接对象，也就没有任何地方可以执行 PRAGMA。
3. **`journal_mode` 不是持久化的**（只有 WAL 是）。实测 `[E1]`/`[J1]`：在 Fixture 里设置一次，对后续新建的物理连接**完全无效**（`ClearPool` 后立刻回到 `delete`）。所以「Fixture 设一次」这条路是死的。
4. **Microsoft.Data.Sqlite 的连接串没有 journal 模式关键字**（只支持 `Data Source` / `Mode` / `Cache` / `Password` / `Foreign Keys` / `Recursive Triggers` / `Default Timeout` / `Pooling` / `Default Isolation Level`）。即使能改连接串也没用。

⇒ 唯一的注入点就是 `DatabaseService` 自己。改动形式：

```
DatabaseService(string databaseFilePath, string? journalMode = null)
   · journalMode == null  ⇒ 【一行 PRAGMA 都不执行】⇒ 与今天完全相同
   · 私有方法 ApplyJournalMode(connection) 在 3 个 Open 点各调一次
```

**风险面**：默认 `null` ⇒ 生产（`AppServices.CreateDefault` / `AppServices.Create` 不传参）**不会执行任何额外语句**，连接串、连接数、事务行为、SQL 全部不变。

### 零生产代码改动的备选方案（B-1″）

如果决定「绝对不动生产代码」，可以改用 **WAL**：

- **WAL 是唯一持久化（database-level）的 journal 模式** —— 实测 `[E1]` 第二个连接、`[J1]` `ClearPool` 后新建连接**都还是 `wal`**。
- 做法：由 `TempDatabase` / `TempDataRoot` 在创建库之后、交给 `DatabaseService` 之前，用一个临时连接执行 `PRAGMA journal_mode=WAL;`，模式会写进数据库文件头，之后**所有**连接自动生效。
- 效果：`.db-journal` 彻底消失；改为**每个测试库固定 3–5 条**（`-wal` / `-shm` 在最后一个连接关闭时被删除），**与事务数无关**。
- 代价：
  - 并发语义改变（WAL 下读不阻塞写）。已确认全项目**没有任何测试**断言 `SQLITE_BUSY` / `database is locked`，所以不会让测试变红；
  - 每个测试库仍留 3–5 条（831 条测试 ≈ 3,000–4,000 条，而不是今天的 ~12,600 条）；
  - Fixture 需要知道数据库文件的路径布局（`Root\Database\wensoundcleaner.db`），比 `MEMORY` 方案更耦合。

**结论：`MEMORY` + 1 处可选参数 > WAL。** 前者 0 条且语义不变；后者仍有残留且改变并发语义。

---

## G. 是否可以进入施工

### **READY**

前提：接受 §F 里那 1 处「新增可选参数、默认不执行任何 PRAGMA」的生产代码改动。

---

## 附：逐项审计回答

### §一 已确认事实的复核

上一轮结论**全部复现**，并补充了定量对照：

| 结论 | 本轮复核 |
|---|---|
| Hook 拦截 `DeleteFileW` | ✅ 微实验：`os.unlink` → 回收站 +1 |
| Hook 拦截 `RemoveDirectoryW` | ✅ 微实验：`os.rmdir` → +1；`Directory.Delete(recursive)` → 每目录 1 条 |
| `FILE_FLAG_DELETE_ON_CLOSE` 绕过 Hook | ✅ 微实验：**0** |
| SQLite 用 `journal_mode=delete` | ✅ 探针 `[A1]` 实测返回 `delete`；`src/` 全库 grep **没有任何 `PRAGMA journal_mode`** |
| 每写事务 1 条 `.db-journal` | ✅ 6 个写事务 = 6 条回收站 `.db-journal`（`delete` 模式） |
| 目录条目占比 | ✅ 本轮探针：`delete` 模式 6 条 journal、**0 条目录**（因为没删目录） |

**本轮新增的两个事实**：
- ⭐ **`PRAGMA temp_store = FILE`（`ScanWorkspace.cs:72`）没有产生任何回收站条目** —— 回收站全量深扫里 `etilqs_*` 条目 **= 0**。B-1 不存在这个盲点。
- ⭐ **`E:\Temp` 根下直接躺着的 157 条与本项目无关**（`MSBuildTemp*`、agent 的 `__PSScriptPolicyTest_*`、agent 安全删除产生的随机名目录）。

### §二 RealDelete 实际效果（复核）

| 对象 | 结论 |
|---|---|
| 普通文件 | ✅ `FILE_FLAG_DELETE_ON_CLOSE` 有效，**0 条目**（实验 B/E1：3–4 个文件的树，文件条目 0） |
| 目录 | ❌ `Directory.Delete` 仍进回收站，**每目录 1 条**（实验 B/C/E1 都只剩目录条目） |
| 非空目录（有文件删不掉时） | ⚠️ `Directory.Delete(recursive:true)` **抛 IOException**，且**先把能删的那部分送进回收站**（实验 F4：`sibling.wav` 进回收站，`test.db` 留下） |
| `.db-journal` | ❌ `RealDelete` 完全无能为力 —— 它根本不经过我们的代码 |

⇒ B-2 的合理性**成立**，且**不充分**（B-2 只解决目录那 4.09%；journal 那 95.56% 必须靠 B-1）。

### §四 RealDelete / DirectoryTree 只读检查（13 个问题）

1. **当前目录删除调用链**：`TempDatabase.TryDeleteRootDirectory()`(`TempDatabase.cs:149`) / `TempDirectory.Dispose()`(`TempDirectory.cs:101`) / `TempDataRoot.Dispose()`(`TempDataRoot.cs:65`) → `RealDelete.DirectoryTree(path)`(`RealDelete.cs:59`) → 逐文件 `DeleteFile`（`DeleteOnClose`）→ **`Directory.Delete(path, recursive: true)`**(`RealDelete.cs:73`)。
2. **哪些测试使用它**：**全部**使用 `TempDirectory` / `TempDatabase` / `TempDataRoot` 的测试（Core 654 + UI 177 里的绝大多数）。
3. **是否存在递归删除**：是 —— `Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)` + `Directory.Delete(recursive: true)`。
4. **是否需要先删文件再删目录**：需要。`DeleteOnClose` 只能删文件；目录必须为空。当前实现顺序正确（先文件后目录）。
5. **是否可能遇到空目录**：会（子目录清空后就是空目录；`EmptyFolderScan` 相关测试专门造空目录）。
6. **是否可能遇到非空目录**：会 —— 某个文件被占用时，最后一步面对的就是非空目录；实测它会抛 `IOException` 并把能删的先送进回收站。
7. **是否存在文件仍被 SQLite connection / FileStream 占用**：**是，而且是常态**。连接池里的空闲连接持有 `test.db`（实测 F1：第 1 遍 `RealDelete` **必然失败**；D8：`DeleteOnClose` 抛 `IOException: being used by another process`）。两个 Fixture 分别用 `ClearPool` / `ClearPool + 3 次重试 + Sleep(50)` 处理。
8. **HANDLE 删除目录需要哪些 flags**：`DELETE` 访问权限 + `OPEN_EXISTING` + `FILE_FLAG_BACKUP_SEMANTICS` + `FILE_FLAG_DELETE_ON_CLOSE` + `FILE_SHARE_READ|WRITE|DELETE`。
9. **`FILE_FLAG_BACKUP_SEMANTICS`**：**必需**，否则 `CreateFile` 打不开目录。
10. **`FILE_FLAG_DELETE_ON_CLOSE`**：**必需**，这是绕过 Hook 的唯一手段。
11. **`FILE_SHARE_DELETE`**：建议带上（0x4）。
12. **`FILE_SHARE_READ`**：建议带上（0x1）。
13. **`FILE_SHARE_WRITE`**：建议带上（0x2）。
⇒ **可以实现一个真正绕过当前 Hook 的「测试目录永久删除」函数** —— 本轮与上一轮各实测一轮，**0 失败**。

### §五 SQLite 连接生命周期（6 个问题）

1. **测试数据库在哪里创建**：
   - Core：`TempDatabase` 构造函数 → `%TEMP%\WENSoundCleanerTests\<guid>\test.db`（`TempDatabase.cs:22-29`）。
   - UI：`AppServices.Create(new AppPaths(TempDataRoot.Root), ...)` → `%TEMP%\WENSoundCleanerUiTests\ui-<guid>\Database\wensoundcleaner.db`（`TempDataRoot.cs:33-36` + `AppPaths.cs:38-41`）。
   - 另有 2 处直接 `new DatabaseService(db.DatabaseFilePath)`：`DatabaseServiceTests.cs:274`、`:289`。
   - `TEMP=E:\Temp` ⇒ 全部落在 `E:\Temp` 下，与普查吻合。
2. **哪个函数负责初始化 SQLite**：`DatabaseService.Initialize()`（`DatabaseService.cs:88-116`），调用点：`ScanFixture.cs:19`、`AppServices.cs:275`、各 Fixture。
3. **哪个函数负责 `PRAGMA journal_mode`**：**没有。全项目零设置。** `src/` 里 grep `journal` 只命中注释；`tests/` 里只有 `TempDatabase.cs:78` 的 `PRAGMA user_version;`（只读）和 `SchemaMigrationTests` 的 `user_version`。⇒ 走 SQLite 默认 `delete`（实测 `[A1]`）。
4. **应该放在哪里 + connection-level 还是 database-level + 连接池影响**：
   - **connection-level**（实测：`[E1]` 第二个连接 = `delete`；`[I1]` 池化重开 = `memory`；`[J1]` `ClearPool` 后新连接 = `delete`）。
   - 落点：`OpenConnection()`(2651)、`BeginBatch()`(199)、`ScanWorkspace` 构造(67) —— **三处都要**。
   - 连接池：池按连接串分池，三处同一个连接串（唯一来源），但**池里每条物理连接各自持有自己的模式**，新建的物理连接 = 默认 `delete`。
5. **`ClearPool` 现在什么时候调用 + 顺序问题**：
   - `TempDatabase.Dispose()`(133-136)：**先试删 → 失败才 `ClearPool` → 再试删**。
   - `TempDataRoot.Dispose()`(52-56)：**先 `ClearPool` → 再删（3 次重试 + `Thread.Sleep(50)`）**。
   - ⚠️ 观察：`TempDatabase` 的第一遍删除**必然失败**（实测 F1），所以它每次 Dispose 都会白跑一遍完整枚举。不是 bug，但可以顺手改成和 `TempDataRoot` 一致的「先清池再删」。
6. **是否存在测试结束时 connection 尚未释放**：**是，常态**（池化连接持有 `test.db`）。两个 Fixture 都已用 `ClearPool` 覆盖，**未发现遗漏的 Fixture**；全项目 0 处 `IAsyncLifetime`、0 处 `[TearDown]`、0 处 `IClassFixture`。

### §六 生产 DB ≠ 测试 DB

| | 生产 | 测试 |
|---|---|---|
| 根目录 | `E:\WEN Sound Cleaner Data`（`AppPaths.cs:15`） | `E:\Temp\WENSoundCleanerTests\<guid>` / `E:\Temp\WENSoundCleanerUiTests\ui-<guid>` |
| 数据库 | `...\Database\wensoundcleaner.db`（`AppPaths.cs:41`） | `...\test.db` / `...\Database\wensoundcleaner.db`（在**临时**根下） |
| 唯一创建点 | `AppServices.cs:274` | `TempDatabase.cs:41`、`DatabaseServiceTests.cs:274/289` |

- **安全网**：`TempDatabase.cs:33-39` 显式比对 `AppPaths.Default.DatabaseFile`，相等直接抛 `InvalidOperationException`。
- **PRAGMA 的作用范围**：`journal_mode` 只作用于**该连接 `DataSource` 指向的那个文件**（connection-level，实测）。测试路径与生产路径**完全不相交** ⇒ **测试的 PRAGMA 配置绝对不会影响正式数据库。**

### §七 测试是否真的需要 SQLite DELETE journal

**按类别的粗略统计（共 831 条用例：Core 654 / UI 177）**

| 类别 | 代表文件 | 是否需要真实 journal |
|---|---|---|
| 普通数据库 CRUD | `LibraryServiceTests`(15)、`FileQueryServiceTests`(20)、`DatabaseServiceTests`(17)、`DatabaseStatisticsTests`(8)、`SchemaMigrationTests`(6) | **不需要** |
| 事务（用 `BeginBatch`） | `ScaleTests.cs:281`（只断言数量） | **不需要** |
| **Rollback（显式）** | **`ScanWorkspaceTests.cs:95` `ScanWorkspace_DisposeWithoutFlush_RollsBackPendingWrites`** | **需要** ← 全项目**唯一一条** |
| 异常回滚 | `ScanWorkspaceTests.cs:39` 等（断言 `SqliteException` 约束冲突） | 不需要 |
| 并发 | **无任何测试断言 `SQLITE_BUSY` / `database is locked`** | — |
| 连接生命周期 | `TempDatabase` / `TempDataRoot` 的 `Dispose`（属 Fixture，不是用例） | 不需要 |
| 扫描 | `AudioScanServiceTests`(24)、`LocalScanTests`(14)、`ScanScopeTests`(22)、`ScanCheckpointTests`(12)、`EndToEndScanTests`(1) | 不需要 |
| Merge | `MergeServiceTests`(26)、`FolderComparisonTests`(28)、`PackagePairTests`(24) | 不需要 |
| Move | `FileMoveServiceTests`(27) | 不需要 |
| Recycle Bin | `RecycleBinParserTests`(30)、`RecycleBinLayoutTests`(11)、`CleanupServiceTests`(37) | 不需要 |
| Undo | `RestoreServiceTests`(53) | 不需要 |
| Hash / Metadata / Job / 其他 | 其余 Core 文件 | 不需要 |
| **UI（全部）** | 15 个 UI 测试文件 | 不需要 |

**结论**：
- **需要真实 journal 行为：1 条**（`ScanWorkspace_DisposeWithoutFlush_RollsBackPendingWrites`）。
- 其余 **830 条都不需要**。
- **但不需要为此做双轨**：实测 `journal_mode=memory` 下该测试所依赖的回滚语义**完全相同**（`[B3]`/`[D1]` 都正确回滚）。若强行做「默认 MEMORY、少数 DELETE」，会让 Fixture 变复杂、且**没有任何收益**。

### §八 正式 DB 的 1,151 条历史 journal（**只读，未清理，未修改**）

全量深扫回收站（191,300 条 `$I` 全部解析）结果：

| 项目 | 值 |
|---|---|
| 数量 | **1,151 条，100% 是 `wensoundcleaner.db-journal`** |
| 时间跨度 | 2026-09-29 00:54:55 → 2026-10-08 00:51:47 |
| 按月 | 2026-09：**1,103** 条；2026-10：**48** 条 |
| 大小 | 512 B ～ 964,952 B（大的是扫描/批量入库事务的 journal） |

逐条回答：

1. **是不是历史遗留**：**是历史遗留，而且仍在继续产生**（9 月底 1,103 条是当时的大规模验证留下的；10 月只有 48 条，说明之后用得少）。
2. **是否有当前正在运行的数据库连接**：**没有**。`delete` journal 只在写事务期间存在（实测 `[B1]`：事务提交后磁盘上就没有了），不存在长期持有的连接。
3. **正式程序正常运行时是否持续产生**：**是**，每写事务一条。最后一条是 **2026-10-08 00:51:47**（今天凌晨），说明那时还有程序在写正式库。
4. **是启动/扫描/测试造成的**：**不是启动，不是测试**。测试有安全网、路径完全不相交；来源是**正式程序自身的写事务**（扫描入库、Hash 回写、补读、清理、撤销……）以及手动跑的 Benchmarks。
5. **是否属于正常 SQLite delete journal 的短生命周期残留**：**是**。它本该在事务结束的瞬间被删除、磁盘空间立刻释放。
6. **为什么会被第三方 Hook 后长期留在回收站**：因为那次删除调用被 Hook 重定向到回收站 —— 于是「本该消失的临时文件」变成了「永久占空间的回收站条目」，并且**每次写事务都新增一条**。

> ⚠️ 同样的机制在**生产环境**也在持续发生（不限于测试）。本轮只记录事实，未做任何处理。

---

## 附：本轮实验与清理记录

| 项目 | 数量 | 状态 |
|---|---:|---|
| 第一轮实验（`delete`/`memory`/`off` 各 1 个库）产生的回收站条目 | 6 对 = 12 个文件 | **已彻底删除，验证剩余 0** |
| 第二轮实验（追加 `wal`）产生的回收站条目 | 11 个 `$I`（含 4 个 `-wal`/`-shm`） | **已彻底删除，验证剩余 0** |
| 其中 7 个 `$R*.db-journal` 首次删除失败（被瞬时占用，`os.open` 报 `PermissionError`） | 7 个 | **重试后全部删除成功** |
| 实验工作目录 `work/`（5 个 `test.db`）、`b1-purge-scratch/` | — | 已删除 |
| 探针工程 `E:\Temp\b1-audit-probe\` | — | **已整个删除** |
| 历史 191,123 条积压 | — | **未处理**（用户 §十 明令禁止） |
| 正式数据库 `E:\WEN Sound Cleaner Data\Database` | — | **只读扫描，一个字节都没动** |

**未触碰**：生产代码、正式数据库、H: 盘音效库、Step 2 `MOVE_FILE`、任何历史回收站条目。整个回收站从未被清空。

---

```
Production code changed: NO
Production DB changed: NO
Real audio library touched: NO
Step 3 started: NO
Test cleanup infrastructure changed: NO
History (191,123 recycle entries) touched: NO
```
