# Stage 5 · 精确重复检测（SHA-256）—— 完成报告

日期：2026-09-29
产品版本：`AppInfo.Version = 0.3.0` / `Stage = "Stage 5 · 精确重复检测（SHA-256）"`

---

## 1. 修改文件

### Core（`src/WENSoundCleaner.Core/`）

| 文件 | 改了什么 |
|---|---|
| `Database/DatabaseService.cs` | ① `GetFilesByHash` 补 `AND Status = 'ACTIVE'`（**一致性修复**，见下）；② 新增 `GetDuplicateSummary()`（一条聚合 SQL 算出组数/文件数/可回收字节，不加载任何记录）；③ 新增 `Analyze()`；④ 新增 `OpenConnection()`，并让 `CreateCommand()` 复用它（连接串唯一来源） |
| `Query/IFileQueryService.cs` | 文档明确写清「重复检测**故意跨音频库**，不提供 `libraryId` 筛选」及原因 |
| `Query/FileQueryService.cs` | 新增 `GetDuplicateSummaryAsync()`（`Task.Run` 真正把工作移出界面线程） |
| `Query/FileQuery.cs` | 新增 `DefaultDuplicateGroupPageSize = 50` |
| `Scanner/AudioScanService.cs` | 扫描收尾（`workspace` 释放之后）刷新一次查询统计信息 |
| `Hashing/AudioHashService.cs` | Hash 批次提交之后刷新一次查询统计信息 |
| `AppInfo.cs` | 版本号 / 阶段名 |

### App（`src/WENSoundCleaner.App/`）

| 文件 | 改了什么 |
|---|---|
| `MainWindow.xaml` | 右侧改为 `TabControl`（「文件列表」+「精确重复」）；**两处 `ProgressBar.Value` 补 `Mode=OneWay`**（见第 9 节，这是一个从 Stage 3 潜伏至今的启动崩溃）；**没有任何删除入口** |
| `MainWindow.xaml.cs` | 新增 `MainWindow(MainViewModel)` 构造函数（为可测试性 + 强化「外壳可替换」）；新增重复面板的事件转发（刷新 / 每页组数 / 四个翻页 / 选中组 / 打开所在文件夹 / 复制路径）。**不含一行 SQL** |
| `ViewModels/MainViewModel.cs` | 持有 `Duplicates`；扫描/Hash 结束后自动刷新重复信息；`FormatSize` 委托给 `SizeText`；基类改为 `ObservableObject` |

### Tests

| 文件 | 改了什么 |
|---|---|
| `tests/WENSoundCleaner.Tests/TempDirectory.cs` | 新增 `CreateFileFromBytes`（制造「只差 1 个字节」的场景） |
| `tests/WENSoundCleaner.Tests/TempDatabase.cs` | 新增 `GetIndexNames()` / `Execute()`；`OpenConnection()` 改为委托给 `DatabaseService`；**`Dispose()` 的全局清池改为按连接串限定的清池**（见第 11 节） |
| `tests/WENSoundCleaner.Tests/DatabaseServiceTests.cs` | 同一处全局清池改为限定清池 |
| `tests/WENSoundCleaner.Tests/ScaleTests.cs` | 新增 `DuplicateSummary_IsComputedBySqlite`（2 万行） |

### Tools

| 文件 | 改了什么 |
|---|---|
| `tools/WENSoundCleaner.Benchmarks/Program.cs` | 新增 `--mode duplicate` 分派；把 7 个辅助方法由 `private` 改为 `internal` 供复用。**原有 30 万行扫描基准逻辑一行未动** |

### 解决方案

| 文件 | 改了什么 |
|---|---|
| `WENSoundCleaner.slnx` | 加入 `tests/WENSoundCleaner.UiTests` |

---

## 2. 新增文件

### 生产代码

- `src/WENSoundCleaner.Core/Query/DuplicateSummary.cs` — 三个统计数字（`GroupCount` / `FileCount` / `RecoverableBytes`）
- `src/WENSoundCleaner.Core/Database/DatabaseStatistics.cs` — 统计信息刷新的**失败软化**封装（失败只记一条 `JobError`，绝不让任务失败）
- `src/WENSoundCleaner.App/ViewModels/ObservableObject.cs` — `INotifyPropertyChanged` 基类
- `src/WENSoundCleaner.App/ViewModels/SizeText.cs` — 字节数格式化（B/KB/MB/GB/TB）
- `src/WENSoundCleaner.App/ViewModels/DuplicateViewModel.cs` — 重复面板视图模型，**零 WPF 引用**

### 测试

- `tests/WENSoundCleaner.Tests/DuplicateDetectionTests.cs` — 19 条（用户要求的 11 个场景全覆盖）
- `tests/WENSoundCleaner.Tests/DatabaseStatisticsTests.cs` — 8 条
- `tests/WENSoundCleaner.Tests/CoreDependencyTests.cs` — 3 条（把「Core 不得依赖界面框架」变成可执行断言）
- `tests/WENSoundCleaner.UiTests/` — **新项目**：`WENSoundCleaner.UiTests.csproj` + `MainWindowSmokeTests.cs`（3 条）

### 工具与存档

- `tools/WENSoundCleaner.Benchmarks/DuplicateBenchmark.cs` — 独立重复检测基准（`--mode duplicate`，11 个小节）
- `.workbuddy-ai/benchmark-stage5-duplicate.txt` — 完整基准输出存档
- `.workbuddy-ai/tools/check-real-db.py` — 只读校验真实库的脚本（`mode=ro` 打开，物理上写不进去）
- `.workbuddy-ai/memory/MEMORY.md`、`.workbuddy-ai/memory/2026-09-29.md` — 长期约定与当日进展

---

## 3. 删除文件

**没有删除任何既有文件。**

需要说明一处当天内的搬迁：`tests/WENSoundCleaner.Tests/MainWindowSmokeTests.cs` 先创建在 Core 测试项目里，
发现 `UseWPF` 会破坏该项目的编译环境后，**移到了新建的 `tests/WENSoundCleaner.UiTests/`**。
它最终不存在于 Core 测试项目中，但这不是「删除既有文件」。

---

## 4. API 架构变化

### 新增的公开 API

```
DatabaseService.GetDuplicateSummary()          → DuplicateSummary
DatabaseService.Analyze()                      → void
DatabaseService.OpenConnection()               → SqliteConnection（连接串唯一来源）
IFileQueryService.GetDuplicateSummaryAsync()   → Task<DuplicateSummary>
FileQueryService.GetDuplicateSummaryAsync()    → Task<DuplicateSummary>
FileQuery.DefaultDuplicateGroupPageSize        = 50
```

### **唯一一处语义变更**（必须明确指出）

`DatabaseService.GetFilesByHash` 加了 `AND Status = $active`。

原因：分组 SQL 里的 `CopyCount` 只统计 `ACTIVE` 文件，但原来的 `GetFilesByHash` 不筛状态。
两者不一致会出现**标题写「3 份」、下面却列出 4 个文件**（多出来的那个是 MISSING/DELETED）。
这不是新增功能，是修正一个真实的不一致。

### 刻意保持不变的结构

用户明确要求复用 Stage 4 的分页结构，因此以下**原样未动**：
`GetDuplicateHashGroupsPaged`、`DuplicateHashGroup`、`PagedResult<T>`、`FileQuery` 的分页语义（`MaxPageSize = 1000`）。

### 架构分层（保持不变）

```
WPF (MainWindow.xaml/.cs)      ← 只有事件转发 / 弹窗 / 系统外壳调用
        ↓
ViewModel (MainViewModel / DuplicateViewModel)   ← 零 WPF 引用
        ↓
Core 接口层 (IFileQueryService / IScanService / IHashService / ILibraryService)
        ↓
Core 实现 + SQLite
```

---

## 5. 测试数量

| 项目 | 数量 |
|---|---|
| `WENSoundCleaner.Tests`（Core） | **196 / 196 通过** |
| `WENSoundCleaner.UiTests`（界面） | **3 / 3 通过** |
| **合计** | **199 / 199 通过** |

Stage 5 相对 Stage 4（165 条）的增量：

| 新增测试文件 | 条数 |
|---|---|
| `DuplicateDetectionTests` | 19 |
| `DatabaseStatisticsTests` | 8 |
| `CoreDependencyTests` | 3 |
| `ScaleTests` 新增 1 条 | 1 |
| `MainWindowSmokeTests`（新项目） | 3 |
| **合计** | **+34** |

用户要求的 11 个场景逐条对应：

| 要求场景 | 对应测试 |
|---|---|
| 两个完全相同的文件 | `TwoIdenticalFiles_FormOneGroupWithTwoFiles` |
| 三个完全相同的文件 | `ThreeIdenticalFiles_FormOneGroupWithRecoverableTwoCopies` |
| 只差 1 个字节 | `FilesDifferingByOneByte_HaveDifferentHashesAndNoGroups` |
| 同名不同内容 | `SameFilenameInDifferentFolders_WithDifferentContent_IsNotDuplicate` |
| 同样大小不同内容 | `SameFileSize_WithDifferentContent_IsNotDuplicate` |
| 一份 MISSING | `MissingCopies_AreExcludedFromTheGroup` / `Group_Disappears_WhenEveryCopyIsMissing` |
| 一份 DELETED | `DeletedCopies_AreExcludedFromTheGroup` / `Group_Disappears_WhenEveryCopyIsDeleted` |
| Hash 为 NULL | `FilesWithoutHash_NeverParticipateInDuplicateDetection` |
| 多组（A→3, B→2, C→4） | `MultipleGroups_AreAggregatedCorrectly`（3 组 / 9 文件 / 28,000 字节） |
| 分页（100+ 组） | `GroupPaging_CoversEveryGroupExactlyOnce`（120 组 → 3 页 50/50/20） |
| 30 万行规模 | 见第 6 节（独立手动基准） |

补充测试：`GetFilesByHash_*` 4 条、`Summary_MatchesWalkingEveryPage`、`EmptyLibrary_HasNoDuplicates`、
`AllUniqueFiles_ProduceNoGroups`、`GroupPaging_LastPageHasRemainder`。

**构建结果：0 警告 0 错误。** 未使用任何 `#pragma warning disable`，未放宽任何阈值，未删除任何测试。

---

## 6. 30 万行测试结果

数据规模：**300,000 行** → 33,348 个重复组 → 75,299 个重复文件 → 理论可回收 **2.55 GB** → **667 页**（每页 50 组）。

三个统计数字与写入时的预期**完全一致**（基准第 8 节自行比对）：

```
重复组数   : 33,348（预期 33,348）✓
重复文件数 : 75,299（预期 75,299）✓
理论可回收 : 2.55 GB（预期 2.55 GB）✓
```

### 查询耗时（毫秒，越低越好）

| 查询 | ① 忘了跑 ANALYZE | ② **生产配置**（原有索引 + ANALYZE） | ③ 再加候选索引 |
|---|---|---|---|
| 重复统计（一次 GROUP BY） | 213.1 | **135.5** | 68.1 |
| 分组第 1 页 | 421.5 | **252.6** | 127.5 |
| 分组第 100 页 | 427.4 | **253.3** | 134.6 |
| 分组最后一页（667） | 451.6 | **279.8** | 157.8 |
| **组内文件（点开某一组）** | 75.9 | **0.3** | 0.3 |

**结论：生产配置 = 原有索引 + `ANALYZE`，不加新索引。**

---

## 7. 内存表现

| 指标 | 结果 |
|---|---|
| 单页分配（重复统计） | 2,128 字节 |
| 单页分配（分组页） | 14,440 字节 |
| 单页分配（组内文件） | 18,536 字节 |
| 20 页抽样翻页前托管内存 | 320.72 KB |
| 20 页抽样翻页后托管内存 | 330.38 KB |
| **20 页翻页净增长** | **9.66 KB** |
| 单页最大分配 | 14,400 字节 |

单页分配量**与表里有多少行无关**（这是「没有把 33 万个 Hash 读进内存」的直接证据）。
20 页翻页总增长不到 10 KB，说明翻页不累积。

---

## 8. SQLite 查询性能

### ⭐ 本阶段最重要的发现

**「按 Hash 取一组」这条查询原本根本没在用 `IX_Files_FileHash`。**

原因：SQLite 没有统计信息时，优化器对**任何**等值条件都按「大约命中 10 行」估算。
于是 `Status='ACTIVE'`（实际 30 万行）和 `FileHash='xxx'`（实际几行）在它眼里一样便宜，
它选了那个「顺便还能满足 `ORDER BY Id`」的 `IX_Files_Status`，结果扫遍全部 30 万条索引项 → **75.9 ms**。

查询计划对照（基准第 11 节，对照实验）：

```
▸ 没有统计信息（对照组）
    SEARCH Files USING INDEX IX_Files_Status (Status=?)      ← 选错了
    USE TEMP B-TREE FOR GROUP BY

▸ 有统计信息（生产配置）
    SEARCH Files USING INDEX IX_Files_FileHash (FileHash=?)  ← 正确
```

**同一条查询：75.9 ms → 0.3 ms，快 253 倍，而且一个新索引都不用加。**

代价：30 万行 `ANALYZE` 只要 0.18 秒，相对一次完整扫描（约 72 秒）可忽略。

### 因此做的实现

在**扫描**和**Hash 任务成功收尾后**（所有事务/连接都释放之后）各刷新一次统计信息，
封装在 `DatabaseStatistics.Refresh`，**失败软化**：失败只记一条 `JobError`，绝不让任务失败
（此时数据已全部提交，统计信息只是「让后续查询更快的辅助数据」）。

### 决定不加的候选索引（有据可查，随时可启用）

`IX_Files_Status_FileHash_FileSize`：

| 项目 | 实测值 |
|---|---|
| 数据库体积 | 120.76 MB → **145.2 MB（+24.44 MB，+20.2%）** |
| 建索引耗时 | 0.3 秒 |
| 插入 50,000 行 | 2.99 秒 → **3.52 秒（+15.1%，每行 +10.6 微秒）** |
| 折算 33 万文件 | 扫描约多花 **3.5 秒** |
| 收益 | 分组查询约 **2×**（252.6 → 127.5 ms），但**组内文件毫无改善**（0.3 → 0.3 ms） |

按用户「不做投机性索引、先复用 `IX_Files_FileHash`」的要求 → **不加**。
而且 `Analyze_DoesNotTouchSchemaVersionOrIndexes` 会断言索引集合恰好是原来那 7 个，
**任何人偷偷加这个索引都会立刻让测试变红**，逼他回来看这份代价表。

---

## 9. UI 验证

### ⭐ 运行时验证抓到一个真实的启动崩溃（本阶段最有价值的发现）

在此之前，**这个 WPF 程序从来没有被真的启动过**（只验证过编译通过）。第一次 `Show()` 就崩：

```
System.InvalidOperationException: 无法对 "WENSoundCleaner.App.ViewModels.MainViewModel"
类型的只读属性 "ScanProgressValue" 进行 TwoWay 或 OneWayToSource 绑定。
```

**根因**：`ProgressBar.Value` 来自 `RangeBase.ValueProperty`，它在注册时带了
`BindsTwoWayByDefault` —— 只写 `{Binding ScanProgressValue}` 时 WPF 按**双向**去连，
而 ViewModel 里是 `private set`（对外只读）→ 直接抛异常。

**为什么五个 Stage 都没发现**：绑定路径是**运行期才解析的字符串**。
所以「0 错误 + 193 个测试全绿」和「程序一启动就崩」可以同时成立 ——
单元测试根本不会去 `Show()` 一个窗口。

**修法**：绑定处显式写 `Mode=OneWay`。
**没有**为了迁就 WPF 的默认值给 ViewModel 加一个谁都不该调的公开 setter ——
进度条本来就只需要单向显示。

顺手把 XAML 里所有「默认双向」的绑定目标都审了一遍（`SelectedItem`、`TextBox.Text`、
`ToggleButton.IsChecked` 同类），确认只有那两个 `ProgressBar.Value` 有问题。

### 为了不再复发，新增 `tests/WENSoundCleaner.UiTests`

`net10.0-windows` + `UseWPF`，引用 `WENSoundCleaner.App`，把窗口**真的 `Show()` 一次**。

- **为什么单独建项目**：把 `WENSoundCleaner.Tests` 改成 `net10.0-windows` + `UseWPF` 会让
  **隐式 using 集合改变**（`System.IO` 消失、`System.Windows.*` 被注入），
  一次性把 193 个已通过的 Core 测试全部编译失败。分开就互不影响。
- 为了让视图模型可注入，`MainWindow` 加了 `MainWindow(MainViewModel)` 构造函数。
- 技术要点：STA 线程 + 自己的 `Dispatcher`（否则 `await` 续体落到线程池上，WPF 绑定不允许跨线程）；
  `TabControl` 要**逐页激活**（没被选中过的页签控件根本不存在，里面的绑定从来没被解析过）。

### 三条 UI 测试

1. `MainWindow_LoadsItsXamlAndAttachesEveryBinding` — 窗口能加载，所有页签的绑定全部挂载
2. `MainWindow_RendersTheDuplicatePanelControls` — 「重新统计 / 打开所在文件夹 / 复制路径 / 开始扫描 / 计算 Hash」都渲染出来了
3. `MainWindow_ProvidesNoWayToDeleteAnything` — **界面里没有任何删除 / 清理 / 回收站入口**（把项目铁律变成可执行断言）

### ⭐ 验证这些测试真的有效

把 `Mode=OneWay` 临时撤掉 → **3/3 立刻变红**，报的就是同一个 `InvalidOperationException`。
恢复后 3/3 通过。（一个「能通过」的测试不代表它真的在测东西，这一步是必须的。）

### 真实运行确认

修复后启动 `WENSoundCleaner.App.exe`：

```
映像名称: WENSoundCleaner.App.exe
PID     : 12464
状态    : Running
会话名  : Console
窗口标题: WEN Sound Cleaner
```

修复前是**启动 1 秒内进程就消失**；现在是稳定运行、窗口正常创建。

### 完成清单

- [x] 可以查看重复组
- [x] 可以查看组内文件
- [x] UI 不直接操作 SQLite（`App` 项目里 grep 不到任何 SQL；只有 `AppServices` 组合根引用 `DatabaseService`，这是设计允许的）
- [x] Core 无 WPF 依赖（grep 全 Core 目录，唯一命中是 `IScanService.cs` 注释里的散文；并有 `CoreDependencyTests` 3 条断言守着）
- [x] 不提供自动删除（有 UI 测试守着）

---

## 10. 真实数据库是否保持 0 条记录

**是。** 用只读方式（`mode=ro`，物理上写不进去）在收工前校验：

```
数据库文件        : E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db
文件大小(字节)    : 49152
user_version      : 1

Libraries         : 0 行
Files             : 0 行
Operations        : 0 行

索引数量          : 7
  · IX_Files_FileHash
  · IX_Files_LibraryId
  · IX_Files_Status
  · IX_Operations_BatchId
  · IX_Operations_OperatedTime
  · UX_Files_LibraryId_FullPath
  · UX_Libraries_RootPath

sqlite_stat1 存在 : False
用户表            : ['Files', 'Libraries', 'Operations']
```

- 三张表全为 0 行 ✓
- `user_version` 仍为 1 ✓
- 索引**恰好还是原来 7 个**（没有那个候选索引）✓
- 无 `sqlite_stat1`（说明真实库上从未跑过 `ANALYZE`）✓

全程所有测试与基准都只用临时目录 / 临时数据库。

---

## 11. 已知问题

### 1）修掉了一个偶发失败（测试基础设施的真实缺陷）

跑全套时 `DatabaseStatisticsTests.Analyze_IsIdempotent` **偶发失败**（4 次里出现 1 次）。

**根因**：`TempDatabase.Dispose()` 调的是 **`SqliteConnection.ClearAllPools()`——一个进程级操作**，
它会顺手关掉【别的测试】正在用的空闲连接。如果它恰好打断另一个测试的 `ANALYZE`，
`sqlite_stat1` 就没被建出来，于是「前后两次快照」不一致 → 断言失败。
这也解释了为什么只有这一个测试中招：**它是唯一一个「比较两次快照」的测试**。

**修法**：改用 `SqliteConnection.ClearPool(connection)`，只清**那一个连接串**对应的池。
连接串必须来自新增的 `DatabaseService.OpenConnection()`（唯一来源）——
自己拼一个「看起来差不多」的字符串会清错池，而且**静默无效**（不报错，只是没清到）。
删目录的顺序也改成「先试删 → 删不掉再清池 → 再删」。
`DatabaseServiceTests.Data_PersistsAfterReopeningDatabase` 里的同一处一起改了。

**验证**：临时目录残留仍是 **0**（限定清池和全局清池一样有效）；修复后连续多轮全套全绿。

**诚实说明**：这个偶发失败原本就极难复现（4 次里 1 次），修复后我跑的都是绿，
所以「已根除」有充分依据但**不是统计学意义上的证明**。这个坑已经写进 `MEMORY.md`。

### 2）音频元数据列仍然是 NULL

`Duration` / `SampleRate` / `BitDepth` / `Channels` / `Format` 还没有解析（音频头解析不在 V1 这一阶段）。
因此重复面板的列是「文件名 / 类型 / 大小 / 修改时间 / 状态 / 完整路径」，
**没有放那几列** —— 不是漏了，是数据还不存在。等解析做完再加列。

### 3）深页 OFFSET 成本（Stage 4 遗留，非本阶段问题）

分组分页用的是 `LIMIT/OFFSET`，第 667 页要跳过 33,300 组。
实测第 1 页 252.6 ms、最后一页 279.8 ms —— 差异只有约 27 ms，
在「用户点一下翻页」这个场景下可以接受。真要优化就是 keyset 分页，但那属于后续阶段。

### 4）本阶段**没有**实现的东西（按要求）

删除、回收站、撤销、自动挑选保留哪一份 —— **一律没做**。
「理论可释放」是纯统计，**不是删除指令**。界面里也没有任何删除入口（有测试守着）。

---

## 12. Stage 5 是否正式完成

**是，Stage 5 正式完成。**

| 维度 | 状态 |
|---|---|
| 功能 | 精确重复检测（`FileHash` 相同 **且** `Status='ACTIVE'` **且** `FileHash IS NOT NULL`）；分组/统计全在 SQLite 侧完成；不自动挑保留文件 |
| 性能 | 30 万行实测：组内文件 **0.3 ms**；分组分页 253～280 ms；单页分配与行数无关；20 页翻页内存只涨 9.66 KB |
| UI | 只查看、无删除入口；Core 无 WPF 依赖；运行时启动验证通过；3 条 UI 测试守着 |
| 测试 | **199 / 199 通过**（Core 196 + UI 3），0 警告 0 错误；11 个要求场景全覆盖 |
| 安全 | 真实库 0 / 0 / 0，`user_version = 1`，索引集合不变，无 `sqlite_stat1`；所有测试只用临时库 |
| 索引 | 不加新索引；`ANALYZE` 单独把关键查询提升 253 倍；候选索引的代价已量化存档，随时可启用 |

**按用户要求，到此停下，不进入 Stage 6。**

下一步（Stage 6）才是「让用户选择保留哪一份」——本阶段刻意没有做任何自动选择。
