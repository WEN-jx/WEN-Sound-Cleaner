# WEN Sound Cleaner｜V1.6 Step 3 施工前审计报告

- **审计日期**：2026-10-09
- **审计性质**：**只读**。未修改任何代码、数据库 Schema、正式数据库、音效文件或测试配置；未启动 Step 3 施工。
- **审计方式**：第一部分逐文件复核；第二部分用两个只读调查代理并行遍历 `src/WENSoundCleaner.Core/` 与 `src/WENSoundCleaner.App/`，全部结论均带文件路径 + 行号 + 代码引用。
- **最终状态**：**`READY FOR STEP 3 CONSTRUCTION`（施工方案就绪，但施工后的验收被一个硬件前置条件阻塞，见 §五）**

---

# 第一部分 · 封板核对（上一阶段最终状态）

## 1.1 Build 与测试结果的可追溯记录

| 项目 | 状态 |
|---|---|
| 施工报告 | ✅ `.workbuddy-ai/ui-timing-stability-report.md`（18,216 B，含全部数据表） |
| 逐项数据（两条测试各 20 次、UI 全量 5×177、Core 657、Build 0/0、正式库前后基线、回收站归属核验） | ✅ 全部在报告 §四 / §六 内，有具体数字 |
| 原始 TRX 文件 | ⚠️ **已被清理**。当时的 `E:\Temp\final\core.trx`、`ui_1..5.trx` 已随临时目录删除。**可追溯性依赖报告内的数据表，原始文件不可再取**。 |
| 临时目录残留 | ✅ `E:\Temp\WENSoundCleaner*` 剩余条目时间戳全部为 10-02/03/04/08，**无本轮（10-09）残留** |

> **结论**：结果可追溯（报告内数据完整），但**原始 TRX 已不可复现**。若后续需要「可复核的原始证据」，应在下次跑测试时保留 TRX 到 `.workbuddy-ai/evidence/`。

## 1.2 三个改动文件的最终差异复核

| 文件 | 复核结果 |
|---|---|
| `tests/WENSoundCleaner.UiTests/StaTestHost.cs` | ✅ **与报告 §二 完全一致**。`WaitUntil(condition, description, timeout)` 两/三参重载（:130-131）委托到四参重载（:145-169），新增 `describeActualState` 诊断参数；`PumpDispatcher`（:106-123）未被改动；**20+ 个既有调用点一字未改** |
| `tests/WENSoundCleaner.UiTests/ShellUiTests.cs` | ✅ **与报告 §二 完全一致**。`TaskRunFileCount = 6000`（:50）；Hash 测试（:591-684）已改 `async Task` + 6000 文件夹具 + `await fixture.ScanAsync()`（:601）+ `WaitUntil(() => cancel.IsEnabled, …)`（:636-644）+ `Assert.True(viewModel.IsHashing, "Hash 已经跑完了，这条测试失去意义。")`（:647）；Scan 测试（:731-）已用 `TaskRunFileCount` + `WaitUntil(() => pause.IsEnabled && cancel.IsEnabled, …)`（:777-789）。两条测试的 XML 注释均写明了实测数据与两条根因 |
| `.workbuddy-ai/tools/clean-recycle-test-artifacts.py` | ✅ `find_recycle_bin()`（:71-90）已改为 `try: os.listdir(path) / except OSError: continue` 跳过不可读 SID 目录；`if not candidates: raise SystemExit` 兜底存在 |

## 1.3 临时诊断 / RED-CHECK / 实验残留扫描

```
grep -rn "RED-CHECK-TEMP|TEMP-REPRO|TEMP-DIAG|TEMP-MEASURE|TempRepro_" src tests tools
→ 无匹配
```
✅ **干净**。上一轮 RED-CHECK 期间对 `RaiseTaskSummaryStates` 的临时改动已逐字还原。

## 1.4 Hash 测试是否真的覆盖待计算文件

✅ **是**。证据链：

1. `ShellUiTests.cs:595-598` 创建 `TaskRunFileCount = 6000` 个 4KB `.wav`。
2. `ShellUiTests.cs:601` `await fixture.ScanAsync()` —— **先真扫一遍**。
3. `ScanWorkspace._insertCommand` 把 `FileHash` / 元数据写死 `NULL`（已确认）⇒ 扫描后 6000 条 `ACTIVE` 记录的 `FileHash` 全为 `NULL`。
4. `AudioHashService` 只处理 `FileHash IS NULL` 的 `ACTIVE`/`UNREADABLE` ⇒ 待算记录数 = **6000**（实测 Hash 耗时 ~0.9 秒）。
5. 若删掉 `await fixture.ScanAsync()`，待算记录 = 0，Hash 退化为一次空转的数据库往返 —— 这正是原夹具假红的根因。

## 1.5 ⚠️ 回收站清理脚本：跳过不可读 SID 的**误删**与**静默遗漏**风险

### 误删风险：**无** ✅

- 匹配判据是「`$I` 内嵌原始路径命中 `ROOTS` 前缀」（`:149-153`），**不是**「在某个目录下」。
- 删除前**再校验一次**原始路径（`:170-172`）：`if read_original_path(index_path) != original: continue`。
- 因此即使选中了别的 SID 目录，别人的条目原始路径也不会命中本项目前缀 ⇒ **不可能误删用户文件**。

### 静默遗漏风险：**存在，且是实质性问题** ⚠️

`find_recycle_bin()`（`:71-90`）有两处问题：

**问题 1 —— 「挑条目最多的可读目录」是假设，不是保证**
```python
# 优先选条目最多的那个（就是当前登录用户的）
candidates.sort(reverse=True)
return candidates[0][1]
```
注释自己写的是「（就是当前登录用户的）」—— 这是一个**启发式假设**。若某次当前用户目录的条目数恰好少于另一个可读 SID 目录（例如积压被清理后条目骤减），脚本会**扫错目录**，输出「命中 0 条 / 未命中 0 条」，**看起来像「干净」，实际漏掉了本项目条目**。这会让「回收站残留 0」这一验收结论变成**假阴性**。

**问题 2 —— 跳过不可读目录完全静默**
```python
except OSError:
    continue
```
`except OSError: continue` **既无计数也无提示**。用户无法知道「本次跳过几个目录、其中是否有属于本机的」。加上 `if not candidates: raise SystemExit` 只在**全部**不可读时才报错，**部分不可读是完全无声的**。

**最小修法（3 处，不改变「绝不误删」的安全性）**：
1. `find_recycle_bin()` 不再「挑一个」，改为**返回全部可读 SID 目录列表**；`main()` 对每个目录统一做前缀匹配（匹配靠路径前缀，天然安全，且顺带覆盖「本机条目落在非主 SID 目录」的意外情况）。
2. 报告里输出「扫描了 N 个可读 SID 目录，跳过 M 个无权限目录（列出目录名）」——**让遗漏可见**。
3. 更彻底：直接用当前用户 SID 定位（`whoami /user` 或 ctypes `GetTokenInformation`），彻底消除「挑错目录」的可能。

> **本轮未擅自修改**（施工单禁止改测试配置，且明确「不扩大修复范围」）。**列为待确认项 #6**。

## 1.6 已知遗留（不扩大本轮修复范围）

| # | 遗留 | 影响 |
|---|---|---|
| L1 | `WindowsRecycleBinRuntimeTests` 每次 UI 全量会往**真实回收站**放 1~2 个 1KB `.wav` | 有意为之（类注释明写）；由清理脚本兜底 |
| L2 | `tools/WENSoundCleaner.Benchmarks` 有 8 处 `new DatabaseService(path)` 未传 `journalMode` | 只影响手动基准，不影响生产与测试 |
| L3 | `E:\Temp\WENSoundCleanerBenchmarks` 有 75,708 个历史条目；`merge-probe-runs` 67 项未触碰 | 一次性积压，与本轮无关 |
| L4 | 两条新测试的诊断信息在**超时 30 秒后**才求值，只能看到**终态** | 已知局限，已在报告 §七 记录 |
| L5 | 回收站历史积压约 19.2 万条 | 独立专项，勿在本轮处理 |

**未发现其他实质性问题。**

---

# 第二部分 · Step 3 只读审计（10 项）

## 审计总览

| # | 审计项 | 结论 | 关键位置 |
|---|---|---|---|
| ① | 移动成功/失败/目标已存在/源被外部修改 | ✅ 四类均已处理，且有测试 | `FileMoveService.cs:197-201, 273-378, 388-423, 637-663` |
| ② | 文件系统成功但库同步失败 | ⚠️ **有返回值告知，无持久化、无补偿** | `FileMoveService.cs:446-543` |
| ③ | 局部扫描覆盖范围 | ✅ 能力存在（源父目录 + 目标父目录）；❌ **无人接线** | `ScanScope.cs:82-149`；`FileMoveService.cs:572-601` |
| ④ | `MarkMissingUnder` 误标风险 | ✅ 有「零错误才允许标记」闸门；⚠️ **保护在调用方** | `ScanWorkspace.cs:347-385`；`AudioScanService.cs:386` |
| ⑤ | 移动后保留 Hash/属性/元数据 | ✅ 全部保留（唯一例外：新记录 `CreatedTime`） | `FileMoveService.cs:502-503, 683-689`；`DatabaseService.cs:615-631` |
| ⑥ | 隐性全库扫描/Hash/聚合开销 | ✅ **无**，且**有源码级护栏测试** | `FileMoveServiceTests.cs:234-288` |
| ⑦ | `OperationGate` 防并发冲突 | ⚠️ 扫描↔移动**已防住**；但**只有 2 个 Scope、仅进程内** | `OperationGate.cs:72-114` |
| ⑧ | `MOVE_FILE` 记录与不可撤销边界 | ⚠️ 有写入点但**只有全成功才写**；无中间态、无错误字段、**不可撤销** | `OperationTypes.cs:158`；`FileMoveService.cs:526-535` |
| ⑨ | 包关系刷新与缓存失效 | ❌ **移动后刷新完全不存在** | `MainViewModel.cs:162, 696, 1008-1012` |
| ⑩ | 同名不同内容/跨库/跨卷/外部变更 | ✅ **四类全部显式拦截且有测试** | `FileMoveService.cs:164-167, 197-201, 213-220` |

## ⭐ 最重要的整体发现

> **`FileMoveService`（V1.6 Step 2 产物）已经是一个完整、经过 20 个 `[Fact]` 覆盖的移动引擎，但 `AppServices.cs:106` 建好 `Move` 之后，整个 App 层（`ViewModels/` + `*.xaml`）没有任何一处调用它。**
> `MainWindow.xaml:66` 甚至明确注释「本文件里没有永久删除、移动、重命名的入口」。

**因此 Step 3 的重心不是「实现移动」，而是「把已有引擎接上 UI，并补上三个缺口」。** 这把施工规模从「大」降到了「中」。

## ① 文件移动路径

**结论**：真正执行「移动音频文件」的只有两处 —— `FileMoveService`（主通道）与 `RestoreFileMover`（回收站撤销）。其余 `File.Move` 只动程序自己的小文件（`UiSettings.cs:117`、`JobCheckpointStore.cs:118`）。

**证据**：
- 只读计划 `BuildPlan`：`FileMoveService.cs:124-266`（12 条前置校验）
- 执行：`ExecuteAsync`/`Execute` `:273-378`；动手前重校验 `Recheck` `:388-423`
- 成功路径：`:349` `_mover.Move` → `:368` 后置条件校验 → `:377` `SyncDatabase`
- 底层搬运：`IFileMover.cs:211` **`File.Move(sourcePath, targetPath)`（两参数重载，语言层面禁止覆盖）**，见 `:107-112` 的说明
- 失败：`IFileMover.cs:213-216` 捕获异常返回 `FileMoveAttempt.FailureOf`（**不抛**）；`FileMoveService.cs:361-365` → `FileMoveResult.Failed`，**数据库一字节不写、不回滚文件**；`:368-374` 搬了但后置条件不符 → 同样 `Failed` 并提示重扫
- **目标已存在**：`BuildPlan:197-201` + `IFileMover.cs:170-174` **双重拦截** → `TargetExists`（文案 `FileMoveTypes.cs:136`「已拒绝移动（绝不覆盖）」）。**不覆盖、不改名、不跳过 —— 直接拒绝**
- **源被外部改动/删除**：`InspectSource`（`:637-663`）用 `FileInfo` 比对**大小 + 修改时间**（`SqliteTime.TruncateToMilliseconds` 对齐）；`Recheck:405` 还比对记录自身的 `FileSize/ModifiedTime` 是否被别的操作改过；缺失 → `SourceMissingOnDisk`，不一致 → `SourceChanged`。**不重算 Hash**

**风险**：移动前的一致性只校验大小+时间，**不校验内容 Hash**。若外部用同大小、同修改时间的文件替换（极罕见），会被放行。

## ② 文件系统成功但数据库同步失败

**结论**：`SyncDatabase`（`:446-543`）三步**不用事务**，逐条 `try/catch`。移动成功但写库失败 → 返回 `MovedButNotSynced`，**不反向搬回文件**、**不写成功日志**。有「告知不一致」的返回值机制，但**没有持久化、没有自动检测**。

**证据**：
- `:496-508` ① `UpsertMergedFile` 登记目标位置
- `:513-517` ② `UpdateFileStatus(source.Id, Missing)` 旧记录标 `MISSING`（**不删**）
- `:524-540` ③ `AddOperation(MoveFile)` 写日志
- 任一步异常 → `FileMoveResult.NotSynced`（`:507/517/539`）
- 不用事务的理由写在 `:429-445`：`DatabaseService.BeginBatch/EndBatch`（`DatabaseService.cs:287-333`）正常路径无条件提交，包起来得不到原子性
- 呈现：`FileMovePlan.cs:247-265` `NotSynced` 生成文案「文件系统与数据库暂时不一致，请重新扫描以校正；**本程序不会为了迁就数据库而把文件搬回去**」，并附 `SuggestedScanRoots`
- 失败时**不写 `Operations`**（测试 `FileMoveServiceTests.cs:648-649` 断言 `COUNT(*)=0`）

**风险**：
- **无补偿逻辑、无事务、无落库**（`Operations` 没有失败标记，UI 尚未接线）。
- 若调用方忽略返回值，磁盘与库的不一致会**静默存在**，直到下一次扫描。
- 步骤①成功、②失败时，旧记录会短暂保持 `ACTIVE` 而磁盘已无此文件（注释 `:440-444` 承认这点，靠扫描纠正）。

## ③ 局部扫描的覆盖范围

**结论**：局部扫描能力**存在**（`ScanScope` + `ScanRequest.ScanRoots`），移动侧也提供了「源父目录 + 目标父目录」的最小范围（`SuggestedScanRoots`），**但目前没有任何调用方把它接到扫描上**。

**证据**：
- `ScanScope.cs:82-149` `Resolve`：每个 root 必须规范化，且必须 `IsSameOrDescendantOf(libraryRoot)`（`:126`），否则**整条请求被拒**（`:128-131`）
- `IScanService.cs:30-47` `ScanRoots`；`AudioScanService.cs:197-213` 解析范围，`:222/246` **仅从 `scanRoots` 出发遍历**
- `FileMoveService.cs:572-601` `SuggestedScanRoots` 返回源、目标的**直接父目录**（同一目录去重），写进 `FileMoveResult`（`FileMovePlan.cs:167`）

**风险**：
- **只覆盖已注册 Library 内**：目标目录在 `BuildPlan:204-245` 已确认为本库内；`ScanScope.Resolve` 再次拒绝库外路径。源父目录若落在库外，`ScanScope` 会**拒绝整次扫描**而非静默
- **可能漏扫**：局部扫描的缺失标记是范围限定的 `MarkMissingUnder`，范围外的过期记录不会被清理。移动场景下问题不大（移动本身已把旧记录标 `MISSING`），但用户手动删除范围外文件仍依赖整库扫描
- **最大缺口**：`SuggestedScanRoots` 只是「建议」，Core 不自动执行。**Step 3 若不接线，移动后数据库校正就不会发生**

## ④ `MarkMissingUnder` 的误标风险

**结论**：判据**不是** `File.Exists`，而是「本次扫描临时表 `_scan_seen` 里没见过」。目录枚举失败**不会**导致该目录被单独误标 —— 因为存在**「本次扫描零错误才允许标记」**的总闸门，任一错误会取消**全部**缺失标记。

**证据**：
- `ScanWorkspace.cs:275-310` `MarkMissing`（库级）、`:347-385` `MarkMissingUnder`（局部）。判据 SQL：`Status=ACTIVE AND substr(FullPath,1,len(prefix))=prefix AND NOT EXISTS(SELECT 1 FROM _scan_seen …)`（`:362-371`）
- `_scan_seen` 由 `Walk` 中 `MarkSeen` 填充（`AudioScanService.cs:595`）
- 枚举失败：`AudioScanService.cs:677-696` 逐目录 `try/catch`，异常 `errors.Add`（`:695`）；子目录读取失败同样记错（`:709`）
- 总闸门：`AudioScanService.cs:386` `CanMarkMissing(errorCount) => errorCount == 0`；调用点 `:285-296`，有错误则跳过并给出 `DescribeMissingSkipReason`（`:389-391`）

**风险**：
- ⚠️ **保护在调用方，不在 `MarkMissingUnder` 自身**。`ScanWorkspace.cs:341-343` 明确要求「调用方必须自己保证零错误」。**若 Step 3 绕过 `AudioScanService` 直接调 `MarkMissingUnder`，误标风险立即回归**
- 反直觉后果：一个无关目录的权限错误，会让整次扫描**一条缺失都不标**（偏保守，注释 `:377-379` 承认）

## ⑤ 移动后是否保留 Hash / 属性 / 元数据

**结论**：`FileHash` **沿用源记录**；音频元数据（`Duration`/`SampleRate`/`BitDepth`/`Channels`/`Format`/`Bitrate`）**沿用源记录**；文件系统属性/时间戳靠同卷 `File.Move`（rename）**天然保留**。唯一**未继承**的是新记录的 `CreatedTime`。

**证据**：
- `FileMoveService.cs:502` `fileHash: source.FileHash`；`:503` `attributes: AttributesOf(source)`；`:683-689` `AttributesOf` 取出六个元数据列
- 写库：`DatabaseService.cs:581-663` `UpsertMergedFile`。UPDATE 分支 `:615-631`（含 `FileHash`/六列/`Status=ACTIVE`），INSERT 分支 `:642-654`。列名确认 `DatabaseSchema.cs:65-90`
- 大小/时间**沿用源记录、不重新读盘**：`FileMoveService.cs:486-488`（注释 `:448-485` 说明「刚 Move 完立刻读 LastWriteTime 会读到错值」的坑）
- 文件系统属性：`IFileMover.cs:211` 用 `File.Move`（同卷 rename），保留只读/隐藏/创建时间/修改时间；代码中**无** `File.Copy`+`Delete`，**无** `File.SetAttributes`
- `CreatedTime`：INSERT 时 `:659` `$createdTime = now`

**风险**：新记录 `CreatedTime` 是「入库时间」而非「源文件首次入库时间」——**一次搬家会丢失该文件的原始入库时间语义**。

## ⑥ 隐性性能开销

**结论**：移动路径上**没有**全库扫描 / 全库 Hash / 全表聚合。全部是索引点查，无 `SELECT … FROM Files` 无 WHERE、无 `GROUP BY`、无 `CountFilesNeedingHash`、无 `DatabaseStatistics.Refresh`、无目录树重新枚举。

**证据**：
- `BuildPlan`：`GetFileByPath`（`:170`，走 `UX_Files_LibraryId_FullPath` 唯一索引，`DatabaseService.cs:536-553`）；`FindLibraryContaining`（`:204`，只遍历 `Libraries` 小表，`:2541-2561`）；`ScanScope.Resolve`（纯内存）
- `Recheck`：`GetFileByPath`（`:390`）+ `FileInfo`（`:643`）
- `SyncDatabase`：`UpsertMergedFile`（`:496`，2 次索引点查）、`UpdateFileStatus`（`:513`，按 Id）、`AddOperation`（`:526`，单条 INSERT）
- 目录枚举仅 `File.Exists`/`Directory.Exists` 点判（`:197`、`IFileMover.cs:170`）
- ⭐ **源码级护栏**：`FileMoveServiceTests.cs:234-288` 对 `src/…/Files` 目录断言**禁止**出现 `GROUP BY` / `GetFilesByLibrary` / `GetFilesPaged` / `GetFilesUnderDirectory` / `CountFiles(` / `AudioHashService` / `Analyze()` / `AudioScanService` / `Directory.EnumerateFiles`，并反向确认用到 `UpsertMergedFile` 与 `OperationTypes.MoveFile`

**风险**：`FindLibraryContaining` 每次调用都 `GetLibraries()` 全量读 `Libraries` 表（库数量小，可忽略）。**Step 3 若在移动后串接一次 `ScanAsync`，成本取决于传入的 `ScanRoots` 是否严格等于 `SuggestedScanRoots`。**

## ⑦ `OperationGate` 并发保护

**结论**：进程内、**全局互斥**、非阻塞、不可重入的 `SemaphoreSlim(1,1)`，**不是按 Scope 分组**。全项目只有 **2 个 Scope**：`ScopeScan`、`ScopeFileMove`。

**证据**：
- 定义 `OperationGate.cs:72`；Scope 常量 `:75` `ScopeScan = "扫描"`、`:78` `ScopeFileMove = "移动文件"`
- 全局互斥：`:80` `private readonly SemaphoreSlim _semaphore = new(1, 1);` —— 所有 Scope 抢**同一把锁**，不同 Scope **不能并行**
- 非阻塞：`:103-114` `if (!_semaphore.Wait(0)) return null;`
- 调用方：`FileMoveService.cs:311-320` 拿不到即返回 `FileMoveResult.Rejected(...)`；`AudioScanService.cs:157` `using var gateLease = _gate.TryEnter(OperationGate.ScopeScan);`
- 单实例共享：`AppServices.cs:50` `Operations = new OperationGate();` → `:53` 传给 Scanner、`:106` 传给 Move

**风险**：
- ✅ **扫描 ↔ 移动已被防住**（同一实例、同一把锁），测试见 `FileMoveServiceTests.cs:789` / `:765`
- ⚠️ **缺的 Scope**：Hash、元数据补读、`MergeService`、整包删除、撤销、空文件夹清理**都不进闸门**（`OperationGate.cs:51-59` 明确承认）。类注释直接警告「**在把合并纳入闸门之前，不要让界面同时提供『移动』和『合并』两个按钮**」
- ⚠️ **不可重入**：同线程第二次 `TryEnter` 返回 null（`SemaphoreSlim(1,1)`），嵌套调用会自我拒绝
- ⚠️ **仅进程内**：**没有**文件锁 / 命名 Mutex。**多个程序实例同时运行 = 完全无保护**。无跨进程测试

## ⑧ `MOVE_FILE` 操作记录

**结论**：常量存在且**确实有生产写入点**（唯一写入点是 `FileMoveService.SyncDatabase` 第③步）；**失败绝不写**；**没有中间/进行中状态**；**不可撤销**。

**证据**：
- 常量：`OperationTypes.cs:158` `public const string MoveFile = "MOVE_FILE";`，进 `All`（`:162`），**不进** `AllRecycle`（`:177-178`）
- 唯一写入：`FileMoveService.cs:526-535`：
  ```csharp
  _database.AddOperation(new OperationModel {
      BatchId = batchId, OperationType = OperationTypes.MoveFile,
      OperatedTime = DateTime.Now, OriginalPath = plan.SourcePath,
      TargetPath = plan.TargetPath, FileStatus = FileStatuses.Active, FileSize = targetSize });
  ```
- 落库字段：`DatabaseService.cs:1537` INSERT 列 = `BatchId / OperationType / OperatedTime / OriginalPath / TargetPath / FileStatus / FileSize / FileCount / Note`。MOVE_FILE 行实际只填前 7 个，`FileCount`/`Note` 为 null。**没有错误信息列**
- 失败处理：`Rejected`/`Failed`（`:293-374`）与 `NotSynced`（`:507/517/539`）**均不调用 `AddOperation`**。只有「文件系统移动成功 + 源/目标验证成功 + 数据库同步成功」三者齐全才写日志（`:542`）
- 不可撤销：`OperationTypes.cs:152-156`「本 Step 只记录，不实现撤销」；`FileMoveService.cs:62`「绝不做撤销」；无反向移动逻辑。测试 `FileMoveServiceTests.cs:864` `Move_DoesNotAppearAmongUndoableCleanups`

**风险**：
- 生产能力已实现但**未接线**，当前用户无法触发，实际 `MOVE_FILE` 行数为 **0**
- 数据库同步失败时旧记录已 `MISSING`、新记录已 `ACTIVE`，但**少一条日志**（`:539`），且日志**无错误字段**可事后诊断

## ⑨ 包关系刷新与 ViewModel 缓存失效

**结论**：包关系**不落表**，由 `Files.FullPath` 的**直接父目录**实时 SQL 派生（无 `PackId` 列）。移动后包关系**需要重算，但当前没有任何移动后刷新逻辑**。

**证据**：
- 包定义：`SoundPackage.cs:29-45`「音效包 = 音频文件的直接父目录」「完全由 Files 表算出来，没有新增表/列」；查询 `DatabaseService.cs:914-950`：`PackagePath = substr(FullPath, 1, length(FullPath)-length(Filename)-1)`，`GROUP BY a.PackagePath`
- MainViewModel 缓存：`:162` `_fileRows`、`:696` `FileRows`（ObservableCollection）、`:256` `Libraries`、子 VM `Duplicates`/`Restore`/`Stage9`（`:183-185`）
- 现有刷新路径：扫描后 `:1008-1012`；Hash 后 `:1278-1281`；清理后 `RefreshAfterCleanupAsync` `:1775`；恢复后 `RefreshAfterRestoreAsync` `:1792`。**没有 `RefreshAfterMoveAsync`**
- `FileRows` 来自 `LoadPageAsync`（`:1559-1572`），行内含 `item.FullPath`（`:1569`）—— **不刷新就继续显示旧路径**
- 包对比 VM 缓存：`PackagePairViewModel.cs:83` `_analysis`、`:108` `_comparison`，只在 `LoadAnalysisAsync`/显式对比时刷新

**风险**（与 `.workbuddy-ai/stage-constraints.md:31` 记录一致）：
- `PackagePairViewModel` 的 `_analysis`/`_comparison` **移动后不失效** → 包列表/对比结果陈旧
- ⚠️ **`MainViewModel.StartScanAsync`（`:924-930`）不传 `ScanRoots`**（只有 `LibraryId` + `ResumeFrom`），且 `ContinueAfterScanAsync` 的 `finally`（`:1008-1012`）**无条件**跑 `Duplicates.RefreshAsync()`（全表 `GROUP BY FileHash`）⇒ **移动后的局部扫描绝不能走这条路径**
- 若 Step 3 移动后不做与清理/恢复同等的刷新：`FileRows` 显示旧 `FullPath`、库摘要状态计数错误、重复面板与包对比不更新

## ⑩ 边界场景

**结论**：四类边界**全部被显式拦截**，且大多有测试；跨卷**退化为复制+删除的路径根本不会发生**。但**跨库能力不存在**（直接拒绝，非降级）。

**证据**：
- **同名不同内容**：`FileMoveService.cs:197-201` `if (File.Exists(targetPath) || Directory.Exists(targetPath)) → TargetExists`（**不看内容、不比较 Hash**）；底层 `IFileMover.cs:170-174` 再拦一次，`:211` 用两参数 `File.Move`。测试 `FileMoveServiceTests.cs:296`
- **跨库**：`:213-220` `if (targetLibrary.Id != request.LibraryId) → TargetInDifferentLibrary`，**拒绝**。`LibraryId` **不会被更新**。测试 `:351`
- **跨卷**：`:164-167` → `CrossVolume`；`IFileMover.cs:153-157` 双保险，文案「当前版本不支持跨磁盘移动。」。**`File.Move` 从不跨卷调用**，故「复制成功但删源失败」**不可能发生**。测试 `:414`；`PathHelperTests.cs:108`
- **外部文件变更**：`:637-663` `InspectSource` 以「大小 + 修改时间（毫秒截断）」判定；执行前 `Recheck`（`:388-423`）重做一遍。测试 `:489`（删除）、`:511`（修改）
- **测试覆盖**：`tests/WENSoundCleaner.Tests/FileMoveServiceTests.cs` 共 **20 个 `[Fact]`**，覆盖上列全部 + 三种失败顺序（`:545/:579/:613`）+ 闸门（`:765/:789/:814/:827`）+ 局部扫描保 Hash（`:690`）

**风险**：
- 无「多实例并发」测试；无「移动后包列表刷新」测试；**UI 层无 `FileMove` 用例**
- 跨库移动是**硬边界**，Step 3 若要求跨库需重写校验与 `LibraryId` 更新逻辑

---

# 第三部分 · Step 3 施工方案（**不开工**）

## 3.1 已具备能力（可直接复用，**不要重写**）

| 能力 | 位置 | 说明 |
|---|---|---|
| 移动引擎（12 条前置校验 + 执行 + 重校验 + 同步） | `FileMoveService.cs` | 20 个 `[Fact]` 覆盖 |
| 绝不覆盖 | `IFileMover.cs:211` 两参数 `File.Move` + `:170-174` | 语言层 + 逻辑层双保险 |
| 绝不跨卷 / 绝不跨库 | `FileMoveService.cs:164-167, 213-220` | 显式拒绝 |
| 零错误才标记缺失 | `AudioScanService.cs:386` `CanMarkMissing` | 整库/局部共用 |
| 局部扫描 | `ScanScope.cs` + `ScanRequest.ScanRoots` | 已限定在 Library 内 |
| 移动建议扫描范围 | `FileMoveService.cs:572-601` `SuggestedScanRoots` | 源父目录 + 目标父目录 |
| 并发闸门 | `OperationGate`（`ScopeScan` / `ScopeFileMove`） | 扫描↔移动已互斥 |
| 移动后保留 Hash + 元数据 | `FileMoveService.cs:502-503` | 沿用源记录 |
| 无隐性全库开销（有护栏测试） | `FileMoveServiceTests.cs:234-288` | 源码级断言 |
| 刷新范式（清理/恢复） | `MainViewModel.cs:1775, 1792` | 可照抄 |

## 3.2 缺失能力（Step 3 真正要做的事）

| # | 缺口 | 现状 | 后果 |
|---|---|---|---|
| **G1** | **UI/ViewModel 接线** | `AppServices.cs:106` 建了 `Move`，App 层零调用 | 用户无法触发移动 |
| **G2** | **移动后局部扫描未接线** | `SuggestedScanRoots` 只是返回值 | 移动后数据库不校正 |
| **G3** | **`RefreshAfterMoveAsync` 不存在** | 无移动后刷新 | `FileRows` 显示旧路径；包对比陈旧 |
| **G4** | **`NotSynced` 不落库** | 仅靠返回值 | 调用方忽略即静默不一致 |
| **G5** | **`OperationGate` 缺 Scope** | 只有 Scan / FileMove | 若同时提供「移动」+「合并」按钮会冲突 |
| **G6** | **多实例无保护** | `SemaphoreSlim` 进程内 | 双开程序会互相破坏 |
| **G7** | **`CreatedTime` 语义丢失** | 新记录 = 入库时间 | 丢失原始入库时间 |

## 3.3 潜在风险（施工前必须知道）

- **R1 —— 局部扫描必须走 `ScanRoots` 通道**：`MainViewModel.StartScanAsync`（`:924-930`）**不传 `ScanRoots`**，且 `finally` 里**无条件**跑 `Duplicates.RefreshAsync()`（全表 `GROUP BY FileHash`）。**照抄现有 `StartScanAsync` 会让「移动一个文件」变成「全库重扫 + 全表聚合」**，直接违反审计项 ⑥ 的意图。
- **R2 —— `MarkMissingUnder` 的零错误保护在调用方**：`ScanWorkspace.cs:341-343` 要求调用方自己保证零错误。**Step 3 若图省事直接调 `ScanWorkspace.MarkMissingUnder`，会把不可访问路径下的记录整批误标 `MISSING`**（审计项 ④ 的风险回归）。
- **R3 —— `Core/` 不得出现 UI 类型**：项目铁律。移动的进度/结果呈现必须留在 App 层。
- **R4 —— 「移动」与「合并」不能同时暴露**：`OperationGate.cs:59` 的类注释明确警告，因为 `MergeService` 不在闸门内。
- **R5 —— 移动不产生回收站条目**：`File.Move` 是同卷 rename，**不经过回收站**。所以移动功能本身不增加回收站负担；但**测试夹具**会产生（走 `TempDatabase`/`TempDirectory` + 清理脚本）。
- **R6 —— 硬件不稳（见 §五）**：施工后的验收测试在持续蓝屏的机器上**不可靠**。

## 3.4 最小改动文件清单（候选，**待确认后再动**）

| 文件 | 改动性质 | 是否必需 |
|---|---|---|
| `src/WENSoundCleaner.App/ViewModels/MainViewModel.cs` | 新增移动命令 + `MoveFilesAsync` + **`RefreshAfterMoveAsync`** | ✅ 必需（G1/G3） |
| `src/WENSoundCleaner.App/MainWindow.xaml` | 新增移动入口（按钮/菜单） | ✅ 必需（G1） |
| `src/WENSoundCleaner.App/MainWindow.xaml.cs` | 事件转发（1 行）+ 弹窗 | ✅ 必需（G1） |
| `src/WENSoundCleaner.App/ViewModels/PackagePairViewModel.cs` | 移动后失效 `_analysis`/`_comparison` | ✅ 必需（G3） |
| `src/WENSoundCleaner.Core/Scanner/`（新增或扩展） | 让「移动后局部扫描」成为一条受 `CanMarkMissing` 保护的正规通道 | ⚠️ 视 G2 方案而定 |
| `src/WENSoundCleaner.Core/Files/FileMoveService.cs` | 可选：`NotSynced` 落库 | ⚠️ 待确认（G4） |
| `src/WENSoundCleaner.Core/Jobs/OperationGate.cs` | 可选：新增 Scope | ⚠️ 待确认（G5） |
| `src/WENSoundCleaner.Core/Database/OperationTypes.cs` | 可选：失败状态类型 | ⚠️ 待确认（G4） |
| `tests/WENSoundCleaner.Tests/FileMoveServiceTests.cs` | 已有 20 个 Fact，按需补 | ✅ |
| `tests/WENSoundCleaner.UiTests/`（新增） | **UI 层移动测试（当前完全缺失）** | ✅ 必需 |

> **`FileMoveService` 与 `OperationGate` 的既有测试全部保留、不放宽、不删除。**

## 3.5 每项改动的安全约束

1. **绝不覆盖**：继续依赖 `File.Move(src, dst)` 两参数重载 + `TargetExists` 双拦。**新增代码不得引入任何 `overwrite` 参数**。
2. **绝不跨卷、绝不跨库**：保持 `CrossVolume` / `TargetInDifferentLibrary` 的拒绝语义，**不降级为复制+删除**。
3. **绝不自动执行**：移动必须**用户显式触发 + 二次确认**，并展示 `FileMovePlan` 的计划内容（源/目标/数量）。
4. **先动文件、再写库**：保持 `FileMoveService` 既有顺序。**任何新代码不得反向**。
5. **局部扫描必须带 `ScanRoots`**：禁止复用 `MainViewModel.StartScanAsync` 的无参路径（R1）。
6. **`MarkMissingUnder` 只能经 `AudioScanService` 调用**（R2）；若必须新开通道，必须自带 `CanMarkMissing` 等价保护。
7. **`Core/` 零 UI 类型**（R3）。
8. **不碰正式库**：`E:\WEN Sound Cleaner Data\Database` 全程只读校验。
9. **不碰音效库**：不访问/修改 H 盘及任何真实素材目录。
10. **移动不产生回收站条目**（R5），无需新增回收站处理；但**验收时必须核验回收站新增 = 0**（移动路径）。

## 3.6 必需测试与 RED-CHECK 方案

| # | 测试 | 守什么 | RED-CHECK（撤掉修复 → 必须变红） |
|---|---|---|---|
| T1 | **移动后 `FileRows` 显示新路径**（UI） | G3 | 注释掉 `RefreshAfterMoveAsync` 里的 `LoadPageAsync(1)` → 必须红 |
| T2 | **移动后局部扫描只扫 `SuggestedScanRoots`** | R1/G2 | 把 `ScanRoots` 改成 `null` → 断言「未发生全表 `GROUP BY FileHash`」必须红 |
| T3 | **移动后包对比缓存失效** | G3 | 注释掉 `PackagePairViewModel` 的失效调用 → 必须红 |
| T4 | **`NotSynced` 时 UI 有明确提示**（若采纳 G4） | G4 | 让 `SyncDatabase` 抛异常 → 断言「界面提示不一致」必须红 |
| T5 | **移动路径不产生回收站条目** | R5 | —— （正向断言，无需 RED-CHECK） |
| T6 | **`MarkMissingUnder` 在零错误保护之外不可达** | R2 | 构造「有错误时仍标记」的调用 → 必须红 |

> RED-CHECK 必须**真的把修复临时撤掉、确认测试变红、再逐字还原**，并 `grep` 确认无临时残留。

## 3.7 正式数据库与回收站保护方案

| 对象 | 保护措施 |
|---|---|
| **正式库** `E:\WEN Sound Cleaner Data\Database` | ① 全程用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）校验；② 施工前后各一次基线：**大小 / `user_version=2` / 3 张用户表 / 7 个索引 / `Libraries=5` / `Files=537,953` / `Operations=142`**；③ 验收标准 = **结构不变 + `Operations` 不被测试写入** |
| **测试隔离** | 只用 `TempDatabase` / `TempDirectory`（构造函数有真实库路径安全网）；测试统一 `journalMode="memory"` |
| **回收站** | ① 移动路径**不产生**条目（`File.Move` = rename）；② 测试夹具条目由 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py` 清理；③ **但该脚本有静默遗漏缺陷（§1.5），施工前应先修**；④ 绝不整库清空、绝不触碰历史条目；⑤ 每轮结束**按 `$I` 内嵌原始路径**核验归属新增数 |
| **音效库** | 全程不访问、不修改 |

## 3.8 性能与失败恢复验证

**性能**：
- 复用 `FileMoveServiceTests.cs:234-288` 的**源码级护栏测试**，并**扩展到新增的 App 层移动路径**（确保没有引入 `GROUP BY` / `EnumerateFiles` / 全表聚合）。
- 用 `tools/WENSoundCleaner.Benchmarks` 的**独立手动程序**验证 30 万行规模（**注意：硬件问题未解决前不要跑**，见 §五）。

**失败恢复**（三种失败各有明确出口）：
| 失败点 | 现有行为 | 验证方式 |
|---|---|---|
| 计划阶段拒绝（`Rejected`） | 一步不走 | `FileMoveServiceTests.cs:765/:789` |
| 移动失败（`Failed`） | 库一字节不写、不回滚文件 | `:545/:579/:613` |
| 移动成功但同步失败（`NotSynced`） | 返回值告知 + 建议扫描范围 | `:648-649`（不写 Operations） |
| **施工后新增** | `NotSynced` → **UI 明确提示 + 触发局部扫描校正** | T2 / T4 |

## 3.9 建议的施工顺序（确认后执行）

```
S3-1  UI 接线（G1）           —— 只加命令 + 按钮 + 计划确认弹窗，不动 Core
S3-2  移动后刷新（G3）        —— RefreshAfterMoveAsync，照抄 RefreshAfterCleanupAsync
S3-3  移动后局部扫描（G2+R1） —— 新开一条带 ScanRoots 的正规通道，绝不复用无参 StartScanAsync
S3-4  NotSynced 落库与提示（G4）—— 待确认
S3-5  闸门与多实例（G5/G6）    —— 待确认
每步：Build 0/0 → Core 全量 → UI 全量 → RED-CHECK → 正式库基线核验 → 回收站归属核验
```

---

# 第四部分 · 仍需用户确认的事项

| # | 待确认 | 为什么必须问 |
|---|---|---|
| **C1** | **Step 3 的确切范围**：移动**单个文件**？**批量**移动？**按音效包**整理？移动到**用户指定目录**还是**库内固定子目录**？ | `FileMoveService` 的 API 形状（`FileMoveRequest`/`FileMovePlan`）决定了 UI 怎么接。范围不同，工作量差一个量级 |
| **C2** | 是否需要**跨库移动**？ | 现在是**硬拒绝**。若要支持，需重写校验 + `LibraryId` 更新逻辑（不是小改动） |
| **C3** | 是否需要**撤销（undo）**？ | 现在**明确不实现**（`FileMoveService.cs:62`「绝不做撤销」）。若要，`Operations` 表需加状态字段 + 反向移动逻辑 |
| **C4** | 是否接受 **`CreatedTime` 语义变化**（搬家后 = 入库时间）？ | 若需要「保留原始入库时间」，`UpsertMergedFile` 的 INSERT 分支要改 |
| **C5** | 是否要把 **Hash / 清理 / 合并**也纳入 `OperationGate`？ | 若不纳入，**界面就不能同时提供「移动」和「合并」两个按钮**（`OperationGate.cs:59` 警告） |
| **C6** | 是否先修 `clean-recycle-test-artifacts.py` 的**静默遗漏缺陷**（§1.5）？ | 不修则该脚本可能给出**假阴性的「残留 0」**，影响验收证据可信度。**修法已给出，3 处改动，不改变「绝不误删」安全性** |
| **C7** | **是否同意在内存问题处理前暂停大规模测试？** | 见 §五 |

---

# 第五部分 · 最终状态

## ✅ 施工方案：`READY FOR STEP 3 CONSTRUCTION`

10 项只读审计全部完成，每项都有文件路径 + 行号 + 代码引用；缺失能力、风险、最小改动清单、安全约束、测试与 RED-CHECK 方案、正式库与回收站保护方案均已给出。**核心结论：Step 3 是「接线 + 补三个缺口」，不是从零实现。**

## ⚠️ 但施工后的**验收**被一个硬件前置条件阻塞

本机正在**持续蓝屏**（三周 15+ 次；10-09 当天 4 次）。根因是**内存子系统在 DOCP/XMP 3600MHz 档位下不稳定**（详见 `.workbuddy-ai/bsod-diagnosis-report.md`）：

- WER 故障存储段横跨 **nt 内核 / Defender / USB 控制器 / 内存管理器** 四个互不相关的组件，其中一次直接被命名为 **`MEMORY_CORRUPTION_ONE_BIT`**。
- 内存为 **2×16GB DDR4-3600（厂商 Unknown，型号 `JHD3600U1616JG`）**，运行在 **3600MHz（超 DDR4 JEDEC 上限 3200）**；CPU 为 **Ryzen 7 5700X3D**（官方内存规格上限 DDR4-3200）。
- **无任何 WHEA 记录**（符合非 ECC 位翻转）；**Windows 内存诊断从未运行过**。

**建议：先做两件事再开工** ——
1. 进 BIOS **关闭 DOCP/XMP**，跑 1~2 天确认是否还蓝；
2. **跑 MemTest86**（≥4 轮）。

**理由**：Step 3 的验收依赖「Core 全量 + UI 全量」的稳定通过。在持续蓝屏的机器上，**通过次数不构成证据**（这也正是上一轮「UI 全量 10 次仅 4 次全绿」统计的置信度需要打折的原因 —— 测试侧的两条根因已被 RED-CHECK 独立验证、结论仍成立，但**该期间的次数统计不宜再作强证据**）。

**因此：**
- **代码层面**：`READY FOR STEP 3 CONSTRUCTION`
- **验收层面**：**`BLOCKED`**，解除条件 = 内存问题处理完毕（关 DOCP 不再蓝，或 MemTest86 通过）

---

## 附：本次审计的只读性声明

- 未修改任何 `src/` 或 `tests/` 文件
- 未修改数据库 Schema、未写入正式数据库
- 未访问或修改任何音效文件
- 未修改测试配置（含 `clean-recycle-test-artifacts.py` —— 缺陷已报告，**未擅自修改**）
- 未启动 Step 3 施工
- 唯一的写入是**新建本报告**与 `.workbuddy-ai/bsod-diagnosis-report.md`
