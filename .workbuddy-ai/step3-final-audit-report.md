# WEN Sound Cleaner｜Step 3 最终验收审计报告

> 审计性质：**只读**。本轮未修改任何代码、未运行任何测试、未触碰正式音效库、未写入正式数据库。
> 审计范围：V1.6 Step 3（单文件安全移动 + 移动后局部扫描）的并发安全、局部扫描边界、文件系统/数据库不一致、测试证据。
> 证据形式：**逐方法、逐调用链、逐测试名**。凡结论均给出代码位置。

---

## 一、最终结论

### **有条件通过（Conditional Pass）**

**理由**：Step 3 的四条硬安全性质——① 绝不覆盖、② 移动不丢 Hash/元数据、③ 任何异常/取消/部分结果都不误标 MISSING、④ 数据库同步失败既不谎报成功也不自动反向搬回——**全部已实现，且都有对应测试 + RED-CHECK 证明断言真的在起作用**。没有发现任何「静默数据损坏」路径。

但存在 **2 项必须在进入下一阶段前处理** 的边界问题，以及若干可留后续的观察项：

| # | 问题 | 严重度 | 处置 |
|---|---|---|---|
| R1 | **`OperationGate` 只覆盖「扫描 ↔ 移动」**；Hash / 清理 / 合并 / 补读 / 撤销**都不拿闸门**，因此可以与一次移动并发 | 中 | 进入下一阶段（扩大文件操作）前必须明确 |
| R2 | **界面层没有在「移动进行中」阻止启动 Hash / 清理 / 补读**：`CanStartHash`、`CanRunCleanup`、`CanStartScan`、`CanStartMetadataBackfill` 与各自的 `Start*Async` 守卫里**都没有 `IsMovingFile`** | 中 | 最小修复即可闭合 |
| R3 | 移动的文件**正好位于音频库根目录**时，`SuggestedScanRoots` 返回库根 ⇒ `ScanScope.IsFullLibrary = true` ⇒ 移动后的「局部扫描」**退化成整库扫描 + 全表 `ANALYZE`** | 低-中 | 留待确认是否可接受 |
| R4 | 「移动 → 局部扫描」之间的**短窗口**没有用真实并发介入直接测；只用桩件覆盖了「没跑成时怎么报告」 | 低 | 建议补一条定向测试 |
| R5 | 一次移动完成后，界面刷新会**无条件跑一次全表 `GROUP BY FileHash`**（`Duplicates.RefreshAsync`），算过包关系时再加一次全表包聚合 | 低 | 与既有扫描收尾行为一致，非损坏 |

> **一句话**：Step 3 的**数据安全**是达标的；剩下的问题集中在**「闸门覆盖面」与「界面互斥的完整性」**这两件事上，它们都不制造损坏，但会在下一阶段扩大文件操作时变成真实风险面。

---

## 二、§1 OperationGate 与并发安全

### 2.1 闸门的实现与获取点（实际代码）

| 事实 | 代码位置 | 说明 |
|---|---|---|
| 闸门 = 进程内全局 `SemaphoreSlim(1,1)`，**非阻塞**、**不可重入** | `OperationGate.TryEnter`（`src/WENSoundCleaner.Core/Jobs/OperationGate.cs:103`） | `_semaphore.Wait(0)`；拿不到返回 `null` |
| 租约释放幂等 | `OperationGateLease.Dispose`（`OperationGate.cs:143`） | `Interlocked.Exchange` 保证最多释放一次 |
| 只有两个 Scope | `OperationGate.cs:75,78` | `ScopeScan="扫描"`、`ScopeFileMove="移动文件"` |
| **取闸门的地方只有两处** | `AudioScanService.Run`（`Scanner/AudioScanService.cs:157`）、`FileMoveService.Execute`（`Files/FileMoveService.cs:311`） | `grep` 全 `src/` 只有这两个文件引用 `OperationGate` |
| **工作流自己不拿闸门** | `FileMoveWorkflow.ExecuteAsync`（`Workflows/FileMoveWorkflow.cs:90-145`） | 刻意为之：闸门不可重入（`FileMoveWorkflow.cs:36-46`） |

**移动 → 局部扫描的完整调用链：**

```
MainWindow.MoveFileButton_Click                     (MainWindow.xaml.cs:467)
  → MainViewModel.BuildMovePlanForSelectedFile      (MainViewModel.cs:831)   ← 只读
  → MainWindow.ConfirmMove                          (MainWindow.xaml.cs:530)
  → MainViewModel.RunMoveAsync                      (MainViewModel.cs:854)
      → FileMoveWorkflow.ExecuteAsync               (FileMoveWorkflow.cs:90)
          → FileMoveService.ExecuteAsync            (FileMoveService.cs:273)
              → _gate.TryEnter(ScopeFileMove)       (FileMoveService.cs:311)  ← 拿锁
              → Recheck / _mover.Move / SyncDatabase
              ← using 作用域结束 ⇒ 释放
          ← 窗口（gate 空闲）
          → _scanner.ScanAsync(ScanRoots=两个父目录) (FileMoveWorkflow.cs:126)
              → AudioScanService.Run                (AudioScanService.cs:131)
                  → _gate.TryEnter(ScopeScan)       (AudioScanService.cs:157) ← 拿锁
      → RefreshAfterMoveAsync                       (MainViewModel.cs:901)   ← finally 中
  → MainWindow.ReportMoveResult                     (MainWindow.xaml.cs:561)
```

### 2.2 回答问题 1：移动后、局部扫描前，其他操作能否介入？

**能。** `FileMoveService` 的租约在 `Execute` 返回时即释放（`FileMoveService.cs:311` 的 `using` 作用域结束），而 `FileMoveWorkflow` 要等到第 96 行拿到 `move` 结果后、第 126 行才发起扫描。这两行之间存在一个**闸门空闲窗口**。

窗口内可介入的操作分两类：
- **会抢闸门的**：另一次扫描、另一次移动（它们 `TryEnter` 会成功）。
- **根本不碰闸门的**：Hash、精确重复清理、合并、整包删除、空文件夹清理、撤销、metadata 补读（它们的构造函数里没有 `OperationGate` 参数）。

### 2.3 回答问题 2：哪些介入会导致数据库状态错误（而不只是「未能确认」）？

**逐条推演（只列「会改变状态」的路径）：**

1. **介入者 = 另一次整库/局部扫描**
   - 它拿到闸门 ⇒ 我们的局部扫描当场失败（`AudioScanService.cs:170-178`，`JobStatus.Failed`）⇒ 工作流返回 `MovedNotConfirmed`。
   - 此时数据库**已经是同步的**（移动那一步成功了：源 MISSING、目标 ACTIVE、Hash 保留）。介入的整库扫描会覆盖同样的两个目录，**结论只会更完整**，不会造成错误。
   - ⚠️ **但工作流注释里「只会更完整」这句话有一个未写明的假设**：介入的必须是一次**覆盖了这两个目录**的扫描。如果介入的是**另一个目录**的局部扫描（例如另一次移动的后续复核），我们的两个目录**不会被重新确认**，DB 停留在「已同步但未复核」——这仍不是损坏，只是「未能确认」。

2. **介入者 = 一次 Hash（不拿闸门）**
   - **这是唯一能找到的「状态被写错」路径，但它是可自愈的**：
     - Hash 的分页查询 `GetFilesNeedingHash` 只取 `FileHash IS NULL` 且状态 `ACTIVE/UNREADABLE` 的记录（`Hashing/AudioHashService.cs:94,153`）。
     - 时序：Hash 先取到「源记录（ACTIVE，Hash 为空）」→ 移动执行（源文件被搬走、源记录被标 `MISSING`）→ Hash 这才去读那个已不存在的文件 → 抛 `FileNotFoundException` → `_database.MarkFileUnreadable(source.Id)`（`AudioHashService.cs:184`）。
     - 结果：源记录被写成 **`UNREADABLE` 而不是 `MISSING`**。这是一处**瞬时状态不准**，**不是内容损坏**；下一次整库扫描会把它纠正回 `MISSING`。
   - 注意：**移动新记录不会受影响**——`UpsertMergedFile` 写入的目标记录**带着源 Hash（非空）**，Hash 的分页查询不会取到它（`FileMoveService.cs:496-503`）。

3. **介入者 = 一次精确重复清理（不拿闸门）**
   - 清理的 `ProcessOne` 会**重新按 Id 读记录**并校验 `Status == ACTIVE`（`Cleanup/CleanupService.cs:345`）、`File.Exists`（`CleanupService.cs:384`）、大小/时间一致（`CleanupService.cs:418`）。
   - 若移动已先完成：源记录是 `MISSING` ⇒ 清理 `Skipped`；或磁盘上文件已不在 ⇒ `Failed`「文件在磁盘上已经不存在」。**不会把已搬走的文件再送一次回收站**，也不会把状态改错。

4. **介入者 = 一次合并（不拿闸门）**
   - 合并走 `MergeService`，操作对象是**包目录**，且 `File.Copy(overwrite:false)` 绝不覆盖（`Merge/MergeService.cs:476`）。若与被搬文件重叠 ⇒ 复制失败 ⇒ 记为 `Failed`，且 `Verify` 不过 ⇒ **源包绝不删除**（`MergeService.cs:295-320`）。无损坏。
   - 当前 UI 中合并只能从**模态窗口** `MergeWindow` 发起，模态期间主窗口不可点「移动到…」⇒ 单一窗口下**结构上不可能并发**。

**结论**：窗口内**没有**「静默数据损坏」路径。最坏后果是（Hash 造成的）一次可自愈的状态不准，以及「未能确认」。

### 2.4 回答问题 3：同一文件被并发移动 / Hash / 清理的可能？

| 组合 | 是否可能 | 保护 |
|---|---|---|
| 移动 ↔ 移动 | **Core 层可能**，但会被闸门串行化 | 后者 `TryEnter` 失败 → `Rejected`（`FileMoveService.cs:313-320`）；即便侥幸拿到锁，`Recheck` 也会因源记录已变 `MISSING` 而拒绝（`FileMoveService.cs:398-402`）。**无并发测试**，靠机制保证 |
| 移动 ↔ Hash | **可能（真实）** | ❌ Hash 不拿闸门；❌ 界面 `CanStartHash` 未排除 `IsMovingFile`。后果见 2.3-2（可自愈） |
| 移动 ↔ 清理 | **可能（真实）** | ❌ 清理不拿闸门；❌ 界面 `CanRunCleanup` 未排除 `IsMovingFile`。但清理自身的 `Status`/`File.Exists` 重校验使其**不会**误动已搬走的文件 |
| 移动 ↔ 合并 | **当前 UI 下不可能** | 合并走模态窗口 `MergeWindow`，期间主窗口不可交互 |
| 移动 ↔ 撤销 / 整包删除 / 空文件夹清理 | 可能（都不拿闸门） | 它们操作的是回收站/目录，与单文件移动的对象不重叠时无影响 |

### 2.5 回答问题 4：并发窗口是否有充分测试？

**没有「充分」，只有「部分」。** 逐项：

| 性质 | 测试 | 评价 |
|---|---|---|
| 扫描拿不到闸门时**根本不开始** | `FileMoveServiceTests.Scan_DoesNotStart_WhileAFileOperationHoldsTheGate` | ✅ 有效 |
| 移动拿不到闸门时**被拒绝、文件不动** | `FileMoveServiceTests.Move_IsRejected_WhileAScanHoldsTheGate` | ✅ 有效 |
| 闸门跑完必释放 | `FileMoveServiceTests.Gate_IsReleasedAfterAScanCompletes` | ✅ 有效 |
| 闸门非阻塞 + 幂等释放 | `FileMoveServiceTests.Gate_IsNonBlockingAndIdempotent` | ✅ 有效 |
| 移动后局部扫描**没跑成时不许说成功** | `FileMoveWorkflowTests.Workflow_ReportsNotConfirmed_WhenTheLocalScanCouldNotStart` | ✅ 有效，但用的是**桩件返回预置的「闸门忙」结果**（`FileMoveWorkflowTests.cs:368-384`），**不是**真实并发介入 |
| **「移动 → 扫描」窗口本身** | — | ❌ **无测试**。没有任何测试在窗口内真实插入一个抢闸门的操作 |
| **Hash / 清理与移动并发** | — | ❌ **无测试** |

---

## 三、§2 局部扫描边界

### 3.1 `ScanRequest.ScanRoots` 的真实传递路径

```
FileMoveWorkflow.ExecuteAsync                          (FileMoveWorkflow.cs:126-133)
  new ScanRequest { LibraryId = plan.LibraryId,
                    ScanRoots = move.SuggestedScanRoots }
    ← move.SuggestedScanRoots 由 FileMoveService.SuggestedScanRoots 算出
      （FileMoveService.cs:572-601：取源/目标两路径的 Path.GetDirectoryName，去重）
  → AudioScanService.Run                               (AudioScanService.cs:197)
      ScanScope.Resolve(request.ScanRoots, library.RootPath)
  → ScanScope.Resolve                                  (Scanner/ScanScope.cs:82-149)
      · roots 为空/null ⇒ ForFullLibrary
      · 每个 root 必须 IsSameOrDescendantOf(libraryRoot)，否则【拒绝整条请求】
      · isFullLibrary = roots.Any(r => AreSame(r, libraryRoot))   (ScanScope.cs:146)
```

### 3.2 是否可能意外调用全库扫描入口？

- **正常路径：不会。** `ScanRoots` 非空 ⇒ `IsFullLibrary` 只在「某个 root 等于库根」时为真。
- ⚠️ **一个真实的边界：文件正好在音频库根目录时，局部扫描会变成整库扫描。**
  - `SuggestedScanRoots` 对 `H:\SFX\kick.wav` 返回 `[H:\SFX]`；若库根就是 `H:\SFX`，则 `ScanScope.Resolve` 判 `IsFullLibrary = true`。
  - 后果：① 收尾走**库级** `MarkMissing()`（此时是对的，因为确实整库扫过）；② 触发 `DatabaseStatistics.Refresh`（全表 `ANALYZE`，`AudioScanService.cs:314-317`）。
  - 这是**范围被放大**，不是误标 MISSING，但与「只扫两个父目录」的意图不符（见 R3）。
- 界面层的 `RefreshAfterMoveAsync` **没有**调用 `MainViewModel.StartScanAsync`（`MainViewModel.cs:901-911`），符合 §三.3「不得调用 `MainViewModel.StartScanAsync`」的要求。

### 3.3 是否执行全表 GROUP BY / 全库 Hash / ANALYZE？

| 项 | 局部扫描是否触发 | 证据 |
|---|---|---|
| 全库 Hash | **否** | 扫描的 `ProcessFile` 只写基础信息，从不调用 `FileHasher`；`LocalScanTests.LocalScan_DoesNotTriggerHashing` |
| metadata 补读 | **否** | `LocalScanTests.LocalScan_DoesNotTriggerMetadataBackfill` |
| `ANALYZE`（全表聚合） | **整库扫描才触发**（`if (isFullLibrary)`，`AudioScanService.cs:314`）；局部扫描**不触发** | `DatabaseStatisticsTests.LocalScan_DoesNotRefreshQueryStatistics` + RED-CHECK ① |
| ⚠️ 但**界面刷新**会跑全表 `GROUP BY` | `RefreshAfterMoveAsync` → `Duplicates.RefreshAsync()` → `LoadPageAsync(1)` → `GetDuplicateSummaryAsync()` → `GetDuplicateSummary()`（`Database/DatabaseService.cs:1216-1227` 的 `GROUP BY FileHash`） | 见 R5（不是「扫描」触发的） |

### 3.4 `MarkMissingUnder` 的实际调用条件

- 调用点唯一：`AudioScanService.MarkMissingWithin`（`AudioScanService.cs:415-425`），仅在 `isFullLibrary == false` 时（`AudioScanService.cs:287-289`）。
- **外部门槛**：`CanMarkMissing(errors.Count)` ⇒ `errorCount == 0`（`AudioScanService.cs:401`）。**零错误才标记**。
- 范围用 `substr(FullPath,1,length($prefix)) = $prefix COLLATE NOCASE`（`Database/ScanWorkspace.cs:367`），前缀来自 `PathHelper.NormalizeDirectoryPrefix`（**带尾分隔符**，不用 `LIKE`）。

### 3.5 扫描异常 / 取消 / 权限拒绝 / 部分结果时是否可能误标 MISSING？

**不会。** 逐项：

| 情形 | 行为 | 证据 |
|---|---|---|
| 目录读不到（权限/IO） | `Walk` 记一条错误继续（`AudioScanService.cs:708-711,722-725`）⇒ `errors>0` ⇒ **不做缺失标记** | `LocalScanTests.FullScan_WithErrors_DoesNotPerformMissingCheck`、`LocalScan_WithUnreadableSubdirectory_DoesNotPerformMissingCheck`、`RealFilesystem_UnreadableDirectoryInsideScope_BlocksMissingCheck` |
| 取消 | `OperationCanceledException` 从 `Walk` 抛出 → `Run` 的 catch → `Cancelled`，**根本走不到收尾** | `LocalScanTests.LocalScan_Cancelled_DoesNotPerformMissingCheck` |
| 局部扫描范围非法 | `ScanScope.Resolve` 返回 `IsValid=false` ⇒ **拒绝整条请求**，不动任何记录 | `LocalScanTests.LocalScan_WithRootOutsideLibrary_IsRejected`、`LocalScan_WithAnotherLibrariesRoot_IsRejected`、`LocalScan_WithSiblingSharingPrefix_IsRejected` |
| 范围外文件被删 | 局部收尾只动子树，范围外不动 | `LocalScanTests.LocalScan_DoesNotTouchMissingFilesOutsideScope`、`LocalScan_OnlyTouchesTheScannedDirectory` |

### 3.6 源目录 = 目标目录 / 互为父子 / 位于库根

| 情形 | 处理 | 证据 |
|---|---|---|
| 两个父目录相同（同目录改名） | `SuggestedScanRoots` 去重 ⇒ 只返回一个 | `FileMoveWorkflowTests.Workflow_ScansOnlyOneDirectory_WhenSourceAndTargetShareTheParent`；`FileMoveServiceTests.Move_WithinTheSameDirectory_SuggestsOnlyOneScanRoot` |
| 互为父子（如 `A\sub\x.wav` → `A\`） | 两个 root 都保留（`A\sub`、`A`）；扫描会走 `A\sub` 两次（`A` 含 `A\sub`），**冗余但不重复写库**；`MarkMissingUnder` 对两个前缀各跑一次，`A\` 已覆盖 `A\sub`，第二次无新标记。**无损坏** | 代码推演（`ScanScope.cs:100-148`、`AudioScanService.cs:415-425`） |
| **位于库根** | ⚠️ 父目录 = 库根 ⇒ `IsFullLibrary=true` ⇒ 退化为整库扫描 + `ANALYZE`（见 3.2 / R3） | `FileMoveService.cs:582` + `ScanScope.cs:146` |

### 3.7 「局部扫描误标大量 MISSING」是否存在路径？

**在当前工作流下不存在。** 唯一会让收尾从「范围限定」变成「库级」的条件是 `isFullLibrary=true`，而它只在「扫描起点 = 库根」时成立——那时确实整库扫过，库级标记是**正确**的。其余任何情况都走 `MarkMissingUnder`，只动子树。

---

## 四、§3 文件系统与数据库不一致（7 种故障场景）

> 表格约定：**磁盘** = 文件真实位置；**DB** = 数据库记录状态；**UI** = 用户看到什么；**可否继续清理** = 是否可以接着用「精确重复清理」。

| # | 场景 | 磁盘实际状态 | DB 可能状态 | UI 展示 | 可否继续清理 | 用户下一步 | 证据 |
|---|---|---|---|---|---|---|---|
| 1 | **移动前源文件已消失** | 源不在；目标未创建 | **完全未变** | 「不能移动这个文件」+「源文件在磁盘上不存在，已拒绝移动。」 | ✅ 可以（与本次无关） | 重新扫描以对账 | `FileMoveServiceTests.Move_IsRejected_WhenTheSourceIsMissingOnDisk` |
| 2 | **目标文件已存在** | 源在；目标位置有别的文件 | **完全未变** | 「不能移动这个文件」+「目标位置已经有同名文件或文件夹，已拒绝移动（绝不覆盖）。」 | ✅ 可以 | 换目标，或先处理已存在文件 | `Move_IsRejected_WhenTheTargetAlreadyExists`；UI `FileMoveUiTests.MovePlan_IsBlocked_WithTheCoreMessages` |
| 3 | **文件已移动，但 DB 更新失败** | **源不在；文件在目标** | 部分写入：①成功则目标 ACTIVE（带 Hash）；②失败则源仍 ACTIVE；②成功③失败则源 MISSING | 「文件已移动，但数据库未同步」+「文件系统与数据库暂时不一致，请重新扫描以校正」 | ⚠️ **不建议**：DB 可能仍说源是 ACTIVE。清理自身的 `File.Exists` 重校验会使其**失败**而非误删，但在重新扫描前 DB 不可信 | **重新扫描该库** | `FileMoveServiceTests.Move_WhenTheDatabaseSyncFails_KeepsTheFileAndReportsInconsistency`；`FileMoveWorkflowTests.Workflow_ReportsInconsistency_AndDoesNotAutoScan_WhenDatabaseSyncFails`（RED-CHECK ④⑤） |
| 4 | **DB 更新成功，但局部扫描失败** | 文件在目标 | **已同步**（源 MISSING、目标 ACTIVE、Hash 保留） | 「移动完成，但未能完整确认」（闸门忙 / 取消 / 抛异常 / 目录读不到） | ✅ 可以（DB 是一致的，扫描只是「再确认」） | 可选：重新扫描 | `Workflow_ReportsNotConfirmed_WhenTheLocalScanCouldNotStart`、`…WasCancelled`；抛异常分支见 `FileMoveWorkflow.cs:135-142`（**无专门测试**） |
| 5 | **局部扫描只完成一部分** | 文件在目标 | **已同步**；未执行缺失标记（`MissingCheckPerformed=false`） | 「移动完成，但未能完整确认」+ 原因含「缺失文件标记」 | ✅ 可以 | 可选：重新扫描 | `Workflow_ReportsNotConfirmed_WhenTheLocalScanIsIncomplete`；`LocalScanTests.FullScan_WithErrors_DoesNotPerformMissingCheck`（RED-CHECK ⑥） |
| 6 | **包关系刷新失败** | 文件在目标 | 已同步 | ⚠️ 刷新在 `finally` 中执行（`MainViewModel.cs:879`）；但 `AnalyzeAsync`（`PackagePairViewModel.cs:256-259`）、`Duplicates.LoadPageAsync`（`DuplicateViewModel.cs:745`）、`RefreshLibrarySummaryAsync`（`MainViewModel.cs:1057`）、`MainViewModel.LoadPageAsync`（`MainViewModel.cs:1745`）**各自都有 `catch (Exception)`** ⇒ 降级为「分析失败/加载失败」文字，**不会抛出**。移动结果仍会正常弹出 | ✅ 可以 | 无需特别处理 | 代码审计（4 处 `catch` 均为宽异常） |
| 7 | **两个目录之间发生并发修改** | 由外部进程增删 | 由随后局部扫描如实反映；若有目录读不到则 `errors>0` ⇒ 不标 MISSING | 若扫描完整 ⇒「移动完成」；否则「未能完整确认」 | ✅ 可以 | 视结果而定 | `LocalScanTests.LocalScan_OnlyTouchesTheScannedDirectory`；`AudioScanService.cs:285-296` |

**要点**：**「未确认」（4、5）、「移动失败」（1、2 的拒绝；文件系统失败）、「数据库同步失败」（3）三者被严格区分**——分别对应 `FileMoveWorkflowOutcome.MovedNotConfirmed` / `Rejected`·`Failed` / `MovedNotSynced`（`FileMoveWorkflow.cs:154-177`），且 `MainWindow.ReportMoveResult` 用 **switch 四分支**分开提示（`MainWindow.xaml.cs:561-583`）。**没有把任何两者合并成一句「操作完成」。**

---

## 五、§4 测试证据核查

### 5.1 14 项测试要求逐条对照

| # | 要求 | 状态 | 证据 |
|---|---|---|---|
| 1 | 正常移动 | ✅ 已覆盖且断言有效 | `Workflow_MovesTheFileAndConfirmsItWithALocalScan`（磁盘事实 + DB 状态 + 闸门无泄漏）；`Move_PutsTheFileAtTheTargetAndLeavesNothingBehind` |
| 2 | 源文件不存在 | ✅ 已覆盖 | `Move_IsRejected_WhenTheSourceIsMissingOnDisk`、`Move_IsRejected_WhenTheSourceHasNoRecord` |
| 3 | 目标文件已存在 | ✅ 已覆盖 | `Move_IsRejected_WhenTheTargetAlreadyExists`；UI `MovePlan_IsBlocked_WithTheCoreMessages` |
| 4 | 同名不同内容 | ✅ 已覆盖（以「同名即拒绝」实现——**内容是否相同不参与判断**，因为存在性检查先命中） | 同上（源 512B/fill7 vs 目标 999B/fill8） |
| 5 | 跨卷拒绝 | ✅ 已覆盖（断言需求原文） | `Move_IsRejected_AcrossVolumes_WithTheDocumentedMessage` |
| 6 | 跨库拒绝 | ✅ 已覆盖 | `Move_IsRejected_WhenTheTargetBelongsToAnotherLibrary` |
| 7 | 移动失败时 DB 不伪造成功 | ✅ 已覆盖且强 | `Move_WhenTheFileSystemMoveFails_WritesNothingToTheDatabase`、`Move_WhenTheMoverLiesAboutSuccess_TrustsTheDiskAndWritesNothing`、`Move_WhenTheMoverThrows_StillReturnsAResultInsteadOfThrowing`、`Workflow_DoesNotScanAtAll_WhenTheFileSystemMoveFailed` |
| 8 | 移动成功但 DB 同步失败时能识别不一致 | ✅ 已覆盖且强 | `Move_WhenTheDatabaseSyncFails_KeepsTheFileAndReportsInconsistency`、`Workflow_ReportsInconsistency_AndDoesNotAutoScan_WhenDatabaseSyncFails`（RED-CHECK ④⑤） |
| 9 | Hash 与元数据保留 | ✅ 已覆盖且强 | `Move_CarriesOverHashAndMetadataWithoutRecomputing`、`Move_KeepsTheSourceSizeAndTime_WithoutReReadingTheDisk`、`Move_TouchesOnlyTheTwoPathsInvolved`、`Move_ThenLocalScan_KeepsTheHashAndCreatesNoDuplicateRow` |
| 10 | 局部扫描出错时不误标 MISSING | ✅ 已覆盖且强 | `LocalScanTests.FullScan_WithErrors_DoesNotPerformMissingCheck`、`LocalScan_WithUnreadableSubdirectory_DoesNotPerformMissingCheck`、`LocalScan_Cancelled_DoesNotPerformMissingCheck`、`RealFilesystem_UnreadableDirectoryInsideScope_BlocksMissingCheck`；`Workflow_ReportsNotConfirmed_WhenTheLocalScanIsIncomplete`（RED-CHECK ⑥） |
| 11 | 移动前后文件计数和路径正确 | ✅ 已覆盖 | `Move_MarksTheOldRecordMissingAndCreatesTheNewOne`（1→2、Id、状态）；`Move_TouchesOnlyTheTwoPathsInvolved`（61→62、其余不动）；UI `Move_RefreshesThePackageRelationshipCache`（共4/在用3/丢失1） |
| 12 | 包关系缓存失效并刷新 | ✅ 已覆盖（含反面） | `Move_RefreshesThePackageRelationshipCache`、`Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed`（RED-CHECK ②③） |
| 13 | 移动期间扫描无法进入冲突状态 | ⚠️ **互斥层已覆盖；窗口本身仅间接覆盖** | `Scan_DoesNotStart_WhileAFileOperationHoldsTheGate`、`Move_IsRejected_WhileAScanHoldsTheGate`、`Gate_IsReleasedAfterAScanCompletes`、`Gate_IsNonBlockingAndIdempotent`。⚠️ **窗口内无真实并发介入测试**；`Workflow_ReportsNotConfirmed_WhenTheLocalScanCouldNotStart` 用的是桩件预置结果 |
| 14 | 局部扫描不触发全库 Hash / 全表聚合 | ✅ 对「扫描」成立 | `DatabaseStatisticsTests.LocalScan_DoesNotRefreshQueryStatistics`（RED-CHECK ①）、`LocalScanTests.LocalScan_DoesNotTriggerHashing`、`LocalScan_DoesNotTriggerMetadataBackfill`。⚠️ 界面刷新会跑全表 `GROUP BY`（R5） |

**未被任何测试直接覆盖的分支（如实标注）：**
- `FileMoveWorkflow.cs:135-142` 的 `catch (Exception)`（`ScanThrew` 路径）——**无测试**。
- `FileMoveServiceTests.cs:256-259` 的 `TargetExtensionNotSupported`——**无测试**（既有缺口，Step 2 遗留）。
- 「移动 ↔ Hash / 清理」并发——**无测试**。

### 5.2 六项 RED-CHECK 是否验证了真正的安全行为？

| # | 撤掉的保护 | 变红的测试 | 验证的是「安全行为」还是「实现细节」？ |
|---|---|---|---|
| ① | `if (isFullLibrary)` → `if (true)` | `LocalScan_DoesNotRefreshQueryStatistics` | 行为（局部扫描不得跑全表 `ANALYZE`）✅ |
| ② | 删掉 `if (HasAnalyzed) AnalyzeAsync()` | `Move_RefreshesThePackageRelationshipCache` | 行为（缓存必须失效并刷新，否则界面显示假关系）✅ |
| ③ | `if (HasAnalyzed)` → 无条件 | `Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed` | 行为（没算过的不许白算）✅ |
| ④ | `MovedNotSynced => MovedNotConfirmed` | `Workflow_ReportsInconsistency_...` | **关键安全行为**（「不一致」不许被降级成「未确认」）✅ |
| ⑤ | `if (!move.Succeeded)` → `if (!move.FileWasMoved)` | 同上 | **关键安全行为**（同步失败时不许自动扫，否则丢 Hash）✅ |
| ⑥ | `if (scan.IsFullyConfirmed)` → `if (true)` | `…Incomplete` / `…Cancelled` / `…CouldNotStart`（三条同时红） | **关键安全行为**（「扫了但没扫干净」不许说成功）✅ |

**结论：六项 RED-CHECK 全部验证的是真实安全行为/对外可见结论，不是内部实现细节。**

### 5.3 测试是否触碰正式数据库 / 正式音效文件 / 历史回收站条目？

| 资源 | 是否触碰 | 证据 |
|---|---|---|
| 正式数据库（`E:\WEN Sound Cleaner Data`） | **否** | Core 测试全部用 `TempDatabase`（构造函数有拦真实库路径的安全网）；UI 测试用 `Stage9UiFixture`（临时数据根） |
| 正式音效库文件 | **否** | `FileMoveFixture` 用 `TempDirectory`；`Stage9UiFixture` 用临时音频目录。移动走真实的 `FileSystemFileMover`，但**只搬临时文件** |
| 历史回收站条目 | **否（未清空/未触碰）** | 无任何测试调用清空回收站或遍历历史条目 |
| ⚠️ 本机回收站**新增**条目 | 有，但**不来自 Step 3 新测试** | 见下 |

**回收站归属（决定性实验结论，来自 Step 3 施工阶段）：**
- 只跑本轮新增/改动的测试（`FileMoveWorkflowTests`、`DatabaseStatisticsTests`、`FileMoveUiTests`）⇒ 3 小时窗口内新增 **4** 条，**全部是 MSBuild 工具链临时文件**；`E:\Temp\WENSoundCleanerTests\` 下 **0** 条。
- 只跑既有的 `FileMoveServiceTests` ⇒ 唯一新增条目来自 **`FileMoveServiceTests.cs:498` 的 `File.Delete(source)`**（对**临时**文件的删除，本机 `File.Delete` 被安全软件挂钩到回收站）。**这不是 Step 3 引入的**，是 Step 2 就有的测试。
- **移动本身产生 0 条回收站条目**（走 `File.Move` 同卷 rename）。
- 三个新测试文件里**没有任何**删除 / 回收站 API（`File.Delete`/`Directory.Delete`/`ShellFile`/`RealDelete` 均无）。

---

## 六、剩余风险（按严重度排序）

| 排序 | 风险 | 严重度 | 是否损坏数据 | 说明 |
|---|---|---|---|---|
| 1 | **闸门只覆盖「扫描 ↔ 移动」**；Hash/清理/合并/补读/撤销都不拿闸门（`OperationGate.cs:49-59` 明确记录为「本 Step 不扩大范围」） | 中 | 否 | 已知边界，但下一阶段扩大文件操作前必须重新评估 |
| 2 | **界面未在「移动中」阻止启动 Hash/清理/补读**：`CanStartHash`（`MainViewModel.cs:949`）、`CanRunCleanup`（:981）、`CanStartScan`（:941）、`CanStartMetadataBackfill`（:1522）及对应 `Start*Async` 守卫（:1070/:1347/:1535）**均无 `IsMovingFile`** | 中 | 否（Hash 会造成一次可自愈的 `UNREADABLE`） | 与风险 1 叠加时最明显 |
| 3 | **库根文件移动 ⇒ 局部扫描退化为整库扫描 + `ANALYZE`** | 低-中 | 否 | 范围被放大，违反「只扫两个父目录」的意图（§五.14 的全表聚合禁令在此边界失效） |
| 4 | 「移动 → 扫描」窗口**无真实并发测试** | 低 | 否 | 机制上有闸门兜底，但缺证据 |
| 5 | 一次移动的界面刷新会**无条件跑全表 `GROUP BY FileHash`**（`RefreshAfterMoveAsync` → `Duplicates.RefreshAsync`），算过包关系时再加一次全表包聚合 | 低 | 否 | 与扫描收尾的既有行为一致；只是性能面 |
| 6 | `TargetExtensionNotSupported`（`FileMoveService.cs:256-259`）**无测试** | 低 | 否 | Step 2 遗留缺口 |
| 7 | `ScanThrew` 分支（`FileMoveWorkflow.cs:135-142`）**无测试** | 低 | 否 | 兜底分支 |

---

## 七、哪些可留后续 vs 哪些必须先进下一阶段前解决

**必须在进入下一阶段（扩大文件操作：撤销、整包移动、多文件移动、后台并发任务）之前解决：**

- **R1 + R2（合并为一件事）**：把「移动进行中」纳入界面互斥，并决定 Hash/清理是否纳入闸门。
  - **最小修复方案（本轮不实施）**：
    1. 界面层：在 `CanStartScan`、`CanStartHash`、`CanRunCleanup`、`CanStartMetadataBackfill` 四处各加一个 `&& !_isMovingFile`；在 `StartScanAsync`、`StartHashAsync`、`StartMetadataBackfillAsync` 的入口守卫里各加 `if (IsMovingFile) return;`。**这是 4 处属性 + 3 处守卫的最小改动**，不触碰 Core。
    2. Core 层（可选、更彻底）：给 `AudioHashService` / `CleanupService` 增加可选的 `OperationGate` 参数并复用 `ScopeScan`（需新增 `ScopeHash`/`ScopeCleanup` 常量或共用同一把锁），但**这属于扩大锁范围，必须单独审计**（见 `OperationGate.cs:49-59` 的既有约定）。
  - **独立测试方案**：新增一条 UI 测试，断言 `IsMovingFile == true` 时 `CanStartHash`/`CanRunCleanup` 为 `false`；若采纳 Core 方案，再补一条「Hash 在移动持闸时被拒绝」的 Core 测试。

**可以留到后续版本：**

- **R3**：库根边界。可接受（因为库级 `MarkMissing` 在整库扫描下是正确的）；若要严格贯彻「只扫两个父目录」，需在 `FileMoveWorkflow` 里对 `SuggestedScanRoots` 做「不把库根当作局部范围」的特殊处理——但这会与「源父目录确实是库根」的事实冲突，建议**先与产品确认语义**，不要贸然改。
- **R4**：补一条「窗口内真实并发」的定向测试（用可控的 `IScanService` 桩在窗口内先占闸门）。
- **R5**：若在意移动后的刷新开销，可让 `RefreshAfterMoveAsync` 只在「精确重复页当前可见」时才跑 `Duplicates.RefreshAsync`（与包关系的 `HasAnalyzed` 判断同构）。
- **R6、R7**：补测试即可，无代码风险。

**不需要处理：**

- 全部 6 项 RED-CHECK 已证明核心安全断言有效；四条硬安全性质已落地。

---

## 八、本轮审计行为声明

- ✅ **未修改任何代码**：本轮仅执行 `Read` / `Grep` / `Bash`（只读列目录、`grep`）与文件写出（本报告本身）。未编译、未运行任何测试（按用户「不要测试」的指示）。
- ✅ **未触碰正式音效库**：未对 `E:\WEN Sound Cleaner Data` 或任何真实音频目录执行读写。
- ✅ **未写入正式数据库**：未对正式库执行任何 SQL 或移动/删除。
- ✅ **未清空/触碰历史回收站条目**：本报告引用的回收站结论来自 Step 3 施工阶段的既有实验，本轮未新增任何回收站操作。
- ⚠️ 本报告**如实列出**了 Step 3 存在的边界与未覆盖分支，**没有**为通过验收而降低断言、跳过测试或扩大自动修复范围。

---

## 九、附：关键代码位置索引

| 关注点 | 文件 : 行 |
|---|---|
| 闸门实现 | `src/WENSoundCleaner.Core/Jobs/OperationGate.cs:72-150` |
| 闸门获取（扫描） | `src/WENSoundCleaner.Core/Scanner/AudioScanService.cs:157` |
| 闸门获取（移动） | `src/WENSoundCleaner.Core/Files/FileMoveService.cs:311` |
| 工作流（移动 → 扫描） | `src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs:90-145` |
| 扫描范围校验 | `src/WENSoundCleaner.Core/Scanner/ScanScope.cs:82-149` |
| 缺失标记闸门 | `src/WENSoundCleaner.Core/Scanner/AudioScanService.cs:285-296,401` |
| 局部缺失标记 SQL | `src/WENSoundCleaner.Core/Database/ScanWorkspace.cs:347-385` |
| `ANALYZE` 闸门 | `src/WENSoundCleaner.Core/Scanner/AudioScanService.cs:314-317` |
| 移动 12 条校验 | `src/WENSoundCleaner.Core/Files/FileMoveService.cs:124-266` |
| 数据库同步三步 | `src/WENSoundCleaner.Core/Files/FileMoveService.cs:446-543` |
| 建议扫描目录 | `src/WENSoundCleaner.Core/Files/FileMoveService.cs:572-601` |
| 工作流结局枚举 | `src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs:154-177` |
| 界面移动入口 | `src/WENSoundCleaner.App/MainWindow.xaml.cs:467-583` |
| 视图模型移动链路 | `src/WENSoundCleaner.App/ViewModels/MainViewModel.cs:757-911` |
| 服务组合根 | `src/WENSoundCleaner.App/Services/AppServices.cs:107-117` |
| 全表重复聚合 SQL | `src/WENSoundCleaner.Core/Database/DatabaseService.cs:1216-1227` |
