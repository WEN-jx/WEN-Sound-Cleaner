# Stage 9.2 · 「音效库对比」重构 + 新增「音效包重复清理 / 合并」

> 需求来源（第一轮）：用户对现有「音效库对比」的抱怨 ——
> 结果页**只显示「一侧被完全覆盖」**、**没有方向**：看完不知道是 A 被 B 覆盖还是反过来，
> 而这恰恰是用户决定「删哪一个、往哪个方向合并」的唯一依据。
>
> 需求来源（第二轮，**架构级修正**）：第一轮实现把**两个不同层级**的功能混在了一起。
> 用户的原话：
>
> > 「上一版实现的核心问题不是『对比信息不够详细』，而是把两个不同层级的功能混在了一起。」
>
> 于是本阶段最终形态是**两个互不越界的层级**：

```
WEN Sound Cleaner
├─ 精确重复            （文件级别：找到完全相同的文件、决定删除哪一个）
└─ 音效包重复清理       （音效包级别：判断两个音效包是什么关系）
    ├─ A 有多少 / B 有多少 / 相同多少 / A 独有多少 / B 独有多少
    ├─ 谁完全包含谁 / 谁内容更完整
    └─ 决定：A → B 或 B → A
```

**核心判据（本轮修正的灵魂）**：

| | 精确重复 | 音效包重复清理 |
|---|---|---|
| 层级 | **文件** | **音效包 / 文件夹** |
| 判断依据 | SHA-256 **相同** | 两个包的**完整差异**（相同/独有/冲突） |
| 核心问题 | 「这两个**文件**完全一样，删哪一个？」 | 「这两个**音效包**是什么关系？」 |
| 允许出现的按钮 | `[保留 A] [保留 B]` | `[A → B] [B → A]`、`[删除整个音效包 A/B]` |
| **绝不允许** | —— | ⛔ **任何文件级的「保留 A / 保留 B」** |

> 「这里绝对不能出现：[保留 A] [保留 B] 这样的文件级按钮。
> 因为当前页面讨论的是『两个音效包的关系』，不是具体文件。」

**这一条不是靠「记得别写」来保证的，而是靠类型系统**：
`MergeAction` 只有 `Copy` / `Skip` 两个取值 —— 「保留哪一份具体文件」在代码里**根本表达不出来**。

---

## 一、修改文件列表

### 1.1 第一轮（26 个）

#### Core（12 个）

| 文件 | 新建/改 | 为什么 |
|---|---|---|
| `FolderDiff/DiffEntry.cs` | 新建 | 差异的**最小单元**：`DiffCategory{Identical,OnlyInA,OnlyInB,Conflict}` + `FileSideInfo`（一侧的路径/大小/Hash/属性）+ `DiffEntry`。`HashKnown` = **两侧都算过 Hash**，用来区分「内容确认相同」和「有一边没算」。 |
| `FolderDiff/FolderRelation.cs` | 新建 | **结论**：`Identical / AContainsB / BContainsA / Differ` + `Title` / `Explanation` / `CompletenessConclusion`。⚠️ 冲突**阻断**包含判定 —— 这是「文件数量更多 ≠ 文件更全」在代码里的落点。 |
| `FolderDiff/FolderComparison.cs` | 新建 | **唯一**的分类实现 `Build(...)`，一次算完四类 + 计数 + 关系。放在 Core 是为了让 UI 和测试用同一份判断，不可能出现「界面说一套、测试验另一套」。 |
| `Merge/MergeTypes.cs` | 新建 | `MergeDirection` / `MergeAction` / `MergeItemReason` 三个枚举。 |
| `Merge/MergePlan.cs` | 新建 | 预览用的**只读**计划：每条的动作 + `CopyCount/IdenticalCount/ConflictCount/TargetOnlyCount/CopyBytes/CanExecute/CanDeleteSource`。预览上的每个数字都来自它，界面不自己算。 |
| `Merge/MergeResult.cs` | 新建 | 执行结果（逐条 + 核对结论 + 源包删没删）。**理论值 vs 实际值分开**（和 Stage 7 一致）。 |
| `Merge/MergeProgress.cs` | 新建 | 进度上报（节流）。 |
| `Merge/IMergeFileCopier.cs` | 新建 | 复制的**测试接缝**。生产实现用 `File.Copy(overwrite: false)` —— 目标已有同名文件时**必定失败**，从语言层面排除覆盖。 |
| `Merge/MergeService.cs` | 新建 | 合并本体。**只做四件事、顺序不能变**：算计划 → 复制 → 逐个核对（只信磁盘）→ 才允许删源包。**没有第二套删除逻辑**。 |
| `Database/DatabaseService.cs` | 改 | 新增 `GetFolderComparison`（一次 SQL 读出四类差异，**不重算 Hash**）、`ReadPackageFiles` / `ReadPackageFilesForMerge`、`FindLibraryContaining`、`UpsertMergedFile`（合并登记用 **upsert**，因为唯一约束是 `(LibraryId, FullPath)` 按库）。新增 `MaxDiffFilesPerSide = 20_000`。 |
| `PathHelper.cs` | 改 | 新增 `CombineRelative`（纯拼接相对路径，不 normalize —— 目标包路径已归一化过，再 normalize 会把 `..` 语义带进来）。 |
| `Duplicates/PackagePairService.cs` | 改 | `IPackagePairService` 上暴露 `GetFolderComparisonAsync`，让 UI 从既有入口拿到完整差异。 |

#### App（9 个）

| 文件 | 新建/改 | 为什么 |
|---|---|---|
| `ViewModels/FolderDiffRows.cs` | 新建 | 两类界面行：`DiffFileRow`（一个文件的展示文本）和 `DiffCategoryRow`（四个分类摘要行）。⭐ **懒加载**：`Files` 只在 `IsExpanded` 变 true 时才造，且有 `MaxRows = 2_000` 上限 —— 这是「默认只显示摘要」在内存上的落实。 |
| `ViewModels/MergeWindowViewModel.cs` | 新建 | 合并窗口的视图模型：方向、预览数字、冲突行、执行、结果。**自己不做任何决定、不碰任何文件**。 |
| `MergeWindow.xaml` / `.xaml.cs` | 新建 | 合并窗口（预览 + 执行 + 结果）。`OnClosing` 在执行期间拒绝关闭（连标题栏 × 一起挡）。 |
| `Services/AppServices.cs` | 改 | 注册 `Merge` —— 复用既有的整包清理。 |
| `ViewModels/PackagePairViewModel.cs` | 改 | 对比结果页的数据源重写：结论 / 完整度 / 四个分类行 / 合并入口。删掉了旧的 `ComparisonRows` 和 `SharedSummaryText`。 |
| `ViewModels/PackagePairRows.cs` | 改 | ⭐ `OverlapText` **不再返回「一侧被完全覆盖」**，改成带方向的「B 完全包含 A」/「A 完全包含 B」；删掉已死的 `ComparisonFileRow`。 |
| `Stage9View.xaml` | 改 | 对比结果页整体重写。 |
| `Stage9View.xaml.cs` | 改 | 合并入口。 |

#### 测试（4 个）+ 基准（2 个）

`FolderComparisonTests.cs`（新建）、`MergeServiceTests.cs`（新建）、`MergeUiTests.cs`（新建）、`Stage9UiTests.cs`（改）、`Stage92Verification.cs`（新建）、`Program.cs`（加 `--mode stage92` 分发）。

### 1.2 第二轮 · 架构级修正（20 个）

> 触发：用户指出第一版**把文件级和音效包级混在一起** ——
> 合并窗口上真的出现了 `保留 A / 保留 B / 两个都保留` 三个按钮，
> 对比页的分类行上出现了 `复制到 B…`。
> 用户明确要求：「尤其检查：『音效包重复清理』页面是否仍然错误地出现文件级『保留 A / 保留 B』按钮。
> 如果出现，说明实现仍然错误。」

| 文件 | 改了什么 | 为什么 |
|---|---|---|
| `Core/Merge/MergeTypes.cs` | **删掉 `ConflictResolution`**；`MergeAction` 只剩 `Copy` / `Skip` | 让「保留某一份具体文件」在类型系统里**表达不出来**。 |
| `Core/Merge/MergePlan.cs` | 新增 `IdenticalCount` | 「将跳过」必须只说「内容已相同」的那部分 —— 冲突要单独一行说，否则用户分不清。 |
| `Core/Merge/MergeResult.cs` | 结果只剩 `Copied` / `Skipped` / `Failed` | 「被替换」这个结果不存在了。 |
| `Core/Merge/IMergeFileCopier.cs` | 只改文档 | 明确 `overwrite: false` 是**唯一**的复制方式。 |
| `Core/Merge/MergeService.cs` | **构造参数从 4 个减到 3 个**（去掉 `IRecycleBinService`）；`MergeRequest` 去掉 `Resolutions`；新增 `SourceDeletionBlocker` **四道闸门** | 本层是纯音效包级的，**从不删任何单个文件** —— 所以它连回收站都不该拿到。 |
| `Core/FolderDiff/FolderRelation.cs` | 六个参数、全新措辞 | 结论要**直接说人话**：「B 包含 A 的全部内容。B 比 A 多 59 个文件。」 |
| `Core/FolderDiff/FolderComparison.cs` | 把 `IdenticalCount` 传进 `Relation` | 完整度结论需要它。 |
| `App/Services/AppServices.cs` | `Merge = new MergeService(database, new MergeFileCopier(), PackageCleanup);` | 3 参数。 |
| `App/ViewModels/MergeWindowViewModel.cs` | **删掉 `KeepAAsync` / `KeepBAsync` / `KeepBothAsync` / `Resolutions()` / `HasUnresolvedConflicts` / `UnresolvedText`**；`MergeConflictRow` 从 `record` 改成 `sealed class`（record 的自动字段 `_aIsSource` 会破坏语义）；新增 `ConflictNoteText`、`CanDeleteSource`、`CanChangeDeleteSource` | 冲突区变成**只读**。冲突**不再阻断合并**，只阻断「删除源包」。 |
| `App/MergeWindow.xaml` | **删掉三个冲突按钮和 `ResolutionText`**，换成一段说明文字；勾选框文案改成「合并完成后删除源音效包」 | 用户看到的应该是「关系」，不是「选择」。 |
| `App/MergeWindow.xaml.cs` | 删掉三个 `_Click` 处理器 | 按钮没了，处理器也没有存在意义。 |
| `App/ViewModels/PackagePairViewModel.cs` | 新增 `SummaryLineText`（四个数字）、`ShowDetails` / `ToggleDetails()`、`MergeDirection` / `IsMergeAtoB` / `IsMergeBtoA` / `DirectionSummaryText` | 默认**只给四个数字**，方向选择独立于详情。 |
| `App/ViewModels/FolderDiffRows.cs` | 删掉 `CopyText` / `CopyDirection` / `CanCopy`；冲突行的提示改成「要处理具体文件，请到「精确重复」页面」 | 分类行上不该有动作。 |
| `App/Stage9View.xaml` | 改成**五段式**（见下）；删掉每行的「复制到 B…」 | 页面的形状本身就在表达「这是两个包的关系」。 |
| `App/Stage9View.xaml.cs` | 新增 `ToggleDetailsButton_Click`；删掉 `CopyCategoryButton_Click` | 同上。 |
| `tests/Tests/FolderComparisonTests.cs` | 6 参数调用 + 新措辞断言 | —— |
| `tests/Tests/MergeServiceTests.cs` | **整体重写**，新增 `MergeAction_HasNoWayToExpressKeepingOneParticularFile` | 把「没有文件级选择」这件事**钉成一条测试**。 |
| `tests/UiTests/MergeUiTests.cs` | **整体重写**，新增 `PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton` | 扫真实视觉树，找 `保留` / `两个都` / `复制到` 三个词 —— 找到一个就红。 |
| `tests/UiTests/Stage9UiTests.cs` | 方向选择 / 只读分类行 / 默认不展开详情 | —— |
| `tools/…/Stage92Verification.cs` | 3 参数构造、请求去掉 `Resolutions`、新增「目标包里冲突文件被动过 = 没有」 | 基准也要跟着层级走。 |

---

## 二、五段式页面（用户逐条点名的结构）

`Stage9View.xaml` 第 320–685 行，一个 `ScrollViewer` 里正好五段：

| 段 | 标题 | 内容 | 绑定 |
|---|---|---|---|
| ① | 两个音效包 | A 侧 / B 侧并排：名称、路径、`文件数 · 总大小`、格式摘要、`[打开文件夹]` | `Packages.SideA/SideB` |
| ② | 核心结论 | 大字结论 + 一句话解释 + （可选）确定性提示 | `RelationTitleText` / `RelationExplanationText` / `CertaintyNoteText` |
| ③ | 对比详情 | **默认只显示四个数字**：`完全相同 N ／ A 独有 N ／ B 独有 N ／ 内容冲突 N`；旁边 `[查看详情]` | `SummaryLineText` / `DetailsButtonText` |
| ④ | 文件完整度 | 「谁内容更完整」—— 只在包含关系成立时才敢说 | `CompletenessTitleText` / `CompletenessText` / `OverlapWarningText` |
| ⑤ | 整理方式 | 方向单选 `A → B` / `B → A`（**都写明「以 X 作为最终音效包」**）+ 一句警告 + `[开始整理（合并音效包）…]` + `[删除整个音效包 A/B]` | `IsMergeAtoB` / `IsMergeBtoA` / `CanMerge` / `CanStartDelete` |

**默认绝不列出所有文件。** ③ 里的文件清单藏在 `Visibility="{Binding Packages.ShowDetails, …}"` 后面，
而且每一类再套一层 `Expander` —— `DiffCategoryRow.Files` 只在展开时才造（`MaxRows = 2_000`）。
展开后的表格列是：文件名 / 大小 / 相对路径 / 格式 / 时长 / SHA-256 / 备注 —— **没有任何操作列**。

⑤ 里那句警告是原文照抄需求：

> ⚠️ 这里的「保留」是保留【整个音效包】，不是保留某一个具体文件。
> 要处理具体文件，请到「精确重复」页面。

---

## 三、逐条对照需求

| 需求 | 落实位置 |
|---|---|
| 两个层级**绝不混在一起** | `MergeAction` 只有 `Copy`/`Skip`；测试 `MergeAction_HasNoWayToExpressKeepingOneParticularFile` |
| 音效包页**绝不能出现** `[保留 A] [保留 B]` | `PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton` 扫真实视觉树；`grep Content=` 只剩包级/导航按钮 |
| ① 两个音效包（各自多少个 / 多大） | `Stage9View.xaml` §① + `PackageSideViewModel.FileCountText/TotalSizeText` |
| ② 核心结论（**B 完全包含 A** / **B 比 A 多 59 个文件**） | `FolderRelation.Title` / `Explanation` |
| ③ 对比详情（相同 / A 独有 / B 独有 / 冲突） | `PackagePairViewModel.SummaryLineText` |
| ④ 文件完整度（**不用文件数量判断更完整**） | `FolderRelation.CompletenessConclusion`：只有 `OnlyInX == 0` **且** `ConflictCount == 0` 才敢说「更完整」，否则明说「无法判断哪一方更完整」 |
| **默认不列出所有文件** | `ShowDetails` 默认 `false`；`DiffCategoryRow` 懒加载 |
| ⑤ 方向选择**只在决定整理时出现** | §⑤ 的 `RadioButton`，且「保留」被明确解释为「保留整个音效包」 |
| §一 **「文件数量更多」≠「文件更全」** | `FolderRelation.From`；回归测试 `Comparison_NeverSaysOneSideIsFullyCovered` |
| §五.1 源独有 → 复制到目标 | `MergeService.BuildPlan`：`OnlyInSource` → `Copy` |
| §五.2 相同 → 不重复复制 | `Identical` → `Skip`；预览里单独一行「将跳过（内容已相同）」 |
| §五.3 同名不同内容 → **标记冲突、不自动删** | `Conflict` → `Skip` + `ExistingTarget`；`MergePlanItem.IsConflict` |
| §五.4 全部复制 + 验证成功后才允许删源包 | `SourceDeletionBlocker` 四道闸门 |
| §六 **必须复用现有机制** | 删源包走既有的 `IPackageCleanupService`；唯一复制点是 `File.Copy(overwrite:false)` |
| §八 **路径不同但 Hash 相同 → 判「重复」不是「冲突」** | `FolderComparison.Build` 按 **Hash** 配对（不看路径） |
| 十、**不破坏已有功能** | 只动 `FolderDiff/` `Merge/` 与 Stage 9 页面；SQLite 结构**零改动**；`MainWindow.xaml`（精确重复）、`AudioScanService`、`DatabaseService` 的扫描/Hash 路径、回收站/撤销**一行未动** |

### 删除源音效包的**四道闸门**（`MergeService.SourceDeletionBlocker`，顺序不能变）

1. `!plan.DeleteSourceAfterMerge` → 「你选择了保留源音效包，没有删除它。」
2. `core.Run.Cancelled` → 「合并被取消，没有删除源音效包。」
3. `!core.Verification.Passed` → 「核对没有通过，没有删除源音效包。」
4. `plan.ConflictCount > 0` → 「还有 N 个同名但内容不同的文件 —— 合并之后目标音效包里是它自己那一份，
   源音效包里的那一份在目标包里没有对应，删掉源包会连它们一起丢掉。所以没有删除源音效包。」

第 4 条是**本轮新加的、也是最重要的**：能不能删源包，判据是
**「目标包现在是不是已经包含了源包的全部内容」**，而不是「用户勾没勾那个框」。
界面上勾选框会被 `DeleteSourceAfterMerge` 的 setter 与 `ReloadPlanAsync` 主动**取消勾选**，
`CanChangeDeleteSource` 也会把它置灰。

---

## 四、特别测试的 10 种情况（用户点名）

| # | 情况 | 覆盖它的测试 |
|---|---|---|
| 1 | 两个音效包完全一致 | `Case01_IdenticalPackages_HaveNothingToCopy`；`FolderComparisonTests` 的 `Identical` 判定 |
| 2 | A 完全包含 B | `Case02_AContainsB_CopiesAExtraFilesIntoB` |
| 3 | B 完全包含 A | `Case03_BContainsA_NothingToCopyWhenMergingAIntoB`；`PackagePairPanel_MergesAndThenRecomputesEverything` |
| 4 | 双方各有独有文件 | `Case04_BothSidesHaveUniqueFiles`；`Completeness_NeverClaimsAIsMoreCompleteWhenBothHaveUniqueFiles` |
| 5 | 同名同 Hash | `Case05_SameNameSameHash_IsIdenticalNotConflict`；`MergeWindow_Preview_TellsExactlyWhatWillHappen` |
| 6 | 同名不同 Hash | `Case06_SameNameDifferentHash_IsAConflictAndNothingIsTouched`；`MergeWindow_ConflictsAreReadOnly_AndDoNotBlockTheMerge` |
| 7 | A → B | `Case07_Execute_AtoB_…` |
| 8 | B → A | `Case08_Execute_BtoA_…`；`SwitchingDirection_FlipsSourceAndTarget` |
| 9 | 合并后删除源包 | `Case09_Execute_DeleteSourceAfterMerge_RemovesItViaTheRecycleBin`；`AfterMerge_DeletingTheSourceBecomesAllowed` |
| 10 | **回收站撤销** | ⭐ `Merge_DeletesTheSourcePackage_AndTheExistingUndoBringsItBackWhole`：合并删源包 → `FindUndoableBatchesAsync` 自己出现这一批 → `BuildPlanAsync` 4 条全 `Ready` → `ExecuteAsync` → A 包原样回来 |

另有两条**结构级**的护栏测试（本轮新增）：

- `MergeAction_HasNoWayToExpressKeepingOneParticularFile` —— 断言 `MergeAction` 只有 2 个取值，
  且不含 `Replace` / `Overwrite` / `Keep` 之类的名字。
- `PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton` —— 打开真实视觉树，
  在**面板**和**合并窗口**两处找 `保留` / `两个都` / `复制到`，找到一个就红。

### 变异验证（新增回归测试必须真的能变红）

| 变异 | 结果 |
|---|---|
| 把 `PackageCleanupService` 目录行的 `FileStatus` 改成 `null` | `Merge_DeletesTheSourcePackage_AndTheExistingUndoBringsItBackWhole` 立刻变红（`batch.FileCount` 4 → 3），已恢复 |
| 上一轮已做过并恢复的 M1–M5（对比页） | 见 2026-10-01/02 日志 |

---

## 五、实测数据

### `--mode stage92`（30 万行临时库，第二轮修正后重跑）

```
==============================================================================
  WEN Sound Cleaner · Stage 9.2 音效库对比 + 合并 · 规模验证
==============================================================================
记录条数    : 300,000
音效包数    : 3,000
最坏一对    : A 2,932 / B 2,940 / 共有 1,466
进程位数    : 64 位

==============================================================================
  1. 完整差异：30 万行库里的最坏一对（A 2,932 / B 2,940）
==============================================================================
  写入耗时                  : 21.5 秒
  表中记录数                 : 300,000
  ANALYZE 耗时            : 0.17 秒

  耗时                    : 705 毫秒
  托管分配                  : 4.23 MB
  A 侧文件数                : 2,932
  B 侧文件数                : 2,940
  相同文件                  : 1,466（预期 1,466）
  A 独有                  : 1,466
  B 独有                  : 1,474
  内容冲突                  : 0
  关系结论                  : 两个音效包存在交集，但并非完全包含
  完整度结论                 : A 独有 1,466 个、B 独有 1,474 个 —— 并非完全包含，因此无法判断哪一方更完整。
  是否截断                  : 否
  四类相加                  : 5,872（两边文件数之和 5,872；2×1,466 + 1,466 + 1,474 + 2×0）

==============================================================================
  1b. 界面：摘要行只有 4 个，文件行点开才造
==============================================================================
  摘要行数                  : 4
  造摘要行花掉                : 576 B
  还没点开时的文件行数            : 0
  点开「A 独有」造了            : 1,466 行（这一类共 1,466 个）
  点开的花费                 : 355.1 KB
  是否被上限截断               : 否

  最坏一对：705 毫秒读完全部 5,872 个文件的差异（这是用户每次点开一对包都要等的钱）。

==============================================================================
  2. 真的合并：临时目录里的两个包（1,466 相同 / 1,446 只在 A / 1,454 只在 B / 20 个冲突）
==============================================================================
  建文件耗时                 : 3.8 秒
  A 侧文件数                : 2,932
  B 侧文件数                : 2,940
  算计划耗时                 : 43 毫秒
  算计划分配                 : 4.62 MB
  将复制                   : 1,446 个文件（361.5 KB）
  将跳过（内容已相同）            : 1,466 个
  内容冲突（两边都不动）           : 20 个
  目标包独有                 : 1,454 个
  能不能开始                 : 能
  能不能删源包                : 不能（还有内容冲突）
  执行耗时                  : 2.3 秒
  已复制                   : 1,446 个（361.5 KB）
  已跳过                   : 1,486 个
  失败                    : 0 个
  登记进数据库                : 1,446 个
  核对                    : 通过
  核对说明                  : 已逐个核对：1,446 个文件都真的在目标音效包里，大小也对得上。
  源包是否被删                : 否（你选择了保留源音效包，没有删除它。）
  目标包里的冲突文件被动过          : 没有

  合并 1,446 个文件用了 2.3 秒（620 个/秒），其中 1,446 个登记进了数据库。

==============================================================================
  完成
==============================================================================
  ✓ 全部检查通过。以上数字都来自临时目录，真实数据未被触碰。
```

⭐ 注意最后三项，它们就是本轮架构修正的**实测证据**：

- `能不能删源包 : 不能（还有内容冲突）` —— 有冲突时**拒绝**删源包，哪怕用户勾了框；
- `目标包里的冲突文件被动过 : 没有` —— 逐字节确认目标包里那 20 个同名冲突文件还是它自己那一份；
- `源包是否被删 : 否` + 源包快照逐字节不变 —— 不勾删除时源包一个字节都不动。

### `--mode stage9`（回归，确认没被改坏）

`✓ 全部检查通过` —— 最大一对 1,466 共有重复 851 ms / 1.11 MB，翻 66 页堆增长 200 B。

---

## 六、测试与构建

| 项 | 结果 |
|---|---|
| Core 测试 | **589 / 589 通过** |
| UI 测试 | **118 / 118 通过** |
| Debug 构建 | **0 警告 0 错误** |
| Release 构建 | App / Core / Tests / UiTests / Benchmarks **全部 0 警告 0 错误** |
| `--mode stage92` | **✓ 全部检查通过**（42 秒） |
| 真实库 | `user_version=2`、`Libraries=5`、`Files=537,937`、**`Operations=0`**、7 索引、3 张用户表、`sqlite_stat1` 在、**369,979,392 字节** ⇒ **未污染** |

⚠️ 解决方案级 `-c Release` 会因为**用户正在运行程序**（`WENSoundCleaner.App` 持有自己输出目录里的 `Core.dll`）
而报 `MSB3021/MSB3027`。**这不是代码问题** —— 用 `-o <临时目录>` 单独构建即可验证 0/0。

---

## 七、发现并修掉的问题（都是测试/真跑逼出来的）

1. ⭐⭐ **本轮的主问题：两个层级被混在一起。** 合并窗口上出现了 `保留 A / 保留 B / 两个都保留`，
   对比页分类行上出现了 `复制到 B…`。修法不是「把按钮藏起来」，而是**从类型系统里删掉这个概念**：
   `ConflictResolution` 整个枚举被删除，`MergeAction` 只剩 `Copy` / `Skip`。
2. ⭐ **顺带把安全故事加强了**：既然合并**没有能力**替换目标文件，
   它能弄丢东西的唯一途径就只剩「删源包」—— 于是四道闸门 + 勾选框自动取消勾选/置灰。
3. ⭐⭐ **`DeleteSourceAfterMerge` 勾选框被静默丢掉**：视图模型只改了自己的字段，
   而 `ExecuteAsync` 读的是 `plan.DeleteSourceAfterMerge`。改成 setter 里
   `Plan = _plan with { DeleteSourceAfterMerge = value };`。
4. ⭐ **「将跳过」把冲突也算进去了**：`SkipCount` 含冲突，`IdenticalCount` 不含。
   预览必须用后者，否则用户分不清「因为内容一样」还是「因为冲突」。
5. ⭐ **`record` 的自动字段破坏语义**：`MergeConflictRow` 里有个 `_aIsSource` 字段，
   它被编译器当成了 record 的一部分 ⇒ 改成普通 `sealed class`。
6. ⭐ **单侧 Hash 被当成「内容已核对」**：`DiffFileRow.HashText` 原本读 `entry.FileHash`
   （任一侧有就返回）。改用 `entry.HashKnown` ⇒ 单侧有值时正确显示「未计算」。
7. ⭐ **命名空间 `Core.Comparison` 让 `Comparison<...>` 解析成命名空间**（`CS0305`）
   ⇒ 改名 `Core.FolderDiff`。
8. ⭐ **`SizeText` 自指陷阱**：记录里有个属性叫 `SizeText` 时，`SizeText.Format(...)`
   绑到**正在声明的那个类型**（`CS0120` + `CS1503`）⇒ 必须写 `ViewModels.SizeText.Format(...)`。
9. **`MC3000`（XML 注释不能含 `--`）第三次咬人**：`<!-- ---------- 1a. ---------- -->` 非法。
10. ⭐ **基准的「四类相加」恒等式写错了**：相同/冲突**一个条目 = 两边各一个文件**，
    要各算 2 个。写成「条目数直接相加」会正好差一个 `IdenticalCount`（4,406 vs 5,872），
    看起来像真的漏了一批文件。正确式：`2×相同 + A独有 + B独有 + 2×冲突 == A + B`。
    **只有真跑一次才发现。**
11. **`xUnit2013`（不要用 `Assert.Equal` 检查集合长度）**：改成 `Assert.Single`。

---

## 八、尚未做（留给后续）

- 第二块「文件浏览 / 筛选 / 检查站」。
- 第三块「本次清理回收站 + 整包恢复」的 **App 界面**（Core 的 `CleanupSession` 已就绪；
  整包撤销的 Core 链路本次已被端到端测试覆盖）。
- Stage 9.5 / Patch 的托盘与进度保护收尾。
