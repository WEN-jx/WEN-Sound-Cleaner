# WEN Sound Cleaner · 任务 A（单实例限制）最终只读封版审计

> **审计性质**：只读。本轮**未修改任何源代码 / 测试代码 / 配置文件**，未写数据库，未操作正式音效库文件。
> **审计依据**：以**当前工作区实际代码**为准（不依赖上一轮施工报告）。
> **审计时间**：2026-10-12
> **审计对象**：独立任务 A —— 同一 Windows 用户会话内的单实例限制。

---

## 一、最终结论

**有条件通过（Conditional Pass）—— 不阻塞 Step 3 封版，但必须留档 4 项缺口。**

| 维度 | 结论 |
|---|---|
| 核心不变量是否成立 | ✅ 成立，且是**结构性**保证（不靠判断，靠调用点唯一） |
| 是否只改 App 外壳层 | ✅ 是（`find -newermt` 只 7 个文件） |
| 是否满足 Step 3 封版条件 | ✅ 满足（前提：接受「单机单用户会话」的使用前提） |
| 是否存在必须立刻修的缺陷 | ❌ 没有「必须立刻修」的缺陷 |
| 是否存在必须留档的缺口 | ✅ 有 4 项（P1 安全 / P2 跨会话 / P3 健壮性 ×2） |

**核心理由**

1. 任务 A 真正要防的事故是「第二个进程也把服务建起来、也去开同一个数据库」。代码把这件事**钉死在唯一一处**：`SingleInstanceSession.Start` 的 `TryAcquire` 失败分支**没有任何路径**能调到 `startPrimary()`（`SingleInstanceSession.cs:113-119`），而 `App.OnStartup` 拿到非 `Primary` 立刻 `Shutdown(0)`（`App.xaml.cs:79-89`），**发生在 `StartApplication()` 之前**。这是结构性的，不是靠 `if` 兜的。
2. 「点 × 隐藏到托盘时仍持锁」同样是结构性的：`Dispose()` 的唯一调用链是 `SingleInstanceGuard.Dispose` ← `SingleInstanceSession.Dispose` ← `App.OnExit`；而点 × 走的是 `MainWindow.OnWindowClosing` 的 `e.Cancel = true; Hide()`（`MainWindow.xaml.cs:326-333`），**根本不经过 `OnExit`**。
3. 命名 Mutex 的释放语义（只关句柄、不调 `ReleaseMutex`）是**正确的**，而且比调 `ReleaseMutex` 更稳（见 §三 ④）。
4. 缺口**全部集中在唤醒通道（命名管道）**，且**不触及数据、文件、数据库**；最坏影响是「窗口被弹到前台 / 抢焦点」。

---

## 二、实际代码文件清单

### 新增（产品代码，4 个，全部在 `src/WENSoundCleaner.App/Services/`）

| 文件 | 大小 | mtime | 职责 |
|---|---|---|---|
| `SingleInstanceGuard.cs` | 7,967 B | 10-12 00:13 | 命名 Mutex 的取得 / 持有 / 释放 |
| `ISingleInstanceWakeChannel.cs` | — | 10-12 00:06 | 唤醒通道抽象（3 成员 + `IDisposable`） |
| `NamedPipeSingleInstanceWakeChannel.cs` | — | 10-12 00:07 | 命名管道实现（监听循环 + 单字节发送） |
| `SingleInstanceSession.cs` | — | 10-12 00:12 | 装配 + 启动决策 `Start(startPrimary)` |

### 修改（产品代码，2 个）

| 文件 | 大小 | mtime | 改了什么 |
|---|---|---|---|
| `src/WENSoundCleaner.App/App.xaml.cs` | 15,917 B | 10-12 00:07 | 加 `_singleInstance` / `_wakePending` 字段；`OnStartup` 首件事改为 `ClaimSingleInstance()`；新增 `ClaimSingleInstance` / `OnWakeRequested`；`StartApplication` 末尾补 `_wakePending` 分支；`OnExit` 末尾加 `_singleInstance?.Dispose()` |
| `src/WENSoundCleaner.App/Services/TrayWindowCoordinator.cs` | 7,107 B | 10-12 00:13 | `OnShowRequested` 的窗口恢复逻辑抽成 **public** `ShowMainWindow()`（托盘点击与唤醒请求共用同一段代码） |

### 新增（测试，1 个）

| 文件 | mtime | 内容 |
|---|---|---|
| `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs` | 10-12 00:11 | 11 条测试 + 3 个测试替身 + 3 个辅助方法 |

### 明确**未**改动（mtime 证据）

```
src/WENSoundCleaner.Core/Jobs/OperationGate.cs        2026-10-11 23:13   ← 早于任务 A
src/WENSoundCleaner.Core/Workflows/FileMoveWorkflow.cs 2026-10-11 23:08   ← 早于任务 A
src/WENSoundCleaner.App/App.xaml                       未出现在变更列表
src/WENSoundCleaner.App/MainWindow.xaml(.cs)           未出现在变更列表
src/WENSoundCleaner.App/EmptyFolderView.xaml.cs        未出现在变更列表
两个 .csproj                                           未出现在变更列表
```

**判定命令与结果**：

```bash
find src tests tools -type f -newermt "2026-10-12 00:00" -not -path "*/obj/*" -not -path "*/bin/*"
# ⇒ 恰好 7 个文件，全部在 App/ 与 UiTests/ 下；无遗漏、无 .csproj / NuGet 变化
```

**依赖面**：`System.IO.Pipes` 在 BCL 内，**未新增任何 NuGet 包**（`WENSoundCleaner.App.csproj` 仍只有 `WENSoundCleaner.Core` 一个 `ProjectReference`，依赖仍只有 `Microsoft.Data.Sqlite`）。

**RED-CHECK 残留检查**：

```bash
grep -rn "REDCHECK|TODO: restore|_ = mutex|TEMP-DISABLED" --include=*.cs .
# ⇒ 0 命中（施工期的 5 项 RED-CHECK 已全部恢复干净）
```

---

## 三、Mutex 生命周期审计（8 问逐条）

### ① 首实例在哪个线程取得 Mutex？

**WPF 主 UI 线程（STA）。**

调用链：`App.OnStartup`（UI 线程）→ `ClaimSingleInstance()`（`App.xaml.cs:123`）→ `_singleInstance.Start(...)`（`:131`）→ `SingleInstanceSession.Start`（`SingleInstanceSession.cs:100`）→ `_guard.TryAcquire()`（`:113`）→ `mutex.WaitOne(0)`（`SingleInstanceGuard.cs:130`）。

`OnStartup` 由 WPF 在 UI 线程上调用，因此**取得锁的线程 = UI 线程**。

### ② 是否整个应用生命周期持续有效？

**是。**

- 持有者：`App._singleInstance`（字段，`App.xaml.cs:52`）→ `SingleInstanceSession._guard`（`readonly`）→ `SingleInstanceGuard._mutex`。
- 「持有」的判据是 `_mutex is not null`（`SingleInstanceGuard.cs:80-89` 的 `IsHeld`）。
- `TryAcquire()` 重复调用时 `if (_mutex is not null) return true;`（`:119-122`）⇒ **不会重复创建句柄**，也不会误判。
- 从取得那一刻到 `App.OnExit` 之间，**没有任何代码把 `_mutex` 置回 null**（唯一置 null 的地方是 `Dispose`，见 ⑦）。

### ③ `OnExit` 是否在取得 Mutex 的同一线程执行？

**是**（两者都是 UI 线程）。**但这条对本实现其实无关紧要** —— 因为 `Dispose()` 不调用 `ReleaseMutex`（见 ④）。这一点值得强调：实现**刻意**不依赖线程亲和性，因此即使将来 `OnExit` 的线程模型变化，也不会因此出问题。

### ④ `Dispose()` 只关句柄、不调 `ReleaseMutex` 是否安全？

**安全，而且是比调用 `ReleaseMutex` 更稳的选择。**

**Windows Mutex 所有权语义**：

- 所有权**绑定线程**。`ReleaseMutex()` 必须由取得它的那个线程调用；换线程调用抛 `ApplicationException`。
- 命名 Mutex 是一个**内核对象**，由 `Local\<name>` 名字空间索引；对象在**最后一个句柄被关闭**时销毁。
- 内核对象被销毁后，**下一次 `new Mutex(initiallyOwned: false, name)` 会创建一个全新的、未被任何人持有的对象** ⇒ `WaitOne(0)` 立即成功。

**为什么关句柄就够了**：

- 本进程是**唯一持有者**（`SingleInstanceGuard` 是 `sealed`，`App` 只 `new` 一次；测试里每个测试用唯一实例标识）。
- 因此「关句柄」⇒ 引用计数归零 ⇒ 对象销毁 ⇒ 锁消失。**对外可见效果与 `ReleaseMutex` 完全一致**。
- 反之，调 `ReleaseMutex` 会把「释放动作」和「调用线程」绑定起来，而退出路径上的收摊动作（摘托盘、停后台任务、`Shutdown()`）**不保证**跑在当初取锁的线程上 —— 那会埋一个「关软件时偶尔报错」的坑。代码注释（`SingleInstanceGuard.cs:153-167`）已把这个理由写清楚。

**唯一的理论差异**：`ReleaseMutex` 会立刻清掉「已弃置（abandoned）」标志并让其他 `WaitOne` 成功；关句柄在无其他句柄时直接销毁对象。**两者对外等价**（下一个进程看到的都是「一把可用的新锁」）。

### ⑤ 启动异常 / 初始化失败 / 窗口创建失败能否正确清理？

逐种情况：

| 情况 | 代码路径 | 清理结果 |
|---|---|---|
| `TryAcquire` 成功，但 `StartApplication()` 抛（数据库打不开等） | `IsPrimary = true` 与 `StartListening()` 已在抛之前完成；异常冒泡到 `OnStartup` 的 `catch`（`App.xaml.cs:93-105`）→ `MessageBox` + `Shutdown(1)` → `OnExit` → `_singleInstance?.Dispose()`（字段**已赋值**，非 null） | ✅ 锁释放 + 监听取消 |
| `ClaimSingleInstance()` 在 `CreateDefault()` 之后、`Start()` 之前抛（如 `new Mutex` 抛 `UnauthorizedAccessException`） | `_singleInstance` **已赋值** ⇒ `OnExit` 仍会 `Dispose()`；此时 `Guard._mutex == null` ⇒ `Dispose` 是 no-op；`_channel.Dispose()` 只 `Cancel()` 一个从未启动的 CTS | ✅ 无泄漏 |
| `CreateDefault()` 自身抛 | `_singleInstance` 为 null ⇒ `OnExit` 的 `?.` 跳过 | ✅ 构造失败未产生句柄 |
| `TrayIconService()` 构造抛 | `_exit` 仍为 null；`OnExit` → `ExitApplication()` → `_exit is null` → `Shutdown()`（兜底分支，`App.xaml.cs:349-358`） | ✅ 幂等 |
| `MainWindow` 构造抛 | 同上一行 | ✅ |

**唯一瑕疵（不影响结论）**：`OnStartup` 的 `catch` 里弹 `MessageBox` 时窗口尚未创建 ⇒ 弹的是**无 Owner 的模态框**。行为可接受（用户能看到原因），只是位置在屏幕中央而非窗口上方。

### ⑥ 进程崩溃或被强制结束，Windows 能否自动清理句柄并允许下次启动？

**能，且不需要任何代码配合。**

Windows 在进程终止时（无论何种原因）会关闭该进程打开的**全部句柄**，包括 Mutex。引用计数归零 ⇒ 内核对象销毁（或若仍有其他句柄，则被标记为 abandoned）。下一次启动 `WaitOne(0)` 正常成功。

这正是选命名 Mutex 而非文件锁的理由（`SingleInstanceGuard.cs:28-32` 注释）：**文件锁在崩溃后可能留下残锁，命名内核对象不会。**

### ⑦ 是否存在对象提前释放、重复释放、句柄泄漏或锁提前失效？

| 风险 | 结论 | 证据 |
|---|---|---|
| **重复释放** | ✅ 安全（幂等） | `Dispose` 用 `lock (_sync)` 取出 `_mutex` 并置 null（`SingleInstanceGuard.cs:171-179`）⇒ 第二次是 no-op |
| **提前释放** | ✅ 不会 | `Dispose()` 唯一调用点是 `SingleInstanceSession.Dispose()`（`:168`），而它的唯一调用点是 `App.OnExit`（`App.xaml.cs:376`）。点 × 隐藏走 `MainWindow.OnWindowClosing` 的 `e.Cancel = true; Hide()`，**不经过 `OnExit`** ⇒「隐藏仍持锁」**结构性成立** |
| **句柄泄漏（失败尝试）** | ✅ 已处理 | `if (!acquired) { mutex.Dispose(); return false; }`（`:138-142`）—— **未取得时立刻关句柄**。这一条很重要：否则失败的 `new Mutex` 会让名字在本进程继续存在，干扰后续判断 |
| **锁提前失效** | ✅ 不会 | 从 `TryAcquire` 到 `OnExit` 之间无任何代码置 `_mutex = null` |
| **`IsHeld` 竞争** | ✅ 安全 | 读写都在 `lock (_sync)` 内（`:84-88` / `:173-177`） |

### ⑧ `AbandonedMutexException` 处理是否正确？

**正确。**

```csharp
try { acquired = mutex.WaitOne(0); }
catch (AbandonedMutexException) { acquired = true; }   // SingleInstanceGuard.cs:132-136
```

**语义**：Windows 在持有线程未调用 `ReleaseMutex` 就终止时，把该互斥体标记为 abandoned。此时 `WaitOne` **抛 `AbandonedMutexException`，并且已经把所有权交给了调用者**。因此「当成拿到了」是**唯一正确的处理** —— 否则一次崩溃之后程序将**永远起不来**，且用户完全看不懂原因。

**五种退出形态对照表**：

| 形态 | 谁释放锁 | 下次能否启动 |
|---|---|---|
| 正常退出（托盘「退出软件」） | `OnExit` → `Dispose()` 关句柄 | ✅ 能 |
| 初始化失败（`Shutdown(1)`） | `OnExit` → `Dispose()` 关句柄 | ✅ 能 |
| 未捕获异常致进程终止 | Windows 关闭全部句柄 | ✅ 能（走 abandoned 分支） |
| 崩溃（用户态 / 内核态 BugCheck） | Windows 关闭全部句柄 | ✅ 能（走 abandoned 分支） |
| 任务管理器强杀 | Windows 关闭全部句柄 | ✅ 能（走 abandoned 分支） |

**遗留（信息损失，非缺陷）**：`AbandonedMutexException` 与「正常拿到」在返回值上**无法区分**，因此无法在日志/提示里报告「上次是异常退出」。当前项目也没有日志设施，故不构成回归。

---

## 四、命名管道安全与可靠性审计（9 问）—— 明确未实现的保护

### ① 管道名称是否固定且与实例标识对应？

**是。** `BuildPipeName(instanceId) => $"{instanceId}.SingleInstance.Wake"`（`NamedPipeSingleInstanceWakeChannel.cs:72-73`）。
生产环境 `instanceId = SingleInstanceGuard.DefaultInstanceId = AppInfo.Name = "WEN Sound Cleaner"`（`AppInfo.cs:9`）⇒ 实际管道名 **`WEN Sound Cleaner.SingleInstance.Wake`**。

**固定、可预测**（不含随机成分）。这对「第二个实例能找到首实例」是必要的，但也意味着**任何进程都能猜到它**。

### ② 是否限制当前 Windows 用户访问？

> ## ❌ **没有。**

```csharp
server = new NamedPipeServerStream(
    _pipeName,
    PipeDirection.In,
    maxNumberOfServerInstances: 1,
    PipeTransmissionMode.Byte,
    PipeOptions.Asynchronous);          // ← NamedPipeSingleInstanceWakeChannel.cs:96-101
```

**未传 `PipeSecurity`**，也未传 `HandleInheritability` 或任何 ACL 参数。

**全仓验证**：

```bash
grep -rn "PipeSecurity|PipeAccessRule" src/ tests/ tools/
# ⇒ 0 命中
```

⇒ **当前实现没有任何访问控制。**

### ③ 是否可能被其他用户或本机进程随意连接？

> ## ✅ **可能。**

两条独立的原因，任一条都足以成立：

1. **默认 DACL 过于宽松**：`NamedPipeServerStream` 在不传 `PipeSecurity` 时由 .NET 生成默认安全描述符，其中包含 **`Everyone`（读写）** 与 **`ANONYMOUS LOGON`**。也就是说**匿名连接也是允许的**。
2. **命名管道是机器级对象**：管道路径是 `\\.\pipe\<name>`，**没有会话隔离**。⚠️ 关键澄清：**`Local\` 前缀只对 Mutex / Event / Semaphore 等内核对象生效，对命名管道无效**。

⇒ 同一台机器上**任何登录会话、任何进程（含低权限进程）**都能连上这个管道。

⚠️ **这造成 Mutex 与管道的作用域不一致**：Mutex 有会话隔离（`Local\`），管道没有。这正是 §四 ⑤ / §七 P2 的根因。

### ④ 是否验证客户端身份或权限？

> ## ❌ **没有。**

服务端只做两件事（`:103-109`）：

```csharp
await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
var buffer = new byte[1];
await server.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
WakeRequested?.Invoke(this, EventArgs.Empty);
```

**不检查** `GetImpersonationUserName()`、**不校验** 客户端 PID、**不校验** 任何凭据或共享密钥。**「能连上」就等价于「有权让首实例把窗口弹到前台」。**

### ⑤ 首实例管道监听尚未就绪、第二实例连接失败时如何处理？

`client.Connect((int)ConnectTimeout.TotalMilliseconds)`，`ConnectTimeout = 3s`（`:47`、`:138`）。

- 服务端尚未出现时，`Connect` **阻塞等待** —— 这正是「通信服务尚未就绪」的兜底（`:42-45`、`:136-137` 注释）。
- 超时 ⇒ `TimeoutException` ⇒ `return false`（`:145-149`）。
- 对端收摊 / 管道断开 ⇒ `IOException` ⇒ `return false`（`:150-154`）。
- 权限问题 ⇒ `UnauthorizedAccessException` ⇒ `return false`（`:155-160`）。

**三种失败都统一返回 false**，调用方据此知道「没送到」。✔

### ⑥ 3 秒超时后是否可靠退出、不启动第二个窗口？

> ## ✅ **是（硬约束，且有测试）。**

`SingleInstanceSession.Start` 的抢锁失败分支（`SingleInstanceSession.cs:113-119`）：

```csharp
if (!_guard.TryAcquire())
{
    LastWakeDelivered = RequestWake();          // 只做这一件事
    return SingleInstanceStartOutcome.Secondary; // ← 没有任何路径调 startPrimary()
}
```

`App.OnStartup`（`App.xaml.cs:79-89`）：

```csharp
if (!ClaimSingleInstance())
{
    Shutdown(0);      // ← 在 StartApplication() 之前
    return;
}
```

⇒ 第二实例**绝不**建 `AppServices`、**绝不**碰数据库、**绝不**开窗口。测试 #10 直接断言 `windowCount == 0`。

### ⑦ 监听循环是否正确处理取消、关闭、异常和应用退出？

循环结构（`:88-124`）：

```csharp
while (!cancellationToken.IsCancellationRequested)
{
    NamedPipeServerStream? server = null;
    try
    {
        server = new NamedPipeServerStream(...);
        await server.WaitForConnectionAsync(cancellationToken)...;
        await server.ReadAsync(buffer, cancellationToken)...;
        WakeRequested?.Invoke(this, EventArgs.Empty);
    }
    catch (OperationCanceledException) { return; }   // 取消 ⇒ 退出循环
    catch (IOException) { }                          // 客户端连上又断 ⇒ 继续
    finally { server?.Dispose(); }                   // 每轮释放，无句柄泄漏
}
```

- **取消**：`Dispose()` = `_cancellation.Cancel()`（`:171`）⇒ `WaitForConnectionAsync` 抛 `OperationCanceledException` ⇒ `return`。✔
- **每轮释放**：`finally { server?.Dispose(); }` ⇒ 不会堆积句柄。✔
- **不 Dispose `_cancellation`**：**有意为之**，理由在 `:163-170` 注释（避免 token 在 `WaitForConnectionAsync` 上被释放造成收摊竞态）。可接受 —— 该对象随进程消失。
- **不等待 `_listenLoop` 结束**：`Dispose()` 立即返回。可接受（进程即将退出）。

⚠️ **但异常处理不完整**：见 ⑧。

### ⑧ 是否可能出现后台监听任务无法结束、异常未观察或资源泄漏？

| 子问题 | 结论 |
|---|---|
| 任务无法结束 | ❌ 不会。`Cancel()` ⇒ `OperationCanceledException` ⇒ `return` |
| **异常未观察** | ⚠️ **是（真实缺口）**。`_listenLoop` 被赋值（`:85`）但**从不 `await`、不读 `.Exception`、不挂 continuation**。而 `WakeRequested?.Invoke(...)`（`:109`）**在 `try` 块内**，catch 只覆盖 `OperationCanceledException` 与 `IOException` ⇒ **订阅者抛出的任何其他异常（`InvalidOperationException` / `ObjectDisposedException` / `TaskCanceledException` 等）会逃出 `while` 循环** ⇒ **监听任务永久死亡**（首实例从此再也收不到唤醒），并以**未观察任务异常**形式被静默吞掉 |
| **无退避重试** | ⚠️ **是（真实缺口）**。若 `new NamedPipeServerStream(...)` 因「同名管道实例已满」抛 `IOException`，会被 `catch (IOException) { }` 吞掉并**立刻重试** ⇒ 可能形成 **100% CPU 紧循环**。触发条件见 ⑤（跨会话共存） |
| 资源泄漏 | ✅ 无。`server` 每轮 `finally` 释放；`_cancellation` 随进程消失（有意） |

### ⑨ 是否存在恶意或无关进程反复发送消息导致窗口被频繁唤醒？

> ## ✅ **可能。**

- 协议是「**连上即请求，内容不重要**」（`:28-32` 注释）⇒ 攻击者只需 `Connect` + `WriteByte(1)`。
- **无速率限制、无来源校验、无去重**。
- 后果：首实例窗口被反复 `Show()` + `Activate()`（`TrayWindowCoordinator.ShowMainWindow`，`TrayWindowCoordinator.cs:97-107`）⇒ **焦点抢夺 / 轻微骚扰**。

**影响边界（必须说清楚）**：这条通道**不承载任何数据**，不涉及数据库、不涉及文件、不涉及用户数据。最坏情况是「窗口被弹出来」。

### ⭐ 本节结论（按要求，不自行假设安全）

> **当前实现没有任何身份验证，也没有任何访问控制。**
> 命名管道对**本机所有用户、所有进程（含低权限与匿名连接）**开放；「能连上」就等于「有权让首实例把窗口弹到前台」。
> 这是一个**真实存在的、被明确记录的**缺口，**不能视为已缓解**。缓解需要引入 `PipeSecurity` 或客户端身份校验（见 §九 M-A）。
>
> 同时必须指出：**该缺口与 Step 3 的功能范围无关**（Step 3 是文件移动），且**不构成提权面**（不涉及任何数据/文件/数据库写入）。

---

## 五、启动 / 唤醒 / 托盘 / 退出生命周期图

```
[启动]  Process start
  └─ App.OnStartup                                    (UI 线程, App.xaml.cs:73)
       └─ ClaimSingleInstance()                       (:123)
            ├─ new SingleInstanceSession(guard, pipeChannel)     ← 唯一一次装配
            ├─ _singleInstance.WakeRequested += OnWakeRequested  ← 先订阅 (:129)
            └─ Start(StartApplication)                           (:131)
                 ├─ guard.TryAcquire()                           (:113)
                 │    ├─ true → IsPrimary = true                 (:123)
                 │    │         _channel.WakeRequested += 内部转发 (:128)  ← 先订阅
                 │    │         _channel.StartListening()         (:129)   ← 再监听
                 │    │         StartApplication():               (App.xaml.cs:155)
                 │    │            AppServices.CreateDefault()    ← 【唯一碰数据库的地方】
                 │    │            new MainWindow(vm)
                 │    │            new TrayIconService(); tray.Show()
                 │    │            _window.HideOnClose = _tray.IsVisible
                 │    │            new ApplicationExitCoordinator / TrayWindowCoordinator
                 │    │            _window.Show()                 (:189)
                 │    │            if (_wakePending) { …; ShowMainWindow(); }  (:193-197) ← 补一次
                 │    │            PromptForUnfinishedTask()      (:201)
                 │    └─ false → LastWakeDelivered = RequestWake()
                 │                return Secondary                 (:117-119)
                 └─ (Secondary) → App: Shutdown(0)                 (:87)  ← 未建服务/未碰库/未开窗
       └─ catch (Exception) → MessageBox + Shutdown(1)              (:93-105)

[唤醒]  第二个进程 ──pipe(1 byte)──▶ 首实例监听线程 (:109)
                                     └─ WakeRequested → App.OnWakeRequested (:139)
                                          └─ Dispatcher.InvokeAsync          ← 切回 UI 线程
                                               ├─ _trayWindow == null → _wakePending = true  (:143-149)
                                               └─ _trayWindow.ShowMainWindow()                (:151)

[托盘]
  点 × → MainWindow.OnWindowClosing  (MainWindow.xaml.cs:312)
        ├─ HideOnClose == true  → e.Cancel = true; CloseToTrayRequested; Hide()   ← 不走 OnExit ⇒ 锁保留
        └─ HideOnClose == false → _viewModel.Dispose(); 窗口真关 → Closed → ExitApplication()
  托盘双击 / 「显示主界面」 → TrayWindowCoordinator.ShowMainWindow()   ← 与唤醒【同一段代码】
  托盘「隐藏主界面」        → Hide()
  托盘「退出软件」          → ExitRequested → _exit.Exit()            ← 唯一真正退出路径

[退出]
  ExitApplication() → ApplicationExitCoordinator.Exit()  (幂等, _exited)
        1) tray.Dispose()                ← 先摘托盘（避免幽灵图标）
        2) viewModel.Dispose()           ← 取消后台任务（快照已落盘）
        3) Shutdown()
  → App.OnExit                                        (UI 线程, App.xaml.cs:360)
        _trayWindow?.Dispose()      ← 解订阅（不清引用）
        ExitApplication()           ← 幂等，第二次 no-op
        _singleInstance?.Dispose()  ← 取消监听 + 关 Mutex 句柄（【唯一】释放点，且放最后）
        base.OnExit()
```

**三种窗口状态共用同一条恢复路径**（`TrayWindowCoordinator.ShowMainWindow()`，`:97-107`）：

| 当前状态 | `Show()` | 还原最小化 | `Activate()` |
|---|---|---|---|
| 正常可见 | 幂等 | — | 抢前台 |
| 最小化 | — | `WindowState = Normal` | 抢前台 |
| 隐藏到托盘 | 重新显示 | — | 抢前台 |

**全仓无任何 `new MainWindow` 出现在唤醒路径上**（唯一一处是 `App.StartApplication`，`App.xaml.cs:160`）。

---

## 六、11 条测试的覆盖情况

| # | 测试 | 守的行为 | 前置条件断言 | 评价 |
|---|---|---|---|---|
| 1 | `FirstLaunch_AcquiresTheLock_AndStartsThePrimaryApplication` | Primary + `IsHeld` + `startCount==1` + `ListeningStarted` + 名字带 `Local\` 前缀 | — | ✅ 到位。⚠️ 但 `ListeningStarted` **只能证明「调用了 StartListening」**，**不能证明「先订阅后监听」的顺序**（假通道无在途请求） |
| 2 | `SecondLaunch_CannotAcquireTheLock` | 已有实例持锁时第二次拿不到 | `RunningInstanceStub` 内部 `acquired.Wait()` 保证「真的持有了」才返回 | ✅ **非恒真** |
| 3 | `HidingToTheTray_KeepsTheLock` | 点 × ⇒ 隐藏、`ClosedCount==0`、`IsHeld` 仍 true、另一线程仍抢不到 | `Assert.False(Window.IsVisible)` + `ClosedCount==0` | ✅ 覆盖了最易写错的规则 |
| 4 | `SecondLaunch_WakesTheRunningInstance_ThroughTheRealNamedPipe` | **真命名管道端到端**：secondary 换线程 `Start` ⇒ `LastWakeDelivered` + 首实例真的收到 | `await woken.Task.WaitAsync(15s)`（**等状态不等时长**） | ✅ **全链路唯一端到端覆盖** |
| 5 | `WakeRequest_RestoresAMinimizedWindow` | 最小化 ⇒ `ShowMainWindow()` ⇒ 回 `Normal` 且可见 | ⭐ **先断言「确实已最小化」**（`Assert.Equal(Minimized, ...)`） | ✅ **非恒真**（若不断前置，窗口本来正常时也会通过） |
| 6 | `WakeRequest_BringsBackAWindowThatIsHiddenToTheTray` | 隐藏 ⇒ `RaiseWakeRequested()` ⇒ 可见、`ClosedCount==0` | `Assert.False(Window.IsVisible)` | ⚠️ **把 App 的接线在测试里重写了一遍** ⇒ 未覆盖 `App.OnWakeRequested` 的 `Dispatcher` 切线程与 `_wakePending` 分支 |
| 7 | `AfterARealExit_TheLockIsReleased` | `Dispose()` ⇒ `IsHeld==false` ⇒ 另一线程**能**抢到；重复 `Dispose` 幂等 | ⭐ 先断言「跑着时别的线程抢不到」 | ✅ **非恒真**（两道方向都断了） |
| 8 | `AfterACrash_TheLockCanBeAcquiredAgain` | abandoned ⇒ `TryAcquire()` 必须 true | ⭐ `handleKeeper` 保住内核对象 + `Assert.False(createdNew)` | ✅ **精确覆盖 §三 ⑧**，前置条件断得对 |
| 9 | `TwoInstancesStartingAtTheSameInstant_OnlyOneWins` | 20 轮，每轮唯一 id；恰好 1 个赢 | — | ✅ **质量最高的一条**（见下） |
| 10 | `TheSecondInstance_NeverBuildsItsOwnServices` | `Secondary` + `serviceBuildCount==0` + `windowCount==0` + `IsHeld==false` + `SendCount==1` | — | ✅ 直击「抢不到锁却不建服务」这一硬约束 |
| 11 | `WhenTheWakeRequestFails_TheSecondInstanceStillOpensNoWindow` | `SendSucceeds=false` ⇒ `LastWakeDelivered==false` + `windowCount==0` | — | ✅ 直击「叫不醒也绝不自己开窗口」 |

### 重点核实（按要求逐项）

**① 并发测试的两道 `Barrier` 是否正确？** ✅ **正确，且两道都是必要的。**

```csharp
using var gate = new Barrier(2);       // 第一道：同时开抢
using var bothDone = new Barrier(2);   // 第二道：都拿到结果前谁都不许结束
…
guards[slot] = guard;
gate.SignalAndWait();
results[slot] = guard.TryAcquire();
bothDone.SignalAndWait();              // ← 关键
```

注释（`SingleInstanceTests.cs:326-342`）记录了两轮踩坑，**与本次审计的独立分析一致**：
- 第一版：`using` 写在 lambda 里 ⇒ 赢家跑完立刻放锁，输家才轮到 `WaitOne(0)`，看到的是**空闲的锁** ⇒ 两条都「赢」；
- 第二版：只去掉 `using` ⇒ **赢家线程一结束，内核把互斥体标成 abandoned**，输家的 `WaitOne(0)` 抛 `AbandonedMutexException`，而那一支是 `acquired = true` ⇒ 又是两条都「赢」。

**② 两个竞争线程在双方都取得结果之前是否均保持存活？** ✅ 是 —— `bothDone.SignalAndWait()` 在 `results[slot] = …` **之后**，两条线程必须都到达该点才能继续返回。

**③ 是否依靠固定 `Sleep` 猜测时序？** ✅ **没有**。全文无 `Thread.Sleep`；同步一律用 `Barrier` / `ManualResetEventSlim` / `TaskCompletionSource` / `Thread.Join()`。

**④ 测试是否可能因线程提前结束而触发 `AbandonedMutexException` 假阳性？** ✅ **不会**（`bothDone` 屏障 + 唯一实例标识共同保证）。

**⑤ 唤醒假通道与真实命名管道测试是否真正覆盖端到端链路？**
- **真实管道**：#4 是**真端到端**（primary 用真 `NamedPipeSingleInstanceWakeChannel`，secondary 换线程 `Start`，断言首实例真的收到事件）。✅
- **假通道**：#6 / #10 / #11 用 `FakeSingleInstanceWakeChannel`（可控 `SendSucceeds`、可 `RaiseWakeRequested`），覆盖「会话 → 窗口」与「失败 ⇒ 不开窗」两条规则。⚠️ 但 #6 在测试里**重写**了 App 的接线 ⇒ **App 外壳那一层（Dispatcher 切换 + `_wakePending`）没有覆盖**。

**⑥ 每项测试失败是否能定位具体问题而非只验证表面返回值？** ✅ 基本是。绝大多数断言针对**状态与副作用**（`IsHeld` / `IsVisible` / `WindowState` / 计数器），而不是「方法返回了什么」。唯一偏弱的是 #1 的 `ListeningStarted`（只证明「被调用过」）。

### 覆盖缺口（按重要性排序）

1. ⚠️ **`App.OnWakeRequested` 的 `Dispatcher.InvokeAsync` 切线程 + `_wakePending` 延迟分支：零自动化覆盖。** 根因是 `App` 不可实例化（一启动就碰真实数据目录，违反铁律）—— 这是**已知的结构性限制**，不是本次遗漏。#6 在测试里重写了这段接线。
2. 「**先订阅、再开始监听**」的顺序不变量**未被真正验证**（#1 只断言 `StartListening` 被调用过）。
3. 监听循环的**异常逃逸 / 无退避重试**路径无覆盖（§四 ⑧ 的两个缺口）。
4. **跨会话**（管道名冲突 → 紧循环）无覆盖。
5. `Dispose()` 与**在途唤醒**的竞态无覆盖（§七 P3-D）。

---

## 七、未解决风险（按严重程度排序）

### 🔴 P1 —— 命名管道无访问控制、无身份验证（安全）

- **位置**：`NamedPipeSingleInstanceWakeChannel.cs:96-101`（未传 `PipeSecurity`）、`:103-109`（不校验客户端）、`:72-73`（管道名固定可预测）。
- **影响**：本机任意用户 / 任意进程（含低权限、含匿名连接）可连上并触发 `WakeRequested` ⇒ 首实例窗口被弹到前台 / 抢焦点；可被反复触发（轻量级骚扰）。
- **不涉及**：数据库、文件、用户数据、提权。
- **触发条件**：本机存在其他进程或另一登录会话。**单用户单机日常使用下实际风险低。**
- **判定**：**必须留档**；建议下个窗口期修（§九 M-A）。

### 🟠 P2 —— 管道名是机器级、与 `Local\` Mutex 作用域不一致（功能 + 健壮性）

- **位置**：`NamedPipeSingleInstanceWakeChannel.cs:72-73`（管道名**无会话前缀**）+ `:96-101`（`maxNumberOfServerInstances: 1`）+ `:111-118`（catch 后立刻重试，**无退避**）。
- **影响**：两个登录会话（RDP + 控制台）共存时，第二个会话的 `StartListening()` 会因「同名管道实例已满」抛 `IOException` 被吞掉并**紧循环空转**（CPU 100%）；且该会话的次级实例唤醒会打到**别的会话**的窗口（跨会话误唤醒）。
- **触发条件**：同一台机器两个登录会话同时运行本程序。
- **同源**：与既有已知限制（`Local\` 只覆盖同一会话 ⇒ 跨会话仍可能同时写同一个库）**同根**。

### 🟡 P3-A —— 监听循环异常逃逸 ⇒ 永久失去唤醒能力（静默）

- **位置**：`NamedPipeSingleInstanceWakeChannel.cs:109`（`WakeRequested?.Invoke` 在 try 内）+ `:111-118`（只捕获 `OperationCanceledException` / `IOException`）+ `:85`（`_listenLoop` 从不被 await）。
- **影响**：一次异常后首实例**再也收不到唤醒**，且异常以未观察任务异常被吞掉（无任何可见症状，用户只会觉得「点了图标没反应」）。
- **触发条件**：`App.OnWakeRequested` 里 `Dispatcher.InvokeAsync` 在 dispatcher 已关闭时抛异常（退出窗口期），或将来新增订阅者抛异常。

### 🟡 P3-B —— 退出期唤醒竞态

- **位置**：`App.xaml.cs:360-379`（`_trayWindow?.Dispose()` **只解订阅、不清引用**；`OnWakeRequested` 的判据是 `_trayWindow is null` ⇒ 仍会调 `ShowMainWindow()`）。
- **影响**：极窄窗口内 `_window.Show()` 在 shutdown 期间执行 ⇒ 可能抛 `InvalidOperationException`（UI 线程未处理异常 ⇒ 退出期崩溃）。
- **触发条件**：几乎同一瞬间「第二个实例敲门」+「用户点托盘退出」。

### 🟡 P3-C —— 跨会话 / 跨用户时无保护（既有结论，任务 A 未扩大）

- `Local\` Mutex 只覆盖同一会话；数据目录 `E:\WEN Sound Cleaner Data` 是**机器级**的 ⇒ 跨会话仍可能同时写同一个库。
- **任务 A 从未声称解决此问题**（施工报告已留档），本轮审计确认该表述准确。

### ⚪ P4 —— 信息缺失（不影响正确性）

- `AbandonedMutexException` 与正常取得**无法区分** ⇒ 无法提示「上次是异常退出」。
- **唤醒失败时第二实例静默退出**，用户**没有任何反馈** —— 可能误以为程序坏了（而实际情况是「已经有一个在跑了」）。

---

## 八、是否满足 Step 3 封版条件

| 封版条件 | 结论 | 证据 |
|---|---|---|
| 只改 App 外壳层 | ✅ | `find -newermt "2026-10-12 00:00"` ⇒ 恰好 7 个文件，全部在 `App/` 与 `UiTests/` |
| Core 未修改 | ✅ | `OperationGate.cs` mtime 10-11 23:13、`FileMoveWorkflow.cs` 10-11 23:08，**均早于任务 A 的 00:06** |
| `OperationGate` 未修改 | ✅ | 同上（mtime + 全仓 grep 无变更痕迹） |
| `FileMoveWorkflow` 未修改 | ✅ | 同上 |
| 数据库 Schema 未修改 | ✅ | 未触碰 `Core/Data`、未触碰 `AppPaths`、未触碰任何 `CREATE TABLE` / 迁移代码 |
| 未引入跨进程数据库锁 | ✅ | 只引入命名 Mutex（单实例）与命名管道（唤醒），**二者均不在数据库访问路径上** |
| 未碰正式音效文件 | ✅ | 未触碰 `E:\WEN Sound Cleaner Data` 与任何音效库路径；无任何 `File.Delete` / `Directory.Delete` 新增 |
| 未扩大 Step 3 功能范围 | ✅ | 新增能力仅「单实例 + 唤醒」，是 R1 进程内闸门的**必要补位**（R1 是进程内的，多实例会让它失效） |
| 核心不变量成立 | ✅ | 「抢不到 ⇒ 不建服务/不开窗」（`SingleInstanceSession.cs:113-119` + `App.xaml.cs:79-89`）与「锁只在 `OnExit` 释放」（`App.xaml.cs:376`）均为**结构性**保证，且有测试 #3 / #9 / #10 / #11 |
| 新增测试通过 | ✅ | 定向 11/11（施工期已验证；**本轮只读，未复跑**） |
| 无 RED-CHECK 残留 | ✅ | `grep -rn "REDCHECK\|TODO: restore\|_ = mutex\|TEMP-DISABLED" --include=*.cs .` ⇒ **0 命中** |
| 无新增依赖 | ✅ | 两个 `.csproj` 未变；`System.IO.Pipes` 在 BCL 内 |

> ### ✅ **结论：满足 Step 3 封版条件**
> **前提**：接受「单机单用户会话」的使用前提（与既有 `Local\` 作用域结论一致）。
> **P1 / P2 / P3 作为已知缺口留档**，不阻塞封版，建议在下个窗口期做最小修复。

---

## 九、最小修复建议（**本轮不实施**）

> ⚠️ 以下全部**未实施**。实施时必须**连同「能变红的测试」一起做**，否则违反本项目的 RED-CHECK 纪律。
> ⚠️ 修改任何一条都会**扩大当前已封版的 App 外壳面**，需重新走一轮审计。

### M-A（对应 P1，管道访问控制 / 身份验证）—— 两个方案，**方案 1 不新增依赖**

**方案 1（推荐，零新增依赖）：校验客户端身份**

```csharp
// NamedPipeSingleInstanceWakeChannel.ListenLoopAsync，在 WaitForConnectionAsync 之后
await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

// 只接受「当前登录用户」发来的唤醒；其余一律丢弃。
if (!string.Equals(server.GetImpersonationUserName(), Environment.UserName,
                   StringComparison.OrdinalIgnoreCase))
{
    continue;   // finally 会 Dispose 这个 server，继续等下一位
}
```

- ✅ 不引入任何 NuGet 包 / 新 API 面。
- ⚠️ 局限：`GetImpersonationUserName()` 需要客户端已连接；对匿名连接可能抛 `IOException`（需包在现有 `catch (IOException)` 里）；**只解决「谁能唤醒」，不解决「被反复唤醒」**（DoS 面仍在）。
- ⚠️ 必须验证：`GetImpersonationUserName()` 在**同用户**正常场景下返回的确实是 `Environment.UserName`（域账号下格式可能带域名，需实测后再定比较方式）。

**方案 2（更彻底，但涉及新 API 面）：显式 ACL**

```csharp
var security = new PipeSecurity();
security.AddAccessRule(new PipeAccessRule(
    WindowsIdentity.GetCurrent().User!,          // 只允许当前用户 SID
    PipeAccessRights.ReadWrite,
    AccessControlType.Allow));
// 显式构造的 PipeSecurity 会替换默认 DACL ⇒ 无需额外 Deny 规则
server = new NamedPipeServerStream(
    _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
    PipeOptions.Asynchronous, inBufferSize: 0, outBufferSize: 0, security);
```

- ⚠️ `PipeSecurity` / `PipeAccessRule` 在 .NET 上位于 `System.IO.Pipes.AccessControl`。**必须先确认 .NET 10 是否仍需独立包**；若需新增 NuGet，则与本项目「依赖只有 `Microsoft.Data.Sqlite`」的约定冲突，**应优先选方案 1**。

### M-B（对应 P2，跨会话隔离）

把**会话标识**编进管道名（`Process.GetCurrentProcess().SessionId`）：

```csharp
public static string BuildPipeName(string instanceId, int sessionId) =>
    $"{instanceId}.{sessionId}.SingleInstance.Wake";
```

⇒ 各会话各有一条管道：既消除「实例已满 ⇒ 紧循环」，也消除跨会话误唤醒。
同步修正文档里「命名管道 = 本机」的表述，并明确「Mutex 有会话隔离、管道没有」这一差异。

### M-C（对应 P3-A，异常不逃逸 + 退避）

```csharp
catch (OperationCanceledException) { return; }   // 必须放在最前
catch (Exception) { }                            // 含 IOException；订阅者抛的异常也不能让循环死掉

// 循环末尾（非取消路径）：
await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
```

- ⚠️ `Task.Delay` 的取消会抛 `OperationCanceledException`，需放在 `catch (OperationCanceledException) { return; }` 的**覆盖范围内**，或再包一层 try。
- 若希望「异常可观察」而非静默：把 `_listenLoop` 的 fault 记一次日志（当前项目**无日志设施** ⇒ 可先不做，但要在代码注释里写明这是有意为之）。

### M-D（对应 P3-B，退出期竞态）

```csharp
// App.OnExit
_trayWindow?.Dispose();
_trayWindow = null;      // ← 清引用即可：OnWakeRequested 的 `_trayWindow is null` 分支会
                         //    自动把它变成无害的 _wakePending 标记
```

或（二选一，不必都做）：

```csharp
// TrayWindowCoordinator.ShowMainWindow 开头
if (_window.Dispatcher.HasShutdownStarted) { return; }
```

---

## 附：本轮审计的操作声明

- ✅ **未修改任何源代码**（`src/` 下 0 次写入）。
- ✅ **未修改任何测试代码**（`tests/` 下 0 次写入）。
- ✅ **未修改任何配置文件**（两个 `.csproj`、`App.xaml`、`.slnx` 均未触碰）。
- ✅ **未执行任何数据库写操作**（未打开、未连接、未查询正式库）。
- ✅ **未执行任何正式音效库文件操作**（未枚举、未读取、未移动、未删除）。
- ✅ **未运行任何测试 / 构建**（`dotnet` 未执行；11/11 等数字引自施工期记录）。
- ✅ **未自动进入下一阶段。**
- 📝 本轮**唯一的写入**：本报告 `.workbuddy-ai/step3-task-a-final-audit-report.md`（审计产物），以及整理项目长期记忆 `.workbuddy-ai/memory/MEMORY.md`（agent 自身记忆，超出体积上限后按系统要求合并去重，**不属于源码 / 测试 / 配置**）。
