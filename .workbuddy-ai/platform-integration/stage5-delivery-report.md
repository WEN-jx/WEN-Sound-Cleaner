# Stage 5 报告 — 测试、构建与交付清单

> 施工单第十节（11 项交付要求）、第九节（测试边界）、第十一节（工程规则）。
> 本报告是本次接入任务的**总交付索引**。

---

## 一、测试结果（实测）

| 测试集 | 基线 | 现在 | 结果 |
|--------|------|------|------|
| Core（`WENSoundCleaner.Tests`） | 700 | **732**（+32 接入测试） | ✅ 732/732 通过 |
| UI（`WENSoundCleaner.UiTests`） | 212 | **212** | ✅ 212/212 通过 |
| 构建（`WENSoundCleaner.slnx`） | 0 警告 0 错误 | 0 警告 0 错误 | ✅ |

### 1.1 新增的 32 项接入测试

| 文件 | 条数 | 覆盖 |
|------|------|------|
| `AssetIdentityTests.cs` | 12 | T1 身份生成、T2 移动身份保持、T3 内容身份、T8 迁移不变量、外键级联 |
| `EventPublishingTests.cs` | 7 | T4 事件发布（扫描 / 哈希）、T5 未接入时降级、默认配置关闭 |
| `TaskLoopTests.cs` | 13 | T6 任务闭环、授权闸门（默认拒绝 / 显式确认）、幂等键、取消、断线恢复、不支持类型、他人任务 |
| `PlatformTestDoubles.cs` | — | 测试替身（`RecordingEventSink` / `FakeTaskChannel` / 两个夹具） |
| `IntegrationEnvironment.cs` | — | 事件发布测试的运行环境 |

### 1.2 ⭐ RED-CHECK（撤掉修复确认测试变红）

| # | 临时改动 | 结果 | 判定 |
|---|----------|------|------|
| 1 | `PlatformTaskAuthorization.IsAllowed` → `return true` | 2 条变红：`DestructiveTask_WithoutAuthorization_...`、`Authorization_DefaultsToDenyDestructive` | ✅ 授权闸门确实被测 |
| 2 | 注释掉 `AudioScanService` 的 `PublishFileDiscovered` | 2 条变红：`Scan_PublishesFileDiscovered_...`、`Scan_DoesNotPublish_ForUnchangedFiles...` | ✅ 事件发布点确实被测 |

两次均恢复后重新全绿。

### 1.3 对 SOP T1–T8 的覆盖对照

| # | SOP 要求 | 本阶段状态 |
|---|----------|-----------|
| T1 | 身份生成（覆盖 / 唯一 / UUIDv7） | ✅ 已测（含 200 行全量 + 幂等） |
| T2 | 移动身份保持 | ✅ 已测（含「目标已有映射 ⇒ 拒绝」） |
| T3 | 内容身份 | ✅ 已测（含大小写归一、脏数据不抛、AssetId 不受影响） |
| T4 | 事件发布 | ⚠️ **部分**：验证了 Cleaner 侧「报告了什么」，**未**连真实 Platform 的事件表 |
| T5 | 降级 | ✅ 已测（NullSink 全 false、流程照跑、默认关闭） |
| T6 | 任务闭环 | ⚠️ **部分**：用**内存替身**验证了 Cleaner 侧闭环，**未**与真实 MockLibrary 端到端 |
| T7 | 性能回归 | ❌ **未做**（见 §四） |
| T8 | 迁移 | ✅ 已测（迁移不变量）+ 正式库副本全量验证 |

⚠️ T4 / T6 的「部分」是**如实标注**：施工单第九节明确本阶段不做三应用真实联合测试，
所以这两项**不得**写成「与 Platform 完成互通」。

---

## 二、11 项交付物对照

| # | 施工单要求 | 交付位置 | 状态 |
|---|-----------|----------|------|
| ① | Cleaner V1.0.0 基线保护报告 | `.workbuddy-ai/platform-integration/stage0-baseline-protection-report.md` | ✅ |
| ② | Platform 接入架构报告 | `.workbuddy-ai/platform-integration/stage1-integration-architecture.md` | ✅ |
| ③ | 数据库兼容和迁移报告 | `.workbuddy-ai/platform-integration/stage2-migration-report.md` | ✅ |
| ④ | 接入代码和 SDK 版本记录 | `stage1-integration-architecture.md` §5 + 本报告 §三 | ✅ |
| ⑤ | App Identity 和 Capability 声明 | 本报告 §三 | ✅ |
| ⑥ | 事件与任务适配器 | `src/WENSoundCleaner.Core/Platform/`（11 个文件） | ✅ |
| ⑦ | 单元测试和回归测试报告 | 本报告 §一 + `stage3-events-report.md` | ✅ |
| ⑧ | 数据保护报告 | `stage0-baseline-protection-report.md` §5 + `stage2-migration-report.md` §四 | ✅ |
| ⑨ | 构建结果 | 本报告 §一 | ✅ |
| ⑩ | 回滚说明 | `stage2-migration-report.md` §五 + 本报告 §五 | ✅ |
| ⑪ | 后续三产品联合测试所需接口清单 | 本报告 §六 | ✅ |

---

## 三、App Identity 与 Capability 声明

| 项 | 值 |
|----|-----|
| `ApplicationId` | `wen.sound-cleaner` |
| `DisplayName` | `WEN Sound Cleaner` |
| `Kind` | `ApplicationKind.SoundCleaner`（枚举值 0） |
| 客户端协议版本 | `1.0` |
| 管道名 | `WEN.Audio.Platform.v1`（`SdkOptions.PipeName` 默认值） |
| 传输 | Named Pipe + JSON-RPC 2.0（单行 JSON + `\n`，上限 16 MiB） |
| 能力声明 | `Scan`、`Hash`、`Move`、`Rename`、`Organize`、`Restore`、`AssetManagement`、`Search` |
| 默认启用状态 | **`Enabled = false`**（灰度开关） |

⭐ **能力声明的两个观察**（不是缺口，无需协议扩展）：

1. Platform 没有 `Delete` 能力枚举，但 `ReportOperation` 的授权语义是 `allowed.Any(...)` ——
   声明 `Organize` 即可报告 `Delete` 操作，无需扩展协议。
2. `Capability` 授权用「满足任意一个即可」语义，所以能力声明是**加法**不是**互斥**。

---

## 四、⚠️ T7 性能回归：**未做**，如实说明

SOP 要求「30 万行规模 Benchmarks 复跑，接入点开销 < 2%」。

**未做的理由（两条，都是硬约束）：**

1. **本机硬件不稳**：2026-10-09 诊断确认蓝屏根因 = 内存子系统在 DOCP/XMP 3600MHz 下不稳定（**硬件层**，非本项目代码）。
   项目既有纪律：内存问题处理前**不跑大规模磁盘 IO 测试**，期间的「通过/失败次数」不宜作强证据。
2. **接入路径默认不启用**：`Enabled = false` 时，所有事件发布点走的是 `NullPlatformEventSink`，
   每次调用只是一次「返回 false」——**没有队列、没有对象、没有 IO**。

**可以给出的、不依赖大规模 IO 的旁证：**

| 证据 | 数值 |
|------|------|
| 未接入时每次发布调用的代价 | 一次接口虚调用 + `return false`（`NullPlatformEventSink`） |
| 接入时的代价 | 一次 `Channel.TryWrite`（有界队列，`DropWrite` 满时丢弃并计数） |
| 队列容量 | 4096（`OutboundQueueCapacity`） |
| 队列满时的行为 | 丢弃 + `DroppedEventCount` 计数，**绝不阻塞扫描主循环** |
| 身份映射回填（53.7 万行，真实库副本实测） | 5.61 秒 / 95,813 行/秒（一次性） |

⇒ 结论：**接入对未启用的单机运行是零影响**（结构性保证，不是测出来的）；
启用后的开销**未经 30 万行规模实测**，不得标为通过。

---

## 五、回滚说明

### 5.1 不启用接入（默认状态）

`PlatformIntegrationOptions.Enabled` 保持 `false` 即可。此时：

- **一个 SDK 对象都不创建**；
- 所有事件出口是 `NullPlatformEventSink.Instance`；
- 所有任务路径不存在（网关为 null）；
- 单机运行与 V1.0.0 **逐字节一致**。

### 5.2 回到字节级 v2 结构

```sql
DROP TABLE IF EXISTS FileAssetMap;
PRAGMA user_version = 2;
```

安全：`FileAssetMap` 是纯派生表，三张核心表不引用它。详见 `stage2-migration-report.md` §五。

### 5.3 源码回退

⚠️ **本仓库没有 `.git`**。回退只能靠**文件级备份**，**不得伪造提交记录或版本标签**。

本次任务**新增**的文件（删掉即可回到 V1.0.0 行为）：

```
src/WENSoundCleaner.Core/Platform/               （整个目录，11 个文件）
tests/WENSoundCleaner.Tests/PlatformIntegration/ （整个目录，5 个文件）
tools/WENSoundCleaner.Benchmarks/AssetMapMigrationVerification.cs
```

**修改**的文件（需逐处还原，清单见 `stage3-events-report.md` §八）共 14 个源文件 + 4 个测试文件 + 1 个工具文件。

---

## 六、后续三产品联合测试所需接口清单

（施工单第十节第 ⑪ 项）

### 6.1 Cleaner → Platform（发布侧）

| 事件 | Platform 方法 | 状态 |
|------|---------------|------|
| 新文件发现 | `CreateAssetAsync(AssetDraft)` | ✅ 已有 |
| 位置变化（移动 / 重命名） | `UpdateAssetLocationAsync(...)` | ✅ 已有 |
| **哈希完成** | — | ❌ **需要新增**（协议有 `AssetHashUpdated` 事件，无公开方法） |
| **删除** | — | ❌ **需要新增**（协议有 `AssetDeleted` 事件，无公开方法） |
| **恢复** | — | ❌ **需要新增**（协议有 `AssetRestored` 事件，无公开方法） |
| **丢失 / 磁盘离线** | — | ❌ **需要新增** |
| 操作结果 | `ReportOperationStartedAsync` / `CompleteOperationAsync` | ✅ 已有 |

### 6.2 Platform → Cleaner（订阅侧）

| 能力 | 状态 |
|------|------|
| 任务创建通知（`TaskCreated`） | ✅ 已有 |
| 任务取消通知（`TaskCancelled`） | ✅ 已有 |
| 任务状态变更通知 | ✅ 已有 |
| 断线后游标补拉（`GetMaxSequence` / 游标） | ✅ 已有（Cleaner 侧**尚未**实现补偿重放） |

### 6.3 联合测试前必须由 Platform 侧确认的事项

1. 上表 4 个「需要新增」的发送方法是否纳入 Platform 1.0 冻结范围；
2. `AssetDraft` 是否可能开放 `assetId` 由客户端指定（当前**不可**，见 `stage2-migration-report.md` §2.2）；
3. 三产品联调时的 `ApplicationId` 与 `Kind` 注册流程。

---

## 七、工程规则遵守情况（施工单第十一节）

| 规则 | 遵守情况 |
|------|----------|
| 只修改 Cleaner 项目及必要的独立接入测试文件 | ✅ |
| 不修改 Library | ✅ 未触碰 |
| 不修改 Audio Bus | ✅ 未触碰 |
| 不擅自修改 Platform 1.0 冻结协议 | ✅ **一行未改**（缺口只记录 + 提方案） |
| 每个测试结束后清理临时文件 | ✅ 全部走 `TempDatabase` / `TempDirectory`，`Dispose` 用 `RealDelete` |
| 不触碰用户原有回收站内容 | ✅ 未做任何回收站操作 |
| 不确定是否属于测试垃圾的文件必须保留 | ✅ `.workbuddy-ai/tmp/` 未动 |

---

## 八、⭐ 明确**未**完成 / 未验证的事项（不得标为通过）

1. ❌ **未做三应用真实联合测试**（施工单第九节明确本阶段不做）。
2. ❌ **未与真实 Platform Host 联调** —— `PlatformGateway` 的连接 / 订阅 / 任务循环全部只经过编译验证与替身测试。
3. ❌ **T7 性能回归未做**（理由见 §四）。
4. ❌ **4 个协议缺口未补** —— 哈希 / 删除 / 恢复 / 丢失事件无法上报 Platform。
5. ❌ **真实库仍是 v2** —— 迁移只在副本上验证过；首次启用接入时才会真的迁移。
6. ❌ **界面上没有**「任务等待授权」的确认入口（破坏性任务会停在 `WaitingForUser`）。
7. ⚠️ `PlatformGateway` 的重连 / 退避逻辑**未经真实断线场景验证**。
8. ⚠️ 事件订阅的**补偿重放**（`GetMaxSequence` 游标补拉）**未实现**。
