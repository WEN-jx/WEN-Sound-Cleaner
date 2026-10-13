# WEN Sound Cleaner · UI 时序测试稳定性修复 · 施工报告

日期：2026-10-09（第二轮）
范围：**只修测试基础设施**。未启动 Step 3，未新增音效包整理 UI / 待处理区，未引入 `FileSystemWatcher`，
未改数据库 Schema，未实现 AI / UCS / 批量重命名，未触碰正式音效库。

结论：**达到稳定性验收标准**（两条目标测试各连跑 20 次全绿；UI 全量连跑 5 次全绿）。

---

## 一、两条测试各自的根因和证据

### 结论先说

| 测试 | 判定 | 一句话根因 |
|---|---|---|
| `ShellUiTests.ScanTask_PauseAndCancelLightUp_WhileItRuns` | **A. 仅测试等待方式不可靠**（外加夹具太小） | 用「推 150ms」当「UI 已经追上」的替身，而这 150ms 正好把整趟 215ms 的扫描推完了 |
| `ShellUiTests.HashTask_CanBeCancelled_AndTheButtonFollowsTheSession` | **A. 仅测试等待方式不可靠**（外加夹具退化成空任务） | 夹具 2 个文件且从不扫描 ⇒ Hash 空转 1~2ms ⇒ `await` 已完成任务当场续跑，`IsHashing` 在同一调用内 true→false |

**两条都【不是】生产代码竞态（不是 B），也不是证据不足（不是 C）。**

---

### 1. `ScanTask_PauseAndCancelLightUp_WhileItRuns`

#### 复现（原样代码，未改一行）

| 运行方式 | 结果 |
|---|---|
| 单条过滤跑 10 次 | **3 次红**（第 1、6、9 次），全部在第 686 行「扫描运行中「暂停」按钮却是灰的」 |
| 整类 `FullyQualifiedName~ShellUiTests` 跑 6 次 | **5 次红**，同一条、同一行 |

失败运行耗时 ~2.0s，通过运行 ~2.4s（差 ~350ms，见下面的因果链）。

#### 临时诊断打出的实况（决定性证据）

在失败断言行临时加诊断后重跑 6 次，5 次红，5 次的输出**完全一致**：

```
IsScanning=False  CanPauseScan=False  CanResumeScan=False  CanCancelScan=False
CancelEnabled=False  ScanStatusText=已完成  Scanned=2,500 / 2,500  StatusBar=扫描完成
启动到CanCancel=59ms   启动到现在=217ms
```

`启动到现在 = 217ms` ≈ `59ms（等 CanCancelScan）+ 150ms（PumpDispatcher）+ 断言开销`。
**也就是说：那次 `PumpDispatcher(150ms)` 并没有超时，它就是老老实实推了 150 毫秒 ——
而整趟扫描已经在这 217 毫秒里跑完了。**

#### 因果链（具体位置）

1. `ShellUiTests.cs` 原第 646-649 行：夹具只有 **2500 个 4KB 文件**。
   实测（见 §五）：**2500 文件整趟扫描只要 ~215ms**（0.086ms/文件）。
2. `ShellUiTests.cs` 原第 674 行 `StartScanAsync()` 立刻返回；`MainViewModel.cs:933` 同步置
   `IsScanning = true`，但那一刻后台线程还没把 `_scanSession.Status` 改成 Preparing/Running。
3. `ShellUiTests.cs` 原第 676-679 行 `WaitUntil(() => viewModel.CanCancelScan)`：
   `CanCancelScan`（`MainViewModel.cs:782`）读的是**会话状态**，会话一进 Preparing 就为真
   ⇒ 一轮 50ms 的 pump 就返回，实测 `启动到CanCancel=59ms`。
4. `ShellUiTests.cs` 原第 684 行 `PumpDispatcher(150ms)`。
   按钮的可用性通知是在**进度回调**里发出去的（`MainViewModel.cs:1686-1688`
   `RaiseTaskSummaryStates()` 里的三条 `OnPropertyChanged`），
   而进度回调要等消息循环把 `Progress<T>` 投递的回调跑掉（`MainViewModel.cs:179`）。
5. **59 + 150 = 209ms ≈ 整趟扫描的 215ms。** 等第 686 行去读按钮时，扫描已经结束、
   `_scanSession` 已置 null（`MainViewModel.cs:1000-1006`），三个按钮全部回到灰。

一句话：**断言只在「扫描进行中」成立，而测试的等待方式让「进行中」这个窗口先过期了。**

#### 为什么「机器负载高」不是解释

- 整类跑 5/6 红 —— 这不是偶发，是**接近确定性**的失败；
- 失败瞬间的诊断显示扫描**正常跑完**（`已完成`、`2,500 / 2,500`），不是超时、不是卡住；
- 复现实验里 pump 的实际时长与请求时长一致（150ms），**不是**定时器被饿死。

---

### 2. `HashTask_CanBeCancelled_AndTheButtonFollowsTheSession`

#### 为什么它「平时不红」——这是最关键的一点

用**原样**测试单条过滤跑 10 次：**0 次红**。整类跑 6 次：也 0 次红。

原因是这个竞态要求「Hash 任务比 STA 线程更快」：
- 单条跑时进程是冷的，线程池要先注入线程，Hash 反而慢 ⇒ 撞不上；
- **整类 / 全量跑时线程池和 SQLite 连接池都是热的** ⇒ Hash 快得多 ⇒ 撞得上。
  这正是「10 次全量运行只有 4 次全绿」的原因。

#### 定向复现（临时实验，跑完已删除）

构造「旧夹具 + 预热线程池/连接池」的最小实验，并**直接观测 `IsHashing` 的属性变更序列**：

```
[TEMP-REPRO] StartHashAsync 内部发生 true→false：True    × 18
[TEMP-REPRO] StartHashAsync 内部发生 true→false：False   ×  2
```

**20 次里 18 次（90%）** 命中：`StartHashAsync` 还没返回，`IsHashing` 已经经历了 true→false。

#### 因果链（具体位置）

1. `ShellUiTests.cs` 原第 555 行：`fixture.CreateCopies("hashcancel", 2, 4096, 21);`
   —— 只造 **2 个 4KB 文件**，**而且整个测试从不扫描**。
2. `AudioHashService.Run`（`AudioHashService.cs:76-134`）只处理 `FileHash IS NULL` 的记录。
   没扫描过 ⇒ **库里 0 条待算记录** ⇒ 整个 Hash 退化成
   「`GetLibraryById` + `CountFilesNeedingHash` + 空循环 + `Refresh`」的几次数据库往返，
   **1~2 毫秒**就结束。
3. `MainViewModel.StartHashAsync`（`MainViewModel.cs:1199-1209`）：
   - 1203 行 `_hashSession = session;`
   - 1204 行 `IsHashing = true;`（setter 里 `RaiseCommandStates()`，`MainViewModel.cs:767-770`）
   - 1207 行 `_ = ContinueAfterHashAsync(session);` —— 这是**同步**调用一个 async 方法，
     它会一直跑到第一个 `await`。
   - `ContinueAfterHashAsync`（`MainViewModel.cs:1212-1289`）第一个 `await` 是
     1218 行 `await session.Completion;`。
4. ⭐ **C# 语义：`await` 一个【已经完成】的 Task 不会回消息循环，而是当场把续体跑完。**
   于是 `finally`（1266-1276）里的 `_hashSession = null; IsHashing = false; RaiseCommandStates();`
   **在 `StartHashAsync` 内部就执行完了**。
5. 回到 `ShellUiTests.cs` 原第 577 行 `Assert.True(viewModel.IsHashing, "StartHashAsync 返回之后就该是「正在算」的状态。")`
   —— `IsHashing` 已经是 `false`，红。

一句话：**「正在算」这个状态从来没有被 `StartHashAsync` 外面观察到过**，
断言变成了在赌「STA 线程和线程池谁先跑到」。

#### 生产代码有没有问题

没有。用户点「计算 Hash」时，如果库里没有待算记录，任务本来就该立刻结束、
按钮本来就该立刻变灰 —— 那是**正确**的行为。有问题的只是这条测试**把被测场景退化成了
一个根本不像真实场景的空任务**（真实场景是 172,122 个文件、跑几十秒）。

---

## 二、修改文件与逐项修改说明

**共 3 个文件。生产代码 0 处改动。**

### 1. `tests/WENSoundCleaner.UiTests/StaTestHost.cs`（测试设施）

| 改动 | 说明 |
|---|---|
| 新增 `WaitUntil(Func<bool>, string, Func<string>? describeActualState, TimeSpan?)` 重载 | 超时抛出的 `TimeoutException` 里带上「实际状态」，由调用方提供。`WaitUntil` 内部逻辑（轮询 + `PumpDispatcher(50ms)` + 截止时间）与原来完全一致。 |
| 原三参 `WaitUntil(condition, description, timeout)` 改为委托到新重载（`describeActualState: null`） | **所有既有 20+ 个调用点一字未改**，行为不变。 |

为什么值得加这个参数：「按钮没亮」这一句几乎无法定位问题 ——
至少有两种完全不同的原因（会话已跑完 / 通知没送到），只有把
`IsScanning` / `CanPauseScan` / 按钮的 `IsEnabled` 一起打出来，失败报告才能自己回答是哪一种。

### 2. `tests/WENSoundCleaner.UiTests/ShellUiTests.cs`（两条目标测试）

| 改动 | 说明 |
|---|---|
| 新增类常量 `TaskRunFileCount = 6000` | 两条后台任务测试共用的夹具规模，注释里写明**实测依据**（2500 → 扫描 215ms；6000 → 扫描 501ms、Hash 855ms）。 |
| `ScanTask_…` 夹具 2500 → `TaskRunFileCount`（6000） | 让「扫描进行中」这个窗口从 ~215ms 拉到 ~501ms，观测才有一倍以上余量。 |
| `ScanTask_…` 删掉 `PumpDispatcher(150ms)`，改成 `WaitUntil(() => pause.IsEnabled && cancel.IsEnabled, …)` | 等**按钮自己亮起来**这个可观察目标状态。它同时证明了「会话在跑」和「绑定接上了」。 |
| `ScanTask_…` 删掉收尾的 `PumpDispatcher(200ms)`，改成 `WaitUntil(() => 三个按钮都变灰, …)` | 同上：等状态，不等时间。 |
| `ScanTask_…` 给两处既有的 `WaitUntil` 补上诊断闭包 | 只加参数，条件与超时值（30s / 60s）都没动。 |
| `ScanTask_…` 类注释重写 | 把实测数据、两条根因、以及「为什么这不叫加延时换绿」写清楚，避免下次有人再把夹具改小。 |
| `HashTask_…` 改为 `async Task` 并 `await fixture.ScanAsync()` | 与 `DuplicateRuntimeWalkthroughTests` 既有写法一致（也顺带避开 xUnit1031 警告）。**先扫描**才有待算记录。 |
| `HashTask_…` 夹具 2 个文件 → `TaskRunFileCount`（6000）+ 先扫描 | 从「空任务（1~2ms）」变成「真任务（855ms）」。 |
| `HashTask_…` 删掉「故意不 PumpDispatcher」的 `Assert.True(cancel.IsEnabled, …)`，改成 `WaitUntil(() => cancel.IsEnabled, …)` | 原来「不推消息循环」是**反着修**：它躲开了续体当场执行，却也躲开了按钮真正的刷新路径。现在改成等按钮亮。 |
| `HashTask_…` 删掉收尾的 `PumpDispatcher(200ms)`，改成 `WaitUntil(() => !cancel.IsEnabled, …)` | 同上。 |
| `HashTask_…` 新增 `Assert.True(viewModel.IsHashing, "Hash 已经跑完了，这条测试失去意义。")` | 在「按钮亮了」之后确认会话**还在跑**，否则那条断言没有意义。 |

**断言只增不减**：原来 3 处 / 4 处断言全部保留（含原文），只把「推时长」换成「等状态」。

### 3. `.workbuddy-ai/tools/clean-recycle-test-artifacts.py`（顺带修的真实缺陷）

`find_recycle_bin()` 对回收站下**每一个** SID 目录都 `os.listdir` 数条目，
而本机有另一个账号的 SID 目录（`…-1001` / `…-500`）**没有列目录权限**
⇒ `PermissionError` 把整次清理带崩（本轮第一次调用就崩了）。
改成 `try/except OSError: continue` 跳过不可读目录（那些目录本来也不该碰）。
**只动这一个函数**，删除逻辑与安全边界（只认 `$I` 内嵌原始路径前缀、绝不整站清空）一字未改。

---

## 三、是否触及生产业务逻辑

**没有。**

- `src/` 下**零改动**。RED-CHECK 期间临时改过 `MainViewModel.cs` 两处通知
  （见 §四），已**逐字还原**，并用 `grep -rn "RED-CHECK-TEMP" src tests tools` 确认无残留。
- 没有改 `CanPauseScan` / `CanResumeScan` / `CanCancelScan` / `CanCancelHash` 的定义，
  没有改 `RaiseCommandStates` / `RaiseTaskSummaryStates`，没有改 `StartScanAsync` /
  `StartHashAsync` / `ContinueAfter*`，没有改任何会话 / 服务。
- 没有改 Plan B 的 `journalMode` 生产默认值（仍是 `null`），没有回退测试的 `MEMORY` 配置。
- 没有放宽、删除、跳过任何断言；没有新增固定延时；没有加无限重试。

---

## 四、RED-CHECK（撤掉修复，确认测试真的会红）

| 撤掉的东西 | 结果 |
|---|---|
| `MainViewModel.RaiseTaskSummaryStates()` 里 `CanPauseScan` / `CanResumeScan` / `CanCancelScan` 三条 `OnPropertyChanged` | `ScanTask_…` **3 / 3 全红**，报 `TimeoutException：等待「扫描运行中「暂停 / 取消」按钮亮起来」超时（30.0 秒）。实际状态：…` |
| `MainViewModel` 两处 `OnPropertyChanged(nameof(CanCancelHash))`（`RaiseCommandStates` 与 `RaiseTaskSummaryStates` 各一处） | `HashTask_…` **3 / 3 全红**，报 `TimeoutException：等待「Hash 运行中「取消」按钮亮起来」超时（30.0 秒）。实际状态：…` |

两次 RED-CHECK 之后均已还原，并重新构建确认 **0 警告 / 0 错误**。

> 已知局限（如实记录）：诊断闭包是在**超时那一刻**求值的，所以 30 秒之后打出来的
> `IsScanning` / `CanCancelHash` 已经是「任务早已结束」的状态，无法从诊断里直接看出
> 「任务在跑但按钮没亮」。超时值保留 30 秒是为了**宁可多等、绝不假红**。

---

## 五、夹具规模的实测依据

用临时探针在**同一台机器**上真跑一遍量出来的（`DuplicateFixture.ScanAsync()` / `HashAsync()`）：

| 文件数 | 扫描 | Hash |
|---|---|---|
| 2500 | **~215 ms**（另一条独立测量：整趟 215ms 含计数与处理两遍） | — |
| 6000 | **501 ms** | **855 ms** |

6000 是「观测窗口 ≥ 500ms」的最小够用值，比原来的 2500 只多约 0.6 秒测试耗时
（`ScanTask` 单次 2.4s → 3.0s，`HashTask` 单次 1.2s → 3.4s）。

---

## 六、验收结果

### 1. 两条目标测试各连续运行 20 次

| 测试 | 结果 | 单次耗时 min / max / 中位 |
|---|---|---|
| `HashTask_CanBeCancelled_AndTheButtonFollowsTheSession` | **20 / 20 通过** | 3.40s / 3.58s / **3.44s** |
| `ScanTask_PauseAndCancelLightUp_WhileItRuns` | **20 / 20 通过** | 2.93s / 3.08s / **3.02s** |

合计 **40 / 40 全绿**。

### 2. UI 全量测试连续运行 5 次

| 次数 | 结果 | 两条目标测试 |
|---|---|---|
| 1 | **177 / 177，失败 0** | 均 Passed |
| 2 | **177 / 177，失败 0** | 均 Passed |
| 3 | **177 / 177，失败 0** | 均 Passed |
| 4 | **177 / 177，失败 0** | 均 Passed |
| 5 | **177 / 177，失败 0** | 均 Passed |

**5 / 5 全绿**。（对比：修之前「10 次全量只有 4 次全绿」。）

### 3. Core 全量

**657 / 657 通过，失败 0，跳过 0**（耗时 8s）。

### 4. Build

**0 个警告 / 0 个错误**。

### 5. 正式数据库前后基线

用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）在施工前后各读一次：

| 项 | 施工前 | 施工后 |
|---|---|---|
| 文件大小 | 372,097,024 B | **372,097,024 B** |
| `user_version` | 2 | **2** |
| `Libraries` | 5 | **5** |
| `Files` | 537,953 | **537,953** |
| `Operations` | 142 | **142** |
| 索引数 | 7 | **7** |
| 用户表 | `Files`/`Libraries`/`Operations` | **同左** |
| `sqlite_stat1` | 存在 | **存在** |
| `Files.Bitrate` / `Operations.FileCount` | 有 | **有** |

**完全一致。** 正式库全程只读，一次写入都没有。

### 6. 回收站新增与残留核验

判据：只认 `$I` 元数据里**内嵌的原始路径**是否命中本项目测试临时根目录前缀
（`E:\Temp\WENSoundCleaner*` / `merge-probe-runs` / `v16-`），
**绝不用绝对计数**（本机常有别的项目在构建，回收站总数几分钟自己涨 100+）。

| 检查点 | 结果 |
|---|---|
| 施工前（近 8 小时） | 归属本项目 **0** 条 |
| 施工后（近 3 小时） | 归属本项目 **15** 条 |
| 这 15 条是什么 | 全部是 `E:\Temp\WENSoundCleanerTests\scan-*\WENSoundCleaner-stage7-runtime-test-a.wav` / `stage8-*-victim.wav` |
| 来源 | `tests/WENSoundCleaner.UiTests/WindowsRecycleBinRuntimeTests.cs` —— 全项目**唯一一个真的会动磁盘的测试**，它**有意**把 1KB 的 `.wav` 放进真实回收站，类注释写明「跑完用户可以在回收站里看到那个文件，自行清掉即可 —— 这是有意为之」 |
| 处理 | **100% 可归属** ⇒ 用 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py --since 2026-10-09 --apply` 彻底删除 **15 条，失败 0** |
| 清理后复核（近 3 小时） | 归属本项目 **0** 条 |
| 本轮测试临时目录残留 | **0**。`E:\Temp\WENSoundCleanerTests`（19 项）与 `WENSoundCleanerUiTests`（3 项）里剩下的条目**时间戳全部是 10-02 / 10-03 / 10-04 / 10-08**，没有一条来自今天 |
| 本轮自建临时目录 | `E:\Temp\{uirep,uirep2,uirep3,uirep4,repro,redcheck1,redcheck2,verify1,final}` 共 9 个，用 `CreateFileW + FILE_FLAG_DELETE_ON_CLOSE` **永久删除**（不进回收站），删除后复核 `still exists: False` |

**没有测试数据库残留、没有 `.db-journal` 残留、没有临时目录残留。**

### 7. 是否达到稳定性验收标准

**达到。**

- 两条目标测试各 20 次：40/40 全绿；
- UI 全量 5 次：5/5 全绿（177/177）；
- 两次 RED-CHECK 都真红 ⇒ 这两条测试**确实在测东西**，不是被改到「怎么都不红」；
- 生产代码零改动、正式库零改动。

---

## 七、未做 / 已知残留（如实列出，均超出本轮授权范围）

1. **`WindowsRecycleBinRuntimeTests` 每次 UI 全量都会往真实回收站放 1~2 个 1KB `.wav`。**
   这是**有意设计**（该类注释明确说明「不自动清空用户的回收站」比留下 1KB 文件危险得多）。
   本轮按归属清掉了当次产生的 15 条；只要跑 UI 全量就会再产生。**建议保持现状**，不要改。
2. **`tools/WENSoundCleaner.Benchmarks` 里 8 处 `new DatabaseService(path)` 未传 `journalMode`**
   （Plan B 施工单未列入），跑基准仍会产生 `.db-journal`。与本轮无关。
3. **两条测试的失败诊断在超时 30 秒后求值**，因此打出来的状态是「任务早已结束」的终态，
   无法从诊断直接区分「任务在跑但按钮没亮」与「任务已结束」。保留 30 秒是为了宁可多等、绝不假红。
4. **`E:\Temp\WENSoundCleanerBenchmarks` 下有 75,708 个历史条目**（基准测试遗留），
   以及 `merge-probe-runs` 67 项 —— 均为历史产物，**本轮未触碰**。
5. **Step 3 未开始。**

---

## 八、无 `git diff` 的说明

本仓库**没有 `.git`**（只有 `.gitignore`），所以无法给出 `git diff`。
交付以「文件清单 + 逐处修改说明」（§二）代替，并附 RED-CHECK 与验收数据（§四 / §六）。
