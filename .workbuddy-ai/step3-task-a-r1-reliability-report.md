# WEN Sound Cleaner · 任务 A-R1 最小可靠性修复施工报告

> 施工单：《任务 A-R1 最小可靠性修复施工单》
> 范围：**只动 App 外壳层**。`Core/`、`OperationGate`、`FileMoveWorkflow`、数据库 Schema、正式音效库 —— **一律未碰**。
> 结论：**M-B / M-C / M-D 全部完成并通过 RED-CHECK；新增 8 条定向测试；Core 680 / UI 204 / Build 0 警告 0 错误；正式库完全一致。**

---

## 一、修改文件清单与逐文件改动

任务 A-R1 实际改动 **3 个文件**（2 个产品 + 1 个测试）：

| # | 文件 | 性质 | 对应修复 |
|---|---|---|---|
| 1 | `src/WENSoundCleaner.App/Services/NamedPipeSingleInstanceWakeChannel.cs` | 重写 | M-B + M-C |
| 2 | `src/WENSoundCleaner.App/App.xaml.cs` | 修改 | M-D |
| 3 | `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs` | 追加 | 8 条定向测试 + 1 个辅助方法 |

### 1.1 `NamedPipeSingleInstanceWakeChannel.cs`

**M-B（管道名加入 SessionId）**

- 构造函数签名改为 `NamedPipeSingleInstanceWakeChannel(string instanceId, int? sessionId = null)`；`sessionId` 为 `null` 时取 `Process.GetCurrentProcess().SessionId`（新增私有 `ResolveCurrentSessionId()`）。
- 新增只读属性 `SessionId` 与 `PipeName`。
- `BuildPipeName` 由 `$"{instanceId}.SingleInstance.Wake"` 改为 **`$"{instanceId}.{sessionId}.SingleInstance.Wake"`**。
- ⚠️ **客户端与服务端共用同一个 `_pipeName` 字段**（构造函数里算一次），这是「两边名字必须一致」的唯一保证点 —— `TrySendWake()` 与监听循环都读它，不存在两处各算一次的可能。
- ⚠️ **Mutex 侧未动**：`SingleInstanceGuard.BuildMutexName` 仍是 `Local\{instanceId}.SingleInstance`，**没有改成 `Global\`**。

**M-C（监听循环可靠性）**

- 新增 3 个常量：`ConnectTimeout = 3s`（原有）、`InitialRetryDelay = 200ms`、`MaxRetryDelay = 2000ms`。
- 监听循环拆成两层：`ListenLoopAsync`（**最外层兜底**）+ `RunListenLoopAsync`（真正的循环体）。
- 异常分级：
  - `OperationCanceledException` **且** token 已取消 → `return`（正常退出，**不写故障**）；
  - `OperationCanceledException` 但 token **未**被取消 → 写 `ListeningFault` 后 `return`（不是预期情况，不静默吞）；
  - `IOException` → **可恢复**：`consecutiveFailures++`，走退避，**不退出循环**；
  - 其他 `Exception` → **不可恢复**：写 `ListeningFault` 后 `return`（**明确记录，绝不静默吞掉，也绝不用无限重试把问题掩盖成「看起来还在跑」**）。
- 退避：`ComputeRetryDelay(n)` = `200 × 2^(n-1)`，用 `Math.Min(..., 2000ms)` **封顶**；返回值**恒 > 0**。
- `RaiseWakeRequested()` 由 `WakeRequested?.Invoke(...)` 改为**遍历 `GetInvocationList()` + 逐个 try/catch**，异常写入 `SubscriberFault` —— **一个订阅者手滑不再废掉监听能力**。
- 新增 4 个只读观测面：`IsListening` / `ListeningAttemptCount` / `ListeningFault` / `SubscriberFault`。

### 1.2 `App.xaml.cs`

**M-D（退出期间窗口保护）** —— 三处改动：

1. 新增字段 `private bool _shuttingDown;`（只在界面线程读写 ⇒ 不需要同步原语）。
2. 新增 **`public static bool ShouldIgnoreWakeRequest(bool isShuttingDown, bool isDispatcherShuttingDown) => isShuttingDown || isDispatcherShuttingDown;`**
   —— 抽成**纯函数**的唯一理由：`App` 不可实例化（一启动就碰真实数据目录），内联在 `OnWakeRequested` 里就只能靠肉眼 review。
3. `OnWakeRequested` 的 `Dispatcher.InvokeAsync` **回调内部**开头插入判据；`OnExit` **第一件事**置 `_shuttingDown = true`，随后 `_trayWindow?.Dispose();` **并新增 `_trayWindow = null;`**。

⚠️ **`TrayWindowCoordinator.cs` 本轮【未修改】**（不在施工单允许清单内）—— 因此退出保护只能落在 `App.xaml.cs`。

### 1.3 `SingleInstanceTests.cs`

新增 **8 条**定向测试（详见 §三）+ 1 个辅助方法 `WakeAsAppWould(harness, isShuttingDown)`（与 `App.OnWakeRequested` 里那一行**逐字一致**：先过判据，才去动窗口）。

---

## 二、每项修复与「是否为通过测试而造表面状态」的核查（施工单第 3、4 点）

### 2.1 四个观测面是否反映真实运行状态

| 观测面 | 实现 | 是否真实 | 依据 |
|---|---|---|---|
| `IsListening` | `Volatile.Read(ref _listenLoop) is { IsCompleted: false }` | ✅ **真实** | 直接读**真实的 `Task` 对象**的完成状态，不是布尔标志。未启动时 `_listenLoop` 为 `null` ⇒ 正确返回 false。 |
| `ListeningAttemptCount` | `Interlocked.Increment(ref _attemptCount)`，位于**循环体第一行**（在 `try` 之前） | ✅ **真实** | 计的就是**真实循环轮数**。⚠️ 但它**单独不足以证明退避** —— 紧循环也会让计数飞快增长。所以对应测试**同时断言墙钟**（`elapsed >= 400ms`），计数只是「等哪个状态」的锚点。 |
| `ListeningFault` | 在 **2 处真实路径**写入：① 非取消的 `OperationCanceledException`；② 不可恢复的 `Exception` | ✅ **真实**（写入点真实） | ⚠️ **但「被置位」这条正向路径没有自动化测试覆盖** —— 见 §五风险表 G-2。 |
| `SubscriberFault` | 在 `RaiseWakeRequested` 的**逐订阅者 catch** 里写入 | ✅ **真实** | 被 `Listening_WhenASubscriberThrows_...` **正向覆盖**（断言异常类型确为 `InvalidOperationException`）。 |

**结论：四个观测面都读/写真实状态，没有任何一个是「为了让测试通过而摆出来的常量」。** 唯一需要声明的是 `ListeningFault` 的正向路径缺少测试（原因见下）。

### 2.2 监听循环逐项核查（施工单第 4 点）

| 检查项 | 结论 | 代码位置 |
|---|---|---|
| IOException 是否有退避 | ✅ **有** | `catch (IOException) { consecutiveFailures++; }` → 落到 `Task.Delay(ComputeRetryDelay(...))` |
| 退避是否有上限 | ✅ **有**（2000ms 封顶） | `ComputeRetryDelay` 末行 `Math.Min(milliseconds, MaxRetryDelay.TotalMilliseconds)` |
| 取消是否能及时结束 | ✅ **能**（**三条**退出路径） | ① `catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }`；② `Task.Delay(..., cancellationToken)` 的 catch；③ `while (!cancellationToken.IsCancellationRequested)`。另 `WaitForConnectionAsync`/`ReadAsync` 都吃 token。 |
| 订阅者异常是否被隔离 | ✅ **是** | `RaiseWakeRequested()` 遍历 `GetInvocationList()`，**每个 handler 单独 try/catch** |
| 不可恢复异常是否有明确记录 | ✅ **有** | `catch (Exception exception) { Volatile.Write(ref _listeningFault, exception); return; }` + 外层 `ListenLoopAsync` 兜底 catch |
| 是否存在无人观察的后台异常 | ✅ **不存在** | `ListenLoopAsync` 顶层 `catch (Exception)` ⇒ `_listenLoop` 这个 `Task` **永远不会 faulted**（永远 RanToCompletion）。它从不被 await，但因为不 faulted，也就不存在「无人观察的后台异常」。 |
| 是否可能在退出后继续重试 | ✅ **不会** | `Dispose()` → `Cancel()`；此后 while 条件、`WaitForConnectionAsync`、`ReadAsync`、`Task.Delay` **四条路都会立刻退出**。⚠️ 边界：`Dispose()` 先于 `StartListening()` 时，循环起来看到 token 已取消 ⇒ 立即返回，不会空转。 |

**关于「连续异常 / 取消与异常同时发生 / 退出时仍有连接请求」三个施工单点名的情况：**

- **连续异常**：`consecutiveFailures` 递增 ⇒ 退避 200→400→800→1600→2000 封顶；**成功一轮立即清零**并 `continue`（不退避）。
- **取消与异常同时发生**：取消**优先** —— `when (cancellationToken.IsCancellationRequested)` 这个异常过滤器保证「token 已取消」时走正常退出分支，**不写 `ListeningFault`**。这正是 `Listening_AfterDispose_TheLoopEnds` 断言 `ListeningFault is null` 的依据。
- **退出时仍有连接请求**：`ReadAsync(..., cancellationToken)` 会因取消抛 `OperationCanceledException` ⇒ 走正常退出分支。客户端那边 `TrySendWake` 的 `IOException`/`TimeoutException` 一律返回 false，**绝不因此开第二个窗口**。

### 2.3 M-D 是否也挡住了「已排队」的 Dispatcher 回调（施工单第 5 点）

**✅ 挡住了。关键在于判据的位置。**

```csharp
private void OnWakeRequested(object? sender, EventArgs e)
{
    Dispatcher.InvokeAsync(() =>                       // ← 排队
    {
        if (ShouldIgnoreWakeRequest(_shuttingDown, Dispatcher.HasShutdownStarted))
        {
            return;                                     // ← 判据在【回调内部】求值
        }
        ...
    });
}
```

判据写在 `InvokeAsync` 的 **lambda 内部**，所以它在**回调真正执行的那一刻**才去读 `_shuttingDown` 与 `Dispatcher.HasShutdownStarted`。于是存在一个真实时序 ——

> 回调**已经排进队列** → 退出流程开始（`OnExit` 置 `_shuttingDown = true`） → 回调**才被执行** → 判据读到 true → **直接返回，不碰窗口**。

**如果判据写在 `InvokeAsync` 外面（入队那一刻求值）**，这段已排队的回调就会带着「当时还没在退出」的结论跑下去，把用户刚关掉的窗口弹回来，而且是在界面消息循环正在停的时候 `Show()` ⇒ 界面线程未处理异常。

新增测试 **`WakeRequest_QueuedBeforeShutdown_IsBlockedWhenItRuns`** 专门验证这条时序（见 §三 M-D-3）。

---

## 三、新增测试（8 条）与实际结果

全部位于 `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs`。**全部使用确定性同步**（`Barrier` / `TaskCompletionSource` / `ManualResetEventSlim` / `WaitUntil` 等状态），**零 `Thread.Sleep`**。

### M-B（2 条）

| # | 测试 | 断言要点 | 结果 |
|---|---|---|---|
| M-B-1 | `PipeName_DifferentSessions_ProduceDifferentNames` | 不同会话号 ⇒ 名字**必须不同**，且逐字等于 `{id}.1.SingleInstance.Wake` / `{id}.2...` | ✅ 通过 |
| M-B-2 | `PipeName_SameSession_ProducesTheSameName` | 同会话 ⇒ 名字**必须相同**；同 id 不同会话 ⇒ 必须不同；`SessionId` 正确回读 | ✅ 通过 |

> M-B-2 同时守住「客户端与服务端名字一致」：两个实例只认构造函数算出的那一个 `PipeName` 字段。

### M-C（3 条）

| # | 测试 | 断言要点 | 结果 |
|---|---|---|---|
| M-C-1 | `Listening_WhenThePipeCannotBeCreated_RetriesWithBackoff_AndThenRecovers` | 用**真实占用整条管道**造出真实 `IOException`；① `ListeningAttemptCount` 到 3；② **墙钟 ≥ 400ms**（紧循环会在几微秒内跑完）；③ `ListeningFault is null`（可恢复）；④ `IsListening` 仍为 true；⑤ **放开管道后能真正恢复并收到唤醒** | ✅ 通过 |
| M-C-2 | `Listening_WhenASubscriberThrows_KeepsListening_AndRecordsTheFault` | 第一个订阅者**每次都抛**；① `SubscriberFault` 被记录且类型正确；② **监听循环没死**（`IsListening` 仍 true、`ListeningFault is null`）；③ **后加的第二个订阅者照样收得到** | ✅ 通过 |
| M-C-3 | `Listening_AfterDispose_TheLoopEnds` | 取消后 `IsListening` 变 false；正常取消**不算故障**（`ListeningFault is null`） | ✅ 通过 |

> ⚠️ M-C-1 的「不是紧循环」**不是**靠 `ListeningAttemptCount` 单独证明的 —— 计数只用来「等哪个状态」，**退避本身由墙钟断言证明**。这正是避免「表面计数」的做法。

### M-D（3 条）

| # | 测试 | 断言要点 | 结果 |
|---|---|---|---|
| M-D-1 | `ShouldIgnoreWakeRequest_OnlyBlocksWhileShuttingDown` | 真值表 4 行；⭐ **最后一行是前置条件**：正常运行时**必须放行**（否则「退出时不唤醒」变成「永远不唤醒」，什么都没证明） | ✅ 通过 |
| M-D-2 | `WakeRequest_WhileTheApplicationIsShuttingDown_DoesNotRestoreTheWindow` | 先断前置条件「不退出时唤醒**本来会**把窗口叫回来」；再断言退出中唤醒**不恢复窗口**、也不新建/关闭窗口 | ✅ 通过 |
| M-D-3 | `WakeRequest_QueuedBeforeShutdown_IsBlockedWhenItRuns`（**本轮新增**） | ① 前置条件：不退出时**排队的**回调本来能把窗口叫回来；② 回调**先入队**、退出标记**之后**才置位；③ 用「回调确实执行过」的标记等待（**不是睡固定时长**）；④ 断言窗口**保持隐藏** | ✅ 通过 |

> M-D-3 为什么不会假通过：窗口不可见有**两种**原因（判据挡住了 / 回调压根没跑）。所以它①先证明 `ShowMainWindow()` 本来有效，②再用 `secondRan` 证明回调**确实被执行过**。
> ⚠️ 诚实声明：`App` 不可实例化，所以 M-D-3 守的是「**判据 + Dispatcher 执行时序**」这个组合，`App.OnWakeRequested` 的接线本身仍靠代码审查。

---

## 四、RED-CHECK（6 项，全部「撤掉就变红」并已恢复）

| # | 撤掉的修复 | 改动 | 预期变红 | **实测** | 恢复 |
|---|---|---|---|---|---|
| RC-1 | M-B 会话号 | `BuildPipeName` 去掉 `.sessionId` | 2 条 | ✅ **红 2**（M-B-1、M-B-2） | ✅ |
| RC-2 | M-C 退避 | `ComputeRetryDelay` → `TimeSpan.Zero` | 1 条 | ✅ **红 1**（M-C-1，墙钟断言失败） | ✅ |
| RC-3 | M-C 异常分级 | `catch (IOException)` → `return`（当成致命） | 1 条 | ✅ **红 1**（M-C-1，30s 超时——循环停在第 1 轮） | ✅ |
| RC-4 | M-C 订阅者隔离 | `RaiseWakeRequested` 退回 `WakeRequested?.Invoke` | 1 条 | ✅ **红 1**（M-C-2，15s 超时——异常杀死循环，`SubscriberFault` 永远为 null） | ✅ |
| RC-5 | M-C 取消 | `Dispose()` → 空实现 | 1 条 | ✅ **红 1**（M-C-3，20s 超时） | ✅ |
| RC-6 | M-D 退出判据 | `ShouldIgnoreWakeRequest` 去掉 `isShuttingDown` | 3 条 | ✅ **红 3**（M-D-1、M-D-2、M-D-3） | ✅ |

**恢复后核验（逐字比对，非仅靠记忆）：**

- `grep -n "REDCHECK\|TODO: restore\|TEMP-DISABLED\|TimeSpan\.Zero;"` ⇒ **0 命中**
- `BuildPipeName` ⇒ `$"{instanceId}.{sessionId}.SingleInstance.Wake"` ✅
- `ComputeRetryDelay` ⇒ `Math.Min(milliseconds, MaxRetryDelay.TotalMilliseconds)` ✅
- `catch (IOException)` ⇒ `consecutiveFailures++;` ✅
- `RaiseWakeRequested` ⇒ `GetInvocationList()` + 逐 handler catch ✅
- `Dispose()` ⇒ `_cancellation.Cancel();` ✅
- `ShouldIgnoreWakeRequest` ⇒ `isShuttingDown || isDispatcherShuttingDown;` ✅

恢复后复跑单实例定向 **19/19 全绿**。

---

## 五、验证链结果（施工单 §七 顺序）

| 步骤 | 命令 / 范围 | 结果 |
|---|---|---|
| 1. 单实例定向 | `--filter FullyQualifiedName~SingleInstanceTests` | ✅ **19/19**（11 原有 + 8 新增），3 s |
| 2. 新增 M-B/M-C/M-D 定向 | 同上（含在内） | ✅ 8/8 |
| 3. 托盘生命周期冒烟 | `~SingleInstanceTests\|~TrayLifecycleTests` | ✅ **30/30**，6 s |
| 4. Core 全量 | `WENSoundCleaner.Tests` | ✅ **680/680**，9 s（**本次首跑即全绿，无环境性失败**） |
| 5. UI 全量 | `WENSoundCleaner.UiTests` | ✅ **204/204**（196 基线 + 8 新增），1 m 3 s |
| 6. Build | `build WENSoundCleaner.slnx --no-incremental` | ✅ **0 警告 0 错误**；已确认 **5 个项目全部重新编译**（Core / Tests / Benchmarks / App / UiTests） |
| 7. 正式库只读 | `check-real-db.py`（`mode=ro`） | ✅ **完全一致**（见下） |
| 8. 回收站 dry-run | `clean-recycle-test-artifacts.py --since 2026-10-12` | ✅ 只统计，**未删任何条目**（见下） |
| 9. RED-CHECK 无残留 | `grep` | ✅ 0 命中 |

**施工单第 8 点「遇到失败必须核实实际原因，不允许直接归类为环境问题」：**
本轮 **Core 首跑即 680/680**，**没有出现任何失败**，因此不存在「需要归类」的失败。唯一在过程中出现并已定位的是**测试工程自身的编译告警**（`xUnit1031` ×2，来自新增测试里的 `.GetAwaiter().GetResult()`）—— 已把该测试改为 `async Task` + `await` **从根上消除**，不是屏蔽告警；最终 Build **0 警告**。

### 5.1 正式数据库只读核验

```
文件大小(字节) : 372097024          ← 基线 372,097,024 ✅
user_version   : 2                  ← ✅
Libraries      : 5 行               ← ✅
Files          : 537953 行          ← ✅
Operations     : 142 行             ← ✅
索引数量       : 7                  ← ✅（名字与基线逐一致）
sqlite_stat1   : True               ← ✅
用户表         : Files / Libraries / Operations  ← ✅ 仅 3 张
Files.Bitrate / Operations.FileCount : 有 / 有    ← ✅
```

**⇒ 与基线【完全一致】，正式库未发生任何变化。**

### 5.2 回收站影响（只读 dry-run，未删任何条目）

- 时间窗 2026-10-12 之后：**命中本项目测试临时产物 7 条**（全部在 `E:\Temp\WENSoundCleanerTests` 下：`WENSoundCleaner-stage7/8-*.wav` ×5 + `test.db-journal` ×2）。
- **未命中而跳过（用户文件等）43 条** —— 一条都没碰。
- ⭐ **`E:\Temp\WENSoundCleanerUiTests` = 0 条** ⇒ **本轮新增的 8 条 UI 测试不往回收站倒任何东西**。
- ⚠️ 与上轮（295 条）相比大幅下降，原因是本轮主要跑定向过滤，未做大规模全量重跑。

---

## 六、M-A 技术核实（按施工单要求：**只核实，不实施**）

原审计建议「方案 2（显式 `PipeSecurity`）可能需新增 NuGet 包，与项目『依赖只有 Microsoft.Data.Sqlite』冲突，故应选方案 1（用户名比对）」。**本轮核实发现该前提不成立：**

```
C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.12\System.IO.Pipes.AccessControl.dll   ← 在【运行时共享框架】里
C:\Program Files\dotnet\packs\Microsoft.NETCore.App.Ref\10.0.12\ref\net10.0\System.IO.Pipes.AccessControl.dll  ← 也在 ref pack 里
~/.nuget/packages/ 下【没有】任何 pipes 相关包
```

**⇒ `PipeSecurity` / `PipeAccessRule` 在 .NET 10 上是【框架自带】，使用它【不需要新增任何 NuGet 依赖】。**

这直接改变了方案取舍：

| 方案 | 机制 | 强制点 | 新增依赖 | 评价 |
|---|---|---|---|---|
| 1. `GetImpersonationUserName()` 比对 `Environment.UserName` | **应用层**自己查、自己比 | 连接**建立之后** | 无 | 可用，但属「自己实现的检查」；用户名可被同名域/本地账号混淆，且漏判即失效 |
| 2. 显式 `PipeSecurity`（**推荐**） | **操作系统内核**在 `Connect` 时强制 | 连接**建立之前** | **无**（.NET 10 自带） | ⭐ 更优：拒绝发生在 `CreateNamedPipe` 的 DACL 上，应用代码根本拿不到连接；无需自己写判断逻辑 |

**⇒ M-A 的最小修复应改为方案 2**（显式 `PipeSecurity`，只授权当前用户 SID），且**零新增依赖**、不违反项目依赖约束。

⚠️ 按施工单要求，**本轮未实施 M-A**，也未改动任何访问控制代码。

---

## 七、未解决风险（按严重程度排序）

| 级别 | 编号 | 风险 | 现状 |
|---|---|---|---|
| 🔴 P1 | **R-1** | **命名管道无访问控制、无身份验证**（`NamedPipeServerStream` 未传 `PipeSecurity`；全仓 `grep PipeSecurity` 0 命中）。且**命名管道是机器级对象 —— `Local\` 前缀对管道无效** ⇒ 本机任意用户/进程可连上并触发唤醒（最坏是抢焦点，**不涉及数据/文件**）。 | **未修复**（施工单明确要求本轮只核实 M-A）。方案已明确为「显式 `PipeSecurity`，零新增依赖」，见 §六。 |
| 🟡 P3 | **R-2** | **`ListeningFault` 的「被置位」路径无正向测试覆盖**。原因：无法在不引入人工注入点的前提下确定性触发「不可恢复异常」（已实测：非法管道名/超长管道名在构造时**都不抛**，见 §八）。 | 代码路径真实（2 处写入），但只有「为 null」被断言。**已如实声明，未用假测试掩盖。** |
| 🟡 P3 | **R-3** | `App.OnWakeRequested` 的 `Dispatcher` 切线程、`_wakePending` 补一次、`OnExit` 接线本身 **无自动化覆盖**（`App` 不可实例化，一启动就碰真实数据目录）。M-D-3 已把「判据 + Dispatcher 时序」覆盖到，但接线仍靠代码审查。 | 结构性限制，非本次引入。 |
| ⚪ P4 | **R-4** | 唤醒失败时第二个实例**静默退出**（用户无任何反馈）。 | 按施工单「不改变第二实例唤醒失败后退出的原则」，**刻意保留**。 |
| ⚪ P4 | **R-5** | 跨**会话**多实例仍无保护（`Local\` 只覆盖同一会话；数据目录是机器级）。M-B 只是让**唤醒**不再跨会话串，**锁**本身仍不跨会话。 | 已知设计边界，需求即「同一会话单实例」。 |

> 上轮审计的 P2（管道名不带会话号导致跨会话紧循环空转）与 P3-A（订阅者异常杀死监听循环）**已由本轮 M-B / M-C 修复**，不再列入。

---

## 八、是否满足任务 A 最终封版条件

| 条件 | 结果 |
|---|---|
| M-B：管道名含 Windows 会话号，同会话同名、异会话异名，客户端服务端一致 | ✅ 满足（测试 M-B-1 / M-B-2） |
| M-B：Mutex 保持 `Local\`，未改 `Global\` | ✅ 满足（`BuildMutexName` 未动） |
| M-C：IOException 有退避、有上限、取消及时、订阅者隔离、不可恢复有记录、无未观察后台异常、退出后不再重试 | ✅ 全部满足（§2.2 逐项） |
| M-D：Shutdown 后**含已排队回调**均不恢复窗口；不影响托盘点击/最小化恢复；不新建窗口 | ✅ 满足（M-D-1/2/3） |
| 未修改 `Core` / `OperationGate` / `FileMoveWorkflow` / 数据库 Schema / 正式音效库 | ✅ 满足（本轮仅动 App 外壳层 2 个文件 + 1 个测试文件） |
| 未新增 NuGet 依赖 | ✅ 满足（两个 `.csproj` 与 `NuGet.config` 均未动） |
| 未改变单实例架构 / 托盘隐藏行为 / 「唤醒失败即退出」原则 | ✅ 满足 |
| 测试全绿、Build 0 警告 0 错误、正式库完全一致、无 RED-CHECK 残留 | ✅ 满足 |
| 每项修复都有对应测试，且撤掉修复后测试确实变红 | ✅ 满足（6 项 RED-CHECK 全部实测变红） |

**结论：任务 A-R1 满足最终封版条件。**

> ⚠️ 唯一遗留的**已知安全缺口**是 **R-1（P1：管道无访问控制）**。它**不阻塞**本轮封版（施工单明确把 M-A 限定为「只核实、不实施」），且其修复方案已在 §六 落实为「显式 `PipeSecurity`，零新增依赖」。**建议下一步单独排期实施 M-A**，并连同「能变红的测试」一起做。

---

## 九、过程记录（供复核）

- **探针实验**：为确认能否确定性触发「不可恢复异常」，临时建了一个探针测试文件，实测「管道名含反斜杠」「管道名超长（400 字符）」在**构造时都不抛异常**。据此**放弃**为 `ListeningFault` 造人工注入点，改为如实声明缺口（R-2）。探针文件已用 `os.O_TEMPORARY` **永久删除**（未进回收站）。
- **告警处理**：新增测试初版用 `.GetAwaiter().GetResult()` 触发 `xUnit1031` ×2。已改为 `async Task` + `await` **从根上消除**，未使用任何 `#pragma` 或放宽。

---

**本轮操作声明**

- 本轮**修改**的文件仅 3 个：`NamedPipeSingleInstanceWakeChannel.cs`、`App.xaml.cs`、`SingleInstanceTests.cs`（均在施工单允许范围内）。
- **未修改** `Core`、`OperationGate`、`FileMoveWorkflow`、数据库 Schema、正式数据库、正式音效库；**未新增 NuGet 依赖**。
- 未清空或触碰回收站原有内容（仅只读 dry-run 统计）。
- **未自动进入下一阶段。**
