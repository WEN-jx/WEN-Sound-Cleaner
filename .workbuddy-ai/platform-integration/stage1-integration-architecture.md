# Stage 1 — Platform SDK 接入方案与最小兼容层

> 交付物：施工单交付要求第 2 项《Platform 接入架构报告》（本文件）+ 第 4 项《接入代码和 SDK 版本记录》
> 日期：2026-10-13 ｜ 状态：**已完成，编译 0 警告 0 错误**

---

## 1. 决策 1：引用方式 —— ProjectReference 直连 Platform 真实源码

### 决定

`src/WENSoundCleaner.Core/WENSoundCleaner.Core.csproj` 增加：

```xml
<ProjectReference Include="..\..\..\2026-10-12-21-01-52\WEN-Audio-Platform\src\WEN.Audio.SDK\WEN.Audio.SDK.csproj" />
```

（`WEN.Audio.SDK` 自身 ProjectReference `WEN.Audio.Contracts`，契约随之传递引入。）

### 理由

| # | 理由 |
|---|---|
| 1 | 施工单第三节：「**不得凭空设计接口**」。ProjectReference 保证 Cleaner 编译期看到的就是 Platform 当前的真实契约。 |
| 2 | 契约是**冻结**的（ADR-008/010）。直接引用意味着 Platform 若破坏契约，Cleaner **立刻编译失败** —— 协议破坏在编译期暴露，而不是运行时静默出错。 |
| 3 | **零新增 NuGet**：SDK 与 Contracts 只用 .NET 共享框架。 |
| 4 | **无 TFM 冲突**：Contracts/SDK 与 Cleaner Core/Tests/Benchmarks 都是 `net10.0`。 |

### 已否决的替代方案

| 方案 | 否决理由 |
|---|---|
| 复制 SDK/Contracts 源码进 Cleaner | 会造成**契约分叉**：Platform 改了协议，Cleaner 手里的副本不会变，最坏情况是运行时才暴露。直接违背「不得凭空设计接口」与「不擅自修改冻结协议」。 |
| 引用手工编译的 DLL | 契约版本靠人工同步，容易漂移；且丢失编译期类型检查。 |
| 把 SDK 打包成本地 NuGet | 增加构建步骤，收益不抵成本（本任务只接一个应用）。 |

### 已知代价（如实登记）

⚠️ **构建期耦合**：Platform 源码目录（`E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\`）移动或删除 ⇒ Cleaner **无法编译**。

⚠️ **运行期无此耦合**：Host 不在时全部接入功能静默降级，Cleaner 单机功能与 V1.0.0 **完全一致**。这一点由 `PlatformGateway` 的降级设计保证，并由 Stage 5 的 T5 测试验证。

---

## 2. 决策 2：代码落点

遵循 Platform 侧施工单第 0 节建议：**新增代码全部放 `src/WENSoundCleaner.Core/Platform/`**（新目录）。

| 文件 | 职责 | 阶段 |
|---|---|---|
| `PlatformIntegrationOptions.cs` | 配置 + 能力声明 | Stage 1 ✅ |
| `IPlatformLogger.cs` | 接入层日志出口（Core 原无日志抽象） | Stage 1 ✅ |
| `IPlatformGateway.cs` | 网关接口（Cleaner 侧唯一 Platform 入口） | Stage 1 ✅ |
| `PlatformGateway.cs` | 网关实现（连接/降级/状态） | Stage 1 ✅ |
| `FileAssetMapStore.cs` | 身份映射表读写 | Stage 2 |
| `AssetIdentity.cs` | Content ID 规范串等身份工具 | Stage 2 |
| `EventPublisher.cs` | 事件发布队列 + 载荷构造 | Stage 3 |
| `TaskExecutor.cs` | 接单 + 执行 + 回报 | Stage 4 |

**分层**：`App`（WPF）→ `Core.Platform`（本层）→ `WEN.Audio.SDK` → `WEN.Audio.Contracts`。
`Core` 的其它模块（Scanner / Files / Cleanup…）**只通过 `IPlatformGateway` 与本层交互**，不认识 SDK。

---

## 3. 决策 3：能力声明

```csharp
Scan, Hash, Move, Rename, Organize, Restore, AssetManagement, Search
```

依据 `WEN.Audio.Security/Security.cs` 的 `AuthorizationService.Requirements`（Platform 真实映射表），逐项对照 Cleaner 真实具备的功能。

| Cleaner 用到的 Platform 方法 | 要求的能力 | Cleaner 声明 |
|---|---|---|
| `CreateAsset` / `CreateAssetVersion` | AssetManagement | ✅ AssetManagement |
| `UpdateAssetLocation` | Rename / Organize / Move / AssetManagement | ✅ Move + Rename + Organize |
| `ReportOperation` | Organize / AssetManagement / Scan / Hash / Move / Rename / Restore | ✅ 全部覆盖 |
| `SearchAssets` | Search / AssetManagement | ✅ Search |
| `CreateTask` | Organize / AssetManagement | ✅ Organize |
| `AcceptTask`/`UpdateTaskStatus`/`CompleteTask`/`FailTask`/`ListPendingTasks` | **无需能力**（仅要求已注册） | — |
| `SubscribeEvents` / `AcknowledgeEvent` | **无需能力** | — |

### ⭐ 协议观察（不是缺口，无需扩展）

Platform 的 `Capability` 枚举**没有 `Delete`**，而 Cleaner 确实会把文件送进回收站。

但 `ReportOperation` 的授权判定是：

```csharp
// Security.cs:125
if (!allowed.Any(c => session.Capabilities.Contains(c)))
    throw new PlatformException(ErrorCodes.CapabilityDenied, ...);
```

即 **`Any` 语义（满足任意一个即可）**，且其授权列表 `[Organize, AssetManagement, Scan, Hash, Move, Rename, Restore]` 已包含 `Organize`。

⇒ 声明 `Organize` 即可报告 `OperationType.Delete`。**不需要任何协议扩展。**
此观察按施工单第十一节要求「先记录问题、提出最小兼容方案」登记于此，**未修改 Platform 任何代码**。

---

## 4. 决策 4：降级语义（Cleaner 产品独立性）

| 场景 | 行为 |
|---|---|
| `Enabled == false`（默认） | 连 SDK 对象都不创建；`TryConnectAsync` 返回 false；**零副作用** |
| Host 未启动 | 连接超时 → 记 Warn 日志 → 状态 `Unavailable` → 返回 false |
| 注册/兼容性检查失败 | 同上（`PlatformCallException` 一并吞掉） |
| 连接中途断开 | 状态回到 `Disconnected`；后续发布返回 false |
| 任何内部异常 | 记日志后吞掉，**绝不冒泡到调用方（尤其 UI 线程）** |

`PlatformGateway` 的全部公开方法满足「不抛」约束，接口注释已把它写成铁律。

---

## 5. SDK 版本记录

| 项 | 值 |
|---|---|
| Platform 项目 | `WEN Audio Platform 1.0` |
| 位置 | `E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\` |
| `Directory.Build.props` Version | `1.0.0` |
| 协议版本 | `1.0` |
| 事件 Schema 版本 | `1.0` |
| 资产 / 任务 Schema 版本 | `1.0` / `1.0` |
| 引用方式 | ProjectReference（`WEN.Audio.SDK` → `WEN.Audio.Contracts`） |
| 引用文件 | `src/WEN.Audio.SDK/PlatformClient.cs`(307 行)、`PipeTransport.cs`(243 行)、`SdkOptions.cs`(31 行) |
| 契约文件 | `src/WEN.Audio.Contracts/`（9 文件） |
| 管道名 | `WEN.Audio.Platform.v1` |
| Platform 侧测试状态 | 99/99 通过，E2E `TestRunner all` EXIT=0（Platform 侧记载） |

---

## 6. Stage 1 验收

| 项 | 结果 |
|---|---|
| Core 引用 Platform SDK | ✅ |
| 解决方案构建 | ✅ **0 警告 0 错误** |
| 未启用时零副作用 | ✅ 代码路径保证（`Enabled` 判断在建 SDK 对象之前） |
| 降级不抛 | ✅ 全部 catch + 日志 |
| 未实现成员诚实标注 | ✅ 返回 false + 日志，不假装成功 |
| Cleaner 现有功能受影响 | ❌ 无（纯新增文件 + 1 处 csproj 引用） |

⇒ **Stage 1 通过，进入 Stage 2。**
