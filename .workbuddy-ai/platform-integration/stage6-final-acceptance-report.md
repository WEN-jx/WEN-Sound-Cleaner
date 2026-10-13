# Stage 6 最终验收报告

> 工单：`WEN Sound Cleaner — Stage 6 正式施工授权`
> 报告日期：2026-10-13
> 结论：**Stage 6（6-A / 6-B / 6-C / 6-D / 6-E + §五）全部完成，可以进入下一阶段评审。**
> 本报告按工单自身的章节组织为 **15 项验收条目**。

---

## 1. 基线保护：真实库零污染 ✅

| 项 | 基线值 | 本次复核 | 结论 |
|---|---|---|---|
| 文件大小 | `372,097,024 B` | `372,097,024 B` | ✅ 一致 |
| `user_version` | `2` | `2` | ✅ 未迁移 |
| 用户表 | 3（`Libraries`/`Files`/`Operations`） | 3 | ✅ 一致 |
| 索引 | 7 | 7 | ✅ 一致 |
| 行数 | `5 / 537,953 / 142` | `5 / 537,953 / 142` | ✅ 一致 |
| SHA-256 | `675ebc9bd8ab07bcf0701cefe5cee4131c4a98ec624e39e4ac1cf30915c9f17e` | 同左 | ✅ **逐字节一致** |

* 全部测试只用 `TempDatabase` / `TempDirectory`（构造函数带安全网，拦真实库路径）。
* 真实音效库 `H:\2`、`H:\1`、`H:\SFX`、`H:\AMB`、`H:\新下载` 全程未被读写。
* 校验方式：`.workbuddy-ai/tools/check-real-db.py`（`mode=ro`）+ `sha256sum`。

## 2. 阶段 Git 纪律 ✅

自基线提交 `5b4d8534eaf251fffbd36dbc8595b619527aa191` 起，本阶段新增提交：

| 提交 | 内容 |
|---|---|
| `2d239fc` | Stage 6-A：生产启动接线（R1） |
| `46eaf71` | Stage 6-B：WaitingForUser 授权闭环（R2） |
| `8702e18` | Stage 6-C：用户授权 UI |
| `29ca12e` | Stage 6-D：可靠性修复 R3/R4/R5/R6 + 竞态修复 |
| `483a803` | Stage 6-E：整阶段验收套件 |
| `9a0063c` | 项目记忆整理（文档） |
| `b30329e` `f24773f` `d395547` `95752b3` `956a7ca` | Stage 6-PRE Git 基线建立 |

* **基线提交未被 amend**（`git log` 可见其仍为根提交）。
* 每次提交前均执行：
  `git diff --cached --name-only | grep -Ei "\.db$|/bin/|/obj/|dist/|\.ico$|\.exe$"` → 每次均返回空。
* 本阶段**未触碰**任何其他项目的 Git 仓库（Platform 目录本身就不是 Git 仓库）。

## 3. 构建与测试总览 ✅

| 项 | 结果 |
|---|---|
| `dotnet build WENSoundCleaner.slnx` | **0 警告 0 错误** |
| Core 测试 | **797 通过 / 0 失败**（连续 3 轮全绿） |
| UI 测试 | **238 通过 / 0 失败** |
| 本阶段新增测试 | **91 项** |
| 可发现用例数（`--list-tests`，已扣除「测试运行」标题行） | Core **797** / UI **238** —— 与执行数一致 |

> ⚠️ **一次无法复现的计数观测（如实记录）**：在收尾验证中有一次
> `dotnet test --no-build` 报告 UI 为 **235**（少于 238，且 `已跳过: 0`）。
> 随后 6 次复现（含原始命令顺序、含强制重建）**全部为 238**，
> `--list-tests` 的独立计数也是 238。该次异常**未定位到原因**，
> 不做任何「已解释」的结论；记录在此以免日后被当成从未发生过。
> 取数建议：以**带构建**的 `dotnet test` 结果或 `--list-tests` 计数为准。

各子阶段增量：

| 子阶段 | Core | UI | 新增 |
|---|---|---|---|
| 施工前 | 732 | 212 | — |
| 6-A | 742 | 221 | 19 |
| 6-B | 760 | 221 | 18 |
| 6-C | 760 | 238 | 17 |
| 6-D | 776 | 238 | 16 |
| 6-E | 797 | 238 | 21 |

## 4. Stage 6-A：生产启动接线（解决 R1）✅

* 落盘开关 `Database\platform-settings.json`（`PlatformSettings` / `PlatformSettingsStore`）：
  **默认关闭**；文件不存在 / 损坏 / 空 / 缺字段一律等于关闭；只有明确写 `true` 才启用。
* `AppServices.CreateDefault()` 读它；未启用时 `Platform` 为 `null` —— 一个 SDK 对象都不建。
* `ApplicationExitCoordinator` 增加第 4 个可选参数（`IAsyncDisposable? platform`），
  有界 `5s` 释放，关闭路径不被 Platform 拖住。
* 产出：`PlatformSettingsTests`（10）+ `PlatformStartupWiringTests`（9）。
* RED-CHECK：2 项。

## 5. Stage 6-B：WaitingForUser 授权闭环（解决 R2）✅

* 待授权任务**落盘**（`PlatformAwaitingStore`，原子替换、任何异常都不抛）；
  进程重启后仍可读出，**未连接时也读得出来**。
* `ApproveAsync`：重读 Platform 任务 → 确认仍是 `WaitingForUser` → 移出清单 →
  注入 `confirmed: true`（**只改本地副本，参数从不回传给 Platform**）→
  复用**同一条**执行路径 `ExecuteAcceptedTaskAsync`。
* `RejectAsync`：回写 `Cancelled`；**回写失败则保留清单条目**（绝不「本地删掉就当没发生」）。
* `ReconcileAwaitingAsync` 启动对账：`Running` ⇒ `Interrupted` → `Recoverable`，**绝不重跑**。
* **没有依赖不存在的 `ListTasksByStatus`** —— 用的是 `ListPendingTasks` + `GetTask`。
* 产出：`PlatformAuthorizationTests`（18）。RED-CHECK：3 轮共 5 项。

## 6. Stage 6-C：用户授权 UI ✅

* 复用 `TaskCenterPanel` 与既有导航，**顶层 Grid 仍是 4 行**
  （由 `MainWindow_TopLevelGridStillHasExactlyFourRows` 钉住）。
* 每条显示：来源应用 / 任务 ID（短 ID + ToolTip 全 ID）/ 操作类型 / 源路径 /
  目标路径 / 风险说明 / 执行状态。
* ⭐ 点「批准并执行」**只进入二次确认，不执行任何东西**；再点「确认执行」才动文件。
* ⭐ 用户决定前状态文字是「等待你的决定（尚未执行任何文件操作）」——
  绝不出现「已完成」。
* ⭐ **未使用 CheckBox**（禁止默认勾选批准）。
* ⭐ 未接入时 `ShowSection` 恒 `false`，界面上一个像素都不多 ——
  即使磁盘上留着待授权清单也不显示。
* 产出：`PlatformAuthorizationUiTests`（17）。RED-CHECK：4 项。

## 7. Stage 6-D：可靠性修复 R3 / R4 / R5 / R6 ✅

### R5 状态机与文档实现一致（最严重的一条）

原实现把「不支持的任务类型」直接从 `Accepted` 推到 `Failed` ——
这在 Platform 上是**非法**转换（`TasksModel.cs:105`），会被 `TaskStateIllegal` 拒绝，
于是任务永远卡在 `Accepted`：`ListPendingTasks` 只看 `Created`/`Pending` ⇒ 它从此消失；
本地账本那一轮又已销账 ⇒ 断线恢复也覆盖不到。**永久卡死，全程不报错。**

* 新增 `FailSafelyAsync`：先读当前状态；终态则什么都不做；否则**先经 `Running`** 再 `Fail`。
* `ExecuteAcceptedTaskAsync` 只从 `Running` 出发去 `Completed`；
  **绝不出现 `WaitingForUser → Completed`**。

### R3 断线重连

* 新增 `StartConnectSupervisor()` / `SuperviseAsync`：后台监督循环，指数退避
  （`ReconnectBackoffMs` 起、封顶 `ReconnectBackoffMaxMs`），已连着时只做低频健康检查。
* 重连时先释放旧客户端、**重建事件订阅与接单循环** ——
  否则会拿着已释放的客户端收发消息（表现为「连上了但收不到任何东西」）。
* `NextReconnectDelay` 抽成纯函数，退避封顶可被确定性断言。
* **非阻塞**；未启用时一个后台任务都不起。

### R6 接单幂等

* 新增 `TryAcceptAsync`：接单失败后**重读任务状态**区分三种形态 ——
  ① 请求没到（仍可接手，重试）② Platform 已接单但响应丢失（**按已接单继续**）
  ③ 已终态（跳过）；**绝不在 `Running` 上重跑**。
* 账本提前到**接单之前**写：原先在接单成功之后写，中间那半秒进程被杀就是一个谁也不知道的死局。

### R4 等待授权的任务被取消

* `RequestCancel` 把被取消的任务从待授权清单移除。

## 8. Stage 6-D 附带修复：批准与「轮询收尾」的竞态 ✅

**这是施工过程中由新测试暴露出来的一条 Stage 6-B 遗留缺陷。**

轮询循环把任务推进到 `WaitingForUser` 后仍持有「正在处理」互斥，要到 `finally` 才释放；
而界面一看到清单有条目就允许点击。用户恰好在这个窗口点「批准」时，旧实现会因为互斥被占
而**直接返回「已批准但没执行」**，同时清单条目已被移走 ⇒ 任务在 Platform 上永远停在
`WaitingForUser`、本地也再无人知晓 —— 正是 R2 换了个样子回来。

* 现象：`PlatformAuthorizationTests.Approve_ExecutesTheTask_AndMovesTheFile` 等用例
  **约 1/3 概率随机失败**（修复前实测）。
* 修复：「正在处理」从纯互斥升级为**带交接信号**（`TaskCompletionSource`）；
  `ApproveAsync` / `RejectAsync` 先等当前这一轮处理彻底结束，再读状态、再执行。
* ⚠️ 用信号量而不是 `Thread.Sleep` —— 这里等的是一个**状态**，不是一个时长。
* 新增一条**确定性**回归测试（用日志钩子把循环钉在窗口里，判据是「批准必须还没返回」），
  不靠 sleep 猜时序。
* 修复后：Core 连续 5 轮 776 全绿。

## 9. Stage 6-E：整阶段验收 ✅

新增 `PlatformStage6AcceptanceTests`，**21 项**，每条挂着它守的 §三 硬约束编号：

| 组 | 项数 | 覆盖 |
|---|---|---|
| C1 / C2 | 2 | 默认关闭；开关落盘的六种形态 |
| C3 / C4 | 2 | 未启用不连；离线不阻塞本地、不抛、不卡启动 |
| C5 / C6 | 4 | 授权闸门；未授权 ≠ 失败；拒绝如实回写 |
| C7 | 1 | 重启不自动接受待授权任务 |
| C8 | 3 | 批准前重查目标路径 / 源文件 / Platform 当前状态 |
| C9 | 3 | 崩溃恢复不重跑、不报失败、不报完成 |
| C10 | 2 | 协议常量与能力声明冻结 |
| 端到端旅程 | 3 | 未连接可见不可执行；完整批准链路恰好一次；取消即消失 |

## 10. RED-CHECK 总表 ✅

**共 21 项，各自精确变红后已全部恢复**（`grep RED-CHECK src/` 无残留）。

| 子阶段 | 项数 | 代表性项目 |
|---|---|---|
| 6-A | 2 | 未启用时的启动路径 |
| 6-B | 5 | 待授权落盘 / 批准唯一路径 / 拒绝回写 |
| 6-C | 4 | 二次确认 / 状态文案 / 徽标 / 行对象复用 |
| 6-D | 6 | ①`FailSafelyAsync` 先经 Running ②账本顺序 ③退避重试 ④接单响应丢失 ⑤取消移出清单 ⑥交接等待 |
| 6-E | 4 | ⑦配置读失败≠启用 ⑧授权闸门 ⑨批准前核对状态 ⑩拒绝回写 Cancelled |

> ⚠️ 施工中记录到一条教训：**一个「变红了」的 RED-CHECK 本身也可能是假证据** ——
> 必须确认变红的原因正是被撤掉的那一行（曾出现过「只在行尾加注释、语句仍在执行」的假红）。

## 11. §三 十条产品与安全硬约束：逐条结论 ✅

| # | 约束 | 结论 | 主要证据 |
|---|---|---|---|
| ① | Platform 集成默认关闭 | ✅ | `PlatformSettings` 默认 false；六形态测试；`ConnectAttempts == 0` |
| ② | 默认关闭时保持原有单机行为 | ✅ | 未启用时 `Platform` 为 `null`，不建任何 SDK 对象；Core/UI 全量测试通过 |
| ③ | 用户未明确启用时不得连接真实 Host | ✅ | 只有 `"enabled": true` 才启用；未启用时 `TryConnectAsync` 在创建任何 SDK 对象前返回 |
| ④ | 离线 / 失败 / 版本不兼容不得阻塞本地功能 | ✅ | `TryConnectAsync` 契约「绝不抛」；监督循环后台运行，启动调用 < 1 秒 |
| ⑤ | 外部任务涉及文件操作必须经本地授权 | ✅ | `PlatformTaskAuthorization.Default` 默认拒绝破坏性任务 |
| ⑥ | 未授权前禁止执行任何文件操作 | ✅ | 授权检查排在执行之前；`WaitingForUser` 时文件原地不动、连操作登记都不发生 |
| ⑦ | 禁止启动时自动接受待授权任务 | ✅ | `C7_Restart_DoesNotAutoAcceptATaskThatWasWaitingForUser` |
| ⑧ | 等待授权期间必须重新检查源文件与目标路径 | ✅ | `ApproveAsync` 重读 Platform；`FileMoveWorkflow.BuildPlan` 重新校验磁盘；3 项 C8 测试 |
| ⑨ | 崩溃恢复不得自动重跑可能已执行过的文件操作 | ✅ | 恢复只做状态迁移（`Interrupted → Recoverable`），不重跑；3 项 C9 测试 |
| ⑩ | Platform 1.0 公共协议保持冻结 | ✅ | 未修改 Platform 任何文件；四个无发送点的事件仍只记日志，未擅自实现 |

## 12. §五 跨仓库 SDK 依赖问题 ✅

**采用「路径参数化 + 本机覆盖文件（不入库）+ 明确失败提示」。** 详见
`.workbuddy-ai/platform-integration/stage6-e-cross-repo-dependency.md`。

* 解析优先级：① MSBuild 属性 → ② 环境变量 `WEN_AUDIO_PLATFORM_ROOT` →
  ③ `platform-dependency.local.props`（**不进版本控制**）→ ④ 同级目录约定 `..\WEN-Audio-Platform`。
* 仓库里**不存在**任何机器专属绝对路径或带时间戳的临时目录。
* 解析失败报 `WENPLATFORM001` / `WENPLATFORM002`，直接列出四条可选做法。
* **四条成功路径 + 一条失败路径均已实测**。
* 明确否决的三个方案及理由（子模块 / NuGet 包 / stub 兜底）已逐条记录 ——
  其中「子模块」在当前条件下**不可能**：本机 Platform 目录**不是 Git 仓库**、无任何远端。
* 全新克隆的构建前置条件已写进 `README.md` 第四节。

## 13. §六 禁止事项 11 条：自查 ✅

| # | 禁止事项 | 结论 | 证据 |
|---|---|---|---|
| 1 | 修改 Platform 1.0 公共协议 | ✅ 未做 | Platform 源码树最新文件修改时间 `2026-10-13 14:37`，Stage 6 施工自 `15:01` 起，全程未写入 |
| 2 | 修改 Cleaner 真实库结构 | ✅ 未做 | `user_version=2`、3 表、7 索引、SHA-256 全部未变；未做任何迁移 |
| 3 | 删除或移动真实音效文件 | ✅ 未做 | 全部测试在 `E:\Temp` 临时目录内 |
| 4 | 自动接受外部任务 | ✅ 未做 | 默认拒绝 + 第二道 `confirmed` 闸门；C5/C6/C7 验证 |
| 5 | 把 Mock 测试描述为真实三应用联合测试 | ✅ 未做 | 所有测试文件与报告均明确标注「只用内存替身通道」 |
| 6 | 擅自实现四个尚不存在的资产事件协议 | ✅ 未做 | `AssetHashUpdated`/`AssetDeleted`/`AssetRestored`/`AssetRenamed` 仍只在网关记日志 |
| 7 | 擅自开展 30 万行性能优化 | ✅ 未做 | 未运行任何 `--mode realdb` 基准 |
| 8 | 将 Audio Bus / Sound Library 业务代码并入 Cleaner | ✅ 未做 | 未新增任何跨项目业务代码 |
| 9 | 修改其他项目 Git 仓库或提交 | ✅ 未做 | 只提交了 Cleaner 自身仓库；Platform 目录无 `.git` |
| 10 | 擅自删除 `.workbuddy-ai/tmp/` | ✅ 未做 | 目录仍在（26 MB，`list-C.txt` 等 09-29/09-30 取证产物保留） |
| 11 | 为通过测试而弱化安全校验 | ✅ 未做 | 未删测试、未放宽阈值、未加 `#pragma warning disable`；反而修好了一条静默丢失缺陷 |

## 14. 未验证项与已知限制 ⚠️

**不得把以下任何一项标为「已通过」：**

1. **与真实 Platform 的互通** —— 本阶段全部测试使用内存替身通道，
   只能证明 Cleaner 这一侧自洽。**三应用联合测试不在 Stage 6 范围内**（§九）。
2. **真实 Host 的断线重连**（R3）—— 只验证了退避序列、幂等、非阻塞、
   以及「未启用时零动作」；未对真实 Host 做过拔线/重启演练。
3. **Platform 版本不兼容时的行为** —— 依赖 SDK 内部 `CheckCompatibility`，
   本阶段未构造版本不匹配的真实场景。
4. **跨 Windows 用户 ACL 拒绝**、**运行中拔盘**、**长时间浸泡测试** ——
   与 V1 封板时相同，仍未验证。
5. **真实 58.4 万条目完整扫描耗时** —— 仍未验证（与 Stage 6 无关）。
6. **本机硬件不稳** —— 2026-10-09 诊断根因是内存子系统在 DOCP/XMP 3600MHz 下不稳定
   （硬件层）。期间的「通过/失败次数」不宜作强证据。
7. **回收站中有 3941 条本项目测试临时产物**（跑测试的正常副产物，
   由安全软件挂钩删除 API 造成）。项目自带 `clean-recycle-test-artifacts.py`
   （默认 dry-run），本阶段**未擅自清理**。

## 15. 结论与下一步 ⏸️

* Stage 6 的全部施工范围（6-A / 6-B / 6-C / 6-D / 6-E + §五）**已完成并自验通过**；
* 工单 §三 的十条硬约束**逐条成立**；§六 的十一条禁止事项**逐条未违反**；
* 真实库与 Platform 1.0 **均未被触碰**；
* **⏸️ 按工单 §九，Stage 6 完成后立即停止：**
  * 不自动开始 Stage 7；
  * 不自动开展三应用联合测试；
  * 等待用户审阅本报告并明确授权下一阶段。
