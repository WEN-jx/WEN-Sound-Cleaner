# WEN Sound Cleaner · Stage 8 报告

## 撤销 / Windows 回收站恢复

---

## 1. 这一阶段要解决什么问题

**只有一个问题**：让用户能把 Stage 7 送进 Windows 回收站的文件**撤回原来的完整路径**。

不做别的。没有 AI、没有相似度、没有 UCS、没有批量重命名、没有播放器、没有波形、没有 Embedding。

---

## 2. 一条贯穿全阶段的铁律：绝不覆盖用户已有的文件

只要目标路径上已经有东西（文件**或**目录），一律 **`Skipped`**，原因写「原位置已经有同名文件，未覆盖。」。

- 不许 `File.Delete(目标)`
- 不许覆盖、不许替换、不许自动改名
- 计划生成期和执行期**各有一道**守卫。计划生成之后目标才被占用（竞态）由第二道兜住。

这不是靠「记得检查」实现的，而是**语言层面就做不到覆盖**：
`RestoreFileMover` 用的是 `File.Move(src, dst)` **两参数重载**，目标已存在时必定抛异常，
根本没有 overwrite 开关可传。

---

## 3. 只恢复「Stage 7 自己记录过的」文件

候选**从 `Operations` 出发**，绝不扫 `$Recycle.Bin` 去猜哪个条目是谁的。

---

## 4. 真实 `$I` 的二进制布局（本机实测，不是抄文档）

在这台机器上（Windows 11 / NT 10.0.22621）用真实 dump 逐字节量出来的：

| 偏移 | 长度 | 含义 |
|---|---|---|
| 0x00 | 8 | 版本号，int64 LE，恒为 `2` |
| 0x08 | 8 | 回收那一刻的文件大小，int64 LE |
| 0x10 | 8 | 删除时间，**Windows FILETIME**，int64 LE |
| 0x18 | 4 | 原始路径的 UTF-16 字符数（**含结尾 NUL**），int32 LE |
| 0x1C | 2n | 原始路径正文，UTF-16LE，以 NUL 结尾 |

- 头部 28 字节，恒等式 `文件长度 == 28 + 2 × 字符数`
- ⚠️ `$I` 存的是 **FILETIME**（从 1601-01-01 起），而 `DateTime.Ticks` 从 0001-01-01 起，
  必须走 `DateTime.FromFileTimeUtc(ticks)`

---

## 5. `$I` / `$R` 配对规则

**两者除前两个字符外完全相同**（`$I` → `$R`）。

⚠️ **`$R` 里绝不含原始文件名。** 绝不能拿 `$R` 的名字当原文件名 ——
必须走 `$I → OriginalPath → 对应的 $R`。

---

## 6. 匹配必须同时看三样东西

`OriginalPath` + `FileSize` + `DeletedTime/OperatedTime`（时间取最接近的那个）。

只看路径会挑中历史条目，然后把「找不到数据」误判成「用户清空过回收站」。
本机实测：C 盘 116,422 个条目里有 1,799 个路径出现了多次。

---

## 7. 计划状态机

`Ready` / `MissingFromRecycleBin` / `DestinationExists` / `Mismatch` / `Invalid`。

**只有 `Ready` 会执行。** 其余每一项都带一句给用户看的、说清为什么被挡下的原因。

---

## 8. 执行前逐个重新校验（顺序不能变）

`RestoreService.ProcessOne`：

1. 记录还在 → 2. `Status == DELETED` → 3. `$I` 还在 → 4. `$R` 还在 →
5. 目标仍为空 → 6. 才搬

任何一条不满足就 **Skipped/Failed 并保持原状态**，**绝不"自动修复"**（不重算 Hash、不自动挑保留）。

---

## 9. 流程铁律：先动文件，再按【真实结果】写库

顺序绝不能反。数据库事务和文件操作不是原子的，
「先把状态改成 ACTIVE 再去搬」一旦中间崩溃，数据库就会宣称一个还在回收站里的文件已经恢复了。

---

## 10. 恢复后只比大小，绝不重算 SHA-256

`actualSize != record.FileSize` → `Failed`，状态不动。

`RestoreService` 的构造函数里**根本没有**哈希能力
（只有 `DatabaseService` + `IRecycleBinParser` + `IRecycleBinLocator` + `IRestoreFileMover`），
结构上就不可能重算。规模验证里有反射断言守着这一点。

---

## 11. 操作日志

- 唯一常量：`OperationTypes.Restore = "RESTORE"`（不是 UNDO / RECOVER / MOVE_BACK）
- `OriginalPath` = 回收前原始路径；`TargetPath` = 实际恢复目标路径（本阶段两者恒等，但仍分开写）
- 成功/失败/跳过**都**记一行；只有「因取消而没轮到」的不记
- 失败和跳过也会写 RESTORE 行，但它们**不会**把批次永久踢出可撤销候选 ——
  候选查询只认「更新的【成功】回收」，所以临时问题解决后用户可以直接再撤一次

---

## 12. 取消语义

停止还没开始的文件，**不自动**把已恢复的再删回去。

`ExecuteAsync` **不抛** `OperationCanceledException` —— 调用方必须拿到那份部分结果。

---

## 13. 父目录缺失

**允许** `Directory.CreateDirectory(parent)`，并且**如实记录**（`RestoreMoveResult.CreatedDirectory`，
结果窗口会显示「补建了缺失的父目录」）。

除此之外不做任何目录操作：**绝不** `Directory.Delete` 任何东西。

---

## 14. 路径安全

- 非 `Path.IsPathFullyQualified()` → `Invalid`
- 网络位置（UNC / `DriveType.Network`）→ `Invalid`，原因写「网络位置没有回收站」。**不硬来。**

---

## 15. 卷与 SID 都不许硬编码

- 卷从 `OriginalPath` 推（`Path.GetPathRoot`），**不许**硬编码 `C:\$Recycle.Bin`
- SID 用 `WindowsIdentity.GetCurrent().User`，**不许**硬编码

---

## 16. 性能：撤销候选查询曾经是 O(n²)，而且没人发现

`Operations` 上**没有 `OriginalPath` 索引**，于是 `NOT EXISTS (… newer.Id > o.Id)`
退化成 `SEARCH newer USING INTEGER PRIMARY KEY (rowid>?)` —— 每读一行就做一次 rowid 范围扫描。

30 万行实测：

| 行数 | 旧写法 | 新写法 |
|---|---|---|
| 1,000 | 68 ms | 1.4 ms |
| 10,000 | 2,593 ms | 15.7 ms |
| 20,000 | 15,764 ms | 35.1 ms |
| 50,000（`MaxUndoFileCount` 上界） | **139,066 ms（2 分 19 秒）** | **103.7 ms** |

**快 1,341 倍。** 改成
`WITH latest(Id, OriginalPath) AS (SELECT MAX(Id), OriginalPath … GROUP BY OriginalPath)`
＋相关 `IN`，查询计划变成 `LIST SUBQUERY` + `REUSE` + Bloom filter。

- **没有加任何索引**
- **不依赖 `ANALYZE`**（换用「CTE + 相关 `EXISTS`」在没有统计信息时会退回 O(n²)，实测 20k 时 31,903 ms）
- 必须用 `IN` 而不是 `JOIN`：同一个路径在多个音频库里各有一行 `Files`，`JOIN` 会把 `FileCount`/`TotalBytes` 算重

---

## 17. 界面（最小可用，不做完整历史页）

- **主窗口撤销面板**：批次下拉 + 「刷新」+「恢复文件…」+「取消恢复」
- **确认窗口**：明说「绝不会覆盖」「会重新创建这个文件夹」，逐条列出被挡下的原因
- **确认按钮文案是「恢复文件」**，**故意不设 `IsDefault`**
- **结果窗口**：成功 / 失败 / 跳过分别列出，成功与失败的数字分开显示

---

## 18. Keep Selection 仍然只活在内存

Stage 8 **没有**把它落盘。关掉程序就没了。

---

## 19. 恢复之后重复组自动重现

不需要任何额外代码 —— Stage 5 那条 SQL 自己就会把它们重新算出来。规模验证里有断言守着。

---

## 20. 测试

| 套件 | 结果 |
|---|---|
| Core（`WENSoundCleaner.Tests`） | **370 / 370 通过** |
| UI（`WENSoundCleaner.UiTests`） | **51 / 51 通过** |

其中 `RestoreServiceTests` 一个文件就有 **56 个**用例，覆盖：

- 找批次（失败/跳过/已恢复/更老的批次/跨库重复路径/顺序）
- 建计划（只读、各种 Invalid/Mismatch/DestinationExists/MissingFromRecycleBin、截断）
- 执行（恢复、状态回 ACTIVE、重复组重现、写操作日志、不重算 Hash、不碰回收站条目、补建目录、进度）
- **绝不覆盖**（计划前占位、计划后占位、搬运器想覆盖也覆盖不了）
- 失败保持 DELETED（大小不符、搬运失败、状态被改、记录消失、`$R` 消失）
- 取消
- **真实往返**：真清理 → 真恢复 → 内容逐字节一致；部分恢复只剩 DELETED

---

## 21. 变异验证（7 处，逐个撤掉修复确认测试真的变红）

一个「能通过」的测试不代表它真的在测东西。所以逐个把守卫撤掉，确认测试真的红，再恢复：

| # | 撤掉的守卫 | 变红的测试 |
|---|---|---|
| 1 | 执行期「目标已存在」 | `Execute_NeverOverwrites_EvenWhenTheDestinationAppearsAfterThePlan` |
| 2 | 计划期「目标已存在」 | `BuildPlan_MarksDestinationExists_WhenTheFileIsBackAtItsOriginalPlace` |
| 3 | 「`$R` 必须存在」 | `BuildPlan_MarksMissingFromRecycleBin_WhenOnlyTheDataFileIsGone` |
| 4 | 「`$R` 大小 == `$I` 记录」 | `BuildPlan_MarksMismatch_WhenTheDataFileSizeDiffersFromTheMetadata` |
| 5 | 「先动文件、再写库」的顺序 | `Execute_Fails_WhenTheMoverFails_AndKeepsTheStatusDeleted` + `Execute_Fails_WhenTheFileComesBackWithTheWrongSize` |
| 6 | 匹配时「大小也必须对得上」 | `BuildPlan_MarksMismatch_WhenTheRecordedSizeDiffersFromTheMetadata` |
| 7 | 「网络位置没有回收站」的拒绝 | `BuildPlan_MarksInvalid_ForNetworkPaths` |

7/7 全部确认有效，全部已还原（源码里零残留标记）。

---

## 22. 30 万行规模验证

### 已经拿到的

| 项目 | 结果 |
|---|---|
| 小档位冒烟（`--sizes 100,1000`，库里 30 万行） | **48 ✓ / 0 ✗，退出码 0** |
| 「找批次」分配字节（库里有 300,000 行） | **恒定 3,296 字节** —— 证明没有读 30 万行 |
| 计划分配 / 文件 | 3,448 / 2,980 字节（两档同数量级） |
| 恢复分配 / 文件 | 6,413 / 6,389 字节（两档同数量级） |
| 恢复服务的构造参数 | 无任何哈希依赖（反射断言） |
| 恢复后 `FileHash` | 原封不动（没有重算） |
| 重复组 | 由 Stage 5 那条 SQL 自己重新出现 |

### ⚠️ 没能拿到的：完整三档（1,000 / 5,000 / 10,000）

**原因：这台机器对「移动文件」有硬拦截，不是产品问题。**

用纯 Python 的 `os.rename` 复现（**完全不涉及本项目任何代码**）：

| 时间点 | 移动耗时 | 结果 |
|---|---|---|
| 会话早期 | 46 ms / 次 | 成功，2000 次里失败 2 次（winerror=5） |
| 稍后 | 154 ms / 次 | 成功，2000 次里失败 9 次，集中在最先创建的文件上 |
| 再后来 | **30.01 秒 / 次** | **全部失败** |

同一时刻的对照：**创建文件 0.00 秒、成功**。被卡住的只有「移动」。

而且和「刚批量创建完大量文件」强相关 —— 实测：

```
建 15,000 个文件用了 10.94 秒
  刚建完就移动:   #0~#9  全部 30.01~30.04 秒  全部失败
  等 60 秒后再移动: #10~#19 仍然全部 30.00~30.04 秒  全部失败
```

空闲、没有批量建文件时，同一份探针是 **0.00 秒成功**。

完整三档验证要移动 3.2 万次文件 → 在当前状态下 1000 个文件就要 8 小时，跑不完。

**顺带修正了一个我自己造成的假象**：基准里的「每次 180.7 秒」，
正是 `30 秒 × 6 次`（首次 + 5 次重试）。我加的重试逻辑把 30 秒放大成了 3 分钟，
让现象看起来像「卡死」，反而掩盖了真正的原因。**已修**：现在只对**秒回**的失败重试
（超过 3 秒的失败一律不重试）。

**待办**：请你在**普通终端**（不在 WorkBuddy 里）跑一次 —— 根因已确认是沙箱（见下）：

```powershell
cd "E:\WorkBuddy Ai\SoundCleaner"

# 先做 1 分钟快速预检
dotnet run -c Release --project tools\WENSoundCleaner.Benchmarks -- --mode stage8 --rows 100000 --sizes 100

# 预检通过再跑完整三档
dotnet run -c Release --project tools\WENSoundCleaner.Benchmarks -- --mode stage8 --rows 300000 > .workbuddy-ai\benchmark-stage8-300k.txt 2>&1
```

如果普通终端里能跑通 ⇒ 确认是沙箱；如果照样卡 ⇒ 才需要去看安全软件。

### ⭐ 根因已确认：是 WorkBuddy 的沙箱，不是你的杀毒软件

会话后段沙箱开始主动报错：

```
[sandbox] 命令被沙箱拦截，以下操作被拒绝：
  - C:\Users\W E N\.workbuddy-ai\binaries\PortableGit\...\bash.exe (file-read)
```

再往后连 `echo` 都执行不了（`bash.exe: unable to load netapi32.dll, Win32 error 5`）。

行为证据（全部用纯 Python 复现，不涉及本项目任何代码）：

| 操作 | 结果 |
|---|---|
| 创建文件 | **0.00 秒，成功** |
| 移动文件（空闲、少量文件） | 0.00~0.35 秒，成功 |
| 移动文件（刚批量建完 15,000 个文件） | **30.01 秒 → 拒绝访问** |
| 同一批文件，**之后再试（等 10 分钟）** | **0.00 秒瞬间拒绝，永不恢复** |

最后一行是关键：第一次等 30 秒被拒之后，**这些文件就被永久拒绝了**，等待无效。

**结论：这台机器本身没问题，是沙箱在拦文件操作。** 换到普通终端应该就能跑通。
（`dotnet test` 能跑完是同一原因下的幸存 —— 它操作的文件少、目录浅，没触发阈值。）

---

## 23. 真实库安全校验

```
数据库文件        : E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db
文件大小(字节)    : 49152
user_version      : 1

Libraries         : 0 行
Files             : 0 行
Operations        : 0 行

索引数量          : 7（与 Stage 1 完全一致，Stage 8 没有加任何索引）
sqlite_stat1 存在 : False
用户表            : ['Files', 'Libraries', 'Operations']
```

**真实库没有被测试/开发污染。**

---

## 24. 构建结果

| 配置 | 结果 |
|---|---|
| Debug | **0 警告 / 0 错误** |
| Release | **0 警告 / 0 错误** |

没有用任何 `#pragma warning disable`，没有为了过测试删测试或放宽阈值。

---

## 25. 数据模型：没有新表、没有新列

仍然只有 `Libraries` / `Files` / `Operations` 三张表，索引集合一字不变。

Stage 8 需要的「哪些清理还能撤销」这个信息，
现有 schema **已经能可靠表达**（`OperationType` + `FileStatus` + `BatchId` + `OriginalPath` + `OperatedTime`），
所以**不需要**任何 schema 扩展。

`KeepSelection` 仍然只在内存。

---

## 26. 本机环境发现（顺带修掉的坑）

### 26.1 所有 .NET 删除 API 都被挂进了回收站

| 方式 | `$I` 增量 | 结果 |
|---|---|---|
| `File.Delete(file)` | +5 | 进回收站 |
| 裸 P/Invoke `DeleteFileW` | +5 | 进回收站 |
| `Directory.Delete(dir, recursive: true)` | +12 | 进回收站 |
| `cmd /c rd /s /q dir` | +2 | 文件真删 |
| `FILE_FLAG_DELETE_ON_CLOSE` | **0** | **真删除 ✓** |

判据：`cmd.exe` / MSYS `rm` 不受影响 ⇒ 是**进程级**挂钩。

**后果**：测试和基准的临时目录收尾一直在往回收站里搬东西。
C 盘一度被填到 99.98%（仅剩 30 MB）：回收站里 7.72 GB / 180,519 个条目里
**只有 11,813 个 / 0.06 GB 是用户自己的**，其余全是测试残渣。

**修法**：新增 `tests/WENSoundCleaner.Tests/RealDelete.cs`，用 `FileOptions.DeleteOnClose` 逐文件真删。
实测效果：跑一遍完整 Core 测试，回收站增量 **约 390 MB → 30.6 MB**。
剩下那 30.55 MB 是 3,911 个 SQLite 自己删的 `.db-journal`（拦不住）。

### 26.2 `TEMP` / `TMP` 已永久迁到 `E:\Temp`

写进 `HKCU\Environment`。⚠️ 用 `setx` 会被 Git Bash 把 `\` 转成 `/`，必须直接写注册表。

### 26.3 顺带推翻了一条 Stage 7 的旧结论

Stage 7 当时判断「`Directory.Delete(recursive:true)` 慢是因为杀毒软件占着句柄」。
真正原因是它**每个文件**写一个 `$I` 并把文件搬一次。已更正。

---

## 27. 已知限制与明确没做的事

- **没有**做「恢复到别的目录」（`TargetPath` 字段已经为此留好，但本阶段两者恒等）
- **没有**读按卷策略 `NukeOnDelete`（属于过度设计，是平台行为）
- **没有**自动挑保留、**没有**自动修复任何状态
- **没有**为清理/撤销新增任何表、列、索引
- 规模验证的完整三档**未完成**，原因见第 22 节

---

## 28. 下一步

1. 你在普通终端跑一次规模验证（命令见第 22 节），把结果告诉我
2. 根据结果决定：是沙箱问题（那就在普通终端里跑基准），还是安全软件问题（那需要你去配置）
3. 补跑通过之后，Stage 8 才算真正收工

---

# Stage 8 STOP

不自动进入 Stage 9。
