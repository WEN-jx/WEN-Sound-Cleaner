# WEN Sound Cleaner · 任务 A-R2：命名管道访问控制（M-A）施工报告

- 日期：2026-10-12
- 范围：**仅**命名管道唤醒通道的访问控制（M-A）。不涉及 A-R3，不重构其他模块。
- 结论：**A-R2 全部验收项通过**（详见 §九 逐项）。

---

## 一、修改文件清单

本轮**只修改 2 个文件**，无 `.csproj` 变更、**无 NuGet 变更**、无 `Directory.Build.props` 变更。

| # | 文件 | 修改性质 |
|---|------|----------|
| 1 | `src/WENSoundCleaner.App/Services/NamedPipeSingleInstanceWakeChannel.cs` | 生产代码：新增 DACL 支持 |
| 2 | `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs` | 测试：新增 3 条 ACL 测试 + 1 个辅助方法 |

**未改动**（明确遵守施工单禁令）：
`App.xaml.cs`、`TrayWindowCoordinator.cs`、Mutex 命名（`Local\<实例标识>.SingleInstance`）、管道命名规则（`{实例标识}.{会话号}.SingleInstance.Wake`）、监听循环控制流 / `CancellationToken` 处理 / 重试退避 / `try/catch` / 异常分级 / 观测状态（`IsListening` / `ListeningAttemptCount` / `ListeningFault` / `SubscriberFault`）、数据库与任何其他模块。

---

## 二、生产代码实际实现

### 2.1 新增 using
```csharp
using System.Security.AccessControl;
using System.Security.Principal;
```

### 2.2 新增只读字段（第 116 行）
```csharp
private readonly PipeSecurity _pipeSecurity;
```
由本实例**独占持有、创建后绝不修改** ⇒ 监听循环每一轮拿到的都是同一份内容稳定的 DACL，不存在并发改写。

### 2.3 构造函数新增可选注入参数（第 148–163 行）
```csharp
public NamedPipeSingleInstanceWakeChannel(
    string instanceId,
    int? sessionId = null,
    PipeSecurity? pipeSecurity = null)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
    SessionId = sessionId ?? ResolveCurrentSessionId();
    _pipeName = BuildPipeName(instanceId, SessionId);          // ← 命名规则未动
    _pipeSecurity = pipeSecurity ?? CreateCurrentUserPipeSecurity();  // ← 默认只授权当前用户
}
```
> `pipeSecurity` 参数的**唯一用途是测试注入**。生产环境（`SingleInstanceSession.CreateDefault`）**不传** ⇒ 走默认值 ⇒ 默认安全策略**没有任何绕过入口**。

### 2.4 新增 `CreateCurrentUserPipeSecurity()`（第 236–264 行）
```csharp
public static PipeSecurity CreateCurrentUserPipeSecurity()
{
    using var identity = WindowsIdentity.GetCurrent();

    // 拿不到 SID 必须【明确失败】—— 绝不允许「取不到就退化成宽松权限」
    var user = identity.User
        ?? throw new InvalidOperationException(
            "无法取得当前 Windows 用户的 SID，拒绝以宽松权限创建唤醒管道。");

    var security = new PipeSecurity();

    // 断开继承：默认 DACL 里的 Everyone / ANONYMOUS LOGON 就此不再出现
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

    // 权限集合是【实测】出来的：ReadWrite（读写）+ Synchronize（GENERIC_WRITE 会请求）
    //   + CreateNewInstance（服务端每轮循环都要新建一个管道实例）
    security.AddAccessRule(new PipeAccessRule(
        user,
        PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance,
        AccessControlType.Allow));

    return security;
}
```
三条必须同时成立、缺一条都等于没修：
1. `SetAccessRuleProtection(true, false)` —— **断开继承**。不调用它，默认 DACL 会以「继承来的 ACE」形式留下来，下面那条 Allow 只是「再多给一份」⇒ Everyone 照样能连。
2. 主体用 **SID**（`WindowsIdentity.User`），**不是用户名字符串**（用户名可伪造、随本地化变化）。
3. 权限只给**实测够用的最小集合**，不给 `FullControl`。

### 2.5 监听循环里**唯一**的改动（第 317–325 行）
```csharp
// ⚠️ 必须走 Acl 工厂，不能用 new NamedPipeServerStream(...)：
//    后者的构造函数【没有任何一个】接受 PipeSecurity ⇒ 用系统默认 DACL（含 Everyone/ANONYMOUS LOGON）
server = NamedPipeServerStreamAcl.Create(
    _pipeName,
    PipeDirection.In,
    maxNumberOfServerInstances: 1,
    PipeTransmissionMode.Byte,
    PipeOptions.Asynchronous,
    inBufferSize: 0,        // 0/0 == 原 5 参构造的默认
    outBufferSize: 0,
    pipeSecurity: _pipeSecurity);
```
> 原代码是 `new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)`。**这是本循环体里唯一为 M-A 改动的一行**，控制流 / 异常 / 退避 / 取消全部未动。

### 2.6 为什么必须走 `NamedPipeServerStreamAcl.Create`
反射枚举 `NamedPipeServerStream` 的 **6 个构造函数，带 `PipeSecurity` 参数的 = 0 个**。传 ACL 的**唯一入口**是 `NamedPipeServerStreamAcl.Create(...)`，且它要求**显式给出 `inBufferSize` / `outBufferSize`**（此处填 0/0，等价于原 5 参构造的默认值，行为不变）。

### 2.7 零新增 NuGet 依赖
`PipeSecurity` / `PipeAccessRule` / `NamedPipeServerStreamAcl` / `PipesAclExtensions` 全部位于 **`Microsoft.NETCore.App/10.0.12/` 共享框架**内（`C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.12\`）。`~/.nuget/packages/` 下无任何 pipes 包；`System.IO.Pipes.AccessControl.dll` 在 .NET 10 里是**空门面（导出 0 个类型）**。

> ⭐ 这一点**推翻了上一轮审计的前提**（此前认为「PipeSecurity 需新增 NuGet」）。核实后 M-A 选**显式 `PipeSecurity`**（内核在 `Connect` 之前就拒绝），而非应用层用户名比对（更弱）。

---

## 三、ACL 权限及 SID 验证结果

- 当前 Windows 用户：`WEN\W E N`
- 当前用户 SID：**`S-1-5-21-2639584568-3529496401-3291523829-1034`**

用 `PipesAclExtensions.GetAccessControl(this PipeStream)` **读回内核里那份真实 DACL**，实测：

| 检查项 | 期望 | 实测 |
|--------|------|------|
| `AreAccessRulesProtected`（是否已断开继承） | `true` | ✅ `true` |
| Allow 规则的主体 SID 集合 | **恰为** `{当前用户 SID}` | ✅ 恰为当前用户 |
| 含 `WorldSid`（Everyone，`S-1-1-0`） | 否 | ✅ 无 |
| 含 `AnonymousSid`（`S-1-5-7`） | 否 | ✅ 无 |

**限制（如实报告，未用假测试冒充）**：本机**无法**「真的换一个 Windows 用户登录」来实测「不同用户连不上」。因此改用两条**真实可执行**的验证：
1. **读回真实 DACL** 证明「这份管道的 DACL 只授权当前用户、且不含 Everyone / ANONYMOUS LOGON」；
2. **注入一份不含当前用户的 DACL**，实测内核**确实以 `UnauthorizedAccessException` 拒绝**当前用户连接（见 §四 T3 / §五 RC-A1）。

这两条合起来证明「DACL 生效且方向正确」，但**不等于**「另一台真实用户会话的进程实测被拒」——该场景本机不可复现，故如实标注为**未覆盖**。

---

## 四、三条新增测试结果

全部位于 `tests/WENSoundCleaner.UiTests/SingleInstanceTests.cs`。

| 编号 | 测试方法 | 断言要点 | 结果 |
|------|----------|----------|------|
| T1 | `PipeAcl_GrantsOnlyTheCurrentUser_AndDropsEveryone` | 建真管道 → `GetAccessControl()` → 断 `AreAccessRulesProtected==true`、Allow SID 集合**恰为**当前用户、显式 `DoesNotContain` `WorldSid`/`AnonymousSid` | ✅ 通过 |
| T2 | `PipeAcl_AllowsTheCurrentUserToConnect`（`async Task`） | `client.Connect(3000)` + `IsConnected` + `await accepted.WaitAsync(10s)`（服务端**真的观察到**连接） | ✅ 通过 |
| T3 | `PipeAcl_DeniesAUserThatIsNotGranted`（两段式） | **A 段**：生产 ACL 通道 `StartListening()` → `TrySendWake()`==true → 收到唤醒 → `ListeningFault==null`（**前置条件：没有 ACL 问题时本来通**）。**B 段**：注入「非当前用户独占 ACL」→ 等 `IsListening` 且 `ListeningAttemptCount>=1` → `probe.Connect(3000)` 抛**恰为** `UnauthorizedAccessException` → `TrySendWake()==false` → `IsListening==true` 且 `ListeningFault==null` → 收到唤醒次数 `==0` | ✅ 通过 |

**单实例测试套件整体：22/22 通过**（原有 19 + A-R2 新增 3），0 警告。

> ⭐ T3 的设计要点：只看「`TrySendWake` 返回 false」会把「管道不存在 / 服务端已退出」**冒充**成 ACL 拒绝（两者都抛 `TimeoutException`/`IOException`）。所以 B 段用**原始客户端 `Connect` 并断言异常类型恰为 `UnauthorizedAccessException`**——那才唯一说明「管道在、但内核拒绝了当前用户」。这同时证明**监听循环真的用上了注入的 DACL**（若循环忽略它，用的就是默认 DACL，当前用户畅通无阻 ⇒ 测试必红）。

---

## 五、RC-A1、RC-A2 红测结果（RED-CHECK）

| 编号 | 撤掉的修复 | 预期变红 | 实测 |
|------|-----------|----------|------|
| RC-A1 | 监听循环改回 `new NamedPipeServerStream(...)`（即忽略 `_pipeSecurity`） | T3 | ✅ **红**：`Assert.IsType() Failure: Value is null` —— 连接**成功**了，说明注入的 ACL 被忽略 ⇒ 测试确实在测「ACL 是否被用上」 |
| RC-A2 | `CreateCurrentUserPipeSecurity()` 的主体 SID 改成 `WellKnownSidType.WorldSid` | T1 | ✅ **红**：`Assert.Contains() Failure: Filter not matched in collection` ⇒ 测试确实在测「主体是不是当前用户」 |

**两项均已恢复**。恢复后：
- `grep -rn "REDCHECK\|TEMP-DISABLED\|TODO: restore" src/ tests/ tools/` ⇒ **0 命中**（源码中仅注释里提到 `new NamedPipeServerStream(...)` 属正常）。
- 单实例套件复跑 **22/22**。

---

## 六、全部回归结果

| 步骤 | 内容 | 结果 |
|------|------|------|
| ① | 单实例套件（含 3 条新增 ACL 测试） | ✅ **22/22** |
| ② | 真命名管道端到端 | ✅ **1/1** |
| ③ | M-B 定向（管道名带会话号） | ✅ **2/2** |
| ④ | M-C 定向（退避 / 取消 / 异常分级） | ✅ **3/3** |
| ⑤ | 托盘冒烟 | ✅ **11/11** |
| ⑥ | Core 全量 | ⚠️ **679/680**（唯一失败见下） |
| ⑦ | UI 全量 | ✅ **207/207** |
| ⑧ | Build `--no-incremental`（5 个项目全部重编译） | ✅ **0 警告 0 错误** |

### ⑥ 的唯一失败（**既有问题，非 A-R2 引入，按施工单 §六 单独记录、未擅自修复**）
- 失败用例：`TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry`
- 现象：`Assert.Equal(before, after)`（回收站 `$I` 计数）在 **Core 全量并行运行时**偶发不等（如 177447 vs 177449）。
- 定位证据：
  1. 该测试**单独运行通过**；**Core 全量反复失败（3/3）** ⇒ 不是随机抖动，是**并行干扰**；
  2. `tests/WENSoundCleaner.Tests/WENSoundCleaner.Tests.csproj` **只引用 `WENSoundCleaner.Core`**，**根本不编译 App** ⇒ A-R2 的改动**结构性不可能**影响它；
  3. Core 测试程序集**没有任何 `DisableParallelization`**（`grep` 0 命中、无 `xunit.runner.json`）⇒ 该测试断言的是**全局回收站计数不变**，而并行的其他测试类在删文件 ⇒ **既有并行竞态**。
- 结论：与本轮改动无关，**未修复**。

---

## 七、Build 结果

```
dotnet build --no-incremental
```
5 个项目（Core / App / Tests / UiTests / Benchmarks）全部重新编译，**0 警告 0 错误**。

---

## 八、正式数据库只读基线

用 `.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）校验，**与基线完全一致**：

| 项 | 基线 | 实测 |
|----|------|------|
| 文件字节数 | `372,097,024 B` | ✅ 一致 |
| `user_version` | `2` | ✅ 2 |
| 用户表数 | `3`（`Libraries`/`Files`/`Operations`） | ✅ 3 |
| 索引数 | `7` | ✅ 7 |
| `Libraries` | `5` | ✅ 5 |
| `Files` | `537,953` | ✅ 537,953 |
| `Operations` | `142` | ✅ 142 |
| `Files.Bitrate` 列存在 | 是 | ✅ 存在 |
| `Operations.FileCount` 列存在 | 是 | ✅ 存在 |
| `sqlite_stat1` 存在 | 是 | ✅ 存在 |

⇒ **正式库结构不变、数据未被测试写入**。

---

## 九、正式音效库安全检查

判据：正式音效库 5 个根目录（`H:\2`、`H:\1`、`H:\SFX`、`H:\AMB`、`H:\新下载`）内，**任何在 2026-10-12 20:00 之后被修改的文件**。

- 5 个根目录均可正常访问；完整递归条目数：`H:\2` 16,317 / `H:\1` 15,873 / `H:\SFX` 179,121 / `H:\AMB` 311,111 / `H:\新下载` 41,201（合计约 **58.4 万**）。
- 检查方法：Windows 原生枚举（`Get-ChildItem -Recurse -File -Force` + `LastWriteTime` 过滤）。
- **结果：5 个根目录改动文件数均为 0（合计 0 条）**，用时约 **22 秒**。逐根：`H:\2` **0** / `H:\1` **0** / `H:\SFX` **0** / `H:\AMB` **0** / `H:\新下载` **0**。
- ⚠️ 过程说明（性能教训）：先用 Git Bash 的 `find -newermt` 时极慢（>12 分钟仍卡在 `H:\SFX`）—— MSYS 对每个条目单独 `stat`，在 12 万+ 条目 + 冷缓存下退化为分钟级；换成 Windows 原生枚举后约 22 秒完成，**两者结论一致**。此外**不要与 `dotnet test` 并发**（实测合并扫描 >17 分钟无输出）。

> 说明：本会话的测试全部落在 `E:\Temp` 与 `E:\WEN Sound Cleaner Data`，对正式库仅做**只读**校验，**未执行任何写入/移动/删除**。

---

## 十、回收站检查

用 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py`（按 `$I` 内嵌**原始路径**过滤归属，绝不清空整个回收站）：

| 阶段 | 结果 |
|------|------|
| 清理前 dry-run（`--since 2026-10-12`） | 命中本项目测试产物 **473** 条；未命中而跳过（用户文件等）**621** 条 |
| `--apply` | **已彻底删除 447 条；失败 0 条** |
| 清理后复查 dry-run | 命中本项目测试产物 **0 条**；跳过用户文件 **689** 条 |

⇒ 本轮 A-R2 产生的测试产物已清零；用户文件**一条未动**。

---

## 十一、测试产物清理记录

- **项目目录**：今天改动的非 `bin/obj` 文件**恰好 2 个**，即 §一 所列的两个源文件（21:05）。无 `__Probe*` / `*.orig` / `*.bak` / `*.rej` 残留；`grep REDCHECK` **0 命中**。
- **`E:\Temp\wb-api-probe`**（施工前 ACL 探针目录）：**已永久删除**（用 P/Invoke `FILE_FLAG_DELETE_ON_CLOSE` 姿势，未落回收站）。
- **`E:\Temp\h-scan-result.txt` / `E:\Temp\h-scan-ps.txt`**（本轮 §九 音效库扫描的中间结果文件）：**已永久删除**（`os.open(..., O_TEMPORARY)` 姿势，未落回收站）。
- **`E:\Temp` 下 4 个测试临时目录**（`WENSoundCleanerTests` 10 条 / `WENSoundCleanerUiTests` 4 条 / `WENSoundCleanerAudioTests` 0 条 / `WENSoundCleanerBenchmarks` 5 条）：经核实**均为历史遗留**（时间戳 2026-09-30 … 10-09，**非本次 A-R2 产生**）。按「不删除不确定归属的文件」原则 ⇒ **报告并保留，未动**。
- 探针残留的 `probe*.cs` 文件：**已清除**。

---

## 十二、Git 状态及是否存在未提交修改

- 本项目**没有 `.git` 目录**（只有 `.gitignore`）⇒ **无法提供 `git status`**。
- 因此以「**文件清单 + 逐处说明**」代替：本轮**唯一改动**即 §一 的 2 个文件，逐处说明见 §二（生产代码）与 §四（测试）。
- 不存在其他未提交修改（今天改动的非 `bin/obj` 文件只有这 2 个）。

---

## 十三、尚存问题及风险

1. **跨用户拒绝未在真实第二用户会话下实测**（见 §三 限制）。已用「读回真实 DACL」+「内核确实以 `UnauthorizedAccessException` 拒绝」两条真实验证替代，**未用假测试冒充**。该场景本机不可复现，标注为**未覆盖**。
2. **`Core` 679/680**：唯一失败 `TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry` 是**既有并行竞态**（单独运行通过、Core 测试项目不引用 App、Core 测试无 `DisableParallelization`），**与本轮改动无关**，按 §六 单独记录、**未擅自修复**。
3. **`pipeSecurity` 注入参数存在于生产签名中**：默认值安全（只授权当前用户），非空注入**仅测试使用**。若将来有人在生产路径传非空值，会削弱保护——目前生产唯一构造点（`SingleInstanceSession.CreateDefault`）不传。
4. **A-R1 遗留（本轮未动）**：`ListeningFault` 的「被置位」正向路径仍无测试覆盖（实测非法/超长管道名构造时都不抛 ⇒ 无法在不加人工注入点前提下确定性触发不可恢复异常）。
5. **设计保留项（非缺陷）**：跨【会话】多实例仍无保护（数据目录是机器级）；唤醒失败时第二实例**静默退出**（刻意保留）；`App.OnStartup`/`OnExit`/`_wakePending` 接线无自动化覆盖（App 不可实例化）。

---

## 附：本轮 A-R2 的边界（明确未做）

- 未开始 A-R3。
- 未重构任何其他模块。
- 未修改 `App.xaml.cs` / `TrayWindowCoordinator` / 托盘窗口生命周期 / 数据库 / 其他模块。
- 未新增 NuGet 依赖。
- 未跳过失败测试、未修改断言、未降低测试标准。
