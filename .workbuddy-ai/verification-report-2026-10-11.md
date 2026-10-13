# WEN Sound Cleaner｜全量验证报告（2026-10-11）

> **性质**：只跑测试 + 只读校验。**本轮未修改任何代码**，未触碰正式音效库，未写入正式数据库，未清空/触碰历史回收站条目。
> **触发**：用户「开始测试吧」→「给我一个完整的报告」。
> **被验证对象**：V1.6 Step 3（单文件安全移动 + 移动后局部扫描）施工完成后的**当前代码状态**。
> **原始证据**：`E:/Temp/step3-verify/core.trx`、`E:/Temp/step3-verify/ui.trx`（本轮生成，保留至清理临时目录为止）。

---

## 一、结论摘要

| 项 | 结果 | 与基线 |
|---|---|---|
| Core 全量 | **666 / 666 通过**，0 失败 0 跳过 | 一致（基线 666） |
| UI 全量 | **181 / 181 通过**，0 失败 0 跳过 | 一致（基线 181） |
| 全量构建 | **0 警告 0 错误**（退出码 0） | 一致 |
| 正式库只读校验 | **与基线逐项一致** | 一致 |

**最终结论：通过（当前代码在完整 Core + UI 全量下全绿，构建零警告，正式库未被触碰）。**

**但请注意**：本轮验证的是**当前代码**，不是「修好审计问题之后的代码」。上一轮只读审计查出的 **R1/R2（界面互斥 + 闸门覆盖面）仍未实施**，详见 §九。因此本报告证明的是「**现状稳定、无回归**」，**不等于**「Step 3 的全部审计待办已闭合」。

---

## 二、执行环境与命令

| 项 | 值 |
|---|---|
| OS | Windows（win32） |
| .NET SDK | **10.0.401**（`dotnet --version`） |
| dotnet 路径 | `"C:/Program Files/dotnet/dotnet.exe"`（不在 PATH） |
| 临时目录 | `E:\Temp`（`export TEMP='E:\Temp'; export TMP='E:\Temp'`） |
| Python | `"C:/Users/W E N/.workbuddy-ai/binaries/python/versions/3.13.12/python.exe"` |
| 工作目录 | `E:\WorkBuddy Ai\SoundCleaner` |

**本轮执行的命令（原文）：**

```bash
# 1) Core 全量
dotnet test tests/WENSoundCleaner.Tests/WENSoundCleaner.Tests.csproj \
  --nologo --logger "trx;LogFileName=core.trx" --results-directory E:/Temp/step3-verify

# 2) UI 全量
dotnet test tests/WENSoundCleaner.UiTests/WENSoundCleaner.UiTests.csproj \
  --nologo --logger "trx;LogFileName=ui.trx" --results-directory E:/Temp/step3-verify

# 3) 全量构建（非增量）
dotnet build --no-incremental -v m

# 4) 正式库只读校验
python .workbuddy-ai/tools/check-real-db.py     # mode=ro
```

---

## 三、结果总览

```
Core : 已通过! - 失败: 0，通过: 666，已跳过: 0，总计: 666
UI   : 已通过! - 失败: 0，通过: 181，已跳过: 0，总计: 181（持续时间: 57 s）
Build: 已成功生成。 0 个警告  0 个错误   （退出码 0）
RealDB: 与基线完全一致
```

- Core 测试执行时间窗：`2026-10-11T22:14:27.83` → `22:14:39.69`（约 11.9 秒，trx `Times`）
- UI 测试执行时间窗：`2026-10-11T22:15:22.11` → `22:16:21.39`（约 59 秒）
- Core 覆盖 **66 个测试类**；UI 覆盖 **16 个测试类**

---

## 四、Core 全量明细（666 / 666）

### 4.1 按测试类分布（≥ 8 条的类）

| 条数 | 测试类 |
|---:|---|
| 56 | `RestoreServiceTests` |
| 38 | `FolderComparisonTests` |
| 37 | `CleanupServiceTests` |
| 36 | `RecycleBinParserTests` |
| 27 | `FileMoveServiceTests` |
| 26 | `MergeServiceTests` |
| 25 | `Stage9Tests` |
| 24 | `AudioScanServiceTests` |
| 24 | `PackagePairTests` |
| 22 | `AudioMetadataReaderTests` |
| 22 | `FileQueryServiceTests` |
| 22 | `ScanScopeTests` |
| 19 | `DuplicateDetectionTests` |
| 17 | `DatabaseServiceTests` |
| 17 | `FileHasherTests` |
| 15 | `LibraryServiceTests` |
| 14 | `LocalScanTests` |
| 14 | `RecycleBinLayoutTests` |
| 13 | `AudioHashServiceTests` |
| 13 | `DuplicateGroupStage6Tests` |
| 13 | `PathHelperTests` |
| 12 | `AudioMetadataBackfillServiceTests` |
| 12 | `ScanCheckpointTests` |
| 12 | `TrayTooltipTests` |
| 11 | `AudioFileExtensionsTests`（含 22 条 `[Theory]` 用例） |
| 11 | `CleanupSessionTests` |
| 10 | `JobResumePolicyTests` |
| 9 | `DatabaseStatisticsTests` |
| 9 | `ScaleTests` |
| 9 | `ScanWorkspaceTests` |
| **8** | **`FileMoveWorkflowTests`** |
| 8 | `JobCheckpointStoreTests` |
| 6 | `SchemaMigrationTests` |
| 5 | `JobCheckpointSaverTests` |
| 3 | `AppPathsTests`、`CoreDependencyTests`、`NoPermanentDeleteTests`、`TestEnvironmentCleanupTests`、`TrayMenuTests`、`UiSettingsStoreTests` |
| ≤ 2 | `JobKindTests`、`EndToEndScanTests`、`SmokeTests` 等 |

> 合计 66 个类、666 条用例，**全部通过**。

### 4.2 Step 3 直接相关的测试类（全部通过）

| 类 | 条数 | 覆盖什么 |
|---|---:|---|
| `FileMoveServiceTests` | 27 | 12 条前置校验 + 执行 + 重校验 + 同步（绝不覆盖 / 跨卷 / 跨库 / 不丢 Hash·元数据 …） |
| `FileMoveWorkflowTests` | 8 | 移动 → 局部扫描工作流（正常 / 拒绝 / 失败 / 同步失败 / 未确认 × 3） |
| `LocalScanTests` | 14 | 局部扫描边界与「异常/取消/部分结果不误标 MISSING」 |
| `DatabaseStatisticsTests` | 9 | 局部扫描不得触发全表 `ANALYZE`（含 RED-CHECK ① 对应的护栏） |
| `ScanScopeTests` | 22 | `ScanRoots` 范围解析与越界拒绝 |
| `AudioScanServiceTests` | 24 | 扫描服务主体行为 |
| `NoPermanentDeleteTests` | 3 | 源码级护栏：`src/` 不得出现永久删除 |

---

## 五、UI 全量明细（181 / 181）

### 5.1 按测试类分布

| 条数 | 测试类 |
|---:|---|
| 38 | `ShellUiTests` |
| 30 | `Stage9UiTests` |
| 18 | `Stage9RelationshipUiTests` |
| 17 | `MergeUiTests` |
| 12 | `KeepSelectionViewModelTests` |
| 12 | `RestoreDialogViewModelTests` |
| 11 | `TrayLifecycleTests` |
| 9 | `KeepSelectionTests` |
| 9 | `TrayDialogTests` |
| 8 | `MainWindowSmokeTests` |
| 6 | `WindowsRecycleBinRuntimeTests` |
| **4** | **`FileMoveUiTests`** |
| 2 | `CleanupRuntimeWalkthroughTests`、`RecycleBinRestoreRuntimeTests`、`RestoreRuntimeWalkthroughTests` |
| 1 | `DuplicateRuntimeWalkthroughTests` |

> 合计 16 个类、181 条用例，**全部通过**（真实 `Show()` 窗口，含系统托盘、模态对话框、运行时走查）。

### 5.2 Step 3 直接相关的 UI 测试（全部通过）

| 测试 | 断言的安全/行为 |
|---|---|
| `FileMoveUiTests.MoveButton_IsEnabledOnlyWhenARowAndALibraryAreSelected` | 按钮三态（无行/无库/齐全） |
| `FileMoveUiTests.MovePlan_IsBlocked_WithTheCoreMessages` | 校验失败时原样转述 Core 文案，且**不弹确认窗口** |
| `FileMoveUiTests.Move_RefreshesThePackageRelationshipCache` | 移动后音效包关系缓存**失效并刷新**（RED-CHECK ②） |
| `FileMoveUiTests.Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed` | 没算过的不替用户算（RED-CHECK ③） |

---

## 六、构建

```
已成功生成。
    0 个警告
    0 个错误
=== 退出码 0 ===
```

`dotnet build --no-incremental`（全量重编，非增量），覆盖 `WENSoundCleaner.Core` / `WENSoundCleaner.App` / `WENSoundCleaner.Tests` / `WENSoundCleaner.UiTests` / `WENSoundCleaner.Benchmarks`。

---

## 七、正式库只读校验（`mode=ro`）

`E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db`：

| 项 | 实测 | 基线 | 一致 |
|---|---|---|---|
| 文件大小 | `372,097,024` B | `372,097,024` B | ✅ |
| `user_version` | `2` | `2` | ✅ |
| `Libraries` | 5 行 | 5 | ✅ |
| `Files` | 537,953 行 | 537,953 | ✅ |
| `Operations` | 142 行 | 142 | ✅ |
| 索引数量 | 7 | 7 | ✅ |
| `sqlite_stat1` | 存在 | 存在 | ✅ |
| 用户表 | `Files` / `Libraries` / `Operations` | 同 | ✅ |
| `Files.Bitrate` | 有 | 有 | ✅ |
| `Operations.FileCount` | 有 | 有 | ✅ |

索引明细：`IX_Files_FileHash`、`IX_Files_LibraryId`、`IX_Files_Status`、`IX_Operations_BatchId`、`IX_Operations_OperatedTime`、`UX_Files_LibraryId_FullPath`、`UX_Libraries_RootPath`。

> **结论**：正式库**结构不变**、**未被本轮测试写入**。满足项目铁律 1 的验收标准。

---

## 八、与 Step 3 施工基线的对比

| 指标 | Step 3 施工后基线 | 本轮实测 | 差异 |
|---|---|---|---|
| Core 通过数 | 666 | **666** | 0 |
| UI 通过数 | 181 | **181** | 0 |
| Build 警告/错误 | 0 / 0 | **0 / 0** | 0 |
| 正式库 | 见 §七 | 见 §七 | 0 |

**无回归。** 本轮是对既有基线的**独立复现**，不是新增改动后的结果。

---

## 九、未实施项与遗留边界（如实列出）

> 以下来自 `.workbuddy-ai/step3-final-audit-report.md`（上一轮**只读**审计）。**本轮均未实施**，故本轮测试**不覆盖**它们。

### 9.1 审计建议「进入下一阶段前解决」——**仍未实施**

| 编号 | 问题 | 严重度 | 是否损坏数据 |
|---|---|---|---|
| **R1** | `OperationGate` **只覆盖「扫描 ↔ 移动」**；Hash / 清理 / 合并 / 整包删除 / 空文件夹清理 / 撤销 / 补读**都不拿闸门** | 中 | 否 |
| **R2** | 界面**未在「移动进行中」阻止**启动 Hash / 清理 / 补读：`CanStartHash`（`MainViewModel.cs:949`）、`CanRunCleanup`（:981）、`CanStartScan`（:941）、`CanStartMetadataBackfill`（:1522）及 `Start*Async` 守卫（:1070/:1347/:1535）**均无 `IsMovingFile`** | 中 | 否（Hash 会造成一次**可自愈**的 `UNREADABLE`） |

**最小修复方案（本轮未实施，仅记录）**：4 处 `Can*` 各加 `&& !_isMovingFile`；3 处 `Start*Async` 各加 `if (IsMovingFile) return;`。属界面层最小改动，不触碰 Core。

### 9.2 可留后续版本

| 编号 | 项 | 说明 |
|---|---|---|
| R3 | **库根边界**：文件正好位于音频库根目录时，移动后的「局部扫描」退化为整库扫描 + 全表 `ANALYZE`（`ScanScope.cs:146` / `AudioScanService.cs:314`）。**不误标 MISSING**，但范围被放大。建议先与产品确认语义 | 低-中 |
| R4 | 「移动 → 扫描」短窗口**无真实并发测试**（现有测试用桩件预置结果） | 低 |
| R5 | 一次移动完成后界面刷新**无条件跑全表 `GROUP BY FileHash`**（`RefreshAfterMoveAsync` → `Duplicates.RefreshAsync`） | 低 |
| R6 | `FileMoveService.cs:256-259` 的 `TargetExtensionNotSupported` **无测试**（Step 2 遗留） | 低 |
| R7 | `FileMoveWorkflow.cs:135-142` 的 `ScanThrew` 分支 **无测试** | 低 |

### 9.3 已确认「好」的结论（不变）

- 四条硬安全性质（绝不覆盖 / 移动不丢 Hash·元数据 / 异常·取消·部分结果都不误标 MISSING / 同步失败既不谎报成功也不反向搬回）**全部落地，且都有测试 + RED-CHECK 证据**；**未发现任何静默数据损坏路径**。
- 六项 RED-CHECK 全部验证的是**真实安全行为**，非实现细节。
- 测试**未触碰**正式数据库、正式音效文件、历史回收站条目。

---

## 十、本轮行为声明

- ✅ **未修改任何代码**：本轮仅执行测试、构建与只读校验，未对 `src/` / `tests/` 做任何写入。
- ✅ **未触碰正式音效库**：未对 `E:\WEN Sound Cleaner Data` 或任何真实音频目录执行读写（仅 `check-real-db.py` 以 `mode=ro` 只读打开正式库）。
- ✅ **未写入正式数据库**：未对正式库执行任何 SQL 写操作或移动/删除。
- ✅ **未清空/触碰历史回收站条目**：本轮无任何回收站操作。
- ✅ 本报告**如实列出**未实施项与未覆盖分支，**没有**为通过验收而降低断言、跳过测试或扩大自动修复范围。

---

## 十一、附录：证据与文件位置

| 内容 | 位置 |
|---|---|
| Core 测试结果（原始） | `E:/Temp/step3-verify/core.trx` |
| UI 测试结果（原始） | `E:/Temp/step3-verify/ui.trx` |
| 正式库只读校验脚本 | `.workbuddy-ai/tools/check-real-db.py` |
| Step 3 施工验收报告 | `.workbuddy-ai/step3-construction-report.md` |
| Step 3 最终验收审计报告（只读） | `.workbuddy-ai/step3-final-audit-report.md` |
| Step 3 施工前审计 | `.workbuddy-ai/step3-pre-construction-audit.md` |
| 本机硬件不稳诊断 | `.workbuddy-ai/bsod-diagnosis-report.md` |

> ⚠️ **硬件提醒**：本机内存子系统仍不稳（见 `bsod-diagnosis-report.md`）⇒ 本次**单次全绿**可作「当前状态一致」的证据，但**次数统计不宜作强证据**；内存问题处理后再做多轮稳定性验证更可靠。
