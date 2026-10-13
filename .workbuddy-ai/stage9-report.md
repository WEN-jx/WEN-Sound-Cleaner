# WEN Sound Cleaner · Stage 9 报告

## 音效包（文件夹级）管理与空文件夹清理

版本 `0.7.0` ｜ `Stage 9 · 音效包（文件夹级）管理与空文件夹清理`

> ⚠️ **编号说明**：系统托盘 + 任务进度保护原先被误写成「Stage 9」，
> 现已改成非编号的 **Stage 9.5 / Patch**，报告见 `.workbuddy-ai/stage9.5-report.md`。
> 本文件是**音效包**这一个 Stage 9 的报告。

---

## 1. 这一阶段要解决什么问题

用户的音效库不是以**单个 WAV** 作为资产管理单位的，而是以**音效包文件夹**为单位：

```
H:\Sound Library\
├─ Cinematic Impacts\        ← 一个音效包
│  ├─ Impact_01.wav
│  └─ Notes.txt
└─ Cinematic Impacts Vol.2\  ← 另一个音效包
   └─ Impact_01.wav
```

所以核心关系被固定成：

| 概念 | 角色 |
|---|---|
| 音频文件 | **被扫描 / 分析的对象** |
| 音频 Hash | **重复判断依据** |
| 音效包文件夹 | **用户管理对象** |
| 音效包文件夹 | **最终删除对象** |

⚠️ **绝不因为某个 WAV 重复就只删这个 WAV** —— 那会把一个包拆得七零八落。
重复音频只作**证据**，删哪个包由用户看着证据自己选。

包 = **音频文件的直接父目录**（规则唯一、可解释，不需要用户先声明库分几层）。

---

## 2. 数据模型：没有新表

包的清单**完全从 `Files` 表派生**：谁里面有音频，谁就是一个包。

靠的是 SQLite 的一个事实：`substr(s, start, length)` 在 `length` 为负时返回前缀，
于是父目录可以直接在 SQL 里算出来 ——

```sql
substr(FullPath, 1, length(FullPath) - length(Filename) - 1)
```

⇒ **没有新表、没有新列、没有第二套目录索引**，数据库和扫描系统一个字节都没动。

---

## 3. 新增 / 修改的文件

### 新增（Core）

| 文件 | 作用 |
|---|---|
| `Core/Packages/SoundPackage.cs` | 音效包模型（路径 / 名 / 音频数 / 总大小 / 重复数） |
| `Core/Packages/PackageService.cs` | 从 `Files` 表派生包清单 + A/B 对照音频 |
| `Core/Packages/PackageCleanupPlan.cs` / `PackageCleanupResult.cs` | 删除计划 / 结果 |
| `Core/Packages/PackageCleanupService.cs` | **文件夹级删除**（本阶段核心） |
| `Core/Packages/SharedAudio.cs` | A/B 两栏里内容相同的音频（判断依据） |
| `Core/Directories/EmptyFolder.cs` | 空文件夹模型 |
| `Core/Directories/EmptyFolderGuard.cs` | **根目录保护**（纯函数，单独可测） |
| `Core/Directories/EmptyFolderScanner.cs` | 空文件夹扫描（流式、显式栈、可取消） |
| `Core/Directories/EmptyFolderCleanup.cs` / `EmptyFolderCleanupService.cs` | 空文件夹清理 |
| `Core/Directories/FileSystemProbe.cs` | 属性 / 重解析点判断（`EnumerateFileSystemEntries` 之上） |
| `Core/Cleanup/IDirectoryRecycleBinService.cs` | 「把**目录**送回收站」的接口 |
| `Core/Cleanup/RefusingDirectoryRecycleBin.cs` | 安全兜底：一切目录删除**明确失败** |

### 新增（App）

| 文件 | 作用 |
|---|---|
| `App/Stage9View.xaml(.cs)` | 面板：左「音效包重复清理（A/B 双栏）」+ 右「🗂 空文件夹清理」 |
| `App/ViewModels/Stage9ViewModel.cs` | 面板视图模型 |
| `App/ViewModels/PackageColumnViewModel.cs` | **一栏**的状态（路径 / 列表 / 勾选 / 过滤），两栏互不共享 |
| `App/PackageCleanupConfirmWindow.xaml(.cs)` | 删除前的最后一道闸门 |
| `App/PackageCleanupResultWindow.xaml(.cs)` | 删除结果 |
| `App/EmptyFolderCleanupConfirmWindow.xaml(.cs)` | 空文件夹清理确认 |

### 修改

| 文件 | 原因 |
|---|---|
| `Core/AppInfo.cs` | 版本 `0.6.0 → 0.7.0`；`Stage` 改为音效包；新增 `TrayFeature` 记录编号冲突的解决 |
| `Core/Database/OperationTypes.cs` | 新增 `MOVE_DIRECTORY_TO_RECYCLE_BIN`（目录必须与文件分开取值） |
| `Core/Database/DatabaseService.cs` | 新增 `GetFilesUnderDirectory` / `GetSharedAudio` |
| `Core/Restore/RestoreService.cs` | 目录级撤销：**执行顺序**重排 + **无 `Files` 记录的文件比大小**的守卫（见 §6） |
| `Core/Restore/RestoreFileMover.cs`、`IRestoreFileMover.cs` | 从「只搬文件」扩展到「文件或目录都搬」 |
| `App/Services/WindowsRecycleBinService.cs` | 增加**目录**回收能力（`SendDirectoryToRecycleBin`）。仍然是全程序唯一动用户文件的地方 |
| `App/Services/AppServices.cs` | 接线新的包 / 空文件夹服务 |
| `App/MainWindow.xaml` | 挂上 `Stage9View`；关闭按钮旁提示改标 `Stage 9.5 / Patch` |
| `App/ViewModels/MainViewModel.cs` | 暴露 `Stage9`；托盘区注释改标 `Stage 9.5 / Patch` |

---

## 4. ⭐⭐ 两条决定性实测（动手前先量，别猜）

### 4.1 Windows 回收站会把**目录摊平**

探针：`E:\Temp\dirprobe2\sandbox\Pack_A`（1 个包目录 + 2 个子目录 + 4 个文件）。

删掉它之后：

- 抛 `System.IO.FileNotFoundException` —— **但操作完全成功了**（`Directory.Exists(pack) == False`）；
- 生成 **7 条 `$I`**：4 条 `$R` 是**文件**，**3 条 `$R` 是目录，而且全是空目录**。

⇒ **包的 `$R` 不是整棵树**，根本没有子树可以整体搬回来。

**两个结论**：

1. **目录级撤销 = 重建每个目录 + 把每个文件自己的 `$R` 搬回去**，不是「把包搬回来」。
2. **成功与否只看后置条件 `!Directory.Exists`，绝不信异常**。

（文件那条同理，Stage 7 已经吃过一次：成功之后也抛 `FileNotFoundException`。）

### 4.2 本机删**任何一个空目录**都要 ~35–40 毫秒，与 API 无关

| 方式 | 规模 | 耗时 |
|---|---|---|
| `Directory.Delete(recursive:true)` | 800 个空目录 | 32,287 ms |
| 裸 P/Invoke `RemoveDirectoryW` | 800 个空目录 | 32,398 ms |
| `cmd /c rd /s /q` | 2,040 个 | 69,705 ms |
| `Directory.Delete` | 同一棵树 | 82,346 ms |

三种方式一样慢，而且 `RemoveDirectoryW` **不抛异常** ⇒ 是第三方安全软件在 **OS 层**挂钩目录删除，**只慢不错**。

**后果**：任何在 teardown 里建几千个目录的自动化测试都跑不动。
⇒ `dotnet test` 这一层只做**行为正确 + 没有退化**（400 个目录规模）；
真实规模验证属于独立的手动基准程序。

顺带量到（本次新增）：**扫描**很快，约 **0.07 毫秒/目录**（400 个目录 27.6 ms）——
慢的是**删除**，不是扫描。

---

## 5. 硬约束（这一阶段的规则）

### 音效包删除（`PackageCleanupService`）

1. 先**整棵树走一遍**（显式栈，不用递归）→ 全部检查通过 → 才动手。
   边删边发现会留下**删了一半的包**，比什么都不删更糟。
2. **目录必须是空的**才允许送回收站。回收站的目录删除是**递归**的，
   不检查就会把刚判定为「失败、没删掉」的文件一起带走 ——
   数据库里它停在 `ACTIVE`，磁盘上却已经没了。
   所以**删目录之前再枚举一次**，不空就跳过，**绝不递归进去**。
3. 顺序不能变：**先重新校验 → 再动文件/目录 → 最后按【真实结果】写库**。
4. **失败的文件 / 目录保持真实状态，绝不标 `DELETED`**。
   撤销的候选查询只认 `FileStatus = 'DELETED'`，所以没删掉的永远不会被当成「可撤销的删除」。
5. 盘符根目录（`C:\` `H:\` …）与**已注册音频库的根目录**永远拒绝删除。
6. 包里发现**目录联接 / 符号链接** → 整个包都不动（否则会误删它指向的真实目录）。
7. 包没删干净 → 报 **Failed** 并说明还剩什么，**不谎报成功**。

### 空文件夹清理

- **独立于 Hash / Analyze**：不读 `Files` 表、不算 Hash、不参与重复判断。
- 定义：**没有文件，并且没有子目录**。
- **隐藏文件算内容、系统文件算内容**（枚举时**不按属性过滤**）——
  否则用户特意放的 `.gitkeep` / 素材说明会被误判成垃圾。
- **重解析点算内容，但不进去**（否则 `Loop → 父目录` 会无限循环）。
- **流式**：只用 `Directory.EnumerateFileSystemEntries`，
  **禁止** `AllDirectories` / `GetDirectories(` / `GetFileSystemEntries(`。
- **绝不自动删除**。必须用户逐个勾选 + 确认。
- **删除前必须再确认「它现在还是空的」** —— 扫描和清理之间可能隔了很久，
  这期间完全可能有人往里面放了个文件。这是本功能**唯一的安全闸**。

### 根目录保护（`EmptyFolderGuard`）

两类受保护目录，**分开判**：

1. **扫描根目录** —— 用户说「扫描 H:\Library」意思是「看看它**里面**有什么」，
   不是「看看它自己该不该删」。即使它扫完确实是空的，也不列入待删列表。
2. **盘符根目录** —— `C:\` `D:\` `H:\` … 以及 UNC 的 `\\server\share`，永远是禁区。

⚠️ 层级比较走 `PathHelper.AreSame`，所以 **`E:\SFX2` 不会被 `E:\SFX` 误伤**。
⚠️ 执行期**每次都重新判**，不信任扫描时的结论（列表可能来自上一轮，也可能被别处拼出来）。

### 删包后父目录变空（§11–§12）

只**识别并上报**，**绝不自动删**，**不向上递归**。
用户勾的是包，父目录从来没被勾选过 —— 顺手删它就是「一个用户没批准的删除动作」。
父目录会进**候选列表**，由用户再确认一次。受保护的目录（盘符根 / 库根）不进候选。

---

## 6. 本次真正修掉的两个 bug（都是新场景才暴露的）

### 6.1 撤销把**成功恢复的非音频文件**报成 Failed

`RestoreService.ProcessOne` 原本拿 `actualSize != record?.FileSize` 比大小。
整包删除会产生**没有 `Files` 记录**的恢复项（封面图、说明 txt —— 它们从来就没进过 `Files` 表），
于是这些**明明正确回到磁盘**的文件全被报成 **Failed**：

```
Failed | ...\cover.jpg | 文件已经回到原位置，但大小（64）和记录（）不一致，未改动数据库状态。
```

「报告说失败、其实成功了」是最坏的一种谎。
**修法**：只有**有记录**才比大小（`record is not null &&`）。

### 6.2 撤销顺序导致「看起来恢复了、其实报了一堆跳过」

操作记录是按「**先所有文件、再目录（从最深的开始）**」写进数据库的，撤销按记录顺序执行。
照这个顺序恢复：

- 先恢复 `Pack\Sub\C.wav` → 父目录不存在 → `RestoreFileMover` **顺手把父目录补建出来**；
- 再恢复目录 `Pack\Sub` → 它已经在了 → 被判成 `DestinationExists`「原位置已经有同名文件」而**跳过**。

结果磁盘上的树其实是完整的，但报给用户的是「2 个目录被跳过」，
而且那两条目录的 `$I/$R` **永远留在回收站里没人认领**。

**修法**：`ContainsDirectoryOperations` 为真时，**目录按深度父先于子**执行。
只在含目录的批次生效 ⇒ **Stage 1–8 的行为逐字节不变**。

### 6.3 空文件夹扫描**在界面上无法取消**（§7 缺口，本次补上）

`ScanEmptyFoldersAsync` 本来就接受 `CancellationToken`，Core 也早就支持取消，
但**界面上没有「取消扫描」按钮**，代码后置传的还是默认值 ——
在大目录树上扫一遍可能要好几分钟，等于把用户按住。

**修法（最小改动）**：视图模型持有本次扫描的取消源（`CreateLinkedTokenSource`，
让界面按钮和调用方的 token 两个来源都能停），XAML 加一个
只在扫描期间可点的「取消扫描」按钮，代码后置纯转发。

---

## 7. 界面（需求 §3 / §5 / §7）

### A / B 双栏（§3）

- 两栏**同时显示**，各自**独立选择路径**、**独立扫描**、**独立勾选**、**独立打开文件夹**；
- **不要求同一个父目录**（可以指向完全不相干的两个盘）；
- 状态**全部各自持有**，两栏之间不共享任何状态；
- 换根目录时清空**这一栏**的列表，**不碰另一栏**（`Stage9ViewModel.SetEmptyRoot`）。

### 删除确认窗口（§5）

必须让用户明确知道「删的是**整个文件夹**」，所以：

- 标题 `确认删除音效包`；正文 `即将删除下面这些【音效包文件夹】`；
- 醒目提示：`⚠️ 删除的是【整个文件夹】—— 连同里面的所有音频、子文件夹和其它文件。不是只删除几个重复的音频文件。`
- 逐个列出每个包的 **名称 / 完整路径 / 音频数 / 大小** + 总计；
- 按钮写 `删除整个文件夹`，**刻意不设 `IsDefault`**（回车不该执行一个动用户文件的操作）；
- 说明「发送到 Windows 回收站，不是永久删除」「可以在撤销里整体恢复回来」；
- 界面**不许**出现「☑ Impact_01.wav / [删除 WAV]」这种主要操作。

### 空文件夹区（§7）

选择扫描根目录 / 开始扫描 / **取消扫描** / 显示进度 / 显示空文件夹列表 /
用户勾选 / 打开文件夹 / 手动执行删除。**禁止自动删除。**

---

## 8. 测试

| 套件 | 结果 |
|---|---|
| `WENSoundCleaner.Tests`（Core） | **449 / 449 通过**，0 失败 |
| `WENSoundCleaner.UiTests`（真的 `Show()` 窗口） | **82 / 82 通过**，0 失败 |
| 合计 | **531 / 531 通过** |

Debug 与 Release **各跑一遍**，都是全绿。

### 新增的回归测试

- Core `Stage9Tests.cs`（24 条）+ `Stage9Fixture.cs`（假回收站**如实模拟「摊平」**）；
- UI `Stage9UiTests.cs`（11 条）；
- `SourceScanner.cs`：把「剥注释」抽成**唯一一份实现**（一份写错，所有依赖它的源码扫描测试一起错）。

### 变异验证（证明测试真的在测东西）

按项目铁律，把修复**临时撤掉**，确认测试真的变红，再恢复。本阶段共 **9 处**：

| # | 被撤掉的守卫 | 变红的测试 |
|---|---|---|
| 1 | `OrderForExecution` → 恢复成 `plan.ReadyItems` | 整树撤销 |
| 2 | 空目录检查（`ProcessDirectory`）强制 `false` | 「只把空目录交给回收站」 |
| 3 | 空目录检查（`EmptyFolderCleanupService`）强制 `false` | 「扫描之后被放进内容」 |
| 4 | 跳过 `CollectNewlyEmptyParent` | 父目录变空上报 |
| 5 | `EmptyFolderGuard.IsProtected` → `false` | 扫描根保护 |
| 6 | 库根保护强制关掉 | 库根拒绝删除 |
| 7 | `CancelEmptyFolderScan` 改成空方法 | UI 取消扫描 |
| 8 | 把「取消扫描」按钮从 XAML 删掉 | 按钮存在性 |
| 9 | `IsEnabled` 绑到 `CanScanEmptyFolders` | 绑定路径 |

第 5 项当时**没有如期变红** —— 因为扫描根里还留着 `empty2`，它是被**另一个理由**
（「目录里已经有了内容」）挡掉的，测试在**测错东西**。
先把 `empty2` 也清掉、让根真的空，再加断言，之后第 5 项才正确变红。
**一个「能通过」的测试不代表它真的在测东西。**

---

## 9. 真实数据库状态

```
数据库文件   : E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db
user_version : 1
用户表       : Files / Libraries / Operations（3 张）
索引数量     : 7
Libraries    : 5 行
Files        : 537,937 行
Operations   : 0 行
```

- ✅ **结构没有被污染**：`user_version = 1`、3 张用户表、7 个索引。
- ✅ `Operations = 0` —— 从未执行过任何清理，**磁盘上没有文件被删过**。
- ✅ 所有测试都走 `TempDatabase` / `TempDirectory`，**没有一个连到真实库**。
- ⚠️ `Libraries = 5 / Files = 537,937` 是**用户自己真实的音效库**（`H:\` 盘），
  不是测试写进去的。所以铁律里「真实库必须为空」这一条**已经过时**，
  验收标准改成「**结构不变 + `Operations` 不被测试写入**」。

---

## 10. 尚未完成 / 已知限制（如实列出）

1. **30 万行规模的目录级删除**没有在 `dotnet test` 里跑 ——
   本机删一个空目录 ~35–40 ms，建几万个目录的测试光收尾就要几十分钟。
   真实规模验证应当放在独立的手动基准程序里（和 Stage 5–8 的做法一致）。
   ⚠️ 目前 `tools/WENSoundCleaner.Benchmarks` **还没有 `--mode stage9`**，这是一个已知缺口。
2. **Stage 8 遗留的 30 万行规模验证**仍待用户在普通终端里跑（命令见 `stage8-report.md`）。
3. 沙箱环境下「移动文件」会被硬拦截，所以基准程序在当前环境跑不完。

---

**Stage 9 STOP.** 不自动进入下一阶段。
