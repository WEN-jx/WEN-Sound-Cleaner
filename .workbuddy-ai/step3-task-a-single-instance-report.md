# WEN Sound Cleaner｜Step 3 封版前独立任务 A：单实例限制

> 日期：2026-10-12 00:03 ~ 00:5x
> 任务目标：确保**同一 Windows 用户会话中，同一时间只能存在一个 WEN Sound Cleaner 实例**。
> 结论：**已完成并全部验证通过。** 单实例定向 11/11、托盘生命周期 28/28、Core 680/680、UI 196/196、Build 0 警告 0 错误、正式库基线完全一致。
> ⚠️ 一条必须写进封版说明的**边界**：本方案只覆盖**同一会话**（`Local\`）。跨会话（多用户 / 远程桌面）仍然可以各跑一个，见 §八 剩余风险 4。

---

## 一、修改文件清单

### 新增（4 个产品文件）

| 文件 | 职责 |
|---|---|
| `src/WENSoundCleaner.App/Services/SingleInstanceGuard.cs` | 命名 Mutex 的取得 / 持有 / 释放。名字 `Local\<实例标识>.SingleInstance` |
| `src/WENSoundCleaner.App/Services/ISingleInstanceWakeChannel.cs` | 「第二实例唤醒首实例」这条通道的抽象（可注入，测试用假实现） |
| `src/WENSoundCleaner.App/Services/NamedPipeSingleInstanceWakeChannel.cs` | 用**本机命名管道**实现唤醒通道 |
| `src/WENSoundCleaner.App/Services/SingleInstanceSession.cs` | 把「锁 + 通道」装配成一次启动决策：`Start(startPrimary)` |

### 修改（2 个产品文件）

| 文件 | 改动 |
|---|---|
| `src/WENSoundCleaner.App/App.xaml.cs` | `OnStartup` 第一件事改成抢锁；抢不到就唤醒并 `Shutdown(0)`；新增 `ClaimSingleInstance()` / `OnWakeRequested()` / `_wakePending`；`OnExit` 最后一步释放锁 |
| `src/WENSoundCleaner.App/Services/TrayWindowCoordinator.cs` | `OnShowRequested` 里那三步抽成 `public void ShowMainWindow()`，托盘点击与唤醒请求**共用同一条路径** |

### 新增（1 个测试文件）

| 文件 | 内容 |
|---|---|
| `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs` | 11 条定向测试 + 3 个测试替身（`RunningInstanceStub` / `SessionHarness` / `FakeSingleInstanceWakeChannel`） |

### 明确**没有**改动（施工单 §二 边界）

`Core/` 一行未动（`OperationGate`、`FileMoveWorkflow`、Hash、清理、合并、补读、空文件夹清理全部原样）；`App.xaml` 未动；`MainWindow.xaml` / `MainWindow.xaml.cs` 未动；数据库 Schema 未动；未引入跨进程数据库锁或文件锁；未引入新功能面板。

> 本任务因此是**纯 App 层（外壳层）**改动 —— Core 连编译产物都没变。

---

## 二、单实例锁的完整生命周期

```
① 取得
   App.OnStartup                                     App.xaml.cs:73
     └─ ClaimSingleInstance()                        :123
          ├─ SingleInstanceSession.CreateDefault()   ← 锁 + 命名管道
          ├─ _singleInstance.WakeRequested += OnWakeRequested;   ← ⚠️ 先订阅（见 §四）
          └─ session.Start(StartApplication)         SingleInstanceSession.cs
               └─ SingleInstanceGuard.TryAcquire()
                    └─ new Mutex(initiallyOwned: false, "Local\WEN Sound Cleaner.SingleInstance")
                       mutex.WaitOne(0)              ← 非阻塞：拿不到就走

② 持有（从这一刻起一直到进程真正结束）
   · 建 AppServices / MainViewModel / MainWindow / 托盘 / 协调器
   · _window.Show()
   · PromptForUnfinishedTask()
   · 用户点 × → 隐藏到托盘        ← ★ 仍然持有
   · 窗口最小化 / 被别的程序盖住  ← ★ 仍然持有
   · 后台扫描 / Hash / 清理在跑   ← ★ 仍然持有

③ 释放（只有一条路径）
   WPF 触发 App.OnExit                               App.xaml.cs
     ├─ _trayWindow?.Dispose()
     ├─ ExitApplication()        → 摘托盘 → 停后台任务 → Shutdown()
     └─ _singleInstance?.Dispose()   ← ★ 放在【最后】：进程还在收摊时不许别人抢进来
          └─ SingleInstanceGuard.Dispose() → 关闭内核句柄
```

### 为什么 `Dispose()` 不调用 `Mutex.ReleaseMutex()`

`Mutex` 的**所有权绑定线程** —— 取得它的那条线程必须自己释放，换一条线程调 `ReleaseMutex` 会抛 `ApplicationException`。而退出路径上的收摊动作（摘托盘、停任务、结束进程）没有理由保证跑在当初取得锁的那条线程上。把一个和线程绑定的释放动作塞进退出流程，等于埋一个「关软件时偶尔报错」的坑。

直接关句柄就够了，而且语义正好是要的：**内核对象在最后一个句柄关闭时销毁**。本进程是唯一持有者，所以句柄一关锁就没了 —— 下一个进程创建同名对象时拿到的是一个全新的、没人持有的互斥体。

### 异常退出（崩溃 / 被任务管理器结束）

Windows 会在进程结束时关掉它的**全部**句柄 ⇒ 内核对象销毁 ⇒ 下次启动 `WaitOne(0)` 直接成功。
另外还兜了一条更刁的分支：**名字还在、但持有者已经死了**（内核把所有权标成「弃置」）时，`WaitOne(0)` 抛 `AbandonedMutexException`，代码把这一支当成「拿到了」—— 否则一次崩溃会让程序**永远起不来**，而且用户完全看不懂为什么。

---

## 三、第二实例唤醒机制

```
第二实例                                   首实例
────────                                   ────────
App.OnStartup
 └─ ClaimSingleInstance()
     └─ session.Start(...)
         └─ guard.TryAcquire() → false
             ├─ RequestWake()
             │    └─ NamedPipeClientStream(".", "<id>.SingleInstance.Wake")
             │         Connect(3000ms)   ← 服务端没起来就一直等，最多 3 秒
             │         WriteByte(1)
             │         Flush()
             └─ 返回 Secondary
 └─ Shutdown(0)                            （监听循环，Task.Run 上）
    ⚠️ 没有建 AppServices                      server.WaitForConnectionAsync()
    ⚠️ 没有碰数据库                            server.ReadAsync(1 byte)
    ⚠️ 没有开窗口                              → WakeRequested 事件
                                                    ↓
                                            App.OnWakeRequested()
                                              └─ Dispatcher.InvokeAsync(...)   ← 切回界面线程
                                                   └─ TrayWindowCoordinator.ShowMainWindow()
                                                        Show() + 还原最小化 + Activate()
```

**为什么选命名管道**：备选是「自定义窗口消息 + 找 HWND + PostMessage」（要先有地方存 HWND，找不到就得枚举顶层窗口，比管道脆）和「内存映射文件 + 轮询」（要自己定协议和超时）。命名管道 .NET 自带、不经网络栈、而且「客户端连上服务端」本身自带**就绪等待**语义 —— 正好对应施工单里那句「必须处理启动时通信服务尚未就绪的情况」。

**「尚未就绪」怎么兜住的**：`NamedPipeClientStream.Connect(timeout)` 在服务端出现之前会一直等，所以「首实例刚起来、管道还没创建好」和「首实例正在两次 `WaitForConnection` 之间换实例」这两种情况都被这 3 秒的等待覆盖。等不到就返回 `false`。

**送达失败怎么办**：**只结束自己，绝不开第二个窗口。** 这一条是硬约束（施工单 §四），由测试 10 守住。

**窗口还没建好就收到唤醒**：`App.OnWakeRequested` 发现 `_trayWindow` 还是 null 时，只置 `_wakePending = true`；`StartApplication` 在 `_window.Show()` 之后补一次 `ShowMainWindow()`。那一下不能丢 —— 丢了用户就会觉得「我点了图标，什么也没发生」。

**唤醒后的三种窗口状态**（施工单 §三.4）：正常显示 / 最小化 / 隐藏到托盘，全部走**同一个** `ShowMainWindow()`（`Show()` → 若最小化则还原 → `Activate()`）。托盘双击与唤醒请求共用这一段，不会出现两份实现。**不创建任何新窗口** —— 唤醒路径上根本没有 `new MainWindow`（全文见 §七 覆盖表）。

---

## 四、托盘隐藏与真正退出的区别

| | 点 ×（托盘可用） | 托盘菜单「退出软件」 | 托盘起不来时点 × |
|---|---|---|---|
| 入口 | `MainWindow.OnWindowClosing` | `TrayWindowCoordinator.OnExitRequested` | `MainWindow.OnWindowClosing` |
| 动作 | `e.Cancel = true` + `Hide()` | `App.ExitApplication()` | 真的关闭窗口 |
| 走到 `App.OnExit` 吗 | **不会** | 会 | 会（`Closed` → `ExitApplication`） |
| **单实例锁** | **★ 不释放** | 释放 | 释放 |
| 后台任务 | 继续跑 | 停下（快照留在磁盘） | 停下 |

**锁的释放点只有一个：`App.OnExit`。** 因为「隐藏到托盘」这条路径**根本走不到** `OnExit`，所以「隐藏时仍然持锁」是**结构上自动成立**的，不需要在任何地方加一句 `if (隐藏) 不要释放`。这一点由测试 3 守住。

---

## 五、启动竞态处理

**产品侧**：命名 Mutex 由内核串行化，`WaitOne(0)` 只有一条线程能成功。两个进程几乎同时启动时，一个拿到、另一个拿不到 ⇒ 不可能出现「两个进程都认为自己是主实例」。若首实例在拿到锁之后极短时间内崩溃，第二个进程会走「弃置」分支接管 —— 这是**正确**的（否则程序再也起不来）。

**测试侧（用 `Barrier` 确定性同步，20 轮）** —— 这个测试前后踩了**两个真实的推理陷阱**，两次都表现成「两条都成功」，值得记下来：

1. **赢家跑完就释放**：第一版把 guard 写在 lambda 里 `using` ⇒ 赢家线程跑完立刻 `Dispose` 把锁放了，输家才轮到执行 `WaitOne(0)`，看到的是一把**空闲的锁**。
   ⇒ 改成「赢家持锁到双方都比完」。
2. **赢家线程结束 = 互斥体被「弃置」**：只改成不 `Dispose` 还不够 —— **线程本身还是会结束**，内核把互斥体标成 abandoned，输家的 `WaitOne(0)` 于是抛 `AbandonedMutexException`，而那一支的处理是「拿到了」⇒ 又是两条都「赢」。
   ⇒ 加**第二道屏障**：两条线程都拿到结果之前谁都不许结束。

真实世界里两个「同时启动」的实例都是**活着**的（赢家会一直握锁到用户选「退出软件」），所以测试也必须让两条线程都活着。

---

## 六、测试覆盖情况

### 11 条定向测试（`SingleInstanceTests.cs`）

| 施工单要求 | 测试 | 关键断言 |
|---|---|---|
| 1 第一次启动成功取得锁 | `FirstLaunch_AcquiresTheLock_AndStartsThePrimaryApplication` | 拿到锁；启动动作执行 1 次；**已经开始监听**（否则会有「敲了门没人应」的窗口期） |
| 2 第二次启动无法取得锁 | `SecondLaunch_CannotAcquireTheLock` | `TryAcquire()` 为 false |
| 3 隐藏到托盘后仍然持锁 | `HidingToTheTray_KeepsTheLock` | 先断言「窗口确实隐藏了、没有被关掉」，再断言别的实例**依然抢不到** |
| 4 第二次启动能唤醒已有实例 | `SecondLaunch_WakesTheRunningInstance_ThroughTheRealNamedPipe` | **走真实命名管道**；送达为 true；首实例确实收到 |
| 5 最小化可正确恢复 | `WakeRequest_RestoresAMinimizedWindow` | **先断言窗口真的最小化了**（否则「恢复」根本没被测到），再断言变成 Normal |
| 5′ 隐藏到托盘可恢复（§三.4） | `WakeRequest_BringsBackAWindowThatIsHiddenToTheTray` | 走「通道 → 会话 → 宿主」整条线；窗口回来且**没有新窗口** |
| 6 真正退出后锁可释放 | `AfterARealExit_TheLockIsReleased` | 先断言「退出前抢不到」，再断言「退出后抢得到」；释放幂等 |
| 7 异常退出后可重新获得 | `AfterACrash_TheLockCanBeAcquiredAgain` | **先断言内核对象还在**（证明走的是「持有者已死」那一支，不是「从来没启动过」），再断言能拿到 |
| 8 同时启动只有一个成功 | `TwoInstancesStartingAtTheSameInstant_OnlyOneWins` | `Barrier` 双屏障 × 20 轮，每轮**恰好一个**成功 |
| 9 第二实例不初始化第二套 AppServices | `TheSecondInstance_NeverBuildsItsOwnServices` | 启动动作计数 **0**；锁未持有；唤醒仍然发了 1 次 |
| 10 唤醒失败不创建第二主窗口 | `WhenTheWakeRequestFails_TheSecondInstanceStillOpensNoWindow` | 送不到 ⇒ 窗口计数 **0**（绝不退回去开第二个窗口） |

### 测试隔离（施工单 §五「独立测试 Mutex 名称」）

每个测试用 `"WEN Sound Cleaner Test " + Guid.NewGuid()` 作为实例标识 ⇒ 既不会去抢正式程序正在用的那把锁，也不会让并行跑的测试互相抢锁。

### 两条测试纪律（写进文件注释，防止以后写错）

1. **「第二个实例」必须换一条线程**：`Mutex` 的所有权**按线程可重入**，在本线程再抢一次会成功 —— 那会把「第二次启动拿不到锁」这条结论变成假的。测试用 `RunningInstanceStub`（另一条线程持锁不放手）和 `TryAcquireOnAnotherThread` 来保证这一点。
2. **并发测试必须确定性同步**：`Barrier` + `Join`，没有一处用「睡固定时长」当同步手段。

### RED-CHECK（撤掉修复，确认测试真的变红）

| 编号 | 撤掉什么 | 变红的测试 | 条数 |
|---|---|---|---|
| RC-1 | `Start` 抢不到锁也执行 `startPrimary()` | #9 #10 | 2 |
| RC-2 | `TryAcquire` 不认 `AbandonedMutexException` | #7 | 1 |
| RC-3 | `Start` 不转发通道上的唤醒请求 | #4 #5′ | 2 |
| RC-4 | `ShowMainWindow` 不还原最小化 | #5 | 1 |
| RC-5 | `Guard.Dispose` 不关句柄（= 退出不释放） | #6 | 1 |

全部恢复；`grep -rn REDCHECK src/ tests/ tools/` ⇒ **无残留**。

### 无自动化覆盖（如实声明）

- `App.OnStartup` / `App.OnExit` 的**接线本身**（App 一实例化就会去碰真实数据目录，是本项目铁律禁止的）。覆盖方式是把决策抽成可测的 `SingleInstanceSession.Start`，再逐行对照报告说明。
- `App.OnWakeRequested` 里那次 `Dispatcher.InvokeAsync`（界面线程切换）。
- `_wakePending`「启动极早期收到唤醒」那条补一次路径。

---

## 七、Core / UI / Build 结果

按施工单 §六 的顺序执行：

| 步骤 | 命令范围 | 结果 | 耗时 |
|---|---|---|---|
| 1 单实例定向 | `--filter FullyQualifiedName~SingleInstanceTests` | **11/11 全绿** | 1 s |
| 2 托盘生命周期相关 UI | `TrayLifecycleTests` + `TrayDialogTests` + `MainWindowSmokeTests` | **28/28 全绿** | 19 s |
| 3 Core 全量 | `WENSoundCleaner.Tests` | **680/680 全绿** | 11 s |
| 4 UI 全量 | `WENSoundCleaner.UiTests` | **196/196 全绿**（185 基线 + 11 新增） | 1 m 25 s |
| 5 Build | `dotnet build WENSoundCleaner.slnx --no-incremental` | **0 警告 0 错误**，exit=0 | 12.06 s |

### ⚠️ 第 3 步的第一次运行：1 条失败，已确认是**环境性抖动**

- 失败用例：`TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry`
- 数字：`Expected: 192433 / Actual: 192441`（测试窗口内回收站**绝对条数**涨了 8 条）
- **决定性证据**：`tests/WENSoundCleaner.Tests/WENSoundCleaner.Tests.csproj` **只引用 `WENSoundCleaner.Core`**，根本不编译 App 项目 ⇒ 本轮（纯 App 层 + UiTests）改动**不可能**影响这个用例；且**复跑 680/680 全绿**。
- 这与上一轮记录的现象完全一致（回收站绝对计数不可当判据：别的进程会让它在几分钟内自涨上百条）。

---

## 八、正式数据库只读基线

`.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）：

| 项 | 基线 | 本轮实测 | |
|---|---|---|---|
| 文件大小 | 372,097,024 B | **372,097,024 B** | ✅ |
| `user_version` | 2 | **2** | ✅ |
| 用户表 | `Files` / `Libraries` / `Operations` | **同左（3 张）** | ✅ |
| 索引数 | 7 | **7** | ✅ |
| `Libraries` | 5 | **5** | ✅ |
| `Files` | 537,953 | **537,953** | ✅ |
| `Operations` | 142 | **142** | ✅ |
| v2 关键列 | `Files.Bitrate` / `Operations.FileCount` | **都有** | ✅ |

`Database` 目录下也没有出现 `pending-task.json` ⇒ 正式程序本轮没有被跑起来过。

### 回收站（只读统计，本轮**未删除任何条目**）

时间窗 2026-10-12 00:00 起，新增 `$I` 条目共 **295** 条，按内嵌原始路径归类：

| 条数 | 位置 | 说明 |
|---|---|---|
| 76 | `E:\Temp\WENSoundCleanerTests\` | Core 测试临时目录（`-journal` 与临时文件，既有行为） |
| ~134 | 项目 `bin/` / `obj/` | `--no-incremental` 全量重建 |
| 6 | `VBCSCompiler` | 编译器服务临时物 |
| 3 | `MSBuildTemp*` | 工具链临时物 |
| 2 | 随机名（`jgjsbrbb` 等） | 工具链临时物 |
| **7** | `E:\WEN Audio Bus Data\settings*.json` | **另一个无关项目** ⇒ 再次证明「绝对计数不可当判据」 |
| **0** | `E:\Temp\WENSoundCleanerUiTests\` | ⭐ **本轮 11 条新增 UI 测试一条都没往回收站倒东西** |

⚠️ **2 个 SID 目录读不到**（`…-1001`、`…-500`，`WinError 5`）⇒ **存在假阴性可能，如实声明**。

---

## 九、剩余风险

1. **唤醒失败时用户没有任何反馈**：第二实例静默退出。若首实例的管道恰好不通，用户会看到「双击了图标，什么都没发生」。可选改进：在唤醒失败时弹一句「程序已经在运行，但没能把它的窗口叫到前面来」。本轮**刻意没做** —— 施工单只要求「不启动第二套主窗口」，而多弹一个模态框会给退出路径引入新的挂起面。
2. **三处接线无自动化覆盖**（`OnStartup` / `OnExit` / `_wakePending`），理由见 §六。
3. **⚠️ 只覆盖同一会话**：互斥体名带 `Local\` 前缀 ⇒ 同一台机器上**不同登录会话**（多用户 / 远程桌面）仍可各跑一个，而数据目录 `E:\WEN Sound Cleaner Data` 是**机器级**的 ⇒ 跨会话仍然可能同时写同一个数据库。这是**本方案没有覆盖**的部分。要覆盖需要换成 `Global\` 前缀或按数据目录加锁 —— 但那会挡掉「多用户各自使用」这种正常用法，需要先和需求确认。
4. **数据目录路径写死**（`AppPaths.DefaultDataRoot`）：若将来支持自定义数据目录，互斥体名字应当跟着数据目录走，否则「两个不同数据目录」也会被误挡。
5. **没有「我就是要开两个」的出口**：现在多开会被静默挡掉（+ 唤醒）。对普通用户这是想要的行为；对调试/对比场景不友好。
6. **`Mutex` 所有权绑定线程**：本实现刻意不调 `ReleaseMutex`，靠关句柄释放。若将来有人「顺手」加上 `ReleaseMutex`，在非持有线程上会抛 `ApplicationException` —— 已在 `SingleInstanceGuard.Dispose` 的注释里写明理由。
7. 命名管道的监听循环在 `Dispose` 时**只 Cancel、不等它结束**（避免为退出路径引入竞态）。进程随即结束，无实际影响。

---

## 十、与 Step 3 封版的关系

本任务把封版说明里的第 ① 条前提

> ① 同一时间只运行一个实例（当前无强制手段，靠用户与交付说明约束）

从「**约定**」升级为「**保证（同一 Windows 用户会话内）**」。

封版说明仍需保留的一条前提：**不要在文件移动过程中关闭程序**（进程被杀时磁盘与数据库可能不一致，需重新扫描校正）。
