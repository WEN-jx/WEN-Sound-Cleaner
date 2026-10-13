# WEN Sound Cleaner｜Step 3 R1 + R2 最小安全修复 · 施工与验收报告

- 日期：2026-10-11
- 范围：**只做 Step 3 的 R1（Core 层统一操作互斥）与 R2（UI 命令状态约束）**，不含任何 Step 4 / 5 内容
- 依据：《WEN Sound Cleaner｜Step 3 R1 + R2 最小安全修复施工单》（九部分）
- 全程只用临时目录 + 临时数据库 + 合成音频；**未碰正式音效库文件、未对正式库写入、未执行真实文件移动/删除、未清空回收站、未删历史条目**

---

## 一、R1 / R2 原问题是否真正关闭

| 问题 | 原状（施工前） | 现状 | 关闭？ |
|---|---|---|---|
| **R1-a** 闸门覆盖面太窄 | 全 `src/` 只有 `AudioScanService`（`ScopeScan`）与 `FileMoveService`（`ScopeFileMove`）取闸门。**Hash / 重复清理 / 音效包合并 / 补读 / 空文件夹清理【一个都不取】** | 五个操作全部在 Core 层取闸门，拿不到就**明确拒绝且一步都不走** | ✅ 关闭 |
| **R1-b** 「移动 → 局部扫描」之间有闸门空闲窗口 | 移动那一步取一次锁、扫描那一步取一次锁，两步之间锁是空的 | `FileMoveWorkflow` 开可嵌套作用域并**全程持闸**，内部两步变成嵌套获取，窗口被彻底关掉 | ✅ 关闭 |
| **R2-a** 四个命令的 `Can*` 与三个 `Start*Async` 守卫缺 `IsMovingFile` | 移动期间这些按钮仍然是亮的 | 全部补齐 | ✅ 关闭 |
| **R2-b** 「清理空文件夹」「合并音效包」住在别的视图模型里，完全不知道「移动」 | 移动期间这两个按钮仍然可点 | 由 `MainViewModel.IsMovingFile` 推送 `IsFileMoveInProgress`；`CanCleanEmptyFolders` / `CanMerge` 跟着灰 | ✅ 关闭 |
| **R2-c** §四.④「不能只靠按钮变灰」 | 事件处理器没有第二道守卫 | `MainWindow.xaml.cs` / `EmptyFolderView.xaml.cs` 各加**显式早返回 + 提示** | ⚠️ 代码已加，但**无自动化覆盖**（见 §十） |

**结论：R1、R2 的原问题本身已真正关闭，且每一条都有「撤掉就变红」的证据（§六）。**
但必须同时声明：**R2 的第三道守卫（两个事件处理器）没有自动化测试**，目前只靠代码审查保证 —— 见 §十。

---

## 二、操作互斥设计及实际调用链

### 2.1 设计：一个进程内闸门 + 可嵌套作用域

- 生产环境 `AppServices.Create` 只造**一个** `OperationGate`，发给 Scanner / Hasher / Cleanup / EmptyFolderCleanup / Merge / MetadataBackfill / Move / Workflow。**各造各的闸门等于完全没有互斥，而且不会报错。**
- 闸门是**非阻塞**的（`SemaphoreSlim.Wait(0)`）：拿不到就如实返回「另一个任务正在进行中」，**绝不排队等**（扫描动辄几分钟，排队会让界面像死了一样）。
- **R1 的「最小架构调整」= 给 `OperationGate` 加一个可嵌套作用域**（`BeginNestedScope()`），**没有引入任何新的锁类型** —— 仍然只有那一个 `SemaphoreSlim`。

实现要点（`src/WENSoundCleaner.Core/Jobs/OperationGate.cs`）：

| 成员 | 作用 |
|---|---|
| `AsyncLocal<object?> _nestedToken` | 本异步流是否处在可嵌套作用域里（作用域**本身不占闸门**） |
| `object? _owner` | 此刻握着闸门的是哪个作用域的令牌（普通独立调用为 null） |
| `int _depth` | 获取层数：最外层置 1，嵌套获取逐层 +1，**归零才真正放行** |
| `BeginNestedScope()` | 开作用域，返回 `NestedScope`（`Dispose` 时把令牌清掉） |

`TryEnter(scope)` 的判据：

```
token = _nestedToken.Value
if (token != null && ReferenceEquals(Volatile.Read(ref _owner), token))
    → Interlocked.Increment(ref _depth); 直接返回租约   // 嵌套获取：不碰信号量、不改提示文字
else
    → _semaphore.Wait(0) 失败 ⇒ null；成功 ⇒ 写 _current/_owner/_depth
```

`Release()`：`if (Interlocked.Decrement(ref _depth) > 0) return;` 然后清 `_current` / `_owner` 并 `_semaphore.Release()`。

**为什么必须这样做**：闸门原本**不可重入**。所以 §三.2 明令禁止的「在 `FileMoveWorkflow` 外面再套一层现有 `TryEnter`」会让里面两个服务双双拿不到锁、**全部失败**。可嵌套作用域把「这是我自己人」和「这是另一个任务」区分开，于是「工作流全程持闸」与「内部服务照常自保」同时成立。

### 2.2 实际调用链（移动）

```
MainViewModel.RunMoveAsync
  ├─ IsMovingFile = true
  │    （⚠️ 顺序：先推 Stage9.IsFileMoveInProgress，再 OnPropertyChanged(IsMovingFile)）
  ├─ FileMoveWorkflow.ExecuteAsync(plan)
  │    ├─ _gate.BeginNestedScope()                        ← 开可嵌套作用域
  │    ├─ _gate.TryEnter(ScopeFileMove)                   ← 【工作流级独占】拿不到 ⇒ Rejected
  │    ├─ FileMoveService.ExecuteAsync
  │    │    └─ _gate.TryEnter(ScopeFileMove)              ← 嵌套获取（_owner == 本作用域令牌）
  │    ├─ AudioScanService.ScanAsync(两个父目录)           ← 局部扫描
  │    │    └─ _gate.TryEnter(ScopeScan)                  ← 嵌套获取
  │    └─ 退出作用域：嵌套租约逐层 -_depth，归零才 Release()
  └─ finally: IsMovingFile = false
```

### 2.3 其余五个操作的接入方式

各自在**工作方法最开头**取闸门，拿不到就返回一个**明确的拒绝结果**（而不是抛异常、也不是静默跳过）：

| 服务 | Scope 常量 | 拿不到时返回 |
|---|---|---|
| `AudioHashService.Run` | `ScopeHash` = "算 Hash" | `HashResult` + `JobStatus.Failed` + 说明 |
| `CleanupService.Execute` | `ScopeCleanup` = "清理重复文件" | `CleanupResult.Rejected(...)`（逐项 `Skipped`） |
| `MergeService.ExecuteAsync` | `ScopeMerge` = "合并音效包" | `MergeResult.Rejected(...)`（`WasRejected` / `Rejection`） |
| `AudioMetadataBackfillService.Run` | `ScopeBackfill` = "补读音频信息" | `MetadataBackfillResult` + `JobStatus.Failed` + 说明 |
| `EmptyFolderCleanupService.Execute` | `ScopeEmptyFolderCleanup` = "清理空文件夹" | `EmptyFolderCleanupResult.Rejected(...)`（逐项 `Skipped`） |

**构造参数一律不给默认值**（与 `FileMoveService` 风格一致）——「谁忘了传，谁就没有互斥保护，而且不会报错」，所以宁可让编译期挡住。`AudioScanService` 的 gate 参数**保留默认值**（避免破坏既有构造点）。

### 2.4 刻意**不**纳入闸门的（§三.7）

文件列表分页、重复摘要、音效包关系**分析**、库摘要、空文件夹**扫描** —— 全部只读，不写库、不动磁盘。把它们塞进闸门只会让无关的只读操作被白白阻塞。

---

## 三、所有操作的 Gate 覆盖表（施工后，以当前源码为准）

| 操作 | 是否使用 OperationGate | 是否可能与移动冲突 | 当前保护位置 |
|---|---|---|---|
| 全库扫描 | ✅ `ScopeScan` | ✅ | `AudioScanService.Run`；移动期间由 `FileMoveWorkflow` 的工作流级持闸挡住 |
| 局部扫描 | ✅ `ScopeScan`（**与全库共用同一把**） | ✅ | 同上（工作流内部那次是**嵌套获取**） |
| 文件移动 | ✅ `ScopeFileMove` | ✅ | `FileMoveWorkflow.ExecuteAsync`（工作流级）+ `FileMoveService.Execute`（嵌套获取） |
| Hash | ✅ `ScopeHash`（**R1 新增**） | ✅ | `AudioHashService.Run` |
| 重复清理 | ✅ `ScopeCleanup`（**R1 新增**） | ✅ | `CleanupService.Execute` |
| 音效包合并 | ✅ `ScopeMerge`（**R1 新增**） | ✅ | `MergeService.ExecuteAsync` |
| 补读 | ✅ `ScopeBackfill`（**R1 新增**） | ✅ | `AudioMetadataBackfillService.Run` |
| 空文件夹清理 | ✅ `ScopeEmptyFolderCleanup`（**R1 新增**） | ✅ | `EmptyFolderCleanupService.Execute` |
| 只读：文件列表 / 重复摘要 / 关系分析 / 库摘要 / 空文件夹扫描 | ❌ **刻意不纳入** | ❌ | ——（§三.7） |

---

## 四、UI 命令禁用和恢复机制

### 4.1 禁用（移动开始时）

`MainViewModel.IsMovingFile` 的 setter（**顺序是有意的**）：

```csharp
if (_isMovingFile == value) return;

Stage9.IsFileMoveInProgress = value;   // ① 先推派生状态
_isMovingFile = value;                 // ② 再赋值
OnPropertyChanged(nameof(IsMovingFile));// ③ 再广播
RaiseCommandStates();                  // ④ 最后刷新命令状态
```

| 层 | 落点 | 机制 |
|---|---|---|
| 三个直接命令 | `MainViewModel` | `CanStartScan` / `CanStartHash` / `CanRunCleanup` / `CanStartMetadataBackfill` 各加 `&& !IsMovingFile` |
| 住在别的视图模型里的两块 | `Stage9ViewModel.IsFileMoveInProgress`（setter 里转发给 `Packages`）与 `PackagePairViewModel.IsFileMoveInProgress` | `CanCleanEmptyFolders` / `CanMerge` 各加 `&& !IsFileMoveInProgress` |
| **直接调用路径**（§四.④） | `StartScanAsync` / `StartHashAsync` / `StartMetadataBackfillAsync` | 各自开头加 `IsMovingFile` 守卫 |
| **事件处理器**（§四.④） | `MainWindow.xaml.cs::ExecuteCleanupButton_Click`、`EmptyFolderView.xaml.cs::CleanEmptyFoldersButton_Click` | 显式早返回 + 一句明确提示 |
| **唯一真正说了算的** | Core 的 `OperationGate` | UI 禁用**只是第二层保护** |

**刻意不挡**：`CanAnalyze`（音效包关系分析）、`CanScanEmptyFolders`（空文件夹扫描）—— 只读，§三.7 禁止扩大锁范围去阻塞无关只读操作。

### 4.2 恢复（移动结束 / 失败 / 取消）

`RunMoveAsync` 的 `finally` 里 `IsMovingFile = false`（同样先推派生状态再广播），于是 `RaiseCommandStates()` 把所有 `Can*` 通知出去，`Stage9` / `Packages` 也同步恢复。**成功、失败、取消走的是同一个 `finally`**，不存在某条路径漏掉恢复。

### 4.3 布局

`MainWindow.xaml` **一行未改**（本轮 R2 只改视图模型与代码后置），未新增任何面板。

---

## 五、新增测试与确定性并发测试证据

### 5.1 `tests/WENSoundCleaner.Tests/OperationGateR1Tests.cs`（新文件，14 条）

逐条对应施工单 §五的 12 项要求：

| # | 测试 | 对应 §五 |
|---|---|---|
| ① | `WholeLibraryScan_IsRejected_WhileAMoveIsInProgress` | ① |
| ② | `Hash_IsRejected_WhileAMoveIsInProgress` | ② |
| ③ | `Cleanup_IsRejected_WhileAMoveIsInProgress` | ③ |
| ④ | `Merge_IsRejected_WhileAMoveIsInProgress` | ④ |
| ⑤ | `MetadataBackfill_IsRejected_WhileAMoveIsInProgress` | ⑤ |
| ⑥ | `EmptyFolderCleanup_IsRejected_WhileAMoveIsInProgress` | ⑥ |
| ⑦ | `OtherOperations_WorkAgain_AfterTheMoveCompleted` | ⑦ |
| ⑧a/b/c | `GateIsReleased_WhenThePlanCannotExecute` / `..._WhenTheFileSystemMoveFailed` / `Workflow_IsRejected_WhenAnotherTaskHoldsTheGate` | ⑧ |
| ⑨ | `LocalScan_InsideTheWorkflow_OnlyCoversTheTwoParentDirectories` | ⑨ |
| ⑩ | `LocalScan_InsideTheWorkflow_IsNotAWholeLibraryScan` | ⑩ |
| ⑪ | `Workflow_HoldsTheGateAcrossMoveAndScan_WithoutDeadlocking` | ⑪ |
| ⑫ | `NoOtherOperationTouchesTheSameFileRecords_WhileAMoveIsInProgress` | ⑫ |

### 5.2 确定性并发手段（**没有一处 `Thread.Sleep`**）

- `BlockingScanService`：实现 `IScanService`，用 **两个 `TaskCompletionSource`**（`Entered` / `Release()`）把工作流**钉在「移动已完成、局部扫描正在跑」那一刻** —— 那时工作流正握着闸门。`await blocker.Entered.WaitAsync(30s)` 是确定性的等待，不是猜时序。
- ⑪ 给了一个**明确的 30 秒超时**：如果可嵌套作用域失效，这一条会在 30 秒内失败，而不是永远转下去。
- R2 侧靠**订阅 `PropertyChanged`** 抓「移动刚开始」那一刻（`IsMovingFile` 的通知和它的取值是同一个字段，所以那一刻读到的是确定状态）。
- 全程只用 `TempDatabase` / `TempDirectory` / 合成音频；`GateExclusionFixture` 里 5 个服务**共用同一个 `OperationGate`**（生产环境的形状）。

### 5.3 `tests/WENSoundCleaner.UiTests/MoveCommandStateUiTests.cs`（新文件，4 条）

| 测试 | 守什么 |
|---|---|
| `DuringAMove_AllConflictingCommandsAreDisabled` | 移动一开始：四个 `Can*` 全灰；`Stage9.IsFileMoveInProgress` 为真、`CanCleanEmptyFolders` / `CanMerge` 灰；**直接调用三个 `Start*Async` 也真的没把任务跑起来** |
| `AfterAMove_CommandStatesAreRestored` | 移动结束后四个命令恢复可用、`IsFileMoveInProgress` 归假，且移动确实发生（源没了、目标在） |
| `EmptyFolderCleanup_IsBlocked_WhileAMoveIsInProgress` | 移动中「清理空文件夹」不可用，**而且直接调用也一个目录都不动**；只读的「扫描空文件夹」不挡 |
| `Merge_IsBlocked_WhileAMoveIsInProgress` | 移动中「合并音效包」不可用；只读的「分析」不挡 |

---

## 六、RED-CHECK 结果

**8 项变异，全部「撤掉 → 变红」，全部已恢复**（`grep -rn REDCHECK src/ tests/ tools/` ⇒ 无残留）。

| # | 撤掉什么 | 实测变红 |
|---|---|---|
| **RC-1** | `FileMoveWorkflow` 的工作流级持闸 | **7 条红**：①②③④⑤⑥⑫ |
| **RC-2** | `OperationGate.TryEnter` 的**嵌套获取分支** | **12 条红**（14 条里只有 ⑧a/⑧c 存活 —— 它们测的是「工作流拿不到闸门」，与嵌套无关，**这是对的**） |
| **RC-3** | `IsMovingFile` setter 里推 `Stage9.IsFileMoveInProgress` | **1 条红**：test1 L70 |
| **RC-4** | 四个 `Can*` 的 `!IsMovingFile` | **1 条红**：test1 L64（四者同机制，首个断言即失败） |
| **RC-5** | 只撤 `CanRunCleanup` 的 `!IsMovingFile` | **1 条红**：test1 L66 ← 证明这条断言真的有判别力 |
| **RC-6** | 三个 `Start*Async` 的 `IsMovingFile` 守卫 | **1 条红**：test1 L79「移动期间直接调 StartScanAsync 也绝不能真的把扫描跑起来」 |
| **RC-7** | `CanCleanEmptyFolders` 的 `!IsFileMoveInProgress` **+** `CleanEmptyFoldersAsync` 的早返回 | **2 条红**：test1 L71、test3 L148（**目录真的被删了**，`DeletedCount != 0`） |
| **RC-8** | `PackagePairViewModel.CanMerge` 的 `!IsFileMoveInProgress` | **1 条红**：test4 L191 |

### 6.1 RED-CHECK 顺带抓出的三个真问题（**已修**）

RED-CHECK 的价值不在于「确认测试是绿的」，而在于**它抓出了三条本来会永远绿的假证据**：

1. **R1 的 test ③ 曾经恒真。** 它原本用 `C:\nowhere\victim.wav`（一个根本不存在的路径）拼清理计划 —— 于是**无论闸门在不在**，清理都会因为「文件记录已经不存在」而跳过，四条断言条条恒真。RC-1 撤掉工作流持闸时，它**照样是绿的**。
   → 已改成按真实链路造数据：**真在磁盘上 + 真在库里有记录 + 内容确实相同**的一对重复文件，并补一条「拒绝理由必须是『另一个文件操作正在进行中』」的断言。改完再跑 RC-1，它**如期变红**。
   （同时踩到 `TempDirectory.CreateFile("D/keep.wav")` 拼出 `…\D/keep.wav` 而库里存的是 `…\D\keep.wav` 的坑 —— 必须 `PathHelper.Normalize`。）

2. **R2 的 `CanRunCleanup` 曾经恒假。** 夹具里两个文件用了不同的填充字节 ⇒ 根本没有重复组 ⇒ `Duplicates.CanCleanup` 恒为 `false` ⇒ 「移动中它是灰的」测的是「没东西可清」而不是「被移动挡住」。
   → 已把夹具改成两个内容相同的文件，并**先断言前置条件**（标记一组保留之后 `CanCleanup` 本来就是真的）。RC-5 证明改完真的有判别力。

3. **R2 的 `Assert.Null(StartScanResult)` 曾经恒真。** `StartScanAsync()` **启动成功时也返回 `null`**（null 的含义就是「启动成功」）—— 所以「返回 null」根本不能证明「被挡住了」。
   → 已改成**紧接着调用之后同步读一次 `IsScanning`**（该属性是在 `StartScanAsync` 内部同步置上的），读到 `true` 就说明它真的跑起来了。RC-6 证明改完真的有判别力。

### 6.2 顺带修掉的一处**产品代码顺序缺陷**

`ObservableObject.SetProperty` 的实现是「**先赋值 + 通知，再返回 `true`**」。所以下面这种写法是错的：

```csharp
if (SetProperty(ref _isMovingFile, value)) { Stage9.IsFileMoveInProgress = value; }
```

`IsMovingFile` 的通知**发在派生状态更新之前** ⇒ 任何订阅这条通知的代码（命令重新求值、状态栏、以后可能加的联动）都会看到一个「**移动已经开始了、可清理按钮还亮着**」的中间态。一次同步方法里的中间态虽然来不及重绘，但它是**可以观测到的**。
→ `MainViewModel.IsMovingFile` 已改成**先推 `Stage9.IsFileMoveInProgress`、再 `OnPropertyChanged(nameof(IsMovingFile))`**。RC-3 正是靠这条通知抓状态的。

---

## 七、Core / UI / Build 运行验证结果

按施工单 §七要求的顺序执行：

| # | 项目 | 命令 | 结果 |
|---|---|---|---|
| ① | 新增测试定向运行（R1） | `--filter FullyQualifiedName~OperationGateR1Tests` | **14 / 14 通过**（570 ms ~ 909 ms） |
| ① | 新增测试定向运行（R2） | `--filter FullyQualifiedName~MoveCommandStateUiTests` | **4 / 4 通过**（约 1 s） |
| ② | **Core 全量** | `dotnet test tests/WENSoundCleaner.Tests` | **680 / 680 通过**，0 失败，12 s |
| ③ | **UI 全量** | `dotnet test tests/WENSoundCleaner.UiTests` | **185 / 185 通过**，0 失败，1 m 13 s |
| ④ | **Build** | `dotnet build WENSoundCleaner.slnx --no-incremental` | **0 个警告 0 个错误**，exit=0，11.36 s |

对照基线：

| | 基线（2026-10-11 施工前） | 现在 | 增量 |
|---|---|---|---|
| Core | 666 | **680** | +14（`OperationGateR1Tests`） |
| UI | 181 | **185** | +4（`MoveCommandStateUiTests`） |
| Build 警告 | 0 | **0** | —— |
| Build 错误 | 0 | **0** | —— |

### 7.1 关于「回收站测试的环境性抖动」（施工单 §七 明确要求区分）

本轮 Core 全量**一次跑过、680/680 全绿**。但在同一会话的**前一次** Core 全量里，曾出现唯一一条失败：

```
TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry
Expected: 191339  Actual: 191341
```

**判定：外部进程干扰，不是测试自身失败，也不是 R1/R2 引起的。** 依据：

1. 该测试断言的是**回收站条目的绝对计数**。本机常有别的项目在构建，回收站总数几分钟能自己涨 100+（见 §九的实测：同一时间窗里 8 条来自**完全无关的另一个项目** `E:\WEN Audio Bus Data`）。
2. 本轮改动**没有触碰** `RealDelete`、`TempDatabase`、任何测试清理路径。
3. 决定性实验（§九.3）证明：本轮新增的 18 条测试跑完后，回收站里**只有 4 条**新增条目，**全部是 MSBuild / 工具链临时物**，`E:\Temp\WENSoundCleanerTests\` 下 **0 条**。

**没有忽略失败、没有跳过、没有放宽阈值。**

---

## 八、正式数据库只读基线

用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`，任何写入都会被 SQLite 直接拒绝）核对：

| 项目 | 基线 | 实测 | 一致？ |
|---|---|---|---|
| 文件大小 | 372,097,024 B | **372,097,024 B** | ✅ |
| `user_version` | 2 | **2** | ✅ |
| 用户表 | `Files` / `Libraries` / `Operations` | **完全相同** | ✅ |
| `Libraries` | 5 行 | **5 行** | ✅ |
| `Files` | 537,953 行 | **537,953 行** | ✅ |
| `Operations` | 142 行 | **142 行** | ✅ |
| 索引数量 | 7 | **7**（`IX_Files_FileHash` / `IX_Files_LibraryId` / `IX_Files_Status` / `IX_Operations_BatchId` / `IX_Operations_OperatedTime` / `UX_Files_LibraryId_FullPath` / `UX_Libraries_RootPath`） | ✅ |
| v2 关键列 | `Files.Bitrate` / `Operations.FileCount` | **都有** | ✅ |

**正式库结构完全不变，`Operations` 未被测试写入。**

---

## 九、回收站新增条目及归属

### 9.1 本会话整段时间窗（2026-10-11 22:40 → 23:22），共 1009 条

⚠️ **绝对计数不能当判据** —— 只能按 `$I` 里内嵌的**原始路径**过滤归属。⚠️ 有 **2 个 SID 目录读不到**（`…-1001`、`…-500`，`WinError 5 拒绝访问`），**存在假阴性可能，此处如实声明**。

| 归属 | 条数 | 说明 |
|---|---|---|
| ① 测试临时目录 `E:\Temp\WENSoundCleanerTests\…` | **158** | 测试自己建的临时物（含测试用假回收站里的 `$R*.wav`、部分 `test.db-journal`） |
| ② SQLite `.db-journal` | 0 | 都被归入 ①（路径就在测试临时目录下） |
| ③ 项目构建产物 `bin/` `obj/` | **723** | `--no-incremental` 全量重建会覆盖/删除它们 |
| ④ `E:\Temp` 下的 MSBuild / VBCSCompiler 临时物 | **106** | 构建工具链 |
| ⑤ 项目目录下的 `*_wpftmp.csproj` | **14** | WPF 构建时生成的临时工程文件 |
| ⑥ 其它 | **8** | **全部是另一个项目** `E:\WEN Audio Bus Data\settings.json` / `settings.backup.json` ⇒ 与本轮毫无关系，正好说明绝对计数为什么不能用 |

**没有一条来自正式音效库目录。** 回收站**没有被清空**，**历史条目一条未删**。

### 9.2 决定性实验：**本轮新增的 18 条测试自己**往回收站倒了什么？

- 记下时刻：`2026-10-11 23:24:28`
- **只跑** `OperationGateR1Tests`（14 条）+ `MoveCommandStateUiTests`（4 条），两条全绿
- 数时间窗内新增 `$I`：

| 结果 | 条数 |
|---|---|
| 时间窗内新增条目总数 | **4** |
| 其中 `E:\Temp\MSBuildTemp*` / `E:\Temp\7tjyyrr6`（工具链临时物） | **4** |
| **`E:\Temp\WENSoundCleanerTests\` 下的条目** | **0** |
| 正式音效库目录下的条目 | **0** |

**结论：本轮新增测试自身不往回收站倒任何东西。**（上表 ① 那 158 条来自既有测试的清理路径，与本轮改动无关；本轮没有触碰任何测试清理代码。）

---

## 十、剩余风险与未解决问题

按「会不会造成数据损坏」排序：

### 10.1 有真实缺口，但目前**不构成数据损坏面**

1. **两个事件处理器的显式守卫没有自动化覆盖。** `MainWindow.xaml.cs::ExecuteCleanupButton_Click` 与 `EmptyFolderView.xaml.cs::CleanEmptyFoldersButton_Click` 的早返回守卫（§四.④）只能靠**代码审查**保证 —— 要自动化覆盖需要真的 `Show()` 窗口并模拟点击。**但它们不是唯一防线**：Core 的闸门会在这些路径上独立拒绝。
2. **`FileMoveWorkflow` 的 `ScanThrew` 分支（局部扫描抛异常）仍无测试。** 该分支返回 `MovedNotConfirmed`（文件已搬好、库已同步，只是没被独立印证），**不会误标 MISSING**。
3. **`FileMoveService.TargetExtensionNotSupported` 仍无测试**（Step 2 遗留）。
4. **没有真实多线程压力测试。** 本轮证明互斥用的是**确定性暂停点**（`TaskCompletionSource`），不是「起十个线程抢」。这在逻辑上更强（可复现），但没有覆盖 OS 级调度的极端交错。

### 10.2 架构边界（本轮**刻意未扩大范围**）

5. **闸门仍是进程内的** ⇒ **多实例之间没有跨进程保护**。两个程序实例各自持一把自己的锁，会互相看不见。要修需要跨进程锁（命名 Mutex / 文件锁），属于**扩大架构改动**，按施工单要求**立即暂停并报告**，不擅自施工。
6. **闸门是非阻塞的**：移动期间用户点别的操作会看到「另一个任务正在进行中」，**不会排队等**。这是刻意的设计（扫描几分钟，排队会让界面像死了），但如果用户期望「点一下等它自动开始」，需要产品决策。
7. **可嵌套作用域目前只有 `FileMoveWorkflow` 一处在用。** 如果将来有人**绕过 `BeginNestedScope`** 直接在别处 `TryEnter`，会正常被挡（这是对的）；但如果有人**误在别处开了嵌套作用域再持闸**，可能意外延长持闸时间。建议：新增使用点时在代码评审里显式确认。
8. **文件正好在库根时**，`ScanScope.IsFullLibrary` 会为真 ⇒ 移动后的「局部扫描」**退化成整库扫描 + 全表 `ANALYZE`**。**不会误标 MISSING**，只是范围被放大（性能面）。

### 10.3 已知残留（**未擅自修改**）

9. `tests/WENSoundCleaner.Tests/FileMoveServiceTests.cs:498` 的 `File.Delete(source)` 在本机**每次落 1 条回收站条目**。消除需要给 `RealDelete` 加一个**文件级**公开方法（现在只有 `DirectoryTree`），而 `RealDelete` 是 Plan B 的交付物且自带护栏 ⇒ 不宜顺手改。
10. 一次移动完成后界面刷新会**无条件跑一次全表 `GROUP BY FileHash`**（`RefreshAfterMoveAsync` → `Duplicates.RefreshAsync`）。**性能面，非损坏。**
11. 本机**内存子系统在 DOCP/XMP 3600MHz 下不稳定**（`bsod-diagnosis-report.md`，硬件层，非本项目代码）。用户已「暂缓排查」⇒ **期间大规模磁盘 IO 测试的「通过次数」不宜作强证据**。

---

## 附：本轮改动文件清单（无 `.git`，用清单代替 `git diff`）

### 产品代码（Core）

| 文件 | 改动 |
|---|---|
| `src/WENSoundCleaner.Core/Jobs/OperationGate.cs` | **R1 核心**：新增 5 个 Scope 常量；`AsyncLocal` 令牌 + `_owner` + `_depth`；`TryEnter` 加嵌套获取判据；`Release()` 改为层数归零才放行；新增 `BeginNestedScope()` + `NestedScope`；类注释整段重写 |
| `src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs` | 新增 `OperationGate` 构造参数；`ExecuteAsync` 开头开作用域 + 工作流级持闸；新增 `FileMoveWorkflowMessages.AnotherTaskRunning`；类注释重写 |
| `src/WENSoundCleaner.Core/Hashing/AudioHashService.cs` | 新增 gate 参数（无默认值）+ `ScopeHash` 闸门 |
| `src/WENSoundCleaner.Core/Metadata/AudioMetadataBackfillService.cs` | 新增 gate 参数 + `ScopeBackfill` 闸门 |
| `src/WENSoundCleaner.Core/Cleanup/CleanupService.cs` | 新增 gate 参数 + `ScopeCleanup` 闸门 |
| `src/WENSoundCleaner.Core/Cleanup/CleanupResult.cs` | 新增 `Rejected(plan, batchId, message)` 工厂 |
| `src/WENSoundCleaner.Core/Directories/EmptyFolderCleanupService.cs` | 新增 gate 参数 + `ScopeEmptyFolderCleanup` 闸门 |
| `src/WENSoundCleaner.Core/Directories/EmptyFolderCleanup.cs` | 新增 `EmptyFolderCleanupResult.Rejected(...)` |
| `src/WENSoundCleaner.Core/Merge/MergeService.cs` | 新增 gate 参数 + `ScopeMerge` 闸门 |
| `src/WENSoundCleaner.Core/Merge/MergeResult.cs` | 新增 `Rejection` / `WasRejected` / `Rejected(...)`；`Succeeded` 判据收紧 |

### 产品代码（App）

| 文件 | 改动 |
|---|---|
| `src/WENSoundCleaner.App/Services/AppServices.cs` | 把同一个 `OperationGate` 发给 5 个新服务 + `FileMoveWorkflow` |
| `src/WENSoundCleaner.App/ViewModels/MainViewModel.cs` | `IsMovingFile` setter 改为**先推派生状态再广播**；4 个 `Can*` 加 `!IsMovingFile`；3 个 `Start*Async` 加守卫 |
| `src/WENSoundCleaner.App/ViewModels/Stage9ViewModel.cs` | 新增 `IsFileMoveInProgress`（转发 `Packages`）；`CanCleanEmptyFolders` 加条件；`CleanEmptyFoldersAsync` 加早返回 |
| `src/WENSoundCleaner.App/ViewModels/PackagePairViewModel.cs` | 新增 `IsFileMoveInProgress`；`CanMerge` 加条件 |
| `src/WENSoundCleaner.App/MainWindow.xaml.cs` | `ExecuteCleanupButton_Click` 加显式早返回守卫 |
| `src/WENSoundCleaner.App/EmptyFolderView.xaml.cs` | `CleanEmptyFoldersButton_Click` 加显式早返回守卫 |

> `MainWindow.xaml` **未改动**（§四.⑦ 保持现有布局）。

### 测试与工具（构造点适配 + 新增）

- **新增测试文件**：`tests/WENSoundCleaner.Tests/OperationGateR1Tests.cs`（14 条）、`tests/WENSoundCleaner.UiTests/MoveCommandStateUiTests.cs`（4 条）
- **适配新构造参数**（共 15 个文件）：`FileMoveFixture` / `ScanFixture` / `Stage9Fixture` / `CleanupFixture` / `RestoreFixture` / `RestoreServiceTests` / `MergeServiceTests` / `AudioMetadataBackfillServiceTests` / `FileMoveWorkflowTests` / `RecycleBinRestoreRuntimeTests` / `RestoreRuntimeWalkthroughTests` / `MergeUiTests` / `Stage9RelationshipUiTests` / `tools/…/Program.cs` / `Stage7Verification` / `Stage8Verification` / `Stage92Verification`

### 临时物清理

本轮在 `E:\Temp` 下自建的 **26 个文件**（`.trx` 结果文件、输出文本、两个分析脚本）已全部用**「永久删除」方式**（`os.open(..., os.O_TEMPORARY)`，即 `FILE_FLAG_DELETE_ON_CLOSE`，**不经过回收站**）清除：`26 / 26 删除成功，0 失败，0 残留`。

**核验**：清理动作（23:26:21）之后的时间窗内只出现 4 条新增回收站条目，全部是 `E:\Temp\1eyzu0ex` / `E:\Temp\7xq2hyxe` / `E:\Temp\lojv_cf0` / `E:\Temp\k9lrtduu` 这种 `<8 位随机名>` 的**工具链临时物**（与 §9.1 的 ④ 同一模式），**与被删的 26 个文件无一对应** ⇒ 永久删除方式确实**没有新增任何回收站条目**。

---

## 结论

**R1、R2 按最小安全修复完成。** 原问题（闸门覆盖面太窄 + 移动/扫描之间的空闲窗口 + UI 命令状态缺失）**已真正关闭**，并逐条拿到「撤掉就变红」的证据。Core 680/680、UI 185/185、Build 0 警告 0 错误、正式库基线完全一致。

**RED-CHECK 额外抓出并修掉了 3 处「本来会永远绿的假证据」和 1 处产品代码顺序缺陷** —— 这比「测试全绿」本身更有价值。

**未扩大施工范围。** 唯一真正需要扩大架构改动的是「多实例跨进程保护」（§十.5），已按施工单要求**在此暂停并报告**，未擅自施工。
