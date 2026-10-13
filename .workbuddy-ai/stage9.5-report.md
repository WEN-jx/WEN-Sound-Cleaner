# WEN Sound Cleaner — Stage 9.5 / Patch 执行报告

**功能：系统托盘 + 任务进度保护**
**最终目标：关闭窗口 ≠ 退出程序**
版本 `0.6.0` ｜ `系统托盘与任务进度保护（关闭窗口不退出程序，任务进度可恢复）`

> ⚠️ **编号说明（后补）**：本功能最初被写成「Stage 9」。后来
> **Stage 9 被「音效包（文件夹级）管理与空文件夹清理」正式占用**，
> 于是本功能改成**非编号**的 **Stage 9.5 / Patch**。
> 因此本文件（原 `stage9-report.md`）已更名为 `stage9.5-report.md`。
> 下面正文里出现的「Stage 9」一律指**本功能**，不是音效包那一个 Stage 9。
> 音效包的报告见 `.workbuddy-ai/stage9-report.md`。

---

## 一、修改前架构（动手前先看清楚）

按需求第十一节要求，先回答了 7 个问题。**结论：不需要新造任何 TrayManager / TaskManager**，因为这套架构里该有的东西都已经有了。

| # | 问题 | 答案（Stage 9.5 / Patch 之前） |
|---|---|---|
| 1 | 主窗口类 | `src/WENSoundCleaner.App/MainWindow.xaml(.cs)` |
| 2 | 入口点 | `App.xaml`（`StartupUri="MainWindow.xaml"`）+ `App.xaml.cs` |
| 3 | 关闭事件 | `MainWindow` 构造函数里 `Closing += OnWindowClosing`；处理器内容是 `_viewModel.Dispose()` —— **点 × 就取消后台任务** |
| 4 | 后台任务入口 | `IScanService.StartScan()` / `IHashService.StartHash()` → `JobSessionBase` + `Task.Run` |
| 5 | 进度管理 | `IProgress<ScanProgress>` / `IProgress<HashProgress>`（构造时捕获 UI 线程的 `SynchronizationContext`） |
| 6 | 数据持久化 | SQLite（`DatabaseService`）+ `AppPaths` 统一管路径 |
| 7 | 取消机制 | `JobSessionBase.Cancel()`（`CancellationTokenSource`），`ViewModel.Dispose()` 会调它 |

### 关键发现：**续跑根本不需要新的处理逻辑**

这是整个 Stage 9.5 / Patch 最重要的一个判断。

`ScanWorkspace` 本来就在做增量比对：按 `(LibraryId, FullPath)` 查已有记录，比较 `FileSize + ModifiedTime`——

- 没变 → `SkippedCount++`（跳过）
- 变了 → 保留 `Id`、清空 `FileHash`、更新
- 磁盘上没了 → 置 `MISSING`
- 没见过 → 插入新记录

所以「接着上次继续」= **把整棵树原样再走一遍**，处理过的文件会自动被跳过。

这条结论直接满足了需求第六节（「复用已有 SQLite / JSON 索引基础设施，不要新建第二套数据库系统」），并且让 `processedFiles` **在设计上就不可能被当成续跑位置** —— 代码里没有任何一处拿它决定「从第几个文件开始」。

### 发现的问题（如实记录）

⚠️ `ScanWorkspace` 只在累计 **1000 次写入**时提交一次事务，而每个文件要写 2 次（临时表 `MarkSeen` + `Files` 插入）⇒ 实际约每 **500 个文件**才真正落库。

后果：进度快照里的 `processedFiles` 可能比「已经持久化到数据库的记录数」领先约 500。这是**刻意的取舍** —— 代码注释里的原话是「宁可丢掉最后不到 1000 条，也不要留下一个写了一半的批次」。

因此续跑的保证是「**不会重复插入、不会丢文件**」，而**不是**「零重复劳动」。这一点没有掩饰，写进了代码注释和测试注释里。

---

## 二、需要修改的文件

### 新增（Core，18 个文件中的 9 个）

| 文件 | 作用 |
|---|---|
| `Core/Jobs/JobKind.cs` | 任务种类常量（`scan`/`hash`），`IsKnown` / `DisplayName` |
| `Core/Jobs/JobCheckpoint.cs` | 进度快照模型。JSON 字段名严格照需求：`taskType` / `status` / `rootPaths` / `totalFiles` / `processedFiles` / `successFiles` / `failedFiles` / `skippedFiles` / `progress` … |
| `Core/Jobs/JobCheckpointStore.cs` | 快照读写。**永不抛异常**；写入用「临时文件 + 原子替换」 |
| `Core/Jobs/JobCheckpointSaver.cs` | 节流器：**每 100 个文件 或 每 3 秒**存一次；任务结束立即存 |
| `Core/Jobs/JobResumePolicy.cs` | 纯逻辑：判断一份快照「该不该拿出来问用户」「能不能真的继续」 |
| `Core/Jobs/JobResumePoint.cs` | 传给扫描的续跑起点（**只用于显示**） |
| `Core/Jobs/TrayTooltip.cs` | 托盘悬停文案的拼装 + 长度上限 |
| `Core/Jobs/TrayMenu.cs` | 托盘菜单**定义**（四项 + 分隔符），放在 Core 才能被测试 |
| `Core/Jobs/UiSettings.cs` | 「不再提示」这类界面偏好（**故意不进数据库**） |

### 新增（App）

| 文件 | 作用 |
|---|---|
| `App/Services/ITrayPresenter.cs` | 托盘的抽象接缝（给测试用） |
| `App/Services/TrayIconService.cs` | 真实现。**全程序唯一碰 `System.Windows.Forms` 的文件** |
| `App/Services/ApplicationExitCoordinator.cs` | 退出编排：摘托盘 → 停任务 → 结束进程，且幂等 |
| `App/Services/TrayWindowCoordinator.cs` | 托盘事件 → 窗口行为 |
| `App/ViewModels/ResumeTaskViewModel.cs` | 「继续任务」对话框的视图模型 |
| `App/ResumeTaskWindow.xaml(.cs)` | 「继续任务 / 重新开始 / 取消」对话框 |
| `App/CloseToTrayHintWindow.xaml(.cs)` | 首次点 × 的一次性提示（带「不再提示」） |

### 修改

| 文件 | 修改原因 |
|---|---|
| `Core/AppPaths.cs` | 新增 `JobCheckpointFile`（`Database/pending-task.json`）、`UiSettingsFile` |
| `Core/AppInfo.cs` | 版本 `0.5.0 → 0.6.0`，Stage 字符串更新 |
| `Core/Scanner/IScanService.cs` | `ScanRequest.ResumeFrom`（**只用于显示**） |
| `Core/Scanner/ScanProgress.cs` | `IsResumed` / `EffectiveScannedCount` / 续跑感知的 `ProgressPercent` |
| `Core/Scanner/AudioScanService.cs` | 接快照存储、建/存/收尾快照 |
| `App/WENSoundCleaner.App.csproj` | `UseWindowsForms` + `<Using Remove …>`（见下方「踩到的坑」） |
| `App/App.xaml` | 去掉 `StartupUri`，`ShutdownMode="OnExplicitShutdown"` |
| `App/App.xaml.cs` | 启动接线 + 未完成任务询问 + 退出路径 |
| `App/MainWindow.xaml` | 标题区加「关闭窗口不会退出软件」提示 |
| `App/MainWindow.xaml.cs` | `HideOnClose` 开关 + `CloseToTrayRequested` + 重写 `OnWindowClosing` |
| `App/Services/AppServices.cs` | 提供 `Checkpoints` / `UiSettings`，扫描服务接上快照存储 |
| `App/ViewModels/MainViewModel.cs` | `TrayText`、`TaskFinishedNotice`、未完成任务检测与续跑 |

### 删除

- `App/TrayProbe.cs` —— 临时编译探针，用完即删。

---

## 三、完整修改代码（关键片段）

### 3.1 关闭窗口：`MainWindow.OnWindowClosing`（核心）

```csharp
private void OnWindowClosing(object? sender, CancelEventArgs e)
{
    if (!HideOnClose)
    {
        // 托盘不可用（或者根本没启用这个功能）：按老规矩来。
        _viewModel.Dispose();
        return;
    }

    e.Cancel = true;

    // 提示放在 Hide() 之前：这时窗口还在，提示可以正当地挂在它上面。
    CloseToTrayRequested?.Invoke(this, EventArgs.Empty);

    Hide();
}
```

两条不能动的规矩：

- **绝不**调用 `Application.Exit()` / `Process.Kill()`，也**绝不**去动后台任务。
- 托盘**不可用**时**必须**让关闭真的发生 —— 因为 `ShutdownMode` 已经改成 `OnExplicitShutdown`，这里若既隐藏又不退出，进程就会变成**没有窗口、也没有托盘的幽灵**。

`HideOnClose` 默认 `false`，由 App 在确认托盘创建成功后才置 `true`：

```csharp
_tray.Show();
_window.HideOnClose = _tray.IsVisible;   // ⚠️ 托盘起不来就不许隐藏
```

### 3.2 退出编排：`ApplicationExitCoordinator.Exit`

```csharp
public void Exit()
{
    if (_exited) { return; }      // 幂等
    _exited = true;

    _tray?.Dispose();             // 1. 先摘托盘图标（否则留幽灵图标）
    _viewModel?.Dispose();        // 2. 再停后台任务（现场留在磁盘上）
    _shutdown();                  // 3. 最后结束进程
}
```

顺序不能变；幂等也是必须的 —— 「退出」有多个入口（托盘菜单、窗口真的被关、启动失败），它们可能在同一瞬间都触发。

### 3.3 完成通知：只在窗口看不见时才弹

```csharp
private void OnTaskFinished(object? sender, TaskFinishedNotice notice)
{
    if (_window.IsVisible) { return; }   // 窗口就在眼前时不弹 = 通知不频繁
    _tray.Notify(notice.Title, notice.Message);
    NotificationCount++;
}
```

### 3.4 快照收尾：取消时**保留**现场

```csharp
if (session.Status == JobStatus.Completed) { saver.Clear(); return; }

if (session.Status == JobStatus.Cancelled)
{
    // 保留现场，一个字都不改。
    return;
}

// 失败：把现场连同失败状态一起写下来。
checkpoint.Status = JobCheckpointStatus.FromJobStatus(session.Status);
…
saver.SaveNow(checkpoint);
```

「取消」有两个来源：界面上的「取消」按钮、以及退出流程（`ViewModel.Dispose()` 会取消任务）。**两者都意味着「没做完」**。如果把取消改写成 `cancelled`，退出时那条「还能接着跑」的证据就被自己抹掉了 —— 强杀恢复（Test 4）也就失效了。

### 3.5 续跑：不按 `processedFiles` 跳过

```csharp
public async Task<string?> ResumeUnfinishedTaskAsync()
{
    if (_unfinishedTask is not { } checkpoint) { return null; }

    var library = Libraries.FirstOrDefault(c => c.Id == checkpoint.LibraryId);
    if (library is null)
    {
        return $"上次那个音频库已经不在列表里了（Id = {checkpoint.LibraryId}），无法继续。\n" +
               "它可能已经被移除。请重新添加音频库，再手动开始一次扫描。";
    }

    SelectedLibrary = library;

    if (string.Equals(checkpoint.TaskType, JobKind.Hash, StringComparison.Ordinal))
    {
        return await StartHashAsync();   // Hash 本来就只挑没算过的，重跑即续跑
    }

    _pendingResume = JobResumePoint.From(checkpoint);
    return await StartScanAsync();
}
```

⚠️ **绝不能**按 `processedFiles` 去跳过前 N 个文件 —— 文件顺序会变。续跑靠的是**整棵树重走 + 路径/大小/修改时间增量**。

那个 `library is null` 的守卫也是必须的：少了它，`SelectedLibrary` 会静默回落到第一个库，于是「继续上次那个任务」就变成了「把另一个库从头扫一遍」。

### 3.6 项目文件：让托盘图标可用

```xml
<UseWPF>true</UseWPF>
<UseWindowsForms>true</UseWindowsForms>
…
<ItemGroup>
  <Using Remove="System.Windows.Forms" />
  <Using Remove="System.Drawing" />
</ItemGroup>
```

`System.Windows.Forms.NotifyIcon` 是**不引第三方包**的唯一现实选择。开了 `UseWindowsForms` 之后它会被塞进隐式 using，`Application` / `MessageBox` / `Clipboard` / `ComboBox` 立刻全部 `CS0104 不明确的引用`。上面两行 `<Using Remove>` 修掉了这 4 个错误，而且**没有改动任何一行既有 UI 代码**。

代价：与 trimming 不兼容（`NETSDK1175`）。App 不做 trim，所以无影响。

---

## 四、踩到的坑（本次新增）

| 坑 | 结论 |
|---|---|
| `NotifyIcon.Text` 长度上限 | **是 127 字符，不是 63**。实测：127 OK / 128 抛 `ArgumentOutOfRangeException`。按**字符**算，一个汉字算 1。`TrayTooltip.MaxLength = 127` |
| 气泡通知上限 | 标题 63 / 正文 255。**这两个是按 Win32 缓冲推断的，没有实测** —— 与上面实测过的 127 分开标注 |
| `App` 类无法测试 | 一 `new` 就会碰真实数据目录。所以退出编排、托盘-窗口联动都抽成可注入的独立类，让规则变成可断言的事实 |
| 托盘文案有两个来源 | 构造时先推一次 `_tray.UpdateTooltip(_viewModel.TrayText)`，以视图模型为唯一来源 |
| 测试等错了信号 | 见下节 |

### 测试等错了信号（本次真正修掉的 bug）

`ClosingDuringAScan_DoesNotStopIt_...` 一度报 `Assert.Single() Failure: The collection was empty`。

原因：视图模型在 `finally` 里把 `IsScanning` 置 `false`，但那时活还没干完 —— 后面还要刷库摘要、刷文件列表、刷重复信息，**最后才触发 `TaskFinished`**。测试只等 `IsScanning`，于是在「已经不算在扫描了，但气泡还没弹」那一小段时间里就返回了。

而这个顺序是**刻意的**（注释原话：「先把界面收拾干净再弹，用户点通知回来才不会看到旧数据」）。

修法：给测试宿主加一个确定性的信号 `TaskFinishedCount`，并且**必须在协调器之后订阅**（事件处理器按订阅顺序调用，协调器才是弹气泡的那个）。两个断言气泡的测试都改成等 `TaskFinishedCount > 0`。

顺带把 `VisibleWindow_DoesNotPopABalloon` 也修了 —— 它原来会因为「还没轮到弹气泡」而**假通过**，那样它就没有在测「窗口可见时不弹气泡」这件事。

---

## 五、Build

| 配置 | 结果 |
|---|---|
| Debug | **0 个警告 / 0 个错误** |
| Release | **0 个警告 / 0 个错误** |

> 中途 Release 曾报 10 警告 + 2 错误，全部是 `MSB3026`/`MSB3021`/`MSB3027` **文件被占用**（之前为演示打开的那个 App 实例锁住了输出 DLL），与代码无关。关掉进程后即为 0/0。

---

## 六、运行测试

```bash
export TEMP='E:\Temp'; export TMP='E:\Temp'
cd "E:/WorkBuddy Ai/SoundCleaner"
"C:/Program Files/dotnet/dotnet.exe" build -c Debug   --nologo
"C:/Program Files/dotnet/dotnet.exe" build -c Release --nologo
"C:/Program Files/dotnet/dotnet.exe" test tests/WENSoundCleaner.Tests   -c Debug --no-build --nologo
"C:/Program Files/dotnet/dotnet.exe" test tests/WENSoundCleaner.UiTests -c Debug --no-build --nologo
```

---

## 七、测试结果

### 7.1 全量

| 套件 | 结果 | 耗时 |
|---|---|---|
| `WENSoundCleaner.Tests`（Core） | **425 / 425 通过**，0 失败 | 1 分 20 秒 |
| `WENSoundCleaner.UiTests`（真的 `Show()` 窗口） | **71 / 71 通过**，0 失败 | 1 分 3 秒 |

### 7.2 需求第十节的验收测试，逐条对应

| 需求 | 对应测试 | 状态 |
|---|---|---|
| **Test 1** 开始扫描 → 点 × → 窗口消失 + 托盘图标在 + 扫描继续；再打开进度没丢 | `TrayLifecycleTests.ClosingDuringAScan_DoesNotStopIt_AndItFinishesAndNotifiesThroughTheTray`（断言 `IsVisible == false`、`ClosedCount == 0`、`IsScanning` 仍为 true） | ✅ |
| **Test 2** 扫描中关闭窗口 → 扫描能正常完成 | 同上（等到 `TaskFinished`，断言结果文字含「扫描完成」） | ✅ |
| **Test 3** 托盘「退出软件」→ 真的退出，并保存任务状态 | `TrayExit_StopsTheTask_RemovesTheTrayIcon_AndShutsDownExactlyOnce`（断言托盘已摘、任务已停、`Shutdown` 只发生一次） | ✅ |
| **Test 4** 50000/100000 强杀 → 重启检测到未完成任务 → 选「继续任务」→ 从中断处继续，不是从 0 | `ScanCheckpointTests.InterruptedScan_ThenResume_DoesNotStartFromTheFirstFile`（1000 个文件、第 600 个时中断，断言续跑时跳过 ≥ 400、库内每个路径**只有一条记录**、TaskId 沿用） | ✅ |
| **Test 5** 没有后台任务时点 × → 窗口隐藏、程序留在托盘；双击 → 窗口回来 | `Close_WithATray_HidesTheWindowAndTheTrayCanBringItBack` | ✅ |

### 7.3 变异验证（证明测试真的在测东西）

按项目铁律：**把修复临时撤掉，确认测试真的变红，再恢复**。共做了 6 处。

| # | 被撤掉的守卫 | 变红的测试 | 结果 |
|---|---|---|---|
| 1 | `MainWindow.HideOnClose` 恒为 `false` | `Close_WithATray_HidesTheWindowAndTheTrayCanBringItBack`、`ClosingDuringAScan_DoesNotStopIt_...` | ✅ 如期变红 |
| 2 | `ApplicationExitCoordinator` 的**顺序**（先 `Shutdown` 再摘托盘） | `ExitCoordinator_DisposesTheTrayBeforeStoppingTheTask_AndThenShutsDown` | ✅ |
| 3 | `ApplicationExitCoordinator` 的**幂等** | `ExitCoordinator_IsIdempotent`、`TrayExit_StopsTheTask_...` | ✅ |
| 4 | `TrayWindowCoordinator` 的「窗口可见时不弹气泡」 | `VisibleWindow_DoesNotPopABalloon` | ✅ |
| 5 | `AudioScanService`「取消时保留快照」 | `CancelledScan_KeepsTheCheckpointAsRunning`、`InterruptedScan_ThenResume_...` | ✅ |
| 6 | `JobResumePolicy` 的「一个都没处理就不提示」 | `Evaluate_ReturnsNoWhenNothingWasProcessed` | ✅ |

第 1–4 项一起施加时：**恰好 6 个测试变红，另外 5 个仍绿** —— 说明每个守卫都有专属的测试兜底，没有互相顶替。全部恢复后重跑全量，回到 425/425 + 71/71。

---

## 八、真实数据库状态（如实报告）

项目铁律原本要求：每个 Stage 收工时真实库必须仍是 `Libraries=0 / Files=0 / Operations=0`。

**本次检查结果与铁律不符，但这不是测试污染：**

```
数据库文件        : E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db
文件大小          : 360,927,232 字节
user_version      : 1
Libraries         : 5 行
Files             : 537,937 行（全部 ACTIVE，合计约 2.4 TB）
Operations        : 0 行
索引数量          : 7（与 Stage 8 收工时一致）
用户表            : Files / Libraries / Operations
```

`Libraries` 内容是：

| Id | 名称 | 根路径 | 添加时间 |
|---|---|---|---|
| 1 | 2 | `H:\2` | 2026-09-30 19:53:48 |
| 2 | 1 | `H:\1` | 2026-09-30 19:53:55 |
| 3 | SFX | `H:\SFX` | 2026-09-30 19:54:01 |
| 4 | AMB | `H:\AMB` | 2026-09-30 19:54:07 |
| 5 | 新下载 | `H:\新下载` | 2026-09-30 19:54:13 |

这些是**用户自己真实的音效库**（`H:\` 盘），于 9 月 30 日晚间添加并扫描。**不是测试写进去的**：所有测试都走 `TempDatabase` / `TempDirectory`，路径在临时目录下。

结论：

- ✅ 真实库的**结构**没有被污染：`user_version = 1`、3 张用户表、7 个索引，与 Stage 8 收工时完全一致。
- ✅ `Operations = 0` —— 从未执行过任何清理，**磁盘上没有文件被删过**。
- ⚠️ 铁律中「真实库必须是空的」这一条**已经过时**：用户已经开始拿它跑真实数据了。后续 Stage 的验收标准应当改成「**结构不变 + Operations 不被测试写入**」，而不是「必须为空」。

另外：为完成 Release 构建，我终止了之前为演示而打开的那个 App 实例（`taskkill /F`）。这会在 `Database/` 下留下一个 `wensoundcleaner.db-journal`（约 1.28 MB）。这是 SQLite 的回滚日志，**下次打开数据库时会被自动回滚清理**，不影响数据完整性（上面那次只读检查读到的 537,937 行就是回滚后的状态）。

---

## 九、Stage 9.5 / Patch 收工状态

- ✅ 关闭窗口 ≠ 退出程序
- ✅ 托盘菜单：显示主界面 / 隐藏主界面 / 当前任务状态 / 退出软件（+ 分隔符）
- ✅ 双击图标恢复窗口
- ✅ 只有「退出软件」真正退出
- ✅ 悬停提示：扫描中「正在扫描：N / M」，空闲「就绪」，完成「任务完成」
- ✅ 进度快照：每 100 个文件 或 每 3 秒；任务结束立即存；原子替换写入
- ✅ 异常退出后重启检测未完成任务并询问（继续 / 重新开始 / 取消）
- ✅ 续跑**不依赖** `processedFiles`
- ✅ 窗口隐藏时用托盘通知；窗口可见时不弹
- ✅ 关闭按钮旁有提示；首次点 × 有一次性的「知道了 / 不再提示」
- ✅ 既有功能（扫描 / Hash / 去重 / 清理 / 撤销 / 分页 / 取消 / 多目录）全部未受影响
- ✅ Debug + Release 均 0 警告 0 错误；Core 425/425、UI 71/71

### 尚未完成（如实列出）

1. **需求第十节 Test 4 的 5 万 / 10 万规模版本**没有实机跑。测试里用的是 1000 个文件（跨过 `ScanWorkspace` 的 1000 次写入提交边界，这是能验证「不重复插入、不丢文件」的最小规模）。真正的 5 万文件强杀恢复需要在普通终端里手动做。
2. **Stage 8 遗留的 30 万行规模验证**仍待用户在普通终端里跑（沙箱会拦截文件移动）。命令见 `.workbuddy-ai/stage8-report.md` §22。
3. `TrayTooltip` 的气泡长度上限（63 / 255）是**按 Win32 缓冲推断**的，未实测。

---

**Stage 9.5 / Patch STOP.** 不自动进入下一阶段。
