# WEN Sound Cleaner · 项目长期约定

> **深水区硬约束全在** `.workbuddy-ai/stage-constraints.md`（Stage 5–9 + 已封板 + Platform 接入，**动模块前必看**）。踩坑 → `gotchas.md`；日常 → `memory/YYYY-MM-DD.md`（append-only）。
> 报告：V1 总 = `v1-final-seal-report.md`；`step3-*` 9 份（**互不相同勿覆盖**）；Platform = `platform-integration/`（stage0–5 + stage6-pre 两份，先看 `stage5-delivery-report.md`）。
> 编号：**Stage 9 = 音效包管理与空文件夹清理**；托盘/关闭保护/任务进度保护 = 非编号增强。

## 基本信息
- Windows 桌面端音频素材库扫描/去重/安全清理，V1 只做**精确重复**（SHA-256）。C# + **.NET 10 LTS** + WPF；Microsoft.Data.Sqlite；xUnit；`.slnx`。
- 代码 `E:\WorkBuddy Ai\SoundCleaner\`；数据 `E:\WEN Sound Cleaner Data\`（Database\Logs\Cache\Backup\Snapshot）——**代码与数据完全分离**。
- 跑 `dotnet` 前先 `export TEMP='E:\Temp'; export TMP='E:\Temp'`（⚠️ Python `tempfile` 不认 `TEMP`；.NET 认）。
- `dotnet` 不在 PATH：`"C:/Program Files/dotnet/dotnet.exe"`（SDK 10.0.401 / 运行时 10.0.12）。Python = `C:/Users/W E N/.workbuddy-ai/binaries/python/versions/3.13.12/python.exe`。
- **TFM**：`Core`/`Tests`/`Benchmarks` = `net10.0`；`App`/`UiTests` = `net10.0-windows`（`UseWPF=true`, `Platforms=x64`）；Platform `Contracts`/`SDK` = `net10.0` ⇒ 零跨 TFM 成本。
- 目录：`src/WENSoundCleaner.Core/`（**不许出现任何 UI 类型**）、`src/WENSoundCleaner.App/`（WPF 外壳）、`tests/WENSoundCleaner.Tests/`、`tests/WENSoundCleaner.UiTests/`（真 `Show()`）、`tools/WENSoundCleaner.Benchmarks/`（手动跑）、`docs/`、`dist/`（gitignore）。
- 正式库基线：`372,097,024 B`、`user_version=2`、3 表、**7 索引**、`5 / 537,953 / 142`。SHA-256 = `675ebc9bd8ab07bcf0701cefe5cee4131c4a98ec624e39e4ac1cf30915c9f17e`。**每次施工后必复核未被迁移。**
- 测试基线：**Core 797 / UI 238**（2026-10-13，Stage 6-E 后；Stage 6 共新增 91 项）。正式音效库：`H:\2`、`H:\1`、`H:\SFX`、`H:\AMB`、`H:\新下载`（约 58.4 万条目）。
- Platform 源码（**只读，不得改**）：`E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\`，Version **1.0.0**。

## ⭐ Git 基线（2026-10-13 建立，**取代「无 .git」旧结论**）
- 仓库根 = 项目根 `.git`，分支 **`main`**；`core.autocrlf = true`（机器级 ⇒ LF→CRLF 警告无害）。
- 基线提交 **`5b4d8534eaf251fffbd36dbc8595b619527aa191`**（363 文件 / 5.01 MB）；后续 `b30329e`/`f24773f`/`d395547`/`95752b3`/`956a7ca`/`2d239fc`/`46eaf71`/`8702e18`/`9a0063c`/`29ca12e`/`483a803`；**基线不得 amend**。
- `.gitignore` = 标准 `dotnet new gitignore` 原样 + 末尾追加 `dist/`、`.workbuddy-ai/tmp/`、`*.test.db`。`.workbuddy-ai/` **非整目录忽略**：纳入 报告/`memory/`/`tools/`/`platform-integration/`。
- 每次提交前 `git diff --cached --name-only | grep -Ei "\.db$|/bin/|/obj/|dist/|\.ico$|\.exe$"` 必须为空。
- ⚠️ **遗留**：`Core.csproj:38` 引用**仓库外** Platform SDK ⇒ **全新克隆无法编译**（Stage 6 §五处理）。
- ⚠️ 现在**可以**用 `git diff`/`git log` 做交付说明，但**仍不得伪造历史**（Stage 0–5 无提交记录，不可补造）。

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
- ⭐ `DatabaseService` **无** `Execute(sql)`/无参 `CountFiles()`；`CreateCommand()` **自动复用** `BeginBatch()` 事务 ⇒ 批量写入必须走 DatabaseService 方法。

## 测试约定
- 断言守住「行为」，不许为过测试放宽阈值或删测试；不许 `#pragma warning disable`。目标 **0 警告 0 错误**、100% 通过。
- 轻量回归 `dotnet test`（`ScaleTests` 用 2 万行）；30 万行验证是手动 `tools/WENSoundCleaner.Benchmarks`（stage7/8 用假回收站，**`--mode realdb` 只在正式库副本上跑**）。
- ⭐⭐ **新增回归测试后必须 RED-CHECK**：撤掉修复确认测试变红再恢复。**一个「能通过」的测试不代表它真的在测东西；一个「变红了」的 RED-CHECK 也可能是假证据 —— 必须确认变红的原因正是撤掉的那一行。**
- ⭐⭐ **恒真/恒假断言是最大假证据来源**：① 不存在的路径 ⇒ 恒真；② 缺前置状态 ⇒ 恒假；③ 两条路径返回同一值 ⇒ 恒真。**写「X 被挡住」前先断一条前置条件证明「没有该因素时 X 本来是通的」；断言挑「只有目标路径才成立」的量。**
- ⭐⭐ **UI 测试 `task.GetAwaiter().GetResult()` 直接写 = 自死锁**（续体投递到 `DispatcherSynchronizationContext`）。必须先 `StaTestHost.WaitUntil(() => task.IsCompleted, ...)` 再取结果。
- ⚠️ **「等固定时长」不能当「等状态」用**；并发测试用 `TaskCompletionSource`/`Barrier` 造确定性同步点，**不许 `Thread.Sleep` 猜时序**（见 `ui-timing-stability-report.md`）。
- ⭐ **测试里读数据库文件不能用 `File.ReadAllBytes`**（与 SQLite 池持有的可写句柄冲突 ⇒ `IOException`）；用 `FileStream(..., FileShare.ReadWrite | FileShare.Delete)`。
- ⭐ **WPF 面板默认 `Collapsed` 时元素不参与布局** ⇒ `ItemsControl` 不生成项容器 ⇒ 里面的按钮不在视觉树里。UI 测试必须先 `Shell.Open(...)` 再 `PumpDispatcher`。`ItemsControl` 里按钮的 `DataContext` 就是那个项模型。
- ⭐ `net10.0-windows` 里 `Assert.Equal(["a","b"], x)` 可能推断不出类型 ⇒ 一律写 `new[] { ... }`。
- 只读校验真实库：`.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）。

## ⚠️ 本机硬件不稳（蓝屏）
2026-10-09 诊断：**根因 = 内存子系统在 DOCP/XMP 3600MHz 下不稳定（硬件层），非本项目代码**（开机→蓝屏仅 60 秒）。⇒ **内存问题处理前不要跑大规模磁盘 IO 测试；期间的「通过/失败次数」不宜作强证据。**（用户已「暂缓排查」）

## 回收站 / 删除（**已根治，不要回退**；细节见 `gotchas.md` §回收站）
- ⭐⭐ **根因**：回收站 95.56% 是 SQLite 的 `.db-journal`（安全软件进程级挂钩删除 API；`journal_mode=delete`）。次要：`Directory.Delete` 每目录 1 条。
- ✅ **Plan B**：`DatabaseService(path, journalMode = null)` 默认 `null` ⇒ 生产字节级不变，测试统一传 `"memory"`；`RealDelete.DeleteDirectory` 用 P/Invoke + `FILE_FLAG_DELETE_ON_CLOSE`，**绝不退回** `Directory.Delete`。
- ⭐ **永久删除正确姿势**：文件 `FileOptions.DeleteOnClose`；目录 P/Invoke `CreateFileW` + `FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_DELETE_ON_CLOSE`。⚠️ `rm -rf` 删临时目录照样进回收站。
- ⚠️⚠️ **绝对计数不能当判据** ⇒ **只能按 `$I` 内嵌原始路径过滤归属**。回收站按**卷**划分，`$I`/`$R` 扁平躺在 `<卷>:\$Recycle.Bin\<SID>\`；本机临时目录与回收站同在 E: 卷。
- 清理用 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py`（默认 dry-run，**绝不清空整个回收站**）。⚠️ agent 单轮最多删 50 个文件。

## 当前进展锚点
- **V1 已封板**（2026-10-12，版本 1.0.0，可发布）。**Platform 接入 Stage 0–5 已完成**（默认关闭，逐字节兼容单机）。**Stage 6-PRE Git 基线已建立**。
- **⭐ Stage 6 已全部完成**（2026-10-13）：6-A 启动接线 R1（`2d239fc`）/ 6-B 授权闭环 R2（`46eaf71`）/ 6-C 授权 UI（`8702e18`）/ 6-D 可靠性 R3–R6 + 竞态修复（`29ca12e`）/ 6-E 整阶段验收 21 项（`483a803`）/ §五 跨仓库依赖（`Directory.Build.props` + `platform-dependency.local.props.example`）。
- ⏸️ **Stage 6 已完成即停**：不自动开始 Stage 7、不自动开展三应用联合测试，等用户审阅 `platform-integration/stage6-final-acceptance-report.md` 并授权。
- ⚠️ 未验证（**不得标为通过**）：与真实 Platform 的互通、真实 Host 断线重连演练、Platform 版本不兼容场景。
- ⚠️ 构建前置：Core 编译期引用仓库外的 Platform SDK ⇒ 见 `Directory.Build.props` 四条解析途径；`platform-dependency.local.props` **本机专属、不入库**。
- ⚠️ 回收站里有 3941 条本项目测试临时产物（跑测试副产物）；`.workbuddy-ai/tmp/` 26 MB **保留未删**，等用户决定。
