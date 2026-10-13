# Stage 9.1 · 第一块「音效包重复清理 UI」完成报告

> 范围：**只做第一块**。第二块（文件浏览 / 筛选 / 检查站）与第三块（本次清理回收站）**未开始**。
> 空文件夹清理**原样保留**，未删除、未重写、未削弱。

---

## 一、产品逻辑修正（本次改动的核心）

改动前：界面把「音效包重复清理」做成了 **A / B 两栏各自独立的文件夹扫描器**
（`音效库 A + 选择文件夹 + 扫描` / `音效库 B + 选择文件夹 + 扫描`）。
这等于让用户手动再扫一遍磁盘，并且 A、B 之间没有任何真实关系。

改动后，严格按架构链正向流动，**没有反过来**：

```
精确重复  (ExactDuplicate)          ← 唯一负责「发现重复关系」
   ↓
重复文件对 (DuplicateFilePair)
   ↓
音效包对  (SoundPackagePair)        ← 按父文件夹聚合
   ↓
包对比    (PackageComparison)
   ↓
包删除    (PackageDelete)
   ↓
清理会话  (CleanupSession)
   ↓
包恢复    (PackageRestore)          ← 第三块才做
```

- **「精确重复」负责发现重复关系。**
- **「音效包重复清理」负责把这些重复关系按父文件夹聚合起来做 A/B 对比。**
- **A / B 不是扫描出来的**，是从 `精确重复` 的结果聚合出来的；界面里**没有任何**「选择文件夹 + 扫描」的入口。
- 聚合全程在 SQLite 里 `GROUP BY` 完成，.NET 侧只拿结果行。

---

## 二、第一块实现的功能（逐条对照需求）

| 需求 | 状态 | 落点 |
| --- | --- | --- |
| 从「精确重复」派生音效包关系 | ✅ | `Core/Packages/PackagePairService` + `DatabaseService.LoadPackagePairAnalysis` |
| 包视图 / 包对视图切换 | ✅ | `PackageViewRadio` / `PairViewRadio` → `Packages.IsPackageView` / `IsPairView` |
| A ↔ B 两侧对照 | ✅ | `Packages.SideA` / `Packages.SideB` |
| **每一侧各自**的文件数 / 总大小 / 打开文件夹 | ✅ | `PackageSideViewModel.FileCountText` / `TotalSizeText` / `Tag="{Binding FullPath}"` |
| A ↔ B 共有多少个精确重复 | ✅ | `SharedSummaryText`（`COUNT(DISTINCT FileHash)`） |
| 共有重复数据量 | ✅ | `SharedBytesText`，与单包规模**分开展示** |
| 逐行重复配对 | ✅ | `ComparisonGrid`：文件名(A) / 属性(A) / 文件名(B) / 属性(B) / 大小 / 对比结论 / 备注 / SHA-256 |
| 元数据显示 | ✅ | 格式 / 时长 / Sample Rate / Bit Depth / Channels / Bitrate |
| **元数据未读取时显示「未读取」，不显示成「属性相同」** | ✅ | `ComparisonFileRow.From` 的 `MetadataIncomplete` 分支优先判断 |
| 整包删除 | ✅ | `DeleteSideAButton` / `DeleteSideBButton` → `PackageCleanupConfirmWindow` |
| 删除前明确展示包名称 / 完整路径 / 文件数量 / 总大小 / 与对方包共有多少重复文件 / 「将整个文件夹及其内容移入回收站」 | ✅ | `PackageDeleteEntry.ScaleLabelText` + `ScopeText` |
| 删除写入 `CleanupSession` / `BatchId` | ✅ | `Operations.BatchId`，一次点击 = 一个批次 |

**关键设计决定（有意为之）：**

1. **确认窗口里没有「逐个勾选 WAV」的列表。** `PackageDeletePlan` 里刻意不提供 `SharedAudio` 明细，
   避免这个窗口看起来像「勾几个 WAV 删掉」。删除单位永远是**整个文件夹**。
2. **「未选择」语义沿用 S6 的约定**，界面不出现「待删除 / 垃圾文件」字样。
3. **`ScaleLabelText` 是一个整串，不是 `<Run>` 拼的。**
   原因：`TextBlock.Text` 在内容由 `<Run>` 组成时读出来是**空字符串**，测试会静默失效。
4. **元数据「不同」的判定是：两侧都有值且不相等。** 单侧有值 / 两侧都没有 = 「未读取」。
   已证明不变式：`AttributesDiffer ⟹ 两侧都有值 ⟹ !MetadataIncomplete`，
   所以「一侧读了一侧没读」不可能被误判成「属性不同」。

---

## 三、实际 UI 结构与操作流程

### 3.1 界面结构

`MainWindow` 标签页「**音效包重复清理**」→ `Stage9View`，三列布局（`*` / 8 / 330）：

**左列 · 音效包重复清理（删除的是整个音效包文件夹）**

```
[分析重复音效包]  ( ) 按音效包   ( ) 按音效包对   [筛选____]  每页[200]  共 N 个音效包 / M 对
─────────────────────────────────────────────────────────────────────
按音效包视图：PackageSummaryList → Packages
    包名 · 文件数 · 总大小 · [打开]      ┐
    └ PackagePartnerList → Partners    ┘ 选中某包 → 右侧列出它和每个对手的共有重复数
按音效包对视图：PackagePairList → Pairs
    包 A ↔ 包 B · 共有 N 个 · [打开 A]
─────────────────────────────────────────────────────────────────────
分页：[首页][上页] 第 x / y 页 [下页][末页]
```

**中列 · A ↔ B 对照**

```
A 侧 Border (DataContext=Packages.SideA)      B 侧 Border (DataContext=Packages.SideB)
  标题 / 包名 / 完整路径                          标题 / 包名 / 完整路径
  文件数 · 总大小 · 格式                          文件数 · 总大小 · 格式
  [打开文件夹]  [删除整个音效包 A]                [打开文件夹]  [删除整个音效包 B]
─────────────────────────────────────────────────────────────────────
共有重复摘要 · 重叠提示 · 未读取提示
ComparisonGrid  文件名(A) 属性(A) 文件名(B) 属性(B) 大小 对比结论 备注 SHA-256
```

**右列 · 空文件夹清理（原样保留，未改动）**

### 3.2 操作流程

1. 打开程序 → 标签页「音效包重复清理」。
2. 点 **`分析重复音效包`** → 从「精确重复」聚合出音效包对（不扫磁盘）。
3. 用 `按音效包` / `按音效包对` 切换视图；用筛选框过滤；翻页每页 200 行。
4. 选中一个包对 → 中列出现 A / B 两侧，**各自**显示文件数、总大小、格式，各自有 `打开文件夹`。
5. 查看 `共有重复` 摘要与逐行对照表；元数据没读到的行**如实显示「未读取」**。
6. 点 **`删除整个音效包 A`**（或 B）→ 弹出确认窗口：
   - 包名称 / 完整路径 / 文件数量 / 总大小 / 与对方包共有多少重复文件
   - 明确写出「将「X」整个文件夹及其内容移入回收站」
   - 若包内有**不与对方重复**的音频，额外提示它们**也会一起被移入回收站**
   - 若包内有**未参与重复比对**的音频，单独提示
7. 确认 → 整个文件夹移入回收站 → 写 `CleanupSession`（一个 `BatchId`）→ 结果窗口。
8. 若删除导致父目录变空，自动补进右列的空文件夹清单。

---

## 四、验证结果

### 4.1 构建

| 配置 | 结果 |
| --- | --- |
| `dotnet build -c Debug` | **0 警告 / 0 错误** |
| `dotnet build -c Release` | **0 警告 / 0 错误** |

Release 产物位数：SDK `RID = win-x64` / `Architecture = x64`。
（`.slnx` 没有 `x64` 平台配置，`-p:Platform=x64` 会报 `MSB4126`；SDK 本身已是 x64，普通 `-c Release` 就是 x64 构建。）

### 4.2 测试

| 套件 | 结果 | 耗时 |
| --- | --- | --- |
| `WENSoundCleaner.Tests` (Core) | **525 / 525 通过**，失败 0，跳过 0 | 1 m 34 s |
| `WENSoundCleaner.UiTests` (真的 `Show()` 窗口) | **96 / 96 通过**，失败 0，跳过 0 | 1 m 15 s |

### 4.3 真实数据库只读检查

用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro` 打开，写不进去）：

```
数据库文件      : E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db
文件大小        : 369,979,392 字节
user_version    : 2
Libraries       : 5 行
Files           : 537,937 行
Operations      : 0 行
索引数量        : 7
sqlite_stat1    : 存在
v2 关键列       : Files.Bitrate 有 / Operations.FileCount 有
```

**结论：真实库未被污染。** `Operations = 0`（没有任何测试真的动过用户文件）、
`user_version = 2` 未变、7 个索引集合未变、`Files = 537,937` 未变、结构版本列都在。

### 4.4 规模验证（`--mode stage9`，30 万行 / 3,000 包，Release）

归档：`.workbuddy-ai/benchmark-stage9-300k.txt`

| 项 | 数字 |
| --- | --- |
| 聚合（点「分析重复音效包」走的这步） | **1,173 ms / 4.11 MB 托管分配** |
| 产出 | **13,001 对包 / 3,002 个包**，未被截断 |
| 排序 | `Pack-A ↔ Pack-B · 共有 1466 个` 排第一，全序不降 |
| 界面第一页 | **200 行（= 每页上限）花 78.78 KB** |
| 如果一次性全造 13,001 个对象 | **约 5 MB**（所以没这么干） |
| 最大一对详情 | A 2,932 / B 2,940 个，共有 1,466 个 → **850 ms / 1.11 MB / 1,466 行，未截断** |
| 典型一对详情 | 874 ms |
| 清理批次查询（40 批） | 78 ms / 47.3 KB |
| 精确重复统计 | 36,466 组 / 72,932 个文件，147 ms |
| **翻完 66 页后堆增长** | **200 B**（4.24 MB → 4.24 MB） |

**结论：内存和「包对数量」有关，和「文件总数」无关；界面行只按当前页造，翻页不会让内存随页码增长。**
基准用的**全部是生产代码本身**，没有为基准加任何后门或开关，也**没有为了基准改动生产逻辑**。

### 4.5 变异测试（确认测试真的在测东西）

故意把修复逐个撤掉，确认测试真的变红，再恢复：

| 变异 | 结果 |
| --- | --- |
| M1 删掉 `MetadataIncomplete` 分支 | 2 个测试变红 ✅ |
| M2 一次性物化全部包对（不分页） | 2 个测试变红 ✅ |
| M3 忙碌中允许重新分析 | 1 个测试变红 ✅ |
| M4 把 A 的数据也填进 B | 6 个测试变红 ✅ |
| M5 `UnsharedFileCount => 0` | 最初只有 1 个测试红 → 加强断言后按预期变红 ✅ |

M5 暴露了一个**真的弱断言**：`FindAll<TextBlock>` 会找到 `Visibility="Collapsed"` 的元素，
所以「字符串在视觉树里」**不等于**「用户看得见」。已改为直接断言该 `TextBlock` 的 `Visibility == Visible`。

变异已全部恢复，`grep -rn "MUTATION" src/ tests/ tools/` 无残留。

---

## 五、文件改动清单

### 新建

| 文件 | 说明 |
| --- | --- |
| `src/WENSoundCleaner.App/ViewModels/PackageDeletePlan.cs` | 整包删除的确认数据（包名 / 路径 / 文件数 / 总大小 / 与对方共有多少 / 不重复的也会一起走） |
| `tools/WENSoundCleaner.Benchmarks/Stage9Verification.cs` | `--mode stage9` 规模验证 |
| `.workbuddy-ai/benchmark-stage9-300k.txt` | 基准输出归档 |

### 重写

| 文件 | 说明 |
| --- | --- |
| `src/WENSoundCleaner.App/ViewModels/Stage9ViewModel.cs` | 删掉 `ColumnA`/`ColumnB`/`ScanColumnAsync` 全套；改为 `Packages` 一个 `PackagePairViewModel`；空文件夹清理模块**逐字保留** |
| `src/WENSoundCleaner.App/Stage9View.xaml` | 三列新布局；无「选择文件夹 + 扫描」入口 |
| `src/WENSoundCleaner.App/Stage9View.xaml.cs` | 事件转发；空文件夹处理器保留 |
| `src/WENSoundCleaner.App/PackageCleanupConfirmWindow.xaml` | 标题「确认删除整个音效包」；明确写「整个文件夹」 |
| `tests/WENSoundCleaner.UiTests/Stage9UiTests.cs` | 28 个测试（含保留的 3 个空文件夹测试） |

### 修改

| 文件 | 说明 |
| --- | --- |
| `src/WENSoundCleaner.App/Services/AppServices.cs` | 注册 `PackagePairs`（`IPackagePairService`） |
| `src/WENSoundCleaner.App/ViewModels/PackagePairRows.cs` | 加 `HashedFileCount`；修正 `ComparisonFileRow.From` 的注释 |
| `src/WENSoundCleaner.App/ViewModels/PackagePairViewModel.cs` | 加 `TotalPairCount`/`VisiblePairCount`/`SelectPairAsync`/`PackagesDeleted` |
| `src/WENSoundCleaner.App/MainWindow.xaml` | 标签页「音效包清理」→「**音效包重复清理**」 |
| `tests/WENSoundCleaner.UiTests/MainWindowSmokeTests.cs` | 删除按钮白名单更新为三个精确的整包名 |
| `tools/WENSoundCleaner.Benchmarks/Program.cs` | 加 `--mode stage9` 分发 |

### 删除

| 文件 | 说明 |
| --- | --- |
| `src/WENSoundCleaner.App/ViewModels/PackageColumnViewModel.cs` | 旧的「单栏文件夹扫描器」视图模型，**整条路径已不可达** |

---

## 六、仍然守住的不变式

- **只有 `App/Services/WindowsRecycleBinService.cs` 会碰用户文件**；`NoPermanentDeleteTests` 扫 `src/` 找 `File.Delete(` / `Directory.Delete(`，**没有豁免机制**。
- **绝不永久删除**，一律回收站。
- **Core 里没有任何 UI 类型**。
- **A / B 不是扫描出来的** —— 用 `Analyze_StillWorksAfterTheAudioFilesAreGoneFromDisk` 钉死：
  把音频文件从磁盘上删掉，重新分析，数字**一模一样**。
- **空文件夹清理原样保留**（`Stage9ViewModel` 里相关代码 38 处引用，未动）。

---

## 七、下一步（**未开始，等指示**）

- **第二块**：文件浏览 / 筛选 / 检查站（文件名 / 音效包 / 完整路径 / 格式 / 大小 / 修改时间 / 时长 / Sample Rate / Bit Depth / Channels / Bitrate / Hash + 筛选排序 + `[打开音效包]` / `[查看重复]`）。**当前不做。**
- **第三块**：本次清理回收站（`CleanupSession` / `BatchId` 视图 + 整包恢复，**禁止直接覆盖**）。**当前不做。**

**第一块到此为止，停下来等实际打开程序确认。**
