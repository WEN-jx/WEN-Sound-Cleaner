# WEN Sound Cleaner · Stage 7 完成报告

> 已确认的重复文件清理 → Windows 回收站
> 版本 `0.5.0` · Stage 7 · 永不永久删除，永不自动决定

---

## 1. 修改的文件

| 文件 | 改了什么 |
|---|---|
| `src/WENSoundCleaner.Core/AppInfo.cs` | 版本 `0.4.0` → `0.5.0`，Stage 描述更新 |
| `src/WENSoundCleaner.Core/Database/SqliteTime.cs` | 新增 `TruncateToMilliseconds`（扫描与清理共用同一个时间截断口径） |
| `src/WENSoundCleaner.App/Services/AppServices.cs` | 组合根注入 `IRecycleBinService`，暴露 `RecycleBin` / `Cleanup`；新增 `Create(paths, recycleBin)` 重载供测试注入假实现 |
| `src/WENSoundCleaner.App/ViewModels/DuplicateViewModel.cs` | 新增清理状态机：`CanCleanup` / `CanCancelCleanup` / `BeginCleanupAsync` / `AbandonCleanup` / `RunCleanupAsync` / `CancelCleanup` / `PruneKeepSelectionAsync`，以及 `CleanupStatusText` / `CleanupProgressText` / `CleanupProgressValue` / `CleanupProgressIndeterminate` |
| `src/WENSoundCleaner.App/MainWindow.xaml` | 中栏新增「清理（Stage 7）」面板：`执行清理` / `取消清理` / 状态文字 / 进度条；**进度条绑定显式写 `Mode=OneWay`** |
| `src/WENSoundCleaner.App/MainWindow.xaml.cs` | 新增两个**纯事件转发**：`ExecuteCleanupButton_Click` / `CancelCleanupButton_Click`。**没有新增任何业务逻辑、没有一行 SQL** |
| `tests/WENSoundCleaner.Tests/TempDirectory.cs` | 补显式 `using System.IO;`（这个文件被 link 进 WPF 测试项目，`UseWPF=true` 会去掉 `System.IO` 的隐式 using） |
| `tests/WENSoundCleaner.UiTests/WENSoundCleaner.UiTests.csproj` | link 编译 `TempDirectory.cs` |
| `tests/WENSoundCleaner.UiTests/StaTestHost.cs` | **⭐ 显式安装 `DispatcherSynchronizationContext`**（见 §21 修复 3） |
| `tests/WENSoundCleaner.UiTests/MainWindowSmokeTests.cs` | 新增「未选保留时执行清理按钮必须禁用」；把「界面没有删除入口」改成**更强**的断言（见 §4） |
| `tests/WENSoundCleaner.UiTests/DuplicateFixture.cs` | 补 `StatusOfPath` / `HashOfPath` / `SizeOfPath` / `AllOperations()` 等只读查询辅助 |
| `tools/WENSoundCleaner.Benchmarks/Program.cs` | 新增 `--mode stage7` 路由；**加固 `TryDeleteDirectory`**（见 §21 修复 4） |

## 2. 新增的文件

| 文件 | 作用 |
|---|---|
| `src/WENSoundCleaner.Core/Cleanup/IRecycleBinService.cs` | 把文件送进回收站的**唯一能力接口**（Core 不认识任何 Windows API） |
| `src/WENSoundCleaner.Core/Cleanup/ICleanupService.cs` | 清理契约：`ProgressInterval` / `BatchSize` / `BuildPlanAsync` / `ExecuteAsync` |
| `src/WENSoundCleaner.Core/Cleanup/CleanupRequest.cs` | 一次清理请求：只装用户的「保留」选择（`Dictionary<SHA-256, Files.Id>`） |
| `src/WENSoundCleaner.Core/Cleanup/CleanupPlan.cs` | **只读**计划：`CleanupPlanItem` / `CleanupPlanGroup` / `SkippedCleanupGroup` / `CleanupPlan` |
| `src/WENSoundCleaner.Core/Cleanup/CleanupResult.cs` | 结果：`CleanupItemOutcome`（成功 / 失败 / 跳过 / 未处理）+ 逐文件结果 + **实际**释放空间 |
| `src/WENSoundCleaner.Core/Cleanup/CleanupProgress.cs` | 进度快照（沿用扫描 / Hash 的节流模式） |
| `src/WENSoundCleaner.Core/Cleanup/RecycleBinResult.cs` | 回收站结果 + `RecycleFailureKind` 分类 + `ClassifyException`（异常 → 中文原因的**唯一实现**） |
| `src/WENSoundCleaner.Core/Cleanup/CleanupService.cs` | 实现本体：`BuildPlan`（只读）+ `Execute`（逐文件 8 道闸门） |
| `src/WENSoundCleaner.Core/Database/OperationTypes.cs` | **唯一**操作类型常量 `MoveToRecycleBin = "MOVE_TO_RECYCLE_BIN"` |
| `src/WENSoundCleaner.App/Services/WindowsRecycleBinService.cs` | **整个程序里唯一会动用户文件的地方** |
| `src/WENSoundCleaner.App/ViewModels/CleanupDialogViewModels.cs` | `CleanupConfirmViewModel` / `CleanupResultViewModel` / `CleanupIssueRow`。**不含任何 WPF 引用** |
| `src/WENSoundCleaner.App/CleanupConfirmWindow.xaml(.cs)` | 最后一道闸门 |
| `src/WENSoundCleaner.App/CleanupResultWindow.xaml(.cs)` | 结果窗口 |
| `tests/WENSoundCleaner.Tests/CleanupFixture.cs` | 测试夹具 + `FakeRecycleBinService`（记录调用、可配置成功/失败/指定文件失败） |
| `tests/WENSoundCleaner.Tests/CleanupServiceTests.cs` | **37 个用例**（六节：计划只读 / 基本清理 / 安全闸门 / 失败与跳过 / 取消 / 记账与批次） |
| `tests/WENSoundCleaner.Tests/NoPermanentDeleteTests.cs` | **3 个用例**：源码扫描式安全网（见 §10） |
| `tests/WENSoundCleaner.UiTests/FakeRecycleBinService.cs` | 界面层测试用的假回收站 |
| `tests/WENSoundCleaner.UiTests/WindowsRecycleBinRuntimeTests.cs` | **6 个用例**：真实 Windows 回收站，在 `TempDirectory` 里做 |
| `tests/WENSoundCleaner.UiTests/CleanupRuntimeWalkthroughTests.cs` | **2 个用例**：真实 WPF 运行时走查（取消路径 / 确认路径） |
| `tools/WENSoundCleaner.Benchmarks/Stage7Verification.cs` | 30 万行规模的清理验证（`--mode stage7`） |
| `.workbuddy-ai/benchmark-stage7-300k.txt` | 规模验证的完整输出存档 |
| `.workbuddy-ai/stage7-report.md` | 本文件 |

## 3. 删除的文件

**无。**

## 4. 界面结构（Stage 7 新增部分）

「精确重复」页仍然是三栏，Stage 7 **只在中栏顶部加了一个清理面板**，没有动 Stage 6 的任何布局。

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ WEN Sound Cleaner                                                            │
├──────────────┬───────────────────────────────────────────────────────────────┤
│              │  [精确重复]  文件列表                                          │
│  音频库       ├──────────────────────────────┬────────────────────────────────┤
│              │ 重复组：… · 重复文件：… ·      │ ×3 · SHA-256: 0F1E2D…          │
│  ┌────────┐  │ 理论可释放：…                  │ [取消本组保留] [清除全部选择]   │
│  │库 A     │  ├──────────────────────────────┤────────────────────────────────┤
│  │E:\SFX   │  │ 清理（Stage 7）                │ 保留 │文件名│大小│时间│状态│路径│
│  └────────┘  │ [执行清理] [取消清理]          │  ○   │a.wav │…   │…   │…   │…  │
│              │ 清理计划已就绪：2 组 · 4 个…   │  ●   │b.wav │…   │…   │…   │…  │  ← 用户点这里
│              │ [████████░░░░░░░░]             │  ○   │c.wav │…   │…   │…   │…  │
│              ├──────────────────────────────┤────────────────────────────────┤
│              │ [重新统计] 每页组数[50▾]       │ 已标记保留 1 组。这只是当前…    │
│              │ [首页][上一页][下一页][末页]    │ 选中一个文件，这里显示它的详细… │
│              │ 第 1 / 667 页 · 共 33,348 组    ├────────────────────────────────┤
│              ├──────────────────────────────┤ 文件名   b.wav                 │
│              │ 份数/单文件大小│本组总大小│可释放│ 完整路径 E:\SFX\…\b.wav        │
│              │ 3 份 · 4.88 KB │14.65 KB │9.77 KB│ …                             │
│              │ …              │…        │…      ├────────────────────────────────┤
│              │                │         │       │ [打开所在文件夹][复制完整路径]  │
├──────────────┴──────────────────────────────┴────────────────────────────────┤
│ 扫描 / Hash： [开始扫描][暂停][继续][取消]  [计算 Hash]                        │
└──────────────────────────────────────────────────────────────────────────────┘
```

**「执行清理」在没有任何保留选择时是禁用的。** 这条由两层守住：
视图模型的 `CanCleanup => !_cleanupRunning && !_loading && HasAnyKeep`，
以及界面测试真的去读按钮的 `IsEnabled`（`MainWindowSmokeTests`）。

界面上**没有**「清理全部 / 全部选择 / 自动选择 / 一键清理 / 智能清理」这类会绕过用户逐个确认的入口。

### 确认窗口（`CleanupConfirmWindow`）

```
┌─────────────────────────────────────────────────────┐
│ 确认清理                                             │
├─────────────────────────────────────────────────────┤
│ 即将把下面这些文件发送到 Windows 回收站              │
│                                                      │
│ 已选择保留的重复组      2 组                          │
│ 将发送到回收站的文件    4 个                          │
│ 理论释放空间            9.77 KB                       │
│                                                      │
│ ┌─────────────────────────────────────────────────┐ │
│ │ E:\SFX\alpha_1.wav                               │ │
│ │ E:\SFX\alpha_2.wav                               │ │
│ │ …（最多列 20 个，下面说明一共多少个）             │ │
│ │ 为避免界面卡顿，这里只列出前 20 个，一共 4 个。   │ │
│ └─────────────────────────────────────────────────┘ │
│                                                      │
│ 这些文件会被【移动到 Windows 回收站】，不是永久删除…  │
│ 被标记为「保留」的那一份永远不会出现在这个计划里。     │
│ 本阶段【没有】撤销功能，请确认后再继续。               │
│                                                      │
│                            [取消]  [发送到回收站]     │
└─────────────────────────────────────────────────────┘
```

- 三个数字**全部来自当前这份计划**，不拿整个库的「重复文件总数 / 理论可释放总量」充数。
- 最终按钮文案是「**发送到回收站**」，不是「确定」；刻意**不设 `IsDefault`** —— 回车不能执行这个不可逆动作。
- 计划里可能有几千个文件，只预览前 20 个并注明总数，避免弹确认框时卡顿。

### 结果窗口（`CleanupResultWindow`）

显示：一句话结论（全部完成 / 部分完成 / 一个都没成功）、**实际**释放空间、失败数、跳过数、
取消说明、批次号，以及一个「没有成功的项」明细表（文件名 / 完整路径 / 失败还是未执行 / 原因）。
底部一个「关闭」按钮。**失败原因一律是中文短句，界面上不会出现 Windows 堆栈或 HRESULT。**

## 5. 清理数据流

```
用户在组内文件列表里标记「保留」（Stage 6，纯内存）
        │
        │  KeepSelection: Dictionary<SHA-256, Files.Id>
        ▼
点「执行清理」  →  DuplicateViewModel.BeginCleanupAsync()
        │
        └─► ICleanupService.BuildPlanAsync(new CleanupRequest(_selection.Snapshot))
              │  【只读】不写数据库、不移动、不删除、不进回收站
              │
              └─► 对每一个选过保留的组：
                    ① GetFilesByHash(hash)        ← 和 Stage 5/6 同一条 SQL
                       （WHERE FileHash=? AND Status='ACTIVE'，MISSING/UNREADABLE/DELETED
                         和没有 Hash 的记录从一开始就不在候选范围里）
                    ② 找到用户当初选的那一份
                       找不到        → 整组跳过（绝不「自动修复」）
                       Keep 不在磁盘 → 整组跳过
                    ③ 排除 Keep，其余进 CleanupPlanItem
                       一个都不剩    → 整组跳过
                    ↓
                 CleanupPlan { Groups, SkippedGroups, Items, GroupCount, FileCount, TotalBytes }
                    ↓
        ┌─────────────── 用户看到确认窗口 ───────────────┐
        │  取消 → AbandonCleanup()，磁盘上一切照旧       │
        │  确认 → 继续                                   │
        └───────────────────────────────────────────────┘
        │
        ▼
DuplicateViewModel.RunCleanupAsync(plan)
        │
        └─► ICleanupService.ExecuteAsync(plan, progress, cancellationToken)
              │  每 _batchSize（默认 200，夹在 1–1000）个文件一个数据库事务
              │
              └─► 对每个文件：ProcessOne() —— 见 §6 的 8 道闸门
                    ↓
                  CleanupResult { BatchId, Cancelled, Items, SucceededCount/Bytes,
                                  FailedCount/Bytes, SkippedCount/Bytes, NotProcessedCount/Bytes }
                    ↓
        ├─► PruneKeepSelectionAsync()   把「已经不再是重复组」的组从 Session 里移除
        ├─► RefreshAsync()              重新查统计 / 组列表 / 组详情
        └─► new CleanupResultWindow(result).ShowDialog()
```

**刷新完全不依赖重启程序**：清完之后统计、重复组列表、组详情、`KeepCount` 都是新的。

## 6. 执行阶段的逐文件安全校验（顺序不能变）

`CleanupService.ProcessOne` 是唯一会动文件的那段代码，它的顺序就是安全契约：

| # | 检查 | 不通过时的结局 |
|---|---|---|
| 1 | `GetFileById(item.FileId)` 记录还在 | Skipped「文件记录已经不存在，未执行清理。」 |
| 2 | `Status == 'ACTIVE'` | Skipped「文件状态已经变成 X，未执行清理。」 |
| 3 | `FileHash` 和计划里一致 | Skipped「文件内容标记已经变化，未执行清理。」 |
| 4 | **`Id != KeepFileId`** | Skipped「这是本组要保留的文件，绝不清理。」 |
| 5 | 本组的**保留文件**仍在磁盘上 | Skipped「本组要保留的文件已不在磁盘上，整组未执行清理。」 |
| 6 | 目标文件仍在磁盘上 | **Failed**「文件在磁盘上已经不存在。」（**不调用回收站 API**） |
| 7 | `FileSize` + `ModifiedTime` 与算 Hash 时一致 | Skipped「文件已发生变化，未执行清理。」 |
| 8 | 回收站真的成功了 | **Failed**，**数据库状态保持原样** |

只有 8 通过之后，才执行 `_database.UpdateFileStatus(record.Id, FileStatuses.Deleted)`。

第 2 条守的和 `BuildPlan` 里的 SQL 过滤**不是同一件事**：那里保证「计划生成时它还是 ACTIVE」，
这里保证「计划生成之后到真正动手之前，状态没有被改掉」—— 计划可能是几分钟前生成的。

**绝不「自动修复」**：Hash 变了不重算、文件没了不重建记录、保留文件没了不换一个。
一律**跳过并如实记录**。

## 7. 数据库有没有变化

**表结构没有任何变化。**

- 仍然是 3 张表 `Libraries` / `Files` / `Operations`，**没有**新增表、列或索引。
- **没有** `CleanupJob` / `CleanupItem` / `SelectedFileId` / `KeepFileId` / `DuplicateGroupId` 之类的东西。
- **没有 schema 迁移，`user_version` 保持 `1`。**
- Stage 7 对数据库只有两种写入，而且都走既有能力：
  1. `UPDATE Files SET Status='DELETED' WHERE Id=?`（只在回收站真的成功之后）；
  2. `INSERT INTO Operations (...)`（每个处理过的文件一行，含成功 / 失败 / 跳过）。
- `Files` 表的 `FileSize` / `ModifiedTime` / `FileHash` / `FullPath` **一个字节都不会被改**。

由 `CleanupServiceTests.Execute_OnlyTouchesStatusAndOperations` 与
`Execute_DoesNotRecomputeOrClearExistingHashes` 守住；规模验证里还有一条更硬的断言：
执行前后真实库的 `Id|FileHash` 指纹必须**完全一致**。

## 8. 有没有任何文件系统操作

**有，而且整个程序里只有一处。**

```csharp
// src/WENSoundCleaner.App/Services/WindowsRecycleBinService.cs:118
FileSystem.DeleteFile(
    fullPath,
    UIOption.OnlyErrorDialogs,
    RecycleOption.SendToRecycleBin);
```

除此之外，Stage 7 对磁盘只有**只读**操作：`File.Exists` 和 `new FileInfo(...).Length / LastWriteTime`。

`CleanupService`（Core）里**一个文件系统写操作都没有**，它只通过 `IRecycleBinService` 请求。
所以「Core 里有没有可能误删文件」这个问题的答案是**结构上没有**。

## 9. 「理论」vs「实际」——必须分清

| | 来源 | 显示在哪 | 含义 |
|---|---|---|---|
| **理论**释放空间 | `CleanupPlan.TotalBytes` | 确认窗口 | 计划打算释放多少（= 待处理文件大小之和） |
| **实际**释放空间 | `CleanupResult.SucceededBytes` | 结果窗口 | 只累加**真正进了回收站**的文件 |

部分失败时这两个数字不一样。结果窗口**只显示实际值**，另外单独列失败数 / 跳过数。
把理论值当结果汇报，用户会以为空间真的回来了。

## 10. 「永不永久删除」的证据

不是靠人工审查，而是靠**测试**。`NoPermanentDeleteTests`（3 个用例）会真的去读源码：

1. `SourceCode_ContainsNoPermanentDeleteApi` —— 扫描 `src/` 下所有 `.cs`（**先剥掉注释**，
   否则 `WindowsRecycleBinService` 的说明性注释会被误判），禁止出现：
   `File.Delete(` / `Directory.Delete(` / `FileInfo.Delete(` / `DirectoryInfo.Delete(` /
   `SHFileOperation` / `MoveFileEx` / `RecycleOption.DeletePermanently`。
2. `TheOnlyDeleteCall_IsTheRecycleBinOne` —— 断言 `WindowsRecycleBinService.cs` 里
   **有** `RecycleOption.SendToRecycleBin` + `UIOption.OnlyErrorDialogs`，且**没有** `DeletePermanently`。
3. `Core_ContainsNoWindowsSpecificRecycleApi` —— 断言 Core 里没有
   `Microsoft.VisualBasic` / `RecycleOption.` / `UIOption.` / `FileSystem.Delete`。

**验证过它真的会红**：把调用改成 `RecycleOption.DeletePermanently` → 2 个用例变红，
报「源码里出现了永久删除类的调用：… → RecycleOption.DeletePermanently」→ 改回来变绿。

> 那个 `StripComments` 是手写的（处理 `//`、`/* */`、`@"..."`、`"..."`、`'...'`）。
> 不用正则是因为「字符串里的 `//`」和「注释里的引号」会让正则算错。

## 11. Keep Selection 的持久化范围（8 条逐一确认）

| 要求 | 实际 |
|---|---|
| 只活在内存 | ✅ `DuplicateViewModel` 持有 `KeepSelection`（`Dictionary<string,long>`，`StringComparer.Ordinal`） |
| 不写数据库 | ✅ 没有任何 `INSERT` / `UPDATE` 因为选择而发生；`Keep_DoesNotChangeTheDatabase` 用整库指纹守住 |
| 不加表 | ✅ 仍是 3 张表 |
| 不加列 | ✅ 没有 `SelectedFileId` / `KeepFileId` / `DuplicateGroupId` |
| 不落盘 | ✅ 没有 JSON / XML / 配置文件 / Cache 文件；`Keep_DoesNotTouchAnyFileOnDisk` 用磁盘指纹守住 |
| 关掉程序就没了 | ✅ `Selection_IsSessionOnly_AFreshViewModelStartsEmpty` —— 换一个新的视图模型，`KeepCount` 必然是 0 |
| 崩溃后一律当成「一个都没选」 | ✅ 因为从来没有被持久化过，崩溃后进程内状态直接消失 |
| 清理过程中也不写 | ✅ `CleanupRequest` 只是把 `_selection.Snapshot` 递进 Core 的一次性参数，Core 也不写它 |

**唯一一处「减少」选择的地方**是 `PruneKeepSelectionAsync()`：清理完成后，
**已经不再是重复组**的那些组，其选择会被从 Session 里移除（否则下次点「执行清理」
会带上一组根本不存在的东西）。部分成功（还有副本没清掉）的组，其选择**必须保留** ——
用户的选择没有被这次操作作废。

## 12. 真实 Windows 回收站实测

`WindowsRecycleBinRuntimeTests`（6 个用例）是**唯一真的碰磁盘**的测试，
全程在 `TempDirectory` 里，**绝不自动清空用户的回收站**；非交互式会话会主动跳过。

| 用例 | 断言 |
|---|---|
| `SendToRecycleBin_RealFile_LandsInTheRecycleBinAndLeavesTheOriginalPath` | 写一个 1234 字节的 wav → 调用 → 原路径**消失**；`$Recycle.Bin\S-*\` 前后快照对比，新增的 `$R*` 条目与源文件**逐字节一致** |
| `SendToRecycleBin_MissingFile_IsReportedAsFileNotFound` | 不存在的文件 → `FileNotFound`，且**不会**误报成功 |
| `SendToRecycleBin_Directory_IsRejectedAndTheDirectorySurvives` | 传目录 → 被拒绝，**目录还在**（`File.Exists` 对目录一律 false） |
| `SendToRecycleBin_BlankPath_IsRejected`（`[Theory]` 2 例） | `""` 和 `"   "` → `InvalidPath` |
| `SendToRecycleBin_LockedFile_FailsAndLeavesTheFileInPlace` | 用独占 `FileStream` 占住文件 → 失败，**文件仍在原处** |

## 13. Build 结果

```
dotnet build WENSoundCleaner.slnx              （Debug）  → 0 警告 0 错误（5 个项目）
dotnet build WENSoundCleaner.slnx -c Release   （Release）→ 0 警告 0 错误（5 个项目）
```

没有使用任何 `#pragma warning disable`，没有为了让测试通过而放宽任何断言。

## 14. Core 测试结果

```
dotnet test tests/WENSoundCleaner.Tests
→  已通过! - 失败: 0，通过: 249，已跳过: 0，总计: 249
```

比 Stage 6 的 209 个多了 40 个，全部来自 Stage 7：

**`CleanupServiceTests.cs`（37 个）**

| 分节 | 用例 |
|---|---|
| 计划只读（9） | 空选择 → 空计划 / 排除 Keep / 只覆盖选中的组 / 排除 MISSING·UNREADABLE·DELETED / 理论字节 / **建计划不改数据库也不碰磁盘** / Keep 已不是 ACTIVE → 整组跳过 / Keep 不在磁盘 → 整组跳过 / 空组 Key 如实上报而不是静默忽略 |
| 基本清理（8） | 单组单副本 / 单组多副本 / **绝不碰保留文件** / 多组全部成功 / 全部清完 → 该组从重复列表消失 / 每个文件一行 Operations 且同一个 BatchId / 只用唯一那个操作类型 / 每次运行 BatchId 不同 |
| 记账（5） | 报告**实际**释放字节 / 部分成功两侧都如实汇报且失败文件保持 ACTIVE / 全部失败 → 一个都不标 DELETED / 失败文件保持真实状态和 Hash / 失败原因写进 `Operation.Note` |
| 安全闸门（7） | 文件已不在磁盘 → Failed 且**不调用回收站** / 文件被改过 → Skipped 且不调用 / 文件被改过大小 → Skipped / 计划之后状态被改 → Skipped / 保留文件没了 → 整组被拦下 / **绝不碰 MISSING·UNREADABLE·DELETED** / 空计划什么都不做 |
| 取消（3） | 停止处理剩余文件 / 剩余文件保持 ACTIVE / 还没开始就取消 → 什么都不做 |
| 批次与进度（5） | `BatchSize` 被夹到 1–1000 / 跨很多个小批次仍然正确 / 每个文件都上报进度 / **不重算也不清空已有 Hash** / **只改 Status 和 Operations** |

**`NoPermanentDeleteTests.cs`（3 个）** —— 见 §10。

## 15. UI 测试结果

```
dotnet test tests/WENSoundCleaner.UiTests
→  已通过! - 失败: 0，通过: 34，已跳过: 0，总计: 34
```

比 Stage 6 的 25 个多了 9 个：

| 文件 | 用例数 | 覆盖 |
|---|---|---|
| `WindowsRecycleBinRuntimeTests.cs` | 6 | 真实回收站（见 §12） |
| `CleanupRuntimeWalkthroughTests.cs` | 2 | 真实 WPF 运行时走查（见 §16） |
| `MainWindowSmokeTests.cs` | 4 | 窗口能加载（全部页签的绑定都挂上）/ 清理面板控件齐全 / **未选保留时「执行清理」必须禁用** / 界面没有任何删除或批量入口 |
| `KeepSelectionTests.cs` | 9 | `KeepSelection` 纯内存行为（Stage 6） |
| `KeepSelectionViewModelTests.cs` | 12 | 视图模型层选择行为、跨组跨页保持、Session 语义、数据库与磁盘安全（Stage 6） |
| `DuplicateRuntimeWalkthroughTests.cs` | 1 | Stage 6 的 18 步流程 |

**合计 249 + 34 = 283 个测试全部通过。**

### `MainWindow_ProvidesNoWayToDeleteAnything` 是加强而不是放宽

Stage 6 时这条测试**禁掉了「清理」两个字**，因为那时界面确实一点清理能力都没有。
Stage 7 按要求加了「执行清理」—— 于是把它改成一条**更强**的断言：

- 「删除 / Delete / 永久 / 移除 / 一键」依然**一个都不许出现**；
- 含「清理」的按钮**只允许两个精确名字**：`执行清理` 和 `取消清理`；
- `清理全部 / 自动清理 / 一键清理 / 智能清理` 一律禁止；
- 并且先断言 `labels` 非空 —— 否则「列表是空的」会让上面所有断言假通过。

## 16. 真实 WPF 运行时走查结果

`CleanupRuntimeWalkthroughTests` 把窗口**真的 `Show()` 出来**（离屏 + 全透明，但 HWND 照建、
布局照跑、绑定照挂），在临时数据库里灌 3 个重复组（`alpha` / `bravo` / `charlie`，每组 3 份），
然后按用户会走的路走一遍。

模态窗口（`ShowDialog()`）会阻塞测试线程，所以用一个 `DispatcherTimer` 做的 `DialogDriver`：
它在消息循环里等确认窗口出现、把上面的数字和按钮文字记下来，**再真的去点那个按钮**
（不是直接设 `DialogResult`，这样按钮的 `Click` 处理器也一并被测到）。

### 路径一：点「执行清理」→ 确认窗口 → 点「取消」

| # | 步骤 | 结果 |
|---|---|---|
| 1 | 启动 WPF、切到「精确重复」页 | ✅ |
| 2 | 一组保留都没选 | ✅ 断言「执行清理」**禁用** |
| 3 | 在两个组里各选一份保留（**勾界面上那个单选框**） | ✅ `IsKept == true`、`KeepCount == 2` |
| 4 | 选了之后 | ✅ 按钮**变成可点** |
| 5 | 点「执行清理」 | ✅ 确认窗口出现，记下 `GroupCountText="2 组"`、`FileCountText="4 个"`、按钮文字 `发送到回收站` / `取消` |
| 6 | 点「取消」 | ✅ 状态回到「已取消，没有对任何文件做任何操作。」，`CleanupRunning == false` |
| 7 | **安全** | ✅ 数据库指纹不变、磁盘指纹不变、**回收站调用 0 次**、`Operations` **0 行** |
| 8 | 绑定错误 | ✅ **0 条** |

### 路径二：点「执行清理」→ 确认窗口 → 点「发送到回收站」

| # | 步骤 | 结果 |
|---|---|---|
| 1 | 同上选出 2 组保留 | ✅ |
| 2 | 点「执行清理」→ 点「发送到回收站」 | ✅ 结果窗口出现并被关闭 |
| 3 | 回收站被调用的路径 | ✅ **恰好 4 个**，且等于「两组里非保留的那 4 份」 |
| 4 | **保留的那两份** | ✅ **绝不在调用列表里**（最要紧的一条） |
| 5 | 被清理的 4 个 | ✅ 数据库状态全部 `DELETED` |
| 6 | 被保留的 2 个 | ✅ 仍然是 `ACTIVE` |
| 7 | 记账 | ✅ `Operations` 4 行、**只有 1 个 BatchId**、类型全是 `MOVE_TO_RECYCLE_BIN` |
| 8 | 结果窗口 | ✅ `SucceededCountText="4 个"`、`FailedCountText="0 个"`、`HasFailures=false`、标题「全部完成：4 个文件已发送到 Windows 回收站。」 |
| 9 | **实际**释放空间 | ✅ 等于这 4 个文件大小之和 |
| 10 | 界面自动刷新 | ✅ 两个组被清到只剩保留的那一份 → **不再是重复组** → 组数从 3 变 **1** |
| 11 | 选择被整理 | ✅ 已不存在的两组，其 Keep 选择被清掉 → `KeepCount == 0` |
| 12 | 绑定错误 | ✅ **0 条** |

## 17. 30 万规模测试结果

```
dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7 --rows 300000
```

完整输出存档在 `.workbuddy-ai/benchmark-stage7-300k.txt`（**退出码 0**）。

**数据构成：**

| 项 | 数量 |
|---|---|
| 合成 `Files` 行数（用来证明清理不会全表扫描） | **300,000** |
| 真实音频文件 | **15,000**（5,000 个 3 份组） |
| 重复组 | **5,000**（与造出来的组数**完全一致**） |

**三档规模，每档都真的跑一遍「建计划（只读）→ 执行（假回收站）→ 校验」：**

| 档位 | 计划耗时 | 计划字节/文件 | 执行耗时 | 速度 | 执行字节/文件 | 成功/失败/跳过 |
|---|---|---|---|---|---|---|
| **1,000** 个文件（500 组） | 155.8 ms | 2,810 | 0.42 s | 2,378 文件/秒 | 6,259 | 1,000 / 0 / 0 |
| **5,000** 个文件（2,500 组） | 774.9 ms | 2,816 | 1.97 s | 2,533 文件/秒 | 6,229 | 5,000 / 0 / 0 |
| **10,000** 个文件（5,000 组） | 1,505.3 ms | 2,824 | 3.93 s | 2,547 文件/秒 | 6,227 | 10,000 / 0 / 0 |

**每一档都逐项断言（全部 ✓）：**

- 计划里的文件数 = 档位大小；计划里的组数 = 选中的组数；**没有组被跳过**
- **建计划没有改任何数据库内容（含 `Status`）** —— 用 `Id|Status|FileHash` 的 SHA-256 指纹比对
- 全部成功、一个失败都没有、一个跳过都没有、没有被取消
- **回收站被调用次数 = 文件数**
- **实际释放空间 = 计划理论空间**
- 操作日志：1,000 / 5,000 / 10,000 行，**各 1 个批次、1 种类型**
- **执行之后所有 `FileHash` 原封不动** —— 用 `Id|FileHash` 的 SHA-256 指纹比对

**另外两条结构性断言：**

- `真实库里的重复组数 = 造出来的组数（5,000 / 5,000）`
- `清理服务没有任何哈希依赖` —— 反射读 `CleanupService` 的构造参数类型名：
  `DatabaseService、IRecycleBinService`，**没有任何名字里带 Hash 的参数**。
  这比「跑一遍看看 Hash 变没变」更硬：它证明的不是「这一次没算」，而是「**根本没法算**」。

**第 4 节：30 万行合成数据完全没有被碰过。** 行数 / 状态 / 大小指纹一字不变，
300,000 行**全部仍是 ACTIVE**。

## 18. 内存 / 分配量验证

清理的取数路径**只有一条**：
`Keep 选择（组数）→ 每组一条 GetFilesByHash → 排除保留文件 → 计划`。

它**没有任何一条 SQL 是「读全部 Files」**：

- 不读 30 万行，只按 `FileHash` 等值取被选中的那几个组；
- 单组有硬上限（`FileQuery.MaxPageSize = 1000`），病态的千副本组也不会失控；
- 执行是**流式**的：一个文件处理完就丢掉，不攒在内存里；
- 每批一个事务，不是把整次清理塞进一个大事务。

实测也印证了这一点 —— **「分配字节 / 文件」在三档之间基本是常数**：

| 档位 | 计划（字节/文件） | 执行（字节/文件） |
|---|---|---|
| 1,000 | 2,810 | 6,259 |
| 5,000 | 2,816 | 6,229 |
| 10,000 | 2,824 | 6,227 |

**与库里有 3 千行还是 30 万行无关。** 执行 10,000 个文件的进程级总分配是 62,269,128 字节
（约 62 MB），全部是「选中了多少就分配多少」的线性增长，没有任何一部分随库的大小增长。

## 19. 变异（红 / 绿）验证结果

按项目约定，**每一个安全关键的保护都要临时撤掉、确认测试真的变红、再恢复**。
7 项全部做过，每一项都确认了**失败信息是有意义的**（不是碰巧红了）：

| # | 临时撤掉的保护 | 变红的测试数 | 典型失败信息 |
|---|---|---|---|
| 1 | 「只有成功才标 DELETED」 | **4** | `Expected: "ACTIVE" / Actual: "DELETED"` |
| 2 | 假回收站返回失败时仍然标 DELETED | （与 1 同一批） | 同上 |
| 3 | 计划里不排除保留文件 | **3** | `Expected: 4 / Actual: 5` |
| 4 | 去掉取消检查 | **3** | 剩余文件仍然被处理 |
| 5 | 去掉大小 / 修改时间校验 | **2** | 被改过的文件被清理了 |
| 6 | 去掉 `Status == ACTIVE` 闸门 | **1** | 非 ACTIVE 的文件被处理了 |
| 7 | 文件已不在磁盘时仍然调用回收站 | **2** | 「文件已经不在磁盘上了，不该再去调回收站。」 |
| 8 | 把调用改成 `RecycleOption.DeletePermanently` | **2** | 「源码里出现了永久删除类的调用：… → RecycleOption.DeletePermanently」 |

恢复之后逐项复核：`临时变异` 标记 **0 个**、`RecycleOption.SendToRecycleBin` 调用点 **恰好 1 处**、
`src/` 下的永久删除类 API **0 个**。

**另外，有两条测试被发现比原先以为的要弱，已加固：**

- `Execute_FileGoneFromDisk_IsFailedAndTheRecycleBinIsNotCalled` 原来只断言「失败 + 回收站没被调用」——
  但异常路径也能产生同样的结果，会把「删掉前置检查」这个变异**掩盖过去**。
  补了一条对原因子串「磁盘上」的断言，把「先检查再动手」钉死。
- `Execute_NeverTouchesTheKeepFile` 原来把最关键的断言放在最后，前面一条无意义的
  `File.Exists` 断言（假回收站根本不动磁盘）先执行。改成**最严重的断言排第一**，
  并删掉那条没用的断言、写明原因。

## 20. 发现的问题

### 问题 1（严重，且反直觉）：回收站 API 在**成功**之后也抛异常

`FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin)`
对一个正常文件调用：文件**确实**出现在 `C:\$Recycle.Bin\<SID>\$R<随机名>`（逐字节比对过内容），
但函数**同时**抛出 `FileNotFoundException: Unable to find the specified file.`。

原因在 BCL 的实现里：它调用 `SHFileOperation` 之后，
若 `fAnyOperationsAborted` 为真 → 抛 `OperationCanceledException`；
否则若返回码不为 0 → 把返回码翻译成异常抛出来。
而这个老 API 在**操作已经成功**的情况下，也会不可靠地返回非 0 / 置 abort 标志。

**所以异常绝不能当作失败判据。** 否则每一次成功的回收都会被记成「失败：文件不存在」，
数据库里那一行也就永远停在 `ACTIVE` —— 比不报错还糟。

### 问题 2（严重）：非交互式会话 / 网络位置会被**静默降级成永久删除**

BCL 里的代码是：

```vb
If (showUI <> NoUI) AndAlso Environment.UserInteractive Then
    ShellDelete(...)          ' 走 FOF_ALLOWUNDO
Else
    IO.File.Delete(...)       ' ← 永久删除
End If
```

也就是说在服务 / CI / 非交互式会话里，**即使传了 `SendToRecycleBin`，它也会永久删除**。
UNC 路径（`\\server\share\...`）和映射的网络驱动器同理 —— 那些位置没有回收站，
`FOF_ALLOWUNDO` 会被忽略。

这两条都直接违反本项目的铁律，所以实现里做了**前置检查并拒绝执行**，
而不是「试试看」。

### 问题 3（测试基础设施，影响面比看上去大）：自建 STA 线程没有 `SynchronizationContext`

运行时走查测试以「**测试主机进程崩溃**」的形式挂掉 —— 没有任何有用的信息。
实际异常是 `System.InvalidOperationException: 调用线程必须为 STA`，
位置在 `ExecuteCleanupButton_Click` 里的 `new CleanupConfirmWindow()`。

根因：`StaTestHost` 自建的 STA 线程**没有装 `SynchronizationContext`**。
原来代码里的注释写着「碰一下 `Dispatcher.CurrentDispatcher` 就等于装上了」—— **这是错的**。
真实的 WPF 界面线程上那个上下文是 WPF 自己装好的，我们这条线程没有那层保障。
不装的话，事件处理器里 `await` 之后的续体会落到**线程池（MTA）线程**上。

**影响面**：在此之前，**任何在事件处理器里 `await` 过的 UI 测试都没有被真正验证过**。
Stage 6 的 18 步走查、Stage 5 的冒烟测试，只要走进 `await` 续体就都处在未定义状态。

### 问题 4（测量方法）：分配字节量错了对象

规模验证最初用 `GC.GetAllocatedBytesForCurrentThread()` 量分配量。
但被测的 `BuildPlanAsync` / `ExecuteAsync` 内部都是 `Task.Run(...)`，
真正的分配发生在**线程池线程**上，主线程只能看到 Task 对象那点开销。

后果：**10,000 个文件的执行过程被算成「288 字节」（0 字节/文件）**。
这个数字看着很漂亮，但它量的是错的东西 —— 拿它当「内存没有爆」的证据是误导。
改用进程级 `GC.GetTotalAllocatedBytes(precise: true)` 之后是 **62,269,128 字节**。

### 问题 5（基准收尾）：临时目录删不干净会**改变退出码**

`Program.TryDeleteDirectory` 原来只捕获 `IOException`。
实测：`Directory.Delete(recursive: true)` 删到第 2,486 / 15,000 个文件时中断，
异常直接冒出 `finally` 块，**整个进程以退出码 1 结束 —— 而所有验证项其实都是 ✓ 通过的**。

这会让「看退出码判断成功与否」的人（包括脚本和我自己）得到完全相反的结论。
对比实验：同一份代码加 `--keep`（跳过删除）→ **退出码 0**；带删除 → 退出码 1。

### 问题 6（基准数据）：两个不同组的音频内容可能相同

`CreateAudioFiles` 原来用「大小按 `group % 16`、填充字节按 `group % 250`」来区分组。
这两者会在 `lcm(16, 250) = 2000` 处**同时撞车** —— 第 0 组和第 2000 组变成**同一份内容**，
两个 3 副本组会被合并成一个 6 副本组，于是「组数 = 5,000」的断言会假失败。

## 21. 修复的问题

### 修复 1：以后置条件判定回收站成功

`WindowsRecycleBinService`：把异常**捕获下来但不用它判定**，只看
「调用之后文件是否已经不在原路径上」。两个方向都实测过：

| 情况 | 抛出的异常 | 文件是否还在原处 | 判定 |
|---|---|---|---|
| 正常文件 | `FileNotFoundException` | **不在** | ✅ 成功 |
| 被独占占用 | `IOException`（`0x80070020`） | **还在** | ✅ 失败 |

### 修复 2：堵死两个会被降级成永久删除的入口

```csharp
if (!Environment.UserInteractive)   // 非交互式会话
{
    return RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed,
        "当前进程不是交互式会话，发送到回收站会被系统降级为永久删除，已拒绝执行。");
}

if (IsNetworkLocation(fullPath))    // UNC 或映射的网络驱动器
{
    return RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed,
        "网络位置没有回收站，发送到回收站会被系统降级为永久删除，已拒绝执行。");
}
```

### 修复 3：`StaTestHost` 显式安装 `DispatcherSynchronizationContext`

```csharp
var dispatcher = Dispatcher.CurrentDispatcher;
SynchronizationContext.SetSynchronizationContext(
    new DispatcherSynchronizationContext(dispatcher));
```

代码里留了长注释说明为什么「只取 `Dispatcher.CurrentDispatcher` 是不够的」，避免以后被删掉。

### 修复 4：让基准的退出码与收尾清理彻底解耦

`TryDeleteDirectory` 改成：捕获 `Exception`（**尽力而为**的收尾工作，
失败与否和「基准是否通过」没有任何关系）+ 重试 3 次（每次间隔 300 ms）+
实在删不掉就**如实打印一行**（但**不改退出码**）。

修完重跑：`EXIT=0`，全部 ✓。

### 修复 5：组内容从根上保证唯一

把组号写进文件内容的**前 4 个字节**（`BitConverter.TryWriteBytes(content.AsSpan(0, sizeof(int)), group)`），
不再依赖「大小 + 填充字节」的组合。

### 修复 6：`TempDirectory.cs` 补显式 `using System.IO;`

它被 link 编译进 WPF 测试项目，而 `UseWPF=true` 会**去掉 `System.IO` 的隐式 using**
（换成了一堆 `System.Windows.*`）—— 表现是 18 个 `CS0103`（`Path` / `Directory` / `File` 找不到）。

## 22. 未完成的项目

以下都是**按设计**留到后续阶段的，不是遗漏：

| 项 | 属于 |
|---|---|
| **撤销 / 从回收站还原** | **Stage 8**（本阶段没有 Restore，没有解析 `$I`/`$R` 文件对） |
| 回收站里的真实路径 | `Operations.TargetPath` **故意留空** —— 回收站里的路径由 Windows 决定，程序不预测也不编造 |
| 按卷策略 `NukeOnDelete` 检测 | 未做（要按卷 GUID 查注册表，属于过度设计），作为**已知残余风险**记录 |
| 音频元数据解析（`Duration` / `SampleRate` / `BitDepth` / `Channels` / `Format` 仍是 NULL） | 后续阶段。详情面板一律显示「—」，**绝不拿扩展名去猜格式** |
| 音频试听 / 波形 / 频谱 | V2+ |
| 高级搜索 / 元数据编辑 / 虚拟集合 / UCS / AI 打标 / 相似度搜索 / Embedding / DAW 集成 | V2+ |
| 深页 OFFSET 成本（Stage 4 遗留） | 记录在案，暂不处理 |

### 已知残余风险（如实记录，未处理）

Windows 允许**按卷**设置「不要将文件移动到回收站」（`BitBucket\Volume\{GUID}\NukeOnDelete`）。
该策略生效时，shell 会直接永久删除。本实现**没有**读取这个策略。
这是**平台行为**，不是本程序绕过回收站 —— 但它确实意味着「发送到回收站」在那种机器上
不会真的进回收站。要彻底堵死需要按卷 GUID 查注册表，属于过度设计，因此只记录不实现。

### 环境观察（如实记录）

- 规模验证的 wall-clock 是 **10 分 51 秒 / 11 分 12 秒**（两次完整运行），
  而**真正的验证逻辑只占约 1 分钟**（写入 22 秒 + 造文件 11 秒 + 扫描 3.5 秒 + Hash 11 秒 +
  三档计划与执行约 9 秒）。其余时间全部花在收尾删除那个临时目录
  （15,000 个文件 + 一个 138 MB 的数据库）上。
- 同一批残留文件用 `rm -rf` 删除**不到 1 秒**。所以慢的不是「删除」这件事本身，
  也不是杀毒软件锁文件；更可能是 `Directory.Delete(recursive: true)` 逐项处理的实现方式。
  **没有进一步追查**，因为它不影响任何验证结论。
- C 盘只剩约 6 GB（96% 已用），而规模验证要在系统临时目录写约 138 MB + 15,000 个文件。
- 曾观察到**两次间歇性测试宿主崩溃**（Core 跑完 193/246、UiTests 跑完 31/32 各一次），
  **不可复现**（之后多次重跑均 100% 通过）。如实记录，不掩盖，也没有为此改代码。
- 残留的 `testhost` / `VBCSCompiler` 进程会**锁住输出 DLL**，导致 MSB3021/MSB3026/MSB3027、
  `CS2012`，以及**跑的是旧二进制**（表现是「测试数量和文件 md5 看起来自相矛盾」）。
  遇到「结果和源码对不上」先清进程再重跑。

## 23. Stage 7 是否达到验收标准

| 验收项 | 结果 |
|---|---|
| Build 0 错误 0 警告 | ✅ Debug + Release 都是 0 / 0（5 个项目） |
| 全部 Core 测试通过 | ✅ **249 / 249** |
| 全部 UI 测试通过 | ✅ **34 / 34** |
| **永不永久删除** | ✅ `src/` 下永久删除类 API **0 个**（3 个源码扫描测试守住）；唯一删除动作是 `RecycleOption.SendToRecycleBin` |
| 默认走回收站 | ✅ 真实 Windows 回收站实测 6/6，文件真的进 `$Recycle.Bin`、逐字节一致 |
| 没有保留选择 → 阻断清理 | ✅ 按钮禁用 + `CanCleanup` 为假 + `BuildPlan` 返回空计划，三层都有测试 |
| 绝不自动挑「保留」 | ✅ 计划只覆盖用户选过保留的组；没有任何按路径 / 时间 / 大小挑一份的代码 |
| 一个组最多一个保留 | ✅ 由 Stage 6 的 `OnGroupFilePropertyChanged` 单点保证；清理阶段第 4 道闸门再挡一次 |
| Keep Selection 只活在内存 | ✅ 8 条逐一确认（见 §11），有整库指纹 + 磁盘指纹测试 |
| **理论 vs 实际分开汇报** | ✅ 确认窗口显示理论值，结果窗口只显示实际值 |
| 执行前重新校验 | ✅ 8 道闸门（见 §6），每一道都有对应测试 |
| 只有真的成功才改 `Files.Status` | ✅ 变异验证：撤掉这条 → **4 个测试变红** |
| 失败的文件保持真实状态 | ✅ `Execute_FailedFile_KeepsItsRealStatusAndItsHash` |
| 绝不碰 MISSING / UNREADABLE / DELETED | ✅ `Execute_NeverTouchesMissingUnreadableOrDeletedFiles` |
| 一次点击 = 一个 BatchId，统一操作类型 | ✅ 规模验证：1,000 / 5,000 / 10,000 行各 **1 个批次、1 种类型** |
| 支持取消 | ✅ 停止未开始的文件，已进回收站的**不自动还原**；变异验证 → 3 个测试变红 |
| 进度节流 | ✅ 复用 Stage 4 的 `ProgressInterval` 模式（默认 100 ms，测试里设 0） |
| 确认窗口显示文件数量 + 理论释放空间 | ✅ 三个数字都来自当前计划 |
| 最终按钮文案是「发送到回收站」 | ✅ 运行时走查**真的读了按钮文字**并断言 |
| 完成后显示实际释放空间 + 查看失败项 | ✅ 结果窗口有明细表 |
| 失败原因保留在 `Operation.Note`，界面不出现堆栈 | ✅ `BuildNote` 统一生成中文短句 |
| 清理后界面自动刷新，不重启程序 | ✅ 运行时走查断言组数从 3 → 1、`KeepCount` 从 2 → 0 |
| **不重算 SHA-256** | ✅ 反射断言「构造函数里没有哈希能力」+ 执行前后 `Id|FileHash` 指纹一致 |
| 不整表加载（30 万行） | ✅ 分配字节/文件在三档之间是常数；30 万行合成库指纹一字不变 |
| 真实库仍是 0 / 0 / 0 | ✅ 49,152 字节，`user_version = 1`，7 个索引不变，无 `sqlite_stat1` |
| 架构：Core 无 WPF；UI 不直接写 SQL | ✅ Core 里 `System.Windows` / `MessageBox` / `ProgressBar` / `MainWindow` / `Clipboard` / `Dispatcher` **0 命中**；`MainWindow.xaml.cs` 只有两个事件转发，无 SQL |
| 30 万规模验证 | ✅ 三档 1,000 / 5,000 / 10,000 全部 ✓，**退出码 0** |
| 变异（红 / 绿）验证 | ✅ 8 项全部做过，分别让 4 / 3 / 3 / 2 / 1 / 2 / 2 个测试变红 |
| 没有新增索引 | ✅ schema 一行未改 |

**结论：Stage 7 达到验收标准。**

## 24. 是否可以进入 Stage 8

**可以。** 前置条件已经全部满足：

- 真实库干净（0 / 0 / 0、`user_version = 1`、7 个索引不变），Stage 8 的撤销功能
  可以在这个基础上安全地设计。
- `Operations` 表已经按「一次点击 = 一个 `BatchId`，一行 = 一个文件」记全了
  原始路径 / 结果状态 / 批次号 —— Stage 8 的「按 BatchId 整批撤销」需要的信息都在。
- `OperationTypes.MoveToRecycleBin` 是**唯一**的操作类型常量，将来加 `RestoreFromRecycleBin`
  时不会和别的语义混淆。
- 「已确认才动手」「按真实结果记账」「失败不改状态」这三条纪律已经在代码和测试里落地，
  Stage 8 只要沿用同样的模式即可。
- 铁律不变：**绝不自动删除；任何删除都要用户确认；默认走回收站，永不永久删除。**

不过按照约定，**Stage 7 到此停止，不自动进入 Stage 8。**

---

# Stage 7 STOP

**Stage 7 已完成：把用户明确标记为「保留」之外、且经过逐文件重新校验的重复副本，
发送到 Windows 回收站。**

**没有实现撤销 / 还原 / 解析 `$I`/`$R`（那是 Stage 8），没有永久删除这条代码路径，
没有自动挑「保留」，没有把 Keep Selection 写进任何数据库或文件。**

**不自动进入 Stage 8。**
