# WEN Sound Cleaner · 项目长期约定

> 日常 → `memory/YYYY-MM-DD.md`（append-only）；踩坑 → `gotchas.md`；各 Stage 硬约束 → `stage-constraints.md`（**动模块前必看**）。
> 报告在 `.workbuddy-ai/`：**V1 总报告 = `v1-final-seal-report.md`**；`step3-*` 共 9 份**互不相同不要覆盖**。
> **Platform 接入**报告在 `.workbuddy-ai/platform-integration/`（stage0–5 + `stage6-pre-construction-audit.md` + `stage6-pre-git-baseline-report.md`；**先看 `stage5-delivery-report.md`**）。
> 编号：**Stage 9 = 音效包管理与空文件夹清理**；托盘 + 关闭保护 + 任务进度保护 = 非编号增强。

## 基本信息
- Windows 桌面端音频素材库扫描/去重/安全清理，V1 只做**精确重复**（SHA-256）。C# + **.NET 10 LTS** + WPF；Microsoft.Data.Sqlite；xUnit。
- 代码 `E:\WorkBuddy Ai\SoundCleaner\`；数据 `E:\WEN Sound Cleaner Data\`（Database\Logs\Cache\Backup\Snapshot）——**代码与数据完全分离**。
- 临时目录 **`E:\Temp`**：跑 `dotnet` 前先 `export TEMP='E:\Temp'; export TMP='E:\Temp'`（⚠️ Python `tempfile` 不认 `TEMP`；.NET 认）。
- `dotnet` 不在 PATH：`"C:/Program Files/dotnet/dotnet.exe"`（SDK 10.0.401 / 运行时 10.0.12）。
- 正式库基线：`372,097,024 B`、`user_version=2`、3 表、**7 索引**、`5 / 537,953 / 142`（2026-10-13 复核一致，**未被迁移**）。测试基线 **Core 732 / UI 212**（Core 原 700 + 32 接入测试）。
- 正式音效库：`H:\2`、`H:\1`、`H:\SFX`、`H:\AMB`、`H:\新下载`（约 58.4 万条目）。
- Platform 源码（只读）：`E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\`（Contracts/SDK = `net10.0`，与 Core 同 TFM ⇒ 可直连，零 NuGet）。

## ⭐ Git 版本控制基线（2026-10-13 建立，**取代「无 .git」的旧结论**）
- 仓库根 = 项目根 `E:\WorkBuddy Ai\SoundCleaner\.git`，分支 **`main`**。
- 基线提交 **`5b4d8534eaf251fffbd36dbc8595b619527aa191`**（`chore: establish WEN Sound Cleaner version control baseline`，363 文件 / 5.01 MB）；其后 **`b30329e`** 提交基线报告。跟踪 364 文件。
- 提交作者 `WEN-jx <1346038875@qq.com>`（机器全局配置）。**`core.autocrlf = true`**（机器级，未改）⇒ 提交时有 LF→CRLF 警告，无害。
- `.gitignore` = 标准 `dotnet new gitignore` 482 行**原样保留** + 末尾**追加** `dist/`、`.workbuddy-ai/tmp/`、`*.test.db` 等。
- **排除**（共 2,082 文件）：`bin/`+`obj/`（2,030）、`.workbuddy-ai/tmp/`（40，含 26 MB `list-C.txt`，**归属未定仍保留在磁盘**）、`dist/`（12）。
- **纳入**：`src`/`tests`/`tools`/`docs` 源码 + `.workbuddy-ai/` 的**报告/memory/tools/platform-integration**（**分类判断，非整目录忽略**）。
- ⚠️ **遗留**：`Core.csproj:38` 引用**仓库外**的 `..\..\..\2026-10-12-21-01-52\WEN-Audio-Platform\src\WEN.Audio.SDK\WEN.Audio.SDK.csproj` ⇒ **全新克隆无法编译**（未处理）。
- ⚠️ 提交仍**不得伪造历史**；但**现在可以**用 `git diff`/`git log` 做交付说明。

## 铁律
1. **真实库绝不能被测试/开发污染。** 测试只用 `TempDatabase`/`TempDirectory`（构造函数有安全网拦真实库路径）。验收 = 「**结构不变**（`user_version=2`、3 表、7 索引）+ **`Operations` 不被测试写入**」，**不要求为空**。
2. **绝不自动删除。** 必须用户确认、默认回收站、永不永久删除。程序**不得**按路径长短/文件名/修改时间自动决定「保留哪一份」。
3. **Core 是产品核心，UI 是可替换外壳。** `Core/` 不得出现 `System.Windows`/`MessageBox`/`Button`/`ProgressBar`/`MainWindow`/`Clipboard`/`Dispatcher`；`MainWindow.xaml.cs` 只做「事件转发 + 弹窗 + 系统外壳调用」。
4. **严格分阶段推进，每 Stage 完成即停。**
5. **要求本身有技术问题要直接指出**，不为满足文字要求写不可靠代码。

## 数据模型
- 只 3 张表 `Libraries`/`Files`/`Operations`；状态仅 `ACTIVE`/`MISSING`/`UNREADABLE`/`DELETED`（SQLite CHECK 单点保证）。
- 时间存 TEXT `yyyy-MM-dd HH:mm:ss.fff`，写库前**截断到毫秒**（NTFS 100ns 精度会让增量扫描每次误判「文件变了」）。扩展名统一小写带点（`.wav`）。
- 增量：`LibraryId+FullPath` 在且 `FileSize+ModifiedTime` 未变 → 跳过；变了 → 保留 Id、清空 `FileHash`；磁盘没了 → 置 `MISSING`，**不删记录**。
- ⭐ **`Files` 没有 `RootPath`**（在 `Libraries` 上）⇒ 按库统计必须 JOIN。

## 测试约定
- 断言守住「行为」，不许为过测试放宽阈值或删测试；不许 `#pragma warning disable`。目标 **0 警告 0 错误**、100% 通过。
- 轻量回归 `dotnet test`（`ScaleTests` 用 2 万行）；30 万行验证是手动 `tools/WENSoundCleaner.Benchmarks`（stage7/8 用假回收站，**`--mode realdb` 只在正式库副本上跑**）。
- ⭐⭐ **新增回归测试后必须 RED-CHECK**：撤掉修复确认测试变红，再恢复。**一个「能通过」的测试不代表它真的在测东西。**
- ⭐⭐ **恒真/恒假断言是最大假证据来源**：① 不存在的路径 ⇒ 恒真；② 缺前置状态 ⇒ 恒假；③ 两条路径返回同一值 ⇒ 恒真。**写「X 被挡住」前先断一条前置条件证明「没有该因素时 X 本来是通的」；断言挑「只有目标路径才成立」的量。**
- ⭐⭐ **UI 测试 `task.GetAwaiter().GetResult()` 直接写 = 自死锁**（续体投递到 `DispatcherSynchronizationContext`）。必须先 `StaTestHost.WaitUntil(() => task.IsCompleted, ...)` 再取结果。
- ⚠️ **「等固定时长」不能当「等状态」用**。并发测试用 `TaskCompletionSource`/`Barrier` 造确定性同步点，**不许 `Thread.Sleep` 猜时序**（见 `ui-timing-stability-report.md`）。
- ⭐ **测试里读数据库文件不能用 `File.ReadAllBytes`**（与 SQLite 池持有的可写句柄冲突 ⇒ `IOException`）；用 `FileStream(..., FileShare.ReadWrite | FileShare.Delete)`。
- 只读校验真实库：`.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）。

## Platform 接入（2026-10-13）——关键约束
- 代码在 `src/WENSoundCleaner.Core/Platform/`（11 文件，`Tasks/` 4 个）+ 测试 `tests/WENSoundCleaner.Tests/PlatformIntegration/`（5 文件）。
- ⭐⭐ **`PlatformIntegrationOptions.Enabled` 默认 `false`** ⇒ 未启用时一个 SDK 对象都不建，单机运行与 V1.0.0 **逐字节一致**。
- ⭐⭐ **`FileAssetMap` 双身份列**（**刻意偏离** Platform SOP §1.1 单列建议）：`asset_id`=Cleaner 本地稳定身份（立即全量生成，UUIDv7）；`platform_asset_id`=Platform 生成（`CreateAssetAsync` 内部 `AssetId.New()`，`AssetDraft` **无** `assetId` 字段 ⇒ 客户端无法指定），按需回填、初始全 NULL。schema **v2→v3 纯增表**，真实库**未迁移**。
- ⭐⭐ **协议覆盖缺口（未擅自扩展 Platform）**：`AssetHashUpdated`/`AssetDeleted`/`AssetRestored`/`AssetRenamed` 在 `PlatformServices` **无发送点** ⇒ 哈希完成/删除/恢复/丢失/磁盘离线**无 API 可表达**，只在网关记日志。
- ⭐⭐ **任务授权闸门默认拒绝破坏性任务**：`PlatformTaskAuthorization.Default` ⇒ 移动/重命名进 `WaitingForUser`，**不执行也不失败**。第二道闸门 = 任务参数 `confirmed: true`。**两道都缺一不可**。
- ⭐ **幂等键必须确定性**：`wen.sound-cleaner:{taskId}`（带时间戳/Guid 会让去重完全失效）。**断线恢复只迁移状态不自动重跑**（`Interrupted`→`Recoverable`）；账本 = JSON 小文件（`AppPaths.PlatformTaskJournalFile`）。
- ⭐ `FileMoveTaskHandler` 复用 V1 封板 `FileMoveWorkflow`，**一行移动逻辑没重写**；`HashAssetTaskHandler` 用 `FileHasher` 而**不走** `AudioHashService`（后者按库批处理，会把「算 3 个」变成「扫全库」）。
- ⭐ `PlatformIntegrationOptions.ProtocolVersion` 是 **const**；`DatabaseService` **无** `Execute(sql)`/无参 `CountFiles()`。

## Stage 6 施工前审计（2026-10-13）——⭐ 动 Stage 6 前必读
- ⭐⭐ **接入层运行时不可达（R1）**：`AppServices.CreateWithPlatform`（`AppServices.cs:436`）与 `IPlatformGateway.TryConnectAsync`（`PlatformGateway.cs:112`）在**生产代码零调用点**；`App.xaml.cs:204` 用 `CreateDefault()` ⇒ `Platform=null`、`events=NullPlatformEventSink`。订阅/接单**只在 TryConnectAsync 成功后启动**（`:194-198`）⇒ **即使 `Enabled=true` 也永不连接**。`Core/Platform/` 全是死代码。
- ⭐⭐ **`WaitingForUser` 是死胡同（R2）**：入口唯一（`PlatformTaskLoop.cs:254-263` 授权闸门）；状态**只存 Platform 端**，Cleaner 本地不保存；**授权/拒绝/恢复三条出口全未实现**；`ListPendingTasks` 只返回 `Created/Pending`（`Stores.cs:66-73`）⇒ 轮询永远看不到它。
- ⭐⭐ **协议文档 ≠ 实现（R5）**：`task-protocol.md:121` 写 `WaitingForUser → Completed`，但 `TasksModel.cs:107` 的合法后继是 `[Running, Cancelled, Failed]` ⇒ **必须「先转 Running 再 Complete」**。不改 Platform 代码。
- **安全设计成立**：授权前零文件操作；`FileMoveService.Execute:322-342` `Recheck` 覆盖「等待期间文件变了/源不存在/目标已存在」；`PlatformTaskContext` **不含** `IPlatformTaskChannel` ⇒ 处理器无法直连 Platform；Platform 任务比本地操作**多两道闸门**。
- **UI 零实现**：除 `AppServices.cs` 外无任何 `Platform`/`WaitingForUser` 命中。可复用 `TaskCenterPanel`（`MainWindow.xaml:1238`）+ `NavTaskButton` 徽标（`MainViewModel.cs:449`）。⚠️ 顶层 Grid **4 行**（`:310-319`）**不得新增行**。
- **「用户授权」可用已有能力表达**：`UpdateTaskStatusAsync(taskId, Running)`（状态机允许）⇒ **不需要协议扩展**。
- 32 项接入测试**全部 Mock** ⇒ **不得描述为真实生态互通**；**无测试覆盖 `WaitingForUser → Running`**。

## ⚠️ 本机硬件不稳（蓝屏）
2026-10-09 诊断：**根因 = 内存子系统在 DOCP/XMP 3600MHz 下不稳定（硬件层），非本项目代码**（开机→蓝屏仅 60 秒）。⇒ **内存问题处理前不要跑大规模磁盘 IO 测试；期间的「通过/失败次数」不宜作强证据。**（用户已「暂缓排查」）

## 回收站 / 删除（**已根治，不要回退**）
> 细节见 `gotchas.md` §回收站 / 文件系统。
- ⭐⭐ **根因**：回收站 95.56% 是 SQLite 的 `.db-journal`（安全软件进程级挂钩删除 API；`journal_mode=delete`）。
- ✅ **Plan B**：`DatabaseService(path, journalMode = null)` 默认 `null` ⇒ 生产字节级不变，测试统一传 `"memory"`；`RealDelete.DeleteDirectory` 用 P/Invoke + `FILE_FLAG_DELETE_ON_CLOSE`，**绝不退回** `Directory.Delete`。
- ⭐ **永久删除正确姿势**：文件 `FileOptions.DeleteOnClose`；目录 P/Invoke `CreateFileW` + `FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_DELETE_ON_CLOSE`。⚠️ `rm -rf` 删临时目录照样进回收站。
- ⚠️⚠️ **绝对计数不能当判据** ⇒ **只能按 `$I` 内嵌原始路径过滤归属**。回收站按**卷**划分，`$I`/`$R` 扁平躺在 `<卷>:\$Recycle.Bin\<SID>\`；本机临时目录与回收站同在 E: 卷。
- 清理用 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py`（默认 dry-run，**绝不清空整个回收站**）。⚠️ agent 单轮最多删 50 个文件。

## V1 封板（2026-10-12）—— ✅ 可发布（`v1-final-seal-report.md`）
- 交付物：`README.md`、`docs/用户使用说明.md`、`docs/已知问题与限制.md`、`src/WENSoundCleaner.App/Assets/app.ico`（9 尺寸）、`dist/framework-dependent/`。版本号 **1.0.0**（`AppInfo.Version` 与 exe `<Version>` **必须一起改**）。
- ⭐⭐ **启动对正式库零写入**：`DatabaseService.Initialize()` 的 `PRAGMA user_version = N` **只在版本不同时才执行**（原先无条件 ⇒ 改写第 1 页头部 3 字节 + 丢 18 条 `.db-journal`）。**不要回退成无条件写**。
- ⭐⭐ **不要给 `App.csproj` 加 `<RuntimeIdentifier>`**（会让日常构建输出变成 RID 子目录并逼测试项目也带 RID）。发布时才用命令行 `-r win-x64 --self-contained false`。
- ⭐⭐ **图标必须是「未压缩 32 位 BMP」的 ICO**（PNG 压缩条目可能被读成空白）。生成器 `.workbuddy-ai/tools/make-app-icon.py` 用**解析式抗锯齿**，**不要改回超采样**。ICO 里 `biHeight` 须为实际高度 **2 倍**，XOR 位图 BGRA 自下而上。
- ⭐ `--mode realdb` **复制**正式库到临时目录再测，**正式库全程不被打开**。副本实测（537,953 行）：点一下就触发的查询 ≤ 250 ms；全表聚合 1.5–3.3 s。⭐ 查询都在 `Task.Run` 里 ⇒ 慢但不冻结界面。
- ⚠️ **未验证项**（不得标为通过）：真实 58.4 万条目完整扫描耗时、跨 Windows 用户 ACL 拒绝、运行中拔盘、托盘「退出软件」路径、长时间浸泡测试。

## 已封板功能的关键约束（细节见各自报告）

### 启动变化检测 / Snapshot（阶段 6）
- `Core/Snapshot/`：`LibraryStateStore`（原子写，`TryRead` 永不抛）、`TopLevelProbe`（**只枚举一层**）、`LibraryChangeDetector`、`LibraryStateCapture`。
- ⭐⭐ **安全关键**：`TopLevelEntries == null` = 保存时根目录不可访问；**空列表** = 当时确实空。探测不可达 ⇒ `Unconfirmed`，**绝不报 `RemovedEntries`**（外置硬盘离线 ≠ 用户删库）。四态 `Unchanged`/`Changed`/`Unconfirmed`/`NotRecorded`。
- UI：顶层 Grid **4 行**（`LibraryChangeBanner` 在 `Row=1`，默认 Collapsed），**无自动消失计时器**；「知道了」**只关横幅，不得顺手触发扫描**。
- 测试 `LibraryChangeDetectionTests`(19) + `LibraryChangeUiTests`(5)，RED-CHECK 4 项全红。

### 文件移动 + R1/R2（`step3-r1-r2-report.md`）
- `FileMoveService`（12 条前置校验 + 27 条测试）**一行没重写**；`Core/Workflows/FileMoveWorkflow.cs` 补「搬完后对【源父目录 + 目标父目录】局部扫描」。
- ⭐ **必须在 `Core/Files/` 之外**：`Files/` 下有源码级护栏禁出现 `IScanService`/`AudioScanService`/`GROUP BY`/`Directory.EnumerateFiles` —— 保证「移动一个文件」永不退化成全库操作。
- ⭐⭐ **同步失败时【绝不能】自动扫**：`ScanWorkspace._insertCommand` 把 `FileHash` 写死 NULL ⇒ 自动扫 = 用「丢内容指纹」换「看起来一致」。判据必须是 **`move.Succeeded`**，不是 `move.FileWasMoved`。
- 结局 5 种 `Moved`/`MovedNotConfirmed`/`MovedNotSynced`/`Rejected`·`Failed`；`DatabaseIsSynced` 与 `Succeeded` **刻意分开**；界面只转述 `plan.BlockMessage`。
- **已修**：`AudioScanService.Run` 收尾的 `DatabaseStatistics.Refresh`（全表 `ANALYZE`）原无条件执行 ⇒ 改 `if (isFullLibrary)`。
- **R1**：`OperationGate` 加**可嵌套作用域**（`AsyncLocal` + `_owner` + `_depth` + `BeginNestedScope()`）；`FileMoveWorkflow` **全程持闸**。⭐ **绝不能**外面再套普通 `TryEnter`（不可重入）。⭐ 新服务构造参数 `OperationGate gate` **一律不给默认值**（`AudioScanService` 除外）。
- **R2**：`IsFileMoveInProgress` 推到 `Stage9ViewModel`/`PackagePairViewModel`；`CanCleanEmptyFolders`/`CanMerge` 加 `&& !IsFileMoveInProgress`；`CanAnalyze`/`CanScanEmptyFolders` **刻意不挡（只读）**。
- ⭐⭐ **顺序陷阱**：`ObservableObject.SetProperty` 是「先赋值 + 通知，再返回 true」⇒ `if (SetProperty(...)) { 推派生状态; }` 会让**通知先于派生状态发出**。`MainViewModel.IsMovingFile` 已改成**先推派生状态、再 `OnPropertyChanged`**。
- ⚠️ **3 个潜伏口子（当前全不可达）**：① 嵌套判据只看令牌身份、不核对 `_depth`；② `OperationGate.cs:190-192` 先发布 `_owner` 再写 `_depth=1`；③ `NestedScope.Dispose` 无条件 `Value = null`。**最小修复（未实施）**：M1 `_owner` 挪到最后发布；M2 `BeginNestedScope` 保存/恢复旧值。

### 单实例（任务 A + A-R1 + A-R2）
- ⭐ 顺序固定「**抢锁 →（抢到才）建服务 → 开窗口**」；抢不到 `Shutdown(0)`，**绝不建 AppServices、不碰数据库、不开窗口**。锁唯一释放点 `App.OnExit` ⇒ 点 × 隐藏到托盘走不到 `OnExit` ⇒「隐藏仍持锁」结构上自动成立。`Dispose()` 只关句柄不 `ReleaseMutex`；`AbandonedMutexException` 当成「拿到了」。
- ⭐⭐ **A-R2 管道 ACL 唯一入口** = `NamedPipeServerStreamAcl.Create(...)`（构造函数**无一接受 `PipeSecurity`**），⚠️ **必须显式传 `inBufferSize`/`outBufferSize`**；`SetAccessRuleProtection(true,false)` = 断开继承；零新增 NuGet。
- ⭐⭐ 并发测试必须**两道 `Barrier`**（赢家线程结束内核会把互斥体标 abandoned，输家 `WaitOne(0)` 抛 `AbandonedMutexException`）。
- 其余（退避 `200×2^(n-1)` 封顶 2s、取消优先于故障、`ShouldIgnoreWakeRequest` 判据写在 `InvokeAsync` lambda 内部、22 条测试、SID `...-1034`）见 `step3-task-a-r1-reliability-report.md` / `step3-task-a-r2-pipe-acl-report.md`。

## 阶段 10：Core 测试竞态 —— ✅ 已修（只改测试）
- ⭐⭐ **根因**：`TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry` 断言回收站 `$I` **绝对计数**不变，而**回收站按卷划分、本机临时目录与回收站同在 E: 卷** ⇒ 并行测试类污染 before/after 采样。
- ✅ 修法：判据改为「**新增条目里有没有 `$I` 内嵌原始路径落在探针目录下**」；`CountMetadataEntries` → `ListMetadataEntries`（`HashSet<string>`，`OrdinalIgnoreCase`）。**未动生产逻辑、未删测试、未放宽断言**。

## 其他已知残留（未擅自修改）
- ⚠️ 闸门仍是**进程内**的；`ScanThrew` 与 `TargetExtensionNotSupported`（`FileMoveService.cs:256-259`）**无测试**；无真实多线程压力测试；移动无撤销、只支持单文件、不重命名；磁盘中途拔出/进程被杀未处理。
- ⭐ **唯一可自愈写错路径**：移动期间起 Hash ⇒ 若在移动前取到「源记录」，移动后文件已不在 ⇒ `MarkFileUnreadable` 写成 `UNREADABLE` 而非 `MISSING`（下次整库扫描自愈）。
- ⭐ **库根边界**：`SuggestedScanRoots` 用 `Path.GetDirectoryName` ⇒ 文件正好在库根时父目录 == 库根 ⇒ `ScanScope.IsFullLibrary = true` ⇒ 移动后「局部扫描」**退化为整库扫描 + 全表 `ANALYZE`**。
- ⚠️ `tests/.../FileMoveServiceTests.cs:498` 的 `File.Delete(source)` 落 1 条回收站条目/次。可选修法：给 `RealDelete` 加 `public static void File(string)`。

## 文件地图
- `src/WENSoundCleaner.Core/` 产品核心（**不许出现任何 UI 类型**）；`src/WENSoundCleaner.App/` WPF 外壳。
- `tests/WENSoundCleaner.Tests/` Core 测试；`tests/WENSoundCleaner.UiTests/` 真的 `Show()` 窗口的测试。
- `tools/WENSoundCleaner.Benchmarks/` 规模验证（手动跑）；`docs/` 用户文档；`dist/` 发布产物（**已 gitignore**）。
- `.workbuddy-ai/gotchas.md` 踩坑；`.workbuddy-ai/stage-constraints.md` 各 Stage 硬约束；`.workbuddy-ai/tools/` 只读校验与图标生成工具。
