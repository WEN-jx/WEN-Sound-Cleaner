# WEN Sound Cleaner｜Step 3 封版前最后核查（只读审计）

> 日期：2026-10-11 23:53
> 范围：**只读**。本轮不修改任何 `src/` / `tests/` / `tools/` 文件，不写正式数据库，不执行真实移动或删除，不引入 Mutex / 文件锁。
> 结论一句话：**R1 / R2 通过；AsyncLocal 当前无并发分叉风险（但有 3 个潜伏口子）；多实例当前不安全且零防护；Step 3 可在「单实例使用」前提下封版。**

---

## 一、AsyncLocal 嵌套闸门安全性

### 1.1 令牌如何创建 / 传递 / 清除

**创建** —— `OperationGate.BeginNestedScope()`（`Core/Jobs/OperationGate.cs:211-215`）：

```csharp
public IDisposable BeginNestedScope()
{
    _nestedToken.Value = new object();   // ← 每次调用一个【全新对象】⇒ 令牌身份 == 作用域身份
    return new NestedScope(this);
}
```

**传递** —— 靠 `AsyncLocal<object?>` 自身的 ExecutionContext 流动语义。逐条对应本项目的实际调用方式：

| 传递场景 | 是否可见 | 依据 |
|---|---|---|
| 同一条异步流内 `await` 之后的续体 | ✅ 可见 | EC 在 await 点被捕获、续体恢复同一个 EC |
| 流内**同步**调用的方法 | ✅ 可见 | 同一个线程、同一个 EC |
| 流内 `Task.Run(...)` 的委托 | ✅ **可见** | `Task.Run` 在**调用点**捕获 EC；这正是嵌套机制能生效的原因（见下） |
| 流内 `Task.Run` 里再 `await` 出去 | ✅ 可见 | EC 一路随任务流继承 |
| **调用方**（await 本方法的人） | ❌ 不可见 | async 方法内对 AsyncLocal 的写入不回传给调用方 |

**清除** —— `NestedScope.Dispose()`（`OperationGate.cs:245-253`）：

```csharp
public void Dispose()
{
    var gate = Interlocked.Exchange(ref _gate, null);
    if (gate is not null) { gate._nestedToken.Value = null; }
}
```

**实际调用链**（全部行号取自当前源码）：

```
MainViewModel.RunMoveAsync                                    MainViewModel.cs:874
 └─ await _services.Workflow.ExecuteAsync(plan)               :882   ← 没有 Task.Run 包装
      └─ FileMoveWorkflow.ExecuteAsync                        FileMoveWorkflow.cs:91
           ├─ using var nestedScope = _gate.BeginNestedScope()          :100  ← 令牌 T 建立
           ├─ using var gateLease  = _gate.TryEnter(ScopeFileMove)      :101  ← 首次获取：owner=T, depth=1
           ├─ await _move.ExecuteAsync(plan, ct)                        :113
           │    └─ FileMoveService.ExecuteAsync            FileMoveService.cs:273
           │         └─ Task.Run(() => Execute(...))                    :285  ← 【EC 快照点】继承 T
           │              └─ Execute                                     :288
           │                   └─ _gate.TryEnter(ScopeFileMove)          :311  ← 嵌套获取：depth=2
           ├─ await _scanner.ScanAsync(..., progress: null, ct)         :143
           │    └─ AudioScanService.StartScan            AudioScanService.cs:102
           │         └─ Task.Run(() => Run(...))                        :115  ← 【EC 快照点】继承 T
           │              └─ Run                                         :131
           │                   └─ _gate.TryEnter(ScopeScan)              :157  ← 嵌套获取：depth=2
           └─ 退出 → gateLease.Dispose() ⇒ depth 1→0 ⇒ 真正放行
                    → nestedScope.Dispose() ⇒ 令牌置 null
```

两条关键事实：

- **嵌套分支能被走到，靠的就是 `Task.Run` 继承 EC**。`FileMoveService` / `AudioScanService` 的 `TryEnter` 都写在 `Task.Run` **内部**（:311 / :157），而 `Task.Run` 是在工作流的流里同步调用的，所以池线程上的委托带着令牌 T 运行 ⇒ `_owner == T` ⇒ 嵌套。
- **`using` 的释放是逆序**：`gateLease` 先释放、`nestedScope` 后清令牌。这个顺序是对的 —— 清令牌时闸门已经归还，不存在「令牌还在、owner 已被清」的中间态被别人观测到。

### 1.2 `_owner` / `_depth` 是否存在并行访问风险

**结论：有风险，但当前不可达。**

**结构性问题（这是根源）**：`_nestedToken` 是「每异步流一份」，而 `_owner`（`OperationGate.cs:133`）与 `_depth`（:138）是**闸门实例级共享字段**。这种不对称意味着：「我是不是自己人」的判断是**每流**的，而「欠了多少次释放」的账本是**全局**的。

**已经做对的部分**：单次读用 `Volatile.Read`、单次写用 `Volatile.Write`、计数用 `Interlocked.Increment/Decrement` ⇒ 不存在撕裂读。

**缺口（复合操作不是原子的）**：

| 位置 | 代码 | 缺口 |
|---|---|---|
| 获取路径 | `OperationGate.cs:176-193` | 「读 `_nestedToken.Value` → 读 `_owner` → `ReferenceEquals` → `Interlocked.Increment(ref _depth)`」是四步，读 owner 与自增之间没有原子性 |
| **首次获取的发布顺序** | `:190-192` | `_current` → **`_owner`** → `_depth = 1`。**`_owner` 在 `_depth` 之前发布**：并发嵌套调用者若在「owner 已写、depth 还是 0」的窗口里读到 `owner == token` 并自增（0→1），随后被 `Volatile.Write(ref _depth, 1)` 覆盖回 1 ⇒ **丢掉一次嵌套计数** ⇒ 该凭证释放时把 1 减到 0 ⇒ **提前放行**，而外层工作流还在跑 |
| 释放路径 | `:228-235` | 「减 `_depth` → 判 0 → 清 `_current` → 清 `_owner` → `_semaphore.Release()`」；清 `_owner` 与 `Release()` 之间同样有窗口 |

**可达性判定**：以上三条**都要求作用域内存在真正的并行分叉**。当前不存在（见 1.3）⇒ **属潜伏缺陷，不是正在发生的缺陷**。

### 1.3 工作流内部是否存在 Task.Run / 并行任务 / 后台回调

**有 `Task.Run`，但没有任何并行，而且全部被 await。**

- **直接**：`FileMoveWorkflow.ExecuteAsync` 内**一个 `Task.Run` 都没有**，只有两个 `await`（:113、:143），**顺序执行**；也没有 `async void`、没有 `_ = SomeAsync()`。
- **间接**：`FileMoveService.ExecuteAsync`（:285）与 `AudioScanService.StartScan`（:115）各有一处 `Task.Run`，但**返回的那个 Task 就是被 await 的那个**：
  - 移动：`ExecuteAsync` 直接 `return Task.Run(...)`（:285）；
  - 扫描：`ScanAsync` = `StartScan(...).Completion`（`AudioScanService.cs:125`），而 `Completion` 就是 `AttachCompletion` 挂上去的那个 `Task.Run` 的 Task（`Core/Jobs/JobSessionBase.cs:129`、`:54`）。
- **全仓事实**（grep `src/`）：`Parallel.` / `Task.WhenAll` / `Task.WhenAny` / `ContinueWith` / `ThreadPool.` / `new Thread(` / `Task.Factory` —— **0 命中**。
- **无回调重入**：工作流这次扫描传的是 `progress: null`（`FileMoveWorkflow.cs:149`）⇒ 工作流内**没有任何进度回调**。

**⇒ 工作流内的两段异步工作是严格串行的，工作流全程没有并行子任务。**

### 1.4 多个并行子任务继承同一令牌 ⇒ 会不会被误判为合法嵌套

**会 —— 这是设计使然，不是 bug，但是一条必须写下来的边界。**

判据只有一条（`OperationGate.cs:179`）：

```csharp
if (token is not null && ReferenceEquals(Volatile.Read(ref _owner), token))
```

它**只问「令牌是不是同一个对象」**，不问「是不是同一个线程」「是不是同一个逻辑调用点」，也**不核对 `_depth`**。

- **今天不会发生**：`BeginNestedScope()` 全仓**只有一个调用点**（`FileMoveWorkflow.cs:100`），工作流内零并行分叉。
- **明天若引入并行**（例如有人给工作流加 `Task.WhenAll(A, B)` 或 `_ = SomeAsync()`），后果：
  1. A、B 都会「成功」进入（各 `depth++`）⇒ 闸门内部出现了它本来要禁止的并发；
  2. 更麻烦的是 **`_ = SomeAsync()` 这种逃逸**：它继承 T，会活到工作流退出之后。工作流退出时 `Release()` 把 `_depth` 减到 0、清 `_owner`、还信号量；若逃逸任务此时仍持有嵌套凭证，`_depth` 就停在 1 ⇒ **闸门一直不放行**（`IsBusy` 永远 true），所有后续操作（扫描 / 移动 / Hash / 清理 / 合并 / 补读 / 空文件夹清理）全部被拒绝，直到逃逸任务自己释放。

### 1.5 一个子任务提前释放、另一个仍在运行 ⇒ 闸门会不会提前释放

**在当前的串行结构下：不会，而且可以证明。**

- 机制是**引用计数**：`_depth` 归零才真正 `Release()`（`OperationGate.cs:228-231`）。
- 配对是严格的，因为每一次获取都包在 `using` 里：
  - 工作流凭证 `FileMoveWorkflow.cs:101`；
  - `FileMoveService.Execute` `FileMoveService.cs:311`；
  - `AudioScanService.Run` `AudioScanService.cs:157`。
- **时序上不可能重叠**（这是关键证明）：
  - `FileMoveService.ExecuteAsync` 返回的就是 `Task.Run(...)` 那个 Task；`using` 的 finally 在方法**真正返回之前**执行 ⇒ 嵌套凭证必然在 Task 变成「已完成」之前释放 ⇒ 工作流 `await` 恢复时内层已释放完毕。
  - 扫描同理：`Run` 内的 `using` 在 `Run` 返回前释放，而 `Completion` 就是包着 `Run` 的那个 Task（`JobSessionBase.cs:129`）。
- ⇒ `depth` 序列是确定的：**1 → 2 → 1 → 2 → 1 → 0**。**不存在「子任务还在跑而闸门已放行」。**

### 1.6 异常 / 取消后令牌会不会残留

**不会。** 三条路径都被 `using` 覆盖：

- `FileMoveWorkflow.ExecuteAsync` 的 `using var nestedScope`（:100）—— 正常返回 / 抛异常 / 取消都会执行 `NestedScope.Dispose()` 把令牌置 null；
- 内层两个服务的 `using var gateLease` —— 异常时也归还那一层计数；
- 工作流本身不抛异常：`:143` 的扫描被 `try/catch` 包住（`:141-159`），catch 分支如实返回 `ScanThrew`。

**两个已存在、当前不可达的残留形态（备查）**：

1. **嵌套作用域不会「恢复上一层」**：`NestedScope.Dispose()` 无条件 `Value = null`（:251），而不是恢复成进入前的值。同一条流里开两层作用域时，内层退出会把外层令牌一起抹掉 ⇒ 外层后续 `TryEnter` 因 `token == null` 走信号量路径 ⇒ **当场拿不到锁**。当前全仓只有一处调用，不会发生。
2. **逃逸任务持有的令牌不会被清**：`Value = null` 只作用于工作流自己的 EC；继承过 T 的后台任务 EC 里 T 仍在。配合 `_owner` 已被清成 null，逃逸任务之后的 `TryEnter` 不走嵌套分支（`ReferenceEquals(null, T)` 为假）⇒ 它会正常抢信号量；若抢到，会把 `_owner` 重新写成**那个已作废的 T**。此时若有另一条同样持有 T 的逃逸流也来 `TryEnter`，就会被判成嵌套 —— 这是「令牌身份被复用」带来的次级风险。当前无逃逸任务，不可达。

### 1.7 最小修复方案（**本轮未实施**）

| 编号 | 改动 | 落点 | 代价 |
|---|---|---|---|
| **M1** | 修正首次获取的**发布顺序**：把 `Volatile.Write(ref _owner, token)` 挪到 `_depth` / `_current` **之后**，让 `_owner` 成为「闸门已就绪」的最后发布信号 | `OperationGate.cs:190-192` | 3 行 |
| **M2** | 让嵌套作用域**可重入**：`BeginNestedScope` 记住旧值，`Dispose` 时**恢复**而不是置 null | `OperationGate.cs:211-215` + `:245-253` | 多存 1 个字段 |
| **M3** | 防御性：`Release()` 减到 0 之前核对 `_owner` 与当前令牌一致，不一致时记一条**诊断**（不抛异常） | `OperationGate.cs:226-236` | 仅在真引入并行后才有意义 |

**建议：本轮什么都不改。** 理由：三条潜在缺陷**都不可达**，而 M1/M2 属于「改了也不会让任何一个现有测试变红」的改动 —— 按本项目一贯的 RED-CHECK 规矩，改一个**没有测试能守住**的并发细节，等于把无法验证的改动放进核心路径。更稳妥的做法是：**等真的需要工作流内并行时，把 M1 + M2 和能变红的并发测试一起做。**

---

## 二、多实例运行策略（只读检查）

### 2.1 当前应用是否已有单实例限制

**完全没有。**

- 全仓 grep（`*.cs` / `*.csproj` / `*.xaml` / `*.json` / `*.slnx` / `*.props` / `*.targets`）：
  `Mutex` / `SingleInstance` / `GetProcessesByName` / `NamedPipe` / `已有实例` —— **0 命中**。
- `App.OnStartup`（`App.xaml.cs:63`）直接调 `StartApplication()`（:86），**没有「先看有没有别人在跑」这一步**。

### 2.2 是否可能同时启动两个

**可以，而且比想象中容易。**

双击 exe 两次即可。更容易发生的是：主窗口 × 只是隐藏到托盘（`App.xaml.cs:106` `HideOnClose = _tray.IsVisible`），用户以为程序关了，再双击一次 ⇒ 第二个实例。

### 2.3 第二个实例是否会直接访问同一个数据库

**会，而且路径是写死的。**

- `AppPaths.DefaultDataRoot` 是 **const**：`E:\WEN Sound Cleaner Data`（`Core/AppPaths.cs:15`）；
- `DatabaseFile` = `<root>\Database\wensoundcleaner.db`（`AppPaths.cs:41`）；
- `AppServices.CreateDefault()` → `Create(AppPaths.Default)`（`App/Services/AppServices.cs:240`）⇒ 两个进程打开**同一个文件**。
- `DatabaseService` 的连接是**每次操作新开**（`OpenConnection()` `:2749`、`BeginBatch()` `:287-295`），**没有长连接、没有独占句柄** ⇒ 第二个进程**能**打开。
- **生产 journal 模式 = 默认 `delete`**：`journalMode` 传 null（`AppServices.cs:313`）⇒ 不发任何 PRAGMA（`DatabaseService.cs:70-89`），**不是 WAL** ⇒ 写事务是**库级排他锁**。
- 全仓**没有设 `CommandTimeout` / `busy_timeout`**（grep 0 命中）⇒ 走 Microsoft.Data.Sqlite 默认值（30 秒）。**据此推断**（⚠️ 本轮未做跨进程写冲突实测）：两实例的写操作会先互相等最多约 30 秒，等不到就抛 `database is locked`。
- 另外两个小文件同样共享：
  - `pending-task.json`（`AppPaths.cs:59`）、`ui-settings.json`（:62）；
  - 它们用的是「临时文件 + `File.Move(overwrite: true)`」**原子替换**（`Core/Jobs/JobCheckpointStore.cs:103-118`、`Core/Jobs/UiSettings.cs:117`）⇒ **正式文件不会被写坏**；
  - 但临时文件名是**固定**的 `<正式名>.tmp`（`JobCheckpointStore.cs:45`），两实例同时保存会撞 `FileShare.None`（:107）⇒ 其中一个 `TrySave` 返回 false（该返回值会被如实上报，不会谎报成功）。

### 2.4 两个实例是否可能同时移动 / Hash / 清理同一个文件

**可能，而且闸门拦不住。**

- `OperationGate` 是**进程内**对象：`AppServices` 构造里 `Operations = new OperationGate();`（`AppServices.cs:52`），**每个进程各造一个** ⇒ **跨进程零保护**（上一轮报告已声明此风险，本轮把它坐实）。
- 按危害从大到小的具体坏交错：

| # | 场景 | 后果 | 有无天然安全网 |
|---|---|---|---|
| 1 | 两边对同一源文件执行移动 | B 的 `Recheck`（`FileMoveService.cs:329`）重跑 12 条校验 ⇒ 源已不在 ⇒ 拒绝 | ✅ 有（不覆盖 + 重校验） |
| 2 | 两边清理同一组重复文件 | 走回收站 API 失败，记为失败 | ✅ 不丢文件，但 `Operations` 表会出现互相矛盾的记录 |
| 3 | **一边扫描、一边移动**（跨进程） | **重新制造出 R1 在单进程内已经消灭的那个交错**：扫描按「库里 ACTIVE 但这次没看到」标 MISSING，而移动正把源标 MISSING、在目标建 ACTIVE ⇒ 可能「刚建好的新记录被标成 MISSING」 | ❌ **无**。这是跨进程场景下唯一会造成**用户可见错误**的路径 |
| 4 | 两边同时算 Hash / 补读 | 重复劳动 + 写库争锁 | ✅ 不损坏数据 |

### 2.5 方案 A vs 方案 B 比较

| 维度 | **A. 明确限制单实例启动** | **B. 保留多实例 + 跨进程互斥** |
|---|---|---|
| 做法 | `App.OnStartup` 里用**命名 Mutex** 抢全局名字；抢不到就提示「程序已经在运行」并把已有窗口叫到前台，然后自己退出 | 在 A 的基础上，再给 `OperationGate` 加一层**跨进程**互斥（命名 Mutex / 文件锁 / 命名管道），让「会动文件的操作」在两个进程间也排队 |
| 改动落点 | 只动 `App.xaml.cs` 一个文件（+ 一个可测的小类，如 `SingleInstanceGuard`） | `App.xaml.cs` **加上** `Core/Jobs/OperationGate.cs`；后者是**产品核心**，且要在 Core 里引入目前**不存在**的进程间原语 |
| 复杂度 | **低**。核心是「Mutex 名字 + 已存在时的用户提示」。真正的坑只有两个：① Mutex 的**持有线程**必须与释放线程一致；② 「第二个实例怎么把第一个窗口叫出来」需要额外 IPC（`RegisterWindowMessage` + `PostMessage`，或命名管道） | **高**。要处理：跨进程等待策略（仍必须**非阻塞**，否则「拿不到就走」这条产品原则要重写）、崩溃后锁的释放（Mutex 靠内核对象可自动释放，文件锁不能）、锁粒度、以及**R1 的 `AsyncLocal` 嵌套作用域在跨进程下完全失效**（AsyncLocal 只在一个进程内有意义）⇒ 得另设计一套 |
| 安全性 | **中高**。一次性消灭「跨进程交错」整类问题，**包括危害最大的第 3 条** | **取决于实现**。做对了才等价于 A；做错了（例如只在写库时加锁、不管磁盘动作）会留下「闸门以为安全、实际不安全」的假象，**比不做更危险** |
| 维护成本 | **低**。规则简单、可预期、用户能理解 | **高**。每加一个新操作都要记得走跨进程锁，而「忘了走」不会有任何报错（这个代价在单进程内就已存在，见 `OperationGate` 类注释 :93-94） |
| 对现有测试的影响 | **无**（Core 一行不动） | **有**。`OperationGateR1Tests` 的 14 条、以及所有注入闸门的夹具都要重新审视跨进程语义 |
| 对用户的价值 | 「同一份数据库只被一个程序用」本来就是这个产品的隐含前提；用户并没有「同时开两个窗口」的需求 | 只在「用户真的需要并行开两个实例」时才值得 |

**倾向性意见（仅供参考，本轮不做决定）：A 更划算。**
理由：「多实例」对本产品不是功能，而是一个**误操作入口**（用户以为关了、其实在托盘里）。B 的成本几乎全部落在 Core 核心路径上，而且 R1 已经建立起来的那套「可嵌套作用域」在跨进程下**不可复用**，等于要在 Core 里再开一套并行的互斥体系。若将来确实要做 B，正确顺序是**先做 A**（把误操作入口关掉），再按需把 B 作为「显式允许多开」的高级能力。

⚠️ 按你的要求：**本轮没有引入任何 Mutex 或文件锁**，以上只是比较。

---

## 三、最终结论

| # | 核查项 | 结论 |
|---|---|---|
| 1 | **R1（单实例范围内）** | ✅ **通过。** 8 个「会动文件 / 大范围写库」的操作全部走同一把注入的 `OperationGate`；工作流级独占关掉了「移动 → 局部扫描」的空闲窗口；内层服务通过可嵌套作用域成为嵌套获取，不会双双失败。上一轮 RED-CHECK 8 项全部「撤掉就变红」；14 条 R1 测试 + 4 条 UI 测试全绿。 |
| 2 | **R2** | ✅ **通过。** 命令禁用、`MainViewModel.IsMovingFile` 的**派生状态先于广播**的推送顺序、`MainWindow.xaml.cs` / `EmptyFolderView.xaml.cs` 两处显式早返回守卫都已落地；且界面**始终只是第二层保护**（Core 闸门才是第一层）。 |
| 3 | **AsyncLocal** | ⚠️ **当前无并发分叉风险，但结构上留了 3 个「一旦引入并行就立刻变成真问题」的口子**：① 嵌套判据只看令牌身份、不看是否同一并行分支（`:179`）；② `_owner`/`_depth` 是共享字段而 `_nestedToken` 是每流一份，发布顺序（`:190-192`）在并行下会丢计数；③ `BeginNestedScope` 不支持嵌套、`Dispose` 无条件置 null（`:251`），逃逸任务也不会被清。**三条目前都不可达**（唯一调用点、工作流内零并行、零 fire-and-forget）。最小修复 M1/M2 见 §1.7，**本轮未实施**。 |
| 4 | **多实例** | ❌ **当前不安全，且没有任何防护。** 无单实例限制；两实例必然打开同一个写死的数据库路径；`OperationGate` 是进程内对象 ⇒ 跨进程零互斥。最实际的危害是「A 实例扫描 / B 实例移动」重新制造出 R1 要消灭的那种 MISSING 误标。**但它不是「正在发生」的缺陷** —— 需要一个用户误操作（以为关了、其实在托盘里）才能触发。建议按 §2.5 的 **A 方案**处理，**本轮未实施**。 |
| 5 | **Step 3 能否封版** | ✅ **可以在「单实例使用」这个前提下封版。**<br>代码层面：Build 0 警告 0 错误；Core 680 / UI 185 全绿；正式库基线（`372,097,024 B` / `user_version=2` / 3 表 / 7 索引 / `Libraries=5` / `Files=537,953` / `Operations=142`）完全一致。<br>封版说明里需要**明写**两条前提：<br>① **同一时间只运行一个实例**（当前无强制手段，靠用户与交付说明约束）；<br>② **不要在文件移动过程中关闭程序**（进程被杀时磁盘与数据库可能不一致，需重新扫描校正 —— 此条已在上一轮报告的剩余风险中列出）。<br>若希望把第 ① 条从「约定」升级为「保证」，那就是 §2.5 的 A 方案 —— 一次小的、可独立验收的改动，建议**作为 Step 3 之后的独立小任务**，而不是塞进本次封版。 |

---

## 附：本轮约束与证据清单

**约束遵守情况**

- ✅ 未修改任何 `src/` / `tests/` / `tools/` 文件（本轮只做了 Read / Grep / Glob / `date`）
- ✅ 未写正式数据库、未执行真实移动或删除
- ✅ 未引入 Mutex、文件锁或任何进程间原语
- ✅ 未实施 §1.7 的最小修复方案

**关键证据命令**

```
# 全仓无单实例机制
grep -rn "Mutex|SingleInstance|GetProcessesByName|NamedPipe|已有实例"  *.cs *.csproj *.xaml *.json *.slnx *.props *.targets   → 0 命中
# src 全树零并行原语
grep -rn "Parallel\.|Task\.WhenAll|Task\.WhenAny|ContinueWith|ThreadPool\.|new Thread\(|Task\.Factory" src/            → 0 命中
# 无 busy_timeout / CommandTimeout
grep -rn "CommandTimeout|DefaultTimeout|busy_timeout|Pooling" src/                                                       → 0 命中
# BeginNestedScope 唯一调用点
grep -rn "BeginNestedScope" --include=*.cs                                                       → 仅 FileMoveWorkflow.cs:100 为实际调用
```

**本轮读取的关键文件（只读）**

`Core/Jobs/OperationGate.cs`、`Core/Workflows/FileMoveWorkflow.cs`、`Core/Files/FileMoveService.cs`、`Core/Scanner/AudioScanService.cs`、`Core/Scanner/ScanSession.cs`、`Core/Jobs/JobSessionBase.cs`、`Core/Jobs/JobCheckpointStore.cs`、`Core/Jobs/UiSettings.cs`、`Core/Cleanup/CleanupService.cs`、`Core/Directories/EmptyFolderCleanupService.cs`、`Core/Database/DatabaseService.cs`、`Core/AppPaths.cs`、`App/App.xaml.cs`、`App/Services/AppServices.cs`、`App/ViewModels/MainViewModel.cs`
