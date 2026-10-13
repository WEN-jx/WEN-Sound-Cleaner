# WEN Sound Cleaner — V1 最终封板报告

> 施工范围：从 **A-R2 已完成状态** 出发，到 **V1 封板**。
> 施工日期：2026-10-12
> 本报告所有数字均为实测，命令与原始输出均可在本机复现。
> ⚠️ 本目录**不是 Git 仓库**（只有 `.gitignore`，没有 `.git`），因此本报告不提供提交哈希或版本标签，变更以「文件清单 + 逐处说明」呈现。

---

## A. 项目现状

| 项目 | 内容 |
| --- | --- |
| 产品 | WEN Sound Cleaner —— Windows 桌面端音效素材库管理与安全清理 |
| 技术栈 | C# · **.NET 10 LTS** · WPF · Microsoft.Data.Sqlite 10.0.12 · xUnit |
| 构建环境 | SDK `10.0.401` / 运行时 `10.0.12`（`dotnet` 不在 PATH，需写完整路径） |
| 代码目录 | `E:\WorkBuddy Ai\SoundCleaner\` |
| 数据目录 | `E:\WEN Sound Cleaner Data\`（Database / Snapshot / Logs / Cache / Backup） |
| 分层 | `Core`（产品核心，零 UI 类型） + `App`（可替换的 WPF 外壳） |
| 版本号 | `1.0.0`（`AppInfo.Version` 与 exe `<Version>` 已对齐） |

### 施工起点 → 终点

| 指标 | 施工前（A-R2 完成） | 施工后（V1 封板） |
| --- | --- | --- |
| Core 测试 | 680 / 680 | **700 / 700** |
| 界面测试 | 207 / 207 | **212 / 212** |
| Build | 0 警告 0 错误 | **0 警告 0 错误**（Debug + Release 双配置） |
| 发布包 | 无 | **有**（framework-dependent / x64，带图标与版本资源） |
| 文档 | 无 README、无 docs | **README + 用户使用说明 + 已知问题与限制** |
| 应用图标 | 无 | **9 个尺寸的 .ico，已嵌入 exe** |
| 启动变化检测 | **未实现** | **已实现并验证**（24 条测试 + 4 项 RED-CHECK） |
| 正式库启动写入 | 每次启动改写 3 字节 | **零写入**（实测 SHA-256 前后一致） |

### 正式数据基线（施工前后完全一致）

| 项目 | 值 |
| --- | --- |
| 数据库大小 | `372,097,024` 字节 |
| `user_version` | `2` |
| 用户表 | `Files` / `Libraries` / `Operations`（3 张） |
| 索引 | **7 个**（`IX_Files_FileHash`、`IX_Files_LibraryId`、`IX_Files_Status`、`IX_Operations_BatchId`、`IX_Operations_OperatedTime`、`UX_Files_LibraryId_FullPath`、`UX_Libraries_RootPath`） |
| 行数 | `Libraries=5`、`Files=537,953`、`Operations=142` |
| 关键列 | `Files.Bitrate`、`Operations.FileCount` 均存在 |

---

## B. 代码变更

### B.1 新增文件（13 个）

| # | 文件 | 内容 |
| --- | --- | --- |
| 1 | `src/WENSoundCleaner.Core/Snapshot/LibraryStateSnapshot.cs` | 快照数据模型。`TopLevelEntries == null` 表示「保存时根目录不可访问」，**空列表**表示「当时确实空」 |
| 2 | `src/WENSoundCleaner.Core/Snapshot/LibraryStateStore.cs` | 原子写（`.tmp` → flush → `File.Move` 覆盖）；`TryRead` 在任何异常下返回 `null`，**永不抛** |
| 3 | `src/WENSoundCleaner.Core/Snapshot/TopLevelProbe.cs` | **只枚举一层**的探测，返回「可用/条目/原因」 |
| 4 | `src/WENSoundCleaner.Core/Snapshot/LibraryChangeDetector.cs` | 四态判定 `Unchanged` / `Changed` / `Unconfirmed` / `NotRecorded`；摘要**只讲变化项** |
| 5 | `src/WENSoundCleaner.Core/Snapshot/LibraryStateCapture.cs` | 拍快照；三种时点（`scan-completed` / `exit` / `task-completed`） |
| 6 | `tests/WENSoundCleaner.Tests/LibraryChangeDetectionTests.cs` | **19 条**测试（探测器 8 + 存取 5 + 拍快照 3 + 真实探测 3） |
| 7 | `tests/WENSoundCleaner.UiTests/LibraryChangeUiTests.cs` | **5 条**测试（横幅显隐/收起、点它不起任务、保存→读回→检测的端到端、离线不报删除） |
| 8 | `src/WENSoundCleaner.App/Assets/app.ico` | 应用图标，9 个尺寸（16→256），381,038 字节 |
| 9 | `tools/WENSoundCleaner.Benchmarks/RealDatabaseVerification.cs` | `--mode realdb`：在**正式库的副本**上测量查询耗时（正式库全程不被打开） |
| 10 | `.workbuddy-ai/tools/make-app-icon.py` | 图标生成器（纯 Python 手写 ICO，无第三方依赖，可复现） |
| 11 | `README.md` | 项目说明、环境要求、构建/发布、测试、数据位置、安全底线 |
| 12 | `docs/用户使用说明.md` | 按「你会怎么用」的顺序写的操作手册 |
| 13 | `docs/已知问题与限制.md` | 已知问题 / 可接受限制 / 测试缺口 / 未验证项 / V2 候选 |

### B.2 修改文件（12 个）

| # | 文件 | 改动 |
| --- | --- | --- |
| 1 | `Core/AppPaths.cs` | 新增 `SnapshotDirectory` 与 `LibraryStateFile`（`DataRoot\Snapshot\latest.snapshot.json`），并加入 `AllDirectories` |
| 2 | `Core/AppInfo.cs` | `Version` `0.7.0` → **`1.0.0`**；`Stage` → **`V1 正式版`** |
| 3 | `Core/Database/DatabaseService.cs` | ⭐ `Initialize()` **只在 `user_version` 与当前版本不同时**才执行 `PRAGMA user_version = N`；新增私有 `ReadSchemaVersion` |
| 4 | `App/Services/AppServices.cs` | 装配 `LibraryState`（`LibraryStateStore`）与 `Changes`（`LibraryChangeDetector`） |
| 5 | `App/App.xaml.cs` | 新增 `StartLibraryChangeCheck()`（后台线程检测 → 切回界面线程显示）；`OnExit` 中在 `_trayWindow = null` 之后保存快照 |
| 6 | `App/ViewModels/MainViewModel.cs` | 新增 `LibraryChangeNotice` / `HasLibraryChangeNotice` / `ShowLibraryChangeNotice` / `DismissLibraryChangeNotice` / `SaveLibraryStateAsync` / `TrySaveLibraryStateNow`；整库扫描**完整确认**后保存快照 |
| 7 | `App/MainWindow.xaml` | 顶层 Grid 从 3 行改为 **4 行**；新增默认折叠的 `LibraryChangeBanner`；主工作区 → `Grid.Row="2"`，状态栏 → `Grid.Row="3"` |
| 8 | `App/MainWindow.xaml.cs` | 新增 `DismissLibraryChangeBanner_Click`（只收起横幅，**不做任何别的动作**） |
| 9 | `App/WENSoundCleaner.App.csproj` | 发布元数据（Product / Company / Copyright / Version `1.0.0`）、`Platforms=x64`、`PlatformTarget=x64`、`ApplicationIcon`。**刻意不设 `RuntimeIdentifier`** |
| 10 | `tests/.../TestEnvironmentCleanupTests.cs` | 阶段 10：回收站判据从「`$I` **绝对计数**不变」改为「**新增条目里有没有属于本次探针的**」（按 `$I` 内嵌原始路径过滤） |
| 11 | `tests/.../SchemaMigrationTests.cs` | 新增 `Initialize_OnAlreadyUpToDateDatabase_DoesNotTouchTheFileAtAll`（比字节，不比版本号）；新增共享读取辅助 |
| 12 | `tools/.../Benchmarks/Program.cs` | 新增 `--mode realdb` 分发与文档 |

### B.3 关键改动说明

**B.3.1 `DatabaseService.Initialize()`：启动不再改动正式库一个字节**

`PRAGMA user_version = N` 即使写入的值与原来相同，也会改写 SQLite 第 1 页头部的
file change counter 与 version-valid-for。实测在 372,097,024 字节的正式库上会改动
**3 个字节**，并让 `.db-journal` 被安全软件搬进回收站（18 条）。

加上「版本号不同才写」的判断之后，对已经是当前版本的库，启动流程对数据库文件是
**零写入**。这是 §六.1「正式数据库前后记录」能够成立的前提。

**B.3.2 阶段 10：回收站竞态**

`TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry` 在 Core
全量并行时偶发失败。根因：它断言回收站 `$I` **绝对计数**不变，而**回收站按卷划分、
本机临时目录与回收站同在 E: 卷** ⇒ 并行跑的其他测试类往同一个回收站放条目，污染了
before/after 两次采样。这正是项目在 Plan B 期间就记下的教训。

修法是**只改测试**：判据改为「新增条目里有没有 `$I` 内嵌原始路径落在探针目录下」。
**没有**改动生产删除逻辑，**没有**删测试，**没有**放宽断言。

---

## C. 功能验收

> 每一行都给出「验收标准 / 实际测试方式 / 结果」。**未测试的功能不会出现在这里**。

| # | 功能 | 验收标准 | 实际测试方式 | 结果 |
| --- | --- | --- | --- | --- |
| 1 | 多音频库管理 | 可添加 / 列出 / 移除；嵌套与重复路径被拒；只删记录不动文件 | `LibraryServiceTests` + 真实库只读校验（5 个库全部列出） | ✅ 通过 |
| 2 | 音频文件扫描 | 增量：未变跳过、变了保留 Id 清 Hash、消失置 `MISSING` 且**不删记录** | `AudioScanServiceTests` / `ScanWorkspaceTests` / `ScanCheckpointTests` / `EndToEndScanTests`；基准实测 5,000 个真实 wav | ✅ 通过 |
| 3 | 精确重复检测 | 只有 **SHA-256 字节一致**才判重 | `DuplicateDetectionTests` / `FileHasherTests` / `AudioHashServiceTests` | ✅ 通过 |
| 4 | 音效包级重复检测 | 按父文件夹聚合，给出重复包 / 包对 | `Stage9Tests` / `PackagePairTests` / `Stage9RelationshipUiTests` | ✅ 通过 |
| 5 | 两库 A/B 对比 | 给出 A 独有 / B 独有 / 共有 | `FolderComparisonTests` / `Stage9UiTests` | ✅ 通过 |
| 6 | 音效包合并 | **只复制**源包独有文件；不删源包；同名不覆盖 | `MergeServiceTests` / `MergeUiTests` | ✅ 通过 |
| 7 | 文件夹移动与整理 | 12 项前置校验；搬完对**源父目录 + 目标父目录**做局部扫描；同步失败**绝不**自动整库扫 | `FileMoveServiceTests`(27) / `FileMoveWorkflowTests` / `FileMoveUiTests` / `MoveCommandStateUiTests`(4) | ✅ 通过 |
| 8 | 空文件夹清理 | 只清真空目录；逐个勾选 + 一次确认；进回收站 | `Stage9Tests` / `EmptyFolderView` 相关 UI 测试 | ✅ 通过 |
| 9 | 清理结果展示 | 每次清理留下可追溯批次；结果窗口列出实际动作 | `CleanupServiceTests` / `CleanupSessionTests` / `CleanupRuntimeWalkthroughTests` | ✅ 通过 |
| 10 | 撤销与恢复 | 按批次从**回收站**恢复；原位置被占**不覆盖**；批次丢失如实报告 | `RestoreServiceTests` / `RestoreRuntimeWalkthroughTests` / `RestoreDialogViewModelTests` / `RecycleBinParserTests` | ✅ 通过 |
| 11 | **启动时变化检测** | ①无变化静默进入；②有变化只报变化项；③**硬盘离线绝不报「库被删了」**；④只报告不行动 | 新增 `LibraryChangeDetectionTests`(19) + `LibraryChangeUiTests`(5)；**4 项 RED-CHECK 全部成立** | ✅ 通过 |
| 12 | 系统托盘 | 关闭 → 隐藏到托盘；菜单四项（显示/隐藏/状态/退出）；托盘不可用时**退回「关闭=退出」** | `TrayLifecycleTests`(11) / `TrayDialogTests`(9) / `TrayMenu` / `TrayTooltip` 测试 | ✅ 通过 |
| 13 | 单实例运行与唤醒 | 抢不到锁就 `Shutdown(0)`，**不建服务、不碰数据库、不开窗口**；唤醒已有窗口；锁只在 `OnExit` 释放 | `SingleInstanceTests`(**22**) + 真实运行验证（见 D-11） | ✅ 通过 |
| 14 | 数据库稳定性 | 启动对已是当前版本的库**零写入**；迁移可自愈（版本号说谎时补列） | `SchemaMigrationTests`(**7**) + 真实库 SHA-256 前后一致 | ✅ 通过 |
| 15 | 大规模音频库性能 | 53.8 万行上界面查询可用 | 300,000 行合成基准 + **正式库副本**测量（见 F） | ✅ 通过（存在已知慢点，见 H-2） |
| 16 | 清理安全底线 | 界面里**没有**永久删除 / 一键 / 自动决定入口 | `MainWindow_ProvidesNoWayToDeleteAnything`（导航标签严格等于 6 个；「删除」只允许 3 个精确名字；禁用词 4 个） | ✅ 通过 |

### C.1 本次施工中「推翻自己」的两次发现

| 发现 | 处理 |
| --- | --- |
| 启动会改写正式库 3 个字节（并往回收站丢 18 条 `.db-journal`） | 查清根因（无条件 `PRAGMA user_version`）→ 修 → RED-CHECK → 真实库复测 SHA-256 前后一致 |
| 阶段 10 的回收站测试断言的是**绝对计数** | 按项目既有教训改成按 `$I` 内嵌路径过滤 → RED-CHECK → Core 连过 3 次 |

---

## D. 测试报告（12 项完整回归）

| # | 项目 | 命令 | 实测结果 |
| --- | --- | --- | --- |
| 1 | 单实例定向 | `--filter FullyQualifiedName~SingleInstanceTests` | **22 / 22 通过**，0 失败 |
| 2 | A-R2 管道 ACL | 同上（含在其中） | **3 / 3 通过**：T1 读回真实 DACL（`AreAccessRulesProtected==true`、Allow SID 恰为当前用户、无 `WorldSid`/`AnonymousSid`）；T2 当前用户可连；T3-A 生产 ACL 通道正常唤醒 / T3-B 注入非当前用户独占 ACL ⇒ `Connect` 抛 `UnauthorizedAccessException` |
| 3 | M-B（管道名带会话号） | 同上 | **2 / 2 通过** |
| 4 | M-C（取消优先于故障 / 退避有上限 / 异常分级） | 同上 | **3 / 3 通过** |
| 5 | 托盘冒烟 | `TrayLifecycleTests` + `TrayDialogTests` | **11 / 11** 与 **9 / 9 通过**，0 失败 |
| 6 | **Core 全量** | `dotnet test tests/WENSoundCleaner.Tests` | **700 / 700 通过**，连跑 **3 次**：700、700、700（10s / 11s / 11s） |
| 7 | **界面全量** | `dotnet test tests/WENSoundCleaner.UiTests` | **212 / 212 通过**（1m12s） |
| 8 | 集成测试（真实文件系统） | Core 内含 `EndToEndScanTests` / `ScanWorkspaceTests` / `CleanupRuntimeWalkthroughTests` / `RestoreRuntimeWalkthroughTests` / `WindowsRecycleBinRuntimeTests` / `DuplicateRuntimeWalkthroughTests` | ✅ 全部通过（不依赖 Mock） |
| 9 | 大规模性能测试 | `--rows 300000` 与 `--mode realdb` | ✅ 见 F |
| 10 | 全量 Build | `dotnet build WENSoundCleaner.slnx -c Debug` / `-c Release` | ✅ **0 警告 0 错误**（两个配置） |
| 11 | **实际运行冒烟** | 启动发布包 `WENSoundCleaner.App.exe` | ✅ 窗口 HWND 创建成功（标题 `WEN Sound Cleaner`，工作集 232 MB）；**第二个实例 15 秒内自动退出（ExitCode=0）**，存活的进程数始终为 1 |
| 12 | 发布包验证 | `dotnet publish -c Release -r win-x64 --self-contained false` | ✅ 发布成功；exe 版本资源 `FileVersion 1.0.0.0` / `ProductVersion 1.0.0`；**9 张图标全部嵌入 exe**（逐张比对像素数据） |

### D.1 定向回归明细

| 测试类 | 数量 | 结果 |
| --- | --- | --- |
| `SingleInstanceTests` | 22 | ✅ 全通过 |
| `OperationGateR1Tests` | 14 | ✅ 全通过 |
| `SchemaMigrationTests` | 7 | ✅ 全通过 |
| `LibraryChangeDetectionTests` | 19 | ✅ 全通过 |
| `LibraryChangeUiTests` | 5 | ✅ 全通过 |
| `TrayLifecycleTests` | 11 | ✅ 全通过 |
| `TrayDialogTests` | 9 | ✅ 全通过 |
| `MoveCommandStateUiTests` | 4 | ✅ 全通过 |

### D.2 RED-CHECK 记录（撤掉修复 → 测试变红 → 恢复）

| # | 撤掉什么 | 哪条测试变红 | 结果 |
| --- | --- | --- | --- |
| 1 | 横幅显隐绑定改指向 `HasTaskNotice` | `Banner_ShowsTheSummary_AndCollapsesOnDismiss` | ✅ 变红（Expected `Visible` / Actual `Collapsed`） |
| 2 | 「知道了」处理器改成空方法体 | 同上 | ✅ 变红 |
| 3 | 撤掉探测器的 `!probed.Available` 判据 | `Snapshot_EndToEnd_UnreachableRoot_IsUnconfirmed_AndNeverReportsRemoval` | ✅ 变红（Expected `Unconfirmed` / Actual `Changed` —— 即「硬盘没插 = 整个库被删了」，正是最危险的那种错） |
| 4 | 让快照永远存空列表 | `Snapshot_EndToEnd_DetectsARemovedTopLevelEntry` | ✅ 变红（baseline 期望 `["Alpha","Beta"]`，实际 `[]`） |
| 5 | 阶段 10：`RealDelete.DirectoryTree` 改回 `Directory.Delete` | `RealDelete_DirectoryTree_AddsNoRecycleBinEntry` | ✅ 变红 |
| 6 | `Initialize()` 改回无条件写 `user_version` | `Initialize_OnAlreadyUpToDateDatabase_DoesNotTouchTheFileAtAll` | ✅ 变红（改动了 2 个字节，偏移 27 / 95 —— 正是页 1 头部） |

全部撤掉项**已完整恢复**；`grep -rn REDCHECK src/ tests/ tools/` ⇒ **0 命中**。

---

## E. 数据安全

### E.1 正式数据库

| 时点 | 大小 | `user_version` | 表 | 索引 | 行数 | SHA-256 |
| --- | --- | --- | --- | --- | --- | --- |
| 施工前基线 | 372,097,024 | 2 | 3 | 7 | 5 / 537,953 / 142 | `57a4090fbf41…b32bed860` |
| 施工后 | 372,097,024 | 2 | 3 | 7 | 5 / 537,953 / 142 | `675ebc9bd8ab…915c9f17e` |

**关于 SHA-256 的变化 —— 必须说清楚：**

施工过程中为了验证「实际运行冒烟」，启动过发布包。**第一次冒烟（修复前）**让数据库
文件的 3 个字节发生变化。用只读的字节级比对定位到：**变化全部落在 SQLite 第 1 页
（0–4095）头部**，具体是 file change counter（1561 → 1562）与 version-valid-for。

- `user_version`：`2` → `2`（不变）
- 页数：`90,844` → `90,844`（不变）
- **用户数据页：一个字节都没动**
- 行数、表、索引：完全一致

修复之后，**第二次冒烟让数据库文件 SHA-256 与 mtime 完全不变**（实测一致）。
也就是说：V1 正式版启动程序**不会再改动正式库文件**。

### E.2 正式音效库

| 根目录 | 施工期间被改动的文件数 |
| --- | --- |
| `H:\2` | **0** |
| `H:\1` | **0** |
| `H:\SFX` | **0** |
| `H:\AMB` | **0** |
| `H:\新下载` | **0** |

测量方式：Windows 原生递归枚举 + `LastWriteTime > 施工开始时间` 过滤（5 个根目录合计
约 22 秒；Git Bash 的 `find -newermt` 在 58.4 万条目上单条目 `stat`，冷缓存下超过
12 分钟仍未走完 `H:\SFX`，已弃用）。

### E.3 回收站

| 时点 | E: 卷回收站条目数 | 其中指向本项目数据目录的条目 |
| --- | --- | --- |
| 检查时 | 183,244 | **18**（全部是 `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db-journal`） |
| 清理后 | — | **0** |

- 那 18 条的时间戳集中在 **23:32:04 – 23:32:32**，正是**修复前**那次冒烟的窗口；
  **修复后的第二次冒烟产生 0 条**。根因是 SQLite 的 `.db-journal` 被安全软件挂钩删除
  API 搬进了回收站（Plan B 期间已记录的环境现象），不是用户数据。
- 清理是**精确匹配**的：只删除 `$I` 内嵌原始路径 **恰好等于** 该 `.db-journal` 的条目，
  共 `$I` 18 个 + `$R` 3 个。**没有**清空回收站，**没有**触碰任何其它条目。
- 清理后复查：指向回收站自身的条目 **0** 条（确认删除是永久的，没有产生「回收站套回收站」）。
- 历史积压（约 18 万条，来自更早阶段）**原样保留**，未做处理。

### E.4 测试隔离

- 所有测试只使用 `TempDatabase` / `TempDirectory` / `TempDataRoot`（构造函数里有拦真实库
  路径的安全网）。
- 验收判据 = **结构不变**（`user_version=2`、3 张用户表、7 索引）+ **`Operations` 不被测试写入**。
  测试期间 `Operations` 保持 **142** 行。

### E.5 测试产物清理

| 项目 | 处理 |
| --- | --- |
| `E:\Temp\bench-300k.txt`、`bench-realdb.txt`、`smoke-run.txt`、`smoke-run2.txt`、`pre-smoke.txt`、`icon-preview.png`、`exe-icon-check.png`、`recycle-check.txt`、`recycle-recent.txt`、`journal-entries.txt`、`journal-cleanup.txt`、`journal-verify.txt`、`check-recycle-project.py`、`init-probe.db` | **已永久删除**（本次施工自己产生的临时文件） |
| `E:\Temp\WENSoundCleanerTests\*`、`WENSoundCleanerUiTests\*`、`WENSoundCleanerBenchmarks\*`、`WENSoundCleanerRealDbCheck\*` | 由各测试夹具与基准程序自行清理（`RealDelete`，不留回收站条目） |
| `.workbuddy-ai/tmp/`（`list-C.txt` 26 MB、`list-E.txt`、`probe-E-net.txt`、`shell-E-*.txt`、`deltest-E.txt`、`Stage8Probe\`、`probe-undo-batch-*.py`） | ⚠️ **未删除**。它们是 2026-09-29 / 09-30 回收站与撤销调查的历史取证产物，属于「归属不确定的历史资料」。按授权书 §六.4「删除不确定归属的文件前必须先确认」，**保留并在此列出，等你决定** |

---

## F. 性能报告

### F.1 合成 30 万行基准（`--rows 300000`，退出码 0）

| 指标 | 实测 |
| --- | --- |
| 写入 30 万行 | 19.8 秒（15,182 行/秒），数据库 120.76 MB |
| 按 `LibraryId+FullPath` 精确查找 | 走 `UX_Files_LibraryId_FullPath`（**索引**） |
| 按 `FileHash` 查找 | 走 `IX_Files_FileHash`（**覆盖索引**） |
| 按 `LibraryId` 分页 | 走 `IX_Files_LibraryId`（**覆盖索引**） |
| 10 万次路径查找（无事务） | 2,703 ms（27.03 µs/次） |
| 10 万次路径查找（同一事务） | 1,086 ms（10.86 µs/次）—— 事务批次快 **2.5 倍** |
| 分页第 1 / 100 / 1,000 / 3,000 页 | 11.06 / 11.25 / 13.78 / 23.01 ms，**每次分配都是 84,504 字节**（与总行数无关） |
| 重复统计（`GROUP BY FileHash`） | 196.0 ms，分配 1,976 字节 |
| 重复组第 1 页（50 组） | 447.5 ms，分配 14,400 字节 |
| 连续翻完 3,000 页 | 47.61 秒；托管内存 302.61 KB → 359.02 KB（**无持续增长**） |
| 首次扫描 5,000 个真实 wav | 0.45 秒（11,040 文件/秒），0 错误 |
| 增量扫描同一批 | 0.11 秒，5,000 个全部跳过 |
| Hash 5,000 个文件 | 2.62 秒（1,910 文件/秒） |
| 每文件固定开销拆解 | 只开关 66.3 µs / 开关+读 91.2 µs / 完整 SHA-256 96.2 µs ⇒ **瓶颈在文件系统，不在哈希计算** |
| `SetFileHash` 写库 | 15.60 µs/次 |

### F.2 正式库副本测量（`--mode realdb`，退出码 0）

⚠️ 正式库文件**全程未被打开**，测量全部发生在临时副本上（复制耗时 243 ms）。

副本结构与正式库完全一致：`user_version=2`、5 库、537,953 行、142 条操作、7 索引。

| 库 | 总行数 | ACTIVE | 已算 Hash |
| --- | --- | --- | --- |
| `H:\AMB` | 300,386 | 300,269 | 300,386 |
| `H:\SFX` | 172,122 | 172,122 | **12,437** |
| `H:\新下载` | 34,674 | 34,674 | 34,674 |
| `H:\2` | 15,744 | 15,744 | 15,744 |
| `H:\1` | 15,027 | 15,006 | 15,027 |

| 操作 | 最快 | 最慢 |
| --- | --- | --- |
| 音效库列表 | 0 ms | 0 ms |
| 库摘要（`H:\2` / `H:\1`） | 7 / 6 ms | 8 / 9 ms |
| 库摘要（`H:\SFX`） | 67 ms | 71 ms |
| 库摘要（`H:\AMB`，30 万行） | 152 ms | 166 ms |
| 库摘要（`H:\新下载`） | 16 ms | 17 ms |
| 文件分页第 1 页（`H:\AMB`） | 106 ms | 110 ms |
| 文件分页第 5000 页（`H:\AMB`） | 211 ms | 221 ms |
| 重复统计（全表聚合） | **1,563 ms** | 1,604 ms |
| 重复组计数 | 1,531 ms | 1,652 ms |
| **重复组第 1 页** | **3,116 ms** | **3,301 ms** |
| 音效包清单（`H:\2` / `H:\1`） | 1,840 / 1,832 ms | 1,870 / 1,833 ms |
| 音效包清单（`H:\SFX`） | 2,039 ms | 2,046 ms |
| 音效包清单（`H:\AMB`） | 3,082 ms | 3,205 ms |

查询计划（只读核对）：
```
EXPLAIN QUERY PLAN
  SELECT FileHash, COUNT(*) FROM Files
  WHERE FileHash IS NOT NULL AND Status='ACTIVE'
  GROUP BY FileHash HAVING COUNT(*)>1
→ SEARCH Files USING INDEX IX_Files_FileHash (FileHash>?)
```
走的是**索引**，不是全表扫。

**结论**：所有「每次点击界面就会触发」的查询都在 **250 ms 以内**（最大库的分页 221 ms）。
只有三个「全表聚合」类操作在 1.5 – 3.3 秒之间，且**全部在后台线程执行**
（`FileQueryService` 一律 `Task.Run`），界面显示加载态、不会冻结。
这三处已作为已知性能特征记录在 `docs/已知问题与限制.md` §2.3。

---

## G. 发布报告

### G.1 发布配置

| 项目 | 值 |
| --- | --- |
| 配置 | `Release` |
| 目标框架 | `net10.0-windows` |
| 平台 | **x64**（`Platforms=x64` + `PlatformTarget=x64`，刻意不留 AnyCPU） |
| 发布方式 | `dotnet publish -r win-x64 --self-contained false` |
| 输出目录 | `dist/framework-dependent/` |
| 产物大小 | 约 4 MB（13 个文件，含 `e_sqlite3.dll`） |
| 运行时要求 | **.NET 10 Desktop Runtime**（或改用 `--self-contained true` 的自包含发布，无需预装） |
| 可执行文件 | `WENSoundCleaner.App.exe`（544,256 字节） |

### G.2 发布元数据（实测自 exe 版本资源）

```
ProductName  : WEN Sound Cleaner
FileVersion  : 1.0.0.0
ProductVer   : 1.0.0
Company      : WEN
Description  : WEN Sound Cleaner
```

### G.3 应用图标

- 源文件 `src/WENSoundCleaner.App/Assets/app.ico`，**9 个尺寸**：16 / 20 / 24 / 32 / 40 / 48 / 64 / 128 / 256
- 生成方式可复现：`.workbuddy-ai/tools/make-app-icon.py`（纯 Python 手写未压缩 32 位 BMP 的 ICO，无第三方依赖）
- 已嵌入 exe：把 ICO 里 9 张图的像素数据逐张拿去 exe 里比对，**9 / 9 全部命中**
- 图形：深色圆角方块 + 青→蓝波形，小尺寸下仍是一个完整的块

### G.4 默认启动行为

1. 抢单实例锁 → 抢不到就 `Shutdown(0)`（**不建服务、不碰数据库、不开窗口**）
2. 抢到 → 建 `AppServices` → `Initialize()`（对当前版本的库**零写入**）
3. 确保数据目录结构存在
4. 读未完成任务检查点，必要时询问是否继续
5. 后台线程做一次启动变化检测 → 有变化才显示横幅
6. 创建系统托盘图标 → 之后关闭窗口 = 隐藏到托盘
7. 正常退出（托盘「退出软件」）前保存一次状态快照

### G.5 数据目录

`E:\WEN Sound Cleaner Data\`（代码与数据完全分离）

```
Database\wensoundcleaner.db      SQLite 数据库（3 张表）
Database\pending-task.json       未完成任务检查点
Database\ui-settings.json        界面偏好
Snapshot\latest.snapshot.json    启动变化检测快照（派生数据，可随时删除）
Logs\  Cache\  Backup\           （Logs 目前为空，见 H-1）
```

### G.6 关于版本与变更记录

⚠️ **本项目没有 Git 仓库**，因此：
- **没有**提交历史、**没有**版本标签；
- 本报告的变更清单是**文件级**的（新增 13 个 / 修改 12 个），逐处说明了改了什么、为什么；
- **未伪造任何提交哈希或 tag**。

---

## H. 遗留问题

### H.1 必须修复的阻断问题

**无。** 不存在会导致数据丢失、正式库污染或核心功能不可用的已知缺陷。

### H.2 可以接受的已知限制（不阻断发布）

| # | 限制 | 影响 | 为什么可以接受 |
| --- | --- | --- | --- |
| 1 | **没有日志文件**（`Logs\` 为空） | 出问题时没有可事后分析的记录 | 不影响功能正确性；已列入 V2 候选 |
| 2 | **重复组翻页每页约 3 秒**（全表聚合） | 浏览大量重复组时要等 | 走后台线程 + 加载态，不冻结界面；修法需要数据库迁移，按 V1 准入规则排除 |
| 3 | 音效包清单聚合约 2 – 3 秒 | 同上 | 同上 |
| 4 | 启动变化检测**只看库根顶层** | 包内文件被替换不会被启动检测发现 | 刻意设计：全树遍历在机械盘要几十秒到几分钟。重新扫描可以发现 |
| 5 | 文件移动**只支持单文件、不能重命名、没有撤销** | 批量整理不便 | V1 范围冻结；移动是高风险操作，先做小做稳 |
| 6 | 文件正好位于库根时，移动后的「局部扫描」退化为整库扫描 | 一次移动可能要等更久 | 正确性不受影响，只是慢 |
| 7 | 操作闸门是**进程内**的 | 挡不住第二个进程 | 单实例限制已把这条路堵在入口 |
| 8 | 移动中拔盘 / 进程被杀未处理 | 会出现「已搬走但未同步」 | 重新扫描可自愈；有一个可自愈的 `UNREADABLE` 写入路径 |
| 9 | `FileMoveService` 的 `ScanThrew` / `TargetExtensionNotSupported` 两个分支**无测试** | 覆盖缺口 | 分支不可达或极罕见；已如实记录 |
| 10 | 界面语言只有简体中文 | — | V1 范围 |
| 11 | 数据库无自动备份 / 压缩 | 长期使用需自己备份 | 已写入用户说明 |

### H.3 未能验证的项目（**不计入通过**）

| # | 项目 | 原因 |
| --- | --- | --- |
| 1 | 真实 58.4 万条目上的**完整扫描耗时** | 本机内存子系统在 DOCP/XMP 3600MHz 下不稳定，大规模磁盘 IO 有触发蓝屏风险（用户已「暂缓排查」）。替代证据：30 万行合成基准 + 正式库副本查询测量 |
| 2 | 跨 Windows 用户账户的命名管道拒绝 | 本机无法真的切换用户登录。已用「读回真实 DACL」+「DACL 不含当前用户时内核确实拒绝」两条真实验证替代，**未用假测试冒充** |
| 3 | 外置硬盘**运行中**拔出 | 未做破坏性实验 |
| 4 | 程序**退出路径**上的快照写入（托盘「退出软件」） | 真实运行冒烟以强制结束进程收尾。该方法本身已被界面测试覆盖，但 `App.OnExit` 的那一行接线未在真实运行中触发过 |
| 5 | 长时间（数小时）连续运行 | 未做浸泡测试 |

### H.4 V2 规划

相似度搜索（音频指纹）· AI 辅助命名与分类 · 重复分组翻页加速（覆盖索引或缓存）·
批量移动与移动撤销 · 日志与崩溃报告 · 数据库自动备份 / 定期 VACUUM ·
跨进程实例协调 · 界面多语言。

### H.5 环境提醒（不是程序缺陷）

2026-10-09 的蓝屏诊断结论：**根因 = 内存子系统在 DOCP/XMP 3600MHz 下不稳定（硬件层）**，
与本项目代码无关（开机到蓝屏仅 60 秒，程序根本来不及跑）。但高频文件 IO 是强触发面。

**建议**：先在 BIOS 关掉 DOCP/XMP（或降到 3200 / 2933），确认稳定之后，再跑
「给 `H:\SFX` 里 15.9 万个还没算 Hash 的文件算 Hash」这类大任务。

---

## I. 最终状态

> 三选一。按授权书 §八 的要求如实填写。

# ✅ ① V1 已封板，可以发布

**依据（逐条对照封板条件）**：

| 条件 | 状态 |
| --- | --- |
| 核心功能全部实现 | ✅ 16 项功能全部有对应测试并通过（§C） |
| 无阻断级缺陷 | ✅ 无（§H.1） |
| 正式数据库结构不变、未被污染 | ✅ `user_version=2` / 3 表 / 7 索引 / 5·537,953·142 全部一致 |
| 正式音效库未被修改 | ✅ 5 个根目录改动文件数均为 **0** |
| 启动不再改动正式库 | ✅ 修复后实测 SHA-256 与 mtime 前后一致 |
| 测试全绿 | ✅ Core **700/700**（连过 3 次）、界面 **212/212** |
| Build 0 警告 0 错误 | ✅ Debug + Release 双配置 |
| 新增测试经过 RED-CHECK | ✅ 6 项全部变红并已恢复，0 残留 |
| 真实运行冒烟通过 | ✅ 发布包启动成功、单实例行为正确 |
| 发布包可用 | ✅ x64 / .NET 10 / 版本 1.0.0 / 图标 9 尺寸已嵌入 |
| 文档齐备 | ✅ README + 用户使用说明 + 已知问题与限制 |

**已知限制均已记录**（§H.2），**未验证项均已如实列出**（§H.3），
**没有任何未测试的功能被标为通过**。

---

## 附：本次施工完整命令清单（可复现）

```bash
# 构建
"C:/Program Files/dotnet/dotnet.exe" build WENSoundCleaner.slnx -c Debug     # 0 警告 0 错误
"C:/Program Files/dotnet/dotnet.exe" build WENSoundCleaner.slnx -c Release   # 0 警告 0 错误

# 测试
"C:/Program Files/dotnet/dotnet.exe" test tests/WENSoundCleaner.Tests/WENSoundCleaner.Tests.csproj
"C:/Program Files/dotnet/dotnet.exe" test tests/WENSoundCleaner.UiTests/WENSoundCleaner.UiTests.csproj

# 性能
"C:/Program Files/dotnet/dotnet.exe" run -c Release --project tools/WENSoundCleaner.Benchmarks -- --rows 300000
"C:/Program Files/dotnet/dotnet.exe" run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode realdb

# 正式库只读校验
"C:/Users/W E N/.workbuddy-ai/binaries/python/versions/3.13.12/python.exe" .workbuddy-ai/tools/check-real-db.py

# 发布
"C:/Program Files/dotnet/dotnet.exe" publish src/WENSoundCleaner.App/WENSoundCleaner.App.csproj \
  -c Release -r win-x64 --self-contained false -o dist/framework-dependent

# 图标（可复现）
"C:/Users/W E N/.workbuddy-ai/binaries/python/versions/3.13.12/python.exe" \
  .workbuddy-ai/tools/make-app-icon.py "src/WENSoundCleaner.App/Assets/app.ico"
```
