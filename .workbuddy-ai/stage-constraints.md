# Stage 硬约束速查（从 MEMORY.md 拆出，逐字保留）

> 由 MEMORY.md 拆出，避免 MEMORY.md 过大导致注入时被截断。
> 与 `memory/MEMORY.md` 同源；改动请同步两边。
> 各 Stage 完整语义 / 实测数据：`.workbuddy-ai/stage{5,6,7,8,9}-report.md`、`stage9.5-report.md`、`stage9.2-report.md`。

## Stage 硬约束速查

- **S5 重复**：重复 ⟺ `FileHash` 相同 **且** `ACTIVE` **且** `FileHash IS NOT NULL`。**故意跨音频库**（无 `libraryId` 筛选）。分组统计**全交 SQLite**，绝不把 33 万 Hash 读进 .NET 分组。`RecoverableBytes` 只是统计。
- **S6 保留**：选择**只活在内存**（`Dictionary<FileHash, Files.Id>`），**不写库、不加表/列、不落盘**。**一组最多一个**、默认不选、程序**绝不**自动挑；其他文件只叫「**未选择**」，界面**不许**出现「待删除/垃圾文件」。跨切组/翻页按 `FileHash` 恢复 `IsKept`；「最多一个」只在 `DuplicateViewModel.OnGroupFilePropertyChanged` 一处（`_applyingKeep` 防重入）；单选框**故意不设 `GroupName`**。
- **S7 清理**：唯一动用户文件的动作 = **发送到回收站**，唯一调用点 `App/Services/WindowsRecycleBinService.cs`；Core 只认识 `IRecycleBinService`。**先动文件，再按【真实结果】写库**。`ProcessOne` 逐个重校验（顺序不能变）：记录存在→`ACTIVE`→`FileHash` 未变→**不是本组保留文件**→保留文件在磁盘→目标在磁盘→大小+时间一致；任一不满足 → Skipped/Failed 且**状态不动，绝不自动修复**。**确认进回收站才 `UpdateFileStatus(DELETED)`**。一次点击 = 一个 `BatchId`。取消不抛异常、不自动还原。**理论(`CleanupPlan.TotalBytes`) vs 实际(`CleanupResult.SucceededBytes`) 分开**。不重算 SHA-256。**无新表/列/索引**。
- **S8 撤销**：**从 `Operations` 出发找候选，绝不扫 `$Recycle.Bin` 猜归属**。只有 `Ready` 执行；`ProcessOne` 逐个重校验：记录在→`DELETED`→`$I` 在→`$R` 在→目标为空→才搬，否则 Skipped/Failed 且状态不动。**恢复后只比大小，绝不重算 SHA-256**（`RestoreService` 无哈希能力）；文件真回原路径且大小一致才置 `ACTIVE`。**`Status=DELETED` 单独不能证明可撤销**。`OperationTypes.Restore`；`OriginalPath`/`TargetPath` 分开写。父目录缺失允许 `CreateDirectory`；**绝不** `Directory.Delete`、**绝不** `File.Delete($I)`/`File.Delete($R)`。卷从 `OriginalPath` 推，**不许**硬编码 `C:\$Recycle.Bin`；SID 用 `WindowsIdentity.GetCurrent().User`。
- **S9 音效包（文件夹级）**：扫描对象 = AudioFile；Hash = 重复判断依据；**SoundPackage 文件夹 = 管理对象 = 最终删除对象**。**绝不因为两个 WAV 同 Hash 就删其中一个 WAV** —— 重复音频只作**证据**。包清单**从 `Files` 表用 SQL `substr` 推父目录派生**，**无新表、无第二套目录索引**。A/B 双栏**同时**展示、独立选择、独立打开；切扫描根必须清空上一份列表。删除走**统一入口** `Packages/PackageCleanupService.cs`，Core 只认识 `IDirectoryRecycleBinService`。⭐ **Windows 回收站会把目录【摊平】**：删一个含子目录的包 ⇒「每个文件一条 `$I/$R` + 每个目录一条 `$I/$R`（目录的 `$R` 是**空目录**）」，包的 `$R` **不是**整棵树。⇒ 目录级撤销 = **重建每个目录 + 把每个文件自己的 `$R` 搬回去**；**成功只看后置条件 `!Directory.Exists`，绝不信异常**（实测成功也会抛 `FileNotFoundException`）。`RestoreService` 在 `ContainsDirectoryOperations` 为真时**目录按深度父先**执行，且**只对有 `Files` 记录的文件比大小**。空文件夹清理**独立于 Hash/Analyze**：定义 = **没有文件且没有子目录**；**隐藏/系统文件算内容**；**绝不自动删**；扫描**必须流式**（禁用 `AllDirectories`/`GetDirectories`/`GetFileSystemEntries`，用 `EnumerateFileSystemEntries`）。扫描根 + 盘符根**永不**成候选；**删除前必须再确认目录当前确实为空**；删包后父目录变空**只上报候选、绝不自动删、不向上递归**。
- **S9.5 托盘+进度保护**：**关闭窗口 ≠ 退出程序**；**只有托盘「退出软件」才真退出**。`NotifyIcon` 唯一接触点 `App/Services/TrayIconService.cs`，`ITrayPresenter` 是测试接缝，菜单项定义在 Core `Jobs/TrayMenu.cs`。快照 `Database/pending-task.json`（原子替换写、永不抛），节流 **每 100 文件 或 每 3 秒**；偏好 `Database/ui-settings.json`。⭐ **续跑不需要新处理逻辑**：扫描本就有增量，续跑 = **整棵树原样再走一遍**；`processedFiles` **只画进度条**。**取消时【保留】快照、不改状态**；完成→删快照；失败→写 failed。`App.xaml` 用 `ShutdownMode="OnExplicitShutdown"`，代价是**每条退出路径都要自己调 `Shutdown()`**。
- **V1.5 UI 外壳（命令可用性）**：三个后台任务（扫描 / Hash / 补读）的**暂停 / 继续 / 取消**按钮可用性**按会话状态算**，而 `StartScan()`/`StartHash()` **立刻返回**（那一刻 `Status` 还是 `Idle`）⇒ 这些属性**必须在进度回调里重新通知**，否则**永久灰着**。落点 = `MainViewModel.RaiseTaskSummaryStates()`，由 `OnPropertyChanged` 覆写 + `TaskSummaryDependencies` 表自动调用（**加新进度属性记得进表**）。⭐ 更稳的判据**不依赖时序**：`CanCancelHash => IsHashing && _hashSession is not null`。⚠️ **判据和通知两个都要做**。两条回归测试各守一半：`HashTask_CanBeCancelled_AndTheButtonFollowsTheSession`（守判据）、`ScanTask_PauseAndCancelLightUp_WhileItRuns`（守通知，造 2500 个文件）。⚠️ 空闲态进度条要同时钉 `Value == 0` **和** `IsIndeterminate == false`。
- **S9.2 对比 + 合并**：
  ⭐⭐ **两个层级绝不许混**：**精确重复 = 文件级**（Hash 相同 ⇒ 才有 `[保留 A] [保留 B]`）；**音效包重复清理 = 文件夹级**（**绝不出现任何文件级「保留 A / 保留 B」按钮**）。这条**不靠自觉**：`MergeAction` 只有 `Copy`/`Skip`（`ConflictResolution` 已整个删除）⇒「保留某一份具体文件」**在类型系统里表达不出来**；护栏测试 `MergeAction_HasNoWayToExpressKeepingOneParticularFile` + `PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton`（扫真实视觉树）。页面**五段式**：① 两个音效包 ② 核心结论 ③ 对比详情（**默认只有四个数字**，点「查看详情」才列文件）④ 文件完整度 ⑤ 整理方式（方向单选 + 「这里的『保留』是保留【整个音效包】」警告）。`PackagePairViewModel.ShowDetails` 默认 `false`。
  命名空间**必须叫 `Core.FolderDiff`**（叫 `…Comparison` 会让 `Comparison<...>` 解析成命名空间 → `CS0305`）。`FolderComparison.Build` 是**唯一**分类实现（`Identical/OnlyInA/OnlyInB/Conflict`），全交 SQLite；`MaxDiffFilesPerSide = 20_000`。⭐ **「文件数量更多」≠「文件更全」**：只有 `OnlyInX == 0` **且** `ConflictCount == 0` 才可说「完全包含」；**「一侧被完全覆盖」这句话被回归测试钉死不许出现**。
  ⭐ **合并层【没有任何删除/替换单个文件的能力】**：`MergeService` 构造**只有 3 个参数**（`DatabaseService` + `IMergeFileCopier` + `IPackageCleanupService`），**没有 `IRecycleBinService`**；复制是 `File.Copy(overwrite:false)` ⇒ **绝不覆盖**；同名冲突 → `Skip`，**两边都不动**，也**不阻断合并**。删源包走既有 `IPackageCleanupService`，**四道闸门**顺序不能变：① 用户勾了 ② 未取消 ③ 核对通过 ④ `ConflictCount == 0`。核对**只信磁盘**（`FileInfo.Length`）。
  ⚠️ `MergeWindowViewModel.DeleteSourceAfterMerge` 必须同时 `Plan = _plan with { … }`；`ReloadPlanAsync` 里若新计划有冲突要**主动取消勾选**。⚠️ 「将跳过」必须用 `MergePlan.IdenticalCount`（不含冲突）。⚠️ `MergeConflictRow` 必须是普通 `sealed class`。⚠️ `DiffFileRow.HashText` 用 `entry.HashKnown`。⚠️ **恒等式**：`2×相同 + A独有 + B独有 + 2×冲突 == A+B`。
  实测（30 万行）：最坏一对（5,872 条）差异 **705 ms / 4.23 MB**；合并 1,446 文件 **2.3 s**。
  ⭐ **源包 A 去了哪里（已实测）**：**A 默认不消失**；**只要 A 里有「同名不同内容」冲突，A 就永远删不掉**（界面层 `CanDeleteSource` + 引擎层 `SourceDeletionBlocker` 第 4 条，**两层都挡**）。不勾删除 ⇒ A **逐字节不动**（`Operations` 一行都不写）。**两个待决策点**：① 冲突**没有自然的消解入口** ⇒ 真实数据上可能经常用不了；② 需求原文「删除源文件中的**重复文件**」vs 界面「删除源**音效包**」—— 当前实现是后者（更安全）。
- **V1.6 Step 1 局部扫描**：`ScanRoots` + `ScanScope.Resolve`（null/空 ⇒ 整库；空白项/规范化失败/越界 ⇒ `IsValid=false` + `InvalidRoot` + `ErrorMessage`，整条请求拒绝）。`ScanWorkspace` 被 `LibraryId` 钉死。
- **V1.6 Step 2 安全文件移动**：三条已拍板：① **不新增 `MOVED` 状态**（旧路径 → `MISSING`、新路径 → `ACTIVE`，**schema 一行没动**）；② `Operations` 加 **`MOVE_FILE`**（`OriginalPath` + `TargetPath`，**进 `All`、绝不进 `AllRecycle`**；**没有 Move 的 Undo**）；③ **`OperationGate`**（Scan ↔ 文件操作互斥，**Core 层也要有保护**）。
  新文件在 `Core/Files/`（`FileMoveTypes`/`FileMovePlan`/`IFileMover`/`FileMoveService`）+ `Core/Jobs/OperationGate.cs`。改动仅 5 处：`PathHelper.SameVolume`、`OperationTypes.MoveFile`、`DatabaseService.GetFileByPath`（纯新增只读）、`AudioScanService` 接闸门、`AppServices` 造**唯一一个**共享闸门（**先造闸门再建服务**）。**未重写** `DatabaseService`/`ScanWorkspace`/`MergeService`/Operation 系统/UI。
  两阶段：`BuildPlan(request)` **纯只读** / `ExecuteAsync(plan)`：**重校验 → `IFileMover.Move` → 后置条件（源不在 + 目标在）→ `UpsertMergedFile` → 旧记录 `UpdateFileStatus(MISSING)`（**绝不删**）→ `AddOperation(MOVE_FILE)`**。**不用 `BeginBatch`**（`EndBatch` 无条件提交 ⇒ 包起来并不会得到原子性）。
  ⭐⭐ **绝不丢 Hash**：新记录走 `UpsertMergedFile`，**不走 `ScanWorkspace` 的 INSERT**（那条路把 Hash/metadata 全写 NULL）。丢 Hash ⇒ 包对比凭空多出「内容冲突」⇒ `CanDeleteSource = false` ⇒ **合并不可用**。
  ⭐⭐⭐ **`File.Move` 之后【立刻】读 `LastWriteTime` 读到的是错的值**（实测晚约 1 秒、偶发）⇒ 库里存错时间 ⇒ 下次局部扫描 `UpdateChanged` ⇒ **`FileHash = NULL`**。**修法：新记录的大小 + 修改时间【沿用源记录】，绝不重新读磁盘**。护栏必须**确定性**（`TamperingTimestampMover`）。
  ⚠️ 两处**主动调整**：`CrossVolume` 检查**提前**到「源记录存在」之前；**新增**需求清单里没有的 `TargetExtensionNotSupported`（`kick.wav → kick.wav.bak` 会让文件从音频库消失）。
  ⚠️ **闸门刻意不给 `FileMoveService` 默认值**（给了默认值 = 互斥形同虚设**且不报错**）；扫描侧**「闸门在手才读音频库」**。闸门**不覆盖** Hash / metadata 补读 / 合并 / 整包删除 / 撤销 —— **在把合并纳入闸门之前，不要让界面同时提供「移动」和「合并」两个按钮**。
  ⚠️ **两个待办留给 Step 3**：① §十六 `PackagePairViewModel` 内存缓存（`_analysis`/`_comparison`）在移动后**不失效**；② §二十四 `MainViewModel.StartScanAsync` **不传 `ScanRoots`**，且 `ContinueAfterScanAsync` 的 `finally` **无条件**跑 `Duplicates.RefreshAsync()` ⇒ 全表 `GROUP BY FileHash` ⇒ **移动后的局部扫描绝不能走 `ContinueAfterScanAsync`**。

## 性能与索引政策

- 33 万+ 文件规模。禁止 `ReadAllBytes`、一次性读全部 Files/Hash、创建 33 万个 UI 对象。扫描/Hash 必须流式 + 事务批次；查询必须分页（`MaxPageSize = 1000`）。
- **不做投机性索引。** 加索引前必须实测并说明：为什么需要 / 查询计划 / 多占多少空间 / 对写入的影响。
- ⚠️ **SQLite 需要 `ANALYZE` 才有统计信息**，否则优化器对任何等值条件都按「命中约 10 行」估算、会选错索引。30 万行实测：`ANALYZE` 让「按 FileHash 取一组」从 79.1 ms → 0.3 ms。**优先 ANALYZE，而不是加索引。**
- ⚠️⚠️ **撤销候选查询曾经是 O(n²)。** `Operations` 上**没有 `OriginalPath` 索引**，`NOT EXISTS (… newer.Id > o.Id)` 退化成 `SEARCH … USING INTEGER PRIMARY KEY (rowid>?)`；30 万行、5 万行时 **139 秒**。改成 `WITH latest(Id, OriginalPath) AS (SELECT MAX(Id), OriginalPath … GROUP BY OriginalPath)` + 相关 `IN` ⇒ **快 1,341 倍**（103.7 ms）。**没加索引**。必须用 `IN` 而非 `JOIN`（同一路径在多个库各有一行 `Files`，`JOIN` 会把 `FileCount`/`TotalBytes` 算重）。
- 已实测但**决定暂不加** `IX_Files_Status_FileHash_FileSize`（分组再快约 2×，代价 +20.2% 体积、插入慢 16%）。数据已存档。

## 已封板功能硬约束（2026-10-13 从 MEMORY.md 拆出）

> 完整叙述见各自报告：Snapshot → `stage6-report.md`；移动/R1/R2 → `step3-r1-r2-report.md`；单实例 → `step3-task-a-*-report.md`；V1 封板 → `v1-final-seal-report.md`。

### Snapshot（阶段 6 启动变化检测）
- ⭐⭐ `TopLevelEntries == null` = 保存时根目录不可访问；**空列表** = 当时确实空。探测不可达 ⇒ `Unconfirmed`，**绝不报 `RemovedEntries`**（外置硬盘离线 ≠ 用户删库）。
- 四态 `Unchanged`/`Changed`/`Unconfirmed`/`NotRecorded`；没变化静默进入。
- UI：顶层 Grid 4 行（`LibraryChangeBanner` 在 `Row=1`，默认 Collapsed）；「知道了」**只关横幅，不得顺手触发扫描**；**无自动消失计时器**。

### 文件移动 + R1/R2（`step3-r1-r2-report.md`）
- ⭐ `Core/Files/` 有**源码级护栏**禁出现 `IScanService`/`AudioScanService`/`GROUP BY`/`Directory.EnumerateFiles` ⇒ `FileMoveWorkflow` **必须待在 `Core/Files/` 之外**。
- ⭐⭐ **同步失败时【绝不能】自动扫**：`ScanWorkspace._insertCommand` 把 `FileHash` 写死 NULL ⇒ 自动扫 = 用「丢内容指纹」换「看起来一致」。判据必须是 **`move.Succeeded`**，不是 `move.FileWasMoved`。
- 结局 5 种 `Moved`/`MovedNotConfirmed`/`MovedNotSynced`/`Rejected`·`Failed`；`DatabaseIsSynced` 与 `Succeeded` **刻意分开**；界面只转述 `plan.BlockMessage`。
- **R1**：`OperationGate.BeginNestedScope()` **可嵌套**（`AsyncLocal` + `_owner` + `_depth`）；`FileMoveWorkflow` 全程持闸。**绝不能**外面再套普通 `TryEnter`（不可重入）。⭐ 新服务构造参数 `OperationGate gate` **一律不给默认值**（`AudioScanService` 除外）。
- **R2**：`IsFileMoveInProgress` 推到 `Stage9ViewModel`/`PackagePairViewModel`；`CanCleanEmptyFolders`/`CanMerge` 加 `&& !IsFileMoveInProgress`；`CanAnalyze`/`CanScanEmptyFolders` **刻意不挡（只读）**。
- ⭐⭐ **顺序陷阱**：`ObservableObject.SetProperty` 是「先赋值 + 通知，再返回 true」⇒ `if (SetProperty(...)) { 推派生状态; }` 会让**通知先于派生状态发出**。`MainViewModel.IsMovingFile` 已改成**先推派生状态、再 `OnPropertyChanged`**。
- ⚠️ **3 个潜伏口子（当前全不可达）**：① 嵌套判据只看令牌身份、不核对 `_depth`；② `OperationGate.cs:190-192` 先发布 `_owner` 再写 `_depth=1`；③ `NestedScope.Dispose` 无条件 `Value = null`。**最小修复（未实施）**：M1 `_owner` 挪到最后发布；M2 `BeginNestedScope` 保存/恢复旧值。

### 单实例（任务 A + A-R1 + A-R2）
- ⭐ 顺序固定「**抢锁 →（抢到才）建服务 → 开窗口**」；抢不到 `Shutdown(0)`，**绝不建 AppServices、不碰数据库、不开窗口**。锁唯一释放点 `App.OnExit` ⇒ 点 × 隐藏到托盘走不到 `OnExit` ⇒「隐藏仍持锁」结构上自动成立。`Dispose()` 只关句柄不 `ReleaseMutex`；`AbandonedMutexException` 当成「拿到了」。
- ⭐⭐ **管道 ACL 唯一入口** = `NamedPipeServerStreamAcl.Create(...)`（构造函数**无一接受 `PipeSecurity`**），⚠️ **必须显式传 `inBufferSize`/`outBufferSize`**；`SetAccessRuleProtection(true,false)` = 断开继承；零新增 NuGet（`System.IO.Pipes.AccessControl.dll` 在 .NET 10 是空门面）。
- ⭐⭐ 并发测试必须**两道 `Barrier`**（赢家线程结束内核会把互斥体标 abandoned，输家 `WaitOne(0)` 抛 `AbandonedMutexException`）。
- 其余细节（退避 `200×2^(n-1)` 封顶 2s、取消优先于故障、`ShouldIgnoreWakeRequest` 判据写在 `InvokeAsync` lambda 内部、22 条测试、SID `...-1034`）见 `step3-task-a-r1-reliability-report.md` / `step3-task-a-r2-pipe-acl-report.md`。

### V1 封板（2026-10-12，`v1-final-seal-report.md`）
- 交付物：`README.md`、`docs/用户使用说明.md`、`docs/已知问题与限制.md`、`src/WENSoundCleaner.App/Assets/app.ico`（9 尺寸）、`dist/framework-dependent/`。版本号 **1.0.0**（`AppInfo.Version` 与 exe `<Version>` **必须一起改**）。
- ⭐⭐ **启动对正式库零写入**：`DatabaseService.Initialize()` 的 `PRAGMA user_version = N` **只在版本不同时才执行**（原先无条件 ⇒ 改写第 1 页头部 3 字节 + 丢 18 条 `.db-journal`）。**不要回退成无条件写**。
- ⭐⭐ **不要给 `App.csproj` 加 `<RuntimeIdentifier>`**（会让日常构建输出变成 RID 专属子目录并逼测试项目也带 RID）。发布时才用命令行 `-r win-x64 --self-contained false`。
- ⭐⭐ **图标必须是「未压缩 32 位 BMP」的 ICO**（PNG 压缩条目可能被读成空白）。生成器 `.workbuddy-ai/tools/make-app-icon.py` 用**解析式抗锯齿**，**不要改回超采样**。ICO 里 `biHeight` 须为实际高度 **2 倍**，XOR 位图 BGRA 自下而上。
- ⭐ `--mode realdb` **复制**正式库到临时目录再测，**正式库全程不被打开**。副本实测（537,953 行）：点一下就触发的查询 ≤ 250 ms；全表聚合 1.5–3.3 s；所有查询都在 `Task.Run` 里 ⇒ 慢但不冻结界面。
- ⚠️ **未验证项**（不得标为通过）：真实 58.4 万条目完整扫描耗时、跨 Windows 用户 ACL 拒绝、运行中拔盘、托盘「退出软件」路径、长时间浸泡测试。

### 其他已知残留（未擅自修改）
- ⚠️ 闸门仍是**进程内**的；`ScanThrew` 与 `TargetExtensionNotSupported`（`FileMoveService.cs:256-259`）**无测试**；无真实多线程压力测试；移动无撤销、只支持单文件、不重命名；磁盘中途拔出/进程被杀未处理。
- ⭐ **唯一可自愈写错路径**：移动期间起 Hash ⇒ 若在移动前取到「源记录」，移动后文件已不在 ⇒ 写成 `UNREADABLE` 而非 `MISSING`（下次整库扫描自愈）。
- ⭐ **库根边界**：`SuggestedScanRoots` 用 `Path.GetDirectoryName` ⇒ 文件正好在库根时父目录 == 库根 ⇒ `ScanScope.IsFullLibrary = true` ⇒ 移动后「局部扫描」**退化为整库扫描 + 全表 `ANALYZE`**。已修：`AudioScanService.Run` 收尾 `DatabaseStatistics.Refresh` 改 `if (isFullLibrary)`。
- ⚠️ `tests/.../FileMoveServiceTests.cs:498` 的 `File.Delete(source)` 落 1 条回收站条目/次。
- ⚠️ `.workbuddy-ai/tmp/`（含 26 MB `list-C.txt` 等 09-29/09-30 取证产物）**保留未删**，归属待用户决定。

## Platform 接入硬约束（2026-10-13，`platform-integration/`）

> Stage 0–5 交付 → `stage5-delivery-report.md`；Stage 6 施工前审计 → `stage6-pre-construction-audit.md`；Git 基线 → `stage6-pre-git-baseline-report.md`。

### 架构与协议
- 代码 `src/WENSoundCleaner.Core/Platform/`（11 文件，`Tasks/` 4 个）+ 测试 `tests/WENSoundCleaner.Tests/PlatformIntegration/`（5 文件，32 用例，**全 Mock ⇒ 不得描述为真实生态互通**）。
- 传输 = Named Pipe + **JSON-RPC 2.0**（单行 JSON + `\n`，上限 16 MiB），管道名 `WEN.Audio.Platform.v1`；客户端协议版本 `1.0`；`ApplicationKind.SoundCleaner`（枚举值 0）。`AssetId` = UUIDv7（前缀 `asset:`）；`ContentId` = `sha256:<64位小写hex>`。
- **任务状态机 10 态**（`TasksModel.cs:99-113`）：`[Created]=[Pending,Accepted,Cancelled]`、`[Pending]=[Accepted,Cancelled]`、`[Accepted]=[Running,WaitingForUser,Cancelled]`、`[Running]=[Completed,Failed,WaitingForUser,Cancelled,Interrupted]`、`[WaitingForUser]=[Running,Cancelled,Failed]`（**不含 Completed**）、`[Interrupted]=[Running,Failed,Recoverable,Cancelled]`、`[Recoverable]=[Running,Failed,Cancelled]`、`[Completed]=[]`、`[Failed]=[Recoverable]`、`[Cancelled]=[]`。
- ⭐ 能力授权：`AuthorizationService.Requirements` 用 `allowed.Any(...)`（满足任意一个即可）；任务生命周期方法**无能力要求**。`ListPendingAsync` SQL 只返 `Created/Pending`（`Stores.cs:63-75`）。

### 设计决策（不可回退）
- ⭐⭐ **`PlatformIntegrationOptions.Enabled` 默认 `false`** ⇒ 未启用时一个 SDK 对象都不建，单机运行与 V1.0.0 **逐字节一致**。`ProtocolVersion` 是 **const**。
- ⭐⭐ **`FileAssetMap` 双身份列**（**刻意偏离** Platform SOP §1.1 单列建议）：`asset_id`=Cleaner 本地稳定身份（立即全量生成，UUIDv7）；`platform_asset_id`=Platform 生成（`CreateAssetAsync` 内部 `AssetId.New()`，`AssetDraft` **无** `assetId` 字段 ⇒ 客户端无法指定），按需回填、初始全 NULL。schema **v2→v3 纯增表**，真实库**未迁移**。
- ⭐⭐ **协议覆盖缺口（未擅自扩展 Platform）**：`AssetHashUpdated`/`AssetDeleted`/`AssetRestored`/`AssetRenamed` 在 `PlatformServices` **无发送点** ⇒ 哈希完成/删除/恢复/丢失/磁盘离线**无 API 可表达**，只在网关记日志。
- ⭐⭐ **任务授权闸门默认拒绝破坏性任务**：`PlatformTaskAuthorization.Default` ⇒ 移动/重命名进 `WaitingForUser`，**不执行也不失败**。第二道闸门 = 任务参数 `confirmed: true`。**两道都缺一不可**。
- ⭐ **幂等键必须确定性** `wen.sound-cleaner:{taskId}`（带时间戳/Guid 会让 Platform 去重完全失效）；**断线恢复只迁移状态不自动重跑**（`Interrupted`→`Recoverable`）；账本 = JSON 小文件（`AppPaths.PlatformTaskJournalFile` = `Database\platform-tasks.json`，派生数据）。
- ⭐ `FileMoveTaskHandler` 复用 V1 封板 `FileMoveWorkflow`，**一行移动逻辑没重写**；`HashAssetTaskHandler` 用 `FileHasher` 而**不走** `AudioHashService`（后者按库批处理，会把「算 3 个」变成「扫全库」）。
- ⭐ `DatabaseService` **无** `Execute(sql)`/无参 `CountFiles()`；`CreateCommand()` **自动复用** `BeginBatch()` 事务 ⇒ 批量写入必须走 DatabaseService 方法。

### Stage 6 施工前审计发现（R1–R6）
- ⭐⭐ **R1 接入层运行时不可达**：`AppServices.CreateWithPlatform`（`AppServices.cs:436`）与 `IPlatformGateway.TryConnectAsync`（`PlatformGateway.cs:112`）在**生产代码零调用点**；`App.xaml.cs:204` 用 `CreateDefault()` ⇒ `Platform=null`、`events=NullPlatformEventSink`。订阅/接单**只在 TryConnectAsync 成功后启动**（`:194-198`）⇒ **即使 `Enabled=true` 也永不连接**。`Core/Platform/` 15 文件全是死代码。
- ⭐⭐ **R2 `WaitingForUser` 死胡同**：入口唯一（`PlatformTaskLoop.cs:254-263` 授权闸门）；状态**只存 Platform 端**，Cleaner 本地不保存；**授权/拒绝/恢复三条出口全未实现**；`ListPendingTasks` 只返回 `Created/Pending` ⇒ 轮询永远看不到它。
- ⭐⭐ **R5 协议文档 ≠ 实现**：`task-protocol.md:121` 写 `WaitingForUser → Completed`，但 `TasksModel.cs:107` 合法后继是 `[Running, Cancelled, Failed]` ⇒ **必须「先转 Running 再 Complete」**。不改 Platform 代码。
- **R3** 无断线重连（仅配置项存在）；**R4** 取消对 WaitingForUser 无效；**R6** `AcceptTask` 非幂等（`TaskManager.cs:93` 用 `CanTransition`，Accepted→Accepted 返 true）。
- **安全设计成立**：授权前零文件操作；`FileMoveService.Execute:322-342` `Recheck` 覆盖「等待期间文件变了/源不存在/目标已存在」；`PlatformTaskContext` **不含** `IPlatformTaskChannel` ⇒ 处理器无法直连 Platform；Platform 任务比本地操作**多两道闸门**。
- **UI 零实现**：可复用 `TaskCenterPanel`（`MainWindow.xaml:1238`）+ `NavTaskButton` 徽标（`MainViewModel.cs:449`）。⚠️ 顶层 Grid **4 行**（`:310-319`）**不得新增行**。
- **「用户授权」可用已有能力表达**：`UpdateTaskStatusAsync(taskId, Running)`（状态机允许）⇒ **不需要协议扩展**。**无测试覆盖 `WaitingForUser → Running`**。


### Stage 6 施工结论（2026-10-13 落地，**不要回退**）
> 报告：`platform-integration/stage6-final-acceptance-report.md`（§八 15 项）、
> `stage6-e-cross-repo-dependency.md`（§五）。提交 `2d239fc`/`46eaf71`/`8702e18`/`29ca12e`/`483a803`。

- ⭐⭐ **R5 修法 = `FailSafelyAsync`**：**绝不**从 `Accepted`/`WaitingForUser` 直接 `FailTask`（非法转换，
  会被 `TaskStateIllegal` 拒绝 ⇒ 任务永久卡在 `Accepted`、从 `ListPendingTasks` 消失、账本又已销账）。
  必须**先经 `Running`** 再 Fail；已终态则什么都不做。`ExecuteAcceptedTaskAsync` **只从 `Running` 出发**去 `Completed`。
- ⭐⭐ **R6 修法**：账本 `_journal.Begin` 必须在**接单之前**；接单失败走 `TryAcceptAsync` ——
  **重读任务状态**区分三种形态：读不回 ⇒ 重试；`Accepted` ⇒ **按已接单继续**（响应丢失）；
  终态 ⇒ 跳过；`Running` ⇒ **绝不重跑**（交给断线恢复）。
- ⭐⭐ **批准/拒绝前必须等交接**：`_inFlight`（`ConcurrentDictionary<string, TaskCompletionSource>`）
  既做互斥也做交接信号。轮询循环把任务推进到 `WaitingForUser` 后仍持互斥直到 `finally`，
  用户恰在此窗口点「批准」时旧实现会返回「已批准但没执行」**且清单条目已被移走** ⇒ 任务静默丢失。
  `ApproveAsync`/`RejectAsync` 入口先 `WaitForHandoverAsync`（上限 `HandoverWait = 3s`）。
  ⚠️ **不要改回** `_running`（`ConcurrentDictionary<string, byte>`）—— 它没有交接能力。
- ⭐⭐ **R3 修法**：生产启动路径调 `StartConnectSupervisor()`，**不是** `TryConnectAsync()`（后者只试一次）。
  重连时**必须**先 `SafeDisposeAsync(旧客户端)` + `StopTaskLoopAsync()` + `_subscriptionStarted = false`，
  否则「连上了但收不到事件、也接不了任务」。退避 = `NextReconnectDelay`（纯函数，2 的幂封顶）。
- ⭐ **R4**：`RequestCancel` 必须把任务从 `PlatformAwaitingStore` 移除，否则它永远留在界面且批准必然失败。
- ⭐ **§五 跨仓库依赖**：`Core.csproj` 用 `$(WenAudioPlatformSdkProject)`；解析在仓库根 `Directory.Build.props`
  （① 属性 → ② `WEN_AUDIO_PLATFORM_ROOT` → ③ `platform-dependency.local.props`（**不入库**）→ ④ 同级目录约定）。
  失败报 `WENPLATFORM001/002`。⚠️ **不得**改回写死的相对路径；**不得**把 `platform-dependency.local.props` 提交上去。
- ⭐ **测试替身必须与真实 Platform 一样严**：`FakeTaskChannel` 现在按 Platform 真实状态机校验每一次推进
  （`Transition` 非法即抛）。⚠️ 替身比真实宽松 = 「循环推进了非法转换」永远看不出来 —— R5 就是这样藏了很久。
- ⭐ **RED-CHECK 纪律**：撤掉修复后必须确认**变红的原因正是被撤掉的那一行**（曾出现「只在行尾加注释、
  语句仍在执行」的假红）。并发用例用 `TaskCompletionSource`/日志钩子造确定性停车点，**不许 `Thread.Sleep` 猜时序**。
