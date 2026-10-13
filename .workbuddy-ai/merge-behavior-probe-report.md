# 「音效包合并 A → B」行为实测报告

> **任务性质：只做调查和实测，没有修改任何程序代码。**
> 探针项目建在 `E:\Temp\merge-probe\`（仓库之外），引用的是**真实生产实现**。
> 原始日志：`.workbuddy-ai/merge-behavior-probe-log.txt`（探针完整输出）
> 探针源码：`E:\Temp\merge-probe\Program.cs`
> 探针数据：`E:\Temp\merge-probe-runs\<时间戳>\`

---

## 一、测试方法（为什么这次不是"看代码猜"）

没有重写一套逻辑，而是把**真实的四个生产组件**接起来跑：

| 组件 | 真实来源 |
|---|---|
| 合并引擎 | `Core/Merge/MergeService.cs` |
| 整包删除 | `Core/Packages/PackageCleanupService.cs` |
| Windows 回收站 | `App/Services/WindowsRecycleBinService.cs` |
| **界面层** | `App/ViewModels/MergeWindowViewModel.cs` |

界面层用的是**真正的 `MergeWindowViewModel`**，走的是 `LoadAsync()` → 设 `DeleteSourceAfterMerge` → `ExecuteAsync()`
—— 和用户点「开始整理」完全同一条路。**没有替身、没有后门、没有开关。**

数据库也是真的：探针调用真实的 `AudioScanService` 扫描 + `AudioHashService` 算 SHA-256，
所以 `Files` 表里的 Hash 和修改时间都是真的，不是手写进去的。

**数据准备**（完全照用户给的结构）：

```
lib\Test_A\           lib\Test_B\
├─ same.wav           ├─ same.wav         ← 两边字节完全相同（Hash 相同）
├─ only_A.wav         ├─ only_B.wav
└─ conflict.wav       └─ conflict.wav     ← 同名，内容不同（A 填 0x44，B 填 0x55）
```

回收站的证据有两份，互相独立：
1. 探针用项目自己的 `RecycleBinParser` 解析 `$I`；
2. 另外用一段**独立的 Python** 直接读 `$I` 的二进制头部（28 字节 v2 布局），比对结果一致。

---

## 二、实测结果（五个场景）

### 场景 ① 不勾「删除源音效包」（A 里有 conflict.wav）

| 项 | 结果 |
|---|---|
| Test_A | **存在**，3 个文件一个不少，SHA-256 与合并前**逐字节相同** |
| Test_B | 存在，4 个文件（多出 `only_A.wav`，SHA 与 A 里那份一致） |
| 回收站里属于这两个包的条目 | **0 个** |
| `Operations` 表 | **一行都没有**（连一次删除判断都没发生） |

预览：`将复制 1` / `将跳过 1` / `内容冲突 1` / `目标包独有 1`
执行结果：`已复制 1 · 已跳过 2 · 已登记 1`
源包结论：**「你选择了保留源音效包，没有删除它。」**

### 场景 ② 勾选「删除源音效包」（A 里有 conflict.wav）

**这是最关键的发现：勾选框根本按不下去。**

```
CanDeleteSource（能不能勾）        : False
CanChangeDeleteSource（能不能按）  : False
勾选框旁边那句话                    : ⚠️ 有 1 个同名但内容不同的文件 —— …所以这里不能勾选。
用户「尝试勾选」= True  →  实际生效 = False
```

即使代码**强行**写 `DeleteSourceAfterMerge = true`，实际生效仍然是 `False`（setter 里 `value && CanDeleteSource` 挡掉了）。

| 项 | 结果 |
|---|---|
| Test_A | **存在**，3 个文件全部保留，SHA-256 不变 |
| Test_B | 存在，4 个文件 |
| 回收站里属于这两个包的条目 | **0 个** |
| `Operations` 表 | **一行都没有** |

### 场景 ③ 勾选「删除源音效包」（A 里没有 conflict.wav）

| 项 | 结果 |
|---|---|
| Test_A | ⛔ **文件夹不存在** |
| Test_B | 存在，3 个文件（`only_A.wav` / `only_B.wav` / `same.wav`）—— **内容一个都没少** |
| 回收站 | `Test_A`（目录条目）、`Test_A\same.wav`（$R 1068 B 可恢复）、`Test_A\only_A.wav`（$R 2092 B 可恢复） |

`Operations` 表（这就是删除的真实顺序）：

```
MOVE_TO_RECYCLE_BIN              Test_A\only_A.wav      FileStatus=DELETED
MOVE_TO_RECYCLE_BIN              Test_A\same.wav        FileStatus=DELETED
MOVE_DIRECTORY_TO_RECYCLE_BIN    Test_A                 FileStatus=DELETED  「整个空目录已发送到 Windows 回收站。」
MOVE_PACKAGE_TO_RECYCLE_BIN      Test_A                 FileCount=2         「整个音效包已发送到 Windows 回收站（2 个文件 / 1 个目录）。」
```

### 场景 ④ A 完全被 B 包含（A 只有 same.wav），勾选删除

`关系结论 = B 完全包含 A`，`将复制 0 个文件`。

| 项 | 结果 |
|---|---|
| Test_A | ⛔ **文件夹不存在** |
| Test_B | 不变（`only_B.wav` / `same.wav`） |
| 回收站 | `Test_A`（空目录条目）、`Test_A\same.wav`（$R 1068 B 可恢复） |

**⇒ 「A 里没有 B 没有的文件」并不会让程序自动删 A；但只要勾了那个框，A 就会整个进回收站。**

### 场景 ⑤ 同上，但不勾选

| 项 | 结果 |
|---|---|
| Test_A | **存在**，`same.wav` 原样保留（虽然 B 里已经有一份一模一样的） |
| 回收站里属于这两个包的条目 | **0 个** |
| `Operations` 表 | **一行都没有** |

### 对照实验：本机删除一个文件到底会不会进回收站

对 `control\probe.txt` 调用 `File.Delete` → 回收站里多出 `$IEEJISL.txt`（$R 7 B）。

**⇒ 本机所有删除 API 都被安全软件挂钩送进回收站。**
所以三个场景里那些 `wensoundcleaner.db-journal` 条目是 **SQLite 自己删临时日志**留下的环境噪声
（一共 95 条），**与合并逻辑无关**。判据必须看 `Test_A` 里的文件还在不在 + `Operations` 表写了什么。

---

## 三、逐条回答四个问题

### 1. A 中与 B 完全重复的文件（`same.wav`）

| 问 | 答 |
|---|---|
| 合并后是否删除？ | **不删。** 计划里是 `MergeItemReason.Identical → MergeAction.Skip`，`ProcessItem` 在第一个分支就返回，连 `File.Exists` 都不查 |
| 是永久删除？ | **否** —— 根本没有任何删除动作 |
| 还是进入回收站？ | **否** |
| 是否仍然保留在 A？ | **是，逐字节保留**（场景 ①② 实测 SHA-256 不变） |
| 有没有例外？ | ⚠️ 有：如果**整个 A** 被删（场景 ③④），A 里那份重复文件会**跟着整个文件夹一起进回收站** |

### 2. A 中 B 没有的文件（`only_A.wav`）

| 问 | 答 |
|---|---|
| 合并后是否复制到 B？ | **是**，`File.Copy(overwrite: false)`。实测 B 里出现 `only_A.wav`，大小 2092 B、SHA-256 与 A 里那份完全一致 |
| A 中原来的文件是否仍然保留？ | **保留**。复制不是移动，A 里那份 SHA-256 不变 |
| 如果选了删除源文件，什么时候删？ | **不是逐个删**。顺序是：① 把该复制的**全部复制完** → ② `Verify()` 逐个核对目标文件真的在磁盘上且大小对得上 → ③ 才把**整个 A 文件夹**交给 `PackageCleanupService`（先删文件、再删空目录、最后删目录本身）→ ④ 全部走回收站 |

### 3. 整个 A 文件夹本身

| 问 | 答 |
|---|---|
| 合并完成后是否自动删除？ | **默认不会。** 勾选框默认不勾（实测初始值 `False`）。而且**只有用户勾了**才可能删 |
| 如果 A 已经空了，是否删除空文件夹？ | 分两种：<br>· **勾了且无冲突** → A 被**整个**送回收站（不管空不空；实测场景 ④）<br>· **不勾** → A **原样保留**，哪怕里面的文件 B 全都有（实测场景 ⑤）<br>⚠️ 还有一个「A 本来就一个文件都没有」的情况：那时 `将复制 0`，程序**不会**因为"A 是空的"就删它 —— 空文件夹该不该删是「空文件夹清理」那个独立模块的事 |
| 如果没有自动删除，是否继续保留？ | **原样保留**，一个字节不动 |

### 4. 如果 A 中还有冲突文件（`conflict.wav`）

| 问 | 答 |
|---|---|
| 合并完成后 A 是否仍然保留？ | **是** |
| 是否因为存在冲突而阻止删除 A？ | **是，而且是两层都挡**：<br>· **界面层**：`CanDeleteSource = false` → 勾选框灰掉；setter 里 `value && CanDeleteSource` 让"强行勾上"也不可能<br>· **引擎层**：`MergeService.SourceDeletionBlocker` 第 4 条 `ConflictCount > 0` 直接返回不删 —— **即使绕开界面也不行** |
| 冲突文件最后在哪里？ | **A 里那份留在 A（SHA=94b39fac…），B 里那份留在 B（SHA=f39ab3d0…）。两边都不动。** 合并前后逐字节相同 |

---

## 四、最终结论

### 【情况 A：不勾选「删除源音效包」】

| | 结果 |
|---|---|
| **A 文件夹** | **保留** |
| **A 中重复文件** | **保留** |
| **A 中独有文件** | **保留**（同时在 B 里多了一份副本） |
| **A 中冲突文件** | **保留** |

回收站：**没有任何属于 A 或 B 的条目**。`Operations` 表：**空**。

### 【情况 B：勾选「删除源音效包」—— 就是用户给的那个场景，A 里有 conflict.wav】

| | 结果 |
|---|---|
| **A 文件夹** | **保留** |
| **A 中重复文件** | **保留** |
| **A 中独有文件** | **保留**（同时在 B 里多了一份副本） |
| **A 中冲突文件** | **保留** |

**勾选框按不下去**（`CanDeleteSource=False`）。回收站：**没有任何属于 A 或 B 的条目**。

> ⚠️ 所以：**在用户给的这个测试场景里，情况 A 和情况 B 的结果完全一样 —— A 都不会消失。**

### 【情况 B′（补充）：勾选「删除源音效包」+ **没有**冲突】

| | 结果 |
|---|---|
| **A 文件夹** | **回收站**（整个文件夹） |
| **A 中重复文件** | **回收站**（$R 可恢复） |
| **A 中独有文件** | **回收站**（$R 可恢复；但它已经在 B 里有一份了） |
| **A 中冲突文件** | 不适用 |

---

## 五、核心问题：A 这个非最终音效包到底会不会消失？

> **默认不会。**
> 只有在**同时**满足四个条件时才会消失：

```
① 用户勾了「合并完成后删除源音效包」   ← 默认不勾
② 合并没有被取消
③ 逐个核对全部通过（目标文件真的在磁盘上、大小对得上）
④ 没有内容冲突（ConflictCount == 0）
```

**消失的机制**（实测确认，全部走回收站，不是永久删除）：

```
PackageCleanupService.ExecuteAsync
   ├─ 遍历 A 的整棵目录树（显式栈，先只读一遍，检查有没有联接/符号链接）
   ├─ 逐个文件 → WindowsRecycleBinService.SendToRecycleBin
   │             （Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile
   │               + RecycleOption.SendToRecycleBin）
   ├─ 逐个子目录（从最深的开始，删前【再确认它是空的】）→ SendDirectoryToRecycleBin
   └─ A 目录本身（此时已空）→ SendDirectoryToRecycleBin
```

**A 不会消失时，它以什么状态继续存在？**
**和合并前逐字节相同** —— 文件夹在、里面的每个文件都在、SHA-256 不变。
它只是"不再是最新的那一份"，但程序不会因此动它一根汗毛。
（如果 A 里有 B 没有的文件，那些文件同时在 B 里多了一份副本。）

---

## 六、对应的处理逻辑（代码位置）

| 行为 | 代码 |
|---|---|
| 相同文件跳过、不删 | `MergeService.BuildPlan`：`Identical → MergeAction.Skip`；`ProcessItem` 第一个分支直接返回 |
| 源独有文件复制 | 同上：`OnlyInSource → MergeAction.Copy`；`IMergeFileCopier` 用 `File.Copy(overwrite:false)` |
| 冲突两边都不动 | 同上：`Conflict → MergeAction.Skip`，只记 `ExistingTarget` 用来展示 |
| 能不能删源包 | `MergePlan.CanDeleteSource => IsValid && ConflictCount == 0` |
| 删源包的四道闸门 | `MergeService.SourceDeletionBlocker`（未勾 → 已取消 → 核对没过 → 有冲突） |
| 界面层的勾选框拦截 | `MergeWindowViewModel.DeleteSourceAfterMerge` setter：`value && CanDeleteSource`；`ReloadPlanAsync` 里发现冲突会**主动把勾去掉** |
| 整包删除 | `PackageCleanupService.ProcessPackage` → `ProcessFile` / `ProcessDirectory` |
| 真正动文件 | `WindowsRecycleBinService`（全程序**唯一**会动用户文件的地方） |
| 判定成功 | 一律看**后置条件**（`!File.Exists` / `!Directory.Exists`），**绝不信异常** —— 这个 API 成功之后也会抛 `FileNotFoundException` |

---

## 七、数据丢失风险评估

### ✅ 实测确认**不存在**的风险

1. **不勾删除时 A 一个字节都没动** —— 场景 ①②⑤：A 里每个文件的 SHA-256 合并前后完全一致，`Operations` 表一行都没有。
2. **冲突文件两边都不动** —— 场景 ①②：A 和 B 的 `conflict.wav` 都没变。
3. **绝不覆盖** —— `File.Copy(overwrite:false)`，目标位置已有同名文件时复制必定失败。整包删除里也是先确认目录为空才删。
4. **没有永久删除** —— 全部走 `RecycleOption.SendToRecycleBin`；实测回收站里 `$R` 的大小与 `$I` 记录的原始大小完全一致（1068 / 2092 B），说明**可以恢复**。
5. **A 独有文件不会因为删源包而丢** —— 它们先被复制到 B 并核对通过，才轮到删 A。场景 ③ 实测 B 最终有全部 3 个文件。

### ⚠️ 值得指出的三个问题（只指出，没有修）

**问题 1（最实际的一个）：有冲突时，A 永远无法通过合并删掉。**

`CanDeleteSource` 要求 `ConflictCount == 0`，而"同名但内容不同"的冲突**只能靠人去处理**。
但「精确重复」页面的判断依据是 **Hash 相同**，和这里的"同名不同内容"**根本不是一回事** ——
也就是说用户**没有一个自然的入口**去消解这种冲突。
结果是：只要 A 里有一个同名不同内容的文件，A 就**永远**无法通过合并流程删除（只能去「音效包删除」单独删）。

这**不是数据丢失**（方向是保守的），但它意味着这个功能在真实数据上可能经常"用不了"。
真实库里同名不同内容是很常见的（同一音效的不同版本/重新导出）。

**问题 2（理论上的 TOCTOU 窗口，实测没发生）：**

`Verify()` 只核对 `MergeOutcome.Copied` 的条目，**不核对** `Skipped`（内容相同）那一批。
`Identical` 是按 **Hash 相同**判定的，Hash 相同即字节相同，所以正常情况下是安全的。
但如果**算完计划之后**、**删源包之前**，B 里那个 `same.wav` 被外部删掉了，
合并仍然会认为"相同 → 跳过"，然后因为 `ConflictCount == 0` 而把 A 删掉 ——
A 里那份就只存在于回收站了。这是一个 check-then-use 窗口，概率极低，但存在。

**问题 3（文案与需求原文不一致）：**

需求原文写的是「合并完成后删除源文件中的**重复文件**」，
现在界面上的勾选框写的是「合并完成后删除源**音效包**」。
这两句话**语义完全不同**：
- 前者 = 只删 A 里那些 B 也有的重复文件（A 会变成一个残缺的包）
- 后者 = 整个 A 送回收站（**当前实现**）

**当前实现（删整个包）更安全、也更符合"音效包级"这个层级**，
但它和需求原文的措辞对不上，建议把需求文档改成后者，或者明确写清是哪一个。

### ⚠️ 环境层面的一个干扰（与程序无关）

本机所有删除 API 都被安全软件挂钩送进回收站 —— **连 SQLite 的 `-journal` 临时文件都会进回收站**。
这一次实测就产生了 **95 条**与测试无关的回收站条目。
这不造成数据丢失，但会让"回收站里到底多了什么"变得难以判断，
也会**拖慢**任何涉及删除的测试。

---

## 八、附：本次调查期间真实库的状态变化（与探针无关）

调查期间真实库 `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db` 发生了变化：

| | 调查开始时 | 现在 |
|---|---|---|
| Files | 537,937 | 537,953（+16） |
| Operations | 0 | 142 |
| 文件大小 | 369,979,392 B | 370,036,736 B |

**经核对，这不是探针造成的**：

- `Operations` 里含 `merge-probe` 的路径：**0 条**
- `Operations` 里含 `Temp` 的路径：**0 条**
- 全部 142 条都是 `H:\1\游戏动画音效全集\…` 下的**真实路径**，时间是 **2026-10-03 01:24:56**
  （比探针第一次运行早 6 分钟），内容是 2 次整包删除（`MOVE_PACKAGE_TO_RECYCLE_BIN` × 2、
  `MOVE_DIRECTORY_TO_RECYCLE_BIN` × 2、`MOVE_TO_RECYCLE_BIN` × 138）
- 探针用的是自己目录下的独立数据库文件，路径完全隔离
- 当前没有 `WENSoundCleaner.App` 进程在运行

⇒ 那是**用户自己的真实操作**留下的记录。结构本身没有变化（`user_version=2`、3 张用户表、7 个索引，全部一致）。
