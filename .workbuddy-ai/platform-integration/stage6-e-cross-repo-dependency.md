# Stage 6 §五 · 跨仓库 SDK 依赖问题调查报告与方案

> 工单：`WEN Sound Cleaner — Stage 6 正式施工授权` §五
> 结论：**采用「路径参数化 + 本机覆盖文件（不入库）+ 明确失败提示」**。
> 已实施、已实测四条解析路径。方案不改 Platform、不复制源码、不合并仓库、不硬编码本机路径。

---

## 1. 问题陈述

Cleaner 的 `src/WENSoundCleaner.Core/WENSoundCleaner.Core.csproj` 在**编译期**直接
`ProjectReference` 引用了 Platform 的真实 SDK 源码工程：

```xml
<ProjectReference Include="..\..\..\2026-10-12-21-01-52\WEN-Audio-Platform\src\WEN.Audio.SDK\WEN.Audio.SDK.csproj" />
```

这条路径**相对**指向一个带时间戳的 agent 工作目录 —— 也就是说：

* 在**本机**能编译（路径恰好存在）；
* 在**任何一份全新克隆**上都编译不了，而且报错是 MSBuild 那句
  「找不到 …WEN.Audio.SDK.csproj」，看不出「该去哪里拿 Platform」。

工单把它列为必须在 Stage 6 内解决的问题。

### 为什么当初要直接引用源码（而不是复制一份契约）

这不是随手写的，Stage 1 决策记录里给了三条理由，本阶段复核后认为仍然成立：

1. 施工单要求「必须读取 Platform 的真实源码、SDK、Contracts 和正式协议」；
2. 契约是**冻结**的（ADR-008/010）。直接引用意味着 Platform 一旦改了契约，
   Cleaner **立刻编译失败** —— 协议破坏在编译期暴露，而不是运行时变成一个静默错误；
3. 不新增任何 NuGet 包（SDK 与 Contracts 只用 .NET 共享框架）。

⇒ **目标不是取消这个引用，而是让「路径从哪来」变成一个可配置、可诊断的问题。**

---

## 2. 现状取证

| 项 | 实测结果 |
|---|---|
| 引用的工程 | `WEN.Audio.SDK.csproj`（同时带出 `WEN.Audio.Contracts`） |
| 目标框架 | Platform `Contracts` / `SDK` = `net10.0`，与 Cleaner `Core` 一致 ⇒ **零跨 TFM 适配成本** |
| Platform 版本 | `1.0.0` |
| 新增 NuGet 依赖 | **0 个** |
| Platform 源码是否为 Git 仓库 | ❌ **不是** —— 该目录下没有 `.git`，`git remote -v` 直接报 `not a git repository` |
| 运行期依赖 | **无** —— Host 不在时接入功能整体静默降级，单机行为与 V1.0.0 逐字节一致 |

最后一条很关键：**耦合只发生在构建期**，运行期没有任何依赖。

---

## 3. 工单给的约束

* 不复制 Platform 源码；
* 不合并 Git 仓库；
* 不修改 Platform 1.0；
* 不硬编码本机临时路径；
* 新方案必须说明**全新克隆后的构建前置条件**。

---

## 4. 候选方案逐条评估

### 方案 A：Git Submodule ❌

**不可行（当前条件下）**。取证已经说明：本机这份 Platform 源码目录**根本不是 Git 仓库**，
既没有 `.git`，也没有任何可用远端可以 `clone`。

即便有远端，这个方案也不合适：submodule 会把 Platform 的**某一个提交**钉进
Cleaner 的 gitlink。而 Platform 是**独立维护的公共基础设施**，
「升级 Platform」不应该变成「Cleaner 侧改一个 gitlink 的人工操作」，
更不该让 Cleaner 的构建锁死在某个具体提交上。

> 登记为**将来可选**：等 Platform 提供官方远端与版本标签之后，
> 方案 A 或方案 B 才是正解。当前不具备条件。

### 方案 B：把 Platform 打成 `.nupkg` 放进仓库 / 本地源 ❌

* **违反 §七**：`.nupkg` 是构建产物，禁止纳入提交；
* 打包动作天然属于 Platform 侧。Cleaner 单方面打包会造出一个「只有本机有」的包；
* 更本质的问题：**包里的契约可能与 Platform 源码漂移** ——
  这恰恰是 `ProjectReference` 想避免的最难查的一类问题（编译期不再暴露协议破坏）。

> 同样登记为**将来可选**：Platform 官方发布 NuGet 之后，这是最干净的形态。

### 方案 C：路径参数化 + 本机覆盖 + 明确失败 ✅ **采用**

见 §5。

### 方案 D：没有 Platform 源码时用 stub / 条件编译兜底 ❌

这等于**自己写一份契约副本**（或让编译器看不见契约），直接违反「不复制 Platform 源码」，
而且会让 §1 里第 2 条那个最重要的性质失效：
**协议一旦被破坏，Cleaner 不再编译失败，而是安静地继续构建。**

⇒ **明确否决**，理由记录在此，避免以后有人重新提出。

### 方案 E：复制 Platform 源码进 Cleaner ❌

施工单明确禁止。而且复制之后就是第二份会漂移的契约。

---

## 5. 采用方案：路径参数化

### 5.1 解析优先级

新增仓库根 `Directory.Build.props`，按下面的顺序解析 `WenAudioPlatformRoot`：

| 顺序 | 来源 | 用途 |
|---|---|---|
| ① | MSBuild 属性 `WenAudioPlatformRoot` | CI / 一次性构建：`dotnet build -p:WenAudioPlatformRoot=<根>` |
| ② | 环境变量 `WEN_AUDIO_PLATFORM_ROOT` | 开发机一次性设置 |
| ③ | `platform-dependency.local.props` | **本机覆盖，不进版本控制** |
| ④ | 路径约定 `..\WEN-Audio-Platform`（以及再上一级 `..\..\WEN-Audio-Platform`） | **与机器无关的默认约定** |

解析出根之后，工程路径固定为
`<根>\src\WEN.Audio.SDK\WEN.Audio.SDK.csproj`（`WenAudioPlatformSdkProject`）。

`Core.csproj` 里现在写的是 `$(WenAudioPlatformSdkProject)` —— **仓库里不存在任何
机器专属的绝对路径，也没有任何带时间戳的临时目录。**

### 5.2 解析失败时给出可操作的错误

新增两个错误码，由一个挂在 `Restore;PrepareForBuild;CollectPackageReferences` 上的
target 抛出（同时挂 restore 与 build 两条入口，避免出现
「restore 悄悄成功了、build 才炸」这种更费解的情况）：

| 错误码 | 触发条件 | 提示内容 |
|---|---|---|
| `WENPLATFORM001` | 路径完全解析不到 | 列出四条可选做法（同级目录 / 环境变量 / 命令行 / 本机覆盖文件） |
| `WENPLATFORM002` | 解析到了，但工程文件不存在 | 打印解析出的根目录 + 期望的相对结构 |

### 5.3 本机覆盖文件为什么不入库

`platform-dependency.local.props` 记录的是**这台机器**上的路径。
提交它等于把某个人的目录结构强加给所有人 —— 那正是「不要硬编码本机路径」要避免的事。

所以：

* `.gitignore` 里有它（已用 `git check-ignore -v` 验证生效）；
* 仓库里只保留 `platform-dependency.local.props.example`（模板 + 说明）；
* 本机的那一份放在工作区但**不进版本控制**。

---

## 6. 全新克隆后的构建前置条件（工单明确要求说明）

```text
1) 安装 .NET SDK 10.0.x（本项目实测 SDK 10.0.401 / 运行时 10.0.12）
2) 取得 WEN Audio Platform 1.0 的源码（它不在本仓库内，也无法由本仓库代取）
3) 任选一种方式让构建能找到它：
     a. 目录并排（推荐，零配置）：
          <父目录>\
            ├─ SoundCleaner\        ← 本仓库
            └─ WEN-Audio-Platform\  ← Platform 源码（含 src\WEN.Audio.SDK\WEN.Audio.SDK.csproj）
     b. set WEN_AUDIO_PLATFORM_ROOT=<Platform 仓库根>
     c. dotnet build -p:WenAudioPlatformRoot=<Platform 仓库根>
     d. 复制 platform-dependency.local.props.example →
        platform-dependency.local.props，填写路径（该文件不进版本控制）
4) dotnet build WENSoundCleaner.slnx
```

**没有第 2 步就拿不到 Platform —— 这是跨仓库依赖的固有代价，任何方案都绕不开。**
本方案能做的是：让「怎么给」有四条路可走，让「给错了」有一句能照着做的错误信息。

---

## 7. 实测证据（四条路径逐一验证）

| 场景 | 操作 | 结果 |
|---|---|---|
| ③ 本机覆盖文件 | 存在 `platform-dependency.local.props` | ✅ 构建成功（0 警告 0 错误） |
| ① 命令行属性 | 移除覆盖文件，`dotnet build -p:WenAudioPlatformRoot=…` | ✅ 构建成功（0 警告 0 错误） |
| ② 环境变量 | 移除覆盖文件，`WEN_AUDIO_PLATFORM_ROOT=…` | ✅ 构建成功（0 警告 0 错误） |
| ④ 同级目录约定 | 在 `E:\Temp` 搭等价结构（探测工程 + `..\WEN-Audio-Platform\src\WEN.Audio.SDK\`），**无覆盖文件、无环境变量** | ✅ 成功解析并编译出 `WEN.Audio.SDK.dll` |
| 失败路径 | 移除覆盖文件、不设任何变量 | ✅ 报 `WENPLATFORM001` 并打印四条可选做法（**不是** MSBuild 的「找不到 xxx.csproj」） |

探测树建在 `E:\Temp` 下的临时目录，验证完成后已删除。

---

## 8. 已知代价与残留风险

1. **构建期耦合仍然存在**（这是设计选择，不是缺陷）。
   Platform 目录移动/删除 ⇒ Cleaner 编译失败 —— 但现在会**明确告诉你去哪找**。
2. **本机覆盖文件是「每台机器各自维护」的**。
   换机器/换目录只需改这一行；仓库里任何文件都不用动。
3. **`Directory.Build.props` 作用于全仓库所有工程**。
   它只定义属性与一个校验 target，不改变任何工程的编译选项 ——
   实测全解决方案构建 0 警告 0 错误、Core 797 / UI 238 全绿。
4. **方案 A/B 未实施**（条件不具备）。
   如果 Platform 将来提供官方远端或 NuGet 包，本方案可以平滑迁移：
   只需把 `Directory.Build.props` 里的解析逻辑换成 `PackageReference`，
   `Core.csproj` 的引用点不用动。

---

## 9. 结论

* 工单 §五 的五条约束**全部满足**；
* 方案已**实施并实测**（四条成功路径 + 一条失败路径）；
* 没有修改 Platform 1.0 的任何代码、协议、SDK 或版本
  （取证：Platform 源码树中最新文件修改时间 `2026-10-13 14:37`，
  Stage 6 施工自 `15:01` 起，全程未写入该目录）；
* 没有把任何构建产物、机器专属路径或密钥纳入提交。
