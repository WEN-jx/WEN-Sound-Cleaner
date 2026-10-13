# WEN Sound Cleaner · 测试环境清理专项审计

> 类型：**只读审计 + 最小实验**（未修改任何生产代码 / 正式数据库 / 测试基础设施）
> 日期：2026-10-08
> 范围：`E:\WorkBuddy Ai\SoundCleaner` 的测试与探针为什么会在 Windows 回收站里留下大量条目
> 探针：`E:\Temp\cleanup-audit-probe\`（实验完成后已按用户规则即时彻底删除）

---

## 0. 结论速览

**回收站里 95.6% 的条目是 SQLite 的 `.db-journal`**，不是我们自己的删除代码写错了。
SQLite 默认 `journal_mode=delete`，**每一个写事务**都会创建一次 `xxx.db-journal` 并在提交时删掉它；
而本机的第三方安全软件把进程内的 `DeleteFileW` 挂钩重定向到了回收站，于是
**「每个写事务 = 回收站里多一条 `.db-journal`」**。

`RealDelete`（`FILE_FLAG_DELETE_ON_CLOSE`）**已经解决了文件层的问题**（实测文件条目 = 0），
但它的最后一步 `Directory.Delete` 仍会把**目录本身**送进回收站（每个临时目录 1 条）。

---

## 1. 直接证据

### 1.1 回收站历史积压普查（只读，191,123 条）

| 扩展名 | 条目数 | 占比 |
|---|---:|---:|
| **`.db-journal`** | **182,624** | **95.56%** |
| `<none>`（目录） | 7,821 | 4.09% |
| `.wav` | 208 | 0.11% |
| `.exe` / `.dll` / `.json` / `.png` / `.pdb` / `.txt` / `.trx` / `.db` / `.cs` … | 合计 ~470 | 0.24% |

总计 **191,123 条 / 1,888.78 MB**。按原始路径归属：

| 原始路径 | 条目数 |
|---|---:|
| `E:\Temp\WENSoundCleanerTests` | 141,345 |
| `E:\Temp\WENSoundCleanerUiTests` | 46,303 |
| `E:\WEN Sound Cleaner Data\Database` | **1,151** |
| `E:\Temp\v16-step2-run` | 781 |
| `E:\Temp\WENSoundCleanerBenchmarks` | 470 |
| `E:\Temp\merge-probe-runs` | 196 |
| `E:\Temp\codebuddy-safe-delete-bulk`（agent 运行环境自身） | 125 |
| `E:\Visualstudio\WENAudioBus`（**别的项目**，与本项目无关） | 85 |
| 其余（v16-*、aclfree-probe、VBCSCompiler、…） | < 100 各自 |

> ⚠️ 注意 `E:\WEN Sound Cleaner Data\Database` 也有 1,151 条 —— **正式产品运行同样在往回收站倒 journal**，
> 这不是测试独有的问题。本轮只记录事实，不改动。

### 1.2 最小实验 A–F（探针实测，每个实验步骤都在 `marks.txt` 里打了时间戳，再按时间段归因回收站 `$I`）

| 实验 | 做了什么 | 产生的回收站条目 |
|---|---|---|
| **A** | 普通 `File.Delete` ×2 + `Directory.Delete(recursive)` ×2（3 文件 + 2 目录） | **5 条**：3 个文件 + 2 个目录 |
| **B** | 项目真实 `RealDelete.DirectoryTree`（3 文件 + 1 子目录） | **2 条**：只有 2 个**目录**，**文件 0 条** |
| **B2** | `RealDelete` 的 `catch → File.Delete` 兜底分支（目标被别的句柄占住） | **1 条**（目录）。兜底 `File.Delete` 自己也失败 ⇒ **没有**多出文件条目 |
| **C** | 显式 `FILE_FLAG_DELETE_ON_CLOSE` ×3 + `Directory.Delete`（空目录） | **1 条**：只有那个空目录，**文件 0 条** |
| **D** | SQLite 建库 → `CREATE TABLE` → 3 次 `INSERT` → 1 次回滚 → 关连接 → `ClearPool` → `File.Delete(db)` | **7 条 = 5 × `.db-journal` + 1 × `test.db` + 1 个目录** |
| **D8** | 泄漏一个未关闭的连接，再 `RealDelete` | **2 条**（journal + 目录）；`DeleteOnClose` 抛 `IOException`，`test.db` **留在磁盘上** |
| **E1** | 混合产物（`.wav` / `.db` / `.db-journal` / `.tmp`）+ `RealDelete` | **1 条**：只有目录；4 个文件 **0 条** |
| **E2** | 同样 4 个文件 + 普通 `Directory.Delete(recursive:true)` | **5 条**：4 个文件 + 1 个目录 |
| **F1** | 复刻 `TempDatabase.Dispose()`（先试删 → 失败才 `ClearPool` → 再试删） | 第 1 遍**删不掉** `test.db`（`ClearPool` 后才删掉）⇒ 1 个目录条目 |
| **F3** | 连接从头到尾泄漏 + `ClearPool` + `RealDelete` | `test.db` **留在磁盘上**（删不掉，也没进回收站） |
| **F4** | 泄漏连接 + 普通 `Directory.Delete(recursive:true)` | `Directory.Delete` **抛 IOException**；它先把**没被锁住的** `sibling.wav` 送进了回收站 |

**实验 D 的 5 条 `.db-journal` 与 5 个写事务（1 建表 + 3 插 + 1 回滚）一一对应** —— 这是本轮最关键的定量证据。

### 1.3 微实验：到底哪些删除 API 会被挂钩

| 调用 | 回收站 `$I` 变化 |
|---|---|
| `os.unlink`（= `DeleteFileW`） | **+1** |
| `os.rmdir`（= `RemoveDirectoryW`） | **+1** |
| `os.unlink` + `os.rmdir` | **+2** |
| `os.open(..., O_TEMPORARY)`（= `FILE_FLAG_DELETE_ON_CLOSE`） | **0** ✅ |

---

## 2. 七个问题的回答（只回答事实）

**① 为什么一次测试会产生上千/上万条回收站对象？**
因为一次完整测试跑下来要执行**上万个 SQLite 写事务**（扫描入库、Hash 回写、补读、清理、撤销、合并……全部走事务批次）。
每个写事务在 `journal_mode=delete` 下都会创建并删除一次 `.db-journal`，而本机 `DeleteFileW` 被挂钩到回收站 ⇒
**事务数 ≈ 回收站条目数**。实测 5 个事务 = 5 条 `.db-journal`（实验 D），历史积压里 `.db-journal` 占 95.56%。

**② 主要来源（`.wav`/`.db`/`.db-journal`/`.db-wal`/`.db-shm`/其他）？**
`.db-journal` **绝对主导（182,624 条，95.56%）**。目录条目 7,821 条（4.09%）。
`.wav` 只有 208 条、`.db` 17 条。**没有发现任何 `.db-wal` / `.db-shm`** ——
实测 `PRAGMA journal_mode = delete`（不是 WAL），所以根本不产生 `-wal`/`-shm`。
`.db`/`.wav` 的来源是：① 测试里约 35 处直接调用的 `File.Delete(...)`（每处 1 条）；
② 树里有文件删不掉时，`Directory.Delete(recursive:true)` 会把**能删的那部分**送进回收站（实验 F4）。

**③ 为什么这些文件没有在测试场景结束时立即消失？**
**因为它们在测试运行【过程中】就已经被送进回收站了** ——
`.db-journal` 由 SQLite 在事务提交时删除，那一刻它就已经在回收站里了，跟「场景结束时的清理」没有任何关系。
生命周期粒度（每个测试 vs 每个测试类）**对这部分没有任何影响**。

**④ 当前 `RealDelete` 为什么没覆盖这些情况？**
- `.db-journal`：`RealDelete` 根本**看不见**它 —— 它由 SQLite 原生代码（`e_sqlite3.dll`）在事务结束时删除，
  走的是被挂钩的 `DeleteFileW`，从不经过我们的代码。实验 B/E1 证明：**文件层的 `DeleteOnClose` 是有效的（0 条）**。
- 目录：`RealDelete.DirectoryTree` 最后一步是 `Directory.Delete(path, recursive: true)`，
  而 `RemoveDirectoryW` 同样被挂钩 ⇒ **每个临时目录固定留 1 条**（实验 B/C/E1 都只剩目录条目）。
- 兜底分支：`DeleteFile` 的 `catch → File.Delete` 在实验 B2 里**自己也失败了**，没有产生条目；
  所以它不是主因，但**理论上仍可能**在「`ReadWrite` 打不开、但 DELETE 权限有」的文件上产生条目（未观测到）。

**⑤ 能否让 Fixture 做到「临时目录 = 0 残留」？**
- **文件层：已经做到了。** 实验 B/E1 里 `RealDelete` 处理 3–4 个文件的树，**文件条目 = 0**。
- **目录层：做不到（用现在的方法）。** 每个被删的目录固定 1 条。
- **`.db-journal` 层：做不到。** 它不经过我们的代码，**任何 Fixture 的 `Dispose` 都拦不住它**。
  ⇒ 「临时目录 = 0 残留」在当前删除方式下**不可能**，除非改变 SQLite 的 journal 模式。

**⑥ 若第三方继续 Hook，是否存在不经过普通 Delete API 且不影响正式产品的测试清理方案？**
**存在，且已实测有效**：`FILE_FLAG_DELETE_ON_CLOSE`（实验 C：0 条；微实验：0 条）。
- 文件：`FileStream(..., FileOptions.DeleteOnClose)` —— 项目里的 `RealDelete` 已经在用。
- **目录：必须自己 P/Invoke** `CreateFileW` + `FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_DELETE_ON_CLOSE`
  （`FileStream` 打不开目录）。本轮探针已经用它成功彻底删掉了 13 个回收站目录条目，**0 失败**。
- 但**这两条都救不了 `.db-journal`** —— 那是 SQLite 内部行为，只能靠改 journal 模式。

**⑦ 最小可靠修复方案是什么？**
见 §5「推荐修复方案」。

---

## 3. 逐项调查（对应用户 §一、§二、§三）

### §一 为什么测试文件会进入回收站 —— 逐条排查结果

| 调查对象 | 结论 |
|---|---|
| **Fixtures** | 全部实现 `IDisposable`（`ScanFixture` / `Stage9Fixture` / `MergeFixture` / `CleanupFixture` / `RestoreFixture` / `FileMoveFixture` / `TempDatabase` / `TempDirectory` / `TempDataRoot` / `DuplicateFixture` / `Stage9UiFixture` / `RelationshipFixture`）。**没有发现未释放的 Fixture**：`FileQueryServiceTests.CreateFixtureAsync` 返回 Fixture，调用方都是 `using var`；`ScanCheckpointTests` 用字段 + `Dispose()`。 |
| **`[TearDown]` / `OneTimeTearDown`** | **不存在**（项目用 xUnit，不是 NUnit）。 |
| **`IDisposable`** | 有，见上。 |
| **`IAsyncLifetime`** | **全项目 0 处**。所以不存在「异步清理没跑完就结束」的问题。 |
| **`IClassFixture` / `ICollectionFixture`** | **全项目 0 处** —— Fixture 是**每个测试方法**用 `using var` 现建现销的，粒度已经比「测试类级」更细。 |
| **`File.Delete` / `Directory.Delete`（测试代码里直接调用）** | 约 **35 处**（`LocalScanTests` 10、`AudioScanServiceTests` 5、`RestoreServiceTests` 5、`DuplicateDetectionTests` 4、`CleanupServiceTests` 3、`FileQueryServiceTests` 3、`FileMoveServiceTests` 1、`EndToEndScanTests` 1、`DuplicateGroupStage6Tests` 1、`AudioHashServiceTests` 1、`UiTests/RecycleBinRestoreRuntimeTests` 1、`Stage9Tests` 1）。**每处 1 条回收站条目**，合计约占 0.3%。这些是**故意的**（造「文件消失」场景），不是清理动作。 |
| **SQLite 连接释放** | `TempDatabase.Dispose()` 有正确的两步（先试删 → 失败才 `ClearPool` → 再试删）。实验 F1 证明第 1 遍**必然失败**（池里还握着 `test.db`），第 2 遍才成功。**这条路径是对的。** |
| **journal / WAL** | `src/` 下**没有任何 `PRAGMA journal_mode`**。实测默认 `journal_mode = delete`、`synchronous = 2`。**不产生 `-wal` / `-shm`。** |
| **`RealDelete`** | 见 §1.2 实验 B/B2/E1/F3。文件层有效，目录层无效，journal 层无能为力。 |
| **临时目录生命周期** | `TempDirectory.Root = %TEMP%\WENSoundCleanerTests\scan-<guid>`；`TempDatabase.RootDirectory = %TEMP%\WENSoundCleanerTests\<guid>`；`TempDataRoot.Root = %TEMP%\WENSoundCleanerUiTests\ui-<guid>`。`TEMP=E:\Temp` ⇒ 全部落在 `E:\Temp\WENSoundCleaner*`，与普查结果吻合。 |

### §二 SQLite 专项（**已做最小实验确认，不是猜**）

- **`.db`**：只在被真正创建/写入时出现。`File.Delete(db)` **会进回收站**（实验 D：1 条）。
- **`.db-journal` 何时产生**：**每个写事务开始时创建**。实测：
  - 事务外（`conn.Open()` + 只读 PRAGMA）→ 无 journal；
  - `CREATE TABLE` 提交后 → 目录里已无 journal（说明它已在提交时被删除，同时**回收站 +1**）；
  - **未提交的事务内部** → 目录里能看到 `test.db-journal`（实验 D 的 `D3b` 快照：`files=2 → test.db + test.db-journal`）。
- **`.db-journal` 何时删除**：提交或回滚时，由 **SQLite 原生代码**删除（不经过 `DatabaseService`）。
  实验 D 的 5 个写事务 ⇒ 回收站 5 条 `.db-journal`，一一对应。
- **`.db-wal` / `.db-shm`**：**不存在**（`journal_mode=delete`）。
- **连接是否完全 Dispose**：`using` 用法正确；但 **`Microsoft.Data.Sqlite` 默认开启连接池**，
  「Dispose」只是把连接还给池，物理句柄仍在 ⇒ 实验 F1/F3/F4 证明**在 `ClearPool` 之前文件删不掉**。
- **事务是否结束**：未结束的事务**不会**在磁盘留下悬挂的 `.db-journal`（回滚/提交都会删），
  但**已提交的每一个事务都已经往回收站贡献过一条**。
- **是否仍有句柄**：是。池化连接持有 `test.db` 句柄（无 `FILE_SHARE_DELETE`）⇒
  `DeleteOnClose` 抛 `IOException`（实验 D8），普通 `Directory.Delete` 抛 `IOException`（实验 F4）。
- **清理时机是否早于 SQLite 完全关闭**：`TempDatabase` 已经处理了（`ClearPool` 后重试）。
  但 `TempDirectory`（纯音频文件）没有池的问题，不需要。
- **SQLite 是否会自动删 journal**：**会，而且是问题本身** —— 它删的每一次都进了回收站。
- **是否经过第三方 Hook**：**是**。实验 D 的 `.db-journal` 条目 + 微实验的 `DeleteFileW` +1 共同证明：
  Hook 作用于 `kernel32!DeleteFileW`（进程级 IAT 重定向），SQLite 原生模块的删除调用同样被拦下。

### §三 能否做到「场景级生命周期」

**能做，但没有意义 —— 已用事实排除。**

- 现在的粒度已经是**每个测试方法**（`using var`），比「测试类级」更细。
- 主要来源（`.db-journal`）在**测试运行中**由 SQLite 产生，**与 Fixture 何时清理完全无关**。
- 把粒度改成「Test A 完成即清理再跑 Test B」**一条都不会减少**。
- 而且 `Directory.Delete` 的目录条目是「每个临时目录 1 条」，粒度变细只会让**临时目录更多**，
  反而可能让目录条目**变多**。

⇒ **不建议为这个目标改造测试框架。**

---

## 4. `clean-recycle-test-artifacts.py` 必要性复核（用户 §七）

| 问题 | 事实 |
|---|---|
| 是否真的有必要？ | **有，但只对「历史积压」有意义。** 现存 191,123 条 / 1.88 GB，只有它能安全回收（逐条解析 `$I` 内嵌原始路径 + 二次校验 + 默认 dry-run + 绝不清空整个回收站）。 |
| 是否应进入正式项目？ | **建议保留在 `.workbuddy-ai/tools/`，但明确定位为「一次性积压回收工具」**，不要接进任何例行流程、不要加进 CI、不要写成 hook。 |
| 会不会变成「为了清垃圾而不断新增脚本」？ | **本轮没有新增任何清理脚本。** 探针只是**审计工具**，实验结束已整个删除。 |
| 如果采纳 §5 的修复 | **每次测试的残留会从 ~1.2 万条降到接近 0**，届时这个脚本就只剩「回收历史积压」这一个用途，用完即可归档，**不需要长期维护**。 |

---

## 5. 推荐修复方案（**本轮只提方案，不施工**）

### 方案 B（推荐）—— 两处最小改造，目标「单次测试回收站残留 ≈ 0」

**B-1（消灭 95.6%）：让测试数据库不产生 journal 文件。**

- 在 `DatabaseService` 上加一个**可选**的 journal 模式（生产默认仍是 `delete`，**行为零变化**），
  测试的 `TempDatabase` / `TempDataRoot` 传 `MEMORY`（或 `OFF`）。
- ⚠️ **必须在 `OpenConnection()` 里对每个连接设置**：`journal_mode` 除了 WAL 之外**不是持久化的**，
  在 Fixture 里跑一次 `PRAGMA` 没有用（连接池会给出新的物理连接）。
- 代价：测试数据库失去崩溃回滚能力 —— 测试库本来就是一次性的，可接受。
- 预期效果：`.db-journal` 条目 **182,624 → 0**。

**B-2（消灭剩下 4.1%）：让 `RealDelete` 连目录也走 `DeleteOnClose`。**

- 现在最后一步 `Directory.Delete(path, recursive: true)` ⇒ 每个目录 1 条。
- 改成**自底向上**逐个目录用 P/Invoke
  `CreateFileW(dir, DELETE, FILE_SHARE_*, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_DELETE_ON_CLOSE)`
  + `CloseHandle`。**本轮探针实测：13 个回收站目录条目全部彻底删除，0 失败。**
- 纯测试基础设施改动，**不碰生产代码路径**。

### 方案 A（零风险兜底）

什么都不改，接受每次完整测试约 **1.2 万条 / 约 200 MB** 的回收站增长，
定期用一次性工具回收（就是 `clean-recycle-test-artifacts.py`）。
优点：零代码风险。缺点：回收站持续膨胀；每次删除都要写 `$I` + 搬文件，**测试本身也变慢**。

### 方案 C（不建议）

把测试夹具改成「场景级生命周期」+ 统一删除通道。**已被 §3 证明解决不了主因**，
且属于「大规模重构测试框架」，用户已明令禁止。

### 附带发现（不在本轮范围，仅记录）

- **正式产品同样受影响**：`E:\WEN Sound Cleaner Data\Database` 有 1,151 条回收站条目。
  如果将来要处理，思路是把生产的 `journal_mode` 改成 `TRUNCATE`（journal 文件复用、不再每次删除），
  但这是**行为/性能改动**，必须单独评估，本轮不动。
- `dotnet build` 覆盖输出文件时（`CleanupAuditProbe.dll/.exe/.pdb`、`apphost.exe`）也会产生回收站条目 ——
  属构建产物，与本项目测试清理机制无关。

---

## 6. 本轮清理记录

| 项目 | 数量 | 状态 |
|---|---:|---|
| 实验 A–F 产生的回收站条目（按 `$I` 内嵌原始路径逐条校验属于探针根目录） | 47 对 = 94 个文件 | **已彻底删除，验证剩余 0** |
| 实验工作目录 `E:\Temp\cleanup-audit-probe\work`、`microtest` | — | 已删除 |
| 探针工程 `E:\Temp\cleanup-audit-probe\` | — | 已整个删除 |
| 历史 191,123 条积压 | — | **未处理**（用户 §六：先解决源头） |

**未触碰**：正式数据库、`E:\WEN Sound Cleaner Data`、H: 盘真实音效库、任何非本探针的回收站条目、整个回收站从未被清空。

---

## 7. 固定结论行

```
Root cause:          SQLite journal_mode=delete 下每个写事务都会创建并删除一次 .db-journal；
                     本机第三方安全软件把进程内 DeleteFileW 挂钩重定向到回收站
                     ⇒ 事务数 ≈ 回收站条目数（历史积压中 .db-journal 占 95.56%）。
                     次要来源：Directory.Delete/RemoveDirectoryW 同样被挂钩（每个目录 1 条，4.09%）；
                     树里有文件删不掉时，能删的那部分会被送进回收站（.wav/.db）。
Main artifact sources: .db-journal 182,624 / 目录 7,821 / .wav 208 / .db 17（无 -wal / -shm）
Deletion path:       测试侧 File.Delete(~35 处直接调用)、RealDelete.DirectoryTree（文件走
                     FILE_FLAG_DELETE_ON_CLOSE=真删除，目录走 Directory.Delete=进回收站）、
                     SQLite 原生代码删 journal（进回收站）、TempDatabase/TempDataRoot.Dispose()
Deletion path(note): RealDelete 的 catch → File.Delete 兜底在实测中自己就失败了，未产生条目
SQLite behavior:     journal_mode=delete；journal 只在写事务期间存在于磁盘，提交/回滚即删除；
                     5 个写事务 = 5 条回收站 .db-journal；不产生 -wal/-shm；
                     连接池让 .db 句柄在 ClearPool 之前无法删除
RealDelete behavior: 文件层有效（0 条目）；目录层无效（每目录 1 条）；
                     对 .db-journal 完全无能为力（不经过我们的代码）
Current fixture cleanup: 所有 Fixture 都实现 IDisposable 且都被正确释放；无 IAsyncLifetime、
                     无 [TearDown]、无 IClassFixture；粒度已是每个测试方法
Recommended fix:     方案 B —— B-1 给 DatabaseService 加可选 journal 模式（生产默认 delete 不变，
                     测试用 MEMORY）消灭 95.6%；B-2 RealDelete 目录改走
                     FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_DELETE_ON_CLOSE 消灭剩余 4.1%
```

```
Production code changed: NO
Production DB changed: NO
Real audio library touched: NO
Step 3 started: NO
Recommended next action: B
```
