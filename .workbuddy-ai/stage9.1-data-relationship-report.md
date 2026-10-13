# WEN Sound Cleaner · Stage 9.1 数据关系调研报告

> 按需求 §二十九 的要求：**先读代码、报告现有数据关系，再动手**。
> 本文件只回答「现在有什么」，不做修改。

---

## 一、§二十九 的 8 个问题

### Q1. 当前 Exact Duplicate 的数据结构是什么？

**没有 `DuplicateGroup` 表，也没有 `DuplicateFilePair` 对象。**
重复关系**完全由 `Files.FileHash` 一列表达**。

- 物理层：`Files.FileHash TEXT NULL` + 索引 `IX_Files_FileHash`。
- 重复组 = 一条聚合查询（不是表）：

```sql
SELECT FileHash, COUNT(*) AS CopyCount, MIN(FileSize) AS FileSize
FROM Files
WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
GROUP BY FileHash
HAVING COUNT(*) > 1
ORDER BY MIN(FileSize) * (COUNT(*) - 1) DESC
```

- .NET 侧只有一个**投影**对象 `Core/Query/DuplicateHashGroup.cs`
  （`FileHash` / `CopyCount` / `FileSize` / `WastedBytes`），**分页返回**
  （`DatabaseService.GetDuplicateHashGroupsPaged`，默认 50 组/页）。
- 组内明细 = `DatabaseService.GetFilesByHash(hash, limit)`。
- 界面：Tab「精确重复」→ `DuplicateViewModel`；
  「保留哪一份」的选择**只活在内存**（`ViewModels/KeepSelection.cs`），**不写库**。

⚠️ **没有「文件对」这一层对象**。用户要的 `DuplicateFilePair` 目前不存在，
需要新加（但可以是从 Hash 直接 JOIN 出来的**只读投影**，不需要新表）。

### Q2. 当前 Files 如何关联 FullPath？

- `Files.FullPath TEXT NOT NULL COLLATE NOCASE`。
- 唯一约束：`UX_Files_LibraryId_FullPath (LibraryId, FullPath)`。
- ⚠️ **唯一性是「按库」的，不是全局的。** 同一个物理路径如果在两个音频库里
  各有一条记录，`Files` 里就有**两行**。
  ⇒ **任何 `JOIN Files` 都可能让行数翻倍**（Stage 8 已经踩过这个坑，
  撤销候选查询最后被迫用 `IN` 而不是 `JOIN`，否则 `FileCount`/`TotalBytes` 会算多）。
  **Stage 9.1 的所有聚合查询都必须先想清楚这一点。**
- 路径比较一律走 `PathHelper.AreSame` / `Normalize` / `NormalizeDirectoryPrefix`，
  不做字符串比较（`H:\SFX` 与 `H:\SFX\` 字符串不等但是同一个目录）。

### Q3. 如何可靠得到 Parent SoundPackage？

**已经在 SQL 里算了，而且只有一种算法**（`DatabaseService.GetPackages`）：

```sql
substr(FullPath, 1, length(FullPath) - length(Filename) - 1) AS PackagePath
```

- 规则：**包 = 音频文件的直接父目录**。没有第二套目录索引、没有新表。
- ⚠️ 结果**带结尾反斜杠**（`H:\AMB\Rain\`）；显示名字走 `PathHelper.LastSegment`。
- ⚠️ **这条 SQL 依赖「`Filename` 恰好是 `FullPath` 的最后一段」这个不变量。**
  扫描器保证了它，但 Stage 9.1 新增的任何写路径也必须保证 ——
  否则父目录会算错，而且是**静默算错**。
- `PackageService.GetPackagesAsync(rootPath)` 是界面入口；
  它只在用户选中的根目录**前缀**内聚合，不会全表扫。

### Q4. 当前 DuplicateGroup 能否直接聚合成 PackagePair？

**能，而且不需要任何新表。** 我在**真实库上实测**了这条 SQL（只读）：

| 指标 | 值 |
|---|---|
| 音效包对数量 | **12,952** |
| 涉及重复关系的音效包 | **2,993** |
| 平均每个包的对手数 | **8.65** |
| 耗时 | **3.0 秒** |
| 数据规模 | 537,937 行 Files / 57,113 个重复组 / 193,398 个重复文件 |

> 复测命令：`.workbuddy-ai/tools/probe-stage9.1-pairs.py`（`mode=ro` 打开，只读）。
> 同一次探测确认真实库仍是 `user_version=1` / 3 张表 / 7 个索引 /
> `Libraries=5` / `Files=537,937` / `Operations=0` —— **没有被污染**。

⚠️ **需求 §六 里的「37 个音效包组合」与真实数据差了两个数量级。**
真实库是 **12,952 对 / 2,993 个包**，不是 37。
所以这一页**必须**分页 + 排序 + 可筛选，否则一次渲染 12,952 行会直接把界面卡死。

但有三件事必须先定下来：

1. **一个包确实会对应多个包，而且很普遍。** 真实数据里的对手数分布：

   | 对手数 | 包数 |
   |---|---|
   | 1 个 | 903 |
   | 2–4 个 | 445 |
   | 5–19 个 | 886 |
   | **20+ 个** | **759** |

   最多的一个包（`H:\AMB\好莱坞音效\cd78\Audio`）对应 **106 个包**。
   ⇒ **绝不能把 A 固定成一个文件夹然后覆盖**，必须是「包 ↔ 多包」的邻接结构。
   §七 的要求是对的，而且**不是假想**：2,993 个包里只有 903 个是「一对一」。
2. **12,952 对必须分页 + 排序**（按重复音频数 / 重复字节倒序），否则界面放不下。
3. **必须排除包内自重复**：同一个 Hash 在**同一个目录**里有 2 份，是「包内重复」，
   不产生包对。用 `a.Parent < b.Parent` 同时去掉自反与重复对。

真实例子（同一批里最大的几对）：

```
1466 个重复音频：  H:\AMB\BL_Trains_Surround
              ↔   H:\AMB\未解压\BL-Trains\BL_Trains\BL_Trains_Surround

 882 个重复音频：  ...\BL_Trains_Surround\trains_unencoded_ms
              ↔   ...\BL_Trains\BL_Trains_Surround\trains_unencoded_ms
```

⇒ **`SoundPackagePair` 可以完全由现有数据算出来，一行新表都不用加。**

### Q5. 当前文件 metadata 已经保存哪些？

**只保存了 5 个「硬」字段**：`Filename`、`Extension`、`FileSize`、`ModifiedTime`、`FileHash`（+ `Status`）。

`Files` 表里**已经有**这五列：`Duration`、`SampleRate`、`BitDepth`、`Channels`、`Format`，
但——

- `ScanWorkspace.InsertNew` 里写的是 `NULL, NULL, NULL, NULL, NULL, NULL`；
- `ScanWorkspace.UpdateChanged` 也**完全不碰**它们；
- **真实库实测：这五列的非空行数全部是 0。**

```
Files 总行数           537,937
  Duration      非空         0
  SampleRate    非空         0
  BitDepth      非空         0
  Channels      非空         0
  Format        非空         0
  FileHash      非空   365,815
```

⇒ **列是现成的，但一个值都没填过。** 界面上现在显示不出任何采样率/位深/声道。

扩展名分布（真实库）：`.wav 501,971` / `.mp3 29,808` / `.aif 6,157` / `.m4a 1`。
（`AudioFileExtensions` 支持 `.wav/.aiff/.aif/.flac/.mp3/.m4a`。）

### Q6. 哪些 metadata 需要新增数据库字段？

**只需要新增 1 列：`Bitrate`。** 其余五列都已存在，缺的只是「填进去」。

| 需求 §九 要显示的字段 | 现在 | 结论 |
|---|---|---|
| 文件名 / 完整路径 / 类型 / 大小 / 修改时间 | 已有 | 直接用 |
| 所在音效包 | 已有（SQL 算） | 直接用 |
| Hash | 已有 | 直接用 |
| 时长 | 列在、值为空 | **填充** |
| 采样率 | 列在、值为空 | **填充** |
| 位深 | 列在、值为空 | **填充** |
| 声道 | 列在、值为空 | **填充** |
| 格式 | 列在、值为空 | **填充** |
| 比特率 | **没有这一列** | **新增 `Bitrate INTEGER NULL`** |

⚠️ 两个必须先说清楚的技术问题：

1. **不引入第三方音频库。** 需求 §二十二 禁止新的大框架，而且读文件头这件事
   自己做更可控：WAV 读 RIFF `fmt ` 块、AIFF 读 `COMM` 块、FLAC 读 `STREAMINFO`
   元数据块 —— 都是定长结构，几百行代码。**MP3 例外**：比特率要扫帧头，
   而且 VBR 文件只能给「平均比特率」，需要单独处理并**如实标注**，
   不能伪造一个精确值（需求 §九 自己也强调了「不要强行制造不准确的 bitrate」）。
2. **已有 537,937 行没有任何 metadata**，需要一次**补读**任务
   （只读文件头，**不重算 Hash**）。这是**新的任务类型**，必须：
   流式 + 事务批次 + 可取消 + 可断点续跑（复用 `JobCheckpoint` 那一套）。

   **我实测了这项工作的代价**（只读探针，抽样 600 个真实文件）：

   | 实验 | 结果 |
   |---|---|
   | 同一个文件连开 300 次 | **0.27 ms/次**（纯 open 开销，可以忽略） |
   | 600 个**同一目录附近**的文件各读 4KB | **6.54 ms/次** |
   | 600 个**全库随机**的文件各读 4KB | **34.0 ms/次** |
   | 大文件顺序读吞吐 | **117 MB/s** |

   ⇒ 瓶颈是**随机寻道**，不是 open、也不是吞吐。
   按目录顺序走（扫描器本来就是这个顺序）≈ 6.5 ms/文件 → **约 1 小时**；
   最坏情况全随机 ≈ 34 ms/文件 → **约 5 小时**。
   **这是「读 53.7 万个文件头」本身的成本，省不掉**，只能选择什么时候付。
   （117 MB/s + 6.5 ms 随机读，特征上像机械盘；但也可能是安全软件挂钩。
   本机 PowerShell 工具本次不返回 stdout，没能确认 `MediaType`。）

⇒ **建议 schema `user_version: 1 → 2`**，用 `ALTER TABLE Files ADD COLUMN Bitrate INTEGER NULL`。
SQLite 加可空列是纯元数据操作，537k 行也是瞬间完成，不重写数据文件。

### Q7. 当前 RestoreService 能否直接支持 CleanupSession？

**能，而且「CleanupSession」这个东西其实已经存在了 —— 它就是 `Operations.BatchId`。**

| 需求 §十七 要的字段 | 现在在哪 |
|---|---|
| 本次清理 Session ID | `Operations.BatchId`（一次点击 = 一个 BatchId，`BatchId.New()`） |
| 清理时间 | `Operations.OperatedTime` |
| 删除的 SoundPackage | ⚠️ **缺**（见下） |
| 原始路径 | `Operations.OriginalPath` |
| 文件数量 | ⚠️ **缺** |
| 总大小 | `Operations.FileSize`（可用来存包总字节） |
| 操作状态 | `Operations.FileStatus`（`DELETED` = 已移入回收站） |
| 是否可以恢复 | Stage 8 已有的判定（`Files.Status=DELETED` + `$I`/`$R` 都在） |

现成可用的 API：

- `GetUndoableRecycleBatches(limit)` → `BatchId / FileCount / TotalBytes / RecycledTime`；
- `GetUndoableRecycleOperations(batchId)` → 逐项明细（含 `IsDirectory`）；
- `IRestoreService.BuildPlanAsync(new RestoreRequest(batchId))` → `RestorePlan`；
- `IRestoreService.ExecuteAsync(plan)` → `RestoreResult`。

**整包恢复在 Stage 9 已经打通**（目录优先、父先于子、不覆盖、失败不标 ACTIVE、
恢复后只比大小不重算 Hash）。所以 §二十 的「恢复整个 SoundPackage」**不需要新逻辑**。

**缺的只有一件事：以「音效包」为单位呈现。**
现在一个批次里是「一堆文件行 + 一堆目录行」，而且**目录行分不出
「哪个目录是包根、哪个是包里的子目录」**（`PackageCleanupService` 把每个子目录也记了一行）。

⇒ **最小解法**：让 `PackageCleanupService` 在删掉一个包时**额外记一行**
`MOVE_PACKAGE_TO_RECYCLE_BIN`（`OperationType` 是 TEXT，CHECK 只要求非空 ⇒ **不改 schema**），
`OriginalPath` = 包根路径、`FileSize` = 包总字节、`Note` 带文件数。
这些数 `PackageCleanupService` 本来就已算出来。于是「本次清理回收站」=
按 `BatchId` 分组查这些行，**直接就是 §十八 的卡片**。

### Q8. 当前 Operations 能否支持「本次清理回收站」？

**能。** 现有列：`BatchId` / `OperationType` / `OperatedTime` / `OriginalPath` /
`TargetPath` / `FileStatus` / `FileSize` / `Note`，加上索引
`IX_Operations_BatchId`、`IX_Operations_OperatedTime`。

只需要补 **1 列 `FileCount INTEGER NULL`**（否则「文件数量」只能塞进 `Note` 再解析，脏）。

**明确不做的事**（需求 §十七 也这么要求）：
不重新实现 Windows 回收站、不扫描 `$Recycle.Bin` 猜归属、不自动清空回收站、
不替用户永久删除。**`$I`/`$R` 一个都不删** —— 它们是用户还能拿回文件的凭据。

---

## 二、差距分析：现在 vs Stage 9.1 目标

| 目标链路（需求 §二十七） | 现状 |
|---|---|
| `ExactDuplicate` | ✅ 有（`Files.FileHash` + 聚合查询） |
| `DuplicateFilePair` | ❌ **没有这一层对象**（可从 Hash JOIN 出只读投影） |
| `SoundPackagePair` | ❌ **完全没有**（但已实测 3 秒可算，12,952 对） |
| `PackageComparison` | ⚠️ 有 `GetSharedAudio(A,B)`，但**要求用户先手选两个根目录** |
| `PackageDelete` | ✅ 有（`PackageCleanupService`，删整个目录，已验收） |
| `CleanupSession` | ✅ 有（= `BatchId`），但**没有「以包为单位」的视图** |
| `PackageRestore` | ✅ 有（Stage 9 已打通整包恢复） |

**Stage 9 真正的错误**（用户指出的）：
现在的「音效包重复清理」是 `音效库 A 选文件夹 + 扫描` / `音效库 B 选文件夹 + 扫描`
——**两个独立扫描器**。它无法回答「为什么这两个包被放到一起」，
也把已经算好的 57,113 个重复组**完全浪费了**。

---

## 三、最小扩展设计（待你确认）

### 数据模型（尽量不加东西）

| 改动 | 内容 | 代价 |
|---|---|---|
| `user_version 1 → 2` | `ALTER TABLE Files ADD COLUMN Bitrate INTEGER NULL` | 元数据操作，瞬间 |
| 同上 | `ALTER TABLE Operations ADD COLUMN FileCount INTEGER NULL` | 同上 |
| **不加表** | `SoundPackagePair` / `DuplicateFilePair` 都是**查询投影**，不落盘 | 0 |
| **不加表** | `CleanupSession` 继续用 `Operations.BatchId` | 0 |
| 新增一个 `OperationType` | `MOVE_PACKAGE_TO_RECYCLE_BIN` | 0（TEXT 列） |

**索引**：暂不加。先实测再决定（项目铁律：不做投机性索引）。
`SoundPackagePair` 聚合 3 秒可接受；如果加了「按重复数排序 + 分页」后变慢，
再按实测数据决定加什么索引。

### 模块（Core 新增）

```
Core/Duplicates/
    DuplicateFilePair.cs        一对内容相同的文件（只读投影）
    SoundPackagePair.cs         一对有重复关系的音效包（只读投影）
Core/Packages/
    PackagePairQuery.cs         从 Files 聚合出 SoundPackagePair（纯 SQL + 分页）
    PackageComparison.cs        A/B 对比明细（逐行配对 + 两侧包信息）
Core/Metadata/
    AudioMetadataReader.cs      只读文件头：WAV/AIFF/FLAC/MP3
    AudioMetadataBackfill.cs    给已有 537k 行补 metadata（流式/可取消/可续跑）
Core/Cleanup/
    CleanupSessionView.cs       「本次清理回收站」的会话 + 包卡片（读 Operations）
```

### 界面

| 页 | 变化 |
|---|---|
| 精确重复 | 保持；增加「查看所属音效包对比」入口 |
| **音效包重复清理** | **删掉 A/B 两个「选择文件夹 + 扫描」**；改成「来自精确重复结果」的**包对列表**（分页，按重复数倒序）→ 点「查看对比」进入 A/B 对比 |
| **文件列表 → 文件浏览/筛选** | 加 metadata 列 + 7 类筛选 + 「打开音效包」「查看重复」 |
| **本次清理回收站**（新页） | 会话卡片 + 每包「打开原位置 / 恢复」 |

---

## 四、需要你拍板的事

1. **schema 要不要升到 v2？**
   （`Files.Bitrate` + `Operations.FileCount` 两列。会写你的真实库 ——
   虽然是纯元数据操作、不重写 370MB 数据文件，但我想先得到你的同意。）
2. **metadata 补读要不要现在做？**
   537,937 个文件要**再读一遍文件头**（不重算 Hash）。
   **实测成本：约 1 小时（顺序）到 5 小时（随机）**（见 Q6）。
   可以：(a) 现在就实现 + 我直接对真实库跑完；
   (b) 先实现 + 软件里加「补读音频信息」按钮，你自己选时机；
   (c) 先只做新扫描的文件，老数据等你有空再补。
3. **MP3 的比特率怎么处理？**
   建议：能算出「平均比特率」就显示，算不出就**留空并标注**，绝不为填表伪造数值。
4. **主列表按什么组织？**
   真实数据是 12,952 对 / 2,993 个包，平均一个包 8.65 个对手。
   可以：(a) 按**包对**列（12,952 行，一行 = A ↔ B + 重复数）；
   (b) 按**包**列（2,993 行，一行 = 一个包 + 「有 8 个重复包」，点进去再选对手）。
   (b) 更贴近 §七「一个包可以对应多个包」的说法，翻找也更省事。

---

## 五、我打算的实施顺序

1. `SoundPackagePair` 聚合（纯 SQL + 分页）→ 先让「A/B 来自精确重复」成立；
2. A/B 对比（逐行配对 + 两侧独立打开 + 包格式一致性）；
3. 「本次清理回收站」（`MOVE_PACKAGE_TO_RECYCLE_BIN` + 会话卡片 + 整包恢复）；
4. 文件浏览/筛选（metadata 补读 + 筛选 + 两个跳转）；
5. 按 §二十五 补 12 组测试 + 变异验证；
6. Debug/Release 全量 + 真实库检查 + §三十 格式报告。

**在得到你对上面 3 个问题的答复之前，我不动任何代码，也不碰真实库。**
