# WEN Sound Cleaner · Stage 6 完成报告

> 重复组查看 / 文件对比 / 「保留」选择
> 版本 `0.4.0` · Stage 6 · 只做决定，不动文件

---

## 1. 修改的文件

| 文件 | 改了什么 |
|---|---|
| `src/WENSoundCleaner.App/ViewModels/DuplicateViewModel.cs` | 重写。新增 `DuplicateFileRow`（可变的 `ObservableObject`，带 `IsKept`）、`DetailRow`、File Details 渲染、保留选择的全部 API（`KeepCount` / `HasAnyKeep` / `HasKeepInCurrentGroup` / `GetKeptFileId` / `KeepSnapshot` / `ClearCurrentGroupKeep` / `ClearAllKeeps`）、`OnGroupFilePropertyChanged` 不变式、`_applyingKeep` 重入保护、`ReplaceGroupFiles` 订阅维护 |
| `src/WENSoundCleaner.App/MainWindow.xaml` | 「精确重复」页改成三栏；新增组内文件列表（含「保留」单选框列）、File Details 检查器、「取消本组保留」「清除全部选择」「复制完整路径」按钮；**修复了「保留」单选框的绑定**（见 §16） |
| `src/WENSoundCleaner.App/MainWindow.xaml.cs` | 新增两个纯事件转发：`ClearGroupKeepButton_Click` / `ClearAllKeepsButton_Click`；复制按钮文案改为「复制完整路径」。**没有新增任何业务逻辑、没有一行 SQL** |
| `src/WENSoundCleaner.Core/AppInfo.cs` | 版本 `0.3.0` → `0.4.0`，Stage 描述更新 |
| `tests/WENSoundCleaner.UiTests/MainWindowSmokeTests.cs` | 去掉文件内重复的 STA 辅助实现，改用共享的 `StaTestHost`；断言补上 Stage 6 的新按钮；`CreateWindow` 增加「传入已有 `AppServices`」的重载 |
| `tests/WENSoundCleaner.UiTests/KeepSelectionViewModelTests.cs` | 磁盘指纹改为复用夹具方法，去掉重复实现 |
| `tests/WENSoundCleaner.UiTests/DuplicateFixture.cs` | 新增 `DiskFingerprint()` 与 `AudioFileCount()`，供多个测试共用 |
| `tests/WENSoundCleaner.UiTests/StaTestHost.cs` | 新增 `Click(ButtonBase)`、`FindButtonByContent`（按钮点击走真实的 `ClickEvent` 路由） |
| `tools/WENSoundCleaner.Benchmarks/Program.cs` | 新增 `--mode stage6` 路由；文档补上用法 |
| `tools/WENSoundCleaner.Benchmarks/DuplicateBenchmark.cs` | 种子数据方法与 `SeedResult` 改为 `internal`，供 Stage 6 验证复用（**逻辑一行未改**） |

## 2. 新增的文件

| 文件 | 作用 |
|---|---|
| `src/WENSoundCleaner.App/ViewModels/KeepSelection.cs` | 「保留」选择的会话状态：`Dictionary<string, long>`（组 Key = SHA-256 → `Files.Id`）。**只活在内存，不写数据库** |
| `tests/WENSoundCleaner.Tests/DuplicateGroupStage6Tests.cs` | 13 个用例：重复组语义与分页确定性（含 `UNREADABLE` 排除、分页全覆盖、顺序符合文档） |
| `tests/WENSoundCleaner.UiTests/KeepSelectionTests.cs` | 9 个用例：`KeepSelection` 的纯内存行为 |
| `tests/WENSoundCleaner.UiTests/KeepSelectionViewModelTests.cs` | 12 个用例：视图模型层的选择行为、跨组/跨页保持、Session 语义、数据库与磁盘安全 |
| `tests/WENSoundCleaner.UiTests/DuplicateRuntimeWalkthroughTests.cs` | **真实 WPF 运行时流程测试**（18 步全走一遍） |
| `tests/WENSoundCleaner.UiTests/BindingErrorCollector.cs` | 挂 `PresentationTraceSources.DataBindingSource`，把「绑定失败」变成可断言的错误 |
| `tests/WENSoundCleaner.UiTests/StaTestHost.cs` | 共享的 STA 测试宿主（超时保护、消息循环、视觉树查找、点击） |
| `tests/WENSoundCleaner.UiTests/TempDataRoot.cs` | 临时数据目录（按连接串精确清连接池） |
| `tools/WENSoundCleaner.Benchmarks/Stage6Verification.cs` | 30 万行规模的 Stage 6 验证程序（`--mode stage6`） |
| `.workbuddy-ai/benchmark-stage6-300k.txt` | 规模验证的完整输出存档 |
| `.workbuddy-ai/stage6-report.md` | 本文件 |

## 3. 删除的文件

**无。**

（`tests/WENSoundCleaner.UiTests/BindingProbeTests.cs` 是定位问题时临时写的探针，
定位完成后已删除，从未进入最终代码。）

---

## 4. UI 结构

「精确重复」页是三栏。**没有复制任何第三方界面**，参考的只是
`音频库 → 列表 → 详情` 这个通用布局思路。

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ WEN Sound Cleaner                                                            │
├──────────────┬───────────────────────────────────────────────────────────────┤
│              │  [精确重复]  文件列表                                          │
│  音频库       ├──────────────────────────────┬────────────────────────────────┤
│              │ 重复组：33,348 · 重复文件：    │ ×3 · SHA-256: 0F1E2D…          │
│  ┌────────┐  │ 75,299 · 理论可释放：2.55 GB   │ [取消本组保留] [清除全部选择]   │
│  │库 A     │  │ 口径：仅统计 ACTIVE…           ├────────────────────────────────┤
│  │E:\SFX   │  ├──────────────────────────────┤ 保留 │文件名│大小│时间│状态│路径│
│  └────────┘  │ [重新统计] 每页组数[50▾]       │  ○   │a.wav │…   │…   │…   │…  │
│              │ [首页][上一页][下一页][末页]    │  ●   │b.wav │…   │…   │…   │…  │  ← 用户点这里
│              │ 第 1 / 667 页 · 共 33,348 组    │  ○   │c.wav │…   │…   │…   │…  │
│              ├──────────────────────────────┤────────────────────────────────┤
│              │ 份数/单文件大小│本组总大小│可释放│已标记保留 1 组。这只是当前程序… │
│              │ 3 份 · 4.88 KB │14.65 KB │9.77 KB│ 选中一个文件，这里显示它的详细…│
│              │ 3 份 · 3.91 KB │11.72 KB │7.81 KB├────────────────────────────────┤
│              │ …              │…        │…      │ 文件名   b.wav                 │
│              │                │         │       │ 完整路径 E:\SFX\…\b.wav        │
│              │                │         │       │ 文件大小 5,000 字节            │
│              │                │         │       │ 修改时间 2026-01-01 00:00:00   │
│              │                │         │       │ 状态     ACTIVE                │
│              │                │         │       │ SHA-256  0F1E2D…（完整 64 位） │
│              │                │         │       │ 时长     —                     │
│              │                │         │       │ 采样率   —                     │
│              │                │         │       │ 位深     —                     │
│              │                │         │       │ 声道数   —                     │
│              │                │         │       │ 格式     —                     │
│              │                │         │       ├────────────────────────────────┤
│              │                │         │       │ [打开所在文件夹][复制完整路径]  │
├──────────────┴──────────────────────────────┴────────────────────────────────┤
│ 扫描 / Hash： [开始扫描][暂停][继续][取消]  [计算 Hash]                        │
│ 扫描状态 …  数量 …  错误 …    [████████████████]                              │
│ Hash 状态 …                    [████████████████]                              │
├──────────────────────────────────────────────────────────────────────────────┤
│ 扫描结果…  Hash 结果…  数据目录：E:\WEN Sound Cleaner Data                      │
└──────────────────────────────────────────────────────────────────────────────┘
```

三栏的含义：

| 位置 | 内容 | 对应概念 |
|---|---|---|
| 左 | 音频库列表 | 素材从哪来 |
| 中 | 统计 + 分页 + **重复组列表** | 有哪些内容完全一样的文件 |
| 右 | **组内文件列表（含「保留」）+ 文件详情** | 这一组有哪几份、每一份是什么 |

**整个界面没有任何删除 / 移动 / 重命名 / 回收站入口。**
这一条由 `MainWindowSmokeTests.MainWindow_ProvidesNoWayToDeleteAnything` 断言守住
（扫描界面里所有按钮文字，出现「删除/Delete/移除/回收站/清理/一键」即失败）。

用词纪律：只有「**保留**」和「**未选择**」，**没有**「待删除 / 准备删除 / 将被删除 / 垃圾文件」。

## 5. Duplicate Group 数据流

```
用户点「重新统计」/ 启动时
        │
        ▼
DuplicateViewModel.RefreshAsync()  →  LoadPageAsync(1)
        │
        ├─► IFileQueryService.GetDuplicateSummaryAsync()
        │     SQL: SELECT COUNT(*), SUM(CopyCount), SUM(FileSize*(CopyCount-1))
        │          FROM (SELECT FileHash, COUNT(*) CopyCount, MIN(FileSize) FileSize
        │                FROM Files WHERE FileHash IS NOT NULL AND Status='ACTIVE'
        │                GROUP BY FileHash HAVING COUNT(*)>1)
        │     → DuplicateSummary { GroupCount, FileCount, RecoverableBytes }
        │     → SummaryText / SummaryDetailText（界面顶部）
        │
        └─► IFileQueryService.GetDuplicateGroupsAsync(page, PageSize)
              SQL: … GROUP BY FileHash HAVING COUNT(*)>1
                   ORDER BY MIN(FileSize)*(COUNT(*)-1) DESC, FileHash
                   LIMIT @size OFFSET @offset
              → PagedResult<DuplicateHashGroup> { Items, Page, TotalCount, TotalPages }
              → Groups (ObservableCollection<DuplicateGroupRow>)，**只放当前这一页**
              → PageText（第 x / y 页 · 共 n 组）

用户点中某一组（DataGrid.SelectedItem 双向绑定 Duplicates.SelectedGroup）
        │
        ▼
DuplicateViewModel.SelectGroupAsync()
        │
        └─► IFileQueryService.GetFilesByHashAsync(group.FileHash, limit: 500)
              SQL: SELECT … FROM Files WHERE FileHash=@hash AND Status='ACTIVE'
                   ORDER BY Id LIMIT 500
              → GroupFiles (ObservableCollection<DuplicateFileRow>)
              → 每行的 IsKept 从 KeepSelection 恢复（这是跨组保持的关键）
              → SelectedGroupFile = 第一行（**只用于显示详情，绝不自动标记保留**）
```

**分页顺序为什么是确定的：** 排序键是 `MIN(FileSize)*(COUNT(*)-1) DESC, FileHash`。
`FileHash` 是 `GROUP BY` 的键，天然唯一 ⇒ 这个排序键**不可能有并列** ⇒ 构成一个**全序** ⇒
每一页的内容被唯一确定，翻页不会重复也不会跳过。
**没有为此新增任何索引**（详见 §13）。

**33 万行下的对象数：** 统计是**一条聚合 SQL**（不加载任何记录）；
重复组**只加载当前页**（≤ 每页组数）；组内文件**只在用户点开某一组时才查**，且有 500 条硬上限。
所以无论库里是 3,000 条还是 330,000 条，界面持有的对象都是常数级。

## 6. Selection 数据流

```
用户在「保留」单选框上点一下
        │
        ▼
RadioButton.IsChecked = true
        │  （TwoWay 绑定，显式 RelativeSource —— 见 §16）
        ▼
DuplicateFileRow.IsKept = true   →  PropertyChanged("IsKept")
        │
        ▼
DuplicateViewModel.OnGroupFilePropertyChanged(sender, e)
        │
        ├─ 重入保护：_applyingKeep == true 就直接返回
        │  （否则「程序替用户取消别的行」会被当成「用户又点了一下」）
        │
        ├─ 用户取消勾选 → _selection.Clear(组 Key)，刷新状态
        │
        └─ 用户勾选
              ├─ _selection.Keep(组 Key, FileId)      ← 覆盖写，等价于「选 B 自动取消 A」
              ├─ ApplyKeepToRows(keptFileId)          ← 把同组其他行的 IsKept 置 false
              └─ RaiseKeepStates()                    ← 通知界面刷新 KeepCount 等

组 Key  = DuplicateHashGroup.FileHash（一个 Hash 就是一个组，天然稳定唯一）
值     = Files.Id
存储   = Dictionary<string, long>，StringComparer.Ordinal
```

**跨组 / 跨页为什么不会丢：** 选择存在 `KeepSelection` 里，
和「当前显示哪一页」「当前选中哪一组」**完全无关**。
翻页只是把 `Groups` 换掉；切组时 `SelectGroupAsync()` 会按 `FileHash`
把每行的 `IsKept` 从 `KeepSelection` 恢复出来。所以 `A → B → A`、`第 1 页 → 第 2 页 → 第 1 页`
选择都还在。

**Session 语义：** 关掉程序就没了 —— 因为**从来没有被持久化过**。
换一个全新的 `DuplicateViewModel` 等价于重新打开程序，`KeepCount` 一定是 0。

## 7. 数据库有没有变化

**没有任何变化。**

- `Files` / `Libraries` / `Operations` **三张表的结构一行未改**。
- **没有**新增 `SelectedFileId` / `KeepFileId` / `UserSelection` / `DuplicateGroupId`
  字段或表。选组用的 Key 是已有的 `Files.FileHash`，**不需要**给数据库加 GroupId。
- **没有 schema 迁移，`user_version` 保持 `1`。**
- 点「保留」不产生任何 `UPDATE Files` / `INSERT Operations` / `DELETE Files`。

由 `KeepSelectionViewModelTests.Keep_DoesNotChangeTheDatabase` 守住：
选择前后各取一次**整库指纹**（三张表的行数、主键和、`FileSize` 合计、NULL Hash 计数，
以及 `Files` 表每行 `Id|Status|Hash|FullPath` 的 `GROUP_CONCAT`），
断言完全相等；并额外断言 `Operations == 0`。

## 8. 有没有任何文件系统操作

**整个 Stage 6 没有任何文件系统写操作。**

- 代码里没有 `File.Move` / `File.Copy` / `File.Delete` / `Directory.Create*` /
  `Recycle` / 元数据写入。唯一涉及的 `File.Exists` 是「打开所在文件夹」按钮的**只读**前置检查。
- 「打开所在文件夹」只调用 `explorer.exe /select,<path>`，**不移动、不改名、不删除**。
- 测试全程只用临时目录（`TempDataRoot` / `TempDirectory`），
  由 `KeepSelectionViewModelTests.Keep_DoesNotTouchAnyFileOnDisk` 守住：
  记录每个文件的名字 / 大小 / 写入时间 / 创建时间的**磁盘指纹**，断言选择前后完全一致，
  且文件数量不变。

## 9. Build 结果

```
dotnet build WENSoundCleaner.slnx              （Debug）  → 0 警告 0 错误
dotnet build WENSoundCleaner.slnx -c Release   （Release）→ 0 警告 0 错误
```

没有使用任何 `#pragma warning disable`，没有为了让测试通过而放宽任何断言。

## 10. Core 测试结果

```
dotnet test tests/WENSoundCleaner.Tests  →  已通过! 失败: 0，通过: 209，总计: 209
```

比 Stage 5 的 196 个多了 13 个，全部来自新增的
`DuplicateGroupStage6Tests.cs`：

| 用例 | 守住的语义 |
|---|---|
| `UnreadableCopies_AreExcludedFromTheGroup` | `UNREADABLE` 不算重复 |
| `Group_Disappears_WhenEveryCopyIsUnreadable` | 一组全变成 `UNREADABLE` 后整组消失 |
| `GroupFiles_AllShareTheSameHashAsTheGroup` | 组内文件 Hash 与组 Key 一致 |
| `GroupFiles_ContainNoMissingDeletedOrUnreadableCopies` | 排除 `MISSING` / `DELETED` / `UNREADABLE` |
| `GroupFiles_NeverIncludeFilesWithoutAHash` | 排除 Hash 为 NULL |
| `DuplicateGroupPaging_IsDeterministicAcrossRepeatedPasses` | 重复请求同一页结果一致 |
| `DuplicateGroupPaging_FollowsTheDocumentedOrder` | 可释放空间非递增；同值时 Hash 升序 |
| `DuplicateGroupPaging_CoversEveryGroupExactlyOnce`（5 组参数） | 各种页大小下不重不漏 |
| `Summary_MatchesWalkingEveryPage_ForStage6Groups` | 统计值 = 逐页累加值 |

## 11. UI 测试结果

```
dotnet test tests/WENSoundCleaner.UiTests  →  已通过! 失败: 0，通过: 25，总计: 25
```

| 文件 | 用例数 | 覆盖 |
|---|---|---|
| `MainWindowSmokeTests.cs` | 3 | 窗口能加载（全部页签的绑定都挂上）；重复面板控件齐全；**界面没有任何删除入口** |
| `DuplicateRuntimeWalkthroughTests.cs` | 1 | **真实 WPF 运行时 18 步流程**（见 §12） |
| `KeepSelectionTests.cs` | 9 | `KeepSelection` 纯内存行为：初始为空 / 记录 / 同组覆盖 / 同文件无变化 / 多组独立 / `Clear` / `ClearAll` / `Snapshot` 是独立副本 / 拒绝空 Key |
| `KeepSelectionViewModelTests.cs` | 12 | 默认全不选、选中一个、**选 B 自动取消 A**、多组独立、取消本组、清除全部、**跨组切换保持**、**跨页往返保持**、重新统计保持、**换新视图模型即清空（Session 语义）**、**选择不改数据库**、**选择不碰磁盘** |

合计 **209 + 25 = 234 个测试全部通过**。

## 12. 运行时 WPF 测试结果

`DuplicateRuntimeWalkthroughTests.Stage6Walkthrough_RealWindow_KeepsSelectionAcrossGroupsAndPages`
把窗口**真的 `Show()` 出来**（离屏 + 全透明，但 HWND 照建、布局照跑、绑定照挂），
在临时数据库里灌入 30 个重复组（2 个 3 份组 + 28 个 2 份组，共 62 个文件），
然后按用户会走的路走一遍：

| # | 步骤 | 结果 |
|---|---|---|
| 1 | 启动 WPF | ✅ |
| 2 | 打开「精确重复」页 | ✅ |
| 3 | 显示统计 | ✅ 断言 `SummaryText` 含「重复组：」「理论可释放：」 |
| 4 | 显示第一页的重复组 | ✅ 30 组；断言组列表有 4 列 |
| 5 | 点击一个 Group | ✅ 通过 `DataGrid.SelectedItem` 走真实的 `SelectionChanged` → `SelectGroupAsync` |
| 6 | 显示组内文件 | ✅ 3 份，全是 `ACTIVE`，**默认一个都没勾** |
| 7 | 点击一个文件 | ✅ 走 `GroupFileDataGrid.SelectedItem` |
| 8 | 显示 File Details | ✅ 11 行；路径/状态/SHA-256 正确；5 项元数据都是「—」 |
| 9 | **选择一个「保留」** | ✅ 直接设置视觉树里那个 `RadioButton.IsChecked`，断言 `IsKept == true`、`KeepCount == 1` |
| 10 | 切换 Group | ✅ 换到第 2 组，`KeepCount` 仍为 1 |
| 11 | 返回原 Group | ✅ |
| 12 | **确认 Selection 仍然存在** | ✅ 那一行的单选框仍然是勾上的 |
| 13 | 翻页 | ✅ 每页组数改成 25，点「下一页」→ 第 2 / 2 页，5 组 |
| 14 | 返回原页 | ✅ 点「上一页」→ 第 1 / 2 页，25 组 |
| 15 | **确认 Selection 仍然存在** | ✅ `KeepCount == 1`，重开那一组后单选框仍是勾上的 |
| 16 | 复制完整路径 | ✅ 点「复制完整路径」，无异常；剪贴板可读时断言内容 = 完整路径 |
| 17 | 确认没有异常 | ✅ `BindingErrorCollector` 收集到的绑定错误 **0 条** |
| 18 | 退出程序 | ✅ `window.Close()`，触发 `MainViewModel.Dispose()` |

**另外**：真实发布程序（Release exe）也实际启动过一次，进程稳定存活 8 秒后被手动结束，
没有崩溃、没有弹窗。

> 这个测试不是「锦上添花」，它是**唯一**能发现 §16 那个 bug 的测试。

## 13. 30 万规模测试结果

```
dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage6 --rows 300000
```

完整输出存档在 `.workbuddy-ai/benchmark-stage6-300k.txt`。

**数据构成**（复用 Stage 5 的种子数据基座）：

| 类别 | 数量 |
|---|---|
| `Files` 总行数 | **300,000** |
| 唯一文件 | 224,700 |
| 2 份组 | 24,999 组（49,998 文件） |
| 3 份组 | 8,334 组（25,002 文件） |
| 多份组（20 份） | 15 组（300 文件） |
| **重复组合计** | **33,348** |
| **重复文件合计** | **75,299** |
| 理论可回收 | 2.55 GB |

**验证结果（全部 ✓）：**

| 项 | 结果 |
|---|---|
| 重复统计（组数 / 文件数 / 可回收字节） | 33,348 / 75,299 / 2.55 GB —— 与写入预期**完全一致** |
| 全量分页走一遍（每页 1000 组） | 取回 **33,348** 组，耗时 11.61 秒 |
| 有没有组被翻到两次 | **0 个重复** |
| 顺序是否满足「可释放降序，同值 Hash 升序」 | ✅ 全序成立 |
| 逐页累加的文件数 | 75,299 = 统计值 |
| 逐页累加的可回收字节 | 2.55 GB = 统计值 |
| 每一组是否都 ≥ 2 份 | ✅ |
| **第一页**（第 1 页，50 组） | ✅ 内容与全量顺序第 1–50 段完全一致 |
| **中间页**（第 333 页，50 组） | ✅ 与第 16,601–16,650 段完全一致 |
| **最后一页**（第 667 页，48 组） | ✅ 与末尾 48 组完全一致 |
| **组内文件查询**（最大的组，20 份） | ✅ 20 份，全 `ACTIVE`，Hash 一致，大小一致 |
| **组内文件查询**（3 份组） | ✅ 3 份，全 `ACTIVE`，Hash 一致 |
| **组内文件查询**（2 份组） | ✅ 2 份，全 `ACTIVE`，Hash 一致 |

**没有新增任何索引。** Stage 5 的实测结论（`原有索引 + ANALYZE` 足够，
候选索引只快约 2×、代价是 +20.2% 体积 / 插入慢 15%）在本阶段继续成立：
组内文件查询在 30 万行下仍是 **亚毫秒级**，分组分页 300–385 ms。

## 14. 内存 / 分页验证

| 项 | 结果 |
|---|---|
| 每取一页重复组的分配字节 | **14,440 字节**，页码 1 / 166 / 333 / 500 / 667 上**几乎完全相同** |
| 是否随页码增长 | ❌ 不增长 —— 说明实现是「SQLite 只返回一页」，不是「先全读出来再切页」 |
| 界面同时持有的对象 | 当前页重复组 ≤ 50 + 当前组的文件 ≤ 20（硬上限 500）+ 详情 11 行 = **≤ 81 个对象** |
| 库里有多少数据 | 300,000 行 / 75,299 个重复文件 |

Stage 5 的分页内存基准也仍然成立（翻完 3,000 页托管内存只涨 55.63 KB）。

**结论：30 万行没有、也不会被加载进界面。**

## 15. 发现的问题

### 问题 1（严重）：DataGrid 单元格模板里「保留」单选框的绑定根本不回写

**现象：** 界面看起来完全正常，但用户点「保留」之后视图模型收不到任何东西 ——
`IsKept` 仍是 `false`、`KeepCount` 仍是 `0`。**不报错、不崩溃、没有任何提示。**

**定位过程：** 用同一份 `DataTemplate` 做对照实验：

| 场景 | 是否回写 |
|---|---|
| `ItemsControl` + `{Binding Flag, Mode=TwoWay}` | ✅ 回写 |
| `DataGrid` + `{Binding Flag, Mode=TwoWay}` | ❌ **不回写** |
| `DataGrid` + `TextBox`（`{Binding Text}`） | ✅ 回写（TextBox 自己会推源） |
| `DataGrid` + 显式 `Source=` / `RelativeSource=` | ✅ 回写 |
| `DataGrid` + 外面包一层 `Grid` / `ContentControl` | ❌ 仍然不回写 |

诊断细节：绑定的 `Status = Active`、`DataItem` 就是那一行、`Mode = TwoWay`、
`DataContext` 引用相等、`UpdateSourceTrigger = Default`（= `PropertyChanged`）——
**一切看起来都对**，但目标属性的 `setter` 从来没有被调用过
（用一个记录每次写入的探针对象验证：日志为空）。
显式调用 `bindingExpression.UpdateSource()` 能写进去，说明绑定本身没坏，
是「DataContext 解析出来的 TwoWay 绑定在 DataGrid 单元格里丢失了源更新」。

**影响面：** `RadioButton` 和 `CheckBox` 都中招（都是 `ToggleButton` 系）。
也就是说，**任何在 `DataGridTemplateColumn` 里用 `{Binding X, Mode=TwoWay}` 绑
`ToggleButton.IsChecked` 的写法都是坏的**，而且完全静默。

### 问题 2（一般）：`MainWindowSmokeTests` 里有一份重复的 STA 测试辅助实现

`RunOnStaThread` / `PumpDispatcher` / 视觉树查找在冒烟测试和新的运行时测试里各写了一份。
复制出来的那份还**没有超时保护** —— 一旦代码走进 `MessageBox` 分支，测试会永久挂住。

## 16. 修复的问题

### 修复 1：给「保留」的绑定一个显式源

`src/WENSoundCleaner.App/MainWindow.xaml`：

```xml
<!-- 坏掉的写法（已弃用） -->
<RadioButton Content="保留" IsChecked="{Binding IsKept, Mode=TwoWay}" />

<!-- 现在用的写法 -->
<RadioButton Content="保留"
             IsChecked="{Binding DataContext.IsKept,
                                 Mode=TwoWay,
                                 RelativeSource={RelativeSource FindAncestor,
                                                             AncestorType=DataGridRow}}" />
```

从单元格往上找到所在行，再用行上的 `DataContext`（也就是那一行的 `DuplicateFileRow`）。
XAML 里写了完整的注释说明为什么不能用直觉写法。

**验证这个修复是真的有效（而不是碰巧过了）：**
把 XAML 临时改回 `{Binding IsKept, Mode=TwoWay}` → 重新构建 → 运行时流程测试**变红**，
失败信息正是「点了界面上的「保留」单选框之后，视图模型必须收到这个选择。」
→ 再改回 `RelativeSource` → 测试**变绿**。

### 修复 2：统一 STA 测试宿主

删掉 `MainWindowSmokeTests` 里那份重复实现，全部改用共享的 `StaTestHost`。
那份实现**带 60 秒超时**，超时会抛出「很可能走进了 MessageBox 分支」的明确错误，
而不是让测试永久挂住。

### 修复 3：把「绑定失败」变成可断言的东西

新增 `BindingErrorCollector`：挂上 `PresentationTraceSources.DataBindingSource`
（级别 `SourceLevels.Error`），收集绑定错误，测试结束时断言「一条都没有」。

> 这一条很重要：**绑定失败不会崩溃，只会让界面空着。**
> 没有它，「窗口能打开 + 单元测试全绿」和「功能其实是坏的」可以同时成立。

### 顺带确立的两条纪律

- 新的回归测试写完后，**把对应的修复临时撤掉、确认测试真的变红、再恢复** ——
  否则可能是个永远为绿的假测试。Stage 6 的两个关键修复都做了这一步。
- 断言要守住「行为」，不为过测试而放宽阈值；不用 `#pragma warning disable`。

## 17. 未完成的项目

以下都是**按设计**留到后续阶段的，不是遗漏：

| 项 | 属于 |
|---|---|
| 真正的删除 / 移入回收站 | **Stage 7** |
| 撤销 / 恢复 | **Stage 8** |
| 音频元数据解析（`Duration` / `SampleRate` / `BitDepth` / `Channels` / `Format` 仍是 NULL） | 后续阶段。**元数据为空不阻塞 Stage 6**，详情面板一律显示「—」，**绝不拿扩展名去猜格式** |
| 音频试听 / 波形 / 频谱 | V2+ |
| 高级搜索 / 元数据编辑 / 虚拟集合 / UCS / AI 打标 / AI 命名 / 相似度搜索 / Embedding / Sound Family / DAW 集成 | V2+ |
| 深页 OFFSET 成本（Stage 4 遗留） | 记录在案，暂不处理 |

**明确记下、但本阶段一行都没实现：** `Duplicate Group` 已经是一个「虚拟逻辑分组」的概念，
将来可以自然延伸到 Collection / Favorite / Smart Collection / Search Result ——
**但 Stage 6 一个都没有做。**

## 18. Stage 6 是否达到验收标准

| 验收项 | 结果 |
|---|---|
| Build 0 错误 0 警告 | ✅ Debug + Release 都是 0 / 0 |
| 全部 Core 测试通过 | ✅ 209 / 209 |
| 全部 UI 测试通过 | ✅ 25 / 25 |
| 真实 WPF 运行时测试（打开 / 加载 / 翻页 / 点组 / 看组内文件 / 看详情 / 选保留 / 跨组保持 / 跨页保持） | ✅ 18 步全通过，0 条绑定错误 |
| 30 万+ 规模测试 | ✅ 300,000 行 / 33,348 组全部通过 |
| 安全：不删除 / 不移动 / 不复制 / 不改名 / 不进回收站 / 不撤销 / 不改原始文件 / 不写库 | ✅ 无任何文件系统写操作；数据库指纹前后一致 |
| 真实数据库仍是 0 / 0 / 0 且 `user_version = 1` | ✅ 49,152 字节，0/0/0，7 个索引不变，无 `sqlite_stat1` |
| 架构：Core 无 WPF；UI 不直接写 SQL；33 万文件不全部进界面内存 | ✅ Core 无 `System.Windows.*`；`MainWindow.xaml.cs` 无 SQL；单页分配恒定 14 KB |
| 「保留」语义：默认全不选、一组最多一个、不自动挑、不写库、跨组跨页保持、关掉即消失 | ✅ 21 个专项测试 |
| 重复组定义保持 Stage 5 语义 | ✅ 未改：`FileHash` 相同 **且** `ACTIVE` **且** `FileHash IS NOT NULL` **且** `COUNT(*) >= 2` |

**结论：Stage 6 达到验收标准。**

## 19. 是否可以进入 Stage 7

**可以。** 前置条件已经全部满足：

- 真实库干净（0/0/0、`user_version = 1`、索引不变），Stage 7 的删除 / 回收站操作
  可以在这个基础上安全地设计。
- 「保留」选择已经是**会话内的确定性状态**（组 Key = `FileHash`，值 = `Files.Id`），
  Stage 7 可以直接把它当作「哪些要留、哪些进入清理流程」的输入。
- 界面已经明确区分了「保留 / 未选择」，**没有**任何「待删除」字样，
  Stage 7 引入「清理」概念时不会与现有语义冲突。
- 铁律不变：**绝不自动删除；任何删除都要用户确认；默认走回收站，永不永久删除。**

不过按照约定，**Stage 6 到此停止，不自动进入 Stage 7。**

---

# Stage 6 STOP

**Stage 6 已完成，按要求停在「用户选定保留哪一份」这一步。
没有实现任何删除、移动、重命名、回收站、撤销功能。
不自动进入 Stage 7。**
