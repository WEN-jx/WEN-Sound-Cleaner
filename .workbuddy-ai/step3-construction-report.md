# WEN Sound Cleaner｜V1.6 Step 3 正式施工验收报告

> 施工单：**《WEN Sound Cleaner｜Step 3 正式施工指令》**（七部分）
> 施工前依据：`.workbuddy-ai/step3-pre-construction-audit.md`（状态 `READY FOR STEP 3 CONSTRUCTION`）
> 本轮结论：**施工完成（CONSTRUCTION COMPLETE）**，验收全部达成，**未触发任何暂停条件**。
>
> ⚠️ 本机硬件仍不稳（蓝屏根因见 `.workbuddy-ai/bsod-diagnosis-report.md`，用户已明确「暂缓排查」）。
> 本轮**没有跑任何大规模真实磁盘压力测试**，所有验证都是定向测试 + 普通 Core/UI 全量 + 只读校验。

---

## 零、一句话结论

Step 3 的实质是**「接线 + 补缺口」**，不是从零实现：

- 移动本身（12 条前置校验 → 搬运 → 后置复核 → 数据库同步）**早已完整存在于 `FileMoveService`**（V1.6 Step 2 交付，27 条测试）。**本轮一行都没重写。**
- 缺的是三件事：**① 界面没有任何调用入口；② 搬完之后没人「重新读一遍磁盘」去印证数据库；③ 局部扫描会顺带跑一次全表 `ANALYZE`。**
- 本轮把这三件事补齐，并补上「音效包关系缓存失效重算」这一环。

---

## 一、实际修改文件及每项改动

共 **10 个文件**：3 个新建、7 个修改。**没有 `.git` 仓库**（项目只有 `.gitignore`），所以下面是逐文件逐处说明，代替 `git diff`。

### 新建

| 文件 | 行数 | 作用 |
|---|---|---|
| `src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs` | 327 | **本轮核心。** 把「移动」和「移动后复核扫描」串成一条链路，并把结局分成 5 种（见 §二、§四） |
| `tests/WENSoundCleaner.Tests/FileMoveWorkflowTests.cs` | 460 | 8 条 `[Fact]`，覆盖工作流的全部分支（含 3 条「未能确认」的分支） |
| `tests/WENSoundCleaner.UiTests/FileMoveUiTests.cs` | 430 | 4 条 `[Fact]`，覆盖按钮可用性、Core 原话透传、音效包缓存失效与「没算过就不算」 |

### 修改

| 文件 | 改动 | 为什么 |
|---|---|---|
| `src/WENSoundCleaner.Core/Scanner/AudioScanService.cs` | 把收尾的 `DatabaseStatistics.Refresh(_database, errors)` 用 **`if (isFullLibrary)`** 包起来（约 299–317 行） | `ANALYZE` 是**全表聚合**（30 万行 0.18 s，53.7 万行更久）。局部扫描只改库里几行，重算统计是纯浪费。需求 §五.14「局部扫描不得触发全库 Hash 或全表聚合」的落点 |
| `src/WENSoundCleaner.App/Services/AppServices.cs` | ① `using WENSoundCleaner.Core.Workflows;`；② 构造函数末尾 `Workflow = new FileMoveWorkflow(Move, Scanner);`；③ 新增 `public FileMoveWorkflow Workflow { get; }`（约 231–234 行，带长注释） | 界面只依赖一个「工作流」入口，而不是自己把移动和扫描拼起来。**注释里写明它不自己拿闸门 —— 闸门不可重入** |
| `src/WENSoundCleaner.App/ViewModels/MainViewModel.cs` | 1987 行（原 1815）。新增 `SelectedFileRow` / `IsMovingFile` / `MoveStatusText` / `CanMoveSelectedFile` / `BuildMovePlanForSelectedFile` / `RunMoveAsync` / `RefreshAfterMoveAsync`；`RaiseCommandStates()` 与 `SelectedLibrary` setter 各补一条 `OnPropertyChanged(nameof(CanMoveSelectedFile))`；`LoadPageAsync` 的 `try`/`catch` 各补 `SelectedFileRow = null;` | 视图模型**不知道**怎么搬文件、也**不判断**能不能搬；它只把「选了哪一行 + 选了哪个目录」翻译成一次 Core 调用 |
| `src/WENSoundCleaner.App/MainWindow.xaml` | 1612 行（原 1579）。文件列表面板里、翻页栏**之前**插入一个 `DockPanel.Dock="Top"` 的 Grid：左侧状态文字绑定 `MoveStatusText`，右侧 `<Button x:Name="MoveFileButton" Content="移动到…" IsEnabled="{Binding CanMoveSelectedFile}" Click="MoveFileButton_Click" />`；`FileDataGrid` 加 `SelectionMode="Single"` / `SelectionUnit="FullRow"` / `SelectionChanged="FileDataGrid_SelectionChanged"` | 最小接线：**不大改主界面**，只在既有文件列表面板上加一条命令栏 |
| `src/WENSoundCleaner.App/MainWindow.xaml.cs` | 824 行（原 682）。新增 4 个成员：`FileDataGrid_SelectionChanged`（464）、`MoveFileButton_Click`（467）、`ConfirmMove`（530）、`ReportMoveResult`（561） | 外壳只做「事件转发 + 弹窗 + 系统外壳调用」，符合铁律 |
| `tests/WENSoundCleaner.Tests/FileMoveFixture.cs` | 构造函数末尾 `Workflow = new FileMoveWorkflow(Move, Scanner);`；新增 `public FileMoveWorkflow Workflow { get; }`；新增便捷方法 `WorkflowMoveAsync(source, target)` | 让工作流测试复用既有夹具，不另起一套 |
| `tests/WENSoundCleaner.Tests/DatabaseStatisticsTests.cs` | 298 行。在「ANALYZE 本身的性质」之前插入一整节「V1.6 Step 3 §五.14：局部扫描【不许】触发全表聚合」，含新测试 `LocalScan_DoesNotRefreshQueryStatistics` | 把「局部扫描不跑 ANALYZE」变成一条**可失败**的护栏 |

### 施工前核对发现的一处审计遗漏

需求 §二 要求「如发现审计报告与代码不一致，先纠正方案」。逐条核实 6 项后**全部与审计报告一致**，但**额外发现 1 项审计没提到的事实**：

> `AudioScanService.Run` 的 `DatabaseStatistics.Refresh` **原本是无条件执行的** ⇒ 局部扫描也会跑一次全表 `ANALYZE`。

这一条不在审计报告的缺口清单里。已在施工中修正（上表第 1 行），并补了护栏测试 + RED-CHECK ①。

---

## 二、移动操作的完整调用链

```
[用户] 在文件列表里选中一行
   │  FileDataGrid.SelectionChanged
   ▼
MainWindow.xaml.cs : FileDataGrid_SelectionChanged
   └─► _viewModel.SelectedFileRow = FileDataGrid.SelectedItem as FileRow
        └─► （setter 通知 CanMoveSelectedFile ⇒ 「移动到…」按钮亮起）

[用户] 点「移动到…」
   ▼
MainWindow.xaml.cs : MoveFileButton_Click            ← async void，仅做事件转发
   ├─ 1. 没选行 ⇒ ShowWarning，返回
   ├─ 2. OpenFolderDialog 选目标文件夹（Multiselect=false，取消即返回）
   ├─ 3. MainViewModel.BuildMovePlanForSelectedFile(dialog.FolderName)   ← 【只读】不碰磁盘/数据库
   │      └─► targetPath = Path.Combine(dir, Path.GetFileName(row.FullPath))   ← 只搬家，不重命名
   │           └─► AppServices.Workflow.BuildPlan(new FileMoveRequest(source, target, libraryId))
   │                └─► FileMoveService.BuildPlan(...)      ← 12 条前置校验都在这里
   ├─ 4. plan is null ⇒ 提示；!plan.CanExecute ⇒ 弹警告并把 plan.BlockMessage 原样说出
   │      ⚠️ 绝不「自动修正目标再搬」
   ├─ 5. ConfirmMove(plan)  ← MessageBox YesNo，默认 No；两个完整路径都写出来
   └─ 6. await _viewModel.RunMoveAsync(plan)

MainViewModel.RunMoveAsync(plan)
   ├─ IsMovingFile = true
   ├─ await _services.Workflow.ExecuteAsync(plan)          ← ★ 本轮新增的那一层
   │    │
   │    ▼ FileMoveWorkflow.ExecuteAsync
   │    ├─ A. await _move.ExecuteAsync(plan)               ← 文件系统搬运 + 数据库同步（12 条校验全部重跑）
   │    │     ├─ 被拒 / 失败 ⇒ 直接返回 WithoutScan（磁盘与数据库都没动，【不扫】）
   │    │     ├─ 搬成功但数据库没同步 ⇒ WithoutScan ⇒ MovedNotSynced（【不扫】！见 §四）
   │    │     └─ 成功 ⇒ 拿到 SuggestedScanRoots（源父目录 + 目标父目录，同父时只有一个）
   │    ├─ B. await _scanner.ScanAsync(
   │    │         new ScanRequest { LibraryId = plan.LibraryId, ScanRoots = move.SuggestedScanRoots },
   │    │         progress: null, ct)                       ← ★ 局部扫描，只碰那两个目录
   │    │     └─ 抛异常 ⇒ WithoutScan(ScanThrew(...))，绝不吞掉「文件其实已经搬成功了」
   │    └─ C. FileMoveWorkflowResult.WithScan(move, scan)
   │          ├─ scan.IsFullyConfirmed ⇒ Outcome = Moved
   │          └─ 否则 ⇒ MovedNotConfirmed（取消 / 有错误 / 没做缺失标记）
   │
   ├─ MoveStatusText = result.Message
   ├─ finally: IsMovingFile = false
   └─ finally: await RefreshAfterMoveAsync()               ← 无论成败都刷（同步失败最需要立刻看见）
        ├─ RefreshLibrarySummaryAsync()      （多了一条 MISSING + 一条 ACTIVE）
        ├─ LoadPageAsync(1)                  （旧路径那行没了、新路径那行出现）
        ├─ Duplicates.RefreshAsync()         （搬走的那一份可能不再和谁重复）
        └─ if (Stage9.Packages.HasAnalyzed) await Stage9.Packages.AnalyzeAsync()
                                              （音效包关系是【从重复结果聚合出来的缓存】，
                                                必须排在 Duplicates 之后；没算过就不替用户算）

   ▼ 回到 MoveFileButton_Click
ReportMoveResult(result)  ← 四种结局分开说（见 §四）
```

**关键点：**

1. **计划只是一份快照。** 从用户看到计划到点下确认之间磁盘可能已变，所以 Core 在动手前把 12 条校验**全部重跑一遍**。
2. **界面不知道任何一条校验规则。** 它只负责把 `plan.BlockMessage` 原样转述 —— 保证「界面说的」和「Core 判的」永远同一句话。
3. **工作流不自己拿闸门。** 移动那步由 `FileMoveService` 拿 `ScopeFileMove`，扫描那步由 `IScanService` 拿 `ScopeScan`。闸门**不可重入**，自己再包一层会当场双双失败。

---

## 三、局部扫描的真实入口，与缺失标记保护

### 3.1 入口

唯一入口是 `FileMoveWorkflow.ExecuteAsync` 里的这一次调用：

```csharp
scan = await _scanner.ScanAsync(
    new ScanRequest
    {
        LibraryId = plan.LibraryId,
        ScanRoots = move.SuggestedScanRoots,   // ← 源父目录 + 目标父目录
    },
    progress: null,
    cancellationToken).ConfigureAwait(false);
```

**没有走 `MainViewModel.StartScanAsync`**（需求 §三.3 明令禁止）。原因有两条，都在代码注释里：

- `StartScanAsync` **不传 `ScanRoots`**，而 `ScanRoots = null` 的语义是「**整库**」不是「不扫」—— 会变成一次全库扫描；
- 它的 `finally` 里无条件跑 `Duplicates.RefreshAsync()`（全表 `GROUP BY FileHash`）。

### 3.2 范围限制（三道）

| 层 | 机制 | 效果 |
|---|---|---|
| 目录范围 | `move.SuggestedScanRoots` | 只有源父目录 + 目标父目录；源与目标同父时**只有一个**（`FileMoveWorkflowTests.Workflow_ScansOnlyOneDirectory_WhenSourceAndTargetShareTheParent` 守住） |
| 库边界 | `ScanScope.Resolve` 用 `IsSameOrDescendantOf`（**不是字符串前缀比较**） | 范围不在 `LibraryId` 之内 ⇒ **拒绝整条请求**，而不是「扫描一部分」 |
| 缺失标记 | `MarkMissingUnder` 用 `NOT EXISTS` 于临时表 `temp._scan_seen`，匹配用 `substr(...) = $prefix COLLATE NOCASE`（**不用 LIKE**） | 只有落在前缀下、且这次没被看见的记录才可能被标记 |

### 3.3 「仅当完整且可确认才允许缺失状态更新」

这条是**扫描服务自己**保证的，工作流只读结论、不重新推：

```
missingCheckPerformed = false;            // 默认【没做过】
...
if (errors.Count == 0) { MarkMissing...(); missingCheckPerformed = true; }
else                   { missingCheckSkippedReason = DescribeMissingSkipReason(errors.Count); }
```

```csharp
public bool IsFullyConfirmed =>
    Status == JobStatus.Completed && ErrorCount == 0 && MissingCheckPerformed;
```

⇒ **任何目录访问错误 / 取消 / 部分结果，`MissingCheckPerformed` 都是 `false`，`IsFullyConfirmed` 都是 `false`，一条 `MISSING` 都不会被批量写上。**

工作流对它的处理：

```csharp
if (scan.IsFullyConfirmed)
    return new FileMoveWorkflowResult(Moved, MovedAndConfirmed, ...);
// 否则一律 MovedNotConfirmed，并给出原因
var reason = scan.Status == JobStatus.Cancelled
    ? FileMoveWorkflowMessages.ScanCancelled
    : scan.MissingCheckSkippedReason ?? FileMoveWorkflowMessages.MovedButNotConfirmed;
```

### 3.4 不触发全库 Hash、不触发全表聚合

- **全库 Hash**：局部扫描只对「新看见的文件」走 `InsertNew`（不写 Hash），对已存在的记录**不动 `FileHash`**；本轮没有任何代码路径触发 Hash 重算。
- **全表聚合**：`DatabaseStatistics.Refresh`（即 `ANALYZE`）已加 `if (isFullLibrary)` 闸门（§一第 1 行）。护栏测试 `DatabaseStatisticsTests.LocalScan_DoesNotRefreshQueryStatistics` 直接断言局部扫描**不再产生 `sqlite_stat1`**。

---

## 四、数据库同步失败时的恢复与报告方式

### 4.1 判定

`FileMoveResult.Succeeded`（等价 `Outcome == FileMoveOutcomeKind.Moved`）是**唯一**判据。**刻意不用 `FileWasMoved`**：

```csharp
if (!move.Succeeded)                    // ← 不是 FileWasMoved！
{
    return FileMoveWorkflowResult.WithoutScan(move, move.Message);
}
```

### 4.2 为什么**绝不**自动扫那两个目录

`ScanWorkspace` 的插入语句**把 `FileHash` 写死为 `NULL`**。如果同步失败发生在「写新记录」那一步，目标位置在库里根本没有记录；这时若自动扫一遍，局部扫描会给这个新文件走 `InsertNew` —— **等于用「丢掉这个文件的内容指纹」去换一次「看起来一致」**。

所以这一支只做两件事：**如实报告 + 告诉用户该重新扫描**。

### 4.3 绝不自动反向移动

文件已经在正确位置、内容一个字节都没变。**不为了迁就数据库而把文件搬回去。**

### 4.4 报告方式（四种结局分开说）

| `FileMoveWorkflowOutcome` | 含义 | 界面表现 |
|---|---|---|
| `Moved` | 搬好 + 同步 + 复核完整确认 —— **唯一**可以说「搬好了」的结局 | `ShowInformation("移动完成", ...)` |
| `MovedNotConfirmed` | 搬好 + 同步，但复核没能完整确认（目录读不到 / 取消 / 闸门被占） | `ShowWarning("移动完成，但未能完整确认", ...)` |
| `MovedNotSynced` | **文件已到新位置，数据库未同步** ⇒ 明确的不一致 | `ShowWarning("文件已移动，但数据库未同步", ...)` |
| `Rejected` / `Failed` | 计划被拒 / 移动失败（磁盘与数据库都没动） | `ShowWarning("移动未执行", ...)` |

文案集中在 `FileMoveWorkflowMessages`，测试直接引用常量、不写裸字符串：

> `MovedButNotSynced` = 「文件已经在磁盘上移动到新位置，但数据库同步失败。文件系统与数据库暂时不一致，请重新扫描以校正；**本程序不会为了迁就数据库而把文件搬回去。**」

另有 `DatabaseIsSynced => Move.Succeeded`，与 `Succeeded` **分开**—— 一次「搬好了但复核没跑完」的移动，数据库是同步的，只是「还没被独立印证」。混成一个布尔值，界面就没法把「不一致」和「未确认」分开说。

### 4.5 两步之间的短窗口

移动已结束、局部扫描还没开始的这段时间里，另一个任务可能把闸门拿走。此时：

- 局部扫描**明确失败并如实报告**（`MovedNotConfirmed`），绝不谎报成功；
- 文件已在正确位置、数据库已同步；
- 抢走闸门的那次整库扫描会覆盖同样的两个目录，**结论只会更完整**；
- 绝不为了迁就「扫描没跑成」而把文件搬回去。

⇒ 这个窗口**不是数据损坏面**，而是一条需要如实说出来的「未能确认」。

---

## 五、测试结果

### 5.1 定向测试

| 范围 | 命令过滤 | 结果 |
|---|---|---|
| 工作流 + 统计 | `FullyQualifiedName~FileMoveWorkflowTests\|FullyQualifiedName~DatabaseStatisticsTests` | **17 / 17 通过**（510 ms） |
| UI 移动 | `FullyQualifiedName~FileMoveUiTests` | **4 / 4 通过**（988 ms） |
| 移动服务（既有） | `FullyQualifiedName~FileMoveServiceTests` | **27 / 27 通过**（948 ms） |
| 施工期间累计定向 | `FileMoveWorkflowTests\|FileMoveServiceTests\|DatabaseStatisticsTests\|LocalScanTests` | **58 / 58 通过** |

### 5.2 全量

| 项 | 基线（本轮开工前） | 本轮之后 | 结果 |
|---|---|---|---|
| **Core** | 657 | **666**（+9：8 条工作流 + 1 条局部扫描不跑 ANALYZE） | **666 / 666 通过**，11 s |
| **UI** | 177 | **181**（+4） | **181 / 181 通过**，1 m 6 s |
| **Build** | — | — | **0 个警告 / 0 个错误**（`--no-incremental` 全量重编） |

> 本轮开工前曾出现一次 `Core 665 / 666`，唯一失败是 `TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry`（`Expected 190380 / Actual 190381`）。
> 该条在本次最终全量中**通过**（666/666）。施工期间做过**决定性实验**：把 `AudioScanService` 的 `if (isFullLibrary)` **临时改回 `if (true)`**（即恢复本轮之前的 ANALYZE 行为），同一对测试**仍然 +3 失败** ⇒ 证明它**与本轮改动无关**，属于这台机器的既有环境性缺陷（回收站**绝对计数**受别的进程干扰，几分钟自己涨 100+）。实验后已恢复。
> **未使用任何「跳过断言」或「放宽保护」来换取通过。**

### 5.3 需求 §五 14 项对照

| # | 要求 | 对应测试 | 状态 |
|---|---|---|---|
| ① | 正常移动 | `Workflow_MovesTheFileAndConfirmsItWithALocalScan`、`Move_PutsTheFileAtTheTargetAndLeavesNothingBehind` | ✅ |
| ② | 源文件不存在 | `Move_IsRejected_WhenTheSourceIsMissingOnDisk`（Test 13） | ✅ |
| ③ | 目标文件已存在 | `Move_IsRejected_WhenTheTargetAlreadyExists`（Test 5）、`MovePlan_IsBlocked_WithTheCoreMessages` | ✅ |
| ④ | **同名不同内容** | 同 ③：`A/kick.wav`(512B/fill 7) → `B/kick.wav`(999B/fill 8)，断言 `TargetExists` + 目标**仍是 999 字节**（没被覆盖） | ✅ |
| ⑤ | 跨卷拒绝 | `Move_IsRejected_AcrossVolumes_WithTheDocumentedMessage`（Test 10） | ✅ |
| ⑥ | 跨库拒绝 | `Move_IsRejected_WhenTheTargetBelongsToAnotherLibrary`（Test 7）；「不在任何库内」见 `Move_IsRejected_WhenTheTargetIsOutsideEveryLibrary` + UI 的 `TargetNotInAnyLibrary` | ✅ |
| ⑦ | 移动失败时数据库不伪造成功 | `Move_WhenTheFileSystemMoveFails_WritesNothingToTheDatabase`、`Workflow_DoesNotScanAtAll_WhenTheFileSystemMoveFailed`、`Move_WhenTheMoverLiesAboutSuccess_TrustsTheDiskAndWritesNothing` | ✅ |
| ⑧ | 移动成功但同步失败能识别不一致 | `Move_WhenTheDatabaseSyncFails_KeepsTheFileAndReportsInconsistency`、`Workflow_ReportsInconsistency_AndDoesNotAutoScan_WhenDatabaseSyncFails` | ✅ |
| ⑨ | Hash 与元数据保留 | `Move_CarriesOverHashAndMetadataWithoutRecomputing`、`Move_ThenLocalScan_KeepsTheHashAndCreatesNoDuplicateRow` | ✅ |
| ⑩ | 局部扫描出错时不误标 MISSING | `Workflow_ReportsNotConfirmed_WhenTheLocalScanIsIncomplete`（+ 取消 / 起不来两条）+ `LocalScanTests` | ✅ |
| ⑪ | 移动前后文件计数与路径正确 | `Move_MarksTheOldRecordMissingAndCreatesTheNewOne`、`Move_TouchesOnlyTheTwoPathsInvolved` | ✅ |
| ⑫ | 音效包关系缓存失效并刷新 | `Move_RefreshesThePackageRelationshipCache`（+ 反面 `Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed`） | ✅ |
| ⑬ | 移动期间扫描无法进入冲突状态 | `Move_IsRejected_WhileAScanHoldsTheGate`（Test 24）、`Scan_DoesNotStart_WhileAFileOperationHoldsTheGate`（Test 23）、`Gate_IsReleasedAfterAScanCompletes` | ✅ |
| ⑭ | 局部扫描不触发全库 Hash / 全表聚合 | `LocalScan_DoesNotRefreshQueryStatistics` | ✅ |

> **注（⑫ 的夹具设计）**：单纯把文件搬走**不会**改变跨包重复对数（内容没变、父目录变了）。所以 `Move_RefreshesThePackageRelationshipCache` 的夹具是让搬家把重复组**收进同一个包**：`Move/PackA/{x.wav,y.wav}`（同内容 fill=1）+ `Move/PackB/z.wav`（同内容）⇒ 1 对；把 `z.wav` 搬进 `PackA` ⇒ 0 对。

---

## 六、RED-CHECK 结果（六项，全部按预期变红，之后全部恢复）

对每条关键安全行为，**临时撤掉它对应的保护**，确认测试真的变红，再恢复。

| # | 撤掉的保护 | 变红的测试 | 观察到的值 |
|---|---|---|---|
| ① | `if (isFullLibrary)` → `if (true)` | `LocalScan_DoesNotRefreshQueryStatistics` | `sqlite_stat1` 出现在表名单里 |
| ② | 整段删掉 `if (HasAnalyzed) AnalyzeAsync()` | `Move_RefreshesThePackageRelationshipCache` | `Expected: 0 / Actual: 1` |
| ③ | `if (HasAnalyzed)` → 无条件 `AnalyzeAsync()` | `Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed` | `Expected: False / Actual: True` |
| ④ | `MovedButNotSynced => MovedNotSynced` → `MovedNotConfirmed` | `Workflow_ReportsInconsistency_AndDoesNotAutoScan_WhenDatabaseSyncFails` | `Expected: MovedNotSynced / Actual: MovedNotConfirmed` |
| ⑤ | `if (!move.Succeeded)` → `if (!move.FileWasMoved)` | 同上 | `Expected: MovedNotSynced / Actual: Moved` |
| ⑥ | `if (scan.IsFullyConfirmed)` → `if (true)` | `…WasIncomplete` / `…WasCancelled` / `…CouldNotStart` **三条同时红** | `Expected: MovedNotConfirmed / Actual: Moved` |

**恢复后校验：**

- `grep -rn "RED-CHECK\|决定性实验\|临时恢复" src/ tests/ --include=*.cs` ⇒ **空**（没有把临时状态留在代码里）；
- 重新编译 ⇒ **0 警告 0 错误**；
- 全量测试 ⇒ Core **666/666**、UI **181/181**。

> RED-CHECK ⑥ 在变异期间还产生了一条 `warning CS0162: 检测到无法访问的代码`——**那是变异本身造成的临时状态，已随恢复消失**，不是遗留问题。

---

## 七、正式数据库前后基线（**完全一致**）

用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`，只读）核对 `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db`：

| 项 | 开工前 | 施工后 | 结论 |
|---|---|---|---|
| 文件大小 | 372,097,024 B | **372,097,024 B** | 一致 |
| `user_version` | 2 | **2** | 一致（**未改 Schema**） |
| 用户表 | `Files` / `Libraries` / `Operations`（3 张） | **同** | 一致 |
| 索引 | 7 | **7**（`IX_Files_FileHash` / `IX_Files_LibraryId` / `IX_Files_Status` / `IX_Operations_BatchId` / `IX_Operations_OperatedTime` / `UX_Files_LibraryId_FullPath` / `UX_Libraries_RootPath`） | 一致 |
| `Libraries` | 5 | **5** | 一致 |
| `Files` | 537,953 | **537,953** | 一致 |
| `Operations` | 142 | **142** | 一致（**未被任何测试写入**） |
| `sqlite_stat1` | 存在 | **存在** | 一致 |
| v2 关键列 | `Files.Bitrate` / `Operations.FileCount` | **都有** | 一致 |

⇒ **正式库没有被本轮施工污染，一个字节都没变。**

**没有对正式音效库文件执行任何真实移动 / 删除 / 批量修改。**

---

## 八、回收站新增归属与临时产物清理结果

### 8.1 方法（为什么不看绝对数量）

本机常有别的项目在反复构建，回收站**总数几分钟自己涨 100+**。所以判据只有一条：**读 `$I` 里内嵌的原始路径，按归属前缀过滤**。脚本 `.workbuddy-ai` 之外的一次性核验脚本 `E:\Temp\step3-rc-check.py`（**全程只读**：只 `open(..., "rb")` 与 `os.scandir`）。

### 8.2 覆盖整轮施工的时间窗（最近 3 小时）

| 项 | 值 |
|---|---|
| `$I` 总数（全盘） | 191,156 |
| 最近 3 小时新增 | 1,229 |
| 落在监视前缀（`E:\Temp` / `E:\WorkBuddy Ai\SoundCleaner`）下 | **1,207** |
| 属于其它项目 | 22（`E:\WEN Audio Bus Data\*`、`E:\WorkBuddy Ai\2026-10-07-22-45-20\m5test|m5evidence\*`） |
| **不可读的 SID 目录** | **2**（`…-1001`、`…-500`，均 `WinError 5 拒绝访问`）—— **如实列出，未静默跳过** |

**1,207 条的互斥分类：**

| 类别 | 条数 | 归属 |
|---|---|---|
| ① 项目 `obj/`、`bin/` 构建中间产物 | **746** | 构建产物 |
| ② `E:\Temp\WENSoundCleanerTests\*`（测试临时目录） | **329** | 见 8.3 |
| ③ `E:\Temp\MSBuildTemp*` | **40** | MSBuild 工具链 |
| ④ `E:\Temp\VBCSCompiler\*` | **36** | Roslyn 编译器服务 |
| ⑤ `E:\Temp\__PSScriptPolicyTest_*` | **14** | PowerShell 策略探针 |
| ⑥ `E:\Temp\codebuddy-safe-delete-bulk\*` | **3** | 工具链 |
| ⑦ `E:\Temp\<短随机名>` | **30** | 工具链临时目录 |
| ⑧ WPF `WENSoundCleaner.App_*_wpftmp.csproj` | **9** | 构建中间产物（直接落在项目目录） |
| **合计** | **1,207** | |

② 的互斥细分（**329** 条）：

| 子类 | 条数 | 来源 |
|---|---|---|
| `test.db-journal` | **115** | `TestEnvironmentCleanupTests.TempDatabase_UsesMemoryJournal_AndCreatesNoJournalFileMidTransaction` 的**对照组**（该测试**故意**用 `journalMode="delete"` 来证明前一条 `Assert.Empty` 不是恒真的空断言 —— 见该测试第 63–77 行的注释） |
| `fake-recycle-bin\$I…/$R…` | **51** | `RestoreFixture` / `Stage9Fixture` / `DuplicateFixture` / `Stage9UiTests` 造的**伪回收站条目**，用于测试恢复逻辑 |
| `doomed`（含 `\doomed\`） | **36** | `LocalScanTests` —— 故意让文件消失以测试 `MISSING` 路径 |
| `.wav` 合成音频 | **112** | 各类测试直接 `File.Delete` 掉的合成音频（本机 `File.Delete` **被安全软件挂钩到回收站**） |
| 其它 | **15** | 同上 |

### 8.3 决定性实验：**本轮新增/改动的测试产生 0 条项目测试产物**

记下时刻，**只跑本轮新增/改动的测试**（`FileMoveWorkflowTests` 8 + `DatabaseStatisticsTests` 9 + `FileMoveUiTests` 4 = **21 条**），再数这段时间窗内新增的条目：

```
cutoff 之后新增 $I 总数 : 4
其中落在监视前缀下      : 4
  00:20:25  ★监视前缀  E:\Temp\MSBuildTempqgcdxbmv.jjm
  00:20:32  ★监视前缀  E:\Temp\MSBuildTempn0uhoo55.crj
  00:20:32  ★监视前缀  E:\Temp\MSBuildTempc2umab4u.cr3
  00:20:37  ★监视前缀  E:\Temp\by9o3aak
```

⇒ **`E:\Temp\WENSoundCleanerTests\` 下 0 条、`test.db-journal` 0 条**，只有 3 条 MSBuild 临时文件 + 1 条工具链临时目录（都是 `dotnet test` 自己建/删的，与项目代码无关）。

**结构上的印证**：这 3 个新测试文件里**没有任何删除或回收站 API**：

```
### tests/.../FileMoveWorkflowTests.cs        （无任何删除/回收站 API）
### tests/.../FileMoveUiTests.cs              （无任何删除/回收站 API）
### tests/.../FileMoveFixture.cs              （无任何删除/回收站 API）
### tests/.../DatabaseStatisticsTests.cs      （无任何删除/回收站 API）
```

### 8.4 单文件移动本身**不产生**回收站条目 —— 已验证

需求 §六 第 1 条。移动走 `File.Move`（同卷 rename），**不经过任何 shell 删除 API**。

实验（只跑 `FileMoveServiceTests` 27 条，其中包含 4 条真正执行移动的用例）：

```
cutoff 之后新增 $I 总数 : 3
  00:20:44  ★监视前缀  E:\Temp\WENSoundCleanerTests\scan-94c8d6ef...\A\kick.wav   ← 唯一一条测试产物
  00:20:45  ★监视前缀  E:\Temp\MSBuildTemp0dh403m0.kow
  00:20:45  ★监视前缀  E:\Temp\omx_txhh
```

唯一那条测试产物来自 `FileMoveServiceTests.cs:498` 的 **`File.Delete(source)`**（`Move_IsRejected_WhenTheSourceIsMissingOnDisk`，Test 13）—— 那是**为了让文件在磁盘上消失**而做的删除，**不是移动**。移动本身产生的条目 = **0**。

### 8.5 临时产物清理结果

- 所有测试临时目录（`E:\Temp\WENSoundCleanerTests\*`）由 `TempDirectory.Dispose()` → `RealDelete.DirectoryTree(Root)` 收尾，走 `FILE_FLAG_DELETE_ON_CLOSE`，**不产生回收站条目**。
- 测试数据库统一 `journal_mode = memory`，写事务**不在磁盘上建 journal**。
- 本轮核验脚本（`step3-rc-check.py` / `step3-rc-delta.py` / `step3-rc-classify.py`）全部**只读**，放在 `E:\Temp` 下，**不是**项目资产。
- **没有清空回收站，没有碰任何历史条目。** 正式数据库与用户真实音效库全程未被触碰。

### 8.6 已知残留（如实报告，**未擅自修改**）

`tests/WENSoundCleaner.Tests/FileMoveServiceTests.cs:498` 的 `File.Delete(source)` 在**本机**会落 1 条回收站条目/次（因为本机 `File.Delete` 被挂钩）。这是**上一轮（V1.6 Step 3 Core 实现）就已经存在**的测试，不是本轮引入的。

- 影响：1 条/次运行；相对 19 万条历史积压可忽略。
- 未修改的理由：要消除它需要给 `RealDelete` 增加一个**文件级**公开方法（现有 `RealDelete` 只有 `DirectoryTree`，文件删除是 `private`），而 `RealDelete` 是 Plan B 的交付物、带自己的护栏测试。**本轮范围是「移动工作流」，不宜顺手改 Plan B 的交付物。**
- 可选修法（若需要）：把 `RealDelete.DeleteFile` 提升为 `public static void File(string path)`，第 498 行改为 `RealDelete.File(source);` —— 语义完全不变（文件仍然从磁盘消失），但不再进回收站。

---

## 九、尚未完成的边界（明确列出，**不是缺陷**）

### 9.1 UI 边界

- **只支持「单文件移动」**，且**只从文件列表里选**。没有多选、没有批量移动、没有拖拽。
- **目标目录只能用文件夹选择对话框指定**，不能输入路径、不能在界面上新建文件夹。
- **不做重命名**：目标文件名一律沿用源文件名。
- 按钮可用性 `CanMoveSelectedFile` 只是**界面上的**便利（少走一步），**不构成任何安全保证** —— 真正能不能搬由 Core 的 12 条校验决定，且那 12 条会在动手前全部重跑。
- `FileMoveUiTests.MoveButton_IsEnabledOnlyWhenARowAndALibraryAreSelected` **刻意不测**「扫描时按钮变灰」：`IsScanning` 是私有 setter，只能靠时序窗口驱动，而仓库刚为此付过代价（见 `.workbuddy-ai/ui-timing-stability-report.md`）。该性质由 `FileMoveServiceTests.Move_IsRejected_WhileAScanHoldsTheGate` 在 Core 层守住。

### 9.2 撤销边界

- **移动没有撤销入口。** 需求 §一 明确把「移动撤销」排除在本轮之外。
- `FileMoveServiceTests.Move_DoesNotAppearAmongUndoableCleanups`（Test 27）**主动守住**这一点：移动不会被当成一次可撤销的清理操作。
- 目前能做的只有「再搬回去一次」（手工操作）。

### 9.3 并发边界

- **没有扩大锁的覆盖范围。** 审计结论：`OperationGate` 是**不可重入**的 `SemaphoreSlim(1,1)`，工作流若自己加锁包一层，内部的移动与扫描会双双拿不到锁。**加了必坏。**
- 工作流因此有「移动已结束、局部扫描未开始」的**短窗口**。后果被明确定义为「**未能确认**」，不是数据损坏（§4.5）。
- 闸门只有 `ScopeScan` / `ScopeFileMove` 两个 Scope。**Hash / 清理 / 合并都没有纳入统一闸门** —— 本轮**只做了判断，没有扩大范围**（需求 §四 明确要求「不得未经审计就扩大」）。
- 既有约束「界面不应同时提供『移动』和『合并』两个按钮」**已被结构性满足**：`MoveFileButton` 在文件列表面板里；合并要走 `Stage9View → MergeWindow` 模态窗口，两者不可能并发。
- **多实例无保护**（G6）：两个进程同时操作同一份数据没有跨进程互斥。**本轮未处理。**

### 9.4 异常处理边界

- 界面绝不允许因一次移动而崩掉：`RunMoveAsync` 的 `catch` 把任何异常变成一句可看的提示 + `MoveStatusText`（Core 承诺不抛，这是最后一道保险）。
- `FileMoveWorkflow.ExecuteAsync` 本身**不抛异常**，任何一步出问题都变成一个带原因的 `FileMoveWorkflowResult`。
- **未处理**：磁盘中途拔出、目标目录被并发删除、权限在移动过程中变化、`File.Move` 之后但写库之前进程被杀（`MovedNotSynced` 能**报告**这种不一致，但**不会自动修复**）。

### 9.5 其它已知未动项（勿碰）

- `FileMoveService.cs:256-259` 的 `TargetExtensionNotSupported` 仍有**测试覆盖缺口**（上一轮已记录，本轮未处理）。
- `CreatedTime` 语义丢失（G7）—— 本轮未处理。
- `NotSynced` 不落库（G4，`SyncDatabase` 不用事务）—— 本轮未处理。
- 历史约 19 万条回收站积压 —— 需求 §一 明确「不清空回收站、不碰历史条目」，**未处理**。
- **本机蓝屏** —— 用户已明确「暂缓排查」，本轮未处理。

---

## 附：本轮交付物清单

| 类型 | 路径 |
|---|---|
| 施工前审计 | `.workbuddy-ai/step3-pre-construction-audit.md` |
| **本报告** | `.workbuddy-ai/step3-construction-report.md` |
| 新增源码 | `src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs` |
| 新增测试 | `tests/WENSoundCleaner.Tests/FileMoveWorkflowTests.cs`、`tests/WENSoundCleaner.UiTests/FileMoveUiTests.cs` |
| 修改（7 个） | `AudioScanService.cs`、`AppServices.cs`、`MainViewModel.cs`、`MainWindow.xaml`、`MainWindow.xaml.cs`、`FileMoveFixture.cs`、`DatabaseStatisticsTests.cs` |
| 一次性核验脚本（非项目资产，只读） | `E:\Temp\step3-rc-check.py`、`step3-rc-delta.py`、`step3-rc-classify.py` |
